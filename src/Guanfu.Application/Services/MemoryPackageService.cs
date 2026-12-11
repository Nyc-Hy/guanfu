using System.Security.Cryptography;
using System.Text;
using Guanfu.Application.Contracts;
using Guanfu.Domain;
using Microsoft.EntityFrameworkCore;

namespace Guanfu.Application.Services;

/// <summary>
/// 单项目记忆包：把一个项目里确认过的记忆及其关系导成一个包，在另一台机器的观复里合进项目。
/// 两台都有数据的机器各干各的，用它搬家；整库适合整机搬（那是工作区搬迁的事）。
///
/// 包里只有记忆：条目、版本、逻辑出处、替代关系。本机路径与授权、凭证、别的项目、读取明细都不进包 ——
/// 导入之后读得到，来源配置默认是未授权的。
///
/// 合并的三条底线：
/// - **不重复**：稳定标识 + 版本标识去重，批次标识是算出来的，重试、重导拿回同一份结果；
/// - **不盖人的决定**：同一条两边各改过就是分叉，由人选；本项目已收起的不被旧包复活；
/// - **不成半成品**：先校验再单事务合并，中途失败目标维持导入前的样子。
/// </summary>
public sealed class MemoryPackageService(IAppDbContext db, IClock clock, ICurrentMemberScope? member = null)
{
    /// <summary>合进来的出处没有本机根目录：绑定键留空，等人在本机确认了来源再对上。</summary>
    private const string ImportedRootKey = "";

    private const int BatchListLimit = 50;

    private sealed record LocalVersionInfo(
        Guid Id, Guid EntryId, Guid? ParentVersionId, Guid? OtherParentVersionId, int Number, string ContentHash,
        string Title, string? Summary, MemoryKind Kind, string? Scope, string? SourceExcerpt);

    private sealed record PlanItem(
        MemoryPackageEntryDto Source,
        MemoryEntry? Local,
        string Action,
        string? Note,
        IReadOnlyList<MemoryPackageVersionDto> Newer,
        bool TaskFound,
        IReadOnlyDictionary<Guid, Guid>? ExistingVersions = null,
        Guid? PackageBase = null);

    private sealed record Plan(
        IReadOnlyList<PlanItem> Items,
        IReadOnlyList<string> Warnings,
        string Fingerprint,
        IReadOnlyDictionary<Guid, int> LocalNumbers);

    // ------------------------------------------------------------------
    // 导出
    // ------------------------------------------------------------------

    /// <summary>
    /// 导出这个项目确认过的记忆（使用中、已收起、已取代都带 —— 旧条目到了目标机不能重新生效）。
    /// 待确认的不进包：那还没算这个项目的结论。
    /// </summary>
    public async Task<(byte[] Package, string FileName)> ExportAsync(
        Guid projectId,
        IReadOnlyCollection<Guid>? entryIds = null,
        string? who = null,
        CancellationToken cancellationToken = default)
    {
        _ = Human(who);
        var project = await db.Projects.AsNoTracking()
            .Select(p => new { p.Id, p.Name })
            .SingleOrDefaultAsync(p => p.Id == projectId, cancellationToken)
            ?? throw new NotFoundException("项目", projectId);

        var query = db.MemoryEntries.AsNoTracking()
            .Where(e => e.ProjectId == projectId && e.Status != MemoryStatus.Pending);
        if (entryIds is { Count: > 0 })
        {
            var wanted = entryIds.Distinct().ToList();
            query = query.Where(e => wanted.Contains(e.Id));
        }

        var entries = await query.OrderBy(e => e.Id).ToListAsync(cancellationToken);
        if (entryIds is { Count: > 0 } && entries.Count != entryIds.Distinct().Count())
        {
            throw new GuanfuException("要导的条目里有不在这个项目里的，或者还是待确认的。");
        }

        if (entries.Count == 0)
        {
            throw new GuanfuException("这个项目还没有可导出的记忆：待确认的不进包，先去「记忆 → 待确认」裁决。");
        }

        // 版本、出处、映射按条目分批在库里筛：整份取出来再在内存里筛，内存占用就是全项目的正文体积，
        // 与这次实际导多少条无关。条目多了 IN 列表会超出 SQLite 的参数上限，所以分批。
        var ids = entries.Select(e => e.Id).ToHashSet();
        var versions = new List<MemoryVersion>();
        var links = new List<MemorySourceLink>();
        foreach (var chunk in entries.Select(entry => entry.Id).Chunk(400))
        {
            var chunkIds = chunk.ToList();
            versions.AddRange(await db.MemoryVersions.AsNoTracking()
                .Where(v => chunkIds.Contains(v.EntryId))
                .ToListAsync(cancellationToken));
            links.AddRange(await db.MemorySourceLinks.AsNoTracking()
                .Where(link => link.ProjectId == projectId && link.EntryId != null && chunkIds.Contains(link.EntryId!.Value))
                .ToListAsync(cancellationToken));
        }

        var maps = await db.MemoryImportMaps.AsNoTracking()
            .Where(map => map.ProjectId == projectId)
            .ToListAsync(cancellationToken);
        var aliases = maps.Where(map => ids.Contains(map.LocalId)).ToList();
        var versionIds = versions.Select(version => version.Id).ToHashSet();
        var versionAliases = maps.Where(map => versionIds.Contains(map.LocalId)).ToList();

        var taskIds = entries.Where(e => e.RelatedTaskId is { } related && related != Guid.Empty)
            .Select(e => e.RelatedTaskId!.Value).Distinct().ToList();
        var tasks = new Dictionary<Guid, (string? Key, string Title)>();
        foreach (var chunk in taskIds.Chunk(400))
        {
            var chunkIds = chunk.ToList();
            var rows = await db.Tasks.AsNoTracking()
                .Where(t => chunkIds.Contains(t.Id))
                .Select(t => new { t.Id, t.Key, t.Title })
                .ToListAsync(cancellationToken);
            foreach (var row in rows)
            {
                tasks[row.Id] = (row.Key, row.Title);
            }
        }

        var now = clock.UtcNow;
        var document = new MemoryPackageDocumentDto(
            new MemoryPackageManifestDto(
                MemoryPackageFormat.Format, MemoryPackageFormat.CurrentVersion, now, projectId,
                string.IsNullOrWhiteSpace(project.Name) ? "未命名项目" : project.Name, MemoryPackageFormat.ContentName, string.Empty),
            entries.Select(entry =>
            {
                var task = entry.RelatedTaskId is { } related && tasks.TryGetValue(related, out var found) ? found : ((string?)null, string.Empty);
                return new MemoryPackageEntryDto(
                    entry.Id,
                    entry.Title,
                    entry.Summary,
                    entry.Kind.ToString(),
                    entry.Scope,
                    entry.Status.ToString(),
                    entry.SupersededById,
                    entry.Pinned,
                    entry.Origin,
                    entry.OriginAuthor,
                    entry.Author,
                    entry.ConfirmedBy,
                    entry.CreatedAt,
                    entry.UpdatedAt,
                    entry.CurrentVersionId,
                    entry.RelatedTaskId,
                    task.Item1,
                    task.Item1 is null ? null : task.Item2,
                    links.Where(link => link.EntryId == entry.Id)
                        .OrderByDescending(link => link.SourceId.HasValue)
                        .ThenByDescending(link => link.LastSeenAt)
                        .Select(link => new MemoryPackageLinkDto(link.Tool.ToString(), link.RelativePath, MemorySourceReader.PortableFragment(link.Fragment), link.CapturedHash))
                        .DistinctBy(link => (link.Tool, link.RelativePath, link.Fragment)).ToList(),
                    aliases.Where(map => map.LocalId == entry.Id)
                        .Select(map => new MemoryPackageAliasDto(map.SourceLineage, map.SourceId)).ToList(),
                    versions.Where(version => version.EntryId == entry.Id).OrderBy(version => version.Number)
                        .Select(version => new MemoryPackageVersionDto(
                            version.Id, version.Number, version.ParentVersionId, version.Title, version.Summary, version.Body,
                            version.Kind.ToString(), version.Scope, version.Status.ToString(), version.SupersededById, version.Pinned,
                            version.SourceExcerpt, version.Author, version.ConfirmedBy, version.SourceTime, version.CreatedAt,
                            version.ContentHash, version.Note,
                            versionAliases.Where(map => map.LocalId == version.Id)
                                .Select(map => new MemoryPackageAliasDto(map.SourceLineage, map.SourceId)).ToList(),
                            version.OtherParentVersionId)).ToList());
            }).ToList());

        // 读端怎么拒，导出端就先怎么查：别让人下到一个自己都装不回去的包
        MemoryPackageFormat.CheckLimits(
            document.Entries, "要导出的记忆里", "：请分批导出（界面上可以只选一部分条目），或者先修订超长的那几条。");

        var package = MemoryPackageFormat.Build(document);
        if (package.Length > MemoryPackageFormat.MaxPackageBytes)
        {
            throw new GuanfuException(
                $"导出的记忆包超过 {MemoryPackageFormat.MaxPackageBytes / 1024 / 1024} MB（读端不收这么大的包）：请分批导出。");
        }

        return (package, MemoryPackageFormat.FileName(document.Manifest.ProjectName, now));
    }

    // ------------------------------------------------------------------
    // 预览
    // ------------------------------------------------------------------

    /// <summary>
    /// 这个包合进本项目会怎样：新增、可快进、分叉（要人选）、不动。
    /// 只是看，一样都不写；名字与标识只拿来对账，不替人决定归属 —— 选哪个项目合由人定。
    /// </summary>
    public async Task<MemoryImportPreviewDto> PreviewAsync(
        Guid projectId, byte[] package, CancellationToken cancellationToken = default)
    {
        _ = Human(null);
        _ = await RequireProjectAsync(projectId, cancellationToken);
        var document = MemoryPackageFormat.Read(package);
        var packageHash = MemoryPackageFormat.HashOf(package);
        var plan = await PlanAsync(projectId, document, packageHash, cancellationToken);

        return new MemoryImportPreviewDto(
            packageHash,
            document.Manifest.Lineage,
            document.Manifest.ProjectName,
            document.Manifest.ExportedAt,
            document.Manifest.Lineage == projectId,
            plan.Items.Select(item => new MemoryImportItemDto(
                item.Source.Id,
                item.Source.Title,
                UiText.MemoryStatusLabel(item.Source.Status),
                CurrentOf(item.Source).Number,
                item.Action,
                item.Note ?? UiText.MemoryImportActionLabel(item.Action),
                item.Local?.Id,
                item.Local?.Title,
                item.Local is null ? null : UiText.MemoryStatusLabel(item.Local.Status),
                item.Local is null ? 0 : plan.LocalNumbers.GetValueOrDefault(item.Local.Id),
                item.Source.Scope,
                item.Local?.Scope,
                item.Action == MemoryImportActions.Exists ? null : CurrentOf(item.Source).Body,
                item.Local?.Body,
                item.Source.RelatedTaskKey,
                item.Source.RelatedTaskTitle,
                item.TaskFound)).ToList(),
            plan.Items.Count(item => item.Action == MemoryImportActions.Add),
            plan.Items.Count(item => item.Action == MemoryImportActions.FastForward),
            plan.Items.Count(item => item.Action == MemoryImportActions.Conflict),
            plan.Items.Count(item => item.Action == MemoryImportActions.Exists),
            plan.Warnings,
            plan.Fingerprint);
    }

    // ------------------------------------------------------------------
    // 合并
    // ------------------------------------------------------------------

    /// <summary>
    /// 合并。预览之后本项目变了就拒（带着预览给的指纹来）；同一个包、同一份选择重试拿回原结果。
    /// <paramref name="choices"/>：分叉的那些选哪一边（local / package），以及这一次先不合的（skip）。
    /// </summary>
    public async Task<MemoryImportResultDto> ImportAsync(
        Guid projectId,
        byte[] package,
        string? fingerprint,
        IReadOnlyDictionary<Guid, string>? choices = null,
        string? who = null,
        CancellationToken cancellationToken = default)
    {
        var actor = Human(who);
        await RequireOpenProjectAsync(projectId, cancellationToken);
        using var gate = await MemoryImportLock.AcquireAsync(projectId, cancellationToken);
        var document = MemoryPackageFormat.Read(package);
        var packageHash = MemoryPackageFormat.HashOf(package);

        var batchId = BatchIdOf(
            packageHash, projectId, ResolveChoices(await PlanAsync(projectId, document, packageHash, cancellationToken), choices));

        await using var transaction = await db.BeginWriteTransactionAsync(cancellationToken);
        var stored = await db.MemoryImportBatches.AsNoTracking()
            .SingleOrDefaultAsync(batch => batch.Id == batchId, cancellationToken);
        if (stored is not null)
        {
            return ToResult(stored) with { Repeated = true };
        }

        // 事务里重新算一遍：预览所依据的东西对不上就让人重新预览，不拿旧预览硬合
        var plan = await PlanAsync(projectId, document, packageHash, cancellationToken);
        if (string.IsNullOrWhiteSpace(fingerprint) ||
            !string.Equals(plan.Fingerprint, fingerprint.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new GuanfuException("预览之后本项目变了，或者这不是这个包的预览：请重新预览再合并。");
        }

        var resolved = ResolveChoices(plan, choices);
        var working = plan.Items
            .Where(item => resolved[item.Source.Id] != MemoryImportChoices.Skip)
            .Where(item => item.Action != MemoryImportActions.Exists
                           && !(item.Action == MemoryImportActions.Conflict && resolved[item.Source.Id] == MemoryImportChoices.KeepLocal))
            .ToList();

        var now = clock.UtcNow;
        var warnings = new List<string>(plan.Warnings);
        var changes = new List<MemoryImportChangeDto>();

        // 标识：包里的标识碰到本机别的对象时另分配，不覆盖碰撞的那个
        var addIds = working.Where(item => item.Action == MemoryImportActions.Add).Select(item => item.Source.Id).ToList();
        var taken = await EntriesTakenElsewhereAsync(projectId, addIds, cancellationToken);
        var localOf = new Dictionary<Guid, Guid>();
        foreach (var item in working)
        {
            localOf[item.Source.Id] = item.Local?.Id ?? (taken.Contains(item.Source.Id) ? Guid.NewGuid() : item.Source.Id);
        }

        var localIds = working.Where(item => item.Local is not null).Select(item => item.Local!.Id).Distinct().ToList();
        var tracked = localIds.Count == 0
            ? new Dictionary<Guid, MemoryEntry>()
            : await db.MemoryEntries.Where(entry => localIds.Contains(entry.Id)).ToDictionaryAsync(entry => entry.Id, cancellationToken);
        var packageVersionIds = working.SelectMany(item => item.Source.Versions).Select(version => version.Id).Distinct().ToList();
        var versionOwners = await VersionOwnersAsync(packageVersionIds, cancellationToken);

        var existingLinks = await db.MemorySourceLinks
            .Where(link => link.ProjectId == projectId && link.RootKey == ImportedRootKey)
            .ToListAsync(cancellationToken);
        var linksByLocation = existingLinks.ToDictionary(link => (link.Tool, link.RelativePath, link.Fragment));

        // 这次新建的条目：保存之前库里查不到，只能从这里拿
        var added = new Dictionary<Guid, MemoryEntry>();
        var versionIds = working.Where(item => item.ExistingVersions is not null)
            .SelectMany(item => item.ExistingVersions!).ToDictionary(pair => pair.Key, pair => pair.Value);
        // 这次每一条最后落下的那一版：接替代关系时把版本快照也跟上（撤销按版本快照退回）
        var lastVersion = new Dictionary<Guid, MemoryVersion>();
        // 各条目现在的最大版本号：一次查完，别在写事务里一条一条问
        var maxNumbers = new Dictionary<Guid, int>();
        foreach (var chunk in localIds.Chunk(400))
        {
            var chunkIds = chunk.ToList();
            foreach (var row in await db.MemoryVersions.AsNoTracking()
                         .Where(version => chunkIds.Contains(version.EntryId))
                         .GroupBy(version => version.EntryId)
                         .Select(group => new { EntryId = group.Key, Max = (int?)group.Max(version => version.Number) })
                         .ToListAsync(cancellationToken))
            {
                maxNumbers[row.EntryId] = row.Max ?? 0;
            }
        }
        Guid LocalVersionId(Guid packageId, Guid owner)
        {
            if (versionIds.TryGetValue(packageId, out var mapped))
            {
                return mapped;
            }

            Guid id;
            if (versionOwners.TryGetValue(packageId, out var holder)
                     && (holder.ProjectId != projectId || holder.EntryId != owner))
            {
                // 标识挂在别的条目上（别的项目里那条即使标识一样也是另一条）：另分配，不覆盖碰撞的那个
                id = Guid.NewGuid();
            }
            else
            {
                id = packageId;
            }

            versionIds[packageId] = id;
            return id;
        }

        MemoryVersion CopyVersion(MemoryPackageVersionDto version, Guid entryId, int number) => new()
        {
            Id = LocalVersionId(version.Id, entryId),
            EntryId = entryId,
            ProjectId = projectId,
            Number = number,
            ParentVersionId = version.ParentVersionId is { } parent ? LocalVersionId(parent, entryId) : null,
            OtherParentVersionId = version.OtherParentVersionId is { } other ? LocalVersionId(other, entryId) : null,
            Title = version.Title,
            Summary = version.Summary,
            Body = version.Body,
            Kind = ParseKind(version.Kind),
            Scope = version.Scope,
            Status = Enum.Parse<MemoryStatus>(version.Status, true),
            Pinned = version.Pinned,
            SourceExcerpt = version.SourceExcerpt,
            Author = version.Author,
            ConfirmedBy = version.ConfirmedBy,
            SourceTime = version.SourceTime,
            CreatedAt = version.CreatedAt,
            ContentHash = version.ContentHash,
            Note = version.Note
        };

        foreach (var item in working)
        {
            var source = item.Source;
            var current = CurrentOf(source);
            var entryId = localOf[source.Id];
            switch (item.Action)
            {
                case MemoryImportActions.Add:
                {
                    var provenance = source.RelatedTaskKey is null
                        ? $"从记忆包「{document.Manifest.ProjectName}」合入"
                        : $"从记忆包「{document.Manifest.ProjectName}」合入（来源任务 {source.RelatedTaskKey}{(string.IsNullOrWhiteSpace(source.RelatedTaskTitle) ? "" : $" {source.RelatedTaskTitle}")}）";
                    var entry = new MemoryEntry
                    {
                        Id = entryId,
                        ProjectId = projectId,
                        Title = current.Title,
                        Summary = current.Summary,
                        Body = current.Body,
                        Kind = ParseKind(current.Kind),
                        Scope = current.Scope,
                        Status = ParseStatus(source.Status),
                        Pinned = source.Pinned,
                        // 任务不随包走：本项目里恰好有同一个标识的活才算它的，不然只留来源说明
                        RelatedTaskId = item.TaskFound ? source.RelatedTaskId : null,
                        Origin = string.IsNullOrEmpty(source.Origin) ? MemoryRules.HumanOrigin : source.Origin,
                        OriginAuthor = string.IsNullOrEmpty(source.OriginAuthor) ? source.Author : source.OriginAuthor,
                        Author = source.Author,
                        ConfirmedBy = source.ConfirmedBy,
                        CreatedAt = source.CreatedAt,
                        UpdatedAt = now,
                        CurrentVersionId = Guid.Empty
                    };
                    var localVersions = new List<MemoryVersion>();
                    foreach (var version in source.Versions.OrderBy(version => version.Number))
                    {
                        var copy = CopyVersion(version, entryId, version.Number);
                        if (version.Number == 1)
                        {
                            copy.Note = Join(version.Note, provenance);
                        }
                        localVersions.Add(copy);
                    }

                    // 版本标识被别的条目占着时当前版的标识也换了：以映射后的为准。
                    // 按版本标识认，不按版本号 —— 版本号重复的包已经在格式校验里整包拒收了，这里不再赌。
                    var currentLocalId = LocalVersionId(current.Id, entryId);
                    entry.CurrentVersionId = currentLocalId;
                    lastVersion[entryId] = localVersions.Single(version => version.Id == currentLocalId);
                    db.MemoryEntries.Add(entry);
                    added[entryId] = entry;
                    db.MemoryVersions.AddRange(localVersions);
                    changes.Add(new MemoryImportChangeDto(entryId, entry.Title, MemoryImportActions.Add, null, entry.CurrentVersionId));
                    break;
                }

                case MemoryImportActions.FastForward:
                case MemoryImportActions.Conflict:
                {
                    var entry = tracked[item.Local!.Id];
                    var previous = entry.CurrentVersionId;
                    var next = maxNumbers.GetValueOrDefault(entry.Id) + 1;
                    var keepRetired = entry.Status is MemoryStatus.Retired or MemoryStatus.Superseded;
                    var packageStatus = ParseStatus(source.Status);

                    // 两个父版本都要能在这个条目里读到。先收全包里还缺的快照，保留原作者、时间和理由。
                    var forwardIds = item.Newer.Select(version => version.Id).ToHashSet();
                    foreach (var version in source.Versions.OrderBy(version => version.Number))
                    {
                        if (item.ExistingVersions!.ContainsKey(version.Id))
                        {
                            continue;
                        }

                        var copy = CopyVersion(version, entry.Id, next++);
                        if (forwardIds.Contains(version.Id))
                        {
                            // 本地在共同版本之后可能收起或恢复过。把接到共同版本的那条边接回本地历史。
                            if (version.ParentVersionId == item.PackageBase)
                            {
                                copy.ParentVersionId = previous;
                            }
                            else if (version.OtherParentVersionId == item.PackageBase)
                            {
                                copy.OtherParentVersionId = previous;
                            }
                            copy.Status = keepRetired ? entry.Status : copy.Status;
                            copy.Pinned = entry.Pinned;
                        }
                        db.MemoryVersions.Add(copy);
                        if (version.Id == current.Id)
                        {
                            lastVersion[entry.Id] = copy;
                        }
                    }

                    var packageHead = LocalVersionId(current.Id, entry.Id);
                    if (item.Action == MemoryImportActions.FastForward)
                    {
                        entry.CurrentVersionId = packageHead;
                    }
                    else
                    {
                        var merge = CopyVersion(current, entry.Id, next);
                        merge.Id = Guid.NewGuid();
                        merge.ParentVersionId = previous;
                        merge.OtherParentVersionId = packageHead;
                        merge.Status = keepRetired ? entry.Status : packageStatus;
                        merge.Pinned = entry.Pinned;
                        merge.CreatedAt = now;
                        merge.Note = $"合并分叉：两边各改过，人选取了记忆包「{document.Manifest.ProjectName}」的第 {current.Number} 版";
                        db.MemoryVersions.Add(merge);
                        entry.CurrentVersionId = merge.Id;
                        lastVersion[entry.Id] = merge;
                    }

                    entry.Title = current.Title;
                    entry.Summary = current.Summary;
                    entry.Body = current.Body;
                    entry.Kind = ParseKind(current.Kind);
                    entry.Scope = current.Scope;
                    // 本项目已收起 / 已取代的不被旧包复活：内容跟上了，状态照旧
                    entry.Status = keepRetired ? entry.Status : packageStatus;
                    entry.Author = current.Author;
                    entry.ConfirmedBy = current.ConfirmedBy;
                    entry.UpdatedAt = now;
                    changes.Add(new MemoryImportChangeDto(entry.Id, entry.Title,
                        item.Action == MemoryImportActions.FastForward ? MemoryImportActions.FastForward : MemoryImportChoices.TakePackage,
                        previous, entry.CurrentVersionId));
                    break;
                }
            }
            MergeLinks(projectId, entryId, source, linksByLocation);
        }

        // 替代关系：两边都在本项目里才接得上（取代它的那条本来就有的也算），接不上留作说明；接上去不能成环。
        // 新合进来的条目这时还没落库：查它们只能查内存里的那一份。
        var resolveLocal = new Dictionary<Guid, Guid>();
        foreach (var item in plan.Items.Where(item => item.Local is not null))
        {
            resolveLocal[item.Source.Id] = item.Local!.Id;
        }

        foreach (var (sourceId, localId) in localOf)
        {
            resolveLocal[sourceId] = localId;
        }

        // 这次每一条最后是什么状态（上面的循环已经落定）：接替代关系只对「已取代」的条目有意义 ——
        // 状态不是已取代却挂着取代者，界面上说不通；本项目已收起 / 已取代的状态照旧时也不改。
        var finalStatus = new Dictionary<Guid, MemoryStatus>();
        foreach (var item in working)
        {
            var localId = localOf[item.Source.Id];
            var entry = added.TryGetValue(localId, out var created) ? created : tracked[item.Local!.Id];
            finalStatus[localId] = entry.Status;
        }

        // 不只是这次新合进来的条目：已经存在的条目被包里的另一条取代，也要接上关系 ——
        // 只接新增的话，导入后它状态是「已取代」却指不到取代它的那条。
        var planned = new Dictionary<Guid, Guid>();
        foreach (var item in working)
        {
            if (item.Source.SupersededById is not { } by)
            {
                continue;
            }

            var localId = localOf[item.Source.Id];
            if (by == item.Source.Id || !resolveLocal.TryGetValue(by, out var superseder) || superseder == localId)
            {
                warnings.Add($"「{item.Source.Title}」被另一条取代，但那一条不在包里（或者这次没合进来）：替代关系没接上。");
                continue;
            }

            if (finalStatus.GetValueOrDefault(localId) != MemoryStatus.Superseded)
            {
                warnings.Add($"「{item.Source.Title}」在包里已被另一条取代，但本项目这一条最后不是「已取代」，状态照旧：替代关系没接上。");
                continue;
            }

            planned[localId] = superseder;
        }

        var involved = planned.Keys.Concat(planned.Values).Distinct().ToList();
        var existing = new Dictionary<Guid, Guid?>();
        foreach (var chunk in involved.Chunk(400))
        {
            var chunkIds = chunk.ToList();
            foreach (var row in await db.MemoryEntries.AsNoTracking()
                         .Where(entry => chunkIds.Contains(entry.Id))
                         .Select(entry => new { entry.Id, entry.SupersededById }).ToListAsync(cancellationToken))
            {
                existing[row.Id] = row.SupersededById;
            }
        }

        // 环要连着打算接的一起看：包自己就绕成圈的话，一条一条接是发现不了的
        Guid? SupersededBy(Guid id) => planned.TryGetValue(id, out var by) ? by : existing.GetValueOrDefault(id);
        foreach (var (entryId, superseder) in planned)
        {
            if (Reaches(superseder, entryId, SupersededBy))
            {
                warnings.Add("有两条记忆互相取代（替代关系绕成了圈），这两条的替代关系没接。");
                continue;
            }

            // 新合进来的条目这时还没落库：查它们只能查内存里的那一份；已经存在的就在 tracked 里，别再查一次库
            MemoryEntry entry;
            if (added.TryGetValue(entryId, out var created))
            {
                entry = created;
            }
            else if (tracked.TryGetValue(entryId, out var trackedEntry))
            {
                entry = trackedEntry;
            }
            else
            {
                entry = await db.MemoryEntries.SingleAsync(e => e.Id == entryId, cancellationToken);
            }

            entry.SupersededById = superseder;
            // 版本快照跟着条目走：撤销按「导入前那一版」的快照退回，导入后这一版的快照也得是接上之后的样子
            if (lastVersion.TryGetValue(entryId, out var version))
            {
                version.SupersededById = superseder;
            }
        }

        // 映射：不同谱系第一次合入时建立，之后重导沿用；包里带来的别名一并记上（它自己也是从别处合来的）
        var lineage = document.Manifest.Lineage;
        var known = await db.MemoryImportMaps
            .Where(map => map.ProjectId == projectId).Select(map => new { map.SourceLineage, map.SourceId }).ToListAsync(cancellationToken);
        var knownKeys = known.Select(map => (map.SourceLineage, map.SourceId)).ToHashSet();
        foreach (var item in working)
        {
            var localId = localOf[item.Source.Id];
            foreach (var (aliasLineage, aliasId) in Identities(item.Source.Id, item.Source.Aliases, lineage))
            {
                if (aliasLineage == projectId && aliasId == localId)
                {
                    continue;
                }

                if (knownKeys.Add((aliasLineage, aliasId)))
                {
                    db.MemoryImportMaps.Add(new MemoryImportMap
                    {
                        ProjectId = projectId, SourceLineage = aliasLineage, SourceId = aliasId, LocalId = localId, CreatedAt = now
                    });
                }
            }
        }

        // 版本的对应关系也记上（连它带来的别名）：下次判「能不能快进」靠它
        foreach (var item in working)
        {
            foreach (var version in item.Source.Versions)
            {
                if (!versionIds.TryGetValue(version.Id, out var localVersionId))
                {
                    continue;
                }

                foreach (var (aliasLineage, aliasId) in Identities(version.Id, version.Aliases, lineage))
                {
                    if (aliasLineage == projectId && aliasId == localVersionId)
                    {
                        continue;
                    }

                    if (knownKeys.Add((aliasLineage, aliasId)))
                    {
                        db.MemoryImportMaps.Add(new MemoryImportMap
                        {
                            ProjectId = projectId, SourceLineage = aliasLineage, SourceId = aliasId, LocalId = localVersionId, CreatedAt = now
                        });
                    }
                }
            }
        }

        var result = new MemoryImportResultDto(
            batchId, projectId, lineage, document.Manifest.ProjectName, packageHash, now, actor, changes, warnings);
        db.MemoryImportBatches.Add(new MemoryImportBatch
        {
            Id = batchId,
            ProjectId = projectId,
            PackageHash = packageHash,
            SelectionHash = MemoryRules.Hash(string.Join("\n", resolved.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key:N}:{pair.Value}"))),
            SourceLineage = lineage,
            SourceName = document.Manifest.ProjectName,
            By = actor,
            At = now,
            Result = GuanfuJson.Serialize(result)
        });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    // ------------------------------------------------------------------
    // 撤销
    // ------------------------------------------------------------------

    /// <summary>
    /// 按批次撤销：新导入的收起来，变更的退回导入前的那一版。
    /// 导入之后又被改过的条目不动（逐条说清）—— 那是后来的决定，不能让一次撤销把它抹掉。
    /// </summary>
    public async Task<MemoryImportUndoDto> UndoAsync(
        Guid projectId, Guid batchId, string? who = null, CancellationToken cancellationToken = default)
    {
        var actor = Human(who);
        await RequireOpenProjectAsync(projectId, cancellationToken);
        using var gate = await MemoryImportLock.AcquireAsync(projectId, cancellationToken);
        await using var transaction = await db.BeginWriteTransactionAsync(cancellationToken);
        var batch = await db.MemoryImportBatches.SingleOrDefaultAsync(item => item.Id == batchId && item.ProjectId == projectId, cancellationToken)
            ?? throw new NotFoundException("导入批次", batchId);
        if (batch.UndoneAt is not null)
        {
            throw new GuanfuException("这个批次已经撤销过了。");
        }

        var result = GuanfuJson.Deserialize<MemoryImportResultDto>(batch.Result);
        var changes = result?.Changes ?? [];
        var notes = new List<string>();
        var retired = 0;
        var restored = 0;
        var skipped = 0;
        var now = clock.UtcNow;

        // 条目、最大版本号、要用到的那几版：一次查完，别在写事务里一条一条问
        var entries = new Dictionary<Guid, MemoryEntry>();
        var maxNumbers = new Dictionary<Guid, int>();
        foreach (var chunk in changes.Select(change => change.Id).Distinct().Chunk(400))
        {
            var chunkIds = chunk.ToList();
            foreach (var entry in await db.MemoryEntries
                         .Where(item => item.ProjectId == projectId && chunkIds.Contains(item.Id)).ToListAsync(cancellationToken))
            {
                entries[entry.Id] = entry;
            }

            foreach (var row in await db.MemoryVersions.AsNoTracking()
                         .Where(version => chunkIds.Contains(version.EntryId))
                         .GroupBy(version => version.EntryId)
                         .Select(group => new { EntryId = group.Key, Max = (int?)group.Max(version => version.Number) })
                         .ToListAsync(cancellationToken))
            {
                maxNumbers[row.EntryId] = row.Max ?? 0;
            }
        }

        var wantedVersions = entries.Values.Select(entry => entry.CurrentVersionId)
            .Concat(changes.Select(change => change.VersionId))
            .Concat(changes.Where(change => change.PreviousVersionId is { } previous).Select(change => change.PreviousVersionId!.Value))
            .Distinct().ToList();
        var versions = new Dictionary<Guid, MemoryVersion>();
        foreach (var chunk in wantedVersions.Chunk(400))
        {
            var chunkIds = chunk.ToList();
            foreach (var version in await db.MemoryVersions.AsNoTracking()
                         .Where(item => chunkIds.Contains(item.Id)).ToListAsync(cancellationToken))
            {
                versions[version.Id] = version;
            }
        }

        foreach (var change in changes)
        {
            if (!entries.TryGetValue(change.Id, out var entry))
            {
                continue;
            }

            var number = maxNumbers.GetValueOrDefault(entry.Id) + 1;
            if (!versions.TryGetValue(entry.CurrentVersionId, out var current))
            {
                skipped++;
                notes.Add($"「{entry.Title}」现在的版本找不到了，没动。");
                continue;
            }

            if (!versions.TryGetValue(change.VersionId, out var imported))
            {
                skipped++;
                notes.Add($"「{entry.Title}」导入时留下的那一版找不到了，没动。");
                continue;
            }

            if (EditedSince(current, imported))
            {
                skipped++;
                notes.Add($"「{entry.Title}」导入之后又改过，没动。");
                continue;
            }

            if (change.Action == MemoryImportActions.Add)
            {
                entry.Status = MemoryStatus.Retired;
                // 导入前这一条在本项目里不存在：撤销后不该还挂着「被某条取代」
                entry.SupersededById = null;
                var retiredId = Guid.NewGuid();
                db.MemoryVersions.Add(new MemoryVersion
                {
                    Id = retiredId,
                    EntryId = entry.Id,
                    ProjectId = projectId,
                    Number = number,
                    ParentVersionId = current.Id,
                    Title = entry.Title,
                    Summary = entry.Summary,
                    Body = entry.Body,
                    Kind = entry.Kind,
                    Scope = entry.Scope,
                    Status = MemoryStatus.Retired,
                    SupersededById = null,
                    Pinned = entry.Pinned,
                    Author = actor,
                    ConfirmedBy = actor,
                    SourceTime = current.SourceTime,
                    CreatedAt = now,
                    ContentHash = current.ContentHash,
                    Note = "撤销导入：把这次新合进来的一条收起来（版本都留着）"
                });
                entry.CurrentVersionId = retiredId;
                retired++;
            }
            else
            {
                if (change.PreviousVersionId is not { } previousId || !versions.TryGetValue(previousId, out var before))
                {
                    skipped++;
                    notes.Add($"「{entry.Title}」导入前的那一版找不到了，没动。");
                    continue;
                }

                var restoredId = Guid.NewGuid();
                db.MemoryVersions.Add(new MemoryVersion
                {
                    Id = restoredId,
                    EntryId = entry.Id,
                    ProjectId = projectId,
                    Number = number,
                    ParentVersionId = current.Id,
                    Title = before.Title,
                    Summary = before.Summary,
                    Body = before.Body,
                    Kind = before.Kind,
                    Scope = before.Scope,
                    Status = before.Status,
                    SupersededById = before.SupersededById,
                    Pinned = entry.Pinned,
                    SourceExcerpt = before.SourceExcerpt,
                    Author = actor,
                    ConfirmedBy = actor,
                    SourceTime = before.SourceTime,
                    CreatedAt = now,
                    ContentHash = before.ContentHash,
                    Note = "撤销导入：回到导入前的那一版"
                });
                entry.Title = before.Title;
                entry.Summary = before.Summary;
                entry.Body = before.Body;
                entry.Kind = before.Kind;
                entry.Scope = before.Scope;
                entry.Status = before.Status;
                // 导入时接上的替代关系也退回导入前（版本快照里带着）
                entry.SupersededById = before.SupersededById;
                entry.CurrentVersionId = restoredId;
                restored++;
            }

            entry.Author = actor;
            entry.ConfirmedBy = actor;
            entry.UpdatedAt = now;
        }

        var undo = new MemoryImportUndoDto(retired, restored, skipped, notes);
        batch.UndoneAt = now;
        batch.UndoResult = GuanfuJson.Serialize(undo);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return undo;
    }

    /// <summary>这个项目最近的导入批次（新的在前）。</summary>
    public async Task<IReadOnlyList<MemoryImportResultDto>> ListBatchesAsync(
        Guid projectId, CancellationToken cancellationToken = default) =>
        (await db.MemoryImportBatches.AsNoTracking()
            .Where(batch => batch.ProjectId == projectId)
            .OrderByDescending(batch => batch.At)
            .Take(BatchListLimit)
            .ToListAsync(cancellationToken)).Select(ToResult).ToList();

    // ------------------------------------------------------------------
    // 内部
    // ------------------------------------------------------------------

    /// <summary>
    /// 包里每一条在本项目里对应什么、打算怎么处理。认亲只认标识：同谱系按标识直接对上，
    /// 不同谱系按映射（含这一条自己带来的别名），映射没有但本项目里就有同一个标识的也算对上。
    /// 名字只是提示，不拿来猜。
    /// </summary>
    private async Task<Plan> PlanAsync(
        Guid projectId, MemoryPackageDocumentDto document, string packageHash, CancellationToken cancellationToken)
    {
        var lineage = document.Manifest.Lineage;
        var maps = await db.MemoryImportMaps.AsNoTracking()
            .Where(map => map.ProjectId == projectId).ToListAsync(cancellationToken);
        var known = maps.ToDictionary(map => (map.SourceLineage, map.SourceId), map => map.LocalId);

        // 没有映射、但本项目里就有同一个标识的那一条（整库恢复后项目换了标识、库被整份拷过）：标识一样就是同一条。
        // 不认的话它会走「新增」，保存时撞主键报错。
        var sameIds = new HashSet<Guid>();
        var packageIds = document.Entries.SelectMany(source => Identities(source.Id, source.Aliases, lineage)
                .Where(alias => alias.Lineage == projectId).Select(alias => alias.Id).Append(source.Id))
            .Distinct().ToList();
        foreach (var chunk in packageIds.Chunk(400))
        {
            var chunkIds = chunk.ToList();
            foreach (var id in await db.MemoryEntries.AsNoTracking()
                         .Where(entry => entry.ProjectId == projectId && chunkIds.Contains(entry.Id))
                         .Select(entry => entry.Id).ToListAsync(cancellationToken))
            {
                sameIds.Add(id);
            }
        }

        var candidates = new Dictionary<Guid, Guid>();
        var claimed = new HashSet<Guid>();
        var warnings = new List<string>();
        foreach (var source in document.Entries)
        {
            var found = Guid.Empty;
            if (lineage == projectId)
            {
                found = source.Id;
            }
            else
            {
                foreach (var (aliasLineage, aliasId) in Identities(source.Id, source.Aliases, lineage))
                {
                    if (aliasLineage == projectId && sameIds.Contains(aliasId))
                    {
                        found = aliasId;
                        break;
                    }
                    if (known.TryGetValue((aliasLineage, aliasId), out var localId))
                    {
                        found = localId;
                        break;
                    }
                }

                if (found == Guid.Empty && sameIds.Contains(source.Id))
                {
                    found = source.Id;
                }
            }

            if (found != Guid.Empty && !claimed.Add(found))
            {
                // 包里有两条都指向本项目的同一条：分不出谁是谁，不猜
                warnings.Add($"包里有两条记忆都对应本项目的同一条，都没动：「{source.Title}」。");
                continue;
            }

            candidates[source.Id] = found;
        }

        var localIds = candidates.Values.Where(id => id != Guid.Empty).Distinct().ToList();
        var locals = new Dictionary<Guid, MemoryEntry>();
        foreach (var chunk in localIds.Chunk(400))
        {
            var chunkIds = chunk.ToList();
            foreach (var entry in await db.MemoryEntries.AsNoTracking()
                         .Where(entry => entry.ProjectId == projectId && chunkIds.Contains(entry.Id)).ToListAsync(cancellationToken))
            {
                locals[entry.Id] = entry;
            }
        }

        var chains = (await LocalVersionsAsync(projectId, localIds, cancellationToken)).ToLookup(version => version.EntryId);
        var foundTasks = await FoundTasksAsync(projectId, document.Entries.Select(source => source.RelatedTaskId), cancellationToken);

        var items = new List<PlanItem>();
        foreach (var source in document.Entries)
        {
            if (!candidates.TryGetValue(source.Id, out var candidate))
            {
                // 包里有两条指向本项目的同一条：分不出谁是谁，这一条不列（上面已经说了）
                continue;
            }

            if (!locals.TryGetValue(candidate, out var local))
            {
                // 本项目里没有（或者映射指的那一条早就不在了）：新建一条
                items.Add(new PlanItem(source, null, MemoryImportActions.Add, null, [], foundTasks.Contains(source.RelatedTaskId)));
                continue;
            }

            var current = CurrentOf(source);
            var packageVersions = source.Versions.ToDictionary(version => version.Id);
            var localChain = chains[local.Id].ToDictionary(version => version.Id);
            var existingVersions = new Dictionary<Guid, Guid>();
            foreach (var version in source.Versions)
            {
                foreach (var (aliasLineage, aliasId) in Identities(version.Id, version.Aliases, lineage))
                {
                    var mapped = aliasLineage == projectId ? aliasId : known.GetValueOrDefault((aliasLineage, aliasId));
                    if (localChain.ContainsKey(mapped))
                    {
                        existingVersions[version.Id] = mapped;
                        break;
                    }
                }
                if (localChain.ContainsKey(version.Id))
                {
                    existingVersions.TryAdd(version.Id, version.Id);
                }
            }

            (Guid?, Guid?) LocalParents(Guid id) => localChain.TryGetValue(id, out var v)
                ? (v.ParentVersionId, v.OtherParentVersionId) : default;
            (Guid?, Guid?) PackageParents(Guid id) => packageVersions.TryGetValue(id, out var v)
                ? (v.ParentVersionId, v.OtherParentVersionId) : default;
            var localHead = localChain[local.CurrentVersionId];
            var equivalent = AncestorPaths(localHead.Id, LocalParents,
                id => localChain.TryGetValue(id, out var v) && SameConclusion(localHead, v));
            var packagePaths = AncestorPaths(current.Id, PackageParents, packageVersions.ContainsKey);
            Guid? common = null;
            foreach (var id in packagePaths.Keys)
            {
                if (existingVersions.TryGetValue(id, out var mapped) && equivalent.ContainsKey(mapped))
                {
                    common = id;
                    break;
                }
            }

            string action;
            string? note = null;
            IReadOnlyList<MemoryPackageVersionDto> newer = [];
            if (local.Status == MemoryStatus.Pending)
            {
                action = MemoryImportActions.Conflict;
                note = "本项目里这一条还没确认：先去裁决，或者在这里选「采用包里的」。";
            }
            else if (existingVersions.TryGetValue(current.Id, out var earlier)
                     && AncestorPaths(localHead.Id, LocalParents, localChain.ContainsKey).ContainsKey(earlier))
            {
                // 包里的当前版本本项目的历史里已经有了：合进来之后人又改过，或者撤销过那次导入 —— 都不动。
                // 不说「比包里的还新」：撤销也会多一版，但那一版不是新的结论。
                action = MemoryImportActions.Exists;
                note = "包里的这一版本项目里已经有了，之后又改过（或者撤销过那次导入）：不动。";
            }
            else if (common is { } met)
            {
                // 本项目停在包里某一版上、之后没改过结论：包里后来的版本接上去（没有更新的就是已存在）
                var path = new List<MemoryPackageVersionDto>();
                for (var child = packagePaths[met]; child is { } id; child = packagePaths[id])
                {
                    path.Add(packageVersions[id]);
                }
                newer = path;
                action = newer.Count == 0 ? MemoryImportActions.Exists : MemoryImportActions.FastForward;
                if (local.Status is MemoryStatus.Retired or MemoryStatus.Superseded)
                {
                    note = newer.Count == 0
                        ? $"内容一样；本项目已「{UiText.MemoryStatusLabel(local.Status)}」，不动。"
                        : $"内容跟上；本项目已「{UiText.MemoryStatusLabel(local.Status)}」，状态不变。";
                }
            }
            else
            {
                action = MemoryImportActions.Conflict;
            }

            items.Add(new PlanItem(source, local, action, note, newer, foundTasks.Contains(source.RelatedTaskId), existingVersions, common));
        }

        // 替代关系指到包外：接不上，先说一声
        var inPackage = document.Entries.Select(source => source.Id).ToHashSet();
        warnings.AddRange(document.Entries
            .Where(source => source.SupersededById is { } by && !inPackage.Contains(by) && by != Guid.Empty)
            .Select(source => $"「{source.Title}」被另一条取代，但那一条不在包里：替代关系带不过来。"));

        // 指纹绑住三样：哪个包（包摘要）、合进哪个项目、预览时本项目是什么样（每一条的本地标识、当前版本、打算怎么处理）。
        // 少了包摘要：拿第 2 版的预览能把内容不同的第 3 版合进去；少了项目：两个空项目拿到同一个指纹。
        var fingerprint = MemoryRules.Hash(string.Join("\n", new[] { "guanfu-memory-import-preview", packageHash, projectId.ToString("N") }
            .Concat(items.Select(item => $"{item.Source.Id:N}|{item.Local?.Id:N}|{item.Local?.CurrentVersionId:N}|{item.Action}"))));
        var numbers = new Dictionary<Guid, int>();
        foreach (var entry in locals.Values)
        {
            numbers[entry.Id] = chains[entry.Id].FirstOrDefault(version => version.Id == entry.CurrentVersionId)?.Number ?? 0;
        }

        return new Plan(items, warnings, fingerprint, numbers);
    }

    /// <summary>这一条 / 这一版在哪些谱系里叫什么：包的谱系 + 它自己带来的别名（它自己也是从别的项目合进来的）。</summary>
    private static IEnumerable<(Guid Lineage, Guid Id)> Identities(Guid id, IReadOnlyList<MemoryPackageAliasDto>? aliases, Guid lineage)
    {
        yield return (lineage, id);
        foreach (var alias in aliases ?? [])
        {
            yield return (alias.Lineage, alias.Id);
        }
    }

    /// <summary>从当前版沿两个父版本向上走。值是通往当前版的下一步，可据此还原快进路径。</summary>
    private static Dictionary<Guid, Guid?> AncestorPaths(
        Guid head, Func<Guid, (Guid? First, Guid? Second)> parents, Func<Guid, bool> include)
    {
        var paths = new Dictionary<Guid, Guid?> { [head] = null };
        var queue = new Queue<Guid>();
        queue.Enqueue(head);
        while (queue.TryDequeue(out var id))
        {
            var (first, second) = parents(id);
            Visit(first);
            Visit(second);

            void Visit(Guid? parent)
            {
                if (parent is { } value && include(value) && paths.TryAdd(value, id))
                {
                    queue.Enqueue(value);
                }
            }
        }
        return paths;
    }

    private static bool Reaches(Guid start, Guid target, Func<Guid, Guid?> parentOf)
    {
        Guid? cursor = start;
        var seen = new HashSet<Guid>();
        while (cursor is { } id && seen.Add(id))
        {
            if (id == target)
            {
                return true;
            }

            cursor = parentOf(id);
        }

        return false;
    }

    private static MemoryPackageVersionDto CurrentOf(MemoryPackageEntryDto source) =>
        source.Versions.FirstOrDefault(version => version.Id == source.CurrentVersionId) ?? source.Versions[0];

    /// <summary>
    /// 两版的「结论」是不是一样：正文、标题、摘要、类型、适用范围、来源原文。
    /// 状态与置顶不算 —— 收起、恢复本来就该允许快进过去。
    /// </summary>
    private static bool SameConclusion(LocalVersionInfo left, LocalVersionInfo right) =>
        string.Equals(left.ContentHash, right.ContentHash, StringComparison.Ordinal)
        && string.Equals(left.Title, right.Title, StringComparison.Ordinal)
        && string.Equals(left.Summary, right.Summary, StringComparison.Ordinal)
        && left.Kind == right.Kind
        && string.Equals(left.Scope, right.Scope, StringComparison.Ordinal)
        && string.Equals(left.SourceExcerpt, right.SourceExcerpt, StringComparison.Ordinal);

    private static string? Join(string? note, string provenance)
    {
        var combined = string.IsNullOrWhiteSpace(note) ? provenance : $"{note}；{provenance}";
        return combined.Length <= MemoryRules.NoteMaxLength ? combined : note;
    }

    private static MemoryKind ParseKind(string kind) =>
        Enum.TryParse<MemoryKind>(kind, true, out var parsed) ? parsed : MemoryKind.Practice;

    private static MemoryStatus ParseStatus(string status) =>
        Enum.TryParse<MemoryStatus>(status, true, out var parsed) && parsed != MemoryStatus.Pending ? parsed : MemoryStatus.Active;

    private static Dictionary<Guid, string> ResolveChoices(Plan plan, IReadOnlyDictionary<Guid, string>? choices) =>
        plan.Items.ToDictionary(
            item => item.Source.Id,
            item => MemoryImportChoices.Normalize(choices?.GetValueOrDefault(item.Source.Id), item.Action));

    private static Guid BatchIdOf(string packageHash, Guid projectId, Dictionary<Guid, string> resolved) =>
        DeterministicGuid(string.Join("\n", new[]
        {
            "guanfu-memory-import", packageHash, projectId.ToString("N"),
            string.Join("\n", resolved.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key:N}:{pair.Value}"))
        }));

    private static Guid DeterministicGuid(string text)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return new Guid(hash.AsSpan(0, 16));
    }

    private void MergeLinks(Guid projectId, Guid entryId, MemoryPackageEntryDto source,
        Dictionary<(MemorySourceTool, string, string), MemorySourceLink> links)
    {
        var original = source.Versions.FirstOrDefault(version => version.Number == 1);
        foreach (var link in source.Links ?? [])
        {
            if (!Enum.TryParse<MemorySourceTool>(link.Tool, true, out var tool))
            {
                continue;
            }

            var fragment = MemorySourceReader.PortableFragment(link.Fragment);
            var key = (tool, link.RelativePath, fragment);
            if (!links.TryGetValue(key, out var row))
            {
                row = new MemorySourceLink
                {
                    ProjectId = projectId, EntryId = entryId, Tool = tool, RootKey = ImportedRootKey,
                    RelativePath = link.RelativePath, Fragment = fragment,
                    CreatedAt = clock.UtcNow, LastSeenAt = clock.UtcNow
                };
                links.Add(key, row);
                db.MemorySourceLinks.Add(row);
            }

            if (row.EntryId == entryId)
            {
                // 新包采用了更新的原文，快进后需要用新的来源摘要认领。旧包只在没有记录时从原生首版回填。
                row.CapturedHash = link.ContentHash?.ToLowerInvariant() ?? row.CapturedHash
                    ?? (source.Origin == MemoryRules.OriginOf(tool) ? original?.ContentHash : null);
            }
        }
    }

    private async Task<HashSet<Guid>> EntriesTakenElsewhereAsync(Guid projectId, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        var taken = new HashSet<Guid>();
        foreach (var chunk in ids.Chunk(400))
        {
            var chunkIds = chunk.ToList();
            foreach (var id in await db.MemoryEntries.AsNoTracking()
                         .Where(entry => chunkIds.Contains(entry.Id) && entry.ProjectId != projectId)
                         .Select(entry => entry.Id).ToListAsync(cancellationToken))
            {
                taken.Add(id);
            }
        }

        return taken;
    }

    /// <summary>包里的版本标识在本机挂在哪一条上（哪个项目、哪个条目）。</summary>
    private async Task<Dictionary<Guid, (Guid ProjectId, Guid EntryId)>> VersionOwnersAsync(
        IReadOnlyCollection<Guid> versionIds, CancellationToken cancellationToken)
    {
        var owners = new Dictionary<Guid, (Guid ProjectId, Guid EntryId)>();
        foreach (var chunk in versionIds.Chunk(400))
        {
            var chunkIds = chunk.ToList();
            foreach (var row in await db.MemoryVersions.AsNoTracking()
                         .Where(version => chunkIds.Contains(version.Id))
                         .Select(version => new { version.Id, version.ProjectId, version.EntryId }).ToListAsync(cancellationToken))
            {
                owners[row.Id] = (row.ProjectId, row.EntryId);
            }
        }

        return owners;
    }

    private async Task<List<LocalVersionInfo>> LocalVersionsAsync(Guid projectId, IReadOnlyCollection<Guid> entryIds, CancellationToken cancellationToken)
    {
        var rows = new List<LocalVersionInfo>();
        foreach (var chunk in entryIds.Chunk(400))
        {
            var chunkIds = chunk.ToList();
            rows.AddRange(await db.MemoryVersions.AsNoTracking()
                .Where(version => version.ProjectId == projectId && chunkIds.Contains(version.EntryId))
                .Select(version => new LocalVersionInfo(
                    version.Id, version.EntryId, version.ParentVersionId, version.OtherParentVersionId, version.Number, version.ContentHash,
                    version.Title, version.Summary, version.Kind, version.Scope, version.SourceExcerpt))
                .ToListAsync(cancellationToken));
        }

        return rows;
    }

    private async Task<HashSet<Guid?>> FoundTasksAsync(Guid projectId, IEnumerable<Guid?> taskIds, CancellationToken cancellationToken)
    {
        var wanted = taskIds.Where(id => id is { } value && value != Guid.Empty).Select(id => id!.Value).Distinct().ToList();
        var found = new HashSet<Guid?>();
        foreach (var chunk in wanted.Chunk(400))
        {
            var chunkIds = chunk.ToList();
            foreach (var id in await db.Tasks.AsNoTracking()
                         .Where(task => task.ProjectId == projectId && chunkIds.Contains(task.Id))
                         .Select(task => (Guid?)task.Id).ToListAsync(cancellationToken))
            {
                found.Add(id);
            }
        }

        return found;
    }

    /// <summary>
    /// 导入之后这条又被人动过没有：比结论与状态，不比版本标识 ——
    /// 撤销也会换版本标识，但那不是人的新决定，不该让上一个批次的撤销因此跳过它。
    /// 撤销会把摘要与来源原文一起退回导入前，所以它们也算「动过」。
    /// </summary>
    private static bool EditedSince(MemoryVersion current, MemoryVersion imported) =>
        current.Id != imported.Id
        && (current.ContentHash != imported.ContentHash || current.Title != imported.Title || current.Kind != imported.Kind
            || current.Summary != imported.Summary || current.Scope != imported.Scope
            || current.SourceExcerpt != imported.SourceExcerpt || current.Status != imported.Status);

    private static MemoryImportResultDto ToResult(MemoryImportBatch batch)
    {
        var stored = GuanfuJson.Deserialize<MemoryImportResultDto>(batch.Result);
        return new MemoryImportResultDto(
            batch.Id, batch.ProjectId, batch.SourceLineage, batch.SourceName, batch.PackageHash, batch.At, batch.By,
            stored?.Changes ?? [], stored?.Warnings ?? [], Repeated: false, batch.UndoneAt);
    }

    private async Task<Project> RequireProjectAsync(Guid projectId, CancellationToken cancellationToken) =>
        await db.Projects.AsNoTracking().SingleOrDefaultAsync(project => project.Id == projectId, cancellationToken)
        ?? throw new NotFoundException("项目", projectId);

    private async Task RequireOpenProjectAsync(Guid projectId, CancellationToken cancellationToken)
    {
        var project = await RequireProjectAsync(projectId, cancellationToken);
        if (project.IsArchived)
        {
            throw new GuanfuException("这个项目已归档：不再往里合记忆。要导入请先恢复项目。");
        }
    }

    private string Human(string? who)
    {
        if (member?.Current is { IsAdmin: false })
        {
            throw new GuanfuException("只有管理员可以迁移项目记忆。");
        }

        if (!string.IsNullOrWhiteSpace(who))
        {
            return who.Trim();
        }

        var current = member?.Current;
        return current is null ? "human" : string.IsNullOrWhiteSpace(current.DisplayName) ? current.UserName : current.DisplayName;
    }
}
