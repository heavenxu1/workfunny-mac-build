using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using WorkFunny.Engine.Lsp.Protocol;

namespace WorkFunny.Engine.Lsp;

public sealed class LspJsonRpcException : Exception
{
    public LspJsonRpcException(int code, string message, JsonElement? data = null)
        : base($"JSON-RPC error {code}: {message}")
    {
        Code = code;
        RpcMessage = message;
        ErrorData = data;
    }

    public int Code { get; }
    public string RpcMessage { get; }
    public JsonElement? ErrorData { get; }
}

public sealed class LspWriteTimeoutException : TimeoutException
{
    public LspWriteTimeoutException(TimeSpan timeout, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Timeout = timeout;
    }

    public TimeSpan Timeout { get; }
}

public sealed record LspJsonRpcConnectionOptions
{
    public int WriterChannelCapacity { get; init; } = 256;
    public TimeSpan WriteTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public int MaxHeaderLength { get; init; } = LspMessageFraming.DefaultMaxHeaderLength;
    public int MaxBodyBytes { get; init; } = LspMessageFraming.DefaultMaxBodyBytes;
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
    public Func<JsonRpcRequest, CancellationToken, ValueTask<JsonElement?>>? ReverseRequestHandler { get; init; }
    public Func<string, JsonElement?, ValueTask>? NotificationHandler { get; init; }
    public Action? OnWriteTimeoutKillRequested { get; init; }
    public Action<Exception>? OnSessionFaulted { get; init; }
}

/// <summary>
/// Full-duplex JSON-RPC 2.0 transport over raw LSP streams with a bounded single-writer channel,
/// configurable per-write timeout kill hook, <c>$/cancelRequest</c> propagation, and non-blocking
/// reverse-request dispatch outside the reader loop.
/// </summary>
public sealed class LspJsonRpcConnection : IAsyncDisposable
{
    private readonly Stream _inputStream;
    private readonly Stream _outputStream;
    private readonly LspJsonRpcConnectionOptions _options;
    private readonly Channel<ReadOnlyMemory<byte>> _writerChannel;
    private readonly Channel<JsonRpcNotification> _notificationChannel;
    private readonly ConcurrentDictionary<JsonRpcId, PendingRequest> _pendingRequests = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly Task _readerTask;
    private readonly Task _writerTask;
    private readonly Task _notificationTask;
    private readonly Lock _faultLock = new();

    private long _nextRequestId;
    private int _disposed;
    private int _faulted;
    private Exception? _faultException;

    public LspJsonRpcConnection(
        Stream inputStream,
        Stream outputStream,
        LspJsonRpcConnectionOptions? options = null)
    {
        _inputStream = inputStream ?? throw new ArgumentNullException(nameof(inputStream));
        _outputStream = outputStream ?? throw new ArgumentNullException(nameof(outputStream));
        _options = options ?? new LspJsonRpcConnectionOptions();

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_options.WriterChannelCapacity, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_options.WriteTimeout, TimeSpan.Zero);

        _writerChannel = Channel.CreateBounded<ReadOnlyMemory<byte>>(
            new BoundedChannelOptions(_options.WriterChannelCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });

        _notificationChannel = Channel.CreateUnbounded<JsonRpcNotification>(
            new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = true
            });

        _readerTask = Task.Run(ReaderLoopAsync);
        _writerTask = Task.Run(WriterLoopAsync);
        _notificationTask = Task.Run(NotificationLoopAsync);
    }

    public bool IsFaulted => Volatile.Read(ref _faulted) != 0;

    public Exception? FaultException => Volatile.Read(ref _faultException);

    public int PendingRequestCount => _pendingRequests.Count;

    public Task<TResult> SendRequestAsync<TParams, TResult>(
        string method,
        TParams @params,
        JsonTypeInfo<TParams> paramsTypeInfo,
        JsonTypeInfo<TResult> resultTypeInfo,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentNullException.ThrowIfNull(paramsTypeInfo);
        ArgumentNullException.ThrowIfNull(resultTypeInfo);

        return SendRequestCoreAsync(
            method,
            LspJsonSerializerContext.SerializeToElement(@params, paramsTypeInfo),
            resultTypeInfo,
            ct);
    }

    public Task<JsonElement?> SendRawRequestAsync(
        string method,
        JsonElement? @params = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        return SendRequestCoreAsync(method, @params, LspJsonSerializerContext.Default.JsonElement, ct)
            .ContinueWith(
                static t => (JsonElement?)t.GetAwaiter().GetResult(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
    }

    public ValueTask SendNotificationAsync<TParams>(
        string method,
        TParams @params,
        JsonTypeInfo<TParams> paramsTypeInfo,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentNullException.ThrowIfNull(paramsTypeInfo);

        var notification = new JsonRpcNotification
        {
            Method = method,
            Params = LspJsonSerializerContext.SerializeToElement(@params, paramsTypeInfo)
        };

        var payload = JsonSerializer.SerializeToUtf8Bytes(
            notification,
            LspJsonSerializerContext.Default.JsonRpcNotification);

        return EnqueueOutboundPayloadAsync(payload, ct);
    }

    public ValueTask SendNotificationAsync(
        string method,
        JsonElement? @params = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);

        var notification = new JsonRpcNotification
        {
            Method = method,
            Params = @params
        };

        var payload = JsonSerializer.SerializeToUtf8Bytes(
            notification,
            LspJsonSerializerContext.Default.JsonRpcNotification);

        return EnqueueOutboundPayloadAsync(payload, ct);
    }

    private async Task<TResult> SendRequestCoreAsync<TResult>(
        string method,
        JsonElement? @params,
        JsonTypeInfo<TResult> resultTypeInfo,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        if (IsFaulted)
        {
            throw _faultException ?? new IOException("LSP JSON-RPC connection is faulted.");
        }

        var id = new JsonRpcId(Interlocked.Increment(ref _nextRequestId));
        var pending = new PendingRequest(id);
        if (!_pendingRequests.TryAdd(id, pending))
        {
            throw new InvalidOperationException($"Duplicate JSON-RPC request ID '{id}'.");
        }

        using var registration = ct.CanBeCanceled
            ? ct.Register(static state =>
            {
                var (conn, reqId, reqPending, token) = ((LspJsonRpcConnection, JsonRpcId, PendingRequest, CancellationToken))state!;
                if (conn._pendingRequests.TryRemove(reqId, out _))
                {
                    reqPending.Completion.TrySetCanceled(token);
                    _ = conn.TrySendCancelNotificationAsync(reqId);
                }
            }, (this, id, pending, ct))
            : default;

        try
        {
            var request = new JsonRpcRequest
            {
                Id = id,
                Method = method,
                Params = @params
            };

            var payload = JsonSerializer.SerializeToUtf8Bytes(
                request,
                LspJsonSerializerContext.Default.JsonRpcRequest);

            await EnqueueOutboundPayloadAsync(payload, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException oce) when (ct.IsCancellationRequested)
        {
            if (_pendingRequests.TryRemove(id, out _))
            {
                pending.Completion.TrySetCanceled(oce.CancellationToken);
                _ = TrySendCancelNotificationAsync(id);
            }
            throw;
        }
        catch (Exception ex)
        {
            if (_pendingRequests.TryRemove(id, out _))
            {
                pending.Completion.TrySetException(ex);
            }
            throw;
        }

        var response = await pending.Completion.Task.ConfigureAwait(false);
        if (response.Error is not null)
        {
            throw new LspJsonRpcException(response.Error.Code, response.Error.Message, response.Error.Data);
        }

        if (!response.Result.HasValue || response.Result.Value.ValueKind == JsonValueKind.Null)
        {
            return default!;
        }

        var result = response.Result.Value.Deserialize(resultTypeInfo);
        return result!;
    }

    private async ValueTask EnqueueOutboundPayloadAsync(ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        if (IsFaulted)
        {
            throw _faultException ?? new IOException("LSP JSON-RPC connection is faulted.");
        }

        using var timeoutCts = new CancellationTokenSource(_options.WriteTimeout, _options.TimeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token, ct, timeoutCts.Token);

        try
        {
            await _writerChannel.Writer.WriteAsync(payload, linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested && !_lifetimeCts.IsCancellationRequested)
        {
            var timeoutEx = new LspWriteTimeoutException(
                _options.WriteTimeout,
                $"Timed out waiting {_options.WriteTimeout.TotalMilliseconds:F0}ms to enqueue outbound LSP message into bounded writer channel.");
            HandleWriteTimeout(timeoutEx);
            throw timeoutEx;
        }
        catch (ChannelClosedException ex)
        {
            throw _faultException ?? new IOException("LSP JSON-RPC writer channel is closed.", ex);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw _faultException ?? new IOException("LSP JSON-RPC connection closed.");
        }
    }

    private async Task TrySendCancelNotificationAsync(JsonRpcId requestId)
    {
        if (Volatile.Read(ref _disposed) != 0 || IsFaulted || _lifetimeCts.IsCancellationRequested)
        {
            return;
        }

        try
        {
            var notification = new JsonRpcNotification
            {
                Method = "$/cancelRequest",
                Params = LspJsonSerializerContext.SerializeToElement(
                    new CancelParams { Id = requestId },
                    LspJsonSerializerContext.Default.CancelParams)
            };

            var payload = JsonSerializer.SerializeToUtf8Bytes(
                notification,
                LspJsonSerializerContext.Default.JsonRpcNotification);

            if (_writerChannel.Writer.TryWrite(payload))
            {
                return;
            }

            using var cancelTimeoutCts = new CancellationTokenSource(_options.WriteTimeout, _options.TimeProvider);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token, cancelTimeoutCts.Token);
            await _writerChannel.Writer.WriteAsync(payload, linked.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort cancellation notification; never throw from CancellationToken callback.
        }
    }

    private async Task WriterLoopAsync()
    {
        try
        {
            while (await _writerChannel.Reader.WaitToReadAsync(_lifetimeCts.Token).ConfigureAwait(false))
            {
                while (_writerChannel.Reader.TryRead(out var payload))
                {
                    using var writeTimeoutCts = new CancellationTokenSource(_options.WriteTimeout, _options.TimeProvider);
                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token, writeTimeoutCts.Token);

                    try
                    {
                        var writeTask = LspMessageFraming
                            .WriteFrameAsync(_outputStream, payload, linkedCts.Token, _options.MaxBodyBytes)
                            .AsTask();

                        // Race with TimeProvider delay so even synchronous OS pipe WriteFile blocking triggers timeout.
                        await writeTask.WaitAsync(_options.WriteTimeout, _options.TimeProvider, _lifetimeCts.Token)
                            .ConfigureAwait(false);
                    }
                    catch (TimeoutException ex)
                    {
                        var timeoutEx = new LspWriteTimeoutException(
                            _options.WriteTimeout,
                            $"LSP server stdin write timed out after {_options.WriteTimeout.TotalMilliseconds:F0}ms.",
                            ex);
                        HandleWriteTimeout(timeoutEx);
                        return;
                    }
                    catch (OperationCanceledException) when (writeTimeoutCts.IsCancellationRequested && !_lifetimeCts.IsCancellationRequested)
                    {
                        var timeoutEx = new LspWriteTimeoutException(
                            _options.WriteTimeout,
                            $"LSP server stdin write timed out after {_options.WriteTimeout.TotalMilliseconds:F0}ms.");
                        HandleWriteTimeout(timeoutEx);
                        return;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        FaultConnection(ex);
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            FaultConnection(ex);
        }
    }

    private async Task ReaderLoopAsync()
    {
        try
        {
            while (!_lifetimeCts.IsCancellationRequested)
            {
                var frame = await LspMessageFraming.ReadFrameAsync(
                    _inputStream,
                    _lifetimeCts.Token,
                    _options.MaxHeaderLength,
                    _options.MaxBodyBytes).ConfigureAwait(false);

                if (frame is null)
                {
                    FaultConnection(new EndOfStreamException("LSP server stdout stream closed (EOF)."));
                    return;
                }

                JsonRpcMessage? message;
                try
                {
                    message = JsonSerializer.Deserialize(frame, LspJsonSerializerContext.Default.JsonRpcMessage);
                }
                catch (JsonException ex)
                {
                    FaultConnection(new LspFramingException(
                        $"Invalid JSON-RPC payload received from LSP server: {ex.Message}",
                        sessionRebuildRequired: true,
                        ex));
                    return;
                }

                if (message is null)
                {
                    continue;
                }

                if (message.IsResponse)
                {
                    var responseId = message.Id!.Value;
                    if (_pendingRequests.TryRemove(responseId, out var pending))
                    {
                        pending.Completion.TrySetResult(new JsonRpcResponse
                        {
                            Id = responseId,
                            Result = message.Result,
                            Error = message.Error
                        });
                    }
                }
                else if (message.IsRequest)
                {
                    var request = new JsonRpcRequest
                    {
                        Id = message.Id!.Value,
                        Method = message.Method!,
                        Params = message.Params
                    };

                    // Dispatch reverse requests asynchronously OUTSIDE the reader loop so responses can be sent without deadlocking.
                    _ = Task.Run(() => HandleReverseRequestAsync(request), CancellationToken.None);
                }
                else if (message.IsNotification)
                {
                    _notificationChannel.Writer.TryWrite(new JsonRpcNotification
                    {
                        Method = message.Method!,
                        Params = message.Params
                    });
                }
            }
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            FaultConnection(ex);
        }
    }

    private async Task NotificationLoopAsync()
    {
        try
        {
            while (await _notificationChannel.Reader.WaitToReadAsync(_lifetimeCts.Token).ConfigureAwait(false))
            {
                while (_notificationChannel.Reader.TryRead(out var notification))
                {
                    if (_options.NotificationHandler is not null)
                    {
                        try
                        {
                            await _options.NotificationHandler(notification.Method, notification.Params).ConfigureAwait(false);
                        }
                        catch
                        {
                            // Isolate notification handler failures so reader/connection stays healthy.
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
    }

    private async Task HandleReverseRequestAsync(JsonRpcRequest request)
    {
        JsonRpcResponse response;
        try
        {
            JsonElement? result;
            if (_options.ReverseRequestHandler is not null)
            {
                result = await _options.ReverseRequestHandler(request, _lifetimeCts.Token).ConfigureAwait(false);
            }
            else
            {
                result = CreateDefaultReverseRequestResult(request.Method);
            }

            response = new JsonRpcResponse
            {
                Id = request.Id,
                Result = result
            };
        }
        catch (LspJsonRpcException rpcEx)
        {
            response = new JsonRpcResponse
            {
                Id = request.Id,
                Error = new LspJsonRpcError
                {
                    Code = rpcEx.Code,
                    Message = rpcEx.RpcMessage,
                    Data = rpcEx.ErrorData
                }
            };
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            response = new JsonRpcResponse
            {
                Id = request.Id,
                Error = new LspJsonRpcError
                {
                    Code = LspErrorCodes.InternalError,
                    Message = ex.Message
                }
            };
        }

        if (Volatile.Read(ref _disposed) != 0 || IsFaulted || _lifetimeCts.IsCancellationRequested)
        {
            return;
        }

        try
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(
                response,
                LspJsonSerializerContext.Default.JsonRpcResponse);
            await EnqueueOutboundPayloadAsync(payload, _lifetimeCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Ignore write errors if connection is tearing down.
        }
    }

    private static JsonElement? CreateDefaultReverseRequestResult(string method)
    {
        return method switch
        {
            "workspace/configuration" => LspJsonSerializerContext.SerializeToElement(
                Array.Empty<JsonElement>(),
                LspJsonSerializerContext.Default.JsonElementArray),
            "workspace/workspaceFolders" => LspJsonSerializerContext.SerializeToElement(
                Array.Empty<WorkspaceFolder>(),
                LspJsonSerializerContext.Default.WorkspaceFolderArray),
            "window/workDoneProgress/create" => null,
            "client/registerCapability" => null,
            "client/unregisterCapability" => null,
            "window/showMessageRequest" => null,
            _ => throw new LspJsonRpcException(LspErrorCodes.MethodNotFound, $"Unsupported client method '{method}'.")
        };
    }

    private void HandleWriteTimeout(LspWriteTimeoutException timeoutEx)
    {
        try
        {
            _options.OnWriteTimeoutKillRequested?.Invoke();
        }
        catch
        {
        }

        FaultConnection(timeoutEx);
    }

    private void FaultConnection(Exception ex)
    {
        var notifyFault = false;
        lock (_faultLock)
        {
            if (Interlocked.CompareExchange(ref _faulted, 1, 0) == 0)
            {
                _faultException = ex;
                notifyFault = true;
            }
        }

        _writerChannel.Writer.TryComplete(ex);
        _notificationChannel.Writer.TryComplete();

        foreach (var kv in _pendingRequests)
        {
            if (_pendingRequests.TryRemove(kv.Key, out var pending))
            {
                pending.Completion.TrySetException(ex);
            }
        }

        if (!_lifetimeCts.IsCancellationRequested)
        {
            try
            {
                _lifetimeCts.Cancel();
            }
            catch
            {
            }
        }

        if (notifyFault && Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                _options.OnSessionFaulted?.Invoke(ex);
            }
            catch
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _writerChannel.Writer.TryComplete();
        _notificationChannel.Writer.TryComplete();

        if (!_lifetimeCts.IsCancellationRequested)
        {
            _lifetimeCts.Cancel();
        }

        var shutdownEx = _faultException ?? new ObjectDisposedException(nameof(LspJsonRpcConnection));
        foreach (var kv in _pendingRequests)
        {
            if (_pendingRequests.TryRemove(kv.Key, out var pending))
            {
                pending.Completion.TrySetException(shutdownEx);
            }
        }

        try
        {
            await Task.WhenAll(_readerTask, _writerTask, _notificationTask)
                .WaitAsync(TimeSpan.FromSeconds(2))
                .ConfigureAwait(false);
        }
        catch
        {
        }

        _lifetimeCts.Dispose();
    }

    private sealed class PendingRequest(JsonRpcId id)
    {
        public JsonRpcId Id { get; } = id;
        public TaskCompletionSource<JsonRpcResponse> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
