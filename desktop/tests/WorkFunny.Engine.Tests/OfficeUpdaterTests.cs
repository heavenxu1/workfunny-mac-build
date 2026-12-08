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

public sealed class OfficeUpdaterTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_office_upd_{Guid.NewGuid():N}");

    private static readonly byte[] MinimalPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPj/HwADBwIAMCbHYQAAAABJRU5ErkJggg==");

    // Minimal valid 1x1 JPEG
    private static readonly byte[] MinimalJpegBytes =
    [
        0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01,
        0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0xFF, 0xD9
    ];

    public OfficeUpdaterTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore transient cleanup locks.
        }
    }

    private string WriteFile(string name, byte[] bytes)
    {
        var path = Path.Combine(_tempDir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public void ImageEmbedding_RejectsMasqueradedPemKeyAndPlainText_AndBlocksL0SensitivePaths()
    {
        var engine = new OfficeEngine();
        var fakePemPng = WriteFile(
            "fake-key.png",
            "-----BEGIN RSA PRIVATE KEY-----\nMIIEowIBAAKCAQEA...\n-----END RSA PRIVATE KEY-----\n"u8.ToArray());
        var fakeTextPng = WriteFile("plain.png", "not actually an image"u8.ToArray());
        var sshKeyPath = WriteFile(Path.Combine(".ssh", "id_rsa"), MinimalPngBytes);
        var gitConfigPath = WriteFile(Path.Combine(".git", "config"), MinimalPngBytes);
        var validPng = WriteFile("real.png", MinimalPngBytes);
        var validJpg = WriteFile("real.jpg", MinimalJpegBytes);

        var docxOut = Path.Combine(_tempDir, "bad-img.docx");
        var pptxOut = Path.Combine(_tempDir, "bad-img.pptx");

        // 1. Masqueraded .png containing PEM private key rejected in DOCX & PPTX
        var pemDocxEx = Assert.Throws<ToolExecutionException>(() => engine.WriteDocxAdvanced(
            docxOut,
            [new DocxRichBlockSpec("image", ImagePath: fakePemPng)]));
        Assert.Equal(ToolErrorCode.SCHEMA_VALIDATION, pemDocxEx.ErrorCode);

        var textPptxEx = Assert.Throws<ToolExecutionException>(() => engine.WritePptxAdvanced(
            pptxOut,
            new PptxPresentationSpec([new PptxRichSlideSpec(Layout: "image_text", Title: "T", ImagePath: fakeTextPng)])));
        Assert.Equal(ToolErrorCode.SCHEMA_VALIDATION, textPptxEx.ErrorCode);

        // 2. L0 sensitive paths blocked even if file contains valid PNG magic bytes
        var sshEx = Assert.Throws<ToolExecutionException>(() => engine.WriteDocxAdvanced(
            docxOut,
            [new DocxRichBlockSpec("image", ImagePath: sshKeyPath)]));
        Assert.Equal(ToolErrorCode.PERMISSION_DENIED, sshEx.ErrorCode);

        var gitEx = Assert.Throws<ToolExecutionException>(() => engine.WritePptxAdvanced(
            pptxOut,
            new PptxPresentationSpec([new PptxRichSlideSpec(Layout: "image_text", Title: "T", ImagePath: gitConfigPath)])));
        Assert.Equal(ToolErrorCode.PERMISSION_DENIED, gitEx.ErrorCode);

        // 3. Valid PPTX image replacement rejects masqueraded .png and accepts valid JPEG
        engine.WritePptxAdvanced(pptxOut, new PptxPresentationSpec([
            new PptxRichSlideSpec(Layout: "image_text", Title: "Valid", ImagePath: validPng, Bullets: ["Item 1"])
        ]));

        var updater = new OfficePptxUpdater();
        var replaceBadEx = Assert.Throws<ToolExecutionException>(() => updater.Update(new PptxUpdateRequest(
            Path: pptxOut,
            ReplaceImages: [new PptxImageReplaceOp(SlideNumber: 1, ImagePath: fakePemPng, ShapeName: "SlideImage")])));
        Assert.Equal(ToolErrorCode.SCHEMA_VALIDATION, replaceBadEx.ErrorCode);

        var replaceGoodRes = updater.Update(new PptxUpdateRequest(
            Path: pptxOut,
            ReplaceImages: [new PptxImageReplaceOp(SlideNumber: 1, ImagePath: validJpg, ShapeName: "SlideImage")]));
        Assert.Equal(1, replaceGoodRes.ImagesReplaced);
    }

    [Fact]
    public void ExcelUpdater_FormulaShiftingGuards_AndSheetRenamePositiveAndNegative()
    {
        Assert.Equal("=1E2+B3", OfficeExcelUpdater.ShiftFormulaRowReferences("=1E2+B2", 1));
        Assert.Equal("=TAX_Q1+B3", OfficeExcelUpdater.ShiftFormulaRowReferences("=TAX_Q1+B2", 1));
        Assert.Equal("=TBL1[@Amount]*B3", OfficeExcelUpdater.ShiftFormulaRowReferences("=TBL1[@Amount]*B2", 1));
        Assert.Equal("='表 1'!b3", OfficeExcelUpdater.ShiftFormulaRowReferences("='表 1'!b2", 1));
        Assert.Equal("=sum(b3:c3)", OfficeExcelUpdater.ShiftFormulaRowReferences("=sum(b2:c2)", 1));
        Assert.Equal("=LOG10(B3)+$B$2", OfficeExcelUpdater.ShiftFormulaRowReferences("=LOG10(B2)+$B$2", 1));

        var xlsxPath = Path.Combine(_tempDir, "rename.xlsx");
        using (var wb = new XLWorkbook())
        {
            wb.Worksheets.Add("Sheet1").Cell("A1").Value = "Hello";
            wb.Worksheets.Add("Existing").Cell("A1").Value = "World";
            wb.SaveAs(xlsxPath);
        }

        var updater = new OfficeExcelUpdater();

        // Duplicate rename rejected
        Assert.Throws<ArgumentException>(() => updater.Update(new ExcelUpdateRequest(
            Path: xlsxPath,
            SheetOps: [new ExcelSheetOp("rename", "Sheet1", NewSheetName: "Existing")])));

        // Illegal characters rejected
        Assert.Throws<ArgumentException>(() => updater.Update(new ExcelUpdateRequest(
            Path: xlsxPath,
            SheetOps: [new ExcelSheetOp("rename", "Sheet1", NewSheetName: "Bad:Name?")])));

        // Over 31 chars rejected
        Assert.Throws<ArgumentException>(() => updater.Update(new ExcelUpdateRequest(
            Path: xlsxPath,
            SheetOps: [new ExcelSheetOp("rename", "Sheet1", NewSheetName: new string('A', 32))])));

        // Valid rename succeeds
        var res = updater.Update(new ExcelUpdateRequest(
            Path: xlsxPath,
            SheetOps: [new ExcelSheetOp("rename", "Sheet1", NewSheetName: "RenamedSheet")]));
        Assert.Equal(1, res.SheetOpsApplied);

        using var wbAfter = new XLWorkbook(xlsxPath);
        Assert.True(wbAfter.TryGetWorksheet("RenamedSheet", out _));
        Assert.False(wbAfter.TryGetWorksheet("Sheet1", out _));
    }

    [Fact]
    public void DocxUpdater_DeleteLastParagraphInTableCell_KeepsValidDocx_AndMidUpdateErrorPreservesOriginal()
    {
        var path = Path.Combine(_tempDir, "table-cell-delete.docx");
        using (var doc = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document))
        {
            var mainPart = doc.AddMainDocumentPart();
            mainPart.Document = new Document(new Body(
                new W.Paragraph(new W.Run(new W.Text("HeaderParagraph"))),
                new W.Table(
                    new W.TableProperties(),
                    new W.TableGrid(new W.GridColumn { Width = "3000" }),
                    new W.TableRow(
                        new W.TableCell(new W.Paragraph(new W.Run(new W.Text("CellOnlyParagraph")))))),
                new W.Paragraph(new W.Run(new W.Text("FooterParagraph")))));
            mainPart.Document.Save();
        }

        var updater = new OfficeDocxUpdater();

        // 1. Delete the only paragraph inside <w:tc> -> must retain one empty <w:p> and stay schema-valid
        updater.Update(new DocxUpdateRequest(
            Path: path,
            ParagraphOps: [new DocxParagraphOp("delete", AnchorText: "CellOnlyParagraph")]));

        using (var checkDoc = WordprocessingDocument.Open(path, isEditable: false))
        {
            var cell = checkDoc.MainDocumentPart!.Document!.Body!.Descendants<W.TableCell>().Single();
            Assert.Single(cell.Elements<W.Paragraph>());
            Assert.Equal(string.Empty, cell.InnerText);

            var validator = new OpenXmlValidator(FileFormatVersions.Office2021);
            Assert.Empty(validator.Validate(checkDoc));
        }

        // 2. ParagraphIndex alignment: index 1 should target "FooterParagraph" (skipping the table's inner paragraph!)
        updater.Update(new DocxUpdateRequest(
            Path: path,
            ParagraphOps: [new DocxParagraphOp("replace", ParagraphIndex: 1, Text: "UpdatedFooter")]));

        using (var checkDoc2 = WordprocessingDocument.Open(path, isEditable: false))
        {
            var bodyParas = checkDoc2.MainDocumentPart!.Document!.Body!.Elements<W.Paragraph>().ToList();
            Assert.Equal("UpdatedFooter", bodyParas[1].InnerText);
        }

        // 3. Exception mid-update must leave original file untouched (atomic staging)
        var beforeBytes = File.ReadAllBytes(path);
        Assert.Throws<ToolExecutionException>(() => updater.Update(new DocxUpdateRequest(
            Path: path,
            Replacements: [new DocxTextReplacement("HeaderParagraph", "ShouldNotPersist")],
            ParagraphOps: [new DocxParagraphOp("replace", ParagraphIndex: 99, Text: "Boom")])));
        var afterBytes = File.ReadAllBytes(path);
        Assert.Equal(beforeBytes, afterBytes);
    }

    [Fact]
    public void DocxUpdater_HandlesBreakTabHyperlink_AndClonedRowUniqueIdsWithTrackChanges()
    {
        var path = Path.Combine(_tempDir, "complex-docx.docx");
        using (var doc = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document))
        {
            var mainPart = doc.AddMainDocumentPart();
            var hRel = mainPart.AddHyperlinkRelationship(new Uri("https://example.com"), true);

            mainPart.Document = new Document(new Body(
                new W.Paragraph(
                    new W.Run(new W.Text("Start {{A")),
                    new W.Hyperlink(new W.Run(new W.Text("B}}"))) { Id = hRel.Id },
                    new W.Run(new W.Text(" end."))),
                new W.Paragraph(
                    new W.Run(
                        new W.Text("Col1"),
                        new W.TabChar(),
                        new W.Text("Col2"))),
                new W.Table(
                    new W.TableProperties(),
                    new W.TableGrid(new W.GridColumn { Width = "3000" }),
                    new W.TableRow(
                        new W.TableCell(new W.Paragraph(
                            new W.InsertedRun(new W.Run(new W.Text("Tmpl"))) { Id = "10", Author = "Init", Date = DateTime.UtcNow }))))));
            mainPart.Document.Save();
        }

        var updater = new OfficeDocxUpdater();
        var outPath = Path.Combine(_tempDir, "complex-docx-out.docx");
        var res = updater.Update(new DocxUpdateRequest(
            Path: path,
            OutputPath: outPath,
            TrackChanges: true,
            Author: "Reviewer",
            Replacements:
            [
                new DocxTextReplacement("{{AB}}", "LINKED"),
                new DocxTextReplacement("Col1\tCol2", "Merged")
            ],
            TableOps:
            [
                new DocxTableOp("clone_template_row", TableIndex: 0, TemplateRowIndex: 0, Rows: [["Row1"], ["Row2"]])
            ]));

        Assert.Equal(2, res.ReplacementsApplied);
        Assert.Equal(2, res.TableOpsApplied);

        using var outDoc = WordprocessingDocument.Open(outPath, isEditable: false);
        var validator = new OpenXmlValidator(FileFormatVersions.Office2021);
        var errors = validator.Validate(outDoc).ToList();
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors.Select(e => e.Description)));

        // Verify all revision IDs across InsertedRun/DeletedRun/Inserted are unique
        var body = outDoc.MainDocumentPart!.Document!.Body!;
        var revIds = body.Descendants<W.InsertedRun>().Select(e => e.Id?.Value)
            .Concat(body.Descendants<W.DeletedRun>().Select(e => e.Id?.Value))
            .Concat(body.Descendants<W.Inserted>().Select(e => e.Id?.Value))
            .ToList();
        Assert.Equal(revIds.Count, revIds.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void PptxUpdater_InsertsTextBodyBeforeExtLst_PreservesBgImage_AndClonesChartSlide()
    {
        var path = Path.Combine(_tempDir, "extlst-bg.pptx");
        var img1 = WriteFile("bg.png", MinimalPngBytes);
        var img2 = WriteFile("fg.jpg", MinimalJpegBytes);

        var engine = new OfficeEngine();
        engine.WritePptxAdvanced(path, new PptxPresentationSpec(
        [
            new PptxRichSlideSpec(
                Layout: "image_text",
                Title: "Slide One",
                ImagePath: img1,
                Bullets: ["Alpha"],
                Notes: "Speaker note 1")
        ]));

        using (var doc = PresentationDocument.Open(path, isEditable: true))
        {
            var presPart = doc.PresentationPart!;
            var sid = presPart.Presentation!.SlideIdList!.Elements<SlideId>().Single();
            var slidePart = (SlidePart)presPart.GetPartById(sid.RelationshipId!.Value!);
            var csd = slidePart.Slide!.CommonSlideData!;
            var tree = csd.ShapeTree!;

            var fgPic = tree.Elements<P.Picture>().Single();
            var sharedImgRelId = fgPic.BlipFill!.Blip!.Embed!.Value!;

            csd.PrependChild(new P.Background(new P.BackgroundProperties(
                new A.BlipFill(new A.Blip { Embed = sharedImgRelId }, new A.Stretch(new A.FillRectangle())))));

            tree.AppendChild(new P.Shape(
                new P.NonVisualShapeProperties(
                    new P.NonVisualDrawingProperties { Id = 99U, Name = "BoxWithExt" },
                    new P.NonVisualShapeDrawingProperties(),
                    new ApplicationNonVisualDrawingProperties()),
                new P.ShapeProperties(
                    new A.Transform2D(new A.Offset { X = 100000L, Y = 100000L }, new A.Extents { Cx = 2000000L, Cy = 800000L }),
                    new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle }),
                new P.ExtensionListWithModification(
                    new P.Extension(new OpenXmlUnknownElement("wf", "marker", "urn:workfunny:test"))
                    {
                        Uri = "{FF2B5EF6-FFF2-40B4-BE49-F238E27FC236}"
                    })));

            var chartPart = slidePart.AddNewPart<ChartPart>();
            chartPart.ChartSpace = new C.ChartSpace(
                new C.Chart(
                    new C.PlotArea(
                        new C.Layout(),
                        new C.PieChart(
                            new C.VaryColors { Val = true },
                            new C.PieChartSeries(
                                new C.Index { Val = 0U },
                                new C.Order { Val = 0U },
                                new C.Values(new C.NumberLiteral(
                                    new C.FormatCode("General"),
                                    new C.PointCount { Val = 1U },
                                    new C.NumericPoint(new C.NumericValue("10")) { Index = 0U }))))),
                    new C.PlotVisibleOnly { Val = true }));
            chartPart.ChartSpace.Save();

            slidePart.Slide.Save();
        }

        var updater = new OfficePptxUpdater();
        updater.Update(new PptxUpdateRequest(
            Path: path,
            CloneSlides: [new PptxSlideCloneOp(1)],
            SetShapeTexts: [new PptxShapeTextOp(SlideNumber: 1, ShapeName: "BoxWithExt", Text: "Added Text")],
            ReplaceImages: [new PptxImageReplaceOp(SlideNumber: 1, ImagePath: img2, ShapeName: "SlideImage")]));

        using var checkDoc = PresentationDocument.Open(path, isEditable: false);
        var validator = new OpenXmlValidator(FileFormatVersions.Office2021);
        var errors = validator.Validate(checkDoc).ToList();
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors.Select(e => $"{e.Path?.XPath}: {e.Description}")));

        var slideIds = checkDoc.PresentationPart!.Presentation!.SlideIdList!.Elements<SlideId>().ToList();
        Assert.Equal(2, slideIds.Count);

        // Background image part must still exist on Slide 1!
        var s1Part = (SlidePart)checkDoc.PresentationPart.GetPartById(slideIds[0].RelationshipId!.Value!);
        var bgRelId = s1Part.Slide!.CommonSlideData!.Background!.Descendants<A.Blip>().Single().Embed!.Value!;
        Assert.True(s1Part.TryGetPartById(bgRelId, out _));

        // Cloned Slide 2 must have its own ChartPart and NotesSlidePart (not shared instance with Slide 1)
        var s2Part = (SlidePart)checkDoc.PresentationPart.GetPartById(slideIds[1].RelationshipId!.Value!);
        Assert.NotNull(s2Part.NotesSlidePart);
        Assert.NotSame(s1Part.NotesSlidePart, s2Part.NotesSlidePart);
        Assert.Single(s2Part.ChartParts);
        Assert.NotSame(s1Part.ChartParts.Single(), s2Part.ChartParts.Single());
    }

    [Fact]
    public void OfficeEngine_WritePptxAdvancedEmptyBullets_WriteExcelAdvancedEdgeCases_PreservingStyle_AndPdfEof()
    {
        var engine = new OfficeEngine();
        var validPng = WriteFile("img.png", MinimalPngBytes);

        // 1. WritePptxAdvanced image_text with empty Bullets produces valid PPTX
        var pptxPath = Path.Combine(_tempDir, "empty-bullets.pptx");
        engine.WritePptxAdvanced(pptxPath, new PptxPresentationSpec(
        [
            new PptxRichSlideSpec(Layout: "image_text", Title: "Only Image", ImagePath: validPng, Bullets: [])
        ]));
        using (var ppt = PresentationDocument.Open(pptxPath, isEditable: false))
        {
            var errors = new OpenXmlValidator(FileFormatVersions.Office2021).Validate(ppt).ToList();
            Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors.Select(e => e.Description)));
        }

        // 2. WriteExcelAdvanced with empty Rows + Format == "text" literal "=SUM(A1)" + empty Headers chart
        var xlsxPath = Path.Combine(_tempDir, "edge-excel.xlsx");
        engine.WriteExcelAdvanced(xlsxPath,
        [
            new ExcelSheetWriteSpec(Name: "EmptyRows", Headers: ["A", "B"], Rows: []),
            new ExcelSheetWriteSpec(
                Name: "TextLiteral",
                Headers: [],
                Rows: [["=SUM(A1)", "100"], ["Q2", "200"]],
                ColumnFormats: [new ExcelColumnFormat(ColumnIndex: 1, Format: "text")],
                Chart: new ExcelChartSpec(Type: "bar", Title: "NoHeaderChart"))
        ]);

        using (var wb = new XLWorkbook(xlsxPath))
        {
            var literalCell = wb.Worksheet("TextLiteral").Cell("A1");
            Assert.False(literalCell.HasFormula);
            Assert.Equal("=SUM(A1)", literalCell.GetString());
        }
        using (var sdoc = SpreadsheetDocument.Open(xlsxPath, isEditable: false))
        {
            var errors = new OpenXmlValidator(FileFormatVersions.Office2021).Validate(sdoc).ToList();
            Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors.Select(e => e.Description)));
        }

        // Invalid TotalRowFunction rejected
        Assert.Throws<ArgumentException>(() => engine.WriteExcelAdvanced(
            Path.Combine(_tempDir, "bad-total.xlsx"),
            [new ExcelSheetWriteSpec("S1", ["A", "B"], [["x", "10"]], TotalRow: true, TotalRowFunction: "WEBSERVICE")]));

        // 3. SetCellValuePreservingStyle preserves original format on ordinary text/empty, forces '@' on risky IDs
        var tmplPath = Path.Combine(_tempDir, "tmpl.xlsx");
        using (var wb = new XLWorkbook())
        {
            var ws = wb.Worksheets.Add("Sheet1");
            ws.Cell("A1").Style.NumberFormat.Format = "0.00";
            ws.Cell("A2").Style.NumberFormat.Format = "yyyy-mm-dd";
            ws.Cell("A3").Style.NumberFormat.Format = "#,##0";
            ws.Cell("A4").Style.NumberFormat.Format = "#,##0";
            wb.SaveAs(tmplPath);
        }
        new OfficeExcelUpdater().Update(new ExcelUpdateRequest(
            Path: tmplPath,
            CellUpdates:
            [
                new ExcelCellUpdateSpec("A1", Value: "OrdinaryText"),
                new ExcelCellUpdateSpec("A2", Value: ""),
                new ExcelCellUpdateSpec("A3", Value: "00123"),
                new ExcelCellUpdateSpec("A4", Value: "1234567890123456")
            ]));
        using (var wbCheck = new XLWorkbook(tmplPath))
        {
            var ws = wbCheck.Worksheet("Sheet1");
            Assert.Equal("0.00", ws.Cell("A1").Style.NumberFormat.Format);
            Assert.Equal("yyyy-mm-dd", ws.Cell("A2").Style.NumberFormat.Format);
            Assert.Equal("@", ws.Cell("A3").Style.NumberFormat.Format);
            Assert.Equal("00123", ws.Cell("A3").GetString());
            Assert.Equal("@", ws.Cell("A4").Style.NumberFormat.Format);
            Assert.Equal("1234567890123456", ws.Cell("A4").GetString());
        }

        // 4. ReadPdfAsync past end returns EOF indicator instead of clamping to last page
        var pdfPath = Path.Combine(_tempDir, "one-page.pdf");
        File.WriteAllBytes(pdfPath, System.Text.Encoding.ASCII.GetBytes(
            "%PDF-1.4\n" +
            "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n" +
            "2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n" +
            "3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>\nendobj\n" +
            "4 0 obj\n<< /Length 44 >>\nstream\nBT /F1 12 Tf 72 720 Td (Only Page 1) Tj ET\nendstream\nendobj\n" +
            "5 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n" +
            "xref\n0 6\n0000000000 65535 f \n0000000009 00000 n \n0000000058 00000 n \n0000000115 00000 n \n0000000241 00000 n \n0000000335 00000 n \n" +
            "trailer\n<< /Size 6 /Root 1 0 R >>\nstartxref\n405\n%%EOF\n"));

        var pdfOut = engine.Read(new OfficeReadRequest(pdfPath, Mode: "content", PageStart: 5, PageLimit: 2));
        Assert.Contains("EOF", pdfOut, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Only Page 1", pdfOut, StringComparison.Ordinal);
    }
}
