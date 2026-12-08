using System.Text;

namespace WorkFunny.Platform.Abstractions;

public sealed record JobObjectLimitOptions
{
    public bool KillOnJobClose { get; init; } = true;
    public bool DieOnUnhandledException { get; init; }
    public long? JobMemoryLimitBytes { get; init; }
    public int? ActiveProcessLimit { get; init; }

    /// <summary>
    /// Host process-tree cleanup profile: sets ONLY <c>KILL_ON_JOB_CLOSE</c> with no memory or process-count cap.
    /// </summary>
    public static JobObjectLimitOptions UnlimitedKillOnClose { get; } = new()
    {
        KillOnJobClose = true,
        DieOnUnhandledException = false,
        JobMemoryLimitBytes = null,
        ActiveProcessLimit = null
    };

    /// <summary>
    /// Configurable resource-capped Job profile for language servers and extension workers.
    /// </summary>
    public static JobObjectLimitOptions ForLspServer(
        long memoryLimitBytes = 0,
        int activeProcessLimit = 16)
    {
        if (memoryLimitBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(memoryLimitBytes), "Memory limit bytes cannot be negative.");
        }

        if (activeProcessLimit < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(activeProcessLimit), "Active process limit cannot be negative.");
        }

        return new JobObjectLimitOptions
        {
            KillOnJobClose = true,
            DieOnUnhandledException = false,
            JobMemoryLimitBytes = memoryLimitBytes > 0 ? memoryLimitBytes : null,
            ActiveProcessLimit = activeProcessLimit > 0 ? activeProcessLimit : null
        };
    }
}

public enum ParentExitWatchdogKind
{
    None = 0,
    WindowsJobObject = 1,
    PosixStdinEof = 2,
    PosixKqueueNoteExit = 3,
    PosixPollPid = 4
}

public sealed record ParentExitWatchdogOptions
{
    public ParentExitWatchdogKind PreferredKind { get; init; } =
        OperatingSystem.IsWindows()
            ? ParentExitWatchdogKind.WindowsJobObject
            : ParentExitWatchdogKind.PosixStdinEof;

    public int? ParentProcessId { get; init; }

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    public bool TerminateProcessGroupOnParentExit { get; init; } = true;
}

/// <summary>
/// Cross-platform parent-exit watchdog contract.
/// On Windows, process-tree cleanup is enforced by <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c>;
/// on macOS/Linux, child processes or supervisors monitor parent exit via stdin EOF,
/// <c>kqueue</c> <c>NOTE_EXIT</c>, or parent-PID liveness polling.
/// </summary>
public interface IParentExitWatchdog : IDisposable
{
    ParentExitWatchdogKind Kind { get; }
    int ParentProcessId { get; }
    bool IsParentAlive { get; }

    event Action? ParentExited;

    void Start();

    Task WaitForParentExitAsync(CancellationToken ct = default);
}

public sealed record ProcessLaunchSpec
{
    public required string FileName { get; init; }
    public IReadOnlyList<string> Arguments { get; init; } = [];
    public string? WorkingDirectory { get; init; }
    public IReadOnlyDictionary<string, string?>? FullEnvironment { get; init; }
    public IReadOnlyDictionary<string, string?>? EnvironmentOverrides { get; init; }
    public bool RedirectStandardInput { get; init; } = true;
    public bool RedirectStandardOutput { get; init; } = true;
    public bool RedirectStandardError { get; init; } = true;
    public bool CreateNoWindow { get; init; } = true;
    public bool ResolveCmdShim { get; init; } = true;
    public JobObjectLimitOptions LimitOptions { get; init; } = JobObjectLimitOptions.UnlimitedKillOnClose;
    public ParentExitWatchdogOptions? WatchdogOptions { get; init; }
}

public abstract class SupervisedProcessHandle : IDisposable
{
    public abstract int ProcessId { get; }
    public abstract bool AssignedToJob { get; }
    public abstract bool HasExited { get; }
    public abstract string ResolvedFileName { get; }
    public abstract IReadOnlyList<string> ResolvedArguments { get; }
    public abstract Stream? StandardInput { get; }
    public abstract Stream? StandardOutput { get; }
    public abstract Stream? StandardError { get; }

    public abstract bool TryGetExitCode(out int exitCode);
    public abstract Task WaitForExitAsync(CancellationToken ct = default);
    public abstract void KillTree();
    public abstract void Dispose();
}

/// <summary>
/// Cross-platform supervisor abstraction for spawning child processes bound to an OS process-tree lifecycle boundary.
/// </summary>
public interface IProcessSupervisor
{
    SupervisedProcessHandle Start(ProcessLaunchSpec spec);
}

public sealed record CmdShimResolution(
    string FileName,
    IReadOnlyList<string> Arguments,
    bool WasResolved,
    string? OriginalShimPath = null);

/// <summary>
/// Safely resolves Windows <c>.cmd</c>/<c>.bat</c> npm shims directly to <c>node.exe</c> + JS entrypoint
/// without invoking <c>cmd.exe</c>, rejecting path traversal and shell metacharacter injection.
/// </summary>
public static class CmdShimResolver
{
    private const int MaxShimFileBytes = 64 * 1024;

    private static readonly char[] ForbiddenFileNameChars =
    [
        '\0', '\r', '\n', '&', '|', ';', '<', '>', '^', '"', '\'', '`'
    ];

    private static readonly char[] ForbiddenRelativeScriptChars =
    [
        '\0', '\r', '\n', '&', '|', ';', '<', '>', '^', '%', '!', '"', '\'', '`', '(', ')', '$'
    ];

    public static CmdShimResolution Resolve(
        string fileName,
        IReadOnlyList<string> args,
        Func<string, string?>? pathLookup = null)
    {
        ArgumentNullException.ThrowIfNull(args);

        if (string.IsNullOrWhiteSpace(fileName) || !OperatingSystem.IsWindows())
        {
            return new CmdShimResolution(fileName, args, WasResolved: false);
        }

        var trimmedName = fileName.Trim();
        if (trimmedName.IndexOfAny(ForbiddenFileNameChars) >= 0)
        {
            return new CmdShimResolution(fileName, args, WasResolved: false);
        }

        var shimPath = FindShimPath(trimmedName, pathLookup);
        if (string.IsNullOrWhiteSpace(shimPath) || !File.Exists(shimPath))
        {
            return new CmdShimResolution(fileName, args, WasResolved: false);
        }

        string canonicalShimPath;
        string shimDirectory;
        try
        {
            var info = new FileInfo(shimPath);
            if (info.Length > MaxShimFileBytes)
            {
                return new CmdShimResolution(fileName, args, WasResolved: false);
            }

            canonicalShimPath = PathKey.Normalize(shimPath);
            var parent = Path.GetDirectoryName(canonicalShimPath);
            if (string.IsNullOrWhiteSpace(parent))
            {
                return new CmdShimResolution(fileName, args, WasResolved: false);
            }

            shimDirectory = PathKey.Normalize(parent);
        }
        catch
        {
            return new CmdShimResolution(fileName, args, WasResolved: false);
        }

        string content;
        try
        {
            content = File.ReadAllText(canonicalShimPath, Encoding.UTF8);
        }
        catch
        {
            return new CmdShimResolution(fileName, args, WasResolved: false);
        }

        if (!TryExtractNodeScriptFromShim(content, shimDirectory, out var relativeScriptPath))
        {
            return new CmdShimResolution(fileName, args, WasResolved: false);
        }

        if (!TryResolveSafeScriptPath(shimDirectory, relativeScriptPath, out var resolvedScriptPath))
        {
            return new CmdShimResolution(fileName, args, WasResolved: false);
        }

        var nodeExe = ResolveNodeExecutable(shimDirectory, pathLookup);
        if (string.IsNullOrWhiteSpace(nodeExe))
        {
            return new CmdShimResolution(fileName, args, WasResolved: false);
        }

        var resolvedArgs = new List<string>(args.Count + 1) { resolvedScriptPath };
        foreach (var arg in args)
        {
            resolvedArgs.Add(arg);
        }

        return new CmdShimResolution(
            nodeExe,
            resolvedArgs,
            WasResolved: true,
            OriginalShimPath: canonicalShimPath);
    }

    private static string? FindShimPath(string fileName, Func<string, string?>? pathLookup)
    {
        var ext = Path.GetExtension(fileName);
        var isExplicitShimExt = string.Equals(ext, ".cmd", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ext, ".bat", StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrEmpty(ext) && !isExplicitShimExt)
        {
            return null;
        }

        var hasSeparator = fileName.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0
            || Path.IsPathRooted(fileName);

        if (hasSeparator)
        {
            if (isExplicitShimExt)
            {
                return File.Exists(fileName) ? fileName : null;
            }

            if (File.Exists(fileName + ".exe") || File.Exists(fileName + ".com"))
            {
                return null;
            }

            if (File.Exists(fileName + ".cmd"))
            {
                return fileName + ".cmd";
            }

            if (File.Exists(fileName + ".bat"))
            {
                return fileName + ".bat";
            }

            return null;
        }

        if (pathLookup is not null)
        {
            var direct = pathLookup(fileName);
            if (!string.IsNullOrWhiteSpace(direct))
            {
                var directExt = Path.GetExtension(direct);
                return string.Equals(directExt, ".cmd", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(directExt, ".bat", StringComparison.OrdinalIgnoreCase)
                    ? direct
                    : null;
            }

            if (!isExplicitShimExt)
            {
                var cmdCandidate = pathLookup(fileName + ".cmd");
                if (!string.IsNullOrWhiteSpace(cmdCandidate))
                {
                    return cmdCandidate;
                }

                var batCandidate = pathLookup(fileName + ".bat");
                if (!string.IsNullOrWhiteSpace(batCandidate))
                {
                    return batCandidate;
                }
            }

            return null;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return null;
        }

        foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dir = rawDir.Trim('"');
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }

            if (isExplicitShimExt)
            {
                var candidate = Path.Combine(dir, fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
                continue;
            }

            if (File.Exists(Path.Combine(dir, fileName + ".com")) ||
                File.Exists(Path.Combine(dir, fileName + ".exe")))
            {
                return null;
            }

            var cmdPath = Path.Combine(dir, fileName + ".cmd");
            if (File.Exists(cmdPath))
            {
                return cmdPath;
            }

            var batPath = Path.Combine(dir, fileName + ".bat");
            if (File.Exists(batPath))
            {
                return batPath;
            }
        }

        return null;
    }

    private static bool TryExtractNodeScriptFromShim(string content, string shimDirectory, out string relativeScriptPath)
    {
        relativeScriptPath = string.Empty;
        string? candidateScript = null;

        var lines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }

            // Skip standard npm/batch boilerplate lines, but fail closed if an unknown executable/command appears.
            if (IsBenignNpmBoilerplateLine(line))
            {
                continue;
            }

            if (TryMatchNodeInvokeSegment(line, out var extractedScript))
            {
                if (candidateScript is null)
                {
                    candidateScript = extractedScript;
                }
                else if (!string.Equals(candidateScript, extractedScript, StringComparison.OrdinalIgnoreCase))
                {
                    // Multiple differing invocations in one .cmd are treated as custom scripts -> do not rewrite.
                    return false;
                }

                continue;
            }

            // Unknown non-boilerplate command line in .cmd -> fail closed and fall back to original .cmd.
            return false;
        }

        if (string.IsNullOrWhiteSpace(candidateScript))
        {
            return false;
        }

        // Normalize %~dp0\ or %dp0%\ prefix and verify no unsafe characters remain.
        var stripped = StripDp0Prefix(candidateScript);
        if (stripped is null)
        {
            return false;
        }

        relativeScriptPath = stripped;
        return !string.IsNullOrWhiteSpace(relativeScriptPath);
    }

    private static bool IsBenignNpmBoilerplateLine(string line)
    {
        if (line.StartsWith("::", StringComparison.Ordinal) ||
            line.StartsWith("REM ", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("@REM ", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith(":", StringComparison.Ordinal))
        {
            return true;
        }

        var normalized = line.TrimStart('@').Trim();
        return normalized.Equals("ECHO off", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("ECHO on", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("SETLOCAL", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("ENDLOCAL", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("EXIT /b", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("GOTO ", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("CALL :find_dp0", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("SET dp0=%~dp0", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("SET \"_prog=", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("SET _prog=", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("SET PATHEXT=", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("IF EXIST \"%dp0%\\node.exe\"", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("IF EXIST \"%~dp0\\node.exe\"", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals(") ELSE (", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("ELSE (", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals(")", StringComparison.Ordinal);
    }

    private static bool TryMatchNodeInvokeSegment(string line, out string scriptToken)
    {
        scriptToken = string.Empty;

        // Strip known npm endLocal wrapper prefix:
        // endLocal & goto #_undefined_# 2>NUL || title %COMSPEC% & "%_prog%"  "%dp0%\..." %*
        var segment = line.TrimStart('@').Trim();
        const string npmPrefixMarker = "title %COMSPEC% &";
        var markerIndex = segment.IndexOf(npmPrefixMarker, StringComparison.OrdinalIgnoreCase);
        if (markerIndex >= 0)
        {
            var before = segment[..markerIndex].Trim();
            if (!before.StartsWith("endLocal", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            segment = segment[(markerIndex + npmPrefixMarker.Length)..].Trim();
        }

        var tokens = TokenizeCmdInvocation(segment);
        if (tokens is null || tokens.Count < 2)
        {
            return false;
        }

        var nodeToken = tokens[0];
        if (!IsAllowedNodeToken(nodeToken))
        {
            return false;
        }

        // Remaining tokens must be: <script> [optional %* or "%*"]
        if (tokens.Count == 2)
        {
            scriptToken = tokens[1];
            return true;
        }

        if (tokens.Count == 3 &&
            (string.Equals(tokens[2], "%*", StringComparison.Ordinal) ||
             string.Equals(tokens[2], "\"%*\"", StringComparison.Ordinal)))
        {
            scriptToken = tokens[1];
            return true;
        }

        return false;
    }

    private static List<string>? TokenizeCmdInvocation(string segment)
    {
        var tokens = new List<string>();
        var i = 0;

        while (i < segment.Length)
        {
            while (i < segment.Length && char.IsWhiteSpace(segment[i]))
            {
                i++;
            }

            if (i >= segment.Length)
            {
                break;
            }

            if (segment[i] == '"')
            {
                i++;
                var start = i;
                while (i < segment.Length && segment[i] != '"')
                {
                    if (IsDisallowedBatchOperator(segment[i]))
                    {
                        return null;
                    }
                    i++;
                }

                if (i >= segment.Length)
                {
                    return null;
                }

                tokens.Add(segment[start..i]);
                i++; // skip closing quote
            }
            else
            {
                var start = i;
                while (i < segment.Length && !char.IsWhiteSpace(segment[i]))
                {
                    if (IsDisallowedBatchOperator(segment[i]) || segment[i] == '"')
                    {
                        return null;
                    }
                    i++;
                }

                tokens.Add(segment[start..i]);
            }
        }

        return tokens;
    }

    private static bool IsDisallowedBatchOperator(char ch)
        => ch is '&' or '|' or ';' or '<' or '>' or '^' or '`' or '\r' or '\n' or '\0';

    private static bool IsAllowedNodeToken(string token)
        => string.Equals(token, "%_prog%", StringComparison.OrdinalIgnoreCase)
        || string.Equals(token, "%~dp0\\node.exe", StringComparison.OrdinalIgnoreCase)
        || string.Equals(token, "%~dp0/node.exe", StringComparison.OrdinalIgnoreCase)
        || string.Equals(token, "%dp0%\\node.exe", StringComparison.OrdinalIgnoreCase)
        || string.Equals(token, "%dp0%/node.exe", StringComparison.OrdinalIgnoreCase)
        || string.Equals(token, "node", StringComparison.OrdinalIgnoreCase)
        || string.Equals(token, "node.exe", StringComparison.OrdinalIgnoreCase);

    private static string? StripDp0Prefix(string rawScriptToken)
    {
        string? remainder = null;
        if (rawScriptToken.StartsWith(@"%~dp0\", StringComparison.OrdinalIgnoreCase) ||
            rawScriptToken.StartsWith("%~dp0/", StringComparison.OrdinalIgnoreCase))
        {
            remainder = rawScriptToken[6..];
        }
        else if (rawScriptToken.StartsWith(@"%dp0%\", StringComparison.OrdinalIgnoreCase) ||
                 rawScriptToken.StartsWith("%dp0%/", StringComparison.OrdinalIgnoreCase))
        {
            remainder = rawScriptToken[6..];
        }

        if (string.IsNullOrWhiteSpace(remainder))
        {
            return null;
        }

        if (remainder.IndexOfAny(ForbiddenRelativeScriptChars) >= 0)
        {
            return null;
        }

        var normalizedRel = remainder.Replace('/', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(normalizedRel))
        {
            return null;
        }

        var ext = Path.GetExtension(normalizedRel);
        if (!string.Equals(ext, ".js", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(ext, ".mjs", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(ext, ".cjs", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return normalizedRel;
    }

    private static bool TryResolveSafeScriptPath(
        string shimDirectory,
        string relativeScriptPath,
        out string resolvedScriptPath)
    {
        resolvedScriptPath = string.Empty;
        try
        {
            var combined = Path.Combine(shimDirectory, relativeScriptPath);
            resolvedScriptPath = PathKey.Normalize(combined);
            if (!PathKey.IsInsideDirectory(shimDirectory, resolvedScriptPath))
            {
                resolvedScriptPath = string.Empty;
                return false;
            }

            if (!File.Exists(resolvedScriptPath))
            {
                resolvedScriptPath = string.Empty;
                return false;
            }

            return true;
        }
        catch
        {
            resolvedScriptPath = string.Empty;
            return false;
        }
    }

    private static string? ResolveNodeExecutable(string shimDirectory, Func<string, string?>? pathLookup)
    {
        var localNode = Path.Combine(shimDirectory, "node.exe");
        if (File.Exists(localNode))
        {
            return PathKey.Normalize(localNode);
        }

        if (pathLookup is not null)
        {
            var lookedUp = pathLookup("node.exe") ?? pathLookup("node");
            if (!string.IsNullOrWhiteSpace(lookedUp) && File.Exists(lookedUp))
            {
                return PathKey.Normalize(lookedUp);
            }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return null;
        }

        foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dir = rawDir.Trim('"');
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }

            var candidate = Path.Combine(dir, "node.exe");
            if (File.Exists(candidate))
            {
                return PathKey.Normalize(candidate);
            }
        }

        return null;
    }
}
