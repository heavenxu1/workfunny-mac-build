using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Presentation;
using DocumentFormat.OpenXml.Validation;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace WorkFunny.Engine.Office;

/// <summary>
/// Diagnostic item produced by the two-tier Office deliverable auditor.
/// </summary>
public sealed record OfficeAuditIssue(
    string Severity,
    string Code,
    string Message,
    string? Location = null,
    int? SlideOrPage = null,
    string? ShapeId = null,
    double? OverflowPercent = null);

/// <summary>
/// Visual inspection output produced by Tier 2 rendering or its graceful HTML fallback.
/// </summary>
public sealed record OfficeVisualInspectionResult(
    string RendererUsed,
    IReadOnlyList<string> PreviewArtifacts,
    string? FallbackHtmlPath = null,
    string? Notes = null);

/// <summary>
/// Complete audit result for an Office deliverable (.xlsx / .docx / .pptx).
/// </summary>
public sealed record OfficeAuditReport(
    string FilePath,
    bool Passed,
    IReadOnlyList<OfficeAuditIssue> Issues,
    long DurationMs,
    OfficeVisualInspectionResult? VisualInspection = null);

/// <summary>
/// Pre-modification snapshot of formula cells in an Excel workbook, used to detect accidental formula overwrites.
/// </summary>
public sealed record OfficeAuditPreSnapshot(IReadOnlyDictionary<string, string> FormulaCells)
{
    public bool IsFullRebuild { get; init; }
    public IReadOnlySet<string>? IntentionallyDeletedSheets { get; init; }
    public IReadOnlyDictionary<string, string>? IntentionallyRenamedSheets { get; init; }
    public static OfficeAuditPreSnapshot CaptureFromExcel(string filePath)
    {
        var formulas = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new OfficeAuditPreSnapshot(formulas);
        }

        try
        {
            using var wb = new XLWorkbook(filePath);
            foreach (var ws in wb.Worksheets)
            {
                foreach (var cell in ws.CellsUsed(XLCellsUsedOptions.Contents))
                {
                    if (cell.HasFormula)
                    {
                        var key = $"{ws.Name}!{cell.Address.ColumnLetter}{cell.Address.RowNumber}";
                        formulas[key] = cell.FormulaA1;
                    }
                }
            }
        }
        catch
        {
            // Best-effort snapshot capture; malformed files will be diagnosed during Tier 1 audit.
        }

        return new OfficeAuditPreSnapshot(formulas);
    }
}

/// <summary>
/// Configurable thresholds for Tier 1 Office quality checks.
/// </summary>
public sealed record OfficeAuditOptions(
    double TextOverflowErrorThresholdPercent = 5.0,
    double ElementOverlapIomThreshold = 0.05,
    long SlideBoundsToleranceEmu = 12700);

/// <summary>
/// Injectable COM PDF exporter (MS Office / WPS silent export) for Tier 2 visual verification.
/// </summary>
public interface IComPdfExporter
{
    bool IsAvailable { get; }
    Task<string?> TryExportPdfAsync(string officeFilePath, string outputPdfPath, CancellationToken ct = default);
}

/// <summary>
/// Injectable LibreOffice headless PDF converter for Tier 2 visual verification.
/// </summary>
public interface ILibreOfficeRunner
{
    bool IsAvailable { get; }
    Task<string?> TryConvertToPdfAsync(string officeFilePath, string outputDir, CancellationToken ct = default);
}

/// <summary>
/// Injectable PDF page rasterizer (e.g., WinRT Windows.Data.Pdf.PdfDocument in Windows hosts) for Tier 2 visual verification.
/// </summary>
public interface IPdfRasterizer
{
    bool IsAvailable { get; }
    Task<IReadOnlyList<string>> RasterizePdfToPngAsync(string pdfPath, string outputDir, int maxPages = 20, CancellationToken ct = default);
}

/// <summary>
/// Tier 2 visual inspection renderer abstraction.
/// </summary>
public interface IOfficeVisualRenderer
{
    Task<OfficeVisualInspectionResult> RenderPreviewAsync(
        string filePath,
        OfficeAuditReport tier1Report,
        string? outputDirectory = null,
        CancellationToken ct = default);
}

/// <summary>
/// Default opt-in COM PDF exporter stub; never launches external MS Office / WPS processes unless explicitly provided.
/// </summary>
public sealed class NullComPdfExporter : IComPdfExporter
{
    public static NullComPdfExporter Instance { get; } = new();
    public bool IsAvailable => false;

    public Task<string?> TryExportPdfAsync(string officeFilePath, string outputPdfPath, CancellationToken ct = default)
        => Task.FromResult<string?>(null);
}

/// <summary>
/// Default headless LibreOffice PDF converter with safe probing and zero-throw semantics.
/// </summary>
public sealed class DefaultLibreOfficeRunner : ILibreOfficeRunner
{
    private readonly string? _executablePath;

    public DefaultLibreOfficeRunner(bool allowSystemProbe = true, string? explicitExecutablePath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitExecutablePath) && File.Exists(explicitExecutablePath))
        {
            _executablePath = explicitExecutablePath;
            return;
        }

        if (!allowSystemProbe ||
            string.Equals(Environment.GetEnvironmentVariable("WORKFUNNY_DISABLE_LIBREOFFICE"), "1", StringComparison.Ordinal))
        {
            _executablePath = null;
            return;
        }

        _executablePath = ProbeSoffice();
    }

    public bool IsAvailable => !string.IsNullOrEmpty(_executablePath);

    public async Task<string?> TryConvertToPdfAsync(string officeFilePath, string outputDir, CancellationToken ct = default)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(officeFilePath) || string.IsNullOrWhiteSpace(outputDir))
        {
            return null;
        }

        var fullOfficePath = Path.GetFullPath(officeFilePath);
        var fullOutputDir = Path.GetFullPath(outputDir);

        // Guard against leading '-' argument injection into soffice CLI.
        if (fullOfficePath.StartsWith('-') || fullOutputDir.StartsWith('-') || !File.Exists(fullOfficePath))
        {
            return null;
        }

        Directory.CreateDirectory(fullOutputDir);
        var expectedPdf = Path.Combine(fullOutputDir, $"{Path.GetFileNameWithoutExtension(fullOfficePath)}.pdf");
        if (File.Exists(expectedPdf))
        {
            try
            {
                File.Delete(expectedPdf);
            }
            catch
            {
                // Ignore pre-existing lock; LibreOffice will fail or overwrite.
            }
        }

        var userProfileDir = Path.Combine(Path.GetTempPath(), $"wf_lo_profile_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(userProfileDir);
            var userInstallUri = new Uri(userProfileDir).AbsoluteUri;

            var psi = new ProcessStartInfo(_executablePath!)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add($"-env:UserInstallation={userInstallUri}");
            psi.ArgumentList.Add("--headless");
            psi.ArgumentList.Add("--norestore");
            psi.ArgumentList.Add("--convert-to");
            psi.ArgumentList.Add("pdf");
            psi.ArgumentList.Add("--outdir");
            psi.ArgumentList.Add(fullOutputDir);
            psi.ArgumentList.Add(fullOfficePath);

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return null;
            }

            // Drain stdout & stderr concurrently to prevent >4KB pipe buffer deadlocks.
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryKillProcessTree(proc);
                if (ct.IsCancellationRequested)
                {
                    throw;
                }
                return null;
            }

            if (proc.ExitCode == 0 && File.Exists(expectedPdf))
            {
                return expectedPdf;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Graceful degradation: any LibreOffice startup/runtime failure falls back cleanly.
        }
        finally
        {
            try
            {
                if (Directory.Exists(userProfileDir))
                {
                    Directory.Delete(userProfileDir, recursive: true);
                }
            }
            catch
            {
                // Best-effort temp profile cleanup.
            }
        }

        return null;
    }

    private static void TryKillProcessTree(Process proc)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Best-effort cleanup on timeout/cancellation.
        }
    }

    private static string? ProbeSoffice()
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            var candidates = OperatingSystem.IsWindows()
                ? new[] { "soffice.exe", "soffice.com" }
                : new[] { "soffice" };

            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                foreach (var exe in candidates)
                {
                    var full = Path.Combine(dir, exe);
                    if (File.Exists(full))
                    {
                        return full;
                    }
                }
            }
        }

        if (OperatingSystem.IsWindows())
        {
            var programFiles = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
            };

            foreach (var root in programFiles.Where(p => !string.IsNullOrWhiteSpace(p)))
            {
                var candidate = Path.Combine(root, "LibreOffice", "program", "soffice.exe");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }
}

/// <summary>
/// Default no-op PDF rasterizer for headless net10.0 environments without WinRT PDF projections.
/// </summary>
public sealed class NullPdfRasterizer : IPdfRasterizer
{
    public static NullPdfRasterizer Instance { get; } = new();
    public bool IsAvailable => false;

    public Task<IReadOnlyList<string>> RasterizePdfToPngAsync(string pdfPath, string outputDir, int maxPages = 20, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
}

/// <summary>
/// Default Tier 2 visual inspection chain:
/// 1. Native MS Office / WPS COM PDF export (only if explicitly injected/available);
/// 2. LibreOffice headless PDF conversion;
/// 3. WinRT / injectable PDF page PNG rasterization;
/// 4. Self-contained HTML preview summary fallback (zero external dependencies).
/// </summary>
public sealed class DefaultOfficeVisualRenderer : IOfficeVisualRenderer
{
    private readonly IComPdfExporter _comExporter;
    private readonly ILibreOfficeRunner _libreOfficeRunner;
    private readonly IPdfRasterizer _pdfRasterizer;

    public DefaultOfficeVisualRenderer(
        IComPdfExporter? comExporter = null,
        ILibreOfficeRunner? libreOfficeRunner = null,
        IPdfRasterizer? pdfRasterizer = null,
        bool allowSystemToolProbe = true)
    {
        _comExporter = comExporter ?? NullComPdfExporter.Instance;
        _libreOfficeRunner = libreOfficeRunner ?? new DefaultLibreOfficeRunner(allowSystemProbe: allowSystemToolProbe);
        _pdfRasterizer = pdfRasterizer ?? NullPdfRasterizer.Instance;
    }

    public async Task<OfficeVisualInspectionResult> RenderPreviewAsync(
        string filePath,
        OfficeAuditReport tier1Report,
        string? outputDirectory = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var workDir = !string.IsNullOrWhiteSpace(outputDirectory)
            ? outputDirectory
            : Path.Combine(Path.GetTempPath(), "workfunny-office-preview", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);

        var artifacts = new List<string>();
        string? pdfPath = null;
        string? pdfRendererName = null;
        var notes = new List<string>();

        if (_comExporter.IsAvailable)
        {
            try
            {
                var targetPdf = Path.Combine(workDir, $"{Path.GetFileNameWithoutExtension(filePath)}.pdf");
                pdfPath = await _comExporter.TryExportPdfAsync(filePath, targetPdf, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(pdfPath) && File.Exists(pdfPath))
                {
                    pdfRendererName = "com-pdf";
                    artifacts.Add(pdfPath);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                notes.Add($"COM export skipped: {ex.Message}");
            }
        }

        if (string.IsNullOrWhiteSpace(pdfPath) && _libreOfficeRunner.IsAvailable)
        {
            try
            {
                pdfPath = await _libreOfficeRunner.TryConvertToPdfAsync(filePath, workDir, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(pdfPath) && File.Exists(pdfPath))
                {
                    pdfRendererName = "libreoffice-pdf";
                    artifacts.Add(pdfPath);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                notes.Add($"LibreOffice conversion skipped: {ex.Message}");
            }
        }

        if (!string.IsNullOrWhiteSpace(pdfPath) && File.Exists(pdfPath))
        {
            if (_pdfRasterizer.IsAvailable)
            {
                try
                {
                    var pngs = await _pdfRasterizer.RasterizePdfToPngAsync(pdfPath, workDir, ct: ct).ConfigureAwait(false);
                    if (pngs.Count > 0)
                    {
                        artifacts.AddRange(pngs);
                        return new OfficeVisualInspectionResult(
                            RendererUsed: $"{pdfRendererName}+pdf-rasterizer",
                            PreviewArtifacts: artifacts,
                            FallbackHtmlPath: null,
                            Notes: notes.Count == 0 ? $"Rendered {pngs.Count} PNG page(s) from {pdfRendererName}." : string.Join(" ", notes));
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    notes.Add($"PDF rasterization skipped: {ex.Message}");
                }
            }
            else
            {
                notes.Add("PDF rasterizer unavailable; returning PDF artifact only.");
            }

            return new OfficeVisualInspectionResult(
                RendererUsed: pdfRendererName!,
                PreviewArtifacts: artifacts,
                FallbackHtmlPath: null,
                Notes: notes.Count == 0 ? $"Exported PDF via {pdfRendererName}." : string.Join(" ", notes));
        }

        var htmlPath = Path.Combine(workDir, $"{Path.GetFileNameWithoutExtension(filePath)}.audit-preview.html");
        var html = BuildHtmlFallbackReport(filePath, tier1Report);
        await File.WriteAllTextAsync(htmlPath, html, Encoding.UTF8, ct).ConfigureAwait(false);
        artifacts.Add(htmlPath);
        notes.Add("External Office/LibreOffice renderers unavailable; generated self-contained HTML preview fallback.");

        return new OfficeVisualInspectionResult(
            RendererUsed: "html-fallback",
            PreviewArtifacts: artifacts,
            FallbackHtmlPath: htmlPath,
            Notes: string.Join(" ", notes));
    }

    private static string BuildHtmlFallbackReport(string filePath, OfficeAuditReport report)
    {
        var sb = new StringBuilder();
        var fileName = WebUtility.HtmlEncode(Path.GetFileName(filePath));
        var fullPath = WebUtility.HtmlEncode(filePath);
        var statusLabel = report.Passed ? "PASSED" : "FAILED";
        var statusColor = report.Passed ? "#15803d" : "#b91c1c";

        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"en\">");
        sb.AppendLine("<head>");
        sb.AppendLine("<meta charset=\"utf-8\" />");
        sb.AppendLine($"<title>Office Audit Preview - {fileName}</title>");
        sb.AppendLine("<style>");
        sb.AppendLine("body { font-family: -apple-system, BlinkMacSystemFont, 'Segoe UI', sans-serif; margin: 24px; color: #1f2937; background: #f9fafb; }");
        sb.AppendLine(".card { background: #fff; border: 1px solid #e5e7eb; border-radius: 8px; padding: 20px; margin-bottom: 16px; }");
        sb.AppendLine("table { width: 100%; border-collapse: collapse; font-size: 14px; }");
        sb.AppendLine("th, td { border: 1px solid #e5e7eb; padding: 8px 10px; text-align: left; }");
        sb.AppendLine("th { background: #f3f4f6; }");
        sb.AppendLine(".sev-error { color: #b91c1c; font-weight: 600; }");
        sb.AppendLine(".sev-warning { color: #b45309; font-weight: 600; }");
        sb.AppendLine(".sev-info { color: #1d4ed8; font-weight: 600; }");
        sb.AppendLine("</style>");
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");
        sb.AppendLine("<div class=\"card\">");
        sb.AppendLine($"<h1>Office Deliverable Audit Preview: {fileName}</h1>");
        sb.AppendLine($"<p><strong>Status:</strong> <span style=\"color:{statusColor}\">{statusLabel}</span> | <strong>Issues:</strong> {report.Issues.Count} | <strong>Tier 1 Duration:</strong> {report.DurationMs} ms</p>");
        sb.AppendLine($"<p><strong>File:</strong> <code>{fullPath}</code></p>");
        sb.AppendLine("</div>");

        sb.AppendLine("<div class=\"card\">");
        sb.AppendLine("<h2>Diagnostic Findings</h2>");
        if (report.Issues.Count == 0)
        {
            sb.AppendLine("<p>No structural, formula, placeholder, or layout issues detected.</p>");
        }
        else
        {
            sb.AppendLine("<table><thead><tr><th>Severity</th><th>Code</th><th>Location</th><th>Slide/Page</th><th>ShapeId</th><th>Overflow %</th><th>Message</th></tr></thead><tbody>");
            foreach (var issue in report.Issues)
            {
                var sev = WebUtility.HtmlEncode(issue.Severity);
                var sevClass = issue.Severity.ToLowerInvariant() switch
                {
                    "error" => "sev-error",
                    "warning" => "sev-warning",
                    _ => "sev-info"
                };
                sb.AppendLine("<tr>");
                sb.AppendLine($"<td class=\"{sevClass}\">{sev}</td>");
                sb.AppendLine($"<td><code>{WebUtility.HtmlEncode(issue.Code)}</code></td>");
                sb.AppendLine($"<td>{WebUtility.HtmlEncode(issue.Location ?? "-")}</td>");
                sb.AppendLine($"<td>{(issue.SlideOrPage.HasValue ? issue.SlideOrPage.Value.ToString(CultureInfo.InvariantCulture) : "-")}</td>");
                sb.AppendLine($"<td>{WebUtility.HtmlEncode(issue.ShapeId ?? "-")}</td>");
                sb.AppendLine($"<td>{(issue.OverflowPercent.HasValue ? issue.OverflowPercent.Value.ToString("0.0", CultureInfo.InvariantCulture) + "%" : "-")}</td>");
                sb.AppendLine($"<td>{WebUtility.HtmlEncode(issue.Message)}</td>");
                sb.AppendLine("</tr>");
            }
            sb.AppendLine("</tbody></table>");
        }
        sb.AppendLine("</div>");
        sb.AppendLine("</body>");
        sb.AppendLine("</html>");
        return sb.ToString();
    }
}

/// <summary>
/// Two-tier Office deliverable quality auditor:
/// Tier 1 performs pure .NET deterministic checks (OOXML validation, Excel formula minefields,
/// placeholder residue across DOCX/XLSX/PPTX, and PPTX EMU geometry overflow/collision).
/// Tier 2 orchestrates optional visual rendering with graceful HTML fallback.
/// </summary>
public sealed partial class OfficeDeliverableAuditor
{
    private const long DefaultSlideCx = 12192000L;
    private const long DefaultSlideCy = 6858000L;
    private const long EmuPerPoint = 12700L;
    private const long DefaultLeftRightInsetEmu = 91440L;
    private const long DefaultTopBottomInsetEmu = 45720L;
    private const int MaxOoxmlValidationErrors = 100;

    private static readonly HashSet<string> ExcelErrorTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "#REF!", "#DIV/0!", "#VALUE!", "#NAME?", "#N/A", "#NUM!", "#NULL!"
    };

    private static readonly HashSet<string> IdentifierHeaderTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "id", "ids", "idcard", "card", "cardno", "code", "no", "sku",
        "phone", "mobile", "tel", "telephone", "account", "acct",
        "invoice", "tracking", "ssn", "serial",
        "taxid", "taxno", "bankcard", "bankaccount", "orderno", "orderid"
    };

    private static readonly string[] CjkIdentifierKeywords =
    [
        "身份证", "卡号", "账号", "单号", "编码", "编号", "电话", "手机", "税号", "发票号", "发票代码"
    ];

    private static readonly HashSet<string> ModernExcelFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "XLOOKUP", "XMATCH", "FILTER", "UNIQUE", "SORT", "SORTBY", "SEQUENCE", "RANDARRAY",
        "LET", "LAMBDA", "MAP", "REDUCE", "SCAN", "MAKEARRAY", "BYROW", "BYCOL", "ISOMITTED",
        "TEXTJOIN", "TEXTSPLIT", "TEXTBEFORE", "TEXTAFTER", "IFS", "SWITCH", "MAXIFS", "MINIFS",
        "CONCAT", "ARRAYTOTEXT", "VALUETOTEXT", "VSTACK", "HSTACK", "TOCOL", "TOROW",
        "WRAPCOLS", "WRAPROWS", "TAKE", "DROP", "CHOOSECOLS", "CHOOSEROWS", "EXPAND",
        "IMAGE", "STOCKHISTORY", "GROUPBY", "PIVOTBY", "PERCENTOF", "REGEXTEST", "REGEXEXTRACT", "REGEXREPLACE"
    };

    private readonly IOfficeVisualRenderer _visualRenderer;
    private readonly OfficeAuditOptions _options;

    public OfficeDeliverableAuditor(IOfficeVisualRenderer? visualRenderer = null, OfficeAuditOptions? options = null)
    {
        _visualRenderer = visualRenderer ?? new DefaultOfficeVisualRenderer();
        _options = options ?? new OfficeAuditOptions();
    }

    [GeneratedRegex(@"\{\{[^}]+\}\}|【\s*(?:待填|请填写|待补充|占位)[^】]*】|\[\s*(?:TODO|TBD|PLACEHOLDER|待填)[^\]]*\]|\bLorem ipsum\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex PlaceholderRegex();

    [GeneratedRegex(@"^\s*[+-]?\d+(?:\.\d+)?E\+\d{2,}\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ScientificNotationTextRegex();

    [GeneratedRegex(@"\dE[+-]\d+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex FormattedScientificRegex();

    [GeneratedRegex(@"[A-Z]+(?=[A-Z][a-z])|[A-Z]?[a-z]+|[A-Z]+|[0-9]+", RegexOptions.Compiled)]
    private static partial Regex IdentifierTokenRegex();

    [GeneratedRegex(@"""(?:""""|[^""])*""|(?:_xlfn\.|_xlws\.)?([A-Za-z_][A-Za-z0-9_.]*)\s*\(", RegexOptions.Compiled)]
    private static partial Regex FormulaFunctionCallRegex();

    /// <summary>
    /// Tier 1 pure-.NET deterministic audit (<100ms typical, 0 LLM credits, 0 external dependencies).
    /// </summary>
    public OfficeAuditReport AuditTier1(string filePath, OfficeAuditPreSnapshot? preModifySnapshot = null)
    {
        var sw = Stopwatch.StartNew();
        var issues = new List<OfficeAuditIssue>();

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            issues.Add(new OfficeAuditIssue(
                "error",
                "OFFICE_FILE_NOT_FOUND",
                $"Office deliverable not found: '{filePath}'.",
                Location: filePath));
            sw.Stop();
            return BuildReport(filePath ?? string.Empty, issues, sw.ElapsedMilliseconds);
        }

        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        switch (ext)
        {
            case ".xlsx":
            case ".xlsm":
                if (ValidateOoxmlPackage(filePath, ext, issues))
                {
                    AuditExcel(filePath, preModifySnapshot, issues);
                }
                break;

            case ".docx":
            case ".docm":
                if (ValidateOoxmlPackage(filePath, ext, issues))
                {
                    AuditDocx(filePath, issues);
                }
                break;

            case ".pptx":
            case ".pptm":
                if (ValidateOoxmlPackage(filePath, ext, issues))
                {
                    AuditPptx(filePath, issues);
                }
                break;

            default:
                issues.Add(new OfficeAuditIssue(
                    "warning",
                    "UNSUPPORTED_OFFICE_FORMAT",
                    $"Tier 1 Office audit supports .xlsx, .xlsm, .docx, .docm, .pptx, and .pptm (got '{ext}').",
                    Location: filePath));
                break;
        }

        sw.Stop();
        return BuildReport(filePath, issues, sw.ElapsedMilliseconds);
    }

    public Task<OfficeAuditReport> AuditTier2VisualAsync(string filePath, CancellationToken ct)
        => AuditTier2VisualAsync(filePath, outputDirectory: null, preModifySnapshot: null, ct: ct);

    public async Task<OfficeAuditReport> AuditTier2VisualAsync(
        string filePath,
        string? outputDirectory = null,
        OfficeAuditPreSnapshot? preModifySnapshot = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var tier1 = AuditTier1(filePath, preModifySnapshot);

        OfficeVisualInspectionResult visual;
        try
        {
            visual = await _visualRenderer.RenderPreviewAsync(filePath, tier1, outputDirectory, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            visual = new OfficeVisualInspectionResult(
                RendererUsed: "fallback-error",
                PreviewArtifacts: Array.Empty<string>(),
                FallbackHtmlPath: null,
                Notes: $"Visual inspection renderer failed safely: {ex.Message}");
        }

        sw.Stop();
        return tier1 with
        {
            DurationMs = sw.ElapsedMilliseconds,
            VisualInspection = visual
        };
    }

    private static OfficeAuditReport BuildReport(
        string filePath,
        IReadOnlyList<OfficeAuditIssue> issues,
        long durationMs,
        OfficeVisualInspectionResult? visual = null)
    {
        var passed = !issues.Any(i => string.Equals(i.Severity, "error", StringComparison.OrdinalIgnoreCase));
        return new OfficeAuditReport(filePath, passed, issues, durationMs, visual);
    }

    private static bool ValidateOoxmlPackage(string filePath, string ext, List<OfficeAuditIssue> issues)
    {
        try
        {
            OpenXmlPackage package = ext switch
            {
                ".xlsx" or ".xlsm" => SpreadsheetDocument.Open(filePath, false, OfficeEngine.SafeOpenSettings),
                ".docx" or ".docm" => WordprocessingDocument.Open(filePath, false, OfficeEngine.SafeOpenSettings),
                ".pptx" or ".pptm" => PresentationDocument.Open(filePath, false, OfficeEngine.SafeOpenSettings),
                _ => throw new NotSupportedException($"Unsupported extension '{ext}'.")
            };

            using (package)
            {
                var validator = new OpenXmlValidator(FileFormatVersions.Office2021);
                var count = 0;
                foreach (var error in validator.Validate(package))
                {
                    if (count >= MaxOoxmlValidationErrors)
                    {
                        issues.Add(new OfficeAuditIssue(
                            "info",
                            "OOXML_VALIDATION_TRUNCATED",
                            $"Additional OOXML validation errors omitted beyond {MaxOoxmlValidationErrors}.",
                            Location: filePath));
                        break;
                    }

                    issues.Add(new OfficeAuditIssue(
                        "error",
                        "OOXML_VALIDATION_ERROR",
                        $"{error.ErrorType}: {error.Description}",
                        Location: error.Path?.XPath));
                    count++;
                }
            }

            return true;
        }
        catch (IOException ioEx) when (IsFileLockedException(ioEx))
        {
            issues.Add(new OfficeAuditIssue(
                "error",
                "OFFICE_FILE_LOCKED",
                $"Office file '{Path.GetFileName(filePath)}' is locked or in use by another process: {ioEx.Message}",
                Location: filePath));
            return false;
        }
        catch (Exception ex) when (ex is OpenXmlPackageException or InvalidDataException or FileFormatException or System.Xml.XmlException or IOException)
        {
            issues.Add(new OfficeAuditIssue(
                "error",
                "OOXML_CORRUPT_PACKAGE",
                $"Failed to open OOXML package '{Path.GetFileName(filePath)}': {ex.Message}",
                Location: filePath));
            return false;
        }
    }

    private static bool IsFileLockedException(IOException ex)
    {
        if (ex is EndOfStreamException or FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }

        const int hrSharingViolation = unchecked((int)0x80070020);
        const int hrLockViolation = unchecked((int)0x80070021);
        return ex.HResult == hrSharingViolation
            || ex.HResult == hrLockViolation
            || ex.Message.Contains("being used by another process", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("sharing violation", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("lock violation", StringComparison.OrdinalIgnoreCase);
    }

    private static void AuditExcel(string filePath, OfficeAuditPreSnapshot? preSnapshot, List<OfficeAuditIssue> issues)
    {
        XLWorkbook wb;
        try
        {
            wb = new XLWorkbook(filePath);
        }
        catch (IOException ioEx) when (IsFileLockedException(ioEx))
        {
            issues.Add(new OfficeAuditIssue(
                "error",
                "OFFICE_FILE_LOCKED",
                $"Office file '{Path.GetFileName(filePath)}' is locked or in use by another process: {ioEx.Message}",
                Location: filePath));
            return;
        }
        catch (Exception ex)
        {
            issues.Add(new OfficeAuditIssue(
                "error",
                "OOXML_CORRUPT_PACKAGE",
                $"ClosedXML failed to load workbook '{Path.GetFileName(filePath)}': {ex.Message}",
                Location: filePath));
            return;
        }

        using (wb)
        {
            if (preSnapshot is { FormulaCells.Count: > 0 })
            {
                CheckPreSnapshotFormulas(wb, preSnapshot, issues);
            }

            foreach (var ws in wb.Worksheets)
            {
                var columnHeaders = ExtractColumnHeaders(ws);
                foreach (var cell in ws.CellsUsed(XLCellsUsedOptions.Contents))
                {
                    var location = $"{ws.Name}!{cell.Address.ColumnLetter}{cell.Address.RowNumber}";
                    var hasFormula = cell.HasFormula;

                    XLCellValue val = default;
                    var evaluated = false;
                    try
                    {
                        val = cell.Value;
                        evaluated = true;
                    }
                    catch (Exception ex)
                    {
                        if (hasFormula && UsesModernExcelFunction(cell.FormulaA1) && !TryGetCachedError(cell, out _))
                        {
                            continue;
                        }

                        issues.Add(new OfficeAuditIssue(
                            "error",
                            "EXCEL_FORMULA_ERROR",
                            $"Formula evaluation threw at {location} ('={cell.FormulaA1}'): {ex.Message}",
                            Location: location));
                    }

                    if (!evaluated)
                    {
                        continue;
                    }

                    if (val.IsError)
                    {
                        var err = val.GetError();
                        if (hasFormula && err == XLError.NameNotRecognized && UsesModernExcelFunction(cell.FormulaA1))
                        {
                            if (TryGetCachedError(cell, out var cachedErr) && cachedErr != XLError.NameNotRecognized)
                            {
                                var cachedErrStr = MapXLError(cachedErr);
                                issues.Add(new OfficeAuditIssue(
                                    "error",
                                    "EXCEL_FORMULA_ERROR",
                                    $"Excel formula error {cachedErrStr} at {location} (formula: '={cell.FormulaA1}').",
                                    Location: location));
                            }
                            continue;
                        }

                        var errStr = MapXLError(err);
                        issues.Add(new OfficeAuditIssue(
                            "error",
                            "EXCEL_FORMULA_ERROR",
                            $"Excel formula error {errStr} at {location}" + (hasFormula ? $" (formula: '={cell.FormulaA1}')." : "."),
                            Location: location));
                        continue;
                    }

                    if (val.TryGetText(out var textValue))
                    {
                        var trimmed = textValue.Trim();
                        if (ExcelErrorTokens.Contains(trimmed))
                        {
                            issues.Add(new OfficeAuditIssue(
                                "error",
                                "EXCEL_FORMULA_ERROR",
                                $"Excel error value '{trimmed}' found at {location}.",
                                Location: location));
                            continue;
                        }

                        if (!hasFormula && trimmed.StartsWith('=') && trimmed.Length > 1 && !trimmed.All(c => c == '='))
                        {
                            issues.Add(new OfficeAuditIssue(
                                "error",
                                "EXCEL_FORMULA_AS_TEXT",
                                $"Cell {location} stores formula-like text '{trimmed}' as plain text instead of an evaluated formula.",
                                Location: location));
                        }

                        var header = columnHeaders.GetValueOrDefault(cell.Address.ColumnNumber, string.Empty);
                        if (!hasFormula && ScientificNotationTextRegex().IsMatch(trimmed))
                        {
                            var severity = IsIdentifierHeader(header) ? "error" : "warning";
                            issues.Add(new OfficeAuditIssue(
                                severity,
                                "EXCEL_LONG_NUMBER_SCIENTIFIC_RISK",
                                $"Cell {location} contains scientific-notation text '{trimmed}' that may represent a truncated long identifier.",
                                Location: location));
                        }

                        CheckPlaceholders(textValue, location, null, null, issues);
                    }
                    else if (val.IsNumber && !hasFormula)
                    {
                        var num = val.GetNumber();
                        var header = columnHeaders.GetValueOrDefault(cell.Address.ColumnNumber, string.Empty);
                        CheckNumericScientificRisk(cell, num, header, location, issues);
                    }
                }
            }
        }
    }

    private static bool UsesModernExcelFunction(string? formula)
    {
        if (string.IsNullOrWhiteSpace(formula))
        {
            return false;
        }

        foreach (Match match in FormulaFunctionCallRegex().Matches(formula))
        {
            if (!match.Groups[1].Success)
            {
                continue;
            }

            var funcName = match.Groups[1].Value;
            if (ModernExcelFunctions.Contains(funcName))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryGetCachedError(IXLCell cell, out XLError error)
    {
        try
        {
            var cached = cell.CachedValue;
            if (cached.IsError)
            {
                error = cached.GetError();
                return true;
            }
        }
        catch
        {
            // Ignore cached value read failure.
        }

        error = default;
        return false;
    }

    private static void CheckPreSnapshotFormulas(XLWorkbook wb, OfficeAuditPreSnapshot preSnapshot, List<OfficeAuditIssue> issues)
    {
        if (preSnapshot.IsFullRebuild)
        {
            return;
        }

        foreach (var (rawKey, originalFormula) in preSnapshot.FormulaCells)
        {
            if (string.IsNullOrWhiteSpace(rawKey))
            {
                continue;
            }

            var bangIdx = rawKey.LastIndexOf('!');
            if (bangIdx <= 0 || bangIdx >= rawKey.Length - 1)
            {
                continue;
            }

            var sheetName = rawKey[..bangIdx].Trim().Trim('\'');
            var cellAddress = rawKey[(bangIdx + 1)..].Trim();

            if (preSnapshot.IntentionallyDeletedSheets is not null &&
                preSnapshot.IntentionallyDeletedSheets.Contains(sheetName))
            {
                continue;
            }

            var lookupSheetName = sheetName;
            if (preSnapshot.IntentionallyRenamedSheets is not null &&
                preSnapshot.IntentionallyRenamedSheets.TryGetValue(sheetName, out var renamedTarget))
            {
                lookupSheetName = renamedTarget;
            }

            var ws = wb.Worksheets.FirstOrDefault(s => string.Equals(s.Name, lookupSheetName, StringComparison.OrdinalIgnoreCase));
            if (ws is null)
            {
                issues.Add(new OfficeAuditIssue(
                    "error",
                    "EXCEL_FORMULA_OVERWRITTEN",
                    $"Worksheet '{sheetName}' containing formula cell {rawKey} ('={originalFormula.TrimStart('=')}') was removed or renamed.",
                    Location: rawKey));
                continue;
            }

            try
            {
                var cell = ws.Cell(cellAddress);
                if (!cell.HasFormula)
                {
                    issues.Add(new OfficeAuditIssue(
                        "error",
                        "EXCEL_FORMULA_OVERWRITTEN",
                        $"Formula cell {rawKey} (previously '={originalFormula.TrimStart('=')}') was overwritten with non-formula value '{OfficeEngine.SafeGetCellFormattedString(cell)}'.",
                        Location: rawKey));
                }
            }
            catch
            {
                issues.Add(new OfficeAuditIssue(
                    "error",
                    "EXCEL_FORMULA_OVERWRITTEN",
                    $"Formula cell {rawKey} (previously '={originalFormula.TrimStart('=')}') could not be resolved after modification.",
                    Location: rawKey));
            }
        }
    }

    private static Dictionary<int, string> ExtractColumnHeaders(IXLWorksheet ws)
    {
        var headers = new Dictionary<int, string>();
        var firstRow = ws.FirstRowUsed();
        if (firstRow is null)
        {
            return headers;
        }

        foreach (var cell in firstRow.CellsUsed())
        {
            try
            {
                if (cell.Value.TryGetText(out var text) && !string.IsNullOrWhiteSpace(text))
                {
                    headers[cell.Address.ColumnNumber] = text.Trim();
                }
            }
            catch
            {
                // Ignore header evaluation errors.
            }
        }

        return headers;
    }

    private static void CheckNumericScientificRisk(
        IXLCell cell,
        double num,
        string header,
        string location,
        List<OfficeAuditIssue> issues)
    {
        if (!double.IsFinite(num))
        {
            return;
        }

        var absNum = Math.Abs(num);
        var format = cell.Style.NumberFormat.Format ?? string.Empty;
        var hasExplicitScientificFormat = format.Contains("E+", StringComparison.OrdinalIgnoreCase)
            || format.Contains("E-", StringComparison.OrdinalIgnoreCase);

        if (hasExplicitScientificFormat)
        {
            return;
        }

        var isDefaultOrGeneralFormat = string.IsNullOrWhiteSpace(format)
            || string.Equals(format, "General", StringComparison.OrdinalIgnoreCase);
        var formatted = string.Empty;
        try
        {
            formatted = cell.GetFormattedString();
        }
        catch
        {
            // Ignore formatting exceptions.
        }

        var displaysScientific = FormattedScientificRegex().IsMatch(formatted);
        var isIdentifierColumn = IsIdentifierHeader(header);
        var isLargeInteger = absNum >= 1e11 && Math.Abs(num - Math.Truncate(num)) < 1e-6;

        // IEEE-754 double only retains 15 decimal digits exactly; >= 1e15 integers lose trailing digits permanently.
        if (absNum >= 1e15 && isDefaultOrGeneralFormat)
        {
            issues.Add(new OfficeAuditIssue(
                "error",
                "EXCEL_LONG_NUMBER_SCIENTIFIC_RISK",
                $"Cell {location} stores {formatted} ({num:G17}) as numeric under General format (>= 15 digits), causing scientific notation and precision loss.",
                Location: location));
            return;
        }

        if (isIdentifierColumn && absNum >= 1e10)
        {
            issues.Add(new OfficeAuditIssue(
                "error",
                "EXCEL_LONG_NUMBER_SCIENTIFIC_RISK",
                $"Cell {location} under identifier column '{header}' stores numeric value {formatted} instead of text, risking scientific notation or leading-zero loss.",
                Location: location));
            return;
        }

        if (displaysScientific || (isLargeInteger && isDefaultOrGeneralFormat))
        {
            issues.Add(new OfficeAuditIssue(
                "warning",
                "EXCEL_LONG_NUMBER_SCIENTIFIC_RISK",
                $"Cell {location} stores long integer {formatted} as numeric under '{(string.IsNullOrWhiteSpace(format) ? "General" : format)}' format, risking scientific notation truncation.",
                Location: location));
        }
    }

    private static bool IsIdentifierHeader(string header)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return false;
        }

        foreach (var cjk in CjkIdentifierKeywords)
        {
            if (header.Contains(cjk, StringComparison.Ordinal))
            {
                return true;
            }
        }

        foreach (Match token in IdentifierTokenRegex().Matches(header))
        {
            if (IdentifierHeaderTokens.Contains(token.Value))
            {
                return true;
            }
        }

        return false;
    }

    private static string MapXLError(XLError error) => error switch
    {
        XLError.CellReference => "#REF!",
        XLError.DivisionByZero => "#DIV/0!",
        XLError.IncompatibleValue => "#VALUE!",
        XLError.NameNotRecognized => "#NAME?",
        XLError.NoValueAvailable => "#N/A",
        XLError.NumberInvalid => "#NUM!",
        XLError.NullValue => "#NULL!",
        _ => error.ToString()
    };

    private static void AuditDocx(string filePath, List<OfficeAuditIssue> issues)
    {
        using var doc = WordprocessingDocument.Open(filePath, false, OfficeEngine.SafeOpenSettings);
        var mainPart = doc.MainDocumentPart;
        if (mainPart is null)
        {
            return;
        }

        if (mainPart.Document?.Body is { } body)
        {
            ScanWordContainerPlaceholders(body, "body", issues);
        }

        var headerIndex = 1;
        foreach (var headerPart in mainPart.HeaderParts)
        {
            if (headerPart.Header is not null)
            {
                ScanWordContainerPlaceholders(headerPart.Header, $"header[{headerIndex}]", issues);
            }
            headerIndex++;
        }

        var footerIndex = 1;
        foreach (var footerPart in mainPart.FooterParts)
        {
            if (footerPart.Footer is not null)
            {
                ScanWordContainerPlaceholders(footerPart.Footer, $"footer[{footerIndex}]", issues);
            }
            footerIndex++;
        }
    }

    private static void ScanWordContainerPlaceholders(OpenXmlElement root, string baseLocation, List<OfficeAuditIssue> issues)
    {
        foreach (var paragraph in root.Descendants<W.Paragraph>())
        {
            var ownText = GetWordParagraphOwnText(paragraph);
            if (string.IsNullOrWhiteSpace(ownText))
            {
                continue;
            }

            var location = ClassifyWordParagraphLocation(paragraph, baseLocation);
            CheckPlaceholders(ownText, location, null, null, issues);
        }
    }

    private static string GetWordParagraphOwnText(W.Paragraph paragraph)
    {
        var sb = new StringBuilder();
        foreach (var text in paragraph.Descendants<W.Text>())
        {
            // Avoid double-counting paragraphs nested inside floating w:txbxContent textboxes.
            if (ReferenceEquals(text.Ancestors<W.Paragraph>().FirstOrDefault(), paragraph))
            {
                sb.Append(text.Text);
            }
        }
        return sb.ToString();
    }

    private static string ClassifyWordParagraphLocation(W.Paragraph paragraph, string baseLocation)
    {
        if (paragraph.Ancestors<W.TextBoxContent>().Any())
        {
            return $"{baseLocation}/textbox";
        }

        if (paragraph.Ancestors<W.Table>().Any())
        {
            return $"{baseLocation}/table";
        }

        return baseLocation;
    }

    private void AuditPptx(string filePath, List<OfficeAuditIssue> issues)
    {
        using var doc = PresentationDocument.Open(filePath, false, OfficeEngine.SafeOpenSettings);
        var presPart = doc.PresentationPart;
        var presentation = presPart?.Presentation;
        if (presPart is null || presentation is null)
        {
            return;
        }

        long slideCx = presentation.SlideSize?.Cx?.Value ?? DefaultSlideCx;
        long slideCy = presentation.SlideSize?.Cy?.Value ?? DefaultSlideCy;
        if (slideCx <= 0)
        {
            slideCx = DefaultSlideCx;
        }
        if (slideCy <= 0)
        {
            slideCy = DefaultSlideCy;
        }

        var slideIds = presentation.SlideIdList?.Elements<SlideId>().ToList();
        if (slideIds is null || slideIds.Count == 0)
        {
            return;
        }

        var slideNumber = 0;
        foreach (var sid in slideIds)
        {
            slideNumber++;
            if (string.IsNullOrWhiteSpace(sid.RelationshipId?.Value) ||
                presPart.GetPartById(sid.RelationshipId.Value) is not SlidePart slidePart)
            {
                continue;
            }

            var shapeTree = slidePart.Slide?.CommonSlideData?.ShapeTree;
            if (shapeTree is not null)
            {
                var boxes = new List<SlideVisualElement>();
                CollectSlideElements(
                    slidePart,
                    shapeTree,
                    slideNumber,
                    slideCx,
                    slideCy,
                    offsetX: 0.0,
                    offsetY: 0.0,
                    scaleX: 1.0,
                    scaleY: 1.0,
                    boxes,
                    issues);

                CheckSlideGeometry(slideNumber, slideCx, slideCy, boxes, issues);
            }

            var notesSlide = slidePart.NotesSlidePart?.NotesSlide;
            if (notesSlide is not null)
            {
                foreach (var para in notesSlide.Descendants<A.Paragraph>())
                {
                    var text = GetDrawingParagraphText(para);
                    CheckPlaceholders(text, $"slide={slideNumber} notes", slideNumber, null, issues);
                }
            }
        }
    }

    private void CollectSlideElements(
        SlidePart slidePart,
        OpenXmlCompositeElement container,
        int slideNumber,
        long slideCx,
        long slideCy,
        double offsetX,
        double offsetY,
        double scaleX,
        double scaleY,
        List<SlideVisualElement> boxes,
        List<OfficeAuditIssue> issues)
    {
        foreach (var child in container.ChildElements)
        {
            if (child is P.GroupShape group)
            {
                var (nextOffX, nextOffY, nextScaleX, nextScaleY) = ComposeGroupTransform(
                    group.GroupShapeProperties?.TransformGroup,
                    offsetX,
                    offsetY,
                    scaleX,
                    scaleY);

                CollectSlideElements(
                    slidePart,
                    group,
                    slideNumber,
                    slideCx,
                    slideCy,
                    nextOffX,
                    nextOffY,
                    nextScaleX,
                    nextScaleY,
                    boxes,
                    issues);
            }
            else if (child is P.Shape shape)
            {
                var nvPr = shape.NonVisualShapeProperties?.NonVisualDrawingProperties;
                var shapeId = nvPr?.Id?.Value.ToString(CultureInfo.InvariantCulture) ?? "0";
                var name = nvPr?.Name?.Value ?? string.Empty;
                var isHidden = nvPr?.Hidden?.Value == true;

                if (shape.TextBody is { } textBody)
                {
                    foreach (var para in textBody.Elements<A.Paragraph>())
                    {
                        var paraText = GetDrawingParagraphText(para);
                        CheckPlaceholders(paraText, $"slide={slideNumber}, shapeId={shapeId}", slideNumber, shapeId, issues);
                    }
                }

                var (effOffset, effExtents, effRotation) = ResolveShapeTransformWithLayout(slidePart, shape);
                if (!isHidden && TryMapTransform(effOffset, effExtents, effRotation, offsetX, offsetY, scaleX, scaleY, out var rect))
                {
                    if (!IsBackgroundElement(name, rect.Cx, rect.Cy, slideCx, slideCy))
                    {
                        var isDecorative = IsDecorativeOrCardShape(shape, name);
                        boxes.Add(new SlideVisualElement(shapeId, name, rect.X, rect.Y, rect.Cx, rect.Cy, rect.LocalCx, rect.LocalCy, shape, isDecorative));
                    }
                }
            }
            else if (child is P.Picture picture)
            {
                var nvPr = picture.NonVisualPictureProperties?.NonVisualDrawingProperties;
                var shapeId = nvPr?.Id?.Value.ToString(CultureInfo.InvariantCulture) ?? "0";
                var name = nvPr?.Name?.Value ?? string.Empty;
                var isHidden = nvPr?.Hidden?.Value == true;

                var xfrm = picture.ShapeProperties?.Transform2D;
                if (!isHidden && TryMapTransform(xfrm?.Offset, xfrm?.Extents, xfrm?.Rotation?.Value, offsetX, offsetY, scaleX, scaleY, out var rect))
                {
                    if (!IsBackgroundElement(name, rect.Cx, rect.Cy, slideCx, slideCy))
                    {
                        boxes.Add(new SlideVisualElement(shapeId, name, rect.X, rect.Y, rect.Cx, rect.Cy, rect.LocalCx, rect.LocalCy, null, IsDecorative: false));
                    }
                }
            }
            else if (child is P.GraphicFrame frame)
            {
                var nvPr = frame.NonVisualGraphicFrameProperties?.NonVisualDrawingProperties;
                var shapeId = nvPr?.Id?.Value.ToString(CultureInfo.InvariantCulture) ?? "0";
                var name = nvPr?.Name?.Value ?? string.Empty;
                var isHidden = nvPr?.Hidden?.Value == true;

                foreach (var para in frame.Descendants<A.Paragraph>())
                {
                    var paraText = GetDrawingParagraphText(para);
                    CheckPlaceholders(paraText, $"slide={slideNumber}, shapeId={shapeId}", slideNumber, shapeId, issues);
                }

                var xfrm = frame.Transform;
                if (!isHidden && TryMapTransform(xfrm?.Offset, xfrm?.Extents, xfrm?.Rotation?.Value, offsetX, offsetY, scaleX, scaleY, out var rect))
                {
                    if (!IsBackgroundElement(name, rect.Cx, rect.Cy, slideCx, slideCy))
                    {
                        boxes.Add(new SlideVisualElement(shapeId, name, rect.X, rect.Y, rect.Cx, rect.Cy, rect.LocalCx, rect.LocalCy, null, IsDecorative: false));
                    }
                }
            }
        }
    }

    private static (A.Offset? Offset, A.Extents? Extents, int? Rotation) ResolveShapeTransformWithLayout(
        SlidePart slidePart,
        P.Shape shape)
    {
        var xfrm = shape.ShapeProperties?.Transform2D;
        var offset = xfrm?.Offset;
        var extents = xfrm?.Extents;
        var rotation = xfrm?.Rotation?.Value;

        if (offset is not null && extents is not null)
        {
            return (offset, extents, rotation);
        }

        var ph = shape.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties?.PlaceholderShape;
        if (ph is null)
        {
            return (offset, extents, rotation);
        }

        var layoutTree = slidePart.SlideLayoutPart?.SlideLayout?.CommonSlideData?.ShapeTree;
        var masterTree = slidePart.SlideLayoutPart?.SlideMasterPart?.SlideMaster?.CommonSlideData?.ShapeTree;
        var inherited = FindMatchingPlaceholderTransform(layoutTree, ph)
            ?? FindMatchingPlaceholderTransform(masterTree, ph);

        if (inherited is not null)
        {
            offset ??= inherited.Offset;
            extents ??= inherited.Extents;
            rotation ??= inherited.Rotation?.Value;
        }

        return (offset, extents, rotation);
    }

    private static A.Transform2D? FindMatchingPlaceholderTransform(ShapeTree? tree, PlaceholderShape targetPh)
    {
        if (tree is null)
        {
            return null;
        }

        var targetIndex = targetPh.Index?.Value;
        var targetType = targetPh.Type?.Value;
        P.Shape? typeFallback = null;

        foreach (var candidate in tree.Descendants<P.Shape>())
        {
            var cPh = candidate.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties?.PlaceholderShape;
            if (cPh is null)
            {
                continue;
            }

            if (targetIndex.HasValue && cPh.Index?.Value == targetIndex.Value)
            {
                return candidate.ShapeProperties?.Transform2D;
            }

            if (typeFallback is null && targetType.HasValue && cPh.Type?.Value == targetType.Value)
            {
                typeFallback = candidate;
            }
        }

        return typeFallback?.ShapeProperties?.Transform2D;
    }

    private static bool IsDecorativeOrCardShape(P.Shape shape, string name)
    {
        if (name.Contains("Background", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Backdrop", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith("Bg", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Divider", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("AccentBar", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("AccentStripe", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var hasVisibleText = shape.TextBody?.Elements<A.Paragraph>()
            .Any(p => !string.IsNullOrWhiteSpace(GetDrawingParagraphText(p))) ?? false;
        return !hasVisibleText;
    }

    private static (double OffsetX, double OffsetY, double ScaleX, double ScaleY) ComposeGroupTransform(
        A.TransformGroup? xfrm,
        double offsetX,
        double offsetY,
        double scaleX,
        double scaleY)
    {
        if (xfrm?.Offset is null || xfrm.Extents is null)
        {
            return (offsetX, offsetY, scaleX, scaleY);
        }

        double gx = xfrm.Offset.X?.Value ?? 0L;
        double gy = xfrm.Offset.Y?.Value ?? 0L;
        double gcx = xfrm.Extents.Cx?.Value ?? 0L;
        double gcy = xfrm.Extents.Cy?.Value ?? 0L;

        double chOffX = xfrm.ChildOffset?.X?.Value ?? 0L;
        double chOffY = xfrm.ChildOffset?.Y?.Value ?? 0L;
        double chCx = xfrm.ChildExtents?.Cx?.Value ?? gcx;
        double chCy = xfrm.ChildExtents?.Cy?.Value ?? gcy;

        double groupScaleX = (gcx > 0 && chCx > 0) ? gcx / chCx : 1.0;
        double groupScaleY = (gcy > 0 && chCy > 0) ? gcy / chCy : 1.0;

        double newScaleX = scaleX * groupScaleX;
        double newScaleY = scaleY * groupScaleY;
        double newOffsetX = offsetX + (gx - chOffX * groupScaleX) * scaleX;
        double newOffsetY = offsetY + (gy - chOffY * groupScaleY) * scaleY;

        return (newOffsetX, newOffsetY, newScaleX, newScaleY);
    }

    private static bool TryMapTransform(
        A.Offset? offset,
        A.Extents? extents,
        int? rotationSixtyThousandthsDeg,
        double offsetX,
        double offsetY,
        double scaleX,
        double scaleY,
        out (double X, double Y, double Cx, double Cy, double LocalCx, double LocalCy) rect)
    {
        if (offset is null || extents is null)
        {
            rect = default;
            return false;
        }

        double localX = offset.X?.Value ?? 0L;
        double localY = offset.Y?.Value ?? 0L;
        double localCx = extents.Cx?.Value ?? 0L;
        double localCy = extents.Cy?.Value ?? 0L;

        double mappedX = offsetX + localX * scaleX;
        double mappedY = offsetY + localY * scaleY;
        double mappedCx = localCx * scaleX;
        double mappedCy = localCy * scaleY;

        if (rotationSixtyThousandthsDeg is int rot && rot != 0)
        {
            double angleRad = (rot / 60000.0) * (Math.PI / 180.0);
            double cos = Math.Abs(Math.Cos(angleRad));
            double sin = Math.Abs(Math.Sin(angleRad));
            double rotCx = mappedCx * cos + mappedCy * sin;
            double rotCy = mappedCx * sin + mappedCy * cos;
            double centerX = mappedX + mappedCx / 2.0;
            double centerY = mappedY + mappedCy / 2.0;
            rect = (centerX - rotCx / 2.0, centerY - rotCy / 2.0, rotCx, rotCy, mappedCx, mappedCy);
            return true;
        }

        rect = (mappedX, mappedY, mappedCx, mappedCy, mappedCx, mappedCy);
        return true;
    }

    private static bool IsBackgroundElement(string name, double cx, double cy, long slideCx, long slideCy)
    {
        if (string.Equals(name, "Background", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "Bg", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("Background", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "SlideBackground", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        double slideArea = (double)slideCx * slideCy;
        return slideArea > 0 && (cx * cy) / slideArea >= 0.90;
    }

    private void CheckSlideGeometry(
        int slideNumber,
        long slideCx,
        long slideCy,
        List<SlideVisualElement> boxes,
        List<OfficeAuditIssue> issues)
    {
        var tol = _options.SlideBoundsToleranceEmu;

        // 1. Out-of-bounds & Text Overflow Risk
        foreach (var el in boxes)
        {
            if (el.X < -tol || el.Y < -tol || el.X + el.Cx > slideCx + tol || el.Y + el.Cy > slideCy + tol)
            {
                issues.Add(new OfficeAuditIssue(
                    "error",
                    "SLIDE_OUT_OF_BOUNDS",
                    $"Shape '{el.Name}' (shapeId={el.ShapeId}) on slide {slideNumber} exceeds slide bounds ({slideCx}x{slideCy} EMU): x={Math.Round(el.X)}, y={Math.Round(el.Y)}, cx={Math.Round(el.Cx)}, cy={Math.Round(el.Cy)}.",
                    Location: $"slide={slideNumber}, shapeId={el.ShapeId}",
                    SlideOrPage: slideNumber,
                    ShapeId: el.ShapeId));
            }

            if (el.Shape?.TextBody is { } textBody)
            {
                CheckShapeTextOverflow(slideNumber, el, textBody, issues);
            }
        }

        // 2. Pairwise AABB Overlap (IoM = interArea / min(areaA, areaB) > 0.05), skipping decorative/card background shapes
        for (var i = 0; i < boxes.Count; i++)
        {
            var a = boxes[i];
            if (a.IsDecorative || a.Area <= 0)
            {
                continue;
            }

            for (var j = i + 1; j < boxes.Count; j++)
            {
                var b = boxes[j];
                if (b.IsDecorative || b.Area <= 0)
                {
                    continue;
                }

                var ix1 = Math.Max(a.X, b.X);
                var iy1 = Math.Max(a.Y, b.Y);
                var ix2 = Math.Min(a.X + a.Cx, b.X + b.Cx);
                var iy2 = Math.Min(a.Y + a.Cy, b.Y + b.Cy);

                if (ix2 <= ix1 || iy2 <= iy1)
                {
                    continue;
                }

                var interArea = (ix2 - ix1) * (iy2 - iy1);
                var minArea = Math.Min(a.Area, b.Area);
                var iom = interArea / minArea;

                if (iom > _options.ElementOverlapIomThreshold)
                {
                    var pct = Math.Round(iom * 100.0, 1);
                    issues.Add(new OfficeAuditIssue(
                        "error",
                        "ELEMENT_OVERLAP",
                        $"Elements shapeId={a.ShapeId} ('{a.Name}') and shapeId={b.ShapeId} ('{b.Name}') overlap on slide {slideNumber} (IoM={pct.ToString("0.0", CultureInfo.InvariantCulture)}%).",
                        Location: $"slide={slideNumber}, shapeIds={a.ShapeId},{b.ShapeId}",
                        SlideOrPage: slideNumber,
                        ShapeId: $"{a.ShapeId},{b.ShapeId}"));
                }
            }
        }
    }

    private void CheckShapeTextOverflow(
        int slideNumber,
        SlideVisualElement el,
        P.TextBody textBody,
        List<OfficeAuditIssue> issues)
    {
        var bodyPr = textBody.BodyProperties;
        if (bodyPr?.GetFirstChild<A.NormalAutoFit>() is not null ||
            bodyPr?.GetFirstChild<A.ShapeAutoFit>() is not null)
        {
            return;
        }

        var paragraphs = textBody.Elements<A.Paragraph>().ToList();
        if (paragraphs.Count == 0)
        {
            return;
        }

        var hasAnyVisibleText = paragraphs.Any(p => !string.IsNullOrWhiteSpace(GetDrawingParagraphText(p)));
        if (!hasAnyVisibleText)
        {
            return;
        }

        long lIns = bodyPr?.LeftInset?.Value ?? DefaultLeftRightInsetEmu;
        long rIns = bodyPr?.RightInset?.Value ?? DefaultLeftRightInsetEmu;
        long tIns = bodyPr?.TopInset?.Value ?? DefaultTopBottomInsetEmu;
        long bIns = bodyPr?.BottomInset?.Value ?? DefaultTopBottomInsetEmu;

        double innerW = el.LocalCx - lIns - rIns;
        double innerH = el.LocalCy - tIns - bIns;

        if (innerW <= 0 || innerH <= 0)
        {
            issues.Add(new OfficeAuditIssue(
                "error",
                "TEXT_OVERFLOW_RISK",
                $"TEXT_OVERFLOW_RISK(slide={slideNumber}, shapeId={el.ShapeId}, overflowPct=100.0%) - shape inner text box has non-positive dimensions.",
                Location: $"slide={slideNumber}, shapeId={el.ShapeId}",
                SlideOrPage: slideNumber,
                ShapeId: el.ShapeId,
                OverflowPercent: 100.0));
            return;
        }

        double estimatedHeight = 0.0;
        foreach (var para in paragraphs)
        {
            var fontPt = ResolveParagraphFontSizePt(para);
            double fontEmu = fontPt * EmuPerPoint;
            double lineHeightEmu = ResolveLineHeightEmu(para, fontEmu);
            var spaceBeforeEl = para.ParagraphProperties?.GetFirstChild<A.SpaceBefore>();
            var spaceAfterEl = para.ParagraphProperties?.GetFirstChild<A.SpaceAfter>();
            double spaceBefore = ResolveParagraphSpacingEmu(
                spaceBeforeEl?.GetFirstChild<A.SpacingPoints>(),
                spaceBeforeEl?.GetFirstChild<A.SpacingPercent>(),
                fontEmu);
            double spaceAfter = ResolveParagraphSpacingEmu(
                spaceAfterEl?.GetFirstChild<A.SpacingPoints>(),
                spaceAfterEl?.GetFirstChild<A.SpacingPercent>(),
                fontEmu);

            var text = GetDrawingParagraphText(para);
            int wrappedLines;
            if (string.IsNullOrEmpty(text))
            {
                wrappedLines = 1;
            }
            else
            {
                wrappedLines = 0;
                var segments = text.Split('\n');
                foreach (var segment in segments)
                {
                    if (segment.Length == 0)
                    {
                        wrappedLines += 1;
                        continue;
                    }

                    double segWidth = 0.0;
                    foreach (var ch in segment)
                    {
                        segWidth += IsCjkOrWideChar(ch) ? fontEmu * 1.02 : fontEmu * 0.58;
                    }

                    wrappedLines += Math.Max(1, (int)Math.Ceiling(segWidth / innerW));
                }
            }

            estimatedHeight += spaceBefore + wrappedLines * lineHeightEmu + spaceAfter;
        }

        if (estimatedHeight > 1.05 * innerH)
        {
            var overflowPct = Math.Round((estimatedHeight - innerH) / innerH * 100.0, 1);
            var severity = overflowPct > _options.TextOverflowErrorThresholdPercent ? "error" : "warning";
            issues.Add(new OfficeAuditIssue(
                severity,
                "TEXT_OVERFLOW_RISK",
                $"TEXT_OVERFLOW_RISK(slide={slideNumber}, shapeId={el.ShapeId}, overflowPct={overflowPct.ToString("0.0", CultureInfo.InvariantCulture)}%)",
                Location: $"slide={slideNumber}, shapeId={el.ShapeId}",
                SlideOrPage: slideNumber,
                ShapeId: el.ShapeId,
                OverflowPercent: overflowPct));
        }
    }

    private static double ResolveParagraphFontSizePt(A.Paragraph para)
    {
        double? maxRunPt = null;
        foreach (var run in para.Elements<A.Run>())
        {
            if (run.RunProperties?.FontSize?.Value is int hundredthsPt && hundredthsPt > 0)
            {
                var pt = hundredthsPt / 100.0;
                maxRunPt = maxRunPt.HasValue ? Math.Max(maxRunPt.Value, pt) : pt;
            }
        }

        if (maxRunPt.HasValue)
        {
            return maxRunPt.Value;
        }

        var defaultRunPt = para.ParagraphProperties?.GetFirstChild<A.DefaultRunProperties>()?.FontSize?.Value;
        if (defaultRunPt is int defHundredths && defHundredths > 0)
        {
            return defHundredths / 100.0;
        }

        return 18.0;
    }

    private static double ResolveLineHeightEmu(A.Paragraph para, double fontEmu)
    {
        var lineSpacing = para.ParagraphProperties?.GetFirstChild<A.LineSpacing>();
        var pct = lineSpacing?.GetFirstChild<A.SpacingPercent>()?.Val?.Value;
        if (pct is int pctVal && pctVal > 0)
        {
            return fontEmu * (pctVal / 100000.0);
        }

        var pts = lineSpacing?.GetFirstChild<A.SpacingPoints>()?.Val?.Value;
        if (pts is int ptsVal && ptsVal > 0)
        {
            return (ptsVal / 100.0) * EmuPerPoint;
        }

        return fontEmu * 1.2;
    }

    private static double ResolveParagraphSpacingEmu(
        A.SpacingPoints? spacingPoints,
        A.SpacingPercent? spacingPercent,
        double fontEmu)
    {
        if (spacingPoints?.Val?.Value is int pts && pts > 0)
        {
            return (pts / 100.0) * EmuPerPoint;
        }

        if (spacingPercent?.Val?.Value is int pct && pct > 0)
        {
            return fontEmu * (pct / 100000.0);
        }

        return 0.0;
    }

    private static bool IsCjkOrWideChar(char ch)
        => (ch >= '\u4E00' && ch <= '\u9FFF')
           || (ch >= '\u3400' && ch <= '\u4DBF')
           || (ch >= '\u3000' && ch <= '\u303F')
           || (ch >= '\uFF00' && ch <= '\uFFEF')
           || (ch >= '\uAC00' && ch <= '\uD7AF');

    private static string GetDrawingParagraphText(A.Paragraph paragraph)
    {
        var sb = new StringBuilder();
        foreach (var child in paragraph.ChildElements)
        {
            switch (child)
            {
                case A.Run run:
                    foreach (var t in run.Elements<A.Text>())
                    {
                        sb.Append(t.Text);
                    }
                    break;
                case A.Field field:
                    foreach (var t in field.Elements<A.Text>())
                    {
                        sb.Append(t.Text);
                    }
                    break;
                case A.Break:
                    sb.Append('\n');
                    break;
            }
        }
        return sb.ToString();
    }

    private static void CheckPlaceholders(
        string? text,
        string location,
        int? slideOrPage,
        string? shapeId,
        List<OfficeAuditIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var match = PlaceholderRegex().Match(text);
        if (match.Success)
        {
            issues.Add(new OfficeAuditIssue(
                "error",
                "PLACEHOLDER_RESIDUE",
                $"Unfilled placeholder residue '{match.Value}' found at {location}.",
                Location: location,
                SlideOrPage: slideOrPage,
                ShapeId: shapeId));
        }
    }

    private sealed record SlideVisualElement(
        string ShapeId,
        string Name,
        double X,
        double Y,
        double Cx,
        double Cy,
        double LocalCx,
        double LocalCy,
        P.Shape? Shape,
        bool IsDecorative)
    {
        public double Area => Cx > 0 && Cy > 0 ? Cx * Cy : 0.0;
    }
}
