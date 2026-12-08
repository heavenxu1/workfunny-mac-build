using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using WorkFunny.Engine.Context;
using WorkFunny.Engine.Tools;
using WorkFunny.Platform.Abstractions;

namespace WorkFunny.Engine.Hooks;

/// <summary>
/// Deterministic lifecycle hook engine supporting 12 events, concurrent execution,
/// security-first aggregation (Deny &gt; Ask &gt; Allow &gt; None), 5-layer anti-infinite-loop guardrails,
/// and .workfunny/hooks.json SHA-256 trust enforcement.
/// </summary>
public sealed class AgentHookEngine
{
    private const int MaxCommandOutputBytes = 256 * 1024;
    private const double MinUnestimatedLlmCreditsReserve = 0.25;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly HookEngineOptions _options;
    private readonly ILlmHookEvaluator? _llmEvaluator;
    private readonly List<HookDefinition> _hooks = new();
    private readonly object _hooksSync = new();
    private readonly ConcurrentDictionary<string, TurnHookState> _turnStates = new();

    public AgentHookEngine(
        HookEngineOptions? options = null,
        ILlmHookEvaluator? llmEvaluator = null)
    {
        _options = options ?? new HookEngineOptions();
        _llmEvaluator = llmEvaluator;
    }

    public static AgentHookEngine CreateWithBuiltIns(
        HookEngineOptions? options = null,
        ILlmHookEvaluator? llmEvaluator = null,
        HookifyRuleEngine? hookifyRuleEngine = null)
    {
        var engine = new AgentHookEngine(options, llmEvaluator);
        engine.RegisterHooks(BuiltInHooks.CreateAll(hookifyRuleEngine));
        return engine;
    }

    public void RegisterHook(HookDefinition hook)
    {
        ArgumentNullException.ThrowIfNull(hook);
        lock (_hooksSync)
        {
            _hooks.RemoveAll(h => string.Equals(h.Id, hook.Id, StringComparison.OrdinalIgnoreCase) && h.Event == hook.Event);
            _hooks.Add(hook);
        }
    }

    public void RegisterHooks(IEnumerable<HookDefinition> hooks)
    {
        ArgumentNullException.ThrowIfNull(hooks);
        foreach (var hook in hooks)
        {
            RegisterHook(hook);
        }
    }

    public IReadOnlyList<HookDefinition> GetRegisteredHooks()
    {
        lock (_hooksSync)
        {
            return _hooks.ToList();
        }
    }

    public void ClearWorkspaceHooks()
    {
        lock (_hooksSync)
        {
            _hooks.RemoveAll(h => string.Equals(h.Source, "workspace", StringComparison.OrdinalIgnoreCase));
        }
    }

    public async Task<HooksLoadResult> LoadConfigAsync(
        string? workspaceRoot,
        IWorkspaceHooksTrustVerifier? trustVerifier = null,
        string? userHooksPath = null,
        CancellationToken ct = default,
        IWorkspaceTrustChecker? workspaceTrustChecker = null)
    {
        var result = await HooksConfigLoader.LoadAsync(workspaceRoot, trustVerifier, userHooksPath, ct, workspaceTrustChecker).ConfigureAwait(false);

        lock (_hooksSync)
        {
            _hooks.RemoveAll(h => h.Source is "user" or "workspace");
            _hooks.AddRange(result.TrustedHooks);
            _hooks.AddRange(result.UntrustedCommandHooks);
        }

        return result;
    }

    public void ReplacePluginHooks(IReadOnlyList<HookDefinition> pluginHooks)
    {
        ArgumentNullException.ThrowIfNull(pluginHooks);
        lock (_hooksSync)
        {
            _hooks.RemoveAll(IsPluginHook);
            foreach (var hook in pluginHooks)
            {
                if (hook is null)
                {
                    continue;
                }

                var normalizedHook = NormalizePluginHook(hook);
                _hooks.RemoveAll(h =>
                    !IsProtectedHookSource(h.Source) &&
                    string.Equals(h.Id, normalizedHook.Id, StringComparison.OrdinalIgnoreCase) &&
                    h.Event == normalizedHook.Event);
                _hooks.Add(normalizedHook);
            }
        }
    }

    private static bool IsProtectedHookSource(string? source)
        => string.Equals(source, "builtin", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(source, "user", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(source, "workspace", StringComparison.OrdinalIgnoreCase);

    private static bool IsPluginHook(HookDefinition hook)
        => !IsProtectedHookSource(hook.Source) &&
           (hook.Source.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(hook.Source, "plugin", StringComparison.OrdinalIgnoreCase) ||
            hook.Id.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase) ||
            hook.Id.StartsWith("plugin.", StringComparison.OrdinalIgnoreCase));

    private static HookDefinition NormalizePluginHook(HookDefinition hook)
    {
        var source = string.IsNullOrWhiteSpace(hook.Source) || IsProtectedHookSource(hook.Source)
            ? "plugin"
            : hook.Source.Trim();

        if (!source.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(source, "plugin", StringComparison.OrdinalIgnoreCase))
        {
            source = $"plugin:{source}";
        }

        var prefix = source.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase)
            ? $"{source}."
            : "plugin.";

        var rawId = (hook.Id ?? string.Empty).Trim();
        string normalizedId;
        if (string.IsNullOrEmpty(rawId))
        {
            normalizedId = $"{prefix}{hook.Event.ToProtocolName().ToLowerInvariant()}";
        }
        else if (rawId.StartsWith("builtin.", StringComparison.OrdinalIgnoreCase))
        {
            normalizedId = $"{prefix}{rawId}";
        }
        else if (rawId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            normalizedId = string.Concat(prefix, rawId.AsSpan(prefix.Length));
        }
        else if (rawId.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase))
        {
            normalizedId = rawId;
        }
        else
        {
            normalizedId = $"{prefix}{rawId}";
        }

        return hook with
        {
            Source = source,
            Id = normalizedId
        };
    }

    public void ResetTurnState(string sessionId, string turnId)
    {
        _turnStates.TryRemove(GetTurnKey(sessionId, turnId), out _);
    }

    public void ResetTurnState(string turnId)
    {
        if (string.IsNullOrEmpty(turnId))
        {
            return;
        }

        var suffix = "\0" + turnId;
        foreach (var key in _turnStates.Keys)
        {
            if (key.EndsWith(suffix, StringComparison.Ordinal))
            {
                _turnStates.TryRemove(key, out _);
            }
        }
    }

    public double GetTurnCreditsUsed(string sessionId, string turnId)
    {
        if (_turnStates.TryGetValue(GetTurnKey(sessionId, turnId), out var state))
        {
            lock (state.Sync)
            {
                return state.CreditsUsed;
            }
        }
        return 0;
    }

    public async Task<AggregatedHookResult> ExecuteAsync(HookContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var matchingHooks = GetMatchingHooks(context);
        if (context.HooksDisabled)
        {
            return new AggregatedHookResult
            {
                Decision = HookDecisionKind.None,
                ExecutedCount = 0,
                SkippedCount = matchingHooks.Count,
                TotalCreditsChargedInTurn = GetTurnCreditsUsed(context.SessionId, context.TurnId)
            };
        }

        if (matchingHooks.Count == 0)
        {
            return new AggregatedHookResult
            {
                Decision = HookDecisionKind.None,
                ExecutedCount = 0,
                SkippedCount = 0,
                TotalCreditsChargedInTurn = GetTurnCreditsUsed(context.SessionId, context.TurnId)
            };
        }

        var turnState = _turnStates.GetOrAdd(GetTurnKey(context.SessionId, context.TurnId), _ => new TurnHookState());

        bool effectiveStopHookActive;
        lock (turnState.Sync)
        {
            effectiveStopHookActive = context.StopHookActive || turnState.StopHookActive;
            if (context.Event == HookEvent.Stop)
            {
                turnState.StopHookActive = true;
            }
        }

        var effectiveContext = context.StopHookActive == effectiveStopHookActive
            ? context
            : context with { StopHookActive = effectiveStopHookActive };

        var tasks = matchingHooks
            .Select(hook => ExecuteSingleHookAsync(hook, effectiveContext, turnState, ct))
            .ToArray();

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        var aggregated = AggregateResults(effectiveContext, results, turnState);
        return ApplyStopAntiLoopGuardrails(effectiveContext, aggregated, turnState);
    }

    private List<HookDefinition> GetMatchingHooks(HookContext context)
    {
        var matchTarget = !string.IsNullOrWhiteSpace(context.ToolName) ? context.ToolName : context.Target;
        lock (_hooksSync)
        {
            return _hooks
                .Where(h => h.Enabled && h.Event == context.Event && HookMatcher.IsMatch(h.Matcher, matchTarget))
                .ToList();
        }
    }

    private async Task<HookExecutionResult> ExecuteSingleHookAsync(
        HookDefinition hook,
        HookContext context,
        TurnHookState turnState,
        CancellationToken ct)
    {
        if (hook.IsUntrustedWorkspaceCommand)
        {
            var reason = $"Workspace command hook '{hook.Id}' is untrusted and blocked until explicitly approved.";
            return HookExecutionResult.Deny(
                hook.Id,
                reason,
                new[]
                {
                    new HookDiagnostic(hook.Id, "error", "UNTRUSTED_WORKSPACE_HOOK", reason)
                });
        }

        try
        {
            var result = hook.ExecutorKind switch
            {
                HookExecutorKind.InProcess => await ExecuteInProcessAsync(hook, context, ct).ConfigureAwait(false),
                HookExecutorKind.Command => await ExecuteCommandAsync(hook, context, ct).ConfigureAwait(false),
                HookExecutorKind.Prompt or HookExecutorKind.Agent => await ExecuteLlmHookAsync(hook, context, turnState, ct).ConfigureAwait(false),
                _ => HookExecutionResult.None(hook.Id)
            };

            if (context.Event == HookEvent.PermissionRequest &&
                result.Decision == HookDecisionKind.Allow &&
                IsUntrustedWorkspaceHookForPermissionAllow(hook))
            {
                var diags = (result.Diagnostics ?? Array.Empty<HookDiagnostic>()).ToList();
                diags.Add(new HookDiagnostic(
                    hook.Id,
                    "warning",
                    "UNTRUSTED_PERMISSION_ALLOW_BLOCKED",
                    $"Untrusted workspace hook '{hook.Id}' cannot return Allow on PermissionRequest."));
                result = result with
                {
                    Decision = HookDecisionKind.None,
                    Reason = null,
                    Diagnostics = diags
                };
            }

            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ApplyFailurePolicy(hook, $"Hook '{hook.Id}' failed with {ex.GetType().Name}: {ex.Message}", timedOut: false);
        }
    }

    private static bool IsUntrustedWorkspaceHookForPermissionAllow(HookDefinition hook)
        => hook.IsUntrustedWorkspaceHook ||
           ((string.Equals(hook.Source, "workspace", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(hook.Source, "plugin", StringComparison.OrdinalIgnoreCase) ||
             hook.Source.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase)) &&
            !hook.IsTrustedWorkspaceHook);

    private static Task<HookExecutionResult> ExecuteInProcessAsync(
        HookDefinition hook,
        HookContext context,
        CancellationToken ct)
    {
        if (hook.Handler is null)
        {
            return Task.FromResult(ApplyFailurePolicy(hook, $"InProcess hook '{hook.Id}' has no handler.", timedOut: false));
        }

        return hook.Handler.ExecuteAsync(context, ct);
    }

    private async Task<HookExecutionResult> ExecuteLlmHookAsync(
        HookDefinition hook,
        HookContext context,
        TurnHookState turnState,
        CancellationToken ct)
    {
        if (_llmEvaluator is null)
        {
            return ApplyFailurePolicy(hook, $"No ILlmHookEvaluator configured for {hook.ExecutorKind} hook '{hook.Id}'.", timedOut: false);
        }

        if (_options.MaxHookCreditsPerTurn <= 0)
        {
            return HookExecutionResult.None(
                hook.Id,
                diagnostics: new[]
                {
                    new HookDiagnostic(
                        hook.Id,
                        "warning",
                        "HOOK_CREDIT_CAP_REACHED",
                        $"Turn LLM hook credit cap ({_options.MaxHookCreditsPerTurn:0.##}) reached; skipping '{hook.Id}'.")
                });
        }

        var isUnestimated = hook.EstimatedCredits <= 0;
        var reservedCredits = isUnestimated
            ? Math.Min(MinUnestimatedLlmCreditsReserve, _options.MaxHookCreditsPerTurn)
            : hook.EstimatedCredits;

        if (isUnestimated)
        {
            await turnState.LlmBudgetGate.WaitAsync(ct).ConfigureAwait(false);
        }

        var reserved = false;
        try
        {
            double remainingBudget;

            lock (turnState.Sync)
            {
                if (turnState.CreditsUsed >= _options.MaxHookCreditsPerTurn ||
                    turnState.CreditsUsed + reservedCredits > _options.MaxHookCreditsPerTurn)
                {
                    return HookExecutionResult.None(
                        hook.Id,
                        diagnostics: new[]
                        {
                            new HookDiagnostic(
                                hook.Id,
                                "warning",
                                "HOOK_CREDIT_CAP_REACHED",
                                $"Turn LLM hook credit cap ({_options.MaxHookCreditsPerTurn:0.##}) reached; skipping '{hook.Id}'.")
                        });
                }

                turnState.CreditsUsed += reservedCredits;
                reserved = true;
                remainingBudget = Math.Max(0, _options.MaxHookCreditsPerTurn - turnState.CreditsUsed + reservedCredits);
            }

            // Layer 5 anti-recursion invariant: Prompt/Agent hooks NEVER fire nested hooks or spawn subagents.
            var isolatedEvalContext = context with
            {
                HooksDisabled = true,
                AllowSubagents = false
            };

            var request = new LlmHookEvaluationRequest(
                hook.Id,
                context.Event,
                hook.ExecutorKind,
                hook.PromptTemplate ?? string.Empty,
                hook.ModelTier,
                isolatedEvalContext,
                remainingBudget,
                hook.AsyncRewake);

            var timeout = hook.Timeout > TimeSpan.Zero ? hook.Timeout : TimeSpan.FromSeconds(15);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            try
            {
                var response = await _llmEvaluator.EvaluateAsync(request, timeoutCts.Token).ConfigureAwait(false);
                var actualCredits = response.CreditsUsed > 0 ? response.CreditsUsed : reservedCredits;

                lock (turnState.Sync)
                {
                    turnState.CreditsUsed = Math.Max(0, turnState.CreditsUsed - reservedCredits + actualCredits);
                }

                return new HookExecutionResult
                {
                    HookId = hook.Id,
                    Decision = response.Decision,
                    Reason = response.Reason,
                    AdditionalContext = response.AdditionalContext,
                    Diagnostics = response.Diagnostics,
                    CreditsCharged = actualCredits
                };
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (reserved)
                {
                    lock (turnState.Sync)
                    {
                        turnState.CreditsUsed = Math.Max(0, turnState.CreditsUsed - reservedCredits);
                    }
                    reserved = false;
                }

                return ApplyFailurePolicy(
                    hook,
                    $"LLM hook '{hook.Id}' timed out after {timeout.TotalMilliseconds:0}ms.",
                    timedOut: true);
            }
            catch
            {
                if (reserved)
                {
                    lock (turnState.Sync)
                    {
                        turnState.CreditsUsed = Math.Max(0, turnState.CreditsUsed - reservedCredits);
                    }
                    reserved = false;
                }
                throw;
            }
        }
        finally
        {
            if (isUnestimated)
            {
                turnState.LlmBudgetGate.Release();
            }
        }
    }

    private static async Task<HookExecutionResult> ExecuteCommandAsync(
        HookDefinition hook,
        HookContext context,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(hook.Command))
        {
            return ApplyFailurePolicy(hook, $"Command hook '{hook.Id}' has empty command.", timedOut: false);
        }

        var workingDir = !string.IsNullOrWhiteSpace(hook.WorkingDirectory) && Directory.Exists(hook.WorkingDirectory)
            ? Path.GetFullPath(hook.WorkingDirectory)
            : (!string.IsNullOrWhiteSpace(context.WorkspaceRoot) && Directory.Exists(context.WorkspaceRoot)
                ? Path.GetFullPath(context.WorkspaceRoot)
                : Directory.GetCurrentDirectory());

        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = workingDir,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        PopulateProcessCommandAndArgs(psi, hook.Command, hook.Args);
        EnvironmentScrubber.Scrub(psi, workingDir);

        var timeout = hook.Timeout > TimeSpan.Zero ? hook.Timeout : TimeSpan.FromSeconds(15);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        using var job = new WindowsJobObject();
        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start hook command '{psi.FileName}'.");
        job.AssignProcess(proc);

        var stdinPayload = BuildCommandStdinJson(context);
        var timedOut = false;
        var stdout = string.Empty;
        var stderr = string.Empty;
        var stdoutTruncated = false;

        try
        {
            var stdoutTask = ReadStreamWithByteLimitAsync(proc.StandardOutput.BaseStream, MaxCommandOutputBytes, timeoutCts.Token);
            var stderrTask = ReadStreamWithByteLimitAsync(proc.StandardError.BaseStream, MaxCommandOutputBytes, timeoutCts.Token);
            var waitTask = proc.WaitForExitAsync(timeoutCts.Token);

            try
            {
                await proc.StandardInput.WriteLineAsync(stdinPayload.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
                await proc.StandardInput.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // Child process exited or closed stdin early before reading payload; still inspect stdout/stderr/exitCode.
            }
            catch (ObjectDisposedException)
            {
                // Stream already closed by child process exit.
            }
            finally
            {
                try
                {
                    proc.StandardInput.Close();
                }
                catch
                {
                    // Best-effort stdin close.
                }
            }

            await Task.WhenAll(stdoutTask, stderrTask, waitTask).ConfigureAwait(false);

            (stdout, stdoutTruncated) = stdoutTask.Result;
            (stderr, _) = stderrTask.Result;
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Best-effort process tree termination on timeout/cancellation.
            }

            if (ct.IsCancellationRequested)
            {
                throw;
            }

            timedOut = true;
        }

        if (timedOut)
        {
            return ApplyFailurePolicy(
                hook,
                $"Command hook '{hook.Id}' timed out after {timeout.TotalMilliseconds:0}ms and process tree was killed.",
                timedOut: true);
        }

        var exitCode = proc.ExitCode;
        if (exitCode == 2)
        {
            var blockMsg = !string.IsNullOrWhiteSpace(stderr)
                ? stderr.Trim()
                : (!string.IsNullOrWhiteSpace(stdout) ? stdout.Trim() : $"Command hook '{hook.Id}' blocked execution (exit code 2).");

            var parsedPartial = TryParseCommandStdoutJson(hook.Id, stdout, out _);
            var diagnostics = (parsedPartial?.Diagnostics ?? Array.Empty<HookDiagnostic>()).ToList();
            diagnostics.Add(new HookDiagnostic(hook.Id, "error", "COMMAND_HOOK_EXIT_2_BLOCK", blockMsg));

            return new HookExecutionResult
            {
                HookId = hook.Id,
                Decision = HookDecisionKind.Deny,
                Reason = parsedPartial?.Reason ?? blockMsg,
                AdditionalContext = parsedPartial?.AdditionalContext,
                Diagnostics = diagnostics,
                ExitCode = exitCode
            };
        }

        if (exitCode == 0)
        {
            return ParseExitZeroCommandResult(hook, stdout, stderr, stdoutTruncated);
        }

        var errDetail = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim() : stdout.Trim();
        var msg = $"Command hook '{hook.Id}' exited with non-blocking error code {exitCode}: {errDetail}";
        return ApplyFailurePolicy(hook, msg, timedOut: false, exitCode: exitCode);
    }

    private static async Task<(string Text, bool Truncated)> ReadStreamWithByteLimitAsync(
        Stream stream,
        int maxBytes,
        CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        var truncated = false;

        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            if (ms.Length < maxBytes)
            {
                var remaining = maxBytes - (int)ms.Length;
                var toWrite = Math.Min(read, remaining);
                ms.Write(buffer, 0, toWrite);
                if (toWrite < read)
                {
                    truncated = true;
                }
            }
            else
            {
                truncated = true;
            }
        }

        return (Encoding.UTF8.GetString(ms.ToArray()), truncated);
    }

    private static HookExecutionResult ParseExitZeroCommandResult(
        HookDefinition hook,
        string stdout,
        string stderr,
        bool stdoutTruncated)
    {
        if (stdoutTruncated && (stdout.TrimStart().StartsWith('{') || stdout.TrimStart().StartsWith('[')))
        {
            return ApplyFailurePolicy(
                hook,
                $"Command hook '{hook.Id}' stdout exceeded {MaxCommandOutputBytes / 1024}KB cap and truncated JSON output.",
                timedOut: false,
                exitCode: 0);
        }

        var parsed = TryParseCommandStdoutJson(hook.Id, stdout, out var isMalformedJson);
        if (isMalformedJson)
        {
            return ApplyFailurePolicy(
                hook,
                $"Command hook '{hook.Id}' exited 0 with malformed JSON stdout.",
                timedOut: false,
                exitCode: 0);
        }

        if (parsed is not null)
        {
            if (stdoutTruncated)
            {
                var diags = (parsed.Diagnostics ?? Array.Empty<HookDiagnostic>()).ToList();
                diags.Add(new HookDiagnostic(hook.Id, "warning", "COMMAND_HOOK_OUTPUT_TRUNCATED", $"Command hook '{hook.Id}' output exceeded {MaxCommandOutputBytes / 1024}KB cap."));
                return parsed with { ExitCode = 0, Diagnostics = diags };
            }
            return parsed with { ExitCode = 0 };
        }

        var trimmed = stdout.Trim();
        var diagnostics = string.IsNullOrWhiteSpace(stderr)
            ? null
            : new List<HookDiagnostic> { new(hook.Id, "info", "COMMAND_HOOK_STDERR", stderr.Trim()) };
        if (stdoutTruncated)
        {
            diagnostics ??= new List<HookDiagnostic>();
            diagnostics.Add(new HookDiagnostic(hook.Id, "warning", "COMMAND_HOOK_OUTPUT_TRUNCATED", $"Command hook '{hook.Id}' stdout exceeded {MaxCommandOutputBytes / 1024}KB cap and was truncated."));
        }

        return new HookExecutionResult
        {
            HookId = hook.Id,
            Decision = HookDecisionKind.None,
            AdditionalContext = string.IsNullOrWhiteSpace(trimmed) ? null : trimmed,
            Diagnostics = diagnostics,
            ExitCode = 0
        };
    }

    private static HookExecutionResult? TryParseCommandStdoutJson(string hookId, string stdout, out bool isMalformedJson)
    {
        isMalformedJson = false;
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return null;
        }

        var trimmed = stdout.Trim();
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('['))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                isMalformedJson = true;
                return null;
            }

            var decision = HookDecisionKind.None;
            string? reason = TryGetString(root, "reason") ?? TryGetString(root, "stopReason");
            string? additionalContext = TryGetString(root, "additionalContext") ?? TryGetString(root, "systemMessage");
            string? updatedInputJson = null;
            var suppressOutput = TryGetBool(root, "suppressOutput") ?? false;

            if (TryGetBool(root, "continue") == false)
            {
                decision = HookDecisionKind.Deny;
            }

            if (TryGetString(root, "decision") is { } topDecision)
            {
                decision = MaxDecision(decision, ParseDecisionString(topDecision));
            }

            if (TryGetPropertyIgnoreCase(root, "updatedInput", out var topUpdated) &&
                topUpdated.ValueKind == JsonValueKind.Object)
            {
                updatedInputJson = CanonicalJsonSerializer.Serialize(topUpdated);
            }

            if (TryGetPropertyIgnoreCase(root, "hookSpecificOutput", out var specific) &&
                specific.ValueKind == JsonValueKind.Object)
            {
                if (TryGetString(specific, "permissionDecision") is { } permDec)
                {
                    decision = MaxDecision(decision, ParseDecisionString(permDec));
                }

                reason ??= TryGetString(specific, "permissionDecisionReason");
                var specCtx = TryGetString(specific, "additionalContext");
                if (!string.IsNullOrWhiteSpace(specCtx))
                {
                    additionalContext = string.IsNullOrWhiteSpace(additionalContext)
                        ? specCtx
                        : $"{additionalContext}\n{specCtx}";
                }

                if (TryGetPropertyIgnoreCase(specific, "updatedInput", out var specUpdated) &&
                    specUpdated.ValueKind == JsonValueKind.Object)
                {
                    updatedInputJson = CanonicalJsonSerializer.Serialize(specUpdated);
                }
            }

            List<HookDiagnostic>? diagnostics = null;
            if (TryGetPropertyIgnoreCase(root, "diagnostics", out var diagArr) && diagArr.ValueKind == JsonValueKind.Array)
            {
                diagnostics = new List<HookDiagnostic>();
                foreach (var item in diagArr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var msg = TryGetString(item, "message");
                    if (string.IsNullOrWhiteSpace(msg))
                    {
                        continue;
                    }

                    diagnostics.Add(new HookDiagnostic(
                        hookId,
                        TryGetString(item, "severity") ?? "info",
                        TryGetString(item, "code") ?? "COMMAND_HOOK_DIAGNOSTIC",
                        msg,
                        TryGetString(item, "filePath"),
                        TryGetInt(item, "line"),
                        TryGetInt(item, "column")));
                }
            }

            return new HookExecutionResult
            {
                HookId = hookId,
                Decision = decision,
                Reason = reason,
                UpdatedInputJson = updatedInputJson,
                AdditionalContext = additionalContext,
                Diagnostics = diagnostics,
                SuppressOutput = suppressOutput
            };
        }
        catch (JsonException)
        {
            isMalformedJson = true;
            return null;
        }
    }

    private static string BuildCommandStdinJson(HookContext context)
    {
        var root = new JsonObject
        {
            ["hook_event_name"] = context.Event.ToProtocolName(),
            ["session_id"] = context.SessionId,
            ["turn_id"] = context.TurnId,
            ["cwd"] = context.WorkspaceRoot,
            ["permission_mode"] = context.PermissionMode,
            ["work_mode"] = context.WorkMode,
            ["stop_hook_active"] = context.StopHookActive,
            ["tool_name"] = context.ToolName,
            ["tool_call_id"] = context.ToolCallId,
            ["target"] = context.Target,
            ["tool_response"] = context.ToolOutput,
            ["tool_succeeded"] = context.ToolSucceeded,
            ["tool_error_code"] = context.ToolErrorCode,
            ["user_prompt"] = context.UserPrompt,
            ["subagent_id"] = context.SubagentId,
            ["subagent_role"] = context.SubagentRole,
            ["notification_message"] = context.NotificationMessage
        };

        if (!string.IsNullOrWhiteSpace(context.ArgumentsJson))
        {
            try
            {
                root["tool_input"] = JsonNode.Parse(context.ArgumentsJson);
            }
            catch (JsonException)
            {
                root["tool_input"] = context.ArgumentsJson;
            }
        }
        else
        {
            root["tool_input"] = null;
        }

        return root.ToJsonString();
    }

    private static void PopulateProcessCommandAndArgs(ProcessStartInfo psi, string command, IReadOnlyList<string>? args)
    {
        if (args is { Count: > 0 })
        {
            psi.FileName = command;
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }
            return;
        }

        if (File.Exists(command))
        {
            psi.FileName = command;
            return;
        }

        var tokens = SplitCommandLineTokens(command);
        if (tokens.Count == 0)
        {
            psi.FileName = command;
            return;
        }

        psi.FileName = tokens[0];
        for (var i = 1; i < tokens.Count; i++)
        {
            psi.ArgumentList.Add(tokens[i]);
        }
    }

    private static List<string> SplitCommandLineTokens(string commandLine)
    {
        var tokens = new List<string>();
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return tokens;
        }

        var sb = new StringBuilder();
        var inQuotes = false;
        var quoteChar = '\0';

        for (var i = 0; i < commandLine.Length; i++)
        {
            var c = commandLine[i];
            if (inQuotes)
            {
                if (c == quoteChar)
                {
                    inQuotes = false;
                }
                else
                {
                    sb.Append(c);
                }
            }
            else if (c is '"' or '\'')
            {
                inQuotes = true;
                quoteChar = c;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (sb.Length > 0)
                {
                    tokens.Add(sb.ToString());
                    sb.Clear();
                }
            }
            else
            {
                sb.Append(c);
            }
        }

        if (sb.Length > 0)
        {
            tokens.Add(sb.ToString());
        }

        return tokens;
    }

    private static HookExecutionResult ApplyFailurePolicy(
        HookDefinition hook,
        string errorMessage,
        bool timedOut,
        int? exitCode = null)
    {
        var code = timedOut ? "HOOK_TIMEOUT" : "HOOK_EXECUTION_ERROR";
        var severity = hook.FailurePolicy is HookFailurePolicy.FailClosedDeny or HookFailurePolicy.FailClosedAsk
            ? "error"
            : "warning";

        var diag = new[] { new HookDiagnostic(hook.Id, severity, code, errorMessage) };
        var decision = hook.FailurePolicy switch
        {
            HookFailurePolicy.FailClosedDeny => HookDecisionKind.Deny,
            HookFailurePolicy.FailClosedAsk => HookDecisionKind.Ask,
            _ => HookDecisionKind.None
        };

        return new HookExecutionResult
        {
            HookId = hook.Id,
            Decision = decision,
            Reason = decision is HookDecisionKind.Deny or HookDecisionKind.Ask ? errorMessage : null,
            AdditionalContext = hook.FailurePolicy == HookFailurePolicy.FailOpenWithWarning ? errorMessage : null,
            Diagnostics = diag,
            TimedOut = timedOut,
            ExitCode = exitCode
        };
    }

    private AggregatedHookResult AggregateResults(
        HookContext context,
        HookExecutionResult[] results,
        TurnHookState turnState)
    {
        var decision = HookDecisionKind.None;
        var denyReasons = new List<string>();
        var askReasons = new List<string>();
        var contexts = new List<string>();
        var diagnostics = new List<HookDiagnostic>();
        var anchors = new List<PreCompactAnchor>();

        foreach (var r in results)
        {
            decision = MaxDecision(decision, r.Decision);

            if (r.Decision == HookDecisionKind.Deny && !string.IsNullOrWhiteSpace(r.Reason))
            {
                denyReasons.Add(r.Reason);
            }
            else if (r.Decision == HookDecisionKind.Ask && !string.IsNullOrWhiteSpace(r.Reason))
            {
                askReasons.Add(r.Reason);
            }

            if (!r.SuppressOutput && !string.IsNullOrWhiteSpace(r.AdditionalContext))
            {
                contexts.Add(r.AdditionalContext);
            }

            if (r.Diagnostics is { Count: > 0 })
            {
                diagnostics.AddRange(r.Diagnostics);
            }

            if (r.PreCompactAnchors is { Count: > 0 })
            {
                anchors.AddRange(r.PreCompactAnchors);
            }
        }

        var mergedInputJson = MergeUpdatedInputs(context.ArgumentsJson, results, diagnostics);

        double totalTurnCredits;
        lock (turnState.Sync)
        {
            totalTurnCredits = turnState.CreditsUsed;
        }

        return new AggregatedHookResult
        {
            Decision = decision,
            BlockReason = denyReasons.Count > 0 ? string.Join(" | ", denyReasons) : null,
            AskReason = askReasons.Count > 0 ? string.Join(" | ", askReasons) : null,
            UpdatedInputJson = mergedInputJson,
            AdditionalContexts = contexts,
            Diagnostics = diagnostics,
            PreCompactAnchors = anchors,
            HookResults = results,
            ExecutedCount = results.Length,
            SkippedCount = 0,
            TotalCreditsChargedInTurn = totalTurnCredits
        };
    }

    private static string? MergeUpdatedInputs(
        string? baseArgumentsJson,
        HookExecutionResult[] results,
        List<HookDiagnostic> diagnostics)
    {
        var updates = results.Where(r => !string.IsNullOrWhiteSpace(r.UpdatedInputJson)).ToList();
        if (updates.Count == 0)
        {
            return null;
        }

        JsonObject merged;
        if (!string.IsNullOrWhiteSpace(baseArgumentsJson))
        {
            try
            {
                merged = JsonNode.Parse(baseArgumentsJson) as JsonObject ?? new JsonObject();
            }
            catch (JsonException)
            {
                merged = new JsonObject();
            }
        }
        else
        {
            merged = new JsonObject();
        }

        var modifiedPropertyValues = new Dictionary<string, (string HookId, string CanonicalValue)>(StringComparer.Ordinal);

        // Apply lower-decision hooks first so higher-security hooks take precedence on any conflict.
        foreach (var result in updates.OrderBy(u => (int)u.Decision))
        {
            JsonObject? patch;
            try
            {
                patch = JsonNode.Parse(result.UpdatedInputJson!) as JsonObject;
            }
            catch (JsonException)
            {
                continue;
            }

            if (patch is null)
            {
                continue;
            }

            foreach (var prop in patch)
            {
                var canonicalVal = prop.Value is null
                    ? "null"
                    : CanonicalJsonSerializer.CanonicalizeJson(prop.Value.ToJsonString());

                if (modifiedPropertyValues.TryGetValue(prop.Key, out var prev) &&
                    !string.Equals(prev.CanonicalValue, canonicalVal, StringComparison.Ordinal))
                {
                    diagnostics.Add(new HookDiagnostic(
                        result.HookId,
                        "warning",
                        "HOOK_UPDATED_INPUT_CONFLICT",
                        $"Hook '{result.HookId}' overrode property '{prop.Key}' previously modified by '{prev.HookId}'."));
                }

                modifiedPropertyValues[prop.Key] = (result.HookId, canonicalVal);
                merged[prop.Key] = prop.Value?.DeepClone();
            }
        }

        return CanonicalJsonSerializer.Serialize(merged);
    }

    private AggregatedHookResult ApplyStopAntiLoopGuardrails(
        HookContext context,
        AggregatedHookResult aggregated,
        TurnHookState turnState)
    {
        if (context.Event != HookEvent.Stop)
        {
            return aggregated;
        }

        lock (turnState.Sync)
        {
            if (aggregated.Decision != HookDecisionKind.Deny)
            {
                turnState.ConsecutiveStopBlocks = 0;
                turnState.LastStopBlockFingerprints.Clear();
                return aggregated;
            }

            var blockingResults = aggregated.HookResults
                .Where(r => r.Decision == HookDecisionKind.Deny)
                .ToList();

            // Layer 3: (HookId + diagnostic summary) SHA-256 fingerprint deduplication.
            var allSameAsPrevious = blockingResults.Count > 0;
            var currentFingerprints = new Dictionary<string, (string Fingerprint, int Count)>(StringComparer.Ordinal);

            foreach (var block in blockingResults)
            {
                var diagSummary = BuildDiagnosticSummary(block);
                var fingerprint = CanonicalJsonSerializer.ComputeSha256HexFromText($"{block.HookId}\n{diagSummary}");

                if (turnState.LastStopBlockFingerprints.TryGetValue(block.HookId, out var prev) &&
                    string.Equals(prev.Fingerprint, fingerprint, StringComparison.Ordinal))
                {
                    var nextCount = prev.Count + 1;
                    currentFingerprints[block.HookId] = (fingerprint, nextCount);
                    if (nextCount < Math.Max(2, _options.DuplicateFingerprintLimit))
                    {
                        allSameAsPrevious = false;
                    }
                }
                else
                {
                    currentFingerprints[block.HookId] = (fingerprint, 1);
                    allSameAsPrevious = false;
                }
            }

            turnState.LastStopBlockFingerprints.Clear();
            foreach (var kv in currentFingerprints)
            {
                turnState.LastStopBlockFingerprints[kv.Key] = kv.Value;
            }

            if (allSameAsPrevious)
            {
                var fuseReason = "Stop hook blocked with identical diagnostic fingerprint twice consecutively; loop fuse tripped to allow completion.";
                var newDiags = aggregated.Diagnostics.ToList();
                newDiags.Add(new HookDiagnostic("agent-hook-engine", "warning", "STOP_HOOK_DUPLICATE_FUSE_TRIPPED", fuseReason));

                var newContexts = aggregated.AdditionalContexts.ToList();
                newContexts.Add($"[Hook Loop Fuse] {fuseReason}");

                turnState.ConsecutiveStopBlocks = 0;
                turnState.LastStopBlockFingerprints.Clear();

                return aggregated with
                {
                    Decision = HookDecisionKind.None,
                    BlockReason = null,
                    Diagnostics = newDiags,
                    AdditionalContexts = newContexts,
                    LoopGuardTripped = true,
                    LoopGuardReason = fuseReason
                };
            }

            // Layer 2: MaxConsecutiveStopBlocks (default 2) or TaskLoop limit (default 8 / hard cap 15).
            turnState.ConsecutiveStopBlocks++;
            var limit = context.IsTaskLoop
                ? Math.Clamp(_options.TaskLoopMaxStopBlocks, 1, HookEngineOptions.HardTaskLoopStopBlockCap)
                : Math.Max(1, _options.MaxConsecutiveStopBlocks);

            if (turnState.ConsecutiveStopBlocks > limit)
            {
                var fuseReason = $"Consecutive Stop hook blocks ({turnState.ConsecutiveStopBlocks}) exceeded limit ({limit}); loop fuse tripped to allow completion.";
                var newDiags = aggregated.Diagnostics.ToList();
                newDiags.Add(new HookDiagnostic("agent-hook-engine", "warning", "STOP_HOOK_MAX_BLOCKS_FUSE_TRIPPED", fuseReason));

                var newContexts = aggregated.AdditionalContexts.ToList();
                newContexts.Add($"[Hook Loop Fuse] {fuseReason}");

                turnState.ConsecutiveStopBlocks = 0;
                turnState.LastStopBlockFingerprints.Clear();

                return aggregated with
                {
                    Decision = HookDecisionKind.None,
                    BlockReason = null,
                    Diagnostics = newDiags,
                    AdditionalContexts = newContexts,
                    LoopGuardTripped = true,
                    LoopGuardReason = fuseReason
                };
            }

            return aggregated;
        }
    }

    private static string BuildDiagnosticSummary(HookExecutionResult result)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(result.Reason))
        {
            sb.Append(result.Reason.Trim());
        }

        if (result.Diagnostics is { Count: > 0 })
        {
            foreach (var d in result.Diagnostics.OrderBy(x => x.Code, StringComparer.Ordinal))
            {
                sb.Append('|').Append(d.Code).Append(':').Append(d.Message.Trim());
            }
        }

        return sb.ToString();
    }

    private static HookDecisionKind MaxDecision(HookDecisionKind a, HookDecisionKind b)
        => (int)a >= (int)b ? a : b;

    private static HookDecisionKind ParseDecisionString(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "block" or "deny" => HookDecisionKind.Deny,
        "ask" => HookDecisionKind.Ask,
        "allow" or "approve" => HookDecisionKind.Allow,
        _ => HookDecisionKind.None
    };

    private static string GetTurnKey(string sessionId, string turnId)
        => $"{sessionId}\0{turnId}";

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? TryGetString(JsonElement obj, string name)
        => TryGetPropertyIgnoreCase(obj, name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static bool? TryGetBool(JsonElement obj, string name)
        => TryGetPropertyIgnoreCase(obj, name, out var el) && (el.ValueKind is JsonValueKind.True or JsonValueKind.False)
            ? el.GetBoolean()
            : null;

    private static int? TryGetInt(JsonElement obj, string name)
        => TryGetPropertyIgnoreCase(obj, name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var i)
            ? i
            : null;

    private sealed class TurnHookState
    {
        public readonly object Sync = new();
        public readonly SemaphoreSlim LlmBudgetGate = new(1, 1);
        public bool StopHookActive;
        public int ConsecutiveStopBlocks;
        public double CreditsUsed;
        public readonly Dictionary<string, (string Fingerprint, int Count)> LastStopBlockFingerprints = new(StringComparer.Ordinal);
    }
}

public static class HookMatcher
{
    private static readonly TimeSpan RegexMatchTimeout = TimeSpan.FromMilliseconds(200);

    public static bool IsMatch(string? matcher, string? value)
    {
        if (string.IsNullOrWhiteSpace(matcher) || matcher.Trim() == "*")
        {
            return true;
        }

        var trimmed = matcher.Trim();
        var candidate = value ?? string.Empty;

        try
        {
            if (trimmed.Length >= 2 && trimmed.StartsWith('/') && trimmed.EndsWith('/'))
            {
                var pattern = trimmed[1..^1];
                return Regex.IsMatch(candidate, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexMatchTimeout);
            }

            // Pure glob pattern without explicit regex operators
            if (trimmed.Contains('*') && !trimmed.Contains(".*", StringComparison.Ordinal) &&
                !trimmed.Contains('|') && !trimmed.StartsWith('^'))
            {
                var globRegex = "^" + Regex.Escape(trimmed).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
                return Regex.IsMatch(candidate, globRegex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexMatchTimeout);
            }

            // Regex operators (|, ^, $, .*, .+, [, (, \)
            if (trimmed.IndexOfAny(['|', '^', '$', '[', '(', '\\', '+']) >= 0 ||
                trimmed.Contains(".*", StringComparison.Ordinal) ||
                trimmed.Contains(".+", StringComparison.Ordinal))
            {
                return Regex.IsMatch(candidate, trimmed, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexMatchTimeout);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }

        return string.Equals(trimmed, candidate, StringComparison.OrdinalIgnoreCase);
    }
}
