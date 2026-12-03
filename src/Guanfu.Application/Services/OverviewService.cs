using Microsoft.EntityFrameworkCore;
using Guanfu.Application.Contracts;
using Guanfu.Domain;

namespace Guanfu.Application.Services;

/// <summary>总览里的待审条目。</summary>
public sealed record OverviewApprovalDto(
    Guid Id,
    string ToolName,
    string Summary,
    string? ProjectName,
    DateTimeOffset CreatedAt);

/// <summary>总览里的在办任务。</summary>
public sealed record OverviewTaskDto(
    Guid Id,
    string? Key,
    string Title,
    string ProjectName,
    string Status,
    string? AgentId,
    DateTimeOffset? LastActivityAt,
    /// <summary>负责人（人名或 agent id）。</summary>
    string? Assignee = null);

/// <summary>总览里的最近数据库调用。</summary>
public sealed record OverviewDbCallDto(
    Guid Id,
    string ToolName,
    string? ProjectName,
    Guid? TaskId,
    string? TaskKey,
    string? Server,
    string? Database,
    string? Sql,
    string? Kind,
    string? Outcome,
    DateTimeOffset CreatedAt);

/// <summary>总览里的活动会话。</summary>
public sealed record OverviewSessionDto(
    Guid Id,
    string AgentId,
    string ProjectName,
    string RepoPath,
    Guid? TaskId,
    string? TaskKey,
    DateTimeOffset LastSeenAt);

/// <summary>总览里的最近事件（观复自己记下的事）。</summary>
public sealed record OverviewEventDto(
    Guid Id,
    string? EventType,
    string? Actor,
    string? Source,
    string? Note,
    string? FromStatus,
    string? ToStatus,
    Guid TaskId,
    string? TaskKey,
    string? TaskTitle,
    string ProjectName,
    DateTimeOffset CreatedAt);

/// <summary>
/// 首页总览。观复是给人看「现在什么在动」的地方 —— 不是给人看一堆表的。
/// </summary>
public sealed record OverviewDto(
    IReadOnlyList<OverviewApprovalDto> PendingApprovals,
    IReadOnlyList<OverviewTaskDto> ActiveTasks,
    /// <summary>「我负责的」—— 分派给我、以及还没人认领的。</summary>
    IReadOnlyList<OverviewTaskDto> MyTasks,
    IReadOnlyList<OverviewDbCallDto> RecentDbCalls,
    /// <summary>最近事件 —— 「观复记下的事」。</summary>
    IReadOnlyList<OverviewEventDto> RecentEvents,
    IReadOnlyList<OverviewSessionDto> ActiveSessions,
    IReadOnlyList<ProjectSummaryDto> Projects)
{
    public IReadOnlyList<OverviewHandoffDto> PendingHandoffs { get; init; } = [];
}

public sealed record OverviewHandoffDto(Guid TaskId, string? TaskKey, string Title,
    string ProjectName, string? AgentId, string? Reason, DateTimeOffset ReleasedAt);

public interface IOverviewService
{
    Task<OverviewDto> GetAsync(CancellationToken cancellationToken = default, int? listLimit = null);
}

public sealed class OverviewService(IAppDbContext db, IClock clock,
    ICurrentMemberScope? currentMember = null) : IOverviewService
{
    private static string? ReadReleaseReason(string? payload)
    {
        try
        {
            return payload is null ? null : GuanfuJson.Deserialize<ReleasePayload>(payload)?.Reason;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private sealed record ReleasePayload(string? Reason);

    /// <summary>会话多久没动静就算「不在活跃」。</summary>
    private static readonly TimeSpan SessionIdleAfter = TimeSpan.FromHours(2);


    public async Task<OverviewDto> GetAsync(CancellationToken cancellationToken = default, int? listLimit = null)
    {
        var listWindow = listLimit.HasValue ? Math.Clamp(listLimit.Value, 1, 100) : (int?)null;
        // 归档的项目从总览上整个收起来：它自己、它的活、它的待批、它的流水都不该再冒出来
        var projects = await db.Projects
            .AsNoTracking()
            .Where(p => !p.IsArchived)
            .OrderBy(p => p.CreatedAt)
            .ToListAsync(cancellationToken);

        var projectNames = projects.ToDictionary(p => p.Id, p => p.Name);

        var archivedProjectIds = await db.Projects
            .AsNoTracking()
            .Where(p => p.IsArchived)
            .Select(p => p.Id)
            .ToListAsync(cancellationToken);

        var pendingApprovals = await db.Approvals
            .AsNoTracking()
            .VisibleTo(currentMember?.Current)
            .Where(a => a.Status == ApprovalStatus.Pending &&
                        (a.ProjectId == null || !archivedProjectIds.Contains(a.ProjectId.Value)))
            .OrderByDescending(a => a.CreatedAt)
            .ThenByDescending(a => a.Id)
            .Take(listWindow ?? 10)
            .ToListAsync(cancellationToken);

        var approvals = pendingApprovals
            .Select(a => new OverviewApprovalDto(
                a.Id,
                a.ToolName,
                a.Summary,
                a.ProjectId is not null && projectNames.TryGetValue(a.ProjectId.Value, out var name)
                    ? name
                    : null,
                a.CreatedAt))
            .ToList();

        // 可见性：普通成员在总览里也只该看见自己的活 ——
        // 隔离不能只在列表页生效（总览也是一条看的路）。
        var scope = currentMember?.Current;

        var activeTasks = await db.Tasks
            .AsNoTracking()
            .VisibleTo(scope)
            .Where(t => !t.IsArchived &&
                        !archivedProjectIds.Contains(t.ProjectId) &&
                        t.Status != TaskStatus.Done &&
                        t.Status != TaskStatus.Blocked &&
                        t.Status != TaskStatus.Cancelled)
            .OrderByDescending(t => t.LastActivityAt ?? t.UpdatedAt)
            .ThenByDescending(t => t.Id)
            .Take(listWindow ?? 12)
            .ToListAsync(cancellationToken);

        var tasks = activeTasks
            .Select(t => new OverviewTaskDto(
                t.Id,
                t.Key,
                t.Title,
                projectNames.TryGetValue(t.ProjectId, out var pname) ? pname : "—",
                t.Status.ToString(),
                t.ClaimedByAgentId,
                t.LastActivityAt,
                t.Assignee))
            .ToList();

        // 「我负责的」：分派给我的 + 还没人认领的（别人不领，我得能看见它）。
        List<OverviewTaskDto> myTasks = [];

        if (scope is not null)
        {
            var myRows = await db.Tasks
                .AsNoTracking()
                .VisibleTo(scope)
                .Where(t => !t.IsArchived &&
                            !archivedProjectIds.Contains(t.ProjectId) &&
                            t.Status != TaskStatus.Done &&
                            t.Status != TaskStatus.Cancelled &&
                            (t.AssigneeMemberId == scope.MemberId ||
                             (t.AssigneeMemberId == null && string.IsNullOrWhiteSpace(t.Assignee))))
                .OrderByDescending(t => t.LastActivityAt ?? t.UpdatedAt)
                .ThenByDescending(t => t.Id)
                .Take(listWindow ?? 12)
                .ToListAsync(cancellationToken);

            myTasks = myRows
                .Select(t => new OverviewTaskDto(
                    t.Id,
                    t.Key,
                    t.Title,
                    projectNames.TryGetValue(t.ProjectId, out var pname) ? pname : "—",
                    t.Status.ToString(),
                    t.ClaimedByAgentId,
                    t.LastActivityAt,
                    t.Assignee))
                .ToList();
        }

        var handoffRows = await (from task in db.Tasks.AsNoTracking().VisibleTo(scope)
                                 where !task.IsArchived && !archivedProjectIds.Contains(task.ProjectId) &&
                                       task.Status != TaskStatus.Done && task.Status != TaskStatus.Cancelled &&
                                       task.ClaimedByAgentId == null
                                 join released in db.StatusEvents.AsNoTracking() on task.Id equals released.TaskId
                                 where released.EventType == TaskEventTypes.Released &&
                                       released.Id == db.StatusEvents.Where(e => e.TaskId == task.Id &&
                                           e.EventType == TaskEventTypes.Released)
                                           .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
                                           .Select(e => e.Id).First()
                                 orderby released.CreatedAt descending, task.Id
                                 select new { task.Id, task.Key, task.Title, task.ProjectId,
                                     released.Actor, released.Payload, released.CreatedAt })
            .Take(listWindow ?? 20).ToListAsync(cancellationToken);
        var handoffs = handoffRows.Select(row => new OverviewHandoffDto(row.Id, row.Key, row.Title,
            projectNames.GetValueOrDefault(row.ProjectId, "未命名项目"), row.Actor,
            ReadReleaseReason(row.Payload), row.CreatedAt)).ToList();

        // 可见的任务集合：普通成员的「最近活动」只该有自己看得见的活。
        List<Guid>? visibleTaskIds = null;

        if (scope is not null && !scope.IsAdmin)
        {
            visibleTaskIds = await db.Tasks
                .AsNoTracking()
                .VisibleTo(scope)
                .Select(t => t.Id)
                .ToListAsync(cancellationToken);
        }

        var recentCalls = await db.DbCallRecords
            .AsNoTracking()
            .Where(c => !archivedProjectIds.Contains(c.ProjectId) &&
                        (visibleTaskIds == null ||
                         (c.TaskId != null && visibleTaskIds.Contains(c.TaskId.Value))))
            .OrderByDescending(c => c.CreatedAt)
            .ThenByDescending(c => c.Id)
            .Take(listWindow ?? 12)
            .Select(c => new
            {
                c.Id, c.ToolName, c.ProjectId, c.TaskId, c.Server, c.Database, c.Kind, c.Outcome, c.CreatedAt,
                Sql = listWindow.HasValue && c.Sql != null && c.Sql.Length > 100 ? c.Sql.Substring(0, 101) : c.Sql
            })
            .ToListAsync(cancellationToken);

        var callTaskIds = recentCalls.Where(c => c.TaskId is not null).Select(c => c.TaskId!.Value).ToList();

        var callTaskKeys = await db.Tasks
            .AsNoTracking()
            .Where(t => callTaskIds.Contains(t.Id))
            .Select(t => new { t.Id, t.Key })
            .ToListAsync(cancellationToken);

        var callKeyByTask = callTaskKeys.ToDictionary(x => x.Id, x => x.Key);

        var calls = recentCalls
            .Select(c => new OverviewDbCallDto(
                c.Id,
                c.ToolName,
                projectNames.TryGetValue(c.ProjectId, out var pname) ? pname : "—",
                c.TaskId,
                c.TaskId is not null && callKeyByTask.TryGetValue(c.TaskId.Value, out var key) ? key : null,
                c.Server,
                c.Database,
                c.Sql,
                c.Kind,
                c.Outcome,
                c.CreatedAt))
            .ToList();

        // 最近事件：观复自己记下的事（状态迁移、评审、产物…）。
        // 可见性同样按人过滤 —— 看不见的活，它的流水也不该出现在总览里。
        // 只取要显示的列：Payload 动辄十几 KB，首页只要「谁、干了什么、什么时候」。
        var recentEvents = await (from e in db.StatusEvents.AsNoTracking()
                                  join task in db.Tasks.AsNoTracking().VisibleTo(scope) on e.TaskId equals task.Id
                                  where !archivedProjectIds.Contains(task.ProjectId)
                                  orderby e.CreatedAt descending, e.Id descending
                                  select new
                                  {
                                      e.Id, e.EventType, e.Actor, e.Source, e.Note, e.FromStatus, e.ToStatus,
                                      e.TaskId, e.CreatedAt, task.Key, task.Title, task.ProjectId
                                  })
            .Take(listWindow ?? 20)
            .ToListAsync(cancellationToken);
        var events = recentEvents
            .Select(e => new OverviewEventDto(
                    e.Id,
                    e.EventType,
                    e.Actor,
                    e.Source.ToString(),
                    e.Note,
                    e.FromStatus?.ToString(),
                    e.ToStatus?.ToString(),
                    e.TaskId,
                    e.Key,
                    e.Title,
                    projectNames.TryGetValue(e.ProjectId, out var pname) ? pname : "—",
                    e.CreatedAt))
            .ToList();

        var since = clock.UtcNow - SessionIdleAfter;
        var sessions = await db.AgentSessions
            .AsNoTracking()
            .Where(s => s.EndedAt == null && s.LastSeenAt >= since &&
                        !archivedProjectIds.Contains(s.ProjectId))
            .OrderByDescending(s => s.LastSeenAt)
            .Take(12)
            .ToListAsync(cancellationToken);

        var sessionTaskIds = sessions.Where(s => s.TaskId is not null).Select(s => s.TaskId!.Value).ToList();

        var sessionTaskKeys = await db.Tasks
            .AsNoTracking()
            .Where(t => sessionTaskIds.Contains(t.Id))
            .Select(t => new { t.Id, t.Key })
            .ToListAsync(cancellationToken);

        var sessionKeyByTask = sessionTaskKeys.ToDictionary(x => x.Id, x => x.Key);

        var activeSessions = sessions
            .Select(s => new OverviewSessionDto(
                s.Id,
                s.AgentId,
                projectNames.TryGetValue(s.ProjectId, out var pname) ? pname : "—",
                s.RepoPath,
                s.TaskId,
                s.TaskId is not null && sessionKeyByTask.TryGetValue(s.TaskId.Value, out var key)
                    ? key
                    : null,
                s.LastSeenAt))
            .ToList();

        // 各项目的任务数一条查询数完 —— 别在循环里每个项目 COUNT 一次（首页 15 秒刷一遍）
        var projectTaskCounts = await db.Tasks
            .AsNoTracking()
            .GroupBy(t => t.ProjectId)
            .Select(g => new { ProjectId = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        var taskCountByProject = projectTaskCounts.ToDictionary(c => c.ProjectId, c => c.Count);

        var projectSummaries = new List<ProjectSummaryDto>(projects.Count);
        foreach (var project in projects)
        {
            var count = taskCountByProject.GetValueOrDefault(project.Id);
            projectSummaries.Add(new ProjectSummaryDto(
                project.Id,
                project.Name,
                project.Description,
                0,
                count,
                0,
                0,
                0,
                null,
                false,
                project.RepoPath,
                project.DefaultBranch,
                project.RepoRemote,
                project.WorkspaceId,
                project.RepoRoot,
                project.IsArchived,
                project.ArchivedAt));
        }

        return new OverviewDto(
            approvals,
            tasks,
            myTasks,
            calls,
            events,
            activeSessions,
            projectSummaries) { PendingHandoffs = handoffs };
    }
}
