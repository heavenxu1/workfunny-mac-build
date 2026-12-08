using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Diagnostics;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Office;
using WorkFunny.Engine.Rpc;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Tools;
using WorkFunny.Engine.Updates;

namespace WorkFunny.Engine.Tests;

public sealed class M6AFeaturesTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_m6a_test_{Guid.NewGuid():N}");

    public M6AFeaturesTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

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
    public async Task AppUpdateClient_ParsesLatestYml_ComparesSemVer_AndVerifiesSha512()
    {
        var payloadBytes = Encoding.UTF8.GetBytes("MZ-fake-setup-installer-binary-payload-v3.2.0");
        var expectedSha512Base64 = Convert.ToBase64String(SHA512.HashData(payloadBytes));

        var latestYaml = $"""
            version: 3.2.0
            files:
              - url: WorkFunny-Next-Setup-3.2.0.exe
                sha512: {expectedSha512Base64}
                size: {payloadBytes.Length}
            path: WorkFunny-Next-Setup-3.2.0.exe
            sha512: {expectedSha512Base64}
            releaseDate: '2026-12-01T15:00:00.000Z'
            """;

        Assert.True(AppUpdateClient.IsNewerSemVer("3.2.0", "3.1.0"));
        Assert.True(AppUpdateClient.IsNewerSemVer("3.2.0", "3.2.0-rc.1"));
        Assert.False(AppUpdateClient.IsNewerSemVer("3.1.0", "3.2.0"));
        Assert.False(AppUpdateClient.IsNewerSemVer("3.2.0", "3.2.0"));

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("latest.yml", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(latestYaml, Encoding.UTF8, "text/yaml")
                };
            }
            if (req.RequestUri.AbsolutePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(payloadBytes)
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var client = new AppUpdateClient(http);

        var manifest = await client.FetchLatestManifestAsync("https://work.funny.gs.cn/downloads/latest.yml");
        Assert.NotNull(manifest);
        Assert.Equal("3.2.0", manifest.Version);
        Assert.Equal("https://work.funny.gs.cn/downloads/WorkFunny-Next-Setup-3.2.0.exe", manifest.DownloadUrl);
        Assert.Equal(expectedSha512Base64, manifest.Sha512);

        var progressStages = new List<string>();
        var savedExe = await client.DownloadAndVerifyInstallerAsync(
            manifest,
            Path.Combine(_tempDir, "updates"),
            p => progressStages.Add(p.Stage));

        Assert.True(File.Exists(savedExe));
        Assert.Contains("downloading", progressStages);
        Assert.Contains("verifying", progressStages);
        Assert.Contains("ready", progressStages);

        var badManifest = manifest with { Sha512 = Convert.ToBase64String(SHA512.HashData(Encoding.UTF8.GetBytes("tampered"))) };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.DownloadAndVerifyInstallerAsync(badManifest, Path.Combine(_tempDir, "updates_bad")));
    }

    [Fact]
    public async Task AgentLoop_SendsIncludeUsage_PersistsStepUsageLogs_AndFetchesBillingTransactions()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-usage", new AuthUserDto("u1", "a@b.com", "Alice", "personal", "org1")));

        var wsDir = Path.Combine(_tempDir, "ws_usage");
        Directory.CreateDirectory(wsDir);
        File.WriteAllText(Path.Combine(wsDir, "hello.txt"), "hello usage tracking");

        var seenIncludeUsage = false;
        var stepNum = 0;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                if (body.Contains("\"include_usage\":true", StringComparison.Ordinal))
                {
                    seenIncludeUsage = true;
                }

                stepNum++;
                if (stepNum == 1)
                {
                    var sse1 = """
                        data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"c1","type":"function","function":{"name":"read_file","arguments":"{\"path\":\"hello.txt\"}"}}]},"finish_reason":"tool_calls"}]}

                        data: {"choices":[],"usage":{"prompt_tokens":300,"completion_tokens":45,"prompt_tokens_details":{"cached_tokens":100}}}

                        data: [DONE]

                        """;
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(sse1, Encoding.UTF8, "text/event-stream")
                    };
                }

                var sse2 = """
                    data: {"choices":[{"delta":{"content":"Done reading."},"finish_reason":"stop"}]}

                    data: {"choices":[],"usage":{"prompt_tokens":500,"completion_tokens":80,"cached_tokens":200}}

                    data: [DONE]

                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse2, Encoding.UTF8, "text/event-stream")
                };
            }

            if (req.RequestUri.AbsolutePath == "/api/billing/summary")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"planCode":"free","planName":"Free","creditsBalance":180,"checkedInToday":true,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""", Encoding.UTF8, "application/json")
                };
            }

            if (req.RequestUri.AbsolutePath == "/api/billing/transactions")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"items":[{"id":"tx1","amount":-2,"balanceAfter":180,"txType":"model_usage","modelId":"glm-5.3-high","promptTokens":800,"completionTokens":125,"createdAt":"2026-12-01T10:00:00Z"}],"total":1}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "usage.db"));
        using var chat = new SseChatService(api, db, mcp: new McpManager(Path.Combine(_tempDir, "usage-mcp.json")), appDataRoot: _tempDir);
        var dispatcher = new RpcDispatcher(store, api, chat, logger: new LocalDiagnosticLogger(Path.Combine(_tempDir, "logs")));
        var ws = chat.OpenWorkspace(wsDir);

        var events = new ConcurrentQueue<RpcEvent>();
        chat.EventEmitted += evt => events.Enqueue(evt);

        var accepted = chat.StartSend(new ChatSendRequest("s-usage", "glm-5.3-high", "Read hello.txt", WorkspaceId: ws.Id));
        var task = chat.GetActiveTurnTask(accepted.SessionId);
        if (task is not null) await task;

        Assert.True(seenIncludeUsage);

        var stepEvents = events.Where(e => e.Event == "chat.stepUsage").ToList();
        Assert.Equal(2, stepEvents.Count);

        var logs = chat.GetUsageLogs("s-usage");
        Assert.Equal(2, logs.Count);
        Assert.Equal(1, logs[0].StepIndex);
        Assert.Equal(300, logs[0].PromptTokens);
        Assert.Equal(100, logs[0].CachedTokens);
        Assert.Contains("read_file", logs[0].ToolNames);
        Assert.Equal(2, logs[1].StepIndex);
        Assert.Equal(500, logs[1].PromptTokens);
        Assert.Equal(200, logs[1].CachedTokens);

        var doneEvt = events.First(e => e.Event == "chat.done").Payload as ChatDoneEvent;
        Assert.NotNull(doneEvt);
        Assert.Equal(800, doneEvt.PromptTokens);
        Assert.Equal(125, doneEvt.CompletionTokens);
        Assert.Equal(300, doneEvt.CachedTokens);
        Assert.NotNull(doneEvt.UsageSummary);
        Assert.Equal(2, doneEvt.UsageSummary.StepCount);

        var txResp = await dispatcher.DispatchAsync(new RpcRequest("req", "tx1", "billing.transactions"));
        Assert.True(txResp.Ok);
        var txPage = Assert.IsType<BillingTransactionsPageDto>(txResp.Data);
        Assert.Equal(1, txPage.Total);
        Assert.Equal("model_usage", txPage.Items[0].TxType);
    }

    [Fact]
    public void CodeAstAnalyzer_ExtractsRoslynCSharp_AndMultiLanguageOutlines_AndFindsSymbols()
    {
        var wsDir = Path.Combine(_tempDir, "ast_ws");
        Directory.CreateDirectory(wsDir);

        File.WriteAllText(Path.Combine(wsDir, "OrderService.cs"), """
            namespace Demo.Orders;

            public interface IOrderRepository
            {
                void SaveOrder(string orderId);
            }

            public class OrderService
            {
                public string ServiceName { get; set; } = "Default";

                public OrderService(string name)
                {
                    ServiceName = name;
                }

                public bool ProcessOrder(string id)
                {
                    return !string.IsNullOrEmpty(id);
                }
            }
            """);

        File.WriteAllText(Path.Combine(wsDir, "Caller.cs"), """
            namespace Demo.App;
            using Demo.Orders;
            public class Runner
            {
                public void Run()
                {
                    var svc = new OrderService("A");
                    svc.ProcessOrder("100");
                }
            }
            """);

        File.WriteAllText(Path.Combine(wsDir, "utils.ts"), """
            export interface QueueOptions {
              concurrency: number;
            }

            export class TaskRunner {
              runTask(id: string): void {
                console.log(id);
              }
            }

            export function helperCalc(a: number, b: number): number {
              return a + b;
            }
            """);

        File.WriteAllText(Path.Combine(wsDir, "worker.py"), """
            class Worker:
                def execute(self, job_id):
                    return job_id

            def top_handler(name):
                return name
            """);

        File.WriteAllText(Path.Combine(wsDir, "main.go"), """
            package main

            type Server struct {
                Port int
            }

            func (s *Server) Start() {
            }

            func BuildConfig() string {
                return "ok"
            }
            """);

        var analyzer = new CodeAstAnalyzer();

        var csOutline = analyzer.GetOutline(wsDir, "OrderService.cs");
        Assert.Equal("csharp", csOutline.Language);
        Assert.Contains(csOutline.Symbols, s => s.Kind == "interface" && s.Name == "IOrderRepository");
        Assert.Contains(csOutline.Symbols, s => s.Kind == "class" && s.Name == "OrderService");
        Assert.Contains(csOutline.Symbols, s => s.Kind == "method" && s.Name == "ProcessOrder" && s.StartLine < s.EndLine);

        var matches = analyzer.FindSymbol(wsDir, "ProcessOrder");
        Assert.Contains(matches, m => m.IsDefinition && m.RelativePath == "OrderService.cs");
        Assert.Contains(matches, m => !m.IsDefinition && m.RelativePath == "Caller.cs");

        var tsOutline = analyzer.GetOutline(wsDir, "utils.ts");
        Assert.Contains(tsOutline.Symbols, s => s.Kind == "interface" && s.Name == "QueueOptions");
        Assert.Contains(tsOutline.Symbols, s => s.Kind == "class" && s.Name == "TaskRunner");
        Assert.Contains(tsOutline.Symbols, s => s.Kind == "function" && s.Name == "helperCalc");

        var pyOutline = analyzer.GetOutline(wsDir, "worker.py");
        Assert.Contains(pyOutline.Symbols, s => s.Kind == "class" && s.Name == "Worker");
        Assert.Contains(pyOutline.Symbols, s => s.Kind == "method" && s.Name == "execute");
        Assert.Contains(pyOutline.Symbols, s => s.Kind == "function" && s.Name == "top_handler");

        var goOutline = analyzer.GetOutline(wsDir, "main.go");
        Assert.Contains(goOutline.Symbols, s => s.Kind == "struct" && s.Name == "Server");
        Assert.Contains(goOutline.Symbols, s => s.Kind == "method" && s.Name == "Start");
        Assert.Contains(goOutline.Symbols, s => s.Kind == "function" && s.Name == "BuildConfig");
    }

    [Fact]
    public async Task FileSnapshots_AndRpcUndoSnapshot_RestoresTextAndBinaryExcel()
    {
        var wsDir = Path.Combine(_tempDir, "snap_ws");
        Directory.CreateDirectory(wsDir);
        var codeFile = Path.Combine(wsDir, "app.txt");
        File.WriteAllText(codeFile, "line1\nline2\n");

        var excelFile = Path.Combine(wsDir, "report.xlsx");
        var office = new OfficeEngine();
        office.WriteExcel(excelFile, [new ExcelSheetSpec("Data", ["Item", "Qty"], [["Bolt", "10"]])]);

        var db = new AppDatabase(Path.Combine(_tempDir, "snap.db"));
        var store = new DpapiTokenStore(_tempDir);
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound)));
        var api = new CloudApiClient(http, store);
        var fileTools = new WorkspaceFileTools(db);
        using var chat = new SseChatService(api, db, fileTools, mcp: new McpManager(Path.Combine(_tempDir, "snap-mcp.json")), appDataRoot: _tempDir);
        chat.OpenWorkspace(wsDir);
        var dispatcher = new RpcDispatcher(store, api, chat, logger: new LocalDiagnosticLogger(Path.Combine(_tempDir, "logs")));

        // 1. edit_file snapshot & undo
        var editRes = fileTools.EditFile(wsDir, "app.txt", "line2", "line2-edited");
        Assert.NotNull(editRes.SnapshotId);
        Assert.Contains("line2-edited", File.ReadAllText(codeFile));

        var undoEdit = await dispatcher.DispatchAsync(new RpcRequest(
            "req", "u1", "fs.undoSnapshot",
            JsonSerializer.SerializeToElement(new FsUndoSnapshotRequest(editRes.SnapshotId!), RpcJsonOptions.Default)));
        Assert.True(undoEdit.Ok);
        Assert.Equal("line1\nline2\n", File.ReadAllText(codeFile));

        // 2. write_file new file -> undo deletes file
        var newFile = Path.Combine(wsDir, "created.txt");
        var writeRes = fileTools.WriteFile(wsDir, "created.txt", "brand new content");
        Assert.NotNull(writeRes.SnapshotId);
        Assert.True(File.Exists(newFile));

        var undoCreate = await dispatcher.DispatchAsync(new RpcRequest(
            "req", "u2", "fs.undoSnapshot",
            JsonSerializer.SerializeToElement(new FsUndoSnapshotRequest(writeRes.SnapshotId!), RpcJsonOptions.Default)));
        Assert.True(undoCreate.Ok);
        Assert.False(File.Exists(newFile));

        // 3. office_update_excel snapshot & undo
        var xlSnap = fileTools.CaptureSnapshotBeforeModify(wsDir, excelFile, "office_update_excel");
        Assert.NotNull(xlSnap);
        office.UpdateExcel(excelFile, "Data", [new ExcelCellUpdate("B2", "999")], null);
        using (var wb = new XLWorkbook(excelFile))
        {
            Assert.Equal("999", wb.Worksheet("Data").Cell("B2").GetFormattedString());
        }

        var undoExcel = await dispatcher.DispatchAsync(new RpcRequest(
            "req", "u3", "fs.undoSnapshot",
            JsonSerializer.SerializeToElement(new FsUndoSnapshotRequest(xlSnap!), RpcJsonOptions.Default)));
        Assert.True(undoExcel.Ok);
        using (var wbRestored = new XLWorkbook(excelFile))
        {
            Assert.Equal("10", wbRestored.Worksheet("Data").Cell("B2").GetFormattedString());
        }
    }

    [Fact]
    public async Task ExpertSeedLibrary_HasOver100ExpertsAnd10Categories_AndChineseMcpCatalogSavesMcpJson()
    {
        var db = new AppDatabase(Path.Combine(_tempDir, "ext_m6a.db"));
        var store = new DpapiTokenStore(_tempDir);
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound)));
        var api = new CloudApiClient(http, store);
        var mcpPath = Path.Combine(_tempDir, "mcp.json");
        var mcp = new McpManager(mcpPath);
        var skills = new SkillLoader(Path.Combine(_tempDir, "skills"));
        using var chat = new SseChatService(api, db, mcp: mcp, skills: skills, appDataRoot: _tempDir);
        var dispatcher = new RpcDispatcher(store, api, chat, logger: new LocalDiagnosticLogger(Path.Combine(_tempDir, "logs")), elevationConfirm: new TestAllowElevationConfirmService());

        var allSeeds = chat.Experts.ListSeedExperts();
        var categories = chat.Experts.GetSeedCategories();
        Assert.True(allSeeds.Count >= 100, $"Expected >= 100 seed experts, got {allSeeds.Count}");
        Assert.True(categories.Count >= 10, $"Expected >= 10 industry categories, got {categories.Count}");

        var qcHits = chat.Experts.ListSeedExperts(query: "质检");
        Assert.NotEmpty(qcHits);

        var installSeedResp = await dispatcher.DispatchAsync(new RpcRequest(
            "req", "e1", "ext.installExpertSeed",
            JsonSerializer.SerializeToElement(new ExpertSeedInstallRequest(qcHits[0].Id, CloneForEdit: true), RpcJsonOptions.Default)));
        Assert.True(installSeedResp.Ok);
        var cloned = Assert.IsType<ExpertDto>(installSeedResp.Data);
        Assert.Contains("自定义副本", cloned.Name);

        var catalogResp = await dispatcher.DispatchAsync(new RpcRequest("req", "m1", "ext.getMarketplace"));
        Assert.True(catalogResp.Ok);
        var catalog = Assert.IsAssignableFrom<IReadOnlyList<MarketplaceItemDto>>(catalogResp.Data);
        Assert.Contains(catalog, i => i.Id == "mcp-tencent-docs" && i.ConfigSchema is { Count: > 0 });
        Assert.Contains(catalog, i => i.Id == "mcp-feishu-lark");
        Assert.Contains(catalog, i => i.Id == "mcp-dingtalk");
        Assert.Contains(catalog, i => i.Id == "mcp-wecom");
        Assert.Contains(catalog, i => i.Id == "mcp-amap-maps");
        Assert.Contains(catalog, i => i.Id == "mcp-playwright");
        Assert.Contains(catalog, i => i.Id == "mcp-postgres");

        var installMcpResp = await dispatcher.DispatchAsync(new RpcRequest(
            "req", "m2", "ext.installMarketplaceItem",
            JsonSerializer.SerializeToElement(new MarketplaceInstallRequest("mcp-amap-maps"), RpcJsonOptions.Default)));
        Assert.True(installMcpResp.Ok);
        Assert.True(File.Exists(mcpPath));
        Assert.Contains("amap-maps", File.ReadAllText(mcpPath));
    }

    private sealed class TestAllowElevationConfirmService : IRpcElevationConfirmService
    {
        public Task<bool> ConfirmAsync(RpcElevationRequest request, CancellationToken ct = default)
            => Task.FromResult(true);
    }
}
