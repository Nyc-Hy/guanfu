using System.Text.Json;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;
using Guanfu.Mcp;
using Microsoft.EntityFrameworkCore;

namespace Guanfu.Tests;

/// <summary>
/// 流水上的「是谁做的」。
///
/// 以前只认调用方自报的 actor / author —— 不传就是空的。而审计、认领、绑会话
/// 早就按「agent 凭证说了算」解析身份：同一次调用，审计里说得出是谁，流水上是空的（BUG-004）。
///
/// 这里把 5 个写流水的入口各走一遍，断言它们记下的都是同一个人 ——
/// 流水、计划、产物、测试记录不许各说各的。
/// </summary>
public sealed class EventActorTests
{
    // ---- 服务层：凭证说了算 ----

    [Fact]
    public async Task 带agent凭证时不报操作人记的就是凭证里的agent()
    {
        var rig = await NewRigAsync(new FakeCaller(credential: AgentCredential("agent-a")));
        using var _ = rig.Host;

        var recorded = await ThroughServiceAsync(rig, reported: null);

        Assert.All(recorded, entry => Assert.Equal("agent-a", entry.Value));
    }

    [Fact]
    public async Task 带agent凭证时自报的名字不能冒充别人()
    {
        // 参数和请求头都是自报的，谁都能填「我是别人」—— 不能当身份用
        var rig = await NewRigAsync(
            new FakeCaller(credential: AgentCredential("agent-a"), headerAgent: "header-impostor"));
        using var _ = rig.Host;

        var recorded = await ThroughServiceAsync(rig, reported: "impostor");

        Assert.All(recorded, entry => Assert.Equal("agent-a", entry.Value));
    }

    [Theory]
    // 界面上人点的（TaskDetail / ProjectBoard 显式传的）
    [InlineData("human")]
    // 脚本、CI 自己报的
    [InlineData("reported-agent")]
    public async Task 没凭证时自报的名字照旧(string reported)
    {
        var rig = await NewRigAsync(new FakeCaller(headerAgent: "header-agent"));
        using var _ = rig.Host;

        var recorded = await ThroughServiceAsync(rig, reported);

        Assert.All(recorded, entry => Assert.Equal(reported, entry.Value));
    }

    [Fact]
    public async Task 成员凭证下不压过自报的名字()
    {
        // owner 拿人工凭证跑他的 agent：agent 是谁仍由调用方说
        var owner = new CredentialIdentity(
            CredentialKind.Member, "owner", [], "fingerprint", MemberRole: MemberRole.Admin);
        var rig = await NewRigAsync(new FakeCaller(credential: owner, headerAgent: "header-agent"));
        using var _ = rig.Host;

        var recorded = await ThroughServiceAsync(rig, reported: "reported-agent");

        Assert.All(recorded, entry => Assert.Equal("reported-agent", entry.Value));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(CredentialKind.Member)]
    public async Task 不是agent凭证时没自报就按请求头里的agent记(CredentialKind? kind)
    {
        var rig = await NewRigAsync(new FakeCaller(credential: MemberCredential(kind), headerAgent: "header-agent"));
        using var _ = rig.Host;

        var recorded = await ThroughServiceAsync(rig, reported: null);

        Assert.All(recorded, entry => Assert.Equal("header-agent", entry.Value));
    }

    [Fact]
    public async Task 自报的是一串空白也算没报()
    {
        var rig = await NewRigAsync(new FakeCaller(headerAgent: "header-agent"));
        using var _ = rig.Host;

        var recorded = await ThroughServiceAsync(rig, reported: "   ");

        Assert.All(recorded, entry => Assert.Equal("header-agent", entry.Value));
    }

    // ---- 没有身份来源：留空，不编一个 ----

    [Fact]
    public async Task 什么线索都没有才留空()
    {
        var rig = await NewRigAsync(new FakeCaller());
        using var _ = rig.Host;

        var recorded = await ThroughServiceAsync(rig, reported: null);

        Assert.All(recorded, entry => Assert.Null(entry.Value));
    }

    /// <summary>构造时没给身份来源的老调用（界面、测试宿主）行为不变。</summary>
    [Fact]
    public async Task 服务不知道当前调用方时只认自报的名字()
    {
        var host = new GuanfuTestHost();
        using var _ = host;
        var project = await host.Projects.CreateAsync("测试项目");
        var task = await host.Tasks.CreateAsync(project.Id, "老路径的任务");

        await ThroughServiceAsync(host.Tasks, task, reported: null);

        Assert.All(await ReadRecordedAsync(host, task.Id), entry => Assert.Null(entry.Value));
    }

    // ---- MCP 工具层：把会话 / 请求头并进来 ----
    //
    // Claude Code 这类客户端既不传 actor 也不发 X-Guanfu-Agent 头，只靠会话才认得出是谁。

    [Fact]
    public async Task 工具没报操作人时按会话里绑定的agent记()
    {
        var rig = await NewRigAsync(new FakeCaller(sessionAgent: "session-agent"));
        using var _ = rig.Host;

        var recorded = await ThroughMcpToolsAsync(rig, reported: null);

        Assert.All(recorded, entry => Assert.Equal("session-agent", entry.Value));
    }

    [Fact]
    public async Task 工具报了操作人就按报的记()
    {
        var rig = await NewRigAsync(new FakeCaller(sessionAgent: "session-agent"));
        using var _ = rig.Host;

        var recorded = await ThroughMcpToolsAsync(rig, reported: "reported-agent");

        Assert.All(recorded, entry => Assert.Equal("reported-agent", entry.Value));
    }

    [Fact]
    public async Task 没会话也没报时按请求头里的agent记()
    {
        var rig = await NewRigAsync(new FakeCaller(headerAgent: "header-agent"));
        using var _ = rig.Host;

        var recorded = await ThroughMcpToolsAsync(rig, reported: null);

        Assert.All(recorded, entry => Assert.Equal("header-agent", entry.Value));
    }

    [Fact]
    public async Task 带agent凭证时会话和自报都压不过凭证()
    {
        var rig = await NewRigAsync(new FakeCaller(
            credential: AgentCredential("agent-a"), sessionAgent: "session-agent", headerAgent: "header-agent"));
        using var _ = rig.Host;

        var recorded = await ThroughMcpToolsAsync(rig, reported: "reported-agent");

        Assert.All(recorded, entry => Assert.Equal("agent-a", entry.Value));
    }

    [Fact]
    public async Task 工具层也没有任何线索时留空()
    {
        var rig = await NewRigAsync(new FakeCaller());
        using var _ = rig.Host;

        var recorded = await ThroughMcpToolsAsync(rig, reported: null);

        Assert.All(recorded, entry => Assert.Null(entry.Value));
    }

    // ---- 怎么造、怎么走、怎么查 ----

    private static CredentialIdentity AgentCredential(string agentId) => new(
        CredentialKind.Agent,
        agentId,
        [],
        "fingerprint",
        MemberId: Guid.NewGuid(),
        MemberRole: MemberRole.Member,
        MemberName: "张三");

    private static CredentialIdentity? MemberCredential(CredentialKind? kind) => kind is null
        ? null
        : new CredentialIdentity(kind.Value, "owner", [], "fingerprint", MemberRole: MemberRole.Admin);

    /// <summary>
    /// 一个项目、一个任务，外加带身份来源的任务服务和 MCP 工具集。
    /// 两者共用同一个「当前调用方」—— 生产里它们在同一个请求 scope 里，拿到的也是同一个。
    /// </summary>
    private static async Task<Rig> NewRigAsync(FakeCaller caller)
    {
        var host = new GuanfuTestHost();

        // 测试宿主默认的任务服务不带身份来源，这里换成一个带的
        var tasks = new TaskService(host.Db, host.Clock, host.Git, host.Reviews, agentSessions: caller);
        var project = await host.Projects.CreateAsync("测试项目");
        var task = await tasks.CreateAsync(project.Id, "要写流水的任务");

        var tools = new GuanfuMcpTools(
            host.Projects, tasks, host.Approvals, host.Audit, host.Dependencies, host.Exports,
            db: host.Db, sessionAccessor: caller);

        return new Rig(host, tasks, tools, task);
    }

    private sealed record Rig(
        GuanfuTestHost Host, TaskService Tasks, GuanfuMcpTools Tools, TaskSummaryDto Task);

    private static async Task<Dictionary<string, string?>> ThroughServiceAsync(Rig rig, string? reported)
    {
        await ThroughServiceAsync(rig.Tasks, rig.Task, reported);
        return await ReadRecordedAsync(rig.Host, rig.Task.Id);
    }

    private static async Task ThroughServiceAsync(TaskService tasks, TaskSummaryDto task, string? reported)
    {
        await tasks.ChangeStatusAsync(task.Id, TaskStatus.DocsReady, actor: reported);
        await tasks.PostEventAsync(task.Id, "一条备注", actor: reported);
        await tasks.SetPlanAsync(task.Id, "背景", null, null, null, null, reported!);
        await tasks.AddArtifactAsync(task.Id, ArtifactType.Other, "产物", "内容", author: reported);
        await tasks.ReportTestResultAsync(task.Id, total: 3, passed: 3, author: reported);
    }

    private static async Task<Dictionary<string, string?>> ThroughMcpToolsAsync(Rig rig, string? reported)
    {
        var moved = await rig.Tools.UpdateStatusAsync(rig.Task.Id, "DocsReady", actor: reported);
        Assert.True(moved.Ok, moved.Error);

        await rig.Tools.PostEventAsync(rig.Task.Id, "一条备注", actor: reported);
        await rig.Tools.SetPlanAsync(rig.Task.Id, understanding: "理解", author: reported);
        await rig.Tools.AddArtifactAsync(rig.Task.Id, "产物", content: "内容", author: reported);
        await rig.Tools.ReportTestResultAsync(rig.Task.Id, total: 3, passed: 3, author: reported);

        return await ReadRecordedAsync(rig.Host, rig.Task.Id);
    }

    /// <summary>
    /// 查回每处落下的「是谁做的」。键是「入口·位置」——
    /// 流水、载荷、计划、产物、测试记录都查，不许各记各的。
    /// </summary>
    private static async Task<Dictionary<string, string?>> ReadRecordedAsync(GuanfuTestHost host, Guid taskId)
    {
        var events = await host.Db.StatusEvents.AsNoTracking().Where(e => e.TaskId == taskId).ToListAsync();
        var plan = await host.Db.Plans.AsNoTracking().SingleAsync(p => p.TaskId == taskId);
        var artifacts = await host.Db.Artifacts.AsNoTracking().Where(a => a.TaskId == taskId).ToListAsync();
        var testRun = await host.Db.TestRuns.AsNoTracking().SingleAsync(t => t.TaskId == taskId);

        // 创建任务那条也是 status.changed —— 按迁到了哪个状态区分
        StatusEvent EventOf(string type, TaskStatus? to = null) =>
            events.Single(e => e.EventType == type && e.ToStatus == to);

        var moved = EventOf(TaskEventTypes.StatusChanged, TaskStatus.DocsReady);

        return new Dictionary<string, string?>
        {
            ["状态迁移·流水"] = moved.Actor,
            ["状态迁移·载荷"] = PayloadField(moved, "actor"),
            ["备注·流水"] = EventOf(TaskEventTypes.Note).Actor,
            ["计划·流水"] = EventOf(TaskEventTypes.PlanSaved).Actor,
            ["计划·载荷"] = PayloadField(EventOf(TaskEventTypes.PlanSaved), "author"),
            ["计划·作者"] = plan.Author,
            ["产物·流水"] = EventOf(TaskEventTypes.ArtifactAdded).Actor,
            ["产物·作者"] = artifacts.Single(a => a.Type == ArtifactType.Other).Author,
            ["测试·流水"] = EventOf(TaskEventTypes.TestReported).Actor,
            ["测试·作者"] = artifacts.Single(a => a.Type == ArtifactType.TestReport).Author,
            ["测试·测试记录"] = testRun.Author,
        };
    }

    private static string? PayloadField(StatusEvent evt, string field)
    {
        using var payload = JsonDocument.Parse(evt.Payload ?? "{}");

        return payload.RootElement.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    /// <summary>
    /// 假的「当前调用方」。请求头那一条故意做成哑的 ——
    /// 凭证优先是服务层（TaskService.ResolveActor）的事，假实现替它做了就测不到了。
    /// </summary>
    private sealed class FakeCaller(
        CredentialIdentity? credential = null,
        string? headerAgent = null,
        string? sessionAgent = null) : IAgentSessionAccessor
    {
        public CredentialIdentity? CurrentCredential { get; } = credential;

        public string? CurrentAgentId => headerAgent;

        public string? CurrentMcpSessionId => null;

        public Task<AgentSessionDto?> CurrentAsync(CancellationToken cancellationToken = default)
        {
            AgentSessionDto? session = sessionAgent is null
                ? null
                : new AgentSessionDto(
                    Guid.NewGuid(), Guid.NewGuid(), "测试项目", null, null,
                    sessionAgent, "G:/repo", null,
                    DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

            return Task.FromResult(session);
        }
    }
}
