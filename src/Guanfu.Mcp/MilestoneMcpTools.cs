using System.ComponentModel;
using ModelContextProtocol.Server;
using Guanfu.Application;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;

namespace Guanfu.Mcp;

/// <summary>验收前检查的结果。</summary>
public sealed record MilestoneAcceptanceCheckToolResult(
    bool Ok,
    MilestoneAcceptanceCheckDto? Check,
    string? Error = null);

/// <summary>
/// 验收申请的结果。
///
/// 验收是**人的签字**（规矩 39），所以这条工具的正常流程也是两步：
/// 1. 第一次调用 → 生成一条待人批准的审批，返回审批号；
/// 2. 人在审批页签字后 → 带**同一个** approvalId 再调一次 → 才真正验收。
/// </summary>
public sealed record MilestoneAcceptToolResult(
    bool Ok,
    Guid ApprovalId,
    string ApprovalStatus,
    string Message,
    string? Error = null,
    MilestoneDto? Milestone = null,
    DateTimeOffset? ApprovalExpiresAt = null,
    int? ApprovalRemainingMinutes = null);

/// <summary>
/// 里程碑验收通道。
///
/// 规矩 39：验收是**人的签字**，条件是整棵子树做完 + 完成定义逐条判过。
/// 所以这里没有「agent 直接验收」这条路：agent 只能**发起**，
/// 生成一条待人批准的审批；人签了字，agent 带着同一个 approvalId 再调一次才生效。
///
/// 撤销验收**不给 agent** —— 那是人的动作（REST 那边是敏感端点，要人工凭证）。
/// </summary>
[McpServerToolType]
public sealed class MilestoneMcpTools(
    IMilestoneService milestones,
    IApprovalGate approvalGate,
    IApprovalService approvals,
    IClock clock,
    IProjectScopeResolver? scopeResolver = null,
    IAgentSessionAccessor? sessions = null)
{
    [McpServerTool(Name = "guanfu_check_milestone_acceptance")]
    [Description(
        "检查这个迭代版本**现在能不能验收**、还差什么。**只读** —— 不申请审批、不改任何东西。\n" +
        "看的是整棵子树（版本 → 需求组 → 需求）：里面还有几个活没做完、" +
        "完成定义里哪几条没判过、哪几条被判成不满足。\n" +
        "口径与真正验收完全一致 —— 这里说能验收，验收就不会被拒。\n" +
        "先查这个，再决定要不要发起验收。")]
    public async Task<MilestoneAcceptanceCheckToolResult> CheckMilestoneAcceptanceAsync(
        Guid milestoneId,
        [Description("项目 id。给了就跟里程碑对账；不绑会话时建议带上。")] Guid? projectId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var milestone = await milestones.GetAsync(milestoneId, cancellationToken);

            // 显式传了 projectId 就要对账（规矩 26）：
            // 不然 agent 拿着 A 项目的会话能查 B 项目。
            if (projectId is Guid pid && pid != milestone.ProjectId)
            {
                return new MilestoneAcceptanceCheckToolResult(
                    false, null, "这个迭代版本不属于指定的项目。");
            }

            AgentSessionDto? session = null;
            if (sessions is not null)
            {
                session = await sessions.CurrentAsync(cancellationToken);
            }

            if (session is not null && session.ProjectId != milestone.ProjectId)
            {
                return new MilestoneAcceptanceCheckToolResult(
                    false, null,
                    "本次调用指定的项目与会话绑定的项目不一致 —— 一个会话只能操作它绑定的那个项目。");
            }

            // 凭证看不见的项目不该被读到（团队部署的最小权限边界）。
            var credential = sessions?.CurrentCredential;
            if (credential is not null && !credential.AllowsProject(milestone.ProjectId))
            {
                return new MilestoneAcceptanceCheckToolResult(
                    false, null, "当前凭证看不到这个迭代版本所属的项目。");
            }

            var check = await milestones.CheckAcceptanceAsync(milestoneId, cancellationToken);
            return new MilestoneAcceptanceCheckToolResult(true, check);
        }
        catch (Exception ex)
        {
            return new MilestoneAcceptanceCheckToolResult(false, null, ex.Message);
        }
    }

    [McpServerTool(Name = "guanfu_accept_milestone")]
    [McpRequiresApproval]
    [Description(
        "申请**验收**一个迭代版本（签字：这个版本做完了）。\n" +
        "**这不是直接验收** —— 验收是人的签字，这条工具只生成一条待人批准的审批；\n" +
        "人在审批页签字之后，带上**同一个 approvalId** 再调一次，验收才真正生效" +
        "（这条审批只归管理员或 owner 签，申请人自己批不了）。\n" +
        "条件（跟人工验收完全一致）：整棵子树里的活都做完了、完成定义逐条判过且没有判成不满足。\n" +
        "先调 guanfu_check_milestone_acceptance 看差在哪，再申请。\n" +
        "验收之后里面的活不许悄悄回退；要改范围得由人撤销验收（这条不给 agent 做）。")]
    public async Task<MilestoneAcceptToolResult> AcceptMilestoneAsync(
        Guid milestoneId,
        [Description("项目 id。不绑会话时必须给。")] Guid? projectId = null,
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

            var milestone = await milestones.GetAsync(milestoneId, cancellationToken);
            if (milestone.ProjectId != scope.ProjectId)
            {
                const string reason = "这个迭代版本不属于当前项目。";
                return new MilestoneAcceptToolResult(
                    false, acquiredApprovalId, nameof(ApprovalStatus.Rejected), reason, reason);
            }

            // 先跑一遍判定 —— 差在哪要写进摘要，人批的时候看得见。
            var check = await milestones.CheckAcceptanceAsync(milestoneId, cancellationToken);

            // 还不能验收就别去烧一条审批：人点了头也会被服务层拒，白让人点一次。
            if (check.AlreadyAccepted)
            {
                const string already = "这个迭代版本已经验收过了；要改范围请由人撤销验收。";
                return new MilestoneAcceptToolResult(
                    false, acquiredApprovalId, nameof(ApprovalStatus.Rejected), already, already);
            }

            if (!check.CanAccept)
            {
                var blocked = string.IsNullOrWhiteSpace(check.BlockedReason)
                    ? "这个迭代版本现在还不能验收。"
                    : check.BlockedReason;
                return new MilestoneAcceptToolResult(
                    false, acquiredApprovalId, nameof(ApprovalStatus.Rejected), blocked, blocked);
            }

            var summary = BuildSummary(check);

            // payload 绑住是哪个里程碑 —— 换了里程碑就不能拿这条审批续跑。
            var payload = GuanfuJson.Serialize(new
            {
                milestoneId,
                projectId = scope.ProjectId
            });

            var requestedBy = scope.AgentId ?? sessions?.CurrentCredential?.Subject;

            // 归属人**刻意留空**：验收是管理员 / owner 的签字（REST 那头是人工凭证或管理员），
            // 不能走「自己的单子自己批」。MCP 调用里没有成员身份，服务层的管理员判定在这儿
            // 是空转的 —— 谁能签字只能靠这道审批来把。留空之后只有管理员与 owner 批得动。
            gate = await approvalGate.AcquireAsync(
                "guanfu_accept_milestone", "milestone.accept", payload, summary,
                requestedBy, scope.TaskId, scope.ProjectId, approvalId, waitSeconds, cancellationToken,
                requesterMemberId: null,
                scope.SessionId);

            acquiredApprovalId = gate.ApprovalId;

            if (!gate.Approved)
            {
                var pending = await approvals.GetAsync(gate.ApprovalId, cancellationToken);
                return new MilestoneAcceptToolResult(
                    false, gate.ApprovalId, gate.Status, gate.Message, gate.Message,
                    null, pending?.ExpiresAt,
                    ApprovalChannel.RemainingMinutes(pending?.ExpiresAt, clock));
            }

            // 审批已经占住了 —— 下面必须收尾。
            consumed = true;

            // 验收人记**批准的人**，不是 agent。
            var acceptedBy = await ApprovalChannel.ReadApproverAsync(
                approvals, gate.ApprovalId, cancellationToken);

            var accepted = await milestones.AcceptAsync(milestoneId, acceptedBy, cancellationToken);

            approvalSummary = $"已验收「{accepted.Name}」（验收人：{accepted.AcceptedBy}）。";

            return new MilestoneAcceptToolResult(
                true, gate.ApprovalId, nameof(ApprovalStatus.Executed),
                approvalSummary, null, accepted);
        }
        catch (Exception ex)
        {
            approvalSummary = $"验收失败: {ex.Message}";

            return new MilestoneAcceptToolResult(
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
    /// 给人看的摘要 —— 审批页上除了这一句什么也没显示，
    /// 所以「子树里多少活、还差什么、完成定义判到哪」必须写在这里。
    /// </summary>
    private static string BuildSummary(MilestoneAcceptanceCheckDto check)
    {
        var parts = new List<string>
        {
            $"迭代版本「{check.MilestoneName}」",
            $"子树里 {check.ScopeTaskCount} 个活"
        };

        if (check.PendingTasks.Count > 0)
        {
            var names = check.PendingTasks.Take(3).Select(t => t.Key ?? t.Title).ToList();
            parts.Add(
                $"还有 {check.PendingTasks.Count} 个没做完" +
                $"（{string.Join("、", names)}{(check.PendingTasks.Count > 3 ? " 等" : "")}）");
        }
        else
        {
            parts.Add("活都做完了");
        }

        if (check.UnjudgedDefinitionOfDone.Count > 0)
        {
            parts.Add($"完成定义还有 {check.UnjudgedDefinitionOfDone.Count} 条没判过");
        }

        if (check.FailedDefinitionOfDone.Count > 0)
        {
            parts.Add($"完成定义有 {check.FailedDefinitionOfDone.Count} 条被判成不满足");
        }

        if (check.AlreadyAccepted)
        {
            parts.Add($"已经验收过（{check.AcceptedBy}）");
        }

        return $"验收迭代版本：{string.Join("，", parts)}。";
    }
}
