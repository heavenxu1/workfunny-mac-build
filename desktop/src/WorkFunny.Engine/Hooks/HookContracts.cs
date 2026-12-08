using System.Text.Json;
using WorkFunny.Contracts.Dto;

namespace WorkFunny.Engine.Hooks;

/// <summary>
/// The 12 deterministic lifecycle hook events supported by <see cref="AgentHookEngine"/>.
/// </summary>
public enum HookEvent
{
    SessionStart,
    UserPromptSubmit,
    PreToolUse,
    PermissionRequest,
    PostToolUse,
    PostToolUseFailure,
    SubagentStart,
    SubagentStop,
    PreCompact,
    Stop,
    Notification,
    SessionEnd
}

public static class HookEventExtensions
{
    public static string ToProtocolName(this HookEvent hookEvent) => hookEvent switch
    {
        HookEvent.SessionStart => "SessionStart",
        HookEvent.UserPromptSubmit => "UserPromptSubmit",
        HookEvent.PreToolUse => "PreToolUse",
        HookEvent.PermissionRequest => "PermissionRequest",
        HookEvent.PostToolUse => "PostToolUse",
        HookEvent.PostToolUseFailure => "PostToolUseFailure",
        HookEvent.SubagentStart => "SubagentStart",
        HookEvent.SubagentStop => "SubagentStop",
        HookEvent.PreCompact => "PreCompact",
        HookEvent.Stop => "Stop",
        HookEvent.Notification => "Notification",
        HookEvent.SessionEnd => "SessionEnd",
        _ => hookEvent.ToString()
    };

    public static bool TryParse(string? raw, out HookEvent hookEvent)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            hookEvent = default;
            return false;
        }

        var normalized = raw.Trim().Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal);

        return Enum.TryParse(normalized, ignoreCase: true, out hookEvent);
    }
}

public enum HookExecutorKind
{
    InProcess,
    Command,
    Prompt,
    Agent
}

public enum HookFailurePolicy
{
    FailOpen,
    FailOpenWithWarning,
    FailClosedDeny,
    FailClosedAsk
}

/// <summary>
/// Ordered by security priority: Deny (3) &gt; Ask (2) &gt; Allow (1) &gt; None (0).
/// </summary>
public enum HookDecisionKind
{
    None = 0,
    Allow = 1,
    Ask = 2,
    Deny = 3
}

public sealed record HookDiagnostic(
    string HookId,
    string Severity,
    string Code,
    string Message,
    string? FilePath = null,
    int? Line = null,
    int? Column = null);

public sealed record PreCompactAnchor(
    string Key,
    string Title,
    string Content);

public sealed record HookContext
{
    public string SessionId { get; init; } = string.Empty;
    public string TurnId { get; init; } = string.Empty;
    public HookEvent Event { get; init; }
    public string WorkspaceRoot { get; init; } = string.Empty;
    public string PermissionMode { get; init; } = PermissionModes.Default;
    public string WorkMode { get; init; } = WorkModes.Standard;
    public string? ToolName { get; init; }
    public string? ToolCallId { get; init; }
    public string? Target { get; init; }
    public string? ArgumentsJson { get; init; }
    public string? ToolOutput { get; init; }
    public bool? ToolSucceeded { get; init; }
    public string? ToolErrorCode { get; init; }
    public string? UserPrompt { get; init; }
    public string? SubagentId { get; init; }
    public string? SubagentRole { get; init; }
    public string? NotificationMessage { get; init; }
    public bool StopHookActive { get; init; }
    public bool IsTaskLoop { get; init; }
    public bool HooksDisabled { get; init; }
    public bool AllowSubagents { get; init; } = true;
    public IReadOnlyList<PlanStepDto>? ActivePlanSteps { get; init; }
    public IReadOnlyList<string>? TouchedFiles { get; init; }
    public IReadOnlyList<string>? EditedCsFiles { get; init; }
    public bool HasPassingBuildOrTestSinceLastEdit { get; init; } = true;
    public IReadOnlyList<string>? UnresolvedOfficeDiagnostics { get; init; }
    public IReadOnlyList<string>? LoadedSkills { get; init; }
    public IReadOnlyList<string>? OfficeRevisionLedger { get; init; }
    public IReadOnlyDictionary<string, object?>? Metadata { get; init; }

    public JsonElement? TryParseArgumentsElement()
    {
        if (string.IsNullOrWhiteSpace(ArgumentsJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(ArgumentsJson);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

public sealed record HookExecutionResult
{
    public string HookId { get; init; } = string.Empty;
    public HookDecisionKind Decision { get; init; } = HookDecisionKind.None;
    public string? Reason { get; init; }
    public string? UpdatedInputJson { get; init; }
    public string? AdditionalContext { get; init; }
    public IReadOnlyList<HookDiagnostic>? Diagnostics { get; init; }
    public IReadOnlyList<PreCompactAnchor>? PreCompactAnchors { get; init; }
    public bool SuppressOutput { get; init; }
    public double CreditsCharged { get; init; }
    public bool TimedOut { get; init; }
    public int? ExitCode { get; init; }

    public static HookExecutionResult None(string hookId, string? additionalContext = null, IReadOnlyList<HookDiagnostic>? diagnostics = null)
        => new()
        {
            HookId = hookId,
            Decision = HookDecisionKind.None,
            AdditionalContext = additionalContext,
            Diagnostics = diagnostics
        };

    public static HookExecutionResult Allow(string hookId, string? reason = null, string? updatedInputJson = null, string? additionalContext = null)
        => new()
        {
            HookId = hookId,
            Decision = HookDecisionKind.Allow,
            Reason = reason,
            UpdatedInputJson = updatedInputJson,
            AdditionalContext = additionalContext
        };

    public static HookExecutionResult Ask(string hookId, string reason, IReadOnlyList<HookDiagnostic>? diagnostics = null, string? additionalContext = null)
        => new()
        {
            HookId = hookId,
            Decision = HookDecisionKind.Ask,
            Reason = reason,
            Diagnostics = diagnostics,
            AdditionalContext = additionalContext
        };

    public static HookExecutionResult Deny(string hookId, string reason, IReadOnlyList<HookDiagnostic>? diagnostics = null, string? additionalContext = null)
        => new()
        {
            HookId = hookId,
            Decision = HookDecisionKind.Deny,
            Reason = reason,
            Diagnostics = diagnostics,
            AdditionalContext = additionalContext
        };
}

public sealed record AggregatedHookResult
{
    public HookDecisionKind Decision { get; init; } = HookDecisionKind.None;
    public bool IsBlocked => Decision == HookDecisionKind.Deny;
    public bool RequiresConfirmation => Decision == HookDecisionKind.Ask;
    public string? BlockReason { get; init; }
    public string? AskReason { get; init; }
    public string? UpdatedInputJson { get; init; }
    public IReadOnlyList<string> AdditionalContexts { get; init; } = Array.Empty<string>();
    public string? CombinedAdditionalContext => AdditionalContexts.Count == 0 ? null : string.Join("\n\n", AdditionalContexts);
    public IReadOnlyList<HookDiagnostic> Diagnostics { get; init; } = Array.Empty<HookDiagnostic>();
    public IReadOnlyList<PreCompactAnchor> PreCompactAnchors { get; init; } = Array.Empty<PreCompactAnchor>();
    public IReadOnlyList<HookExecutionResult> HookResults { get; init; } = Array.Empty<HookExecutionResult>();
    public bool LoopGuardTripped { get; init; }
    public string? LoopGuardReason { get; init; }
    public int ExecutedCount { get; init; }
    public int SkippedCount { get; init; }
    public double TotalCreditsChargedInTurn { get; init; }
}

public interface IHookHandler
{
    string HookId { get; }
    Task<HookExecutionResult> ExecuteAsync(HookContext context, CancellationToken ct);
}

public sealed class DelegateHookHandler : IHookHandler
{
    private readonly Func<HookContext, CancellationToken, Task<HookExecutionResult>> _callback;

    public DelegateHookHandler(string hookId, Func<HookContext, CancellationToken, Task<HookExecutionResult>> callback)
    {
        HookId = string.IsNullOrWhiteSpace(hookId) ? throw new ArgumentException("Hook ID is required.", nameof(hookId)) : hookId;
        _callback = callback ?? throw new ArgumentNullException(nameof(callback));
    }

    public DelegateHookHandler(string hookId, Func<HookContext, HookExecutionResult> syncCallback)
        : this(hookId, (ctx, _) => Task.FromResult(syncCallback(ctx)))
    {
    }

    public string HookId { get; }

    public Task<HookExecutionResult> ExecuteAsync(HookContext context, CancellationToken ct)
        => _callback(context, ct);
}

public sealed record LlmHookEvaluationRequest(
    string HookId,
    HookEvent Event,
    HookExecutorKind ExecutorKind,
    string Prompt,
    string? ModelTier,
    HookContext EvaluationContext,
    double RemainingCreditsBudget,
    bool AsyncRewake);

public sealed record LlmHookEvaluationResponse(
    HookDecisionKind Decision,
    string? Reason = null,
    string? AdditionalContext = null,
    double CreditsUsed = 0.25,
    IReadOnlyList<HookDiagnostic>? Diagnostics = null);

public interface ILlmHookEvaluator
{
    Task<LlmHookEvaluationResponse> EvaluateAsync(LlmHookEvaluationRequest request, CancellationToken ct);
}

public sealed class DelegateLlmHookEvaluator : ILlmHookEvaluator
{
    private readonly Func<LlmHookEvaluationRequest, CancellationToken, Task<LlmHookEvaluationResponse>> _callback;

    public DelegateLlmHookEvaluator(Func<LlmHookEvaluationRequest, CancellationToken, Task<LlmHookEvaluationResponse>> callback)
    {
        _callback = callback ?? throw new ArgumentNullException(nameof(callback));
    }

    public Task<LlmHookEvaluationResponse> EvaluateAsync(LlmHookEvaluationRequest request, CancellationToken ct)
        => _callback(request, ct);
}

public sealed record HookDefinition
{
    public required string Id { get; init; }
    public required HookEvent Event { get; init; }
    public string? Matcher { get; init; }
    public HookExecutorKind ExecutorKind { get; init; } = HookExecutorKind.InProcess;
    public HookFailurePolicy FailurePolicy { get; init; } = HookFailurePolicy.FailOpen;
    public IHookHandler? Handler { get; init; }
    public string? Command { get; init; }
    public IReadOnlyList<string>? Args { get; init; }
    public string? WorkingDirectory { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(15);
    public string? PromptTemplate { get; init; }
    public string? ModelTier { get; init; }
    public double EstimatedCredits { get; init; } = 0.25;
    public bool AsyncRewake { get; init; }
    public string Source { get; init; } = "builtin";
    public bool Enabled { get; init; } = true;
    public bool IsUntrustedWorkspaceCommand { get; init; }
    public bool IsUntrustedWorkspaceHook { get; init; }
    public bool IsTrustedWorkspaceHook { get; init; }
}

public sealed record HookEngineOptions
{
    public int MaxConsecutiveStopBlocks { get; init; } = 2;
    public int TaskLoopMaxStopBlocks { get; init; } = 8;
    public const int HardTaskLoopStopBlockCap = 15;
    public double MaxHookCreditsPerTurn { get; init; } = 2.0;
    public int DuplicateFingerprintLimit { get; init; } = 2;
}

public sealed record WorkspaceHooksTrustQuery(
    string WorkspaceRoot,
    string HooksFilePath,
    string Sha256Hash,
    IReadOnlyList<HookDefinition> CommandHooks);

public sealed record WorkspaceHooksTrustDecision(
    bool IsTrusted,
    string? Reason = null);

public interface IWorkspaceHooksTrustVerifier
{
    Task<WorkspaceHooksTrustDecision> VerifyAsync(WorkspaceHooksTrustQuery query, CancellationToken ct = default);
}

public sealed class InMemoryWorkspaceHooksTrustStore : IWorkspaceHooksTrustVerifier
{
    private readonly Dictionary<(string WorkspaceRoot, string HooksFilePath), string> _trustedHashes = new();
    private readonly object _sync = new();

    public void Trust(string workspaceRoot, string hooksFilePath, string sha256Hash)
    {
        var key = NormalizeKey(workspaceRoot, hooksFilePath);
        lock (_sync)
        {
            _trustedHashes[key] = sha256Hash;
        }
    }

    public void Revoke(string workspaceRoot, string hooksFilePath)
    {
        var key = NormalizeKey(workspaceRoot, hooksFilePath);
        lock (_sync)
        {
            _trustedHashes.Remove(key);
        }
    }

    public Task<WorkspaceHooksTrustDecision> VerifyAsync(WorkspaceHooksTrustQuery query, CancellationToken ct = default)
    {
        var key = NormalizeKey(query.WorkspaceRoot, query.HooksFilePath);
        lock (_sync)
        {
            if (_trustedHashes.TryGetValue(key, out var expectedHash) &&
                string.Equals(expectedHash, query.Sha256Hash, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new WorkspaceHooksTrustDecision(true));
            }

            if (_trustedHashes.ContainsKey(key))
            {
                return Task.FromResult(new WorkspaceHooksTrustDecision(
                    false,
                    $"Workspace hooks file '{query.HooksFilePath}' SHA-256 hash changed ({query.Sha256Hash}) and requires re-trust."));
            }

            return Task.FromResult(new WorkspaceHooksTrustDecision(
                false,
                $"Workspace hooks file '{query.HooksFilePath}' (SHA-256: {query.Sha256Hash}) is untrusted."));
        }
    }

    private static (string WorkspaceRoot, string HooksFilePath) NormalizeKey(string workspaceRoot, string hooksFilePath)
        => (
            Path.GetFullPath(string.IsNullOrWhiteSpace(workspaceRoot) ? "." : workspaceRoot).ToLowerInvariant(),
            Path.GetFullPath(hooksFilePath).ToLowerInvariant()
        );
}
