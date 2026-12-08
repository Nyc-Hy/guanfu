using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Guanfu.Application.Contracts;
using Guanfu.Domain;

namespace Guanfu.Application.Services;

/// <summary>
/// 交付包的落盘位置。包要留在数据目录里 —— 打完之后还能再下载，
/// 也能事后查「发出去的是哪一版」。
/// </summary>
public interface IDeliveryPackageStore
{
    Task<StoredFile> SaveAsync(
        Guid milestoneId,
        string fileName,
        Stream content,
        CancellationToken cancellationToken = default);

    string ResolveAbsolutePath(string relativePath);
}

/// <summary>
/// 交付打包：把一个迭代版本要发出去的东西打成一个 zip + 一份清单。
///
/// 为什么要有这一步：**归档不等于交付**。
/// 归档是「过程里攒下了什么」，交付是「这个版本发出去的是哪些」。
/// 项管拿到的应该是后者 —— 一个能直接转发的包，而不是让人自己去看板里翻。
/// </summary>
public interface IDeliveryPackageService
{
    /// <summary>这个迭代版本下能打包的东西（候选池）。</summary>
    Task<DeliveryCandidatesDto> ListCandidatesAsync(
        Guid milestoneId,
        CancellationToken cancellationToken = default);

    /// <summary>勾选之后打包。返回新包。</summary>
    Task<DeliveryPackageDto> CreateAsync(
        Guid milestoneId,
        IReadOnlyList<Guid> itemIds,
        string? createdBy = null,
        CancellationToken cancellationToken = default,
        ReleasePackageOptions? release = null);

    /// <summary>这个迭代版本打过的包（新到旧）。</summary>
    Task<IReadOnlyList<DeliveryPackageDto>> ListAsync(
        Guid milestoneId,
        CancellationToken cancellationToken = default);

    Task<DeliveryPackageDto> GetAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// 签发一个分享链接（交付的最后一公里）。
    ///
    /// 包打好了，项管没有观复账号 —— 他要的是一个能点的链接。
    /// 明文链接**只在这里返回一次**（库里只存哈希）。
    /// </summary>
    Task<DeliveryShareDto> CreateShareAsync(
        Guid id,
        int validDays = 7,
        CancellationToken cancellationToken = default);

    /// <summary>撤销分享链接（发错了、或者东西不该外传）。</summary>
    Task<bool> RevokeShareAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// 用分享令牌找到包（公开下载用）。
    ///
    /// 令牌认不出、过期、被撤销 —— 都返回 null（不解释是哪一种）。
    /// </summary>
    Task<(string FileName, string Path)?> ResolveShareAsync(string? token, CancellationToken cancellationToken = default);

    /// <summary>包在磁盘上的绝对路径。</summary>
    Task<string> ResolvePathAsync(DeliveryPackageDto package, CancellationToken cancellationToken = default);
}

public sealed class DeliveryPackageService(
    IAppDbContext db,
    IDocumentStore documents,
    IDeliveryPackageStore store,
    IClock clock,
    ICurrentMemberScope? currentMember = null,
    IReviewService? reviews = null) : IDeliveryPackageService
{
    /// <summary>当前身份（没人登录 = 单人本机模式 = 不过滤）。</summary>
    private MemberScope? Scope => currentMember?.Current;
    /// <summary>包里清单文件的名字（固定，人一看就知道那是清单）。</summary>
    private const string ManifestFileName = "清单.md";

    private const string MachineManifestFileName = "manifest.json";

    /// <summary>
    /// 包里一样东西的「来源」：任务自己的（<see cref="Task"/> 不空），
    /// 或者直接挂在迭代版本上的（<see cref="MilestoneName"/> 不空）—— 版本级的材料不属于哪个活。
    /// 版本总览、发布说明这类两样都没有。
    /// </summary>
    private readonly record struct DeliverySource(TaskItem? Task, string? MilestoneName)
    {
        /// <summary>包内路径的前缀：任务的编号，或者迭代版本的名称。</summary>
        public string PathPrefix => Task is { } task ? Prefix(task) : Sanitize(MilestoneName ?? "迭代版本");
    }

    /// <summary>一个迭代版本的打包范围：它自己 + 子里程碑（编号 → 名称），以及这些里程碑下看得见的任务。</summary>
    private sealed record DeliveryScope(List<TaskItem> Tasks, Dictionary<Guid, string> MilestoneNames);

    public async Task<DeliveryCandidatesDto> ListCandidatesAsync(
        Guid milestoneId,
        CancellationToken cancellationToken = default)
    {
        var milestone = await db.Milestones.AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == milestoneId, cancellationToken)
            ?? throw new NotFoundException("里程碑", milestoneId);

        var project = await db.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == milestone.ProjectId, cancellationToken);

        var scope = await LoadScopeAsync(milestoneId, cancellationToken);
        var tasks = scope.Tasks;
        var milestoneIds = scope.MilestoneNames.Keys.ToList();

        var candidates = new List<DeliveryCandidateDto>();

        // 直接挂在迭代版本（含子里程碑）上的文档排在任务的前面：需求文档、接口说明是这个版本里
        // 每个活都该看的，发出去的时候也该跟着版本走。任务还没拆出来的时候，这里就只有它们。
        // 挂在**项目**上的不进池 —— 不分迭代的东西不属于某一个版本的交付包。
        // 同一时刻传上去的（批量上传）按文件名定先后 —— 只按时间排的话，并列的几篇先后是随机的。
        // 收起来（废弃）的不进候选池 —— 废弃就是「这条不算了」，不能还能被人勾进要发出去的包里。
        var sharedDocs = await db.Documents.AsNoTracking()
            .Where(d => d.MilestoneId != null && milestoneIds.Contains(d.MilestoneId.Value))
            .NotDeprecated()
            .OrderBy(d => d.UploadedAt)
            .ThenBy(d => d.FileName)
            .ToListAsync(cancellationToken);

        foreach (var doc in sharedDocs)
        {
            candidates.Add(new DeliveryCandidateDto(
                doc.Id,
                "document",
                doc.FileName,
                doc.FileName,
                doc.Kind,
                doc.SizeBytes,
                "—",
                "—",
                true,
                IsSqlFile(doc.FileName),
                MilestoneName: scope.MilestoneNames[doc.MilestoneId!.Value],
                Sha256: await DocumentHashAsync(doc, cancellationToken)));
        }

        if (tasks.Count > 0)
        {
            var taskIds = tasks.Select(t => t.Id).ToList();

            // 候选池收任务自己的文档与产物 —— 包里的每一样东西都要能说清「来自哪个活」
            // （路径前缀、清单、留痕都挂在任务上）。
            var docs = await db.Documents.AsNoTracking()
                .Where(d => d.TaskId != null && taskIds.Contains(d.TaskId.Value))
                .NotDeprecated()
                .ToListAsync(cancellationToken);

            foreach (var doc in docs)
            {
                var task = tasks.First(t => t.Id == doc.TaskId);
                candidates.Add(new DeliveryCandidateDto(
                    doc.Id,
                    "document",
                    doc.FileName,
                    doc.FileName,
                    doc.Kind,
                    doc.SizeBytes,
                    task.Key ?? task.Title,
                    task.Title,
                    true,
                    IsSqlFile(doc.FileName),
                    Sha256: await DocumentHashAsync(doc, cancellationToken)));
            }

            var artifacts = await db.Artifacts.AsNoTracking()
                .Where(a => taskIds.Contains(a.TaskId))
                .NotDeprecated()
                .OrderBy(a => a.CreatedAt).ThenBy(a => a.Id)
                .ToListAsync(cancellationToken);

            foreach (var artifact in artifacts)
            {
                // 只有内容在观复这边的产物能进包。
                // 只留了外部路径的（文件在别人机器上）打包进去只会得到一个坏链接。
                if (string.IsNullOrWhiteSpace(artifact.Content))
                {
                    continue;
                }

                var task = tasks.First(t => t.Id == artifact.TaskId);
                candidates.Add(new DeliveryCandidateDto(
                    artifact.Id,
                    "artifact",
                    artifact.Title,
                    GuessFileName(artifact),
                    UiText.ArtifactTypeLabel(artifact.Type),
                    Encoding.UTF8.GetByteCount(artifact.Content ?? string.Empty),
                    task.Key ?? task.Title,
                    task.Title,
                    true,
                    IsSqlArtifact(artifact),
                    artifact.Revision,
                    Sha256: Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(artifact.Content!))).ToLowerInvariant()));
            }
        }

        return new DeliveryCandidatesDto(
            milestone.Id,
            milestone.Name,
            project?.Name ?? "未命名项目",
            candidates,
            ReleaseScriptTaxonomy.Read(project?.ReleaseScriptTaxonomyJson));
    }

    public async Task<DeliveryPackageDto> CreateAsync(
        Guid milestoneId,
        IReadOnlyList<Guid> itemIds,
        string? createdBy = null,
        CancellationToken cancellationToken = default,
        ReleasePackageOptions? release = null)
    {
        EnsureCanManage();

        if (itemIds is null || (itemIds.Count == 0 && release is null))
        {
            throw new GuanfuException("没有勾选任何东西，打出来的包是空的。");
        }

        var milestone = await db.Milestones.AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == milestoneId, cancellationToken)
            ?? throw new NotFoundException("里程碑", milestoneId);

        var project = await db.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == milestone.ProjectId, cancellationToken);

        var scope = await LoadScopeAsync(milestoneId, cancellationToken);
        var tasks = scope.Tasks;
        if (release is not null && tasks.Count == 0)
        {
            throw new GuanfuException("这个迭代版本还没有可汇总的任务。");
        }
        var taskIds = tasks.Select(t => t.Id).ToList();
        var milestoneIds = scope.MilestoneNames.Keys.ToList();

        var selected = itemIds.Distinct().ToList();

        // 任务自己的文档 + 直接挂在这个迭代版本（含子里程碑）上的文档。
        // 收起来（废弃）的不算「找到了」：候选池摆出来之后被人废弃的那一条，打包时要拦下，
        // 不能悄悄装进要发出去的包里。
        var docs = await db.Documents.AsNoTracking()
            .Where(d => selected.Contains(d.Id) &&
                ((d.TaskId != null && taskIds.Contains(d.TaskId.Value)) ||
                 (d.MilestoneId != null && milestoneIds.Contains(d.MilestoneId.Value))))
            .NotDeprecated()
            .ToListAsync(cancellationToken);

        var artifacts = await db.Artifacts.AsNoTracking()
            .Where(a => taskIds.Contains(a.TaskId) &&
                (selected.Contains(a.Id) || (release != null && a.Content != null)))
            .NotDeprecated()
            .ToListAsync(cancellationToken);

        var selectedArtifacts = artifacts.Where(a => selected.Contains(a.Id)).ToList();
        if (selected.Count > 0 && docs.Count + selectedArtifacts.Count == 0)
        {
            throw new GuanfuException(
                "勾选的条目一个也没找到 —— 可能它们不属于这个迭代版本，或者已经被废弃了。");
        }

        if (release is not null && docs.Count + selectedArtifacts.Count(a => !string.IsNullOrWhiteSpace(a.Content)) != selected.Count)
        {
            throw new GuanfuException("有条目已失效、没有内容或不属于此版本，请刷新候选池后重新确认。");
        }

        artifacts = release is null ? selectedArtifacts : artifacts
            .Where(a => selected.Contains(a.Id) || (IsSqlArtifact(a) && !string.IsNullOrWhiteSpace(a.Content))).ToList();
        var taxonomy = ReleaseScriptTaxonomy.Read(project?.ReleaseScriptTaxonomyJson);
        var sqlPlan = BuildSqlPlan(release, docs, artifacts, taxonomy);
        var sqlScripts = new List<PackagedSqlStep>();
        var now = clock.UtcNow;
        var who = string.IsNullOrWhiteSpace(createdBy) ? "human" : createdBy.Trim();
        var taskById = tasks.ToDictionary(t => t.Id);

        var items = new List<DeliveryPackageItemDto>();
        var entries = new List<(string EntryName, byte[] Bytes)>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var doc in docs)
        {
            var bytes = await ReadDocumentBytesAsync(doc, cancellationToken);
            var source = SourceOf(doc);
            var entryName = EntryPath(doc.Id, source, doc.FileName, "文档");
            AddEntry("文档", doc.FileName, entryName, bytes, source, category: sqlPlan.GetValueOrDefault(doc.Id).Step?.Category, itemId: doc.Id);
        }

        foreach (var artifact in artifacts)
        {
            if (string.IsNullOrWhiteSpace(artifact.Content))
            {
                continue;
            }

            var artifactSource = new DeliverySource(taskById[artifact.TaskId], null);
            var entryName = EntryPath(artifact.Id, artifactSource, GuessFileName(artifact), "产物");
            var bytes = Encoding.UTF8.GetBytes(artifact.Content!);
            AddEntry(UiText.ArtifactTypeLabel(artifact.Type), artifact.Title, entryName, bytes, artifactSource,
                artifact.Revision, sqlPlan.GetValueOrDefault(artifact.Id).Step?.Category, artifact.Id);
        }

        List<ReleaseReportTask>? releaseTasks = null;
        if (release is not null)
        {
            releaseTasks = await LoadReleaseTasksAsync(tasks, cancellationToken);
            foreach (var taskReport in releaseTasks)
            {
                IReadOnlyList<SpecItemDto> specItems = taskReport.Round is not null && reviews is not null
                    ? await reviews.GetSpecItemsAsync(taskReport.Id, taskReport.Round.Round, cancellationToken)
                    : [];
                var html = ReviewReportHtml.Task(taskReport.Name, taskReport.Round, taskReport.TestRun, specItems,
                    taskReport.PreviousRound);
                AddEntry("任务评审报告", taskReport.Name, taskReport.ReportPath, Encoding.UTF8.GetBytes(html),
                    new DeliverySource(taskById[taskReport.Id], null));
            }

            sqlScripts = sqlScripts.OrderBy(s => s.Phase switch { "deploy" => 0, "verify" => 1, _ => 2 })
                .ThenBy(s => s.Order).ToList();
            var title = $"{project?.Name ?? "未命名项目"} · {milestone.Name} · 发版总览";
            var overview = ReviewReportHtml.Release(title, now.ToUniversalTime(), milestone.AcceptedAt,
                milestone.AcceptedBy, releaseTasks, sqlScripts);
            AddEntry("版本总览", title, "index.html", Encoding.UTF8.GetBytes(overview));
            AddEntry("发布说明", "发布说明", "发布说明.md",
                Encoding.UTF8.GetBytes(BuildReleaseNotes(milestone.Name, sqlScripts, release.Notes)));
        }

        if (entries.Count == 0)
        {
            throw new GuanfuException("勾选的条目里没有能装进包的内容。");
        }

        var manifest = BuildManifest(project?.Name ?? "未命名项目", milestone, who, now, items);
        var machine = GuanfuJson.Serialize(new
        {
            project = project?.Name,
            milestone = milestone.Name,
            createdBy = who,
            createdAt = now,
            acceptance = new
            {
                accepted = milestone.AcceptedAt.HasValue,
                acceptedAt = milestone.AcceptedAt,
                acceptedBy = milestone.AcceptedBy
            },
            release = releaseTasks is null ? null : new
            {
                acceptedAt = milestone.AcceptedAt,
                acceptedBy = milestone.AcceptedBy,
                tasks = releaseTasks.Select(t => new
                {
                    taskId = t.Id, task = t.Name, report = t.ReportPath, status = t.Status,
                    reviewRound = t.Round?.Round, reviewEvidenceVersion = t.Round?.ReportEvidence?.Version,
                    revision = t.Round?.ReportEvidence?.Evidence.Revision ?? t.Round?.CommitHash,
                    baseline = t.Round?.ReportEvidence?.Evidence.Baseline,
                    testRunId = t.TestRun?.Id
                }),
                sql = sqlScripts
            },
            items = items.Select(i => new
            {
                itemId = i.ItemId,
                kind = i.Kind,
                title = i.Title,
                path = i.FileName,
                taskKey = i.TaskKey,
                taskTitle = i.TaskTitle,
                milestone = i.MilestoneName,
                sizeBytes = i.SizeBytes,
                artifactVersion = i.ArtifactVersion,
                scriptCategory = i.ScriptCategory,
                sha256 = i.Sha256
            })
        });

        var fileName = BuildFileName(release is null ? milestone.Name : $"{milestone.Name}-发版工具包", now);

        byte[] zipBytes;
        using (var buffer = new MemoryStream())
        {
            using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var (entryName, bytes) in entries)
                {
                    var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
                    await using var stream = entry.Open();
                    await stream.WriteAsync(bytes, cancellationToken);
                }

                var manifestEntry = archive.CreateEntry(ManifestFileName, CompressionLevel.Optimal);
                await using (var stream = manifestEntry.Open())
                {
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(manifest), cancellationToken);
                }

                var machineEntry = archive.CreateEntry(MachineManifestFileName, CompressionLevel.Optimal);
                await using (var stream = machineEntry.Open())
                {
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(machine), cancellationToken);
                }
            }

            zipBytes = buffer.ToArray();
        }

        var saved = await store.SaveAsync(
            milestoneId,
            fileName,
            new MemoryStream(zipBytes, writable: false),
            cancellationToken);

        // 留痕只落在任务上：打进去的东西来自哪些任务，就给哪些任务记一笔。
        // 「这个任务的产物被发进哪个包了」事后要能查得到。挂在迭代版本上的文档不是哪个活的，
        // 不往任何任务的流水里写 —— 它进没进包，看包自己的清单。
        var involvedTaskIds = releaseTasks?.Select(t => t.Id).ToList()
            ?? docs.Where(d => d.TaskId is not null).Select(d => d.TaskId!.Value)
                .Concat(artifacts.Where(a => !string.IsNullOrWhiteSpace(a.Content)).Select(a => a.TaskId))
                .Distinct()
                .ToList();

        var package = new DeliveryPackage
        {
            ProjectId = milestone.ProjectId,
            MilestoneId = milestoneId,
            FileName = fileName,
            StoredPath = saved.RelativePath,
            SizeBytes = saved.SizeBytes,
            ItemCount = items.Count,
            Items = GuanfuJson.Serialize(items),
            TaskIds = GuanfuJson.Serialize(involvedTaskIds),
            Manifest = manifest,
            WasAccepted = milestone.AcceptedAt.HasValue,
            AcceptedAt = milestone.AcceptedAt,
            AcceptedBy = milestone.AcceptedBy,
            CreatedBy = who,
            CreatedAt = now
        };

        db.DeliveryPackages.Add(package);

        // 留痕：打进去的东西来自哪些任务，就给哪些任务记一笔。
        // 「这个任务的产物被发进哪个包了」事后要能查得到。
        foreach (var taskId in involvedTaskIds)
        {
            db.StatusEvents.Add(new StatusEvent
            {
                TaskId = taskId,
                FromStatus = null,
                ToStatus = null,
                Source = TaskEventSource.Human,
                Actor = who,
                Note = $"打了一个交付包（{milestone.Name}）",
                EventType = TaskEventTypes.DeliveryPacked,
                Payload = GuanfuJson.Serialize(new
                {
                    packageId = package.Id,
                    milestoneId,
                    milestoneName = milestone.Name,
                    fileName,
                    itemCount = items.Count,
                    sizeBytes = saved.SizeBytes
                }),
                CreatedAt = now
            });
        }

        await db.SaveChangesAsync(cancellationToken);

        DeliverySource SourceOf(Document doc) =>
            doc.TaskId is Guid taskId
                ? new DeliverySource(taskById[taskId], null)
                : new DeliverySource(null, scope.MilestoneNames[doc.MilestoneId!.Value]);

        string EntryPath(Guid sourceId, DeliverySource source, string fileName, string directory)
        {
            var name = $"{source.PathPrefix}-{Sanitize(fileName)}";
            if (!sqlPlan.TryGetValue(sourceId, out var script))
            {
                return UniqueName(used, $"{directory}/{name}");
            }
            if (!IsSqlFile(name))
            {
                name += ".sql";
            }
            var category = taxonomy.Categories.First(o => o.Key == script.Step.Category);
            var path = UniqueName(used, $"sql/{script.Step.Phase}/{category.Key}/{script.Order:D3}-{name}");
            sqlScripts.Add(new PackagedSqlStep(sourceId, source.Task?.Id,
                source.Task?.Key ?? source.Task?.Title ?? "—",
                script.Step.Phase, script.Order, script.Step.Target.Trim(), path, source.MilestoneName,
                category.Key, category.Label));
            return path;
        }

        void AddEntry(string kind, string title, string path, byte[] bytes, DeliverySource? source = null,
            int? revision = null, string? category = null, Guid? itemId = null)
        {
            var task = source?.Task;
            entries.Add((path, bytes));
            items.Add(new DeliveryPackageItemDto(kind, title, path, task?.Key ?? task?.Title ?? "—", task?.Title ?? "—",
                bytes.LongLength, revision, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                source?.MilestoneName, category, itemId));
        }

        return ToDto(package, items);
    }

    public async Task<IReadOnlyList<DeliveryPackageDto>> ListAsync(
        Guid milestoneId,
        CancellationToken cancellationToken = default)
    {
        var rows = await db.DeliveryPackages.AsNoTracking()
            .Where(p => p.MilestoneId == milestoneId)
            .OrderByDescending(p => p.CreatedAt)
            .ThenByDescending(p => p.Id)
            .ToListAsync(cancellationToken);

        var scope = Scope;
        if (scope is null || scope.IsAdmin)
        {
            return rows.Select(p => ToDto(p, ParseItems(p.Items))).ToList();
        }

        var sources = rows.Select(p => (Package: p, TaskIds: ReadTaskIds(p))).ToList();
        var taskIds = sources.SelectMany(p => p.TaskIds).Distinct().ToArray();
        var visibleTaskIds = await LoadVisibleTaskIdsAsync(scope, taskIds, cancellationToken);

        return sources
            .Where(p => p.TaskIds.Length > 0 && p.TaskIds.All(visibleTaskIds.Contains))
            .Select(p => ToDto(p.Package, ParseItems(p.Package.Items)))
            .ToList();
    }

    public async Task<DeliveryPackageDto> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var row = await db.DeliveryPackages.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == id, cancellationToken)
            ?? throw new NotFoundException("交付包", id);

        await EnsureCanReadAsync(row, cancellationToken);
        return ToDto(row, ParseItems(row.Items));
    }

    public async Task<DeliveryShareDto> CreateShareAsync(
        Guid id,
        int validDays = 7,
        CancellationToken cancellationToken = default)
    {
        EnsureCanManage();
        var package = await db.DeliveryPackages
            .FirstOrDefaultAsync(p => p.Id == id, cancellationToken)
            ?? throw new NotFoundException("交付包", id);

        var token = GenerateToken();
        var now = clock.UtcNow;

        package.ShareTokenHash = Hash(token);
        package.ShareExpiresAt = now.AddDays(Math.Clamp(validDays, 1, 90));
        package.ShareRevokedAt = null;

        await db.SaveChangesAsync(cancellationToken);

        return new DeliveryShareDto(
            package.Id,
            token,
            package.ShareExpiresAt,
            package.FileName);
    }

    public async Task<bool> RevokeShareAsync(Guid id, CancellationToken cancellationToken = default)
    {
        EnsureCanManage();
        var package = await db.DeliveryPackages
            .FirstOrDefaultAsync(p => p.Id == id, cancellationToken);

        if (package is null || package.ShareTokenHash is null)
        {
            return false;
        }

        package.ShareRevokedAt = clock.UtcNow;
        await db.SaveChangesAsync(cancellationToken);

        return true;
    }

    public async Task<(string FileName, string Path)?> ResolveShareAsync(
        string? token,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var presented = Hash(token.Trim());

        var package = await db.DeliveryPackages.AsNoTracking()
            .FirstOrDefaultAsync(p => p.ShareTokenHash == presented, cancellationToken);

        if (package is null || package.ShareRevokedAt is not null)
        {
            return null;
        }

        if (package.ShareExpiresAt is DateTimeOffset expires && expires <= clock.UtcNow)
        {
            return null;
        }

        return (package.FileName, store.ResolveAbsolutePath(package.StoredPath));
    }

    public async Task<string> ResolvePathAsync(
        DeliveryPackageDto package,
        CancellationToken cancellationToken = default)
    {
        var row = await db.DeliveryPackages.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == package.Id, cancellationToken)
            ?? throw new NotFoundException("交付包", package.Id);

        await EnsureCanReadAsync(row, cancellationToken);
        return store.ResolveAbsolutePath(row.StoredPath);
    }

    private void EnsureCanManage()
    {
        if (Scope is { IsAdmin: false })
        {
            throw new GuanfuException("需要管理员权限才能打包或管理分享链接。");
        }
    }

    private async Task EnsureCanReadAsync(DeliveryPackage package, CancellationToken cancellationToken)
    {
        var scope = Scope;
        if (scope is null || scope.IsAdmin)
        {
            return;
        }

        var taskIds = ReadTaskIds(package);
        var visibleTaskIds = await LoadVisibleTaskIdsAsync(scope, taskIds, cancellationToken);

        if (taskIds.Length == 0 || !taskIds.All(visibleTaskIds.Contains))
        {
            throw new NotFoundException("交付包", package.Id);
        }
    }

    private async Task<HashSet<Guid>> LoadVisibleTaskIdsAsync(
        MemberScope scope, Guid[] taskIds, CancellationToken cancellationToken)
    {
        if (taskIds.Length == 0)
        {
            return [];
        }

        var ids = await db.Tasks.AsNoTracking()
            .VisibleTo(scope)
            .Where(t => taskIds.Contains(t.Id))
            .Select(t => t.Id)
            .ToListAsync(cancellationToken);

        return ids.ToHashSet();
    }

    // 存量包缺少完整的来源记录，只对管理员与 owner 开放。
    private static Guid[] ReadTaskIds(DeliveryPackage package)
    {
        if (package.TaskIds is null)
        {
            return [];
        }

        try
        {
            return GuanfuJson.Deserialize<Guid[]>(package.TaskIds) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private async Task<string?> DocumentHashAsync(Document doc, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(doc.StoredPath)) return null;
        try
        {
            await using var stream = File.OpenRead(documents.ResolveAbsolutePath(doc.StoredPath));
            return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private async Task<byte[]> ReadDocumentBytesAsync(Document doc, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(doc.StoredPath))
        {
            var absolute = documents.ResolveAbsolutePath(doc.StoredPath);
            try
            {
                return await File.ReadAllBytesAsync(absolute, cancellationToken);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // 原件可能在查看候选项和生成包之间被移走。
            }
        }

        throw new GuanfuException($"无法打包：所选文档《{doc.FileName}》的原件缺失。请恢复原件或取消勾选后重试。");
    }

    /// <summary>这个迭代版本的打包范围：它自己 + 子里程碑，以及这些里程碑下（看得见的）任务。</summary>
    private async Task<DeliveryScope> LoadScopeAsync(Guid milestoneId, CancellationToken cancellationToken)
    {
        var milestones = await db.Milestones.AsNoTracking()
            .Select(m => new { m.Id, m.ParentId, m.Name })
            .ToListAsync(cancellationToken);
        var byId = milestones.ToDictionary(m => m.Id);
        var children = milestones.ToLookup(m => m.ParentId);

        // 从这个迭代版本往下走：它自己 + 子里程碑 + 子里程碑的子里程碑……
        var scope = new Dictionary<Guid, string>();
        var pending = new Queue<Guid>();
        pending.Enqueue(milestoneId);

        while (pending.Count > 0)
        {
            var current = pending.Dequeue();
            if (!byId.TryGetValue(current, out var row) || !scope.TryAdd(row.Id, row.Name))
            {
                continue;
            }

            foreach (var child in children[current])
            {
                pending.Enqueue(child.Id);
            }
        }

        // 可见性：候选池只能圈**看得见**的活 ——
        // 否则成员能把别人的产物打进交付包发出去。
        var milestoneIds = scope.Keys.ToList();
        var tasks = await db.Tasks.AsNoTracking()
            .VisibleTo(Scope)
            .Where(t => t.MilestoneId != null && milestoneIds.Contains(t.MilestoneId!.Value))
            .Where(t => !t.IsArchived)
            .ToListAsync(cancellationToken);

        // 按编号排给清单看：要按数字的大小（REQ-999 在 REQ-1000 前面），
        // 这个比较翻译不成 SQL，所以取回来在内存里排。候选池只有一个迭代那么大。
        tasks.Sort((a, b) => TaskKeys.Compare(a.Key, b.Key));
        return new DeliveryScope(tasks, scope);
    }

    private static bool IsSqlFile(string name) => name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase);

    private static bool IsSqlArtifact(Artifact artifact) =>
        artifact.Type == ArtifactType.SqlScript || IsSqlFile(GuessFileName(artifact));

    private static Dictionary<Guid, (ReleaseSqlStep Step, int Order)> BuildSqlPlan(
        ReleasePackageOptions? release, IReadOnlyList<Document> documents, IReadOnlyList<Artifact> artifacts,
        ReleaseScriptTaxonomy taxonomy)
    {
        var plan = new Dictionary<Guid, (ReleaseSqlStep Step, int Order)>();
        if (release is null)
        {
            return plan;
        }

        var sqlNames = documents.Where(d => IsSqlFile(d.FileName)).Select(d => (d.Id, d.FileName))
            .Concat(artifacts.Where(IsSqlArtifact).Select(a => (a.Id, a.Title)))
            .ToDictionary(entry => entry.Id, entry => entry.Item2);
        var revisions = artifacts.ToDictionary(a => a.Id, a => a.Revision);
        var ranks = taxonomy.Categories.Select((category, rank) => (category.Key, rank))
            .ToDictionary(o => o.Key, o => o.rank, StringComparer.Ordinal);
        var steps = release.SqlSteps ?? [];
        var seen = new HashSet<Guid>();
        foreach (var step in steps)
        {
            if (step is null || !sqlNames.TryGetValue(step.ItemId, out var name) ||
                step.Phase is not ("deploy" or "verify" or "rollback") ||
                string.IsNullOrWhiteSpace(step.Target) || step.Target.Length > 200)
            {
                throw new GuanfuException("SQL 清单只能引用本次打包的脚本，每项须填写阶段和目标数据库。");
            }
            if (step.Category is null || !ranks.ContainsKey(step.Category))
            {
                throw new GuanfuException($"SQL 脚本「{name}」需要选择有效的项目分类。");
            }
            if (step.ArtifactVersion is int version && revisions.GetValueOrDefault(step.ItemId) != version)
            {
                throw new GuanfuException("SQL 产物版本已更新，请刷新候选池并重新确认脚本内容。");
            }
            if (!seen.Add(step.ItemId))
            {
                throw new GuanfuException("SQL 清单里有重复的脚本。");
            }
        }

        if (seen.Count != sqlNames.Count)
        {
            var missing = sqlNames.Where(entry => !seen.Contains(entry.Key)).Take(10).Select(entry => entry.Value);
            throw new GuanfuException($"请为这些 SQL 确认分类、阶段和目标数据库：{string.Join("、", missing)}。");
        }

        foreach (var phase in steps.GroupBy(step => step.Phase))
        {
            IEnumerable<ReleaseSqlStep> ordered = phase.OrderBy(step => ranks[step.Category!]);
            if (phase.Key == "rollback" && taxonomy.ReverseRollback)
            {
                ordered = ordered.Reverse();
            }

            var order = 0;
            foreach (var step in ordered)
            {
                plan.Add(step.ItemId, (step, ++order));
            }
        }

        if (release.Notes?.Length > 32_000)
        {
            throw new GuanfuException("发布说明最多 32000 字符。");
        }

        return plan;
    }

    private async Task<List<ReleaseReportTask>> LoadReleaseTasksAsync(
        IReadOnlyList<TaskItem> tasks, CancellationToken cancellationToken)
    {
        var taskIds = tasks.Select(t => t.Id).ToList();
        var rounds = await db.ReviewRounds.AsNoTracking().Include(r => r.Items)
            .Where(r => taskIds.Contains(r.TaskId))
            .Where(r => db.ReviewRounds.Count(next => next.TaskId == r.TaskId && next.Round > r.Round) < 2)
            .OrderByDescending(r => r.Round).ToListAsync(cancellationToken);
        var roundsByTask = rounds.ToLookup(r => r.TaskId);
        var tests = await db.TestRuns.AsNoTracking().Where(t => taskIds.Contains(t.TaskId))
            .GroupBy(t => t.TaskId)
            .Select(group => group.OrderByDescending(t => t.ReportedAt).ThenByDescending(t => t.Id).First())
            .ToListAsync(cancellationToken);
        var testsByTask = tests.ToDictionary(t => t.TaskId);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return tasks.Select(t =>
        {
            var taskRounds = roundsByTask[t.Id].Select(r => ReviewService.ToDto(r)).ToList();
            return new ReleaseReportTask(t.Id, $"{t.Key} {t.Title}".Trim(), t.Status.ToString(),
                UniqueName(paths, $"reports/{Prefix(t)}.html"),
                taskRounds.FirstOrDefault(), testsByTask.GetValueOrDefault(t.Id), taskRounds.ElementAtOrDefault(1));
        }).ToList();
    }

    private static string BuildReleaseNotes(
        string milestone, IReadOnlyList<PackagedSqlStep> scripts, string? notes)
    {
        var text = new StringBuilder().AppendLine($"# {milestone} · 发布说明").AppendLine();
        if (!string.IsNullOrWhiteSpace(notes))
        {
            text.AppendLine(notes.Trim()).AppendLine();
        }

        text.AppendLine("## 发布步骤").AppendLine()
            .AppendLine("1. 打开 index.html，核对版本验收状态、任务评审、测试和数据库变更。")
            .AppendLine("2. 按团队发布流程核对目标环境、备份和回滚条件，再按清单执行上线步骤。")
            .AppendLine("3. 核对上线结果，执行核验步骤，记录结果。")
            .AppendLine("4. 触发回滚条件时，按确认的回滚清单和团队恢复流程处理。")
            .AppendLine()
            .AppendLine("## SQL 执行清单").AppendLine()
            .AppendLine("| 阶段 | 顺序 | 分类 | 目标数据库 | 来源 | 路径 |")
            .AppendLine("| --- | --- | --- | --- | --- | --- |");
        foreach (var step in scripts)
        {
            text.AppendLine($"| {ReviewReportHtml.Phase(step.Phase)} | {step.Order} | {Escape(step.CategoryLabel)} | {Escape(step.Target)} | {Escape(UiText.DeliverySource(step.TaskKey, step.MilestoneName))} | {Escape(step.Path)} |");
        }
        if (scripts.Count == 0)
        {
            text.AppendLine().AppendLine("此包没有纳入 SQL。");
        }
        else if (!scripts.Any(s => s.Phase == "rollback"))
        {
            text.AppendLine().AppendLine("此包未附回滚脚本。发布前请确认恢复方式。");
        }

        return text.ToString();
    }

    private static string BuildManifest(
        string projectName,
        Milestone milestone,
        string who,
        DateTimeOffset now,
        IReadOnlyList<DeliveryPackageItemDto> items)
    {
        var sb = new StringBuilder();

        sb.AppendLine("# 交付清单");
        sb.AppendLine();
        sb.AppendLine($"- 项目：{projectName}");
        sb.AppendLine($"- 迭代版本：{milestone.Name}");
        sb.AppendLine($"- 打包时间：{now.ToLocalTime():yyyy-MM-dd HH:mm}");
        sb.AppendLine($"- 打包人：{who}");
        sb.AppendLine($"- 打包时验收状态：{(milestone.AcceptedAt.HasValue ? "已验收" : "未验收")}");
        if (milestone.AcceptedAt is { } acceptedAt)
        {
            sb.AppendLine($"- 验收时间：{acceptedAt.ToLocalTime():yyyy-MM-dd HH:mm}");
            sb.AppendLine($"- 验收人：{milestone.AcceptedBy ?? "—"}");
        }
        sb.AppendLine($"- 条目数：{items.Count}");
        sb.AppendLine();
        sb.AppendLine("| 类别 | 名称 | 包内路径 | 来源 | 大小（字节） |");
        sb.AppendLine("|---|---|---|---|---|");

        foreach (var item in items)
        {
            sb.AppendLine($"| {item.Kind} | {Escape(item.Title)} | {item.FileName} | {Escape(UiText.DeliverySource(item.TaskKey, item.MilestoneName))} | {item.SizeBytes} |");
        }

        sb.AppendLine();
        sb.AppendLine("> 本清单与包同时生成；包是打包那一刻的快照，之后的改动不会自动进去。");

        return sb.ToString();
    }

    private static string BuildFileName(string milestoneName, DateTimeOffset now)
    {
        var safe = Sanitize(milestoneName);
        return $"{safe}-{now:yyyyMMdd-HHmm}.zip";
    }

    private static string Prefix(TaskItem task)
    {
        var key = string.IsNullOrWhiteSpace(task.Key) ? "任务" : task.Key;
        return Sanitize(key);
    }

    /// <summary>产物在包里的文件名：标题 + 原来的扩展名（脚本类要保留 .sql 才好认）。</summary>
    private static string GuessFileName(Artifact artifact)
    {
        var title = string.IsNullOrWhiteSpace(artifact.Title) ? "产物" : artifact.Title.Trim();

        if (!string.IsNullOrWhiteSpace(artifact.ExternalPath))
        {
            var external = Path.GetFileName(artifact.ExternalPath);
            if (!string.IsNullOrWhiteSpace(external))
            {
                var extension = Path.GetExtension(external);
                if (!string.IsNullOrEmpty(extension) && !title.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                {
                    return title + extension;
                }
            }
        }

        return title;
    }

    private static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(name.Length);

        foreach (var ch in name)
        {
            builder.Append(invalid.Contains(ch) || char.IsControl(ch) || "<>:\"/\\|?*".Contains(ch) ? '_' : ch);
        }

        var cleaned = builder.ToString().Trim().TrimEnd('.');
        return cleaned.Length == 0 ? "未命名" : cleaned;
    }

    private static string UniqueName(HashSet<string> used, string name)
    {
        if (used.Add(name))
        {
            return name;
        }

        var directory = Path.GetDirectoryName(name) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);

        for (var i = 2; i < 1000; i++)
        {
            var candidate = string.IsNullOrEmpty(directory)
                ? $"{stem}-{i}{extension}"
                : $"{directory.Replace('\\', '/')}/{stem}-{i}{extension}";

            if (used.Add(candidate))
            {
                return candidate;
            }
        }

        throw new GuanfuException("文件名冲突太多，打包中止。");
    }

    private static string Escape(string? text) =>
        (text ?? string.Empty).Replace("|", "\\|").Replace("\n", " ");

    private static IReadOnlyList<DeliveryPackageItemDto> ParseItems(string json)
    {
        try
        {
            var items = GuanfuJson.Deserialize<List<DeliveryPackageItemDto>>(json);
            return items ?? [];
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>生成分享令牌（32 字节随机 → base64url）。</summary>
    private static string GenerateToken()
    {
        var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    /// <summary>分享令牌的哈希（库里只存它）。</summary>
    private static string Hash(string token) =>
        Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));

    private static DeliveryPackageDto ToDto(
        DeliveryPackage package,
        IReadOnlyList<DeliveryPackageItemDto> items) => new(
        package.Id,
        package.ProjectId,
        package.MilestoneId,
        package.FileName,
        package.SizeBytes,
        package.ItemCount,
        items,
        package.Manifest,
        package.CreatedBy,
        package.CreatedAt,
        package.ShareExpiresAt,
        package.ShareRevokedAt,
        package.WasAccepted,
        package.AcceptedAt,
        package.AcceptedBy);
}
