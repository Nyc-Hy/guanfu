using Microsoft.EntityFrameworkCore;
using Guanfu.Application.Contracts;
using Guanfu.Domain;

namespace Guanfu.Application.Services;

/// <summary>
/// 产物的编辑与版本历史。
///
/// 人会改 AI 写出来的东西 —— 尤其是脚本：AI 写的 SQL 能跑，但不一定合乎
/// 生产口径。改是正常的，**改完不留痕才是问题**：
/// 「谁在什么时候把它改成这样」是复盘时最常问的问题。
/// </summary>
public interface IArtifactService
{
    /// <summary>
    /// 列某个任务的产物（新到旧）。默认不带收起来（废弃）的 —— 要看得显式给 includeDeprecated。
    /// includeDeprecated 放在 cancellationToken 之后，不破坏按位置传参的老调用。
    /// </summary>
    Task<IReadOnlyList<ArtifactDto>> ListAsync(
        Guid taskId,
        CancellationToken cancellationToken = default,
        bool includeDeprecated = false);

    /// <summary>includeDeprecated 为 false（默认）时不带收起来（废弃）的产物。</summary>
    Task<TaskHistoryPage<ArtifactDto>> ListPageAsync(Guid taskId, int pageIndex, int pageSize,
        ArtifactType? type = null, string? keyword = null, CancellationToken cancellationToken = default, Guid? focus = null,
        bool documentsOnly = false, bool includeDeprecated = false);

    Task<ArtifactDto> GetAsync(Guid taskId, Guid artifactId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 把产物收起来（废弃）或者放回来（恢复）。**不是删除**：正文与版本历史都在，
    /// 只是列表、搜索、上下文包、评审包、打包候选默认不再带它。
    /// 状态没变就什么都不做（不留一笔「废弃了一个已经废弃的」）；变了留一条流水。
    /// 可见性跟任务一致：普通成员只能动自己任务下的产物。
    /// </summary>
    Task<ArtifactDto> SetDeprecatedAsync(
        Guid taskId,
        Guid artifactId,
        bool deprecated,
        string? actor,
        string? reason,
        CancellationToken cancellationToken = default,
        TaskEventSource source = TaskEventSource.Human);

    /// <summary>
    /// 改产物。title / content 传 null 表示不动那个字段。
    /// 每次改动都会把新的一版写进历史，并留一条流水。
    /// </summary>
    Task<ArtifactDto> UpdateAsync(
        Guid taskId,
        Guid artifactId,
        string? title,
        string? content,
        string? editor,
        string? note,
        CancellationToken cancellationToken = default,
        TaskEventSource source = TaskEventSource.Human);

    /// <summary>版本的改动历史（新到旧）。</summary>
    Task<IReadOnlyList<ArtifactRevisionDto>> ListRevisionsAsync(
        Guid taskId,
        Guid artifactId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 搜产物（标题与内容）。
    ///
    /// 「这段 SQL 在哪个任务里？」—— 产物是交付物，交付物得能被搜到，
    /// 否则脚本一多就没人找得到它是哪个版本带来的。
    ///
    /// 可见性跟任务一致：普通成员只搜得到**自己任务**下的产物。
    /// </summary>
    Task<IReadOnlyList<ArtifactSearchHitDto>> SearchAsync(
        string query,
        int limit = 50,
        CancellationToken cancellationToken = default);
}

public sealed class ArtifactService(
    IAppDbContext db,
    IClock clock,
    ICurrentMemberScope? currentMember = null,
    IAgentSessionAccessor? agentSessions = null) : IArtifactService
{
    internal static readonly ArtifactType[] DocumentTypes =
        [ArtifactType.Document, ArtifactType.DesignDoc, ArtifactType.Plan, ArtifactType.TestReport, ArtifactType.DeployRecord];

    public async Task<IReadOnlyList<ArtifactDto>> ListAsync(
        Guid taskId,
        CancellationToken cancellationToken = default,
        bool includeDeprecated = false)
    {
        var rows = db.Artifacts
            .AsNoTracking()
            .Where(a => a.TaskId == taskId);

        if (!includeDeprecated)
        {
            rows = rows.NotDeprecated();
        }

        var listed = await rows
            .OrderByDescending(a => a.CreatedAt)
            .ThenByDescending(a => a.Id)
            .ToListAsync(cancellationToken);

        return listed.Select(ToDto).ToList();
    }

    private IQueryable<Artifact> VisibleArtifacts(Guid taskId)
    {
        var visibleTasks = db.Tasks.VisibleTo(currentMember?.Current).Where(task => task.Id == taskId);
        return db.Artifacts.AsNoTracking().Where(artifact => visibleTasks.Any(task => task.Id == artifact.TaskId));
    }

    public async Task<TaskHistoryPage<ArtifactDto>> ListPageAsync(Guid taskId, int pageIndex, int pageSize,
        ArtifactType? type = null, string? keyword = null, CancellationToken cancellationToken = default, Guid? focus = null,
        bool documentsOnly = false, bool includeDeprecated = false)
    {
        var query = VisibleArtifacts(taskId);
        if (!includeDeprecated)
        {
            query = query.NotDeprecated();
        }
        if (documentsOnly)
        {
            query = query.Where(a => DocumentTypes.Contains(a.Type));
        }
        if (type is not null)
        {
            query = query.Where(artifact => artifact.Type == type.Value);
        }

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var term = keyword.Trim().ToLowerInvariant();
            query = query.Where(artifact => artifact.Title.ToLower().Contains(term) ||
                (artifact.ExternalPath != null && artifact.ExternalPath.ToLower().Contains(term)));
        }

        var total = await query.CountAsync(cancellationToken);
        pageSize = Math.Clamp(pageSize, 1, 100);
        pageIndex = Math.Clamp(pageIndex, 0, Math.Max(0, (total - 1) / pageSize));
        var ordered = focus is { } focused
            ? query.OrderByDescending(artifact => artifact.Id == focused).ThenByDescending(artifact => artifact.CreatedAt)
            : query.OrderByDescending(artifact => artifact.CreatedAt);
        var page = ordered.ThenByDescending(artifact => artifact.Id).Skip(pageIndex * pageSize).Take(pageSize);
        var rows = await ProjectRows(page, includeContent: false).ToListAsync(cancellationToken);
        return new(rows, total, pageIndex);
    }

    internal static IQueryable<ArtifactDto> ProjectRows(IQueryable<Artifact> rows, bool includeContent) =>
        rows.Select(a => new ArtifactDto(a.Id, a.Type.ToString(), a.Title, includeContent ? a.Content : null,
            a.ExternalPath, a.CommitSha, a.Branch, a.Author, a.CreatedAt, a.Revision, a.UpdatedAt, a.EditedBy,
            a.IsDeprecated, a.DeprecatedAt, a.DeprecatedBy, a.DeprecatedReason));

    public async Task<ArtifactDto> GetAsync(Guid taskId, Guid artifactId, CancellationToken cancellationToken = default)
    {
        var artifact = await VisibleArtifacts(taskId).SingleOrDefaultAsync(a => a.Id == artifactId, cancellationToken)
                       ?? throw new NotFoundException("产物", artifactId);
        return ToDto(artifact);
    }

    public async Task<ArtifactDto> SetDeprecatedAsync(
        Guid taskId,
        Guid artifactId,
        bool deprecated,
        string? actor,
        string? reason,
        CancellationToken cancellationToken = default,
        TaskEventSource source = TaskEventSource.Human)
    {
        reason = DeprecationRules.NormalizeReason(reason);

        await using var transaction = await db.BeginWriteTransactionAsync(cancellationToken);
        var current = await VisibleArtifacts(taskId).SingleOrDefaultAsync(a => a.Id == artifactId, cancellationToken)
                      ?? throw new NotFoundException("产物", artifactId);

        if (current.IsDeprecated == deprecated)
        {
            // 状态没变就别留一笔 —— 账上全是「废弃了一个已经废弃的」没人看得下去
            return ToDto(current);
        }

        // 与改产物同一个道理（见 UpdateAsync 上面那段）：电路级 DbContext 里可能还跟踪着一份旧的，
        // 改动写回跟踪的那份之前先从库里重读一遍
        var artifact = await db.Artifacts.SingleAsync(a => a.Id == artifactId, cancellationToken);
        await db.Artifacts.Entry(artifact).ReloadAsync(cancellationToken);

        var now = clock.UtcNow;
        // 人做的记「human」；agent 做的按凭证 → 自报 → 请求头的口径（LedgerActor）
        var who = source == TaskEventSource.Human
            ? (string.IsNullOrWhiteSpace(actor) ? "human" : actor.Trim())
            : LedgerActor.Resolve(agentSessions, actor);

        artifact.IsDeprecated = deprecated;
        // 恢复之后这三样清空：标记不在了，「谁废弃的」也就不该再挂在它身上（流水里另有记录）
        artifact.DeprecatedAt = deprecated ? now : null;
        artifact.DeprecatedBy = deprecated ? who : null;
        artifact.DeprecatedReason = deprecated ? reason : null;

        var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == taskId, cancellationToken)
                   ?? throw new NotFoundException("任务", taskId);
        task.UpdatedAt = now;
        task.LastActivityAt = now;

        db.StatusEvents.Add(new StatusEvent
        {
            TaskId = taskId,
            FromStatus = null,
            ToStatus = null,
            Source = source,
            Actor = who,
            Note = deprecated
                ? $"废弃了产物「{artifact.Title}」" + (reason is null ? string.Empty : $"：{reason}")
                : $"恢复了产物「{artifact.Title}」",
            EventType = deprecated ? TaskEventTypes.ArtifactDeprecated : TaskEventTypes.ArtifactRestored,
            Payload = GuanfuJson.Serialize(new
            {
                artifactId = artifact.Id,
                title = artifact.Title,
                deprecated,
                reason,
                actor = who
            }),
            CreatedAt = now
        });

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return ToDto(artifact);
    }

    public async Task<ArtifactDto> UpdateAsync(
        Guid taskId,
        Guid artifactId,
        string? title,
        string? content,
        string? editor,
        string? note,
        CancellationToken cancellationToken = default,
        TaskEventSource source = TaskEventSource.Human)
    {
        // **当前值要从库里再读一遍**。
        //
        // Blazor 的电路级 DbContext 会一直活着：页面加载时读过一次产物，
        // 之后这条实体就一直在跟踪里。EF 遇到已跟踪的实体**不会再去查库**，
        // 拿到的还是旧值 —— 表现就是「版本号算错了」（同一个号出现两版）。
        //
        // 所以这里拿一份不走跟踪的快照当基准，改动写回跟踪的那份。
        await using var transaction = await db.BeginWriteTransactionAsync(cancellationToken);
        var current = await VisibleArtifacts(taskId).SingleOrDefaultAsync(a => a.Id == artifactId, cancellationToken)
            ?? throw new NotFoundException("产物", artifactId);
        var result = await ReviseAsync(db, current, title, content, editor, note, clock.UtcNow,
            source, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    // 调用方已取得写事务。以同一份库中快照计算版本号和历史，覆盖重传与人工编辑。
    internal static async Task<ArtifactDto> ReviseAsync(IAppDbContext db, Artifact current,
        string? title, string? content, string? editor, string? note, DateTimeOffset now,
        TaskEventSource source, CancellationToken cancellationToken, string? externalPath = null,
        string? commitSha = null, string? branch = null, DateTimeOffset? occurredAt = null)
    {
        var taskId = current.TaskId;
        var task = await db.Tasks
            .FirstOrDefaultAsync(t => t.Id == taskId, cancellationToken)
            ?? throw new NotFoundException("任务", taskId);

        var newTitle = title is null ? current.Title : title.Trim();
        var newContent = content ?? current.Content;

        if (string.Equals(newTitle, current.Title, StringComparison.Ordinal)
            && string.Equals(newContent, current.Content, StringComparison.Ordinal)
            && (externalPath is null || externalPath == current.ExternalPath)
            && (commitSha is null || commitSha == current.CommitSha)
            && (branch is null || branch == current.Branch))
        {
            // 没改就别造一版 —— 历史里全是「改了一模一样的」没人看得下去
            return ToDto(current);
        }

        // 第一版（登记时那版）先补进历史，之后每一版都在表里。
        await EnsureRevisionRowAsync(db, current, cancellationToken);

        var artifact = await db.Artifacts.SingleAsync(a => a.Id == current.Id, cancellationToken);
        // 同一 DbContext 可能跟踪着人工打开详情时的旧值。
        await db.Artifacts.Entry(artifact).ReloadAsync(cancellationToken);

        artifact.Revision = current.Revision + 1;
        artifact.Title = newTitle;
        artifact.Content = newContent;
        artifact.ExternalPath = externalPath ?? current.ExternalPath;
        artifact.CommitSha = commitSha ?? current.CommitSha;
        artifact.Branch = branch ?? current.Branch;
        artifact.UpdatedAt = now;
        artifact.EditedBy = string.IsNullOrWhiteSpace(editor) ? (source == TaskEventSource.Human ? "human" : null) : editor.Trim();

        db.ArtifactRevisions.Add(new ArtifactRevision
        {
            ArtifactId = artifact.Id,
            Version = artifact.Revision,
            Title = artifact.Title,
            Content = artifact.Content,
            Editor = artifact.EditedBy,
            Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            CreatedAt = now
        });

        task.UpdatedAt = now;
        task.LastActivityAt = now;

        db.StatusEvents.Add(new StatusEvent
        {
            TaskId = taskId,
            FromStatus = null,
            ToStatus = null,
            Source = source,
            Actor = artifact.EditedBy,
            Note = $"改了产物「{artifact.Title}」（第 {artifact.Revision} 版）",
            EventType = TaskEventTypes.ArtifactUpdated,
            Payload = GuanfuJson.Serialize(new
            {
                artifactId = artifact.Id,
                title = artifact.Title,
                version = artifact.Revision,
                editor = artifact.EditedBy,
                artifact.ExternalPath, artifact.CommitSha, artifact.Branch, occurredAt,
                note
            }),
            CreatedAt = now,
            OccurredAt = occurredAt
        });

        await db.SaveChangesAsync(cancellationToken);

        return ToDto(artifact);
    }

    public async Task<IReadOnlyList<ArtifactRevisionDto>> ListRevisionsAsync(
        Guid taskId,
        Guid artifactId,
        CancellationToken cancellationToken = default)
    {
        var artifact = await db.Artifacts
            .AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == artifactId && a.TaskId == taskId, cancellationToken)
            ?? throw new NotFoundException("产物", artifactId);

        var rows = await db.ArtifactRevisions
            .AsNoTracking()
            .Where(r => r.ArtifactId == artifactId)
            .OrderByDescending(r => r.Version)
            .ToListAsync(cancellationToken);

        // 历史表里没有当前版时（登记后一次没改过），把当前版补上 ——
        // 「这一版是什么时候、谁写的」也是版本信息的一部分。
        if (rows.Count == 0 || rows.Max(r => r.Version) < artifact.Revision)
        {
            rows.Add(new ArtifactRevision
            {
                Id = Guid.Empty,
                ArtifactId = artifact.Id,
                Version = artifact.Revision,
                Title = artifact.Title,
                Content = artifact.Content,
                Editor = artifact.EditedBy ?? artifact.Author,
                Note = "登记时的版本",
                CreatedAt = artifact.UpdatedAt ?? artifact.CreatedAt
            });

            rows = rows.OrderByDescending(r => r.Version).ToList();
        }

        return rows
            .Select(r => new ArtifactRevisionDto(
                r.Id,
                r.Version,
                r.Title,
                r.Content,
                r.Editor,
                r.Note,
                r.CreatedAt))
            .ToList();
    }

    /// <summary>当前这一版在历史表里没有就补一条（登记时那版）。</summary>
    private static async Task EnsureRevisionRowAsync(
        IAppDbContext db,
        Artifact current,
        CancellationToken cancellationToken)
    {
        var exists = await db.ArtifactRevisions
            .AnyAsync(r => r.ArtifactId == current.Id && r.Version == current.Revision, cancellationToken);

        if (exists)
        {
            return;
        }

        db.ArtifactRevisions.Add(new ArtifactRevision
        {
            ArtifactId = current.Id,
            Version = current.Revision,
            Title = current.Title,
            Content = current.Content,
            Editor = current.EditedBy ?? current.Author,
            Note = "登记时的版本",
            CreatedAt = current.UpdatedAt ?? current.CreatedAt
        });
    }

    public async Task<IReadOnlyList<ArtifactSearchHitDto>> SearchAsync(
        string query,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var value = query.Trim();

        if (value.Length == 0)
        {
            return [];
        }

        // 大小写不敏感：人打「delete from」要能搜到「DELETE FROM」。
        var lowered = value.ToLowerInvariant();

        var scope = currentMember?.Current;

        var visibleTaskIds = db.Tasks
            .AsNoTracking()
            .VisibleTo(scope)
            .Select(t => t.Id);

        var rows = await db.Artifacts
            .AsNoTracking()
            .Where(a =>
                (a.Title != null && a.Title.ToLower().Contains(lowered)) ||
                (a.Content != null && a.Content.ToLower().Contains(lowered)))
            // 搜的是「还在的东西」：收起来（废弃）的不搜出来 —— 要看它去列表里开「显示已废弃」
            .NotDeprecated()
            .Where(a => scope == null || scope.IsAdmin || visibleTaskIds.Contains(a.TaskId))
            .OrderByDescending(a => a.CreatedAt)
            .Take(Math.Clamp(limit, 1, 200))
            .ToListAsync(cancellationToken);

        if (rows.Count == 0)
        {
            return [];
        }

        var taskIds = rows.Select(a => a.TaskId).Distinct().ToList();

        var tasks = await db.Tasks
            .AsNoTracking()
            .Where(t => taskIds.Contains(t.Id))
            .Select(t => new { t.Id, t.Key, t.Title, t.ProjectId })
            .ToListAsync(cancellationToken);

        var projectIds = tasks.Select(t => t.ProjectId).Distinct().ToList();

        var projects = await db.Projects
            .AsNoTracking()
            .Where(p => projectIds.Contains(p.Id))
            .Select(p => new { p.Id, p.Name })
            .ToListAsync(cancellationToken);

        var taskById = tasks.ToDictionary(t => t.Id);
        var projectById = projects.ToDictionary(p => p.Id);

        return rows.Select(a =>
        {
            var task = taskById.GetValueOrDefault(a.TaskId);
            string projectName = "—";
            if (task is not null && projectById.TryGetValue(task.ProjectId, out var project))
            {
                projectName = project.Name;
            }

            return new ArtifactSearchHitDto(
                a.Id,
                a.Title,
                a.Type.ToString(),
                a.TaskId,
                task?.Key,
                task?.Title,
                projectName,
                a.Content is null ? "标题命中" : Snippet(a.Content!, value));
        }).ToList();
    }

    /// <summary>命中处的前后文（让人一眼看出是哪一段）。</summary>
    private static string Snippet(string content, string keyword)
    {
        const int Window = 40;

        var index = content.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);

        if (index < 0)
        {
            var limit = Window * 2;
            return content.Length <= limit ? content : content[..limit] + "…";
        }

        var start = Math.Max(0, index - Window);
        var end = Math.Min(content.Length, index + keyword.Length + Window);

        var prefix = start > 0 ? "…" : string.Empty;
        var suffix = end < content.Length ? "…" : string.Empty;

        return prefix + content[start..end].Replace("\n", " ") + suffix;
    }

    private static ArtifactDto ToDto(Artifact artifact) => new(
        artifact.Id,
        artifact.Type.ToString(),
        artifact.Title,
        artifact.Content,
        artifact.ExternalPath,
        artifact.CommitSha,
        artifact.Branch,
        artifact.Author,
        artifact.CreatedAt,
        artifact.Revision,
        artifact.UpdatedAt,
        artifact.EditedBy,
        artifact.IsDeprecated,
        artifact.DeprecatedAt,
        artifact.DeprecatedBy,
        artifact.DeprecatedReason);
}
