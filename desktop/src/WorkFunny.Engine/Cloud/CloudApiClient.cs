using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Context;

namespace WorkFunny.Engine.Cloud;

public sealed record ChatToolCallFunction(
    [property: System.Text.Json.Serialization.JsonPropertyName("name")] string Name,
    [property: System.Text.Json.Serialization.JsonPropertyName("arguments")] string Arguments);

public sealed record ChatToolCallPayload(
    [property: System.Text.Json.Serialization.JsonPropertyName("id")] string Id,
    [property: System.Text.Json.Serialization.JsonPropertyName("type")] string Type,
    [property: System.Text.Json.Serialization.JsonPropertyName("function")] ChatToolCallFunction Function);

public sealed record ChatCompletionMessage(
    string Role,
    object? Content,
    string? ToolCallId = null,
    IReadOnlyList<ChatToolCallPayload>? ToolCalls = null);

public sealed record ToolDefinition(
    [property: System.Text.Json.Serialization.JsonPropertyName("type")] string Type,
    [property: System.Text.Json.Serialization.JsonPropertyName("function")] ToolFunctionDefinition Function);

public sealed record ToolFunctionDefinition(
    [property: System.Text.Json.Serialization.JsonPropertyName("name")] string Name,
    [property: System.Text.Json.Serialization.JsonPropertyName("description")] string Description,
    [property: System.Text.Json.Serialization.JsonPropertyName("parameters")] object Parameters);

public sealed record SseToolCallDelta(
    int Index,
    string? Id,
    string? Name,
    string? ArgumentsDelta);

public sealed record SseChatChunk(
    string? DeltaText,
    string? FinishReason = null,
    int? PromptTokens = null,
    int? CompletionTokens = null,
    IReadOnlyList<SseToolCallDelta>? ToolCalls = null,
    int? CachedTokens = null,
    int? CacheReadTokens = null,
    int? CacheWriteTokens = null,
    string? ReasoningDelta = null);

public sealed record ChatRequestOptions(
    string? ToolChoice = null,
    string? PromptCacheKey = null,
    CacheProviderKind? CacheProviderHint = null,
    string? IdempotencyKey = null,
    IReadOnlyList<string>? SystemBlocks = null,
    AssembledPrompt? AssembledPrompt = null,
    string? WorkspaceId = null,
    string? SessionId = null,
    string? EpochId = null,
    int MaxTokens = 8192);

/// <summary>
/// HTTP client for WrokAdmin auth, billing, model catalog, and SSE chat completions.
/// </summary>
public sealed class CloudApiClient
{
    private readonly HttpClient _http;
    private readonly HttpClient _sseHttp;
    private readonly DpapiTokenStore _store;
    private readonly ResilientSseStreamClient _sseClient;
    private static readonly TimeSpan PricingCacheTtl = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _modelsCacheLock = new(1, 1);
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private static readonly TimeSpan ProactiveRefreshSkew = TimeSpan.FromMinutes(5);
    private IReadOnlyDictionary<string, double>? _cachedMultipliers;
    private IReadOnlyDictionary<string, ModelPricingProfile>? _cachedPricingProfiles;
    private DateTimeOffset _multipliersCachedAt;

    public sealed record ModelPricingProfile(
        double CreditMultiplier,
        double InputCreditsPer1k,
        double OutputCreditsPer1k,
        double CachedInputRate = 0.2,
        double CacheWriteRate = 1.25,
        int DefaultMaxOutput = 4096,
        bool RoundUpToInteger = false)
    {
        public static ModelPricingProfile Default { get; } = new(1.0, 0.5, 1.5, 0.2, 1.25, 4096, RoundUpToInteger: false);
    }

    public CloudApiClient(HttpClient httpClient, DpapiTokenStore store)
        : this(httpClient, httpClient, store, sseOptions: null)
    {
    }

    public CloudApiClient(HttpClient controlHttp, HttpClient sseHttp, DpapiTokenStore store)
        : this(controlHttp, sseHttp, store, sseOptions: null)
    {
    }

    internal CloudApiClient(HttpClient controlHttp, HttpClient sseHttp, DpapiTokenStore store, ResilientSseOptions? sseOptions)
    {
        _http = controlHttp ?? throw new ArgumentNullException(nameof(controlHttp));
        _sseHttp = sseHttp ?? throw new ArgumentNullException(nameof(sseHttp));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _sseClient = new ResilientSseStreamClient(_sseHttp, sseOptions);
    }

    internal DpapiTokenStore TokenStore => _store;
    internal HttpClient ControlHttp => _http;

    /// <summary>
    /// Raised when an authorized cloud API request is rejected with 401 Unauthorized or 403 ACCOUNT_DISABLED.
    /// The local DPAPI session is cleared before raising this event.
    /// </summary>
    public event Action<string, string>? SessionInvalidated;

    public async Task<double> GetModelCreditMultiplierAsync(string modelId, CancellationToken ct = default)
    {
        var pricing = await GetModelPricingAsync(modelId, ct).ConfigureAwait(false);
        return pricing.CreditMultiplier > 0 ? pricing.CreditMultiplier : 1.0;
    }

    public void InvalidateModelPricingCache()
    {
        _multipliersCachedAt = DateTimeOffset.MinValue;
    }

    public async Task<ModelPricingProfile> GetModelPricingAsync(string modelId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return ModelPricingProfile.Default;
        }

        var now = DateTimeOffset.UtcNow;
        var cachedProfiles = _cachedPricingProfiles;
        if (cachedProfiles is not null && now - _multipliersCachedAt < PricingCacheTtl)
        {
            return cachedProfiles.TryGetValue(modelId, out var profile) ? profile : ModelPricingProfile.Default;
        }

        await _modelsCacheLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            now = DateTimeOffset.UtcNow;
            if (_cachedPricingProfiles is not null && now - _multipliersCachedAt < PricingCacheTtl)
            {
                return _cachedPricingProfiles.TryGetValue(modelId, out var profile) ? profile : ModelPricingProfile.Default;
            }

            try
            {
                await GetModelsAsync(ct).ConfigureAwait(false);
                return _cachedPricingProfiles is not null && _cachedPricingProfiles.TryGetValue(modelId, out var profile)
                    ? profile
                    : ModelPricingProfile.Default;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                _cachedMultipliers ??= new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                _cachedPricingProfiles ??= new Dictionary<string, ModelPricingProfile>(StringComparer.OrdinalIgnoreCase);
                _multipliersCachedAt = DateTimeOffset.UtcNow - PricingCacheTtl + TimeSpan.FromSeconds(5);
                return ModelPricingProfile.Default;
            }
        }
        finally
        {
            _modelsCacheLock.Release();
        }
    }

    public async Task<AuthSessionDto> LoginAsync(AuthLoginRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var url = await BuildUrlAsync("/api/auth/login", ct).ConfigureAwait(false);
        using var response = await _http.PostAsJsonAsync(url, request, RpcJsonOptions.Default, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);

        var payload = await response.Content.ReadFromJsonAsync<LoginApiResponse>(RpcJsonOptions.Default, ct).ConfigureAwait(false)
            ?? throw new CloudApiException(response.StatusCode, "INVALID_RESPONSE", "Empty login response.");

        var session = new AuthSessionDto(
            payload.Token,
            new AuthUserDto(
                payload.Member.Id,
                payload.Member.Email,
                payload.Member.DisplayName,
                payload.Member.Role,
                payload.Member.OrganizationId,
                MustChangePassword: payload.Member.MustChangePassword,
                Phone: payload.Member.Phone),
            RefreshToken: payload.RefreshToken,
            ExpiresAt: payload.ExpiresAt,
            RefreshExpiresAt: payload.RefreshExpiresAt);

        await _store.SaveSessionAsync(session, ct).ConfigureAwait(false);
        return session;
    }

    public async Task<AuthSessionDto> LoginWithSmsAsync(AuthSmsLoginRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var url = await BuildUrlAsync("/api/auth/login/sms", ct).ConfigureAwait(false);
        using var response = await _http.PostAsJsonAsync(url, request, RpcJsonOptions.Default, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);

        var payload = await response.Content.ReadFromJsonAsync<RegisterApiResponse>(RpcJsonOptions.Default, ct).ConfigureAwait(false)
            ?? throw new CloudApiException(response.StatusCode, "INVALID_RESPONSE", "Empty SMS login response.");

        var session = new AuthSessionDto(
            payload.Token,
            new AuthUserDto(
                payload.Member.Id,
                payload.Member.Email,
                payload.Member.DisplayName,
                payload.Member.Role,
                payload.Member.OrganizationId,
                Phone: payload.Member.Phone),
            payload.CreditsBalance,
            payload.PlanCode,
            RefreshToken: payload.RefreshToken,
            ExpiresAt: payload.ExpiresAt,
            RefreshExpiresAt: payload.RefreshExpiresAt);

        await _store.SaveSessionAsync(session, ct).ConfigureAwait(false);
        return session;
    }

    public async Task<AuthCodeSentDto> SendSmsCodeAsync(AuthSendSmsCodeRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var url = await BuildUrlAsync("/api/auth/sms-code", ct).ConfigureAwait(false);
        using var response = await _http.PostAsJsonAsync(url, request, RpcJsonOptions.Default, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        return new AuthCodeSentDto(true);
    }

    public async Task<AuthCodeSentDto> SendEmailCodeAsync(AuthSendEmailCodeRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var url = await BuildUrlAsync("/api/auth/email-code", ct).ConfigureAwait(false);
        using var response = await _http.PostAsJsonAsync(url, request, RpcJsonOptions.Default, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        return new AuthCodeSentDto(true);
    }

    public async Task<object> ResetPasswordAsync(AuthResetPasswordRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var url = await BuildUrlAsync("/api/auth/password/reset", ct).ConfigureAwait(false);
        using var response = await _http.PostAsJsonAsync(url, request, RpcJsonOptions.Default, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        return new { reset = true };
    }

    public async Task<AuthSessionDto> RegisterAsync(AuthRegisterRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var url = await BuildUrlAsync("/api/auth/register", ct).ConfigureAwait(false);
        using var response = await _http.PostAsJsonAsync(url, request, RpcJsonOptions.Default, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);

        var payload = await response.Content.ReadFromJsonAsync<RegisterApiResponse>(RpcJsonOptions.Default, ct).ConfigureAwait(false)
            ?? throw new CloudApiException(response.StatusCode, "INVALID_RESPONSE", "Empty register response.");

        var session = new AuthSessionDto(
            payload.Token,
            new AuthUserDto(
                payload.Member.Id,
                payload.Member.Email,
                payload.Member.DisplayName,
                payload.Member.Role,
                payload.Member.OrganizationId,
                Phone: payload.Member.Phone),
            payload.CreditsBalance,
            payload.PlanCode,
            RefreshToken: payload.RefreshToken,
            ExpiresAt: payload.ExpiresAt,
            RefreshExpiresAt: payload.RefreshExpiresAt);

        await _store.SaveSessionAsync(session, ct).ConfigureAwait(false);
        return session;
    }

    public async Task<RegistrationConfigDto> GetRegistrationConfigAsync(CancellationToken ct = default)
    {
        var url = await BuildUrlAsync("/api/auth/registration-config", ct).ConfigureAwait(false);
        using var response = await _http.GetAsync(url, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);

        return await response.Content.ReadFromJsonAsync<RegistrationConfigDto>(RpcJsonOptions.Default, ct).ConfigureAwait(false)
            ?? new RegistrationConfigDto(false);
    }

    public async Task<AuthUserDto> GetMeAsync(CancellationToken ct = default)
    {
        using var response = await SendAuthorizedWithRefreshAsync(
            token => CreateAuthorizedRequestAsync(HttpMethod.Get, "/api/auth/me", token),
            ct).ConfigureAwait(false);

        return await response.Content.ReadFromJsonAsync<AuthUserDto>(RpcJsonOptions.Default, ct).ConfigureAwait(false)
            ?? throw new CloudApiException(response.StatusCode, "INVALID_RESPONSE", "Empty account response.");
    }

    public async Task<BillingSummaryDto> GetBillingSummaryAsync(CancellationToken ct = default)
    {
        using var response = await SendAuthorizedWithRefreshAsync(
            token => CreateAuthorizedRequestAsync(HttpMethod.Get, "/api/billing/summary", token),
            ct).ConfigureAwait(false);

        return await response.Content.ReadFromJsonAsync<BillingSummaryDto>(RpcJsonOptions.Default, ct).ConfigureAwait(false)
            ?? throw new CloudApiException(response.StatusCode, "INVALID_RESPONSE", "Empty billing summary response.");
    }

    public async Task<BillingCheckinResultDto> CheckinAsync(CancellationToken ct = default)
    {
        using var response = await SendAuthorizedWithRefreshAsync(
            token => CreateAuthorizedRequestAsync(HttpMethod.Post, "/api/billing/checkin", token),
            ct).ConfigureAwait(false);

        return await response.Content.ReadFromJsonAsync<BillingCheckinResultDto>(RpcJsonOptions.Default, ct).ConfigureAwait(false)
            ?? throw new CloudApiException(response.StatusCode, "INVALID_RESPONSE", "Empty checkin response.");
    }

    public async Task<BillingRedeemResultDto> RedeemCodeAsync(string code, CancellationToken ct = default)
    {
        var normalized = (code ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(normalized))
        {
            throw new ArgumentException("请输入卡密兑换码。", nameof(code));
        }

        using var response = await SendAuthorizedWithRefreshAsync(
            async token =>
            {
                var req = await CreateAuthorizedRequestAsync(HttpMethod.Post, "/api/v1/credits/redeem", token).ConfigureAwait(false);
                req.Content = JsonContent.Create(new BillingRedeemCodeRequest(normalized), options: RpcJsonOptions.Default);
                return req;
            },
            ct).ConfigureAwait(false);

        return await response.Content.ReadFromJsonAsync<BillingRedeemResultDto>(RpcJsonOptions.Default, ct).ConfigureAwait(false)
            ?? throw new CloudApiException(response.StatusCode, "INVALID_RESPONSE", "Empty redeem response.");
    }

    public async Task<IReadOnlyList<CustomerServiceContactDto>> GetCustomerServiceContactsAsync(CancellationToken ct = default)
    {
        // P2-1: Public endpoint must NOT attach Authorization Bearer token
        var url = await BuildUrlAsync("/api/v1/credits/customer-service", ct).ConfigureAwait(false);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);

        using var response = await _http.SendAsync(req, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);

        return await response.Content.ReadFromJsonAsync<IReadOnlyList<CustomerServiceContactDto>>(RpcJsonOptions.Default, ct).ConfigureAwait(false)
            ?? [];
    }

    public async Task<ModelListDto> GetModelsAsync(CancellationToken ct = default)
    {
        using var response = await SendAuthorizedWithRefreshAsync(
            token => CreateAuthorizedRequestAsync(HttpMethod.Get, "/api/model-gateway/v1/models", token),
            ct).ConfigureAwait(false);

        var payload = await response.Content.ReadFromJsonAsync<ModelsApiResponse>(RpcJsonOptions.Default, ct).ConfigureAwait(false);
        var models = payload?.Data?.Select(item => new ModelInfoDto(
            item.Id,
            string.IsNullOrWhiteSpace(item.DisplayName) ? (string.IsNullOrWhiteSpace(item.Name) ? item.Id : item.Name) : item.DisplayName,
            item.CreditMultiplier is > 0 ? item.CreditMultiplier.Value : 1.0m,
            string.IsNullOrWhiteSpace(item.MinPlanCode) ? "free" : item.MinPlanCode,
            item.Accessible ?? true,
            item.InputCreditsPer1k,
            item.OutputCreditsPer1k,
            item.CachedInputRate,
            item.CacheWriteRate,
            item.DefaultMaxOutput)).ToList() ?? [];

        var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var pricingMap = new Dictionary<string, ModelPricingProfile>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in models)
        {
            if (string.IsNullOrWhiteSpace(m.Id))
            {
                continue;
            }
            var mult = m.CreditMultiplier > 0 ? (double)m.CreditMultiplier : 1.0;
            map[m.Id] = mult;
            var hasExplicitServerRates = m.InputCreditsPer1k is >= 0 && m.OutputCreditsPer1k is >= 0;
            pricingMap[m.Id] = hasExplicitServerRates
                ? new ModelPricingProfile(
                    mult,
                    (double)m.InputCreditsPer1k!.Value,
                    (double)m.OutputCreditsPer1k!.Value,
                    m.CachedInputRate is >= 0 ? (double)m.CachedInputRate.Value : 0.2,
                    m.CacheWriteRate is >= 0 ? (double)m.CacheWriteRate.Value : 1.25,
                    m.DefaultMaxOutput is > 0 ? m.DefaultMaxOutput.Value : 16384,
                    RoundUpToInteger: true)
                : new ModelPricingProfile(mult, 0.5, 1.5, 0.2, 1.25, 16384, RoundUpToInteger: false);
        }
        _cachedMultipliers = map;
        _cachedPricingProfiles = pricingMap;
        _multipliersCachedAt = DateTimeOffset.UtcNow;

        return new ModelListDto(models);
    }

    public async Task<BillingTransactionsPageDto> GetBillingTransactionsAsync(int limit = 20, int offset = 0, CancellationToken ct = default)
    {
        var clampedLimit = Math.Clamp(limit, 1, 100);
        var clampedOffset = Math.Max(0, offset);
        using var response = await SendAuthorizedWithRefreshAsync(
            token => CreateAuthorizedRequestAsync(
                HttpMethod.Get,
                $"/api/billing/transactions?limit={clampedLimit}&offset={clampedOffset}",
                token),
            ct).ConfigureAwait(false);

        return await response.Content.ReadFromJsonAsync<BillingTransactionsPageDto>(RpcJsonOptions.Default, ct).ConfigureAwait(false)
            ?? new BillingTransactionsPageDto([], 0);
    }

    public IAsyncEnumerable<SseChatChunk> StreamChatCompletionsAsync(
        string modelId,
        IReadOnlyList<ChatCompletionMessage> messages,
        CancellationToken ct = default)
        => StreamChatCompletionsAsync(modelId, messages, tools: null, options: null, ct);

    public IAsyncEnumerable<SseChatChunk> StreamChatCompletionsAsync(
        string modelId,
        IReadOnlyList<ChatCompletionMessage> messages,
        IReadOnlyList<ToolDefinition>? tools,
        CancellationToken ct = default)
        => StreamChatCompletionsAsync(modelId, messages, tools, options: null, ct);

    public async IAsyncEnumerable<SseChatChunk> StreamChatCompletionsAsync(
        string modelId,
        IReadOnlyList<ChatCompletionMessage> messages,
        IReadOnlyList<ToolDefinition>? tools,
        ChatRequestOptions? options,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var (endpointPath, extraHeaders, jsonPayload) = BuildChatRequestPayload(modelId, messages, tools, options);

        async Task<HttpRequestMessage> CreateRequestAsync(CancellationToken token)
        {
            var req = await CreateAuthorizedRequestAsync(HttpMethod.Post, endpointPath, token).ConfigureAwait(false);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            if (extraHeaders is not null)
            {
                foreach (var (k, v) in extraHeaders)
                {
                    req.Headers.TryAddWithoutValidation(k, v);
                }
            }
            req.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
            return req;
        }

        var attemptedRefresh = false;
        while (true)
        {
            var yieldedAny = false;
            var sessionBeforeAttempt = await _store.LoadSessionAsync(ct).ConfigureAwait(false);
            var tokenBeforeAttempt = sessionBeforeAttempt?.Token;
            var shouldRetryAfterRefresh = false;

            await using var enumerator = _sseClient.StreamDetailedAsync(CreateRequestAsync, options?.IdempotencyKey, ct).GetAsyncEnumerator(ct);
            while (true)
            {
                bool moved;
                try
                {
                    moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch (CloudApiException ex) when (
                    !yieldedAny &&
                    !attemptedRefresh &&
                    ex.StatusCode == HttpStatusCode.Unauthorized)
                {
                    attemptedRefresh = true;
                    if (await TryRefreshSessionAsync(tokenBeforeAttempt, ct).ConfigureAwait(false))
                    {
                        shouldRetryAfterRefresh = true;
                        break;
                    }

                    InvalidateLocalSession(ex.ErrorCode, ex.Message);
                    throw;
                }
                catch (CloudApiException ex) when (IsSessionInvalidationFailure(ex.StatusCode, ex.ErrorCode))
                {
                    InvalidateLocalSession(ex.ErrorCode, ex.Message);
                    throw;
                }

                if (!moved)
                {
                    break;
                }

                yieldedAny = true;
                var item = enumerator.Current;
                var c = item.Chunk;
                var cacheRead = c.CacheReadTokens ?? c.CachedTokens;
                var cacheWrite = c.CacheWriteTokens ?? item.CacheCreationInputTokens;
                yield return c with
                {
                    CachedTokens = c.CachedTokens ?? cacheRead,
                    CacheReadTokens = cacheRead,
                    CacheWriteTokens = cacheWrite
                };
            }

            if (!shouldRetryAfterRefresh)
            {
                yield break;
            }
        }
    }

    internal static (string EndpointPath, IReadOnlyDictionary<string, string>? Headers, string JsonBody) BuildChatRequestPayload(
        string modelId,
        IReadOnlyList<ChatCompletionMessage> messages,
        IReadOnlyList<ToolDefinition>? tools,
        ChatRequestOptions? options)
    {
        var assembled = options?.AssembledPrompt;
        if (assembled is null &&
            (options?.SystemBlocks is { Count: > 0 } || options?.CacheProviderHint is not null))
        {
            var zoneA = string.Empty;
            var zoneB = string.Empty;
            var remaining = messages.ToList();

            if (options.SystemBlocks is { Count: > 0 })
            {
                zoneA = options.SystemBlocks[0];
                if (options.SystemBlocks.Count > 1)
                {
                    zoneB = string.Join("\n\n", options.SystemBlocks.Skip(1));
                }
                remaining.RemoveAll(m => string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase));
            }
            else if (remaining.Count > 0 && string.Equals(remaining[0].Role, "system", StringComparison.OrdinalIgnoreCase))
            {
                zoneA = remaining[0].Content?.ToString() ?? string.Empty;
                remaining.RemoveAt(0);
            }

            assembled = new AssembledPrompt(
                zoneA,
                zoneB,
                remaining,
                remaining.Count > 0 ? remaining.Count - 1 : 0);
        }

        if (assembled is not null)
        {
            var provider = options?.CacheProviderHint ?? PromptAssembler.ResolveProviderKind(modelId);
            var adapted = PromptAssembler.AdaptForProvider(
                assembled,
                provider,
                tools,
                modelId,
                options?.WorkspaceId,
                options?.SessionId,
                options?.EpochId,
                options?.ToolChoice,
                stream: true,
                maxTokens: options?.MaxTokens > 0 ? options.MaxTokens : 16384);

            if (!string.IsNullOrWhiteSpace(options?.PromptCacheKey) &&
                provider != CacheProviderKind.Anthropic)
            {
                adapted.Body["prompt_cache_key"] = options.PromptCacheKey;
            }

            return (adapted.EndpointPath, adapted.Headers, adapted.Body.ToJsonString(RpcJsonOptions.Default));
        }

        var formattedMessages = messages.Select(m => new Dictionary<string, object?>
        {
            ["role"] = m.Role,
            ["content"] = m.Content,
            ["tool_call_id"] = m.ToolCallId,
            ["tool_calls"] = m.ToolCalls
        }.Where(kv => kv.Value is not null || kv.Key == "content").ToDictionary(kv => kv.Key, kv => kv.Value));

        var body = new Dictionary<string, object?>
        {
            ["model"] = modelId,
            ["messages"] = formattedMessages,
            ["stream"] = true,
            ["stream_options"] = new { include_usage = true }
        };
        if (tools is { Count: > 0 })
        {
            body["tools"] = tools;
        }
        if (!string.IsNullOrWhiteSpace(options?.ToolChoice))
        {
            body["tool_choice"] = options.ToolChoice;
        }
        if (!string.IsNullOrWhiteSpace(options?.PromptCacheKey))
        {
            body["prompt_cache_key"] = options.PromptCacheKey;
        }

        return (
            "/api/model-gateway/v1/chat/completions",
            null,
            JsonSerializer.Serialize(body, RpcJsonOptions.Default));
    }

    internal static SseChatChunk? ParseSsePayload(string json)
    {
        var parsed = ResilientSseStreamClient.ParseSsePayload(json);
        if (parsed.Chunk is null)
        {
            return null;
        }

        var c = parsed.Chunk;
        var cacheRead = c.CacheReadTokens ?? c.CachedTokens;
        var cacheWrite = c.CacheWriteTokens ?? parsed.CacheCreationInputTokens;
        return c with
        {
            CachedTokens = c.CachedTokens ?? cacheRead,
            CacheReadTokens = cacheRead,
            CacheWriteTokens = cacheWrite
        };
    }

    public async Task LogoutServerBestEffortAsync(CancellationToken ct = default)
    {
        try
        {
            var session = await _store.LoadSessionAsync(ct).ConfigureAwait(false);
            if (session is null || (string.IsNullOrWhiteSpace(session.Token) && string.IsNullOrWhiteSpace(session.RefreshToken)))
            {
                return;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));
            var url = await BuildUrlAsync("/api/auth/logout", timeoutCts.Token).ConfigureAwait(false);
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            if (!string.IsNullOrWhiteSpace(session.Token))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
            }
            if (!string.IsNullOrWhiteSpace(session.RefreshToken))
            {
                req.Headers.TryAddWithoutValidation("X-Refresh-Token", session.RefreshToken);
            }
            using var _ = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort remote logout; local DPAPI store is always cleared by caller.
        }
    }

    public async Task<bool> TryRefreshSessionAsync(string? failedAccessToken = null, CancellationToken ct = default)
    {
        await _refreshLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await _store.LoadSessionAsync(ct).ConfigureAwait(false);
            if (current is null)
            {
                return false;
            }

            // Single-flight: another concurrent caller already rotated the token.
            if (!string.IsNullOrEmpty(failedAccessToken) &&
                !string.Equals(current.Token, failedAccessToken, StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(current.Token))
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(current.RefreshToken))
            {
                return false;
            }

            var url = await BuildUrlAsync("/api/auth/refresh", ct).ConfigureAwait(false);
            using var response = await _http.PostAsJsonAsync(
                url,
                new { refreshToken = current.RefreshToken },
                RpcJsonOptions.Default,
                ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            var payload = await response.Content.ReadFromJsonAsync<LoginApiResponse>(RpcJsonOptions.Default, ct).ConfigureAwait(false);
            if (payload is null || string.IsNullOrWhiteSpace(payload.Token))
            {
                return false;
            }

            var updated = new AuthSessionDto(
                payload.Token,
                new AuthUserDto(
                    payload.Member.Id,
                    payload.Member.Email,
                    payload.Member.DisplayName,
                    payload.Member.Role,
                    payload.Member.OrganizationId,
                    MustChangePassword: payload.Member.MustChangePassword,
                    Phone: payload.Member.Phone),
                current.CreditsBalance,
                current.PlanCode,
                RefreshToken: payload.RefreshToken ?? current.RefreshToken,
                ExpiresAt: payload.ExpiresAt,
                RefreshExpiresAt: payload.RefreshExpiresAt ?? current.RefreshExpiresAt);

            await _store.SaveSessionAsync(updated, ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async Task<HttpResponseMessage> SendAuthorizedWithRefreshAsync(
        Func<CancellationToken, Task<HttpRequestMessage>> requestFactory,
        CancellationToken ct)
    {
        var sessionBefore = await _store.LoadSessionAsync(ct).ConfigureAwait(false);
        var tokenBefore = sessionBefore?.Token;

        using var req = await requestFactory(ct).ConfigureAwait(false);
        var response = await _http.SendAsync(req, ct).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.Unauthorized &&
            await TryRefreshSessionAsync(tokenBefore, ct).ConfigureAwait(false))
        {
            response.Dispose();
            using var retryReq = await requestFactory(ct).ConfigureAwait(false);
            response = await _http.SendAsync(retryReq, ct).ConfigureAwait(false);
        }

        try
        {
            await EnsureAuthorizedSuccessAsync(response, ct).ConfigureAwait(false);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private async Task<HttpRequestMessage> CreateAuthorizedRequestAsync(HttpMethod method, string relativePath, CancellationToken ct)
    {
        var session = await _store.LoadSessionAsync(ct).ConfigureAwait(false);
        if (session is null || string.IsNullOrWhiteSpace(session.Token))
        {
            throw new CloudApiException(HttpStatusCode.Unauthorized, "UNAUTHORIZED", "Please sign in first.");
        }

        // Proactively rotate access token when within 5 minutes of expiry.
        if (session.ExpiresAt.HasValue &&
            session.ExpiresAt.Value <= DateTimeOffset.UtcNow.Add(ProactiveRefreshSkew) &&
            !string.IsNullOrWhiteSpace(session.RefreshToken))
        {
            if (await TryRefreshSessionAsync(session.Token, ct).ConfigureAwait(false))
            {
                session = await _store.LoadSessionAsync(ct).ConfigureAwait(false) ?? session;
            }
        }

        var url = await BuildUrlAsync(relativePath, ct).ConfigureAwait(false);
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
        if (relativePath.StartsWith("/api/model-gateway/", StringComparison.OrdinalIgnoreCase))
        {
            GatewayClientSigner.SignRequest(req, session.Token);
        }
        return req;
    }

    private async Task EnsureAuthorizedSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var (code, message) = ParseErrorBody(response.StatusCode, body);
        if (IsSessionInvalidationFailure(response.StatusCode, code))
        {
            InvalidateLocalSession(code, message);
        }
        throw new CloudApiException(response.StatusCode, code, message);
    }

    private static bool IsSessionInvalidationFailure(HttpStatusCode statusCode, string? code)
        => statusCode == HttpStatusCode.Unauthorized ||
           (statusCode == HttpStatusCode.Forbidden &&
            string.Equals(code, "ACCOUNT_DISABLED", StringComparison.OrdinalIgnoreCase));

    private void InvalidateLocalSession(string code, string message)
    {
        try
        {
            _store.ClearSession();
        }
        catch
        {
            // Ignore local storage cleanup errors when handling auth invalidation.
        }

        SessionInvalidated?.Invoke(code, message);
    }

    private async Task<string> BuildUrlAsync(string relativePath, CancellationToken ct)
    {
        var settings = await _store.LoadSettingsAsync(ct).ConfigureAwait(false);
        if (!DpapiTokenStore.TryValidateApiBaseUrl(settings.ApiBaseUrl, DpapiTokenStore.IsLoopbackHttpAllowedByBuild, out var baseUrl, out var error))
        {
            throw new CloudApiException(HttpStatusCode.BadRequest, "INSECURE_API_URL", error ?? "Insecure API base URL.");
        }
        return $"{baseUrl.TrimEnd('/')}{relativePath}";
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var (code, message) = ParseErrorBody(response.StatusCode, body);
        throw new CloudApiException(response.StatusCode, code, message);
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

    private sealed record LoginMemberApi(
        string Id,
        string OrganizationId,
        string Email,
        string DisplayName,
        string Role,
        bool MustChangePassword,
        string? Phone = null);

    private sealed record LoginApiResponse(
        string Token,
        LoginMemberApi Member,
        string? RefreshToken = null,
        DateTimeOffset? ExpiresAt = null,
        DateTimeOffset? RefreshExpiresAt = null);

    private sealed record RegisterMemberApi(
        string Id,
        string Email,
        string DisplayName,
        string Role,
        string OrganizationId,
        string? Phone = null);

    private sealed record RegisterApiResponse(
        string Token,
        RegisterMemberApi Member,
        long? CreditsBalance,
        string? PlanCode,
        string? RefreshToken = null,
        DateTimeOffset? ExpiresAt = null,
        DateTimeOffset? RefreshExpiresAt = null);

    private sealed record ModelItemApi(
        string Id,
        string? Name,
        string? DisplayName,
        decimal? CreditMultiplier,
        string? MinPlanCode,
        bool? Accessible,
        decimal? InputCreditsPer1k = null,
        decimal? OutputCreditsPer1k = null,
        decimal? CachedInputRate = null,
        decimal? CacheWriteRate = null,
        int? DefaultMaxOutput = null);

    private sealed record ModelsApiResponse(IReadOnlyList<ModelItemApi>? Data);
}
