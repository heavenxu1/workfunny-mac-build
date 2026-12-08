namespace WorkFunny.Contracts.Dto;

public sealed record SubagentStartedEvent(
    string SessionId,
    string TurnId,
    string SubagentId,
    string Role,
    string Task,
    string? ExpertId = null,
    string? ModelId = null,
    string? Preset = null);

public sealed record SubagentStepEvent(
    string SessionId,
    string TurnId,
    string SubagentId,
    string Role,
    string StepSummary);

public sealed record SubagentCompletedEvent(
    string SessionId,
    string TurnId,
    string SubagentId,
    string Role,
    string Status,
    string Result,
    long DurationMs,
    TurnUsageSummaryDto? UsageSummary = null,
    string? ModelId = null,
    string? Preset = null);

public sealed record SubagentRunResult(
    string SubagentId,
    string FinalContent,
    TurnUsageSummaryDto? UsageSummary = null,
    string? ModelId = null,
    string? Preset = null);
