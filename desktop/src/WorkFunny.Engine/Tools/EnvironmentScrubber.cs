using System.Diagnostics;
using WorkFunny.Platform.Abstractions;

namespace WorkFunny.Engine.Tools;

public sealed record EnvironmentScrubResult(
    string TempDirectory,
    IReadOnlyList<string> RemovedVariables);

/// <summary>
/// Scrubs secrets, tokens, credentials, and WorkFunny internal variables from child process
/// environments while redirecting TEMP/TMP to an isolated directory, and enforces strict
/// replay whitelisting and LSP <c>%LOCALAPPDATA%</c> temp isolation.
/// </summary>
public static class EnvironmentScrubber
{
    public static IReadOnlySet<string> DefaultReplayWhitelist { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "VIRTUAL_ENV",
            "CONDA_DEFAULT_ENV",
            "CONDA_PREFIX"
        };

    public static IReadOnlySet<string> NeverReplayVariables { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "PATH",
            "PATHEXT",
            "PSModulePath",
            "NODE_OPTIONS",
            "PYTHONPATH",
            "PYTHONHOME",
            "DOTNET_STARTUP_HOOKS",
            "DOTNET_ADDITIONAL_DEPS",
            "COMSPEC",
            "LD_PRELOAD",
            "LD_LIBRARY_PATH",
            "DYLD_INSERT_LIBRARIES",
            "DYLD_LIBRARY_PATH",
            "COR_PROFILER",
            "CORECLR_PROFILER",
            "COR_ENABLE_PROFILING",
            "CORECLR_ENABLE_PROFILING",
            "JAVA_TOOL_OPTIONS",
            "_JAVA_OPTIONS",
            "RUBYOPT",
            "PERL5OPT",
            "BASH_ENV",
            "ENV",
            "IFS",
            "TEMP",
            "TMP",
            "TMPDIR"
        };

    private static readonly string[] SensitiveSuffixes =
    [
        "_KEY",
        "_KEYS",
        "_TOKEN",
        "_TOKENS",
        "_SECRET",
        "_SECRETS",
        "_PASSWORD",
        "_PASSWORDS",
        "_CREDENTIAL",
        "_CREDENTIALS",
        "_PASSPHRASE",
        "_CONNECTION_STRING"
    ];

    private static readonly string[] SensitivePrefixes =
    [
        "WORKFUNNY_",
        "CONNECTIONSTRINGS__"
    ];

    private static readonly HashSet<string> SensitiveExactNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "DATABASE_URL",
        "DB_URL",
        "CONNECTION_STRING",
        "CONNECTION_STR",
        "CONN_STR",
        "REDIS_URL",
        "MONGO_URI",
        "MONGODB_URI",
        "POSTGRES_URL",
        "MYSQL_URL",
        "PGPASSWORD",
        "MYSQL_PWD",
        "AWS_ACCESS_KEY_ID",
        "AWS_SECRET_ACCESS_KEY",
        "AWS_SESSION_TOKEN",
        "GOOGLE_APPLICATION_CREDENTIALS",
        "GCP_SERVICE_ACCOUNT",
        "AZURE_STORAGE_CONNECTION_STRING",
        "DOCKER_AUTH_CONFIG",
        "NPM_AUTH_TOKEN",
        "NUGET_API_KEY",
        "API_KEY",
        "ACCESS_TOKEN",
        "REFRESH_TOKEN",
        "AUTH_TOKEN",
        "BEARER_TOKEN",
        "CLIENT_SECRET",
        "PRIVATE_KEY"
    };

    /// <summary>
    /// Returns true if the environment variable name matches a secret/credential pattern.
    /// </summary>
    public static bool IsSensitiveVariableName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var trimmed = name.Trim();

        if (SensitiveExactNames.Contains(trimmed))
        {
            return true;
        }

        foreach (var prefix in SensitivePrefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (var suffix in SensitiveSuffixes)
        {
            if (trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns true if the environment variable is permanently forbidden from replay
    /// (loader/interpreter/executable hijack variables or sensitive credentials).
    /// </summary>
    public static bool IsNeverReplayVariable(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var trimmed = name.Trim();
        return NeverReplayVariables.Contains(trimmed) || IsSensitiveVariableName(trimmed);
    }

    /// <summary>
    /// Scrubs sensitive environment variables from <paramref name="psi"/> and redirects
    /// <c>TEMP</c> and <c>TMP</c> to <c>&lt;workspaceRoot&gt;/.workfunny/tmp</c> (or an isolated
    /// subdirectory under <see cref="Path.GetTempPath()"/> if <paramref name="workspaceRoot"/> is empty).
    /// </summary>
    public static EnvironmentScrubResult Scrub(
        ProcessStartInfo psi,
        string? workspaceRoot = null,
        IEnumerable<string>? allowlist = null)
    {
        ArgumentNullException.ThrowIfNull(psi);

        var outcome = ScrubDictionary(
            psi.Environment,
            new EnvScrubOptions(
                WorkspaceRoot: workspaceRoot,
                IsLspProcess: false,
                Allowlist: allowlist?.ToArray()));

        return new EnvironmentScrubResult(outcome.TempDirectory, outcome.RemovedVariables);
    }

    /// <summary>
    /// Scrubs sensitive environment variables from an arbitrary environment dictionary and
    /// sets <c>TEMP</c>/<c>TMP</c> (and <c>TMPDIR</c> on POSIX) to either the workspace isolated
    /// temp directory or the <c>%LOCALAPPDATA%\WorkFunny\lsp-tmp</c> directory for LSP servers.
    /// </summary>
    public static EnvScrubOutcome ScrubDictionary(
        IDictionary<string, string?> environment,
        EnvScrubOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(environment);

        var opts = options ?? new EnvScrubOptions();
        var allowed = opts.Allowlist is null
            ? null
            : new HashSet<string>(
                opts.Allowlist.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()),
                StringComparer.OrdinalIgnoreCase);

        var keys = environment.Keys.ToList();
        var removed = new List<string>();

        foreach (var key in keys)
        {
            if (allowed is not null && allowed.Contains(key))
            {
                continue;
            }

            if (IsSensitiveVariableName(key))
            {
                environment.Remove(key);
                removed.Add(key);
            }
        }

        var tempDir = opts.IsLspProcess
            ? ResolveLspTempDirectory(opts.LocalAppDataOverride)
            : ResolveIsolatedTempDirectory(opts.WorkspaceRoot);
        Directory.CreateDirectory(tempDir);

        RemoveCaseVariants(environment, "TEMP");
        RemoveCaseVariants(environment, "TMP");
        environment["TEMP"] = tempDir;
        environment["TMP"] = tempDir;

        if (!OperatingSystem.IsWindows())
        {
            RemoveCaseVariants(environment, "TMPDIR");
            environment["TMPDIR"] = tempDir;
        }

        removed.Sort(StringComparer.OrdinalIgnoreCase);
        return new EnvScrubOutcome(tempDir, removed);
    }

    /// <summary>
    /// Strictly filters captured shell environment variables for Agent pseudo-persistent replay.
    /// Only forwards variables in <see cref="DefaultReplayWhitelist"/> or <paramref name="userDeclaredAllowedVars"/>,
    /// while unconditionally blocking and recording all <see cref="NeverReplayVariables"/> and sensitive credentials.
    /// </summary>
    public static ReplayEnvFilterResult FilterReplayEnvironment(
        IReadOnlyDictionary<string, string?> capturedEnv,
        IReadOnlyCollection<string>? userDeclaredAllowedVars = null)
    {
        ArgumentNullException.ThrowIfNull(capturedEnv);

        var userAllowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (userDeclaredAllowedVars is not null)
        {
            foreach (var rawVar in userDeclaredAllowedVars)
            {
                if (!string.IsNullOrWhiteSpace(rawVar))
                {
                    userAllowed.Add(rawVar.Trim());
                }
            }
        }

        var comparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        var allowed = new Dictionary<string, string>(comparer);
        var blockedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var kv in capturedEnv)
        {
            if (string.IsNullOrWhiteSpace(kv.Key))
            {
                continue;
            }

            var key = kv.Key.Trim();
            if (IsNeverReplayVariable(key))
            {
                blockedSet.Add(key);
                continue;
            }

            if (kv.Value is null)
            {
                continue;
            }

            if (DefaultReplayWhitelist.Contains(key) || userAllowed.Contains(key))
            {
                allowed[key] = kv.Value;
            }
        }

        var blocked = blockedSet.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
        return new ReplayEnvFilterResult(allowed, blocked);
    }

    /// <summary>
    /// Canonicalizes a captured replay working directory and validates it via <paramref name="safePathValidator"/>
    /// (typically <see cref="SafePathResolver"/> L0/L1 check).
    /// </summary>
    public static ReplayCwdValidationResult ValidateReplayCwd(
        string? candidateCwd,
        Func<string, bool> safePathValidator)
    {
        ArgumentNullException.ThrowIfNull(safePathValidator);

        if (string.IsNullOrWhiteSpace(candidateCwd))
        {
            return new ReplayCwdValidationResult(
                Allowed: false,
                CanonicalCwd: string.Empty,
                Reason: "Replay working directory is empty.");
        }

        if (!PathKey.TryNormalize(candidateCwd, out var canonical))
        {
            return new ReplayCwdValidationResult(
                Allowed: false,
                CanonicalCwd: string.Empty,
                Reason: $"Replay working directory '{candidateCwd}' could not be normalized safely.");
        }

        if (!safePathValidator(canonical))
        {
            return new ReplayCwdValidationResult(
                Allowed: false,
                CanonicalCwd: canonical,
                Reason: $"Replay working directory '{canonical}' was rejected by path safety policy.");
        }

        return new ReplayCwdValidationResult(Allowed: true, CanonicalCwd: canonical);
    }

    public static string ResolveIsolatedTempDirectory(string? workspaceRoot)
    {
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            var fullRoot = Path.GetFullPath(workspaceRoot.Trim());
            return Path.Combine(fullRoot, ".workfunny", "tmp");
        }

        return Path.Combine(Path.GetTempPath(), "workfunny-isolated-tmp");
    }

    /// <summary>
    /// Resolves the isolated LSP <c>TEMP</c> directory strictly under <c>%LOCALAPPDATA%\WorkFunny\lsp-tmp</c>
    /// (never inside the workspace <c>.workfunny/tmp</c> directory).
    /// </summary>
    public static string ResolveLspTempDirectory(string? localAppDataOverride = null)
    {
        string? baseDir = null;
        if (!string.IsNullOrWhiteSpace(localAppDataOverride))
        {
            baseDir = PathKey.Normalize(localAppDataOverride);
        }
        else
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            }

            if (string.IsNullOrWhiteSpace(localAppData))
            {
                var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                localAppData = !string.IsNullOrWhiteSpace(profile)
                    ? Path.Combine(profile, ".local", "share")
                    : Path.GetTempPath();
            }

            baseDir = PathKey.Normalize(localAppData);
        }

        return Path.Combine(baseDir, "WorkFunny", "lsp-tmp");
    }

    private static void RemoveCaseVariants(IDictionary<string, string?> env, string targetKey)
    {
        var matches = env.Keys
            .Where(k => string.Equals(k, targetKey, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var key in matches)
        {
            env.Remove(key);
        }
    }
}

/// <summary>
/// Default <see cref="IEnvScrubber"/> implementation delegating to <see cref="EnvironmentScrubber"/>.
/// </summary>
public sealed class DefaultEnvScrubber : IEnvScrubber
{
    public EnvScrubOutcome ScrubEnvironment(IDictionary<string, string?> environment, EnvScrubOptions? options = null)
        => EnvironmentScrubber.ScrubDictionary(environment, options);

    public ReplayEnvFilterResult FilterReplayEnvironment(
        IReadOnlyDictionary<string, string?> capturedEnv,
        IReadOnlyCollection<string>? userDeclaredAllowedVars = null)
        => EnvironmentScrubber.FilterReplayEnvironment(capturedEnv, userDeclaredAllowedVars);

    public ReplayCwdValidationResult ValidateReplayCwd(string? candidateCwd, Func<string, bool> safePathValidator)
        => EnvironmentScrubber.ValidateReplayCwd(candidateCwd, safePathValidator);

    public string ResolveLspTempDirectory(string? localAppDataOverride = null)
        => EnvironmentScrubber.ResolveLspTempDirectory(localAppDataOverride);
}
