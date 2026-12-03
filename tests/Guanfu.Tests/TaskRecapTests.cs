using Guanfu.Application.Services;
using Guanfu.Domain;

namespace Guanfu.Tests;

public sealed class TaskRecapTests
{
    [Fact]
    public async Task 分页回顾不会漏掉安静的任务或同一时刻之后写入的事件()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var recap = new TaskRecapService(host.Db, host.Clock);
        var before = await recap.GetPositionAsync();
        var output = await host.Tasks.CreateAsync(project.Id, "交付文件");
        await host.Tasks.ChangeStatusAsync(output.Id, TaskStatus.DocsReady);
        await host.Tasks.AddArtifactAsync(output.Id, ArtifactType.Script, "处理脚本");
        var busy = await host.Tasks.CreateAsync(project.Id, "频繁更新");
        for (var i = 0; i < 101; i++)
        {
            host.Db.StatusEvents.Add(new StatusEvent { TaskId = busy.Id, CreatedAt = host.Clock.UtcNow });
        }

        await host.Db.SaveChangesAsync();
        var snapshot = await recap.GetPositionAsync();
        await host.Tasks.ChangeStatusAsync(output.Id, TaskStatus.Blocked, "等外部确认");
        var first = await recap.GetPageAsync(before.Latest, snapshot, 0, 1);
        var second = await recap.GetPageAsync(before.Latest, snapshot, 1, 1);

        Assert.Equal(2, first.Total);
        Assert.Equal(busy.Id, Assert.Single(first.Rows).Id);
        var row = Assert.Single(second.Rows);
        Assert.Equal(output.Id, row.Id);
        Assert.Equal(TaskStatus.DocsReady, row.To);
        Assert.Equal("处理脚本", Assert.Single(row.Artifacts).Title);
        Assert.Equal("等外部确认", row.BlockReason);
        var next = await recap.GetPageAsync(snapshot.Latest, await recap.GetPositionAsync(), 0, 20);
        Assert.Equal(TaskStatus.Blocked, Assert.Single(next.Rows).To);
        var firstVisit = await recap.GetPageAsync(null, snapshot, 0, 20);
        Assert.Equal(2, firstVisit.Total);
    }

    [Fact]
    public async Task 归档的任务不进回顾()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var recap = new TaskRecapService(host.Db, host.Clock);
        var before = await recap.GetPositionAsync();
        var kept = await host.Tasks.CreateAsync(project.Id, "还留着");
        var gone = await host.Tasks.CreateAsync(project.Id, "已归档");
        await host.Tasks.ChangeStatusAsync(kept.Id, TaskStatus.DocsReady);
        await host.Tasks.ChangeStatusAsync(gone.Id, TaskStatus.DocsReady);
        await host.Tasks.SetArchivedAsync(gone.Id, true);
        var snapshot = await recap.GetPositionAsync();

        var page = await recap.GetPageAsync(before.Latest, snapshot, 0, 20);

        // 归档不是删除（流水、产物都留着），但它已经不在人眼前了 ——
        // 摆进「自上次查看以来」只会让人以为有活要跟。
        Assert.Equal(1, page.Total);
        Assert.Equal(kept.Id, Assert.Single(page.Rows).Id);
    }
}
