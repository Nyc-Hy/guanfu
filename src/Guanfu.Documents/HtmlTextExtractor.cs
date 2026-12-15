using System.Net;
using System.Text;

namespace Guanfu.Documents;

/// <summary>
/// HTML 正文抽取（带格式语义）。
///
/// 项目里没有 HTML DOM 解析库，也不打算为这个兜底格式引入新依赖，
/// 所以这里用一个手写扫描器代替正则：
///   1. 整块剔掉 script / style / 注释 —— 它们的源码不是正文；
///   2. title 单独抽出来当标题，不混进正文（否则标题会在正文里重复一遍）；
///   3. 块级标签断开行，其余标签丢掉；
///   4. HTML 实体用 WebUtility 解码（&amp; &lt; &nbsp; &#58; 这些）。
///
/// 格式=语义：&lt;del&gt;/&lt;s&gt;/&lt;strike&gt; 与 style 的 line-through 记成删除线（废弃）；
/// &lt;mark&gt; 与非透明 / 非白的背景色记成高亮（强调）；&lt;b&gt;/&lt;strong&gt;、&lt;i&gt;/&lt;em&gt; 记粗斜体。
/// </summary>
internal static class HtmlTextExtractor
{
    private static readonly HashSet<string> BlockTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "li", "tr", "td", "th", "h1", "h2", "h3", "h4", "h5", "h6",
        "section", "article", "blockquote", "pre", "table", "thead", "tbody",
        "ul", "ol", "dl", "dt", "dd", "br", "hr", "header", "footer", "nav",
        "aside", "main", "figure", "figcaption", "form", "fieldset", "address"
    };

    private static readonly HashSet<string> VoidTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta",
        "param", "source", "track", "wbr"
    };

    private readonly record struct InlineFormat(
        bool Bold = false, bool Italic = false, bool Strike = false, bool Highlight = false);

    private sealed record FormatFrame(string Name, InlineFormat Format);

    /// <summary>旧的纯文本入口：把带格式的行拼回文本（调用方不需要格式时用）。</summary>
    public static (string Title, string Text) Extract(string html)
    {
        var (title, lines) = ExtractFormatted(html);
        return (title, string.Join("\n", lines
            .Select(line => string.Concat(line.Select(i => i.Text)).Trim())
            .Where(line => line.Length > 0)));
    }

    /// <summary>按行抽正文；每行是一组带格式的行内片段（相邻同格式已合并）。</summary>
    public static (string Title, IReadOnlyList<IReadOnlyList<ParsedInlineDto>> Lines) ExtractFormatted(string html)
    {
        var title = string.Empty;
        var lines = new List<IReadOnlyList<ParsedInlineDto>>();
        var current = new List<ParsedInlineDto>();
        var frames = new List<FormatFrame>();

        InlineFormat CurrentFormat()
        {
            var bold = false;
            var italic = false;
            var strike = false;
            var highlight = false;
            foreach (var frame in frames)
            {
                bold |= frame.Format.Bold;
                italic |= frame.Format.Italic;
                strike |= frame.Format.Strike;
                highlight |= frame.Format.Highlight;
            }

            return new InlineFormat(bold, italic, strike, highlight);
        }

        void FlushLine()
        {
            if (current.Count == 0)
            {
                return;
            }

            var trimmed = TrimAndMerge(current);
            current = [];
            if (trimmed.Count > 0)
            {
                lines.Add(trimmed);
            }
        }

        void AppendText(string raw)
        {
            if (raw.Length == 0)
            {
                return;
            }

            var decoded = WebUtility.HtmlDecode(raw).Replace("\r\n", "\n").Replace('\r', '\n');
            var pieces = decoded.Split('\n');
            var format = CurrentFormat();

            for (var piece = 0; piece < pieces.Length; piece++)
            {
                if (pieces[piece].Length > 0)
                {
                    current.Add(new ParsedInlineDto(
                        pieces[piece], format.Bold, format.Italic, format.Strike, Highlight: format.Highlight));
                }

                if (piece < pieces.Length - 1)
                {
                    FlushLine();
                }
            }
        }

        void PopFormat(string name)
        {
            for (var i = frames.Count - 1; i >= 0; i--)
            {
                if (frames[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    frames.RemoveAt(i);
                    return;
                }
            }
        }

        var index = 0;
        while (index < html.Length)
        {
            var c = html[index];
            if (c != '<')
            {
                var next = html.IndexOf('<', index);
                if (next < 0)
                {
                    next = html.Length;
                }

                AppendText(html[index..next]);
                index = next;
                continue;
            }

            // 注释：整块丢掉
            if (Matches(html, index, "<!--"))
            {
                var end = html.IndexOf("-->", index + 4, StringComparison.Ordinal);
                index = end < 0 ? html.Length : end + 3;
                continue;
            }

            // "<" 后面不是字母 / 斜杠 / 感叹号 —— 不是标签，是正文里的普通字符
            if (!IsTagStart(html, index))
            {
                AppendText("<");
                index++;
                continue;
            }

            var tagEnd = FindTagEnd(html, index);
            if (tagEnd < 0)
            {
                // 没有闭合的 '>'，后面按纯文本处理
                AppendText(html[index..]);
                break;
            }

            var tag = html[index..(tagEnd + 1)];
            index = tagEnd + 1;

            var name = TagName(tag);
            var isClosing = tag.StartsWith("</", StringComparison.Ordinal);

            if (name is "script" or "style")
            {
                if (!isClosing)
                {
                    // 整块内容都跳过：脚本源码不是正文
                    var close = IndexOfClosingTag(html, index, name);
                    index = close < 0 ? html.Length : close;
                }

                continue;
            }

            if (name == "title")
            {
                if (!isClosing)
                {
                    var close = IndexOfClosingTag(html, index, name);
                    var end = close < 0 ? html.Length : close;
                    title = WebUtility.HtmlDecode(html[index..end]).Trim();
                    index = close < 0 ? html.Length : close;
                }

                continue;
            }

            if (isClosing)
            {
                if (BlockTags.Contains(name))
                {
                    // 开标签与闭标签都断行：<p>a</p><p>b</p> 不能黏成一行
                    FlushLine();
                }

                PopFormat(name);
                continue;
            }

            if (BlockTags.Contains(name))
            {
                FlushLine();
            }

            if (!VoidTags.Contains(name) && !tag.EndsWith("/>", StringComparison.Ordinal))
            {
                var format = TagFormat(name, tag);
                if (format != default)
                {
                    frames.Add(new FormatFrame(name, format));
                }
            }
        }

        FlushLine();
        return (title, lines);
    }

    /// <summary>标签本身带来的格式（标签名 + inline style）。</summary>
    private static InlineFormat TagFormat(string name, string tag)
    {
        var bold = name is "b" or "strong";
        var italic = name is "i" or "em";
        var strike = name is "del" or "s" or "strike";
        var highlight = name == "mark";

        if (TryGetAttribute(tag, "style", out var style) && !string.IsNullOrWhiteSpace(style))
        {
            foreach (var declaration in style.Split(';'))
            {
                var colon = declaration.IndexOf(':');
                if (colon < 0)
                {
                    continue;
                }

                var property = declaration[..colon].Trim().ToLowerInvariant();
                var value = declaration[(colon + 1)..].Trim().ToLowerInvariant();

                if (property is "text-decoration" or "text-decoration-line")
                {
                    if (value.Contains("line-through", StringComparison.Ordinal))
                    {
                        strike = true;
                    }
                }
                else if (property is "background-color" or "background")
                {
                    if (!IsNoHighlightColor(value))
                    {
                        highlight = true;
                    }
                }
                else if (property == "font-weight" && (value == "bold" || value == "bolder"))
                {
                    bold = true;
                }
                else if (property == "font-style" && value == "italic")
                {
                    italic = true;
                }
            }
        }

        return new InlineFormat(bold, italic, strike, highlight);
    }

    private static bool IsNoHighlightColor(string value)
    {
        if (value.Length == 0)
        {
            return true;
        }

        // 多个值（background 简写可能带个 url(...)）：只要有一个明确的「无底色」token 就当没有高亮
        foreach (var token in value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (token is "transparent" or "inherit" or "initial" or "unset" or "none"
                or "white" or "#fff" or "#ffffff" or "#ffffffff"
                or "rgb(255,255,255)" or "rgba(255,255,255,1)")
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>取标签上的某个属性值（大小写不敏感，支持单双引号与无引号）。</summary>
    private static bool TryGetAttribute(string tag, string attribute, out string value)
    {
        value = string.Empty;
        var index = 1;
        while (index < tag.Length)
        {
            while (index < tag.Length && char.IsWhiteSpace(tag[index]))
            {
                index++;
            }

            if (index >= tag.Length || tag[index] is '>' or '/')
            {
                break;
            }

            var nameStart = index;
            while (index < tag.Length
                   && !char.IsWhiteSpace(tag[index])
                   && tag[index] is not ('=' or '>' or '/'))
            {
                index++;
            }

            var name = tag[nameStart..index];
            while (index < tag.Length && char.IsWhiteSpace(tag[index]))
            {
                index++;
            }

            if (index >= tag.Length || tag[index] != '=')
            {
                continue;
            }

            index++;
            while (index < tag.Length && char.IsWhiteSpace(tag[index]))
            {
                index++;
            }

            if (index < tag.Length && (tag[index] == '"' || tag[index] == '\''))
            {
                var quote = tag[index++];
                var valueStart = index;
                while (index < tag.Length && tag[index] != quote)
                {
                    index++;
                }

                var raw = tag[valueStart..index];
                if (index < tag.Length)
                {
                    index++;
                }

                if (name.Equals(attribute, StringComparison.OrdinalIgnoreCase))
                {
                    value = raw;
                    return true;
                }
            }
            else
            {
                var valueStart = index;
                while (index < tag.Length && !char.IsWhiteSpace(tag[index]) && tag[index] != '>')
                {
                    index++;
                }

                if (name.Equals(attribute, StringComparison.OrdinalIgnoreCase))
                {
                    value = tag[valueStart..index];
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>裁掉行首尾空白，去掉空片段，合并相邻同格式的片段。</summary>
    private static List<ParsedInlineDto> TrimAndMerge(List<ParsedInlineDto> line)
    {
        var result = new List<ParsedInlineDto>();
        for (var i = 0; i < line.Count; i++)
        {
            var text = line[i].Text;

            if (i == 0)
            {
                text = text.TrimStart();
            }

            if (i == line.Count - 1)
            {
                text = text.TrimEnd();
            }

            if (text.Length == 0)
            {
                continue;
            }

            var item = line[i] with { Text = text };
            if (result.Count > 0 && SameFormat(result[^1], item))
            {
                result[^1] = result[^1] with { Text = result[^1].Text + item.Text };
            }
            else
            {
                result.Add(item);
            }
        }

        // 首尾片段可能因为合并后中间出现纯空白：再裁一遍边界
        while (result.Count > 0)
        {
            var trimmed = result[0] with { Text = result[0].Text.TrimStart() };
            if (trimmed.Text.Length > 0)
            {
                result[0] = trimmed;
                break;
            }

            result.RemoveAt(0);
        }

        while (result.Count > 0)
        {
            var trimmed = result[^1] with { Text = result[^1].Text.TrimEnd() };
            if (trimmed.Text.Length > 0)
            {
                result[^1] = trimmed;
                break;
            }

            result.RemoveAt(result.Count - 1);
        }

        return result;
    }

    private static bool SameFormat(ParsedInlineDto left, ParsedInlineDto right) =>
        left.Bold == right.Bold
        && left.Italic == right.Italic
        && left.Strike == right.Strike
        && left.Highlight == right.Highlight
        && left.Link == right.Link;

    /// <summary>判断 '&lt;' 后面是不是标签的开始。</summary>
    private static bool IsTagStart(string html, int index)
    {
        if (index + 1 >= html.Length)
        {
            return false;
        }

        var c = html[index + 1];
        return char.IsLetter(c) || c is '/' or '!' or '?';
    }

    /// <summary>找到标签的结束 '&gt;'，注意跳过引号里的 '&gt;'。</summary>
    private static int FindTagEnd(string html, int start)
    {
        var quote = '\0';
        for (var i = start + 1; i < html.Length; i++)
        {
            var c = html[i];
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (c is '"' or '\'')
            {
                quote = c;
                continue;
            }

            if (c == '>')
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>取标签名（小写）。</summary>
    private static string TagName(string tag)
    {
        // 开标签 "<p" 从 1 开始，闭标签 "</p" 从 2 开始
        var start = tag.StartsWith("</", StringComparison.Ordinal) ? 2 : 1;
        var end = start;
        while (end < tag.Length && (char.IsLetterOrDigit(tag[end]) || tag[end] == '-'))
        {
            end++;
        }

        return tag[start..end].ToLowerInvariant();
    }

    /// <summary>找结束标签的位置（'&lt;' 的下标），找不到返回 -1。</summary>
    private static int IndexOfClosingTag(string html, int start, string name)
    {
        var index = start;
        while (index >= 0 && index < html.Length)
        {
            var next = html.IndexOf("</", index, StringComparison.Ordinal);
            if (next < 0)
            {
                return -1;
            }

            var end = next + 2;
            var tagStart = end;
            while (end < html.Length && char.IsLetterOrDigit(html[end]))
            {
                end++;
            }

            if (html[tagStart..end].Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return next;
            }

            index = next + 2;
        }

        return -1;
    }

    private static bool Matches(string html, int index, string prefix) =>
        index + prefix.Length <= html.Length &&
        html.AsSpan(index, prefix.Length).SequenceEqual(prefix);
}
