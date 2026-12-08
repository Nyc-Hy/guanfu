using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;

namespace Guanfu.Mcp;

/// <summary>
/// 对外列出的每个工具都多一个公共参数 <c>sessionId</c>。
///
/// 参数本身不进工具方法：中央过滤器把它读出来放进 <see cref="McpCallContext"/>，
/// 会话解析从那儿拿 —— 所以不用给七十多个工具一个个加签名。
/// 但清单里必须声明它，客户端（和 agent）才知道有这个参数可传。
/// 工具自己就带 <c>sessionId</c> 的不覆盖。
/// </summary>
internal static class SessionAwareTool
{
    /// <summary>
    /// 同一份工具声明只改写一次（清单每次都列；SDK 给的是同一批单例）。
    /// 以原对象为键：工具真换了声明，自然就是另一个键。
    /// </summary>
    private static readonly ConcurrentDictionary<Tool, Tool> Declared = new();

    private const string Parameter =
        """
        {"type":"string","description":"可选。会话 id：guanfu_bind_session 返回的 session.id。没有会话头的客户端（新版 MCP 协议，如 Claude Code）每次调用都带上它，等同于会话头 —— 可省略 projectId、沿用会话级写授权、调用按会话归属。"}
        """;

    internal static Tool Declare(Tool tool) => Declared.GetOrAdd(tool, WithSessionParameter);

    internal static Tool WithSessionParameter(Tool tool)
    {
        if (tool.InputSchema.ValueKind != JsonValueKind.Object ||
            JsonNode.Parse(tool.InputSchema.GetRawText()) is not JsonObject schema)
        {
            return tool;
        }

        if (schema["properties"] is not JsonObject properties)
        {
            properties = [];
            schema["properties"] = properties;
        }

        if (properties.ContainsKey("sessionId"))
        {
            return tool;
        }

        properties["sessionId"] = JsonNode.Parse(Parameter);

        return new Tool
        {
            Name = tool.Name,
            Title = tool.Title,
            Description = tool.Description,
            InputSchema = JsonSerializer.SerializeToElement(schema),
            OutputSchema = tool.OutputSchema,
            Annotations = tool.Annotations,
            Icons = tool.Icons,
            Meta = tool.Meta
        };
    }
}
