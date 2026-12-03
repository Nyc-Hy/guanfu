using Guanfu.Application.Services;
using Guanfu.Domain;

namespace Guanfu.Tests;

public sealed class TaskHistoryTests
{
    [Fact]
    public async Task 产出按类型和路径分页且只在详情加载正文()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var task = await host.Tasks.CreateAsync(project.Id, "交付文件");
        var first = await host.Tasks.AddArtifactAsync(task.Id, ArtifactType.SqlScript, "建表", "CREATE TABLE t(id int);",
            externalPath: "deploy/01.sql");
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var second = await host.Tasks.AddArtifactAsync(task.Id, ArtifactType.SqlScript, "检查", "SELECT 1;",
            externalPath: "deploy/02.sql");
        await host.Tasks.AddArtifactAsync(task.Id, ArtifactType.Document, "交付说明", "说明", externalPath: "deploy/readme.md");
        var artifacts = new ArtifactService(host.Db, host.Clock);

        var pageOne = await artifacts.ListPageAsync(task.Id, 0, 1, ArtifactType.SqlScript, "DEPLOY");
        var pageTwo = await artifacts.ListPageAsync(task.Id, 1, 1, ArtifactType.SqlScript, "deploy");

        Assert.Equal(2, pageOne.Total);
        Assert.Equal(second.Id, Assert.Single(pageOne.Rows).Id);
        var row = Assert.Single(pageTwo.Rows);
        Assert.Equal(first.Id, row.Id);
        Assert.Null(row.Content);
        Assert.Equal(first.Content, (await artifacts.GetAsync(task.Id, first.Id)).Content);
        Assert.Empty((await host.Tasks.GetContextAsync(task.Id, includeActivityDetails: false)).Artifacts);
        Assert.Equal(3, (await host.Tasks.GetContextAsync(task.Id)).Artifacts.Count);
    }

    [Fact]
    public async Task 超过百条仍能翻到较早流水并读取交接摘要()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var task = await host.Tasks.CreateAsync(project.Id, "查看流水");
        await host.Tasks.ClaimAsync(task.Id, "review-agent");
        await host.Tasks.ReleaseAsync(task.Id, "review-agent", "回归通过，待复验");

        for (var index = 0; index < 101; index++)
        {
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            await host.Tasks.PostEventAsync(task.Id, $"运行记录 {index}", TaskEventSource.Agent, actor: "build-agent");
        }

        var newest = await host.Tasks.ListEventPageAsync(task.Id, 0, 100);
        var older = await host.Tasks.ListEventPageAsync(task.Id, 1, 100);
        var filtered = await host.Tasks.ListEventPageAsync(task.Id, 1, 100, TaskEventTypes.Note, TaskEventSource.Agent, "BUILD-AGENT");
        var overview = await host.Tasks.GetActivityOverviewAsync(task.Id);

        Assert.DoesNotContain(newest.Rows, evt => evt.EventType == TaskEventTypes.Released);
        Assert.Contains(older.Rows, evt => evt.EventType == TaskEventTypes.Released);
        Assert.Equal(101, filtered.Total);
        Assert.Equal("运行记录 0", Assert.Single(filtered.Rows).Note);
        Assert.Equal(newest.Total, overview.EventCount);
        Assert.Equal(1, overview.HandoffCount);
        Assert.Contains("回归通过，待复验", overview.LastHandoff?.Note);
    }
}
