using Guanfu.Mcp;

namespace Guanfu.Web;

/// <summary>
/// 按本地路径收文件的宿主实现：只认从本机直接发出来的调用。
///
/// 「本机直连」与单人形态免凭证用的是同一个判定（<see cref="HumanTokenAccessor.IsDirectLoopbackRequest"/>）：
/// 转发前后是同一个回环地址。带上凭证的远程 agent 也拿不到这条路。
/// </summary>
public sealed class LocalFileAccess(IHttpContextAccessor http, HumanTokenAccessor tokens) : ILocalFileAccess
{
    /// <summary>
    /// 单个文件的上限，与 HTTP 上传一致（Kestrel 默认的请求体上限）。
    /// 本地读没有请求体可挡，得自己拦 —— 否则一个几 GB 的文件能把数据目录撑满。
    /// </summary>
    public const long MaxFileBytes = 30_000_000;

    public bool IsLocalCaller =>
        http.HttpContext is { } context && tokens.IsDirectLoopbackRequest(context);

    public Task<LocalFileRead> OpenAsync(string path, CancellationToken cancellationToken = default)
    {
        if (!IsLocalCaller)
        {
            // 说清楚是哪一种不行，agent 才知道该换路（把内容放进参数）而不是换个路径再试
            return Task.FromResult(LocalFileRead.Failed(
                "按本地路径收文件只在本机可用：这次调用不是从运行观复的那台机器直接发出来的。" +
                "把文件内容放进 content / contentBase64。"));
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return Task.FromResult(LocalFileRead.Failed("路径是空的。"));
        }

        if (!Path.IsPathFullyQualified(path))
        {
            return Task.FromResult(LocalFileRead.Failed(
                $"要给绝对路径，收到的是「{path}」—— 相对路径会按服务端的工作目录解析，那是另一个地方。"));
        }

        try
        {
            var info = new FileInfo(path);

            if (!info.Exists)
            {
                return Task.FromResult(LocalFileRead.Failed($"文件不存在：{path}"));
            }

            if (info.Length > MaxFileBytes)
            {
                return Task.FromResult(LocalFileRead.Failed(
                    $"文件太大了（{info.Length / 1024 / 1024} MB，上限 {MaxFileBytes / 1000 / 1000} MB）：{path}"));
            }

            // FileShare.ReadWrite：agent 刚写完的日志类文件可能还开着，读不该因为写入方没关而失败
            var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, useAsync: true);

            return Task.FromResult(new LocalFileRead(stream, info.Length, Error: null));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return Task.FromResult(LocalFileRead.Failed($"打不开文件（{path}）：{ex.Message}"));
        }
    }
}
