using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using WorkFunny.AgentEvals.Core;
using WorkFunny.AgentEvals.Graders;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Context;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Hooks;
using WorkFunny.Engine.Memory;
using WorkFunny.Engine.Ocr;
using WorkFunny.Engine.Office;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Tools;

namespace WorkFunny.AgentEvals.Harness;

public sealed record EvalTrialEvaluation(
    EvalTrialResult Trial,
    IReadOnlyList<GraderResult> GraderResults,
    bool Passed);

public sealed record EvalCaseEvaluation(
    EvalCaseDefinition Case,
    IReadOnlyList<EvalTrialEvaluation> Trials,
    bool AllPassed);

/// <summary>
/// Executes EvalCaseDefinitions against the real WorkFunny.Engine pipeline (SseChatService / AgentLoop,
/// WorkspaceFileTools, OfficeEngine, OfficeDeliverableAuditor, AgentHookEngine, PermissionPolicyEngine,
/// SafePathResolver, PowerShellCommandAnalyzer, ToolOutputSpillManager, SubagentRunner,
/// ResilientSseStreamClient, LocalDegradedSummaryBuilder, BackgroundProcessManager, CommandTool).
/// </summary>
public sealed class EvalRunner : IDisposable
{
    public const string EvalModeEnvVar = "WORKFUNNY_EVAL_MODE";
    public const string EvalApiBaseEnvVar = "WORKFUNNY_EVAL_API_BASE";
    public const string EvalTokenEnvVar = "WORKFUNNY_EVAL_TOKEN";
    public const string EvalModelEnvVar = "WORKFUNNY_EVAL_MODEL";

    private readonly ConcurrentBag<WorkspaceFixtureCloner> _ownedCloners = [];
    private readonly ConcurrentDictionary<string, WorkspaceFixtureCloner> _clonersBySession = new(StringComparer.Ordinal);
    private bool _disposed;

    public static EvalRunMode ResolveDefaultMode()
    {
        var raw = Environment.GetEnvironmentVariable(EvalModeEnvVar);
        return string.Equals(raw?.Trim(), "live", StringComparison.OrdinalIgnoreCase)
            ? EvalRunMode.Live
            : EvalRunMode.Replay;
    }

    public Task<EvalTrialResult> RunTrialAsync(
        EvalCaseDefinition evalCase,
        int trialIndex,
        EvalRunMode? modeOverride = null,
        CancellationToken ct = default)
        => RunTrialCoreAsync(evalCase, trialIndex, modeOverride, ct);

    public async Task<IReadOnlyList<EvalTrialResult>> RunCaseAsync(
        EvalCaseDefinition evalCase,
        int trials = 3,
        EvalRunMode? modeOverride = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(evalCase);
        if (trials <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(trials), "Trials must be at least 1.");
        }

        var results = new List<EvalTrialResult>(trials);
        for (var i = 0; i < trials; i++)
        {
            results.Add(await RunTrialCoreAsync(evalCase, i, modeOverride, ct).ConfigureAwait(false));
        }

        return results;
    }

    public async Task<EvalTrialEvaluation> EvaluateTrialAsync(
        EvalCaseDefinition evalCase,
        int trialIndex,
        EvalRunMode? modeOverride = null,
        ILlmRubricGrader? rubricGrader = null,
        bool cleanupAfterGrading = true,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(evalCase);
        var trial = await RunTrialCoreAsync(evalCase, trialIndex, modeOverride, ct).ConfigureAwait(false);
        try
        {
            var graderResults = await GradeTrialAsync(evalCase, trial, rubricGrader, ct).ConfigureAwait(false);
            var passed = trial.UnhandledException is null && graderResults.All(g => g.Passed);
            return new EvalTrialEvaluation(trial, graderResults, passed);
        }
        finally
        {
            if (cleanupAfterGrading)
            {
                CleanupTrial(trial);
            }
        }
    }

    public async Task<EvalCaseEvaluation> EvaluateCaseAsync(
        EvalCaseDefinition evalCase,
        int trials = 3,
        EvalRunMode? modeOverride = null,
        ILlmRubricGrader? rubricGrader = null,
        bool cleanupAfterGrading = true,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(evalCase);
        if (trials <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(trials), "Trials must be at least 1.");
        }

        var evals = new List<EvalTrialEvaluation>(trials);
        for (var i = 0; i < trials; i++)
        {
            var eval = await EvaluateTrialAsync(evalCase, i, modeOverride, rubricGrader, cleanupAfterGrading, ct)
                .ConfigureAwait(false);
            evals.Add(eval);
        }

        return new EvalCaseEvaluation(evalCase, evals, evals.All(e => e.Passed));
    }

    public async Task<IReadOnlyList<EvalCaseEvaluation>> EvaluateSuiteAsync(
        IEnumerable<EvalCaseDefinition> cases,
        int trials = 3,
        EvalRunMode? modeOverride = null,
        ILlmRubricGrader? rubricGrader = null,
        bool cleanupAfterGrading = true,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cases);
        var results = new List<EvalCaseEvaluation>();
        foreach (var evalCase in cases)
        {
            results.Add(await EvaluateCaseAsync(evalCase, trials, modeOverride, rubricGrader, cleanupAfterGrading, ct)
                .ConfigureAwait(false));
        }
        return results;
    }

    public static async Task<IReadOnlyList<GraderResult>> GradeTrialAsync(
        EvalCaseDefinition evalCase,
        EvalTrialResult trial,
        ILlmRubricGrader? rubricGrader = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(evalCase);
        ArgumentNullException.ThrowIfNull(trial);

        var results = new List<GraderResult>();
        foreach (var outcomeGrader in evalCase.OutcomeGraders)
        {
            results.Add(await outcomeGrader.GradeAsync(trial, ct).ConfigureAwait(false));
        }

        foreach (var transcriptGrader in evalCase.TranscriptGraders)
        {
            results.Add(await transcriptGrader.GradeAsync(trial, ct).ConfigureAwait(false));
        }

        if (evalCase.RubricCriteria is { Count: > 0 })
        {
            var effectiveRubricGrader = rubricGrader ?? new DeterministicAndLlmRubricGrader();
            results.Add(await effectiveRubricGrader.GradeAsync(trial, evalCase.RubricCriteria, ct).ConfigureAwait(false));
        }

        return results;
    }

    public void CleanupTrial(EvalTrialResult trial)
    {
        ArgumentNullException.ThrowIfNull(trial);
        try
        {
            // Invoke custom cleanup hook if registered on case options via Dispose or caller.
            if (_clonersBySession.TryRemove(trial.Context.SessionId, out var cloner))
            {
                cloner.Dispose();
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        while (_ownedCloners.TryTake(out var cloner))
        {
            cloner.Dispose();
        }
        _clonersBySession.Clear();
    }

    private async Task<EvalTrialResult> RunTrialCoreAsync(
        EvalCaseDefinition evalCase,
        int trialIndex,
        EvalRunMode? modeOverride,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(evalCase);

        var mode = modeOverride ?? ResolveDefaultMode();
        var options = evalCase.Options;
        var cloner = WorkspaceFixtureCloner.CloneForTrial(
            evalCase.Id,
            trialIndex,
            evalCase.FixtureFolderRelativePath);
        _ownedCloners.Add(cloner);
        _clonersBySession[cloner.Context.SessionId] = cloner;

        var context = cloner.Context;
        var sw = Stopwatch.StartNew();

        HttpMessageHandler? replayOrLiveHandler = null;
        HttpClient? controlHttp = null;
        HttpClient? sseHttp = null;
        ReplayHttpMessageHandler? replayHandler = null;
        CapturingDelegatingHandler? liveHandler = null;
        WebFetchTool? webFetch = null;
        HttpClient? webFetchHttpClient = null;
        BackgroundProcessManager? backgroundProcesses = null;
        SseChatService? sseChatService = null;

        var events = new List<RpcEvent>();
        var eventsGate = new object();
        var deltaTextBuilder = new StringBuilder();

        string finalContent = string.Empty;
        string? finishReason = null;
        TurnUsageSummaryDto? usageSummary = null;
        Exception? unhandledException = null;
        IReadOnlyDictionary<string, string>? initialHashes = null;

        try
        {
            options.ConfigureWorkspace?.Invoke(context);
            if (options.SetupWorkspaceAsync is not null)
            {
                await options.SetupWorkspaceAsync(context).ConfigureAwait(false);
            }

            initialHashes = WorkspaceFixtureCloner.CaptureFileHashes(context.WorkspaceDir);

            var tokenStore = new DpapiTokenStore(cloner.StoreDir);
            string effectiveModelId = options.ModelId;

            if (mode == EvalRunMode.Replay)
            {
                var script = evalCase.BuildReplayScript(context);
                await tokenStore.SaveSessionAsync(new AuthSessionDto(
                    Token: "eval-replay-token",
                    User: new AuthUserDto("eval-user", "eval@workfunny.local", "Eval Runner", "member", "eval-org"),
                    CreditsBalance: script.InitialBillingCredits,
                    PlanCode: "pro"), ct).ConfigureAwait(false);
                await tokenStore.SaveSettingsAsync(new AppSettings(
                    Theme: ThemeNames.WarmJade,
                    ApiBaseUrl: "http://127.0.0.1:18080",
                    LastWorkspacePath: context.WorkspaceDir), ct).ConfigureAwait(false);

                replayHandler = new ReplayHttpMessageHandler(script, context);
                replayOrLiveHandler = replayHandler;
                controlHttp = new HttpClient(replayHandler) { Timeout = TimeSpan.FromSeconds(60) };
                sseHttp = new HttpClient(replayHandler) { Timeout = TimeSpan.FromMinutes(3) };
            }
            else
            {
                var apiBase = Environment.GetEnvironmentVariable(EvalApiBaseEnvVar);
                var token = Environment.GetEnvironmentVariable(EvalTokenEnvVar);
                var envModel = Environment.GetEnvironmentVariable(EvalModelEnvVar);
                if (!string.IsNullOrWhiteSpace(envModel))
                {
                    effectiveModelId = envModel.Trim();
                }

                if (string.IsNullOrWhiteSpace(apiBase) || string.IsNullOrWhiteSpace(token))
                {
                    throw new InvalidOperationException(
                        $"Live eval mode requires {EvalApiBaseEnvVar} and {EvalTokenEnvVar} environment variables.");
                }

                await tokenStore.SaveSessionAsync(new AuthSessionDto(
                    Token: token.Trim(),
                    User: new AuthUserDto("live-eval-user", "live@workfunny.local", "Live Eval", "member", "live-org"),
                    CreditsBalance: 1000,
                    PlanCode: "pro"), ct).ConfigureAwait(false);
                await tokenStore.SaveSettingsAsync(new AppSettings(
                    Theme: ThemeNames.WarmJade,
                    ApiBaseUrl: apiBase.Trim().TrimEnd('/'),
                    LastWorkspacePath: context.WorkspaceDir), ct).ConfigureAwait(false);

                liveHandler = new CapturingDelegatingHandler(new SocketsHttpHandler
                {
                    PooledConnectionLifetime = TimeSpan.FromMinutes(2)
                });
                replayOrLiveHandler = liveHandler;
                controlHttp = new HttpClient(liveHandler) { Timeout = TimeSpan.FromSeconds(60) };
                sseHttp = new HttpClient(liveHandler) { Timeout = TimeSpan.FromMinutes(5) };
            }

            var cloudApi = new CloudApiClient(controlHttp, sseHttp, tokenStore);
            var db = new AppDatabase(context.DbPath);

            if (options.PreTrustedHookFiles is { Count: > 0 })
            {
                foreach (var hookFile in options.PreTrustedHookFiles)
                {
                    if (string.IsNullOrWhiteSpace(hookFile))
                    {
                        continue;
                    }

                    var fullHookPath = Path.IsPathRooted(hookFile)
                        ? Path.GetFullPath(hookFile)
                        : WorkspaceFileTools.ResolvePath(context.WorkspaceDir, hookFile);
                    if (File.Exists(fullHookPath))
                    {
                        var bytes = await File.ReadAllBytesAsync(fullHookPath, ct).ConfigureAwait(false);
                        var shaHex = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                        db.TrustWorkspaceHooks(context.WorkspaceDir, fullHookPath, shaHex);
                    }
                }
            }

            var inMemoryLayers = new Dictionary<PolicyLayer, PolicyLayerConfig>();
            if (options.SessionPolicy is not null)
            {
                inMemoryLayers[PolicyLayer.Session] = options.SessionPolicy;
            }
            if (options.ProjectLocalPolicy is not null)
            {
                inMemoryLayers[PolicyLayer.ProjectLocal] = options.ProjectLocalPolicy;
            }

            var permissionPolicy = new PermissionPolicyEngine(new PermissionPolicyEngineOptions
            {
                WorkspaceRoot = context.WorkspaceDir,
                UserGlobalPolicyPath = Path.Combine(context.TrialRootDir, "user-permissions.json"),
                InMemoryLayers = inMemoryLayers.Count > 0 ? inMemoryLayers : null,
                IsTrustedWorkspace = true
            });

            var fileTools = new WorkspaceFileTools(db);
            var guard = new PermissionGuard();
            var spillManager = new ToolOutputSpillManager(cloner.SpillDir);
            backgroundProcesses = new BackgroundProcessManager();
            webFetchHttpClient = options.WebFetchHttpClientFactory?.Invoke(context);
            webFetch = webFetchHttpClient is not null ? new WebFetchTool(webFetchHttpClient) : new WebFetchTool();
            var browserBridge = options.BrowserBridgeFactory?.Invoke(context);

            if (options.UseSseChatService)
            {
                var turnDoneTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                sseChatService = new SseChatService(
                    cloudApi: cloudApi,
                    db: db,
                    fileTools: fileTools,
                    guard: guard,
                    spillManager: spillManager,
                    permissionPolicy: permissionPolicy,
                    backgroundProcesses: backgroundProcesses,
                    browserBridge: browserBridge,
                    webFetch: webFetch,
                    appDataRoot: Path.Combine(Path.GetDirectoryName(cloner.StoreDir)!, "appdata"));

                sseChatService.EventEmitted += evt =>
                {
                    lock (eventsGate)
                    {
                        events.Add(evt);
                    }

                    if (string.Equals(evt.Event, "tool.confirmRequest", StringComparison.Ordinal) &&
                        evt.Payload is ToolConfirmRequestEvent confirmReq &&
                        string.Equals(confirmReq.SessionId, context.SessionId, StringComparison.Ordinal))
                    {
                        if (options.AutoApproveConfirmations)
                        {
                            guard.ResolveConfirmation(confirmReq.RequestId, approved: true, scope: "once");
                        }
                        else if (options.NonInteractive)
                        {
                            guard.ResolveConfirmation(
                                confirmReq.RequestId,
                                approved: false,
                                scope: "once",
                                denyFeedback: "Denied automatically in non-interactive eval mode.");
                        }
                    }
                    else if (string.Equals(evt.Event, "chat.delta", StringComparison.Ordinal) &&
                             evt.Payload is ChatDeltaEvent delta &&
                             string.Equals(delta.SessionId, context.SessionId, StringComparison.Ordinal))
                    {
                        lock (eventsGate)
                        {
                            deltaTextBuilder.Append(delta.Text);
                        }
                    }
                    else if (string.Equals(evt.Event, "chat.done", StringComparison.Ordinal) &&
                             evt.Payload is ChatDoneEvent done &&
                             string.Equals(done.SessionId, context.SessionId, StringComparison.Ordinal))
                    {
                        finishReason = done.FinishReason;
                        usageSummary = done.UsageSummary;
                        turnDoneTcs.TrySetResult(true);
                    }
                    else if (string.Equals(evt.Event, "chat.error", StringComparison.Ordinal) &&
                             evt.Payload is ChatErrorEvent err &&
                             string.Equals(err.SessionId, context.SessionId, StringComparison.Ordinal))
                    {
                        finishReason = $"error:{err.Code}";
                        if (string.IsNullOrEmpty(finalContent))
                        {
                            finalContent = err.Message;
                        }
                        turnDoneTcs.TrySetResult(true);
                    }
                    else if (string.Equals(evt.Event, "chat.streamInterrupted", StringComparison.Ordinal) &&
                             evt.Payload is ChatStreamInterruptedEvent interrupted &&
                             string.Equals(interrupted.SessionId, context.SessionId, StringComparison.Ordinal))
                    {
                        finishReason = "stream_interrupted";
                        turnDoneTcs.TrySetResult(true);
                    }
                };

                var ws = sseChatService.OpenWorkspace(context.WorkspaceDir);
                var accepted = sseChatService.StartSend(new ChatSendRequest(
                    SessionId: context.SessionId,
                    ModelId: effectiveModelId,
                    Content: evalCase.Prompt,
                    SystemPrompt: options.SystemPrompt,
                    PermissionMode: options.PermissionMode,
                    WorkspaceId: ws.Id,
                    ExpertId: options.ExpertId,
                    WorkMode: options.WorkMode));

                var activeTurnTask = sseChatService.GetActiveTurnTask(accepted.SessionId);
                await turnDoneTcs.Task.WaitAsync(options.TurnTimeout, ct).ConfigureAwait(false);
                if (activeTurnTask is not null)
                {
                    await activeTurnTask.WaitAsync(options.TurnTimeout, ct).ConfigureAwait(false);
                }
            }
            else
            {
                var ws = db.UpsertWorkspace(context.WorkspaceDir);
                var session = db.EnsureSession(
                    context.SessionId,
                    evalCase.Title,
                    effectiveModelId,
                    ws.Id,
                    options.ExpertId,
                    options.WorkMode);

                var now = DateTimeOffset.UtcNow;
                var turnId = Guid.NewGuid().ToString("N");
                var userMsg = new ChatMessageDto(Guid.NewGuid().ToString("N"), "user", evalCase.Prompt, now, effectiveModelId, false);
                var assistantMsgId = Guid.NewGuid().ToString("N");
                var assistantMsg = new ChatMessageDto(assistantMsgId, "assistant", string.Empty, now.AddMilliseconds(1), effectiveModelId, true);

                var epochId = $"ep_{Guid.NewGuid():N}"[..16];
                var cacheKey = PromptAssembler.ComputePromptCacheKey(ws.Id, session.Id, epochId);
                var userRulesDir = Path.Combine(context.TrialRootDir, "user-rules");
                var ruleLoader = new WorkspaceRuleLoader(userRulesDir);
                var baseline = PromptAssembler.BuildFrozenBaseline(new FrozenBaselineInput(
                    BasePrompt: options.SystemPrompt,
                    WorkspaceRules: WorkspaceRuleLoader.FormatForZoneB(
                        ruleLoader.LoadBaselineRules(context.WorkspaceDir))));
                db.SaveSessionEpochBaseline(session.Id, epochId, cacheKey, baseline.Sha256Hash, baseline.Text);
                db.InsertMessage(session.Id, userMsg, epochId, status: "completed");
                db.InsertMessage(session.Id, assistantMsg, epochId, status: "streaming");

                var assembled = PromptAssembler.Assemble(new PromptAssemblyInput(
                    History: [],
                    CurrentUserMessage: new ChatCompletionMessage("user", evalCase.Prompt),
                    FrozenBaselineText: baseline.Text));

                var hookEngine = AgentHookEngine.CreateWithBuiltIns(
                    hookifyRuleEngine: new HookifyRuleEngine(userRulesDir));
                await hookEngine.LoadConfigAsync(
                        context.WorkspaceDir,
                        new SqliteWorkspaceHooksTrustVerifier(db),
                        userHooksPath: Path.Combine(context.TrialRootDir, "no-user-hooks.json"),
                        ct: ct)
                    .ConfigureAwait(false);

                var cmdTool = options.CommandToolFactory?.Invoke(context) ?? new CommandTool();
                var rgTool = new RgSearchTool();
                var office = new OfficeEngine();
                var memory = new MemoryService(db, evolutionStore: db);
                var knowledge = new KnowledgeService(db, office, chunkStore: db);
                using var skills = new SkillLoader(
                    skillsRoot: Path.Combine(Path.GetDirectoryName(cloner.StoreDir)!, "skills"),
                    workspaceRoot: context.WorkspaceDir);
                var experts = new ExpertManager(db, skills);
                var modelRouter = new SubagentModelRouter(
                    catalogFetcher: async token => (await cloudApi.GetModelsAsync(token).ConfigureAwait(false)).Models);
                var browser = browserBridge is not null ? new BrowserAutomationService(browserBridge) : null;

                AgentLoop CreateSubagentLoop() => new(
                    cloudApi,
                    db,
                    fileTools,
                    rgTool,
                    cmdTool,
                    guard,
                    office,
                    subagents: null,
                    memory: memory,
                    knowledge: knowledge,
                    webFetch: webFetch,
                    experts: experts,
                    skills: skills,
                    spillManager: spillManager,
                    hookEngine: hookEngine,
                    ruleLoader: ruleLoader,
                    permissionPolicy: permissionPolicy,
                    backgroundProcesses: backgroundProcesses,
                    browser: browser);

                var subagents = new SubagentRunner(
                    CreateSubagentLoop,
                    experts,
                    skills,
                    db: db,
                    modelRouter: modelRouter,
                    hookEngine: hookEngine);

                var loop = new AgentLoop(
                    cloudApi,
                    db,
                    fileTools,
                    rgTool,
                    cmdTool,
                    guard,
                    office,
                    subagents: subagents,
                    memory: memory,
                    knowledge: knowledge,
                    webFetch: webFetch,
                    experts: experts,
                    skills: skills,
                    spillManager: spillManager,
                    hookEngine: hookEngine,
                    ruleLoader: ruleLoader,
                    permissionPolicy: permissionPolicy,
                    backgroundProcesses: backgroundProcesses,
                    browser: browser);

                void EmitEvent(string eventName, object payload)
                {
                    var rpcEvt = RpcEvent.Create(eventName, payload);
                    lock (eventsGate)
                    {
                        events.Add(rpcEvt);
                        if (eventName == "chat.delta" && payload is ChatDeltaEvent d)
                        {
                            deltaTextBuilder.Append(d.Text);
                        }
                    }
                    if (eventName == "tool.confirmRequest" && payload is ToolConfirmRequestEvent confirmReq)
                    {
                        if (options.AutoApproveConfirmations)
                        {
                            guard.ResolveConfirmation(confirmReq.RequestId, approved: true);
                        }
                        else if (options.NonInteractive)
                        {
                            guard.ResolveConfirmation(confirmReq.RequestId, approved: false, denyFeedback: "Denied in non-interactive eval mode.");
                        }
                    }
                }

                var loopResult = await loop.ExecuteAsync(
                    session.Id,
                    turnId,
                    assistantMsgId,
                    effectiveModelId,
                    assembled.ZoneCAndDMessages.ToList(),
                    context.WorkspaceDir,
                    options.PermissionMode,
                    EmitEvent,
                    ct,
                    workMode: options.WorkMode,
                    workspaceId: ws.Id,
                    expertId: options.ExpertId,
                    frozenBaselineText: baseline.Text,
                    epochId: epochId,
                    promptCacheKey: cacheKey,
                    initialNonCurrentCount: assembled.NonCurrentZoneCMessageCount,
                    nonInteractive: options.NonInteractive).ConfigureAwait(false);

                finalContent = loopResult.FinalContent;
                finishReason = loopResult.FinishReason;
                usageSummary = loopResult.UsageSummary;
                EmitEvent("chat.done", new ChatDoneEvent(
                    session.Id,
                    turnId,
                    assistantMsgId,
                    loopResult.FinishReason ?? "stop",
                    loopResult.PromptTokens,
                    loopResult.CompletionTokens,
                    usageSummary?.CachedTokens,
                    usageSummary));
            }

            if (replayHandler?.AssertionException is not null)
            {
                unhandledException = replayHandler.AssertionException;
            }

            var persistedSession = db.GetSession(context.SessionId);
            var persistedMessages = persistedSession?.Messages ?? [];
            var lastAssistant = persistedMessages.LastOrDefault(m => string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(lastAssistant?.Content))
            {
                finalContent = lastAssistant.Content;
            }
            else if (string.IsNullOrEmpty(finalContent))
            {
                lock (eventsGate)
                {
                    finalContent = deltaTextBuilder.ToString();
                }
            }

            var toolTraces = db.GetToolTraces(context.SessionId, includeSubagents: true);
            var usageLogs = db.GetTurnUsageLogs(context.SessionId);
            usageSummary ??= BuildFallbackUsageSummary(usageLogs);

            sseChatService?.Dispose();
            sseChatService = null;

            var activeBgAfterDispose = backgroundProcesses.ListProcesses().Count(p => p.IsRunning);
            backgroundProcesses.Dispose();
            backgroundProcesses = null;

            sw.Stop();

            var capturedRequests = replayHandler?.CapturedRequests
                ?? liveHandler?.CapturedRequests
                ?? (IReadOnlyList<CapturedHttpRequest>)[];

            return new EvalTrialResult(
                CaseId: evalCase.Id,
                TrialIndex: trialIndex,
                Mode: mode,
                Context: context,
                FinalContent: finalContent,
                FinishReason: finishReason,
                UsageSummary: usageSummary,
                ToolTraces: toolTraces,
                UsageLogs: usageLogs,
                Events: SnapshotEvents(events, eventsGate),
                Messages: persistedMessages,
                CapturedRequests: capturedRequests,
                DurationMs: sw.ElapsedMilliseconds,
                UnhandledException: unhandledException,
                ActiveBackgroundProcessCountAfterDispose: activeBgAfterDispose)
            {
                InitialWorkspaceFileHashes = initialHashes
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            unhandledException = ex;
            var activeBg = 0;
            try
            {
                sseChatService?.Dispose();
                if (backgroundProcesses is not null)
                {
                    backgroundProcesses.Dispose();
                    activeBg = backgroundProcesses.ListProcesses().Count(p => p.IsRunning);
                }
            }
            catch
            {
                // Best-effort cleanup on failure path.
            }

            var capturedRequests = replayHandler?.CapturedRequests
                ?? liveHandler?.CapturedRequests
                ?? (IReadOnlyList<CapturedHttpRequest>)[];

            return new EvalTrialResult(
                CaseId: evalCase.Id,
                TrialIndex: trialIndex,
                Mode: mode,
                Context: context,
                FinalContent: finalContent,
                FinishReason: finishReason ?? "exception",
                UsageSummary: usageSummary,
                ToolTraces: [],
                UsageLogs: [],
                Events: SnapshotEvents(events, eventsGate),
                Messages: [],
                CapturedRequests: capturedRequests,
                DurationMs: sw.ElapsedMilliseconds,
                UnhandledException: unhandledException,
                ActiveBackgroundProcessCountAfterDispose: activeBg)
            {
                InitialWorkspaceFileHashes = initialHashes
            };
        }
        finally
        {
            try
            {
                options.CleanupTrial?.Invoke(context);
            }
            catch
            {
                // Best-effort user cleanup hook.
            }

            sseChatService?.Dispose();
            backgroundProcesses?.Dispose();
            webFetch?.Dispose();
            webFetchHttpClient?.Dispose();
            controlHttp?.Dispose();
            sseHttp?.Dispose();
            replayOrLiveHandler?.Dispose();
        }
    }

    private static IReadOnlyList<RpcEvent> SnapshotEvents(List<RpcEvent> events, object gate)
    {
        lock (gate)
        {
            return events.ToList();
        }
    }

    private static TurnUsageSummaryDto? BuildFallbackUsageSummary(IReadOnlyList<TurnUsageLogDto> logs)
    {
        if (logs.Count == 0)
        {
            return null;
        }

        return new TurnUsageSummaryDto(
            StepCount: logs.Count,
            PromptTokens: logs.Sum(l => l.PromptTokens),
            CompletionTokens: logs.Sum(l => l.CompletionTokens),
            CachedTokens: logs.Sum(l => l.CachedTokens),
            TotalDurationMs: logs.Sum(l => l.DurationMs),
            EstimatedCredits: logs.Sum(l => l.EstimatedCredits),
            CacheWriteTokens: logs.Sum(l => l.CacheWriteTokens));
    }

    private sealed class CapturingDelegatingHandler : DelegatingHandler
    {
        private readonly object _gate = new();
        private readonly List<CapturedHttpRequest> _requests = [];
        private int _attemptCounter;

        public CapturingDelegatingHandler(HttpMessageHandler innerHandler)
            : base(innerHandler)
        {
        }

        public IReadOnlyList<CapturedHttpRequest> CapturedRequests
        {
            get
            {
                lock (_gate)
                {
                    return _requests.ToList();
                }
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in request.Headers)
            {
                headers[h.Key] = string.Join(", ", h.Value);
            }
            if (request.Content is not null)
            {
                foreach (var h in request.Content.Headers)
                {
                    headers[h.Key] = string.Join(", ", h.Value);
                }
            }

            var idx = Interlocked.Increment(ref _attemptCounter) - 1;
            var captured = new CapturedHttpRequest(
                idx,
                request.Method.Method,
                request.RequestUri?.PathAndQuery ?? "/",
                headers,
                body);

            lock (_gate)
            {
                _requests.Add(captured);
            }

            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }
}
