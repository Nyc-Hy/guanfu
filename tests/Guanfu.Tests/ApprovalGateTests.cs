using Microsoft.EntityFrameworkCore;
using Guanfu.Application;
using Guanfu.Application.Services;
using Guanfu.Domain;
using Guanfu.Infrastructure;
using Guanfu.Mcp;

namespace Guanfu.Tests;

/// <summary>
/// 审批闸门。
///
/// 核心承诺：**一条审批只能执行一次，而且只能执行当初批的那件事**。
///
/// 当前数据库写入仍通过同一道审批闸门，旧工具的审批记录也必须与新工具隔离。
/// </summary>
public class ApprovalGateTests
{
    private const string Sql = "UPDATE dbo.Orders SET Status = 1";

    private static Task<ApprovalGateResult> AcquireAsync(
        GuanfuTestHost host, Guid projectId, Guid approvalId, string payload = Sql) =>
        host.Gate.AcquireAsync(
            "db_execute", "db.write", payload, "数据库写入", "tester", null,
            projectId, approvalId, waitSeconds: 1);

    private static async Task<Guid> ApproveAsync(
        GuanfuTestHost host, Guid projectId, string tool = "db_execute", string kind = "db.write")
    {
        var request = await host.Approvals.RequestAsync(tool, kind, Sql, "待审操作", projectId: projectId);
        await host.Approvals.DecideAsync(request.Id, approve: true, decidedBy: "tester");
        return request.Id;
    }

    [Fact]
    public async Task 批过的审批不能换SQL复用()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var approvalId = await ApproveAsync(host, project.Id);

        var result = await AcquireAsync(host, project.Id, approvalId, Sql.Replace("= 1", "= 2"));

        Assert.False(result.Approved);
        Assert.Contains("不一致", result.Message);
        Assert.Equal("Approved", (await host.Approvals.GetAsync(approvalId))!.Status);
    }

    [Fact]
    public async Task 旧工具审批不能拿去执行数据库写入()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var approvalId = await ApproveAsync(host, project.Id, "shell_run", "shell.write");

        var result = await AcquireAsync(host, project.Id, approvalId);

        Assert.False(result.Approved);
        Assert.Contains("shell_run", result.Message);
    }

    [Fact]
    public async Task 批过的审批不能跨项目复用()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var other = await host.Projects.CreateAsync("Q");
        var approvalId = await ApproveAsync(host, project.Id);

        var result = await AcquireAsync(host, other.Id, approvalId);

        Assert.False(result.Approved);
        Assert.Contains("别的项目", result.Message);
    }

    [Fact]
    public async Task 一条审批只能执行一次()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var approvalId = await ApproveAsync(host, project.Id);

        Assert.True((await AcquireAsync(host, project.Id, approvalId)).Approved);
        await host.Gate.CompleteAsync(approvalId, "已完成");

        Assert.False((await AcquireAsync(host, project.Id, approvalId)).Approved);
    }

    [Fact]
    public async Task 并发执行只有一次能过()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var approvalId = await ApproveAsync(host, project.Id);

        var results = await Task.WhenAll(
            AcquireAsync(host, project.Id, approvalId),
            AcquireAsync(host, project.Id, approvalId));

        Assert.Single(results.Where(r => r.Approved));
    }

    [Fact]
    public async Task 过期审批不能执行()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var approvalId = await ApproveAsync(host, project.Id);
        host.Clock.Advance(TimeSpan.FromHours(2));

        Assert.False((await AcquireAsync(host, project.Id, approvalId)).Approved);
    }

    [Fact]
    public async Task 过期状态会真的落库()
    {
        using var host = new GuanfuTestHost();

        var approval = await host.Approvals.RequestAsync(
            "db_execute", "db.write", Sql, "摘要", ttlMinutes: 1);

        host.Clock.Advance(TimeSpan.FromMinutes(2));

        var dto = await host.Approvals.GetAsync(approval.Id);
        Assert.Equal("Expired", dto!.Status);

        // 关键：库里也得是 Expired，不能永远停在 Pending
        var row = await host.Db.Approvals.AsNoTracking().FirstAsync(a => a.Id == approval.Id);
        Assert.Equal(ApprovalStatus.Expired, row.Status);
    }

    [Fact]
    public async Task 待审列表里不会留着过期单子()
    {
        using var host = new GuanfuTestHost();

        await host.Approvals.RequestAsync("db_execute", "db.write", Sql, "摘要", ttlMinutes: 1);
        host.Clock.Advance(TimeSpan.FromMinutes(2));

        var pending = await host.Approvals.ListAsync(ApprovalStatus.Pending);

        Assert.Empty(pending);
    }

    [Fact]
    public async Task 两个人同时决定只有一个成功()
    {
        using var host = new GuanfuTestHost();

        var approval = await host.Approvals.RequestAsync(
            "db_execute", "db.write", Sql, "摘要");

        await Assert.ThrowsAsync<GuanfuException>(
            () => Task.WhenAll(
                host.Approvals.DecideAsync(approval.Id, true, "甲"),
                host.Approvals.DecideAsync(approval.Id, false, "乙", "不行")));

        var row = await host.Db.Approvals.AsNoTracking().FirstAsync(a => a.Id == approval.Id);
        Assert.NotEqual(ApprovalStatus.Pending, row.Status);
    }

    // ---- 会话级写授权 ----
    //
    // 人点头时勾一下「本会话内对同一数据库的写免逐条审批」，同一会话里的写就不用再来回问。
    // 口径一点不能松：换个会话照样要批、撤销后照样要批、认不出的语句照样要批。

    /// <summary>假 SQL 执行器：不连真库，只记执行了哪些语句。</summary>
    private sealed class FakeSqlRunner : ISqlCommandRunner
    {
        public List<string> Executed { get; } = new();

        /// <summary>执行时的钩子（并发场景用来让两次调用对上时间）。</summary>
        public Action? OnExecute { get; init; }

        public SqlStatementAnalysis Analyze(string sql) => SqlStatementClassifier.Classify(sql);

        public Task<SqlQueryResult> QueryAsync(
            DbConnectionConfig config, string sql, int maxRows = 200, CancellationToken cancellationToken = default)
            => Task.FromResult(new SqlQueryResult([], [], false, maxRows, TimeSpan.Zero));

        public Task<SqlExecResult> ExecuteAsync(
            DbConnectionConfig config, string sql, CancellationToken cancellationToken = default)
        {
            Executed.Add(sql);
            OnExecute?.Invoke();
            return Task.FromResult(new SqlExecResult(1, TimeSpan.Zero));
        }

        public Task<DbSchemaResult> GetSchemaAsync(
            DbConnectionConfig config, string? schemaName = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new DbSchemaResult([]));
    }

    /// <summary>
    /// 假的作用域解析器：固定项目与会话。
    ///
    /// 会话 id 就是授权挂在谁头上的依据 —— 换它就等于换个人。
    /// </summary>
    private sealed class FakeScopeResolver(Guid projectId, Guid? sessionId) : IProjectScopeResolver
    {
        public Task<ProjectScope> ResolveAsync(
            Guid? explicitProjectId, CancellationToken cancellationToken = default)
            => Task.FromResult(Scope());

        public Task<ProjectScope?> ResolveOrNullAsync(
            Guid? explicitProjectId, CancellationToken cancellationToken = default)
            => Task.FromResult<ProjectScope?>(Scope());

        private ProjectScope Scope() => new(projectId, "P", sessionId, null, "test-agent");
    }

    private static async Task<(GuanfuTestHost Host, Guid ProjectId, Guid ConnectionId)> NewProjectAsync()
    {
        var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var connection = await host.DbConnections.CreateAsync(
            project.Id, "c", "srv", "db", "u", "p");

        return (host, project.Id, connection.Id);
    }

    /// <summary>给某个会话配一套工具（授权服务、审批服务、闸门、工具都连着）。</summary>
    private static (SessionWriteGrantService Grants, ApprovalService Approvals, DatabaseMcpTools Tools, FakeSqlRunner Runner)
        NewTools(GuanfuTestHost host, Guid projectId, Guid? sessionId, FakeSqlRunner? runner = null)
    {
        var grants = new SessionWriteGrantService(host.Db, host.Clock);
        var approvals = new ApprovalService(host.Db, host.Clock, sessionGrants: grants);
        var gate = new ApprovalGate(approvals);
        runner ??= new FakeSqlRunner();
        var tools = new DatabaseMcpTools(
            host.DbConnections, runner, gate, approvals, host.Audit, host.Clock,
            scopeResolver: new FakeScopeResolver(projectId, sessionId),
            sessionGrants: grants,
            dbCalls: new DbCallService(host.Db, host.Clock));

        return (grants, approvals, tools, runner);
    }

    /// <summary>在指定的 context 上配一套工具（并发场景要各用各的 context）。</summary>
    private static DatabaseMcpTools NewToolsOn(
        IAppDbContext db,
        GuanfuTestHost host,
        Guid projectId,
        Guid? sessionId,
        FakeSqlRunner runner)
    {
        var grants = new SessionWriteGrantService(db, host.Clock);
        var approvals = new ApprovalService(db, host.Clock, sessionGrants: grants);
        var connections = new DbConnectionService(db, new GuanfuTestHost.FakeSecretProtector(), host.DbProbe);
        var audit = new ToolAuditService(db, host.Clock);

        return new DatabaseMcpTools(
            connections, runner, new ApprovalGate(approvals), approvals, audit, host.Clock,
            scopeResolver: new FakeScopeResolver(projectId, sessionId),
            sessionGrants: grants);
    }

    /// <summary>写一条 → 等人批 → 批的时候勾上「授权本会话」。返回授权 id。</summary>
    private static async Task<Guid> ApproveWithGrantAsync(
        ApprovalService approvals,
        DatabaseMcpTools tools,
        Guid projectId,
        string sql)
    {
        var pending = await tools.ExecuteAsync(projectId, sql, waitSeconds: 1);
        Assert.Equal("Pending", pending.ApprovalStatus);

        var decided = await approvals.DecideAsync(
            pending.ApprovalId, approve: true, decidedBy: "tester", grantSessionWrites: true);

        Assert.NotNull(decided.SessionGrantId);
        Assert.Contains("已授权", decided.SessionGrantNote);

        return decided.SessionGrantId!.Value;
    }

    [Fact]
    public async Task 同一会话同一指纹第二次不再产生新待审直接执行()
    {
        var (host, projectId, _) = await NewProjectAsync();
        using var hostScope = host;
        var sessionId = Guid.NewGuid();
        var (grants, approvals, tools, runner) = NewTools(host, projectId, sessionId);

        await ApproveWithGrantAsync(approvals, tools, projectId, Sql);

        // 同一条 SQL 再来一次：授权在，不再等人点头，直接执行
        var second = await tools.ExecuteAsync(projectId, Sql);

        Assert.True(second.Ok, second.Message);
        Assert.Contains("会话级授权", second.Message);
        Assert.Single(runner.Executed);

        // 关键：没有新的待审单
        var pending = await host.Approvals.ListAsync(ApprovalStatus.Pending);
        Assert.Empty(pending);
    }

    [Fact]
    public async Task 同一会话里不同的写也不用再等审批()
    {
        var (host, projectId, _) = await NewProjectAsync();
        using var hostScope = host;
        var sessionId = Guid.NewGuid();
        var (grants, approvals, tools, runner) = NewTools(host, projectId, sessionId);

        await ApproveWithGrantAsync(approvals, tools, projectId, Sql);

        var other = await tools.ExecuteAsync(projectId, "UPDATE dbo.Orders SET v = 2");

        Assert.True(other.Ok, other.Message);
        // 第一次只是申请了审批（没执行），授权后这一条才真跑
        Assert.Single(runner.Executed);
        Assert.Equal("UPDATE dbo.Orders SET v = 2", runner.Executed[0]);
        Assert.Empty(await host.Approvals.ListAsync(ApprovalStatus.Pending));
    }

    [Fact]
    public async Task 换会话仍然要审批()
    {
        var (host, projectId, _) = await NewProjectAsync();
        using var hostScope = host;
        var sessionId = Guid.NewGuid();
        var (grants, approvals, tools, runner) = NewTools(host, projectId, sessionId);

        await ApproveWithGrantAsync(approvals, tools, projectId, Sql);

        // 换一条会话 —— 授权不认它
        var (otherGrants, otherApprovals, otherTools, otherRunner) = NewTools(host, projectId, Guid.NewGuid());
        var result = await otherTools.ExecuteAsync(projectId, Sql, waitSeconds: 1);

        Assert.False(result.Ok);
        Assert.Equal("Pending", result.ApprovalStatus);
        Assert.Empty(otherRunner.Executed);
    }

    [Fact]
    public async Task 授权撤销后回到逐条审批()
    {
        var (host, projectId, _) = await NewProjectAsync();
        using var hostScope = host;
        var sessionId = Guid.NewGuid();
        var (grants, approvals, tools, runner) = NewTools(host, projectId, sessionId);

        var grantId = await ApproveWithGrantAsync(approvals, tools, projectId, Sql);

        var revoked = await grants.RevokeAsync(grantId, "tester");
        Assert.NotNull(revoked);
        Assert.False(revoked!.IsActive);

        var result = await tools.ExecuteAsync(projectId, Sql, waitSeconds: 1);

        Assert.False(result.Ok);
        Assert.Equal("Pending", result.ApprovalStatus);
        Assert.Empty(runner.Executed); // 撤销后没有一条真的跑过
    }

    [Fact]
    public async Task 授权过期后回到逐条审批()
    {
        var (host, projectId, _) = await NewProjectAsync();
        using var hostScope = host;
        var sessionId = Guid.NewGuid();
        var (grants, approvals, tools, runner) = NewTools(host, projectId, sessionId);

        await ApproveWithGrantAsync(approvals, tools, projectId, Sql);

        // 授权默认 60 分钟 —— 过期后不再认
        host.Clock.Advance(TimeSpan.FromMinutes(61));

        var result = await tools.ExecuteAsync(projectId, Sql, waitSeconds: 1);

        Assert.False(result.Ok);
        Assert.Equal("Pending", result.ApprovalStatus);
        Assert.Empty(runner.Executed);
    }

    [Fact]
    public async Task 认不出的语句即使有授权也仍然要审批()
    {
        var (host, projectId, _) = await NewProjectAsync();
        using var hostScope = host;
        var sessionId = Guid.NewGuid();
        var (grants, approvals, tools, runner) = NewTools(host, projectId, sessionId);

        await ApproveWithGrantAsync(approvals, tools, projectId, Sql);

        // 跨库写：写目标认不出来 —— 认错表等于开了一扇不要审批的门
        var result = await tools.ExecuteAsync(projectId, "UPDATE OtherDb.dbo.Orders SET v = 1", waitSeconds: 1);

        Assert.False(result.Ok);
        Assert.Equal("Pending", result.ApprovalStatus);
        Assert.Empty(runner.Executed);
    }

    [Fact]
    public async Task 并发下授权执行各自留痕()
    {
        var (host, projectId, _) = await NewProjectAsync();
        using var hostScope = host;
        var sessionId = Guid.NewGuid();
        var (grants, approvals, tools, runner) = NewTools(host, projectId, sessionId);

        await ApproveWithGrantAsync(approvals, tools, projectId, Sql);

        // 两个上下文（各一份 DbContext），免得并发时撞在同一个 context 上
        var options = new DbContextOptionsBuilder<GuanfuDbContext>()
            .UseSqlite(host.Db.Database.GetDbConnection())
            .Options;

        using var second = new GuanfuDbContext(options);

        var runnerA = new FakeSqlRunner();
        var runnerB = new FakeSqlRunner();
        var toolsA = NewToolsOn(host.Db, host, projectId, sessionId, runnerA);
        var toolsB = NewToolsOn(second, host, projectId, sessionId, runnerB);

        await Task.WhenAll(
            toolsA.ExecuteAsync(projectId, "UPDATE dbo.Orders SET v = 3"),
            toolsB.ExecuteAsync(projectId, "UPDATE dbo.Orders SET v = 4"));

        Assert.Single(runnerA.Executed);
        Assert.Single(runnerB.Executed);

        // 两次执行各自留痕（审计里能查到「谁在什么时候写了」），记的是授权号
        var audits = await host.Audit.ListAsync(toolName: "db_execute", projectId: projectId, limit: 50);
        var granted = audits.Where(a => a.RequiredApproval && a.Outcome == "success").ToList();
        Assert.Equal(2, granted.Count);
        Assert.All(granted, a => Assert.NotNull(a.SessionWriteGrantId));
    }

    [Fact]
    public async Task 按授权执行的写记的是授权号而不是来源审批()
    {
        var (host, projectId, _) = await NewProjectAsync();
        using var hostScope = host;
        var sessionId = Guid.NewGuid();
        var (grants, approvals, tools, runner) = NewTools(host, projectId, sessionId);

        var grantId = await ApproveWithGrantAsync(approvals, tools, projectId, Sql);
        var result = await tools.ExecuteAsync(projectId, "UPDATE dbo.Orders SET v = 9");

        Assert.True(result.Ok, result.Message);

        // 人批的是另一条 SQL：这次写不能挂到那条审批上，挂的是授权
        var row = Assert.Single(
            await host.Audit.ListAsync(toolName: "db_execute", projectId: projectId, limit: 50),
            a => a.Outcome == "success");
        Assert.Equal(grantId, row.SessionWriteGrantId);
        Assert.True(row.RequiredApproval);
        Assert.Null(row.ApprovalId);
        Assert.Contains("按会话级授权执行", row.ResultSummary);

        var call = Assert.Single(
            (await new DbCallService(host.Db, host.Clock).ListAsync(projectId: projectId)).Rows,
            r => r.Outcome == "success");
        Assert.Equal(grantId, call.SessionWriteGrantId);
        Assert.Null(call.ApprovalId);

        // 授权号进了哈希：拿到库文件的人改它，链报断裂
        Assert.True((await host.Audit.VerifyChainAsync()).Intact);
        await host.Db.Database.ExecuteSqlRawAsync(
            "UPDATE tool_call_audit SET SessionWriteGrantId = {0}", Guid.NewGuid().ToString());
        Assert.False((await host.Audit.VerifyChainAsync()).Intact);
    }

    [Fact]
    public async Task 调用方在执行之后断开_按授权的写照样留账()
    {
        var (host, projectId, _) = await NewProjectAsync();
        using var hostScope = host;
        var sessionId = Guid.NewGuid();
        var (_, approvals, tools, _) = NewTools(host, projectId, sessionId);

        await ApproveWithGrantAsync(approvals, tools, projectId, Sql);

        // SQL 下发之后调用方断开：执行器跑完的那一刻 token 已经取消了
        using var cts = new CancellationTokenSource();
        var cancelling = new FakeSqlRunner { OnExecute = cts.Cancel };
        var (_, _, cancelledTools, _) = NewTools(host, projectId, sessionId, cancelling);

        var result = await cancelledTools.ExecuteAsync(
            projectId, "UPDATE dbo.Orders SET v = 5", cancellationToken: cts.Token);

        // 写已经生效：结果是成功，账也在
        Assert.True(result.Ok, result.Message);
        var row = Assert.Single(
            await host.Audit.ListAsync(toolName: "db_execute", projectId: projectId, limit: 50),
            a => a.Outcome == "success");
        Assert.NotNull(row.SessionWriteGrantId);
        Assert.Single(
            (await new DbCallService(host.Db, host.Clock).ListAsync(projectId: projectId)).Rows,
            r => r.Outcome == "success");
    }

    [Fact]
    public async Task 调用方在执行之后断开_审批过的写照样记成功()
    {
        var (host, projectId, _) = await NewProjectAsync();
        using var hostScope = host;
        var sessionId = Guid.NewGuid();
        var (_, approvals, tools, _) = NewTools(host, projectId, sessionId);

        var pending = await tools.ExecuteAsync(projectId, Sql, waitSeconds: 1);
        await approvals.DecideAsync(pending.ApprovalId, approve: true, decidedBy: "tester");

        using var cts = new CancellationTokenSource();
        var cancelling = new FakeSqlRunner { OnExecute = cts.Cancel };
        var (_, _, cancelledTools, _) = NewTools(host, projectId, sessionId, cancelling);

        var result = await cancelledTools.ExecuteAsync(
            projectId, Sql, approvalId: pending.ApprovalId, cancellationToken: cts.Token);

        // 以前这一下会掉进 catch：成功的写被记成「执行失败」，账还可能写不出来
        Assert.True(result.Ok, result.Message);
        var row = Assert.Single(
            await host.Audit.ListAsync(toolName: "db_execute", projectId: projectId, limit: 50),
            a => a.Outcome is "success" or "error");
        Assert.Equal("success", row.Outcome);
        Assert.Equal(pending.ApprovalId, row.ApprovalId);
        Assert.Contains("影响 1 行", (await host.Approvals.GetAsync(pending.ApprovalId))!.ResultSummary);
    }
}
