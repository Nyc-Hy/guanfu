using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;
using Guanfu.Mcp;

namespace Guanfu.Tests;

/// <summary>
/// 中央审计怎么记「结果」那一列。
///
/// 兜底过滤器把 ok=false 一律标成 isError —— 对协议客户端是对的（业务失败要让客户端看见），
/// 但审计不能照搬：走审批闸门的工具把「等审批」也返回成 ok=false，
/// 记成「错误」的话，agent 每申请一次审批，账上就多一行红字，人反而找不到该去批的那一条。
/// </summary>
public sealed class ToolAuditOutcomeTests
{
    private static CallToolResult Result(string json, bool isError = true) => new()
    {
        IsError = isError,
        Content = [new TextContentBlock { Text = json }]
    };

    private const string PendingJson =
        "{\"ok\":false,\"approvalId\":\"11111111-2222-3333-4444-555555555555\"," +
        "\"approvalStatus\":\"Pending\",\"message\":\"等待人工审批。\",\"error\":\"等待人工审批。\"}";

    [Fact]
    public void 等审批记成待审批而不是错误()
    {
        var shape = ToolResultShape.Read(Result(PendingJson));

        Assert.NotNull(shape);
        Assert.True(shape.Value.IsFailure);
        Assert.True(shape.Value.IsPendingApproval);
        Assert.Equal("pending", ToolCallRecorder.OutcomeOf(isError: true, shape, toolDisabled: false));
    }

    [Fact]
    public void 被驳回记成已拒绝()
    {
        var shape = ToolResultShape.Read(Result(
            "{\"ok\":false,\"approvalId\":\"11111111-2222-3333-4444-555555555555\"," +
            "\"approvalStatus\":\"Rejected\",\"message\":\"已被驳回，未执行。\"}"));

        Assert.NotNull(shape);
        Assert.True(shape.Value.IsRejected);
        Assert.Equal("denied", ToolCallRecorder.OutcomeOf(isError: true, shape, toolDisabled: false));
    }

    [Fact]
    public void 普通的业务失败照旧记成错误()
    {
        var shape = ToolResultShape.Read(Result("{\"ok\":false,\"error\":\"项目里没有编号为 REQ-009 的任务。\"}"));

        Assert.NotNull(shape);
        Assert.Null(shape.Value.ApprovalId);
        Assert.False(shape.Value.IsPendingApproval);
        Assert.False(shape.Value.IsRejected);
        Assert.Equal("error", ToolCallRecorder.OutcomeOf(isError: true, shape, toolDisabled: false));
    }

    [Fact]
    public void 工具被关掉时不管什么形状都记成已拒绝()
    {
        var shape = ToolResultShape.Read(Result(
            "{\"ok\":false,\"error\":\"工具 guanfu_list_tasks 已在观复的「MCP 工具」页面被关闭。\"}"));

        Assert.Equal(
            "denied",
            ToolCallRecorder.OutcomeOf(isError: true, shape, toolDisabled: true));
    }

    [Fact]
    public void 成功的调用不受影响()
    {
        var shape = ToolResultShape.Read(Result("{\"ok\":true,\"spec\":{}}", isError: false));

        // ok=true 不是业务失败，读不出形状；没标 isError 的结果也不会去读
        Assert.Null(shape);
        Assert.Equal("success", ToolCallRecorder.OutcomeOf(isError: false, shape: null, toolDisabled: false));
    }

    [Fact]
    public void 抛异常的兜底结果与读不出形状的报错都记成错误()
    {
        // 兜底过滤器转出来的 {ok:false,error,tool} 是一种；另一种是根本不是 JSON 的报错文本
        var fallback = ToolResultShape.Read(Result("{\"ok\":false,\"error\":\"库忙。\",\"tool\":\"guanfu_get_task\"}"));
        Assert.Equal("error", ToolCallRecorder.OutcomeOf(isError: true, fallback, toolDisabled: false));

        var notJson = ToolResultShape.Read(Result("{ \"ok\" 这段文字恰好长这样，但不是 JSON"));
        Assert.Null(notJson);
        Assert.Equal("error", ToolCallRecorder.OutcomeOf(isError: true, notJson, toolDisabled: false));
    }

    [Fact]
    public void 形状里带着审批号状态与说明()
    {
        var shape = ToolResultShape.Read(Result(PendingJson))!.Value;

        Assert.Equal(Guid.Parse("11111111-2222-3333-4444-555555555555"), shape.ApprovalId);
        Assert.Equal("Pending", shape.ApprovalStatus);
        // message 与 error 都有：以给人看的那句 message 为准
        Assert.Equal("等待人工审批。", shape.Message);
    }

    [Fact]
    public void 全零的审批号不当审批()
    {
        // 没走到审批就失败的那几次也带着 approvalId（值是全零）—— 那不是一条审批
        var shape = ToolResultShape.Read(Result(
            "{\"ok\":false,\"approvalId\":\"00000000-0000-0000-0000-000000000000\"," +
            "\"approvalStatus\":\"Rejected\",\"message\":\"这个迭代版本已经验收过了。\"}"));

        Assert.NotNull(shape);
        Assert.Null(shape.Value.ApprovalId);
    }

    [Fact]
    public async Task 审计行带上审批号与说明()
    {
        using var host = new GuanfuTestHost();
        var recorder = new ToolCallRecorder(host.Audit);
        var approvalId = Guid.NewGuid();

        await recorder.RecordAsync(
            "guanfu_set_project_spec", null, "pending", 12,
            approvalId: approvalId, resultSummary: "等待人工审批。");
        await recorder.RecordAsync("guanfu_get_task", null, "error", 3);

        var rows = await host.Db.ToolCallAudits.AsNoTracking()
            .OrderBy(r => r.Sequence).ToListAsync();

        var pending = rows[0];
        Assert.Equal(approvalId, pending.ApprovalId);
        Assert.True(pending.RequiredApproval);
        Assert.Equal("等待人工审批。", pending.ResultSummary);

        // 不带审批号的照旧：不是「需要审批」的调用，也不带说明
        var plain = rows[1];
        Assert.Null(plain.ApprovalId);
        Assert.False(plain.RequiredApproval);
        Assert.Null(plain.ResultSummary);
    }
}
