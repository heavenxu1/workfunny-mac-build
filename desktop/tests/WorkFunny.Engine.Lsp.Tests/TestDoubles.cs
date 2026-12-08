using System.Diagnostics;
using WorkFunny.Platform.Abstractions;

namespace WorkFunny.Engine.Lsp.Tests;

internal sealed class TestOsPipeProcessSupervisor : IProcessSupervisor
{
    public int StartCount { get; private set; }
    public ProcessLaunchSpec? LastLaunchSpec { get; private set; }
    public List<SupervisedProcessHandle> StartedHandles { get; } = [];

    public SupervisedProcessHandle Start(ProcessLaunchSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        StartCount++;
        LastLaunchSpec = spec;

        var psi = new ProcessStartInfo
        {
            FileName = spec.FileName,
            UseShellExecute = false,
            RedirectStandardInput = spec.RedirectStandardInput,
            RedirectStandardOutput = spec.RedirectStandardOutput,
            RedirectStandardError = spec.RedirectStandardError,
            CreateNoWindow = spec.CreateNoWindow,
            WorkingDirectory = spec.WorkingDirectory ?? string.Empty
        };

        foreach (var arg in spec.Arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        if (spec.FullEnvironment is not null)
        {
            psi.Environment.Clear();
            foreach (var kv in spec.FullEnvironment)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value is not null)
                {
                    psi.Environment[kv.Key] = kv.Value;
                }
            }
        }

        if (spec.EnvironmentOverrides is not null)
        {
            foreach (var kv in spec.EnvironmentOverrides)
            {
                if (string.IsNullOrWhiteSpace(kv.Key))
                {
                    continue;
                }

                if (kv.Value is null)
                {
                    psi.Environment.Remove(kv.Key);
                }
                else
                {
                    psi.Environment[kv.Key] = kv.Value;
                }
            }
        }

        var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start '{spec.FileName}'.");

        var handle = new ProcessHandle(process, spec.FileName, spec.Arguments);
        StartedHandles.Add(handle);
        return handle;
    }

    public static ProcessLaunchSpec CreateMockServerLaunchSpec(
        string mode,
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string?>? fullEnv = null)
    {
        var mockDll = Path.Combine(AppContext.BaseDirectory, "WorkFunny.Lsp.MockServer.dll");
        if (!File.Exists(mockDll))
        {
            throw new FileNotFoundException($"Mock LSP server assembly not found at '{mockDll}'.", mockDll);
        }

        return new ProcessLaunchSpec
        {
            FileName = "dotnet",
            Arguments = [mockDll, "--mode", mode],
            WorkingDirectory = workingDirectory ?? AppContext.BaseDirectory,
            FullEnvironment = fullEnv,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            ResolveCmdShim = false,
            LimitOptions = JobObjectLimitOptions.ForLspServer()
        };
    }

    private sealed class ProcessHandle : SupervisedProcessHandle
    {
        private readonly Process _process;
        private readonly int _processId;
        private int _disposed;
        private bool _cachedHasExited;
        private int? _cachedExitCode;

        public ProcessHandle(
            Process process,
            string resolvedFileName,
            IReadOnlyList<string> resolvedArguments)
        {
            _process = process;
            _processId = process.Id;
            ResolvedFileName = resolvedFileName;
            ResolvedArguments = resolvedArguments;
        }

        public override int ProcessId => _processId;
        public override bool AssignedToJob => false;

        public override bool HasExited
        {
            get
            {
                if (_cachedHasExited || Volatile.Read(ref _disposed) != 0)
                {
                    return true;
                }

                try
                {
                    if (_process.HasExited)
                    {
                        _cachedHasExited = true;
                        _cachedExitCode ??= _process.ExitCode;
                        return true;
                    }
                    return false;
                }
                catch
                {
                    return _cachedHasExited;
                }
            }
        }

        public override string ResolvedFileName { get; }
        public override IReadOnlyList<string> ResolvedArguments { get; }
        public override Stream? StandardInput => Volatile.Read(ref _disposed) == 0 && _process.StartInfo.RedirectStandardInput ? _process.StandardInput.BaseStream : null;
        public override Stream? StandardOutput => Volatile.Read(ref _disposed) == 0 && _process.StartInfo.RedirectStandardOutput ? _process.StandardOutput.BaseStream : null;
        public override Stream? StandardError => Volatile.Read(ref _disposed) == 0 && _process.StartInfo.RedirectStandardError ? _process.StandardError.BaseStream : null;

        public override bool TryGetExitCode(out int exitCode)
        {
            if (_cachedExitCode.HasValue)
            {
                exitCode = _cachedExitCode.Value;
                return true;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                exitCode = 0;
                return false;
            }

            try
            {
                if (!_process.HasExited)
                {
                    exitCode = 0;
                    return false;
                }

                _cachedHasExited = true;
                _cachedExitCode = _process.ExitCode;
                exitCode = _cachedExitCode.Value;
                return true;
            }
            catch
            {
                exitCode = 0;
                return false;
            }
        }

        public override async Task WaitForExitAsync(CancellationToken ct = default)
        {
            if (_cachedHasExited || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            try
            {
                await _process.WaitForExitAsync(ct).ConfigureAwait(false);
                _cachedHasExited = true;
                _cachedExitCode = _process.ExitCode;
            }
            catch (InvalidOperationException)
            {
                _cachedHasExited = true;
            }
        }

        public override void KillTree()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
                else
                {
                    _cachedHasExited = true;
                    _cachedExitCode ??= _process.ExitCode;
                }
            }
            catch
            {
            }
        }

        public override void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                if (_process.HasExited)
                {
                    _cachedHasExited = true;
                    _cachedExitCode ??= _process.ExitCode;
                }
                else
                {
                    _process.Kill(entireProcessTree: true);
                    _cachedHasExited = true;
                }
            }
            catch
            {
            }

            _process.Dispose();
        }
    }
}

internal sealed class TestWorkspaceTrustChecker : IWorkspaceTrustChecker
{
    private readonly HashSet<PathKey> _trusted = [];

    public void Trust(string workspaceRoot) => _trusted.Add(PathKey.From(workspaceRoot));
    public void Untrust(string workspaceRoot) => _trusted.Remove(PathKey.From(workspaceRoot));

    public bool IsTrusted(string workspaceRoot)
        => PathKey.TryNormalize(workspaceRoot, out var normalized) && _trusted.Contains(PathKey.From(normalized));

    public WorkspaceTrustDecision CheckTrust(string workspaceRoot)
    {
        var canonical = PathKey.TryNormalize(workspaceRoot, out var normalized) ? normalized : workspaceRoot;
        var trusted = IsTrusted(canonical);
        return new WorkspaceTrustDecision(
            trusted,
            canonical,
            trusted ? "Explicitly trusted in test" : "Workspace is not trusted");
    }
}

internal sealed class TestPathSafetyChecker : IPathSafetyChecker
{
    public PathSafetyCheckResult CheckPath(string candidatePath, string? workspaceRoot = null, bool allowWrite = false)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || !PathKey.TryNormalize(candidatePath, out var canonical))
        {
            return new PathSafetyCheckResult(false, string.Empty, PathSafetyZone.Forbidden, false, true, "Invalid path.");
        }

        var normalizedInput = candidatePath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        var isForbidden = normalizedInput.Contains(".ssh", StringComparison.OrdinalIgnoreCase) ||
                          canonical.Contains(".ssh", StringComparison.OrdinalIgnoreCase);
        if (isForbidden)
        {
            return new PathSafetyCheckResult(false, canonical, PathSafetyZone.Forbidden, false, true, "L0 forbidden path.");
        }

        var isSymlink = false;
        try
        {
            var fullInput = Path.GetFullPath(candidatePath);
            if (!string.Equals(fullInput.TrimEnd(Path.DirectorySeparatorChar), canonical.TrimEnd(Path.DirectorySeparatorChar), PathKey.Comparison))
            {
                // Reparse point redirected the path.
                isSymlink = File.Exists(fullInput) || Directory.Exists(fullInput);
            }
        }
        catch
        {
        }

        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            var inside = IsInsideWorkspace(canonical, workspaceRoot);
            if (!inside)
            {
                return new PathSafetyCheckResult(false, canonical, PathSafetyZone.External, isSymlink, false, "Path escapes workspace root.");
            }

            return new PathSafetyCheckResult(!isSymlink, canonical, PathSafetyZone.Workspace, isSymlink, false, isSymlink ? "Symlink/junction blocked." : null);
        }

        return new PathSafetyCheckResult(true, canonical, PathSafetyZone.External, isSymlink, false);
    }

    public bool IsInsideWorkspace(string candidatePath, string workspaceRoot)
        => PathKey.IsInsideDirectory(workspaceRoot, candidatePath);
}

internal sealed class TestEnvScrubber : IEnvScrubber
{
    private readonly string _localAppDataRoot;

    public TestEnvScrubber(string localAppDataRoot)
    {
        _localAppDataRoot = localAppDataRoot;
    }

    public EnvScrubOutcome ScrubEnvironment(IDictionary<string, string?> environment, EnvScrubOptions? options = null)
    {
        var removed = new List<string>();
        foreach (var key in environment.Keys.ToArray())
        {
            if (key.EndsWith("_SECRET", StringComparison.OrdinalIgnoreCase) ||
                key.EndsWith("_TOKEN", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("WORKFUNNY_", StringComparison.OrdinalIgnoreCase))
            {
                environment.Remove(key);
                removed.Add(key);
            }
        }

        var tempDir = ResolveLspTempDirectory(options?.LocalAppDataOverride);
        Directory.CreateDirectory(tempDir);
        environment["TEMP"] = tempDir;
        environment["TMP"] = tempDir;
        environment["TMPDIR"] = tempDir;
        return new EnvScrubOutcome(tempDir, removed);
    }

    public ReplayEnvFilterResult FilterReplayEnvironment(
        IReadOnlyDictionary<string, string?> capturedEnv,
        IReadOnlyCollection<string>? userDeclaredAllowedVars = null)
        => new(new Dictionary<string, string>(), []);

    public ReplayCwdValidationResult ValidateReplayCwd(string? candidateCwd, Func<string, bool> safePathValidator)
        => new(false, string.Empty);

    public string ResolveLspTempDirectory(string? localAppDataOverride = null)
    {
        var root = string.IsNullOrWhiteSpace(localAppDataOverride) ? _localAppDataRoot : localAppDataOverride;
        return PathKey.Normalize(Path.Combine(root, "WorkFunny", "lsp-tmp"));
    }
}

internal sealed class ManualTimeProvider(DateTimeOffset startUtc) : TimeProvider
{
    private DateTimeOffset _utcNow = startUtc;

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void Advance(TimeSpan delta) => _utcNow += delta;
}
