using System.Text.Json;
using Guanfu.Domain;
using Microsoft.EntityFrameworkCore;

namespace Guanfu.Application.Services;

public sealed record TaskRecapPosition(string StorageKey, long Latest, DateTimeOffset CapturedAt);

public sealed record TaskRecapArtifact(Guid Id, string Title, int Revision);

public sealed record TaskRecapRow(
    Guid Id, string? Key, string Title, string Project,
    TaskStatus? From, TaskStatus? To, TaskStatus Current, string? BlockReason, int PendingDependencies,
    int ActivityCount, IReadOnlyList<TaskRecapArtifact> Artifacts);

public sealed record TaskRecapPage(IReadOnlyList<TaskRecapRow> Rows, int Total, int PageIndex);

public sealed class TaskRecapService(IAppDbContext db, IClock clock, ICurrentMemberScope? member = null)
{
    public async Task<TaskRecapPosition> GetPositionAsync()
    {
        var workspaceId = await db.Workspaces.AsNoTracking().OrderBy(workspace => workspace.Id)
            .Select(workspace => workspace.Id).FirstOrDefaultAsync();
        var latest = await db.StatusEvents.AsNoTracking().MaxAsync(evt => (long?)evt.Position!.Sequence) ?? 0;
        return new TaskRecapPosition($"wb-recap:{workspaceId:N}:{member?.Current?.MemberId:N}", latest, clock.UtcNow);
    }

    public async Task<TaskRecapPage> GetPageAsync(long? after, TaskRecapPosition snapshot, int pageIndex, int pageSize)
    {
        // 回顾只说「还活着的活」：归档的项目、归档的任务都不算 ——
        // 归档不是删除（流水、产物都留着），但它已经不在人眼前了，
        // 摆进「自上次查看以来」只会让人以为有活要跟。
        var visible = db.Tasks.AsNoTracking().VisibleTo(member?.Current)
            .Where(task => !task.IsArchived &&
                !db.Projects.Any(project => project.Id == task.ProjectId && project.IsArchived));
        var cutoff = snapshot.CapturedAt.AddDays(-1);
        var allEvents = db.StatusEvents.AsNoTracking();
        var events = after is { } seen
            ? allEvents.Where(evt => evt.Position != null && evt.Position.Sequence > seen && evt.Position.Sequence <= snapshot.Latest)
            : allEvents.Where(evt => evt.CreatedAt >= cutoff &&
                (evt.Position == null ? evt.CreatedAt <= snapshot.CapturedAt : evt.Position.Sequence <= snapshot.Latest));
        var grouped = events.Where(evt => visible.Any(task => task.Id == evt.TaskId))
            .GroupBy(evt => evt.TaskId)
            .Select(group => new
            {
                Id = group.Key,
                Number = group.Count(),
                Latest = group.Max(evt => (long?)evt.Position!.Sequence) ?? 0,
                LatestAt = group.Max(evt => evt.CreatedAt)
            });
        var total = await grouped.CountAsync();
        var size = Math.Clamp(pageSize, 1, 100);
        var index = Math.Clamp(pageIndex, 0, Math.Max(0, (total - 1) / size));
        var page = await grouped.OrderByDescending(group => group.Latest).ThenByDescending(group => group.LatestAt)
            .ThenBy(group => group.Id).Skip(index * size).Take(size).ToListAsync();
        if (page.Count == 0)
        {
            return new TaskRecapPage([], total, index);
        }

        var ids = page.Select(row => row.Id).ToArray();
        var tasks = await (from task in visible
                           join project in db.Projects.AsNoTracking() on task.ProjectId equals project.Id
                           where ids.Contains(task.Id)
                           select new { task.Id, task.Key, task.Title, task.Status, Project = project.Name })
            .ToDictionaryAsync(task => task.Id);

        var changes = await events.Where(evt => ids.Contains(evt.TaskId) && (evt.ToStatus != null ||
                evt.EventType == TaskEventTypes.ArtifactAdded || evt.EventType == TaskEventTypes.ArtifactUpdated))
            .OrderBy(evt => (long?)evt.Position!.Sequence ?? 0).ThenBy(evt => evt.CreatedAt).ThenBy(evt => evt.Id)
            .Select(evt => new { evt.TaskId, evt.FromStatus, evt.ToStatus,
                Payload = evt.ToStatus != null ? null : evt.Payload }).ToListAsync();
        var byTask = changes.ToLookup(change => change.TaskId);
        var artifactIds = changes.Select(change => ReadArtifactId(change.Payload)).OfType<Guid>().Distinct().ToArray();
        var artifacts = await db.Artifacts.AsNoTracking()
            .Where(artifact => artifactIds.Contains(artifact.Id) && visible.Any(task => task.Id == artifact.TaskId))
            // 收起来（废弃）的不算产出：复盘看的是「这个活最后交出来了什么」
            .NotDeprecated()
            .Select(artifact => new { artifact.TaskId, artifact.Id, artifact.Title, artifact.Revision })
            .ToListAsync();
        var artifactsByTask = artifacts.ToLookup(artifact => artifact.TaskId);
        var pending = await PendingDependencyCounts.CountAsync(db, ids, CancellationToken.None);
        var blocked = tasks.Values.Where(task => task.Status == TaskStatus.Blocked).Select(task => task.Id).ToArray();
        var reasons = await db.StatusEvents.AsNoTracking()
            .Where(evt => blocked.Contains(evt.TaskId) && evt.ToStatus == TaskStatus.Blocked)
            .GroupBy(evt => evt.TaskId)
            .Select(group => new { Id = group.Key, Note = group.OrderByDescending(evt => evt.CreatedAt)
                .ThenByDescending(evt => evt.Id).Select(evt => evt.Note).FirstOrDefault() })
            .ToDictionaryAsync(result => result.Id, result => result.Note);

        var result = page.Where(row => tasks.ContainsKey(row.Id)).Select(row =>
        {
            var task = tasks[row.Id];
            var statuses = byTask[row.Id].Where(change => change.ToStatus != null).ToList();
            var outputs = artifactsByTask[row.Id].OrderBy(artifact => artifact.Title)
                .Select(artifact => new TaskRecapArtifact(artifact.Id, artifact.Title, artifact.Revision)).ToList();
            return new TaskRecapRow(task.Id, task.Key, task.Title, task.Project, statuses.FirstOrDefault()?.FromStatus,
                statuses.LastOrDefault()?.ToStatus, task.Status, reasons.GetValueOrDefault(row.Id),
                pending.GetValueOrDefault(row.Id), row.Number, outputs);
        }).ToList();
        return new TaskRecapPage(result, total, index);
    }

    private static Guid? ReadArtifactId(string? payload)
    {
        if (payload is null)
        {
            return null;
        }

        try
        {
            using var json = JsonDocument.Parse(payload);
            return json.RootElement.ValueKind == JsonValueKind.Object &&
                json.RootElement.TryGetProperty("artifactId", out var value) &&
                value.ValueKind == JsonValueKind.String && value.TryGetGuid(out var id) ? id : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
