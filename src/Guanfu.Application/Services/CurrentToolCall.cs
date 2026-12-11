namespace Guanfu.Application.Services;

/// <summary>
/// 当前这次调用是哪个 MCP 工具发出来的（环境值）。不是 MCP 调用 —— 界面、REST、定时任务 —— 时为空。
///
/// 应用层用它记「读取记录」：agent 走工具读记忆时才记，人翻界面不记。
/// 身份是环境值而不是某个服务的私有字段（与成员作用域同一个道理）：Blazor 与工具都会另开 scope，
/// 写在 scope 的服务实例上，新 scope 里就看不到。
/// </summary>
public interface ICurrentToolCall
{
    string? ToolName { get; }
}

/// <summary>宿主（MCP 的中央过滤器）在每次调用的最外面写上、调用结束清掉。</summary>
public sealed class CurrentToolCall : ICurrentToolCall
{
    private static readonly AsyncLocal<string?> Current = new();

    public string? ToolName => Current.Value;

    public static void Set(string? toolName) => Current.Value = toolName;
}
