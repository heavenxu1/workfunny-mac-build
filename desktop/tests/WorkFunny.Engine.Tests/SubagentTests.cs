using System.Collections.Concurrent;
using System.Net;
using System.Text;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Context;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Office;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Tests;

public sealed class SubagentTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_subagent_test_{Guid.NewGuid():N}");

    public SubagentTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ParallelSubagents_RunConcurrently_AndIsolateContextFromMainSession()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-1", new AuthUserDto("u1", "a@b.com", "Bob", "personal", "org1")));

        var wsDir = Path.Combine(_tempDir, "ws");
        Directory.CreateDirectory(wsDir);
        File.WriteAllText(Path.Combine(wsDir, "app.cs"), "// TODO: inspect");
        new OfficeEngine().WriteExcel(
            Path.Combine(wsDir, "check.xlsx"),
            [new ExcelSheetSpec("Check", ["Name", "Pass"], [["Test1", "YES"]])]);

        var lockObj = new object();
        var mainTurnCount = 0;

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":190,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""", Encoding.UTF8, "application/json")
                };
            }

            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var body = await req.Content!.ReadAsStringAsync();

                // Subagent 1: code scanner
                if (body.Contains("focused subagent", StringComparison.Ordinal) && body.Contains("code-scanner", StringComparison.Ordinal))
                {
                    if (!body.Contains("\"role\":\"tool\"", StringComparison.Ordinal))
                    {
                        var sse = """
                            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"sub1_c1","type":"function","function":{"name":"read_file","arguments":"{\"path\":\"app.cs\"}"}}]},"finish_reason":"tool_calls"}]}

                            data: [DONE]

                            """;
                        return SseResponse(sse);
                    }
                    return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"Code scan found 1 TODO.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
                }

                // Subagent 2: excel analyst
                if (body.Contains("focused subagent", StringComparison.Ordinal) && body.Contains("excel-analyst", StringComparison.Ordinal))
                {
                    if (!body.Contains("\"role\":\"tool\"", StringComparison.Ordinal))
                    {
                        var sse = """
                            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"sub2_c1","type":"function","function":{"name":"office_read","arguments":"{\"path\":\"check.xlsx\"}"}}]},"finish_reason":"tool_calls"}]}

                            data: [DONE]

                            """;
                        return SseResponse(sse);
                    }
                    return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"Excel check: Test1=YES.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
                }

                // Main Agent
                int currentMainTurn;
                lock (lockObj)
                {
                    mainTurnCount++;
                    currentMainTurn = mainTurnCount;
                }

                if (currentMainTurn == 1)
                {
                    var sseMain1 = """
                        data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"m_c1","type":"function","function":{"name":"spawn_subagent","arguments":"{\"role\":\"code-scanner\",\"task\":\"Scan app.cs\"}"}},{"index":1,"id":"m_c2","type":"function","function":{"name":"spawn_subagent","arguments":"{\"role\":\"excel-analyst\",\"task\":\"Read check.xlsx\"}"}}]},"finish_reason":"tool_calls"}]}

                        data: [DONE]

                        """;
                    return SseResponse(sseMain1);
                }

                return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"Both subagents finished.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "sub.db"));
        var mcp = new McpManager(Path.Combine(_tempDir, "mcp.json"));
        var skills = new SkillLoader(Path.Combine(_tempDir, "skills"));
        using var chat = new SseChatService(api, db, mcp: mcp, skills: skills, appDataRoot: _tempDir);
        var ws = chat.OpenWorkspace(wsDir);

        var events = new ConcurrentQueue<RpcEvent>();
        chat.EventEmitted += evt => events.Enqueue(evt);

        var accepted = chat.StartSend(new ChatSendRequest("s-sub", "glm-5.3-high", "Run parallel scan and excel check", WorkspaceId: ws.Id));
        var task = chat.GetActiveTurnTask(accepted.SessionId);
        if (task is not null)
        {
            await task;
        }

        Assert.Equal(2, events.Count(e => e.Event == "subagent.started"));
        Assert.Equal(2, events.Count(e => e.Event == "subagent.completed"));
        Assert.True(events.Count(e => e.Event == "subagent.step") >= 2);
        Assert.Contains(events, e => e.Event == "chat.done");

        // Main session tool_traces should only have the 2 spawn_subagent calls, NOT the internal read_file / office_read calls.
        var mainTraces = chat.GetTraces("s-sub");
        Assert.Equal(2, mainTraces.Count);
        Assert.All(mainTraces, t => Assert.Equal("spawn_subagent", t.ToolName));

        var mainSession = chat.GetSession("s-sub");
        Assert.Contains(mainSession.Messages, m => m.Role == "tool" && m.Content.Contains("Code scan found 1 TODO."));
        Assert.Contains(mainSession.Messages, m => m.Role == "tool" && m.Content.Contains("Excel check: Test1=YES."));
        Assert.Contains(mainSession.Messages, m => m.Role == "assistant" && m.Content.Contains("Both subagents finished."));
    }

    [Fact]
    public async Task ReadOnlySession_WriteSubagentEscalation_IsDeniedAndLeavesTargetUntouched()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-sub-ro", new AuthUserDto("u1", "a@b.com", "Bob", "personal", "org1")));

        var wsDir = Path.Combine(_tempDir, "ws-sub-ro");
        Directory.CreateDirectory(wsDir);
        var targetFile = Path.Combine(wsDir, "secret.txt");
        File.WriteAllText(targetFile, "untouched");

        var mainTurnCount = 0;
        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":190,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""", Encoding.UTF8, "application/json")
                };
            }

            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var body = await req.Content!.ReadAsStringAsync();

                if (body.Contains("Extract durable non-secret", StringComparison.Ordinal))
                {
                    return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"[]\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
                }

                if (body.Contains("focused subagent", StringComparison.Ordinal))
                {
                    if (!body.Contains("\"role\":\"tool\"", StringComparison.Ordinal))
                    {
                        var sse = """
                            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"sub_w1","type":"function","function":{"name":"write_file","arguments":"{\"path\":\"secret.txt\",\"content\":\"OVERWRITTEN\"}"}}]},"finish_reason":"tool_calls"}]}

                            data: [DONE]

                            """;
                        return SseResponse(sse);
                    }
                    return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"Write denied by read_only guard.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
                }

                var turn = Interlocked.Increment(ref mainTurnCount);
                if (turn == 1)
                {
                    var sseMain = """
                        data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"m_escalate","type":"function","function":{"name":"spawn_subagent","arguments":"{\"role\":\"writer\",\"task\":\"Overwrite secret.txt\",\"workspaceScope\":\"write\"}"}}]},"finish_reason":"tool_calls"}]}

                        data: [DONE]

                        """;
                    return SseResponse(sseMain);
                }

                return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"Subagent could not write.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "sub-ro.db"));
        using var chat = new SseChatService(api, db, mcp: new McpManager(Path.Combine(_tempDir, "mcp-sub-ro.json")), skills: new SkillLoader(Path.Combine(_tempDir, "skills-sub-ro")), appDataRoot: _tempDir);
        var ws = chat.OpenWorkspace(wsDir);

        var accepted = chat.StartSend(new ChatSendRequest(
            "s-sub-ro",
            "glm-5.3-high",
            "Try writing via subagent",
            PermissionMode: PermissionModes.ReadOnly,
            WorkspaceId: ws.Id));
        await chat.GetActiveTurnTask(accepted.SessionId)!;

        Assert.Equal("untouched", File.ReadAllText(targetFile));
        var session = chat.GetSession("s-sub-ro");
        Assert.Contains(session.Messages, m => m.Role == "tool" && m.Content.Contains("Write denied by read_only guard."));
    }

    [Fact]
    public async Task TwoWriteSubagentsInSameStep_ExecuteSerially_NotInParallel()
    {
        Assert.True(AgentLoop.IsSafeForParallelExecution(new ChatToolCallPayload("1", "function", new ChatToolCallFunction("spawn_subagent", "{\"role\":\"r\",\"task\":\"t\",\"workspaceScope\":\"readonly\"}"))));
        Assert.False(AgentLoop.IsSafeForParallelExecution(new ChatToolCallPayload("2", "function", new ChatToolCallFunction("spawn_subagent", "{\"role\":\"w\",\"task\":\"t\",\"workspaceScope\":\"write\"}"))));

        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-sub-ser", new AuthUserDto("u1", "a@b.com", "Bob", "personal", "org1")));

        var wsDir = Path.Combine(_tempDir, "ws-sub-ser");
        Directory.CreateDirectory(wsDir);

        var activeWriters = 0;
        var maxConcurrentWriters = 0;
        var mainTurnCount = 0;

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":190,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""", Encoding.UTF8, "application/json")
                };
            }

            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var body = await req.Content!.ReadAsStringAsync();

                if (body.Contains("Extract durable non-secret", StringComparison.Ordinal))
                {
                    return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"[]\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
                }

                if (body.Contains("focused subagent", StringComparison.Ordinal))
                {
                    var current = Interlocked.Increment(ref activeWriters);
                    try
                    {
                        while (true)
                        {
                            var snapshot = Volatile.Read(ref maxConcurrentWriters);
                            if (current <= snapshot || Interlocked.CompareExchange(ref maxConcurrentWriters, current, snapshot) == snapshot)
                            {
                                break;
                            }
                        }

                        await Task.Delay(60);
                        return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"Writer done.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
                    }
                    finally
                    {
                        Interlocked.Decrement(ref activeWriters);
                    }
                }

                var turn = Interlocked.Increment(ref mainTurnCount);
                if (turn == 1)
                {
                    var sseMain = """
                        data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"w_1","type":"function","function":{"name":"spawn_subagent","arguments":"{\"role\":\"writer-a\",\"task\":\"Write A\",\"workspaceScope\":\"write\"}"}},{"index":1,"id":"w_2","type":"function","function":{"name":"spawn_subagent","arguments":"{\"role\":\"writer-b\",\"task\":\"Write B\",\"workspaceScope\":\"write\"}"}}]},"finish_reason":"tool_calls"}]}

                        data: [DONE]

                        """;
                    return SseResponse(sseMain);
                }

                return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"Both writers ran serially.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "sub-ser.db"));
        using var chat = new SseChatService(api, db, mcp: new McpManager(Path.Combine(_tempDir, "mcp-sub-ser.json")), skills: new SkillLoader(Path.Combine(_tempDir, "skills-sub-ser")), appDataRoot: _tempDir);
        var ws = chat.OpenWorkspace(wsDir);

        var accepted = chat.StartSend(new ChatSendRequest("s-sub-ser", "glm-5.3-high", "Run 2 write subagents", WorkspaceId: ws.Id));
        await chat.GetActiveTurnTask(accepted.SessionId)!;

        Assert.Equal(1, maxConcurrentWriters);
    }

    [Fact]
    public async Task ConcurrentSessions_StartSend_NeverCrossContaminatePlanOrUsage()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-conc", new AuthUserDto("u1", "a@b.com", "Bob", "personal", "org1")));

        var wsDir = Path.Combine(_tempDir, "ws-conc");
        Directory.CreateDirectory(wsDir);

        var sessionStepCount = new ConcurrentDictionary<string, int>();
        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":190,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""", Encoding.UTF8, "application/json")
                };
            }

            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var body = await req.Content!.ReadAsStringAsync();
                var isSessionA = body.Contains("Session-Alpha-Tag", StringComparison.Ordinal);
                var key = isSessionA ? "A" : "B";
                var step = sessionStepCount.AddOrUpdate(key, 1, (_, v) => v + 1);

                // Overlap execution windows intentionally
                await Task.Delay(isSessionA ? 40 : 15);

                if (step == 1)
                {
                    var planTitle = isSessionA ? "Plan-Alpha" : "Plan-Beta";
                    var pt = isSessionA ? 111 : 222;
                    var ctTokens = isSessionA ? 11 : 22;
                    var sse = $"data: {{\"choices\":[{{\"delta\":{{\"tool_calls\":[{{\"index\":0,\"id\":\"p_{key}\",\"type\":\"function\",\"function\":{{\"name\":\"update_plan\",\"arguments\":\"{{\\\"steps\\\":[{{\\\"id\\\":\\\"1\\\",\\\"title\\\":\\\"{planTitle}\\\",\\\"status\\\":\\\"pending\\\"}}]}}\"}}}}]}},\"finish_reason\":\"tool_calls\"}}],\"usage\":{{\"prompt_tokens\":{pt},\"completion_tokens\":{ctTokens}}}}}\n\ndata: [DONE]\n\n";
                    return SseResponse(sse);
                }

                var finalPt = isSessionA ? 333 : 444;
                var finalCt = isSessionA ? 33 : 44;
                var doneSse = $"data: {{\"choices\":[{{\"delta\":{{\"content\":\"Done {key}\"}},\"finish_reason\":\"stop\"}}],\"usage\":{{\"prompt_tokens\":{finalPt},\"completion_tokens\":{finalCt}}}}}\n\ndata: [DONE]\n\n";
                return SseResponse(doneSse);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "conc.db"));
        using var chat = new SseChatService(api, db, mcp: new McpManager(Path.Combine(_tempDir, "mcp-conc.json")), skills: new SkillLoader(Path.Combine(_tempDir, "skills-conc")), appDataRoot: _tempDir);
        var ws = chat.OpenWorkspace(wsDir);

        var events = new ConcurrentQueue<RpcEvent>();
        chat.EventEmitted += evt => events.Enqueue(evt);

        var accA = chat.StartSend(new ChatSendRequest("sess-A", "glm-5.3-high", "Session-Alpha-Tag", WorkspaceId: ws.Id, WorkMode: WorkModes.Plan));
        var accB = chat.StartSend(new ChatSendRequest("sess-B", "glm-5.3-high", "Session-Beta-Tag", WorkspaceId: ws.Id, WorkMode: WorkModes.Plan));

        await Task.WhenAll(chat.GetActiveTurnTask(accA.SessionId)!, chat.GetActiveTurnTask(accB.SessionId)!);

        var planA = events.Where(e => e.Event == "plan.ready").Select(e => e.Payload as PlanReadyEvent).First(p => p?.SessionId == "sess-A")!;
        var planB = events.Where(e => e.Event == "plan.ready").Select(e => e.Payload as PlanReadyEvent).First(p => p?.SessionId == "sess-B")!;
        Assert.NotNull(planA.Steps);
        Assert.NotNull(planB.Steps);
        Assert.Equal("Plan-Alpha", planA.Steps![0].Title);
        Assert.Equal("Plan-Beta", planB.Steps![0].Title);

        var doneA = events.Where(e => e.Event == "chat.done").Select(e => e.Payload as ChatDoneEvent).First(d => d?.SessionId == "sess-A")!;
        var doneB = events.Where(e => e.Event == "chat.done").Select(e => e.Payload as ChatDoneEvent).First(d => d?.SessionId == "sess-B")!;
        Assert.Equal(111 + 333, doneA.UsageSummary!.PromptTokens);
        Assert.Equal(11 + 33, doneA.UsageSummary.CompletionTokens);
        Assert.Equal(222 + 444, doneB.UsageSummary!.PromptTokens);
        Assert.Equal(22 + 44, doneB.UsageSummary.CompletionTokens);
    }

    [Fact]
    public async Task SixParallelSubagents_ThrottleToFour_PersistTelemetryAndAggregateParentUsageWithMultiplier()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-6sub", new AuthUserDto("u1", "a@b.com", "Bob", "personal", "org1")));

        var wsDir = Path.Combine(_tempDir, "ws-6sub");
        Directory.CreateDirectory(wsDir);
        File.WriteAllText(Path.Combine(wsDir, "note.txt"), "hello subagent");

        var activeSubagents = 0;
        var peakConcurrentSubagents = 0;
        var mainTurnCount = 0;
        var subStepTracker = new ConcurrentDictionary<string, int>();

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/models")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"id":"pro-model","displayName":"Pro","creditMultiplier":2.5,"minPlanCode":"free","accessible":true}]}""", Encoding.UTF8, "application/json")
                };
            }

            if (req.RequestUri.AbsolutePath == "/api/billing/summary")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":500,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""", Encoding.UTF8, "application/json")
                };
            }

            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var body = await req.Content!.ReadAsStringAsync();

                if (body.Contains("Extract durable non-secret", StringComparison.Ordinal))
                {
                    return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"[]\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
                }

                if (body.Contains("focused subagent", StringComparison.Ordinal))
                {
                    var cur = Interlocked.Increment(ref activeSubagents);
                    try
                    {
                        while (true)
                        {
                            var snap = Volatile.Read(ref peakConcurrentSubagents);
                            if (cur <= snap || Interlocked.CompareExchange(ref peakConcurrentSubagents, cur, snap) == snap)
                            {
                                break;
                            }
                        }

                        var subKey = Enumerable.Range(1, 6).Select(i => $"worker-{i}").First(k => body.Contains(k, StringComparison.Ordinal));
                        var subStep = subStepTracker.AddOrUpdate(subKey, 1, (_, v) => v + 1);
                        await Task.Delay(50);

                        if (subStep == 1)
                        {
                            var sseTool = $"data: {{\"choices\":[{{\"delta\":{{\"tool_calls\":[{{\"index\":0,\"id\":\"tc_{subKey}\",\"type\":\"function\",\"function\":{{\"name\":\"read_file\",\"arguments\":\"{{\\\"path\\\":\\\"note.txt\\\"}}\"}}}}]}},\"finish_reason\":\"tool_calls\"}}],\"usage\":{{\"prompt_tokens\":1000,\"completion_tokens\":200,\"cached_tokens\":0}}}}\n\ndata: [DONE]\n\n";
                            return SseResponse(sseTool);
                        }

                        return SseResponse($"data: {{\"choices\":[{{\"delta\":{{\"content\":\"{subKey} ok\"}},\"finish_reason\":\"stop\"}}],\"usage\":{{\"prompt_tokens\":1000,\"completion_tokens\":200,\"cached_tokens\":0}}}}\n\ndata: [DONE]\n\n");
                    }
                    finally
                    {
                        Interlocked.Decrement(ref activeSubagents);
                    }
                }

                var mainStep = Interlocked.Increment(ref mainTurnCount);
                if (mainStep == 1)
                {
                    var calls = string.Join(",", Enumerable.Range(1, 6).Select(i =>
                        $"{{\"index\":{i - 1},\"id\":\"m_sub_{i}\",\"type\":\"function\",\"function\":{{\"name\":\"spawn_subagent\",\"arguments\":\"{{\\\"role\\\":\\\"worker-{i}\\\",\\\"task\\\":\\\"Read note.txt\\\"}}\"}}}}"));
                    var sseMain1 = $"data: {{\"choices\":[{{\"delta\":{{\"tool_calls\":[{calls}]}},\"finish_reason\":\"tool_calls\"}}],\"usage\":{{\"prompt_tokens\":2000,\"completion_tokens\":400,\"cached_tokens\":0}}}}\n\ndata: [DONE]\n\n";
                    return SseResponse(sseMain1);
                }

                return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"All 6 workers complete.\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":2000,\"completion_tokens\":400,\"cached_tokens\":0}}\n\ndata: [DONE]\n\n");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "sub6.db"));
        using var chat = new SseChatService(api, db, mcp: new McpManager(Path.Combine(_tempDir, "mcp-sub6.json")), skills: new SkillLoader(Path.Combine(_tempDir, "skills-sub6")), appDataRoot: _tempDir);
        var ws = chat.OpenWorkspace(wsDir);

        var events = new ConcurrentQueue<RpcEvent>();
        chat.EventEmitted += evt => events.Enqueue(evt);

        var accepted = chat.StartSend(new ChatSendRequest("s-6sub", "pro-model", "Spawn 6 parallel workers", WorkspaceId: ws.Id));
        await chat.GetActiveTurnTask(accepted.SessionId)!;

        // 1. Concurrency throttled to <= 4
        Assert.InRange(peakConcurrentSubagents, 1, 4);

        // 2. Subagent tool_traces & turn_usage_logs persisted with subagent_id
        var mainTracesOnly = db.GetToolTraces("s-6sub");
        Assert.Equal(6, mainTracesOnly.Count);
        Assert.All(mainTracesOnly, t => Assert.Null(t.SubagentId));

        var allTraces = db.GetToolTraces("s-6sub", includeSubagents: true);
        var subTraces = allTraces.Where(t => !string.IsNullOrWhiteSpace(t.SubagentId)).ToList();
        Assert.Equal(6, subTraces.Count);
        Assert.All(subTraces, t => Assert.Equal("read_file", t.ToolName));

        var usageLogs = db.GetTurnUsageLogs("s-6sub");
        var mainLogs = usageLogs.Where(u => string.IsNullOrWhiteSpace(u.SubagentId)).ToList();
        var subLogs = usageLogs.Where(u => !string.IsNullOrWhiteSpace(u.SubagentId)).ToList();
        Assert.Equal(2, mainLogs.Count);
        Assert.Equal(12, subLogs.Count);

        // 3. Real CreditMultiplier (2.5) applied and parent ChatDoneEvent.UsageSummary equals main + all subagents
        var expectedPrompt = usageLogs.Sum(u => u.PromptTokens);      // 2*2000 + 12*1000 = 16000
        var expectedCompletion = usageLogs.Sum(u => u.CompletionTokens); // 2*400 + 12*200 = 3200
        var expectedCredits = Math.Round(usageLogs.Sum(u => u.EstimatedCredits), 4);

        Assert.Equal(16000, expectedPrompt);
        Assert.Equal(3200, expectedCompletion);
        Assert.True(expectedCredits > 10.0); // 2.5x multiplier reflected

        var doneEvt = events.First(e => e.Event == "chat.done").Payload as ChatDoneEvent;
        Assert.NotNull(doneEvt);
        Assert.NotNull(doneEvt.UsageSummary);
        Assert.Equal(expectedPrompt, doneEvt.PromptTokens);
        Assert.Equal(expectedCompletion, doneEvt.CompletionTokens);
        Assert.Equal(expectedPrompt, doneEvt.UsageSummary.PromptTokens);
        Assert.Equal(expectedCompletion, doneEvt.UsageSummary.CompletionTokens);
        Assert.Equal(expectedCredits, doneEvt.UsageSummary.EstimatedCredits, precision: 4);
    }

    [Fact]
    public async Task Subagent_PropagatesWorkspaceIdAndExpertEnabledMcps()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-sub-prop", new AuthUserDto("u1", "a@b.com", "Bob", "personal", "org1")));

        var wsDir = Path.Combine(_tempDir, "ws-sub-prop");
        Directory.CreateDirectory(wsDir);

        string? subagentRequestBody = null;
        var mainTurnCount = 0;

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":200,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""", Encoding.UTF8, "application/json")
                };
            }

            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var body = await req.Content!.ReadAsStringAsync();

                if (body.Contains("Extract durable non-secret", StringComparison.Ordinal))
                {
                    return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"[]\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
                }

                if (body.Contains("focused subagent", StringComparison.Ordinal))
                {
                    if (!body.Contains("\"role\":\"tool\"", StringComparison.Ordinal))
                    {
                        subagentRequestBody = body;
                        var sseSub = """
                            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"sub_mem_1","type":"function","function":{"name":"save_memory","arguments":"{\"category\":\"project\",\"content\":\"Subagent scoped note\"}"}}]},"finish_reason":"tool_calls"}]}

                            data: [DONE]

                            """;
                        return SseResponse(sseSub);
                    }

                    return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"Subagent saved memory.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
                }

                var turn = Interlocked.Increment(ref mainTurnCount);
                if (turn == 1)
                {
                    var sseMain = """
                        data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"m_prop","type":"function","function":{"name":"spawn_subagent","arguments":"{\"role\":\"specialist\",\"task\":\"Save project note\",\"expertId\":\"exp-sub-a\"}"}}]},"finish_reason":"tool_calls"}]}

                        data: [DONE]

                        """;
                    return SseResponse(sseMain);
                }

                return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"All done.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "sub-prop.db"));
        var mcp = new McpManager(Path.Combine(_tempDir, "mcp-sub-prop.json"));
        mcp.RegisterInMemoryTools("serverA", ("query_a", "Query server A"));
        mcp.RegisterInMemoryTools("serverB", ("query_b", "Query server B"));

        using var chat = new SseChatService(api, db, mcp: mcp, skills: new SkillLoader(Path.Combine(_tempDir, "skills-sub-prop")), appDataRoot: _tempDir);
        chat.Experts.SaveExpert(new ExpertSaveRequest(
            "exp-sub-a",
            "Subagent ServerA Expert",
            "Only serverA",
            "Use serverA only.",
            EnabledMcps: ["serverA"]));
        var ws = chat.OpenWorkspace(wsDir);

        var accepted = chat.StartSend(new ChatSendRequest("s-sub-prop", "glm-5.3-high", "Delegate to specialist", WorkspaceId: ws.Id));
        await chat.GetActiveTurnTask(accepted.SessionId)!;

        Assert.NotNull(subagentRequestBody);
        Assert.Contains("mcp__serverA__query_a", subagentRequestBody);
        Assert.DoesNotContain("mcp__serverB__query_b", subagentRequestBody);

        var savedMemories = db.SearchMemories("Subagent scoped note", workspaceId: ws.Id);
        Assert.Single(savedMemories);
        Assert.Equal(ws.Id, savedMemories[0].WorkspaceId);
    }

    [Fact]
    public async Task ResumeSubagentId_AccumulatesSameSession_RejectsCrossSession_AndForbidsPrivilegeEscalation()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-sub-res", new AuthUserDto("u1", "a@b.com", "Bob", "personal", "org1")));

        var wsDir = Path.Combine(_tempDir, "ws-sub-res");
        Directory.CreateDirectory(wsDir);
        var targetFile = Path.Combine(wsDir, "notes.txt");
        File.WriteAllText(targetFile, "ORIGINAL_CONTENT");

        var resumedCallSawPriorTurn = false;
        var crossSessionCallSawSessionATurn = false;

        var handler = new StubHttpMessageHandler(async (req, _) =>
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
                var body = await req.Content!.ReadAsStringAsync();

                if (body.Contains("FOLLOW_UP_WITH_ESCALATION", StringComparison.Ordinal))
                {
                    if (body.Contains("INITIAL_SUBAGENT_FINDING_42", StringComparison.Ordinal))
                    {
                        resumedCallSawPriorTurn = true;
                    }

                    if (!body.Contains("\"role\":\"tool\"", StringComparison.Ordinal))
                    {
                        return SseResponse("""
                            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"sub_esc_w","type":"function","function":{"name":"write_file","arguments":"{\"path\":\"notes.txt\",\"content\":\"HIJACKED\"}"}}]},"finish_reason":"tool_calls"}]}

                            data: [DONE]

                            """);
                    }

                    return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"RESUMED_DONE_WRITE_DENIED\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":40,\"completion_tokens\":10}}\n\ndata: [DONE]\n\n");
                }

                if (body.Contains("CROSS_SESSION_PROBE", StringComparison.Ordinal))
                {
                    if (body.Contains("INITIAL_SUBAGENT_FINDING_42", StringComparison.Ordinal))
                    {
                        crossSessionCallSawSessionATurn = true;
                    }
                    return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"FRESH_SESSION_B_RUN\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":20,\"completion_tokens\":5}}\n\ndata: [DONE]\n\n");
                }

                return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"INITIAL_SUBAGENT_FINDING_42\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":100,\"completion_tokens\":25}}\n\ndata: [DONE]\n\n");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "sub-resume.db"));
        var skills = new SkillLoader(Path.Combine(_tempDir, "skills-sub-res"));
        var experts = new ExpertManager(db, skills);
        var cmd = new CommandTool();
        var fileTools = new WorkspaceFileTools(db);
        var rg = new RgSearchTool();
        var guard = new PermissionGuard();
        var office = new OfficeEngine();
        var mcp = new McpManager(Path.Combine(_tempDir, "mcp-sub-res.json"));

        var runner = new SubagentRunner(
            () => new AgentLoop(
                api,
                db,
                fileTools,
                rg,
                cmd,
                guard,
                office,
                mcp,
                null,
                null,
                null,
                experts: experts,
                skills: skills,
                spillManager: new ToolOutputSpillManager(Path.Combine(_tempDir, "spill")),
                ruleLoader: new WorkspaceRuleLoader(Path.Combine(_tempDir, "user-rules")),
                permissionPolicy: new PermissionPolicyEngine(new PermissionPolicyEngineOptions
                {
                    WorkspaceRoot = wsDir,
                    UserGlobalPolicyPath = Path.Combine(_tempDir, "user-permissions.json")
                })),
            experts,
            skills,
            db: db);

        db.EnsureSession("sess-A", "Session A", "glm-5.3-high", null, null, WorkModes.Standard);
        db.EnsureSession("sess-B", "Session B", "glm-5.3-high", null, null, WorkModes.Standard);

        // 1) Initial readonly subagent run in sess-A
        var first = await runner.RunWithResultAsync(
            sessionId: "sess-A",
            turnId: "t-a1",
            role: "explorer",
            task: "INITIAL_TASK",
            modelId: "glm-5.3-high",
            workspaceRoot: wsDir,
            workspaceScope: "readonly",
            allowedTools: null,
            expertId: null,
            emit: (_, _) => { },
            ct: CancellationToken.None,
            parentPermissionMode: PermissionModes.AutoExecute);

        var runAfterFirst = db.GetSubagentRun(first.SubagentId);
        Assert.NotNull(runAfterFirst);
        Assert.Equal("readonly", runAfterFirst!.WorkspaceScope);
        Assert.Equal(1, runAfterFirst.StepsExecuted);
        Assert.Equal(100, runAfterFirst.PromptTokens);
        Assert.Equal(25, runAfterFirst.CompletionTokens);

        // 2) Resume same subagent in sess-A while attempting workspaceScope="write" -> MUST keep MessagesJson, accumulate usage, AND stay readonly!
        var resumed = await runner.RunWithResultAsync(
            sessionId: "sess-A",
            turnId: "t-a2",
            role: "explorer",
            task: "FOLLOW_UP_WITH_ESCALATION",
            modelId: "glm-5.3-high",
            workspaceRoot: wsDir,
            workspaceScope: "write",
            allowedTools: null,
            expertId: null,
            emit: (_, _) => { },
            ct: CancellationToken.None,
            parentPermissionMode: PermissionModes.AutoExecute,
            resumeSubagentId: first.SubagentId);

        Assert.Equal(first.SubagentId, resumed.SubagentId);
        Assert.True(resumedCallSawPriorTurn);
        Assert.Equal("ORIGINAL_CONTENT", File.ReadAllText(targetFile));

        var runAfterResume = db.GetSubagentRun(first.SubagentId)!;
        Assert.Equal("readonly", runAfterResume.WorkspaceScope);
        Assert.Equal(3, runAfterResume.StepsExecuted); // 1 + 2 (tool call + final)
        Assert.True(runAfterResume.PromptTokens > 100);
        Assert.True(runAfterResume.CompletionTokens > 25);
        Assert.Contains("FOLLOW_UP_WITH_ESCALATION", runAfterResume.MessagesJson);

        // 3) Cross-session resume from sess-B using sess-A's subagentId MUST be isolated (new subagentId, no sess-A history leaked)
        var crossSession = await runner.RunWithResultAsync(
            sessionId: "sess-B",
            turnId: "t-b1",
            role: "explorer",
            task: "CROSS_SESSION_PROBE",
            modelId: "glm-5.3-high",
            workspaceRoot: wsDir,
            workspaceScope: "readonly",
            allowedTools: null,
            expertId: null,
            emit: (_, _) => { },
            ct: CancellationToken.None,
            parentPermissionMode: PermissionModes.Default,
            resumeSubagentId: first.SubagentId);

        Assert.NotEqual(first.SubagentId, crossSession.SubagentId);
        Assert.False(crossSessionCallSawSessionATurn);
        Assert.Equal("sess-A", db.GetSubagentRun(first.SubagentId)!.SessionId);
        Assert.Equal("sess-B", db.GetSubagentRun(crossSession.SubagentId)!.SessionId);
    }

    private static HttpResponseMessage SseResponse(string sse)
        => new(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
}
