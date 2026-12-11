using Microsoft.EntityFrameworkCore;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;

namespace Guanfu.Tests;

/// <summary>
/// 列表限量与筛选的边界。
///
/// 审批页与看板都靠「拉取有上限 + 客户端翻页」才撑得住用久了的库 ——
/// 这两条一旦被改回去（比如去掉 limit），页面会把几千行塞进浏览器。
/// </summary>
public sealed class ListLimitTests
{
    [Fact]
    public async Task 审批列表有上限()
    {
        using var host = new GuanfuTestHost();

        for (var i = 0; i < 12; i++)
        {
            await host.Approvals.RequestAsync(
                "shell_run", "shell.write", $"echo {i}", $"跑 echo {i}", "agent", null, null);
        }

        var all = await host.Approvals.ListAsync(limit: 5);
        Assert.Equal(5, all.Count);

        var many = await host.Approvals.ListAsync(limit: 100);
        Assert.Equal(12, many.Count);
    }

    [Fact]
    public async Task 审批列表默认限量不是无限()
    {
        using var host = new GuanfuTestHost();
        var approvals = await host.Approvals.ListAsync();

        // 默认值封顶 —— 不是「全量返回」
        Assert.True(approvals.Count <= 500);
    }

    [Fact]
    public async Task 数据库调用能按库名前缀筛()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("查库项目");
        var service = new DbCallService(host.Db, host.Clock);

        await service.RecordAsync(Entry(project.Id, "shop_db"));
        await service.RecordAsync(Entry(project.Id, "warehouse_db"));
        await service.RecordAsync(Entry(project.Id, "other"));

        var (rows, total) = await service.ListAsync(database: "shop");

        Assert.Equal(1, total);
        Assert.Equal("shop_db", rows[0].Database);
    }

    [Fact]
    public async Task 数据库调用按库名前缀筛不会串到别的库()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("查库项目");
        var service = new DbCallService(host.Db, host.Clock);

        await service.RecordAsync(Entry(project.Id, "warehouse_db"));

        var (_, total) = await service.ListAsync(database: "shop");

        Assert.Equal(0, total);
    }

    [Fact]
    public async Task 记忆列表有上限()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("记忆很多的项目");
        var memory = new MemoryService(host.Db, host.Clock);
        for (var i = 0; i < MemoryService.MaxPageSize + 3; i++)
        {
            await memory.CreateAsync(project.Id,
                new MemoryEditInput(Title: $"经验 {i}", Body: $"正文 {i}"), "lanxin");
        }

        var (items, total) = await memory.ListAsync(project.Id, limit: 10_000);

        // 要多少给多少不行 —— 默认与上限都封顶；没带上的靠总数与翻页
        Assert.Equal(MemoryService.MaxPageSize, items.Count);
        Assert.Equal(MemoryService.MaxPageSize + 3, total);
        Assert.True(MemoryService.DefaultPageSize <= MemoryService.MaxPageSize);
    }

    private static DbCallRecordEntry Entry(Guid projectId, string database)
        => new(
            AuditId: null,
            ProjectId: projectId,
            TaskId: null,
            SessionId: null,
            ConnectionId: null,
            ToolName: "db_query",
            Server: "srv",
            Database: database,
            Sql: "SELECT 1",
            Kind: "Read",
            TargetTables: new[] { "dbo.Users" },
            RowsAffected: null,
            Outcome: "success",
            ApprovalId: null,
            CallerId: "agent",
            DurationMs: 1);
}
