using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Diagnostics;
using WorkFunny.Engine.Models;
using WorkFunny.Engine.Rpc;
using WorkFunny.Engine.Tools;
using WorkFunny.Host.Services;
using WorkFunny.Host.Views;

namespace WorkFunny.Host;

public partial class MainWindow : Window
{
#if DEBUG
    private const bool IsDebugBuild = true;
#else
    private const bool IsDebugBuild = false;
#endif

    private const string MainConnectionId = "main";
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly HttpClientChannels _httpChannels = new();
    private readonly DpapiTokenStore _tokenStore;
    private readonly CloudApiClient _cloudApi;
    private readonly SseChatService _chatService;
    private readonly HostElevationConfirmService _elevationConfirmService;
    private readonly RpcDispatcher _rpcDispatcher;
    private readonly UiUpdateService _uiUpdateService;
    private readonly AppUpdateService _appUpdateService;
    private readonly VoiceCaptureService _voiceCaptureService;
    private readonly HostRpcRouter _hostRpcRouter;
    private readonly WebViewHub _webViewHub;
    private readonly ThemeTokenService _themeTokenService = new();
    private readonly SafePathResolver _pathResolver = new();
    private readonly ScreenCaptureService _screenCaptureService = new();
    private readonly BridgeBlobUploadRegistry _blobUploadRegistry = new();
    private readonly ClipboardReaderService _clipboardReader = new();
    private readonly AppLifetime _lifetime;
    private readonly TrayAndNotificationService _trayService;
    private readonly GlobalHotkeyService _hotkeyService;
    private readonly TaskCompletionSource<CoreWebView2Environment> _webViewEnvTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string? _devUrl;
    private ThemeShellPalette _currentThemePalette;

    private readonly List<Window> _activeNotificationPopups = [];
    private CoreWebView2Environment? _webViewEnvironment;
    private QuickAskWindow? _quickAskWindow;
    private readonly WebView2CompanionBridge _companionBridge;
    private App? _subscribedApp;
    private bool _webViewReady;
    private bool _mainNavigationCompleted;
    private volatile bool _isDevServerMode;
    private volatile string _currentUiRootDir = string.Empty;
    private DateTimeOffset _lastFocusBillingRefresh = DateTimeOffset.MinValue;
    private readonly bool _closeToTrayEnabled = true;

    public MainWindow()
    {
        InitializeComponent();

#if DEBUG
        var rawDevUrl = Environment.GetEnvironmentVariable("WORKFUNNY_UI_DEV_URL");
        _devUrl = WebViewSecurityPolicy.ResolveAllowedDevOrigin(rawDevUrl, IsDebugBuild) is not null
            ? rawDevUrl!.Trim()
            : null;
#else
        _devUrl = null;
#endif

        _tokenStore = new DpapiTokenStore();
        _cloudApi = new CloudApiClient(_httpChannels.ControlApiHttpClient, _httpChannels.SseStreamHttpClient, _tokenStore);
        var modelDownloads = new ModelDownloadService(_httpChannels.AssetDownloadHttpClient);
        _chatService = new SseChatService(_cloudApi, models: modelDownloads);
        _companionBridge = new WebView2CompanionBridge(
            Dispatcher,
            CompanionWebView,
            environmentProvider: null,
            ShowCompanionBrowserPane);
        _chatService.AttachBrowserBridge(_companionBridge);
        _chatService.Skills.EnableHotReload();
        _elevationConfirmService = new HostElevationConfirmService(
            Dispatcher,
            () => this,
            async ct => (await _tokenStore.LoadSettingsAsync(ct).ConfigureAwait(false)).ApiBaseUrl,
            LocalDiagnosticLogger.Default);
        _rpcDispatcher = new RpcDispatcher(
            _tokenStore,
            _cloudApi,
            _chatService,
            _httpChannels.ControlApiHttpClient,
            LocalDiagnosticLogger.Default,
            _elevationConfirmService,
            requireExplicitExecutionContext: true);
        _lifetime = (Application.Current as App)?.Lifetime
            ?? new AppLifetime(createDefaultJobObject: true, logger: LocalDiagnosticLogger.Default);
        _trayService = new TrayAndNotificationService(
            onShowMainWindow: () => _ = Dispatcher.InvokeAsync(ShowAndActivateFromTray),
            onOpenQuickAsk: () => _ = Dispatcher.InvokeAsync(ShowOrToggleQuickAskAsync),
            onExitRequested: () => _ = _lifetime.ExitAsync("tray_exit"),
            logger: LocalDiagnosticLogger.Default);
        _hotkeyService = new GlobalHotkeyService(LocalDiagnosticLogger.Default);
        _hotkeyService.HotkeyPressed += () => _ = Dispatcher.InvokeAsync(ShowOrToggleQuickAskAsync);

        _uiUpdateService = new UiUpdateService(_httpChannels.AssetDownloadHttpClient);
        _appUpdateService = new AppUpdateService(
            _httpChannels.AssetDownloadHttpClient,
            downloadDir: null,
            WorkFunny.Engine.Updates.AuthenticodePinningVerifier.CreateHostVerifier(),
            onRequestForceExit: () =>
            {
                _lifetime.MarkForceExit();
                _ = _lifetime.ExitAsync("app_update");
            });
        _voiceCaptureService = new VoiceCaptureService(_chatService.Voice, _chatService.Models);
        _hostRpcRouter = new HostRpcRouter(
            _tokenStore,
            _chatService,
            _rpcDispatcher,
            _uiUpdateService,
            _appUpdateService,
            _voiceCaptureService,
            _elevationConfirmService,
            ExecuteWindowControlAsync,
            ApplyUiRootMappingAsync,
            SelectWorkspaceFolderAsync,
            pathResolver: _pathResolver,
            logger: LocalDiagnosticLogger.Default,
            processStarter: null,
            createUploadTicketHandler: _blobUploadRegistry.HandleCreateUploadTicketRpc,
            captureScreenHandler: CaptureScreenRegionAsync,
            clipboardReader: _clipboardReader,
            quickAskHideHandler: () => _ = Dispatcher.InvokeAsync(() => _quickAskWindow?.HideKeepWarm()),
            quickAskOpenInMainHandler: sessionId => _ = Dispatcher.InvokeAsync(() => OpenQuickAskSessionInMain(sessionId)));
        _hostRpcRouter.ThemeChanged += themeId => _ = Dispatcher.InvokeAsync(() =>
        {
            ApplyTheme(themeId);
            _quickAskWindow?.ApplyTheme(themeId);
            _webViewHub?.BroadcastEvent(RpcEvent.Create("app.themeChanged", new { theme = themeId }));
        });
        _webViewHub = new WebViewHub(
            _hostRpcRouter,
            LocalDiagnosticLogger.Default,
            action =>
            {
                if (Dispatcher.CheckAccess())
                {
                    action();
                }
                else
                {
                    _ = Dispatcher.InvokeAsync(action);
                }
            });
        _themeTokenService.LoadDefault();
        _currentThemePalette = _themeTokenService.GetTheme(null);
        ApplyTheme(_currentThemePalette.ThemeId);

        _chatService.EventEmitted += OnEngineEvent;
        _chatService.Automations.Start();
        _uiUpdateService.UpdateReady += version =>
        {
            PostEvent(RpcEvent.Create("ui.updateReady", new { version }));
        };
        _appUpdateService.UpdateAvailable += evt =>
        {
            PostEvent(RpcEvent.Create("app.updateAvailable", evt));
        };
        _appUpdateService.UpdateProgress += evt =>
        {
            PostEvent(RpcEvent.Create("app.updateProgress", evt));
        };
        _voiceCaptureService.ModelDownloadProgress += evt =>
        {
            PostEvent(RpcEvent.Create("model.downloadProgress", evt));
        };
        _voiceCaptureService.StateChanged += evt =>
        {
            PostEvent(RpcEvent.Create("voice.state", evt));
        };

        RegisterLifetimeCleanupTargets();

        Loaded += OnLoaded;
        Closing += OnWindowClosing;
        Closed += OnClosed;
        StateChanged += OnWindowStateChanged;
        Activated += OnWindowActivated;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            _screenCaptureService.CleanupExpiredCaptures(ScreenCaptureService.DefaultRetentionTtl);
        }
        catch (Exception ex)
        {
            LocalDiagnosticLogger.Default.Warn("host.capture", $"Startup capture cleanup failed: {ex.Message}");
        }

        try
        {
            _trayService.Initialize();
            _hotkeyService.Start();

            var userDataFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WorkFunny",
                "WebView2");
            Directory.CreateDirectory(userDataFolder);

            var environment = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: userDataFolder);
            _webViewEnvironment = environment;
            _webViewEnvTcs.TrySetResult(environment);

            await WebView.EnsureCoreWebView2Async(environment);

            var core = WebView.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            TryEnableNonClientRegionSupport(core.Settings, "main");

            core.WebMessageReceived += OnWebMessageReceived;
            core.NavigationStarting += OnMainNavigationStarting;
            core.FrameNavigationStarting += OnMainFrameNavigationStarting;
            core.NavigationCompleted += OnMainNavigationCompleted;
            core.NewWindowRequested += OnMainNewWindowRequested;
            _webViewHub.RegisterCoreWebView2(
                MainConnectionId,
                RpcTrustLevel.MainWebView,
                core,
                ["*"]);
            _webViewReady = true;

            if (Application.Current is App app)
            {
                _subscribedApp = app;
                app.StartupPathsReceived += OnAppStartupPathsReceived;
                app.OAuthCallbackReceived += OnAppOAuthCallbackReceived;
            }

            if (IsDebugBuild && !string.IsNullOrWhiteSpace(_devUrl))
            {
                _isDevServerMode = true;
                if (WebViewSecurityPolicy.ResolveAllowedDevOrigin(_devUrl, IsDebugBuild) is { } devOrigin)
                {
                    core.AddWebResourceRequestedFilter(
                        $"{devOrigin}/__bridge/*",
                        CoreWebView2WebResourceContext.All);
                    core.AddWebResourceRequestedFilter(
                        $"{devOrigin}{WebViewSecurityPolicy.WorkspaceImagePathPrefix}*",
                        CoreWebView2WebResourceContext.All);
                    core.WebResourceRequested += OnMainWebResourceRequested;
                }
                WebView.Source = new Uri(_devUrl);
            }
            else
            {
                _isDevServerMode = false;
                var uiRootDir = _uiUpdateService.ResolveInitialUiRootDir();
                if (!Directory.Exists(uiRootDir))
                {
                    Directory.CreateDirectory(uiRootDir);
                }

                _currentUiRootDir = uiRootDir;
                _themeTokenService.LoadDefault(uiRootDir);
                core.AddWebResourceRequestedFilter(
                    $"https://{WebViewSecurityPolicy.VirtualHostName}/*",
                    CoreWebView2WebResourceContext.Document);
                core.AddWebResourceRequestedFilter(
                    $"https://{WebViewSecurityPolicy.VirtualHostName}/__bridge/*",
                    CoreWebView2WebResourceContext.All);
                core.AddWebResourceRequestedFilter(
                    $"https://{WebViewSecurityPolicy.VirtualHostName}{WebViewSecurityPolicy.WorkspaceImagePathPrefix}*",
                    CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += OnMainWebResourceRequested;

                core.SetVirtualHostNameToFolderMapping(
                    WebViewSecurityPolicy.VirtualHostName,
                    uiRootDir,
                    CoreWebView2HostResourceAccessKind.Allow);

                _uiUpdateService.StartHeartbeatWatchdog(builtInRoot =>
                {
                    _ = ApplyUiRootMappingAsync(builtInRoot, startWatchdog: false);
                });

                WebView.Source = new Uri($"https://{WebViewSecurityPolicy.VirtualHostName}/index.html");
            }

            var initialSettings = await _tokenStore.LoadSettingsAsync(_shutdownCts.Token).ConfigureAwait(true);
            ApplyTheme(initialSettings.Theme);

            _ = CheckForUiUpdatesInBackgroundAsync();
            _appUpdateService.StartPeriodicChecks(async () =>
            {
                var settings = await _tokenStore.LoadSettingsAsync(_shutdownCts.Token).ConfigureAwait(false);
                return settings.ApiBaseUrl;
            }, _shutdownCts.Token);

            LocalDiagnosticLogger.Default.Info("host.webview", "Main WebView2 initialized", new { mode = _isDevServerMode ? "dev-server" : "virtual-host" });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[MainWindow] WebView2 initialization failed: {ex}");
            LocalDiagnosticLogger.Default.Error("host.webview", "WebView2 initialization failed", ex);
            MessageBox.Show(
                $"WebView2 初始化失败：{ex.Message}\n请确认系统已安装最新版 Microsoft Edge WebView2 Runtime（可重新运行 WorkFunny 安装程序自动修复）。",
                "WorkFunny",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    internal static void TryEnableNonClientRegionSupport(CoreWebView2Settings settings, string windowTag)
    {
        try
        {
            settings.IsNonClientRegionSupportEnabled = true;
        }
        catch (Exception ex)
        {
            // Older Evergreen WebView2 Runtime (< 124, including Win7/LTSC v109) does not implement
            // ICoreWebView2Settings9 and the WebView2 .NET SDK wraps the failed QI in a runtime
            // unsupported exception. Never abort WebView2 initialization for an optional titlebar flag.
            Debug.WriteLine($"[WorkFunny.Host] Non-client region support unavailable on {windowTag} WebView2 runtime: {ex.Message}");
            LocalDiagnosticLogger.Default.Warn(
                "host.webview",
                $"WebView2 runtime does not support ICoreWebView2Settings9 (IsNonClientRegionSupportEnabled) on {windowTag}; continuing with fallback.",
                new { exceptionType = ex.GetType().Name, message = ex.Message });
        }
    }

    private async Task CheckForUiUpdatesInBackgroundAsync()
    {
        try
        {
            var settings = await _tokenStore.LoadSettingsAsync(_shutdownCts.Token).ConfigureAwait(false);
            var hostVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";
            await _uiUpdateService.CheckForUpdatesAsync(settings.ApiBaseUrl, hostVersion, _shutdownCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[MainWindow] Background UI update check error: {ex.Message}");
            LocalDiagnosticLogger.Default.Warn("host.update", $"Background UI update check error: {ex.Message}");
        }
    }

    private void OnMainNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!WebViewSecurityPolicy.IsNavigationAllowed(e.Uri, IsDebugBuild, _devUrl))
        {
            e.Cancel = true;
            LocalDiagnosticLogger.Default.Warn("host.security", $"Blocked disallowed main WebView navigation to '{e.Uri}'");
        }
    }

    private void OnMainFrameNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!WebViewSecurityPolicy.IsNavigationAllowed(e.Uri, IsDebugBuild, _devUrl))
        {
            e.Cancel = true;
            LocalDiagnosticLogger.Default.Warn("host.security", $"Blocked disallowed frame navigation to '{e.Uri}'");
        }
    }

    private void OnMainNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        LocalDiagnosticLogger.Default.Warn("host.security", $"Cancelled NewWindowRequested for '{e.Uri}'");
    }

    private void OnMainNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (!e.IsSuccess || _shutdownCts.IsCancellationRequested)
        {
            return;
        }

        _mainNavigationCompleted = true;
        if (_subscribedApp is not null)
        {
            var pending = _subscribedApp.DrainPendingStartupPaths();
            if (pending.Count > 0)
            {
                PostEvent(HostRpcRouter.CreateStartupPathsEvent(pending));
            }
        }
    }

    private void OnAppStartupPathsReceived(IReadOnlyList<string> paths)
    {
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!_webViewReady || !_mainNavigationCompleted || _shutdownCts.IsCancellationRequested)
            {
                return;
            }

            var drained = _subscribedApp?.DrainPendingStartupPaths();
            var toForward = drained is { Count: > 0 } ? drained : paths;
            if (toForward.Count > 0)
            {
                PostEvent(HostRpcRouter.CreateStartupPathsEvent(toForward));
            }
        });
    }

    private void OnAppOAuthCallbackReceived(DeepLinkHandleResult result)
    {
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!_webViewReady || _shutdownCts.IsCancellationRequested)
            {
                return;
            }

            PostEvent(HostRpcRouter.CreateOAuthCallbackEvent(result));
        });
    }

    private void OnMainWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (WebView.CoreWebView2 is not { } core)
        {
            return;
        }

        var requestUri = e.Request?.Uri;
        if (IsBridgeBlobRequestUri(requestUri))
        {
            HandleBridgeBlobWebResourceRequested(core, e, requestUri!);
            return;
        }

        if (WebViewSecurityPolicy.IsWorkspaceReadmeImageRequestUri(requestUri))
        {
            HandleWorkspaceReadmeImageRequested(core, e, requestUri!);
            return;
        }

        if (!WebViewSecurityPolicy.ShouldInjectProductionCsp(requestUri, _isDevServerMode))
        {
            return;
        }

        var cspHeaders = $"Content-Security-Policy: {WebViewSecurityPolicy.ProductionContentSecurityPolicy}";
        var uiRoot = _currentUiRootDir;
        if (string.IsNullOrWhiteSpace(uiRoot) ||
            !WebViewSecurityPolicy.TryResolveVirtualHostFile(uiRoot, requestUri!, out var fullPath, out var contentType))
        {
            e.Response = core.Environment.CreateWebResourceResponse(null, 403, "Forbidden", cspHeaders);
            LocalDiagnosticLogger.Default.Warn("host.security", $"Blocked unsafe virtual host document request '{requestUri}'");
            return;
        }

        if (!File.Exists(fullPath))
        {
            e.Response = core.Environment.CreateWebResourceResponse(null, 404, "Not Found", cspHeaders);
            LocalDiagnosticLogger.Default.Warn("host.security", $"Missing virtual host resource '{requestUri}' -> 404 with CSP");
            return;
        }

        var bytes = File.ReadAllBytes(fullPath);
        var stream = new MemoryStream(bytes, writable: false);
        var headers = $"Content-Type: {contentType}\r\n{cspHeaders}";
        e.Response = core.Environment.CreateWebResourceResponse(stream, 200, "OK", headers);
    }

    private void HandleBridgeBlobWebResourceRequested(
        CoreWebView2 core,
        CoreWebView2WebResourceRequestedEventArgs e,
        string requestUri)
    {
        const string responseHeaders = "Content-Type: application/json; charset=utf-8\r\nCache-Control: no-store";

        var ticket = Uri.TryCreate(requestUri, UriKind.Absolute, out var parsedUri)
            ? TryGetQueryParameter(parsedUri.Query, "ticket")
            : null;

        if (!WebViewSecurityPolicy.IsOriginAllowed(requestUri, IsDebugBuild, _devUrl))
        {
            // Burn any presented ticket before rejecting disallowed target origin.
            _blobUploadRegistry.ConsumeAndValidateUpload(
                e.Request?.Method,
                ticket,
                originHeader: requestUri,
                refererHeader: null,
                bodyBytes: [],
                IsDebugBuild,
                _devUrl);

            var forbiddenBytes = Encoding.UTF8.GetBytes(
                """{"accepted":false,"error":{"code":"PERMISSION_DENIED","message":"Blob upload target origin is not allowed."}}""");
            e.Response = core.Environment.CreateWebResourceResponse(
                new MemoryStream(forbiddenBytes, writable: false),
                403,
                "Forbidden",
                responseHeaders);
            LocalDiagnosticLogger.Default.Warn("host.security", $"Rejected /__bridge/blob request for untrusted URI '{requestUri}'");
            return;
        }

        var headers = e.Request?.Headers;
        string? originHeader = headers is not null && headers.Contains("Origin") ? headers.GetHeader("Origin") : null;
        string? refererHeader = headers is not null && headers.Contains("Referer") ? headers.GetHeader("Referer") : null;
        var bodyBytes = ReadBoundedRequestBody(e.Request?.Content, BridgeBlobUploadRegistry.MaxUplinkPayloadBytes + 1);

        var validation = _blobUploadRegistry.ConsumeAndValidateUpload(
            e.Request?.Method,
            ticket,
            originHeader,
            refererHeader,
            bodyBytes,
            IsDebugBuild,
            _devUrl);

        if (!validation.IsValid || validation.Request is null)
        {
            var errJson = JsonSerializer.Serialize(
                new
                {
                    accepted = false,
                    error = new { code = validation.ErrorCode, message = validation.ErrorMessage }
                },
                RpcJsonOptions.Default);
            var errBytes = Encoding.UTF8.GetBytes(errJson);
            e.Response = core.Environment.CreateWebResourceResponse(
                new MemoryStream(errBytes, writable: false),
                validation.StatusCode,
                validation.ReasonPhrase,
                responseHeaders);
            LocalDiagnosticLogger.Default.Warn(
                "host.security",
                $"Rejected /__bridge/blob upload ({validation.StatusCode} {validation.ErrorCode}): {validation.ErrorMessage}");
            return;
        }

        var okBytes = Encoding.UTF8.GetBytes("""{"accepted":true}""");
        e.Response = core.Environment.CreateWebResourceResponse(
            new MemoryStream(okBytes, writable: false),
            200,
            "OK",
            responseHeaders);

        var verifiedRequest = validation.Request;
        _ = Task.Run(() => _webViewHub.DispatchVerifiedRequestAsync(MainConnectionId, verifiedRequest, _shutdownCts.Token));
    }

    private void HandleWorkspaceReadmeImageRequested(
        CoreWebView2 core,
        CoreWebView2WebResourceRequestedEventArgs e,
        string requestUri)
    {
        var baseHeaders = _isDevServerMode
            ? "X-Content-Type-Options: nosniff\r\nCache-Control: no-store"
            : $"Content-Security-Policy: {WebViewSecurityPolicy.ProductionContentSecurityPolicy}\r\nX-Content-Type-Options: nosniff\r\nCache-Control: no-store";

        if (!WebViewSecurityPolicy.TryResolveWorkspaceReadmeImage(
                _chatService.ActiveWorkspacePath,
                requestUri,
                _pathResolver,
                IsDebugBuild,
                _devUrl,
                out var fullPath,
                out var contentType,
                out var statusCode,
                out var denialReason))
        {
            var reasonPhrase = statusCode == 404 ? "Not Found" : "Forbidden";
            e.Response = core.Environment.CreateWebResourceResponse(null, statusCode, reasonPhrase, baseHeaders);
            LocalDiagnosticLogger.Default.Warn(
                "host.security",
                $"Blocked workspace README image '{requestUri}' -> {statusCode}: {denialReason}");
            return;
        }

        var bytes = File.ReadAllBytes(fullPath);
        var stream = new MemoryStream(bytes, writable: false);
        var headers = $"Content-Type: {contentType}\r\n{baseHeaders}";
        e.Response = core.Environment.CreateWebResourceResponse(stream, 200, "OK", headers);
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!WebViewSecurityPolicy.IsMessageSourceAllowed(e.Source, IsDebugBuild, _devUrl))
        {
            LocalDiagnosticLogger.Default.Warn("host.security", $"Rejected WebMessage from untrusted source '{e.Source}'");
            return;
        }

        string rawJson;
        try
        {
            rawJson = e.WebMessageAsJson;
        }
        catch
        {
            return;
        }

        var droppedFiles = QuickAskWindow.ExtractAdditionalFilePaths(e);
        await _webViewHub.HandleCoreWebMessageAsync(
            sender as CoreWebView2 ?? WebView.CoreWebView2,
            rawJson,
            droppedFiles,
            _shutdownCts.Token).ConfigureAwait(false);
    }

    private static bool IsBridgeBlobRequestUri(string? requestUri)
        => !string.IsNullOrWhiteSpace(requestUri) &&
           Uri.TryCreate(requestUri, UriKind.Absolute, out var uri) &&
           string.Equals(uri.AbsolutePath, BridgeBlobUploadRegistry.UploadPath, StringComparison.Ordinal);

    private static string? TryGetQueryParameter(string? query, string key)
    {
        if (string.IsNullOrEmpty(query))
        {
            return null;
        }

        var span = query.AsSpan();
        if (span[0] == '?')
        {
            span = span[1..];
        }

        while (!span.IsEmpty)
        {
            var ampIdx = span.IndexOf('&');
            var part = ampIdx < 0 ? span : span[..ampIdx];
            var eqIdx = part.IndexOf('=');
            var rawName = eqIdx < 0 ? part : part[..eqIdx];
            if (!rawName.IsEmpty)
            {
                var decodedName = Uri.UnescapeDataString(rawName.ToString());
                if (string.Equals(decodedName, key, StringComparison.Ordinal))
                {
                    return eqIdx < 0 ? string.Empty : Uri.UnescapeDataString(part[(eqIdx + 1)..].ToString());
                }
            }

            if (ampIdx < 0)
            {
                break;
            }
            span = span[(ampIdx + 1)..];
        }

        return null;
    }

    private static byte[] ReadBoundedRequestBody(Stream? contentStream, long maxBytesToRead)
    {
        if (contentStream is null || maxBytesToRead <= 0)
        {
            return [];
        }

        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        long totalRead = 0;
        while (totalRead < maxBytesToRead)
        {
            var toRead = (int)Math.Min(buffer.Length, maxBytesToRead - totalRead);
            var read = contentStream.Read(buffer, 0, toRead);
            if (read <= 0)
            {
                break;
            }

            ms.Write(buffer, 0, read);
            totalRead += read;
        }

        return ms.ToArray();
    }

    private async Task ExecuteWindowControlAsync(string action)
    {
        await Dispatcher.InvokeAsync(() =>
        {
            switch (action.ToLowerInvariant())
            {
                case "minimize":
                    WindowState = WindowState.Minimized;
                    break;
                case "maximize":
                    WindowState = WindowState == WindowState.Maximized
                        ? WindowState.Normal
                        : WindowState.Maximized;
                    break;
                case "restore":
                    WindowState = WindowState.Normal;
                    break;
                case "close":
                    Close();
                    break;
                case "drag":
                    if ((GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0)
                    {
                        var hwnd = new WindowInteropHelper(this).Handle;
                        if (hwnd != IntPtr.Zero)
                        {
                            ReleaseCapture();
                            SendMessage(hwnd, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
                        }
                    }
                    break;
            }
        });
    }

    private Task ApplyUiRootMappingAsync(string newUiRootDir)
        => ApplyUiRootMappingAsync(newUiRootDir, startWatchdog: true);

    private async Task ApplyUiRootMappingAsync(string newUiRootDir, bool startWatchdog)
    {
        _currentUiRootDir = newUiRootDir;

        await Dispatcher.InvokeAsync(() =>
        {
            if (!_webViewReady || _isDevServerMode)
            {
                return;
            }

            WebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                WebViewSecurityPolicy.VirtualHostName,
                newUiRootDir,
                CoreWebView2HostResourceAccessKind.Allow);

            if (startWatchdog)
            {
                _uiUpdateService.StartHeartbeatWatchdog(builtInRoot =>
                {
                    _ = ApplyUiRootMappingAsync(builtInRoot, startWatchdog: false);
                });
            }

            WebView.CoreWebView2.Reload();
        });
    }

    private async Task<string?> SelectWorkspaceFolderAsync(string? initialDirectory)
    {
        string? selectedFolder = null;
        await Dispatcher.InvokeAsync(() =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "选择工作区目录",
                Multiselect = false
            };

            if (!string.IsNullOrWhiteSpace(initialDirectory) &&
                Directory.Exists(initialDirectory))
            {
                dialog.InitialDirectory = initialDirectory;
            }

            if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
            {
                selectedFolder = dialog.FolderName;
            }
        });

        return selectedFolder;
    }

    private async Task<ScreenCaptureResult?> CaptureScreenRegionAsync(CancellationToken ct)
    {
        var selection = await Dispatcher.InvokeAsync(
            () => ScreenCaptureOverlayCoordinator.SelectRegionAsync(ct),
            DispatcherPriority.Normal,
            ct).Task.Unwrap().ConfigureAwait(false);

        if (selection is null)
        {
            return null;
        }

        return await Task.Run(
            () => _screenCaptureService.CaptureRegionAsync(
                selection.Region,
                selection.Monitor.DeviceName,
                selection.Monitor.DpiX,
                ct),
            ct).ConfigureAwait(false);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(WndProc);
            DwmWindowHelper.ApplyWindowChrome(
                source.Handle,
                _currentThemePalette.IsDark,
                DwmWindowCornerPreference.Round);
        }
    }

    private void ApplyTheme(string? themeId)
    {
        var palette = _themeTokenService.GetTheme(themeId);
        _currentThemePalette = palette;

        Background = ThemeTokenService.ToFrozenBrush(palette.WindowBackground, Colors.Transparent);
        CompanionBrowserPanel.Background = ThemeTokenService.ToFrozenBrush(palette.SurfaceBackground, Brushes.White.Color);
        CompanionBrowserPanel.BorderBrush = ThemeTokenService.ToFrozenBrush(palette.BorderSubtle, Colors.LightGray);
        CompanionHeaderPanel.Background = ThemeTokenService.ToFrozenBrush(palette.TitleBarBackground, Colors.WhiteSmoke);
        CompanionStatusText.Foreground = ThemeTokenService.ToFrozenBrush(palette.TextPrimary, Colors.Black);
        CompanionUrlText.Foreground = ThemeTokenService.ToFrozenBrush(palette.TextSecondary, Colors.Gray);

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            DwmWindowHelper.ApplyImmersiveDarkMode(hwnd, palette.IsDark);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_GETMINMAXINFO = 0x0024;
        if (msg == WM_GETMINMAXINFO)
        {
            WmGetMinMaxInfo(hwnd, lParam);
            handled = true;
        }
        return IntPtr.Zero;
    }

    private static void WmGetMinMaxInfo(IntPtr hwnd, IntPtr lParam)
    {
        const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
        var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (monitor == IntPtr.Zero)
        {
            return;
        }

        var monitorInfo = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref monitorInfo))
        {
            return;
        }

        var rcWorkArea = monitorInfo.rcWork;
        var rcMonitorArea = monitorInfo.rcMonitor;
        var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
        mmi.ptMaxPosition.x = Math.Abs(rcWorkArea.left - rcMonitorArea.left);
        mmi.ptMaxPosition.y = Math.Abs(rcWorkArea.top - rcMonitorArea.top);
        mmi.ptMaxSize.x = Math.Abs(rcWorkArea.right - rcWorkArea.left);
        mmi.ptMaxSize.y = Math.Abs(rcWorkArea.bottom - rcWorkArea.top);
        Marshal.StructureToPtr(mmi, lParam, true);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x; public int y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int left; public int top; public int right; public int bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private const int VK_LBUTTON = 0x01;
    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int HTCAPTION = 0x0002;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        var isMaximized = WindowState == WindowState.Maximized;
        // WM_GETMINMAXINFO constrains maximized bounds precisely to rcWork (taskbar stays visible & titlebar unclipped)
        RootGrid.Margin = new Thickness(0);

        PostEvent(RpcEvent.Create("app.windowState", new { maximized = isMaximized }));
    }

    private async void OnWindowActivated(object? sender, EventArgs e)
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _lastFocusBillingRefresh < TimeSpan.FromSeconds(2))
        {
            return;
        }
        _lastFocusBillingRefresh = now;

        try
        {
            var session = await _tokenStore.LoadSessionAsync(_shutdownCts.Token).ConfigureAwait(false);
            if (session is null || string.IsNullOrWhiteSpace(session.Token))
            {
                return;
            }

            var summary = await _cloudApi.GetBillingSummaryAsync(_shutdownCts.Token).ConfigureAwait(false);
            PostEvent(RpcEvent.Create("billing.updated", summary));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[MainWindow] Focus billing refresh skipped: {ex.Message}");
            LocalDiagnosticLogger.Default.Warn("host.billing", $"Focus billing refresh skipped: {ex.Message}");
        }
    }

    private void OnEngineEvent(RpcEvent evt)
    {
        PostEvent(evt);
        if (string.Equals(evt.Event, "automation.notification", StringComparison.Ordinal) &&
            evt.Payload is AutomationNotificationEvent notif)
        {
            Dispatcher.InvokeAsync(() => ShowAutomationToastIfBackground(notif));
            return;
        }

        if (evt.Event is "tool.confirmRequest" or "askUser.request" or "plan.approvalRequired")
        {
            Dispatcher.InvokeAsync(() => HandleApprovalRequiredEvent(evt));
        }
    }

    private void HandleApprovalRequiredEvent(RpcEvent evt)
    {
        if (_shutdownCts.IsCancellationRequested || _lifetime.IsExiting)
        {
            return;
        }

        var quickAskVisible = _quickAskWindow is { IsVisible: true };
        var mainBackgrounded = !IsVisible || WindowState == WindowState.Minimized || !IsActive;
        if (!quickAskVisible && !mainBackgrounded)
        {
            return;
        }

        _trayService.ShowNotification(
            "WorkFunny 需要操作审批",
            "后台会话请求工具或计划审批，已为您切回主窗口。",
            isError: false,
            onClick: () =>
            {
                ShowAndActivateFromTray();
                PostEvent(RpcEvent.Create("quickAsk.focusApproval", evt.Payload));
            });

        ShowAndActivateFromTray();
        PostEvent(RpcEvent.Create("quickAsk.focusApproval", evt.Payload));
    }

    private void RegisterLifetimeCleanupTargets()
    {
        _lifetime.RegisterCleanup("LspService", ct => _chatService.Lsp.DisposeAsync().AsTask());
        _lifetime.RegisterCleanup("McpManager", ct => _chatService.Mcp.DisposeAsync().AsTask());
        _lifetime.RegisterCleanup("TerminalManager", () => _chatService.Terminals.Dispose());
        _lifetime.RegisterCleanup("BackgroundProcessManager", () => _chatService.BackgroundProcesses.Dispose());
        _lifetime.RegisterCleanup("AppDatabase", () => _chatService.Database.Dispose());
        _lifetime.RegisterCleanup("GlobalHotkeyService", () => _hotkeyService.Dispose());
        _lifetime.RegisterCleanup("TrayAndNotificationService", () => _trayService.Dispose());
        _lifetime.RegisterCleanup("ScreenCaptureCleanup", () => _screenCaptureService.CleanupExpiredCaptures(ScreenCaptureService.DefaultRetentionTtl));
        _lifetime.RegisterCleanup("QuickAskWindow", async ct =>
        {
            if (_quickAskWindow is not null)
            {
                await Dispatcher.InvokeAsync(() => _quickAskWindow?.ForceClose());
            }
        });
    }

    private void ShowAndActivateFromTray()
    {
        TrayAndNotificationService.ActivateWindowWithForegroundFallback(this);
    }

    private async Task ShowOrToggleQuickAskAsync()
    {
        if (_lifetime.IsExiting)
        {
            return;
        }

        if (_quickAskWindow is { IsVisible: true })
        {
            _quickAskWindow.HideKeepWarm();
            return;
        }

        _quickAskWindow ??= new QuickAskWindow(
            _webViewHub,
            _themeTokenService,
            _lifetime,
            GetOrCreateSharedWebViewEnvironmentAsync,
            () => string.IsNullOrWhiteSpace(_currentUiRootDir) ? _uiUpdateService.BuiltInWwwRoot : _currentUiRootDir,
            _pathResolver,
            _devUrl,
            IsDebugBuild);

        await _quickAskWindow.ShowAndActivateAsync(_currentThemePalette.ThemeId).ConfigureAwait(true);
    }

    private void OpenQuickAskSessionInMain(string? sessionId)
    {
        _quickAskWindow?.HideKeepWarm();
        ShowAndActivateFromTray();
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            PostEvent(RpcEvent.Create("quickAsk.openSession", new { sessionId }));
        }
    }

    private async Task<CoreWebView2Environment> GetOrCreateSharedWebViewEnvironmentAsync()
    {
        if (_webViewEnvironment is not null)
        {
            return _webViewEnvironment;
        }

        if (_webViewEnvTcs.Task.IsCompleted)
        {
            return await _webViewEnvTcs.Task.ConfigureAwait(true);
        }

        var userDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WorkFunny",
            "WebView2");
        Directory.CreateDirectory(userDataFolder);
        var env = await CoreWebView2Environment.CreateAsync(
            browserExecutableFolder: null,
            userDataFolder: userDataFolder).ConfigureAwait(true);
        _webViewEnvironment = env;
        _webViewEnvTcs.TrySetResult(env);
        return env;
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_lifetime.ShouldCancelMainWindowClose(_closeToTrayEnabled))
        {
            e.Cancel = true;
            Hide();
            return;
        }

        if (!_lifetime.IsExiting)
        {
            e.Cancel = true;
            _ = _lifetime.ExitAsync("main_window_close");
        }
    }

    private void ShowAutomationToastIfBackground(AutomationNotificationEvent notif)
    {
        if (_shutdownCts.IsCancellationRequested)
        {
            return;
        }

        // Show lightweight native WPF notification when minimized or unfocused
        if (WindowState != WindowState.Minimized && IsActive)
        {
            return;
        }

        try
        {
            var isError = !string.Equals(notif.Status, "completed", StringComparison.OrdinalIgnoreCase);
            var toast = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                Topmost = true,
                Width = 340,
                SizeToContent = SizeToContent.Height,
                ShowActivated = false
            };

            var card = new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(isError ? Color.FromRgb(220, 38, 38) : Color.FromRgb(59, 130, 246)),
                Background = new SolidColorBrush(Color.FromRgb(24, 24, 27)),
                Padding = new Thickness(14, 12, 14, 12),
                Cursor = Cursors.Hand
            };

            var stack = new StackPanel();
            var header = new TextBlock
            {
                Text = $"{notif.Title} ({notif.Status})",
                Foreground = new SolidColorBrush(isError ? Color.FromRgb(248, 113, 113) : Color.FromRgb(96, 165, 250)),
                FontWeight = FontWeights.SemiBold,
                FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var body = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(notif.Message) ? "Click to open execution session." : notif.Message,
                Foreground = new SolidColorBrush(Color.FromRgb(228, 228, 231)),
                FontSize = 12,
                Margin = new Thickness(0, 4, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 56
            };
            stack.Children.Add(header);
            stack.Children.Add(body);
            card.Child = stack;
            toast.Content = card;

            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            void CloseToast()
            {
                timer.Stop();
                _activeNotificationPopups.Remove(toast);
                try
                {
                    if (toast.IsVisible)
                    {
                        toast.Close();
                    }
                }
                catch
                {
                    // Ignore close errors during shutdown.
                }
            }

            timer.Tick += (_, _) => CloseToast();
            toast.Closed += (_, _) =>
            {
                timer.Stop();
                _activeNotificationPopups.Remove(toast);
            };
            card.MouseLeftButtonUp += (_, _) =>
            {
                CloseToast();
                if (WindowState == WindowState.Minimized)
                {
                    WindowState = WindowState.Normal;
                }
                Activate();
                if (!string.IsNullOrWhiteSpace(notif.SessionId))
                {
                    PostEvent(RpcEvent.Create(
                        "automation.openRunSession",
                        new AutomationOpenRunSessionEvent(
                            notif.AutomationId,
                            notif.AutomationName,
                            notif.RunId,
                            notif.SessionId,
                            notif.Status)));
                }
            };

            _activeNotificationPopups.Add(toast);
            toast.Loaded += (_, _) =>
            {
                var area = SystemParameters.WorkArea;
                toast.Left = area.Right - toast.ActualWidth - 16;
                var stackOffset = Math.Max(0, (_activeNotificationPopups.Count - 1) * 96);
                toast.Top = Math.Max(area.Top + 16, area.Bottom - toast.ActualHeight - 16 - stackOffset);
            };
            toast.Show();
            timer.Start();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[MainWindow] Notification toast error: {ex.Message}");
            LocalDiagnosticLogger.Default.Warn("host.toast", $"Notification toast error: {ex.Message}");
        }
    }

    private void PostEvent(RpcEvent evt)
    {
        if (!_webViewReady || _shutdownCts.IsCancellationRequested)
        {
            return;
        }

        _webViewHub.BroadcastEvent(evt);
    }

    private void ShowCompanionBrowserPane(string status, string? url, string? detail)
    {
        if (CompanionBrowserPanel.Visibility != Visibility.Visible)
        {
            CompanionBrowserPanel.Visibility = Visibility.Visible;
            CompanionColumn.Width = new GridLength(460);
        }

        CompanionStatusText.Text = status.StartsWith("handoff:", StringComparison.OrdinalIgnoreCase)
            ? $"需要人工接管：{detail ?? status}"
            : $"伴随浏览器 ({status})";
        CompanionUrlText.Text = url ?? string.Empty;
    }

    private void CloseCompanionButton_Click(object sender, RoutedEventArgs e)
    {
        CompanionBrowserPanel.Visibility = Visibility.Collapsed;
        CompanionColumn.Width = new GridLength(0);
    }

    private async void PopOutCompanionButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _companionBridge.PopOutAsync(_shutdownCts.Token).ConfigureAwait(true);
            CompanionBrowserPanel.Visibility = Visibility.Collapsed;
            CompanionColumn.Width = new GridLength(0);
        }
        catch (Exception ex)
        {
            LocalDiagnosticLogger.Default.Warn("host.companion", $"PopOutAsync failed: {ex.Message}");
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _webViewReady = false;
        _mainNavigationCompleted = false;
        if (_subscribedApp is not null)
        {
            _subscribedApp.StartupPathsReceived -= OnAppStartupPathsReceived;
            _subscribedApp.OAuthCallbackReceived -= OnAppOAuthCallbackReceived;
            _subscribedApp = null;
        }
        if (WebView?.CoreWebView2 is { } core)
        {
            core.WebMessageReceived -= OnWebMessageReceived;
            core.NavigationStarting -= OnMainNavigationStarting;
            core.FrameNavigationStarting -= OnMainFrameNavigationStarting;
            core.NavigationCompleted -= OnMainNavigationCompleted;
            core.NewWindowRequested -= OnMainNewWindowRequested;
            core.WebResourceRequested -= OnMainWebResourceRequested;
        }
        _chatService.EventEmitted -= OnEngineEvent;
        _shutdownCts.Cancel();
        foreach (var popup in _activeNotificationPopups.ToList())
        {
            try
            {
                popup.Close();
            }
            catch
            {
                // Ignore popup cleanup errors.
            }
        }
        _activeNotificationPopups.Clear();
        _webViewHub.UnregisterConnection(MainConnectionId);
        _webViewHub.Dispose();
        _hotkeyService.Dispose();
        _trayService.Dispose();
        _quickAskWindow?.ForceClose();
        _companionBridge.Dispose();
        _chatService.Dispose();
        _chatService.Skills.Dispose();
        _uiUpdateService.Dispose();
        _appUpdateService.Dispose();
        _voiceCaptureService.Dispose();
        _chatService.Ocr.Dispose();
        _httpChannels.Dispose();
        _shutdownCts.Dispose();
        try
        {
            _screenCaptureService.CleanupExpiredCaptures(ScreenCaptureService.DefaultRetentionTtl);
        }
        catch (Exception ex)
        {
            LocalDiagnosticLogger.Default.Warn("host.capture", $"Exit capture cleanup failed: {ex.Message}");
        }
    }
}
