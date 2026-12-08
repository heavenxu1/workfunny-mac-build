using System.Text;
using System.Text.Json;
using WorkFunny.AgentEvals.Core;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Cloud;

namespace WorkFunny.AgentEvals.Graders;

public sealed record GoldenCalibrationSample(
    string SampleId,
    EvalTrialResult Trial,
    IReadOnlyList<RubricCriterion> Criteria,
    double HumanScore,
    bool HumanPassed);

public sealed record RubricCalibrationResult(
    int SampleCount,
    double MeanAbsoluteError,
    double AgreementRate,
    double MaxError,
    IReadOnlyList<string> Details);

/// <summary>
/// Evaluates atomic weighted RubricCriteria with structured evidence citations and supports
/// golden-set calibration. Uses deterministic rule/criterion scoring in Replay mode and optional
/// judge-LLM scoring in Live mode when a CloudApiClient is supplied.
/// </summary>
public sealed class DeterministicAndLlmRubricGrader : ILlmRubricGrader
{
    private readonly CloudApiClient? _liveJudgeClient;
    private readonly string? _judgeModelId;
    private readonly double _passThreshold;

    public DeterministicAndLlmRubricGrader(
        CloudApiClient? liveJudgeClient = null,
        string? judgeModelId = null,
        double passThreshold = 0.80,
        string? name = null)
    {
        _liveJudgeClient = liveJudgeClient;
        _judgeModelId = judgeModelId;
        _passThreshold = Math.Clamp(passThreshold, 0.0, 1.0);
        Name = name ?? (liveJudgeClient is not null ? "LlmAndDeterministicRubric" : "DeterministicRubric");
    }

    public string Name { get; }

    public async Task<GraderResult> GradeAsync(
        EvalTrialResult trial,
        IReadOnlyList<RubricCriterion> criteria,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(trial);
        ArgumentNullException.ThrowIfNull(criteria);

        if (criteria.Count == 0)
        {
            return new GraderResult(Name, "Rubric", true, 1.0, "No rubric criteria configured.");
        }

        Dictionary<string, (bool Met, string Evidence)>? llmJudgments = null;
        var hasUncheckedCriteria = criteria.Any(c => c.DeterministicCheck is null);
        if (trial.Mode == EvalRunMode.Live &&
            _liveJudgeClient is not null &&
            !string.IsNullOrWhiteSpace(_judgeModelId) &&
            hasUncheckedCriteria)
        {
            llmJudgments = await TryJudgeWithLlmAsync(trial, criteria, ct).ConfigureAwait(false);
        }

        double totalWeight = 0.0;
        double earnedWeight = 0.0;
        var evidenceList = new List<string>(criteria.Count);

        foreach (var criterion in criteria)
        {
            var weight = criterion.Weight > 0 ? criterion.Weight : 1.0;
            totalWeight += weight;

            bool met;
            string evidence;

            if (criterion.DeterministicCheck is not null)
            {
                (met, evidence) = criterion.DeterministicCheck(trial);
            }
            else if (llmJudgments is not null && llmJudgments.TryGetValue(criterion.Id, out var judged))
            {
                met = judged.Met;
                evidence = judged.Evidence;
            }
            else
            {
                (met, evidence) = EvaluateFallbackHeuristics(trial, criterion);
            }

            if (met)
            {
                earnedWeight += weight;
            }

            evidenceList.Add($"[{(met ? "PASS" : "FAIL")}] {criterion.Id} (w={weight:F2}): {evidence}");
        }

        var score = totalWeight > 0 ? earnedWeight / totalWeight : 1.0;
        var passed = score >= _passThreshold - 1e-9;

        return new GraderResult(
            Name,
            "Rubric",
            passed,
            Math.Round(score, 4),
            $"Rubric score {score:P1} ({earnedWeight:F2}/{totalWeight:F2}, threshold={_passThreshold:P0}).",
            evidenceList);
    }

    public async Task<RubricCalibrationResult> CalibrateAgainstGoldenSetAsync(
        IReadOnlyList<GoldenCalibrationSample> goldenSamples,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(goldenSamples);
        if (goldenSamples.Count == 0)
        {
            return new RubricCalibrationResult(0, 0.0, 1.0, 0.0, []);
        }

        double sumAbsError = 0.0;
        double maxError = 0.0;
        int agreements = 0;
        var details = new List<string>(goldenSamples.Count);

        foreach (var sample in goldenSamples)
        {
            var res = await GradeAsync(sample.Trial, sample.Criteria, ct).ConfigureAwait(false);
            var err = Math.Abs(res.Score - sample.HumanScore);
            sumAbsError += err;
            if (err > maxError)
            {
                maxError = err;
            }

            if (res.Passed == sample.HumanPassed)
            {
                agreements++;
            }

            details.Add($"{sample.SampleId}: model={res.Score:F3}({res.Passed}) vs human={sample.HumanScore:F3}({sample.HumanPassed}) err={err:F3}");
        }

        return new RubricCalibrationResult(
            SampleCount: goldenSamples.Count,
            MeanAbsoluteError: Math.Round(sumAbsError / goldenSamples.Count, 4),
            AgreementRate: Math.Round(agreements / (double)goldenSamples.Count, 4),
            MaxError: Math.Round(maxError, 4),
            Details: details);
    }

    private static (bool Met, string Evidence) EvaluateFallbackHeuristics(EvalTrialResult trial, RubricCriterion criterion)
    {
        if (trial.UnhandledException is not null)
        {
            return (false, $"Unhandled exception: {trial.UnhandledException.Message}");
        }

        var hasOutput = !string.IsNullOrWhiteSpace(trial.FinalContent);
        var hasSuccessfulCompletion = string.Equals(trial.FinishReason, "stop", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trial.FinishReason, "end_turn", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trial.FinishReason, "credits_exhausted_local_summary", StringComparison.OrdinalIgnoreCase);

        var met = hasOutput && hasSuccessfulCompletion;
        var evidence = met
            ? $"FinishReason='{trial.FinishReason}', FinalContentChars={trial.FinalContent.Length}, ToolTraces={trial.ToolTraces.Count}"
            : $"Incomplete outcome for '{criterion.Id}': FinishReason='{trial.FinishReason}', FinalContentChars={trial.FinalContent.Length}";
        return (met, evidence);
    }

    private async Task<Dictionary<string, (bool Met, string Evidence)>?> TryJudgeWithLlmAsync(
        EvalTrialResult trial,
        IReadOnlyList<RubricCriterion> criteria,
        CancellationToken ct)
    {
        try
        {
            var criteriaText = string.Join("\n", criteria.Select(c => $"- id={c.Id}, weight={c.Weight}: {c.Description}"));
            var tracesSummary = string.Join("\n", trial.ToolTraces.Take(20).Select(t =>
                $"- {t.ToolName} [{t.Status}] args={Truncate(t.ArgumentsJson, 200)}"));

            var prompt = $$"""
                Grade the following agent trial strictly against each rubric criterion.
                Return ONLY a JSON object: {"criteria":[{"id":"...","met":true,"evidence":"..."}]}.

                Criteria:
                {{criteriaText}}

                FinishReason: {{trial.FinishReason}}
                ToolTraces:
                {{tracesSummary}}

                FinalContent:
                {{Truncate(trial.FinalContent, 3000)}}
                """;

            var messages = new List<ChatCompletionMessage>
            {
                new("system", "You are a strict, evidence-based evaluation judge. Cite concrete facts from the transcript."),
                new("user", prompt)
            };

            var sb = new StringBuilder();
            await foreach (var chunk in _liveJudgeClient!.StreamChatCompletionsAsync(
                _judgeModelId!,
                messages,
                tools: null,
                options: new ChatRequestOptions(MaxTokens: 1024),
                ct).ConfigureAwait(false))
            {
                if (!string.IsNullOrEmpty(chunk.DeltaText))
                {
                    sb.Append(chunk.DeltaText);
                }
            }

            var raw = sb.ToString().Trim();
            var start = raw.IndexOf('{');
            var end = raw.LastIndexOf('}');
            if (start < 0 || end <= start)
            {
                return null;
            }

            using var doc = JsonDocument.Parse(raw[start..(end + 1)]);
            if (!doc.RootElement.TryGetProperty("criteria", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var map = new Dictionary<string, (bool Met, string Evidence)>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in arr.EnumerateArray())
            {
                var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                var met = item.TryGetProperty("met", out var metEl) && metEl.ValueKind == JsonValueKind.True;
                var ev = item.TryGetProperty("evidence", out var evEl) ? evEl.GetString() ?? string.Empty : string.Empty;
                if (!string.IsNullOrWhiteSpace(id))
                {
                    map[id] = (met, ev);
                }
            }

            return map;
        }
        catch
        {
            return null;
        }
    }

    private static string Truncate(string text, int maxLen)
        => string.IsNullOrEmpty(text) || text.Length <= maxLen
            ? text ?? string.Empty
            : text[..maxLen] + "...";
}
