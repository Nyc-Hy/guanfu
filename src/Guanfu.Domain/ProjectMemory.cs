using System.Security.Cryptography;
using System.Text;

namespace Guanfu.Domain;

/// <summary>一条项目记忆的状态。</summary>
public enum MemoryStatus
{
    /// <summary>待人确认：agent 刚提议的，还没人点头。默认的读法不端出来。</summary>
    Pending = 0,

    /// <summary>使用中：人确认过，agent 取上下文时看得到。</summary>
    Active = 1,

    /// <summary>已被另一条取代。旧交接引用它时仍读得到当时的版本。</summary>
    Superseded = 2,

    /// <summary>收起来：过时了、选错了、忽略了。不是删除 —— 版本都留着，随时能恢复。</summary>
    Retired = 3
}

/// <summary>记忆讲的是哪一类事。</summary>
public enum MemoryKind
{
    /// <summary>决策背景：当时为什么这样做。</summary>
    Decision = 0,

    /// <summary>反复踩过的坑。</summary>
    Pitfall = 1,

    /// <summary>已验证的做法。</summary>
    Practice = 2,

    /// <summary>人的偏好。</summary>
    Preference = 3,

    /// <summary>指向别处的参考（文档、看板、仓库指引）。</summary>
    Reference = 4
}

/// <summary>等人裁决的候选是哪一种。</summary>
public enum MemoryCandidateKind
{
    /// <summary>agent 建议修订一条使用中的记忆。</summary>
    Revision = 0,

    /// <summary>来源文件变了，新内容等着比较。</summary>
    SourceUpdate = 1,

    /// <summary>两处内容相近但结论不同，等人比较。</summary>
    Conflict = 2
}

/// <summary>候选的裁决结果。</summary>
public enum MemoryCandidateStatus
{
    Pending = 0,
    Confirmed = 1,
    Ignored = 2
}

/// <summary>
/// 一条项目记忆的**当前状态**。正文与状态的历史在 <see cref="MemoryVersion"/> 里，逐版不可变。
///
/// 记忆是「回忆层」：决策背景、踩过的坑、已验证的做法。必须遵守的要求写在规约里，这里不放。
/// 条目挂在项目上（必填）—— 这个项目里的 agent 都读得到同一份。
/// </summary>
public class MemoryEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }

    public string Title { get; set; } = string.Empty;

    /// <summary>一句话摘要（agent 或人给的；没给就取正文的第一行）。索引与列表用它，不必把正文摊开。</summary>
    public string? Summary { get; set; }

    /// <summary>收录的正文（Markdown 原文）。当前生效的那一版。</summary>
    public string Body { get; set; } = string.Empty;

    public MemoryKind Kind { get; set; }

    /// <summary>适用范围 / 适用条件：这条经验在什么前提下成立。</summary>
    public string? Scope { get; set; }

    public MemoryStatus Status { get; set; }

    /// <summary>被哪一条取代（两条都留着，各带出处）。</summary>
    public Guid? SupersededById { get; set; }

    /// <summary>可选的关联任务：这条经验是在哪个活里得出的。</summary>
    public Guid? RelatedTaskId { get; set; }

    /// <summary>人的置顶项：上下文索引优先带。</summary>
    public bool Pinned { get; set; }

    public Guid CurrentVersionId { get; set; }

    /// <summary>来源的标签：agent 提议 / 人写的 / 以后接进来的原生来源（claude-code、codex）。</summary>
    public string Origin { get; set; } = string.Empty;

    /// <summary>最早是谁提交的。之后人怎么改都不变 —— 「来源」说的是这条经验从谁那儿来的。</summary>
    public string OriginAuthor { get; set; } = string.Empty;

    /// <summary>最近一版是谁提交的。</summary>
    public string Author { get; set; } = string.Empty;

    /// <summary>最近一版由谁确认（只有状态是人改的才有）。</summary>
    public string? ConfirmedBy { get; set; }

    /// <summary>
    /// agent 提议的幂等键：同项目里标题、类型、正文都相同的请求返回原来那条，不再建一条。
    /// 人写的、从来源收进来的为空 —— 唯一索引不约束多个空值。
    /// </summary>
    public string? ProposalHash { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// 记忆的一个版本：当时的正文、来源原文、状态与替代关系，逐版不可变。
///
/// 人的修订、确认、收起、恢复都生成新版本；状态没变就不造一版（历史里全是「改了一模一样的」没人看得下去）。
/// 交接引用的是版本 —— 条目后来被改了，旧交接仍能看到当时看到的文字。
/// </summary>
public class MemoryVersion
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid EntryId { get; set; }
    public Guid ProjectId { get; set; }

    /// <summary>第几版，从 1 起。</summary>
    public int Number { get; set; }

    /// <summary>上一版。第一版为空。</summary>
    public Guid? ParentVersionId { get; set; }

    /// <summary>
    /// 合并分叉时两边的另一个父版本：两个工作区各自改过，人选取了包里的那一版 ——
    /// <see cref="ParentVersionId"/> 是本项目原来的那一支，这里是内容取自的那一支。
    /// 平时为空。
    /// </summary>
    public Guid? OtherParentVersionId { get; set; }

    public string Title { get; set; } = string.Empty;
    public string? Summary { get; set; }
    public string Body { get; set; } = string.Empty;
    public MemoryKind Kind { get; set; }
    public string? Scope { get; set; }

    /// <summary>当时的状态与替代关系。</summary>
    public MemoryStatus Status { get; set; }
    public Guid? SupersededById { get; set; }
    public bool Pinned { get; set; }

    /// <summary>选中的来源原文：agent 给的证据，或从原生记忆里摘的那一段。人的纠正不会盖掉它。</summary>
    public string? SourceExcerpt { get; set; }

    /// <summary>这一版是谁提交的（agent 或人）。</summary>
    public string Author { get; set; } = string.Empty;

    /// <summary>这一版由谁确认。</summary>
    public string? ConfirmedBy { get; set; }

    /// <summary>来源时间：agent 说这条经验是什么时候得出的；没说就是收录时间。</summary>
    public DateTimeOffset SourceTime { get; set; }

    /// <summary>收录时间：观复什么时候知道的。</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>正文的内容摘要值（SHA-256）。</summary>
    public string ContentHash { get; set; } = string.Empty;

    /// <summary>这一版的理由。</summary>
    public string? Note { get; set; }
}

/// <summary>
/// 等人裁决的候选：agent 建议修订一条使用中的记忆（原生来源更新与冲突的候选是同一张表）。
///
/// 候选不动条目 —— 已确认的版本在候选处理之前照常可读；忽略要记住忽略的是哪一份，
/// 原文不变就不再打扰。
/// </summary>
public class MemoryCandidate
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public Guid EntryId { get; set; }

    public MemoryCandidateKind Kind { get; set; }

    /// <summary>候选提出时条目的版本：条目后来又变了，这个候选就该重新比。</summary>
    public Guid BaseVersionId { get; set; }

    public string? Title { get; set; }
    public string? Summary { get; set; }
    public string Body { get; set; } = string.Empty;
    public MemoryKind? ProposedKind { get; set; }
    public string? Scope { get; set; }

    /// <summary>证据：这条修订凭什么（复现步骤、报错、提交号）。</summary>
    public string? SourceExcerpt { get; set; }

    public Guid? RelatedTaskId { get; set; }

    /// <summary>谁提的（agent）。</summary>
    public string? SubmittedBy { get; set; }

    /// <summary>
    /// 来源文件变了的那种候选：对着哪一条出处、是来源的哪一份内容。
    /// 忽略时记到出处上 —— 原文不变就不再打扰。
    /// </summary>
    public Guid? SourceLinkId { get; set; }
    public string? SourceHash { get; set; }

    /// <summary>幂等键：同一条记忆上内容相同的候选只建一次。</summary>
    public string RequestHash { get; set; } = string.Empty;

    public MemoryCandidateStatus Status { get; set; }

    public string? DecidedBy { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public string? Reason { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>原生记忆是哪个工具的。适配器按它选解析方式。</summary>
public enum MemorySourceTool
{
    /// <summary>Claude Code 的自动记忆，以及照它的布局存的（索引 + 一篇一个主题文件）。</summary>
    Claude = 0,

    /// <summary>Codex 的本地记忆（生成状态的摘要文件）。</summary>
    Codex = 1
}

/// <summary>读来源里的哪几类文件。人确认时定下，写进授权的指纹 —— 扩大范围要重新确认。</summary>
[Flags]
public enum MemorySourceScope
{
    None = 0,

    /// <summary>Claude：只写在索引里、没有主题文件的笔记。</summary>
    Index = 1,

    /// <summary>Claude：主题文件。</summary>
    Topics = 2,

    /// <summary>Codex：摘要文件（memory_summary.md / MEMORY.md）。</summary>
    Summaries = 4,

    /// <summary>Codex：每个会话一份的 rollout 摘要。</summary>
    Rollouts = 8,

    /// <summary>Codex：原始笔记（raw_memories.md）—— 默认不读，带会话原文。</summary>
    RawNotes = 16,

    /// <summary>Codex：认不出结构的其它笔记，按整份文件预览。默认不读。</summary>
    OtherNotes = 32
}

/// <summary>来源现在能不能读。文件消失与经验过时是两件事：来源不可用不影响已收录的版本。</summary>
public enum MemorySourceState
{
    /// <summary>可读取。</summary>
    Ready = 0,

    /// <summary>需重新授权：目录换了位置、根目录被软链重新指向、读取范围变了、或者换了机器。</summary>
    NeedsReauth = 1,

    /// <summary>暂时不可用：目录不在了、读不到。</summary>
    Unavailable = 2,

    /// <summary>人停用了：不参与同步，收录过的条目照常可读。</summary>
    Paused = 3
}

/// <summary>
/// 一个原生记忆来源，以及它在本机的授权。
///
/// 逻辑来源（哪个工具、哪个相对位置）跟着条目走（<see cref="MemorySourceLink"/>）；
/// 绝对路径、读取范围、扫描游标与启停是**这台机器**的事 —— 换机后授权作废，
/// 出处照样看得到。
/// </summary>
public class MemorySource
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }

    public MemorySourceTool Tool { get; set; }

    /// <summary>人填的路径（绝对化，不改写）。</summary>
    public string RootPath { get; set; } = string.Empty;

    /// <summary>规范化后的绑定键：解析软链之后的真实路径。根目录被软链重新指向时它会变。</summary>
    public string RootKey { get; set; } = string.Empty;

    public MemorySourceScope Scope { get; set; }

    /// <summary>授权签名：绑定本机（人工凭证）、项目、这个来源、根目录与读取范围。</summary>
    public string Authorization { get; set; } = string.Empty;
    public DateTimeOffset AuthorizedAt { get; set; }

    /// <summary>谁确认的。</summary>
    public string AuthorizedBy { get; set; } = string.Empty;

    /// <summary>定时增量检查。</summary>
    public bool AutoSync { get; set; }

    public bool Paused { get; set; }

    public DateTimeOffset? LastSyncAt { get; set; }
    public DateTimeOffset? LastSuccessAt { get; set; }

    /// <summary>最近一次同步的结果（结构化 JSON：新增、变更、跳过、失败、是否完整）。</summary>
    public string? LastSyncSummary { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>来源里每个文件的扫描游标：内容摘要值与上次见到的时间。增量检查与「文件消失」都看它。</summary>
public class MemorySourceFile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SourceId { get; set; }

    /// <summary>相对来源根目录的路径（统一用 /）。</summary>
    public string RelativePath { get; set; } = string.Empty;

    public string? ContentHash { get; set; }
    public long Size { get; set; }
    public DateTimeOffset? FileTime { get; set; }

    /// <summary>完整扫描发现它不在了。已收录的版本照常可读。</summary>
    public bool Missing { get; set; }

    public string? Error { get; set; }

    public DateTimeOffset LastSeenAt { get; set; }
}

/// <summary>
/// 条目与来源片段的出处：哪个工具、哪个相对位置、哪一段。换机后来源记录不在了，它还在。
///
/// 同一段话在两处出现（Codex 新旧目录双写）时，条目只建一条、出处记两条。
/// 一个片段已经归了别的项目，别的项目的自动同步跳过它。
/// </summary>
public class MemorySourceLink
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }

    /// <summary>归到哪条记忆。为空表示这份内容在人这里被忽略过、没有建条目。</summary>
    public Guid? EntryId { get; set; }

    /// <summary>现在还在不在这个来源的读取范围里（来源被移除后为空）。</summary>
    public Guid? SourceId { get; set; }

    public MemorySourceTool Tool { get; set; }

    /// <summary>来源根目录的绑定键（与 <see cref="MemorySource.RootKey"/> 同一个口径）。</summary>
    public string RootKey { get; set; } = string.Empty;

    public string RelativePath { get; set; } = string.Empty;

    /// <summary>片段定位：主题文件、索引行、标题路径、rollout 的某一节。</summary>
    public string Fragment { get; set; } = string.Empty;

    /// <summary>收进条目的那一份来源内容的摘要值。人的修改不改它 —— 它说明「条目是从哪份原文来的」。</summary>
    public string? CapturedHash { get; set; }

    /// <summary>最近一次扫描见到的摘要值。</summary>
    public string? LastSeenHash { get; set; }

    /// <summary>人忽略掉的那一份：原文还是这一份时就不再打扰。</summary>
    public string? IgnoredHash { get; set; }

    /// <summary>
    /// 人在收录时没有选这一段（默认勾着、被人取消了）。从这时起自动同步不再自己收它 ——
    /// 原文改了也不收，直到人在预览里重新勾上。为空表示不是人排除的。
    /// </summary>
    public DateTimeOffset? ExcludedAt { get; set; }

    /// <summary>谁排除的。</summary>
    public string? ExcludedBy { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
}

/// <summary>
/// 一次单项目记忆包的导入。批次标识是算出来的（包摘要 + 目标项目 + 本次选择）：
/// 网络重试、重复导入拿回的是同一个批次、同一份结果，不会再合一遍。
/// 结果里记着每一条导入之后停在哪一版 —— 事后发现选错了，按批次收起新增的、把变更的退回旧版本。
/// </summary>
public class MemoryImportBatch
{
    public Guid Id { get; set; }
    public Guid ProjectId { get; set; }

    /// <summary>包内容的摘要值。</summary>
    public string PackageHash { get; set; } = string.Empty;

    /// <summary>本次选择的摘要值（分叉的那些各选了哪一边）。</summary>
    public string SelectionHash { get; set; } = string.Empty;

    /// <summary>来源项目的谱系（包是从哪个项目导出来的）。</summary>
    public Guid SourceLineage { get; set; }
    public string SourceName { get; set; } = string.Empty;

    public string By { get; set; } = string.Empty;
    public DateTimeOffset At { get; set; }

    /// <summary>结构化 JSON：新增了哪些、变更了哪些（变更之前停在哪一版）。</summary>
    public string Result { get; set; } = string.Empty;

    public DateTimeOffset? UndoneAt { get; set; }

    /// <summary>撤销的结果（JSON）：撤成了几条、几条因为事后又改过而没动。</summary>
    public string? UndoResult { get; set; }
}

/// <summary>
/// 来源谱系里的对象在目标项目里对应哪一个本地对象：唯一映射键是「目标项目 + 来源谱系 + 来源标识」。
/// 不同谱系第一次合入时建立，之后重导沿用；包里的标识碰到本机别的对象时，本地标识另分配、记在这里，
/// 不覆盖碰撞的那个。
/// </summary>
public class MemoryImportMap
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public Guid SourceLineage { get; set; }
    public Guid SourceId { get; set; }
    public Guid LocalId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>返回的是哪一种：索引里的一项（标题 + 摘要），还是正文的一段。</summary>
public enum MemoryReadForm
{
    Index = 0,
    Body = 1
}

/// <summary>这次读取的结果。观复只说得清自己这一侧：带出去了、没读成、调用方中途断开。</summary>
public enum MemoryReadOutcome
{
    /// <summary>观复在一次成功的响应里带出去了这一项 / 这一段。客户端收没收到、用没用，观复认定不了。</summary>
    Returned = 0,

    /// <summary>没读成（找不到、没权限、参数不对…）。</summary>
    Failed = 1,

    /// <summary>调用方中途断开，没读完。</summary>
    Cancelled = 2
}

/// <summary>
/// 一次读取留的痕：哪个会话 / 调用方、替哪个活、用哪个工具、读的是哪一版、返回的是哪一段、结果如何。
///
/// 「已返回」说的是观复在某次成功响应里带出去了 —— **只记实际返回的**：正文分段一段一笔、
/// 清单与索引只记这一页里的项。不记内容，只记位置与长度。明细可按保留期清理。
/// </summary>
public class MemoryReadRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public Guid EntryId { get; set; }

    /// <summary>读的是哪一版。</summary>
    public Guid VersionId { get; set; }
    public int Version { get; set; }

    /// <summary>读的时候这个调用方挂在哪个活上（没有就是项目级的读）。</summary>
    public Guid? TaskId { get; set; }

    public MemoryReadForm Form { get; set; }
    public MemoryReadOutcome Outcome { get; set; }

    /// <summary>哪个工具读的（guanfu_get_memory…）。</summary>
    public string Tool { get; set; } = string.Empty;

    public string? AgentId { get; set; }
    public Guid? SessionId { get; set; }
    public Guid? MemberId { get; set; }

    /// <summary>给人看的调用方名字（成员名 / agent id）；认不出就是空的 —— 界面上写「未识别的调用方」。</summary>
    public string? CallerName { get; set; }

    /// <summary>正文分段：这一段从第几个码点起、有多少个码点。索引项都是 0。</summary>
    public int Offset { get; set; }
    public int Chars { get; set; }

    public DateTimeOffset At { get; set; }
}

/// <summary>
/// 任务对一条记忆某个版本的**显式引用**：agent 或人在交接、任务记录里主动留下的 ——
/// 「这个活当时依据的是这条记忆的第 N 版，理由是…」。跟读取记录不一样：读取是观复记的，引用是调用方自己声明的。
///
/// 引用随项目保存。条目后来改了、收起了，引用还在 —— 旧任务仍能还原当时的依据。
/// </summary>
public class MemoryReference
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public Guid TaskId { get; set; }
    public Guid EntryId { get; set; }

    /// <summary>引用的是哪一版。</summary>
    public Guid VersionId { get; set; }

    /// <summary>为什么引用它（简短理由）。</summary>
    public string? Reason { get; set; }

    /// <summary>谁留的（agent id 或 human）。</summary>
    public string By { get; set; } = string.Empty;
    public Guid? SessionId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>记忆的限额、哈希与状态迁移。</summary>
public static class MemoryRules
{
    public const int TitleMaxLength = 300;
    public const int SummaryMaxLength = 300;
    public const int ScopeMaxLength = 500;

    /// <summary>正文上限，与产物的正文同一个量级。超长的经验该拆成几条。</summary>
    public const int BodyMaxLength = 32000;
    public const int ExcerptMaxLength = 8000;
    public const int NoteMaxLength = 1000;

    public const string ProposedOrigin = "agent";
    public const string HumanOrigin = "human";

    /// <summary>从原生记忆收录的条目：来源标签用工具名（小写）。</summary>
    public const string ClaudeOrigin = "claude";
    public const string CodexOrigin = "codex";

    /// <summary>
    /// 读来源目录的边界。只读授权范围内的普通文件，文件数、单个文件、总量与层级都封顶 ——
    /// 一个几 KB 的文件能让服务端申请几个 GB 的事（xlsx 解析）不能再发生一遍。
    /// </summary>
    public const int SourceMaxFiles = 2000;
    public const int SourceMaxFileBytes = 2 * 1024 * 1024;
    public const int SourceMaxTotalBytes = 32 * 1024 * 1024;
    public const int SourceMaxDepth = 4;
    public const int SourcePathMaxLength = 1000;

    public static string OriginOf(MemorySourceTool tool) =>
        tool == MemorySourceTool.Codex ? CodexOrigin : ClaudeOrigin;

    /// <summary>记忆能去哪：确认、收起、被取代、恢复。没人删记忆。</summary>
    public static IReadOnlyList<MemoryStatus> AllowedFrom(MemoryStatus status) => status switch
    {
        MemoryStatus.Pending => [MemoryStatus.Active, MemoryStatus.Retired],
        MemoryStatus.Active => [MemoryStatus.Retired, MemoryStatus.Superseded],
        MemoryStatus.Retired or MemoryStatus.Superseded => [MemoryStatus.Active],
        _ => []
    };

    public static bool CanChange(MemoryStatus from, MemoryStatus to) =>
        from != to && AllowedFrom(from).Contains(to);

    /// <summary>内容摘要值：幂等键与版本去重都按它比。</summary>
    public static string Hash(string text)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>
    /// 「文字相近」的门槛（字符二元组的 Dice 系数）。只拿来提示人比较 ——
    /// 两处说法相近但结论或适用条件不同的时候，两条都留着由人判断，观复不替人判哪条对。
    /// </summary>
    public const double SimilarBodyThreshold = 0.8;

    /// <summary>比相似度时正文最多看这么长：再长的两段前半部分一样就该提示人看，不必比完整篇。</summary>
    public const int SimilarityMaxChars = 2000;

    /// <summary>标题归一化：去首尾空白与标点、压掉连续空白、转小写 —— 人嘴里的同一个标题常有这几种写法。</summary>
    public static string NormalizeTitle(string? title)
    {
        var builder = new System.Text.StringBuilder(title?.Length ?? 0);
        var pendingSpace = false;
        foreach (var c in (title ?? string.Empty).Trim())
        {
            if (char.IsWhiteSpace(c))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            // 连续空白压成一个空格（原来是把空白整个丢了：「发布 前」与「发布前」会被当成同一个标题）
            if (pendingSpace && builder.Length > 0)
            {
                builder.Append(' ');
            }

            pendingSpace = false;

            if (builder.Length == 0 && char.IsPunctuation(c))
            {
                continue;
            }

            builder.Append(char.ToLowerInvariant(c));
        }

        while (builder.Length > 0 && char.IsPunctuation(builder[^1]))
        {
            builder.Length--;
        }

        return builder.ToString().TrimEnd();
    }

    /// <summary>
    /// 两段文字的字符二元组 Dice 系数（0 到 1）。确定性的粗比，不调模型；
    /// 空串与空串算 1，一边空算 0。
    /// </summary>
    public static double TextSimilarity(string? left, string? right)
    {
        var a = (left ?? string.Empty);
        var b = (right ?? string.Empty);
        if (a.Length > SimilarityMaxChars) a = a[..SimilarityMaxChars];
        if (b.Length > SimilarityMaxChars) b = b[..SimilarityMaxChars];
        if (a.Length == 0 || b.Length == 0)
        {
            return a.Length == b.Length ? 1 : 0;
        }

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var total = 0;
        for (var i = 0; i + 1 < a.Length; i++)
        {
            var key = a.Substring(i, 2);
            counts[key] = counts.GetValueOrDefault(key) + 1;
            total++;
        }

        var shared = 0;
        var other = 0;
        for (var i = 0; i + 1 < b.Length; i++)
        {
            var key = b.Substring(i, 2);
            other++;
            if (counts.GetValueOrDefault(key) > 0)
            {
                counts[key]--;
                shared++;
            }
        }

        return total + other == 0 ? 0 : 2.0 * shared / (total + other);
    }

    /// <summary>没给摘要就用正文的第一行：确定性的截取，不做提炼（观复不调模型）。</summary>
    public static string FallbackSummary(string body)
    {
        var first = body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(line => !line.StartsWith('#'))
            ?? body.Trim();
        return first.Length <= SummaryMaxLength ? first : first[..SummaryMaxLength];
    }

    /// <summary>
    /// 从第 <paramref name="start"/> 个码点起，按 Unicode 码点取最多 <paramref name="count"/> 个，不把代理对切成两半。
    /// 返回下一段的起点（**也是码点数**，与 <see cref="CountCodePoints"/>、maxChars 同一个单位）；
    /// 到结尾时与正文的码点总数相等。
    ///
    /// 起点与返回值都不能用 UTF-16 下标：一个表情占两个下标、一个码点，
    /// 两边单位一混，「还有没有下一页」就判错 —— 表情落在前半段的正文会丢掉尾巴。
    /// </summary>
    public static (string Text, int Next) SliceByCodePoints(string text, int start, int count)
    {
        var index = 0;
        for (var skipped = 0; index < text.Length && skipped < start; skipped++)
        {
            index += RuneLengthAt(text, index);
        }

        var from = index;
        var taken = 0;
        while (index < text.Length && taken < count)
        {
            index += RuneLengthAt(text, index);
            taken++;
        }

        return (text[from..index], start + taken);
    }

    /// <summary>这个下标上的字符占几个 UTF-16 码元（成对的代理算一个字符）。</summary>
    private static int RuneLengthAt(string text, int index) =>
        char.IsHighSurrogate(text[index]) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]) ? 2 : 1;

    public static int CountCodePoints(string text)
    {
        var count = 0;
        foreach (var _ in text.EnumerateRunes())
        {
            count++;
        }

        return count;
    }
}
