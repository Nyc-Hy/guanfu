using Microsoft.EntityFrameworkCore;
using Guanfu.Application.Contracts;
using Guanfu.Domain;

namespace Guanfu.Application.Services;

/// <summary>agent 会话。对外给 agent 看的那一份。</summary>
public sealed record AgentSessionDto(
    Guid Id,
    Guid ProjectId,
    string ProjectName,
    Guid? TaskId,
    string? TaskKey,
    string AgentId,
    string RepoPath,
    string? Branch,
    DateTimeOffset StartedAt,
    DateTimeOffset LastSeenAt);

/// <summary>会话绑定结果。绑不上时把候选项目带回去，agent 能自己改对。</summary>
public sealed record SessionBindResult(
    bool Ok,
    AgentSessionDto? Session,
    string? Error = null,
    IReadOnlyList<string>? CandidateProjects = null)
{
    public static SessionBindResult Succeeded(AgentSessionDto session) => new(true, session);

    public static SessionBindResult Failed(string error, IReadOnlyList<string>? candidates = null) =>
        new(false, null, error, candidates);
}

/// <summary>
/// 会话服务。把「agent 这次干活」跟「观复里的项目 / 任务」接上。
///
/// 绑定键是**仓库目录**，不是项目 GUID：
/// agent 的工作目录落在哪个项目绑定的仓库范围内，就绑到那个项目。
/// 用目录而不是 GUID，是因为 GUID 得靠 agent 自己记着传，
/// 而「我在哪个目录干活」这件事 agent 天然知道、也不会传错。
/// </summary>
public interface IAgentSessionService
{
    /// <summary>
    /// 按仓库路径绑定会话。仓库落在某个项目绑定的目录内 → 绑定到该项目。
    /// 同一个 <paramref name="mcpSessionId"/> 复用同一条会话。
    /// <paramref name="sessionId"/> 指了某一条已有的会话时，续用那一条
    /// （调用带着它的 sessionId 来重新绑定）—— 排在协议会话 id 前面。
    /// </summary>
    Task<SessionBindResult> BindRepoAsync(
        string repoPath,
        string agentId,
        string? mcpSessionId = null,
        Guid? projectId = null,
        CancellationToken cancellationToken = default,
        Guid? sessionId = null);

    Task<AgentSessionDto?> GetAsync(Guid sessionId, CancellationToken cancellationToken = default);

    /// <summary>按 MCP 协议会话 id 找会话。同一个协议会话不该碎成一堆会话。</summary>
    Task<AgentSessionDto?> FindByMcpSessionIdAsync(
        string mcpSessionId,
        CancellationToken cancellationToken = default);

    /// <summary>认领任务后把任务挂到会话上。挂上之后工具调用自动归属到这个任务。</summary>
    Task<AgentSessionDto?> AttachTaskAsync(
        Guid sessionId,
        Guid taskId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 心跳：把「最后一次有动静」往前挪。一分钟内已经跳过的不重复写
    /// （agent 高频调用时会把这张表写爆）。
    /// 刚读出来的 DTO 里就带着上次心跳的时间，所以一分钟内连库都不用查 ——
    /// 每次工具调用都要走这一步，省下来的是每条调用一次查询。
    /// </summary>
    Task TouchAsync(AgentSessionDto session, CancellationToken cancellationToken = default);

    /// <summary>列出干过这个任务的会话（谁在什么时候接的活）。</summary>
    /// <summary>
    /// 最近还活着的 agent 会话（按最后有动静的时间倒序）。
    ///
    /// 「接入 agent」页拿它当心跳：人复制完配置，得能一眼看出
    /// 客户端到底连上没有、连上之后还在不在调工具。
    /// </summary>
    Task<IReadOnlyList<AgentSessionDto>> ListRecentAsync(
        int limit = 5,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentSessionDto>> ListByTaskAsync(
        Guid taskId,
        CancellationToken cancellationToken = default);
}

public sealed class AgentSessionService(IAppDbContext db, IClock clock) : IAgentSessionService
{
    public async Task<SessionBindResult> BindRepoAsync(
        string repoPath,
        string agentId,
        string? mcpSessionId = null,
        Guid? projectId = null,
        CancellationToken cancellationToken = default,
        Guid? sessionId = null)
    {
        if (string.IsNullOrWhiteSpace(repoPath))
        {
            return SessionBindResult.Failed("仓库路径不能为空。");
        }

        if (string.IsNullOrWhiteSpace(agentId))
        {
            return SessionBindResult.Failed("agentId 不能为空。");
        }

        var canonical = Canonicalize(repoPath);
        if (!Directory.Exists(canonical))
        {
            return SessionBindResult.Failed($"目录不存在: {canonical}");
        }

        Project? project;

        if (projectId is Guid explicitId)
        {
            project = await db.Projects
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == explicitId, cancellationToken);

            if (project is null)
            {
                return SessionBindResult.Failed($"项目 {explicitId} 不存在。");
            }

            // 显式指定了项目，还得确认这个目录确实在它的仓库范围内 ——
            // 否则「在 A 仓库干活、却绑到 B 项目」就又回来了。
            if (string.IsNullOrWhiteSpace(project.RepoRoot) ||
                !PathBoundary.IsSameOrInside(project.RepoRoot, canonical))
            {
                return SessionBindResult.Failed(
                    $"目录 {canonical} 不在项目「{project.Name}」绑定的仓库范围内" +
                    $"（{project.RepoRoot ?? "未绑仓库"}）。");
            }
        }
        else
        {
            var matches = await FindProjectMatchesAsync(canonical, cancellationToken);

            if (matches.Count == 0)
            {
                return SessionBindResult.Failed(
                    $"目录 {canonical} 不在任何项目绑定的仓库范围内。" +
                    "请先在观复里创建项目并绑定这个仓库，再让 agent 干活。",
                    await ListBoundProjectNamesAsync(cancellationToken));
            }

            // 同样具体的两个项目 —— 分不出来就不绑。
            // 猜一个会让审计把干活记到随机的那个项目上。
            if (matches.Count > 1 &&
                matches[0].RepoRoot!.Length == matches[1].RepoRoot!.Length)
            {
                return SessionBindResult.Failed(
                    $"目录 {canonical} 同时落在多个项目绑定的仓库范围内" +
                    $"（{string.Join("、", matches.Select(p => p.Name))}）。" +
                    "请显式指定 projectId 绑定到其中一个。",
                    matches.Select(p => p.Name).ToList());
            }

            project = matches[0];
        }

        AgentSession? session = null;

        // 调用带着某条会话的 sessionId 来：续用那一条（隔了很久接着干、换个目录重新绑）。
        // 这条会话是不是这个调用方能用得上的，由调用方那一层核过（凭证范围、agent 身份）。
        if (sessionId is Guid resumeId)
        {
            session = await db.AgentSessions
                .FirstOrDefaultAsync(s => s.Id == resumeId, cancellationToken);
        }

        if (session is null && !string.IsNullOrWhiteSpace(mcpSessionId))
        {
            session = await db.AgentSessions
                .FirstOrDefaultAsync(s => s.McpSessionId == mcpSessionId, cancellationToken);
        }

        if (session is null)
        {
            // 没有协议会话 id 时（直接走 HTTP 的 agent、或者客户端还没回填），
            // 复用「同一个 agent 在同一个仓库里刚开过的那条会话」——
            // 不然每次工具调用都新开一条，审计里会碎成一堆。
            var since = clock.UtcNow - RecentSessionWindow;

            session = await db.AgentSessions
                .Where(s =>
                    s.ProjectId == project.Id &&
                    s.RepoPath == canonical &&
                    s.AgentId == agentId.Trim() &&
                    s.EndedAt == null &&
                    s.LastSeenAt >= since)
                .OrderByDescending(s => s.LastSeenAt)
                .FirstOrDefaultAsync(cancellationToken);
        }

        if (session is null)
        {
            session = new AgentSession
            {
                ProjectId = project.Id,
                AgentId = agentId.Trim(),
                RepoPath = canonical,
                McpSessionId = string.IsNullOrWhiteSpace(mcpSessionId) ? null : mcpSessionId,
                StartedAt = clock.UtcNow,
                LastSeenAt = clock.UtcNow
            };

            db.AgentSessions.Add(session);
        }
        else
        {
            if (session.ProjectId != project.Id || session.AgentId != agentId.Trim())
            {
                session.TaskId = null;
            }

            session.ProjectId = project.Id;
            session.RepoPath = canonical;
            session.AgentId = agentId.Trim();
            session.LastSeenAt = clock.UtcNow;
            session.EndedAt = null;

            if (!string.IsNullOrWhiteSpace(mcpSessionId))
            {
                session.McpSessionId = mcpSessionId;
            }
        }

        await db.SaveChangesAsync(cancellationToken);

        return SessionBindResult.Succeeded(await BuildDtoAsync(session, cancellationToken));
    }

    public async Task<AgentSessionDto?> GetAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        var row = await ReadSessionAsync(s => s.Id == sessionId, cancellationToken);
        return row is null ? null : ToDto(row);
    }

    public async Task<AgentSessionDto?> FindByMcpSessionIdAsync(
        string mcpSessionId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(mcpSessionId))
        {
            return null;
        }

        var row = await ReadSessionAsync(s => s.McpSessionId == mcpSessionId, cancellationToken);
        return row is null ? null : ToDto(row);
    }

    /// <summary>读会话时一条查询要带回来的东西：会话本身、项目名、任务的编号。</summary>
    private sealed record SessionRow(
        Guid Id,
        Guid ProjectId,
        string? ProjectName,
        Guid? TaskId,
        string? TaskKey,
        string AgentId,
        string RepoPath,
        string? DefaultBranch,
        DateTimeOffset StartedAt,
        DateTimeOffset LastSeenAt);

    /// <summary>
    /// 一条查询把会话读全。
    ///
    /// 以前是三条（会话、项目、任务编号各一条），而每次工具调用里这一步要走三四遍
    /// （用量闸门、凭证范围、工具体、审计）—— 光是「现在是谁在调」就是十几条查询。
    /// </summary>
    private async Task<SessionRow?> ReadSessionAsync(
        System.Linq.Expressions.Expression<Func<AgentSession, bool>> predicate,
        CancellationToken cancellationToken)
    {
        return await db.AgentSessions
            .AsNoTracking()
            .Where(predicate)
            .Select(s => new SessionRow(
                s.Id,
                s.ProjectId,
                db.Projects.Where(p => p.Id == s.ProjectId).Select(p => p.Name).FirstOrDefault(),
                s.TaskId,
                // 任务必须属于同一个项目：挂错了项目的任务不算
                s.TaskId == null
                    ? null
                    : db.Tasks.Where(t => t.Id == s.TaskId && t.ProjectId == s.ProjectId)
                        .Select(t => t.Key).FirstOrDefault(),
                s.AgentId,
                s.RepoPath,
                db.Projects.Where(p => p.Id == s.ProjectId).Select(p => p.DefaultBranch).FirstOrDefault(),
                s.StartedAt,
                s.LastSeenAt))
            .FirstOrDefaultAsync(cancellationToken);
    }

    private static AgentSessionDto ToDto(SessionRow row) => new(
        row.Id,
        row.ProjectId,
        row.ProjectName ?? string.Empty,
        row.TaskId,
        row.TaskKey,
        row.AgentId,
        row.RepoPath,
        row.DefaultBranch,
        row.StartedAt,
        row.LastSeenAt);

    public async Task<AgentSessionDto?> AttachTaskAsync(
        Guid sessionId,
        Guid taskId,
        CancellationToken cancellationToken = default)
    {
        var session = await db.AgentSessions
            .FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken);

        if (session is null)
        {
            return null;
        }

        if (!await db.Tasks.AnyAsync(t => t.Id == taskId && t.ProjectId == session.ProjectId, cancellationToken))
        {
            throw new GuanfuException("会话只能关联同一项目的任务。");
        }

        session.TaskId = taskId;
        session.LastSeenAt = clock.UtcNow;
        await db.SaveChangesAsync(cancellationToken);

        return await BuildDtoAsync(session, cancellationToken);
    }

    public async Task TouchAsync(AgentSessionDto session, CancellationToken cancellationToken = default)
    {
        // 心跳别每次调用都写库 —— agent 高频调用时会把这张表写爆。
        // 一分钟内的重复调用直接跳过：DTO 里带着上次心跳的时间，这一步不用查库。
        if (clock.UtcNow - session.LastSeenAt < HeartbeatInterval)
        {
            return;
        }

        var tracked = await db.AgentSessions
            .FirstOrDefaultAsync(s => s.Id == session.Id, cancellationToken);

        if (tracked is null)
        {
            return;
        }

        // 并发的几次调用里可能已经有人写过心跳了：按库里的最新值再对一次
        if (clock.UtcNow - tracked.LastSeenAt < HeartbeatInterval)
        {
            return;
        }

        tracked.LastSeenAt = clock.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>同一 agent、同一仓库的会话在这个时间窗内可以复用。</summary>
    private static readonly TimeSpan RecentSessionWindow = TimeSpan.FromMinutes(30);

    /// <summary>会话心跳的最小间隔。</summary>
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMinutes(1);

    /// <summary>
    /// 找「这个目录落在哪些项目绑定的仓库内」。用包含关系而不是字符串相等 ——
    /// agent 在仓库的子目录里干活也算在同一个项目下。
    ///
    /// 多个项目都能匹配时取**最具体**的那个（路径最长）：
    /// 一个大仓库里再套一个小仓库时，agent 在小仓库里干活应该归小仓库。
    /// </summary>
    private async Task<List<Project>> FindProjectMatchesAsync(
        string canonicalPath,
        CancellationToken cancellationToken)
    {
        var bound = await db.Projects
            .AsNoTracking()
            .Where(p => p.RepoRoot != null)
            .ToListAsync(cancellationToken);

        // 仓库路径不当权限边界 —— 它决定不了「谁能看什么」（那由凭证的项目范围与会话
        // 显式绑定的项目说了算）。它只用来按目录反查项目：会话绑定要求目录落在
        // 某个项目配好的仓库范围内（AGENTS.md 规矩 17、25、61），所以这里按包含关系筛。
        return bound
            .Where(p => PathBoundary.IsSameOrInside(p.RepoRoot!, canonicalPath))
            .OrderByDescending(p => p.RepoRoot!.Length)
            .ToList();
    }

    /// <summary>已绑仓库的项目名。绑不上时告诉 agent「有哪些项目可以选」。</summary>
    private async Task<IReadOnlyList<string>> ListBoundProjectNamesAsync(
        CancellationToken cancellationToken)
        => await db.Projects
            .AsNoTracking()
            .Where(p => p.RepoRoot != null)
            .OrderBy(p => p.Name)
            .Select(p => p.Name)
            .ToListAsync(cancellationToken);

    private async Task<AgentSessionDto> BuildDtoAsync(
        AgentSession session,
        CancellationToken cancellationToken)
    {
        var project = await db.Projects
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == session.ProjectId, cancellationToken);

        Guid? taskId = null;
        string? taskKey = null;
        if (session.TaskId is not null)
        {
            var task = await db.Tasks
                .AsNoTracking()
                .Where(t => t.Id == session.TaskId && t.ProjectId == session.ProjectId)
                .Select(t => new { t.Id, t.Key })
                .FirstOrDefaultAsync(cancellationToken);
            taskId = task?.Id;
            taskKey = task?.Key;
        }

        return new AgentSessionDto(
            session.Id,
            session.ProjectId,
            project?.Name ?? string.Empty,
            taskId,
            taskKey,
            session.AgentId,
            session.RepoPath,
            project?.DefaultBranch,
            session.StartedAt,
            session.LastSeenAt);
    }

    /// <summary>列出干过这个任务的会话（谁在什么时候接的活）。</summary>
    public async Task<IReadOnlyList<AgentSessionDto>> ListRecentAsync(
        int limit = 5,
        CancellationToken cancellationToken = default)
    {
        var sessions = await db.AgentSessions
            .AsNoTracking()
            .OrderByDescending(s => s.LastSeenAt)
            .Take(Math.Clamp(limit, 1, 50))
            .ToListAsync(cancellationToken);

        var result = new List<AgentSessionDto>(sessions.Count);
        foreach (var session in sessions)
        {
            result.Add(await BuildDtoAsync(session, cancellationToken));
        }

        return result;
    }

    public async Task<IReadOnlyList<AgentSessionDto>> ListByTaskAsync(
        Guid taskId,
        CancellationToken cancellationToken = default)
    {
        var sessions = await db.AgentSessions
            .AsNoTracking()
            .Where(s => s.TaskId == taskId)
            .OrderByDescending(s => s.LastSeenAt)
            .ToListAsync(cancellationToken);

        var result = new List<AgentSessionDto>(sessions.Count);
        foreach (var session in sessions)
        {
            result.Add(await BuildDtoAsync(session, cancellationToken));
        }

        return result;
    }

    /// <summary>绝对路径 + 解符号链接。macOS 上 /tmp 其实是 /private/tmp。</summary>
    public static string Canonicalize(string path) =>
        PathBoundary.ResolveRealPath(path.Trim());
}
