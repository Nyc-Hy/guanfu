using Guanfu.Domain;

namespace Guanfu.Application.Services;

/// <summary>
/// 数据库写入审批闸门。工具名与类别也是指纹校验的一部分，旧审批记录仍需按原类型识别。
///
/// 两条路径：
/// 1. 没带 approvalId → 申请一条审批，等人工决定；
/// 2. 带了 approvalId → 校验这条审批确实是给「这个工具 + 这个操作 + 这个项目」批的，
///    然后**原子占住**它。批一次只能用一次。
/// </summary>
public interface IApprovalGate
{
    /// <summary>
    /// 取得执行许可。通过时审批已被占住（Approved → Executing），
    /// 调用方**必须**在执行结束后调用 <see cref="CompleteAsync"/>，否则审批会卡在 Executing。
    /// </summary>
    Task<ApprovalGateResult> AcquireAsync(
        string toolName,
        string kind,
        string payload,
        string summary,
        string? requestedBy,
        Guid? taskId,
        Guid projectId,
        Guid? approvalId,
        int waitSeconds,
        CancellationToken cancellationToken = default,
        /// <summary>
        /// 这条审批归谁批（成员 id）。
        ///
        /// 「审批只能个人审批」—— agent 的写操作要人点头，
        /// 点的是**这把钥匙背后的人**。传 null = 还没归到人身上。
        /// </summary>
        Guid? requesterMemberId = null,
        /// <summary>
        /// 这条审批来自哪个 agent 会话。
        ///
        /// 人批准时若勾了「授权本会话」，授权就挂在这个会话上
        /// （同一个会话里的同类写不用逐条再批，换个会话照样要批）。
        /// </summary>
        Guid? sessionId = null);

    /// <summary>收尾：把审批标记为已执行（成功或失败都算消费掉了）。</summary>
    Task CompleteAsync(Guid approvalId, string? resultSummary, CancellationToken cancellationToken = default);
}

public sealed record ApprovalGateResult(
    bool Approved,
    Guid ApprovalId,
    string Status,
    string Message);

public sealed class ApprovalGate(IApprovalService approvals) : IApprovalGate
{
    public async Task<ApprovalGateResult> AcquireAsync(
        string toolName,
        string kind,
        string payload,
        string summary,
        string? requestedBy,
        Guid? taskId,
        Guid projectId,
        Guid? approvalId,
        int waitSeconds,
        CancellationToken cancellationToken = default,
        Guid? requesterMemberId = null,
        Guid? sessionId = null)
    {
        if (approvalId is not null)
        {
            return await ConsumeAsync(approvalId.Value, toolName, kind, payload, projectId, cancellationToken);
        }

        var approval = await approvals.RequestAsync(
            toolName, kind, payload, summary, requestedBy, taskId, projectId,
            ApprovalService.DefaultTtlMinutes, cancellationToken, requesterMemberId, sessionId);

        var decided = waitSeconds <= 0
            ? approval
            : await approvals.AwaitAsync(approval.Id, Math.Min(waitSeconds, 300), cancellationToken);

        if (decided.Status != nameof(ApprovalStatus.Approved))
        {
            var message = decided.Status switch
            {
                nameof(ApprovalStatus.Pending) => $"等待人工审批。用 guanfu_get_approval 查询，批准后带 approvalId={decided.Id} 和原 SQL 续跑。",
                nameof(ApprovalStatus.Rejected) => $"已被驳回，未执行。原因: {decided.DecisionReason}",
                _ => $"审批状态为 {decided.Status}，请查询审批记录并确认结果。"
            };

            return new ApprovalGateResult(false, decided.Id, decided.Status, message);
        }

        // 人工在等待期间批的 —— 也要占住。否则两个并发请求能拿同一条审批跑两遍。
        return await ConsumeAsync(decided.Id, toolName, kind, payload, projectId, cancellationToken);
    }

    public async Task CompleteAsync(Guid approvalId, string? resultSummary, CancellationToken cancellationToken = default)
    {
        await approvals.MarkExecutedAsync(approvalId, resultSummary, cancellationToken);
    }

    private async Task<ApprovalGateResult> ConsumeAsync(
        Guid approvalId,
        string toolName,
        string kind,
        string payload,
        Guid projectId,
        CancellationToken cancellationToken)
    {
        var consumed = await approvals.TryConsumeAsync(
            approvalId, toolName, kind, payload, projectId, cancellationToken);

        return consumed.Ok
            ? new ApprovalGateResult(true, consumed.ApprovalId, consumed.Status, "审批已通过。")
            : new ApprovalGateResult(false, consumed.ApprovalId, consumed.Status, consumed.Error ?? "审批未通过。");
    }
}
