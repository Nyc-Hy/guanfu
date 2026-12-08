namespace Guanfu.Mcp;

/// <summary>
/// 本次工具调用**显式**带来的会话：参数里的 <c>sessionId</c>。
///
/// 新版 MCP 协议（2026-07-28 起）的 HTTP 传输没有会话了 —— 客户端不再回传
/// <c>Mcp-Session-Id</c>，靠请求头认会话的那条路对 Claude Code 这类客户端整个落空。
/// 所以让调用方把 <c>guanfu_bind_session</c> 返回的 <c>session.id</c> 当参数带着：
/// 中央过滤器读出来放在这儿，会话解析优先用它（<see cref="AgentSessionAccessor"/>）。
///
/// 是环境值（AsyncLocal）而不是某个服务实例上的字段：一次调用里用量闸门、凭证范围、审计
/// 都要问「现在是哪条会话」，它们各自开 scope；有状态客户端的 scope 还是按协议会话活的。
/// </summary>
public static class McpCallContext
{
    private static readonly AsyncLocal<(Guid? Id, string? Error)> Explicit = new();

    /// <summary>
    /// 这次调用显式带来的会话 id。带了但填得不对时，<c>Error</c> 里是说给 agent 听的原因
    /// （不能悄悄当没带：那样 agent 拿到的是「没有绑定项目」，看不出是自己把 sessionId 填错了）。
    /// 两样都是 null = 没带，按请求头走。
    /// </summary>
    public static (Guid? Id, string? Error) ExplicitSession => Explicit.Value;

    public static void SetExplicitSession(Guid? id, string? error) => Explicit.Value = (id, error);
}
