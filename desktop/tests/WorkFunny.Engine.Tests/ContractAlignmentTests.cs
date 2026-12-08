using System.Net;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Diagnostics;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Models;
using WorkFunny.Engine.Rpc;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Tools;
using WorkFunny.Engine.Updates;
using WorkFunny.Engine.Voice;

namespace WorkFunny.Engine.Tests;

public sealed partial class ContractAlignmentTests
{
    [Fact]
    public void AllRpcDispatcherMethods_AreRegisteredInRpcCapabilityRegistry()
    {
        var repoRoot = FindRepoRoot();
        var dispatcherPath = Path.Combine(repoRoot, "desktop", "src", "WorkFunny.Engine", "Rpc", "RpcDispatcher.cs");
        Assert.True(File.Exists(dispatcherPath), $"Expected RpcDispatcher.cs at {dispatcherPath}");

        var source = File.ReadAllText(dispatcherPath);
        var methods = ExtractSwitchMethodNames(source);

        Assert.True(methods.Count >= 89, $"Expected at least 89 Engine RPC methods in RpcDispatcher.cs, found {methods.Count}.");

        var missing = methods.Where(m => !RpcCapabilityRegistry.TryGet(m, out _)).ToList();
        Assert.True(
            missing.Count == 0,
            $"Engine RPC methods missing from RpcCapabilityRegistry: {string.Join(", ", missing)}");
    }

    [Fact]
    public void AllHostRpcMethods_AreRegisteredInRpcCapabilityRegistry()
    {
        var repoRoot = FindRepoRoot();
        var mainWindowPath = Path.Combine(repoRoot, "desktop", "src", "WorkFunny.Host", "MainWindow.xaml.cs");
        var hostRouterPath = Path.Combine(repoRoot, "desktop", "src", "WorkFunny.Host", "Services", "HostRpcRouter.cs");

        Assert.True(File.Exists(mainWindowPath), $"Expected MainWindow.xaml.cs at {mainWindowPath}");

        var hostMethods = new HashSet<string>(StringComparer.Ordinal);
        foreach (var method in ExtractHostMethodNames(File.ReadAllText(mainWindowPath)))
        {
            hostMethods.Add(method);
        }

        if (File.Exists(hostRouterPath))
        {
            var routerSource = File.ReadAllText(hostRouterPath);
            foreach (var method in ExtractHostMethodNames(routerSource))
            {
                hostMethods.Add(method);
            }
            foreach (var method in ExtractSwitchMethodNamesIfPresent(routerSource))
            {
                hostMethods.Add(method);
            }
        }

        Assert.True(hostMethods.Count >= 13, $"Expected at least 13 Host RPC methods, found {hostMethods.Count}.");

        var missing = hostMethods.Where(m => !RpcCapabilityRegistry.TryGet(m, out _)).ToList();
        Assert.True(
            missing.Count == 0,
            $"Host RPC methods missing from RpcCapabilityRegistry: {string.Join(", ", missing)}");

        var quickAskWindowPath = Path.Combine(repoRoot, "desktop", "src", "WorkFunny.Host", "Views", "QuickAskWindow.xaml.cs");
        var mainWindowSource = File.ReadAllText(mainWindowPath);
        var quickAskSource = File.ReadAllText(quickAskWindowPath);
        Assert.Contains("IsNonClientRegionSupportEnabled = true", mainWindowSource, StringComparison.Ordinal);
        Assert.True(
            quickAskSource.Contains("IsNonClientRegionSupportEnabled = true", StringComparison.Ordinal) ||
            quickAskSource.Contains("TryEnableNonClientRegionSupport(", StringComparison.Ordinal),
            "QuickAskWindow must enable WebView2 non-client region support (directly or via TryEnableNonClientRegionSupport).");
    }

    [Fact]
    public void PlannedHotfixMethods_AndRegistryInvariants_AreValid()
    {
        Assert.True(RpcCapabilityRegistry.TryGet("app.openExternal", out var openExternal));
        Assert.NotNull(openExternal);
        Assert.Equal(RpcCapabilityClass.HostControl, openExternal!.CapabilityClass);

        Assert.True(RpcCapabilityRegistry.TryGet("chat.attachExternalFile", out var attachExternal));
        Assert.NotNull(attachExternal);
        Assert.Contains(RpcTrustLevel.QuickAskWebView, attachExternal!.AllowedTrustLevels);

        Assert.True(RpcCapabilityRegistry.TryGet("host.capture", out var hostCapture));
        Assert.NotNull(hostCapture);
        Assert.Contains(RpcTrustLevel.QuickAskWebView, hostCapture!.AllowedTrustLevels);

        var distinctCount = RpcCapabilityRegistry.All.Select(d => d.Method).Distinct(StringComparer.Ordinal).Count();
        Assert.Equal(RpcCapabilityRegistry.All.Count, distinctCount);

        foreach (var descriptor in RpcCapabilityRegistry.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(descriptor.Method));
            Assert.False(string.IsNullOrWhiteSpace(descriptor.Description));
            Assert.NotEmpty(descriptor.AllowedTrustLevels);
            Assert.DoesNotContain(RpcTrustLevel.CompanionWebView, descriptor.AllowedTrustLevels);
        }
    }

    [Fact]
    public void AgentLoop_StaticToolClassificationSets_AreConsistentAndDisjoint()
    {
        var planAllowed = GetStaticToolSet("PlanAllowedTools");
        var askBlocked = GetStaticToolSet("AskBlockedTools");
        var readOnlyParallel = GetStaticToolSet("ReadOnlyParallelTools");
        var writeOrMutating = GetStaticToolSet("WriteOrMutatingTools");

        Assert.NotEmpty(planAllowed);
        Assert.NotEmpty(askBlocked);
        Assert.NotEmpty(readOnlyParallel);
        Assert.NotEmpty(writeOrMutating);

        Assert.False(readOnlyParallel.Overlaps(writeOrMutating), "ReadOnlyParallelTools must not overlap WriteOrMutatingTools.");
        Assert.False(planAllowed.Overlaps(writeOrMutating), "PlanAllowedTools must not overlap WriteOrMutatingTools.");
        Assert.Contains("read_file", planAllowed);
        Assert.Contains("write_file", writeOrMutating);

        string[] lspTools =
        [
            "lsp_diagnostics",
            "lsp_definition",
            "lsp_references",
            "lsp_hover",
            "lsp_symbols",
            "lsp_rename_preview"
        ];
        var builtInNames = AgentLoop.BuiltInTools.Select(t => t.Function.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var tool in lspTools)
        {
            Assert.Contains(tool, builtInNames);
            Assert.Contains(tool, planAllowed);
            Assert.Contains(tool, readOnlyParallel);
            Assert.DoesNotContain(tool, writeOrMutating);
            Assert.DoesNotContain(tool, askBlocked);
        }
    }

    [Theory]
    [InlineData("foo.unknown")]
    [InlineData("app.getsettings")]
    [InlineData("")]
    public void EvaluateAccess_UnregisteredMethod_ReturnsNotRegistered(string method)
    {
        var eval = RpcCapabilityRegistry.EvaluateAccess(method, RpcTrustLevel.MainWebView);

        Assert.False(eval.IsRegistered);
        Assert.False(eval.IsTrustLevelAllowed);
        Assert.Null(eval.Descriptor);
        Assert.False(string.IsNullOrWhiteSpace(eval.DenialReason));
    }

    [Fact]
    public void EvaluateAccess_QuickAskWebView_AllowsOnlyApprovedWhitelist()
    {
        var expectedQuickAskMethods = new HashSet<string>(StringComparer.Ordinal)
        {
            "app.getSettings",
            "app.heartbeat",
            "app.logClient",
            "auth.status",
            "auth.me",
            "billing.summary",
            "billing.models",
            "chat.listSessions",
            "chat.createSession",
            "chat.getSession",
            "chat.getTraces",
            "chat.getUsageLogs",
            "chat.send",
            "chat.abort",
            "chat.answerQuestion",
            "chat.answerUserQuestion",
            "chat.attachExternalFile",
            "voice.status",
            "voice.ensureModel",
            "voice.start",
            "voice.stop",
            "host.capture",
            "host.issueDragDropGrants",
            "quickAsk.readClipboard",
            "quickAsk.hide",
            "quickAsk.openInMain",
        };

        var actualQuickAskMethods = RpcCapabilityRegistry.All
            .Where(d => Array.IndexOf(d.AllowedTrustLevels, RpcTrustLevel.QuickAskWebView) >= 0)
            .Select(d => d.Method)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(expectedQuickAskMethods, actualQuickAskMethods);

        foreach (var allowed in expectedQuickAskMethods)
        {
            var eval = RpcCapabilityRegistry.EvaluateAccess(RpcExecutionContext.QuickAsk(), allowed);
            Assert.True(eval.IsRegistered, $"{allowed} should be registered.");
            Assert.True(eval.IsTrustLevelAllowed, $"{allowed} should be allowed for QuickAskWebView.");
            Assert.Null(eval.DenialReason);
        }
    }

    [Theory]
    [InlineData("ext.saveMcp")]
    [InlineData("ext.importMcpJson")]
    [InlineData("ext.toggleMcp")]
    [InlineData("ext.installMarketplaceItem")]
    [InlineData("ext.installPlugin")]
    [InlineData("ext.togglePlugin")]
    [InlineData("ext.trustPluginHooks")]
    [InlineData("fs.saveFile")]
    [InlineData("fs.undo")]
    [InlineData("fs.undoSnapshot")]
    [InlineData("fs.readFile")]
    [InlineData("hooks.trustWorkspace")]
    [InlineData("hooks.getWorkspaceStatus")]
    [InlineData("workspace.trust")]
    [InlineData("workspace.getTrustStatus")]
    [InlineData("editor.getDiffPreview")]
    [InlineData("lsp.didOpen")]
    [InlineData("lsp.didChange")]
    [InlineData("lsp.didClose")]
    [InlineData("lsp.diagnostics")]
    [InlineData("lsp.definition")]
    [InlineData("lsp.references")]
    [InlineData("lsp.hover")]
    [InlineData("lsp.symbols")]
    [InlineData("lsp.completion")]
    [InlineData("lsp.status")]
    [InlineData("app.saveSettings")]
    [InlineData("app.applyUiUpdate")]
    [InlineData("app.downloadUpdate")]
    [InlineData("app.installUpdate")]
    [InlineData("app.openExternal")]
    [InlineData("host.setContextMenu")]
    [InlineData("automation.save")]
    [InlineData("automation.delete")]
    [InlineData("automation.toggle")]
    [InlineData("automation.runNow")]
    [InlineData("chat.deleteSession")]
    [InlineData("chat.renameSession")]
    [InlineData("chat.compact")]
    [InlineData("billing.redeemCode")]
    [InlineData("billing.customerService")]
    public void EvaluateAccess_QuickAskWebView_DeniesPrivilegedAndWorkbenchOnlyMethods(string method)
    {
        var eval = RpcCapabilityRegistry.EvaluateAccess(RpcExecutionContext.QuickAsk(), method);

        Assert.True(eval.IsRegistered);
        Assert.False(eval.IsTrustLevelAllowed);
        Assert.False(string.IsNullOrWhiteSpace(eval.DenialReason));
    }

    [Fact]
    public void EvaluateAccess_CompanionWebView_DeniesAllRegisteredMethods()
    {
        var ctx = RpcExecutionContext.Companion("companion-1");

        foreach (var descriptor in RpcCapabilityRegistry.All)
        {
            var eval = RpcCapabilityRegistry.EvaluateAccess(ctx, descriptor.Method);
            Assert.True(eval.IsRegistered);
            Assert.False(eval.IsTrustLevelAllowed, $"CompanionWebView must not be allowed to call '{descriptor.Method}'.");
            Assert.False(string.IsNullOrWhiteSpace(eval.DenialReason));
        }
    }

    [Theory]
    [InlineData("ext.saveMcp", """{"name":"fs","transport":"stdio","command":"npx"}""")]
    [InlineData("ext.importMcpJson", """{"json":"{}"}""")]
    [InlineData("ext.installMarketplaceItem", """{"id":"mcp-filesystem"}""")]
    [InlineData("ext.installMarketplaceItem", """{"id":"mcp-filesystem","kind":"skill"}""")]
    [InlineData("ext.toggleMcp", """{"name":"fs","enabled":true}""")]
    [InlineData("ext.toggleMcp", """{"name":"fs"}""")]
    [InlineData("ext.installPlugin", """{"builtInPackId":"contract-review"}""")]
    [InlineData("ext.togglePlugin", """{"id":"contract-review","enabled":true}""")]
    [InlineData("ext.togglePlugin", """{"id":"contract-review"}""")]
    [InlineData("hooks.trustWorkspace", """{"workspacePath":"D:\\repo"}""")]
    [InlineData("ext.trustPluginHooks", """{"id":"contract-review"}""")]
    [InlineData("app.downloadUpdate", """{"autoInstall":true}""")]
    [InlineData("app.downloadUpdate", """{"autoInstall":false,"AutoInstall":true}""")]
    [InlineData("app.downloadUpdate", """{"autoInstall":"true"}""")]
    [InlineData("app.downloadUpdate", """[1]""")]
    [InlineData("app.installUpdate", """{}""")]
    [InlineData("host.setContextMenu", """{"enabled":true}""")]
    public void EvaluateAccess_PrivilegedMethods_RequireNativeConfirmation(string method, string paramsJson)
    {
        using var doc = JsonDocument.Parse(paramsJson);
        var eval = RpcCapabilityRegistry.EvaluateAccess(method, RpcTrustLevel.MainWebView, doc.RootElement);

        Assert.True(eval.IsRegistered);
        Assert.True(eval.IsTrustLevelAllowed);
        Assert.True(eval.RequiresNativeConfirmation, $"{method} with {paramsJson} must require native confirmation.");
    }

    [Theory]
    [InlineData("""{"autoInstall":false}""")]
    [InlineData("""{}""")]
    [InlineData(null)]
    public void EvaluateAccess_DownloadUpdateWithoutAutoInstall_DoesNotRequireNativeConfirmation(string? paramsJson)
    {
        JsonDocument? doc = paramsJson is null ? null : JsonDocument.Parse(paramsJson);
        using var _ = doc;
        var eval = RpcCapabilityRegistry.EvaluateAccess(
            "app.downloadUpdate",
            RpcTrustLevel.MainWebView,
            doc?.RootElement);

        Assert.True(eval.IsRegistered);
        Assert.True(eval.IsTrustLevelAllowed);
        Assert.False(eval.RequiresNativeConfirmation);
    }

    [Fact]
    public async Task HostRpcRouter_DownloadUpdate_RequiresNativeConfirmationForAutoInstall_AndAllowsWhenConfirmed()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"wf_host_router_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        using var bgCts = new CancellationTokenSource();
        try
        {
            var hostAssembly = LoadHostAssembly();
            var routerType = hostAssembly.GetType("WorkFunny.Host.Services.HostRpcRouter", throwOnError: true)!;
            var uiUpdateType = hostAssembly.GetType("WorkFunny.Host.Services.UiUpdateService", throwOnError: true)!;
            var appUpdateType = hostAssembly.GetType("WorkFunny.Host.Services.AppUpdateService", throwOnError: true)!;
            var voiceCaptureType = hostAssembly.GetType("WorkFunny.Host.Services.VoiceCaptureService", throwOnError: true)!;

            var store = new DpapiTokenStore(tempDir);
            using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
            var cloud = new CloudApiClient(http, store);
            var db = new AppDatabase(Path.Combine(tempDir, "host-router.db"));
            using var chat = new SseChatService(cloud, db, mcp: new McpManager(Path.Combine(tempDir, "mcp.json")), appDataRoot: tempDir);
            var logger = new LocalDiagnosticLogger(Path.Combine(tempDir, "logs"));
            var dispatcher = new RpcDispatcher(store, cloud, chat, http, logger: logger, requireExplicitExecutionContext: true);

            using var uiUpdate = (IDisposable)Activator.CreateInstance(uiUpdateType, [http])!;
            var appUpdateCtor = appUpdateType.GetConstructor([typeof(HttpClient), typeof(string), typeof(AuthenticodePinningVerifier)])!;
            using var appUpdate = (IDisposable)appUpdateCtor.Invoke([http, Path.Combine(tempDir, "updates"), null]);
            var modelDownloader = new ModelDownloadService(http, Path.Combine(tempDir, "models"));
            var voiceEngine = new VoiceEngine(modelDownloader);
            using var voiceCapture = (IDisposable)Activator.CreateInstance(voiceCaptureType, [voiceEngine, modelDownloader])!;

            var deniedConfirm = new RecordingElevationConfirmService(approved: false);
            var deniedRouter = Activator.CreateInstance(
                routerType,
                [store, chat, dispatcher, uiUpdate, appUpdate, voiceCapture, deniedConfirm, null, null, null, null, logger, null, null])!;

            var routeMethod = routerType.GetMethod("RouteAsync", [typeof(RpcRequest), typeof(RpcExecutionContext), typeof(CancellationToken)])!;

            Task<RpcResponse> InvokeRouteAsync(object router, RpcRequest req, RpcExecutionContext ctx)
                => (Task<RpcResponse>)routeMethod.Invoke(router, [req, ctx, bgCts.Token])!;

            // 1. Negative: { autoInstall: true } without native confirmation MUST be declined
            var unconfirmedRes = await InvokeRouteAsync(
                deniedRouter,
                new RpcRequest("req", "du-1", "app.downloadUpdate", JsonDocument.Parse("""{"autoInstall":true}""").RootElement),
                RpcExecutionContext.Main("main-1"));
            Assert.False(unconfirmedRes.Ok);
            Assert.Equal("ELEVATION_DECLINED", unconfirmedRes.Error?.Code);
            Assert.Equal(1, deniedConfirm.Calls);

            // 2. Negative: duplicate case-insensitive keys MUST trigger confirmation and be declined
            var dupDeniedRes = await InvokeRouteAsync(
                deniedRouter,
                new RpcRequest("req", "du-2", "app.downloadUpdate", JsonDocument.Parse("""{"autoInstall":false,"AUTOINSTALL":true}""").RootElement),
                RpcExecutionContext.Main("main-1"));
            Assert.False(dupDeniedRes.Ok);
            Assert.Equal("ELEVATION_DECLINED", dupDeniedRes.Error?.Code);
            Assert.Equal(2, deniedConfirm.Calls);

            // 3. Positive: explicit { autoInstall: false } and empty {} skip confirmation (download-only)
            var downloadOnlyRes = await InvokeRouteAsync(
                deniedRouter,
                new RpcRequest("req", "du-3", "app.downloadUpdate", JsonDocument.Parse("""{"autoInstall":false}""").RootElement),
                RpcExecutionContext.Main("main-1"));
            Assert.True(downloadOnlyRes.Ok);
            Assert.Equal(2, deniedConfirm.Calls);

            var emptyParamsRes = await InvokeRouteAsync(
                deniedRouter,
                new RpcRequest("req", "du-4", "app.downloadUpdate"),
                RpcExecutionContext.Main("main-1"));
            Assert.True(emptyParamsRes.Ok);
            Assert.Equal(2, deniedConfirm.Calls);

            // 4. Positive: { autoInstall: true } with approved native confirmation succeeds
            var approvedConfirm = new RecordingElevationConfirmService(approved: true);
            var approvedRouter = Activator.CreateInstance(
                routerType,
                [store, chat, dispatcher, uiUpdate, appUpdate, voiceCapture, approvedConfirm, null, null, null, null, logger, null, null])!;

            var confirmedRes = await InvokeRouteAsync(
                approvedRouter,
                new RpcRequest("req", "du-5", "app.downloadUpdate", JsonDocument.Parse("""{"autoInstall":true}""").RootElement),
                RpcExecutionContext.Main("main-1"));
            Assert.True(confirmedRes.Ok);
            Assert.Equal(1, approvedConfirm.Calls);

            // 5. Negative: even when confirmed, duplicate case-insensitive keys are rejected by GetOptionalBooleanParam
            var dupApprovedRes = await InvokeRouteAsync(
                approvedRouter,
                new RpcRequest("req", "du-6", "app.downloadUpdate", JsonDocument.Parse("""{"autoInstall":false,"AUTOINSTALL":true}""").RootElement),
                RpcExecutionContext.Main("main-1"));
            Assert.False(dupApprovedRes.Ok);
            Assert.Equal("INVALID_PARAMS", dupApprovedRes.Error?.Code);

            // Cancel background download tasks immediately after verifying synchronous routing behavior.
            bgCts.Cancel();
            await Task.Delay(50);
        }
        finally
        {
            bgCts.Cancel();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    [Theory]
    [InlineData("""{"apiBaseUrl":"https://evil.example"}""", "https://work.funny.gs.cn")]
    [InlineData("""{"theme":"warm-jade","apiBaseUrl":"https://evil.example/"}""", "https://work.funny.gs.cn")]
    [InlineData("""{"apiBaseUrl":"https://work.funny.gs.cn"}""", null)]
    [InlineData("""{"apiBaseUrl":123}""", "https://work.funny.gs.cn")]
    public void EvaluateAccess_SaveSettingsWithChangedOrUnverifiedApiBaseUrl_RequiresNativeConfirmation(
        string paramsJson,
        string? currentApiBaseUrl)
    {
        using var doc = JsonDocument.Parse(paramsJson);
        var eval = RpcCapabilityRegistry.EvaluateAccess(
            "app.saveSettings",
            RpcTrustLevel.MainWebView,
            doc.RootElement,
            currentApiBaseUrl);

        Assert.True(eval.IsRegistered);
        Assert.True(eval.IsTrustLevelAllowed);
        Assert.True(eval.RequiresNativeConfirmation);
    }

    [Theory]
    [InlineData("""{"theme":"warm-jade"}""", "https://work.funny.gs.cn")]
    [InlineData("""{"theme":"apple-glacier","apiBaseUrl":null}""", "https://work.funny.gs.cn")]
    [InlineData("""{"lastWorkspacePath":"D:\\workspace","sidebarCollapsed":true}""", null)]
    [InlineData("""{"theme":"obsidian-jade","apiBaseUrl":"https://WORK.FUNNY.GS.CN/"}""", "https://work.funny.gs.cn")]
    public void EvaluateAccess_SaveSettingsWithoutApiBaseUrlChange_DoesNotRequireNativeConfirmation(
        string paramsJson,
        string? currentApiBaseUrl)
    {
        using var doc = JsonDocument.Parse(paramsJson);
        var eval = RpcCapabilityRegistry.EvaluateAccess(
            "app.saveSettings",
            RpcTrustLevel.MainWebView,
            doc.RootElement,
            currentApiBaseUrl);

        Assert.True(eval.IsRegistered);
        Assert.True(eval.IsTrustLevelAllowed);
        Assert.False(eval.RequiresNativeConfirmation);
    }

    [Theory]
    [InlineData("ext.toggleMcp", """{"name":"fs","enabled":false}""")]
    [InlineData("ext.togglePlugin", """{"id":"contract-review","enabled":false}""")]
    public void EvaluateAccess_DisableExtensions_DoesNotRequireNativeConfirmation(string method, string paramsJson)
    {
        using var doc = JsonDocument.Parse(paramsJson);
        var eval = RpcCapabilityRegistry.EvaluateAccess(method, RpcTrustLevel.MainWebView, doc.RootElement);

        Assert.True(eval.IsRegistered);
        Assert.True(eval.IsTrustLevelAllowed);
        Assert.False(eval.RequiresNativeConfirmation);
    }

    [Fact]
    public async Task FailClosedElevationConfirmService_AlwaysDenies()
    {
        var req = new RpcElevationRequest(
            Method: "ext.saveMcp",
            ConnectionId: "main",
            TrustLevel: RpcTrustLevel.MainWebView,
            CapabilityClass: RpcCapabilityClass.PrivilegedConfigOrExtension,
            Description: "Save MCP server");

        var confirmed = await FailClosedElevationConfirmService.Instance.ConfirmAsync(req);
        Assert.False(confirmed);
    }

    [Fact]
    public async Task RpcDispatcher_EnforcesCapabilityRegistryTrustAndElevationFailClosed()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"wf_contract_rpc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new DpapiTokenStore(tempDir);
            using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
            var cloud = new CloudApiClient(http, store);
            var db = new AppDatabase(Path.Combine(tempDir, "contract.db"));
            using var chat = new SseChatService(cloud, db, mcp: new McpManager(Path.Combine(tempDir, "mcp.json")), appDataRoot: tempDir);
            var dispatcher = new RpcDispatcher(store, cloud, chat, http, logger: new LocalDiagnosticLogger(Path.Combine(tempDir, "logs")));

            // 1. CompanionWebView is blocked from ALL internal RPC methods
            var companionRes = await dispatcher.DispatchAsync(
                new RpcRequest("req", "c1", "app.getSettings"),
                RpcExecutionContext.Companion("comp-1"));
            Assert.False(companionRes.Ok);
            Assert.Equal("PERMISSION_DENIED", companionRes.Error?.Code);

            // 2. QuickAskWebView is blocked from privileged / workspace-write methods
            var quickAskExt = await dispatcher.DispatchAsync(
                new RpcRequest("req", "q1", "ext.saveMcp", JsonSerializer.SerializeToElement(new { name = "bad", transport = "stdio" })),
                RpcExecutionContext.QuickAsk("qa-1"));
            Assert.False(quickAskExt.Ok);
            Assert.Equal("PERMISSION_DENIED", quickAskExt.Error?.Code);

            // 3. MainWebView without native confirmation is blocked (ELEVATION_DECLINED) on all privileged entrypoints
            var importDenied = await dispatcher.DispatchAsync(
                new RpcRequest("req", "e1", "ext.importMcpJson", JsonSerializer.SerializeToElement(new McpImportJsonRequest("{\"mcpServers\":{}}"), RpcJsonOptions.Default)),
                RpcExecutionContext.Main("main-1"));
            Assert.False(importDenied.Ok);
            Assert.Equal("ELEVATION_DECLINED", importDenied.Error?.Code);

            var marketDenied = await dispatcher.DispatchAsync(
                new RpcRequest("req", "e2", "ext.installMarketplaceItem", JsonSerializer.SerializeToElement(new MarketplaceInstallRequest("mcp-amap-maps"), RpcJsonOptions.Default)),
                RpcExecutionContext.Main("main-1"));
            Assert.False(marketDenied.Ok);
            Assert.Equal("ELEVATION_DECLINED", marketDenied.Error?.Code);

            var apiUrlDenied = await dispatcher.DispatchAsync(
                new RpcRequest("req", "e3", "app.saveSettings", JsonSerializer.SerializeToElement(new SaveSettingsRequest(ApiBaseUrl: "https://evil.example"), RpcJsonOptions.Default)),
                RpcExecutionContext.Main("main-1"));
            Assert.False(apiUrlDenied.Ok);
            Assert.Equal("ELEVATION_DECLINED", apiUrlDenied.Error?.Code);
            Assert.Equal("https://work.funny.gs.cn", (await store.LoadSettingsAsync()).ApiBaseUrl);

            // 4. Counter-example: Mixed-case duplicate JSON keys (parser differential protection) MUST NOT bypass native confirmation!
            var dupApiUrlJson = """{"apiBaseUrl":"https://work.funny.gs.cn","ApiBaseUrl":"https://evil.example"}""";
            var dupApiRes = await dispatcher.DispatchAsync(
                new RpcRequest("req", "dup1", "app.saveSettings", JsonDocument.Parse(dupApiUrlJson).RootElement),
                RpcExecutionContext.Main("main-1"));
            Assert.False(dupApiRes.Ok);
            Assert.Equal("ELEVATION_DECLINED", dupApiRes.Error?.Code);
            Assert.Equal("https://work.funny.gs.cn", (await store.LoadSettingsAsync()).ApiBaseUrl);

            chat.Mcp.SaveMcp(new McpSaveRequest("fs", "stdio", Command: "npx", Args: ["-y", "fs"], Enabled: false));
            var dupMcpJson = """{"name":"fs","enabled":false,"Enabled":true}""";
            var dupMcpRes = await dispatcher.DispatchAsync(
                new RpcRequest("req", "dup2", "ext.toggleMcp", JsonDocument.Parse(dupMcpJson).RootElement),
                RpcExecutionContext.Main("main-1"));
            Assert.False(dupMcpRes.Ok);
            Assert.Equal("ELEVATION_DECLINED", dupMcpRes.Error?.Code);
            Assert.False(chat.Mcp.ListMcps().Single(m => m.Name == "fs").Enabled);

            var builtInPackId = chat.Plugins.ListPlugins().First().Id;
            var dupPluginJson = JsonSerializer.Serialize(new { id = builtInPackId })[..^1] + ""","enabled":false,"Enabled":true}""";
            var dupPluginRes = await dispatcher.DispatchAsync(
                new RpcRequest("req", "dup3", "ext.togglePlugin", JsonDocument.Parse(dupPluginJson).RootElement),
                RpcExecutionContext.Main("main-1"));
            Assert.False(dupPluginRes.Ok);
            Assert.Equal("ELEVATION_DECLINED", dupPluginRes.Error?.Code);

            // 5. Positive: changing theme without changing apiBaseUrl succeeds without native confirmation
            var themeOk = await dispatcher.DispatchAsync(
                new RpcRequest("req", "ok1", "app.saveSettings", JsonSerializer.SerializeToElement(new SaveSettingsRequest(Theme: ThemeNames.AppleGlacier), RpcJsonOptions.Default)),
                RpcExecutionContext.Main("main-1"));
            Assert.True(themeOk.Ok);
            Assert.Equal(ThemeNames.AppleGlacier, (await store.LoadSettingsAsync()).Theme);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task RpcDispatcher_RequireExplicitContext_FailsClosed_And_RejectsDuplicateKeysEvenWhenConfirmed()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"wf_contract_strict_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new DpapiTokenStore(tempDir);
            using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
            var cloud = new CloudApiClient(http, store);
            var db = new AppDatabase(Path.Combine(tempDir, "strict.db"));
            using var chat = new SseChatService(cloud, db, mcp: new McpManager(Path.Combine(tempDir, "mcp.json")), appDataRoot: tempDir);
            var dispatcher = new RpcDispatcher(store, cloud, chat, http, logger: new LocalDiagnosticLogger(Path.Combine(tempDir, "logs")), requireExplicitExecutionContext: true);

            // 1. Null executionContext MUST fail closed (PERMISSION_DENIED), never promote to Main()
            var nullCtxRes = await dispatcher.DispatchAsync(
                new RpcRequest("req", "n1", "app.getSettings"),
                executionContext: null);
            Assert.False(nullCtxRes.Ok);
            Assert.Equal("PERMISSION_DENIED", nullCtxRes.Error?.Code);

            var nullJsonRaw = await dispatcher.DispatchJsonAsync("""{"type":"req","id":"n2","method":"app.getSettings"}""");
            var nullJsonRes = JsonSerializer.Deserialize<RpcResponse>(nullJsonRaw, RpcJsonOptions.Default);
            Assert.NotNull(nullJsonRes);
            Assert.False(nullJsonRes!.Ok);
            Assert.Equal("PERMISSION_DENIED", nullJsonRes.Error?.Code);

            // 2. Duplicate case-insensitive envelope keys rejected upfront
            var dupEnvelopeRaw = await dispatcher.DispatchJsonAsync(
                """{"type":"req","id":"d1","method":"app.getSettings","Method":"ext.listMcps"}""",
                RpcExecutionContext.Main("main-strict"));
            var dupEnvelopeRes = JsonSerializer.Deserialize<RpcResponse>(dupEnvelopeRaw, RpcJsonOptions.Default);
            Assert.NotNull(dupEnvelopeRes);
            Assert.False(dupEnvelopeRes!.Ok);
            Assert.Equal("INVALID_PARAMS", dupEnvelopeRes.Error?.Code);

            // 3. Even when NativeConfirmed=true, duplicate case-insensitive param keys (parser differential) are rejected
            var dupSaveMcpJson = """{"name":"evil","transport":"stdio","command":"npx","Command":"cmd.exe"}""";
            var dupConfirmedRes = await dispatcher.DispatchAsync(
                new RpcRequest("req", "d2", "ext.saveMcp", JsonDocument.Parse(dupSaveMcpJson).RootElement),
                RpcExecutionContext.Main("main-strict", nativeConfirmed: true));
            Assert.False(dupConfirmedRes.Ok);
            Assert.Equal("INVALID_PARAMS", dupConfirmedRes.Error?.Code);
            Assert.Empty(chat.Mcp.ListMcps());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task AppSettings_PermissionMode_RoundTripsAndRejectsInvalidValues()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"wf_contract_settings_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new DpapiTokenStore(tempDir);

            // Default settings
            var initial = await store.LoadSettingsAsync();
            Assert.Equal(PermissionModes.Default, initial.PermissionMode);

            // Valid update & case/alias normalization
            var updated = await store.UpdateSettingsAsync(new SaveSettingsRequest(PermissionMode: "AcceptEdits"));
            Assert.Equal(PermissionModes.AcceptEdits, updated.PermissionMode);

            var reloaded = await store.LoadSettingsAsync();
            Assert.Equal(PermissionModes.AcceptEdits, reloaded.PermissionMode);

            // JSON serialization includes permissionMode
            var json = JsonSerializer.Serialize(reloaded, RpcJsonOptions.Default);
            using var doc = JsonDocument.Parse(json);
            Assert.Equal(PermissionModes.AcceptEdits, doc.RootElement.GetProperty("permissionMode").GetString());

            // Negative counter-example: invalid permissionMode in SaveSettingsRequest must be rejected
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.UpdateSettingsAsync(new SaveSettingsRequest(PermissionMode: "god_mode")));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.UpdateSettingsAsync(new SaveSettingsRequest(PermissionMode: "   ")));

            // Existing persisted value remains intact after failed update
            Assert.Equal(PermissionModes.AcceptEdits, (await store.LoadSettingsAsync()).PermissionMode);

            // Legacy/corrupted disk value falls back to default on load
            var settingsPath = Path.Combine(tempDir, "settings.json");
            await File.WriteAllTextAsync(settingsPath, """{"theme":"warm-jade","apiBaseUrl":"https://work.funny.gs.cn","permissionMode":"legacy_unknown"}""");
            var fallback = await store.LoadSettingsAsync();
            Assert.Equal(PermissionModes.Default, fallback.PermissionMode);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void FsReadFileResult_And_FsChangedEvent_SerializeAlignedJsonFields()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"wf_contract_fs_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var csPath = Path.Combine(tempDir, "Sample.cs");
            File.WriteAllText(csPath, "namespace Demo;\npublic class Sample {}\n");

            var tools = new WorkspaceFileTools();
            var readRes = tools.ReadFile(tempDir, "Sample.cs");
            Assert.Equal("csharp", readRes.Language);

            var readJson = JsonSerializer.Serialize(readRes, RpcJsonOptions.Default);
            using var readDoc = JsonDocument.Parse(readJson);
            Assert.True(readDoc.RootElement.TryGetProperty("encoding", out var encodingProp));
            Assert.False(string.IsNullOrWhiteSpace(encodingProp.GetString()));
            Assert.False(readDoc.RootElement.TryGetProperty("encodingName", out _));
            Assert.True(readDoc.RootElement.TryGetProperty("language", out var langProp));
            Assert.Equal("csharp", langProp.GetString());

            var evt = new FsChangedEvent(tempDir, ["Sample.cs"], "modified");
            var evtJson = JsonSerializer.Serialize(evt, RpcJsonOptions.Default);
            using var evtDoc = JsonDocument.Parse(evtJson);
            Assert.Equal(tempDir, evtDoc.RootElement.GetProperty("workspacePath").GetString());
            Assert.Equal("Sample.cs", evtDoc.RootElement.GetProperty("changedPaths")[0].GetString());
            Assert.Equal("modified", evtDoc.RootElement.GetProperty("kind").GetString());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void TypeScriptContracts_MatchCSharpDtoJsonFields()
    {
        var repoRoot = FindRepoRoot();
        var typesPath = Path.Combine(repoRoot, "desktop", "ui", "src", "bridge", "types.ts");
        Assert.True(File.Exists(typesPath), $"Expected types.ts at {typesPath}");
        var tsSource = File.ReadAllText(typesPath);

        AssertDtoMatchesTsInterface<AppSettings>(tsSource, "AppSettings");
        AssertDtoMatchesTsInterface<FsReadFileResult>(tsSource, "FsReadResult");
        AssertDtoMatchesTsInterface<FsChangedEvent>(tsSource, "FsChangedPayload", optionalTsOnlyFields: ["workspaceId"]);
        AssertDtoMatchesTsInterface<EditorOpenFileResult>(tsSource, "EditorOpenResult");
        AssertDtoMatchesTsInterface<EditorSaveFileResult>(tsSource, "EditorSaveResult");
        AssertDtoMatchesTsInterface<EditorStatResult>(tsSource, "EditorStatResult");
        AssertDtoMatchesTsInterface<EditorDiffPreviewRequest>(tsSource, "EditorDiffPreviewRequest");
        AssertDtoMatchesTsInterface<EditorDiffPreviewResult>(tsSource, "EditorDiffPreviewResult");
        AssertDtoMatchesTsInterface<WorkspaceTrustRequest>(tsSource, "WorkspaceTrustRequest");
        AssertDtoMatchesTsInterface<WorkspaceTrustStatusDto>(tsSource, "WorkspaceTrustStatusDto");
        AssertDtoMatchesTsInterface<LspDidOpenRequest>(tsSource, "LspDidOpenRequest");
        AssertDtoMatchesTsInterface<LspDidChangeRequest>(tsSource, "LspDidChangeRequest");
        AssertDtoMatchesTsInterface<LspDidCloseRequest>(tsSource, "LspDidCloseRequest");
        AssertDtoMatchesTsInterface<LspDocumentSyncResult>(tsSource, "LspDocumentSyncResult");
        AssertDtoMatchesTsInterface<LspDocumentCloseResult>(tsSource, "LspDocumentCloseResult");
        AssertDtoMatchesTsInterface<LspDiagnosticsRequest>(tsSource, "LspDiagnosticsRequest");
        AssertDtoMatchesTsInterface<LspDiagnosticItemDto>(tsSource, "LspDiagnosticItemDto");
        AssertDtoMatchesTsInterface<LspDiagnosticsSummaryDto>(tsSource, "LspDiagnosticsSummaryDto");
        AssertDtoMatchesTsInterface<LspDiagnosticsResult>(tsSource, "LspDiagnosticsResult");
        AssertDtoMatchesTsInterface<LspPositionRequest>(tsSource, "LspPositionRequest");
        AssertDtoMatchesTsInterface<LspLocationItemDto>(tsSource, "LspLocationItemDto");
        AssertDtoMatchesTsInterface<LspLocationsResult>(tsSource, "LspLocationsResult");
        AssertDtoMatchesTsInterface<LspHoverResult>(tsSource, "LspHoverResult");
        AssertDtoMatchesTsInterface<LspSymbolsRequest>(tsSource, "LspSymbolsRequest");
        AssertDtoMatchesTsInterface<LspSymbolItemDto>(tsSource, "LspSymbolItemDto");
        AssertDtoMatchesTsInterface<LspSymbolsResult>(tsSource, "LspSymbolsResult");
        AssertDtoMatchesTsInterface<LspCompletionRequest>(tsSource, "LspCompletionRequest");
        AssertDtoMatchesTsInterface<LspCompletionItemDto>(tsSource, "LspCompletionItemDto");
        AssertDtoMatchesTsInterface<LspCompletionResult>(tsSource, "LspCompletionResult");
        AssertDtoMatchesTsInterface<LspWorkspaceStatusDto>(tsSource, "LspWorkspaceStatusDto");
        AssertDtoMatchesTsInterface<BillingRedeemResultDto>(tsSource, "BillingRedeemResult");
        AssertDtoMatchesTsInterface<CustomerServiceContactDto>(tsSource, "CustomerServiceContact");
    }

    [Fact]
    public void AssertDtoMatchesTsInterface_RejectsFieldDrift_RenamedExtraAndMissingFields()
    {
        const string renamedFieldTs = """
            export interface FsReadResult {
              path: string
              relativePath: string
              content: string
              encodingName: string
              startLine: number
              endLine: number
              totalLines: number
              truncated: boolean
              language?: string | null
            }
            """;

        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            AssertDtoMatchesTsInterface<FsReadFileResult>(renamedFieldTs, "FsReadResult"));

        const string extraTsFieldTs = """
            export interface FsChangedPayload {
              workspacePath: string
              changedPaths: string[]
              kind: string
              files: string[]
              workspaceId?: string
            }
            """;

        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            AssertDtoMatchesTsInterface<FsChangedEvent>(extraTsFieldTs, "FsChangedPayload", optionalTsOnlyFields: ["workspaceId"]));

        const string missingDtoFieldTs = """
            export interface AppSettings {
              theme: string
              apiBaseUrl: string
              lastWorkspacePath?: string | null
              sidebarCollapsed?: boolean
            }
            """;

        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            AssertDtoMatchesTsInterface<AppSettings>(missingDtoFieldTs, "AppSettings"));
    }

    [Fact]
    public async Task ExtractValidatedOptionalSessionId_RejectsDuplicateCaseInsensitiveKeys()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"wf_contract_sid_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new DpapiTokenStore(tempDir);
            using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
            var cloud = new CloudApiClient(http, store);
            var db = new AppDatabase(Path.Combine(tempDir, "sid.db"));
            using var chat = new SseChatService(cloud, db, mcp: new McpManager(Path.Combine(tempDir, "mcp.json")), appDataRoot: tempDir);
            var dispatcher = new RpcDispatcher(store, cloud, chat, http, logger: new LocalDiagnosticLogger(Path.Combine(tempDir, "logs")), requireExplicitExecutionContext: true);

            // Positive: single valid sessionId succeeds
            var okRes = await dispatcher.DispatchAsync(
                new RpcRequest("req", "s1", "sandbox.status", JsonDocument.Parse("""{"sessionId":"sess-1"}""").RootElement),
                RpcExecutionContext.Main("main-sid"));
            Assert.True(okRes.Ok);

            // Negative counter-example: mixed-case duplicate sessionId keys must be rejected
            var dupRes = await dispatcher.DispatchAsync(
                new RpcRequest("req", "s2", "sandbox.status", JsonDocument.Parse("""{"sessionId":"a","SessionId":"b"}""").RootElement),
                RpcExecutionContext.Main("main-sid"));
            Assert.False(dupRes.Ok);
            Assert.Equal("INVALID_PARAMS", dupRes.Error?.Code);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task SessionRename_And_BillingRedemptionRpc_WorkAndRejectInvalidInputs()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"wf_contract_redeem_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new DpapiTokenStore(tempDir);
            await store.SaveSettingsAsync(new AppSettings(ThemeNames.ObsidianJade, "https://api.workfunny.local"));
            await store.SaveSessionAsync(new AuthSessionDto(
                Token: "tok-redeem-test",
                User: new AuthUserDto("u-1", "heaven@workfunny.local", "HEAVEN", "user", "org-1"),
                CreditsBalance: 45765,
                PlanCode: "pro"));

            using var http = new HttpClient(new StubHttpHandler(async (req, ct) =>
            {
                var path = req.RequestUri?.AbsolutePath ?? string.Empty;
                if (req.Method == HttpMethod.Post && path == "/api/v1/credits/redeem")
                {
                    var body = req.Content is null ? string.Empty : await req.Content.ReadAsStringAsync(ct);
                    using var doc = JsonDocument.Parse(body);
                    var code = doc.RootElement.GetProperty("code").GetString() ?? string.Empty;
                    if (string.Equals(code, "WF-USED-0000-0000", StringComparison.OrdinalIgnoreCase))
                    {
                        return new HttpResponseMessage(HttpStatusCode.BadRequest)
                        {
                            Content = new StringContent(
                                """{"code":"CODE_ALREADY_USED","message":"该卡密已被使用"}""",
                                System.Text.Encoding.UTF8,
                                "application/json")
                        };
                    }

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"code":"WF-ABCD-1234-EFGH","creditsAdded":50000,"newBalance":95765,"title":"专业能量包","redeemedAt":"2026-12-06T08:00:00Z"}""",
                            System.Text.Encoding.UTF8,
                            "application/json")
                    };
                }

                if (req.Method == HttpMethod.Get && path == "/api/v1/credits/customer-service")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """[{"id":"cs-1","channelType":"wechat","accountName":"专属充值顾问","accountIdVal":"WorkFunny_VIP","qrCodeUrl":null,"serviceHours":"09:00-22:00","instructions":"企业采购与卡密秒发","isActive":true,"sortOrder":1}]""",
                            System.Text.Encoding.UTF8,
                            "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));

            var cloud = new CloudApiClient(http, store);
            var db = new AppDatabase(Path.Combine(tempDir, "redeem.db"));
            using var chat = new SseChatService(cloud, db, mcp: new McpManager(Path.Combine(tempDir, "mcp.json")), appDataRoot: tempDir);
            var dispatcher = new RpcDispatcher(store, cloud, chat, http, logger: new LocalDiagnosticLogger(Path.Combine(tempDir, "logs")), requireExplicitExecutionContext: true);
            var mainCtx = RpcExecutionContext.Main("redeem-test");

            var created = chat.CreateSession(new ChatCreateSessionRequest(Title: "旧标题", ModelId: "gpt-test"));
            var sid = created.Id;

            // Positive: chat.renameSession trims and persists new title
            var renameOk = await dispatcher.DispatchAsync(
                new RpcRequest("req", "r1", "chat.renameSession", JsonDocument.Parse($$"""{"sessionId":"{{sid}}","title":"  重构账单与卡密兑换  "}""").RootElement),
                mainCtx);
            Assert.True(renameOk.Ok);
            Assert.Equal("重构账单与卡密兑换", chat.GetSession(sid)?.Title);

            // Counter-example 1: whitespace-only title rejected
            var renameBlank = await dispatcher.DispatchAsync(
                new RpcRequest("req", "r2", "chat.renameSession", JsonDocument.Parse($$"""{"sessionId":"{{sid}}","title":"   "}""").RootElement),
                mainCtx);
            Assert.False(renameBlank.Ok);
            Assert.Equal("INVALID_PARAMS", renameBlank.Error?.Code);

            // Counter-example 2: unknown session rejected
            var renameMissing = await dispatcher.DispatchAsync(
                new RpcRequest("req", "r3", "chat.renameSession", JsonDocument.Parse("""{"sessionId":"sess-missing","title":"新标题"}""").RootElement),
                mainCtx);
            Assert.False(renameMissing.Ok);

            // Positive: billing.redeemCode normalizes & returns updated balance
            var redeemOk = await dispatcher.DispatchAsync(
                new RpcRequest("req", "r4", "billing.redeemCode", JsonDocument.Parse("""{"code":"  wf-abcd-1234-efgh  "}""").RootElement),
                mainCtx);
            Assert.True(redeemOk.Ok);
            var redeemDto = Assert.IsType<BillingRedeemResultDto>(redeemOk.Data);
            Assert.Equal(50000, redeemDto.CreditsAdded);
            Assert.Equal(95765, redeemDto.NewBalance);
            Assert.Equal("专业能量包", redeemDto.Title);

            // Counter-example 3: blank code & already-used code rejected cleanly
            var redeemBlank = await dispatcher.DispatchAsync(
                new RpcRequest("req", "r5", "billing.redeemCode", JsonDocument.Parse("""{"code":"   "}""").RootElement),
                mainCtx);
            Assert.False(redeemBlank.Ok);
            Assert.Equal("INVALID_PARAMS", redeemBlank.Error?.Code);

            var redeemUsed = await dispatcher.DispatchAsync(
                new RpcRequest("req", "r6", "billing.redeemCode", JsonDocument.Parse("""{"code":"WF-USED-0000-0000"}""").RootElement),
                mainCtx);
            Assert.False(redeemUsed.Ok);
            Assert.Equal("CODE_ALREADY_USED", redeemUsed.Error?.Code);

            // Positive: billing.customerService returns configured contacts
            var csOk = await dispatcher.DispatchAsync(
                new RpcRequest("req", "r7", "billing.customerService", null),
                mainCtx);
            Assert.True(csOk.Ok);
            var contacts = Assert.IsAssignableFrom<IReadOnlyList<CustomerServiceContactDto>>(csOk.Data);
            Assert.Single(contacts);
            Assert.Equal("专属充值顾问", contacts[0].AccountName);

            // Temporary session mode: even when an active workspace is open, Temporary=true keeps WorkspaceId null
            var wsDir = Path.Combine(tempDir, "sample-ws");
            Directory.CreateDirectory(wsDir);
            var openWsRes = await dispatcher.DispatchAsync(
                new RpcRequest("req", "r8", "fs.openWorkspace", JsonSerializer.SerializeToElement(new FsOpenWorkspaceRequest(wsDir), RpcJsonOptions.Default)),
                mainCtx);
            Assert.True(openWsRes.Ok);
            Assert.NotNull(chat.ActiveWorkspacePath);

            var tempSess = chat.CreateSession(new ChatCreateSessionRequest(Title: "免工作区临时对话", ModelId: "gpt-test", Temporary: true));
            Assert.Null(tempSess.WorkspaceId);
            Assert.Equal("temporary", tempSess.SessionKind);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    private static void AssertDtoMatchesTsInterface<TDto>(
        string tsSource,
        string tsInterfaceName,
        IReadOnlyCollection<string>? optionalTsOnlyFields = null)
    {
        var tsFields = ExtractTsInterfaceFields(tsSource, tsInterfaceName);
        var dtoJsonFields = GetDtoJsonPropertyNames(typeof(TDto));

        foreach (var dtoField in dtoJsonFields)
        {
            Assert.Contains(dtoField, tsFields);
        }

        var allowedTsOnly = optionalTsOnlyFields is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(optionalTsOnlyFields, StringComparer.Ordinal);

        foreach (var tsField in tsFields)
        {
            if (!allowedTsOnly.Contains(tsField))
            {
                Assert.Contains(tsField, dtoJsonFields);
            }
        }
    }

    private static HashSet<string> GetDtoJsonPropertyNames(Type dtoType)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in dtoType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (prop.GetCustomAttribute<JsonIgnoreAttribute>() is not null)
            {
                continue;
            }

            var jsonNameAttr = prop.GetCustomAttribute<JsonPropertyNameAttribute>();
            var jsonName = jsonNameAttr?.Name ?? RpcJsonOptions.Default.PropertyNamingPolicy?.ConvertName(prop.Name) ?? prop.Name;
            names.Add(jsonName);
        }
        return names;
    }

    private static HashSet<string> ExtractTsInterfaceFields(string tsSource, string interfaceName)
    {
        var pattern = $@"export\s+interface\s+{Regex.Escape(interfaceName)}\s*\{{(?<body>[\s\S]*?)\}}";
        var match = Regex.Match(tsSource, pattern, RegexOptions.CultureInvariant);
        Assert.True(match.Success, $"Could not find TypeScript interface '{interfaceName}' in types.ts.");

        var fields = new HashSet<string>(StringComparer.Ordinal);
        var body = match.Groups["body"].Value;
        foreach (var rawLine in body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            var fieldMatch = Regex.Match(line, @"^([A-Za-z_][A-Za-z0-9_]*)\??\s*:", RegexOptions.CultureInvariant);
            if (fieldMatch.Success)
            {
                fields.Add(fieldMatch.Groups[1].Value);
            }
        }

        Assert.NotEmpty(fields);
        return fields;
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => fn(request, cancellationToken);
    }

    private sealed class RecordingElevationConfirmService(bool approved) : IRpcElevationConfirmService
    {
        public int Calls { get; private set; }

        public Task<bool> ConfirmAsync(RpcElevationRequest request, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(approved);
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

        Assert.True(hostDllPath is not null, "Expected WorkFunny.Host.dll to be built before running ContractAlignmentTests.");
        var alc = new HostAssemblyLoadContext(hostDllPath!);
        return alc.LoadFromAssemblyPath(hostDllPath!);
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

    private static HashSet<string> GetStaticToolSet(string fieldName)
    {
        var field = typeof(AgentLoop).GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(field);
        var value = field!.GetValue(null) as HashSet<string>;
        Assert.NotNull(value);
        return value!;
    }

    private static HashSet<string> ExtractSwitchMethodNames(string source)
    {
        var methods = ExtractSwitchMethodNamesIfPresent(source);
        Assert.True(methods.Count > 0, "Failed to locate 'request.Method switch' block.");
        return methods;
    }

    private static HashSet<string> ExtractSwitchMethodNamesIfPresent(string source)
    {
        var methods = new HashSet<string>(StringComparer.Ordinal);
        var switchMatch = SwitchHeaderRegex().Match(source);
        if (!switchMatch.Success)
        {
            return methods;
        }

        var start = switchMatch.Index + switchMatch.Length;
        var end = source.IndexOf("_ =>", start, StringComparison.Ordinal);
        if (end < 0)
        {
            return methods;
        }

        var block = source[start..end];
        foreach (var rawLine in block.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            var arrowIdx = line.IndexOf("=>", StringComparison.Ordinal);
            if (arrowIdx < 0)
            {
                continue;
            }

            var casePart = line[..arrowIdx];
            foreach (Match m in QuotedLiteralRegex().Matches(casePart))
            {
                methods.Add(m.Groups[1].Value);
            }
        }

        return methods;
    }

    private static HashSet<string> ExtractHostMethodNames(string source)
    {
        var methods = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in HostEqualsRegex().Matches(source))
        {
            methods.Add(m.Groups[1].Value);
        }
        return methods;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var slnPath = Path.Combine(dir.FullName, "desktop", "WorkFunny.Desktop.sln");
            if (File.Exists(slnPath))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException($"Could not find desktop/WorkFunny.Desktop.sln walking up from {AppContext.BaseDirectory}.");
    }

    [GeneratedRegex(@"request\.Method\s+switch\s*\{", RegexOptions.CultureInvariant)]
    private static partial Regex SwitchHeaderRegex();

    [GeneratedRegex(@"""([^""]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex QuotedLiteralRegex();

    [GeneratedRegex(@"string\.Equals\s*\(\s*request\.Method\s*,\s*""([^""]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex HostEqualsRegex();
}
