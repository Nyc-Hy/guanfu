using System.Text;
using Microsoft.EntityFrameworkCore;
using Guanfu.Application;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;
using Guanfu.Documents;
using Guanfu.Mcp;

namespace Guanfu.Tests;

/// <summary>
/// 产物与文档的「收起来」（废弃）。
///
/// 反馈里的缺口：传错了的产物、过期的需求文档没有下架的通道 —— 不处理的话，后面的 agent
/// 会把它们当成「这个活已有的产出 / 现在要做的需求」。删除又太重（找不回），所以是收起来：
/// 东西都在，列表、搜索、包里默认不带，随时能放回来。这里钉住「默认不带」不漏口子。
/// </summary>
public sealed class DeprecationTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "wb-deprecate-" + Guid.NewGuid().ToString("N"));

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

    /// <summary>交付包的落盘。</summary>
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

    /// <summary>文档原件落在测试自己的临时目录下（跑完整目录一起清掉）。</summary>
    private DocumentService NewDocuments(GuanfuTestHost host, string directory = "docs") => new(
        host.Db,
        new DocumentParserRegistry([new MarkdownDocumentParser()]),
        new TempDocumentStore(Path.Combine(_root, directory)),
        host.Clock);

    private static async Task<DocumentDto> UploadAsync(
        DocumentService documents, DocumentOwner owner, string fileName, string content)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
        return await documents.UploadToAsync(owner, fileName, stream);
    }

    private static async Task<(GuanfuTestHost Host, ProjectSummaryDto Project, TaskSummaryDto Task)> NewTaskAsync(
        string projectName = "测试项目")
    {
        var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync(projectName);
        var task = await host.Tasks.CreateAsync(project.Id, "写脚本的活");
        return (host, project, task);
    }

    // ---- 产物 ----

    [Fact]
    public async Task 废弃的产物默认不列但东西还在()
    {
        var (host, _, task) = await NewTaskAsync();
        using var _ = host;
        await host.Tasks.AddArtifactAsync(task.Id, ArtifactType.Plan, "开发计划", "# 第一版");
        await host.Tasks.AddArtifactAsync(task.Id, ArtifactType.SqlScript, "建表.sql", "CREATE TABLE t(id int);");

        var artifacts = new ArtifactService(host.Db, host.Clock);
        var plan = (await artifacts.ListAsync(task.Id)).Single(a => a.Title == "开发计划");

        var deprecated = await artifacts.SetDeprecatedAsync(task.Id, plan.Id, deprecated: true, "张三", "传错了版本");

        // 标记带上谁、何时、为什么
        Assert.True(deprecated.IsDeprecated);
        Assert.Equal("张三", deprecated.DeprecatedBy);
        Assert.Equal("传错了版本", deprecated.DeprecatedReason);
        Assert.Equal(host.Clock.UtcNow, deprecated.DeprecatedAt);

        // 默认不列；勾上才列，带着标记
        Assert.Equal(["建表.sql"], (await artifacts.ListAsync(task.Id)).Select(a => a.Title));
        var all = await artifacts.ListAsync(task.Id, includeDeprecated: true);
        Assert.Equal(2, all.Count);
        Assert.True(all.Single(a => a.Id == plan.Id).IsDeprecated);

        // 分页列表（页面上那张表）同一个口径
        Assert.Equal(1, (await artifacts.ListPageAsync(task.Id, 0, 20)).Total);
        var page = await artifacts.ListPageAsync(task.Id, 0, 20, includeDeprecated: true);
        Assert.Equal(2, page.Total);
        Assert.True(page.Rows.Single(a => a.Id == plan.Id).IsDeprecated);

        // 不是删除：按 id 照取，正文与版本历史都在
        var fetched = await artifacts.GetAsync(task.Id, plan.Id);
        Assert.True(fetched.IsDeprecated);
        Assert.Equal("# 第一版", fetched.Content);
        Assert.NotEmpty(await artifacts.ListRevisionsAsync(task.Id, plan.Id));

        // 搜索搜不到
        Assert.Empty(await artifacts.SearchAsync("开发计划"));
        Assert.Single(await artifacts.SearchAsync("建表"));
    }

    [Fact]
    public async Task 恢复之后重新列出来且标记清掉()
    {
        var (host, _, task) = await NewTaskAsync();
        using var _ = host;
        var first = await host.Tasks.AddArtifactAsync(task.Id, ArtifactType.Plan, "开发计划", "# 第一版");

        var artifacts = new ArtifactService(host.Db, host.Clock);
        await artifacts.SetDeprecatedAsync(task.Id, first.Id, deprecated: true, "张三", "传错了版本");
        var restored = await artifacts.SetDeprecatedAsync(task.Id, first.Id, deprecated: false, "李四", "又算数了");

        Assert.False(restored.IsDeprecated);
        Assert.Null(restored.DeprecatedAt);
        Assert.Null(restored.DeprecatedBy);
        Assert.Null(restored.DeprecatedReason);
        Assert.Single(await artifacts.ListAsync(task.Id));

        // 流水里废弃、恢复各一笔，谁动的记在 actor 上
        // （按事件类型各取一条，不按时间排 —— 测试里的时钟不走，同一时刻的两条先后是随机的）
        var ledger = host.Db.StatusEvents
            .Where(e => e.TaskId == task.Id
                        && (e.EventType == TaskEventTypes.ArtifactDeprecated || e.EventType == TaskEventTypes.ArtifactRestored))
            .ToList();
        var deprecatedEvent = Assert.Single(ledger, e => e.EventType == TaskEventTypes.ArtifactDeprecated);
        var restoredEvent = Assert.Single(ledger, e => e.EventType == TaskEventTypes.ArtifactRestored);
        Assert.Equal(2, ledger.Count);
        Assert.Equal("张三", deprecatedEvent.Actor);
        Assert.Contains("传错了版本", deprecatedEvent.Payload);
        Assert.Equal("李四", restoredEvent.Actor);
    }

    [Fact]
    public async Task 状态没变就不留第二笔流水()
    {
        var (host, _, task) = await NewTaskAsync();
        using var _ = host;
        var artifact = await host.Tasks.AddArtifactAsync(task.Id, ArtifactType.SqlScript, "建表.sql", "SELECT 1;");

        var artifacts = new ArtifactService(host.Db, host.Clock);
        await artifacts.SetDeprecatedAsync(task.Id, artifact.Id, deprecated: true, "张三", null);
        await artifacts.SetDeprecatedAsync(task.Id, artifact.Id, deprecated: true, "李四", "再废弃一次");
        // 没废弃过的恢复也不算一次
        var other = await host.Tasks.AddArtifactAsync(task.Id, ArtifactType.SqlScript, "索引.sql", "SELECT 2;");
        await artifacts.SetDeprecatedAsync(task.Id, other.Id, deprecated: false, "张三", null);

        var events = host.Db.StatusEvents
            .Where(e => e.TaskId == task.Id && e.EventType == TaskEventTypes.ArtifactDeprecated)
            .ToList();
        Assert.Single(events);
        // 第二次没生效：原因还是第一次那个
        Assert.Equal("张三", (await artifacts.GetAsync(task.Id, artifact.Id)).DeprecatedBy);
        Assert.Empty(host.Db.StatusEvents.Where(e => e.TaskId == task.Id && e.EventType == TaskEventTypes.ArtifactRestored));
    }

    [Fact]
    public async Task 废弃原因太长要拒掉()
    {
        var (host, _, task) = await NewTaskAsync();
        using var _ = host;
        var artifact = await host.Tasks.AddArtifactAsync(task.Id, ArtifactType.SqlScript, "建表.sql", "SELECT 1;");

        var artifacts = new ArtifactService(host.Db, host.Clock);
        var tooLong = new string('长', DeprecationRules.ReasonMaxLength + 1);

        var ex = await Assert.ThrowsAsync<GuanfuException>(
            () => artifacts.SetDeprecatedAsync(task.Id, artifact.Id, deprecated: true, "张三", tooLong));

        Assert.Contains("废弃原因", ex.Message);
        Assert.False((await artifacts.GetAsync(task.Id, artifact.Id)).IsDeprecated);
    }

    [Fact]
    public async Task 废弃的产物不进上下文包评审包也不计数()
    {
        var (host, _, task) = await NewTaskAsync();
        using var _ = host;
        var kept = await host.Tasks.AddArtifactAsync(task.Id, ArtifactType.SqlScript, "建表.sql", "SELECT 1;");
        var gone = await host.Tasks.AddArtifactAsync(task.Id, ArtifactType.SqlScript, "删表.sql", "DROP TABLE t;");

        await new ArtifactService(host.Db, host.Clock).SetDeprecatedAsync(task.Id, gone.Id, deprecated: true, "张三", null);

        // agent 取上下文是来接着干活的：登记错了的那条不该被当成「这个活已有的产出」
        var context = await host.Tasks.GetContextAsync(task.Id);
        Assert.Equal([kept.Id], context.Artifacts.Select(a => a.Id));

        // 评审同理
        await host.Reviews.StartAsync(task.Id, "reviewer-1");
        var pack = await host.Reviews.GetPackAsync(task.Id);
        Assert.Equal([kept.Id], pack.Artifacts.Select(a => a.Id));

        // 页面上的「N 个产物」也不算它
        Assert.Equal(1, (await host.Tasks.GetActivityOverviewAsync(task.Id)).ArtifactCount);
    }

    [Fact]
    public async Task 废弃的产物不算同标题的那一份()
    {
        var (host, _, task) = await NewTaskAsync();
        using var _ = host;
        var first = await host.Tasks.AddArtifactAsync(
            task.Id, ArtifactType.Plan, "开发计划", "# 第一版", reviseByTitle: true);

        await new ArtifactService(host.Db, host.Clock).SetDeprecatedAsync(task.Id, first.Id, deprecated: true, "张三", null);

        // 废弃了就是「这条不算了」：重传同标题要新建一条，不能悄悄改到那条收起来的上面去
        var second = await host.Tasks.AddArtifactAsync(
            task.Id, ArtifactType.Plan, "开发计划", "# 第二版", reviseByTitle: true);

        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(1, second.Revision);
        var artifacts = new ArtifactService(host.Db, host.Clock);
        Assert.Equal("# 第二版", (await artifacts.GetAsync(task.Id, second.Id)).Content);
        Assert.Equal("# 第一版", (await artifacts.GetAsync(task.Id, first.Id)).Content);
        Assert.Single(await artifacts.ListAsync(task.Id));
    }

    [Fact]
    public async Task 任务变化里不把废弃的产物算成交出来的东西()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var task = await host.Tasks.CreateAsync(project.Id, "写脚本的活");
        var recap = new TaskRecapService(host.Db, host.Clock);

        var before = await recap.GetPositionAsync();
        var artifact = await host.Tasks.AddArtifactAsync(task.Id, ArtifactType.Script, "传错的脚本", "echo hi");
        var snapshot = await recap.GetPositionAsync();

        await new ArtifactService(host.Db, host.Clock).SetDeprecatedAsync(task.Id, artifact.Id, deprecated: true, "张三", null);

        // 那段时间里登记过产物，活本身还在这段回顾里；但产物已经收起来了，不算它交出来的
        var row = Assert.Single((await recap.GetPageAsync(before.Latest, snapshot, 0, 20)).Rows);
        Assert.Equal(task.Id, row.Id);
        Assert.Empty(row.Artifacts);
    }

    [Fact]
    public async Task MCP工具废弃与恢复产物失败时不抛异常()
    {
        var (host, _, task) = await NewTaskAsync();
        using var _ = host;
        var artifact = await host.Tasks.AddArtifactAsync(task.Id, ArtifactType.SqlScript, "建表.sql", "SELECT 1;");
        var tools = new GuanfuMcpTools(
            host.Projects, host.Tasks, host.Approvals, host.Audit, host.Dependencies, host.Exports, db: host.Db,
            artifacts: new ArtifactService(host.Db, host.Clock));

        var deprecated = await tools.DeprecateArtifactAsync(
            taskId: task.Id, artifactId: artifact.Id, reason: "传错了", actor: "agent-a");

        Assert.True(deprecated.Ok);
        Assert.Null(deprecated.Error);
        Assert.True(deprecated.Artifact!.IsDeprecated);

        // MCP 那一侧是 agent 在动
        var entry = host.Db.StatusEvents
            .Single(e => e.TaskId == task.Id && e.EventType == TaskEventTypes.ArtifactDeprecated);
        Assert.Equal(TaskEventSource.Agent, entry.Source);
        Assert.Equal("agent-a", entry.Actor);

        var restored = await tools.RestoreArtifactAsync(taskId: task.Id, artifactId: artifact.Id);
        Assert.True(restored.Ok);
        Assert.False(restored.Artifact!.IsDeprecated);

        // 不存在的产物：ok=false + error，不抛（MCP 会把异常吞成一句泛化信息）
        var missing = await tools.DeprecateArtifactAsync(taskId: task.Id, artifactId: Guid.NewGuid());
        Assert.False(missing.Ok);
        Assert.False(string.IsNullOrWhiteSpace(missing.Error));
        Assert.Null(missing.Artifact);
    }

    // ---- 文档 ----

    [Fact]
    public async Task 废弃的文档默认不列搜不到但按id读得到()
    {
        var (host, _, task) = await NewTaskAsync();
        using var _ = host;
        var documents = NewDocuments(host);
        await UploadAsync(documents, DocumentOwner.OfTask(task.Id), "需求.md", "# 需求\n\n要做登录。");
        await UploadAsync(documents, DocumentOwner.OfTask(task.Id), "发布说明.md", "# 发布说明\n\n- 上线时间");

        var need = (await documents.ListAsync(task.Id)).Single(d => d.FileName == "需求.md");
        // 废弃之前搜得到 —— 不然下面那句「搜不到」证明不了是废弃起的作用
        Assert.Single((await documents.SearchGlobalAsync("需求", 20)).Hits);

        var deprecated = await documents.SetDeprecatedAsync(need.Id, deprecated: true, "李四", "需求换了版本");

        Assert.True(deprecated.IsDeprecated);
        Assert.Equal("李四", deprecated.DeprecatedBy);
        Assert.Equal("需求换了版本", deprecated.DeprecatedReason);

        // 任务页的文档列表默认不带；勾上才带
        Assert.Equal(["发布说明.md"], (await documents.ListAsync(task.Id)).Select(d => d.FileName));
        Assert.True((await documents.ListAsync(task.Id, includeDeprecated: true)).Single(d => d.Id == need.Id).IsDeprecated);

        // doc_list（agent 拆任务前靠它拿清单）同一个口径
        var listed = await documents.ListDocumentsAsync(null, null, 100, null);
        Assert.DoesNotContain(listed, d => d.Id == need.Id);
        Assert.Contains(await documents.ListDocumentsAsync(null, null, 100, null, includeDeprecated: true), d => d.Id == need.Id);

        // 全局搜索搜不到；按 id 读正文照读
        Assert.Empty((await documents.SearchGlobalAsync("需求", 20)).Hits);
        Assert.NotNull(await documents.GetAsync(need.Id));
        Assert.Contains("要做登录", await documents.GetTextAsync(need.Id));
    }

    [Fact]
    public async Task 挂在任务上的文档废弃留流水_挂在迭代和项目上的不留()
    {
        var (host, project, task) = await NewTaskAsync();
        using var _ = host;
        var milestone = await host.Milestones.CreateAsync(project.Id, "12 月版本");
        var documents = NewDocuments(host);
        var onTask = await UploadAsync(documents, DocumentOwner.OfTask(task.Id), "任务资料.md", "# 任务");
        var onMilestone = await UploadAsync(documents, DocumentOwner.OfMilestone(milestone.Id), "需求文档.md", "# 需求");
        var onProject = await UploadAsync(documents, DocumentOwner.OfProject(project.Id), "架构说明.md", "# 架构");

        await documents.SetDeprecatedAsync(onTask.Id, deprecated: true, "李四", "传错了地方");
        var milestoneDoc = await documents.SetDeprecatedAsync(onMilestone.Id, deprecated: true, "李四", "旧版本的需求");
        await documents.SetDeprecatedAsync(onProject.Id, deprecated: true, "李四", null);

        // 迭代版本、项目页签的文档列表也默认不带
        Assert.Empty(await documents.ListForMilestoneAsync(milestone.Id));
        Assert.Empty(await documents.ListForProjectAsync(project.Id));
        Assert.Single(await documents.ListForMilestoneAsync(milestone.Id, includeDeprecated: true));
        Assert.Single(await documents.ListForProjectAsync(project.Id, includeDeprecated: true));

        // 挂在任务上的有一笔流水；另两类没有任务可记，谁、何时、为什么由文档自己带着
        var events = host.Db.StatusEvents
            .Where(e => e.TaskId == task.Id && e.EventType == TaskEventTypes.DocumentDeprecated)
            .ToList();
        var entry = Assert.Single(events);
        Assert.Equal("李四", entry.Actor);
        Assert.Contains("传错了地方", entry.Payload);
        Assert.Equal("李四", milestoneDoc.DeprecatedBy);
        Assert.Equal("旧版本的需求", milestoneDoc.DeprecatedReason);
    }

    [Fact]
    public async Task 废弃的文档不进上下文包与评审包()
    {
        var (host, project, task) = await NewTaskAsync();
        using var _ = host;
        var milestone = await host.Milestones.CreateAsync(project.Id, "12 月版本");
        await host.Milestones.AssignTaskAsync(task.Id, milestone.Id);
        var documents = NewDocuments(host);
        await UploadAsync(documents, DocumentOwner.OfTask(task.Id), "任务资料.md", "# 任务");
        var stale = await UploadAsync(documents, DocumentOwner.OfMilestone(milestone.Id), "旧需求.md", "# 旧需求");
        await UploadAsync(documents, DocumentOwner.OfMilestone(milestone.Id), "新需求.md", "# 新需求");
        await UploadAsync(documents, DocumentOwner.OfProject(project.Id), "架构说明.md", "# 架构");

        await documents.SetDeprecatedAsync(stale.Id, deprecated: true, "李四", "需求换了版本");

        // 旧需求不该再被当成「这个活该照着做的材料」—— 上下文包与评审包都不带
        var names = new[] { "任务资料.md", "新需求.md", "架构说明.md" };
        Assert.Equal(names, (await host.Tasks.GetContextAsync(task.Id)).Documents.Select(d => d.FileName));
        await host.Reviews.StartAsync(task.Id, "reviewer-1");
        Assert.Equal(names, (await host.Reviews.GetPackAsync(task.Id)).Documents.Select(d => d.FileName));
    }

    [Fact]
    public async Task MCP工具废弃与恢复文档失败时不抛异常()
    {
        var (host, _, task) = await NewTaskAsync();
        using var _ = host;
        var documents = NewDocuments(host);
        var document = await UploadAsync(documents, DocumentOwner.OfTask(task.Id), "需求.md", "# 需求");
        var tools = new DocumentMcpTools(documents);

        // 列表默认不带废弃的，别名与原名一个口径
        var deprecated = await tools.DeprecateAsync(documentId: document.Id, reason: "传重了");
        Assert.True(deprecated.Ok);
        Assert.True(deprecated.Document!.IsDeprecated);
        Assert.Empty((await tools.ListAsync(taskId: task.Id)).Documents!);
        Assert.Empty((await tools.ListAliasAsync(taskId: task.Id)).Documents!);
        Assert.Single((await tools.ListAliasAsync(taskId: task.Id, includeDeprecated: true)).Documents!);

        var entry = host.Db.StatusEvents
            .Single(e => e.TaskId == task.Id && e.EventType == TaskEventTypes.DocumentDeprecated);
        Assert.Equal(TaskEventSource.Agent, entry.Source);

        var restored = await tools.RestoreAliasAsync(documentId: document.Id);
        Assert.True(restored.Ok);
        Assert.False(restored.Document!.IsDeprecated);
        Assert.Single((await tools.ListAsync(taskId: task.Id)).Documents!);

        var missing = await tools.DeprecateAsync(documentId: Guid.NewGuid());
        Assert.False(missing.Ok);
        Assert.False(string.IsNullOrWhiteSpace(missing.Error));
        Assert.Null(missing.Document);
    }

    // ---- 打包交付 ----

    [Fact]
    public async Task 废弃的产物与文档不进交付候选_摆出来之后废弃的打包时也拦下()
    {
        var (host, project, task) = await NewTaskAsync();
        using var _ = host;
        var milestone = await host.Milestones.CreateAsync(project.Id, "12 月版本");
        await host.Milestones.AssignTaskAsync(task.Id, milestone.Id);

        await host.Tasks.AddArtifactAsync(task.Id, ArtifactType.SqlScript, "建表.sql", "CREATE TABLE t(id int);");
        await host.Tasks.AddArtifactAsync(task.Id, ArtifactType.SqlScript, "删表.sql", "DROP TABLE t;");

        // 文档与打包共用同一个落盘目录：打包要真的读得到原件的字节
        var store = new TempDocumentStore(_root);
        var documents = new DocumentService(
            host.Db, new DocumentParserRegistry([new MarkdownDocumentParser()]), store, host.Clock);
        await UploadAsync(documents, DocumentOwner.OfTask(task.Id), "发布说明.md", "# 发布说明");
        await UploadAsync(documents, DocumentOwner.OfMilestone(milestone.Id), "旧需求.md", "# 旧需求");

        var delivery = new DeliveryPackageService(host.Db, store, new TempPackageStore(_root), host.Clock);

        // 候选池先摆出来，人还没点打包 —— 这时候有一条被废弃了
        var candidates = (await delivery.ListCandidatesAsync(milestone.Id)).Candidates;
        Assert.Equal(4, candidates.Count);
        var stale = candidates.Single(c => c.Title == "删表.sql");

        var artifacts = new ArtifactService(host.Db, host.Clock);
        await artifacts.SetDeprecatedAsync(task.Id, stale.ItemId, deprecated: true, "张三", "不能上线");
        var staleDoc = (await documents.ListForMilestoneAsync(milestone.Id, includeDeprecated: true)).Single();
        await documents.SetDeprecatedAsync(staleDoc.Id, deprecated: true, "李四", "需求换了版本");

        // 刷新候选池：废弃的两条不在了
        var refreshed = (await delivery.ListCandidatesAsync(milestone.Id)).Candidates;
        Assert.Equal(["发布说明.md", "建表.sql"], refreshed.Select(c => c.Title));

        // 拿着旧候选池去打包也不行 —— 不能悄悄装进要发出去的包里
        var ex = await Assert.ThrowsAsync<GuanfuException>(
            () => delivery.CreateAsync(milestone.Id, [stale.ItemId]));
        Assert.Contains("废弃", ex.Message);

        var package = await delivery.CreateAsync(milestone.Id, refreshed.Select(c => c.ItemId).ToList(), "李四");
        Assert.Equal(2, package.ItemCount);
    }
}
