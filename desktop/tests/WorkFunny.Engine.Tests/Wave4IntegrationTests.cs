using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Diagnostics;
using WorkFunny.Engine.Rpc;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Tests;

public sealed class Wave4IntegrationTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_wave4_int_{Guid.NewGuid():N}");

    public Wave4IntegrationTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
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
    public async Task T4_01_SseChatService_LocalEgressProxy_AndRpcApproveDomain_EnforcesBlockThenAllowsSessionAndDisposes()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt_w4", new AuthUserDto("u_w4", "w4@example.com", "W4", "personal", "org_w4")));

        var wsDir = Path.Combine(_tempDir, "ws_w4");
        Directory.CreateDirectory(wsDir);

        // Start a real loopback HTTP upstream server that captures forwarded headers
        using var upstream = new LoopbackHttpStub();
        using var proxy = new LocalEgressProxy(
            defaultAllowedDomains: null,
            allowedPorts: [80, 443, upstream.Port],
            dnsResolver: (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Loopback]),
            allowLoopbackUpstreamForTest: true);

        var db = new AppDatabase(Path.Combine(_tempDir, "wave4.db"));
        var step = 0;

        // Clean Node child probe reading inherited $env:HTTP_PROXY injected by CommandTool via SseChatService
        await File.WriteAllTextAsync(
            Path.Combine(wsDir, "probe.mjs"),
            $$"""
            import http from 'node:http';
            const proxyUrl = new URL(process.env.HTTP_PROXY);
            const targetUrl = 'http://partner.api.test:{{upstream.Port}}/status';
            const auth = 'Basic ' + Buffer.from(`${decodeURIComponent(proxyUrl.username)}:${decodeURIComponent(proxyUrl.password)}`).toString('base64');
            const req = http.request({
              host: proxyUrl.hostname,
              port: Number(proxyUrl.port),
              method: 'GET',
              path: targetUrl,
              headers: { Host: new URL(targetUrl).host, 'Proxy-Authorization': auth },
            }, (res) => {
              let body = '';
              res.on('data', (c) => { body += c; });
              res.on('end', () => console.log(`STATUS=${res.statusCode} BODY=${body.trim()}`));
            });
            req.on('error', (err) => { console.error(err.message); process.exit(1); });
            req.end();
            """);
        const string probeCmd = "node probe.mjs";

        var events = new ConcurrentQueue<RpcEvent>();
        var blockedTcs = new TaskCompletionSource<SandboxEgressBlockedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var http = new HttpClient(new StubHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return JsonResp("""{"planCode":"pro","planName":"Pro","expiresAt":null,"creditsBalance":500,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""");
            }

            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/models")
            {
                return JsonResp("""{"data":[{"id":"gpt-5-mini","displayName":"Mini","creditMultiplier":1.0,"accessible":true}]}""");
            }

            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var reqBody = await req.Content!.ReadAsStringAsync(ct);
                if (reqBody.Contains("Extract durable non-secret", StringComparison.Ordinal))
                {
                    return SseTextResp("[]");
                }

                var current = Interlocked.Increment(ref step);
                if (current == 1)
                {
                    return SseToolCallResp("call_w4_blocked", "run_command", JsonSerializer.Serialize(new { command = probeCmd }));
                }
                if (current == 2)
                {
                    return SseTextResp("First probe was blocked as expected.");
                }
                if (current == 3)
                {
                    return SseToolCallResp("call_w4_allowed", "run_command", JsonSerializer.Serialize(new { command = probeCmd }));
                }
                return SseTextResp("Second probe succeeded after RPC approval.");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var cloudApi = new CloudApiClient(http, store);
        using var chat = new SseChatService(
            cloudApi,
            db: db,
            egressProxy: proxy,
            enableRestrictedTokenSandbox: true,
            appDataRoot: _tempDir);

        chat.EventEmitted += evt =>
        {
            events.Enqueue(evt);
            if (evt.Event == "sandbox.egressBlocked" && evt.Payload is SandboxEgressBlockedEvent blocked)
            {
                blockedTcs.TrySetResult(blocked);
            }
        };

        var ws = chat.OpenWorkspace(wsDir);
        var rpc = new RpcDispatcher(store, cloudApi, chat, http, logger: new LocalDiagnosticLogger(Path.Combine(_tempDir, "logs")));

        // 1. Verify sandbox.status reflects active proxy endpoint
        var statusResp = await rpc.DispatchAsync(new RpcRequest("req", "r_status", "sandbox.status"), CancellationToken.None);
        Assert.True(statusResp.Ok);
        var statusDto = JsonSerializer.Deserialize<SandboxStatusDto>(
            JsonSerializer.Serialize(statusResp.Data, RpcJsonOptions.Default),
            RpcJsonOptions.Default)!;
        Assert.True(statusDto.ProxyRunning);
        Assert.Equal($"127.0.0.1:{proxy.Port}", statusDto.ProxyListenEndpoint);

        // 2. Turn 1: blocked egress emits sandbox.egressBlocked with real SessionId & Host
        var acc1 = chat.StartSend(new ChatSendRequest("s_w4", "gpt-5-mini", "Probe partner API", WorkspaceId: ws.Id, PermissionMode: PermissionModes.AutoExecute));
        await chat.GetActiveTurnTask(acc1.SessionId)!.WaitAsync(TimeSpan.FromSeconds(90));

        var blockedEvt = await blockedTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal("s_w4", blockedEvt.SessionId);
        Assert.Equal("partner.api.test", blockedEvt.Host);
        Assert.Equal(upstream.Port, blockedEvt.Port);
        Assert.Equal("GET", blockedEvt.Method);
        Assert.Equal(0, upstream.RequestCount);

        var traces1 = chat.GetTraces("s_w4");
        Assert.Contains(traces1, t => t.ResultJson is not null && t.ResultJson.Contains("STATUS=403", StringComparison.Ordinal));

        // 3. Approve domain via RpcDispatcher sandbox.approveEgressDomain
        var approveResp = await rpc.DispatchAsync(
            new RpcRequest(
                "req",
                "r_approve",
                "sandbox.approveEgressDomain",
                JsonDocument.Parse(JsonSerializer.Serialize(new { host = "partner.api.test", sessionId = "s_w4" })).RootElement),
            CancellationToken.None);
        Assert.True(approveResp.Ok);
        var approvedStatus = JsonSerializer.Deserialize<SandboxStatusDto>(
            JsonSerializer.Serialize(approveResp.Data, RpcJsonOptions.Default),
            RpcJsonOptions.Default)!;
        Assert.Contains("partner.api.test", approvedStatus.SessionAllowedDomains, StringComparer.OrdinalIgnoreCase);

        // Cross-session isolation negative check: unrelated session still blocked
        Assert.False(proxy.IsDomainAllowed("s_other", "partner.api.test"));

        // 4. Turn 2: retried request passes through proxy, hits loopback upstream, strips Proxy-Authorization
        var acc2 = chat.StartSend(new ChatSendRequest("s_w4", "gpt-5-mini", "Retry probe", WorkspaceId: ws.Id, PermissionMode: PermissionModes.AutoExecute));
        await chat.GetActiveTurnTask(acc2.SessionId)!.WaitAsync(TimeSpan.FromSeconds(90));

        Assert.Equal(1, upstream.RequestCount);
        Assert.DoesNotContain("Proxy-Authorization", upstream.LastCapturedRequest, StringComparison.OrdinalIgnoreCase);
        var traces2 = chat.GetTraces("s_w4");
        Assert.Contains(traces2, t => t.ResultJson is not null && t.ResultJson.Contains("STATUS=200 BODY=UPSTREAM_OK", StringComparison.Ordinal));

        // 5. Verify BackgroundProcessManager receives SandboxOptions + proxy + restricted token when enabled
        var bgStart = await chat.BackgroundProcesses.StartAsync(new BackgroundStartRequest(
            Command: "Write-Output \"BG_PROXY=$($env:HTTP_PROXY.Length -gt 0)\"; Start-Sleep -Seconds 15",
            WorkspaceRoot: wsDir,
            ReadyPattern: "BG_PROXY=",
            ReadyTimeoutMs: 20000,
            SandboxOptions: chat.GetSandboxOptionsForSession("s_w4")));
        try
        {
            Assert.True(bgStart.Ready);
            Assert.Contains("BG_PROXY=True", bgStart.InitialOutput, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(bgStart.SandboxDiagnostic);
            Assert.True(bgStart.SandboxDiagnostic!.EgressProxyInjected);
            if (OperatingSystem.IsWindows())
            {
                Assert.True(bgStart.SandboxDiagnostic.SandboxRequested);
                Assert.True(bgStart.SandboxDiagnostic.JobObjectAttached);
            }
        }
        finally
        {
            await chat.BackgroundProcesses.StopAsync(bgStart.ProcessId);
        }

        // 6. Session deletion clears allowlist; SseChatService.Dispose stops proxy
        Assert.True(chat.DeleteSession("s_w4"));
        Assert.False(proxy.IsDomainAllowed("s_w4", "partner.api.test"));

        chat.Dispose();
        Assert.False(proxy.IsRunning);
    }

    private static HttpResponseMessage JsonResp(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private static HttpResponseMessage SseTextResp(string text)
    {
        var payload = new
        {
            choices = new[]
            {
                new { delta = new { content = text }, finish_reason = "stop" }
            }
        };
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"data: {JsonSerializer.Serialize(payload)}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
        };
    }

    private static HttpResponseMessage SseToolCallResp(string callId, string toolName, string argsJson)
    {
        var payload = new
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
        };
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"data: {JsonSerializer.Serialize(payload)}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
        };
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _fn;

        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) => _fn = fn;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _fn(request, cancellationToken);
    }

    private sealed class LoopbackHttpStub : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private int _requestCount;
        private string _lastCapturedRequest = string.Empty;

        public LoopbackHttpStub()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(AcceptAsync);
        }

        public int Port { get; }
        public int RequestCount => Volatile.Read(ref _requestCount);
        public string LastCapturedRequest => Volatile.Read(ref _lastCapturedRequest);

        private async Task AcceptAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                    using (var stream = client.GetStream())
                    {
                        var buf = new byte[8192];
                        var read = await stream.ReadAsync(buf, _cts.Token).ConfigureAwait(false);
                        if (read > 0)
                        {
                            Interlocked.Increment(ref _requestCount);
                            Volatile.Write(ref _lastCapturedRequest, Encoding.ASCII.GetString(buf, 0, read));
                            const string body = "UPSTREAM_OK";
                            var resp =
                                $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
                            var bytes = Encoding.ASCII.GetBytes(resp);
                            await stream.WriteAsync(bytes, _cts.Token).ConfigureAwait(false);
                        }
                    }
                });
            }
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch { }
            try { _listener.Stop(); } catch { }
            try { _acceptLoop.Wait(TimeSpan.FromSeconds(1)); } catch { }
            _cts.Dispose();
        }
    }
}
