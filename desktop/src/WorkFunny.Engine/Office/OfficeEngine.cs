using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Presentation;
using DocumentFormat.OpenXml.Wordprocessing;
using UglyToad.PdfPig;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Ocr;
using WorkFunny.Engine.Tools;
using A = DocumentFormat.OpenXml.Drawing;
using C = DocumentFormat.OpenXml.Drawing.Charts;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using P = DocumentFormat.OpenXml.Presentation;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;
using S = DocumentFormat.OpenXml.Spreadsheet;
using W = DocumentFormat.OpenXml.Wordprocessing;
using XDR = DocumentFormat.OpenXml.Drawing.Spreadsheet;

namespace WorkFunny.Engine.Office;

public sealed record ExcelSheetSpec(
    string Name,
    IReadOnlyList<string> Headers,
    IReadOnlyList<IReadOnlyList<string>> Rows);

public sealed record ExcelCellUpdate(
    string Cell,
    string Value);

public sealed record DocxBlockSpec(
    string Type,
    string? Text = null,
    int Level = 1,
    IReadOnlyList<IReadOnlyList<string>>? Rows = null);

public sealed record PptxSlideSpec(
    string Title,
    IReadOnlyList<string>? Bullets = null,
    IReadOnlyList<IReadOnlyList<string>>? TableRows = null);

/// <summary>
/// Commercial-grade native .NET 10 Office engine for .xlsx (ClosedXML + OpenXML),
/// .docx/.pptx (OpenXML), and .pdf (PdfPig + optional local OCR).
/// </summary>
public sealed partial class OfficeEngine
{
    internal static readonly OpenSettings SafeOpenSettings = new()
    {
        MaxCharactersInPart = 64 * 1024 * 1024
    };

    private static readonly HashSet<string> AllowedTotalRowFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "SUM", "AVERAGE", "COUNT", "COUNTA", "MIN", "MAX", "SUBTOTAL", "NONE"
    };

    [GeneratedRegex(@"^[+-]?\d+(?:\.\d+)?E[+-]?\d+$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ScientificNumericIdRegex();

    private const long SlideWidthEmu = 12192000L;
    private const long SlideHeightEmu = 6858000L;
    private const long SlideMarginXEmu = 609600L;
    private const long SlideMarginTopEmu = 365760L;
    private const long SlideMarginBottomEmu = 411480L;

    private readonly LocalOcrService? _ocr;

    public OfficeEngine(LocalOcrService? ocr = null)
    {
        _ocr = ocr;
    }

    public static bool IsOfficeFile(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".xlsx", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".xlsm", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".docx", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".docm", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".pptx", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".pptm", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase);
    }

    // =========================================================================
    // 1. OFFICE READ (Backward-compatible ReadAsMarkdown + Structured Read)
    // =========================================================================

    public string ReadAsMarkdown(string fullPath, int maxRowsPerSheet = 200, int maxPages = 50)
        => ReadAsMarkdownAsync(fullPath, maxRowsPerSheet, maxPages).GetAwaiter().GetResult();

    public async Task<string> ReadAsMarkdownAsync(
        string fullPath,
        int maxRowsPerSheet = 200,
        int maxPages = 50,
        CancellationToken ct = default)
    {
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Office file not found: {fullPath}", fullPath);
        }

        if (_ocr is not null && LocalOcrService.IsImageFile(fullPath))
        {
            return await _ocr.FormatFileOcrMarkdownAsync(fullPath, ct: ct).ConfigureAwait(false);
        }

        var ext = Path.GetExtension(fullPath).ToLowerInvariant();
        return ext switch
        {
            ".xlsx" or ".xlsm" => ReadXlsxLegacyMarkdown(fullPath, maxRowsPerSheet),
            ".docx" or ".docm" => ReadDocx(new OfficeReadRequest(fullPath)),
            ".pptx" or ".pptm" => ReadPptx(new OfficeReadRequest(fullPath)),
            ".pdf" => await ReadPdfAsync(new OfficeReadRequest(fullPath, PageLimit: maxPages), ct).ConfigureAwait(false),
            _ => throw new NotSupportedException($"Unsupported Office extension '{ext}'.")
        };
    }

    public string Read(OfficeReadRequest request)
        => ReadAsync(request).GetAwaiter().GetResult();

    public async Task<string> ReadAsync(OfficeReadRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Path))
        {
            throw new ArgumentException("File path is required.", nameof(request));
        }
        if (!File.Exists(request.Path))
        {
            throw new FileNotFoundException($"Office file not found: {request.Path}", request.Path);
        }

        if (_ocr is not null && LocalOcrService.IsImageFile(request.Path))
        {
            return await _ocr.FormatFileOcrMarkdownAsync(request.Path, ct: ct).ConfigureAwait(false);
        }

        var mode = string.IsNullOrWhiteSpace(request.Mode) ? "content" : request.Mode.Trim().ToLowerInvariant();
        if (mode is not ("overview" or "content" or "inventory"))
        {
            throw new ArgumentException($"Unsupported read mode '{request.Mode}'. Expected 'overview', 'content', or 'inventory'.", nameof(request));
        }

        var normalized = request with { Mode = mode };
        var ext = Path.GetExtension(request.Path).ToLowerInvariant();
        return ext switch
        {
            ".xlsx" or ".xlsm" => ReadXlsxStructured(normalized),
            ".docx" or ".docm" => ReadDocx(normalized),
            ".pptx" or ".pptm" => ReadPptx(normalized),
            ".pdf" => await ReadPdfAsync(normalized, ct).ConfigureAwait(false),
            _ => throw new NotSupportedException($"Unsupported Office extension '{ext}'.")
        };
    }

    private static string ReadXlsxLegacyMarkdown(string fullPath, int maxRowsPerSheet)
    {
        using var wb = new XLWorkbook(fullPath);
        var sb = new StringBuilder();
        sb.AppendLine($"# Excel: {Path.GetFileName(fullPath)}");

        foreach (var ws in wb.Worksheets)
        {
            sb.AppendLine();
            sb.AppendLine($"## Sheet: {ws.Name}");
            var range = ws.RangeUsed();
            if (range is null)
            {
                sb.AppendLine("_(empty sheet)_");
                continue;
            }

            var firstRow = range.FirstRow().RowNumber();
            var lastRow = Math.Min(range.LastRow().RowNumber(), firstRow + maxRowsPerSheet - 1);
            var firstCol = range.FirstColumn().ColumnNumber();
            var lastCol = range.LastColumn().ColumnNumber();

            for (var r = firstRow; r <= lastRow; r++)
            {
                var cells = new List<string>(lastCol - firstCol + 1);
                for (var c = firstCol; c <= lastCol; c++)
                {
                    var text = SafeGetCellFormattedString(ws.Cell(r, c)).Replace("|", "\\|").Replace('\n', ' ');
                    cells.Add(text);
                }
                sb.AppendLine($"| {string.Join(" | ", cells)} |");
                if (r == firstRow)
                {
                    sb.AppendLine($"| {string.Join(" | ", Enumerable.Repeat("---", cells.Count))} |");
                }
            }

            if (range.LastRow().RowNumber() > lastRow)
            {
                sb.AppendLine($"_... ({range.LastRow().RowNumber() - lastRow} more rows omitted)_");
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static string ReadXlsxStructured(OfficeReadRequest req)
    {
        using var wb = new XLWorkbook(req.Path);
        IReadOnlyList<IXLWorksheet> targetSheets;
        if (!string.IsNullOrWhiteSpace(req.SheetName))
        {
            targetSheets = [OfficeExcelUpdater.ResolveWorksheetOrThrow(wb, req.SheetName)];
        }
        else
        {
            targetSheets = wb.Worksheets.ToList();
        }

        var chartCountsBySheet = CountExcelChartsBySheet(req.Path);
        var sb = new StringBuilder();
        sb.AppendLine($"# Excel: {Path.GetFileName(req.Path)} ({wb.Worksheets.Count} sheets)");

        if (req.Mode == "overview")
        {
            foreach (var ws in targetSheets)
            {
                var used = ws.RangeUsed();
                var rowCount = used?.RowCount() ?? 0;
                var colCount = used?.ColumnCount() ?? 0;
                var formulaCount = ws.CellsUsed(c => c.HasFormula).Count();
                sb.AppendLine($"- **{ws.Name}**: rows={rowCount}, cols={colCount}, formulas={formulaCount}");
            }
            return sb.ToString().TrimEnd();
        }

        if (req.Mode == "inventory")
        {
            var wbDefined = wb.DefinedNames.Select(dn => $"{dn.Name}={dn.Ranges.FirstOrDefault()?.RangeAddress.ToStringRelative(true)}").ToList();
            if (wbDefined.Count > 0)
            {
                sb.AppendLine($"Workbook DefinedRanges: {string.Join(", ", wbDefined)}");
            }

            foreach (var ws in targetSheets)
            {
                var used = ws.RangeUsed();
                var addr = used?.RangeAddress.ToStringRelative(false) ?? "(empty)";
                var tables = ws.Tables.Select(t => $"{t.Name}({t.RangeAddress.ToStringRelative(false)})").ToList();
                var sheetDefined = ws.DefinedNames.Select(dn => $"{dn.Name}={dn.Ranges.FirstOrDefault()?.RangeAddress.ToStringRelative(false)}").ToList();
                var chartCount = chartCountsBySheet.TryGetValue(ws.Name, out var cc) ? cc : 0;
                sb.AppendLine($"- **{ws.Name}**: usedRange={addr}, tables=[{string.Join(", ", tables)}], definedRanges=[{string.Join(", ", sheetDefined)}], charts={chartCount}");
            }
            return sb.ToString().TrimEnd();
        }

        // content mode with Row | A | B | C headers
        var rowOffset = Math.Max(0, req.RowOffset);
        var rowLimit = Math.Max(1, req.RowLimit);

        foreach (var ws in targetSheets)
        {
            sb.AppendLine();
            sb.AppendLine($"## Sheet: {ws.Name}");

            IXLRange? range;
            if (!string.IsNullOrWhiteSpace(req.Range))
            {
                var rangeExpr = req.Range.Trim();
                var bangIdx = rangeExpr.IndexOf('!');
                if (bangIdx >= 0)
                {
                    rangeExpr = rangeExpr[(bangIdx + 1)..];
                }
                range = ws.Range(rangeExpr);
            }
            else
            {
                range = ws.RangeUsed();
            }

            if (range is null)
            {
                sb.AppendLine("_(empty sheet)_");
                continue;
            }

            var firstCol = range.FirstColumn().ColumnNumber();
            var lastCol = range.LastColumn().ColumnNumber();
            var firstRow = range.FirstRow().RowNumber() + rowOffset;
            var totalLastRow = range.LastRow().RowNumber();

            if (firstRow > totalLastRow)
            {
                sb.AppendLine($"_(rowOffset {rowOffset} exceeds last row {totalLastRow})_");
                continue;
            }

            var lastRow = Math.Min(totalLastRow, firstRow + rowLimit - 1);

            var colHeaders = new List<string>(lastCol - firstCol + 2) { "Row" };
            for (var c = firstCol; c <= lastCol; c++)
            {
                colHeaders.Add(ColumnIndexToLetter(c));
            }
            sb.AppendLine($"| {string.Join(" | ", colHeaders)} |");
            sb.AppendLine($"| {string.Join(" | ", Enumerable.Repeat("---", colHeaders.Count))} |");

            for (var r = firstRow; r <= lastRow; r++)
            {
                var rowCells = new List<string>(lastCol - firstCol + 2)
                {
                    r.ToString(CultureInfo.InvariantCulture)
                };
                for (var c = firstCol; c <= lastCol; c++)
                {
                    var cell = ws.Cell(r, c);
                    var display = SafeGetCellFormattedString(cell).Replace("|", "\\|").Replace('\n', ' ');
                    if (req.IncludeFormulas && cell.HasFormula)
                    {
                        var f = cell.FormulaA1.StartsWith('=') ? cell.FormulaA1 : "=" + cell.FormulaA1;
                        display = string.IsNullOrEmpty(display) ? f : $"{display} [{f}]";
                    }
                    rowCells.Add(display);
                }
                sb.AppendLine($"| {string.Join(" | ", rowCells)} |");
            }

            if (totalLastRow > lastRow)
            {
                sb.AppendLine($"_... ({totalLastRow - lastRow} more rows omitted)_");
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static Dictionary<string, int> CountExcelChartsBySheet(string fullPath)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var sdoc = SpreadsheetDocument.Open(fullPath, isEditable: false, SafeOpenSettings);
            var wbPart = sdoc.WorkbookPart;
            if (wbPart?.Workbook.Sheets is null)
            {
                return counts;
            }

            foreach (var sheet in wbPart.Workbook.Sheets.Elements<S.Sheet>())
            {
                if (sheet.Id?.Value is null || sheet.Name?.Value is null)
                {
                    continue;
                }
                if (wbPart.GetPartById(sheet.Id.Value) is WorksheetPart wsPart)
                {
                    var chartCount = wsPart.DrawingsPart?.ChartParts.Count() ?? 0;
                    counts[sheet.Name.Value] = chartCount;
                }
            }
        }
        catch
        {
            // Non-fatal fallback
        }
        return counts;
    }

    private static string ReadDocx(OfficeReadRequest req)
    {
        using var doc = WordprocessingDocument.Open(req.Path, isEditable: false, SafeOpenSettings);
        var mainPart = doc.MainDocumentPart;
        var body = mainPart?.Document?.Body;
        if (mainPart is null || body is null)
        {
            return "_(empty document)_";
        }

        if (req.Mode is "overview" or "inventory")
        {
            var sections = Math.Max(1, body.Descendants<W.SectionProperties>().Count());
            var paragraphs = body.Elements<W.Paragraph>().Count();
            var tables = body.Descendants<W.Table>().ToList();
            var headers = mainPart.HeaderParts.Count();
            var footers = mainPart.FooterParts.Count();
            var comments = mainPart.WordprocessingCommentsPart?.Comments?.Elements<W.Comment>().Count() ?? 0;
            var revisions = body.Descendants<W.InsertedRun>().Count() + body.Descendants<W.DeletedRun>().Count();
            var textboxes = body.Descendants<W.TextBoxContent>().Count();

            var metaSb = new StringBuilder();
            metaSb.AppendLine($"# Word: {Path.GetFileName(req.Path)}");
            metaSb.AppendLine($"- Sections: {sections}");
            metaSb.AppendLine($"- Paragraphs: {paragraphs}");
            metaSb.AppendLine($"- Tables: {tables.Count}");
            metaSb.AppendLine($"- Headers: {headers}, Footers: {footers}, Comments: {comments}, Textboxes: {textboxes}, TrackedChanges: {revisions}");

            if (req.Mode == "inventory")
            {
                var headings = body.Elements<W.Paragraph>()
                    .Select((p, idx) => (idx, style: p.ParagraphProperties?.ParagraphStyleId?.Val?.Value ?? "", txt: p.InnerText.Trim()))
                    .Where(x => x.style.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(x.txt))
                    .ToList();
                if (headings.Count > 0)
                {
                    metaSb.AppendLine("## Headings");
                    foreach (var h in headings)
                    {
                        metaSb.AppendLine($"- [{h.idx}] ({h.style}) {h.txt}");
                    }
                }

                for (var t = 0; t < tables.Count; t++)
                {
                    var rows = tables[t].Elements<W.TableRow>().ToList();
                    var cols = rows.Count > 0 ? rows[0].Elements<W.TableCell>().Count() : 0;
                    metaSb.AppendLine($"- Table[{t}]: {rows.Count} rows x {cols} cols");
                }
            }

            return metaSb.ToString().TrimEnd();
        }

        var sb = new StringBuilder();

        // Headers
        var hIdx = 1;
        foreach (var hp in mainPart.HeaderParts)
        {
            var hText = string.Join(" | ", hp.Header?.Descendants<W.Paragraph>().Select(ExtractWordParagraphTextWithRevisions).Where(t => !string.IsNullOrWhiteSpace(t)) ?? []);
            if (!string.IsNullOrWhiteSpace(hText))
            {
                sb.AppendLine($"[Header {hIdx++}] {hText}");
                sb.AppendLine();
            }
        }

        // Body blocks with pagination over paragraphs/tables
        var start = Math.Max(0, req.ParagraphStart);
        var limit = Math.Max(1, req.ParagraphLimit);
        var blockIdx = 0;
        var emitted = 0;

        foreach (var child in body.ChildElements)
        {
            if (child is W.SectionProperties)
            {
                continue;
            }

            if (blockIdx < start)
            {
                blockIdx++;
                continue;
            }
            if (emitted >= limit)
            {
                break;
            }

            if (child is W.Paragraph p)
            {
                var text = ExtractWordParagraphTextWithRevisions(p).Trim();
                var textboxLines = ExtractTextboxLines(p);

                if (!string.IsNullOrEmpty(text))
                {
                    var styleId = p.ParagraphProperties?.ParagraphStyleId?.Val?.Value ?? string.Empty;
                    if (styleId.StartsWith("Heading1", StringComparison.OrdinalIgnoreCase))
                    {
                        sb.AppendLine($"# {text}");
                    }
                    else if (styleId.StartsWith("Heading2", StringComparison.OrdinalIgnoreCase))
                    {
                        sb.AppendLine($"## {text}");
                    }
                    else if (styleId.StartsWith("Heading3", StringComparison.OrdinalIgnoreCase))
                    {
                        sb.AppendLine($"### {text}");
                    }
                    else
                    {
                        sb.AppendLine(text);
                    }
                    sb.AppendLine();
                }

                foreach (var tbLine in textboxLines)
                {
                    sb.AppendLine($"[Textbox] {tbLine}");
                    sb.AppendLine();
                }

                blockIdx++;
                emitted++;
            }
            else if (child is W.Table table)
            {
                var rows = table.Elements<W.TableRow>().ToList();
                for (var r = 0; r < rows.Count; r++)
                {
                    var cells = rows[r].Elements<W.TableCell>()
                        .Select(c => string.Join(" ", c.Elements<W.Paragraph>().Select(ExtractWordParagraphTextWithRevisions))
                            .Trim().Replace("|", "\\|").Replace('\n', ' '))
                        .ToList();
                    if (cells.Count == 0)
                    {
                        continue;
                    }
                    sb.AppendLine($"| {string.Join(" | ", cells)} |");
                    if (r == 0)
                    {
                        sb.AppendLine($"| {string.Join(" | ", Enumerable.Repeat("---", cells.Count))} |");
                    }
                }
                sb.AppendLine();
                blockIdx++;
                emitted++;
            }
        }

        // Footers
        var fIdx = 1;
        foreach (var fp in mainPart.FooterParts)
        {
            var fText = string.Join(" | ", fp.Footer?.Descendants<W.Paragraph>().Select(ExtractWordParagraphTextWithRevisions).Where(t => !string.IsNullOrWhiteSpace(t)) ?? []);
            if (!string.IsNullOrWhiteSpace(fText))
            {
                sb.AppendLine($"[Footer {fIdx++}] {fText}");
                sb.AppendLine();
            }
        }

        // Comments
        var commentList = mainPart.WordprocessingCommentsPart?.Comments?.Elements<W.Comment>().ToList();
        if (commentList is { Count: > 0 })
        {
            sb.AppendLine("### Comments");
            foreach (var c in commentList)
            {
                var author = c.Author?.Value ?? "Unknown";
                var cText = string.Join(" ", c.Descendants<W.Paragraph>().Select(ExtractWordParagraphTextWithRevisions)).Trim();
                sb.AppendLine($"- [Comment by {author} (#{c.Id?.Value})]: {cText}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static string ExtractWordParagraphTextWithRevisions(W.Paragraph paragraph)
    {
        var sb = new StringBuilder();
        foreach (var child in paragraph.ChildElements)
        {
            switch (child)
            {
                case W.Run run:
                    AppendRunVisibleText(run, sb);
                    break;
                case W.InsertedRun ins:
                {
                    var insSb = new StringBuilder();
                    foreach (var r in ins.Descendants<W.Run>())
                    {
                        AppendRunVisibleText(r, insSb);
                    }
                    if (insSb.Length > 0)
                    {
                        var author = string.IsNullOrWhiteSpace(ins.Author?.Value) ? string.Empty : $"({ins.Author.Value})";
                        sb.Append($"[+INS{author}: {insSb}]");
                    }
                    break;
                }
                case W.DeletedRun del:
                {
                    var delSb = new StringBuilder();
                    foreach (var dt in del.Descendants<W.DeletedText>())
                    {
                        delSb.Append(dt.Text);
                    }
                    if (delSb.Length > 0)
                    {
                        var author = string.IsNullOrWhiteSpace(del.Author?.Value) ? string.Empty : $"({del.Author.Value})";
                        sb.Append($"[-DEL{author}: {delSb}]");
                    }
                    break;
                }
                case W.Hyperlink hlink:
                    foreach (var r in hlink.Elements<W.Run>())
                    {
                        AppendRunVisibleText(r, sb);
                    }
                    break;
            }
        }
        return sb.ToString();
    }

    private static void AppendRunVisibleText(W.Run run, StringBuilder sb)
    {
        foreach (var child in run.ChildElements)
        {
            if (child is W.Text t)
            {
                sb.Append(t.Text);
            }
            else if (child is W.TabChar)
            {
                sb.Append('\t');
            }
            else if (child is W.Break)
            {
                sb.Append(' ');
            }
        }
    }

    private static List<string> ExtractTextboxLines(W.Paragraph paragraph)
    {
        var lines = new List<string>();
        foreach (var txbx in paragraph.Descendants().Where(e =>
            e is W.TextBoxContent || string.Equals(e.LocalName, "txbxContent", StringComparison.Ordinal)))
        {
            if (txbx.Ancestors().Any(a => string.Equals(a.LocalName, "Fallback", StringComparison.Ordinal)))
            {
                continue;
            }

            foreach (var innerP in txbx.Elements<W.Paragraph>())
            {
                var line = ExtractWordParagraphTextWithRevisions(innerP).Trim();
                if (!string.IsNullOrEmpty(line))
                {
                    lines.Add(line);
                }
            }
        }
        return lines;
    }

    private static string ReadPptx(OfficeReadRequest req)
    {
        using var doc = PresentationDocument.Open(req.Path, isEditable: false, SafeOpenSettings);
        var presPart = doc.PresentationPart;
        var slideIds = presPart?.Presentation?.SlideIdList?.Elements<SlideId>().ToList();
        if (presPart is null || slideIds is null || slideIds.Count == 0)
        {
            return "_(empty presentation)_";
        }

        var slideCx = (double)(presPart.Presentation?.SlideSize?.Cx?.Value ?? SlideWidthEmu);
        var slideCy = (double)(presPart.Presentation?.SlideSize?.Cy?.Value ?? SlideHeightEmu);

        var startPage = Math.Max(1, req.PageStart);
        var limit = Math.Max(1, req.PageLimit);
        var endPage = Math.Min(slideIds.Count, startPage + limit - 1);

        var sb = new StringBuilder();
        sb.AppendLine($"# PowerPoint: {Path.GetFileName(req.Path)} ({slideIds.Count} slides)");

        if (req.Mode == "overview")
        {
            for (var p = startPage; p <= endPage; p++)
            {
                var sid = slideIds[p - 1];
                if (sid.RelationshipId?.Value is null || presPart.GetPartById(sid.RelationshipId.Value) is not SlidePart sp)
                {
                    continue;
                }
                var tree = sp.Slide?.CommonSlideData?.ShapeTree;
                var shapes = tree is not null ? OfficePptxUpdater.EnumerateShapesRecursive(tree).ToList() : [];
                var title = shapes.FirstOrDefault()?.InnerText.Trim() ?? "(untitled)";
                var tableCount = tree?.Descendants<A.Table>().Count() ?? 0;
                var hasNotes = !string.IsNullOrWhiteSpace(sp.NotesSlidePart?.NotesSlide?.InnerText);
                sb.AppendLine($"- Slide {p}: \"{title}\" (shapes={shapes.Count}, tables={tableCount}, hasNotes={hasNotes})");
            }
            return sb.ToString().TrimEnd();
        }

        if (req.Mode == "inventory")
        {
            for (var p = startPage; p <= endPage; p++)
            {
                var sid = slideIds[p - 1];
                if (sid.RelationshipId?.Value is null || presPart.GetPartById(sid.RelationshipId.Value) is not SlidePart sp)
                {
                    continue;
                }

                sb.AppendLine();
                sb.AppendLine($"## Slide {p} Inventory");
                var tree = sp.Slide?.CommonSlideData?.ShapeTree;
                if (tree is null)
                {
                    continue;
                }

                foreach (var item in CollectPptxInventoryItems(tree, 0, 0, slideCx, slideCy, 0, 0, slideCx, slideCy))
                {
                    var xPct = item.X * 100.0 / slideCx;
                    var yPct = item.Y * 100.0 / slideCy;
                    var wPct = item.Cx * 100.0 / slideCx;
                    var hPct = item.Cy * 100.0 / slideCy;
                    sb.AppendLine(
                        $"- Id={item.Id} Name=\"{item.Name}\" Type={item.Kind} Pos=({xPct:0.0}%, {yPct:0.0}%, {wPct:0.0}%, {hPct:0.0}%)");
                }
            }
            return sb.ToString().TrimEnd();
        }

        // content mode
        for (var p = startPage; p <= endPage; p++)
        {
            var sid = slideIds[p - 1];
            if (sid.RelationshipId?.Value is null || presPart.GetPartById(sid.RelationshipId.Value) is not SlidePart slidePart)
            {
                continue;
            }

            sb.AppendLine();
            sb.AppendLine($"## Slide {p}");
            var tree = slidePart.Slide?.CommonSlideData?.ShapeTree;
            if (tree is not null)
            {
                foreach (var shape in OfficePptxUpdater.EnumerateShapesRecursive(tree))
                {
                    var paragraphs = shape.TextBody?.Elements<A.Paragraph>()
                        .Select(para => para.InnerText.Trim())
                        .Where(t => !string.IsNullOrEmpty(t))
                        .ToList();
                    if (paragraphs is { Count: > 0 })
                    {
                        foreach (var line in paragraphs)
                        {
                            sb.AppendLine($"- {line}");
                        }
                    }
                }

                foreach (var frame in OfficePptxUpdater.EnumerateGraphicFramesRecursive(tree))
                {
                    foreach (var table in frame.Descendants<A.Table>())
                    {
                        var rows = table.Elements<A.TableRow>().ToList();
                        for (var r = 0; r < rows.Count; r++)
                        {
                            var cells = rows[r].Elements<A.TableCell>()
                                .Select(c => c.InnerText.Trim().Replace("|", "\\|").Replace('\n', ' '))
                                .ToList();
                            if (cells.Count == 0)
                            {
                                continue;
                            }
                            sb.AppendLine($"| {string.Join(" | ", cells)} |");
                            if (r == 0)
                            {
                                sb.AppendLine($"| {string.Join(" | ", Enumerable.Repeat("---", cells.Count))} |");
                            }
                        }
                    }
                }
            }

            var notesBody = slidePart.NotesSlidePart?.NotesSlide?.CommonSlideData?.ShapeTree;
            if (notesBody is not null)
            {
                var noteLines = notesBody.Descendants<P.Shape>()
                    .Where(s => s.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties?.PlaceholderShape?.Type?.Value != PlaceholderValues.SlideNumber)
                    .SelectMany(s => s.TextBody?.Elements<A.Paragraph>() ?? [])
                    .Select(para => para.InnerText.Trim())
                    .Where(t => !string.IsNullOrEmpty(t))
                    .ToList();
                if (noteLines.Count > 0)
                {
                    sb.AppendLine("### Speaker Notes");
                    foreach (var nl in noteLines)
                    {
                        sb.AppendLine($"> {nl}");
                    }
                }
            }
        }

        return sb.ToString().TrimEnd();
    }

    private sealed record PptxInventoryItem(uint Id, string Name, string Kind, double X, double Y, double Cx, double Cy);

    private static List<PptxInventoryItem> CollectPptxInventoryItems(
        OpenXmlCompositeElement container,
        double parentX,
        double parentY,
        double parentCx,
        double parentCy,
        double childSpaceX,
        double childSpaceY,
        double childSpaceCx,
        double childSpaceCy)
    {
        var items = new List<PptxInventoryItem>();
        var scaleX = childSpaceCx > 0 ? parentCx / childSpaceCx : 1.0;
        var scaleY = childSpaceCy > 0 ? parentCy / childSpaceCy : 1.0;

        foreach (var child in container.ChildElements)
        {
            if (child is P.Shape s)
            {
                var nv = s.NonVisualShapeProperties?.NonVisualDrawingProperties;
                var xfrm = s.ShapeProperties?.Transform2D;
                var rawX = (double)(xfrm?.Offset?.X?.Value ?? 0);
                var rawY = (double)(xfrm?.Offset?.Y?.Value ?? 0);
                var rawCx = (double)(xfrm?.Extents?.Cx?.Value ?? 0);
                var rawCy = (double)(xfrm?.Extents?.Cy?.Value ?? 0);
                items.Add(new PptxInventoryItem(
                    nv?.Id?.Value ?? 0U,
                    nv?.Name?.Value ?? string.Empty,
                    "Shape",
                    parentX + (rawX - childSpaceX) * scaleX,
                    parentY + (rawY - childSpaceY) * scaleY,
                    rawCx * scaleX,
                    rawCy * scaleY));
            }
            else if (child is P.Picture pic)
            {
                var nv = pic.NonVisualPictureProperties?.NonVisualDrawingProperties;
                var xfrm = pic.ShapeProperties?.Transform2D;
                var rawX = (double)(xfrm?.Offset?.X?.Value ?? 0);
                var rawY = (double)(xfrm?.Offset?.Y?.Value ?? 0);
                var rawCx = (double)(xfrm?.Extents?.Cx?.Value ?? 0);
                var rawCy = (double)(xfrm?.Extents?.Cy?.Value ?? 0);
                items.Add(new PptxInventoryItem(
                    nv?.Id?.Value ?? 0U,
                    nv?.Name?.Value ?? string.Empty,
                    "Picture",
                    parentX + (rawX - childSpaceX) * scaleX,
                    parentY + (rawY - childSpaceY) * scaleY,
                    rawCx * scaleX,
                    rawCy * scaleY));
            }
            else if (child is P.GraphicFrame gf)
            {
                var nv = gf.NonVisualGraphicFrameProperties?.NonVisualDrawingProperties;
                var xfrm = gf.Transform;
                var rawX = (double)(xfrm?.Offset?.X?.Value ?? 0);
                var rawY = (double)(xfrm?.Offset?.Y?.Value ?? 0);
                var rawCx = (double)(xfrm?.Extents?.Cx?.Value ?? 0);
                var rawCy = (double)(xfrm?.Extents?.Cy?.Value ?? 0);
                var kind = gf.Descendants<A.Table>().Any() ? "Table" : "GraphicFrame";
                items.Add(new PptxInventoryItem(
                    nv?.Id?.Value ?? 0U,
                    nv?.Name?.Value ?? string.Empty,
                    kind,
                    parentX + (rawX - childSpaceX) * scaleX,
                    parentY + (rawY - childSpaceY) * scaleY,
                    rawCx * scaleX,
                    rawCy * scaleY));
            }
            else if (child is P.GroupShape g)
            {
                var xfrm = g.GroupShapeProperties?.TransformGroup;
                var gX = parentX + ((double)(xfrm?.Offset?.X?.Value ?? 0) - childSpaceX) * scaleX;
                var gY = parentY + ((double)(xfrm?.Offset?.Y?.Value ?? 0) - childSpaceY) * scaleY;
                var gCx = (double)(xfrm?.Extents?.Cx?.Value ?? (long)parentCx) * scaleX;
                var gCy = (double)(xfrm?.Extents?.Cy?.Value ?? (long)parentCy) * scaleY;
                var chOffX = (double)(xfrm?.ChildOffset?.X?.Value ?? 0);
                var chOffY = (double)(xfrm?.ChildOffset?.Y?.Value ?? 0);
                var chExtCx = (double)(xfrm?.ChildExtents?.Cx?.Value ?? (long)Math.Max(1, gCx));
                var chExtCy = (double)(xfrm?.ChildExtents?.Cy?.Value ?? (long)Math.Max(1, gCy));

                items.AddRange(CollectPptxInventoryItems(g, gX, gY, gCx, gCy, chOffX, chOffY, chExtCx, chExtCy));
            }
        }
        return items;
    }

    private async Task<string> ReadPdfAsync(OfficeReadRequest req, CancellationToken ct)
    {
        using var pdf = PdfDocument.Open(req.Path);
        var sb = new StringBuilder();
        sb.AppendLine($"# PDF: {Path.GetFileName(req.Path)} ({pdf.NumberOfPages} pages)");

        if (pdf.NumberOfPages <= 0)
        {
            sb.AppendLine("_(empty PDF)_");
            return sb.ToString().TrimEnd();
        }

        var startPage = Math.Max(1, req.PageStart);
        if (startPage > pdf.NumberOfPages)
        {
            sb.AppendLine($"_(EOF: pageStart {startPage} exceeds total page count {pdf.NumberOfPages})_");
            return sb.ToString().TrimEnd();
        }

        var limit = Math.Max(1, req.PageLimit);
        var endPage = Math.Min(pdf.NumberOfPages, startPage + limit - 1);

        if (req.Mode is "overview" or "inventory")
        {
            for (var i = startPage; i <= endPage; i++)
            {
                ct.ThrowIfCancellationRequested();
                var page = pdf.GetPage(i);
                var imageCount = page.GetImages().Count();
                sb.AppendLine($"- Page {i}: {page.Width:0}x{page.Height:0} pt, chars={page.Text.Trim().Length}, images={imageCount}");
            }
            return sb.ToString().TrimEnd();
        }

        for (var i = startPage; i <= endPage; i++)
        {
            ct.ThrowIfCancellationRequested();
            var page = pdf.GetPage(i);
            var pageText = page.Text.Trim();
            sb.AppendLine();
            sb.AppendLine($"## Page {i}");

            if (pageText.Length >= 10)
            {
                sb.AppendLine(pageText);
                continue;
            }

            var images = page.GetImages().ToList();
            if (images.Count > 0 && _ocr is not null)
            {
                var ocrTexts = new List<string>();
                foreach (var img in images)
                {
                    ct.ThrowIfCancellationRequested();
                    byte[]? imgBytes = null;
                    if (img.TryGetPng(out var pngBytes))
                    {
                        imgBytes = pngBytes;
                    }
                    else if (img.RawBytes.Count > 0)
                    {
                        imgBytes = img.RawBytes.ToArray();
                    }

                    if (imgBytes is { Length: > 0 })
                    {
                        try
                        {
                            var ocrRes = await _ocr.RecognizeImageBytesAsync(imgBytes, autoDownloadModel: true, ct: ct).ConfigureAwait(false);
                            if (!string.IsNullOrWhiteSpace(ocrRes.Text))
                            {
                                ocrTexts.Add(ocrRes.Text);
                            }
                        }
                        catch
                        {
                            // Skip undecodable image stream or missing offline model
                        }
                    }
                }

                if (ocrTexts.Count > 0)
                {
                    sb.AppendLine("_[OCR 识别扫描件页面]_");
                    sb.AppendLine(string.Join("\n\n", ocrTexts));
                    continue;
                }
            }

            if (!string.IsNullOrWhiteSpace(pageText))
            {
                sb.AppendLine(pageText);
            }
            else if (images.Count > 0)
            {
                sb.AppendLine("_(纯图片扫描件页面：可通过 ocr_recognize 工具或下载本地 OCR 模型识别)_");
            }
        }

        if (pdf.NumberOfPages > endPage)
        {
            sb.AppendLine();
            sb.AppendLine($"_... ({pdf.NumberOfPages - endPage} more pages omitted)_");
        }

        return sb.ToString().TrimEnd();
    }

    // =========================================================================
    // 2. OFFICE WRITE - EXCEL (Legacy + Commercial Advanced with Themes/Charts)
    // =========================================================================

    public void WriteExcel(string fullPath, IReadOnlyList<ExcelSheetSpec> sheets)
    {
        if (sheets is null || sheets.Count == 0)
        {
            throw new ArgumentException("At least one worksheet is required.", nameof(sheets));
        }

        EnsureParentDirectory(fullPath);

        using var wb = new XLWorkbook();
        foreach (var spec in sheets)
        {
            var sheetName = string.IsNullOrWhiteSpace(spec.Name) ? "Sheet1" : spec.Name.Trim();
            var ws = wb.Worksheets.Add(sheetName);

            var rowIdx = 1;
            if (spec.Headers is { Count: > 0 })
            {
                for (var c = 0; c < spec.Headers.Count; c++)
                {
                    var cell = ws.Cell(rowIdx, c + 1);
                    cell.Value = spec.Headers[c] ?? string.Empty;
                    cell.Style.Font.Bold = true;
                    cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#E8F5E9");
                    cell.Style.Border.BottomBorder = XLBorderStyleValues.Thin;
                }
                rowIdx++;
            }

            if (spec.Rows is not null)
            {
                foreach (var row in spec.Rows)
                {
                    for (var c = 0; c < row.Count; c++)
                    {
                        SetCellValuePreservingStyle(ws.Cell(rowIdx, c + 1), row[c]);
                    }
                    rowIdx++;
                }
            }

            ws.Columns().AdjustToContents(1, Math.Max(1, rowIdx - 1), 8, 50);
        }

        wb.SaveAs(fullPath);
    }

    public void WriteExcelAdvanced(string fullPath, IReadOnlyList<ExcelSheetWriteSpec> sheets)
    {
        if (sheets is null || sheets.Count == 0)
        {
            throw new ArgumentException("At least one worksheet is required.", nameof(sheets));
        }

        EnsureParentDirectory(fullPath);

        var chartPlans = new List<(string SheetName, ExcelChartSpec Chart, int LastDataRow, int ColCount, IReadOnlyList<string> Headers)>();

        using (var wb = new XLWorkbook())
        {
            foreach (var spec in sheets)
            {
                var theme = ResolveTheme(spec.Theme);
                var sheetName = string.IsNullOrWhiteSpace(spec.Name) ? "Sheet1" : spec.Name.Trim();
                var ws = wb.Worksheets.Add(sheetName);
                var headers = spec.Headers ?? [];
                var maxRowCols = spec.Rows is { Count: > 0 } ? spec.Rows.Max(r => r.Count) : 0;
                var colCount = Math.Max(1, Math.Max(headers.Count, maxRowCols));

                // Resolve column format map (1-based column index -> spec)
                var colFormatMap = new Dictionary<int, ExcelColumnFormat>();
                if (spec.ColumnFormats is not null)
                {
                    foreach (var cf in spec.ColumnFormats)
                    {
                        var colIdx = cf.ColumnIndex > 0
                            ? cf.ColumnIndex
                            : (!string.IsNullOrWhiteSpace(cf.ColumnLetter) ? ColumnLetterToIndex(cf.ColumnLetter) : 0);
                        if (colIdx >= 1)
                        {
                            colFormatMap[colIdx] = cf;
                        }
                    }
                }

                var rowIdx = 1;
                var hasHeaders = headers.Count > 0;
                if (hasHeaders)
                {
                    for (var c = 0; c < headers.Count; c++)
                    {
                        var cell = ws.Cell(rowIdx, c + 1);
                        cell.Value = headers[c] ?? string.Empty;
                        cell.Style.Font.Bold = true;
                        cell.Style.Font.FontColor = XLColor.White;
                        cell.Style.Font.FontName = "Microsoft YaHei";
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#" + theme.PrimaryHex);
                        cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                        cell.Style.Border.BottomBorder = XLBorderStyleValues.Medium;
                        cell.Style.Border.BottomBorderColor = XLColor.FromHtml("#" + theme.DarkHex);
                    }
                    ws.Row(rowIdx).Height = 24;
                    rowIdx++;
                }

                var dataStartRow = rowIdx;
                if (spec.Rows is not null)
                {
                    for (var r = 0; r < spec.Rows.Count; r++)
                    {
                        var row = spec.Rows[r];
                        var isStripe = r % 2 == 1;
                        for (var c = 0; c < row.Count; c++)
                        {
                            var colNum = c + 1;
                            var cell = ws.Cell(rowIdx, colNum);
                            if (colFormatMap.TryGetValue(colNum, out var fmt))
                            {
                                SetFormattedExcelCell(cell, row[c], fmt);
                            }
                            else
                            {
                                SetCellValuePreservingStyle(cell, row[c]);
                            }

                            cell.Style.Font.FontName = "Microsoft YaHei";
                            if (isStripe)
                            {
                                cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#" + theme.LightTintHex);
                            }
                            cell.Style.Border.BottomBorder = XLBorderStyleValues.Thin;
                            cell.Style.Border.BottomBorderColor = XLColor.FromHtml("#E5E7EB");
                        }
                        rowIdx++;
                    }
                }

                var lastDataRow = Math.Max(dataStartRow, rowIdx - 1);

                if (spec.TotalRow && spec.Rows is { Count: > 0 })
                {
                    var totalRowIdx = rowIdx;
                    var func = string.IsNullOrWhiteSpace(spec.TotalRowFunction)
                        ? "SUM"
                        : spec.TotalRowFunction.Trim().ToUpperInvariant();
                    if (!AllowedTotalRowFunctions.Contains(func))
                    {
                        throw new ArgumentException(
                            $"Unsupported TotalRowFunction '{spec.TotalRowFunction}'. Allowed values: SUM, AVERAGE, COUNT, COUNTA, MIN, MAX, SUBTOTAL, NONE.");
                    }

                    var totalCols = spec.TotalColumns is { Count: > 0 }
                        ? new HashSet<int>(spec.TotalColumns)
                        : InferNumericColumns(spec.Rows, colFormatMap, colCount);

                    for (var colNum = 1; colNum <= colCount; colNum++)
                    {
                        var cell = ws.Cell(totalRowIdx, colNum);
                        if (colNum == 1 && !totalCols.Contains(1))
                        {
                            cell.Value = "Total";
                        }
                        else if (totalCols.Contains(colNum) && func != "NONE")
                        {
                            var colLetter = ColumnIndexToLetter(colNum);
                            var rangeRef = $"{colLetter}{dataStartRow}:{colLetter}{lastDataRow}";
                            cell.FormulaA1 = func == "SUBTOTAL"
                                ? $"=SUBTOTAL(109,{rangeRef})"
                                : $"={func}({rangeRef})";

                            if (colFormatMap.TryGetValue(colNum, out var fmt))
                            {
                                ApplyColumnNumberFormat(cell, fmt);
                            }
                        }

                        cell.Style.Font.Bold = true;
                        cell.Style.Font.FontName = "Microsoft YaHei";
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#" + theme.SoftTintHex);
                        cell.Style.Border.TopBorder = XLBorderStyleValues.Thin;
                        cell.Style.Border.BottomBorder = XLBorderStyleValues.Double;
                    }
                    rowIdx++;
                }

                if (spec.FreezeTopRow && hasHeaders)
                {
                    ws.SheetView.FreezeRows(1);
                }

                if (spec.AutoFilter && hasHeaders && lastDataRow >= 1)
                {
                    ws.Range(1, 1, lastDataRow, colCount).SetAutoFilter();
                }

                ws.Columns(1, colCount).AdjustToContents(1, Math.Max(1, rowIdx - 1), 10, 50);
                foreach (var (colNum, fmt) in colFormatMap)
                {
                    if (fmt.Width is > 0)
                    {
                        ws.Column(colNum).Width = fmt.Width.Value;
                    }
                }

                if (spec.Chart is not null && spec.Rows is { Count: > 0 })
                {
                    chartPlans.Add((sheetName, spec.Chart, lastDataRow, colCount, headers));
                }
            }

            wb.SaveAs(fullPath);
        }

        if (chartPlans.Count > 0)
        {
            AttachOpenXmlCharts(fullPath, chartPlans);
        }
    }

    private static void SetFormattedExcelCell(IXLCell cell, string? rawValue, ExcelColumnFormat fmt)
    {
        var kind = (fmt.Format ?? "text").Trim().ToLowerInvariant();
        var raw = rawValue ?? string.Empty;
        var trimmed = raw.Trim();

        if (kind == "text")
        {
            cell.Style.NumberFormat.Format = !string.IsNullOrWhiteSpace(fmt.CustomNumberFormat)
                ? fmt.CustomNumberFormat
                : "@";
            cell.Value = raw.StartsWith('\'') ? raw[1..] : raw;
            return;
        }

        if (trimmed.StartsWith('=') && trimmed.Length > 1)
        {
            cell.FormulaA1 = trimmed;
            ApplyColumnNumberFormat(cell, fmt);
            return;
        }

        switch (kind)
        {
            case "currency":
            case "integer":
            {
                var cleaned = trimmed.Replace("$", "").Replace("¥", "").Replace("€", "").Replace(",", "").Trim();
                if (double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out var num) && double.IsFinite(num))
                {
                    cell.Value = num;
                    ApplyColumnNumberFormat(cell, fmt);
                    return;
                }
                break;
            }

            case "percent":
            {
                var isPctLiteral = trimmed.EndsWith('%');
                var cleaned = trimmed.TrimEnd('%', ' ').Replace(",", "");
                if (double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out var num) && double.IsFinite(num))
                {
                    cell.Value = isPctLiteral ? num / 100.0 : num;
                    ApplyColumnNumberFormat(cell, fmt);
                    return;
                }
                break;
            }

            case "date":
            {
                if (DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                {
                    cell.Value = dt;
                    ApplyColumnNumberFormat(cell, fmt);
                    return;
                }
                break;
            }
        }

        SetCellValuePreservingStyle(cell, rawValue);
    }

    private static void ApplyColumnNumberFormat(IXLCell cell, ExcelColumnFormat fmt)
    {
        if (!string.IsNullOrWhiteSpace(fmt.CustomNumberFormat))
        {
            cell.Style.NumberFormat.Format = fmt.CustomNumberFormat;
            return;
        }

        var kind = (fmt.Format ?? "text").Trim().ToLowerInvariant();
        cell.Style.NumberFormat.Format = kind switch
        {
            "currency" => "#,##0.00",
            "percent" => "0.00%",
            "date" => "yyyy-mm-dd",
            "integer" => "#,##0",
            "text" => "@",
            _ => "General"
        };
    }

    private static HashSet<int> InferNumericColumns(
        IReadOnlyList<IReadOnlyList<string>> rows,
        Dictionary<int, ExcelColumnFormat> fmtMap,
        int colCount)
    {
        var result = new HashSet<int>();
        for (var col = 2; col <= colCount; col++)
        {
            if (fmtMap.TryGetValue(col, out var fmt)
                && fmt.Format.Trim().ToLowerInvariant() is "currency" or "integer")
            {
                result.Add(col);
                continue;
            }

            var hasNumeric = false;
            var allNonEmptyNumeric = true;
            foreach (var row in rows)
            {
                if (col - 1 >= row.Count)
                {
                    continue;
                }
                var val = row[col - 1]?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(val))
                {
                    continue;
                }
                if (val.StartsWith('='))
                {
                    hasNumeric = true;
                    continue;
                }
                if (!IsRiskyNumericIdentifierText(val)
                    && double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out var num)
                    && double.IsFinite(num))
                {
                    hasNumeric = true;
                }
                else
                {
                    allNonEmptyNumeric = false;
                    break;
                }
            }

            if (hasNumeric && allNonEmptyNumeric)
            {
                result.Add(col);
            }
        }
        return result;
    }

    private static void AttachOpenXmlCharts(
        string fullPath,
        List<(string SheetName, ExcelChartSpec Chart, int LastDataRow, int ColCount, IReadOnlyList<string> Headers)> chartPlans)
    {
        // First read cached data values via ClosedXML for chart caches
        var cachedSeriesData = new Dictionary<string, (List<string> Categories, List<(string Name, int ColIdx, List<double> Values)> Series)>(StringComparer.OrdinalIgnoreCase);
        using (var wb = new XLWorkbook(fullPath))
        {
            foreach (var plan in chartPlans)
            {
                var ws = wb.Worksheet(plan.SheetName);
                var dataStartRow = plan.Headers.Count > 0 ? 2 : 1;
                var catCol = ResolveChartCategoryColumn(plan.Chart, plan.Headers);
                var valCols = ResolveChartValueColumns(plan.Chart, plan.Headers, catCol, plan.ColCount);

                var cats = new List<string>();
                for (var r = dataStartRow; r <= plan.LastDataRow; r++)
                {
                    cats.Add(SafeGetCellFormattedString(ws.Cell(r, catCol)));
                }

                var seriesList = new List<(string Name, int ColIdx, List<double> Values)>();
                foreach (var vc in valCols)
                {
                    var sName = vc - 1 < plan.Headers.Count && !string.IsNullOrWhiteSpace(plan.Headers[vc - 1])
                        ? plan.Headers[vc - 1]
                        : $"Series {ColumnIndexToLetter(vc)}";
                    var vals = new List<double>();
                    for (var r = dataStartRow; r <= plan.LastDataRow; r++)
                    {
                        var cell = ws.Cell(r, vc);
                        if (cell.DataType == XLDataType.Number)
                        {
                            vals.Add(cell.GetDouble());
                        }
                        else if (double.TryParse(SafeGetCellFormattedString(cell).Replace(",", "").Replace("$", "").Replace("¥", "").TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                        {
                            vals.Add(parsed);
                        }
                        else
                        {
                            vals.Add(0.0);
                        }
                    }
                    seriesList.Add((sName, vc, vals));
                }

                cachedSeriesData[plan.SheetName] = (cats, seriesList);
            }
        }

        using var sdoc = SpreadsheetDocument.Open(fullPath, isEditable: true, SafeOpenSettings);
        var wbPart = sdoc.WorkbookPart!;
        foreach (var plan in chartPlans)
        {
            var sheetEl = wbPart.Workbook.Sheets!.Elements<S.Sheet>()
                .First(s => string.Equals(s.Name?.Value, plan.SheetName, StringComparison.OrdinalIgnoreCase));
            var wsPart = (WorksheetPart)wbPart.GetPartById(sheetEl.Id!.Value!);

            var drawingsPart = wsPart.AddNewPart<DrawingsPart>();
            var chartPart = drawingsPart.AddNewPart<ChartPart>();

            var (cats, seriesList) = cachedSeriesData[plan.SheetName];
            var catCol = ResolveChartCategoryColumn(plan.Chart, plan.Headers);
            var hasHeaders = plan.Headers.Count > 0;
            var dataStartRow = hasHeaders ? 2 : 1;
            var escapedSheet = plan.SheetName.Replace("'", "''");
            var catColLetter = ColumnIndexToLetter(catCol);
            var catFormula = $"'{escapedSheet}'!${catColLetter}${dataStartRow}:${catColLetter}${plan.LastDataRow}";

            chartPart.ChartSpace = BuildChartSpace(plan.Chart, escapedSheet, hasHeaders, dataStartRow, plan.LastDataRow, catFormula, cats, seriesList);
            chartPart.ChartSpace.Save();

            var fromCol = plan.Chart.AnchorCol ?? (plan.ColCount + 1);
            var fromRow = plan.Chart.AnchorRow ?? 1;
            var toCol = fromCol + 7;
            var toRow = fromRow + 15;

            var chartRelId = drawingsPart.GetIdOfPart(chartPart);
            drawingsPart.WorksheetDrawing = new XDR.WorksheetDrawing(
                new XDR.TwoCellAnchor(
                    new XDR.FromMarker(
                        new XDR.ColumnId(fromCol.ToString(CultureInfo.InvariantCulture)),
                        new XDR.ColumnOffset("0"),
                        new XDR.RowId(fromRow.ToString(CultureInfo.InvariantCulture)),
                        new XDR.RowOffset("0")),
                    new XDR.ToMarker(
                        new XDR.ColumnId(toCol.ToString(CultureInfo.InvariantCulture)),
                        new XDR.ColumnOffset("0"),
                        new XDR.RowId(toRow.ToString(CultureInfo.InvariantCulture)),
                        new XDR.RowOffset("0")),
                    new XDR.GraphicFrame(
                        new XDR.NonVisualGraphicFrameProperties(
                            new XDR.NonVisualDrawingProperties { Id = 2U, Name = plan.Chart.Title ?? "Chart" },
                            new XDR.NonVisualGraphicFrameDrawingProperties()),
                        new XDR.Transform(
                            new A.Offset { X = 0L, Y = 0L },
                            new A.Extents { Cx = 0L, Cy = 0L }),
                        new A.Graphic(
                            new A.GraphicData(
                                new C.ChartReference { Id = chartRelId })
                            {
                                Uri = "http://schemas.openxmlformats.org/drawingml/2006/chart"
                            }))
                    { Macro = string.Empty },
                    new XDR.ClientData())
                { EditAs = XDR.EditAsValues.OneCell });
            drawingsPart.WorksheetDrawing.Save();

            var drawingEl = new S.Drawing { Id = wsPart.GetIdOfPart(drawingsPart) };
            var wsXml = wsPart.Worksheet;
            var insertBefore = wsXml.GetFirstChild<S.LegacyDrawing>() as OpenXmlElement
                ?? wsXml.GetFirstChild<S.LegacyDrawingHeaderFooter>() as OpenXmlElement
                ?? wsXml.GetFirstChild<S.DrawingHeaderFooter>() as OpenXmlElement
                ?? wsXml.GetFirstChild<S.Picture>() as OpenXmlElement
                ?? wsXml.GetFirstChild<S.OleObjects>() as OpenXmlElement
                ?? wsXml.GetFirstChild<S.Controls>() as OpenXmlElement
                ?? wsXml.GetFirstChild<S.WebPublishItems>() as OpenXmlElement
                ?? wsXml.GetFirstChild<S.TableParts>() as OpenXmlElement
                ?? wsXml.GetFirstChild<S.WorksheetExtensionList>();
            if (insertBefore is not null)
            {
                wsXml.InsertBefore(drawingEl, insertBefore);
            }
            else
            {
                wsXml.AppendChild(drawingEl);
            }
            wsXml.Save();
        }
    }

    private static C.ChartSpace BuildChartSpace(
        ExcelChartSpec spec,
        string escapedSheetName,
        bool hasHeaders,
        int dataStartRow,
        int lastDataRow,
        string catFormula,
        List<string> cats,
        List<(string Name, int ColIdx, List<double> Values)> seriesList)
    {
        var chartType = (spec.Type ?? "bar").Trim().ToLowerInvariant();
        var plotArea = new C.PlotArea(new C.Layout());
        const uint catAxisId = 48650112U;
        const uint valAxisId = 48650113U;

        if (chartType == "pie")
        {
            var pieChart = new C.PieChart(new C.VaryColors { Val = true });
            var firstSeries = seriesList.FirstOrDefault();
            if (firstSeries.Values is not null)
            {
                var valColLetter = ColumnIndexToLetter(firstSeries.ColIdx);
                var valFormula = $"'{escapedSheetName}'!${valColLetter}${dataStartRow}:${valColLetter}${lastDataRow}";
                var titleFormula = hasHeaders ? $"'{escapedSheetName}'!${valColLetter}$1" : null;

                pieChart.AppendChild(new C.PieChartSeries(
                    new C.Index { Val = 0U },
                    new C.Order { Val = 0U },
                    BuildSeriesText(firstSeries.Name, titleFormula),
                    BuildCategoryAxisData(catFormula, cats),
                    BuildChartValues(valFormula, firstSeries.Values)));
            }
            pieChart.AppendChild(new C.FirstSliceAngle { Val = (ushort)0 });
            plotArea.AppendChild(pieChart);
        }
        else if (chartType == "line")
        {
            var lineChart = new C.LineChart(
                new C.Grouping { Val = C.GroupingValues.Standard },
                new C.VaryColors { Val = false });

            for (var i = 0; i < seriesList.Count; i++)
            {
                var s = seriesList[i];
                var valColLetter = ColumnIndexToLetter(s.ColIdx);
                var valFormula = $"'{escapedSheetName}'!${valColLetter}${dataStartRow}:${valColLetter}${lastDataRow}";
                var titleFormula = hasHeaders ? $"'{escapedSheetName}'!${valColLetter}$1" : null;

                lineChart.AppendChild(new C.LineChartSeries(
                    new C.Index { Val = (uint)i },
                    new C.Order { Val = (uint)i },
                    BuildSeriesText(s.Name, titleFormula),
                    new C.Marker(new C.Symbol { Val = C.MarkerStyleValues.Circle }),
                    BuildCategoryAxisData(catFormula, cats),
                    BuildChartValues(valFormula, s.Values)));
            }

            lineChart.AppendChild(new C.ShowMarker { Val = true });
            lineChart.AppendChild(new C.AxisId { Val = catAxisId });
            lineChart.AppendChild(new C.AxisId { Val = valAxisId });
            plotArea.AppendChild(lineChart);
            plotArea.AppendChild(BuildCategoryAxis(catAxisId, valAxisId));
            plotArea.AppendChild(BuildValueAxis(valAxisId, catAxisId));
        }
        else
        {
            var barChart = new C.BarChart(
                new C.BarDirection { Val = C.BarDirectionValues.Column },
                new C.BarGrouping { Val = C.BarGroupingValues.Clustered },
                new C.VaryColors { Val = false });

            for (var i = 0; i < seriesList.Count; i++)
            {
                var s = seriesList[i];
                var valColLetter = ColumnIndexToLetter(s.ColIdx);
                var valFormula = $"'{escapedSheetName}'!${valColLetter}${dataStartRow}:${valColLetter}${lastDataRow}";
                var titleFormula = hasHeaders ? $"'{escapedSheetName}'!${valColLetter}$1" : null;

                barChart.AppendChild(new C.BarChartSeries(
                    new C.Index { Val = (uint)i },
                    new C.Order { Val = (uint)i },
                    BuildSeriesText(s.Name, titleFormula),
                    BuildCategoryAxisData(catFormula, cats),
                    BuildChartValues(valFormula, s.Values)));
            }

            barChart.AppendChild(new C.GapWidth { Val = (ushort)150 });
            barChart.AppendChild(new C.AxisId { Val = catAxisId });
            barChart.AppendChild(new C.AxisId { Val = valAxisId });
            plotArea.AppendChild(barChart);
            plotArea.AppendChild(BuildCategoryAxis(catAxisId, valAxisId));
            plotArea.AppendChild(BuildValueAxis(valAxisId, catAxisId));
        }

        var chart = new C.Chart();
        if (!string.IsNullOrWhiteSpace(spec.Title))
        {
            chart.AppendChild(new C.Title(
                new C.ChartText(
                    new C.RichText(
                        new A.BodyProperties(),
                        new A.ListStyle(),
                        new A.Paragraph(
                            new A.Run(
                                new A.RunProperties { Language = "zh-CN", FontSize = 1400, Bold = true },
                                new A.Text(spec.Title))))),
                new C.Overlay { Val = false }));
            chart.AppendChild(new C.AutoTitleDeleted { Val = false });
        }
        else
        {
            chart.AppendChild(new C.AutoTitleDeleted { Val = true });
        }

        chart.AppendChild(plotArea);
        chart.AppendChild(new C.Legend(
            new C.LegendPosition { Val = C.LegendPositionValues.Bottom },
            new C.Overlay { Val = false }));
        chart.AppendChild(new C.PlotVisibleOnly { Val = true });

        return new C.ChartSpace(
            new C.RoundedCorners { Val = false },
            chart);
    }

    private static C.SeriesText BuildSeriesText(string name, string? formula)
        => string.IsNullOrWhiteSpace(formula)
            ? new C.SeriesText(new C.NumericValue(name))
            : new C.SeriesText(new C.StringReference(
                new C.Formula(formula),
                new C.StringCache(
                    new C.PointCount { Val = 1U },
                    new C.StringPoint(new C.NumericValue(name)) { Index = 0U })));

    private static C.CategoryAxisData BuildCategoryAxisData(string formula, List<string> cats)
    {
        var strCache = new C.StringCache(new C.PointCount { Val = (uint)cats.Count });
        for (var i = 0; i < cats.Count; i++)
        {
            strCache.AppendChild(new C.StringPoint(new C.NumericValue(cats[i])) { Index = (uint)i });
        }
        return new C.CategoryAxisData(new C.StringReference(new C.Formula(formula), strCache));
    }

    private static C.Values BuildChartValues(string formula, List<double> values)
    {
        var numCache = new C.NumberingCache(
            new C.FormatCode("General"),
            new C.PointCount { Val = (uint)values.Count });
        for (var i = 0; i < values.Count; i++)
        {
            numCache.AppendChild(new C.NumericPoint(new C.NumericValue(values[i].ToString(CultureInfo.InvariantCulture))) { Index = (uint)i });
        }
        return new C.Values(new C.NumberReference(new C.Formula(formula), numCache));
    }

    private static C.CategoryAxis BuildCategoryAxis(uint axisId, uint crossAxisId)
        => new(
            new C.AxisId { Val = axisId },
            new C.Scaling(new C.Orientation { Val = C.OrientationValues.MinMax }),
            new C.Delete { Val = false },
            new C.AxisPosition { Val = C.AxisPositionValues.Bottom },
            new C.TickLabelPosition { Val = C.TickLabelPositionValues.NextTo },
            new C.CrossingAxis { Val = crossAxisId },
            new C.Crosses { Val = C.CrossesValues.AutoZero },
            new C.AutoLabeled { Val = true },
            new C.LabelAlignment { Val = C.LabelAlignmentValues.Center },
            new C.LabelOffset { Val = (ushort)100 });

    private static C.ValueAxis BuildValueAxis(uint axisId, uint crossAxisId)
        => new(
            new C.AxisId { Val = axisId },
            new C.Scaling(new C.Orientation { Val = C.OrientationValues.MinMax }),
            new C.Delete { Val = false },
            new C.AxisPosition { Val = C.AxisPositionValues.Left },
            new C.MajorGridlines(),
            new C.NumberingFormat { FormatCode = "General", SourceLinked = true },
            new C.TickLabelPosition { Val = C.TickLabelPositionValues.NextTo },
            new C.CrossingAxis { Val = crossAxisId },
            new C.Crosses { Val = C.CrossesValues.AutoZero },
            new C.CrossBetween { Val = C.CrossBetweenValues.Between });

    private static int ResolveChartCategoryColumn(ExcelChartSpec chart, IReadOnlyList<string> headers)
    {
        if (chart.CategoryColIndex is >= 1)
        {
            return chart.CategoryColIndex.Value;
        }
        if (!string.IsNullOrWhiteSpace(chart.CategoryColumn))
        {
            for (var i = 0; i < headers.Count; i++)
            {
                if (string.Equals(headers[i], chart.CategoryColumn.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return i + 1;
                }
            }
            var parsed = TryParseColumnLetter(chart.CategoryColumn);
            if (parsed > 0)
            {
                return parsed;
            }
        }
        return 1;
    }

    private static List<int> ResolveChartValueColumns(
        ExcelChartSpec chart,
        IReadOnlyList<string> headers,
        int catCol,
        int colCount)
    {
        var cols = new List<int>();
        if (chart.ValueColIndices is { Count: > 0 })
        {
            cols.AddRange(chart.ValueColIndices.Where(c => c >= 1 && c <= colCount));
        }
        else if (chart.ValueColumns is { Count: > 0 })
        {
            foreach (var vc in chart.ValueColumns)
            {
                var found = false;
                for (var i = 0; i < headers.Count; i++)
                {
                    if (string.Equals(headers[i], vc.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        cols.Add(i + 1);
                        found = true;
                        break;
                    }
                }
                if (!found)
                {
                    var parsed = TryParseColumnLetter(vc);
                    if (parsed >= 1 && parsed <= colCount)
                    {
                        cols.Add(parsed);
                    }
                }
            }
        }

        if (cols.Count == 0)
        {
            for (var c = 1; c <= colCount; c++)
            {
                if (c != catCol)
                {
                    cols.Add(c);
                }
            }
        }

        if (cols.Count == 0)
        {
            cols.Add(1);
        }
        return cols;
    }

    // =========================================================================
    // 3. OFFICE WRITE - WORD (Legacy + Commercial Advanced with Numbering/Images)
    // =========================================================================

    public void WriteDocx(string fullPath, IReadOnlyList<DocxBlockSpec> blocks)
    {
        if (blocks is null || blocks.Count == 0)
        {
            throw new ArgumentException("At least one block is required.", nameof(blocks));
        }

        EnsureParentDirectory(fullPath);

        using var doc = WordprocessingDocument.Create(fullPath, WordprocessingDocumentType.Document);
        var mainPart = doc.AddMainDocumentPart();
        EnsureDocxStyleDefinitionsPart(mainPart);
        mainPart.Document = new Document(new Body());
        var body = mainPart.Document.Body!;

        foreach (var block in blocks)
        {
            var kind = block.Type?.Trim().ToLowerInvariant() ?? "paragraph";
            if (kind == "heading")
            {
                var p = new Paragraph(
                    new ParagraphProperties(new ParagraphStyleId { Val = $"Heading{Math.Clamp(block.Level, 1, 3)}" }),
                    new W.Run(new W.Text(block.Text ?? string.Empty) { Space = SpaceProcessingModeValues.Preserve }));
                body.AppendChild(p);
            }
            else if (kind == "table" && block.Rows is { Count: > 0 })
            {
                var maxCols = block.Rows.Max(r => r.Count);
                var tableGrid = new TableGrid();
                for (var c = 0; c < maxCols; c++)
                {
                    tableGrid.AppendChild(new GridColumn { Width = "2400" });
                }

                var table = new W.Table(
                    new TableProperties(
                        new TableBorders(
                            new TopBorder { Val = BorderValues.Single, Size = 4 },
                            new LeftBorder { Val = BorderValues.Single, Size = 4 },
                            new BottomBorder { Val = BorderValues.Single, Size = 4 },
                            new RightBorder { Val = BorderValues.Single, Size = 4 },
                            new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4 },
                            new InsideVerticalBorder { Val = BorderValues.Single, Size = 4 })),
                    tableGrid);

                foreach (var rowData in block.Rows)
                {
                    var tr = new W.TableRow();
                    for (var c = 0; c < maxCols; c++)
                    {
                        var cellText = c < rowData.Count ? rowData[c] : string.Empty;
                        tr.AppendChild(new W.TableCell(new Paragraph(new W.Run(new W.Text(cellText ?? string.Empty)))));
                    }
                    table.AppendChild(tr);
                }
                body.AppendChild(table);
            }
            else
            {
                body.AppendChild(new Paragraph(new W.Run(new W.Text(block.Text ?? string.Empty) { Space = SpaceProcessingModeValues.Preserve })));
            }
        }

        mainPart.Document.Save();
    }

    public void WriteDocxAdvanced(string fullPath, IReadOnlyList<DocxRichBlockSpec> blocks, DocxConfigSpec? config = null)
    {
        if (blocks is null || blocks.Count == 0)
        {
            throw new ArgumentException("At least one block is required.", nameof(blocks));
        }

        EnsureParentDirectory(fullPath);
        config ??= new DocxConfigSpec();
        var theme = ResolveTheme(config.Theme);

        var isLetter = string.Equals(config.PaperSize, "Letter", StringComparison.OrdinalIgnoreCase);
        var pageWidthTwips = isLetter ? 12240U : 11906U;
        var pageHeightTwips = isLetter ? 15840U : 16838U;
        var marginTop = (int)Math.Round(Math.Max(0.25, config.MarginTopInches) * 1440);
        var marginBottom = (int)Math.Round(Math.Max(0.25, config.MarginBottomInches) * 1440);
        var marginLeft = (uint)Math.Round(Math.Max(0.25, config.MarginLeftInches) * 1440);
        var marginRight = (uint)Math.Round(Math.Max(0.25, config.MarginRightInches) * 1440);
        var usableWidthTwips = (int)Math.Max(1440, pageWidthTwips - marginLeft - marginRight);
        var usableWidthEmu = usableWidthTwips * 635L; // 1 twip = 635 EMU

        using var doc = WordprocessingDocument.Create(fullPath, WordprocessingDocumentType.Document);
        var mainPart = doc.AddMainDocumentPart();
        EnsureDocxStyleDefinitionsPart(mainPart, theme);
        var numberingPart = EnsureDocxNumberingPart(mainPart);
        var nextNumInstanceId = 2; // 1 = bullet list, 2+ = numbered lists

        mainPart.Document = new Document(new Body());
        var body = mainPart.Document.Body!;
        uint docDrawingId = 1U;

        foreach (var block in blocks)
        {
            var kind = (block.Type ?? "paragraph").Trim().ToLowerInvariant();
            switch (kind)
            {
                case "heading":
                {
                    var lvl = Math.Clamp(block.Level, 1, 3);
                    body.AppendChild(new Paragraph(
                        new ParagraphProperties(new ParagraphStyleId { Val = $"Heading{lvl}" }),
                        new W.Run(new W.Text(block.Text ?? string.Empty) { Space = SpaceProcessingModeValues.Preserve })));
                    break;
                }

                case "paragraph":
                {
                    body.AppendChild(new Paragraph(
                        new ParagraphProperties(new ParagraphStyleId { Val = "Normal" }),
                        new W.Run(new W.Text(block.Text ?? string.Empty) { Space = SpaceProcessingModeValues.Preserve })));
                    break;
                }

                case "bullet_list":
                {
                    var items = block.Items is { Count: > 0 }
                        ? block.Items
                        : [!string.IsNullOrEmpty(block.Text) ? block.Text! : string.Empty];
                    var ilvl = Math.Clamp(block.Level - 1, 0, 2);
                    foreach (var item in items)
                    {
                        body.AppendChild(CreateListParagraph(item ?? string.Empty, numId: 1, ilvl));
                    }
                    break;
                }

                case "numbered_list":
                {
                    var items = block.Items is { Count: > 0 }
                        ? block.Items
                        : [!string.IsNullOrEmpty(block.Text) ? block.Text! : string.Empty];
                    var ilvl = Math.Clamp(block.Level - 1, 0, 2);
                    var numId = nextNumInstanceId++;
                    numberingPart.Numbering!.AppendChild(new W.NumberingInstance(
                        new W.AbstractNumId { Val = 2 },
                        new W.LevelOverride(new W.StartOverrideNumberingValue { Val = 1 }) { LevelIndex = ilvl })
                    { NumberID = numId });

                    foreach (var item in items)
                    {
                        body.AppendChild(CreateListParagraph(item ?? string.Empty, numId, ilvl));
                    }
                    break;
                }

                case "callout":
                {
                    var (borderHex, fillHex) = (block.CalloutStyle ?? "info").Trim().ToLowerInvariant() switch
                    {
                        "warning" => ("D97706", "FEF3C7"),
                        "success" => ("059669", "ECFDF5"),
                        "danger" => ("DC2626", "FEF2F2"),
                        _ => (theme.PrimaryHex, theme.LightTintHex)
                    };

                    var pPr = new ParagraphProperties(
                        new ParagraphBorders(
                            new TopBorder { Val = BorderValues.Single, Size = 4, Space = 6, Color = "E5E7EB" },
                            new LeftBorder { Val = BorderValues.Single, Size = 24, Space = 10, Color = borderHex },
                            new BottomBorder { Val = BorderValues.Single, Size = 4, Space = 6, Color = "E5E7EB" },
                            new RightBorder { Val = BorderValues.Single, Size = 4, Space = 6, Color = "E5E7EB" }),
                        new W.Shading { Val = ShadingPatternValues.Clear, Color = "auto", Fill = fillHex },
                        new SpacingBetweenLines { Before = "120", After = "160", Line = "276", LineRule = LineSpacingRuleValues.Auto },
                        new Indentation { Left = "240", Right = "240" });

                    var para = new Paragraph(pPr);
                    if (!string.IsNullOrWhiteSpace(block.CalloutTitle))
                    {
                        para.AppendChild(new W.Run(
                            new W.RunProperties(
                                new Bold(),
                                new W.Color { Val = borderHex }),
                            new W.Text(block.CalloutTitle) { Space = SpaceProcessingModeValues.Preserve },
                            new W.Break()));
                    }
                    para.AppendChild(new W.Run(new W.Text(block.Text ?? string.Empty) { Space = SpaceProcessingModeValues.Preserve }));
                    body.AppendChild(para);
                    break;
                }

                case "table":
                {
                    if (block.Rows is not { Count: > 0 })
                    {
                        break;
                    }
                    body.AppendChild(BuildRichDocxTable(block.Rows, usableWidthTwips, block.RepeatHeaderRow, block.ColumnWidthsPct, theme));
                    break;
                }

                case "image":
                {
                    if (string.IsNullOrWhiteSpace(block.ImagePath))
                    {
                        throw new FileNotFoundException($"Word image not found: {block.ImagePath}", block.ImagePath);
                    }
                    var safeImagePath = OfficePptxUpdater.EnsureSafeImagePath(block.ImagePath);
                    if (!File.Exists(safeImagePath))
                    {
                        throw new FileNotFoundException($"Word image not found: {block.ImagePath}", block.ImagePath);
                    }
                    body.AppendChild(BuildDocxImageParagraph(mainPart, safeImagePath, block.WidthPx, block.HeightPx, usableWidthEmu, docDrawingId++));
                    break;
                }

                case "page_break":
                {
                    body.AppendChild(new Paragraph(new W.Run(new W.Break { Type = BreakValues.Page })));
                    break;
                }

                default:
                {
                    body.AppendChild(new Paragraph(new W.Run(new W.Text(block.Text ?? string.Empty) { Space = SpaceProcessingModeValues.Preserve })));
                    break;
                }
            }
        }

        // SectionProperties (headers/footers + page size + margins) MUST be the last child of Body
        var sectPr = new SectionProperties();
        if (!string.IsNullOrWhiteSpace(config.HeaderText))
        {
            var headerPart = mainPart.AddNewPart<HeaderPart>();
            headerPart.Header = new Header(
                new Paragraph(
                    new ParagraphProperties(
                        new ParagraphBorders(new BottomBorder { Val = BorderValues.Single, Size = 4, Space = 4, Color = "D1D5DB" }),
                        new Justification { Val = JustificationValues.Right }),
                    new W.Run(
                        new W.RunProperties(
                            new W.Color { Val = "6B7280" },
                            new FontSize { Val = "18" }),
                        new W.Text(config.HeaderText) { Space = SpaceProcessingModeValues.Preserve })));
            headerPart.Header.Save();
            sectPr.AppendChild(new HeaderReference
            {
                Type = HeaderFooterValues.Default,
                Id = mainPart.GetIdOfPart(headerPart)
            });
        }

        if (config.FooterPageNumbers || !string.IsNullOrWhiteSpace(config.FooterText))
        {
            var footerPart = mainPart.AddNewPart<FooterPart>();
            var fPara = new Paragraph(
                new ParagraphProperties(
                    new ParagraphBorders(new TopBorder { Val = BorderValues.Single, Size = 4, Space = 4, Color = "D1D5DB" }),
                    new Justification { Val = JustificationValues.Center }));

            if (!string.IsNullOrWhiteSpace(config.FooterText))
            {
                fPara.AppendChild(new W.Run(
                    new W.RunProperties(new W.Color { Val = "6B7280" }, new FontSize { Val = "18" }),
                    new W.Text(config.FooterText + (config.FooterPageNumbers ? "  |  " : string.Empty)) { Space = SpaceProcessingModeValues.Preserve }));
            }

            if (config.FooterPageNumbers)
            {
                fPara.AppendChild(new SimpleField(
                    new W.Run(
                        new W.RunProperties(new W.Color { Val = "6B7280" }, new FontSize { Val = "18" }),
                        new W.Text("1")))
                { Instruction = " PAGE " });
                fPara.AppendChild(new W.Run(
                    new W.RunProperties(new W.Color { Val = "6B7280" }, new FontSize { Val = "18" }),
                    new W.Text(" / ") { Space = SpaceProcessingModeValues.Preserve }));
                fPara.AppendChild(new SimpleField(
                    new W.Run(
                        new W.RunProperties(new W.Color { Val = "6B7280" }, new FontSize { Val = "18" }),
                        new W.Text("1")))
                { Instruction = " NUMPAGES " });
            }

            footerPart.Footer = new Footer(fPara);
            footerPart.Footer.Save();
            sectPr.AppendChild(new FooterReference
            {
                Type = HeaderFooterValues.Default,
                Id = mainPart.GetIdOfPart(footerPart)
            });
        }

        sectPr.AppendChild(new PageSize { Width = pageWidthTwips, Height = pageHeightTwips });
        sectPr.AppendChild(new PageMargin
        {
            Top = marginTop,
            Right = marginRight,
            Bottom = marginBottom,
            Left = marginLeft,
            Header = 720U,
            Footer = 720U,
            Gutter = 0U
        });

        body.AppendChild(sectPr);
        numberingPart.Numbering!.Save();
        mainPart.Document.Save();
    }

    private static Paragraph CreateListParagraph(string text, int numId, int ilvl)
        => new(
            new ParagraphProperties(
                new ParagraphStyleId { Val = "ListParagraph" },
                new NumberingProperties(
                    new NumberingLevelReference { Val = ilvl },
                    new NumberingId { Val = numId }),
                new SpacingBetweenLines { Before = "40", After = "80", Line = "276", LineRule = LineSpacingRuleValues.Auto }),
            new W.Run(new W.Text(text) { Space = SpaceProcessingModeValues.Preserve }));

    private static W.Table BuildRichDocxTable(
        IReadOnlyList<IReadOnlyList<string>> rows,
        int usableWidthTwips,
        bool repeatHeaderRow,
        IReadOnlyList<double>? colWidthsPct,
        OfficeThemePalette theme)
    {
        var maxCols = Math.Max(1, rows.Max(r => r.Count));
        var colWidths = new int[maxCols];
        if (colWidthsPct is { Count: > 0 } && colWidthsPct.Count >= maxCols)
        {
            var sum = colWidthsPct.Take(maxCols).Sum();
            sum = sum > 0 ? sum : 100.0;
            for (var c = 0; c < maxCols; c++)
            {
                colWidths[c] = Math.Max(360, (int)Math.Round(usableWidthTwips * (colWidthsPct[c] / sum)));
            }
        }
        else
        {
            var evenWidth = Math.Max(360, usableWidthTwips / maxCols);
            for (var c = 0; c < maxCols; c++)
            {
                colWidths[c] = evenWidth;
            }
        }

        var tableGrid = new TableGrid();
        foreach (var w in colWidths)
        {
            tableGrid.AppendChild(new GridColumn { Width = w.ToString(CultureInfo.InvariantCulture) });
        }

        var table = new W.Table(
            new TableProperties(
                new TableWidth { Width = colWidths.Sum().ToString(CultureInfo.InvariantCulture), Type = TableWidthUnitValues.Dxa },
                new TableBorders(
                    new TopBorder { Val = BorderValues.Single, Size = 6, Color = theme.PrimaryHex },
                    new LeftBorder { Val = BorderValues.None },
                    new BottomBorder { Val = BorderValues.Single, Size = 6, Color = theme.PrimaryHex },
                    new RightBorder { Val = BorderValues.None },
                    new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4, Color = "E5E7EB" },
                    new InsideVerticalBorder { Val = BorderValues.Single, Size = 4, Color = "E5E7EB" }),
                new TableLayout { Type = TableLayoutValues.Fixed },
                new TableCellMarginDefault(
                    new TopMargin { Width = "100", Type = TableWidthUnitValues.Dxa },
                    new LeftMargin { Width = "140", Type = TableWidthUnitValues.Dxa },
                    new BottomMargin { Width = "100", Type = TableWidthUnitValues.Dxa },
                    new RightMargin { Width = "140", Type = TableWidthUnitValues.Dxa })),
            tableGrid);

        for (var r = 0; r < rows.Count; r++)
        {
            var rowData = rows[r];
            var isHeader = r == 0;
            var isStripe = !isHeader && (r % 2 == 0);
            var tr = new W.TableRow();
            if (isHeader && repeatHeaderRow)
            {
                tr.AppendChild(new TableRowProperties(new TableHeader()));
            }

            for (var c = 0; c < maxCols; c++)
            {
                var cellText = c < rowData.Count ? (rowData[c] ?? string.Empty) : string.Empty;
                var tcPr = new TableCellProperties(
                    new TableCellWidth { Width = colWidths[c].ToString(CultureInfo.InvariantCulture), Type = TableWidthUnitValues.Dxa });

                if (isHeader)
                {
                    tcPr.AppendChild(new W.Shading { Val = ShadingPatternValues.Clear, Color = "auto", Fill = theme.PrimaryHex });
                }
                else if (isStripe)
                {
                    tcPr.AppendChild(new W.Shading { Val = ShadingPatternValues.Clear, Color = "auto", Fill = theme.LightTintHex });
                }

                var run = new W.Run();
                if (isHeader)
                {
                    run.AppendChild(new W.RunProperties(new Bold(), new W.Color { Val = "FFFFFF" }));
                }
                run.AppendChild(new W.Text(cellText) { Space = SpaceProcessingModeValues.Preserve });

                tr.AppendChild(new W.TableCell(
                    tcPr,
                    new Paragraph(
                        new ParagraphProperties(new SpacingBetweenLines { Before = "20", After = "20" }),
                        run)));
            }
            table.AppendChild(tr);
        }

        return table;
    }

    private static Paragraph BuildDocxImageParagraph(
        MainDocumentPart mainPart,
        string imagePath,
        int? widthPx,
        int? heightPx,
        long maxWidthEmu,
        uint docDrawingId)
    {
        var partType = OfficePptxUpdater.GetImagePartType(imagePath);
        var imagePart = mainPart.AddImagePart(partType);
        using (var fs = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            imagePart.FeedData(fs);
        }

        var (wPx, hPx) = GetImageDimensionsPx(imagePath, widthPx, heightPx);
        var cx = (long)wPx * 9525L;
        var cy = (long)hPx * 9525L;
        if (cx > maxWidthEmu)
        {
            var scale = (double)maxWidthEmu / cx;
            cx = maxWidthEmu;
            cy = Math.Max(9525L, (long)Math.Round(cy * scale));
        }

        var relId = mainPart.GetIdOfPart(imagePart);
        var fileName = Path.GetFileName(imagePath);

        var drawing = new Drawing(
            new DW.Inline(
                new DW.Extent { Cx = cx, Cy = cy },
                new DW.EffectExtent { LeftEdge = 0L, TopEdge = 0L, RightEdge = 0L, BottomEdge = 0L },
                new DW.DocProperties { Id = docDrawingId, Name = fileName },
                new DW.NonVisualGraphicFrameDrawingProperties(
                    new A.GraphicFrameLocks { NoChangeAspect = true }),
                new A.Graphic(
                    new A.GraphicData(
                        new PIC.Picture(
                            new PIC.NonVisualPictureProperties(
                                new PIC.NonVisualDrawingProperties { Id = docDrawingId, Name = fileName },
                                new PIC.NonVisualPictureDrawingProperties()),
                            new PIC.BlipFill(
                                new A.Blip { Embed = relId },
                                new A.Stretch(new A.FillRectangle())),
                            new PIC.ShapeProperties(
                                new A.Transform2D(
                                    new A.Offset { X = 0L, Y = 0L },
                                    new A.Extents { Cx = cx, Cy = cy }),
                                new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle })))
                    { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" }))
            {
                DistanceFromTop = 0U,
                DistanceFromBottom = 0U,
                DistanceFromLeft = 0U,
                DistanceFromRight = 0U
            });

        return new Paragraph(
            new ParagraphProperties(new Justification { Val = JustificationValues.Center }),
            new W.Run(drawing));
    }

    private static (int WidthPx, int HeightPx) GetImageDimensionsPx(string imagePath, int? reqW, int? reqH)
    {
        if (reqW is > 0 && reqH is > 0)
        {
            return (reqW.Value, reqH.Value);
        }

        try
        {
            var bytes = File.ReadAllBytes(imagePath);
            // PNG signature + IHDR
            if (bytes.Length >= 24 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            {
                var w = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
                var h = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
                if (w > 0 && h > 0)
                {
                    return ApplyRequestedAspect(w, h, reqW, reqH);
                }
            }
        }
        catch
        {
            // Fallback below
        }

        return (reqW is > 0 ? reqW.Value : 480, reqH is > 0 ? reqH.Value : 300);
    }

    private static (int WidthPx, int HeightPx) ApplyRequestedAspect(int origW, int origH, int? reqW, int? reqH)
    {
        if (reqW is > 0 && reqH is > 0) return (reqW.Value, reqH.Value);
        if (reqW is > 0) return (reqW.Value, Math.Max(1, (int)Math.Round(origH * (double)reqW.Value / origW)));
        if (reqH is > 0) return (Math.Max(1, (int)Math.Round(origW * (double)reqH.Value / origH)), reqH.Value);
        return (origW, origH);
    }

    private static NumberingDefinitionsPart EnsureDocxNumberingPart(MainDocumentPart mainPart)
    {
        var part = mainPart.NumberingDefinitionsPart ?? mainPart.AddNewPart<NumberingDefinitionsPart>();

        var bulletAbstract = new AbstractNum(
            new MultiLevelType { Val = MultiLevelValues.HybridMultilevel })
        { AbstractNumberId = 1 };
        for (var lvl = 0; lvl <= 2; lvl++)
        {
            var left = (720 + (lvl * 360)).ToString(CultureInfo.InvariantCulture);
            var bulletChar = lvl switch { 0 => "•", 1 => "◦", _ => "▪" };
            bulletAbstract.AppendChild(new Level(
                new StartNumberingValue { Val = 1 },
                new NumberingFormat { Val = NumberFormatValues.Bullet },
                new LevelText { Val = bulletChar },
                new LevelJustification { Val = LevelJustificationValues.Left },
                new PreviousParagraphProperties(new Indentation { Left = left, Hanging = "360" }),
                new NumberingSymbolRunProperties(
                    new RunFonts { Ascii = "Calibri", HighAnsi = "Calibri", EastAsia = "Microsoft YaHei" }))
            { LevelIndex = lvl });
        }

        var decimalAbstract = new AbstractNum(
            new MultiLevelType { Val = MultiLevelValues.HybridMultilevel })
        { AbstractNumberId = 2 };
        for (var lvl = 0; lvl <= 2; lvl++)
        {
            var left = (720 + (lvl * 360)).ToString(CultureInfo.InvariantCulture);
            decimalAbstract.AppendChild(new Level(
                new StartNumberingValue { Val = 1 },
                new NumberingFormat { Val = NumberFormatValues.Decimal },
                new LevelText { Val = $"%{lvl + 1}." },
                new LevelJustification { Val = LevelJustificationValues.Left },
                new PreviousParagraphProperties(new Indentation { Left = left, Hanging = "360" }))
            { LevelIndex = lvl });
        }

        part.Numbering = new Numbering(
            bulletAbstract,
            decimalAbstract,
            new NumberingInstance(new AbstractNumId { Val = 1 }) { NumberID = 1 });
        part.Numbering.Save();
        return part;
    }

    private static void EnsureDocxStyleDefinitionsPart(MainDocumentPart mainPart, OfficeThemePalette? theme = null)
    {
        var palette = theme ?? ResolveTheme("corporate_blue");
        var stylesPart = mainPart.StyleDefinitionsPart ?? mainPart.AddNewPart<StyleDefinitionsPart>();
        var styles = new Styles(
            new DocDefaults(
                new RunPropertiesDefault(
                    new RunPropertiesBaseStyle(
                        new RunFonts { Ascii = "Calibri", HighAnsi = "Calibri", EastAsia = "Microsoft YaHei", ComplexScript = "Calibri" },
                        new FontSize { Val = "22" },
                        new FontSizeComplexScript { Val = "22" })),
                new ParagraphPropertiesDefault(
                    new ParagraphPropertiesBaseStyle(
                        new SpacingBetweenLines { After = "160", Line = "276", LineRule = LineSpacingRuleValues.Auto }))),
            new Style(
                new StyleName { Val = "Normal" },
                new PrimaryStyle(),
                new StyleRunProperties(
                    new RunFonts { Ascii = "Calibri", HighAnsi = "Calibri", EastAsia = "Microsoft YaHei", ComplexScript = "Calibri" }))
            {
                Type = StyleValues.Paragraph,
                StyleId = "Normal",
                Default = true
            },
            new Style(
                new StyleName { Val = "List Paragraph" },
                new BasedOn { Val = "Normal" },
                new PrimaryStyle(),
                new StyleParagraphProperties(
                    new Indentation { Left = "720" },
                    new ContextualSpacing()))
            {
                Type = StyleValues.Paragraph,
                StyleId = "ListParagraph"
            },
            CreateHeadingStyle("Heading1", "heading 1", 0, "40", palette.DarkHex, "240", "120"),
            CreateHeadingStyle("Heading2", "heading 2", 1, "32", palette.PrimaryHex, "200", "100"),
            CreateHeadingStyle("Heading3", "heading 3", 2, "27", "374151", "160", "80"));

        stylesPart.Styles = styles;
        stylesPart.Styles.Save();
    }

    private static Style CreateHeadingStyle(
        string styleId,
        string styleName,
        int outlineLevel,
        string halfPointSize,
        string hexColor,
        string spaceBefore,
        string spaceAfter)
    {
        return new Style(
            new StyleName { Val = styleName },
            new BasedOn { Val = "Normal" },
            new NextParagraphStyle { Val = "Normal" },
            new PrimaryStyle(),
            new StyleParagraphProperties(
                new KeepNext(),
                new KeepLines(),
                new SpacingBetweenLines { Before = spaceBefore, After = spaceAfter },
                new OutlineLevel { Val = outlineLevel }),
            new StyleRunProperties(
                new RunFonts { Ascii = "Calibri", HighAnsi = "Calibri", EastAsia = "Microsoft YaHei", ComplexScript = "Calibri" },
                new Bold(),
                new BoldComplexScript(),
                new W.Color { Val = hexColor },
                new FontSize { Val = halfPointSize },
                new FontSizeComplexScript { Val = halfPointSize }))
        {
            Type = StyleValues.Paragraph,
            StyleId = styleId
        };
    }

    // =========================================================================
    // 4. OFFICE WRITE - POWERPOINT (Legacy + Commercial 7-Layout Elastic Flow)
    // =========================================================================

    public void WritePptx(string fullPath, IReadOnlyList<PptxSlideSpec> slides)
    {
        if (slides is null || slides.Count == 0)
        {
            throw new ArgumentException("At least one slide is required.", nameof(slides));
        }

        EnsureParentDirectory(fullPath);

        using var doc = PresentationDocument.Create(fullPath, PresentationDocumentType.Presentation);
        var presPart = doc.AddPresentationPart();
        presPart.Presentation = new P.Presentation();

        var palette = ResolveTheme("corporate_blue");
        var layoutPart = InitializePresentationMasterAndTheme(presPart, palette);

        uint slideId = 256U;
        foreach (var spec in slides)
        {
            var slidePart = presPart.AddNewPart<SlidePart>();
            slidePart.AddPart(layoutPart);

            var shapeTree = CreateBaseShapeTree();
            uint shapeId = 2U;
            var contentWidth = SlideWidthEmu - (2 * SlideMarginXEmu);
            var curY = SlideMarginTopEmu;

            shapeTree.AppendChild(CreatePptxTextShape(
                shapeId++,
                "Title",
                [spec.Title ?? string.Empty],
                SlideMarginXEmu,
                curY,
                contentWidth,
                760000L,
                2800,
                bold: true,
                textColorHex: palette.DarkHex));
            curY += 760000L + 180000L;

            var remainingH = SlideHeightEmu - SlideMarginBottomEmu - curY;
            if (spec.Bullets is { Count: > 0 } && spec.TableRows is { Count: > 0 })
            {
                var bulletH = Math.Min(remainingH / 2 - 90000L, EstimateTextBoxHeightEmu(spec.Bullets, contentWidth, 1800) + 180000L);
                bulletH = Math.Max(900000L, bulletH);
                shapeTree.AppendChild(CreatePptxTextShape(shapeId++, "Body", spec.Bullets, SlideMarginXEmu, curY, contentWidth, bulletH, 1800, autoFit: true, bullets: true));
                curY += bulletH + 160000L;
                var tableH = Math.Max(600000L, SlideHeightEmu - SlideMarginBottomEmu - curY);
                shapeTree.AppendChild(CreatePptxTableFrame(shapeId++, spec.TableRows, SlideMarginXEmu, curY, contentWidth, tableH, palette));
            }
            else if (spec.Bullets is { Count: > 0 })
            {
                shapeTree.AppendChild(CreatePptxTextShape(shapeId++, "Body", spec.Bullets, SlideMarginXEmu, curY, contentWidth, remainingH, 1800, autoFit: true, bullets: true));
            }
            else if (spec.TableRows is { Count: > 0 })
            {
                shapeTree.AppendChild(CreatePptxTableFrame(shapeId++, spec.TableRows, SlideMarginXEmu, curY, contentWidth, remainingH, palette));
            }

            slidePart.Slide = new Slide(new CommonSlideData(shapeTree));
            slidePart.Slide.Save();

            presPart.Presentation.SlideIdList!.AppendChild(new SlideId
            {
                Id = slideId++,
                RelationshipId = presPart.GetIdOfPart(slidePart)
            });
        }

        presPart.Presentation.Save();
    }

    public void WritePptxAdvanced(string fullPath, PptxPresentationSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (spec.Slides is null || spec.Slides.Count == 0)
        {
            throw new ArgumentException("At least one slide is required.", nameof(spec));
        }

        EnsureParentDirectory(fullPath);

        using var doc = PresentationDocument.Create(fullPath, PresentationDocumentType.Presentation);
        var presPart = doc.AddPresentationPart();
        presPart.Presentation = new P.Presentation();

        var deckPalette = ResolveTheme(spec.ThemeName);
        var layoutPart = InitializePresentationMasterAndTheme(presPart, deckPalette);

        uint slideId = 256U;
        foreach (var slideSpec in spec.Slides)
        {
            var palette = string.IsNullOrWhiteSpace(slideSpec.ThemeName)
                ? deckPalette
                : ResolveTheme(slideSpec.ThemeName);

            var slidePart = presPart.AddNewPart<SlidePart>();
            slidePart.AddPart(layoutPart);

            var shapeTree = BuildRichSlideShapeTree(slidePart, slideSpec, palette);
            slidePart.Slide = new Slide(new CommonSlideData(shapeTree));
            slidePart.Slide.Save();

            if (!string.IsNullOrWhiteSpace(slideSpec.Notes))
            {
                OfficePptxUpdater.SetSlideNotes(presPart, slidePart, slideSpec.Notes);
            }

            presPart.Presentation.SlideIdList!.AppendChild(new SlideId
            {
                Id = slideId++,
                RelationshipId = presPart.GetIdOfPart(slidePart)
            });
        }

        presPart.Presentation.Save();
    }

    private static ShapeTree BuildRichSlideShapeTree(SlidePart slidePart, PptxRichSlideSpec spec, OfficeThemePalette palette)
    {
        var tree = CreateBaseShapeTree();
        uint nextId = 2U;
        var layout = (spec.Layout ?? "title_bullets").Trim().ToLowerInvariant();
        var contentW = SlideWidthEmu - (2 * SlideMarginXEmu);
        var maxBottomY = SlideHeightEmu - SlideMarginBottomEmu;

        switch (layout)
        {
            case "cover":
            {
                // Full-bleed dark theme background + left accent stripe + centered/stacked title & subtitle
                tree.AppendChild(CreateFilledRectShape(nextId++, "CoverBackground", 0L, 0L, SlideWidthEmu, SlideHeightEmu, palette.DarkHex));
                tree.AppendChild(CreateFilledRectShape(nextId++, "AccentStripe", 0L, 0L, 228600L, SlideHeightEmu, palette.AccentHex));

                var titleText = spec.Title ?? string.Empty;
                var titleH = Math.Clamp(EstimateTextBoxHeightEmu([titleText], contentW, 4200) + 220000L, 900000L, 2600000L);
                var titleY = 2000000L;
                tree.AppendChild(CreatePptxTextShape(
                    nextId++,
                    "Title",
                    [titleText],
                    SlideMarginXEmu,
                    titleY,
                    contentW,
                    titleH,
                    4200,
                    bold: true,
                    textColorHex: "FFFFFF",
                    autoFit: true));

                if (!string.IsNullOrWhiteSpace(spec.Subtitle))
                {
                    var subY = titleY + titleH + 220000L;
                    var subH = Math.Min(1200000L, maxBottomY - subY);
                    tree.AppendChild(CreatePptxTextShape(
                        nextId++,
                        "Subtitle",
                        [spec.Subtitle],
                        SlideMarginXEmu,
                        subY,
                        contentW,
                        subH,
                        2000,
                        textColorHex: palette.LightTintHex,
                        autoFit: true));
                }
                break;
            }

            case "section":
            {
                tree.AppendChild(CreateFilledRectShape(nextId++, "SectionBackground", 0L, 0L, SlideWidthEmu, SlideHeightEmu, palette.LightTintHex));
                tree.AppendChild(CreateFilledRectShape(nextId++, "SectionBar", SlideMarginXEmu, 2100000L, 120000L, 2400000L, palette.PrimaryHex));

                var textX = SlideMarginXEmu + 280000L;
                var textW = contentW - 280000L;
                var titleText = spec.Title ?? string.Empty;
                var titleH = Math.Clamp(EstimateTextBoxHeightEmu([titleText], textW, 3600) + 180000L, 850000L, 2100000L);
                var titleY = 2150000L;

                tree.AppendChild(CreatePptxTextShape(
                    nextId++,
                    "SectionTitle",
                    [titleText],
                    textX,
                    titleY,
                    textW,
                    titleH,
                    3600,
                    bold: true,
                    textColorHex: palette.DarkHex,
                    autoFit: true));

                if (!string.IsNullOrWhiteSpace(spec.Subtitle))
                {
                    var subY = titleY + titleH + 180000L;
                    var subH = Math.Min(1200000L, maxBottomY - subY);
                    tree.AppendChild(CreatePptxTextShape(
                        nextId++,
                        "SectionSubtitle",
                        [spec.Subtitle],
                        textX,
                        subY,
                        textW,
                        subH,
                        1800,
                        textColorHex: "4B5563",
                        autoFit: true));
                }
                break;
            }

            case "two_column":
            {
                var contentTopY = AppendSlideHeader(tree, ref nextId, spec.Title, spec.Subtitle, contentW, palette);
                var availH = Math.Max(1200000L, maxBottomY - contentTopY);
                const long colGap = 365760L;
                var colW = (contentW - colGap) / 2;

                tree.AppendChild(CreatePptxCardTextShape(
                    nextId++,
                    "LeftColumn",
                    spec.LeftTitle,
                    spec.LeftColumn ?? spec.Bullets ?? [],
                    SlideMarginXEmu,
                    contentTopY,
                    colW,
                    availH,
                    palette));

                tree.AppendChild(CreatePptxCardTextShape(
                    nextId++,
                    "RightColumn",
                    spec.RightTitle,
                    spec.RightColumn ?? [],
                    SlideMarginXEmu + colW + colGap,
                    contentTopY,
                    colW,
                    availH,
                    palette));
                break;
            }

            case "kpi_cards":
            {
                var contentTopY = AppendSlideHeader(tree, ref nextId, spec.Title, spec.Subtitle, contentW, palette);
                var cards = spec.KpiCards is { Count: > 0 } ? spec.KpiCards : [];
                if (cards.Count > 0)
                {
                    var availH = Math.Max(1400000L, maxBottomY - contentTopY);
                    var rowsCount = cards.Count > 4 ? 2 : 1;
                    var colsPerRow = (int)Math.Ceiling((double)cards.Count / rowsCount);
                    const long gapX = 274320L;
                    const long gapY = 274320L;
                    var cardW = (contentW - (gapX * (colsPerRow - 1))) / colsPerRow;
                    var cardH = Math.Min(2600000L, (availH - (gapY * (rowsCount - 1))) / rowsCount);

                    for (var i = 0; i < cards.Count; i++)
                    {
                        var r = i / colsPerRow;
                        var c = i % colsPerRow;
                        var x = SlideMarginXEmu + (c * (cardW + gapX));
                        var y = contentTopY + (r * (cardH + gapY));
                        tree.AppendChild(CreateKpiCardShape(nextId++, $"KpiCard_{i + 1}", cards[i], x, y, cardW, cardH, palette));
                    }
                }
                break;
            }

            case "table_slide":
            {
                var contentTopY = AppendSlideHeader(tree, ref nextId, spec.Title, spec.Subtitle, contentW, palette);
                var availH = Math.Max(1000000L, maxBottomY - contentTopY);
                var tableRows = spec.TableRows is { Count: > 0 }
                    ? spec.TableRows
                    : [["Item", "Value"], ["-", "-"]];
                tree.AppendChild(CreatePptxTableFrame(nextId++, tableRows, SlideMarginXEmu, contentTopY, contentW, availH, palette));
                break;
            }

            case "image_text":
            {
                var contentTopY = AppendSlideHeader(tree, ref nextId, spec.Title, spec.Subtitle, contentW, palette);
                var availH = Math.Max(1200000L, maxBottomY - contentTopY);
                const long colGap = 365760L;
                var colW = (contentW - colGap) / 2;

                if (!string.IsNullOrWhiteSpace(spec.ImagePath))
                {
                    var safeImagePath = OfficePptxUpdater.EnsureSafeImagePath(spec.ImagePath);
                    if (File.Exists(safeImagePath))
                    {
                        tree.AppendChild(CreatePptxPicture(slidePart, nextId++, "SlideImage", safeImagePath, SlideMarginXEmu, contentTopY, colW, availH));
                    }
                    else
                    {
                        tree.AppendChild(CreatePptxCardTextShape(
                            nextId++,
                            "ImagePlaceholder",
                            "Visual",
                            [Path.GetFileName(spec.ImagePath)],
                            SlideMarginXEmu,
                            contentTopY,
                            colW,
                            availH,
                            palette));
                    }
                }
                else
                {
                    tree.AppendChild(CreatePptxCardTextShape(
                        nextId++,
                        "ImagePlaceholder",
                        "Visual",
                        ["Image Area"],
                        SlideMarginXEmu,
                        contentTopY,
                        colW,
                        availH,
                        palette));
                }

                var rightBullets = spec.Bullets ?? spec.RightColumn ?? [];
                tree.AppendChild(CreatePptxTextShape(
                    nextId++,
                    "Body",
                    rightBullets,
                    SlideMarginXEmu + colW + colGap,
                    contentTopY,
                    colW,
                    availH,
                    1800,
                    autoFit: true,
                    bullets: true,
                    textColorHex: "1F2937"));
                break;
            }

            default: // "title_bullets"
            {
                var contentTopY = AppendSlideHeader(tree, ref nextId, spec.Title, spec.Subtitle, contentW, palette);
                var availH = Math.Max(1000000L, maxBottomY - contentTopY);
                var lines = spec.Bullets is { Count: > 0 }
                    ? spec.Bullets
                    : (!string.IsNullOrWhiteSpace(spec.Subtitle) ? Array.Empty<string>() : [spec.Title ?? string.Empty]);

                if (lines.Count > 0)
                {
                    tree.AppendChild(CreatePptxTextShape(
                        nextId++,
                        "Body",
                        lines,
                        SlideMarginXEmu,
                        contentTopY,
                        contentW,
                        availH,
                        1800,
                        autoFit: true,
                        bullets: true,
                        textColorHex: "1F2937"));
                }
                break;
            }
        }

        return tree;
    }

    private static List<string> BuildColumnLines(string? title, IReadOnlyList<string>? bullets)
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(title))
        {
            list.Add(title);
        }
        if (bullets is not null)
        {
            list.AddRange(bullets);
        }
        return list;
    }

    private static long AppendSlideHeader(
        ShapeTree tree,
        ref uint nextId,
        string? title,
        string? subtitle,
        long contentW,
        OfficeThemePalette palette)
    {
        var curY = SlideMarginTopEmu;
        var titleStr = title ?? string.Empty;
        var titleH = Math.Clamp(EstimateTextBoxHeightEmu([titleStr], contentW, 2800) + 120000L, 580000L, 1250000L);

        tree.AppendChild(CreatePptxTextShape(
            nextId++,
            "Title",
            [titleStr],
            SlideMarginXEmu,
            curY,
            contentW,
            titleH,
            2800,
            bold: true,
            textColorHex: palette.DarkHex,
            autoFit: true));
        curY += titleH + 60000L;

        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var subH = Math.Clamp(EstimateTextBoxHeightEmu([subtitle], contentW, 1500) + 60000L, 340000L, 680000L);
            tree.AppendChild(CreatePptxTextShape(
                nextId++,
                "Subtitle",
                [subtitle],
                SlideMarginXEmu,
                curY,
                contentW,
                subH,
                1500,
                textColorHex: "6B7280",
                autoFit: true));
            curY += subH + 60000L;
        }

        // Thin horizontal accent rule (height 25400 EMU = 2 pt)
        tree.AppendChild(CreateFilledRectShape(nextId++, "HeaderDivider", SlideMarginXEmu, curY, contentW, 25400L, palette.PrimaryHex));
        curY += 25400L + 160000L;

        return curY;
    }

    private static long EstimateTextBoxHeightEmu(IReadOnlyList<string> lines, long boxWidthEmu, int fontSizeHundredthsPt)
    {
        var fontPt = fontSizeHundredthsPt / 100.0;
        var boxWidthPt = Math.Max(72.0, boxWidthEmu / 12700.0 - 16.0);
        var totalLines = 0;

        foreach (var line in lines)
        {
            if (string.IsNullOrEmpty(line))
            {
                totalLines += 1;
                continue;
            }

            var lineWidthPt = 0.0;
            var wrapped = 1;
            foreach (var ch in line)
            {
                var charW = ch > 127 ? fontPt : fontPt * 0.56;
                if (lineWidthPt + charW > boxWidthPt)
                {
                    wrapped++;
                    lineWidthPt = charW;
                }
                else
                {
                    lineWidthPt += charW;
                }
            }
            totalLines += wrapped;
        }

        var lineHeightPt = fontPt * 1.32;
        return (long)Math.Ceiling((totalLines * lineHeightPt + lines.Count * 6.0) * 12700.0);
    }

    private static SlideLayoutPart InitializePresentationMasterAndTheme(PresentationPart presPart, OfficeThemePalette palette)
    {
        var masterPart = presPart.AddNewPart<SlideMasterPart>();
        var themePart = masterPart.AddNewPart<ThemePart>();
        themePart.Theme = BuildOfficeTheme(palette);
        themePart.Theme.Save();

        masterPart.SlideMaster = new SlideMaster(
            new CommonSlideData(CreateBaseShapeTree()),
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
        layoutPart.SlideLayout = new SlideLayout(new CommonSlideData(CreateBaseShapeTree()));
        layoutPart.AddPart(masterPart);
        layoutPart.SlideLayout.Save();
        masterPart.SlideMaster.Save();

        presPart.Presentation!.SlideMasterIdList = new SlideMasterIdList(
            new SlideMasterId { Id = 2147483648U, RelationshipId = presPart.GetIdOfPart(masterPart) });
        presPart.Presentation.SlideIdList = new SlideIdList();
        presPart.Presentation.SlideSize = new SlideSize { Cx = (int)SlideWidthEmu, Cy = (int)SlideHeightEmu, Type = SlideSizeValues.Screen16x9 };
        presPart.Presentation.NotesSize = new NotesSize { Cx = (int)SlideHeightEmu, Cy = (int)SlideWidthEmu };
        return layoutPart;
    }

    private static A.Theme BuildOfficeTheme(OfficeThemePalette palette)
    {
        return new A.Theme(
            new A.ThemeElements(
                new A.ColorScheme(
                    new A.Dark1Color(new A.RgbColorModelHex { Val = "111827" }),
                    new A.Light1Color(new A.RgbColorModelHex { Val = "FFFFFF" }),
                    new A.Dark2Color(new A.RgbColorModelHex { Val = palette.DarkHex }),
                    new A.Light2Color(new A.RgbColorModelHex { Val = palette.LightTintHex }),
                    new A.Accent1Color(new A.RgbColorModelHex { Val = palette.PrimaryHex }),
                    new A.Accent2Color(new A.RgbColorModelHex { Val = palette.AccentHex }),
                    new A.Accent3Color(new A.RgbColorModelHex { Val = "10B981" }),
                    new A.Accent4Color(new A.RgbColorModelHex { Val = "F59E0B" }),
                    new A.Accent5Color(new A.RgbColorModelHex { Val = "6366F1" }),
                    new A.Accent6Color(new A.RgbColorModelHex { Val = "EC4899" }),
                    new A.Hyperlink(new A.RgbColorModelHex { Val = palette.PrimaryHex }),
                    new A.FollowedHyperlinkColor(new A.RgbColorModelHex { Val = "6B7280" }))
                { Name = palette.Name },
                new A.FontScheme(
                    new A.MajorFont(
                        new A.LatinFont { Typeface = "Calibri" },
                        new A.EastAsianFont { Typeface = "Microsoft YaHei" },
                        new A.ComplexScriptFont { Typeface = "Calibri" }),
                    new A.MinorFont(
                        new A.LatinFont { Typeface = "Calibri" },
                        new A.EastAsianFont { Typeface = "Microsoft YaHei" },
                        new A.ComplexScriptFont { Typeface = "Calibri" }))
                { Name = "WorkFunny Office" },
                new A.FormatScheme(
                    new A.FillStyleList(
                        new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.PhColor }),
                        new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.Accent1 }),
                        new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.Accent2 })),
                    new A.LineStyleList(
                        new A.Outline(new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.PhColor })) { Width = 12700 },
                        new A.Outline(new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.PhColor })) { Width = 25400 },
                        new A.Outline(new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.PhColor })) { Width = 38100 }),
                    new A.EffectStyleList(
                        new A.EffectStyle(new A.EffectList()),
                        new A.EffectStyle(new A.EffectList()),
                        new A.EffectStyle(new A.EffectList())),
                    new A.BackgroundFillStyleList(
                        new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.PhColor }),
                        new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.Light1 }),
                        new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.Light2 })))
                { Name = "WorkFunny Format" }))
        { Name = palette.Name };
    }

    private static ShapeTree CreateBaseShapeTree()
        => new(
            new P.NonVisualGroupShapeProperties(
                new P.NonVisualDrawingProperties { Id = 1U, Name = "" },
                new P.NonVisualGroupShapeDrawingProperties(),
                new ApplicationNonVisualDrawingProperties()),
            new GroupShapeProperties(new A.TransformGroup()));

    private static P.Shape CreateFilledRectShape(uint id, string name, long x, long y, long cx, long cy, string fillHex)
        => new(
            new P.NonVisualShapeProperties(
                new P.NonVisualDrawingProperties { Id = id, Name = name },
                new P.NonVisualShapeDrawingProperties(new A.ShapeLocks { NoGrouping = true }),
                new ApplicationNonVisualDrawingProperties()),
            new P.ShapeProperties(
                new A.Transform2D(new A.Offset { X = x, Y = y }, new A.Extents { Cx = cx, Cy = cy }),
                new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle },
                new A.SolidFill(new A.RgbColorModelHex { Val = fillHex }),
                new A.Outline(new A.NoFill())));

    private static P.Shape CreatePptxTextShape(
        uint id,
        string name,
        IReadOnlyList<string> lines,
        long x,
        long y,
        long cx,
        long cy,
        int fontSize,
        bool bold = false,
        string textColorHex = "111827",
        bool autoFit = false,
        bool bullets = false)
    {
        var bodyPr = autoFit
            ? new A.BodyProperties(new A.NormalAutoFit()) { Wrap = A.TextWrappingValues.Square }
            : new A.BodyProperties() { Wrap = A.TextWrappingValues.Square };
        var textBody = new P.TextBody(bodyPr, new A.ListStyle());

        if (lines.Count == 0)
        {
            textBody.AppendChild(new A.Paragraph(new A.EndParagraphRunProperties { Language = "zh-CN" }));
        }
        else
        {
            foreach (var line in lines)
        {
            var para = new A.Paragraph();
            if (bullets)
            {
                para.AppendChild(new A.ParagraphProperties(
                    new A.SpaceAfter(new A.SpacingPoints { Val = 600 }),
                    new A.CharacterBullet { Char = "•" })
                {
                    LeftMargin = 285750,
                    Indent = -285750
                });
            }

            var rPr = new A.RunProperties(
                new A.SolidFill(new A.RgbColorModelHex { Val = textColorHex }),
                new A.LatinFont { Typeface = "Calibri" },
                new A.EastAsianFont { Typeface = "Microsoft YaHei" })
            {
                Language = "zh-CN",
                FontSize = fontSize,
                Bold = bold
            };

            para.AppendChild(new A.Run(rPr, new A.Text(line ?? string.Empty)));
            textBody.AppendChild(para);
            }
        }

        return new P.Shape(
            new P.NonVisualShapeProperties(
                new P.NonVisualDrawingProperties { Id = id, Name = name },
                new P.NonVisualShapeDrawingProperties(new A.ShapeLocks { NoGrouping = true }),
                new ApplicationNonVisualDrawingProperties()),
            new P.ShapeProperties(
                new A.Transform2D(new A.Offset { X = x, Y = y }, new A.Extents { Cx = cx, Cy = cy }),
                new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle },
                new A.NoFill()),
            textBody);
    }

    private static P.Shape CreatePptxCardTextShape(
        uint id,
        string name,
        string? header,
        IReadOnlyList<string> lines,
        long x,
        long y,
        long cx,
        long cy,
        OfficeThemePalette palette)
    {
        var bodyPr = new A.BodyProperties(new A.NormalAutoFit())
        {
            Wrap = A.TextWrappingValues.Square,
            LeftInset = 182880,
            RightInset = 182880,
            TopInset = 182880,
            BottomInset = 182880,
            Anchor = A.TextAnchoringTypeValues.Top
        };
        var textBody = new P.TextBody(bodyPr, new A.ListStyle());

        if (!string.IsNullOrWhiteSpace(header))
        {
            textBody.AppendChild(new A.Paragraph(
                new A.ParagraphProperties(new A.SpaceAfter(new A.SpacingPoints { Val = 800 })),
                new A.Run(
                    new A.RunProperties(
                        new A.SolidFill(new A.RgbColorModelHex { Val = palette.DarkHex }),
                        new A.LatinFont { Typeface = "Calibri" },
                        new A.EastAsianFont { Typeface = "Microsoft YaHei" })
                    { Language = "zh-CN", FontSize = 1800, Bold = true },
                    new A.Text(header))));
        }

        var items = lines.Count > 0 ? lines : [string.Empty];
        foreach (var line in items)
        {
            textBody.AppendChild(new A.Paragraph(
                new A.ParagraphProperties(
                    new A.SpaceAfter(new A.SpacingPoints { Val = 500 }),
                    new A.CharacterBullet { Char = "•" })
                { LeftMargin = 228600, Indent = -228600 },
                new A.Run(
                    new A.RunProperties(
                        new A.SolidFill(new A.RgbColorModelHex { Val = "1F2937" }),
                        new A.LatinFont { Typeface = "Calibri" },
                        new A.EastAsianFont { Typeface = "Microsoft YaHei" })
                    { Language = "zh-CN", FontSize = 1500 },
                    new A.Text(line ?? string.Empty))));
        }

        return new P.Shape(
            new P.NonVisualShapeProperties(
                new P.NonVisualDrawingProperties { Id = id, Name = name },
                new P.NonVisualShapeDrawingProperties(new A.ShapeLocks { NoGrouping = true }),
                new ApplicationNonVisualDrawingProperties()),
            new P.ShapeProperties(
                new A.Transform2D(new A.Offset { X = x, Y = y }, new A.Extents { Cx = cx, Cy = cy }),
                new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.RoundRectangle },
                new A.SolidFill(new A.RgbColorModelHex { Val = palette.LightTintHex }),
                new A.Outline(new A.SolidFill(new A.RgbColorModelHex { Val = palette.SoftTintHex })) { Width = 12700 }),
            textBody);
    }

    private static P.Shape CreateKpiCardShape(
        uint id,
        string name,
        PptxKpiCardSpec card,
        long x,
        long y,
        long cx,
        long cy,
        OfficeThemePalette palette)
    {
        var bodyPr = new A.BodyProperties(new A.NormalAutoFit())
        {
            Wrap = A.TextWrappingValues.Square,
            LeftInset = 182880,
            RightInset = 182880,
            TopInset = 182880,
            BottomInset = 182880,
            Anchor = A.TextAnchoringTypeValues.Center
        };
        var textBody = new P.TextBody(bodyPr, new A.ListStyle());

        textBody.AppendChild(new A.Paragraph(
            new A.ParagraphProperties(new A.SpaceAfter(new A.SpacingPoints { Val = 600 })) { Alignment = A.TextAlignmentTypeValues.Center },
            new A.Run(
                new A.RunProperties(
                    new A.SolidFill(new A.RgbColorModelHex { Val = "6B7280" }),
                    new A.LatinFont { Typeface = "Calibri" },
                    new A.EastAsianFont { Typeface = "Microsoft YaHei" })
                { Language = "zh-CN", FontSize = 1400, Bold = true },
                new A.Text(card.Label ?? string.Empty))));

        textBody.AppendChild(new A.Paragraph(
            new A.ParagraphProperties(new A.SpaceAfter(new A.SpacingPoints { Val = 600 })) { Alignment = A.TextAlignmentTypeValues.Center },
            new A.Run(
                new A.RunProperties(
                    new A.SolidFill(new A.RgbColorModelHex { Val = palette.DarkHex }),
                    new A.LatinFont { Typeface = "Calibri" },
                    new A.EastAsianFont { Typeface = "Microsoft YaHei" })
                { Language = "zh-CN", FontSize = 3000, Bold = true },
                new A.Text(card.Value ?? string.Empty))));

        if (!string.IsNullOrWhiteSpace(card.Delta))
        {
            var deltaColor = card.Delta.TrimStart().StartsWith('-') ? "DC2626" : "059669";
            textBody.AppendChild(new A.Paragraph(
                new A.ParagraphProperties { Alignment = A.TextAlignmentTypeValues.Center },
                new A.Run(
                    new A.RunProperties(
                        new A.SolidFill(new A.RgbColorModelHex { Val = deltaColor }),
                        new A.LatinFont { Typeface = "Calibri" },
                        new A.EastAsianFont { Typeface = "Microsoft YaHei" })
                    { Language = "zh-CN", FontSize = 1400, Bold = true },
                    new A.Text(card.Delta))));
        }

        return new P.Shape(
            new P.NonVisualShapeProperties(
                new P.NonVisualDrawingProperties { Id = id, Name = name },
                new P.NonVisualShapeDrawingProperties(new A.ShapeLocks { NoGrouping = true }),
                new ApplicationNonVisualDrawingProperties()),
            new P.ShapeProperties(
                new A.Transform2D(new A.Offset { X = x, Y = y }, new A.Extents { Cx = cx, Cy = cy }),
                new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.RoundRectangle },
                new A.SolidFill(new A.RgbColorModelHex { Val = palette.LightTintHex }),
                new A.Outline(new A.SolidFill(new A.RgbColorModelHex { Val = palette.PrimaryHex })) { Width = 19050 }),
            textBody);
    }

    private static P.Picture CreatePptxPicture(
        SlidePart slidePart,
        uint id,
        string name,
        string imagePath,
        long boxX,
        long boxY,
        long boxW,
        long boxH)
    {
        var partType = OfficePptxUpdater.GetImagePartType(imagePath);
        var imagePart = slidePart.AddImagePart(partType);
        using (var fs = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            imagePart.FeedData(fs);
        }

        var (wPx, hPx) = GetImageDimensionsPx(imagePath, null, null);
        var scale = Math.Min((double)boxW / (wPx * 9525.0), (double)boxH / (hPx * 9525.0));
        var cx = Math.Max(9525L, (long)Math.Round(wPx * 9525.0 * scale));
        var cy = Math.Max(9525L, (long)Math.Round(hPx * 9525.0 * scale));
        var x = boxX + (boxW - cx) / 2;
        var y = boxY + (boxH - cy) / 2;

        return new P.Picture(
            new P.NonVisualPictureProperties(
                new P.NonVisualDrawingProperties { Id = id, Name = name },
                new P.NonVisualPictureDrawingProperties(new A.PictureLocks { NoChangeAspect = true }),
                new ApplicationNonVisualDrawingProperties()),
            new P.BlipFill(
                new A.Blip { Embed = slidePart.GetIdOfPart(imagePart) },
                new A.Stretch(new A.FillRectangle())),
            new P.ShapeProperties(
                new A.Transform2D(new A.Offset { X = x, Y = y }, new A.Extents { Cx = cx, Cy = cy }),
                new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle }));
    }

    private static P.GraphicFrame CreatePptxTableFrame(
        uint id,
        IReadOnlyList<IReadOnlyList<string>> rows,
        long x,
        long y,
        long cx,
        long maxCy,
        OfficeThemePalette palette)
    {
        var colCount = Math.Max(1, rows.Count > 0 ? rows.Max(r => r.Count) : 0);
        var colWidth = Math.Max(1L, cx / colCount);
        var rowHeight = Math.Clamp(maxCy / Math.Max(1, rows.Count), 280000L, 457200L);
        var actualTableH = Math.Min(maxCy, rowHeight * rows.Count);

        var grid = new A.TableGrid();
        for (var c = 0; c < colCount; c++)
        {
            grid.AppendChild(new A.GridColumn { Width = colWidth });
        }

        var table = new A.Table(new A.TableProperties { FirstRow = true, BandRow = true }, grid);
        for (var r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            var isHeader = r == 0;
            var isStripe = !isHeader && (r % 2 == 0);
            var tr = new A.TableRow { Height = rowHeight };
            for (var c = 0; c < colCount; c++)
            {
                var val = c < row.Count ? (row[c] ?? string.Empty) : string.Empty;
                var tcPr = new A.TableCellProperties();
                if (isHeader)
                {
                    tcPr.AppendChild(new A.SolidFill(new A.RgbColorModelHex { Val = palette.PrimaryHex }));
                }
                else if (isStripe)
                {
                    tcPr.AppendChild(new A.SolidFill(new A.RgbColorModelHex { Val = palette.LightTintHex }));
                }
                else
                {
                    tcPr.AppendChild(new A.SolidFill(new A.RgbColorModelHex { Val = "FFFFFF" }));
                }

                var rPr = new A.RunProperties(
                    new A.SolidFill(new A.RgbColorModelHex { Val = isHeader ? "FFFFFF" : "1F2937" }),
                    new A.LatinFont { Typeface = "Calibri" },
                    new A.EastAsianFont { Typeface = "Microsoft YaHei" })
                {
                    Language = "zh-CN",
                    FontSize = isHeader ? 1400 : 1300,
                    Bold = isHeader
                };

                tr.AppendChild(new A.TableCell(
                    new A.TextBody(
                        new A.BodyProperties(),
                        new A.ListStyle(),
                        new A.Paragraph(new A.Run(rPr, new A.Text(val)))),
                    tcPr));
            }
            table.AppendChild(tr);
        }

        return new P.GraphicFrame(
            new P.NonVisualGraphicFrameProperties(
                new P.NonVisualDrawingProperties { Id = id, Name = "Table" },
                new P.NonVisualGraphicFrameDrawingProperties(),
                new ApplicationNonVisualDrawingProperties()),
            new P.Transform(new A.Offset { X = x, Y = y }, new A.Extents { Cx = cx, Cy = actualTableH }),
            new A.Graphic(new A.GraphicData(table) { Uri = "http://schemas.openxmlformats.org/drawingml/2006/table" }));
    }

    // =========================================================================
    // 5. OFFICE UPDATE WRAPPERS (Backward-compatible UpdateExcel + Updaters)
    // =========================================================================

    public (int UpdatedCells, int AppendedRows) UpdateExcel(
        string fullPath,
        string? sheetName,
        IReadOnlyList<ExcelCellUpdate>? cellUpdates,
        IReadOnlyList<IReadOnlyList<string>>? appendRows)
    {
        var request = new ExcelUpdateRequest(
            Path: fullPath,
            SheetName: sheetName,
            CellUpdates: cellUpdates?.Select(u => new ExcelCellUpdateSpec(u.Cell, Value: u.Value)).ToList(),
            AppendRows: appendRows is { Count: > 0 } ? new ExcelAppendRowsSpec(appendRows) : null);

        var result = new OfficeExcelUpdater().Update(request);
        return (result.UpdatedCells, result.AppendedRows);
    }

    // =========================================================================
    // 6. SHARED HELPERS (Theme Palette, Column Letters, Safe Cell Value)
    // =========================================================================

    internal sealed record OfficeThemePalette(
        string Name,
        string PrimaryHex,
        string DarkHex,
        string AccentHex,
        string LightTintHex,
        string SoftTintHex);

    internal static OfficeThemePalette ResolveTheme(string? themeName)
    {
        var key = (themeName ?? "corporate_blue").Trim().ToLowerInvariant();
        return key switch
        {
            "finance_green" => new OfficeThemePalette("Finance Green", "047857", "064E3B", "10B981", "ECFDF5", "D1FAE5"),
            "slate_gray" => new OfficeThemePalette("Slate Gray", "475569", "1E293B", "64748B", "F8FAFC", "E2E8F0"),
            "warm_amber" => new OfficeThemePalette("Warm Amber", "B45309", "78350F", "F59E0B", "FFFBEB", "FDE68A"),
            "executive_navy" => new OfficeThemePalette("Executive Navy", "1E3A8A", "0F172A", "3B82F6", "EFF6FF", "DBEAFE"),
            _ => new OfficeThemePalette("Corporate Blue", "2563EB", "1E3A8A", "0EA5E9", "EFF6FF", "DBEAFE")
        };
    }

    internal static string ColumnIndexToLetter(int columnNumber)
    {
        var dividend = columnNumber;
        var colName = string.Empty;
        while (dividend > 0)
        {
            var modulo = (dividend - 1) % 26;
            colName = (char)('A' + modulo) + colName;
            dividend = (dividend - modulo) / 26;
        }
        return colName;
    }

    internal static int ColumnLetterToIndex(string columnLetter)
    {
        var idx = TryParseColumnLetter(columnLetter);
        if (idx <= 0)
        {
            throw new ArgumentException($"Invalid Excel column letter '{columnLetter}'.", nameof(columnLetter));
        }
        return idx;
    }

    private static int TryParseColumnLetter(string? columnLetter)
    {
        if (string.IsNullOrWhiteSpace(columnLetter))
        {
            return 0;
        }

        var trimmed = columnLetter.Trim().ToUpperInvariant();
        if (trimmed.Length > 3)
        {
            return 0;
        }

        var sum = 0;
        foreach (var ch in trimmed)
        {
            if (ch is < 'A' or > 'Z')
            {
                return 0;
            }
            sum = (sum * 26) + (ch - 'A' + 1);
        }
        return sum is >= 1 and <= 16384 ? sum : 0;
    }

    private static void EnsureParentDirectory(string fullPath)
    {
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
    }

    internal static string SafeGetCellFormattedString(IXLCell cell)
    {
        try
        {
            return cell.GetFormattedString();
        }
        catch
        {
            try
            {
                var cached = cell.CachedValue;
                if (cached.IsError)
                {
                    return cached.GetError() switch
                    {
                        XLError.CellReference => "#REF!",
                        XLError.DivisionByZero => "#DIV/0!",
                        XLError.IncompatibleValue => "#VALUE!",
                        XLError.NameNotRecognized => "#NAME?",
                        XLError.NoValueAvailable => "#N/A",
                        XLError.NumberInvalid => "#NUM!",
                        XLError.NullValue => "#NULL!",
                        _ => cached.GetError().ToString()
                    };
                }
                if (!cached.IsBlank)
                {
                    return cached.ToString();
                }
            }
            catch
            {
                // Ignore cached value read failure.
            }

            return cell.HasFormula ? "#VALUE!" : string.Empty;
        }
    }

    internal static void SetCellValuePreservingStyle(IXLCell cell, string? value)
    {
        var raw = value ?? string.Empty;
        var trimmed = raw.Trim();

        if (string.IsNullOrEmpty(trimmed))
        {
            cell.Value = raw;
            return;
        }

        if (trimmed.StartsWith('=') && trimmed.Length > 1)
        {
            cell.FormulaA1 = trimmed;
            return;
        }

        if (raw.StartsWith('\''))
        {
            cell.Style.NumberFormat.Format = "@";
            cell.Value = raw[1..];
            return;
        }

        if (IsRiskyNumericIdentifierText(trimmed))
        {
            cell.Style.NumberFormat.Format = "@";
            cell.Value = raw;
            return;
        }

        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var num) && double.IsFinite(num))
        {
            cell.Value = num;
            return;
        }

        cell.Value = raw;
    }

    private static bool IsRiskyNumericIdentifierText(string trimmed)
    {
        if (string.IsNullOrEmpty(trimmed))
        {
            return false;
        }

        // Preserve scientific-notation-looking numeric IDs (e.g. "1E5", "1.10101E+17") as text
        if (ScientificNumericIdRegex().IsMatch(trimmed))
        {
            return true;
        }

        var span = trimmed.AsSpan();
        if (span[0] is '+' or '-')
        {
            span = span[1..];
        }

        if (span.IsEmpty)
        {
            return false;
        }

        // Preserve leading-zero numeric identifiers (e.g., "00123", "010")
        if (span.Length > 1 && span[0] == '0' && char.IsDigit(span[1]))
        {
            return true;
        }

        // Count pure digits in integer portion; >= 12 digits (including >15 digit IDs) must stay text
        var integerDigits = 0;
        var seenDot = false;
        foreach (var ch in span)
        {
            if (ch == '.')
            {
                if (seenDot)
                {
                    return false;
                }
                seenDot = true;
                continue;
            }
            if (!char.IsDigit(ch))
            {
                return false;
            }
            if (!seenDot)
            {
                integerDigits++;
            }
        }

        return integerDigits >= 12;
    }
}
