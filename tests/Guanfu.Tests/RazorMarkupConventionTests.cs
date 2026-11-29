namespace Guanfu.Tests;

/// <summary>
/// 页面标记的约定：靠测试钉住，不能只写在文档里。
///
/// 守的是 Razor 的一个坑 —— **显式表达式只包含括号以内的东西**。
/// <c>title="@(a ?? b).ToString(fmt)"</c> 的括号只包住了 <c>a ?? b</c>，
/// 后面的 <c>.ToString(</c> 掉到表达式外面，被原样拼进属性值。
/// 编译器对此不报错也不警告，界面上就露出了一截代码
/// （BUG-003：任务页「流水」的时间悬浮提示）。
/// </summary>
public class RazorMarkupConventionTests
{
    [Fact]
    public void 全仓的页面里没有显式表达式后面直接跟方法调用的写法()
    {
        var root = RepoRoot();
        var hits = new List<string>();

        foreach (var path in EnumerateRazorFiles(root))
        {
            var source = File.ReadAllText(path);
            foreach (var hit in RazorSourceScanner.FindMethodCallsAfterExplicitExpression(source))
            {
                var display = Path.GetRelativePath(root, path).Replace('\\', '/');
                hits.Add($"{display}:{hit.Line}  {hit.Snippet}");
            }
        }

        Assert.True(hits.Count == 0,
            "显式表达式 @(…) 后面直接跟了「.方法(」——括号只包住了前半截，后面那截会被原样拼进界面。\n" +
            "把整条表达式包进括号：@((a ?? b).ToString(fmt))，或者抽成辅助方法。\n" +
            string.Join('\n', hits));
    }

    /// <summary>
    /// <c>src</c> 下的全部页面。一个都没扫到的时候「零命中」是假的绿 ——
    /// 所以至少要认得一个确定存在的文件。
    /// </summary>
    private static IReadOnlyList<string> EnumerateRazorFiles(string root)
    {
        var taskDetail = Path.Combine("Pages", "TaskDetail.razor");

        var files = Directory
            .EnumerateFiles(Path.Combine(root, "src"), "*.razor", SearchOption.AllDirectories)
            .Where(path => !IsUnderBuildOutput(root, path))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToList();

        Assert.Contains(files, path => path.EndsWith(taskDetail, StringComparison.Ordinal));

        return files;
    }

    private static bool IsUnderBuildOutput(string root, string path) =>
        Path.GetRelativePath(root, path)
            .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(segment => segment is "bin" or "obj");

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Guanfu.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("测试得从仓库里跑：往上找不到 Guanfu.sln");
    }

    // ---- 扫描器自己 ----
    //
    // 上面那条测试只会在有人写错时才走到「命中」分支；这里保证它该响的时候响、
    // 不该响的时候不响。

    [Theory]
    [InlineData("title=\"@(evt.OccurredAt ?? evt.CreatedAt).ToLocalTime().ToString(\"yyyy-MM-dd HH:mm:ss\")\">")]
    [InlineData("<span>@(a ?? b).ToString()</span>")]
    [InlineData("<span>@(Foo(Bar(x))).Baz()</span>")]
    public void 扫描器认得出显式表达式后面跟着的方法调用(string source)
    {
        var hits = RazorSourceScanner.FindMethodCallsAfterExplicitExpression(source);

        Assert.Single(hits);
    }

    [Theory]
    // 整条表达式包进括号：括号里的引号不干扰平衡
    [InlineData("title=\"@((a ?? b).ToString(\"yyyy-MM-dd HH:mm:ss\"))\">")]
    // 不带括号的隐式表达式：调用链是完整的
    [InlineData("title=\"@UiText.AbsoluteTime(evt.OccurredAt ?? evt.CreatedAt, withSeconds: true)\">")]
    [InlineData("<td>@item.CreatedAt.ToLocalTime().ToString(\"MM-dd HH:mm\")</td>")]
    // 表达式后面跟的是字面后缀，不是方法调用
    [InlineData("<a href=\"@(task.Id).pdf\">下载</a>")]
    [InlineData("<a href=\"@(task.Id) \">下载</a>")]
    // Razor 注释里的示例代码
    [InlineData("@* 别这么写：@(a ?? b).ToString() *@")]
    // 括号配不上对的残缺写法：交给编译器报错，这里不瞎猜
    [InlineData("title=\"@(a ?? b")]
    public void 扫描器不冤枉合法写法(string source)
    {
        var hits = RazorSourceScanner.FindMethodCallsAfterExplicitExpression(source);

        Assert.Empty(hits);
    }

    [Fact]
    public void 扫描器报得出是哪一行()
    {
        const string source = "<div>\n</div>\n<span title=\"@(a).Foo()\"></span>\n";

        var hit = Assert.Single(RazorSourceScanner.FindMethodCallsAfterExplicitExpression(source));

        Assert.Equal(3, hit.Line);
        Assert.Equal("<span title=\"@(a).Foo()\"></span>", hit.Snippet);
    }
}
