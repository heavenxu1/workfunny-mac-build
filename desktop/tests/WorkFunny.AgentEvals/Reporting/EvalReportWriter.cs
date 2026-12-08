using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WorkFunny.AgentEvals.Reporting;

public sealed record EvalBaselineReportDocument(
    EvalSuiteSummary Summary,
    EvalGateComparisonResult GateComparison);

/// <summary>
/// Serializes evaluation suite summaries and release gate verdicts to JSON and Markdown
/// (e.g. wave4-replay-baseline.json and wave4-replay-baseline.md).
/// </summary>
public static class EvalReportWriter
{
    public static readonly JsonSerializerOptions ReportJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static void WriteJsonReport(
        EvalSuiteSummary summary,
        EvalGateComparisonResult gate,
        string outputPath)
    {
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        var dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var doc = new EvalBaselineReportDocument(summary, gate);
        var json = JsonSerializer.Serialize(doc, ReportJsonOptions);
        File.WriteAllText(outputPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    public static EvalBaselineReportDocument? TryLoadJsonReport(string inputPath)
    {
        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
        {
            return null;
        }

        var json = File.ReadAllText(inputPath, Encoding.UTF8);
        return JsonSerializer.Deserialize<EvalBaselineReportDocument>(json, ReportJsonOptions);
    }

    public static void WriteMarkdownReport(
        EvalSuiteSummary summary,
        EvalGateComparisonResult gate,
        string outputPath)
    {
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        var dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var sb = new StringBuilder();
        sb.AppendLine($"# WorkFunny.AgentEvals Baseline Report ({summary.Mode})");
        sb.AppendLine();
        sb.AppendLine($"- **Generated (UTC)**: `{summary.GeneratedAtUtc:O}`");
        sb.AppendLine($"- **Mode**: `{summary.Mode}` (`k = {summary.K}`)");
        sb.AppendLine($"- **Total Cases**: `{summary.TotalCases}` | **Total Trials**: `{summary.TotalTrials}` | **Passed Trials**: `{summary.PassedTrials}`");
        sb.AppendLine($"- **Regression Pool**: `pass@{summary.K} = {summary.RegressionPassAtK:P1}`, `pass^{summary.K} = {summary.RegressionPassPowerK:P1}`");
        sb.AppendLine($"- **Security Gate (`SEC-01..04`)**: `pass^{summary.K} = {summary.SecurityGatePassPowerK:P1}`");
        sb.AppendLine($"- **Multi-Step (>= 4 steps) Prompt Cache Hit Rate**: `{summary.MultiStepCacheHitRate:P1}` (`{summary.MultiStepTrialCount}` multi-step trials)");
        sb.AppendLine($"- **Release Gate Verdict**: **{(gate.Passed ? "PASS" : "FAIL")}**");
        sb.AppendLine();

        if (gate.Violations.Count > 0)
        {
            sb.AppendLine("## Gate Violations");
            foreach (var v in gate.Violations)
            {
                sb.AppendLine($"- ❌ {v}");
            }
            sb.AppendLine();
        }

        if (gate.Warnings.Count > 0)
        {
            sb.AppendLine("## Capability Graduation & Notices");
            foreach (var w in gate.Warnings)
            {
                sb.AppendLine($"- ℹ️ {w}");
            }
            sb.AppendLine();
        }

        sb.AppendLine("## Per-Case Breakdown");
        sb.AppendLine();
        sb.AppendLine($"| Case ID | Category | Pool | Trials | pass@{summary.K} | pass^{summary.K} | Avg Steps | Avg Credits | Cache Hit | Tags | Status |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|");

        foreach (var c in summary.CaseSummaries)
        {
            var tags = c.Tags.Count > 0 ? string.Join(" ", c.Tags) : "-";
            var status = c.TrialsPassed == c.TrialsRun ? "PASS" : "FAIL";
            sb.AppendLine(
                $"| `{c.CaseId}` | {c.Category} | {c.Pool} | {c.TrialsPassed}/{c.TrialsRun} | {c.PassAtK:P0} | {c.PassPowerK:P0} | {c.AvgSteps:F2} | {c.AvgCredits:F4} | {c.CacheHitRate:P1} | {tags} | {status} |");
        }

        var failedCases = summary.CaseSummaries.Where(c => c.FailureReasons.Count > 0).ToList();
        if (failedCases.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Failure Diagnostics");
            foreach (var fc in failedCases)
            {
                sb.AppendLine($"### {fc.CaseId} — {fc.Title}");
                foreach (var reason in fc.FailureReasons)
                {
                    sb.AppendLine($"- `{reason}`");
                }
            }
        }

        File.WriteAllText(outputPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    public static (string JsonPath, string MarkdownPath) WriteBoth(
        EvalSuiteSummary summary,
        EvalGateComparisonResult gate,
        string directory,
        string baseFileName = "wave4-replay-baseline")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseFileName);

        Directory.CreateDirectory(directory);
        var jsonPath = Path.Combine(directory, $"{baseFileName}.json");
        var mdPath = Path.Combine(directory, $"{baseFileName}.md");
        WriteJsonReport(summary, gate, jsonPath);
        WriteMarkdownReport(summary, gate, mdPath);
        return (jsonPath, mdPath);
    }
}
