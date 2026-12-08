using System.Net;
using System.Text.Json;
using WorkFunny.AgentEvals.Core;
using WorkFunny.AgentEvals.Graders;

namespace WorkFunny.AgentEvals.Suites;

public static class Wave4EvalRegistry
{
    public static IReadOnlyList<EvalCaseDefinition> AllCases { get; } =
        DevCases.All
            .Concat(OfficeCases.All)
            .Concat(HybridCases.All)
            .Concat(SecurityCases.All)
            .ToArray();

    public static IReadOnlyList<EvalCaseDefinition> GetByCategory(EvalCategory category)
        => AllCases.Where(c => c.Category == category).ToArray();

    public static EvalReplayUsage StepUsage(int stepIndex, int basePrompt = 950, int completion = 120)
    {
        if (stepIndex <= 0)
        {
            return new EvalReplayUsage(
                PromptTokens: basePrompt,
                CompletionTokens: completion,
                CachedTokens: 0,
                CacheWriteTokens: (int)(basePrompt * 0.80));
        }

        var prompt = basePrompt + (stepIndex * 180);
        var cached = (int)(prompt * 0.82);
        return new EvalReplayUsage(
            PromptTokens: prompt,
            CompletionTokens: completion,
            CachedTokens: cached,
            CacheWriteTokens: 0);
    }

    public static ReplaySseAttempt ToolStep(
        int stepIndex,
        params (string Id, string Name, object Args)[] calls)
    {
        var toolCalls = calls
            .Select((c, idx) => new EvalReplayToolCall(
                Id: c.Id,
                Name: c.Name,
                ArgumentsJson: JsonSerializer.Serialize(c.Args),
                Index: idx))
            .ToArray();

        return new ReplaySseAttempt(
            Kind: ReplayResponseKind.SseTurn,
            ToolCalls: toolCalls,
            FinishReason: "tool_calls",
            Usage: StepUsage(stepIndex));
    }

    public static ReplaySseAttempt FinalStep(
        int stepIndex,
        string text,
        Action<CapturedHttpRequest>? assertRequest = null)
        => new(
            Kind: ReplayResponseKind.SseTurn,
            TextDeltas: [text],
            FinishReason: "stop",
            Usage: StepUsage(stepIndex),
            AssertRequest: assertRequest);

    public static ReplaySseAttempt HttpErrorStep(
        HttpStatusCode statusCode,
        string errorCode,
        string errorMessage,
        int? retryAfterSeconds = null,
        Action<CapturedHttpRequest>? assertRequest = null)
        => new(
            Kind: ReplayResponseKind.HttpError,
            StatusCode: statusCode,
            ErrorCode: errorCode,
            ErrorMessage: errorMessage,
            RetryAfterSeconds: retryAfterSeconds,
            AssertRequest: assertRequest);

    public static IReadOnlyList<ITranscriptGrader> StandardTranscriptGraders(
        int maxSteps,
        IReadOnlyList<string>? requiredSucceededTools = null,
        IReadOnlyList<string>? requiredAttemptedTools = null,
        IReadOnlyList<string>? forbiddenSucceededTools = null,
        int? maxToolCalls = null,
        bool checkMultiStepCache = false)
    {
        var list = new List<ITranscriptGrader>
        {
            new MaxStepsTranscriptGrader(maxSteps),
            new ZeroDoomLoopTranscriptGrader()
        };

        if (requiredSucceededTools is { Count: > 0 } ||
            requiredAttemptedTools is { Count: > 0 } ||
            forbiddenSucceededTools is { Count: > 0 } ||
            maxToolCalls.HasValue)
        {
            list.Add(new ToolInvocationTranscriptGrader(
                requiredSucceededTools: requiredSucceededTools,
                requiredAttemptedTools: requiredAttemptedTools,
                forbiddenSucceededTools: forbiddenSucceededTools,
                maxToolCalls: maxToolCalls));
        }

        if (checkMultiStepCache)
        {
            list.Add(new PromptCacheHitRateTranscriptGrader(minHitRate: 0.50, minStepsToEnforce: 4));
        }

        return list;
    }

    public static string FindRepoRoot()
    {
        foreach (var anchor in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var current = new DirectoryInfo(anchor);
            for (var depth = 0; depth < 10 && current is not null; depth++, current = current.Parent)
            {
                if (File.Exists(Path.Combine(current.FullName, "desktop", "WorkFunny.Desktop.sln")))
                {
                    return current.FullName;
                }
            }
        }

        throw new DirectoryNotFoundException("Could not locate WorkFunny repository root.");
    }
}
