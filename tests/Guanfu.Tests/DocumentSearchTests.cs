using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Guanfu.Application;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;
using Guanfu.Documents;
using Guanfu.Infrastructure;

namespace Guanfu.Tests;

/// <summary>
/// 跨任务搜文档。
///
/// 以前是逐任务、逐文档地各查两次 —— 一次搜索就是几百条查询；
/// 现在一条查询取文档、解析缓存成批读。
/// 行为不能跟着变：搜到什么、按什么顺序、上限怎么截、读不了的怎么处理，都在这里钉住。
/// </summary>
public sealed class DocumentSearchTests : IDisposable
{
    private readonly string _root = TestDirectory.Create("wb-doc-search-");

    public void Dispose()
    {
        TestDirectory.Delete(_root);
        GC.SuppressFinalize(this);
    }

    private sealed class FakeScope(MemberScope? scope) : ICurrentMemberScope
    {
        public MemberScope? Current { get; set; } = scope;
    }

    /// <summary>
    /// 解析时抛一个「回填里以前认不出」的异常。
    /// ParseAsync 自己只兜 IOException / InvalidOperationException / UnauthorizedAccessException，
    /// 别的异常会一路冒到回填循环 —— 那里得按文档粒度兜住，不然整批卡在这一篇上。
    /// </summary>
    private sealed class ThrowingJsonParser : IDocumentParser
    {
        public DocFormat Format => DocFormat.Json;

        public int ParserVersion => 1;

        public bool CanParse(string fileName) => fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

        public Task<ParsedDocDto> ParseAsync(Stream stream, string fileName, CancellationToken cancellationToken) =>
            throw new NotSupportedException("解析器炸了");
    }

    private DocumentService NewService(
        GuanfuTestHost host,
        ICurrentMemberScope? scope = null,
        QueryCounter? counter = null,
        IDocumentParserRegistry? parsers = null)
    {
        var options = counter is null
            ? new DbContextOptionsBuilder<GuanfuDbContext>().UseSqlite(host.Db.Database.GetDbConnection()).Options
            : QueryCounter.OptionsFor(host.Db, counter);

        var registry = parsers ?? new DocumentParserRegistry([new MarkdownDocumentParser()]);
        return new DocumentService(
            new GuanfuDbContext(options),
            registry,
            new FileDocumentStore(Options.Create(new GuanfuOptions { HomeDirectory = _root })),
            host.Clock,
            scope);
    }

    private static async Task<DocumentDto> UploadAsync(
        DocumentService documents, Guid taskId, string fileName, string content)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
        return await documents.UploadAsync(taskId, fileName, stream);
    }

    private static string[] Names(DocumentSearchResultDto result) =>
        result.Hits.Select(h => h.Document.FileName).ToArray();

    [Fact]
    public async Task 内容命中能跨任务找到_按任务顺序再按上传顺序()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var first = await host.Tasks.CreateAsync(project.Id, "甲");
        var second = await host.Tasks.CreateAsync(project.Id, "乙");
        var documents = NewService(host);

        await UploadAsync(documents, first.Id, "背景.md", "# 背景\n\n没有要找的词。\n");
        await UploadAsync(documents, second.Id, "接口.md", "# 接口\n\n这里提到续期登录。\n");
        await UploadAsync(documents, first.Id, "需求.md", "# 需求\n\n登录续期要做。\n");

        var result = await documents.SearchAcrossTasksAsync(
            new DocumentSearchScope([first.Id, second.Id]), "续期");

        Assert.Equal(0, result.Skipped);
        Assert.Equal(new[] { "需求.md", "接口.md" }, Names(result));
        Assert.Equal(new Guid?[] { first.Id, second.Id }, result.Hits.Select(h => h.TaskId).ToArray());
        Assert.All(result.Hits, hit => Assert.False(hit.NameMatch));
        Assert.Contains("续期", result.Hits[0].Hits[0].Text);
    }

    [Fact]
    public async Task 全局索引回填后能在旧任务文档中找到正文()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var task = await host.Tasks.CreateAsync(project.Id, "旧任务");
        var documents = NewService(host);
        var old = await UploadAsync(documents, task.Id, "旧接口.md", "# 接口\n\n特有的续期字段");
        for (var index = 0; index < 21; index++)
        {
            host.Clock.Advance(TimeSpan.FromDays(1));
            await UploadAsync(documents, task.Id, $"材料{index}.md", "# 日常材料");
        }

        // 入库即解析：新文档已经带着搜索正文了。要测「旧文档回填」，把这几篇改回
        // 升级前的状态（索引版本是旧版、没有正文），再换一个服务实例来查。
        foreach (var document in host.Db.Documents)
        {
            document.SearchText = null;
            document.SearchIndexVersion = 1;
        }
        await host.Db.SaveChangesAsync();
        documents = NewService(host);

        var before = await documents.SearchGlobalAsync("续期字段", 1);
        Assert.Empty(before.Hits);
        Assert.Equal(22, before.Pending);
        while (await documents.IndexPendingAsync(10) == 10)
        {
        }

        var result = await documents.SearchGlobalAsync("续期字段", 1);
        var hit = Assert.Single(result.Hits);
        Assert.Equal(old.Id, hit.Document.Id);
        Assert.Equal(task.Id, hit.TaskId);
        Assert.Contains("续期字段", Assert.Single(hit.Hits).Text);
        Assert.Equal(0, result.Pending);
    }

    [Fact]
    public async Task 表格里的单元格也搜得到_旧索引会回填()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var task = await host.Tasks.CreateAsync(project.Id, "甲");
        var documents = NewService(host);

        // 要找的词只在表格的单元格里，标题和正文段落都没有
        await UploadAsync(documents, task.Id, "字段清单.md",
            "# 字段清单\n\n正文里没有那个词。\n\n| 字段 | 说明 |\n| --- | --- |\n| 续期令牌 | 登录续签用 |\n");

        var scoped = await documents.SearchAcrossTasksAsync(new DocumentSearchScope([task.Id]), "续期令牌");
        var hit = Assert.Single(scoped.Hits);
        Assert.False(hit.NameMatch);
        Assert.Contains("续期令牌", Assert.Single(hit.Hits).Text);

        // 全局搜索走的是索引文本：按任务范围搜过一遍并不回填它
        while (await documents.IndexPendingAsync(10) == 10)
        {
        }

        var indexed = await documents.SearchGlobalAsync("续期令牌", 10);
        Assert.Equal(task.Id, Assert.Single(indexed.Hits).TaskId);
        Assert.Equal(0, indexed.Pending);

        // 索引还是上一版（没收表格）的老文档：要被认成「待回填」，回填后才搜得到。
        // 换一个新的服务实例 —— 回填在产品里是另一次请求做的，不带着上面读过的实体。
        var stored = await host.Db.Documents.SingleAsync(d => d.FileName == "字段清单.md");
        stored.SearchText = "# 字段清单 正文里没有那个词。";
        stored.SearchIndexVersion = 1;
        await host.Db.SaveChangesAsync();
        documents = NewService(host);

        var stale = await documents.SearchGlobalAsync("续期令牌", 10);
        Assert.Empty(stale.Hits);
        Assert.Equal(1, stale.Pending);
        Assert.Equal(1, await documents.IndexPendingAsync(10));

        Assert.Equal(task.Id, Assert.Single((await documents.SearchGlobalAsync("续期令牌", 10)).Hits).TaskId);
    }

    [Fact]
    public async Task 文件名命中不用读内容()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var task = await host.Tasks.CreateAsync(project.Id, "甲");
        var documents = NewService(host);

        await UploadAsync(documents, task.Id, "登录接口说明.md", "# 说明\n\n正文里没有那个词。\n");

        // MaxScanDocuments = 0：一篇内容都不读，只比文件名
        var result = await documents.SearchAcrossTasksAsync(
            new DocumentSearchScope([task.Id], MaxScanDocuments: 0), "接口说明");

        var hit = Assert.Single(result.Hits);
        Assert.True(hit.NameMatch);
        Assert.Empty(hit.Hits);
        Assert.Equal(task.Id, hit.TaskId);
    }

    [Fact]
    public async Task 查询数不跟着文档数走()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var counter = new QueryCounter();
        var documents = NewService(host, counter: counter);

        // 8 个任务 × 5 篇。以前是每个任务一条 + 每篇两条 = 48 条查询
        var taskIds = new List<Guid>();
        for (var t = 0; t < 8; t++)
        {
            var current = await host.Tasks.CreateAsync(project.Id, $"任务 {t}");
            taskIds.Add(current.Id);
            for (var d = 0; d < 5; d++)
            {
                await UploadAsync(documents, current.Id, $"文档{d}.md", $"# 文档 {d}\n\n正文里提到续期。\n");
            }
        }

        var scope = new DocumentSearchScope(taskIds);

        // 第一次：都没解析过，逐篇解析并写缓存（这一步本来就免不了逐篇做）
        var first = await documents.SearchAcrossTasksAsync(scope, "续期");
        Assert.Equal(40, first.Hits.Count);
        Assert.Equal(0, first.Skipped);

        // 第二次：全部走缓存。查询数只跟「批数」有关，不跟文档数、任务数走。
        counter.Selects = 0;
        var second = await documents.SearchAcrossTasksAsync(scope, "续期");

        Assert.Equal(40, second.Hits.Count);
        // 一条取文档 + 每批（25 篇）两条读缓存：40 篇是 5 条。留点余量，别把批大小钉死在断言里。
        Assert.InRange(counter.Selects, 1, 10);
    }

    [Fact]
    public async Task 上限管用()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var task = await host.Tasks.CreateAsync(project.Id, "甲");
        var documents = NewService(host);

        // 第一篇只命中文件名，正文里没有；后两篇命中内容
        await UploadAsync(documents, task.Id, "续期说明.md", "# 说明\n\n没有那个词。\n");
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        await UploadAsync(documents, task.Id, "乙.md", "# 乙\n\n续期要做。\n");
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        await UploadAsync(documents, task.Id, "丙.md", "# 丙\n\n续期也要做。\n");

        // 内容匹配只做第一篇（它没有命中）→ 只剩文件名那一条
        var scanOne = await documents.SearchAcrossTasksAsync(
            new DocumentSearchScope([task.Id], MaxScanDocuments: 1), "续期");
        Assert.Equal(new[] { "续期说明.md" }, Names(scanOne));

        // 命中数（文件名 + 内容）到了 2 就停：第三篇不会被扫到
        var stopEarly = await documents.SearchAcrossTasksAsync(
            new DocumentSearchScope([task.Id], StopAfter: 2), "续期");
        Assert.Equal(new[] { "续期说明.md", "乙.md" }, Names(stopEarly));

        // 不限：三篇都算命中，文件名那篇也带着它的内容结果（没有命中就是空）
        var all = await documents.SearchAcrossTasksAsync(new DocumentSearchScope([task.Id]), "续期");
        Assert.Equal(new[] { "续期说明.md", "乙.md", "丙.md" }, Names(all));
        Assert.Empty(all.Hits[0].Hits);
        Assert.NotEmpty(all.Hits[2].Hits);
    }

    [Fact]
    public async Task 单篇读不了不拖垮整组_记成跳过()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var task = await host.Tasks.CreateAsync(project.Id, "甲");
        var documents = NewService(host);

        // 原件指向数据目录之外：读它会被路径边界拒掉
        host.Db.Documents.Add(new Document
        {
            TaskId = task.Id,
            FileName = "坏了.md",
            StoredPath = "../outside.md",
            Format = DocFormat.Markdown,
            UploadedAt = host.Clock.UtcNow
        });
        await host.Db.SaveChangesAsync();

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        await UploadAsync(documents, task.Id, "好的.md", "# 好\n\n续期要做。\n");

        var result = await documents.SearchAcrossTasksAsync(new DocumentSearchScope([task.Id]), "续期");

        Assert.Equal(1, result.Skipped);
        Assert.Equal(new[] { "好的.md" }, Names(result));
    }

    [Fact]
    public async Task 普通成员只搜得到自己任务的文档()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var members = new MemberService(host.Db, host.Clock);
        var alice = await members.CreateAsync("alice", "爱丽丝", "password-1");
        var bob = await members.CreateAsync("bob", "鲍勃", "password-2");

        var mine = await host.Tasks.CreateAsync(project.Id, "爱丽丝的活");
        // 分给了别人：对爱丽丝不可见（没分派的活人人都看得见，所以得真分出去）
        var theirs = await host.Tasks.CreateAsync(project.Id, "鲍勃的活");
        (await host.Db.Tasks.FirstAsync(t => t.Id == mine.Id)).AssigneeMemberId = alice.Id;
        (await host.Db.Tasks.FirstAsync(t => t.Id == theirs.Id)).AssigneeMemberId = bob.Id;
        await host.Db.SaveChangesAsync();

        var documents = NewService(host);
        await UploadAsync(documents, mine.Id, "我的.md", "# 我的\n\n续期要做。\n");
        await UploadAsync(documents, theirs.Id, "别人的.md", "# 别人的\n\n续期要做。\n");

        var scope = new DocumentSearchScope([mine.Id, theirs.Id]);
        var asAlice = await NewService(
            host, new FakeScope(new MemberScope(alice.Id, "alice", "爱丽丝", MemberRole.Member)))
            .SearchAcrossTasksAsync(scope, "续期");

        Assert.Equal(new[] { "我的.md" }, Names(asAlice));
    }

    [Fact]
    public async Task 回填时单篇炸了不拖住整批()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var task = await host.Tasks.CreateAsync(project.Id, "甲");
        var documents = NewService(host,
            parsers: new DocumentParserRegistry([new ThrowingJsonParser(), new MarkdownDocumentParser()]));

        // 排头那篇一解析就抛；后面那篇是好的
        await UploadAsync(documents, task.Id, "炸了.json", "{}");
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        await UploadAsync(documents, task.Id, "好的.md", "# 好\n\n续期要做。\n");

        // 好的那篇入库时已经解析并索引了，待回填的只有排头这篇解析就炸的；
        // 整批照常走完（以前会在这里抛出去，后台作业下一轮又从这一篇排头重来）
        Assert.Equal(1, await documents.IndexPendingAsync(10));

        var broken = await host.Db.Documents.AsNoTracking().SingleAsync(d => d.FileName == "炸了.json");
        Assert.Null(broken.SearchText);
        Assert.NotNull(broken.SearchIndexVersion);
        Assert.Equal("解析器炸了", broken.ParseError);

        var result = await documents.SearchGlobalAsync("续期", 10);
        Assert.Equal(new[] { "好的.md" }, Names(result));
        Assert.Equal(0, result.Pending);
        Assert.Equal(1, result.Skipped);
    }

    [Fact]
    public async Task 文件名大小写不敏感认非_ASCII()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var task = await host.Tasks.CreateAsync(project.Id, "甲");
        var documents = NewService(host);

        await UploadAsync(documents, task.Id, "Ünïcode-需求.md", "# 需求\n\n正文里没有那个词。\n");

        // SQLite 的 lower() 只折叠 ASCII：以前这个搜不到（`Ü`/`ï` 原样留着）
        var result = await documents.SearchGlobalAsync("ünïcode", 10);

        var hit = Assert.Single(result.Hits);
        Assert.Equal("Ünïcode-需求.md", hit.Document.FileName);
        Assert.True(hit.NameMatch);
        Assert.Empty(hit.Hits);
    }
}
