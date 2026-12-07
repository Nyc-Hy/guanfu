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

    // ---- 谁能签：这两条审批不走「自己的单子自己批」 ----
    //
    // REST 改规约要 owner 的人工凭证，验收要人工凭证或管理员；走审批通道不能比这更松。
    // 申请人是普通成员时归属人不能写成他 —— 否则他自己在审批页点一下就签了，
    // 而 MCP 调用里没有成员身份，服务层的管理员判定拦不住。

    [Fact]
    public async Task 规约审批不归申请人_普通成员批不了_管理员批得了()
    {
        using var host = new GuanfuTestHost();
        var members = new MemberService(host.Db, host.Clock);
        var alice = await members.CreateAsync("alice", "爱丽丝", "password-1");
        var boss = await members.CreateAsync("boss", "老板", "password-2");
        var project = await host.Projects.CreateAsync("项目");

        // alice 的 agent 发起：凭证背后站着的是 alice
        var tools = SpecTools(host, MemberCredential(alice.Id, MemberRole.Member));
        var requested = await tools.SetProjectSpecAsync(projectId: project.Id, definitionOfDone: ["单测全过"]);

        var approval = Assert.Single(await host.Approvals.ListAsync(ApprovalStatus.Pending));
        Assert.Null(approval.AssigneeMemberId);

        // alice 自己（普通成员）批不动
        var asAlice = ScopedApprovals(host, alice.Id, "alice", "爱丽丝", MemberRole.Member);
        var ex = await Assert.ThrowsAsync<GuanfuException>(
            () => asAlice.DecideAsync(requested.ApprovalId, approve: true, decidedBy: "爱丽丝"));
        Assert.Contains("不是你的", ex.Message);

        // 管理员批得了，agent 续跑后生效
        var asBoss = ScopedApprovals(host, boss.Id, "boss", "老板", MemberRole.Admin);
        await asBoss.DecideAsync(requested.ApprovalId, approve: true, decidedBy: "老板");

        var applied = await tools.SetProjectSpecAsync(
            projectId: project.Id, definitionOfDone: ["单测全过"], approvalId: requested.ApprovalId);

        Assert.True(applied.Ok, applied.Error);
        Assert.Equal(["单测全过"], (await host.Specs.GetAsync(project.Id)).DefinitionOfDone);
    }

    [Fact]
    public async Task 验收审批不归申请人_普通成员批不了_管理员批得了()
    {
        using var host = new GuanfuTestHost();
        var members = new MemberService(host.Db, host.Clock);
        var alice = await members.CreateAsync("alice", "爱丽丝", "password-1");
        var boss = await members.CreateAsync("boss", "老板", "password-2");
        var project = await host.Projects.CreateAsync("项目");
        var milestone = await host.Milestones.CreateAsync(project.Id, "12月版本");

        var tools = MilestoneTools(host, MemberCredential(alice.Id, MemberRole.Member));
        var requested = await tools.AcceptMilestoneAsync(milestone.Id, projectId: project.Id);

        Assert.Null(Assert.Single(await host.Approvals.ListAsync(ApprovalStatus.Pending)).AssigneeMemberId);

        var asAlice = ScopedApprovals(host, alice.Id, "alice", "爱丽丝", MemberRole.Member);
        await Assert.ThrowsAsync<GuanfuException>(
            () => asAlice.DecideAsync(requested.ApprovalId, approve: true, decidedBy: "爱丽丝"));
        Assert.Null((await host.Milestones.GetAsync(milestone.Id)).AcceptedAt);

        var asBoss = ScopedApprovals(host, boss.Id, "boss", "老板", MemberRole.Admin);
        await asBoss.DecideAsync(requested.ApprovalId, approve: true, decidedBy: "老板");

        var applied = await tools.AcceptMilestoneAsync(
            milestone.Id, projectId: project.Id, approvalId: requested.ApprovalId);

        Assert.True(applied.Ok, applied.Error);
        var after = await host.Milestones.GetAsync(milestone.Id);
        Assert.NotNull(after.AcceptedAt);
        Assert.Equal("老板", after.AcceptedBy);
    }

    [Fact]
    public async Task 摘要把完成定义的改动逐条列全()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("项目");
        var tools = SpecTools(host);

        var five = Enumerable.Range(1, 5).Select(i => $"第{i}条完成定义").ToArray();
        await tools.SetProjectSpecAsync(projectId: project.Id, definitionOfDone: five);

        var approval = Assert.Single(await host.Approvals.ListAsync(ApprovalStatus.Pending));
        // 以前只列前三条：第四、第五条是人签了却没看见的
        foreach (var item in five)
        {
            Assert.Contains(item, approval.Summary);
        }

        // 条目再长也是每一条都露面、单条超长才截断 ——
        // 以前超预算后整条丢掉、只写「等 N 条」，那几条就是签了个没看见
        var many = Enumerable.Range(1, 30).Select(i => $"第{i}条" + new string('长', 60)).ToArray();
        await tools.SetProjectSpecAsync(projectId: project.Id, definitionOfDone: many);

        var listed = (await host.Approvals.ListAsync(ApprovalStatus.Pending))
            .Select(a => a.Summary)
            .Single(s => s.Contains("完成定义 0 条 → 30 条", StringComparison.Ordinal));
        foreach (var item in many)
        {
            Assert.Contains(item[..(item.IndexOf('条') + 1)], listed);
        }
        Assert.Contains("长…", listed);
        Assert.DoesNotContain("等 ", listed);

        // 只有一种情况收成「等 N 条」：条数多到离谱（整份重写上百条）——
        // 那时逐条列出来，整句摘要又会撑爆审批页
        var absurd = Enumerable.Range(1, 150).Select(i => $"条目{i}" + new string('长', 60)).ToArray();
        await tools.SetProjectSpecAsync(projectId: project.Id, definitionOfDone: absurd);

        var collapsed = (await host.Approvals.ListAsync(ApprovalStatus.Pending))
            .Select(a => a.Summary)
            .Single(s => s.Contains("完成定义 0 条 → 150 条", StringComparison.Ordinal));
        Assert.Matches(@"等 \d+ 条", collapsed);
        Assert.DoesNotContain("条目150", collapsed);
    }

    [Fact]
    public async Task 移除那一段一条都列不下时也写得干净()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("项目");
        var tools = SpecTools(host);

        // 现有的规约就有上百条，新规约整份换掉：「新增」那一段先把预算用光，
        // 轮到「移除」时一条都列不下
        var existing = Enumerable.Range(1, 150).Select(i => $"旧{i}条" + new string('长', 60)).ToArray();
        await host.Specs.UpdateAsync(project.Id, new ProjectSpecInput(DefinitionOfDone: existing), "测试");

        await tools.SetProjectSpecAsync(
            projectId: project.Id,
            definitionOfDone: Enumerable.Range(1, 150).Select(i => $"新{i}条" + new string('长', 60)).ToArray());

        var summary = (await host.Approvals.ListAsync(ApprovalStatus.Pending))
            .Select(a => a.Summary)
            .Single(s => s.Contains("完成定义 150 条 → 150 条", StringComparison.Ordinal));
        Assert.Contains("移除：等 150 条。", summary);
    }

    [Fact]
    public async Task 文本字段的改动有预算_但哪几个字段改了永远说全()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("项目");
        var tools = SpecTools(host);

        // 先落一份现成的规约，五个文本字段也都是长文：前后各带全文的话，一句摘要能到几万字
        var oldText = new string('旧', 5000);
        var newText = new string('新', 5000);
        await host.Specs.UpdateAsync(project.Id, new ProjectSpecInput(
            Purpose: oldText,
            DefinitionOfDone: ["旧的一条"],
            CommitConvention: oldText,
            TestCommand: oldText,
            BranchConvention: oldText,
            Guardrails: oldText), "测试");

        await tools.SetProjectSpecAsync(
            projectId: project.Id,
            purpose: newText,
            definitionOfDone: Enumerable.Range(1, 30).Select(i => $"第{i}条" + new string('长', 60)).ToArray(),
            commitConvention: newText,
            testCommand: newText,
            branchConvention: newText,
            guardrails: newText);

        var approval = Assert.Single(
            await host.Approvals.ListAsync(ApprovalStatus.Pending),
            a => a.Summary.Contains("完成定义 1 条 → 30 条"));
        var summary = approval.Summary;

        // 五个字段都改了，五个都得露面 —— 以前超预算后整项省略，只写「等 N 项改动没列出来」，
        // 人签的字就覆盖不到他没看见的那一项
        foreach (var label in new[] { "项目目标", "提交信息约定", "测试命令", "分支命名约定", "红线与禁忌" })
        {
            Assert.Contains(label, summary);
        }
        Assert.DoesNotContain("没列出来", summary);

        // 完成定义的 30 条也逐条在（它那一段有自己的预算，不跟文本字段抢）
        Assert.Contains("第30条", summary);

        // 预算紧了：后面的字段先缩短片段，再紧就只列字段名
        Assert.Contains("…", summary);
        Assert.Contains("红线与禁忌也有改动（内容见原始请求）", summary);

        // 但确实有预算：完成定义那一段（30 条 × 约 62 字）加文本字段那一段（两千字出头），不到四千二百字
        Assert.True(summary.Length <= 4200, $"摘要 {summary.Length} 字，超出预算。");

        // 截断的只是给人看的那一句；全文仍在审批的原始请求里，人签之前看得全
        Assert.Contains(newText, approval.Payload);
    }

    private static CredentialIdentity MemberCredential(Guid memberId, MemberRole role) => new(
        CredentialKind.Member, "member", [], "fp", MemberId: memberId, MemberRole: role);

    /// <summary>以某个成员的身份裁决（团队形态下浏览器里那一下）。</summary>
    private static ApprovalService ScopedApprovals(
        GuanfuTestHost host, Guid memberId, string userName, string displayName, MemberRole role) =>
        new(host.Db, host.Clock,
            currentMember: new FixedScope(new MemberScope(memberId, userName, displayName, role)));

    private sealed class FixedScope(MemberScope scope) : ICurrentMemberScope
    {
        public MemberScope? Current { get; set; } = scope;
    }

    /// <summary>规约工具：会话里有个叫 agent-x 的 agent（用来证明落笔的不是它）。</summary>
    private static SpecWriteMcpTools SpecTools(GuanfuTestHost host, CredentialIdentity? credential = null)
    {
        var sessions = new FakeSessions("agent-x", credential);

        return new SpecWriteMcpTools(
            host.Specs,
            host.Gate,
            host.Approvals,
            host.Milestones,
            host.Clock,
            new ProjectScopeResolver(host.Db, sessions),
            sessions);
    }

    private static MilestoneMcpTools MilestoneTools(GuanfuTestHost host, CredentialIdentity? credential = null)
    {
        var sessions = new FakeSessions("agent-x", credential);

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

    /// <summary>假的「当前调用方」：有个 agent 身份，但没绑会话；凭证可给可不给。</summary>
    private sealed class FakeSessions(string agentId, CredentialIdentity? credential = null) : IAgentSessionAccessor
    {
        public CredentialIdentity? CurrentCredential => credential;

        public string? CurrentAgentId => agentId;

        public string? CurrentMcpSessionId => null;

        public Task<AgentSessionDto?> CurrentAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<AgentSessionDto?>(null);
    }
}
