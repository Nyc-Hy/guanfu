using System.Text;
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
/// 刻意不做的事：
///   - 不解析样式：日期、百分比、货币在单元格里是**数字 + 样式**，这里只取数字本身 ——
///     假装能还原显示格式就是在给 agent 喂假数据。要显示效果请看原件。
///   - 不解析公式：取的是公式的**缓存结果**（Excel 保存时写进去的那个值）。
///   - 旧版 .xls（BIFF 二进制）不支持解析：OpenXml 只认 OOXML 包。文件照样原样留档，
///     但解析结果里明确写清「请另存为 .xlsx」，不拿纯文本兜底去吐二进制乱码。
/// </summary>
public sealed class XlsxDocumentParser : IDocumentParser
{
    public DocFormat Format => DocFormat.Spreadsheet;

    public int ParserVersion => 1;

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
            // 损坏 / 不是 xlsx 的文件：包格式异常不能穿到上层（上层只认 IO 异常，
            // 接不住就变成页面 500）。解析器自己兜住，返回空结果 + 明确错误信息。
            return ParseFailure.Create(fileName, DocFormat.Spreadsheet, ex, "xlsx 文件损坏或不是有效的 Excel 工作簿");
        }
    }

    private static ParsedDocDto ParseWorkbook(SpreadsheetDocument workbook, string fileName)
    {
        var blocks = new List<ParsedBlockDto>();
        var outline = new List<ParsedOutlineDto>();
        var plain = new StringBuilder();

        var workbookPart = workbook.WorkbookPart;
        var sheets = workbookPart?.Workbook?.Sheets?.Elements<Sheet>().ToList() ?? [];
        var sharedStrings = workbookPart?.SharedStringTablePart?.SharedStringTable?
            .Elements<SharedStringItem>().ToList() ?? [];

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
            var table = BuildTable(rows, sharedStrings, plain);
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

    /// <summary>
    /// 第一行当表头，其余行是表体。全空的行丢掉（Excel 里常留着大片空行）。
    /// 单元格按 <c>r="C7"</c> 的列号归位 —— 稀疏行不能靠「第几个 cell」猜列，
    /// 那样空列一被跳过，后面整张表都错位。
    /// </summary>
    private static ParsedBlockDto? BuildTable(
        List<Row> rows,
        List<SharedStringItem> sharedStrings,
        StringBuilder plain)
    {
        List<string>? headers = null;
        // 行 → 单元格 → 行内片段，三层，与 ParsedBlockDto.Rows 的形状一致
        var body = new List<IReadOnlyList<IReadOnlyList<ParsedInlineDto>>>();

        foreach (var row in rows)
        {
            var cells = new List<string>();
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
                    cells.Add(string.Empty);
                }

                cells[index] = CellText(cell, sharedStrings);
            }

            if (cells.All(string.IsNullOrEmpty))
            {
                continue;
            }

            plain.Append(string.Join('\t', cells)).Append('\n');

            if (headers is null)
            {
                headers = cells;
                continue;
            }

            body.Add(cells
                .Select(text => (IReadOnlyList<ParsedInlineDto>)[new ParsedInlineDto(text)])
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
