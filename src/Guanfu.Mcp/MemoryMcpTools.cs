using System.ComponentModel;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;
using ModelContextProtocol.Server;

namespace Guanfu.Mcp;

/// <summary>
/// 项目记忆的工具。agent 只能读与提议：状态由人在界面上裁决，来源目录也由人确认 ——
/// 这里刻意没有「改状态」「指定来源目录」的工具。同步只接受人确认过的来源标识。
/// </summary>
[McpServerToolType]
public sealed class MemoryMcpTools(
    MemoryService? memories = null,
    IProjectScopeResolver? projects = null,
    IAgentSessionAccessor? sessions = null,
    MemorySourceService? sources = null,
    ILocalFileAccess? localFiles = null)
{
    [McpServerTool(Name = "guanfu_list_memories")]
    [Description(
        "列出这个项目的记忆（决策背景、踩过的坑、已验证的做法），按项目搜索和分页。" +
        "默认只列使用中的 —— 待确认的、已收起的要显式给 status 才列。" +
        "每条只带标题、摘要、来源和版本，正文用 guanfu_get_memory 取。" +
        "query 按关键词筛标题、摘要与正文；type 筛类型（决策 / 坑 / 做法 / 偏好 / 参考）；taskId 只看在这个活里得出的；" +
        "origin 筛来源（agent 提议的 / human 人写的 / claude、codex 从原生记忆收录的）。" +
        "用 offset / limit 翻页（limit 默认 20、最多 100），返回的 nextOffset 是下一页的起点，null 表示读完了。" +
        "projectId 可从会话绑定取得。")]
    public async Task<MemoryListToolResult> ListAsync(
        Guid? projectId = null,
        string? query = null,
        string? status = null,
        string? type = null,
        Guid? taskId = null,
        int limit = MemoryService.DefaultPageSize,
        int offset = 0,
        CancellationToken cancellationToken = default,
        string? origin = null)
    {
        try
        {
            if (memories is null)
            {
                return MemoryListToolResult.Fail("记忆服务没注册。");
            }

            string? from = null;
            if (!string.IsNullOrWhiteSpace(origin))
            {
                from = UiText.NormalizeMemoryOrigin(origin)
                    ?? throw new GuanfuException(
                        $"认不出的来源「{origin}」。可用：agent、human、{UiText.MemorySourceToolLabel(MemorySourceTool.Claude)}、{UiText.MemorySourceToolLabel(MemorySourceTool.Codex)}。");
            }

            MemoryStatus? only = MemoryStatus.Active;
            if (!string.IsNullOrWhiteSpace(status))
            {
                if (IsAll(status))
                {
                    only = null;
                }
                else if (UiText.TryParseMemoryStatus(status, out var parsed))
                {
                    only = parsed;
                }
                else
                {
                    return MemoryListToolResult.Fail(
                        $"认不出的状态「{status}」。可用：active / pending / superseded / retired（或中文：使用中 / 待确认 / 已取代 / 已收起），all 表示全部。");
                }
            }

            MemoryKind? ofKind = null;
            if (!string.IsNullOrWhiteSpace(type))
            {
                if (!UiText.TryParseMemoryKind(type, out var parsedKind))
                {
                    return MemoryListToolResult.Fail($"认不出的类型「{type}」。可用：{UiText.MemoryKindNames()}。");
                }

                ofKind = parsedKind;
            }

            var scope = await ResolveScopeAsync(projectId, cancellationToken);
            var (items, total) = await memories.ListAsync(
                scope.ProjectId, query, only, ofKind, taskId, offset, limit, cancellationToken, from);

            var start = Math.Max(offset, 0);
            var size = Math.Clamp(limit, 1, MemoryService.MaxPageSize);
            return new MemoryListToolResult(
                true, null, scope.ProjectId, total, start, size, items,
                start + items.Count < total ? start + items.Count : null);
        }
        catch (Exception ex) when (ex is GuanfuException or NotFoundException or InvalidOperationException or ArgumentException)
        {
            return MemoryListToolResult.Fail(ex.Message);
        }
    }

    [McpServerTool(Name = "guanfu_get_memory")]
    [Description(
        "取一条记忆的正文、来源与版本。memoryId 从 guanfu_list_memories 或上下文包的 memory 索引里拿。" +
        "默认取当前版本；versionId 指定历史版本（旧交接引用的），返回里的 currentStatus 说明它现在算不算数。" +
        "正文过长时分段返回：沿用 nextCursor 续读（带 cursor 时可省 memoryId），nextCursor 为空表示读完。" +
        "读到一半有人修订，续读的仍是原来那一版（versionId 不变）。")]
    public async Task<MemoryReadToolResult> GetAsync(
        Guid? memoryId = null,
        Guid? versionId = null,
        string? cursor = null,
        int? maxChars = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (memories is null)
            {
                return MemoryReadToolResult.Fail("记忆服务没注册。");
            }

            // 只带游标来续读时，条目在游标里。中央的项目范围校验看不到游标里面的东西，
            // 所以这里先解出游标里的条目，照显式传 memoryId 的样子再对一次账。
            var entryId = memoryId;
            if (entryId is null && MemoryCursor.TryDecode(cursor, out var cursorEntry, out _, out _))
            {
                entryId = cursorEntry;
            }

            if (entryId is not { } id)
            {
                return MemoryReadToolResult.Fail("要读哪条记忆：给 memoryId，或带上一页返回的 cursor。");
            }

            await ResolveScopeAsync(await memories.ProjectOfAsync(id, cancellationToken), cancellationToken);

            var page = await memories.ReadAsync(
                id, versionId, cursor, maxChars ?? MemoryService.ReadPageSize, cancellationToken);
            return new MemoryReadToolResult(true, page);
        }
        catch (Exception ex) when (ex is GuanfuException or NotFoundException or InvalidOperationException or ArgumentException)
        {
            return MemoryReadToolResult.Fail(ex.Message);
        }
    }

    [McpServerTool(Name = "guanfu_propose_memory")]
    [Description(
        "给项目交一条经验，或建议修订一条已有的记忆。**只是提议**：新经验落成「待确认」、修订落成候选，" +
        "人确认之后才对别的会话生效（默认的读法看不到待确认的）。" +
        "没给 memoryId = 新经验：title、body 必给；body 写清做法与适用条件（Markdown）；" +
        "type 选决策 / 坑 / 做法 / 偏好 / 参考（默认做法）；summary 是一句话摘要（不给就取正文第一行）；" +
        "scope 写这条经验在什么前提下成立；evidence 放凭据（报错、复现步骤、提交号）。" +
        "给了 memoryId = 建议修订那一条：body 是改完后的完整正文。" +
        "相同内容重试返回原来那条，不会重复建。taskId 可关联当前任务（不给就用会话挂着的任务）。" +
        "项目里已有同名或文字相近的另一条时，conflictsWith 里带出来 —— 两条都留着由人比较，别自己撤回。")]
    public async Task<MemoryProposeToolResult> ProposeAsync(
        Guid? projectId = null,
        Guid? taskId = null,
        Guid? memoryId = null,
        string? title = null,
        string? body = null,
        string? type = null,
        string? summary = null,
        string? scope = null,
        string? evidence = null,
        [Description("谁提的。不传就按凭证 / 会话 / 请求头自动记；带 agent 凭证时以凭证为准")]
        string? agentId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (memories is null)
            {
                return MemoryProposeToolResult.Fail("记忆服务没注册。");
            }

            if (memoryId is { } existing)
            {
                // 修订建议：条目自己知道属于哪个项目 —— 显式传了 projectId 就跟它对账。
                var entryProject = await memories.ProjectOfAsync(existing, cancellationToken);
                if (projectId is { } given && given != entryProject)
                {
                    return MemoryProposeToolResult.Fail("projectId 与这条记忆所属的项目对不上。");
                }

                var revisionScope = await ResolveScopeAsync(entryProject, cancellationToken);
                var revisionTaskId = taskId ?? revisionScope.TaskId;
                var (candidate, created) = await memories.SuggestRevisionResultAsync(
                    existing, body, title, summary, type, scope, revisionTaskId, evidence, agentId, cancellationToken);

                // 重提（内容之前提过）要说破：agent 得知道自己没建出新的东西，
                // 也不能把「还在等人裁决」读成「又交了一份」。
                var replayed = !created;
                return new MemoryProposeToolResult(
                    true, null, null, candidate, replayed,
                    replayed
                        ? candidate.Status == nameof(MemoryCandidateStatus.Pending)
                            ? "这份修订建议之前已经提过，还在等人裁决，没有重复记；在裁决之前条目照旧是原来的版本。"
                            : $"这份修订建议之前已经提过（现在：{UiText.MemoryCandidateStatusLabel(Enum.Parse<MemoryCandidateStatus>(candidate.Status))}），没有重复记。"
                        : "修订建议已记下，等人裁决；在裁决之前条目照旧是原来的版本。", ConflictsWith: []);
            }

            var scopeInfo = await ResolveScopeAsync(projectId, cancellationToken);
            var (entry, fresh) = await memories.ProposeResultAsync(
                scopeInfo.ProjectId, title, body, type, summary, scope, taskId ?? scopeInfo.TaskId, evidence, agentId,
                cancellationToken);

            // 重提：内容之前提过（不管那条现在是待确认、使用中还是被收起），返回的是原来那条。
            var duplicate = !fresh;
            var state = UiText.MemoryStatusLabel(entry.Status);
            // 项目里已有同名不同结论、或文字相近的另一条：带出来，人确认时会并排比较
            var conflicts = duplicate || entry.Status == nameof(MemoryStatus.Pending)
                ? await memories.ConflictsAsync(entry.ProjectId, [entry.Id], cancellationToken)
                : [];
            return new MemoryProposeToolResult(
                true, null, entry, null, duplicate,
                !duplicate
                    ? "已记为待确认：人确认之后才进入使用中，别的会话才读得到。"
                    : entry.Status == nameof(MemoryStatus.Pending)
                        ? "这条经验之前已经提过，还在等人确认，没有重复记。"
                        : $"这条经验之前已经提过，现在「{state}」（第 {entry.Version} 版），没有重复记。",
                conflicts);
        }
        catch (Exception ex) when (ex is GuanfuException or NotFoundException or InvalidOperationException or ArgumentException)
        {
            return MemoryProposeToolResult.Fail(ex.Message);
        }
    }

    [McpServerTool(Name = "guanfu_reference_memory")]
    [Description(
        "在交接或任务记录里附上一条记忆的某个版本作依据：引用的是哪一版、为什么用（reason 写一句）。" +
        "接手的人取上下文包 / 交接包时，这个活引用过的记忆排在 memory 索引最前面，并注明之后有没有新版本；" +
        "用 guanfu_get_memory 带 versionId 读得回当时那一版。taskId 给的就是替那个活引用，不给用会话挂着的任务。" +
        "memoryId / versionId 从 guanfu_list_memories、guanfu_get_memory 或上下文包的 memory 索引里拿；versionId 不给就是当前版本。" +
        "记忆必须是同一个项目里的。同一条重复引用不会重复记。")]
    public async Task<MemoryReferenceToolResult> ReferenceAsync(
        Guid? memoryId = null,
        Guid? taskId = null,
        Guid? versionId = null,
        string? reason = null,
        [Description("谁引用的。不传就按凭证 / 会话 / 请求头自动记")]
        string? agentId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (memories is null)
            {
                return MemoryReferenceToolResult.Fail("记忆服务没注册。");
            }

            if (memoryId is not { } id)
            {
                return MemoryReferenceToolResult.Fail("要引用哪条记忆：给 memoryId。");
            }

            // 条目自己知道属于哪个项目 —— 显式传了 taskId / 会话挂着别的项目时，服务层会拒
            var scope = await ResolveScopeAsync(await memories.ProjectOfAsync(id, cancellationToken), cancellationToken);
            var forTask = taskId ?? scope.TaskId;
            if (forTask is not { } task)
            {
                return MemoryReferenceToolResult.Fail("引用是挂在活上的：给 taskId，或先绑一个挂着任务的会话。");
            }

            var reference = await memories.ReferenceAsync(
                task, id, versionId, reason, agentId ?? sessions?.CurrentAgentId, TaskEventSource.Agent, cancellationToken);
            return new MemoryReferenceToolResult(
                true, null, reference,
                $"已记下：这个活引用了「{reference.EntryTitle}」第 {reference.Version} 版"
                + (reference.IsCurrent ? "（就是当前版）。" : "；它之后又有了新版本，取上下文包时会注明。"));
        }
        catch (Exception ex) when (ex is GuanfuException or NotFoundException or InvalidOperationException or ArgumentException)
        {
            return MemoryReferenceToolResult.Fail(ex.Message);
        }
    }

    [McpServerTool(Name = "guanfu_sync_memories")]
    [Description(
        "请观复现在检查一遍某个原生记忆来源（Claude Code / Codex 的本地记忆）有没有更新。" +
        "只接受 sourceId —— 读哪个目录、读哪几类文件、归哪个项目都是人在项目设置的「记忆来源」里确认过的，这里不收路径。" +
        "只能从运行观复的那台机器上发起。来源需要重新确认、已停用、或项目已归档时不读文件，error 里说明原因。" +
        "新收进来的落成待确认、来源改了的落成候选，都等人裁决；这里只带回计数，不带内容。")]
    public async Task<MemorySyncToolResult> SyncAsync(
        Guid? sourceId,
        [Description("谁请求的。不传就按凭证 / 会话 / 请求头自动记")]
        string? agentId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (sources is null)
            {
                return MemorySyncToolResult.Fail("记忆来源服务没注册。");
            }

            if (sourceId is not { } id)
            {
                return MemorySyncToolResult.Fail("要同步哪个来源：给 sourceId（在项目设置的「记忆来源」里看）。");
            }

            // 来源目录在运行观复的那台机器上；远程调用让它去读，读到的也是服务器上别的地方
            if (localFiles is not { IsLocalCaller: true })
            {
                // 说清楚是哪一种不行：来源目录在运行观复的机器上，远程调用让它去读也读不到
                return MemorySyncToolResult.Fail(
                    "同步原生记忆只能在本机发起：来源目录在运行观复的那台机器上，远程调用读不到。");
            }

            var projectId = await sources.ProjectOfAsync(id, cancellationToken);
            if (projectId == Guid.Empty)
            {
                throw new NotFoundException("记忆来源", id);
            }

            // 跟会话、凭证的项目范围对账：拿着 A 项目的会话不能让 B 项目的来源去读盘
            await ResolveScopeAsync(projectId, cancellationToken);

            var result = await sources.SyncAsync(id, agentId ?? sessions?.CurrentAgentId, cancellationToken);
            // 没真同步（要重新确认、已停用…）就是失败：ok 与 error 不能同时各说各的
            return new MemorySyncToolResult(result.Sync is not null && result.Error is null,
                result.Warnings, result.Source, result.Sync, result.Error);
        }
        catch (Exception ex) when (ex is GuanfuException or NotFoundException or InvalidOperationException or ArgumentException)
        {
            return MemorySyncToolResult.Fail(ex.Message);
        }
    }

    private static bool IsAll(string status) =>
        string.Equals(status.Trim(), "all", StringComparison.OrdinalIgnoreCase) ||
        status.Trim() is "全部" or "*";

    /// <summary>
    /// 这次调用算在哪个项目上，并跟会话对账：拿着 A 项目的会话不能动 B 项目的记忆。
    /// </summary>
    private async Task<ProjectScope> ResolveScopeAsync(Guid? projectId, CancellationToken cancellationToken)
    {
        if (projects is not null)
        {
            return await projects.ResolveAsync(projectId, cancellationToken);
        }

        return projectId is { } id
            ? new ProjectScope(id, string.Empty, null, null, sessions?.CurrentAgentId)
            : throw new GuanfuException("当前调用没有绑定项目。请显式传 projectId。");
    }
}

/// <summary>列记忆的结果。失败时清单是空数组而不是 null —— 形状在失败时也不变。</summary>
public sealed record MemoryListToolResult(
    bool Ok,
    string? Error,
    Guid? ProjectId,
    int Total,
    int Offset,
    int Limit,
    IReadOnlyList<MemoryEntryDto> Items,
    int? NextOffset)
{
    public static MemoryListToolResult Fail(string error) => new(false, error, null, 0, 0, 0, [], null);
}

/// <summary>读一条记忆的结果：<see cref="Page"/> 是正文的一段，没读完时带下一页的游标。</summary>
public sealed record MemoryReadToolResult(bool Ok, MemoryPageDto? Page = null, string? Error = null)
{
    public static MemoryReadToolResult Fail(string error) => new(false, null, error);
}

/// <summary>
/// 同步一个来源的结果：只带计数与原因，不带任何内容 —— 片段归不归这个项目、算不算数都由人裁决。
/// <see cref="Sync"/> 为空表示这次没读文件（<see cref="Error"/> 说明原因）。
/// </summary>
public sealed record MemorySyncToolResult(
    bool Ok,
    IReadOnlyList<string> Warnings,
    MemorySourceDto? Source = null,
    MemorySyncCountsDto? Sync = null,
    string? Error = null)
{
    public static MemorySyncToolResult Fail(string error) => new(false, [], null, null, error);
}

/// <summary>
/// 提议的结果。新经验落在 <see cref="Memory"/>，修订建议落在 <see cref="Candidate"/>。
/// <see cref="Duplicate"/> 为真表示这份内容之前提过，返回的是原来那条。
/// </summary>
public sealed record MemoryProposeToolResult(
    bool Ok,
    string? Error = null,
    MemoryEntryDto? Memory = null,
    MemoryCandidateDto? Candidate = null,
    bool Duplicate = false,
    string? Message = null,
    /// <summary>
    /// 项目里跟这条同名不同结论、或文字相近的条目：都留着，由人比较。
    /// 任何一条路径都不给 null（规矩 3：清单字段失败时给空数组）—— 类型留着可空只是因为位置参数的默认值。
    /// </summary>
    IReadOnlyList<MemoryConflictDto>? ConflictsWith = null)
{
    public static MemoryProposeToolResult Fail(string error) => new(false, error) { ConflictsWith = [] };
}

/// <summary>引用一条记忆版本的结果。</summary>
public sealed record MemoryReferenceToolResult(
    bool Ok,
    string? Error = null,
    MemoryReferenceDto? Reference = null,
    string? Message = null)
{
    public static MemoryReferenceToolResult Fail(string error) => new(false, error);
}
