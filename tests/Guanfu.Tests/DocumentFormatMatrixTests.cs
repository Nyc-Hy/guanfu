using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using Guanfu.Application.Services;
using Guanfu.Documents;
using Guanfu.Domain;
using Guanfu.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using S = DocumentFormat.OpenXml.Spreadsheet;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Guanfu.Tests;

/// <summary>
/// 文档格式=语义：9 种可解析格式的标记矩阵。
///
///   - Markdown：~~删除线~~ / ==高亮==（两样叠加时 ~~==x==~~）
///   - DOCX：run 级 / 样式链的 strike、w:highlight 与 w:shd 高亮
///   - XLSX：删除线的两条链（富文本 run 级 + cellXfs → font），以及单元格填充高亮
///   - HTML：del/s/strike、mark、style 里的 line-through / background-color
///   - DIFF：原生 -/+ 行（不改写补丁原文）
///   - PDF / TXT / CSV / JSON：无格式语义
///
/// 以及「入库即格式化」：doc_upload 返回时解析缓存里已经有带标记文本。
/// </summary>
public sealed class DocumentFormatMatrixTests : IDisposable
{
    private readonly string _root = TestDirectory.Create("wb-format-matrix-");

    public void Dispose()
    {
        TestDirectory.Delete(_root);
        GC.SuppressFinalize(this);
    }

    private static DocumentParserRegistry AllParsers() => new(
    [
        new MarkdownDocumentParser(),
        new DocxDocumentParser(),
        new PdfDocumentParser(),
        new DiffDocumentParser(),
        new JsonDocumentParser(),
        new HtmlDocumentParser(),
        new XlsxDocumentParser(),
        new PlainTextDocumentParser()
    ]);

    // ------------------------------------------------------------------
    // 能力矩阵
    // ------------------------------------------------------------------

    [Fact]
    public void 能力矩阵覆盖九种格式()
    {
        var capabilities = AllParsers().Capabilities().ToDictionary(c => c.Format);

        Assert.Equal(8, capabilities.Count);

        Assert.True(capabilities["Markdown"].SupportsStrike);
        Assert.True(capabilities["Markdown"].SupportsHighlight);
        Assert.False(capabilities["Markdown"].SupportsRevisions);

        Assert.True(capabilities["Docx"].SupportsStrike);
        Assert.True(capabilities["Docx"].SupportsHighlight);
        Assert.True(capabilities["Docx"].SupportsRevisions);

        Assert.True(capabilities["Spreadsheet"].SupportsStrike);
        Assert.True(capabilities["Spreadsheet"].SupportsHighlight);
        Assert.False(capabilities["Spreadsheet"].SupportsRevisions);

        Assert.True(capabilities["Html"].SupportsStrike);
        Assert.True(capabilities["Html"].SupportsHighlight);
        Assert.False(capabilities["Html"].SupportsRevisions);

        // 补丁的废弃/新增是原生 -/+ 行，记在修订里，不改写成 ~~/==
        Assert.False(capabilities["UnifiedDiff"].SupportsStrike);
        Assert.False(capabilities["UnifiedDiff"].SupportsHighlight);
        Assert.True(capabilities["UnifiedDiff"].SupportsRevisions);

        foreach (var plain in new[] { "Pdf", "PlainText", "Json" })
        {
            Assert.False(capabilities[plain].SupportsStrike, plain);
            Assert.False(capabilities[plain].SupportsHighlight, plain);
            Assert.False(capabilities[plain].SupportsRevisions, plain);
        }

        // 第 9 种格式 CSV 走纯文本兜底，没有格式语义
        Assert.IsType<PlainTextDocumentParser>(AllParsers().Resolve("数据.csv"));
    }

    // ------------------------------------------------------------------
    // Markdown
    // ------------------------------------------------------------------

    [Fact]
    public void Markdown_高亮与删除线都进结构也进纯文本()
    {
        var parsed = new MarkdownDocumentParser().Parse("正常 ==重点== 和 ~~废弃~~。");

        var inlines = parsed.Blocks.SelectMany(b => b.Inlines ?? []).ToList();
        var highlighted = inlines.Single(i => i.Highlight);
        Assert.Equal("重点", highlighted.Text);
        Assert.False(highlighted.Strike);

        var struck = inlines.Single(i => i.Strike);
        Assert.Equal("废弃", struck.Text);
        Assert.False(struck.Highlight);

        Assert.Contains("==重点==", parsed.PlainText);
        Assert.Contains("~~废弃~~", parsed.PlainText);
    }

    [Fact]
    public void Markdown_删除线包着高亮时两层标记都在()
    {
        var parsed = new MarkdownDocumentParser().Parse("~~==既废弃又强调==~~");

        var inline = Assert.Single(parsed.Blocks.SelectMany(b => b.Inlines ?? []));
        Assert.True(inline.Strike);
        Assert.True(inline.Highlight);
        Assert.Contains("~~==既废弃又强调==~~", parsed.PlainText);
    }

    // ------------------------------------------------------------------
    // DOCX
    // ------------------------------------------------------------------

    [Fact]
    public async Task Docx_高亮与删除线叠加都会保留标记()
    {
        using var stream = BuildDocx();

        var parsed = await new DocxDocumentParser().ParseAsync(stream, "highlight.docx", CancellationToken.None);

        var inlines = parsed.Blocks.SelectMany(b => b.Inlines ?? []).ToList();
        Assert.Contains(inlines, i => i.Text == "重点" && i.Highlight && !i.Strike);
        Assert.Contains(inlines, i => i.Text == "底纹强调" && i.Highlight && !i.Strike);
        Assert.Contains(inlines, i => i.Text == "白底不算" && !i.Highlight);

        var both = inlines.Single(i => i.Text == "废弃又强调");
        Assert.True(both.Strike);
        Assert.True(both.Highlight);

        // 相邻同状态片段合并成一段标记：w:highlight 与 w:shd 两个高亮 run 连在一起
        Assert.Contains("==重点底纹强调==", parsed.PlainText);
        Assert.Contains("~~==废弃又强调==~~", parsed.PlainText);
        Assert.Contains("白底不算", parsed.PlainText);
        Assert.DoesNotContain("==白底不算==", parsed.PlainText);
    }

    private static MemoryStream BuildDocx()
    {
        var stream = new MemoryStream();

        using (var document = WordprocessingDocument.Create(
                   stream, WordprocessingDocumentType.Document, autoSave: true))
        {
            var mainPart = document.AddMainDocumentPart();
            mainPart.Document = new W.Document(new W.Body());
            var body = mainPart.Document.Body!;

            var paragraph = new W.Paragraph();
            paragraph.Append(new W.Run(
                new W.RunProperties(new W.Highlight { Val = W.HighlightColorValues.Yellow }),
                new W.Text("重点")));
            paragraph.Append(new W.Run(
                new W.RunProperties(new W.Shading { Fill = "FFFF00" }),
                new W.Text("底纹强调")));
            paragraph.Append(new W.Run(
                new W.RunProperties(new W.Strike(), new W.Highlight { Val = W.HighlightColorValues.Yellow }),
                new W.Text("废弃又强调")));
            paragraph.Append(new W.Run(
                new W.RunProperties(new W.Shading { Fill = "FFFFFF" }),
                new W.Text("白底不算")));

            body.Append(paragraph);
            mainPart.Document.Save();
        }

        stream.Position = 0;
        return stream;
    }

    // ------------------------------------------------------------------
    // XLSX：删除线双形态（富文本 run 级 + cellXfs 样式级）
    // ------------------------------------------------------------------

    [Fact]
    public async Task Xlsx_删除线的富文本链与样式链都查得到_填充色高亮也认得()
    {
        var parsed = await new XlsxDocumentParser().ParseAsync(
            new MemoryStream(BuildStyledWorkbook()), "清单.xlsx", CancellationToken.None);

        Assert.Null(parsed.Error);
        var table = Assert.Single(parsed.Blocks.Where(b => b.Kind == BlockKind.Table));
        Assert.Equal(new[] { "字段", "说明" }, table.Headers);

        // A2：共享字符串里的富文本 run —— 第一个 run 划掉，第二个正常
        var runCell = table.Rows![0][0];
        Assert.Collection(
            runCell,
            first =>
            {
                Assert.Equal("旧字段", first.Text);
                Assert.True(first.Strike);
                Assert.False(first.Highlight);
            },
            second =>
            {
                Assert.Equal("新字段", second.Text);
                Assert.False(second.Strike);
            });

        // B2：cellXfs → fontId=1（font 带 strike）
        var styleStrike = Assert.Single(table.Rows[0][1]);
        Assert.Equal("样式划掉", styleStrike.Text);
        Assert.True(styleStrike.Strike);
        Assert.False(styleStrike.Highlight);

        // A3：内联字符串（<is>）里的富文本 run 级 strike
        var inlineStrike = Assert.Single(table.Rows[1][0]);
        Assert.Equal("内联划掉", inlineStrike.Text);
        Assert.True(inlineStrike.Strike);

        // B3：cellXfs → fillId=2（黄色填充）→ 高亮
        var fillHighlight = Assert.Single(table.Rows[1][1]);
        Assert.Equal("填充强调", fillHighlight.Text);
        Assert.True(fillHighlight.Highlight);
        Assert.False(fillHighlight.Strike);

        // 纯文本通道同样带标记，表头不带格式信息但正文带
        Assert.Contains("字段\t说明", parsed.PlainText);
        Assert.Contains("~~旧字段~~新字段\t~~样式划掉~~", parsed.PlainText);
        Assert.Contains("~~内联划掉~~\t==填充强调==", parsed.PlainText);
    }

    private static byte[] BuildStyledWorkbook()
    {
        using var buffer = new MemoryStream();
        using (var document = SpreadsheetDocument.Create(buffer, SpreadsheetDocumentType.Workbook))
        {
            var workbookPart = document.AddWorkbookPart();
            workbookPart.Workbook = new S.Workbook();

            var stylesPart = workbookPart.AddNewPart<WorkbookStylesPart>();
            stylesPart.Stylesheet = new S.Stylesheet(
                new S.Fonts(
                    new S.Font(),
                    new S.Font(new S.Strike())),
                new S.Fills(
                    new S.Fill(new S.PatternFill { PatternType = S.PatternValues.None }),
                    new S.Fill(new S.PatternFill { PatternType = S.PatternValues.Gray125 }),
                    new S.Fill(new S.PatternFill
                    {
                        PatternType = S.PatternValues.Solid,
                        ForegroundColor = new S.ForegroundColor { Rgb = "FFFFFF00" }
                    })),
                new S.CellFormats(
                    new S.CellFormat { FontId = 0, FillId = 0 },
                    new S.CellFormat { FontId = 1, FillId = 0 },
                    new S.CellFormat { FontId = 0, FillId = 2 }));
            stylesPart.Stylesheet.Save();

            var sharedPart = workbookPart.AddNewPart<SharedStringTablePart>();
            sharedPart.SharedStringTable = new S.SharedStringTable(
                new S.SharedStringItem(
                    new S.Run(new S.RunProperties(new S.Strike()), new S.Text("旧字段")),
                    new S.Run(new S.Text("新字段"))));

            var worksheetPart = workbookPart.AddNewPart<WorksheetPart>();
            worksheetPart.Worksheet = new S.Worksheet(new S.SheetData(
                new S.Row(
                    new S.Cell
                    {
                        CellReference = "A1",
                        DataType = S.CellValues.String,
                        CellValue = new S.CellValue("字段")
                    },
                    new S.Cell
                    {
                        CellReference = "B1",
                        DataType = S.CellValues.String,
                        CellValue = new S.CellValue("说明")
                    }),
                new S.Row(
                    new S.Cell
                    {
                        CellReference = "A2",
                        DataType = S.CellValues.SharedString,
                        CellValue = new S.CellValue("0")
                    },
                    new S.Cell
                    {
                        CellReference = "B2",
                        DataType = S.CellValues.String,
                        CellValue = new S.CellValue("样式划掉"),
                        StyleIndex = 1
                    }),
                new S.Row(
                    MakeInlineRunCell("A3", "内联划掉"),
                    new S.Cell
                    {
                        CellReference = "B3",
                        DataType = S.CellValues.String,
                        CellValue = new S.CellValue("填充强调"),
                        StyleIndex = 2
                    })));

            var sheets = workbookPart.Workbook.AppendChild(new S.Sheets());
            sheets.Append(new S.Sheet
            {
                Id = workbookPart.GetIdOfPart(worksheetPart),
                SheetId = 1,
                Name = "清单"
            });

            workbookPart.Workbook.Save();
        }

        return buffer.ToArray();
    }

    [Fact]
    public async Task Xlsx_白灰浅底色不算高亮_明显填充色才算强调()
    {
        var parsed = await new XlsxDocumentParser().ParseAsync(
            new MemoryStream(BuildFillWorkbook()), "底色.xlsx", CancellationToken.None);

        Assert.Null(parsed.Error);
        var table = Assert.Single(parsed.Blocks.Where(b => b.Kind == BlockKind.Table));
        var highlights = new Dictionary<string, bool>();
        foreach (var row in table.Rows!)
        {
            var cell = Assert.Single(Assert.Single(row));
            highlights[cell.Text] = cell.Highlight;
        }

        Assert.False(highlights["灰色底"]);
        Assert.False(highlights["浅蓝底"]);
        Assert.False(highlights["白色底"]);
        Assert.True(highlights["黄色高亮"]);
        Assert.True(highlights["浅绿高亮"]);

        Assert.Contains("==黄色高亮==", parsed.PlainText);
        Assert.Contains("==浅绿高亮==", parsed.PlainText);
        Assert.DoesNotContain("==灰色底==", parsed.PlainText);
        Assert.DoesNotContain("==浅蓝底==", parsed.PlainText);
        Assert.DoesNotContain("==白色底==", parsed.PlainText);
    }

    private static byte[] BuildFillWorkbook()
    {
        using var buffer = new MemoryStream();
        using (var document = SpreadsheetDocument.Create(buffer, SpreadsheetDocumentType.Workbook))
        {
            var workbookPart = document.AddWorkbookPart();
            workbookPart.Workbook = new S.Workbook();

            var stylesPart = workbookPart.AddNewPart<WorkbookStylesPart>();
            stylesPart.Stylesheet = new S.Stylesheet(
                new S.Fonts(new S.Font()),
                new S.Fills(
                    new S.Fill(new S.PatternFill { PatternType = S.PatternValues.None }),
                    new S.Fill(new S.PatternFill { PatternType = S.PatternValues.Gray125 }),
                    SolidFill("FFE7E6E6"),
                    SolidFill("FFDDEBF7"),
                    SolidFill("FFFFFFFF"),
                    SolidFill("FFFFFF00"),
                    SolidFill("FFC6EFCE")),
                new S.CellFormats(
                    new S.CellFormat { FontId = 0, FillId = 0 },
                    new S.CellFormat { FontId = 0, FillId = 2 },
                    new S.CellFormat { FontId = 0, FillId = 3 },
                    new S.CellFormat { FontId = 0, FillId = 4 },
                    new S.CellFormat { FontId = 0, FillId = 5 },
                    new S.CellFormat { FontId = 0, FillId = 6 }));
            stylesPart.Stylesheet.Save();

            var worksheetPart = workbookPart.AddNewPart<WorksheetPart>();
            worksheetPart.Worksheet = new S.Worksheet(new S.SheetData(
                new S.Row(
                    new S.Cell
                    {
                        CellReference = "A1",
                        DataType = S.CellValues.String,
                        CellValue = new S.CellValue("说明")
                    }),
                FillRow(2, "灰色底", 1),
                FillRow(3, "浅蓝底", 2),
                FillRow(4, "白色底", 3),
                FillRow(5, "黄色高亮", 4),
                FillRow(6, "浅绿高亮", 5)));

            var sheets = workbookPart.Workbook.AppendChild(new S.Sheets());
            sheets.Append(new S.Sheet
            {
                Id = workbookPart.GetIdOfPart(worksheetPart),
                SheetId = 1,
                Name = "底色"
            });

            workbookPart.Workbook.Save();
        }

        return buffer.ToArray();
    }

    private static S.Fill SolidFill(string rgb) => new(
        new S.PatternFill
        {
            PatternType = S.PatternValues.Solid,
            ForegroundColor = new S.ForegroundColor { Rgb = rgb }
        });

    private static S.Row FillRow(uint rowIndex, string text, uint styleIndex) => new(
        new S.Cell
        {
            CellReference = $"A{rowIndex}",
            DataType = S.CellValues.String,
            CellValue = new S.CellValue(text),
            StyleIndex = styleIndex
        })
    {
        RowIndex = rowIndex
    };

    private static S.Cell MakeInlineRunCell(string reference, string text) => new()
    {
        CellReference = reference,
        DataType = S.CellValues.InlineString,
        InlineString = new S.InlineString(
            new S.Run(new S.RunProperties(new S.Strike()), new S.Text(text)))
    };

    // ------------------------------------------------------------------
    // HTML
    // ------------------------------------------------------------------

    [Fact]
    public void Html_标签与行内样式里的格式语义都进标记()
    {
        const string html = """
            <html><body>
            <p>正常 <del>删掉的</del> 和 <mark>强调的</mark></p>
            <p><span style="text-decoration: line-through">样式划掉</span> <span style="background-color: yellow">背景强调</span></p>
            <p><s>废弃S</s> <strike>废弃STRIKE</strike> <b>粗体</b></p>
            </body></html>
            """;

        var parsed = HtmlDocumentParser.Parse(html, "report.html");

        var inlines = parsed.Blocks.SelectMany(b => b.Inlines ?? []).ToList();
        Assert.Contains(inlines, i => i.Text == "删掉的" && i.Strike && !i.Highlight);
        Assert.Contains(inlines, i => i.Text == "强调的" && i.Highlight && !i.Strike);
        Assert.Contains(inlines, i => i.Text == "样式划掉" && i.Strike);
        Assert.Contains(inlines, i => i.Text == "背景强调" && i.Highlight);
        Assert.Contains(inlines, i => i.Text == "废弃S" && i.Strike);
        Assert.Contains(inlines, i => i.Text == "废弃STRIKE" && i.Strike);
        Assert.Contains(inlines, i => i.Text == "粗体" && i.Bold);

        Assert.Contains("~~删掉的~~", parsed.PlainText);
        Assert.Contains("==强调的==", parsed.PlainText);
        Assert.Contains("~~样式划掉~~", parsed.PlainText);
        Assert.Contains("==背景强调==", parsed.PlainText);
    }

    // ------------------------------------------------------------------
    // DIFF 与无格式语义的格式
    // ------------------------------------------------------------------

    [Fact]
    public async Task Diff_保留原生加减行不改写成标记()
    {
        const string patch = """
            --- a/a.txt
            +++ b/a.txt
            @@ -1,2 +1,2 @@
             keep
            -old
            +new
            """;

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(patch));
        var parsed = await new DiffDocumentParser().ParseAsync(stream, "change.patch", CancellationToken.None);

        Assert.Contains(parsed.Revisions, r => r.Kind == RevisionKindName.Delete && r.Text.Contains("old"));
        Assert.Contains(parsed.Revisions, r => r.Kind == RevisionKindName.Insert && r.Text.Contains("new"));
        Assert.DoesNotContain("~~old~~", parsed.PlainText);
        Assert.DoesNotContain("==new==", parsed.PlainText);
    }

    [Theory]
    [InlineData("note.txt")]
    [InlineData("data.csv")]
    [InlineData("data.json")]
    public async Task 纯文本类格式没有格式语义_标记按字面保留(string fileName)
    {
        var content = fileName.EndsWith(".json", StringComparison.Ordinal)
            ? "{\"note\":\"~~废弃~~ ==强调==\"}"
            : "~~废弃~~,==强调==";

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
        var parsed = await AllParsers().Resolve(fileName).ParseAsync(stream, fileName, CancellationToken.None);

        var inlines = parsed.Blocks.SelectMany(b => b.Inlines ?? []).ToList();
        Assert.DoesNotContain(inlines, i => i.Strike || i.Highlight);
        Assert.Contains("~~废弃~~", parsed.PlainText);
    }

    // ------------------------------------------------------------------
    // 入库即格式化
    // ------------------------------------------------------------------

    [Fact]
    public async Task 入库即解析_上传返回时缓存里已有带标记文本()
    {
        using var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var task = await host.Tasks.CreateAsync(project.Id, "入库即格式化");

        var service = new DocumentService(
            host.Db,
            new DocumentParserRegistry([new MarkdownDocumentParser()]),
            new FileDocumentStore(Options.Create(new GuanfuOptions { HomeDirectory = _root })),
            host.Clock);

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("正常 ~~已废弃~~ 和 ==要强调==。"));
        var document = await service.UploadAsync(task.Id, "需求.md", stream);

        // 没有等后台回填：上传返回时解析缓存已经写进去了
        var cached = await host.Db.DocumentParses
            .Where(p => p.DocumentId == document.Id)
            .ToListAsync();
        var parse = Assert.Single(cached);
        Assert.Equal(new MarkdownDocumentParser().ParserVersion, parse.ParserVersion);

        var text = await service.GetTextAsync(document.Id);
        Assert.Contains("~~已废弃~~", text);
        Assert.Contains("==要强调==", text);
    }
}
