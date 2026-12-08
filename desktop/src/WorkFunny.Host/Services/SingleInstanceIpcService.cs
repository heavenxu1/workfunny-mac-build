using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using WorkFunny.Engine.Diagnostics;

namespace WorkFunny.Host.Services;

public sealed record SingleInstanceActivationMessage(
    string[] Args,
    string? WorkingDirectory,
    DateTimeOffset TimestampUtc);

public sealed record ClassifiedStartupArgs(
    IReadOnlyList<string> DeepLinks,
    IReadOnlyList<string> Paths);

/// <summary>
/// Manages single-instance mutex ownership and a current-user Named Pipe IPC server/client
/// started prior to WebView2 initialization.
/// </summary>
public sealed class SingleInstanceIpcService : IDisposable
{
    public const string DefaultMutexName = @"Local\WorkFunny.Desktop.SingleInstance";
    public const string DefaultPipeName = "WorkFunny.Desktop.SingleInstance.Ipc";
    public const int MaxMessageBytes = 64 * 1024;
    public static readonly TimeSpan DefaultConnectRetryBudget = TimeSpan.FromSeconds(4);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string _mutexName;
    private readonly string _pipeName;
    private readonly LocalDiagnosticLogger? _logger;
    private readonly Lock _lifecycleLock = new();

    private Mutex? _mutex;
    private bool _ownsMutex;
    private int _mutexOwnerThreadId;
    private CancellationTokenSource? _serverCts;
    private Task? _serverTask;
    private bool _disposed;

    public SingleInstanceIpcService(
        string? mutexName = null,
        string? pipeName = null,
        LocalDiagnosticLogger? logger = null)
    {
        _mutexName = string.IsNullOrWhiteSpace(mutexName) ? DefaultMutexName : mutexName;
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? DefaultPipeName : pipeName;
        _logger = logger;
    }

    public event Action<SingleInstanceActivationMessage>? ActivationReceived;

    public bool IsPrimaryInstance => _ownsMutex;

    /// <summary>
    /// Attempts to acquire the single-instance mutex without blocking.
    /// Recovers cleanly from <see cref="AbandonedMutexException"/> if a prior instance crashed.
    /// </summary>
    public bool TryAcquirePrimaryInstance(out bool wasAbandoned)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_lifecycleLock)
        {
            if (_ownsMutex)
            {
                wasAbandoned = false;
                return true;
            }

            wasAbandoned = false;
            var mutex = new Mutex(initiallyOwned: false, _mutexName);
            var acquired = false;
            try
            {
                try
                {
                    acquired = mutex.WaitOne(0, exitContext: false);
                }
                catch (AbandonedMutexException)
                {
                    // WaitOne still grants ownership to the calling thread when AbandonedMutexException is thrown.
                    wasAbandoned = true;
                    acquired = true;
                    _logger?.Warn("host.single_instance", "Recovered abandoned single-instance mutex", new { mutexName = _mutexName });
                }

                if (acquired)
                {
                    _mutex = mutex;
                    _ownsMutex = true;
                    _mutexOwnerThreadId = Environment.CurrentManagedThreadId;
                    return true;
                }

                mutex.Dispose();
                return false;
            }
            catch
            {
                if (!acquired)
                {
                    mutex.Dispose();
                }
                throw;
            }
        }
    }

    /// <summary>
    /// Starts the Named Pipe server on a background task. Call before WebView2 initialization.
    /// Creates the pipe handle synchronously so it is listening immediately upon return.
    /// </summary>
    public void StartServer()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_lifecycleLock)
        {
            if (_serverTask is not null)
            {
                return;
            }

            var server = CreateSecurePipeServer();
            _serverCts = new CancellationTokenSource();
            var ct = _serverCts.Token;
            _serverTask = Task.Run(() => RunServerLoopAsync(server, ct), ct);
        }
    }

    /// <summary>
    /// Forwards startup arguments to the running primary instance, retrying within the specified budget
    /// (defaults to 4 seconds, within the 3-5s window).
    /// </summary>
    public Task<bool> TryForwardArgsAsync(
        IEnumerable<string>? args,
        TimeSpan? retryBudget = null,
        CancellationToken cancellationToken = default)
    {
        var argArray = args?.Where(a => !string.IsNullOrWhiteSpace(a)).ToArray() ?? [];
        var message = new SingleInstanceActivationMessage(
            argArray,
            Environment.CurrentDirectory,
            DateTimeOffset.UtcNow);
        return TrySendMessageAsync(message, retryBudget, cancellationToken);
    }

    /// <summary>
    /// Sends an activation message to the running pipe server, retrying with backoff up to <paramref name="retryBudget"/>.
    /// </summary>
    public async Task<bool> TrySendMessageAsync(
        SingleInstanceActivationMessage message,
        TimeSpan? retryBudget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
        if (payloadBytes.Length > MaxMessageBytes)
        {
            throw new ArgumentException($"IPC message payload ({payloadBytes.Length} bytes) exceeds limit of {MaxMessageBytes} bytes.", nameof(message));
        }

        var budget = retryBudget ?? DefaultConnectRetryBudget;
        if (budget <= TimeSpan.Zero)
        {
            budget = TimeSpan.FromMilliseconds(200);
        }

        var sw = Stopwatch.StartNew();
        var backoffMs = 50;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var remaining = budget - sw.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                return false;
            }

            var attemptTimeoutMs = (int)Math.Clamp(remaining.TotalMilliseconds, 25, 500);
            try
            {
                await using var client = new NamedPipeClientStream(
                    serverName: ".",
                    pipeName: _pipeName,
                    direction: PipeDirection.Out,
                    options: PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await client.ConnectAsync(attemptTimeoutMs, cancellationToken).ConfigureAwait(false);

                var lengthPrefix = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(lengthPrefix, payloadBytes.Length);
                await client.WriteAsync(lengthPrefix, cancellationToken).ConfigureAwait(false);
                await client.WriteAsync(payloadBytes, cancellationToken).ConfigureAwait(false);
                await client.FlushAsync(cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is TimeoutException or IOException)
            {
                var left = budget - sw.Elapsed;
                if (left <= TimeSpan.Zero)
                {
                    return false;
                }

                var delay = TimeSpan.FromMilliseconds(Math.Min(backoffMs, Math.Max(1, (int)left.TotalMilliseconds)));
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                backoffMs = Math.Min(backoffMs * 2, 500);
            }
        }
    }

    /// <summary>
    /// Classifies raw command-line arguments into workfunny:// deep-links and local path candidates.
    /// </summary>
    public static ClassifiedStartupArgs ClassifyArguments(IEnumerable<string>? args)
    {
        if (args is null)
        {
            return new ClassifiedStartupArgs([], []);
        }

        var deepLinks = new List<string>();
        var paths = new List<string>();

        foreach (var raw in args)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var trimmed = raw.Trim();
            if (trimmed.StartsWith("workfunny://", StringComparison.OrdinalIgnoreCase))
            {
                deepLinks.Add(trimmed);
            }
            else if (!trimmed.StartsWith('-') && !trimmed.StartsWith('/'))
            {
                paths.Add(trimmed);
            }
        }

        return new ClassifiedStartupArgs(deepLinks, paths);
    }

    private async Task RunServerLoopAsync(NamedPipeServerStream server, CancellationToken ct)
    {
        try
        {
            using (server)
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    try
                    {
                        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        readCts.CancelAfter(TimeSpan.FromSeconds(5));

                        var message = await ReadMessageAsync(server, readCts.Token).ConfigureAwait(false);
                        if (message is not null)
                        {
                            try
                            {
                                ActivationReceived?.Invoke(message);
                            }
                            catch (Exception handlerEx)
                            {
                                _logger?.Error("host.single_instance", "Activation handler threw an exception", handlerEx);
                            }
                        }
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or OperationCanceledException)
                    {
                        _logger?.Warn("host.single_instance", "Rejected or failed IPC client message", new { error = ex.Message });
                    }
                    finally
                    {
                        if (server.IsConnected)
                        {
                            try
                            {
                                server.Disconnect();
                            }
                            catch (IOException)
                            {
                                // Client already disconnected.
                            }
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            _logger?.Error("host.single_instance", "Named pipe server loop terminated unexpectedly", ex);
        }
    }

    private NamedPipeServerStream CreateSecurePipeServer()
    {
        return new NamedPipeServerStream(
            _pipeName,
            PipeDirection.In,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
    }

    private static async Task<SingleInstanceActivationMessage?> ReadMessageAsync(PipeStream stream, CancellationToken ct)
    {
        var lengthBuffer = new byte[4];
        var headerRead = await ReadExactOrEofAsync(stream, lengthBuffer, ct).ConfigureAwait(false);
        if (headerRead == 0)
        {
            return null;
        }

        if (headerRead < 4)
        {
            throw new InvalidDataException("Truncated IPC message length prefix.");
        }

        var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(lengthBuffer);
        if (payloadLength <= 0 || payloadLength > MaxMessageBytes)
        {
            throw new InvalidDataException($"IPC message length {payloadLength} is outside allowed bounds (1..{MaxMessageBytes}).");
        }

        var payloadBuffer = new byte[payloadLength];
        await stream.ReadExactlyAsync(payloadBuffer, ct).ConfigureAwait(false);

        return JsonSerializer.Deserialize<SingleInstanceActivationMessage>(payloadBuffer, JsonOptions)
            ?? throw new InvalidDataException("Deserialized IPC message was null.");
    }

    private static async Task<int> ReadExactOrEofAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), ct).ConfigureAwait(false);
            if (read == 0)
            {
                return totalRead;
            }

            totalRead += read;
        }

        return totalRead;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancellationTokenSource? cts;
        Task? serverTask;
        Mutex? mutex;
        bool ownsMutex;
        int ownerThreadId;

        lock (_lifecycleLock)
        {
            cts = _serverCts;
            serverTask = _serverTask;
            _serverCts = null;
            _serverTask = null;

            mutex = _mutex;
            ownsMutex = _ownsMutex;
            ownerThreadId = _mutexOwnerThreadId;
            _mutex = null;
            _ownsMutex = false;
        }

        try
        {
            cts?.Cancel();
        }
        catch
        {
            // Ignore cancellation errors during teardown.
        }

        if (serverTask is not null)
        {
            try
            {
                serverTask.Wait(TimeSpan.FromMilliseconds(500));
            }
            catch
            {
                // Best-effort wait on shutdown.
            }
        }

        cts?.Dispose();

        if (mutex is not null)
        {
            if (ownsMutex && ownerThreadId == Environment.CurrentManagedThreadId)
            {
                try
                {
                    mutex.ReleaseMutex();
                }
                catch (ApplicationException)
                {
                    // Not owned by this thread.
                }
            }

            mutex.Dispose();
        }
    }
}
