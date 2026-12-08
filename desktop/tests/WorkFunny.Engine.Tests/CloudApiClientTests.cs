using System.Net;
using System.Text;
using System.Text.Json;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Cloud;

namespace WorkFunny.Engine.Tests;

public sealed class CloudApiClientTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_api_test_{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task LoginAndSummary_SendExpectedRequestsAndPersistToken()
    {
        var store = new DpapiTokenStore(_tempDir);
        string? capturedAuthHeader = null;

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/auth/login")
            {
                return JsonResponse(HttpStatusCode.OK, """
                    {
                      "token": "jwt-123",
                      "member": {
                        "id": "m1",
                        "organizationId": "org1",
                        "email": "a@b.com",
                        "displayName": "Bob",
                        "role": "personal",
                        "mustChangePassword": false
                      }
                    }
                    """);
            }

            if (req.RequestUri.AbsolutePath == "/api/billing/summary")
            {
                capturedAuthHeader = req.Headers.Authorization?.ToString();
                return JsonResponse(HttpStatusCode.OK, """
                    {
                      "planCode": "free",
                      "planName": "个人免费版",
                      "expiresAt": null,
                      "creditsBalance": 250,
                      "checkedInToday": false,
                      "nextCheckinCredits": 100,
                      "monthlyCreditsLimit": 0
                    }
                    """);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var client = new CloudApiClient(http, store);

        var session = await client.LoginAsync(new AuthLoginRequest("a@b.com", "pass1234"));
        Assert.Equal("jwt-123", session.Token);
        Assert.Equal("Bob", session.User.DisplayName);

        var summary = await client.GetBillingSummaryAsync();
        Assert.Equal("Bearer jwt-123", capturedAuthHeader);
        Assert.Equal(250, summary.CreditsBalance);
    }

    [Fact]
    public async Task StreamChatCompletions_ParsesSseDeltasAndUsage()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-xyz", new AuthUserDto("u1", "a@b.com", "Bob", "personal", "org1")));

        var sse = """
            : keepalive

            data: {"choices":[{"delta":{"content":"Hello"}}]}

            data: {"choices":[{"delta":{"content":" world"},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":5}}

            data: [DONE]

            """;

        var handler = new StubHttpMessageHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            });

        using var http = new HttpClient(handler);
        var client = new CloudApiClient(http, store);

        var chunks = new List<SseChatChunk>();
        await foreach (var chunk in client.StreamChatCompletionsAsync("glm-5.3-high", [new ChatCompletionMessage("user", "hi")]))
        {
            chunks.Add(chunk);
        }

        Assert.Equal(2, chunks.Count);
        Assert.Equal("Hello", chunks[0].DeltaText);
        Assert.Equal(" world", chunks[1].DeltaText);
        Assert.Equal("stop", chunks[1].FinishReason);
        Assert.Equal(10, chunks[1].PromptTokens);
        Assert.Equal(5, chunks[1].CompletionTokens);
    }

    [Fact]
    public async Task StreamChatCompletions_Returns402InsufficientCredits_ThrowsCloudApiException()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-xyz", new AuthUserDto("u1", "a@b.com", "Bob", "personal", "org1")));

        var handler = new StubHttpMessageHandler((_, _) =>
            JsonResponse(HttpStatusCode.PaymentRequired, """
                {
                  "error": {
                    "code": "INSUFFICIENT_CREDITS",
                    "message": "积分余额不足，请每日签到或升级订阅套餐"
                  }
                }
                """));

        using var http = new HttpClient(handler);
        var client = new CloudApiClient(http, store);

        var ex = await Assert.ThrowsAsync<CloudApiException>(async () =>
        {
            await foreach (var _ in client.StreamChatCompletionsAsync("glm-5.3-high", [new ChatCompletionMessage("user", "hi")]))
            {
            }
        });

        Assert.Equal(HttpStatusCode.PaymentRequired, ex.StatusCode);
        Assert.Equal("INSUFFICIENT_CREDITS", ex.ErrorCode);
    }

    [Fact]
    public async Task PhoneSmsAuthFlows_SendCode_Register_SmsLogin_PasswordReset_And_CapabilityRegistry_WorkAndRejectErrors()
    {
        // 1. Verify RpcCapabilityRegistry registers all new phone/SMS auth RPC methods as MainOnly without Companion access
        foreach (var method in new[] { "auth.loginSms", "auth.sendSmsCode", "auth.sendEmailCode", "auth.resetPassword" })
        {
            var mainEval = RpcCapabilityRegistry.EvaluateAccess(RpcExecutionContext.Main(), method);
            Assert.True(mainEval.IsRegistered);
            Assert.True(mainEval.IsTrustLevelAllowed);
            Assert.False(mainEval.RequiresNativeConfirmation);

            var companionEval = RpcCapabilityRegistry.EvaluateAccess(RpcExecutionContext.Companion(), method);
            Assert.False(companionEval.IsTrustLevelAllowed);
        }

        var store = new DpapiTokenStore(_tempDir);
        var capturedPaths = new List<(string Path, string Body)>();

        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            var body = req.Content is null ? string.Empty : await req.Content.ReadAsStringAsync(ct);
            capturedPaths.Add((req.RequestUri!.AbsolutePath, body));

            return req.RequestUri.AbsolutePath switch
            {
                "/api/auth/registration-config" => JsonResponse(HttpStatusCode.OK, """
                    {
                      "emailRegistrationEnabled": true,
                      "emailVerificationRequired": false,
                      "smsRegistrationEnabled": true,
                      "smsLoginEnabled": true,
                      "activeSmsProvider": "tencent"
                    }
                    """),
                "/api/auth/sms-code" when body.Contains("\"13800138000\"", StringComparison.Ordinal) => JsonResponse(HttpStatusCode.OK, """{"sent":true}"""),
                "/api/auth/sms-code" => JsonResponse(HttpStatusCode.TooManyRequests, """{"code":"SMS_CODE_COOLDOWN","message":"请 60 秒后再试"}"""),
                "/api/auth/register" => JsonResponse(HttpStatusCode.OK, """
                    {
                      "token": "jwt-phone-reg",
                      "member": {
                        "id": "m-phone-1",
                        "email": "p_13800138000@phone.workfunny.local",
                        "phone": "13800138000",
                        "displayName": "138****8000",
                        "role": "personal",
                        "organizationId": "personal"
                      },
                      "creditsBalance": 1000,
                      "planCode": "free"
                    }
                    """),
                "/api/auth/login/sms" when body.Contains("\"654321\"", StringComparison.Ordinal) => JsonResponse(HttpStatusCode.OK, """
                    {
                      "token": "jwt-phone-sms-login",
                      "member": {
                        "id": "m-phone-1",
                        "email": "p_13800138000@phone.workfunny.local",
                        "phone": "13800138000",
                        "displayName": "138****8000",
                        "role": "personal",
                        "organizationId": "personal"
                      },
                      "creditsBalance": 1200,
                      "planCode": "pro"
                    }
                    """),
                "/api/auth/login/sms" => JsonResponse(HttpStatusCode.BadRequest, """{"code":"INVALID_SMS_CODE","message":"短信验证码错误"}"""),
                "/api/auth/password/reset" => JsonResponse(HttpStatusCode.OK, """{"reset":true}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });

        using var http = new HttpClient(handler);
        var client = new CloudApiClient(http, store);

        var regCfg = await client.GetRegistrationConfigAsync();
        Assert.True(regCfg.SmsRegistrationEnabled);
        Assert.True(regCfg.SmsLoginEnabled);
        Assert.Equal("tencent", regCfg.ActiveSmsProvider);

        var sentOk = await client.SendSmsCodeAsync(new AuthSendSmsCodeRequest("13800138000", "register"));
        Assert.True(sentOk.Sent);

        // Negative case: cooldown 429 surfaces CloudApiException with SMS_CODE_COOLDOWN
        var cooldownEx = await Assert.ThrowsAsync<CloudApiException>(() =>
            client.SendSmsCodeAsync(new AuthSendSmsCodeRequest("13900139000", "register")));
        Assert.Equal(HttpStatusCode.TooManyRequests, cooldownEx.StatusCode);
        Assert.Equal("SMS_CODE_COOLDOWN", cooldownEx.ErrorCode);

        // Phone registration persists session + phone field
        var regSession = await client.RegisterAsync(new AuthRegisterRequest(
            Phone: "13800138000",
            SmsCode: "123456",
            Password: "PhonePassword123!"));
        Assert.Equal("jwt-phone-reg", regSession.Token);
        Assert.Equal("13800138000", regSession.User.Phone);
        Assert.Equal(1000, regSession.CreditsBalance);

        // Negative case: wrong SMS login code throws CloudApiException
        var badSmsEx = await Assert.ThrowsAsync<CloudApiException>(() =>
            client.LoginWithSmsAsync(new AuthSmsLoginRequest("13800138000", "000000")));
        Assert.Equal(HttpStatusCode.BadRequest, badSmsEx.StatusCode);
        Assert.Equal("INVALID_SMS_CODE", badSmsEx.ErrorCode);

        // Positive SMS login updates persisted session
        var smsSession = await client.LoginWithSmsAsync(new AuthSmsLoginRequest("13800138000", "654321"));
        Assert.Equal("jwt-phone-sms-login", smsSession.Token);
        Assert.Equal("13800138000", smsSession.User.Phone);
        Assert.Equal(1200, smsSession.CreditsBalance);

        var saved = await store.LoadSessionAsync();
        Assert.NotNull(saved);
        Assert.Equal("jwt-phone-sms-login", saved!.Token);
        Assert.Equal("13800138000", saved.User.Phone);

        var resetRes = await client.ResetPasswordAsync(new AuthResetPasswordRequest(
            NewPassword: "NewStrongPassword123!",
            Phone: "13800138000",
            SmsCode: "654321"));
        using var resetDoc = JsonDocument.Parse(JsonSerializer.Serialize(resetRes));
        Assert.True(resetDoc.RootElement.GetProperty("reset").GetBoolean());
    }

    [Fact]
    public async Task P2_1_SecurityHardening_HttpsOnlyInRelease_NoAutoRedirect_And_NoTokenOnPublicContacts()
    {
        // 1. Release mode rejects ALL http:// (including loopback) and allows https://
        Assert.True(DpapiTokenStore.TryValidateApiBaseUrl("https://work.funny.gs.cn", allowLoopbackHttp: false, out var okUrl, out _));
        Assert.Equal("https://work.funny.gs.cn", okUrl);
        Assert.False(DpapiTokenStore.TryValidateApiBaseUrl("http://127.0.0.1:18890", allowLoopbackHttp: false, out _, out _));
        Assert.False(DpapiTokenStore.TryValidateApiBaseUrl("http://evil.example.com", allowLoopbackHttp: false, out _, out _));

        // 2. Debug mode allows http://127.0.0.1 and http://localhost, but still rejects remote http://
        Assert.True(DpapiTokenStore.TryValidateApiBaseUrl("http://127.0.0.1:18890", allowLoopbackHttp: true, out _, out _));
        Assert.True(DpapiTokenStore.TryValidateApiBaseUrl("http://localhost:18890", allowLoopbackHttp: true, out _, out _));
        Assert.False(DpapiTokenStore.TryValidateApiBaseUrl("http://evil.example.com", allowLoopbackHttp: true, out _, out _));

        // 3. Updating settings with remote plaintext http:// throws ArgumentException
        var store = new DpapiTokenStore(_tempDir);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.UpdateSettingsAsync(new SaveSettingsRequest(ApiBaseUrl: "http://evil.example.com")));

        // 4. HttpClientChannels disables AllowAutoRedirect on credential channels (Control/SSE),
        //    while allowing redirects on public unauthenticated AssetDownload channel (CDN/voice model mirrors).
        //    SSE channel also disables AutomaticDecompression so reverse proxies never gzip-buffer small SSE chunks.
        using var handler = HttpClientChannels.CreateHardenedHandler(isSse: false);
        Assert.False(handler.AllowAutoRedirect);
        Assert.Equal(DecompressionMethods.GZip | DecompressionMethods.Deflate, handler.AutomaticDecompression);
        using var sseHandler = HttpClientChannels.CreateHardenedHandler(isSse: true);
        Assert.False(sseHandler.AllowAutoRedirect);
        Assert.Equal(DecompressionMethods.None, sseHandler.AutomaticDecompression);
        using var assetHandler = HttpClientChannels.CreateHardenedHandler(isSse: false, allowAutoRedirect: true);
        Assert.True(assetHandler.AllowAutoRedirect);

        // 5. GetCustomerServiceContactsAsync must NOT attach Authorization Bearer token even when signed in
        await store.SaveSessionAsync(new AuthSessionDto("secret-bearer-token", new AuthUserDto("u1", "a@b.com", "Bob", "personal", "org1")));
        string? capturedContactsAuth = "SENTINEL";
        var stubHandler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/v1/credits/customer-service")
            {
                capturedContactsAuth = req.Headers.Authorization?.ToString();
                return JsonResponse(HttpStatusCode.OK, "[]");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(stubHandler);
        var client = new CloudApiClient(http, store);
        var contacts = await client.GetCustomerServiceContactsAsync();
        Assert.Empty(contacts);
        Assert.Null(capturedContactsAuth);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode code, string json)
        => new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

internal sealed class StubHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

    public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
    {
        _handler = (req, ct) => Task.FromResult(handler(req, ct));
    }

    public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
    {
        _handler = handler;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => _handler(request, cancellationToken);
}
