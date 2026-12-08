using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Automation;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Diagnostics;
using WorkFunny.Engine.Memory;
using WorkFunny.Engine.Office;
using WorkFunny.Engine.Rpc;
using WorkFunny.Engine.Storage;

namespace WorkFunny.Engine.Tests;

public sealed class M4FeaturesTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_m4_test_{Guid.NewGuid():N}");

    public M4FeaturesTests()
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
    public async Task MemoryService_AndRpc_CrudSearchAndSystemPromptInjection()
    {
        var db = new AppDatabase(Path.Combine(_tempDir, "m4_mem.db"));
        var store = new DpapiTokenStore(_tempDir);
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound)));
        var api = new CloudApiClient(http, store);
        using var chat = new SseChatService(api, db, mcp: new WorkFunny.Engine.Extensions.McpManager(Path.Combine(_tempDir, "mcp.json")), appDataRoot: _tempDir);
        var dispatcher = new RpcDispatcher(store, api, chat, logger: new LocalDiagnosticLogger(Path.Combine(_tempDir, "logs")));

        var saveResp = await dispatcher.DispatchAsync(new RpcRequest(
            "req",
            "m1",
            "memory.save",
            JsonSerializer.SerializeToElement(new MemorySaveRequest(null, MemoryCategories.Preference, "Always use camelCase for JSON."), RpcJsonOptions.Default)));
        Assert.True(saveResp.Ok);
        var saved = Assert.IsType<MemoryDto>(saveResp.Data);

        var searchResp = await dispatcher.DispatchAsync(new RpcRequest(
            "req",
            "m2",
            "memory.search",
            JsonSerializer.SerializeToElement(new MemorySearchRequest("camelCase"), RpcJsonOptions.Default)));
        Assert.True(searchResp.Ok);
        var hits = Assert.IsAssignableFrom<IReadOnlyList<MemoryDto>>(searchResp.Data);
        Assert.Single(hits);

        var promptSection = chat.Memory.BuildSystemPromptSection();
        Assert.Contains("[preference] Always use camelCase for JSON.", promptSection);

        var delResp = await dispatcher.DispatchAsync(new RpcRequest(
            "req",
            "m3",
            "memory.delete",
            JsonSerializer.SerializeToElement(new MemoryDeleteRequest(saved.Id), RpcJsonOptions.Default)));
        Assert.True(delResp.Ok);
        Assert.Empty(chat.Memory.List());
    }

    [Fact]
    public void KnowledgeService_Fts5IndexesMarkdownAndExcel_AndSearches()
    {
        var db = new AppDatabase(Path.Combine(_tempDir, "m4_kb.db"));
        var kbDir = Path.Combine(_tempDir, "docs");
        Directory.CreateDirectory(kbDir);

        File.WriteAllText(Path.Combine(kbDir, "architecture.md"), "# WorkFunny Desktop Next\nUses .NET 10, WebView2, and SQLite FTS5 for local search.");
        File.WriteAllText(Path.Combine(kbDir, ".gitignore"), "secret.txt\n");
        File.WriteAllText(Path.Combine(kbDir, "secret.txt"), "should not be indexed");
        new OfficeEngine().WriteExcel(
            Path.Combine(kbDir, "budget.xlsx"),
            [new ExcelSheetSpec("Q4", ["Department", "Budget"], [["Engineering", "50000"]])]);

        var kb = new KnowledgeService(db);
        var res = kb.IndexFolder(kbDir);
        Assert.Equal(2, res.IndexedCount);

        var docs = kb.List();
        Assert.Equal(2, docs.Count);

        var ftsHits = kb.Search("WebView2 SQLite");
        Assert.Single(ftsHits);
        Assert.Equal("architecture.md", ftsHits[0].Title);

        var excelHits = kb.Search("Engineering");
        Assert.Single(excelHits);
        Assert.Equal("budget.xlsx", excelHits[0].Title);

        Assert.True(kb.Delete(ftsHits[0].DocId));
        Assert.Empty(kb.Search("WebView2"));
    }

    [Fact]
    public async Task AutomationScheduler_SaveRunNowDueCheck_EmitsEventAndPersistsRuns()
    {
        var db = new AppDatabase(Path.Combine(_tempDir, "m4_auto.db"));
        var scheduler = new AutomationSchedulerService(db, (auto, _) => Task.FromResult($"Ran: {auto.Name}"));

        var events = new ConcurrentQueue<RpcEvent>();
        scheduler.EventEmitted += evt => events.Enqueue(evt);

        var saved = scheduler.Save(new AutomationSaveRequest(null, "Daily Digest", "Summarize today's commits", "every:15m"));
        Assert.True(saved.Enabled);
        Assert.NotNull(saved.NextRunAt);

        var run = await scheduler.RunNowAsync(saved.Id);
        Assert.Equal("completed", run.Status);
        Assert.Equal("Ran: Daily Digest", run.Output);

        var runs = scheduler.ListRuns(saved.Id);
        Assert.Single(runs);
        Assert.Contains(events, e => e.Event == "automation.runCompleted");

        var toggled = scheduler.Toggle(saved.Id, false);
        Assert.False(toggled.Enabled);
        Assert.Null(toggled.NextRunAt);

        Assert.Null(AutomationSchedulerService.ComputeNextRun("manual", DateTimeOffset.UtcNow));
        Assert.NotNull(AutomationSchedulerService.ComputeNextRun("daily:09:30", DateTimeOffset.UtcNow));
        Assert.True(scheduler.Delete(saved.Id));
    }
}
