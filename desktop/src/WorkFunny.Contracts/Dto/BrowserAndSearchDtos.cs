namespace WorkFunny.Contracts.Dto;

// --- Web Search ---

public sealed record WebSearchRequestDto(
    string Query,
    int MaxResults = 5,
    IReadOnlyList<string>? AllowedDomains = null,
    IReadOnlyList<string>? BlockedDomains = null,
    string? Freshness = null);

public sealed record WebSearchResultItemDto(
    string Title,
    string Url,
    string Domain,
    string? Date = null,
    string? Snippet = null);

public sealed record WebSearchResponseDto(
    IReadOnlyList<WebSearchResultItemDto> Results,
    string Provider,
    decimal CreditsCharged);

// --- Companion Browser Automation (7 Primitives) ---

public sealed record BrowserNavigateResult(
    string Url,
    string Title,
    bool Redirected = false);

public sealed record BrowserAxNode(
    string Ref,
    string Role,
    string Name,
    int BackendDomNodeId,
    string? Value = null,
    bool? Checked = null,
    bool? Disabled = null,
    int Depth = 0);

public sealed record BrowserSnapshotResult(
    string Url,
    string Title,
    string SnapshotText,
    IReadOnlyList<BrowserAxNode> Nodes,
    int TotalNodesBeforeCompression,
    int ReturnedNodes,
    bool Truncated = false);

public sealed record BrowserActResult(
    string Ref,
    string Action,
    bool Success,
    string Url,
    string? Message = null);

public sealed record BrowserFillField(
    string Ref,
    string Value);

public sealed record BrowserFillFormResult(
    int FilledCount,
    IReadOnlyList<BrowserActResult> Results,
    string Url);

public sealed record BrowserExtractResult(
    string Mode,
    string Url,
    string Content,
    string? Selector = null,
    int RowCount = 0);

public sealed record BrowserScreenshotResult(
    string FilePath,
    string Url,
    long SizeBytes,
    int? Width = null,
    int? Height = null);

public sealed record BrowserHandoffRequestEvent(
    string RequestId,
    string SessionId,
    string TurnId,
    string Reason,
    string Instructions,
    string? CurrentUrl = null);

public sealed record BrowserHandoffCompleteRequest(
    string RequestId,
    bool Completed,
    string? UserNote = null);

public sealed record BrowserHandoffResult(
    string RequestId,
    bool Completed,
    string? UserNote = null,
    string? CurrentUrl = null);

// --- Interactive User Clarification (ask_user_question) ---

public sealed record UserQuestionOption(
    string Label,
    string? Value = null,
    string? Description = null);

public sealed record UserQuestionItem(
    string Id,
    string Title,
    string? Description = null,
    IReadOnlyList<UserQuestionOption>? Options = null,
    bool AllowMultiple = false,
    bool AllowCustomInput = true);

public sealed record UserQuestionRequestEvent(
    string RequestId,
    string SessionId,
    string TurnId,
    IReadOnlyList<UserQuestionItem> Questions);

public sealed record UserQuestionAnswerRequest(
    string RequestId,
    bool Cancelled = false,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? Answers = null,
    IReadOnlyDictionary<string, string>? CustomInputs = null,
    string? Note = null);

public sealed record UserQuestionAnswerResult(
    string RequestId,
    bool Cancelled,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Answers,
    IReadOnlyDictionary<string, string> CustomInputs,
    string? Note = null);
