using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Guanfu.Application.Contracts;
using Guanfu.Domain;

namespace Guanfu.Application.Services;

/// <summary>提供此参数时修改归属，里程碑 ID 为空表示移到未排期。</summary>
public sealed record TaskMilestoneChange(Guid? MilestoneId);

public interface ITaskService
{
    Task<TaskSummaryDto> CreateAsync(
        Guid projectId,
        string title,
        string? description = null,
        Guid? parentTaskId = null,
        Guid? milestoneId = null,
        TaskType type = TaskType.Requirement,
        string? key = null,
        CancellationToken cancellationToken = default,
        string? branch = null);

    /// <summary>
    /// 列任务。
    ///
    /// 末尾几个是可选筛选/分页参数（放在 CancellationToken 之后是为了不破坏
    /// 现有位置参数调用）。limit/offset 不给就是全量 ——
    /// 但列表端点应该都带上 limit，免得任务多了把 agent 的上下文撑爆。
    /// </summary>
    Task<IReadOnlyList<TaskSummaryDto>> ListAsync(
        Guid? projectId = null,
        TaskStatus? status = null,
        string? keyword = null,
        Guid? milestoneId = null,
        string? key = null,
        TaskType? type = null,
        CancellationToken cancellationToken = default,
        int? limit = null,
        int? offset = null,
        bool includeArchived = false,
        IReadOnlyList<Guid>? taskIds = null,
        bool unscheduledOnly = false);

    /// <summary>列任务的事件流水（新到旧）。账本得能单独查，不然只是写进去没人看。</summary>
    Task<IReadOnlyList<StatusEventDto>> ListEventsAsync(
        Guid id,
        int limit = 50,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 列任务的事件流水，**带总数与偏移**（新到旧）。
    ///
    /// 光给一段的话，agent 不知道自己拿到的是全部还是最新的一段，也翻不到最早的记录。
    /// </summary>
    Task<EventSliceDto> ListEventSliceAsync(
        Guid id,
        int limit = 50,
        int offset = 0,
        CancellationToken cancellationToken = default);

    Task<TaskHistoryPage<StatusEventDto>> ListEventPageAsync(Guid id, int pageIndex, int pageSize,
        string? eventType = null, TaskEventSource? source = null, string? keyword = null,
        CancellationToken cancellationToken = default);

    Task<TaskActivityOverviewDto> GetActivityOverviewAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>归档 / 取消归档。归档不是删除，流水和产物都留着。</summary>
    Task<TaskSummaryDto> SetArchivedAsync(Guid id, bool archived, CancellationToken cancellationToken = default);

    Task<TaskSummaryDto?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>改任务类型（需求/缺陷/优化）。编号保持不变 —— 编号已经被引用了，不能说变就变。</summary>
    Task<TaskSummaryDto> SetTypeAsync(Guid id, TaskType type, CancellationToken cancellationToken = default);

    /// <summary>
    /// 修改任务标题、描述、绑定分支或迭代归属。仅更新传入的字段：
    /// 标题不能为空；描述或分支传空表示清空。改了在流水里留一笔「改了什么」。
    /// <paramref name="actor"/> 记在流水上，留空时按当前调用方补（见 <c>ResolveActor</c>）。
    /// </summary>
    Task<TaskSummaryDto> UpdateDetailsAsync(
        Guid id,
        string? title = null,
        string? description = null,
        string? actor = null,
        TaskEventSource source = TaskEventSource.Human,
        CancellationToken cancellationToken = default,
        string? branch = null,
        TaskMilestoneChange? milestoneChange = null);


    /// <summary>
    /// 推进状态。<paramref name="actor"/> 记在流水上 ——
    /// 留空时按当前调用方补（带 agent 凭证时以凭证为准），见 <c>ResolveActor</c>。
    /// </summary>
    Task<TaskSummaryDto> ChangeStatusAsync(
        Guid id,
        TaskStatus to,
        string? note = null,
        TaskEventSource source = TaskEventSource.System,
        string? actor = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 领任务。agent 自己领，带租约。
    /// </summary>
    Task<ClaimOutcomeDto> ClaimAsync(
        Guid id,
        string agentId,
        int leaseMinutes = 30,
        CancellationToken cancellationToken = default,
        /// <summary>
        /// 领活时留的上下文（为什么接这个活 / 上一位留下的坑）——
        /// 下一个接手的人看得见。
        /// </summary>
        string? note = null);

    /// <summary>
    /// 放掉认领。agent 卡住了（分支不对、缺上下文、跑不动）就该交回去 ——
    /// 不放就只能等租约过期（默认 30 分钟），这期间别人也接不了。
    ///
    /// <paramref name="reason"/> 写清楚为什么交（下一个 agent 看得见）。
    /// </summary>
    /// <summary>
    /// 把活排进人工计划（顶到已排的最后一位）或移出去。
    ///
    /// 调度建议是建议，最终顺序是人的决定 —— 这一条就是人的那把钥匙。
    /// </summary>
    Task<TaskSummaryDto> SetPinnedAsync(
        Guid id,
        bool pinned,
        CancellationToken cancellationToken = default);

    Task ReleaseAsync(
        Guid id,
        string agentId,
        string? reason = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 回写开发计划。<paramref name="occurredAt"/> 是**实际发生时间** ——
    /// agent 离线干完了再补报时给「真的那会儿」，不给就是「现在」。
    /// </summary>
    Task<PlanDto> SetPlanAsync(
        Guid id,
        string? background,
        string? understanding,
        string? breakdown,
        string? acceptanceCriteria,
        string? risks,
        string? author,
        DateTimeOffset? occurredAt = null,
        CancellationToken cancellationToken = default);

    /// <summary>登记产物。<paramref name="occurredAt"/> 同上：实际发生时间（补报用）。</summary>
    Task<ArtifactDto> AddArtifactAsync(
        Guid id,
        ArtifactType type,
        string title,
        string? content = null,
        string? externalPath = null,
        string? commitSha = null,
        string? branch = null,
        string? author = null,
        DateTimeOffset? occurredAt = null,
        CancellationToken cancellationToken = default,
        TaskEventSource source = TaskEventSource.Agent,
        bool reviseByTitle = false);

    /// <summary>回写测试结果。<paramref name="occurredAt"/> 同上：实际发生时间（补报用）。</summary>
    Task<TestResultDto> ReportTestResultAsync(
        Guid id,
        int total,
        int passed,
        string? failures = null,
        double? coverage = null,
        string? author = null,
        DateTimeOffset? occurredAt = null,
        CancellationToken cancellationToken = default);

    /// <summary>写一条流水事件。<paramref name="occurredAt"/> 同上：实际发生时间（补报用）。</summary>
    Task<StatusEventDto> PostEventAsync(
        Guid id,
        string message,
        TaskEventSource source = TaskEventSource.System,
        string? actor = null,
        DateTimeOffset? occurredAt = null,
        CancellationToken cancellationToken = default);

    Task<TaskContextDto> GetContextAsync(
        Guid id,
        int eventLimit = 20,
        CancellationToken cancellationToken = default,
        bool includeActivityDetails = true,
        bool excludeContent = false,
        int artifactOffset = 0,
        int? artifactLimit = null);

    /// <summary>
    /// 设置分派信息：负责人、优先级、截止日、权重。
    /// 传 null 的字段表示不动（不是清空 —— 清空要走显式的 null 值）。
    /// </summary>
    Task<TaskSummaryDto> SetAssignmentAsync(
        Guid id,
        string? assignee = null,
        TaskPriority? priority = null,
        DateTimeOffset? dueAt = null,
        double? weight = null,
        CancellationToken cancellationToken = default,
        /// <summary>
        /// 负责人是哪个成员（可见性按它算）。
        /// </summary>
        Guid? assigneeMemberId = null,
        /// <summary>
        /// 取消归属（放回「未分派」）。
        ///
        /// null 的 assigneeMemberId 表示「不动这个字段」，所以「清空」要显式说。
        /// </summary>
        bool clearAssigneeMember = false);

    /// <summary>
    /// 认领一个**还没分派**的活（人也能认领，不只是 agent）。
    ///
    /// 「未分配的任务任何成员都可以自己认领」——
    /// 认领之后这个活就归他了（可见性也跟着变）。
    /// 已经有人的活不许抢 —— 要换人得管理员来分派。
    /// </summary>
    Task<TaskSummaryDto> ClaimForMemberAsync(
        Guid id,
        Guid memberId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 领活的**协作上下文**：这个活上一个是谁、为什么交到我手上。
///
/// agent 接手一个别人放下的活时，不知道「为什么换手」就只能瞎猜 ——
/// 上一位是不是遇到什么坑了？这次该不该重蹈覆辙？
/// </summary>
public sealed record ClaimOutcomeDto(
    TaskSummaryDto Task,
    /// <summary>上一个持有者（没有就 null）。</summary>
    string? PreviousHolder,
    /// <summary>为什么交出来（上一位说的，或上一位接活时留的上下文）。</summary>
    string? HandoffReason);

public sealed class TaskService(
    IAppDbContext db,
    IClock clock,
    IGitInspector git,
    IReviewGate? reviewGate = null,
    IProjectSpecService? specService = null,
    ICurrentMemberScope? currentMember = null,
    IAgentSessionAccessor? agentSessions = null,
    MemoryService? memoryService = null) : ITaskService
{
    public const int StaleAfterHours = 72;

    /// <summary>
    /// 当前身份（没有人登录 = 单人本机模式 = 不过滤）。
    /// </summary>
    private MemberScope? Scope => currentMember?.Current;

    /// <summary>
    /// 这次操作算在谁头上 —— 流水、计划、产物、测试结果上「是谁做的」。
    /// 口径（凭证说了算 → 自报 → 请求头）只有 <see cref="LedgerActor"/> 那一份。
    /// </summary>
    private string? ResolveActor(string? reported) => LedgerActor.Resolve(agentSessions, reported);

    /// <summary>补报的时间最多能比记录时间晚多久（留点时钟误差的余量）。</summary>
    private static readonly TimeSpan FutureTolerance = TimeSpan.FromMinutes(5);

    public async Task<TaskSummaryDto> CreateAsync(
        Guid projectId,
        string title,
        string? description = null,
        Guid? parentTaskId = null,
        Guid? milestoneId = null,
        TaskType type = TaskType.Requirement,
        string? key = null,
        CancellationToken cancellationToken = default,
        string? branch = null)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new GuanfuException("任务标题不能为空。");
        }

        // 编号空间按项目串行（规矩 12）：定编号是「查完再写」，登记旧号也是 ——
        // 两边同时来就可能都通过检查，同一个号既成了现行编号又成了旧号，
        // 「按编号找任务」就有歧义了。唯一索引只管同一张表里的重号，拦不住这种跨表的。
        using var keySpace = await TaskKeySpaceLock.AcquireAsync(projectId, cancellationToken);

        var projectState = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new { p.IsArchived, p.Name })
            .FirstOrDefaultAsync(cancellationToken);
        if (projectState is null)
        {
            throw new NotFoundException("项目", projectId);
        }

        if (projectState.IsArchived)
        {
            // 归档的项目人已经不看了：活建进去等于悄悄建在一个没人看见的地方
            throw new GuanfuException($"项目「{projectState.Name}」已归档 —— 先取消归档，再往里面建任务。");
        }

        await using var transaction = milestoneId is null ? null : await db.BeginWriteTransactionAsync(cancellationToken);
        // 里程碑要属于本项目，否则「12月版本」这种归属就是假的
        if (milestoneId is not null)
        {
            var milestoneBelongs = await db.Milestones
                .AnyAsync(m => m.Id == milestoneId.Value && m.ProjectId == projectId, cancellationToken);

            if (!milestoneBelongs)
            {
                throw new GuanfuException($"里程碑 {milestoneId} 不属于项目 {projectId}。");
            }
            await MilestoneAcceptanceLock.EnsureEditableAsync(db, projectId, milestoneId, cancellationToken);
        }

        // 父任务同理。不校验的话，父任务在别的项目（或压根不存在），
        // 子任务会被当成「子任务」从项目统计里剔掉 —— 项目进度永远到不了 100%。
        if (parentTaskId is not null)
        {
            var parent = await db.Tasks.AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == parentTaskId.Value, cancellationToken);

            if (parent is null)
            {
                throw new NotFoundException("父任务", parentTaskId.Value);
            }

            if (parent.ProjectId != projectId)
            {
                throw new GuanfuException($"父任务 {parentTaskId} 不属于项目 {projectId}。");
            }
        }

        var boundBranch = NormalizeBranch(branch);
        var explicitKey = !string.IsNullOrWhiteSpace(key);
        TaskItem task;

        // 编号可能撞车：并发建任务时两个请求会算出同一个号。
        // 唯一索引挡得住，撞了就重算一个再来。
        for (var attempt = 0; ; attempt++)
        {
            var resolvedKey = await ResolveKeyAsync(projectId, type, key, cancellationToken);

            task = new TaskItem
            {
                ProjectId = projectId,
                ParentTaskId = parentTaskId,
                MilestoneId = milestoneId,
                Type = type,
                Key = resolvedKey,
                BoundBranch = boundBranch,
                Title = title.Trim(),
                Description = description,
                Status = TaskStatus.Draft,
                CreatedAt = clock.UtcNow,
                UpdatedAt = clock.UtcNow,
                LastActivityAt = clock.UtcNow
            };

            db.Tasks.Add(task);

            db.StatusEvents.Add(new StatusEvent
            {
                TaskId = task.Id,
                FromStatus = null,
                ToStatus = TaskStatus.Draft,
                Source = TaskEventSource.System,
                Note = "任务创建",
                EventType = TaskEventTypes.StatusChanged,
                Payload = GuanfuJson.Serialize(new
                {
                    from = (string?)null,
                    to = TaskStatus.Draft.ToString(),
                    key = task.Key,
                    branch = task.BoundBranch
                }),
                CreatedAt = clock.UtcNow
            });

            try
            {
                await db.SaveChangesAsync(cancellationToken);
                break;
            }
            catch (DbUpdateException) when (explicitKey)
            {
                db.ClearTracking();
                throw new GuanfuException($"编号 {key} 在该项目里已经有了。");
            }
            catch (DbUpdateException) when (attempt < 2)
            {
                // 并发算出了同一个号 —— 清掉跟踪状态，重算一个号再来
                db.ClearTracking();
            }
        }

        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        var project = await db.Projects.AsNoTracking().FirstAsync(p => p.Id == projectId, cancellationToken);
        return ToSummary(task, project);
    }

    public async Task<IReadOnlyList<TaskSummaryDto>> ListAsync(
        Guid? projectId = null,
        TaskStatus? status = null,
        string? keyword = null,
        Guid? milestoneId = null,
        string? key = null,
        TaskType? type = null,
        CancellationToken cancellationToken = default,
        int? limit = null,
        int? offset = null,
        bool includeArchived = false,
        IReadOnlyList<Guid>? taskIds = null,
        bool unscheduledOnly = false)
    {
        var query = db.Tasks.AsNoTracking();

        // 可见性：普通成员只看自己的活（外加还没分派的 ——
        // 不然没人能认领它）。管理员看全部；没人登录时不过滤（单人本机模式）。
        query = query.VisibleTo(Scope);

        if (!includeArchived)
        {
            // 归档的任务默认不出现；项目归档了，里面的任务也跟着不出现
            query = query.Where(t => !t.IsArchived &&
                                     !db.Projects.Any(p => p.Id == t.ProjectId && p.IsArchived));
        }

        if (projectId is not null)
        {
            query = query.Where(t => t.ProjectId == projectId.Value);
        }

        if (status is not null)
        {
            query = query.Where(t => t.Status == status.Value);
        }

        if (milestoneId is not null)
        {
            query = query.Where(t => t.MilestoneId == milestoneId.Value);
        }

        if (unscheduledOnly)
        {
            query = query.Where(t => t.MilestoneId == null);
        }

        if (taskIds is not null)
        {
            query = query.Where(t => taskIds.Contains(t.Id));
        }

        if (type is not null)
        {
            query = query.Where(t => t.Type == type.Value);
        }

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            // Contains 在 SQLite 里翻成 instr()，大小写敏感 —— 搜 "login" 找不到 "Login"。
            // 两边都 lower 一下再比。SQLite 的 lower() 只管 ASCII，但中文本来就没有大小写，
            // 真正受影响的只有英文标识符，那正是要照顾的地方。
            // 不用 LIKE：LIKE 的 % 和 _ 是通配符，而 SQLite 默认没有转义符，
            // 搜 "100%" 会匹配到 "1000"，反而更不可预测。
            var k = keyword.Trim().ToLowerInvariant();
            query = query.Where(t => t.Title.ToLower().Contains(k)
                                     || (t.Description != null && t.Description.ToLower().Contains(k)));
        }

        // 编号匹配要在内存里做：人嘴里说的是「req001」，库里存的是「REQ-001」，
        // 差一个连字符。归一化后（只留字母数字、转小写）两边才认得出是同一个。
        // 归一化翻译不成 SQL（规矩 19），所以先在 SQL 里**粗筛**一把：
        // 按编号开头的字母段筛（SQLite 的 lower 只管 ASCII，编号段本来就是 ASCII），
        // 剩下的才拉回内存做精确比较。
        var hasKey = !string.IsNullOrWhiteSpace(key);
        var keyPrefix = hasKey ? AlphaPrefixOf(key!.Trim()) : null;

        if (keyPrefix is { Length: > 0 })
        {
            query = query.Where(KeyStartsWith(keyPrefix));
        }

        // 分页尽量下推到 SQL：不分页的话，一页 20 条也会把整个项目的任务拉进内存。
        // 只有带编号筛选时留在内存里做（粗筛之后剩下的量已经很小）。
        if (!hasKey)
        {
            query = query.OrderBy(t => t.CreatedAt).ThenBy(t => t.Id);

            if (offset is > 0)
            {
                query = query.Skip(offset.Value);
            }

            if (limit is > 0)
            {
                query = query.Take(limit.Value);
            }
        }
        else
        {
            query = query.OrderBy(t => t.CreatedAt).ThenBy(t => t.Id);
        }

        var tasks = await query.ToListAsync(cancellationToken);

        if (hasKey)
        {
            var k = NormalizeKey(key!);
            tasks = tasks.Where(t => t.Key is not null && NormalizeKey(t.Key) == k).ToList();

            // 分页。offset 跳过前 N 条，limit 截断。
            if (offset is > 0)
            {
                tasks = tasks.Skip(offset.Value).ToList();
            }

            if (limit is > 0)
            {
                tasks = tasks.Take(limit.Value).ToList();
            }
        }

        if (tasks.Count == 0)
        {
            return [];
        }

        var projectIds = tasks.Select(t => t.ProjectId).Distinct().ToList();
        var projects = await db.Projects
            .AsNoTracking()
            .Where(p => projectIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, cancellationToken);

        // 未完成的前置任务数。一次查完，别一个任务查一次。
        var pendingCounts = await PendingDependencyCountsAsync(
            tasks.Select(t => t.Id).ToList(), cancellationToken);

        return tasks
            .Select(t => ToSummary(
                t,
                projects.TryGetValue(t.ProjectId, out var p) ? p : null,
                pendingCounts.GetValueOrDefault(t.Id)))
            .ToList();
    }

    /// <summary>批量算「还没完成的前置任务数」。口径见 <see cref="PendingDependencyCounts"/>。</summary>
    private Task<Dictionary<Guid, int>> PendingDependencyCountsAsync(
        IReadOnlyList<Guid> taskIds,
        CancellationToken cancellationToken) =>
        PendingDependencyCounts.CountAsync(db, taskIds, cancellationToken);


    /// <summary>
    /// 「返回任务摘要」的统一出口：带上项目名与真实的前置欠账。
    /// 别在各处各写一遍 —— 漏掉 pending 就等于告诉 agent「没人挡着你」。
    /// </summary>
    private async Task<TaskSummaryDto> SummaryWithPendingAsync(TaskItem task, CancellationToken cancellationToken)
    {
        var project = await db.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == task.ProjectId, cancellationToken);

        var pending = await PendingDependencyCountsAsync([task.Id], cancellationToken);
        return ToSummary(task, project, pending.GetValueOrDefault(task.Id));
    }

    public async Task<TaskSummaryDto?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var task = await db.Tasks.AsNoTracking()
            .VisibleTo(Scope)
            .FirstOrDefaultAsync(t => t.Id == id, cancellationToken);

        if (task is null)
        {
            return null;
        }

        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == task.ProjectId, cancellationToken);

        // 真算，别恒给 0 —— DTO 上写着「大于 0 表示动不了」，
        // 恒 0 会让 agent 以为随时能开工，撞在守卫上才发现不是那么回事。
        var pending = await PendingDependencyCountsAsync([id], cancellationToken);
        var summary = ToSummary(task, project, pending.GetValueOrDefault(id));

        // 事件摘要只在这里填：按 id 取单个任务时，agent 一次就能看到「这活有过多少条流水、
        // 最近一条是什么」，不用为了知道有没有动静再调一次 list_events。
        // 列表接口不填 —— 逐条查会把列表拖成 N+1。
        var events = db.StatusEvents.AsNoTracking().Where(e => e.TaskId == id);
        var eventCount = await events.CountAsync(cancellationToken);
        var lastEvent = eventCount == 0
            ? null
            : await events.OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
                .FirstOrDefaultAsync(cancellationToken);

        return summary with
        {
            EventCount = eventCount,
            LastEvent = lastEvent is null ? null : ToEventDto(lastEvent)
        };
    }

    /// <summary>
    /// 「返回任务摘要」的统一出口：带上项目名与真实的前置欠账。
    /// 别在各处各写一遍 —— 漏掉 pending 就等于告诉 agent「没人挡着你」。
    /// </summary>
    public async Task<TaskSummaryDto> SetTypeAsync(
        Guid id,
        TaskType type,
        CancellationToken cancellationToken = default)
    {
        var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken)
                   ?? throw new NotFoundException("任务", id);

        if (task.Type != type)
        {
            var before = task.Type;
            task.Type = type;
            task.UpdatedAt = clock.UtcNow;
            task.LastActivityAt = clock.UtcNow;

            db.StatusEvents.Add(new StatusEvent
            {
                TaskId = task.Id,
                // 这不是状态迁移 —— from/to 留空，消费方才能统一判定
                FromStatus = null,
                ToStatus = null,
                Source = TaskEventSource.Human,
                Note = $"类型变更: {TaskTypes.Name(before)} → {TaskTypes.Name(type)}（编号 {task.Key} 不变）",
                EventType = TaskEventTypes.TypeChanged,
                Payload = GuanfuJson.Serialize(new
                {
                    from = before.ToString(),
                    to = type.ToString(),
                    key = task.Key
                }),
                CreatedAt = clock.UtcNow
            });

            await db.SaveChangesAsync(cancellationToken);
        }

        return await SummaryWithPendingAsync(task, cancellationToken);
    }

    /// <summary>
    /// 这个活相关的文档：任务自己挂的在前，其次所在迭代版本上挂的，最后项目上挂的
    /// （同一层里按上传时间）。后两类是这个活该照着做的共用材料 ——
    /// 「先有迭代再有任务」之后，需求文档多半挂在迭代上，agent 领了活、评审时都得看得到它。
    /// 每篇带着自己的归属（taskId / milestoneId / projectId），消费方分得清是哪一层的。
    /// 上下文包与评审包共用这一份，别各写一套。
    /// 收起来（废弃）的不带 —— 传错的需求文档不该再被当成「这个活该照着做的材料」。
    /// </summary>
    internal static IQueryable<Document> RelatedDocumentsQuery(
        IAppDbContext db,
        Guid taskId,
        Guid projectId,
        Guid? milestoneId)
        => db.Documents
            .AsNoTracking()
            .Where(d => d.TaskId == taskId
                        || (milestoneId != null && d.MilestoneId == milestoneId)
                        || d.ProjectId == projectId)
            .NotDeprecated()
            .OrderBy(d => d.TaskId == taskId ? 0 : d.MilestoneId != null ? 1 : 2)
            .ThenBy(d => d.UploadedAt);

    /// <summary>标题最多 500 个字符、描述最多 8000 个 —— 与 EF 映射里的上限一致（SQLite 不替我们拦）。</summary>
    private const int TitleMaxLength = 500;
    private const int DescriptionMaxLength = 8000;

    public async Task<TaskSummaryDto> UpdateDetailsAsync(
        Guid id,
        string? title = null,
        string? description = null,
        string? actor = null,
        TaskEventSource source = TaskEventSource.Human,
        CancellationToken cancellationToken = default,
        string? branch = null,
        TaskMilestoneChange? milestoneChange = null)
    {
        if (title is null && description is null && branch is null && milestoneChange is null)
        {
            throw new GuanfuException("标题、描述、绑定分支和迭代归属至少要改一个。");
        }

        // 标题不能被改成空的；描述传空 = 清空（与项目配置「空字符串表示清空该字段」同一个口径）
        var newTitle = title?.Trim();
        if (newTitle is { Length: 0 })
        {
            throw new GuanfuException("任务标题不能为空。");
        }

        if (newTitle?.Length > TitleMaxLength)
        {
            throw new GuanfuException($"任务标题太长了（最多 {TitleMaxLength} 个字符）。");
        }

        var newDescription = description is null
            ? null
            : string.IsNullOrWhiteSpace(description) ? null : description.Trim();

        if (newDescription?.Length > DescriptionMaxLength)
        {
            throw new GuanfuException($"任务描述太长了（最多 {DescriptionMaxLength} 个字符）。");
        }

        var newBranch = NormalizeBranch(branch);
        await using var transaction = milestoneChange is null
            ? null
            : await db.BeginWriteTransactionAsync(cancellationToken);

        var eventActor = ResolveActor(actor);
        try
        {
            var task = await db.Tasks.VisibleTo(Scope).FirstOrDefaultAsync(t => t.Id == id, cancellationToken)
                       ?? throw new NotFoundException("任务", id);

            var milestoneChanged = milestoneChange is not null &&
                await MilestoneService.StageTaskAssignmentAsync(db, clock, task, milestoneChange.MilestoneId,
                    source, eventActor, cancellationToken);

            var result = await ApplyDetailsAsync(task, milestoneChanged);
            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            return result;
        }
        catch when (transaction is not null)
        {
            db.ClearTracking();
            throw;
        }

        async Task<TaskSummaryDto> ApplyDetailsAsync(TaskItem task, bool milestoneChanged)
        {
            var titleChanged = newTitle is not null && newTitle != task.Title;
            var descriptionChanged = description is not null && newDescription != task.Description;

            var oldBranch = task.BoundBranch;
            var branchChanged = branch is not null && newBranch != oldBranch;

            if (!titleChanged && !descriptionChanged && !branchChanged)
            {
                // 内容没变就别留一笔 —— 流水里全是「改了一模一样的」没人看得下去（产物修订同一个道理）
                if (milestoneChanged)
                {
                    await db.SaveChangesAsync(cancellationToken);
                }

                return await SummaryWithPendingAsync(task, cancellationToken);
            }

            var oldTitle = task.Title;
            if (titleChanged)
            {
                task.Title = newTitle!;
            }

            if (descriptionChanged)
            {
                task.Description = newDescription;
            }

            task.UpdatedAt = clock.UtcNow;
            task.LastActivityAt = clock.UtcNow;

            var notes = new List<string>(2);
            if (titleChanged)
            {
                notes.Add($"标题「{oldTitle}」改成「{task.Title}」");
            }

            if (descriptionChanged)
            {
                notes.Add(task.Description is null ? "描述清空了" : "描述改了");
            }

            if (branchChanged)
            {
                task.BoundBranch = newBranch;
                notes.Add(newBranch is null ? $"解除分支「{oldBranch}」的绑定" : $"绑定分支「{newBranch}」");
            }

            db.StatusEvents.Add(new StatusEvent
            {
                TaskId = task.Id,
                // 这不是状态迁移 —— from/to 留空，消费方才能统一判定
                FromStatus = null,
                ToStatus = null,
                Source = source,
                Actor = eventActor,
                Note = string.Join("；", notes),
                EventType = TaskEventTypes.DetailsChanged,
                Payload = GuanfuJson.Serialize(new
                {
                    titleChanged,
                    titleFrom = titleChanged ? oldTitle : null,
                    titleTo = titleChanged ? task.Title : null,
                    descriptionChanged,
                    branchChanged,
                    branchFrom = branchChanged ? oldBranch : null,
                    branchTo = branchChanged ? newBranch : null
                }),
                CreatedAt = clock.UtcNow
            });

            await db.SaveChangesAsync(cancellationToken);

            return await SummaryWithPendingAsync(task, cancellationToken);
        }
    }


    public async Task<TaskSummaryDto> ChangeStatusAsync(
        Guid id,
        TaskStatus to,
        string? note = null,
        TaskEventSource source = TaskEventSource.System,
        string? actor = null,
        CancellationToken cancellationToken = default)
    {
        actor = ResolveActor(actor);
        var terminal = TaskStatusMachine.IsTerminal(to);
        await using var transaction = await db.BeginWriteTransactionAsync(cancellationToken);
        var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken)
                   ?? throw new NotFoundException("任务", id);

        var from = task.Status;
        TaskStatusMachine.EnsureTransition(from, to);

        // 依赖守卫：前置任务没做完就不许开写代码
        if (to == TaskStatus.InDev)
        {
            await EnsureDependenciesSatisfiedAsync(id, cancellationToken);
        }

        if (to is TaskStatus.InDev or TaskStatus.Testing or TaskStatus.Review)
        {
            await EnsureBoundBranchAsync(id, to, cancellationToken);
        }

        // 验收门禁：里程碑签过字之后，里面的活不能悄悄回退 ——
        // 要改得先撤销验收（签字不是永久的，但也不能悄悄作废）。
        if (to is not (TaskStatus.Done or TaskStatus.Cancelled))
        {
            var milestoneId = await db.Tasks.AsNoTracking().Where(t => t.Id == id)
                .Select(t => t.MilestoneId).SingleAsync(cancellationToken);
            var accepted = await MilestoneAcceptanceLock.FindAsync(db, task.ProjectId, milestoneId, cancellationToken);
            if (accepted is not null)
            {
                throw new GuanfuException(
                    $"任务在已验收的里程碑「{accepted}」里，不能再退回「{UiText.Status(to)}」。" +
                    "要改先撤销那个里程碑的验收。");
            }
        }

        // 结项门禁：开过评审的任务，当前轮必须全部维度通过。
        // 没开过评审的老流程不受影响（门禁只在有评审记录时生效）。
        if (from == TaskStatus.Review && to == TaskStatus.Done && reviewGate is not null)
        {
            var gate = await reviewGate.GetGateAsync(id, cancellationToken);

            if (gate.HasReview &&
                (gate.PendingDimensions.Count > 0 || gate.FailedDimensions.Count > 0 ||
                 (gate.PendingSpecItems?.Count > 0) || (gate.FailedSpecItems?.Count > 0) ||
                 gate.BlockReason is not null))
            {
                throw new ReviewGateException(gate);
            }
        }

        var now = clock.UtcNow;

        // 条件更新：WHERE Status = from。
        // 「先读后写」挡不住并发 —— 两个请求都读到 Review，各自校验完门禁再写回，
        // 后写的把先写的盖掉，评审门禁的 TOCTOU 就是这么来的。
        // 影响行数 0 说明状态在这期间被人改了，这次迁移**没有生效**，必须报冲突。
        // 终态清租约也放进同一条 UPDATE：分两步写的话，中间被别的 agent 认领就会清掉新租约。
        var affected = terminal
            ? await db.Tasks
                .Where(t => t.Id == id && t.Status == from)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.Status, to)
                    .SetProperty(t => t.UpdatedAt, now)
                    .SetProperty(t => t.LastActivityAt, now)
                    .SetProperty(t => t.ClaimedByAgentId, (string?)null)
                    .SetProperty(t => t.LeaseExpiresAt, (DateTimeOffset?)null), cancellationToken)
            : await db.Tasks
                .Where(t => t.Id == id && t.Status == from)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.Status, to)
                    .SetProperty(t => t.UpdatedAt, now)
                    .SetProperty(t => t.LastActivityAt, now), cancellationToken);

        if (affected == 0)
        {
            var current = await db.Tasks.AsNoTracking()
                .Where(t => t.Id == id)
                .Select(t => t.Status)
                .FirstOrDefaultAsync(cancellationToken);

            throw new StatusConflictException(current, to, TaskStatusMachine.AllowedFrom(current));
        }

        // ExecuteUpdateAsync 绕过变更跟踪 —— 被跟踪的那份还是旧值。
        // 不同步的话，下面写流水时的 SaveChanges 会把旧状态整行写回去，迁移当场丢失。
        task.Status = to;
        task.UpdatedAt = now;
        task.LastActivityAt = now;

        if (terminal)
        {
            task.ClaimedByAgentId = null;
            task.LeaseExpiresAt = null;
        }

        db.StatusEvents.Add(new StatusEvent
        {
            TaskId = task.Id,
            FromStatus = from,
            ToStatus = to,
            Source = source,
            Actor = actor,
            Note = note,
            EventType = TaskEventTypes.StatusChanged,
            Payload = GuanfuJson.Serialize(new
            {
                from = from.ToString(),
                to = to.ToString(),
                actor
            }),
            CreatedAt = now
        });

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return await SummaryWithPendingAsync(task, cancellationToken);
    }


    /// <summary>
    /// 并行上限：项目级的（这个项目里别挤）+ 工作区级的（整个工作区别挤）。
    ///
    /// 两个都是**节流阀**，拦的是并发过头，不是越权 ——
    /// 所以错了不致命，消息里要说清现在有几个在干、上限是多少。
    /// </summary>
    private async Task EnsureCapacityAsync(Project? project, string agentId, CancellationToken cancellationToken)
    {
        if (project is null)
        {
            return;
        }

        var now = clock.UtcNow;

        // 项目级
        var projectCap = project.MaxConcurrentAgents;
        if (projectCap > 0)
        {
            // 不算自己的租约 —— 同一个 agent 手上多个活不算「并发过头」
            var active = await db.Tasks.AsNoTracking()
                .CountAsync(t => t.ProjectId == project.Id &&
                                 t.ClaimedByAgentId != null &&
                                 t.ClaimedByAgentId != agentId &&
                                 t.LeaseExpiresAt != null &&
                                 t.LeaseExpiresAt > now, cancellationToken);

            if (active >= projectCap)
            {
                throw new GuanfuException(
                    $"这个项目的并行上限是 {projectCap} 个 agent，现在已经有 {active} 个在领活（不含你自己的）。" +
                    "等一个做完再来领，或让人把上限调高。");
            }
        }

        // 工作区级：跨项目一起算 —— 人在工作区里铺了十个项目时，
        // 每个项目都能自己开满，加起来就把机器压垮了。
        var workspaceCap = await GetWorkspaceCapAsync(project.WorkspaceId, cancellationToken);
        if (workspaceCap <= 0)
        {
            return;
        }

        var workspaceProjectIds = await db.Projects.AsNoTracking()
            .Where(p => p.WorkspaceId == project.WorkspaceId)
            .Select(p => p.Id)
            .ToListAsync(cancellationToken);

        var workspaceActive = await db.Tasks.AsNoTracking()
            .CountAsync(t => workspaceProjectIds.Contains(t.ProjectId) &&
                             t.ClaimedByAgentId != null &&
                             t.ClaimedByAgentId != agentId &&
                             t.LeaseExpiresAt != null &&
                             t.LeaseExpiresAt > now, cancellationToken);

        if (workspaceActive >= workspaceCap)
        {
            throw new GuanfuException(
                $"这个工作区的并行上限是 {workspaceCap} 个 agent，现在已经有 {workspaceActive} 个在领活（不含你自己的）。" +
                "等一个做完再来领，或让人把上限调高。");
        }
    }

    /// <summary>工作区级的并行上限（0 = 不限）。</summary>
    private async Task<int> GetWorkspaceCapAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        if (workspaceId == Guid.Empty)
        {
            return 0;
        }

        return await db.WorkspaceSpecs.AsNoTracking()
            .Where(s => s.WorkspaceId == workspaceId)
            .Select(s => (int?)s.MaxConcurrentAgents)
            .FirstOrDefaultAsync(cancellationToken) ?? 0;
    }

    /// <summary>
    /// 领活。被别人占着、前置没做完、并发到上限时，给出能照着做的错误信息（照着改就能继续）。
    /// </summary>
    public async Task<ClaimOutcomeDto> ClaimAsync(
        Guid id,
        string agentId,
        int leaseMinutes = 30,
        CancellationToken cancellationToken = default,
        /// <summary>
        string? note = null)
    {
        if (string.IsNullOrWhiteSpace(agentId))
        {
            throw new GuanfuException("agentId 不能为空。");
        }

        var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken)
                   ?? throw new NotFoundException("任务", id);

        // 前置任务没做完就不能领 —— 依赖不是摆设。
        // 不拦的话 agent 会拿着没做完的前置开跑，出来的东西自然是错的。
        await EnsureDependenciesSatisfiedAsync(id, cancellationToken);

        var project = await db.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == task.ProjectId, cancellationToken);

        var now = clock.UtcNow;
        var leaseAlive = task.ClaimedByAgentId is not null &&
                        task.LeaseExpiresAt is not null &&
                        task.LeaseExpiresAt.Value > now;

        if (leaseAlive && !string.Equals(task.ClaimedByAgentId, agentId, StringComparison.Ordinal))
        {
            throw new GuanfuException(
                $"任务已被 {task.ClaimedByAgentId} 认领，租约到 {task.LeaseExpiresAt:u}。");
        }

        // 并行上限：agent 是并发生产者，不设闸就等踩了文件才发现并发过头。
        await EnsureCapacityAsync(project, agentId, cancellationToken);

        var expiresAt = now.AddMinutes(Math.Clamp(leaseMinutes, 1, 24 * 60));

        // 原子认领：条件更新抢租约。
        // 「先读后写」挡不住并发 —— 两个 agent 会同时读到租约已空，
        // 然后各写各的，后写的把先写的覆盖掉，先到的 agent 还以为自己还在跑。
        var affected = await db.Tasks
            .Where(t => t.Id == id &&
                        (t.ClaimedByAgentId == null ||
                         t.LeaseExpiresAt == null ||
                         t.LeaseExpiresAt <= now ||
                         t.ClaimedByAgentId == agentId))
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.ClaimedByAgentId, agentId)
                .SetProperty(t => t.LeaseExpiresAt, expiresAt)
                .SetProperty(t => t.UpdatedAt, now)
                .SetProperty(t => t.LastActivityAt, now), cancellationToken);

        if (affected == 0)
        {
            throw new GuanfuException("任务刚被别的 agent 认领了，请重新领取。");
        }

        // ExecuteUpdateAsync 绕过变更跟踪，被跟踪的那份还是旧值 ——
        // 不同步的话，后面任何一次 SaveChanges 都会把旧的 ClaimedByAgentId 写回去，
        // 刚抢到的租约当场丢失。
        task.ClaimedByAgentId = agentId;
        task.LeaseExpiresAt = expiresAt;
        task.UpdatedAt = now;
        task.LastActivityAt = now;

        // 交接：这个活上一个是谁拿的、为什么交出来？
        // 多 agent 协作时「谁把活交给谁、为什么」要能查 ——
        // 从账本里取上一个持有者（认领/释放事件），不需要额外的列。
        var previous = await FindPreviousHoldingAsync(id, cancellationToken);
        var previousHolder = previous?.AgentId;

        if (previousHolder is not null &&
            !string.Equals(previousHolder, agentId, StringComparison.Ordinal))
        {
            var reason = previous?.Reason;

            db.StatusEvents.Add(new StatusEvent
            {
                TaskId = id,
                FromStatus = null,
                ToStatus = null,
                Source = TaskEventSource.Agent,
                Actor = agentId,
                Note = $"活从 {previousHolder} 交到 {agentId}" +
                       (string.IsNullOrWhiteSpace(reason) ? "（未说明原因）" : $"：{reason}"),
                EventType = TaskEventTypes.Handoff,
                Payload = GuanfuJson.Serialize(new
                {
                    from = previousHolder,
                    to = agentId,
                    reason
                }),
                CreatedAt = now
            });
        }

        db.StatusEvents.Add(new StatusEvent
        {
            TaskId = id,
            // 这不是状态迁移，只是认领 —— from/to 留空
            FromStatus = null,
            ToStatus = null,
            Source = TaskEventSource.Agent,
            Actor = agentId,
            Note = $"认领任务，租约 {expiresAt:u} 到期" +
                   (string.IsNullOrWhiteSpace(note) ? "" : $"：{note}"),
            EventType = TaskEventTypes.Claimed,
            Payload = GuanfuJson.Serialize(new
            {
                agentId,
                note,
                leaseExpiresAt = expiresAt,
                leaseMinutes = Math.Clamp(leaseMinutes, 1, 24 * 60)
            }),
            CreatedAt = now
        });

        await db.SaveChangesAsync(cancellationToken);

        var summary = await SummaryWithPendingAsync(task, cancellationToken);

        // 协作上下文：接手的人要知道上一个是谁、为什么交出来
        return new ClaimOutcomeDto(
            summary,
            previousHolder is not null && !string.Equals(previousHolder, agentId, StringComparison.Ordinal)
                ? previousHolder
                : null,
            previous?.Reason);
    }

    public async Task<TaskSummaryDto> SetPinnedAsync(
        Guid id,
        bool pinned,
        CancellationToken cancellationToken = default)
    {
        var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken)
                   ?? throw new NotFoundException("任务", id);

        if (pinned)
        {
            // 排到已排的最后一位 —— 人按想做的顺序点一遍，就是那个顺序
            var last = await db.Tasks.AsNoTracking()
                .Where(t => t.ProjectId == task.ProjectId && t.PinnedOrder != null)
                .MaxAsync(t => (int?)t.PinnedOrder, cancellationToken);

            task.PinnedOrder = (last ?? 0) + 1;
        }
        else
        {
            task.PinnedOrder = null;
        }

        task.UpdatedAt = clock.UtcNow;
        task.LastActivityAt = clock.UtcNow;

        db.StatusEvents.Add(new StatusEvent
        {
            TaskId = id,
            FromStatus = null,
            ToStatus = null,
            Source = TaskEventSource.Human,
            Actor = "human",
            Note = pinned ? $"排进人工计划（第 {task.PinnedOrder} 位）" : "移出人工计划",
            EventType = TaskEventTypes.SchedulePinned,
            Payload = GuanfuJson.Serialize(new { pinned, order = task.PinnedOrder }),
            CreatedAt = clock.UtcNow
        });

        await db.SaveChangesAsync(cancellationToken);

        return await SummaryWithPendingAsync(task, cancellationToken);
    }

    public async Task ReleaseAsync(
        Guid id,
        string agentId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        var exists = await db.Tasks.AsNoTracking().AnyAsync(t => t.Id == id, cancellationToken);
        if (!exists)
        {
            throw new NotFoundException("任务", id);
        }

        var now = clock.UtcNow;

        // 条件更新：WHERE 租约持有者 = 调用方。
        // 「先读后写」会清掉别人的租约 —— 读的时候还是自己持有，
        // 写之前租约过期、别的 agent 接管了，这一写就把新 agent 的租约抹掉了。
        var affected = await db.Tasks
            .Where(t => t.Id == id && t.ClaimedByAgentId == agentId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.ClaimedByAgentId, (string?)null)
                .SetProperty(t => t.LeaseExpiresAt, (DateTimeOffset?)null)
                .SetProperty(t => t.UpdatedAt, now)
                .SetProperty(t => t.LastActivityAt, now), cancellationToken);

        if (affected == 0)
        {
            throw new GuanfuException(
                $"任务不由 {agentId} 持有，无法释放（租约可能已过期并被别的 agent 接管）。");
        }

        // ExecuteUpdateAsync 绕过变更跟踪 —— 同步跟踪态的那一份，
        // 不然同一个 DbContext 里再读这个任务，看到的还是「还持有中」的旧值。
        var tracked = await db.Tasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (tracked is not null)
        {
            tracked.ClaimedByAgentId = null;
            tracked.LeaseExpiresAt = null;
            tracked.UpdatedAt = now;
            tracked.LastActivityAt = now;
        }

        db.StatusEvents.Add(new StatusEvent
        {
            TaskId = id,
            // 这不是状态迁移 —— from/to 留空
            FromStatus = null,
            ToStatus = null,
            Source = TaskEventSource.Agent,
            Actor = agentId,
            Note = "释放任务认领" + (string.IsNullOrWhiteSpace(reason) ? "" : $"：{reason}"),
            EventType = TaskEventTypes.Released,
            Payload = GuanfuJson.Serialize(new { agentId, reason }),
            CreatedAt = now
        });

        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<PlanDto> SetPlanAsync(
        Guid id,
        string? background,
        string? understanding,
        string? breakdown,
        string? acceptanceCriteria,
        string? risks,
        string? author,
        DateTimeOffset? occurredAt = null,
        CancellationToken cancellationToken = default)
    {
        author = ResolveActor(author);
        var recordedAt = clock.UtcNow;
        var happenedAt = ResolveOccurredAt(occurredAt, recordedAt);

        // 版本号可能撞车：并发回写时两个请求会算出同一个 Max+1。
        // (TaskId, Version) 唯一索引挡得住，撞了就重算一个再来 ——
        // 与任务编号、评审轮次的既有模式一致。
        for (var attempt = 0; ; attempt++)
        {
            var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken)
                       ?? throw new NotFoundException("任务", id);

            var version = await db.Plans
                .Where(p => p.TaskId == id)
                .Select(p => (int?)p.Version)
                .MaxAsync(cancellationToken) ?? 0;

            var plan = new Plan
            {
                TaskId = id,
                Version = version + 1,
                Background = background,
                Understanding = understanding,
                Breakdown = breakdown,
                AcceptanceCriteria = acceptanceCriteria,
                Risks = risks,
                Author = author,
                // 计划是「什么时候想明白的」——补报时给真的那会儿
                CreatedAt = happenedAt
            };

            db.Plans.Add(plan);
            task.UpdatedAt = recordedAt;
            task.LastActivityAt = recordedAt;

            db.StatusEvents.Add(new StatusEvent
            {
                TaskId = id,
                // 这不是状态迁移 —— from/to 留空
                FromStatus = null,
                ToStatus = null,
                Source = TaskEventSource.Agent,
                Actor = author,
                Note = $"回写开发计划 v{plan.Version}",
                EventType = TaskEventTypes.PlanSaved,
                Payload = GuanfuJson.Serialize(new { version = plan.Version, author, occurredAt = HappenedAtPayload(happenedAt, recordedAt) }),
                CreatedAt = recordedAt,
                OccurredAt = OccurredAtIfBackdated(happenedAt, recordedAt)
            });

            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return ToPlanDto(plan);
            }
            catch (DbUpdateException) when (attempt < 2)
            {
                db.ClearTracking();
            }
        }
    }

    /// <summary>
    /// 补报的实际发生时间。返回记录时间（没补报时就是「现在」）。
    ///
    /// 两条底线：
    /// - 不能在未来（留 5 分钟的时钟误差余量）—— 未来的事还没发生；
    /// - 不能早于一年前 —— 多半是时间写错了。
    /// </summary>
    private static DateTimeOffset ResolveOccurredAt(DateTimeOffset? requested, DateTimeOffset recordedAt)
    {
        if (requested is not { } value)
        {
            return recordedAt;
        }

        var utc = value.ToUniversalTime();

        if (utc > recordedAt.Add(FutureTolerance))
        {
            throw new GuanfuException(
                $"补报的时间不能在未来（{utc:yyyy-MM-dd HH:mm} UTC）—— 还没发生的事不能补报。");
        }

        if (utc < recordedAt.AddYears(-1))
        {
            throw new GuanfuException(
                $"补报的时间太早了（{utc:yyyy-MM-dd}）—— 超过一年，多半是写错了。");
        }

        return utc;
    }

    /// <summary>跟记录时间一样就不算补报 —— 免得流水里到处挂「补报」。</summary>
    private static DateTimeOffset? OccurredAtIfBackdated(DateTimeOffset happenedAt, DateTimeOffset recordedAt) =>
        Math.Abs((happenedAt - recordedAt).TotalSeconds) < 1 ? null : happenedAt;

    /// <summary>补报时把实际发生时间写进载荷（机器可读）。</summary>
    private static DateTimeOffset? HappenedAtPayload(DateTimeOffset happenedAt, DateTimeOffset recordedAt) =>
        OccurredAtIfBackdated(happenedAt, recordedAt);

    public async Task<ArtifactDto> AddArtifactAsync(
        Guid id,
        ArtifactType type,
        string title,
        string? content = null,
        string? externalPath = null,
        string? commitSha = null,
        string? branch = null,
        string? author = null,
        DateTimeOffset? occurredAt = null,
        CancellationToken cancellationToken = default,
        TaskEventSource source = TaskEventSource.Agent,
        bool reviseByTitle = false)
    {
        await using var transaction = reviseByTitle ? await db.BeginWriteTransactionAsync(cancellationToken) : null;
        author = ResolveActor(author);
        var task = await db.Tasks.VisibleTo(Scope).FirstOrDefaultAsync(t => t.Id == id, cancellationToken)
                   ?? throw new NotFoundException("任务", id);

        var recordedAt = clock.UtcNow;
        var happenedAt = ResolveOccurredAt(occurredAt, recordedAt);

        title = string.IsNullOrWhiteSpace(title) ? type.ToString() : title.Trim();
        // 同标题合并只对「一个标题只有一份」的文档类产物成立（口径在 ArtifactRules）——
        // 脚本、发布记录这些每条都是独立的东西，同标题也照样新建一条。
        // 收起来（废弃）的不算数：废弃了就是「这条不算了」，重传同标题要新建一条，
        // 不能悄悄改到那条收起来的上面去。
        if (reviseByTitle && ArtifactRules.RevisesByTitle(type))
        {
            var matches = await db.Artifacts.AsNoTracking()
                .Where(a => a.TaskId == id && a.Title == title)
                .NotDeprecated()
                .Select(a => new { a.Id, a.Type }).Take(2).ToListAsync(cancellationToken);
            if (matches.Count > 1)
            {
                throw new GuanfuException("任务中已有多条同标题产物，请用 guanfu_update_artifact 按 artifactId 更新指定条目。");
            }
            if (matches.Count == 1)
            {
                if (matches[0].Type != type)
                {
                    throw new GuanfuException("同标题产物的类型不同。请核对类型或为新产物另起标题。");
                }
                var current = await db.Artifacts.AsNoTracking().SingleAsync(a => a.Id == matches[0].Id, cancellationToken);
                var revised = await ArtifactService.ReviseAsync(db, current, title, content, author, null, recordedAt,
                    source, cancellationToken, externalPath, commitSha, branch, OccurredAtIfBackdated(happenedAt, recordedAt));
                await transaction!.CommitAsync(cancellationToken);
                return revised;
            }
        }

        var artifact = new Artifact
        {
            TaskId = id,
            Type = type,
            Title = title,
            Content = content,
            ExternalPath = externalPath,
            CommitSha = commitSha,
            Branch = branch,
            Author = author,
            // 产物是「什么时候做出来的」——补报时给真的那会儿
            CreatedAt = happenedAt
        };

        db.Artifacts.Add(artifact);
        task.UpdatedAt = recordedAt;
        task.LastActivityAt = recordedAt;

        db.StatusEvents.Add(new StatusEvent
        {
            TaskId = id,
            // 这不是状态迁移 —— from/to 留空
            FromStatus = null,
            ToStatus = null,
            Source = source,
            Actor = author,
            Note = $"回写产物 [{artifact.Title}]",
            EventType = TaskEventTypes.ArtifactAdded,
            Payload = GuanfuJson.Serialize(new
            {
                artifactId = artifact.Id,
                artifactType = type.ToString(),
                title = artifact.Title,
                commitSha,
                branch,
                externalPath,
                occurredAt = HappenedAtPayload(happenedAt, recordedAt)
            }),
            CreatedAt = recordedAt,
            OccurredAt = OccurredAtIfBackdated(happenedAt, recordedAt)
        });

        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return ToArtifactDto(artifact);
    }

    public async Task<TestResultDto> ReportTestResultAsync(
        Guid id,
        int total,
        int passed,
        string? failures = null,
        double? coverage = null,
        string? author = null,
        DateTimeOffset? occurredAt = null,
        CancellationToken cancellationToken = default)
    {
        author = ResolveActor(author);
        var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken)
                   ?? throw new NotFoundException("任务", id);

        var recordedAt = clock.UtcNow;
        var happenedAt = ResolveOccurredAt(occurredAt, recordedAt);

        // 不校验的话会算出「通过率 > 1」这种数，指标看板直接挂
        if (total < 0)
        {
            throw new GuanfuException("测试总数不能为负数。");
        }

        if (passed < 0)
        {
            throw new GuanfuException("测试通过数不能为负数。");
        }

        if (passed > total)
        {
            throw new GuanfuException($"测试通过数 {passed} 不能大于总数 {total}。");
        }

        var failed = total - passed;
        var summary = $"单元测试 {passed}/{total} 通过";
        if (coverage is not null)
        {
            summary += $"，覆盖率 {coverage:P1}";
        }

        var artifact = new Artifact
        {
            TaskId = id,
            Type = ArtifactType.TestReport,
            Title = summary,
            Content = failures,
            Author = author,
            CreatedAt = happenedAt
        };

        db.Artifacts.Add(artifact);

        db.TestRuns.Add(new TestRun
        {
            TaskId = id,
            Total = total,
            Passed = passed,
            Failed = failed,
            Coverage = coverage,
            Failures = failures,
            Author = author,
            ReportedAt = happenedAt
        });

        task.UpdatedAt = recordedAt;
        task.LastActivityAt = recordedAt;

        db.StatusEvents.Add(new StatusEvent
        {
            TaskId = id,
            // 这不是状态迁移 —— from/to 留空
            FromStatus = null,
            ToStatus = null,
            Source = TaskEventSource.Agent,
            Actor = author,
            Note = summary,
            EventType = TaskEventTypes.TestReported,
            Payload = GuanfuJson.Serialize(new
            {
                total,
                passed,
                failed,
                coverage,
                occurredAt = HappenedAtPayload(happenedAt, recordedAt)
            }),
            CreatedAt = recordedAt,
            OccurredAt = OccurredAtIfBackdated(happenedAt, recordedAt)
        });

        await db.SaveChangesAsync(cancellationToken);

        return new TestResultDto(id, total, passed, failed, coverage, failures, author, happenedAt);
    }

    public async Task<StatusEventDto> PostEventAsync(
        Guid id,
        string message,
        TaskEventSource source = TaskEventSource.System,
        string? actor = null,
        DateTimeOffset? occurredAt = null,
        CancellationToken cancellationToken = default)
    {
        actor = ResolveActor(actor);
        var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken)
                   ?? throw new NotFoundException("任务", id);

        var recordedAt = clock.UtcNow;
        var happenedAt = ResolveOccurredAt(occurredAt, recordedAt);

        var evt = new StatusEvent
        {
            TaskId = id,
            // 这不是状态迁移 —— from/to 留空
            FromStatus = null,
            ToStatus = null,
            Source = source,
            Actor = actor,
            Note = message,
            EventType = TaskEventTypes.Note,
            Payload = GuanfuJson.Serialize(new
            {
                message,
                occurredAt = HappenedAtPayload(happenedAt, recordedAt)
            }),
            CreatedAt = recordedAt,
            OccurredAt = OccurredAtIfBackdated(happenedAt, recordedAt)
        };

        db.StatusEvents.Add(evt);
        task.UpdatedAt = recordedAt;
        task.LastActivityAt = recordedAt;

        await db.SaveChangesAsync(cancellationToken);
        return ToEventDto(evt);
    }

    /// <summary>
    /// 列任务的事件流水（新到旧）。
    ///
    /// 账本是观复三大能力之一，但以前只能从上下文里捞最近 N 条 ——
    /// 想翻一个任务完整的时间线做不到。
    /// </summary>
    public async Task<IReadOnlyList<StatusEventDto>> ListEventsAsync(
        Guid id,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        // 可见性口径与 GetAsync / ListEventPageAsync 一致：
        // 以前这里只判「任务存不存在」，团队形态下别人任务的时间线会被 MCP 读到。
        var exists = await db.Tasks.AsNoTracking().VisibleTo(Scope).AnyAsync(t => t.Id == id, cancellationToken);
        if (!exists)
        {
            throw new NotFoundException("任务", id);
        }

        var events = await db.StatusEvents
            .AsNoTracking()
            .Where(e => e.TaskId == id)
            .OrderByDescending(e => e.CreatedAt)
            .ThenByDescending(e => e.Id)
            .Take(Math.Clamp(limit, 1, 500))
            .ToListAsync(cancellationToken);

        return events.Select(ToEventDto).ToList();
    }

    public async Task<EventSliceDto> ListEventSliceAsync(
        Guid id,
        int limit = 50,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        // 可见性口径与 GetAsync / ListEventPageAsync 一致（见 ListEventsAsync）。
        var visible = await db.Tasks.AsNoTracking().VisibleTo(Scope).AnyAsync(t => t.Id == id, cancellationToken);
        if (!visible)
        {
            throw new NotFoundException("任务", id);
        }

        var query = db.StatusEvents.AsNoTracking().Where(e => e.TaskId == id);
        var total = await query.CountAsync(cancellationToken);
        var size = Math.Clamp(limit, 1, 500);
        var skip = Math.Max(offset, 0);

        var events = await query
            .OrderByDescending(e => e.CreatedAt)
            .ThenByDescending(e => e.Id)
            .Skip(skip)
            .Take(size)
            .ToListAsync(cancellationToken);

        return new EventSliceDto(events.Select(ToEventDto).ToList(), total, size, skip);
    }

    public async Task<TaskHistoryPage<StatusEventDto>> ListEventPageAsync(Guid id, int pageIndex, int pageSize,
        string? eventType = null, TaskEventSource? source = null, string? keyword = null,
        CancellationToken cancellationToken = default)
    {
        var tasks = db.Tasks.VisibleTo(Scope).Where(task => task.Id == id);
        var query = db.StatusEvents.AsNoTracking().Where(evt => tasks.Any(task => task.Id == evt.TaskId));
        if (!string.IsNullOrEmpty(eventType))
        {
            query = query.Where(evt => evt.EventType == eventType);
        }

        if (source is not null)
        {
            query = query.Where(evt => evt.Source == source.Value);
        }

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var term = keyword.Trim().ToLowerInvariant();
            query = query.Where(evt => (evt.Actor != null && evt.Actor.ToLower().Contains(term)) ||
                                       (evt.Note != null && evt.Note.ToLower().Contains(term)));
        }

        var total = await query.CountAsync(cancellationToken);
        pageSize = Math.Clamp(pageSize, 1, 100);
        pageIndex = Math.Clamp(pageIndex, 0, Math.Max(0, (total - 1) / pageSize));
        var events = await query.OrderByDescending(evt => evt.CreatedAt).ThenByDescending(evt => evt.Id)
            .Skip(pageIndex * pageSize).Take(pageSize).ToListAsync(cancellationToken);
        return new(events.Select(ToEventDto).ToList(), total, pageIndex);
    }

    public async Task<TaskActivityOverviewDto> GetActivityOverviewAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (!await db.Tasks.AsNoTracking().VisibleTo(Scope).AnyAsync(task => task.Id == id, cancellationToken))
        {
            throw new NotFoundException("任务", id);
        }

        // 收起来（废弃）的不计数 —— 页面上写的是「这个活有 N 个产物」
        var artifacts = await db.Artifacts.Where(a => a.TaskId == id).NotDeprecated().GroupBy(a => a.TaskId)
            .Select(g => new { Total = g.Count(), Documents = g.Count(a => ArtifactService.DocumentTypes.Contains(a.Type)) })
            .SingleOrDefaultAsync(cancellationToken);
        var events = db.StatusEvents.AsNoTracking().Where(evt => evt.TaskId == id);
        var groups = await events.GroupBy(evt => evt.EventType).Select(group => new { Type = group.Key, Count = group.Count() })
            .ToListAsync(cancellationToken);
        var handoffCount = groups.SingleOrDefault(group => group.Type == TaskEventTypes.Released)?.Count ?? 0;
        var handoff = handoffCount == 0 ? null : await events.Where(evt => evt.EventType == TaskEventTypes.Released)
            .OrderByDescending(evt => evt.OccurredAt ?? evt.CreatedAt).ThenByDescending(evt => evt.Id)
            .FirstOrDefaultAsync(cancellationToken);

        return new(artifacts?.Total ?? 0, groups.Sum(group => group.Count),
            groups.Select(group => group.Type).OfType<string>().Where(type => type.Length > 0).ToList(),
            handoffCount, handoff is null ? null : ToEventDto(handoff), artifacts?.Documents ?? 0);
    }

    /// <summary>归档 / 取消归档。归档不是删除 —— 流水、产物、评审全都留着。</summary>
    public async Task<TaskSummaryDto> SetArchivedAsync(
        Guid id,
        bool archived,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = await db.BeginWriteTransactionAsync(cancellationToken);
        var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken)
                   ?? throw new NotFoundException("任务", id);

        if (task.IsArchived != archived)
        {
            await MilestoneAcceptanceLock.EnsureEditableAsync(db, task.ProjectId, task.MilestoneId, cancellationToken);
            task.IsArchived = archived;
            task.UpdatedAt = clock.UtcNow;
            task.LastActivityAt = clock.UtcNow;

            db.StatusEvents.Add(new StatusEvent
            {
                TaskId = id,
                // 这不是状态迁移 —— from/to 留空
                FromStatus = null,
                ToStatus = null,
                Source = TaskEventSource.Human,
                Note = archived ? "归档任务" : "取消归档",
                EventType = TaskEventTypes.Archived,
                Payload = GuanfuJson.Serialize(new { archived }),
                CreatedAt = clock.UtcNow
            });

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        return await SummaryWithPendingAsync(task, cancellationToken);
    }

    /// <summary>
    /// 设置分派信息：负责人、优先级、截止日、权重。
    /// 传 null 的字段不动 —— 清空用空串（负责人）或专门的 API。
    /// </summary>
    public async Task<TaskSummaryDto> ClaimForMemberAsync(
        Guid id,
        Guid memberId,
        CancellationToken cancellationToken = default)
    {
        var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken)
                   ?? throw new NotFoundException("任务", id);

        var member = await db.Members.AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == memberId, cancellationToken)
            ?? throw new NotFoundException("成员", memberId);

        if (member.IsDisabled)
        {
            throw new GuanfuException("这个成员已停用，不能认领活。");
        }

        if (task.AssigneeMemberId is not null)
        {
            throw new GuanfuException("这个活已经有主人了 —— 要换人得让管理员来分派。");
        }

        if (!string.IsNullOrWhiteSpace(task.Assignee))
        {
            // 有名字但没归属成员 —— 那多半是 agent 认领的活（agent 认领走的是另一条路）。
            throw new GuanfuException("这个活已经被领走了（认领人 " + task.Assignee + "）。");
        }

        var now = clock.UtcNow;

        task.AssigneeMemberId = member.Id;
        task.Assignee = member.DisplayName;
        task.UpdatedAt = now;
        task.LastActivityAt = now;

        db.StatusEvents.Add(new StatusEvent
        {
            TaskId = id,
            FromStatus = null,
            ToStatus = null,
            Source = TaskEventSource.Human,
            Actor = member.DisplayName,
            Note = $"认领了这个活",
            EventType = TaskEventTypes.Assigned,
            Payload = GuanfuJson.Serialize(new
            {
                memberId = member.Id,
                memberName = member.DisplayName
            }),
            CreatedAt = now
        });

        await db.SaveChangesAsync(cancellationToken);

        var project = await db.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == task.ProjectId, cancellationToken);

        var pending = await PendingDependencyCountsAsync([id], cancellationToken);

        return ToSummary(task, project, pending.GetValueOrDefault(id));
    }

    public async Task<TaskSummaryDto> SetAssignmentAsync(
        Guid id,
        string? assignee = null,
        TaskPriority? priority = null,
        DateTimeOffset? dueAt = null,
        double? weight = null,
        CancellationToken cancellationToken = default,
        /// <summary>
        /// 负责人是哪个成员。
        ///
        /// 「负责人」那一列是给人看的名字，这一列才是**归属** ——
        /// 可见性按它算（普通成员只看自己的活）。
        /// </summary>
        Guid? assigneeMemberId = null,
        /// <summary>取消归属（放回「未分派」）。</summary>
        bool clearAssigneeMember = false)
    {
        var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken)
                   ?? throw new NotFoundException("任务", id);

        var changes = new List<string>();

        if (assignee is not null)
        {
            var value = string.IsNullOrWhiteSpace(assignee) ? null : assignee.Trim();
            if (task.Assignee != value)
            {
                task.Assignee = value;
                changes.Add($"负责人 → {value ?? "(未分派)"}");
            }
        }

        if (clearAssigneeMember && task.AssigneeMemberId is not null)
        {
            task.AssigneeMemberId = null;
            changes.Add("负责人归属 → 未分派");
        }

        if (assigneeMemberId is not null)
        {
            // 「管理员可以分配任务给其他人」—— 普通成员只能分给自己。
            // 这条判定在**服务层**：界面上的下拉只是方便，不是保证。
            var scope = Scope;

            if (scope is not null && !scope.IsAdmin && scope.MemberId != assigneeMemberId.Value)
            {
                throw new GuanfuException("只有管理员能把活分给别人。");
            }

            if (task.AssigneeMemberId != assigneeMemberId)
            {
                // 归属的人必须真的存在 —— 挂一个不存在的成员等于没挂。
                var member = await db.Members.AsNoTracking()
                    .FirstOrDefaultAsync(m => m.Id == assigneeMemberId.Value, cancellationToken)
                    ?? throw new NotFoundException("成员", assigneeMemberId.Value);

                task.AssigneeMemberId = member.Id;

                // 归属的是人，名字也该是人 —— 免得界面上写着 agent、归属却是人。
                if (string.IsNullOrWhiteSpace(task.Assignee))
                {
                    task.Assignee = member.DisplayName;
                    changes.Add($"负责人 → {member.DisplayName}");
                }
                else
                {
                    changes.Add($"负责人归属 → {member.DisplayName}");
                }
            }
        }

        if (priority is not null && task.Priority != priority.Value)
        {
            task.Priority = priority.Value;
            changes.Add($"优先级 → {priority.Value}");
        }

        if (dueAt is not null && task.DueAt != dueAt.Value)
        {
            task.DueAt = dueAt.Value;
            changes.Add($"截止日 → {dueAt.Value:u}");
        }

        if (weight is not null)
        {
            // 权重不能是 0 或负数 —— 进度是「权重和」的比例，
            // 出现 0 权重会让分母为 0，整个项目的进度就废了。
            var value = Math.Clamp(weight.Value, 0.01, 1000d);
            if (Math.Abs(task.Weight - value) > 0.0001)
            {
                task.Weight = value;
                changes.Add($"权重 → {value}");
            }
        }

        if (changes.Count > 0)
        {
            task.UpdatedAt = clock.UtcNow;
            task.LastActivityAt = clock.UtcNow;

            db.StatusEvents.Add(new StatusEvent
            {
                TaskId = id,
                // 这不是状态迁移 —— from/to 留空
                FromStatus = null,
                ToStatus = null,
                Source = TaskEventSource.Human,
                Note = string.Join("；", changes),
                EventType = TaskEventTypes.Assigned,
                Payload = GuanfuJson.Serialize(new
                {
                    assignee = task.Assignee,
                    priority = task.Priority.ToString(),
                    dueAt = task.DueAt,
                    weight = task.Weight
                }),
                CreatedAt = clock.UtcNow
            });

            await db.SaveChangesAsync(cancellationToken);
        }

        return await SummaryWithPendingAsync(task, cancellationToken);
    }

    public async Task<TaskContextDto> GetContextAsync(
        Guid id,
        int eventLimit = 20,
        CancellationToken cancellationToken = default,
        bool includeActivityDetails = true,
        bool excludeContent = false,
        int artifactOffset = 0,
        int? artifactLimit = null)
    {
        var task = await db.Tasks.AsNoTracking()
            .VisibleTo(Scope)
            .FirstOrDefaultAsync(t => t.Id == id, cancellationToken)
            ?? throw new NotFoundException("任务", id);

        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == task.ProjectId, cancellationToken);

        var plan = await db.Plans
            .AsNoTracking()
            .Where(p => p.TaskId == id)
            .OrderByDescending(p => p.Version)
            .FirstOrDefaultAsync(cancellationToken);

        var documents = await RelatedDocumentsQuery(db, id, task.ProjectId, task.MilestoneId)
            .ToListAsync(cancellationToken);

        List<ArtifactDto> artifacts = [];
        int? artifactTotal = null;
        if (includeActivityDetails)
        {
            // 收起来（废弃）的产物不进包：agent 取上下文是来接着干活的，
            // 登记错了的那条不该再被当成「这个活已有的产出」
            var query = db.Artifacts.AsNoTracking().Where(a => a.TaskId == id).NotDeprecated();
            IQueryable<Artifact> page = query.OrderBy(a => a.CreatedAt).ThenBy(a => a.Id).Skip(Math.Max(artifactOffset, 0));
            if (artifactLimit.HasValue)
            {
                artifactTotal = await query.CountAsync(cancellationToken);
                page = page.Take(Math.Clamp(artifactLimit.Value, 0, 100));
            }
            artifacts = await ArtifactService.ProjectRows(page, !excludeContent).ToListAsync(cancellationToken);
        }

        List<StatusEvent> events = !includeActivityDetails ? [] : await db.StatusEvents
            .AsNoTracking()
            .Where(e => e.TaskId == id)
            .OrderByDescending(e => e.CreatedAt)
            .Take(Math.Clamp(eventLimit, 1, 200))
            .ToListAsync(cancellationToken);

        var gitState = project?.RepoPath is { } repoPath
            ? await git.InspectAsync(repoPath, cancellationToken)
            : null;

        var projectContext = new ProjectContextDto(
            project?.Id ?? task.ProjectId,
            project?.Name ?? "(未知项目)",
            project?.RepoPath,
            gitState?.Branch ?? project?.DefaultBranch,
            gitState?.HeadSha,
            gitState?.Dirty ?? false,
            project?.RepoRemote);

        // 前置欠账也要真算 —— 上下文是 agent 开工前唯一的一次性信息包，
        // 这里给 0 就等于告诉它「没人挡着你」。
        var pending = await PendingDependencyCountsAsync([id], cancellationToken);

        // 项目级规约：人定的规矩，agent 开工前要读 ——
        // 「什么算做完」「提交怎么写」「测试怎么跑」都在这儿。
        // 生效的那份规约：项目级 + 任务所在里程碑的那一层
        var specDto = specService is not null
            ? await specService.GetEffectiveAsync(task.Id, cancellationToken)
            : await LoadProjectSpecFallbackAsync(task.ProjectId, cancellationToken);

        // 项目记忆的小份索引：跟这个活相关的、人置顶的，只带标题与摘要 —— 正文按需取。
        // 记忆是回忆层，规矩在规约里；两样一起给，agent 才分得清哪些建议参考、哪些必须照做。
        var memories = memoryService is not null && includeActivityDetails
            ? await memoryService.ContextIndexAsync(task.ProjectId, id, cancellationToken: cancellationToken)
            : null;

        return new TaskContextDto(
            ToSummary(task, project, pending.GetValueOrDefault(id)),
            projectContext,
            plan is null ? null : ToPlanDto(plan),
            documents.Select(ToDocumentDto).ToList(),
            artifacts,
            events.Select(ToEventDto).ToList(),
            TaskStatusMachine.AllowedFrom(task.Status).Select(s => s.ToString()).ToList(),
            specDto, artifactTotal, memories);
    }


    /// <summary>
    /// 没有规约服务时的退路：直接读项目级规约。
    ///
    /// 退路也得读得到 —— 上下文包里没有规约，agent 就只能靠猜「什么算做完」。
    /// </summary>
    private async Task<ProjectSpecDto> LoadProjectSpecFallbackAsync(
        Guid projectId,
        CancellationToken cancellationToken)
    {
        var spec = await db.ProjectSpecs.AsNoTracking()
            .FirstOrDefaultAsync(s => s.ProjectId == projectId, cancellationToken);

        return spec is null
            ? ProjectSpecDto.Empty(projectId)
            : ProjectSpecService.ToDto(spec);
    }

    /// <summary>
    /// 这个活上一个是谁拿的、为什么。
    ///
    /// 从账本里找最近一条「认领 / 释放」事件 —— 交接点要能查，
    /// 又不想为此多存一列（那个信息本来就在事件里）。
    /// </summary>
    private async Task<(string? AgentId, string? Reason)?> FindPreviousHoldingAsync(
        Guid taskId,
        CancellationToken cancellationToken)
    {
        // 「上一个是谁」= 最近一次认领或释放的人；
        // 「为什么」= 优先取他**放手时**写的理由，没有就取他**接活时**留的上下文。
        var last = await db.StatusEvents.AsNoTracking()
            .Where(e => e.TaskId == taskId &&
                        (e.EventType == TaskEventTypes.Claimed || e.EventType == TaskEventTypes.Released))
            .OrderByDescending(e => e.CreatedAt)
            .Select(e => new { e.Actor, e.EventType, e.Payload })
            .FirstOrDefaultAsync(cancellationToken);

        if (last is null)
        {
            return null;
        }

        var reason = ExtractEventNote(last.Payload);

        if (last.EventType == TaskEventTypes.Released && string.IsNullOrWhiteSpace(reason))
        {
            // 放手时没写理由 —— 退一步看他接活时留了什么上下文
            var claim = await db.StatusEvents.AsNoTracking()
                .Where(e => e.TaskId == taskId && e.EventType == TaskEventTypes.Claimed)
                .OrderByDescending(e => e.CreatedAt)
                .Select(e => e.Payload)
                .FirstOrDefaultAsync(cancellationToken);

            reason = ExtractEventNote(claim);
        }

        return (last.Actor, reason);
    }

    /// <summary>
    /// 从事件 payload 里取「为什么」（认领时留的 note / 释放时写的理由）。
    ///
    /// 取不到就返回 null —— 解析失败不该把整个流程带崩。
    /// </summary>
    internal static string? ExtractEventNote(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(payload);
            foreach (var name in new[] { "reason", "note" })
            {
                if (doc.RootElement.TryGetProperty(name, out var value) &&
                    value.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    var text = value.GetString();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        return text;
                    }
                }
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // 老事件 / 坏 payload —— 没有上下文而已，不该把领活搞挂
        }

        return null;
    }

    private static string? NormalizeBranch(string? branch)
    {
        if (string.IsNullOrWhiteSpace(branch)) return null;
        var name = branch.Trim();
        if (name.Any(char.IsControl) || name.Length > 1024)
            throw new GuanfuException("分支名不能含控制字符，长度最多 1024 个字符。");
        return name;
    }

    private async Task EnsureBoundBranchAsync(Guid taskId, TaskStatus target, CancellationToken ct)
    {
        // 在流转的写事务里读最新绑定，避免沿用长会话中跟踪的旧任务。
        var binding = await db.Tasks.AsNoTracking().Where(t => t.Id == taskId && t.BoundBranch != null)
            .Select(t => new { t.BoundBranch, t.Project!.RepoPath, t.Project.RepoRoot }).SingleOrDefaultAsync(ct);
        if (binding is null) return;

        var expected = binding.BoundBranch;
        var prefix = $"无法进入「{UiText.Status(target)}」，任务绑定分支「{expected}」。";
        if (string.IsNullOrWhiteSpace(binding.RepoPath) || string.IsNullOrWhiteSpace(binding.RepoRoot))
            throw new GuanfuException(prefix + "请先在项目设置中绑定本地仓库。");

        var directory = PathBoundary.ResolveRealPath(binding.RepoPath);
        if (!PathBoundary.IsSameOrInside(binding.RepoRoot, directory))
            throw new GuanfuException(prefix + "仓库目录已移出项目绑定范围，请检查项目设置。");

        string? actual;
        try
        {
            actual = await git.GetCurrentBranchAsync(directory, ct);
        }
        catch (GuanfuException ex)
        {
            // 读不到 git 时**照旧拒绝**（规矩 10）：读不出当前分支就没法证明人在对的分支上，
            // 放行等于给「绕过守卫」开一条路。但要把「为什么读不到」和「怎么排查」写清楚 ——
            // 以前只有一句「无法读取本地仓库的分支」，卡住的人不知道该找谁、怎么绕。
            // 解除绑定不教 agent 自己做：那是人的决定，这里只说「找人确认」。
            throw new GuanfuException(
                prefix + "观复读不到本地仓库的当前分支，所以没法确认人在对的分支上。" + Environment.NewLine +
                $"原因：{ex.Message}" + Environment.NewLine +
                "排查：① 运行观复的那个账号能不能读这个目录；② git 在不在 PATH 上；" +
                "③ 仓库是不是正在等 GPG 口令、索引被锁（.git/index.lock），或 10 秒内没响应。" + Environment.NewLine +
                "确实要过这一关：请与人确认后再解除任务的分支绑定，或者修好仓库后重试。",
                ex);
        }

        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            var current = actual is null ? "仓库当前处于游离 HEAD" : $"仓库当前分支为「{actual}」";
            throw new GuanfuException(
                $"{prefix}{current}，请切回「{expected}」后重试（cd {directory} && git switch {expected}）。");
        }
    }

    /// <summary>
    /// 前置任务都做完了吗？没做完就拒。
    ///
    /// 依赖只在两处强制：领取任务、推进到 InDev。别的状态随便走 ——
    /// 文档还没准备好就卡住人没意义，卡的是「要动手写代码」那一刻。
    /// </summary>
    private async Task EnsureDependenciesSatisfiedAsync(Guid taskId, CancellationToken cancellationToken)
    {
        var dependencies = await db.TaskDependencies
            .AsNoTracking()
            .Where(d => d.TaskId == taskId)
            .Select(d => new { d.DependsOnTaskId })
            .ToListAsync(cancellationToken);

        if (dependencies.Count == 0)
        {
            return;
        }

        var prerequisiteIds = dependencies.Select(d => d.DependsOnTaskId).Distinct().ToList();

        var prerequisites = await db.Tasks
            .AsNoTracking()
            .Where(t => prerequisiteIds.Contains(t.Id))
            .Select(t => new { t.Id, t.Key, t.Status })
            .ToListAsync(cancellationToken);

        // 前置被删了不算还欠着 —— 查不到的前置压根不会出现在这个列表里，
        // 于是自然被判成「已满足」。依赖指向空气时不该永远挡着。
        var pending = prerequisites.Where(p => p.Status != TaskStatus.Done).ToList();

        if (pending.Count == 0)
        {
            return;
        }

        var names = pending
            .Select(p => p.Key is null ? p.Id.ToString() : p.Key)
            .ToList();

        throw new GuanfuException(
            $"前置任务还没完成，不能开工: {string.Join("、", names)}。" +
            "先完成前置任务，或用 guanfu_remove_task_dependency 移除依赖。");
    }

    /// <summary>
    /// 决定任务的编号。没给就按项目内序号自动分配（REQ-001、REQ-002…）；
    /// 给了就用给的，但项目内不能重号。
    /// </summary>
    private async Task<string> ResolveKeyAsync(
        Guid projectId,
        TaskType type,
        string? requested,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            var key = requested.Trim();

            // 先用 SQL 粗筛一把，再在内存里归一化比较。
            // 归一化（只留字母数字、转小写）本身没法翻译成 SQL，只能在内存做，
            // 但完全不筛就等于把项目里所有编号都拉回内存 —— 粗筛之后只剩同前缀的那批。
            var candidates = await db.Tasks
                .Where(t => t.ProjectId == projectId && t.Key != null)
                .Where(KeyStartsWith(AlphaPrefixOf(key)))
                .Select(t => t.Key)
                .ToListAsync(cancellationToken);

            if (candidates.Any(k => k is not null && NormalizeKey(k) == NormalizeKey(key)))
            {
                throw new GuanfuException($"编号 {key} 在该项目里已经有了。");
            }

            if (await AliasTakenAsync(projectId, key, cancellationToken))
            {
                // 反过来也一样：旧号不能占用现行编号（规矩 12），现行编号也就不能占用旧号 ——
                // 两边只拦一边，新任务占了旧号，旧号就悄悄指到新任务上去了
                throw new GuanfuException(
                    $"编号 {key} 在这个项目里是登记过的旧编号（用 guanfu_list_task_key_aliases 查得到它指哪条任务），" +
                    "不能再给新任务用：换一个编号，或者先删掉那条旧编号。");
            }

            return key;
        }

        // 各类型独立计数：需求 REQ-001、缺陷 BUG-001、优化 OPT-001
        var prefix = TaskTypes.Prefix(type);

        // 同前缀的编号才影响本类型的序号 —— 只取这些，别把 BUG/OPT 的也拖回来。
        var sameProjectKeys = await db.Tasks
            .Where(t => t.ProjectId == projectId && t.Key != null)
            .Where(KeyStartsWith(prefix))
            .Select(t => t.Key)
            .ToListAsync(cancellationToken);

        var next = 1;
        foreach (var key in sameProjectKeys)
        {
            if (key is null)
            {
                continue;
            }

            // 只认「同前缀 + 能解析出数字」的，避免手填的编号把自动序号算歪
            var dash = key.LastIndexOf('-');
            if (dash <= 0)
            {
                continue;
            }

            if (!key[..dash].Equals(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!int.TryParse(key[(dash + 1)..], out var number))
            {
                continue;
            }

            next = Math.Max(next, number + 1);
        }

        // 自动排出来的号要是登记过的旧号（重排时并掉的活留下的），往后挪一个：
        // 占了它，按旧号找就找到新任务上去了
        string nextKey;
        do
        {
            nextKey = $"{prefix}-{next:000}";
            next++;
        }
        while (await AliasTakenAsync(projectId, nextKey, cancellationToken));

        return nextKey;
    }

    /// <summary>这个编号（归一化后比）在这个项目里是不是登记过的旧编号。</summary>
    private async Task<bool> AliasTakenAsync(Guid projectId, string key, CancellationToken cancellationToken)
    {
        var normalized = TaskKeys.Normalize(key);
        return normalized.Length != 0 && await db.TaskKeyAliases.AsNoTracking()
            .AnyAsync(a => a.ProjectId == projectId && a.AliasNormalized == normalized, cancellationToken);
    }

    /// <summary>
    /// SQL 侧的「编号以此开头」粗筛，**不区分大小写**。
    ///
    /// 以前写成 prefix/lower/upper 三种写法各比一次，混合大小写（"rEq-001"）
    /// 三种都不命中，粗筛直接把它漏掉 —— 后面的归一化比较再正确也没用，
    /// 于是重号就这么进了库。
    ///
    /// 现在两边都 lower 再比：SQLite 的 lower() 只管 ASCII，但编号里的字母段
    /// 本来就是 ASCII（REQ/BUG/OPT），中文编号没有大小写问题。
    /// 不用 LIKE：LIKE 的 % / _ 是通配符，而 SQLite 默认没有转义符，
    /// 也不受 case_sensitive_like 这个 pragma 的影响。
    ///
    /// 额外比一次「去掉连字符与下划线」的形式：编号可能写成
    /// 「REQ-001」/「req001」/「REQ_001」，粗筛要把这几种都圈进来，
    /// 否则精确的归一化比较连候选都看不到。
    ///
    /// 这只是**粗筛**（规矩 19）：精确的归一化比较仍然在内存里做。
    /// </summary>
    private static Expression<Func<TaskItem, bool>> KeyStartsWith(string prefix)
    {
        var lower = prefix.ToLowerInvariant();

        return t => t.Key != null &&
                    (t.Key.ToLower().StartsWith(lower)
                     || t.Key.Replace("-", "").Replace("_", "").ToLower().StartsWith(lower));
    }

    /// <summary>
    /// 取编号开头的字母段（"REQ-001" → "REQ"，"req001" → "req"）。
    ///
    /// 用来在 SQL 里粗筛候选编号：SQLite 的 LIKE 对 ASCII 大小写不敏感，
    /// 所以 "req" 和 "REQ" 筛出来的是同一批，剩下的归一化比较交给内存。
    /// 没有字母段（纯数字编号）就返回空串 —— 不筛，结果仍然正确。
    /// </summary>
    internal static string AlphaPrefixOf(string key)
    {
        var end = 0;
        while (end < key.Length && char.IsLetter(key[end]))
        {
            end++;
        }

        return key[..end];
    }

    /// <summary>
    /// 编号归一化：只留字母数字并转小写。
    /// 人嘴里的「req001」和库里的「REQ-001」得认成同一个编号，
    /// 少个连字符就不该让人再去猜写法。
    ///
    /// 实现放在 Domain 层（<see cref="TaskKeys"/>）——
    /// 基础设施层要给唯一索引算归一化列，两处口径必须一致。
    /// </summary>
    internal static string NormalizeKey(string value) => TaskKeys.Normalize(value);

    internal TaskSummaryDto ToSummary(TaskItem task, Project? project, int pendingDependencies = 0) =>
        ToSummary(task, project, clock.UtcNow, pendingDependencies);

    /// <summary>
    /// 任务 → DTO 的**唯一映射**。评审包（ReviewService）也复用它 ——
    /// 抄第二份就会漏字段：IsArchived / Assignee / Priority / DueAt / Weight /
    /// PendingDependencies / Stale 全都漏过一次，agent 拿到的评审包比列表还少信息。
    /// </summary>
    internal static TaskSummaryDto ToSummary(
        TaskItem task,
        Project? project,
        DateTimeOffset now,
        int pendingDependencies = 0)
    {
        var lastActivity = task.LastActivityAt ?? task.UpdatedAt;
        return new TaskSummaryDto(
            task.Id,
            task.ProjectId,
            project?.Name ?? string.Empty,
            task.Title,
            task.Status,
            task.ClaimedByAgentId,
            task.LeaseExpiresAt,
            task.UpdatedAt,
            task.LastActivityAt,
            (now - lastActivity).TotalHours > StaleAfterHours,
            task.MilestoneId,
            task.Key,
            task.Type,
            task.IsArchived,
            task.Assignee,
            task.AssigneeMemberId,
            task.Priority,
            task.DueAt,
            task.Weight,
            pendingDependencies,
            task.Description,
            task.BoundBranch);
    }

    internal static StatusEventDto ToEventDto(StatusEvent e) => new(
        e.Id,
        e.FromStatus,
        e.ToStatus,
        e.Source.ToString(),
        e.Actor,
        e.Note,
        e.CreatedAt,
        e.EventType,
        e.Payload,
        e.OccurredAt);

    internal static DocumentDto ToDocumentDto(Document d) => new(
        d.Id,
        d.FileName,
        d.SizeBytes,
        d.Format.ToString(),
        d.Kind,
        d.Parsed,
        d.UploadedAt,
        d.ParseError,
        d.StoredPath,
        d.TaskId,
        d.MilestoneId,
        d.ProjectId,
        d.IsDeprecated,
        d.DeprecatedAt,
        d.DeprecatedBy,
        d.DeprecatedReason);

    internal static ArtifactDto ToArtifactDto(Artifact a) => new(
        a.Id,
        a.Type.ToString(),
        a.Title,
        a.Content,
        a.ExternalPath,
        a.CommitSha,
        a.Branch,
        a.Author,
        a.CreatedAt,
        a.Revision,
        a.UpdatedAt,
        a.EditedBy,
        a.IsDeprecated,
        a.DeprecatedAt,
        a.DeprecatedBy,
        a.DeprecatedReason);

    internal static PlanDto ToPlanDto(Plan p) => new(
        p.Id,
        p.Version,
        p.Background,
        p.Understanding,
        p.Breakdown,
        p.AcceptanceCriteria,
        p.Risks,
        p.Author,
        p.CreatedAt);
}
