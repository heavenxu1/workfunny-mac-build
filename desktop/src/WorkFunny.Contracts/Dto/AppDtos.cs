namespace WorkFunny.Contracts.Dto;

public static class ThemeNames
{
    public const string WarmJade = "warm-jade";
    public const string AppleGlacier = "apple-glacier";
    public const string ObsidianJade = "obsidian-jade";
    public const string QuietLuxury = "quiet-luxury";
    public const string VelvetGold = "velvet-gold";
    public const string AntigravityDark = "antigravity-dark";

    public static readonly IReadOnlyList<string> All =
    [
        WarmJade,
        AppleGlacier,
        ObsidianJade,
        QuietLuxury,
        VelvetGold,
        AntigravityDark
    ];

    public static bool IsValid(string? theme)
        => theme is WarmJade or AppleGlacier or ObsidianJade or QuietLuxury or VelvetGold or AntigravityDark;
}

public sealed record AppSettings(
    string Theme = ThemeNames.WarmJade,
    string ApiBaseUrl = "https://work.funny.gs.cn",
    string? LastWorkspacePath = null,
    bool SidebarCollapsed = false,
    string PermissionMode = PermissionModes.Default);

public sealed record SaveSettingsRequest(
    string? Theme = null,
    string? ApiBaseUrl = null,
    string? LastWorkspacePath = null,
    bool? SidebarCollapsed = null,
    string? PermissionMode = null);

public sealed record ClientLogRequest(
    string Level,
    string Category,
    string Message,
    string? Detail = null,
    string? Stack = null);

public sealed record DiagnosticLogsInfoDto(
    string LogsDirectory,
    int FileCount,
    long TotalBytes,
    string? LatestLogFile);

public sealed record ExportDiagnosticsResultDto(
    string ArchivePath,
    int IncludedFileCount,
    long ArchiveBytes);
