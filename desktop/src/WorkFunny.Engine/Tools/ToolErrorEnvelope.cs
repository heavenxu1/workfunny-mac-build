using System.Text;
using System.Text.Json;

namespace WorkFunny.Engine.Tools;

public enum ToolErrorCode
{
    SCHEMA_VALIDATION,
    FILE_NOT_FOUND,
    READ_BEFORE_EDIT_REQUIRED,
    STALE_FILE_MTIME,
    TARGET_NOT_FOUND,
    TARGET_NOT_UNIQUE,
    OFFICE_ANCHOR_NOT_FOUND,
    OFFICE_QA_BLOCKED,
    DYNAMIC_PAGE_REQUIRES_BROWSER,
    PERMISSION_DENIED,
    TRANSIENT_IO,
    MCP_UNAVAILABLE
}

public sealed class ToolExecutionException : Exception
{
    public ToolExecutionException(
        ToolErrorCode errorCode,
        bool retryable,
        string summary,
        string? diagnostics = null,
        string? nextAction = null,
        Exception? innerException = null)
        : base(summary, innerException)
    {
        ErrorCode = errorCode;
        Retryable = retryable;
        Summary = string.IsNullOrWhiteSpace(summary) ? errorCode.ToString() : summary.Trim();
        Diagnostics = string.IsNullOrWhiteSpace(diagnostics) ? null : diagnostics.Trim();
        NextAction = string.IsNullOrWhiteSpace(nextAction) ? null : nextAction.Trim();
    }

    public ToolErrorCode ErrorCode { get; }
    public bool Retryable { get; }
    public string Summary { get; }
    public string? Diagnostics { get; }
    public string? NextAction { get; }

    public string ToEnvelopeText()
    {
        var sb = new StringBuilder(256);
        sb.AppendLine("[TOOL_ERROR]");
        sb.Append("code: ").AppendLine(ErrorCode.ToString());
        sb.Append("retryable: ").AppendLine(Retryable ? "true" : "false");
        sb.Append("summary: ").AppendLine(Summary);
        if (!string.IsNullOrWhiteSpace(Diagnostics))
        {
            sb.Append("diagnostics: ").AppendLine(Diagnostics);
        }

        if (!string.IsNullOrWhiteSpace(NextAction))
        {
            sb.Append("nextAction: ").AppendLine(NextAction);
        }

        return sb.ToString().TrimEnd();
    }
}

public static class ToolErrorEnvelope
{
    private const int MaxCandidateEntries = 500;
    private const int TopSuggestionsLimit = 5;

    private static readonly HashSet<string> OfficeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".xlsx", ".xlsm", ".docx", ".docm", ".pptx", ".pptm", ".pdf"
    };

    public static ToolExecutionException FromException(string toolName, Exception ex, string? targetPath = null)
    {
        ArgumentNullException.ThrowIfNull(ex);

        if (ex is ToolExecutionException tee)
        {
            return tee;
        }

        var safeTool = string.IsNullOrWhiteSpace(toolName) ? "tool" : toolName.Trim();

        switch (ex)
        {
            case FileNotFoundException fnf:
            {
                var path = !string.IsNullOrWhiteSpace(targetPath) ? targetPath : fnf.FileName;
                var suggestions = FindSimilarNames(path, includeFiles: true, includeDirectories: false);
                var diag = suggestions.Count > 0
                    ? $"Missing path: '{path ?? "(unknown)"}'. Similar files in directory: {string.Join(", ", suggestions)}"
                    : $"Missing path: '{path ?? fnf.Message}'.";
                return new ToolExecutionException(
                    ToolErrorCode.FILE_NOT_FOUND,
                    retryable: true,
                    summary: $"File not found during '{safeTool}': {fnf.Message}",
                    diagnostics: diag,
                    nextAction: suggestions.Count > 0
                        ? "Retry with one of the suggested similar filenames or call find_files to verify the exact path."
                        : "Call find_files or list_dir to locate the exact file path before retrying.",
                    innerException: ex);
            }

            case DirectoryNotFoundException dnf:
            {
                var suggestions = FindSimilarNames(targetPath, includeFiles: true, includeDirectories: true);
                var diag = suggestions.Count > 0
                    ? $"Missing directory: '{targetPath ?? "(unknown)"}'. Nearby entries: {string.Join(", ", suggestions)}"
                    : $"Missing directory: '{targetPath ?? dnf.Message}'.";
                return new ToolExecutionException(
                    ToolErrorCode.FILE_NOT_FOUND,
                    retryable: true,
                    summary: $"Directory or path not found during '{safeTool}': {dnf.Message}",
                    diagnostics: diag,
                    nextAction: "Call list_dir or find_files from the workspace root to confirm the directory structure.",
                    innerException: ex);
            }

            case UnauthorizedAccessException uae:
                return new ToolExecutionException(
                    ToolErrorCode.PERMISSION_DENIED,
                    retryable: false,
                    summary: $"Permission denied in '{safeTool}': {uae.Message}",
                    diagnostics: string.IsNullOrWhiteSpace(targetPath) ? null : $"Blocked path: {targetPath}",
                    nextAction: "Do not retry the same restricted path. Ask the user for permission or work within allowed workspace paths.",
                    innerException: ex);

            case IOException ioEx:
            {
                var isSharingViolation = IsSharingOrLockViolation(ioEx);
                var isOffice = (!string.IsNullOrWhiteSpace(targetPath) && OfficeExtensions.Contains(Path.GetExtension(targetPath)))
                               || safeTool.StartsWith("office_", StringComparison.OrdinalIgnoreCase);

                string nextAction;
                if (isSharingViolation && isOffice)
                {
                    nextAction = "The target Office file is locked by another process (e.g., Excel/Word/WPS). Specify a new 'outputPath' to save a copy instead of overwriting, or ask the user to close the file.";
                }
                else if (isSharingViolation)
                {
                    nextAction = "The file is currently locked by another process. Wait briefly and retry, or write to an alternate outputPath.";
                }
                else
                {
                    nextAction = "Check disk availability, path validity, and file access, then retry with adjusted parameters if needed.";
                }

                return new ToolExecutionException(
                    ToolErrorCode.TRANSIENT_IO,
                    retryable: true,
                    summary: $"I/O failure in '{safeTool}': {ioEx.Message}",
                    diagnostics: string.IsNullOrWhiteSpace(targetPath)
                        ? $"HResult=0x{ioEx.HResult:X8}, sharingViolation={isSharingViolation}"
                        : $"Path='{targetPath}', HResult=0x{ioEx.HResult:X8}, sharingViolation={isSharingViolation}",
                    nextAction: nextAction,
                    innerException: ex);
            }

            case JsonException jex:
                return new ToolExecutionException(
                    ToolErrorCode.SCHEMA_VALIDATION,
                    retryable: true,
                    summary: $"Invalid JSON arguments for '{safeTool}': {jex.Message}",
                    diagnostics: $"LineNumber={jex.LineNumber}, BytePositionInLine={jex.BytePositionInLine}",
                    nextAction: "Fix the malformed JSON syntax and ensure all fields match the tool parameter schema.",
                    innerException: ex);

            case ArgumentException aex:
                return new ToolExecutionException(
                    ToolErrorCode.SCHEMA_VALIDATION,
                    retryable: true,
                    summary: $"Invalid arguments for '{safeTool}': {aex.Message}",
                    diagnostics: string.IsNullOrWhiteSpace(aex.ParamName) ? null : $"Parameter: {aex.ParamName}",
                    nextAction: "Correct the invalid or missing parameter value according to the tool schema and retry.",
                    innerException: ex);

            case TimeoutException tex:
                return new ToolExecutionException(
                    ToolErrorCode.TRANSIENT_IO,
                    retryable: true,
                    summary: $"Operation timed out in '{safeTool}': {tex.Message}",
                    nextAction: "Narrow the operation scope, increase timeoutSeconds if supported, or retry.",
                    innerException: ex);

            default:
                if (safeTool.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase))
                {
                    return new ToolExecutionException(
                        ToolErrorCode.MCP_UNAVAILABLE,
                        retryable: true,
                        summary: $"MCP tool '{safeTool}' failed: {ex.Message}",
                        diagnostics: ex.GetType().Name,
                        nextAction: "Retry once or verify whether the external MCP server is connected and responsive.",
                        innerException: ex);
                }

                return new ToolExecutionException(
                    ToolErrorCode.TRANSIENT_IO,
                    retryable: true,
                    summary: $"Tool '{safeTool}' failed: {ex.Message}",
                    diagnostics: ex.GetType().Name,
                    nextAction: "Inspect diagnostics and adjust parameters or approach before retrying.",
                    innerException: ex);
        }
    }

    public static string FormatError(string toolName, Exception ex, string? targetPath = null) =>
        FromException(toolName, ex, targetPath).ToEnvelopeText();

    internal static IReadOnlyList<string> FindSimilarNames(
        string? targetPath,
        bool includeFiles = true,
        bool includeDirectories = false)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return Array.Empty<string>();
        }

        try
        {
            var trimmed = targetPath.Trim();
            var targetName = Path.GetFileName(trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var searchDir = Path.GetDirectoryName(trimmed);

            if (string.IsNullOrWhiteSpace(searchDir) || !Directory.Exists(searchDir))
            {
                if (!string.IsNullOrWhiteSpace(searchDir))
                {
                    var parent = Path.GetDirectoryName(searchDir);
                    if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
                    {
                        targetName = Path.GetFileName(searchDir);
                        searchDir = parent;
                        includeDirectories = true;
                    }
                    else
                    {
                        return Array.Empty<string>();
                    }
                }
                else
                {
                    return Array.Empty<string>();
                }
            }

            if (string.IsNullOrWhiteSpace(targetName))
            {
                return Array.Empty<string>();
            }

            var candidates = new List<string>();
            if (includeFiles)
            {
                foreach (var file in Directory.EnumerateFiles(searchDir))
                {
                    candidates.Add(Path.GetFileName(file));
                    if (candidates.Count >= MaxCandidateEntries)
                    {
                        break;
                    }
                }
            }

            if (includeDirectories && candidates.Count < MaxCandidateEntries)
            {
                foreach (var dir in Directory.EnumerateDirectories(searchDir))
                {
                    candidates.Add(Path.GetFileName(dir) + "/");
                    if (candidates.Count >= MaxCandidateEntries)
                    {
                        break;
                    }
                }
            }

            if (candidates.Count == 0)
            {
                return Array.Empty<string>();
            }

            return candidates
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(name => new
                {
                    Name = name,
                    Score = ComputeSimilarityScore(targetName, name.TrimEnd('/'))
                })
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .Take(TopSuggestionsLimit)
                .Select(x => x.Name)
                .ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static double ComputeSimilarityScore(string query, string candidate)
    {
        if (string.Equals(query, candidate, StringComparison.OrdinalIgnoreCase))
        {
            return 1.0;
        }

        var qLower = query.ToLowerInvariant();
        var cLower = candidate.ToLowerInvariant();

        var dist = LevenshteinDistance(qLower, cLower);
        var maxLen = Math.Max(qLower.Length, cLower.Length);
        var normalized = maxLen == 0 ? 0.0 : 1.0 - (double)dist / maxLen;

        var qStem = Path.GetFileNameWithoutExtension(qLower);
        var cStem = Path.GetFileNameWithoutExtension(cLower);
        var stemMax = Math.Max(qStem.Length, cStem.Length);
        var stemNorm = stemMax == 0 ? 0.0 : 1.0 - (double)LevenshteinDistance(qStem, cStem) / stemMax;

        var bonus = 0.0;
        if (cLower.Contains(qStem, StringComparison.Ordinal) || qLower.Contains(cStem, StringComparison.Ordinal))
        {
            bonus += 0.20;
        }

        if (cLower.StartsWith(qLower.AsSpan(0, Math.Min(3, qLower.Length))))
        {
            bonus += 0.10;
        }

        if (string.Equals(Path.GetExtension(qLower), Path.GetExtension(cLower), StringComparison.Ordinal))
        {
            bonus += 0.08;
        }

        return (normalized * 0.55) + (stemNorm * 0.45) + bonus;
    }

    private static int LevenshteinDistance(string a, string b)
    {
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;

        var prev = new int[b.Length + 1];
        var curr = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            prev[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            curr[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(
                    Math.Min(curr[j - 1] + 1, prev[j] + 1),
                    prev[j - 1] + cost);
            }

            (prev, curr) = (curr, prev);
        }

        return prev[b.Length];
    }

    private static bool IsSharingOrLockViolation(IOException ex)
    {
        const int errorSharingViolation = unchecked((int)0x80070020);
        const int errorLockViolation = unchecked((int)0x80070021);
        if (ex.HResult == errorSharingViolation || ex.HResult == errorLockViolation)
        {
            return true;
        }

        var msg = ex.Message;
        return msg.Contains("being used by another process", StringComparison.OrdinalIgnoreCase)
               || msg.Contains("sharing violation", StringComparison.OrdinalIgnoreCase)
               || msg.Contains("locked", StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record CircuitBreakerCheckResult(
    bool Blocked,
    string? Reason,
    string? Message,
    int CallCount,
    string Fingerprint);

public sealed record CircuitBreakerRecordResult(
    bool Tripped,
    double CurrentScore,
    double AppliedWeight,
    double ActiveThreshold,
    string? Reason);

/// <summary>
/// Tracks consecutive identical calls and unresolved failed call fingerprints (Doom-Loop block on 2nd
/// identical call unless resolved by recovery/state mutation) as well as weighted tool failures
/// (0.5 weight / 5.0 threshold for retryable errors with previously unfailed args;
/// 1.0 weight / 3.0 threshold for non-retryable or repeated failed args).
/// </summary>
public sealed class ToolCircuitBreaker
{
    public const int DoomLoopBlockCount = 2;
    public const double SoftErrorWeight = 0.5;
    public const double HardErrorWeight = 1.0;
    public const double SoftTripThreshold = 5.0;
    public const double HardTripThreshold = 3.0;

    private static readonly HashSet<string> StateMutatingTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "write_file",
        "edit_file",
        "multi_edit_file",
        "office_write",
        "office_update_excel",
        "run_command"
    };

    private readonly object _gate = new();
    private readonly Dictionary<string, int> _pendingChecks = new(StringComparer.Ordinal);
    private readonly HashSet<string> _priorFailedFingerprints = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ToolErrorCode?> _unresolvedFailedFingerprints = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ToolFailureState> _toolStates = new(StringComparer.OrdinalIgnoreCase);
    private string? _lastFingerprint;
    private int _consecutiveIdenticalCount;

    public static string BuildFingerprint(string toolName, string? argsJson)
    {
        var safeTool = (toolName ?? string.Empty).Trim().ToLowerInvariant();
        var normalizedArgs = NormalizeArgs(argsJson);
        return $"{safeTool}:{normalizedArgs}";
    }

    public CircuitBreakerCheckResult ShouldBlockBeforeExecution(string toolName, string? argsJson)
    {
        var fp = BuildFingerprint(toolName, argsJson);
        lock (_gate)
        {
            var pendingCount = _pendingChecks.TryGetValue(fp, out var pending) ? pending : 0;
            var priorConsecutive = string.Equals(_lastFingerprint, fp, StringComparison.Ordinal)
                ? _consecutiveIdenticalCount
                : 0;
            var callCount = priorConsecutive + pendingCount + 1;

            if (pendingCount >= 1 || priorConsecutive >= 1)
            {
                return new CircuitBreakerCheckResult(
                    Blocked: true,
                    Reason: "doom_loop",
                    Message: $"[CIRCUIT BREAKER] Identical call to '{toolName}' blocked on attempt #{callCount} to prevent a doom loop. Change arguments or approach.",
                    CallCount: callCount,
                    Fingerprint: fp);
            }

            if (_unresolvedFailedFingerprints.ContainsKey(fp))
            {
                var failedAttempt = Math.Max(DoomLoopBlockCount, callCount);
                return new CircuitBreakerCheckResult(
                    Blocked: true,
                    Reason: "doom_loop",
                    Message: $"[CIRCUIT BREAKER] Repeated failing call to '{toolName}' blocked on attempt #{failedAttempt} because the prior failure was not resolved. Change arguments or resolve the underlying error first.",
                    CallCount: failedAttempt,
                    Fingerprint: fp);
            }

            if (_toolStates.TryGetValue(toolName, out var state) && state.Tripped)
            {
                return new CircuitBreakerCheckResult(
                    Blocked: true,
                    Reason: "error_circuit_breaker",
                    Message: $"[CIRCUIT BREAKER] Tool '{toolName}' is tripped (failure score {state.Score:0.0}). Explain the blocker or use a different tool.",
                    CallCount: callCount,
                    Fingerprint: fp);
            }

            _pendingChecks[fp] = pendingCount + 1;
            return new CircuitBreakerCheckResult(
                Blocked: false,
                Reason: null,
                Message: null,
                CallCount: callCount,
                Fingerprint: fp);
        }
    }

    public CircuitBreakerRecordResult RecordResult(
        string toolName,
        string? argsJson,
        bool isError,
        bool retryable = true,
        ToolErrorCode? errorCode = null)
    {
        var fp = BuildFingerprint(toolName, argsJson);
        lock (_gate)
        {
            if (_pendingChecks.TryGetValue(fp, out var pending) && pending > 0)
            {
                if (pending == 1)
                {
                    _pendingChecks.Remove(fp);
                }
                else
                {
                    _pendingChecks[fp] = pending - 1;
                }
            }

            if (string.Equals(_lastFingerprint, fp, StringComparison.Ordinal))
            {
                _consecutiveIdenticalCount++;
            }
            else
            {
                _lastFingerprint = fp;
                _consecutiveIdenticalCount = 1;
            }

            if (!isError)
            {
                _unresolvedFailedFingerprints.Remove(fp);
                if (_toolStates.TryGetValue(toolName, out var existingState))
                {
                    existingState.Score = 0.0;
                    existingState.Tripped = false;
                }

                if (IsStateMutatingTool(toolName, argsJson))
                {
                    _unresolvedFailedFingerprints.Clear();
                }
                else if (string.Equals(toolName, "read_file", StringComparison.OrdinalIgnoreCase))
                {
                    var resolvedKeys = _unresolvedFailedFingerprints
                        .Where(kv => kv.Value is ToolErrorCode.READ_BEFORE_EDIT_REQUIRED or ToolErrorCode.STALE_FILE_MTIME)
                        .Select(kv => kv.Key)
                        .ToList();
                    foreach (var key in resolvedKeys)
                    {
                        _unresolvedFailedFingerprints.Remove(key);
                    }
                }

                return new CircuitBreakerRecordResult(
                    Tripped: false,
                    CurrentScore: 0.0,
                    AppliedWeight: 0.0,
                    ActiveThreshold: SoftTripThreshold,
                    Reason: null);
            }

            var isUnchangedFingerprint = _priorFailedFingerprints.Contains(fp);
            _priorFailedFingerprints.Add(fp);
            _unresolvedFailedFingerprints[fp] = errorCode;

            var isSoftModifiedRetry = retryable && !isUnchangedFingerprint;
            var weight = isSoftModifiedRetry ? SoftErrorWeight : HardErrorWeight;
            var threshold = isSoftModifiedRetry ? SoftTripThreshold : HardTripThreshold;

            if (!_toolStates.TryGetValue(toolName, out var state))
            {
                state = new ToolFailureState();
                _toolStates[toolName] = state;
            }

            state.Score += weight;
            if (state.Score >= threshold)
            {
                state.Tripped = true;
            }

            return new CircuitBreakerRecordResult(
                Tripped: state.Tripped,
                CurrentScore: state.Score,
                AppliedWeight: weight,
                ActiveThreshold: threshold,
                Reason: state.Tripped ? "error_circuit_breaker" : null);
        }
    }

    public double GetToolFailureScore(string toolName)
    {
        lock (_gate)
        {
            return _toolStates.TryGetValue(toolName, out var state) ? state.Score : 0.0;
        }
    }

    public bool IsToolTripped(string toolName)
    {
        lock (_gate)
        {
            return _toolStates.TryGetValue(toolName, out var state) && state.Tripped;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _pendingChecks.Clear();
            _priorFailedFingerprints.Clear();
            _unresolvedFailedFingerprints.Clear();
            _toolStates.Clear();
            _lastFingerprint = null;
            _consecutiveIdenticalCount = 0;
        }
    }

    private static bool IsStateMutatingTool(string toolName, string? argsJson)
    {
        if (StateMutatingTools.Contains(toolName))
        {
            return true;
        }

        if (string.Equals(toolName, "load_skill", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(argsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(argsJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("copyTemplateTo", out var copyEl)
                    && copyEl.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(copyEl.GetString()))
                {
                    return true;
                }
            }
            catch (JsonException)
            {
                return false;
            }
        }

        return false;
    }

    private static string NormalizeArgs(string? argsJson)
    {
        if (string.IsNullOrWhiteSpace(argsJson))
        {
            return "{}";
        }

        var trimmed = argsJson.Trim();
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms))
            {
                WriteCanonicalJson(writer, doc.RootElement);
            }

            return Encoding.UTF8.GetString(ms.ToArray());
        }
        catch (JsonException)
        {
            return trimmed;
        }
    }

    private static void WriteCanonicalJson(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var prop in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(prop.Name);
                    WriteCanonicalJson(writer, prop.Value);
                }
                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonicalJson(writer, item);
                }
                writer.WriteEndArray();
                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }

    private sealed class ToolFailureState
    {
        public double Score { get; set; }
        public bool Tripped { get; set; }
    }
}
