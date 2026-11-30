using Microsoft.EntityFrameworkCore;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;
using Guanfu.Mcp;

namespace Guanfu.Tests;

/// <summary>
/// 任务建完之后标题和描述也能改（界面 / REST / MCP 三条路走同一个服务方法）。
///
/// 以前建完就改不了：PATCH /tasks/{id} 只处理类型，MCP 没有对应工具，
/// agent 起错名字只能归档重建。顺带补一个老缺口：描述以前「只进不出」——
/// 能填、能搜到，但哪个返回里都没有；现在随任务一起带出来。
/// </summary>
public class TaskDetailsTests
{
    private static async Task<(GuanfuTestHost Host, TaskSummaryDto Task)> NewTaskAsync(
        string description = "第一版描述")
    {
        var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var task = await host.Tasks.CreateAsync(project.Id, "登录接口", description);
        return (host, task);
    }

    // ── 描述随任务带出来 ──────────────────────────────────────────────

    [Fact]
    public async Task 描述在建任务_读任务_列任务时都带出来()
    {
        var (host, created) = await NewTaskAsync();

        Assert.Equal("第一版描述", created.Description);

        var loaded = await host.Tasks.GetAsync(created.Id);
        Assert.Equal("第一版描述", loaded!.Description);

        var listed = await host.Tasks.ListAsync(created.ProjectId);
        Assert.Equal("第一版描述", Assert.Single(listed).Description);
    }

    // ── 改标题 / 描述 ────────────────────────────────────────────────

    [Fact]
    public async Task 改标题和描述后能读回来_编号不变()
    {
        var (host, task) = await NewTaskAsync();

        var updated = await host.Tasks.UpdateDetailsAsync(
            task.Id, "登录接口 v2", "第二版描述", "agent-1", TaskEventSource.Agent);

        Assert.Equal("登录接口 v2", updated.Title);
        Assert.Equal("第二版描述", updated.Description);
        Assert.Equal(task.Key, updated.Key);

        var reloaded = await host.Tasks.GetAsync(task.Id);
        Assert.Equal("登录接口 v2", reloaded!.Title);
        Assert.Equal("第二版描述", reloaded.Description);
    }

    [Fact]
    public async Task 只传标题不动描述_只传描述不动标题()
    {
        var (host, task) = await NewTaskAsync();

        var onlyTitle = await host.Tasks.UpdateDetailsAsync(task.Id, title: "  只改标题  ");
        Assert.Equal("只改标题", onlyTitle.Title);
        Assert.Equal("第一版描述", onlyTitle.Description);

        var onlyDescription = await host.Tasks.UpdateDetailsAsync(task.Id, description: "只改描述");
        Assert.Equal("只改标题", onlyDescription.Title);
        Assert.Equal("只改描述", onlyDescription.Description);
    }

    [Fact]
    public async Task 标题不能改成空的()
    {
        var (host, task) = await NewTaskAsync();

        var ex = await Assert.ThrowsAsync<GuanfuException>(
            () => host.Tasks.UpdateDetailsAsync(task.Id, "   ", "改了也白改"));

        Assert.Contains("标题不能为空", ex.Message);

        var untouched = await host.Tasks.GetAsync(task.Id);
        Assert.Equal("登录接口", untouched!.Title);
        Assert.Equal("第一版描述", untouched.Description);
    }

    [Fact]
    public async Task 描述传空等于清空()
    {
        var (host, task) = await NewTaskAsync();

        var cleared = await host.Tasks.UpdateDetailsAsync(task.Id, description: "   ");

        Assert.Null(cleared.Description);
        Assert.Equal("登录接口", cleared.Title);
    }

    [Fact]
    public async Task 标题和描述都没传要报错()
    {
        var (host, task) = await NewTaskAsync();

        await Assert.ThrowsAsync<GuanfuException>(() => host.Tasks.UpdateDetailsAsync(task.Id));
    }

    [Fact]
    public async Task 超过长度上限被拒()
    {
        var (host, task) = await NewTaskAsync();

        await Assert.ThrowsAsync<GuanfuException>(
            () => host.Tasks.UpdateDetailsAsync(task.Id, new string('长', 501)));
        await Assert.ThrowsAsync<GuanfuException>(
            () => host.Tasks.UpdateDetailsAsync(task.Id, description: new string('长', 8001)));
    }

    // ── 账本 ─────────────────────────────────────────────────────────

    [Fact]
    public async Task 流水里留一笔改了什么_带操作人()
    {
        var (host, task) = await NewTaskAsync();

        await host.Tasks.UpdateDetailsAsync(task.Id, "登录接口 v2", "第二版描述", "agent-1", TaskEventSource.Agent);

        // 建任务本身也会留一笔，所以取最新的一条
        var entry = await host.Db.StatusEvents.AsNoTracking()
            .Where(e => e.TaskId == task.Id)
            .OrderByDescending(e => e.CreatedAt)
            .FirstAsync();

        Assert.Equal(TaskEventTypes.DetailsChanged, entry.EventType);
        Assert.Equal(TaskEventSource.Agent, entry.Source);
        Assert.Equal("agent-1", entry.Actor);
        // 不是状态迁移：from / to 留空，消费方才能统一判定
        Assert.Null(entry.FromStatus);
        Assert.Null(entry.ToStatus);
        Assert.Contains("登录接口", entry.Note);
        Assert.Contains("登录接口 v2", entry.Note);

        using var payload = System.Text.Json.JsonDocument.Parse(entry.Payload!);
        Assert.True(payload.RootElement.GetProperty("titleChanged").GetBoolean());
        Assert.True(payload.RootElement.GetProperty("descriptionChanged").GetBoolean());
        Assert.Equal("登录接口", payload.RootElement.GetProperty("titleFrom").GetString());
        Assert.Equal("登录接口 v2", payload.RootElement.GetProperty("titleTo").GetString());
    }

    [Fact]
    public async Task 内容没变就不留流水()
    {
        var (host, task) = await NewTaskAsync();
        var before = await host.Db.StatusEvents.CountAsync(e => e.TaskId == task.Id);

        await host.Tasks.UpdateDetailsAsync(task.Id, "登录接口", "第一版描述");

        var after = await host.Db.StatusEvents.CountAsync(e => e.TaskId == task.Id);
        Assert.Equal(before, after);
    }

    // ── MCP ──────────────────────────────────────────────────────────

    [Fact]
    public async Task MCP工具按任务id改标题和描述()
    {
        var (host, task) = await NewTaskAsync();
        var tools = new GuanfuMcpTools(
            host.Projects, host.Tasks, host.Approvals, host.Audit, host.Dependencies, host.Exports, db: host.Db);

        var updated = await tools.UpdateTaskAsync(taskId: task.Id, title: "登录接口 v2", description: "第二版描述");

        Assert.Equal("登录接口 v2", updated.Title);
        Assert.Equal("第二版描述", updated.Description);

        var entry = await host.Db.StatusEvents.AsNoTracking()
            .Where(e => e.TaskId == task.Id)
            .OrderByDescending(e => e.CreatedAt)
            .FirstAsync();

        Assert.Equal(TaskEventTypes.DetailsChanged, entry.EventType);
        // MCP 那一侧是 agent 在改
        Assert.Equal(TaskEventSource.Agent, entry.Source);
    }

    [Fact]
    public async Task MCP工具标题和描述都没传要报错()
    {
        var (host, task) = await NewTaskAsync();
        var tools = new GuanfuMcpTools(
            host.Projects, host.Tasks, host.Approvals, host.Audit, host.Dependencies, host.Exports, db: host.Db);

        await Assert.ThrowsAsync<GuanfuException>(() => tools.UpdateTaskAsync(taskId: task.Id));
    }
}
