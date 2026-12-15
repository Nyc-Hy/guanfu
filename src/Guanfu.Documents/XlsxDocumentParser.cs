using System.Globalization;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Guanfu.Domain;

namespace Guanfu.Documents;

/// <summary>
/// XLSX 解析器：每个工作表一个二级标题 + 一张表。
///
/// 表格是需求里最常见的形态（导入模板、字段清单、验收矩阵），以前 .xlsx 进不来白名单，
/// agent 只能把文件放在仓库里再用 externalPath 绕路。现在能直接传、也能被解析成结构化表格。
///
/// 格式=语义：
///   - 删除线（废弃）有**两条链**，两条都要查：富文本 run 级的 &lt;rPr&gt;&lt;strike/&gt;
///     （共享字符串与内联字符串都有），以及单元格样式级 cellXfs → fontId → fonts 里的 &lt;strike/&gt;；
///   - 高亮（强调）是单元格填充色（cellXfs → fillId → fills 的非空底色）。
///
/// 刻意不做的事：
///   - 不解析日期 / 百分比 / 货币的显示格式：那只是显示效果，这里取原值。
///   - 不解析公式：取的是公式的**缓存结果**（Excel 保存时写进去的那个值）。
///   - 旧版 .xls（BIFF 二进制）不支持解析：OpenXml 只认 OOXML 包。文件照样原样留档，
///     但解析结果里明确写清「请另存为 .xlsx」，不拿纯文本兜底去吐二进制乱码。
/// </summary>
public sealed class XlsxDocumentParser : IDocumentParser
{
    public DocFormat Format => DocFormat.Spreadsheet;

    /// <summary>
    /// v2：格式=语义 —— 富文本 run 级与单元格样式级删除线、单元格填充高亮；
    /// 纯文本通道保留 ~~x~~ / ==x== 标记。
    /// </summary>
    public int ParserVersion => 2;

    public bool CanParse(string fileName)
    {
        var extension = Path.GetExtension(fileName);
        return extension.Equals(".xlsx", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".xls", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<ParsedDocDto> ParseAsync(Stream stream, string fileName, CancellationToken cancellationToken)
    {
        var title = Path.GetFileNameWithoutExtension(fileName);

        if (Path.GetExtension(fileName).Equals(".xls", StringComparison.OrdinalIgnoreCase))
        {
            return new ParsedDocDto(
                string.IsNullOrEmpty(title) ? "未命名文档" : title,
                DocFormat.Spreadsheet.ToString(),
                [],
                [],
                [],
                string.Empty)
            {
                Error = "旧版 .xls（BIFF 二进制格式）不支持解析：文件已原样留档，请另存为 .xlsx 后再上传一份。"
            };
        }

        try
        {
            // OpenXml 需要可 seek 的流：先缓冲到内存
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            buffer.Position = 0;

            using var workbook = SpreadsheetDocument.Open(buffer, isEditable: false);
            return ParseWorkbook(workbook, fileName);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 表格太大不是「文件坏了」—— 人拿着一份正经的大表，提示得说清该怎么办。
            var hint = ex is SheetTooLargeException
                ? "表格太大，没法解析"
                : "xlsx 文件损坏或不是有效的 Excel 工作簿";
            return ParseFailure.Create(fileName, DocFormat.Spreadsheet, ex, hint);
        }
    }

    /// <summary>表格展开后超出单元格总上限（见 <see cref="MaxCells"/>）。</summary>
    private sealed class SheetTooLargeException(string message) : Exception(message);

    private static ParsedDocDto ParseWorkbook(SpreadsheetDocument workbook, string fileName)
    {
        var blocks = new List<ParsedBlockDto>();
        var outline = new List<ParsedOutlineDto>();
        var plain = new StringBuilder();

        var workbookPart = workbook.WorkbookPart;
        var sheets = workbookPart?.Workbook?.Sheets?.Elements<Sheet>().ToList() ?? [];
        var sharedStrings = workbookPart?.SharedStringTablePart?.SharedStringTable?
            .Elements<SharedStringItem>().ToList() ?? [];
        var styles = new XlsxStyleContext(workbookPart);

        // 单元格总预算是**整本工作簿**的：拆成十个工作表不该绕过它。
        var remainingCells = MaxCells;

        foreach (var sheet in sheets)
        {
            var name = sheet.Name?.Value ?? "工作表";

            var headingIndex = blocks.Count;
            blocks.Add(new ParsedBlockDto(
                BlockKind.Heading,
                Level: 2,
                Inlines: [new ParsedInlineDto(name)]));
            outline.Add(new ParsedOutlineDto(2, name, headingIndex));
            plain.Append(name).Append('\n');

            WorksheetPart? worksheet = null;
            if (workbookPart is not null && sheet.Id?.Value is { } relationshipId)
            {
                worksheet = workbookPart.GetPartById(relationshipId) as WorksheetPart;
            }

            var rows = worksheet?.Worksheet?.Descendants<Row>().ToList() ?? [];
            var table = BuildTable(rows, sharedStrings, styles, plain, ref remainingCells);
            if (table is null)
            {
                plain.Append("（空工作表）").Append('\n');
            }
            else
            {
                blocks.Add(table);
            }

            plain.Append('\n');
        }

        return new ParsedDocDto(
            string.IsNullOrEmpty(Path.GetFileNameWithoutExtension(fileName))
                ? "未命名文档"
                : Path.GetFileNameWithoutExtension(fileName),
            DocFormat.Spreadsheet.ToString(),
            blocks,
            [],
            outline,
            plain.ToString());
    }

    private readonly record struct RawCell(Cell? Element, string Text);

    /// <summary>
    /// 第一行当表头，其余行是表体。全空的行丢掉（Excel 里常留着大片空行）。
    /// 单元格按 <c>r="C7"</c> 的列号归位 —— 稀疏行不能靠「第几个 cell」猜列，
    /// 那样空列一被跳过，后面整张表都错位。
    ///
    /// <paramref name="remainingCells"/> 是整本工作簿还剩多少单元格可用（按补齐后的列数算），
    /// 超出就按「表格太大」处理。
    /// </summary>
    private static ParsedBlockDto? BuildTable(
        List<Row> rows,
        List<SharedStringItem> sharedStrings,
        XlsxStyleContext styles,
        StringBuilder plain,
        ref int remainingCells)
    {
        List<string>? headers = null;
        // 行 → 单元格 → 行内片段，三层，与 ParsedBlockDto.Rows 的形状一致
        var body = new List<IReadOnlyList<IReadOnlyList<ParsedInlineDto>>>();

        foreach (var row in rows)
        {
            var cells = new List<RawCell>();
            foreach (var cell in row.Elements<Cell>())
            {
                var index = ColumnIndex(cell.CellReference?.Value);

                if (index < 0)
                {
                    // 引用超出 Excel 的列上限只可能是文件坏了、或者是构造出来的 ——
                    // 照着它补空串的话，一个几 KB 的文件就能让这里申请几个 GB。
                    throw new InvalidDataException(
                        $"单元格引用「{cell.CellReference?.Value}」超出了 Excel 的列上限（{MaxColumns} 列）。");
                }

                while (cells.Count <= index)
                {
                    cells.Add(new RawCell(null, string.Empty));
                }

                cells[index] = new RawCell(cell, CellText(cell, sharedStrings));
            }

            if (cells.All(cell => string.IsNullOrEmpty(cell.Text)))
            {
                continue;
            }

            // 列上限只拦得住**一行**里的列号；「很多行 × 最后一列」它管不着 ——
            // 每一行都会照着最远的单元格补到 16384 列，一千行就是一千六百万个单元格。
            // 实测过：一个 6.6 KB 的文件（1000 行，每行只在 XFD 写一个字符）解析时申请约 1.5 GB。
            // 所以按补齐后的列数记账，整本加起来超了就停。记在转成行内片段**之前** ——
            // 这一行此时还只是一列文本，扔掉不心疼；真到撑爆的时候再停就晚了。
            remainingCells -= cells.Count;
            if (remainingCells < 0)
            {
                throw new SheetTooLargeException(
                    $"表格展开后超过 {MaxCells} 个单元格（每一行都按最远的单元格补满列）。" +
                    "请删掉用不到的行列另存一份，或者拆成几个文件再传。");
            }

            var rowInlines = cells.Select(cell => CellInlines(cell, sharedStrings, styles)).ToList();
            plain.Append(string.Join('\t', rowInlines.Select(MarkdownDocumentParser.SemanticText))).Append('\n');

            if (headers is null)
            {
                // 表头字段是纯文本列表（结构兼容老读法）；格式在正文行里保留
                headers = cells.Select(cell => cell.Text).ToList();
                continue;
            }

            body.Add(rowInlines
                .Select(inlines => (IReadOnlyList<ParsedInlineDto>)inlines)
                .ToList());
        }

        if (headers is null)
        {
            return null;
        }

        return new ParsedBlockDto(BlockKind.Table, Headers: headers, Rows: body);
    }

    /// <summary>Excel 的最后一列是 XFD：一共 16384 列。</summary>
    private const int MaxColumns = 16384;

    /// <summary>
    /// 整本工作簿展开后的单元格总数上限（每行按补齐后的列数算）。
    ///
    /// 一张 5000 行 × 50 列的验收矩阵是 25 万，到顶；再大的表解析出来 agent 也读不完。
    /// 没有这条的话，内存跟文件大小没关系 —— 几 KB 的文件就能让服务端申请几个 GB。
    /// </summary>
    internal const int MaxCells = 250_000;

    /// <summary>
    /// 单元格引用（<c>AB12</c>）→ 0 起的列号。认不出来就当第 0 列。
    /// 超出 Excel 的列上限返回 -1（调用方按损坏文件处理）—— 累加的过程中一超就退，不会被撑爆。
    /// </summary>
    private static int ColumnIndex(string? reference)
    {
        if (string.IsNullOrEmpty(reference))
        {
            return 0;
        }

        long index = 0;
        foreach (var c in reference)
        {
            if (!char.IsLetter(c))
            {
                break;
            }

            index = index * 26 + (char.ToUpperInvariant(c) - 'A' + 1);

            if (index > MaxColumns)
            {
                return -1;
            }
        }

        return index <= 0 ? 0 : (int)index - 1;
    }

    /// <summary>
    /// 单元格的带格式行内片段。
    /// 样式级格式（cellXfs → fontId / fillId）先算好，富文本 run 再在它上面叠加。
    /// </summary>
    private static IReadOnlyList<ParsedInlineDto> CellInlines(
        RawCell raw,
        List<SharedStringItem> sharedStrings,
        XlsxStyleContext styles)
    {
        if (raw.Element is not { } cell)
        {
            return [new ParsedInlineDto(string.Empty)];
        }

        var baseStyle = styles.Resolve(cell);

        if (cell.DataType?.Value == CellValues.InlineString)
        {
            var inline = cell.InlineString;
            return WithEmptyPlaceholder(inline is null
                ? [FormatInline(raw.Text, baseStyle, new RunStyle())]
                : BuildContainerInlines(inline, raw.Text, baseStyle));
        }

        if (cell.DataType?.Value == CellValues.SharedString)
        {
            var shared = int.TryParse(cell.CellValue?.InnerText, out var index)
                         && index >= 0 && index < sharedStrings.Count
                ? sharedStrings[index]
                : null;
            return WithEmptyPlaceholder(shared is null
                ? [FormatInline(raw.Text, baseStyle, new RunStyle())]
                : BuildContainerInlines(shared, raw.Text, baseStyle));
        }

        return raw.Text.Length == 0
            ? [new ParsedInlineDto(string.Empty)]
            : [FormatInline(raw.Text, baseStyle, new RunStyle())];
    }

    /// <summary>空单元格也要留一个空片段（结构里列不能缺位），与老读法一致。</summary>
    private static IReadOnlyList<ParsedInlineDto> WithEmptyPlaceholder(IReadOnlyList<ParsedInlineDto> inlines) =>
        inlines.Count == 0 ? [new ParsedInlineDto(string.Empty)] : inlines;

    private readonly record struct RunStyle(bool Bold = false, bool Italic = false, bool Strike = false);

    private static IReadOnlyList<ParsedInlineDto> BuildContainerInlines(
        OpenXmlElement container,
        string fallbackText,
        CellStyle baseStyle)
    {
        var runs = container.Elements<Run>().ToList();
        if (runs.Count == 0)
        {
            return fallbackText.Length == 0
                ? []
                : [FormatInline(fallbackText, baseStyle, new RunStyle())];
        }

        var inlines = new List<ParsedInlineDto>(runs.Count);
        foreach (var run in runs)
        {
            var text = run.GetFirstChild<Text>()?.Text ?? string.Empty;
            if (text.Length == 0)
            {
                continue;
            }

            var properties = run.RunProperties;
            var runStyle = new RunStyle(
                Bold: IsOn(properties?.GetFirstChild<Bold>()),
                Italic: IsOn(properties?.GetFirstChild<Italic>()),
                Strike: IsOn(properties?.GetFirstChild<Strike>()));
            inlines.Add(FormatInline(text, baseStyle, runStyle));
        }

        return inlines;
    }

    private static ParsedInlineDto FormatInline(string text, CellStyle baseStyle, RunStyle runStyle) =>
        new(text,
            Bold: baseStyle.Bold || runStyle.Bold,
            Italic: baseStyle.Italic || runStyle.Italic,
            Strike: baseStyle.Strike || runStyle.Strike,
            Highlight: baseStyle.Highlight);

    private static bool IsOn(BooleanPropertyType? property) =>
        property is not null && (property.Val is null || property.Val.Value);

    /// <summary>单元格样式上下文：cellXfs → fontId（删除线/粗斜体）、fillId（高亮底色）。</summary>
    private sealed class XlsxStyleContext
    {
        private readonly List<Font> _fonts;
        private readonly List<Fill> _fills;
        private readonly List<CellFormat> _cellFormats;

        public XlsxStyleContext(WorkbookPart? workbookPart)
        {
            var stylesheet = workbookPart?.WorkbookStylesPart?.Stylesheet;
            _fonts = stylesheet?.Fonts?.Elements<Font>().ToList() ?? [];
            _fills = stylesheet?.Fills?.Elements<Fill>().ToList() ?? [];
            _cellFormats = stylesheet?.CellFormats?.Elements<CellFormat>().ToList() ?? [];
        }

        public CellStyle Resolve(Cell cell)
        {
            var styleIndex = (int)(cell.StyleIndex?.Value ?? 0);
            if (styleIndex < 0 || styleIndex >= _cellFormats.Count)
            {
                return CellStyle.None;
            }

            var format = _cellFormats[styleIndex];
            var fontId = (int)(format.FontId?.Value ?? 0);
            var fillId = (int)(format.FillId?.Value ?? 0);
            var font = fontId >= 0 && fontId < _fonts.Count ? _fonts[fontId] : null;
            var fill = fillId >= 0 && fillId < _fills.Count ? _fills[fillId] : null;

            return new CellStyle(
                Strike: IsOn(font?.Strike),
                Bold: IsOn(font?.Bold),
                Italic: IsOn(font?.Italic),
                Highlight: IsHighlightFill(fill));
        }

        private static bool IsHighlightFill(Fill? fill)
        {
            var pattern = fill?.PatternFill;
            if (pattern?.PatternType?.Value is not { } patternType)
            {
                return false;
            }

            // none = 没填充；gray125 是 Excel 的内置占位样式，不是人选的底色
            if (patternType == PatternValues.None || patternType == PatternValues.Gray125)
            {
                return false;
            }

            ColorType? color = pattern.ForegroundColor ?? (ColorType?)pattern.BackgroundColor;
            if (color is null || color.Auto?.Value == true)
            {
                return false;
            }

            var rgb = color.Rgb?.Value;
            if (!string.IsNullOrEmpty(rgb))
            {
                return IsHighlightRgb(rgb);
            }

            // 索引色 / 主题色没有可直接换算的 RGB：按「有显式底色」处理
            // （标准黄 / 绿这类高亮色在手工表格里多半落成 RGB，见下面 IsHighlightRgb）
            return color.Indexed is not null || color.Theme is not null;
        }

        /// <summary>
        /// 填充色算不算「强调」：白、灰、很浅的底色（例如表头常见的浅蓝 DDEBF7）不算。
        /// 用 HSV 饱和度做确定性判断 —— 黄色 FFFF00 为 1.0、浅绿 C6EFCE 约 0.17、
        /// 浅蓝 DDEBF7 约 0.10、浅灰 E7E6E6 约 0.004，阈值取 0.15。
        /// </summary>
        private static bool IsHighlightRgb(string rgb)
        {
            var hex = rgb.Trim();
            if (hex.Length == 8)
            {
                // AARRGGBB：全透明等于没有底色
                if (hex.StartsWith("00", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                hex = hex[2..];
            }

            if (hex.Length != 6
                || !int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
            {
                return false;
            }

            var r = (value >> 16) & 0xFF;
            var g = (value >> 8) & 0xFF;
            var b = value & 0xFF;
            var max = Math.Max(r, Math.Max(g, b));
            var min = Math.Min(r, Math.Min(g, b));
            if (max < 48)
            {
                // 接近纯黑也不算强调
                return false;
            }

            var saturation = (max - min) / (double)max;
            return saturation >= 0.15;
        }
    }

    private readonly record struct CellStyle(
        bool Strike = false, bool Bold = false, bool Italic = false, bool Highlight = false)
    {
        public static readonly CellStyle None = new();
    }

    private static string CellText(Cell cell, List<SharedStringItem> sharedStrings)
    {
        // 内联字符串（<is>）没有 CellValue
        if (cell.DataType?.Value == CellValues.InlineString)
        {
            return cell.InlineString?.InnerText ?? string.Empty;
        }

        var raw = cell.CellValue?.InnerText;
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        var type = cell.DataType?.Value;

        if (type == CellValues.SharedString)
        {
            // 共享字符串表里存的是下标，不是文本
            return int.TryParse(raw, out var index) && index >= 0 && index < sharedStrings.Count
                ? sharedStrings[index].InnerText
                : string.Empty;
        }

        if (type == CellValues.Boolean)
        {
            return raw == "1" ? "TRUE" : "FALSE";
        }

        // 数字、日期（数字 + 样式）、公式的缓存结果、显式字符串：原样给
        return raw;
    }
}
