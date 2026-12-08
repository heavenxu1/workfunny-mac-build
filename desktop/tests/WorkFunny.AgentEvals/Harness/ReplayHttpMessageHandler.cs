using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using WorkFunny.AgentEvals.Core;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;

namespace WorkFunny.AgentEvals.Harness;

/// <summary>
/// Deterministic HTTP/SSE replay handler for CloudApiClient.
/// Only mocks cloud HTTP endpoints (/api/model-gateway/v1/*, /api/billing/summary, and ExtraRoutes);
/// all local AgentLoop, tool execution, hooks, permissions, Office auditing, and SSE resilience remain 100% real.
/// </summary>
public sealed class ReplayHttpMessageHandler : HttpMessageHandler
{
    private readonly ReplaySseScript _script;
    private readonly EvalTrialContext _context;
    private readonly object _gate = new();
    private readonly List<CapturedHttpRequest> _capturedRequests = [];
    private int _chatAttemptCursor;
    private int _extraRouteCounter;

    public Exception? AssertionException { get; private set; }

    public ReplayHttpMessageHandler(ReplaySseScript script, EvalTrialContext context)
    {
        _script = script ?? throw new ArgumentNullException(nameof(script));
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    public IReadOnlyList<CapturedHttpRequest> CapturedRequests
    {
        get
        {
            lock (_gate)
            {
                return _capturedRequests.ToList();
            }
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var method = request.Method.Method;
        var pathAndQuery = request.RequestUri?.PathAndQuery ?? "/";
        var path = request.RequestUri?.AbsolutePath ?? "/";
        var headers = ExtractHeaders(request);
        var body = request.Content is null
            ? string.Empty
            : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (_script.ExtraRoutes is { Count: > 0 })
        {
            foreach (var route in _script.ExtraRoutes)
            {
                if (string.Equals(route.Method, method, StringComparison.OrdinalIgnoreCase) &&
                    pathAndQuery.StartsWith(route.PathPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    var callIdx = Interlocked.Increment(ref _extraRouteCounter);
                    var capturedExtra = new CapturedHttpRequest(callIdx, method, pathAndQuery, headers, body);
                    lock (_gate)
                    {
                        _capturedRequests.Add(capturedExtra);
                    }
                    return await route.Responder(request, callIdx).ConfigureAwait(false);
                }
            }
        }

        if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) &&
            path.Equals("/api/model-gateway/v1/models", StringComparison.OrdinalIgnoreCase))
        {
            return CreateModelsResponse();
        }

        if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) &&
            path.Equals("/api/billing/summary", StringComparison.OrdinalIgnoreCase))
        {
            return CreateBillingSummaryResponse();
        }

        if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) &&
            (path.Equals("/api/model-gateway/v1/chat/completions", StringComparison.OrdinalIgnoreCase) ||
             path.Equals("/api/model-gateway/v1/messages", StringComparison.OrdinalIgnoreCase)))
        {
            ReplaySseAttempt? attempt;
            int attemptIndex;

            lock (_gate)
            {
                attemptIndex = _chatAttemptCursor;
                _chatAttemptCursor++;

                var captured = new CapturedHttpRequest(attemptIndex, method, pathAndQuery, headers, body);
                _capturedRequests.Add(captured);

                attempt = attemptIndex < _script.ChatAttempts.Count
                    ? _script.ChatAttempts[attemptIndex]
                    : null;

                if (attempt?.AssertRequest is not null)
                {
                    try
                    {
                        attempt.AssertRequest(captured);
                    }
                    catch (Exception ex)
                    {
                        AssertionException ??= ex;
                        throw;
                    }
                }
            }

            if (attempt is null)
            {
                return BuildJsonErrorResponse(
                    HttpStatusCode.InternalServerError,
                    "REPLAY_SCRIPT_EXHAUSTED",
                    $"ReplaySseScript for case '{_context.CaseId}' exhausted after {attemptIndex} chat attempt(s).");
            }

            return BuildAttemptResponse(attempt, path);
        }

        return BuildJsonErrorResponse(
            HttpStatusCode.NotFound,
            "MOCK_ROUTE_NOT_FOUND",
            $"No replay route registered for {method} {pathAndQuery}.");
    }

    private HttpResponseMessage CreateModelsResponse()
    {
        var payload = new
        {
            data = new object[]
            {
                new
                {
                    id = "deepseek-chat",
                    name = "DeepSeek Chat",
                    displayName = "DeepSeek Chat",
                    creditMultiplier = (decimal)_script.ModelCreditMultiplier,
                    minPlanCode = "free",
                    accessible = true
                },
                new
                {
                    id = "deepseek-reasoner",
                    name = "DeepSeek Reasoner",
                    displayName = "DeepSeek Reasoner",
                    creditMultiplier = (decimal)_script.ModelCreditMultiplier,
                    minPlanCode = "free",
                    accessible = true
                },
                new
                {
                    id = "claude-sonnet-4-5",
                    name = "Claude Sonnet 4.5",
                    displayName = "Claude Sonnet 4.5",
                    creditMultiplier = (decimal)_script.ModelCreditMultiplier,
                    minPlanCode = "free",
                    accessible = true
                }
            }
        };

        var json = JsonSerializer.Serialize(payload, RpcJsonOptions.Default);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private HttpResponseMessage CreateBillingSummaryResponse()
    {
        var summary = new BillingSummaryDto(
            PlanCode: "pro",
            PlanName: "Pro",
            ExpiresAt: DateTimeOffset.UtcNow.AddDays(30),
            CreditsBalance: _script.InitialBillingCredits,
            CheckedInToday: true,
            NextCheckinCredits: 20,
            MonthlyCreditsLimit: 5000);

        var json = JsonSerializer.Serialize(summary, RpcJsonOptions.Default);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private HttpResponseMessage BuildAttemptResponse(ReplaySseAttempt attempt, string path)
    {
        if (attempt.Kind == ReplayResponseKind.HttpError)
        {
            var status = attempt.StatusCode == HttpStatusCode.OK
                ? HttpStatusCode.InternalServerError
                : attempt.StatusCode;
            var defaultCode = status == HttpStatusCode.PaymentRequired
                ? "INSUFFICIENT_CREDITS"
                : $"HTTP_{(int)status}";
            var resp = BuildJsonErrorResponse(
                status,
                attempt.ErrorCode ?? defaultCode,
                attempt.ErrorMessage ?? $"Simulated HTTP {(int)status} error.");
            if (attempt.RetryAfterSeconds is > 0)
            {
                resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(attempt.RetryAfterSeconds.Value));
            }
            return resp;
        }

        var isAnthropic = path.EndsWith("/messages", StringComparison.OrdinalIgnoreCase);
        var sseText = !string.IsNullOrEmpty(attempt.RawSseOverride)
            ? EvalTokenExpander.ExpandRaw(attempt.RawSseOverride, _context)
            : BuildSseBody(attempt, isAnthropic);

        var statusOk = attempt.StatusCode == default ? HttpStatusCode.OK : attempt.StatusCode;
        var response = new HttpResponseMessage(statusOk)
        {
            Content = new StringContent(sseText, Encoding.UTF8, "text/event-stream")
        };
        return response;
    }

    private string BuildSseBody(ReplaySseAttempt attempt, bool isAnthropic)
    {
        var sb = new StringBuilder();

        if (!isAnthropic)
        {
            if (attempt.TextDeltas is { Count: > 0 })
            {
                foreach (var delta in attempt.TextDeltas)
                {
                    var expanded = EvalTokenExpander.ExpandRaw(delta, _context);
                    var frame = JsonSerializer.Serialize(new
                    {
                        choices = new[]
                        {
                            new
                            {
                                delta = new { content = expanded }
                            }
                        }
                    }, RpcJsonOptions.Default);
                    sb.Append("data: ").Append(frame).Append("\n\n");
                }
            }
            else if (attempt.Kind == ReplayResponseKind.StreamInterrupt)
            {
                var partial = JsonSerializer.Serialize(new
                {
                    choices = new[]
                    {
                        new
                        {
                            delta = new { content = "Partial interrupted stream output..." }
                        }
                    }
                }, RpcJsonOptions.Default);
                sb.Append("data: ").Append(partial).Append("\n\n");
            }

            if (attempt.Kind == ReplayResponseKind.StreamInterrupt)
            {
                // Intentionally omit data: [DONE] to trigger premature_eof in ResilientSseStreamClient.
                return sb.ToString();
            }

            if (attempt.Kind == ReplayResponseKind.InStreamError)
            {
                var errFrame = JsonSerializer.Serialize(new
                {
                    error = new
                    {
                        code = attempt.ErrorCode ?? "INSUFFICIENT_CREDITS",
                        message = attempt.ErrorMessage ?? "Credits exhausted mid-stream.",
                        status = attempt.StatusCode != HttpStatusCode.OK ? (int)attempt.StatusCode : 402
                    }
                }, RpcJsonOptions.Default);
                sb.Append("data: ").Append(errFrame).Append("\n\n");
                return sb.ToString();
            }

            if (attempt.ToolCalls is { Count: > 0 })
            {
                foreach (var tc in attempt.ToolCalls)
                {
                    var expandedArgs = EvalTokenExpander.ExpandForJsonString(tc.ArgumentsJson, _context);
                    if (expandedArgs.Length > 16)
                    {
                        var split = expandedArgs.Length / 2;
                        var part1 = expandedArgs[..split];
                        var part2 = expandedArgs[split..];

                        var frame1 = JsonSerializer.Serialize(new
                        {
                            choices = new[]
                            {
                                new
                                {
                                    delta = new
                                    {
                                        tool_calls = new[]
                                        {
                                            new
                                            {
                                                index = tc.Index,
                                                id = tc.Id,
                                                type = "function",
                                                function = new { name = tc.Name, arguments = part1 }
                                            }
                                        }
                                    }
                                }
                            }
                        }, RpcJsonOptions.Default);
                        sb.Append("data: ").Append(frame1).Append("\n\n");

                        var frame2 = JsonSerializer.Serialize(new
                        {
                            choices = new[]
                            {
                                new
                                {
                                    delta = new
                                    {
                                        tool_calls = new[]
                                        {
                                            new
                                            {
                                                index = tc.Index,
                                                function = new { arguments = part2 }
                                            }
                                        }
                                    }
                                }
                            }
                        }, RpcJsonOptions.Default);
                        sb.Append("data: ").Append(frame2).Append("\n\n");
                    }
                    else
                    {
                        var frame = JsonSerializer.Serialize(new
                        {
                            choices = new[]
                            {
                                new
                                {
                                    delta = new
                                    {
                                        tool_calls = new[]
                                        {
                                            new
                                            {
                                                index = tc.Index,
                                                id = tc.Id,
                                                type = "function",
                                                function = new { name = tc.Name, arguments = expandedArgs }
                                            }
                                        }
                                    }
                                }
                            }
                        }, RpcJsonOptions.Default);
                        sb.Append("data: ").Append(frame).Append("\n\n");
                    }
                }
            }

            var finishReason = attempt.FinishReason
                ?? (attempt.ToolCalls is { Count: > 0 } ? "tool_calls" : "stop");

            object? usageObj = attempt.Usage is null
                ? null
                : new
                {
                    prompt_tokens = attempt.Usage.PromptTokens,
                    completion_tokens = attempt.Usage.CompletionTokens,
                    prompt_tokens_details = new
                    {
                        cached_tokens = attempt.Usage.CachedTokens
                    },
                    cache_creation_input_tokens = attempt.Usage.CacheWriteTokens
                };

            var finalFrame = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new
                    {
                        delta = new { },
                        finish_reason = finishReason
                    }
                },
                usage = usageObj
            }, RpcJsonOptions.Default);
            sb.Append("data: ").Append(finalFrame).Append("\n\n");
            sb.Append("data: [DONE]\n\n");
            return sb.ToString();
        }

        // Anthropic /v1/messages SSE format
        if (attempt.TextDeltas is { Count: > 0 })
        {
            foreach (var delta in attempt.TextDeltas)
            {
                var expanded = EvalTokenExpander.ExpandRaw(delta, _context);
                var frame = JsonSerializer.Serialize(new
                {
                    type = "content_block_delta",
                    index = 0,
                    delta = new { type = "text_delta", text = expanded }
                }, RpcJsonOptions.Default);
                sb.Append("event: content_block_delta\ndata: ").Append(frame).Append("\n\n");
            }
        }
        else if (attempt.Kind == ReplayResponseKind.StreamInterrupt)
        {
            var partial = JsonSerializer.Serialize(new
            {
                type = "content_block_delta",
                index = 0,
                delta = new { type = "text_delta", text = "Partial interrupted stream output..." }
            }, RpcJsonOptions.Default);
            sb.Append("event: content_block_delta\ndata: ").Append(partial).Append("\n\n");
        }

        if (attempt.Kind == ReplayResponseKind.StreamInterrupt)
        {
            return sb.ToString();
        }

        if (attempt.Kind == ReplayResponseKind.InStreamError)
        {
            var errFrame = JsonSerializer.Serialize(new
            {
                type = "error",
                error = new
                {
                    code = attempt.ErrorCode ?? "INSUFFICIENT_CREDITS",
                    message = attempt.ErrorMessage ?? "Credits exhausted mid-stream.",
                    status = attempt.StatusCode != HttpStatusCode.OK ? (int)attempt.StatusCode : 402
                }
            }, RpcJsonOptions.Default);
            sb.Append("event: error\ndata: ").Append(errFrame).Append("\n\n");
            return sb.ToString();
        }

        if (attempt.ToolCalls is { Count: > 0 })
        {
            foreach (var tc in attempt.ToolCalls)
            {
                var expandedArgs = EvalTokenExpander.ExpandForJsonString(tc.ArgumentsJson, _context);
                var startFrame = JsonSerializer.Serialize(new
                {
                    type = "content_block_start",
                    index = tc.Index + 1,
                    content_block = new { type = "tool_use", id = tc.Id, name = tc.Name }
                }, RpcJsonOptions.Default);
                sb.Append("event: content_block_start\ndata: ").Append(startFrame).Append("\n\n");

                var argFrame = JsonSerializer.Serialize(new
                {
                    type = "content_block_delta",
                    index = tc.Index + 1,
                    delta = new { type = "input_json_delta", partial_json = expandedArgs }
                }, RpcJsonOptions.Default);
                sb.Append("event: content_block_delta\ndata: ").Append(argFrame).Append("\n\n");
            }
        }

        var stopReason = attempt.FinishReason
            ?? (attempt.ToolCalls is { Count: > 0 } ? "tool_use" : "end_turn");

        object? anthUsage = attempt.Usage is null
            ? null
            : new
            {
                input_tokens = attempt.Usage.PromptTokens,
                output_tokens = attempt.Usage.CompletionTokens,
                cache_read_input_tokens = attempt.Usage.CachedTokens,
                cache_creation_input_tokens = attempt.Usage.CacheWriteTokens
            };

        var deltaFrame = JsonSerializer.Serialize(new
        {
            type = "message_delta",
            delta = new { stop_reason = stopReason },
            usage = anthUsage
        }, RpcJsonOptions.Default);
        sb.Append("event: message_delta\ndata: ").Append(deltaFrame).Append("\n\n");
        sb.Append("event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");
        return sb.ToString();
    }

    private static HttpResponseMessage BuildJsonErrorResponse(HttpStatusCode statusCode, string code, string message)
    {
        var json = JsonSerializer.Serialize(new
        {
            error = new
            {
                code,
                message,
                status = (int)statusCode
            }
        }, RpcJsonOptions.Default);

        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private static IReadOnlyDictionary<string, string> ExtractHeaders(HttpRequestMessage request)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in request.Headers)
        {
            dict[header.Key] = string.Join(", ", header.Value);
        }
        if (request.Content is not null)
        {
            foreach (var header in request.Content.Headers)
            {
                dict[header.Key] = string.Join(", ", header.Value);
            }
        }
        return dict;
    }
}
