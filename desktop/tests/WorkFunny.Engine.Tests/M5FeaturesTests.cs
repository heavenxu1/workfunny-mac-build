using System.Collections.Concurrent;
using System.Net;
using System.Text;
using ClosedXML.Excel;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Office;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Tests;

public sealed class M5FeaturesTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_m5_test_{Guid.NewGuid():N}");

    public M5FeaturesTests()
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
    public async Task PlanMode_BlocksWriteTools_EmitsPlanUpdatedAndPlanReady()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-1", new AuthUserDto("u1", "a@b.com", "Bob", "personal", "org1")));

        var wsDir = Path.Combine(_tempDir, "ws_plan");
        Directory.CreateDirectory(wsDir);

        var turnCount = 0;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return JsonResp("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":180,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""");
            }

            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                turnCount++;
                if (turnCount == 1)
                {
                    var sse1 = """
                        data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"c1","type":"function","function":{"name":"update_plan","arguments":"{\"steps\":[{\"id\":\"1\",\"title\":\"Inspect code\",\"status\":\"done\"},{\"id\":\"2\",\"title\":\"Edit file\",\"status\":\"pending\"}]}"}},{"index":1,"id":"c2","type":"function","function":{"name":"write_file","arguments":"{\"path\":\"hack.txt\",\"content\":\"nope\"}"}}]},"finish_reason":"tool_calls"}]}

                        data: [DONE]

                        """;
                    return SseResp(sse1);
                }

                return SseResp("data: {\"choices\":[{\"delta\":{\"content\":\"Plan ready for approval.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "plan.db"));
        using var chat = new SseChatService(api, db, mcp: new McpManager(Path.Combine(_tempDir, "mcp.json")), skills: new SkillLoader(Path.Combine(_tempDir, "skills")), appDataRoot: _tempDir);
        var ws = chat.OpenWorkspace(wsDir);

        var events = new ConcurrentQueue<RpcEvent>();
        chat.EventEmitted += evt => events.Enqueue(evt);

        var accepted = chat.StartSend(new ChatSendRequest("s-plan", "glm-5.3-high", "Create a plan", WorkMode: WorkModes.Plan, WorkspaceId: ws.Id));
        var task = chat.GetActiveTurnTask(accepted.SessionId);
        if (task is not null)
        {
            await task;
        }

        Assert.False(File.Exists(Path.Combine(wsDir, "hack.txt")));
        Assert.Contains(events, e => e.Event == "chat.planUpdated");
        Assert.Contains(events, e => e.Event == "plan.ready");

        var traces = chat.GetTraces("s-plan");
        Assert.Contains(traces, t => t.ToolName == "write_file" && t.Status == "denied");
        Assert.Contains(traces, t => t.ToolName == "update_plan" && t.Status == "completed");
    }

    [Fact]
    public async Task ParallelReadOnlyTools_ExecuteInOneTurn()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-1", new AuthUserDto("u1", "a@b.com", "Bob", "personal", "org1")));

        var wsDir = Path.Combine(_tempDir, "ws_par");
        Directory.CreateDirectory(wsDir);
        File.WriteAllText(Path.Combine(wsDir, "a.txt"), "Alpha");
        File.WriteAllText(Path.Combine(wsDir, "b.txt"), "Beta");

        var turn = 0;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return JsonResp("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":180,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""");
            }
            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                turn++;
                if (turn == 1)
                {
                    return SseResp("""
                        data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"r1","type":"function","function":{"name":"read_file","arguments":"{\"path\":\"a.txt\"}"}},{"index":1,"id":"r2","type":"function","function":{"name":"read_file","arguments":"{\"path\":\"b.txt\"}"}}]},"finish_reason":"tool_calls"}]}

                        data: [DONE]

                        """);
                }
                return SseResp("data: {\"choices\":[{\"delta\":{\"content\":\"Alpha and Beta read.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "par.db"));
        using var chat = new SseChatService(api, db, mcp: new McpManager(Path.Combine(_tempDir, "mcp2.json")), skills: new SkillLoader(Path.Combine(_tempDir, "skills2")), appDataRoot: _tempDir);
        var ws = chat.OpenWorkspace(wsDir);

        var accepted = chat.StartSend(new ChatSendRequest("s-par", "glm-5.3-high", "Read both", WorkspaceId: ws.Id));
        var task = chat.GetActiveTurnTask(accepted.SessionId);
        if (task is not null)
        {
            await task;
        }

        var session = chat.GetSession("s-par");
        Assert.Contains(session.Messages, m => m.Role == "tool" && m.Content.Contains("Alpha"));
        Assert.Contains(session.Messages, m => m.Role == "tool" && m.Content.Contains("Beta"));
    }

    [Fact]
    public void ContextCompaction_CompactsEarlyMessagesWhenThresholdExceeded()
    {
        var conversation = new List<ChatCompletionMessage>
        {
            new("system", "Base system prompt")
        };
        for (var i = 0; i < 12; i++)
        {
            conversation.Add(new("user", $"Message {i}: " + new string('x', 400)));
        }

        var compacted = AgentLoop.CompactConversationIfNeeded(conversation, charThreshold: 2000);
        Assert.True(compacted);
        Assert.Equal("system", conversation[0].Role);
        Assert.Equal("user", conversation[1].Role);
        Assert.Contains("Earlier context compacted", conversation[1].Content?.ToString());
        Assert.Equal("assistant", conversation[2].Role);
        Assert.DoesNotContain(conversation.Skip(1), m => string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase));
        Assert.True(conversation.Count < 13);
    }

    [Theory]
    [InlineData("http://localhost:8080/api")]
    [InlineData("http://127.0.0.1/secret")]
    [InlineData("http://192.168.1.1/admin")]
    [InlineData("http://10.0.0.5/internal")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://[::1]/")]
    [InlineData("file:///C:/Windows/win.ini")]
    public async Task WebFetchTool_BlocksSsrfAndUnsafeSchemes(string blockedUrl)
    {
        var tool = new WebFetchTool();
        await Assert.ThrowsAnyAsync<Exception>(() => tool.FetchAsync(blockedUrl));
    }

    [Fact]
    public async Task WebFetchTool_ConvertsHtmlToMarkdown()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "<html><body><h1>Hello</h1><p>Visit <a href=\"https://example.com\">Docs</a>.</p><script>alert(1)</script></body></html>",
                    Encoding.UTF8,
                    "text/html")
            });

        using var http = new HttpClient(handler);
        var tool = new WebFetchTool(http);
        var res = await tool.FetchAsync("https://93.184.216.34/page");

        Assert.Contains("# Hello", res.Content);
        Assert.Contains("[Docs](https://example.com)", res.Content);
        Assert.DoesNotContain("alert(1)", res.Content);
    }

    [Fact]
    public void OfficeEngine_PptxWriteAndReadRoundtrip_AndExcelUpdatePreservesStyles()
    {
        var engine = new OfficeEngine();

        var pptxPath = Path.Combine(_tempDir, "deck.pptx");
        engine.WritePptx(pptxPath,
        [
            new PptxSlideSpec("Q4 Roadmap", ["Ship M5", "Verify Release"], [["Metric", "Target"], ["Cold Start", "< 1s"]])
        ]);
        var pptxMd = engine.ReadAsMarkdown(pptxPath);
        Assert.Contains("## Slide 1", pptxMd);
        Assert.Contains("Q4 Roadmap", pptxMd);
        Assert.Contains("Ship M5", pptxMd);
        Assert.Contains("| Cold Start | < 1s |", pptxMd);

        var fileTools = new WorkspaceFileTools();
        var preview = fileTools.ReadFile(_tempDir, "deck.pptx");
        Assert.Equal("office-markdown", preview.EncodingName);
        Assert.Contains("Q4 Roadmap", preview.Content);

        // Excel update preserving style, formula, and column width
        var xlsxPath = Path.Combine(_tempDir, "styled.xlsx");
        using (var wb = new XLWorkbook())
        {
            var ws = wb.Worksheets.Add("Budget");
            ws.Cell("A1").Value = "Item";
            ws.Cell("A1").Style.Font.Bold = true;
            ws.Cell("B1").Value = "Cost";
            ws.Cell("A2").Value = "Server";
            ws.Cell("B2").Value = 100;
            ws.Cell("A3").Value = "Total";
            ws.Cell("B3").FormulaA1 = "=SUM(B2:B2)";
            ws.Column(1).Width = 28;
            wb.SaveAs(xlsxPath);
        }

        var (updatedCells, appendedRows) = engine.UpdateExcel(
            xlsxPath,
            "Budget",
            [new ExcelCellUpdate("B2", "250")],
            [["Note", "Approved"]]);

        Assert.Equal(1, updatedCells);
        Assert.Equal(1, appendedRows);

        using (var wbAfter = new XLWorkbook(xlsxPath))
        {
            var wsAfter = wbAfter.Worksheet("Budget");
            Assert.True(wsAfter.Cell("A1").Style.Font.Bold);
            Assert.Equal(28, wsAfter.Column(1).Width);
            Assert.Equal("=SUM(B2:B2)", "=" + wsAfter.Cell("B3").FormulaA1);
            Assert.Equal(250, wsAfter.Cell("B2").GetDouble());
            Assert.Equal("Approved", wsAfter.Cell("B4").GetString());
        }
    }

    [Fact]
    public async Task StreamingThrottle_FlushesFinalContentToSqliteOnCompletion()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-1", new AuthUserDto("u1", "a@b.com", "Bob", "personal", "org1")));

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return JsonResp("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":180,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""");
            }
            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var sb = new StringBuilder();
                for (var i = 0; i < 15; i++)
                {
                    sb.AppendLine($"data: {{\"choices\":[{{\"delta\":{{\"content\":\"part{i} \"}}}}]}}");
                    sb.AppendLine();
                }
                sb.AppendLine("data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}");
                sb.AppendLine();
                sb.AppendLine("data: [DONE]");
                return SseResp(sb.ToString());
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "throttle.db"));
        using var chat = new SseChatService(api, db, mcp: new McpManager(Path.Combine(_tempDir, "mcp3.json")), skills: new SkillLoader(Path.Combine(_tempDir, "skills3")), appDataRoot: _tempDir);

        var accepted = chat.StartSend(new ChatSendRequest("s-thr", "glm-5.3-high", "Stream fast"));
        var task = chat.GetActiveTurnTask(accepted.SessionId);
        if (task is not null)
        {
            await task;
        }

        var session = chat.GetSession("s-thr");
        var assistant = session.Messages.Last(m => m.Role == "assistant");
        Assert.Contains("part0 ", assistant.Content);
        Assert.Contains("part14 ", assistant.Content);
    }

    [Fact]
    public async Task SessionExpert_MidSessionSwitchRollsEpoch_MountsSeedSkills_AndSupportsClearToDefault()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-1", new AuthUserDto("u1", "a@b.com", "Bob", "personal", "org1")));

        var capturedSystemPrompts = new List<string>();
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return JsonResp("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":180,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""");
            }
            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var bodyJson = await req.Content!.ReadAsStringAsync(ct);
                using var doc = System.Text.Json.JsonDocument.Parse(bodyJson);
                if (doc.RootElement.TryGetProperty("messages", out var msgs))
                {
                    foreach (var m in msgs.EnumerateArray())
                    {
                        if (m.TryGetProperty("role", out var r) && r.GetString() == "system" &&
                            m.TryGetProperty("content", out var c))
                        {
                            capturedSystemPrompts.Add(c.GetString() ?? string.Empty);
                            break;
                        }
                    }
                }
                return SseResp("data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "expert_epoch.db"));
        var skills = new SkillLoader(Path.Combine(_tempDir, "skills_expert"));
        using var chat = new SseChatService(api, db, mcp: new McpManager(Path.Combine(_tempDir, "mcp_exp.json")), skills: skills, appDataRoot: _tempDir);

        // 1. Turn 1 with uninstalled built-in Seed Expert: auto-installs recommended 'code-review' skill & injects expert prompt
        Assert.DoesNotContain(skills.ListSkills(), s => s.Name == "code-review");
        var t1 = chat.StartSend(new ChatSendRequest("s-exp", "glm-5.3-high", "Review architecture", ExpertId: "seed-dev-dotnet-architect"));
        if (chat.GetActiveTurnTask(t1.SessionId) is { } task1) await task1;

        Assert.Equal("seed-dev-dotnet-architect", db.GetSession("s-exp")!.ExpertId);
        Assert.Contains(skills.ListSkills(), s => s.Name == "code-review");
        var epoch1 = db.GetSessionEpochBaseline("s-exp")!;
        Assert.Contains("资深 .NET 10 架构师", capturedSystemPrompts[0]);
        Assert.Contains("load_skill(\"code-review\")", capturedSystemPrompts[0]);
        Assert.Contains("- code-review:", capturedSystemPrompts[0]);

        // 2. Counter-example: Turn 2 with unchanged expert preserves exact ActiveEpochId & PromptCacheKey
        var t2 = chat.StartSend(new ChatSendRequest("s-exp", "glm-5.3-high", "Follow-up question", ExpertId: "seed-dev-dotnet-architect"));
        if (chat.GetActiveTurnTask(t2.SessionId) is { } task2) await task2;

        var epoch2 = db.GetSessionEpochBaseline("s-exp")!;
        Assert.Equal(epoch1.ActiveEpochId, epoch2.ActiveEpochId);
        Assert.Equal(epoch1.PromptCacheKey, epoch2.PromptCacheKey);

        // Record a prior compaction summary to prove expert switch does NOT clobber compaction checkpoints
        db.SaveSessionEpochBaseline(
            "s-exp",
            epoch2.ActiveEpochId!,
            epoch2.PromptCacheKey!,
            epoch2.FrozenBaselineHash!,
            epoch2.FrozenBaselineText!,
            upToMessageId: t1.UserMessageId,
            triggerReason: "manual",
            mode: "checkpoint",
            summaryMarkdown: "## 早期架构讨论压缩摘要");

        // 3. Mid-session switch to Vue 3 expert rolls a brand-new Epoch & updates outbound system prompt while preserving compaction summary
        var t3 = chat.StartSend(new ChatSendRequest("s-exp", "glm-5.3-high", "Switch to frontend", ExpertId: "seed-dev-vue-ts"));
        if (chat.GetActiveTurnTask(t3.SessionId) is { } task3) await task3;

        Assert.Equal("seed-dev-vue-ts", db.GetSession("s-exp")!.ExpertId);
        var epoch3 = db.GetSessionEpochBaseline("s-exp")!;
        Assert.NotEqual(epoch2.ActiveEpochId, epoch3.ActiveEpochId);
        Assert.Contains("资深 Vue 3 + TypeScript 前端工程师", capturedSystemPrompts[2]);
        Assert.DoesNotContain("资深 .NET 10 架构师", capturedSystemPrompts[2]);
        Assert.Equal("## 早期架构讨论压缩摘要", db.GetLatestCompactionCheckpoint("s-exp")!.SummaryMarkdown);

        // 4. Mid-session clear via ExpertId: "" resets session to Default General Assistant & rolls Epoch cleanly
        var t4 = chat.StartSend(new ChatSendRequest("s-exp", "glm-5.3-high", "Back to general assistant", ExpertId: ""));
        if (chat.GetActiveTurnTask(t4.SessionId) is { } task4) await task4;

        Assert.Null(db.GetSession("s-exp")!.ExpertId);
        var epoch4 = db.GetSessionEpochBaseline("s-exp")!;
        Assert.NotEqual(epoch3.ActiveEpochId, epoch4.ActiveEpochId);
        Assert.DoesNotContain("资深 Vue 3 + TypeScript 前端工程师", capturedSystemPrompts[3]);
    }

    private static HttpResponseMessage SseResp(string sse)
        => new(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };

    private static HttpResponseMessage JsonResp(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
