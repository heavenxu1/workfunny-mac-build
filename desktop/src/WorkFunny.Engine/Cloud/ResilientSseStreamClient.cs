using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace WorkFunny.Engine.Cloud;

public sealed class SseStreamInterruptedException : Exception
{
    public SseStreamInterruptedException(
        string reason,
        int partialChars,
        bool sawAnyDelta,
        Exception? innerException = null)
        : base($"SSE stream interrupted ({reason}) after {partialChars} chars.", innerException)
    {
        Reason = reason;
        PartialChars = partialChars;
        SawAnyDelta = sawAnyDelta;
    }

    public string Reason { get; }
    public int PartialChars { get; }
    public bool SawAnyDelta { get; }
}

public sealed record ResilientSseOptions(
    TimeSpan IdleTimeout,
    int MaxPreCommitRetries = 3,
    Func<int, TimeSpan>? DelayProvider = null)
{
    public static ResilientSseOptions Default { get; } = new(TimeSpan.FromSeconds(45), 3);
}

public sealed record ResilientSseChunk(
    SseChatChunk Chunk,
    int? CacheCreationInputTokens = null);

internal sealed record ResilientSseParseResult(
    SseChatChunk? Chunk,
    int? CacheCreationInputTokens = null,
    bool IsMessageStop = false);

/// <summary>
/// Resilient SSE stream client supporting pre-first-token retries with X-Idempotency-Key and Retry-After,
/// post-first-token no-replay interruption detection, per-line idle timeouts, premature EOF detection,
/// and OpenAI / DeepSeek / Anthropic usage parsing.
/// </summary>
public sealed class ResilientSseStreamClient
{
    private readonly HttpClient _http;
    private readonly ResilientSseOptions _options;
    private readonly TimeProvider _timeProvider;

    public ResilientSseStreamClient(
        HttpClient httpClient,
        ResilientSseOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options ?? ResilientSseOptions.Default;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public IAsyncEnumerable<SseChatChunk> StreamAsync(
        Func<HttpRequestMessage> requestFactory,
        string? idempotencyKey = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(requestFactory);
        return StreamAsync(_ => Task.FromResult(requestFactory()), idempotencyKey, ct);
    }

    public async IAsyncEnumerable<SseChatChunk> StreamAsync(
        Func<CancellationToken, Task<HttpRequestMessage>> requestFactory,
        string? idempotencyKey = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var item in StreamDetailedAsync(requestFactory, idempotencyKey, ct).ConfigureAwait(false))
        {
            yield return item.Chunk;
        }
    }

    public IAsyncEnumerable<ResilientSseChunk> StreamDetailedAsync(
        Func<HttpRequestMessage> requestFactory,
        string? idempotencyKey = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(requestFactory);
        return StreamDetailedAsync(_ => Task.FromResult(requestFactory()), idempotencyKey, ct);
    }

    public async IAsyncEnumerable<ResilientSseChunk> StreamDetailedAsync(
        Func<CancellationToken, Task<HttpRequestMessage>> requestFactory,
        string? idempotencyKey = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(requestFactory);

        var effectiveKey = string.IsNullOrWhiteSpace(idempotencyKey)
            ? Guid.NewGuid().ToString("N")
            : idempotencyKey.Trim();

        var maxRetries = Math.Max(0, _options.MaxPreCommitRetries);
        var hasCommittedOutput = false;
        var sawAnyDelta = false;
        var partialChars = 0;

        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            HttpResponseMessage? response = null;
            TimeSpan? retryDelay = null;
            var shouldRetry = false;

            try
            {
                using var req = await requestFactory(ct).ConfigureAwait(false);
                req.Headers.Remove("X-Idempotency-Key");
                req.Headers.TryAddWithoutValidation("X-Idempotency-Key", effectiveKey);

                response = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    if (!hasCommittedOutput && IsRetryableStatusCode(response.StatusCode) && attempt < maxRetries)
                    {
                        retryDelay = ComputeRetryDelay(attempt, response);
                        shouldRetry = true;
                    }
                    else
                    {
                        var errBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                        var (code, message) = ParseErrorBody(response.StatusCode, errBody);
                        throw new CloudApiException(response.StatusCode, code, message);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                response?.Dispose();
                throw;
            }
            catch (Exception ex) when (!hasCommittedOutput && IsRetryableTransportException(ex, ct) && attempt < maxRetries)
            {
                response?.Dispose();
                response = null;
                retryDelay = ComputeRetryDelay(attempt, response: null);
                shouldRetry = true;
            }
            catch
            {
                response?.Dispose();
                throw;
            }

            if (shouldRetry)
            {
                response?.Dispose();
                if (retryDelay is { } delay && delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, _timeProvider, ct).ConfigureAwait(false);
                }
                continue;
            }

            using (response)
            {
                await using var stream = await response!.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var reader = new StreamReader(stream, Encoding.UTF8);

                var sawDone = false;
                string? currentEvent = null;
                var retryBeforeFirstToken = false;
                TimeSpan? preCommitRetryDelay = null;

                while (true)
                {
                    ct.ThrowIfCancellationRequested();

                    string? line = null;
                    var idleTimedOut = false;
                    Exception? readException = null;

                    try
                    {
                        line = await ReadLineWithIdleTimeoutAsync(reader, _options.IdleTimeout, _timeProvider, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (OperationCanceledException)
                    {
                        idleTimedOut = true;
                    }
                    catch (Exception ex) when (ex is IOException or HttpRequestException)
                    {
                        readException = ex;
                    }

                    if (idleTimedOut)
                    {
                        if (!hasCommittedOutput && attempt < maxRetries)
                        {
                            retryBeforeFirstToken = true;
                            preCommitRetryDelay = ComputeRetryDelay(attempt, response: null);
                            break;
                        }

                        throw new SseStreamInterruptedException("idle_timeout", partialChars, sawAnyDelta);
                    }

                    if (readException is not null)
                    {
                        if (!hasCommittedOutput && attempt < maxRetries)
                        {
                            retryBeforeFirstToken = true;
                            preCommitRetryDelay = ComputeRetryDelay(attempt, response: null);
                            break;
                        }

                        throw new SseStreamInterruptedException("stream_read_error", partialChars, sawAnyDelta, readException);
                    }

                    if (line is null)
                    {
                        if (sawDone)
                        {
                            yield break;
                        }

                        if (!hasCommittedOutput && attempt < maxRetries)
                        {
                            retryBeforeFirstToken = true;
                            preCommitRetryDelay = ComputeRetryDelay(attempt, response: null);
                            break;
                        }

                        throw new SseStreamInterruptedException("premature_eof", partialChars, sawAnyDelta);
                    }

                    if (string.IsNullOrWhiteSpace(line))
                    {
                        currentEvent = null;
                        continue;
                    }

                    // SSE comment (e.g. ": keepalive") resets the idle timer without committing output.
                    if (line.StartsWith(':'))
                    {
                        continue;
                    }

                    if (line.StartsWith("event:", StringComparison.OrdinalIgnoreCase))
                    {
                        currentEvent = line["event:".Length..].Trim();
                        continue;
                    }

                    if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var data = line.Length > 5 && line[5] == ' ' ? line[6..] : line[5..];
                    data = data.Trim();
                    if (string.IsNullOrEmpty(data))
                    {
                        continue;
                    }

                    if (string.Equals(data, "[DONE]", StringComparison.Ordinal))
                    {
                        sawDone = true;
                        yield break;
                    }

                    var parsed = ParseSsePayload(data, currentEvent);
                    if (parsed.IsMessageStop)
                    {
                        sawDone = true;
                        yield break;
                    }

                    if (parsed.Chunk is not null)
                    {
                        if (!string.IsNullOrEmpty(parsed.Chunk.DeltaText))
                        {
                            hasCommittedOutput = true;
                            sawAnyDelta = true;
                            partialChars += parsed.Chunk.DeltaText.Length;
                        }

                        if (!string.IsNullOrEmpty(parsed.Chunk.ReasoningDelta))
                        {
                            hasCommittedOutput = true;
                            sawAnyDelta = true;
                            partialChars += parsed.Chunk.ReasoningDelta.Length;
                        }
                        else if (string.IsNullOrEmpty(parsed.Chunk.DeltaText) && parsed.Chunk.ToolCalls is { Count: > 0 })
                        {
                            hasCommittedOutput = true;
                        }

                        yield return new ResilientSseChunk(parsed.Chunk, parsed.CacheCreationInputTokens);
                    }
                }

                if (retryBeforeFirstToken)
                {
                    if (preCommitRetryDelay is { } delay && delay > TimeSpan.Zero)
                    {
                        await Task.Delay(delay, _timeProvider, ct).ConfigureAwait(false);
                    }
                    continue;
                }
            }
        }
    }

    internal static ResilientSseParseResult ParseSsePayload(string json, string? eventType = null)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("error", out var errorEl) && errorEl.ValueKind == JsonValueKind.Object)
        {
            ThrowMappedSseError(errorEl);
        }

        var rootType = root.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String
            ? typeEl.GetString()
            : eventType;

        if (string.Equals(rootType, "error", StringComparison.OrdinalIgnoreCase))
        {
            ThrowMappedSseError(root);
        }

        if (string.Equals(rootType, "message_stop", StringComparison.OrdinalIgnoreCase))
        {
            return new ResilientSseParseResult(null, IsMessageStop: true);
        }

        string? deltaText = null;
        string? reasoningDelta = null;
        string? finishReason = null;
        List<SseToolCallDelta>? toolCallDeltas = null;

        // OpenAI / DeepSeek / Gemini proxy format
        if (root.TryGetProperty("choices", out var choices) &&
            choices.ValueKind == JsonValueKind.Array &&
            choices.GetArrayLength() > 0)
        {
            var first = choices[0];
            if (first.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
            {
                if (delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                {
                    deltaText = content.GetString();
                }

                reasoningDelta = TryExtractOpenAiReasoningDelta(delta);

                if (delta.TryGetProperty("tool_calls", out var tcArray) && tcArray.ValueKind == JsonValueKind.Array)
                {
                    toolCallDeltas = new List<SseToolCallDelta>(tcArray.GetArrayLength());
                    foreach (var tc in tcArray.EnumerateArray())
                    {
                        var index = tc.TryGetProperty("index", out var idxEl) && idxEl.TryGetInt32(out var iv) ? iv : 0;
                        var id = tc.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
                        string? name = null;
                        string? argsDelta = null;
                        if (tc.TryGetProperty("function", out var fnEl) && fnEl.ValueKind == JsonValueKind.Object)
                        {
                            if (fnEl.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String)
                            {
                                name = nEl.GetString();
                            }
                            if (fnEl.TryGetProperty("arguments", out var aEl) && aEl.ValueKind == JsonValueKind.String)
                            {
                                argsDelta = aEl.GetString();
                            }
                        }
                        toolCallDeltas.Add(new SseToolCallDelta(index, id, name, argsDelta));
                    }
                }
            }

            if (first.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String)
            {
                finishReason = fr.GetString();
            }
        }

        // Anthropic Messages SSE format
        if (string.Equals(rootType, "content_block_delta", StringComparison.OrdinalIgnoreCase) &&
            root.TryGetProperty("delta", out var anthDelta) &&
            anthDelta.ValueKind == JsonValueKind.Object)
        {
            var deltaType = anthDelta.TryGetProperty("type", out var dtEl) ? dtEl.GetString() : null;
            if (string.Equals(deltaType, "text_delta", StringComparison.OrdinalIgnoreCase) &&
                anthDelta.TryGetProperty("text", out var textEl) &&
                textEl.ValueKind == JsonValueKind.String)
            {
                deltaText = textEl.GetString();
            }
            else if (string.Equals(deltaType, "thinking_delta", StringComparison.OrdinalIgnoreCase) &&
                     anthDelta.TryGetProperty("thinking", out var thinkingEl) &&
                     thinkingEl.ValueKind == JsonValueKind.String)
            {
                var thinkingVal = thinkingEl.GetString();
                if (!string.IsNullOrEmpty(thinkingVal))
                {
                    reasoningDelta = thinkingVal;
                }
            }
            else if (string.Equals(deltaType, "input_json_delta", StringComparison.OrdinalIgnoreCase) &&
                     anthDelta.TryGetProperty("partial_json", out var pjEl) &&
                     pjEl.ValueKind == JsonValueKind.String)
            {
                var idx = root.TryGetProperty("index", out var iEl) && iEl.TryGetInt32(out var iv) ? iv : 0;
                toolCallDeltas = [new SseToolCallDelta(idx, null, null, pjEl.GetString())];
            }
        }
        else if (string.Equals(rootType, "content_block_start", StringComparison.OrdinalIgnoreCase) &&
                 root.TryGetProperty("content_block", out var cb) &&
                 cb.ValueKind == JsonValueKind.Object &&
                 cb.TryGetProperty("type", out var cbType) &&
                 string.Equals(cbType.GetString(), "tool_use", StringComparison.OrdinalIgnoreCase))
        {
            var idx = root.TryGetProperty("index", out var iEl) && iEl.TryGetInt32(out var iv) ? iv : 0;
            var id = cb.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            var name = cb.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
            toolCallDeltas = [new SseToolCallDelta(idx, id, name, null)];
        }
        else if (string.Equals(rootType, "message_delta", StringComparison.OrdinalIgnoreCase) &&
                 root.TryGetProperty("delta", out var msgDelta) &&
                 msgDelta.ValueKind == JsonValueKind.Object &&
                 msgDelta.TryGetProperty("stop_reason", out var srEl) &&
                 srEl.ValueKind == JsonValueKind.String)
        {
            finishReason = srEl.GetString();
        }

        int? promptTokens = null;
        int? completionTokens = null;
        int? cachedTokens = null;
        int? cacheCreationInputTokens = null;

        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            ExtractUsage(usage, ref promptTokens, ref completionTokens, ref cachedTokens, ref cacheCreationInputTokens);
        }

        if (root.TryGetProperty("message", out var messageEl) &&
            messageEl.ValueKind == JsonValueKind.Object &&
            messageEl.TryGetProperty("usage", out var msgUsage) &&
            msgUsage.ValueKind == JsonValueKind.Object)
        {
            ExtractUsage(msgUsage, ref promptTokens, ref completionTokens, ref cachedTokens, ref cacheCreationInputTokens);
        }

        if (deltaText is null &&
            reasoningDelta is null &&
            finishReason is null &&
            promptTokens is null &&
            completionTokens is null &&
            cachedTokens is null &&
            cacheCreationInputTokens is null &&
            toolCallDeltas is null)
        {
            return new ResilientSseParseResult(null);
        }

        var chunk = new SseChatChunk(
            deltaText,
            finishReason,
            promptTokens,
            completionTokens,
            toolCallDeltas,
            cachedTokens,
            ReasoningDelta: reasoningDelta);

        return new ResilientSseParseResult(chunk, cacheCreationInputTokens);
    }

    private static string? TryExtractOpenAiReasoningDelta(JsonElement delta)
    {
        if (delta.TryGetProperty("reasoning_content", out var rc) && rc.ValueKind == JsonValueKind.String)
        {
            var val = rc.GetString();
            if (!string.IsNullOrEmpty(val))
            {
                return val;
            }
        }

        if (delta.TryGetProperty("reasoning", out var rEl) && rEl.ValueKind == JsonValueKind.String)
        {
            var val = rEl.GetString();
            if (!string.IsNullOrEmpty(val))
            {
                return val;
            }
        }

        if (delta.TryGetProperty("thought", out var thoughtEl) && thoughtEl.ValueKind == JsonValueKind.String)
        {
            var val = thoughtEl.GetString();
            if (!string.IsNullOrEmpty(val))
            {
                return val;
            }
        }

        return null;
    }

    private static void ExtractUsage(
        JsonElement usage,
        ref int? promptTokens,
        ref int? completionTokens,
        ref int? cachedTokens,
        ref int? cacheCreationInputTokens)
    {
        if (usage.TryGetProperty("prompt_tokens", out var pt) && pt.TryGetInt32(out var ptv))
        {
            promptTokens = ptv;
        }
        else if (usage.TryGetProperty("input_tokens", out var it) && it.TryGetInt32(out var itv))
        {
            promptTokens = itv;
        }

        if (usage.TryGetProperty("completion_tokens", out var ctEl) && ctEl.TryGetInt32(out var ctv))
        {
            completionTokens = ctv;
        }
        else if (usage.TryGetProperty("output_tokens", out var ot) && ot.TryGetInt32(out var otv))
        {
            completionTokens = otv;
        }

        if (usage.TryGetProperty("prompt_tokens_details", out var ptd) &&
            ptd.ValueKind == JsonValueKind.Object &&
            ptd.TryGetProperty("cached_tokens", out var cachedEl) &&
            cachedEl.TryGetInt32(out var cachedVal))
        {
            cachedTokens = cachedVal;
        }
        else if (usage.TryGetProperty("cached_tokens", out var directCached) && directCached.TryGetInt32(out var dcv))
        {
            cachedTokens = dcv;
        }
        else if (usage.TryGetProperty("prompt_cache_hit_tokens", out var dsCached) && dsCached.TryGetInt32(out var dscv))
        {
            cachedTokens = dscv;
        }
        else if (usage.TryGetProperty("cache_read_input_tokens", out var anthRead) && anthRead.TryGetInt32(out var arv))
        {
            cachedTokens = arv;
        }

        if (usage.TryGetProperty("cache_creation_input_tokens", out var anthCreate) && anthCreate.TryGetInt32(out var acv))
        {
            cacheCreationInputTokens = acv;
        }
    }

    private static void ThrowMappedSseError(JsonElement errorEl)
    {
        var code = errorEl.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String
            ? c.GetString() ?? "STREAM_ERROR"
            : "STREAM_ERROR";

        var msg = errorEl.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
            ? m.GetString() ?? "Upstream stream error."
            : "Upstream stream error.";

        int? numericStatus = null;
        if (TryGetInt32Property(errorEl, "status", out var s1))
        {
            numericStatus = s1;
        }
        else if (TryGetInt32Property(errorEl, "status_code", out var s2))
        {
            numericStatus = s2;
        }
        else if (TryGetInt32Property(errorEl, "http_status", out var s3))
        {
            numericStatus = s3;
        }

        HttpStatusCode mappedStatus;
        if (numericStatus == 402 ||
            string.Equals(code, "INSUFFICIENT_CREDITS", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(code, "402", StringComparison.OrdinalIgnoreCase))
        {
            mappedStatus = HttpStatusCode.PaymentRequired;
        }
        else if (numericStatus is >= 400 and <= 599)
        {
            mappedStatus = (HttpStatusCode)numericStatus.Value;
        }
        else
        {
            mappedStatus = HttpStatusCode.BadGateway;
        }

        throw new CloudApiException(mappedStatus, code, msg);
    }

    private static bool TryGetInt32Property(JsonElement obj, string propName, out int value)
    {
        value = 0;
        if (!obj.TryGetProperty(propName, out var el))
        {
            return false;
        }

        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value))
        {
            return true;
        }

        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out value))
        {
            return true;
        }

        return false;
    }

    private static async Task<string?> ReadLineWithIdleTimeoutAsync(
        StreamReader reader,
        TimeSpan idleTimeout,
        TimeProvider timeProvider,
        CancellationToken callerCt)
    {
        if (idleTimeout <= TimeSpan.Zero || idleTimeout == Timeout.InfiniteTimeSpan)
        {
            return await reader.ReadLineAsync(callerCt).ConfigureAwait(false);
        }

        using var idleTimerCts = new CancellationTokenSource(idleTimeout, timeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(callerCt, idleTimerCts.Token);
        return await reader.ReadLineAsync(linkedCts.Token).ConfigureAwait(false);
    }

    private TimeSpan ComputeRetryDelay(int attemptIndex, HttpResponseMessage? response)
    {
        if (response?.Headers.RetryAfter is { } retryAfter)
        {
            if (retryAfter.Delta is { } delta)
            {
                return delta < TimeSpan.Zero
                    ? TimeSpan.Zero
                    : delta > TimeSpan.FromSeconds(60)
                        ? TimeSpan.FromSeconds(60)
                        : delta;
            }

            if (retryAfter.Date is { } date)
            {
                var diff = date - _timeProvider.GetUtcNow();
                return diff < TimeSpan.Zero
                    ? TimeSpan.Zero
                    : diff > TimeSpan.FromSeconds(60)
                        ? TimeSpan.FromSeconds(60)
                        : diff;
            }
        }

        if (_options.DelayProvider is not null)
        {
            var custom = _options.DelayProvider(attemptIndex + 1);
            return custom < TimeSpan.Zero ? TimeSpan.Zero : custom;
        }

        // Exponential backoff: 1s, 2s, 4s with Full Jitter [0, baseMs]
        var baseMs = 1000.0 * (1 << Math.Min(attemptIndex, 4));
        var jitterMs = Random.Shared.NextDouble() * baseMs;
        return TimeSpan.FromMilliseconds(jitterMs);
    }

    private static bool IsRetryableStatusCode(HttpStatusCode statusCode)
        => statusCode is
            HttpStatusCode.RequestTimeout or       // 408
            HttpStatusCode.TooManyRequests or      // 429
            HttpStatusCode.InternalServerError or  // 500
            HttpStatusCode.BadGateway or           // 502
            HttpStatusCode.ServiceUnavailable or   // 503
            HttpStatusCode.GatewayTimeout;         // 504

    private static bool IsRetryableTransportException(Exception ex, CancellationToken callerCt)
    {
        if (ex is HttpRequestException)
        {
            return true;
        }

        if (ex is OperationCanceledException && !callerCt.IsCancellationRequested)
        {
            return true;
        }

        return false;
    }

    private static (string Code, string Message) ParseErrorBody(HttpStatusCode statusCode, string body)
    {
        var defaultCode = statusCode switch
        {
            HttpStatusCode.PaymentRequired => "INSUFFICIENT_CREDITS",
            HttpStatusCode.Unauthorized => "UNAUTHORIZED",
            HttpStatusCode.Forbidden => "FORBIDDEN",
            HttpStatusCode.Conflict => "CONFLICT",
            _ => $"HTTP_{(int)statusCode}"
        };

        if (string.IsNullOrWhiteSpace(body))
        {
            return (defaultCode, $"Request failed with HTTP {(int)statusCode}.");
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
            {
                var c = err.TryGetProperty("code", out var cEl) ? cEl.GetString() : null;
                var m = err.TryGetProperty("message", out var mEl) ? mEl.GetString() : null;
                return (c ?? defaultCode, m ?? $"Request failed with HTTP {(int)statusCode}.");
            }

            var topCode = root.TryGetProperty("code", out var tc) ? tc.GetString() : null;
            var topMsg = root.TryGetProperty("message", out var tm) ? tm.GetString()
                : root.TryGetProperty("detail", out var td) ? td.GetString() : null;
            return (topCode ?? defaultCode, topMsg ?? body);
        }
        catch (JsonException)
        {
            return (defaultCode, body);
        }
    }
}
