using System.Text.Json;
using WorkFunny.Engine.Office;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Hooks;

/// <summary>
/// Dual-use built-in InProcess Office deliverable quality hooks (PostToolUse Tier 1 audit).
/// </summary>
public static class BuiltInOfficeHooks
{
    public const string ExcelIntegrityAuditId = "builtin.office.excel-integrity-audit";
    public const string DocxPptxQualityAuditId = "builtin.office.docx-pptx-quality-audit";

    public static IReadOnlyList<HookDefinition> CreateDefinitions(
        OfficeDeliverableAuditor? auditor = null,
        Func<HookContext, OfficeAuditPreSnapshot?>? preSnapshotProvider = null)
    {
        var sharedAuditor = auditor ?? new OfficeDeliverableAuditor();
        return
        [
            new HookDefinition
            {
                Id = ExcelIntegrityAuditId,
                Event = HookEvent.PostToolUse,
                Matcher = "office_write|office_update_excel",
                ExecutorKind = HookExecutorKind.InProcess,
                FailurePolicy = HookFailurePolicy.FailOpenWithWarning,
                Handler = new ExcelIntegrityAuditHook(sharedAuditor, preSnapshotProvider)
            },
            new HookDefinition
            {
                Id = DocxPptxQualityAuditId,
                Event = HookEvent.PostToolUse,
                Matcher = "office_write|office_update_docx|office_update_pptx",
                ExecutorKind = HookExecutorKind.InProcess,
                FailurePolicy = HookFailurePolicy.FailOpenWithWarning,
                Handler = new DocxPptxQualityAuditHook(sharedAuditor)
            }
        ];
    }

    internal static string? ResolveOfficeTargetPath(HookContext context)
    {
        string? resolvedTarget = null;
        if (!string.IsNullOrWhiteSpace(context.Target))
        {
            resolvedTarget = ResolveAgainstWorkspace(context.WorkspaceRoot, context.Target);
            if (Path.IsPathFullyQualified(context.Target.Trim()) && File.Exists(resolvedTarget))
            {
                return resolvedTarget;
            }
        }

        string? firstArgCandidate = null;
        var args = context.TryParseArgumentsElement();
        if (args is { ValueKind: JsonValueKind.Object } obj)
        {
            foreach (var propName in new[] { "outputPath", "path", "filePath", "file_path", "targetPath" })
            {
                if (obj.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.String)
                {
                    var raw = prop.GetString();
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        var candidate = ResolveAgainstWorkspace(context.WorkspaceRoot, raw);
                        firstArgCandidate ??= candidate;
                        if (File.Exists(candidate))
                        {
                            return candidate;
                        }
                    }
                }
            }
        }

        return firstArgCandidate ?? resolvedTarget;
    }

    internal static string ResolveAgainstWorkspace(string workspaceRoot, string path)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            return Path.GetFullPath(path);
        }

        return WorkspaceFileTools.ResolvePath(workspaceRoot, path);
    }

    internal static HookExecutionResult BuildHookResult(
        string hookId,
        string filePath,
        OfficeAuditReport report)
    {
        if (report.Issues.Count == 0)
        {
            return HookExecutionResult.None(hookId);
        }

        var diagnostics = report.Issues
            .Select(i => new HookDiagnostic(
                hookId,
                i.Severity,
                i.Code,
                i.Message,
                filePath))
            .ToList();

        var errorIssues = report.Issues
            .Where(i => string.Equals(i.Severity, "error", StringComparison.OrdinalIgnoreCase))
            .ToList();

        string? additionalContext = null;
        if (errorIssues.Count > 0)
        {
            var topErrors = string.Join("; ", errorIssues.Take(5).Select(e => $"[{e.Code}] {e.Message}"));
            var suffix = errorIssues.Count > 5 ? $" (+{errorIssues.Count - 5} more error(s))" : string.Empty;
            additionalContext = $"Office Tier-1 audit detected {errorIssues.Count} error(s) in '{filePath}': {topErrors}{suffix}. Please inspect and fix these issues before final delivery.";
        }
        else
        {
            var topWarnings = string.Join("; ", report.Issues.Take(5).Select(w => $"[{w.Code}] {w.Message}"));
            additionalContext = $"Office Tier-1 audit reported {report.Issues.Count} warning/info finding(s) in '{filePath}': {topWarnings}";
        }

        return HookExecutionResult.None(hookId, additionalContext, diagnostics);
    }
}

public sealed class ExcelIntegrityAuditHook : IHookHandler
{
    private readonly OfficeDeliverableAuditor _auditor;
    private readonly Func<HookContext, OfficeAuditPreSnapshot?>? _preSnapshotProvider;

    public ExcelIntegrityAuditHook(
        OfficeDeliverableAuditor? auditor = null,
        Func<HookContext, OfficeAuditPreSnapshot?>? preSnapshotProvider = null)
    {
        _auditor = auditor ?? new OfficeDeliverableAuditor();
        _preSnapshotProvider = preSnapshotProvider;
    }

    public string HookId => BuiltInOfficeHooks.ExcelIntegrityAuditId;

    public Task<HookExecutionResult> ExecuteAsync(HookContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (context.ToolSucceeded == false)
        {
            return Task.FromResult(HookExecutionResult.None(HookId));
        }

        var filePath = BuiltInOfficeHooks.ResolveOfficeTargetPath(context);
        var ext = Path.GetExtension(filePath);
        if (string.IsNullOrWhiteSpace(filePath) ||
            !File.Exists(filePath) ||
            (!string.Equals(ext, ".xlsx", StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(ext, ".xlsm", StringComparison.OrdinalIgnoreCase)))
        {
            return Task.FromResult(HookExecutionResult.None(HookId));
        }

        var preSnapshot = ResolvePreSnapshot(context);
        var report = _auditor.AuditTier1(filePath, preSnapshot);
        return Task.FromResult(BuiltInOfficeHooks.BuildHookResult(HookId, filePath, report));
    }

    private OfficeAuditPreSnapshot? ResolvePreSnapshot(HookContext context)
    {
        var snap = _preSnapshotProvider?.Invoke(context);
        if (snap is null && context.Metadata is not null)
        {
            foreach (var key in new[] { "OfficeAuditPreSnapshot", "preModifySnapshot", "officePreSnapshot" })
            {
                if (context.Metadata.TryGetValue(key, out var val))
                {
                    if (val is OfficeAuditPreSnapshot typed)
                    {
                        snap = typed;
                        break;
                    }

                    if (val is IReadOnlyDictionary<string, string> dict)
                    {
                        snap = new OfficeAuditPreSnapshot(dict);
                        break;
                    }
                }
            }
        }

        if (snap is null)
        {
            return null;
        }

        if (string.Equals(context.ToolName, "office_write", StringComparison.OrdinalIgnoreCase))
        {
            return snap with { IsFullRebuild = true };
        }

        if (string.Equals(context.ToolName, "office_update_excel", StringComparison.OrdinalIgnoreCase))
        {
            var args = context.TryParseArgumentsElement();
            if (args is { ValueKind: JsonValueKind.Object } obj &&
                obj.TryGetProperty("sheetOps", out var opsEl) &&
                opsEl.ValueKind == JsonValueKind.Array)
            {
                HashSet<string>? deleted = null;
                Dictionary<string, string>? renamed = null;
                string? defaultSheet = obj.TryGetProperty("sheetName", out var snEl) && snEl.ValueKind == JsonValueKind.String
                    ? snEl.GetString()
                    : null;

                foreach (var item in opsEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var action = item.TryGetProperty("action", out var actEl) && actEl.ValueKind == JsonValueKind.String
                        ? actEl.GetString()?.Trim().ToLowerInvariant()
                        : null;
                    var sheetName = item.TryGetProperty("sheetName", out var sEl) && sEl.ValueKind == JsonValueKind.String
                        ? sEl.GetString()?.Trim()
                        : null;
                    var srcName = item.TryGetProperty("sourceSheetName", out var srcEl) && srcEl.ValueKind == JsonValueKind.String
                        ? srcEl.GetString()?.Trim()
                        : null;
                    var newName = item.TryGetProperty("newSheetName", out var newEl) && newEl.ValueKind == JsonValueKind.String
                        ? newEl.GetString()?.Trim()
                        : null;

                    if (action == "delete" && !string.IsNullOrWhiteSpace(sheetName))
                    {
                        deleted ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        deleted.Add(sheetName);
                    }
                    else if (action == "rename")
                    {
                        var from = !string.IsNullOrWhiteSpace(srcName) ? srcName : (!string.IsNullOrWhiteSpace(sheetName) ? sheetName : defaultSheet?.Trim());
                        var to = !string.IsNullOrWhiteSpace(newName) ? newName : (!string.IsNullOrWhiteSpace(srcName) ? sheetName : null);
                        if (!string.IsNullOrWhiteSpace(from) && !string.IsNullOrWhiteSpace(to))
                        {
                            renamed ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            renamed[from] = to;
                        }
                    }
                }

                if (deleted is not null || renamed is not null)
                {
                    return snap with
                    {
                        IntentionallyDeletedSheets = deleted,
                        IntentionallyRenamedSheets = renamed
                    };
                }
            }
        }

        return snap;
    }
}

public sealed class DocxPptxQualityAuditHook : IHookHandler
{
    private readonly OfficeDeliverableAuditor _auditor;

    public DocxPptxQualityAuditHook(OfficeDeliverableAuditor? auditor = null)
    {
        _auditor = auditor ?? new OfficeDeliverableAuditor();
    }

    public string HookId => BuiltInOfficeHooks.DocxPptxQualityAuditId;

    public Task<HookExecutionResult> ExecuteAsync(HookContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (context.ToolSucceeded == false)
        {
            return Task.FromResult(HookExecutionResult.None(HookId));
        }

        var filePath = BuiltInOfficeHooks.ResolveOfficeTargetPath(context);
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return Task.FromResult(HookExecutionResult.None(HookId));
        }

        var ext = Path.GetExtension(filePath);
        if (!string.Equals(ext, ".docx", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(ext, ".docm", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(ext, ".pptx", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(ext, ".pptm", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(HookExecutionResult.None(HookId));
        }

        var report = _auditor.AuditTier1(filePath);
        return Task.FromResult(BuiltInOfficeHooks.BuildHookResult(HookId, filePath, report));
    }
}
