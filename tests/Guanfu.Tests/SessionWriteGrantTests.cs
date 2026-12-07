using Microsoft.EntityFrameworkCore;
using Guanfu.Application;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;

namespace Guanfu.Tests;

/// <summary>
/// 会话级写授权。
///
/// 三条口径钉死：
///   - **只有人能签**：授权由「人批准一条 db_execute 审批」产生，
///     没人批就没有授权 —— agent 自己没有任何口子能给自己发授权；
///   - **撤销立即生效**：批错了要能收回来，不能等它自己过期；
///   - **有效期有上下限**：太短没意义，太长等于永久放行。
/// </summary>
public class SessionWriteGrantTests
{
    private const string Tool = "db_execute";
    private const string Kind = "db.write";

    /// <summary>db_execute 的 payload 形状（连接 + 库 + SQL）。</summary>
    private static string Payload(Guid connectionId, string sql = "UPDATE dbo.Orders SET v = 1") =>
        $"{{\"connectionId\":\"{connectionId}\",\"server\":\"srv\",\"database\":\"db\",\"sql\":\"{sql}\"}}";

    private static async Task<(GuanfuTestHost Host, Guid ProjectId, Guid ConnectionId, Guid SessionId)>
        SetupAsync()
    {
        var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var connection = await host.DbConnections.CreateAsync(
            project.Id, "c", "srv", "db", "u", "p");

        return (host, project.Id, connection.Id, Guid.NewGuid());
    }

    private static (SessionWriteGrantService Grants, ApprovalService Approvals) NewServices(
        GuanfuTestHost host)
    {
        var grants = new SessionWriteGrantService(host.Db, host.Clock);
        var approvals = new ApprovalService(host.Db, host.Clock, sessionGrants: grants);

        return (grants, approvals);
    }

    [Fact]
    public async Task 没有人批就没有授权()
    {
        var (host, projectId, connectionId, sessionId) = await SetupAsync();
        using var hostScope = host;
        var (grants, _) = NewServices(host);

        // 申请了、还挂着 —— 没批就没有授权
        var approval = await host.Approvals.RequestAsync(
            Tool, Kind, Payload(connectionId), "改订单", projectId: projectId, sessionId: sessionId);

        Assert.Empty(await grants.ListAsync(projectId));
        Assert.Null(await grants.FindLiveAsync(projectId, sessionId, connectionId, "srv", "db"));

        // 批了（但没勾授权）—— 也还是没有授权
        await host.Approvals.DecideAsync(approval.Id, approve: true, decidedBy: "tester");

        Assert.Empty(await grants.ListAsync(projectId));
    }

    [Fact]
    public async Task 人批的时候勾上才有授权()
    {
        var (host, projectId, connectionId, sessionId) = await SetupAsync();
        using var hostScope = host;
        var (grants, approvals) = NewServices(host);

        var approval = await approvals.RequestAsync(
            Tool, Kind, Payload(connectionId), "改订单", projectId: projectId, sessionId: sessionId);

        var decided = await approvals.DecideAsync(
            approval.Id, approve: true, decidedBy: "tester", grantSessionWrites: true);

        Assert.NotNull(decided.SessionGrantId);
        Assert.Contains("已授权", decided.SessionGrantNote);

        var live = await grants.FindLiveAsync(projectId, sessionId, connectionId, "srv", "db");
        Assert.NotNull(live);
        Assert.True(live!.IsActive);
        Assert.Equal(approval.Id, live.ApprovalId);
        Assert.Equal("tester", live.GrantedBy);

        // 授权这件事也留在审批备注里（规矩 80）：返回里的那句说明只闪一次，
        // 事后翻账得看得出「这条审批给出过会话授权」。
        var stored = await approvals.GetAsync(approval.Id);
        Assert.Equal(ApprovalStatus.Approved.ToString(), stored!.Status);
        Assert.StartsWith("[会话授权] 已授权", stored.DecisionReason);
    }

    [Fact]
    public async Task 授权没给成的原因留在审批备注里_人写的理由还在()
    {
        var (host, projectId, connectionId, _) = await SetupAsync();
        using var hostScope = host;
        var (_, approvals) = NewServices(host);

        // 没绑会话 → 授权给不成；人批的时候写了理由
        var approval = await approvals.RequestAsync(
            Tool, Kind, Payload(connectionId), "改订单", projectId: projectId);

        var decided = await approvals.DecideAsync(
            approval.Id, approve: true, decidedBy: "tester", reason: "同意上线",
            grantSessionWrites: true);

        Assert.Null(decided.SessionGrantId);
        Assert.Equal(ApprovalStatus.Approved.ToString(), decided.Status);

        // 返回里带着合并后的理由；落库的也是这一份 —— 刷新之后还看得到
        Assert.StartsWith("同意上线；[会话授权]", decided.DecisionReason);
        Assert.Contains("没有绑定会话", decided.DecisionReason);
        Assert.Equal(decided.DecisionReason, (await approvals.GetAsync(approval.Id))!.DecisionReason);
    }

    [Fact]
    public async Task 裁决之后调用方断开_授权照建备注照写()
    {
        var (host, projectId, connectionId, sessionId) = await SetupAsync();
        using var hostScope = host;
        var (grants, _) = NewServices(host);

        // 人点的是「批准并授权本会话」；点到一半浏览器断开。
        // 审批这时已经落库 —— 授权与备注是「人点了头」的后半截，不能跟着断。
        var caller = new CancellationTokenSource();
        var approvals = new ApprovalService(
            host.Db, host.Clock, sessionGrants: new CancellingGrants(grants, caller));

        var approval = await approvals.RequestAsync(
            Tool, Kind, Payload(connectionId), "改订单", projectId: projectId, sessionId: sessionId);

        var decided = await approvals.DecideAsync(
            approval.Id, approve: true, decidedBy: "tester",
            cancellationToken: caller.Token, grantSessionWrites: true);

        Assert.True(caller.IsCancellationRequested, "前提没成立：调用方的 token 没有在裁决之后被取消");
        Assert.NotNull(decided.SessionGrantId);
        Assert.NotNull(await grants.FindLiveAsync(projectId, sessionId, connectionId, "srv", "db"));
        Assert.StartsWith("[会话授权] 已授权", (await approvals.GetAsync(approval.Id))!.DecisionReason);
    }

    /// <summary>一进到「建授权」就把调用方的 token 取消 —— 模拟人点完批准之后浏览器断开。</summary>
    private sealed class CancellingGrants(ISessionWriteGrantService inner, CancellationTokenSource caller)
        : ISessionWriteGrantService
    {
        public async Task<SessionWriteGrantDto> GrantAsync(
            Guid projectId, Guid sessionId, Guid connectionId, string server, string database, string grantedBy,
            Guid? grantedByMemberId = null, Guid? approvalId = null, int ttlMinutes = 60,
            CancellationToken cancellationToken = default)
        {
            caller.Cancel();
            return await inner.GrantAsync(
                projectId, sessionId, connectionId, server, database, grantedBy,
                grantedByMemberId, approvalId, ttlMinutes, cancellationToken);
        }

        public Task<SessionWriteGrantDto?> RevokeAsync(
            Guid id, string? revokedBy = null, CancellationToken cancellationToken = default)
            => inner.RevokeAsync(id, revokedBy, cancellationToken);

        public Task<IReadOnlyList<SessionWriteGrantDto>> ListAsync(
            Guid? projectId = null, bool includeInactive = false, int limit = 200,
            CancellationToken cancellationToken = default)
            => inner.ListAsync(projectId, includeInactive, limit, cancellationToken);

        public Task<SessionWriteGrantDto?> FindLiveAsync(
            Guid projectId, Guid sessionId, Guid connectionId, string? server = null, string? database = null,
            CancellationToken cancellationToken = default)
            => inner.FindLiveAsync(projectId, sessionId, connectionId, server, database, cancellationToken);
    }

    [Fact]
    public async Task 授权只对绑着的那个会话生效()
    {
        var (host, projectId, connectionId, sessionId) = await SetupAsync();
        using var hostScope = host;
        var (grants, approvals) = NewServices(host);

        var approval = await approvals.RequestAsync(
            Tool, Kind, Payload(connectionId), "改订单", projectId: projectId, sessionId: sessionId);
        await approvals.DecideAsync(approval.Id, approve: true, decidedBy: "tester", grantSessionWrites: true);

        Assert.Null(await grants.FindLiveAsync(projectId, Guid.NewGuid(), connectionId, "srv", "db"));
    }

    [Fact]
    public async Task 没绑会话的审批给不了授权()
    {
        var (host, projectId, connectionId, _) = await SetupAsync();
        using var hostScope = host;
        var (grants, approvals) = NewServices(host);

        var approval = await approvals.RequestAsync(
            Tool, Kind, Payload(connectionId), "改订单", projectId: projectId);

        var decided = await approvals.DecideAsync(
            approval.Id, approve: true, decidedBy: "tester", grantSessionWrites: true);

        // 批是批了 —— 但没有会话就没法授权，得说清为什么
        Assert.Equal(nameof(ApprovalStatus.Approved), decided.Status);
        Assert.Null(decided.SessionGrantId);
        Assert.Contains("没有绑定会话", decided.SessionGrantNote);
        Assert.Empty(await grants.ListAsync(projectId));
    }

    [Fact]
    public async Task 不是数据库写的审批给不了授权()
    {
        var (host, projectId, _, sessionId) = await SetupAsync();
        using var hostScope = host;
        var (grants, approvals) = NewServices(host);

        var approval = await approvals.RequestAsync(
            "shell_run", "shell.write", "echo x", "跑个命令", projectId: projectId, sessionId: sessionId);

        var decided = await approvals.DecideAsync(
            approval.Id, approve: true, decidedBy: "tester", grantSessionWrites: true);

        Assert.Null(decided.SessionGrantId);
        Assert.Contains("只有数据库写操作", decided.SessionGrantNote);
        Assert.Empty(await grants.ListAsync(projectId));
    }

    [Fact]
    public async Task 读不出连接的审批给不了授权()
    {
        var (host, projectId, _, sessionId) = await SetupAsync();
        using var hostScope = host;
        var (grants, approvals) = NewServices(host);

        // payload 里没有连接 —— 授权要绑到具体的库上，绑不出来就不给
        var approval = await approvals.RequestAsync(
            Tool, Kind, "{\"sql\":\"UPDATE dbo.Orders SET v=1\"}", "改订单",
            projectId: projectId, sessionId: sessionId);

        var decided = await approvals.DecideAsync(
            approval.Id, approve: true, decidedBy: "tester", grantSessionWrites: true);

        Assert.Null(decided.SessionGrantId);
        Assert.Contains("读不出", decided.SessionGrantNote);
        Assert.Empty(await grants.ListAsync(projectId));
    }

    [Fact]
    public async Task 撤销立即生效()
    {
        var (host, projectId, connectionId, sessionId) = await SetupAsync();
        using var hostScope = host;
        var (grants, approvals) = NewServices(host);

        var approval = await approvals.RequestAsync(
            Tool, Kind, Payload(connectionId), "改订单", projectId: projectId, sessionId: sessionId);
        var decided = await approvals.DecideAsync(
            approval.Id, approve: true, decidedBy: "tester", grantSessionWrites: true);

        var revoked = await grants.RevokeAsync(decided.SessionGrantId!.Value, "张三");

        Assert.NotNull(revoked);
        Assert.Equal("张三", revoked!.RevokedBy);
        Assert.False(revoked.IsActive);
        Assert.Null(await grants.FindLiveAsync(projectId, sessionId, connectionId, "srv", "db"));
    }

    [Fact]
    public async Task 撤销不存在的授权不报错也没有记录()
    {
        var (host, _, _, _) = await SetupAsync();
        using var hostScope = host;
        var (grants, _) = NewServices(host);

        Assert.Null(await grants.RevokeAsync(Guid.NewGuid(), "张三"));
        Assert.Empty(await grants.ListAsync());
    }

    [Fact]
    public async Task 授权过期后不再生效()
    {
        var (host, projectId, connectionId, sessionId) = await SetupAsync();
        using var hostScope = host;
        var (grants, _) = NewServices(host);

        await grants.GrantAsync(projectId, sessionId, connectionId, "srv", "db", "tester");
        Assert.NotNull(await grants.FindLiveAsync(projectId, sessionId, connectionId, "srv", "db"));

        host.Clock.Advance(TimeSpan.FromMinutes(61));

        Assert.Null(await grants.FindLiveAsync(projectId, sessionId, connectionId, "srv", "db"));
    }

    [Fact]
    public async Task 有效期有上下限()
    {
        var (host, projectId, connectionId, sessionId) = await SetupAsync();
        using var hostScope = host;
        var (grants, _) = NewServices(host);

        var tooShort = await grants.GrantAsync(
            projectId, sessionId, connectionId, "srv", "db", "tester", ttlMinutes: 1);
        var tooLong = await grants.GrantAsync(
            projectId, sessionId, connectionId, "srv", "db", "tester", ttlMinutes: 100000);

        Assert.Equal(
            SessionWriteGrantService.MinTtlMinutes,
            (int)Math.Round((tooShort.ExpiresAt - tooShort.CreatedAt).TotalMinutes));

        Assert.Equal(
            SessionWriteGrantService.MaxTtlMinutes,
            (int)Math.Round((tooLong.ExpiresAt - tooLong.CreatedAt).TotalMinutes));
    }

    [Fact]
    public async Task 列表有上限()
    {
        var (host, projectId, connectionId, sessionId) = await SetupAsync();
        using var hostScope = host;
        var (grants, _) = NewServices(host);

        for (var i = 0; i < 5; i++)
        {
            await grants.GrantAsync(projectId, sessionId, connectionId, "srv", "db", "tester");
        }

        var limited = await grants.ListAsync(projectId, includeInactive: true, limit: 2);
        Assert.Equal(2, limited.Count);
    }

    [Fact]
    public async Task 撤销过的不算还生效()
    {
        var (host, projectId, connectionId, sessionId) = await SetupAsync();
        using var hostScope = host;
        var (grants, _) = NewServices(host);

        var grant = await grants.GrantAsync(projectId, sessionId, connectionId, "srv", "db", "tester");
        await grants.RevokeAsync(grant.Id, "张三");

        // 默认只列还生效的
        Assert.Empty(await grants.ListAsync(projectId));
        Assert.Single(await grants.ListAsync(projectId, includeInactive: true));
    }

    [Fact]
    public async Task 换个库就不认这条授权()
    {
        var (host, projectId, connectionId, sessionId) = await SetupAsync();
        using var hostScope = host;
        var (grants, _) = NewServices(host);

        await grants.GrantAsync(projectId, sessionId, connectionId, "srv", "db", "tester");

        // 连接指向的库改了 —— 授权不跟着走
        Assert.Null(await grants.FindLiveAsync(projectId, sessionId, connectionId, "srv", "另一个库"));
    }

    [Fact]
    public async Task 授权记着是哪条审批给的()
    {
        var (host, projectId, connectionId, sessionId) = await SetupAsync();
        using var hostScope = host;
        var (grants, approvals) = NewServices(host);

        var approval = await approvals.RequestAsync(
            Tool, Kind, Payload(connectionId), "改订单", projectId: projectId, sessionId: sessionId);
        var decided = await approvals.DecideAsync(
            approval.Id, approve: true, decidedBy: "tester", grantSessionWrites: true);

        var row = await host.Db.SessionWriteGrants.AsNoTracking()
            .FirstAsync(g => g.Id == decided.SessionGrantId!.Value);

        Assert.Equal(approval.Id, row.ApprovalId);
        Assert.Equal(sessionId, row.SessionId);
        Assert.Equal(projectId, row.ProjectId);
        Assert.Equal(connectionId, row.ConnectionId);
        Assert.Null(row.RevokedAt);
    }

    // ---- 可见性：清单与撤销都要认「是谁给的」 ----
    //
    // 授权清单里有服务器地址、库名与会话 id，列表接口不能成为隔离的旁路（规矩 59）。

    private sealed class FixedScope(MemberScope scope) : ICurrentMemberScope
    {
        public MemberScope? Current { get; set; } = scope;
    }

    private static SessionWriteGrantService AsMember(
        GuanfuTestHost host, Guid memberId, string userName, string displayName, MemberRole role) =>
        new(host.Db, host.Clock,
            currentMember: new FixedScope(new MemberScope(memberId, userName, displayName, role)));

    [Fact]
    public async Task 普通成员只看得到自己给出的授权()
    {
        var (host, projectId, connectionId, sessionId) = await SetupAsync();
        using var hostScope = host;
        var members = new MemberService(host.Db, host.Clock);
        var alice = await members.CreateAsync("alice", "爱丽丝", "password-1");
        var bob = await members.CreateAsync("bob", "鲍勃", "password-2");
        var boss = await members.CreateAsync("boss", "老板", "password-3");

        var byAlice = AsMember(host, alice.Id, "alice", "爱丽丝", MemberRole.Member);
        var byBob = AsMember(host, bob.Id, "bob", "鲍勃", MemberRole.Member);
        var byBoss = AsMember(host, boss.Id, "boss", "老板", MemberRole.Admin);

        await byAlice.GrantAsync(projectId, sessionId, connectionId, "srv", "db", "爱丽丝", grantedByMemberId: alice.Id);
        await byBob.GrantAsync(projectId, sessionId, connectionId, "srv", "db", "鲍勃", grantedByMemberId: bob.Id);

        // 各自只看得到自己那条
        Assert.Equal("爱丽丝", Assert.Single(await byAlice.ListAsync(includeInactive: true)).GrantedBy);
        Assert.Equal("鲍勃", Assert.Single(await byBob.ListAsync(includeInactive: true)).GrantedBy);

        // 管理员与单人本机（没有身份）看得到全部
        Assert.Equal(2, (await byBoss.ListAsync(includeInactive: true)).Count);
        Assert.Equal(2, (await NewServices(host).Grants.ListAsync(includeInactive: true)).Count);
    }

    [Fact]
    public async Task 不是自己给的授权撤不了()
    {
        var (host, projectId, connectionId, sessionId) = await SetupAsync();
        using var hostScope = host;
        var members = new MemberService(host.Db, host.Clock);
        var alice = await members.CreateAsync("alice", "爱丽丝", "password-1");
        var bob = await members.CreateAsync("bob", "鲍勃", "password-2");
        var boss = await members.CreateAsync("boss", "老板", "password-3");

        var byAlice = AsMember(host, alice.Id, "alice", "爱丽丝", MemberRole.Member);
        var byBob = AsMember(host, bob.Id, "bob", "鲍勃", MemberRole.Member);
        var byBoss = AsMember(host, boss.Id, "boss", "老板", MemberRole.Admin);

        var grant = await byAlice.GrantAsync(
            projectId, sessionId, connectionId, "srv", "db", "爱丽丝", grantedByMemberId: alice.Id);

        // 别人想撤：拒，并且授权还在
        var ex = await Assert.ThrowsAsync<GuanfuException>(() => byBob.RevokeAsync(grant.Id, "鲍勃"));
        Assert.Contains("不是你给的", ex.Message);
        Assert.True((await NewServices(host).Grants.FindLiveAsync(projectId, sessionId, connectionId, "srv", "db"))!.IsActive);

        // 本人撤得动
        Assert.NotNull(await byAlice.RevokeAsync(grant.Id, "爱丽丝"));

        // 管理员撤得动别人的
        var another = await byAlice.GrantAsync(
            projectId, sessionId, connectionId, "srv", "db", "爱丽丝", grantedByMemberId: alice.Id);
        Assert.NotNull(await byBoss.RevokeAsync(another.Id, "老板"));
    }

    [Fact]
    public async Task 授权记着是哪个成员给的()
    {
        var (host, projectId, connectionId, sessionId) = await SetupAsync();
        using var hostScope = host;
        var members = new MemberService(host.Db, host.Clock);
        var alice = await members.CreateAsync("alice", "爱丽丝", "password-1");

        var (grants, _) = NewServices(host);
        var asAlice = new ApprovalService(host.Db, host.Clock,
            currentMember: new FixedScope(new MemberScope(alice.Id, "alice", "爱丽丝", MemberRole.Member)),
            sessionGrants: grants);

        var approval = await asAlice.RequestAsync(
            Tool, Kind, Payload(connectionId), "改订单",
            projectId: projectId, sessionId: sessionId, assigneeMemberId: alice.Id);
        var decided = await asAlice.DecideAsync(
            approval.Id, approve: true, decidedBy: "爱丽丝", grantSessionWrites: true);

        var row = await host.Db.SessionWriteGrants.AsNoTracking()
            .FirstAsync(g => g.Id == decided.SessionGrantId!.Value);

        // 「谁给的」记到成员那一层，不只是一个名字
        Assert.Equal(alice.Id, row.GrantedByMemberId);
    }
}
