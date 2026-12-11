using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;

namespace Guanfu.Web.Api;

/// <summary>
/// 项目记忆的 REST 入口。
///
/// 读是开放的工作面（与 MCP 的 guanfu_list_memories / guanfu_get_memory 同一个服务）。
/// 写只放**人裁决**的那几个动作 —— agent 在 MCP 那边只能提议，状态由人改；
/// 这些写入口与归档项目同权，要人工凭证（<see cref="HumanTokenPolicy"/>）。
/// 挂在 GuanfuApi 那个分组上：统一错误出口、端点分类对账都跟着走。
/// </summary>
public static class MemoryApi
{
    public static IEndpointRouteBuilder MapMemoryApi(this IEndpointRouteBuilder api)
    {
        api.MapGet("/projects/{projectId:guid}/memories", async (
            Guid projectId, MemoryService memories, CancellationToken ct,
            string? keyword = null, string? status = null, string? type = null, Guid? taskId = null,
            string? origin = null,
            int offset = 0, int limit = MemoryService.DefaultPageSize) =>
        {
            if (!string.IsNullOrWhiteSpace(origin) && UiText.NormalizeMemoryOrigin(origin) is null)
            {
                throw new GuanfuException($"认不出的来源「{origin}」。可用：agent、human、{UiText.MemorySourceToolLabel(MemorySourceTool.Claude)}、{UiText.MemorySourceToolLabel(MemorySourceTool.Codex)}。");
            }

            // status 不给 = 只列使用中的（与 MCP 同一个默认）；all = 全部
            MemoryStatus? only = MemoryStatus.Active;
            if (string.Equals(status?.Trim(), "all", StringComparison.OrdinalIgnoreCase))
            {
                only = null;
            }
            else if (!string.IsNullOrWhiteSpace(status))
            {
                only = ParseStatus(status);
            }

            var (items, total) = await memories.ListAsync(
                projectId, keyword, only, ParseKind(type), taskId, offset, limit, ct, origin: origin);
            // 元组直接序列化会变成 Item1 / Item2，给个有名字的形状
            return Results.Ok(new { items, total });
        });

        api.MapGet("/memories/{entryId:guid}", async (
            Guid entryId, MemoryService memories, CancellationToken ct, Guid? versionId = null) =>
            Results.Ok(await memories.GetAsync(entryId, versionId, ct)));

        // 人直接写一条：不走「提议 → 确认」。
        api.MapPost("/projects/{projectId:guid}/memories", async (
            Guid projectId, MemoryEditRequest request, MemoryService memories, CancellationToken ct) =>
            Results.Ok(await memories.CreateAsync(
                projectId, request.ToEdit(), taskId: request.TaskId, note: request.Note, cancellationToken: ct)));

        // 确认一条提议。正文可以不带（只是点头）；带了内容就是「改完再确认」。
        api.MapPost("/memories/{entryId:guid}/confirm", async (
            Guid entryId, MemoryEditRequest? request, MemoryService memories, CancellationToken ct) =>
            Results.Ok(await memories.ConfirmAsync(
                entryId,
                expectedVersionId: request?.ExpectedVersionId,
                edit: request?.ToEditOrNull(),
                note: request?.Note,
                cancellationToken: ct)));

        // 人改一条使用中的记忆：改一次多一版，旧版永远留着。
        api.MapPost("/memories/{entryId:guid}/revise", async (
            Guid entryId, MemoryEditRequest request, MemoryService memories, CancellationToken ct) =>
            Results.Ok(await memories.ReviseAsync(
                entryId, request.ToEdit(), expectedVersionId: request.ExpectedVersionId, note: request.Note,
                cancellationToken: ct)));

        // 收起 / 恢复：收起来不是删除（正文与版本历史都在）。
        api.MapPost("/memories/{entryId:guid}/retire", async (
            Guid entryId, MemoryEditRequest? request, MemoryService memories, CancellationToken ct) =>
            Results.Ok(await memories.RetireAsync(
                entryId, expectedVersionId: request?.ExpectedVersionId, reason: request?.Note, cancellationToken: ct)));

        api.MapPost("/memories/{entryId:guid}/restore", async (
            Guid entryId, MemoryEditRequest? request, MemoryService memories, CancellationToken ct) =>
            Results.Ok(await memories.RestoreAsync(
                entryId, expectedVersionId: request?.ExpectedVersionId, reason: request?.Note, cancellationToken: ct)));

        // 用另一条取代这一条（结论过时了、有更准的说法）。
        api.MapPost("/memories/{entryId:guid}/supersede", async (
            Guid entryId, MemoryEditRequest? request, MemoryService memories, CancellationToken ct) =>
        {
            if (request?.ByEntryId is not { } byEntryId)
            {
                throw new GuanfuException("要说清用哪一条取代：请求里带 byEntryId。");
            }

            return Results.Ok(await memories.SupersedeAsync(
                entryId, byEntryId, expectedVersionId: request.ExpectedVersionId, note: request.Note, cancellationToken: ct));
        });

        // 置顶 / 取消置顶：只改排序，不产生版本。
        api.MapPost("/memories/{entryId:guid}/pin", async (
            Guid entryId, MemoryEditRequest? request, MemoryService memories, CancellationToken ct) =>
            Results.Ok(await memories.SetPinnedAsync(entryId, request?.Pinned ?? false, cancellationToken: ct)));

        // 裁决 agent 的修订建议：采纳（可以顺手改）或忽略。
        api.MapPost("/memories/candidates/{candidateId:guid}/decide", async (
            Guid candidateId, MemoryEditRequest? request, MemoryService memories, CancellationToken ct) =>
            Results.Ok(await memories.DecideCandidateAsync(
                candidateId,
                accept: request?.Accept ?? false,
                edit: request?.ToEditOrNull(),
                note: request?.Note,
                cancellationToken: ct)));

        // ---- 原生记忆的来源 ----
        // 读哪个本机目录、读哪几类文件、把哪几段收进这个项目，都是人的决定：
        // 预览、收录、同步、改设置、移除全都要人工凭证（HumanTokenPolicy），agent 那边只有一个
        // 「请同步已启用的来源」的 MCP 工具。
        api.MapGet("/projects/{projectId:guid}/memories/sources", async (
            Guid projectId, MemorySourceService sources, CancellationToken ct) =>
            Results.Ok(await sources.ListAsync(projectId, ct)));

        api.MapGet("/memories/sources/{sourceId:guid}", async (
            Guid sourceId, MemorySourceService sources, CancellationToken ct) =>
            Results.Ok(await sources.GetAsync(sourceId, ct)));

        // 预览会读本机目录：路径是人给的，没有凭证不能拿它探路
        api.MapPost("/projects/{projectId:guid}/memories/sources/preview", async (
            Guid projectId, MemorySourcePreviewRequest request, MemorySourceService sources, CancellationToken ct) =>
            Results.Ok(await sources.PreviewAsync(
                projectId, ParseTool(request.Tool), request.Path, UiText.ParseMemoryScope(request.Scope),
                who: null, cancellationToken: ct)));

        api.MapPost("/projects/{projectId:guid}/memories/sources", async (
            Guid projectId, MemorySourceImportRequest request, MemorySourceService sources, CancellationToken ct) =>
            Results.Ok(await sources.ImportAsync(
                projectId, ParseTool(request.Tool), request.Path, UiText.ParseMemoryScope(request.Scope),
                request.Fingerprint, request.Keys ?? [], request.Actor, ct)));

        api.MapPost("/memories/sources/{sourceId:guid}/sync", async (
            Guid sourceId, MemoryActorRequest? request, MemorySourceService sources, CancellationToken ct) =>
            Results.Ok(await sources.SyncAsync(sourceId, request?.Actor, ct)));

        // 重新确认（换机、重置过人工凭证、目录换了位置）：带着重新预览拿到的指纹，授权在本机重签一次；不收片段
        api.MapPost("/memories/sources/{sourceId:guid}/reconfirm", async (
            Guid sourceId, MemorySourceReconfirmRequest request, MemorySourceService sources, CancellationToken ct) =>
            Results.Ok(await sources.ReconfirmAsync(sourceId, request.Path, request.Fingerprint, request.Actor, ct)));

        api.MapPost("/memories/sources/{sourceId:guid}/settings", async (
            Guid sourceId, MemorySourceSettingsRequest request, MemorySourceService sources, CancellationToken ct) =>
        {
            if (request.AutoSync is null && request.Paused is null)
            {
                throw new GuanfuException("要改哪一项：autoSync（定时检查）或 paused（停用）。");
            }

            var updated = request.AutoSync is { } autoSync
                ? await sources.SetAutoSyncAsync(sourceId, autoSync, request.Actor, ct)
                : null;
            return Results.Ok(request.Paused is { } paused
                ? await sources.SetPausedAsync(sourceId, paused, request.Actor, ct)
                : updated!);
        });

        // DELETE 不带请求体：谁删的放查询参数
        api.MapDelete("/memories/sources/{sourceId:guid}", async (
            Guid sourceId, MemorySourceService sources, CancellationToken ct, string? actor = null) =>
        {
            await sources.RemoveAsync(sourceId, actor, ct);
            return Results.Ok(new { ok = true });
        });

        // ---- 任务对记忆版本的显式引用 ----
        // 留引用是开放端点（与登记产物同一档：agent 走 MCP 的 guanfu_reference_memory，脚本可以走这条）；
        // 撤引用是把声明出去的依据收回来，得有人点头 —— 要人工凭证。
        api.MapPost("/tasks/{taskId:guid}/memory-references", async (
            Guid taskId, MemoryReferenceRequest request, MemoryService memories, CancellationToken ct) =>
        {
            if (request.MemoryId is not { } memoryId)
            {
                throw new GuanfuException("要引用哪条记忆：请求里带 memoryId。");
            }

            // 这个端点是开放的（脚本也能调）：谁留的引用照实记 —— 带了 agentId 就是 agent 留的，
            // 没带才是人。写死成「人」会把脚本与 agent 的引用洗成人签的字。
            var source = string.IsNullOrWhiteSpace(request.AgentId) ? TaskEventSource.Human : TaskEventSource.Agent;
            return Results.Ok(await memories.ReferenceAsync(
                taskId, memoryId, request.VersionId, request.Reason, request.AgentId, source, ct));
        });

        api.MapGet("/tasks/{taskId:guid}/memory-references", async (
            Guid taskId, MemoryService memories, CancellationToken ct) =>
            Results.Ok(await memories.ListReferencesAsync(taskId: taskId, cancellationToken: ct)));

        api.MapDelete("/memories/references/{referenceId:guid}", async (
            Guid referenceId, MemoryService memories, CancellationToken ct, string? actor = null) =>
        {
            await memories.UnreferenceAsync(referenceId, actor, ct);
            return Results.Ok(new { ok = true });
        });

        // ---- 迁移项目记忆：单项目记忆包 ----
        // 包里是记忆正文，导入会往项目里写 —— 导出、预览、合并、撤销都要人工凭证
        // （/projects/{id}/memories/... 下的写请求 HumanTokenPolicy 一并拦着）。
        api.MapPost("/projects/{projectId:guid}/memories/export", async (
            Guid projectId, MemoryExportRequest? request, MemoryPackageService packages, CancellationToken ct) =>
        {
            var (bytes, fileName) = await packages.ExportAsync(projectId, request?.EntryIds, cancellationToken: ct);
            return Results.File(bytes, "application/zip", fileName);
        });

        // 预览只是看：一样都不写。包用 multipart 的 file 字段传。
        api.MapPost("/projects/{projectId:guid}/memories/import/preview", async (
            HttpRequest request, Guid projectId, MemoryPackageService packages, CancellationToken ct) =>
            Results.Ok(await packages.PreviewAsync(projectId, await ReadPackageAsync(request, ct), ct)));

        // 合并：带上预览给的 fingerprint；分叉的那些在 choices 里说选哪一边（JSON：{"条目标识": "package" | "local" | "skip"}）
        api.MapPost("/projects/{projectId:guid}/memories/import", async (
            HttpRequest request, Guid projectId, MemoryPackageService packages, CancellationToken ct) =>
        {
            var form = await request.ReadFormAsync(ct);
            var choices = string.IsNullOrWhiteSpace(form["choices"]) ? null : Guanfu.Application.GuanfuJson.Deserialize<Dictionary<Guid, string>>(form["choices"]!);
            return Results.Ok(await packages.ImportAsync(
                projectId, await ReadPackageAsync(request, ct, form), form["fingerprint"].ToString(), choices, cancellationToken: ct));
        });

        api.MapGet("/projects/{projectId:guid}/memories/import-batches", async (
            Guid projectId, MemoryPackageService packages, CancellationToken ct) =>
            Results.Ok(await packages.ListBatchesAsync(projectId, ct)));

        api.MapPost("/projects/{projectId:guid}/memories/import-batches/{batchId:guid}/undo", async (
            Guid projectId, Guid batchId, MemoryPackageService packages, CancellationToken ct) =>
            Results.Ok(await packages.UndoAsync(projectId, batchId, cancellationToken: ct)));

        // 「待确认」视图用：这一页里哪几条跟项目里别的条目同名不同结论、或文字相近
        api.MapGet("/projects/{projectId:guid}/memories/conflicts", async (
            Guid projectId, MemoryService memories, CancellationToken ct, string? ids = null) =>
        {
            var wanted = (ids ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(value => Guid.TryParse(value, out var id) ? id : (Guid?)null)
                .Where(id => id is not null)
                .Select(id => id!.Value)
                .ToList();
            return Results.Ok(await memories.ConflictsAsync(projectId, wanted, ct));
        });

        return api;
    }

    /// <summary>把上传的记忆包读进内存（不落盘），超限就说清。</summary>
    private static async Task<byte[]> ReadPackageAsync(HttpRequest request, CancellationToken ct, IFormCollection? form = null)
    {
        form ??= request.HasFormContentType ? await request.ReadFormAsync(ct) : null;
        var file = form?.Files.GetFile("file") ?? form?.Files.FirstOrDefault()
            ?? throw new GuanfuException("要上传记忆包文件（.zip）：multipart/form-data，字段名 file。");
        if (file.Length > MemoryPackageFormat.MaxPackageBytes)
        {
            throw new GuanfuException($"记忆包超过 {MemoryPackageFormat.MaxPackageBytes / 1024 / 1024} MB，不收。");
        }

        await using var stream = file.OpenReadStream();
        using var buffer = new MemoryStream((int)file.Length);
        await stream.CopyToAsync(buffer, ct);
        return buffer.ToArray();
    }

    private static MemorySourceTool ParseTool(string? tool) =>
        UiText.TryParseMemorySourceTool(tool, out var parsed)
            ? parsed
            : throw new GuanfuException($"认不出的来源类型「{tool}」。可用：{string.Join("、", Enum.GetValues<MemorySourceTool>().Select(UiText.MemorySourceToolLabel))}。");

    private static MemoryStatus ParseStatus(string status) =>
        UiText.TryParseMemoryStatus(status, out var parsed)
            ? parsed
            : throw new GuanfuException(
                $"认不出的状态「{status}」。可用：{string.Join("、", Enum.GetValues<MemoryStatus>().Select(UiText.MemoryStatusLabel))}，all 表示全部。");

    private static MemoryKind? ParseKind(string? type)
    {
        if (string.IsNullOrWhiteSpace(type))
        {
            return null;
        }

        return UiText.TryParseMemoryKind(type, out var parsed)
            ? parsed
            : throw new GuanfuException($"认不出的类型「{type}」。可用：{UiText.MemoryKindNames()}。");
    }
}

/// <summary>预览一个来源目录。</summary>
public sealed record MemorySourcePreviewRequest(string Tool, string Path, string? Scope = null);

/// <summary>收录：工具、目录、范围、预览时拿到的指纹、选中的片段。</summary>
public sealed record MemorySourceImportRequest(
    string Tool,
    string Path,
    string? Scope,
    string Fingerprint,
    IReadOnlyList<string>? Keys,
    string? Actor = null);

/// <summary>只是记一下是谁做的。</summary>
public sealed record MemoryActorRequest(string? Actor = null);

/// <summary>重新确认一个来源：现在读哪个目录（可以是换机之后的新位置），带着这个目录刚预览到的指纹。</summary>
public sealed record MemorySourceReconfirmRequest(string Path, string Fingerprint, string? Actor = null);

/// <summary>给一个活附上记忆版本的引用。</summary>
public sealed record MemoryReferenceRequest(
    Guid? MemoryId = null,
    Guid? VersionId = null,
    string? Reason = null,
    /// <summary>脚本 / agent 调这个端点时带上自己的标识：引用记在它名下，而不是记成人留的。</summary>
    string? AgentId = null);

/// <summary>导出记忆包：不给 entryIds 就是全部确认过的。</summary>
public sealed record MemoryExportRequest(IReadOnlyList<Guid>? EntryIds = null);

/// <summary>改来源的设置：定时检查、停用。</summary>
public sealed record MemorySourceSettingsRequest(bool? AutoSync = null, bool? Paused = null, string? Actor = null);

/// <summary>
/// 改一条记忆的请求体。新建 / 确认时顺手改 / 修订 / 采纳时改 / 收起 / 置顶 都用它 ——
/// 哪个动作用到哪几个字段由端点自己挑，给了内容的才算「要改内容」。
/// 类型（type）认枚举名也认中文。
/// </summary>
public sealed record MemoryEditRequest(
    string? Title = null,
    string? Body = null,
    string? Summary = null,
    string? Type = null,
    string? Scope = null,
    string? Evidence = null,
    Guid? TaskId = null,
    // 下面是各动作自己的参数
    Guid? ExpectedVersionId = null,
    string? Note = null,
    Guid? ByEntryId = null,
    bool? Pinned = null,
    bool? Accept = null)
{
    /// <summary>有没有带内容：没带就只是改状态（比如单纯确认一条提议）。</summary>
    public bool HasContent =>
        Title is not null || Body is not null || Summary is not null || Type is not null || Scope is not null || Evidence is not null;

    /// <summary>带了内容才转；没带给 null（端点据此区分「只是点头」和「改完再确认」）。</summary>
    public MemoryEditInput? ToEditOrNull() => HasContent ? ToEdit() : null;

    /// <summary>照着请求拼一份内容（类型没给就是「不改」，新建时服务层按默认类型落）。</summary>
    public MemoryEditInput ToEdit() => new(
        Title: Title,
        Body: Body,
        Summary: Summary,
        Kind: Type is null || string.IsNullOrWhiteSpace(Type)
            ? (MemoryKind?)null
            : UiText.TryParseMemoryKind(Type, out var kind)
                ? kind
                : throw new GuanfuException($"认不出的类型「{Type}」。可用：{UiText.MemoryKindNames()}。"),
        Scope: Scope,
        SourceExcerpt: Evidence);
}
