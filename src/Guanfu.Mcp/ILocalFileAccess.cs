namespace Guanfu.Mcp;

/// <summary>打开的本地文件：内容流，或者读不到的原因。</summary>
public sealed record LocalFileRead(Stream? Stream, long Length, string? Error)
{
    public static LocalFileRead Failed(string error) => new(null, 0, error);
}

/// <summary>
/// 按本地路径收文件 —— 只在调用方与观复跑在同一台机器上时可用。
///
/// 单人形态就是这样：agent 在本机干活，观复也在本机。它把自己写出来的报告、
/// 脚本按路径交给观复，内容不必塞进工具参数 —— 一个几 MB 的文件转成 Base64
/// 再经过模型，又贵又容易截断。
///
/// 远程调用（另一台机器上的 agent）拿不到这条路：服务端去读「调用方给的路径」，
/// 读到的是**服务器上的**文件 —— 那是一扇任意文件读取的门。
/// 「是不是本机直连」由宿主（Guanfu.Web）判断，工具层只问不猜。
/// </summary>
public interface ILocalFileAccess
{
    /// <summary>这次调用是不是从运行观复的那台机器直接发出来的。</summary>
    bool IsLocalCaller { get; }

    /// <summary>
    /// 打开一个本地文件。<paramref name="path"/> 必须是绝对路径 ——
    /// 相对路径会按服务端的工作目录解析，那是另一个地方。
    /// </summary>
    Task<LocalFileRead> OpenAsync(string path, CancellationToken cancellationToken = default);
}
