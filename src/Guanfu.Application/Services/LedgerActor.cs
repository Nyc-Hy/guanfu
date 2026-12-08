using Guanfu.Domain;

namespace Guanfu.Application.Services;

/// <summary>
/// 这次操作算在谁头上 —— 流水、计划、产物、测试结果上「是谁做的」。
/// 任务、产物、文档三处写流水的服务共用这一份，别各写一套（两套算法会在同一页上打架）。
///
/// 两条规矩：
/// - <b>凭证说了算</b>：带了 agent 凭证，身份就是签发时绑定的那个 agent。
///   参数和请求头都是自报的，谁都能填「我是别人」，不能当身份用 ——
///   审计、认领、绑会话都是这个口径，流水不能是例外；
/// - <b>没凭证时</b>（单人本机用）：调用方报了算谁，没报就按请求头里的 agent 标识记，
///   都没有才留空。
/// </summary>
internal static class LedgerActor
{
    public static string? Resolve(IAgentSessionAccessor? sessions, string? reported)
    {
        if (sessions?.CurrentCredential is { Kind: CredentialKind.Agent } credential)
        {
            return credential.Subject;
        }

        if (!string.IsNullOrWhiteSpace(reported))
        {
            return reported;
        }

        return sessions?.CurrentAgentId;
    }
}
