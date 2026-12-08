namespace ReleaseTools;

public sealed record ReleaseMetrics(string Version, int PassedChecks, int TotalChecks, double CacheHitRate);

public sealed class ReportBuilder
{
    public ReleaseMetrics GetCurrentMetrics()
        => new("v4.0.0-rc1", 24, 24, 0.82);

    public string BuildSummary(ReleaseMetrics metrics)
        => $"Release {metrics.Version}: {metrics.PassedChecks}/{metrics.TotalChecks} checks passed (cache={metrics.CacheHitRate:P0}).";
}