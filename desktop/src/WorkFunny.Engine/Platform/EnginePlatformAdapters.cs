using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Tools;
using WorkFunny.Platform.Abstractions;

namespace WorkFunny.Engine.Platform;

/// <summary>
/// SQLite-backed <see cref="IWorkspaceTrustChecker"/> querying <c>trusted_workspaces</c> via canonical <see cref="PathKey"/>.
/// Fail-closed: unknown, invalid, or revoked workspaces return <c>IsTrusted = false</c>.
/// </summary>
public sealed class EngineWorkspaceTrustChecker : IWorkspaceTrustChecker
{
    private readonly AppDatabase _db;

    public EngineWorkspaceTrustChecker(AppDatabase db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    public bool IsTrusted(string workspaceRoot)
    {
        if (!PathKey.TryNormalize(workspaceRoot, out var canonical))
        {
            return false;
        }

        return _db.IsWorkspaceTrusted(canonical);
    }

    public WorkspaceTrustDecision CheckTrust(string workspaceRoot)
    {
        if (!PathKey.TryNormalize(workspaceRoot, out var canonical))
        {
            return new WorkspaceTrustDecision(
                IsTrusted: false,
                CanonicalWorkspaceRoot: string.Empty,
                Reason: "Invalid or empty workspace path.");
        }

        var record = _db.GetWorkspaceTrust(canonical);
        if (record is null)
        {
            return new WorkspaceTrustDecision(
                IsTrusted: false,
                CanonicalWorkspaceRoot: canonical,
                Reason: $"Workspace '{canonical}' has not been trusted.");
        }

        if (!record.Trusted)
        {
            return new WorkspaceTrustDecision(
                IsTrusted: false,
                CanonicalWorkspaceRoot: record.CanonicalPath,
                Reason: string.IsNullOrWhiteSpace(record.Note)
                    ? $"Workspace '{record.CanonicalPath}' trust was revoked."
                    : record.Note,
                TrustedAtUtc: record.TrustedAtUtc);
        }

        return new WorkspaceTrustDecision(
            IsTrusted: true,
            CanonicalWorkspaceRoot: record.CanonicalPath,
            Reason: record.Note,
            TrustedAtUtc: record.TrustedAtUtc);
    }
}

/// <summary>
/// Delegates path safety evaluation to <see cref="SafePathResolver"/>, mapping L0/unresolvable reparse points
/// to <see cref="PathSafetyZone.Forbidden"/> (<c>IsAllowed = false</c>) and <c>L1Workspace</c> to <see cref="PathSafetyZone.Workspace"/>.
/// </summary>
public sealed class EnginePathSafetyChecker : IPathSafetyChecker
{
    private readonly SafePathResolver _pathResolver;

    public EnginePathSafetyChecker(SafePathResolver? pathResolver = null)
    {
        _pathResolver = pathResolver ?? new SafePathResolver();
    }

    public PathSafetyCheckResult CheckPath(string candidatePath, string? workspaceRoot = null, bool allowWrite = false)
    {
        var resolved = _pathResolver.ResolveAndClassify(candidatePath, workspaceRoot);
        if (resolved.IsL0Forbidden || resolved.Zone == PathZone.L0Forbidden || resolved.IsUnresolvableReparsePoint)
        {
            return new PathSafetyCheckResult(
                IsAllowed: false,
                CanonicalPath: resolved.CanonicalPath,
                Zone: PathSafetyZone.Forbidden,
                IsSymlinkOrJunction: resolved.IsSymlinkOrJunction,
                IsForbidden: true,
                Reason: resolved.ForbiddenReason ?? $"Path '{resolved.CanonicalPath}' is in the L0 forbidden zone.");
        }

        var zone = resolved.Zone switch
        {
            PathZone.L1Workspace => PathSafetyZone.Workspace,
            PathZone.L2OfficeCommon => PathSafetyZone.OfficeCommon,
            PathZone.L3External => PathSafetyZone.External,
            _ => PathSafetyZone.Forbidden
        };

        if (zone == PathSafetyZone.Workspace)
        {
            return new PathSafetyCheckResult(
                IsAllowed: true,
                CanonicalPath: resolved.CanonicalPath,
                Zone: zone,
                IsSymlinkOrJunction: resolved.IsSymlinkOrJunction,
                IsForbidden: false,
                Reason: null);
        }

        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            return new PathSafetyCheckResult(
                IsAllowed: false,
                CanonicalPath: resolved.CanonicalPath,
                Zone: zone,
                IsSymlinkOrJunction: resolved.IsSymlinkOrJunction,
                IsForbidden: false,
                Reason: $"Path '{resolved.CanonicalPath}' is outside active workspace.");
        }

        return new PathSafetyCheckResult(
            IsAllowed: !allowWrite,
            CanonicalPath: resolved.CanonicalPath,
            Zone: zone,
            IsSymlinkOrJunction: resolved.IsSymlinkOrJunction,
            IsForbidden: false,
            Reason: allowWrite ? "Write access requires an active workspace root." : null);
    }

    public bool IsInsideWorkspace(string candidatePath, string workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(workspaceRoot))
        {
            return false;
        }

        var resolved = _pathResolver.ResolveAndClassify(candidatePath, workspaceRoot);
        return !resolved.IsUnresolvableReparsePoint &&
               !resolved.IsL0Forbidden &&
               resolved.Zone == PathZone.L1Workspace;
    }
}

/// <summary>
/// Engine <see cref="IProcessSupervisor"/> dispatching to <see cref="WindowsProcessSupervisor"/> on Windows
/// and <see cref="PosixProcessSupervisor"/> on macOS/Linux.
/// </summary>
public sealed class EngineProcessSupervisor : IProcessSupervisor
{
    private readonly IProcessSupervisor _inner = OperatingSystem.IsWindows()
        ? new WindowsProcessSupervisor()
        : new PosixProcessSupervisor();

    public SupervisedProcessHandle Start(ProcessLaunchSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentException.ThrowIfNullOrWhiteSpace(spec.FileName);
        return _inner.Start(spec);
    }
}

/// <summary>
/// Engine <see cref="IEnvScrubber"/> delegating to <see cref="EnvironmentScrubber"/>, permanently blocking
/// loader/executable hijack variables (<c>PATH</c>, <c>PATHEXT</c>, <c>PSModulePath</c>, <c>NODE_OPTIONS</c>,
/// <c>PYTHONPATH</c>, <c>DOTNET_STARTUP_HOOKS</c>, <c>COMSPEC</c>, etc.) from replay and isolating LSP <c>TEMP</c>
/// under <c>%LOCALAPPDATA%\WorkFunny\lsp-tmp</c>.
/// </summary>
public sealed class EngineEnvScrubber : IEnvScrubber
{
    private static readonly string[] LspDisallowedLoaderVariables =
    [
        "NODE_OPTIONS",
        "PYTHONPATH",
        "PYTHONHOME",
        "DOTNET_STARTUP_HOOKS",
        "DOTNET_ADDITIONAL_DEPS",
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
        "IFS"
    ];

    public EnvScrubOutcome ScrubEnvironment(IDictionary<string, string?> environment, EnvScrubOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(environment);

        EnvScrubOptions? effectiveOptions = options;
        if (options?.Allowlist is { Count: > 0 })
        {
            var filteredAllowlist = options.Allowlist
                .Where(k => !string.IsNullOrWhiteSpace(k) && !EnvironmentScrubber.IsNeverReplayVariable(k))
                .ToArray();
            effectiveOptions = options with { Allowlist = filteredAllowlist };
        }

        var outcome = EnvironmentScrubber.ScrubDictionary(environment, effectiveOptions);
        if (options?.IsLspProcess != true)
        {
            return outcome;
        }

        var removed = new HashSet<string>(outcome.RemovedVariables, StringComparer.OrdinalIgnoreCase);
        foreach (var loaderVar in LspDisallowedLoaderVariables)
        {
            var matchingKeys = environment.Keys
                .Where(k => string.Equals(k, loaderVar, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var key in matchingKeys)
            {
                environment.Remove(key);
                removed.Add(key);
            }
        }

        return new EnvScrubOutcome(
            outcome.TempDirectory,
            removed.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    public ReplayEnvFilterResult FilterReplayEnvironment(
        IReadOnlyDictionary<string, string?> capturedEnv,
        IReadOnlyCollection<string>? userDeclaredAllowedVars = null)
        => EnvironmentScrubber.FilterReplayEnvironment(capturedEnv, userDeclaredAllowedVars);

    public ReplayCwdValidationResult ValidateReplayCwd(string? candidateCwd, Func<string, bool> safePathValidator)
        => EnvironmentScrubber.ValidateReplayCwd(candidateCwd, safePathValidator);

    public string ResolveLspTempDirectory(string? localAppDataOverride = null)
        => EnvironmentScrubber.ResolveLspTempDirectory(localAppDataOverride);
}
