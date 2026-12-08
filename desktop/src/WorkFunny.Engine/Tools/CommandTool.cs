using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using WorkFunny.Contracts.Dto;

namespace WorkFunny.Engine.Tools;

public sealed record CommandResult(
    int ExitCode,
    string Output,
    bool TimedOut,
    bool Truncated,
    SandboxExecutionDiagnostic? SandboxDiagnostic = null);

/// <summary>
/// Asynchronous PowerShell/CMD command runner with streaming stdout/stderr progress and timeout kill.
/// </summary>
public sealed class CommandTool
{
    public const int MaxOutputChars = 20 * 1024 * 1024;
    private const string WindowsUtf8Preamble =
        "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; $OutputEncoding = [System.Text.Encoding]::UTF8; ";
    private const uint ThreadTerminate = 0x0001;

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenThread(
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwThreadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CancelSynchronousIo(IntPtr hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    private sealed class PipePumpState
    {
        public IntPtr ThreadHandle;
    }

    private readonly WindowsSandboxRunner _sandboxRunner;

    public CommandTool()
        : this(new WindowsSandboxRunner())
    {
    }

    internal CommandTool(WindowsSandboxRunner sandboxRunner)
    {
        _sandboxRunner = sandboxRunner ?? throw new ArgumentNullException(nameof(sandboxRunner));
    }

    public static bool ApplyEgressProxyEnvironment(ProcessStartInfo psi, SandboxExecutionOptions? sandboxOptions)
    {
        ArgumentNullException.ThrowIfNull(psi);

        if (sandboxOptions?.EnableEgressProxy != true || string.IsNullOrWhiteSpace(sandboxOptions.ProxyUrl))
        {
            return false;
        }

        var proxyUrl = sandboxOptions.ProxyUrl.Trim();
        var env = psi.Environment;

        RemoveCaseVariants(env, "HTTP_PROXY");
        RemoveCaseVariants(env, "HTTPS_PROXY");
        RemoveCaseVariants(env, "ALL_PROXY");
        RemoveCaseVariants(env, "NO_PROXY");

        env["HTTP_PROXY"] = proxyUrl;
        env["HTTPS_PROXY"] = proxyUrl;
        env["ALL_PROXY"] = proxyUrl;
        env["http_proxy"] = proxyUrl;
        env["https_proxy"] = proxyUrl;
        env["all_proxy"] = proxyUrl;
        env["NO_PROXY"] = string.Empty;
        env["no_proxy"] = string.Empty;

        return true;
    }

    public async Task<CommandResult> RunAsync(
        string workspaceRoot,
        string command,
        Action<string>? onProgress = null,
        int timeoutSeconds = 60,
        CancellationToken ct = default,
        IReadOnlyCollection<string>? envAllowlist = null,
        SandboxExecutionOptions? sandboxOptions = null)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            throw new ArgumentException("Command is required.", nameof(command));
        }

        var hasValidWorkspace = Directory.Exists(workspaceRoot);
        var workingDir = hasValidWorkspace
            ? Path.GetFullPath(workspaceRoot)
            : Directory.GetCurrentDirectory();

        var isWindows = OperatingSystem.IsWindows();
        var effectiveCommand = isWindows && !command.TrimStart().StartsWith("[Console]::OutputEncoding", StringComparison.OrdinalIgnoreCase)
            ? WindowsUtf8Preamble + command
            : command;

        var psi = new ProcessStartInfo
        {
            FileName = isWindows ? "powershell.exe" : ResolvePosixShellPath(),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = workingDir,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (isWindows)
        {
            psi.ArgumentList.Add("-NoLogo");
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(effectiveCommand);
        }
        else
        {
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(effectiveCommand);
        }

        var proxyInjected = ApplyEgressProxyEnvironment(psi, sandboxOptions);
        var effectiveAllowlist = envAllowlist ?? sandboxOptions?.EnvAllowlist;
        var scrubWorkspace = hasValidWorkspace ? workingDir : null;
        var scrubResult = EnvironmentScrubber.Scrub(psi, scrubWorkspace, effectiveAllowlist);

        if (isWindows && sandboxOptions?.EnableRestrictedToken == true)
        {
            return await _sandboxRunner.RunAsync(
                psi,
                scrubWorkspace,
                sandboxOptions,
                onProgress,
                timeoutSeconds,
                ct).ConfigureAwait(false);
        }

        var jobMemory = sandboxOptions?.JobMemoryLimitBytes > 0
            ? sandboxOptions.JobMemoryLimitBytes
            : WindowsJobObject.DefaultJobMemoryLimitBytes;
        var activeLimit = sandboxOptions?.ActiveProcessLimit > 0
            ? sandboxOptions.ActiveProcessLimit
            : WindowsJobObject.DefaultActiveProcessLimit;

        using var jobObject = new WindowsJobObject(jobMemory, activeLimit);
        bool jobAttached;
        CapturedProcessOutput captured;

        if (isWindows)
        {
            using var supervised = jobObject.StartProcess(psi, ownsJob: false);
            jobAttached = supervised.AssignedToJob;
            using var stdoutReader = new StreamReader(
                supervised.StandardOutput ?? Stream.Null,
                psi.StandardOutputEncoding ?? Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true);
            using var stderrReader = new StreamReader(
                supervised.StandardError ?? Stream.Null,
                psi.StandardErrorEncoding ?? Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true);

            captured = await ExecuteAndDrainPipesAsync(
                standardOutput: stdoutReader,
                standardError: stderrReader,
                waitForExitAsync: supervised.WaitForExitAsync,
                getExitCode: () => supervised.TryGetExitCode(out var code) ? code : -1,
                killTree: () =>
                {
                    try { supervised.KillTree(); } catch { }
                    try { jobObject.Dispose(); } catch { }
                },
                reclaimPostExitDescendants: () =>
                {
                    try { jobObject.Dispose(); } catch { }
                },
                onProgress: onProgress,
                timeoutSeconds: timeoutSeconds,
                ct: ct).ConfigureAwait(false);
        }
        else
        {
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start shell process.");
            jobAttached = jobObject.AssignProcess(proc);

            captured = await ExecuteAndDrainPipesAsync(
                standardOutput: proc.StandardOutput,
                standardError: proc.StandardError,
                waitForExitAsync: proc.WaitForExitAsync,
                getExitCode: () => proc.HasExited ? proc.ExitCode : -1,
                killTree: () =>
                {
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                    try { jobObject.Dispose(); } catch { }
                },
                reclaimPostExitDescendants: () =>
                {
                    try { jobObject.Dispose(); } catch { }
                },
                onProgress: onProgress,
                timeoutSeconds: timeoutSeconds,
                ct: ct).ConfigureAwait(false);
        }

        var diagnostic = sandboxOptions is null
            ? null
            : new SandboxExecutionDiagnostic(
                SandboxRequested: sandboxOptions.EnableRestrictedToken,
                TokenRestricted: false,
                LowIntegrityApplied: false,
                JobObjectAttached: jobAttached,
                EgressProxyInjected: proxyInjected,
                TempDirectory: scrubResult.TempDirectory,
                FallbackReason: sandboxOptions.EnableRestrictedToken && !isWindows
                    ? "OS sandbox restricted token is only supported on Windows."
                    : null,
                NativeErrorCode: null);

        return new CommandResult(captured.ExitCode, captured.Output, captured.TimedOut, captured.Truncated, diagnostic);
    }

    internal sealed record CapturedProcessOutput(
        int ExitCode,
        string Output,
        bool TimedOut,
        bool Truncated);

    internal static async Task<CapturedProcessOutput> ExecuteAndDrainPipesAsync(
        StreamReader standardOutput,
        StreamReader standardError,
        Func<CancellationToken, Task> waitForExitAsync,
        Func<int> getExitCode,
        Action killTree,
        Action? reclaimPostExitDescendants,
        Action<string>? onProgress,
        int timeoutSeconds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(standardOutput);
        ArgumentNullException.ThrowIfNull(standardError);
        ArgumentNullException.ThrowIfNull(waitForExitAsync);
        ArgumentNullException.ThrowIfNull(getExitCode);
        ArgumentNullException.ThrowIfNull(killTree);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 300)));

        using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var drainToken = drainCts.Token;

        var sb = new StringBuilder();
        var sync = new object();
        var truncated = false;
        var timedOut = false;

        void AppendLine(string line, string prefix)
        {
            var formatted = string.IsNullOrEmpty(prefix) ? line : $"{prefix}{line}";
            onProgress?.Invoke(formatted + "\n");

            lock (sync)
            {
                if (sb.Length < MaxOutputChars)
                {
                    var remaining = MaxOutputChars - sb.Length;
                    if (formatted.Length + 1 <= remaining)
                    {
                        sb.AppendLine(formatted);
                    }
                    else
                    {
                        sb.Append(formatted.AsSpan(0, Math.Max(0, remaining)));
                        truncated = true;
                    }
                }
                else
                {
                    truncated = true;
                }
            }
        }

        Task PumpWindowsLongRunning(StreamReader reader, string prefix, PipePumpState state)
        {
            return Task.Factory.StartNew(
                () =>
                {
                    try
                    {
                        if (drainToken.IsCancellationRequested)
                        {
                            return;
                        }

                        var hThread = OpenThread(ThreadTerminate, false, GetCurrentThreadId());
                        if (hThread != IntPtr.Zero)
                        {
                            Interlocked.Exchange(ref state.ThreadHandle, hThread);
                        }

                        while (!drainToken.IsCancellationRequested)
                        {
                            var line = reader.ReadLine();
                            if (line is null)
                            {
                                break;
                            }

                            AppendLine(line, prefix);
                        }
                    }
                    catch (OperationCanceledException) when (drainToken.IsCancellationRequested)
                    {
                        // Expected when post-exit drain or caller cancellation aborts a blocked pipe read.
                    }
                    catch (IOException)
                    {
                        // Expected when pipe handles close or CancelSynchronousIo aborts synchronous ReadFile.
                    }
                    catch (ObjectDisposedException)
                    {
                        // Expected when StreamReader is disposed to unblock a stuck pipe read.
                    }
                    catch (DecoderFallbackException)
                    {
                        // Expected when an aborted pipe read truncates a multi-byte UTF-8 sequence.
                    }
                    finally
                    {
                        var handleToClose = Interlocked.Exchange(ref state.ThreadHandle, IntPtr.Zero);
                        if (handleToClose != IntPtr.Zero)
                        {
                            CloseHandle(handleToClose);
                        }
                    }
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }

        async Task PumpAsync(StreamReader reader, string prefix)
        {
            try
            {
                while (true)
                {
                    var line = await reader.ReadLineAsync(drainToken).ConfigureAwait(false);
                    if (line is null)
                    {
                        break;
                    }

                    AppendLine(line, prefix);
                }
            }
            catch (OperationCanceledException) when (drainToken.IsCancellationRequested)
            {
                // Expected when post-exit drain or caller cancellation aborts a blocked pipe read.
            }
            catch (IOException)
            {
                // Expected when pipe handles close during post-exit cleanup.
            }
            catch (ObjectDisposedException)
            {
                // Expected when StreamReader is disposed to unblock a stuck pipe read.
            }
            catch (DecoderFallbackException)
            {
                // Expected when an aborted pipe read truncates a multi-byte UTF-8 sequence.
            }
        }

        var outState = new PipePumpState();
        var errState = new PipePumpState();
        var isWindows = OperatingSystem.IsWindows();
        var outTask = isWindows
            ? PumpWindowsLongRunning(standardOutput, string.Empty, outState)
            : PumpAsync(standardOutput, string.Empty);
        var errTask = isWindows
            ? PumpWindowsLongRunning(standardError, "[stderr] ", errState)
            : PumpAsync(standardError, "[stderr] ");
        var allPipesTask = Task.WhenAll(outTask, errTask);

        var exitCode = -1;

        try
        {
            await waitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            exitCode = getExitCode();
        }
        catch (OperationCanceledException)
        {
            try { killTree(); } catch { }

            if (ct.IsCancellationRequested)
            {
                try { drainCts.Cancel(); } catch { }
                CancelAndClosePipeThread(outState);
                CancelAndClosePipeThread(errState);
                DisposeReaderSafely(standardOutput);
                DisposeReaderSafely(standardError);
                await AwaitBoundedDrainAsync(allPipesTask, drainGraceMs: 250).ConfigureAwait(false);
                ObserveTaskFaults(outTask);
                ObserveTaskFaults(errTask);
                throw;
            }

            timedOut = true;
            exitCode = getExitCode();
        }

        if (!timedOut)
        {
            // Wait briefly for already-buffered pipe output to drain once the root process exits.
            if (!await AwaitBoundedDrainAsync(allPipesTask, drainGraceMs: 500).ConfigureAwait(false)
                && reclaimPostExitDescendants is not null)
            {
                // Reclaim orphaned descendants holding inherited pipe write handles, then wait briefly again.
                try { reclaimPostExitDescendants(); } catch { }
                await AwaitBoundedDrainAsync(allPipesTask, drainGraceMs: 500).ConfigureAwait(false);
            }
        }
        else
        {
            await AwaitBoundedDrainAsync(allPipesTask, drainGraceMs: 150).ConfigureAwait(false);
        }

        if (!allPipesTask.IsCompleted)
        {
            // Still blocked (e.g., non-Windows or unattached nested job): cancel drain and close readers
            // without marking timedOut when the root process already exited cleanly.
            try { drainCts.Cancel(); } catch { }
            CancelAndClosePipeThread(outState);
            CancelAndClosePipeThread(errState);
            DisposeReaderSafely(standardOutput);
            DisposeReaderSafely(standardError);
            await AwaitBoundedDrainAsync(allPipesTask, drainGraceMs: 250).ConfigureAwait(false);
        }

        ObserveTaskFaults(outTask);
        ObserveTaskFaults(errTask);

        var output = sb.ToString().TrimEnd();
        if (truncated)
        {
            output += "\n... (output truncated at 20 MB safety ceiling)";
        }

        return new CapturedProcessOutput(exitCode, output, timedOut, truncated);
    }

    private static async Task<bool> AwaitBoundedDrainAsync(Task allPipesTask, int drainGraceMs)
    {
        if (allPipesTask.IsCompleted)
        {
            await allPipesTask.ConfigureAwait(false);
            return true;
        }

        var completed = await Task.WhenAny(allPipesTask, Task.Delay(drainGraceMs)).ConfigureAwait(false);
        if (ReferenceEquals(completed, allPipesTask))
        {
            await allPipesTask.ConfigureAwait(false);
            return true;
        }

        return false;
    }

    private static void CancelAndClosePipeThread(PipePumpState state)
    {
        var handle = Interlocked.Exchange(ref state.ThreadHandle, IntPtr.Zero);
        if (handle != IntPtr.Zero)
        {
            try
            {
                CancelSynchronousIo(handle);
            }
            finally
            {
                CloseHandle(handle);
            }
        }
    }

    private static void DisposeReaderSafely(StreamReader reader)
    {
        try
        {
            reader.Dispose();
        }
        catch
        {
            // Best-effort pipe reader close.
        }
    }

    private static void ObserveTaskFaults(Task task)
    {
        if (!task.IsCompleted)
        {
            _ = task.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    internal static string ResolvePosixShellPath(Func<string, bool>? fileExists = null)
    {
        var exists = fileExists ?? File.Exists;
        if (exists("/bin/zsh"))
        {
            return "/bin/zsh";
        }

        if (exists("/bin/bash"))
        {
            return "/bin/bash";
        }

        return "/bin/sh";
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
