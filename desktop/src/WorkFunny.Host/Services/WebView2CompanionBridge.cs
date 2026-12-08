using System.IO;
using System.Net;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Tools;
using WorkFunny.Host.Views;

namespace WorkFunny.Host.Services;

public sealed record CompanionNavigationDecision(bool Allowed, string? BlockReason);

public sealed class CompanionNavigationRequestArgs : EventArgs
{
    public CompanionNavigationRequestArgs(string uri, bool isRedirected, ulong navigationId = 0)
    {
        Uri = uri;
        IsRedirected = isRedirected;
        NavigationId = navigationId;
    }

    public string Uri { get; }
    public bool IsRedirected { get; }
    public ulong NavigationId { get; }
    public bool Cancel { get; set; }
}

public sealed class CompanionNavigationCompletedArgs : EventArgs
{
    public CompanionNavigationCompletedArgs(ulong navigationId, bool isSuccess)
    {
        NavigationId = navigationId;
        IsSuccess = isSuccess;
    }

    public ulong NavigationId { get; }
    public bool IsSuccess { get; }
}

public sealed class CompanionWebResourceArgs : EventArgs
{
    private readonly Func<Task>? _deferralFactory;
    private readonly Action? _deferralComplete;
    private readonly Action<int, string>? _responseSetter;

    public CompanionWebResourceArgs(
        string? uri,
        bool isMainDocument,
        Action<int, string>? responseSetter = null,
        Func<Task>? deferralFactory = null,
        Action? deferralComplete = null)
    {
        Uri = uri;
        IsMainDocument = isMainDocument;
        _responseSetter = responseSetter;
        _deferralFactory = deferralFactory;
        _deferralComplete = deferralComplete;
    }

    public string? Uri { get; }
    public bool IsMainDocument { get; }
    public int? ResponseStatusCode { get; private set; }
    public string? ResponseReasonPhrase { get; private set; }

    public void SetResponse(int statusCode, string reasonPhrase)
    {
        ResponseStatusCode = statusCode;
        ResponseReasonPhrase = reasonPhrase;
        _responseSetter?.Invoke(statusCode, reasonPhrase);
    }

    public IDisposable BeginDeferral()
    {
        _ = _deferralFactory;
        return new DeferralScope(_deferralComplete);
    }

    private sealed class DeferralScope(Action? onComplete) : IDisposable
    {
        public void Dispose() => onComplete?.Invoke();
    }
}

public sealed class CompanionNewWindowArgs : EventArgs
{
    private readonly Action? _deferralComplete;

    public CompanionNewWindowArgs(string? uri, Action? deferralComplete = null)
    {
        Uri = uri;
        _deferralComplete = deferralComplete;
    }

    public string? Uri { get; }
    public bool Handled { get; set; }

    public IDisposable BeginDeferral() => new DeferralScope(_deferralComplete);

    private sealed class DeferralScope(Action? onComplete) : IDisposable
    {
        public void Dispose() => onComplete?.Invoke();
    }
}

public sealed class CompanionCancelArgs : EventArgs
{
    public bool Cancel { get; set; }
    public bool Handled { get; set; }
}

public sealed class CompanionPermissionArgs : EventArgs
{
    public bool Denied { get; set; }
    public bool Handled { get; set; }
}

public interface ICompanionCoreSurface : IDisposable
{
    string Source { get; }
    string DocumentTitle { get; }
    bool IsWebMessageEnabled { get; set; }
    bool AreHostObjectsAllowed { get; set; }
    bool AreDevToolsEnabled { get; set; }
    bool AreDefaultContextMenusEnabled { get; set; }
    bool IsStatusBarEnabled { get; set; }

    void Navigate(string url);
    void Stop();
    void EnsureWebResourceRequestedFilterAll();
    Task<string> CallDevToolsProtocolMethodAsync(string methodName, string parametersJson);
    Task<string> ExecuteScriptAsync(string script);

    event EventHandler<CompanionNavigationRequestArgs>? NavigationStarting;
    event EventHandler<CompanionNavigationRequestArgs>? FrameNavigationStarting;
    event EventHandler<CompanionNavigationCompletedArgs>? NavigationCompleted;
    event EventHandler<CompanionNewWindowArgs>? NewWindowRequested;
    event EventHandler<CompanionWebResourceArgs>? WebResourceRequested;
    event EventHandler<CompanionCancelArgs>? DownloadStarting;
    event EventHandler<CompanionPermissionArgs>? PermissionRequested;
}

public interface ICompanionSurfaceHost
{
    ICompanionCoreSurface? CurrentCore { get; }
    Task<ICompanionCoreSurface> EnsureCoreAsync(CoreWebView2Environment? env, CancellationToken ct);
    void Show();
    void Activate();
    void Close();
    void UpdateStatus(string status, string? url, string? detail);

    event EventHandler? DockBackRequested;
    event EventHandler? Closed;
}

/// <summary>
/// Live WPF WebView2 + Chrome DevTools Protocol (CDP) implementation of <see cref="IBrowserBridge"/>.
/// Lazily initializes an isolated companion WebView2 instance only when browser tools are invoked,
/// and supports popping out to / docking back from an independent top-level <see cref="CompanionBrowserWindow"/>
/// while mandatorily re-enforcing SSRF interceptors and zero-RPC settings on every attach/re-attach.
/// </summary>
public sealed class WebView2CompanionBridge : IBrowserBridge, IDisposable
{
    private static readonly TimeSpan NavigationTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultCdpTimeout = TimeSpan.FromSeconds(20);

    private readonly Func<bool>? _isUiThread;
    private readonly Action<Action>? _invokeSyncOnUi;
    private readonly Func<Func<Task>, CancellationToken, Task>? _uiRunner;
    private readonly Func<Action, Task>? _dispatchStopAsync;
    private readonly ICompanionSurfaceHost _dockedHost;
    private readonly Func<ICompanionSurfaceHost> _popoutHostFactory;
    private readonly Func<CoreWebView2Environment?>? _environmentProvider;
    private readonly Func<CancellationToken, Task<CoreWebView2Environment?>>? _ownedEnvironmentFactory;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>>? _asyncDnsResolver;
    private readonly Action<string, string?, string?> _showPaneCallback;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();

    private ICompanionSurfaceHost _activeHost;
    private ICompanionSurfaceHost? _popoutHost;
    private ICompanionCoreSurface? _hookedCore;
    private bool _ready;
    private bool _axEnabled;
    private bool _domEnabled;
    private bool _disposed;
    private bool _isDockingBack;
    private string? _lastBlockedNavigationReason;

    public WebView2CompanionBridge(
        Dispatcher dispatcher,
        WebView2 webView,
        Func<CoreWebView2Environment?>? environmentProvider,
        Action<string, string?, string?> showPaneCallback)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(webView);
        _isUiThread = dispatcher.CheckAccess;
        _invokeSyncOnUi = action =>
        {
            if (!dispatcher.HasShutdownStarted)
            {
                dispatcher.Invoke(action);
            }
        };
        _uiRunner = (action, ct) => dispatcher.InvokeAsync(action, DispatcherPriority.Normal, ct).Task.Unwrap();
        _dispatchStopAsync = stopAction => dispatcher.InvokeAsync(stopAction).Task;
        _dockedHost = new WpfWebView2SurfaceHost(webView);
        _activeHost = _dockedHost;
        _popoutHostFactory = () => new WpfCompanionWindowHost(new CompanionBrowserWindow());
        _environmentProvider = environmentProvider;
        CoreWebView2Environment? ownedEnv = null;
        _ownedEnvironmentFactory = async ct =>
        {
            if (ownedEnv is null)
            {
                var companionUserDataDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "WorkFunny",
                    "WebView2-Companion");
                Directory.CreateDirectory(companionUserDataDir);
                ownedEnv = await WithTimeoutAndCancellationAsync(
                    CoreWebView2Environment.CreateAsync(browserExecutableFolder: null, userDataFolder: companionUserDataDir),
                    DefaultCdpTimeout,
                    ct).ConfigureAwait(true);
            }
            return ownedEnv;
        };
        _showPaneCallback = showPaneCallback ?? throw new ArgumentNullException(nameof(showPaneCallback));
    }

    public WebView2CompanionBridge(
        ICompanionSurfaceHost dockedHost,
        Func<ICompanionSurfaceHost> popoutHostFactory,
        Func<CoreWebView2Environment?>? environmentProvider,
        Action<string, string?, string?> showPaneCallback,
        Func<Func<Task>, CancellationToken, Task>? uiThreadRunner = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? asyncDnsResolver = null)
    {
        _dockedHost = dockedHost ?? throw new ArgumentNullException(nameof(dockedHost));
        _activeHost = _dockedHost;
        _popoutHostFactory = popoutHostFactory ?? throw new ArgumentNullException(nameof(popoutHostFactory));
        _environmentProvider = environmentProvider;
        _showPaneCallback = showPaneCallback ?? throw new ArgumentNullException(nameof(showPaneCallback));
        _uiRunner = uiThreadRunner;
        _asyncDnsResolver = asyncDnsResolver;
    }

    public static WebView2CompanionBridge CreateForTesting(
        ICompanionSurfaceHost dockedHost,
        Func<ICompanionSurfaceHost> popoutHostFactory,
        Action<string, string?, string?> showPaneCallback,
        Func<Func<Task>, CancellationToken, Task>? uiThreadRunner = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? asyncDnsResolver = null)
        => new(dockedHost, popoutHostFactory, null, showPaneCallback, uiThreadRunner, asyncDnsResolver);

    public bool IsPoppedOut { get; private set; }

    public ICompanionCoreSurface? ActiveCoreSurface => _hookedCore;

    public static CompanionNavigationDecision EvaluateNavigationStarting(string? uri, bool isRedirected)
    {
        var allowed = WebFetchTool.ValidateNavigationTargetPrefixAndIpSync(
            uri,
            out var blockReason,
            allowAboutBlank: !isRedirected);
        return new CompanionNavigationDecision(
            allowed,
            allowed ? null : (blockReason ?? $"SSRF blocked navigation to '{uri}'."));
    }

    public static CompanionNavigationDecision EvaluateFrameNavigationStarting(string? uri, bool isRedirected)
    {
        var allowed = WebFetchTool.ValidateNavigationTargetPrefixAndIpSync(
            uri,
            out var blockReason,
            allowAboutBlank: !isRedirected,
            allowAboutSrcdoc: !isRedirected);
        return new CompanionNavigationDecision(
            allowed,
            allowed ? null : (blockReason ?? $"SSRF blocked frame navigation to '{uri}'."));
    }

    public static async Task<CompanionNavigationDecision> EvaluateWebResourceRequestAsync(
        string? uri,
        bool isMainDocument,
        Func<string, CancellationToken, Task<IPAddress[]>>? asyncDnsResolver = null,
        CancellationToken ct = default)
    {
        var allowDataAndBlob = !isMainDocument;
        var (allowed, blockReason) = await WebFetchTool.ValidateNavigationTargetAsync(
            uri,
            asyncDnsResolver: asyncDnsResolver,
            allowAboutBlank: true,
            allowAboutSrcdoc: true,
            allowDataAndBlob: allowDataAndBlob,
            ct: ct).ConfigureAwait(false);

        return new CompanionNavigationDecision(
            allowed,
            allowed ? null : (blockReason ?? $"SSRF blocked navigation to '{uri}'."));
    }

    public Task PopOutAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return RunOnUiThreadAsync(async () =>
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsPoppedOut && _popoutHost is not null)
            {
                _popoutHost.Activate();
                return;
            }

            var previousUrl = _hookedCore?.Source;
            UnhookCore();
            _ready = false;
            _axEnabled = false;
            _domEnabled = false;

            var popout = _popoutHostFactory();
            popout.DockBackRequested += OnPopoutDockBackRequested;
            popout.Closed += OnPopoutClosed;

            _popoutHost = popout;
            _activeHost = popout;
            IsPoppedOut = true;

            popout.Show();

            var core = await EnsureCoreAsync(ct).ConfigureAwait(true);
            if (ShouldRestoreUrl(previousUrl) &&
                !string.Equals(core.Source, previousUrl, StringComparison.Ordinal))
            {
                core.Navigate(previousUrl!);
            }

            NotifyPaneStatus("popped-out", core.Source, core.DocumentTitle);
        }, ct);
    }

    public Task DockBackAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return RunOnUiThreadAsync(() => DockBackInternalAsync(fromClosedEvent: false, ct), ct);
    }

    public async Task NavigateAsync(string url, string? waitUntil, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var (allowed, preBlockReason) = await WebFetchTool.ValidateNavigationTargetAsync(
            url,
            asyncDnsResolver: _asyncDnsResolver,
            ct: ct).ConfigureAwait(false);
        if (!allowed)
        {
            throw new ToolExecutionException(
                ToolErrorCode.PERMISSION_DENIED,
                retryable: false,
                summary: preBlockReason ?? $"SSRF blocked navigation target '{url}'.");
        }

        await RunOnUiThreadAsync(async () =>
        {
            var core = await EnsureCoreAsync(ct).ConfigureAwait(true);
            _lastBlockedNavigationReason = null;
            NotifyPaneStatus("navigating", url, null);

            ulong? targetNavId = null;
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
            timeoutCts.CancelAfter(NavigationTimeout);
            using var reg = timeoutCts.Token.Register(() =>
            {
                _ = DispatchStopBestEffortAsync(core);

                if (ct.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(ct);
                }
                else if (_disposeCts.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(_disposeCts.Token);
                }
                else
                {
                    tcs.TrySetException(new ToolExecutionException(
                        ToolErrorCode.TRANSIENT_IO,
                        retryable: true,
                        summary: $"Companion browser navigation timed out after {NavigationTimeout.TotalSeconds:0}s for '{url}'."));
                }
            });

            void StartingHandler(object? sender, CompanionNavigationRequestArgs args)
            {
                targetNavId ??= args.NavigationId;
            }

            void CompletedHandler(object? sender, CompanionNavigationCompletedArgs args)
            {
                if (targetNavId.HasValue && args.NavigationId != targetNavId.Value)
                {
                    return;
                }

                tcs.TrySetResult(args.IsSuccess);
            }

            core.NavigationStarting += StartingHandler;
            core.NavigationCompleted += CompletedHandler;
            try
            {
                core.Navigate(url);
                var ok = await tcs.Task.ConfigureAwait(true);
                if (!string.IsNullOrWhiteSpace(_lastBlockedNavigationReason))
                {
                    throw new ToolExecutionException(
                        ToolErrorCode.PERMISSION_DENIED,
                        retryable: false,
                        summary: _lastBlockedNavigationReason);
                }
                if (!ok)
                {
                    throw new ToolExecutionException(
                        ToolErrorCode.TRANSIENT_IO,
                        retryable: true,
                        summary: $"Companion browser navigation failed for '{url}'.");
                }
            }
            finally
            {
                core.NavigationStarting -= StartingHandler;
                core.NavigationCompleted -= CompletedHandler;
            }

            NotifyPaneStatus("ready", core.Source, core.DocumentTitle);
        }, ct).ConfigureAwait(false);
    }

    public Task<string> GetCurrentUrlAsync(CancellationToken ct)
        => RunOnUiThreadAsync(async () =>
        {
            if (_disposed || (!_ready && _activeHost.CurrentCore is null))
            {
                return string.Empty;
            }
            var core = await EnsureCoreAsync(ct).ConfigureAwait(true);
            return core.Source ?? string.Empty;
        }, ct);

    public Task<string> GetPageTitleAsync(CancellationToken ct)
        => RunOnUiThreadAsync(async () =>
        {
            if (_disposed || (!_ready && _activeHost.CurrentCore is null))
            {
                return string.Empty;
            }
            var core = await EnsureCoreAsync(ct).ConfigureAwait(true);
            return core.DocumentTitle ?? string.Empty;
        }, ct);

    public Task<string> GetRawAccessibilityTreeJsonAsync(CancellationToken ct)
        => RunOnUiThreadAsync(async () =>
        {
            var core = await EnsureCoreAsync(ct).ConfigureAwait(true);
            if (!_axEnabled)
            {
                await WithTimeoutAndCancellationAsync(
                    core.CallDevToolsProtocolMethodAsync("Accessibility.enable", "{}"),
                    DefaultCdpTimeout,
                    ct).ConfigureAwait(true);
                _axEnabled = true;
            }
            return await WithTimeoutAndCancellationAsync(
                core.CallDevToolsProtocolMethodAsync("Accessibility.getFullAXTree", "{}"),
                DefaultCdpTimeout,
                ct).ConfigureAwait(true);
        }, ct);

    public Task ActByBackendNodeIdAsync(int backendDomNodeId, string action, string? value, CancellationToken ct)
        => RunOnUiThreadAsync(async () =>
        {
            var core = await EnsureCoreAsync(ct).ConfigureAwait(true);
            if (!_domEnabled)
            {
                await WithTimeoutAndCancellationAsync(
                    core.CallDevToolsProtocolMethodAsync("DOM.enable", "{}"),
                    DefaultCdpTimeout,
                    ct).ConfigureAwait(true);
                _domEnabled = true;
            }

            var resolvePayload = JsonSerializer.Serialize(new { backendNodeId = backendDomNodeId });
            var resolveJson = await WithTimeoutAndCancellationAsync(
                core.CallDevToolsProtocolMethodAsync("DOM.resolveNode", resolvePayload),
                DefaultCdpTimeout,
                ct).ConfigureAwait(true);

            using var resolveDoc = JsonDocument.Parse(resolveJson);
            if (!resolveDoc.RootElement.TryGetProperty("object", out var objEl) ||
                !objEl.TryGetProperty("objectId", out var objIdEl) ||
                string.IsNullOrWhiteSpace(objIdEl.GetString()))
            {
                throw new ToolExecutionException(
                    ToolErrorCode.SCHEMA_VALIDATION,
                    retryable: true,
                    summary: $"Could not resolve DOM element for backendNodeId {backendDomNodeId}.");
            }

            var objectId = objIdEl.GetString()!;
            var normalizedAction = (action ?? string.Empty).Trim().ToLowerInvariant();
            string functionDecl = normalizedAction switch
            {
                "click" => """
                    function() {
                        this.scrollIntoView({ block: 'center', inline: 'center' });
                        this.focus?.();
                        this.click();
                        return 'ok';
                    }
                    """,
                "type" => """
                    function(val) {
                        this.scrollIntoView({ block: 'center', inline: 'center' });
                        this.focus?.();
                        if ('value' in this) {
                            this.value = val ?? '';
                            this.dispatchEvent(new Event('input', { bubbles: true }));
                            this.dispatchEvent(new Event('change', { bubbles: true }));
                        } else if (this.isContentEditable) {
                            this.textContent = val ?? '';
                            this.dispatchEvent(new InputEvent('input', { bubbles: true, data: val ?? '' }));
                        }
                        return 'ok';
                    }
                    """,
                "select" => """
                    function(val) {
                        this.scrollIntoView({ block: 'center', inline: 'center' });
                        this.focus?.();
                        if (this.tagName === 'SELECT') {
                            const target = String(val ?? '');
                            for (const opt of this.options) {
                                if (opt.value === target || opt.text.trim() === target) {
                                    this.value = opt.value;
                                    break;
                                }
                            }
                            this.dispatchEvent(new Event('change', { bubbles: true }));
                        }
                        return 'ok';
                    }
                    """,
                "press" => """
                    function(keyName) {
                        this.focus?.();
                        const k = String(keyName || 'Enter');
                        this.dispatchEvent(new KeyboardEvent('keydown', { key: k, bubbles: true }));
                        this.dispatchEvent(new KeyboardEvent('keypress', { key: k, bubbles: true }));
                        this.dispatchEvent(new KeyboardEvent('keyup', { key: k, bubbles: true }));
                        if (k === 'Enter' && this.form) {
                            this.form.requestSubmit ? this.form.requestSubmit() : this.form.submit();
                        }
                        return 'ok';
                    }
                    """,
                "scroll" => """
                    function(delta) {
                        const y = Number.parseFloat(delta || '400');
                        this.scrollIntoView({ block: 'center', inline: 'center' });
                        window.scrollBy(0, Number.isFinite(y) ? y : 400);
                        return 'ok';
                    }
                    """,
                _ => throw new ToolExecutionException(ToolErrorCode.SCHEMA_VALIDATION, retryable: true, summary: $"Unsupported browser action '{action}'.")
            };

            var callPayload = JsonSerializer.Serialize(new
            {
                objectId,
                functionDeclaration = functionDecl,
                arguments = normalizedAction == "click"
                    ? Array.Empty<object>()
                    : new object[] { new { value = value ?? string.Empty } },
                returnByValue = true
            });

            try
            {
                var callJson = await WithTimeoutAndCancellationAsync(
                    core.CallDevToolsProtocolMethodAsync("Runtime.callFunctionOn", callPayload),
                    DefaultCdpTimeout,
                    ct).ConfigureAwait(true);

                ThrowIfCdpException(callJson, normalizedAction);
            }
            finally
            {
                try
                {
                    var releasePayload = JsonSerializer.Serialize(new { objectId });
                    await WithTimeoutAndCancellationAsync(
                        core.CallDevToolsProtocolMethodAsync("Runtime.releaseObject", releasePayload),
                        TimeSpan.FromSeconds(5),
                        CancellationToken.None).ConfigureAwait(true);
                }
                catch
                {
                    // Best-effort CDP object release.
                }
            }
        }, ct);

    public Task<string> ExtractContentAsync(string mode, string? selector, CancellationToken ct)
        => RunOnUiThreadAsync(async () =>
        {
            var core = await EnsureCoreAsync(ct).ConfigureAwait(true);
            var modeJson = JsonSerializer.Serialize(mode);
            var selectorJson = JsonSerializer.Serialize(selector ?? string.Empty);

            var script = $$"""
                (() => {
                    const mode = {{modeJson}};
                    const selector = {{selectorJson}};
                    const root = selector ? (document.querySelector(selector) || document.body) : document.body;
                    if (!root) return '';
                    if (mode === 'table_csv') {
                        const table = root.matches && root.matches('table') ? root : root.querySelector('table');
                        if (!table) return '';
                        const rows = [];
                        for (const tr of table.querySelectorAll('tr')) {
                            const cells = [...tr.querySelectorAll('th,td')].map(td => (td.innerText || '').trim());
                            if (cells.length > 0) rows.push(cells);
                        }
                        return JSON.stringify(rows);
                    }
                    if (mode === 'json') {
                        const links = [...root.querySelectorAll('a[href]')].slice(0, 50).map(a => ({
                            text: (a.innerText || '').trim(),
                            href: a.href
                        }));
                        const headings = [...root.querySelectorAll('h1,h2,h3')].slice(0, 30).map(h => ({
                            tag: h.tagName,
                            text: (h.innerText || '').trim()
                        }));
                        return JSON.stringify({
                            title: document.title,
                            url: location.href,
                            headings,
                            links,
                            text: (root.innerText || '').slice(0, 12000)
                        });
                    }
                    const lines = [];
                    const headings = [...root.querySelectorAll('h1,h2,h3')];
                    if (headings.length > 0) {
                        for (const h of headings.slice(0, 20)) {
                            const lvl = h.tagName === 'H1' ? '#' : (h.tagName === 'H2' ? '##' : '###');
                            const t = (h.innerText || '').trim();
                            if (t) lines.push(`${lvl} ${t}`);
                        }
                    }
                    lines.push((root.innerText || '').trim());
                    return lines.join('\n\n');
                })();
                """;

            var rawResult = await WithTimeoutAndCancellationAsync(
                core.ExecuteScriptAsync(script),
                DefaultCdpTimeout,
                ct).ConfigureAwait(true);
            return JsonSerializer.Deserialize<string>(rawResult) ?? string.Empty;
        }, ct);

    public Task<byte[]> CaptureScreenshotPngAsync(bool fullPage, CancellationToken ct)
        => RunOnUiThreadAsync(async () =>
        {
            var core = await EnsureCoreAsync(ct).ConfigureAwait(true);
            var payload = JsonSerializer.Serialize(new
            {
                format = "png",
                captureBeyondViewport = fullPage
            });
            var json = await WithTimeoutAndCancellationAsync(
                core.CallDevToolsProtocolMethodAsync("Page.captureScreenshot", payload),
                DefaultCdpTimeout,
                ct).ConfigureAwait(true);
            using var doc = JsonDocument.Parse(json);
            var b64 = doc.RootElement.TryGetProperty("data", out var dataEl) ? dataEl.GetString() : null;
            return string.IsNullOrWhiteSpace(b64) ? Array.Empty<byte>() : Convert.FromBase64String(b64);
        }, ct);

    public Task FocusBrowserPaneAsync(string reason, string instructions, CancellationToken ct)
        => RunOnUiThreadAsync(async () =>
        {
            var core = await EnsureCoreAsync(ct).ConfigureAwait(true);
            if (IsPoppedOut && _popoutHost is not null)
            {
                _popoutHost.Activate();
            }
            NotifyPaneStatus($"handoff:{reason}", core.Source, instructions);
        }, ct);

    private async Task DockBackInternalAsync(bool fromClosedEvent, CancellationToken ct)
    {
        if (_disposed || _isDockingBack || _popoutHost is null)
        {
            return;
        }

        _isDockingBack = true;
        try
        {
            var previousUrl = _hookedCore?.Source;
            UnhookCore();
            _ready = false;
            _axEnabled = false;
            _domEnabled = false;

            var hostToClose = _popoutHost;
            _popoutHost = null;
            hostToClose.DockBackRequested -= OnPopoutDockBackRequested;
            hostToClose.Closed -= OnPopoutClosed;

            IsPoppedOut = false;
            _activeHost = _dockedHost;

            if (!fromClosedEvent)
            {
                hostToClose.Close();
            }

            var core = await EnsureCoreAsync(ct).ConfigureAwait(true);
            if (ShouldRestoreUrl(previousUrl) &&
                !string.Equals(core.Source, previousUrl, StringComparison.Ordinal))
            {
                core.Navigate(previousUrl!);
            }

            NotifyPaneStatus("docked", core.Source, core.DocumentTitle);
        }
        finally
        {
            _isDockingBack = false;
        }
    }

    private async void OnPopoutDockBackRequested(object? sender, EventArgs e)
    {
        try
        {
            await DockBackInternalAsync(fromClosedEvent: false, _disposeCts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation during shutdown.
        }
        catch (ObjectDisposedException)
        {
            // Ignore disposal race.
        }
    }

    private async void OnPopoutClosed(object? sender, EventArgs e)
    {
        try
        {
            await DockBackInternalAsync(fromClosedEvent: true, _disposeCts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation during shutdown.
        }
        catch (ObjectDisposedException)
        {
            // Ignore disposal race.
        }
    }

    private async Task<ICompanionCoreSurface> EnsureCoreAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_ready && _activeHost.CurrentCore is { } existingReadyCore && ReferenceEquals(_hookedCore, existingReadyCore))
        {
            ApplyHardenedSettings(existingReadyCore);
            return existingReadyCore;
        }

        await _initLock.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_ready && _activeHost.CurrentCore is { } readyCore && ReferenceEquals(_hookedCore, readyCore))
            {
                ApplyHardenedSettings(readyCore);
                return readyCore;
            }

            var env = _environmentProvider?.Invoke();
            if (env is null && _ownedEnvironmentFactory is not null)
            {
                env = await _ownedEnvironmentFactory(ct).ConfigureAwait(true);
            }

            var core = await WithTimeoutAndCancellationAsync(
                _activeHost.EnsureCoreAsync(env, ct),
                DefaultCdpTimeout,
                ct).ConfigureAwait(true);

            AttachCoreInterceptors(core);
            _ready = true;
            return core;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private static void ApplyHardenedSettings(ICompanionCoreSurface core)
    {
        core.AreDefaultContextMenusEnabled = true;
        core.IsStatusBarEnabled = true;
        core.AreHostObjectsAllowed = false;
        core.IsWebMessageEnabled = false;
        core.AreDevToolsEnabled = false;
    }

    private void AttachCoreInterceptors(ICompanionCoreSurface core)
    {
        if (_hookedCore is not null && !ReferenceEquals(_hookedCore, core))
        {
            UnhookCore();
        }

        // Defensive unsubscribe first to guarantee idempotency on re-attach.
        UnsubscribeHandlers(core);
        ApplyHardenedSettings(core);
        core.EnsureWebResourceRequestedFilterAll();

        core.NavigationStarting += OnNavigationStarting;
        core.FrameNavigationStarting += OnFrameNavigationStarting;
        core.NewWindowRequested += OnNewWindowRequested;
        core.WebResourceRequested += OnWebResourceRequested;
        core.DownloadStarting += OnDownloadStarting;
        core.PermissionRequested += OnPermissionRequested;

        _hookedCore = core;
    }

    private void UnhookCore()
    {
        var core = _hookedCore;
        if (core is null)
        {
            return;
        }

        _hookedCore = null;
        UnsubscribeHandlers(core);
        try
        {
            core.Dispose();
        }
        catch
        {
            // Ignore teardown errors if WebView2 is already disposed.
        }
    }

    private void UnsubscribeHandlers(ICompanionCoreSurface core)
    {
        try
        {
            core.NavigationStarting -= OnNavigationStarting;
            core.FrameNavigationStarting -= OnFrameNavigationStarting;
            core.NewWindowRequested -= OnNewWindowRequested;
            core.WebResourceRequested -= OnWebResourceRequested;
            core.DownloadStarting -= OnDownloadStarting;
            core.PermissionRequested -= OnPermissionRequested;
        }
        catch
        {
            // Ignore unhook errors if WebView2 is already torn down.
        }
    }

    private static bool ShouldRestoreUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            string.Equals(url, "about:blank", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return WebFetchTool.ValidateNavigationTargetPrefixAndIpSync(url, out _, allowAboutBlank: false);
    }

    private void NotifyPaneStatus(string status, string? url, string? detail)
    {
        _showPaneCallback(status, url, detail);
        if (IsPoppedOut && _popoutHost is not null)
        {
            _popoutHost.UpdateStatus(status, url, detail);
        }
    }

    private void OnNavigationStarting(object? sender, CompanionNavigationRequestArgs args)
    {
        var decision = EvaluateNavigationStarting(args.Uri, args.IsRedirected);
        if (!decision.Allowed)
        {
            args.Cancel = true;
            var reason = decision.BlockReason ?? $"SSRF blocked navigation to '{args.Uri}'.";
            _lastBlockedNavigationReason = reason;
            NotifyPaneStatus("blocked", args.Uri, reason);
        }
    }

    private void OnFrameNavigationStarting(object? sender, CompanionNavigationRequestArgs args)
    {
        var decision = EvaluateFrameNavigationStarting(args.Uri, args.IsRedirected);
        if (!decision.Allowed)
        {
            // Block iframe navigation without overwriting main page _lastBlockedNavigationReason.
            args.Cancel = true;
        }
    }

    private async void OnWebResourceRequested(object? sender, CompanionWebResourceArgs args)
    {
        using var deferral = args.BeginDeferral();
        try
        {
            var decision = await EvaluateWebResourceRequestAsync(
                args.Uri,
                args.IsMainDocument,
                _asyncDnsResolver,
                _disposeCts.Token).ConfigureAwait(true);

            if (!decision.Allowed)
            {
                args.SetResponse(403, "Forbidden");
                if (args.IsMainDocument)
                {
                    var reason = decision.BlockReason ?? $"SSRF blocked navigation to '{args.Uri}'.";
                    _lastBlockedNavigationReason = reason;
                    NotifyPaneStatus("blocked", args.Uri, reason);
                }
            }
        }
        catch (OperationCanceledException)
        {
            args.SetResponse(403, "Forbidden");
        }
    }

    private async void OnNewWindowRequested(object? sender, CompanionNewWindowArgs args)
    {
        args.Handled = true;
        using var deferral = args.BeginDeferral();
        try
        {
            var (allowed, _) = await WebFetchTool.ValidateNavigationTargetAsync(
                args.Uri,
                asyncDnsResolver: _asyncDnsResolver,
                ct: _disposeCts.Token).ConfigureAwait(true);
            if (allowed && _activeHost.CurrentCore is { } core && !string.IsNullOrWhiteSpace(args.Uri))
            {
                core.Navigate(args.Uri);
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore during shutdown.
        }
    }

    private static void OnDownloadStarting(object? sender, CompanionCancelArgs args)
    {
        args.Cancel = true;
        args.Handled = true;
    }

    private static void OnPermissionRequested(object? sender, CompanionPermissionArgs args)
    {
        args.Denied = true;
        args.Handled = true;
    }

    private Task DispatchStopBestEffortAsync(ICompanionCoreSurface core)
    {
        if (_dispatchStopAsync is not null)
        {
            return _dispatchStopAsync(() =>
            {
                try
                {
                    core.Stop();
                }
                catch
                {
                    // Ignore stop failures during timeout/cancellation.
                }
            });
        }

        try
        {
            core.Stop();
        }
        catch
        {
            // Ignore stop failures during timeout/cancellation.
        }

        return Task.CompletedTask;
    }

    private static void ThrowIfCdpException(string cdpResponseJson, string action)
    {
        if (string.IsNullOrWhiteSpace(cdpResponseJson))
        {
            return;
        }

        using var doc = JsonDocument.Parse(cdpResponseJson);
        if (doc.RootElement.TryGetProperty("exceptionDetails", out var exEl) &&
            exEl.ValueKind == JsonValueKind.Object)
        {
            var detail = exEl.TryGetProperty("exception", out var inner) &&
                         inner.ValueKind == JsonValueKind.Object &&
                         inner.TryGetProperty("description", out var descEl)
                ? descEl.GetString()
                : exEl.TryGetProperty("text", out var textEl)
                    ? textEl.GetString()
                    : null;

            throw new ToolExecutionException(
                ToolErrorCode.SCHEMA_VALIDATION,
                retryable: true,
                summary: $"Browser action '{action}' threw script error: {detail ?? "unknown error"}");
        }
    }

    private static async Task WithTimeoutAndCancellationAsync(Task task, TimeSpan timeout, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        await task.WaitAsync(linked.Token).ConfigureAwait(true);
    }

    private static async Task<T> WithTimeoutAndCancellationAsync<T>(Task<T> task, TimeSpan timeout, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        return await task.WaitAsync(linked.Token).ConfigureAwait(true);
    }

    private Task RunOnUiThreadAsync(Func<Task> action, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_uiRunner is null || (_isUiThread is not null && _isUiThread()))
        {
            return action();
        }

        return _uiRunner(action, ct);
    }

    private Task<T> RunOnUiThreadAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_uiRunner is null || (_isUiThread is not null && _isUiThread()))
        {
            return action();
        }

        T? result = default;
        return _uiRunner(async () => { result = await action().ConfigureAwait(true); }, ct)
            .ContinueWith(_ => result!, ct, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _disposeCts.Cancel();
        }
        catch
        {
            // Ignore cancellation errors on dispose.
        }

        void CleanupOnUi()
        {
            UnhookCore();
            if (_popoutHost is not null)
            {
                var popout = _popoutHost;
                _popoutHost = null;
                popout.DockBackRequested -= OnPopoutDockBackRequested;
                popout.Closed -= OnPopoutClosed;
                try
                {
                    popout.Close();
                }
                catch
                {
                    // Ignore close errors during shutdown.
                }
            }

            IsPoppedOut = false;
            _activeHost = _dockedHost;
        }

        if (_invokeSyncOnUi is null || (_isUiThread is not null && _isUiThread()))
        {
            CleanupOnUi();
        }
        else
        {
            try
            {
                _invokeSyncOnUi(CleanupOnUi);
            }
            catch
            {
                // Ignore dispatcher shutdown errors.
            }
        }

        _disposeCts.Dispose();
        _initLock.Dispose();
    }

    private class WpfWebView2SurfaceHost : ICompanionSurfaceHost
    {
        private readonly WebView2 _webView;
        private CoreWebView2? _wrappedRawCore;
        private WpfCoreWebView2Surface? _wrappedSurface;

        public WpfWebView2SurfaceHost(WebView2 webView)
        {
            _webView = webView ?? throw new ArgumentNullException(nameof(webView));
        }

        public ICompanionCoreSurface? CurrentCore
        {
            get
            {
                var core = _webView.CoreWebView2;
                if (core is null)
                {
                    return null;
                }

                if (!ReferenceEquals(_wrappedRawCore, core) || _wrappedSurface is null)
                {
                    _wrappedSurface?.Dispose();
                    _wrappedRawCore = core;
                    _wrappedSurface = new WpfCoreWebView2Surface(core);
                }

                return _wrappedSurface;
            }
        }

        public async Task<ICompanionCoreSurface> EnsureCoreAsync(CoreWebView2Environment? env, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (_webView.CoreWebView2 is null)
            {
                await _webView.EnsureCoreWebView2Async(env).ConfigureAwait(true);
            }

            var core = _webView.CoreWebView2 ?? throw new InvalidOperationException("WebView2 CoreWebView2 failed to initialize.");
            if (!ReferenceEquals(_wrappedRawCore, core) || _wrappedSurface is null)
            {
                _wrappedSurface?.Dispose();
                _wrappedRawCore = core;
                _wrappedSurface = new WpfCoreWebView2Surface(core);
            }

            return _wrappedSurface;
        }

        public virtual void Show() { }
        public virtual void Activate() { }
        public virtual void Close() { }
        public virtual void UpdateStatus(string status, string? url, string? detail) { }

        public virtual event EventHandler? DockBackRequested
        {
            add { }
            remove { }
        }

        public virtual event EventHandler? Closed
        {
            add { }
            remove { }
        }
    }

    private sealed class WpfCompanionWindowHost : WpfWebView2SurfaceHost
    {
        private readonly CompanionBrowserWindow _window;

        public WpfCompanionWindowHost(CompanionBrowserWindow window)
            : base(window.BrowserWebView)
        {
            _window = window;
        }

        public override void Show() => _window.Show();
        public override void Activate() => _window.Activate();
        public override void Close() => _window.Close();
        public override void UpdateStatus(string status, string? url, string? detail) => _window.UpdateStatus(status, url, detail);

        public override event EventHandler? DockBackRequested
        {
            add => _window.DockBackRequested += value;
            remove => _window.DockBackRequested -= value;
        }

        public override event EventHandler? Closed
        {
            add => _window.Closed += value;
            remove => _window.Closed -= value;
        }
    }

    private sealed class WpfCoreWebView2Surface : ICompanionCoreSurface
    {
        private readonly CoreWebView2 _core;
        private bool _filterAdded;
        private bool _disposed;

        public WpfCoreWebView2Surface(CoreWebView2 core)
        {
            _core = core ?? throw new ArgumentNullException(nameof(core));
            _core.NavigationStarting += HandleNavigationStarting;
            _core.FrameNavigationStarting += HandleFrameNavigationStarting;
            _core.NavigationCompleted += HandleNavigationCompleted;
            _core.NewWindowRequested += HandleNewWindowRequested;
            _core.WebResourceRequested += HandleWebResourceRequested;
            _core.DownloadStarting += HandleDownloadStarting;
            _core.PermissionRequested += HandlePermissionRequested;
        }

        public string Source => _core.Source;
        public string DocumentTitle => _core.DocumentTitle;

        public bool IsWebMessageEnabled
        {
            get => _core.Settings.IsWebMessageEnabled;
            set => _core.Settings.IsWebMessageEnabled = value;
        }

        public bool AreHostObjectsAllowed
        {
            get => _core.Settings.AreHostObjectsAllowed;
            set => _core.Settings.AreHostObjectsAllowed = value;
        }

        public bool AreDevToolsEnabled
        {
            get => _core.Settings.AreDevToolsEnabled;
            set => _core.Settings.AreDevToolsEnabled = value;
        }

        public bool AreDefaultContextMenusEnabled
        {
            get => _core.Settings.AreDefaultContextMenusEnabled;
            set => _core.Settings.AreDefaultContextMenusEnabled = value;
        }

        public bool IsStatusBarEnabled
        {
            get => _core.Settings.IsStatusBarEnabled;
            set => _core.Settings.IsStatusBarEnabled = value;
        }

        public event EventHandler<CompanionNavigationRequestArgs>? NavigationStarting;
        public event EventHandler<CompanionNavigationRequestArgs>? FrameNavigationStarting;
        public event EventHandler<CompanionNavigationCompletedArgs>? NavigationCompleted;
        public event EventHandler<CompanionNewWindowArgs>? NewWindowRequested;
        public event EventHandler<CompanionWebResourceArgs>? WebResourceRequested;
        public event EventHandler<CompanionCancelArgs>? DownloadStarting;
        public event EventHandler<CompanionPermissionArgs>? PermissionRequested;

        public void Navigate(string url) => _core.Navigate(url);
        public void Stop() => _core.Stop();

        public void EnsureWebResourceRequestedFilterAll()
        {
            if (_filterAdded)
            {
                return;
            }

            _core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            _filterAdded = true;
        }

        public Task<string> CallDevToolsProtocolMethodAsync(string methodName, string parametersJson)
            => _core.CallDevToolsProtocolMethodAsync(methodName, parametersJson);

        public Task<string> ExecuteScriptAsync(string script)
            => _core.ExecuteScriptAsync(script);

        private void HandleNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
        {
            var wrapped = new CompanionNavigationRequestArgs(args.Uri, args.IsRedirected, args.NavigationId);
            NavigationStarting?.Invoke(this, wrapped);
            if (wrapped.Cancel)
            {
                args.Cancel = true;
            }
        }

        private void HandleFrameNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
        {
            var wrapped = new CompanionNavigationRequestArgs(args.Uri, args.IsRedirected, args.NavigationId);
            FrameNavigationStarting?.Invoke(this, wrapped);
            if (wrapped.Cancel)
            {
                args.Cancel = true;
            }
        }

        private void HandleNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            NavigationCompleted?.Invoke(this, new CompanionNavigationCompletedArgs(args.NavigationId, args.IsSuccess));
        }

        private void HandleNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs args)
        {
            var deferral = args.GetDeferral();
            var wrapped = new CompanionNewWindowArgs(args.Uri, () => deferral.Complete());
            NewWindowRequested?.Invoke(this, wrapped);
            if (wrapped.Handled)
            {
                args.Handled = true;
            }
        }

        private void HandleWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs args)
        {
            var deferral = args.GetDeferral();
            var isMainDocument = args.ResourceContext == CoreWebView2WebResourceContext.Document;
            var wrapped = new CompanionWebResourceArgs(
                args.Request?.Uri,
                isMainDocument,
                (statusCode, reasonPhrase) =>
                {
                    args.Response = _core.Environment.CreateWebResourceResponse(null, statusCode, reasonPhrase, string.Empty);
                },
                deferralComplete: () => deferral.Complete());
            WebResourceRequested?.Invoke(this, wrapped);
        }

        private void HandleDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs args)
        {
            var wrapped = new CompanionCancelArgs();
            DownloadStarting?.Invoke(this, wrapped);
            if (wrapped.Cancel)
            {
                args.Cancel = true;
            }
            if (wrapped.Handled)
            {
                args.Handled = true;
            }
        }

        private void HandlePermissionRequested(object? sender, CoreWebView2PermissionRequestedEventArgs args)
        {
            var wrapped = new CompanionPermissionArgs();
            PermissionRequested?.Invoke(this, wrapped);
            if (wrapped.Denied)
            {
                args.State = CoreWebView2PermissionState.Deny;
            }
            if (wrapped.Handled)
            {
                args.Handled = true;
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                _core.NavigationStarting -= HandleNavigationStarting;
                _core.FrameNavigationStarting -= HandleFrameNavigationStarting;
                _core.NavigationCompleted -= HandleNavigationCompleted;
                _core.NewWindowRequested -= HandleNewWindowRequested;
                _core.WebResourceRequested -= HandleWebResourceRequested;
                _core.DownloadStarting -= HandleDownloadStarting;
                _core.PermissionRequested -= HandlePermissionRequested;
            }
            catch
            {
                // Ignore unhook errors if CoreWebView2 is already torn down.
            }
        }
    }
}
