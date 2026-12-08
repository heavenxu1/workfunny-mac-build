using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Diagnostics;
using WorkFunny.Engine.Models;
using WorkFunny.Engine.Rpc;
using WorkFunny.Engine.Storage;

namespace WorkFunny.Engine.Tests;

public sealed class SingleInstanceAndPkceTests
{
    private sealed class StubHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    [Fact]
    public async Task SingleInstanceIpc_RoundTripForwardsArgsAndDeepLinks_AndRejectsOversizedPayload()
    {
        var host = LoadHostAssembly();
        var ipcType = host.GetType("WorkFunny.Host.Services.SingleInstanceIpcService", throwOnError: true)!;
        var msgType = host.GetType("WorkFunny.Host.Services.SingleInstanceActivationMessage", throwOnError: true)!;

        var suffix = Guid.NewGuid().ToString("N");
        var mutexName = $@"Local\WorkFunny.Test.{suffix}";
        var pipeName = $"WorkFunny.Test.Pipe.{suffix}";

        using var server = (IDisposable)Activator.CreateInstance(ipcType, [mutexName, pipeName, null])!;

        var tryAcquire = ipcType.GetMethod("TryAcquirePrimaryInstance")!;
        object?[] acquireArgs = [false];
        var acquired = (bool)tryAcquire.Invoke(server, acquireArgs)!;
        Assert.True(acquired);
        Assert.False((bool)acquireArgs[0]!);

        var receivedTcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var evt = ipcType.GetEvent("ActivationReceived")!;
        var handlerType = evt.EventHandlerType!;
        var callbackMethod = typeof(SingleInstanceAndPkceTests).GetMethod(nameof(CaptureActivation), BindingFlags.NonPublic | BindingFlags.Static)!;
        var tcsField = new WeakReference<TaskCompletionSource<object>>(receivedTcs);
        _activeCapture = msg => receivedTcs.TrySetResult(msg);
        var del = Delegate.CreateDelegate(handlerType, callbackMethod);
        evt.AddEventHandler(server, del);

        ipcType.GetMethod("StartServer")!.Invoke(server, null);

        using var client = (IDisposable)Activator.CreateInstance(ipcType, [mutexName, pipeName, null])!;
        var forwardMethod = ipcType.GetMethod("TryForwardArgsAsync")!;
        string[] sentArgs = [@"D:\Work\sample.txt", "workfunny://auth/callback?code=abc&state=xyz"];
        var forwardTask = (Task<bool>)forwardMethod.Invoke(client, [sentArgs, TimeSpan.FromSeconds(3), CancellationToken.None])!;
        var forwarded = await forwardTask;
        Assert.True(forwarded);

        var received = await receivedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var argsProp = msgType.GetProperty("Args")!;
        var receivedArgs = (string[])argsProp.GetValue(received)!;
        Assert.Equal(sentArgs, receivedArgs);

        // Negative 1: Client-side oversized payload (> 64 KB) is rejected before sending.
        var maxBytes = (int)ipcType.GetField("MaxMessageBytes")!.GetValue(null)!;
        Assert.Equal(64 * 1024, maxBytes);
        var hugeMessage = Activator.CreateInstance(msgType, [new[] { new string('A', maxBytes + 1024) }, null, DateTimeOffset.UtcNow])!;
        var sendMethod = ipcType.GetMethod("TrySendMessageAsync")!;
        await Assert.ThrowsAsync<ArgumentException>(() =>
            (Task<bool>)sendMethod.Invoke(client, [hugeMessage, TimeSpan.FromSeconds(1), CancellationToken.None])!);

        // Negative 2: Raw client sending oversized length prefix (> 64 KB) is rejected by server without crashing server.
        await using (var rawClient = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        {
            await rawClient.ConnectAsync(2000);
            var badPrefix = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(badPrefix, maxBytes + 4096);
            await rawClient.WriteAsync(badPrefix);
            await rawClient.FlushAsync();
        }

        // Server remains healthy and processes a subsequent valid message.
        var secondTcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        _activeCapture = msg => secondTcs.TrySetResult(msg);
        var secondOk = await (Task<bool>)forwardMethod.Invoke(client, [new[] { @"D:\Work\after-dos.txt" }, TimeSpan.FromSeconds(3), CancellationToken.None])!;
        Assert.True(secondOk);
        var secondReceived = await secondTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { @"D:\Work\after-dos.txt" }, (string[])argsProp.GetValue(secondReceived)!);

        evt.RemoveEventHandler(server, del);
        _activeCapture = null;
    }

    [Fact]
    public async Task SingleInstanceIpc_RecoversAbandonedMutex_AndTimesOutWhenNoServerExists()
    {
        var host = LoadHostAssembly();
        var ipcType = host.GetType("WorkFunny.Host.Services.SingleInstanceIpcService", throwOnError: true)!;

        var suffix = Guid.NewGuid().ToString("N");
        var mutexName = $@"Local\WorkFunny.Abandoned.{suffix}";
        var pipeName = $"WorkFunny.NoServer.{suffix}";

        // Acquire the named mutex on a background thread and exit without releasing it -> AbandonedMutexException.
        Mutex? abandonedMutex = null;
        using var threadReady = new ManualResetEventSlim(false);
        var abandonThread = new Thread(() =>
        {
            abandonedMutex = new Mutex(initiallyOwned: false, mutexName);
            abandonedMutex.WaitOne();
            threadReady.Set();
            // Intentionally do NOT call abandonedMutex.ReleaseMutex() so the OS marks it abandoned on thread exit.
        })
        {
            IsBackground = true
        };
        abandonThread.Start();
        Assert.True(threadReady.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(abandonThread.Join(TimeSpan.FromSeconds(5)));

        using var service = (IDisposable)Activator.CreateInstance(ipcType, [mutexName, pipeName, null])!;
        var tryAcquire = ipcType.GetMethod("TryAcquirePrimaryInstance")!;
        object?[] acquireArgs = [false];
        var acquired = false;
        var deadline = Environment.TickCount64 + 1000;
        while (!acquired)
        {
            acquireArgs[0] = false;
            acquired = (bool)tryAcquire.Invoke(service, acquireArgs)!;
            if (acquired || Environment.TickCount64 >= deadline)
            {
                break;
            }
            Thread.Sleep(5);
        }

        GC.KeepAlive(abandonedMutex);
        abandonedMutex?.Dispose();

        Assert.True(acquired);
        Assert.True((bool)acquireArgs[0]!);

        // Negative: client retry times out cleanly when no pipe server is listening.
        var forwardMethod = ipcType.GetMethod("TryForwardArgsAsync")!;
        var forwarded = await (Task<bool>)forwardMethod.Invoke(service, [new[] { "workfunny://auth/callback?code=1&state=2" }, TimeSpan.FromMilliseconds(350), CancellationToken.None])!;
        Assert.False(forwarded);
    }

    [Fact]
    public void PkceAuthCoordinator_EnforcesRfc8252AndRejectsInvalidOrUnsolicitedDeepLinks()
    {
        var host = LoadHostAssembly();
        var coordType = host.GetType("WorkFunny.Host.Services.PkceAuthCoordinator", throwOnError: true)!;
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
        var coordinator = Activator.CreateInstance(coordType, [clock, TimeSpan.FromMinutes(10)])!;

        var beginMethod = coordType.GetMethod("BeginAuthFlow")!;
        var handleMethod = coordType.GetMethod("HandleDeepLink")!;
        var pendingProp = coordType.GetProperty("PendingFlowCount")!;

        // Negative: unsolicited deep link before any flow starts -> rejected, 0 side effects.
        var unsolicited = handleMethod.Invoke(coordinator, ["workfunny://auth/callback?code=evil&state=unsolicited"])!;
        Assert.False((bool)unsolicited.GetType().GetProperty("IsAccepted")!.GetValue(unsolicited)!);
        Assert.Equal(0, (int)pendingProp.GetValue(coordinator)!);

        // Negative: non-callback action deep link -> rejected, 0 side effects.
        var toolDeepLink = handleMethod.Invoke(coordinator, ["workfunny://run?tool=bash&cmd=calc"])!;
        Assert.False((bool)toolDeepLink.GetType().GetProperty("IsAccepted")!.GetValue(toolDeepLink)!);

        // Positive: begin PKCE auth flow and verify RFC 8252 / 7636 parameters.
        var request = beginMethod.Invoke(coordinator, [
            new Uri("https://auth.workfunny.example/authorize"),
            "workfunny-desktop",
            "workfunny://auth/callback",
            new[] { "openid", "profile" }
        ])!;

        var authUri = (Uri)request.GetType().GetProperty("AuthorizationUri")!.GetValue(request)!;
        var state = (string)request.GetType().GetProperty("State")!.GetValue(request)!;
        var challenge = (string)request.GetType().GetProperty("CodeChallenge")!.GetValue(request)!;
        var method = (string)request.GetType().GetProperty("CodeChallengeMethod")!.GetValue(request)!;

        Assert.Equal("S256", method);
        Assert.Contains("code_challenge_method=S256", authUri.Query);
        Assert.Contains($"code_challenge={Uri.EscapeDataString(challenge)}", authUri.Query);
        Assert.Contains($"state={Uri.EscapeDataString(state)}", authUri.Query);
        Assert.Equal(1, (int)pendingProp.GetValue(coordinator)!);

        // Negative: invalid scheme -> rejected, pending flow preserved.
        var badScheme = handleMethod.Invoke(coordinator, [$"https://auth.workfunny.example/callback?code=abc&state={Uri.EscapeDataString(state)}"])!;
        Assert.False((bool)badScheme.GetType().GetProperty("IsAccepted")!.GetValue(badScheme)!);
        Assert.Equal(1, (int)pendingProp.GetValue(coordinator)!);

        // Negative: mismatched state -> rejected, pending flow preserved.
        var badState = handleMethod.Invoke(coordinator, ["workfunny://auth/callback?code=abc&state=wrong-state"])!;
        Assert.False((bool)badState.GetType().GetProperty("IsAccepted")!.GetValue(badState)!);
        Assert.Equal(1, (int)pendingProp.GetValue(coordinator)!);

        // Positive: valid callback with matching state + code -> accepted, verifier matches S256 challenge.
        var validResult = handleMethod.Invoke(coordinator, [$"workfunny://auth/callback?code=auth_code_123&state={Uri.EscapeDataString(state)}"])!;
        var validType = validResult.GetType();
        Assert.True((bool)validType.GetProperty("IsAccepted")!.GetValue(validResult)!);
        Assert.Equal("auth_code_123", (string?)validType.GetProperty("AuthorizationCode")!.GetValue(validResult));
        var verifier = (string)validType.GetProperty("CodeVerifier")!.GetValue(validResult)!;
        Assert.InRange(verifier.Length, 43, 128);

        var computedChallenge = (string)coordType.GetMethod("ComputeS256Challenge")!.Invoke(null, [verifier])!;
        Assert.Equal(challenge, computedChallenge);
        Assert.Equal(0, (int)pendingProp.GetValue(coordinator)!);

        // Negative: replay of the same callback after consumption -> rejected.
        var replayResult = handleMethod.Invoke(coordinator, [$"workfunny://auth/callback?code=auth_code_123&state={Uri.EscapeDataString(state)}"])!;
        Assert.False((bool)replayResult.GetType().GetProperty("IsAccepted")!.GetValue(replayResult)!);

        // Negative: missing code consumes flow and rejects.
        var req2 = beginMethod.Invoke(coordinator, [new Uri("https://auth.workfunny.example/authorize"), "workfunny-desktop", "workfunny://auth/callback", null])!;
        var state2 = (string)req2.GetType().GetProperty("State")!.GetValue(req2)!;
        var missingCode = handleMethod.Invoke(coordinator, [$"workfunny://auth/callback?state={Uri.EscapeDataString(state2)}"])!;
        Assert.False((bool)missingCode.GetType().GetProperty("IsAccepted")!.GetValue(missingCode)!);

        // Negative: expired flow -> rejected.
        var req3 = beginMethod.Invoke(coordinator, [new Uri("https://auth.workfunny.example/authorize"), "workfunny-desktop", "workfunny://auth/callback", null])!;
        var state3 = (string)req3.GetType().GetProperty("State")!.GetValue(req3)!;
        clock.Advance(TimeSpan.FromMinutes(11));
        var expiredResult = handleMethod.Invoke(coordinator, [$"workfunny://auth/callback?code=late&state={Uri.EscapeDataString(state3)}"])!;
        Assert.False((bool)expiredResult.GetType().GetProperty("IsAccepted")!.GetValue(expiredResult)!);
    }

    [Fact]
    public void ShellContextMenuService_ValidatesPathsAndRoundTripsIsolatedRegistryStore()
    {
        var host = LoadHostAssembly();
        var menuType = host.GetType("WorkFunny.Host.Services.ShellContextMenuService", throwOnError: true)!;
        var storeType = host.GetType("WorkFunny.Host.Services.InMemoryRegistryStore", throwOnError: true)!;

        var store = Activator.CreateInstance(storeType)!;
        var service = Activator.CreateInstance(menuType, [store])!;

        // Verify Windows 11 documentation metadata.
        Assert.True((bool)menuType.GetProperty("IsLegacyWin11Submenu")!.GetValue(service)!);
        var win11Note = (string)menuType.GetField("Windows11BehaviorNote")!.GetValue(null)!;
        Assert.Contains("Show more options", win11Note);

        // Negative: unsafe or relative paths must be rejected.
        var buildCmd = menuType.GetMethod("BuildQuotedCommand")!;
        var relEx = Assert.Throws<TargetInvocationException>(() => buildCmd.Invoke(null, [@"relative\WorkFunny.Host.exe", "%1"]));
        Assert.IsType<ArgumentException>(relEx.InnerException);

        var quoteEx = Assert.Throws<TargetInvocationException>(() => buildCmd.Invoke(null, [@"C:\Evil""\WorkFunny.Host.exe", "%1"]));
        Assert.IsType<ArgumentException>(quoteEx.InnerException);

        var placeholderEx = Assert.Throws<TargetInvocationException>(() => buildCmd.Invoke(null, [@"C:\Program Files\WorkFunny\WorkFunny.Host.exe", "%2"]));
        Assert.IsType<ArgumentException>(placeholderEx.InnerException);

        // Positive: register and unregister round-trip in isolated InMemoryRegistryStore (never touches real HKCU).
        var exePath = @"C:\Program Files\WorkFunny\WorkFunny.Host.exe";
        var registerMethod = menuType.GetMethod("Register")!;
        var unregisterMethod = menuType.GetMethod("Unregister")!;
        var isRegisteredMethod = menuType.GetMethod("IsRegistered")!;

        Assert.False((bool)isRegisteredMethod.Invoke(service, null)!);
        registerMethod.Invoke(service, [exePath, "Open with WorkFunny"]);
        Assert.True((bool)isRegisteredMethod.Invoke(service, null)!);

        var getVal = storeType.GetMethod("GetValue")!;
        var fileCmdKey = (string)menuType.GetField("FileShellKeyPath")!.GetValue(null)! + @"\command";
        var dirCmdKey = (string)menuType.GetField("DirectoryShellKeyPath")!.GetValue(null)! + @"\command";
        var bgCmdKey = (string)menuType.GetField("DirectoryBackgroundShellKeyPath")!.GetValue(null)! + @"\command";

        Assert.Equal($"\"{exePath}\" \"%1\"", (string?)getVal.Invoke(store, [fileCmdKey, null]));
        Assert.Equal($"\"{exePath}\" \"%1\"", (string?)getVal.Invoke(store, [dirCmdKey, null]));
        Assert.Equal($"\"{exePath}\" \"%V\"", (string?)getVal.Invoke(store, [bgCmdKey, null]));

        unregisterMethod.Invoke(service, null);
        Assert.False((bool)isRegisteredMethod.Invoke(service, null)!);
        Assert.Null(getVal.Invoke(store, [fileCmdKey, null]));
    }

    [Fact]
    public void MainWindow_StartupPathsAndOAuthCallbackForwarding_ProducesAndDeliversWebViewHubEvents()
    {
        var host = LoadHostAssembly();
        var routerType = host.GetType("WorkFunny.Host.Services.HostRpcRouter", throwOnError: true)!;
        var coordType = host.GetType("WorkFunny.Host.Services.PkceAuthCoordinator", throwOnError: true)!;
        var hubType = host.GetType("WorkFunny.Host.Services.WebViewHub", throwOnError: true)!;

        var tempDir = Path.Combine(Path.GetTempPath(), $"wf_startup_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var tempFile = Path.Combine(tempDir, "hello.txt");
        File.WriteAllText(tempFile, "hello");

        try
        {
            var createStartupEvent = routerType.GetMethod("CreateStartupPathsEvent", BindingFlags.Public | BindingFlags.Static)!;
            var startupEvt = (RpcEvent)createStartupEvent.Invoke(null, [(IReadOnlyList<string>)[tempDir, tempFile]])!;
            Assert.Equal("app.startupPaths", startupEvt.Event);

            var startupJson = JsonSerializer.Serialize(startupEvt.Payload, RpcJsonOptions.Default);
            using (var doc = JsonDocument.Parse(startupJson))
            {
                var paths = doc.RootElement.GetProperty("paths");
                Assert.Equal(2, paths.GetArrayLength());
                var entries = doc.RootElement.GetProperty("entries");
                Assert.Equal(2, entries.GetArrayLength());
                Assert.True(entries[0].GetProperty("isDirectory").GetBoolean());
                Assert.False(entries[0].GetProperty("isFile").GetBoolean());
                Assert.False(entries[1].GetProperty("isDirectory").GetBoolean());
                Assert.True(entries[1].GetProperty("isFile").GetBoolean());
                Assert.Equal(tempDir, entries[1].GetProperty("parentDirectory").GetString());
            }

            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
            var coordinator = Activator.CreateInstance(coordType, [clock, TimeSpan.FromMinutes(10)])!;
            var req = coordType.GetMethod("BeginAuthFlow")!.Invoke(coordinator, [
                new Uri("https://auth.workfunny.example/authorize"),
                "workfunny-desktop",
                "workfunny://auth/callback",
                new[] { "openid" }
            ])!;
            var state = (string)req.GetType().GetProperty("State")!.GetValue(req)!;
            var acceptedResult = coordType.GetMethod("HandleDeepLink")!.Invoke(coordinator, [$"workfunny://auth/callback?code=code_999&state={Uri.EscapeDataString(state)}"])!;

            var createOAuthEvent = routerType.GetMethod("CreateOAuthCallbackEvent", BindingFlags.Public | BindingFlags.Static)!;
            var oauthEvt = (RpcEvent)createOAuthEvent.Invoke(null, [acceptedResult])!;
            Assert.Equal("auth.oauthCallback", oauthEvt.Event);

            var oauthJson = JsonSerializer.Serialize(oauthEvt.Payload, RpcJsonOptions.Default);
            using (var doc = JsonDocument.Parse(oauthJson))
            {
                Assert.True(doc.RootElement.GetProperty("isAccepted").GetBoolean());
                Assert.Equal("code_999", doc.RootElement.GetProperty("authorizationCode").GetString());
                Assert.Equal(state, doc.RootElement.GetProperty("state").GetString());
            }

            // Deliver both events through WebViewHub to MainWebView, while CompanionWebView receives zero events.
            using var routerEnv = CreateHostRouterForTests(host);
            using var hub = (IDisposable)Activator.CreateInstance(hubType, [routerEnv.Router, LocalDiagnosticLogger.Default, null])!;
            var mainSent = new List<string>();
            var companionSent = new List<string>();
            var regConn = hubType.GetMethod("RegisterConnection")!;
            regConn.Invoke(hub, ["main", RpcTrustLevel.MainWebView, (Action<string>)(json => mainSent.Add(json)), new[] { "*" }]);
            regConn.Invoke(hub, ["companion", RpcTrustLevel.CompanionWebView, (Action<string>)(json => companionSent.Add(json)), new[] { "*" }]);

            var broadcast = hubType.GetMethod("BroadcastEvent")!;
            broadcast.Invoke(hub, [startupEvt]);
            broadcast.Invoke(hub, [oauthEvt]);

            Assert.Equal(2, mainSent.Count);
            Assert.Contains("app.startupPaths", mainSent[0]);
            Assert.Contains("auth.oauthCallback", mainSent[1]);
            Assert.Empty(companionSent);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task HostRpcRouter_ContextMenuStatusAndSetContextMenu_UsesIsolatedStoreAndRequiresNativeConfirmation()
    {
        var host = LoadHostAssembly();
        using var routerEnv = CreateHostRouterForTests(host);
        var mainCtx = RpcExecutionContext.Main("main", nativeConfirmed: false);
        var confirmedMainCtx = RpcExecutionContext.Main("main", nativeConfirmed: true);
        var quickAskCtx = RpcExecutionContext.QuickAsk("quick-ask");

        // 1. Status starts unregistered in isolated store.
        var statusRes = await routerEnv.RouteAsync(new RpcRequest("req", "cm-1", "host.contextMenuStatus"), mainCtx);
        Assert.True(statusRes.Ok);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(statusRes.Data, RpcJsonOptions.Default)))
        {
            Assert.False(doc.RootElement.GetProperty("registered").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("isLegacyWin11Submenu").GetBoolean());
        }

        // 2. QuickAsk is denied.
        var qaRes = await routerEnv.RouteAsync(new RpcRequest("req", "cm-2", "host.setContextMenu"), quickAskCtx);
        Assert.False(qaRes.Ok);
        Assert.Equal("PERMISSION_DENIED", qaRes.Error?.Code);

        // 3. Main without native confirmation is declined (fail-closed).
        using var enableDoc = JsonDocument.Parse("""{"enabled":true}""");
        var declinedRes = await routerEnv.RouteAsync(new RpcRequest("req", "cm-3", "host.setContextMenu", enableDoc.RootElement.Clone()), mainCtx);
        Assert.False(declinedRes.Ok);
        Assert.Equal("ELEVATION_DECLINED", declinedRes.Error?.Code);

        // 4. Main with missing enabled param returns INVALID_PARAMS.
        using var emptyDoc = JsonDocument.Parse("""{}""");
        var invalidRes = await routerEnv.RouteAsync(new RpcRequest("req", "cm-4", "host.setContextMenu", emptyDoc.RootElement.Clone()), confirmedMainCtx);
        Assert.False(invalidRes.Ok);
        Assert.Equal("INVALID_PARAMS", invalidRes.Error?.Code);

        // 5. Confirmed enable + disable round-trips in isolated InMemoryRegistryStore.
        var enableRes = await routerEnv.RouteAsync(new RpcRequest("req", "cm-5", "host.setContextMenu", enableDoc.RootElement.Clone()), confirmedMainCtx);
        Assert.True(enableRes.Ok, enableRes.Error?.Message);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(enableRes.Data, RpcJsonOptions.Default)))
        {
            Assert.True(doc.RootElement.GetProperty("registered").GetBoolean());
        }

        using var disableDoc = JsonDocument.Parse("""{"enabled":false}""");
        var disableRes = await routerEnv.RouteAsync(new RpcRequest("req", "cm-6", "host.setContextMenu", disableDoc.RootElement.Clone()), confirmedMainCtx);
        Assert.True(disableRes.Ok, disableRes.Error?.Message);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(disableRes.Data, RpcJsonOptions.Default)))
        {
            Assert.False(doc.RootElement.GetProperty("registered").GetBoolean());
        }
    }

    private static HostRouterTestEnv CreateHostRouterForTests(Assembly host)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"wf_router_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var db = new AppDatabase(Path.Combine(tempRoot, "db.sqlite"));
        var tokenStore = new DpapiTokenStore(Path.Combine(tempRoot, "store"));
        var http = new HttpClient(new StubHttpHandler());
        var cloudApi = new CloudApiClient(http, http, tokenStore);
        var models = new ModelDownloadService(http, Path.Combine(tempRoot, "models"));
        var chat = new SseChatService(cloudApi, db: db, models: models);
        var dispatcher = new RpcDispatcher(tokenStore, cloudApi, chat, http, LocalDiagnosticLogger.Default, requireExplicitExecutionContext: true);

        var uiUpdate = Activator.CreateInstance(host.GetType("WorkFunny.Host.Services.UiUpdateService", throwOnError: true)!, http)!;
        var appUpdate = Activator.CreateInstance(host.GetType("WorkFunny.Host.Services.AppUpdateService", throwOnError: true)!, http, Path.Combine(tempRoot, "updates"), null)!;
        var voiceService = Activator.CreateInstance(host.GetType("WorkFunny.Host.Services.VoiceCaptureService", throwOnError: true)!, chat.Voice, models)!;
        var store = Activator.CreateInstance(host.GetType("WorkFunny.Host.Services.InMemoryRegistryStore", throwOnError: true)!)!;
        var menuService = Activator.CreateInstance(host.GetType("WorkFunny.Host.Services.ShellContextMenuService", throwOnError: true)!, [store])!;
        var routerType = host.GetType("WorkFunny.Host.Services.HostRpcRouter", throwOnError: true)!;

        var router = Activator.CreateInstance(
            routerType,
            tokenStore,
            chat,
            dispatcher,
            uiUpdate,
            appUpdate,
            voiceService,
            null, null, null, null, null, LocalDiagnosticLogger.Default, null, null, null, null, null, null, menuService)!;

        return new HostRouterTestEnv(tempRoot, http, chat, uiUpdate, appUpdate, voiceService, router, routerType);
    }

    private sealed class HostRouterTestEnv(
        string tempRoot,
        HttpClient http,
        SseChatService chat,
        object uiUpdate,
        object appUpdate,
        object voiceService,
        object router,
        Type routerType) : IDisposable
    {
        public object Router => router;

        public Task<RpcResponse> RouteAsync(RpcRequest req, RpcExecutionContext ctx)
        {
            var method = routerType.GetMethod("RouteAsync", [typeof(RpcRequest), typeof(RpcExecutionContext), typeof(CancellationToken)])!;
            return (Task<RpcResponse>)method.Invoke(router, [req, ctx, CancellationToken.None])!;
        }

        public void Dispose()
        {
            (uiUpdate as IDisposable)?.Dispose();
            (appUpdate as IDisposable)?.Dispose();
            (voiceService as IDisposable)?.Dispose();
            chat.Dispose();
            http.Dispose();
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static Action<object>? _activeCapture;

    private static void CaptureActivation(object message)
    {
        _activeCapture?.Invoke(message);
    }

    private static Assembly LoadHostAssembly()
    {
        var alreadyLoaded = AppDomain.CurrentDomain
            .GetAssemblies()
            .FirstOrDefault(a => string.Equals(a.GetName().Name, "WorkFunny.Host", StringComparison.Ordinal));
        if (alreadyLoaded is not null)
        {
            return alreadyLoaded;
        }

        var repoRoot = FindRepoRoot();
        var preferredConfig = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            ? "Release"
            : "Debug";
        string[] configs = preferredConfig == "Release" ? ["Release", "Debug"] : ["Debug", "Release"];

        string? hostDllPath = null;
        foreach (var cfg in configs)
        {
            var candidate = Path.Combine(repoRoot, "desktop", "src", "WorkFunny.Host", "bin", cfg, "net10.0-windows", "WorkFunny.Host.dll");
            if (File.Exists(candidate))
            {
                hostDllPath = candidate;
                break;
            }
        }

        Assert.True(hostDllPath is not null, "Expected WorkFunny.Host.dll to be built before running SingleInstanceAndPkceTests.");
        var alc = new HostAssemblyLoadContext(hostDllPath!);
        return alc.LoadFromAssemblyPath(hostDllPath!);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "desktop", "WorkFunny.Desktop.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate WorkFunny repository root.");
    }

    private sealed class HostAssemblyLoadContext(string hostDllPath) : AssemblyLoadContext(isCollectible: false)
    {
        private readonly AssemblyDependencyResolver _resolver = new(hostDllPath);

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            var existing = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, assemblyName.Name, StringComparison.Ordinal));
            if (existing is not null)
            {
                return existing;
            }

            var path = _resolver.ResolveAssemblyToPath(assemblyName);
            return path is not null ? LoadFromAssemblyPath(path) : null;
        }
    }
}
