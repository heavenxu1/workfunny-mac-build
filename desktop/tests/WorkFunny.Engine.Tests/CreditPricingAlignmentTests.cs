using System.Collections.Concurrent;
using System.Net;
using System.Text;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Storage;

namespace WorkFunny.Engine.Tests;

public sealed class CreditPricingAlignmentTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_pricing_align_{Guid.NewGuid():N}");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(_tempDir))
                {
                    Directory.Delete(_tempDir, recursive: true);
                }
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(25);
            }
            catch (UnauthorizedAccessException) when (attempt < 4)
            {
                Thread.Sleep(25);
            }
            catch
            {
                return;
            }
        }
    }

    [Fact]
    public void ComputeStepCredits_WithServerPricingSpec_MatchesServerSettlementAndCacheDiscount()
    {
        var spec = new ModelPricingSpec(
            InputCreditsPer1k: 2.0,
            OutputCreditsPer1k: 4.0,
            CreditMultiplier: 1.5,
            CachedInputRate: 0.2,
            CacheWriteRate: 1.25,
            RoundUpToInteger: true);

        // (1000*2 + 500*4) * 1.5 / 1000 = 6.0 -> 6
        Assert.Equal(6.0, TurnBudgetTracker.ComputeStepCredits(1000, 500, 0, spec));

        // 10000 prompt (8000 cached, 2000 uncached) + 0 output:
        // ((2000*2) + (8000*2*0.2)) * 1.5 / 1000 = (4000 + 3200) * 1.5 / 1000 = 10.8 -> ceil = 11
        Assert.Equal(11.0, TurnBudgetTracker.ComputeStepCredits(10000, 0, 8000, spec));

        // Zero tokens -> 0
        Assert.Equal(0.0, TurnBudgetTracker.ComputeStepCredits(0, 0, 0, spec));
    }

    [Fact]
    public async Task AgentLoop_UsesServerSyncedModelPricingFromModelsEndpoint()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-price", new AuthUserDto("u1", "a@b.com", "Alice", "personal", "org1")));

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/models")
            {
                var json = """
                    {
                      "object": "list",
                      "data": [
                        {
                          "id": "glm-5.3",
                          "displayName": "GLM-5.3",
                          "creditMultiplier": 1.0,
                          "inputCreditsPer1k": 2.0,
                          "outputCreditsPer1k": 6.0,
                          "cachedInputRate": 0.2,
                          "cacheWriteRate": 1.25,
                          "defaultMaxOutput": 4096,
                          "minPlanCode": "free",
                          "accessible": true
                        }
                      ]
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }

            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                // 6000 prompt (5000 cached -> 1000 uncached) + 1000 completion:
                // ((1000*2) + (5000*2*0.2) + (1000*6)) / 1000 = (2000 + 2000 + 6000) / 1000 = 10.0
                var sse = """
                    data: {"choices":[{"delta":{"content":"Aligned."},"finish_reason":"stop"}]}

                    data: {"choices":[],"usage":{"prompt_tokens":6000,"completion_tokens":1000,"prompt_tokens_details":{"cached_tokens":5000}}}

                    data: [DONE]

                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                };
            }

            if (req.RequestUri.AbsolutePath == "/api/billing/summary")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"planCode":"free","planName":"Free","creditsBalance":90,"checkedInToday":true,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "align.db"));
        using var chat = new SseChatService(api, db, mcp: new McpManager(Path.Combine(_tempDir, "mcp.json")), appDataRoot: _tempDir);

        var events = new ConcurrentQueue<RpcEvent>();
        chat.EventEmitted += evt => events.Enqueue(evt);

        var accepted = chat.StartSend(new ChatSendRequest("s-align", "glm-5.3", "Test pricing sync"));
        var task = chat.GetActiveTurnTask(accepted.SessionId);
        if (task is not null) await task;

        var logs = chat.GetUsageLogs("s-align")
            .Where(l => !string.IsNullOrWhiteSpace(l.MessageId))
            .ToList();
        Assert.Single(logs);
        Assert.Equal(10.0, logs[0].EstimatedCredits);

        var doneEvt = events.FirstOrDefault(e => e.Event == "chat.done")?.Payload as ChatDoneEvent;
        Assert.NotNull(doneEvt?.UsageSummary);
        Assert.Equal(10.0, doneEvt!.UsageSummary!.EstimatedCredits);
    }

    [Fact]
    public async Task GetModelPricingAsync_FallsBackCleanlyWhenServerOmitsExplicitRates()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-legacy", new AuthUserDto("u1", "a@b.com", "Alice", "personal", "org1")));

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/models")
            {
                var json = """
                    {
                      "object": "list",
                      "data": [
                        { "id": "legacy-model", "creditMultiplier": 2.0, "accessible": true }
                      ]
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, store);

        var legacy = await api.GetModelPricingAsync("legacy-model");
        Assert.Equal(2.0, legacy.CreditMultiplier);
        Assert.False(legacy.RoundUpToInteger);
        Assert.Equal(0.5, legacy.InputCreditsPer1k);
        Assert.Equal(1.5, legacy.OutputCreditsPer1k);
    }
}
