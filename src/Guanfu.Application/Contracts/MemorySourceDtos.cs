using Guanfu.Domain;

namespace Guanfu.Application.Contracts;

/// <summary>
/// 预览里的一段：<see cref="Excerpt"/> 是正文的开头（够人认出是哪一条），收进去的是全文。
/// <see cref="Ticked"/> 是默认勾不勾，<see cref="Note"/> 说明为什么（像是哪个项目的、个人偏好、已经收过）。
/// </summary>
public sealed record MemorySourceFragmentDto(
    string Key,
    string File,
    string Fragment,
    string Title,
    string? Summary,
    string Excerpt,
    string Kind,
    string? Evidence,
    bool Ticked,
    string? Note);

/// <summary>一次预览。不落库 —— 没选的片段不进项目库。</summary>
public sealed record MemorySourcePreviewDto(
    string Fingerprint,
    string Tool,
    string ToolLabel,
    string RootPath,
    string Scope,
    string ScopeLabel,
    IReadOnlyList<MemorySourceFragmentDto> Fragments,
    IReadOnlyList<string> Warnings,
    bool Complete,
    int Ticked,
    int Total);

/// <summary>一次同步的计数。只算归到当前项目的内容 —— 别的项目的片段只进「跳过」。</summary>
public sealed record MemorySyncCountsDto(int Added, int Changed, int Unchanged, int Duplicate, int Skipped, int Failed, int Scanned, bool Complete);

/// <summary>最近一次同步（或收录）留下的记录。</summary>
public sealed record MemorySyncRecordDto(string Action, string? By, DateTimeOffset At, MemorySyncCountsDto Counts, int Warnings);

public sealed record MemorySourceDto(
    Guid Id,
    Guid ProjectId,
    string Tool,
    string ToolLabel,
    string RootPath,
    string Scope,
    string ScopeLabel,
    string State,
    string StateLabel,
    string? StateHint,
    bool AutoSync,
    bool Paused,
    DateTimeOffset AuthorizedAt,
    string AuthorizedBy,
    DateTimeOffset? LastSyncAt,
    DateTimeOffset? LastSuccessAt,
    MemorySyncRecordDto? LastSync,
    int Entries,
    int MissingFiles);

/// <summary>一次同步的结果。没读文件就返回时 <see cref="Sync"/> 为空，<see cref="Error"/> 说明原因。</summary>
public sealed record MemorySourceSyncResultDto(
    MemorySourceDto Source,
    MemorySyncCountsDto? Sync,
    IReadOnlyList<string> Warnings,
    string? Error);
