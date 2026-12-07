using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace Guanfu.Mcp;

/// <summary>
/// 工具结果里的「业务形状」。
///
/// SDK 把工具返回的 DTO 序列化成一段 JSON、放进唯一的文本块。中央过滤器要从中读出两件事：
/// 这次调用在业务上成没成（<c>ok</c>），以及 —— 走审批闸门的那几个工具 ——
/// 审批停在了哪一步（<c>approvalStatus</c>）。
///
/// 两处都要用（兜底过滤器据此标 isError，最外层据此决定审计怎么记），
/// 所以抽成一份：各写一套的话，哪天字段名变了只会改一边。
/// </summary>
internal readonly record struct ToolResultShape(
    bool IsFailure,
    Guid? ApprovalId,
    string? ApprovalStatus,
    string? Message)
{
    /// <summary>在等人工审批 —— 不是出错，是流程停在了「等人点头」。</summary>
    public bool IsPendingApproval => ApprovalStatus == nameof(Guanfu.Domain.ApprovalStatus.Pending);

    /// <summary>被人驳回了。</summary>
    public bool IsRejected => ApprovalStatus == nameof(Guanfu.Domain.ApprovalStatus.Rejected);

    /// <summary>
    /// 读出结果的业务形状；不是「ok=false」的结果返回 null。
    ///
    /// 认不出来的文本也返回 null，不抛：以「{」开头、又带 "ok" 的一段文字不一定是 JSON
    /// （某个工具恰好返回了这样的正文），读不出来就不当业务失败，别把一次成功的调用变成报错。
    /// </summary>
    public static ToolResultShape? Read(CallToolResult? result)
    {
        if (result?.Content is not [TextContentBlock { Text: { } json }]
            || !json.StartsWith('{')
            || !json.Contains("\"ok\"", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object
                || !TryGet(root, "ok", out var ok)
                || ok.ValueKind != JsonValueKind.False)
            {
                return null;
            }

            Guid? approvalId = null;
            if (TryGet(root, "approvalId", out var approval)
                && approval.ValueKind == JsonValueKind.String
                && approval.TryGetGuid(out var id)
                && id != Guid.Empty)
            {
                // 没走到审批就失败的那几次也带着一个全零的审批号 —— 那不是审批。
                approvalId = id;
            }

            return new ToolResultShape(
                true,
                approvalId,
                Text(root, "approvalStatus"),
                Text(root, "message") ?? Text(root, "error"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement root, string name) =>
        TryGet(root, name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>
    /// 按观复的 JSON 设置读字段名（camelCase）；万一哪天换成 PascalCase 也还读得到。
    /// </summary>
    private static bool TryGet(JsonElement root, string name, out JsonElement value)
    {
        if (root.TryGetProperty(name, out value))
        {
            return true;
        }

        return root.TryGetProperty(char.ToUpperInvariant(name[0]) + name[1..], out value);
    }
}
