using System.ComponentModel;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Guanfu.Application;
using Guanfu.Application.Services;
using Guanfu.Domain;

namespace Guanfu.Mcp;

/// <summary>
/// 绑定会话的结果。绑不上时把候选项目带回去 —— agent 读到候选能自己改对，
/// 而不是卡在这一步反复重试。
/// </summary>
public sealed record BindSessionToolResult(
    bool Ok,
    AgentSessionDto? Session,
    string? Error = null,
    IReadOnlyList<string>? CandidateProjects = null,
    string? NextCallHint = null);

/// <summary>
/// 从这次调用里认出「它属于哪个会话」。
///
/// 四个来源，优先级从高到低：
///   0. 参数里的 <c>sessionId</c> —— 调用方显式带的（<see cref="McpCallContext"/>）。
///      新版 MCP 协议的 HTTP 传输没有会话了，客户端不再回传 <c>Mcp-Session-Id</c>，
///      这是无状态客户端（Claude Code 等）唯一用得上会话的路；
///   1. <c>X-Guanfu-Session</c> —— 明确的会话 id（`guanfu_bind_session` 返回之后由调用方回填）；
///   2. <c>Mcp-Session-Id</c> —— 老协议的协议会话。同一个协议会话复用同一条会话；
///   3. <c>X-Guanfu-Repo</c> —— 调用方在请求头里带的工作目录。第一次看到它就建会话，
///      之后靠第 2 条复用。
///
/// 都拿不到就当「没绑定」：这时工具仍然可以显式传 projectId，
/// 老调用不受影响。
/// </summary>
public sealed class AgentSessionAccessor(
    IHttpContextAccessor? http,
    IAgentSessionService? sessions) : IAgentSessionAccessor
{
    /// <summary>读头：新的优先，没有再读旧的（改名不该让 agent 突然认不出自己）。</summary>
    private static string ReadHeader(HttpRequest request, string name, string legacyName)
    {
        var value = request.Headers[name].ToString();

        return string.IsNullOrWhiteSpace(value) ? request.Headers[legacyName].ToString() : value;
    }

    internal const string SessionHeader = "X-Guanfu-Session";
    internal const string RepoHeader = "X-Guanfu-Repo";
    internal const string AgentHeader = "X-Guanfu-Agent";

    /// <summary>改名之前的三个头 —— 仍然认（agent 的客户端配置里可能还写着它们）。</summary>
    internal const string LegacySessionHeader = "X-Workbench-Session";
    internal const string LegacyRepoHeader = "X-Workbench-Repo";
    internal const string LegacyAgentHeader = "X-Workbench-Agent";

    /// <summary>
    /// 认证出来的身份（凭证）。
    ///
    /// 宿主把认证结果放在 HttpContext.Items 里 —— 应用层不认 HTTP，
    /// 由宿主负责翻译。
    /// </summary>
    public CredentialIdentity? CurrentCredential
    {
        get
        {
            var context = http?.HttpContext;

            if (context is null)
            {
                return null;
            }

            return context.Items.TryGetValue(CredentialItemKey, out var value)
                ? value as CredentialIdentity
                : null;
        }
    }

    /// <summary>宿主存放认证身份的 HttpContext.Items 键。</summary>
    internal const string CredentialItemKey = "guanfu.credential";

    /// <summary>
    /// 请求头里带的调用方标识。客户端不一定给工具显式传 callerId，得有这条线索。
    ///
    /// **有凭证时以凭证为准** —— 头是自报的，谁都能填「我是 agent-a」。
    /// </summary>
    public string? CurrentAgentId
    {
        get
        {
            var credential = CurrentCredential;

            // **agent 凭证**才是权威身份 —— 头是自报的，谁都能填「我是 agent-a」。
            // 成员 / owner 凭证下，agent 身份仍由请求头说（owner 在跑他的 agent）。
            if (credential is not null && credential.Kind == CredentialKind.Agent)
            {
                return credential.Subject;
            }

            var context = http?.HttpContext;
            if (context is null)
            {
                return null;
            }

            var value = ReadHeader(context.Request, AgentHeader, LegacyAgentHeader);
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
    }

    /// <summary>当前请求的 MCP 协议会话 id。客户端后续请求只带它，不带观复自己的头。</summary>
    public string? CurrentMcpSessionId
    {
        get
        {
            var context = http?.HttpContext;
            if (context is null)
            {
                return null;
            }

            var value = context.Request.Headers["Mcp-Session-Id"].ToString();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
    }

    public async Task<AgentSessionDto?> CurrentAsync(CancellationToken cancellationToken = default)
    {
        var context = http?.HttpContext;
        if (context is null || sessions is null)
        {
            return null;
        }

        var request = context.Request;

        // 参数里显式带的会话优先。带了就必须认得出来 —— 认不出来还往下走的话，
        // agent 拿到的是「没有绑定项目」，看不出是自己把 sessionId 填错了。
        var (argumentId, argumentError) = McpCallContext.ExplicitSession;
        if (argumentError is not null)
        {
            throw new GuanfuException(argumentError);
        }

        if (argumentId is Guid explicitKey)
        {
            var resumed = await sessions.GetAsync(explicitKey, cancellationToken)
                ?? throw new GuanfuException(
                    "sessionId 对应的会话不存在，或当前凭证无权使用它。" +
                    "请重新调用 guanfu_bind_session，之后照它返回的 session.id 原样填。");

            EnsureSessionAllowed(resumed);
            await sessions.TouchAsync(resumed, cancellationToken);
            return resumed;
        }

        var mcpSessionId = request.Headers["Mcp-Session-Id"].ToString();

        var explicitId = ReadHeader(request, SessionHeader, LegacySessionHeader);
        if (Guid.TryParse(explicitId, out var sessionId))
        {
            var session = await sessions.GetAsync(sessionId, cancellationToken);
            if (session is not null)
            {
                EnsureSessionAllowed(session);
                await sessions.TouchAsync(session, cancellationToken);
                return session;
            }
        }

        if (!string.IsNullOrWhiteSpace(mcpSessionId))
        {
            var session = await sessions.FindByMcpSessionIdAsync(mcpSessionId, cancellationToken);
            if (session is not null)
            {
                EnsureSessionAllowed(session);
                await sessions.TouchAsync(session, cancellationToken);
                return session;
            }
        }

        var repo = ReadHeader(request, RepoHeader, LegacyRepoHeader);
        if (!string.IsNullOrWhiteSpace(repo) && CurrentCredential is not { ProjectScope.Count: > 0 })
        {
            var agentId = CurrentAgentId ?? "";
            if (string.IsNullOrWhiteSpace(agentId))
            {
                agentId = "unknown";
            }

            var bound = await sessions.BindRepoAsync(
                repo,
                agentId,
                string.IsNullOrWhiteSpace(mcpSessionId) ? null : mcpSessionId,
                projectId: null,
                cancellationToken);

            return bound.Session;
        }

        return null;
    }

    private void EnsureSessionAllowed(AgentSessionDto session)
    {
        if (CurrentCredential is { } credential &&
            (!credential.AllowsProject(session.ProjectId) ||
             (credential.Kind == CredentialKind.Agent && session.AgentId != credential.Subject)))
        {
            throw new GuanfuException("当前凭证无权使用该会话。");
        }
    }
}

/// <summary>
/// 会话相关的 MCP 工具。
///
/// <c>guanfu_bind_session</c> 是这套绑定链路的入口：
/// agent 告诉观复「我在这个目录干活」，观复认出对应的项目并记住这次会话。
/// 绑完之后，工具调用不再需要 agent 自己背项目 GUID。
/// </summary>
[McpServerToolType]
public sealed class SessionMcpTools(
    IAgentSessionService sessions,
    ITaskService tasks,
    IAgentSessionAccessor? sessionAccessor = null)
{
    [McpServerTool(Name = "guanfu_bind_session")]
    [Description(
        "把当前这次干活绑定到观复里的项目：传你所在仓库的绝对路径，观复会找到绑定了这个仓库的项目，" +
        "并返回 session.id。老协议客户端后续请求沿用同一 Mcp-Session-Id 时自动归属；" +
        "新版协议 / 无状态客户端（如 Claude Code）没有会话头 —— 后续每次调用都带上参数 sessionId=session.id，" +
        "就能省略 projectId 并沿用会话级写授权。" +
        "同一个仓库被多个项目绑过时，返回候选项目名 —— 照着挑一个再传 projectId 绑一次。")]
    public async Task<BindSessionToolResult> BindSessionAsync(
        string repoPath,
        string agentId,
        string? taskKey = null,
        Guid? projectId = null,
        CancellationToken cancellationToken = default)
    {
        // 协议会话 id 一起记上：老协议客户端后续请求只带
        // Mcp-Session-Id，不带观复自己的头 —— 不记上，下次调用就认不出这条会话，
        // agent 会收到「当前调用没有绑定项目」，明明刚绑过。
        var mcpSessionId = sessionAccessor?.CurrentMcpSessionId;
        var credential = sessionAccessor?.CurrentCredential;

        if (credential is { ProjectScope.Count: > 0 })
        {
            projectId ??= credential.ProjectScope.Count == 1 ? credential.ProjectScope[0] : null;
            if (projectId is not Guid selected || !credential.AllowsProject(selected))
            {
                return new BindSessionToolResult(false, null, "请传凭证授权范围内的 projectId。");
            }
        }

        AgentSessionDto? current = null;
        if (sessionAccessor is not null)
        {
            // 复用前核对旧会话的凭证范围与 agent 身份。
            // 带着 sessionId 来的：这次是给那条会话续绑（隔了很久接着干、换个目录），不另开一条。
            current = await sessionAccessor.CurrentAsync(cancellationToken);
        }

        if (credential is { Kind: CredentialKind.Agent })
        {
            agentId = credential.Subject;
        }

        var bound = await sessions.BindRepoAsync(
            repoPath, agentId, mcpSessionId, projectId, cancellationToken, sessionId: current?.Id);

        if (!bound.Ok || bound.Session is null)
        {
            return new BindSessionToolResult(false, null, bound.Error, bound.CandidateProjects);
        }

        var hint = string.IsNullOrWhiteSpace(mcpSessionId)
            ? $"后续每次调用带上参数 sessionId={bound.Session.Id}（能设请求头的也可以用 X-Guanfu-Session），即可省略 projectId；" +
              $"或者每次显式传 projectId={bound.Session.ProjectId}。"
            : $"后续请求沿用本次 Mcp-Session-Id 可省略 projectId；没有会话头的客户端每次调用带参数 sessionId={bound.Session.Id}。";

        // 顺手把任务挂上：agent 说「我在干 REQ-001」，这次会话的归属就定死了。
        if (!string.IsNullOrWhiteSpace(taskKey))
        {
            var matches = await tasks.ListAsync(
                bound.Session.ProjectId, null, null, null, taskKey, null, cancellationToken);

            var task = matches.FirstOrDefault();

            if (task is null)
            {
                return new BindSessionToolResult(
                    false,
                    bound.Session,
                    $"项目「{bound.Session.ProjectName}」里没有编号为 {taskKey} 的任务。" +
                    "会话已绑定成功，但任务没挂上 —— 先确认编号再重试。",
                    bound.CandidateProjects);
            }

            var attached = await sessions.AttachTaskAsync(bound.Session.Id, task.Id, cancellationToken);

            return new BindSessionToolResult(true, attached ?? bound.Session, NextCallHint: hint);
        }

        return new BindSessionToolResult(true, bound.Session, NextCallHint: hint);
    }

    [McpServerTool(Name = "guanfu_get_session")]
    [Description("查看当前会话：绑的是哪个项目、在哪个仓库、有没有挂着任务。")]
    public async Task<BindSessionToolResult> GetSessionAsync(
        CancellationToken cancellationToken = default)
    {
        var current = sessionAccessor is null
            ? null
            : await sessionAccessor.CurrentAsync(cancellationToken);

        if (current is null)
        {
            return new BindSessionToolResult(
                false,
                null,
                "当前请求没有可识别的会话。项目工具可直接传 projectId；已绑定时，后续调用带上参数 sessionId" +
                "（guanfu_bind_session 返回的 session.id），或随请求发送 X-Guanfu-Session。");
        }

        return new BindSessionToolResult(true, current);
    }
}
