using System.Text.RegularExpressions;
using Guanfu.Domain;

namespace Guanfu.Application.Services;

/// <summary>
/// Codex 的本地记忆。新（memories_v2）旧（memories）两种目录的内部布局官方都不承诺 ——
/// 这里只认结构线索：
/// - 摘要文件按标题分节。叶子节里是一组条目就一条一段（每条经验各自成段，标题是那一条，不是项目名）；
///   是一段话就整节一段；
/// - `# Task Group` 是分组：它自己那几行（scope / applies_to，适用的范围）带上各个任务的标题算一段；
///   任务节下面只有索引（指向会话摘要、列关键词），不单独成段；
/// - 归属证据自己没有就往上看：节标题里的目录、分组头上的 `applies_to: cwd=…`、任务索引里的 `cwd=…`，
///   管的都是它下面所有的条目 —— `Reusable knowledge` 里的条目自己是不带路径的；
/// - rollout 摘要一个会话一份，开头几行是 `key: value`（cwd、updated_at …），有 `## Task` 就按节切；
/// - 认不出结构的文件在「其它笔记」范围里按整份预览，不猜。
///
/// 一个摘要目录里常混着好几个项目的内容：所以每个片段都带着证据（见 <see cref="MemoryFragment.EvidencePaths"/>），
/// 归不归这个项目由服务层按仓库绑定比、最终由人选。原始聊天、终端日志、账号配置这些不在读取范围里。
/// </summary>
public static class CodexMemoryParser
{
    private static readonly HashSet<string> SummaryNames =
        new(StringComparer.OrdinalIgnoreCase) { "memory_summary.md", "MEMORY.md", "raw_memories.md" };

    /// <summary>`## Task N` 下面的这两节是索引（指向会话摘要、列关键词），不是经验本身。</summary>
    private static readonly HashSet<string> IndexHeadings =
        new(StringComparer.OrdinalIgnoreCase) { "rollout_summary_files", "keywords" };

    private static readonly Regex TaskHeading = new(@"^Task\s+\d+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>任务索引里写的是 `rollout_summaries/… (cwd=/Users/…, rollout_path=/Users/…/.codex/sessions/…)`：只有 cwd 是工作目录。</summary>
    private static readonly Regex CwdValue = new(@"\bcwd=([^\s,;)]+)", RegexOptions.Compiled);

    public static IReadOnlyList<MemoryFragment> Parse(IReadOnlyList<MemorySourceText> texts, List<string> warnings)
    {
        var fragments = new List<MemoryFragment>();
        foreach (var text in texts)
        {
            if (text.RelativePath.StartsWith("rollout_summaries/", StringComparison.OrdinalIgnoreCase))
            {
                fragments.AddRange(SplitRollout(text));
            }
            else if (SummaryNames.Contains(Path.GetFileName(text.RelativePath)))
            {
                fragments.AddRange(SplitSummary(text));
            }
            else
            {
                fragments.AddRange(SplitWholeFile(text));
            }
        }

        return fragments;
    }

    private static IEnumerable<MemoryFragment> SplitSummary(MemorySourceText file)
    {
        var outline = Outline.Build(file.Text);
        var fragments = outline.Roots.SelectMany(root => Walk(file, root)).ToList();

        // 一段都没切出来（整篇没有标题，或者只有标题没有内容）：官方不承诺布局，
        // 这时整份预览给人看、给人选，而不是当作「这个目录里没认出记忆文件」整个丢掉。
        return fragments.Count > 0 ? fragments : SplitWholeFile(file);
    }

    /// <summary>
    /// 摘要文件按节走：
    /// - 叶子节自己那几行是一组条目就按条切，一条一段；是一段话就整节一段；
    /// - 有子节的往下走。它自己那几行是内容（分组的 scope / applies_to）才单独成一段，
    ///   下面各个任务的标题并进这一段。
    /// </summary>
    private static IEnumerable<MemoryFragment> Walk(MemorySourceText file, Outline.Section section)
    {
        var own = section.OwnBody();

        if (section.Children.Count == 0)
        {
            var items = Outline.SplitTopLevelItems(section.OwnLines());
            if (items.Count == 0)
            {
                if (own.Length > 0)
                {
                    yield return SectionFragment(file, section, own, item: null);
                }
            }
            else
            {
                foreach (var item in items)
                {
                    yield return SectionFragment(file, section, item, item);
                }
            }

            yield break;
        }

        if (IsTaskSection(section))
        {
            foreach (var fragment in WalkTaskSection(file, section, own))
            {
                yield return fragment;
            }

            yield break;
        }

        var tasks = section.Children.Where(IsTaskSection).ToList();
        if (tasks.Count > 0 || own.Length > 0 && OwnBodyIsContent(own))
        {
            yield return GroupFragment(file, section, own, tasks);
        }

        foreach (var child in section.Children)
        {
            var fragments = IsTaskSection(child) ? WalkTaskSection(file, child, child.OwnBody()) : Walk(file, child);
            foreach (var fragment in fragments)
            {
                yield return fragment;
            }
        }
    }

    /// <summary>任务节：索引不成段，标题由上一级并进分组那一段；它自己那几行与索引之外的子节照常成段。</summary>
    private static IEnumerable<MemoryFragment> WalkTaskSection(MemorySourceText file, Outline.Section section, string own)
    {
        if (section.Parent is null)
        {
            // 最高一级的任务节没有可并的分组：自己就是一段
            yield return GroupFragment(file, section, own.Length > 0 ? own : "- " + section.Title, []);
            yield break;
        }

        if (own.Length > 0)
        {
            yield return SectionFragment(file, section, own, item: null);
        }

        foreach (var child in section.Children.Where(child => !IsIndex(child)))
        {
            foreach (var fragment in Walk(file, child))
            {
                yield return fragment;
            }
        }
    }

    /// <param name="item">叶子节里的一个条目（列表项 + 它的续行）；整节一段时为 null。</param>
    private static MemoryFragment SectionFragment(MemorySourceText file, Outline.Section section, string body, string? item)
    {
        var title = item is null ? HeadingTitle(section) : ItemTitle(item);
        var headings = HeadingPath(section);
        var key = item is null ? $"{file.RelativePath}#{headings}" : $"{file.RelativePath}#{headings} › {title}";
        var paths = EvidencePaths(section, body);
        // 一句话的条目标题就是正文：摘要留空，免得清单里同一句话摆两遍
        var single = item is not null && !body.Contains('\n') && title == body.TrimStart('-', ' ').Trim();
        var locator = item is null
            ? $"「{MemorySourceReader.Clip(section.Title, 60)}」一节"
            : $"「{MemorySourceReader.Clip(LocatorPath(section), 80)}」下的一条";

        return new MemoryFragment(
            key,
            file.RelativePath,
            locator,
            MemorySourceReader.Clip(title, MemoryRules.TitleMaxLength),
            body,
            MemorySourceReader.KindOf($"{section.Title} {title}"),
            single ? null : MemorySourceReader.Clip(Describe(body), MemoryRules.SummaryMaxLength),
            paths.FirstOrDefault(),
            paths,
            file.ModifiedAt,
            MemoryRules.Hash(body),
            // 条目的标题就是它的第一行：预览里跟在后面的是剩下的几行（desc、learnings）
            single ? string.Empty : item is null ? null : item[(item.IndexOf('\n') + 1)..].Trim());
    }

    /// <summary>分组自己那几行（适用的范围）带上它下面各个任务的标题：一段。</summary>
    private static MemoryFragment GroupFragment(
        MemorySourceText file, Outline.Section section, string own, IReadOnlyList<Outline.Section> tasks)
    {
        var lines = tasks.Select(task => "- " + MemorySourceReader.Clip(task.Title, MemoryRules.TitleMaxLength)).ToList();
        if (own.Length > 0)
        {
            lines.Insert(0, own);
        }

        var body = string.Join('\n', lines);
        var title = MemorySourceReader.Clip(StripPrefix(section.Title, "Task Group:"), MemoryRules.TitleMaxLength);
        var paths = new List<string>();
        paths.AddRange(MemorySourceReader.ExtractPaths(own));
        foreach (var task in tasks)
        {
            paths.AddRange(MemorySourceReader.ExtractPaths(task.OwnBody()));
            foreach (var index in task.Children.Where(IsIndex))
            {
                paths.AddRange(CwdOf(index.OwnBody()));
            }
        }

        paths = paths.Distinct(StringComparer.Ordinal).ToList();

        return new MemoryFragment(
            $"{file.RelativePath}#{HeadingPath(section)}",
            file.RelativePath,
            $"「{MemorySourceReader.Clip(StripPrefix(section.Title, "Task Group:"), 60)}」分组",
            title,
            body,
            MemorySourceReader.KindOf(title),
            MemorySourceReader.Clip(Describe(body), MemoryRules.SummaryMaxLength),
            paths.FirstOrDefault(),
            paths,
            file.ModifiedAt,
            MemoryRules.Hash(body));
    }

    /// <summary>
    /// 分组自己那几行是不是一段内容：`scope:` / `applies_to:` 是这个分组适用的范围（经验的一部分），列表也是；
    /// 其余要认得出成段的文字。单独一行说明、`key: value` 的元信息不成段 —— 证据仍然从里面取。
    /// </summary>
    private static bool OwnBodyIsContent(string own)
    {
        var prose = 0;
        foreach (var line in own.Split('\n'))
        {
            var text = line.Trim();
            if (text.Length == 0 || text is "---" or "***")
            {
                continue;
            }

            if (Outline.IsItemStart(line) || text.StartsWith("scope:", StringComparison.OrdinalIgnoreCase)
                                           || text.StartsWith("applies_to:", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!IsMetadata(text))
            {
                prose++;
            }
        }

        return prose >= 2;
    }

    private static IEnumerable<string> CwdOf(string text) =>
        CwdValue.Matches(text).Select(match => match.Groups[1].Value);

    private static bool IsMetadata(string text)
    {
        var colon = text.IndexOf(':');
        return colon > 0 && text[..colon].All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
    }

    /// <summary>
    /// 归属证据，从硬到软：
    /// - 节标题里的目录（`### /Users/…/workbench — Guanfu`）—— 这一节就是按项目分的；
    /// - 上面各级写的：分组头上的 `applies_to: cwd=…`、任务索引里的 `cwd=…`、线程开头的 `cwd: …` ——
    ///   管的是它下面所有的条目；
    /// - 都没有，才看正文里提到的目录。
    ///
    /// 正文里提到的目录排在最后是有意的：`Reusable knowledge` 的条目常顺带写到临时目录、别的仓库，
    /// 那只是内容，不代表这条经验是别的项目里得出的。
    /// </summary>
    private static IReadOnlyList<string> EvidencePaths(Outline.Section section, string body)
    {
        var heading = MemorySourceReader.PathInHeading(section.Title);
        if (heading is not null)
        {
            return Paths(heading, body);
        }

        for (var ancestor = section.Parent; ancestor is not null; ancestor = ancestor.Parent)
        {
            var declared = Paths(MemorySourceReader.PathInHeading(ancestor.Title), ancestor.OwnBody());
            foreach (var task in ancestor.Children.Where(IsTaskSection))
            {
                declared.AddRange(MemorySourceReader.ExtractPaths(task.OwnBody()));
                foreach (var index in task.Children.Where(IsIndex))
                {
                    declared.AddRange(CwdOf(index.OwnBody()));
                }
            }

            if (declared.Count > 0)
            {
                return declared.Distinct(StringComparer.Ordinal).ToList();
            }
        }

        return MemorySourceReader.ExtractPaths(body);
    }

    private static List<string> Paths(string? heading, string text)
    {
        var paths = new List<string>();
        if (heading is not null)
        {
            paths.Add(heading);
        }

        paths.AddRange(MemorySourceReader.ExtractPaths(text));
        return paths.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// 条目的第一行去掉项目符号。后面跟着一串关键词的（`标题: A, B, C`）只取标题 ——
    /// 关键词是 Codex 自己加的索引，常常在变，不该让一条经验因为多了个词就变成另一段。
    /// </summary>
    internal static string ItemTitle(string item)
    {
        var line = MemorySourceReader.FirstLine(item);
        var colon = line.IndexOf(": ", StringComparison.Ordinal);
        return colon > 0 && LooksLikeKeywords(line[(colon + 2)..]) ? line[..colon].Trim() : line;
    }

    private static bool LooksLikeKeywords(string tail)
    {
        var parts = tail.Split(", ");
        if (parts.Length < 3)
        {
            return false;
        }

        // 关键词多半是没有空格的短词（db_query、Mcp-Session-Id），偶尔带空格（artifact revision）；一句话不会大半是这样
        var bare = parts.Count(part => part.Length <= 40 && !part.Any(char.IsWhiteSpace));
        return bare * 2 >= parts.Length;
    }

    /// <summary>摘要：条目自己写了 `desc:`（分组是 `scope:`）就用它，没有就取第一行。</summary>
    internal static string Describe(string body)
    {
        foreach (var line in body.Split('\n'))
        {
            var text = line.Trim().TrimStart('-', ' ').Trim();
            foreach (var label in new[] { "desc:", "scope:" })
            {
                if (text.StartsWith(label, StringComparison.OrdinalIgnoreCase) && text.Length > label.Length)
                {
                    return text[label.Length..].Trim();
                }
            }
        }

        return MemorySourceReader.FirstLine(body);
    }

    /// <summary>整节一段时的标题：节标题里的目录换成项目名，上一级是分组就带上分组名。</summary>
    private static string HeadingTitle(Outline.Section section)
    {
        var display = MemorySourceReader.PathInHeading(section.Title) is null ? section.Title : TitleOfPathHeading(section.Title);
        var group = section.Parent is { Level: 1 } ? StripPrefix(section.Parent.Title, "Task Group:") : null;
        return group is null ? display : $"{group} › {display}";
    }

    /// <summary>给人看的出处：从外到内的节标题全写上（日期也在里面 —— 它说的是哪一天的事）。</summary>
    private static string LocatorPath(Outline.Section section)
    {
        var parts = new List<string>();
        for (var current = section; current is not null; current = current.Parent)
        {
            parts.Insert(0, current.Title);
        }

        return string.Join(" › ", parts);
    }

    /// <summary>键里从外到内的节标题。日期小标题不算 —— 条目换了日期不该变成另一段。</summary>
    private static string HeadingPath(Outline.Section section)
    {
        var parts = new List<string>();
        for (var current = section; current is not null; current = current.Parent)
        {
            if (!IsDateHeading(current.Title))
            {
                parts.Insert(0, current.Title);
            }
        }

        return string.Join(" › ", parts);
    }

    private static bool IsDateHeading(string title) =>
        title.Length is 7 or 10 && title[4] == '-' && title.Where((c, i) => i != 4 && i != 7).All(char.IsAsciiDigit);

    /// <summary>任务节：标题是 `Task N`，下面带索引节。</summary>
    private static bool IsTaskSection(Outline.Section section) =>
        TaskHeading.IsMatch(section.Title) && section.Children.Any(IsIndex);

    private static bool IsIndex(Outline.Section section) => IndexHeadings.Contains(section.Title);

    private static IEnumerable<MemoryFragment> SplitRollout(MemorySourceText file)
    {
        var (header, rest) = MemorySourceReader.SplitHeader(file.Text);
        var outline = Outline.Build(rest);
        var cwd = header.GetValueOrDefault("cwd");
        var time = MemorySourceReader.TryReadTime(header.GetValueOrDefault("updated_at"), out var updated) ? updated : file.ModifiedAt;
        var title = outline.Roots.FirstOrDefault() is { Level: 1 } root ? root.Title : StripTimestamp(file.RelativePath);

        var tasks = outline.All().Where(section => section.Level == 2).ToList();
        if (tasks.Count == 0)
        {
            var body = MemorySourceReader.NormalizeText(rest);
            if (body.Length > 0)
            {
                yield return Make(file, title, "整份摘要", title, body, cwd, time);
            }

            yield break;
        }

        foreach (var task in tasks)
        {
            var body = task.Body();
            if (body.Length > 0)
            {
                yield return Make(file, task.Title, $"「{MemorySourceReader.Clip(task.Title, 60)}」一节", $"{title} › {task.Title}", body, cwd, time);
            }
        }
    }

    private static MemoryFragment Make(
        MemorySourceText file, string keyPart, string locator, string title, string body, string? cwd, DateTimeOffset? time)
    {
        // 头部写了 `cwd:` 但没给值：空串不算证据路径（拿它去比对仓库绑定会越界）
        var cleanCwd = string.IsNullOrWhiteSpace(cwd) ? null : cwd.Trim();
        var paths = MemorySourceReader.ExtractPaths(body);
        var evidencePaths = cleanCwd is null ? paths : paths.Prepend(cleanCwd).Distinct(StringComparer.Ordinal).ToList();
        return new MemoryFragment(
            $"{file.RelativePath}#{keyPart}",
            file.RelativePath,
            locator,
            MemorySourceReader.Clip(title, MemoryRules.TitleMaxLength),
            body,
            MemorySourceReader.KindOf(title),
            MemorySourceReader.Clip(MemorySourceReader.FirstLine(body), MemoryRules.SummaryMaxLength),
            cleanCwd,
            evidencePaths,
            time,
            MemoryRules.Hash(body));
    }

    private static IEnumerable<MemoryFragment> SplitWholeFile(MemorySourceText file)
    {
        var body = MemorySourceReader.NormalizeText(file.Text);
        if (body.Length == 0)
        {
            yield break;
        }

        var roots = Outline.Build(file.Text).Roots;
        var title = roots.FirstOrDefault() is { Level: 1 } root ? root.Title : Path.GetFileNameWithoutExtension(file.RelativePath);
        yield return new MemoryFragment(
            $"{file.RelativePath}#整份",
            file.RelativePath,
            "整份文件（认不出结构）",
            MemorySourceReader.Clip(title, MemoryRules.TitleMaxLength),
            body,
            MemorySourceReader.KindOf(title),
            MemorySourceReader.Clip(MemorySourceReader.FirstLine(body), MemoryRules.SummaryMaxLength),
            null,
            MemorySourceReader.ExtractPaths(body),
            file.ModifiedAt,
            MemoryRules.Hash(body));
    }

    private static string StripPrefix(string text, string prefix) =>
        text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? text[prefix.Length..].Trim() : text;

    /// <summary>`/Users/…/workbench — Guanfu` → `Guanfu`；只有路径的取最后一段。</summary>
    private static string TitleOfPathHeading(string title)
    {
        var dash = title.IndexOf(" — ", StringComparison.Ordinal);
        if (dash > 0 && dash + 3 < title.Length)
        {
            return title[(dash + 3)..].Trim();
        }

        var segments = title.TrimEnd('/').Split('/');
        return segments[^1].Trim();
    }

    /// <summary>rollout 的文件名是 `2026-12-07T06-02-21-fm1X-标题`，前 25 个字符是时间与随机串。</summary>
    private static string StripTimestamp(string relativePath)
    {
        var name = Path.GetFileNameWithoutExtension(relativePath);
        return name.Length > 25 && name[4] == '-' && name[7] == '-' && name[10] == 'T' && name[13] == '-' && name[16] == '-' && name[19] == '-' && name[24] == '-'
            ? name[25..]
            : name;
    }
}
