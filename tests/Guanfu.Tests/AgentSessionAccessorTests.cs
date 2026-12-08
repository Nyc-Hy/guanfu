using Guanfu.Application.Services;
using Guanfu.Domain;
using Guanfu.Mcp;
using Microsoft.AspNetCore.Http;

namespace Guanfu.Tests;

/// <summary>
/// 会话怎么被认出来：参数里的 sessionId（新版协议的客户端没有会话头，这是它们唯一用得上会话的路）
/// 排在请求头前面；带了就得认得出来；凭证范围照样要过。
/// </summary>
public sealed class AgentSessionAccessorTests : IDisposable
{
    // 每个用例都会建一两个临时仓库目录：跑完统一清掉，别让临时目录越积越多
    private readonly List<string> _dirs = [];

    // 显式实现：xunit 的分析器会把测试类上的 public Dispose 当成漏标 [Fact] 的测试
    void IDisposable.Dispose()
    {
        foreach (var dir in _dirs)
        {
            TestDirectory.Delete(dir);
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task 参数里的sessionId排在请求头前面()
    {
        using var host = new GuanfuTestHost();
        var (first, second) = await TwoSessionsAsync(host);
        var (accessor, request) = NewRequest(host);
        request.Request.Headers["X-Guanfu-Session"] = second.Id.ToString();

        Assert.Equal(second.Id, (await accessor.CurrentAsync())!.Id);

        McpCallContext.SetExplicitSession(first.Id, null);

        Assert.Equal(first.Id, (await accessor.CurrentAsync())!.Id);
    }

    [Fact]
    public async Task 没带参数也没有头时认不出会话()
    {
        using var host = new GuanfuTestHost();
        await TwoSessionsAsync(host);
        var (accessor, _) = NewRequest(host);

        Assert.Null(await accessor.CurrentAsync());
    }

    [Fact]
    public async Task 参数里的sessionId不存在就明说()
    {
        using var host = new GuanfuTestHost();
        await TwoSessionsAsync(host);
        var (accessor, _) = NewRequest(host);

        McpCallContext.SetExplicitSession(Guid.NewGuid(), null);

        var ex = await Assert.ThrowsAsync<GuanfuException>(() => accessor.CurrentAsync());

        // 不能落到「没有绑定项目」上 —— 那样 agent 看不出是自己把 sessionId 填错了
        Assert.Contains("sessionId", ex.Message);
        Assert.Contains("guanfu_bind_session", ex.Message);
    }

    [Fact]
    public async Task 参数里的sessionId填得不对时报的是过滤器记下的原因()
    {
        using var host = new GuanfuTestHost();
        await TwoSessionsAsync(host);
        var (accessor, _) = NewRequest(host);

        McpCallContext.SetExplicitSession(null, "sessionId 填得不对");

        var ex = await Assert.ThrowsAsync<GuanfuException>(() => accessor.CurrentAsync());

        Assert.Equal("sessionId 填得不对", ex.Message);
    }

    [Fact]
    public async Task 参数里的sessionId也要过凭证的项目范围()
    {
        using var host = new GuanfuTestHost();
        var (first, _) = await TwoSessionsAsync(host);
        var (accessor, request) = NewRequest(host);
        McpCallContext.SetExplicitSession(first.Id, null);

        // 凭证只看得到另一个项目：把它的会话 id 报上来也不给用
        request.Items[AgentSessionAccessor.CredentialItemKey] = new CredentialIdentity(
            CredentialKind.Member, "张三", [Guid.NewGuid()], "fingerprint");

        var ex = await Assert.ThrowsAsync<GuanfuException>(() => accessor.CurrentAsync());

        Assert.Contains("无权使用该会话", ex.Message);
    }

    [Fact]
    public async Task 别的agent凭证报上来的会话id也不给用()
    {
        using var host = new GuanfuTestHost();
        var (first, _) = await TwoSessionsAsync(host);
        var (accessor, request) = NewRequest(host);
        McpCallContext.SetExplicitSession(first.Id, null);

        request.Items[AgentSessionAccessor.CredentialItemKey] = new CredentialIdentity(
            CredentialKind.Agent, "agent-b", [], "fingerprint");

        await Assert.ThrowsAsync<GuanfuException>(() => accessor.CurrentAsync());
    }

    [Fact]
    public async Task 带着sessionId再绑一次就是给那条会话续绑()
    {
        using var host = new GuanfuTestHost();
        var repo = NewTempDir();
        await host.Projects.CreateAsync("甲项目", repoPath: repo);
        var first = await host.Sessions.BindRepoAsync(repo, "agent-a");
        Assert.True(first.Ok, first.Error);
        var task = await host.Tasks.CreateAsync(first.Session!.ProjectId, "要做的活");
        await host.Sessions.AttachTaskAsync(first.Session.Id, task.Id);

        // 没有任何请求头 —— 无状态客户端只靠参数
        var (accessor, _) = NewRequest(host);
        McpCallContext.SetExplicitSession(first.Session.Id, null);
        var tools = new SessionMcpTools(host.Sessions, host.Tasks, accessor);

        var rebound = await tools.BindSessionAsync(repo, "agent-a");

        Assert.True(rebound.Ok, rebound.Error);
        Assert.Equal(first.Session.Id, rebound.Session!.Id);
        Assert.Equal(task.Id, rebound.Session.TaskId);
        Assert.Contains($"sessionId={first.Session.Id}", rebound.NextCallHint);
    }

    private static (AgentSessionAccessor Accessor, DefaultHttpContext Request) NewRequest(GuanfuTestHost host)
    {
        var context = new DefaultHttpContext();
        return (new AgentSessionAccessor(new HttpContextAccessor { HttpContext = context }, host.Sessions), context);
    }

    private async Task<(AgentSessionDto First, AgentSessionDto Second)> TwoSessionsAsync(
        GuanfuTestHost host)
    {
        var firstRepo = NewTempDir();
        var secondRepo = NewTempDir();
        await host.Projects.CreateAsync("甲项目", repoPath: firstRepo);
        await host.Projects.CreateAsync("乙项目", repoPath: secondRepo);

        var firstSession = await host.Sessions.BindRepoAsync(firstRepo, "agent-a");
        var secondSession = await host.Sessions.BindRepoAsync(secondRepo, "agent-b");

        Assert.True(firstSession.Ok && secondSession.Ok, firstSession.Error ?? secondSession.Error);
        return (firstSession.Session!, secondSession.Session!);
    }

    private string NewTempDir()
    {
        var path = TestDirectory.Create("wb-session-accessor-");
        _dirs.Add(path);
        return path;
    }
}
