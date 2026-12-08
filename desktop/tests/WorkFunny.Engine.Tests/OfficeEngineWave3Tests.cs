using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Presentation;
using DocumentFormat.OpenXml.Validation;
using DocumentFormat.OpenXml.Wordprocessing;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Office;
using WorkFunny.Engine.Tools;
using A = DocumentFormat.OpenXml.Drawing;
using C = DocumentFormat.OpenXml.Drawing.Charts;
using P = DocumentFormat.OpenXml.Presentation;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace WorkFunny.Engine.Tests;

public sealed class OfficeEngineWave3Tests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_w3_office_{Guid.NewGuid():N}");

    // Valid 1x1 blue PNG (68 bytes)
    private static readonly byte[] MinimalPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPj/HwADBwIAMCbHYQAAAABJRU5ErkJggg==");

    public OfficeEngineWave3Tests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private string WriteSamplePng(string fileName = "sample.png")
    {
        var path = Path.Combine(_tempDir, fileName);
        File.WriteAllBytes(path, MinimalPngBytes);
        return path;
    }

    private string WriteMinimal3PagePdf(string fileName = "sample.pdf")
    {
        var path = Path.Combine(_tempDir, fileName);
        var objects = new List<string>
        {
            "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n",
            "2 0 obj\n<< /Type /Pages /Kids [3 0 R 4 0 R 5 0 R] /Count 3 >>\nendobj\n",
            "3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 6 0 R /Resources << /Font << /F1 9 0 R >> >> >>\nendobj\n",
            "4 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 7 0 R /Resources << /Font << /F1 9 0 R >> >> >>\nendobj\n",
            "5 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 8 0 R /Resources << /Font << /F1 9 0 R >> >> >>\nendobj\n",
        };

        for (var p = 1; p <= 3; p++)
        {
            var stream = $"BT /F1 14 Tf 72 720 Td (Page {p} Executive Summary Content) Tj ET";
            objects.Add($"{5 + p} 0 obj\n<< /Length {Encoding.ASCII.GetByteCount(stream)} >>\nstream\n{stream}\nendstream\nendobj\n");
        }
        objects.Add("9 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n");

        var sb = new StringBuilder();
        sb.Append("%PDF-1.4\n");
        var offsets = new List<int> { 0 };
        foreach (var obj in objects)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(sb.ToString()));
            sb.Append(obj);
        }

        var xrefStart = Encoding.ASCII.GetByteCount(sb.ToString());
        sb.Append($"xref\n0 {objects.Count + 1}\n");
        sb.Append("0000000000 65535 f \n");
        for (var i = 1; i < offsets.Count; i++)
        {
            sb.Append($"{offsets[i]:0000000000} 00000 n \n");
        }
        sb.Append($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xrefStart}\n%%EOF\n");
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes(sb.ToString()));
        return path;
    }

    [Fact]
    public void Read_ExcelStructuredModes_IncludeColumnLettersFormulasAndAnchorErrors()
    {
        var engine = new OfficeEngine();
        var xlsxPath = Path.Combine(_tempDir, "sales.xlsx");

        engine.WriteExcelAdvanced(xlsxPath,
        [
            new ExcelSheetWriteSpec(
                Name: "Revenue",
                Headers: ["Month", "Units", "Revenue"],
                Rows:
                [
                    ["Jan", "10", "1200"],
                    ["Feb", "15", "=B3*120"],
                    ["Mar", "20", "2400"]
                ],
                Theme: "corporate_blue",
                Chart: new ExcelChartSpec(Type: "bar", Title: "Monthly Revenue", CategoryColumn: "Month", ValueColumns: ["Revenue"])),
            new ExcelSheetWriteSpec(
                Name: "Costs",
                Headers: ["Category", "Cost"],
                Rows: [["Cloud", "500"]])
        ]);

        var content = engine.Read(new OfficeReadRequest(
            Path: xlsxPath,
            Mode: "content",
            SheetName: "Revenue",
            RowOffset: 1,
            RowLimit: 2,
            IncludeFormulas: true));
        Assert.Contains("| Row | A | B | C |", content);
        Assert.Contains("| 2 | Jan | 10 | 1200 |", content);
        Assert.Contains("| 3 | Feb | 15 |", content);
        Assert.Contains("=B3*120", content);
        Assert.DoesNotContain("| 4 | Mar |", content);

        var overview = engine.Read(new OfficeReadRequest(xlsxPath, Mode: "overview"));
        Assert.Contains("Revenue", overview);
        Assert.Contains("formulas=1", overview);
        Assert.Contains("Costs", overview);

        var inventory = engine.Read(new OfficeReadRequest(xlsxPath, Mode: "inventory"));
        Assert.Contains("charts=1", inventory);

        var ex = Assert.Throws<ToolExecutionException>(() =>
            engine.Read(new OfficeReadRequest(xlsxPath, Mode: "content", SheetName: "NonExistent")));
        Assert.Equal(ToolErrorCode.OFFICE_ANCHOR_NOT_FOUND, ex.ErrorCode);
        Assert.Contains("Revenue", ex.Diagnostics);
        Assert.Contains("Costs", ex.Diagnostics);
    }

    [Fact]
    public void Read_DocxHeaderFooterTextboxCommentsRevisions_PptxGroupInventory_AndPdfPagination()
    {
        var engine = new OfficeEngine();

        // 1. DOCX with Header, Footer, Textbox, Comment, Tracked Changes
        var docxPath = Path.Combine(_tempDir, "rich-read.docx");
        using (var doc = WordprocessingDocument.Create(docxPath, WordprocessingDocumentType.Document))
        {
            var mainPart = doc.AddMainDocumentPart();
            var headerPart = mainPart.AddNewPart<HeaderPart>();
            headerPart.Header = new Header(new Paragraph(new W.Run(new W.Text("CONFIDENTIAL HEADER"))));
            var footerPart = mainPart.AddNewPart<FooterPart>();
            footerPart.Footer = new Footer(new Paragraph(new W.Run(new W.Text("FOOTER PAGE"))));
            var commentsPart = mainPart.AddNewPart<WordprocessingCommentsPart>();
            commentsPart.Comments = new W.Comments(
                new W.Comment(new Paragraph(new W.Run(new W.Text("Please verify Q4 figure"))))
                {
                    Id = "1",
                    Author = "Reviewer",
                    Date = DateTime.UtcNow
                });

            mainPart.Document = new Document(
                new Body(
                    new Paragraph(
                        new W.Run(new W.Text("Base text ")),
                        new W.InsertedRun(new W.Run(new W.Text("added text"))) { Id = "1", Author = "Alice", Date = DateTime.UtcNow },
                        new W.DeletedRun(new W.Run(new W.DeletedText("old text"))) { Id = "2", Author = "Alice", Date = DateTime.UtcNow }),
                    new Paragraph(
                        new W.Run(
                            new W.Picture(
                                new DocumentFormat.OpenXml.Vml.Shape(
                                    new DocumentFormat.OpenXml.Vml.TextBox(
                                        new W.TextBoxContent(
                                            new Paragraph(new W.Run(new W.Text("Inside Textbox Note"))))))))),
                    new SectionProperties(
                        new HeaderReference { Type = HeaderFooterValues.Default, Id = mainPart.GetIdOfPart(headerPart) },
                        new FooterReference { Type = HeaderFooterValues.Default, Id = mainPart.GetIdOfPart(footerPart) })));
            mainPart.Document.Save();
        }

        var docxContent = engine.Read(new OfficeReadRequest(docxPath, Mode: "content"));
        Assert.Contains("CONFIDENTIAL HEADER", docxContent);
        Assert.Contains("FOOTER PAGE", docxContent);
        Assert.Contains("[+INS(Alice): added text]", docxContent);
        Assert.Contains("[-DEL(Alice): old text]", docxContent);
        Assert.Contains("[Textbox] Inside Textbox Note", docxContent);
        Assert.Contains("Please verify Q4 figure", docxContent);

        var docxOverview = engine.Read(new OfficeReadRequest(docxPath, Mode: "overview"));
        Assert.Contains("Headers: 1, Footers: 1, Comments: 1, Textboxes: 1, TrackedChanges: 2", docxOverview);

        // 2. PPTX with GroupShape + Speaker Notes + Inventory coordinates %
        var pptxPath = Path.Combine(_tempDir, "group-read.pptx");
        using (var ppt = PresentationDocument.Create(pptxPath, PresentationDocumentType.Presentation))
        {
            var presPart = ppt.AddPresentationPart();
            presPart.Presentation = new P.Presentation(
                new SlideSize { Cx = 12192000, Cy = 6858000, Type = SlideSizeValues.Screen16x9 },
                new SlideIdList());
            var masterPart = presPart.AddNewPart<SlideMasterPart>();
            masterPart.SlideMaster = new SlideMaster(
                new CommonSlideData(new ShapeTree(
                    new P.NonVisualGroupShapeProperties(
                        new P.NonVisualDrawingProperties { Id = 1U, Name = "" },
                        new P.NonVisualGroupShapeDrawingProperties(),
                        new ApplicationNonVisualDrawingProperties()),
                    new GroupShapeProperties(new A.TransformGroup()))),
                new P.ColorMap
                {
                    Background1 = A.ColorSchemeIndexValues.Light1,
                    Text1 = A.ColorSchemeIndexValues.Dark1,
                    Background2 = A.ColorSchemeIndexValues.Light2,
                    Text2 = A.ColorSchemeIndexValues.Dark2,
                    Accent1 = A.ColorSchemeIndexValues.Accent1,
                    Accent2 = A.ColorSchemeIndexValues.Accent2,
                    Accent3 = A.ColorSchemeIndexValues.Accent3,
                    Accent4 = A.ColorSchemeIndexValues.Accent4,
                    Accent5 = A.ColorSchemeIndexValues.Accent5,
                    Accent6 = A.ColorSchemeIndexValues.Accent6,
                    Hyperlink = A.ColorSchemeIndexValues.Hyperlink,
                    FollowedHyperlink = A.ColorSchemeIndexValues.FollowedHyperlink
                },
                new SlideLayoutIdList(new SlideLayoutId { Id = 2147483649U, RelationshipId = "rId1" }));
            var layoutPart = masterPart.AddNewPart<SlideLayoutPart>("rId1");
            layoutPart.SlideLayout = new SlideLayout(new CommonSlideData(new ShapeTree(
                new P.NonVisualGroupShapeProperties(
                    new P.NonVisualDrawingProperties { Id = 1U, Name = "" },
                    new P.NonVisualGroupShapeDrawingProperties(),
                    new ApplicationNonVisualDrawingProperties()),
                new GroupShapeProperties(new A.TransformGroup()))));
            layoutPart.AddPart(masterPart);
            presPart.Presentation.SlideMasterIdList = new SlideMasterIdList(
                new SlideMasterId { Id = 2147483648U, RelationshipId = presPart.GetIdOfPart(masterPart) });

            var slidePart = presPart.AddNewPart<SlidePart>();
            slidePart.AddPart(layoutPart);
            var groupShape = new P.GroupShape(
                new P.NonVisualGroupShapeProperties(
                    new P.NonVisualDrawingProperties { Id = 2U, Name = "CardGroup" },
                    new P.NonVisualGroupShapeDrawingProperties(),
                    new ApplicationNonVisualDrawingProperties()),
                new GroupShapeProperties(
                    new A.TransformGroup(
                        new A.Offset { X = 1219200L, Y = 685800L },
                        new A.Extents { Cx = 6096000L, Cy = 3429000L },
                        new A.ChildOffset { X = 0L, Y = 0L },
                        new A.ChildExtents { Cx = 6096000L, Cy = 3429000L })),
                new P.Shape(
                    new P.NonVisualShapeProperties(
                        new P.NonVisualDrawingProperties { Id = 3U, Name = "GroupedLabel" },
                        new P.NonVisualShapeDrawingProperties(),
                        new ApplicationNonVisualDrawingProperties()),
                    new P.ShapeProperties(
                        new A.Transform2D(new A.Offset { X = 0L, Y = 0L }, new A.Extents { Cx = 3048000L, Cy = 1371600L }),
                        new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle }),
                    new P.TextBody(
                        new A.BodyProperties(),
                        new A.ListStyle(),
                        new A.Paragraph(new A.Run(new A.Text("Inside Group Text"))))));

            slidePart.Slide = new Slide(new CommonSlideData(new ShapeTree(
                new P.NonVisualGroupShapeProperties(
                    new P.NonVisualDrawingProperties { Id = 1U, Name = "" },
                    new P.NonVisualGroupShapeDrawingProperties(),
                    new ApplicationNonVisualDrawingProperties()),
                new GroupShapeProperties(new A.TransformGroup()),
                groupShape)));
            slidePart.Slide.Save();
            OfficePptxUpdater.SetSlideNotes(presPart, slidePart, "Presenter talking points here.");
            presPart.Presentation.SlideIdList!.AppendChild(new SlideId { Id = 256U, RelationshipId = presPart.GetIdOfPart(slidePart) });
            presPart.Presentation.Save();
        }

        var pptxContent = engine.Read(new OfficeReadRequest(pptxPath, Mode: "content"));
        Assert.Contains("Inside Group Text", pptxContent);
        Assert.Contains("Presenter talking points here.", pptxContent);

        var pptxInventory = engine.Read(new OfficeReadRequest(pptxPath, Mode: "inventory"));
        Assert.Contains("Id=3 Name=\"GroupedLabel\"", pptxInventory);
        Assert.Contains("Pos=(10.0%, 10.0%, 25.0%, 20.0%)", pptxInventory);

        // 3. PDF pagination
        var pdfPath = WriteMinimal3PagePdf();
        var pdfSlice = engine.Read(new OfficeReadRequest(pdfPath, Mode: "content", PageStart: 2, PageLimit: 1));
        Assert.Contains("## Page 2", pdfSlice);
        Assert.Contains("Page 2 Executive Summary Content", pdfSlice);
        Assert.DoesNotContain("## Page 1", pdfSlice);
        Assert.DoesNotContain("## Page 3", pdfSlice);
    }

    [Fact]
    public void DocxUpdater_CrossRunReplace_PreservesFormatting_EmitsValidTrackChanges_AndClonesTableRow()
    {
        var templatePath = Path.Combine(_tempDir, "contract-template.docx");
        var outPath = Path.Combine(_tempDir, "contract-updated.docx");
        var trackedPath = Path.Combine(_tempDir, "contract-tracked.docx");

        using (var doc = WordprocessingDocument.Create(templatePath, WordprocessingDocumentType.Document))
        {
            var mainPart = doc.AddMainDocumentPart();
            var headerPart = mainPart.AddNewPart<HeaderPart>();
            headerPart.Header = new Header(
                new Paragraph(
                    new W.Run(new W.RunProperties(new Bold()), new W.Text("{{COMP")),
                    new W.Run(new W.Text("ANY}}"))));

            var table = new W.Table(
                new TableProperties(new TableBorders(new TopBorder { Val = BorderValues.Single, Size = 4 })),
                new TableGrid(new GridColumn { Width = "3000" }, new GridColumn { Width = "3000" }),
                new W.TableRow(
                    new TableRowProperties(new TableHeader()),
                    new W.TableCell(new Paragraph(new W.Run(new W.Text("Item")))),
                    new W.TableCell(new Paragraph(new W.Run(new W.Text("Amount"))))),
                new W.TableRow(
                    new W.TableCell(
                        new TableCellProperties(new W.Shading { Val = ShadingPatternValues.Clear, Color = "auto", Fill = "F3F4F6" }),
                        new Paragraph(new W.Run(new W.RunProperties(new Bold(), new W.Color { Val = "047857" }), new W.Text("TemplateItem")))),
                    new W.TableCell(
                        new TableCellProperties(new W.Shading { Val = ShadingPatternValues.Clear, Color = "auto", Fill = "F3F4F6" }),
                        new Paragraph(new W.Run(new W.Text("100"))))));

            // Fragmented across 3 runs: first run is bold + #1E40AF
            var fragmentedPara = new Paragraph(
                new W.Run(
                    new W.RunProperties(new Bold(), new W.Color { Val = "1E40AF" }),
                    new W.Text("Client: {{CUST")),
                new W.Run(
                    new W.RunProperties(new Italic()),
                    new W.Text("OMER_")),
                new W.Run(
                    new W.Text("NAME}} signed.")));

            mainPart.Document = new Document(
                new Body(
                    fragmentedPara,
                    table,
                    new SectionProperties(new HeaderReference { Type = HeaderFooterValues.Default, Id = mainPart.GetIdOfPart(headerPart) })));
            mainPart.Document.Save();
        }

        var updater = new OfficeDocxUpdater();

        // 1. Direct lossless replacement + clone_template_row
        var res = updater.Update(new DocxUpdateRequest(
            Path: templatePath,
            OutputPath: outPath,
            TrackChanges: false,
            Replacements:
            [
                new DocxTextReplacement("{{CUSTOMER_NAME}}", "Acme Corp"),
                new DocxTextReplacement("{{COMPANY}}", "WorkFunny Ltd")
            ],
            TableOps:
            [
                new DocxTableOp(
                    Action: "clone_template_row",
                    TableIndex: 0,
                    TemplateRowIndex: 1,
                    Rows: [["License A", "5000"], ["License B", "8000"]])
            ]));

        Assert.Equal(2, res.ReplacementsApplied);
        Assert.Equal(2, res.TableOpsApplied);

        using (var outDoc = WordprocessingDocument.Open(outPath, isEditable: false))
        {
            var body = outDoc.MainDocumentPart!.Document!.Body!;
            var firstPara = body.Elements<Paragraph>().First();
            Assert.Equal("Client: Acme Corp signed.", firstPara.InnerText);
            var firstRun = firstPara.Elements<W.Run>().First();
            Assert.NotNull(firstRun.RunProperties?.Bold);
            Assert.Equal("1E40AF", firstRun.RunProperties?.Color?.Val?.Value);

            var headerText = outDoc.MainDocumentPart.HeaderParts.First().Header!.InnerText;
            Assert.Equal("WorkFunny Ltd", headerText);

            var tblRows = body.Elements<W.Table>().First().Elements<W.TableRow>().ToList();
            Assert.Equal(4, tblRows.Count);
            Assert.Equal("License A", tblRows[2].Elements<W.TableCell>().First().InnerText);
            Assert.Equal("F3F4F6", tblRows[2].Elements<W.TableCell>().First().TableCellProperties?.Shading?.Fill?.Value);
            Assert.Equal("047857", tblRows[2].Elements<W.TableCell>().First().Descendants<W.Color>().First().Val?.Value);

            var validator = new OpenXmlValidator(FileFormatVersions.Office2021);
            var errors = validator.Validate(outDoc).ToList();
            Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors.Select(e => $"{e.Path?.XPath}: {e.Description}")));
        }

        // Original template untouched
        using (var origDoc = WordprocessingDocument.Open(templatePath, isEditable: false))
        {
            Assert.Contains("{{CUST", origDoc.MainDocumentPart!.Document!.Body!.InnerText);
        }

        // 2. TrackChanges mode emits valid <w:del> + <w:ins>
        var trackRes = updater.Update(new DocxUpdateRequest(
            Path: templatePath,
            OutputPath: trackedPath,
            TrackChanges: true,
            Author: "AuditBot",
            Replacements: [new DocxTextReplacement("{{CUSTOMER_NAME}}", "GlobalTech")]));
        Assert.True(trackRes.TrackChangesEnabled);
        Assert.Equal(1, trackRes.ReplacementsApplied);

        using (var trDoc = WordprocessingDocument.Open(trackedPath, isEditable: false))
        {
            var body = trDoc.MainDocumentPart!.Document!.Body!;
            var del = body.Descendants<W.DeletedRun>().Single();
            var ins = body.Descendants<W.InsertedRun>().Single();
            Assert.Equal("AuditBot", del.Author?.Value);
            Assert.Equal("AuditBot", ins.Author?.Value);
            Assert.Equal("{{CUSTOMER_NAME}}", del.Descendants<W.DeletedText>().Single().Text);
            Assert.Equal("GlobalTech", ins.Descendants<W.Text>().Single().Text);

            var validator = new OpenXmlValidator(FileFormatVersions.Office2021);
            var errors = validator.Validate(trDoc).ToList();
            Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors.Select(e => $"{e.Path?.XPath}: {e.Description}")));
        }

        // 3. Missing anchor throws OFFICE_ANCHOR_NOT_FOUND
        var anchorEx = Assert.Throws<ToolExecutionException>(() => updater.Update(new DocxUpdateRequest(
            Path: templatePath,
            TableOps: [new DocxTableOp("set_cell", TableIndex: 5, RowIndex: 0, ColumnIndex: 0, Value: "x")])));
        Assert.Equal(ToolErrorCode.OFFICE_ANCHOR_NOT_FOUND, anchorEx.ErrorCode);
    }

    [Fact]
    public void WriteDocxAdvanced_All8BlockTypesAndDocConfig_PassOpenXmlValidator()
    {
        var engine = new OfficeEngine();
        var docxPath = Path.Combine(_tempDir, "rich-doc.docx");
        var imgPath = WriteSamplePng("doc-chart.png");

        engine.WriteDocxAdvanced(
            docxPath,
            [
                new DocxRichBlockSpec("heading", "Executive Quarterly Report", Level: 1),
                new DocxRichBlockSpec("paragraph", "This document exercises all 8 commercial Word block types."),
                new DocxRichBlockSpec("bullet_list", Items: ["Revenue grew 24% YoY", "Retention reached 96%"]),
                new DocxRichBlockSpec("numbered_list", Items: ["Finalize Q1 budget", "Expand enterprise team"]),
                new DocxRichBlockSpec("callout", Text: "Margin improved by 3.2 percentage points.", CalloutTitle: "Key Insight", CalloutStyle: "success"),
                new DocxRichBlockSpec(
                    "table",
                    Rows: [["Region", "Revenue", "Growth"], ["APAC", "$1.2M", "+28%"], ["EMEA", "$0.9M", "+19%"]],
                    RepeatHeaderRow: true,
                    ColumnWidthsPct: [40, 30, 30]),
                new DocxRichBlockSpec("image", ImagePath: imgPath, WidthPx: 320, HeightPx: 180),
                new DocxRichBlockSpec("page_break"),
                new DocxRichBlockSpec("heading", "Appendix", Level: 2),
                new DocxRichBlockSpec("paragraph", "End of report.")
            ],
            new DocxConfigSpec(
                PaperSize: "A4",
                MarginTopInches: 0.8,
                MarginBottomInches: 0.8,
                MarginLeftInches: 0.9,
                MarginRightInches: 0.9,
                HeaderText: "WorkFunny Commercial Report",
                FooterPageNumbers: true,
                FooterText: "Confidential",
                Theme: "executive_navy"));

        using var doc = WordprocessingDocument.Open(docxPath, isEditable: false);
        var mainPart = doc.MainDocumentPart!;
        Assert.NotNull(mainPart.StyleDefinitionsPart);
        Assert.NotNull(mainPart.NumberingDefinitionsPart);
        Assert.Single(mainPart.HeaderParts);
        Assert.Single(mainPart.FooterParts);
        Assert.Single(mainPart.ImageParts);
        Assert.NotEmpty(mainPart.Document!.Body!.Descendants<W.TableHeader>());

        var validator = new OpenXmlValidator(FileFormatVersions.Office2021);
        var errors = validator.Validate(doc).ToList();
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors.Select(e => $"{e.Path?.XPath}: {e.Description}")));
    }

    [Fact]
    public void WriteExcelAdvanced_ThemesFormatsTotalRowAndCharts_PassOpenXmlValidator()
    {
        var engine = new OfficeEngine();
        var xlsxPath = Path.Combine(_tempDir, "commercial-report.xlsx");

        engine.WriteExcelAdvanced(xlsxPath,
        [
            new ExcelSheetWriteSpec(
                Name: "BarData",
                Headers: ["Quarter", "Revenue", "Margin", "LaunchDate", "Orders"],
                Rows:
                [
                    ["Q1", "125000.5", "22.5%", "2026-03-31", "120"],
                    ["Q2", "158000", "24.0%", "2026-06-30", "145"],
                    ["Q3", "189500.25", "26.2%", "2026-09-30", "178"]
                ],
                Theme: "finance_green",
                ColumnFormats:
                [
                    new ExcelColumnFormat(ColumnIndex: 1, Format: "text"),
                    new ExcelColumnFormat(ColumnIndex: 2, Format: "currency"),
                    new ExcelColumnFormat(ColumnIndex: 3, Format: "percent"),
                    new ExcelColumnFormat(ColumnIndex: 4, Format: "date"),
                    new ExcelColumnFormat(ColumnIndex: 5, Format: "integer")
                ],
                FreezeTopRow: true,
                AutoFilter: true,
                TotalRow: true,
                TotalRowFunction: "SUM",
                TotalColumns: [2, 5],
                Chart: new ExcelChartSpec(Type: "bar", Title: "Quarterly Revenue", CategoryColumn: "Quarter", ValueColumns: ["Revenue"])),
            new ExcelSheetWriteSpec(
                Name: "LineData",
                Headers: ["Month", "ActiveUsers"],
                Rows: [["Jan", "1000"], ["Feb", "1450"], ["Mar", "2100"]],
                Theme: "warm_amber",
                Chart: new ExcelChartSpec(Type: "line", Title: "User Growth", CategoryColumn: "Month", ValueColumns: ["ActiveUsers"])),
            new ExcelSheetWriteSpec(
                Name: "PieData",
                Headers: ["Channel", "Share"],
                Rows: [["Direct", "55"], ["Partner", "30"], ["Online", "15"]],
                Theme: "slate_gray",
                Chart: new ExcelChartSpec(Type: "pie", Title: "Channel Mix", CategoryColumn: "Channel", ValueColumns: ["Share"]))
        ]);

        using (var wb = new XLWorkbook(xlsxPath))
        {
            var barWs = wb.Worksheet("BarData");
            Assert.Equal("#,##0.00", barWs.Cell("B2").Style.NumberFormat.Format);
            Assert.Equal("0.00%", barWs.Cell("C2").Style.NumberFormat.Format);
            Assert.Equal(0.225, barWs.Cell("C2").GetDouble(), 4);
            Assert.Equal("yyyy-mm-dd", barWs.Cell("D2").Style.NumberFormat.Format);
            Assert.Equal("#,##0", barWs.Cell("E2").Style.NumberFormat.Format);
            Assert.True(barWs.Cell("B5").HasFormula);
            Assert.Contains("SUM(B2:B4)", barWs.Cell("B5").FormulaA1, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(1, barWs.SheetView.SplitRow);
        }

        using (var sdoc = SpreadsheetDocument.Open(xlsxPath, isEditable: false))
        {
            var charts = sdoc.WorkbookPart!.WorksheetParts.SelectMany(w => w.DrawingsPart?.ChartParts ?? []).ToList();
            Assert.Equal(3, charts.Count);
            Assert.Single(charts[0].ChartSpace!.Descendants<C.BarChart>());
            Assert.Single(charts[1].ChartSpace!.Descendants<C.LineChart>());
            Assert.Single(charts[2].ChartSpace!.Descendants<C.PieChart>());

            var validator = new OpenXmlValidator(FileFormatVersions.Office2021);
            var errors = validator.Validate(sdoc).ToList();
            Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors.Select(e => $"{e.Path?.XPath}: {e.Description}")));
        }
    }

    [Fact]
    public void WritePptxAdvanced_All7Layouts_PassOpenXmlValidator_WithZeroBoundsOverflowOrOverlap()
    {
        var engine = new OfficeEngine();
        var pptxPath = Path.Combine(_tempDir, "all-7-layouts.pptx");
        var imgPath = WriteSamplePng("slide-pic.png");

        engine.WritePptxAdvanced(pptxPath, new PptxPresentationSpec(
            ThemeName: "corporate_blue",
            Slides:
            [
                new PptxRichSlideSpec(Layout: "cover", Title: "WorkFunny 2026 Annual Review", Subtitle: "Commercial Office Automation Suite", Notes: "Welcome remarks"),
                new PptxRichSlideSpec(Layout: "section", Title: "01 Financial Highlights", Subtitle: "FY2026 Performance & Growth"),
                new PptxRichSlideSpec(Layout: "title_bullets", Title: "Strategic Priorities", Subtitle: "Key execution pillars", Bullets: ["Accelerate local AI workflows", "Zero-corruption Office templates", "Enterprise-grade security"]),
                new PptxRichSlideSpec(Layout: "two_column", Title: "Comparison", LeftTitle: "Strengths", LeftColumn: ["Native .NET 10", "Sub-second startup"], RightTitle: "Next Steps", RightColumn: ["Expand templates", "Add connectors"]),
                new PptxRichSlideSpec(Layout: "kpi_cards", Title: "Core Metrics", KpiCards: [new("ARR", "$4.8M", "+32%"), new("NRR", "124%", "+6%"), new("NPS", "68", "+11"), new("Latency", "42ms", "-18%")]),
                new PptxRichSlideSpec(Layout: "table_slide", Title: "Regional Breakdown", TableRows: [["Region", "Target", "Actual", "Attainment"], ["North", "$1.0M", "$1.15M", "115%"], ["South", "$0.8M", "$0.88M", "110%"]]),
                new PptxRichSlideSpec(Layout: "image_text", Title: "Architecture Snapshot", ImagePath: imgPath, Bullets: ["Modular Engine", "Schema-validated OOXML"], ThemeName: "finance_green")
            ]));

        using var doc = PresentationDocument.Open(pptxPath, isEditable: false);
        var validator = new OpenXmlValidator(FileFormatVersions.Office2021);
        var errors = validator.Validate(doc).ToList();
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors.Select(e => $"{e.Path?.XPath}: {e.Description}")));

        var presPart = doc.PresentationPart!;
        var slideIds = presPart.Presentation!.SlideIdList!.Elements<SlideId>().ToList();
        Assert.Equal(7, slideIds.Count);

        const long maxCx = 12192000L;
        const long maxCy = 6858000L;

        for (var s = 0; s < slideIds.Count; s++)
        {
            var slidePart = (SlidePart)presPart.GetPartById(slideIds[s].RelationshipId!.Value!);
            var tree = slidePart.Slide!.CommonSlideData!.ShapeTree!;
            var boxes = new List<(string Name, long X1, long Y1, long X2, long Y2)>();

            foreach (var shape in tree.Elements<P.Shape>())
            {
                var name = shape.NonVisualShapeProperties?.NonVisualDrawingProperties?.Name?.Value ?? "";
                var xfrm = shape.ShapeProperties?.Transform2D;
                Assert.NotNull(xfrm);
                var x = xfrm!.Offset!.X!.Value;
                var y = xfrm.Offset.Y!.Value;
                var cx = xfrm.Extents!.Cx!.Value;
                var cy = xfrm.Extents.Cy!.Value;

                Assert.InRange(x, 0L, maxCx);
                Assert.InRange(y, 0L, maxCy);
                Assert.InRange(x + cx, 1L, maxCx);
                Assert.InRange(y + cy, 1L, maxCy);

                // Exclude full-bleed background/accent layers from foreground overlap checks
                if (!name.EndsWith("Background", StringComparison.Ordinal)
                    && !name.Equals("AccentStripe", StringComparison.Ordinal))
                {
                    boxes.Add((name, x, y, x + cx, y + cy));
                }
            }

            foreach (var pic in tree.Elements<P.Picture>())
            {
                var xfrm = pic.ShapeProperties?.Transform2D!;
                var x = xfrm.Offset!.X!.Value;
                var y = xfrm.Offset.Y!.Value;
                var cx = xfrm.Extents!.Cx!.Value;
                var cy = xfrm.Extents.Cy!.Value;
                Assert.InRange(x + cx, 1L, maxCx);
                Assert.InRange(y + cy, 1L, maxCy);
                boxes.Add(("Picture", x, y, x + cx, y + cy));
            }

            foreach (var gf in tree.Elements<P.GraphicFrame>())
            {
                var xfrm = gf.Transform!;
                var x = xfrm.Offset!.X!.Value;
                var y = xfrm.Offset.Y!.Value;
                var cx = xfrm.Extents!.Cx!.Value;
                var cy = xfrm.Extents.Cy!.Value;
                Assert.InRange(x + cx, 1L, maxCx);
                Assert.InRange(y + cy, 1L, maxCy);
                boxes.Add(("Table", x, y, x + cx, y + cy));
            }

            // Assert zero pairwise overlap among foreground elements on each slide
            for (var i = 0; i < boxes.Count; i++)
            {
                for (var j = i + 1; j < boxes.Count; j++)
                {
                    var a = boxes[i];
                    var b = boxes[j];
                    var overlapsX = a.X1 < b.X2 && b.X1 < a.X2;
                    var overlapsY = a.Y1 < b.Y2 && b.Y1 < a.Y2;
                    Assert.False(overlapsX && overlapsY, $"Slide {s + 1} overlap between '{a.Name}' and '{b.Name}'");
                }
            }
        }
    }

    [Fact]
    public void PptxUpdater_CloneReorderSetShapeTextNotesAndImage_PassesOpenXmlValidator()
    {
        var engine = new OfficeEngine();
        var srcPath = Path.Combine(_tempDir, "deck-src.pptx");
        var outPath = Path.Combine(_tempDir, "deck-out.pptx");
        var img1 = WriteSamplePng("img1.png");
        var img2 = WriteSamplePng("img2.png");

        engine.WritePptxAdvanced(srcPath, new PptxPresentationSpec(
        [
            new PptxRichSlideSpec(Layout: "image_text", Title: "Slide One {{TAG}}", ImagePath: img1, Bullets: ["Alpha"], Notes: "Initial note"),
            new PptxRichSlideSpec(Layout: "table_slide", Title: "Slide Two", TableRows: [["Metric", "Score"], ["Quality", "90"]])
        ]));

        var updater = new OfficePptxUpdater();
        var res = updater.Update(new PptxUpdateRequest(
            Path: srcPath,
            OutputPath: outPath,
            CloneSlides: [new PptxSlideCloneOp(SourceSlideNumber: 1, InsertAfterSlideNumber: 2)],
            ReorderSlides: [2, 1, 3],
            ReplacePlaceholders: [new PptxPlaceholderReplacement("{{TAG}}", "UPDATED")],
            SetShapeTexts: [new PptxShapeTextOp(SlideNumber: 2, ShapeName: "Body", Lines: ["Line 1 expanded", "Line 2 expanded", "Line 3 expanded"])],
            UpdateTables: [new PptxTableUpdateOp(SlideNumber: 1, TableIndex: 0, RowIndex: 1, ColumnIndex: 1, Value: "99")],
            SetNotes: [new PptxSlideNotesOp(SlideNumber: 1, Notes: "Updated speaker notes for table slide.")],
            ReplaceImages: [new PptxImageReplaceOp(SlideNumber: 3, ImagePath: img2, ShapeName: "SlideImage")]));

        Assert.Equal(1, res.SlidesCloned);
        Assert.True(res.Reordered);
        Assert.Equal(2, res.PlaceholdersReplaced);
        Assert.Equal(1, res.ShapesUpdated);
        Assert.Equal(1, res.TablesUpdated);
        Assert.Equal(1, res.NotesUpdated);
        Assert.Equal(1, res.ImagesReplaced);

        using (var doc = PresentationDocument.Open(outPath, isEditable: false))
        {
            var validator = new OpenXmlValidator(FileFormatVersions.Office2021);
            var errors = validator.Validate(doc).ToList();
            Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors.Select(e => $"{e.Path?.XPath}: {e.Description}")));

            var slideIds = doc.PresentationPart!.Presentation!.SlideIdList!.Elements<SlideId>().ToList();
            Assert.Equal(3, slideIds.Count);

            var slide2Part = (SlidePart)doc.PresentationPart.GetPartById(slideIds[1].RelationshipId!.Value!);
            var bodyShape = slide2Part.Slide!.CommonSlideData!.ShapeTree!.Elements<P.Shape>()
                .Single(s => s.NonVisualShapeProperties?.NonVisualDrawingProperties?.Name?.Value == "Body");
            Assert.NotNull(bodyShape.TextBody?.GetFirstChild<A.BodyProperties>()?.GetFirstChild<A.NormalAutoFit>());
        }

        var missingEx = Assert.Throws<ToolExecutionException>(() => updater.Update(new PptxUpdateRequest(
            Path: outPath,
            SetShapeTexts: [new PptxShapeTextOp(SlideNumber: 1, ShapeName: "DoesNotExist", Text: "x")])));
        Assert.Equal(ToolErrorCode.OFFICE_ANCHOR_NOT_FOUND, missingEx.ErrorCode);
    }

    [Fact]
    public void ExcelUpdater_RelativeFormulaShifting_SheetOps_AndMissingSheetAnchorError()
    {
        var srcPath = Path.Combine(_tempDir, "calc-src.xlsx");
        var outPath = Path.Combine(_tempDir, "calc-out.xlsx");

        using (var wb = new XLWorkbook())
        {
            var ws = wb.Worksheets.Add("Orders");
            ws.Cell("A1").Value = "Item";
            ws.Cell("B1").Value = "Qty";
            ws.Cell("C1").Value = "UnitPrice";
            ws.Cell("D1").Value = "Subtotal";
            ws.Cell("E1").Value = "FixedRef";

            ws.Cell("A2").Value = "Laptop";
            ws.Cell("B2").Value = 2;
            ws.Cell("C2").Value = 1000;
            ws.Cell("D2").FormulaA1 = "=B2*C2";
            ws.Cell("D2").Style.Font.Bold = true;
            ws.Cell("E2").FormulaA1 = "=$B$2*C2";
            wb.SaveAs(srcPath);
        }

        var updater = new OfficeExcelUpdater();
        var res = updater.Update(new ExcelUpdateRequest(
            Path: srcPath,
            OutputPath: outPath,
            SheetName: "Orders",
            SheetOps: [new ExcelSheetOp("clone", "Orders_Backup", SourceSheetName: "Orders", NewSheetName: "Orders_Backup")],
            CellUpdates: [new ExcelCellUpdateSpec("B2", Value: "4")],
            AppendRows: new ExcelAppendRowsSpec(
                Rows:
                [
                    ["Mouse", "5", "50"],
                    ["Monitor", "3", "400"]
                ],
                InheritStyleFromRow: 2,
                AdjustRelativeFormulas: true)));

        Assert.Equal(1, res.SheetOpsApplied);
        Assert.Equal(1, res.UpdatedCells);
        Assert.Equal(2, res.AppendedRows);

        using (var wbOut = new XLWorkbook(outPath))
        {
            Assert.True(wbOut.TryGetWorksheet("Orders_Backup", out _));
            var ws = wbOut.Worksheet("Orders");
            // Row 3 and Row 4 shifted from Row 2
            Assert.Equal("B3*C3", ws.Cell("D3").FormulaA1);
            Assert.Equal("B4*C4", ws.Cell("D4").FormulaA1);
            // Absolute $B$2 remained locked while relative C2 shifted to C3/C4
            Assert.Equal("$B$2*C3", ws.Cell("E3").FormulaA1);
            Assert.Equal("$B$2*C4", ws.Cell("E4").FormulaA1);
            Assert.True(ws.Cell("D3").Style.Font.Bold);
        }

        var ex = Assert.Throws<ToolExecutionException>(() => updater.Update(new ExcelUpdateRequest(
            Path: outPath,
            SheetName: "MissingSheet",
            CellUpdates: [new ExcelCellUpdateSpec("A1", Value: "test")])));
        Assert.Equal(ToolErrorCode.OFFICE_ANCHOR_NOT_FOUND, ex.ErrorCode);
        Assert.Contains("Orders", ex.Diagnostics);
        Assert.Contains("Orders_Backup", ex.Diagnostics);
    }
}
