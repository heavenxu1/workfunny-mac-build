using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using WorkFunny.Engine.Lsp.Protocol;
using WorkFunny.Platform.Abstractions;

[assembly: InternalsVisibleTo("WorkFunny.Engine.Lsp.Tests")]

namespace WorkFunny.Engine.Lsp;

public enum LspSessionState
{
    Created = 0,
    Starting = 1,
    Initializing = 2,
    Ready = 3,
    Faulted = 4,
    CircuitOpen = 5,
    ShuttingDown = 6,
    Closed = 7
}

public sealed class LspCircuitOpenException : Exception
{
    public LspCircuitOpenException(DateTimeOffset retryAfterUtc, int consecutiveFaults)
        : base($"LSP circuit breaker is open after {consecutiveFaults} consecutive faults. Retry after {retryAfterUtc:O}.")
    {
        RetryAfterUtc = retryAfterUtc;
        ConsecutiveFaults = consecutiveFaults;
    }

    public DateTimeOffset RetryAfterUtc { get; }
    public int ConsecutiveFaults { get; }
}

public sealed record LspClientSessionOptions
{
    public required string ServerName { get; init; }
    public required ProcessLaunchSpec LaunchSpec { get; init; }
    public string? WorkspaceRoot { get; init; }
    public JsonElement? InitializationOptions { get; init; }
    public IReadOnlyList<WorkspaceFolder>? WorkspaceFolders { get; init; }
    public TimeSpan InitializeTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan WriteTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public int WriterChannelCapacity { get; init; } = 256;
    public int MaxStderrRingBytes { get; init; } = 64 * 1024;
    public int MaxConsecutiveFaults { get; init; } = 3;
    public TimeSpan CircuitCooldown { get; init; } = TimeSpan.FromSeconds(30);
    public int ServerCancelledRetryCount { get; init; } = 2;
    public TimeSpan ServerCancelledRetryDelay { get; init; } = TimeSpan.FromMilliseconds(25);
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
    public Func<JsonRpcRequest, CancellationToken, ValueTask<JsonElement?>>? ReverseRequestHandler { get; init; }
}

/// <summary>
/// Manages a single LSP child process lifecycle, stderr ring-buffer draining,
/// UTF-16 <c>initialize</c>/<c>initialized</c> handshake, graceful <c>shutdown</c>/<c>exit</c>,
/// <c>-32801</c> transient retry, and consecutive-fault circuit breaking.
/// </summary>
public sealed class LspClientSession : IAsyncDisposable
{
    private static readonly JsonElement s_nullJsonElement = CreateNullJsonElement();

    private readonly IProcessSupervisor _processSupervisor;
    private readonly LspClientSessionOptions _options;
    private readonly BoundedByteRingBuffer _stderrBuffer;
    private readonly Lock _stateLock = new();
    private readonly ConcurrentDictionary<string, byte> _openedDocumentUris = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _documentOpenLocks = new(StringComparer.Ordinal);

    private SupervisedProcessHandle? _processHandle;
    private LspJsonRpcConnection? _connection;
    private Task? _stderrDrainTask;
    private CancellationTokenSource? _sessionCts;
    private LspSessionState _state = LspSessionState.Created;
    private int _consecutiveFaults;
    private int _faultRecordedForConnection;
    private DateTimeOffset? _circuitOpenedUntilUtc;
    private long _totalStderrBytesDrained;
    private int _disposed;

    public LspClientSession(IProcessSupervisor processSupervisor, LspClientSessionOptions options)
    {
        _processSupervisor = processSupervisor ?? throw new ArgumentNullException(nameof(processSupervisor));
        _options = options ?? throw new ArgumentNullException(nameof(options));

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_options.MaxStderrRingBytes, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_options.MaxConsecutiveFaults, 0);
        ArgumentOutOfRangeException.ThrowIfNegative(_options.ServerCancelledRetryCount);

        _stderrBuffer = new BoundedByteRingBuffer(_options.MaxStderrRingBytes);
    }

    public LspSessionState State
    {
        get
        {
            lock (_stateLock)
            {
                return _state;
            }
        }
    }

    public int ConsecutiveFaults
    {
        get
        {
            lock (_stateLock)
            {
                return _consecutiveFaults;
            }
        }
    }

    public InitializeResult? InitializeResult { get; private set; }

    public string NegotiatedPositionEncoding =>
        InitializeResult?.Capabilities.PositionEncoding ?? "utf-16";

    public long TotalStderrBytesDrained => Interlocked.Read(ref _totalStderrBytesDrained);

    internal int TrackedDocumentOpenLockCountForTest => _documentOpenLocks.Count;

    public int? ProcessId => _processHandle?.ProcessId;

    public event Action<PublishDiagnosticsParams>? DiagnosticsPublished;
    public event Action<ProgressParams>? ProgressReported;
    public event Action<string, JsonElement?>? NotificationReceived;
    public event Action<Exception>? Faulted;

    public string GetStderrSnapshot() => _stderrBuffer.ReadUtf8String();

    public bool HasOpenedDocument(string uri)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uri);
        return _openedDocumentUris.ContainsKey(uri);
    }

    public void MarkDocumentOpened(string uri)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uri);
        _openedDocumentUris[uri] = 0;
    }

    public void MarkDocumentClosed(string uri)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uri);
        _openedDocumentUris.TryRemove(uri, out _);
    }

    /// <summary>
    /// Atomically ensures <c>textDocument/didOpen</c> is sent at most once per (session, uri)
    /// under concurrent callers. Marks the URI as opened only after the notification succeeds.
    /// </summary>
    public async Task<bool> EnsureDocumentOpenedAsync(
        string uri,
        string languageId,
        int version,
        string text,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(uri);
        ArgumentException.ThrowIfNullOrWhiteSpace(languageId);
        ArgumentNullException.ThrowIfNull(text);

        if (HasOpenedDocument(uri))
        {
            return false;
        }

        var gate = _documentOpenLocks.GetOrAdd(uri, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (HasOpenedDocument(uri))
            {
                return false;
            }

            await SendNotificationAsync(
                "textDocument/didOpen",
                new DidOpenTextDocumentParams
                {
                    TextDocument = new TextDocumentItem
                    {
                        Uri = uri,
                        LanguageId = languageId,
                        Version = version,
                        Text = text
                    }
                },
                LspJsonSerializerContext.Default.DidOpenTextDocumentParams,
                ct).ConfigureAwait(false);

            MarkDocumentOpened(uri);
            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<InitializeResult> InitializeAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        EnsureCircuitAllowsAttempt();

        var wasCircuitOpenRecovery = false;
        lock (_stateLock)
        {
            if (_state is not (LspSessionState.Created or LspSessionState.Faulted or LspSessionState.CircuitOpen or LspSessionState.Closed))
            {
                throw new InvalidOperationException($"Cannot initialize LSP session in state '{_state}'.");
            }

            wasCircuitOpenRecovery = _state == LspSessionState.CircuitOpen;
            _state = LspSessionState.Starting;
            Interlocked.Exchange(ref _faultRecordedForConnection, 0);
        }

        await CleanupProcessResourcesAsync().ConfigureAwait(false);

        _sessionCts = new CancellationTokenSource();
        SupervisedProcessHandle handle;
        try
        {
            handle = _processSupervisor.Start(_options.LaunchSpec);
        }
        catch (Exception ex)
        {
            RecordFaultAndMaybeTripCircuit(ex);
            throw;
        }

        var stdout = handle.StandardOutput
            ?? throw new InvalidOperationException("LSP process handle must redirect StandardOutput.");
        var stdin = handle.StandardInput
            ?? throw new InvalidOperationException("LSP process handle must redirect StandardInput.");

        _processHandle = handle;
        if (handle.StandardError is { } stderr)
        {
            _stderrDrainTask = Task.Run(() => DrainStderrAsync(stderr, _sessionCts.Token));
        }

        var connOptions = new LspJsonRpcConnectionOptions
        {
            WriterChannelCapacity = _options.WriterChannelCapacity,
            WriteTimeout = _options.WriteTimeout,
            TimeProvider = _options.TimeProvider,
            ReverseRequestHandler = HandleReverseRequestAsync,
            NotificationHandler = HandleNotificationAsync,
            OnWriteTimeoutKillRequested = KillProcessTreeSafe,
            OnSessionFaulted = HandleConnectionFaulted
        };

        var connection = new LspJsonRpcConnection(stdout, stdin, connOptions);
        _connection = connection;

        lock (_stateLock)
        {
            _state = LspSessionState.Initializing;
        }

        using var initTimeoutCts = new CancellationTokenSource(_options.InitializeTimeout, _options.TimeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, initTimeoutCts.Token);

        try
        {
            var rootUri = string.IsNullOrWhiteSpace(_options.WorkspaceRoot)
                ? null
                : LspUri.FromPath(_options.WorkspaceRoot);

            var workspaceFolders = _options.WorkspaceFolders;
            if (workspaceFolders is null && rootUri is not null && _options.WorkspaceRoot is not null)
            {
                workspaceFolders =
                [
                    new WorkspaceFolder
                    {
                        Uri = rootUri,
                        Name = Path.GetFileName(PathKey.Normalize(_options.WorkspaceRoot))
                    }
                ];
            }

            var initParams = new InitializeParams
            {
                ProcessId = Environment.ProcessId,
                ClientInfo = new LspClientInfo { Name = "WorkFunny", Version = "1.0.0" },
                RootPath = _options.WorkspaceRoot,
                RootUri = rootUri,
                InitializationOptions = _options.InitializationOptions,
                Capabilities = ClientCapabilities.CreateDefault(),
                WorkspaceFolders = workspaceFolders
            };

            var initResult = await connection.SendRequestAsync(
                "initialize",
                initParams,
                LspJsonSerializerContext.Default.InitializeParams,
                LspJsonSerializerContext.Default.InitializeResult,
                linkedCts.Token).ConfigureAwait(false);

            InitializeResult = initResult;

            await connection.SendNotificationAsync(
                "initialized",
                new InitializedParams(),
                LspJsonSerializerContext.Default.InitializedParams,
                linkedCts.Token).ConfigureAwait(false);

            lock (_stateLock)
            {
                _state = LspSessionState.Ready;
                if (wasCircuitOpenRecovery)
                {
                    _consecutiveFaults = 0;
                    _circuitOpenedUntilUtc = null;
                }
            }

            return initResult;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await ShutdownInternalAsync(sendGracefulRpc: false).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            var wrapped = initTimeoutCts.IsCancellationRequested && ex is OperationCanceledException
                ? new TimeoutException($"LSP server '{_options.ServerName}' initialize timed out after {_options.InitializeTimeout.TotalSeconds:F1}s.", ex)
                : ex;

            RecordFaultAndMaybeTripCircuit(wrapped);
            await CleanupProcessResourcesAsync().ConfigureAwait(false);
            throw wrapped;
        }
    }

    public async Task<TResult> SendRequestAsync<TParams, TResult>(
        string method,
        TParams @params,
        JsonTypeInfo<TParams> paramsTypeInfo,
        JsonTypeInfo<TResult> resultTypeInfo,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        EnsureCircuitAllowsAttempt();

        var connection = GetActiveConnectionOrThrow();
        var attempt = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                var result = await connection.SendRequestAsync(
                    method,
                    @params,
                    paramsTypeInfo,
                    resultTypeInfo,
                    ct).ConfigureAwait(false);

                lock (_stateLock)
                {
                    _consecutiveFaults = 0;
                    _circuitOpenedUntilUtc = null;
                }

                return result;
            }
            catch (LspJsonRpcException rpcEx) when (rpcEx.Code == LspErrorCodes.ServerCancelled)
            {
                if (attempt >= _options.ServerCancelledRetryCount)
                {
                    // Transient server cancellation exhausted retries; do not trip crash breaker.
                    throw;
                }

                attempt++;
                if (_options.ServerCancelledRetryDelay > TimeSpan.Zero)
                {
                    await Task.Delay(_options.ServerCancelledRetryDelay, _options.TimeProvider, ct).ConfigureAwait(false);
                }
            }
            catch (LspJsonRpcException rpcEx) when (IsNonFaultingRpcError(rpcEx.Code))
            {
                // -32800 (RequestCancelled) and -32802 (ContentModified) MUST NOT count toward breaker.
                throw;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Caller-initiated cancellation MUST NOT count toward breaker.
                throw;
            }
            catch (Exception ex)
            {
                if (ex is LspJsonRpcException ||
                    Interlocked.CompareExchange(ref _faultRecordedForConnection, 1, 0) == 0)
                {
                    RecordFaultAndMaybeTripCircuit(ex);
                }
                throw;
            }
        }
    }

    public ValueTask SendNotificationAsync<TParams>(
        string method,
        TParams @params,
        JsonTypeInfo<TParams> paramsTypeInfo,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var connection = GetActiveConnectionOrThrow();
        return connection.SendNotificationAsync(method, @params, paramsTypeInfo, ct);
    }

    public Task ShutdownAsync(CancellationToken ct = default)
        => ShutdownInternalAsync(sendGracefulRpc: true, ct);

    private async Task ShutdownInternalAsync(bool sendGracefulRpc, CancellationToken ct = default)
    {
        LspJsonRpcConnection? connection;
        SupervisedProcessHandle? handle;

        lock (_stateLock)
        {
            if (_state is LspSessionState.Closed or LspSessionState.ShuttingDown)
            {
                return;
            }

            _state = LspSessionState.ShuttingDown;
            connection = _connection;
            handle = _processHandle;
        }

        if (sendGracefulRpc && connection is not null && !connection.IsFaulted && handle is not null && !handle.HasExited)
        {
            using var shutdownTimeoutCts = new CancellationTokenSource(_options.ShutdownTimeout, _options.TimeProvider);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, shutdownTimeoutCts.Token);

            try
            {
                await connection.SendRawRequestAsync("shutdown", null, linkedCts.Token)
                    .WaitAsync(_options.ShutdownTimeout, _options.TimeProvider, ct)
                    .ConfigureAwait(false);

                await connection.SendNotificationAsync("exit", null, linkedCts.Token).ConfigureAwait(false);
                await handle.WaitForExitAsync(linkedCts.Token)
                    .WaitAsync(_options.ShutdownTimeout, _options.TimeProvider, ct)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Fall back to process tree kill below.
            }
        }

        await CleanupProcessResourcesAsync().ConfigureAwait(false);

        lock (_stateLock)
        {
            if (_state != LspSessionState.CircuitOpen)
            {
                _state = LspSessionState.Closed;
            }
        }
    }

    private LspJsonRpcConnection GetActiveConnectionOrThrow()
    {
        lock (_stateLock)
        {
            if (_state == LspSessionState.CircuitOpen)
            {
                var retryAfter = _circuitOpenedUntilUtc ?? _options.TimeProvider.GetUtcNow();
                if (_options.TimeProvider.GetUtcNow() < retryAfter)
                {
                    throw new LspCircuitOpenException(retryAfter, _consecutiveFaults);
                }
            }

            if (_connection is null || _state is LspSessionState.Faulted or LspSessionState.Closed or LspSessionState.ShuttingDown)
            {
                throw new InvalidOperationException($"LSP session '{_options.ServerName}' is not active (state: {_state}).");
            }

            return _connection;
        }
    }

    private void EnsureCircuitAllowsAttempt()
    {
        lock (_stateLock)
        {
            if (_state == LspSessionState.CircuitOpen && _circuitOpenedUntilUtc.HasValue)
            {
                var now = _options.TimeProvider.GetUtcNow();
                if (now < _circuitOpenedUntilUtc.Value)
                {
                    throw new LspCircuitOpenException(_circuitOpenedUntilUtc.Value, _consecutiveFaults);
                }
            }
        }
    }

    private static bool IsNonFaultingRpcError(int code)
        => code is LspErrorCodes.RequestCancelled or LspErrorCodes.ContentModified;

    private void HandleConnectionFaulted(Exception ex)
    {
        if (Interlocked.CompareExchange(ref _faultRecordedForConnection, 1, 0) == 0)
        {
            RecordFaultAndMaybeTripCircuit(ex);
        }
        try
        {
            Faulted?.Invoke(ex);
        }
        catch
        {
        }
    }

    private void RecordFaultAndMaybeTripCircuit(Exception ex)
    {
        if (ex is OperationCanceledException && _sessionCts?.IsCancellationRequested == true)
        {
            return;
        }

        lock (_stateLock)
        {
            if (_state is LspSessionState.ShuttingDown or LspSessionState.Closed)
            {
                return;
            }

            _consecutiveFaults++;
            if (_consecutiveFaults >= _options.MaxConsecutiveFaults)
            {
                _state = LspSessionState.CircuitOpen;
                _circuitOpenedUntilUtc = _options.TimeProvider.GetUtcNow() + _options.CircuitCooldown;
            }
            else
            {
                _state = LspSessionState.Faulted;
            }
        }
    }

    private async ValueTask<JsonElement?> HandleReverseRequestAsync(JsonRpcRequest request, CancellationToken ct)
    {
        if (_options.ReverseRequestHandler is not null)
        {
            return await _options.ReverseRequestHandler(request, ct).ConfigureAwait(false);
        }

        return request.Method switch
        {
            "workspace/configuration" => HandleDefaultWorkspaceConfiguration(request.Params),
            "workspace/workspaceFolders" => LspJsonSerializerContext.SerializeToElement(
                _options.WorkspaceFolders?.ToArray() ?? [],
                LspJsonSerializerContext.Default.WorkspaceFolderArray),
            "window/workDoneProgress/create" => null,
            "client/registerCapability" => null,
            "client/unregisterCapability" => null,
            "window/showMessageRequest" => null,
            _ => throw new LspJsonRpcException(LspErrorCodes.MethodNotFound, $"Unsupported client method '{request.Method}'.")
        };
    }

    private static JsonElement CreateNullJsonElement()
    {
        using var doc = JsonDocument.Parse("null");
        return doc.RootElement.Clone();
    }

    private static JsonElement HandleDefaultWorkspaceConfiguration(JsonElement? @params)
    {
        var count = 0;
        if (@params.HasValue &&
            @params.Value.ValueKind == JsonValueKind.Object &&
            @params.Value.TryGetProperty("items", out var itemsProp) &&
            itemsProp.ValueKind == JsonValueKind.Array)
        {
            count = itemsProp.GetArrayLength();
        }

        if (count == 0)
        {
            return LspJsonSerializerContext.SerializeToElement(
                Array.Empty<JsonElement>(),
                LspJsonSerializerContext.Default.JsonElementArray);
        }

        var results = new JsonElement[count];
        for (var i = 0; i < count; i++)
        {
            results[i] = s_nullJsonElement;
        }

        return LspJsonSerializerContext.SerializeToElement(
            results,
            LspJsonSerializerContext.Default.JsonElementArray);
    }

    private ValueTask HandleNotificationAsync(string method, JsonElement? @params)
    {
        if (string.Equals(method, "textDocument/publishDiagnostics", StringComparison.Ordinal) &&
            @params.HasValue)
        {
            var diagnostics = @params.Value.Deserialize(LspJsonSerializerContext.Default.PublishDiagnosticsParams);
            if (diagnostics is not null)
            {
                DiagnosticsPublished?.Invoke(diagnostics);
            }
        }
        else if (string.Equals(method, "$/progress", StringComparison.Ordinal) &&
                 @params.HasValue)
        {
            var progress = @params.Value.Deserialize(LspJsonSerializerContext.Default.ProgressParams);
            if (progress is not null)
            {
                ProgressReported?.Invoke(progress);
            }
        }

        NotificationReceived?.Invoke(method, @params);
        return ValueTask.CompletedTask;
    }

    private async Task DrainStderrAsync(Stream stderrStream, CancellationToken ct)
    {
        var buffer = new byte[4096];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var read = await stderrStream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                Interlocked.Add(ref _totalStderrBytesDrained, read);
                _stderrBuffer.Write(buffer.AsSpan(0, read));
            }
        }
        catch
        {
            // Expected on process termination or stream disposal.
        }
    }

    private void KillProcessTreeSafe()
    {
        try
        {
            _processHandle?.KillTree();
        }
        catch
        {
        }
    }

    private async Task CleanupProcessResourcesAsync()
    {
        _openedDocumentUris.Clear();
        _documentOpenLocks.Clear();
        var connection = Interlocked.Exchange(ref _connection, null);
        var handle = Interlocked.Exchange(ref _processHandle, null);
        var stderrTask = Interlocked.Exchange(ref _stderrDrainTask, null);
        var sessionCts = Interlocked.Exchange(ref _sessionCts, null);

        if (handle is not null && !handle.HasExited)
        {
            try
            {
                handle.KillTree();
            }
            catch
            {
            }
        }

        if (sessionCts is not null)
        {
            try
            {
                sessionCts.Cancel();
            }
            catch
            {
            }
        }

        if (connection is not null)
        {
            try
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }

        if (stderrTask is not null)
        {
            try
            {
                await stderrTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        handle?.Dispose();
        sessionCts?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await ShutdownInternalAsync(sendGracefulRpc: true).ConfigureAwait(false);
    }

    private sealed class BoundedByteRingBuffer
    {
        private readonly byte[] _buffer;
        private readonly Lock _lock = new();
        private int _start;
        private int _count;

        public BoundedByteRingBuffer(int capacity)
        {
            _buffer = new byte[capacity];
        }

        public void Write(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty)
            {
                return;
            }

            lock (_lock)
            {
                if (data.Length >= _buffer.Length)
                {
                    data[^_buffer.Length..].CopyTo(_buffer);
                    _start = 0;
                    _count = _buffer.Length;
                    return;
                }

                var writePos = (_start + _count) % _buffer.Length;
                var firstChunk = Math.Min(data.Length, _buffer.Length - writePos);
                data[..firstChunk].CopyTo(_buffer.AsSpan(writePos, firstChunk));

                var remaining = data.Length - firstChunk;
                if (remaining > 0)
                {
                    data[firstChunk..].CopyTo(_buffer.AsSpan(0, remaining));
                }

                var total = _count + data.Length;
                if (total > _buffer.Length)
                {
                    var overflow = total - _buffer.Length;
                    _start = (_start + overflow) % _buffer.Length;
                    _count = _buffer.Length;
                }
                else
                {
                    _count = total;
                }
            }
        }

        public string ReadUtf8String()
        {
            byte[] copy;
            lock (_lock)
            {
                if (_count == 0)
                {
                    return string.Empty;
                }

                copy = new byte[_count];
                var firstChunk = Math.Min(_count, _buffer.Length - _start);
                _buffer.AsSpan(_start, firstChunk).CopyTo(copy.AsSpan(0, firstChunk));
                if (firstChunk < _count)
                {
                    _buffer.AsSpan(0, _count - firstChunk).CopyTo(copy.AsSpan(firstChunk));
                }
            }

            return Encoding.UTF8.GetString(copy);
        }
    }
}
