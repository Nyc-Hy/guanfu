using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;
using Guanfu.Mcp;

namespace Guanfu.Tests;

/// <summary>
/// 规约写入与里程碑验收的**审批通道**。
///
/// 规矩 36：规约是**人的决定** —— agent 只能发起，人批准后才生效。
/// 规矩 39：验收是**人的签字** —— 同样不能由 agent 自己落笔。
///
/// 所以这两条通道都是同一个形状：
/// 「agent 发起 → 生成待人批准的审批 → 人签字 → agent 带同一个 approvalId 再调一次才生效」。
/// 这里钉住的就是这条链的每一环，特别是：
/// 没批准就不生效、批的内容变了审批就不能复用、落笔记的是**批准的人**而不是 agent。
/// </summary>
public sealed class SpecApprovalChannelTests
{
    [Fact]
    public async Task 规约没批准就不写()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("项目");
        var tools = SpecTools(host);

        var result = await tools.SetProjectSpecAsync(
            projectId: project.Id,
            purpose: "把活干完",
            definitionOfDone: ["单测全过", "有迁移说明"]);

        Assert.False(result.Ok);
        Assert.NotEqual(Guid.Empty, result.ApprovalId);
        Assert.NotNull(result.Error);

        // 审批挂在那儿等人签
        var pending = await host.Approvals.ListAsync(ApprovalStatus.Pending);
        var approval = Assert.Single(pending);
        Assert.Equal("guanfu_set_project_spec", approval.ToolName);
        Assert.Equal("spec.write", approval.Kind);

        // 规约一个字都没动
        var spec = await host.Specs.GetAsync(project.Id);
        Assert.True(spec.IsEmpty);
    }

    [Fact]
    public async Task 人批准后带approvalId续跑才写入()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("项目");
        var tools = SpecTools(host);

        var requested = await tools.SetProjectSpecAsync(
            projectId: project.Id,
            purpose: "把活干完",
            definitionOfDone: ["单测全过", "有迁移说明"]);

        await host.Approvals.DecideAsync(requested.ApprovalId, approve: true, decidedBy: "张三");

        var applied = await tools.SetProjectSpecAsync(
            projectId: project.Id,
            purpose: "把活干完",
            definitionOfDone: ["单测全过", "有迁移说明"],
            approvalId: requested.ApprovalId);

        Assert.True(applied.Ok, applied.Error);
        Assert.NotNull(applied.Spec);

        var spec = await host.Specs.GetAsync(project.Id);
        Assert.Equal("把活干完", spec.Purpose);
        Assert.Equal(["单测全过", "有迁移说明"], spec.DefinitionOfDone);
    }

    [Fact]
    public async Task 写进去的是批准的人而不是agent()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("项目");
        var tools = SpecTools(host);

        var requested = await tools.SetProjectSpecAsync(
            projectId: project.Id,
            definitionOfDone: ["单测全过"]);

        await host.Approvals.DecideAsync(requested.ApprovalId, approve: true, decidedBy: "张三");

        await tools.SetProjectSpecAsync(
            projectId: project.Id,
            definitionOfDone: ["单测全过"],
            approvalId: requested.ApprovalId);

        var spec = await host.Specs.GetAsync(project.Id);

        Assert.Contains("人工批准", spec.UpdatedBy);
        Assert.Contains("张三", spec.UpdatedBy);

        // agent 只是提议人 —— 落笔的不能是它
        Assert.DoesNotContain("agent-x", spec.UpdatedBy);
    }

    [Fact]
    public async Task 改了内容就不能拿同一条审批续跑()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("项目");
        var tools = SpecTools(host);

        var requested = await tools.SetProjectSpecAsync(
            projectId: project.Id,
            definitionOfDone: ["单测全过"]);

        await host.Approvals.DecideAsync(requested.ApprovalId, approve: true, decidedBy: "张三");

        // 人批的是「加这一条」；agent 偷偷多塞一条 —— 对不上这条审批
        var reused = await tools.SetProjectSpecAsync(
            projectId: project.Id,
            definitionOfDone: ["单测全过", "顺手把别的也改了"],
            approvalId: requested.ApprovalId);

        Assert.False(reused.Ok);
        Assert.NotNull(reused.Error);

        var spec = await host.Specs.GetAsync(project.Id);
        Assert.True(spec.IsEmpty);
    }

    [Fact]
    public async Task 换了里程碑就不能拿同一条审批续跑()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("项目");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12月版本");
        var tools = SpecTools(host);

        var requested = await tools.SetProjectSpecAsync(
            projectId: project.Id,
            definitionOfDone: ["单测全过"]);

        await host.Approvals.DecideAsync(requested.ApprovalId, approve: true, decidedBy: "张三");

        // 人批的是项目级那份；agent 拿去改迭代版本那份 —— 作用域变了，对不上
        var reused = await tools.SetProjectSpecAsync(
            projectId: project.Id,
            milestoneId: milestone.Id,
            definitionOfDone: ["单测全过"],
            approvalId: requested.ApprovalId);

        Assert.False(reused.Ok);

        var milestoneSpec = await host.Specs.GetForMilestoneAsync(project.Id, milestone.Id);
        Assert.True(milestoneSpec.IsEmpty);
    }

    [Fact]
    public async Task 里程碑那层规约也能走同一条通道()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("项目");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12月版本");
        var tools = SpecTools(host);

        var requested = await tools.SetProjectSpecAsync(
            projectId: project.Id,
            milestoneId: milestone.Id,
            definitionOfDone: ["额外写迁移说明"]);

        Assert.False(requested.Ok);

        await host.Approvals.DecideAsync(requested.ApprovalId, approve: true, decidedBy: "张三");

        var applied = await tools.SetProjectSpecAsync(
            projectId: project.Id,
            milestoneId: milestone.Id,
            definitionOfDone: ["额外写迁移说明"],
            approvalId: requested.ApprovalId);

        Assert.True(applied.Ok, applied.Error);

        var spec = await host.Specs.GetForMilestoneAsync(project.Id, milestone.Id);
        Assert.Equal(["额外写迁移说明"], spec.DefinitionOfDone);
    }

    [Fact]
    public async Task 验收没批准就不生效()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("项目");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12月版本");
        var task = await host.Tasks.CreateAsync(project.Id, "做完了的活");
        await host.Milestones.AssignTaskAsync(task.Id, milestone.Id);
        await FinishAsync(host, task.Id);

        var tools = MilestoneTools(host);

        var result = await tools.AcceptMilestoneAsync(milestone.Id, projectId: project.Id);

        Assert.False(result.Ok);
        Assert.NotEqual(Guid.Empty, result.ApprovalId);

        var pending = await host.Approvals.ListAsync(ApprovalStatus.Pending);
        var approval = Assert.Single(pending);
        Assert.Equal("guanfu_accept_milestone", approval.ToolName);
        Assert.Equal("milestone.accept", approval.Kind);

        // 没签字就不算验收
        var after = await host.Milestones.GetAsync(milestone.Id);
        Assert.Null(after.AcceptedAt);
    }

    [Fact]
    public async Task 人批准后带approvalId续跑才验收()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("项目");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12月版本");
        var task = await host.Tasks.CreateAsync(project.Id, "做完了的活");
        await host.Milestones.AssignTaskAsync(task.Id, milestone.Id);
        await FinishAsync(host, task.Id);

        var tools = MilestoneTools(host);

        var requested = await tools.AcceptMilestoneAsync(milestone.Id, projectId: project.Id);
        await host.Approvals.DecideAsync(requested.ApprovalId, approve: true, decidedBy: "李四");

        var applied = await tools.AcceptMilestoneAsync(
            milestone.Id, projectId: project.Id, approvalId: requested.ApprovalId);

        Assert.True(applied.Ok, applied.Error);
        Assert.NotNull(applied.Milestone);

        var after = await host.Milestones.GetAsync(milestone.Id);
        Assert.NotNull(after.AcceptedAt);

        // 落笔的是批准的人，不是 agent
        Assert.Equal("李四", after.AcceptedBy);
    }

    [Fact]
    public async Task 换了里程碑就不能拿同一条验收审批续跑()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("项目");
        var first = await host.Milestones.CreateAsync(project.Id, "12月版本");
        var second = await host.Milestones.CreateAsync(project.Id, "1月版本");

        var tools = MilestoneTools(host);

        var requested = await tools.AcceptMilestoneAsync(first.Id, projectId: project.Id);
        await host.Approvals.DecideAsync(requested.ApprovalId, approve: true, decidedBy: "李四");

        var reused = await tools.AcceptMilestoneAsync(
            second.Id, projectId: project.Id, approvalId: requested.ApprovalId);

        Assert.False(reused.Ok);

        Assert.Null((await host.Milestones.GetAsync(first.Id)).AcceptedAt);
        Assert.Null((await host.Milestones.GetAsync(second.Id)).AcceptedAt);
    }

    [Fact]
    public async Task 验收前检查说清还差什么()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("项目");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12月版本");
        var task = await host.Tasks.CreateAsync(project.Id, "没做完的活");
        await host.Milestones.AssignTaskAsync(task.Id, milestone.Id);

        var tools = MilestoneTools(host);

        var result = await tools.CheckMilestoneAcceptanceAsync(milestone.Id);

        Assert.True(result.Ok, result.Error);
        Assert.NotNull(result.Check);

        var check = result.Check;
        Assert.False(check.CanAccept);
        Assert.Single(check.PendingTasks);
        Assert.Equal(1, check.ScopeTaskCount);
        Assert.NotNull(check.BlockedReason);

        // 只读：不产生任何审批
        Assert.Empty(await host.Approvals.ListAsync(ApprovalStatus.Pending));
    }

    [Fact]
    public async Task 活做完了检查就说能验收()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("项目");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12月版本");
        var task = await host.Tasks.CreateAsync(project.Id, "做完了的活");
        await host.Milestones.AssignTaskAsync(task.Id, milestone.Id);
        await FinishAsync(host, task.Id);

        var tools = MilestoneTools(host);

        var result = await tools.CheckMilestoneAcceptanceAsync(milestone.Id);

        Assert.True(result.Ok, result.Error);
        Assert.NotNull(result.Check);
        Assert.True(result.Check.CanAccept);
        Assert.Null(result.Check.BlockedReason);
        Assert.Empty(result.Check.PendingTasks);
    }

    [Fact]
    public async Task 检查与真验收是同一套口径()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("项目");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12月版本");
        var task = await host.Tasks.CreateAsync(project.Id, "没做完的活");
        await host.Milestones.AssignTaskAsync(task.Id, milestone.Id);

        var tools = MilestoneTools(host);

        var check = (await tools.CheckMilestoneAcceptanceAsync(milestone.Id)).Check;
        Assert.NotNull(check);
        Assert.False(check.CanAccept);

        // 检查说不能验收 → 真验收也该被拒（口径不许漂移）
        var ex = await Assert.ThrowsAsync<GuanfuException>(
            () => host.Milestones.AcceptAsync(milestone.Id, "李四"));

        Assert.Contains("还有", ex.Message);
    }

    /// <summary>规约工具：会话里有个叫 agent-x 的 agent（用来证明落笔的不是它）。</summary>
    private static SpecWriteMcpTools SpecTools(GuanfuTestHost host)
    {
        var sessions = new FakeSessions("agent-x");

        return new SpecWriteMcpTools(
            host.Specs,
            host.Gate,
            host.Approvals,
            host.Milestones,
            host.Clock,
            new ProjectScopeResolver(host.Db, sessions),
            sessions);
    }

    private static MilestoneMcpTools MilestoneTools(GuanfuTestHost host)
    {
        var sessions = new FakeSessions("agent-x");

        return new MilestoneMcpTools(
            host.Milestones,
            host.Gate,
            host.Approvals,
            host.Clock,
            new ProjectScopeResolver(host.Db, sessions),
            sessions);
    }

    /// <summary>把一个任务推到「已完成」。</summary>
    private static async Task FinishAsync(GuanfuTestHost host, Guid taskId)
    {
        foreach (var status in new[]
                 {
                     TaskStatus.DocsReady, TaskStatus.Planned, TaskStatus.InDev,
                     TaskStatus.Testing, TaskStatus.Review, TaskStatus.Done
                 })
        {
            await host.Tasks.ChangeStatusAsync(taskId, status);
        }
    }

    /// <summary>假的「当前调用方」：有个 agent 身份，但没绑会话。</summary>
    private sealed class FakeSessions(string agentId) : IAgentSessionAccessor
    {
        public CredentialIdentity? CurrentCredential => null;

        public string? CurrentAgentId => agentId;

        public string? CurrentMcpSessionId => null;

        public Task<AgentSessionDto?> CurrentAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<AgentSessionDto?>(null);
    }
}
