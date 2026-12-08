using Guanfu.Application.Services;

namespace Guanfu.Mcp;

/// <summary>
/// 工具层「这次调用是谁」：调用方自报的 → 会话里绑定的 agent → 请求头里的 agent。
///
/// 客户端不一定给工具显式传操作人，也不一定发 X-Guanfu-Agent 头（Claude Code 就是这样），
/// 只靠会话才认得出是谁。产物工具与文档工具共用这一份 —— 各写一套的话
/// 「谁改的」会有两种口径。带 agent 凭证时凭证说了算，那一层在服务层（见 LedgerActor）。
/// </summary>
internal static class McpActor
{
    public static async Task<string?> ResolveAsync(
        IAgentSessionAccessor? sessions,
        string? reported,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(reported))
        {
            return reported.Trim();
        }

        if (sessions is null)
        {
            return null;
        }

        try
        {
            var session = await sessions.CurrentAsync(cancellationToken);
            return session?.AgentId ?? sessions.CurrentAgentId;
        }
        catch (Exception)
        {
            // 查不到会话就退回请求头里的 agent 标识；都没有就留空。
            return sessions.CurrentAgentId;
        }
    }
}
