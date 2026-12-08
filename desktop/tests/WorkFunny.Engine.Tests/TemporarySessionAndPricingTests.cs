using System.Net;
using System.Text;
using System.Text.Json;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Memory;
using WorkFunny.Engine.Storage;

namespace WorkFunny.Engine.Tests;

public sealed class TemporarySessionAndPricingTests : IDisposable
{
    private readonly string _tempDir;

    public TemporarySessionAndPricingTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"WorkFunny_TempFix_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // best effort
        }
    }

    [Fact]
    public async Task TemporarySession_ExposesBuiltInOfficeTools_AndBlocksCrossWorkspaceKnowledgeAndMemoryLeak()
    {
        var store = new DpapiTokenStore(Path.Combine(_tempDir, "dpapi"));
        await store.SaveSessionAsync(new AuthSessionDto("tok-temp", new AuthUserDto("u-1", "u@test.local", "Tester", "personal", "org-1")));

        var db = new AppDatabase(Path.Combine(_tempDir, "temp_iso.db"));
        var memory = new MemoryService(db);

        // Seed one workspace-private memory (FZV5) and one global user preference memory
        memory.Save(new MemorySaveRequest("FZV5 进度", MemoryCategories.Fact, "FZV5 商业地产项目里程碑", WorkspaceId: "ws-fzv5"));
        memory.Save(new MemorySaveRequest("称呼偏好", MemoryCategories.Preference, "请用简洁中文回复", WorkspaceId: null));

        // 1. Verify globalOnly=true isolates FZV5 memory while retaining global memory
        var tempIndex = memory.BuildFrozenMemoryIndex(workspaceId: null, globalOnly: true);
        Assert.DoesNotContain("FZV5", tempIndex);
        Assert.Contains("请用简洁中文回复", tempIndex);

        // 2. Verify temporary session sends built-in office_write / office_update_pptx tools and omits search_knowledge
        string? capturedRequestBody = null;
        using var http = new HttpClient(new StubHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/models")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"id":"glm-5.3","displayName":"GLM-5.3","creditMultiplier":1,"minPlanCode":"free","accessible":true,"inputCreditsPer1k":2.5,"outputCreditsPer1k":7.5,"cachedInputRate":0.2,"cacheWriteRate":1.25,"defaultMaxOutput":4096}]}""", Encoding.UTF8, "application/json")
                };
            }
            if (req.RequestUri.AbsolutePath == "/api/billing/summary")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":1000,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""", Encoding.UTF8, "application/json")
                };
            }
            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                capturedRequestBody = await req.Content!.ReadAsStringAsync(ct);
                var sse = "data: {\"id\":\"c1\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"好的，我可以直接调用内置 Office 工具为您生成 PPT。\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":1000,\"completion_tokens\":100}}\n\ndata: [DONE]\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var cloudApi = new CloudApiClient(http, store);
        using var chat = new SseChatService(
            cloudApi,
            db,
            mcp: new WorkFunny.Engine.Extensions.McpManager(Path.Combine(_tempDir, "mcp.json")),
            appDataRoot: _tempDir);

        var session = chat.CreateSession(new ChatCreateSessionRequest("PPT 临时对话", Temporary: true));
        var acc = chat.StartSend(new ChatSendRequest(session.Id, "glm-5.3", "你可以帮我生成PPT嘛", Temporary: true));
        await chat.GetActiveTurnTask(acc.SessionId)!;

        Assert.NotNull(capturedRequestBody);
        using var doc = JsonDocument.Parse(capturedRequestBody!);
        var toolNames = doc.RootElement.GetProperty("tools")
            .EnumerateArray()
            .Select(t => t.GetProperty("function").GetProperty("name").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Contains("office_write", toolNames);
        Assert.Contains("office_read", toolNames);
        Assert.Contains("office_update_pptx", toolNames);
        Assert.Contains("office_update_docx", toolNames);
        Assert.Contains("office_update_excel", toolNames);
        Assert.DoesNotContain("search_knowledge", toolNames);

        // Prompt must NOT leak FZV5 workspace memory
        Assert.DoesNotContain("FZV5", capturedRequestBody!);
    }

    [Fact]
    public async Task CloudApiClient_InvalidateModelPricingCache_PicksUpUpdatedServerRatesImmediately()
    {
        var store = new DpapiTokenStore(Path.Combine(_tempDir, "dpapi_price"));
        await store.SaveSessionAsync(new AuthSessionDto("tok-price", new AuthUserDto("u-2", "p@test.local", "PriceUser", "personal", "org-1")));

        var callCount = 0;
        using var http = new HttpClient(new StubHandler((_, _) =>
        {
            var n = Interlocked.Increment(ref callCount);
            var json = n == 1
                ? """{"data":[{"id":"glm-5.3","displayName":"GLM-5.3","creditMultiplier":1,"minPlanCode":"free","accessible":true,"inputCreditsPer1k":100,"outputCreditsPer1k":200}]}"""
                : """{"data":[{"id":"glm-5.3","displayName":"GLM-5.3","creditMultiplier":1,"minPlanCode":"free","accessible":true,"inputCreditsPer1k":2.5,"outputCreditsPer1k":7.5}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }));

        var cloudApi = new CloudApiClient(http, store);
        var first = await cloudApi.GetModelPricingAsync("glm-5.3");
        Assert.Equal(100.0, first.InputCreditsPer1k);
        Assert.Equal(200.0, first.OutputCreditsPer1k);

        // Cached within 30s TTL
        var cached = await cloudApi.GetModelPricingAsync("glm-5.3");
        Assert.Equal(100.0, cached.InputCreditsPer1k);
        Assert.Equal(1, callCount);

        // Invalidating cache immediately fetches updated server pricing
        cloudApi.InvalidateModelPricingCache();
        var updated = await cloudApi.GetModelPricingAsync("glm-5.3");
        Assert.Equal(2.5, updated.InputCreditsPer1k);
        Assert.Equal(7.5, updated.OutputCreditsPer1k);
        Assert.Equal(2, callCount);
    }

    [Fact]
    public async Task TemporarySession_AfterOpeningWorkspace_IsolatesWorkspaceSkillsAndRefreshesStaleTempBaseline()
    {
        var store = new DpapiTokenStore(Path.Combine(_tempDir, "dpapi_ws_iso"));
        await store.SaveSessionAsync(new AuthSessionDto("tok-iso", new AuthUserDto("u-3", "iso@test.local", "IsoUser", "personal", "org-1")));

        // Create a real workspace with a private workspace skill
        var wsDir = Path.Combine(_tempDir, "FZV5_Workspace");
        var wsSkillDir = Path.Combine(wsDir, ".workfunny", "skills", "fzv5-private-skill");
        Directory.CreateDirectory(wsSkillDir);
        File.WriteAllText(
            Path.Combine(wsSkillDir, "SKILL.md"),
            "---\nname: fzv5-private-skill\ndescription: FZV5 商业地产项目私有规范\n---\n# FZV5 Private Skill\nOnly for FZV5 workspace.");

        var db = new AppDatabase(Path.Combine(_tempDir, "ws_iso.db"));
        var capturedBodies = new List<string>();
        using var http = new HttpClient(new StubHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/models")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"id":"glm-5.3","displayName":"GLM-5.3","creditMultiplier":1,"minPlanCode":"free","accessible":true,"inputCreditsPer1k":2.5,"outputCreditsPer1k":7.5}]}""", Encoding.UTF8, "application/json")
                };
            }
            if (req.RequestUri.AbsolutePath == "/api/billing/summary")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":1000,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""", Encoding.UTF8, "application/json")
                };
            }
            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                capturedBodies.Add(await req.Content!.ReadAsStringAsync(ct));
                var sse = "data: {\"id\":\"c2\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"收到。\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":500,\"completion_tokens\":20}}\n\ndata: [DONE]\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var cloudApi = new CloudApiClient(http, store);
        using var chat = new SseChatService(
            cloudApi,
            db,
            mcp: new WorkFunny.Engine.Extensions.McpManager(Path.Combine(_tempDir, "mcp_iso.json")),
            appDataRoot: _tempDir);

        // Open FZV5 workspace first (sets active workspace + global _skills workspace root)
        await chat.OpenWorkspaceAsync(wsDir);

        // Create a temporary session and simulate a legacy pre-upgrade stale Zone B baseline
        var tempSession = chat.CreateSession(new ChatCreateSessionRequest("旧临时会话", Temporary: true));
        db.SaveSessionEpochBaseline(
            tempSession.Id,
            "ep_legacy_stale",
            "legacy_cache_key",
            "legacy_hash",
            "Old baseline without temporary env notice or office guidance");

        var acc = chat.StartSend(new ChatSendRequest(tempSession.Id, "glm-5.3", "帮我做一份通用工作汇报PPT", Temporary: true));
        await chat.GetActiveTurnTask(acc.SessionId)!;

        Assert.Single(capturedBodies);
        var body = capturedBodies[0];
        using var doc = JsonDocument.Parse(body);
        var systemPrompt = doc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString() ?? string.Empty;
        // Must NOT leak workspace-private skill from previously opened FZV5 workspace
        Assert.DoesNotContain("fzv5-private-skill", body);
        Assert.DoesNotContain("fzv5-private-skill", systemPrompt);
        Assert.DoesNotContain("FZV5 商业地产", systemPrompt);
        // Must auto-refresh stale legacy baseline to include temporary session & Office instructions
        Assert.Contains("临时会话环境说明", systemPrompt);
        Assert.Contains("office_write", systemPrompt);
    }

    [Fact]
    public async Task TemporarySession_OfficeWriteAbsolutePath_CreatesPptxAfterConfirmation()
    {
        var store = new DpapiTokenStore(Path.Combine(_tempDir, "dpapi_pptx"));
        await store.SaveSessionAsync(new AuthSessionDto("tok-pptx", new AuthUserDto("u-4", "pptx@test.local", "PptxUser", "personal", "org-1")));

        var targetPptx = Path.Combine(_tempDir, "WorkFunny输出", "临时汇报.pptx");
        var callTurn = 0;
        using var http = new HttpClient(new StubHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/models")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"id":"glm-5.3","displayName":"GLM-5.3","creditMultiplier":1,"minPlanCode":"free","accessible":true,"inputCreditsPer1k":2.5,"outputCreditsPer1k":7.5}]}""", Encoding.UTF8, "application/json")
                };
            }
            if (req.RequestUri.AbsolutePath == "/api/billing/summary")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":1000,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""", Encoding.UTF8, "application/json")
                };
            }
            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                _ = await req.Content!.ReadAsStringAsync(ct);
                var step = Interlocked.Increment(ref callTurn);
                if (step == 1)
                {
                    var argsJson = JsonSerializer.Serialize(new
                    {
                        path = targetPptx,
                        title = "季度工作汇报",
                        themeName = "corporate_blue",
                        slides = new object[]
                        {
                            new { layout = "cover", title = "季度工作汇报", subtitle = "2026 Q4" },
                            new { layout = "title_bullets", title = "核心进展", bullets = new[] { "完成原生 Office 套件集成", "验证临时会话隔离" } }
                        }
                    });
                    var chunk = new
                    {
                        id = "c_tool",
                        choices = new[]
                        {
                            new
                            {
                                index = 0,
                                delta = new
                                {
                                    tool_calls = new[]
                                    {
                                        new
                                        {
                                            index = 0,
                                            id = "call_office_1",
                                            type = "function",
                                            function = new { name = "office_write", arguments = argsJson }
                                        }
                                    }
                                },
                                finish_reason = "tool_calls"
                            }
                        },
                        usage = new { prompt_tokens = 1200, completion_tokens = 150 }
                    };
                    var sse = $"data: {JsonSerializer.Serialize(chunk)}\n\ndata: [DONE]\n\n";
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                    };
                }
                else
                {
                    var sse = "data: {\"id\":\"c_done\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"PPT 已生成完成。\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":1400,\"completion_tokens\":30}}\n\ndata: [DONE]\n\n";
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                    };
                }
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var db = new AppDatabase(Path.Combine(_tempDir, "pptx_temp.db"));
        var cloudApi = new CloudApiClient(http, store);
        using var chat = new SseChatService(
            cloudApi,
            db,
            mcp: new WorkFunny.Engine.Extensions.McpManager(Path.Combine(_tempDir, "mcp_pptx.json")),
            appDataRoot: _tempDir);

        var confirmCount = 0;
        chat.EventEmitted += ev =>
        {
            if (ev.Event == "tool.confirmRequest" && ev.Payload is ToolConfirmRequestEvent confirm)
            {
                Interlocked.Increment(ref confirmCount);
                chat.Guard.ResolveConfirmation(confirm.RequestId, approved: true);
            }
        };

        var session = chat.CreateSession(new ChatCreateSessionRequest("生成PPT", Temporary: true));
        var acc = chat.StartSend(new ChatSendRequest(session.Id, "glm-5.3", "生成季度工作汇报PPT", Temporary: true));
        await chat.GetActiveTurnTask(acc.SessionId)!;

        Assert.True(confirmCount >= 1, "Writing outside workspace in temporary session should request confirmation.");
        Assert.True(File.Exists(targetPptx), $"Expected generated PPTX at {targetPptx}");
        Assert.True(new FileInfo(targetPptx).Length > 1000, "Generated PPTX should be a valid non-empty archive.");
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }
}
