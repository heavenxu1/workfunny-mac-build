using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Tests;

public sealed class WebSearchAndBrowserTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_web_browser_test_{Guid.NewGuid():N}");

    public WebSearchAndBrowserTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(handler(request));
        }
    }

    private sealed class MockBrowserBridge : IBrowserBridge
    {
        public string CurrentUrl { get; set; } = "https://example.com";
        public string PageTitle { get; set; } = "Example Page";
        public string AxTreeJson { get; set; } = "{}";
        public string ExtractPayload { get; set; } = string.Empty;
        public byte[] ScreenshotBytes { get; set; } = CreateMinimalPngBytes(640, 480);
        public string? RedirectToUrl { get; set; }
        public int NavigateCalls { get; private set; }
        public int SnapshotReads { get; private set; }
        public int ExtractReads { get; private set; }
        public int ScreenshotReads { get; private set; }
        public int FocusCalls { get; private set; }
        public List<(int BackendDomNodeId, string Action, string? Value)> Actions { get; } = [];

        public Task NavigateAsync(string url, string? waitUntil, CancellationToken ct)
        {
            NavigateCalls++;
            CurrentUrl = string.IsNullOrWhiteSpace(RedirectToUrl) ? url : RedirectToUrl;
            return Task.CompletedTask;
        }

        public Task<string> GetCurrentUrlAsync(CancellationToken ct) => Task.FromResult(CurrentUrl);
        public Task<string> GetPageTitleAsync(CancellationToken ct) => Task.FromResult(PageTitle);
        public Task<string> GetRawAccessibilityTreeJsonAsync(CancellationToken ct)
        {
            SnapshotReads++;
            return Task.FromResult(AxTreeJson);
        }

        public Task ActByBackendNodeIdAsync(int backendDomNodeId, string action, string? value, CancellationToken ct)
        {
            Actions.Add((backendDomNodeId, action, value));
            return Task.CompletedTask;
        }

        public Task<string> ExtractContentAsync(string mode, string? selector, CancellationToken ct)
            => Task.FromResult(ExtractPayload);

        public Task<byte[]> CaptureScreenshotPngAsync(bool fullPage, CancellationToken ct)
            => Task.FromResult(ScreenshotBytes);

        public Task FocusBrowserPaneAsync(string reason, string instructions, CancellationToken ct)
        {
            FocusCalls++;
            return Task.CompletedTask;
        }
    }

    private static byte[] CreateMinimalPngBytes(int width, int height)
    {
        var bytes = new byte[24];
        bytes[0] = 0x89;
        bytes[1] = 0x50;
        bytes[2] = 0x4E;
        bytes[3] = 0x47;
        bytes[4] = 0x0D;
        bytes[5] = 0x0A;
        bytes[6] = 0x1A;
        bytes[7] = 0x0A;
        bytes[12] = (byte)'I';
        bytes[13] = (byte)'H';
        bytes[14] = (byte)'D';
        bytes[15] = (byte)'R';
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16, 4), width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20, 4), height);
        return bytes;
    }

    [Fact]
    public async Task WebSearchTool_FormatsResults_AndSurfaces503ProviderNotConfigured()
    {
        var successPayload = JsonSerializer.Serialize(new WebSearchResponseDto(
            [
                new WebSearchResultItemDto("WorkFunny Docs", "https://docs.workfunny.example/guide", "docs.workfunny.example", "2026-11-20", "Guide snippet")
            ],
            "bocha",
            0.1m));

        var okHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(successPayload, Encoding.UTF8, "application/json")
        });
        using var okHttp = new HttpClient(okHandler);
        var tool = new WebSearchTool(okHttp, _ => Task.FromResult(("https://api.workfunny.test", (string?)"jwt-token-123")));

        var okRes = await tool.SearchAsync("WorkFunny guide", maxResults: 3);
        Assert.Equal("bocha", okRes.Response.Provider);
        Assert.Single(okRes.Response.Results);
        Assert.Contains("WorkFunny Docs", okRes.FormattedText, StringComparison.Ordinal);
        Assert.Contains("https://docs.workfunny.example/guide", okRes.FormattedText, StringComparison.Ordinal);
        Assert.Equal("Bearer", okHandler.LastRequest?.Headers.Authorization?.Scheme);
        Assert.Equal("jwt-token-123", okHandler.LastRequest?.Headers.Authorization?.Parameter);

        // Counter-example: 503 SEARCH_PROVIDER_NOT_CONFIGURED must surface clearly without swallowing
        var errHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent(
                "{\"status\":503,\"code\":\"SEARCH_PROVIDER_NOT_CONFIGURED\",\"message\":\"Web search provider is not configured on the server.\"}",
                Encoding.UTF8,
                "application/json")
        });
        using var errHttp = new HttpClient(errHandler);
        var errTool = new WebSearchTool(errHttp, _ => Task.FromResult(("https://api.workfunny.test", (string?)"jwt-token-123")));

        var ex = await Assert.ThrowsAsync<ToolExecutionException>(() => errTool.SearchAsync("latest ai news"));
        Assert.False(ex.Retryable);
        Assert.Contains("SEARCH_PROVIDER_NOT_CONFIGURED", ex.Summary, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://127.0.0.1/admin")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://10.0.0.1/internal")]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData("javascript:alert(1)")]
    [InlineData("edge://settings")]
    public async Task BrowserNavigate_BlocksSsrfAndDangerousSchemes_BeforeTouchingBridge(string blockedUrl)
    {
        var bridge = new MockBrowserBridge();
        var svc = new BrowserAutomationService(
            bridge,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

        var ex = await Assert.ThrowsAsync<ToolExecutionException>(() => svc.NavigateAsync(blockedUrl));
        Assert.Equal(ToolErrorCode.PERMISSION_DENIED, ex.ErrorCode);
        Assert.False(ex.Retryable);
        Assert.Equal(0, bridge.NavigateCalls);
    }

    [Fact]
    public async Task BrowserSnapshotAndAct_CompressesAxTreeToCompactRefs_AndMapsBackendNodeIds()
    {
        var bridge = new MockBrowserBridge
        {
            CurrentUrl = "https://portal.example.com/login",
            PageTitle = "Portal Login",
            AxTreeJson = """
                {
                  "nodes": [
                    { "nodeId": "1", "role": { "value": "RootWebArea" }, "name": { "value": "Portal Login" }, "childIds": ["2", "3", "4", "5", "6", "7"] },
                    { "nodeId": "2", "ignored": true, "role": { "value": "generic" }, "name": { "value": "Hidden Ignored" }, "backendDOMNodeId": 10 },
                    { "nodeId": "3", "role": { "value": "generic" }, "name": { "value": "" }, "backendDOMNodeId": 11 },
                    { "nodeId": "4", "role": { "value": "heading" }, "name": { "value": "标题" }, "backendDOMNodeId": 101 },
                    { "nodeId": "5", "role": { "value": "textbox" }, "name": { "value": "用户名" }, "backendDOMNodeId": 102 },
                    { "nodeId": "6", "role": { "value": "button" }, "name": { "value": "提交" }, "backendDOMNodeId": 103, "childIds": ["6a"] },
                    { "nodeId": "6a", "role": { "value": "StaticText" }, "name": { "value": "提交" }, "backendDOMNodeId": 104 },
                    {
                      "nodeId": "7",
                      "role": { "value": "button" },
                      "name": { "value": "Invisible Button" },
                      "backendDOMNodeId": 105,
                      "properties": [ { "name": "hidden", "value": { "value": true } } ]
                    }
                  ]
                }
                """
        };

        var svc = new BrowserAutomationService(
            bridge,
            dnsResolver: (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));
        var snap = await svc.SnapshotAsync();

        Assert.Equal(3, snap.ReturnedNodes);
        Assert.Equal(8, snap.TotalNodesBeforeCompression);
        Assert.Contains("[e1] heading \"标题\"", snap.SnapshotText, StringComparison.Ordinal);
        Assert.Contains("[e2] textbox \"用户名\"", snap.SnapshotText, StringComparison.Ordinal);
        Assert.Contains("[e3] button \"提交\"", snap.SnapshotText, StringComparison.Ordinal);
        Assert.DoesNotContain("Hidden Ignored", snap.SnapshotText, StringComparison.Ordinal);
        Assert.DoesNotContain("Invisible Button", snap.SnapshotText, StringComparison.Ordinal);

        await svc.FillFormAsync([new BrowserFillField("e2", "alice")]);
        await svc.ActAsync("e3", "click");

        Assert.Equal(2, bridge.Actions.Count);
        Assert.Equal((102, "type", "alice"), bridge.Actions[0]);
        Assert.Equal((103, "click", null), bridge.Actions[1]);

        var staleEx = await Assert.ThrowsAsync<ToolExecutionException>(() => svc.ActAsync("e999", "click"));
        Assert.Equal(ToolErrorCode.TARGET_NOT_FOUND, staleEx.ErrorCode);
    }

    [Fact]
    public async Task BrowserExtractAndScreenshot_FormatsTableCsvAndMarkdown_AndSavesPng()
    {
        var bridge = new MockBrowserBridge
        {
            CurrentUrl = "https://data.example.com/report",
            ExtractPayload = """
                <table>
                  <tr><th>Name</th><th>Note, Extra</th></tr>
                  <tr><td>Alpha "1"</td><td>100</td></tr>
                  <tr><td>Beta</td><td>200</td></tr>
                </table>
                """
        };
        var svc = new BrowserAutomationService(
            bridge,
            dnsResolver: (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

        var csvRes = await svc.ExtractAsync("table_csv");
        Assert.Equal(3, csvRes.RowCount);
        Assert.Contains("Name,\"Note, Extra\"", csvRes.Content, StringComparison.Ordinal);
        Assert.Contains("\"Alpha \"\"1\"\"\",100", csvRes.Content, StringComparison.Ordinal);

        var mdRes = await svc.ExtractAsync("markdown");
        Assert.Contains("| Name | Note, Extra |", mdRes.Content, StringComparison.Ordinal);
        Assert.Contains("| --- | --- |", mdRes.Content, StringComparison.Ordinal);

        var shotRes = await svc.ScreenshotAsync(_tempDir, fullPage: true);
        Assert.True(File.Exists(shotRes.FilePath));
        Assert.Equal(24, shotRes.SizeBytes);
        Assert.Equal(640, shotRes.Width);
        Assert.Equal(480, shotRes.Height);
    }

    [Fact]
    public async Task BrowserHandoff_SupportsInteractiveResume_AndFailsClosedInNonInteractiveMode()
    {
        var bridge = new MockBrowserBridge { CurrentUrl = "https://auth.example.com/login" };
        var svc = new BrowserAutomationService(
            bridge,
            dnsResolver: (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

        var nonInteractiveEx = await Assert.ThrowsAsync<ToolExecutionException>(() =>
            svc.HandoffAsync("s1", "t1", "Login required", "Please sign in", nonInteractive: true));
        Assert.Equal(ToolErrorCode.PERMISSION_DENIED, nonInteractiveEx.ErrorCode);
        Assert.False(nonInteractiveEx.Retryable);
        Assert.Equal(0, bridge.FocusCalls);

        BrowserHandoffRequestEvent? emitted = null;
        svc.EventEmitted += evt =>
        {
            if (evt.Event == "browser.handoffRequested" && evt.Payload is BrowserHandoffRequestEvent req)
            {
                emitted = req;
            }
        };

        var handoffTask = svc.HandoffAsync("s1", "t1", "CAPTCHA gate", "Complete verification", nonInteractive: false);
        Assert.NotNull(emitted);
        Assert.Equal(1, bridge.FocusCalls);
        Assert.True(svc.CompleteHandoff(emitted!.RequestId, completed: true, userNote: "Done"));

        var result = await handoffTask;
        Assert.True(result.Completed);
        Assert.Equal("Done", result.UserNote);
        Assert.Equal(0, svc.PendingHandoffCount);
    }

    [Fact]
    public async Task AskUserQuestionBroker_ConcurrentFifoQueue_CancellationCleanup_AndNonInteractiveFailClosed()
    {
        var broker = new AskUserQuestionBroker();
        var emitted = new List<UserQuestionRequestEvent>();
        var gate = new object();
        broker.EventEmitted += evt =>
        {
            if (evt.Event == "chat.userQuestionRequest" && evt.Payload is UserQuestionRequestEvent req)
            {
                lock (gate)
                {
                    emitted.Add(req);
                }
            }
        };

        // 1. Fail-closed immediately in nonInteractive and dont_ask modes
        var nonIntEx = await Assert.ThrowsAsync<ToolExecutionException>(() =>
            broker.AskAsync("s1", "t1", [new UserQuestionItem("q1", "Choose option")], PermissionModes.Default, nonInteractive: true));
        Assert.Equal(ToolErrorCode.PERMISSION_DENIED, nonIntEx.ErrorCode);

        var dontAskEx = await Assert.ThrowsAsync<ToolExecutionException>(() =>
            broker.AskAsync("s1", "t1", [new UserQuestionItem("q1", "Choose option")], PermissionModes.DontAsk, nonInteractive: false));
        Assert.Equal(ToolErrorCode.PERMISSION_DENIED, dontAskEx.ErrorCode);
        Assert.Empty(emitted);

        // 2. 3 parallel questions resolved in FIFO order without overwriting or deadlock
        var t1 = broker.AskAsync("s1", "t1", [new UserQuestionItem("q1", "First?")]);
        var t2 = broker.AskAsync("s1", "t1", [new UserQuestionItem("q2", "Second?")]);
        var t3 = broker.AskAsync("s1", "t1", [new UserQuestionItem("q3", "Third?")]);

        Assert.Equal(3, emitted.Count);
        Assert.Equal(3, broker.PendingCount);
        Assert.Equal(emitted.Select(e => e.RequestId).ToArray(), broker.GetPendingRequestIds());

        Assert.True(broker.SubmitAnswer(new UserQuestionAnswerRequest(
            emitted[0].RequestId,
            Answers: new Dictionary<string, IReadOnlyList<string>> { ["q1"] = ["A"] })));
        Assert.True(broker.SubmitAnswer(new UserQuestionAnswerRequest(
            emitted[1].RequestId,
            Answers: new Dictionary<string, IReadOnlyList<string>> { ["q2"] = ["B"] })));
        Assert.True(broker.SubmitAnswer(new UserQuestionAnswerRequest(
            emitted[2].RequestId,
            Answers: new Dictionary<string, IReadOnlyList<string>> { ["q3"] = ["C"] })));

        var answers = await Task.WhenAll(t1, t2, t3);
        Assert.Equal("A", answers[0].Answers["q1"][0]);
        Assert.Equal("B", answers[1].Answers["q2"][0]);
        Assert.Equal("C", answers[2].Answers["q3"][0]);
        Assert.Equal(0, broker.PendingCount);

        // 3. CancellationToken cleanup leaves zero leaked pending entries
        using var cts = new CancellationTokenSource();
        var cancelledTask = broker.AskAsync("s1", "t1", [new UserQuestionItem("q4", "Cancelled?")], ct: cts.Token);
        Assert.Equal(1, broker.PendingCount);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledTask);
        Assert.Equal(0, broker.PendingCount);
    }

    [Fact]
    public async Task BrowserAutomation_BlocksRedirectToLoopback_AndRefusesSubsequentSnapshotExtractScreenshot()
    {
        var bridge = new MockBrowserBridge
        {
            RedirectToUrl = "http://127.0.0.1:8080/internal-admin",
            AxTreeJson = """{"nodes":[{"nodeId":"1","backendDOMNodeId":10,"role":{"value":"button"},"name":{"value":"Delete All"}}]}""",
            ExtractPayload = "SECRET_INTERNAL_PAYLOAD"
        };
        var svc = new BrowserAutomationService(
            bridge,
            dnsResolver: (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

        var navEx = await Assert.ThrowsAsync<ToolExecutionException>(() => svc.NavigateAsync("https://public.example.com/start"));
        Assert.Equal(ToolErrorCode.PERMISSION_DENIED, navEx.ErrorCode);

        var snapEx = await Assert.ThrowsAsync<ToolExecutionException>(() => svc.SnapshotAsync());
        Assert.Equal(ToolErrorCode.PERMISSION_DENIED, snapEx.ErrorCode);
        Assert.Equal(0, bridge.SnapshotReads);

        var extEx = await Assert.ThrowsAsync<ToolExecutionException>(() => svc.ExtractAsync("markdown"));
        Assert.Equal(ToolErrorCode.PERMISSION_DENIED, extEx.ErrorCode);

        var shotEx = await Assert.ThrowsAsync<ToolExecutionException>(() => svc.ScreenshotAsync(_tempDir));
        Assert.Equal(ToolErrorCode.PERMISSION_DENIED, shotEx.ErrorCode);

        // Navigating to a safe non-redirected page clears the blocked state cleanly
        bridge.RedirectToUrl = null;
        var okNav = await svc.NavigateAsync("https://public.example.com/clean");
        Assert.Equal("https://public.example.com/clean", okNav.Url);
        var cleanSnap = await svc.SnapshotAsync();
        Assert.Equal(1, bridge.SnapshotReads);
        Assert.Single(cleanSnap.Nodes);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8080/internal", false, false, false)]
    [InlineData("http://169.254.169.254/latest/meta-data/", false, false, false)]
    [InlineData("file:///C:/Windows/win.ini", false, false, false)]
    [InlineData("javascript:alert(1)", false, false, false)]
    [InlineData("http://intranet.corp/panel", false, false, false)]
    [InlineData("about:blank", false, false, false)]
    [InlineData("about:blank", true, false, true)]
    [InlineData("https://public.example.com/page", false, false, true)]
    public void NavigationValidator_BlocksRedirectsInternalFramesAndDangerousSchemes(
        string url,
        bool allowAboutBlank,
        bool allowAboutSrcdoc,
        bool expectedAllowed)
    {
        var allowed = WebFetchTool.ValidateNavigationTargetSync(
            url,
            out var reason,
            syncDnsResolver: host => host.Equals("intranet.corp", StringComparison.OrdinalIgnoreCase)
                ? [IPAddress.Parse("10.0.0.12")]
                : [IPAddress.Parse("93.184.216.34")],
            allowAboutBlank: allowAboutBlank,
            allowAboutSrcdoc: allowAboutSrcdoc);

        Assert.Equal(expectedAllowed, allowed);
        if (!expectedAllowed)
        {
            Assert.False(string.IsNullOrWhiteSpace(reason));
        }
    }

    [Theory]
    [InlineData("::127.0.0.1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("::ffff:0:127.0.0.1", true)]
    [InlineData("64:ff9b::169.254.169.254", true)]
    [InlineData("64:ff9b:1::10.0.0.1", true)]
    [InlineData("2002:7f00:0001::", true)]
    [InlineData("2001::1", true)]
    [InlineData("2001:2::1", true)]
    [InlineData("fe80::1%12", true)]
    [InlineData("2606:2800:220:1:248:1893:25c8:1946", false)]
    public void IsBlockedIpAddress_BlocksIpv6TransitionalEmbeddedAndScopedRanges(string ipLiteral, bool expectedBlocked)
    {
        var ip = IPAddress.Parse(ipLiteral);
        Assert.Equal(expectedBlocked, WebFetchTool.IsBlockedIpAddress(ip));
    }

    [Theory]
    [InlineData("http://localhost./admin")]
    [InlineData("http://api.localhost./v1")]
    [InlineData("http://metadata.goog./computeMetadata/v1/")]
    [InlineData("https://[::127.0.0.1]/")]
    [InlineData("https://[64:ff9b::169.254.169.254]/")]
    [InlineData("https://[2002:7f00:0001::]/")]
    public async Task SsrfValidation_BlocksTrailingDotHostnamesAndIpv6TransitionalUrls(string blockedUrl)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => WebFetchTool.ValidateUrlAndCheckSsrfAsync(blockedUrl));
        Assert.False(WebFetchTool.ValidateNavigationTargetSync(blockedUrl, out var reason));
        Assert.False(string.IsNullOrWhiteSpace(reason));

        var bridge = new MockBrowserBridge();
        var svc = new BrowserAutomationService(bridge, (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));
        var navEx = await Assert.ThrowsAsync<ToolExecutionException>(() => svc.NavigateAsync(blockedUrl));
        Assert.Equal(ToolErrorCode.PERMISSION_DENIED, navEx.ErrorCode);
        Assert.Equal(0, bridge.NavigateCalls);
    }

    [Fact]
    public async Task DnsSocketException_FailsClosedAcrossFetchNavigationAndBrowser()
    {
        static Task<IPAddress[]> ThrowingDnsAsync(string host, CancellationToken ct)
            => Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound));

        static IPAddress[] ThrowingDnsSync(string host)
            => throw new SocketException((int)SocketError.HostNotFound);

        var fetchEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WebFetchTool.ValidateUrlAndCheckSsrfAsync("https://nonexistent.invalid/data", CancellationToken.None, ThrowingDnsAsync));
        Assert.Contains("fail-closed", fetchEx.Message, StringComparison.OrdinalIgnoreCase);

        Assert.False(WebFetchTool.ValidateNavigationTargetSync(
            "https://nonexistent.invalid/page",
            out var syncReason,
            syncDnsResolver: ThrowingDnsSync));
        Assert.Contains("fail-closed", syncReason!, StringComparison.OrdinalIgnoreCase);

        var (asyncAllowed, asyncReason) = await WebFetchTool.ValidateNavigationTargetAsync(
            "https://nonexistent.invalid/subresource",
            asyncDnsResolver: ThrowingDnsAsync);
        Assert.False(asyncAllowed);
        Assert.Contains("fail-closed", asyncReason!, StringComparison.OrdinalIgnoreCase);

        var bridge = new MockBrowserBridge();
        var svc = new BrowserAutomationService(bridge, ThrowingDnsAsync);
        var navEx = await Assert.ThrowsAsync<ToolExecutionException>(() => svc.NavigateAsync("https://nonexistent.invalid/"));
        Assert.Equal(ToolErrorCode.PERMISSION_DENIED, navEx.ErrorCode);
        Assert.Equal(0, bridge.NavigateCalls);
    }

    [Fact]
    public void ParseAndCompressAxTree_Handles10000DeepNestedTreeWithoutStackOverflow()
    {
        const int depth = 10_000;
        var sb = new StringBuilder(depth * 96);
        sb.Append("{\"nodes\":[");
        for (var i = 0; i < depth; i++)
        {
            if (i > 0) sb.Append(',');
            var childPart = i + 1 < depth ? $",\"childIds\":[\"n{i + 1}\"]" : string.Empty;
            var role = i == 0 ? "button" : "group";
            sb.Append($"{{\"nodeId\":\"n{i}\",\"role\":{{\"value\":\"{role}\"}},\"name\":{{\"value\":\"Item {i}\"}},\"backendDOMNodeId\":{i + 100}{childPart}}}");
        }
        sb.Append("]}");

        var parsed = BrowserAutomationService.ParseAndCompressAxTree(sb.ToString(), maxNodes: 50);
        Assert.NotEmpty(parsed.Nodes);
        Assert.True(parsed.Nodes.All(n => n.Depth <= BrowserAutomationService.MaxAxTreeDepth));
        Assert.Equal(depth, parsed.TotalNodesBeforeCompression);
    }

    [Fact]
    public async Task BrowserAutomation_HandoffDontAskAndSsrfGuards_RefClearing_AndSessionIsolation()
    {
        var bridge = new MockBrowserBridge
        {
            CurrentUrl = "https://public.example.com/form",
            AxTreeJson = """{"nodes":[{"nodeId":"1","backendDOMNodeId":77,"role":{"value":"button"},"name":{"value":"Submit"}}]}"""
        };
        var svc = new BrowserAutomationService(
            bridge,
            dnsResolver: (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

        // 1. DontAsk mode rejects HandoffAsync immediately
        var dontAskEx = await Assert.ThrowsAsync<ToolExecutionException>(() =>
            svc.HandoffAsync("s1", "t1", "2FA", "Enter OTP", nonInteractive: false, CancellationToken.None, PermissionModes.DontAsk));
        Assert.Equal(ToolErrorCode.PERMISSION_DENIED, dontAskEx.ErrorCode);
        Assert.Equal(0, bridge.FocusCalls);

        // 2. NavigateAsync clears stale refs from prior snapshot
        await svc.SnapshotAsync(sessionId: "s1");
        await svc.NavigateAsync("https://public.example.com/next", sessionId: "s1");
        var staleAfterNav = await Assert.ThrowsAsync<ToolExecutionException>(() => svc.ActAsync("e1", "click", sessionId: "s1"));
        Assert.Equal(ToolErrorCode.TARGET_NOT_FOUND, staleAfterNav.ErrorCode);

        // 3. Session change auto-clears refs to prevent cross-session ref reuse
        await svc.SnapshotAsync(sessionId: "s1");
        var crossSessionAct = await Assert.ThrowsAsync<ToolExecutionException>(() => svc.ActAsync("e1", "click", sessionId: "s2"));
        Assert.Equal(ToolErrorCode.TARGET_NOT_FOUND, crossSessionAct.ErrorCode);

        // 4. Post-handoff SSRF check blocks navigation to loopback during handoff, and empty URL does NOT clear _lastPageBlocked
        svc.EventEmitted += evt =>
        {
            if (evt.Event == "browser.handoffRequested" && evt.Payload is BrowserHandoffRequestEvent req)
            {
                bridge.CurrentUrl = "http://127.0.0.1:9000/internal";
                svc.CompleteHandoff(req.RequestId, completed: true, userNote: "Navigated", expectedSessionId: req.SessionId);
            }
        };

        var postHandoffEx = await Assert.ThrowsAsync<ToolExecutionException>(() =>
            svc.HandoffAsync("s2", "t2", "Login", "Sign in", nonInteractive: false));
        Assert.Equal(ToolErrorCode.PERMISSION_DENIED, postHandoffEx.ErrorCode);

        // Empty URL must NOT clear _lastPageBlocked
        bridge.CurrentUrl = string.Empty;
        var blockedSnap = await Assert.ThrowsAsync<ToolExecutionException>(() => svc.SnapshotAsync(sessionId: "s2"));
        Assert.Equal(ToolErrorCode.PERMISSION_DENIED, blockedSnap.ErrorCode);
    }

    [Fact]
    public async Task WebSearchTool_EnforcesHttpsForNonLocalhost_AndWrapsJsonException()
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html>Not JSON</html>", Encoding.UTF8, "application/json")
        });
        using var http = new HttpClient(handler);

        var insecureTool = new WebSearchTool(http, _ => Task.FromResult(("http://api.workfunny.example", (string?)"jwt")));
        var httpsEx = await Assert.ThrowsAsync<ToolExecutionException>(() => insecureTool.SearchAsync("test"));
        Assert.Equal(ToolErrorCode.PERMISSION_DENIED, httpsEx.ErrorCode);
        Assert.False(httpsEx.Retryable);

        var invalidJsonTool = new WebSearchTool(http, _ => Task.FromResult(("http://127.0.0.1:8080", (string?)"jwt")));
        var jsonEx = await Assert.ThrowsAsync<ToolExecutionException>(() => invalidJsonTool.SearchAsync("test"));
        Assert.Equal(ToolErrorCode.TRANSIENT_IO, jsonEx.ErrorCode);
        Assert.True(jsonEx.Retryable);
    }

    [Fact]
    public async Task AskUserQuestionBroker_EnforcesTimeout_CrossSession_AndValidationRules()
    {
        // 1. Fail-fast when no EventEmitted listener is attached
        using var noListenerBroker = new AskUserQuestionBroker();
        var noListenerEx = await Assert.ThrowsAsync<ToolExecutionException>(() =>
            noListenerBroker.AskAsync("s1", "t1", [new UserQuestionItem("q1", "Pick one")]));
        Assert.Equal(ToolErrorCode.SCHEMA_VALIDATION, noListenerEx.ErrorCode);

        // 2. Timeout cleans up pending entry and FIFO order
        using var timeoutBroker = new AskUserQuestionBroker(defaultTimeout: TimeSpan.FromMilliseconds(40));
        timeoutBroker.EventEmitted += _ => { };
        var timedOutEx = await Assert.ThrowsAsync<ToolExecutionException>(() =>
            timeoutBroker.AskAsync("s1", "t1", [new UserQuestionItem("q1", "Timeout?")]));
        Assert.Equal(ToolErrorCode.TRANSIENT_IO, timedOutEx.ErrorCode);
        Assert.Equal(0, timeoutBroker.PendingCount);
        Assert.Empty(timeoutBroker.GetPendingRequestIds());

        // 3. Cross-session rejection and answer/option validation
        using var broker = new AskUserQuestionBroker(defaultTimeout: TimeSpan.FromSeconds(10));
        UserQuestionRequestEvent? emitted = null;
        broker.EventEmitted += evt =>
        {
            if (evt.Payload is UserQuestionRequestEvent req) emitted = req;
        };

        var question = new UserQuestionItem(
            "q1",
            "Select mode",
            Options: [new UserQuestionOption("Fast", "fast"), new UserQuestionOption("Safe", "safe")],
            AllowMultiple: false,
            AllowCustomInput: false);

        var askTask = broker.AskAsync("session-A", "turn-1", [question]);
        Assert.NotNull(emitted);
        var reqId = emitted!.RequestId;

        // Cross-session mismatch rejected without removing pending entry
        Assert.False(broker.SubmitAnswer(
            new UserQuestionAnswerRequest(reqId, Answers: new Dictionary<string, IReadOnlyList<string>> { ["q1"] = ["fast"] }),
            expectedSessionId: "session-B"));
        Assert.Equal(1, broker.PendingCount);

        // Unknown question id rejected
        Assert.False(broker.SubmitAnswer(
            new UserQuestionAnswerRequest(reqId, Answers: new Dictionary<string, IReadOnlyList<string>> { ["unknown"] = ["fast"] }),
            expectedSessionId: "session-A"));

        // Multi-select when AllowMultiple == false rejected
        Assert.False(broker.SubmitAnswer(
            new UserQuestionAnswerRequest(reqId, Answers: new Dictionary<string, IReadOnlyList<string>> { ["q1"] = ["fast", "safe"] }),
            expectedSessionId: "session-A"));

        // Custom input when AllowCustomInput == false rejected
        Assert.False(broker.SubmitAnswer(
            new UserQuestionAnswerRequest(reqId, CustomInputs: new Dictionary<string, string> { ["q1"] = "custom" }),
            expectedSessionId: "session-A"));

        // Invalid option when AllowCustomInput == false rejected
        Assert.False(broker.SubmitAnswer(
            new UserQuestionAnswerRequest(reqId, Answers: new Dictionary<string, IReadOnlyList<string>> { ["q1"] = ["other"] }),
            expectedSessionId: "session-A"));

        // Excessive text length rejected
        Assert.False(broker.SubmitAnswer(
            new UserQuestionAnswerRequest(reqId, Note: new string('x', AskUserQuestionBroker.MaxTextLength + 1)),
            expectedSessionId: "session-A"));

        // Valid answer succeeds
        Assert.True(broker.SubmitAnswer(
            new UserQuestionAnswerRequest(reqId, Answers: new Dictionary<string, IReadOnlyList<string>> { ["q1"] = ["fast"] }),
            expectedSessionId: "session-A"));

        var res = await askTask;
        Assert.Equal("fast", res.Answers["q1"][0]);
        Assert.Equal(0, broker.PendingCount);
    }

    [Fact]
    public async Task BrowserScreenshot_EnforcesMaxBytes_AndCleansOldFilesBeyondDirectoryQuota()
    {
        var bridge = new MockBrowserBridge
        {
            CurrentUrl = "https://public.example.com/chart"
        };
        var svc = new BrowserAutomationService(
            bridge,
            dnsResolver: (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

        var shotDir = Path.Combine(_tempDir, "shots");
        Directory.CreateDirectory(shotDir);

        // Pre-populate MaxScreenshotsPerDir old files so quota cleanup must prune oldest before/when writing
        for (var i = 0; i < BrowserAutomationService.MaxScreenshotsPerDir; i++)
        {
            var oldFile = Path.Combine(shotDir, $"browser-202601010000{i:D5}.png");
            await File.WriteAllBytesAsync(oldFile, CreateMinimalPngBytes(10, 10));
        }

        var res = await svc.ScreenshotAsync(shotDir, sessionId: "s-shot");
        Assert.True(File.Exists(res.FilePath));
        var remaining = Directory.GetFiles(shotDir, "browser-*.png");
        Assert.True(remaining.Length <= BrowserAutomationService.MaxScreenshotsPerDir);

        // Counter-example: oversized PNG exceeding MaxScreenshotBytes is rejected without writing
        bridge.ScreenshotBytes = new byte[BrowserAutomationService.MaxScreenshotBytes + 1];
        var tooBigEx = await Assert.ThrowsAsync<ToolExecutionException>(() => svc.ScreenshotAsync(shotDir, sessionId: "s-shot"));
        Assert.Equal(ToolErrorCode.TRANSIENT_IO, tooBigEx.ErrorCode);
        Assert.False(tooBigEx.Retryable);
    }
}
