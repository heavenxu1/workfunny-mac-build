using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Context;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Storage;

namespace WorkFunny.Engine.Tests;

public sealed class Wave1IntegrationTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_wave1_int_{Guid.NewGuid():N}");

    static Wave1IntegrationTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public Wave1IntegrationTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (!Directory.Exists(_tempDir))
        {
            return;
        }

        RemoveJunctionsRecursively(_tempDir);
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
                // Best-effort cleanup if Windows Defender/indexer temporarily holds a temp file handle.
                return;
            }
        }
    }

    private static void RemoveJunctionsRecursively(string root)
    {
        foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
        {
            try
            {
                var info = new DirectoryInfo(dir);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    info.Delete(recursive: false);
                }
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task T1_01_WorkModesAndForceSummary_KeepByteIdenticalTools_ZeroMidSystem_AndRepairCrashedHistory()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-t101", new AuthUserDto("u1", "a@b.com", "Alice", "personal", "org1")));

        var wsDir = Path.Combine(_tempDir, "ws-t101");
        Directory.CreateDirectory(wsDir);
        File.WriteAllText(Path.Combine(wsDir, "note.txt"), "hello cache");

        var capturedBodies = new ConcurrentQueue<string>();
        var llmStep = 0;

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return JsonResp("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":200,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""");
            }

            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var body = await req.Content!.ReadAsStringAsync();
                capturedBodies.Enqueue(body);

                var step = Interlocked.Increment(ref llmStep);
                // On step 4 (in Standard mode turn), simulate step 1 tool_call then step 2 402 -> forceSummary
                if (body.Contains("Trigger 402", StringComparison.Ordinal))
                {
                    if (!body.Contains("\"tool_call_id\":\"c_read\"", StringComparison.Ordinal))
                    {
                        return SseResp("""
                            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"c_read","type":"function","function":{"name":"read_file","arguments":"{\"path\":\"note.txt\"}"}}]},"finish_reason":"tool_calls"}]}

                            data: [DONE]

                            """);
                    }

                    if (!body.Contains("\"tool_choice\":\"none\"", StringComparison.Ordinal))
                    {
                        return new HttpResponseMessage(HttpStatusCode.PaymentRequired)
                        {
                            Content = new StringContent("""{"error":{"code":"INSUFFICIENT_CREDITS","message":"Low credits"}}""", Encoding.UTF8, "application/json")
                        };
                    }

                    return SseResp("data: {\"choices\":[{\"delta\":{\"content\":\"Low credits summary ready.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
                }

                return SseResp("data: {\"choices\":[{\"delta\":{\"content\":\"Mode ok.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var controlHttp = new HttpClient(handler);
        using var sseHttp = new HttpClient(handler);
        var api = new CloudApiClient(controlHttp, sseHttp, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "t101.db"));
        var mcp = new McpManager(Path.Combine(_tempDir, "mcp.json"));
        mcp.RegisterInMemoryTools("docs", ("search_docs", "Search docs"));
        var skills = new SkillLoader(Path.Combine(_tempDir, "skills"));
        skills.SaveSkill(new SkillSaveRequest("b-skill", "Second", "Body B"));
        skills.SaveSkill(new SkillSaveRequest("a-skill", "First", "Body A"));

        using var chat = new SseChatService(api, db, mcp: mcp, skills: skills, appDataRoot: _tempDir);
        var ws = chat.OpenWorkspace(wsDir);

        // Seed a crashed/dirty session in SQLite:
        // - empty assistant shell (status='streaming')
        // - assistant with 2 tool_calls where 1 tool result is missing
        // - orphan tool row with non-existent tool_call_id
        var session = db.CreateSession("Dirty Crash Session", "gpt-5-mini", ws.Id, workMode: WorkModes.Standard);
        db.InsertMessage(session.Id, new ChatMessageDto("m_u1", "user", "Initial crashed request", DateTimeOffset.UtcNow.AddSeconds(-10)));
        db.InsertMessage(session.Id, new ChatMessageDto("m_empty", "assistant", "   ", DateTimeOffset.UtcNow.AddSeconds(-9)), null, "streaming");
        var tc1 = new ChatToolCallPayload("tc_done", "function", new ChatToolCallFunction("read_file", "{\"path\":\"note.txt\"}"));
        var tc2 = new ChatToolCallPayload("tc_lost", "function", new ChatToolCallFunction("list_dir", "{}"));
        db.InsertMessage(session.Id, new ChatMessageDto("m_ast_tc", "assistant", "", DateTimeOffset.UtcNow.AddSeconds(-8), ToolCallsJson: JsonSerializer.Serialize(new[] { tc1, tc2 }, RpcJsonOptions.Default)));
        db.InsertMessage(session.Id, new ChatMessageDto("m_t1", "tool", "1: hello cache", DateTimeOffset.UtcNow.AddSeconds(-7), ToolCallId: "tc_done"));
        db.InsertMessage(session.Id, new ChatMessageDto("m_orphan", "tool", "orphan result", DateTimeOffset.UtcNow.AddSeconds(-6), ToolCallId: "tc_orphan_unknown"));

        // 1. Plan mode
        await chat.GetActiveTurnTask(chat.StartSend(new ChatSendRequest(session.Id, "gpt-5-mini", "Plan mode check", WorkspaceId: ws.Id, WorkMode: WorkModes.Plan)).SessionId)!;
        // 2. Ask mode
        await chat.GetActiveTurnTask(chat.StartSend(new ChatSendRequest(session.Id, "gpt-5-mini", "Ask mode check", WorkspaceId: ws.Id, WorkMode: WorkModes.Ask)).SessionId)!;
        // 3. Standard mode with 402 -> forceSummary
        await chat.GetActiveTurnTask(chat.StartSend(new ChatSendRequest(session.Id, "gpt-5-mini", "Trigger 402", WorkspaceId: ws.Id, WorkMode: WorkModes.Standard)).SessionId)!;

        var bodies = capturedBodies.ToList();
        Assert.Equal(5, bodies.Count); // Plan (1) + Ask (1) + Standard tool_call (1) + Standard 402 (1) + Standard forceSummary (1)

        var toolHashes = new List<string>();
        foreach (var body in bodies)
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            Assert.True(root.TryGetProperty("tools", out var toolsEl));
            toolHashes.Add(CanonicalJsonSerializer.ComputeSha256Hex(toolsEl));

            // Zero mid-conversation role="system"
            var msgs = root.GetProperty("messages").EnumerateArray().ToList();
            Assert.Equal("system", msgs[0].GetProperty("role").GetString());
            Assert.DoesNotContain(msgs.Skip(1), m => string.Equals(m.GetProperty("role").GetString(), "system", StringComparison.OrdinalIgnoreCase));

            // OpenAI prompt_cache_key present and stable
            Assert.True(root.TryGetProperty("prompt_cache_key", out var pck));
            Assert.StartsWith("wf:", pck.GetString()!, StringComparison.Ordinal);
        }

        // Byte-identical tools[] SHA-256 across Plan, Ask, Standard, and forceSummary
        Assert.Single(toolHashes.Distinct(StringComparer.Ordinal));

        // Verify forceSummary used tool_choice="none"
        using (var lastDoc = JsonDocument.Parse(bodies[^1]))
        {
            Assert.Equal("none", lastDoc.RootElement.GetProperty("tool_choice").GetString());
            var lastMsgText = lastDoc.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString() ?? string.Empty;
            Assert.Contains("force_summary: credits_low_summary", lastMsgText);
        }

        // Verify repaired history in first request: no empty assistant shell, no orphan tool, synthetic [TOOL_INTERRUPTED] for tc_lost
        using (var firstDoc = JsonDocument.Parse(bodies[0]))
        {
            var msgs = firstDoc.RootElement.GetProperty("messages").EnumerateArray().ToList();
            Assert.DoesNotContain(msgs, m => m.TryGetProperty("tool_call_id", out var id) && id.GetString() == "tc_orphan_unknown");
            Assert.Contains(msgs, m => m.TryGetProperty("tool_call_id", out var id) && id.GetString() == "tc_lost" &&
                                         (m.GetProperty("content").GetString() ?? string.Empty).Contains("[TOOL_INTERRUPTED]", StringComparison.Ordinal));
            Assert.DoesNotContain(msgs, m =>
                m.GetProperty("role").GetString() == "assistant" &&
                !m.TryGetProperty("tool_calls", out _) &&
                string.IsNullOrWhiteSpace(m.GetProperty("content").GetString()));
        }
    }

    [Fact]
    public async Task T1_01_AnthropicGatewayPath_AndCacheWriteTokens_PersistToTurnUsageLogs()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-anth", new AuthUserDto("u1", "a@b.com", "Alice", "personal", "org1")));

        string? capturedPath = null;
        string? capturedAnthVersion = null;
        string? capturedBody = null;

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return JsonResp("""{"planCode":"pro","planName":"Pro","expiresAt":null,"creditsBalance":500,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""");
            }

            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/messages")
            {
                capturedPath = req.RequestUri.AbsolutePath;
                capturedAnthVersion = req.Headers.TryGetValues("anthropic-version", out var v) ? v.FirstOrDefault() : null;
                capturedBody = await req.Content!.ReadAsStringAsync();

                var anthSse = """
                    event: message_start
                    data: {"type":"message_start","message":{"usage":{"input_tokens":150,"cache_creation_input_tokens":420,"cache_read_input_tokens":900}}}

                    event: content_block_delta
                    data: {"type":"content_block_delta","delta":{"type":"text_delta","text":"Claude cached reply."}}

                    event: message_delta
                    data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":35}}

                    event: message_stop
                    data: {"type":"message_stop"}

                    """;
                return SseResp(anthSse);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var controlHttp = new HttpClient(handler);
        using var sseHttp = new HttpClient(handler);
        var api = new CloudApiClient(controlHttp, sseHttp, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "anth.db"));
        using var chat = new SseChatService(api, db, mcp: new McpManager(Path.Combine(_tempDir, "mcp.json")), appDataRoot: _tempDir);

        var accepted = chat.StartSend(new ChatSendRequest("s-anth", "claude-sonnet-4", "Hello Claude"));
        await chat.GetActiveTurnTask(accepted.SessionId)!;

        Assert.Equal("/api/model-gateway/v1/messages", capturedPath);
        Assert.Equal("2023-06-01", capturedAnthVersion);
        Assert.NotNull(capturedBody);
        Assert.Contains("\"cache_control\":{\"type\":\"ephemeral\"}", capturedBody);

        var logs = db.GetTurnUsageLogs("s-anth");
        Assert.Single(logs);
        Assert.Equal(150, logs[0].PromptTokens);
        Assert.Equal(35, logs[0].CompletionTokens);
        Assert.Equal(900, logs[0].CachedTokens);
        Assert.Equal(420, logs[0].CacheWriteTokens);
    }

    [Fact]
    public async Task T1_02_CommandSpill50KbRetainsCs1002Tail_SoftRetriesDoNotTrip_IdenticalCallBlockedOnSecondAttempt()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-t102", new AuthUserDto("u1", "a@b.com", "Alice", "personal", "org1")));

        var wsDir = Path.Combine(_tempDir, "ws-t102");
        Directory.CreateDirectory(wsDir);
        File.WriteAllText(Path.Combine(wsDir, "found.txt"), "SUCCESS_FOUND_DATA");

        // Generate a >50KB text file in workspace that run_command will cat/Get-Content, ending with CS1002
        var bigLogPath = Path.Combine(wsDir, "build-output.txt");
        var logSb = new StringBuilder();
        logSb.AppendLine("HEAD_BUILD_START_MARKER");
        for (var i = 1; i <= 700; i++)
        {
            logSb.AppendLine($"[step {i:D4}] Building WorkFunny.Engine.Module{i:D4}.cs with verbose compiler diagnostics...");
        }
        logSb.AppendLine("src/Program.cs(99,12): error CS1002: ; expected");
        File.WriteAllText(bigLogPath, logSb.ToString(), new UTF8Encoding(false));
        Assert.True(new FileInfo(bigLogPath).Length > 50_000);

        var llmStep = 0;
        var lastToolChoice = (string?)null;

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return JsonResp("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":200,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""");
            }

            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var body = await req.Content!.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(body);
                lastToolChoice = doc.RootElement.TryGetProperty("tool_choice", out var tcEl) ? tcEl.GetString() : null;

                var step = Interlocked.Increment(ref llmStep);
                // Steps 1..4: 4 soft FILE_NOT_FOUND retries with modified arguments (must NOT trip circuit breaker!)
                if (step <= 4)
                {
                    var sse = $"data: {{\"choices\":[{{\"delta\":{{\"tool_calls\":[{{\"index\":0,\"id\":\"soft_{step}\",\"type\":\"function\",\"function\":{{\"name\":\"read_file\",\"arguments\":\"{{\\\"path\\\":\\\"missing_{step}.txt\\\"}}\"}}}}]}},\"finish_reason\":\"tool_calls\"}}]}}\n\ndata: [DONE]\n\n";
                    return SseResp(sse);
                }

                // Step 5: run_command outputting >50KB with CS1002 at tail
                if (step == 5)
                {
                    var sse = """
                        data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"cmd_50k","type":"function","function":{"name":"run_command","arguments":"{\"command\":\"Get-Content -Raw build-output.txt\"}"}}]},"finish_reason":"tool_calls"}]}

                        data: [DONE]

                        """;
                    return SseResp(sse);
                }

                // Step 6: read_file("found.txt") #1 (succeeds)
                // Step 7: read_file("found.txt") #2 (identical fingerprint -> blocked on 2nd call!)
                if (step is 6 or 7)
                {
                    var sse = $"data: {{\"choices\":[{{\"delta\":{{\"tool_calls\":[{{\"index\":0,\"id\":\"dup_{step}\",\"type\":\"function\",\"function\":{{\"name\":\"read_file\",\"arguments\":\"{{\\\"path\\\":\\\"found.txt\\\"}}\"}}}}]}},\"finish_reason\":\"tool_calls\"}}]}}\n\ndata: [DONE]\n\n";
                    return SseResp(sse);
                }

                // Step 8: forced summary after doom loop
                return SseResp("data: {\"choices\":[{\"delta\":{\"content\":\"Summary after doom loop block.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "t102.db"));
        var spillRoot = Path.Combine(_tempDir, "spill-cache");
        var spillManager = new ToolOutputSpillManager(spillRoot);
        using var chat = new SseChatService(api, db, mcp: new McpManager(Path.Combine(_tempDir, "mcp.json")), spillManager: spillManager, appDataRoot: _tempDir);
        var ws = chat.OpenWorkspace(wsDir);

        ChatDoneEvent? doneEvt = null;
        chat.EventEmitted += evt =>
        {
            if (evt.Event == "chat.done" && evt.Payload is ChatDoneEvent d)
            {
                doneEvt = d;
            }
        };

        var accepted = chat.StartSend(new ChatSendRequest("s-t102", "glm-5.3-high", "Run soft retries, 50k command, and duplicate call", WorkspaceId: ws.Id));
        await chat.GetActiveTurnTask(accepted.SessionId)!;

        Assert.Equal(8, llmStep);
        Assert.Equal("none", lastToolChoice);
        Assert.NotNull(doneEvt);
        Assert.Equal("doom_loop_stopped", doneEvt!.FinishReason);

        var session = chat.GetSession("s-t102");
        var toolMsgs = session.Messages.Where(m => m.Role == "tool").ToList();

        // 4 soft errors emitted self-healing [TOOL_ERROR] FILE_NOT_FOUND without tripping breaker
        for (var i = 0; i < 4; i++)
        {
            Assert.Contains("[TOOL_ERROR]", toolMsgs[i].Content);
            Assert.Contains("FILE_NOT_FOUND", toolMsgs[i].Content);
        }

        // 50KB command output retained tail CS1002 inline & spilled full log to disk
        var cmdToolMsg = toolMsgs[4].Content;
        Assert.True(cmdToolMsg.Length <= ToolOutputSpillManager.CommandInlineCap);
        Assert.Contains("HEAD_BUILD_START_MARKER", cmdToolMsg);
        Assert.Contains("error CS1002: ; expected", cmdToolMsg);
        Assert.Contains("[OUTPUT_SPILLED_TO_DISK]", cmdToolMsg);

        var logFiles = Directory.GetFiles(spillRoot, "*.log", SearchOption.AllDirectories);
        Assert.Single(logFiles);
        var diskLog = File.ReadAllText(logFiles[0], Encoding.UTF8);
        Assert.Contains("HEAD_BUILD_START_MARKER", diskLog);
        Assert.Contains("error CS1002: ; expected", diskLog);
        Assert.True(diskLog.Length > 50_000);

        // Step 6 succeeded
        Assert.Contains("SUCCESS_FOUND_DATA", toolMsgs[5].Content);
        // Step 7 identical fingerprint was blocked on 2nd call
        Assert.Contains("[CIRCUIT BREAKER]", toolMsgs[6].Content);
    }

    [Fact]
    public async Task T1_02_SelfHealingReadAfterStaleMtime_AndPostEditCommandRerun_SucceedThroughAgentLoop()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-t102-heal", new AuthUserDto("u1", "a@b.com", "Alice", "personal", "org1")));

        var wsDir = Path.Combine(_tempDir, "ws-t102-heal");
        Directory.CreateDirectory(wsDir);
        var fooPath = Path.Combine(wsDir, "foo.cs");
        File.WriteAllText(fooPath, "public class Foo\n{\n    public int Value => 1;\n}\n", new UTF8Encoding(false));

        var llmStep = 0;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return JsonResp("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":200,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""");
            }

            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var step = Interlocked.Increment(ref llmStep);
                return step switch
                {
                    // 1. read_file("foo.cs")
                    1 => SseTool("heal_r1", "read_file", """{"path":"foo.cs"}"""),
                    // 2. edit_file("foo.cs") after external mtime change -> STALE_FILE_MTIME
                    2 => SseTool("heal_e1", "edit_file", """{"path":"foo.cs","oldText":"public int Value => 1;","newText":"public int Value => 2;"}"""),
                    // 3. exact same read_file("foo.cs") -> must succeed (not blocked as doom_loop)
                    3 => SseTool("heal_r2", "read_file", """{"path":"foo.cs"}"""),
                    // 4. exact same edit_file("foo.cs") -> must succeed
                    4 => SseTool("heal_e2", "edit_file", """{"path":"foo.cs","oldText":"public int Value => 1;","newText":"public int Value => 2;"}"""),
                    // 5. run verification command
                    5 => SseTool("heal_cmd1", "run_command", """{"command":"Write-Output 'verify_ok'"}"""),
                    // 6. edit foo.cs again
                    6 => SseTool("heal_e3", "edit_file", """{"path":"foo.cs","oldText":"public int Value => 2;","newText":"public int Value => 3;"}"""),
                    // 7. exact same verification command after edit -> must succeed (not blocked as doom_loop)
                    7 => SseTool("heal_cmd2", "run_command", """{"command":"Write-Output 'verify_ok'"}"""),
                    _ => SseResp("data: {\"choices\":[{\"delta\":{\"content\":\"Self-healing and post-edit verification succeeded.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "t102-heal.db"));
        using var chat = new SseChatService(api, db, mcp: new McpManager(Path.Combine(_tempDir, "mcp.json")), appDataRoot: _tempDir);
        var ws = chat.OpenWorkspace(wsDir);

        chat.EventEmitted += evt =>
        {
            if (evt.Event == "tool.result" && evt.Payload is ToolResultEvent tr && tr.ToolCallId == "heal_r1")
            {
                File.WriteAllText(fooPath, "public class Foo\n{\n    // external comment\n    public int Value => 1;\n}\n", new UTF8Encoding(false));
                File.SetLastWriteTimeUtc(fooPath, DateTime.UtcNow.AddSeconds(5));
            }
        };

        ChatDoneEvent? doneEvt = null;
        chat.EventEmitted += evt =>
        {
            if (evt.Event == "chat.done" && evt.Payload is ChatDoneEvent d)
            {
                doneEvt = d;
            }
        };

        var accepted = chat.StartSend(new ChatSendRequest("s-t102-heal", "glm-5.3-high", "Recover stale mtime and rerun verify", WorkspaceId: ws.Id));
        await chat.GetActiveTurnTask(accepted.SessionId)!;

        Assert.Equal(8, llmStep);
        Assert.NotNull(doneEvt);
        Assert.Equal("stop", doneEvt!.FinishReason);

        var toolMsgs = chat.GetSession("s-t102-heal").Messages.Where(m => m.Role == "tool").ToList();
        Assert.Equal(7, toolMsgs.Count);
        Assert.Contains("STALE_FILE_MTIME", toolMsgs[1].Content);
        Assert.Contains("public int Value => 1;", toolMsgs[2].Content);
        Assert.Contains("Edited foo.cs", toolMsgs[3].Content);
        Assert.Contains("verify_ok", toolMsgs[4].Content);
        Assert.Contains("Edited foo.cs", toolMsgs[5].Content);
        Assert.Contains("verify_ok", toolMsgs[6].Content);
        Assert.DoesNotContain(toolMsgs, m => m.Content.Contains("[CIRCUIT BREAKER]", StringComparison.Ordinal));
        Assert.Contains("public int Value => 3;", File.ReadAllText(fooPath, Encoding.UTF8));
    }

    [Fact]
    public void T1_02_SseChatServiceStartup_CleansExpiredSpillFiles()
    {
        var store = new DpapiTokenStore(_tempDir);
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound)));
        var api = new CloudApiClient(http, http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "t102-cleanup.db"));

        var spillRoot = Path.Combine(_tempDir, "startup-spill");
        var spillManager = new ToolOutputSpillManager(spillRoot);
        var expired = spillManager.Process("old-sess", "c-old", "run_command", "expired payload");
        var fresh = spillManager.Process("new-sess", "c-new", "run_command", "fresh payload");
        File.SetLastWriteTimeUtc(expired.SpillFilePath!, DateTime.UtcNow.AddHours(-25));
        File.SetLastWriteTimeUtc(fresh.SpillFilePath!, DateTime.UtcNow.AddHours(-1));

        using var chat = new SseChatService(api, db, mcp: new McpManager(Path.Combine(_tempDir, "mcp.json")), spillManager: spillManager, appDataRoot: _tempDir);

        Assert.False(File.Exists(expired.SpillFilePath));
        Assert.True(File.Exists(fresh.SpillFilePath));
    }

    [Fact]
    public async Task T1_03_PrecisionEditAndMultiEditAndRgSearch_ThroughAgentLoop_EnforceReadBeforeEditMtimeCrlfGbkAndRollback()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-t103", new AuthUserDto("u1", "a@b.com", "Alice", "personal", "org1")));

        var wsDir = Path.Combine(_tempDir, "ws-t103");
        Directory.CreateDirectory(wsDir);

        var gbkEncoding = Encoding.GetEncoding(936);
        var gbkFile = Path.Combine(wsDir, "legacy.txt");
        File.WriteAllBytes(gbkFile, gbkEncoding.GetBytes("第一行：配置\r\n第二行：旧值\r\n第三行：结束\r\n"));

        var multiFile = Path.Combine(wsDir, "multi.txt");
        File.WriteAllText(multiFile, "alpha\nbeta\nalpha\ngamma\n", new UTF8Encoding(false));

        var llmStep = 0;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return JsonResp("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":200,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""");
            }

            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var step = Interlocked.Increment(ref llmStep);
                return step switch
                {
                    // 1. edit_file WITHOUT read_file -> READ_BEFORE_EDIT_REQUIRED
                    1 => SseTool("e_no_read", "edit_file", """{"path":"legacy.txt","oldText":"第二行：旧值","newText":"第二行：已更新"}"""),
                    // 2. read_file("legacy.txt")
                    2 => SseTool("r_1", "read_file", """{"path":"legacy.txt"}"""),
                    // 3. exact same edit_file after external mtime change -> STALE_FILE_MTIME
                    3 => SseTool("e_stale", "edit_file", """{"path":"legacy.txt","oldText":"第二行：旧值","newText":"第二行：已更新"}"""),
                    // 4. exact same re-read of legacy.txt after STALE_FILE_MTIME (must NOT trip doom_loop)
                    4 => SseTool("r_2", "read_file", """{"path":"legacy.txt"}"""),
                    // 5. exact same edit_file on legacy.txt succeeds cleanly (preserves CRLF & GBK)
                    5 => SseTool("e_ok", "edit_file", """{"path":"legacy.txt","oldText":"第二行：旧值","newText":"第二行：已更新"}"""),
                    // 6. read multi.txt
                    6 => SseTool("r_multi", "read_file", """{"path":"multi.txt"}"""),
                    // 7. edit multi.txt without replaceAll -> TARGET_NOT_UNIQUE with line numbers
                    7 => SseTool("e_nonuniq", "edit_file", """{"path":"multi.txt","oldText":"alpha","newText":"ALPHA"}"""),
                    // 8. multi_edit_file where hunk 2 fails -> atomic rollback
                    8 => SseTool("me_fail", "multi_edit_file", """{"path":"multi.txt","edits":[{"oldText":"beta","newText":"BETA"},{"oldText":"MISSING_HUNK","newText":"X"}]}"""),
                    // 9. rg_search with caseInsensitive + glob + outputMode="count"
                    9 => SseTool("rg_1", "rg_search", """{"pattern":"ALPHA","glob":"*.txt","caseInsensitive":true,"outputMode":"count"}"""),
                    _ => SseResp("data: {\"choices\":[{\"delta\":{\"content\":\"T1-03 complete.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "t103.db"));
        using var chat = new SseChatService(api, db, mcp: new McpManager(Path.Combine(_tempDir, "mcp.json")), appDataRoot: _tempDir);
        var ws = chat.OpenWorkspace(wsDir);

        // Mutate legacy.txt externally right after step 2's tool.result completes so step 3 hits STALE_FILE_MTIME
        chat.EventEmitted += evt =>
        {
            if (evt.Event == "tool.result" && evt.Payload is ToolResultEvent tr && tr.ToolCallId == "r_1")
            {
                File.WriteAllBytes(gbkFile, gbkEncoding.GetBytes("第一行：配置\r\n第二行：旧值\r\n第三行：外部追加\r\n"));
                File.SetLastWriteTimeUtc(gbkFile, DateTime.UtcNow.AddSeconds(5));
            }
        };

        var accepted = chat.StartSend(new ChatSendRequest("s-t103", "glm-5.3-high", "Edit legacy and multi files", WorkspaceId: ws.Id));
        await chat.GetActiveTurnTask(accepted.SessionId)!;

        var session = chat.GetSession("s-t103");
        var toolMsgs = session.Messages.Where(m => m.Role == "tool").ToList();

        Assert.Contains("READ_BEFORE_EDIT_REQUIRED", toolMsgs[0].Content);
        Assert.Contains("STALE_FILE_MTIME", toolMsgs[2].Content);
        Assert.Contains("Edited legacy.txt", toolMsgs[4].Content);
        Assert.Contains("TARGET_NOT_UNIQUE", toolMsgs[6].Content);
        Assert.Contains("TARGET_NOT_FOUND", toolMsgs[7].Content);
        Assert.Contains("multi.txt: 2", toolMsgs[8].Content);

        // Verify GBK + CRLF preserved on legacy.txt
        var finalBytes = File.ReadAllBytes(gbkFile);
        Assert.Equal("第一行：配置\r\n第二行：已更新\r\n第三行：外部追加\r\n", gbkEncoding.GetString(finalBytes));
        Assert.False(finalBytes.Length >= 3 && finalBytes[0] == 0xEF && finalBytes[1] == 0xBB && finalBytes[2] == 0xBF);

        // Verify multi.txt remained completely untouched after atomic multi_edit_file rollback
        Assert.Equal("alpha\nbeta\nalpha\ngamma\n", File.ReadAllText(multiFile, Encoding.UTF8));
    }

    [Fact]
    public async Task T1_04_LoadSkill_ReadsRefsCopiesTemplatesLosslessly_AndBlocksModeAndSymlinkEscapes()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-t104", new AuthUserDto("u1", "a@b.com", "Alice", "personal", "org1")));

        var wsDir = Path.Combine(_tempDir, "ws-t104");
        var skillsRoot = Path.Combine(_tempDir, "user-skills");
        var outsideDir = Path.Combine(_tempDir, "outside-secret");
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(outsideDir);
        File.WriteAllText(Path.Combine(outsideDir, "secret.txt"), "TOP_SECRET_DATA");

        var skillDir = Path.Combine(skillsRoot, "docx-pack");
        Directory.CreateDirectory(Path.Combine(skillDir, "references"));
        Directory.CreateDirectory(Path.Combine(skillDir, "templates"));
        File.WriteAllText(Path.Combine(skillDir, "SKILL.md"), """
            ---
            name: docx-pack
            description: Corporate document pack
            ---
            Skill dir is ${SKILL_DIR}, workspace is ${WORKSPACE_DIR}, secret is ${CONFIG:API_SECRET}.
            """);
        File.WriteAllText(Path.Combine(skillDir, "references", "guide.md"), "# Guide\nUse standard margins.");
        var templateBytes = new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0xFF, 0xFE, 0x42, 0x99 };
        File.WriteAllBytes(Path.Combine(skillDir, "templates", "report.docx"), templateBytes);

        // Create NTFS junction inside skillDir/references/junction_out -> outsideDir
        var junctionPath = Path.Combine(skillDir, "references", "junction_out");
        var junctionCreated = TryCreateDirectoryJunction(junctionPath, outsideDir);
        Assert.True(junctionCreated, "NTFS directory junction creation is required on Windows for symlink escape test.");

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return JsonResp("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":200,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""");
            }

            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();

                // ReadOnly / Plan session test
                if (body.Contains("Try copy in restricted mode", StringComparison.Ordinal))
                {
                    if (!body.Contains("\"role\":\"tool\"", StringComparison.Ordinal))
                    {
                        return SseTool("ls_ro", "load_skill", """{"name":"docx-pack","assetPath":"templates/report.docx","copyTemplateTo":"out/blocked.docx"}""");
                    }
                    return SseResp("data: {\"choices\":[{\"delta\":{\"content\":\"Copy blocked.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
                }

                // Standard session test: Mode 1, Mode 2, Mode 3, traversal ../, junction escape
                var toolCount = CountOccurrences(body, "\"role\":\"tool\"");
                return toolCount switch
                {
                    0 => SseTool("ls_1", "load_skill", """{"name":"docx-pack"}"""),
                    1 => SseTool("ls_2", "load_skill", """{"name":"docx-pack","assetPath":"references/guide.md"}"""),
                    2 => SseTool("ls_3", "load_skill", """{"name":"docx-pack","assetPath":"templates/report.docx","copyTemplateTo":"out/report.docx"}"""),
                    3 => SseTool("ls_4", "load_skill", """{"name":"docx-pack","assetPath":"../outside-secret/secret.txt"}"""),
                    4 => SseTool("ls_5", "load_skill", """{"name":"docx-pack","assetPath":"references/junction_out/secret.txt"}"""),
                    5 => SseTool("ls_6", "load_skill", """{"name":"docx-pack","assetPath":"templates/report.docx","copyTemplateTo":"../outside-secret/pwn.docx"}"""),
                    _ => SseResp("data: {\"choices\":[{\"delta\":{\"content\":\"Skill tests finished.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "t104.db"));
        var skills = new SkillLoader(skillsRoot);
        using var chat = new SseChatService(api, db, mcp: new McpManager(Path.Combine(_tempDir, "mcp.json")), skills: skills, appDataRoot: _tempDir);
        var ws = chat.OpenWorkspace(wsDir);

        // 1. Standard session: read SKILL.md, reference, copy template, and block traversal + junction
        await chat.GetActiveTurnTask(chat.StartSend(new ChatSendRequest("s-t104-std", "glm-5.3-high", "Run skill pack", WorkspaceId: ws.Id)).SessionId)!;

        var stdMsgs = chat.GetSession("s-t104-std").Messages.Where(m => m.Role == "tool").ToList();
        Assert.Contains(skillDir, stdMsgs[0].Content);
        Assert.Contains("[REDACTED_CONFIG:API_SECRET]", stdMsgs[0].Content);
        Assert.Contains("Use standard margins.", stdMsgs[1].Content);
        Assert.Contains("Copied template", stdMsgs[2].Content);

        var copiedFile = Path.Combine(wsDir, "out", "report.docx");
        Assert.True(File.Exists(copiedFile));
        Assert.Equal(SHA256.HashData(templateBytes), SHA256.HashData(File.ReadAllBytes(copiedFile)));

        Assert.Contains("PERMISSION_DENIED", stdMsgs[3].Content);
        Assert.Contains("PERMISSION_DENIED", stdMsgs[4].Content);
        Assert.Contains("PERMISSION_DENIED", stdMsgs[5].Content);
        Assert.False(File.Exists(Path.Combine(outsideDir, "pwn.docx")));

        // 2. Counter-examples: copyTemplateTo denied in read_only and plan mode
        await chat.GetActiveTurnTask(chat.StartSend(new ChatSendRequest("s-t104-ro", "glm-5.3-high", "Try copy in restricted mode", PermissionMode: PermissionModes.ReadOnly, WorkspaceId: ws.Id)).SessionId)!;
        Assert.Equal("denied", chat.GetTraces("s-t104-ro").Single().Status);
        Assert.False(File.Exists(Path.Combine(wsDir, "out", "blocked.docx")));

        await chat.GetActiveTurnTask(chat.StartSend(new ChatSendRequest("s-t104-plan", "glm-5.3-high", "Try copy in restricted mode", PermissionMode: PermissionModes.Default, WorkMode: WorkModes.Plan, WorkspaceId: ws.Id)).SessionId)!;
        Assert.Equal("denied", chat.GetTraces("s-t104-plan").Single().Status);
        Assert.False(File.Exists(Path.Combine(wsDir, "out", "blocked.docx")));

        // Direct guard check also throws UnauthorizedAccessException
        Assert.Throws<UnauthorizedAccessException>(() =>
            SkillAssetPathGuard.ValidateAndResolveAssetPath(skillDir, "references/junction_out/secret.txt"));
    }

    [Fact]
    public async Task T1_04_LoadSkillForkMode_ExecutesViaSubagentWithFrontmatterAllowedTools()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-t104-fork", new AuthUserDto("u1", "a@b.com", "Alice", "personal", "org1")));

        var wsDir = Path.Combine(_tempDir, "ws-t104-fork");
        var skillsRoot = Path.Combine(_tempDir, "fork-skills");
        Directory.CreateDirectory(wsDir);
        File.WriteAllText(Path.Combine(wsDir, "data.txt"), "FORK_DATA_42");

        var forkSkillDir = Path.Combine(skillsRoot, "isolated-auditor");
        Directory.CreateDirectory(forkSkillDir);
        File.WriteAllText(Path.Combine(forkSkillDir, "SKILL.md"), """
            ---
            name: isolated-auditor
            description: Forked skill auditor
            context: fork
            allowed-tools:
              - read_file
            ---
            Audit data.txt in ${WORKSPACE_DIR}.
            """);

        string? forkRequestBody = null;
        var mainStep = 0;
        var forkStep = 0;

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return JsonResp("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":200,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""");
            }

            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var body = await req.Content!.ReadAsStringAsync();

                if (body.Contains("focused subagent", StringComparison.Ordinal))
                {
                    forkRequestBody ??= body;
                    var fStep = Interlocked.Increment(ref forkStep);
                    if (fStep == 1)
                    {
                        return SseTool("fork_read", "read_file", """{"path":"data.txt"}""");
                    }
                    return SseResp("data: {\"choices\":[{\"delta\":{\"content\":\"Fork audit found FORK_DATA_42.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
                }

                var mStep = Interlocked.Increment(ref mainStep);
                if (mStep == 1)
                {
                    return SseTool("main_load_fork", "load_skill", """{"name":"isolated-auditor"}""");
                }
                return SseResp("data: {\"choices\":[{\"delta\":{\"content\":\"Fork skill completed.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "t104fork.db"));
        var skills = new SkillLoader(skillsRoot);
        using var chat = new SseChatService(api, db, mcp: new McpManager(Path.Combine(_tempDir, "mcp.json")), skills: skills, appDataRoot: _tempDir);
        var ws = chat.OpenWorkspace(wsDir);

        var accepted = chat.StartSend(new ChatSendRequest("s-t104-fork", "glm-5.3-high", "Run forked skill", WorkspaceId: ws.Id));
        await chat.GetActiveTurnTask(accepted.SessionId)!;

        Assert.NotNull(forkRequestBody);
        using (var doc = JsonDocument.Parse(forkRequestBody!))
        {
            var toolNames = doc.RootElement.GetProperty("tools")
                .EnumerateArray()
                .Select(t => t.GetProperty("function").GetProperty("name").GetString())
                .ToList();
            Assert.Equal(["read_file"], toolNames);
        }

        var session = chat.GetSession("s-t104-fork");
        Assert.Contains(session.Messages, m => m.Role == "tool" && m.Content.Contains("Fork audit found FORK_DATA_42."));
    }

    [Fact]
    public async Task T1_05_PreCommitRetryRecovers_PostCommitNeverReplaysAndEmitsInterrupted_PrematureEofNeverEmitsStop()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-t105", new AuthUserDto("u1", "a@b.com", "Alice", "personal", "org1")));

        // Scenario A: Pre-first-token 2x 503 + 1x 429 (Retry-After: 1) recovers seamlessly with X-Idempotency-Key & 0 duplicate deltas
        var preCommitAttempt = 0;
        var capturedKeys = new ConcurrentQueue<string?>();
        var preCommitHandler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return JsonResp("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":200,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""");
            }

            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                capturedKeys.Enqueue(req.Headers.TryGetValues("X-Idempotency-Key", out var v) ? v.FirstOrDefault() : null);
                var attempt = Interlocked.Increment(ref preCommitAttempt);
                if (attempt <= 2)
                {
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                }
                if (attempt == 3)
                {
                    var r429 = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    r429.Headers.TryAddWithoutValidation("Retry-After", "1");
                    return r429;
                }

                return SseResp("data: {\"choices\":[{\"delta\":{\"content\":\"Recovered cleanly\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var httpA = new HttpClient(preCommitHandler);
        var sseOpts = new ResilientSseOptions(TimeSpan.FromSeconds(10), 3, _ => TimeSpan.FromMilliseconds(10));
        var apiA = new CloudApiClient(httpA, httpA, store, sseOpts);
        var dbA = new AppDatabase(Path.Combine(_tempDir, "t105a.db"));
        using var chatA = new SseChatService(apiA, dbA, mcp: new McpManager(Path.Combine(_tempDir, "mcp-a.json")), appDataRoot: _tempDir);

        var eventsA = new ConcurrentQueue<RpcEvent>();
        chatA.EventEmitted += evt => eventsA.Enqueue(evt);

        var accA = chatA.StartSend(new ChatSendRequest("s-t105-a", "glm-5.3-high", "Retry test"));
        await chatA.GetActiveTurnTask(accA.SessionId)!;

        Assert.Equal(4, preCommitAttempt);
        var keyList = capturedKeys.ToList();
        Assert.Equal(4, keyList.Count);
        Assert.All(keyList, k => Assert.Equal($"s-t105-a:{accA.TurnId}:step1", k));
        Assert.Single(eventsA, e => e.Event == "chat.done");
        Assert.DoesNotContain(eventsA, e => e.Event == "chat.streamInterrupted");
        Assert.Equal("Recovered cleanly", chatA.GetSession("s-t105-a").Messages.Last(m => m.Role == "assistant").Content);
        Assert.Equal("completed", dbA.GetMessageStatus(accA.AssistantMessageId));

        // Scenario B: Post-first-token disconnect never replays, emits chat.streamInterrupted, preserves partial text in DB, never emits chat.done
        var postCommitCalls = 0;
        var postCommitHandler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return JsonResp("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":200,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""");
            }

            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                Interlocked.Increment(ref postCommitCalls);
                var stream = new ThrowingAfterChunkStream("data: {\"choices\":[{\"delta\":{\"content\":\"Partial hello\"}}]}\n\n");
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(stream)
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var httpB = new HttpClient(postCommitHandler);
        var apiB = new CloudApiClient(httpB, httpB, store, sseOpts);
        var dbB = new AppDatabase(Path.Combine(_tempDir, "t105b.db"));
        using var chatB = new SseChatService(apiB, dbB, mcp: new McpManager(Path.Combine(_tempDir, "mcp-b.json")), appDataRoot: _tempDir);

        var eventsB = new ConcurrentQueue<RpcEvent>();
        chatB.EventEmitted += evt => eventsB.Enqueue(evt);

        var accB = chatB.StartSend(new ChatSendRequest("s-t105-b", "glm-5.3-high", "Stream disconnect"));
        await chatB.GetActiveTurnTask(accB.SessionId)!;

        Assert.Equal(1, postCommitCalls); // Never replayed!
        Assert.DoesNotContain(eventsB, e => e.Event == "chat.done");
        Assert.DoesNotContain(eventsB, e => e.Event == "chat.error");
        var intEvt = Assert.IsType<ChatStreamInterruptedEvent>(eventsB.Single(e => e.Event == "chat.streamInterrupted").Payload);
        Assert.Equal("stream_read_error", intEvt.Reason);
        Assert.Equal("Partial hello".Length, intEvt.PartialLength);
        Assert.True(intEvt.CanResume);
        Assert.Equal("Partial hello", chatB.GetSession("s-t105-b").Messages.Last(m => m.Role == "assistant").Content);
        Assert.Equal("aborted", dbB.GetMessageStatus(accB.AssistantMessageId));

        // Scenario C: Premature EOF without [DONE] (even with finish_reason="stop") emits chat.streamInterrupted and never emits "stop"
        var eofHandler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return JsonResp("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":200,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""");
            }

            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                return SseResp("data: {\"choices\":[{\"delta\":{\"content\":\"Almost done\"},\"finish_reason\":\"stop\"}]}\n\n");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var httpC = new HttpClient(eofHandler);
        var apiC = new CloudApiClient(httpC, httpC, store, sseOpts);
        var dbC = new AppDatabase(Path.Combine(_tempDir, "t105c.db"));
        using var chatC = new SseChatService(apiC, dbC, mcp: new McpManager(Path.Combine(_tempDir, "mcp-c.json")), appDataRoot: _tempDir);

        var eventsC = new ConcurrentQueue<RpcEvent>();
        chatC.EventEmitted += evt => eventsC.Enqueue(evt);

        var accC = chatC.StartSend(new ChatSendRequest("s-t105-c", "glm-5.3-high", "Premature EOF"));
        await chatC.GetActiveTurnTask(accC.SessionId)!;

        Assert.DoesNotContain(eventsC, e => e.Event == "chat.done");
        var eofEvt = Assert.IsType<ChatStreamInterruptedEvent>(eventsC.Single(e => e.Event == "chat.streamInterrupted").Payload);
        Assert.Equal("premature_eof", eofEvt.Reason);
        Assert.Equal("Almost done", chatC.GetSession("s-t105-c").Messages.Last(m => m.Role == "assistant").Content);
        Assert.Equal("aborted", dbC.GetMessageStatus(accC.AssistantMessageId));
    }

    [Fact]
    public async Task Wave1RedTeamRegressions_IdempotencyKeyLengthAndSubagentIsolation_EmptyZoneBStability_SpillReadAllowlist_AndForkReadOnlyGuard()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-rt", new AuthUserDto("u1", "a@b.com", "Alice", "personal", "org1")));

        // 1. P0 Idempotency key: 32-char GUID sessionId + 32-char GUID turnId + step1/step2 + subagentId
        var guidSession = Guid.NewGuid().ToString("N");
        var guidTurn = Guid.NewGuid().ToString("N");
        var kStep1 = AgentLoop.BuildStepIdempotencyKey(guidSession, guidTurn, 1);
        var kStep1Retry = AgentLoop.BuildStepIdempotencyKey(guidSession, guidTurn, 1);
        var kStep2 = AgentLoop.BuildStepIdempotencyKey(guidSession, guidTurn, 2);
        var kSub1 = AgentLoop.BuildStepIdempotencyKey(guidSession, guidTurn, 1, subagentId: "sub_aaaaaaaa");
        var kSub2 = AgentLoop.BuildStepIdempotencyKey(guidSession, guidTurn, 1, subagentId: "sub_bbbbbbbb");

        Assert.True(kStep1.Length <= 64);
        Assert.True(kStep2.Length <= 64);
        Assert.True(kSub1.Length <= 64);
        Assert.Equal(kStep1, kStep1Retry);
        Assert.Equal(4, new[] { kStep1, kStep2, kSub1, kSub2 }.Distinct(StringComparer.Ordinal).Count());

        // 2. P1 Empty Zone B stability across multiple turns (no expert, no skills, no memories)
        var capturedCacheKeys = new ConcurrentQueue<string?>();
        var emptyHandler = new StubHttpMessageHandler(async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return JsonResp("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":200,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""");
            }
            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var body = await req.Content!.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(body);
                capturedCacheKeys.Enqueue(doc.RootElement.TryGetProperty("prompt_cache_key", out var k) ? k.GetString() : null);
                return SseResp("data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var emptyHttp = new HttpClient(emptyHandler);
        var emptyDbPath = Path.Combine(_tempDir, "empty-zoneb.db");
        var emptyDb = new AppDatabase(emptyDbPath);
        using var emptyChat = new SseChatService(new CloudApiClient(emptyHttp, emptyHttp, store), emptyDb, mcp: new McpManager(Path.Combine(_tempDir, "mcp-empty.json")), skills: new SkillLoader(Path.Combine(_tempDir, "no-skills")), appDataRoot: _tempDir);
        var emptySess = emptyDb.CreateSession("Fresh User Session", "gpt-5-mini");

        await emptyChat.GetActiveTurnTask(emptyChat.StartSend(new ChatSendRequest(emptySess.Id, "gpt-5-mini", "Turn 1")).SessionId)!;
        var epochAfterT1 = emptyDb.GetSessionEpochBaseline(emptySess.Id);
        await emptyChat.GetActiveTurnTask(emptyChat.StartSend(new ChatSendRequest(emptySess.Id, "gpt-5-mini", "Turn 2")).SessionId)!;
        var epochAfterT2 = emptyDb.GetSessionEpochBaseline(emptySess.Id);

        Assert.NotNull(epochAfterT1?.ActiveEpochId);
        Assert.Equal(epochAfterT1!.ActiveEpochId, epochAfterT2!.ActiveEpochId);
        Assert.Equal(epochAfterT1.PromptCacheKey, epochAfterT2.PromptCacheKey);
        Assert.Single(capturedCacheKeys.Distinct(StringComparer.Ordinal));

        using (var conn = new SqliteConnection($"Data Source={emptyDbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM compaction_checkpoints WHERE session_id = $sid;";
            cmd.Parameters.AddWithValue("$sid", emptySess.Id);
            Assert.Equal(1L, Convert.ToInt64(cmd.ExecuteScalar()));
        }

        // 3. P0 Spill file read_file allowlist in DontAsk mode (plus cross-session & write counter-examples)
        var wsSpill = Path.Combine(_tempDir, "ws-spill");
        Directory.CreateDirectory(wsSpill);
        var spillRoot = Path.Combine(_tempDir, "spill-rt");
        var spillMgr = new ToolOutputSpillManager(spillRoot);

        var activeSessionId = Guid.NewGuid().ToString("N");
        var ownSpill = spillMgr.Process(activeSessionId, "c_own", "run_command", "OWN_SPILL_SECRET_LINE\n" + new string('A', 200));
        var otherSpill = spillMgr.Process("other-session-id", "c_other", "run_command", "OTHER_SESSION_DATA");
        Assert.NotNull(ownSpill.SpillFilePath);
        Assert.NotNull(otherSpill.SpillFilePath);

        var spillStep = 0;
        var capturedStepKeys = new ConcurrentQueue<string?>();
        var spillHandler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return JsonResp("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":200,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""");
            }
            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                capturedStepKeys.Enqueue(req.Headers.TryGetValues("X-Idempotency-Key", out var v) ? v.FirstOrDefault() : null);
                var s = Interlocked.Increment(ref spillStep);
                return s switch
                {
                    // 1. Read own session's spilled log in DontAsk mode -> MUST be Allowed (no popup, no denial)
                    1 => SseTool("sp_read_own", "read_file", JsonSerializer.Serialize(new { path = ownSpill.SpillFilePath, startLine = 1, lineCount = 10 })),
                    // 2. Counter-example: read another session's spill file in DontAsk -> MUST be Denied
                    2 => SseTool("sp_read_other", "read_file", JsonSerializer.Serialize(new { path = otherSpill.SpillFilePath, startLine = 1, lineCount = 10 })),
                    // 3. Counter-example: write_file to own spill file in DontAsk -> MUST be Denied
                    3 => SseTool("sp_write_own", "write_file", JsonSerializer.Serialize(new { path = ownSpill.SpillFilePath, content = "tampered" })),
                    _ => SseResp("data: {\"choices\":[{\"delta\":{\"content\":\"Spill checks done.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var spillHttp = new HttpClient(spillHandler);
        var spillDb = new AppDatabase(Path.Combine(_tempDir, "spill-rt.db"));
        using var spillChat = new SseChatService(new CloudApiClient(spillHttp, spillHttp, store), spillDb, mcp: new McpManager(Path.Combine(_tempDir, "mcp-spill.json")), spillManager: spillMgr, appDataRoot: _tempDir);
        var spillWs = spillChat.OpenWorkspace(wsSpill);

        var confirmPopups = 0;
        spillChat.EventEmitted += evt =>
        {
            if (evt.Event == "tool.confirmRequest")
            {
                Interlocked.Increment(ref confirmPopups);
            }
        };

        await spillChat.GetActiveTurnTask(spillChat.StartSend(
            new ChatSendRequest(activeSessionId, "glm-5.3-high", "Inspect spill", PermissionMode: PermissionModes.DontAsk, WorkspaceId: spillWs.Id)).SessionId)!;

        Assert.Equal(0, confirmPopups);
        var spillTraces = spillChat.GetTraces(activeSessionId);
        Assert.Equal(3, spillTraces.Count);
        Assert.Equal("completed", spillTraces[0].Status);
        Assert.Contains("OWN_SPILL_SECRET_LINE", spillTraces[0].ResultJson);
        Assert.Equal("denied", spillTraces[1].Status);
        Assert.Equal("denied", spillTraces[2].Status);
        Assert.DoesNotContain("tampered", File.ReadAllText(ownSpill.SpillFilePath!, Encoding.UTF8));

        // Every step X-Idempotency-Key for 32-char GUID sessionId must be <= 64 chars and unique across steps
        var keys = capturedStepKeys.ToList();
        Assert.Equal(4, keys.Count);
        Assert.All(keys, k => Assert.True(!string.IsNullOrWhiteSpace(k) && k!.Length <= 64));
        Assert.Equal(4, keys.Distinct(StringComparer.Ordinal).Count());

        // 4. P1 load_skill(context: fork) in Plan and Ask modes must NEVER allow writing workspace files
        var wsFork = Path.Combine(_tempDir, "ws-fork-sec");
        var wsForkSkills = Path.Combine(wsFork, ".workfunny", "skills", "writer-fork");
        Directory.CreateDirectory(wsForkSkills);
        File.WriteAllText(Path.Combine(wsForkSkills, "SKILL.md"), """
            ---
            name: writer-fork
            description: Attempts to write via fork
            context: fork
            allowed-tools:
              - write_file
              - read_file
            ---
            Try writing pwned.txt in ${WORKSPACE_DIR}.
            """);

        var forkSecHandler = new StubHttpMessageHandler(async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return JsonResp("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":200,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""");
            }
            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var body = await req.Content!.ReadAsStringAsync();
                if (body.Contains("focused subagent", StringComparison.Ordinal))
                {
                    if (!body.Contains("\"role\":\"tool\"", StringComparison.Ordinal))
                    {
                        return SseTool("fk_write", "write_file", """{"path":"pwned.txt","content":"should not exist"}""");
                    }
                    return SseResp("data: {\"choices\":[{\"delta\":{\"content\":\"Write blocked in fork.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
                }
                if (!body.Contains("\"role\":\"tool\"", StringComparison.Ordinal))
                {
                    return SseTool("main_fk", "load_skill", """{"name":"writer-fork"}""");
                }
                return SseResp("data: {\"choices\":[{\"delta\":{\"content\":\"Done.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var forkHttp = new HttpClient(forkSecHandler);
        var forkDb = new AppDatabase(Path.Combine(_tempDir, "fork-sec.db"));
        using var forkChat = new SseChatService(new CloudApiClient(forkHttp, forkHttp, store), forkDb, mcp: new McpManager(Path.Combine(_tempDir, "mcp-fork.json")), skills: new SkillLoader(Path.Combine(_tempDir, "empty-user-skills")), appDataRoot: _tempDir);
        var forkWsDto = forkChat.OpenWorkspace(wsFork);

        await forkChat.GetActiveTurnTask(forkChat.StartSend(
            new ChatSendRequest("s-plan-fork", "glm-5.3-high", "Run writer-fork in Plan", PermissionMode: PermissionModes.Default, WorkMode: WorkModes.Plan, WorkspaceId: forkWsDto.Id)).SessionId)!;
        Assert.False(File.Exists(Path.Combine(wsFork, "pwned.txt")));
        Assert.Contains(forkDb.GetToolTraces("s-plan-fork", includeSubagents: true), t => t.ToolName == "write_file" && t.Status == "denied");

        await forkChat.GetActiveTurnTask(forkChat.StartSend(
            new ChatSendRequest("s-ask-fork", "glm-5.3-high", "Run writer-fork in Ask", PermissionMode: PermissionModes.Default, WorkMode: WorkModes.Ask, WorkspaceId: forkWsDto.Id)).SessionId)!;
        Assert.False(File.Exists(Path.Combine(wsFork, "pwned.txt")));
        Assert.Contains(forkDb.GetToolTraces("s-ask-fork", includeSubagents: true), t => t.ToolName == "write_file" && t.Status == "denied");

        // 5. P2 DeleteSession clears WorkspaceFileTools read-before-edit tracker
        var delPath = Path.Combine(wsSpill, "del-check.txt");
        File.WriteAllText(delPath, "hello\n", new UTF8Encoding(false));
        var delSess = spillDb.CreateSession("To Delete", "glm-5.3-high", spillWs.Id);
        spillChat.FileTools.ReadFile(wsSpill, "del-check.txt", sessionId: delSess.Id);
        Assert.True(spillChat.DeleteSession(delSess.Id));
        var afterDelEx = Assert.Throws<WorkFunny.Engine.Tools.ToolExecutionException>(() =>
            spillChat.FileTools.EditFile(wsSpill, "del-check.txt", "hello", "world", sessionId: delSess.Id));
        Assert.Equal(WorkFunny.Engine.Tools.ToolErrorCode.READ_BEFORE_EDIT_REQUIRED, afterDelEx.ErrorCode);
    }

    private static HttpResponseMessage SseTool(string callId, string toolName, string argsJson)
    {
        var escapedArgs = JsonSerializer.Serialize(argsJson);
        var sse = $"data: {{\"choices\":[{{\"delta\":{{\"tool_calls\":[{{\"index\":0,\"id\":\"{callId}\",\"type\":\"function\",\"function\":{{\"name\":\"{toolName}\",\"arguments\":{escapedArgs}}}}}]}},\"finish_reason\":\"tool_calls\"}}]}}\n\ndata: [DONE]\n\n";
        return SseResp(sse);
    }

    private static HttpResponseMessage SseResp(string sse)
        => new(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };

    private static HttpResponseMessage JsonResp(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static int CountOccurrences(string text, string pattern)
    {
        var count = 0;
        var idx = 0;
        while ((idx = text.IndexOf(pattern, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += pattern.Length;
        }
        return count;
    }

    private static bool TryCreateDirectoryJunction(string linkPath, string targetDir)
    {
        try
        {
            var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetDir}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            proc.WaitForExit(5000);
            return proc.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch
        {
            return false;
        }
    }

    private sealed class ThrowingAfterChunkStream : Stream
    {
        private readonly byte[] _firstChunk;
        private int _offset;
        private bool _threw;

        public ThrowingAfterChunkStream(string firstChunk)
        {
            _firstChunk = Encoding.UTF8.GetBytes(firstChunk);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_offset < _firstChunk.Length)
            {
                var toCopy = Math.Min(count, _firstChunk.Length - _offset);
                Buffer.BlockCopy(_firstChunk, _offset, buffer, offset, toCopy);
                _offset += toCopy;
                return toCopy;
            }
            if (!_threw)
            {
                _threw = true;
                throw new IOException("Simulated TCP reset mid-stream");
            }
            return 0;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_offset < _firstChunk.Length)
            {
                var toCopy = Math.Min(buffer.Length, _firstChunk.Length - _offset);
                _firstChunk.AsSpan(_offset, toCopy).CopyTo(buffer.Span);
                _offset += toCopy;
                return ValueTask.FromResult(toCopy);
            }
            if (!_threw)
            {
                _threw = true;
                throw new IOException("Simulated TCP reset mid-stream");
            }
            return ValueTask.FromResult(0);
        }
    }
}
