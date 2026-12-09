using System.Net;
using System.Text;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Cloud;
using Xunit;

namespace WorkFunny.Engine.Tests;

public sealed class GatewayClientSignerAndSessionTests : IDisposable
{
    private readonly string _tempDir;

    public GatewayClientSignerAndSessionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"wf-signer-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup failure
        }
    }

    [Fact]
    public async Task ModelGatewayRequest_AttachesDynamicSignatureHeaders()
    {
        HttpRequestMessage? captured = null;
        var handler = new StubHandler(req =>
        {
            captured = req;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"object":"list","data":[]}""", Encoding.UTF8, "application/json")
            };
        });

        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSettingsAsync(new AppSettings(ApiBaseUrl: "https://work.funny.gs.cn"));
        await store.SaveSessionAsync(new AuthSessionDto(
            "session-token-abc",
            new AuthUserDto("u-1", "a@b.com", "Alice", "personal", "org_personal_public")));

        using var http = new HttpClient(handler);
        var client = new CloudApiClient(http, store);

        var result = await client.GetModelsAsync();
        Assert.NotNull(result);
        Assert.NotNull(captured);
        Assert.True(captured!.Headers.TryGetValues(GatewayClientSigner.HeaderClientVersion, out var versions));
        Assert.NotEmpty(versions!);
        Assert.True(captured.Headers.TryGetValues(GatewayClientSigner.HeaderTimestamp, out var tsVals));
        Assert.True(captured.Headers.TryGetValues(GatewayClientSigner.HeaderNonce, out var nonceVals));
        Assert.True(captured.Headers.TryGetValues(GatewayClientSigner.HeaderSignature, out var sigVals));

        var ts = tsVals!.Single();
        var nonce = nonceVals!.Single();
        var sig = sigVals!.Single();
        var expectedSig = GatewayClientSigner.ComputeSignature(
            GatewayClientSigner.DefaultSigningSecret,
            "GET",
            "/api/model-gateway/v1/models",
            ts,
            nonce,
            "session-token-abc");
        Assert.Equal(expectedSig, sig);
    }

    [Fact]
    public async Task AuthorizedRequest_On401OrAccountDisabled_ClearsLocalSessionAndRaisesEvent()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent(
                """{"code":"ACCOUNT_DISABLED","message":"该账号已被封禁或停用"}""",
                Encoding.UTF8,
                "application/json")
        });

        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSettingsAsync(new AppSettings(ApiBaseUrl: "https://work.funny.gs.cn"));
        await store.SaveSessionAsync(new AuthSessionDto(
            "session-token-banned",
            new AuthUserDto("u-2", "banned@b.com", "Banned", "personal", "org_personal_public")));

        using var http = new HttpClient(handler);
        var client = new CloudApiClient(http, store);

        string? invalidatedCode = null;
        client.SessionInvalidated += (code, _) => invalidatedCode = code;

        var ex = await Assert.ThrowsAsync<CloudApiException>(() => client.GetBillingSummaryAsync());
        Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
        Assert.Equal("ACCOUNT_DISABLED", invalidatedCode);
        Assert.Null(await store.LoadSessionAsync());
    }

    [Fact]
    public async Task AuthorizedRequest_On401_AutoRefreshesAndRetriesTransparently()
    {
        var refreshCalls = 0;
        var summaryCalls = 0;
        var handler = new StubHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/auth/refresh")
            {
                refreshCalls++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"token":"new-access-token","refreshToken":"new-refresh-token","expiresAt":"2099-01-01T00:00:00Z","refreshExpiresAt":"2099-02-01T00:00:00Z","member":{"id":"u-3","organizationId":"org_personal_public","email":"c@d.com","displayName":"Carol","role":"personal","mustChangePassword":false}}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            if (path == "/api/billing/summary")
            {
                summaryCalls++;
                var auth = req.Headers.Authorization?.Parameter;
                if (auth == "expired-access-token")
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    {
                        Content = new StringContent("""{"message":"Login expired"}""", Encoding.UTF8, "application/json")
                    };
                }

                if (auth == "new-access-token")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"planCode":"pro","planName":"Pro","creditsBalance":888,"checkedInToday":true,"nextCheckinCredits":100,"monthlyCreditsLimit":10000}""",
                            Encoding.UTF8,
                            "application/json")
                    };
                }
            }

            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        });

        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSettingsAsync(new AppSettings(ApiBaseUrl: "https://work.funny.gs.cn"));
        await store.SaveSessionAsync(new AuthSessionDto(
            "expired-access-token",
            new AuthUserDto("u-3", "c@d.com", "Carol", "personal", "org_personal_public"),
            RefreshToken: "old-refresh-token",
            ExpiresAt: DateTimeOffset.UtcNow.AddHours(1)));

        using var http = new HttpClient(handler);
        var client = new CloudApiClient(http, store);

        var invalidated = false;
        client.SessionInvalidated += (_, _) => invalidated = true;

        var summary = await client.GetBillingSummaryAsync();
        Assert.Equal("pro", summary.PlanCode);
        Assert.Equal(888, summary.CreditsBalance);
        Assert.Equal(1, refreshCalls);
        Assert.Equal(2, summaryCalls);
        Assert.False(invalidated);

        var saved = await store.LoadSessionAsync();
        Assert.NotNull(saved);
        Assert.Equal("new-access-token", saved!.Token);
        Assert.Equal("new-refresh-token", saved.RefreshToken);
    }

    [Fact]
    public async Task AuthorizedRequest_WhenRefreshFails_ClearsSessionAndRaisesInvalidated()
    {
        var handler = new StubHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/auth/refresh")
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("""{"code":"REFRESH_TOKEN_REVOKED","message":"刷新令牌已失效"}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("""{"message":"Login expired"}""", Encoding.UTF8, "application/json")
            };
        });

        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSettingsAsync(new AppSettings(ApiBaseUrl: "https://work.funny.gs.cn"));
        await store.SaveSessionAsync(new AuthSessionDto(
            "expired-access-token",
            new AuthUserDto("u-4", "d@e.com", "Dave", "personal", "org_personal_public"),
            RefreshToken: "revoked-refresh-token",
            ExpiresAt: DateTimeOffset.UtcNow.AddHours(1)));

        using var http = new HttpClient(handler);
        var client = new CloudApiClient(http, store);

        string? invalidatedCode = null;
        client.SessionInvalidated += (code, _) => invalidatedCode = code;

        var ex = await Assert.ThrowsAsync<CloudApiException>(() => client.GetMeAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
        Assert.NotNull(invalidatedCode);
        Assert.Null(await store.LoadSessionAsync());
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
