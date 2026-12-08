namespace WorkFunny.Contracts.Dto;

public static class MemoryCategories
{
    public const string Preference = "preference";
    public const string Fact = "fact";
    public const string Project = "project";

    public static bool IsValid(string? category)
        => category is Preference or Fact or Project;
}

public sealed record MemoryDto(
    string Id,
    string Category,
    string Content,
    string? WorkspaceId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record MemorySaveRequest(
    string? Id,
    string Category,
    string Content,
    string? WorkspaceId = null);

public sealed record MemorySearchRequest(
    string? Query = null,
    string? Category = null,
    string? WorkspaceId = null,
    int Limit = 20);

public sealed record MemoryDeleteRequest(
    string Id);

public sealed record KnowledgeDocDto(
    string Id,
    string Title,
    string Path,
    string? WorkspaceId,
    long SizeBytes,
    DateTimeOffset IndexedAt);

public sealed record KnowledgeSearchHitDto(
    string DocId,
    string Title,
    string Path,
    string Snippet,
    double Rank);

public sealed record KnowledgeIndexFolderRequest(
    string? FolderPath = null,
    string? WorkspaceId = null);

public sealed record KnowledgeIndexResultDto(
    int IndexedCount,
    int SkippedCount);

public sealed record KnowledgeSearchRequest(
    string Query,
    int Limit = 20);

public sealed record KnowledgeDeleteRequest(
    string DocId);

public sealed record AutomationDto(
    string Id,
    string Name,
    string Prompt,
    string Schedule,
    string? WorkspaceId,
    bool Enabled,
    DateTimeOffset? LastRunAt,
    DateTimeOffset? NextRunAt,
    DateTimeOffset CreatedAt,
    string TimeZoneId = "Local",
    string MisfirePolicy = "fire_once",
    int MisfireWindowMinutes = 120,
    string? ModelId = null,
    string? ExpertId = null,
    string PermissionMode = "read_only",
    int MaxStepsPerRun = 15,
    double MaxCreditsPerRun = 20.0,
    double DailyCreditsCap = 50.0,
    int TimeoutSeconds = 300,
    int MaxConsecutiveFailures = 3,
    int ConsecutiveFailures = 0,
    bool NotifyOnComplete = true,
    bool NotifyOnError = true);

public sealed record AutomationSaveRequest(
    string? Id,
    string Name,
    string Prompt,
    string Schedule,
    string? WorkspaceId = null,
    bool Enabled = true,
    string TimeZoneId = "Local",
    string MisfirePolicy = "fire_once",
    int MisfireWindowMinutes = 120,
    string? ModelId = null,
    string? ExpertId = null,
    string PermissionMode = "read_only",
    int MaxStepsPerRun = 15,
    double MaxCreditsPerRun = 20.0,
    double DailyCreditsCap = 50.0,
    int TimeoutSeconds = 300,
    int MaxConsecutiveFailures = 3,
    bool NotifyOnComplete = true,
    bool NotifyOnError = true);

public sealed record AutomationToggleRequest(
    string Id,
    bool Enabled);

public sealed record AutomationIdRequest(
    string Id);

public sealed record AutomationRunDto(
    string Id,
    string AutomationId,
    string Status,
    string Output,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    DateTimeOffset? ScheduledFireAt = null,
    string TriggerSource = "schedule",
    string? SessionId = null,
    string? TurnId = null,
    string? ModelId = null,
    int StepsExecuted = 0,
    int PromptTokens = 0,
    int CompletionTokens = 0,
    double EstimatedCredits = 0,
    string? StopReason = null);

public sealed record AutomationRunCompletedEvent(
    string AutomationId,
    string AutomationName,
    string RunId,
    string Status,
    string Output,
    DateTimeOffset FinishedAt,
    string? SessionId = null,
    string? StopReason = null,
    double EstimatedCredits = 0);

public sealed record AutomationOpenRunSessionEvent(
    string AutomationId,
    string AutomationName,
    string RunId,
    string SessionId,
    string Status);

public sealed record AutomationNotificationEvent(
    string AutomationId,
    string AutomationName,
    string RunId,
    string? SessionId,
    string Status,
    string Title,
    string Message,
    DateTimeOffset CreatedAt);
