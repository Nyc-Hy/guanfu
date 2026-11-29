using Microsoft.EntityFrameworkCore;
using Guanfu.Application;
using Guanfu.Application.Services;
using Guanfu.Domain;
using Guanfu.Infrastructure;

namespace Guanfu.Tests;

/// <summary>
/// 「现在是谁在调」这件事，每次工具调用里要问三四遍（用量闸门、凭证范围、工具体、审计）。
/// 以前每问一遍是四五条查询 —— agent 每调一次工具，光是认身份就十几条。
/// 这里钉住：问一遍只有一条查询，心跳一分钟内连库都不碰。
/// </summary>
public sealed class AgentSessionReadTests : IDisposable
{
    private readonly string _repo = TestDirectory.Create("wb-session-read-");

    public void Dispose()
    {
        TestDirectory.Delete(_repo);
        GC.SuppressFinalize(this);
    }

    private sealed class FakeSessionAccessor(AgentSessionDto session) : IAgentSessionAccessor
    {
        public Task<AgentSessionDto?> CurrentAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<AgentSessionDto?>(session);

        public string? CurrentMcpSessionId => null;

        public CredentialIdentity? CurrentCredential => null;

        public string? CurrentAgentId => null;
    }

    [Fact]
    public async Task 读一次会话只发一条查询_心跳一分钟内不碰库()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("项目甲", repoPath: _repo);
        var counter = new QueryCounter();
        var sessions = new AgentSessionService(
            new GuanfuDbContext(QueryCounter.OptionsFor(host.Db, counter)), host.Clock);

        var bound = await host.Sessions.BindRepoAsync(_repo, "agent-a", mcpSessionId: "proto-1");
        Assert.True(bound.Ok, bound.Error);
        var task = await host.Tasks.CreateAsync(project.Id, "要做的活");
        await host.Sessions.AttachTaskAsync(bound.Session!.Id, task.Id);

        counter.Selects = 0;
        var session = await sessions.GetAsync(bound.Session.Id);
        Assert.NotNull(session);
        await sessions.TouchAsync(session);

        Assert.Equal(1, counter.Selects);
        Assert.Equal(project.Id, session.ProjectId);
        Assert.Equal("项目甲", session.ProjectName);
        Assert.Equal(task.Id, session.TaskId);
        Assert.Equal(task.Key, session.TaskKey);
        Assert.Equal("agent-a", session.AgentId);

        // 按协议会话 id 找也是一条
        counter.Selects = 0;
        var byProtocol = await sessions.FindByMcpSessionIdAsync("proto-1");
        Assert.Equal(1, counter.Selects);
        Assert.Equal(session.Id, byProtocol!.Id);
    }

    [Fact]
    public async Task 心跳超过一分钟才写()
    {
        using var host = new GuanfuTestHost();
        await host.Projects.CreateAsync("项目甲", repoPath: _repo);
        var counter = new QueryCounter();
        var sessions = new AgentSessionService(
            new GuanfuDbContext(QueryCounter.OptionsFor(host.Db, counter)), host.Clock);

        var bound = await host.Sessions.BindRepoAsync(_repo, "agent-a");
        Assert.True(bound.Ok, bound.Error);

        var first = (await sessions.GetAsync(bound.Session!.Id))!;
        var heartbeatAt = first.LastSeenAt;

        // 半分钟内的重复调用：直接跳过，连库都不查
        host.Clock.Advance(TimeSpan.FromSeconds(30));
        counter.Selects = 0;
        await sessions.TouchAsync(first);
        Assert.Equal(0, counter.Selects);
        Assert.Equal(heartbeatAt, (await sessions.GetAsync(first.Id))!.LastSeenAt);

        // 超过一分钟：真的写
        host.Clock.Advance(TimeSpan.FromSeconds(60));
        await sessions.TouchAsync(first);
        Assert.True((await sessions.GetAsync(first.Id))!.LastSeenAt > heartbeatAt);
    }

    [Fact]
    public async Task 作用域解析复用会话里的项目名_不再查项目()
    {
        using var host = new GuanfuTestHost();
        var counter = new QueryCounter();
        var projectId = Guid.NewGuid();
        var session = new AgentSessionDto(
            Guid.NewGuid(), projectId, "项目甲", null, null, "agent-a", _repo, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var resolver = new ProjectScopeResolver(
            new GuanfuDbContext(QueryCounter.OptionsFor(host.Db, counter)),
            new FakeSessionAccessor(session));

        counter.Selects = 0;
        var scope = await resolver.ResolveOrNullAsync(null);

        Assert.Equal(0, counter.Selects);
        Assert.Equal(projectId, scope!.ProjectId);
        Assert.Equal("项目甲", scope.ProjectName);
        Assert.Equal(session.Id, scope.SessionId);
        Assert.Equal("agent-a", scope.AgentId);

        // 没有会话时才去查项目：项目不存在照旧报未找到
        var noSession = new ProjectScopeResolver(new GuanfuDbContext(QueryCounter.OptionsFor(host.Db, counter)));
        counter.Selects = 0;
        await Assert.ThrowsAsync<NotFoundException>(() => noSession.ResolveAsync(projectId));
        Assert.Equal(1, counter.Selects);
    }
}
