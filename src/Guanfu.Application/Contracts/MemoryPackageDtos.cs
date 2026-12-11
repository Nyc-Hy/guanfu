using System.Text.Json;

namespace Guanfu.Application.Contracts;

/// <summary>记忆包的清单（<c>manifest.json</c>）：从哪个项目导出的、哪一版格式、正文文件的校验值。</summary>
public sealed record MemoryPackageManifestDto(
    string Format,
    int Version,
    DateTimeOffset ExportedAt,

    /// <summary>来源项目的谱系：就是这个项目自己的标识。映射按它建，重导沿用。</summary>
    Guid Lineage,
    string ProjectName,

    /// <summary>装正文的文件名。</summary>
    string Content,

    /// <summary>正文文件的 SHA-256（小写十六进制）。</summary>
    string Sha256);

/// <summary>
/// 条目的出处：哪个工具、哪个相对位置、哪一段。绝对路径与授权不进包。
/// <see cref="ContentHash"/> 是收进来时那份原文的摘要值（可移植）：换机之后人重新接入同一份笔记时，
/// 靠它认出「这段话这个项目已经收过」，挂回已有的条目，不再建一条。
/// </summary>
public sealed record MemoryPackageLinkDto(string Tool, string RelativePath, string Fragment, string? ContentHash = null);

/// <summary>这一条在别的谱系里的标识（它自己也是从别的项目合进来的）：重导时按它认亲。</summary>
public sealed record MemoryPackageAliasDto(Guid Lineage, Guid Id);

/// <summary>
/// 包里的一个版本。与库里的 <c>MemoryVersion</c> 一一对应，正文带着校验值。
/// <see cref="Aliases"/>：这一版在别的谱系里的标识（它是从别的项目合进来的）—— 判「能不能快进」要按它认祖先。
/// </summary>
public sealed record MemoryPackageVersionDto(
    Guid Id,
    int Number,
    Guid? ParentVersionId,
    string Title,
    string? Summary,
    string Body,
    string Kind,
    string? Scope,
    string Status,
    Guid? SupersededById,
    bool Pinned,
    string? SourceExcerpt,
    string Author,
    string? ConfirmedBy,
    DateTimeOffset SourceTime,
    DateTimeOffset CreatedAt,
    string ContentHash,
    string? Note,
    IReadOnlyList<MemoryPackageAliasDto>? Aliases = null,

    /// <summary>合并分叉时取自的那一支（另一个父版本）。不带它，再迁一次就追不到当时采用的是哪一边的结论。</summary>
    Guid? OtherParentVersionId = null);

/// <summary>包里的一条记忆：当前状态、出处、全部版本。待确认的不进包。</summary>
public sealed record MemoryPackageEntryDto(
    Guid Id,
    string Title,
    string? Summary,
    string Kind,
    string? Scope,
    string Status,
    Guid? SupersededById,
    bool Pinned,
    string Origin,
    string OriginAuthor,
    string Author,
    string? ConfirmedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    Guid CurrentVersionId,

    /// <summary>是在哪个活里得出的。任务不随包走：到了目标机对得上才恢复成链接，对不上留作来源说明。</summary>
    Guid? RelatedTaskId,
    string? RelatedTaskKey,
    string? RelatedTaskTitle,
    IReadOnlyList<MemoryPackageLinkDto> Links,
    IReadOnlyList<MemoryPackageAliasDto> Aliases,
    IReadOnlyList<MemoryPackageVersionDto> Versions);

/// <summary>包里的全部内容（<c>memory.json</c>）。</summary>
public sealed record MemoryPackageDocumentDto(
    MemoryPackageManifestDto Manifest,
    IReadOnlyList<MemoryPackageEntryDto> Entries);

// ------------------------------------------------------------------
// 导入：预览与结果
// ------------------------------------------------------------------

/// <summary>预览里这一条打算怎么处理。</summary>
public static class MemoryImportActions
{
    /// <summary>本项目里没有：新建一条。</summary>
    public const string Add = "Add";

    /// <summary>本项目的那条停在这一版的祖先上、没分叉：把包里后来的版本接上去。</summary>
    public const string FastForward = "FastForward";

    /// <summary>两边各自改过：由人选，保留本项目的还是采用包里的。</summary>
    public const string Conflict = "Conflict";

    /// <summary>一模一样，或者本项目的那条比包里的还新：不动。</summary>
    public const string Exists = "Exists";

    public static readonly IReadOnlyList<string> All = [Add, FastForward, Conflict, Exists];

}

/// <summary>分叉的那一条人选了哪一边。</summary>
public static class MemoryImportChoices
{
    /// <summary>保留本项目现在的内容，不动。</summary>
    public const string KeepLocal = "local";

    /// <summary>把包里现在的结论作为新的一版接上（旧版本都留着）。</summary>
    public const string TakePackage = "package";

    /// <summary>这一条这次不合。</summary>
    public const string Skip = "skip";

    public static string Normalize(string? choice, string action) => choice?.Trim().ToLowerInvariant() switch
    {
        KeepLocal => KeepLocal,
        TakePackage => TakePackage,
        Skip => Skip,
        _ => action == MemoryImportActions.Conflict ? KeepLocal : TakePackage
    };
}

/// <summary>
/// 预览里的一条。<see cref="PackageBody"/> 与 <see cref="LocalBody"/> 只在要比一比的时候给（分叉、可快进），
/// 界面并排摆。
/// </summary>
public sealed record MemoryImportItemDto(
    Guid SourceId,
    string Title,
    string Status,
    int PackageVersion,
    string Action,
    string Note,
    Guid? LocalId,
    string? LocalTitle,
    string? LocalStatus,
    int LocalVersion,
    string? PackageScope,
    string? LocalScope,
    string? PackageBody,
    string? LocalBody,
    string? RelatedTaskKey,
    string? RelatedTaskTitle,
    bool LocalTaskFound);

/// <summary>导入预览：每一条怎么处理、有几条要人选、依据的是本项目现在的哪几版（提交时复核）。</summary>
public sealed record MemoryImportPreviewDto(
    string PackageHash,
    Guid Lineage,
    string ProjectName,
    DateTimeOffset ExportedAt,

    /// <summary>包就是从这个项目导出去的（同谱系）：条目按标识直接对上。</summary>
    bool SameLineage,
    IReadOnlyList<MemoryImportItemDto> Items,
    int ToAdd,
    int ToFastForward,
    int ToChoose,
    int Unchanged,
    IReadOnlyList<string> Warnings,

    /// <summary>预览所依据的本项目版本快照的摘要值。提交时对不上就要求重新预览。</summary>
    string Fingerprint);

/// <summary>导入动了的一条：动作、之前停在哪一版、之后停在哪一版（撤销时按它判断事后有没有再改过）。</summary>
public sealed record MemoryImportChangeDto(Guid Id, string Title, string Action, Guid? PreviousVersionId, Guid VersionId);

/// <summary>一次导入的结果。批次标识是算出来的：重试、重复导入拿回的是同一个。</summary>
public sealed record MemoryImportResultDto(
    Guid BatchId,
    Guid ProjectId,
    Guid SourceLineage,
    string SourceName,
    string PackageHash,
    DateTimeOffset At,
    string By,
    IReadOnlyList<MemoryImportChangeDto> Changes,
    IReadOnlyList<string> Warnings,

    /// <summary>这次没合：同一个包、同一份选择之前导过，拿回的是原结果。</summary>
    bool Repeated = false,
    DateTimeOffset? UndoneAt = null);

/// <summary>按批次撤销的结果。</summary>
public sealed record MemoryImportUndoDto(int Retired, int Restored, int Skipped, IReadOnlyList<string> Notes);
