using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Guanfu.Application;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;

namespace Guanfu.Tests;

/// <summary>
/// 归档交付线。
///
/// 三件事：
/// ① 产物能改，改完留版本（人改 AI 写的脚本是常态）；
/// ② 产物与文档的类别说人话（SQL 脚本、交付文件）；
/// ③ 迭代版本能勾选打包，交付物是**一个 zip + 一份清单**。
/// </summary>
public sealed class ArchiveDeliveryTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "wb-delivery-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            TestDirectory.Delete(_root);
        }
    }

    /// <summary>文档原件的落盘（测试用真实文件，好让打包能真的读到字节）。</summary>
    private sealed class TempDocumentStore(string root) : IDocumentStore
    {
        public async Task<StoredFile> SaveAsync(
            Guid taskId,
            string fileName,
            Stream content,
            CancellationToken cancellationToken = default)
        {
            var dir = Path.Combine(root, taskId.ToString());
            Directory.CreateDirectory(dir);

            var path = Path.Combine(dir, fileName);
            await using (var target = File.Create(path))
            {
                await content.CopyToAsync(target, cancellationToken);
            }

            return new StoredFile(Path.Combine(taskId.ToString(), fileName), new FileInfo(path).Length);
        }

        public string ResolveAbsolutePath(string relativePath) => Path.Combine(root, relativePath);

        public bool Exists(string relativePath) => File.Exists(Path.Combine(root, relativePath));
    }

    /// <summary>交付包的落盘（测试用真实目录，打出来的 zip 能解开验）。</summary>
    private sealed class TempPackageStore(string root) : IDeliveryPackageStore
    {
        public async Task<StoredFile> SaveAsync(
            Guid milestoneId,
            string fileName,
            Stream content,
            CancellationToken cancellationToken = default)
        {
            var dir = Path.Combine(root, milestoneId.ToString());
            Directory.CreateDirectory(dir);

            var path = Path.Combine(dir, fileName);
            await using (var target = File.Create(path))
            {
                await content.CopyToAsync(target, cancellationToken);
            }

            return new StoredFile(Path.Combine(milestoneId.ToString(), fileName), new FileInfo(path).Length);
        }

        public string ResolveAbsolutePath(string relativePath) => Path.Combine(root, relativePath);
    }

    private static Stream Text(string value) => new MemoryStream(Encoding.UTF8.GetBytes(value));

    private DocumentService NewDocuments(GuanfuTestHost host, IDocumentStore store) =>
        new(host.Db, new Documents.DocumentParserRegistry([new Documents.MarkdownDocumentParser()]), store, host.Clock);

    private static async Task<DocumentDto> UploadAsync(
        DocumentService documents, DocumentOwner owner, string fileName, string content)
    {
        using var stream = Text(content);
        return await documents.UploadToAsync(owner, fileName, stream);
    }

    // ---- 产物：能改，改完留版本 ----

    [Fact]
    public async Task 改了产物会多一版并留下痕迹()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var task = await host.Tasks.CreateAsync(project.Id, "写脚本的活");

        await host.Tasks.AddArtifactAsync(
            task.Id, ArtifactType.SqlScript, "建表.sql", "SELECT 1;");

        var artifacts = new ArtifactService(host.Db, host.Clock);

        var updated = await artifacts.UpdateAsync(
            task.Id,
            (await artifacts.ListAsync(task.Id)).Single().Id,
            "建表.sql",
            "SELECT 2;",
            "张三",
            "生产库要改字段名");

        Assert.Equal(2, updated.Revision);
        Assert.Equal("张三", updated.EditedBy);
        Assert.NotNull(updated.UpdatedAt);

        // 原来的那一版还在历史里 —— 改不能抹掉过去
        var revisions = await artifacts.ListRevisionsAsync(task.Id, updated.Id);
        Assert.Equal(2, revisions.Count);
        Assert.Contains(revisions, r => r.Version == 1 && r.Content == "SELECT 1;");
        Assert.Contains(revisions, r => r.Version == 2 && r.Content == "SELECT 2;");

        // 流水里也留了一笔
        var events = host.Db.StatusEvents
            .Where(e => e.TaskId == task.Id && e.EventType == TaskEventTypes.ArtifactUpdated)
            .ToList();

        var evt = Assert.Single(events);
        Assert.Equal("张三", evt.Actor);
        Assert.Contains("建表.sql", evt.Payload ?? string.Empty);
    }

    [Fact]
    public async Task 内容没变就不多一版()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var task = await host.Tasks.CreateAsync(project.Id, "写脚本的活");

        await host.Tasks.AddArtifactAsync(task.Id, ArtifactType.SqlScript, "a.sql", "SELECT 1;");

        var artifacts = new ArtifactService(host.Db, host.Clock);
        var artifact = (await artifacts.ListAsync(task.Id)).Single();

        var updated = await artifacts.UpdateAsync(task.Id, artifact.Id, "a.sql", "SELECT 1;", "张三", null);

        Assert.Equal(1, updated.Revision);
    }

    [Fact]
    public async Task 内存里拿到的旧值不会把版本号算错()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var task = await host.Tasks.CreateAsync(project.Id, "写脚本的活");

        await host.Tasks.AddArtifactAsync(task.Id, ArtifactType.SqlScript, "a.sql", "SELECT 1;");

        // 模拟「页面早就加载过、实体一直在跟踪里」：
        // 库里已经是第 5 版，内存里那份还是第 1 版。
        await host.Db.Database.ExecuteSqlRawAsync(
            "UPDATE artifacts SET Revision = 5, Content = 'SELECT 5;'");

        var artifacts = new ArtifactService(host.Db, host.Clock);
        var artifact = (await artifacts.ListAsync(task.Id)).Single();

        var updated = await artifacts.UpdateAsync(
            task.Id, artifact.Id, "a.sql", "SELECT 6;", "张三", null);

        // 版本号要接着库里那份走（5 → 6），不能从旧值接着算
        Assert.Equal(6, updated.Revision);
        Assert.Equal("SELECT 6;", updated.Content);

        var revisions = await artifacts.ListRevisionsAsync(task.Id, artifact.Id);
        Assert.Single(revisions, r => r.Version == 5 && r.Content == "SELECT 5;");
    }

    // ---- 类别说人话 ----

    [Fact]
    public void 产物类型认中文说法()
    {
        Assert.True(UiText.TryParseArtifactType("SQL 脚本", out var type));
        Assert.Equal(ArtifactType.SqlScript, type);

        Assert.True(UiText.TryParseArtifactType("SqlScript", out var named));
        Assert.Equal(ArtifactType.SqlScript, named);

        Assert.False(UiText.TryParseArtifactType("不存在的东西", out _));
        Assert.Equal("SQL 脚本", UiText.ArtifactTypeLabel(ArtifactType.SqlScript));
    }

    [Fact]
    public void 脚本文件被归成交付文件()
    {
        Assert.Equal("delivery", DocumentService.GuessKind("变更脚本.sql"));
        Assert.Equal("delivery", DocumentService.GuessKind("deploy.sh"));
        Assert.Equal("prd", DocumentService.GuessKind("订单 PRD.md"));
    }

    [Fact]
    public void 交付文件是文档类别之一()
    {
        Assert.Contains(DocumentKinds.Delivery, DocumentKinds.All);
        Assert.Equal("交付文件", UiText.DocumentKind(DocumentKinds.Delivery));
    }

    [Fact]
    public async Task 打包前按来源与内容区分修改移除新增并兼容旧包()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("比较测试");
        var milestone = await host.Milestones.CreateAsync(project.Id, "版本");
        var task = await host.Tasks.CreateAsync(project.Id, "脚本");
        await host.Milestones.AssignTaskAsync(task.Id, milestone.Id);
        await host.Tasks.AddArtifactAsync(task.Id, ArtifactType.SqlScript, "a.sql", "SELECT 1");
        await host.Tasks.AddArtifactAsync(task.Id, ArtifactType.SqlScript, "b.sql", "SELECT 2");
        var delivery = new DeliveryPackageService(host.Db, new TempDocumentStore(_root),
            new TempPackageStore(_root), host.Clock);
        var candidates = (await delivery.ListCandidatesAsync(milestone.Id)).Candidates;
        var package = await delivery.CreateAsync(milestone.Id, candidates.Select(i => i.ItemId).ToList());
        Assert.All(package.Items, i => Assert.NotNull(i.ItemId));
        var a = candidates.Single(i => i.Title == "a.sql");
        var artifacts = new ArtifactService(host.Db, host.Clock);
        await artifacts.UpdateAsync(task.Id, a.ItemId, null, "SELECT 3", "owner", "改脚本");
        var refreshed = (await delivery.ListCandidatesAsync(milestone.Id)).Candidates;
        var edited = refreshed.Single(i => i.ItemId == a.ItemId);
        Assert.NotEqual(a.Sha256, edited.Sha256);
        Assert.Contains(DeliveryComparison.Compare(refreshed, package), i => i.Title == "a.sql" && i.Change == "modified");
        var c = a with { ItemId = Guid.NewGuid(), Title = "c.sql" };
        var changes = DeliveryComparison.Compare([a with { Sha256 = "changed", ArtifactVersion = 2 }, c], package);
        Assert.Contains(changes, i => i.Title == "a.sql" && i.Change == "modified");
        Assert.Contains(changes, i => i.Title == "b.sql" && i.Change == "removed");
        Assert.Contains(changes, i => i.Title == "c.sql" && i.Change == "added");
        Assert.All(DeliveryComparison.Compare(candidates, package), i => Assert.Equal("unchanged", i.Change));
        var legacy = package with { Items = package.Items.Select(i => i with { ItemId = null, Sha256 = null }).ToList() };
        Assert.All(DeliveryComparison.Compare(candidates, legacy), i => Assert.Equal("unknown", i.Change));
    }

    // ---- 打包交付 ----

    [Fact]
    public async Task 勾选之后打出一个包和一份清单()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12 月版本");

        var task = await host.Tasks.CreateAsync(project.Id, "写脚本的活");
        await host.Milestones.AssignTaskAsync(task.Id, milestone.Id);

        await host.Tasks.AddArtifactAsync(
            task.Id, ArtifactType.SqlScript, "建表.sql", "CREATE TABLE t(id int);");

        var registry = new Documents.DocumentParserRegistry([new Documents.MarkdownDocumentParser()]);
        var documents = new DocumentService(host.Db, registry, new TempDocumentStore(_root), host.Clock);
        await documents.UploadAsync(task.Id, "发布说明.md", Text("# 发布说明\n\n- 上线时间\n"));

        var delivery = new DeliveryPackageService(
            host.Db, new TempDocumentStore(_root), new TempPackageStore(_root), host.Clock);

        // 候选池：文档与产物都在
        var candidates = await delivery.ListCandidatesAsync(milestone.Id);
        Assert.Equal(2, candidates.Candidates.Count);
        Assert.Contains(candidates.Candidates, c => c.Kind == "document");
        Assert.Contains(candidates.Candidates, c => c.Kind == "artifact" && c.Title == "建表.sql");

        // 勾两项打包
        var package = await delivery.CreateAsync(
            milestone.Id,
            candidates.Candidates.Select(c => c.ItemId).ToList(),
            "李四");

        Assert.Equal(2, package.ItemCount);
        Assert.Equal("李四", package.CreatedBy);
        Assert.NotNull(package.Manifest);
        Assert.Contains("12 月版本", package.Manifest);
        Assert.Contains("建表.sql", package.Manifest);

        // 包真的落盘了，能解开
        var path = await delivery.ResolvePathAsync(package);
        Assert.True(File.Exists(path));

        using (var archive = ZipFile.OpenRead(path))
        {
            var names = archive.Entries.Select(e => e.FullName).ToList();

            Assert.Contains("清单.md", names);
            Assert.Contains("manifest.json", names);
            Assert.Contains(names, n => n.EndsWith("建表.sql", StringComparison.Ordinal));
            Assert.Contains(names, n => n.EndsWith("发布说明.md", StringComparison.Ordinal));

            var manifest = archive.GetEntry("清单.md")!;
            using var reader = new StreamReader(manifest.Open());
            var text = await reader.ReadToEndAsync();
            Assert.Contains("李四", text);
        }

        // 打包记录落在账上
        var stored = host.Db.DeliveryPackages.Single();
        Assert.Equal(2, stored.ItemCount);
        Assert.Equal(milestone.Id, stored.MilestoneId);

        // 涉及的活都留了一笔痕迹
        var events = host.Db.StatusEvents
            .Where(e => e.EventType == TaskEventTypes.DeliveryPacked)
            .ToList();

        Assert.Single(events);
        Assert.Equal(task.Id, events[0].TaskId);
    }

    [Fact]
    public async Task 挂在迭代版本上的文档进候选池也能打包()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12 月版本");
        var sub = await host.Milestones.CreateAsync(project.Id, "登录功能", parentId: milestone.Id);
        var other = await host.Milestones.CreateAsync(project.Id, "1 月版本");

        var task = await host.Tasks.CreateAsync(project.Id, "写脚本的活", milestoneId: milestone.Id);
        await host.Tasks.AddArtifactAsync(task.Id, ArtifactType.SqlScript, "建表.sql", "CREATE TABLE t(id int);");

        var store = new TempDocumentStore(_root);
        var documents = NewDocuments(host, store);
        await UploadAsync(documents, DocumentOwner.OfMilestone(milestone.Id), "需求文档.md", "# 需求\n\n要做登录。");
        await UploadAsync(documents, DocumentOwner.OfMilestone(sub.Id), "接口说明.md", "# 接口\n\nPOST /login");
        var projectDoc = await UploadAsync(documents, DocumentOwner.OfProject(project.Id), "架构说明.md", "# 架构");
        await UploadAsync(documents, DocumentOwner.OfMilestone(other.Id), "别的版本.md", "# 别的");
        await UploadAsync(documents, DocumentOwner.OfTask(task.Id), "发布说明.md", "# 发布说明");

        var delivery = new DeliveryPackageService(host.Db, store, new TempPackageStore(_root), host.Clock);

        // 候选池：迭代版本上的（含子里程碑）排最前，任务自己的在后；
        // 挂在项目上的（不分迭代）和别的版本上的都不在。
        // 两篇是同一时刻传上去的（测试里的时钟不走），先后按文件名定 —— 只按时间排的话并列的几篇是随机的
        var candidates = await delivery.ListCandidatesAsync(milestone.Id);
        Assert.Equal(
            ["接口说明.md", "需求文档.md", "发布说明.md", "建表.sql"],
            candidates.Candidates.Select(c => c.Title).ToList());

        var byTitle = candidates.Candidates.ToDictionary(c => c.Title);
        var shared = byTitle["需求文档.md"];
        Assert.Equal("—", shared.TaskKey);
        Assert.Equal("—", shared.TaskTitle);
        Assert.Equal("12 月版本", shared.MilestoneName);
        Assert.Equal("登录功能", byTitle["接口说明.md"].MilestoneName);
        Assert.Equal(task.Key, byTitle["发布说明.md"].TaskKey);
        Assert.Null(byTitle["发布说明.md"].MilestoneName);

        // 挂在项目上的文档勾了也不算 —— 它不属于任何一个版本的交付包
        var refused = await Assert.ThrowsAsync<GuanfuException>(
            () => delivery.CreateAsync(milestone.Id, [projectDoc.Id], "李四"));
        Assert.Contains("不属于这个迭代版本", refused.Message);
        Assert.Empty(await host.Db.DeliveryPackages.ToListAsync());

        // 勾上迭代版本上的、子里程碑上的和任务自己的
        var package = await delivery.CreateAsync(
            milestone.Id,
            candidates.Candidates.Select(c => c.ItemId).ToList(),
            "李四");

        Assert.Equal(4, package.ItemCount);
        Assert.Contains("| 类别 | 名称 | 包内路径 | 来源 | 大小（字节） |", package.Manifest);
        Assert.Contains("| 文档 | 需求文档.md | 文档/12 月版本-需求文档.md | 迭代版本 · 12 月版本 |", package.Manifest);
        Assert.Contains("| 文档 | 接口说明.md | 文档/登录功能-接口说明.md | 迭代版本 · 登录功能 |", package.Manifest);
        Assert.Contains($"| {task.Key} |", package.Manifest);

        var path = await delivery.ResolvePathAsync(package);
        using (var archive = ZipFile.OpenRead(path))
        {
            var names = archive.Entries.Select(e => e.FullName).ToList();
            Assert.Contains("文档/12 月版本-需求文档.md", names);
            Assert.Contains("文档/登录功能-接口说明.md", names);
            Assert.Contains(names, n => n.StartsWith("文档/", StringComparison.Ordinal) && n.EndsWith("-发布说明.md", StringComparison.Ordinal));
            Assert.Contains(names, n => n.StartsWith("产物/", StringComparison.Ordinal) && n.EndsWith("-建表.sql", StringComparison.Ordinal));

            // 机器清单：挂在迭代版本上的文档没有任务，改带 milestone；任务自己的那格是 null
            using var reader = new StreamReader(archive.GetEntry("manifest.json")!.Open());
            using var json = JsonDocument.Parse(await reader.ReadToEndAsync());
            var items = json.RootElement.GetProperty("items").EnumerateArray().ToList();

            var sharedItem = items.Single(i => i.GetProperty("title").GetString() == "需求文档.md");
            Assert.Equal("—", sharedItem.GetProperty("taskKey").GetString());
            Assert.Equal("12 月版本", sharedItem.GetProperty("milestone").GetString());

            var taskItem = items.Single(i => i.GetProperty("title").GetString() == "发布说明.md");
            Assert.Equal(task.Key, taskItem.GetProperty("taskKey").GetString());
            Assert.Equal(JsonValueKind.Null, taskItem.GetProperty("milestone").ValueKind);
        }

        // 来源任务只有那一个：挂在迭代版本上的文档不是哪个活的，不往任何任务的流水里写
        var stored = host.Db.DeliveryPackages.Single();
        Assert.Equal([task.Id], GuanfuJson.Deserialize<Guid[]>(stored.TaskIds!) ?? []);

        var events = host.Db.StatusEvents
            .Where(e => e.EventType == TaskEventTypes.DeliveryPacked)
            .ToList();

        Assert.Single(events);
        Assert.Equal(task.Id, events[0].TaskId);

        // 清单与包同时生成：之后列出来的包，条目还认得自己挂在哪个迭代版本上
        var listed = Assert.Single(await delivery.ListAsync(milestone.Id));
        Assert.Equal("12 月版本", listed.Items.Single(i => i.Title == "需求文档.md").MilestoneName);
    }

    [Fact]
    public async Task 普通交付包记录打包时验收状态且不随撤销验收改变()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var milestone = await host.Milestones.CreateAsync(project.Id, "测试版本");
        var store = new TempDocumentStore(_root);
        var documents = NewDocuments(host, store);
        var doc = await UploadAsync(documents, DocumentOwner.OfMilestone(milestone.Id), "需求.md", "# 需求");
        var delivery = new DeliveryPackageService(host.Db, store, new TempPackageStore(_root), host.Clock);

        var preview = await delivery.CreateAsync(milestone.Id, [doc.Id]);
        Assert.Equal(false, preview.WasAccepted);
        Assert.Contains("未验收", preview.Manifest);

        host.Clock.Advance(TimeSpan.FromMinutes(2));
        await host.Milestones.AcceptAsync(milestone.Id, "验收人");
        var accepted = await delivery.CreateAsync(milestone.Id, [doc.Id]);
        await host.Milestones.UnacceptAsync(milestone.Id);

        var history = await delivery.GetAsync(accepted.Id);
        Assert.Equal(true, history.WasAccepted);
        Assert.Equal("验收人", history.AcceptedBy);
        Assert.NotNull(history.AcceptedAt);
        Assert.Contains("已验收", history.Manifest);

        using var zip = ZipFile.OpenRead(await delivery.ResolvePathAsync(history));
        using var machine = JsonDocument.Parse(zip.GetEntry("manifest.json")!.Open());
        Assert.True(machine.RootElement.GetProperty("acceptance").GetProperty("accepted").GetBoolean());
        using var reader = new StreamReader(zip.GetEntry("清单.md")!.Open());
        Assert.Contains("验收人", await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task 只有迭代版本上的文档没有任务也能打包()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12 月版本");

        var store = new TempDocumentStore(_root);
        var documents = NewDocuments(host, store);
        await UploadAsync(documents, DocumentOwner.OfMilestone(milestone.Id), "需求文档.md", "# 需求\n\n还没拆任务。");

        var delivery = new DeliveryPackageService(host.Db, store, new TempPackageStore(_root), host.Clock);

        // 任务还没拆出来，候选池里就只有迭代版本上的文档
        var candidate = Assert.Single((await delivery.ListCandidatesAsync(milestone.Id)).Candidates);
        Assert.Equal("需求文档.md", candidate.Title);

        var package = await delivery.CreateAsync(milestone.Id, [candidate.ItemId], "李四");

        Assert.Equal(1, package.ItemCount);
        var item = Assert.Single(package.Items);
        Assert.Equal("文档/12 月版本-需求文档.md", item.FileName);
        Assert.Equal("迭代版本 · 12 月版本", UiText.DeliverySource(item.TaskKey, item.MilestoneName));

        // 没有任务就没有留痕可写
        var stored = host.Db.DeliveryPackages.Single();
        Assert.Empty(GuanfuJson.Deserialize<Guid[]>(stored.TaskIds!) ?? []);
        Assert.Empty(host.Db.StatusEvents.Where(e => e.EventType == TaskEventTypes.DeliveryPacked).ToList());
    }

    [Fact]
    public async Task 发版包里挂在迭代版本上的SQL脚本能排进清单()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12 月版本");
        await host.Tasks.CreateAsync(project.Id, "迁移任务", milestoneId: milestone.Id);

        var store = new TempDocumentStore(_root);
        var documents = NewDocuments(host, store);
        var script = await UploadAsync(
            documents, DocumentOwner.OfMilestone(milestone.Id), "升级脚本.sql", "ALTER TABLE t ADD c int;");

        var delivery = new DeliveryPackageService(host.Db, store, new TempPackageStore(_root), host.Clock);

        var candidate = Assert.Single((await delivery.ListCandidatesAsync(milestone.Id)).Candidates);
        Assert.True(candidate.IsSql);

        var package = await delivery.CreateAsync(
            milestone.Id,
            [script.Id],
            "李四",
            release: new ReleasePackageOptions([new ReleaseSqlStep(script.Id, "deploy", "测试库", Category: "ddl")]));

        var path = await delivery.ResolvePathAsync(package);
        using var archive = ZipFile.OpenRead(path);
        var names = archive.Entries.Select(e => e.FullName).ToList();
        Assert.Contains(names, n => n.StartsWith("sql/deploy/", StringComparison.Ordinal) && n.EndsWith("-升级脚本.sql", StringComparison.Ordinal));

        // 发布说明和机器清单里都说得清它是哪个版本的
        using (var reader = new StreamReader(archive.GetEntry("发布说明.md")!.Open()))
        {
            Assert.Contains("| 上线 | 1 | 结构变更 | 测试库 | 迭代版本 · 12 月版本 |", await reader.ReadToEndAsync());
        }

        using (var reader = new StreamReader(archive.GetEntry("manifest.json")!.Open()))
        {
            using var json = JsonDocument.Parse(await reader.ReadToEndAsync());
            var step = json.RootElement.GetProperty("release").GetProperty("sql")[0];
            Assert.Equal(JsonValueKind.Null, step.GetProperty("taskId").ValueKind);
            Assert.Equal("12 月版本", step.GetProperty("milestoneName").GetString());
        }
    }

    [Fact]
    public async Task 发版自动收集SQL并按自定义分类生成正反顺序和清单()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        await host.Projects.UpdateConfigAsync(project.Id, releaseScriptTaxonomy:
            new ReleaseScriptTaxonomy([new("schema", "架构升级"), new("seed", "初始数据")]));
        var milestone = await host.Milestones.CreateAsync(project.Id, "12 月版本");
        var task = await host.Tasks.CreateAsync(project.Id, "迁移", milestoneId: milestone.Id);

        var deploySchema = await host.Tasks.AddArtifactAsync(task.Id, ArtifactType.SqlScript, "建表.sql", "CREATE TABLE t (id int);");
        var deploySeed = await host.Tasks.AddArtifactAsync(task.Id, ArtifactType.SqlScript, "插入.sql", "INSERT INTO t VALUES (1);");
        var rollbackSchema = await host.Tasks.AddArtifactAsync(task.Id, ArtifactType.SqlScript, "删表.sql", "DROP TABLE t;");
        var rollbackSeed = await host.Tasks.AddArtifactAsync(task.Id, ArtifactType.SqlScript, "撤数据.sql", "DELETE FROM t WHERE id = 1;");
        var delivery = new DeliveryPackageService(
            host.Db, new TempDocumentStore(_root), new TempPackageStore(_root), host.Clock);

        ReleaseSqlStep[] steps =
        [
            new(deploySeed.Id, "deploy", "测试库", Category: "seed"),
            new(deploySchema.Id, "deploy", "测试库", Category: "schema"),
            new(rollbackSchema.Id, "rollback", "测试库", Category: "schema"),
            new(rollbackSeed.Id, "rollback", "测试库", Category: "seed")
        ];
        var missing = await Assert.ThrowsAsync<GuanfuException>(() =>
            delivery.CreateAsync(milestone.Id, [], release: new ReleasePackageOptions(steps[..^1])));
        Assert.Contains("撤数据.sql", missing.Message);
        var unclassified = steps.ToArray();
        unclassified[0] = unclassified[0] with { Category = null };
        var invalid = await Assert.ThrowsAsync<GuanfuException>(() =>
            delivery.CreateAsync(milestone.Id, [], release: new ReleasePackageOptions(unclassified)));
        Assert.Contains("分类", invalid.Message);
        Assert.Empty(await host.Db.DeliveryPackages.ToListAsync());

        var package = await delivery.CreateAsync(milestone.Id, [], release: new ReleasePackageOptions(steps));
        using var archive = ZipFile.OpenRead(await delivery.ResolvePathAsync(package));
        using var reader = new StreamReader(archive.GetEntry("manifest.json")!.Open());
        using var json = JsonDocument.Parse(await reader.ReadToEndAsync());
        using var notesReader = new StreamReader(archive.GetEntry("发布说明.md")!.Open());
        var notes = await notesReader.ReadToEndAsync();
        var scripts = json.RootElement.GetProperty("release").GetProperty("sql").EnumerateArray().ToArray();
        var manifestItems = json.RootElement.GetProperty("items").EnumerateArray().ToArray();

        Assert.Equal(new[] { "schema", "seed", "seed", "schema" },
            scripts.Select(s => s.GetProperty("category").GetString()));
        Assert.Equal(new[] { 1, 2, 1, 2 }, scripts.Select(s => s.GetProperty("order").GetInt32()));
        var previousPosition = -1;
        foreach (var script in scripts)
        {
            var path = script.GetProperty("path").GetString()!;
            var category = script.GetProperty("category").GetString();
            Assert.StartsWith($"sql/{script.GetProperty("phase").GetString()}/{category}/", path);
            Assert.NotNull(archive.GetEntry(path));
            Assert.Equal(task.Key, script.GetProperty("taskKey").GetString());
            var item = Assert.Single(manifestItems.Where(i => i.GetProperty("path").GetString() == path));
            Assert.Equal(category, item.GetProperty("scriptCategory").GetString());
            var position = notes.IndexOf(path, StringComparison.Ordinal);
            Assert.True(position > previousPosition);
            previousPosition = position;
        }
    }

    [Fact]
    public async Task 发版和评审导出按编号合并台账并保留原报告证据()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12 月版本");
        var task = await host.Tasks.CreateAsync(project.Id, "迁移", milestoneId: milestone.Id);
        var round = await host.Reviews.StartAsync(task.Id);

        await host.Reviews.RecordReportEvidenceAsync(task.Id, round.Round, 0, new ReviewReportEvidence(
            null, null, null,
            [
                new(" obs-01 ", "deployment", "blocker", "open", "旧标题", "原报告证据", "Migration.sql:12"),
                new("LEGACY", "testing", "low", "verified", "只在历史报告中", "原日志",
                    Verification: "原复验记录")
            ],
            null, null, null));
        await host.Reviews.ImportFindingsAsync(task.Id, round.Round,
        [
            new("OBS-01", "critical", "台账的标题", "新的描述"),
            new("OBS-02", "high", "只在台账中", "需复核", "Checks.cs", 42)
        ]);
        await host.Reviews.DecideFindingAsync(task.Id, round.Round, "OBS-01", "fixed", "已补齐脚本");
        await host.Reviews.DecideFindingAsync(task.Id, round.Round, "OBS-01", "verified",
            "已复核 <迁移>", "abc123", actor: "review-agent");

        var html = await host.Exports.ExportReviewReportAsync(task.Id, format: "html");
        var markdown = await host.Exports.ExportReviewReportAsync(task.Id, format: "markdown");
        using var json = JsonDocument.Parse(await host.Exports.ExportReviewReportAsync(task.Id, format: "json"));
        var findings = json.RootElement.GetProperty("reportFindings").EnumerateArray().ToList();
        Assert.Equal(new[] { "OBS-01", "OBS-02", "LEGACY" }, findings.Select(f => f.GetProperty("key").GetString()));
        var adjudicated = findings[0];
        Assert.Equal("verified", adjudicated.GetProperty("status").GetString());
        Assert.True(adjudicated.GetProperty("terminal").GetBoolean());
        Assert.Equal(2, adjudicated.GetProperty("decisions").GetArrayLength());
        Assert.Equal("原报告证据", adjudicated.GetProperty("originalEvidence").GetProperty("evidence").GetString());
        Assert.Equal(2, json.RootElement.GetProperty("findingLedger").GetProperty("items").GetArrayLength());
        Assert.Equal(2, json.RootElement.GetProperty("reportEvidence").GetProperty("evidence").GetProperty("findings").GetArrayLength());

        var delivery = new DeliveryPackageService(
            host.Db, new TempDocumentStore(_root), new TempPackageStore(_root), host.Clock, reviews: host.Reviews);
        var package = await delivery.CreateAsync(milestone.Id, [], release: new ReleasePackageOptions());
        using var archive = ZipFile.OpenRead(await delivery.ResolvePathAsync(package));
        using var indexReader = new StreamReader(archive.GetEntry("index.html")!.Open());
        var index = await indexReader.ReadToEndAsync();
        using var reportReader = new StreamReader(archive.GetEntry($"reports/{task.Key}.html")!.Open());
        Assert.Equal(html, await reportReader.ReadToEndAsync());

        foreach (var report in new[] { html, markdown, index })
        {
            Assert.Contains("3 个问题 · 1 个待处理", System.Net.WebUtility.HtmlDecode(report));
            Assert.Contains("台账的标题", report);
            Assert.Contains("只在台账中", report);
            Assert.Contains("只在历史报告中", report);
            Assert.Contains("已复核", report);
            Assert.DoesNotContain("旧标题", report);
        }
        foreach (var report in new[] { html, markdown })
        {
            Assert.Contains("原报告证据", report);
            Assert.Contains("原复验记录", report);
            Assert.Contains("Migration.sql:12", report);
            Assert.Contains("Checks.cs:42", report);
            Assert.Contains("已补齐脚本", report);
            Assert.Contains("review-agent", report);
            Assert.Contains("已复核 &lt;迁移&gt;", report);
            Assert.Contains("abc123", report);
        }
        Assert.Single(index.Split("<td>OBS-01</td>").Skip(1));
    }

    [Fact]
    public async Task 没勾东西打不出包()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12 月版本");

        var delivery = new DeliveryPackageService(
            host.Db, new TempDocumentStore(_root), new TempPackageStore(_root), host.Clock);

        await Assert.ThrowsAsync<GuanfuException>(
            () => delivery.CreateAsync(milestone.Id, [], "李四"));
    }

    [Fact]
    public async Task 发版勾选的SQL原件缺失时不生成交付包()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12 月版本");
        var task = await host.Tasks.CreateAsync(project.Id, "迁移任务", milestoneId: milestone.Id);
        var document = new Document { TaskId = task.Id, FileName = "迁移.sql", StoredPath = "缺失.sql" };
        host.Db.Documents.Add(document);
        await host.Db.SaveChangesAsync();
        var delivery = new DeliveryPackageService(
            host.Db, new TempDocumentStore(_root), new TempPackageStore(_root), host.Clock);

        var error = await Assert.ThrowsAsync<GuanfuException>(() =>
            delivery.CreateAsync(milestone.Id, [document.Id], release: new ReleasePackageOptions(
                [new ReleaseSqlStep(document.Id, "deploy", "测试库", Category: "ddl")])));

        Assert.Contains("迁移.sql", error.Message);
        Assert.Empty(await host.Db.DeliveryPackages.ToListAsync());
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public async Task 别的迭代版本的东西进不来()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12 月版本");
        var other = await host.Milestones.CreateAsync(project.Id, "1 月版本");

        var task = await host.Tasks.CreateAsync(project.Id, "写脚本的活");
        await host.Milestones.AssignTaskAsync(task.Id, other.Id);

        await host.Tasks.AddArtifactAsync(task.Id, ArtifactType.SqlScript, "建表.sql", "SELECT 1;");

        var store = new TempDocumentStore(_root);
        await UploadAsync(
            NewDocuments(host, store), DocumentOwner.OfMilestone(other.Id), "别的版本的需求.md", "# 别的");

        var delivery = new DeliveryPackageService(host.Db, store, new TempPackageStore(_root), host.Clock);

        var candidates = await delivery.ListCandidatesAsync(milestone.Id);
        Assert.Empty(candidates.Candidates);

        var artifactId = host.Db.Artifacts.Single().Id;
        var otherDocId = host.Db.Documents.Single(d => d.MilestoneId == other.Id).Id;

        // 勾了别的版本的文档也一样：混着勾的时候，不是这个版本的条目悄悄不算；
        // 一个都不是就明说
        await Assert.ThrowsAsync<GuanfuException>(
            () => delivery.CreateAsync(milestone.Id, [artifactId, otherDocId], "李四"));
        Assert.Empty(await host.Db.DeliveryPackages.ToListAsync());
    }
}
