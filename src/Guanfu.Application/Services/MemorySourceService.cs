using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Guanfu.Application.Contracts;
using Guanfu.Domain;
using Microsoft.EntityFrameworkCore;

namespace Guanfu.Application.Services;

/// <summary>
/// 记忆来源的本机授权签名（HMAC，密钥是人工凭证）。
///
/// 绑定五样：本机（凭证）、项目、这个来源、规范化后的根目录、读取范围。
/// 换机、重置凭证、目录换了位置、根目录被软链重新指向、范围变了 —— 任何一样变了签名都对不上，要重新确认。
/// **正常修改笔记不改签名**：它签的是「读哪里、读哪几类」，不是内容。
/// </summary>
public sealed class MemorySourceAuthorization(string localToken)
{
    private readonly byte[] _key = Encoding.UTF8.GetBytes(localToken ?? string.Empty);

    internal string Sign(Guid projectId, Guid sourceId, string fingerprint) => Convert.ToHexString(
        HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes($"guanfu-memory-source-v1/{projectId:N}/{sourceId:N}/{fingerprint}")));
}

/// <summary>
/// 原生记忆的来源：预览 → 人选段确认 → 收录，之后按人开的定时增量检查（或本机 agent 请求）同步。
///
/// 三条边界：
/// - **没选的片段不进项目库**：预览是现算的，不落库。跨项目的混合摘要只在本机选段的界面里看得到；
///   项目界面、MCP、同步计数只端出归了这个项目的内容；
/// - **同步不动人的结论**：来源文件变了只落成候选，等人比较；人的修改、忽略都不会被下一次同步盖掉；
/// - **授权只在本机有效**：每次读文件之前核一遍签名与根目录，对不上就停下来要人重新确认。
///
/// 观复只做确定性的解析、去重与存储 —— 一段归不归这个项目，先按仓库绑定给出线索，最终由人选。
/// </summary>
public sealed class MemorySourceService(
    IAppDbContext db,
    IClock clock,
    IMemorySourceFiles files,
    MemorySourceAuthorization authorization,
    ICurrentMemberScope? member = null)
{
    /// <summary>预览里每段摆多长的开头：够人认出是哪一条就行，全文收进去。</summary>
    public const int ExcerptPreviewLength = 240;

    private const int KeyPartMaxLength = 200;

    // 同一个来源的同步串行：服务本身是每个请求一个实例，锁得放在类型上
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> SyncGates = new();

    private sealed record ProjectBinding(Guid Id, string Name, string? RepoRoot);

    private sealed class Counts
    {
        public int Added, Changed, Unchanged, Duplicate, Skipped, Failed, Scanned;

        /// <summary>跳过的里面，有几段是人在收录时排除过的。</summary>
        public int Excluded;

        /// <summary>
        /// 把一段的计数并进总数。每一段先记在自己的一份上、保存成功才并进来 ——
        /// 保存失败的那段只算「失败」，不能同时算「新增」（它没进库）。
        /// </summary>
        public void Merge(Counts one)
        {
            Added += one.Added;
            Changed += one.Changed;
            Unchanged += one.Unchanged;
            Duplicate += one.Duplicate;
            Skipped += one.Skipped;
            Failed += one.Failed;
            Excluded += one.Excluded;
        }
    }

    public static MemorySourceScope DefaultScope(MemorySourceTool tool) =>
        tool == MemorySourceTool.Codex
            ? MemorySourceScope.Summaries | MemorySourceScope.Rollouts
            : MemorySourceScope.Index | MemorySourceScope.Topics;

    /// <summary>范围按工具算：给了这个工具没有的那一类，当没给（落回默认）。</summary>
    public static MemorySourceScope NormalizeScope(MemorySourceTool tool, MemorySourceScope scope)
    {
        var applicable = tool == MemorySourceTool.Codex
            ? MemorySourceScope.Summaries | MemorySourceScope.Rollouts | MemorySourceScope.RawNotes | MemorySourceScope.OtherNotes
            : MemorySourceScope.Index | MemorySourceScope.Topics;
        var masked = scope & applicable;
        return masked == MemorySourceScope.None ? DefaultScope(tool) : masked;
    }

    /// <summary>授权签的是什么：工具 + 规范化后的根目录 + 读取范围。</summary>
    public static string FingerprintOf(MemorySourceTool tool, string rootKey, MemorySourceScope scope) =>
        MemoryRules.Hash($"{tool}\n{rootKey}\n{(long)scope}")[..32];

    // ------------------------------------------------------------------
    // 预览与收录
    // ------------------------------------------------------------------

    /// <summary>
    /// 预览一个目录里能收的片段。不写库。
    /// 预览会按人给的路径读本机目录 —— 与收录同权：只有管理员能调（<see cref="Human"/>）。
    /// </summary>
    public async Task<MemorySourcePreviewDto> PreviewAsync(
        Guid projectId,
        MemorySourceTool tool,
        string path,
        MemorySourceScope scope,
        string? who = null,
        CancellationToken cancellationToken = default)
    {
        _ = Human(who);
        await RequireProjectAsync(projectId, cancellationToken);
        var (rootPath, rootKey) = ResolveRoot(path);
        scope = NormalizeScope(tool, scope);
        var scan = MemorySourceReader.Scan(files, rootKey, tool, scope, cancellationToken);
        return await BuildPreviewAsync(projectId, tool, rootPath, rootKey, scope, scan, cancellationToken);
    }

    /// <summary>
    /// 人确认了：记下这个来源与它的本机授权，把选中的片段收成「待确认」的记忆。
    /// 预览之后目录或范围变了要重新预览（指纹对不上）；预览之后内容变了，选中的那几段按现在的内容收，不在了的报出来。
    /// </summary>
    public async Task<MemorySourceSyncResultDto> ImportAsync(
        Guid projectId,
        MemorySourceTool tool,
        string path,
        MemorySourceScope scope,
        string fingerprint,
        IReadOnlyCollection<string> keys,
        string? who = null,
        CancellationToken cancellationToken = default)
    {
        var actor = Human(who);
        var (rootPath, rootKey) = ResolveRoot(path);
        scope = NormalizeScope(tool, scope);
        var current = FingerprintOf(tool, rootKey, scope);
        if (!string.Equals(current, fingerprint?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new GuanfuException("目录或读取范围跟预览时不一样了，请重新预览再确认。");
        }

        var wanted = (keys ?? []).Where(key => !string.IsNullOrWhiteSpace(key)).Select(NormalizeKey).ToHashSet(StringComparer.Ordinal);
        if (wanted.Count == 0)
        {
            throw new GuanfuException("要先选至少一段。");
        }

        // 收录与同步都往同一个来源里写：先排队，别两边同时开写事务（后写的一方会整批撞上写锁）。
        // 来源还不存在时没有同步可撞；存在就取它那一把。
        var existingId = await db.MemorySources.AsNoTracking()
            .Where(item => item.ProjectId == projectId && item.Tool == tool && item.RootKey == rootKey)
            .Select(item => (Guid?)item.Id)
            .SingleOrDefaultAsync(cancellationToken);
        var gate = existingId is { } gateId ? SyncGates.GetOrAdd(gateId, _ => new SemaphoreSlim(1, 1)) : null;
        if (gate is not null)
        {
            await gate.WaitAsync(cancellationToken);
        }

        try
        {
            return await ImportCoreAsync(projectId, tool, rootPath, rootKey, scope, wanted, actor, cancellationToken);
        }
        finally
        {
            gate?.Release();
        }
    }

    private async Task<MemorySourceSyncResultDto> ImportCoreAsync(
        Guid projectId,
        MemorySourceTool tool,
        string rootPath,
        string rootKey,
        MemorySourceScope scope,
        HashSet<string> wanted,
        string actor,
        CancellationToken cancellationToken)
    {
        await RequireOpenProjectAsync(projectId, cancellationToken);
        var scan = MemorySourceReader.Scan(files, rootKey, tool, scope, cancellationToken);
        var bindings = await LoadBindingsAsync(cancellationToken);

        await using var transaction = await db.BeginWriteTransactionAsync(cancellationToken);
        var source = await db.MemorySources.SingleOrDefaultAsync(
            s => s.ProjectId == projectId && s.Tool == tool && s.RootKey == rootKey, cancellationToken);
        if (source is null)
        {
            source = new MemorySource { ProjectId = projectId, Tool = tool, CreatedAt = clock.UtcNow };
            db.MemorySources.Add(source);
        }

        source.RootPath = rootPath;
        source.RootKey = rootKey;
        source.Scope = scope;
        source.Paused = false;
        source.Authorization = authorization.Sign(projectId, source.Id, FingerprintOf(tool, rootKey, scope));
        source.AuthorizedAt = clock.UtcNow;
        source.AuthorizedBy = actor;
        source.UpdatedAt = source.AuthorizedAt;
        await db.SaveChangesAsync(cancellationToken);

        var counts = new Counts { Scanned = scan.Fragments.Count };
        var problems = new List<string>();
        foreach (var fragment in scan.Fragments.Where(fragment => wanted.Contains(fragment.Key)))
        {
            var one = new Counts();
            try
            {
                await ApplyAsync(source, fragment, forceInclude: true, bindings, one, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                counts.Merge(one);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DbUpdateException or GuanfuException or InvalidOperationException)
            {
                db.ClearTracking();
                // 清跟踪之后来源也脱了钩：重新取一份，不然这次收录的同步记录（时间、计数）落不了库
                source = await db.MemorySources.SingleAsync(item => item.Id == source.Id, cancellationToken);
                counts.Failed++;
                problems.Add($"「{fragment.Title}」没收进来：{ex.Message}");
            }
        }

        var found = scan.Fragments.Select(fragment => fragment.Key).ToHashSet(StringComparer.Ordinal);
        problems.AddRange(wanted.Where(key => !found.Contains(key))
            .Select(key => $"预览之后来源变了：「{KeyPartOf(key)}」这一段不在了，没收。"));

        // 默认勾着、人没选的那些：记下来。自动同步从此不再自己收它们（原文改了也不收），直到人在预览里重新勾上 ——
        // 不然人前脚取消勾选，「立即同步」后脚又把它收进待确认。
        var shared = await SharedDirectoryAsync(projectId, tool, rootKey, cancellationToken);
        var linked = (await db.MemorySourceLinks.AsNoTracking()
                .Where(link => link.Tool == tool && link.RootKey == rootKey
                               && (link.ProjectId == projectId || link.EntryId != null))
                .Select(link => new { link.RelativePath, link.Fragment }).ToListAsync(cancellationToken))
            .Select(link => (link.RelativePath, link.Fragment)).ToHashSet();
        var excludedNow = 0;
        foreach (var fragment in scan.Fragments.Where(fragment => !wanted.Contains(fragment.Key)))
        {
            var keyPart = KeyPartOf(fragment.Key);
            var marker = MemoryRules.Hash(fragment.Key);
            if (linked.Contains((fragment.RelativePath, keyPart)) || linked.Contains(("", marker))
                || !DefaultSelection(tool, fragment, projectId, bindings, shared).Ticked)
            {
                continue;
            }

            // 片段键有时就是整句笔记。只保存稳定键的摘要，其他项目既看不到原文，也不会把排除当作认领。
            db.MemorySourceLinks.Add(new MemorySourceLink
            {
                ProjectId = projectId, SourceId = source.Id, Tool = tool, RootKey = rootKey,
                RelativePath = "", Fragment = marker, ExcludedAt = clock.UtcNow, ExcludedBy = actor,
                CreatedAt = clock.UtcNow, LastSeenAt = clock.UtcNow
            });
            linked.Add(("", marker));
            excludedNow++;
        }

        if (excludedNow > 0)
        {
            problems.Add($"有 {excludedNow} 段你没有选：同步也不会自己收它们，要用就在预览里勾上。");
        }

        var (sync, warnings) = await RecordScanAsync(source, scan, counts, "收录", actor, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new MemorySourceSyncResultDto(await ToDtoAsync(source, Evaluate(source), cancellationToken), sync, [.. warnings, .. problems], null);
    }

    /// <summary>
    /// 重新确认一个来源（换机、重置过人工凭证之后，或者目录换了位置）。授权是按这台机器的人工凭证签的，带不过来：
    /// 人在本机重新预览这个目录、确认还是读它，这里重签一次。**不收任何片段** —— 那是「收录」的事；
    /// 收过的片段在预览里默认不再勾，一个都不勾就没法借收录来重新确认。
    /// 目录换了位置时，这个来源名下的出处跟着搬到新的位置 —— 不搬的话同步会把每一段都当成新来的。
    /// </summary>
    public async Task<MemorySourceDto> ReconfirmAsync(
        Guid sourceId,
        string path,
        string fingerprint,
        string? who = null,
        CancellationToken cancellationToken = default)
    {
        var actor = Human(who);
        var (rootPath, rootKey) = ResolveRoot(path);
        var source = await RequireSourceAsync(sourceId, cancellationToken);
        if (files.ResolveDirectory(rootPath) is null)
        {
            throw new GuanfuException(
                $"目录不在了或读不了：{rootPath}。换电脑之后记忆多半在新的位置，填它现在的目录再预览。");
        }

        // 与预览同一个指纹：预览之后目录或读取范围变了就重新预览
        var current = FingerprintOf(source.Tool, rootKey, source.Scope);
        if (!string.Equals(current, fingerprint?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new GuanfuException("目录或读取范围跟预览时不一样了，请重新预览再确认。");
        }

        var projectId = source.ProjectId;
        await RequireOpenProjectAsync(projectId, cancellationToken);

        await using var transaction = await db.BeginWriteTransactionAsync(cancellationToken);
        source = await db.MemorySources.SingleOrDefaultAsync(item => item.Id == sourceId, cancellationToken)
            ?? throw new NotFoundException("记忆来源", sourceId);
        if (await db.MemorySources.AnyAsync(item => item.Id != sourceId && item.ProjectId == projectId
                 && item.Tool == source.Tool && item.RootKey == rootKey, cancellationToken))
        {
            throw new GuanfuException("这个目录在项目里已经另有一个来源了：用那一个，或者先把旧的移除。");
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(PathBoundary.Normalize(rootKey), PathBoundary.Normalize(source.RootKey), comparison))
        {
            await MoveLinksAsync(source, rootKey, cancellationToken);
        }

        source.RootPath = rootPath;
        source.RootKey = rootKey;
        source.Authorization = authorization.Sign(projectId, source.Id, current);
        source.AuthorizedAt = clock.UtcNow;
        source.AuthorizedBy = actor;
        source.UpdatedAt = source.AuthorizedAt;
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await ToDtoAsync(source, Evaluate(source), cancellationToken);
    }

    /// <summary>目录换了位置：这个来源名下的出处（收过的、忽略过的）都搬到新的位置上；新位置上已经有一条的留着不动。</summary>
    private async Task MoveLinksAsync(MemorySource source, string rootKey, CancellationToken cancellationToken)
    {
        var moving = await db.MemorySourceLinks
            .Where(link => link.ProjectId == source.ProjectId && link.Tool == source.Tool && link.RootKey == source.RootKey)
            .ToListAsync(cancellationToken);
        var occupied = (await db.MemorySourceLinks.AsNoTracking()
                .Where(link => link.ProjectId == source.ProjectId && link.Tool == source.Tool && link.RootKey == rootKey)
                .Select(link => new { link.RelativePath, link.Fragment }).ToListAsync(cancellationToken))
            .Select(link => (link.RelativePath, link.Fragment))
            .ToHashSet();

        foreach (var link in moving.Where(link => occupied.Add((link.RelativePath, link.Fragment))))
        {
            link.RootKey = rootKey;
        }
    }

    private async Task<MemorySourcePreviewDto> BuildPreviewAsync(
        Guid projectId,
        MemorySourceTool tool,
        string rootPath,
        string rootKey,
        MemorySourceScope scope,
        MemorySourceScan scan,
        CancellationToken cancellationToken)
    {
        var links = await db.MemorySourceLinks.AsNoTracking()
            .Where(link => link.Tool == tool && link.RootKey == rootKey)
            .ToListAsync(cancellationToken);
        var linkedIds = links.Select(link => link.EntryId).Where(id => id is not null).Select(id => id!.Value).Distinct().ToList();
        var linkedEntries = linkedIds.Count == 0
            ? []
            : await db.MemoryEntries.AsNoTracking()
                .Where(entry => linkedIds.Contains(entry.Id))
                .Select(entry => new { entry.Id, entry.Status })
                .ToListAsync(cancellationToken);
        var bindings = await LoadBindingsAsync(cancellationToken);

        var shared = await SharedDirectoryAsync(projectId, tool, rootKey, cancellationToken);
        var fragments = new List<MemorySourceFragmentDto>(scan.Fragments.Count);
        foreach (var fragment in scan.Fragments)
        {
            var keyPart = KeyPartOf(fragment.Key);
            var same = links.Where(link => link.RelativePath == fragment.RelativePath && link.Fragment == keyPart).ToList();
            var marker = MemoryRules.Hash(fragment.Key);
            var own = same.FirstOrDefault(link => link.ProjectId == projectId)
                      ?? links.FirstOrDefault(link => link.ProjectId == projectId && link.RelativePath == ""
                                                      && link.Fragment == marker && link.ExcludedAt != null);
            var elsewhere = same.FirstOrDefault(link => link.ProjectId != projectId && link.EntryId != null);
            var (ticked, note) = DefaultSelection(tool, fragment, projectId, bindings, shared);

            if (own is not null)
            {
                var entry = own.EntryId is { } ownEntry ? linkedEntries.FirstOrDefault(item => item.Id == ownEntry) : null;
                note = entry is not null
                    ? own.IgnoredHash == fragment.Hash
                        ? "来源的这一版你忽略过"
                        : $"已经收过（{UiText.MemoryStatusLabel(entry.Status)}）"
                    : own.ExcludedAt is not null
                        ? "收录时你没有选它 —— 同步也不会自己收；确实这里要用，勾上就会收进来"
                        : "这份内容之前被忽略过；确实这里要用，勾上就会收进来";
                ticked = false;
            }
            else if (elsewhere is not null)
            {
                var other = bindings.FirstOrDefault(project => project.Id == elsewhere.ProjectId);
                note = $"已经归了「{other?.Name ?? "别的项目"}」—— 这个项目的同步会跳过它；确实这里也要用，就勾上另建一条";
                ticked = false;
            }
            fragments.Add(new MemorySourceFragmentDto(
                fragment.Key,
                fragment.RelativePath,
                fragment.Fragment,
                fragment.Title,
                fragment.Summary,
                MemorySourceReader.Clip((fragment.Excerpt ?? fragment.Body).Replace('\n', ' '), ExcerptPreviewLength),
                fragment.Kind.ToString(),
                fragment.Evidence,
                ticked,
                note));
        }

        return new MemorySourcePreviewDto(
            FingerprintOf(tool, rootKey, scope),
            tool.ToString(),
            UiText.MemorySourceToolLabel(tool),
            rootPath,
            scope.ToString(),
            UiText.MemoryScopeLabel(scope),
            fragments,
            scan.Warnings,
            scan.Complete,
            fragments.Count(fragment => fragment.Ticked),
            fragments.Count);
    }

    /// <summary>预览里默认勾不勾这一段：只看片段自己的线索，不看已有的出处记录。</summary>
    private (bool Ticked, string? Note) DefaultSelection(
        MemorySourceTool tool, MemoryFragment fragment, Guid projectId, IReadOnlyList<ProjectBinding> bindings, bool shared)
    {
        if (fragment.Evidence is not null && fragment.Evidence.StartsWith("个人偏好", StringComparison.Ordinal))
        {
            return (false, fragment.Evidence);
        }

        if (tool == MemorySourceTool.Codex)
        {
            // Codex 的摘要目录里常混着好几个项目：有归属线索的按线索给，没线索的默认不勾
            var (suggested, hint) = Suggest(fragment, bindings, projectId);
            return (suggested == projectId, hint);
        }

        return shared ? (false, "多个项目使用这个目录，请勾选属于本项目的片段") : (true, null);
    }

    /// <summary>
    /// 这段像是在哪个项目的仓库里得出的：按项目绑定的仓库路径比包含关系，取最具体的那个。
    /// 只是线索 —— 多个项目绑在同一个目录、跨了几个仓库、旧路径，都分不出来，留给人选。
    /// </summary>
    private (Guid? ProjectId, string? Note) Suggest(
        MemoryFragment fragment,
        IReadOnlyList<ProjectBinding> bindings,
        Guid projectId)
    {
        var paths = fragment.EvidencePaths;
        if (paths.Count == 0 && MemorySourceReader.KindOf(fragment.Title) == MemoryKind.Preference)
        {
            // 用户画像、使用偏好这类：是这个工具的使用者自己的，不归任何项目
            return (null, "个人 / 通用");
        }

        var matched = new HashSet<Guid>();
        foreach (var path in paths)
        {
            var candidate = ExpandHome(path);
            if (candidate is null)
            {
                continue;
            }

            var hits = Hits(bindings, candidate);
            if (hits is null)
            {
                // 字面上比不上、这个目录现在还在：解析软链再比一次 —— 项目绑定的仓库路径记的是解析之后的，
                // 人从软链进去干活时，agent 写下的也是软链这条路
                var real = files.ResolveDirectory(candidate);
                hits = real is null ? null : Hits(bindings, real);
            }

            if (hits is null)
            {
                continue;
            }

            if (hits.Count > 1)
            {
                return (null, "这个目录绑了多个项目，分不出是哪个的");
            }

            matched.Add(hits[0].Id);
        }

        if (matched.Count == 0)
        {
            return (null, paths.Count == 0
                ? "没写明是哪个目录的 —— 你看是不是这个项目的"
                : "提到的目录不是任何一个项目绑定的仓库（可能是旧路径）—— 你看是不是这个项目的");
        }

        if (matched.Count > 1)
        {
            return (null, "跨了几个项目的目录 —— 你看要归哪一个");
        }

        var found = matched.First();
        return found == projectId
            ? (found, "像是在这个项目的仓库里得出的")
            : (found, $"像是「{bindings.First(binding => binding.Id == found).Name}」的 —— 不收进这个项目；确实这里也要用，就勾上另建一条");
    }

    // ------------------------------------------------------------------
    // 同步
    // ------------------------------------------------------------------

    /// <summary>
    /// 同步一个来源。同一个来源的并发同步排队串行；授权对不上就不读文件，把原因带回去。
    /// <paramref name="who"/> 只是记在同步记录里（人点的、本机 agent 请求的、定时检查）。
    /// </summary>
    public async Task<MemorySourceSyncResultDto> SyncAsync(
        Guid sourceId,
        string? who = null,
        CancellationToken cancellationToken = default)
    {
        // 先排队再碰库：同一个来源的两个同步从头到尾不重叠
        var gate = SyncGates.GetOrAdd(sourceId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var source = await db.MemorySources.SingleOrDefaultAsync(item => item.Id == sourceId, cancellationToken)
                ?? throw new NotFoundException("记忆来源", sourceId);
            var project = await db.Projects.AsNoTracking()
                .FirstOrDefaultAsync(item => item.Id == source.ProjectId, cancellationToken);
            if (project is null)
            {
                throw new NotFoundException("记忆来源", sourceId);
            }

            var (state, hint) = Evaluate(source);
            if (state != MemorySourceState.Ready)
            {
                return new MemorySourceSyncResultDto(
                    await ToDtoAsync(source, (state, hint), cancellationToken), null, [], hint ?? "这个来源现在不参与同步。");
            }

            if (project.IsArchived)
            {
                return new MemorySourceSyncResultDto(
                    await ToDtoAsync(source, (state, hint), cancellationToken), null, [],
                    "这个项目已归档：记忆照常读得到，但不再同步来源。要同步请先恢复项目。");
            }

            var scan = MemorySourceReader.Scan(files, source.RootKey, source.Tool, source.Scope, cancellationToken);
            var bindings = await LoadBindingsAsync(cancellationToken);
            var counts = new Counts { Scanned = scan.Fragments.Count };
            var problems = new List<string>();

            await using var transaction = await db.BeginWriteTransactionAsync(cancellationToken);
            source = await db.MemorySources.SingleAsync(item => item.Id == sourceId, cancellationToken);
            var shared = await SharedDirectoryAsync(source.ProjectId, source.Tool, source.RootKey, cancellationToken);
            foreach (var fragment in scan.Fragments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var one = new Counts();
                try
                {
                    await ApplyAsync(source, fragment, forceInclude: false, bindings, one, cancellationToken, shared);
                    await db.SaveChangesAsync(cancellationToken);
                    counts.Merge(one);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DbUpdateException or GuanfuException or InvalidOperationException)
                {
                    // 一段出问题不牵连其它的：丢掉这一段的改动，接着往下
                    db.ClearTracking();
                    source = await db.MemorySources.SingleAsync(item => item.Id == sourceId, cancellationToken);
                    counts.Failed++;
                    problems.Add($"「{fragment.Title}」没处理：{ex.Message}");
                }
            }

            var (sync, warnings) = await RecordScanAsync(source, scan, counts, "同步", who, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            if (counts.Excluded > 0)
            {
                problems.Add($"{counts.Excluded} 段是你在收录时排除过的，没有动；要用就在预览里勾上。");
            }

            return new MemorySourceSyncResultDto(
                await ToDtoAsync(source, Evaluate(source), cancellationToken), sync, [.. warnings, .. problems], null);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>把开了定时检查的来源都同步一遍（定时任务用）。返回真的读了文件的个数。</summary>
    public async Task<int> SyncDueAsync(CancellationToken cancellationToken = default)
    {
        var due = await db.MemorySources.AsNoTracking()
            .Where(source => source.AutoSync && !source.Paused)
            .Select(source => source.Id)
            .ToListAsync(cancellationToken);

        var synced = 0;
        foreach (var sourceId in due)
        {
            var result = await SyncAsync(sourceId, "定时检查", cancellationToken);
            if (result.Sync is not null)
            {
                synced++;
            }
        }

        return synced;
    }

    /// <summary>
    /// 一个片段落到这个项目上。收录（人刚选中的）与同步（自动的）共用这一段，差别只在 <paramref name="forceInclude"/>：
    /// 自动同步只收「明确归这个项目」的片段 —— 线索指向别的项目、分不出来、个人偏好、人排除过的一律跳过，
    /// 留在本机预览里等人选；同一个片段已经归了别的项目时也跳过。
    /// 人在预览里明确选了就不受这些限制：给这个项目另建一条，两边各自独立。
    /// </summary>
    private async Task ApplyAsync(
        MemorySource source,
        MemoryFragment fragment,
        bool forceInclude,
        IReadOnlyList<ProjectBinding> bindings,
        Counts counts,
        CancellationToken cancellationToken,
        bool shared = false)
    {
        var projectId = source.ProjectId;
        var keyPart = KeyPartOf(fragment.Key);
        var now = clock.UtcNow;

        var marker = MemoryRules.Hash(fragment.Key);
        var same = await db.MemorySourceLinks
            .Where(link => link.Tool == source.Tool && link.RootKey == source.RootKey
                           && ((link.RelativePath == fragment.RelativePath && link.Fragment == keyPart)
                               || (link.ProjectId == projectId && link.RelativePath == "" && link.Fragment == marker)))
            .ToListAsync(cancellationToken);
        var own = same.FirstOrDefault(link => link.ProjectId == projectId);
        if (forceInclude && own?.ExcludedAt is not null)
        {
            db.MemorySourceLinks.Remove(own);
            own = null;
        }

        if (own is null)
        {
            if (!forceInclude && (same.Any(link => link.EntryId != null) || !BelongsToProject(source, fragment, bindings, shared)))
            {
                // 一个片段已归 A 项目时，B 的自动同步跳过它；线索指向别处 / 没线索的也不自己收
                counts.Skipped++;
                return;
            }

            // 同一段话这个项目已经从别处收过（Codex 新旧目录双写、同一句话写了两份）：只补一条出处，正文不再建一条
            var existing = await db.MemoryEntries.FirstOrDefaultAsync(entry => entry.ProjectId == projectId
                && db.MemorySourceLinks.Any(link => link.EntryId == entry.Id && link.ProjectId == projectId
                                                    && link.CapturedHash == fragment.Hash), cancellationToken);
            if (existing is null)
            {
                // 升级前已导入的来源还没有摘要。位置和不可变的原生首版都相符才重新关联。
                var portable = MemorySourceReader.PortableFragment(keyPart);
                var origin = MemoryRules.OriginOf(source.Tool);
                var legacy = await db.MemorySourceLinks.FirstOrDefaultAsync(link =>
                    link.ProjectId == projectId && link.RootKey == "" && link.Tool == source.Tool
                    && link.RelativePath == fragment.RelativePath && (link.Fragment == keyPart || link.Fragment == portable)
                    && link.CapturedHash == null && db.MemoryVersions.Any(version => version.ProjectId == projectId
                        && version.EntryId == link.EntryId && version.Number == 1 && version.ContentHash == fragment.Hash)
                    && db.MemoryEntries.Any(entry => entry.Id == link.EntryId && entry.ProjectId == projectId && entry.Origin == origin),
                    cancellationToken);
                if (legacy is not null)
                {
                    legacy.CapturedHash = fragment.Hash;
                    existing = await db.MemoryEntries.SingleAsync(entry => entry.Id == legacy.EntryId, cancellationToken);
                }
            }

            if (existing is not null)
            {
                if (existing.Status is MemoryStatus.Retired or MemoryStatus.Superseded)
                {
                    // 收起来 / 已被取代的那份内容不换个位置再冒出来
                    var ignored = NewLink(source, fragment, keyPart, null, now);
                    ignored.IgnoredHash = fragment.Hash;
                    db.MemorySourceLinks.Add(ignored);
                    counts.Skipped++;
                    return;
                }

                db.MemorySourceLinks.Add(NewLink(source, fragment, keyPart, existing.Id, now));
                counts.Duplicate++;
                return;
            }

            var created = CreateEntry(source, fragment, now);
            db.MemorySourceLinks.Add(NewLink(source, fragment, keyPart, created.Id, now));
            counts.Added++;
            return;
        }

        own.LastSeenAt = now;
        if (own.EntryId is not { } entryId)
        {
            // 没有条目的记录，自动同步都不收：
            // - 人收录时排除过的：原文改了也不收，直到人在预览里重新勾上；
            // - 内容与这个项目里收起来 / 已取代的那份一样的：还是这一份就不打扰（换了内容当新的一条收，仍然要人确认）。
            // 人在预览里明确勾了就不受这两条限制 —— 现在的表态比早先的算数。
            if (!forceInclude && (own.ExcludedAt is not null || own.IgnoredHash == fragment.Hash))
            {
                counts.Skipped++;
                if (own.ExcludedAt is not null)
                {
                    counts.Excluded++;
                }

                return;
            }

            var revived = CreateEntry(source, fragment, now);
            own.EntryId = revived.Id;
            own.SourceId = source.Id;
            own.CapturedHash = fragment.Hash;
            own.IgnoredHash = null;
            own.ExcludedAt = null;
            own.ExcludedBy = null;
            own.LastSeenHash = fragment.Hash;
            counts.Added++;
            return;
        }

        var entry = await db.MemoryEntries.FirstOrDefaultAsync(item => item.Id == entryId, cancellationToken);
        if (entry is null)
        {
            counts.Failed++;
            return;
        }

        own.LastSeenHash = fragment.Hash;
        if (fragment.Hash == own.CapturedHash || fragment.Hash == own.IgnoredHash)
        {
            // 来源还是收进来时那一份：人后来怎么改结论都不打扰。忽略过的那一版也不再问。
            counts.Unchanged++;
            return;
        }

        if (entry.Status != MemoryStatus.Active)
        {
            // 待确认的、收起的、已被取代的：来源变了也不打扰（等它回到使用中，下一次同步会再提出来）
            counts.Skipped++;
            return;
        }

        // 来源变了：落成候选等人比较 —— 已确认的版本照常可读，人的修改不会被盖掉
        var requestHash = MemoryRules.Hash($"source-update\n{own.Id}\n{fragment.Hash}");
        var waiting = await db.MemoryCandidates.AnyAsync(
            candidate => candidate.EntryId == entry.Id && candidate.RequestHash == requestHash
                         && candidate.Status == MemoryCandidateStatus.Pending,
            cancellationToken);
        if (waiting)
        {
            counts.Unchanged++;
            return;
        }

        db.MemoryCandidates.Add(new MemoryCandidate
        {
            ProjectId = projectId,
            EntryId = entry.Id,
            Kind = MemoryCandidateKind.SourceUpdate,
            BaseVersionId = entry.CurrentVersionId,
            Title = fragment.Title,
            Summary = fragment.Summary,
            Body = fragment.Body,
            ProposedKind = fragment.Kind,
            SourceExcerpt = MemorySourceReader.Clip(fragment.Body, MemoryRules.ExcerptMaxLength),
            SourceLinkId = own.Id,
            SourceHash = fragment.Hash,
            SubmittedBy = UiText.MemorySourceToolLabel(source.Tool),
            RequestHash = requestHash,
            Status = MemoryCandidateStatus.Pending,
            CreatedAt = now
        });
        counts.Changed++;
    }

    /// <summary>
    /// 自动同步收不收这一段（「明确归这个项目」才算）。
    /// Claude 的目录按项目分、没有更细的归属线索：目录只有这一个项目在用时，里面的内容才算这个项目的（个人偏好除外）；
    /// 好几个项目登记了同一个目录（前后端同仓…）时，新出现的段分不清是谁的 —— 只更新已经收过的，新的留给人在预览里选。
    /// Codex 的混合摘要要线索落在这个项目。
    /// </summary>
    private bool BelongsToProject(
        MemorySource source, MemoryFragment fragment, IReadOnlyList<ProjectBinding> bindings, bool shared)
    {
        if (fragment.Evidence is not null && fragment.Evidence.StartsWith("个人偏好", StringComparison.Ordinal))
        {
            return false;
        }

        if (source.Tool == MemorySourceTool.Claude)
        {
            return !shared;
        }

        var (suggested, _) = Suggest(fragment, bindings, source.ProjectId);
        return suggested == source.ProjectId;
    }

    private Task<bool> SharedDirectoryAsync(Guid projectId, MemorySourceTool tool, string rootKey, CancellationToken ct) =>
        db.MemorySources.AsNoTracking().AnyAsync(source =>
            source.ProjectId != projectId && source.Tool == tool && source.RootKey == rootKey, ct);

    private async Task<List<ProjectBinding>> LoadBindingsAsync(CancellationToken cancellationToken) =>
        await db.Projects.AsNoTracking()
            .Select(project => new ProjectBinding(project.Id, project.Name, project.RepoRoot))
            .ToListAsync(cancellationToken);

    private MemoryEntry CreateEntry(MemorySource source, MemoryFragment fragment, DateTimeOffset now)
    {
        var toolLabel = UiText.MemorySourceToolLabel(source.Tool);
        var entry = new MemoryEntry
        {
            ProjectId = source.ProjectId,
            Title = fragment.Title,
            Summary = fragment.Summary,
            Body = fragment.Body,
            Kind = fragment.Kind,
            Status = MemoryStatus.Pending,
            Origin = MemoryRules.OriginOf(source.Tool),
            OriginAuthor = toolLabel,
            Author = toolLabel,
            CreatedAt = now,
            UpdatedAt = now
        };
        var version = new MemoryVersion
        {
            EntryId = entry.Id,
            ProjectId = source.ProjectId,
            Number = 1,
            Title = entry.Title,
            Summary = entry.Summary,
            Body = entry.Body,
            Kind = entry.Kind,
            Status = MemoryStatus.Pending,
            SourceExcerpt = MemorySourceReader.Clip(fragment.Body, MemoryRules.ExcerptMaxLength),
            Author = toolLabel,
            SourceTime = fragment.SourceTime ?? now,
            CreatedAt = now,
            ContentHash = MemoryRules.Hash(entry.Body),
            Note = MemorySourceReader.Clip($"从 {toolLabel} 的记忆收录（{fragment.RelativePath}），等人确认", MemoryRules.NoteMaxLength)
        };
        entry.CurrentVersionId = version.Id;
        db.MemoryEntries.Add(entry);
        db.MemoryVersions.Add(version);
        return entry;
    }

    private static MemorySourceLink NewLink(MemorySource source, MemoryFragment fragment, string keyPart, Guid? entryId, DateTimeOffset now) =>
        new()
        {
            ProjectId = source.ProjectId,
            EntryId = entryId,
            SourceId = source.Id,
            Tool = source.Tool,
            RootKey = source.RootKey,
            RelativePath = fragment.RelativePath,
            Fragment = keyPart,
            CapturedHash = entryId is null ? null : fragment.Hash,
            LastSeenHash = fragment.Hash,
            CreatedAt = now,
            LastSeenAt = now
        };

    /// <summary>记下这次扫描：时间、计数、每个文件的游标。完整扫描才发现的「文件不在了」才标，没读到的部分不算。</summary>
    private async Task<(MemorySyncCountsDto Sync, IReadOnlyList<string> Warnings)> RecordScanAsync(
        MemorySource source,
        MemorySourceScan scan,
        Counts counts,
        string action,
        string? by,
        CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var complete = scan.Complete && counts.Failed == 0;
        var summary = new MemorySyncCountsDto(
            counts.Added, counts.Changed, counts.Unchanged, counts.Duplicate, counts.Skipped, counts.Failed, counts.Scanned, complete);

        source.LastSyncAt = now;
        source.UpdatedAt = now;
        if (scan.Complete)
        {
            source.LastSuccessAt = now;
        }

        source.LastSyncSummary = JsonSerializer.Serialize(
            new MemorySyncRecordDto(action, string.IsNullOrWhiteSpace(by) ? null : by.Trim(), now, summary, scan.Warnings.Count),
            GuanfuJson.Options);

        var known = await db.MemorySourceFiles.Where(file => file.SourceId == source.Id).ToListAsync(cancellationToken);
        if (scan.Complete)
        {
            var seen = scan.Files.Select(file => file.RelativePath).ToHashSet(StringComparer.Ordinal);
            foreach (var file in known.Where(file => !seen.Contains(file.RelativePath)))
            {
                file.Missing = true;
                file.LastSeenAt = now;
            }
        }

        foreach (var scanned in scan.Files)
        {
            var row = known.FirstOrDefault(file => file.RelativePath == scanned.RelativePath);
            if (row is null)
            {
                row = new MemorySourceFile { SourceId = source.Id, RelativePath = scanned.RelativePath };
                db.MemorySourceFiles.Add(row);
                known.Add(row);
            }

            row.ContentHash = scanned.ContentHash;
            row.Size = scanned.Size;
            row.FileTime = scanned.LastWriteTime;
            row.Missing = false;
            row.Error = null;
            row.LastSeenAt = now;
        }

        return (summary, scan.Warnings);
    }

    // ------------------------------------------------------------------
    // 管理与读
    // ------------------------------------------------------------------

    public async Task<MemorySourceDto> SetAutoSyncAsync(Guid sourceId, bool enabled, string? who = null, CancellationToken cancellationToken = default)
    {
        Human(who);
        var source = await RequireSourceAsync(sourceId, cancellationToken);
        source.AutoSync = enabled;
        source.UpdatedAt = clock.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        return await ToDtoAsync(source, Evaluate(source), cancellationToken);
    }

    public async Task<MemorySourceDto> SetPausedAsync(Guid sourceId, bool paused, string? who = null, CancellationToken cancellationToken = default)
    {
        Human(who);
        var source = await RequireSourceAsync(sourceId, cancellationToken);
        source.Paused = paused;
        source.UpdatedAt = clock.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        return await ToDtoAsync(source, Evaluate(source), cancellationToken);
    }

    /// <summary>
    /// 移除来源：授权与扫描游标一起撤掉，收录过的条目与出处都留着 —— 出处换机后也看得到。
    /// </summary>
    public async Task RemoveAsync(Guid sourceId, string? who = null, CancellationToken cancellationToken = default)
    {
        Human(who);
        var source = await RequireSourceAsync(sourceId, cancellationToken);
        await db.MemorySourceLinks
            .Where(link => link.SourceId == sourceId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(link => link.SourceId, (Guid?)null), cancellationToken);
        db.MemorySources.Remove(source);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<MemorySourceDto>> ListAsync(Guid projectId, CancellationToken cancellationToken = default)
    {
        var sources = await db.MemorySources.AsNoTracking()
            .Where(source => source.ProjectId == projectId)
            .OrderByDescending(source => source.CreatedAt)
            .ToListAsync(cancellationToken);
        var result = new List<MemorySourceDto>(sources.Count);
        foreach (var source in sources)
        {
            result.Add(await ToDtoAsync(source, Evaluate(source), cancellationToken));
        }

        return result;
    }

    public async Task<MemorySourceDto> GetAsync(Guid sourceId, CancellationToken cancellationToken = default)
    {
        var source = await db.MemorySources.AsNoTracking().SingleOrDefaultAsync(item => item.Id == sourceId, cancellationToken)
            ?? throw new NotFoundException("记忆来源", sourceId);
        return await ToDtoAsync(source, Evaluate(source), cancellationToken);
    }

    /// <summary>这个来源属于哪个项目 —— 工具层先拿它去对账会话与凭证的项目范围。</summary>
    public async Task<Guid> ProjectOfAsync(Guid sourceId, CancellationToken cancellationToken = default) =>
        await db.MemorySources.AsNoTracking().Where(source => source.Id == sourceId).Select(source => source.ProjectId)
            .SingleOrDefaultAsync(cancellationToken);

    /// <summary>
    /// 来源现在能不能读。先看人停没停，再看目录在不在、还是不是确认时那个位置，最后核签名。
    /// 每次读文件之前都要过这一道 —— 换机之后签名对不上，哪怕两台机器的路径字符串一模一样。
    /// </summary>
    private (MemorySourceState State, string? Hint) Evaluate(MemorySource source)
    {
        if (source.Paused)
        {
            return (MemorySourceState.Paused, "这个来源被停用了：不参与同步，收录过的记忆照常可读。");
        }

        var rootKey = files.ResolveDirectory(source.RootPath);
        if (rootKey is null)
        {
            return (MemorySourceState.Unavailable,
                $"目录不在了或读不了：{source.RootPath}。收录过的记忆照常可读；目录回来后不用重新确认。" +
                "目录搬走了的话，预览它现在的位置再「确认读这个目录」。");
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(PathBoundary.Normalize(rootKey), PathBoundary.Normalize(source.RootKey), comparison))
        {
            return (MemorySourceState.NeedsReauth, "目录换了位置，或者根目录被软链重新指向了：需要重新确认，请重新预览。");
        }

        if (!string.Equals(
                authorization.Sign(source.ProjectId, source.Id, FingerprintOf(source.Tool, source.RootKey, source.Scope)),
                source.Authorization, StringComparison.OrdinalIgnoreCase))
        {
            return (MemorySourceState.NeedsReauth, "这台机器上还没确认过这个来源（换机、重置过人工凭证、或读取范围变了）：需要重新确认，请重新预览。");
        }

        return (MemorySourceState.Ready, null);
    }

    private async Task<MemorySource> RequireSourceAsync(Guid sourceId, CancellationToken cancellationToken) =>
        await db.MemorySources.SingleOrDefaultAsync(item => item.Id == sourceId, cancellationToken)
        ?? throw new NotFoundException("记忆来源", sourceId);

    private async Task<Project> RequireProjectAsync(Guid projectId, CancellationToken cancellationToken) =>
        await db.Projects.AsNoTracking().FirstOrDefaultAsync(project => project.Id == projectId, cancellationToken)
        ?? throw new NotFoundException("项目", projectId);

    private async Task RequireOpenProjectAsync(Guid projectId, CancellationToken cancellationToken)
    {
        var project = await RequireProjectAsync(projectId, cancellationToken);
        if (project.IsArchived)
        {
            throw new GuanfuException("这个项目已归档：记忆照常读得到，但不再往里收。要收录请先恢复项目。");
        }
    }

    /// <summary>
    /// 来源目录：`~/…` 是人习惯的写法，展开成这台机器上的用户目录（Claude / Codex 的记忆默认都在那底下）。
    /// 返回的是展开之后的完整路径 —— 显示给人看的、记在来源上的都得是它；照原样再取一次完整路径的话，
    /// `~` 会被当成工作目录底下的一个普通目录名。
    /// </summary>
    private (string Path, string Key) ResolveRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new GuanfuException("要给来源目录的路径。");
        }

        if (path.StartsWith("~/", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            path = Path.Combine(home, path[2..]);
        }

        if (!Path.IsPathFullyQualified(path))
        {
            throw new GuanfuException($"要给绝对路径，收到的是「{path}」—— 相对路径会按服务端的工作目录解析，那是另一个地方。");
        }

        return (Path.GetFullPath(path), files.ResolveDirectory(path) ?? throw new GuanfuException($"目录不存在或读不了：{path}"));
    }

    private string Human(string? who)
    {
        if (member?.Current is { IsAdmin: false })
        {
            throw new GuanfuException("只有管理员可以配置记忆来源。");
        }

        if (!string.IsNullOrWhiteSpace(who))
        {
            return who.Trim();
        }

        var current = member?.Current;
        return current is null ? "human" : string.IsNullOrWhiteSpace(current.DisplayName) ? current.UserName : current.DisplayName;
    }

    private async Task<MemorySourceDto> ToDtoAsync(MemorySource source, (MemorySourceState State, string? Hint) state, CancellationToken cancellationToken)
    {
        var entries = await db.MemorySourceLinks.AsNoTracking()
            .CountAsync(link => link.SourceId == source.Id && link.EntryId != null, cancellationToken);
        var missing = await db.MemorySourceFiles.AsNoTracking()
            .CountAsync(file => file.SourceId == source.Id && file.Missing, cancellationToken);
        return new MemorySourceDto(
            source.Id,
            source.ProjectId,
            source.Tool.ToString(),
            UiText.MemorySourceToolLabel(source.Tool),
            source.RootPath,
            source.Scope.ToString(),
            UiText.MemoryScopeLabel(source.Scope),
            state.State.ToString(),
            UiText.MemorySourceStateLabel(state.State),
            state.Hint,
            source.AutoSync,
            source.Paused,
            source.AuthorizedAt,
            source.AuthorizedBy,
            source.LastSyncAt,
            source.LastSuccessAt,
            string.IsNullOrWhiteSpace(source.LastSyncSummary)
                ? null
                : JsonSerializer.Deserialize<MemorySyncRecordDto>(source.LastSyncSummary, GuanfuJson.Options),
            entries,
            missing);
    }

    private static string KeyPartOf(string key)
    {
        var hash = key.IndexOf('#');
        return hash < 0 ? key : key[(hash + 1)..];
    }

    private static string NormalizeKey(string key)
    {
        var hash = key.IndexOf('#');
        return hash < 0 ? key : $"{key[..(hash + 1)]}{MemorySourceReader.Clip(key[(hash + 1)..], KeyPartMaxLength)}";
    }

    /// <summary>
    /// `~/…` 展开成本机的用户目录。只认绝对路径：类 Unix 的以 / 开头，Windows 的带盘符；
    /// 别的写法认不出就返回 null。
    /// </summary>
    private static string? ExpandHome(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (!path.StartsWith("~/", StringComparison.Ordinal))
        {
            return path[0] == '/' || path.Length > 2 && char.IsAsciiLetter(path[0]) && path[1] == ':' ? path : null;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return home.Length == 0 ? null : Path.Combine(home, path[2..]);
    }

    /// <summary>落在哪个（些）项目绑定的仓库里：同一个目录绑了几个项目时全部返回，取最具体的那个目录。</summary>
    private static List<ProjectBinding>? Hits(IReadOnlyList<ProjectBinding> bindings, string candidate) =>
        bindings.Where(binding => binding.RepoRoot is not null && LiterallyInside(binding.RepoRoot, candidate))
            .GroupBy(binding => binding.RepoRoot!, StringComparer.Ordinal)
            .OrderByDescending(group => group.Key.Length)
            .FirstOrDefault()?.ToList();

    /// <summary>字面上的包含关系（不碰文件系统）：归属证据可能是早就不在的旧路径，解析软链会失败。</summary>
    private static bool LiterallyInside(string root, string candidate)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(root, candidate, comparison)
               || candidate.StartsWith(root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar, comparison);
    }
}
