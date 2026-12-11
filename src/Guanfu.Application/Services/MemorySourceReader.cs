using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Guanfu.Domain;

namespace Guanfu.Application.Services;

/// <summary>来源目录里的一个文件：相对路径（统一用 /）、大小、修改时间。</summary>
public sealed record MemorySourceFileInfo(string RelativePath, long Size, DateTimeOffset? LastWriteTime);

/// <summary>
/// 读本机文件的口子，**由宿主实现**：是不是本机、路径怎么解析是宿主的事，
/// 应用层只管同步、裁决与查询。只列普通文件（不跟随符号链接），读的时候再核一次路径边界。
/// </summary>
public interface IMemorySourceFiles
{
    /// <summary>目录在不在。在就返回解析软链之后的真实路径（绑定键），不在返回 null。</summary>
    string? ResolveDirectory(string path);

    /// <summary>
    /// 列出根目录下（含子目录，层级封顶）的普通文件，路径相对根目录。
    /// 哪些子目录读不了跟着这一次的结果一起回来 —— 不能挂在实现上：
    /// 实现是单例，两个来源同时扫描时后一个会把前一个的错误清掉，
    /// 不完整的扫描就被当成了完整的，没读到的文件会被标成「消失」。
    /// </summary>
    MemorySourceListing List(string root, int maxDepth, int maxFiles);

    /// <summary>读根目录下一个文件的全文（UTF-8）。读不到就抛 IOException，原因带在消息里。</summary>
    string ReadText(string root, string relativePath);
}

/// <summary>一次列举的结果：文件，以及这次有哪几个子目录读不了（有就说明这次列举不完整）。</summary>
public sealed record MemorySourceListing(IReadOnlyList<MemorySourceFileInfo> Files, IReadOnlyList<string> Errors);

/// <summary>读出来的一份文件内容。</summary>
public sealed record MemorySourceText(string RelativePath, string Text, DateTimeOffset? ModifiedAt);

/// <summary>
/// 来源里的一个片段：预览、收录、增量检查都按它算。同一段话在两处出现时 <see cref="Hash"/> 相同。
/// </summary>
public sealed record MemoryFragment(
    string Key,
    string RelativePath,
    string Fragment,
    string Title,
    string Body,
    MemoryKind Kind,
    string? Summary,
    string? Evidence,
    IReadOnlyList<string> EvidencePaths,
    DateTimeOffset? SourceTime,
    string Hash,
    /// <summary>
    /// 预览里跟着标题摆的那几句。null 是「用正文开头」；空串是「没有可摆的」——
    /// 一句话的条目标题就是正文，再摆一遍是同一句话。
    /// </summary>
    string? Excerpt = null);

/// <summary>这次读到的一个文件：路径、大小、修改时间与整份内容的摘要值（扫描游标记这些）。</summary>
public sealed record MemorySourceScannedFile(string RelativePath, long Size, DateTimeOffset? LastWriteTime, string ContentHash);

/// <summary>
/// 一次扫描的结果。<see cref="Complete"/> 为假表示有没读到的部分（超限、读错）——
/// 这时不能把没见到的文件当成「消失了」。
/// </summary>
public sealed record MemorySourceScan(
    IReadOnlyList<MemoryFragment> Fragments,
    IReadOnlyList<MemorySourceScannedFile> Files,
    IReadOnlyList<string> Warnings,
    bool Complete);

/// <summary>
/// 原生记忆的只读适配器共用的一部分：读文件（带边界）与几段确定性的文本解析。
/// </summary>
public static class MemorySourceReader
{
    private static readonly HashSet<string> SkippedDirectories =
        new(StringComparer.OrdinalIgnoreCase) { ".git", ".codex-baseline", "skills", "extensions", "sessions", "logs" };

    private static readonly char[] TokenSeparators =
    [
        ' ', '\t', '(', ')', ',', ';', ':', '、', '，', '。', '；', '：', '"', '“', '”', '\'', '‘', '’', '`',
        '[', ']', '<', '>', '|', '*', '=', '（', '）', '《', '》', '【', '】'
    ];

    // 标题链有时包含仓库绝对路径。逻辑出处可以带节名，本机路径只在本机预览里用。
    private static readonly Regex LocatorPath = new(@"(?:^|[\s（(\[=:`「])(?:/|~/|[A-Za-z]:[/\\]|\\\\)");

    internal static string PortableFragment(string fragment) =>
        string.Join(" › ", fragment.Split(" › ", StringSplitOptions.None).Select(part =>
            LocatorPath.IsMatch(part) ? $"位置-{MemoryRules.Hash(part)[..16]}" : part));

    /// <summary>
    /// 列出并读完读取范围里的文件，再按工具解析成片段。
    /// 文件数、单个文件、总量都封顶：超限就停下来并说明，已读的部分不冒充完整扫描。
    /// </summary>
    public static MemorySourceScan Scan(
        IMemorySourceFiles files,
        string rootKey,
        MemorySourceTool tool,
        MemorySourceScope scope,
        CancellationToken cancellationToken = default)
    {
        var warnings = new List<string>();

        // 根目录每次读文件之前再核一遍：扫描途中被换成指向别处的软链，路径边界的第二层会把根也解软链后
        // 自洽地判成「在根内」—— 那就读到授权范围之外去了。rootKey 是授权（预览）时解析好的真实路径，
        // 现在解析出来还是它自己才继续。
        bool RootStillItself()
        {
            string? real;
            try
            {
                real = files.ResolveDirectory(rootKey);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                real = null;
            }

            return real is not null
                   && string.Equals(real, rootKey, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }

        if (!RootStillItself())
        {
            return new MemorySourceScan([], [], ["来源目录在扫描途中被重新指向了（软链或换了位置）：这次不读，请重新确认这个来源。"], Complete: false);
        }

        MemorySourceListing listing;
        try
        {
            listing = files.List(rootKey, MemoryRules.SourceMaxDepth, MemoryRules.SourceMaxFiles + 1);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 根目录本身读不了（比如扫描途中被换成了指向别处的软链）：这次什么都不算完整
            return new MemorySourceScan([], [], [$"目录读不了：{ex.Message}"], Complete: false);
        }

        var listed = listing.Files;
        if (listing.Errors.Count > 0)
        {
            // 有子目录读不了：这次列举不完整，没见到的文件不能当成「消失了」
            warnings.AddRange(listing.Errors.Select(error => $"有目录读不了：{error}"));
        }

        if (listed.Count > MemoryRules.SourceMaxFiles)
        {
            listed = listed.Take(MemoryRules.SourceMaxFiles).ToList();
            warnings.Add($"目录里的文件超过 {MemoryRules.SourceMaxFiles} 个，只看了前面这些。");
        }

        var texts = new List<MemorySourceText>();
        var seen = new List<MemorySourceScannedFile>();
        long total = 0;
        var complete = warnings.Count == 0;

        foreach (var file in listed.Where(file => IsWanted(file.RelativePath, tool, scope)))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (file.Size > MemoryRules.SourceMaxFileBytes)
            {
                warnings.Add($"{file.RelativePath} 太大（{file.Size / 1024} KB），没读。");
                complete = false;
                continue;
            }

            if (total + file.Size > MemoryRules.SourceMaxTotalBytes)
            {
                warnings.Add($"读到 {file.RelativePath} 时总量超过上限，后面的没读。");
                complete = false;
                break;
            }

            if (!RootStillItself())
            {
                warnings.Add("来源目录在扫描途中被重新指向了（软链或换了位置）：后面的没读，请重新确认这个来源。");
                complete = false;
                break;
            }

            string text;
            try
            {
                text = files.ReadText(rootKey, file.RelativePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"{file.RelativePath} 读不了：{ex.Message}");
                complete = false;
                continue;
            }

            total += file.Size;
            seen.Add(new MemorySourceScannedFile(file.RelativePath, file.Size, file.LastWriteTime, MemoryRules.Hash(text)));
            texts.Add(new MemorySourceText(file.RelativePath, text, file.LastWriteTime));
        }

        // 解析器认不出的输入不该掀掉整轮扫描：一个坏文件只丢它自己，这一轮算不完整（没解析出的片段不算「消失了」）。
        // Codex 的解析是一份文件一份文件各自走的，可以逐份兜住；Claude 的解析要用索引对着主题文件，只能整份兜。
        var parsed = new List<MemoryFragment>();
        if (tool == MemorySourceTool.Codex)
        {
            foreach (var text in texts)
            {
                try
                {
                    parsed.AddRange(CodexMemoryParser.Parse([text], warnings));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    warnings.Add($"{text.RelativePath} 认不出结构，没解析：{ex.Message}");
                    complete = false;
                }
            }
        }
        else
        {
            try
            {
                parsed.AddRange(ClaudeMemoryParser.Parse(texts, scope, warnings));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                warnings.Add($"有文件认不出结构，这一轮没解析出片段：{ex.Message}");
                parsed.Clear();
                complete = false;
            }
        }

        // 一段比一条记忆的正文上限还长：不截断（截出来的是半句话），列出来让人在来源里拆小
        var tooLong = parsed.Where(fragment => fragment.Body.Length > MemoryRules.BodyMaxLength).ToList();
        if (tooLong.Count > 0)
        {
            parsed = parsed.Where(fragment => fragment.Body.Length <= MemoryRules.BodyMaxLength).ToList();
            warnings.Add(
                $"有 {tooLong.Count} 段超过 {MemoryRules.BodyMaxLength} 字（如「{tooLong[0].Title}」），没列进来 —— 在来源里拆小一点再同步。");
        }

        var fragments = Disambiguate(parsed.Select(fragment => fragment with { Key = NormalizeKey(fragment.Key) }).ToList());

        if (fragments.Count == 0 && warnings.Count == 0)
        {
            warnings.Add(tool == MemorySourceTool.Codex
                ? "这个目录里没认出 Codex 的记忆文件（memory_summary.md、MEMORY.md、rollout_summaries）。"
                : "这个目录里没有读得出正文的笔记。");
        }

        return new MemorySourceScan(fragments, seen, warnings, complete);
    }

    /// <summary>
    /// 键里标题那一段封顶 200 字：它要进唯一索引，一整行长标题不该把键撑得老长。
    /// 超了不能直接截断 —— 同一节里两条长条目前 200 字一样的话会撞成一个键，截掉的那截用整段的摘要值顶上。
    /// </summary>
    private static string NormalizeKey(string key)
    {
        var hash = key.IndexOf('#');
        if (hash < 0)
        {
            return key;
        }

        var title = key[(hash + 1)..];
        return title.Length <= 200 ? key : $"{key[..(hash + 1)]}{title[..160]}…{MemoryRules.Hash(title)[..8]}";
    }

    /// <summary>
    /// 片段的键按「文件 + 标题」定：改了正文键不变（才算「来源变了」），换了标题才算另一段。
    /// 同一份文件里标题重名时给后面的补上行号，免得两段撞成一个键。
    /// </summary>
    private static IReadOnlyList<MemoryFragment> Disambiguate(IReadOnlyList<MemoryFragment> fragments)
    {
        var duplicated = fragments.GroupBy(f => f.Key, StringComparer.Ordinal).Where(g => g.Count() > 1)
            .Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        if (duplicated.Count == 0)
        {
            return fragments;
        }

        var lines = new Dictionary<string, int>(StringComparer.Ordinal);
        return fragments.Select(f =>
        {
            if (!duplicated.Contains(f.Key))
            {
                return f;
            }

            lines[f.Key] = lines.GetValueOrDefault(f.Key) + 1;
            return f with { Key = $"{f.Key}@{lines[f.Key]}" };
        }).ToList();
    }

    /// <summary>这次的读取范围包不包含这个文件。目录名只当线索，真正的边界是这里认的文件名与范围。</summary>
    public static bool IsWanted(string relativePath, MemorySourceTool tool, MemorySourceScope scope)
    {
        if (!relativePath.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var segments = relativePath.Split('/');
        if (segments.Any(segment => segment.StartsWith('.') || SkippedDirectories.Contains(segment)))
        {
            return false;
        }

        var name = segments[^1];
        if (tool == MemorySourceTool.Claude)
        {
            // 索引与主题文件都在最上面一两层
            return segments.Length <= 2;
        }

        if (segments.Length == 1 && (name.Equals("memory_summary.md", StringComparison.OrdinalIgnoreCase)
                                      || name.Equals("MEMORY.md", StringComparison.OrdinalIgnoreCase)))
        {
            return scope.HasFlag(MemorySourceScope.Summaries);
        }

        if (segments.Length == 2 && segments[0].Equals("rollout_summaries", StringComparison.OrdinalIgnoreCase))
        {
            return scope.HasFlag(MemorySourceScope.Rollouts);
        }

        if (segments.Length == 1 && name.Equals("raw_memories.md", StringComparison.OrdinalIgnoreCase))
        {
            return scope.HasFlag(MemorySourceScope.RawNotes);
        }

        return scope.HasFlag(MemorySourceScope.OtherNotes);
    }

    /// <summary>
    /// 找出一段文字里像本机目录的词（`/Users/…`、`~/…`、`C:\…`）。只切词、不判断 ——
    /// 它是不是某个项目的仓库，由服务层按仓库绑定去比。网址不算。
    /// </summary>
    public static IReadOnlyList<string> ExtractPaths(string text)
    {
        var found = new List<string>();
        var token = new StringBuilder();

        for (var i = 0; i <= text.Length; i++)
        {
            var c = i < text.Length ? text[i] : ' ';

            // `https://…`：整个词是网址，吃到空白为止，丢掉
            if (c == ':' && i + 2 < text.Length && text[i + 1] == '/' && text[i + 2] == '/')
            {
                while (i < text.Length && !char.IsWhiteSpace(text[i]))
                {
                    i++;
                }

                token.Clear();
                continue;
            }

            // `C:\…` 的冒号是路径的一部分，不是分隔符
            var driveColon = c == ':' && token.Length == 1 && char.IsAsciiLetter(token[0])
                             && i + 1 < text.Length && (text[i + 1] == '\\' || text[i + 1] == '/');
            // 换行也是分隔：不然行尾的目录会把下一行的词一起吞进去
            if (!driveColon && (TokenSeparators.Contains(c) || char.IsWhiteSpace(c)))
            {
                var candidate = token.ToString().TrimEnd('.', '”', '"');
                token.Clear();
                if (LooksLikeDirectory(candidate) && !found.Contains(candidate, StringComparer.Ordinal))
                {
                    found.Add(candidate);
                    if (found.Count >= 8)
                    {
                        break;
                    }
                }

                continue;
            }

            if (i < text.Length)
            {
                token.Append(c);
            }
        }

        return found;
    }

    private static bool LooksLikeDirectory(string token) =>
        token.Length > 4
        && !token.Contains("://", StringComparison.Ordinal)
        && !token.Contains('#')
        && (token.StartsWith("~/", StringComparison.Ordinal)
            || token[0] == '/' && token.CountCharacter('/') >= 3
            || token.Length > 3 && char.IsAsciiLetter(token[0]) && token[1] == ':' && token[2] is '\\' or '/');

    /// <summary>统一行尾、去掉行尾空白与首尾的空行：内容摘要值按它算，换行风格不同不算「变了」。</summary>
    public static string NormalizeText(string text)
    {
        var builder = new StringBuilder(text.Length);
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            builder.Append(line.TrimEnd()).Append('\n');
        }

        return builder.ToString().Trim('\n');
    }

    /// <summary>ATX 标题（`## 标题`）。围栏代码块里的不算。</summary>
    internal static bool TryHeading(string line, out int level, out string title)
    {
        level = 0;
        title = string.Empty;
        var trimmed = line.TrimStart();
        if (trimmed.Length < 2 || trimmed[0] != '#')
        {
            return false;
        }

        var hashes = 0;
        while (hashes < trimmed.Length && trimmed[hashes] == '#')
        {
            hashes++;
        }

        if (hashes > 6 || hashes >= trimmed.Length || !char.IsWhiteSpace(trimmed[hashes]))
        {
            return false;
        }

        level = hashes;
        title = trimmed[(hashes + 1)..].Trim();
        return true;
    }

    /// <summary>围栏代码块的开 / 关（``` 或 ~~~）：里面的 `#` 是注释，不是标题。</summary>
    internal static bool IsFence(string line)
    {
        var trimmed = line.TrimStart();
        return trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal);
    }

    /// <summary>
    /// 文件头的 YAML（第一行是 ---，到下一个 --- 为止），拍平成一层：`metadata:` 下的 `type` 记成 `metadata.type`。
    /// 生成的笔记只用得到这种一两层的写法；不引一个 YAML 解析器，也不猜更复杂的结构。
    /// </summary>
    internal static IReadOnlyDictionary<string, string> ParseFrontMatter(string text, out string body)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var end = lines.Length > 0 && lines[0].Trim() == "---" ? Array.FindIndex(lines, 1, line => line.Trim() is "---" or "...") : -1;
        body = end < 0 ? text : string.Join('\n', lines.Skip(end + 1));
        if (end < 0)
        {
            return map;
        }

        string? block = null;
        for (var i = 1; i < end; i++)
        {
            var line = lines[i];
            var colon = line.IndexOf(':');
            if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith('#') || colon <= 0)
            {
                continue;
            }

            var indented = char.IsWhiteSpace(line[0]);
            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim().Trim('"', '\'');
            if (key.Length == 0 || value.Length == 0)
            {
                block = indented ? block : key;
                continue;
            }

            map[indented && block is not null ? $"{block}.{key}" : key] = value;
        }

        return map;
    }

    /// <summary>生成文件开头的 `key: value` 行（rollout 摘要的 thread_id / cwd / updated_at …），从正文里摘出去。</summary>
    internal static (IReadOnlyDictionary<string, string> Header, string Body) SplitHeader(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var index = 0;
        while (index < lines.Length)
        {
            var line = lines[index];
            var colon = line.IndexOf(':');
            var isPair = colon > 0 && line[..colon].All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
            if (!isPair)
            {
                break;
            }

            map[line[..colon]] = line[(colon + 1)..].Trim();
            index++;
        }

        return (map, string.Join('\n', lines.Skip(index)));
    }

    internal static bool TryReadTime(string? text, out DateTimeOffset time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var candidate = text.Trim().Trim('"', '\'');
        if (DateTimeOffset.TryParse(candidate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out time))
        {
            return true;
        }

        return false;
    }

    internal static string Clip(string? text, int max)
    {
        var value = (text ?? string.Empty).Trim();
        return value.Length <= max ? value : value[..max];
    }

    /// <summary>标题里像本机目录的（`/Users/… — Guanfu`）：摘要按项目分节时，节标题就是归属证据。</summary>
    internal static string? PathInHeading(string title)
    {
        // “目录 — 项目名”明确标出了目录边界，可以包含空格，也可以是 /repo 这样的浅目录。
        var separator = title.IndexOf(" — ", StringComparison.Ordinal);
        if (separator > 0)
        {
            var path = title[..separator].Trim();
            if ((path.StartsWith('/') && !path.StartsWith("//", StringComparison.Ordinal))
                || LooksLikeDirectory(path))
            {
                return path;
            }
        }

        var head = title.Split(' ')[0];
        return LooksLikeDirectory(head) ? head : null;
    }

    /// <summary>按标题里的词粗分类型。分错了人在确认时改 —— 观复不调模型，不做语义判断。</summary>
    internal static MemoryKind KindOf(string? title)
    {
        var text = title ?? string.Empty;
        if (Contains(text, "Failure", "失败", "坑", "踩", "教训", "do differently"))
        {
            return MemoryKind.Pitfall;
        }

        if (Contains(text, "preference", "Profile", "Tips", "偏好", "习惯"))
        {
            return MemoryKind.Preference;
        }

        if (Contains(text, "decision", "决策", "决定"))
        {
            return MemoryKind.Decision;
        }

        if (Contains(text, "reference", "参考"))
        {
            return MemoryKind.Reference;
        }

        return MemoryKind.Practice;
    }

    /// <summary>Claude 文件头的 type：user / feedback / project / reference。</summary>
    internal static MemoryKind KindOfType(string? type)
    {
        if (string.Equals(type, "user", StringComparison.OrdinalIgnoreCase))
        {
            return MemoryKind.Preference;
        }

        if (string.Equals(type, "project", StringComparison.OrdinalIgnoreCase))
        {
            return MemoryKind.Decision;
        }

        if (string.Equals(type, "reference", StringComparison.OrdinalIgnoreCase))
        {
            return MemoryKind.Reference;
        }

        return MemoryKind.Practice;
    }

    internal static string FirstLine(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0 && !trimmed.StartsWith('#'))
            {
                return trimmed.TrimStart('-', '*', ' ').Trim();
            }
        }

        return string.Empty;
    }

    private static int CountCharacter(this string text, char value)
    {
        var count = 0;
        foreach (var c in text)
        {
            if (c == value)
            {
                count++;
            }
        }

        return count;
    }

    private static bool Contains(string text, params string[] words) =>
        words.Any(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// 按 ATX 标题切出来的章节树。每一节记着自己那一行标题在哪、到哪一行为止 ——
/// 正文是这两行之间的原文，**子节的内容也算在里面**（按项目分的节下面还有日期小标题，
/// 只取父节自己那几行的话整段都是空的）。
/// </summary>
internal sealed class Outline
{
    private Outline(string[] lines)
    {
        Lines = lines;
    }

    private string[] Lines { get; }

    public List<Section> Roots { get; } = [];

    public static Outline Build(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var outline = new Outline(lines);
        var stack = new Stack<Section>();
        var fenced = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (MemorySourceReader.IsFence(line))
            {
                fenced = !fenced;
                continue;
            }

            if (fenced || !MemorySourceReader.TryHeading(line, out var level, out var title))
            {
                continue;
            }

            // 这一节到此为止；同级或更浅的节也一起收口
            while (stack.Count > 0 && stack.Peek().Level >= level)
            {
                stack.Pop().EndLine = i;
            }

            var section = new Section(outline, level, title, i);
            (stack.Count > 0 ? stack.Peek().Children : outline.Roots).Add(section);
            stack.Push(section);
        }

        while (stack.Count > 0)
        {
            stack.Pop().EndLine = lines.Length;
        }

        SetParents(outline.Roots, null);
        return outline;

        static void SetParents(List<Section> sections, Section? parent)
        {
            foreach (var section in sections)
            {
                section.Parent = parent;
                SetParents(section.Children, section);
            }
        }
    }

    /// <summary>所有节（含子节），按出现的先后。</summary>
    public IEnumerable<Section> All() => Roots.SelectMany(root => root.ThisAndDescendants());

    /// <summary>
    /// 把几行按顶层列表项切开，缩进的续行跟着自己那一条。列表前面有不带项目符号的正文时返回空表 ——
    /// 那不是一组并列的条目，整节算一段，不硬切。
    /// </summary>
    public static List<string> SplitTopLevelItems(IReadOnlyList<string> lines)
    {
        var items = new List<string>();
        List<string>? current = null;
        var fenced = false;
        foreach (var line in lines)
        {
            var fence = MemorySourceReader.IsFence(line);
            if (fence)
            {
                fenced = !fenced;
            }
            else if (!fenced && IsItemStart(line))
            {
                if (current is not null)
                {
                    items.Add(MemorySourceReader.NormalizeText(string.Join('\n', current)));
                }

                current = [];
            }

            if (current is null)
            {
                if (line.Trim().Length > 0 && !fence)
                {
                    return [];
                }

                continue;
            }

            current.Add(line);
        }

        if (current is not null)
        {
            items.Add(MemorySourceReader.NormalizeText(string.Join('\n', current)));
        }

        return items;
    }

    /// <summary>顶格的列表项（`- `、`* `、`+ `、`1. `）。缩进的是上一条的续行。</summary>
    public static bool IsItemStart(string line)
    {
        if (line.Length < 2 || char.IsWhiteSpace(line[0]))
        {
            return false;
        }

        if (line[0] is '-' or '*' or '+')
        {
            return char.IsWhiteSpace(line[1]);
        }

        var digits = 0;
        while (digits < line.Length && char.IsAsciiDigit(line[digits]))
        {
            digits++;
        }

        return digits is > 0 and < 4 && digits + 1 < line.Length && line[digits] is '.' or ')' && char.IsWhiteSpace(line[digits + 1]);
    }

    public sealed class Section(Outline outline, int level, string title, int startLine)
    {
        public int Level { get; } = level;
        public string Title { get; } = title;
        public int StartLine { get; } = startLine;
        public int EndLine { get; set; }
        public Section? Parent { get; set; }
        public List<Section> Children { get; } = [];

        /// <summary>这一节标题下面的正文，含子节的标题与内容。</summary>
        public string Body()
        {
            var own = new List<string>();
            for (var i = StartLine + 1; i < EndLine; i++)
            {
                own.Add(outline.Lines[i]);
            }

            return MemorySourceReader.NormalizeText(string.Join('\n', own));
        }

        /// <summary>这一节自己那几行的原文：标题下面、第一个子节标题之前。</summary>
        public IReadOnlyList<string> OwnLines()
        {
            var end = Children.Count > 0 ? Children[0].StartLine : EndLine;
            return outline.Lines.AsMemory(StartLine + 1, Math.Max(0, end - StartLine - 1)).ToArray();
        }

        /// <summary>这一节自己那几行的正文，不含子节。</summary>
        public string OwnBody() => MemorySourceReader.NormalizeText(string.Join('\n', OwnLines()));

        public IEnumerable<Section> ThisAndDescendants()
        {
            yield return this;
            foreach (var child in Children)
            {
                foreach (var section in child.ThisAndDescendants())
                {
                    yield return section;
                }
            }
        }
    }
}
