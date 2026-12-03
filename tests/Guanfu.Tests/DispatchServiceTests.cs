using Microsoft.EntityFrameworkCore;
using Guanfu.Application.Services;
using Guanfu.Domain;

namespace Guanfu.Tests;

/// <summary>
/// 调度视图：现在什么能干、什么卡着、谁在干。
///
/// agent-native PM 缺的就是这块 —— 以前 agent 得自己 list 一堆任务、
/// 自己猜哪个能开工、自己算「我是不是该等那个」。
/// </summary>
public class DispatchServiceTests
{
    [Fact]
    public async Task 没有依赖的活是能干活的()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var task = await host.Tasks.CreateAsync(project.Id, "能干的活");

        var board = await new DispatchService(host.Db, host.Clock).GetAsync(project.Id);

        Assert.Equal(1, board.ReadyCount);
        Assert.Single(board.Ready);
        Assert.Equal(task.Id, board.Ready[0].Id);
        Assert.Equal(0, board.Ready[0].BlockDepth);
    }

    [Fact]
    public async Task 手动阻塞会退出开工和推荐列表并保留原因()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var task = await host.Tasks.CreateAsync(project.Id, "等待外部确认");
        await host.Tasks.ChangeStatusAsync(task.Id, Domain.TaskStatus.DocsReady);
        await host.Tasks.ChangeStatusAsync(task.Id, Domain.TaskStatus.Blocked, "等外部确认");
        var service = new DispatchService(host.Db, host.Clock);

        var board = await service.GetAsync(project.Id);

        Assert.Empty(board.Ready);
        Assert.Equal("等外部确认", Assert.Single(board.Blocked).BlockReason);
        Assert.Empty(await service.SuggestAsync(project.Id));
        await host.Tasks.ChangeStatusAsync(task.Id, Domain.TaskStatus.DocsReady);
        Assert.Equal(task.Id, Assert.Single(await service.SuggestAsync(project.Id)).TaskId);
    }

    [Fact]
    public async Task 调度先确定迭代再分页且保留跨迭代依赖()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var earlier = await host.Milestones.CreateAsync(project.Id, "先行版本");
        var target = await host.Milestones.CreateAsync(project.Id, "目标版本");
        var blocker = await host.Tasks.CreateAsync(project.Id, "外部前置", milestoneId: earlier.Id);
        await host.Tasks.CreateAsync(project.Id, "待排期");
        await host.Tasks.CreateAsync(project.Id, "目标一", milestoneId: target.Id);
        await host.Tasks.CreateAsync(project.Id, "目标二", milestoneId: target.Id);
        var waiting = await host.Tasks.CreateAsync(project.Id, "目标三", milestoneId: target.Id);
        await host.Dependencies.AddAsync(waiting.Id, blocker.Id);
        var service = new DispatchService(host.Db, host.Clock);
        var filter = new DispatchFilter("ready", target.Id, false, "", null, null);

        var first = await service.GetPageAsync(project.Id, filter, 0, 1);
        var second = await service.GetPageAsync(project.Id, filter, 1, 1);

        Assert.Equal(2, first.Total);
        Assert.Equal(1, first.Board.BlockedCount);
        Assert.NotEqual(Assert.Single(first.Tasks).Id, Assert.Single(second.Tasks).Id);
        var blocked = await service.GetPageAsync(project.Id, filter with { View = "blocked" }, 0, 10);
        Assert.Contains(blocker.Key!, Assert.Single(blocked.Tasks).BlockedBy);
        var unscheduled = await service.GetPageAsync(project.Id, filter with { Unscheduled = true }, 0, 10);
        Assert.Equal("待排期", Assert.Single(unscheduled.Tasks).Title);
    }

    [Fact]
    public async Task 前置没做完的活是卡着的()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var blocker = await host.Tasks.CreateAsync(project.Id, "前置");
        var task = await host.Tasks.CreateAsync(project.Id, "被挡的");

        await host.Dependencies.AddAsync(task.Id, blocker.Id);

        var board = await new DispatchService(host.Db, host.Clock).GetAsync(project.Id);

        // 前置任务本身是能干的（它没有依赖）—— 能干的桶里应该有它
        Assert.Equal(1, board.ReadyCount);
        Assert.Equal(1, board.BlockedCount);
        Assert.Equal(task.Id, board.Blocked[0].Id);
        Assert.Equal(1, board.Blocked[0].PendingDependencies);
        Assert.Equal([blocker.Key!], board.Blocked[0].BlockedBy);
        Assert.Equal(1, board.Blocked[0].BlockDepth);
    }

    [Fact]
    public async Task 前置做完了就解锁()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var blocker = await host.Tasks.CreateAsync(project.Id, "前置");
        var task = await host.Tasks.CreateAsync(project.Id, "被挡的");

        await host.Dependencies.AddAsync(task.Id, blocker.Id);

        // 前置走到「已完成」
        await host.Tasks.ChangeStatusAsync(blocker.Id, Domain.TaskStatus.DocsReady);
        await host.Tasks.ChangeStatusAsync(blocker.Id, Domain.TaskStatus.Planned);
        await host.Tasks.ChangeStatusAsync(blocker.Id, Domain.TaskStatus.InDev);
        await host.Tasks.ChangeStatusAsync(blocker.Id, Domain.TaskStatus.Testing);
        await host.Tasks.ChangeStatusAsync(blocker.Id, Domain.TaskStatus.Review);
        await host.Tasks.ChangeStatusAsync(blocker.Id, Domain.TaskStatus.Done);

        var board = await new DispatchService(host.Db, host.Clock).GetAsync(project.Id);

        Assert.Equal(1, board.ReadyCount);
        Assert.Equal(0, board.BlockedCount);
    }

    [Fact]
    public async Task 领着活的不算能干()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var task = await host.Tasks.CreateAsync(project.Id, "被领的");

        await host.Tasks.ClaimAsync(task.Id, "agent-a");

        var board = await new DispatchService(host.Db, host.Clock).GetAsync(project.Id);

        Assert.Equal(0, board.ReadyCount);
        Assert.Equal(1, board.InProgressCount);
        Assert.Equal("agent-a", board.InProgress[0].ClaimedBy);
    }

    [Fact]
    public async Task 租约过期就又能干了()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var task = await host.Tasks.CreateAsync(project.Id, "租约过的");

        await host.Tasks.ClaimAsync(task.Id, "agent-a", leaseMinutes: 10);
        host.Clock.Advance(TimeSpan.FromMinutes(11));

        var board = await new DispatchService(host.Db, host.Clock).GetAsync(project.Id);

        Assert.Equal(1, board.ReadyCount);
        Assert.Equal(0, board.InProgressCount);
    }

    [Fact]
    public async Task 阻塞链的深度要算出来()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");

        var bottom = await host.Tasks.CreateAsync(project.Id, "最底层");
        var middle = await host.Tasks.CreateAsync(project.Id, "中间层");
        var top = await host.Tasks.CreateAsync(project.Id, "最上层");

        // bottom ← middle ← top
        await host.Dependencies.AddAsync(middle.Id, bottom.Id);
        await host.Dependencies.AddAsync(top.Id, middle.Id);

        var board = await new DispatchService(host.Db, host.Clock).GetAsync(project.Id);

        var topItem = board.Blocked.Single(t => t.Id == top.Id);
        var middleItem = board.Blocked.Single(t => t.Id == middle.Id);

        Assert.Equal(2, topItem.BlockDepth);
        Assert.Equal(1, middleItem.BlockDepth);

        // 等得越久的越靠前
        Assert.Equal(top.Id, board.Blocked[0].Id);
    }

    [Fact]
    public async Task 做完的和归档的不占位子()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var done = await host.Tasks.CreateAsync(project.Id, "做完了的");
        var archived = await host.Tasks.CreateAsync(project.Id, "归档的");

        await host.Tasks.ChangeStatusAsync(done.Id, Domain.TaskStatus.DocsReady);
        await host.Tasks.ChangeStatusAsync(done.Id, Domain.TaskStatus.Planned);
        await host.Tasks.ChangeStatusAsync(done.Id, Domain.TaskStatus.InDev);
        await host.Tasks.ChangeStatusAsync(done.Id, Domain.TaskStatus.Testing);
        await host.Tasks.ChangeStatusAsync(done.Id, Domain.TaskStatus.Review);
        await host.Tasks.ChangeStatusAsync(done.Id, Domain.TaskStatus.Done);
        await host.Tasks.SetArchivedAsync(archived.Id, true);

        var board = await new DispatchService(host.Db, host.Clock).GetAsync(project.Id);

        Assert.Equal(0, board.ReadyCount);
        Assert.Equal(0, board.BlockedCount);
    }

    [Fact]
    public async Task 正在干的活标出是谁在干()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("P");
        var task = await host.Tasks.CreateAsync(project.Id, "正在干的");

        await host.Tasks.ClaimAsync(task.Id, "agent-a");

        var board = await new DispatchService(host.Db, host.Clock).GetAsync(project.Id);

        // 看板上「正在发生」的活要带上是谁认领的
        Assert.Equal("agent-a", board.InProgress[0].ClaimedBy);
    }
}
