using Microsoft.EntityFrameworkCore;
using Guanfu.Application.Contracts;
using Guanfu.Domain;

namespace Guanfu.Application.Services;

/// <summary>
/// 会话级写授权。
///
/// **为什么有它**：按次审批在高频造数时太粗 —— 人点一次头，
/// 脚本只能再改一条 SQL、重新申请一次审批。人点头时勾一个
/// 「批准后授权本会话对同一数据库的写操作免逐条审批」，这一条就顶一段时间（SIT 造数场景）。
///
/// **谁能给**：只有人。授权由「人批准一条 db_execute 审批」这件事产生，
/// agent 自己没有任何口子能给自己发授权。
///
/// **授权管到哪**：绑到「项目 + 会话 + 连接 + 服务器 + 库」。换个会话、换个库都不认；
/// 在这个范围里管的是**整个库上的写**（含建表改表），不是人刚批的那一条 SQL。
/// 写目标认不出来的语句永远不认授权（规矩 6.2：认错表 = 开了一扇不要审批的门）。
public interface ISessionWriteGrantService
{
    /// <summary>
    /// 给出授权。有效期夹在 5..480 分钟，默认 60。
    /// </summary>
    /// <param name="approvalId">这条授权是从哪条审批来的（账上要能追回去）。</param>
    Task<SessionWriteGrantDto> GrantAsync(
        Guid projectId,
        Guid sessionId,
        Guid connectionId,
        string server,
        string database,
        string grantedBy,
        Guid? grantedByMemberId = null,
        Guid? approvalId = null,
        int ttlMinutes = 60,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 撤销一条授权（条件更新：已撤销的撤不动）。
    /// 授权不存在时返回 null。
    ///
    /// 团队形态下只有**给授权的人**和管理员能撤 —— 与审批同一个口径：
    /// 普通成员只管自己名下的，管理员管全部。
    /// 「谁撤的」有成员会话时以成员显示名为准，不采信调用方自报的名字。
    /// </summary>
    Task<SessionWriteGrantDto?> RevokeAsync(
        Guid id,
        string? revokedBy = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 列授权。**必须限量**（规矩 31）—— 列表是一次性拉进浏览器的。
    ///
    /// 可见性落在服务层（规矩 59）：清单里有服务器地址、库名和会话 id，
    /// 普通成员只看得到自己给出的授权；管理员与单人本机看全部。
    /// </summary>
    /// <param name="includeInactive">true = 连撤销的、过期的也一起列出来。</param>
    Task<IReadOnlyList<SessionWriteGrantDto>> ListAsync(
        Guid? projectId = null,
        bool includeInactive = false,
        int limit = 200,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 找一条**现在还生效**的授权：没撤销、没过期，且会话 / 连接 / 库都对得上。
    /// 没有就返回 null —— 调用方据此回到逐条审批。
    /// </summary>
    Task<SessionWriteGrantDto?> FindLiveAsync(
        Guid projectId,
        Guid sessionId,
        Guid connectionId,
        string? server = null,
        string? database = null,
        CancellationToken cancellationToken = default);
}

public sealed class SessionWriteGrantService(
    IAppDbContext db,
    IClock clock,
    ICurrentMemberScope? currentMember = null) : ISessionWriteGrantService
{
    /// <summary>最短多久（分钟）。低于 5 分钟的授权跟「按次审批」没差别，别开这个口子。</summary>
    public const int MinTtlMinutes = 5;

    /// <summary>最长多久（分钟）。授权不能无限期 —— 那样就等于永久放行。</summary>
    public const int MaxTtlMinutes = 480;

    /// <summary>默认多久（分钟）。</summary>
    public const int DefaultTtlMinutes = 60;

    /// <summary>当前身份（没人登录 = 单人本机模式 = 不过滤）。</summary>
    private MemberScope? Scope => currentMember?.Current;

    public async Task<SessionWriteGrantDto> GrantAsync(
        Guid projectId,
        Guid sessionId,
        Guid connectionId,
        string server,
        string database,
        string grantedBy,
        Guid? grantedByMemberId = null,
        Guid? approvalId = null,
        int ttlMinutes = 60,
        CancellationToken cancellationToken = default)
    {
        if (ttlMinutes <= 0)
        {
            ttlMinutes = DefaultTtlMinutes;
        }

        var minutes = Math.Clamp(ttlMinutes, MinTtlMinutes, MaxTtlMinutes);
        var now = clock.UtcNow;

        var grant = new SessionWriteGrant
        {
            ProjectId = projectId,
            SessionId = sessionId,
            ConnectionId = connectionId,
            Server = server ?? string.Empty,
            Database = database ?? string.Empty,
            GrantedBy = string.IsNullOrWhiteSpace(grantedBy) ? "human" : grantedBy.Trim(),
            GrantedByMemberId = grantedByMemberId,
            ApprovalId = approvalId,
            CreatedAt = now,
            ExpiresAt = now.AddMinutes(minutes)
        };

        db.SessionWriteGrants.Add(grant);
        await db.SaveChangesAsync(cancellationToken);

        return ToDto(grant, now);
    }

    public async Task<SessionWriteGrantDto?> RevokeAsync(
        Guid id,
        string? revokedBy = null,
        CancellationToken cancellationToken = default)
    {
        var now = clock.UtcNow;

        // 谁撤的：有成员会话就以成员为准 —— 成员身份是服务端认的，
        // 请求里带来的名字只是给人看的补充（单人本机模式下没有成员会话，才沿用它）。
        // 不这样的话，成员能把自己那条授权的撤销人写成任意名字，账上就查不出是谁撤的。
        var memberName = Scope?.DisplayName;
        var actor = !string.IsNullOrWhiteSpace(memberName)
            ? memberName
            : (string.IsNullOrWhiteSpace(revokedBy) ? "human" : revokedBy.Trim());

        // 先认归属：没有这条 = 返回 null；有、但不是自己给的 = 拒（管理员与单人本机不限）。
        var existing = await db.SessionWriteGrants
            .AsNoTracking()
            .Where(g => g.Id == id)
            .Select(g => new { g.GrantedByMemberId })
            .FirstOrDefaultAsync(cancellationToken);

        if (existing is null)
        {
            return null;
        }

        if (Scope is { IsAdmin: false } member && existing.GrantedByMemberId != member.MemberId)
        {
            throw new GuanfuException("这条授权不是你给的，撤不了 —— 请让给授权的人或管理员来撤。");
        }

        // 条件更新：撤销与「正在用它执行」可能同时发生，
        // 只有还没被撤过的那一条才撤得动（撤两次不重复写账）。
        var affected = await db.SessionWriteGrants
            .Where(g => g.Id == id && g.RevokedAt == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(g => g.RevokedAt, now)
                .SetProperty(g => g.RevokedBy, actor), cancellationToken);

        if (affected == 0)
        {
            return null;
        }

        var revoked = await db.SessionWriteGrants
            .AsNoTracking()
            .FirstOrDefaultAsync(g => g.Id == id, cancellationToken);

        return revoked is null ? null : ToDto(revoked, now);
    }

    public async Task<IReadOnlyList<SessionWriteGrantDto>> ListAsync(
        Guid? projectId = null,
        bool includeInactive = false,
        int limit = 200,
        CancellationToken cancellationToken = default)
    {
        var now = clock.UtcNow;

        var query = db.SessionWriteGrants.AsNoTracking();

        // 普通成员只看得到自己给出的授权：服务器地址、库名、会话 id 不该列给别的成员。
        // 给的时候没记成员的老授权（这一列补上之前给的）只有管理员与 owner 看得到。
        if (Scope is { IsAdmin: false } member)
        {
            query = query.Where(g => g.GrantedByMemberId == member.MemberId);
        }

        if (projectId is not null)
        {
            query = query.Where(g => g.ProjectId == projectId);
        }

        if (!includeInactive)
        {
            // 只要还生效的：没撤销、也没过期。
            query = query.Where(g => g.RevokedAt == null && g.ExpiresAt > now);
        }

        var grants = await query
            .OrderByDescending(g => g.CreatedAt)
            .ThenByDescending(g => g.Id)
            .Take(Math.Clamp(limit, 1, 1000))
            .ToListAsync(cancellationToken);

        return grants.Select(g => ToDto(g, now)).ToList();
    }

    public async Task<SessionWriteGrantDto?> FindLiveAsync(
        Guid projectId,
        Guid sessionId,
        Guid connectionId,
        string? server = null,
        string? database = null,
        CancellationToken cancellationToken = default)
    {
        var now = clock.UtcNow;

        var grants = await db.SessionWriteGrants
            .AsNoTracking()
            .Where(g => g.ProjectId == projectId
                        && g.SessionId == sessionId
                        && g.ConnectionId == connectionId
                        && g.RevokedAt == null
                        && g.ExpiresAt > now)
            .OrderByDescending(g => g.CreatedAt)
            .ThenByDescending(g => g.Id)
            .Take(20)
            .ToListAsync(cancellationToken);

        foreach (var grant in grants)
        {
            // 库名 / 服务器对不上就不认：连接改了指向，就该重新批。
            if (!SameTarget(grant.Server, server) || !SameTarget(grant.Database, database))
            {
                continue;
            }

            return ToDto(grant, now);
        }

        return null;
    }

    /// <summary>
    /// 目标是否一致。**对不上就不认**（fail closed）：
    /// 授权是「人点头放行」，范围宁可窄一点也不肯宽 ——
    /// 库里没记全、或连接配置读不出服务器 / 库名时，一律回到逐条审批。
    /// </summary>
    private static bool SameTarget(string? recorded, string? current)
    {
        if (string.IsNullOrWhiteSpace(recorded) || string.IsNullOrWhiteSpace(current))
        {
            return false;
        }

        return string.Equals(recorded.Trim(), current.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static SessionWriteGrantDto ToDto(SessionWriteGrant g, DateTimeOffset now) => new(
        g.Id,
        g.ProjectId,
        g.SessionId,
        g.ConnectionId,
        g.Server,
        g.Database,
        g.GrantedBy,
        g.GrantedByMemberId,
        g.ApprovalId,
        g.CreatedAt,
        g.ExpiresAt,
        g.RevokedAt,
        g.RevokedBy,
        g.RevokedAt is null && g.ExpiresAt > now);
}
