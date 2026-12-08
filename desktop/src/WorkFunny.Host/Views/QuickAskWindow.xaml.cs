using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Diagnostics;
using WorkFunny.Engine.Rpc;
using WorkFunny.Engine.Tools;
using WorkFunny.Host.Services;

namespace WorkFunny.Host.Views;

/// <summary>
/// Lazy-created, keep-warm QuickAsk floating window sharing the main <see cref="CoreWebView2Environment"/>.
/// Enforces <c>AllowsTransparency="False"</c>, Win11 DWM rounded corners, zero WPF visual-tree overlays
/// over WebView2, and <see cref="RpcTrustLevel.QuickAskWebView"/> isolation via <see cref="WebViewHub"/>.
/// </summary>
public partial class QuickAskWindow : Window
{
    public const string QuickAskConnectionId = "quick-ask";

    private readonly WebViewHub _webViewHub;
    private readonly ThemeTokenService _themeTokenService;
    private readonly AppLifetime _lifetime;
    private readonly Func<Task<CoreWebView2Environment>> _environmentProvider;
    private readonly Func<string> _uiRootProvider;
    private readonly SafePathResolver _pathResolver;
    private readonly string? _devUrl;
    private readonly bool _isDebugBuild;

    private bool _webViewInitialized;
    private bool _initializing;
    private bool _forceClosing;
    private ThemeShellPalette _currentThemePalette;

    public QuickAskWindow(
        WebViewHub webViewHub,
        ThemeTokenService themeTokenService,
        AppLifetime lifetime,
        Func<Task<CoreWebView2Environment>> environmentProvider,
        Func<string> uiRootProvider,
        SafePathResolver pathResolver,
        string? devUrl,
        bool isDebugBuild)
    {
        InitializeComponent();

        _webViewHub = webViewHub ?? throw new ArgumentNullException(nameof(webViewHub));
        _themeTokenService = themeTokenService ?? throw new ArgumentNullException(nameof(themeTokenService));
        _lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        _environmentProvider = environmentProvider ?? throw new ArgumentNullException(nameof(environmentProvider));
        _uiRootProvider = uiRootProvider ?? throw new ArgumentNullException(nameof(uiRootProvider));
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _devUrl = devUrl;
        _isDebugBuild = isDebugBuild;

        _currentThemePalette = _themeTokenService.GetTheme(null);
        ApplyTheme(_currentThemePalette.ThemeId);

        Closing += OnWindowClosing;
        PreviewKeyDown += OnPreviewKeyDown;
    }

    public bool IsWebViewReady => _webViewInitialized;

    public async Task ShowAndActivateAsync(string? themeId = null)
    {
        if (!string.IsNullOrWhiteSpace(themeId))
        {
            ApplyTheme(themeId);
        }

        PositionNearTopCenter();
        TrayAndNotificationService.ActivateWindowWithForegroundFallback(this);
        await EnsureWebViewInitializedAsync().ConfigureAwait(true);
        _webViewHub.BroadcastEvent(RpcEvent.Create("quickAsk.invoked", new { timestamp = DateTimeOffset.UtcNow }));
    }

    public void HideKeepWarm()
    {
        if (IsVisible)
        {
            Hide();
        }
    }

    public void ForceClose()
    {
        _forceClosing = true;
        try
        {
            Close();
        }
        catch
        {
            // Ignore teardown errors.
        }
    }

    public void ApplyTheme(string? themeId)
    {
        var palette = _themeTokenService.GetTheme(themeId);
        _currentThemePalette = palette;
        Background = ThemeTokenService.ToFrozenBrush(palette.WindowBackground, Colors.Transparent);

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            DwmWindowHelper.ApplyImmersiveDarkMode(hwnd, palette.IsDark);
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            DwmWindowHelper.ApplyWindowChrome(
                source.Handle,
                _currentThemePalette.IsDark,
                DwmWindowCornerPreference.Round);
        }
    }

    private void PositionNearTopCenter()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Left + Math.Max(0, (area.Width - Width) / 2.0);
        Top = area.Top + Math.Max(48, area.Height * 0.14);
    }

    private async Task EnsureWebViewInitializedAsync()
    {
        if (_webViewInitialized || _initializing || _forceClosing || _lifetime.IsExiting)
        {
            return;
        }

        _initializing = true;
        try
        {
            var environment = await _environmentProvider().ConfigureAwait(true);
            await QuickAskWebView.EnsureCoreWebView2Async(environment).ConfigureAwait(true);

            var core = QuickAskWebView.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            MainWindow.TryEnableNonClientRegionSupport(core.Settings, "quick-ask");

            core.WebMessageReceived += OnWebMessageReceived;
            core.NavigationStarting += OnNavigationStarting;
            core.FrameNavigationStarting += OnFrameNavigationStarting;
            core.NewWindowRequested += OnNewWindowRequested;

            _webViewHub.RegisterCoreWebView2(
                QuickAskConnectionId,
                RpcTrustLevel.QuickAskWebView,
                core,
                ["chat.*", "voice.*", "quickAsk.*", "app.themeChanged"]);

            if (_isDebugBuild && !string.IsNullOrWhiteSpace(_devUrl))
            {
                var baseDev = _devUrl.TrimEnd('/');
                QuickAskWebView.Source = new Uri($"{baseDev}/quick-ask.html");
            }
            else
            {
                var uiRootDir = _uiRootProvider();
                if (!Directory.Exists(uiRootDir))
                {
                    Directory.CreateDirectory(uiRootDir);
                }

                core.AddWebResourceRequestedFilter(
                    $"https://{WebViewSecurityPolicy.VirtualHostName}/*",
                    CoreWebView2WebResourceContext.Document);
                core.WebResourceRequested += OnWebResourceRequested;
                core.SetVirtualHostNameToFolderMapping(
                    WebViewSecurityPolicy.VirtualHostName,
                    uiRootDir,
                    CoreWebView2HostResourceAccessKind.Allow);

                QuickAskWebView.Source = new Uri($"https://{WebViewSecurityPolicy.VirtualHostName}/quick-ask.html");
            }

            _webViewInitialized = true;
            LocalDiagnosticLogger.Default.Info("host.quickask", "QuickAsk WebView2 initialized (lazy + keep-warm)");
        }
        catch (Exception ex)
        {
            LocalDiagnosticLogger.Default.Error("host.quickask", "QuickAsk WebView2 initialization failed", ex);
        }
        finally
        {
            _initializing = false;
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            HideKeepWarm();
        }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (!_forceClosing && !_lifetime.IsExiting)
        {
            e.Cancel = true;
            HideKeepWarm();
            return;
        }

        if (QuickAskWebView?.CoreWebView2 is { } core)
        {
            core.WebMessageReceived -= OnWebMessageReceived;
            core.NavigationStarting -= OnNavigationStarting;
            core.FrameNavigationStarting -= OnFrameNavigationStarting;
            core.NewWindowRequested -= OnNewWindowRequested;
            core.WebResourceRequested -= OnWebResourceRequested;
        }

        _webViewHub.UnregisterConnection(QuickAskConnectionId);
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!WebViewSecurityPolicy.IsNavigationAllowed(e.Uri, _isDebugBuild, _devUrl))
        {
            e.Cancel = true;
            LocalDiagnosticLogger.Default.Warn("host.security", $"Blocked disallowed QuickAsk navigation to '{e.Uri}'");
        }
    }

    private void OnFrameNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!WebViewSecurityPolicy.IsNavigationAllowed(e.Uri, _isDebugBuild, _devUrl))
        {
            e.Cancel = true;
            LocalDiagnosticLogger.Default.Warn("host.security", $"Blocked disallowed QuickAsk frame navigation to '{e.Uri}'");
        }
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        LocalDiagnosticLogger.Default.Warn("host.security", $"Cancelled QuickAsk NewWindowRequested for '{e.Uri}'");
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (QuickAskWebView.CoreWebView2 is not { } core)
        {
            return;
        }

        var requestUri = e.Request?.Uri;
        if (!WebViewSecurityPolicy.ShouldInjectProductionCsp(requestUri, isDevServerMode: false))
        {
            return;
        }

        var cspHeaders = $"Content-Security-Policy: {WebViewSecurityPolicy.ProductionContentSecurityPolicy}";
        var uiRoot = _uiRootProvider();
        if (string.IsNullOrWhiteSpace(uiRoot) ||
            !WebViewSecurityPolicy.TryResolveVirtualHostFile(uiRoot, requestUri!, out var fullPath, out var contentType))
        {
            e.Response = core.Environment.CreateWebResourceResponse(null, 403, "Forbidden", cspHeaders);
            return;
        }

        if (!File.Exists(fullPath))
        {
            e.Response = core.Environment.CreateWebResourceResponse(null, 404, "Not Found", cspHeaders);
            return;
        }

        var bytes = File.ReadAllBytes(fullPath);
        var stream = new MemoryStream(bytes, writable: false);
        var headers = $"Content-Type: {contentType}\r\n{cspHeaders}";
        e.Response = core.Environment.CreateWebResourceResponse(stream, 200, "OK", headers);
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!WebViewSecurityPolicy.IsMessageSourceAllowed(e.Source, _isDebugBuild, _devUrl))
        {
            LocalDiagnosticLogger.Default.Warn("host.security", $"Rejected QuickAsk WebMessage from untrusted source '{e.Source}'");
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

        var droppedFiles = ExtractAdditionalFilePaths(e);
        await _webViewHub.HandleCoreWebMessageAsync(
            sender as CoreWebView2 ?? QuickAskWebView.CoreWebView2,
            rawJson,
            droppedFiles).ConfigureAwait(false);
    }

    public static IReadOnlyList<string>? ExtractAdditionalFilePaths(CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            var additional = e.AdditionalObjects;
            if (additional is null || additional.Count == 0)
            {
                return null;
            }

            var paths = new List<string>(additional.Count);
            foreach (var obj in additional)
            {
                if (obj is CoreWebView2File file && !string.IsNullOrWhiteSpace(file.Path))
                {
                    paths.Add(file.Path);
                }
            }

            return paths.Count > 0 ? paths : null;
        }
        catch
        {
            return null;
        }
    }
}
