using System.Net;
using System.Text.Json;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Context;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Memory;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Automation;

public sealed record AutomationExecutionContext(
    AutomationDto Automation,
    string RunId,
    string SessionId,
    string TurnId,
    DateTimeOffset? ScheduledFireAt,
    string TriggerSource);

public sealed record AutomationExecutionOutcome(
    string Status,
    string Output,
    string? SessionId,
    string? TurnId,
    string? ModelId,
    int StepsExecuted,
    int PromptTokens,
    int CompletionTokens,
    double EstimatedCredits,
    string? StopReason);

/// <summary>
/// Executes scheduled/manual automations headlessly using the full AgentLoop inside
/// an isolated session_kind='automation' session with DontAsk/ReadOnly permissions,
/// timeout, step/credit/daily caps, and SQLite persistence.
/// </summary>
public sealed class HeadlessAutomationExecutor
{
    private readonly AppDatabase _db;
    private readonly CloudApiClient _cloudApi;
    private readonly SkillLoader _skills;
    private readonly ExpertManager _experts;
    private readonly MemoryService _memory;
    private readonly WorkspaceRuleLoader _ruleLoader;
    private readonly Func<AgentLoop> _agentLoopFactory;
    private readonly Func<string?, AgentLoop>? _scopedAgentLoopFactory;
    private readonly Action<string, object>? _emit;

    public HeadlessAutomationExecutor(
        AppDatabase db,
        CloudApiClient cloudApi,
        SkillLoader skills,
        ExpertManager experts,
        MemoryService memory,
        WorkspaceRuleLoader ruleLoader,
        Func<AgentLoop> agentLoopFactory,
        Action<string, object>? emit = null,
        Func<string?, AgentLoop>? scopedAgentLoopFactory = null)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _cloudApi = cloudApi ?? throw new ArgumentNullException(nameof(cloudApi));
        _skills = skills ?? throw new ArgumentNullException(nameof(skills));
        _experts = experts ?? throw new ArgumentNullException(nameof(experts));
        _memory = memory ?? throw new ArgumentNullException(nameof(memory));
        _ruleLoader = ruleLoader ?? throw new ArgumentNullException(nameof(ruleLoader));
        _agentLoopFactory = agentLoopFactory ?? throw new ArgumentNullException(nameof(agentLoopFactory));
        _emit = emit;
        _scopedAgentLoopFactory = scopedAgentLoopFactory;
    }

    public async Task<AutomationExecutionOutcome> ExecuteAsync(
        AutomationExecutionContext context,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var automation = context.Automation;

        // 1. Verify authenticated session
        var authSession = await _cloudApi.TokenStore.LoadSessionAsync(ct).ConfigureAwait(false);
        if (authSession is null || string.IsNullOrWhiteSpace(authSession.Token))
        {
            return new AutomationExecutionOutcome(
                Status: "error",
                Output: "Automation skipped: user is not signed in.",
                SessionId: null,
                TurnId: context.TurnId,
                ModelId: automation.ModelId,
                StepsExecuted: 0,
                PromptTokens: 0,
                CompletionTokens: 0,
                EstimatedCredits: 0,
                StopReason: "unauthenticated");
        }

        // 2. Check daily credits cap before calling cloud API
        var usedToday = _db.GetAutomationDailyCreditsUsed(automation.Id, DateTimeOffset.UtcNow);
        if (automation.DailyCreditsCap > 0 && usedToday >= automation.DailyCreditsCap)
        {
            return new AutomationExecutionOutcome(
                Status: "error",
                Output: $"Daily credits cap reached ({usedToday:F2} / {automation.DailyCreditsCap:F2}).",
                SessionId: null,
                TurnId: context.TurnId,
                ModelId: automation.ModelId,
                StepsExecuted: 0,
                PromptTokens: 0,
                CompletionTokens: 0,
                EstimatedCredits: 0,
                StopReason: "daily_credits_cap_exceeded");
        }

        // 3. Check account billing balance if endpoint is available
        try
        {
            var billing = await _cloudApi.GetBillingSummaryAsync(ct).ConfigureAwait(false);
            if (billing.CreditsBalance <= 0)
            {
                return new AutomationExecutionOutcome(
                    Status: "error",
                    Output: "Automation skipped: insufficient account credits.",
                    SessionId: null,
                    TurnId: context.TurnId,
                    ModelId: automation.ModelId,
                    StepsExecuted: 0,
                    PromptTokens: 0,
                    CompletionTokens: 0,
                    EstimatedCredits: 0,
                    StopReason: "insufficient_credits");
            }
        }
        catch (CloudApiException cex) when (cex.StatusCode == HttpStatusCode.Unauthorized)
        {
            return new AutomationExecutionOutcome(
                Status: "error",
                Output: $"Automation authentication failed: {cex.Message}",
                SessionId: null,
                TurnId: context.TurnId,
                ModelId: automation.ModelId,
                StepsExecuted: 0,
                PromptTokens: 0,
                CompletionTokens: 0,
                EstimatedCredits: 0,
                StopReason: "unauthenticated");
        }
        catch (CloudApiException cex) when (
            cex.StatusCode == HttpStatusCode.PaymentRequired ||
            string.Equals(cex.ErrorCode, "INSUFFICIENT_CREDITS", StringComparison.OrdinalIgnoreCase))
        {
            return new AutomationExecutionOutcome(
                Status: "error",
                Output: $"Automation paused due to insufficient credits: {cex.Message}",
                SessionId: null,
                TurnId: context.TurnId,
                ModelId: automation.ModelId,
                StepsExecuted: 0,
                PromptTokens: 0,
                CompletionTokens: 0,
                EstimatedCredits: 0,
                StopReason: "insufficient_credits");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Billing endpoint may not be mocked in isolated offline tests; proceed and let model-gateway enforce balance.
        }

        // 4. Resolve modelId
        var modelId = automation.ModelId;
        if (string.IsNullOrWhiteSpace(modelId))
        {
            try
            {
                var catalog = await _cloudApi.GetModelsAsync(ct).ConfigureAwait(false);
                modelId = catalog.Models.FirstOrDefault(m => m.Accessible)?.Id
                    ?? catalog.Models.FirstOrDefault()?.Id;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                modelId = null;
            }
        }

        if (string.IsNullOrWhiteSpace(modelId))
        {
            return new AutomationExecutionOutcome(
                Status: "error",
                Output: "Automation failed: no accessible model ID configured.",
                SessionId: null,
                TurnId: context.TurnId,
                ModelId: null,
                StepsExecuted: 0,
                PromptTokens: 0,
                CompletionTokens: 0,
                EstimatedCredits: 0,
                StopReason: "no_model");
        }

        // 5. Create isolated session_kind='automation' session + epoch baseline (never mutate shared _skills singleton)
        string? workspaceRoot = null;
        if (!string.IsNullOrWhiteSpace(automation.WorkspaceId))
        {
            var ws = _db.GetWorkspace(automation.WorkspaceId);
            if (ws is not null && Directory.Exists(ws.Path))
            {
                workspaceRoot = ws.Path;
            }
        }

        _db.EnsureSession(
            context.SessionId,
            $"[Auto] {automation.Name}",
            modelId,
            automation.WorkspaceId,
            automation.ExpertId,
            WorkModes.Standard,
            sessionKind: "automation",
            automationRunId: context.RunId);

        var epochId = $"ep_{Guid.NewGuid():N}"[..16];
        var cacheKey = PromptAssembler.ComputePromptCacheKey(automation.WorkspaceId, context.SessionId, epochId);
        var (expertPrompt, skillFilter) = ResolveExpertBaseline(automation.ExpertId);
        using var scopedSkills = new SkillLoader(_skills.SkillsRoot, workspaceRoot);
        var skillsSummary = scopedSkills.BuildSystemPromptSummary(skillFilter);
        var memories = _memory.List(automation.WorkspaceId, PromptAssembler.MaxFrozenMemories);
        var baselineRules = WorkspaceRuleLoader.FormatForZoneB(_ruleLoader.LoadBaselineRules(workspaceRoot));
        var baseline = PromptAssembler.BuildFrozenBaseline(new FrozenBaselineInput(
            BasePrompt: null,
            ExpertSystemPrompt: expertPrompt,
            PrebuiltSkillsSummary: string.IsNullOrWhiteSpace(skillsSummary) ? null : skillsSummary,
            Memories: memories,
            WorkspaceRules: baselineRules.Count > 0 ? baselineRules : null));
        _db.SaveSessionEpochBaseline(context.SessionId, epochId, cacheKey, baseline.Sha256Hash, baseline.Text);

        var now = DateTimeOffset.UtcNow;
        var userMsg = new ChatMessageDto(Guid.NewGuid().ToString("N"), "user", automation.Prompt, now, modelId, false);
        var assistantMsgId = Guid.NewGuid().ToString("N");
        var assistantMsg = new ChatMessageDto(assistantMsgId, "assistant", string.Empty, now.AddMilliseconds(1), modelId, true);
        _db.InsertMessage(context.SessionId, userMsg, epochId, status: "completed");
        _db.InsertMessage(context.SessionId, assistantMsg, epochId, status: "streaming");

        var assembled = PromptAssembler.Assemble(new PromptAssemblyInput(
            History: [],
            CurrentUserMessage: new ChatCompletionMessage("user", automation.Prompt),
            FrozenBaselineText: baseline.Text,
            CompactionAnchor: null,
            ContextReminder: null));

        // Headless execution must NEVER block on interactive confirmation prompts.
        var normalizedPerm = PermissionModes.Normalize(automation.PermissionMode);
        var headlessPerm = normalizedPerm == PermissionModes.ReadOnly
            ? PermissionModes.ReadOnly
            : PermissionModes.DontAsk;

        var maxSteps = Math.Clamp(automation.MaxStepsPerRun, 1, AgentLoop.MaxLoopIterations);
        var remainingDailyCredits = automation.DailyCreditsCap > 0
            ? Math.Max(0.01, automation.DailyCreditsCap - usedToday)
            : double.PositiveInfinity;
        var maxRunCredits = automation.MaxCreditsPerRun > 0
            ? Math.Min(automation.MaxCreditsPerRun, remainingDailyCredits)
            : remainingDailyCredits;
        var budgetTracker = new TurnBudgetTracker(maxSteps, maxRunCredits);

        var timeoutSec = Math.Clamp(automation.TimeoutSeconds, 10, 3600);
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        try
        {
            var loop = _scopedAgentLoopFactory is not null
                ? _scopedAgentLoopFactory(workspaceRoot)
                : _agentLoopFactory();
            var loopResult = await loop.ExecuteAsync(
                context.SessionId,
                context.TurnId,
                assistantMsgId,
                modelId,
                assembled.ZoneCAndDMessages.ToList(),
                workspaceRoot,
                headlessPerm,
                _emit ?? ((_, _) => { }),
                linkedCts.Token,
                persistToDb: true,
                allowSubagents: true,
                workMode: WorkModes.Standard,
                workspaceId: automation.WorkspaceId,
                expertId: automation.ExpertId,
                frozenBaselineText: baseline.Text,
                epochId: epochId,
                promptCacheKey: cacheKey,
                initialNonCurrentCount: assembled.NonCurrentZoneCMessageCount,
                maxStepsOverride: maxSteps,
                budgetTracker: budgetTracker,
                nonInteractive: true).ConfigureAwait(false);

            var usage = loopResult.UsageSummary;
            return new AutomationExecutionOutcome(
                Status: "completed",
                Output: loopResult.FinalContent,
                SessionId: context.SessionId,
                TurnId: context.TurnId,
                ModelId: modelId,
                StepsExecuted: usage?.StepCount ?? 0,
                PromptTokens: usage?.PromptTokens ?? 0,
                CompletionTokens: usage?.CompletionTokens ?? 0,
                EstimatedCredits: usage?.EstimatedCredits ?? 0,
                StopReason: loopResult.FinishReason ?? "stop");
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            if (string.Equals(_db.GetMessageStatus(assistantMsgId), "streaming", StringComparison.Ordinal))
            {
                _db.UpdateMessageStatus(assistantMsgId, "aborted");
            }
            return new AutomationExecutionOutcome(
                Status: "error",
                Output: $"Automation timed out after {timeoutSec}s.",
                SessionId: context.SessionId,
                TurnId: context.TurnId,
                ModelId: modelId,
                StepsExecuted: budgetTracker.TotalSteps,
                PromptTokens: budgetTracker.PromptTokens,
                CompletionTokens: budgetTracker.CompletionTokens,
                EstimatedCredits: budgetTracker.EstimatedCredits,
                StopReason: "timeout");
        }
        catch (OperationCanceledException)
        {
            if (string.Equals(_db.GetMessageStatus(assistantMsgId), "streaming", StringComparison.Ordinal))
            {
                _db.UpdateMessageStatus(assistantMsgId, "aborted");
            }
            return new AutomationExecutionOutcome(
                Status: "aborted",
                Output: "Automation run aborted.",
                SessionId: context.SessionId,
                TurnId: context.TurnId,
                ModelId: modelId,
                StepsExecuted: budgetTracker.TotalSteps,
                PromptTokens: budgetTracker.PromptTokens,
                CompletionTokens: budgetTracker.CompletionTokens,
                EstimatedCredits: budgetTracker.EstimatedCredits,
                StopReason: "aborted");
        }
        catch (Exception ex)
        {
            if (string.Equals(_db.GetMessageStatus(assistantMsgId), "streaming", StringComparison.Ordinal))
            {
                _db.UpdateMessageStatus(assistantMsgId, "error");
            }
            return new AutomationExecutionOutcome(
                Status: "error",
                Output: ex.Message,
                SessionId: context.SessionId,
                TurnId: context.TurnId,
                ModelId: modelId,
                StepsExecuted: budgetTracker.TotalSteps,
                PromptTokens: budgetTracker.PromptTokens,
                CompletionTokens: budgetTracker.CompletionTokens,
                EstimatedCredits: budgetTracker.EstimatedCredits,
                StopReason: ex is CloudApiException cex ? cex.ErrorCode : "execution_error");
        }
    }

    private (string? ExpertSystemPrompt, IReadOnlyList<string>? SkillFilter) ResolveExpertBaseline(string? expertId)
    {
        if (string.IsNullOrWhiteSpace(expertId))
        {
            return (null, null);
        }

        var expert = _experts.GetExpert(expertId);
        if (expert is not null)
        {
            var filter = expert.EnabledSkills.Count > 0 ? expert.EnabledSkills : null;
            return (expert.SystemPrompt, filter);
        }

        var seed = _experts.GetSeedExpert(expertId);
        return seed is not null ? (seed.SystemPrompt, null) : (null, null);
    }
}
