namespace WorkFunny.Contracts.Dto;

public static class ModelTiers
{
    public const string Fast = "fast";
    public const string Balanced = "balanced";
    public const string Strong = "strong";
    public const string Inherit = "inherit";

    public static bool IsValid(string? tier)
        => TryNormalize(tier, out _);

    public static string Normalize(string? tier)
        => TryNormalize(tier, out var normalized) ? normalized : Inherit;

    public static bool TryNormalize(string? tier, out string normalized)
    {
        if (string.IsNullOrWhiteSpace(tier))
        {
            normalized = Inherit;
            return false;
        }

        switch (tier.Trim().ToLowerInvariant())
        {
            case Fast:
                normalized = Fast;
                return true;
            case Balanced:
                normalized = Balanced;
                return true;
            case Strong:
                normalized = Strong;
                return true;
            case Inherit:
                normalized = Inherit;
                return true;
            default:
                normalized = Inherit;
                return false;
        }
    }
}

public sealed record SubagentPresetDto(
    string Name,
    string ModelTier,
    string WorkspaceScope,
    int MaxSteps,
    IReadOnlyList<string>? AllowedTools = null,
    IReadOnlyList<string>? DisallowedTools = null,
    bool SupportsOutputSchema = false,
    string Description = "");

public sealed record SubagentRunRecordDto(
    string Id,
    string SessionId,
    string TurnId,
    string ParentToolCallId,
    string Role,
    string? Preset,
    string ModelId,
    string WorkspaceScope,
    string Status,
    string TaskPrompt,
    string? FinalResult,
    string MessagesJson,
    int StepsExecuted,
    int PromptTokens,
    int CompletionTokens,
    int CachedTokens,
    double EstimatedCredits,
    long DurationMs,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<string>? AllowedTools = null,
    IReadOnlyList<string>? DisallowedTools = null,
    IReadOnlyList<string>? AllowedPaths = null);

public static class PlanStates
{
    public const string Idle = "idle";
    public const string Planning = "planning";
    public const string AwaitingApproval = "awaiting_approval";
    public const string Executing = "executing";
    public const string Verifying = "verifying";
    public const string Completed = "completed";

    public static bool IsValid(string? state)
        => state is Idle or Planning or AwaitingApproval or Executing or Verifying or Completed;

    public static string Normalize(string? state)
    {
        if (string.IsNullOrWhiteSpace(state))
        {
            return Idle;
        }

        var trimmed = state.Trim().ToLowerInvariant();
        return IsValid(trimmed) ? trimmed : Idle;
    }
}

public static class TaskNodeStatus
{
    public const string Pending = "pending";
    public const string InProgress = "in_progress";
    public const string Done = "done";
    public const string Blocked = "blocked";
    public const string Skipped = "skipped";
    public const string Failed = "failed";

    public static bool IsValid(string? status)
        => status is Pending or InProgress or Done or Blocked or Skipped or Failed;

    public static string Normalize(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return Pending;
        }

        var trimmed = status.Trim().ToLowerInvariant();
        return IsValid(trimmed) ? trimmed : Pending;
    }
}

public sealed record TaskNodeDto(
    string Id,
    string Title,
    string Status,
    IReadOnlyList<string> DependsOn,
    string? Owner = null,
    string? AcceptanceCriteria = null,
    string? VerificationNote = null,
    IReadOnlyList<string>? Artifacts = null);

public sealed record SessionPlanDto(
    string Id,
    string SessionId,
    string State,
    string Title,
    string PlanMarkdown,
    IReadOnlyList<TaskNodeDto> Tasks,
    bool ClearedContextOnApprove,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record PlanApproveRequest(
    string SessionId,
    string? PlanId = null,
    bool ClearContext = true);

public sealed record PlanRejectRequest(
    string SessionId,
    string? PlanId = null,
    string Feedback = "");

public sealed record PlanGetRequest(
    string SessionId);
