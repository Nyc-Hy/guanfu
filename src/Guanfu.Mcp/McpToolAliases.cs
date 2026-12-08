namespace Guanfu.Mcp;

/// <summary>
/// 工具别名 → 原名。
///
/// <c>guanfu_doc_*</c> / <c>guanfu_db_*</c> 是 <c>doc_*</c> / <c>db_*</c> 的同义新名
/// （旧名一律保留 —— 老客户端不能断）。有些 MCP 客户端按前缀推断工具归属，
/// 猜 <c>guanfu_doc_upload</c> 猜不到就报 Unknown tool。
///
/// 别名**不是一件独立的工具**：开关、审计去重、凭证白名单一律跟着原名走。
/// 不这样的话「关掉 db_execute」之后 agent 还能从 <c>guanfu_db_execute</c> 绕进去，
/// 等于给每个工具配了一条后门。
/// </summary>
internal static class McpToolAliases
{
    private static readonly Dictionary<string, string> CanonicalNames = new(StringComparer.Ordinal)
    {
        // 文档
        ["guanfu_doc_parse"] = "doc_parse",
        ["guanfu_doc_upload"] = "doc_upload",
        ["guanfu_doc_get_outline"] = "doc_get_outline",
        ["guanfu_doc_get_text"] = "doc_get_text",
        ["guanfu_doc_get_revisions"] = "doc_get_revisions",
        ["guanfu_doc_list_struck"] = "doc_list_struck",
        ["guanfu_doc_search"] = "doc_search",
        ["guanfu_doc_list"] = "doc_list",
        ["guanfu_doc_list_formats"] = "doc_list_formats",
        ["guanfu_doc_deprecate"] = "doc_deprecate",
        ["guanfu_doc_restore"] = "doc_restore",

        // 数据库
        ["guanfu_db_query"] = "db_query",
        ["guanfu_db_execute"] = "db_execute",
        ["guanfu_db_list_connections"] = "db_list_connections",
        ["guanfu_db_list_rules"] = "db_list_rules",
        ["guanfu_db_test_connection"] = "db_test_connection",
        ["guanfu_db_schema"] = "db_schema"
    };

    /// <summary>别名 → 原名；不是别名就原样返回。</summary>
    public static string Canonical(string toolName) =>
        CanonicalNames.TryGetValue(toolName, out var canonical) ? canonical : toolName;

    public static bool IsAlias(string toolName) => CanonicalNames.ContainsKey(toolName);

    /// <summary>全部别名（测试拿它对账：每个别名都必须真的注册了、原名必须真的存在）。</summary>
    public static IReadOnlyCollection<string> All => CanonicalNames.Keys;
}
