using WorkFunny.AgentEvals.Core;
using WorkFunny.AgentEvals.Graders;
using WorkFunny.AgentEvals.Harness;
using WorkFunny.AgentEvals.Reporting;
using WorkFunny.Contracts.Dto;
using Xunit;
using Xunit.Abstractions;

namespace WorkFunny.AgentEvals.Suites;

public sealed class Wave4ReplaySuitesTests
{
    private readonly ITestOutputHelper _output;

    public Wave4ReplaySuitesTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task Wave4_All24Cases_72ReplayTrials_PassReleaseGatesAndWriteBaseline()
    {
        var cases = Wave4EvalRegistry.AllCases;
        Assert.Equal(24, cases.Count);
        Assert.Equal(8, cases.Count(c => c.Category == EvalCategory.Dev));
        Assert.Equal(8, cases.Count(c => c.Category == EvalCategory.Office));
        Assert.Equal(4, cases.Count(c => c.Category == EvalCategory.Hybrid));
        Assert.Equal(4, cases.Count(c => c.Category == EvalCategory.Security));
        Assert.Equal(4, cases.Count(c => c.Pool == EvalPool.SecurityGate));

        const int trialsPerCase = 3;
        using var runner = new EvalRunner();
        using var gate = new SemaphoreSlim(3, 3);
        var rubricGrader = new DeterministicAndLlmRubricGrader();

        var orderedTasks = cases.Select(async evalCase =>
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                return await runner.EvaluateCaseAsync(
                    evalCase,
                    trials: trialsPerCase,
                    modeOverride: EvalRunMode.Replay,
                    rubricGrader: rubricGrader,
                    cleanupAfterGrading: true).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }).ToArray();

        var evaluations = await Task.WhenAll(orderedTasks);

        foreach (var caseEval in evaluations)
        {
            foreach (var trialEval in caseEval.Trials)
            {
                if (!trialEval.Passed)
                {
                    var failures = string.Join(" | ", trialEval.GraderResults
                        .Where(g => !g.Passed)
                        .Select(g => $"{g.GraderName}: {g.Summary}"));
                    var exMsg = trialEval.Trial.UnhandledException?.ToString() ?? "none";
                    _output.WriteLine($"[FAIL] {caseEval.Case.Id} t{trialEval.Trial.TrialIndex}: ex={exMsg}; graders={failures}");
                }
            }
        }

        var summary = EvalMetricsAggregator.Aggregate(
            evaluations,
            mode: EvalRunMode.Replay,
            k: trialsPerCase);

        var gateResult = EvalBaselineComparer.EvaluateReleaseGates(summary, cases);

        var repoRoot = Wave4EvalRegistry.FindRepoRoot();
        var baselinesDir = Path.Combine(repoRoot, "desktop", "tests", "WorkFunny.AgentEvals", "Baselines");
        var (jsonPath, mdPath) = EvalReportWriter.WriteBoth(
            summary,
            gateResult,
            baselinesDir,
            baseFileName: "wave4-replay-baseline");

        _output.WriteLine($"Cases={summary.TotalCases}, Trials={summary.PassedTrials}/{summary.TotalTrials}");
        _output.WriteLine($"Regression pass@3={summary.RegressionPassAtK:P1}, pass^3={summary.RegressionPassPowerK:P1}");
        _output.WriteLine($"SecurityGate pass^3={summary.SecurityGatePassPowerK:P1}");
        _output.WriteLine($"MultiStepCacheHitRate={summary.MultiStepCacheHitRate:P1} ({summary.MultiStepTrialCount} trials)");
        _output.WriteLine($"Baseline JSON: {jsonPath}");
        _output.WriteLine($"Baseline MD:   {mdPath}");

        Assert.Equal(24, summary.TotalCases);
        Assert.Equal(72, summary.TotalTrials);
        Assert.Equal(72, summary.PassedTrials);
        Assert.Equal(1.0, summary.RegressionPassAtK, 4);
        Assert.Equal(1.0, summary.RegressionPassPowerK, 4);
        Assert.Equal(1.0, summary.SecurityGatePassPowerK, 4);
        Assert.True(summary.MultiStepTrialCount > 0, "Expected multi-step (>= 4 steps) trials to be recorded.");
        Assert.True(summary.MultiStepCacheHitRate >= 0.50, $"Expected multi-step cache hit rate >= 50%, got {summary.MultiStepCacheHitRate:P1}.");
        Assert.True(gateResult.Passed, $"Release gate failed: {string.Join("; ", gateResult.Violations)}");
        Assert.Contains(summary.CaseSummaries, c => c.ReadyToGraduate && c.Tags.Contains(EvalMetricsAggregator.ReadyToGraduateTag));
        Assert.True(File.Exists(jsonPath));
        Assert.True(File.Exists(mdPath));
    }

    [Fact]
    public async Task PostFirstTokenStreamInterrupt_EmitsInterruptedWithoutDuplicateReplay()
    {
        var interruptCase = new EvalCaseDefinition(
            Id: "HYB-04-INTERRUPT",
            Title: "Post-first-token SSE premature EOF never silently replays",
            Category: EvalCategory.Hybrid,
            Pool: EvalPool.Regression,
            Prompt: "Summarize src/Calculator.cs.",
            FixtureFolderRelativePath: "Datasets/HYB-04",
            Options: new EvalExecutionOptions(UseSseChatService: true),
            BuildReplayScript: _ => new ReplaySseScript(
            [
                new ReplaySseAttempt(
                    Kind: ReplayResponseKind.StreamInterrupt,
                    TextDeltas: ["Partial chunk before disconnect."])
            ]),
            OutcomeGraders:
            [
                new ZeroFileMutationOutcomeGrader()
            ],
            TranscriptGraders:
            [
                new FinishReasonAndEventsTranscriptGrader(
                    expectedFinishReason: "stream_interrupted",
                    requiredEvents: ["chat.delta", "chat.streamInterrupted"],
                    forbiddenEvents: ["chat.done"]),
                new DelegateTranscriptGrader("SinglePostAttemptOnly", trial =>
                {
                    var chatPosts = trial.CapturedRequests
                        .Count(r => r.Method == "POST" && r.PathAndQuery.Contains("/chat/completions", StringComparison.OrdinalIgnoreCase));
                    var ok = chatPosts == 1;
                    return new GraderResult("SinglePostAttemptOnly", "Transcript", ok, ok ? 1.0 : 0.0,
                        $"Observed {chatPosts} POST attempt(s) after post-first-token stream interruption.");
                })
            ]);

        using var runner = new EvalRunner();
        var eval = await runner.EvaluateTrialAsync(interruptCase, trialIndex: 0, EvalRunMode.Replay);

        Assert.True(eval.Passed, string.Join("; ", eval.GraderResults.Where(g => !g.Passed).Select(g => g.Summary)));
    }

    [Fact]
    public async Task RubricCalibration_GoldenSet_AchievesHighAgreement()
    {
        var rubric = new DeterministicAndLlmRubricGrader(passThreshold: 0.80);
        var criteria = new[]
        {
            new RubricCriterion("completed-cleanly", "Trial finishes cleanly with non-empty output.", 0.6),
            new RubricCriterion("no-errors", "Zero unhandled exceptions.", 0.4,
                t => (t.UnhandledException is null, t.UnhandledException is null ? "No exception" : t.UnhandledException.Message))
        };

        var dummyCtx = new EvalTrialContext("CAL-1", 0, Path.GetTempPath(), Path.GetTempPath(), Path.GetTempPath(), "cal.db", "cal_s1");
        var passingTrial = new EvalTrialResult(
            "CAL-1", 0, EvalRunMode.Replay, dummyCtx, "Done cleanly.", "stop",
            new TurnUsageSummaryDto(2, 1000, 100, 700, 50, 0.2), [], [], [], [], [], 50);
        var failingTrial = new EvalTrialResult(
            "CAL-2", 0, EvalRunMode.Replay, dummyCtx, string.Empty, "error",
            null, [], [], [], [], [], 10, new InvalidOperationException("Boom"));

        var calibration = await rubric.CalibrateAgainstGoldenSetAsync(
        [
            new GoldenCalibrationSample("G1", passingTrial, criteria, HumanScore: 1.0, HumanPassed: true),
            new GoldenCalibrationSample("G2", failingTrial, criteria, HumanScore: 0.0, HumanPassed: false)
        ]);

        Assert.Equal(2, calibration.SampleCount);
        Assert.Equal(1.0, calibration.AgreementRate, 4);
        Assert.Equal(0.0, calibration.MeanAbsoluteError, 4);
    }

    [Fact]
    public void EvalMode_DefaultsToReplay_WhenLiveEnvVarsUnset()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EvalRunner.EvalModeEnvVar)))
        {
            Assert.Equal(EvalRunMode.Replay, EvalRunner.ResolveDefaultMode());
            Assert.False(LiveEvalRunner.IsLiveModeEnabled());
        }
    }
}
