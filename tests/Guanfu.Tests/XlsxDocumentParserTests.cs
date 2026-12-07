using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Guanfu.Documents;
using Guanfu.Domain;

namespace Guanfu.Tests;

/// <summary>
/// XLSX 解析：导入模板、字段清单这类表格现在能直接传进观复，也能解析成结构化表格。
/// 三条底线：不吐二进制乱码（.xls 明确说原因）、损坏文件不变成 500、稀疏行不错位。
/// </summary>
public class XlsxDocumentParserTests
{
    [Fact]
    public async Task 工作表变成标题加表格且共享字符串能还原()
    {
        var parser = new XlsxDocumentParser();
        Assert.True(parser.CanParse("导入模板.xlsx"));
        Assert.False(parser.CanParse("导入模板.csv"));

        var parsed = await parser.ParseAsync(new MemoryStream(BuildWorkbook()), "导入模板.xlsx", default);

        Assert.Null(parsed.Error);
        Assert.Equal(DocFormat.Spreadsheet.ToString(), parsed.Format);
        Assert.Equal("导入模板", parsed.Title);

        var heading = Assert.Single(parsed.Blocks.Where(b => b.Kind == BlockKind.Heading));
        Assert.Equal("字段清单", Assert.Single(heading.Inlines!).Text);
        Assert.Equal("字段清单", Assert.Single(parsed.Outline).Title);

        var table = Assert.Single(parsed.Blocks.Where(b => b.Kind == BlockKind.Table));
        // 表头是共享字符串（单元格里存的是下标），要还原成文本
        Assert.Equal(["字段", "说明"], table.Headers);

        // 表体只有一行：第一行已经当表头了
        var row = Assert.Single(table.Rows!);

        // 第二行故意只写 C 列：A、B 必须留空占位，不能把值挤到前面去
        Assert.Equal(string.Empty, row[0][0].Text);
        Assert.Equal(string.Empty, row[1][0].Text);
        Assert.Equal("订单号", row[2][0].Text);

        // 纯文本通道要给 agent 读：表头与数据都在，制表符分列
        Assert.Contains("字段\t说明", parsed.PlainText);
        Assert.Contains("\t\t订单号", parsed.PlainText);
    }

    [Fact]
    public async Task 旧版_xls_不吐乱码而是说明原因()
    {
        var parsed = await new XlsxDocumentParser().ParseAsync(
            new MemoryStream([0xD0, 0xCF, 0x11, 0xE0, 0x00]), "旧表.xls", default);

        Assert.NotNull(parsed.Error);
        Assert.Contains(".xls", parsed.Error);
        Assert.Empty(parsed.Blocks);
        Assert.Equal(string.Empty, parsed.PlainText);
    }

    [Fact]
    public async Task 损坏的_xlsx_返回错误而不是抛异常()
    {
        var parsed = await new XlsxDocumentParser().ParseAsync(
            new MemoryStream("这不是一个工作簿"u8.ToArray()), "坏的.xlsx", default);

        Assert.NotNull(parsed.Error);
        Assert.Empty(parsed.Blocks);
    }

    [Fact]
    public async Task 数字与布尔按原值给出不假装能还原显示格式()
    {
        // 日期在单元格里是「数字 + 样式」，这里只给数字本身 —— 不猜格式
        var bytes = BuildNumericWorkbook();
        var parsed = await new XlsxDocumentParser().ParseAsync(new MemoryStream(bytes), "数字.xlsx", default);

        var table = Assert.Single(parsed.Blocks.Where(b => b.Kind == BlockKind.Table));
        Assert.Equal("45901", table.Rows![0][0][0].Text);
        Assert.Equal("TRUE", table.Rows[0][1][0].Text);
    }

    [Fact]
    public async Task 列引用超出_Excel_的列上限按损坏文件处理()
    {
        // Excel 的最后一列是 XFD（16384 列），超出只可能是文件坏了或被人构造过 ——
        // 以前照着引用补空串，一个几 KB 的文件就能让这里申请几个 GB
        var parsed = await new XlsxDocumentParser().ParseAsync(
            new MemoryStream(BuildWorkbook("AAAAA1")), "坏的列号.xlsx", default);

        Assert.NotNull(parsed.Error);
        Assert.Contains("列上限", parsed.Error);
        Assert.Empty(parsed.Blocks);
    }

    [Fact]
    public async Task 最后一列_XFD_还在上限之内()
    {
        var parsed = await new XlsxDocumentParser().ParseAsync(
            new MemoryStream(BuildWorkbook("XFD2")), "边界.xlsx", default);

        Assert.Null(parsed.Error);
        var table = Assert.Single(parsed.Blocks.Where(b => b.Kind == BlockKind.Table));
        Assert.Equal(16384, table.Rows![0].Count);
        Assert.Equal("订单号", table.Rows[0][16383][0].Text);
    }

    [Fact]
    public async Task 行数乘列数超出总单元格上限按表格太大处理()
    {
        // 列上限只拦得住一行：每一行都照着最远的单元格补到 16384 列，
        // 20 行就是 32 万多个单元格（实测 1000 行的这种文件只有 6.6 KB，解析时申请约 1.5 GB）
        var parsed = await new XlsxDocumentParser().ParseAsync(
            new MemoryStream(BuildWideWorkbook(sheetCount: 1, rowsPerSheet: 20)), "太多行.xlsx", default);

        Assert.NotNull(parsed.Error);
        Assert.Contains("表格太大", parsed.Error);
        Assert.Contains("删掉用不到的行列", parsed.Error);
        Assert.Empty(parsed.Blocks);
    }

    [Fact]
    public async Task 总单元格数在上限之内照常解析()
    {
        // 15 行 × 16384 列 = 245760，在上限之内 —— 上限是总量，不是「宽表一律拒绝」
        var parsed = await new XlsxDocumentParser().ParseAsync(
            new MemoryStream(BuildWideWorkbook(sheetCount: 1, rowsPerSheet: 15)), "刚好够.xlsx", default);

        Assert.Null(parsed.Error);
        var table = Assert.Single(parsed.Blocks.Where(b => b.Kind == BlockKind.Table));
        Assert.Equal(14, table.Rows!.Count);
        Assert.All(table.Rows, row => Assert.Equal(16384, row.Count));
    }

    [Fact]
    public async Task 单元格总上限是整本工作簿的_拆成多个工作表绕不过()
    {
        // 每个工作表单看都在上限之内，加起来超了 —— 预算按整本算
        var parsed = await new XlsxDocumentParser().ParseAsync(
            new MemoryStream(BuildWideWorkbook(sheetCount: 2, rowsPerSheet: 10)), "分表.xlsx", default);

        Assert.NotNull(parsed.Error);
        Assert.Contains("表格太大", parsed.Error);
        Assert.Empty(parsed.Blocks);
    }

    /// <summary>
    /// 每一行只在最后一列（XFD）写一个字符的工作簿 —— 文件很小，展开后每行 16384 个单元格。
    /// </summary>
    private static byte[] BuildWideWorkbook(int sheetCount, int rowsPerSheet)
    {
        using var buffer = new MemoryStream();
        using (var document = SpreadsheetDocument.Create(buffer, SpreadsheetDocumentType.Workbook))
        {
            var workbookPart = document.AddWorkbookPart();
            workbookPart.Workbook = new Workbook();
            var sheets = workbookPart.Workbook.AppendChild(new Sheets());

            for (var index = 1; index <= sheetCount; index++)
            {
                var worksheetPart = workbookPart.AddNewPart<WorksheetPart>();
                var data = new SheetData();
                for (var row = 1u; row <= rowsPerSheet; row++)
                {
                    data.Append(MakeRow(row, MakeCell($"XFD{row}", "x", CellValues.String)));
                }

                worksheetPart.Worksheet = new Worksheet(data);
                sheets.Append(new Sheet
                {
                    Id = workbookPart.GetIdOfPart(worksheetPart),
                    SheetId = (uint)index,
                    Name = $"宽表{index}"
                });
            }

            workbookPart.Workbook.Save();
        }

        return buffer.ToArray();
    }

    private static byte[] BuildWorkbook(string lastReference = "C2")
    {
        using var buffer = new MemoryStream();
        using (var document = SpreadsheetDocument.Create(buffer, SpreadsheetDocumentType.Workbook))
        {
            var workbookPart = document.AddWorkbookPart();
            workbookPart.Workbook = new Workbook();

            var sharedPart = workbookPart.AddNewPart<SharedStringTablePart>();
            sharedPart.SharedStringTable = new SharedStringTable(
                new SharedStringItem(new Text("字段")),
                new SharedStringItem(new Text("说明")));

            var worksheetPart = workbookPart.AddNewPart<WorksheetPart>();
            worksheetPart.Worksheet = new Worksheet(new SheetData(
                MakeRow(1, MakeCell("A1", "0", CellValues.SharedString), MakeCell("B1", "1", CellValues.SharedString)),
                // 稀疏行：只有一列有值
                MakeRow(2, MakeCell(lastReference, "订单号", CellValues.String))));

            var sheets = workbookPart.Workbook.AppendChild(new Sheets());
            sheets.Append(new Sheet
            {
                Id = workbookPart.GetIdOfPart(worksheetPart),
                SheetId = 1,
                Name = "字段清单"
            });

            workbookPart.Workbook.Save();
        }

        return buffer.ToArray();
    }

    private static byte[] BuildNumericWorkbook()
    {
        using var buffer = new MemoryStream();
        using (var document = SpreadsheetDocument.Create(buffer, SpreadsheetDocumentType.Workbook))
        {
            var workbookPart = document.AddWorkbookPart();
            workbookPart.Workbook = new Workbook();

            var worksheetPart = workbookPart.AddNewPart<WorksheetPart>();
            worksheetPart.Worksheet = new Worksheet(new SheetData(
                MakeRow(1, MakeCell("A1", "日期", CellValues.String), MakeCell("B1", "是否启用", CellValues.String)),
                MakeRow(2,
                    // 数字：不带 DataType
                    new Cell { CellReference = "A2", CellValue = new CellValue("45901") },
                    MakeCell("B2", "1", CellValues.Boolean))));

            var sheets = workbookPart.Workbook.AppendChild(new Sheets());
            sheets.Append(new Sheet
            {
                Id = workbookPart.GetIdOfPart(worksheetPart),
                SheetId = 1,
                Name = "数字"
            });

            workbookPart.Workbook.Save();
        }

        return buffer.ToArray();
    }

    private static Row MakeRow(uint index, params Cell[] cells)
    {
        var row = new Row { RowIndex = index };
        row.Append(cells);
        return row;
    }

    private static Cell MakeCell(string reference, string value, CellValues type) => new()
    {
        CellReference = reference,
        DataType = type,
        CellValue = new CellValue(value)
    };
}
