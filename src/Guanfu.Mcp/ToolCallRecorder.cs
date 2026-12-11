using System.Text.Json;
using Guanfu.Application;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;
using Microsoft.EntityFrameworkCore;

namespace Guanfu.Mcp;

/// <summary>
/// 工具调用的统一留痕。
///
/// 数据库工具单独记录 SQL、审批和执行结果，
/// 只读调用不留 —— 于是「谁访问了什么资源」查不出来，
/// 而这恰恰是企业合规最关心的那一问（谁看了生产库的数据）。
///
/// 现在改成：**所有工具调用都留痕**，由这个记录器统一写。
/// 工具自己留痕的那几个要跳过 —— 它们记得更细（审批号、影响行数、结果摘要），
/// 两边都写就会变成一条调用两行记录。
/// </summary>
public sealed class ToolCallRecorder(
    IToolAuditService audit,
    IAgentSessionAccessor? sessions = null,
    IAppDbContext? db = null)
{
    /// <summary>
    /// 自己留痕的工具：它们已经写了更详细的记录，中央不再重复写。
    ///
    /// 写工具的记录里有审批号、影响行数、结果摘要、SQL 原文 ——
    /// 中央那份只有工具名与参数，补不回来。
    ///
    /// db_schema 自己记录返回的表数；中央记录器同样跳过。
    /// </summary>
    internal static readonly HashSet<string> SelfAuditedTools = new(StringComparer.Ordinal)
    {
        "db_execute", "db_query", "db_schema"
    };

    /// <summary>
    /// 这个工具（别名也算）是不是自己留痕的。
    /// 别名跟着原名走 —— 否则调 <c>guanfu_db_execute</c> 会记两行（工具自己一行 + 中央一行）。
    /// </summary>
    internal static bool IsSelfAudited(string toolName) =>
        SelfAuditedTools.Contains(McpToolAliases.Canonical(toolName));

    /// <summary>参数里这些名字的值要抹掉 —— 免得明文落进审计表。</summary>
    internal static readonly HashSet<string> SensitiveArgumentNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "password", "passwd", "secret", "token", "apikey", "api_key", "accesstoken", "access_token"
    };

    /// <summary>
    /// 这些工具的这些参数是「大段内容」（记忆的正文、证据、搜索词）：
    /// 审计里只留长度与摘要值，不留原文。
    ///
    /// 审计要回答的是「谁、什么时候、对哪条记忆做了什么」—— 标题与各个 id 足以定位；
    /// 把正文原样抄进审计表，它会跟着审计导出走，混在里面的私密路径与项目内容就多了一份额外的拷贝。
    /// 摘要值能对上「两次调用是不是同一份内容」，幂等与排障够用。
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, HashSet<string>> ContentArguments =
        new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            ["guanfu_propose_memory"] = new(StringComparer.OrdinalIgnoreCase) { "body", "summary", "scope", "evidence" },
            ["guanfu_list_memories"] = new(StringComparer.OrdinalIgnoreCase) { "query" },
            ["guanfu_reference_memory"] = new(StringComparer.OrdinalIgnoreCase) { "reason" }
        };

    /// <summary>
    /// 这次调用在审计里记成什么结果。
    ///
    /// 走审批闸门的工具（<c>guanfu_set_project_spec</c> / <c>guanfu_accept_milestone</c>）
    /// 把「等审批」「被驳回」也返回成 ok=false，兜底过滤器一律标成 isError。
    /// 那不是出错：记成 error 的话，agent 每申请一次就多一行红字，账上看着像一直在出故障，
    /// 而「待审批」才是人该去找的那一行 —— db_execute 自己留痕时就是这么分的。
    /// </summary>
    internal static string OutcomeOf(bool isError, ToolResultShape? shape, bool toolDisabled)
    {
        if (!isError)
        {
            return "success";
        }

        if (toolDisabled)
        {
            return "denied";
        }

        if (shape is { IsPendingApproval: true })
        {
            return "pending";
        }

        return shape is { IsRejected: true } ? "denied" : "error";
    }

    /// <summary>
    /// 留一条调用记录。失败也不影响调用本身 —— 审计写不进去不该把工具搞挂。
    ///
    /// <paramref name="approvalId"/> / <paramref name="resultSummary"/> 只给走审批闸门的调用用：
    /// 「等审批」「被驳回」的那次要带得上审批号与说明，账上才追得到是哪一条。
    /// </summary>
    public async Task RecordAsync(
        string toolName,
        IDictionary<string, JsonElement>? arguments,
        string outcome,
        long durationMs,
        CancellationToken cancellationToken = default,
        Guid? approvalId = null,
        string? resultSummary = null)
    {
        try
        {
            var session = sessions is null ? null : await sessions.CurrentAsync(cancellationToken);

            var projectId = GuidFrom(arguments, "projectId") ?? session?.ProjectId;
            var taskId = GuidFrom(arguments, "taskId") ?? session?.TaskId;
            if (projectId is null && taskId is Guid task && db is not null)
            {
                projectId = await db.Tasks.Where(t => t.Id == task)
                    .Select(t => (Guid?)t.ProjectId).SingleOrDefaultAsync(cancellationToken);
            }

            // 按记忆读的时候调用方多半不带 projectId：条目自己知道属于哪个项目。
            // 只带游标续读时，条目在游标里。
            var memoryId = GuidFrom(arguments, "memoryId");
            if (memoryId is null && StringFrom(arguments, "cursor") is { } cursor &&
                MemoryCursor.TryDecode(cursor, out var cursorEntry, out _, out _))
            {
                memoryId = cursorEntry;
            }

            if (projectId is null && memoryId is Guid memory && db is not null)
            {
                projectId = await db.MemoryEntries.Where(e => e.Id == memory)
                    .Select(e => (Guid?)e.ProjectId).SingleOrDefaultAsync(cancellationToken);
            }

            var credential = sessions?.CurrentCredential;
            if (projectId is null && credential is { ProjectScope.Count: 1 })
            {
                projectId = credential.ProjectScope[0];
            }

            // agent 的名字以凭证为准。owner 与兼容入口仍可显式填写调用方。
            var callerId = credential is { Kind: CredentialKind.Agent }
                ? credential.Subject
                : StringFrom(arguments, "callerId") ?? session?.AgentId ?? sessions?.CurrentAgentId;

            // 这把钥匙背后的人（成员显示名）。
            // agent 自报的名字不算数 —— 「是谁」得由签发凭证时绑定的成员说了算。
            var memberName = credential?.MemberName;

            // 别名记成原名：审计页按工具筛、UiText 给中文名、历史记录用的都是原名，
            // 记别名的话同一个工具在账上会变成两个名字
            await audit.RecordAsync(new ToolAuditEntry(
                McpToolAliases.Canonical(toolName),
                callerId,
                projectId,
                taskId,
                Redact(McpToolAliases.Canonical(toolName), arguments),
                RequiredApproval: approvalId is not null,
                ApprovalId: approvalId,
                Outcome: outcome,
                ResultSummary: resultSummary,
                RowsAffected: null,
                DurationMs: durationMs,
                MemberName: memberName), cancellationToken);
        }
        catch (Exception)
        {
            // 审计写不进去不该把调用搞挂 —— 调用已经发生了，
            // 这次留痕失败就当没留上，不能反过来让 agent 以为调用失败了。
        }
    }

    /// <summary>
    /// 参数拼成 JSON 存进审计表，敏感字段的值抹成 ***。
    ///
    /// 现在还没有带密码的工具，但这条规则得先立着 ——
    /// 下一个带密钥的工具上来时，审计表里不会已经躺着明文。
    /// </summary>
    internal static string Redact(IDictionary<string, JsonElement>? arguments) => Redact(null, arguments);

    /// <summary>
    /// 参数拼成 JSON 存进审计表：敏感字段的值抹成 ***，
    /// <see cref="ContentArguments"/> 里的大段内容只留长度与摘要值（<c>{chars, sha256}</c>）。
    /// </summary>
    internal static string Redact(string? toolName, IDictionary<string, JsonElement>? arguments)
    {
        if (arguments is null || arguments.Count == 0)
        {
            return "{}";
        }

        var content = toolName is not null && ContentArguments.TryGetValue(toolName, out var names) ? names : null;
        var buffer = new Dictionary<string, object?>(arguments.Count, StringComparer.Ordinal);

        foreach (var (key, value) in arguments)
        {
            if (SensitiveArgumentNames.Contains(key))
            {
                buffer[key] = "***";
                continue;
            }

            if (value.ValueKind != JsonValueKind.String)
            {
                buffer[key] = value.ToString();
                continue;
            }

            var text = value.GetString();
            buffer[key] = content is not null && content.Contains(key) && !string.IsNullOrEmpty(text)
                ? new { chars = MemoryRules.CountCodePoints(text), sha256 = MemoryRules.Hash(text)[..16] }
                : text;
        }

        return JsonSerializer.Serialize(buffer, GuanfuJson.Options);
    }

    private static Guid? GuidFrom(IDictionary<string, JsonElement>? arguments, string name)
    {
        if (arguments is null || !arguments.TryGetValue(name, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.String && Guid.TryParse(value.GetString(), out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static string? StringFrom(IDictionary<string, JsonElement>? arguments, string name)
    {
        if (arguments is null || !arguments.TryGetValue(name, out var value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}
