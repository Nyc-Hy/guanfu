using System.Data.Common;
using Guanfu.Application.Contracts;
using Guanfu.Domain;
using Microsoft.EntityFrameworkCore;

namespace Guanfu.Application.Services;

/// <summary>
/// 记忆的「观测」这一半：读取记录、任务的显式引用、文字相近但结论不同的提示。
///
/// 读取记录只说观复自己说得清的事 —— 某次成功的响应里带出去了哪一项、哪一段。
/// 客户端收没收到、模型用没用，服务端认定不了，所以这里没有「已采纳」这种结论。
/// 两个 agent 意见相反时两条都留着，由人比较：观复不替人判哪条对。
/// </summary>
public sealed partial class MemoryService
{
    /// <summary>详情里最多摆多少条读取记录。</summary>
    public const int ReadHistoryLimit = 50;

    /// <summary>一条记忆最多提示跟几条比较。</summary>
    public const int ConflictHintLimit = 5;

    /// <summary>认不出是谁读的时候，界面上写这句（不是「人」也不是「agent」）。</summary>
    public const string UnidentifiedCaller = "未识别的调用方";

    public const string SameTitleBasis = "同名不同结论";
    public const string SimilarTextBasis = "文字相近";

    // ------------------------------------------------------------------
    // 读取记录
    // ------------------------------------------------------------------

    /// <summary>
    /// 这条记忆最近的读取记录。只展示调用方看得见的活的明细 —— 看不见的活整条不露；
    /// 不挂在活上的读取谁都列得出，但别人的身份不露（只有本人看得到是自己那一条）。
    /// 界面与 REST 的读不记（见 <see cref="ICurrentToolCall"/>）。
    /// </summary>
    public async Task<IReadOnlyList<MemoryReadRecordDto>> ListReadsAsync(
        Guid entryId,
        int limit = ReadHistoryLimit,
        CancellationToken cancellationToken = default)
    {
        await RequireEntryAsync(entryId, cancellationToken);
        var viewer = member?.Current;
        var visibleTasks = db.Tasks.AsNoTracking().VisibleTo(viewer);

        var rows = await db.MemoryReadRecords.AsNoTracking()
            .Where(r => r.EntryId == entryId && (r.TaskId == null || visibleTasks.Any(t => t.Id == r.TaskId)))
            .OrderByDescending(r => r.At)
            .ThenByDescending(r => r.Id)
            .Take(Math.Clamp(limit, 1, ReadHistoryLimit))
            .ToListAsync(cancellationToken);

        var tasks = await LoadRelatedTasksAsync(rows.Select(row => row.TaskId), cancellationToken);
        return rows.Select(row =>
        {
            var task = row.TaskId is { } related && tasks.TryGetValue(related, out var found) ? found : (null, null);

            // 挂在看得见的活上的，身份跟着活一起可见；不挂在活上的，只给本人看
            var showCaller = row.TaskId is not null || viewer is null || viewer.IsAdmin
                             || row.MemberId is not null && row.MemberId == viewer.MemberId;
            return new MemoryReadRecordDto(
                row.Id,
                row.EntryId,
                row.VersionId,
                row.Version,
                row.TaskId,
                task.Key,
                task.Title,
                row.Form.ToString(),
                row.Outcome.ToString(),
                row.Tool,
                showCaller ? row.CallerName ?? row.AgentId : null,
                showCaller ? row.AgentId : null,
                row.Offset,
                row.Chars,
                row.At);
        }).ToList();
    }

    /// <summary>过了保留期的读取明细清掉。引用不清理 —— 它是旧任务还原当时依据的那条线。</summary>
    public async Task<int> CleanupReadsAsync(DateTimeOffset before, CancellationToken cancellationToken = default) =>
        await db.MemoryReadRecords.Where(row => row.At < before).ExecuteDeleteAsync(cancellationToken);

    /// <summary>
    /// 这次读取算在谁、哪个活头上。身份的口径与账本一致（<see cref="LedgerActor"/>）：凭证说了算 → 自报 → 请求头；
    /// 都没有就是「未识别的调用方」。不是从工具来的调用（界面、REST）返回 null，不记。
    /// </summary>
    private async Task<MemoryReadRecord?> ReaderAsync(CancellationToken cancellationToken)
    {
        if (toolCall?.ToolName is not { } tool)
        {
            return null;
        }

        var credential = agentSessions?.CurrentCredential;
        var session = agentSessions is null ? null : await agentSessions.CurrentAsync(cancellationToken);
        var scope = member?.Current;
        // agent 是谁：agent 凭证说了算；成员 / owner 凭证下，头是自报的、会话是自己绑的（规矩 54 —— owner 在跑他的 agent）
        var agentId = LedgerActor.Resolve(agentSessions, null) ?? session?.AgentId;

        // 背后的人：只有真正的成员凭证才算。单人形态下本机免钥匙的那个身份（local）不是「某个人」，
        // 不能拿它当调用方 —— 否则每个 agent 的读取都记成本人读的。
        var person = credential?.Kind == CredentialKind.Member && credential.MemberId is not null
            ? credential.MemberName ?? credential.Subject
            : null;
        var caller = credential?.Kind == CredentialKind.Agent
            ? credential.MemberName is { } owner ? $"{credential.Subject}（{owner}）" : credential.Subject
            : agentId is not null && person is not null
                ? $"{agentId}（{person}）"
                : agentId ?? person;

        return new MemoryReadRecord
        {
            Tool = tool,
            TaskId = session?.TaskId,
            AgentId = agentId,
            SessionId = session?.Id,
            MemberId = credential?.MemberId ?? scope?.MemberId,
            CallerName = string.IsNullOrWhiteSpace(caller) ? null : caller.Trim(),
        };
    }

    /// <summary>
    /// 记一笔：这次带出去了哪几项 / 哪一段。记账是尽力而为 —— 读已经成了，不能因为记账再把它弄失败。
    /// 不吃调用方的 token：读成之后调用方断开，这一笔照样要落下。
    /// </summary>
    private async Task RecordReadsAsync(
        Guid projectId,
        MemoryReadForm form,
        MemoryReadOutcome outcome,
        int offset,
        IReadOnlyList<(Guid EntryId, Guid VersionId)> items,
        int chars = 0,
        Guid? forTask = null)
    {
        if (items.Count == 0)
        {
            return;
        }

        try
        {
            var reader = await ReaderAsync(CancellationToken.None);
            if (reader is null)
            {
                return;
            }

            var versionIds = items.Select(item => item.VersionId).Distinct().ToList();
            var numbers = await db.MemoryVersions.AsNoTracking()
                .Where(version => versionIds.Contains(version.Id))
                .ToDictionaryAsync(version => version.Id, version => version.Number, CancellationToken.None);
            var at = clock.UtcNow;
            foreach (var item in items)
            {
                if (!numbers.TryGetValue(item.VersionId, out var number))
                {
                    continue;
                }

                db.MemoryReadRecords.Add(new MemoryReadRecord
                {
                    ProjectId = projectId,
                    EntryId = item.EntryId,
                    VersionId = item.VersionId,
                    Version = number,
                    // 这次读取明确是为哪个活取的，就记那个；没说才是会话正持有的活
                    TaskId = forTask ?? reader.TaskId,
                    Form = form,
                    Outcome = outcome,
                    Tool = reader.Tool,
                    AgentId = reader.AgentId,
                    SessionId = reader.SessionId,
                    MemberId = reader.MemberId,
                    CallerName = reader.CallerName,
                    Offset = offset,
                    Chars = chars,
                    At = at,
                });
            }

            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or DbUpdateException or DbException)
        {
            // 记不下就算了：读取本身不受影响
        }
    }

    /// <summary>清单与索引只记这一页里实际返回的项。<paramref name="forTask"/>：这次读取明确为哪个活取的。</summary>
    private Task RecordIndexReadsAsync<TItem>(
        Guid projectId, int offset, IReadOnlyList<TItem> items, Func<TItem, (Guid EntryId, Guid VersionId)> pick, Guid? forTask = null) =>
        RecordReadsAsync(
            projectId, MemoryReadForm.Index, MemoryReadOutcome.Returned, offset,
            items.Select(pick).Where(item => item.VersionId != Guid.Empty).ToList(), 0, forTask);

    /// <summary>
    /// 没读成也要留痕（失败 / 中途断开）：读不到正文，就记条目当前的那一版、零个字。
    /// 指定的版本不属于这条、条目本身就不在 —— 无从记起，不记。
    /// </summary>
    private async Task RecordFailedReadAsync(Guid entryId, Guid? versionId, MemoryReadOutcome outcome, int offset)
    {
        try
        {
            var entry = await db.MemoryEntries.AsNoTracking()
                .Select(e => new { e.Id, e.ProjectId, e.CurrentVersionId })
                .FirstOrDefaultAsync(e => e.Id == entryId, CancellationToken.None);
            if (entry is null)
            {
                return;
            }

            var wanted = versionId ?? entry.CurrentVersionId;
            var number = await db.MemoryVersions.AsNoTracking()
                .Where(version => version.Id == wanted && version.EntryId == entryId)
                .Select(version => (int?)version.Number)
                .SingleOrDefaultAsync(CancellationToken.None);
            if (number is not { } versionNumber)
            {
                return;
            }

            var reader = await ReaderAsync(CancellationToken.None);
            if (reader is null)
            {
                return;
            }

            db.MemoryReadRecords.Add(new MemoryReadRecord
            {
                ProjectId = entry.ProjectId,
                EntryId = entry.Id,
                VersionId = wanted,
                Version = versionNumber,
                TaskId = reader.TaskId,
                Form = MemoryReadForm.Body,
                Outcome = outcome,
                Tool = reader.Tool,
                AgentId = reader.AgentId,
                SessionId = reader.SessionId,
                MemberId = reader.MemberId,
                CallerName = reader.CallerName,
                Offset = offset,
                At = clock.UtcNow,
            });
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or DbUpdateException or DbException)
        {
            // 读已经失败了，不能再因为记账抛出别的错盖住真正的原因
        }
    }

    // ------------------------------------------------------------------
    // 任务的显式引用
    // ------------------------------------------------------------------

    /// <summary>
    /// 这个活引用了一条记忆的某个版本，附一句理由 —— 交接、任务记录里主动留下的依据。
    /// 同一方对同一个活、同一条、同一版只记一次（重试、重报不会攒出一串一样的）。
    /// 引用哪一版都行：条目后来改了、收起了，引用还在，旧任务仍能还原当时的依据。
    /// </summary>
    public async Task<MemoryReferenceDto> ReferenceAsync(
        Guid taskId,
        Guid entryId,
        Guid? versionId = null,
        string? reason = null,
        string? by = null,
        TaskEventSource source = TaskEventSource.Agent,
        CancellationToken cancellationToken = default)
    {
        var task = await db.Tasks.AsNoTracking()
            .Select(t => new { t.Id, t.ProjectId })
            .SingleOrDefaultAsync(t => t.Id == taskId, cancellationToken)
            ?? throw new NotFoundException("任务", taskId);
        await RequireOpenProjectAsync(task.ProjectId, cancellationToken);

        var entry = await db.MemoryEntries.AsNoTracking()
            .SingleOrDefaultAsync(e => e.Id == entryId, cancellationToken)
            ?? throw new NotFoundException("记忆", entryId);
        if (entry.ProjectId != task.ProjectId)
        {
            throw new GuanfuException("任务引用的记忆必须是同一个项目里的。");
        }

        var version = await db.MemoryVersions.AsNoTracking()
            .SingleOrDefaultAsync(v => v.EntryId == entryId && v.Id == (versionId ?? entry.CurrentVersionId), cancellationToken)
            ?? throw new NotFoundException("记忆版本", versionId ?? entry.CurrentVersionId);

        var actor = source == TaskEventSource.Human ? Human(by) : LedgerActor.Resolve(agentSessions, by) ?? UnidentifiedCaller;
        var existing = await db.MemoryReferences.AsNoTracking()
            .SingleOrDefaultAsync(r => r.TaskId == taskId && r.EntryId == entryId && r.VersionId == version.Id && r.By == actor, cancellationToken);
        if (existing is not null)
        {
            return await ReferenceDtoAsync(existing, entry.Title, version.Number, entry.CurrentVersionId, cancellationToken);
        }

        var reference = new MemoryReference
        {
            ProjectId = task.ProjectId,
            TaskId = taskId,
            EntryId = entryId,
            VersionId = version.Id,
            Reason = Clean(reason, MemoryRules.NoteMaxLength, "引用理由"),
            By = actor,
            SessionId = source == TaskEventSource.Agent && agentSessions is not null
                ? (await agentSessions.CurrentAsync(cancellationToken))?.Id
                : null,
            CreatedAt = clock.UtcNow,
        };
        db.MemoryReferences.Add(reference);

        // 引用记在这个活的流水里：谁、哪一版、为什么 —— 事后翻账本就知道当时的依据是什么
        db.StatusEvents.Add(new StatusEvent
        {
            TaskId = taskId,
            Source = source,
            Actor = actor,
            EventType = TaskEventTypes.MemoryReferenced,
            Note = $"记忆「{entry.Title}」：引用了第 {version.Number} 版",
            Payload = GuanfuJson.Serialize(new
            {
                memoryId = entry.Id,
                entry.Title,
                entry.Status,
                versionId = version.Id,
                version = version.Number,
                referenceId = reference.Id,
                reason = reference.Reason
            }),
            CreatedAt = reference.CreatedAt
        });

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // 两个请求同时引用同一版：唯一索引拦下了后进来的那个 —— 那条已经有人记下了，返回它
            db.ClearTracking();
            var raced = await db.MemoryReferences.AsNoTracking()
                .SingleOrDefaultAsync(r => r.TaskId == taskId && r.EntryId == entryId && r.VersionId == version.Id && r.By == actor, cancellationToken);
            if (raced is null)
            {
                throw new GuanfuException("这条引用没存上，请重试。");
            }

            return await ReferenceDtoAsync(raced, entry.Title, version.Number, entry.CurrentVersionId, cancellationToken);
        }

        return await ReferenceDtoAsync(reference, entry.Title, version.Number, entry.CurrentVersionId, cancellationToken);
    }

    /// <summary>引用错了由人撤掉（agent 撤不了 —— 引用是声明出去的依据，收回来得有人点头）。</summary>
    public async Task<MemoryReferenceDto> UnreferenceAsync(
        Guid referenceId,
        string? who = null,
        CancellationToken cancellationToken = default)
    {
        var actor = Human(who);
        var reference = await db.MemoryReferences.SingleOrDefaultAsync(r => r.Id == referenceId, cancellationToken)
            ?? throw new NotFoundException("记忆引用", referenceId);
        var entry = await db.MemoryEntries.AsNoTracking()
            .Select(e => new { e.Id, e.Title })
            .SingleOrDefaultAsync(e => e.Id == reference.EntryId, cancellationToken);

        var dto = await ReferenceDtoAsync(reference, entry?.Title ?? string.Empty, 0, null, cancellationToken);
        db.MemoryReferences.Remove(reference);
        if (entry is not null)
        {
            db.StatusEvents.Add(new StatusEvent
            {
                TaskId = reference.TaskId,
                Source = TaskEventSource.Human,
                Actor = actor,
                EventType = TaskEventTypes.MemoryUnreferenced,
                Note = $"记忆「{entry.Title}」：撤掉了对第 {dto.Version} 版的引用",
                Payload = GuanfuJson.Serialize(new { memoryId = entry.Id, entry.Title, versionId = reference.VersionId, referenceId = reference.Id }),
                CreatedAt = clock.UtcNow
            });
        }

        await db.SaveChangesAsync(cancellationToken);
        return dto;
    }

    /// <summary>引用清单：按任务或按记忆筛。只列调用方看得见的活的 —— 看不见的活连「引用过」也不露。</summary>
    public async Task<IReadOnlyList<MemoryReferenceDto>> ListReferencesAsync(
        Guid? taskId = null,
        Guid? entryId = null,
        CancellationToken cancellationToken = default)
    {
        var visibleTasks = db.Tasks.AsNoTracking().VisibleTo(member?.Current);
        var query = from reference in db.MemoryReferences.AsNoTracking()
                    join task in visibleTasks on reference.TaskId equals task.Id
                    select reference;
        if (taskId is { } ofTask)
        {
            query = query.Where(reference => reference.TaskId == ofTask);
        }

        if (entryId is { } ofEntry)
        {
            query = query.Where(reference => reference.EntryId == ofEntry);
        }

        var rows = await query.OrderByDescending(reference => reference.CreatedAt)
            .Take(MaxPageSize)
            .ToListAsync(cancellationToken);
        if (rows.Count == 0)
        {
            return [];
        }

        var tasks = await LoadRelatedTasksAsync(rows.Select(row => (Guid?)row.TaskId), cancellationToken);
        var entries = await db.MemoryEntries.AsNoTracking()
            .Where(e => rows.Select(row => row.EntryId).Contains(e.Id))
            .ToDictionaryAsync(e => e.Id, cancellationToken);
        var numbers = await VersionNumbersAsync(
            rows.Select(row => row.VersionId).Concat(rows.Where(row => entries.ContainsKey(row.EntryId)).Select(row => entries[row.EntryId].CurrentVersionId)),
            cancellationToken);

        return rows.Select(row =>
        {
            var entry = entries.GetValueOrDefault(row.EntryId);
            var task = tasks.GetValueOrDefault(row.TaskId);
            return new MemoryReferenceDto(
                row.Id,
                row.ProjectId,
                row.TaskId,
                task.Key,
                task.Title,
                row.EntryId,
                entry?.Title ?? string.Empty,
                row.VersionId,
                numbers.GetValueOrDefault(row.VersionId),
                entry is not null && entry.CurrentVersionId == row.VersionId,
                row.Reason,
                row.By,
                row.CreatedAt);
        }).ToList();
    }

    /// <summary>
    /// 这个活显式引用过的记忆（同一条被引用过几版取最近的那一版，最近引用的在前）。
    /// 条目收起了、被取代了也照样给 —— 由调用方标上现在的状态。
    /// </summary>
    private async Task<List<MemoryReference>> LatestReferencesAsync(Guid taskId, int take, CancellationToken cancellationToken)
    {
        var references = await db.MemoryReferences.AsNoTracking()
            .Where(r => r.TaskId == taskId)
            .ToListAsync(cancellationToken);
        return references
            .GroupBy(reference => reference.EntryId)
            .Select(group => group.OrderByDescending(reference => reference.CreatedAt).ThenByDescending(reference => reference.Id).First())
            .OrderByDescending(reference => reference.CreatedAt)
            .ThenByDescending(reference => reference.Id)
            .Take(take)
            .ToList();
    }

    private async Task<MemoryReferenceDto> ReferenceDtoAsync(
        MemoryReference reference, string entryTitle, int version, Guid? currentVersionId, CancellationToken cancellationToken)
    {
        var task = await LoadRelatedTasksAsync([reference.TaskId], cancellationToken);
        return new MemoryReferenceDto(
            reference.Id,
            reference.ProjectId,
            reference.TaskId,
            task.GetValueOrDefault(reference.TaskId).Key,
            task.GetValueOrDefault(reference.TaskId).Title,
            reference.EntryId,
            entryTitle,
            reference.VersionId,
            version,
            currentVersionId == reference.VersionId,
            reference.Reason,
            reference.By,
            reference.CreatedAt);
    }

    private async Task<Dictionary<Guid, int>> VersionNumbersAsync(IEnumerable<Guid> versionIds, CancellationToken cancellationToken)
    {
        var wanted = versionIds.Distinct().ToList();
        if (wanted.Count == 0)
        {
            return [];
        }

        return await db.MemoryVersions.AsNoTracking()
            .Where(version => wanted.Contains(version.Id))
            .ToDictionaryAsync(version => version.Id, version => version.Number, cancellationToken);
    }

    // ------------------------------------------------------------------
    // 同名不同结论 / 文字相近
    // ------------------------------------------------------------------

    private sealed record ConflictRow(Guid Id, string Title, string Body, Guid VersionId, int Version, MemoryStatus Status, string Hash);

    /// <summary>
    /// 这几条里哪些跟项目里别的条目该比一比：标题相同而内容不同，或者文字相近。
    /// 只是提示 —— 两条都留着，由人判断是适用条件不同、有一条过时了、还是有一份写错了。
    /// 只跟使用中的、待确认的比；收起来的、被取代的不算「另一个说法」。
    /// </summary>
    public async Task<IReadOnlyList<MemoryConflictDto>> ConflictsAsync(
        Guid projectId,
        IReadOnlyCollection<Guid> entryIds,
        CancellationToken cancellationToken = default)
    {
        var wanted = entryIds.Distinct().ToHashSet();
        if (wanted.Count == 0)
        {
            return [];
        }

        var cap = MemoryRules.SimilarityMaxChars;

        // 先在条目上筛，再接版本、投影 —— 投影之后再按标识筛，EF 翻译不了。
        IQueryable<MemoryEntry> Entries() => db.MemoryEntries.AsNoTracking()
            .Where(entry => entry.ProjectId == projectId
                            && (entry.Status == MemoryStatus.Active || entry.Status == MemoryStatus.Pending));

        IQueryable<ConflictRow> RowsOf(IQueryable<MemoryEntry> entries) =>
            from entry in entries
            join version in db.MemoryVersions.AsNoTracking() on entry.CurrentVersionId equals version.Id
            select new ConflictRow(
                entry.Id, entry.Title,
                entry.Body.Length > cap ? entry.Body.Substring(0, cap) : entry.Body,
                entry.CurrentVersionId, version.Number, entry.Status, version.ContentHash);

        // 要比的那几条一定取全：它们若排在后面被上限截掉，「同名不同结论」就静默漏报了。
        var rows = new List<ConflictRow>();
        foreach (var chunk in wanted.Chunk(400))
        {
            var chunkIds = chunk.ToList();
            rows.AddRange(await RowsOf(Entries().Where(entry => chunkIds.Contains(entry.Id))).ToListAsync(cancellationToken));
        }

        // 其余的按标识稳定排序取一批：项目里条目很多时，漏的是「别的条目」，而且每次漏的是同一批。
        // 先取标识再按标识取行 —— 投影之后排序 EF 翻译不了。
        var have = rows.Select(row => row.Id).ToList();
        var otherIds = await Entries()
            .Where(entry => !have.Contains(entry.Id))
            .OrderBy(entry => entry.Id)
            .Select(entry => entry.Id)
            .Take(MaxPageSize * 20)
            .ToListAsync(cancellationToken);
        foreach (var chunk in otherIds.Chunk(400))
        {
            var chunkIds = chunk.ToList();
            rows.AddRange(await RowsOf(Entries().Where(entry => chunkIds.Contains(entry.Id))).ToListAsync(cancellationToken));
        }

        var conflicts = new List<MemoryConflictDto>();
        foreach (var row in rows.Where(row => wanted.Contains(row.Id)))
        {
            var title = MemoryRules.NormalizeTitle(row.Title);
            var found = 0;
            foreach (var other in rows)
            {
                if (other.Id == row.Id || other.Hash == row.Hash)
                {
                    // 同一份内容不算两种说法
                    continue;
                }

                string basis;
                if (MemoryRules.NormalizeTitle(other.Title) == title)
                {
                    basis = SameTitleBasis;
                }
                else
                {
                    // 长度差得远的相似不了：Dice 系数的上界是 2 × 短 ÷（短 + 长）
                    var shortest = Math.Min(row.Body.Length, other.Body.Length);
                    var longest = Math.Max(row.Body.Length, other.Body.Length);
                    if (longest == 0 || 2.0 * shortest / (shortest + longest) < MemoryRules.SimilarBodyThreshold
                                        || MemoryRules.TextSimilarity(row.Body, other.Body) < MemoryRules.SimilarBodyThreshold)
                    {
                        continue;
                    }

                    basis = SimilarTextBasis;
                }

                conflicts.Add(new MemoryConflictDto(
                    row.Id, other.Id, other.Title, other.Version, other.Status.ToString(), basis));
                if (++found >= ConflictHintLimit)
                {
                    break;
                }
            }
        }

        return conflicts;
    }
}
