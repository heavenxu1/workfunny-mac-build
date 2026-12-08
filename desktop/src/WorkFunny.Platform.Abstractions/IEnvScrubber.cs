namespace WorkFunny.Platform.Abstractions;

public sealed record EnvScrubOptions(
    string? WorkspaceRoot = null,
    bool IsLspProcess = false,
    string? LocalAppDataOverride = null,
    IReadOnlyCollection<string>? Allowlist = null);

public sealed record EnvScrubOutcome(
    string TempDirectory,
    IReadOnlyList<string> RemovedVariables);

public sealed record ReplayEnvFilterResult(
    IReadOnlyDictionary<string, string> AllowedEnvironment,
    IReadOnlyList<string> BlockedVariables);

public sealed record ReplayCwdValidationResult(
    bool Allowed,
    string CanonicalCwd,
    string? Reason = null);

/// <summary>
/// Scrubs secrets and dangerous loader variables from child process environments,
/// enforces strict replay whitelists, and isolates <c>TEMP</c>/<c>TMP</c> directories.
/// </summary>
public interface IEnvScrubber
{
    EnvScrubOutcome ScrubEnvironment(IDictionary<string, string?> environment, EnvScrubOptions? options = null);

    ReplayEnvFilterResult FilterReplayEnvironment(
        IReadOnlyDictionary<string, string?> capturedEnv,
        IReadOnlyCollection<string>? userDeclaredAllowedVars = null);

    ReplayCwdValidationResult ValidateReplayCwd(string? candidateCwd, Func<string, bool> safePathValidator);

    string ResolveLspTempDirectory(string? localAppDataOverride = null);
}
