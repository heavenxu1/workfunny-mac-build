namespace WorkFunny.Contracts.Dto;

public static class WorkModes
{
    public const string Standard = "standard";
    public const string Plan = "plan";
    public const string Ask = "ask";

    public static bool IsValid(string? mode)
        => mode is Standard or Plan or Ask;
}

public sealed record ChatImageAttachmentDto(
    string Name,
    string MimeType,
    string DataUrl);

public sealed record PlanStepDto(
    string Id,
    string Title,
    string Status);

public sealed record ChatPlanUpdatedEvent(
    string SessionId,
    string TurnId,
    IReadOnlyList<PlanStepDto> Steps);

public sealed record PlanReadyEvent(
    string SessionId,
    string TurnId,
    string PlanSummary,
    IReadOnlyList<PlanStepDto>? Steps = null,
    string? PlanId = null,
    IReadOnlyList<TaskNodeDto>? TaskGraph = null);

public sealed record ChatMessageDto(
    string Id,
    string Role,
    string Content,
    DateTimeOffset CreatedAt,
    string? ModelId = null,
    bool IsStreaming = false,
    string? ToolCallId = null,
    string? ToolCallsJson = null);

public sealed record ChatSessionDto(
    string Id,
    string Title,
    string? ModelId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<ChatMessageDto> Messages,
    string? WorkspaceId = null,
    string? ExpertId = null,
    string WorkMode = WorkModes.Standard,
    string SessionKind = "chat",
    string? AutomationRunId = null);

public sealed record ChatSessionSummaryDto(
    string Id,
    string Title,
    string? ModelId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    int MessageCount,
    string? WorkspaceId = null,
    string? ExpertId = null,
    string WorkMode = WorkModes.Standard,
    string SessionKind = "chat",
    string? AutomationRunId = null);

public sealed record ChatCompactRequest(
    string SessionId,
    string? Reason = null);

public sealed record ChatCompactResultDto(
    string SessionId,
    bool Compacted,
    int? TierApplied,
    string Mode,
    int BeforeTokens,
    int AfterTokens,
    int SavedTokens,
    string? SummaryMarkdown = null);

public sealed record TrustWorkspaceHooksRequest(
    string WorkspacePath,
    string HooksFilePath,
    string Sha256Hash);

public sealed record ChatCreateSessionRequest(
    string? Title = null,
    string? ModelId = null,
    string? WorkspaceId = null,
    string? ExpertId = null,
    string? WorkMode = null,
    bool? Temporary = null);

public sealed record ChatGetSessionRequest(
    string SessionId);

public sealed record ChatDeleteSessionRequest(
    string SessionId);

public sealed record ChatRenameSessionRequest(
    string SessionId,
    string Title);

public sealed record ChatGetTracesRequest(
    string SessionId);

public sealed record ChatSendRequest(
    string SessionId,
    string ModelId,
    string Content,
    string? SystemPrompt = null,
    string? PermissionMode = null,
    string? WorkspaceId = null,
    string? ExpertId = null,
    string? WorkMode = null,
    IReadOnlyList<ChatImageAttachmentDto>? Images = null,
    bool? Temporary = null);

public sealed record ChatSendAcceptedDto(
    string SessionId,
    string TurnId,
    string UserMessageId,
    string AssistantMessageId);

public sealed record ChatAbortRequest(
    string SessionId,
    string? TurnId = null);

public sealed record ChatDeltaEvent(
    string SessionId,
    string TurnId,
    string MessageId,
    string Text);

public sealed record ChatReasoningDeltaEvent(
    string SessionId,
    string TurnId,
    string MessageId,
    string Text);

public sealed record ChatDoneEvent(
    string SessionId,
    string TurnId,
    string MessageId,
    string? FinishReason = null,
    int? PromptTokens = null,
    int? CompletionTokens = null,
    int? CachedTokens = null,
    TurnUsageSummaryDto? UsageSummary = null);

public sealed record ChatErrorEvent(
    string SessionId,
    string TurnId,
    string Code,
    string Message);

public sealed record ChatStreamInterruptedEvent(
    string SessionId,
    string TurnId,
    string MessageId,
    string Reason,
    int PartialLength,
    bool CanResume = true);
