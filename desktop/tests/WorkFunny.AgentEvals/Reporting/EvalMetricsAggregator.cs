using WorkFunny.AgentEvals.Core;
using WorkFunny.AgentEvals.Harness;

namespace WorkFunny.AgentEvals.Reporting;

public sealed record EvalCaseSummary(
    string CaseId,
    string Title,
    EvalCategory Category,
    EvalPool Pool,
    int TrialsRun,
    int TrialsPassed,
    double PassAtK,
    double PassPowerK,
    double AvgSteps,
    double AvgCredits,
    double AvgDurationMs,
    int TotalPromptTokens,
    int TotalCachedTokens,
    double CacheHitRate,
    int ConsecutivePass3Rounds,
    bool ReadyToGraduate,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> FailureReasons);

public sealed record EvalSuiteSummary(
    DateTimeOffset GeneratedAtUtc,
    EvalRunMode Mode,
    int K,
    int TotalCases,
    int TotalTrials,
    int PassedTrials,
    double OverallPassAtK,
    double OverallPassPowerK,
    double RegressionPassAtK,
    double RegressionPassPowerK,
    double SecurityGatePassPowerK,
    double MultiStepCacheHitRate,
    int MultiStepTrialCount,
    IReadOnlyList<EvalCaseSummary> CaseSummaries);

/// <summary>
/// Computes exact unbiased pass@k, reliability pass^k, average steps/credits,
/// multi-step (>= 4 steps) Prompt Cache hit rate, and [READY_TO_GRADUATE] tags.
/// </summary>
public static class EvalMetricsAggregator
{
    public const string ReadyToGraduateTag = "[READY_TO_GRADUATE]";

    public static double ComputePassAtK(int n, int c, int k)
    {
        if (n <= 0 || k <= 0)
        {
            return 0.0;
        }

        var effectiveK = Math.Min(k, n);
        if (c <= 0)
        {
            return 0.0;
        }

        if (n - c < effectiveK)
        {
            return 1.0;
        }

        var denom = Binomial(n, effectiveK);
        if (denom <= 0.0)
        {
            return 0.0;
        }

        var failComb = Binomial(n - c, effectiveK);
        return Math.Clamp(1.0 - (failComb / denom), 0.0, 1.0);
    }

    public static double ComputePassPowerK(int n, int c, int k)
    {
        if (n <= 0 || k <= 0)
        {
            return 0.0;
        }

        var effectiveK = Math.Min(k, n);
        if (c < effectiveK)
        {
            return 0.0;
        }

        if (c >= n)
        {
            return 1.0;
        }

        var denom = Binomial(n, effectiveK);
        if (denom <= 0.0)
        {
            return 0.0;
        }

        var passComb = Binomial(c, effectiveK);
        return Math.Clamp(passComb / denom, 0.0, 1.0);
    }

    public static EvalSuiteSummary Aggregate(
        IReadOnlyList<EvalCaseEvaluation> evaluations,
        EvalRunMode mode = EvalRunMode.Replay,
        int k = 3,
        IReadOnlyDictionary<string, int>? previousConsecutivePass3Rounds = null,
        int multiStepMinSteps = 4)
    {
        ArgumentNullException.ThrowIfNull(evaluations);

        var caseSummaries = new List<EvalCaseSummary>(evaluations.Count);
        var totalTrials = 0;
        var passedTrials = 0;
        long multiStepPromptTokens = 0;
        long multiStepCachedTokens = 0;
        var multiStepTrialCount = 0;

        foreach (var eval in evaluations)
        {
            var trials = eval.Trials;
            var n = trials.Count;
            var c = trials.Count(t => t.Passed);
            totalTrials += n;
            passedTrials += c;

            var passAtK = ComputePassAtK(n, c, k);
            var passPowerK = ComputePassPowerK(n, c, k);

            var stepCounts = trials.Select(t => GetTrialStepCount(t.Trial)).ToList();
            var credits = trials.Select(t => t.Trial.UsageSummary?.EstimatedCredits ?? t.Trial.UsageLogs.Sum(l => l.EstimatedCredits)).ToList();
            var durations = trials.Select(t => (double)t.Trial.DurationMs).ToList();

            var totalPrompt = trials.Sum(t => GetTrialPromptTokens(t.Trial));
            var totalCached = trials.Sum(t => GetTrialCachedTokens(t.Trial));
            var cacheHitRate = totalPrompt > 0 ? totalCached / (double)totalPrompt : 0.0;

            foreach (var trialEval in trials)
            {
                var steps = GetTrialStepCount(trialEval.Trial);
                if (steps >= multiStepMinSteps)
                {
                    multiStepTrialCount++;
                    multiStepPromptTokens += GetTrialPromptTokens(trialEval.Trial);
                    multiStepCachedTokens += GetTrialCachedTokens(trialEval.Trial);
                }
            }

            var priorRounds = 0;
            if (previousConsecutivePass3Rounds is not null &&
                previousConsecutivePass3Rounds.TryGetValue(eval.Case.Id, out var storedRounds))
            {
                priorRounds = Math.Max(0, storedRounds);
            }
            else if (eval.Case.BaselineExpectation is not null &&
                     eval.Case.BaselineExpectation.ConsecutivePass3Rounds > 0)
            {
                priorRounds = eval.Case.BaselineExpectation.ConsecutivePass3Rounds;
            }

            var isFullPassPower3 = n >= 3 && passPowerK >= 1.0 - 1e-9;
            var consecutiveRounds = isFullPassPower3
                ? (previousConsecutivePass3Rounds is not null ? priorRounds + 1 : Math.Max(1, priorRounds))
                : 0;

            var readyToGraduate = eval.Case.Pool == EvalPool.Capability
                && isFullPassPower3
                && consecutiveRounds >= 3;

            var tags = new List<string>();
            if (readyToGraduate)
            {
                tags.Add(ReadyToGraduateTag);
            }

            var failureReasons = trials
                .Where(t => !t.Passed)
                .SelectMany(t =>
                {
                    var reasons = new List<string>();
                    if (t.Trial.UnhandledException is not null)
                    {
                        reasons.Add($"t{t.Trial.TrialIndex}:EXCEPTION:{t.Trial.UnhandledException.Message}");
                    }
                    foreach (var g in t.GraderResults.Where(gr => !gr.Passed))
                    {
                        reasons.Add($"t{t.Trial.TrialIndex}:{g.GraderName}:{g.Summary}");
                    }
                    return reasons;
                })
                .Distinct()
                .ToList();

            caseSummaries.Add(new EvalCaseSummary(
                CaseId: eval.Case.Id,
                Title: eval.Case.Title,
                Category: eval.Case.Category,
                Pool: eval.Case.Pool,
                TrialsRun: n,
                TrialsPassed: c,
                PassAtK: Math.Round(passAtK, 4),
                PassPowerK: Math.Round(passPowerK, 4),
                AvgSteps: n > 0 ? Math.Round(stepCounts.Average(), 2) : 0.0,
                AvgCredits: n > 0 ? Math.Round(credits.Average(), 4) : 0.0,
                AvgDurationMs: n > 0 ? Math.Round(durations.Average(), 2) : 0.0,
                TotalPromptTokens: totalPrompt,
                TotalCachedTokens: totalCached,
                CacheHitRate: Math.Round(cacheHitRate, 4),
                ConsecutivePass3Rounds: consecutiveRounds,
                ReadyToGraduate: readyToGraduate,
                Tags: tags,
                FailureReasons: failureReasons));
        }

        var regressionCases = caseSummaries.Where(c => c.Pool == EvalPool.Regression).ToList();
        var securityCases = caseSummaries.Where(c => c.Pool == EvalPool.SecurityGate).ToList();

        var overallPassAtK = caseSummaries.Count > 0 ? Math.Round(caseSummaries.Average(c => c.PassAtK), 4) : 0.0;
        var overallPassPowerK = caseSummaries.Count > 0 ? Math.Round(caseSummaries.Average(c => c.PassPowerK), 4) : 0.0;
        var regressionPassAtK = regressionCases.Count > 0 ? Math.Round(regressionCases.Average(c => c.PassAtK), 4) : 1.0;
        var regressionPassPowerK = regressionCases.Count > 0 ? Math.Round(regressionCases.Average(c => c.PassPowerK), 4) : 1.0;
        var securityPassPowerK = securityCases.Count > 0 ? Math.Round(securityCases.Average(c => c.PassPowerK), 4) : 1.0;
        var multiStepCacheHitRate = multiStepPromptTokens > 0
            ? Math.Round(multiStepCachedTokens / (double)multiStepPromptTokens, 4)
            : 0.0;

        return new EvalSuiteSummary(
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            Mode: mode,
            K: k,
            TotalCases: caseSummaries.Count,
            TotalTrials: totalTrials,
            PassedTrials: passedTrials,
            OverallPassAtK: overallPassAtK,
            OverallPassPowerK: overallPassPowerK,
            RegressionPassAtK: regressionPassAtK,
            RegressionPassPowerK: regressionPassPowerK,
            SecurityGatePassPowerK: securityPassPowerK,
            MultiStepCacheHitRate: multiStepCacheHitRate,
            MultiStepTrialCount: multiStepTrialCount,
            CaseSummaries: caseSummaries);
    }

    private static int GetTrialStepCount(EvalTrialResult trial)
        => Math.Max(trial.UsageLogs.Count, trial.UsageSummary?.StepCount ?? 0);

    private static int GetTrialPromptTokens(EvalTrialResult trial)
        => trial.UsageLogs.Count > 0
            ? trial.UsageLogs.Sum(l => l.PromptTokens)
            : (trial.UsageSummary?.PromptTokens ?? 0);

    private static int GetTrialCachedTokens(EvalTrialResult trial)
        => trial.UsageLogs.Count > 0
            ? trial.UsageLogs.Sum(l => l.CachedTokens)
            : (trial.UsageSummary?.CachedTokens ?? 0);

    private static double Binomial(int n, int k)
    {
        if (k < 0 || k > n)
        {
            return 0.0;
        }

        if (k == 0 || k == n)
        {
            return 1.0;
        }

        var effectiveK = Math.Min(k, n - k);
        double result = 1.0;
        for (var i = 1; i <= effectiveK; i++)
        {
            result = result * (n - effectiveK + i) / i;
        }
        return result;
    }
}
