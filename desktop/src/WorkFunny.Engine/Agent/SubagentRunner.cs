using System.Diagnostics;
using System.Text;
using System.Text.Json;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Context;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Hooks;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Agent;

/// <summary>
/// Launches isolated, parallel AgentLoop instances for spawn_subagent tool calls
/// with preset/tier model routing, shared turn budget tracking, hooks, and SQLite subagent_runs persistence.
/// </summary>
public sealed class SubagentRunner
{
    public const int DefaultMaxConcurrentSubagents = 4;

    private readonly Func<AgentLoop> _loopFactory;
    private readonly ExpertManager _experts;
    private readonly SkillLoader _skills;
    private readonly AppDatabase? _db;
    private readonly SubagentModelRouter? _modelRouter;
    private readonly AgentHookEngine? _hookEngine;
    private readonly SemaphoreSlim _concurrencyLimiter;

    public SubagentRunner(
        Func<AgentLoop> loopFactory,
        ExpertManager experts,
        SkillLoader skills,
        int maxConcurrentSubagents = DefaultMaxConcurrentSubagents,
        AppDatabase? db = null,
        SubagentModelRouter? modelRouter = null,
        AgentHookEngine? hookEngine = null)
    {
        _loopFactory = loopFactory;
        _experts = experts;
        _skills = skills;
        _db = db;
        _modelRouter = modelRouter;
        _hookEngine = hookEngine;
        var limit = Math.Max(1, maxConcurrentSubagents);
        _concurrencyLimiter = new SemaphoreSlim(limit, limit);
    }

    public async Task<string> RunAsync(
        string sessionId,
        string turnId,
        string role,
        string task,
        string modelId,
        string? workspaceRoot,
        string workspaceScope,
        IReadOnlyList<string>? allowedTools,
        string? expertId,
        Action<string, object> emit,
        CancellationToken ct,
        string parentPermissionMode = PermissionModes.Default,
        string? workspaceId = null,
        string workMode = WorkModes.Standard,
        string? preset = null,
        string? modelTierOverride = null,
        int? maxStepsOverride = null,
        TurnBudgetTracker? budgetTracker = null,
        string? resumeSubagentId = null,
        string? parentToolCallId = null,
        IReadOnlyList<string>? allowedPaths = null,
        IReadOnlyList<string>? disallowedTools = null,
        string? outputJsonSchema = null,
        TurnSecurityContext? securityContext = null,
        IReadOnlyList<string>? parentAllowedPaths = null,
        CustomAgentBashRulesDto? parentBashRules = null)
    {
        var result = await RunWithResultAsync(
            sessionId,
            turnId,
            role,
            task,
            modelId,
            workspaceRoot,
            workspaceScope,
            allowedTools,
            expertId,
            emit,
            ct,
            parentPermissionMode,
            workspaceId,
            workMode,
            preset,
            modelTierOverride,
            maxStepsOverride,
            budgetTracker,
            resumeSubagentId,
            parentToolCallId,
            allowedPaths,
            disallowedTools,
            outputJsonSchema,
            securityContext,
            parentAllowedPaths,
            parentBashRules).ConfigureAwait(false);
        return result.FinalContent;
    }

    public Task<SubagentRunResult> RunWithResultAsync(
        string sessionId,
        string turnId,
        string role,
        string task,
        string modelId,
        string? workspaceRoot,
        string workspaceScope,
        IReadOnlyList<string>? allowedTools,
        string? expertId,
        Action<string, object> emit,
        CancellationToken ct,
        string parentPermissionMode = PermissionModes.Default,
        string? workspaceId = null,
        string workMode = WorkModes.Standard,
        string? preset = null,
        string? modelTierOverride = null,
        int? maxStepsOverride = null,
        TurnBudgetTracker? budgetTracker = null,
        string? resumeSubagentId = null,
        string? parentToolCallId = null,
        IReadOnlyList<string>? allowedPaths = null,
        IReadOnlyList<string>? disallowedTools = null,
        string? outputJsonSchema = null,
        TurnSecurityContext? securityContext = null,
        IReadOnlyList<string>? parentAllowedPaths = null,
        CustomAgentBashRulesDto? parentBashRules = null)
    {
        return Task.Run(async () =>
        {
            var effectiveWorkMode = WorkModes.IsValid(workMode) ? workMode : WorkModes.Standard;
            var isReadOnlyWorkMode = effectiveWorkMode is WorkModes.Plan or WorkModes.Ask;

            // Load previous subagent_run if resuming within the same session (no privilege escalation allowed).
            SubagentRunRecordDto? resumedRun = null;
            if (!string.IsNullOrWhiteSpace(resumeSubagentId) && _db is not null)
            {
                var loaded = _db.GetSubagentRun(resumeSubagentId.Trim());
                if (loaded is not null && string.Equals(loaded.SessionId, sessionId, StringComparison.Ordinal))
                {
                    resumedRun = loaded;
                }
            }

            var subagentId = resumedRun?.Id ?? Guid.NewGuid().ToString("N")[..12];
            var createdAt = resumedRun?.CreatedAt ?? DateTimeOffset.UtcNow;
            var sw = Stopwatch.StartNew();

            var customAgent = _experts.ResolveCustomAgent(preset ?? expertId ?? role, workspaceRoot);

            // Resolve routing via SubagentModelRouter & SubagentPresets (preserve resumedRun.Preset on resume)
            var effectiveTierOverride = isReadOnlyWorkMode
                ? ModelTiers.Fast
                : (modelTierOverride ?? customAgent?.ModelTier);
            var requestedScope = !string.IsNullOrWhiteSpace(workspaceScope)
                ? workspaceScope
                : customAgent?.WorkspaceScope;
            if (resumedRun is not null && string.Equals(resumedRun.WorkspaceScope, "readonly", StringComparison.OrdinalIgnoreCase))
            {
                requestedScope = "readonly";
            }

            var presetOrRoleForRouting = resumedRun is not null
                ? (!string.IsNullOrWhiteSpace(resumedRun.Preset) ? resumedRun.Preset : resumedRun.Role)
                : (preset ?? role);

            var requestedAllowedWithAgent = IntersectAllowlists(customAgent?.AllowedTools, allowedTools);
            var effectiveMaxStepsReq = maxStepsOverride ?? customAgent?.MaxSteps;

            SubagentRoutingPlan routingPlan;
            if (_modelRouter is not null)
            {
                routingPlan = await _modelRouter.ResolvePresetRoutingAsync(
                    presetOrRoleForRouting,
                    parentModelId: modelId,
                    requestedTierOverride: effectiveTierOverride,
                    requestedScope: requestedScope,
                    requestedMaxSteps: effectiveMaxStepsReq,
                    requestedAllowedTools: requestedAllowedWithAgent,
                    isReadOnlyWorkMode: isReadOnlyWorkMode,
                    ct: ct).ConfigureAwait(false);
            }
            else
            {
                var resolvedPreset = SubagentPresets.Resolve(presetOrRoleForRouting);
                var baseScope = resolvedPreset?.WorkspaceScope ?? customAgent?.WorkspaceScope ?? "readonly";
                var fallbackScope = isReadOnlyWorkMode ||
                    string.Equals(requestedScope, "readonly", StringComparison.OrdinalIgnoreCase) ||
                    (resolvedPreset is not null && string.Equals(baseScope, "readonly", StringComparison.OrdinalIgnoreCase))
                    ? "readonly"
                    : (requestedScope ?? baseScope);
                var fallbackAllowed = IntersectAllowlists(resolvedPreset?.AllowedTools, requestedAllowedWithAgent);
                routingPlan = new SubagentRoutingPlan(
                    ModelId: modelId,
                    Tier: effectiveTierOverride ?? resolvedPreset?.ModelTier ?? ModelTiers.Inherit,
                    CreditMultiplier: 1.0,
                    WorkspaceScope: fallbackScope,
                    MaxSteps: effectiveMaxStepsReq ?? resolvedPreset?.MaxSteps ?? 15,
                    AllowedTools: fallbackAllowed,
                    DisallowedTools: resolvedPreset?.DisallowedTools ?? ["spawn_subagent"],
                    SupportsOutputSchema: resolvedPreset?.SupportsOutputSchema ?? customAgent?.SupportsOutputSchema ?? false,
                    UsedFallback: false,
                    PresetName: resolvedPreset?.Name ?? customAgent?.Id);
            }

            var effectivePresetName = !string.IsNullOrWhiteSpace(resumedRun?.Preset)
                ? resumedRun!.Preset
                : (routingPlan.PresetName ?? customAgent?.Id);

            // Enforce monotonic privilege downgrade
            var effectiveScope = isReadOnlyWorkMode ||
                string.Equals(routingPlan.WorkspaceScope, "readonly", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(customAgent?.WorkspaceScope, "readonly", StringComparison.OrdinalIgnoreCase)
                ? "readonly"
                : routingPlan.WorkspaceScope;
            if (resumedRun is not null && string.Equals(resumedRun.WorkspaceScope, "readonly", StringComparison.OrdinalIgnoreCase))
            {
                effectiveScope = "readonly";
            }

            var requestedMode = !isReadOnlyWorkMode && string.Equals(effectiveScope, "write", StringComparison.OrdinalIgnoreCase)
                ? PermissionModes.Default
                : PermissionModes.ReadOnly;
            var mode = PermissionGuard.MinPrivilege(parentPermissionMode, requestedMode);

            var targetModelId = routingPlan.ModelId;

            emit("subagent.started", new SubagentStartedEvent(
                sessionId,
                turnId,
                subagentId,
                role,
                task,
                expertId,
                ModelId: targetModelId,
                Preset: effectivePresetName));

            // Fire SubagentStart hook if configured
            if (_hookEngine is not null)
            {
                var startHook = await _hookEngine.ExecuteAsync(new HookContext
                {
                    SessionId = sessionId,
                    TurnId = turnId,
                    Event = HookEvent.SubagentStart,
                    WorkspaceRoot = workspaceRoot ?? string.Empty,
                    PermissionMode = mode,
                    WorkMode = effectiveWorkMode,
                    SubagentId = subagentId,
                    SubagentRole = role,
                    Target = targetModelId
                }, ct).ConfigureAwait(false);

                if (startHook.IsBlocked)
                {
                    sw.Stop();
                    var blockedMsg = $"Subagent '{role}' blocked by SubagentStart hook: {startHook.BlockReason}";
                    emit("subagent.completed", new SubagentCompletedEvent(
                        sessionId, turnId, subagentId, role, "error", blockedMsg, sw.ElapsedMilliseconds,
                        ModelId: targetModelId, Preset: effectivePresetName));
                    return new SubagentRunResult(subagentId, blockedMsg, ModelId: targetModelId, Preset: effectivePresetName);
                }
            }

            var mergedAgentAndCallerPaths = IntersectAllowedPaths(customAgent?.AllowedPaths, allowedPaths, workspaceRoot);
            var mergedWithParentPaths = IntersectAllowedPaths(parentAllowedPaths, mergedAgentAndCallerPaths, workspaceRoot);
            var effectiveAllowedPaths = IntersectAllowedPaths(resumedRun?.AllowedPaths, mergedWithParentPaths, workspaceRoot);

            var systemSb = new StringBuilder();
            systemSb.AppendLine($"You are a focused subagent with role '{role}'. Complete the assigned task concisely and return only the verified findings.");
            if (effectiveAllowedPaths is { Count: > 0 })
            {
                systemSb.AppendLine($"Allowed path scope: {string.Join(", ", effectiveAllowedPaths)}.");
            }
            if (!string.IsNullOrWhiteSpace(outputJsonSchema))
            {
                systemSb.AppendLine($"Return structured JSON matching this schema:\n{outputJsonSchema}");
            }

            if (customAgent is not null)
            {
                var customPrompt = ExpertManager.ComposeCustomAgentSystemPrompt(customAgent);
                if (!string.IsNullOrWhiteSpace(customPrompt))
                {
                    systemSb.AppendLine();
                    systemSb.AppendLine(customPrompt);
                }
                var agentSkillSummary = _skills.BuildSystemPromptSummary(customAgent.EnabledSkills);
                if (!string.IsNullOrEmpty(agentSkillSummary))
                {
                    systemSb.AppendLine();
                    systemSb.AppendLine(agentSkillSummary);
                }
                if (!isReadOnlyWorkMode &&
                    string.IsNullOrWhiteSpace(modelTierOverride) &&
                    string.IsNullOrWhiteSpace(customAgent.ModelTier) &&
                    !string.IsNullOrWhiteSpace(customAgent.Model))
                {
                    targetModelId = customAgent.Model;
                }
            }
            else if (!string.IsNullOrWhiteSpace(expertId))
            {
                var expert = _experts.GetExpert(expertId);
                if (expert is not null)
                {
                    systemSb.AppendLine();
                    systemSb.AppendLine(expert.SystemPrompt);
                    var skillSummary = _skills.BuildSystemPromptSummary(expert.EnabledSkills);
                    if (!string.IsNullOrEmpty(skillSummary))
                    {
                        systemSb.AppendLine();
                        systemSb.AppendLine(skillSummary);
                    }
                    if (!isReadOnlyWorkMode &&
                        string.IsNullOrWhiteSpace(effectivePresetName) &&
                        string.IsNullOrWhiteSpace(modelTierOverride) &&
                        !string.IsNullOrWhiteSpace(expert.DefaultModel))
                    {
                        targetModelId = expert.DefaultModel;
                    }
                }
                else
                {
                    var seed = _experts.GetSeedExpert(expertId);
                    if (seed is not null)
                    {
                        _experts.EnsureSeedSkillsInstalled(seed);
                        systemSb.AppendLine();
                        systemSb.AppendLine(ExpertManager.ComposeSeedSystemPrompt(seed));
                        var seedSkillSummary = _skills.BuildSystemPromptSummary(
                            seed.RecommendedSkills is { Count: > 0 } ? seed.RecommendedSkills : null);
                        if (!string.IsNullOrEmpty(seedSkillSummary))
                        {
                            systemSb.AppendLine();
                            systemSb.AppendLine(seedSkillSummary);
                        }
                    }
                }
            }

            var systemPromptText = systemSb.ToString().TrimEnd();
            List<ChatCompletionMessage> conversation;
            if (resumedRun is not null && !string.IsNullOrWhiteSpace(resumedRun.MessagesJson))
            {
                List<ChatCompletionMessage> deserialized;
                try
                {
                    deserialized = JsonSerializer.Deserialize<List<ChatCompletionMessage>>(resumedRun.MessagesJson, RpcJsonOptions.Default)
                        ?? new List<ChatCompletionMessage>();
                }
                catch
                {
                    deserialized = new List<ChatCompletionMessage>();
                }

                var normalized = deserialized
                    .Where(m => m is not null)
                    .Select(m => m with { Content = NormalizeMessageContent(m.Content) })
                    .ToList();

                conversation = PromptAssembler.RepairDanglingHistory(normalized);
                if (conversation.Count > 0 && string.Equals(conversation[0].Role, "system", StringComparison.OrdinalIgnoreCase))
                {
                    conversation[0] = new ChatCompletionMessage("system", systemPromptText);
                }
                else
                {
                    conversation.Insert(0, new ChatCompletionMessage("system", systemPromptText));
                }
                conversation.Add(new ChatCompletionMessage("user", task));
            }
            else
            {
                conversation = new List<ChatCompletionMessage>
                {
                    new("system", systemPromptText),
                    new("user", task)
                };
            }

            var disallowedFilter = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "spawn_subagent" };
            if (routingPlan.DisallowedTools is { Count: > 0 })
            {
                foreach (var d in routingPlan.DisallowedTools)
                {
                    if (!string.IsNullOrWhiteSpace(d)) disallowedFilter.Add(d);
                }
            }
            if (disallowedTools is { Count: > 0 })
            {
                foreach (var d in disallowedTools)
                {
                    if (!string.IsNullOrWhiteSpace(d)) disallowedFilter.Add(d);
                }
            }
            if (customAgent?.DisallowedTools is { Count: > 0 })
            {
                foreach (var d in customAgent.DisallowedTools)
                {
                    if (!string.IsNullOrWhiteSpace(d)) disallowedFilter.Add(d);
                }
            }
            if (resumedRun?.DisallowedTools is { Count: > 0 })
            {
                foreach (var d in resumedRun.DisallowedTools)
                {
                    if (!string.IsNullOrWhiteSpace(d)) disallowedFilter.Add(d);
                }
            }

            var narrowedAllowed = IntersectAllowlists(resumedRun?.AllowedTools, routingPlan.AllowedTools);
            IReadOnlyList<string>? persistedAllowedTools = narrowedAllowed is not null
                ? narrowedAllowed.Where(t => !disallowedFilter.Contains(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                : null;
            IReadOnlyList<string> persistedDisallowedTools = disallowedFilter
                .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
                .ToList();

            HashSet<string>? toolFilter = null;
            if (persistedAllowedTools is not null)
            {
                toolFilter = new HashSet<string>(persistedAllowedTools, StringComparer.OrdinalIgnoreCase);
                if (toolFilter.Count == 0)
                {
                    toolFilter.Add("__no_tools_allowed__");
                }
            }

            var subagentBudgetSlice = budgetTracker?.CreateSubagentSlice(subagentId, routingPlan.MaxSteps);

            // Persist initial running record in subagent_runs
            _db?.SaveSubagentRun(new SubagentRunRecordDto(
                Id: subagentId,
                SessionId: sessionId,
                TurnId: turnId,
                ParentToolCallId: parentToolCallId ?? string.Empty,
                Role: role,
                Preset: effectivePresetName,
                ModelId: targetModelId,
                WorkspaceScope: effectiveScope,
                Status: "running",
                TaskPrompt: task,
                FinalResult: null,
                MessagesJson: JsonSerializer.Serialize(conversation, RpcJsonOptions.Default),
                StepsExecuted: resumedRun?.StepsExecuted ?? 0,
                PromptTokens: resumedRun?.PromptTokens ?? 0,
                CompletionTokens: resumedRun?.CompletionTokens ?? 0,
                CachedTokens: resumedRun?.CachedTokens ?? 0,
                EstimatedCredits: resumedRun?.EstimatedCredits ?? 0,
                DurationMs: 0,
                CreatedAt: createdAt,
                UpdatedAt: DateTimeOffset.UtcNow,
                AllowedTools: persistedAllowedTools,
                DisallowedTools: persistedDisallowedTools,
                AllowedPaths: effectiveAllowedPaths));

            var transcriptRecorder = new SubagentTranscriptRecorder();

            await _concurrencyLimiter.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var isolatedToolActivation = new SessionToolActivationState();
                var loop = _loopFactory();
                var loopResult = await loop.ExecuteAsync(
                    sessionId,
                    turnId,
                    assistantMessageId: $"sub_{subagentId}",
                    targetModelId,
                    conversation,
                    workspaceRoot,
                    mode,
                    (evtName, payload) =>
                    {
                        transcriptRecorder.OnEvent(evtName, payload);
                        if (evtName == "tool.start" && payload is ToolStartEvent ts)
                        {
                            emit("subagent.step", new SubagentStepEvent(sessionId, turnId, subagentId, role, $"Running {ts.ToolName}"));
                        }
                    },
                    ct,
                    persistToDb: false,
                    allowedToolNames: toolFilter,
                    allowSubagents: false,
                    workMode: effectiveWorkMode,
                    subagentId: subagentId,
                    workspaceId: workspaceId,
                    expertId: expertId,
                    maxStepsOverride: routingPlan.MaxSteps,
                    subagentBudgetSlice: subagentBudgetSlice,
                    allowedPathPrefixes: effectiveAllowedPaths,
                    securityContext: securityContext,
                    disallowedToolNames: disallowedFilter,
                    toolActivationState: isolatedToolActivation,
                    bashRules: customAgent?.Bash ?? parentBashRules).ConfigureAwait(false);

                sw.Stop();
                var finalText = loopResult.FinalContent;

                if (_hookEngine is not null)
                {
                    var stopHook = await _hookEngine.ExecuteAsync(new HookContext
                    {
                        SessionId = sessionId,
                        TurnId = turnId,
                        Event = HookEvent.SubagentStop,
                        WorkspaceRoot = workspaceRoot ?? string.Empty,
                        PermissionMode = mode,
                        WorkMode = effectiveWorkMode,
                        SubagentId = subagentId,
                        SubagentRole = role,
                        ToolOutput = finalText
                    }, ct).ConfigureAwait(false);

                    if (!string.IsNullOrWhiteSpace(stopHook.CombinedAdditionalContext))
                    {
                        finalText = $"{finalText}\n\n{stopHook.CombinedAdditionalContext}".Trim();
                    }
                }

                var updatedHistory = transcriptRecorder.BuildCompletedHistory(conversation, finalText);

                var usage = loopResult.UsageSummary;
                _db?.SaveSubagentRun(new SubagentRunRecordDto(
                    Id: subagentId,
                    SessionId: sessionId,
                    TurnId: turnId,
                    ParentToolCallId: parentToolCallId ?? string.Empty,
                    Role: role,
                    Preset: effectivePresetName,
                    ModelId: targetModelId,
                    WorkspaceScope: effectiveScope,
                    Status: "completed",
                    TaskPrompt: task,
                    FinalResult: finalText,
                    MessagesJson: JsonSerializer.Serialize(updatedHistory, RpcJsonOptions.Default),
                    StepsExecuted: (resumedRun?.StepsExecuted ?? 0) + (usage?.StepCount ?? 0),
                    PromptTokens: (resumedRun?.PromptTokens ?? 0) + (usage?.PromptTokens ?? 0),
                    CompletionTokens: (resumedRun?.CompletionTokens ?? 0) + (usage?.CompletionTokens ?? 0),
                    CachedTokens: (resumedRun?.CachedTokens ?? 0) + (usage?.CachedTokens ?? 0),
                    EstimatedCredits: Math.Round((resumedRun?.EstimatedCredits ?? 0) + (usage?.EstimatedCredits ?? 0), 4),
                    DurationMs: sw.ElapsedMilliseconds,
                    CreatedAt: createdAt,
                    UpdatedAt: DateTimeOffset.UtcNow,
                    AllowedTools: persistedAllowedTools,
                    DisallowedTools: persistedDisallowedTools,
                    AllowedPaths: effectiveAllowedPaths));

                emit("subagent.completed", new SubagentCompletedEvent(
                    sessionId,
                    turnId,
                    subagentId,
                    role,
                    "completed",
                    finalText,
                    sw.ElapsedMilliseconds,
                    usage,
                    ModelId: targetModelId,
                    Preset: effectivePresetName));
                return new SubagentRunResult(subagentId, finalText, usage, ModelId: targetModelId, Preset: effectivePresetName);
            }
            catch (OperationCanceledException)
            {
                sw.Stop();
                var partialHistory = transcriptRecorder.BuildPartialHistory(conversation);
                _db?.SaveSubagentRun(new SubagentRunRecordDto(
                    Id: subagentId,
                    SessionId: sessionId,
                    TurnId: turnId,
                    ParentToolCallId: parentToolCallId ?? string.Empty,
                    Role: role,
                    Preset: effectivePresetName,
                    ModelId: targetModelId,
                    WorkspaceScope: effectiveScope,
                    Status: "aborted",
                    TaskPrompt: task,
                    FinalResult: "Subagent aborted.",
                    MessagesJson: JsonSerializer.Serialize(partialHistory, RpcJsonOptions.Default),
                    StepsExecuted: resumedRun?.StepsExecuted ?? 0,
                    PromptTokens: resumedRun?.PromptTokens ?? 0,
                    CompletionTokens: resumedRun?.CompletionTokens ?? 0,
                    CachedTokens: resumedRun?.CachedTokens ?? 0,
                    EstimatedCredits: resumedRun?.EstimatedCredits ?? 0,
                    DurationMs: sw.ElapsedMilliseconds,
                    CreatedAt: createdAt,
                    UpdatedAt: DateTimeOffset.UtcNow,
                    AllowedTools: persistedAllowedTools,
                    DisallowedTools: persistedDisallowedTools,
                    AllowedPaths: effectiveAllowedPaths));
                emit("subagent.completed", new SubagentCompletedEvent(
                    sessionId, turnId, subagentId, role, "aborted", "Subagent aborted.", sw.ElapsedMilliseconds,
                    ModelId: targetModelId, Preset: effectivePresetName));
                throw;
            }
            catch (Exception ex)
            {
                sw.Stop();
                var partialHistory = transcriptRecorder.BuildPartialHistory(conversation);
                _db?.SaveSubagentRun(new SubagentRunRecordDto(
                    Id: subagentId,
                    SessionId: sessionId,
                    TurnId: turnId,
                    ParentToolCallId: parentToolCallId ?? string.Empty,
                    Role: role,
                    Preset: effectivePresetName,
                    ModelId: targetModelId,
                    WorkspaceScope: effectiveScope,
                    Status: "error",
                    TaskPrompt: task,
                    FinalResult: ex.Message,
                    MessagesJson: JsonSerializer.Serialize(partialHistory, RpcJsonOptions.Default),
                    StepsExecuted: resumedRun?.StepsExecuted ?? 0,
                    PromptTokens: resumedRun?.PromptTokens ?? 0,
                    CompletionTokens: resumedRun?.CompletionTokens ?? 0,
                    CachedTokens: resumedRun?.CachedTokens ?? 0,
                    EstimatedCredits: resumedRun?.EstimatedCredits ?? 0,
                    DurationMs: sw.ElapsedMilliseconds,
                    CreatedAt: createdAt,
                    UpdatedAt: DateTimeOffset.UtcNow,
                    AllowedTools: persistedAllowedTools,
                    DisallowedTools: persistedDisallowedTools,
                    AllowedPaths: effectiveAllowedPaths));
                emit("subagent.completed", new SubagentCompletedEvent(
                    sessionId, turnId, subagentId, role, "error", ex.Message, sw.ElapsedMilliseconds,
                    ModelId: targetModelId, Preset: effectivePresetName));
                return new SubagentRunResult(subagentId, $"Subagent '{role}' error: {ex.Message}", ModelId: targetModelId, Preset: effectivePresetName);
            }
            finally
            {
                _concurrencyLimiter.Release();
            }
        }, ct);
    }

    internal static object? NormalizeMessageContent(object? content)
    {
        if (content is JsonElement element)
        {
            return element.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                JsonValueKind.String => element.GetString(),
                _ => element.Clone()
            };
        }

        return content;
    }

    internal static IReadOnlyList<string>? IntersectAllowlists(
        IReadOnlyList<string>? first,
        IReadOnlyList<string>? second)
    {
        if (first is null)
        {
            return second?.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        if (second is null)
        {
            return first.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        var secondSet = new HashSet<string>(second.Where(t => !string.IsNullOrWhiteSpace(t)), StringComparer.OrdinalIgnoreCase);
        return first
            .Where(t => !string.IsNullOrWhiteSpace(t) && secondSet.Contains(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal static IReadOnlyList<string>? IntersectAllowedPaths(
        IReadOnlyList<string>? prior,
        IReadOnlyList<string>? requested,
        string? workspaceRoot)
    {
        var hasPrior = prior is { Count: > 0 };
        var hasRequested = requested is { Count: > 0 };
        if (!hasPrior)
        {
            return hasRequested
                ? requested!.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                : null;
        }

        if (!hasRequested)
        {
            return prior!.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        var priorItems = prior!
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => (Raw: p, Resolved: ResolveScopePath(p, workspaceRoot)))
            .ToList();
        var reqItems = requested!
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => (Raw: p, Resolved: ResolveScopePath(p, workspaceRoot)))
            .ToList();

        var narrowed = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var p in priorItems)
        {
            foreach (var r in reqItems)
            {
                if (IsPathWithinOrEqual(p.Resolved, r.Resolved))
                {
                    if (seen.Add(p.Resolved))
                    {
                        narrowed.Add(p.Raw);
                    }
                }
                else if (IsPathWithinOrEqual(r.Resolved, p.Resolved))
                {
                    if (seen.Add(r.Resolved))
                    {
                        narrowed.Add(r.Raw);
                    }
                }
            }
        }

        // Disjoint non-empty path allowlists must fail closed rather than falling back to unrestricted.
        return narrowed.Count > 0 ? narrowed : ["__workfunny_no_allowed_paths__"];
    }

    private static string ResolveScopePath(string path, string? workspaceRoot)
    {
        var full = Path.IsPathFullyQualified(path)
            ? Path.GetFullPath(path)
            : (!string.IsNullOrWhiteSpace(workspaceRoot)
                ? WorkspaceFileTools.ResolvePath(workspaceRoot, path)
                : Path.GetFullPath(Path.Combine(".", path)));
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static bool IsPathWithinOrEqual(string candidate, string parent)
        => string.Equals(candidate, parent, StringComparison.OrdinalIgnoreCase) ||
           PermissionGuard.IsInsideDirectory(parent, candidate);

    private sealed class SubagentTranscriptRecorder
    {
        private readonly object _lock = new();
        private readonly List<ChatCompletionMessage> _committedMessages = new();
        private readonly StringBuilder _currentStepText = new();
        private readonly List<(string Id, string Name, string ArgsJson)> _currentStepCalls = new();
        private readonly Dictionary<string, string> _currentStepResults = new(StringComparer.Ordinal);
        private string? _currentAssistantMessageId;

        public void OnEvent(string evtName, object payload)
        {
            lock (_lock)
            {
                switch (evtName)
                {
                    case "chat.delta" when payload is ChatDeltaEvent delta:
                        if (_currentAssistantMessageId is not null &&
                            !string.Equals(_currentAssistantMessageId, delta.MessageId, StringComparison.Ordinal))
                        {
                            FlushCurrentStepLocked(includeTextOnlyStep: false);
                        }
                        _currentAssistantMessageId ??= delta.MessageId;
                        if (!string.IsNullOrEmpty(delta.Text))
                        {
                            _currentStepText.Append(delta.Text);
                        }
                        break;

                    case "chat.stepUsage" when payload is TurnUsageLogDto usage:
                        if (_currentAssistantMessageId is not null &&
                            !string.Equals(_currentAssistantMessageId, usage.MessageId, StringComparison.Ordinal))
                        {
                            FlushCurrentStepLocked(includeTextOnlyStep: false);
                        }
                        _currentAssistantMessageId ??= usage.MessageId;
                        break;

                    case "tool.start" when payload is ToolStartEvent ts:
                        if (!_currentStepCalls.Any(c => string.Equals(c.Id, ts.ToolCallId, StringComparison.Ordinal)))
                        {
                            _currentStepCalls.Add((
                                ts.ToolCallId,
                                ts.ToolName,
                                string.IsNullOrWhiteSpace(ts.ArgumentsJson) ? "{}" : ts.ArgumentsJson));
                        }
                        break;

                    case "tool.result" when payload is ToolResultEvent tr:
                        _currentStepResults[tr.ToolCallId] = ExtractToolOutput(tr.ResultJson);
                        break;
                }
            }
        }

        public List<ChatCompletionMessage> BuildCompletedHistory(
            IReadOnlyList<ChatCompletionMessage> initialConversation,
            string finalText)
        {
            lock (_lock)
            {
                FlushCurrentStepLocked(includeTextOnlyStep: false);
                var result = new List<ChatCompletionMessage>(initialConversation.Count + _committedMessages.Count + 1);
                result.AddRange(initialConversation);
                result.AddRange(_committedMessages);
                result.Add(new ChatCompletionMessage("assistant", finalText));
                return result;
            }
        }

        public List<ChatCompletionMessage> BuildPartialHistory(IReadOnlyList<ChatCompletionMessage> initialConversation)
        {
            lock (_lock)
            {
                FlushCurrentStepLocked(includeTextOnlyStep: true);
                var result = new List<ChatCompletionMessage>(initialConversation.Count + _committedMessages.Count);
                result.AddRange(initialConversation);
                result.AddRange(_committedMessages);
                return result;
            }
        }

        private void FlushCurrentStepLocked(bool includeTextOnlyStep)
        {
            if (_currentStepCalls.Count > 0)
            {
                var toolPayloads = _currentStepCalls
                    .Select(c => new ChatToolCallPayload(
                        c.Id,
                        "function",
                        new ChatToolCallFunction(c.Name, c.ArgsJson)))
                    .ToList();

                _committedMessages.Add(new ChatCompletionMessage(
                    "assistant",
                    _currentStepText.Length == 0 ? null : _currentStepText.ToString(),
                    ToolCalls: toolPayloads));

                foreach (var call in _currentStepCalls)
                {
                    if (_currentStepResults.TryGetValue(call.Id, out var output))
                    {
                        _committedMessages.Add(new ChatCompletionMessage("tool", output, ToolCallId: call.Id));
                    }
                }
            }
            else if (includeTextOnlyStep && _currentStepText.Length > 0)
            {
                _committedMessages.Add(new ChatCompletionMessage("assistant", _currentStepText.ToString()));
            }

            _currentStepText.Clear();
            _currentStepCalls.Clear();
            _currentStepResults.Clear();
            _currentAssistantMessageId = null;
        }

        private static string ExtractToolOutput(string? resultJson)
        {
            if (string.IsNullOrWhiteSpace(resultJson))
            {
                return string.Empty;
            }

            try
            {
                using var doc = JsonDocument.Parse(resultJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("output", out var outputEl) &&
                    outputEl.ValueKind == JsonValueKind.String)
                {
                    return outputEl.GetString() ?? string.Empty;
                }
            }
            catch
            {
                // Fall back to raw resultJson when not an envelope JSON object.
            }

            return resultJson;
        }
    }
}
