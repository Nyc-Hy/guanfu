using System.Text;
using System.Text.RegularExpressions;

namespace Guanfu.Tests;

/// <summary>
/// 批处理（deploy\*.cmd，以后要是有 .bat 也一样）的写法约定：靠测试钉住，不能只写在注释里。
///
/// 外部实测报过一版启动脚本：UTF-8 的中文注释在中文 Windows 上被按 GBK 解析，碎片被当成命令。
/// cmd 是按「当时」的代码页一行一行读批处理的 —— 所以切代码页必须是第一条有效命令，中文全写在它之后。
/// 而且 cmd 执行前就处理重定向与连接符，rem 挡不住：注释里写一句「A -&gt; 跑 B」，它就真去建一个文件（名字取自 &gt; 后面那一个词）。
/// 这几条在 macOS / Linux 上没人会撞上，CI 也不跑 cmd，所以只能在这儿守。
/// </summary>
public class BatchScriptConventionTests
{
    private const string SwitchCodePage = "chcp 65001 >nul 2>&1";

    [Fact]
    public void 批处理先切代码页_注释里没有重定向与连接符_行尾是CRLF()
    {
        var root = RepoRoot();
        var files = EnumerateBatchFiles(root);

        var problems = new List<string>();

        foreach (var path in files)
        {
            var name = Path.GetRelativePath(root, path).Replace('\\', '/');
            var bytes = File.ReadAllBytes(path);

            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                problems.Add($"{name}: 带 BOM —— cmd 会把第一行读成「非命令」");
            }

            var text = Encoding.UTF8.GetString(bytes);
            if (Regex.IsMatch(text, @"(?<!\r)\n"))
            {
                problems.Add($"{name}: 有只带 LF 的行 —— 批处理要 CRLF（.gitattributes 钉着，别绕开它改文件）");
            }

            var lines = text.Split("\r\n");
            if (lines[0] != "@echo off")
            {
                problems.Add($"{name}: 第一行要是 @echo off（实际「{lines[0]}」）");
            }

            if (lines.Length < 2 || lines[1] != SwitchCodePage)
            {
                problems.Add($"{name}: 第二行要是「{SwitchCodePage}」—— 中文一律写在它之后");
            }

            for (var index = 2; index < lines.Length; index++)
            {
                var line = lines[index].TrimStart();
                var isComment = line.Equals("rem", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("rem ", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("::", StringComparison.Ordinal);

                if (isComment && line.IndexOfAny(['<', '>', '|', '&']) >= 0)
                {
                    problems.Add($"{name}:{index + 1}  注释里有重定向或连接符，cmd 照样处理：{line.Trim()}");
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join('\n', problems));
    }

    /// <summary>
    /// 仓库里的全部批处理。一个都没扫到的时候「零问题」是假的绿 ——
    /// 所以至少要认得 deploy/start.cmd。
    /// </summary>
    private static IReadOnlyList<string> EnumerateBatchFiles(string root)
    {
        var files = new[] { "*.cmd", "*.bat" }
            .SelectMany(pattern => Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
            .Where(path => !IsUnderBuildOutput(root, path))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToList();

        Assert.Contains(files, path => Path.GetFileName(path) == "start.cmd");

        return files;
    }

    private static bool IsUnderBuildOutput(string root, string path) =>
        Path.GetRelativePath(root, path)
            .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(segment => segment is "bin" or "obj" or ".git" or ".dotnet");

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
}
