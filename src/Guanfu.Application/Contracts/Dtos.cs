using Guanfu.Domain;

namespace Guanfu.Application.Contracts;

public sealed record ProjectSummaryDto(
    Guid Id,
    string Name,
    string? Description,
    double Progress,
    int TotalTasks,
    int DoneTasks,
    int BlockedTasks,
    int ActiveTasks,
    DateTimeOffset? LastActivityAt,
    bool Stale,
    string? RepoPath,
    string? Branch,
    string? RepoRemote,
    /// <summary>所属工作区（工作区级规约是所有项目通用的底线）。</summary>
    Guid WorkspaceId,
    /// <summary>
    /// 规范化后的仓库根（绑定键）。为空表示项目还没绑仓库 ——
    /// agent 在这个仓库里干活就落不到本项目上。
    /// </summary>
    string? RepoRoot = null,
    /// <summary>归档了：从侧栏、总览、项目列表里收起来了，但什么都没删，随时能恢复。</summary>
    bool IsArchived = false,
    DateTimeOffset? ArchivedAt = null);

public sealed record TaskSummaryDto(
    Guid Id,
    Guid ProjectId,
    string ProjectName,
    string Title,
    TaskStatus Status,
    string? ClaimedBy,
    DateTimeOffset? LeaseExpiresAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? LastActivityAt,
    bool Stale,
    Guid? MilestoneId = null,
    string? Key = null,
    TaskType Type = TaskType.Requirement,
    bool IsArchived = false,
    /// <summary>负责人（人名或 agent id）。</summary>
    string? Assignee = null,
    /// <summary>负责人是哪个成员（可见性按它算）。</summary>
    Guid? AssigneeMemberId = null,
    /// <summary>优先级。</summary>
    TaskPriority Priority = TaskPriority.Normal,
    /// <summary>截止日。</summary>
    DateTimeOffset? DueAt = null,
    /// <summary>在项目进度里的权重。</summary>
    double Weight = 1d,
    /// <summary>还没完成的前置任务数。大于 0 表示这任务现在动不了。</summary>
    int PendingDependencies = 0,
    /// <summary>描述（需求说明）。以前只进不出：能填、能搜到，但哪儿都不显示 —— 现在随任务一起带出来。</summary>
    string? Description = null,
    string? Branch = null,
    /// <summary>
    /// 流水总条数。**只在按 id 取单个任务时填**（guanfu_get_task）；
    /// 列表里是 null —— 逐条查会把列表接口拖成 N+1。
    /// </summary>
    int? EventCount = null,
    /// <summary>最近一条流水（新到旧的第一条）。同样只在取单个任务时填。</summary>
    StatusEventDto? LastEvent = null);

/// <summary>项目配置。跟概览分开：概览是给人看的汇总，配置是给人和 agent 改的字段集合。</summary>
public sealed record ProjectConfigDto(
    Guid Id,
    string Name,
    string? Description,
    string? RepoPath,
    string? RepoRemote,
    string? DefaultBranch,
    IReadOnlyList<string> AllowedCommands,
    string? AgentCommand,
    string? NotificationWebhookUrl,
    string? NotificationFormat,
    /// <summary>规范化后的仓库根（绑定键）。为空表示项目还没绑仓库。</summary>
    string? RepoRoot = null,
    /// <summary>
    /// 仓库相关的提醒。
    ///
    /// 两件事会提醒人：
    /// ① 有别的项目也绑了同一个仓库 —— 同一个仓库绑两个项目是允许的
    ///    （前后端同仓可以各绑各的子目录），但**完全相同**的目录会让
    ///    「agent 按目录认项目」分不出来，那时必须显式指定 projectId；
    /// ② 目录现在还不存在 —— agent 在这里干活前要先把它建出来或 clone 进来。
    ///
    /// 在绑定的那一刻就讲清楚，别等 agent 撞了墙才发现。
    /// </summary>
    string? RepoWarning = null,
    /// <summary>同时最多几个 agent 能领活（0 = 不限）。</summary>
    int MaxConcurrentAgents = 0,
    /// <summary>每个任务最多能调多少次工具（0 = 不限）。</summary>
    int MaxToolCallsPerTask = 0,
    /// <summary>归档了：从侧栏、总览、项目列表里收起来了，但什么都没删。</summary>
    bool IsArchived = false,
    ReviewFindingTaxonomy? ReviewFindingTaxonomy = null,
    ReleaseScriptTaxonomy? ReleaseScriptTaxonomy = null);

public sealed record StatusEventDto(
    Guid Id,
    TaskStatus? From,
    TaskStatus? To,
    string Source,
    string? Actor,
    string? Note,
    DateTimeOffset CreatedAt,
    /// <summary>机器可读的事件类型（如 status.changed）。</summary>
    string? EventType = null,
    /// <summary>结构化载荷（JSON 字符串）。</summary>
    string? Payload = null,
    /// <summary>实际发生时间（补报时与记录时间不同）。为空表示没补报。</summary>
    DateTimeOffset? OccurredAt = null);

public sealed record TaskHistoryPage<T>(IReadOnlyList<T> Rows, int Total, int PageIndex);

/// <summary>任务的旧编号别名：旧号 → 这条任务。</summary>
public sealed record TaskKeyAliasDto(
    Guid Id,
    Guid ProjectId,
    Guid TaskId,
    /// <summary>旧编号（人怎么写的就怎么存）。</summary>
    string AliasKey,
    string? Note,
    string? CreatedBy,
    DateTimeOffset CreatedAt);

/// <summary>
/// 一段事件流水 + 总数。
///
/// 光给一段的话 agent 不知道自己拿到的是「全部」还是「最新的一段」，
/// 也没法翻到最早的记录 —— 账本得能翻到底。
/// </summary>
public sealed record EventSliceDto(
    IReadOnlyList<StatusEventDto> Events,
    int Total,
    int Limit,
    int Offset)
{
    /// <summary>后面还有没有（offset + 这一段条数 &lt; 总数）。</summary>
    public bool HasMore => Offset + Events.Count < Total;
}

public sealed record TaskActivityOverviewDto(
    int ArtifactCount, int EventCount, IReadOnlyList<string> EventTypes, int HandoffCount, StatusEventDto? LastHandoff,
    int DocumentArtifactCount = 0);

public sealed record DocumentDto(
    Guid Id,
    string FileName,
    long SizeBytes,
    string Format,
    string? Kind,
    bool Parsed,
    DateTimeOffset UploadedAt,
    string? ParseError,
    string? StoredPath,
    /// <summary>挂在任务上时的任务；挂在迭代版本 / 项目上时为空。三个归属恰好填一个。</summary>
    Guid? TaskId = null,
    Guid? MilestoneId = null,
    Guid? ProjectId = null,
    /// <summary>
    /// 收起来了（传错了、过期了）：不是删除，原件还在，随时能恢复。
    /// 列表与搜索默认不带已废弃的；按 id 取照旧给，带着这个标记。
    /// </summary>
    bool IsDeprecated = false,
    DateTimeOffset? DeprecatedAt = null,
    string? DeprecatedBy = null,
    string? DeprecatedReason = null);

/// <summary>批量上传里的一个文件。</summary>
public sealed record DocumentUploadInput(string FileName, Stream Content, string? Kind = null);

/// <summary>批量上传里失败的一个文件 —— 带文件名与原因，人才知道该补哪一个。</summary>
public sealed record DocumentBatchFailureDto(string FileName, string Error);

/// <summary>批量上传结果：成功的与失败的分开摆。</summary>
public sealed record DocumentBatchDto(
    IReadOnlyList<DocumentDto> Uploaded,
    IReadOnlyList<DocumentBatchFailureDto> Failed);

public sealed record ArtifactDto(
    Guid Id,
    string Type,
    string Title,
    string? Content,
    string? ExternalPath,
    string? CommitSha,
    string? Branch,
    string? Author,
    DateTimeOffset CreatedAt,
    int Revision = 1,
    DateTimeOffset? UpdatedAt = null,
    string? EditedBy = null,
    /// <summary>
    /// 收起来了（登记错了、过期了）：不是删除，正文与版本历史都在，随时能恢复。
    /// 列表与搜索默认不带已废弃的；按 id 取照旧给，带着这个标记。
    /// </summary>
    bool IsDeprecated = false,
    DateTimeOffset? DeprecatedAt = null,
    string? DeprecatedBy = null,
    string? DeprecatedReason = null);

public sealed record ArtifactContentPage(ArtifactDto Artifact, int TotalLength, int? NextOffset);

/// <summary>搜到的产物。</summary>
public sealed record ArtifactSearchHitDto(
    Guid ArtifactId,
    string Title,
    string Type,
    Guid TaskId,
    string? TaskKey,
    string? TaskTitle,
    string ProjectName,
    /// <summary>命中处的前后文（让人一眼看出是哪一段）。</summary>
    string Snippet);

/// <summary>产物的一个历史版本。</summary>
public sealed record ArtifactRevisionDto(
    Guid Id,
    int Version,
    string? Title,
    string? Content,
    string? Editor,
    string? Note,
    DateTimeOffset CreatedAt);

/// <summary>
/// 交付打包的候选项：文档或产物。
///
/// <see cref="ItemId"/> 是条目 id（文档 id 或产物 id），
/// <see cref="Kind"/> 区分它是文档还是产物（"document" / "artifact"）。
/// 任务自己的东西带 <see cref="TaskKey"/>；直接挂在迭代版本上的文档没有任务，
/// <see cref="TaskKey"/> 是「—」，改带 <see cref="MilestoneName"/>。两者怎么说法走
/// <see cref="UiText.DeliverySource"/>。
/// </summary>
public sealed record DeliveryCandidateDto(
    Guid ItemId,
    string Kind,
    string Title,
    string? FileName,
    string? KindLabel,
    long SizeBytes,
    string TaskKey,
    string TaskTitle,
    bool HasContent,
    bool IsSql = false,
    int? ArtifactVersion = null,
    string? MilestoneName = null,
    string? Sha256 = null);

/// <summary>一个迭代版本下能打包的东西（候选项 + 已打过的包）。</summary>
public sealed record DeliveryCandidatesDto(
    Guid MilestoneId,
    string MilestoneName,
    string ProjectName,
    IReadOnlyList<DeliveryCandidateDto> Candidates,
    ReleaseScriptTaxonomy? ScriptTaxonomy = null);

/// <summary>一次交付打包的分享链接。明文只在签发那一次出现。</summary>
public sealed record DeliveryShareDto(
    Guid PackageId,
    /// <summary>分享令牌（明文，只此一次）。</summary>
    string Token,
    DateTimeOffset? ExpiresAt,
    string FileName);

/// <summary>一次交付打包。</summary>
public sealed record DeliveryPackageDto(
    Guid Id,
    Guid ProjectId,
    Guid MilestoneId,
    string FileName,
    long SizeBytes,
    int ItemCount,
    IReadOnlyList<DeliveryPackageItemDto> Items,
    string? Manifest,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    /// <summary>分享链接的有效期。为空 = 没签发过。</summary>
    DateTimeOffset? ShareExpiresAt = null,
    /// <summary>分享链接被撤销的时刻。非空 = 链接已作废。</summary>
    DateTimeOffset? ShareRevokedAt = null,
    bool? WasAccepted = null,
    DateTimeOffset? AcceptedAt = null,
    string? AcceptedBy = null);

/// <summary>
/// 清单里的一条。<see cref="TaskKey"/> / <see cref="TaskTitle"/> 是它来自哪个活；
/// 直接挂在迭代版本上的文档不属于哪个活，这两格是「—」，改带 <see cref="MilestoneName"/>。
/// 这条记录会整份存进库里的 JSON，新字段只能往后加、带默认值 —— 老包读出来没有它。
/// </summary>
public sealed record DeliveryPackageItemDto(
    string Kind,
    string Title,
    string? FileName,
    string TaskKey,
    string TaskTitle,
    long SizeBytes,
    int? ArtifactVersion = null,
    string? Sha256 = null,
    string? MilestoneName = null,
    string? ScriptCategory = null,
    Guid? ItemId = null);

public sealed record PlanDto(
    Guid Id,
    int Version,
    string? Background,
    string? Understanding,
    string? Breakdown,
    string? AcceptanceCriteria,
    string? Risks,
    string? Author,
    DateTimeOffset CreatedAt);

public sealed record TestResultDto(
    Guid TaskId,
    int Total,
    int Passed,
    int Failed,
    double? Coverage,
    string? Failures,
    string? Author,
    DateTimeOffset ReportedAt);

public sealed record ApprovalDto(
    Guid Id,
    string ToolName,
    string Kind,
    string Summary,
    string Payload,
    string Status,
    string? RequestedBy,
    string? DecidedBy,
    string? DecisionReason,
    string? ResultSummary,
    Guid? TaskId,
    Guid? ProjectId,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? DecidedAt,
    /// <summary>裁决人所用人工凭证的指纹（不存明文）。</summary>
    string? DecidedByCredential = null,
    /// <summary>
    /// 关联任务的编号与标题。
    ///
    /// 人批一条写操作时，判断该不该批的依据是「这是哪个需求的活」——
    /// 光有 TaskId（GUID）不行，界面上不许露 GUID，所以要把编号/标题带出来。
    /// </summary>
    string? TaskKey = null,
    string? TaskTitle = null,
    /// <summary>关联项目名。同理：项目给名字，给不出名字就空着。</summary>
    string? ProjectName = null,
    /// <summary>这条审批归谁批（成员 id）。</summary>
    Guid? AssigneeMemberId = null,
    /// <summary>归谁批 —— 显示名。</summary>
    string? AssigneeMemberName = null,
    /// <summary>代批时被代的人（成员 id）。</summary>
    Guid? OnBehalfOfMemberId = null,
    /// <summary>代批时被代的人 —— 显示名。</summary>
    string? OnBehalfOfMemberName = null,
    /// <summary>
    /// 执行结果未知（服务重启导致执行中断，那次写操作可能已经生效）。
    /// 跟「执行失败」不是一回事：失败的可以重试，未知的要先人工确认。
    /// </summary>
    bool OutcomeUnknown = false,
    string? DatabaseDisplayName = null,
    /// <summary>
    /// 这条审批来自哪个 agent 会话（为空 = 没带会话或老数据）。
    /// </summary>
    Guid? SessionId = null,
    /// <summary>
    /// 能不能给这个会话授权（数据库写 + 有会话）。
    ///
    /// 只有「人批一条数据库写审批」才有授权这回事 ——
    /// 别的工具、没绑会话的调用都不给这个口子。
    /// </summary>
    bool CanGrantSessionWrites = false,
    /// <summary>这次批准顺手给出的会话授权 id（没给成 = 空）。</summary>
    Guid? SessionGrantId = null,
    /// <summary>
    /// 授权结果说明。
    ///
    /// 没给成授权时要写清为什么（没绑会话 / 不是数据库写 / 读不出连接）——
    /// 人批都批了，不能因为授权没给成就把人卡在半路上。
    /// </summary>
    string? SessionGrantNote = null);

/// <summary>
/// 会话级写授权。
///
/// 界面上不许露 GUID，所以人看的是「到什么时候为止」；
/// 这份形状主要给 REST / 调试用。
/// </summary>
public sealed record SessionWriteGrantDto(
    Guid Id,
    Guid ProjectId,
    Guid SessionId,
    Guid ConnectionId,
    string Server,
    string Database,
    string GrantedBy,
    Guid? GrantedByMemberId,
    Guid? ApprovalId,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? RevokedAt,
    string? RevokedBy,
    /// <summary>现在还生效吗（没撤销且没过期）。</summary>
    bool IsActive);

public sealed record ProjectContextDto(
    Guid Id,
    string Name,
    string? RepoPath,
    string? Branch,
    string? HeadSha,
    bool Dirty,
    string? RepoRemote);

/// <summary>
/// 交给 agent 的一次性上下文包。设计目标是让 agent 一次调用就能开工，
/// 而不是连着调十几次。
/// </summary>
public sealed record TaskContextDto(
    TaskSummaryDto Task,
    ProjectContextDto Project,
    PlanDto? Plan,
    /// <summary>
    /// 这个活相关的文档：任务自己挂的在前，其次所在迭代版本上挂的，最后项目上挂的 ——
    /// 每篇带着自己的归属（taskId / milestoneId / projectId）。后两类是这个活该照着做的共用材料
    /// （需求文档多半挂在迭代上），不能改，只能读。
    /// </summary>
    IReadOnlyList<DocumentDto> Documents,
    IReadOnlyList<ArtifactDto> Artifacts,
    IReadOnlyList<StatusEventDto> RecentEvents,
    IReadOnlyList<string> AllowedTransitions,
    /// <summary>
    /// 项目级规约（人定的规矩）。agent 开工前要读 ——
    /// 「什么算做完」「提交怎么写」「测试怎么跑」都在这儿。
    /// </summary>
    ProjectSpecDto? Spec = null,
    int? ArtifactTotal = null,
    /// <summary>
    /// 项目记忆的小份索引：跟这个活相关的、人置顶的，最多几条，只带标题与摘要 ——
    /// 正文按需用 <c>guanfu_get_memory</c> 取，不往上下文里塞。
    /// 记忆是回忆层：必须遵守的要求在 <see cref="Spec"/> 里。
    /// </summary>
    MemoryIndexDto? Memory = null);

/// <summary>
/// 交接包：这个活现在是什么样、上一位留下了什么。
///
/// 交接的难点不是「把文件传过去」，是**接手的人不知道该从哪儿下手**：
/// 上一个 agent 做到哪一步、为什么卡住、哪些坑别再踩。
/// 这些散在计划、文档、产物、流水、租约里 —— 打包成一份，接手的人一次拿全。
///
/// 只放**结构化事实** —— 观复不生成自然语言总结（它不调模型，也不该假装会）。
/// </summary>
public sealed record HandoffPackDto(
    TaskSummaryDto Task,
    ProjectContextDto Project,
    PlanDto? Plan,
    IReadOnlyList<DocumentDto> Documents,
    IReadOnlyList<ArtifactDto> Artifacts,
    TestResultDto? LastTestResult,
    ReviewRoundDto? Review,
    ProjectSpecDto? Spec,
    IReadOnlyList<StatusEventDto> RecentEvents,
    IReadOnlyList<string> AllowedTransitions,
    HandoffInfoDto? Handoff,
    /// <summary>交接链：这个活转过几次手，每次谁交给谁、为什么。</summary>
    IReadOnlyList<HandoffStepDto> HandoffChain,
    DateTimeOffset GeneratedAt,
    /// <summary>项目记忆的小份索引 —— 接手的人得知道「以前为什么这样做」。正文按需取。</summary>
    MemoryIndexDto? Memory = null);

/// <summary>交接链的一步：谁交给谁、为什么、什么时候。</summary>
public sealed record HandoffStepDto(
    /// <summary>什么时候发生的。</summary>
    DateTimeOffset At,
    /// <summary>谁交出去的（null = 第一次接手，前面没人）。</summary>
    string? From,
    /// <summary>谁接手的（null = 放下了，还没别人接手）。</summary>
    string? To,
    /// <summary>为什么交出来。</summary>
    string? Reason);

/// <summary>上一个是谁、为什么交出来、现在在谁手上。</summary>
public sealed record HandoffInfoDto(
    /// <summary>上一个持有者（agent id）。</summary>
    string? PreviousHolder,
    /// <summary>为什么交出来（他放手时写的理由，或接活时留的上下文）。</summary>
    string? Reason,
    /// <summary>交接发生的时间。</summary>
    DateTimeOffset? At,
    /// <summary>现在的持有者（没人持有就是 null）。</summary>
    string? CurrentHolder,
    /// <summary>现在持有者的租约到期时间。</summary>
    DateTimeOffset? LeaseExpiresAt);

/// <summary>单个评审维度的结论。</summary>
public sealed record ReviewItemDto(
    Guid Id,
    string Dimension,
    string DimensionName,
    int Order,
    string Status,
    string? Findings,
    string? Evidence,
    string? Recommendation,
    string? Reviewer,
    DateTimeOffset? DecidedAt,
    /// <summary>谁认领了这个维度的评审（多 agent 分工）。为空 = 没人认领。</summary>
    string? ClaimedBy = null,
    /// <summary>认领的租约到期时间。</summary>
    DateTimeOffset? ClaimedUntil = null);

/// <summary>一轮评审。</summary>
/// <summary>
/// 一轮评审的分工与结论：谁评了哪一条、结论是什么。
///
/// 一轮七个维度可以拆给几个 agent 各评各的 —— 收尾的人（协调者）要一眼看出：
/// 谁还没交、哪条不通过、每条是谁说的。
/// </summary>
public sealed record ReviewJudgementDto(
    /// <summary>维度标识。</summary>
    string Dimension,
    /// <summary>维度中文名。</summary>
    string DimensionName,
    /// <summary>结论：Pending / Passed / Failed / Skipped。</summary>
    string Status,
    /// <summary>谁评的（agent id / 子 agent 名）。</summary>
    string? Reviewer);

public sealed record ReviewRoundDto(
    Guid Id,
    Guid TaskId,
    int Round,
    string Verdict,
    string? Summary,
    string? Reviewer,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    IReadOnlyList<ReviewItemDto> Items,
    /// <summary>开轮时的仓库 HEAD。为空表示老轮次或项目没配仓库。</summary>
    string? CommitHash = null,
    /// <summary>本轮的分工与结论（谁评了哪一条）。</summary>
    IReadOnlyList<ReviewJudgementDto>? Judgements = null,
    /// <summary>还没给结论的维度数。</summary>
    int PendingCount = 0,
    /// <summary>不通过的维度数。</summary>
    int FailedCount = 0,
    ReviewEvidenceSnapshot? ReportEvidence = null,
    ReviewFindingLedger? FindingLedger = null);

/// <summary>评审维度的定义（检查清单）。</summary>
public sealed record ReviewDimensionDto(
    string Key,
    string Name,
    string Question,
    IReadOnlyList<string> Checklist);

/// <summary>
/// 给 agent 的评审包：维度定义 + 任务上下文 + 生效的完成定义。
/// agent（或它开的子 agent）照着包里的清单逐维度评审，再逐维度回写结论。
/// </summary>
public sealed record ReviewPackDto(
    ReviewRoundDto Round,
    TaskSummaryDto Task,
    PlanDto? Plan,
    IReadOnlyList<ArtifactDto> Artifacts,
    IReadOnlyList<DocumentDto> Documents,
    IReadOnlyList<ReviewDimensionDto> Dimensions,
    /// <summary>项目级规约（人定的规矩）—— 评审时的尺子。</summary>
    ProjectSpecDto? Spec = null,
    /// <summary>
    /// 规约（DoD）的逐条判定。维度是通用的，规约是这个项目特有的 ——
    /// 评审时要一条一条对着判，没判的算「待判定」。
    /// </summary>
    IReadOnlyList<SpecItemDto>? SpecItems = null);

/// <summary>规约里的一条 DoD，以及它在当前轮的判定。</summary>
public sealed record SpecItemDto(
    /// <summary>条目的稳定键（归一化形式）。</summary>
    string ItemKey,
    /// <summary>条目原文。</summary>
    string Text,
    /// <summary>Pending / Passed / Failed / Skipped。</summary>
    string Status,
    string? Note,
    string? Reviewer,
    DateTimeOffset? DecidedAt,
    /// <summary>谁认领了这条的判定（多 agent 分工）。为空 = 没人认领。</summary>
    string? ClaimedBy = null,
    /// <summary>认领的租约到期时间。</summary>
    DateTimeOffset? ClaimedUntil = null,
    /// <summary>
    /// 这条要求是哪一层来的：<see cref="SpecSource.Workspace"/>（所有项目通用）/
    /// <see cref="SpecSource.Project"/>（这个项目通用）/<see cref="SpecSource.Milestone"/>（这个版本特有）。
    /// 判的时候该知道：里程碑特有的要求只对这个版本里的活成立。
    /// </summary>
    string? Source = null);

/// <summary>生效的完成定义里的一条，带来源层级。</summary>
public sealed record EffectiveDoDItem(string Text, string Source);

/// <summary>完成定义的来源层级。</summary>
public static class SpecSource
{
    /// <summary>工作区级：所有项目通用的底线。</summary>
    public const string Workspace = "workspace";

    /// <summary>项目级：这个项目里所有活都适用。</summary>
    public const string Project = "project";

    /// <summary>里程碑级：只对这个版本里的活成立。</summary>
    public const string Milestone = "milestone";

    /// <summary>界面上怎么写（人话，不露内部标识）。</summary>
    public static string Label(string? source) => source switch
    {
        Workspace => "工作区通用",
        Project => "项目通用",
        Milestone => "本版本特有",
        _ => "未标注"
    };
}

/// <summary>一条 DoD 判定。</summary>
public sealed record SpecVerdictDto(
    Guid Id,
    Guid TaskId,
    string ItemKey,
    string Text,
    string Status,
    string? Note,
    string? Reviewer,
    DateTimeOffset? DecidedAt,
    /// <summary>谁认领了这条的判定（多 agent 分工）。为空 = 没人认领。</summary>
    string? ClaimedBy = null,
    /// <summary>认领的租约到期时间。</summary>
    DateTimeOffset? ClaimedUntil = null);

/// <summary>评审门禁状态。状态机用它决定 Review → Done 放不放行。</summary>
public sealed record ReviewGateDto(
    bool HasReview,
    string Verdict,
    IReadOnlyList<string> FailedDimensions,
    IReadOnlyList<string> PendingDimensions,
    /// <summary>
    /// 维度之外的拦截理由（如「评审后代码已变更」）。
    /// 非空即不放行 —— 门禁不只有维度这一道。
    /// </summary>
    string? BlockReason = null,
    /// <summary>规约里还没判定的 DoD 条目。</summary>
    IReadOnlyList<string>? PendingSpecItems = null,
    /// <summary>规约里判定为不满足的 DoD 条目。</summary>
    IReadOnlyList<string>? FailedSpecItems = null);

/// <summary>
/// 数据库连接配置。**不含密码**（明文与密文都不出去），只告诉调用方有没有配密码。
/// 跟项目配置一样，这是给人和 agent 看的字段集合，别直接把 EF 实体序列化出去。
/// </summary>
public sealed record DbConnectionConfigDto(
    Guid Id,
    Guid ProjectId,
    string Name,
    string Server,
    string Database,
    string? UserId,
    bool IsDefault,
    bool HasPassword,
    /// <summary>是否信任服务端证书。默认 true（兼容既有连接），可显式关掉。</summary>
    bool TrustServerCertificate = true);

/// <summary>
/// 一次数据库调用的记录。SQL 原文、目标库、目标表摊成列 —— 查得动，
/// 不用人肉展开审计里的 JSON。
/// </summary>
public sealed record DbCallRecordDto(
    Guid Id,
    Guid ProjectId,
    string ProjectName,
    Guid? TaskId,
    string? TaskKey,
    Guid? ConnectionId,
    string ToolName,
    string? Server,
    string? Database,
    string? Sql,
    string? Kind,
    IReadOnlyList<string> TargetTables,
    int? RowsAffected,
    string? Outcome,
    Guid? ApprovalId,
    string? CallerId,
    long DurationMs,
    DateTimeOffset CreatedAt,
    bool HasQueryResult = false,
    bool SqlTruncated = false,
    bool TargetTablesTruncated = false,
    /// <summary>这次调用是按哪张会话级写授权执行的（为空 = 不是按授权执行的）。</summary>
    Guid? SessionWriteGrantId = null);

public sealed record DbQuerySnapshot(
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<string?>> Rows,
    bool Truncated);

/// <summary>搜索命中的数据库调用。</summary>
public sealed record DbCallHitDto(
    Guid Id,
    Guid? TaskId,
    string? TaskKey,
    string? ProjectName,
    string? Database,
    string? Sql,
    string? Kind,
    string? Outcome,
    string? CallerId,
    DateTimeOffset CreatedAt);

/// <summary>规约的内容。DoD 是**逐条**的 —— agent 逐条对着做，人逐条对着判。</summary>
public sealed record ProjectSpecInput(
    /// <summary>项目目标 / 背景。</summary>
    string? Purpose = null,
    /// <summary>完成定义（DoD），一条一项。</summary>
    IReadOnlyList<string>? DefinitionOfDone = null,
    /// <summary>提交信息约定。</summary>
    string? CommitConvention = null,
    /// <summary>测试命令。</summary>
    string? TestCommand = null,
    /// <summary>分支命名约定。</summary>
    string? BranchConvention = null,
    /// <summary>红线 / 禁忌。</summary>
    string? Guardrails = null,
    /// <summary>并行上限（同时干活的 agent 数）。0 = 不限。**只有工作区级规约用得上**。</summary>
    int MaxConcurrentAgents = 0);

/// <summary>规约的对外形状。</summary>
public sealed record ProjectSpecDto(
    Guid ProjectId,
    string? Purpose,
    IReadOnlyList<string> DefinitionOfDone,
    string? CommitConvention,
    string? TestCommand,
    string? BranchConvention,
    string? Guardrails,
    DateTimeOffset? UpdatedAt,
    string? UpdatedBy,
    /// <summary>并行上限（同时干活的 agent 数）。0 = 不限。**只有工作区级规约用得上**。</summary>
    int MaxConcurrentAgents = 0)
{
    /// <summary>空规约（还没填过）。</summary>
    public static ProjectSpecDto Empty(Guid projectId) =>
        new(projectId, null, [], null, null, null, null, null, null);

    /// <summary>这份规约有没有内容（一条都没有 = 没填）。</summary>
    public bool IsEmpty =>
        string.IsNullOrWhiteSpace(Purpose)
        && DefinitionOfDone.Count == 0
        && string.IsNullOrWhiteSpace(CommitConvention)
        && string.IsNullOrWhiteSpace(TestCommand)
        && string.IsNullOrWhiteSpace(BranchConvention)
        && string.IsNullOrWhiteSpace(Guardrails);
}

/// <summary>
/// 里程碑验收前的检查结果 —— 回答「现在能不能验收、还差什么」。
///
/// 判定口径与真正验收**完全一致**（同一套代码）：不会出现「检查说能验收、验收又被拒」。
/// </summary>
public sealed record MilestoneAcceptanceCheckDto(
    Guid MilestoneId,
    Guid ProjectId,
    string MilestoneName,
    /// <summary>已经签过字了。</summary>
    bool AlreadyAccepted,
    string? AcceptedBy,
    DateTimeOffset? AcceptedAt,
    /// <summary>现在能不能签字验收（只看还差什么，不看签没签过）。</summary>
    bool CanAccept,
    /// <summary>不能验收的原因（能照着改）。能验收时为空。</summary>
    string? BlockedReason,
    /// <summary>子树里（不含归档）的活一共多少个。</summary>
    int ScopeTaskCount,
    /// <summary>子树里没做完的活。</summary>
    IReadOnlyList<MilestonePendingTaskDto> PendingTasks,
    /// <summary>完成定义里还没判过的条目。</summary>
    IReadOnlyList<string> UnjudgedDefinitionOfDone,
    /// <summary>完成定义里被判成不满足的条目。</summary>
    IReadOnlyList<string> FailedDefinitionOfDone,
    /// <summary>这次检查的时间。</summary>
    DateTimeOffset CheckedAt);

/// <summary>子树里没做完的一个活。</summary>
public sealed record MilestonePendingTaskDto(
    /// <summary>任务编号（REQ-001）。还没编号时为空。</summary>
    string? Key,
    string Title,
    /// <summary>任务状态（英文枚举名，与别处一致）。</summary>
    string Status);

// ---- 项目记忆 ----
//
// 记忆是「回忆层」：决策背景、踩过的坑、已验证的做法。必须遵守的要求写在规约里。
// 对外的形状只有这一份 —— 界面与 MCP 都直接用，别自己抄一份（抄第二份就会漏字段）。

/// <summary>上下文包里的记忆索引项：只带标题、摘要与取正文的入口。</summary>
public sealed record MemoryIndexItemDto(
    Guid Id,
    /// <summary>当前生效的版本。交接要引用版本时用它 —— 条目后来改了，仍能读回现在看到的文字。</summary>
    Guid VersionId,
    string Title,
    string Summary,
    /// <summary>类型（枚举名）。</summary>
    string Kind,
    string? Scope,
    bool Pinned,
    /// <summary>
    /// 这个活之前有人显式引用过的版本（交接时附上的依据）。有就排在最前 ——
    /// 接手的人先看「上一个 agent 说自己依据的是哪一版」，要用 guanfu_get_memory 带 versionId 才读得回那一版。
    /// </summary>
    Guid? ReferencedVersionId = null,
    /// <summary>引用的那一版之后条目又改过：先看当前版，再决定要不要回看当时的依据。</summary>
    bool HasNewerVersion = false,
    /// <summary>条目现在的状态。只有被引用过、且已经不在使用中时才给（已收起 / 已取代 / 待确认）。</summary>
    string? CurrentStatus = null,
    /// <summary>当时为什么引用它。</summary>
    string? Reason = null);

/// <summary>小份记忆索引：条数与摘要长度都有上限，没带完的给总数。</summary>
public sealed record MemoryIndexDto(
    IReadOnlyList<MemoryIndexItemDto> Items,
    /// <summary>使用中的记忆一共多少条（不受这次索引的上限影响）。</summary>
    int Total,
    /// <summary>还有没带上的 —— 用 guanfu_list_memories 翻页看其余的。</summary>
    bool Truncated);

/// <summary>一条记忆的当前状态（索引级，不带正文）。</summary>
public sealed record MemoryEntryDto(
    Guid Id,
    Guid ProjectId,
    string Title,
    string Summary,
    /// <summary>类型（枚举名）。</summary>
    string Kind,
    string? Scope,
    /// <summary>状态（枚举名）。</summary>
    string Status,
    Guid? SupersededById,
    string? SupersededByTitle,
    Guid? RelatedTaskId,
    string? RelatedTaskKey,
    string? RelatedTaskTitle,
    bool Pinned,
    Guid VersionId,
    int Version,
    /// <summary>来源的标签：agent / human / 以后的原生来源。</summary>
    string Origin,
    /// <summary>最早是谁提交的；之后人怎么改都不变。</summary>
    string OriginAuthor,
    /// <summary>最近一版是谁提交的。</summary>
    string Author,
    string? ConfirmedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>记忆的一个版本。列表里的版本不带正文（<see cref="Body"/> 为空），要看的那一版才带。</summary>
public sealed record MemoryVersionDto(
    Guid Id,
    int Number,
    Guid? ParentVersionId,
    string Title,
    string? Summary,
    string? Body,
    string Kind,
    string? Scope,
    string Status,
    Guid? SupersededById,
    bool Pinned,
    /// <summary>选中的来源原文 / agent 给的证据。人的纠正不会盖掉它。</summary>
    string? SourceExcerpt,
    string Author,
    string? ConfirmedBy,
    DateTimeOffset SourceTime,
    DateTimeOffset CreatedAt,
    string ContentHash,
    string? Note,
    Guid? OtherParentVersionId = null);

/// <summary>等人裁决的候选：agent 建议修订一条使用中的记忆。</summary>
public sealed record MemoryCandidateDto(
    Guid Id,
    Guid ProjectId,
    Guid EntryId,
    string EntryTitle,
    /// <summary>候选的种类（枚举名）。</summary>
    string Kind,
    Guid BaseVersionId,
    string? Title,
    string? Summary,
    string Body,
    /// <summary>建议改成的类型；没建议就为空。</summary>
    string? ProposedKind,
    string? Scope,
    string? SourceExcerpt,
    Guid? RelatedTaskId,
    string? RelatedTaskKey,
    string? RelatedTaskTitle,
    string? SubmittedBy,
    string Status,
    string? DecidedBy,
    DateTimeOffset? DecidedAt,
    string? Reason,
    DateTimeOffset CreatedAt,
    /// <summary>候选提出之后条目又改过 —— 这个候选是跟旧版比的，采纳前先看一眼。</summary>
    bool Stale,
    /// <summary>来源有更新的那种候选：出处是哪个文件、哪一段（比较时并排摆出来）。</summary>
    string? SourceFile = null,
    string? SourceFragment = null);

/// <summary>一条记忆的详情：当前版本、要看的那一版（可以是历史版本）、版本历史、待裁决的候选。</summary>
public sealed record MemoryEntryDetailDto(
    MemoryEntryDto Entry,
    MemoryVersionDto Current,
    /// <summary>指定了历史版本时是那一版；没指定就是当前版本。</summary>
    MemoryVersionDto Selected,
    IReadOnlyList<MemoryVersionDto> Versions,
    IReadOnlyList<MemoryCandidateDto> PendingCandidates,
    /// <summary>哪些任务显式引用过它（哪一版、为什么）。</summary>
    IReadOnlyList<MemoryReferenceDto>? References = null,
    /// <summary>最近的读取记录：哪些会话、替哪个活、读的是哪一版的哪一段。</summary>
    IReadOnlyList<MemoryReadRecordDto>? Reads = null);

/// <summary>正文的一段。没读完时 <see cref="NextCursor"/> 给下一段的位置。</summary>
public sealed record MemoryPageDto(
    Guid EntryId,
    Guid VersionId,
    int Version,
    /// <summary>读的是不是当前版本。读历史版本时 <see cref="CurrentStatus"/> 说明它现在算不算数。</summary>
    bool IsCurrent,
    string? CurrentStatus,
    Guid CurrentVersionId,
    string Title,
    string Text,
    /// <summary>正文一共多少个 Unicode 码点（不受分段影响）。</summary>
    int TotalChars,
    string? NextCursor,

    /// <summary>这一版的来源摘录 / agent 当初给的证据。没有就是空。</summary>
    string? SourceExcerpt = null,

    /// <summary>
    /// 这条记忆的逻辑来源：哪个工具、哪个相对位置、哪一段。只有相对位置 —— 本机的绝对路径不出去。
    /// 换机接手的 agent 能说出「这个结论是从哪来的」。出处跟着条目走，不跟着版本。
    /// </summary>
    IReadOnlyList<MemorySourceRefDto>? Sources = null,
    string? Origin = null,
    string? OriginAuthor = null,
    DateTimeOffset? SourceTime = null);

/// <summary>一条记忆的一处逻辑来源。</summary>
public sealed record MemorySourceRefDto(
    /// <summary>来源的中文名（Claude Code 记忆 / Codex 记忆）。</summary>
    string Tool,

    /// <summary>来源根目录下的相对位置；从记忆包合进来、还没有本机来源的写「记忆包」。</summary>
    string File,
    string Fragment,
    string? RelativePath = null);

/// <summary>改一条记忆的内容：给了的才改，没给的保持原样。</summary>
public sealed record MemoryEditInput(
    string? Title = null,
    string? Body = null,
    string? Summary = null,
    MemoryKind? Kind = null,
    string? Scope = null,
    string? SourceExcerpt = null);

/// <summary>「待确认」视图要处理的数：新提议的条目 + 等着裁决的修订候选。</summary>
public sealed record MemoryReviewSummaryDto(int PendingEntries, int PendingCandidates);

/// <summary>
/// 一条读取记录。<see cref="Outcome"/> 是「已返回」时，说的是观复在某次成功的响应里带出去了
/// <see cref="Version"/> 版的这一项 / 这一段（正文从第 <see cref="Offset"/> 个码点起的 <see cref="Chars"/> 个）。
/// 客户端收没收到、用没用，观复认定不了。认不出调用方时 <see cref="Caller"/> 与 <see cref="AgentId"/> 都是空的。
/// </summary>
public sealed record MemoryReadRecordDto(
    Guid Id,
    Guid EntryId,
    Guid VersionId,
    int Version,
    Guid? TaskId,
    string? TaskKey,
    string? TaskTitle,
    /// <summary>Index（索引里的一项）/ Body（正文的一段）。</summary>
    string Form,
    /// <summary>Returned / Failed / Cancelled。</summary>
    string Outcome,
    string Tool,
    string? Caller,
    string? AgentId,
    int Offset,
    int Chars,
    DateTimeOffset At);

/// <summary>任务对一条记忆某个版本的显式引用。</summary>
public sealed record MemoryReferenceDto(
    Guid Id,
    Guid ProjectId,
    Guid TaskId,
    string? TaskKey,
    string? TaskTitle,
    Guid EntryId,
    string EntryTitle,
    Guid VersionId,
    int Version,
    /// <summary>引用的那一版是不是还是当前版。</summary>
    bool IsCurrent,
    string? Reason,
    string By,
    DateTimeOffset CreatedAt);

/// <summary>两条记忆「同名不同结论」或「文字相近」—— 都留着，由人比较。</summary>
public sealed record MemoryConflictDto(
    Guid EntryId,
    Guid OtherId,
    string OtherTitle,
    int OtherVersion,
    string OtherStatus,
    /// <summary>凭什么说它们该比一比：同名不同结论 / 文字相近。</summary>
    string Basis);
