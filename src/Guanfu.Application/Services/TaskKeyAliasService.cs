using Microsoft.EntityFrameworkCore;
using Guanfu.Application.Contracts;
using Guanfu.Domain;

namespace Guanfu.Application.Services;

public interface ITaskKeyAliasService
{
    /// <summary>给任务登记一个旧编号别名。旧号已登记给同一个任务时幂等返回那条。</summary>
    Task<TaskKeyAliasDto> RegisterAsync(
        Guid taskId, string oldKey, string? actor = null, string? note = null,
        CancellationToken cancellationToken = default, TaskEventSource source = TaskEventSource.Human);

    /// <summary>列这条任务登记过的旧号。</summary>
    Task<IReadOnlyList<TaskKeyAliasDto>> ListAsync(Guid taskId, CancellationToken cancellationToken = default);

    /// <summary>按旧号找别名（先归一化再比，与任务编号同一口径）。</summary>
    Task<IReadOnlyList<TaskKeyAliasDto>> ResolveAsync(
        Guid projectId, string key, CancellationToken cancellationToken = default);

    /// <summary>项目里登记过的全部旧号（给「找不到编号」时的纠正清单用）。</summary>
    Task<IReadOnlyList<string>> ListProjectAliasKeysAsync(
        Guid projectId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 删掉一条别名（旧号记错了）。删也要进账本 —— 旧号忽然又查不到了，
    /// 得看得出是谁、什么时候删的。
    /// </summary>
    Task RemoveAsync(
        Guid aliasId, CancellationToken cancellationToken = default,
        string? actor = null, TaskEventSource source = TaskEventSource.Human);
}

/// <summary>
/// 任务的旧编号别名。
///
/// 迁移 / 重排之后旧号没人认领了：PR 标题、聊天记录、文档里写的还是旧号，
/// agent 按旧号查就查不到。登记一条别名把旧号指回任务，「按编号找任务」
/// 先认现行编号、认不到再认旧号。
///
/// 三条口径与任务编号一致（规矩 12）：
/// ① 归一化后比较（`req-001` 与 `REQ-001` 是同一个号）；
/// ② 同一个项目里唯一 —— 数据库有唯一索引兜着；
/// ③ 别名**不能占用**项目里某个任务现行的编号 —— 那会让「按编号找任务」变得有歧义。
/// </summary>
public sealed class TaskKeyAliasService(
    IAppDbContext db,
    IClock clock,
    ICurrentMemberScope? currentMember = null) : ITaskKeyAliasService
{
    private const int MaxAliasLength = 50;

    private MemberScope? Scope => currentMember?.Current;

    public async Task<TaskKeyAliasDto> RegisterAsync(
        Guid taskId, string oldKey, string? actor = null, string? note = null,
        CancellationToken cancellationToken = default, TaskEventSource source = TaskEventSource.Human)
    {
        var key = oldKey?.Trim() ?? string.Empty;
        if (key.Length == 0)
        {
            throw new GuanfuException("旧编号不能为空。");
        }

        if (key.Length > MaxAliasLength || key.Any(char.IsControl))
        {
            throw new GuanfuException($"旧编号最多 {MaxAliasLength} 个字符，且不能含控制字符。");
        }

        var normalized = TaskKeys.Normalize(key);
        if (normalized.Length == 0)
        {
            throw new GuanfuException("旧编号里得有点字母或数字。");
        }

        var task = await db.Tasks.AsNoTracking().VisibleTo(Scope)
                       .FirstOrDefaultAsync(t => t.Id == taskId, cancellationToken)
                   ?? throw new NotFoundException("任务", taskId);

        // 编号空间按项目串行（规矩 12）：下面全是「查完再写」，
        // 现行编号与旧号在两张表里，唯一索引拦不住跨表的冲突 ——
        // 并发时一个登记旧号 REQ-002、另一个建现行编号 REQ-002，两个检查都会通过。
        using var keySpace = await TaskKeySpaceLock.AcquireAsync(task.ProjectId, cancellationToken);

        if (string.Equals(TaskKeys.Normalize(task.Key ?? string.Empty), normalized, StringComparison.Ordinal))
        {
            throw new GuanfuException($"「{key}」就是这条任务现在的编号（{task.Key}），不用登记成旧号。");
        }

        // 别名不能占用别的任务**现行**的编号 —— 那会让「按编号找任务」有歧义。
        var shadowed = await db.Tasks.AsNoTracking()
            .Where(t => t.ProjectId == task.ProjectId && t.KeyNormalized == normalized)
            .Select(t => new { t.Id, t.Key })
            .FirstOrDefaultAsync(cancellationToken);
        if (shadowed is not null)
        {
            throw new GuanfuException(
                $"项目里已经有任务的现行编号是「{shadowed.Key}」，旧号别名不能占用它。");
        }

        var existing = await db.TaskKeyAliases.AsNoTracking()
            .Where(a => a.ProjectId == task.ProjectId && a.AliasNormalized == normalized)
            .Select(a => new { a.Id, a.TaskId, a.AliasKey })
            .FirstOrDefaultAsync(cancellationToken);
        if (existing is not null)
        {
            // 同一个任务重复登记 = 幂等（agent 重试不该报错）；别的任务 = 冲突。
            if (existing.TaskId != taskId)
            {
                throw new GuanfuException(
                    $"旧编号「{existing.AliasKey}」已经登记给另一条任务了；一个旧号只能指向一条任务。");
            }

            var same = await db.TaskKeyAliases.AsNoTracking()
                .FirstAsync(a => a.Id == existing.Id, cancellationToken);
            return ToDto(same);
        }

        var alias = new TaskKeyAlias
        {
            ProjectId = task.ProjectId,
            TaskId = taskId,
            AliasKey = key,
            Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            CreatedBy = string.IsNullOrWhiteSpace(actor) ? null : actor.Trim(),
            CreatedAt = clock.UtcNow
        };

        db.TaskKeyAliases.Add(alias);
        db.StatusEvents.Add(new StatusEvent
        {
            TaskId = taskId,
            FromStatus = null,
            ToStatus = null,
            // 来源跟着入口走：MCP 登记的是 agent 干的，界面上登记的才是人
            Source = source,
            Actor = alias.CreatedBy,
            Note = $"登记旧编号「{key}」（现行编号 {task.Key}）" +
                   (alias.Note is null ? string.Empty : $"：{alias.Note}"),
            EventType = TaskEventTypes.KeyAliasRegistered,
            Payload = GuanfuJson.Serialize(new
            {
                aliasKey = key,
                currentKey = task.Key,
                note = alias.Note
            }),
            CreatedAt = clock.UtcNow
        });

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // 两个人同时登记同一个旧号：唯一索引兜住，这里把数据库的话翻译成人话。
            db.ClearTracking();
            throw new GuanfuException($"旧编号「{key}」刚刚被别人登记了，请重新查一次再试。");
        }

        return ToDto(alias);
    }

    public async Task<IReadOnlyList<TaskKeyAliasDto>> ListAsync(
        Guid taskId, CancellationToken cancellationToken = default)
    {
        var visible = await db.Tasks.AsNoTracking().VisibleTo(Scope)
            .AnyAsync(t => t.Id == taskId, cancellationToken);
        if (!visible)
        {
            throw new NotFoundException("任务", taskId);
        }

        var aliases = await db.TaskKeyAliases.AsNoTracking()
            .Where(a => a.TaskId == taskId)
            .OrderBy(a => a.CreatedAt).ThenBy(a => a.Id)
            .ToListAsync(cancellationToken);
        return aliases.Select(ToDto).ToList();
    }

    public async Task<IReadOnlyList<TaskKeyAliasDto>> ResolveAsync(
        Guid projectId, string key, CancellationToken cancellationToken = default)
    {
        var normalized = TaskKeys.Normalize(key?.Trim() ?? string.Empty);
        if (normalized.Length == 0)
        {
            return [];
        }

        var aliases = await db.TaskKeyAliases.AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.AliasNormalized == normalized)
            .OrderBy(a => a.CreatedAt).ThenBy(a => a.Id)
            .ToListAsync(cancellationToken);

        if (aliases.Count == 0)
        {
            return [];
        }

        // 别名指向的任务得是这次调用看得见的 —— 别名不能成为绕开隔离的后门。
        var taskIds = aliases.Select(a => a.TaskId).Distinct().ToList();
        var visible = await db.Tasks.AsNoTracking().VisibleTo(Scope)
            .Where(t => taskIds.Contains(t.Id))
            .Select(t => t.Id)
            .ToListAsync(cancellationToken);

        return aliases.Where(a => visible.Contains(a.TaskId)).Select(ToDto).ToList();
    }

    public async Task<IReadOnlyList<string>> ListProjectAliasKeysAsync(
        Guid projectId, CancellationToken cancellationToken = default)
    {
        var keys = await db.TaskKeyAliases.AsNoTracking()
            .Where(a => a.ProjectId == projectId)
            .OrderBy(a => a.CreatedAt).ThenBy(a => a.Id)
            .Select(a => a.AliasKey)
            .ToListAsync(cancellationToken);
        return keys;
    }

    public async Task RemoveAsync(
        Guid aliasId, CancellationToken cancellationToken = default,
        string? actor = null, TaskEventSource source = TaskEventSource.Human)
    {
        var alias = await db.TaskKeyAliases.AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == aliasId, cancellationToken)
            ?? throw new NotFoundException("旧编号别名", aliasId);

        var task = await db.Tasks.AsNoTracking().VisibleTo(Scope)
            .Where(t => t.Id == alias.TaskId)
            .Select(t => new { t.Key })
            .FirstOrDefaultAsync(cancellationToken);
        if (task is null)
        {
            throw new NotFoundException("旧编号别名", aliasId);
        }

        // 记账与删除放进同一个写事务：两步各提交一次的话，第二步失败（库忙 / 锁 / 磁盘满）
        // 或进程在中间退出，账上就留下一条「删了」而旧号其实还在 —— 记一条不实的账比不记更糟，
        // 重试还会再记一条。
        await using var transaction = await db.BeginWriteTransactionAsync(cancellationToken);

        // 先删、删到了才记账（同一个写事务里，先后不影响原子性）：
        // 别名是事务外读的 —— 两个请求同时删同一条时，后进来的那个删到 0 行，
        // 这时候再记一笔就成了「两条删除流水，旧号却只删过一次」。
        // 抛出去，事务随之回滚；对调用方来说就是「这条旧号已经不在了」，
        // 与一开始读不到是同一个说法。
        var removed = await db.TaskKeyAliases.Where(a => a.Id == aliasId).ExecuteDeleteAsync(cancellationToken);
        if (removed == 0)
        {
            throw new NotFoundException("旧编号别名", aliasId);
        }

        // 账本里留一笔「谁、什么时候把哪个旧号删了」—— 删完就查不到它曾经指过谁了
        db.StatusEvents.Add(new StatusEvent
        {
            TaskId = alias.TaskId,
            FromStatus = null,
            ToStatus = null,
            Source = source,
            Actor = string.IsNullOrWhiteSpace(actor) ? null : actor.Trim(),
            Note = $"删除旧编号「{alias.AliasKey}」（现行编号 {task.Key}）",
            EventType = TaskEventTypes.KeyAliasRemoved,
            Payload = GuanfuJson.Serialize(new
            {
                aliasKey = alias.AliasKey,
                currentKey = task.Key
            }),
            CreatedAt = clock.UtcNow
        });
        await db.SaveChangesAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);
    }

    private static TaskKeyAliasDto ToDto(TaskKeyAlias alias) => new(
        alias.Id, alias.ProjectId, alias.TaskId, alias.AliasKey, alias.Note, alias.CreatedBy, alias.CreatedAt);
}
