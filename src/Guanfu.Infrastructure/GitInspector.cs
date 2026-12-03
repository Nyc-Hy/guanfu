using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Guanfu.Application.Services;
using Guanfu.Domain;

namespace Guanfu.Infrastructure;

/// <summary>
/// 只读 Git 检视，走本地 git CLI。
/// 刻意不提供任何写操作 —— 观复不碰代码，写代码是 agent 用自己的工具干的事。
/// </summary>
public sealed class GitInspector : IGitInspector
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 同一仓库的快照缓存多久。任务详情页每 15 秒刷一次，每个打开的页签、
    /// 每次 agent 取上下文都要分支和 HEAD —— 不缓存的话就是每个页签每 15 秒
    /// 起一个 git 进程扫整棵工作区。30 秒的滞后对「现在在哪个分支」够用。
    /// </summary>
    internal static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromSeconds(30);

    private readonly long _cacheTtlMilliseconds;

    private readonly ConcurrentDictionary<string, (long Tick, GitState State)> _cache;

    public GitInspector()
        : this(DefaultCacheTtl)
    {
    }

    internal GitInspector(TimeSpan cacheTtl)
    {
        _cacheTtlMilliseconds = (long)cacheTtl.TotalMilliseconds;

        // Windows 上同一个目录大小写不同也是同一个仓库
        _cache = new ConcurrentDictionary<string, (long Tick, GitState State)>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    }

    public async Task<GitState> InspectAsync(string repoPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
        {
            return new GitState(null, null, false, 0, $"仓库路径不存在: {repoPath}");
        }

        var key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoPath));

        if (_cache.TryGetValue(key, out var cached) &&
            Environment.TickCount64 - cached.Tick < _cacheTtlMilliseconds)
        {
            return cached.State;
        }

        try
        {
            var state = await ReadStatusAsync(repoPath, cancellationToken).ConfigureAwait(false);

            // 读不到不缓存：目录刚建好、git 刚装上的那种窗口期，别把错误态钉住 30 秒。
            if (state.Error is null)
            {
                _cache[key] = (Environment.TickCount64, state);
            }

            return state;
        }
        catch (OperationCanceledException)
        {
            // 调用方不想要了：原样抛，别报成「读不到」
            throw;
        }
        catch (Exception ex)
        {
            return new GitState(null, null, false, 0, ex.Message);
        }
    }

    public async Task<string?> GetCurrentBranchAsync(string repoPath, CancellationToken cancellationToken = default)
    {
        // 读完整引用再剥前缀，避免同名 tag 影响分支名，也支持尚无提交的新仓库。
        try
        {
            // 裸仓库也有符号 HEAD，但它没有检出的工作树。
            var workTree = await GitProcessRunner.RunAsync("git", ["rev-parse", "--is-inside-work-tree"],
                repoPath, CommandTimeout, cancellationToken).ConfigureAwait(false);
            if (workTree.ExitCode != 0 || workTree.Stdout.TrimEnd() != "true")
            {
                throw new GuanfuException($"项目目录「{repoPath}」不是可用的 Git 工作树。");
            }

            var result = await GitProcessRunner.RunAsync("git", ["symbolic-ref", "--quiet", "HEAD"],
                repoPath, CommandTimeout, cancellationToken).ConfigureAwait(false);
            if (result.ExitCode == 1) return null;
            const string prefix = "refs/heads/";
            var reference = result.Stdout.TrimEnd();
            if (result.ExitCode == 0 && reference.StartsWith(prefix, StringComparison.Ordinal))
                return reference[prefix.Length..];

            throw new GuanfuException($"无法读取本地仓库「{repoPath}」的分支。{result.Stderr.Trim()}");
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or TimeoutException)
        {
            throw new GuanfuException($"无法读取本地仓库「{repoPath}」的分支。{ex.Message}", ex);
        }
    }

    public async Task<string?> GetHeadShaAsync(string repoPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
        {
            return null;
        }

        try
        {
            var result = await GitProcessRunner.RunAsync(
                "git",
                ["rev-parse", "HEAD"],
                repoPath,
                CommandTimeout,
                cancellationToken).ConfigureAwait(false);

            if (result.ExitCode != 0)
            {
                return null;
            }

            var sha = result.Stdout.Trim();
            return string.IsNullOrWhiteSpace(sha) ? null : sha;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// 一次 <c>git status --porcelain=v2 --branch</c> 拿全：分支、HEAD、变更文件。
    ///
    /// 以前要开三个 git 进程（rev-parse --abbrev-ref HEAD、rev-parse HEAD、status --porcelain），
    /// 合成一次之后既省了两次进程启动，也只留一处「读输出」的超时逻辑。
    /// </summary>
    private static async Task<GitState> ReadStatusAsync(string repoPath, CancellationToken cancellationToken)
    {
        var result = await GitProcessRunner.RunAsync(
            "git",
            ["-c", "core.quotePath=false", "status", "--porcelain=v2", "--branch"],
            repoPath,
            CommandTimeout,
            cancellationToken).ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"git status 失败 ({result.ExitCode}): {result.Stderr.Trim()}");
        }

        var (branch, head, paths) = ParseStatusV2(result.Stdout);

        // 仓库还没有任何提交时读不到 HEAD —— 按读不到处理。
        if (head == "(initial)")
        {
            throw new InvalidOperationException("git 仓库还没有任何提交，读不到 HEAD。");
        }

        return new GitState(branch, head, paths.Count > 0, paths.Count, null)
        {
            ChangedFilePaths = paths
        };
    }

    /// <summary>
    /// 解析 <c>git status --porcelain=v2 --branch</c> 的输出。
    ///
    /// 头部：<c># branch.oid &lt;sha&gt;|(initial)</c>、<c># branch.head &lt;branch&gt;|(detached)</c>。
    /// 正文：每行一个变更条目，路径在固定数量的字段之后。
    /// </summary>
    internal static (string? Branch, string? Head, IReadOnlyList<string> Paths) ParseStatusV2(string output)
    {
        string? branch = null;
        string? head = null;
        var paths = new List<string>();

        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            if (line[0] == '#')
            {
                if (line.StartsWith("# branch.oid ", StringComparison.Ordinal))
                {
                    head = line["# branch.oid ".Length..].Trim();
                }
                else if (line.StartsWith("# branch.head ", StringComparison.Ordinal))
                {
                    branch = line["# branch.head ".Length..].Trim();
                }

                continue;
            }

            var path = ParseStatusV2Path(line);
            if (!string.IsNullOrEmpty(path))
            {
                paths.Add(path);
            }
        }

        // 游离 HEAD：`git rev-parse --abbrev-ref HEAD` 给的是 "HEAD"，
        // v2 给的是 "(detached)" —— 对齐成 "HEAD"，调用方只有一个比较对象。
        if (branch == "(detached)")
        {
            branch = "HEAD";
        }

        return (branch, head, paths);
    }

    /// <summary>从 porcelain=v2 的一行里取文件路径。</summary>
    internal static string ParseStatusV2Path(string line)
    {
        if (line.Length < 2)
        {
            return string.Empty;
        }

        switch (line[0])
        {
            case '1':
                // 1 <XY> <sub> <mH> <mI> <mW> <hH> <hI> <path> —— 8 个固定字段，路径是余下的部分
                return DecodeGitPath(SkipFields(line, 8));

            case '2':
                // 2 <XY> <sub> <mH> <mI> <mW> <hH> <hI> <Xscore> <path><TAB><原路径>
                var renamed = SkipFields(line, 9);
                var tab = renamed.IndexOf('\t');
                if (tab >= 0)
                {
                    renamed = renamed[..tab];
                }

                return DecodeGitPath(renamed);

            case 'u':
                // u <XY> <sub> <m1> <m2> <m3> <mW> <h1> <h2> <h3> <path>
                return DecodeGitPath(SkipFields(line, 10));

            case '?':
            case '!':
                // ? <path>（未跟踪）、! <path>（被忽略）
                var rest = line[1..];
                if (rest.StartsWith(" ", StringComparison.Ordinal))
                {
                    rest = rest[1..];
                }

                return DecodeGitPath(rest);

            default:
                return string.Empty;
        }
    }

    /// <summary>
    /// 解 git 的 C 风格引号路径。
    ///
    /// git 在路径含特殊字符（引号、控制符）时会把整段用双引号包起来，
    /// 里面是 C 转义：<c>\"</c> 是引号本身，<c>\346\226\207</c> 是 UTF-8 的三个字节。
    /// </summary>
    internal static string DecodeGitPath(string path)
    {
        if (path.Length < 2 || path[0] != '"' || path[^1] != '"')
        {
            return path;
        }

        var inner = path[1..^1];
        var bytes = new List<byte>(inner.Length);

        for (var i = 0; i < inner.Length; i++)
        {
            var c = inner[i];
            if (c != '\\')
            {
                if (c < 128)
                {
                    bytes.Add((byte)c);
                }
                else
                {
                    bytes.AddRange(Encoding.UTF8.GetBytes(c.ToString()));
                }

                continue;
            }

            if (i + 1 >= inner.Length)
            {
                break;  // 结尾的孤立反斜杠，丢掉
            }

            var escape = inner[++i];
            switch (escape)
            {
                case 'a': bytes.Add(0x07); break;
                case 'b': bytes.Add(0x08); break;
                case 't': bytes.Add((byte)'\t'); break;
                case 'n': bytes.Add((byte)'\n'); break;
                case 'v': bytes.Add(0x0B); break;
                case 'f': bytes.Add(0x0C); break;
                case 'r': bytes.Add((byte)'\r'); break;
                case '"': bytes.Add((byte)'"'); break;
                case '\\': bytes.Add((byte)'\\'); break;
                default:
                    if (escape is >= '0' and <= '7')
                    {
                        // 八进制转义，最多三位（\346 是一个 UTF-8 字节）
                        var value = 0;
                        var digits = 0;
                        while (digits < 3 && i < inner.Length && inner[i] is >= '0' and <= '7')
                        {
                            value = value * 8 + (inner[i] - '0');
                            i++;
                            digits++;
                        }

                        i--;  // for 循环还会再 i++
                        bytes.Add((byte)value);
                    }
                    else
                    {
                        // 不认识的转义：原样留着
                        bytes.Add((byte)'\\');
                        bytes.Add((byte)escape);
                    }

                    break;
            }
        }

        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    /// <summary>跳过前 n 个空格分隔的字段，返回余下的部分（路径）。</summary>
    private static string SkipFields(string line, int fields)
    {
        var index = 0;
        for (var i = 0; i < fields; i++)
        {
            while (index < line.Length && line[index] == ' ')
            {
                index++;
            }

            while (index < line.Length && line[index] != ' ')
            {
                index++;
            }
        }

        while (index < line.Length && line[index] == ' ')
        {
            index++;
        }

        return index >= line.Length ? string.Empty : line[index..];
    }
}

/// <summary>外部进程的退出码与输出。</summary>
internal sealed record GitProcessResult(int ExitCode, string Stdout, string Stderr);

/// <summary>
/// 跑外部进程（git）并取回输出。
///
/// 两条不能破的规矩：
/// - 不走 shell：参数用 ArgumentList 逐个传，绝不拼字符串；
/// - 超时是真超时：两个输出流并发读 + 到点杀整棵进程树。
///   老写法把 <c>WaitForExit(10s)</c> 放在两次同步 <c>ReadToEnd</c> 之后，那个超时根本轮不到，
///   git 一挂住（凭证提示 / 坏索引 / 网络盘）就把请求线程永久占住；
///   顺序同步读两个流还会互等死锁（git 写满 stderr 管道缓冲、而 stdout 又没关闭）。
/// - 所有 await 都 ConfigureAwait(false)：调用方里有 Blazor 的渲染线程，
///   续体若回贴 SynchronizationContext 会互锁。
/// </summary>
internal static class GitProcessRunner
{
    internal static async Task<GitProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> args,
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // git 输出的是 UTF-8（路径、分支名）。不显式指定的话 .NET 会按控制台代码页解码，
            // 中文 Windows 上就是 GBK —— 「文档.md」读回来成了「鏂囨。.md」。
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        // 始终读取指定工作目录所属仓库，即使服务由另一个仓库的 Git 钩子启动。
        startInfo.Environment.Remove("GIT_DIR");
        startInfo.Environment.Remove("GIT_WORK_TREE");
        startInfo.Environment.Remove("GIT_COMMON_DIR");

        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = Process.Start(startInfo)
                           ?? throw new InvalidOperationException($"无法启动 {fileName} 进程。");

        // 两个流必须**并发**读：顺序同步读会互等死锁
        // （git 往 stderr 写满管道缓冲、而 stdout 还没关闭时，父子互等）。
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timer.CancelAfter(timeout);

        try
        {
            await process.WaitForExitAsync(timer.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 超时或调用方取消：都得把进程树杀掉。
            // git 卡住时（比如等 GPG 口令）会继续占着 .git/index.lock，
            // 之后所有 git 命令都报 "Unable to create '.git/index.lock': File exists"。
            await KillAsync(process).ConfigureAwait(false);
            await DrainAsync(stdoutTask, stderrTask).ConfigureAwait(false);

            if (cancellationToken.IsCancellationRequested)
            {
                // 调用方主动取消 —— 原样抛出，别报成超时
                throw;
            }

            throw new TimeoutException(
                $"{fileName} {string.Join(' ', args)} 超时（{timeout.TotalSeconds:0.#} 秒），已终止进程。");
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        return new GitProcessResult(process.ExitCode, stdout, stderr);
    }

    /// <summary>
    /// 杀掉进程及其子进程，并回收它。
    /// 不回收的话，Unix 下会留下一堆僵尸进程。
    /// </summary>
    internal static async Task KillAsync(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // 进程可能刚好自己退了；杀不掉也不该把原本的异常盖掉。
        }

        try
        {
            // 回收子进程：不等它退出就等于留了个僵尸。
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch
        {
            // 收不回来就算了。
        }
    }

    /// <summary>把读任务收尾（最多等一会儿），免得留下没人看的任务异常。</summary>
    private static async Task DrainAsync(params Task[] tasks)
    {
        try
        {
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            // 读任务可能以异常收尾（管道被掐断）：这里忽略，真正该报的问题在别处。
        }
    }
}
