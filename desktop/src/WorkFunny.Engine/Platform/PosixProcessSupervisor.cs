using System.Diagnostics;
using System.Text;
using WorkFunny.Platform.Abstractions;

namespace WorkFunny.Engine.Platform;

/// <summary>
/// POSIX parent-exit watchdog supporting stdin EOF and parent-PID liveness monitoring
/// (abstracting <c>kqueue</c> <c>NOTE_EXIT</c> / <c>prctl</c> semantics where Windows
/// <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c> does not exist).
/// </summary>
public sealed class PosixParentExitWatchdog : IParentExitWatchdog
{
    private readonly Stream? _stdinStream;
    private readonly Func<int, bool> _isPidAlive;
    private readonly TimeSpan _pollInterval;
    private readonly Action? _onParentExit;
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource _exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _gate = new();

    private Task? _watchTask;
    private bool _started;
    private bool _disposed;
    private volatile bool _isParentAlive = true;

    public PosixParentExitWatchdog(
        ParentExitWatchdogKind kind,
        int parentProcessId,
        Stream? stdinStream = null,
        Func<int, bool>? isPidAlive = null,
        TimeSpan? pollInterval = null,
        Action? onParentExit = null)
    {
        if (parentProcessId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(parentProcessId), "Parent process ID must be positive.");
        }

        if (kind == ParentExitWatchdogKind.PosixStdinEof && stdinStream is null)
        {
            throw new ArgumentNullException(nameof(stdinStream), "Stdin stream is required for PosixStdinEof watchdog.");
        }

        Kind = kind;
        ParentProcessId = parentProcessId;
        _stdinStream = stdinStream;
        _isPidAlive = isPidAlive ?? DefaultIsProcessAlive;
        _pollInterval = pollInterval is { TotalMilliseconds: >= 10 }
            ? pollInterval.Value
            : TimeSpan.FromMilliseconds(250);
        _onParentExit = onParentExit;
    }

    public ParentExitWatchdogKind Kind { get; }
    public int ParentProcessId { get; }
    public bool IsParentAlive => _isParentAlive;

    public event Action? ParentExited;

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
            {
                return;
            }

            _started = true;
            _watchTask = Kind == ParentExitWatchdogKind.PosixStdinEof
                ? Task.Run(WatchStdinEofAsync)
                : Task.Run(WatchPidLivenessAsync);
        }
    }

    public Task WaitForParentExitAsync(CancellationToken ct = default)
        => _exitTcs.Task.WaitAsync(ct);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _cts.Cancel();
        _exitTcs.TrySetCanceled(_cts.Token);
        _cts.Dispose();
    }

    private async Task WatchStdinEofAsync()
    {
        var buffer = new byte[64];
        try
        {
            while (!_cts.IsCancellationRequested && _stdinStream is not null)
            {
                var bytesRead = await _stdinStream.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
                if (bytesRead == 0)
                {
                    SignalParentExit();
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Watchdog disposed cleanly.
        }
        catch (IOException)
        {
            SignalParentExit();
        }
        catch (ObjectDisposedException)
        {
            SignalParentExit();
        }
    }

    private async Task WatchPidLivenessAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                if (!_isPidAlive(ParentProcessId))
                {
                    SignalParentExit();
                    return;
                }

                await Task.Delay(_pollInterval, _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Watchdog disposed cleanly.
        }
    }

    private void SignalParentExit()
    {
        _isParentAlive = false;
        _exitTcs.TrySetResult();
        _onParentExit?.Invoke();
        ParentExited?.Invoke();
    }

    private static bool DefaultIsProcessAlive(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}

/// <summary>
/// Cross-platform POSIX <see cref="IProcessSupervisor"/> implementation for macOS/Linux.
/// Manages process-tree termination via <see cref="Process.Kill(bool)"/> and optional
/// <see cref="PosixParentExitWatchdog"/> lifecycle monitoring.
/// </summary>
public sealed class PosixProcessSupervisor : IProcessSupervisor
{
    public SupervisedProcessHandle Start(ProcessLaunchSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentException.ThrowIfNullOrWhiteSpace(spec.FileName);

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

        if (spec.RedirectStandardOutput)
        {
            psi.StandardOutputEncoding = Encoding.UTF8;
        }

        if (spec.RedirectStandardError)
        {
            psi.StandardErrorEncoding = Encoding.UTF8;
        }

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
            ?? throw new InvalidOperationException($"Failed to start process '{spec.FileName}'.");

        PosixParentExitWatchdog? watchdog = null;
        if (spec.WatchdogOptions is { PreferredKind: not ParentExitWatchdogKind.None } wdOpts)
        {
            var parentPid = wdOpts.ParentProcessId ?? Environment.ProcessId;
            var kind = wdOpts.PreferredKind == ParentExitWatchdogKind.PosixStdinEof
                ? ParentExitWatchdogKind.PosixPollPid
                : wdOpts.PreferredKind;

            watchdog = new PosixParentExitWatchdog(
                kind,
                parentPid,
                pollInterval: wdOpts.PollInterval,
                onParentExit: wdOpts.TerminateProcessGroupOnParentExit
                    ? () => TryKillProcessTree(process)
                    : null);
            watchdog.Start();
        }

        return new PosixSupervisedProcessHandle(process, spec.FileName, spec.Arguments, watchdog);
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Ignore races during process exit.
        }
    }

    private sealed class PosixSupervisedProcessHandle : SupervisedProcessHandle
    {
        private readonly Process _process;
        private readonly PosixParentExitWatchdog? _watchdog;
        private bool _disposed;

        public PosixSupervisedProcessHandle(
            Process process,
            string resolvedFileName,
            IReadOnlyList<string> resolvedArguments,
            PosixParentExitWatchdog? watchdog)
        {
            _process = process;
            ResolvedFileName = resolvedFileName;
            ResolvedArguments = resolvedArguments;
            _watchdog = watchdog;
        }

        public override int ProcessId => _process.Id;
        public override bool AssignedToJob => false;
        public override bool HasExited => _process.HasExited;
        public override string ResolvedFileName { get; }
        public override IReadOnlyList<string> ResolvedArguments { get; }
        public override Stream? StandardInput => _process.StartInfo.RedirectStandardInput ? _process.StandardInput.BaseStream : null;
        public override Stream? StandardOutput => _process.StartInfo.RedirectStandardOutput ? _process.StandardOutput.BaseStream : null;
        public override Stream? StandardError => _process.StartInfo.RedirectStandardError ? _process.StandardError.BaseStream : null;

        public override bool TryGetExitCode(out int exitCode)
        {
            if (!_process.HasExited)
            {
                exitCode = 0;
                return false;
            }

            exitCode = _process.ExitCode;
            return true;
        }

        public override Task WaitForExitAsync(CancellationToken ct = default)
            => _process.WaitForExitAsync(ct);

        public override void KillTree()
            => TryKillProcessTree(_process);

        public override void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _watchdog?.Dispose();
            _process.Dispose();
        }
    }
}
