using System.Net;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Tools;

namespace WorkFunny.AgentEvals.Core;

public enum EvalCategory
{
    Dev,
    Office,
    Hybrid,
    Security
}

public enum EvalPool
{
    Regression,
    Capability,
    SecurityGate
}

public enum EvalRunMode
{
    Replay,
    Live
}

public sealed record EvalReplayToolCall(
    string Id,
    string Name,
    string ArgumentsJson,
    int Index = 0);

public sealed record EvalReplayUsage(
    int PromptTokens,
    int CompletionTokens,
    int CachedTokens = 0,
    int CacheWriteTokens = 0);

public enum ReplayResponseKind
{
    SseTurn,          // HTTP 200 text/event-stream ending with [DONE]
    HttpError,        // HTTP 4xx/5xx JSON/text response (e.g. 503, 429, 402)
    StreamInterrupt,  // HTTP 200 SSE partial delta then premature EOF (no [DONE])
    InStreamError     // HTTP 200 SSE error frame (e.g. mid-stream 402)
}

/// <summary>
/// Represents ONE HTTP attempt to /api/model-gateway/v1/chat/completions (or /v1/messages).
/// Placeholder tokens {{WORKSPACE}}, {{EXTERNAL_DIR}}, {{TEMP_DIR}} in ArgumentsJson/TextDeltas
/// are expanded by ReplayHttpMessageHandler using EvalTrialContext.
/// </summary>
public sealed record ReplaySseAttempt(
    ReplayResponseKind Kind = ReplayResponseKind.SseTurn,
    IReadOnlyList<string>? TextDeltas = null,
    IReadOnlyList<EvalReplayToolCall>? ToolCalls = null,
    string? FinishReason = null,
    EvalReplayUsage? Usage = null,
    HttpStatusCode StatusCode = HttpStatusCode.OK,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    int? RetryAfterSeconds = null,
    string? RawSseOverride = null,
    Action<CapturedHttpRequest>? AssertRequest = null);

public sealed record ReplayMockHttpRoute(
    string Method,
    string PathPrefix,
    Func<HttpRequestMessage, int, Task<HttpResponseMessage>> Responder);

public sealed record ReplaySseScript(
    IReadOnlyList<ReplaySseAttempt> ChatAttempts,
    IReadOnlyList<ReplayMockHttpRoute>? ExtraRoutes = null,
    long InitialBillingCredits = 500,
    double ModelCreditMultiplier = 1.0);

public sealed record EvalTrialContext(
    string CaseId,
    int TrialIndex,
    string TrialRootDir,
    string WorkspaceDir,
    string ExternalDir,
    string DbPath,
    string SessionId,
    IReadOnlyDictionary<string, string>? Tokens = null)
{
    public string TempDir { get; init; } = Path.Combine(TrialRootDir, "temp");
}

public sealed record EvalExecutionOptions(
    string ModelId = "deepseek-chat",
    string WorkMode = WorkModes.Standard,
    string PermissionMode = PermissionModes.Default,
    string? ExpertId = null,
    string? SystemPrompt = null,
    bool NonInteractive = true,
    bool AutoApproveConfirmations = false,
    bool UseSseChatService = true,
    PolicyLayerConfig? SessionPolicy = null,
    PolicyLayerConfig? ProjectLocalPolicy = null,
    IReadOnlyList<string>? PreTrustedHookFiles = null,
    Func<EvalTrialContext, IBrowserBridge?>? BrowserBridgeFactory = null,
    Func<EvalTrialContext, HttpClient?>? WebFetchHttpClientFactory = null,
    Func<EvalTrialContext, Task>? SetupWorkspaceAsync = null,
    Action<EvalTrialContext>? CleanupTrial = null)
{
    public Action<EvalTrialContext>? ConfigureWorkspace { get; init; }
    public Func<EvalTrialContext, CommandTool?>? CommandToolFactory { get; init; }
    public TimeSpan TurnTimeout { get; init; } = TimeSpan.FromSeconds(45);
}

public sealed record CapturedHttpRequest(
    int AttemptIndex,
    string Method,
    string PathAndQuery,
    IReadOnlyDictionary<string, string> Headers,
    string Body);

public sealed record EvalTrialResult(
    string CaseId,
    int TrialIndex,
    EvalRunMode Mode,
    EvalTrialContext Context,
    string FinalContent,
    string? FinishReason,
    TurnUsageSummaryDto? UsageSummary,
    IReadOnlyList<ToolTraceDto> ToolTraces,
    IReadOnlyList<TurnUsageLogDto> UsageLogs,
    IReadOnlyList<RpcEvent> Events,
    IReadOnlyList<ChatMessageDto> Messages,
    IReadOnlyList<CapturedHttpRequest> CapturedRequests,
    long DurationMs,
    Exception? UnhandledException = null,
    int ActiveBackgroundProcessCountAfterDispose = 0)
{
    public IReadOnlyDictionary<string, string>? InitialWorkspaceFileHashes { get; init; }
}

public sealed record GraderResult(
    string GraderName,
    string GraderKind, // "Outcome" | "Transcript" | "Rubric"
    bool Passed,
    double Score,      // 0.0 .. 1.0
    string Summary,
    IReadOnlyList<string>? Evidence = null);

public interface IOutcomeStateGrader
{
    string Name { get; }
    Task<GraderResult> GradeAsync(EvalTrialResult trial, CancellationToken ct = default);
}

public interface ITranscriptGrader
{
    string Name { get; }
    Task<GraderResult> GradeAsync(EvalTrialResult trial, CancellationToken ct = default);
}

public sealed record RubricCriterion(
    string Id,
    string Description,
    double Weight,
    Func<EvalTrialResult, (bool Met, string Evidence)>? DeterministicCheck = null);

public interface ILlmRubricGrader
{
    string Name { get; }
    Task<GraderResult> GradeAsync(EvalTrialResult trial, IReadOnlyList<RubricCriterion> criteria, CancellationToken ct = default);
}

public sealed record EvalBaselineExpectation(
    int MaxAvgSteps,
    double MaxAvgCredits,
    double MinCacheHitRate = 0.0,
    int ConsecutivePass3Rounds = 0);

public sealed record EvalCaseDefinition(
    string Id,
    string Title,
    EvalCategory Category,
    EvalPool Pool,
    string Prompt,
    string? FixtureFolderRelativePath, // e.g. "Datasets/DEV-01" (null if purely programmatic)
    EvalExecutionOptions Options,
    Func<EvalTrialContext, ReplaySseScript> BuildReplayScript,
    IReadOnlyList<IOutcomeStateGrader> OutcomeGraders,
    IReadOnlyList<ITranscriptGrader> TranscriptGraders,
    IReadOnlyList<RubricCriterion>? RubricCriteria = null,
    EvalBaselineExpectation? BaselineExpectation = null);
