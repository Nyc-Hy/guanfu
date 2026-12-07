using System.Text;
using Microsoft.EntityFrameworkCore;
using Guanfu.Application.Contracts;
using Guanfu.Domain;

namespace Guanfu.Application.Services;

/// <summary>要落库的数据库调用记录。</summary>
public sealed record DbCallRecordEntry(
    Guid? AuditId,
    Guid ProjectId,
    Guid? TaskId,
    Guid? SessionId,
    Guid? ConnectionId,
    string ToolName,
    string? Server,
    string? Database,
    string? Sql,
    string? Kind,
    IReadOnlyList<string>? TargetTables,
    int? RowsAffected,
    string? Outcome,
    Guid? ApprovalId,
    string? CallerId,
    long DurationMs,
    DbQuerySnapshot? QueryResult = null,
    /// <summary>这次调用是按哪张会话级写授权执行的；不是就留空（此时 ApprovalId 才可能有值）。</summary>
    Guid? SessionWriteGrantId = null);

public interface IDbCallService
{
    /// <summary>记一条数据库调用。落库失败不能把主流程带崩。</summary>
    Task RecordAsync(DbCallRecordEntry entry, CancellationToken cancellationToken = default);

    /// <summary>按调用记录的可见范围读取单条查询结果。</summary>
    Task<DbQuerySnapshot?> GetQueryResultAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// 查数据库调用记录。过滤条件全为 null / 空 = 不过滤。
    /// 返回 (当页数据, 总条数)。
    /// </summary>
    Task<(IReadOnlyList<DbCallRecordDto> Rows, int Total)> ListAsync(
        Guid? projectId = null,
        Guid? connectionId = null,
        string? database = null,
        string? table = null,
        string? kind = null,
        Guid? taskId = null,
        DateTimeOffset? from = null,
        DateTimeOffset? to = null,
        int limit = 50,
        int offset = 0,
        CancellationToken cancellationToken = default,
        /// <summary>
        /// SQL 原文里包含什么（大小写不敏感）。
        /// 放在 CancellationToken 之后是为了不破坏现有的位置参数调用。
        /// </summary>
        string? sql = null);

    /// <summary>
    /// 搜数据库调用：SQL 原文、库名、目标表任一命中就算。
    ///
    /// 全局搜索要能答「谁跑过这条 SQL」「哪个任务动过这张表」，
    /// 所以这三个字段任一命中都算数。
    /// </summary>
    Task<IReadOnlyList<DbCallHitDto>> SearchAsync(
        string query,
        int limit = 50,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 数据库调用记录的读写。
///
/// 通用工具审计表（ToolCallAudit）是给「所有工具」用的，SQL 原文、目标库、
/// 目标表全埋在那行的 JSON 里 —— 查不动。这张专表把它们摊成列，
/// 让「谁在什么时候对哪个库的哪张表跑了什么 SQL、影响几行、谁批的」能筛能翻。
/// </summary>
public sealed class DbCallService(IAppDbContext db, IClock clock,
    ICurrentMemberScope? currentMember = null) : IDbCallService
{
    public const int TargetTablesMaxChars = 16_000;

    public const int SqlMaxChars = 64_000;

    private const int SnapshotMaxBytes = 64 * 1024;
    private const int SnapshotMaxRows = 100;
    private const int SnapshotMaxColumns = 64;
    private const int SnapshotMaxCellChars = 1_000;

    private const int ServerMaxChars = 500;
    private const int DatabaseMaxChars = 200;
    private const int ToolNameMaxChars = 200;
    private const int KindMaxChars = 32;
    private const int OutcomeMaxChars = 50;
    private const int CallerIdMaxChars = 200;

    public async Task RecordAsync(DbCallRecordEntry entry, CancellationToken cancellationToken = default)
    {
        // 任务 id 是 agent 自己填的，可能指向一个根本不存在的任务 ——
        // 直接写进去会撞外键约束，整条记录都丢。查一下存在再写。
        var taskId = entry.TaskId;
        if (taskId is not null &&
            !await db.Tasks.AnyAsync(t => t.Id == taskId.Value && t.ProjectId == entry.ProjectId, cancellationToken))
        {
            taskId = null;
        }

        db.DbCallRecords.Add(new DbCallRecord
        {
            AuditId = entry.AuditId,
            ProjectId = entry.ProjectId,
            TaskId = taskId,
            SessionId = entry.SessionId,
            ConnectionId = entry.ConnectionId,
            ToolName = Cap(entry.ToolName, ToolNameMaxChars) ?? string.Empty,
            Server = Cap(entry.Server, ServerMaxChars),
            Database = Cap(entry.Database, DatabaseMaxChars),
            Sql = Cap(entry.Sql, SqlMaxChars),
            Kind = Cap(entry.Kind, KindMaxChars),
            TargetTables = JoinTables(entry.TargetTables),
            RowsAffected = entry.RowsAffected,
            Outcome = Cap(entry.Outcome, OutcomeMaxChars),
            QueryResultJson = entry.QueryResult is { } result ? SerializeSnapshot(result) : null,
            ApprovalId = entry.ApprovalId,
            SessionWriteGrantId = entry.SessionWriteGrantId,
            CallerId = Cap(entry.CallerId, CallerIdMaxChars),
            DurationMs = entry.DurationMs,
            CreatedAt = clock.UtcNow
        });

        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<DbQuerySnapshot?> GetQueryResultAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var json = await VisibleCalls().Where(r => r.Id == id)
            .Select(r => r.QueryResultJson).SingleOrDefaultAsync(cancellationToken);
        return json is null ? null : GuanfuJson.Deserialize<DbQuerySnapshot>(json);
    }

    public async Task<(IReadOnlyList<DbCallRecordDto> Rows, int Total)> ListAsync(
        Guid? projectId = null,
        Guid? connectionId = null,
        string? database = null,
        string? table = null,
        string? kind = null,
        Guid? taskId = null,
        DateTimeOffset? from = null,
        DateTimeOffset? to = null,
        int limit = 50,
        int offset = 0,
        CancellationToken cancellationToken = default,
        string? sql = null)
    {
        var query = VisibleCalls();

        if (projectId is not null)
        {
            query = query.Where(r => r.ProjectId == projectId.Value);
        }

        if (connectionId is not null)
        {
            query = query.Where(r => r.ConnectionId == connectionId.Value);
        }

        if (!string.IsNullOrWhiteSpace(database))
        {
            // 按前缀粗筛，不是精确匹配 —— 人记的是「shop 那个库」，
            // 让他把全名一字不差敲进去不合理。
            var databaseValue = database.Trim();
            query = query.Where(r => r.Database != null && r.Database.StartsWith(databaseValue));
        }

        if (!string.IsNullOrWhiteSpace(table))
        {
            // 目标表存成一列逗号分隔的字符串，只能粗筛（Contains → instr）。
            // 精确匹配要拆开逐个比，那只能放内存里做 —— 粗筛够用就够用。
            var tableValue = table.Trim();
            query = query.Where(r => r.TargetTables != null && r.TargetTables.Contains(tableValue));
        }

        if (!string.IsNullOrWhiteSpace(kind))
        {
            var kindValue = kind.Trim();
            query = query.Where(r => r.Kind == kindValue);
        }

        if (taskId is not null)
        {
            query = query.Where(r => r.TaskId == taskId.Value);
        }

        if (from is not null)
        {
            query = query.Where(r => r.CreatedAt >= from.Value);
        }

        if (to is not null)
        {
            query = query.Where(r => r.CreatedAt <= to.Value);
        }

        if (!string.IsNullOrWhiteSpace(sql))
        {
            // SQL 原文里包含什么。lower() 是 SQL 函数，翻译得过去；
            // 查询词的 lower() 在客户端算好当参数传。人打「delete from」要能搜到「DELETE FROM」。
            var sqlValue = sql.Trim().ToLowerInvariant();
            query = query.Where(r => r.Sql != null && r.Sql.ToLower().Contains(sqlValue));
        }

        // 总条数与当页数据分两次查，但过滤条件完全一致 ——
        // 分页是服务端的，不能把全量拉进内存再切。
        var total = await query.CountAsync(cancellationToken);

        var pageSize = Math.Clamp(limit, 1, 500);
        var skip = Math.Max(offset, 0);

        var rows = await query
            .OrderByDescending(r => r.CreatedAt)
            .Skip(skip)
            .Take(pageSize)
            .Select(r => new
            {
                r.Id, r.ProjectId, ProjectName = r.Project == null ? null : r.Project.Name,
                r.TaskId, TaskKey = r.Task == null ? null : r.Task.Key,
                r.ConnectionId, r.ToolName, r.Server, r.Database, r.Sql, r.Kind, r.TargetTables,
                r.RowsAffected, r.Outcome, r.ApprovalId, r.CallerId, r.DurationMs, r.CreatedAt,
                r.SessionWriteGrantId,
                HasResult = r.QueryResultJson != null
            })
            .ToListAsync(cancellationToken);

        var dtos = rows
            .Select(r => new DbCallRecordDto(
                r.Id,
                r.ProjectId,
                r.ProjectName ?? string.Empty,
                r.TaskId,
                r.TaskKey,
                r.ConnectionId,
                r.ToolName,
                r.Server,
                r.Database,
                r.Sql,
                r.Kind,
                SplitTables(r.TargetTables),
                r.RowsAffected,
                r.Outcome,
                r.ApprovalId,
                r.CallerId,
                r.DurationMs,
                r.CreatedAt,
                r.HasResult,
                r.Sql is { Length: 16_000 or SqlMaxChars } && r.Sql.EndsWith('…'),
                r.TargetTables?.EndsWith('…') == true,
                r.SessionWriteGrantId))
            .ToList();

        return (dtos, total);
    }

    private IQueryable<DbCallRecord> VisibleCalls()
    {
        var query = db.DbCallRecords.AsNoTracking();
        var scope = currentMember?.Current;
        if (scope is null || scope.IsAdmin)
        {
            return query;
        }

        var visibleTaskIds = db.Tasks.VisibleTo(scope).Select(t => t.Id);
        return query.Where(r => r.TaskId.HasValue && visibleTaskIds.Contains(r.TaskId.Value));
    }

    private static string SerializeSnapshot(DbQuerySnapshot result)
    {
        const int columnNameLimit = 128;
        var columns = result.Columns.Take(SnapshotMaxColumns).Select(name => Cap(name, columnNameLimit)!).ToArray();
        var truncated = result.Truncated || result.Rows.Count > SnapshotMaxRows ||
                        result.Columns.Count > SnapshotMaxColumns || result.Columns.Any(name => name.Length > columnNameLimit);
        var rows = new List<IReadOnlyList<string?>>();
        var remaining = SnapshotMaxBytes - Encoding.UTF8.GetByteCount(GuanfuJson.Serialize(columns)) - 64;
        foreach (var row in result.Rows.Take(SnapshotMaxRows))
        {
            var values = row.Take(columns.Length).Select(value => Cap(value, SnapshotMaxCellChars)).ToArray();
            var size = Encoding.UTF8.GetByteCount(GuanfuJson.Serialize(values)) + 1;
            if (size > remaining)
            {
                truncated = true;
                break;
            }

            truncated |= row.Count > columns.Length || row.Any(value => value?.Length > SnapshotMaxCellChars);
            rows.Add(values);
            remaining -= size;
        }

        return GuanfuJson.Serialize(new DbQuerySnapshot(columns, rows, truncated));
    }

    public async Task<IReadOnlyList<DbCallHitDto>> SearchAsync(
        string query,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var value = query.Trim();

        if (value.Length == 0)
        {
            return [];
        }

        // 大小写不敏感：人打「delete from users」要能搜到「DELETE FROM Users」。
        // lower() 是 SQL 函数，翻译得过去；value 的 lower() 在客户端算好当参数传。
        var lowered = value.ToLowerInvariant();

        // 可见性：普通成员只搜得到**自己任务**下的调用记录。
        // 没挂任务的调用（项目级操作）只有管理员看得到 ——
        // 那是「别人项目的操作」，不该出现在成员的搜索结果里。
        var scope = currentMember?.Current;

        var visibleTaskIds = db.Tasks
            .AsNoTracking()
            .VisibleTo(scope)
            .Select(t => t.Id);

        var rows = await db.DbCallRecords
            .AsNoTracking()
            .Where(r =>
                (r.Sql != null && r.Sql.ToLower().Contains(lowered)) ||
                (r.Database != null && r.Database.ToLower().Contains(lowered)) ||
                (r.TargetTables != null && r.TargetTables.ToLower().Contains(lowered)))
            .Where(r => scope == null || scope.IsAdmin ||
                        (r.TaskId != null && visibleTaskIds.Contains(r.TaskId.Value)))
            .OrderByDescending(r => r.CreatedAt)
            .Take(Math.Clamp(limit, 1, 200))
            .ToListAsync(cancellationToken);

        if (rows.Count == 0)
        {
            return [];
        }

        var projectIds = rows.Select(r => r.ProjectId).Distinct().ToList();

        var projects = await db.Projects
            .AsNoTracking()
            .Where(p => projectIds.Contains(p.Id))
            .Select(p => new { p.Id, p.Name })
            .ToListAsync(cancellationToken);

        var taskIds = rows.Where(r => r.TaskId is not null).Select(r => r.TaskId!.Value).Distinct().ToList();

        var tasks = await db.Tasks
            .AsNoTracking()
            .Where(t => taskIds.Contains(t.Id))
            .Select(t => new { t.Id, t.Key })
            .ToListAsync(cancellationToken);

        var projectById = projects.ToDictionary(p => p.Id);
        var taskById = tasks.ToDictionary(t => t.Id);

        return rows.Select(r =>
        {
            taskById.TryGetValue(r.TaskId ?? Guid.Empty, out var task);

            return new DbCallHitDto(
                r.Id,
                r.TaskId,
                task?.Key,
                projectById.TryGetValue(r.ProjectId, out var project) ? project.Name : "—",
                r.Database,
                r.Sql,
                r.Kind,
                r.Outcome,
                r.CallerId,
                r.CreatedAt);
        }).ToList();
    }

    /// <summary>目标表列表 → 逗号分隔字符串（超长截断，末尾留标记）。</summary>
    private static string? JoinTables(IReadOnlyList<string>? tables)
    {
        if (tables is null || tables.Count == 0)
        {
            return null;
        }

        var kept = new List<string>();
        var length = 0;
        var truncated = false;

        foreach (var table in tables)
        {
            if (string.IsNullOrWhiteSpace(table))
            {
                continue;
            }

            var value = table.Trim();
            var extra = kept.Count == 0 ? value.Length : value.Length + 1;

            if (length + extra > TargetTablesMaxChars - 1)
            {
                truncated = true;
                break;
            }

            kept.Add(value);
            length += extra;
        }

        if (kept.Count == 0)
        {
            return null;
        }

        var text = string.Join(",", kept);
        return truncated ? text + "…" : text;
    }

    /// <summary>逗号分隔字符串 → 目标表列表（空的返回空列表）。</summary>
    private static IReadOnlyList<string> SplitTables(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        var parts = value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(p => p.Length > 0)
            .ToList();

        // 截断标记不是表名的一部分，还原成原样。
        if (parts.Count > 0 && parts[^1].EndsWith('…'))
        {
            parts[^1] = parts[^1][..^1];
            if (parts[^1].Length == 0)
            {
                parts.RemoveAt(parts.Count - 1);
            }
        }

        return parts;
    }

    /// <summary>超长截断（null / 空白原样返回）。</summary>
    private static string? Cap(string? value, int max)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= max)
        {
            return value;
        }

        return string.Concat(value.AsSpan(0, max - 1), "…");
    }
}
