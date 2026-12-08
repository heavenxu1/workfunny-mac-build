using ClosedXML.Excel;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Presentation;
using WorkFunny.Engine.Hooks;
using WorkFunny.Engine.Office;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace WorkFunny.Engine.Tests;

public sealed class OfficeAuditorTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_office_audit_test_{Guid.NewGuid():N}");

    public OfficeAuditorTests()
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

    [Fact]
    public void AuditTier1_Excel_DetectsAllSevenFormulaErrorClasses()
    {
        var path = Path.Combine(_tempDir, "formula-errors.xlsx");
        using (var wb = new XLWorkbook())
        {
            var ws = wb.Worksheets.Add("Errors");
            ws.Cell("A1").Value = "Kind";
            ws.Cell("B1").Value = "Cell";

            // Test live formula evaluations and XLError values covering all 7 Excel error classes.
            ws.Cell("A2").Value = "REF";
            ws.Cell("B2").Value = XLError.CellReference;

            ws.Cell("A3").Value = "DIV0";
            ws.Cell("B3").FormulaA1 = "=1/0";

            ws.Cell("A4").Value = "VALUE";
            ws.Cell("B4").Value = XLError.IncompatibleValue;

            ws.Cell("A5").Value = "NAME";
            ws.Cell("B5").FormulaA1 = "=NON_EXISTENT_FUNC_XYZ(1)";

            ws.Cell("A6").Value = "NA";
            ws.Cell("B6").FormulaA1 = "=NA()";

            ws.Cell("A7").Value = "NUM";
            ws.Cell("B7").Value = XLError.NumberInvalid;

            ws.Cell("A8").Value = "NULL";
            ws.Cell("B8").Value = XLError.NullValue;

            ws.Cell("A9").Value = "NUM_FORMULA";
            ws.Cell("B9").FormulaA1 = "=SQRT(-1)";

            wb.SaveAs(path);
        }

        var auditor = new OfficeDeliverableAuditor();
        var report = auditor.AuditTier1(path);

        Assert.False(report.Passed);
        var errorIssues = report.Issues.Where(i => i.Code == "EXCEL_FORMULA_ERROR" && i.Severity == "error").ToList();
        Assert.Equal(8, errorIssues.Count);
        Assert.Contains(errorIssues, i => i.Location == "Errors!B2" && i.Message.Contains("#REF!", StringComparison.Ordinal));
        Assert.Contains(errorIssues, i => i.Location == "Errors!B3" && i.Message.Contains("#DIV/0!", StringComparison.Ordinal));
        Assert.Contains(errorIssues, i => i.Location == "Errors!B4" && i.Message.Contains("#VALUE!", StringComparison.Ordinal));
        Assert.Contains(errorIssues, i => i.Location == "Errors!B5" && i.Message.Contains("#NAME?", StringComparison.Ordinal));
        Assert.Contains(errorIssues, i => i.Location == "Errors!B6" && i.Message.Contains("#N/A", StringComparison.Ordinal));
        Assert.Contains(errorIssues, i => i.Location == "Errors!B7" && i.Message.Contains("#NUM!", StringComparison.Ordinal));
        Assert.Contains(errorIssues, i => i.Location == "Errors!B8" && i.Message.Contains("#NULL!", StringComparison.Ordinal));
        Assert.Contains(errorIssues, i => i.Location == "Errors!B9");
    }

    [Fact]
    public void AuditTier1_Excel_DetectsFormulaStoredAsPlainText()
    {
        var path = Path.Combine(_tempDir, "formula-as-text.xlsx");
        using (var wb = new XLWorkbook())
        {
            var ws = wb.Worksheets.Add("Sheet1");
            ws.Cell("A1").Value = 10;
            ws.Cell("A2").Value = 20;
            // Intentionally store formula-like string as plain text instead of FormulaA1.
            ws.Cell("A3").Style.NumberFormat.Format = "@";
            ws.Cell("A3").Value = "=SUM(A1:A2)";
            wb.SaveAs(path);
        }

        var auditor = new OfficeDeliverableAuditor();
        var report = auditor.AuditTier1(path);

        Assert.False(report.Passed);
        var issue = Assert.Single(report.Issues, i => i.Code == "EXCEL_FORMULA_AS_TEXT");
        Assert.Equal("error", issue.Severity);
        Assert.Equal("Sheet1!A3", issue.Location);
        Assert.Contains("=SUM(A1:A2)", issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AuditTier1_Excel_DetectsFormulaOverwritten_UsingPreSnapshot()
    {
        var path = Path.Combine(_tempDir, "formula-overwrite.xlsx");
        using (var wb = new XLWorkbook())
        {
            var ws = wb.Worksheets.Add("Summary");
            ws.Cell("B2").Value = 10;
            ws.Cell("B3").Value = 20;
            ws.Cell("B4").Value = 30;
            ws.Cell("B5").FormulaA1 = "=SUM(B2:B4)";
            wb.SaveAs(path);
        }

        var snapshot = OfficeAuditPreSnapshot.CaptureFromExcel(path);
        Assert.True(snapshot.FormulaCells.ContainsKey("Summary!B5"));

        // Overwrite B5 formula with a plain static number.
        using (var wb = new XLWorkbook(path))
        {
            wb.Worksheet("Summary").Cell("B5").Value = 60;
            wb.Save();
        }

        var auditor = new OfficeDeliverableAuditor();
        var report = auditor.AuditTier1(path, snapshot);

        Assert.False(report.Passed);
        var issue = Assert.Single(report.Issues, i => i.Code == "EXCEL_FORMULA_OVERWRITTEN");
        Assert.Equal("error", issue.Severity);
        Assert.Equal("Summary!B5", issue.Location);
    }

    [Fact]
    public void AuditTier1_Excel_DetectsLongNumberScientificNotationRisk()
    {
        var path = Path.Combine(_tempDir, "scientific-risk.xlsx");
        using (var wb = new XLWorkbook())
        {
            var ws = wb.Worksheets.Add("Accounts");
            ws.Cell("A1").Value = "IdCard";
            ws.Cell("B1").Value = "CardCode";
            // 18-digit numeric ID stored as floating-point number -> precision loss + E+17 risk.
            ws.Cell("A2").Value = 110101199003071234d;
            // Already truncated scientific string in an identifier column.
            ws.Cell("B2").Value = "1.10101E+17";
            wb.SaveAs(path);
        }

        var auditor = new OfficeDeliverableAuditor();
        var report = auditor.AuditTier1(path);

        Assert.False(report.Passed);
        var issues = report.Issues.Where(i => i.Code == "EXCEL_LONG_NUMBER_SCIENTIFIC_RISK").ToList();
        Assert.Equal(2, issues.Count);
        Assert.Contains(issues, i => i.Location == "Accounts!A2" && i.Severity == "error");
        Assert.Contains(issues, i => i.Location == "Accounts!B2" && i.Severity == "error");
    }

    [Fact]
    public void AuditTier1_Docx_DetectsPlaceholderResidueInBodyTableHeaderAndFooter()
    {
        var path = Path.Combine(_tempDir, "placeholders.docx");
        using (var doc = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document))
        {
            var mainPart = doc.AddMainDocumentPart();

            var headerPart = mainPart.AddNewPart<HeaderPart>();
            headerPart.Header = new W.Header(
                new W.Paragraph(new W.Run(new W.Text("页眉：{{待填}}"))));
            headerPart.Header.Save();
            var headerRelId = mainPart.GetIdOfPart(headerPart);

            var footerPart = mainPart.AddNewPart<FooterPart>();
            footerPart.Footer = new W.Footer(
                new W.Paragraph(new W.Run(new W.Text("页脚：{{待填}}"))));
            footerPart.Footer.Save();
            var footerRelId = mainPart.GetIdOfPart(footerPart);

            var table = new W.Table(
                new W.TableProperties(),
                new W.TableGrid(
                    new W.GridColumn { Width = "2400" },
                    new W.GridColumn { Width = "2400" }),
                new W.TableRow(
                    new W.TableCell(new W.Paragraph(new W.Run(new W.Text("字段")))),
                    new W.TableCell(new W.Paragraph(new W.Run(new W.Text("{{待填}}"))))));

            // Split placeholder across two runs in body paragraph to ensure run-concatenation scanning works.
            var bodyParagraph = new W.Paragraph(
                new W.Run(new W.Text("正文内容：{{")),
                new W.Run(new W.Text("待填}}")));

            var extraParagraph = new W.Paragraph(
                new W.Run(new W.Text("补充说明：【待补充】 [TODO: verify] Lorem ipsum")));

            var sectPr = new W.SectionProperties(
                new W.HeaderReference { Type = W.HeaderFooterValues.Default, Id = headerRelId },
                new W.FooterReference { Type = W.HeaderFooterValues.Default, Id = footerRelId });

            mainPart.Document = new W.Document(new W.Body(bodyParagraph, table, extraParagraph, sectPr));
            mainPart.Document.Save();
        }

        var auditor = new OfficeDeliverableAuditor();
        var report = auditor.AuditTier1(path);

        Assert.False(report.Passed);
        Assert.DoesNotContain(report.Issues, i => i.Code == "OOXML_VALIDATION_ERROR");
        var placeholders = report.Issues.Where(i => i.Code == "PLACEHOLDER_RESIDUE").ToList();
        Assert.Contains(placeholders, i => i.Location == "body");
        Assert.Contains(placeholders, i => i.Location == "body/table");
        Assert.Contains(placeholders, i => i.Location == "header[1]");
        Assert.Contains(placeholders, i => i.Location == "footer[1]");
    }

    [Fact]
    public void AuditTier1_Pptx_DetectsOutOfBoundsOverlapGroupAffineAndTextOverflow()
    {
        var path = Path.Combine(_tempDir, "layout-defects.pptx");
        CreatePptxDocument(path, shapeTree =>
        {
            // Full-slide background shape should be ignored from out-of-bounds and overlap checks.
            shapeTree.AppendChild(CreatePptxShape(2U, "Background", 0, 0, 12192000, 6858000, ["Slide BG"]));

            // Shape 3: Out of bounds on the right edge (x + cx = 12,500,000 > 12,192,000 + 12,700).
            shapeTree.AppendChild(CreatePptxShape(3U, "OutOfBoundsBox", 9500000, 500000, 3000000, 800000, ["Too far right"]));

            // Shape 4 & Group-nested Shape 5: Overlap via GroupShape 2D affine transform.
            // Shape 4 occupies [500000, 1500000] -> [3500000, 2700000].
            shapeTree.AppendChild(CreatePptxShape(4U, "DirectBox", 500000, 1500000, 3000000, 1200000, ["Direct box"]));

            // Group has offset (1000000, 1500000), extents (2000000, 1200000), childOffset (0, 0), childExtents (1000000, 600000) -> 2x scale!
            // Child at local (0, 0, 1000000, 600000) maps to slide (1000000, 1500000, 2000000, 1200000) -> 100% contained inside Shape 4!
            var group = new P.GroupShape(
                new P.NonVisualGroupShapeProperties(
                    new P.NonVisualDrawingProperties { Id = 10U, Name = "ScaledGroup" },
                    new P.NonVisualGroupShapeDrawingProperties(),
                    new ApplicationNonVisualDrawingProperties()),
                new P.GroupShapeProperties(
                    new A.TransformGroup(
                        new A.Offset { X = 1000000L, Y = 1500000L },
                        new A.Extents { Cx = 2000000L, Cy = 1200000L },
                        new A.ChildOffset { X = 0L, Y = 0L },
                        new A.ChildExtents { Cx = 1000000L, Cy = 600000L })),
                CreatePptxShape(5U, "NestedChildBox", 0, 0, 1000000, 600000, ["Nested inside group"]));
            shapeTree.AppendChild(group);

            // Shape 6: Severe text overflow without NormalAutoFit (small box 2,000,000 x 500,000 EMU with 8 paragraphs at 18pt).
            var manyLines = Enumerable.Range(1, 8).Select(i => $"第 {i} 行超长正文内容用于触发文本框纯数学溢出检测").ToList();
            shapeTree.AppendChild(CreatePptxShape(6U, "OverflowBox", 500000, 3500000, 2000000, 500000, manyLines, fontSize: 1800, normalAutoFit: false));

            // Shape 7: Same many lines but with NormalAutoFit enabled -> should NOT trigger TEXT_OVERFLOW_RISK.
            shapeTree.AppendChild(CreatePptxShape(7U, "AutoFitBox", 5000000, 3500000, 2000000, 500000, manyLines, fontSize: 1800, normalAutoFit: true));
        });

        var auditor = new OfficeDeliverableAuditor();
        var report = auditor.AuditTier1(path);

        Assert.False(report.Passed);
        Assert.Contains(report.Issues, i => i.Code == "SLIDE_OUT_OF_BOUNDS" && i.SlideOrPage == 1 && i.ShapeId == "3");
        Assert.Contains(report.Issues, i => i.Code == "ELEMENT_OVERLAP" && i.SlideOrPage == 1 && i.ShapeId is not null && i.ShapeId.Contains("4") && i.ShapeId.Contains("5"));

        var overflow = Assert.Single(report.Issues, i => i.Code == "TEXT_OVERFLOW_RISK");
        Assert.Equal(1, overflow.SlideOrPage);
        Assert.Equal("6", overflow.ShapeId);
        Assert.NotNull(overflow.OverflowPercent);
        Assert.True(overflow.OverflowPercent > 5.0);
        Assert.Contains("TEXT_OVERFLOW_RISK(slide=1, shapeId=6, overflowPct=", overflow.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AuditTier1_CorruptPackage_AndSchemaViolation_AreReportedCleanly()
    {
        var corruptPath = Path.Combine(_tempDir, "not-a-zip.docx");
        File.WriteAllText(corruptPath, "This is plain text, not an OOXML zip archive.");

        var auditor = new OfficeDeliverableAuditor();
        var corruptReport = auditor.AuditTier1(corruptPath);

        Assert.False(corruptReport.Passed);
        var corruptIssue = Assert.Single(corruptReport.Issues, i => i.Code == "OOXML_CORRUPT_PACKAGE");
        Assert.Equal("error", corruptIssue.Severity);

        // Create a .docx with an invalid child element (w:ind directly inside w:p instead of w:pPr) to trigger OpenXmlValidator.
        var invalidXmlPath = Path.Combine(_tempDir, "invalid-schema.docx");
        using (var doc = WordprocessingDocument.Create(invalidXmlPath, WordprocessingDocumentType.Document))
        {
            var mainPart = doc.AddMainDocumentPart();
            mainPart.Document = new W.Document(
                new W.Body(
                    new W.Paragraph(
                        new W.Indentation { Left = "720" },
                        new W.Run(new W.Text("Invalid child inside paragraph")))));
            mainPart.Document.Save();
        }

        var invalidReport = auditor.AuditTier1(invalidXmlPath);
        Assert.False(invalidReport.Passed);
        Assert.Contains(invalidReport.Issues, i => i.Code == "OOXML_VALIDATION_ERROR" && i.Severity == "error");
    }

    [Fact]
    public void AuditTier1_CleanCompliantDocuments_PassWithZeroIssues()
    {
        var officeEngine = new OfficeEngine();

        var xlsxPath = Path.Combine(_tempDir, "clean.xlsx");
        officeEngine.WriteExcel(xlsxPath,
        [
            new ExcelSheetSpec(
                "Payroll",
                ["IdCard", "Amount", "StaffNo"],
                [
                    ["110101199003071234", "100", "001245"],
                    ["310101199501019999", "250", "012340"],
                    ["Total", "=SUM(B2:B3)", "'007777"]
                ])
        ]);

        var docxPath = Path.Combine(_tempDir, "clean.docx");
        officeEngine.WriteDocx(docxPath,
        [
            new DocxBlockSpec("heading", "Q4 Operational Review", 1),
            new DocxBlockSpec("paragraph", "All quarterly targets were met with zero defects."),
            new DocxBlockSpec("table", Rows: [["Metric", "Result"], ["Completion", "100%"]])
        ]);

        var pptxPath = Path.Combine(_tempDir, "clean.pptx");
        officeEngine.WritePptx(pptxPath,
        [
            new PptxSlideSpec(
                "Executive Summary",
                Bullets: ["Revenue grew 22% YoY", "Customer retention reached 96%"],
                TableRows: [["Region", "Status"], ["APAC", "On Track"]])
        ]);

        var auditor = new OfficeDeliverableAuditor();

        var xlsxReport = auditor.AuditTier1(xlsxPath);
        Assert.True(xlsxReport.Passed, FormatIssues(xlsxReport));
        Assert.Empty(xlsxReport.Issues);

        var docxReport = auditor.AuditTier1(docxPath);
        Assert.True(docxReport.Passed, FormatIssues(docxReport));
        Assert.Empty(docxReport.Issues);

        var pptxReport = auditor.AuditTier1(pptxPath);
        Assert.True(pptxReport.Passed, FormatIssues(pptxReport));
        Assert.Empty(pptxReport.Issues);
    }

    [Fact]
    public async Task AuditTier2VisualAsync_WithoutExternalOfficeOrLibreOffice_FallsBackToHtmlSmoothly()
    {
        var officeEngine = new OfficeEngine();
        var xlsxPath = Path.Combine(_tempDir, "tier2-fallback.xlsx");
        officeEngine.WriteExcel(xlsxPath,
        [
            new ExcelSheetSpec("Summary", ["Item", "Value"], [["Sales", "=1/0"]])
        ]);

        var previewDir = Path.Combine(_tempDir, "preview-out");
        var renderer = new DefaultOfficeVisualRenderer(
            comExporter: NullComPdfExporter.Instance,
            libreOfficeRunner: new DefaultLibreOfficeRunner(allowSystemProbe: false),
            pdfRasterizer: NullPdfRasterizer.Instance,
            allowSystemToolProbe: false);

        var auditor = new OfficeDeliverableAuditor(renderer);
        var report = await auditor.AuditTier2VisualAsync(xlsxPath, previewDir);

        Assert.False(report.Passed);
        Assert.NotNull(report.VisualInspection);
        Assert.Equal("html-fallback", report.VisualInspection!.RendererUsed);
        Assert.NotNull(report.VisualInspection.FallbackHtmlPath);
        Assert.True(File.Exists(report.VisualInspection.FallbackHtmlPath));

        var html = await File.ReadAllTextAsync(report.VisualInspection.FallbackHtmlPath!);
        Assert.Contains("EXCEL_FORMULA_ERROR", html, StringComparison.Ordinal);
        Assert.Contains("FAILED", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AuditTier2VisualAsync_UsesInjectedLibreOfficeAndRasterizerWhenAvailable()
    {
        var officeEngine = new OfficeEngine();
        var docxPath = Path.Combine(_tempDir, "tier2-mocked.docx");
        officeEngine.WriteDocx(docxPath, [new DocxBlockSpec("paragraph", "Clean body content.")]);

        var previewDir = Path.Combine(_tempDir, "preview-mocked");
        var fakePdf = Path.Combine(previewDir, "tier2-mocked.pdf");
        var fakePng = Path.Combine(previewDir, "page-1.png");

        var renderer = new DefaultOfficeVisualRenderer(
            comExporter: NullComPdfExporter.Instance,
            libreOfficeRunner: new StubLibreOfficeRunner(fakePdf),
            pdfRasterizer: new StubPdfRasterizer([fakePng]),
            allowSystemToolProbe: false);

        var auditor = new OfficeDeliverableAuditor(renderer);
        var report = await auditor.AuditTier2VisualAsync(docxPath, previewDir);

        Assert.True(report.Passed);
        Assert.NotNull(report.VisualInspection);
        Assert.Equal("libreoffice-pdf+pdf-rasterizer", report.VisualInspection!.RendererUsed);
        Assert.Null(report.VisualInspection.FallbackHtmlPath);
        Assert.Contains(fakePdf, report.VisualInspection.PreviewArtifacts);
        Assert.Contains(fakePng, report.VisualInspection.PreviewArtifacts);
    }

    [Fact]
    public async Task BuiltInOfficeHooks_PostToolUse_ReportsDiagnosticsForDefectiveFiles_AndPassesCleanFiles()
    {
        var officeEngine = new OfficeEngine();

        // 1. Defective Excel via outputPath & pre-snapshot overwrite
        var badXlsx = Path.Combine(_tempDir, "hook-bad.xlsx");
        using (var wb = new XLWorkbook())
        {
            var ws = wb.Worksheets.Add("Data");
            ws.Cell("A1").Value = 10;
            ws.Cell("A2").FormulaA1 = "=1/0";
            wb.SaveAs(badXlsx);
        }

        // 2. Defective DOCX with placeholder residue
        var badDocx = Path.Combine(_tempDir, "hook-bad.docx");
        officeEngine.WriteDocx(badDocx, [new DocxBlockSpec("paragraph", "待确认：{{待填}}")]);

        // 3. Clean PPTX
        var cleanPptx = Path.Combine(_tempDir, "hook-clean.pptx");
        officeEngine.WritePptx(cleanPptx, [new PptxSlideSpec("Summary", Bullets: ["Point 1", "Point 2"])]);

        var hookEngine = new AgentHookEngine();
        foreach (var def in BuiltInOfficeHooks.CreateDefinitions())
        {
            hookEngine.RegisterHook(def);
        }

        var excelRes = await hookEngine.ExecuteAsync(new HookContext
        {
            SessionId = "s-office",
            TurnId = "t-1",
            Event = HookEvent.PostToolUse,
            WorkspaceRoot = _tempDir,
            ToolName = "office_update_excel",
            ArgumentsJson = System.Text.Json.JsonSerializer.Serialize(new { path = "ignored.xlsx", outputPath = "hook-bad.xlsx" }),
            ToolSucceeded = true
        });

        Assert.Contains(excelRes.Diagnostics, d => d.HookId == BuiltInOfficeHooks.ExcelIntegrityAuditId && d.Code == "EXCEL_FORMULA_ERROR" && d.Severity == "error");
        Assert.NotNull(excelRes.CombinedAdditionalContext);
        Assert.Contains("EXCEL_FORMULA_ERROR", excelRes.CombinedAdditionalContext, StringComparison.Ordinal);

        // 1b. Pre-snapshot passed via HookContext.Metadata catches overwritten formula
        var overwrittenXlsx = Path.Combine(_tempDir, "hook-overwritten.xlsx");
        using (var wb = new XLWorkbook())
        {
            var ws = wb.Worksheets.Add("Sheet1");
            ws.Cell("B2").Value = 100;
            wb.SaveAs(overwrittenXlsx);
        }

        var overwriteRes = await hookEngine.ExecuteAsync(new HookContext
        {
            SessionId = "s-office",
            TurnId = "t-1b",
            Event = HookEvent.PostToolUse,
            WorkspaceRoot = _tempDir,
            ToolName = "office_update_excel",
            ArgumentsJson = System.Text.Json.JsonSerializer.Serialize(new { path = "hook-overwritten.xlsx" }),
            ToolSucceeded = true,
            Metadata = new Dictionary<string, object?>
            {
                ["OfficeAuditPreSnapshot"] = new OfficeAuditPreSnapshot(new Dictionary<string, string> { ["Sheet1!B2"] = "SUM(A1:A2)" })
            }
        });

        Assert.Contains(overwriteRes.Diagnostics, d => d.HookId == BuiltInOfficeHooks.ExcelIntegrityAuditId && d.Code == "EXCEL_FORMULA_OVERWRITTEN" && d.Severity == "error");

        var docxRes = await hookEngine.ExecuteAsync(new HookContext
        {
            SessionId = "s-office",
            TurnId = "t-2",
            Event = HookEvent.PostToolUse,
            WorkspaceRoot = _tempDir,
            ToolName = "office_write",
            ArgumentsJson = System.Text.Json.JsonSerializer.Serialize(new { path = "hook-bad.docx" }),
            ToolSucceeded = true
        });

        Assert.Contains(docxRes.Diagnostics, d => d.HookId == BuiltInOfficeHooks.DocxPptxQualityAuditId && d.Code == "PLACEHOLDER_RESIDUE" && d.Severity == "error");
        Assert.NotNull(docxRes.CombinedAdditionalContext);

        var cleanRes = await hookEngine.ExecuteAsync(new HookContext
        {
            SessionId = "s-office",
            TurnId = "t-3",
            Event = HookEvent.PostToolUse,
            WorkspaceRoot = _tempDir,
            ToolName = "office_write",
            ArgumentsJson = System.Text.Json.JsonSerializer.Serialize(new { path = "hook-clean.pptx" }),
            ToolSucceeded = true
        });

        Assert.Empty(cleanRes.Diagnostics);
        Assert.Null(cleanRes.CombinedAdditionalContext);
    }

    [Fact]
    public void AuditTier1_Excel_FinancialHeadersEbitdaPaidDividend_AndXlookup_DoNotFalsePositive()
    {
        var path = Path.Combine(_tempDir, "financial-modern.xlsx");
        using (var wb = new XLWorkbook())
        {
            var ws = wb.Worksheets.Add("Financials");
            ws.Cell("A1").Value = "Metric";
            ws.Cell("B1").Value = "EBITDA";
            ws.Cell("C1").Value = "Paid";
            ws.Cell("D1").Value = "Dividend";
            ws.Cell("E1").Value = "LookupValue";
            ws.Cell("F1").Value = "Key";
            ws.Cell("G1").Value = "Val";

            ws.Cell("A2").Value = "FY26";
            ws.Cell("B2").Value = 12_500_000_000d; // 1.25e10 (>= 1e10) under EBITDA, formatted currency
            ws.Cell("B2").Style.NumberFormat.Format = "#,##0.00";
            ws.Cell("C2").Value = 15_000_000_000d; // >= 1e10 under Paid
            ws.Cell("C2").Style.NumberFormat.Format = "#,##0";
            ws.Cell("D2").Value = 25_000_000_000d; // >= 1e10 under Dividend
            ws.Cell("D2").Style.NumberFormat.Format = "#,##0";
            ws.Cell("E2").FormulaA1 = "=XLOOKUP(A2,F2:F2,G2:G2)";
            ws.Cell("F2").Value = "FY26";
            ws.Cell("G2").Value = 999;

            wb.SaveAs(path);
        }

        var auditor = new OfficeDeliverableAuditor();
        var report = auditor.AuditTier1(path);

        Assert.True(report.Passed, FormatIssues(report));
        Assert.DoesNotContain(report.Issues, i => i.Code == "EXCEL_LONG_NUMBER_SCIENTIFIC_RISK");
        Assert.DoesNotContain(report.Issues, i => i.Code == "EXCEL_FORMULA_ERROR");
    }

    [Fact]
    public async Task BuiltInOfficeHooks_LeadingSlashPathOnWindows_RunsRealAuditWithoutWipingDiagnostics()
    {
        var badPath = Path.Combine(_tempDir, "bad.xlsx");
        using (var wb = new XLWorkbook())
        {
            var ws = wb.Worksheets.Add("Sheet1");
            ws.Cell("A1").Value = "Calc";
            ws.Cell("A2").FormulaA1 = "=1/0";
            wb.SaveAs(badPath);
        }

        var hookEngine = new AgentHookEngine();
        foreach (var def in BuiltInOfficeHooks.CreateDefinitions())
        {
            hookEngine.RegisterHook(def);
        }

        // Case 1: Target is null and ArgumentsJson has leading-slash "/bad.xlsx"
        var slashRes = await hookEngine.ExecuteAsync(new HookContext
        {
            SessionId = "s-slash",
            TurnId = "t-1",
            Event = HookEvent.PostToolUse,
            WorkspaceRoot = _tempDir,
            ToolName = "office_write",
            ArgumentsJson = System.Text.Json.JsonSerializer.Serialize(new { path = "/bad.xlsx" }),
            ToolSucceeded = true
        });

        Assert.Contains(slashRes.Diagnostics, d => d.Code == "EXCEL_FORMULA_ERROR" && d.Severity == "error");

        // Case 2: Normalized Target is provided alongside leading-slash raw arg
        var targetRes = await hookEngine.ExecuteAsync(new HookContext
        {
            SessionId = "s-slash",
            TurnId = "t-2",
            Event = HookEvent.PostToolUse,
            WorkspaceRoot = _tempDir,
            ToolName = "office_update_excel",
            Target = badPath,
            ArgumentsJson = System.Text.Json.JsonSerializer.Serialize(new { path = "/bad.xlsx" }),
            ToolSucceeded = true
        });

        Assert.Contains(targetRes.Diagnostics, d => d.Code == "EXCEL_FORMULA_ERROR" && d.Severity == "error");
    }

    [Fact]
    public async Task BuiltInOfficeHooks_PreSnapshot_IgnoresIntentionalSheetDeleteAndFullRebuild()
    {
        var path = Path.Combine(_tempDir, "sheet-delete.xlsx");
        using (var wb = new XLWorkbook())
        {
            var s1 = wb.Worksheets.Add("Keep");
            s1.Cell("A1").Value = 10;
            s1.Cell("A2").FormulaA1 = "=A1*2";

            var s2 = wb.Worksheets.Add("ToDelete");
            s2.Cell("B1").Value = 5;
            s2.Cell("B2").FormulaA1 = "=B1+1";
            wb.SaveAs(path);
        }

        var preSnap = OfficeAuditPreSnapshot.CaptureFromExcel(path);

        new OfficeExcelUpdater().Update(new WorkFunny.Contracts.Dto.ExcelUpdateRequest(
            Path: path,
            SheetOps: [new WorkFunny.Contracts.Dto.ExcelSheetOp("delete", "ToDelete")]));

        var hookEngine = new AgentHookEngine();
        foreach (var def in BuiltInOfficeHooks.CreateDefinitions())
        {
            hookEngine.RegisterHook(def);
        }

        var updateRes = await hookEngine.ExecuteAsync(new HookContext
        {
            SessionId = "s-snap",
            TurnId = "t-1",
            Event = HookEvent.PostToolUse,
            WorkspaceRoot = _tempDir,
            ToolName = "office_update_excel",
            Target = path,
            ArgumentsJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                path = "sheet-delete.xlsx",
                sheetOps = new[] { new { action = "delete", sheetName = "ToDelete" } }
            }),
            ToolSucceeded = true,
            Metadata = new Dictionary<string, object?> { ["OfficeAuditPreSnapshot"] = preSnap }
        });

        Assert.DoesNotContain(updateRes.Diagnostics, d => d.Code == "EXCEL_FORMULA_OVERWRITTEN");

        // Full rebuild via office_write should also not falsely complain about prior workbook formulas
        new OfficeEngine().WriteExcelAdvanced(path,
        [
            new WorkFunny.Contracts.Dto.ExcelSheetWriteSpec("FreshSheet", ["Col"], [["100"]])
        ]);

        var rebuildRes = await hookEngine.ExecuteAsync(new HookContext
        {
            SessionId = "s-snap",
            TurnId = "t-2",
            Event = HookEvent.PostToolUse,
            WorkspaceRoot = _tempDir,
            ToolName = "office_write",
            Target = path,
            ArgumentsJson = System.Text.Json.JsonSerializer.Serialize(new { path = "sheet-delete.xlsx" }),
            ToolSucceeded = true,
            Metadata = new Dictionary<string, object?> { ["OfficeAuditPreSnapshot"] = preSnap }
        });

        Assert.DoesNotContain(rebuildRes.Diagnostics, d => d.Code == "EXCEL_FORMULA_OVERWRITTEN");
    }

    [Fact]
    public void AuditTier1_XlsmSupport_AndLockedFileClassifiedAsLockedNotCorrupt()
    {
        var xlsmPath = Path.Combine(_tempDir, "macro.xlsm");
        using (var wb = new XLWorkbook())
        {
            var ws = wb.Worksheets.Add("Sheet1");
            ws.Cell("A1").Value = "Item";
            ws.Cell("A2").Value = 42;
            wb.SaveAs(xlsmPath);
        }

        var auditor = new OfficeDeliverableAuditor();
        var cleanReport = auditor.AuditTier1(xlsmPath);
        Assert.True(cleanReport.Passed, FormatIssues(cleanReport));
        Assert.DoesNotContain(cleanReport.Issues, i => i.Code == "UNSUPPORTED_OFFICE_FORMAT");

        // Hold an exclusive lock on the file and verify it reports OFFICE_FILE_LOCKED rather than OOXML_CORRUPT_PACKAGE
        using var lockStream = new FileStream(xlsmPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var lockedReport = auditor.AuditTier1(xlsmPath);
        Assert.False(lockedReport.Passed);
        Assert.Contains(lockedReport.Issues, i => i.Code == "OFFICE_FILE_LOCKED");
        Assert.DoesNotContain(lockedReport.Issues, i => i.Code == "OOXML_CORRUPT_PACKAGE");
    }

    [Fact]
    public void AuditTier1_Pptx_DecorativeCardOverlapSuppressed_AndShapeAutoFitRespected()
    {
        var path = Path.Combine(_tempDir, "decorative-card-and-autofit.pptx");
        CreatePptxDocument(path, shapeTree =>
        {
            // Textless decorative card container covering left half of slide
            shapeTree.AppendChild(new P.Shape(
                new P.NonVisualShapeProperties(
                    new P.NonVisualDrawingProperties { Id = 2U, Name = "CardContainer" },
                    new P.NonVisualShapeDrawingProperties(new A.ShapeLocks { NoGrouping = true }),
                    new ApplicationNonVisualDrawingProperties()),
                new P.ShapeProperties(
                    new A.Transform2D(new A.Offset { X = 400000L, Y = 400000L }, new A.Extents { Cx = 5000000L, Cy = 4000000L }),
                    new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.RoundRectangle })));

            // Foreground text inside the card with <a:spAutoFit/> and long content
            var lines = Enumerable.Range(1, 8).Select(i => $"Line {i} inside decorative card").ToList();
            var spAutoFitShape = new P.Shape(
                new P.NonVisualShapeProperties(
                    new P.NonVisualDrawingProperties { Id = 3U, Name = "CardBody" },
                    new P.NonVisualShapeDrawingProperties(new A.ShapeLocks { NoGrouping = true }),
                    new ApplicationNonVisualDrawingProperties()),
                new P.ShapeProperties(
                    new A.Transform2D(new A.Offset { X = 600000L, Y = 600000L }, new A.Extents { Cx = 4600000L, Cy = 500000L }),
                    new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle }),
                new P.TextBody(
                    new A.BodyProperties(new A.ShapeAutoFit()),
                    new A.ListStyle()));
            foreach (var line in lines)
            {
                spAutoFitShape.TextBody!.AppendChild(new A.Paragraph(
                    new A.Run(new A.RunProperties { FontSize = 1800 }, new A.Text(line))));
            }
            shapeTree.AppendChild(spAutoFitShape);
        });

        var auditor = new OfficeDeliverableAuditor();
        var report = auditor.AuditTier1(path);

        Assert.True(report.Passed, FormatIssues(report));
        Assert.DoesNotContain(report.Issues, i => i.Code == "ELEMENT_OVERLAP");
        Assert.DoesNotContain(report.Issues, i => i.Code == "TEXT_OVERFLOW_RISK");
    }

    private static string FormatIssues(OfficeAuditReport report)
        => string.Join(Environment.NewLine, report.Issues.Select(i => $"[{i.Severity}] {i.Code} @ {i.Location}: {i.Message}"));

    private static void CreatePptxDocument(string fullPath, Action<ShapeTree> populateSlide)
    {
        using var doc = PresentationDocument.Create(fullPath, PresentationDocumentType.Presentation);
        var presPart = doc.AddPresentationPart();
        presPart.Presentation = new P.Presentation();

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
        layoutPart.SlideLayout = new SlideLayout(
            new CommonSlideData(new ShapeTree(
                new P.NonVisualGroupShapeProperties(
                    new P.NonVisualDrawingProperties { Id = 1U, Name = "" },
                    new P.NonVisualGroupShapeDrawingProperties(),
                    new ApplicationNonVisualDrawingProperties()),
                new GroupShapeProperties(new A.TransformGroup()))));
        layoutPart.AddPart(masterPart);

        presPart.Presentation.SlideMasterIdList = new SlideMasterIdList(
            new SlideMasterId { Id = 2147483648U, RelationshipId = presPart.GetIdOfPart(masterPart) });
        presPart.Presentation.SlideIdList = new SlideIdList();
        presPart.Presentation.SlideSize = new SlideSize { Cx = 12192000, Cy = 6858000, Type = SlideSizeValues.Screen16x9 };
        presPart.Presentation.NotesSize = new NotesSize { Cx = 6858000, Cy = 9144000 };

        var slidePart = presPart.AddNewPart<SlidePart>();
        slidePart.AddPart(layoutPart);

        var shapeTree = new ShapeTree(
            new P.NonVisualGroupShapeProperties(
                new P.NonVisualDrawingProperties { Id = 1U, Name = "" },
                new P.NonVisualGroupShapeDrawingProperties(),
                new ApplicationNonVisualDrawingProperties()),
            new GroupShapeProperties(new A.TransformGroup()));

        populateSlide(shapeTree);

        slidePart.Slide = new Slide(new CommonSlideData(shapeTree));
        slidePart.Slide.Save();

        presPart.Presentation.SlideIdList.AppendChild(new SlideId
        {
            Id = 256U,
            RelationshipId = presPart.GetIdOfPart(slidePart)
        });
        presPart.Presentation.Save();
    }

    private static P.Shape CreatePptxShape(
        uint id,
        string name,
        long x,
        long y,
        long cx,
        long cy,
        IReadOnlyList<string> lines,
        int fontSize = 1800,
        bool normalAutoFit = false)
    {
        var bodyProps = normalAutoFit
            ? new A.BodyProperties(new A.NormalAutoFit())
            : new A.BodyProperties();
        var textBody = new P.TextBody(bodyProps, new A.ListStyle());
        foreach (var line in lines)
        {
            textBody.AppendChild(new A.Paragraph(
                new A.Run(
                    new A.RunProperties { FontSize = fontSize },
                    new A.Text(line))));
        }

        return new P.Shape(
            new P.NonVisualShapeProperties(
                new P.NonVisualDrawingProperties { Id = id, Name = name },
                new P.NonVisualShapeDrawingProperties(new A.ShapeLocks { NoGrouping = true }),
                new ApplicationNonVisualDrawingProperties()),
            new P.ShapeProperties(
                new A.Transform2D(new A.Offset { X = x, Y = y }, new A.Extents { Cx = cx, Cy = cy }),
                new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle }),
            textBody);
    }

    private sealed class StubLibreOfficeRunner(string pdfToCreate) : ILibreOfficeRunner
    {
        public bool IsAvailable => true;

        public async Task<string?> TryConvertToPdfAsync(string officeFilePath, string outputDir, CancellationToken ct = default)
        {
            Directory.CreateDirectory(outputDir);
            await File.WriteAllBytesAsync(pdfToCreate, "%PDF-1.4\n%stub\n"u8.ToArray(), ct);
            return pdfToCreate;
        }
    }

    private sealed class StubPdfRasterizer(IReadOnlyList<string> pngsToCreate) : IPdfRasterizer
    {
        public bool IsAvailable => true;

        public async Task<IReadOnlyList<string>> RasterizePdfToPngAsync(string pdfPath, string outputDir, int maxPages = 20, CancellationToken ct = default)
        {
            Directory.CreateDirectory(outputDir);
            foreach (var png in pngsToCreate)
            {
                await File.WriteAllBytesAsync(png, [137, 80, 78, 71, 13, 10, 26, 10], ct);
            }
            return pngsToCreate;
        }
    }
}
