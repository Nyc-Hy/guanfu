using Guanfu.Domain;

namespace Guanfu.Documents;

/// <summary>文档解析器。按格式分派。</summary>
public interface IDocumentParser
{
    DocFormat Format { get; }

    /// <summary>
    /// 解析器版本号。解析语义（输出内容）一变就要 +1。
    ///
    /// 解析结果会缓存进数据库，缓存按 (DocumentId, ParserVersion) 命中，
    /// 版本号一涨，旧缓存自然失效，不用等人手动 force 重解析。
    /// </summary>
    int ParserVersion { get; }

    /// <summary>能否处理该文件（按扩展名判断）。</summary>
    bool CanParse(string fileName);

    Task<ParsedDocDto> ParseAsync(Stream stream, string fileName, CancellationToken cancellationToken);
}

/// <summary>
/// 解析器注册表：优先按扩展名精确匹配，没有匹配的回退到纯文本，
/// 保证任何文件都能拿到至少一份可读文本。
/// </summary>
public interface IDocumentParserRegistry
{
    IDocumentParser Resolve(string fileName);

    /// <summary>能力矩阵：哪些格式支持删除线 / 修订还原。</summary>
    IReadOnlyList<ParserCapability> Capabilities();
}

public sealed class DocumentParserRegistry : IDocumentParserRegistry
{
    private readonly IReadOnlyList<IDocumentParser> _parsers;

    public DocumentParserRegistry(IEnumerable<IDocumentParser> parsers)
    {
        _parsers = parsers.ToList();
    }

    public IDocumentParser Resolve(string fileName)
    {
        var exact = _parsers.FirstOrDefault(p => p.CanParse(fileName) && p.Format != DocFormat.PlainText);
        if (exact is not null)
        {
            return exact;
        }

        return _parsers.FirstOrDefault(p => p.Format == DocFormat.PlainText)
               ?? throw new InvalidOperationException("没有可用的纯文本兜底解析器。");
    }

    public IReadOnlyList<ParserCapability> Capabilities() =>
        _parsers
            .Select(p => new ParserCapability(
                p.Format.ToString(),
                SupportsStrike: p is MarkdownDocumentParser or DocxDocumentParser
                    or XlsxDocumentParser or HtmlDocumentParser,
                SupportsRevisions: p is DocxDocumentParser or DiffDocumentParser,
                SupportsHighlight: p is MarkdownDocumentParser or DocxDocumentParser
                    or XlsxDocumentParser or HtmlDocumentParser))
            .OrderBy(c => c.Format)
            .ToList();
}

/// <summary>
/// 格式能力矩阵（9 种可解析格式的标记语义）：
///   - Markdown：删除线 ~~x~~（废弃）、高亮 ==x==（强调）；
///   - DOCX：run 级 / 样式链 strike（含 w:del 修订）、w:highlight / w:shd 高亮；
///   - XLSX：富文本 run 级与单元格样式级（cellXfs → font）strike、单元格填充高亮；
///   - HTML：&lt;del&gt;/&lt;s&gt;/&lt;strike&gt; 与 line-through 样式、&lt;mark&gt; 与背景色样式；
///   - DIFF：原生 -/+ 行即废弃/新增（记在修订清单里，不改写 diff 原文）；
///   - PDF / TXT / CSV / JSON：无格式语义（SupportsStrike / SupportsHighlight 都是 false）。
/// </summary>
public sealed record ParserCapability(
    string Format,
    bool SupportsStrike,
    bool SupportsRevisions,
    bool SupportsHighlight = false);
