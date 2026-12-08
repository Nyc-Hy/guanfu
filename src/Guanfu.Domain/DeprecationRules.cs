namespace Guanfu.Domain;

/// <summary>
/// 「收起来」（废弃）的口径，产物与文档共用这一份。
///
/// 废弃**不是删除**：正文、原件、版本历史都留着，随时能恢复 —— 只是列表、搜索、
/// 上下文包、评审包、打包候选这些默认的读法不再带它。传错了的产物、过期的需求文档
/// 不该再被当成「现在有效的东西」端出来，但删掉就找不回了，所以是收起来。
/// </summary>
public static class DeprecationRules
{
    /// <summary>废弃原因最多写多少字 —— 它是给人看的一句话，不是文档。</summary>
    public const int ReasonMaxLength = 500;

    /// <summary>原因去空白；空的就是没写。超长的拒掉并说清上限。</summary>
    public static string? NormalizeReason(string? reason)
    {
        var trimmed = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();

        if (trimmed is { Length: > ReasonMaxLength })
        {
            throw new GuanfuException(
                $"废弃原因最多 {ReasonMaxLength} 个字，收到 {trimmed.Length} 个 —— 挑要紧的写。");
        }

        return trimmed;
    }
}
