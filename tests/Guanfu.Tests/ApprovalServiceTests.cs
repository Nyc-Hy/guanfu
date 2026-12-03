using Guanfu.Application;
using Guanfu.Application.Services;
using Guanfu.Domain;

namespace Guanfu.Tests;

public class ApprovalServiceTests
{
    [Fact]
    public async Task 审批显示目标连接名称且历史保留实际裁决人()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("发货");
        var connection = await host.DbConnections.CreateAsync(project.Id, "发货主库", "db-host", "Logistics", "u", "p");
        var payload = GuanfuJson.Serialize(new
        {
            connectionId = connection.Id, server = "db-host", database = "Logistics", sql = "SELECT 1"
        });
        var approval = await host.Approvals.RequestAsync("db_execute", "db.write", payload, "查询发货单", "agent", projectId: project.Id);
        await host.Approvals.DecideAsync(approval.Id, true, "李四");
        var legacy = await host.Approvals.RequestAsync("db_execute", "db.write", "{\"database\":\"Legacy\",\"sql\":\"SELECT 2\"}",
            "查询旧库", "agent", projectId: project.Id);

        var rows = await host.Approvals.ListAsync(projectId: project.Id);

        var history = Assert.Single(rows, row => row.Id == approval.Id);
        Assert.Equal("发货主库", history.DatabaseDisplayName);
        Assert.Equal("李四", history.DecidedBy);
        Assert.Equal("Legacy", Assert.Single(rows, row => row.Id == legacy.Id).DatabaseDisplayName);
    }

    [Fact]
    public async Task 总览可拉取分页窗口而默认接口仍返回十条待批()
    {
        using var host = new GuanfuTestHost();
        for (var n = 0; n < 23; n++)
        {
            var payload = GuanfuJson.Serialize(new { sql = $"SELECT {n}" });
            await host.Approvals.RequestAsync("db_execute", "db.write", payload, $"请求 {n}", "agent");
        }

        var overview = new OverviewService(host.Db, host.Clock);
        var original = await overview.GetAsync();
        var window = await overview.GetAsync(listLimit: 20);

        Assert.Equal(10, original.PendingApprovals.Count);
        Assert.Equal(20, window.PendingApprovals.Count);
        Assert.Equal(original.PendingApprovals.Select(row => row.Id), window.PendingApprovals.Take(10).Select(row => row.Id));
    }

    [Fact]
    public async Task 审批按关键词和操作筛选后才截取且历史排除待批()
    {
        using var host = new GuanfuTestHost();
        var approval = await host.Approvals.RequestAsync("db_execute", "db.write", "{}", "订单迁移", "agent-a");
        await host.Approvals.DecideAsync(approval.Id, true, "human");
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        await host.Approvals.RequestAsync("db_execute", "db.write", "{}", "订单迁移", "agent-a");
        await host.Approvals.RequestAsync("git_commit", "git.write", "{}", "订单迁移", "agent-a");

        var rows = await host.Approvals.ListAsync(limit: 1, toolName: "db_execute", keyword: "AGENT-A", includePending: false);
        Assert.Equal(approval.Id, Assert.Single(rows).Id);
        Assert.DoesNotContain(await host.Approvals.ListAsync(keyword: "发货"), x => x.Id == approval.Id);
    }

    [Fact]
    public async Task 审批请求默认待审并带过期时间()
    {
        using var host = new GuanfuTestHost();

        var approval = await host.Approvals.RequestAsync(
            "db_execute", "db.write", "\"UPDATE ...\"", "对 db 执行写操作", "agent-1", null, null, 30);

        Assert.Equal("Pending", approval.Status);
        Assert.Equal("agent-1", approval.RequestedBy);
        Assert.True(approval.ExpiresAt > approval.CreatedAt);
    }

    [Fact]
    public async Task 批准后状态变为Approved()
    {
        using var host = new GuanfuTestHost();
        var approval = await host.Approvals.RequestAsync(
            "db_execute", "db.write", "{}", "写操作", "agent-1");

        var decided = await host.Approvals.DecideAsync(approval.Id, true, "human", "可以");

        Assert.Equal("Approved", decided.Status);
        Assert.Equal("human", decided.DecidedBy);
        Assert.NotNull(decided.DecidedAt);
    }

    [Fact]
    public async Task 驳回必须填理由()
    {
        using var host = new GuanfuTestHost();
        var approval = await host.Approvals.RequestAsync(
            "db_execute", "db.write", "{}", "写操作", "agent-1");

        await Assert.ThrowsAsync<GuanfuException>(
            () => host.Approvals.DecideAsync(approval.Id, false, "human", null));

        var rejected = await host.Approvals.DecideAsync(approval.Id, false, "human", "这条不能跑");

        Assert.Equal("Rejected", rejected.Status);
        Assert.Equal("这条不能跑", rejected.DecisionReason);
    }

    [Fact]
    public async Task 过期审批不能被批准()
    {
        using var host = new GuanfuTestHost();
        var approval = await host.Approvals.RequestAsync(
            "db_execute", "db.write", "{}", "写操作", "agent-1", null, null, 1);

        host.Clock.Advance(TimeSpan.FromMinutes(5));

        await Assert.ThrowsAsync<GuanfuException>(
            () => host.Approvals.DecideAsync(approval.Id, true, "human"));

        var expired = await host.Approvals.GetAsync(approval.Id);
        Assert.Equal("Expired", expired!.Status);
    }

    [Fact]
    public async Task 已处理的审批不能二次决定()
    {
        using var host = new GuanfuTestHost();
        var approval = await host.Approvals.RequestAsync(
            "db_execute", "db.write", "{}", "写操作", "agent-1");

        await host.Approvals.DecideAsync(approval.Id, true, "human");

        await Assert.ThrowsAsync<GuanfuException>(
            () => host.Approvals.DecideAsync(approval.Id, false, "human", "反悔"));
    }

    [Fact]
    public async Task 等待审批会在决定后立即返回()
    {
        using var host = new GuanfuTestHost();
        var approval = await host.Approvals.RequestAsync(
            "db_execute", "db.write", "{}", "写操作", "agent-1");

        var waiter = host.Approvals.AwaitAsync(approval.Id, 10);

        await Task.Delay(200);
        await host.Approvals.DecideAsync(approval.Id, true, "human");

        var result = await waiter;

        Assert.Equal("Approved", result.Status);
    }

    [Fact]
    public async Task 等待超时返回仍在待审()
    {
        using var host = new GuanfuTestHost();
        var approval = await host.Approvals.RequestAsync(
            "db_execute", "db.write", "{}", "写操作", "agent-1");

        var result = await host.Approvals.AwaitAsync(approval.Id, 1);

        Assert.Equal("Pending", result.Status);
    }
}
