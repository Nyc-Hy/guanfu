using System.Text;
using Microsoft.EntityFrameworkCore;
using Guanfu.Application.Contracts;
using Guanfu.Domain;

namespace Guanfu.Application.Services;

/// <summary>
/// 项目记忆：决策背景、踩过的坑、已验证的做法 —— 挂在项目上，这个项目里的 agent 读同一份。
///
/// 三条边界：
/// - **agent 只能提议**：新经验落成「待确认」，修订落成候选；状态只有人能改 ——
///   否则 agent 能用记忆推翻人的决定；
/// - **版本不可变**：人的确认、修订、收起、恢复都生成新版本，状态没变就不造一版。
///   交接引用的是版本 —— 条目后来改了，旧引用仍能读回当时看到的文字；
/// - **记忆是回忆层**：必须遵守的要求写在规约里，这里不放，也不往规约里升。
///
/// 观复只做确定性的解析、筛选与存储：摘要由 agent / 人给，没给就取正文的第一行，不调模型。
/// </summary>
public sealed partial class MemoryService(
    IAppDbContext db,
    IClock clock,
    ICurrentMemberScope? member = null,
    IAgentSessionAccessor? agentSessions = null,
    ICurrentToolCall? toolCall = null)
{
    public const int DefaultPageSize = 20;
    public const int MaxPageSize = 100;

    /// <summary>上下文包里的记忆索引：最多带几条、摘要合计最多多少字。</summary>
    public const int ContextIndexMaxEntries = 5;
    public const int ContextIndexMaxChars = 2000;

    /// <summary>正文分段读：每段最多多少个 Unicode 码点。</summary>
    public const int ReadPageSize = 4000;
    public const int ReadPageSizeLimit = 16000;

    // ------------------------------------------------------------------
    // agent 侧：只能提议
    // ------------------------------------------------------------------

    /// <summary>
    /// agent 交一条经验进来：落成「待确认」，人点了才进使用中。
    /// 同项目里标题、类型、正文都相同的请求返回原来那条（不管它后来被确认还是被忽略）——
    /// 重试不会造出第二条，被忽略过的也不会换个样子再冒出来。
    /// </summary>
    public async Task<MemoryEntryDto> ProposeAsync(
        Guid projectId,
        string? title,
        string? body,
        string? type = null,
        string? summary = null,
        string? scope = null,
        Guid? taskId = null,
        string? evidence = null,
        string? agentId = null,
        CancellationToken cancellationToken = default)
        => (await ProposeResultAsync(
            projectId, title, body, type, summary, scope, taskId, evidence, agentId, cancellationToken)).Entry;

    /// <summary>
    /// 与 <see cref="ProposeAsync"/> 同一件事，另告诉调用方**这次是不是真建了一条**：
    /// 工具层据此把「重提了之前的内容」跟「新提议」分开说。
    /// </summary>
    public async Task<(MemoryEntryDto Entry, bool Created)> ProposeResultAsync(
        Guid projectId,
        string? title,
        string? body,
        string? type = null,
        string? summary = null,
        string? scope = null,
        Guid? taskId = null,
        string? evidence = null,
        string? agentId = null,
        CancellationToken cancellationToken = default)
    {
        await RequireOpenProjectAsync(projectId, cancellationToken);

        var content = ValidateNew(title, body, type, summary, scope, evidence);
        var who = ResolveActor(agentId) ?? "agent";
        var hash = MemoryRules.Hash($"proposal\n{content.Title}\n{content.Kind}\n{content.Body}");

        var existing = await FindByProposalAsync(projectId, hash, cancellationToken);
        if (existing is not null)
        {
            return (await ToDtoAsync(existing, cancellationToken), false);
        }

        var relatedTask = await ResolveRelatedTaskAsync(projectId, taskId, cancellationToken);
        var now = clock.UtcNow;
        var entry = new MemoryEntry
        {
            ProjectId = projectId,
            Title = content.Title,
            Summary = content.Summary,
            Body = content.Body,
            Kind = content.Kind,
            Scope = content.Scope,
            Status = MemoryStatus.Pending,
            RelatedTaskId = relatedTask,
            Origin = MemoryRules.ProposedOrigin,
            OriginAuthor = who,
            Author = who,
            ProposalHash = hash,
            CreatedAt = now,
            UpdatedAt = now
        };

        db.MemoryEntries.Add(entry);
        AddVersion(entry, 1, who, null, "agent 提议，等人确认", content.Excerpt, now);
        AddTaskEvent(relatedTask, TaskEventTypes.MemoryProposed, entry, who, "提交了一条记忆，等人确认", TaskEventSource.Agent);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // 两个 agent 同时交了同一条：唯一索引拦下了后进来的那个，返回先到的那条。
            db.ClearTracking();
            existing = await FindByProposalAsync(projectId, hash, cancellationToken)
                ?? throw new GuanfuException("记忆没存上，请重试。");
            return (await ToDtoAsync(existing, cancellationToken), false);
        }

        return (await ToDtoAsync(entry, cancellationToken), true);
    }

    /// <summary>
    /// agent 建议修订一条使用中的记忆：落成候选，条目本身不动（已确认的版本照常可读）。
    /// 同一条记忆上内容相同的候选只建一次。
    /// </summary>
    public async Task<MemoryCandidateDto> SuggestRevisionAsync(
        Guid entryId,
        string? body,
        string? title = null,
        string? summary = null,
        string? type = null,
        string? scope = null,
        Guid? taskId = null,
        string? evidence = null,
        string? agentId = null,
        CancellationToken cancellationToken = default)
        => (await SuggestRevisionResultAsync(
            entryId, body, title, summary, type, scope, taskId, evidence, agentId, cancellationToken)).Candidate;

    /// <summary>与 <see cref="SuggestRevisionAsync"/> 同一件事，另说明这次是不是真建了候选。</summary>
    public async Task<(MemoryCandidateDto Candidate, bool Created)> SuggestRevisionResultAsync(
        Guid entryId,
        string? body,
        string? title = null,
        string? summary = null,
        string? type = null,
        string? scope = null,
        Guid? taskId = null,
        string? evidence = null,
        string? agentId = null,
        CancellationToken cancellationToken = default)
    {
        var entry = await RequireEntryAsync(entryId, cancellationToken);
        await RequireOpenProjectAsync(entry.ProjectId, cancellationToken);

        if (entry.Status != MemoryStatus.Active)
        {
            throw new GuanfuException($"这条记忆现在是「{UiText.MemoryStatusLabel(entry.Status)}」，不收修订建议。");
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            throw new GuanfuException("修订建议要给出改完后的正文（body）。");
        }

        var edit = Normalize(new MemoryEditInput(title, body, summary, ParseKind(type, entry.Kind), scope, evidence));
        var who = ResolveActor(agentId) ?? "agent";
        var hash = MemoryRules.Hash(
            $"revision\n{edit.Title}\n{edit.Summary}\n{edit.Kind}\n{edit.Scope}\n{edit.Body}");

        var existing = await db.MemoryCandidates.AsNoTracking()
            .SingleOrDefaultAsync(c => c.EntryId == entryId && c.RequestHash == hash, cancellationToken);
        if (existing is not null)
        {
            return (await ToDtoAsync(existing, entry, cancellationToken), false);
        }

        var relatedTask = await ResolveRelatedTaskAsync(entry.ProjectId, taskId ?? entry.RelatedTaskId, cancellationToken);
        var candidate = new MemoryCandidate
        {
            ProjectId = entry.ProjectId,
            EntryId = entry.Id,
            Kind = MemoryCandidateKind.Revision,
            BaseVersionId = entry.CurrentVersionId,
            Title = edit.Title,
            Summary = edit.Summary,
            Body = edit.Body!,
            ProposedKind = edit.Kind,
            Scope = edit.Scope,
            SourceExcerpt = edit.SourceExcerpt,
            RelatedTaskId = relatedTask,
            SubmittedBy = who,
            RequestHash = hash,
            Status = MemoryCandidateStatus.Pending,
            CreatedAt = clock.UtcNow
        };

        db.MemoryCandidates.Add(candidate);
        AddTaskEvent(relatedTask, TaskEventTypes.MemoryRevisionProposed, entry, who, "建议修订这条记忆，等人裁决",
            TaskEventSource.Agent, candidate.Id);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            db.ClearTracking();
            existing = await db.MemoryCandidates.AsNoTracking()
                .SingleOrDefaultAsync(c => c.EntryId == entryId && c.RequestHash == hash, cancellationToken)
                ?? throw new GuanfuException("修订建议没存上，请重试。");
            return (await ToDtoAsync(existing, entry, cancellationToken), false);
        }

        return (await ToDtoAsync(candidate, entry, cancellationToken), true);
    }

    // ------------------------------------------------------------------
    // 人这一侧：状态只有人能改
    // ------------------------------------------------------------------

    /// <summary>人直接写一条：落成使用中（阶段二的「从选中的片段建条目」也走这里）。</summary>
    public async Task<MemoryEntryDto> CreateAsync(
        Guid projectId,
        MemoryEditInput content,
        string? who = null,
        Guid? taskId = null,
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        var actor = Human(who);
        await RequireOpenProjectAsync(projectId, cancellationToken);

        if (string.IsNullOrWhiteSpace(content.Title) || string.IsNullOrWhiteSpace(content.Body))
        {
            throw new GuanfuException("记忆要有标题和正文。");
        }

        var edit = Normalize(content);
        var relatedTask = await ResolveRelatedTaskAsync(projectId, taskId, cancellationToken);
        var now = clock.UtcNow;
        var entry = new MemoryEntry
        {
            ProjectId = projectId,
            Title = edit.Title!,
            Summary = edit.Summary?.Length > 0 ? edit.Summary : MemoryRules.FallbackSummary(edit.Body!),
            Body = edit.Body!,
            Kind = edit.Kind ?? MemoryKind.Practice,
            Scope = edit.Scope,
            Status = MemoryStatus.Active,
            RelatedTaskId = relatedTask,
            Origin = MemoryRules.HumanOrigin,
            OriginAuthor = actor,
            Author = actor,
            ConfirmedBy = actor,
            CreatedAt = now,
            UpdatedAt = now
        };

        db.MemoryEntries.Add(entry);
        AddVersion(entry, 1, actor, actor, Clip(note), edit.SourceExcerpt, now);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            db.ClearTracking();
            throw new GuanfuException("记忆没存上，请重试。");
        }

        return await ToDtoAsync(entry, cancellationToken);
    }

    /// <summary>
    /// 确认一条待确认的记忆（可以在确认时顺手改正文）。已经是使用中的不动 —— 重复提交只生效一次。
    /// </summary>
    public async Task<MemoryEntryDto> ConfirmAsync(
        Guid entryId,
        string? who = null,
        Guid? expectedVersionId = null,
        MemoryEditInput? edit = null,
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        var actor = Human(who);
        var entry = await LoadForWriteAsync(entryId, cancellationToken);
        ExpectVersion(entry, expectedVersionId);

        if (entry.Status == MemoryStatus.Active)
        {
            return await ToDtoAsync(entry, cancellationToken);
        }

        if (!MemoryRules.CanChange(entry.Status, MemoryStatus.Active))
        {
            throw new GuanfuException($"「{UiText.MemoryStatusLabel(entry.Status)}」的记忆不能直接确认，请先恢复。");
        }

        Apply(entry, Normalize(edit), out var excerpt);
        entry.Status = MemoryStatus.Active;

        return await CommitAsync(entry, actor, TaskEventTypes.MemoryConfirmed, note ?? "确认使用", excerpt,
            TaskEventSource.Human, cancellationToken);
    }

    /// <summary>人改了结论或适用范围：新的一版，旧版本永远留着。</summary>
    public async Task<MemoryEntryDto> ReviseAsync(
        Guid entryId,
        MemoryEditInput edit,
        string? who = null,
        Guid? expectedVersionId = null,
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        var actor = Human(who);
        var entry = await LoadForWriteAsync(entryId, cancellationToken);
        ExpectVersion(entry, expectedVersionId);

        if (entry.Status != MemoryStatus.Active)
        {
            throw new GuanfuException($"只有使用中的记忆能改；这条现在是「{UiText.MemoryStatusLabel(entry.Status)}」。");
        }

        if (!Apply(entry, Normalize(edit), out var excerpt))
        {
            // 内容没变就别造一版 —— 历史里全是「改了一模一样的」没人看得下去。
            return await ToDtoAsync(entry, cancellationToken);
        }

        return await CommitAsync(entry, actor, TaskEventTypes.MemoryRevised, note, excerpt,
            TaskEventSource.Human, cancellationToken);
    }

    /// <summary>收起来：过时了、选错了，或者只是忽略了一条提议。不是删除，版本都留着。</summary>
    public async Task<MemoryEntryDto> RetireAsync(
        Guid entryId,
        string? who = null,
        Guid? expectedVersionId = null,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        var actor = Human(who);
        var entry = await LoadForWriteAsync(entryId, cancellationToken);
        ExpectVersion(entry, expectedVersionId);

        if (entry.Status == MemoryStatus.Retired)
        {
            return await ToDtoAsync(entry, cancellationToken);
        }

        if (!MemoryRules.CanChange(entry.Status, MemoryStatus.Retired))
        {
            throw new GuanfuException("「已取代」的记忆已经不算数了，不用再收。");
        }

        // 幂等键留着：忽略过的是记住了的 —— 同一条经验原样再提一次，agent 拿回的还是这条（已收起），
        // 不会换个样子再打扰人一遍。
        var ignoredProposal = entry.Status == MemoryStatus.Pending;
        entry.Status = MemoryStatus.Retired;
        await DropPendingCandidatesAsync(entry.Id, actor, "条目已收起", cancellationToken);

        return await CommitAsync(entry, actor, TaskEventTypes.MemoryRetired,
            reason ?? (ignoredProposal ? "忽略了这条提议" : "收起来"), null, TaskEventSource.Human, cancellationToken);
    }

    /// <summary>恢复：收起来的、被取代的都放回使用中。</summary>
    public async Task<MemoryEntryDto> RestoreAsync(
        Guid entryId,
        string? who = null,
        Guid? expectedVersionId = null,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        var actor = Human(who);
        var entry = await LoadForWriteAsync(entryId, cancellationToken);
        ExpectVersion(entry, expectedVersionId);

        if (entry.Status == MemoryStatus.Active)
        {
            return await ToDtoAsync(entry, cancellationToken);
        }

        if (entry.Status is not (MemoryStatus.Retired or MemoryStatus.Superseded))
        {
            throw new GuanfuException($"「{UiText.MemoryStatusLabel(entry.Status)}」的记忆不用恢复。");
        }

        entry.Status = MemoryStatus.Active;
        entry.SupersededById = null;

        return await CommitAsync(entry, actor, TaskEventTypes.MemoryRestored, reason ?? "恢复使用", null,
            TaskEventSource.Human, cancellationToken);
    }

    /// <summary>
    /// 用另一条取代这一条：两条都留着、各带出处。替代项必须同项目、在使用中，而且不能成环。
    /// </summary>
    public async Task<MemoryEntryDto> SupersedeAsync(
        Guid entryId,
        Guid byEntryId,
        string? who = null,
        Guid? expectedVersionId = null,
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        var actor = Human(who);
        var entry = await LoadForWriteAsync(entryId, cancellationToken);
        ExpectVersion(entry, expectedVersionId);

        if (entry.Id == byEntryId)
        {
            throw new GuanfuException("一条记忆不能取代它自己。");
        }

        if (entry.Status == MemoryStatus.Pending)
        {
            throw new GuanfuException("待确认的记忆先确认或忽略，再决定要不要被另一条取代。");
        }

        if (entry.Status != MemoryStatus.Active)
        {
            throw new GuanfuException($"只有使用中的记忆能被另一条取代；这条现在是「{UiText.MemoryStatusLabel(entry.Status)}」。");
        }

        var replacement = await db.MemoryEntries.AsNoTracking()
            .SingleOrDefaultAsync(e => e.Id == byEntryId, cancellationToken)
            ?? throw new NotFoundException("替代它的记忆", byEntryId);

        if (replacement.ProjectId != entry.ProjectId)
        {
            throw new GuanfuException("替代项必须是同一个项目里的记忆。");
        }

        if (replacement.Status != MemoryStatus.Active)
        {
            throw new GuanfuException($"替代项得在使用中；那条现在是「{UiText.MemoryStatusLabel(replacement.Status)}」。");
        }

        // 不能成环：顺着替代项自己的「被谁取代」往下走，走回这一条就是环。
        var cursor = replacement.Id;
        var seen = new HashSet<Guid>();
        while (cursor != entry.Id)
        {
            if (!seen.Add(cursor))
            {
                throw new GuanfuException("替代关系里有环，换一条替代项。");
            }

            var next = await db.MemoryEntries.AsNoTracking()
                .Where(e => e.Id == cursor).Select(e => e.SupersededById).SingleOrDefaultAsync(cancellationToken);
            if (next is not Guid following)
            {
                break;
            }

            cursor = following;
        }

        if (cursor == entry.Id)
        {
            throw new GuanfuException("这条已经是它的替代项（或者替代项的替代项），再取代就成环了。");
        }

        entry.Status = MemoryStatus.Superseded;
        await DropPendingCandidatesAsync(entry.Id, actor, "条目已被另一条取代", cancellationToken);
        entry.SupersededById = replacement.Id;

        return await CommitAsync(entry, actor, TaskEventTypes.MemorySuperseded,
            note ?? $"被「{replacement.Title}」取代", null, TaskEventSource.Human, cancellationToken);
    }

    /// <summary>人的置顶项：上下文索引优先带。只是展示上的先后，不造版本、不记流水。</summary>
    public async Task<MemoryEntryDto> SetPinnedAsync(
        Guid entryId,
        bool pinned,
        string? who = null,
        CancellationToken cancellationToken = default)
    {
        _ = Human(who);
        var entry = await LoadForWriteAsync(entryId, cancellationToken);

        if (entry.Status != MemoryStatus.Active)
        {
            throw new GuanfuException($"只有使用中的记忆能置顶；这条现在是「{UiText.MemoryStatusLabel(entry.Status)}」。");
        }

        if (entry.Pinned == pinned)
        {
            return await ToDtoAsync(entry, cancellationToken);
        }

        entry.Pinned = pinned;
        await db.SaveChangesAsync(cancellationToken);
        return await ToDtoAsync(entry, cancellationToken);
    }

    /// <summary>
    /// 裁决一个修订候选：采纳（成了新的一版）或忽略。裁决过的候选再裁决一次不会有变化。
    /// 候选提出之后条目又改过的不采纳 —— 它是跟旧版比的，采纳会把后来的修订盖掉。
    /// </summary>
    public async Task<MemoryCandidateDto> DecideCandidateAsync(
        Guid candidateId,
        bool accept,
        string? who = null,
        MemoryEditInput? edit = null,
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        var actor = Human(who);
        var candidate = await db.MemoryCandidates.SingleOrDefaultAsync(c => c.Id == candidateId, cancellationToken)
            ?? throw new NotFoundException("记忆修订候选", candidateId);
        var entry = await db.MemoryEntries.SingleOrDefaultAsync(e => e.Id == candidate.EntryId, cancellationToken)
            ?? throw new NotFoundException("记忆", candidate.EntryId);

        if (candidate.Status != MemoryCandidateStatus.Pending)
        {
            return await ToDtoAsync(candidate, entry, cancellationToken);
        }

        await RequireOpenProjectAsync(entry.ProjectId, cancellationToken);
        var now = clock.UtcNow;

        // 来源文件变了的那种候选：裁决要记回到出处上 —— 忽略的是来源的哪一版、现在收的是哪一版
        var link = candidate.SourceLinkId is { } sourceLinkId
            ? await db.MemorySourceLinks.SingleOrDefaultAsync(item => item.Id == sourceLinkId, cancellationToken)
            : null;
        var what = UiText.MemoryCandidateKindLabel(candidate.Kind);

        if (!accept)
        {
            candidate.Status = MemoryCandidateStatus.Ignored;
            candidate.DecidedBy = actor;
            candidate.DecidedAt = now;
            candidate.Reason = Clip(note) ?? "忽略";
            if (link is not null)
            {
                // 原文还是这一版就不再打扰；换了一版才再提出来
                link.IgnoredHash = candidate.SourceHash;
            }

            AddTaskEvent(candidate.RelatedTaskId ?? entry.RelatedTaskId, TaskEventTypes.MemoryRevisionDecided, entry, actor,
                $"忽略了一条{what}", TaskEventSource.Human, candidate.Id, accepted: false);
            await SaveHumanWriteAsync(entry, entry.CurrentVersionId, cancellationToken);
            return await ToDtoAsync(candidate, entry, cancellationToken);
        }

        if (entry.Status != MemoryStatus.Active)
        {
            throw new GuanfuException($"这条记忆现在是「{UiText.MemoryStatusLabel(entry.Status)}」，先恢复再采纳修订。");
        }

        if (entry.CurrentVersionId != candidate.BaseVersionId)
        {
            throw new GuanfuException(
                "这条记忆在修订建议提出之后又改过，建议是跟旧版比的。采纳前请对照当前版本：要的内容用「编辑」写进去。");
        }

        var tweak = Normalize(edit);
        var merged = new MemoryEditInput(
            Title: tweak.Title ?? candidate.Title,
            Body: tweak.Body ?? candidate.Body,
            Summary: tweak.Summary ?? candidate.Summary,
            Kind: tweak.Kind ?? candidate.ProposedKind,
            Scope: tweak.Scope ?? candidate.Scope,
            SourceExcerpt: tweak.SourceExcerpt ?? candidate.SourceExcerpt);

        Apply(entry, merged, out var excerpt);
        candidate.Status = MemoryCandidateStatus.Confirmed;
        candidate.DecidedBy = actor;
        candidate.DecidedAt = now;
        candidate.Reason = Clip(note);

        // 采纳时人改过内容，这一版就是人写的；原样采纳则还是提建议的那一方写的（agent，或原生记忆）。
        var rewritten = tweak.Title is not null || tweak.Body is not null || tweak.Summary is not null ||
                        tweak.Kind is not null || tweak.Scope is not null;
        var author = rewritten ? actor : candidate.SubmittedBy ?? actor;
        var previousVersionId = entry.CurrentVersionId;
        await CommitVersionAsync(entry, author, actor, note ?? $"采纳{what}", excerpt, now, cancellationToken);
        if (link is not null)
        {
            // 从此「收进来的那一份来源」是这一版：下次同步拿它比，人的后续修改不提醒、来源再变才提候选
            link.CapturedHash = candidate.SourceHash;
            link.LastSeenHash = candidate.SourceHash;
            link.IgnoredHash = null;
        }

        AddTaskEvent(candidate.RelatedTaskId ?? entry.RelatedTaskId, TaskEventTypes.MemoryRevisionDecided, entry, actor,
            $"采纳了一条{what}", TaskEventSource.Human, candidate.Id, accepted: true);
        await SaveHumanWriteAsync(entry, previousVersionId, cancellationToken);

        return await ToDtoAsync(candidate, entry, cancellationToken);
    }

    // ------------------------------------------------------------------
    // 读
    // ------------------------------------------------------------------

    /// <summary>
    /// 按项目列记忆。默认只列使用中的 —— 待确认的、收起来的要显式问才给。
    /// 排序稳定（置顶在前，再按更新时间），翻页不会前后对不上。
    /// </summary>
    public async Task<(IReadOnlyList<MemoryEntryDto> Items, int Total)> ListAsync(
        Guid projectId,
        string? keyword = null,
        MemoryStatus? status = MemoryStatus.Active,
        MemoryKind? kind = null,
        Guid? taskId = null,
        int offset = 0,
        int limit = DefaultPageSize,
        CancellationToken cancellationToken = default,
        string? origin = null)
    {
        if (!await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId, cancellationToken))
        {
            throw new NotFoundException("项目", projectId);
        }

        var query = db.MemoryEntries.AsNoTracking().Where(e => e.ProjectId == projectId);
        var from = UiText.NormalizeMemoryOrigin(origin);
        if (from is not null)
        {
            query = query.Where(e => e.Origin == from);
        }

        if (status is { } only)
        {
            query = query.Where(e => e.Status == only);
        }

        if (kind is { } ofKind)
        {
            query = query.Where(e => e.Kind == ofKind);
        }

        if (taskId is { } related)
        {
            query = query.Where(e => e.RelatedTaskId == related);
        }

        var term = keyword?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(term))
        {
            // 数据库里的「包含」分大小写：两边都转小写再比（与文档按文件名筛同一个口径）。
            query = query.Where(e => e.Title.ToLower().Contains(term)
                                     || (e.Summary != null && e.Summary.ToLower().Contains(term))
                                     || e.Body.ToLower().Contains(term));
        }

        var total = await query.CountAsync(cancellationToken);
        var page = await query
            .OrderByDescending(e => e.Pinned)
            .ThenByDescending(e => e.UpdatedAt)
            .ThenBy(e => e.Id)
            .Skip(Math.Max(offset, 0))
            .Take(Math.Clamp(limit, 1, MaxPageSize))
            .ToListAsync(cancellationToken);

        var dtos = await ToDtosAsync(page, cancellationToken);

        // agent 走工具翻清单：只记这一页里实际返回的项（翻页只记录本页结果）
        await RecordIndexReadsAsync(projectId, Math.Max(offset, 0), dtos, dto => (dto.Id, dto.VersionId));
        return (dtos, total);
    }

    /// <summary>一条记忆的详情：当前版本、要看的那一版、版本历史、待裁决的候选。</summary>
    public async Task<MemoryEntryDetailDto> GetAsync(
        Guid entryId,
        Guid? versionId = null,
        CancellationToken cancellationToken = default)
    {
        var entry = await RequireEntryAsync(entryId, cancellationToken);

        var versions = await db.MemoryVersions.AsNoTracking()
            .Where(v => v.EntryId == entryId)
            .OrderByDescending(v => v.Number)
            .ToListAsync(cancellationToken);

        var current = versions.FirstOrDefault(v => v.Id == entry.CurrentVersionId)
            ?? throw new GuanfuException("这条记忆的版本记录不完整，请让部署者检查数据库。");

        // 指定了历史版本就给那一版（旧交接引用的）；没有就是当前版本。
        var selected = versionId is null
            ? current
            : versions.FirstOrDefault(v => v.Id == versionId) ?? throw new NotFoundException("记忆版本", versionId);

        var candidates = await db.MemoryCandidates.AsNoTracking()
            .Where(c => c.EntryId == entryId && c.Status == MemoryCandidateStatus.Pending)
            .OrderBy(c => c.CreatedAt)
            .ToListAsync(cancellationToken);

        var entryDto = await ToDtoAsync(entry, cancellationToken);
        var tasks = await LoadRelatedTasksAsync(candidates.Select(c => c.RelatedTaskId), cancellationToken);
        var links = await CandidateSourcesAsync(candidates, cancellationToken);

        return new MemoryEntryDetailDto(
            entryDto,
            ToVersionDto(current, withBody: true),
            ToVersionDto(selected, withBody: true),
            versions.Select(v => ToVersionDto(v)).ToList(),
            candidates.Select(c => ToDto(c, entry, tasks, links)).ToList(),
            await ListReferencesAsync(entryId: entryId, cancellationToken: cancellationToken),
            await ListReadsAsync(entryId, cancellationToken: cancellationToken));
    }

    /// <summary>
    /// 读正文的一段。没读完时给下一页的游标 —— 游标钉着条目与版本：
    /// 读到一半有人修订，续读仍是原来那一版。
    ///
    /// agent 走工具读的时候留一笔读取记录：带出去的是哪一版的哪一段；没读成、中途断开也各记各的。
    /// 界面与 REST 的读不记（见 <see cref="ICurrentToolCall"/>）。
    /// </summary>
    public async Task<MemoryPageDto> ReadAsync(
        Guid entryId,
        Guid? versionId = null,
        string? cursor = null,
        int maxChars = ReadPageSize,
        CancellationToken cancellationToken = default)
    {
        var offset = 0;
        var target = entryId;
        if (!string.IsNullOrWhiteSpace(cursor) && MemoryCursor.TryDecode(cursor, out var cursorEntry, out var cursorVersion, out offset))
        {
            target = cursorEntry;
            versionId ??= cursorVersion;
        }

        try
        {
            var page = await ReadCoreAsync(entryId, versionId, cursor, maxChars, cancellationToken);
            var project = (await db.MemoryEntries.AsNoTracking()
                .Select(e => new { e.Id, e.ProjectId }).SingleAsync(e => e.Id == page.EntryId, CancellationToken.None)).ProjectId;
            await RecordReadsAsync(
                project, MemoryReadForm.Body, MemoryReadOutcome.Returned, offset, [(page.EntryId, page.VersionId)],
                MemoryRules.CountCodePoints(page.Text));
            return page;
        }
        catch (OperationCanceledException)
        {
            await RecordFailedReadAsync(target, versionId, MemoryReadOutcome.Cancelled, offset);
            throw;
        }
        catch (Exception ex) when (ex is GuanfuException or NotFoundException or InvalidOperationException or ArgumentException)
        {
            await RecordFailedReadAsync(target, versionId, MemoryReadOutcome.Failed, offset);
            throw;
        }
    }

    private async Task<MemoryPageDto> ReadCoreAsync(
        Guid entryId,
        Guid? versionId,
        string? cursor,
        int maxChars,
        CancellationToken cancellationToken)
    {
        var offset = 0;
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            if (!MemoryCursor.TryDecode(cursor, out var cursorEntry, out var cursorVersion, out offset))
            {
                throw new GuanfuException("续读位置认不出来：请不带 cursor 从头读，并沿用返回的 nextCursor。");
            }

            if (cursorEntry != entryId)
            {
                throw new GuanfuException("续读位置与要读的记忆对不上：cursor 要配它返回时的那条记忆（memoryId）用。");
            }

            versionId = cursorVersion;
        }

        var entry = await RequireEntryAsync(entryId, cancellationToken);

        var version = await db.MemoryVersions.AsNoTracking()
            .SingleOrDefaultAsync(v => v.EntryId == entryId && v.Id == (versionId ?? entry.CurrentVersionId), cancellationToken)
            ?? throw new NotFoundException("记忆版本", versionId ?? entry.CurrentVersionId);

        var text = version.Body ?? string.Empty;
        var total = MemoryRules.CountCodePoints(text);

        // 游标里的位置按**码点**数（与 total、maxChars 同一个单位）；切片自己不会把代理对切成两半。
        if (offset < 0 || offset > total)
        {
            throw new GuanfuException("续读位置超出了正文范围，请不带 cursor 从头读。");
        }

        var (slice, next) = MemoryRules.SliceByCodePoints(text, offset, Math.Clamp(maxChars, 1, ReadPageSizeLimit));

        // 出处跟着条目走（哪一版都是这一条）：哪个工具、哪个相对位置、哪一段。绝对路径不出去。
        var links = await db.MemorySourceLinks.AsNoTracking()
            .Where(link => link.ProjectId == entry.ProjectId && link.EntryId == entry.Id)
            .OrderBy(link => link.CreatedAt)
            .ThenBy(link => link.Id)
            .Take(SourceRefLimit)
            .Select(link => new { link.Tool, link.RootKey, link.RelativePath, link.Fragment })
            .ToListAsync(cancellationToken);

        return new MemoryPageDto(
            entry.Id,
            version.Id,
            version.Number,
            version.Id == entry.CurrentVersionId,
            UiText.MemoryStatusLabel(entry.Status),
            entry.CurrentVersionId,
            version.Title,
            slice,
            total,
            next < total ? MemoryCursor.Encode(entry.Id, version.Id, next) : null,
            string.IsNullOrWhiteSpace(version.SourceExcerpt) ? null : version.SourceExcerpt,
            links.Select(link => new MemorySourceRefDto(
                UiText.MemorySourceToolLabel(link.Tool),
                link.RootKey.Length == 0 ? "记忆包" : link.RelativePath,
                MemorySourceReader.PortableFragment(link.Fragment), link.RelativePath)).ToList(),
            entry.Origin, entry.OriginAuthor, version.SourceTime);
    }

    /// <summary>这条记忆属于哪个项目 —— 工具层先拿它去对账会话与凭证的项目范围。</summary>
    public async Task<Guid> ProjectOfAsync(Guid entryId, CancellationToken cancellationToken = default) =>
        (await RequireEntryAsync(entryId, cancellationToken)).ProjectId;

    /// <summary>
    /// 这个项目的修订候选，默认只列等着的。排序稳定（提出时间，再按标识），翻页不会前后对不上。
    /// 带着总数：界面上「等着裁决的（N）」要的是全量，页里只是其中一页。
    /// </summary>
    public async Task<(IReadOnlyList<MemoryCandidateDto> Items, int Total)> ListCandidatesAsync(
        Guid projectId,
        MemoryCandidateStatus? status = MemoryCandidateStatus.Pending,
        int offset = 0,
        int limit = MaxPageSize,
        CancellationToken cancellationToken = default)
    {
        var query = db.MemoryCandidates.AsNoTracking().Where(c => c.ProjectId == projectId);
        if (status is { } only)
        {
            query = query.Where(c => c.Status == only);
        }

        var total = await query.CountAsync(cancellationToken);
        var candidates = await query.OrderBy(c => c.CreatedAt).ThenBy(c => c.Id)
            .Skip(Math.Max(offset, 0))
            .Take(Math.Clamp(limit, 1, MaxPageSize))
            .ToListAsync(cancellationToken);
        if (candidates.Count == 0)
        {
            return ([], total);
        }

        var entryIds = candidates.Select(c => c.EntryId).Distinct().ToList();
        var entries = await db.MemoryEntries.AsNoTracking()
            .Where(e => entryIds.Contains(e.Id))
            .ToDictionaryAsync(e => e.Id, cancellationToken);
        var tasks = await LoadRelatedTasksAsync(candidates.Select(c => c.RelatedTaskId), cancellationToken);
        var links = await CandidateSourcesAsync(candidates, cancellationToken);

        // 候选一定挂在条目上；条目不见了（不该发生）就不摆这一条，别让整页 500
        var items = candidates
            .Where(c => entries.ContainsKey(c.EntryId))
            .Select(c => ToDto(c, entries[c.EntryId], tasks, links))
            .ToList();
        return (items, total);
    }

    /// <summary>
    /// 按标识取这几条现在的样子（标题 / 类型 / 适用范围），不论状态 ——
    /// 「待确认」里说清「建议改了什么」时跟它比。
    /// 只认这个项目里的：别的项目的标识给过来就当没有（界面上不跨项目取记忆）。
    /// </summary>
    public async Task<IReadOnlyList<MemoryEntryDto>> GetManyAsync(
        Guid projectId,
        IReadOnlyCollection<Guid> entryIds,
        CancellationToken cancellationToken = default)
    {
        var wanted = entryIds.Distinct().ToList();
        if (wanted.Count == 0)
        {
            return [];
        }

        var entries = await db.MemoryEntries.AsNoTracking()
            .Where(e => e.ProjectId == projectId && wanted.Contains(e.Id))
            .ToListAsync(cancellationToken);
        return await ToDtosAsync(entries, cancellationToken);
    }

    /// <summary>来源有更新的候选出自哪个文件、哪一段：比较的时候并排摆出来。</summary>
    /// <summary>读正文时随带几处出处（一条记忆通常一两处；封顶免得被刷）。</summary>
    private const int SourceRefLimit = 20;

    private async Task<Dictionary<Guid, (string File, string Fragment)>> CandidateSourcesAsync(
        IReadOnlyList<MemoryCandidate> candidates, CancellationToken cancellationToken)
    {
        var linkIds = candidates.Where(c => c.SourceLinkId is not null).Select(c => c.SourceLinkId!.Value).Distinct().ToList();
        if (linkIds.Count == 0)
        {
            return [];
        }

        return await db.MemorySourceLinks.AsNoTracking()
            .Where(link => linkIds.Contains(link.Id))
            .ToDictionaryAsync(link => link.Id, link => (link.RelativePath, link.Fragment), cancellationToken);
    }

    /// <summary>「待确认」视图要处理的数。</summary>
    public async Task<MemoryReviewSummaryDto> ReviewSummaryAsync(Guid projectId, CancellationToken cancellationToken = default)
    {
        var pendingEntries = await db.MemoryEntries.AsNoTracking()
            .CountAsync(e => e.ProjectId == projectId && e.Status == MemoryStatus.Pending, cancellationToken);
        var pendingCandidates = await db.MemoryCandidates.AsNoTracking()
            .CountAsync(c => c.ProjectId == projectId && c.Status == MemoryCandidateStatus.Pending, cancellationToken);

        return new MemoryReviewSummaryDto(pendingEntries, pendingCandidates);
    }

    /// <summary>
    /// 给上下文包 / 交接包 / 工作包的小份记忆索引：这个活显式引用过的在前（接手的人先看上一个 agent
    /// 说自己依据的是哪一版），其次人的置顶项，再是跟这个活相关的，最后按更新时间补。
    /// 条数与摘要长度都有上限，没带完的给总数 —— 正文按需取。
    /// </summary>
    public async Task<MemoryIndexDto> ContextIndexAsync(
        Guid projectId,
        Guid? taskId = null,
        int maxEntries = ContextIndexMaxEntries,
        int maxChars = ContextIndexMaxChars,
        CancellationToken cancellationToken = default)
    {
        var query = db.MemoryEntries.AsNoTracking()
            .Where(e => e.ProjectId == projectId && e.Status == MemoryStatus.Active);
        var total = await query.CountAsync(cancellationToken);

        // 被引用的条目后来收起了、被取代了也照样列：标上现在的状态，旧任务才还原得了当时的依据
        var referenced = taskId is { } forTask
            ? await ReferencedItemsAsync(projectId, forTask, maxEntries, cancellationToken)
            : [];
        var taken = referenced.Select(item => item.Id).ToHashSet();

        var rest = await query
            .Where(e => !taken.Contains(e.Id))
            .OrderBy(e => e.Pinned ? 0 : taskId != null && e.RelatedTaskId == taskId ? 1 : 2)
            .ThenByDescending(e => e.UpdatedAt)
            .ThenBy(e => e.Id)
            .Take(maxEntries)
            .Select(e => new { e.Id, e.CurrentVersionId, e.Title, e.Summary, e.Kind, e.Scope, e.Pinned })
            .ToListAsync(cancellationToken);

        var items = new List<MemoryIndexItemDto>();
        var used = 0;
        // 引用过的不看摘要预算：它们是上一个 agent 声明出去的依据，挤掉哪一条都不对
        foreach (var item in referenced)
        {
            used += item.Summary.Length;
            items.Add(item);
        }

        foreach (var e in rest)
        {
            var summary = e.Summary ?? string.Empty;
            if (items.Count > 0 && (items.Count >= maxEntries || used + summary.Length > maxChars))
            {
                break;
            }

            used += summary.Length;
            items.Add(new MemoryIndexItemDto(
                e.Id, e.CurrentVersionId, e.Title, summary, e.Kind.ToString(), e.Scope, e.Pinned));
        }

        // agent 取包：索引里实际带走的项各记一笔，算在这个包是为哪个活取的头上（显式给了活就用它，
        // 不拿会话正持有的那个顶替 —— 无状态客户端不带会话，会话上那个也可能是别的活）
        var readFor = taskId is { } given && await db.Tasks.AsNoTracking()
            .AnyAsync(task => task.Id == given && task.ProjectId == projectId, cancellationToken)
            ? given
            : (Guid?)null;
        await RecordIndexReadsAsync(projectId, 0, items, item => (item.Id, item.VersionId), readFor);

        // 「还有没带上的」按实际带走的使用中条目数算：被引用的旧条目（已收起、已取代）也占 items 的一行，
        // 拿 items.Count 比的话，它会把一条没带上的使用中记忆遮住。
        var activeTaken = items.Count(item => item.CurrentStatus is null);
        return new MemoryIndexDto(items, total, total > activeTaken);
    }

    private async Task<List<MemoryIndexItemDto>> ReferencedItemsAsync(
        Guid projectId, Guid taskId, int take, CancellationToken cancellationToken)
    {
        var references = await LatestReferencesAsync(taskId, take, cancellationToken);
        if (references.Count == 0)
        {
            return [];
        }

        var ids = references.Select(reference => reference.EntryId).ToList();
        var entries = await db.MemoryEntries.AsNoTracking()
            .Where(e => e.ProjectId == projectId && ids.Contains(e.Id))
            .ToDictionaryAsync(e => e.Id, cancellationToken);
        return references
            .Where(reference => entries.ContainsKey(reference.EntryId))
            .Select(reference =>
            {
                var entry = entries[reference.EntryId];
                return new MemoryIndexItemDto(
                    entry.Id,
                    entry.CurrentVersionId,
                    entry.Title,
                    entry.Summary ?? string.Empty,
                    entry.Kind.ToString(),
                    entry.Scope,
                    entry.Pinned,
                    reference.VersionId,
                    entry.CurrentVersionId != reference.VersionId,
                    // 与读正文时的 currentStatus 同一个说法（中文）：两边各写各的，agent 就得分两套词
                    entry.Status == MemoryStatus.Active ? null : UiText.MemoryStatusLabel(entry.Status),
                    reference.Reason);
            })
            .ToList();
    }

    // ------------------------------------------------------------------
    // 内部
    // ------------------------------------------------------------------

    private sealed record NewContent(
        string Title, string Body, MemoryKind Kind, string Summary, string? Scope, string? Excerpt);

    private static NewContent ValidateNew(
        string? title, string? body, string? type, string? summary, string? scope, string? evidence)
    {
        var cleanTitle = title?.Trim() ?? string.Empty;
        if (cleanTitle.Length == 0)
        {
            throw new GuanfuException("记忆要有标题（一句话说清这条经验讲什么）。");
        }

        if (cleanTitle.Length > MemoryRules.TitleMaxLength)
        {
            throw new GuanfuException($"标题最多 {MemoryRules.TitleMaxLength} 个字符。");
        }

        var cleanBody = body?.Trim() ?? string.Empty;
        if (cleanBody.Length == 0)
        {
            throw new GuanfuException("记忆要有正文。");
        }

        if (cleanBody.Length > MemoryRules.BodyMaxLength)
        {
            throw new GuanfuException($"正文最多 {MemoryRules.BodyMaxLength} 个字符，太长的经验请拆成几条。");
        }

        var cleanSummary = string.IsNullOrWhiteSpace(summary) ? MemoryRules.FallbackSummary(cleanBody) : summary!.Trim();
        if (cleanSummary.Length > MemoryRules.SummaryMaxLength)
        {
            throw new GuanfuException($"摘要最多 {MemoryRules.SummaryMaxLength} 个字符。");
        }

        return new NewContent(
            cleanTitle, cleanBody, ParseKind(type, MemoryKind.Practice), cleanSummary,
            Clean(scope, MemoryRules.ScopeMaxLength, "适用范围"),
            Clean(evidence, MemoryRules.ExcerptMaxLength, "证据"));
    }

    private static MemoryKind ParseKind(string? type, MemoryKind fallback)
    {
        if (string.IsNullOrWhiteSpace(type))
        {
            return fallback;
        }

        return UiText.TryParseMemoryKind(type, out var kind)
            ? kind
            : throw new GuanfuException($"认不出的记忆类型「{type}」。可用：{UiText.MemoryKindNames()}。");
    }

    private static string? Clean(string? value, int maxLength, string what)
    {
        var clean = value?.Trim();
        if (string.IsNullOrEmpty(clean))
        {
            return null;
        }

        return clean.Length <= maxLength
            ? clean
            : throw new GuanfuException($"{what}最多 {maxLength} 个字符。");
    }

    /// <summary>
    /// 校验并归一化一份改动：给了的才校验，没给的不动。
    /// 摘要给空串表示「重新取正文第一行」，标题与正文不许清空。
    /// </summary>
    private static MemoryEditInput Normalize(MemoryEditInput? edit)
    {
        if (edit is null)
        {
            return new MemoryEditInput();
        }

        string? title = null;
        if (edit.Title is not null)
        {
            title = edit.Title.Trim();
            if (title.Length == 0)
            {
                throw new GuanfuException("标题不能清空。");
            }

            if (title.Length > MemoryRules.TitleMaxLength)
            {
                throw new GuanfuException($"标题最多 {MemoryRules.TitleMaxLength} 个字符。");
            }
        }

        string? body = null;
        if (edit.Body is not null)
        {
            body = edit.Body.Trim();
            if (body.Length == 0)
            {
                throw new GuanfuException("正文不能清空。");
            }

            if (body.Length > MemoryRules.BodyMaxLength)
            {
                throw new GuanfuException($"正文最多 {MemoryRules.BodyMaxLength} 个字符，太长的经验请拆成几条。");
            }
        }

        string? summary = null;
        if (edit.Summary is not null)
        {
            summary = edit.Summary.Trim();
            if (summary.Length > MemoryRules.SummaryMaxLength)
            {
                throw new GuanfuException($"摘要最多 {MemoryRules.SummaryMaxLength} 个字符。");
            }
        }

        return new MemoryEditInput(
            title, body, summary, edit.Kind,
            Clean(edit.Scope, MemoryRules.ScopeMaxLength, "适用范围"),
            Clean(edit.SourceExcerpt, MemoryRules.ExcerptMaxLength, "来源原文"));
    }

    /// <summary>
    /// 把改动写进条目。返回有没有实际变化。
    /// 摘要是从正文第一行取来的（人没另写）时，正文一改它跟着重算；人另写过的摘要不动。
    /// </summary>
    private static bool Apply(MemoryEntry entry, MemoryEditInput edit, out string? excerpt)
    {
        excerpt = edit.SourceExcerpt;
        var changed = false;

        if (edit.Title is not null && edit.Title != entry.Title)
        {
            entry.Title = edit.Title;
            changed = true;
        }

        var wasAutoSummary = entry.Summary == MemoryRules.FallbackSummary(entry.Body);
        var bodyChanged = edit.Body is not null && edit.Body != entry.Body;
        if (bodyChanged)
        {
            entry.Body = edit.Body!;
            changed = true;
        }

        string? summary = entry.Summary;
        if (edit.Summary is not null)
        {
            summary = edit.Summary.Length == 0 ? MemoryRules.FallbackSummary(entry.Body) : edit.Summary;
        }
        else if (bodyChanged && wasAutoSummary)
        {
            summary = MemoryRules.FallbackSummary(entry.Body);
        }

        if (summary != entry.Summary)
        {
            entry.Summary = summary;
            changed = true;
        }

        if (edit.Kind is { } kind && kind != entry.Kind)
        {
            entry.Kind = kind;
            changed = true;
        }

        if (edit.Scope is not null && edit.Scope != entry.Scope)
        {
            entry.Scope = edit.Scope;
            changed = true;
        }

        return changed;
    }

    private static string? Clip(string? note) =>
        string.IsNullOrWhiteSpace(note) ? null
            : note.Length <= MemoryRules.NoteMaxLength ? note : note[..MemoryRules.NoteMaxLength];

    /// <summary>版本号从库里重读：电路级 DbContext 里实体读过一次就一直在跟踪里，拿旧值算会出重号。</summary>
    private async Task<int> NextVersionNumberAsync(Guid entryId, CancellationToken cancellationToken)
    {
        var last = await db.MemoryVersions.AsNoTracking().Where(v => v.EntryId == entryId)
            .MaxAsync(v => (int?)v.Number, cancellationToken);
        return last is { } number ? number + 1 : 1;
    }

    private void AddVersion(
        MemoryEntry entry, int number, string author, string? confirmedBy, string? note, string? excerpt, DateTimeOffset now)
    {
        var version = new MemoryVersion
        {
            EntryId = entry.Id,
            ProjectId = entry.ProjectId,
            Number = number,
            ParentVersionId = entry.CurrentVersionId == Guid.Empty ? null : entry.CurrentVersionId,
            Title = entry.Title,
            Summary = entry.Summary,
            Body = entry.Body,
            Kind = entry.Kind,
            Scope = entry.Scope,
            Status = entry.Status,
            SupersededById = entry.SupersededById,
            Pinned = entry.Pinned,
            SourceExcerpt = excerpt,
            Author = author,
            ConfirmedBy = confirmedBy,
            SourceTime = now,
            CreatedAt = now,
            ContentHash = MemoryRules.Hash(entry.Body),
            Note = note
        };

        db.MemoryVersions.Add(version);
        entry.CurrentVersionId = version.Id;
        entry.Author = author;
        entry.ConfirmedBy = confirmedBy;
    }

    /// <summary>条目由人改了状态：造一版、记一笔流水、落库。版本号从库里重读。</summary>
    /// <summary>
    /// 条目收起 / 被取代时，把它身上还等着的候选一并收掉 —— 它们是跟旧版比的，条目恢复之后该提的会重新提。
    /// 不记到出处的「忽略过」上：收起不是在否定来源的那一版内容。
    /// </summary>
    private async Task DropPendingCandidatesAsync(Guid entryId, string actor, string reason, CancellationToken cancellationToken)
    {
        var waiting = await db.MemoryCandidates
            .Where(candidate => candidate.EntryId == entryId && candidate.Status == MemoryCandidateStatus.Pending)
            .ToListAsync(cancellationToken);
        var now = clock.UtcNow;
        foreach (var candidate in waiting)
        {
            candidate.Status = MemoryCandidateStatus.Ignored;
            candidate.DecidedBy = actor;
            candidate.DecidedAt = now;
            candidate.Reason = reason;
        }
    }

    private async Task<MemoryEntryDto> CommitAsync(
        MemoryEntry entry,
        string actor,
        string eventType,
        string? note,
        string? excerpt,
        TaskEventSource source,
        CancellationToken cancellationToken)
    {
        var previousVersionId = entry.CurrentVersionId;
        await CommitVersionAsync(entry, actor, actor, note, excerpt, clock.UtcNow, cancellationToken);
        AddTaskEvent(entry.RelatedTaskId, eventType, entry, actor, note, source);
        await SaveHumanWriteAsync(entry, previousVersionId, cancellationToken);
        return await ToDtoAsync(entry, cancellationToken);
    }

    private async Task CommitVersionAsync(
        MemoryEntry entry, string author, string confirmedBy, string? note, string? excerpt, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // 这次没给来源原文：沿用当前那一版的。人的纠正不盖掉它，只改状态（收起、恢复、确认）也不该把出处清空。
        excerpt ??= await CurrentExcerptAsync(entry, cancellationToken);
        AddVersion(entry, await NextVersionNumberAsync(entry.Id, cancellationToken), author, confirmedBy,
            Clip(note), excerpt, now);
        entry.UpdatedAt = now;
    }

    private async Task<string?> CurrentExcerptAsync(MemoryEntry entry, CancellationToken cancellationToken)
    {
        if (entry.CurrentVersionId == Guid.Empty)
        {
            return null;
        }

        return await db.MemoryVersions.AsNoTracking()
            .Where(version => version.Id == entry.CurrentVersionId)
            .Select(version => version.SourceExcerpt)
            .SingleOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// 人的裁决写下去。两个请求同时改同一条时，唯一索引（条目 + 版本号）会拦下后进来的那个 ——
    /// 那不是 500：重读一遍，把「这条在你查看之后被改过了」说给调用方，别让人的操作无声无息地丢掉。
    /// </summary>
    private async Task SaveHumanWriteAsync(MemoryEntry entry, Guid previousVersionId, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            db.ClearTracking();
            var current = await db.MemoryEntries.AsNoTracking()
                .Where(item => item.Id == entry.Id)
                .Select(item => (Guid?)item.CurrentVersionId)
                .SingleOrDefaultAsync(CancellationToken.None);
            throw new GuanfuException(current is null || current == previousVersionId
                ? "这条记忆没存上（有人同时在改它），请刷新后重试。"
                : "这条记忆在你查看之后被改过了：请刷新，看过当前版本再提交。");
        }
    }

    private void AddTaskEvent(
        Guid? taskId, string eventType, MemoryEntry entry, string actor, string? note, TaskEventSource source,
        Guid? candidateId = null, bool? accepted = null)
    {
        if (taskId is not Guid id)
        {
            // 没关联任务的记忆没有流水可记：谁、何时、为什么由版本自己带着。
            return;
        }

        db.StatusEvents.Add(new StatusEvent
        {
            TaskId = id,
            Source = source,
            Actor = actor,
            EventType = eventType,
            Note = $"记忆「{entry.Title}」：{note}",
            // 字段都摆在第一层：消费方按 EventType 认出是哪一种，再按字段取，不用再往里钻。
            Payload = GuanfuJson.Serialize(new
            {
                memoryId = entry.Id,
                entry.Title,
                entry.Status,
                versionId = entry.CurrentVersionId,
                note,
                candidateId,
                accepted
            }),
            CreatedAt = clock.UtcNow
        });
    }

    private async Task<MemoryEntry?> FindByProposalAsync(Guid projectId, string hash, CancellationToken cancellationToken) =>
        await db.MemoryEntries.AsNoTracking()
            .SingleOrDefaultAsync(e => e.ProjectId == projectId && e.ProposalHash == hash, cancellationToken);

    private async Task<MemoryEntry> RequireEntryAsync(Guid entryId, CancellationToken cancellationToken) =>
        await db.MemoryEntries.AsNoTracking().SingleOrDefaultAsync(e => e.Id == entryId, cancellationToken)
            ?? throw new NotFoundException("记忆", entryId);

    private async Task<MemoryEntry> LoadForWriteAsync(Guid entryId, CancellationToken cancellationToken)
    {
        var entry = await db.MemoryEntries.SingleOrDefaultAsync(e => e.Id == entryId, cancellationToken)
            ?? throw new NotFoundException("记忆", entryId);
        await RequireOpenProjectAsync(entry.ProjectId, cancellationToken);
        return entry;
    }

    private async Task<Project> RequireOpenProjectAsync(Guid projectId, CancellationToken cancellationToken)
    {
        var project = await db.Projects.AsNoTracking().SingleOrDefaultAsync(p => p.Id == projectId, cancellationToken)
                      ?? throw new NotFoundException("项目", projectId);

        // 归档的项目照常读得到，但不再往里写 —— 与建任务、挂文档同一个口径。
        return project.IsArchived
            ? throw new GuanfuException("这个项目已归档：记忆照常读得到，但不再往里写。要写请先恢复项目。")
            : project;
    }

    private static void ExpectVersion(MemoryEntry entry, Guid? expectedVersionId)
    {
        if (expectedVersionId is Guid expected && expected != entry.CurrentVersionId)
        {
            throw new GuanfuException("这条记忆在你查看之后被改过了。刷新后比较一下再决定。");
        }
    }

    /// <summary>关联的任务得真在、且在同一个项目里。</summary>
    private async Task<Guid?> ResolveRelatedTaskAsync(Guid projectId, Guid? taskId, CancellationToken cancellationToken)
    {
        if (taskId is not { } id)
        {
            return null;
        }

        return await db.Tasks.AsNoTracking().VisibleTo(member?.Current).AnyAsync(t => t.Id == id && t.ProjectId == projectId, cancellationToken)
            ? id
            : throw new GuanfuException("关联的任务不在当前项目里（或者你看不到它）。");
    }

    /// <summary>裁决只由人做（有成员时只有管理员）。返回记到账上的名字。</summary>
    private string Human(string? who)
    {
        if (member?.Current is { IsAdmin: false })
        {
            throw new GuanfuException("只有管理员可以裁决项目记忆。");
        }

        if (!string.IsNullOrWhiteSpace(who))
        {
            return who.Trim();
        }

        var current = member?.Current;
        return current is null ? "human" : string.IsNullOrWhiteSpace(current.DisplayName) ? current.UserName : current.DisplayName;
    }

    /// <summary>这次算在谁头上：凭证说了算 → 调用方自报 → 会话 / 请求头里的 agent。</summary>
    private string? ResolveActor(string? reported) => LedgerActor.Resolve(agentSessions, reported);

    private async Task<Dictionary<Guid, (string? Key, string Title)>> LoadRelatedTasksAsync(
        IEnumerable<Guid?> ids, CancellationToken cancellationToken)
    {
        var wanted = ids.Where(id => id is not null).Select(id => id!.Value).Distinct().ToList();
        if (wanted.Count == 0)
        {
            return new Dictionary<Guid, (string?, string)>();
        }

        // 关联任务照可见性走：看不到那个任务，就不给出它的编号与标题。
        var rows = await db.Tasks.AsNoTracking().VisibleTo(member?.Current)
            .Where(t => wanted.Contains(t.Id))
            .Select(t => new { t.Id, t.Key, t.Title })
            .ToListAsync(cancellationToken);

        return rows.ToDictionary(r => r.Id, r => (r.Key, r.Title));
    }

    private async Task<MemoryEntryDto> ToDtoAsync(MemoryEntry entry, CancellationToken cancellationToken) =>
        (await ToDtosAsync([entry], cancellationToken))[0];

    private async Task<MemoryCandidateDto> ToDtoAsync(
        MemoryCandidate candidate, MemoryEntry entry, CancellationToken cancellationToken) =>
        ToDto(candidate, entry, await LoadRelatedTasksAsync([candidate.RelatedTaskId], cancellationToken),
            await CandidateSourcesAsync([candidate], cancellationToken));

    private async Task<List<MemoryEntryDto>> ToDtosAsync(
        IReadOnlyList<MemoryEntry> entries, CancellationToken cancellationToken)
    {
        if (entries.Count == 0)
        {
            return [];
        }

        var tasks = await LoadRelatedTasksAsync(entries.Select(e => e.RelatedTaskId), cancellationToken);

        var supersederIds = entries.Select(e => e.SupersededById).Where(id => id is not null).Select(id => id!.Value).Distinct().ToList();
        var titles = supersederIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.MemoryEntries.AsNoTracking()
                .Where(e => supersederIds.Contains(e.Id))
                .ToDictionaryAsync(e => e.Id, e => e.Title, cancellationToken);

        var versionIds = entries.Select(e => e.CurrentVersionId).Distinct().ToList();
        var numbers = await db.MemoryVersions.AsNoTracking()
            .Where(v => versionIds.Contains(v.Id))
            .ToDictionaryAsync(v => v.Id, v => v.Number, cancellationToken);

        return entries.Select(e => ToDto(e, tasks, titles, numbers)).ToList();
    }

    private static MemoryEntryDto ToDto(
        MemoryEntry entry,
        Dictionary<Guid, (string? Key, string Title)> tasks,
        Dictionary<Guid, string> supersederTitles,
        Dictionary<Guid, int> numbers)
    {
        var task = entry.RelatedTaskId is { } related && tasks.TryGetValue(related, out var found) ? found : (null, null);

        return new MemoryEntryDto(
            entry.Id,
            entry.ProjectId,
            entry.Title,
            entry.Summary ?? string.Empty,
            entry.Kind.ToString(),
            entry.Scope,
            entry.Status.ToString(),
            entry.SupersededById,
            entry.SupersededById is { } superseder && supersederTitles.TryGetValue(superseder, out var supersederTitle)
                ? supersederTitle
                : null,
            entry.RelatedTaskId,
            task.Key,
            task.Title,
            entry.Pinned,
            entry.CurrentVersionId,
            numbers.TryGetValue(entry.CurrentVersionId, out var number) ? number : 0,
            entry.Origin,
            // 这一列是后加的：补列之前就在库里的条目，最早提交的人取最近一版的作者顶上
            string.IsNullOrEmpty(entry.OriginAuthor) ? entry.Author : entry.OriginAuthor,
            entry.Author,
            entry.ConfirmedBy,
            entry.CreatedAt,
            entry.UpdatedAt);
    }

    private static MemoryVersionDto ToVersionDto(MemoryVersion version, bool withBody = false) => new(
        version.Id,
        version.Number,
        version.ParentVersionId,
        version.Title,
        version.Summary,
        withBody ? version.Body : null,
        version.Kind.ToString(),
        version.Scope,
        version.Status.ToString(),
        version.SupersededById,
        version.Pinned,
        version.SourceExcerpt,
        version.Author,
        version.ConfirmedBy,
        version.SourceTime,
        version.CreatedAt,
        version.ContentHash,
        version.Note,
        version.OtherParentVersionId);

    private static MemoryCandidateDto ToDto(
        MemoryCandidate candidate,
        MemoryEntry entry,
        Dictionary<Guid, (string? Key, string Title)> tasks,
        Dictionary<Guid, (string File, string Fragment)> links)
    {
        var task = candidate.RelatedTaskId is { } related && tasks.TryGetValue(related, out var found) ? found : (null, null);

        return new MemoryCandidateDto(
            candidate.Id,
            candidate.ProjectId,
            candidate.EntryId,
            entry.Title,
            candidate.Kind.ToString(),
            candidate.BaseVersionId,
            candidate.Title,
            candidate.Summary,
            candidate.Body,
            candidate.ProposedKind?.ToString(),
            candidate.Scope,
            candidate.SourceExcerpt,
            candidate.RelatedTaskId,
            task.Key,
            task.Title,
            candidate.SubmittedBy,
            candidate.Status.ToString(),
            candidate.DecidedBy,
            candidate.DecidedAt,
            candidate.Reason,
            candidate.CreatedAt,
            candidate.BaseVersionId != entry.CurrentVersionId,
            candidate.SourceLinkId is { } linkId && links.TryGetValue(linkId, out var link) ? link.File : null,
            candidate.SourceLinkId is { } sourceLinkId && links.TryGetValue(sourceLinkId, out var source) ? source.Fragment : null);
    }
}

/// <summary>
/// 正文续读的游标：钉着条目、版本与下一段的位置。
/// 不加密也不签名 —— 每次用都重新按 id 查库、重新校验归属，位置也被夹在正文范围内。
/// </summary>
public static class MemoryCursor
{
    private const string Prefix = "m1";

    public static string Encode(Guid entryId, Guid versionId, int offset) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Prefix}.{entryId:N}.{versionId:N}.{offset}"))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    public static bool TryDecode(string? cursor, out Guid entryId, out Guid versionId, out int offset)
    {
        (entryId, versionId, offset) = (Guid.Empty, Guid.Empty, 0);
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return false;
        }

        try
        {
            var padded = cursor.Trim().Replace('-', '+').Replace('_', '/');
            padded += new string('=', (4 - padded.Length % 4) % 4);

            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(padded)).Split('.');
            return parts.Length == 4 && parts[0] == Prefix
                   && Guid.TryParseExact(parts[1], "N", out entryId)
                   && Guid.TryParseExact(parts[2], "N", out versionId)
                   && int.TryParse(parts[3], out offset)
                   && offset >= 0;
        }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
        {
            return false;
        }
    }
}
