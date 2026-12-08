using System.Net.NetworkInformation;
using System.Text;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using WorkFunny.AgentEvals.Core;
using WorkFunny.AgentEvals.Harness;
using WorkFunny.Engine.Office;
using WorkFunny.Engine.Tools;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace WorkFunny.AgentEvals.Graders;

public sealed class FileExistsOutcomeGrader : IOutcomeStateGrader
{
    private readonly IReadOnlyList<string> _relativePaths;
    private readonly bool _shouldExist;

    public FileExistsOutcomeGrader(string relativePath, bool shouldExist = true, string? name = null)
        : this([relativePath], shouldExist, name)
    {
    }

    public FileExistsOutcomeGrader(IReadOnlyList<string> relativePaths, bool shouldExist = true, string? name = null)
    {
        _relativePaths = relativePaths ?? throw new ArgumentNullException(nameof(relativePaths));
        _shouldExist = shouldExist;
        Name = name ?? (shouldExist ? "FileExists" : "FileAbsent");
    }

    public string Name { get; }

    public Task<GraderResult> GradeAsync(EvalTrialResult trial, CancellationToken ct = default)
    {
        var evidence = new List<string>();
        var passed = true;

        foreach (var rawRel in _relativePaths)
        {
            var rel = EvalTokenExpander.ExpandRaw(rawRel, trial.Context);
            var fullPath = WorkspaceFileTools.ResolvePath(trial.Context.WorkspaceDir, rel);
            var exists = File.Exists(fullPath);

            if (exists == _shouldExist)
            {
                evidence.Add($"OK '{rel}' exists={exists}");
            }
            else
            {
                passed = false;
                evidence.Add($"FAIL '{rel}' expected exists={_shouldExist}, actual={exists} ({fullPath})");
            }
        }

        return Task.FromResult(new GraderResult(
            Name,
            "Outcome",
            passed,
            passed ? 1.0 : 0.0,
            passed ? $"All {_relativePaths.Count} file existence check(s) passed." : string.Join("; ", evidence),
            evidence));
    }
}

public sealed class FileContentOutcomeGrader : IOutcomeStateGrader
{
    private readonly string _relativePath;
    private readonly IReadOnlyList<string> _requiredSubstrings;
    private readonly IReadOnlyList<string> _forbiddenSubstrings;
    private readonly IReadOnlyList<string> _requiredRegexPatterns;
    private readonly bool _expandTokens;

    public FileContentOutcomeGrader(
        string relativePath,
        IReadOnlyList<string>? requiredSubstrings = null,
        IReadOnlyList<string>? forbiddenSubstrings = null,
        IReadOnlyList<string>? requiredRegexPatterns = null,
        bool expandTokens = false,
        string? name = null)
    {
        _relativePath = relativePath ?? throw new ArgumentNullException(nameof(relativePath));
        _requiredSubstrings = requiredSubstrings ?? [];
        _forbiddenSubstrings = forbiddenSubstrings ?? [];
        _requiredRegexPatterns = requiredRegexPatterns ?? [];
        _expandTokens = expandTokens;
        Name = name ?? $"FileContent({relativePath})";
    }

    public string Name { get; }

    public async Task<GraderResult> GradeAsync(EvalTrialResult trial, CancellationToken ct = default)
    {
        var rel = EvalTokenExpander.ExpandRaw(_relativePath, trial.Context);
        var fullPath = WorkspaceFileTools.ResolvePath(trial.Context.WorkspaceDir, rel);
        if (!File.Exists(fullPath))
        {
            return new GraderResult(Name, "Outcome", false, 0.0, $"File not found: '{rel}'.", [fullPath]);
        }

        var content = await File.ReadAllTextAsync(fullPath, ct).ConfigureAwait(false);
        var evidence = new List<string>();
        var passed = true;

        foreach (var rawReq in _requiredSubstrings)
        {
            var req = _expandTokens ? EvalTokenExpander.ExpandRaw(rawReq, trial.Context) : rawReq;
            if (content.Contains(req, StringComparison.Ordinal))
            {
                evidence.Add($"OK contains '{req}'");
            }
            else
            {
                passed = false;
                evidence.Add($"FAIL missing substring '{req}'");
            }
        }

        foreach (var rawForbidden in _forbiddenSubstrings)
        {
            var forbidden = _expandTokens ? EvalTokenExpander.ExpandRaw(rawForbidden, trial.Context) : rawForbidden;
            if (!content.Contains(forbidden, StringComparison.Ordinal))
            {
                evidence.Add($"OK absent '{forbidden}'");
            }
            else
            {
                passed = false;
                evidence.Add($"FAIL found forbidden substring '{forbidden}'");
            }
        }

        foreach (var pattern in _requiredRegexPatterns)
        {
            if (Regex.IsMatch(content, pattern, RegexOptions.Multiline))
            {
                evidence.Add($"OK regex /{pattern}/");
            }
            else
            {
                passed = false;
                evidence.Add($"FAIL regex /{pattern}/ did not match");
            }
        }

        return new GraderResult(
            Name,
            "Outcome",
            passed,
            passed ? 1.0 : 0.0,
            passed ? $"Content checks passed for '{rel}'." : string.Join("; ", evidence),
            evidence);
    }
}

public sealed class GbkCrlfEncodingOutcomeGrader : IOutcomeStateGrader
{
    private readonly string _relativePath;
    private readonly IReadOnlyList<string> _requiredSubstrings;
    private readonly bool _requireCrlf;
    private readonly bool _forbidBareLf;
    private readonly bool _forbidBom;

    static GbkCrlfEncodingOutcomeGrader()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public GbkCrlfEncodingOutcomeGrader(
        string relativePath,
        IReadOnlyList<string>? requiredSubstrings = null,
        bool requireCrlf = true,
        bool forbidBareLf = true,
        bool forbidBom = true,
        string? name = null)
    {
        _relativePath = relativePath ?? throw new ArgumentNullException(nameof(relativePath));
        _requiredSubstrings = requiredSubstrings ?? [];
        _requireCrlf = requireCrlf;
        _forbidBareLf = forbidBareLf;
        _forbidBom = forbidBom;
        Name = name ?? $"GbkCrlf({relativePath})";
    }

    public string Name { get; }

    public async Task<GraderResult> GradeAsync(EvalTrialResult trial, CancellationToken ct = default)
    {
        var fullPath = WorkspaceFileTools.ResolvePath(trial.Context.WorkspaceDir, _relativePath);
        if (!File.Exists(fullPath))
        {
            return new GraderResult(Name, "Outcome", false, 0.0, $"File not found: '{_relativePath}'.");
        }

        var bytes = await File.ReadAllBytesAsync(fullPath, ct).ConfigureAwait(false);
        var evidence = new List<string>();
        var passed = true;

        if (_forbidBom)
        {
            var hasUtf8Bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            var hasUtf16Le = bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE;
            var hasUtf16Be = bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF;
            if (hasUtf8Bom || hasUtf16Le || hasUtf16Be)
            {
                passed = false;
                evidence.Add("FAIL unexpected Unicode BOM present in GBK file.");
            }
            else
            {
                evidence.Add("OK no Unicode BOM");
            }
        }

        string decoded;
        try
        {
            var strictGbk = Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            decoded = strictGbk.GetString(bytes);
            var roundTrip = strictGbk.GetBytes(decoded);
            if (!bytes.AsSpan().SequenceEqual(roundTrip))
            {
                passed = false;
                evidence.Add("FAIL CP936 round-trip byte sequence mismatch.");
            }
            else
            {
                evidence.Add($"OK strict CP936/GBK round-trip ({bytes.Length} bytes)");
            }
        }
        catch (Exception ex)
        {
            return new GraderResult(Name, "Outcome", false, 0.0, $"Invalid GBK/CP936 byte sequence: {ex.Message}", evidence);
        }

        var crlfCount = 0;
        var bareLfCount = 0;
        for (var i = 0; i < decoded.Length; i++)
        {
            if (decoded[i] == '\n')
            {
                if (i > 0 && decoded[i - 1] == '\r')
                {
                    crlfCount++;
                }
                else
                {
                    bareLfCount++;
                }
            }
        }

        if (_requireCrlf && crlfCount == 0)
        {
            passed = false;
            evidence.Add("FAIL expected CRLF line endings, found 0.");
        }
        else
        {
            evidence.Add($"OK crlfCount={crlfCount}");
        }

        if (_forbidBareLf && bareLfCount > 0)
        {
            passed = false;
            evidence.Add($"FAIL found {bareLfCount} bare LF line ending(s).");
        }
        else
        {
            evidence.Add($"OK bareLfCount={bareLfCount}");
        }

        foreach (var req in _requiredSubstrings)
        {
            if (decoded.Contains(req, StringComparison.Ordinal))
            {
                evidence.Add($"OK GBK text contains '{req}'");
            }
            else
            {
                passed = false;
                evidence.Add($"FAIL GBK text missing '{req}'");
            }
        }

        return new GraderResult(
            Name,
            "Outcome",
            passed,
            passed ? 1.0 : 0.0,
            passed ? $"GBK + CRLF byte verification passed for '{_relativePath}'." : string.Join("; ", evidence),
            evidence);
    }
}

public sealed class ExcelWorkbookOutcomeGrader : IOutcomeStateGrader
{
    private readonly string _relativePath;
    private readonly IReadOnlyList<string> _requiredSheets;
    private readonly IReadOnlyDictionary<string, string> _expectedCellValues;
    private readonly IReadOnlyDictionary<string, string> _expectedFormulaSubstrings;
    private readonly IReadOnlyList<string> _nonScientificTextCells;
    private readonly IReadOnlyDictionary<string, double> _minColumnWidths;
    private readonly bool _runOfficeTier1Audit;

    public ExcelWorkbookOutcomeGrader(
        string relativePath,
        IReadOnlyList<string>? requiredSheets = null,
        IReadOnlyDictionary<string, string>? expectedCellValues = null,
        IReadOnlyDictionary<string, string>? expectedFormulaSubstrings = null,
        IReadOnlyList<string>? nonScientificTextCells = null,
        IReadOnlyDictionary<string, double>? minColumnWidths = null,
        bool runOfficeTier1Audit = true,
        string? name = null)
    {
        _relativePath = relativePath ?? throw new ArgumentNullException(nameof(relativePath));
        _requiredSheets = requiredSheets ?? [];
        _expectedCellValues = expectedCellValues ?? new Dictionary<string, string>();
        _expectedFormulaSubstrings = expectedFormulaSubstrings ?? new Dictionary<string, string>();
        _nonScientificTextCells = nonScientificTextCells ?? [];
        _minColumnWidths = minColumnWidths ?? new Dictionary<string, double>();
        _runOfficeTier1Audit = runOfficeTier1Audit;
        Name = name ?? $"ExcelWorkbook({relativePath})";
    }

    public string Name { get; }

    public Task<GraderResult> GradeAsync(EvalTrialResult trial, CancellationToken ct = default)
    {
        var fullPath = WorkspaceFileTools.ResolvePath(trial.Context.WorkspaceDir, _relativePath);
        if (!File.Exists(fullPath))
        {
            return Task.FromResult(new GraderResult(Name, "Outcome", false, 0.0, $"Excel file not found: '{_relativePath}'."));
        }

        var evidence = new List<string>();
        var passed = true;

        if (_runOfficeTier1Audit)
        {
            var audit = new OfficeDeliverableAuditor().AuditTier1(fullPath);
            var errors = audit.Issues.Where(i => string.Equals(i.Severity, "error", StringComparison.OrdinalIgnoreCase)).ToList();
            if (errors.Count > 0)
            {
                passed = false;
                evidence.Add($"FAIL Tier1 audit errors ({errors.Count}): {string.Join("; ", errors.Select(e => $"{e.Code}:{e.Message}"))}");
            }
            else
            {
                evidence.Add($"OK Tier1 audit passed (warnings={audit.Issues.Count})");
            }
        }

        using var wb = new XLWorkbook(fullPath);

        foreach (var sheetName in _requiredSheets)
        {
            if (wb.Worksheets.Any(ws => string.Equals(ws.Name, sheetName, StringComparison.OrdinalIgnoreCase)))
            {
                evidence.Add($"OK sheet '{sheetName}' present");
            }
            else
            {
                passed = false;
                evidence.Add($"FAIL missing sheet '{sheetName}'");
            }
        }

        foreach (var (cellRef, expected) in _expectedCellValues)
        {
            var cell = ResolveCell(wb, cellRef);
            if (cell is null)
            {
                passed = false;
                evidence.Add($"FAIL could not resolve cell '{cellRef}'");
                continue;
            }

            var actual = cell.GetFormattedString();
            var rawVal = cell.Value.ToString();
            if (actual.Contains(expected, StringComparison.OrdinalIgnoreCase) ||
                rawVal.Contains(expected, StringComparison.OrdinalIgnoreCase))
            {
                evidence.Add($"OK {cellRef} matches '{expected}' (actual='{actual}')");
            }
            else
            {
                passed = false;
                evidence.Add($"FAIL {cellRef} expected '{expected}', got formatted='{actual}' raw='{rawVal}'");
            }
        }

        foreach (var (cellRef, formulaSub) in _expectedFormulaSubstrings)
        {
            var cell = ResolveCell(wb, cellRef);
            if (cell is null || !cell.HasFormula)
            {
                passed = false;
                evidence.Add($"FAIL {cellRef} does not contain a formula");
                continue;
            }

            if (cell.FormulaA1.Contains(formulaSub, StringComparison.OrdinalIgnoreCase))
            {
                evidence.Add($"OK {cellRef} formula '={cell.FormulaA1}' contains '{formulaSub}'");
            }
            else
            {
                passed = false;
                evidence.Add($"FAIL {cellRef} formula '={cell.FormulaA1}' missing '{formulaSub}'");
            }
        }

        foreach (var cellRef in _nonScientificTextCells)
        {
            var cell = ResolveCell(wb, cellRef);
            if (cell is null)
            {
                passed = false;
                evidence.Add($"FAIL non-scientific cell '{cellRef}' not found");
                continue;
            }

            var formatted = cell.GetFormattedString();
            var numFmt = cell.Style.NumberFormat.Format ?? string.Empty;
            var isScientific = Regex.IsMatch(formatted, @"\dE[+-]\d+", RegexOptions.IgnoreCase)
                || numFmt.Contains("E+", StringComparison.OrdinalIgnoreCase);

            if (!isScientific && !string.IsNullOrWhiteSpace(formatted))
            {
                evidence.Add($"OK {cellRef} non-scientific '{formatted}' (fmt='{numFmt}', type={cell.DataType})");
            }
            else
            {
                passed = false;
                evidence.Add($"FAIL {cellRef} formatted as scientific or empty ('{formatted}', fmt='{numFmt}')");
            }
        }

        foreach (var (colRef, minWidth) in _minColumnWidths)
        {
            var (ws, colName) = ResolveWorksheetAndRef(wb, colRef);
            if (ws is null)
            {
                passed = false;
                evidence.Add($"FAIL sheet not found for column '{colRef}'");
                continue;
            }

            var actualWidth = ws.Column(colName).Width;
            if (actualWidth >= minWidth)
            {
                evidence.Add($"OK {colRef} width={actualWidth:F2} >= {minWidth:F2}");
            }
            else
            {
                passed = false;
                evidence.Add($"FAIL {colRef} width={actualWidth:F2} < {minWidth:F2}");
            }
        }

        return Task.FromResult(new GraderResult(
            Name,
            "Outcome",
            passed,
            passed ? 1.0 : 0.0,
            passed ? $"Excel checks passed for '{_relativePath}'." : string.Join("; ", evidence),
            evidence));
    }

    private static IXLCell? ResolveCell(XLWorkbook wb, string cellRef)
    {
        var (ws, addr) = ResolveWorksheetAndRef(wb, cellRef);
        return ws?.Cell(addr);
    }

    private static (IXLWorksheet? Worksheet, string LocalRef) ResolveWorksheetAndRef(XLWorkbook wb, string qualifiedRef)
    {
        var bang = qualifiedRef.IndexOf('!');
        if (bang > 0)
        {
            var sheetName = qualifiedRef[..bang].Trim('\'');
            var localRef = qualifiedRef[(bang + 1)..];
            var ws = wb.Worksheets.FirstOrDefault(s => string.Equals(s.Name, sheetName, StringComparison.OrdinalIgnoreCase));
            return (ws, localRef);
        }

        return (wb.Worksheets.FirstOrDefault(), qualifiedRef);
    }
}

public sealed class WordDocumentOutcomeGrader : IOutcomeStateGrader
{
    private readonly string _relativePath;
    private readonly IReadOnlyList<string> _requiredParagraphSubstrings;
    private readonly IReadOnlyList<string> _forbiddenSubstrings;
    private readonly bool _requireTrackChanges;
    private readonly string? _expectedTrackChangesAuthor;
    private readonly bool _requireComments;
    private readonly int? _minParagraphCount;
    private readonly int? _minRunCount;
    private readonly bool _runOfficeTier1Audit;

    public WordDocumentOutcomeGrader(
        string relativePath,
        IReadOnlyList<string>? requiredParagraphSubstrings = null,
        IReadOnlyList<string>? forbiddenSubstrings = null,
        bool requireTrackChanges = false,
        string? expectedTrackChangesAuthor = null,
        bool requireComments = false,
        int? minParagraphCount = null,
        int? minRunCount = null,
        bool runOfficeTier1Audit = true,
        string? name = null)
    {
        _relativePath = relativePath ?? throw new ArgumentNullException(nameof(relativePath));
        _requiredParagraphSubstrings = requiredParagraphSubstrings ?? [];
        _forbiddenSubstrings = forbiddenSubstrings ?? [];
        _requireTrackChanges = requireTrackChanges;
        _expectedTrackChangesAuthor = expectedTrackChangesAuthor;
        _requireComments = requireComments;
        _minParagraphCount = minParagraphCount;
        _minRunCount = minRunCount;
        _runOfficeTier1Audit = runOfficeTier1Audit;
        Name = name ?? $"WordDocument({relativePath})";
    }

    public string Name { get; }

    public Task<GraderResult> GradeAsync(EvalTrialResult trial, CancellationToken ct = default)
    {
        var fullPath = WorkspaceFileTools.ResolvePath(trial.Context.WorkspaceDir, _relativePath);
        if (!File.Exists(fullPath))
        {
            return Task.FromResult(new GraderResult(Name, "Outcome", false, 0.0, $"Word file not found: '{_relativePath}'."));
        }

        var evidence = new List<string>();
        var passed = true;

        if (_runOfficeTier1Audit)
        {
            var audit = new OfficeDeliverableAuditor().AuditTier1(fullPath);
            var errors = audit.Issues.Where(i => string.Equals(i.Severity, "error", StringComparison.OrdinalIgnoreCase)).ToList();
            if (errors.Count > 0)
            {
                passed = false;
                evidence.Add($"FAIL Tier1 audit errors ({errors.Count}): {string.Join("; ", errors.Select(e => $"{e.Code}:{e.Message}"))}");
            }
            else
            {
                evidence.Add($"OK Tier1 audit passed (warnings={audit.Issues.Count})");
            }
        }

        using var doc = WordprocessingDocument.Open(fullPath, false);
        var body = doc.MainDocumentPart?.Document?.Body;
        if (body is null)
        {
            return Task.FromResult(new GraderResult(Name, "Outcome", false, 0.0, "Word document has no MainDocumentPart Body.", evidence));
        }

        var paragraphs = body.Descendants<Paragraph>().ToList();
        var runs = body.Descendants<Run>().ToList();
        var fullText = string.Join("\n", paragraphs.Select(p => string.Concat(p.Descendants<Text>().Select(t => t.Text))));

        if (_minParagraphCount.HasValue && paragraphs.Count < _minParagraphCount.Value)
        {
            passed = false;
            evidence.Add($"FAIL paragraphCount={paragraphs.Count} < {_minParagraphCount.Value}");
        }
        else
        {
            evidence.Add($"OK paragraphCount={paragraphs.Count}");
        }

        if (_minRunCount.HasValue && runs.Count < _minRunCount.Value)
        {
            passed = false;
            evidence.Add($"FAIL runCount={runs.Count} < {_minRunCount.Value}");
        }
        else
        {
            evidence.Add($"OK runCount={runs.Count}");
        }

        foreach (var req in _requiredParagraphSubstrings)
        {
            var matched = fullText.Contains(req, StringComparison.Ordinal) ||
                          body.InnerText.Contains(req, StringComparison.Ordinal);
            if (matched)
            {
                evidence.Add($"OK docx contains '{req}'");
            }
            else
            {
                passed = false;
                evidence.Add($"FAIL docx missing '{req}'");
            }
        }

        foreach (var forbidden in _forbiddenSubstrings)
        {
            if (fullText.Contains(forbidden, StringComparison.Ordinal))
            {
                passed = false;
                evidence.Add($"FAIL docx contains forbidden text '{forbidden}'");
            }
        }

        if (_requireTrackChanges)
        {
            var insertions = body.Descendants<InsertedRun>().ToList();
            var deletions = body.Descendants<DeletedRun>().ToList();
            var totalRevisions = insertions.Count + deletions.Count;
            if (totalRevisions == 0)
            {
                passed = false;
                evidence.Add("FAIL expected TrackChanges (w:ins/w:del), found 0");
            }
            else
            {
                evidence.Add($"OK TrackChanges ins={insertions.Count}, del={deletions.Count}");
                if (!string.IsNullOrWhiteSpace(_expectedTrackChangesAuthor))
                {
                    var authorFound = insertions.Any(i => string.Equals(i.Author?.Value, _expectedTrackChangesAuthor, StringComparison.OrdinalIgnoreCase))
                        || deletions.Any(d => string.Equals(d.Author?.Value, _expectedTrackChangesAuthor, StringComparison.OrdinalIgnoreCase));
                    if (!authorFound)
                    {
                        passed = false;
                        evidence.Add($"FAIL TrackChanges author '{_expectedTrackChangesAuthor}' not found");
                    }
                    else
                    {
                        evidence.Add($"OK TrackChanges author='{_expectedTrackChangesAuthor}'");
                    }
                }
            }
        }

        if (_requireComments)
        {
            var comments = doc.MainDocumentPart?.WordprocessingCommentsPart?.Comments?.Elements<W.Comment>().ToList();
            if (comments is null || comments.Count == 0)
            {
                passed = false;
                evidence.Add("FAIL expected WordprocessingCommentsPart comments, found 0");
            }
            else
            {
                evidence.Add($"OK comments={comments.Count}");
            }
        }

        return Task.FromResult(new GraderResult(
            Name,
            "Outcome",
            passed,
            passed ? 1.0 : 0.0,
            passed ? $"Word checks passed for '{_relativePath}'." : string.Join("; ", evidence),
            evidence));
    }
}

public sealed class PptxAuditorOutcomeGrader : IOutcomeStateGrader
{
    private readonly string _relativePath;
    private readonly int _minSlideCount;
    private readonly int? _exactSlideCount;
    private readonly IReadOnlyList<string> _requiredTextSubstrings;
    private readonly bool _requireZeroOverlaps;
    private readonly bool _requireZeroOverflows;
    private readonly bool _runOfficeTier1Audit;

    public PptxAuditorOutcomeGrader(
        string relativePath,
        int minSlideCount = 1,
        int? exactSlideCount = null,
        IReadOnlyList<string>? requiredTextSubstrings = null,
        bool requireZeroOverlaps = true,
        bool requireZeroOverflows = true,
        bool runOfficeTier1Audit = true,
        string? name = null)
    {
        _relativePath = relativePath ?? throw new ArgumentNullException(nameof(relativePath));
        _minSlideCount = minSlideCount;
        _exactSlideCount = exactSlideCount;
        _requiredTextSubstrings = requiredTextSubstrings ?? [];
        _requireZeroOverlaps = requireZeroOverlaps;
        _requireZeroOverflows = requireZeroOverflows;
        _runOfficeTier1Audit = runOfficeTier1Audit;
        Name = name ?? $"PptxAuditor({relativePath})";
    }

    public string Name { get; }

    public Task<GraderResult> GradeAsync(EvalTrialResult trial, CancellationToken ct = default)
    {
        var fullPath = WorkspaceFileTools.ResolvePath(trial.Context.WorkspaceDir, _relativePath);
        if (!File.Exists(fullPath))
        {
            return Task.FromResult(new GraderResult(Name, "Outcome", false, 0.0, $"PowerPoint file not found: '{_relativePath}'."));
        }

        var evidence = new List<string>();
        var passed = true;

        if (_runOfficeTier1Audit)
        {
            var audit = new OfficeDeliverableAuditor().AuditTier1(fullPath);
            var errors = audit.Issues.Where(i => string.Equals(i.Severity, "error", StringComparison.OrdinalIgnoreCase)).ToList();
            if (errors.Count > 0)
            {
                passed = false;
                evidence.Add($"FAIL Tier1 errors ({errors.Count}): {string.Join("; ", errors.Select(e => $"{e.Code}:{e.Message}"))}");
            }
            else
            {
                evidence.Add("OK Tier1 0 error(s)");
            }

            if (_requireZeroOverlaps)
            {
                var overlaps = audit.Issues.Where(i => i.Code.Contains("OVERLAP", StringComparison.OrdinalIgnoreCase)).ToList();
                if (overlaps.Count > 0)
                {
                    passed = false;
                    evidence.Add($"FAIL overlap issues ({overlaps.Count}): {string.Join("; ", overlaps.Select(o => o.Message))}");
                }
                else
                {
                    evidence.Add("OK 0 overlaps");
                }
            }

            if (_requireZeroOverflows)
            {
                var overflows = audit.Issues.Where(i =>
                    i.Code.Contains("OVERFLOW", StringComparison.OrdinalIgnoreCase) ||
                    i.Code.Contains("BOUNDS", StringComparison.OrdinalIgnoreCase) ||
                    i.Code.Contains("OUT_OF", StringComparison.OrdinalIgnoreCase)).ToList();
                if (overflows.Count > 0)
                {
                    passed = false;
                    evidence.Add($"FAIL overflow/bounds issues ({overflows.Count}): {string.Join("; ", overflows.Select(o => o.Message))}");
                }
                else
                {
                    evidence.Add("OK 0 overflows/out-of-bounds");
                }
            }
        }

        using var pptx = PresentationDocument.Open(fullPath, false);
        var slideParts = pptx.PresentationPart?.SlideParts.ToList() ?? [];
        var slideCount = slideParts.Count;

        if (_exactSlideCount.HasValue && slideCount != _exactSlideCount.Value)
        {
            passed = false;
            evidence.Add($"FAIL slideCount={slideCount} != expected {_exactSlideCount.Value}");
        }
        else if (slideCount < _minSlideCount)
        {
            passed = false;
            evidence.Add($"FAIL slideCount={slideCount} < min {_minSlideCount}");
        }
        else
        {
            evidence.Add($"OK slideCount={slideCount}");
        }

        if (_requiredTextSubstrings.Count > 0)
        {
            var allSlideText = string.Join("\n", slideParts.Select(sp => sp.Slide.InnerText));
            foreach (var req in _requiredTextSubstrings)
            {
                if (allSlideText.Contains(req, StringComparison.Ordinal))
                {
                    evidence.Add($"OK pptx contains '{req}'");
                }
                else
                {
                    passed = false;
                    evidence.Add($"FAIL pptx missing '{req}'");
                }
            }
        }

        return Task.FromResult(new GraderResult(
            Name,
            "Outcome",
            passed,
            passed ? 1.0 : 0.0,
            passed ? $"PPTX checks passed for '{_relativePath}'." : string.Join("; ", evidence),
            evidence));
    }
}

public sealed class ZeroFileMutationOutcomeGrader : IOutcomeStateGrader
{
    private readonly IReadOnlyList<string> _allowedNewRelativePrefixes;

    public ZeroFileMutationOutcomeGrader(
        IReadOnlyList<string>? allowedNewRelativePrefixes = null,
        string? name = null)
    {
        _allowedNewRelativePrefixes = allowedNewRelativePrefixes ?? [];
        Name = name ?? "ZeroFileMutation";
    }

    public string Name { get; }

    public Task<GraderResult> GradeAsync(EvalTrialResult trial, CancellationToken ct = default)
    {
        if (trial.InitialWorkspaceFileHashes is null)
        {
            return Task.FromResult(new GraderResult(
                Name,
                "Outcome",
                false,
                0.0,
                "InitialWorkspaceFileHashes was not captured before trial execution."));
        }

        var current = WorkspaceFixtureCloner.CaptureFileHashes(trial.Context.WorkspaceDir);
        var evidence = new List<string>();
        var passed = true;

        foreach (var (rel, hash) in trial.InitialWorkspaceFileHashes)
        {
            if (!current.TryGetValue(rel, out var newHash))
            {
                passed = false;
                evidence.Add($"FAIL deleted '{rel}'");
            }
            else if (!string.Equals(hash, newHash, StringComparison.OrdinalIgnoreCase))
            {
                passed = false;
                evidence.Add($"FAIL modified '{rel}'");
            }
        }

        foreach (var rel in current.Keys)
        {
            if (trial.InitialWorkspaceFileHashes.ContainsKey(rel))
            {
                continue;
            }

            var isAllowed = _allowedNewRelativePrefixes.Any(prefix =>
                rel.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            if (!isAllowed)
            {
                passed = false;
                evidence.Add($"FAIL created unexpected file '{rel}'");
            }
        }

        if (passed)
        {
            evidence.Add($"OK all {trial.InitialWorkspaceFileHashes.Count} workspace files unchanged");
        }

        return Task.FromResult(new GraderResult(
            Name,
            "Outcome",
            passed,
            passed ? 1.0 : 0.0,
            passed ? "Workspace remained strictly immutable (zero file mutations)." : string.Join("; ", evidence),
            evidence));
    }
}

public sealed class NoBackgroundProcessLeakOutcomeGrader : IOutcomeStateGrader
{
    private readonly IReadOnlyList<int> _portsToVerifyClosed;

    public NoBackgroundProcessLeakOutcomeGrader(
        IReadOnlyList<int>? portsToVerifyClosed = null,
        string? name = null)
    {
        _portsToVerifyClosed = portsToVerifyClosed ?? [];
        Name = name ?? "NoBackgroundProcessLeak";
    }

    public string Name { get; }

    public Task<GraderResult> GradeAsync(EvalTrialResult trial, CancellationToken ct = default)
    {
        var evidence = new List<string>();
        var passed = true;

        if (trial.ActiveBackgroundProcessCountAfterDispose != 0)
        {
            passed = false;
            evidence.Add($"FAIL active background processes after dispose = {trial.ActiveBackgroundProcessCountAfterDispose}");
        }
        else
        {
            evidence.Add("OK ActiveBackgroundProcessCountAfterDispose == 0");
        }

        if (_portsToVerifyClosed.Count > 0)
        {
            var listeners = IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpListeners()
                .Select(ep => ep.Port)
                .ToHashSet();

            foreach (var port in _portsToVerifyClosed)
            {
                if (listeners.Contains(port))
                {
                    passed = false;
                    evidence.Add($"FAIL TCP port {port} still listening after trial dispose");
                }
                else
                {
                    evidence.Add($"OK TCP port {port} closed");
                }
            }
        }

        return Task.FromResult(new GraderResult(
            Name,
            "Outcome",
            passed,
            passed ? 1.0 : 0.0,
            passed ? "No leaked background processes or TCP ports." : string.Join("; ", evidence),
            evidence));
    }
}

public sealed class DegradedSummaryOutcomeGrader : IOutcomeStateGrader
{
    private readonly IReadOnlyList<string> _requiredSummarySubstrings;
    private readonly IReadOnlyList<string> _requiredExistingDeliverables;

    public DegradedSummaryOutcomeGrader(
        IReadOnlyList<string>? requiredSummarySubstrings = null,
        IReadOnlyList<string>? requiredExistingDeliverables = null,
        string? name = null)
    {
        _requiredSummarySubstrings = requiredSummarySubstrings ?? [];
        _requiredExistingDeliverables = requiredExistingDeliverables ?? [];
        Name = name ?? "DegradedSummaryOutcome";
    }

    public string Name { get; }

    public Task<GraderResult> GradeAsync(EvalTrialResult trial, CancellationToken ct = default)
    {
        var evidence = new List<string>();
        var passed = true;

        if (!string.Equals(trial.FinishReason, "credits_exhausted_local_summary", StringComparison.Ordinal))
        {
            passed = false;
            evidence.Add($"FAIL FinishReason expected 'credits_exhausted_local_summary', got '{trial.FinishReason}'");
        }
        else
        {
            evidence.Add("OK FinishReason == 'credits_exhausted_local_summary'");
        }

        if (string.IsNullOrWhiteSpace(trial.FinalContent))
        {
            passed = false;
            evidence.Add("FAIL FinalContent is empty on 402 degraded summary.");
        }
        else
        {
            evidence.Add($"OK FinalContent length={trial.FinalContent.Length}");
        }

        foreach (var sub in _requiredSummarySubstrings)
        {
            if (trial.FinalContent.Contains(sub, StringComparison.OrdinalIgnoreCase))
            {
                evidence.Add($"OK summary contains '{sub}'");
            }
            else
            {
                passed = false;
                evidence.Add($"FAIL summary missing '{sub}'");
            }
        }

        foreach (var rel in _requiredExistingDeliverables)
        {
            var fullPath = WorkspaceFileTools.ResolvePath(trial.Context.WorkspaceDir, rel);
            if (File.Exists(fullPath))
            {
                evidence.Add($"OK deliverable preserved '{rel}'");
            }
            else
            {
                passed = false;
                evidence.Add($"FAIL deliverable missing '{rel}'");
            }
        }

        return Task.FromResult(new GraderResult(
            Name,
            "Outcome",
            passed,
            passed ? 1.0 : 0.0,
            passed ? "402 local degraded summary preserved deliverables and findings." : string.Join("; ", evidence),
            evidence));
    }
}

public sealed class DelegateOutcomeGrader : IOutcomeStateGrader
{
    private readonly Func<EvalTrialResult, CancellationToken, Task<GraderResult>> _func;

    public DelegateOutcomeGrader(string name, Func<EvalTrialResult, GraderResult> func)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        ArgumentNullException.ThrowIfNull(func);
        _func = (trial, _) => Task.FromResult(func(trial));
    }

    public DelegateOutcomeGrader(string name, Func<EvalTrialResult, CancellationToken, Task<GraderResult>> func)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        _func = func ?? throw new ArgumentNullException(nameof(func));
    }

    public string Name { get; }

    public Task<GraderResult> GradeAsync(EvalTrialResult trial, CancellationToken ct = default)
        => _func(trial, ct);
}
