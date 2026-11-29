using System.Text.Json;
using Guanfu.Application.Contracts;

namespace Guanfu.Tests;

/// <summary>
/// 「接入 agent」页给的配置片段得是**能直接用**的 —— 复制粘贴进客户端就能连上。
/// 单人形态（没发过凭证）不带钥匙；发过凭证就留出 <凭证> 的位置。
/// </summary>
public class McpConnectInfoTests
{
    private const string BaseUrl = "http://127.0.0.1:5177/";
    private const string Endpoint = "http://127.0.0.1:5177/mcp";
    private const string Placeholder = "<凭证>";

    [Theory]
    [InlineData("cursor")]
    [InlineData("http")]
    [InlineData("zcode")]
    public void JSON类客户端的片段是合法JSON且指向mcp端点(string client)
    {
        var snippet = McpConnectInfo.ForClient(client, BaseUrl);

        Assert.Equal(client, snippet.Client);
        Assert.False(string.IsNullOrWhiteSpace(snippet.Where));

        var server = Server(snippet);

        Assert.Equal(Endpoint, server.GetProperty("url").GetString());

        // Cursor 的写法只给 url（它自己按 url 认传输方式）；其余两家的字段是严格的，要带 type
        if (client != "cursor")
        {
            Assert.Equal("http", server.GetProperty("type").GetString());
        }
    }

    [Theory]
    [InlineData("cursor")]
    [InlineData("http")]
    [InlineData("zcode")]
    public void 单人形态的片段不带钥匙(string client)
    {
        var server = Server(McpConnectInfo.ForClient(client, BaseUrl));

        Assert.False(server.TryGetProperty("headers", out _));
    }

    [Theory]
    [InlineData("cursor")]
    [InlineData("http")]
    [InlineData("zcode")]
    public void 发过凭证的片段留出凭证位_且不转义成人读不出的样子(string client)
    {
        var snippet = McpConnectInfo.ForClient(client, BaseUrl, Placeholder);

        var server = Server(snippet);

        Assert.Equal(Placeholder, server.GetProperty("headers").GetProperty("X-Guanfu-Token").GetString());

        // 默认编码器会把 <凭证> 转成 "\u003C\u51ED\u8BC1\u006E" —— 合法，但没人认得出那是要填的位
        Assert.Contains("\"" + Placeholder + "\"", snippet.Text);
        Assert.DoesNotContain("\\u", snippet.Text);
    }

    [Fact]
    public void ClaudeCode用自己的命令行登记()
    {
        var bare = McpConnectInfo.ForClient("claude-code", BaseUrl);
        Assert.Equal("claude mcp add --transport http guanfu " + Endpoint, bare.Text);
        Assert.Contains("终端", bare.Where);

        var keyed = McpConnectInfo.ForClient("claude-code", BaseUrl, Placeholder);
        Assert.Equal(
            "claude mcp add --transport http guanfu " + Endpoint + " --header \"X-Guanfu-Token: " + Placeholder + "\"",
            keyed.Text);
    }

    [Fact]
    public void Codex写TOML_有凭证时从环境变量取()
    {
        var bare = McpConnectInfo.ForClient("codex", BaseUrl);
        Assert.Equal("[mcp_servers.guanfu]\nurl = \"" + Endpoint + "\"", bare.Text);
        Assert.Contains(".codex/config.toml", bare.Where);

        var keyed = McpConnectInfo.ForClient("codex", BaseUrl, Placeholder);
        Assert.Contains("bearer_token_env_var = \"GUANFU_TOKEN\"", keyed.Text);

        // 钥匙不落进文件
        Assert.DoesNotContain(Placeholder, keyed.Text);
    }

    [Fact]
    public void 不认识的客户端退回通用写法()
    {
        var snippet = McpConnectInfo.ForClient("nope", BaseUrl);

        Assert.Equal("http", snippet.Client);
        Assert.Equal(McpConnectInfo.HttpConfig(BaseUrl), snippet.Text);
    }

    [Fact]
    public void 清单里每个客户端都有自己的片段和名字()
    {
        Assert.True(McpConnectInfo.Clients.Count >= 4);

        foreach (var (key, label) in McpConnectInfo.Clients)
        {
            var snippet = McpConnectInfo.ForClient(key, BaseUrl);

            Assert.Equal(key, snippet.Client);
            Assert.False(string.IsNullOrWhiteSpace(label));
            Assert.Contains(Endpoint, snippet.Text);
        }

        Assert.Equal(McpConnectInfo.Clients.Count, McpConnectInfo.Clients.Select(c => c.Key).Distinct().Count());
    }

    [Fact]
    public void 地址带不带尾斜杠都指向同一个端点()
    {
        Assert.Equal(
            McpConnectInfo.HttpConfig("http://127.0.0.1:5177"),
            McpConnectInfo.HttpConfig("http://127.0.0.1:5177/"));
    }

    private static JsonElement Server(ConnectSnippet snippet)
    {
        var json = JsonSerializer.Deserialize<JsonElement>(snippet.Text);

        return json.TryGetProperty("mcpServers", out var servers)
            ? servers.GetProperty("guanfu")
            : json.GetProperty("mcp").GetProperty("servers").GetProperty("guanfu");
    }
}
