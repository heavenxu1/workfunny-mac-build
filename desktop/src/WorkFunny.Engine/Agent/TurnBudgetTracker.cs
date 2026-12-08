using WorkFunny.Contracts.Dto;

namespace WorkFunny.Engine.Agent;

public sealed record BudgetStepResult(
    double StepCredits,
    int TotalSteps,
    double TotalCredits,
    bool ShouldSoftConverge,
    bool IsHardBudgetExceeded,
    string? ConvergenceReason);

public sealed record TurnBudgetSnapshot(
    int TotalSteps,
    int PromptTokens,
    int CompletionTokens,
    int CachedTokens,
    int CacheWriteTokens,
    long TotalDurationMs,
    double EstimatedCredits,
    int MaxSteps,
    double MaxCredits,
    double SoftConvergenceRatio,
    bool ShouldSoftConverge,
    bool IsHardBudgetExceeded,
    IReadOnlyDictionary<string, TurnUsageSummaryDto> SubagentUsages);

public sealed record ModelPricingSpec(
    double InputCreditsPer1k = 5.0,
    double OutputCreditsPer1k = 5.0,
    double CreditMultiplier = 1.0,
    double CachedInputRate = 0.2,
    double CacheWriteRate = 1.25,
    bool RoundUpToInteger = true);

/// <summary>
/// Thread-safe shared turn ledger tracking steps, tokens, cache metrics, and multiplier-adjusted credits
/// across the primary agent loop and concurrent subagents.
/// </summary>
public sealed class TurnBudgetTracker
{
    public const int DefaultMaxSteps = 40;
    public const double DefaultSoftConvergenceRatio = 0.85;
    public const double MaxCreditMultiplier = 1_000_000.0;
    public const double MaxStepCredits = 1_000_000_000.0;

    private readonly object _lock = new();
    private readonly Dictionary<string, MutableUsageBucket> _subagentBuckets = new(StringComparer.OrdinalIgnoreCase);
    private readonly ModelPricingSpec? _defaultPricing;

    private int _totalSteps;
    private int _promptTokens;
    private int _completionTokens;
    private int _cachedTokens;
    private int _cacheWriteTokens;
    private long _totalDurationMs;
    private double _estimatedCredits;

    public TurnBudgetTracker(
        int maxSteps = DefaultMaxSteps,
        double maxCredits = double.PositiveInfinity,
        double softConvergenceRatio = DefaultSoftConvergenceRatio,
        ModelPricingSpec? defaultPricing = null)
    {
        if (maxSteps <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSteps), "MaxSteps must be greater than zero.");
        }

        if (double.IsNaN(maxCredits) || maxCredits <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCredits), "MaxCredits must be positive (or PositiveInfinity).");
        }

        if (double.IsNaN(softConvergenceRatio) || softConvergenceRatio <= 0 || softConvergenceRatio > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(softConvergenceRatio), "SoftConvergenceRatio must be within (0, 1].");
        }

        MaxSteps = maxSteps;
        MaxCredits = maxCredits;
        SoftConvergenceRatio = softConvergenceRatio;
        _defaultPricing = defaultPricing;
    }

    public int MaxSteps { get; }
    public double MaxCredits { get; }
    public double SoftConvergenceRatio { get; }

    public int TotalSteps
    {
        get { lock (_lock) return _totalSteps; }
    }

    public int PromptTokens
    {
        get { lock (_lock) return _promptTokens; }
    }

    public int CompletionTokens
    {
        get { lock (_lock) return _completionTokens; }
    }

    public int CachedTokens
    {
        get { lock (_lock) return _cachedTokens; }
    }

    public int CacheWriteTokens
    {
        get { lock (_lock) return _cacheWriteTokens; }
    }

    public long TotalDurationMs
    {
        get { lock (_lock) return _totalDurationMs; }
    }

    public double EstimatedCredits
    {
        get { lock (_lock) return _estimatedCredits; }
    }

    public bool ShouldSoftConverge
    {
        get
        {
            lock (_lock)
            {
                return EvaluateSoftConvergeLocked() is not null;
            }
        }
    }

    public bool IsHardBudgetExceeded
    {
        get
        {
            lock (_lock)
            {
                return EvaluateHardExceededLocked();
            }
        }
    }

    public static double ComputeStepCredits(
        int promptTokens,
        int completionTokens,
        int cachedTokens,
        double creditMultiplier = 1.0,
        int cacheWriteTokens = 0)
    {
        var safePrompt = Math.Max(0, promptTokens);
        var safeCompletion = Math.Max(0, completionTokens);
        var safeCacheWrite = Math.Max(0, cacheWriteTokens);
        if (safePrompt == 0 && safeCompletion == 0 && safeCacheWrite == 0)
        {
            return 0.0;
        }

        var safeCached = Math.Clamp(cachedTokens, 0, safePrompt);
        var uncachedPrompt = safePrompt - safeCached;
        var multiplier = double.IsFinite(creditMultiplier) && creditMultiplier > 0
            ? Math.Min(creditMultiplier, MaxCreditMultiplier)
            : 1.0;

        var baseCredits = (uncachedPrompt * 0.5 + safeCached * 0.1 + safeCacheWrite * 0.625 + safeCompletion * 1.5) / 1000.0;
        var rawCredits = baseCredits * multiplier;
        if (!double.IsFinite(rawCredits) || rawCredits > MaxStepCredits)
        {
            return MaxStepCredits;
        }

        return Math.Round(Math.Max(0.01, rawCredits), 4);
    }

    public static double ComputeStepCredits(
        int promptTokens,
        int completionTokens,
        int cachedTokens,
        ModelPricingSpec pricing,
        int cacheWriteTokens = 0)
    {
        ArgumentNullException.ThrowIfNull(pricing);
        var safePrompt = Math.Max(0, promptTokens);
        var safeCompletion = Math.Max(0, completionTokens);
        var safeCacheWrite = Math.Max(0, cacheWriteTokens);
        if (safePrompt == 0 && safeCompletion == 0 && safeCacheWrite == 0)
        {
            return 0.0;
        }

        var safeCached = Math.Clamp(cachedTokens, 0, safePrompt);
        var uncachedPrompt = safePrompt - safeCached;
        var inputRate = double.IsFinite(pricing.InputCreditsPer1k) && pricing.InputCreditsPer1k >= 0
            ? pricing.InputCreditsPer1k
            : 5.0;
        var outputRate = double.IsFinite(pricing.OutputCreditsPer1k) && pricing.OutputCreditsPer1k >= 0
            ? pricing.OutputCreditsPer1k
            : 5.0;
        var cachedRate = double.IsFinite(pricing.CachedInputRate) && pricing.CachedInputRate >= 0
            ? pricing.CachedInputRate
            : 0.2;
        var cacheWriteRate = double.IsFinite(pricing.CacheWriteRate) && pricing.CacheWriteRate >= 0
            ? pricing.CacheWriteRate
            : 1.25;
        var multiplier = double.IsFinite(pricing.CreditMultiplier) && pricing.CreditMultiplier > 0
            ? Math.Min(pricing.CreditMultiplier, MaxCreditMultiplier)
            : 1.0;

        var rawCredits = ((uncachedPrompt * inputRate)
            + (safeCached * inputRate * cachedRate)
            + (safeCacheWrite * inputRate * cacheWriteRate)
            + (safeCompletion * outputRate)) * multiplier / 1000.0;
        if (!double.IsFinite(rawCredits) || rawCredits > MaxStepCredits)
        {
            return MaxStepCredits;
        }

        return pricing.RoundUpToInteger
            ? Math.Max(1.0, Math.Ceiling(rawCredits))
            : Math.Round(Math.Max(0.01, rawCredits), 4);
    }

    public BudgetStepResult RecordStep(
        int promptTokens,
        int completionTokens,
        int cachedTokens,
        double creditMultiplier = 1.0,
        int cacheWriteTokens = 0,
        long durationMs = 0,
        string? subagentId = null,
        ModelPricingSpec? pricingOverride = null)
    {
        var safePrompt = Math.Max(0, promptTokens);
        var safeCompletion = Math.Max(0, completionTokens);
        var safeCached = Math.Clamp(cachedTokens, 0, safePrompt);
        var safeCacheWrite = Math.Max(0, cacheWriteTokens);
        var safeDuration = Math.Max(0L, durationMs);
        var effectivePricing = pricingOverride ?? _defaultPricing;
        var stepCredits = effectivePricing is not null
            ? ComputeStepCredits(safePrompt, safeCompletion, safeCached, effectivePricing, safeCacheWrite)
            : ComputeStepCredits(safePrompt, safeCompletion, safeCached, creditMultiplier, safeCacheWrite);

        lock (_lock)
        {
            _totalSteps = SaturatingAdd(_totalSteps, 1);
            _promptTokens = SaturatingAdd(_promptTokens, safePrompt);
            _completionTokens = SaturatingAdd(_completionTokens, safeCompletion);
            _cachedTokens = SaturatingAdd(_cachedTokens, safeCached);
            _cacheWriteTokens = SaturatingAdd(_cacheWriteTokens, safeCacheWrite);
            _totalDurationMs = SaturatingAdd(_totalDurationMs, safeDuration);
            _estimatedCredits = SaturatingAddCredits(_estimatedCredits, stepCredits);

            if (!string.IsNullOrWhiteSpace(subagentId))
            {
                if (!_subagentBuckets.TryGetValue(subagentId, out var bucket))
                {
                    bucket = new MutableUsageBucket();
                    _subagentBuckets[subagentId] = bucket;
                }

                bucket.StepCount = SaturatingAdd(bucket.StepCount, 1);
                bucket.PromptTokens = SaturatingAdd(bucket.PromptTokens, safePrompt);
                bucket.CompletionTokens = SaturatingAdd(bucket.CompletionTokens, safeCompletion);
                bucket.CachedTokens = SaturatingAdd(bucket.CachedTokens, safeCached);
                bucket.CacheWriteTokens = SaturatingAdd(bucket.CacheWriteTokens, safeCacheWrite);
                bucket.TotalDurationMs = SaturatingAdd(bucket.TotalDurationMs, safeDuration);
                bucket.EstimatedCredits = SaturatingAddCredits(bucket.EstimatedCredits, stepCredits);
            }

            var softReason = EvaluateSoftConvergeLocked();
            var hardExceeded = EvaluateHardExceededLocked();
            return new BudgetStepResult(
                stepCredits,
                _totalSteps,
                _estimatedCredits,
                softReason is not null,
                hardExceeded,
                softReason);
        }
    }

    internal static int SaturatingAdd(int current, int delta)
    {
        var sum = (long)current + delta;
        return sum >= int.MaxValue ? int.MaxValue : (int)sum;
    }

    internal static long SaturatingAdd(long current, long delta)
        => current > long.MaxValue - delta ? long.MaxValue : current + delta;

    internal static double SaturatingAddCredits(double current, double delta)
    {
        var safeDelta = double.IsFinite(delta) && delta > 0 ? delta : 0.0;
        var sum = current + safeDelta;
        if (!double.IsFinite(sum) || sum > MaxStepCredits * 1000.0)
        {
            return MaxStepCredits * 1000.0;
        }

        return Math.Round(sum, 4);
    }

    public SubagentBudgetSlice CreateSubagentSlice(
        string subagentId,
        int maxSteps,
        double maxCredits = double.PositiveInfinity)
    {
        if (string.IsNullOrWhiteSpace(subagentId))
        {
            throw new ArgumentException("SubagentId is required.", nameof(subagentId));
        }

        if (maxSteps <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSteps), "Subagent maxSteps must be greater than zero.");
        }

        if (double.IsNaN(maxCredits) || maxCredits <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCredits), "Subagent maxCredits must be positive (or PositiveInfinity).");
        }

        return new SubagentBudgetSlice(this, subagentId, maxSteps, maxCredits, SoftConvergenceRatio);
    }

    public TurnUsageSummaryDto? GetSubagentUsage(string subagentId)
    {
        if (string.IsNullOrWhiteSpace(subagentId))
        {
            return null;
        }

        lock (_lock)
        {
            return _subagentBuckets.TryGetValue(subagentId, out var bucket)
                ? bucket.ToSummary()
                : null;
        }
    }

    public IReadOnlyDictionary<string, TurnUsageSummaryDto> GetAllSubagentUsages()
    {
        lock (_lock)
        {
            return _subagentBuckets.ToDictionary(
                kv => kv.Key,
                kv => kv.Value.ToSummary(),
                StringComparer.OrdinalIgnoreCase);
        }
    }

    public TurnUsageSummaryDto ToUsageSummary()
    {
        lock (_lock)
        {
            return new TurnUsageSummaryDto(
                _totalSteps,
                _promptTokens,
                _completionTokens,
                _cachedTokens,
                _totalDurationMs,
                _estimatedCredits,
                _cacheWriteTokens);
        }
    }

    public TurnBudgetSnapshot GetSnapshot()
    {
        lock (_lock)
        {
            var subs = _subagentBuckets.ToDictionary(
                kv => kv.Key,
                kv => kv.Value.ToSummary(),
                StringComparer.OrdinalIgnoreCase);

            return new TurnBudgetSnapshot(
                _totalSteps,
                _promptTokens,
                _completionTokens,
                _cachedTokens,
                _cacheWriteTokens,
                _totalDurationMs,
                _estimatedCredits,
                MaxSteps,
                MaxCredits,
                SoftConvergenceRatio,
                EvaluateSoftConvergeLocked() is not null,
                EvaluateHardExceededLocked(),
                subs);
        }
    }

    private string? EvaluateSoftConvergeLocked()
    {
        var stepRatio = (double)_totalSteps / MaxSteps;
        if (stepRatio >= SoftConvergenceRatio - 1e-9)
        {
            return "turn_step_soft_limit";
        }

        if (!double.IsInfinity(MaxCredits))
        {
            var creditRatio = _estimatedCredits / MaxCredits;
            if (creditRatio >= SoftConvergenceRatio - 1e-9)
            {
                return "turn_credit_soft_limit";
            }
        }

        return null;
    }

    private bool EvaluateHardExceededLocked()
    {
        if (_totalSteps >= MaxSteps)
        {
            return true;
        }

        if (!double.IsInfinity(MaxCredits) && _estimatedCredits >= MaxCredits - 1e-9)
        {
            return true;
        }

        return false;
    }

    private sealed class MutableUsageBucket
    {
        public int StepCount;
        public int PromptTokens;
        public int CompletionTokens;
        public int CachedTokens;
        public int CacheWriteTokens;
        public long TotalDurationMs;
        public double EstimatedCredits;

        public TurnUsageSummaryDto ToSummary()
            => new(StepCount, PromptTokens, CompletionTokens, CachedTokens, TotalDurationMs, EstimatedCredits, CacheWriteTokens);
    }
}

/// <summary>
/// Per-subagent budget view that enforces both the subagent's own cap and the shared parent turn cap.
/// </summary>
public sealed class SubagentBudgetSlice
{
    private readonly TurnBudgetTracker _parent;
    private readonly object _lock = new();

    private int _steps;
    private int _promptTokens;
    private int _completionTokens;
    private int _cachedTokens;
    private int _cacheWriteTokens;
    private long _durationMs;
    private double _estimatedCredits;

    internal SubagentBudgetSlice(
        TurnBudgetTracker parent,
        string subagentId,
        int maxSteps,
        double maxCredits,
        double softConvergenceRatio)
    {
        _parent = parent;
        SubagentId = subagentId;
        MaxSteps = maxSteps;
        MaxCredits = maxCredits;
        SoftConvergenceRatio = softConvergenceRatio;
    }

    public string SubagentId { get; }
    public int MaxSteps { get; }
    public double MaxCredits { get; }
    public double SoftConvergenceRatio { get; }

    public int Steps
    {
        get { lock (_lock) return _steps; }
    }

    public double EstimatedCredits
    {
        get { lock (_lock) return _estimatedCredits; }
    }

    public bool ShouldSoftConverge
    {
        get
        {
            if (_parent.ShouldSoftConverge)
            {
                return true;
            }

            lock (_lock)
            {
                return EvaluateLocalSoftReasonLocked() is not null;
            }
        }
    }

    public bool IsHardBudgetExceeded
    {
        get
        {
            if (_parent.IsHardBudgetExceeded)
            {
                return true;
            }

            lock (_lock)
            {
                return EvaluateLocalHardExceededLocked();
            }
        }
    }

    public BudgetStepResult RecordStep(
        int promptTokens,
        int completionTokens,
        int cachedTokens,
        double creditMultiplier = 1.0,
        int cacheWriteTokens = 0,
        long durationMs = 0,
        ModelPricingSpec? pricingOverride = null)
    {
        var parentResult = _parent.RecordStep(
            promptTokens,
            completionTokens,
            cachedTokens,
            creditMultiplier,
            cacheWriteTokens,
            durationMs,
            SubagentId,
            pricingOverride);

        var safePrompt = Math.Max(0, promptTokens);
        var safeCompletion = Math.Max(0, completionTokens);
        var safeCached = Math.Clamp(cachedTokens, 0, safePrompt);
        var safeCacheWrite = Math.Max(0, cacheWriteTokens);
        var safeDuration = Math.Max(0L, durationMs);

        lock (_lock)
        {
            _steps = TurnBudgetTracker.SaturatingAdd(_steps, 1);
            _promptTokens = TurnBudgetTracker.SaturatingAdd(_promptTokens, safePrompt);
            _completionTokens = TurnBudgetTracker.SaturatingAdd(_completionTokens, safeCompletion);
            _cachedTokens = TurnBudgetTracker.SaturatingAdd(_cachedTokens, safeCached);
            _cacheWriteTokens = TurnBudgetTracker.SaturatingAdd(_cacheWriteTokens, safeCacheWrite);
            _durationMs = TurnBudgetTracker.SaturatingAdd(_durationMs, safeDuration);
            _estimatedCredits = TurnBudgetTracker.SaturatingAddCredits(_estimatedCredits, parentResult.StepCredits);

            var localSoftReason = EvaluateLocalSoftReasonLocked();
            var localHardExceeded = EvaluateLocalHardExceededLocked();

            var softConverge = parentResult.ShouldSoftConverge || localSoftReason is not null;
            var hardExceeded = parentResult.IsHardBudgetExceeded || localHardExceeded;
            var reason = parentResult.ConvergenceReason ?? localSoftReason;

            return new BudgetStepResult(
                parentResult.StepCredits,
                _steps,
                _estimatedCredits,
                softConverge,
                hardExceeded,
                reason);
        }
    }

    public TurnUsageSummaryDto ToUsageSummary()
    {
        lock (_lock)
        {
            return new TurnUsageSummaryDto(
                _steps,
                _promptTokens,
                _completionTokens,
                _cachedTokens,
                _durationMs,
                _estimatedCredits,
                _cacheWriteTokens);
        }
    }

    private string? EvaluateLocalSoftReasonLocked()
    {
        if ((double)_steps / MaxSteps >= SoftConvergenceRatio - 1e-9)
        {
            return "subagent_step_soft_limit";
        }

        if (!double.IsInfinity(MaxCredits) && (_estimatedCredits / MaxCredits) >= SoftConvergenceRatio - 1e-9)
        {
            return "subagent_credit_soft_limit";
        }

        return null;
    }

    private bool EvaluateLocalHardExceededLocked()
    {
        if (_steps >= MaxSteps)
        {
            return true;
        }

        if (!double.IsInfinity(MaxCredits) && _estimatedCredits >= MaxCredits - 1e-9)
        {
            return true;
        }

        return false;
    }
}
