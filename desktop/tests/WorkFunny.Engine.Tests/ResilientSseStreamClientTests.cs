using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using WorkFunny.Engine.Cloud;

namespace WorkFunny.Engine.Tests;

public sealed class ResilientSseStreamClientTests
{
    [Fact]
    public async Task PreFirstToken_Two503And429WithRetryAfter_RecoversWithoutDuplicateText_AndSendsIdempotencyKey()
    {
        var attempt = 0;
        var seenKeys = new List<string?>();

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            attempt++;
            seenKeys.Add(req.Headers.TryGetValues("X-Idempotency-Key", out var vals) ? vals.FirstOrDefault() : null);

            if (attempt <= 2)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("temporary 503", Encoding.UTF8, "text/plain")
                };
            }

            if (attempt == 3)
            {
                var resp429 = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("rate limited", Encoding.UTF8, "text/plain")
                };
                resp429.Headers.TryAddWithoutValidation("Retry-After", "1");
                return resp429;
            }

            var sse = """
                data: {"choices":[{"delta":{"content":"Hello"}}]}

                data: {"choices":[{"delta":{"content":" world"},"finish_reason":"stop"}],"usage":{"prompt_tokens":12,"completion_tokens":4,"prompt_cache_hit_tokens":8}}

                data: [DONE]

                """;

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        });

        using var http = new HttpClient(handler);
        var startUtc = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
        var fakeTime = new FakeTimeProvider(startUtc);
        var options = new ResilientSseOptions(
            IdleTimeout: TimeSpan.FromSeconds(5),
            MaxPreCommitRetries: 3,
            DelayProvider: _ => TimeSpan.FromMilliseconds(10));
        var client = new ResilientSseStreamClient(http, options, fakeTime);

        var sw = Stopwatch.StartNew();
        var chunks = new List<SseChatChunk>();
        var streamTask = Task.Run(async () =>
        {
            await foreach (var chunk in client.StreamAsync(
                () => new HttpRequestMessage(HttpMethod.Post, "https://api.example.com/v1/chat/completions"),
                idempotencyKey: "sess1:turn1:step1"))
            {
                chunks.Add(chunk);
            }
        });

        await DriveSingleTimerStepsAsync(fakeTime, streamTask);
        sw.Stop();

        Assert.Equal(4, attempt);
        Assert.All(seenKeys, k => Assert.Equal("sess1:turn1:step1", k));
        Assert.Equal("Hello world", string.Concat(chunks.Select(c => c.DeltaText)));
        Assert.Equal(8, chunks[^1].CachedTokens);
        Assert.Equal(
            [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(1)],
            fakeTime.RecordedDueTimes.Take(3).ToArray());
        Assert.Equal(TimeSpan.FromMilliseconds(1020), fakeTime.GetUtcNow() - startUtc);
        Assert.True(sw.ElapsedMilliseconds < 4000, $"Expected deterministic FakeTimeProvider execution < 4000ms (simulated 10s+240ms), elapsed {sw.ElapsedMilliseconds}ms.");
    }

    [Fact]
    public async Task PreFirstToken_RetryAfterDateHeader_UsesInjectedTimeProvider()
    {
        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        var attempt = 0;

        var handler = new StubHttpMessageHandler((_, _) =>
        {
            attempt++;
            if (attempt == 1)
            {
                var resp429 = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("rate limited", Encoding.UTF8, "text/plain")
                };
                resp429.Headers.RetryAfter = new RetryConditionHeaderValue(fakeTime.GetUtcNow().AddSeconds(5));
                return resp429;
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n",
                    Encoding.UTF8,
                    "text/event-stream")
            };
        });

        using var http = new HttpClient(handler);
        var client = new ResilientSseStreamClient(
            http,
            new ResilientSseOptions(TimeSpan.FromSeconds(5), MaxPreCommitRetries: 2, DelayProvider: _ => TimeSpan.FromMilliseconds(10)),
            fakeTime);

        var sw = Stopwatch.StartNew();
        var sb = new StringBuilder();
        var streamTask = Task.Run(async () =>
        {
            await foreach (var chunk in client.StreamAsync(
                () => new HttpRequestMessage(HttpMethod.Post, "https://api.example.com/v1/chat/completions")))
            {
                sb.Append(chunk.DeltaText);
            }
        });

        await DriveSingleTimerStepsAsync(fakeTime, streamTask);
        sw.Stop();

        Assert.Equal(2, attempt);
        Assert.Equal("ok", sb.ToString());
        Assert.Equal(TimeSpan.FromSeconds(5), fakeTime.RecordedDueTimes[0]);
        Assert.Equal(TimeSpan.FromSeconds(5), fakeTime.GetUtcNow() - new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        Assert.True(sw.ElapsedMilliseconds < 4000, $"Expected deterministic FakeTimeProvider execution < 4000ms (simulated 10s+240ms), elapsed {sw.ElapsedMilliseconds}ms.");
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.PaymentRequired)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task NonRetryable4xx_NeverRetries(HttpStatusCode statusCode)
    {
        var attempts = 0;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            attempts++;
            return new HttpResponseMessage(statusCode)
            {
                Content = new StringContent("""{"error":{"code":"ERR_CODE","message":"fatal"}}""", Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        var client = new ResilientSseStreamClient(
            http,
            new ResilientSseOptions(TimeSpan.FromSeconds(5), 3, _ => TimeSpan.Zero));

        var ex = await Assert.ThrowsAsync<CloudApiException>(async () =>
        {
            await foreach (var _ in client.StreamAsync(
                () => new HttpRequestMessage(HttpMethod.Post, "https://api.example.com/v1/chat/completions"),
                "key-no-retry"))
            {
            }
        });

        Assert.Equal(1, attempts);
        Assert.Equal(statusCode, ex.StatusCode);
    }

    [Fact]
    public async Task DisconnectAfterFirstToken_NeverRetries_AndThrowsSseStreamInterruptedException()
    {
        var attempts = 0;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            attempts++;
            var stream = new FailingAfterFirstChunkStream("data: {\"choices\":[{\"delta\":{\"content\":\"Hello\"}}]}\n\n");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(stream)
            };
        });

        using var http = new HttpClient(handler);
        var client = new ResilientSseStreamClient(
            http,
            new ResilientSseOptions(TimeSpan.FromSeconds(5), 3, _ => TimeSpan.Zero));

        var received = new StringBuilder();
        var ex = await Assert.ThrowsAsync<SseStreamInterruptedException>(async () =>
        {
            await foreach (var chunk in client.StreamAsync(
                () => new HttpRequestMessage(HttpMethod.Post, "https://api.example.com/v1/chat/completions"),
                "key-post-commit"))
            {
                received.Append(chunk.DeltaText);
            }
        });

        Assert.Equal(1, attempts);
        Assert.Equal("Hello", received.ToString());
        Assert.True(ex.SawAnyDelta);
        Assert.Equal(5, ex.PartialChars);
    }

    [Fact]
    public async Task PrematureEofWithoutDone_ThrowsSseStreamInterruptedException_EvenWithFinishReasonStop()
    {
        var sseWithoutDone = """
            data: {"choices":[{"delta":{"content":"Partial answer"},"finish_reason":"stop"}]}

            """;

        var handler = new StubHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sseWithoutDone, Encoding.UTF8, "text/event-stream")
        });

        using var http = new HttpClient(handler);
        var client = new ResilientSseStreamClient(
            http,
            new ResilientSseOptions(TimeSpan.FromSeconds(5), 3, _ => TimeSpan.Zero));

        var chunks = new List<SseChatChunk>();
        var ex = await Assert.ThrowsAsync<SseStreamInterruptedException>(async () =>
        {
            await foreach (var chunk in client.StreamAsync(
                () => new HttpRequestMessage(HttpMethod.Post, "https://api.example.com/v1/chat/completions"),
                "key-eof"))
            {
                chunks.Add(chunk);
            }
        });

        Assert.Single(chunks);
        Assert.Equal("premature_eof", ex.Reason);
        Assert.Equal("Partial answer".Length, ex.PartialChars);
        Assert.True(ex.SawAnyDelta);
    }

    [Fact]
    public async Task KeepaliveComments_ResetIdleTimeout_WhileSilentTimeoutInterrupts()
    {
        var sw = Stopwatch.StartNew();

        // Case 1: keepalives every 60ms over 240ms total must succeed even with 350ms idle timeout
        var keepaliveTime = new FakeTimeProvider();
        var keepaliveHandler = new StubHttpMessageHandler((_, _) =>
        {
            var stream = new ScriptedSseStream(
            [
                (TimeSpan.FromMilliseconds(60), ": keepalive\n\n"),
                (TimeSpan.FromMilliseconds(60), ": keepalive\n\n"),
                (TimeSpan.FromMilliseconds(60), ": keepalive\n\n"),
                (TimeSpan.FromMilliseconds(60), "data: {\"choices\":[{\"delta\":{\"content\":\"alive\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n")
            ],
            keepaliveTime);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        });

        using var httpOk = new HttpClient(keepaliveHandler);
        var okClient = new ResilientSseStreamClient(
            httpOk,
            new ResilientSseOptions(TimeSpan.FromMilliseconds(350), 0),
            keepaliveTime);

        var okText = new StringBuilder();
        var okTask = Task.Run(async () =>
        {
            await foreach (var c in okClient.StreamAsync(() => new HttpRequestMessage(HttpMethod.Post, "https://api.example.com/v1/chat/completions")))
            {
                okText.Append(c.DeltaText);
            }
        });

        await DriveDualTimerStepsAsync(keepaliveTime, okTask, TimeSpan.FromMilliseconds(60));
        Assert.Equal("alive", okText.ToString());

        // Case 2: silence longer than idle timeout after first token must throw idle_timeout
        var timeoutTime = new FakeTimeProvider();
        var silentHandler = new StubHttpMessageHandler((_, _) =>
        {
            var stream = new ScriptedSseStream(
            [
                (TimeSpan.Zero, "data: {\"choices\":[{\"delta\":{\"content\":\"hi\"}}]}\n\n"),
                (TimeSpan.FromSeconds(10), "data: [DONE]\n\n")
            ],
            timeoutTime);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        });

        using var httpTimeout = new HttpClient(silentHandler);
        var timeoutClient = new ResilientSseStreamClient(
            httpTimeout,
            new ResilientSseOptions(TimeSpan.FromMilliseconds(120), 2, _ => TimeSpan.Zero),
            timeoutTime);

        var timeoutTask = Task.Run(async () =>
        {
            await foreach (var _ in timeoutClient.StreamAsync(() => new HttpRequestMessage(HttpMethod.Post, "https://api.example.com/v1/chat/completions")))
            {
            }
        });

        var ex = await Assert.ThrowsAsync<SseStreamInterruptedException>(() =>
            DriveDualTimerStepsAsync(timeoutTime, timeoutTask, TimeSpan.FromMilliseconds(120)));

        sw.Stop();
        Assert.Equal("idle_timeout", ex.Reason);
        Assert.True(ex.SawAnyDelta);
        Assert.Equal(2, ex.PartialChars);
        Assert.True(sw.ElapsedMilliseconds < 4000, $"Expected deterministic FakeTimeProvider execution < 4000ms (simulated 10s+240ms), elapsed {sw.ElapsedMilliseconds}ms.");
    }

    [Fact]
    public async Task SseErrorFrame_InsufficientCreditsOr402_MapsToPaymentRequired()
    {
        var sseError = """
            data: {"error":{"code":"INSUFFICIENT_CREDITS","message":"Credits exhausted","status":402}}

            """;

        var handler = new StubHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sseError, Encoding.UTF8, "text/event-stream")
        });

        using var http = new HttpClient(handler);
        var client = new ResilientSseStreamClient(http, new ResilientSseOptions(TimeSpan.FromSeconds(5), 3, _ => TimeSpan.Zero));

        var ex = await Assert.ThrowsAsync<CloudApiException>(async () =>
        {
            await foreach (var _ in client.StreamAsync(() => new HttpRequestMessage(HttpMethod.Post, "https://api.example.com/v1/chat/completions")))
            {
            }
        });

        Assert.Equal(HttpStatusCode.PaymentRequired, ex.StatusCode);
        Assert.Equal("INSUFFICIENT_CREDITS", ex.ErrorCode);
    }

    [Fact]
    public async Task StreamDetailedAsync_ParsesAnthropicAndOpenAiCacheUsageFields()
    {
        var sse = """
            event: message_start
            data: {"type":"message_start","message":{"usage":{"input_tokens":120,"cache_read_input_tokens":80,"cache_creation_input_tokens":40}}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Anthropic ok"}}

            event: message_delta
            data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":15}}

            event: message_stop
            data: {"type":"message_stop"}

            """;

        var handler = new StubHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        });

        using var http = new HttpClient(handler);
        var client = new ResilientSseStreamClient(http);
        var items = new List<ResilientSseChunk>();

        await foreach (var item in client.StreamDetailedAsync(() => new HttpRequestMessage(HttpMethod.Post, "https://api.example.com/v1/messages")))
        {
            items.Add(item);
        }

        Assert.Equal(3, items.Count);
        Assert.Equal(120, items[0].Chunk.PromptTokens);
        Assert.Equal(80, items[0].Chunk.CachedTokens);
        Assert.Equal(40, items[0].CacheCreationInputTokens);
        Assert.Equal("Anthropic ok", items[1].Chunk.DeltaText);
        Assert.Equal("end_turn", items[2].Chunk.FinishReason);
        Assert.Equal(15, items[2].Chunk.CompletionTokens);

        // Also check OpenAI prompt_tokens_details.cached_tokens parsing
        var openAiParsed = ResilientSseStreamClient.ParseSsePayload(
            """{"choices":[{"delta":{"content":"x"}}],"usage":{"prompt_tokens":50,"completion_tokens":10,"prompt_tokens_details":{"cached_tokens":32}}}""");
        Assert.NotNull(openAiParsed.Chunk);
        Assert.Equal(32, openAiParsed.Chunk.CachedTokens);
    }

    [Fact]
    public void HttpClientChannels_CreatesThreeIsolatedChannelsWithExpectedTimeouts()
    {
        using var channels = new HttpClientChannels(TimeSpan.FromMinutes(5));

        Assert.NotSame(channels.ControlApiHttpClient, channels.SseStreamHttpClient);
        Assert.NotSame(channels.ControlApiHttpClient, channels.AssetDownloadHttpClient);
        Assert.NotSame(channels.SseStreamHttpClient, channels.AssetDownloadHttpClient);

        Assert.Equal(TimeSpan.FromSeconds(30), channels.ControlApiHttpClient.Timeout);
        Assert.Equal(Timeout.InfiniteTimeSpan, channels.SseStreamHttpClient.Timeout);
        Assert.Equal(TimeSpan.FromMinutes(5), channels.AssetDownloadHttpClient.Timeout);
    }

    [Fact]
    public async Task PreFirstToken_ZeroBytePrematureEof_RetriesAndRecovers_WhileExhaustedThrows()
    {
        // Case 1: 1st attempt closes immediately with 0 bytes, 2nd attempt succeeds cleanly
        var attempts = 0;
        var seenKeys = new List<string?>();
        var recoverHandler = new StubHttpMessageHandler((req, _) =>
        {
            attempts++;
            seenKeys.Add(req.Headers.TryGetValues("X-Idempotency-Key", out var v) ? v.FirstOrDefault() : null);
            if (attempts == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(string.Empty, Encoding.UTF8, "text/event-stream")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"choices\":[{\"delta\":{\"content\":\"Recovered after empty EOF\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n",
                    Encoding.UTF8,
                    "text/event-stream")
            };
        });

        using var httpOk = new HttpClient(recoverHandler);
        var clientOk = new ResilientSseStreamClient(
            httpOk,
            new ResilientSseOptions(TimeSpan.FromSeconds(5), MaxPreCommitRetries: 2, DelayProvider: _ => TimeSpan.Zero));

        var sb = new StringBuilder();
        await foreach (var chunk in clientOk.StreamAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "https://api.example.com/v1/chat/completions"),
            idempotencyKey: "eof-retry-key"))
        {
            sb.Append(chunk.DeltaText);
        }

        Assert.Equal(2, attempts);
        Assert.All(seenKeys, k => Assert.Equal("eof-retry-key", k));
        Assert.Equal("Recovered after empty EOF", sb.ToString());

        // Case 2: Counter-example — persistent 0-byte EOF exhausts retries and throws premature_eof
        var failAttempts = 0;
        var failHandler = new StubHttpMessageHandler((_, _) =>
        {
            failAttempts++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(string.Empty, Encoding.UTF8, "text/event-stream")
            };
        });

        using var httpFail = new HttpClient(failHandler);
        var clientFail = new ResilientSseStreamClient(
            httpFail,
            new ResilientSseOptions(TimeSpan.FromSeconds(5), MaxPreCommitRetries: 2, DelayProvider: _ => TimeSpan.Zero));

        var ex = await Assert.ThrowsAsync<SseStreamInterruptedException>(async () =>
        {
            await foreach (var _ in clientFail.StreamAsync(
                () => new HttpRequestMessage(HttpMethod.Post, "https://api.example.com/v1/chat/completions"),
                idempotencyKey: "eof-exhaust-key"))
            {
            }
        });

        Assert.Equal(3, failAttempts);
        Assert.Equal("premature_eof", ex.Reason);
        Assert.Equal(0, ex.PartialChars);
        Assert.False(ex.SawAnyDelta);
    }

    [Fact]
    public async Task ReasoningStreams_OpenAiGeminiAndAnthropic_EmitReasoningDeltas_IgnoreEmptyStrings_AndCommitBeforeDrop()
    {
        // Case 1: OpenAI / Gemini / DeepSeek reasoning_content + reasoning + empty reasoning_content counter-example
        var openAiSse = """
            data: {"choices":[{"delta":{"reasoning_content":""}}]}

            data: {"choices":[{"delta":{"reasoning_content":"先阅读目录"}}]}

            data: {"choices":[{"delta":{"reasoning":"再分析架构"}}]}

            data: {"choices":[{"delta":{"content":"项目规划如下","reasoning_content":""},"finish_reason":"stop"}]}

            data: [DONE]

            """;

        var openAiHandler = new StubHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(openAiSse, Encoding.UTF8, "text/event-stream")
        });

        using var httpOpenAi = new HttpClient(openAiHandler);
        var clientOpenAi = new ResilientSseStreamClient(
            httpOpenAi,
            new ResilientSseOptions(TimeSpan.FromSeconds(5), MaxPreCommitRetries: 1, DelayProvider: _ => TimeSpan.Zero));

        var openAiChunks = new List<SseChatChunk>();
        await foreach (var c in clientOpenAi.StreamAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "https://api.example.com/v1/chat/completions")))
        {
            openAiChunks.Add(c);
        }

        // Empty reasoning_content-only event must NOT emit a spurious empty chunk
        Assert.Equal(3, openAiChunks.Count);
        Assert.Equal("先阅读目录再分析架构", string.Concat(openAiChunks.Select(c => c.ReasoningDelta)));
        Assert.Equal("项目规划如下", string.Concat(openAiChunks.Select(c => c.DeltaText)));
        Assert.Null(openAiChunks[2].ReasoningDelta);

        // Case 2: Anthropic content_block_delta thinking_delta + text_delta
        var anthropicSse = """
            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"Step-by-step analysis"}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"Final answer"}}

            event: message_stop
            data: {"type":"message_stop"}

            """;

        var anthParsed0 = ResilientSseStreamClient.ParseSsePayload(
            """{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"Step-by-step analysis"}}""",
            "content_block_delta");
        Assert.NotNull(anthParsed0.Chunk);
        Assert.Equal("Step-by-step analysis", anthParsed0.Chunk!.ReasoningDelta);
        Assert.Null(anthParsed0.Chunk.DeltaText);

        var anthHandler = new StubHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(anthropicSse, Encoding.UTF8, "text/event-stream")
        });
        using var httpAnth = new HttpClient(anthHandler);
        var clientAnth = new ResilientSseStreamClient(httpAnth);
        var anthChunks = new List<SseChatChunk>();
        await foreach (var c in clientAnth.StreamAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "https://api.example.com/v1/messages")))
        {
            anthChunks.Add(c);
        }
        Assert.Equal("Step-by-step analysis", string.Concat(anthChunks.Select(c => c.ReasoningDelta)));
        Assert.Equal("Final answer", string.Concat(anthChunks.Select(c => c.DeltaText)));

        // Case 3: Counter-example — stream interrupted AFTER reasoning delta commits must NOT retry pre-commit and sets SawAnyDelta = true
        var dropAttempts = 0;
        var dropHandler = new StubHttpMessageHandler((_, _) =>
        {
            dropAttempts++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new FailingAfterFirstChunkStream(
                    "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"深度思考中\"}}]}\n\n"))
            };
        });
        using var httpDrop = new HttpClient(dropHandler);
        var clientDrop = new ResilientSseStreamClient(
            httpDrop,
            new ResilientSseOptions(TimeSpan.FromSeconds(5), MaxPreCommitRetries: 3, DelayProvider: _ => TimeSpan.Zero));

        var dropEx = await Assert.ThrowsAsync<SseStreamInterruptedException>(async () =>
        {
            await foreach (var _ in clientDrop.StreamAsync(
                () => new HttpRequestMessage(HttpMethod.Post, "https://api.example.com/v1/chat/completions")))
            {
            }
        });

        Assert.Equal(1, dropAttempts);
        Assert.True(dropEx.SawAnyDelta);
        Assert.Equal("深度思考中".Length, dropEx.PartialChars);
    }

    private sealed class FailingAfterFirstChunkStream : Stream
    {
        private readonly byte[] _firstChunk;
        private int _offset;
        private bool _sentFirst;

        public FailingAfterFirstChunkStream(string firstChunkText)
        {
            _firstChunk = Encoding.UTF8.GetBytes(firstChunkText);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sentFirst)
            {
                var remaining = _firstChunk.Length - _offset;
                var toCopy = Math.Min(remaining, buffer.Length);
                _firstChunk.AsSpan(_offset, toCopy).CopyTo(buffer.Span);
                _offset += toCopy;
                if (_offset >= _firstChunk.Length)
                {
                    _sentFirst = true;
                }
                return ValueTask.FromResult(toCopy);
            }

            throw new IOException("Simulated mid-stream TCP reset.");
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ScriptedSseStream : Stream
    {
        private readonly Queue<(TimeSpan Delay, byte[] Bytes)> _steps;
        private readonly TimeProvider _timeProvider;
        private byte[]? _current;
        private int _offset;

        public ScriptedSseStream(IEnumerable<(TimeSpan Delay, string Text)> steps, TimeProvider? timeProvider = null)
        {
            _steps = new Queue<(TimeSpan, byte[])>(steps.Select(s => (s.Delay, Encoding.UTF8.GetBytes(s.Text))));
            _timeProvider = timeProvider ?? TimeProvider.System;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_current is null || _offset >= _current.Length)
            {
                if (_steps.Count == 0)
                {
                    return 0;
                }

                var (delay, bytes) = _steps.Dequeue();
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, _timeProvider, cancellationToken).ConfigureAwait(false);
                }
                _current = bytes;
                _offset = 0;
            }

            var toCopy = Math.Min(_current.Length - _offset, buffer.Length);
            _current.AsSpan(_offset, toCopy).CopyTo(buffer.Span);
            _offset += toCopy;
            return toCopy;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static async Task DriveSingleTimerStepsAsync(FakeTimeProvider fakeTime, Task task)
    {
        var deadline = Environment.TickCount64 + 5000;
        var yields = 0;
        while (!task.IsCompleted)
        {
            if (fakeTime.ActiveTimerCount >= 1)
            {
                yields = 0;
                fakeTime.AdvanceToNextTimer();
                await Task.Yield();
                continue;
            }

            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("Timed out waiting for FakeTimeProvider single-timer step.");
            }

            if (yields++ < 1000)
            {
                await Task.Yield();
            }
            else
            {
                await Task.Delay(1);
            }
        }

        await task;
    }

    private static async Task DriveDualTimerStepsAsync(FakeTimeProvider fakeTime, Task task, TimeSpan step)
    {
        var deadline = Environment.TickCount64 + 5000;
        var yields = 0;
        while (!task.IsCompleted)
        {
            if (fakeTime.ActiveTimerCount >= 2)
            {
                yields = 0;
                fakeTime.Advance(step);
                await Task.Yield();
                continue;
            }

            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("Timed out waiting for FakeTimeProvider dual-timer step.");
            }

            if (yields++ < 1000)
            {
                await Task.Yield();
            }
            else
            {
                await Task.Delay(1);
            }
        }

        await task;
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private readonly object _sync = new();
        private readonly List<FakeTimer> _timers = [];
        private readonly List<TimeSpan> _recordedDueTimes = [];
        private DateTimeOffset _utcNow;

        public FakeTimeProvider(DateTimeOffset? initialUtcNow = null)
        {
            _utcNow = initialUtcNow ?? new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
        }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_sync)
            {
                return _utcNow;
            }
        }

        public override long GetTimestamp()
        {
            lock (_sync)
            {
                return _utcNow.UtcTicks;
            }
        }

        public IReadOnlyList<TimeSpan> RecordedDueTimes
        {
            get
            {
                lock (_sync)
                {
                    return _recordedDueTimes.ToList();
                }
            }
        }

        public int ActiveTimerCount
        {
            get
            {
                lock (_sync)
                {
                    return _timers.Count(t => t.IsActive);
                }
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            ArgumentNullException.ThrowIfNull(callback);
            var timer = new FakeTimer(this, callback, state);
            lock (_sync)
            {
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    _recordedDueTimes.Add(dueTime);
                }

                _timers.Add(timer);
                timer.SetScheduleLocked(_utcNow, dueTime, period);
            }

            if (dueTime == TimeSpan.Zero)
            {
                Advance(TimeSpan.Zero);
            }

            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            if (delta < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(delta));
            }

            List<(FakeTimer Timer, TimerCallback Callback, object? State)> toFire;
            lock (_sync)
            {
                _utcNow += delta;
                toFire = CollectDueTimersLocked();
            }

            FireTimers(toFire);
        }

        public bool AdvanceToNextTimer()
        {
            List<(FakeTimer Timer, TimerCallback Callback, object? State)> toFire;
            lock (_sync)
            {
                DateTimeOffset? nextDue = null;
                foreach (var t in _timers)
                {
                    if (t.IsActive && t.DueAt is { } d && (nextDue is null || d < nextDue.Value))
                    {
                        nextDue = d;
                    }
                }

                if (nextDue is null)
                {
                    return false;
                }

                if (nextDue.Value > _utcNow)
                {
                    _utcNow = nextDue.Value;
                }

                toFire = CollectDueTimersLocked();
            }

            FireTimers(toFire);
            return true;
        }

        private List<(FakeTimer Timer, TimerCallback Callback, object? State)> CollectDueTimersLocked()
        {
            var due = new List<(FakeTimer, TimerCallback, object?)>();
            foreach (var timer in _timers)
            {
                if (!timer.IsActive || timer.DueAt is not { } dueAt || dueAt > _utcNow)
                {
                    continue;
                }

                due.Add((timer, timer.Callback, timer.State));
                if (timer.Period != Timeout.InfiniteTimeSpan && timer.Period > TimeSpan.Zero)
                {
                    timer.DueAt = _utcNow + timer.Period;
                }
                else
                {
                    timer.DueAt = null;
                }
            }

            return due;
        }

        private static void FireTimers(List<(FakeTimer Timer, TimerCallback Callback, object? State)> toFire)
        {
            foreach (var (timer, callback, state) in toFire)
            {
                if (!timer.IsDisposed)
                {
                    callback(state);
                }
            }
        }

        private sealed class FakeTimer : ITimer
        {
            private readonly FakeTimeProvider _owner;
            public TimerCallback Callback { get; }
            public object? State { get; }
            public DateTimeOffset? DueAt { get; set; }
            public TimeSpan Period { get; private set; } = Timeout.InfiniteTimeSpan;
            public bool IsDisposed { get; private set; }
            public bool IsActive => !IsDisposed && DueAt.HasValue;

            public FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state)
            {
                _owner = owner;
                Callback = callback;
                State = state;
            }

            public void SetScheduleLocked(DateTimeOffset now, TimeSpan dueTime, TimeSpan period)
            {
                Period = period;
                DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : now + dueTime;
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (_owner._sync)
                {
                    if (IsDisposed)
                    {
                        return false;
                    }

                    SetScheduleLocked(_owner._utcNow, dueTime, period);
                    return true;
                }
            }

            public void Dispose()
            {
                lock (_owner._sync)
                {
                    IsDisposed = true;
                    DueAt = null;
                    _owner._timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
