using Guanfu.Domain;
using Microsoft.EntityFrameworkCore;

namespace Guanfu.Tests;

/// <summary>
/// 同标题重传产物：哪些类型算「改它」、哪些必须各留各的。
///
/// 合并的初衷是文档 —— 同一份测试报告重传就该是它的新版本。
/// 但脚本、发布记录每一条都是独立的东西，同名合并会把前一条从「当前版本」上挤下去，
/// 发版包与交付清单里就少一份。
/// </summary>
public sealed class ArtifactMergeTests
{
    private static async Task<(GuanfuTestHost Host, Guid TaskId)> NewTaskAsync()
    {
        var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("产物项目");
        var task = await host.Tasks.CreateAsync(project.Id, "登记产物的活");
        return (host, task.Id);
    }

    [Theory]
    [InlineData(ArtifactType.Plan)]
    [InlineData(ArtifactType.DesignDoc)]
    [InlineData(ArtifactType.TestReport)]
    [InlineData(ArtifactType.Document)]
    public async Task 文档类同标题重传是改它_出一版新的(ArtifactType type)
    {
        var (host, taskId) = await NewTaskAsync();
        using var _ = host;

        var first = await host.Tasks.AddArtifactAsync(taskId, type, "接口说明", "第一版", reviseByTitle: true);
        var second = await host.Tasks.AddArtifactAsync(taskId, type, "接口说明", "第二版", reviseByTitle: true);

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(2, second.Revision);
        Assert.Equal(1, await host.Db.Artifacts.CountAsync(a => a.TaskId == taskId));
    }

    [Theory]
    [InlineData(ArtifactType.SqlScript)]
    [InlineData(ArtifactType.Script)]
    [InlineData(ArtifactType.DeployRecord)]
    [InlineData(ArtifactType.Commit)]
    [InlineData(ArtifactType.Screenshot)]
    [InlineData(ArtifactType.CodeChange)]
    [InlineData(ArtifactType.Other)]
    public async Task 脚本与发布记录同标题也各留各的(ArtifactType type)
    {
        var (host, taskId) = await NewTaskAsync();
        using var _ = host;

        var first = await host.Tasks.AddArtifactAsync(taskId, type, "发布脚本", "SELECT 1;", reviseByTitle: true);
        var second = await host.Tasks.AddArtifactAsync(taskId, type, "发布脚本", "SELECT 2;", reviseByTitle: true);

        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(1, first.Revision);
        Assert.Equal(1, second.Revision);
        Assert.Equal(2, await host.Db.Artifacts.CountAsync(a => a.TaskId == taskId));

        // 两条都还是「当前版本」，各自的内容都在
        var contents = await host.Db.Artifacts.AsNoTracking()
            .Where(a => a.TaskId == taskId).Select(a => a.Content!).ToListAsync();
        Assert.Equal(["SELECT 1;", "SELECT 2;"], contents.OrderBy(c => c, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task 同标题但类型不同_请调用方另起标题()
    {
        var (host, taskId) = await NewTaskAsync();
        using var _ = host;

        await host.Tasks.AddArtifactAsync(taskId, ArtifactType.Document, "接口说明", "第一版", reviseByTitle: true);

        var error = await Assert.ThrowsAsync<GuanfuException>(() =>
            host.Tasks.AddArtifactAsync(taskId, ArtifactType.TestReport, "接口说明", "第二版", reviseByTitle: true));

        Assert.Contains("类型不同", error.Message);
    }

    [Fact]
    public async Task 历史上留了多条同标题的_不猜是哪一条()
    {
        var (host, taskId) = await NewTaskAsync();
        using var _ = host;

        // 不走合并登记出来的两条同名文档
        await host.Tasks.AddArtifactAsync(taskId, ArtifactType.Document, "接口说明", "甲");
        await host.Tasks.AddArtifactAsync(taskId, ArtifactType.Document, "接口说明", "乙");

        var error = await Assert.ThrowsAsync<GuanfuException>(() =>
            host.Tasks.AddArtifactAsync(taskId, ArtifactType.Document, "接口说明", "丙", reviseByTitle: true));

        Assert.Contains("artifactId", error.Message);
        Assert.Equal(2, await host.Db.Artifacts.CountAsync(a => a.TaskId == taskId));
    }

    [Fact]
    public async Task 不要求合并时同标题照样新建()
    {
        var (host, taskId) = await NewTaskAsync();
        using var _ = host;

        var first = await host.Tasks.AddArtifactAsync(taskId, ArtifactType.TestReport, "报告", "第一版");
        var second = await host.Tasks.AddArtifactAsync(taskId, ArtifactType.TestReport, "报告", "第二版");

        Assert.NotEqual(first.Id, second.Id);
    }
}
