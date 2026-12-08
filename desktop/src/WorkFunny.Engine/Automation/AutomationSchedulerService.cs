using System.Collections.Concurrent;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Storage;

namespace WorkFunny.Engine.Automation;

/// <summary>
/// Schedules and executes local prompt automations with real Cron/TimeZone parsing,
/// startup crash cleanup, misfire recovery, slot deduplication, per-task &amp; global
/// concurrency gates, failure auto-pause, and desktop notification events.
/// </summary>
public sealed class AutomationSchedulerService : IDisposable
{
    public const int DefaultMaxConcurrentRuns = 2;
    private static readonly TimeSpan OnTimeGracePeriod = TimeSpan.FromMinutes(5);

    private readonly AppDatabase _db;
    private readonly Func<AutomationExecutionContext, CancellationToken, Task<AutomationExecutionOutcome>> _executor;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _perTaskGates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _inFlightScheduled = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _globalGate;
    private readonly object _timerLock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private CancellationTokenSource? _runCts;
    private Timer? _timer;
    private int _ticking;
    private int _disposed;
    private int _gatesDisposed;
    private int _activeExecutions;

    public AutomationSchedulerService(
        AppDatabase db,
        Func<AutomationDto, CancellationToken, Task<string>>? executor = null)
        : this(db, executor, headlessExecutor: null, maxConcurrentRuns: DefaultMaxConcurrentRuns)
    {
    }

    public AutomationSchedulerService(
        AppDatabase db,
        HeadlessAutomationExecutor? headlessExecutor,
        int maxConcurrentRuns = DefaultMaxConcurrentRuns)
        : this(db, executor: null, headlessExecutor: headlessExecutor, maxConcurrentRuns: maxConcurrentRuns)
    {
    }

    private AutomationSchedulerService(
        AppDatabase db,
        Func<AutomationDto, CancellationToken, Task<string>>? executor,
        HeadlessAutomationExecutor? headlessExecutor,
        int maxConcurrentRuns)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        var concurrency = Math.Clamp(maxConcurrentRuns, 1, 8);
        _globalGate = new SemaphoreSlim(concurrency, concurrency);

        if (headlessExecutor is not null)
        {
            _executor = headlessExecutor.ExecuteAsync;
        }
        else if (executor is not null)
        {
            _executor = async (ctx, ct) =>
            {
                var output = await executor(ctx.Automation, ct).ConfigureAwait(false);
                return new AutomationExecutionOutcome(
                    Status: "completed",
                    Output: output,
                    SessionId: ctx.SessionId,
                    TurnId: ctx.TurnId,
                    ModelId: ctx.Automation.ModelId,
                    StepsExecuted: 1,
                    PromptTokens: 0,
                    CompletionTokens: 0,
                    EstimatedCredits: 0,
                    StopReason: "stop");
            };
        }
        else
        {
            _executor = DefaultExecutorAsync;
        }
    }

    public event Action<RpcEvent>? EventEmitted;

    public void Start(TimeSpan? pollInterval = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _db.MarkStaleRunningAutomationRunsAborted();
        var interval = pollInterval ?? TimeSpan.FromSeconds(30);
        lock (_timerLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }
            _timer?.Dispose();
            try { _runCts?.Cancel(); } catch (ObjectDisposedException) { }
            _runCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            var runToken = _runCts.Token;
            _timer = new Timer(_ => _ = CheckDueAutomationsAsync(runToken), null, interval, interval);
        }
    }

    public void Stop()
    {
        CancellationTokenSource? ctsToCancel;
        lock (_timerLock)
        {
            _timer?.Dispose();
            _timer = null;
            ctsToCancel = _runCts;
            _runCts = null;
        }

        if (ctsToCancel is not null)
        {
            try
            {
                ctsToCancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public IReadOnlyList<AutomationDto> List() => _db.ListAutomations();

    public AutomationDto Save(AutomationSaveRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        CronScheduleParser.ValidateOrThrow(request.Schedule, request.TimeZoneId);
        var normalizedPolicy = MisfirePolicies.Normalize(request.MisfirePolicy);
        var normalizedReq = request with { MisfirePolicy = normalizedPolicy };
        var next = normalizedReq.Enabled
            ? CronScheduleParser.ComputeNextRun(normalizedReq.Schedule, normalizedReq.TimeZoneId, DateTimeOffset.UtcNow)
            : null;
        return _db.SaveAutomation(normalizedReq, next);
    }

    public AutomationDto Toggle(string id, bool enabled)
    {
        var existing = _db.GetAutomation(id) ?? throw new KeyNotFoundException($"Automation '{id}' not found.");
        var next = enabled
            ? CronScheduleParser.ComputeNextRun(existing.Schedule, existing.TimeZoneId, DateTimeOffset.UtcNow)
            : null;
        return _db.ToggleAutomation(id, enabled, next);
    }

    public bool Delete(string id)
    {
        var deleted = _db.DeleteAutomation(id);
        _perTaskGates.TryRemove(id, out _);
        return deleted;
    }

    public IReadOnlyList<AutomationRunDto> ListRuns(string automationId)
        => _db.ListAutomationRuns(automationId);

    public async Task<AutomationRunDto> RunNowAsync(string id, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var run = await ExecuteSlotAsync(
            id,
            scheduledFireAt: null,
            triggerSource: "manual",
            nowOverride: null,
            ct: ct).ConfigureAwait(false);
        return run ?? throw new InvalidOperationException($"Failed to start manual run for automation '{id}'.");
    }

    public async Task CheckDueAutomationsAsync(CancellationToken ct = default, DateTimeOffset? nowOverride = null)
    {
        if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested)
        {
            return;
        }

        if (Interlocked.Exchange(ref _ticking, 1) == 1)
        {
            return;
        }

        var runTasks = new List<Task>();
        var releaseTickInFinally = true;
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested)
            {
                return;
            }

            var now = (nowOverride ?? DateTimeOffset.UtcNow).ToUniversalTime();
            var automations = _db.ListAutomations()
                .Where(a => a.Enabled && a.NextRunAt is not null && a.NextRunAt.Value.ToUniversalTime() <= now)
                .ToList();

            foreach (var item in automations)
            {
                if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                {
                    break;
                }

                if (!_inFlightScheduled.TryAdd(item.Id, 0))
                {
                    continue;
                }

                var dispatched = false;
                try
                {
                    var dueAt = item.NextRunAt!.Value.ToUniversalTime();
                    DateTimeOffset? slotToFire;
                    string triggerSource;

                    CronScheduleParser.ValidateOrThrow(item.Schedule, item.TimeZoneId);

                    if (now - dueAt <= OnTimeGracePeriod)
                    {
                        slotToFire = dueAt;
                        triggerSource = "schedule";
                    }
                    else
                    {
                        if (string.Equals(item.MisfirePolicy, MisfirePolicies.Skip, StringComparison.OrdinalIgnoreCase))
                        {
                            var skippedNext = CronScheduleParser.ComputeNextRun(item.Schedule, item.TimeZoneId, now);
                            _db.UpdateAutomationNextRun(item.Id, skippedNext);
                            continue;
                        }

                        slotToFire = CronScheduleParser.ComputeLatestMissedSlotFromDueAt(
                            item.Schedule,
                            item.TimeZoneId,
                            dueAt,
                            now,
                            item.MisfirePolicy,
                            item.MisfireWindowMinutes);

                        if (slotToFire is null)
                        {
                            var expiredNext = CronScheduleParser.ComputeNextRun(item.Schedule, item.TimeZoneId, now);
                            _db.UpdateAutomationNextRun(item.Id, expiredNext);
                            continue;
                        }

                        triggerSource = "misfire_recovery";
                    }

                    runTasks.Add(ExecuteScheduledSlotAsync(item.Id, slotToFire, triggerSource, now, ct));
                    dispatched = true;
                }
                catch
                {
                    // Isolate corrupt/invalid automation rows so healthy automations still dispatch.
                }
                finally
                {
                    if (!dispatched)
                    {
                        _inFlightScheduled.TryRemove(item.Id, out _);
                    }
                }
            }

            // Release _ticking immediately after scanning and dispatching so long runs do not starve concurrent ticks.
            Interlocked.Exchange(ref _ticking, 0);
            releaseTickInFinally = false;
        }
        finally
        {
            if (releaseTickInFinally)
            {
                Interlocked.Exchange(ref _ticking, 0);
            }
        }

        if (runTasks.Count > 0)
        {
            await Task.WhenAll(runTasks).ConfigureAwait(false);
        }
    }

    private async Task ExecuteScheduledSlotAsync(
        string id,
        DateTimeOffset? scheduledFireAt,
        string triggerSource,
        DateTimeOffset? nowOverride,
        CancellationToken ct)
    {
        try
        {
            await ExecuteSlotAsync(id, scheduledFireAt, triggerSource, nowOverride, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested)
        {
            // Expected during Stop()/Dispose().
        }
        catch
        {
            // Isolate per-automation failures so one corrupt row does not abort concurrent scheduled tasks in Task.WhenAll.
        }
        finally
        {
            _inFlightScheduled.TryRemove(id, out _);
        }
    }

    public static DateTimeOffset? ComputeNextRun(string schedule, DateTimeOffset from, string timeZoneId = "Local")
        => CronScheduleParser.ComputeNextRun(schedule, timeZoneId, from);

    private async Task<AutomationRunDto?> ExecuteSlotAsync(
        string id,
        DateTimeOffset? scheduledFireAt,
        string triggerSource,
        DateTimeOffset? nowOverride,
        CancellationToken ct)
    {
        Interlocked.Increment(ref _activeExecutions);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return null;
            }

            CancellationTokenSource? linkedCts = null;
            var effectiveCt = ct;
            try
            {
                var runCts = !string.Equals(triggerSource, "manual", StringComparison.OrdinalIgnoreCase)
                    ? Volatile.Read(ref _runCts)
                    : null;
                linkedCts = runCts is not null
                    ? CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token, runCts.Token)
                    : CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
                effectiveCt = linkedCts.Token;
            }
            catch (ObjectDisposedException)
            {
                return null;
            }

            using (linkedCts)
            {
                var automation = _db.GetAutomation(id) ?? throw new KeyNotFoundException($"Automation '{id}' not found.");
                var taskGate = _perTaskGates.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));

                await taskGate.WaitAsync(effectiveCt).ConfigureAwait(false);
                try
                {
                    await _globalGate.WaitAsync(effectiveCt).ConfigureAwait(false);
                    try
                    {
                        if (Volatile.Read(ref _disposed) != 0)
                        {
                            return null;
                        }

                        // Re-read automation in case it was paused/updated while queued.
                        automation = _db.GetAutomation(id) ?? throw new KeyNotFoundException($"Automation '{id}' not found.");
                        var isManual = string.Equals(triggerSource, "manual", StringComparison.OrdinalIgnoreCase);
                        if (!isManual && !automation.Enabled)
                        {
                            return null;
                        }

                        var startedAt = (nowOverride ?? DateTimeOffset.UtcNow).ToUniversalTime();
                        var sessionId = $"auto_{Guid.NewGuid():N}"[..20];
                        var turnId = Guid.NewGuid().ToString("N");

                        if (!_db.TryReserveAutomationRunSlot(
                            automation.Id,
                            scheduledFireAt,
                            triggerSource,
                            startedAt,
                            sessionId,
                            turnId,
                            automation.ModelId,
                            out var runId) || runId is null)
                        {
                            // Duplicate slot blocked by uq_automation_runs_slot; advance NextRunAt so scheduler does not retry this slot on every tick.
                            if (!isManual && automation.Enabled)
                            {
                                var dupAnchor = scheduledFireAt is not null && scheduledFireAt.Value > startedAt
                                    ? scheduledFireAt.Value
                                    : startedAt;
                                DateTimeOffset? nextAfterDup = null;
                                try
                                {
                                    nextAfterDup = CronScheduleParser.ComputeNextRun(automation.Schedule, automation.TimeZoneId, dupAnchor);
                                }
                                catch
                                {
                                    nextAfterDup = null;
                                }
                                _db.UpdateAutomationNextRun(automation.Id, nextAfterDup);
                            }
                            return null;
                        }

                        AutomationExecutionOutcome outcome;
                        try
                        {
                            outcome = await _executor(
                                new AutomationExecutionContext(automation, runId, sessionId, turnId, scheduledFireAt, triggerSource),
                                effectiveCt).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            outcome = new AutomationExecutionOutcome(
                                Status: "aborted",
                                Output: "Automation run aborted.",
                                SessionId: sessionId,
                                TurnId: turnId,
                                ModelId: automation.ModelId,
                                StepsExecuted: 0,
                                PromptTokens: 0,
                                CompletionTokens: 0,
                                EstimatedCredits: 0,
                                StopReason: "aborted");
                        }
                        catch (Exception ex)
                        {
                            outcome = new AutomationExecutionOutcome(
                                Status: "error",
                                Output: ex.Message,
                                SessionId: sessionId,
                                TurnId: turnId,
                                ModelId: automation.ModelId,
                                StepsExecuted: 0,
                                PromptTokens: 0,
                                CompletionTokens: 0,
                                EstimatedCredits: 0,
                                StopReason: "execution_error");
                        }

                        var finishedAt = nowOverride?.ToUniversalTime() ?? DateTimeOffset.UtcNow;
                        var run = _db.CompleteAutomationRun(
                            runId,
                            outcome.Status,
                            outcome.Output,
                            finishedAt,
                            sessionId: outcome.SessionId,
                            turnId: outcome.TurnId,
                            modelId: outcome.ModelId,
                            stepsExecuted: outcome.StepsExecuted,
                            promptTokens: outcome.PromptTokens,
                            completionTokens: outcome.CompletionTokens,
                            estimatedCredits: outcome.EstimatedCredits,
                            stopReason: outcome.StopReason);

                        var succeeded = string.Equals(outcome.Status, "completed", StringComparison.OrdinalIgnoreCase);
                        var latestAutomation = _db.GetAutomation(automation.Id);
                        var autoPaused = false;
                        if (latestAutomation is not null)
                        {
                            DateTimeOffset? nextRun;
                            if (!latestAutomation.Enabled)
                            {
                                nextRun = null;
                            }
                            else if (isManual)
                            {
                                // Manual RunNowAsync must preserve existing scheduled next_run_at.
                                nextRun = latestAutomation.NextRunAt;
                            }
                            else
                            {
                                var nextAnchor = scheduledFireAt is not null && scheduledFireAt.Value > finishedAt
                                    ? scheduledFireAt.Value
                                    : finishedAt;
                                try
                                {
                                    nextRun = CronScheduleParser.ComputeNextRun(
                                        latestAutomation.Schedule,
                                        latestAutomation.TimeZoneId,
                                        nextAnchor);
                                }
                                catch
                                {
                                    nextRun = null;
                                    succeeded = false;
                                }
                            }

                            (_, autoPaused) = _db.RecordAutomationOutcome(latestAutomation.Id, succeeded, finishedAt, nextRun);
                        }

                        var notifyTarget = latestAutomation ?? automation;
                        EventEmitted?.Invoke(RpcEvent.Create(
                            "automation.runCompleted",
                            new AutomationRunCompletedEvent(
                                notifyTarget.Id,
                                notifyTarget.Name,
                                run.Id,
                                outcome.Status,
                                outcome.Output,
                                finishedAt,
                                SessionId: outcome.SessionId,
                                StopReason: outcome.StopReason,
                                EstimatedCredits: outcome.EstimatedCredits)));

                        var shouldNotify = (succeeded && notifyTarget.NotifyOnComplete) || (!succeeded && notifyTarget.NotifyOnError);
                        if (shouldNotify)
                        {
                            var preview = outcome.Output.Length > 180 ? $"{outcome.Output[..180]}..." : outcome.Output;
                            if (autoPaused)
                            {
                                preview = $"[Paused after consecutive failures] {preview}";
                            }
                            EventEmitted?.Invoke(RpcEvent.Create(
                                "automation.notification",
                                new AutomationNotificationEvent(
                                    notifyTarget.Id,
                                    notifyTarget.Name,
                                    run.Id,
                                    outcome.SessionId,
                                    outcome.Status,
                                    Title: $"WorkFunny · {notifyTarget.Name}",
                                    Message: preview,
                                    CreatedAt: finishedAt)));
                        }

                        return run;
                    }
                    finally
                    {
                        _globalGate.Release();
                    }
                }
                finally
                {
                    taskGate.Release();
                }
            }
        }
        finally
        {
            if (Interlocked.Decrement(ref _activeExecutions) == 0 && Volatile.Read(ref _disposed) != 0)
            {
                DisposeGatesSafely();
            }
        }
    }

    private static Task<AutomationExecutionOutcome> DefaultExecutorAsync(
        AutomationExecutionContext ctx,
        CancellationToken ct)
        => Task.FromResult(new AutomationExecutionOutcome(
            Status: "completed",
            Output: $"Executed scheduled prompt '{ctx.Automation.Name}': {ctx.Automation.Prompt}",
            SessionId: ctx.SessionId,
            TurnId: ctx.TurnId,
            ModelId: ctx.Automation.ModelId,
            StepsExecuted: 1,
            PromptTokens: 0,
            CompletionTokens: 0,
            EstimatedCredits: 0,
            StopReason: "stop"));

    private void DisposeGatesSafely()
    {
        if (Interlocked.Exchange(ref _gatesDisposed, 1) != 0)
        {
            return;
        }

        _globalGate.Dispose();
        foreach (var gate in _perTaskGates.Values)
        {
            gate.Dispose();
        }
        _perTaskGates.Clear();
        _disposeCts.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Stop();
        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        if (Volatile.Read(ref _activeExecutions) == 0)
        {
            DisposeGatesSafely();
        }
    }
}
