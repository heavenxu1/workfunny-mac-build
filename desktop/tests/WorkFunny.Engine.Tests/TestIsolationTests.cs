using System.Net;
using System.Text;
using System.Text.Json;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Context;
using WorkFunny.Engine.Diagnostics;
using WorkFunny.Engine.Hooks;
using WorkFunny.Engine.Rpc;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Tests;

[CollectionDefinition("RealLocalAppDataExclusive", DisableParallelization = true)]
public sealed class RealLocalAppDataExclusiveCollection
{
}

[Collection("RealLocalAppDataExclusive")]
public sealed class TestIsolationTests : IDisposable
{
    private readonly string _tempDir;

    public TestIsolationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"WorkFunny_Iso_{Guid.NewGuid():N}");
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
            // Best-effort cleanup of SQLite WAL files.
        }
    }

    [Fact]
    public void SseChatService_WithAppDataRoot_IsolatesAllDefaultPathsAndTouchesZeroRealAppData()
    {
        var realAppDataWorkFunny = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WorkFunny");
        var realLocalAppDataWorkFunny = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WorkFunny");

        var beforeAppDataSnapshot = CaptureFileWriteTimes(realAppDataWorkFunny);
        var beforeLocalAppDataSnapshot = CaptureFileWriteTimes(realLocalAppDataWorkFunny);

        var appDataRoot = Path.Combine(_tempDir, "isolated-appdata");
        var store = new DpapiTokenStore(_tempDir);
        using var http = new HttpClient();
        var cloudApi = new CloudApiClient(http, store);

        using var chat = new SseChatService(cloudApi, appDataRoot: appDataRoot);

        Assert.Equal(Path.Combine(appDataRoot, "data", "workfunny.db"), chat.Database.DbPath);
        Assert.Equal(Path.Combine(appDataRoot, "mcp.json"), chat.Mcp.McpJsonPath);
        Assert.Equal(Path.Combine(appDataRoot, "skills"), chat.Skills.SkillsRoot);
        Assert.Equal(Path.Combine(appDataRoot, "models"), chat.Models.ModelsRoot);
        Assert.Equal(Path.GetFullPath(Path.Combine(appDataRoot, "plugins")), chat.Plugins.PluginsRoot);

        Assert.True(File.Exists(chat.Database.DbPath));

        var afterAppDataSnapshot = CaptureFileWriteTimes(realAppDataWorkFunny);
        var afterLocalAppDataSnapshot = CaptureFileWriteTimes(realLocalAppDataWorkFunny);

        Assert.Equal(beforeAppDataSnapshot, afterAppDataSnapshot);
        Assert.Equal(beforeLocalAppDataSnapshot, afterLocalAppDataSnapshot);
    }

    [Fact]
    public void SseChatService_WithExplicitDbAndAppDataRoot_PreservesExplicitDbWhileIsolatingRemainingDefaults()
    {
        var appDataRoot = Path.Combine(_tempDir, "isolated-appdata-2");
        var customDbPath = Path.Combine(_tempDir, "custom.db");
        var customDb = new AppDatabase(customDbPath);
        var store = new DpapiTokenStore(_tempDir);
        using var http = new HttpClient();
        var cloudApi = new CloudApiClient(http, store);

        using var chat = new SseChatService(cloudApi, db: customDb, appDataRoot: appDataRoot);

        Assert.Same(customDb, chat.Database);
        Assert.Equal(customDbPath, chat.Database.DbPath);
        Assert.Equal(Path.Combine(appDataRoot, "mcp.json"), chat.Mcp.McpJsonPath);
        Assert.Equal(Path.Combine(appDataRoot, "skills"), chat.Skills.SkillsRoot);
        Assert.Equal(Path.Combine(appDataRoot, "models"), chat.Models.ModelsRoot);
        Assert.Equal(Path.GetFullPath(Path.Combine(appDataRoot, "plugins")), chat.Plugins.PluginsRoot);
        Assert.False(File.Exists(Path.Combine(appDataRoot, "data", "workfunny.db")));
    }

    [Fact]
    public async Task AgentLoopSpill_And_RpcDispatcherAuditedAndErrorCalls_WithIsolatedInstances_TouchZeroRealAppData()
    {
        var realAppDataWorkFunny = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WorkFunny");
        var realLocalAppDataWorkFunny = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WorkFunny");

        var beforeAppDataSnapshot = CaptureFileWriteTimes(realAppDataWorkFunny);
        var beforeLocalAppDataSnapshot = CaptureFileWriteTimes(realLocalAppDataWorkFunny);

        var appDataRoot = Path.Combine(_tempDir, "isolated-appdata-loop");
        var spillRoot = Path.Combine(_tempDir, "isolated-spill");
        var logsRoot = Path.Combine(_tempDir, "isolated-logs");
        var userRulesDir = Path.Combine(_tempDir, "isolated-user-rules");
        var userPolicyPath = Path.Combine(_tempDir, "isolated-user-permissions.json");
        var wsDir = Path.Combine(_tempDir, "ws");
        Directory.CreateDirectory(wsDir);

        // Create a large workspace file (> SearchInlineCap 12,000 chars) to force tool output spill on rg_search,
        // plus an L0 .env secret file for the negative counter-example check.
        var largeContent = string.Join("\n", Enumerable.Range(1, 600).Select(i => $"line_{i:0000}: " + new string('X', 40)));
        await File.WriteAllTextAsync(Path.Combine(wsDir, "large.txt"), largeContent);
        await File.WriteAllTextAsync(Path.Combine(wsDir, ".env"), "SECRET_TOKEN=isolation_check");

        var store = new DpapiTokenStore(Path.Combine(_tempDir, "tokens"));
        await store.SaveSessionAsync(new AuthSessionDto("jwt-iso", new AuthUserDto("u-iso", "iso@test.local", "Iso", "personal", "org-iso")));

        var db = new AppDatabase(Path.Combine(_tempDir, "iso.db"));
        db.UpsertWorkspace(wsDir);

        var step = 0;
        using var http = new HttpClient(new StubHttpHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":500,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""", Encoding.UTF8, "application/json")
                };
            }

            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                _ = await req.Content!.ReadAsStringAsync(ct);
                step++;
                return step switch
                {
                    1 => SseToolCall("c_search_big", "rg_search", """{"pattern":"line_","path":"large.txt"}"""),
                    2 => SseToolCall("c_read_env", "read_file", """{"path":".env"}"""),
                    _ => SseText("Isolated loop completed.")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var cloudApi = new CloudApiClient(http, store);
        var spillManager = new ToolOutputSpillManager(spillRoot);
        var ruleLoader = new WorkspaceRuleLoader(userRulesDir);
        var hookEngine = AgentHookEngine.CreateWithBuiltIns(hookifyRuleEngine: new HookifyRuleEngine(userRulesDir));
        var permissionPolicy = new PermissionPolicyEngine(new PermissionPolicyEngineOptions
        {
            WorkspaceRoot = wsDir,
            UserGlobalPolicyPath = userPolicyPath
        });

        var loop = new AgentLoop(
            cloudApi,
            db,
            new WorkspaceFileTools(db),
            new RgSearchTool(),
            new CommandTool(),
            new PermissionGuard(),
            spillManager: spillManager,
            hookEngine: hookEngine,
            ruleLoader: ruleLoader,
            permissionPolicy: permissionPolicy);

        var session = db.EnsureSession("s-iso", "Iso Session", "gpt-5-mini", null, null, WorkModes.Standard);
        var toolResults = new List<ToolResultEvent>();
        var loopRes = await loop.ExecuteAsync(
            session.Id,
            "t-iso",
            "m-iso",
            "gpt-5-mini",
            [new ChatCompletionMessage("user", "Search large.txt and read .env")],
            wsDir,
            PermissionModes.AutoExecute,
            (ev, payload) =>
            {
                if (ev == "tool.result" && payload is ToolResultEvent tre)
                {
                    toolResults.Add(tre);
                }
            },
            CancellationToken.None,
            persistToDb: false);

        Assert.Contains("Isolated loop completed.", loopRes.FinalContent);
        Assert.True(Directory.Exists(spillRoot), $"Expected spill directory '{spillRoot}' to be created.");
        var spillFiles = Directory.EnumerateFiles(spillRoot, "*", SearchOption.AllDirectories).ToList();
        Assert.NotEmpty(spillFiles);
        Assert.Contains(toolResults, t => t.ToolName == "read_file" && t.Status == "denied");

        // Exercise RpcDispatcher with isolated LocalDiagnosticLogger: audited success, client log, logsInfo, and RPC error.
        using var chat = new SseChatService(cloudApi, db: db, spillManager: spillManager, hookEngine: hookEngine, permissionPolicy: permissionPolicy, appDataRoot: appDataRoot);
        var logger = new LocalDiagnosticLogger(logsRoot);
        var dispatcher = new RpcDispatcher(store, cloudApi, chat, http, logger: logger);

        var createResp = await dispatcher.DispatchAsync(
            new RpcRequest("req", "rpc-1", "chat.createSession", JsonSerializer.SerializeToElement(new ChatCreateSessionRequest("Audited Session"), RpcJsonOptions.Default)),
            RpcExecutionContext.Main("conn-iso"));
        Assert.True(createResp.Ok);

        var clientLogResp = await dispatcher.DispatchAsync(
            new RpcRequest("req", "rpc-2", "app.logClient", JsonSerializer.SerializeToElement(new ClientLogRequest("INFO", "isolation", "Client diagnostic entry"), RpcJsonOptions.Default)),
            RpcExecutionContext.Main("conn-iso"));
        Assert.True(clientLogResp.Ok);

        var unknownResp = await dispatcher.DispatchAsync(
            new RpcRequest("req", "rpc-3", "unknown.isolation.method"),
            RpcExecutionContext.Main("conn-iso"));
        Assert.False(unknownResp.Ok);
        Assert.Equal("METHOD_NOT_FOUND", unknownResp.Error?.Code);

        var logsInfoResp = await dispatcher.DispatchAsync(
            new RpcRequest("req", "rpc-4", "app.getLogsInfo"),
            RpcExecutionContext.Main("conn-iso"));
        Assert.True(logsInfoResp.Ok);
        var logsInfo = Assert.IsType<DiagnosticLogsInfoDto>(logsInfoResp.Data);
        Assert.Equal(Path.GetFullPath(logsRoot), logsInfo.LogsDirectory);
        Assert.True(logsInfo.FileCount >= 1);

        var afterAppDataSnapshot = CaptureFileWriteTimes(realAppDataWorkFunny);
        var afterLocalAppDataSnapshot = CaptureFileWriteTimes(realLocalAppDataWorkFunny);

        Assert.Equal(beforeAppDataSnapshot, afterAppDataSnapshot);
        Assert.Equal(beforeLocalAppDataSnapshot, afterLocalAppDataSnapshot);
    }

    private static HttpResponseMessage SseToolCall(string callId, string toolName, string argsJson)
    {
        var payload = JsonSerializer.Serialize(new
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
                                index = 0,
                                id = callId,
                                type = "function",
                                function = new { name = toolName, arguments = argsJson }
                            }
                        }
                    },
                    finish_reason = "tool_calls"
                }
            }
        });
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"data: {payload}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
        };
    }

    private static HttpResponseMessage SseText(string text)
    {
        var payload = JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    delta = new { content = text },
                    finish_reason = "stop"
                }
            }
        });
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"data: {payload}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
        };
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private static Dictionary<string, long> CaptureFileWriteTimes(string rootDir)
    {
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(rootDir))
        {
            return result;
        }

        foreach (var file in Directory.EnumerateFiles(rootDir, "*", SearchOption.AllDirectories))
        {
            result[file] = File.GetLastWriteTimeUtc(file).Ticks;
        }

        return result;
    }
}
