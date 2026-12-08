using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Diagnostics;
using WorkFunny.Engine.Rpc;
using WorkFunny.Engine.Storage;

namespace WorkFunny.Engine.Tests;

public sealed class AgentLoopTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_agent_test_{Guid.NewGuid():N}");

    public AgentLoopTests()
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
    public async Task AgentLoop_MultiTurnToolCall_ExecutesReadFileAndCompletes()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-1", new AuthUserDto("u1", "a@b.com", "Bob", "personal", "org1")));

        var wsDir = Path.Combine(_tempDir, "workspace");
        Directory.CreateDirectory(wsDir);
        File.WriteAllText(Path.Combine(wsDir, "readme.txt"), "WorkFunny M2 Secret: 42");

        var turnCallCount = 0;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                turnCallCount++;
                if (turnCallCount == 1)
                {
                    var sse1 = """
                        data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"read_file","arguments":"{\"path\":\"readme"}}]}}]}

                        data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":".txt\"}"}}]},"finish_reason":"tool_calls"}]}

                        data: [DONE]

                        """;
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(sse1, Encoding.UTF8, "text/event-stream")
                    };
                }

                var sse2 = """
                    data: {"choices":[{"delta":{"content":"The secret is 42."},"finish_reason":"stop"}]}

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
                    Content = new StringContent("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":195,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "agent.db"));
        using var chat = new SseChatService(api, db, mcp: new WorkFunny.Engine.Extensions.McpManager(Path.Combine(_tempDir, "mcp.json")), appDataRoot: _tempDir);
        var ws = chat.OpenWorkspace(wsDir);

        var events = new ConcurrentQueue<RpcEvent>();
        chat.EventEmitted += evt => events.Enqueue(evt);

        var accepted = chat.StartSend(new ChatSendRequest("s-loop", "glm-5.3-high", "Read readme.txt", WorkspaceId: ws.Id));
        var task = chat.GetActiveTurnTask(accepted.SessionId);
        if (task is not null)
        {
            await task;
        }

        Assert.Equal(2, turnCallCount);
        Assert.Contains(events, e => e.Event == "tool.start");
        Assert.Contains(events, e => e.Event == "tool.result");
        Assert.Contains(events, e => e.Event == "chat.done");
        Assert.Contains(events, e => e.Event == "billing.updated");

        var traces = chat.GetTraces("s-loop");
        Assert.Single(traces);
        Assert.Equal("read_file", traces[0].ToolName);
        Assert.Equal("completed", traces[0].Status);

        var session = chat.GetSession("s-loop");
        Assert.Contains(session.Messages, m => m.Role == "tool" && m.Content.Contains("WorkFunny M2 Secret: 42"));
        Assert.Contains(session.Messages, m => m.Role == "assistant" && m.Content.Contains("The secret is 42."));
    }

    [Fact]
    public async Task AgentLoop_HighRiskCommandInWorkspaceWrite_RequestsConfirmationAndRespectsDeny()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-1", new AuthUserDto("u1", "a@b.com", "Bob", "personal", "org1")));

        var wsDir = Path.Combine(_tempDir, "workspace2");
        Directory.CreateDirectory(wsDir);

        var turnCallCount = 0;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                turnCallCount++;
                if (turnCallCount == 1)
                {
                    var sse1 = """
                        data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_rm","type":"function","function":{"name":"run_command","arguments":"{\"command\":\"rm -rf ./tmp\"}"}}]},"finish_reason":"tool_calls"}]}

                        data: [DONE]

                        """;
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(sse1, Encoding.UTF8, "text/event-stream")
                    };
                }

                var sse2 = """
                    data: {"choices":[{"delta":{"content":"Cancelled per user."},"finish_reason":"stop"}]}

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
                    Content = new StringContent("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":195,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "agent2.db"));
        using var chat = new SseChatService(api, db, mcp: new WorkFunny.Engine.Extensions.McpManager(Path.Combine(_tempDir, "mcp2.json")), appDataRoot: _tempDir);
        var dispatcher = new RpcDispatcher(store, api, chat, logger: new LocalDiagnosticLogger(Path.Combine(_tempDir, "logs")));
        var ws = chat.OpenWorkspace(wsDir);

        var confirmTcs = new TaskCompletionSource<ToolConfirmRequestEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.EventEmitted += evt =>
        {
            if (evt.Event == "tool.confirmRequest" && evt.Payload is ToolConfirmRequestEvent reqEvt)
            {
                confirmTcs.TrySetResult(reqEvt);
            }
        };

        var accepted = chat.StartSend(new ChatSendRequest(
            "s-confirm",
            "glm-5.3-high",
            "Clean tmp",
            PermissionMode: PermissionModes.WorkspaceWrite,
            WorkspaceId: ws.Id));

        var confirmEvt = await confirmTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("run_command", confirmEvt.ToolName);

        var confirmResp = await dispatcher.DispatchAsync(new RpcRequest(
            "req",
            "c1",
            "tool.confirm",
            JsonSerializer.SerializeToElement(new ToolConfirmRequest(confirmEvt.RequestId, Approved: false), RpcJsonOptions.Default)));
        Assert.True(confirmResp.Ok);

        var task = chat.GetActiveTurnTask(accepted.SessionId);
        if (task is not null)
        {
            await task;
        }

        var traces = chat.GetTraces("s-confirm");
        Assert.Single(traces);
        Assert.Equal("denied", traces[0].Status);
    }

    [Fact]
    public async Task AgentLoop_DoomLoopIdenticalCalls_TripsCircuitBreakerAndSummarizes()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-doom", new AuthUserDto("u1", "a@b.com", "Bob", "personal", "org1")));

        var wsDir = Path.Combine(_tempDir, "ws-doom");
        Directory.CreateDirectory(wsDir);
        File.WriteAllText(Path.Combine(wsDir, "a.txt"), "hello");

        var llmCalls = 0;
        var lastRequestHadTools = false;
        var lastRequestToolChoice = (string?)null;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                llmCalls++;
                var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                using var doc = JsonDocument.Parse(body);
                lastRequestHadTools = doc.RootElement.TryGetProperty("tools", out var tEl) && tEl.GetArrayLength() > 0;
                lastRequestToolChoice = doc.RootElement.TryGetProperty("tool_choice", out var tcEl) ? tcEl.GetString() : null;

                if (llmCalls <= 2)
                {
                    var sse = $"data: {{\"choices\":[{{\"delta\":{{\"tool_calls\":[{{\"index\":0,\"id\":\"call_{llmCalls}\",\"type\":\"function\",\"function\":{{\"name\":\"read_file\",\"arguments\":\"{{\\\"path\\\":\\\"a.txt\\\"}}\"}}}}]}},\"finish_reason\":\"tool_calls\"}}]}}\n\ndata: [DONE]\n\n";
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                    };
                }

                var summary = """
                    data: {"choices":[{"delta":{"content":"Stopped repeating and summarized."},"finish_reason":"stop"}]}

                    data: [DONE]

                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(summary, Encoding.UTF8, "text/event-stream")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"balance\":100,\"planCode\":\"free\",\"planName\":\"Free\",\"monthlyCredits\":200,\"checkedInToday\":false}", Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        var cloud = new CloudApiClient(http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "doom.db"));
        using var chat = new SseChatService(cloud, db, mcp: new WorkFunny.Engine.Extensions.McpManager(Path.Combine(_tempDir, "mcp-doom.json")), appDataRoot: _tempDir);
        var ws = chat.OpenWorkspace(wsDir);

        string? doneFinishReason = null;
        chat.EventEmitted += evt =>
        {
            if (evt.Event == "chat.done" && evt.Payload is ChatDoneEvent done)
            {
                doneFinishReason = done.FinishReason;
            }
        };

        var accepted = chat.StartSend(new ChatSendRequest("s-doom", "glm-5.3-flashx", "Read a.txt", WorkspaceId: ws.Id));
        await chat.GetActiveTurnTask(accepted.SessionId)!;

        Assert.Equal(3, llmCalls); // 1st execution + 2nd identical call blocked + 1 forced summary with tool_choice="none"
        Assert.True(lastRequestHadTools); // T1-01: tools[] remains frozen across forceSummary
        Assert.Equal("none", lastRequestToolChoice);
        Assert.Equal("doom_loop_stopped", doneFinishReason);
    }

    [Fact]
    public async Task AgentLoop_ConsecutiveSameToolErrors_TripsCircuitBreakerAndSummarizes()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-err", new AuthUserDto("u1", "a@b.com", "Bob", "personal", "org1")));

        var wsDir = Path.Combine(_tempDir, "ws-err");
        Directory.CreateDirectory(wsDir);

        var llmCalls = 0;
        var lastRequestHadTools = false;
        var lastRequestToolChoice = (string?)null;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                llmCalls++;
                var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                using var doc = JsonDocument.Parse(body);
                lastRequestHadTools = doc.RootElement.TryGetProperty("tools", out var tEl) && tEl.GetArrayLength() > 0;
                lastRequestToolChoice = doc.RootElement.TryGetProperty("tool_choice", out var tcEl) ? tcEl.GetString() : null;

                if (llmCalls <= 3)
                {
                    // Non-retryable permission_denied failures (weight 1.0 each, trips at 3.0)
                    var sse = $"data: {{\"choices\":[{{\"delta\":{{\"tool_calls\":[{{\"index\":0,\"id\":\"err_{llmCalls}\",\"type\":\"function\",\"function\":{{\"name\":\"write_file\",\"arguments\":\"{{\\\"path\\\":\\\"blocked_{llmCalls}.txt\\\",\\\"content\\\":\\\"x\\\"}}\"}}}}]}},\"finish_reason\":\"tool_calls\"}}]}}\n\ndata: [DONE]\n\n";
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                    };
                }

                var summary = """
                    data: {"choices":[{"delta":{"content":"Write blocked in read_only; stopping."},"finish_reason":"stop"}]}

                    data: [DONE]

                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(summary, Encoding.UTF8, "text/event-stream")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"balance\":100,\"planCode\":\"free\",\"planName\":\"Free\",\"monthlyCredits\":200,\"checkedInToday\":false}", Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        var cloud = new CloudApiClient(http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "err.db"));
        using var chat = new SseChatService(cloud, db, mcp: new WorkFunny.Engine.Extensions.McpManager(Path.Combine(_tempDir, "mcp-err.json")), appDataRoot: _tempDir);
        var ws = chat.OpenWorkspace(wsDir);

        string? doneFinishReason = null;
        chat.EventEmitted += evt =>
        {
            if (evt.Event == "chat.done" && evt.Payload is ChatDoneEvent done)
            {
                doneFinishReason = done.FinishReason;
            }
        };

        var accepted = chat.StartSend(new ChatSendRequest("s-err", "glm-5.3-flashx", "Try writing files", PermissionMode: PermissionModes.ReadOnly, WorkspaceId: ws.Id));
        await chat.GetActiveTurnTask(accepted.SessionId)!;

        Assert.Equal(4, llmCalls); // 3 consecutive hard write_file failures + 1 forced summary with tool_choice="none"
        Assert.True(lastRequestHadTools);
        Assert.Equal("none", lastRequestToolChoice);
        Assert.Equal("error_circuit_breaker", doneFinishReason);
    }

    [Fact]
    public async Task AgentLoop_FrontendSnakeCaseReadOnly_DeniesWriteEditAndCommand()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-ro", new AuthUserDto("u1", "a@b.com", "Alice", "personal", "org1")));

        var wsDir = Path.Combine(_tempDir, "ws-ro");
        Directory.CreateDirectory(wsDir);
        var samplePath = Path.Combine(wsDir, "keep.txt");
        File.WriteAllText(samplePath, "original");

        var llmCalls = 0;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                llmCalls++;
                if (llmCalls == 1)
                {
                    var sse = """
                        data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"ro_1","type":"function","function":{"name":"write_file","arguments":"{\"path\":\"new.txt\",\"content\":\"hack\"}"}},{"index":1,"id":"ro_2","type":"function","function":{"name":"edit_file","arguments":"{\"path\":\"keep.txt\",\"old_text\":\"original\",\"new_text\":\"mutated\"}"}},{"index":2,"id":"ro_3","type":"function","function":{"name":"run_command","arguments":"{\"command\":\"echo pwned\"}"}}]},"finish_reason":"tool_calls"}]}

                        data: [DONE]

                        """;
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                    };
                }

                var finalSse = """
                    data: {"choices":[{"delta":{"content":"All write attempts denied in read_only."},"finish_reason":"stop"}]}

                    data: [DONE]

                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(finalSse, Encoding.UTF8, "text/event-stream")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"balance\":100,\"planCode\":\"free\",\"planName\":\"Free\",\"monthlyCredits\":200,\"checkedInToday\":false}", Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        var cloud = new CloudApiClient(http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "ro.db"));
        using var chat = new SseChatService(cloud, db, mcp: new WorkFunny.Engine.Extensions.McpManager(Path.Combine(_tempDir, "mcp-ro.json")), appDataRoot: _tempDir);
        var ws = chat.OpenWorkspace(wsDir);

        var accepted = chat.StartSend(new ChatSendRequest(
            "s-ro",
            "glm-5.3-flashx",
            "Try mutating in read_only",
            PermissionMode: "read_only",
            WorkspaceId: ws.Id));
        await chat.GetActiveTurnTask(accepted.SessionId)!;

        var traces = chat.GetTraces("s-ro");
        Assert.Equal(3, traces.Count);
        Assert.All(traces, t => Assert.Equal("denied", t.Status));
        Assert.False(File.Exists(Path.Combine(wsDir, "new.txt")));
        Assert.Equal("original", File.ReadAllText(samplePath));
    }

    [Fact]
    public async Task AgentLoop_DangerousMcpToolInDefaultMode_TriggersConfirmationAndRespectsDeny()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-mcp", new AuthUserDto("u1", "a@b.com", "Alice", "personal", "org1")));

        var wsDir = Path.Combine(_tempDir, "ws-mcp");
        Directory.CreateDirectory(wsDir);

        var llmCalls = 0;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                llmCalls++;
                if (llmCalls == 1)
                {
                    var sse = """
                        data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"mcp_del","type":"function","function":{"name":"mcp__db__delete_row","arguments":"{\"table\":\"users\",\"id\":42}"}}]},"finish_reason":"tool_calls"}]}

                        data: [DONE]

                        """;
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"MCP delete cancelled.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"balance\":100,\"planCode\":\"free\",\"planName\":\"Free\",\"monthlyCredits\":200,\"checkedInToday\":false}", Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        var cloud = new CloudApiClient(http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "mcp-confirm.db"));
        using var chat = new SseChatService(cloud, db, mcp: new WorkFunny.Engine.Extensions.McpManager(Path.Combine(_tempDir, "mcp-confirm.json")), appDataRoot: _tempDir);
        var dispatcher = new RpcDispatcher(store, cloud, chat, logger: new LocalDiagnosticLogger(Path.Combine(_tempDir, "logs")));
        var ws = chat.OpenWorkspace(wsDir);

        var confirmTcs = new TaskCompletionSource<ToolConfirmRequestEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.EventEmitted += evt =>
        {
            if (evt.Event == "tool.confirmRequest" && evt.Payload is ToolConfirmRequestEvent reqEvt)
            {
                confirmTcs.TrySetResult(reqEvt);
            }
        };

        var accepted = chat.StartSend(new ChatSendRequest(
            "s-mcp-confirm",
            "glm-5.3-flashx",
            "Delete row 42",
            PermissionMode: PermissionModes.Default,
            WorkspaceId: ws.Id));

        var confirmEvt = await confirmTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal("mcp__db__delete_row", confirmEvt.ToolName);
        Assert.Equal("mcp__db__delete_row", confirmEvt.Target);

        var resp = await dispatcher.DispatchAsync(new RpcRequest(
            "req",
            "c-mcp",
            "tool.confirm",
            JsonSerializer.SerializeToElement(new ToolConfirmRequest(confirmEvt.RequestId, Approved: false), RpcJsonOptions.Default)));
        Assert.True(resp.Ok);

        await chat.GetActiveTurnTask(accepted.SessionId)!;
        var traces = chat.GetTraces("s-mcp-confirm");
        Assert.Single(traces);
        Assert.Equal("denied", traces[0].Status);
    }

    [Fact]
    public async Task AgentLoop_SaveMemory_PersistsCurrentWorkspaceId()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-mem-ws", new AuthUserDto("u1", "a@b.com", "Alice", "personal", "org1")));

        var wsDir = Path.Combine(_tempDir, "ws-mem");
        Directory.CreateDirectory(wsDir);

        var llmCalls = 0;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                llmCalls++;
                if (llmCalls == 1)
                {
                    var sse = """
                        data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"mem_1","type":"function","function":{"name":"save_memory","arguments":"{\"category\":\"project\",\"content\":\"Use PostgreSQL 17\"}"}}]},"finish_reason":"tool_calls"}]}

                        data: [DONE]

                        """;
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"Memory saved for workspace.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"balance\":100,\"planCode\":\"free\",\"planName\":\"Free\",\"monthlyCredits\":200,\"checkedInToday\":false}", Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        var cloud = new CloudApiClient(http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "mem-ws.db"));
        using var chat = new SseChatService(cloud, db, mcp: new WorkFunny.Engine.Extensions.McpManager(Path.Combine(_tempDir, "mcp-mem.json")), appDataRoot: _tempDir);
        var ws = chat.OpenWorkspace(wsDir);

        var accepted = chat.StartSend(new ChatSendRequest("s-mem-ws", "glm-5.3-flashx", "Remember DB version", WorkspaceId: ws.Id));
        await chat.GetActiveTurnTask(accepted.SessionId)!;

        var memories = db.SearchMemories("PostgreSQL", workspaceId: ws.Id);
        Assert.Single(memories);
        Assert.Equal(ws.Id, memories[0].WorkspaceId);
    }

    [Fact]
    public async Task AgentLoop_Consecutive402WithUnder8Messages_ProducesLocalDegradedSummary()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-402", new AuthUserDto("u1", "a@b.com", "Alice", "personal", "org1")));

        var wsDir = Path.Combine(_tempDir, "ws-402");
        Directory.CreateDirectory(wsDir);
        File.WriteAllText(Path.Combine(wsDir, "revenue.txt"), "Q4 Revenue = 888,000 RMB");

        var llmCalls = 0;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                llmCalls++;
                if (llmCalls == 1)
                {
                    var sse = """
                        data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"rf_402","type":"function","function":{"name":"read_file","arguments":"{\"path\":\"revenue.txt\"}"}}]},"finish_reason":"tool_calls"}]}

                        data: [DONE]

                        """;
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                    };
                }

                // Step 2 (message count < 8) and retry both return 402 INSUFFICIENT_CREDITS (credits == 0)
                return new HttpResponseMessage(HttpStatusCode.PaymentRequired)
                {
                    Content = new StringContent("""{"code":"INSUFFICIENT_CREDITS","message":"Credits balance is 0."}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"balance\":0,\"planCode\":\"free\",\"planName\":\"Free\",\"monthlyCredits\":0,\"checkedInToday\":false}", Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        var cloud = new CloudApiClient(http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "402.db"));
        using var chat = new SseChatService(cloud, db, mcp: new WorkFunny.Engine.Extensions.McpManager(Path.Combine(_tempDir, "mcp-402.json")), appDataRoot: _tempDir);
        var ws = chat.OpenWorkspace(wsDir);

        ChatDoneEvent? doneEvt = null;
        var errorCount = 0;
        chat.EventEmitted += evt =>
        {
            if (evt.Event == "chat.done" && evt.Payload is ChatDoneEvent d)
            {
                doneEvt = d;
            }
            else if (evt.Event == "chat.error")
            {
                errorCount++;
            }
        };

        var accepted = chat.StartSend(new ChatSendRequest("s-402", "glm-5.3-flashx", "Read revenue.txt and summarize", WorkspaceId: ws.Id));
        await chat.GetActiveTurnTask(accepted.SessionId)!;

        Assert.Equal(3, llmCalls); // Step 1 read_file + Step 2 402 + forced-compact retry 402
        Assert.Equal(0, errorCount);
        Assert.NotNull(doneEvt);
        Assert.Equal("credits_exhausted_local_summary", doneEvt!.FinishReason);

        var session = chat.GetSession("s-402");
        var lastAssistant = session.Messages.Last(m => m.Role == "assistant");
        Assert.Contains("积分已耗尽", lastAssistant.Content);
        Assert.Contains("Q4 Revenue = 888,000 RMB", lastAssistant.Content);
    }

    [Fact]
    public async Task AgentLoop_ExpertEnabledMcps_FiltersInjectedMcpTools()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-mcp-filter", new AuthUserDto("u1", "a@b.com", "Alice", "personal", "org1")));

        var wsDir = Path.Combine(_tempDir, "ws-mcp-filter");
        Directory.CreateDirectory(wsDir);

        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                capturedBody = await req.Content!.ReadAsStringAsync();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"Tools checked.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"balance\":100,\"planCode\":\"free\",\"planName\":\"Free\",\"monthlyCredits\":200,\"checkedInToday\":false}", Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        var cloud = new CloudApiClient(http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "mcp-filter.db"));
        var mcp = new WorkFunny.Engine.Extensions.McpManager(Path.Combine(_tempDir, "mcp-filter.json"));
        mcp.RegisterInMemoryTools("serverA", ("query_a", "Query server A"));
        mcp.RegisterInMemoryTools("serverB", ("query_b", "Query server B"));

        using var chat = new SseChatService(cloud, db, mcp: mcp, appDataRoot: _tempDir);
        var expert = chat.Experts.SaveExpert(new ExpertSaveRequest(
            "exp-only-a",
            "ServerA Specialist",
            "Uses only serverA",
            "Use serverA.",
            EnabledMcps: ["serverA"]));
        var ws = chat.OpenWorkspace(wsDir);

        var accepted = chat.StartSend(new ChatSendRequest(
            "s-mcp-filter",
            "glm-5.3-flashx",
            "Check available tools",
            WorkspaceId: ws.Id,
            ExpertId: expert.Id));
        await chat.GetActiveTurnTask(accepted.SessionId)!;

        Assert.NotNull(capturedBody);
        Assert.Contains("mcp__serverA__query_a", capturedBody);
        Assert.DoesNotContain("mcp__serverB__query_b", capturedBody);
    }
}
