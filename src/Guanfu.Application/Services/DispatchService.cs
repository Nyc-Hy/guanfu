using Microsoft.EntityFrameworkCore;
using Guanfu.Domain;

namespace Guanfu.Application.Services;

/// <summary>
/// 调度视图：**现在什么能干、什么卡着、谁在干**。
///
/// agent-native PM 缺的就是这一块。
/// 以前 agent 要自己 list 一堆任务、自己判断哪个能开工、
/// 自己算「我是不是该等那个任务」—— 全靠它自己拼。
/// 现在这些判断观复替它做：依赖链、租约占用都在库里，
/// 缺的只是一个把它们组织起来的查询。
///
/// 三桶：
/// - **Ready（现在能干的）**：前置全清、没人占着 —— 可以直接领；
/// - **InProgress（有人在干的）**：租约还活着；
/// - **Blocked（卡着的）**：还有前置没做完，带上卡它的是谁、链有多深。
/// </summary>
public interface IDispatchService
{
    Task<DispatchPage> GetPageAsync(Guid projectId, DispatchFilter filter, int pageIndex, int pageSize,
        CancellationToken cancellationToken = default);

    Task<DispatchBoardDto> GetAsync(Guid projectId, int limit = 20, CancellationToken cancellationToken = default);

    /// <summary>
    /// 「先干哪个」—— 给候选活排个序，并说清**为什么**是它。
    ///
    /// 调度板回答「什么能干」，这个回答「先干哪个」：
    /// 同样能干的活有五个，agent 挑哪个、为什么挑，是两回事。
    /// 排序要**可解释** —— agent 看得懂理由，人也看得懂凭什么。
    /// </summary>
    Task<IReadOnlyList<DispatchSuggestionDto>> SuggestAsync(
        Guid projectId,
        int limit = 10,
        string? excludeAgentId = null,
        CancellationToken cancellationToken = default,
        /// <summary>谁在问。指派给他的活排前面（人工指派也是干预）。</summary>
        string? forAgentId = null);
}

public sealed record DispatchFilter(
    string View, Guid? MilestoneId, bool Unscheduled, string Keyword, string? Assignee, TaskStatus? Status)
{
    public bool MatchesScope(Guid? milestoneId) =>
        Unscheduled ? milestoneId is null : MilestoneId is null || MilestoneId == milestoneId;

    public bool MatchesText(string title, string? key, string? assignee) =>
        (string.IsNullOrWhiteSpace(Assignee) || assignee == Assignee) &&
        (title.Contains(Keyword, StringComparison.OrdinalIgnoreCase) ||
         key?.Contains(Keyword, StringComparison.OrdinalIgnoreCase) == true);
}

public sealed record DispatchPage(
    DispatchBoardDto Board,
    IReadOnlyList<DispatchTaskDto> Tasks,
    IReadOnlyList<DispatchSuggestionDto> Suggestions,
    IReadOnlyDictionary<TaskStatus, int> StatusCounts,
    int Total, int PageIndex);

/// <summary>调度板上的一条任务。</summary>
public sealed record DispatchTaskDto(
    Guid Id,
    string? Key,
    string Title,
    TaskStatus Status,
    TaskType Type,
    string? Assignee,
    /// <summary>领着这个活的 agent（租约里的）。</summary>
    string? ClaimedBy,
    /// <summary>还差几个前置任务。</summary>
    int PendingDependencies,
    /// <summary>卡住它的前置任务编号（直接前置，未完成的那些）。</summary>
    IReadOnlyList<string> BlockedBy,
    /// <summary>阻塞链多深。0 = 能开工；1 = 等一层；越大等得越久。</summary>
    int BlockDepth,
    /// <summary>在项目进度里的权重。</summary>
    double Weight,
    DateTimeOffset CreatedAt)
{
    public string? BlockReason { get; init; }
}

/// <summary>一条调度建议：这个活为什么排在这儿。</summary>
public sealed record DispatchSuggestionDto(
    Guid TaskId,
    string? Key,
    string Title,
    TaskType Type,
    TaskPriority Priority,
    double Weight,
    string Status,
    /// <summary>排序分（越高越该先做）。</summary>
    double Score,
    /// <summary>为什么推荐它 —— agent 要知道，人也要看得懂。</summary>
    IReadOnlyList<string> Reasons,
    /// <summary>它做完能解锁几个任务（别人在等它）。</summary>
    int Unblocks,
    DateTimeOffset CreatedAt,
    /// <summary>人工排的位次（为空 = 没排）。</summary>
    int? PinnedOrder = null,
    /// <summary>指派给了谁。</summary>
    string? Assignee = null);

/// <summary>调度板。</summary>
public sealed record DispatchBoardDto(
    Guid ProjectId,
    IReadOnlyList<DispatchTaskDto> Ready,
    IReadOnlyList<DispatchTaskDto> InProgress,
    IReadOnlyList<DispatchTaskDto> Blocked,
    int ReadyCount,
    int InProgressCount,
    int BlockedCount);

public sealed class DispatchService(
    IAppDbContext db,
    IClock clock,
    ICurrentMemberScope? currentMember = null) : IDispatchService
{
    /// <summary>当前身份（没人登录 = 单人本机模式 = 不过滤）。</summary>
    private MemberScope? Scope => currentMember?.Current;
    public Task<IReadOnlyList<DispatchSuggestionDto>> SuggestAsync(
        Guid projectId,
        int limit = 10,
        string? excludeAgentId = null,
        CancellationToken cancellationToken = default,
        string? forAgentId = null) =>
        RankSuggestionsAsync(projectId, Math.Clamp(limit, 1, 50), null, excludeAgentId, forAgentId, cancellationToken);

    private async Task<IReadOnlyList<DispatchSuggestionDto>> RankSuggestionsAsync(
        Guid projectId, int take, DispatchFilter? filter, string? excludeAgentId, string? forAgentId,
        CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;

        // 可见性：调度板也是一条「读」的路 —— 成员不该在「现在能干」里
        // 看见别人的活（那等于把别人的计划摊开）。
        var tasks = await db.Tasks.AsNoTracking()
            .VisibleTo(Scope)
            .Where(t => t.ProjectId == projectId &&
                        !t.IsArchived &&
                        t.Status != TaskStatus.Done &&
                        t.Status != TaskStatus.Cancelled)
            .Select(t => new
            {
                t.Id, t.Key, t.Title, t.Type, t.Priority, t.Weight, t.Status,
                t.CreatedAt, t.ClaimedByAgentId, t.LeaseExpiresAt,
                t.Assignee, t.PinnedOrder, t.MilestoneId
            })
            .ToListAsync(cancellationToken);

        if (tasks.Count == 0)
        {
            return [];
        }

        var ids = tasks.Select(t => t.Id).ToList();
        var byId = tasks.ToDictionary(t => t.Id);

        // 依赖的两个方向都要：
        // 正向（我依赖它）用来判断能不能开工，反向（谁依赖我）用来算「做完能解锁几个」。
        var deps = await db.TaskDependencies.AsNoTracking()
            .Where(d => ids.Contains(d.TaskId) && d.Type == DependencyType.BlockedBy)
            .Select(d => new { d.TaskId, d.DependsOnTaskId })
            .ToListAsync(cancellationToken);

        var forward = deps
            .GroupBy(d => d.TaskId)
            .ToDictionary(g => g.Key, g => g.Select(d => d.DependsOnTaskId).Distinct().ToList());

        var reverse = deps
            .GroupBy(d => d.DependsOnTaskId)
            .ToDictionary(g => g.Key, g => g.Select(d => d.TaskId).Distinct().ToList());

        // 已完成的前置（可能不在这个项目里，也要算数）
        var doneIds = await db.Tasks.AsNoTracking()
            .Where(t => deps.Select(d => d.DependsOnTaskId).Contains(t.Id) && t.Status == TaskStatus.Done)
            .Select(t => t.Id)
            .ToListAsync(cancellationToken);

        var done = doneIds.ToHashSet();

        // 每个活的上一个持有者（最近的认领 / 释放事件）——
        // 用来判断「这活是不是某个 agent 刚放下的」。
        var holderEvents = await db.StatusEvents.AsNoTracking()
            .Where(e => ids.Contains(e.TaskId) &&
                        (e.EventType == TaskEventTypes.Claimed || e.EventType == TaskEventTypes.Released))
            .OrderBy(e => e.CreatedAt)
            .Select(e => new { e.TaskId, e.Actor })
            .ToListAsync(cancellationToken);

        var lastHolders = holderEvents
            .GroupBy(e => e.TaskId)
            .ToDictionary(g => g.Key, g => g.Last().Actor);

        var suggestions = new List<DispatchSuggestionDto>();

        foreach (var task in tasks)
        {
            if (task.Status == TaskStatus.Blocked ||
                (filter is not null && (!filter.MatchesScope(task.MilestoneId) ||
                    !filter.MatchesText(task.Title, task.Key, task.Assignee))))
            {
                continue;
            }

            // 前置没做完 → 现在不能开工
            var blockers = forward.TryGetValue(task.Id, out var list)
                ? list.Where(b => !done.Contains(b)).ToList()
                : [];

            if (blockers.Count > 0)
            {
                continue;
            }

            // 有人在干 → 不是候选
            var held = task.LeaseExpiresAt is not null && task.LeaseExpiresAt.Value > now;
            if (held)
            {
                continue;
            }

            // 排除某个 agent 的活：**手上占着的**（本来就不算候选）
            // 与**刚放下的**（上一个持有者是他）——
            // agent 常问「还有什么该我干的」，别把刚放下的活又推回给它。
            if (!string.IsNullOrWhiteSpace(excludeAgentId))
            {
                var heldBy = task.ClaimedByAgentId;
                var lastHolder = lastHolders.TryGetValue(task.Id, out var h) ? h : null;

                if (string.Equals(heldBy, excludeAgentId, StringComparison.Ordinal) ||
                    string.Equals(lastHolder, excludeAgentId, StringComparison.Ordinal))
                {
                    continue;
                }
            }

            // 解锁数：还有几个任务在等它
            var unblocks = reverse.TryGetValue(task.Id, out var waiting)
                ? waiting.Count(w => !byId.TryGetValue(w, out var t) || t.Status != TaskStatus.Done)
                : 0;

            var reasons = new List<string>();
            var score = 0d;

            // 人工排的位次：最硬的信号 —— 人说先干它，那就先干它
            if (task.PinnedOrder is int pinnedOrder)
            {
                score += 1000 - Math.Min(pinnedOrder, 999);
                reasons.Add($"人工排在第 {pinnedOrder} 位");
            }

            // 指派给谁了：被问的那个人，这活就是他的
            if (!string.IsNullOrWhiteSpace(forAgentId) &&
                string.Equals(task.Assignee, forAgentId, StringComparison.Ordinal))
            {
                score += 200;
                reasons.Add("指派给你");
            }

            var priorityPoints = PriorityPoints(task.Priority);
            score += priorityPoints;
            reasons.Add(task.Priority switch
            {
                TaskPriority.Critical => "优先级：紧急",
                TaskPriority.High => "优先级：高",
                TaskPriority.Low => "优先级：低",
                _ => "优先级：普通"
            });

            if (task.Weight > 1)
            {
                score += task.Weight * 5;
                reasons.Add($"权重 {task.Weight:0.##}");
            }

            // 等得越久越该做 —— 防饥饿
            var waitedDays = Math.Max(0, (now - task.CreatedAt).TotalDays);
            if (waitedDays >= 1)
            {
                score += Math.Min(waitedDays * 2, 30);
                reasons.Add($"已等 {(int)waitedDays} 天");
            }

            if (unblocks > 0)
            {
                score += Math.Min(unblocks * 8, 40);
                reasons.Add($"做完能解锁 {unblocks} 个任务");
            }

            suggestions.Add(new DispatchSuggestionDto(
                task.Id,
                task.Key,
                task.Title,
                task.Type,
                task.Priority,
                task.Weight,
                task.Status.ToString(),
                Math.Round(score, 1),
                reasons,
                unblocks,
                task.CreatedAt,
                task.PinnedOrder,
                task.Assignee));
        }

        // 人工排期的在前（分数里已经加了 1000+），其余按分；同分按老的先做
        return suggestions
            .OrderByDescending(s => s.Score)
            .ThenBy(s => s.CreatedAt)
            .ThenBy(s => s.TaskId)
            .Take(take)
            .ToList();
    }

    private static double PriorityPoints(TaskPriority priority) => priority switch
    {
        TaskPriority.Critical => 40,
        TaskPriority.High => 30,
        TaskPriority.Normal => 20,
        _ => 10
    };

    public Task<DispatchBoardDto> GetAsync(
        Guid projectId,
        int limit = 20,
        CancellationToken cancellationToken = default) =>
        BuildBoardAsync(projectId, Math.Clamp(limit, 1, 200), null, cancellationToken);

    public async Task<DispatchPage> GetPageAsync(
        Guid projectId, DispatchFilter filter, int pageIndex, int pageSize, CancellationToken cancellationToken = default)
    {
        var board = await BuildBoardAsync(projectId, int.MaxValue, filter, cancellationToken);
        IReadOnlyList<DispatchSuggestionDto> suggestions = filter.View == "suggest"
            ? await RankSuggestionsAsync(projectId, 10, filter, null, null, cancellationToken)
            : [];
        var tasks = filter.View switch
        {
            "ready" => board.Ready,
            "blocked" => board.Blocked,
            "inprogress" => board.InProgress,
            "suggest" => OrderSuggestions(suggestions, board.Ready),
            _ => []
        };

        var matching = tasks.Where(task => filter.MatchesText(task.Title, task.Key, task.Assignee)).ToList();
        var counts = matching.GroupBy(task => task.Status).ToDictionary(group => group.Key, group => group.Count());
        var filtered = filter.Status is { } status ? matching.Where(task => task.Status == status).ToList() : matching;
        var size = Math.Clamp(pageSize, 1, 100);
        var index = Math.Clamp(pageIndex, 0, Math.Max(0, (filtered.Count - 1) / size));
        var page = filtered.Skip(index * size).Take(size).ToList();
        return new DispatchPage(board with { Ready = [], InProgress = [], Blocked = [] },
            page, suggestions, counts, filtered.Count, index);
    }

    private static IReadOnlyList<DispatchTaskDto> OrderSuggestions(
        IReadOnlyList<DispatchSuggestionDto> suggestions, IReadOnlyList<DispatchTaskDto> ready)
    {
        var byId = ready.ToDictionary(task => task.Id);
        return suggestions.Where(suggestion => byId.ContainsKey(suggestion.TaskId))
            .Select(suggestion => byId[suggestion.TaskId]).ToList();
    }

    private async Task<DispatchBoardDto> BuildBoardAsync(
        Guid projectId, int take, DispatchFilter? filter, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;

        var tasks = await db.Tasks.AsNoTracking()
            .VisibleTo(Scope)
            .Where(t => t.ProjectId == projectId &&
                        !t.IsArchived &&
                        t.Status != TaskStatus.Done &&
                        t.Status != TaskStatus.Cancelled)
            .ToListAsync(cancellationToken);

        if (tasks.Count == 0)
        {
            return new DispatchBoardDto(projectId, [], [], [], 0, 0, 0);
        }

        var ids = tasks.Select(t => t.Id).ToList();
        var byId = tasks.ToDictionary(t => t.Id);

        // 依赖只取「我依赖的那些」—— 库里存的是一种方向，Blocks 会翻成对偶。
        var deps = await db.TaskDependencies.AsNoTracking()
            .Where(d => ids.Contains(d.TaskId) && d.Type == DependencyType.BlockedBy)
            .Select(d => new { d.TaskId, d.DependsOnTaskId })
            .ToListAsync(cancellationToken);

        var depsByTask = deps
            .GroupBy(d => d.TaskId)
            .ToDictionary(g => g.Key, g => g.Select(d => d.DependsOnTaskId).Distinct().ToList());

        // 每个任务的前置是否已完成
        var doneIds = tasks
            .Where(t => t.Status == TaskStatus.Done)
            .Select(t => t.Id)
            .ToHashSet();

        // 已完成但被归档/取消的前置也算没做完 —— 只有真正 Done 才算数。
        var allTaskStates = await db.Tasks.AsNoTracking()
            .Where(t => deps.Select(d => d.DependsOnTaskId).Contains(t.Id))
            .Select(t => new { t.Id, t.Status })
            .ToListAsync(cancellationToken);

        var doneSet = allTaskStates.Where(s => s.Status == TaskStatus.Done).Select(s => s.Id).ToHashSet();
        doneSet.UnionWith(doneIds);

        var scopedTasks = filter is null ? tasks : tasks.Where(task => filter.MatchesScope(task.MilestoneId)).ToList();
        var blockedIds = scopedTasks.Where(task => task.Status == TaskStatus.Blocked).Select(task => task.Id).ToList();
        var reasons = await db.StatusEvents.AsNoTracking()
            .Where(evt => blockedIds.Contains(evt.TaskId) && evt.ToStatus == TaskStatus.Blocked)
            .GroupBy(evt => evt.TaskId)
            .Select(group => new
            {
                TaskId = group.Key,
                Note = group.OrderByDescending(evt => evt.CreatedAt).ThenByDescending(evt => evt.Id)
                    .Select(evt => evt.Note).FirstOrDefault()
            })
            .ToDictionaryAsync(evt => evt.TaskId, evt => evt.Note, cancellationToken);

        var depthCache = new Dictionary<Guid, int>();

        int DepthOf(Guid taskId, HashSet<Guid> visiting)
        {
            if (depthCache.TryGetValue(taskId, out var cached))
            {
                return cached;
            }

            // 环（理论上服务层不允许，但别在这儿炸掉）
            if (!visiting.Add(taskId))
            {
                return 0;
            }

            var blockers = depsByTask.TryGetValue(taskId, out var list) ? list : [];
            var depth = 0;

            foreach (var blockerId in blockers)
            {
                if (doneSet.Contains(blockerId))
                {
                    continue;
                }

                var sub = DepthOf(blockerId, visiting);
                depth = Math.Max(depth, sub + 1);
            }

            visiting.Remove(taskId);
            depthCache[taskId] = depth;
            return depth;
        }

        var ready = new List<DispatchTaskDto>();
        var inProgress = new List<DispatchTaskDto>();
        var blocked = new List<DispatchTaskDto>();

        foreach (var task in scopedTasks)
        {
            var blockers = depsByTask.TryGetValue(task.Id, out var list)
                ? list.Where(b => !doneSet.Contains(b)).ToList()
                : [];

            // visiting 传空的：里面装的是「递归路径上的人」，
            // 预置自己会被当成环，深度直接算成 0。
            var depth = blockers.Count == 0
                ? 0
                : DepthOf(task.Id, new HashSet<Guid>());

            var leaseAlive = task.ClaimedByAgentId is not null &&
                            task.LeaseExpiresAt is not null &&
                            task.LeaseExpiresAt.Value > now;

            var dto = new DispatchTaskDto(
                task.Id,
                task.Key,
                task.Title,
                task.Status,
                task.Type,
                task.Assignee,
                // 租约过期的「前主人」不算现在在干 —— 免得看板上显示有人占着，其实没人管
                leaseAlive ? task.ClaimedByAgentId : null,
                blockers.Count,
                blockers
                    .Select(b => byId.TryGetValue(b, out var t) ? (t.Key ?? b.ToString()) : b.ToString())
                    .ToList(),
                depth,
                task.Weight,
                task.CreatedAt)
            {
                BlockReason = task.Status == TaskStatus.Blocked ? reasons.GetValueOrDefault(task.Id) : null
            };

            if (task.Status == TaskStatus.Blocked || blockers.Count > 0)
            {
                blocked.Add(dto);
            }
            else if (leaseAlive)
            {
                inProgress.Add(dto);
            }
            else
            {
                ready.Add(dto);
            }
        }

        // 排序：能干的按「优先级 → 权重 → 创建时间」；
        // 卡着的按「链深 → 创建时间」—— 等得越久越靠前。
        ready = ready
            .OrderByDescending(t => t.Weight)
            .ThenBy(t => t.CreatedAt)
            .ThenBy(t => t.Id)
            .ToList();

        inProgress = inProgress.OrderBy(t => t.CreatedAt).ThenBy(t => t.Id).ToList();

        blocked = blocked
            .OrderByDescending(t => t.BlockDepth)
            .ThenBy(t => t.CreatedAt)
            .ThenBy(t => t.Id)
            .ToList();

        return new DispatchBoardDto(
            projectId,
            ready.Take(take).ToList(),
            inProgress.Take(take).ToList(),
            blocked.Take(take).ToList(),
            ready.Count,
            inProgress.Count,
            blocked.Count);
    }
}
