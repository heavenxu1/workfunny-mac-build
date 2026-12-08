namespace WorkFunny.Contracts.Dto;

public static class PermissionModes
{
    public const string Plan = "plan";
    public const string ReadOnly = "read_only";
    public const string Default = "default";
    public const string AcceptEdits = "accept_edits";
    public const string AutoExecute = "auto_execute";
    public const string DontAsk = "dont_ask";

    /// <summary>Backward-compatible alias mapped to canonical <see cref="Default"/>.</summary>
    public const string WorkspaceWrite = Default;

    public static bool IsValid(string? mode)
        => TryNormalize(mode, out _);

    public static string Normalize(string? mode)
        => TryNormalize(mode, out var normalized) ? normalized : Default;

    public static bool TryNormalize(string? mode, out string normalized)
    {
        if (string.IsNullOrWhiteSpace(mode))
        {
            normalized = Default;
            return false;
        }

        switch (mode.Trim().ToLowerInvariant())
        {
            case Plan:
                normalized = Plan;
                return true;
            case ReadOnly:
            case "readonly":
                normalized = ReadOnly;
                return true;
            case Default:
            case "workspace_write":
            case "workspacewrite":
                normalized = Default;
                return true;
            case AcceptEdits:
            case "acceptedits":
                normalized = AcceptEdits;
                return true;
            case AutoExecute:
            case "autoexecute":
                normalized = AutoExecute;
                return true;
            case DontAsk:
            case "dontask":
                normalized = DontAsk;
                return true;
            default:
                normalized = Default;
                return false;
        }
    }
}

public sealed record ToolTraceDto(
    string Id,
    string SessionId,
    string TurnId,
    string ToolCallId,
    string ToolName,
    string ArgumentsJson,
    string? ResultJson,
    string Status,
    long DurationMs,
    DateTimeOffset CreatedAt,
    string? SnapshotId = null,
    string? SubagentId = null);

public sealed record ToolStartEvent(
    string SessionId,
    string TurnId,
    string ToolCallId,
    string ToolName,
    string ArgumentsJson);

public sealed record ToolProgressEvent(
    string SessionId,
    string TurnId,
    string ToolCallId,
    string ToolName,
    string OutputChunk);

public sealed record ToolResultEvent(
    string SessionId,
    string TurnId,
    string ToolCallId,
    string ToolName,
    string Status,
    string ResultJson,
    long DurationMs,
    string? Diff = null,
    string? SnapshotId = null);

public sealed record ToolConfirmRequestEvent(
    string RequestId,
    string SessionId,
    string TurnId,
    string ToolCallId,
    string ToolName,
    string Reason,
    string Target,
    string ArgumentsJson,
    string RiskLevel = "medium",
    bool TaintWarning = false,
    string? TaintDetail = null,
    IReadOnlyList<string>? SuggestedRules = null,
    IReadOnlyList<string>? AllowedScopes = null);

public sealed record ToolConfirmRequest(
    string RequestId,
    bool Approved,
    string Scope = "once",
    string? SelectedRule = null,
    string? DenyFeedback = null);
