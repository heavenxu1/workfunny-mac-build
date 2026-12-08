using System.Net;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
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

public sealed class WebViewHubAndThemeTests : IDisposable
{
    private sealed class StubHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"wf_t901_{Guid.NewGuid():N}");

    public WebViewHubAndThemeTests()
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
    public async Task WebViewHub_RoutesResponsesOnlyToOriginator_AndBroadcastsEventsBySubscription()
    {
        using var env = CreateHubEnvironment();
        var mainMessages = new List<string>();
        var quickAskMessages = new List<string>();
        var companionMessages = new List<string>();

        env.RegisterConnection("main", RpcTrustLevel.MainWebView, mainMessages.Add, ["*"]);
        env.RegisterConnection("quick-ask", RpcTrustLevel.QuickAskWebView, quickAskMessages.Add, ["chat.*", "voice.state"]);
        env.RegisterConnection("companion", RpcTrustLevel.CompanionWebView, companionMessages.Add, ["*"]);
        env.SubscribeEvents("companion", ["*", "chat.delta"]);

        // QuickAsk sends app.getSettings -> ONLY quick-ask receives the response
        var reqJson = JsonSerializer.Serialize(
            new RpcRequest("req", "qa-1", "app.getSettings"),
            RpcJsonOptions.Default);
        await env.HandleInboundMessageAsync("quick-ask", reqJson);

        Assert.Single(quickAskMessages);
        Assert.Empty(mainMessages);
        Assert.Empty(companionMessages);

        using (var doc = JsonDocument.Parse(quickAskMessages[0]))
        {
            Assert.Equal("qa-1", doc.RootElement.GetProperty("id").GetString());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        }

        quickAskMessages.Clear();

        // Broadcast events: chat.delta -> main + quick-ask; ui.updateReady -> main only; companion -> NEVER
        env.BroadcastEvent(RpcEvent.Create("chat.delta", new { text = "hello" }));
        env.BroadcastEvent(RpcEvent.Create("voice.state", new { state = "idle" }));
        env.BroadcastEvent(RpcEvent.Create("ui.updateReady", new { version = "1.0.1" }));

        Assert.Equal(3, mainMessages.Count);
        Assert.Equal(2, quickAskMessages.Count);
        Assert.Empty(companionMessages);
    }

    [Fact]
    public async Task WebViewHub_QuickAskEnforcesStrictWhitelist_AndCompanionHasZeroRpcPermissions()
    {
        using var env = CreateHubEnvironment();
        var quickAskMessages = new List<string>();
        var companionMessages = new List<string>();

        env.RegisterConnection("quick-ask", RpcTrustLevel.QuickAskWebView, quickAskMessages.Add, ["chat.*"]);
        env.RegisterConnection("companion", RpcTrustLevel.CompanionWebView, companionMessages.Add, null);

        // Positive: QuickAsk allowed methods (app.getSettings, chat.listSessions, voice.status)
        foreach (var (id, method) in new[]
        {
            ("ok-1", "app.getSettings"),
            ("ok-2", "chat.listSessions"),
            ("ok-3", "voice.status")
        })
        {
            var json = JsonSerializer.Serialize(new RpcRequest("req", id, method), RpcJsonOptions.Default);
            await env.HandleInboundMessageAsync("quick-ask", json);
        }

        Assert.Equal(3, quickAskMessages.Count);
        foreach (var msg in quickAskMessages)
        {
            using var doc = JsonDocument.Parse(msg);
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean(), $"Expected QuickAsk to allow: {msg}");
        }

        quickAskMessages.Clear();

        // Negative counter-examples: QuickAsk must deny ext.*, editor.saveFile, fs.saveFile
        foreach (var (id, method) in new[]
        {
            ("deny-1", "ext.listMcps"),
            ("deny-2", "ext.saveMcp"),
            ("deny-3", "editor.saveFile"),
            ("deny-4", "fs.saveFile")
        })
        {
            var json = JsonSerializer.Serialize(new RpcRequest("req", id, method), RpcJsonOptions.Default);
            await env.HandleInboundMessageAsync("quick-ask", json);
        }

        Assert.Equal(4, quickAskMessages.Count);
        foreach (var msg in quickAskMessages)
        {
            using var doc = JsonDocument.Parse(msg);
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean(), $"Expected QuickAsk to deny: {msg}");
            Assert.Equal("PERMISSION_DENIED", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        // Negative counter-example: CompanionWebView has ZERO internal RPC permissions (even app.getSettings)
        var companionReq = JsonSerializer.Serialize(new RpcRequest("req", "comp-1", "app.getSettings"), RpcJsonOptions.Default);
        await env.HandleInboundMessageAsync("companion", companionReq);

        Assert.Single(companionMessages);
        using (var compDoc = JsonDocument.Parse(companionMessages[0]))
        {
            Assert.False(compDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("PERMISSION_DENIED", compDoc.RootElement.GetProperty("error").GetProperty("code").GetString());
        }
    }

    [Fact]
    public void ThemeTokenService_ParsesAllBuiltInThemesFromJson_AndFallsBackSafelyWhenMissing()
    {
        var host = LoadHostAssembly();
        var serviceType = host.GetType("WorkFunny.Host.Services.ThemeTokenService", throwOnError: true)!;
        dynamic service = Activator.CreateInstance(serviceType)!;

        var tokensPath = Path.Combine(FindRepoRoot(), "desktop", "ui", "src", "styles", "theme-tokens.json");
        Assert.True(File.Exists(tokensPath), $"Expected theme-tokens.json at {tokensPath}");

        bool loaded = service.LoadFromFile(tokensPath);
        Assert.True(loaded);

        dynamic warmJade = service.GetTheme("warm-jade");
        Assert.False((bool)warmJade.IsDark);
        Assert.Equal("#faf9f5", (string)warmJade.WindowBackground);
        Assert.Equal("#f2efe9", (string)warmJade.TitleBarBackground);
        Assert.Equal("#1b4d3e", (string)warmJade.Accent);

        dynamic appleGlacier = service.GetTheme("apple-glacier");
        Assert.False((bool)appleGlacier.IsDark);
        Assert.Equal("#f7f9fc", (string)appleGlacier.WindowBackground);
        Assert.Equal("#0071e3", (string)appleGlacier.Accent);

        dynamic obsidianJade = service.GetTheme("obsidian-jade");
        Assert.True((bool)obsidianJade.IsDark);
        Assert.Equal("#0e1218", (string)obsidianJade.WindowBackground);
        Assert.Equal("#2dd4bf", (string)obsidianJade.Accent);

        dynamic quietLuxury = service.GetTheme("quiet-luxury");
        Assert.False((bool)quietLuxury.IsDark);
        Assert.Equal("#faf8f5", (string)quietLuxury.WindowBackground);
        Assert.Equal("#c2633a", (string)quietLuxury.Accent);

        dynamic velvetGold = service.GetTheme("velvet-gold");
        Assert.True((bool)velvetGold.IsDark);
        Assert.Equal("#111215", (string)velvetGold.WindowBackground);
        Assert.Equal("#e0a96d", (string)velvetGold.Accent);

        dynamic antigravityDark = service.GetTheme("antigravity-dark");
        Assert.True((bool)antigravityDark.IsDark);
        Assert.Equal("#121316", (string)antigravityDark.WindowBackground);
        Assert.Equal("#4f8ff7", (string)antigravityDark.Accent);

        dynamic tokyoNight = service.GetTheme("tokyo-night");
        Assert.True((bool)tokyoNight.IsDark);
        Assert.Equal("#16161e", (string)tokyoNight.WindowBackground);
        Assert.Equal("#7aa2f7", (string)tokyoNight.Accent);

        dynamic nordFrost = service.GetTheme("nord-frost");
        Assert.False((bool)nordFrost.IsDark);
        Assert.Equal("#f8fafc", (string)nordFrost.WindowBackground);
        Assert.Equal("#5e81ac", (string)nordFrost.Accent);

        // Verify rgba() parsing
        var tryParseMethod = serviceType.GetMethod("TryParseCssColor", BindingFlags.Public | BindingFlags.Static)!;
        object?[] args = [(string)warmJade.BorderSubtle, (byte)0, (byte)0, (byte)0, (byte)0];
        var parsedOk = (bool)tryParseMethod.Invoke(null, args)!;
        Assert.True(parsedOk);
        Assert.Equal((byte)24, (byte)args[2]!);
        Assert.Equal((byte)26, (byte)args[3]!);
        Assert.Equal((byte)24, (byte)args[4]!);

        // Missing file / unloaded service falls back cleanly to neutral palette
        dynamic emptyService = Activator.CreateInstance(serviceType)!;
        Assert.False((bool)emptyService.LoadFromFile(Path.Combine(_tempRoot, "missing-theme-tokens.json")));
        dynamic fallback = emptyService.GetTheme("warm-jade");
        Assert.Equal("neutral-fallback", (string)fallback.ThemeId);
    }

    [Fact]
    public void DwmWindowHelper_SelectsCorrectAttributesByOsBuild_AndHandlesZeroHwndSafely()
    {
        var host = LoadHostAssembly();
        var dwmType = host.GetType("WorkFunny.Host.Services.DwmWindowHelper", throwOnError: true)!;
        var resolveMethod = dwmType.GetMethod("ResolveImmersiveDarkModeAttribute", BindingFlags.Public | BindingFlags.Static)!;
        var cornerSupportedMethod = dwmType.GetMethod("IsWindowCornerPreferenceSupported", BindingFlags.Public | BindingFlags.Static)!;
        var applyChromeMethod = dwmType.GetMethod("ApplyWindowChrome", BindingFlags.Public | BindingFlags.Static)!;

        // Pre-1809 unsupported
        Assert.Null(resolveMethod.Invoke(null, [new Version(10, 0, 17762)]));
        // Win10 1809..1909 -> attribute 19
        Assert.Equal(19, resolveMethod.Invoke(null, [new Version(10, 0, 17763)]));
        Assert.Equal(19, resolveMethod.Invoke(null, [new Version(10, 0, 18363)]));
        // Win10 20H1+ & Win11 -> attribute 20
        Assert.Equal(20, resolveMethod.Invoke(null, [new Version(10, 0, 19041)]));
        Assert.Equal(20, resolveMethod.Invoke(null, [new Version(10, 0, 22631)]));

        // Win11 corner preference (build >= 22000)
        Assert.False((bool)cornerSupportedMethod.Invoke(null, [new Version(10, 0, 19045)])!);
        Assert.True((bool)cornerSupportedMethod.Invoke(null, [new Version(10, 0, 22000)])!);
        Assert.True((bool)cornerSupportedMethod.Invoke(null, [new Version(10, 0, 26100)])!);

        // IntPtr.Zero must safely no-op
        var cornerEnumType = host.GetType("WorkFunny.Host.Services.DwmWindowCornerPreference", throwOnError: true)!;
        var roundValue = Enum.Parse(cornerEnumType, "Round");
        applyChromeMethod.Invoke(null, [IntPtr.Zero, true, roundValue, new Version(10, 0, 22631)]);
    }

    [Fact]
    public void WorkspaceReadmeImageMapping_AuthorizesWorkspaceImages_AndBlocksTraversalL0AndRemoteCsp()
    {
        var workspaceDir = Path.Combine(_tempRoot, "workspace");
        var docsDir = Path.Combine(workspaceDir, "docs");
        var userProfileDir = Path.Combine(_tempRoot, "userprofile");
        var sshDir = Path.Combine(userProfileDir, ".ssh");
        var outsideDir = Path.Combine(_tempRoot, "outside");

        Directory.CreateDirectory(docsDir);
        Directory.CreateDirectory(sshDir);
        Directory.CreateDirectory(outsideDir);

        var validPng = Path.Combine(docsDir, "arch.png");
        var validGif = Path.Combine(docsDir, "demo.gif");
        var validText = Path.Combine(docsDir, "notes.txt");
        var sshImage = Path.Combine(sshDir, "id_rsa.png");
        var outsideImage = Path.Combine(outsideDir, "secret.png");

        File.WriteAllBytes(validPng, [0x89, 0x50, 0x4E, 0x47]);
        File.WriteAllBytes(validGif, "GIF89a"u8.ToArray());
        File.WriteAllText(validText, "not an image");
        File.WriteAllBytes(sshImage, [1, 2, 3]);
        File.WriteAllBytes(outsideImage, [4, 5, 6]);

        var resolver = new SafePathResolver(new SafePathResolverOptions
        {
            UserProfileDir = userProfileDir
        });

        // Positive: valid workspace relative images
        Assert.True(WebViewSecurityPolicy.IsWorkspaceReadmeImageRequestUri("https://app.workfunny.local/__workspace/image/docs/arch.png"));
        Assert.True(WebViewSecurityPolicy.TryResolveWorkspaceReadmeImage(
            workspaceDir,
            "https://app.workfunny.local/__workspace/image/docs/arch.png",
            resolver,
            isDebugBuild: false,
            devUrl: null,
            out var resolvedPng,
            out var pngMime,
            out var pngStatus,
            out _));
        Assert.Equal(Path.GetFullPath(validPng), resolvedPng);
        Assert.Equal("image/png", pngMime);
        Assert.Equal(200, pngStatus);

        Assert.True(WebViewSecurityPolicy.TryResolveWorkspaceReadmeImage(
            workspaceDir,
            "https://app.workfunny.local/__workspace/image/docs/demo.gif",
            resolver,
            isDebugBuild: false,
            devUrl: null,
            out _,
            out var gifMime,
            out var gifStatus,
            out _));
        Assert.Equal("image/gif", gifMime);
        Assert.Equal(200, gifStatus);

        // Negative counter-examples: traversal, L0, non-image extension, untrusted origin, missing file
        var forbiddenUris = new[]
        {
            "https://app.workfunny.local/__workspace/image/../outside/secret.png",
            "https://app.workfunny.local/__workspace/image/%2e%2e/outside/secret.png",
            @"https://app.workfunny.local/__workspace/image/..\outside\secret.png",
            "https://app.workfunny.local/__workspace/image/docs/notes.txt",
            "https://app.workfunny.local/__workspace/image/../../userprofile/.ssh/id_rsa.png",
            "https://evil.com/__workspace/image/docs/arch.png"
        };

        foreach (var badUri in forbiddenUris)
        {
            var ok = WebViewSecurityPolicy.TryResolveWorkspaceReadmeImage(
                workspaceDir,
                badUri,
                resolver,
                isDebugBuild: false,
                devUrl: null,
                out _,
                out _,
                out var statusCode,
                out _);
            Assert.False(ok, $"Expected forbidden URI to be rejected: {badUri}");
            Assert.Equal(403, statusCode);
        }

        // Missing image inside workspace -> 404
        Assert.False(WebViewSecurityPolicy.TryResolveWorkspaceReadmeImage(
            workspaceDir,
            "https://app.workfunny.local/__workspace/image/docs/missing.png",
            resolver,
            isDebugBuild: false,
            devUrl: null,
            out _,
            out _,
            out var missingStatus,
            out _));
        Assert.Equal(404, missingStatus);

        // Production CSP still blocks remote <img> while allowing 'self'
        var csp = WebViewSecurityPolicy.ProductionContentSecurityPolicy;
        Assert.Contains("img-src 'self' data: blob:", csp);
        Assert.DoesNotContain("https:", csp, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("http:", csp, StringComparison.OrdinalIgnoreCase);
    }

    private HubTestHarness CreateHubEnvironment()
    {
        var host = LoadHostAssembly();
        var store = new DpapiTokenStore(_tempRoot);
        var http = new HttpClient(new StubHttpHandler());
        var cloud = new CloudApiClient(http, store);
        var db = new AppDatabase(Path.Combine(_tempRoot, $"hub_{Guid.NewGuid():N}.db"));
        var chat = new SseChatService(cloud, db, mcp: new McpManager(Path.Combine(_tempRoot, "mcp.json")), appDataRoot: _tempRoot);
        var logger = new LocalDiagnosticLogger(Path.Combine(_tempRoot, "logs"));
        var dispatcher = new RpcDispatcher(store, cloud, chat, http, logger, FailClosedElevationConfirmService.Instance, requireExplicitExecutionContext: true);

        var uiUpdateType = host.GetType("WorkFunny.Host.Services.UiUpdateService", throwOnError: true)!;
        var appUpdateType = host.GetType("WorkFunny.Host.Services.AppUpdateService", throwOnError: true)!;
        var voiceServiceType = host.GetType("WorkFunny.Host.Services.VoiceCaptureService", throwOnError: true)!;
        var routerType = host.GetType("WorkFunny.Host.Services.HostRpcRouter", throwOnError: true)!;
        var hubType = host.GetType("WorkFunny.Host.Services.WebViewHub", throwOnError: true)!;

        var uiUpdate = Activator.CreateInstance(uiUpdateType, [http])!;
        var appUpdate = Activator.CreateInstance(appUpdateType, [http, null, new AuthenticodePinningVerifier()])!;
        var voiceService = Activator.CreateInstance(voiceServiceType, [chat.Voice, chat.Models])!;

        var router = Activator.CreateInstance(routerType, [
            store,
            chat,
            dispatcher,
            uiUpdate,
            appUpdate,
            voiceService,
            FailClosedElevationConfirmService.Instance,
            null,
            null,
            null,
            null,
            logger,
            null,
            null
        ])!;

        var hub = Activator.CreateInstance(hubType, [router, logger, null])!;
        return new HubTestHarness(hub, uiUpdate, appUpdate, voiceService, chat, http);
    }

    private sealed class HubTestHarness(
        object hub,
        object uiUpdate,
        object appUpdate,
        object voiceService,
        SseChatService chat,
        HttpClient http) : IDisposable
    {
        private readonly dynamic _hub = hub;

        public void RegisterConnection(string connectionId, RpcTrustLevel trustLevel, Action<string> sendJson, IEnumerable<string>? subscribedEvents)
            => _hub.RegisterConnection(connectionId, trustLevel, sendJson, subscribedEvents);

        public void SubscribeEvents(string connectionId, IEnumerable<string> eventNames)
            => _hub.SubscribeEvents(connectionId, eventNames);

        public Task HandleInboundMessageAsync(string connectionId, string rawJson)
            => (Task)_hub.HandleInboundMessageAsync(connectionId, rawJson, CancellationToken.None);

        public void BroadcastEvent(RpcEvent evt)
            => _hub.BroadcastEvent(evt);

        public void Dispose()
        {
            (_hub as IDisposable)?.Dispose();
            (uiUpdate as IDisposable)?.Dispose();
            (appUpdate as IDisposable)?.Dispose();
            (voiceService as IDisposable)?.Dispose();
            chat.Dispose();
            http.Dispose();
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

        Assert.True(hostDllPath is not null, "Expected WorkFunny.Host.dll to be built before running WebViewHubAndThemeTests.");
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
