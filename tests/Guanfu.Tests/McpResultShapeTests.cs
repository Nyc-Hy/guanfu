using System.Text;
using Guanfu.Application;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;
using Guanfu.Documents;
using Guanfu.Mcp;

namespace Guanfu.Tests;

/// <summary>
/// MCP 工具的**返回形状**。
///
/// 反馈里踩过的坑：同一个工具换一次传参，返回形状就变（单文件给 document、多文件把它置空），
/// 或者把值嵌在 milestone 里、别的工具却摊在顶层 —— 脚本得先判断形状才能取值。
/// 这里把「形状固定、字段扁平」钉住。
/// </summary>
public sealed class McpResultShapeTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "wb-shape-" + Guid.NewGuid().ToString("N"));

    private sealed class TempDocumentStore(string root) : IDocumentStore
    {
        public async Task<StoredFile> SaveAsync(
            Guid taskId, string fileName, Stream content, CancellationToken cancellationToken = default)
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

    private (GuanfuTestHost Host, DocumentMcpTools Tools) NewDocumentTools()
    {
        var host = new GuanfuTestHost();
        var registry = new DocumentParserRegistry([new MarkdownDocumentParser()]);
        var documents = new DocumentService(host.Db, registry, new TempDocumentStore(_root), host.Clock);
        return (host, new DocumentMcpTools(documents));
    }

    [Fact]
    public async Task 单文件上传时两个字段都在()
    {
        var (host, tools) = NewDocumentTools();
        using var _ = host;
        var project = await host.Projects.CreateAsync("形状项目");
        var task = await host.Tasks.CreateAsync(project.Id, "写接口");

        var result = await tools.UploadAsync(taskId: task.Id, fileName: "需求.md", content: "# 需求");

        Assert.True(result.Ok);
        Assert.NotNull(result.Document);
        Assert.NotNull(result.Documents);
        Assert.Equal("需求.md", Assert.Single(result.Documents!).FileName);
        Assert.Equal(result.Document!.Id, result.Documents![0].Id);
    }

    [Fact]
    public async Task 多文件上传时document也填第一个而不是空()
    {
        var (host, tools) = NewDocumentTools();
        using var _ = host;
        var project = await host.Projects.CreateAsync("形状项目");
        var task = await host.Tasks.CreateAsync(project.Id, "写接口");

        var result = await tools.UploadAsync(taskId: task.Id, documents:
        [
            new DocUploadItem("一.md", "# 一"),
            new DocUploadItem("二.md", "# 二")
        ]);

        Assert.True(result.Ok);
        Assert.Equal(2, result.Documents!.Count);
        // 以前这里是 null —— 脚本读到就以为没传上去
        Assert.NotNull(result.Document);
        Assert.Equal("一.md", result.Document!.FileName);
        Assert.Equal(result.Documents[0].Id, result.Document.Id);
    }

    [Fact]
    public async Task 全部失败时形状不变()
    {
        var (host, tools) = NewDocumentTools();
        using var _ = host;
        var project = await host.Projects.CreateAsync("形状项目");
        var task = await host.Tasks.CreateAsync(project.Id, "写接口");

        var result = await tools.UploadAsync(taskId: task.Id, documents:
        [
            new DocUploadItem("坏一.exe", "x"),
            new DocUploadItem("坏二.exe", "y")
        ]);

        Assert.False(result.Ok);
        Assert.Null(result.Document);
        Assert.Empty(result.Documents!);
        Assert.Equal(2, result.Failures!.Count);
    }

    [Fact]
    public async Task 新建里程碑的编号摊在顶层()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("形状项目");
        var tools = new PlanningMcpTools(host.Milestones, new MetricsService(host.Db, host.Clock), host.Projects, host.Tasks);

        var created = await tools.CreateMilestoneAsync(project.Id, "v1.0");

        Assert.True(created.Ok);
        // 顶层取值（脚本以前按顶层取 id 取不到）
        Assert.Equal(created.Milestone!.Id, created.Id);
        Assert.Equal("v1.0", created.Name);
        Assert.Equal(project.Id, created.ProjectId);
        Assert.Equal(nameof(MilestoneKind.Release), created.Kind);

        var updated = await tools.UpdateMilestoneAsync(created.Milestone.Id, name: "v1.1");
        Assert.True(updated.Ok);
        Assert.Equal(created.Milestone.Id, updated.Id);
        Assert.Equal("v1.1", updated.Name);
    }

    [Fact]
    public async Task 新建项目的编号摊在顶层()
    {
        using var host = new GuanfuTestHost();
        var tools = new PlanningMcpTools(host.Milestones, new MetricsService(host.Db, host.Clock), host.Projects, host.Tasks);

        var created = await tools.CreateProjectAsync("扁平项目", "说明");

        Assert.True(created.Ok);
        Assert.Equal(created.Project!.Id, created.Id);
        Assert.Equal("扁平项目", created.Name);
        Assert.Equal("说明", created.Description);
    }

    [Fact]
    public async Task 流水带总数与分页()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("形状项目");
        var task = await host.Tasks.CreateAsync(project.Id, "写接口");
        for (var i = 0; i < 4; i++)
        {
            await host.Tasks.PostEventAsync(task.Id, $"动态 {i}", TaskEventSource.Agent, "agent-a");
        }

        var tools = new GuanfuMcpTools(
            host.Projects, host.Tasks, host.Approvals, host.Audit, host.Dependencies, host.Exports, db: host.Db);

        var firstPage = await tools.ListEventsAsync(task.Id, limit: 2);
        Assert.True(firstPage.Ok);
        Assert.Equal(2, firstPage.Events!.Count);
        Assert.True(firstPage.Total > 2);
        Assert.True(firstPage.HasMore);
        Assert.Equal(0, firstPage.Offset);

        var lastPage = await tools.ListEventsAsync(task.Id, limit: 2, offset: firstPage.Total - 1);
        Assert.True(lastPage.Ok);
        Assert.Single(lastPage.Events!);
        Assert.False(lastPage.HasMore);
    }

    [Fact]
    public async Task 取单个任务带着事件摘要()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("形状项目");
        var task = await host.Tasks.CreateAsync(project.Id, "写接口");
        // 测试时钟是定格的：同一刻写的两条流水只能靠 Id 排先后，这里把时间拨开
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        await host.Tasks.PostEventAsync(task.Id, "开工了", TaskEventSource.Agent, "agent-a");

        var detail = await host.Tasks.GetAsync(task.Id);
        Assert.NotNull(detail);
        Assert.Equal(2, detail!.EventCount);
        Assert.NotNull(detail.LastEvent);
        Assert.Equal("开工了", detail.LastEvent!.Note);

        // 列表里不填（不逐条查）
        var listed = await host.Tasks.ListAsync(project.Id);
        Assert.Null(Assert.Single(listed).EventCount);
    }

    [Fact]
    public async Task 流水取不到时形状也不变()
    {
        using var host = new GuanfuTestHost();
        var tools = new GuanfuMcpTools(
            host.Projects, host.Tasks, host.Approvals, host.Audit, host.Dependencies, host.Exports);

        // 任务不存在：失败也要是同一个形状，events 是空数组而不是 null
        var result = await tools.ListEventsAsync(Guid.NewGuid());

        Assert.False(result.Ok);
        Assert.False(string.IsNullOrEmpty(result.Error));
        Assert.NotNull(result.Events);
        Assert.Empty(result.Events);
        Assert.Equal(0, result.Total);
        Assert.False(result.HasMore);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
