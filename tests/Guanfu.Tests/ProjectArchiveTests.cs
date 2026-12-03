using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Guanfu.Infrastructure;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;

namespace Guanfu.Tests;

/// <summary>
/// 项目归档：收起来但不是删除。
///
/// 误建的项目以前永久挂在侧栏 —— 任务能归档、迭代能删，项目没有出口。
/// 归档之后：项目列表、侧栏、总览里不再出现，里面的任务也默认不列出来，
/// agent 不能再往里面建任务；流水、产物、评审全都留着，恢复之后原样回来。
/// </summary>
public class ProjectArchiveTests
{
    // ── 项目自己 ─────────────────────────────────────────────────────

    [Fact]
    public async Task 归档后项目列表不再出现_要列得显式带上归档的()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("误建的项目");

        var archived = await host.Projects.SetArchivedAsync(project.Id, true);

        Assert.True(archived.IsArchived);
        Assert.Equal(host.Clock.UtcNow, archived.ArchivedAt);

        Assert.Empty(await host.Projects.ListAsync());
        var listed = await host.Projects.ListAsync(includeArchived: true);
        Assert.True(Assert.Single(listed).IsArchived);
    }

    [Fact]
    public async Task 没归档的项目照常列出来()
    {
        using var host = new GuanfuTestHost();
        await host.Projects.CreateAsync("在用的项目");
        await host.Projects.CreateAsync("误建的项目");
        var junk = (await host.Projects.ListAsync())[1];

        await host.Projects.SetArchivedAsync(junk.Id, true);

        var listed = await host.Projects.ListAsync();
        Assert.Equal("在用的项目", Assert.Single(listed).Name);
    }

    [Fact]
    public async Task 侧栏查询有一万条历史任务也只访问项目表()
    {
        using var host = new GuanfuTestHost();
        var active = await host.Projects.CreateAsync("在用的项目");
        var archived = await host.Projects.CreateAsync("归档项目");
        await host.Projects.SetArchivedAsync(archived.Id, true);
        host.Db.Tasks.AddRange(Enumerable.Range(0, 10_000).Select(index => new TaskItem
        {
            ProjectId = index % 2 == 0 ? active.Id : archived.Id,
            Title = $"历史任务 {index}",
            Status = Domain.TaskStatus.Done
        }));
        await host.Db.SaveChangesAsync();

        var sql = new List<string>();
        var options = new DbContextOptionsBuilder<GuanfuDbContext>()
            .UseSqlite(host.Db.Database.GetDbConnection())
            .LogTo(sql.Add, [RelationalEventId.CommandExecuted]).Options;
        await using var db = new GuanfuDbContext(options);
        var navigation = await new ProjectService(db, host.Clock).GetNavigationAsync();

        Assert.Equal(new ProjectNavigationItem(active.Id, "在用的项目"), Assert.Single(navigation.Active));
        Assert.Equal(1, navigation.ArchivedCount);
        Assert.Equal(2, sql.Count);
        Assert.All(sql, statement =>
        {
            Assert.Contains("FROM \"projects\"", statement);
            Assert.DoesNotContain("\"tasks\"", statement);
        });
    }

    [Fact]
    public async Task 恢复后原样回来()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("误建的项目");
        await host.Projects.SetArchivedAsync(project.Id, true);

        var restored = await host.Projects.SetArchivedAsync(project.Id, false);

        Assert.False(restored.IsArchived);
        Assert.Null(restored.ArchivedAt);
        Assert.Equal("误建的项目", Assert.Single(await host.Projects.ListAsync()).Name);
    }

    [Fact]
    public async Task 归档不影响读项目本身_只是不再列出来()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("误建的项目");
        await host.Projects.SetArchivedAsync(project.Id, true);

        // 项目页还能打开（带着「已归档」的标记，好让人恢复）
        var loaded = await host.Projects.GetAsync(project.Id);
        Assert.NotNull(loaded);
        Assert.True(loaded!.IsArchived);

        var config = await host.Projects.GetConfigAsync(project.Id);
        Assert.True(config.IsArchived);
    }

    [Fact]
    public async Task 重复归档不改动归档时间()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("误建的项目");
        var first = await host.Projects.SetArchivedAsync(project.Id, true);

        host.Clock.UtcNow = host.Clock.UtcNow.AddHours(3);
        var again = await host.Projects.SetArchivedAsync(project.Id, true);

        Assert.Equal(first.ArchivedAt, again.ArchivedAt);
    }

    [Fact]
    public async Task 归档不存在的项目报未找到()
    {
        using var host = new GuanfuTestHost();

        await Assert.ThrowsAsync<NotFoundException>(
            () => host.Projects.SetArchivedAsync(Guid.NewGuid(), true));
    }

    // ── 里面的任务 ───────────────────────────────────────────────────

    [Fact]
    public async Task 归档后里面的任务默认不列出来_任务自己没被归档()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("误建的项目");
        var task = await host.Tasks.CreateAsync(project.Id, "里面还在干的活");
        await host.Projects.SetArchivedAsync(project.Id, true);

        Assert.Empty(await host.Tasks.ListAsync(project.Id));
        // 不指定项目的列表（搜索、agent 列全部）里也不该冒出来
        Assert.Empty(await host.Tasks.ListAsync());

        // 真要找（连归档的一起列）还是找得到 —— 任务自己没被归档
        var all = await host.Tasks.ListAsync(project.Id, cancellationToken: default, includeArchived: true);
        Assert.Equal(task.Id, Assert.Single(all).Id);
        var loaded = await host.Tasks.GetAsync(task.Id);
        Assert.False(loaded!.IsArchived);
    }

    [Fact]
    public async Task 归档后不能往里面建任务_恢复后又能建()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("误建的项目");
        await host.Projects.SetArchivedAsync(project.Id, true);

        var ex = await Assert.ThrowsAsync<GuanfuException>(
            () => host.Tasks.CreateAsync(project.Id, "悄悄建进来的活"));

        Assert.Contains("已归档", ex.Message);
        Assert.Empty(await host.Db.Tasks.ToListAsync());

        await host.Projects.SetArchivedAsync(project.Id, false);
        var created = await host.Tasks.CreateAsync(project.Id, "恢复之后建的活");
        Assert.Equal("恢复之后建的活", created.Title);
    }

    // ── 总览 ─────────────────────────────────────────────────────────

    [Fact]
    public async Task 总览不再带归档项目的东西()
    {
        using var host = new GuanfuTestHost();
        var live = await host.Projects.CreateAsync("在用的项目");
        var junk = await host.Projects.CreateAsync("误建的项目");
        await host.Tasks.CreateAsync(live.Id, "在用的活");
        await host.Tasks.CreateAsync(junk.Id, "归档项目里的活");
        var overview = new OverviewService(host.Db, host.Clock);

        var before = await overview.GetAsync();
        Assert.Equal(2, before.Projects.Count);
        Assert.Equal(2, before.ActiveTasks.Count);

        await host.Projects.SetArchivedAsync(junk.Id, true);

        var after = await overview.GetAsync();
        Assert.Equal("在用的项目", Assert.Single(after.Projects).Name);
        Assert.Equal("在用的活", Assert.Single(after.ActiveTasks).Title);
        Assert.Empty(after.RecentEvents.Where(e => e.ProjectName == "误建的项目"));
    }

    [Fact]
    public async Task 度量看板不再列归档的项目()
    {
        using var host = new GuanfuTestHost();
        await host.Projects.CreateAsync("在用的项目");
        var junk = await host.Projects.CreateAsync("误建的项目");
        var metrics = new MetricsService(host.Db, host.Clock);

        await host.Projects.SetArchivedAsync(junk.Id, true);

        var all = await metrics.GetAllAsync();
        Assert.Equal("在用的项目", Assert.Single(all).Name);
    }
}
