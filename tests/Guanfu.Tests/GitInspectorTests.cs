using System.Diagnostics;
using System.Text;
using Guanfu.Infrastructure;

namespace Guanfu.Tests;

// 与其他测试隔离，避免系统进程的计时受大量并行用例调度影响。
[CollectionDefinition("Git 进程检视", DisableParallelization = true)]
public sealed class GitInspectorCollection { }

/// <summary>
/// Git 检视：porcelain=v2 的分支/HEAD、路径解码、真实仓库、结果缓存、超时。
///
/// 回归点：git 把非 ASCII 路径转义成 "\346\226\207\346\241\243.md"，
/// 解出来是转义串而不是真实文件名；Windows 中文环境下进程输出还会被按 GBK 解码
/// （「文档.md」成了「鏂囨。.md」）—— 中文名仓库全中招。
/// </summary>
[Collection("Git 进程检视")]
public class GitInspectorTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "wb-git-inspect-" + Guid.NewGuid().ToString("N"));

    public GitInspectorTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            TestDirectory.Delete(_root);
        }

        GC.SuppressFinalize(this);
    }

    // ---------- porcelain=v2（--branch 一次拿全） ----------

    [Fact]
    public void v2能解析出分支HEAD和变更文件()
    {
        var output = string.Join('\n',
            "# branch.oid 8d0ac8a900948779b01980c2720eb9b0f9433a38",
            "# branch.head main",
            "1 .M N... 100644 100644 100644 c1b0730 c1b0730 src/x.cs",
            "? 新文件.md");

        var (branch, head, paths) = GitInspector.ParseStatusV2(output);

        Assert.Equal("main", branch);
        Assert.Equal("8d0ac8a900948779b01980c2720eb9b0f9433a38", head);
        Assert.Equal(new[] { "src/x.cs", "新文件.md" }, paths);
    }

    [Fact]
    public void v2游离HEAD映射成HEAD()
    {
        // 老实现 `git rev-parse --abbrev-ref HEAD` 给的是 HEAD，v2 给的是 (detached)
        var (branch, head, paths) = GitInspector.ParseStatusV2(
            "# branch.oid 8d0ac8a900948779b01980c2720eb9b0f9433a38\n# branch.head (detached)\n");

        Assert.Equal("HEAD", branch);
        Assert.Equal("8d0ac8a900948779b01980c2720eb9b0f9433a38", head);
        Assert.Empty(paths);
    }

    [Fact]
    public void v2重命名取新路径()
    {
        var line = "2 R. N... 100644 100644 100644 c1b0730 c1b0730 R100 new.cs\told.cs";

        Assert.Equal("new.cs", GitInspector.ParseStatusV2Path(line));
    }

    [Fact]
    public void v2路径含空格不被切错()
    {
        var line = "1 .M N... 100644 100644 100644 c1b0730 c1b0730 a b.txt";

        Assert.Equal("a b.txt", GitInspector.ParseStatusV2Path(line));
    }

    [Theory]
    // git 把中文名转义成 UTF-8 字节的八进制，解回来才是真实文件名
    [InlineData("\"\\346\\226\\207\\346\\241\\243.md\"", "文档.md")]
    // 带引号的路径：引号本身不进结果
    [InlineData("\"a b.txt\"", "a b.txt")]
    [InlineData("\"a\\tb.txt\"", "a\tb.txt")]
    [InlineData("plain.cs", "plain.cs")]
    public void 引号路径解回真实文件名(string path, string expected)
    {
        Assert.Equal(expected, GitInspector.DecodeGitPath(path));
    }

    [Fact]
    public void v2里被引号包住的中文路径解得开()
    {
        // quotePath 关掉之后 git 不会转义非 ASCII，但控制符之类的仍会走引号转义
        var line = "? \"\\346\\226\\207\\346\\241\\243.md\"";

        Assert.Equal("文档.md", GitInspector.ParseStatusV2Path(line));
    }

    // ---------- 真实仓库 ----------

    [Fact]
    public async Task 真实仓库里中文文件名不是转义串()
    {
        var repo = NewRepo();
        File.WriteAllText(Path.Combine(repo, "文档.md"), "# v1\n");
        Commit(repo, "init");

        // 提交之后工作区是干净的，文件不会进变更列表；改一下才会
        File.WriteAllText(Path.Combine(repo, "文档.md"), "# v2\n");

        var state = await new GitInspector().InspectAsync(repo);

        Assert.Null(state.Error);
        Assert.Contains("文档.md", state.ChangedFilePaths);
        Assert.DoesNotContain(state.ChangedFilePaths, p => p.Contains("\\346"));
    }

    [Fact]
    public async Task 真实仓库里未跟踪的中文文件名也是真实文件名()
    {
        var repo = NewRepo();
        File.WriteAllText(Path.Combine(repo, "a.cs"), "x\n");
        Commit(repo, "init");

        // 还没纳入版本控制的中文名文件
        File.WriteAllText(Path.Combine(repo, "需求文档.md"), "x\n");

        var state = await new GitInspector().InspectAsync(repo);

        Assert.Null(state.Error);
        Assert.Contains("需求文档.md", state.ChangedFilePaths);
        Assert.DoesNotContain(state.ChangedFilePaths, p => p.Contains("\\346"));
    }

    [Fact]
    public async Task 中文分支名不是乱码()
    {
        // 回归：进程输出不指定编码的话，中文 Windows 上会按 GBK 解码
        var repo = NewRepo();
        CommitFile(repo, "a.cs", "init");
        RunGit(repo, "checkout", "-b", "功能/登录");

        var state = await new GitInspector().InspectAsync(repo);

        Assert.Null(state.Error);
        Assert.Equal("功能/登录", state.Branch);
    }

    [Fact]
    public async Task 守卫读取指定工作树自己的分支且支持首次提交前的仓库()
    {
        var repo = NewRepo();
        var git = new GitInspector();
        RunGit(repo, "symbolic-ref", "HEAD", "refs/heads/first");
        Assert.Equal("first", await git.GetCurrentBranchAsync(repo));

        CommitFile(repo, "README.md", "init");
        var linked = Path.Combine(_root, "linked");
        RunGit(repo, "worktree", "add", "-b", "feature/linked", linked);
        RunGit(repo, "tag", "feature/linked");
        Assert.Equal("feature/linked", await git.GetCurrentBranchAsync(linked));
        Assert.Equal("first", await git.GetCurrentBranchAsync(repo));
        RunGit(linked, "checkout", "--detach");
        Assert.Null(await git.GetCurrentBranchAsync(linked));
        await Assert.ThrowsAsync<Guanfu.Domain.GuanfuException>(() => git.GetCurrentBranchAsync(_root));
        var bare = Path.Combine(_root, "bare.git");
        RunGit(_root, "init", "--bare", bare);
        await Assert.ThrowsAsync<Guanfu.Domain.GuanfuException>(() => git.GetCurrentBranchAsync(bare));
    }

    [Fact]
    public async Task 分支与HEAD和git一致()
    {
        var repo = NewRepo();
        CommitFile(repo, "a.cs", "init");

        var expectedBranch = RunGit(repo, "rev-parse", "--abbrev-ref", "HEAD").Trim();
        var expectedHead = RunGit(repo, "rev-parse", "HEAD").Trim();

        var state = await new GitInspector().InspectAsync(repo);

        Assert.Null(state.Error);
        Assert.Equal(expectedBranch, state.Branch);
        Assert.Equal(expectedHead, state.HeadSha);
    }

    [Fact]
    public async Task 还没有提交的仓库返回错误状态()
    {
        var repo = NewRepo();

        var state = await new GitInspector().InspectAsync(repo);

        Assert.NotNull(state.Error);
        Assert.Null(state.Branch);
        Assert.Null(state.HeadSha);
    }

    [Fact]
    public async Task 目录不存在返回错误状态而不是抛()
    {
        var missing = Path.Combine(_root, "no-such-repo");

        var state = await new GitInspector().InspectAsync(missing);

        Assert.NotNull(state.Error);
        Assert.Null(state.HeadSha);
    }

    // ---------- GetHeadSha ----------

    [Fact]
    public async Task 读HEAD只取sha()
    {
        var repo = NewRepo();
        CommitFile(repo, "a.cs", "init");

        var sha = await new GitInspector().GetHeadShaAsync(repo);

        Assert.Equal(RunGit(repo, "rev-parse", "HEAD").Trim(), sha);
    }

    [Fact]
    public async Task 读不到HEAD返回null()
    {
        Assert.Null(await new GitInspector().GetHeadShaAsync(NewRepo()));                  // 还没有提交
        Assert.Null(await new GitInspector().GetHeadShaAsync(Path.Combine(_root, "no"))); // 目录不存在
    }

    // ---------- 结果缓存 ----------

    [Fact]
    public async Task 缓存期内同一仓库不重复起进程()
    {
        // 任务详情页每 15 秒刷一次、每个页签都要分支和 HEAD —— 不缓存就是每个页签每 15 秒扫一次整棵工作区
        var repo = NewRepo();
        CommitFile(repo, "a.cs", "init");
        var inspector = new GitInspector(TimeSpan.FromMinutes(10));

        var first = await inspector.InspectAsync(repo);
        CommitFile(repo, "b.cs", "second");

        var second = await inspector.InspectAsync(repo);

        Assert.Equal(first.HeadSha, second.HeadSha);   // 还是缓存的那份快照
    }

    [Fact]
    public async Task 缓存过期后重新读()
    {
        var repo = NewRepo();
        CommitFile(repo, "a.cs", "init");
        var inspector = new GitInspector(TimeSpan.Zero);

        var first = await inspector.InspectAsync(repo);
        CommitFile(repo, "b.cs", "second");

        var second = await inspector.InspectAsync(repo);

        Assert.NotEqual(first.HeadSha, second.HeadSha);
    }

    [Fact]
    public async Task 读不到的结果不缓存()
    {
        // 目录刚建出来还不是仓库：先读到错误态，随后 init + commit，应该立刻读得到
        var repo = Path.Combine(_root, "late");
        Directory.CreateDirectory(repo);
        var inspector = new GitInspector(TimeSpan.FromMinutes(10));

        var failed = await inspector.InspectAsync(repo);

        Assert.NotNull(failed.Error);

        InitRepo(repo);
        CommitFile(repo, "a.cs", "init");

        var state = await inspector.InspectAsync(repo);

        Assert.Null(state.Error);
        Assert.NotNull(state.HeadSha);
    }

    // ---------- 超时 ----------

    /// <summary>
    /// 超时是真的超时：命令挂着不退时到点就抛 TimeoutException。
    /// 老写法把 WaitForExit(10s) 放在两次同步 ReadToEnd 之后，git 一挂住就永远等不到那个超时。
    ///
    /// 这里用 sh 造一个挂住的子进程 —— 产品代码里没有 shell 路径
    /// （git 命令一律 ProcessStartInfo + ArgumentList）。
    /// </summary>
    [UnixOnlyFact]
    public async Task 命令挂住时到点超时()
    {
        var timer = Stopwatch.StartNew();

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => GitProcessRunner.RunAsync(
            "/bin/sh",
            ["-c", "exec sleep 30"],
            _root,
            TimeSpan.FromSeconds(1),
            CancellationToken.None));

        var elapsed = timer.Elapsed;

        Assert.True(elapsed < TimeSpan.FromSeconds(15), $"超时没生效，拖了 {elapsed.TotalSeconds:0.0} 秒");
        Assert.Contains("超时", ex.Message);
    }

    /// <summary>
    /// 超时后整棵进程树都得死：git 挂住时不杀，子进程会继续占着 .git/index.lock，
    /// 之后所有 git 命令都报 "Unable to create '.git/index.lock': File exists"。
    /// 让孙进程在 2 秒后写个标记文件 —— 标记没出现就说明它确实被杀掉了。
    /// </summary>
    [UnixOnlyFact]
    public async Task 超时会杀掉整棵进程树()
    {
        var marker = Path.Combine(_root, "still-alive.txt");

        await Assert.ThrowsAsync<TimeoutException>(() => GitProcessRunner.RunAsync(
            "/bin/sh",
            ["-c", $"(sleep 2; touch '{marker}') & wait"],
            _root,
            TimeSpan.FromSeconds(1),
            CancellationToken.None));

        await Task.Delay(TimeSpan.FromSeconds(3));

        Assert.False(File.Exists(marker), "超时后孙进程还活着 —— 进程树没杀干净。");
    }

    // ---------- 辅助 ----------

    /// <summary>建一个空仓库（已配好身份）。每个用例一个新目录，互不串味。</summary>
    private string NewRepo()
    {
        var repo = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repo);
        InitRepo(repo);

        return repo;
    }

    private static void InitRepo(string repo)
    {
        RunGit(repo, "init");
        RunGit(repo, "config", "user.email", "test@example.com");
        RunGit(repo, "config", "user.name", "test");
        // 开发机上若配了 commit.gpgsign，提交会卡在要口令 —— 这里显式关掉
        RunGit(repo, "config", "commit.gpgsign", "false");
    }

    /// <summary>把当前工作区全部提交。</summary>
    private static void Commit(string repo, string message)
    {
        RunGit(repo, "add", "-A");
        RunGit(repo, "commit", "-m", message);
    }

    /// <summary>写一个文件并提交，得到一个有提交的仓库。</summary>
    private static void CommitFile(string repo, string fileName, string message)
    {
        File.WriteAllText(Path.Combine(repo, fileName), message + "\n");
        Commit(repo, message);
    }

    /// <summary>跑一条 git 命令（不走 shell，参数用 ArgumentList 传）。</summary>
    private static string RunGit(string repoPath, params string[] args)
    {
        var info = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = repoPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false
        };

        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit(15_000);

        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)} 失败: {stderr}");

        return stdout;
    }
}
