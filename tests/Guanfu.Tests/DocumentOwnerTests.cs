using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Guanfu.Application;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;
using Guanfu.Documents;
using Guanfu.Infrastructure;
using Guanfu.Mcp;

namespace Guanfu.Tests;

/// <summary>
/// 文档挂在谁身上：任务 / 迭代版本 / 项目，三选一。
///
/// 以前文档只能挂在任务上 —— 「先有迭代再有任务」之后，拆任务之前需求文档没地方放。
/// 现在迭代和项目也能放，而且会跟着上下文包、评审包、交接包一起给到相关的任务。
/// </summary>
public sealed class DocumentOwnerTests : IDisposable
{
    private readonly string _root = TestDirectory.Create("wb-doc-owner-");

    public void Dispose()
    {
        TestDirectory.Delete(_root);
        GC.SuppressFinalize(this);
    }

    private sealed class FakeScope(MemberScope? scope) : ICurrentMemberScope
    {
        public MemberScope? Current { get; set; } = scope;
    }

    private DocumentService NewService(GuanfuTestHost host, ICurrentMemberScope? scope = null) => new(
        new GuanfuDbContext(new DbContextOptionsBuilder<GuanfuDbContext>()
            .UseSqlite(host.Db.Database.GetDbConnection()).Options),
        new DocumentParserRegistry([new MarkdownDocumentParser()]),
        new FileDocumentStore(Options.Create(new GuanfuOptions { HomeDirectory = _root })),
        host.Clock,
        scope);

    private static async Task<DocumentDto> UploadAsync(
        DocumentService documents, DocumentOwner owner, string fileName, string content)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
        return await documents.UploadToAsync(owner, fileName, stream);
    }

    private static string[] Names(IReadOnlyList<DocumentDto> documents) =>
        documents.Select(d => d.FileName).ToArray();

    // ── 挂上去 ────────────────────────────────────────────────────────

    [Fact]
    public async Task 文档可以挂在迭代版本上_也可以直接挂在项目上()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12月版本");
        var documents = NewService(host);

        var onMilestone = await UploadAsync(
            documents, DocumentOwner.OfMilestone(milestone.Id), "需求.md", "# 需求\n\n登录续期要做。");
        var onProject = await UploadAsync(documents, DocumentOwner.OfProject(project.Id), "架构.md", "# 架构");

        // 每篇只带自己那一层的归属，另外两个是空的
        Assert.Equal(milestone.Id, onMilestone.MilestoneId);
        Assert.Null(onMilestone.TaskId);
        Assert.Null(onMilestone.ProjectId);

        Assert.Equal(project.Id, onProject.ProjectId);
        Assert.Null(onProject.TaskId);
        Assert.Null(onProject.MilestoneId);

        Assert.Equal(["需求.md"], Names(await documents.ListForMilestoneAsync(milestone.Id)));
        Assert.Equal(["架构.md"], Names(await documents.ListForProjectAsync(project.Id)));

        // 按文档 id 读得到：解析、看大纲、读正文这些后续工具都走这条路
        var loaded = await documents.GetAsync(onMilestone.Id);
        Assert.NotNull(loaded);
        Assert.Equal(milestone.Id, loaded!.MilestoneId);

        // 文件按归属分目录：迭代和项目各有各的目录，不和任务的混在一起
        // （路径分隔符跟着平台走：Windows 上是反斜杠）
        Assert.Equal(Path.Combine("documents", milestone.Id.ToString("N")), Path.GetDirectoryName(onMilestone.StoredPath));
        Assert.Equal(Path.Combine("documents", project.Id.ToString("N")), Path.GetDirectoryName(onProject.StoredPath));
    }

    [Fact]
    public async Task 批量上传也能挂到迭代版本上()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12月版本");
        var documents = NewService(host);

        using var first = new MemoryStream(Encoding.UTF8.GetBytes("# 一"));
        using var second = new MemoryStream(Encoding.UTF8.GetBytes("# 二"));
        using var rejected = new MemoryStream(Encoding.UTF8.GetBytes("不要紧的内容"));
        var result = await documents.UploadBatchToAsync(
            DocumentOwner.OfMilestone(milestone.Id),
            [
                new DocumentUploadInput("一.md", first),
                new DocumentUploadInput("二.md", second),
                new DocumentUploadInput("二.exe", rejected),
            ]);

        Assert.Equal(2, result.Uploaded.Count);
        Assert.Single(result.Failed);
        Assert.All(result.Uploaded, document => Assert.Equal(milestone.Id, document.MilestoneId));
    }

    [Fact]
    public async Task 归属恰好填一个_都不填或填两个都拒()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var task = await host.Tasks.CreateAsync(project.Id, "一");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12月版本");
        var documents = NewService(host);

        await Assert.ThrowsAsync<GuanfuException>(
            () => UploadAsync(documents, new DocumentOwner(null, null, null), "a.md", "a"));
        await Assert.ThrowsAsync<GuanfuException>(
            () => UploadAsync(documents, new DocumentOwner(task.Id, milestone.Id, null), "a.md", "a"));
        await Assert.ThrowsAsync<GuanfuException>(
            () => UploadAsync(documents, new DocumentOwner(null, milestone.Id, project.Id), "a.md", "a"));

        Assert.Empty(await documents.ListForMilestoneAsync(milestone.Id));

        Assert.False(new DocumentOwner(null, null, null).IsValid);
        Assert.False(new DocumentOwner(task.Id, milestone.Id, null).IsValid);
        Assert.True(DocumentOwner.OfTask(task.Id).IsValid);
        Assert.True(DocumentOwner.OfMilestone(milestone.Id).IsValid);
        Assert.True(DocumentOwner.OfProject(project.Id).IsValid);
    }

    [Fact]
    public async Task 挂到不存在的迭代或项目上报未找到()
    {
        using var host = new GuanfuTestHost();
        var documents = NewService(host);

        await Assert.ThrowsAsync<NotFoundException>(
            () => UploadAsync(documents, DocumentOwner.OfMilestone(Guid.NewGuid()), "a.md", "a"));
        await Assert.ThrowsAsync<NotFoundException>(
            () => UploadAsync(documents, DocumentOwner.OfProject(Guid.NewGuid()), "a.md", "a"));
        await Assert.ThrowsAsync<NotFoundException>(
            () => UploadAsync(documents, DocumentOwner.OfTask(Guid.NewGuid()), "a.md", "a"));
    }

    [Fact]
    public async Task 项目归档后不再往里传文档_三层都拦()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12月版本");
        var task = await host.Tasks.CreateAsync(project.Id, "一");
        var documents = NewService(host);
        await host.Projects.SetArchivedAsync(project.Id, true);

        async Task AssertRefused(DocumentOwner owner)
        {
            var ex = await Assert.ThrowsAsync<GuanfuException>(() => UploadAsync(documents, owner, "a.md", "a"));
            Assert.Contains("已归档", ex.Message);
        }

        await AssertRefused(DocumentOwner.OfTask(task.Id));
        await AssertRefused(DocumentOwner.OfMilestone(milestone.Id));
        await AssertRefused(DocumentOwner.OfProject(project.Id));
    }

    // ── 给到 agent ─────────────────────────────────────────────────────

    [Fact]
    public async Task 上下文包带上所在迭代与项目上挂的文档_顺序是任务_迭代_项目()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var december = await host.Milestones.CreateAsync(project.Id, "12月版本");
        var january = await host.Milestones.CreateAsync(project.Id, "1月版本");
        var inDecember = await host.Tasks.CreateAsync(project.Id, "十二月里的活");
        var inJanuary = await host.Tasks.CreateAsync(project.Id, "一月里的活");
        var loose = await host.Tasks.CreateAsync(project.Id, "没归迭代的活");
        await host.Milestones.AssignTaskAsync(inDecember.Id, december.Id);
        await host.Milestones.AssignTaskAsync(inJanuary.Id, january.Id);
        var documents = NewService(host);

        await UploadAsync(documents, DocumentOwner.OfTask(inDecember.Id), "任务自己的.md", "# 自己");
        await UploadAsync(documents, DocumentOwner.OfMilestone(december.Id), "12月需求.md", "# 12月");
        await UploadAsync(documents, DocumentOwner.OfMilestone(january.Id), "1月需求.md", "# 1月");
        await UploadAsync(documents, DocumentOwner.OfProject(project.Id), "项目总览.md", "# 项目");

        var context = await host.Tasks.GetContextAsync(inDecember.Id);

        Assert.Equal(["任务自己的.md", "12月需求.md", "项目总览.md"], Names(context.Documents));

        // 每篇带着自己那一层的归属：agent 分得清哪些是这个活自己的、哪些是共用的
        Assert.Equal([inDecember.Id, null, null], context.Documents.Select(d => d.TaskId));
        Assert.Equal([null, december.Id, null], context.Documents.Select(d => d.MilestoneId));
        Assert.Equal([null, null, project.Id], context.Documents.Select(d => d.ProjectId));

        // 一月里的活只看到自己迭代的和项目上的，看不到 12 月需求，也看不到别的任务自己的文档
        Assert.Equal(["1月需求.md", "项目总览.md"], Names((await host.Tasks.GetContextAsync(inJanuary.Id)).Documents));

        // 没归迭代的活，只带项目上的
        Assert.Equal(["项目总览.md"], Names((await host.Tasks.GetContextAsync(loose.Id)).Documents));
    }

    [Fact]
    public async Task 评审包与交接包也带上()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12月版本");
        var task = await host.Tasks.CreateAsync(project.Id, "一");
        await host.Milestones.AssignTaskAsync(task.Id, milestone.Id);
        var documents = NewService(host);
        await UploadAsync(documents, DocumentOwner.OfTask(task.Id), "任务自己的.md", "# 自己");
        await UploadAsync(documents, DocumentOwner.OfMilestone(milestone.Id), "12月需求.md", "# 12月");
        await UploadAsync(documents, DocumentOwner.OfProject(project.Id), "项目总览.md", "# 项目");

        await host.Reviews.StartAsync(task.Id, "reviewer-1");
        var pack = await host.Reviews.GetPackAsync(task.Id);
        Assert.Equal(["任务自己的.md", "12月需求.md", "项目总览.md"], Names(pack.Documents));

        var handoff = await new HandoffService(host.Tasks, host.Reviews, host.Db, host.Clock).GetAsync(task.Id);
        Assert.Equal(["任务自己的.md", "12月需求.md", "项目总览.md"], Names(handoff.Documents));
    }

    // ── 搜索 ──────────────────────────────────────────────────────────

    [Fact]
    public async Task 搜索能把迭代与项目上的文档也搜出来_排在任务的文档前面()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12月版本");
        var task = await host.Tasks.CreateAsync(project.Id, "一");
        var documents = NewService(host);
        await UploadAsync(documents, DocumentOwner.OfTask(task.Id), "任务的续期.md", "# 任务");
        await UploadAsync(documents, DocumentOwner.OfMilestone(milestone.Id), "迭代的续期.md", "# 迭代");
        await UploadAsync(documents, DocumentOwner.OfProject(project.Id), "项目的续期.md", "# 项目");

        var result = await documents.SearchAcrossTasksAsync(
            new DocumentSearchScope([task.Id], IncludeShared: true), "续期");

        // 直接挂在项目上的最前，其次迭代版本的，最后任务自己的 —— 越共用越靠前
        Assert.Equal(["项目的续期.md", "迭代的续期.md", "任务的续期.md"], Names(result.Hits.Select(h => h.Document).ToList()));
        Assert.Equal([project.Id, null, null], result.Hits.Select(h => h.Document.ProjectId));
        Assert.Equal([null, milestone.Id, null], result.Hits.Select(h => h.Document.MilestoneId));
        Assert.Equal([null, null, task.Id], result.Hits.Select(h => h.TaskId));
    }

    [Fact]
    public async Task 搜索不说要共用的_就只搜任务自己的文档()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12月版本");
        var task = await host.Tasks.CreateAsync(project.Id, "一");
        var documents = NewService(host);
        await UploadAsync(documents, DocumentOwner.OfTask(task.Id), "任务的续期.md", "# 任务");
        await UploadAsync(documents, DocumentOwner.OfMilestone(milestone.Id), "迭代的续期.md", "# 迭代");
        await UploadAsync(documents, DocumentOwner.OfProject(project.Id), "项目的续期.md", "# 项目");

        var result = await documents.SearchAcrossTasksAsync(new DocumentSearchScope([task.Id]), "续期");

        Assert.Equal(["任务的续期.md"], Names(result.Hits.Select(h => h.Document).ToList()));
    }

    [Fact]
    public async Task 一个任务都没有也能搜到迭代与项目上的文档()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12月版本");
        var documents = NewService(host);
        await UploadAsync(documents, DocumentOwner.OfMilestone(milestone.Id), "迭代的续期.md", "# 迭代");

        var result = await documents.SearchAcrossTasksAsync(
            new DocumentSearchScope([], IncludeShared: true), "续期");

        Assert.Equal(["迭代的续期.md"], Names(result.Hits.Select(h => h.Document).ToList()));
    }

    // ── 给 agent 列出来（doc_list） ────────────────────────────────────

    /// <summary>
    /// 拆任务之前，迭代上可能一篇文档都还没被任何任务「带出去」过 ——
    /// agent 得有一条不靠任务就能列出文档的路。
    /// </summary>
    [Fact]
    public async Task 不限定归属时三层都列出来_项目在前迭代其次任务最后_同层新的在前()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12月版本");
        var task = await host.Tasks.CreateAsync(project.Id, "一");
        var documents = NewService(host);

        await UploadAsync(documents, DocumentOwner.OfTask(task.Id), "任务的老文档.md", "# 老");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await UploadAsync(documents, DocumentOwner.OfMilestone(milestone.Id), "迭代的老文档.md", "# 老");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await UploadAsync(documents, DocumentOwner.OfMilestone(milestone.Id), "迭代的新文档.md", "# 新");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await UploadAsync(documents, DocumentOwner.OfProject(project.Id), "项目文档.md", "# 项目");

        var listed = await documents.ListDocumentsAsync(null, null, 100, null);

        Assert.Equal(
            ["项目文档.md", "迭代的新文档.md", "迭代的老文档.md", "任务的老文档.md"],
            Names(listed));
    }

    [Fact]
    public async Task 按归属列_任务_迭代_项目各列各的()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12月版本");
        var task = await host.Tasks.CreateAsync(project.Id, "一");
        var documents = NewService(host);
        await UploadAsync(documents, DocumentOwner.OfTask(task.Id), "任务的.md", "# 任务");
        await UploadAsync(documents, DocumentOwner.OfMilestone(milestone.Id), "迭代的.md", "# 迭代");
        await UploadAsync(documents, DocumentOwner.OfProject(project.Id), "项目的.md", "# 项目");

        Assert.Equal(["迭代的.md"], Names(await documents.ListDocumentsAsync(
            DocumentOwner.OfMilestone(milestone.Id), null, 100, null)));
        Assert.Equal(["项目的.md"], Names(await documents.ListDocumentsAsync(
            DocumentOwner.OfProject(project.Id), null, 100, null)));
        Assert.Equal(["任务的.md"], Names(await documents.ListDocumentsAsync(
            DocumentOwner.OfTask(task.Id), null, 100, null)));

        // 这个迭代上一篇都没有：空的清单，不是报错
        var other = await host.Milestones.CreateAsync(project.Id, "1月版本");
        Assert.Empty(await documents.ListDocumentsAsync(DocumentOwner.OfMilestone(other.Id), null, 100, null));
    }

    [Fact]
    public async Task 按文件名筛_不分大小写()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var documents = NewService(host);
        await UploadAsync(documents, DocumentOwner.OfProject(project.Id), "十二月需求.md", "# 需求");
        await UploadAsync(documents, DocumentOwner.OfProject(project.Id), "PRD-架构.md", "# 架构");

        Assert.Equal(["十二月需求.md"], Names(await documents.ListDocumentsAsync(null, "需求", 100, null)));
        Assert.Equal(["PRD-架构.md"], Names(await documents.ListDocumentsAsync(null, "prd", 100, null)));
        Assert.Empty(await documents.ListDocumentsAsync(null, "没有这个词", 100, null));
    }

    [Fact]
    public async Task 列文档有上限_越界报错()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var documents = NewService(host);
        await UploadAsync(documents, DocumentOwner.OfProject(project.Id), "一.md", "# 一");
        await UploadAsync(documents, DocumentOwner.OfProject(project.Id), "二.md", "# 二");

        Assert.Single(await documents.ListDocumentsAsync(null, null, 1, null));
        await Assert.ThrowsAsync<GuanfuException>(
            () => documents.ListDocumentsAsync(null, null, 0, null));
        await Assert.ThrowsAsync<GuanfuException>(
            () => documents.ListDocumentsAsync(null, null, DocumentService.MaxListCount + 1, null));
    }

    [Fact]
    public async Task 列文档时归属给得不对报错()
    {
        using var host = new GuanfuTestHost();
        var documents = NewService(host);

        await Assert.ThrowsAsync<GuanfuException>(
            () => documents.ListDocumentsAsync(new DocumentOwner(Guid.NewGuid(), Guid.NewGuid(), null), null, 10, null));
    }

    [Fact]
    public async Task 凭证只授权了部分项目时_三层的文档都按实际项目收窄()
    {
        using var host = new GuanfuTestHost();
        var allowed = await host.Projects.CreateAsync("甲");
        var secret = await host.Projects.CreateAsync("乙");
        var allowedMilestone = await host.Milestones.CreateAsync(allowed.Id, "甲的迭代");
        var secretMilestone = await host.Milestones.CreateAsync(secret.Id, "乙的迭代");
        var allowedTask = await host.Tasks.CreateAsync(allowed.Id, "甲的活");
        var secretTask = await host.Tasks.CreateAsync(secret.Id, "乙的活");
        var documents = NewService(host);

        await UploadAsync(documents, DocumentOwner.OfProject(allowed.Id), "甲的项目文档.md", "# 甲");
        await UploadAsync(documents, DocumentOwner.OfProject(secret.Id), "乙的项目文档.md", "# 乙");
        await UploadAsync(documents, DocumentOwner.OfMilestone(allowedMilestone.Id), "甲的迭代文档.md", "# 甲");
        await UploadAsync(documents, DocumentOwner.OfMilestone(secretMilestone.Id), "乙的迭代文档.md", "# 乙");
        await UploadAsync(documents, DocumentOwner.OfTask(allowedTask.Id), "甲的任务文档.md", "# 甲");
        await UploadAsync(documents, DocumentOwner.OfTask(secretTask.Id), "乙的任务文档.md", "# 乙");

        // 挂在任务 / 迭代上的文档，项目要从它们的主人那里问出来 —— 只看文档自己那一列会漏
        Assert.Equal(
            ["甲的项目文档.md", "甲的迭代文档.md", "甲的任务文档.md"],
            Names(await documents.ListDocumentsAsync(null, null, 100, [allowed.Id])));

        // 授权了全部（空清单）就是不收窄
        Assert.Equal(6, (await documents.ListDocumentsAsync(null, null, 100, [])).Count);
    }

    [Fact]
    public async Task 普通成员列文档时_别人任务上的文档不出现()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var members = new MemberService(host.Db, host.Clock);
        var alice = await members.CreateAsync("alice", "爱丽丝", "password-1");
        var bobsTask = await host.Tasks.CreateAsync(project.Id, "鲍勃的活");
        (await host.Db.Tasks.FirstAsync(t => t.Id == bobsTask.Id)).AssigneeMemberId =
            (await members.CreateAsync("bob", "鲍勃", "password-2")).Id;
        await host.Db.SaveChangesAsync();
        var documents = NewService(host);
        await UploadAsync(documents, DocumentOwner.OfTask(bobsTask.Id), "鲍勃的.md", "# 鲍勃");
        await UploadAsync(documents, DocumentOwner.OfProject(project.Id), "共用的.md", "# 共用");

        var asAlice = NewService(
            host, new FakeScope(new MemberScope(alice.Id, "alice", "爱丽丝", MemberRole.Member)));

        Assert.Equal(["共用的.md"], Names(await asAlice.ListDocumentsAsync(null, null, 100, null)));
    }

    // ── MCP 工具 ──────────────────────────────────────────────────────

    private sealed class FakeCaller(CredentialIdentity? credential) : IAgentSessionAccessor
    {
        public CredentialIdentity? CurrentCredential { get; } = credential;

        public string? CurrentAgentId => null;

        public string? CurrentMcpSessionId => null;

        public Task<AgentSessionDto?> CurrentAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<AgentSessionDto?>(null);
    }

    [Fact]
    public async Task MCP的doc_list_按迭代列得出拆任务前放上去的需求文档()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12月版本");
        await UploadAsync(NewService(host), DocumentOwner.OfMilestone(milestone.Id), "需求.md", "# 需求");

        // 这个迭代里一个任务都没有 —— 取任务上下文那条路走不通，只有 doc_list 到得了
        var tools = new DocumentMcpTools(NewService(host));
        var result = await tools.ListAsync(milestoneId: milestone.Id);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(["需求.md"], Names(result.Documents!));
    }

    [Fact]
    public async Task MCP的doc_list_出错时给ok加error不抛异常()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12月版本");
        var tools = new DocumentMcpTools(NewService(host));

        var twoOwners = await tools.ListAsync(projectId: project.Id, milestoneId: milestone.Id);
        Assert.False(twoOwners.Ok);
        Assert.Contains("恰好", twoOwners.Error);

        var tooMany = await tools.ListAsync(limit: DocumentService.MaxListCount + 1);
        Assert.False(tooMany.Ok);
        Assert.Contains("limit", tooMany.Error);
    }

    [Fact]
    public async Task MCP的doc_list_凭证只授权一个项目时不限归属的清单也只有这个项目的()
    {
        using var host = new GuanfuTestHost();
        var allowed = await host.Projects.CreateAsync("甲");
        var secret = await host.Projects.CreateAsync("乙");
        var documents = NewService(host);
        await UploadAsync(documents, DocumentOwner.OfProject(allowed.Id), "甲.md", "# 甲");
        await UploadAsync(documents, DocumentOwner.OfProject(secret.Id), "乙.md", "# 乙");

        var credential = new CredentialIdentity(
            CredentialKind.Agent, "agent-first", [allowed.Id], "fingerprint");

        var scoped = await new DocumentMcpTools(NewService(host), sessions: new FakeCaller(credential)).ListAsync();
        var unscoped = await new DocumentMcpTools(NewService(host)).ListAsync();

        Assert.True(scoped.Ok, scoped.Error);
        Assert.True(unscoped.Ok, unscoped.Error);
        Assert.Equal(["甲.md"], Names(scoped.Documents!));
        Assert.Equal(["甲.md", "乙.md"], Names(unscoped.Documents!));
    }

    // ── 可见性（团队形态） ────────────────────────────────────────────

    [Fact]
    public async Task 普通成员也看得到挂在迭代与项目上的文档()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12月版本");
        var members = new MemberService(host.Db, host.Clock);
        var alice = await members.CreateAsync("alice", "爱丽丝", "password-1");
        var bob = await members.CreateAsync("bob", "鲍勃", "password-2");
        var bobsTask = await host.Tasks.CreateAsync(project.Id, "鲍勃的活");
        (await host.Db.Tasks.FirstAsync(t => t.Id == bobsTask.Id)).AssigneeMemberId = bob.Id;
        await host.Db.SaveChangesAsync();

        var documents = NewService(host);
        await UploadAsync(documents, DocumentOwner.OfTask(bobsTask.Id), "鲍勃的续期.md", "# 鲍勃");
        await UploadAsync(documents, DocumentOwner.OfMilestone(milestone.Id), "迭代的续期.md", "# 迭代");
        await UploadAsync(documents, DocumentOwner.OfProject(project.Id), "项目的续期.md", "# 项目");

        // 迭代和项目上的文档是这一层共用的（需求文档、架构说明），谁都看得见；
        // 挂在任务上的跟着任务走 —— 别人的活，他的文档也看不见
        var asAlice = NewService(
            host, new FakeScope(new MemberScope(alice.Id, "alice", "爱丽丝", MemberRole.Member)));

        var visible = Names(await asAlice.ListForMilestoneAsync(milestone.Id))
            .Concat(Names(await asAlice.ListForProjectAsync(project.Id)));
        Assert.Equal(["迭代的续期.md", "项目的续期.md"], visible);
        Assert.Null(await asAlice.GetAsync((await documents.ListAsync(bobsTask.Id))[0].Id));
        Assert.Equal(2, (await asAlice.SearchAcrossTasksAsync(
            new DocumentSearchScope([bobsTask.Id], IncludeShared: true), "续期")).Hits.Count);
    }
}
