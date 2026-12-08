using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using WorkFunny.Contracts.Dto;

namespace WorkFunny.Engine.Tools;

public sealed record BackgroundStartRequest(
    string Command,
    string? WorkspaceRoot = null,
    string? ReadyPattern = null,
    int? ReadyPort = null,
    int ReadyTimeoutMs = 5000,
    long JobMemoryLimitBytes = WindowsJobObject.DefaultJobMemoryLimitBytes,
    IReadOnlyCollection<string>? EnvAllowlist = null,
    SandboxExecutionOptions? SandboxOptions = null);

public sealed record BackgroundStartResult(
    string ProcessId,
    int? Pid,
    bool Ready,
    string InitialOutput,
    long NextOffset,
    bool IsRunning,
    int? ExitCode,
    string TempDirectory,
    SandboxExecutionDiagnostic? SandboxDiagnostic = null);

public sealed record BackgroundOutputChunk(
    string ProcessId,
    string Output,
    long FromOffset,
    long NextOffset,
    long DroppedBeforeOffset,
    bool WasTruncated,
    bool IsRunning,
    int? ExitCode);

public sealed record BackgroundProcessInfo(
    string ProcessId,
    int? Pid,
    string Command,
    string WorkingDirectory,
    bool IsRunning,
    int? ExitCode,
    DateTimeOffset StartedAt,
    DateTimeOffset? ExitedAt,
    long TotalOutputBytes,
    long DroppedBeforeOffset);

public sealed record BackgroundStopResult(
    string ProcessId,
    bool Found,
    bool Stopped,
    int? ExitCode,
    string RemainingOutput);

/// <summary>
/// Manages long-running background shell processes with Windows Job Object isolation,
/// environment secret scrubbing, UTF-8 PowerShell preamble, readiness probes,
/// and a thread-safe 128 KB circular output ring buffer per process.
/// </summary>
public sealed class BackgroundProcessManager : IDisposable
{
    public const int RingBufferCapacityBytes = 128 * 1024;
    public const int DefaultMaxConcurrentProcesses = 32;
    public const int DefaultMaxRetainedProcesses = 64;
    private const string WindowsUtf8Preamble =
        "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; $OutputEncoding = [System.Text.Encoding]::UTF8; ";

    private readonly ConcurrentDictionary<string, ManagedProcess> _processes = new(StringComparer.Ordinal);
    private readonly Lock _capacityGate = new();
    private readonly int _maxConcurrentProcesses;
    private readonly int _maxRetainedProcesses;
    private readonly WindowsSandboxRunner _sandboxRunner;
    private int _disposed;

    public BackgroundProcessManager()
        : this(DefaultMaxConcurrentProcesses, DefaultMaxRetainedProcesses, sandboxRunner: null)
    {
    }

    public BackgroundProcessManager(WindowsSandboxRunner? sandboxRunner)
        : this(DefaultMaxConcurrentProcesses, DefaultMaxRetainedProcesses, sandboxRunner)
    {
    }

    internal BackgroundProcessManager(
        int maxConcurrentProcesses,
        int maxRetainedProcesses,
        WindowsSandboxRunner? sandboxRunner = null)
    {
        if (maxConcurrentProcesses <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConcurrentProcesses), "Must be at least 1.");
        }

        if (maxRetainedProcesses < maxConcurrentProcesses)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxRetainedProcesses),
                "Max retained processes must be at least maxConcurrentProcesses.");
        }

        _maxConcurrentProcesses = maxConcurrentProcesses;
        _maxRetainedProcesses = maxRetainedProcesses;
        _sandboxRunner = sandboxRunner ?? new WindowsSandboxRunner();
    }

    public async Task<BackgroundStartResult> StartAsync(
        BackgroundStartRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (string.IsNullOrWhiteSpace(request.Command))
        {
            throw new ArgumentException("Command is required.", nameof(request));
        }

        if (request.ReadyPort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                "ReadyPort must be between 1 and 65535.");
        }

        Regex? readyRegex = null;
        if (!string.IsNullOrEmpty(request.ReadyPattern))
        {
            try
            {
                readyRegex = new Regex(
                    request.ReadyPattern,
                    RegexOptions.Compiled | RegexOptions.CultureInvariant,
                    TimeSpan.FromSeconds(2));
            }
            catch (ArgumentException ex)
            {
                throw new ArgumentException($"Invalid ReadyPattern regex: {ex.Message}", nameof(request), ex);
            }
        }

        var hasValidWorkspace = !string.IsNullOrWhiteSpace(request.WorkspaceRoot) && Directory.Exists(request.WorkspaceRoot);
        var workingDir = hasValidWorkspace
            ? Path.GetFullPath(request.WorkspaceRoot!)
            : Directory.GetCurrentDirectory();

        var isWindows = OperatingSystem.IsWindows();
        var effectiveCommand = isWindows
            && !request.Command.TrimStart().StartsWith("[Console]::OutputEncoding", StringComparison.OrdinalIgnoreCase)
            ? WindowsUtf8Preamble + request.Command
            : request.Command;

        var psi = new ProcessStartInfo
        {
            FileName = isWindows ? "powershell.exe" : "pwsh",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = workingDir,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-NoLogo");
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(effectiveCommand);

        CommandTool.ApplyEgressProxyEnvironment(psi, request.SandboxOptions);
        var scrubWorkspace = hasValidWorkspace ? workingDir : null;
        var effectiveAllowlist = request.EnvAllowlist ?? request.SandboxOptions?.EnvAllowlist;
        var scrubResult = EnvironmentScrubber.Scrub(psi, scrubWorkspace, effectiveAllowlist);

        WindowsJobObject? jobObject = null;
        Process? process = null;
        WindowsSandboxRunner.SandboxedProcessHandle? sandboxedHandle = null;
        ManagedProcess? managed = null;
        string? addedProcessId = null;
        try
        {
            int? pid = null;
            string processId;

            lock (_capacityGate)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                PruneExitedProcessesIfNeededLocked();

                var runningCount = _processes.Values.Count(m => !m.HasCompletedOutputAndExited);
                if (runningCount >= _maxConcurrentProcesses)
                {
                    throw new InvalidOperationException(
                        $"Maximum concurrent background processes limit ({_maxConcurrentProcesses}) reached.");
                }

                processId = $"bg_{Guid.NewGuid():N}"[..15];
                if (isWindows && request.SandboxOptions?.EnableRestrictedToken == true)
                {
                    sandboxedHandle = _sandboxRunner.StartSandboxedProcess(psi, scrubWorkspace, request.SandboxOptions);
                    pid = sandboxedHandle.Pid > 0 ? sandboxedHandle.Pid : null;
                    managed = new ManagedProcess(
                        processId,
                        pid,
                        request.Command,
                        workingDir,
                        sandboxedHandle,
                        RingBufferCapacityBytes);
                }
                else
                {
                    jobObject = new WindowsJobObject(jobMemoryLimitBytes: request.JobMemoryLimitBytes);
                    process = Process.Start(psi)
                        ?? throw new InvalidOperationException("Failed to start background shell process.");

                    jobObject.AssignProcess(process);

                    try
                    {
                        pid = process.Id;
                    }
                    catch (InvalidOperationException)
                    {
                        // Process may have exited immediately.
                    }

                    managed = new ManagedProcess(
                        processId,
                        pid,
                        request.Command,
                        workingDir,
                        process,
                        jobObject,
                        RingBufferCapacityBytes);
                }

                if (!_processes.TryAdd(processId, managed))
                {
                    managed.ForceCleanup();
                    managed = null;
                    throw new InvalidOperationException($"Duplicate background process ID '{processId}'.");
                }

                addedProcessId = processId;
            }

            managed.StartPumping();

            var ready = await WaitForReadinessAsync(
                managed,
                readyRegex,
                request.ReadyPort,
                Math.Max(0, request.ReadyTimeoutMs),
                ct).ConfigureAwait(false);

            var initialChunk = managed.ReadOutput(fromOffset: null);

            return new BackgroundStartResult(
                ProcessId: processId,
                Pid: pid,
                Ready: ready,
                InitialOutput: initialChunk.Output,
                NextOffset: initialChunk.NextOffset,
                IsRunning: initialChunk.IsRunning,
                ExitCode: initialChunk.ExitCode,
                TempDirectory: scrubResult.TempDirectory,
                SandboxDiagnostic: sandboxedHandle?.Diagnostic);
        }
        catch
        {
            if (addedProcessId is not null)
            {
                _processes.TryRemove(addedProcessId, out _);
            }

            if (managed is not null)
            {
                managed.ForceCleanup();
            }
            else
            {
                sandboxedHandle?.KillTree();
                sandboxedHandle?.Dispose();
                if (process is not null)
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
                        // Best effort cleanup on startup failure.
                    }

                    process.Dispose();
                }

                jobObject?.Dispose();
            }

            throw;
        }
    }

    public BackgroundOutputChunk ReadOutput(string processId, long? fromOffset = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (string.IsNullOrWhiteSpace(processId))
        {
            throw new ArgumentException("Process ID is required.", nameof(processId));
        }

        if (fromOffset is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(fromOffset), "Offset cannot be negative.");
        }

        if (!_processes.TryGetValue(processId, out var managed))
        {
            throw new KeyNotFoundException($"Background process '{processId}' was not found.");
        }

        return managed.ReadOutput(fromOffset);
    }

    public async Task<BackgroundStopResult> StopAsync(string processId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(processId))
        {
            throw new ArgumentException("Process ID is required.", nameof(processId));
        }

        if (!_processes.TryGetValue(processId, out var managed))
        {
            return new BackgroundStopResult(processId, Found: false, Stopped: false, ExitCode: null, RemainingOutput: string.Empty);
        }

        await managed.StopAsync(ct).ConfigureAwait(false);
        var remaining = managed.ReadOutput(fromOffset: null);
        return new BackgroundStopResult(
            ProcessId: processId,
            Found: true,
            Stopped: true,
            ExitCode: remaining.ExitCode,
            RemainingOutput: remaining.Output);
    }

    public IReadOnlyList<BackgroundProcessInfo> ListProcesses()
    {
        return _processes.Values
            .Select(m => m.GetInfo())
            .OrderBy(i => i.StartedAt)
            .ToList();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var managed in _processes.Values)
        {
            managed.ForceCleanup();
        }

        _processes.Clear();
    }

    private static async Task<bool> WaitForReadinessAsync(
        ManagedProcess managed,
        Regex? readyPattern,
        int? readyPort,
        int timeoutMs,
        CancellationToken ct)
    {
        if (readyPattern is null && readyPort is null)
        {
            // Yield briefly only if process exited immediately, otherwise return ready right away.
            return true;
        }

        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var patternOk = readyPattern is null || managed.MatchesPattern(readyPattern);
            var portOk = readyPort is null || await ProbeTcpPortAsync(readyPort.Value, ct).ConfigureAwait(false);

            if (patternOk && portOk)
            {
                return true;
            }

            if (managed.HasCompletedOutputAndExited)
            {
                // Final re-check after stream drain.
                patternOk = readyPattern is null || managed.MatchesPattern(readyPattern);
                portOk = readyPort is null || await ProbeTcpPortAsync(readyPort.Value, ct).ConfigureAwait(false);
                return patternOk && portOk;
            }

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                return false;
            }

            var waitStep = remaining < TimeSpan.FromMilliseconds(50)
                ? remaining
                : TimeSpan.FromMilliseconds(50);

            var signalTask = managed.WaitForOutputOrExitAsync();
            var delayTask = Task.Delay(waitStep, ct);
            await Task.WhenAny(signalTask, delayTask).ConfigureAwait(false);
        }
    }

    private void PruneExitedProcessesIfNeededLocked()
    {
        if (_processes.Count < _maxRetainedProcesses)
        {
            return;
        }

        var exitedCandidates = _processes
            .Where(kv => kv.Value.HasCompletedOutputAndExited)
            .Select(kv => (kv.Key, Managed: kv.Value, Info: kv.Value.GetInfo()))
            .OrderBy(x => x.Info.ExitedAt ?? x.Info.StartedAt)
            .ToList();

        foreach (var candidate in exitedCandidates)
        {
            if (_processes.Count < _maxRetainedProcesses)
            {
                break;
            }

            if (_processes.TryRemove(candidate.Key, out _))
            {
                candidate.Managed.ForceCleanup();
            }
        }
    }

    private static async Task<bool> ProbeTcpPortAsync(int port, CancellationToken ct)
    {
        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probeCts.CancelAfter(TimeSpan.FromMilliseconds(150));

        var ipv4Task = ProbeAddressAsync(IPAddress.Loopback, port, probeCts.Token);
        var ipv6Task = Socket.OSSupportsIPv6
            ? ProbeAddressAsync(IPAddress.IPv6Loopback, port, probeCts.Token)
            : Task.FromResult(false);

        var results = await Task.WhenAll(ipv4Task, ipv6Task).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return results[0] || results[1];
    }

    private static async Task<bool> ProbeAddressAsync(IPAddress address, int port, CancellationToken ct)
    {
        using var client = new TcpClient(address.AddressFamily);
        try
        {
            await client.ConnectAsync(address, port, ct).ConfigureAwait(false);
            return client.Connected;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private sealed class ManagedProcess
    {
        private readonly object _sync = new();
        private readonly byte[] _ringBuffer;
        private readonly int _capacity;
        private readonly Process? _process;
        private readonly WindowsJobObject? _jobObject;
        private readonly WindowsSandboxRunner.SandboxedProcessHandle? _sandboxedHandle;
        private readonly CancellationTokenSource _pumpCts = new();

        private long _totalBytesWritten;
        private long _readCursor;
        private bool _isRunning = true;
        private int? _exitCode;
        private DateTimeOffset? _exitedAt;
        private Task? _lifecycleTask;
        private int _handlesCleaned;
        private TaskCompletionSource _activitySignal = CreateSignal();

        public ManagedProcess(
            string processId,
            int? pid,
            string command,
            string workingDirectory,
            Process process,
            WindowsJobObject jobObject,
            int capacity)
        {
            ProcessId = processId;
            Pid = pid;
            Command = command;
            WorkingDirectory = workingDirectory;
            StartedAt = DateTimeOffset.UtcNow;
            _process = process;
            _jobObject = jobObject;
            _capacity = capacity;
            _ringBuffer = new byte[capacity];
        }

        public ManagedProcess(
            string processId,
            int? pid,
            string command,
            string workingDirectory,
            WindowsSandboxRunner.SandboxedProcessHandle sandboxedHandle,
            int capacity)
        {
            ProcessId = processId;
            Pid = pid;
            Command = command;
            WorkingDirectory = workingDirectory;
            StartedAt = DateTimeOffset.UtcNow;
            _sandboxedHandle = sandboxedHandle;
            _capacity = capacity;
            _ringBuffer = new byte[capacity];
        }

        public string ProcessId { get; }
        public int? Pid { get; }
        public string Command { get; }
        public string WorkingDirectory { get; }
        public DateTimeOffset StartedAt { get; }

        public bool HasCompletedOutputAndExited
        {
            get
            {
                lock (_sync)
                {
                    return !_isRunning;
                }
            }
        }

        public void StartPumping()
        {
            var outReader = _sandboxedHandle is not null ? _sandboxedHandle.StandardOutput : _process!.StandardOutput;
            var errReader = _sandboxedHandle is not null ? _sandboxedHandle.StandardError : _process!.StandardError;
            var outTask = PumpStreamAsync(outReader, isStderr: false, _pumpCts.Token);
            var errTask = PumpStreamAsync(errReader, isStderr: true, _pumpCts.Token);

            _lifecycleTask = Task.Run(async () =>
            {
                try
                {
                    await Task.WhenAll(outTask, errTask).ConfigureAwait(false);
                }
                catch
                {
                    // Stream pumping stops cleanly on cancel/disposal.
                }

                try
                {
                    if (_sandboxedHandle is not null)
                    {
                        await _sandboxedHandle.WaitForExitAsync(_pumpCts.Token).ConfigureAwait(false);
                    }
                    else if (_process is not null && !_process.HasExited)
                    {
                        await _process.WaitForExitAsync(_pumpCts.Token).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Process may be killed or disposed concurrently.
                }

                int? code = null;
                try
                {
                    if (_sandboxedHandle is not null)
                    {
                        if (_sandboxedHandle.TryGetExitCode(out var sCode))
                        {
                            code = sCode;
                        }
                    }
                    else if (_process is not null && _process.HasExited)
                    {
                        code = _process.ExitCode;
                    }
                }
                catch
                {
                    // Ignore if already disposed.
                }

                lock (_sync)
                {
                    _isRunning = false;
                    _exitCode = code ?? _exitCode;
                    _exitedAt ??= DateTimeOffset.UtcNow;
                    SignalActivityLocked();
                }

                // Reclaim OS kernel handles (Process, WindowsJobObject, SandboxedProcessHandle, CTS) immediately on natural exit.
                CleanupHandles();
            });
        }

        public Task WaitForOutputOrExitAsync()
        {
            lock (_sync)
            {
                return _activitySignal.Task;
            }
        }

        public bool MatchesPattern(Regex regex)
        {
            string snapshot;
            lock (_sync)
            {
                snapshot = DecodeWindowLocked(Math.Max(0L, _totalBytesWritten - _capacity), _totalBytesWritten);
            }

            return !string.IsNullOrEmpty(snapshot) && regex.IsMatch(snapshot);
        }

        public BackgroundOutputChunk ReadOutput(long? fromOffset)
        {
            lock (_sync)
            {
                var total = _totalBytesWritten;
                var droppedBefore = Math.Max(0L, total - _capacity);
                var requested = fromOffset ?? _readCursor;
                var wasTruncated = requested < droppedBefore;

                var start = Math.Clamp(requested, droppedBefore, total);
                if (start == droppedBefore && droppedBefore > 0)
                {
                    start = AlignToUtf8BoundaryLocked(start, total);
                }

                var output = DecodeWindowLocked(start, total);
                if (fromOffset is null)
                {
                    _readCursor = total;
                }

                return new BackgroundOutputChunk(
                    ProcessId: ProcessId,
                    Output: output,
                    FromOffset: start,
                    NextOffset: total,
                    DroppedBeforeOffset: droppedBefore,
                    WasTruncated: wasTruncated,
                    IsRunning: _isRunning,
                    ExitCode: _exitCode);
            }
        }

        public BackgroundProcessInfo GetInfo()
        {
            lock (_sync)
            {
                var droppedBefore = Math.Max(0L, _totalBytesWritten - _capacity);
                return new BackgroundProcessInfo(
                    ProcessId: ProcessId,
                    Pid: Pid,
                    Command: Command,
                    WorkingDirectory: WorkingDirectory,
                    IsRunning: _isRunning,
                    ExitCode: _exitCode,
                    StartedAt: StartedAt,
                    ExitedAt: _exitedAt,
                    TotalOutputBytes: _totalBytesWritten,
                    DroppedBeforeOffset: droppedBefore);
            }
        }

        private void TerminateUnderlyingProcess()
        {
            try
            {
                if (_sandboxedHandle is not null)
                {
                    _sandboxedHandle.KillTree();
                }
                else if (_process is not null && !_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Process may already have exited or been disposed.
            }
        }

        public async Task StopAsync(CancellationToken ct)
        {
            if (Volatile.Read(ref _handlesCleaned) != 0)
            {
                return;
            }

            TerminateUnderlyingProcess();

            if (_lifecycleTask is not null)
            {
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                waitCts.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    await _lifecycleTask.WaitAsync(waitCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // Cancel pump if process exit/drain timed out.
                }
            }

            try
            {
                await _pumpCts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Already cleaned up concurrently or via an earlier StopAsync call.
            }

            CleanupHandles();
        }

        public void ForceCleanup()
        {
            if (Volatile.Read(ref _handlesCleaned) != 0)
            {
                return;
            }

            TerminateUnderlyingProcess();

            try
            {
                _pumpCts.Cancel();
            }
            catch
            {
                // Ignore if already disposed.
            }

            if (_lifecycleTask is not null)
            {
                try
                {
                    _lifecycleTask.Wait(TimeSpan.FromMilliseconds(500));
                }
                catch
                {
                    // Bounded wait on synchronous Dispose.
                }
            }

            CleanupHandles();
        }

        private void CleanupHandles()
        {
            if (Interlocked.Exchange(ref _handlesCleaned, 1) != 0)
            {
                return;
            }

            int? finalExitCode = null;
            try
            {
                if (_sandboxedHandle is not null)
                {
                    if (_sandboxedHandle.TryGetExitCode(out var sCode))
                    {
                        finalExitCode = sCode;
                    }
                }
                else if (_process is not null && _process.HasExited)
                {
                    finalExitCode = _process.ExitCode;
                }
            }
            catch
            {
                // Ignore if process handle already closed.
            }

            lock (_sync)
            {
                _isRunning = false;
                _exitCode ??= finalExitCode ?? -1;
                _exitedAt ??= DateTimeOffset.UtcNow;
                SignalActivityLocked();
            }

            _sandboxedHandle?.Dispose();
            _jobObject?.Dispose();
            _process?.Dispose();
            _pumpCts.Dispose();
        }

        private async Task PumpStreamAsync(StreamReader reader, bool isStderr, CancellationToken ct)
        {
            var charBuf = new char[4096];
            var atLineStart = true;

            while (!ct.IsCancellationRequested)
            {
                int read;
                try
                {
                    read = await reader.ReadAsync(charBuf.AsMemory(), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (IOException)
                {
                    break;
                }

                if (read == 0)
                {
                    break;
                }

                string text;
                if (!isStderr)
                {
                    text = new string(charBuf, 0, read);
                }
                else
                {
                    var sb = new StringBuilder(read + 32);
                    for (var i = 0; i < read; i++)
                    {
                        var ch = charBuf[i];
                        if (atLineStart)
                        {
                            sb.Append("[stderr] ");
                            atLineStart = false;
                        }

                        sb.Append(ch);
                        if (ch == '\n')
                        {
                            atLineStart = true;
                        }
                    }

                    text = sb.ToString();
                }

                AppendText(text);
            }
        }

        private void AppendText(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            var bytes = Encoding.UTF8.GetBytes(text);
            if (bytes.Length == 0)
            {
                return;
            }

            lock (_sync)
            {
                var len = bytes.Length;
                if (len >= _capacity)
                {
                    var keepStart = len - _capacity;
                    var logicalStart = _totalBytesWritten + keepStart;
                    var ringPos = (int)(logicalStart % _capacity);
                    var firstChunk = _capacity - ringPos;

                    Array.Copy(bytes, keepStart, _ringBuffer, ringPos, firstChunk);
                    if (firstChunk < _capacity)
                    {
                        Array.Copy(bytes, keepStart + firstChunk, _ringBuffer, 0, _capacity - firstChunk);
                    }
                }
                else
                {
                    var ringPos = (int)(_totalBytesWritten % _capacity);
                    var firstChunk = Math.Min(len, _capacity - ringPos);
                    Array.Copy(bytes, 0, _ringBuffer, ringPos, firstChunk);
                    if (len > firstChunk)
                    {
                        Array.Copy(bytes, firstChunk, _ringBuffer, 0, len - firstChunk);
                    }
                }

                _totalBytesWritten += len;
                SignalActivityLocked();
            }
        }

        private long AlignToUtf8BoundaryLocked(long offset, long endOffset)
        {
            var current = offset;
            var skipped = 0;
            while (current < endOffset && skipped < 3)
            {
                var b = _ringBuffer[(int)(current % _capacity)];
                if ((b & 0b1100_0000) != 0b1000_0000)
                {
                    break;
                }

                current++;
                skipped++;
            }

            return current;
        }

        private string DecodeWindowLocked(long startOffset, long endOffset)
        {
            if (endOffset <= startOffset)
            {
                return string.Empty;
            }

            var count = checked((int)(endOffset - startOffset));
            var ringPos = (int)(startOffset % _capacity);
            var firstChunk = Math.Min(count, _capacity - ringPos);

            if (firstChunk == count)
            {
                return Encoding.UTF8.GetString(_ringBuffer, ringPos, count);
            }

            var temp = new byte[count];
            Array.Copy(_ringBuffer, ringPos, temp, 0, firstChunk);
            Array.Copy(_ringBuffer, 0, temp, firstChunk, count - firstChunk);
            return Encoding.UTF8.GetString(temp);
        }

        private void SignalActivityLocked()
        {
            var prev = _activitySignal;
            _activitySignal = CreateSignal();
            prev.TrySetResult();
        }

        private static TaskCompletionSource CreateSignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
