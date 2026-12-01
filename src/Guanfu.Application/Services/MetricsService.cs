using Microsoft.EntityFrameworkCore;
using Guanfu.Application.Contracts;
using Guanfu.Domain;

namespace Guanfu.Application.Services;

public sealed record StatusCountDto(string Status, int Count);

public sealed record ThroughputPointDto(string Week, int Completed);

public sealed record ProjectMetricsDto(
    Guid ProjectId,
    string Name,
    int TotalTasks,
    int DoneTasks,
    int BlockedTasks,
    int StaleTasks,
    int ActiveTasks,
    double Progress,
    IReadOnlyList<StatusCountDto> StatusCounts,
    IReadOnlyList<ThroughputPointDto> Throughput,
    double? AvgCycleHours,
    double? TestPassRate,
    int OpenApprovals,
    double? AvgTestCoverage);

public interface IMetricsService
{
    Task<ProjectMetricsDto> GetProjectMetricsAsync(Guid projectId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ProjectMetricsDto>> GetAllAsync(CancellationToken cancellationToken = default);
}

public sealed class MetricsService(
    IAppDbContext db,
    IClock clock,
    ICurrentMemberScope? currentMember = null) : IMetricsService
{
    /// <summary>当前身份（没人登录 = 单人本机模式 = 不过滤）。</summary>
    private MemberScope? Scope => currentMember?.Current;
    private const int StaleAfterHours = 72;
    private const int ThroughputWeeks = 8;

    /// <summary>
    /// 统计用得上的那几列。整行任务实体带着描述捞进来，几千个任务就是好几兆内存，
    /// 而首页 15 秒就要算一遍。
    /// </summary>
    private sealed record MetricRow(
        Guid Id,
        Guid ProjectId,
        Guid? ParentTaskId,
        bool IsArchived,
        TaskStatus Status,
        double Weight,
        DateTimeOffset CreatedAt,
        DateTimeOffset? LastActivityAt,
        DateTimeOffset UpdatedAt) : IProgressTask;

    /// <summary>一个任务历次测试的合计 —— 通过率是按项目聚合的，不是取最近一次。</summary>
    private readonly record struct TestAggregate(int Total, int Passed, int Covered, double CoverageSum);

    /// <summary>一次查完几个项目的原料，各项目再从里面各取各的。</summary>
    private sealed class MetricsData
    {
        public Dictionary<Guid, List<MetricRow>> TasksByProject { get; } = [];

        /// <summary>这些项目里的「已完成」事件：任务 id + 发生时间。</summary>
        public List<(Guid TaskId, DateTimeOffset CreatedAt)> DoneEvents { get; } = [];

        public Dictionary<Guid, TestAggregate> TestsByProject { get; } = [];

        public Dictionary<Guid, int> ApprovalsByProject { get; } = [];
    }

    public async Task<ProjectMetricsDto> GetProjectMetricsAsync(Guid projectId, CancellationToken cancellationToken = default)
    {
        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == projectId, cancellationToken)
                      ?? throw new NotFoundException("项目", projectId);

        var data = await LoadAsync([projectId], cancellationToken);

        return Build(
            project,
            data.TasksByProject.GetValueOrDefault(projectId) ?? [],
            data,
            data.ApprovalsByProject.GetValueOrDefault(projectId));
    }

    public async Task<IReadOnlyList<ProjectMetricsDto>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        // 归档的项目不出现在总览的度量看板上（它已经从人的眼前收起来了）
        var projects = await db.Projects.AsNoTracking()
            .Where(p => !p.IsArchived)
            .OrderBy(p => p.CreatedAt)
            .ToListAsync(cancellationToken);
        if (projects.Count == 0)
        {
            return [];
        }

        var data = await LoadAsync(projects.Select(p => p.Id).ToList(), cancellationToken);

        var result = new List<ProjectMetricsDto>(projects.Count);

        foreach (var project in projects)
        {
            result.Add(Build(
                project,
                data.TasksByProject.GetValueOrDefault(project.Id) ?? [],
                data,
                data.ApprovalsByProject.GetValueOrDefault(project.Id)));
        }

        return result;
    }

    /// <summary>
    /// 一次把几个项目的原料全捞出来再按项目分组 —— 逐个项目跑一遍是 1+5P 次查询。
    ///
    /// 每一路都只取用得上的列、能交给 SQL 数的就交给 SQL：事件流水只增不减，
    /// 整行拉回来（带 Payload）只为数个数，表越大越吃亏。
    /// </summary>
    private async Task<MetricsData> LoadAsync(List<Guid> projectIds, CancellationToken cancellationToken)
    {
        var data = new MetricsData();

        // 可见性：计数也要按身份收 —— 否则「这个项目有 40 个活」本身就是一种泄露。
        var tasks = await db.Tasks.AsNoTracking()
            .VisibleTo(Scope)
            .Where(t => projectIds.Contains(t.ProjectId))
            .Select(t => new MetricRow(
                t.Id, t.ProjectId, t.ParentTaskId, t.IsArchived, t.Status, t.Weight,
                t.CreatedAt, t.LastActivityAt, t.UpdatedAt))
            .ToListAsync(cancellationToken);

        foreach (var task in tasks)
        {
            if (!data.TasksByProject.TryGetValue(task.ProjectId, out var list))
            {
                list = [];
                data.TasksByProject[task.ProjectId] = list;
            }

            list.Add(task);
        }

        var doneEvents = await db.StatusEvents
            .AsNoTracking()
            .Where(e => e.ToStatus == TaskStatus.Done &&
                        db.Tasks.Any(t => t.Id == e.TaskId && projectIds.Contains(t.ProjectId)))
            .Select(e => new { e.TaskId, e.CreatedAt })
            .ToListAsync(cancellationToken);

        data.DoneEvents.AddRange(doneEvents.Select(e => (e.TaskId, e.CreatedAt)));

        // 按任务聚合：一组就是「这个任务历次测试的合计」，行数最多跟任务数一样多。
        // 看不见的任务（别的成员的）不进账 —— 用上面的可见任务集合在内存里对一遍。
        var testsByTask = await db.TestRuns
            .AsNoTracking()
            .Where(r => db.Tasks.Any(t => t.Id == r.TaskId && projectIds.Contains(t.ProjectId)))
            .GroupBy(r => r.TaskId)
            .Select(g => new
            {
                TaskId = g.Key,
                Total = g.Sum(x => x.Total),
                Passed = g.Sum(x => x.Passed),
                Covered = g.Count(x => x.Coverage != null),
                CoverageSum = g.Sum(x => x.Coverage ?? 0d)
            })
            .ToListAsync(cancellationToken);

        var projectOfTask = tasks.ToDictionary(t => t.Id, t => t.ProjectId);

        foreach (var row in testsByTask)
        {
            if (!projectOfTask.TryGetValue(row.TaskId, out var projectId))
            {
                continue;
            }

            var previous = data.TestsByProject.GetValueOrDefault(projectId);
            data.TestsByProject[projectId] = new TestAggregate(
                previous.Total + row.Total,
                previous.Passed + row.Passed,
                previous.Covered + row.Covered,
                previous.CoverageSum + row.CoverageSum);
        }

        // 过期的待审不算「待审」—— 不然这个数只会单调上涨
        var now = clock.UtcNow;

        var approvals = await db.Approvals
            .AsNoTracking()
            .Where(a => a.ProjectId != null && projectIds.Contains(a.ProjectId.Value) &&
                        a.Status == ApprovalStatus.Pending && a.ExpiresAt > now)
            .GroupBy(a => a.ProjectId!.Value)
            .Select(g => new { ProjectId = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        foreach (var approval in approvals)
        {
            data.ApprovalsByProject[approval.ProjectId] = approval.Count;
        }

        return data;
    }

    private ProjectMetricsDto Build(
        Project project,
        IReadOnlyList<MetricRow> tasks,
        MetricsData data,
        int? openApprovals)
    {
        // 与项目进度、里程碑同一口径：排除归档与取消，子任务归并到父任务
        var counted = TaskProgress.Countable(tasks);
        var progress = TaskProgress.Weighted(counted);

        var now = clock.UtcNow;

        // ---- 停滞：最近一次动静超过阈值 ----
        var stale = counted.Count(t => now - (t.LastActivityAt ?? t.UpdatedAt) > TimeSpan.FromHours(StaleAfterHours));

        var taskById = tasks.ToDictionary(t => t.Id);

        // 状态机允许 Done → Blocked → … → Done，同一个任务会有多条 Done 事件。
        // 流速与周期都只认每个任务的**最后一次** Done：不去重的话一次返工
        // 就被算成两次交付，流速虚高、平均周期偏小。
        // 归档任务的历史交付也不再计入 —— 与进度口径保持一致。
        var lastDoneByTask = data.DoneEvents
            .Where(e => taskById.TryGetValue(e.TaskId, out var t) && !t.IsArchived)
            .GroupBy(e => e.TaskId)
            .Select(g => g.OrderByDescending(e => e.CreatedAt).First())
            .ToList();

        // ---- 流速：最近 N 周每周完成数 ----
        var throughput = new List<ThroughputPointDto>();
        var currentWeekStart = StartOfWeek(now);
        for (var i = ThroughputWeeks - 1; i >= 0; i--)
        {
            var weekStart = currentWeekStart.AddDays(-7 * i);
            var weekEnd = weekStart.AddDays(7);
            var count = lastDoneByTask.Count(e => e.CreatedAt >= weekStart && e.CreatedAt < weekEnd);
            throughput.Add(new ThroughputPointDto($"{weekStart:yyyy-MM-dd}", count));
        }

        // ---- 周期：从建任务到完成 ----
        var cycles = new List<double>();
        foreach (var evt in lastDoneByTask)
        {
            var hours = (evt.CreatedAt - taskById[evt.TaskId].CreatedAt).TotalHours;
            if (hours >= 0)
            {
                cycles.Add(hours);
            }
        }

        // ---- 测试通过率与覆盖率 ----
        // 通过率是**项目聚合**：sum(passed)/sum(total)。
        // 以前取的是最近一次 run —— 九个任务全红、最后一个任务通过，看板就显示 100%。
        var tests = data.TestsByProject.GetValueOrDefault(project.Id);
        var totalTests = tests.Total;
        var passedTests = tests.Passed;

        var passRate = totalTests > 0
            ? (double)passedTests / totalTests
            : (double?)null;

        // 覆盖率 0 是**测出来的 0**，不是「没数据」。
        // 以前把 0 也映射成 null，看板上「一行没覆盖」和「压根没跑过覆盖率」长得一样。
        var avgCoverage = tests.Covered > 0 ? tests.CoverageSum / tests.Covered : (double?)null;

        var statusCounts = Enum.GetValues<TaskStatus>()
            .Select(status => new StatusCountDto(status.ToString(), counted.Count(t => t.Status == status)))
            .Where(c => c.Count > 0)
            .ToList();

        return new ProjectMetricsDto(
            project.Id,
            project.Name,
            counted.Count,
            counted.Count(t => t.Status == TaskStatus.Done),
            counted.Count(t => t.Status == TaskStatus.Blocked),
            stale,
            counted.Count(t => !TaskStatusMachine.IsTerminal(t.Status) && t.Status != TaskStatus.Blocked),
            Math.Round(progress, 4),
            statusCounts,
            throughput,
            cycles.Count > 0 ? Math.Round(cycles.Average(), 2) : null,
            passRate is null ? null : Math.Round(passRate.Value, 4),
            openApprovals ?? 0,
            avgCoverage is null ? null : Math.Round(avgCoverage.Value, 4));
    }

    private static DateTimeOffset StartOfWeek(DateTimeOffset value)
    {
        // 周一为一周之始
        var offset = ((int)value.DayOfWeek + 6) % 7;
        return value.AddDays(-offset).Date;
    }
}
