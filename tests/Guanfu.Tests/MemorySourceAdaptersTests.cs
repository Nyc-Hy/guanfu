using System.Text;
using Guanfu.Application.Services;
using Guanfu.Domain;
using Guanfu.Web;

namespace Guanfu.Tests;

/// <summary>
/// 原生记忆的两个只读适配器。
///
/// 样本是合成的：两个项目（/Users/dev/repo/alpha、/Users/dev/repo/beta）、两种 agent 的目录布局。
/// 守的是：认得出的结构照结构切、归属证据带得出来、默认不读的东西不读、超限与越界要说清而不是悄悄少读。
/// </summary>
public class MemorySourceAdaptersTests
{
    private const string Alpha = "/Users/dev/repo/alpha";
    private const string Beta = "/Users/dev/repo/beta";

    [Fact]
    public void Claude布局_主题文件各成一段_索引里指向它们的行不重复收()
    {
        var files = new FakeSourceFiles();
        files.Files["MEMORY.md"] = string.Join('\n', new[]
        {
            "- [提交与合并的做法](commit-flow.md) — 他说「提交合并」时的做法",
            "- [用户对界面的口味](ui-taste.md) — 设置和属性放成页签不要右侧栏",
            "- 索引里单独的一条：验收前先备份",
        });
        files.Files["commit-flow.md"] = string.Join('\n', new[]
        {
            "---",
            "name: commit-flow",
            "description: 用户说「提交合并」时的做法",
            "metadata:",
            "  type: feedback",
            "  modified: 2026-12-01T10:00:00+00:00",
            "---",
            "# 提交与合并",
            "",
            "开分支、按类型分提交、开 PR、等 CI 过了再合并。",
        });
        files.Files["ui-taste.md"] = "设置和属性放成页签，不要右侧栏。\n改完要起服务给他看。\n";
        files.Files["empty.md"] = "---\nname: empty\n---\n# 只有标题\n";

        var scan = MemorySourceReader.Scan(files, "/fake", MemorySourceTool.Claude,
            MemorySourceScope.Index | MemorySourceScope.Topics);

        Assert.True(scan.Complete);
        Assert.Equal(3, scan.Fragments.Count);

        var flow = Assert.Single(scan.Fragments, f => f.RelativePath == "commit-flow.md");
        Assert.Equal("commit-flow.md#commit-flow", flow.Key);
        Assert.Equal("commit-flow", flow.Title);
        Assert.Equal(MemoryKind.Practice, flow.Kind);
        Assert.Equal("用户说「提交合并」时的做法", flow.Summary);
        // 文件头不进正文；来源时间取文件头的 modified
        Assert.Equal("# 提交与合并\n\n开分支、按类型分提交、开 PR、等 CI 过了再合并。", flow.Body);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero), flow.SourceTime);
        // 预览里跟在标题后面的：开头的标题不重复摆
        Assert.Equal("开分支、按类型分提交、开 PR、等 CI 过了再合并。", flow.Excerpt);

        var taste = Assert.Single(scan.Fragments, f => f.RelativePath == "ui-taste.md");
        Assert.Equal("ui-taste", taste.Title);
        Assert.Equal(MemoryKind.Practice, taste.Kind);

        var note = Assert.Single(scan.Fragments, f => f.RelativePath == "MEMORY.md");
        Assert.Equal("索引里单独的一条", note.Title);
        Assert.Equal("索引里单独的一条：验收前先备份", note.Body);
        Assert.Equal("验收前先备份", note.Excerpt);
        Assert.Contains("empty.md 只有标题", Assert.Single(scan.Warnings));
    }

    [Fact]
    public void Claude布局_范围决定收不收索引里单独的笔记()
    {
        var files = new FakeSourceFiles();
        files.Files["MEMORY.md"] = "- [主题](topic.md) — 说明\n- 只在索引里的一条\n";
        files.Files["topic.md"] = "正文。\n";

        var topicsOnly = MemorySourceReader.Scan(files, "/fake", MemorySourceTool.Claude, MemorySourceScope.Topics);
        Assert.Equal(["topic.md#topic"], topicsOnly.Fragments.Select(f => f.Key));

        var indexOnly = MemorySourceReader.Scan(files, "/fake", MemorySourceTool.Claude, MemorySourceScope.Index);
        Assert.Equal(["MEMORY.md#只在索引里的一条"], indexOnly.Fragments.Select(f => f.Key));
        Assert.Equal(["topic.md#topic"], MemorySourceReader.Scan(files, "/fake", MemorySourceTool.Claude,
            MemorySourceScope.Index | MemorySourceScope.Topics).Fragments.Where(f => f.RelativePath == "topic.md").Select(f => f.Key));
    }

    [Fact]
    public async Task Claude布局_个人偏好按条目标出来()
    {
        var files = new FakeSourceFiles();
        files.Files["prefs.md"] = "---\nname: prefs\ntype: user\n---\n喜欢深色主题。\n";
        files.Files["decision.md"] = "---\nname: decision\ntype: project\n---\n只保留 Web 与 MCP 两个入口。\n";
        files.Files["ref.md"] = "---\nname: ref\ntype: reference\n---\n接口说明见 docs/api.md。\n";

        var scan = MemorySourceReader.Scan(files, "/fake", MemorySourceTool.Claude, MemorySourceScope.Topics);

        var prefs = Assert.Single(scan.Fragments, f => f.RelativePath == "prefs.md");
        Assert.Equal(MemoryKind.Preference, prefs.Kind);
        Assert.Contains("个人偏好", prefs.Evidence);
        Assert.Equal(MemoryKind.Decision, Assert.Single(scan.Fragments, f => f.RelativePath == "decision.md").Kind);
        Assert.Equal(MemoryKind.Reference, Assert.Single(scan.Fragments, f => f.RelativePath == "ref.md").Kind);
        await Task.CompletedTask;
    }

    [Fact]
    public void Codex旧格式_摘要按条切_一条经验一段_标题是那一条()
    {
        var files = CodexV1();

        var scan = MemorySourceReader.Scan(files, "/fake", MemorySourceTool.Codex, MemorySourceScope.Summaries | MemorySourceScope.Rollouts);

        Assert.True(scan.Complete);
        // 默认范围：原始笔记、技能、扩展、基线、认不出结构的文件都不读
        Assert.DoesNotContain(scan.Files, file => file.RelativePath.Contains("raw_") || file.RelativePath.Contains("skills")
                                                   || file.RelativePath.Contains("extensions") || file.RelativePath.Contains("baseline")
                                                   || file.RelativePath.Contains("other.md"));

        // 「### 目录 — 项目名」下面日期小节里的每一条各成一段：标题是那一条经验（后面的关键词不算），不是项目名
        // 摘要里的一条，与 MEMORY.md 里同名的分组是两段（一份是摘要，一份是细节）：按文件分得开
        var alpha = Assert.Single(scan.Fragments, f => f.Title == "Guanfu MCP 反馈修复" && f.RelativePath == "memory_summary.md");
        Assert.Equal(Alpha, Assert.Single(alpha.EvidencePaths));
        Assert.Contains("无状态请求须恢复项目作用域", alpha.Body);
        Assert.Equal("反馈清单修复、会话绑定。", alpha.Summary);
        Assert.StartsWith("- desc: 反馈清单修复", alpha.Excerpt);
        Assert.Contains("2026-12-07", alpha.Fragment);
        // 日期不进键：条目换了日期不该变成另一段
        Assert.DoesNotContain("2026-12-07", alpha.Key);

        var beta = Assert.Single(scan.Fragments, f => f.Title == "Beta 的登录改版: token 续期。");
        Assert.Equal(Beta, beta.Evidence);

        // 是一段话的节整节一段；列表节里每条一段，类型跟着节的意思走
        var personal = Assert.Single(scan.Fragments, f => f.RelativePath == "memory_summary.md" && f.Title == "User Profile");
        Assert.Empty(personal.EvidencePaths);
        Assert.Equal(MemoryKind.Preference, personal.Kind);
        Assert.Equal(MemoryKind.Preference, Assert.Single(scan.Fragments, f => f.Title == "喜欢页签，不要右侧栏。").Kind);
        var older = Assert.Single(scan.Fragments, f => f.Title == "工具脚本的坑。");
        Assert.Equal($"{Alpha}/tools", Assert.Single(older.EvidencePaths));
        Assert.Equal(MemoryKind.Pitfall, older.Kind);

        // rollout 每会话一份：有 ## Task 就按节切，开头的 key: value 不进正文
        var rolloutTasks = scan.Fragments.Where(f => f.RelativePath.Contains("a_task")).ToList();
        Assert.Equal(2, rolloutTasks.Count);
        Assert.All(rolloutTasks, f => Assert.Equal(Alpha, f.Evidence));
        Assert.DoesNotContain(rolloutTasks, f => f.Body.Contains("thread_id"));
        Assert.StartsWith("核验并修复观复反馈清单 › Task 1", rolloutTasks[0].Title);
        var single = Assert.Single(scan.Fragments, f => f.RelativePath.Contains("b_task"));
        Assert.Equal(Beta, single.Evidence);
        Assert.Equal("整份摘要", single.Fragment);
    }

    [Fact]
    public void Codex_任务组里不带路径的条目_证据从组头的适用范围里取()
    {
        var files = CodexV1();

        var scan = MemorySourceReader.Scan(files, "/fake", MemorySourceTool.Codex, MemorySourceScope.Summaries);

        // 分组自己那几行（适用的范围）带上各个任务的标题是一段；任务节里只有索引（文件名、关键词），不单独成段
        var group = Assert.Single(scan.Fragments, f => f.Title == "Guanfu MCP 反馈修复" && f.RelativePath == "MEMORY.md");
        Assert.StartsWith("scope:", group.Body);
        Assert.Contains("Task 1: 修复观复反馈清单中的问题, outcome success", group.Body);
        Assert.DoesNotContain("rollout_summaries/", group.Body);
        Assert.Equal(Alpha, group.Evidence);
        Assert.Equal("根据真实调用反馈修复 MCP 会话作用域与审批。", group.Summary);
        Assert.DoesNotContain(scan.Fragments, f => f.RelativePath == "MEMORY.md" && f.Fragment.Contains("rollout_summary_files"));

        // 组里的条目自己不带路径：证据是组头上写的 applies_to，每一条都归得到这个项目
        string[] titles = ["提交身份用仓库本地的 Workbench。", "先开分支再提交。", "历史验收在 /private/tmp/wb-alpha-verify 里跑，不在仓库里。", "别按端口杀进程。"];
        foreach (var title in titles)
        {
            var fragment = Assert.Single(scan.Fragments, f => f.Title == title);
            Assert.Equal(Alpha, fragment.Evidence);
            Assert.StartsWith("MEMORY.md#Task Group: Guanfu MCP 反馈修复 › ", fragment.Key);
        }

        // 正文里顺带提到的目录（临时目录、别的仓库）只是内容，不盖过这一组是哪个项目的
        var mentioned = Assert.Single(scan.Fragments, f => f.Title == titles[2]);
        Assert.Equal(Alpha, Assert.Single(mentioned.EvidencePaths));
        Assert.Null(mentioned.Summary);
        Assert.Equal(string.Empty, mentioned.Excerpt);

        Assert.Equal(MemoryKind.Preference, scan.Fragments.Single(f => f.Title == titles[0]).Kind);
        // 一句话的条目没有可摆在标题后面的：是空串，不是「用正文开头」
        Assert.Equal(string.Empty, Assert.Single(scan.Fragments, f => f.Title == titles[1]).Excerpt);
        var failure = scan.Fragments.Single(f => f.Title == titles[3]);
        Assert.Equal(MemoryKind.Pitfall, failure.Kind);
        Assert.Contains("Failures and how to do differently", failure.Fragment);
    }

    [Fact]
    public void Codex_原始笔记按任务成段_开头的元信息不成段但证据从那里取()
    {
        var files = new FakeSourceFiles();
        files.Files["raw_memories.md"] = string.Join('\n', new[]
        {
            "# Raw Memories",
            "",
            "Merged stage-1 raw memories (stable ascending thread-id order):",
            "",
            "## Thread `x`",
            "",
            "updated_at: 2026-10-12T01:32:34+00:00",
            $"cwd: {Alpha}",
            "",
            "---",
            "description: 找到并克隆新建的仓库",
            "task: find-and-clone",
            " task_group: github-repository-setup",
            "---",
            "",
            "### Task 1: 查找并克隆最近创建的仓库",
            "",
            "task: find-and-clone",
            "task_outcome: success",
            "",
            "Preference signals:",
            "- 用户希望先查最近创建的仓库。",
            "",
            "Reusable knowledge:",
            "- 仓库是 Nyc-Hy/xsbuild。",
        });

        var scan = MemorySourceReader.Scan(files, "/fake", MemorySourceTool.Codex, MemorySourceScope.RawNotes);

        var task = Assert.Single(scan.Fragments);
        Assert.Equal("Task 1: 查找并克隆最近创建的仓库", task.Title);
        Assert.StartsWith("task: find-and-clone", task.Body);
        Assert.Contains("仓库是 Nyc-Hy/xsbuild。", task.Body);
        Assert.Equal(Alpha, task.Evidence);
    }

    [Fact]
    public void Codex_片段的键按标题定_改了正文键不变()
    {
        var before = CodexV1();
        var after = CodexV1();
        after.Files["rollout_summaries/2026-12-07T06-02-21-fm1X-a_task.md"] =
            after.Files["rollout_summaries/2026-12-07T06-02-21-fm1X-a_task.md"].Replace("修 MCP", "修 MCP 与产物");
        // 索引里指向的文件名变了：分组那一段的内容没变，不该算「来源变了」
        after.Files["MEMORY.md"] = after.Files["MEMORY.md"].Replace("rollout-1", "rollout-1b");
        // 条目后面多了一个关键词：正文变了，但标题与键都不变
        after.Files["memory_summary.md"] = after.Files["memory_summary.md"].Replace("db_query, callerId", "db_query, callerId, isError");

        var first = MemorySourceReader.Scan(before, "/fake", MemorySourceTool.Codex, MemorySourceScope.Summaries | MemorySourceScope.Rollouts);
        var second = MemorySourceReader.Scan(after, "/fake", MemorySourceTool.Codex, MemorySourceScope.Summaries | MemorySourceScope.Rollouts);

        Assert.Equal(first.Fragments.Select(f => f.Key).OrderBy(k => k, StringComparer.Ordinal),
            second.Fragments.Select(f => f.Key).OrderBy(k => k, StringComparer.Ordinal));
        var changed = first.Fragments.Zip(second.Fragments)
            .Where(pair => pair.First.Hash != pair.Second.Hash).Select(pair => pair.First.RelativePath).ToHashSet();
        Assert.Equal(["memory_summary.md", "rollout_summaries/2026-12-07T06-02-21-fm1X-a_task.md"], changed.OrderBy(x => x, StringComparer.Ordinal));
    }

    [Fact]
    public void Codex_扩展范围才读原始笔记与认不出结构的文件()
    {
        var files = CodexV1();

        var scan = MemorySourceReader.Scan(files, "/fake", MemorySourceTool.Codex,
            MemorySourceScope.Summaries | MemorySourceScope.Rollouts | MemorySourceScope.RawNotes | MemorySourceScope.OtherNotes);

        Assert.Contains(scan.Files, file => file.RelativePath == "raw_memories.md");
        var other = Assert.Single(scan.Fragments, f => f.RelativePath == "notes/other.md");
        Assert.Contains("认不出结构", other.Fragment);
        Assert.StartsWith(Alpha, Assert.Single(other.EvidencePaths));
        // 技能与扩展目录无论如何都不读
        Assert.DoesNotContain(scan.Files, file => file.RelativePath.Contains("skills") || file.RelativePath.Contains("extensions"));
    }

    [Fact]
    public void Codex_同一段话出现在新旧两个目录_两边的摘要值相同()
    {
        const string passage = "无状态请求须恢复项目作用域；callerId 不选库。";
        var v1 = new FakeSourceFiles();
        v1.Files["memory_summary.md"] = $"## What's in Memory\n\n### {Alpha} — Guanfu\n\n- {passage}\n";
        // 新目录（memories_v2）的内部布局没有承诺：这里按「认不出结构」的整份文件出现，
        // 同一段话带着同样的写法（都是列表项）
        var v2 = new FakeSourceFiles();
        v2.Files["summary.md"] = "- " + passage + "\n";

        var old = MemorySourceReader.Scan(v1, "/old", MemorySourceTool.Codex, MemorySourceScope.Summaries);
        var fresh = MemorySourceReader.Scan(v2, "/new", MemorySourceTool.Codex, MemorySourceScope.OtherNotes);

        Assert.Equal(Assert.Single(old.Fragments).Hash, Assert.Single(fresh.Fragments).Hash);
        Assert.Equal("- " + passage, Assert.Single(old.Fragments).Body);
        Assert.Equal("- " + passage, Assert.Single(fresh.Fragments).Body);
    }

    [Fact]
    public void 超限与读不了要说清_已读的部分不冒充完整扫描()
    {
        var files = new FakeSourceFiles();
        files.Files["MEMORY.md"] = "- 索引里的一条\n";
        files.Files["ok.md"] = "正文。\n";
        files.Files["big.md"] = "正文。\n";
        files.ForcedSize = new Dictionary<string, long> { ["big.md"] = MemoryRules.SourceMaxFileBytes + 1 };
        files.Files["broken.md"] = "正文。\n";
        files.Unreadable.Add("broken.md");

        var scan = MemorySourceReader.Scan(files, "/fake", MemorySourceTool.Claude,
            MemorySourceScope.Index | MemorySourceScope.Topics);

        Assert.False(scan.Complete);
        Assert.Contains(scan.Warnings, w => w.Contains("big.md 太大"));
        Assert.Contains(scan.Warnings, w => w.Contains("broken.md 读不了"));
        // 读得了的照常给出来：已读的部分照常列，只是不冒充完整扫描
        Assert.Equal(["MEMORY.md#索引里的一条", "ok.md#ok"], scan.Fragments.Select(f => f.Key).OrderBy(k => k, StringComparer.Ordinal));
    }

    [Fact]
    public void 片段太长不截断_列出来让人在来源里拆小()
    {
        var files = new FakeSourceFiles();
        files.Files["topic.md"] = "# 主题\n\n" + new string('长', MemoryRules.BodyMaxLength + 10);

        var scan = MemorySourceReader.Scan(files, "/fake", MemorySourceTool.Claude, MemorySourceScope.Topics);

        Assert.Empty(scan.Fragments);
        Assert.Contains(scan.Warnings, w => w.Contains("超过") && w.Contains("拆小"));
    }

    [Fact]
    public void 子目录读不了_这次列举不算完整()
    {
        var files = new FakeSourceFiles { ListErrors = ["locked：权限不足"] };
        files.Files["MEMORY.md"] = "- 一条\n";

        var scan = MemorySourceReader.Scan(files, "/fake", MemorySourceTool.Claude, MemorySourceScope.Index);

        Assert.False(scan.Complete);
        Assert.Contains(scan.Warnings, w => w.Contains("locked"));
    }

    [Theory]
    [InlineData("cwd=/Users/dev/repo/alpha, rollout_path=/Users/dev/.codex/sessions/x", "/Users/dev/repo/alpha|/Users/dev/.codex/sessions/x")]
    [InlineData("Rollout context: 工作目录 `/Users/dev/repo/alpha`。", "/Users/dev/repo/alpha")]
    [InlineData("cwd: /Users/dev/repo/alpha\ngit_branch: main", "/Users/dev/repo/alpha")]
    [InlineData("仓库在 C:\\Users\\dev\\repo\\alpha 下", "C:\\Users\\dev\\repo\\alpha")]
    [InlineData("见 ~/code/repo/alpha 的说明", "~/code/repo/alpha")]
    public void 找得出文字里的本机目录(string text, string expected)
    {
        // 只切词：切出来的每个都可能是目录，是不是某个项目的仓库由服务层去比
        Assert.Equal(expected.Split('|'), MemorySourceReader.ExtractPaths(text));
    }

    [Theory]
    [InlineData("/tmp/wb-e2e-repo-abc")]
    [InlineData("/repo")]
    [InlineData("/work tree/仓库")]
    [InlineData(@"C:\work tree\仓库")]
    public void Codex显式项目标题保留完整仓库路径(string repo)
    {
        var summary = new MemorySourceText("memory_summary.md",
            $"## What's in Memory\n\n### {repo} — 甲\n\n#### 2026-12-07\n\n- 发布前先验收。", null);
        var fragment = Assert.Single(CodexMemoryParser.Parse([summary], []));
        Assert.Equal(repo, Assert.Single(fragment.EvidencePaths));
    }

    [Theory]
    [InlineData("调 /api/audit 要带凭证")]
    [InlineData("见 https://example.com/repo/alpha 的说明")]
    [InlineData("看 docs/api.md")]
    [InlineData("/usr/bin")]
    public void 不把接口路径网址和短路径当成本机目录(string text)
    {
        Assert.Empty(MemorySourceReader.ExtractPaths(text));
    }

    [Fact]
    public async Task 宿主实现_只读根目录里的普通文件_不跟软链不越界()
    {
        var home = Directory.CreateTempSubdirectory("wb-memory-source-");
        try
        {
            var root = Path.Combine(home.FullName, "memory");
            var outside = Path.Combine(home.FullName, "outside");
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(outside);
            Directory.CreateDirectory(Path.Combine(root, "sub", "deeper"));
            Directory.CreateDirectory(Path.Combine(root, ".git"));
            Directory.CreateDirectory(Path.Combine(root, "skills"));
            await File.WriteAllTextAsync(Path.Combine(root, "MEMORY.md"), "# 索引\n", Encoding.UTF8);
            await File.WriteAllTextAsync(Path.Combine(root, "sub", "topic.md"), "正文。\n", Encoding.UTF8);
            await File.WriteAllTextAsync(Path.Combine(root, "sub", "deeper", "deep.md"), "太深。\n", Encoding.UTF8);
            await File.WriteAllTextAsync(Path.Combine(root, ".git", "config.md"), "不该读。\n", Encoding.UTF8);
            await File.WriteAllTextAsync(Path.Combine(root, "skills", "s.md"), "不该读。\n", Encoding.UTF8);
            await File.WriteAllTextAsync(Path.Combine(outside, "secret.md"), "外面的一份。\n", Encoding.UTF8);

            var files = new LocalMemorySourceFiles();

            Assert.Equal(PathBoundary.Normalize(PathBoundary.ResolveRealPath(root)), files.ResolveDirectory(root));
            Assert.Null(files.ResolveDirectory(Path.Combine(home.FullName, "missing")));
            Assert.Null(files.ResolveDirectory("relative/path"));

            var listing = files.List(root, MemoryRules.SourceMaxDepth, MemoryRules.SourceMaxFiles);
            Assert.Empty(listing.Errors);
            var listed = listing.Files;
            // 宿主只管「普通文件、不跟软链、隐藏目录不进」；哪些算记忆文件由应用层按工具与范围筛
            Assert.Equal(
                new[] { "MEMORY.md", "skills/s.md", "sub/deeper/deep.md", "sub/topic.md" },
                listed.Select(f => f.RelativePath).ToArray());

            if (!OperatingSystem.IsWindows())
            {
                // 指向外面的软链：列不出来，按名字直接读也读不到
                File.CreateSymbolicLink(Path.Combine(root, "escape.md"), Path.Combine(outside, "secret.md"));
                Directory.CreateSymbolicLink(Path.Combine(root, "linked"), outside);
                Assert.DoesNotContain(files.List(root, 4, 100).Files, f => f.RelativePath.Contains("escape") || f.RelativePath.Contains("linked"));
                await Assert.ThrowsAsync<IOException>(() => Task.Run(() => files.ReadText(root, "escape.md")));
                await Assert.ThrowsAsync<IOException>(() => Task.Run(() => files.ReadText(root, "linked/secret.md")));
            }

            // 拿相对路径往上走也不行
            await Assert.ThrowsAsync<IOException>(() => Task.Run(() => files.ReadText(root, "../outside/secret.md")));

            Assert.Equal("正文。\n", files.ReadText(root, "sub/topic.md"));
            await Assert.ThrowsAsync<FileNotFoundException>(() => Task.Run(() => files.ReadText(root, "nope.md")));
        }
        finally
        {
            Directory.Delete(home.FullName, true);
        }
    }

    private static FakeSourceFiles CodexV1()
    {
        var files = new FakeSourceFiles();
        files.Files["memory_summary.md"] = string.Join('\n', new[]
        {
            "## User Profile",
            "",
            "一个人带 agent 干活的一线开发。",
            "",
            "## User preferences",
            "",
            "- 喜欢页签，不要右侧栏。",
            "",
            "## General Tips",
            "",
            "- 改完 CSS 要重启服务。",
            "",
            "## What's in Memory",
            "",
            $"### {Alpha} — Guanfu",
            "",
            "#### 2026-12-07",
            "",
            "- Guanfu MCP 反馈修复: X-Guanfu-Session, db_query, callerId",
            "  - desc: 反馈清单修复、会话绑定。",
            "  - learnings: 无状态请求须恢复项目作用域；callerId 不选库。",
            "",
            $"### {Beta} — Beta 项目",
            "",
            "#### 2026-12-05",
            "",
            "- Beta 的登录改版: token 续期。",
            "",
            "### Older Memory Topics",
            "",
            $"#### {Alpha}/tools",
            "",
            "- 工具脚本的坑。",
        });
        files.Files["MEMORY.md"] = string.Join('\n', new[]
        {
            "# Task Group: Guanfu MCP 反馈修复",
            "",
            "scope: 根据真实调用反馈修复 MCP 会话作用域与审批。",
            $"applies_to: cwd={Alpha}; reuse_rule=复用前核对当前代码。",
            "",
            "## Task 1: 修复观复反馈清单中的问题, outcome success",
            "",
            "### rollout_summary_files",
            "",
            $"- rollout_summaries/2026-12-07T06-02-21-fm1X-a_task.md (cwd={Alpha}, rollout_path=/Users/dev/.codex/sessions/rollout-1)",
            "",
            "### keywords",
            "",
            "- X-Guanfu-Session, callerId",
            "",
            "## Task 2: 提交、PR 合并并推送, outcome success",
            "",
            "### rollout_summary_files",
            "",
            $"- rollout_summaries/2026-12-07T06-02-21-fm1X-a_task.md (cwd={Alpha}, rollout_path=/Users/dev/.codex/sessions/rollout-2)",
            "",
            "## User preferences",
            "",
            "- 提交身份用仓库本地的 Workbench。",
            "",
            "## Reusable knowledge",
            "",
            "- 先开分支再提交。",
            "- 每个 PR 都等 CI。",
            "- 历史验收在 /private/tmp/wb-alpha-verify 里跑，不在仓库里。",
            "",
            "## Failures and how to do differently",
            "",
            "- 别按端口杀进程。",
        });
        files.Files["raw_memories.md"] = "# Raw Memories\n\n## Thread `x`\n\n原始记录。\n";
        files.Files["rollout_summaries/2026-12-07T06-02-21-fm1X-a_task.md"] = string.Join('\n', new[]
        {
            "thread_id: 01a24f18",
            "updated_at: 2026-12-07T06:25:40+00:00",
            "rollout_path: /Users/dev/.codex/sessions/rollout-1",
            $"cwd: {Alpha}",
            "git_branch: main",
            "",
            "# 核验并修复观复反馈清单",
            "",
            "Rollout context: 工作目录。",
            "",
            "## Task 1: 修复已收到的反馈",
            "",
            "Outcome: success",
            "",
            "修 MCP 的会话绑定。",
            "",
            "## Task 2: 合并推送",
            "",
            "Outcome: success",
            "",
            "等 CI 三条过了再合并。",
        });
        files.Files["rollout_summaries/2026-12-05T10-00-00-bBb2-b_task.md"] = string.Join('\n', new[]
        {
            $"cwd: {Beta}",
            "",
            "# Beta 登录改版",
            "",
            "token 续期挪到了前端。",
        });
        files.Files["skills/serial-gate/SKILL.md"] = "# 技能\n";
        files.Files["extensions/ad_hoc/x.md"] = "# 扩展\n";
        files.Files[".codex-baseline/MEMORY.md"] = "# 基线\n";
        files.Files["notes/other.md"] = $"# 别的笔记\n\n工作目录是 {Alpha}/tools。\n";
        return files;
    }

    [Fact]
    public void 没有标题的摘要文件_整份预览而不是整个丢掉()
    {
        // 官方不承诺布局：一整篇没有标题的摘要也得让人看得见、选得着
        var files = new FakeSourceFiles();
        files.Files["memory_summary.md"] = "发布前跑一遍验收脚本，红了就别合。\n";

        var scan = MemorySourceReader.Scan(files, "/fake", MemorySourceTool.Codex, MemorySourceScope.Summaries);

        var fragment = Assert.Single(scan.Fragments);
        Assert.Equal("memory_summary.md#整份", fragment.Key);
        Assert.Contains("验收脚本", fragment.Body);
    }

    [Fact]
    public void 扫描途中根目录被重新指向_后面的不读_这次不算完整()
    {
        // 授权的是解析好的真实路径；扫描途中被换成指向别处的软链，路径边界拦不住（它把根也解软链后自洽），
        // 所以每次读文件之前要核根目录还是不是它自己
        var files = new SwappingFiles();

        var scan = MemorySourceReader.Scan(files, "/store", MemorySourceTool.Codex, MemorySourceScope.Summaries);

        Assert.False(scan.Complete);
        Assert.Contains(scan.Warnings, warning => warning.Contains("重新指向"));
        Assert.Equal(1, files.Reads);
    }

    /// <summary>第一份文件读完，根目录就解析到别处去了。</summary>
    private sealed class SwappingFiles : IMemorySourceFiles
    {
        public int Reads { get; private set; }

        public string? ResolveDirectory(string path) => Reads == 0 ? path : "/elsewhere";

        public MemorySourceListing List(string root, int maxDepth, int maxFiles) =>
            new([
                new MemorySourceFileInfo("MEMORY.md", 32, null),
                new MemorySourceFileInfo("memory_summary.md", 32, null)
            ], []);

        public string ReadText(string root, string relativePath)
        {
            Reads++;
            return "# 一节\n\n一条经验。\n";
        }
    }

    private sealed class FakeSourceFiles : IMemorySourceFiles
    {
        public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Unreadable { get; } = [];

        public Dictionary<string, long>? ForcedSize { get; set; }

        public IReadOnlyList<string> ListErrors { get; set; } = [];

        public string? ResolveDirectory(string path) => path;

        public MemorySourceListing List(string root, int maxDepth, int maxFiles) =>
            new(Files.Keys.Select(path => new MemorySourceFileInfo(
                path, ForcedSize?.GetValueOrDefault(path) ?? Encoding.UTF8.GetByteCount(Files[path]), null)).ToList(), ListErrors);

        public string ReadText(string root, string relativePath) =>
            Unreadable.Contains(relativePath) ? throw new IOException("被占用") : Files[relativePath];
    }
}
