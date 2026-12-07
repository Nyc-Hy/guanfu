using System.ComponentModel;
using ModelContextProtocol.Server;
using Guanfu.Application;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;

namespace Guanfu.Mcp;

/// <summary>
/// 规约写入的结果。
///
/// 规约是**人定的规矩** —— agent 不能自己定「什么算做完」（规矩 36）。
/// 所以这条工具的正常流程是两步：
/// 1. 第一次调用 → 生成一条待人批准的审批，返回审批号；
/// 2. 人在审批页签字后 → 带**同一个** approvalId 再调一次 → 才真正写入。
///
/// 与数据库写入走的是同一套闸门（<see cref="IApprovalGate"/>）——
/// 「令牌式续跑」，批一次只能用一次。
/// </summary>
public sealed record ProjectSpecWriteToolResult(
    bool Ok,
    Guid ApprovalId,
    string ApprovalStatus,
    string Message,
    string? Error = null,
    ProjectSpecDto? Spec = null,
    DateTimeOffset? ApprovalExpiresAt = null,
    int? ApprovalRemainingMinutes = null);

/// <summary>
/// 两条审批通道共用的东西：作用域解析、批准人、有效期。
/// </summary>
internal static class ApprovalChannel
{
    /// <summary>
    /// 算出这次调用算在哪个项目上。
    ///
    /// 优先用会话绑定的项目（agent 在哪个仓库干活就落到哪个项目），
    /// 没有会话时才看调用方显式传的 projectId。两边都对不上就拒 ——
    /// 不能让 agent 拿着 A 项目的会话去动 B 项目（规矩 26）。
    /// </summary>
    public static async Task<ProjectScope> ResolveScopeAsync(
        IProjectScopeResolver? scopeResolver,
        Guid? projectId,
        CancellationToken cancellationToken)
    {
        if (scopeResolver is not null)
        {
            return await scopeResolver.ResolveAsync(projectId, cancellationToken);
        }

        if (projectId is Guid pid)
        {
            return new ProjectScope(pid, string.Empty, null, null, null);
        }

        throw new GuanfuException(
            "当前调用没有绑定项目。请显式传 projectId。");
    }

    /// <summary>
    /// 批准人。取不到就写「人工批准」——
    /// 记成「human」等于没记是谁点的，审计里看不出追责对象。
    /// </summary>
    public static async Task<string> ReadApproverAsync(
        IApprovalService approvals,
        Guid approvalId,
        CancellationToken cancellationToken)
    {
        var approval = await approvals.GetAsync(approvalId, cancellationToken);
        var decidedBy = approval?.DecidedBy;

        return string.IsNullOrWhiteSpace(decidedBy) ? "人工批准" : decidedBy.Trim();
    }

    /// <summary>这条审批还剩几分钟有效（取不到就当没有）。</summary>
    public static int? RemainingMinutes(DateTimeOffset? expiresAt, IClock clock) =>
        expiresAt is DateTimeOffset at
            ? (int)Math.Max(0, Math.Ceiling((at - clock.UtcNow).TotalMinutes))
            : null;
}

/// <summary>
/// 规约写入通道。
///
/// 规矩是**人的决定**（规矩 36），所以这里没有「agent 直接写」这条路：
/// agent 只能**发起**，生成一条待人批准的审批；人签了字，agent 带着同一个
/// approvalId 再调一次，才真正生效。
///
/// 整份覆盖：规约是「现在该是什么样」，不是补丁（<c>ProjectSpecService</c> 就是这个口径）。
/// </summary>
[McpServerToolType]
public sealed class SpecWriteMcpTools(
    IProjectSpecService specs,
    IApprovalGate approvalGate,
    IApprovalService approvals,
    IMilestoneService milestones,
    IClock clock,
    IProjectScopeResolver? scopeResolver = null,
    IAgentSessionAccessor? sessions = null)
{
    /// <summary>整条摘要的预算（字符）。审批页上只显示这一句，没上限的话人翻不到「批准」。</summary>
    private const int SummaryBudget = 2000;

    /// <summary>单个文本字段的前后值各截多少字符。</summary>
    private const int TextSnippetBudget = 300;

    [McpServerTool(Name = "guanfu_set_project_spec")]
    [McpRequiresApproval]
    [Description(
        "提交**规约**（人定的规矩：什么算做完、提交怎么写、测试怎么跑）的修改。\n" +
        "**这不是直接写入** —— 规约是人的决定，这条工具只会生成一条待人批准的审批；\n" +
        "人在审批页签字之后，带上**同一个 approvalId** 再调一次，修改才真正生效" +
        "（这条审批只归管理员或 owner 签，申请人自己批不了）。\n" +
        "**整份覆盖**：没给的字段会被清空（不是补丁）—— 动手前先 guanfu_get_project_spec 读一份，\n" +
        "把要保留的内容一起带上。\n" +
        "milestoneId 传了就改那个迭代版本自己那层规约，不传就改项目级规约。\n" +
        "返回 ok=true 与审批号；人还没批时 ok=false，error 里带 approvalId 与原因。")]
    public async Task<ProjectSpecWriteToolResult> SetProjectSpecAsync(
        Guid? projectId = null,
        Guid? milestoneId = null,
        [Description("项目目标 / 背景。整份覆盖：不传 = 清空。")] string? purpose = null,
        [Description("完成定义（DoD），一条一项。整份覆盖：不传 = 清空。")] IReadOnlyList<string>? definitionOfDone = null,
        [Description("提交信息约定。整份覆盖：不传 = 清空。")] string? commitConvention = null,
        [Description("测试命令。整份覆盖：不传 = 清空。")] string? testCommand = null,
        [Description("分支命名约定。整份覆盖：不传 = 清空。")] string? branchConvention = null,
        [Description("红线 / 禁忌。整份覆盖：不传 = 清空。")] string? guardrails = null,
        [Description("续跑用：人批准后，带上同一个 approvalId 再调一次。")] Guid? approvalId = null,
        [Description("等人工审批的秒数（0 = 不等，直接返回待批）。")] int waitSeconds = 0,
        CancellationToken cancellationToken = default)
    {
        Guid acquiredApprovalId = approvalId ?? Guid.Empty;
        bool consumed = false;
        string? approvalSummary = null;
        ApprovalGateResult? gate = null;

        try
        {
            var scope = await ApprovalChannel.ResolveScopeAsync(scopeResolver, projectId, cancellationToken);

            // 规约内容：整份覆盖 —— 没给的字段就是空。
            var input = new ProjectSpecInput(
                purpose,
                definitionOfDone ?? Array.Empty<string>(),
                commitConvention,
                testCommand,
                branchConvention,
                guardrails);

            // 里程碑那层：先确认它属于这个项目 ——
            // 不然一条审批能写到别的项目的规约上去。
            var scopeLabel = "项目";
            if (milestoneId is Guid mid)
            {
                var milestone = await milestones.GetAsync(mid, cancellationToken);
                if (milestone.ProjectId != scope.ProjectId)
                {
                    const string reason = "这个迭代版本不属于当前项目。";
                    return new ProjectSpecWriteToolResult(
                        false, acquiredApprovalId, nameof(ApprovalStatus.Rejected), reason, reason);
                }

                scopeLabel = $"迭代版本「{milestone.Name}」";
            }

            var current = milestoneId is Guid readMilestoneId
                ? await specs.GetForMilestoneAsync(scope.ProjectId, readMilestoneId, cancellationToken)
                : await specs.GetAsync(scope.ProjectId, cancellationToken);

            var summary = BuildSummary(current, input, scopeLabel);

            // payload 绑住这次改动的**全部**内容：
            // 续跑时内容变了（改了 DoD、换了里程碑），就对不上这条审批。
            var payload = GuanfuJson.Serialize(new
            {
                scope = milestoneId is null ? "project" : "milestone",
                milestoneId,
                spec = input
            });

            var requestedBy = scope.AgentId ?? sessions?.CurrentCredential?.Subject;

            // 归属人**刻意留空**：这条审批不能走「自己的单子自己批」——
            // 要不申请人（普通成员）自己点一下就把规约改了，而 REST 改规约要的是 owner 的人工凭证。
            // 留空之后只有管理员与 owner 批得动（ApprovalService.DecideAsync 的现有口径）。
            gate = await approvalGate.AcquireAsync(
                "guanfu_set_project_spec", "spec.write", payload, summary,
                requestedBy, scope.TaskId, scope.ProjectId, approvalId, waitSeconds, cancellationToken,
                requesterMemberId: null,
                scope.SessionId);

            acquiredApprovalId = gate.ApprovalId;

            if (!gate.Approved)
            {
                var pending = await approvals.GetAsync(gate.ApprovalId, cancellationToken);
                return new ProjectSpecWriteToolResult(
                    false, gate.ApprovalId, gate.Status, gate.Message, gate.Message,
                    null, pending?.ExpiresAt,
                    ApprovalChannel.RemainingMinutes(pending?.ExpiresAt, clock));
            }

            // 审批已经占住了 —— 下面必须收尾。
            consumed = true;

            // 写进去的是**人的决定**：记批准人，不记 agent。
            var updatedBy = BuildUpdatedBy(
                await ApprovalChannel.ReadApproverAsync(approvals, gate.ApprovalId, cancellationToken));

            var written = milestoneId is Guid writeMilestoneId
                ? await specs.UpdateForMilestoneAsync(
                    scope.ProjectId, writeMilestoneId, input, updatedBy, cancellationToken)
                : await specs.UpdateAsync(
                    scope.ProjectId, input, updatedBy, cancellationToken);

            approvalSummary =
                $"已写入{scopeLabel}的规约（完成定义 {written.DefinitionOfDone.Count} 条；{updatedBy}）。";

            return new ProjectSpecWriteToolResult(
                true, gate.ApprovalId, nameof(ApprovalStatus.Executed), approvalSummary, null, written);
        }
        catch (Exception ex)
        {
            approvalSummary = $"写入规约失败: {ex.Message}";

            return new ProjectSpecWriteToolResult(
                false, acquiredApprovalId,
                // 审批还没占住 = 压根没走到审批这一步；有占住 = 审批用掉了。
                gate is null ? "Error" : nameof(ApprovalStatus.Executed),
                approvalSummary, ex.Message);
        }
        finally
        {
            if (consumed && gate is not null)
            {
                try
                {
                    // 收尾用不可取消的 token：调用方断开时更需要把审批收干净。
                    // 用调用方的 token 的话，一取消收尾必失败，审批卡在 Executing 直到超时回收。
                    await approvalGate.CompleteAsync(gate.ApprovalId, approvalSummary, CancellationToken.None);
                }
                catch (Exception)
                {
                    // 收尾失败不能盖掉真正的执行结果
                }
            }
        }
    }

    /// <summary>
    /// 规约的「谁改的」—— 记批准人，不记 agent。
    /// agent 只是提议，写进去的是**人的决定**。
    /// </summary>
    private static string BuildUpdatedBy(string? decidedBy)
    {
        var approver = string.IsNullOrWhiteSpace(decidedBy) ? null : decidedBy.Trim();

        return approver is null
            ? "agent 提议 · 人工批准"
            : $"agent 提议 · 人工批准（批准人：{approver}）";
    }

    /// <summary>
    /// 给人看的摘要 —— 审批页上除了这一句什么也没显示，
    /// 所以「改哪些字段、DoD 从几条变成几条」必须写在这里（规矩 20 的同一口气）。
    /// </summary>
    private static string BuildSummary(ProjectSpecDto current, ProjectSpecInput next, string scopeLabel)
    {
        var changes = new List<string>();

        var currentDoD = current.DefinitionOfDone;
        var nextDoD = next.DefinitionOfDone ?? Array.Empty<string>();

        changes.Add($"完成定义 {currentDoD.Count} 条 → {nextDoD.Count} 条");

        var added = nextDoD.Where(i => !currentDoD.Contains(i, StringComparer.Ordinal)).ToList();
        var removed = currentDoD.Where(i => !nextDoD.Contains(i, StringComparer.Ordinal)).ToList();

        if (added.Count > 0)
        {
            changes.Add($"新增：{ListDefinitionOfDone(added)}");
        }

        if (removed.Count > 0)
        {
            changes.Add($"移除：{ListDefinitionOfDone(removed)}");
        }

        AddTextChange(changes, "项目目标", current.Purpose, next.Purpose);
        AddTextChange(changes, "提交信息约定", current.CommitConvention, next.CommitConvention);
        AddTextChange(changes, "测试命令", current.TestCommand, next.TestCommand);
        AddTextChange(changes, "分支命名约定", current.BranchConvention, next.BranchConvention);
        AddTextChange(changes, "红线与禁忌", current.Guardrails, next.Guardrails);

        // 整条摘要也要有预算：五个文本字段各带前后全文的话，一句摘要能到几万字，
        // 审批页上人翻不到「批准」按钮。超了就写明还差几项 —— 全文在审批的「查看原始请求」里。
        // 第一条（完成定义几条 → 几条）永远留着：它最短，也最该让人一眼看见。
        var parts = new List<string>();
        var used = 0;
        foreach (var change in changes)
        {
            if (parts.Count > 0 && used + change.Length > SummaryBudget)
            {
                parts.Add($"等 {changes.Count - parts.Count} 项改动没列出来");
                break;
            }

            parts.Add(change);
            used += change.Length + 1;
        }

        return $"修改{scopeLabel}的规约：{string.Join("；", parts)}。";
    }

    /// <summary>
    /// 完成定义的改动**逐条列全** —— 它是评审的尺子，人签的字得覆盖到每一条，
    /// 只列前三条的话，第四条起是签了个没看见。超过预算才截断，并写明还差几条
    /// （全文在审批的「查看原始请求」里）。
    /// </summary>
    private static string ListDefinitionOfDone(IReadOnlyList<string> items)
    {
        const int budget = 700;
        const int maxItemLength = 200;

        var listed = new List<string>();
        var used = 0;

        foreach (var item in items)
        {
            var text = item.Length > maxItemLength ? item[..maxItemLength] + "…" : item;

            if (listed.Count > 0 && used + text.Length > budget)
            {
                return $"{string.Join("、", listed)} 等 {items.Count - listed.Count} 条";
            }

            listed.Add(text);
            used += text.Length + 1;
        }

        return string.Join("、", listed);
    }

    /// <summary>只有真变了才写进摘要 —— 一样的东西不该占人的眼睛。</summary>
    private static void AddTextChange(List<string> changes, string label, string? before, string? after)
    {
        var b = string.IsNullOrWhiteSpace(before) ? null : before.Trim();
        var a = string.IsNullOrWhiteSpace(after) ? null : after.Trim();

        if (string.Equals(b, a, StringComparison.Ordinal))
        {
            return;
        }

        changes.Add($"{label}「{Snippet(b)}」→「{Snippet(a)}」");
    }

    /// <summary>
    /// 单个字段的前后值各截一段：全文照抄的话，一条摘要就能把审批页撑爆。
    /// 截断处写省略号，全文在审批的「查看原始请求」里。
    /// </summary>
    private static string Snippet(string? text) =>
        text is null
            ? "（空）"
            : text.Length > TextSnippetBudget ? text[..TextSnippetBudget] + "…" : text;
}
