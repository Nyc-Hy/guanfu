using Microsoft.EntityFrameworkCore;
using Guanfu.Application;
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
}
