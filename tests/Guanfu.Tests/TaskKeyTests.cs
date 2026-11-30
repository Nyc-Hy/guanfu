using Guanfu.Application.Services;
using Guanfu.Domain;
using Guanfu.Infrastructure;

namespace Guanfu.Tests;

/// <summary>
/// 任务编号（人嘴里的「req001」）与版本归组（挂里程碑）。
/// </summary>
public class TaskKeyTests
{
    [Fact]
    public async Task 新建任务自动分配编号()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");

        var first = await host.Tasks.CreateAsync(project.Id, "写登录接口");
        var second = await host.Tasks.CreateAsync(project.Id, "写登出接口");

        Assert.Equal("REQ-001", first.Key);
        Assert.Equal("REQ-002", second.Key);
    }

    [Theory]
    [InlineData("req001")]
    [InlineData("REQ-001")]
    [InlineData("Req-001")]
    [InlineData(" req-001 ")]
    public async Task 按编号查任务不认连字符写法的差异(string spoken)
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        await host.Tasks.CreateAsync(project.Id, "写登录接口");

        var found = await host.Tasks.ListAsync(project.Id, key: spoken);

        Assert.Single(found);
        Assert.Equal("REQ-001", found[0].Key);
    }

    [Fact]
    public async Task 编号查不到就是查不到()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        await host.Tasks.CreateAsync(project.Id, "写登录接口");

        var found = await host.Tasks.ListAsync(project.Id, key: "REQ-002");

        Assert.Empty(found);
    }

    [Fact]
    public void 编号只认字母数字的归一化结果()
    {
        Assert.Equal("req001", TaskService.NormalizeKey("REQ-001"));
        Assert.Equal("req001", TaskService.NormalizeKey("req001"));
        Assert.Equal("req001", TaskService.NormalizeKey(" Req_001 "));
        Assert.NotEqual(TaskService.NormalizeKey("REQ-001"), TaskService.NormalizeKey("REQ-01"));
    }

    /// <summary>
    /// 编号是按「项目 + 类型」一直往下排的，不跟着迭代重数 —— 所以迟早会过 999。
    /// 「000」只是最少三位，过了就是四位，不是上限。
    /// </summary>
    [Fact]
    public async Task 编号过了999之后接着往下排()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");

        // 不真建 999 个：手填一个 REQ-999 把号占住，下一个自动号就该是 1000
        await host.Tasks.CreateAsync(project.Id, "第九百九十九个", key: "REQ-999");

        var thousand = await host.Tasks.CreateAsync(project.Id, "第一千个");
        var next = await host.Tasks.CreateAsync(project.Id, "再下一个");

        Assert.Equal("REQ-1000", thousand.Key);
        Assert.Equal("REQ-1001", next.Key);

        // 四位的编号照样找得到，嘴上少个连字符也找得到
        var found = await host.Tasks.ListAsync(project.Id, key: "req1000");

        Assert.Single(found);
        Assert.Equal(thousand.Id, found[0].Id);
    }

    [Fact]
    public void 编号排序按数字的大小而不是字典序()
    {
        var keys = new[] { "REQ-1000", "REQ-101", "REQ-999", "REQ-1001", "BUG-2", "REQ-100" };

        Array.Sort(keys, TaskKeys.Compare);

        Assert.Equal(new[] { "BUG-2", "REQ-100", "REQ-101", "REQ-999", "REQ-1000", "REQ-1001" }, keys);
    }

    [Fact]
    public void 认不出形状的编号排在同前缀的后面()
    {
        var keys = new[] { "REQ-手填", "REQ-10", "REQ", "REQ-2" };

        Array.Sort(keys, TaskKeys.Compare);

        Assert.Equal(new[] { "REQ-2", "REQ-10", "REQ", "REQ-手填" }, keys);
    }

    [Fact]
    public async Task 项目内编号不能重号()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        await host.Tasks.CreateAsync(project.Id, "写登录接口", key: "REQ-001");

        // REQ001 和 REQ-001 归一化后是同一个，不该再放进去
        await Assert.ThrowsAsync<GuanfuException>(
            () => host.Tasks.CreateAsync(project.Id, "重复编号", key: "REQ001"));
    }

    [Fact]
    public async Task 任务可以挂到里程碑下()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12月版本");

        var task = await host.Tasks.CreateAsync(project.Id, "写登录接口", milestoneId: milestone.Id);

        Assert.Equal(milestone.Id, task.MilestoneId);

        var inMilestone = await host.Tasks.ListAsync(project.Id, milestoneId: milestone.Id);
        Assert.Single(inMilestone);
        Assert.Equal(task.Id, inMilestone[0].Id);
    }

    [Fact]
    public async Task 里程碑不属于本项目就挂不上()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var other = await host.Projects.CreateAsync("另一个项目");
        var foreignMilestone = await host.Milestones.CreateAsync(other.Id, "别人的版本");

        var ex = await Assert.ThrowsAsync<GuanfuException>(
            () => host.Tasks.CreateAsync(project.Id, "写登录接口", milestoneId: foreignMilestone.Id));

        Assert.Contains("不属于项目", ex.Message);
    }
}

