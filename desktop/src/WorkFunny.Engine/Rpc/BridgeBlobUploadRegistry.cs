using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WorkFunny.Contracts.Protocol;

namespace WorkFunny.Engine.Rpc;

/// <summary>
/// Response payload returned by <c>bridge.createUploadTicket</c>.
/// </summary>
public sealed record BridgeUploadTicketResult(
    string Ticket,
    string UploadPath,
    int ExpiresInMs);

/// <summary>
/// Validation outcome for a same-origin <c>POST /__bridge/blob</c> uplink request.
/// </summary>
public sealed record BridgeBlobValidationResult(
    bool IsValid,
    int StatusCode,
    string ReasonPhrase,
    string ErrorCode,
    string? ErrorMessage,
    RpcRequest? Request = null,
    string? RawJson = null)
{
    public static BridgeBlobValidationResult Success(RpcRequest request, string rawJson)
        => new(true, 200, "OK", string.Empty, null, request, rawJson);

    public static BridgeBlobValidationResult Failure(
        int statusCode,
        string reasonPhrase,
        string errorCode,
        string errorMessage)
        => new(false, statusCode, reasonPhrase, errorCode, errorMessage);
}

/// <summary>
/// Manages single-use 256-bit upload tickets and strict same-origin validation for >1MB UI-to-Host
/// RPC payloads delivered via <c>POST /__bridge/blob</c> inside WebView2 <c>WebResourceRequested</c>.
/// </summary>
public sealed class BridgeBlobUploadRegistry
{
    public const string UploadPath = "/__bridge/blob";
    public const long MaxUplinkPayloadBytes = 16L * 1024 * 1024;
    public static readonly TimeSpan DefaultTicketTtl = TimeSpan.FromSeconds(30);

    private sealed record TicketEntry(
        string RpcRequestId,
        long ExpectedByteLength,
        DateTimeOffset CreatedAtUtc);

    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _ticketTtl;
    private readonly ConcurrentDictionary<string, TicketEntry> _tickets = new(StringComparer.Ordinal);

    public BridgeBlobUploadRegistry(TimeProvider? timeProvider = null, TimeSpan? ticketTtl = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _ticketTtl = ticketTtl ?? DefaultTicketTtl;
        if (_ticketTtl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ticketTtl), "Ticket TTL must be positive.");
        }
    }

    /// <summary>
    /// Issues a single-use 256-bit Base64Url upload ticket bound to <paramref name="rpcRequestId"/>
    /// and <paramref name="expectedByteLength"/>.
    /// </summary>
    public BridgeUploadTicketResult CreateTicket(string rpcRequestId, long expectedByteLength)
    {
        if (string.IsNullOrWhiteSpace(rpcRequestId))
        {
            throw new ArgumentException("rpcRequestId is required.", nameof(rpcRequestId));
        }

        if (expectedByteLength <= 0 || expectedByteLength > MaxUplinkPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(expectedByteLength),
                $"expectedByteLength must be between 1 and {MaxUplinkPayloadBytes} bytes.");
        }

        var now = _timeProvider.GetUtcNow();
        PruneExpiredTickets(now);

        var randomBytes = RandomNumberGenerator.GetBytes(32);
        var ticket = Base64Url.EncodeToString(randomBytes);
        var entry = new TicketEntry(rpcRequestId.Trim(), expectedByteLength, now);

        if (!_tickets.TryAdd(ticket, entry))
        {
            throw new InvalidOperationException("Failed to allocate unique upload ticket.");
        }

        var expiresInMs = (int)Math.Ceiling(_ticketTtl.TotalMilliseconds);
        return new BridgeUploadTicketResult(ticket, UploadPath, expiresInMs);
    }

    /// <summary>
    /// Handles a <c>bridge.createUploadTicket</c> RPC request after verifying parameter types and duplicate keys.
    /// </summary>
    public RpcResponse HandleCreateUploadTicketRpc(RpcRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            if (request.Params is not JsonElement paramsEl || paramsEl.ValueKind != JsonValueKind.Object)
            {
                return RpcResponse.Fail(request.Id, "INVALID_PARAMS", "Request params must be a JSON object.");
            }

            RpcDispatcher.EnsureNoDuplicateCaseInsensitiveJsonKeys(paramsEl, "params");

            if (!TryGetPropertyCaseInsensitive(paramsEl, "rpcRequestId", out var rpcRequestIdEl) ||
                rpcRequestIdEl.ValueKind != JsonValueKind.String)
            {
                return RpcResponse.Fail(request.Id, "INVALID_PARAMS", "rpcRequestId string parameter is required.");
            }

            if (!TryGetPropertyCaseInsensitive(paramsEl, "expectedByteLength", out var byteLenEl) ||
                byteLenEl.ValueKind != JsonValueKind.Number ||
                !byteLenEl.TryGetInt64(out var expectedByteLength))
            {
                return RpcResponse.Fail(request.Id, "INVALID_PARAMS", "expectedByteLength integer parameter is required.");
            }

            var ticketResult = CreateTicket(rpcRequestIdEl.GetString()!, expectedByteLength);
            return RpcResponse.Success(request.Id, ticketResult);
        }
        catch (ArgumentException ex)
        {
            return RpcResponse.Fail(request.Id, "INVALID_PARAMS", ex.Message);
        }
        catch (JsonException ex)
        {
            return RpcResponse.Fail(request.Id, "INVALID_PARAMS", ex.Message);
        }
    }

    /// <summary>
    /// Atomically consumes the upload ticket first (single-use even on failure) and validates method,
    /// Origin/Referer, TTL, exact byte length, UTF-8 decoding, duplicate JSON keys, and matching RPC id.
    /// </summary>
    public BridgeBlobValidationResult ConsumeAndValidateUpload(
        string? httpMethod,
        string? ticket,
        string? originHeader,
        string? refererHeader,
        ReadOnlySpan<byte> bodyBytes,
        bool isDebugBuild,
        string? devUrl)
    {
        TicketEntry? entry = null;
        var hasTicketToken = !string.IsNullOrWhiteSpace(ticket);
        var ticketFound = hasTicketToken && _tickets.TryRemove(ticket!.Trim(), out entry);

        if (!string.Equals(httpMethod, "POST", StringComparison.OrdinalIgnoreCase))
        {
            return BridgeBlobValidationResult.Failure(
                405,
                "Method Not Allowed",
                "METHOD_NOT_ALLOWED",
                "Only POST is allowed for bridge blob uploads.");
        }

        if (originHeader is not null && !WebViewSecurityPolicy.IsOriginAllowed(originHeader, isDebugBuild, devUrl))
        {
            return BridgeBlobValidationResult.Failure(
                403,
                "Forbidden",
                "PERMISSION_DENIED",
                "Upload Origin header is not allowed.");
        }

        if (refererHeader is not null && !WebViewSecurityPolicy.IsOriginAllowed(refererHeader, isDebugBuild, devUrl))
        {
            return BridgeBlobValidationResult.Failure(
                403,
                "Forbidden",
                "PERMISSION_DENIED",
                "Upload Referer header is not allowed.");
        }

        if (!hasTicketToken || !ticketFound || entry is null)
        {
            return BridgeBlobValidationResult.Failure(
                403,
                "Forbidden",
                "INVALID_TICKET",
                "Upload ticket is missing, invalid, or already consumed.");
        }

        var now = _timeProvider.GetUtcNow();
        if (now - entry.CreatedAtUtc >= _ticketTtl)
        {
            return BridgeBlobValidationResult.Failure(
                403,
                "Forbidden",
                "TICKET_EXPIRED",
                "Upload ticket has expired.");
        }

        if (bodyBytes.Length == 0)
        {
            return BridgeBlobValidationResult.Failure(
                400,
                "Bad Request",
                "INVALID_REQUEST",
                "Upload body cannot be empty.");
        }

        if (bodyBytes.Length > MaxUplinkPayloadBytes)
        {
            return BridgeBlobValidationResult.Failure(
                413,
                "Payload Too Large",
                "PAYLOAD_TOO_LARGE",
                $"Upload body exceeds the {MaxUplinkPayloadBytes} byte limit.");
        }

        if (bodyBytes.Length != entry.ExpectedByteLength)
        {
            return BridgeBlobValidationResult.Failure(
                400,
                "Bad Request",
                "INVALID_REQUEST",
                $"Upload body size {bodyBytes.Length} does not match expected {entry.ExpectedByteLength} bytes.");
        }

        string rawJson;
        try
        {
            rawJson = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(bodyBytes);
        }
        catch (DecoderFallbackException)
        {
            return BridgeBlobValidationResult.Failure(
                400,
                "Bad Request",
                "PARSE_ERROR",
                "Upload body is not valid UTF-8.");
        }

        if (!TryParseVerifiedRpcRequest(
                rawJson,
                out var parsedRequest,
                out _,
                out var parseErrorCode,
                out var parseErrorMessage) ||
            parsedRequest is null)
        {
            return BridgeBlobValidationResult.Failure(
                400,
                "Bad Request",
                parseErrorCode ?? "PARSE_ERROR",
                parseErrorMessage ?? "Invalid RPC request payload.");
        }

        if (!string.Equals(parsedRequest.Id, entry.RpcRequestId, StringComparison.Ordinal))
        {
            return BridgeBlobValidationResult.Failure(
                400,
                "Bad Request",
                "INVALID_REQUEST",
                "Uploaded RPC request id does not match ticket.");
        }

        if (string.Equals(parsedRequest.Method, "bridge.createUploadTicket", StringComparison.Ordinal))
        {
            return BridgeBlobValidationResult.Failure(
                400,
                "Bad Request",
                "INVALID_REQUEST",
                "bridge.createUploadTicket cannot be invoked over blob uplink.");
        }

        return BridgeBlobValidationResult.Success(parsedRequest, rawJson);
    }

    /// <summary>
    /// Parses a JSON-RPC request envelope while rejecting duplicate case-insensitive keys across the payload.
    /// </summary>
    public static bool TryParseVerifiedRpcRequest(
        string rawJson,
        out RpcRequest? request,
        out string? parsedRequestId,
        out string? errorCode,
        out string? errorMessage)
    {
        request = null;
        parsedRequestId = null;
        errorCode = null;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(rawJson))
        {
            errorCode = "INVALID_REQUEST";
            errorMessage = "Request payload is empty.";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                errorCode = "INVALID_REQUEST";
                errorMessage = "RPC request must be a JSON object.";
                return false;
            }

            if (doc.RootElement.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
            {
                parsedRequestId = idEl.GetString();
            }

            RpcDispatcher.EnsureNoDuplicateCaseInsensitiveJsonKeys(doc.RootElement, "request");
            request = doc.RootElement.Deserialize<RpcRequest>(RpcJsonOptions.Default);
        }
        catch (ArgumentException ex)
        {
            errorCode = "INVALID_PARAMS";
            errorMessage = ex.Message;
            return false;
        }
        catch (JsonException ex)
        {
            errorCode = "PARSE_ERROR";
            errorMessage = ex.Message;
            return false;
        }

        if (request is null || string.IsNullOrWhiteSpace(request.Id) || string.IsNullOrWhiteSpace(request.Method))
        {
            parsedRequestId ??= request?.Id;
            errorCode = "INVALID_REQUEST";
            errorMessage = "Request id and method are required.";
            return false;
        }

        parsedRequestId = request.Id;
        return true;
    }

    /// <summary>
    /// Parses a JSON-RPC cancel control frame (<c>{"type":"cancel","id":"..."}</c>) while rejecting
    /// duplicate case-insensitive keys. Returns <c>false</c> with null error fields for non-cancel payloads
    /// so normal RPC requests (including malformed ones missing <c>method</c>) fall through to
    /// <see cref="TryParseVerifiedRpcRequest"/>.
    /// </summary>
    public static bool TryParseCancelFrame(
        string rawJson,
        out string? cancelRequestId,
        out string? errorCode,
        out string? errorMessage)
    {
        cancelRequestId = null;
        errorCode = null;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var isCancelType = false;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, "type", StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind == JsonValueKind.String &&
                    string.Equals(prop.Value.GetString(), "cancel", StringComparison.OrdinalIgnoreCase))
                {
                    isCancelType = true;
                    break;
                }
            }

            if (!isCancelType)
            {
                return false;
            }

            if (TryGetPropertyCaseInsensitive(doc.RootElement, "id", out var idEl) &&
                idEl.ValueKind == JsonValueKind.String)
            {
                cancelRequestId = idEl.GetString();
            }

            RpcDispatcher.EnsureNoDuplicateCaseInsensitiveJsonKeys(doc.RootElement, "request");

            if (string.IsNullOrWhiteSpace(cancelRequestId))
            {
                errorCode = "INVALID_REQUEST";
                errorMessage = "Cancel message requires non-empty id.";
                return false;
            }

            return true;
        }
        catch (ArgumentException ex)
        {
            errorCode = "INVALID_PARAMS";
            errorMessage = ex.Message;
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private void PruneExpiredTickets(DateTimeOffset now)
    {
        foreach (var kvp in _tickets)
        {
            if (now - kvp.Value.CreatedAtUtc >= _ticketTtl)
            {
                _tickets.TryRemove(kvp.Key, out _);
            }
        }
    }

    private static bool TryGetPropertyCaseInsensitive(JsonElement obj, string propertyName, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }
}
