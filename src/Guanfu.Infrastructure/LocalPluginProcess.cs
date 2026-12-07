using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Guanfu.Application;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;
using Microsoft.Win32.SafeHandles;

namespace Guanfu.Infrastructure;

public sealed class LocalPluginProcess(string executable, string assemblyPath) : IPluginProcess
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private const int MaxOutputBytes = 1024 * 1024;
    private const int MaxErrorBytes = 64 * 1024;

    public async Task<PluginOutput> RunAsync(PluginPreview plugin, string request, CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        // 插件是用户认可的本机程序。启动时只传常规运行环境，避免顺带传入服务的配置和密钥。
        startInfo.Environment.Clear();
        foreach (var key in new[] { "PATH", "SystemRoot", "WINDIR", "HOME", "USERPROFILE", "TEMP", "TMP",
                     "TMPDIR", "LANG", "LC_ALL", "LOCALAPPDATA", "APPDATA", "DOTNET_ROOT" })
        {
            if (Environment.GetEnvironmentVariable(key) is { } value)
            {
                startInfo.Environment[key] = value;
            }
        }

        // 观复写给插件的是 UTF-8 字节、读回来也按 UTF-8 解。
        // Windows 上的 Python 默认按控制台代码页（中文 Windows 是 GBK）读写三条流：
        // 读 stdin 时中文变乱码、往 stdout 写结果时编码对不上，JSON 直接解析失败。
        // 这里把 Python 的三条流钉成 UTF-8 —— 非 Python 插件不受影响；
        // 插件自己再起的子进程拿不到这两个变量，得由插件自己带上（见 docs/PROJECT_PLUGINS.md）。
        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        startInfo.Environment["PYTHONUTF8"] = "1";

        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            startInfo.ArgumentList.Add(assemblyPath);
        }

        startInfo.ArgumentList.Add(PluginProcessHost.Switch);
        startInfo.ArgumentList.Add(plugin.WorkingDirectory);
        startInfo.ArgumentList.Add(plugin.Command);
        foreach (var argument in plugin.Manifest.Arguments ?? [])
        {
            startInfo.ArgumentList.Add(argument);
        }

        ct.ThrowIfCancellationRequested();
        using var child = new Process { StartInfo = startInfo };
        SafeFileHandle? job = null;
        try
        {
            if (!child.Start())
            {
                throw new GuanfuException("无法启动插件进程。");
            }

            if (OperatingSystem.IsWindows())
            {
                job = WindowsPluginProcess.CreateJob(child.SafeHandle);
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            TryKill(child);
            throw new GuanfuException($"无法启动插件「{plugin.Manifest.Name}」。请检查命令和运行环境。{ex.Message}", ex);
        }

        var stopped = 0;
        void StopChild()
        {
            if (Interlocked.Exchange(ref stopped, 1) != 0)
            {
                return;
            }

            if (job is not null)
            {
                job.Dispose();
            }
            else if (kill(-child.Id, 9) != 0)
            {
                // 尚未握手的宿主可能还未建立进程组，这时插件还没有收到启动信号。
                TryKill(child);
            }
        }

        using var deadline = new CancellationTokenSource(Timeout);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        using var stopChild = lifetime.Token.Register(StopChild);

        GuanfuException? pipeFailure = null;
        GuanfuException FailPipe(GuanfuException error)
        {
            // 关停进程会打断其它管道，先保留触发关停的错误。
            if (Interlocked.CompareExchange(ref pipeFailure, error, null) is null)
            {
                lifetime.Cancel();
            }

            return error;
        }

        using var stdout = child.StandardOutput.BaseStream;
        using var stderr = child.StandardError.BaseStream;
        var stdin = child.StandardInput.BaseStream;
        try
        {
            var exit = WaitForExitAsync();
            var errors = CaptureAsync(stderr, "标准错误", MaxErrorBytes, lifetime.Token, FailPipe);
            var output = ExchangeAsync();
            await Task.WhenAll(output, errors, exit);
            if (child.ExitCode != 0 || output.Result is null)
            {
                var detail = Encoding.UTF8.GetString(errors.Result).Trim();
                throw new GuanfuException($"插件进程退出，退出码 {child.ExitCode}。{detail[..Math.Min(detail.Length, 500)]}");
            }

            var bytes = output.Result;
            var start = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
            using var json = JsonDocument.Parse(bytes.AsMemory(start));
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty("ok", out var ok) ||
                ok.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw new GuanfuException("插件须在标准输出返回含布尔值 ok 的 JSON 对象。");
            }

            return json.RootElement.Deserialize<PluginOutput>(GuanfuJson.Options)!;
        }
        catch when (pipeFailure is not null)
        {
            ExceptionDispatchInfo.Throw(pipeFailure);
            throw;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new GuanfuException($"插件执行超时（{Timeout.TotalSeconds:0} 秒）。");
        }
        catch (JsonException ex)
        {
            throw new GuanfuException("插件输出不是有效的结果 JSON。请将日志写到标准错误。", ex);
        }
        finally
        {
            StopChild();
            try { stdin.Dispose(); }
            catch (IOException) { /* 前面的写入路径已报告断管，收尾时的刷新不覆盖结果。 */ }
        }

        async Task WaitForExitAsync()
        {
            try { await child.WaitForExitAsync(lifetime.Token); }
            finally { StopChild(); }
        }

        async Task<byte[]?> ExchangeAsync()
        {
            var ready = new byte[1];
            try
            {
                if (await stdout.ReadAsync(ready, lifetime.Token) == 0 || ready[0] != PluginProcessHost.Ready)
                {
                    return null;
                }
            }
            catch (IOException ex)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                throw FailPipe(new GuanfuException($"读取插件启动信号失败。{ex.Message}", ex));
            }

            var output = CaptureAsync(stdout, "标准输出", MaxOutputBytes, lifetime.Token, FailPipe);
            var send = SendRequestAsync(stdin, request, lifetime.Token, FailPipe);
            await Task.WhenAll(output, send);
            return output.Result;
        }
    }

    private static async Task SendRequestAsync(Stream input, string request, CancellationToken ct,
        Func<GuanfuException, GuanfuException> failPipe)
    {
        try
        {
            var bytes = new byte[Encoding.UTF8.GetByteCount(request) + 2];
            bytes[0] = PluginProcessHost.Start;
            Encoding.UTF8.GetBytes(request, bytes.AsSpan(1));
            bytes[^1] = (byte)'\n';
            await input.WriteAsync(bytes, ct);
            await input.FlushAsync(ct);
            input.Close();
        }
        catch (IOException ex)
        {
            ct.ThrowIfCancellationRequested();
            throw failPipe(new GuanfuException($"写入插件标准输入失败。{ex.Message}", ex));
        }
    }

    private static async Task<byte[]> CaptureAsync(Stream stream, string streamName, int limit, CancellationToken ct,
        Func<GuanfuException, GuanfuException> failPipe)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        try
        {
            int count;
            while ((count = await stream.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + count > limit)
                {
                    throw failPipe(new GuanfuException($"插件进程的{streamName}超过 {limit / 1024} KB。"));
                }

                buffer.Write(chunk, 0, count);
            }
        }
        catch (IOException ex)
        {
            ct.ThrowIfCancellationRequested();
            throw failPipe(new GuanfuException($"读取插件{streamName}失败。{ex.Message}", ex));
        }

        return buffer.ToArray();
    }

    private static void TryKill(Process child)
    {
        try
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException)
        {
            // 进程可能已经退出，或部分子进程无法结束。清理异常不能覆盖执行结果。
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int process, int signal);
}
