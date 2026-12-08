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

namespace WorkFunny.Engine.Tests;

public sealed class SseChatServiceAndRpcTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_rpc_test_{Guid.NewGuid():N}");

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
    public async Task ChatSend_StreamsDeltasDoneAndRefreshesBilling()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-1", new AuthUserDto("u1", "a@b.com", "Bob", "personal", "org1")));

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var sse = "data: {\"choices\":[{\"delta\":{\"content\":\"Hi\"}}]}\n\ndata: {\"choices\":[{\"delta\":{\"content\":\"!\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                };
            }

            if (req.RequestUri.AbsolutePath == "/api/billing/summary")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":198,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, store);
        var db = new WorkFunny.Engine.Storage.AppDatabase(Path.Combine(_tempDir, "test1.db"));
        using var chat = new SseChatService(api, db, mcp: new WorkFunny.Engine.Extensions.McpManager(Path.Combine(_tempDir, "mcp.json")), appDataRoot: _tempDir);
        var dispatcher = new RpcDispatcher(store, api, chat, logger: new LocalDiagnosticLogger(Path.Combine(_tempDir, "logs")));

        var events = new ConcurrentQueue<RpcEvent>();
        chat.EventEmitted += evt => events.Enqueue(evt);

        var sendResp = await dispatcher.DispatchAsync(new RpcRequest(
            "req",
            "1",
            "chat.send",
            JsonSerializer.SerializeToElement(new ChatSendRequest("s1", "glm-5.3-high", "Hello"), RpcJsonOptions.Default)));

        Assert.True(sendResp.Ok);
        var accepted = Assert.IsType<ChatSendAcceptedDto>(sendResp.Data);

        var task = chat.GetActiveTurnTask(accepted.SessionId);
        if (task is not null)
        {
            await task;
        }

        var eventNames = events.Select(e => e.Event).ToList();
        Assert.Contains("chat.delta", eventNames);
        Assert.Contains("chat.done", eventNames);
        Assert.Contains("billing.updated", eventNames);

        var session = chat.GetSession("s1");
        Assert.Equal(2, session.Messages.Count);
        Assert.Equal("Hi!", session.Messages[1].Content);
        Assert.False(session.Messages[1].IsStreaming);
    }

    [Fact]
    public async Task ChatSend_On402InsufficientCredits_EmitsErrorAndBillingUpdated()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-1", new AuthUserDto("u1", "a@b.com", "Bob", "personal", "org1")));

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                return new HttpResponseMessage(HttpStatusCode.PaymentRequired)
                {
                    Content = new StringContent("""{"error":{"code":"INSUFFICIENT_CREDITS","message":"No credits"}}""", Encoding.UTF8, "application/json")
                };
            }

            if (req.RequestUri.AbsolutePath == "/api/billing/summary")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":0,"checkedInToday":true,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, store);
        var db = new WorkFunny.Engine.Storage.AppDatabase(Path.Combine(_tempDir, "test2.db"));
        using var chat = new SseChatService(api, db, mcp: new WorkFunny.Engine.Extensions.McpManager(Path.Combine(_tempDir, "mcp.json")), appDataRoot: _tempDir);

        var events = new ConcurrentQueue<RpcEvent>();
        chat.EventEmitted += evt => events.Enqueue(evt);

        var accepted = chat.StartSend(new ChatSendRequest("s2", "glm-5.3-high", "Hello"));
        var task = chat.GetActiveTurnTask(accepted.SessionId);
        if (task is not null)
        {
            await task;
        }

        var errorEvt = events.FirstOrDefault(e => e.Event == "chat.error");
        Assert.NotNull(errorEvt);
        var errPayload = Assert.IsType<ChatErrorEvent>(errorEvt.Payload);
        Assert.Equal("INSUFFICIENT_CREDITS", errPayload.Code);

        Assert.Contains(events, e => e.Event == "billing.updated");
    }

    [Fact]
    public async Task RpcDispatcher_HandlesSettingsAuthAndErrors()
    {
        var store = new DpapiTokenStore(_tempDir);
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound)));
        var api = new CloudApiClient(http, store);
        var db = new WorkFunny.Engine.Storage.AppDatabase(Path.Combine(_tempDir, "test3.db"));
        using var chat = new SseChatService(api, db, mcp: new WorkFunny.Engine.Extensions.McpManager(Path.Combine(_tempDir, "mcp.json")), appDataRoot: _tempDir);
        var dispatcher = new RpcDispatcher(store, api, chat, logger: new LocalDiagnosticLogger(Path.Combine(_tempDir, "logs")));

        var getRes = await dispatcher.DispatchAsync(new RpcRequest("req", "r1", "app.getSettings"));
        Assert.True(getRes.Ok);
        var settings = Assert.IsType<AppSettings>(getRes.Data);
        Assert.Equal(ThemeNames.WarmJade, settings.Theme);

        var saveJson = await dispatcher.DispatchJsonAsync("""{"type":"req","id":"r2","method":"app.saveSettings","params":{"theme":"obsidian-jade"}}""");
        using var saveDoc = JsonDocument.Parse(saveJson);
        Assert.True(saveDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("obsidian-jade", saveDoc.RootElement.GetProperty("data").GetProperty("theme").GetString());

        var unknownRes = await dispatcher.DispatchAsync(new RpcRequest("req", "r3", "unknown.method"));
        Assert.False(unknownRes.Ok);
        Assert.Equal("METHOD_NOT_FOUND", unknownRes.Error?.Code);

        var parseErrJson = await dispatcher.DispatchJsonAsync("{not-json");
        using var parseDoc = JsonDocument.Parse(parseErrJson);
        Assert.False(parseDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("PARSE_ERROR", parseDoc.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task ChatAbort_CancelsActiveStreamAndEmitsAbortedDone()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-1", new AuthUserDto("u1", "a@b.com", "Bob", "personal", "org1")));

        var streamStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                streamStarted.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, store);
        var db = new WorkFunny.Engine.Storage.AppDatabase(Path.Combine(_tempDir, "test2.db"));
        using var chat = new SseChatService(api, db, mcp: new WorkFunny.Engine.Extensions.McpManager(Path.Combine(_tempDir, "mcp.json")), appDataRoot: _tempDir);

        var events = new ConcurrentQueue<RpcEvent>();
        chat.EventEmitted += evt => events.Enqueue(evt);

        var accepted = chat.StartSend(new ChatSendRequest("s-abort", "glm-5.3-high", "Long prompt"));
        await streamStarted.Task;

        var aborted = chat.Abort("s-abort", accepted.TurnId);
        Assert.True(aborted);

        var task = chat.GetActiveTurnTask("s-abort");
        if (task is not null)
        {
            await task;
        }

        var doneEvt = events.FirstOrDefault(e => e.Event == "chat.done");
        Assert.NotNull(doneEvt);
        var payload = Assert.IsType<ChatDoneEvent>(doneEvt.Payload);
        Assert.Equal("aborted", payload.FinishReason);
    }

    [Fact]
    public void CreateSession_TemporaryFlagClearsActiveWorkspaceAndPreservesTemporaryKind()
    {
        var store = new DpapiTokenStore(_tempDir);
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound)));
        var api = new CloudApiClient(http, store);
        var db = new WorkFunny.Engine.Storage.AppDatabase(Path.Combine(_tempDir, "test_ws.db"));
        var wsDir = Path.Combine(_tempDir, "proj");
        Directory.CreateDirectory(wsDir);
        using var chat = new SseChatService(api, db, mcp: new WorkFunny.Engine.Extensions.McpManager(Path.Combine(_tempDir, "mcp.json")), appDataRoot: _tempDir);
        var ws = chat.OpenWorkspace(wsDir);

        var boundSession = chat.CreateSession(new ChatCreateSessionRequest("Workspace Chat"));
        Assert.Equal(ws.Id, boundSession.WorkspaceId);
        Assert.Equal("chat", boundSession.SessionKind);

        var tempSession = chat.CreateSession(new ChatCreateSessionRequest("Temp Chat", Temporary: true));
        Assert.Null(tempSession.WorkspaceId);
        Assert.Equal("temporary", tempSession.SessionKind);

        var listed = chat.ListSessions();
        Assert.Contains(listed, s => s.Id == boundSession.Id && s.WorkspaceId == ws.Id);
        Assert.Contains(listed, s => s.Id == tempSession.Id && s.WorkspaceId is null && s.SessionKind == "temporary");
    }
}
