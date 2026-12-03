using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Guanfu.Application;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;

namespace Guanfu.Infrastructure;

public sealed class LocalPluginProcess : IPluginProcess
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private const int MaxOutputBytes = 1024 * 1024;
    private const int MaxErrorBytes = 64 * 1024;

    public async Task<PluginOutput> RunAsync(PluginPreview plugin, string request, CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = plugin.Command,
            WorkingDirectory = plugin.WorkingDirectory,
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

        foreach (var argument in plugin.Manifest.Arguments ?? [])
        {
            startInfo.ArgumentList.Add(argument);
        }

        ct.ThrowIfCancellationRequested();
        using var child = new Process { StartInfo = startInfo };
        try
        {
            if (!child.Start())
            {
                throw new GuanfuException("无法启动插件进程。");
            }
        }
        catch (Win32Exception ex)
        {
            throw new GuanfuException($"无法启动插件「{plugin.Manifest.Name}」。请检查命令和运行环境。{ex.Message}", ex);
        }

        using var deadline = new CancellationTokenSource(Timeout);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        using var stopChild = lifetime.Token.Register(() => TryKill(child));

        var output = CaptureAsync(child.StandardOutput.BaseStream, MaxOutputBytes, lifetime);
        var errors = CaptureAsync(child.StandardError.BaseStream, MaxErrorBytes, lifetime);
        var send = SendRequestAsync(child, request, lifetime);
        try
        {
            await Task.WhenAll(output, errors, send, child.WaitForExitAsync(lifetime.Token));
            if (child.ExitCode != 0)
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
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new GuanfuException($"插件执行超时（{Timeout.TotalSeconds:0} 秒）。");
        }
        catch (JsonException ex)
        {
            throw new GuanfuException("插件输出不是有效的结果 JSON。请将日志写到标准错误。", ex);
        }
        catch (IOException ex)
        {
            throw new GuanfuException("插件进程的输入或输出提前关闭。", ex);
        }
        finally
        {
            TryKill(child);
        }
    }

    private static async Task SendRequestAsync(Process child, string request, CancellationTokenSource lifetime)
    {
        try
        {
            await child.StandardInput.WriteLineAsync(request.AsMemory(), lifetime.Token);
            await child.StandardInput.FlushAsync(lifetime.Token);
            child.StandardInput.Close();
        }
        catch (IOException)
        {
            lifetime.Cancel();
            throw;
        }
    }

    private static async Task<byte[]> CaptureAsync(Stream stream, int limit, CancellationTokenSource lifetime)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(chunk, lifetime.Token)) > 0)
        {
            if (buffer.Length + count > limit)
            {
                lifetime.Cancel();
                throw new GuanfuException($"插件进程的单个输出流超过 {limit / 1024} KB。");
            }

            buffer.Write(chunk, 0, count);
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
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // 进程可能在检查后自行退出。
        }
    }
}
