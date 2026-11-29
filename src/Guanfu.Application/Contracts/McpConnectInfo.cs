namespace Guanfu.Application.Contracts;

/// <summary>一份接入配置：贴到哪里、贴什么。</summary>
public sealed record ConnectSnippet(string Client, string Where, string Text);

/// <summary>
/// 接入 agent 的配置片段 —— 「接入 agent」页按它给配置，复制粘贴进客户端就能连上。
///
/// 放在 .cs 而不是 .razor 里：Razor 的代码块解析器不吃 C# 原始字符串字面量。
/// </summary>
public static class McpConnectInfo
{
    /// <summary>认哪些客户端（键 → 界面上的名字）。顺序就是推荐顺序。</summary>
    public static readonly IReadOnlyList<(string Key, string Label)> Clients =
    [
        ("claude-code", "Claude Code"),
        ("codex", "Codex"),
        ("cursor", "Cursor"),
        ("zcode", "ZCode"),
        ("http", "其它支持 HTTP 的客户端")
    ];

    /// <summary>
    /// 按客户端给一份能直接用的配置。
    ///
    /// <paramref name="token"/> 留空就是单人形态：观复只监听本机，agent 不需要凭证。
    /// </summary>
    public static ConnectSnippet ForClient(string? client, string baseUrl, string? token = null)
    {
        var kind = string.IsNullOrWhiteSpace(client) ? "http" : client.Trim().ToLowerInvariant();

        switch (kind)
        {
            case "claude-code":
            {
                // Claude Code 自己的命令行能直接登记 HTTP 服务器，不用手改 JSON
                var header = string.IsNullOrWhiteSpace(token)
                    ? string.Empty
                    : $" --header \"X-Guanfu-Token: {token}\"";

                return new ConnectSnippet(
                    kind,
                    "在终端里执行（加 --scope project 就只对当前这个仓库生效）",
                    $"claude mcp add --transport http guanfu {Endpoint(baseUrl)}{header}");
            }

            case "codex":
            {
                // Codex 读 TOML；要凭证时从环境变量取，不把钥匙写进文件
                var bearer = string.IsNullOrWhiteSpace(token)
                    ? string.Empty
                    : "\nbearer_token_env_var = \"GUANFU_TOKEN\"";

                return new ConnectSnippet(
                    kind,
                    "写进 ~/.codex/config.toml",
                    $"[mcp_servers.guanfu]\nurl = \"{Endpoint(baseUrl)}\"{bearer}");
            }

            case "cursor":
                return new ConnectSnippet(
                    kind,
                    "合并进项目里的 .cursor/mcp.json",
                    $$"""
                    {
                      "mcpServers": {
                        "guanfu": {
                          "url": "{{Endpoint(baseUrl)}}"{{HeaderLine(token, "      ")}}
                        }
                      }
                    }
                    """);

            case "zcode":
                // ZCode 的字段是严格的：多一个键、类型写错，整条服务器都会被丢掉
                return new ConnectSnippet(
                    kind,
                    "写进 ~/.zcode/cli/config.json（所有项目都用）或项目里的 .zcode/config.json（只这个项目用），然后重开会话",
                    $$"""
                    {
                      "mcp": {
                        "servers": {
                          "guanfu": {
                            "type": "http",
                            "url": "{{Endpoint(baseUrl)}}"{{HeaderLine(token, "        ")}}
                          }
                        }
                      }
                    }
                    """);

            default:
                return new ConnectSnippet("http", "通用 MCP 客户端的 JSON 配置", HttpConfig(baseUrl, token));
        }
    }

    /// <summary>HTTP 客户端配置（通用的 mcpServers 写法）。</summary>
    public static string HttpConfig(string baseUrl, string? token = null)
    {
        return $$"""
        {
          "mcpServers": {
            "guanfu": {
              "type": "http",
              "url": "{{Endpoint(baseUrl)}}"{{HeaderLine(token, "      ")}}
            }
          }
        }
        """;
    }

    private static string Endpoint(string baseUrl) => baseUrl.TrimEnd('/') + "/mcp";

    /// <summary>
    /// 紧跟在 <c>"url": "…"</c> 后面的那一段：没有凭证就什么都不加；
    /// 有凭证就补一个逗号、换行，再写 headers。
    /// </summary>
    private static string HeaderLine(string? token, string indent)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return string.Empty;
        }

        return $",\n{indent}\"headers\": {{ \"X-Guanfu-Token\": {Json(token)} }}";
    }

    // 默认的编码器会把非 ASCII 与尖括号都转成 \uXXXX —— 合法，但 <凭证> 变成
    // "\u003C\u51ED\u8BC1\u006E" 之后没人认得出那是要填的位。这里写的是配置文件，不是 HTML。
    private static readonly System.Text.Json.JsonSerializerOptions RelaxedJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string Json(string value) =>
        System.Text.Json.JsonSerializer.Serialize(value, RelaxedJson);
}
