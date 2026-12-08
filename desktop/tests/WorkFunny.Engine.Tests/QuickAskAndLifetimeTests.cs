using System.Net;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Diagnostics;
using WorkFunny.Engine.Models;
using WorkFunny.Engine.Rpc;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Tests;

public sealed class QuickAskAndLifetimeTests : IDisposable
{
    private sealed class StubHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private sealed class TrackingDisposable : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"wf_t904_{Guid.NewGuid():N}");

    public QuickAskAndLifetimeTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    [Fact]
    public void CloseToTray_InterceptsOnlyUserClose_AllowsSessionEndingAndForceExit()
    {
        var hostAsm = LoadHostAssembly();
        var lifetimeType = hostAsm.GetType("WorkFunny.Host.Services.AppLifetime", throwOnError: true)!;

        using var lifetime = (IDisposable)Activator.CreateInstance(
            lifetimeType,
            TimeSpan.FromSeconds(2),
            null,
            false,
            null,
            null)!;

        var shouldCancelMethod = lifetimeType.GetMethod("ShouldCancelMainWindowClose")!;
        var markSessionEndingMethod = lifetimeType.GetMethod("MarkSessionEnding")!;
        var markForceExitMethod = lifetimeType.GetMethod("MarkForceExit")!;

        // User clicking X with closeToTray=true -> intercepted (true)
        Assert.True((bool)shouldCancelMethod.Invoke(lifetime, [true])!);
        // With closeToTray=false -> not intercepted (false)
        Assert.False((bool)shouldCancelMethod.Invoke(lifetime, [false])!);

        // Windows SessionEnding bypasses closeToTray
        markSessionEndingMethod.Invoke(lifetime, null);
        Assert.False((bool)shouldCancelMethod.Invoke(lifetime, [true])!);

        // Fresh instance: LaunchInstallerAndExit (MarkForceExit) bypasses closeToTray
        using var lifetime2 = (IDisposable)Activator.CreateInstance(
            lifetimeType,
            TimeSpan.FromSeconds(2),
            null,
            false,
            null,
            null)!;
        Assert.True((bool)shouldCancelMethod.Invoke(lifetime2, [true])!);
        markForceExitMethod.Invoke(lifetime2, null);
        Assert.False((bool)shouldCancelMethod.Invoke(lifetime2, [true])!);
    }

    [Fact]
    public async Task AppLifetime_ExitAsync_RunsParallelCleanupWithinBudget_AndDisposesJobObjectOnTimeout()
    {
        var hostAsm = LoadHostAssembly();
        var lifetimeType = hostAsm.GetType("WorkFunny.Host.Services.AppLifetime", throwOnError: true)!;

        // 1. Parallel graceful cleanup within budget
        var job1 = new TrackingDisposable();
        var shutdownCalled1 = false;
        var cleaned = new List<string>();
        using (var lifetime = (IDisposable)Activator.CreateInstance(
            lifetimeType,
            TimeSpan.FromSeconds(2),
            job1,
            false,
            (Action)(() => shutdownCalled1 = true),
            null)!)
        {
            var regSync = lifetimeType.GetMethod("RegisterCleanup", [typeof(string), typeof(Action)])!;
            regSync.Invoke(lifetime, ["LspService", (Action)(() => { lock (cleaned) cleaned.Add("Lsp"); })]);
            regSync.Invoke(lifetime, ["McpManager", (Action)(() => { lock (cleaned) cleaned.Add("Mcp"); })]);
            regSync.Invoke(lifetime, ["TerminalManager", (Action)(() => { lock (cleaned) cleaned.Add("Term"); })]);

            var exitTask = (Task)lifetimeType.GetMethod("ExitAsync")!.Invoke(lifetime, ["test_graceful", CancellationToken.None])!;
            await exitTask;

            Assert.False((bool)lifetimeType.GetProperty("TimedOut")!.GetValue(lifetime)!);
            Assert.True(job1.Disposed);
            Assert.True(shutdownCalled1);
            Assert.Equal(3, cleaned.Count);
        }

        // 2. Timeout triggers host JobObject disposal
        var job2 = new TrackingDisposable();
        var shutdownCalled2 = false;
        var neverCompleteTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            using var lifetimeTimeout = (IDisposable)Activator.CreateInstance(
                lifetimeType,
                TimeSpan.FromMilliseconds(150),
                job2,
                false,
                (Action)(() => shutdownCalled2 = true),
                null)!;

            var regAsync = lifetimeType.GetMethod("RegisterCleanup", [typeof(string), typeof(Func<CancellationToken, Task>)])!;
            regAsync.Invoke(lifetimeTimeout, [
                "HangingChild",
                (Func<CancellationToken, Task>)(async _ =>
                {
                    await neverCompleteTcs.Task;
                })
            ]);

            var exitTask = (Task)lifetimeType.GetMethod("ExitAsync")!.Invoke(lifetimeTimeout, ["test_timeout", CancellationToken.None])!;
            await exitTask;

            Assert.True((bool)lifetimeType.GetProperty("TimedOut")!.GetValue(lifetimeTimeout)!);
            Assert.True(job2.Disposed);
            Assert.True(shutdownCalled2);
        }
        finally
        {
            neverCompleteTcs.TrySetResult(true);
        }
    }

    [Fact]
    public async Task AppLifetime_WithCreateDefaultJobObject_DoesNotAssignCurrentProcessOrKillHostOnExit()
    {
        var hostAsm = LoadHostAssembly();
        var lifetimeType = hostAsm.GetType("WorkFunny.Host.Services.AppLifetime", throwOnError: true)!;

        var shutdownCalled = false;
        var cleanupCalled = false;
        using var lifetime = (IDisposable)Activator.CreateInstance(
            lifetimeType,
            TimeSpan.FromSeconds(2),
            null,
            true,
            (Action)(() => shutdownCalled = true),
            null)!;

        var regSync = lifetimeType.GetMethod("RegisterCleanup", [typeof(string), typeof(Action)])!;
        regSync.Invoke(lifetime, ["ScreenCaptureCleanup", (Action)(() => cleanupCalled = true)]);

        var exitTask = (Task)lifetimeType.GetMethod("ExitAsync")!.Invoke(lifetime, ["test_self_survival", CancellationToken.None])!;
        await exitTask;

        Assert.True(cleanupCalled);
        Assert.True(shutdownCalled);
        Assert.True((bool)lifetimeType.GetProperty("IsExiting")!.GetValue(lifetime)!);
        Assert.True((bool)lifetimeType.GetProperty("JobObjectDisposed")!.GetValue(lifetime)!);
        Assert.False((bool)lifetimeType.GetProperty("TimedOut")!.GetValue(lifetime)!);
    }

    [Fact]
    public void MainWindow_RegistersScreenCaptureCleanupInLifetime_AndHasCompanionPopOutButton()
    {
        var repoRoot = FindRepoRoot();
        var mainXamlPath = Path.Combine(repoRoot, "desktop", "src", "WorkFunny.Host", "MainWindow.xaml");
        var mainCsPath = Path.Combine(repoRoot, "desktop", "src", "WorkFunny.Host", "MainWindow.xaml.cs");

        var mainXaml = File.ReadAllText(mainXamlPath);
        Assert.Contains("PopOutCompanionButton", mainXaml, StringComparison.Ordinal);
        Assert.Contains("PopOutCompanionButton_Click", mainXaml, StringComparison.Ordinal);

        var mainCs = File.ReadAllText(mainCsPath);
        Assert.Contains("ScreenCaptureCleanup", mainCs, StringComparison.Ordinal);
        Assert.Contains("CleanupExpiredCaptures", mainCs, StringComparison.Ordinal);
        Assert.Contains("PopOutAsync", mainCs, StringComparison.Ordinal);
        Assert.Contains("DrainPendingStartupPaths", mainCs, StringComparison.Ordinal);
        Assert.Contains("StartupPathsReceived", mainCs, StringComparison.Ordinal);
        Assert.Contains("OAuthCallbackReceived", mainCs, StringComparison.Ordinal);
    }

    [Fact]
    public void ClipboardReaderService_FiltersPasswordManagerFormats_AndEnforcesToggle()
    {
        var hostAsm = LoadHostAssembly();
        var clipboardType = hostAsm.GetType("WorkFunny.Host.Services.ClipboardReaderService", throwOnError: true)!;
        var sourceInterface = hostAsm.GetType("WorkFunny.Host.Services.IClipboardDataSource", throwOnError: true)!;
        var readMethod = clipboardType.GetMethod("ReadOnDemand")!;

        // Build dynamic dispatch proxy for IClipboardDataSource
        var proxy = ClipboardSourceProxy.Create(sourceInterface);

        // 1. Toggle disabled -> blocked even with normal text
        proxy.Text = "secret-text";
        proxy.Formats.Clear();
        var reader = Activator.CreateInstance(clipboardType, proxy.Instance, null)!;
        var disabledRes = readMethod.Invoke(reader, [false])!;
        Assert.False((bool)disabledRes.GetType().GetProperty("Allowed")!.GetValue(disabledRes)!);
        Assert.Null(disabledRes.GetType().GetProperty("Text")!.GetValue(disabledRes));

        // 2. ExcludeClipboardContentFromMonitorProcessing -> blocked
        proxy.Formats.Add("ExcludeClipboardContentFromMonitorProcessing");
        var excludeRes = readMethod.Invoke(reader, [true])!;
        Assert.False((bool)excludeRes.GetType().GetProperty("Allowed")!.GetValue(excludeRes)!);
        Assert.Null(excludeRes.GetType().GetProperty("Text")!.GetValue(excludeRes));

        // 3. CanIncludeInClipboardHistory = 0 -> blocked
        proxy.Formats.Clear();
        proxy.Formats.Add("CanIncludeInClipboardHistory");
        proxy.DwordFormats["CanIncludeInClipboardHistory"] = 0;
        var historyZeroRes = readMethod.Invoke(reader, [true])!;
        Assert.False((bool)historyZeroRes.GetType().GetProperty("Allowed")!.GetValue(historyZeroRes)!);
        Assert.Null(historyZeroRes.GetType().GetProperty("Text")!.GetValue(historyZeroRes));

        // 4. Normal text with toggle enabled -> allowed
        proxy.Formats.Clear();
        proxy.DwordFormats.Clear();
        proxy.Text = "copied-snippet";
        var okRes = readMethod.Invoke(reader, [true])!;
        Assert.True((bool)okRes.GetType().GetProperty("Allowed")!.GetValue(okRes)!);
        Assert.Equal("copied-snippet", (string?)okRes.GetType().GetProperty("Text")!.GetValue(okRes));
    }

    [Fact]
    public void QuickAskWindow_XamlEnforcesAllowsTransparencyFalse_AndNoWebViewOverlays()
    {
        var repoRoot = FindRepoRoot();
        var xamlPath = Path.Combine(repoRoot, "desktop", "src", "WorkFunny.Host", "Views", "QuickAskWindow.xaml");
        Assert.True(File.Exists(xamlPath), $"Expected QuickAskWindow.xaml at {xamlPath}");

        var xaml = File.ReadAllText(xamlPath);
        Assert.Contains("AllowsTransparency=\"False\"", xaml, StringComparison.Ordinal);
        Assert.Contains("WindowChrome", xaml, StringComparison.Ordinal);
        Assert.Contains("QuickAskWebView", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("AllowsTransparency=\"True\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QuickAskWebView_CapsPrivileges_DeniesMutatingRpcs_AndDoesNotTriggerMainHeartbeat()
    {
        using var env = CreateRouterEnvironment();
        var quickAskCtx = RpcExecutionContext.QuickAsk("quick-ask");

        // 1. Denies ext.*, editor.saveFile, fs.saveFile
        foreach (var forbiddenMethod in new[] { "ext.saveMcp", "ext.listMcps", "editor.saveFile", "fs.saveFile" })
        {
            var res = await env.RouteAsync(new RpcRequest("req", $"deny-{forbiddenMethod}", forbiddenMethod), quickAskCtx);
            Assert.False(res.Ok);
            Assert.Equal("PERMISSION_DENIED", res.Error?.Code);
        }

        // 2. app.heartbeat from QuickAsk returns ok=true, counted=false (does NOT satisfy main watchdog)
        var hbRes = await env.RouteAsync(new RpcRequest("req", "hb-qa", "app.heartbeat"), quickAskCtx);
        Assert.True(hbRes.Ok);
        var hbJson = JsonSerializer.Serialize(hbRes.Data, RpcJsonOptions.Default);
        using (var doc = JsonDocument.Parse(hbJson))
        {
            Assert.False(doc.RootElement.GetProperty("counted").GetBoolean());
        }

        // 3. ClampQuickAskChatSendRequest clamps dont_ask/default -> read_only, preserves plan -> plan
        var clampMethod = env.RouterType.GetMethod(
            "ClampQuickAskChatSendRequest",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        using var dontAskDoc = JsonDocument.Parse("""{"sessionId":"s1","modelId":"glm-5.3-high","content":"hi","permissionMode":"dont_ask"}""");
        var clampedReadOnly = (RpcRequest)clampMethod.Invoke(null, [new RpcRequest("req", "c1", "chat.send", dontAskDoc.RootElement.Clone())])!;
        Assert.Equal("read_only", ((JsonElement)clampedReadOnly.Params!).GetProperty("permissionMode").GetString());

        using var planDoc = JsonDocument.Parse("""{"sessionId":"s1","modelId":"glm-5.3-high","content":"hi","permissionMode":"plan"}""");
        var clampedPlan = (RpcRequest)clampMethod.Invoke(null, [new RpcRequest("req", "c2", "chat.send", planDoc.RootElement.Clone())])!;
        Assert.Equal("plan", ((JsonElement)clampedPlan.Params!).GetProperty("permissionMode").GetString());
    }

    [Fact]
    public async Task DragDropGrantTokens_IssuesConnectionBoundReadOnlyToken_AndRejectsL0ForbiddenPaths()
    {
        using var env = CreateRouterEnvironment();
        var externalFile = Path.Combine(_tempRoot, "notes.txt");
        await File.WriteAllTextAsync(externalFile, "hello external");

        var mainCtx = RpcExecutionContext.Main("main");
        var req = new RpcRequest("req", "dd-1", "host.issueDragDropGrants");
        var res = await env.RouteAsync(req, mainCtx, [externalFile]);
        Assert.True(res.Ok, $"Expected drag-drop grant issuance to succeed: {res.Error?.Message}");

        var json = JsonSerializer.Serialize(res.Data, RpcJsonOptions.Default);
        using var doc = JsonDocument.Parse(json);
        var grants = doc.RootElement.GetProperty("grants");
        Assert.Equal(1, grants.GetArrayLength());
        var token = grants[0].GetProperty("grantToken").GetString()!;
        Assert.Equal("read_only", grants[0].GetProperty("access").GetString());

        // Can attach to session from matching connectionId
        var session = env.Chat.CreateSession(new ChatCreateSessionRequest("Drop Test", "glm-5.3-high"));
        var attached = env.Chat.AttachExternalFileToSession(session.Id, token, "main");
        Assert.Equal(Path.GetFullPath(externalFile), attached.CanonicalPath, ignoreCase: OperatingSystem.IsWindows());

        // Cannot attach using a different connectionId
        Assert.Throws<UnauthorizedAccessException>(() =>
            env.Chat.AttachExternalFileToSession(session.Id, token, "quick-ask"));

        // L0 forbidden path (.ssh/id_rsa) is rejected
        var sshKeyPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".ssh",
            "id_rsa");
        var deniedRes = await env.RouteAsync(new RpcRequest("req", "dd-2", "host.issueDragDropGrants"), mainCtx, [sshKeyPath]);
        Assert.False(deniedRes.Ok);
        Assert.Equal("PERMISSION_DENIED", deniedRes.Error?.Code);
    }

    private RouterTestEnv CreateRouterEnvironment()
    {
        var dbPath = Path.Combine(_tempRoot, $"db_{Guid.NewGuid():N}.sqlite");
        var storeDir = Path.Combine(_tempRoot, $"store_{Guid.NewGuid():N}");

        var db = new AppDatabase(dbPath);
        var tokenStore = new DpapiTokenStore(storeDir);
        var http = new HttpClient(new StubHttpHandler());
        var cloudApi = new CloudApiClient(http, http, tokenStore);
        var models = new ModelDownloadService(http, Path.Combine(_tempRoot, "models"));
        var chat = new SseChatService(cloudApi, db: db, models: models);
        var dispatcher = new RpcDispatcher(tokenStore, cloudApi, chat, http, LocalDiagnosticLogger.Default, requireExplicitExecutionContext: true);

        var hostAsm = LoadHostAssembly();
        var uiUpdateType = hostAsm.GetType("WorkFunny.Host.Services.UiUpdateService", throwOnError: true)!;
        var appUpdateType = hostAsm.GetType("WorkFunny.Host.Services.AppUpdateService", throwOnError: true)!;
        var voiceServiceType = hostAsm.GetType("WorkFunny.Host.Services.VoiceCaptureService", throwOnError: true)!;
        var routerType = hostAsm.GetType("WorkFunny.Host.Services.HostRpcRouter", throwOnError: true)!;

        var uiUpdate = Activator.CreateInstance(uiUpdateType, http)!;
        var appUpdate = Activator.CreateInstance(appUpdateType, http, Path.Combine(_tempRoot, "updates"), null)!;
        var voiceService = Activator.CreateInstance(voiceServiceType, chat.Voice, models)!;

        var router = Activator.CreateInstance(
            routerType,
            tokenStore,
            chat,
            dispatcher,
            uiUpdate,
            appUpdate,
            voiceService,
            null, null, null, null, null, LocalDiagnosticLogger.Default, null, null)!;

        return new RouterTestEnv(http, chat, uiUpdate, appUpdate, voiceService, router, routerType);
    }

    private sealed class RouterTestEnv(
        HttpClient http,
        SseChatService chat,
        object uiUpdate,
        object appUpdate,
        object voiceService,
        object router,
        Type routerType) : IDisposable
    {
        public SseChatService Chat => chat;
        public Type RouterType => routerType;

        public Task<RpcResponse> RouteAsync(
            RpcRequest req,
            RpcExecutionContext ctx,
            IReadOnlyList<string>? additionalFilePaths = null)
        {
            var method = routerType.GetMethod("RouteAsync", [typeof(RpcRequest), typeof(RpcExecutionContext), typeof(CancellationToken), typeof(IReadOnlyList<string>)])!;
            return (Task<RpcResponse>)method.Invoke(router, [req, ctx, CancellationToken.None, additionalFilePaths])!;
        }

        public void Dispose()
        {
            (uiUpdate as IDisposable)?.Dispose();
            (appUpdate as IDisposable)?.Dispose();
            (voiceService as IDisposable)?.Dispose();
            chat.Dispose();
            http.Dispose();
        }
    }

    private class ClipboardSourceProxy : DispatchProxy
    {
        public HashSet<string> Formats { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> DwordFormats { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? Text { get; set; }
        public object Instance => this;

        public static ClipboardSourceProxy Create(Type interfaceType)
        {
            var createMethod = typeof(DispatchProxy)
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(m => m.Name == nameof(DispatchProxy.Create) && m.GetGenericArguments().Length == 2)
                .MakeGenericMethod(interfaceType, typeof(ClipboardSourceProxy));
            return (ClipboardSourceProxy)createMethod.Invoke(null, null)!;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case "ContainsFormat":
                    return Formats.Contains((string)args![0]!);
                case "TryGetDwordFormat":
                {
                    var key = (string)args![0]!;
                    if (DwordFormats.TryGetValue(key, out var val))
                    {
                        args[1] = val;
                        return true;
                    }
                    args[1] = 0;
                    return false;
                }
                case "ContainsText":
                    return !string.IsNullOrEmpty(Text);
                case "GetText":
                    return Text;
                default:
                    return null;
            }
        }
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

        Assert.True(hostDllPath is not null, "Expected WorkFunny.Host.dll to be built before running QuickAskAndLifetimeTests.");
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
            if (Default.Assemblies.Any(a => string.Equals(a.GetName().Name, assemblyName.Name, StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }

            var path = _resolver.ResolveAssemblyToPath(assemblyName);
            return path is not null ? LoadFromAssemblyPath(path) : null;
        }
    }
}
