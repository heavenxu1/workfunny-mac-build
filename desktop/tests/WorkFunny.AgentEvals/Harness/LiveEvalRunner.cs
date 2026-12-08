using WorkFunny.AgentEvals.Core;
using WorkFunny.AgentEvals.Graders;
using WorkFunny.AgentEvals.Reporting;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Cloud;

namespace WorkFunny.AgentEvals.Harness;

/// <summary>
/// Executes the shared EvalCaseDefinition suite in Live LLM mode (k=3 independent trials per case)
/// when triggered programmatically or via WORKFUNNY_EVAL_MODE=live + WORKFUNNY_EVAL_API_BASE + WORKFUNNY_EVAL_TOKEN.
/// Runs unconditionally via a direct programmatic entry without conditional test-attribute skipping.
/// </summary>
public sealed class LiveEvalRunner
{
    public const string JudgeModelEnvVar = "WORKFUNNY_EVAL_JUDGE_MODEL";

    public static bool IsLiveModeEnabled()
        => EvalRunner.ResolveDefaultMode() == EvalRunMode.Live;

    public static bool HasLiveCredentials()
        => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EvalRunner.EvalApiBaseEnvVar))
        && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EvalRunner.EvalTokenEnvVar));

    public async Task<EvalSuiteSummary> RunSuiteAsync(
        IReadOnlyList<EvalCaseDefinition> cases,
        int trialsPerCase = 3,
        string? reportOutputDir = null,
        string reportBaseName = "wave4-live-baseline",
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cases);
        if (!HasLiveCredentials())
        {
            throw new InvalidOperationException(
                $"LiveEvalRunner requires {EvalRunner.EvalApiBaseEnvVar} and {EvalRunner.EvalTokenEnvVar}.");
        }

        ILlmRubricGrader rubricGrader = CreateLiveJudgeGraderFromEnvironment();
        using var runner = new EvalRunner();
        var evaluations = await runner.EvaluateSuiteAsync(
            cases,
            trials: trialsPerCase,
            modeOverride: EvalRunMode.Live,
            rubricGrader: rubricGrader,
            cleanupAfterGrading: true,
            ct: ct).ConfigureAwait(false);

        var summary = EvalMetricsAggregator.Aggregate(
            evaluations,
            EvalRunMode.Live,
            k: trialsPerCase);

        if (!string.IsNullOrWhiteSpace(reportOutputDir))
        {
            var gate = EvalBaselineComparer.EvaluateReleaseGates(summary, cases);
            EvalReportWriter.WriteBoth(summary, gate, reportOutputDir, reportBaseName);
        }

        return summary;
    }

    private static ILlmRubricGrader CreateLiveJudgeGraderFromEnvironment()
    {
        var apiBase = Environment.GetEnvironmentVariable(EvalRunner.EvalApiBaseEnvVar);
        var token = Environment.GetEnvironmentVariable(EvalRunner.EvalTokenEnvVar);
        var judgeModel = Environment.GetEnvironmentVariable(JudgeModelEnvVar)
            ?? Environment.GetEnvironmentVariable(EvalRunner.EvalModelEnvVar)
            ?? "deepseek-chat";

        if (string.IsNullOrWhiteSpace(apiBase) || string.IsNullOrWhiteSpace(token))
        {
            return new DeterministicAndLlmRubricGrader();
        }

        var storeDir = Path.Combine(Path.GetTempPath(), "wf_evals", $"judge_{Guid.NewGuid():N}");
        Directory.CreateDirectory(storeDir);
        var store = new DpapiTokenStore(storeDir);
        store.SaveSessionAsync(new AuthSessionDto(
            token.Trim(),
            new AuthUserDto("eval-judge", "judge@workfunny.local", "Eval Judge", "member", "eval-org"))).GetAwaiter().GetResult();
        store.SaveSettingsAsync(new AppSettings(ApiBaseUrl: apiBase.Trim().TrimEnd('/'))).GetAwaiter().GetResult();

        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        var cloudApi = new CloudApiClient(http, store);
        return new DeterministicAndLlmRubricGrader(liveJudgeClient: cloudApi, judgeModelId: judgeModel);
    }
}
