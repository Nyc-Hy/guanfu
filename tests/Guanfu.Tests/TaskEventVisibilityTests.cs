using Guanfu.Application.Services;
using Guanfu.Domain;

namespace Guanfu.Tests;

/// <summary>
/// 事件流水的可见性。
///
/// 流水是账本，但账本不等于谁都能翻：
/// `ListEventPageAsync`（界面）和 `GetAsync` 都按身份过滤，
/// MCP 走的 `ListEventsAsync` 以前只判「任务存不存在」——
/// 团队形态下，别人任务的时间线会被 agent 凭 taskId 读到。
/// </summary>
public sealed class TaskEventVisibilityTests
{
    private sealed class FakeScope(MemberScope? scope) : ICurrentMemberScope
    {
        public MemberScope? Current { get; set; } = scope;
    }

    [Fact]
    public async Task 看不见的任务读不到它的流水()
    {
        using var host = new GuanfuTestHost();
        var members = new MemberService(host.Db, host.Clock);
        var alice = await members.CreateAsync("alice", "爱丽丝", "password-1");
        var bob = await members.CreateAsync("bob", "鲍勃", "password-2");

        var project = await host.Projects.CreateAsync("可见性项目");
        var mine = await host.Tasks.CreateAsync(project.Id, "我的活");
        var theirs = await host.Tasks.CreateAsync(project.Id, "别人的活");

        var setup = new TaskService(host.Db, host.Clock, host.Git, host.Reviews);
        await setup.SetAssignmentAsync(mine.Id, "爱丽丝", assigneeMemberId: alice.Id);
        await setup.SetAssignmentAsync(theirs.Id, "鲍勃", assigneeMemberId: bob.Id);

        var scoped = new TaskService(host.Db, host.Clock, host.Git, host.Reviews,
            currentMember: new FakeScope(new MemberScope(alice.Id, "alice", "爱丽丝", MemberRole.Member)));

        Assert.NotEmpty(await scoped.ListEventsAsync(mine.Id));
        await Assert.ThrowsAsync<NotFoundException>(() => scoped.ListEventsAsync(theirs.Id));
    }

    [Fact]
    public async Task 管理员与无身份时读得到全部流水()
    {
        using var host = new GuanfuTestHost();
        var members = new MemberService(host.Db, host.Clock);
        var bob = await members.CreateAsync("bob", "鲍勃", "password-2");
        var boss = await members.CreateAsync("boss", "老板", "password-3");

        var project = await host.Projects.CreateAsync("可见性项目");
        var theirs = await host.Tasks.CreateAsync(project.Id, "别人的活");

        var setup = new TaskService(host.Db, host.Clock, host.Git, host.Reviews);
        await setup.SetAssignmentAsync(theirs.Id, "鲍勃", assigneeMemberId: bob.Id);

        var admin = new TaskService(host.Db, host.Clock, host.Git, host.Reviews,
            currentMember: new FakeScope(new MemberScope(boss.Id, "boss", "老板", MemberRole.Admin)));

        Assert.NotEmpty(await admin.ListEventsAsync(theirs.Id));
        // 单人本机形态：没有登录身份 = 不过滤
        Assert.NotEmpty(await host.Tasks.ListEventsAsync(theirs.Id));
    }
}
