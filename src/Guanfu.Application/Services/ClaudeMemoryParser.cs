using System.Text;
using Guanfu.Domain;

namespace Guanfu.Application.Services;

/// <summary>
/// Claude Code 的自动记忆（以及照这个布局存的，比如同类的本机 agent）：`MEMORY.md` 是索引，
/// 其余是一篇一个主题文件、文件头带 name / description / type。
///
/// 目录名只提供线索：同仓库的 worktree 共用一个目录，也有配置让多个项目共用 ——
/// 所以这里不猜归属，整份预览交给在这个项目里选段的人。
/// </summary>
public static class ClaudeMemoryParser
{
    private const string IndexFileName = "MEMORY.md";

    public static IReadOnlyList<MemoryFragment> Parse(
        IReadOnlyList<MemorySourceText> texts,
        MemorySourceScope scope,
        List<string> warnings)
    {
        var fragments = new List<MemoryFragment>();
        var isIndex = (MemorySourceText text) => text.RelativePath.Equals(IndexFileName, StringComparison.OrdinalIgnoreCase);
        var index = texts.FirstOrDefault(isIndex);
        var topicFiles = new HashSet<string>(
            texts.Where(text => !isIndex(text)).Select(text => Path.GetFileName(text.RelativePath)),
            StringComparer.OrdinalIgnoreCase);

        foreach (var (relativePath, text, modifiedAt) in texts.Where(text => !isIndex(text)))
        {
            if (!scope.HasFlag(MemorySourceScope.Topics))
            {
                continue;
            }

            var meta = MemorySourceReader.ParseFrontMatter(text, out var rest);
            var body = MemorySourceReader.NormalizeText(rest);
            var description = meta.GetValueOrDefault("description");
            if (!HasContent(body))
            {
                // 只有标题（或只有文件头）的短笔记：描述就是正文；描述也没有就不算一条
                body = description ?? string.Empty;
            }

            if (body.Length == 0)
            {
                warnings.Add($"{relativePath} 只有标题、没有正文，没列进来。");
                continue;
            }

            var type = meta.GetValueOrDefault("type") ?? meta.GetValueOrDefault("metadata.type");
            var personal = string.Equals(type, "user", StringComparison.OrdinalIgnoreCase);
            var title = FirstNonEmpty(
                meta.GetValueOrDefault("name"), FirstHeading(rest), Path.GetFileNameWithoutExtension(relativePath));
            var sourceTime = TryTime(meta) ?? modifiedAt;

            fragments.Add(new MemoryFragment(
                $"{relativePath}#{title}",
                relativePath,
                relativePath,
                MemorySourceReader.Clip(title, MemoryRules.TitleMaxLength),
                body,
                personal ? MemoryKind.Preference : MemorySourceReader.KindOfType(type),
                MemorySourceReader.Clip(description ?? MemorySourceReader.FirstLine(body), MemoryRules.SummaryMaxLength),
                personal ? "个人偏好（文件头 type: user）" : null,
                [],
                sourceTime,
                MemoryRules.Hash(body),
                WithoutHeading(body)));
        }

        if (index is not null && scope.HasFlag(MemorySourceScope.Index))
        {
            fragments.AddRange(IndexOnlyNotes(index, topicFiles, warnings));
        }

        return fragments;
    }

    /// <summary>预览里跟着标题摆的：正文开头那个一级标题不算 —— 它是这篇的标题，换个说法又摆一遍。</summary>
    private static string? WithoutHeading(string body)
    {
        var lines = body.Split('\n');
        var start = 0;
        while (start < lines.Length && lines[start].Trim().Length == 0)
        {
            start++;
        }

        if (start < lines.Length && lines[start].TrimStart().StartsWith("# ", StringComparison.Ordinal))
        {
            start++;
        }

        return start == 0 ? null : string.Join('\n', lines.Skip(start)).Trim();
    }

    /// <summary>正文里除了标题、空行与围栏还有没有别的。</summary>
    private static bool HasContent(string body) =>
        body.Split('\n').Any(line => line.Trim().Length > 0 && !line.TrimStart().StartsWith('#')
                                        && !MemorySourceReader.IsFence(line));

    /// <summary>
    /// 只写在索引里、没有主题文件的笔记：一行一条。索引行指向一篇在目录里的主题文件时不算 ——
    /// 那条经验在那一篇里，不在这里再收一遍。
    /// </summary>
    private static IEnumerable<MemoryFragment> IndexOnlyNotes(
        MemorySourceText index,
        HashSet<string> topicFiles,
        List<string> warnings)
    {
        var lines = index.Text.Replace("\r\n", "\n").Split('\n');
        var standalone = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith('#') || !line.StartsWith('-') && !line.StartsWith('*'))
            {
                continue;
            }

            var target = LinkTarget(line);
            if (target is not null && topicFiles.Contains(Path.GetFileName(target)))
            {
                continue;
            }

            var note = MemorySourceReader.NormalizeText(StripLinks(line[1..])).Trim();
            if (note.Length == 0)
            {
                continue;
            }

            standalone = true;
            var title = MemorySourceReader.Clip(TitleOfNote(note), MemoryRules.TitleMaxLength);
            yield return new MemoryFragment(
                $"{IndexFileName}#{title}",
                IndexFileName,
                $"索引里的一条（第 {i + 1} 行）",
                title,
                note,
                MemoryKind.Practice,
                MemorySourceReader.Clip(note, MemoryRules.SummaryMaxLength),
                null,
                [],
                index.ModifiedAt,
                MemoryRules.Hash(note),
                note.Length > title.Length ? note[title.Length..].TrimStart(' ', '—', '-', '：', ':') : null);
        }

        if (!standalone && topicFiles.Count == 0)
        {
            warnings.Add("索引里每一条都指向不在目录里的文件，没有能预览的内容。");
        }
    }

    private static string? LinkTarget(string line)
    {
        var start = line.IndexOf("](", StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        var stop = line.IndexOf(')', start + 2);
        return stop < 0 ? null : line[(start + 2)..stop].Split('#')[0].Trim();
    }

    /// <summary>`[标题](x.md) — 说明` → `标题 — 说明`。</summary>
    private static string StripLinks(string text)
    {
        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '[')
            {
                var label = text.IndexOf(']', i + 1);
                var end = label > 0 && label + 1 < text.Length && text[label + 1] == '(' ? text.IndexOf(')', label + 2) : -1;
                if (end > 0)
                {
                    builder.Append(text[(i + 1)..label]);
                    i = end;
                    continue;
                }
            }

            builder.Append(text[i]);
        }

        return builder.ToString();
    }

    /// <summary>索引行的标题：破折号 / 冒号前面的那一句。</summary>
    private static string TitleOfNote(string note)
    {
        var cut = note.Length;
        foreach (var marker in new[] { " — ", " - ", "：" })
        {
            var at = note.IndexOf(marker, StringComparison.Ordinal);
            if (at > 0 && at < cut)
            {
                cut = at;
            }
        }

        var colon = note.IndexOf(": ", StringComparison.Ordinal);
        if (colon > 0 && colon < 60 && colon < cut)
        {
            cut = colon;
        }

        return cut < note.Length ? note[..cut] : note;
    }

    private static string FirstHeading(string text) =>
        text.Replace("\r\n", "\n").Split('\n')
            .Where(line => line.StartsWith("# ", StringComparison.Ordinal))
            .Select(line => line[2..].Trim())
            .FirstOrDefault() ?? string.Empty;

    private static DateTimeOffset? TryTime(IReadOnlyDictionary<string, string> meta)
    {
        foreach (var key in new[] { "modified", "last_updated", "updated", "metadata.modified" })
        {
            if (MemorySourceReader.TryReadTime(meta.GetValueOrDefault(key), out var time))
            {
                return time;
            }
        }

        return null;
    }

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? string.Empty;
}
