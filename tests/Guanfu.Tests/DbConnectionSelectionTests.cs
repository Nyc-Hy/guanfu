using System.Text.Json;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;
using Guanfu.Infrastructure;
using Guanfu.Mcp;

namespace Guanfu.Tests;

/// <summary>
/// 选库（2026-12-08 外部实测的两条）：
/// - db_execute 以前锁死在项目的默认连接上 —— 双库的活（SIT / UAT）第二个库完全写不了，
///   会话级授权也只对默认库生效。现在写操作与 db_query 同一套选库参数，审批与授权绑在所选的连接上；
/// - 默认连接建完就改不了。现在能在连接管理页换（与新建连接同权，REST 要人工凭证）。
/// </summary>
public class DbConnectionSelectionTests
{
    private const string Sql = "UPDATE dbo.Orders SET v = 1";

    /// <summary>假 SQL 执行器：不连真库，只记每一条是在哪个连接上执行的。</summary>
    private sealed class FakeSqlRunner : ISqlCommandRunner
    {
        public List<Guid> ExecutedConnections { get; } = new();

        public SqlStatementAnalysis Analyze(string sql) => SqlStatementClassifier.Classify(sql);

        public Task<SqlQueryResult> QueryAsync(
            DbConnectionConfig config, string sql, int maxRows = 200, CancellationToken cancellationToken = default)
            => Task.FromResult(new SqlQueryResult([], [], false, maxRows, TimeSpan.Zero));

        public Task<SqlExecResult> ExecuteAsync(
            DbConnectionConfig config, string sql, CancellationToken cancellationToken = default)
        {
            ExecutedConnections.Add(config.Id);
            return Task.FromResult(new SqlExecResult(1, TimeSpan.Zero));
        }

        public Task<DbSchemaResult> GetSchemaAsync(
            DbConnectionConfig config, string? schemaName = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new DbSchemaResult([]));
    }

    /// <summary>固定的会话：授权挂在哪条会话上，靠它区分。</summary>
    private sealed class FakeScopeResolver(Guid projectId, Guid sessionId) : IProjectScopeResolver
    {
        public Task<ProjectScope> ResolveAsync(Guid? explicitProjectId, CancellationToken cancellationToken = default)
            => Task.FromResult(Scope());

        public Task<ProjectScope?> ResolveOrNullAsync(Guid? explicitProjectId, CancellationToken cancellationToken = default)
            => Task.FromResult<ProjectScope?>(Scope());

        private ProjectScope Scope() => new(projectId, "P", sessionId, null, "test-agent");
    }

    private static DatabaseMcpTools NewTools(GuanfuTestHost host, FakeSqlRunner runner)
        => new(host.DbConnections, runner, host.Gate, host.Approvals, host.Audit, host.Clock);

    /// <summary>一个项目两个库：UAT 是默认，SIT 不是。</summary>
    private static async Task<(Guid ProjectId, DbConnectionConfig Uat, DbConnectionConfig Sit)> TwoDatabasesAsync(
        GuanfuTestHost host)
    {
        var project = await host.Projects.CreateAsync("双库");
        var uat = await host.DbConnections.CreateAsync(project.Id, "UAT", "srv-uat", "uat", null, null);
        var sit = await host.DbConnections.CreateAsync(project.Id, "CEP-SIT", "srv-sit", "sit", null, null, isDefault: false);

        return (project.Id, uat, sit);
    }

    private static Guid BoundConnection(ApprovalDto approval)
    {
        using var doc = JsonDocument.Parse(approval.Payload);
        return doc.RootElement.GetProperty("connectionId").GetGuid();
    }

    /// <summary>取一条审批；取不到直接判失败（下面每条测试里它都该在）。</summary>
    private static async Task<ApprovalDto> ApprovalAsync(ApprovalService approvals, Guid id)
    {
        var approval = await approvals.GetAsync(id);
        Assert.NotNull(approval);
        return approval!;
    }

    // ---- db_execute 选库 ----

    [Fact]
    public async Task 写操作可以选非默认库_审批单绑的是所选的连接()
    {
        using var host = new GuanfuTestHost();
        var (projectId, uat, sit) = await TwoDatabasesAsync(host);
        var runner = new FakeSqlRunner();
        var tools = NewTools(host, runner);

        var byName = await tools.ExecuteAsync(projectId, Sql, connectionName: "cep-sit", waitSeconds: 1);
        var byId = await tools.ExecuteAsync(projectId, Sql, connectionId: sit.Id, waitSeconds: 1);
        var byDefault = await tools.ExecuteAsync(projectId, Sql, waitSeconds: 1);

        Assert.Equal("Pending", byName.ApprovalStatus);
        Assert.Equal("Pending", byId.ApprovalStatus);
        Assert.Equal("Pending", byDefault.ApprovalStatus);
        Assert.Empty(runner.ExecutedConnections);

        var approvals = host.Approvals;
        Assert.Equal(sit.Id, BoundConnection(await ApprovalAsync(approvals, byName.ApprovalId)));
        Assert.Equal(sit.Id, BoundConnection(await ApprovalAsync(approvals, byId.ApprovalId)));
        Assert.Equal(uat.Id, BoundConnection(await ApprovalAsync(approvals, byDefault.ApprovalId)));

        // 审批摘要上写着目标库 —— 人批的时候才知道自己在批哪个库
        Assert.Contains("srv-sit/sit", (await ApprovalAsync(approvals, byName.ApprovalId)).Summary);
    }

    [Fact]
    public async Task 审批不能换连接续跑_换了连接的那次不消费审批()
    {
        using var host = new GuanfuTestHost();
        var (projectId, uat, sit) = await TwoDatabasesAsync(host);
        var runner = new FakeSqlRunner();
        var tools = NewTools(host, runner);

        var pending = await tools.ExecuteAsync(projectId, Sql, connectionName: "CEP-SIT", waitSeconds: 1);
        await host.Approvals.DecideAsync(pending.ApprovalId, approve: true, decidedBy: "人");

        // 省略连接 = 取默认连接（UAT）：默认连接没变，但它不是审批时绑的 SIT
        var byDefault = await tools.ExecuteAsync(projectId, Sql, approvalId: pending.ApprovalId);
        Assert.False(byDefault.Ok);
        Assert.Contains("不是审批时绑定的连接", byDefault.Error);
        Assert.Contains("审批还在", byDefault.Error);
        Assert.Empty(runner.ExecutedConnections);

        // 明确指定另一个连接也一样
        var otherWay = await tools.ExecuteAsync(projectId, Sql, approvalId: pending.ApprovalId, connectionId: uat.Id);
        Assert.False(otherWay.Ok);
        Assert.Contains("不是同一个", otherWay.Error);

        // 审批还在（没被这两次白白用掉），带着审批时那个连接续跑就执行了 —— 且执行在 SIT 上
        Assert.Equal("Approved", (await ApprovalAsync(host.Approvals, pending.ApprovalId)).Status);
        var resumed = await tools.ExecuteAsync(projectId, Sql, approvalId: pending.ApprovalId, connectionId: sit.Id);
        Assert.True(resumed.Ok, resumed.Error);
        Assert.Equal(new[] { sit.Id }, runner.ExecutedConnections);
    }

    [Fact]
    public async Task 等人批的这段时间默认连接被换掉_执行前拦下()
    {
        using var host = new GuanfuTestHost();
        var (projectId, uat, sit) = await TwoDatabasesAsync(host);
        var runner = new FakeSqlRunner();
        var tools = NewTools(host, runner);

        var pending = await tools.ExecuteAsync(projectId, Sql, waitSeconds: 1);
        await host.Approvals.DecideAsync(pending.ApprovalId, approve: true, decidedBy: "人");

        // 人批完之后、agent 续跑之前，有人把默认连接换成了 SIT
        await host.DbConnections.SetDefaultAsync(projectId, sit.Id);

        var resumed = await tools.ExecuteAsync(projectId, Sql, approvalId: pending.ApprovalId);
        Assert.False(resumed.Ok);
        Assert.Contains("不是审批时绑定的连接", resumed.Error);
        Assert.Contains("默认连接被换掉", resumed.Error);
        Assert.Empty(runner.ExecutedConnections);

        // 显式带着审批时绑定的那个连接来，还是它 —— 照样能跑
        var explicitResume = await tools.ExecuteAsync(projectId, Sql, approvalId: pending.ApprovalId, connectionId: uat.Id);
        Assert.True(explicitResume.Ok, explicitResume.Error);
        Assert.Equal(new[] { uat.Id }, runner.ExecutedConnections);
    }

    [Fact]
    public async Task 人批的同一刻默认连接被换掉_执行前也要拦下()
    {
        using var host = new GuanfuTestHost();
        var (projectId, uat, sit) = await TwoDatabasesAsync(host);
        var runner = new FakeSqlRunner();
        var tools = NewTools(host, runner);

        // 这一次调用自己在等审批（waitSeconds）：审批批下来、真正执行之前，默认连接被换成了 SIT。
        // 人批的是「在 UAT 上执行」—— 不能顺着换过的默认连接跑到 SIT 上去。
        var waiting = tools.ExecuteAsync(projectId, Sql, waitSeconds: 30);
        IReadOnlyList<ApprovalDto> pendings;
        do
        {
            await Task.Delay(20);
            pendings = await host.Approvals.ListAsync(ApprovalStatus.Pending);
        }
        while (pendings.Count == 0);

        await host.Approvals.DecideAsync(pendings[0].Id, approve: true, decidedBy: "人");
        await host.DbConnections.SetDefaultAsync(projectId, sit.Id);

        var result = await waiting;

        Assert.False(result.Ok);
        Assert.Contains("默认连接已变化", result.Error);
        Assert.Contains("审批已消费", result.Message);
        Assert.Empty(runner.ExecutedConnections);
    }

    [Fact]
    public async Task 把连接名误填进callerId时写操作不落到默认库()
    {
        using var host = new GuanfuTestHost();
        var (projectId, _, _) = await TwoDatabasesAsync(host);
        var runner = new FakeSqlRunner();
        var tools = NewTools(host, runner);

        var confused = await tools.ExecuteAsync(projectId, Sql, callerId: "CEP-SIT", waitSeconds: 1);

        // 写错库比查错库更糟：连审批单都不该建出来
        Assert.False(confused.Ok);
        Assert.Contains("connectionName", confused.Error);
        Assert.Empty(await host.Approvals.ListAsync(ApprovalStatus.Pending));

        // 正当的调用方标识照常走默认库
        var plain = await tools.ExecuteAsync(projectId, Sql, callerId: "agent-1", waitSeconds: 1);
        Assert.Equal("Pending", plain.ApprovalStatus);
    }

    [Fact]
    public async Task 选不到的连接明说_不回退到默认库()
    {
        using var host = new GuanfuTestHost();
        var (projectId, uat, _) = await TwoDatabasesAsync(host);
        var other = await host.Projects.CreateAsync("别的项目");
        var foreign = await host.DbConnections.CreateAsync(other.Id, "OTHER", "srv-other", "other", null, null);
        var runner = new FakeSqlRunner();
        var tools = NewTools(host, runner);

        var missing = await tools.ExecuteAsync(projectId, Sql, connectionName: "missing", waitSeconds: 1);
        var crossed = await tools.ExecuteAsync(projectId, Sql, connectionId: foreign.Id, waitSeconds: 1);
        var both = await tools.ExecuteAsync(projectId, Sql, connectionId: uat.Id, connectionName: "UAT", waitSeconds: 1);

        Assert.False(missing.Ok);
        Assert.Contains("找不到连接", missing.Error);
        Assert.False(crossed.Ok);
        Assert.Contains("connectionId", crossed.Error);
        Assert.False(both.Ok);
        Assert.Contains("请选择一个", both.Error);

        // 一个待审都没建出来：选库选错了不该留下任何审批
        Assert.Equal("Pending", (await tools.ExecuteAsync(projectId, Sql, waitSeconds: 1)).ApprovalStatus);
        Assert.Single(await host.Approvals.ListAsync(ApprovalStatus.Pending));
    }

    [Fact]
    public async Task 表级规则跟着所选的连接走()
    {
        using var host = new GuanfuTestHost();
        var (projectId, uat, sit) = await TwoDatabasesAsync(host);
        var runner = new FakeSqlRunner();
        var tools = NewTools(host, runner);

        // 默认连接（UAT）上 Orders 免审批写；SIT 上 Orders 禁止写
        await host.DbConnections.AddRuleAsync(uat.Id, "dbo", "Orders", allowRead: true, writeRequiresApproval: false);
        await host.DbConnections.AddRuleAsync(sit.Id, "dbo", "Orders", allowRead: true, writeForbidden: true);

        // 在 UAT 上免审批：以前这条规则等于给整个项目的写开了门
        var onUat = await tools.ExecuteAsync(projectId, Sql);
        Assert.True(onUat.Ok, onUat.Message);
        Assert.Equal(new[] { uat.Id }, runner.ExecutedConnections);

        // 同一条 SQL 选了 SIT：那边的禁写照样拦 —— 免审批是别的连接的事
        var onSit = await tools.ExecuteAsync(projectId, Sql, connectionName: "CEP-SIT");
        Assert.False(onSit.Ok);
        Assert.Contains("禁止写", onSit.Error);
        Assert.Single(runner.ExecutedConnections);
    }

    [Fact]
    public async Task 没有默认连接时说清楚该怎么办()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("只有非默认的库");
        var only = await host.DbConnections.CreateAsync(project.Id, "SIT", "srv-sit", "sit", null, null, isDefault: false);
        var empty = await host.Projects.CreateAsync("没配库");
        var runner = new FakeSqlRunner();
        var tools = NewTools(host, runner);

        var noDefault = await tools.ExecuteAsync(project.Id, Sql, waitSeconds: 1);
        Assert.False(noDefault.Ok);
        Assert.Contains("没有默认数据库连接", noDefault.Error);

        var none = await tools.ExecuteAsync(empty.Id, Sql, waitSeconds: 1);
        Assert.False(none.Ok);
        Assert.Contains("没有配置数据库连接", none.Error);

        // 指定了连接就不依赖默认
        var explicitOne = await tools.ExecuteAsync(project.Id, Sql, connectionId: only.Id, waitSeconds: 1);
        Assert.Equal("Pending", explicitOne.ApprovalStatus);
    }

    // ---- 会话级授权跟着所选的连接走 ----

    [Fact]
    public async Task 会话级授权不跨连接()
    {
        using var host = new GuanfuTestHost();
        var (projectId, uat, sit) = await TwoDatabasesAsync(host);
        var sessionId = Guid.NewGuid();

        var grants = new SessionWriteGrantService(host.Db, host.Clock);
        var approvals = new ApprovalService(host.Db, host.Clock, sessionGrants: grants);
        var runner = new FakeSqlRunner();
        var tools = new DatabaseMcpTools(
            host.DbConnections, runner, new ApprovalGate(approvals), approvals, host.Audit, host.Clock,
            scopeResolver: new FakeScopeResolver(projectId, sessionId),
            sessionGrants: grants);

        // 在默认连接（UAT）上人批了一次并勾了「授权本会话」
        var pending = await tools.ExecuteAsync(projectId, Sql, waitSeconds: 1);
        Assert.Equal("Pending", pending.ApprovalStatus);
        await approvals.DecideAsync(pending.ApprovalId, approve: true, decidedBy: "人", grantSessionWrites: true);

        // 同一会话、同一条 SQL，选了 SIT：授权是给 UAT 的，这儿照样要批
        var onSit = await tools.ExecuteAsync(projectId, Sql, connectionName: "CEP-SIT", waitSeconds: 1);
        Assert.False(onSit.Ok);
        Assert.Equal("Pending", onSit.ApprovalStatus);
        Assert.Empty(runner.ExecutedConnections);

        // 给 SIT 也批一次并授权之后，SIT 上的写免逐条审批；UAT 上的照旧
        await approvals.DecideAsync(onSit.ApprovalId, approve: true, decidedBy: "人", grantSessionWrites: true);
        var sitAgain = await tools.ExecuteAsync(projectId, Sql, connectionId: sit.Id);
        var uatAgain = await tools.ExecuteAsync(projectId, Sql);
        var uatById = await tools.ExecuteAsync(projectId, Sql, connectionId: uat.Id);

        Assert.True(sitAgain.Ok, sitAgain.Message);
        Assert.True(uatAgain.Ok, uatAgain.Message);
        Assert.True(uatById.Ok, uatById.Message);
        Assert.Equal(new[] { sit.Id, uat.Id, uat.Id }, runner.ExecutedConnections);
        Assert.Empty(await approvals.ListAsync(ApprovalStatus.Pending));
    }

    // ---- 设为默认 ----

    [Fact]
    public async Task 设为默认后原来那个让位()
    {
        using var host = new GuanfuTestHost();
        var (projectId, uat, sit) = await TwoDatabasesAsync(host);

        var updated = await host.DbConnections.SetDefaultAsync(projectId, sit.Id);

        Assert.True(updated.IsDefault);
        var list = await host.DbConnections.ListAsync(projectId);
        Assert.False(list.Single(c => c.Id == uat.Id).IsDefault);
        Assert.True(list.Single(c => c.Id == sit.Id).IsDefault);
        Assert.Single(list.Where(c => c.IsDefault));

        // agent 不指定连接时取到的就是新默认
        var resolved = await host.DbConnections.GetAsync(projectId);
        Assert.Equal(sit.Id, resolved!.Id);
    }

    [Fact]
    public async Task 已经是默认的再设一次不报错_仍然只有一个默认()
    {
        using var host = new GuanfuTestHost();
        var (projectId, _, sit) = await TwoDatabasesAsync(host);
        await host.DbConnections.SetDefaultAsync(projectId, sit.Id);

        var again = await host.DbConnections.SetDefaultAsync(projectId, sit.Id);

        Assert.True(again.IsDefault);
        var list = await host.DbConnections.ListAsync(projectId);
        Assert.Single(list.Where(c => c.IsDefault));
    }

    [Fact]
    public async Task 设为默认只认本项目自己的连接()
    {
        using var host = new GuanfuTestHost();
        var (projectId, uat, _) = await TwoDatabasesAsync(host);
        var other = await host.Projects.CreateAsync("别的项目");
        var foreign = await host.DbConnections.CreateAsync(other.Id, "OTHER", "srv-other", "other", null, null);

        await Assert.ThrowsAsync<NotFoundException>(
            () => host.DbConnections.SetDefaultAsync(projectId, foreign.Id));

        // 原来的默认没动
        Assert.True((await host.DbConnections.GetAsync(projectId))!.IsDefault);
        Assert.Equal(uat.Id, (await host.DbConnections.GetAsync(projectId))!.Id);
    }
}
