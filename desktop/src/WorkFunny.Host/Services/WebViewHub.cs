using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Diagnostics;
using WorkFunny.Engine.Rpc;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Host.Services;

/// <summary>
/// Manages window-scoped WebView2 RPC connections, enforcing per-window <see cref="RpcTrustLevel"/>,
/// routing RPC responses strictly to the originating <c>connectionId</c>, and broadcasting events
/// only to subscribed connections.
/// </summary>
public sealed class WebViewHub : IDisposable
{
    private sealed class ConnectionEntry
    {
        public ConnectionEntry(
            string connectionId,
            RpcTrustLevel trustLevel,
            Action<string> sendJson,
            CoreWebView2? coreWebView2,
            IEnumerable<string>? subscribedEvents)
        {
            ConnectionId = connectionId;
            TrustLevel = trustLevel;
            SendJson = sendJson;
            CoreWebView2 = coreWebView2;
            if (trustLevel != RpcTrustLevel.CompanionWebView && subscribedEvents is not null)
            {
                foreach (var pattern in subscribedEvents)
                {
                    if (!string.IsNullOrWhiteSpace(pattern))
                    {
                        Subscriptions.Add(pattern.Trim());
                    }
                }
            }
        }

        public string ConnectionId { get; }
        public RpcTrustLevel TrustLevel { get; }
        public Action<string> SendJson { get; }
        public CoreWebView2? CoreWebView2 { get; }
        public object SubscriptionLock { get; } = new();
        public HashSet<string> Subscriptions { get; } = new(StringComparer.Ordinal);

        public bool IsSubscribedTo(string eventName)
        {
            if (TrustLevel == RpcTrustLevel.CompanionWebView || string.IsNullOrWhiteSpace(eventName))
            {
                return false;
            }

            lock (SubscriptionLock)
            {
                if (Subscriptions.Contains("*"))
                {
                    return true;
                }

                if (Subscriptions.Contains(eventName))
                {
                    return true;
                }

                foreach (var pattern in Subscriptions)
                {
                    if (pattern.EndsWith(".*", StringComparison.Ordinal))
                    {
                        var prefix = pattern[..^1];
                        if (eventName.StartsWith(prefix, StringComparison.Ordinal))
                        {
                            return true;
                        }
                    }
                }

                return false;
            }
        }
    }

    private readonly record struct InFlightKey(string ConnectionId, string RequestId);

    private readonly HostRpcRouter _router;
    private readonly LocalDiagnosticLogger _logger;
    private readonly Action<Action>? _marshalToUiThread;
    private readonly ConcurrentDictionary<string, ConnectionEntry> _connections = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<CoreWebView2, string> _coreToConnectionId = new();
    private readonly ConcurrentDictionary<InFlightKey, CancellationTokenSource> _inFlightRequests = new();
    private volatile bool _disposed;

    public WebViewHub(
        HostRpcRouter router,
        LocalDiagnosticLogger? logger = null,
        Action<Action>? marshalToUiThread = null)
    {
        _router = router ?? throw new ArgumentNullException(nameof(router));
        _logger = logger ?? LocalDiagnosticLogger.Default;
        _marshalToUiThread = marshalToUiThread;
    }

    public int ConnectionCount => _connections.Count;

    /// <summary>
    /// Registers a logical WebView connection with an explicit <see cref="RpcTrustLevel"/> and JSON sink.
    /// </summary>
    public void RegisterConnection(
        string connectionId,
        RpcTrustLevel trustLevel,
        Action<string> sendJson,
        IEnumerable<string>? subscribedEvents = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(connectionId))
        {
            throw new ArgumentException("ConnectionId is required.", nameof(connectionId));
        }
        ArgumentNullException.ThrowIfNull(sendJson);

        var entry = new ConnectionEntry(connectionId, trustLevel, sendJson, coreWebView2: null, subscribedEvents);
        _connections[connectionId] = entry;
    }

    /// <summary>
    /// Registers a live <see cref="CoreWebView2"/> instance with window-scoped trust.
    /// For <see cref="RpcTrustLevel.CompanionWebView"/>, WebMessage and HostObjects are explicitly disabled.
    /// </summary>
    public void RegisterCoreWebView2(
        string connectionId,
        RpcTrustLevel trustLevel,
        CoreWebView2 coreWebView2,
        IEnumerable<string>? subscribedEvents = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(connectionId))
        {
            throw new ArgumentException("ConnectionId is required.", nameof(connectionId));
        }
        ArgumentNullException.ThrowIfNull(coreWebView2);

        if (trustLevel == RpcTrustLevel.CompanionWebView)
        {
            coreWebView2.Settings.IsWebMessageEnabled = false;
            coreWebView2.Settings.AreHostObjectsAllowed = false;
        }

        var entry = new ConnectionEntry(
            connectionId,
            trustLevel,
            json => PostCoreWebViewJson(coreWebView2, json),
            coreWebView2,
            subscribedEvents);

        _connections[connectionId] = entry;
        _coreToConnectionId[coreWebView2] = connectionId;
    }

    public bool TryGetConnection(string connectionId, out RpcTrustLevel trustLevel)
    {
        if (!string.IsNullOrWhiteSpace(connectionId) &&
            _connections.TryGetValue(connectionId, out var entry))
        {
            trustLevel = entry.TrustLevel;
            return true;
        }

        trustLevel = default;
        return false;
    }

    public bool TryResolveConnectionId(CoreWebView2? coreWebView2, out string connectionId)
    {
        if (coreWebView2 is not null &&
            _coreToConnectionId.TryGetValue(coreWebView2, out var id))
        {
            connectionId = id;
            return true;
        }

        connectionId = string.Empty;
        return false;
    }

    public void UnregisterConnection(string connectionId)
    {
        if (string.IsNullOrWhiteSpace(connectionId))
        {
            return;
        }

        if (_connections.TryRemove(connectionId, out var removed))
        {
            if (removed.CoreWebView2 is not null)
            {
                _coreToConnectionId.TryRemove(removed.CoreWebView2, out _);
            }
        }

        foreach (var kv in _inFlightRequests)
        {
            if (string.Equals(kv.Key.ConnectionId, connectionId, StringComparison.Ordinal))
            {
                if (_inFlightRequests.TryRemove(kv.Key, out var cts))
                {
                    try
                    {
                        cts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }
        }
    }

    public void SubscribeEvents(string connectionId, IEnumerable<string> eventNames)
    {
        if (string.IsNullOrWhiteSpace(connectionId) || eventNames is null)
        {
            return;
        }

        if (!_connections.TryGetValue(connectionId, out var entry) ||
            entry.TrustLevel == RpcTrustLevel.CompanionWebView)
        {
            return;
        }

        lock (entry.SubscriptionLock)
        {
            foreach (var name in eventNames)
            {
                if (!string.IsNullOrWhiteSpace(name))
                {
                    entry.Subscriptions.Add(name.Trim());
                }
            }
        }
    }

    public void UnsubscribeEvents(string connectionId, IEnumerable<string> eventNames)
    {
        if (string.IsNullOrWhiteSpace(connectionId) || eventNames is null)
        {
            return;
        }

        if (!_connections.TryGetValue(connectionId, out var entry))
        {
            return;
        }

        lock (entry.SubscriptionLock)
        {
            foreach (var name in eventNames)
            {
                if (!string.IsNullOrWhiteSpace(name))
                {
                    entry.Subscriptions.Remove(name.Trim());
                }
            }
        }
    }

    /// <summary>
    /// Handles a raw WebMessage received from a <see cref="CoreWebView2"/> sender.
    /// </summary>
    public Task HandleCoreWebMessageAsync(
        CoreWebView2? senderCore,
        string rawJson,
        CancellationToken ct = default)
        => HandleCoreWebMessageAsync(senderCore, rawJson, additionalFilePaths: null, ct);

    /// <summary>
    /// Handles a raw WebMessage received from a <see cref="CoreWebView2"/> sender with optional
    /// file paths extracted from <c>e.AdditionalObjects</c>.
    /// </summary>
    public Task HandleCoreWebMessageAsync(
        CoreWebView2? senderCore,
        string rawJson,
        IReadOnlyList<string>? additionalFilePaths,
        CancellationToken ct = default)
    {
        if (senderCore is null || !TryResolveConnectionId(senderCore, out var connectionId))
        {
            _logger.Warn("host.security", "Rejected WebMessage from unregistered CoreWebView2 instance.");
            return Task.CompletedTask;
        }

        return HandleInboundMessageAsync(connectionId, rawJson, additionalFilePaths, ct);
    }

    public Task HandleInboundMessageAsync(
        string connectionId,
        string rawJson,
        CancellationToken ct = default)
        => HandleInboundMessageAsync(connectionId, rawJson, additionalFilePaths: null, ct);

    /// <summary>
    /// Handles a raw JSON RPC or cancel frame for a registered <paramref name="connectionId"/>.
    /// Responses are sent exclusively to <paramref name="connectionId"/>.
    /// </summary>
    public async Task HandleInboundMessageAsync(
        string connectionId,
        string rawJson,
        IReadOnlyList<string>? additionalFilePaths,
        CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(connectionId))
        {
            return;
        }

        if (!_connections.TryGetValue(connectionId, out var entry))
        {
            _logger.Warn("host.security", $"Rejected WebMessage for unknown connectionId '{connectionId}'.");
            return;
        }

        if (entry.TrustLevel == RpcTrustLevel.CompanionWebView)
        {
            _logger.Warn("host.security", $"Blocked RPC message from CompanionWebView '{connectionId}'.");
            SendResponse(connectionId, RpcResponse.Fail(
                string.Empty,
                "PERMISSION_DENIED",
                "CompanionWebView has zero internal RPC permissions."));
            return;
        }

        if (BridgeBlobUploadRegistry.TryParseCancelFrame(
                rawJson,
                out var cancelRequestId,
                out var cancelErrorCode,
                out var cancelErrorMessage))
        {
            if (_inFlightRequests.TryGetValue(new InFlightKey(connectionId, cancelRequestId!), out var perRequestCts))
            {
                try
                {
                    perRequestCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            _router.TryCancelRequest(cancelRequestId!, connectionId);
            return;
        }

        if (!string.IsNullOrEmpty(cancelErrorCode))
        {
            SendResponse(connectionId, RpcResponse.Fail(
                cancelRequestId ?? string.Empty,
                cancelErrorCode,
                cancelErrorMessage ?? "Invalid cancel frame."));
            return;
        }

        if (!BridgeBlobUploadRegistry.TryParseVerifiedRpcRequest(
                rawJson,
                out var request,
                out var parsedId,
                out var errorCode,
                out var errorMessage) ||
            request is null)
        {
            SendResponse(connectionId, RpcResponse.Fail(
                parsedId ?? string.Empty,
                errorCode ?? "INVALID_REQUEST",
                errorMessage ?? "Invalid RPC request."));
            return;
        }

        await DispatchVerifiedRequestAsync(connectionId, request, ct, additionalFilePaths).ConfigureAwait(false);
    }

    public Task DispatchVerifiedRequestAsync(
        string connectionId,
        RpcRequest request,
        CancellationToken ct = default)
        => DispatchVerifiedRequestAsync(connectionId, request, ct, additionalFilePaths: null);

    /// <summary>
    /// Dispatches an already-parsed <see cref="RpcRequest"/> under the trust level bound to
    /// <paramref name="connectionId"/> and sends the <see cref="RpcResponse"/> only to <paramref name="connectionId"/>.
    /// </summary>
    public async Task DispatchVerifiedRequestAsync(
        string connectionId,
        RpcRequest request,
        CancellationToken ct,
        IReadOnlyList<string>? additionalFilePaths)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (_disposed || !_connections.TryGetValue(connectionId, out var entry))
        {
            return;
        }

        if (entry.TrustLevel == RpcTrustLevel.CompanionWebView)
        {
            _logger.Warn("host.security", $"Blocked RPC '{request.Method}' from CompanionWebView '{connectionId}'.");
            SendResponse(connectionId, RpcResponse.Fail(
                request.Id ?? string.Empty,
                "PERMISSION_DENIED",
                "CompanionWebView has zero internal RPC permissions."));
            return;
        }

        using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var key = new InFlightKey(connectionId, request.Id);
        _inFlightRequests[key] = requestCts;

        try
        {
            var context = new RpcExecutionContext(connectionId, entry.TrustLevel);
            var response = await _router.RouteAsync(request, context, requestCts.Token, additionalFilePaths).ConfigureAwait(false);
            SendResponse(connectionId, response);
        }
        catch (OperationCanceledException)
        {
            // Cancelled by client or app shutdown
        }
        catch (Exception ex)
        {
            _logger.Error("host.rpc", $"Unhandled host RPC error for {request.Method}", ex);
            SendResponse(connectionId, RpcResponse.Fail(request.Id, "INTERNAL_ERROR", ex.Message));
        }
        finally
        {
            _inFlightRequests.TryRemove(new KeyValuePair<InFlightKey, CancellationTokenSource>(key, requestCts));
        }
    }

    /// <summary>
    /// Sends an <see cref="RpcResponse"/> exclusively to the originating <paramref name="connectionId"/>.
    /// </summary>
    public void SendResponse(string connectionId, RpcResponse response)
    {
        if (_disposed || string.IsNullOrWhiteSpace(connectionId))
        {
            return;
        }

        if (_connections.TryGetValue(connectionId, out var entry))
        {
            var json = JsonSerializer.Serialize(response, RpcJsonOptions.Default);
            entry.SendJson(json);
        }
    }

    /// <summary>
    /// Broadcasts an <see cref="RpcEvent"/> only to connections subscribed to <see cref="RpcEvent.Event"/>.
    /// <see cref="RpcTrustLevel.CompanionWebView"/> never receives internal events.
    /// </summary>
    public void BroadcastEvent(RpcEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        if (_disposed || _connections.IsEmpty)
        {
            return;
        }

        string? serialized = null;
        foreach (var entry in _connections.Values)
        {
            if (!entry.IsSubscribedTo(evt.Event))
            {
                continue;
            }

            serialized ??= JsonSerializer.Serialize(evt, RpcJsonOptions.Default);
            entry.SendJson(serialized);
        }
    }

    private void PostCoreWebViewJson(CoreWebView2 core, string json)
    {
        if (_disposed)
        {
            return;
        }

        if (_marshalToUiThread is null)
        {
            SendCoreWebViewJsonOnUiThread(core, json);
            return;
        }

        _marshalToUiThread(() =>
        {
            if (!_disposed)
            {
                SendCoreWebViewJsonOnUiThread(core, json);
            }
        });
    }

    private void SendCoreWebViewJsonOnUiThread(CoreWebView2 core, string json)
    {
        try
        {
            if (SharedBufferPayloadHelper.RequiresSharedBuffer(json))
            {
                try
                {
                    var bytes = SharedBufferPayloadHelper.EncodeUtf8Payload(json);
                    using var sharedBuffer = core.Environment.CreateSharedBuffer((ulong)bytes.Length);
                    using (var stream = sharedBuffer.OpenStream())
                    {
                        stream.Write(bytes, 0, bytes.Length);
                    }

                    var metaJson = SharedBufferPayloadHelper.BuildMetaJson(bytes.Length, kind: "rpc");
                    core.PostSharedBufferToScript(sharedBuffer, CoreWebView2SharedBufferAccess.ReadOnly, metaJson);
                    return;
                }
                catch (Exception sbEx)
                {
                    // Older WebView2 runtimes (< 114) lack CreateSharedBuffer / PostSharedBufferToScript;
                    // fall back to standard PostWebMessageAsJson instead of dropping the response.
                    _logger.Warn("host.ipc", $"SharedBuffer unavailable, falling back to PostWebMessageAsJson: {sbEx.Message}");
                }
            }

            core.PostWebMessageAsJson(json);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[WebViewHub] PostWebMessageAsJson/SharedBuffer failed: {ex.Message}");
            _logger.Warn("host.ipc", $"PostWebMessageAsJson/SharedBuffer failed: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var kv in _inFlightRequests)
        {
            try
            {
                kv.Value.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        _inFlightRequests.Clear();
        _connections.Clear();
        _coreToConnectionId.Clear();
    }
}
