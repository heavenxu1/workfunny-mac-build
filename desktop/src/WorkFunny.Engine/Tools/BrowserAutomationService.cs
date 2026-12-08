using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;

namespace WorkFunny.Engine.Tools;

public interface IBrowserBridge
{
    Task NavigateAsync(string url, string? waitUntil, CancellationToken ct);
    Task<string> GetCurrentUrlAsync(CancellationToken ct);
    Task<string> GetPageTitleAsync(CancellationToken ct);
    Task<string> GetRawAccessibilityTreeJsonAsync(CancellationToken ct);
    Task ActByBackendNodeIdAsync(int backendDomNodeId, string action, string? value, CancellationToken ct);
    Task<string> ExtractContentAsync(string mode, string? selector, CancellationToken ct);
    Task<byte[]> CaptureScreenshotPngAsync(bool fullPage, CancellationToken ct);
    Task FocusBrowserPaneAsync(string reason, string instructions, CancellationToken ct);
}

/// <summary>
/// Companion WebView2 + CDP browser automation engine implementing 7 primitives with strict SSRF protection,
/// CDP AXTree compression to compact [eN] refs, CSV/Markdown table extraction, screenshots, and human handoff.
/// </summary>
public sealed partial class BrowserAutomationService : IDisposable
{
    public const int MaxAxTreeDepth = 128;
    public const int MaxRawAxNodes = 20_000;
    public const int MaxAxNodeNameLength = 300;
    public const int MaxAxNodeValueLength = 500;
    public const int MaxExtractedContentLength = 64_000;
    public const int MaxScreenshotBytes = 10 * 1024 * 1024;
    public const int MaxScreenshotsPerDir = 50;
    public const long MaxScreenshotDirBytes = 50L * 1024 * 1024;
    public static readonly TimeSpan DefaultHandoffTimeout = TimeSpan.FromMinutes(10);

    private sealed record PendingHandoffEntry(
        string RequestId,
        string SessionId,
        TaskCompletionSource<BrowserHandoffResult> Tcs,
        LinkedListNode<string> FifoNode);

    private static readonly HashSet<string> AllowedActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "click", "type", "press", "select", "scroll"
    };

    private static readonly HashSet<string> AllowedExtractModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "markdown", "table_csv", "json"
    };

    private static readonly HashSet<string> CollapsedNoiseRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "none", "generic", "GenericContainer", "RootWebArea", "WebArea",
        "InlineTextBox", "LineBreak", "Ignored",
        "LayoutTable", "LayoutTableRow", "LayoutTableCell"
    };

    private static readonly HashSet<string> InteractiveRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "button", "link", "textbox", "searchbox", "combobox", "listbox", "option",
        "checkbox", "radio", "switch", "tab", "menuitem", "menuitemcheckbox",
        "menuitemradio", "slider", "spinbutton", "treeitem"
    };

    private static readonly HashSet<string> StructuralContainerRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "group", "region", "section", "article", "main", "navigation", "banner",
        "contentinfo", "complementary", "form", "list", "table", "row", "rowgroup",
        "paragraph", "div", "Unknown"
    };

    private readonly IBrowserBridge _bridge;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>>? _dnsResolver;
    private readonly TimeSpan _handoffTimeout;
    private readonly SemaphoreSlim _opLock = new(1, 1);
    private readonly object _refLock = new();
    private Dictionary<string, int> _refToBackendNodeId = new(StringComparer.OrdinalIgnoreCase);
    private string? _activeSessionId;
    private bool _lastPageBlocked;

    private readonly object _handoffSync = new();
    private readonly Dictionary<string, PendingHandoffEntry> _pendingHandoffs = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _handoffFifoOrder = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private bool _disposed;

    public event Action<RpcEvent>? EventEmitted;

    public BrowserAutomationService(
        IBrowserBridge bridge,
        Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver = null,
        TimeSpan? handoffTimeout = null)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _dnsResolver = dnsResolver;
        _handoffTimeout = handoffTimeout is { } t && t > TimeSpan.Zero ? t : DefaultHandoffTimeout;
    }

    public int PendingHandoffCount
    {
        get
        {
            lock (_handoffSync)
            {
                return _pendingHandoffs.Count;
            }
        }
    }

    public async Task<BrowserNavigateResult> NavigateAsync(
        string url,
        string? waitUntil = "load",
        CancellationToken ct = default,
        string? sessionId = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var targetUri = await ValidateBrowserUrlAsync(url, ct).ConfigureAwait(false);

        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureSessionScopeLocked(sessionId);
            await _bridge.NavigateAsync(targetUri.ToString(), waitUntil, ct).ConfigureAwait(false);

            var currentUrl = await _bridge.GetCurrentUrlAsync(ct).ConfigureAwait(false);
            var effectiveUrl = string.IsNullOrWhiteSpace(currentUrl) ? targetUri.ToString() : currentUrl.Trim();
            var redirected = !string.Equals(
                effectiveUrl.TrimEnd('/'),
                targetUri.ToString().TrimEnd('/'),
                StringComparison.OrdinalIgnoreCase);

            await ValidatePostNavigationUrlAsync(currentUrl, effectiveUrl, ct).ConfigureAwait(false);

            lock (_refLock)
            {
                _refToBackendNodeId.Clear();
            }

            var title = await _bridge.GetPageTitleAsync(ct).ConfigureAwait(false) ?? string.Empty;
            return new BrowserNavigateResult(effectiveUrl, title, redirected);
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task<BrowserSnapshotResult> SnapshotAsync(
        int maxNodes = 120,
        CancellationToken ct = default,
        string? sessionId = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var limit = Math.Clamp(maxNodes, 1, 500);

        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureSessionScopeLocked(sessionId);
            var url = await _bridge.GetCurrentUrlAsync(ct).ConfigureAwait(false) ?? string.Empty;
            await EnsureActivePageSafeAsync(url, ct).ConfigureAwait(false);

            var title = await _bridge.GetPageTitleAsync(ct).ConfigureAwait(false) ?? string.Empty;
            var rawJson = await _bridge.GetRawAccessibilityTreeJsonAsync(ct).ConfigureAwait(false);

            var parsed = ParseAndCompressAxTree(rawJson, limit);

            lock (_refLock)
            {
                var nextMap = new Dictionary<string, int>(parsed.Nodes.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var node in parsed.Nodes)
                {
                    nextMap[node.Ref] = node.BackendDomNodeId;
                }
                _refToBackendNodeId = nextMap;
            }

            return new BrowserSnapshotResult(
                url,
                title,
                parsed.SnapshotText,
                parsed.Nodes,
                parsed.TotalNodesBeforeCompression,
                parsed.Nodes.Count,
                parsed.Truncated);
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task<BrowserActResult> ActAsync(
        string refId,
        string action,
        string? value = null,
        CancellationToken ct = default,
        string? sessionId = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(refId))
        {
            throw new ToolExecutionException(
                ToolErrorCode.SCHEMA_VALIDATION,
                retryable: true,
                summary: "Element ref is required for browser_act.",
                nextAction: "Call browser_snapshot first and provide a valid ref like 'e1'.");
        }

        if (string.IsNullOrWhiteSpace(action) || !AllowedActions.Contains(action.Trim()))
        {
            throw new ToolExecutionException(
                ToolErrorCode.SCHEMA_VALIDATION,
                retryable: true,
                summary: $"Unsupported browser action '{action}'. Allowed: click, type, press, select, scroll.");
        }

        var normalizedRef = refId.Trim();
        var normalizedAction = action.Trim().ToLowerInvariant();

        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureSessionScopeLocked(sessionId);
            var preUrl = await _bridge.GetCurrentUrlAsync(ct).ConfigureAwait(false) ?? string.Empty;
            await EnsureActivePageSafeAsync(preUrl, ct).ConfigureAwait(false);
            var backendNodeId = ResolveBackendNodeId(normalizedRef);

            await _bridge.ActByBackendNodeIdAsync(backendNodeId, normalizedAction, value, ct).ConfigureAwait(false);

            var currentUrl = await _bridge.GetCurrentUrlAsync(ct).ConfigureAwait(false) ?? string.Empty;
            await ValidatePostNavigationUrlAsync(currentUrl, currentUrl, ct).ConfigureAwait(false);

            return new BrowserActResult(normalizedRef, normalizedAction, true, currentUrl);
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task<BrowserFillFormResult> FillFormAsync(
        IReadOnlyList<BrowserFillField> fields,
        CancellationToken ct = default,
        string? sessionId = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (fields is null || fields.Count == 0)
        {
            throw new ToolExecutionException(
                ToolErrorCode.SCHEMA_VALIDATION,
                retryable: true,
                summary: "At least one { ref, value } entry is required for browser_fill_form.");
        }

        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureSessionScopeLocked(sessionId);
            var resolved = new List<(string Ref, int BackendNodeId, string Value)>(fields.Count);
            foreach (var field in fields)
            {
                if (field is null || string.IsNullOrWhiteSpace(field.Ref))
                {
                    throw new ToolExecutionException(
                        ToolErrorCode.SCHEMA_VALIDATION,
                        retryable: true,
                        summary: "Each form field entry must specify a non-empty 'ref'.");
                }

                var refKey = field.Ref.Trim();
                var backendId = ResolveBackendNodeId(refKey);
                resolved.Add((refKey, backendId, field.Value ?? string.Empty));
            }

            var preUrl = await _bridge.GetCurrentUrlAsync(ct).ConfigureAwait(false) ?? string.Empty;
            await EnsureActivePageSafeAsync(preUrl, ct).ConfigureAwait(false);

            var results = new List<BrowserActResult>(resolved.Count);
            foreach (var item in resolved)
            {
                await _bridge.ActByBackendNodeIdAsync(item.BackendNodeId, "type", item.Value, ct).ConfigureAwait(false);
                results.Add(new BrowserActResult(item.Ref, "type", true, string.Empty));
            }

            var currentUrl = await _bridge.GetCurrentUrlAsync(ct).ConfigureAwait(false) ?? string.Empty;
            await ValidatePostNavigationUrlAsync(currentUrl, currentUrl, ct).ConfigureAwait(false);

            return new BrowserFillFormResult(results.Count, results, currentUrl);
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task<BrowserExtractResult> ExtractAsync(
        string mode,
        string? selector = null,
        CancellationToken ct = default,
        string? sessionId = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(mode) || !AllowedExtractModes.Contains(mode.Trim()))
        {
            throw new ToolExecutionException(
                ToolErrorCode.SCHEMA_VALIDATION,
                retryable: true,
                summary: $"Unsupported extract mode '{mode}'. Allowed: markdown, table_csv, json.");
        }

        var normalizedMode = mode.Trim().ToLowerInvariant();
        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureSessionScopeLocked(sessionId);
            var currentUrl = await _bridge.GetCurrentUrlAsync(ct).ConfigureAwait(false) ?? string.Empty;
            await EnsureActivePageSafeAsync(currentUrl, ct).ConfigureAwait(false);

            var raw = await _bridge.ExtractContentAsync(normalizedMode, selector, ct).ConfigureAwait(false) ?? string.Empty;

            var (formatted, rowCount) = FormatExtractedContent(normalizedMode, raw);
            return new BrowserExtractResult(normalizedMode, currentUrl, formatted, selector, rowCount);
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task<BrowserScreenshotResult> ScreenshotAsync(
        string sessionCacheDir,
        bool fullPage = false,
        CancellationToken ct = default,
        string? sessionId = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(sessionCacheDir))
        {
            throw new ToolExecutionException(
                ToolErrorCode.SCHEMA_VALIDATION,
                retryable: true,
                summary: "sessionCacheDir is required for browser_screenshot.");
        }

        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureSessionScopeLocked(sessionId);
            var preUrl = await _bridge.GetCurrentUrlAsync(ct).ConfigureAwait(false) ?? string.Empty;
            await EnsureActivePageSafeAsync(preUrl, ct).ConfigureAwait(false);

            var pngBytes = await _bridge.CaptureScreenshotPngAsync(fullPage, ct).ConfigureAwait(false);
            if (pngBytes is null || pngBytes.Length == 0)
            {
                throw new ToolExecutionException(
                    ToolErrorCode.TRANSIENT_IO,
                    retryable: true,
                    summary: "Browser screenshot returned empty image data.");
            }

            if (pngBytes.Length > MaxScreenshotBytes)
            {
                throw new ToolExecutionException(
                    ToolErrorCode.TRANSIENT_IO,
                    retryable: false,
                    summary: $"Browser screenshot size ({pngBytes.Length} bytes) exceeds maximum limit ({MaxScreenshotBytes} bytes).");
            }

            Directory.CreateDirectory(sessionCacheDir);
            EnforceScreenshotDirectoryQuota(sessionCacheDir, pngBytes.Length);

            var fileName = $"browser-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}.png";
            var filePath = Path.Combine(sessionCacheDir, fileName);
            if (File.Exists(filePath))
            {
                filePath = Path.Combine(sessionCacheDir, $"browser-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}"[..32] + ".png");
            }

            await File.WriteAllBytesAsync(filePath, pngBytes, ct).ConfigureAwait(false);
            var currentUrl = await _bridge.GetCurrentUrlAsync(ct).ConfigureAwait(false) ?? string.Empty;
            var (width, height) = TryReadPngDimensions(pngBytes);

            return new BrowserScreenshotResult(filePath, currentUrl, pngBytes.Length, width, height);
        }
        finally
        {
            _opLock.Release();
        }
    }

    private void EnsureSessionScopeLocked(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        var trimmed = sessionId.Trim();
        lock (_refLock)
        {
            if (!string.Equals(_activeSessionId, trimmed, StringComparison.Ordinal))
            {
                _activeSessionId = trimmed;
                _refToBackendNodeId.Clear();
            }
        }
    }

    private static void EnforceScreenshotDirectoryQuota(string dir, int incomingBytes)
    {
        try
        {
            var files = new DirectoryInfo(dir)
                .GetFiles("browser-*.png")
                .OrderBy(f => f.CreationTimeUtc)
                .ThenBy(f => f.Name, StringComparer.Ordinal)
                .ToList();

            var totalBytes = files.Sum(f => f.Length) + incomingBytes;
            while (files.Count >= MaxScreenshotsPerDir || totalBytes > MaxScreenshotDirBytes)
            {
                if (files.Count == 0)
                {
                    break;
                }

                var oldest = files[0];
                files.RemoveAt(0);
                totalBytes -= oldest.Length;
                try
                {
                    oldest.Delete();
                }
                catch
                {
                    // Best-effort cleanup of old cached screenshots.
                }
            }
        }
        catch
        {
            // Ignore directory enumeration failures before writing.
        }
    }

    private async Task ValidatePostNavigationUrlAsync(string? rawCurrentUrl, string effectiveUrl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawCurrentUrl) && string.IsNullOrWhiteSpace(effectiveUrl))
        {
            // Empty URL must NOT clear _lastPageBlocked.
            return;
        }

        var urlToValidate = !string.IsNullOrWhiteSpace(rawCurrentUrl) ? rawCurrentUrl : effectiveUrl;
        if (string.IsNullOrWhiteSpace(urlToValidate))
        {
            return;
        }

        try
        {
            await ValidateBrowserUrlAsync(urlToValidate, ct).ConfigureAwait(false);
            lock (_refLock)
            {
                _lastPageBlocked = false;
            }
        }
        catch
        {
            lock (_refLock)
            {
                _lastPageBlocked = true;
                _refToBackendNodeId.Clear();
            }
            throw;
        }
    }

    private async Task EnsureActivePageSafeAsync(string? currentUrl, CancellationToken ct)
    {
        bool blocked;
        lock (_refLock)
        {
            blocked = _lastPageBlocked;
        }

        if (blocked)
        {
            throw new ToolExecutionException(
                ToolErrorCode.PERMISSION_DENIED,
                retryable: false,
                summary: "SSRF blocked: active browser page previously navigated or redirected to a restricted destination.",
                nextAction: "Call browser_navigate with an allowed public http/https URL before inspecting or acting on the page.");
        }

        if (!string.IsNullOrWhiteSpace(currentUrl))
        {
            try
            {
                await ValidateBrowserUrlAsync(currentUrl, ct).ConfigureAwait(false);
            }
            catch
            {
                lock (_refLock)
                {
                    _lastPageBlocked = true;
                    _refToBackendNodeId.Clear();
                }
                throw;
            }
        }
    }

    public async Task<BrowserHandoffResult> HandoffAsync(
        string sessionId,
        string turnId,
        string reason,
        string instructions,
        bool nonInteractive,
        CancellationToken ct = default,
        string? permissionMode = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var normalizedMode = PermissionModes.Normalize(permissionMode);
        if (nonInteractive || normalizedMode == PermissionModes.DontAsk)
        {
            throw new ToolExecutionException(
                ToolErrorCode.PERMISSION_DENIED,
                retryable: false,
                summary: "browser_handoff is blocked in non-interactive or dont_ask mode.",
                diagnostics: $"Reason: {reason}; permissionMode={normalizedMode}",
                nextAction: "Do not attempt to bypass login/CAPTCHA/payment gates. Report the block to the user.");
        }

        if (string.IsNullOrWhiteSpace(reason) || string.IsNullOrWhiteSpace(instructions))
        {
            throw new ToolExecutionException(
                ToolErrorCode.SCHEMA_VALIDATION,
                retryable: true,
                summary: "Both 'reason' and 'instructions' are required for browser_handoff.");
        }

        var eventHandler = EventEmitted;
        if (eventHandler is null)
        {
            throw new ToolExecutionException(
                ToolErrorCode.SCHEMA_VALIDATION,
                retryable: false,
                summary: "No UI event listener is attached for browser_handoff.");
        }

        string? currentUrl;
        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureSessionScopeLocked(sessionId);
            currentUrl = await _bridge.GetCurrentUrlAsync(ct).ConfigureAwait(false);
            await EnsureActivePageSafeAsync(currentUrl, ct).ConfigureAwait(false);
            lock (_refLock)
            {
                _refToBackendNodeId.Clear();
            }

            await _bridge.FocusBrowserPaneAsync(reason.Trim(), instructions.Trim(), ct).ConfigureAwait(false);
        }
        finally
        {
            _opLock.Release();
        }

        var requestId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<BrowserHandoffResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_handoffSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var node = _handoffFifoOrder.AddLast(requestId);
            _pendingHandoffs[requestId] = new PendingHandoffEntry(requestId, sessionId ?? string.Empty, tcs, node);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        timeoutCts.CancelAfter(_handoffTimeout);
        using var reg = timeoutCts.Token.Register(() =>
        {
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
                    summary: "browser_handoff timed out waiting for user completion."));
            }
        });

        BrowserHandoffResult result;
        try
        {
            eventHandler.Invoke(RpcEvent.Create(
                "browser.handoffRequested",
                new BrowserHandoffRequestEvent(
                    requestId,
                    sessionId ?? string.Empty,
                    turnId,
                    reason.Trim(),
                    instructions.Trim(),
                    currentUrl)));

            result = await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            RemovePendingHandoff(requestId);
        }

        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_refLock)
            {
                _refToBackendNodeId.Clear();
            }

            var afterUrl = await _bridge.GetCurrentUrlAsync(ct).ConfigureAwait(false);
            await ValidatePostNavigationUrlAsync(afterUrl, afterUrl ?? string.Empty, ct).ConfigureAwait(false);
            return result with { CurrentUrl = afterUrl ?? result.CurrentUrl };
        }
        finally
        {
            _opLock.Release();
        }
    }

    public bool CompleteHandoff(BrowserHandoffCompleteRequest request, string? expectedSessionId = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        return CompleteHandoff(request.RequestId, request.Completed, request.UserNote, expectedSessionId);
    }

    public bool CompleteHandoff(string requestId, bool completed, string? userNote = null, string? expectedSessionId = null)
    {
        if (string.IsNullOrWhiteSpace(requestId))
        {
            return false;
        }

        PendingHandoffEntry? entry;
        lock (_handoffSync)
        {
            if (_disposed || !_pendingHandoffs.TryGetValue(requestId, out entry))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(expectedSessionId) &&
                !string.Equals(entry.SessionId, expectedSessionId.Trim(), StringComparison.Ordinal))
            {
                return false;
            }

            _pendingHandoffs.Remove(requestId);
            _handoffFifoOrder.Remove(entry.FifoNode);
        }

        return entry.Tcs.TrySetResult(new BrowserHandoffResult(requestId, completed, userNote));
    }

    public IReadOnlyList<string> GetPendingHandoffRequestIds()
    {
        lock (_handoffSync)
        {
            return _handoffFifoOrder.ToArray();
        }
    }

    private void RemovePendingHandoff(string requestId)
    {
        lock (_handoffSync)
        {
            if (_pendingHandoffs.Remove(requestId, out var removed))
            {
                _handoffFifoOrder.Remove(removed.FifoNode);
            }
        }
    }

    private int ResolveBackendNodeId(string refId)
    {
        lock (_refLock)
        {
            if (_refToBackendNodeId.TryGetValue(refId, out var backendNodeId) && backendNodeId > 0)
            {
                return backendNodeId;
            }
        }

        throw new ToolExecutionException(
            ToolErrorCode.TARGET_NOT_FOUND,
            retryable: true,
            summary: $"Unknown or stale element ref '{refId}'.",
            nextAction: "Call browser_snapshot to refresh element refs before acting.");
    }

    private async Task<Uri> ValidateBrowserUrlAsync(string rawUrl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) || !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
        {
            throw new ToolExecutionException(
                ToolErrorCode.SCHEMA_VALIDATION,
                retryable: true,
                summary: $"Invalid browser URL '{rawUrl}'.");
        }

        if (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            throw new ToolExecutionException(
                ToolErrorCode.PERMISSION_DENIED,
                retryable: false,
                summary: $"SSRF/scheme blocked: unsupported URL scheme '{uri.Scheme}'. Only http and https are allowed.");
        }

        if (_dnsResolver is null)
        {
            try
            {
                return await WebFetchTool.ValidateUrlAndCheckSsrfAsync(uri.ToString(), ct).ConfigureAwait(false);
            }
            catch (ArgumentException ex)
            {
                throw new ToolExecutionException(
                    ToolErrorCode.PERMISSION_DENIED,
                    retryable: false,
                    summary: ex.Message,
                    innerException: ex);
            }
            catch (InvalidOperationException ex)
            {
                throw new ToolExecutionException(
                    ToolErrorCode.PERMISSION_DENIED,
                    retryable: false,
                    summary: ex.Message,
                    innerException: ex);
            }
        }

        var host = uri.DnsSafeHost;
        if (WebFetchTool.IsBlockedHostname(host))
        {
            throw new ToolExecutionException(
                ToolErrorCode.PERMISSION_DENIED,
                retryable: false,
                summary: $"SSRF blocked: host '{host}' is not allowed.");
        }

        if (IPAddress.TryParse(host, out var directIp))
        {
            if (WebFetchTool.IsBlockedIpAddress(directIp))
            {
                throw new ToolExecutionException(
                    ToolErrorCode.PERMISSION_DENIED,
                    retryable: false,
                    summary: $"SSRF blocked: private/loopback IP '{directIp}' is not allowed.");
            }
            return uri;
        }

        try
        {
            var addresses = await _dnsResolver(host, ct).ConfigureAwait(false);
            if (addresses.Length == 0)
            {
                throw new ToolExecutionException(
                    ToolErrorCode.PERMISSION_DENIED,
                    retryable: false,
                    summary: $"SSRF blocked (fail-closed): DNS resolution returned no addresses for '{host}'.");
            }

            foreach (var ip in addresses)
            {
                if (WebFetchTool.IsBlockedResolvedAddressForHostname(ip))
                {
                    throw new ToolExecutionException(
                        ToolErrorCode.PERMISSION_DENIED,
                        retryable: false,
                        summary: $"SSRF blocked: host '{host}' resolved to blocked IP '{ip}'.");
                }
            }
        }
        catch (SocketException ex)
        {
            throw new ToolExecutionException(
                ToolErrorCode.PERMISSION_DENIED,
                retryable: false,
                summary: $"SSRF blocked (fail-closed): DNS resolution failed for '{host}'.",
                innerException: ex);
        }

        return uri;
    }

    internal static (string SnapshotText, IReadOnlyList<BrowserAxNode> Nodes, int TotalNodesBeforeCompression, bool Truncated)
        ParseAndCompressAxTree(string rawJson, int maxNodes)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return ("(empty accessibility tree)", [], 0, false);
        }

        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;
        JsonElement nodesArray;

        if (root.ValueKind == JsonValueKind.Array)
        {
            nodesArray = root;
        }
        else if (root.ValueKind == JsonValueKind.Object &&
                 root.TryGetProperty("nodes", out var directNodes) &&
                 directNodes.ValueKind == JsonValueKind.Array)
        {
            nodesArray = directNodes;
        }
        else if (root.ValueKind == JsonValueKind.Object &&
                 root.TryGetProperty("result", out var resultEl) &&
                 resultEl.ValueKind == JsonValueKind.Object &&
                 resultEl.TryGetProperty("nodes", out var nestedNodes) &&
                 nestedNodes.ValueKind == JsonValueKind.Array)
        {
            nodesArray = nestedNodes;
        }
        else
        {
            return ("(empty accessibility tree)", [], 0, false);
        }

        var rawNodes = new List<RawAxNode>();
        var byId = new Dictionary<string, RawAxNode>(StringComparer.Ordinal);
        foreach (var el in nodesArray.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var nodeId = GetStringProperty(el, "nodeId") ?? rawNodes.Count.ToString();
            var ignored = el.TryGetProperty("ignored", out var igEl) && igEl.ValueKind == JsonValueKind.True;
            var role = ReadAxValueString(el, "role") ?? "Unknown";
            var name = ReadAxValueString(el, "name") ?? string.Empty;
            var value = ReadAxValueString(el, "value");
            var backendDomNodeId = el.TryGetProperty("backendDOMNodeId", out var bEl) && bEl.TryGetInt32(out var bId) ? bId : 0;
            var parentId = GetStringProperty(el, "parentId");

            var childIds = new List<string>();
            if (el.TryGetProperty("childIds", out var chEl) && chEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var cid in chEl.EnumerateArray())
                {
                    if (cid.ValueKind == JsonValueKind.String)
                    {
                        var s = cid.GetString();
                        if (!string.IsNullOrWhiteSpace(s))
                        {
                            childIds.Add(s);
                        }
                    }
                }
            }

            var hidden = false;
            bool? disabled = null;
            bool? checkedState = null;
            if (el.TryGetProperty("properties", out var propsEl) && propsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var prop in propsEl.EnumerateArray())
                {
                    if (prop.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var propName = GetStringProperty(prop, "name");
                    if (string.IsNullOrWhiteSpace(propName))
                    {
                        continue;
                    }

                    if (propName.Equals("hidden", StringComparison.OrdinalIgnoreCase) ||
                        propName.Equals("invisible", StringComparison.OrdinalIgnoreCase))
                    {
                        if (ReadAxPropertyBool(prop) == true)
                        {
                            hidden = true;
                        }
                    }
                    else if (propName.Equals("disabled", StringComparison.OrdinalIgnoreCase))
                    {
                        disabled = ReadAxPropertyBool(prop);
                    }
                    else if (propName.Equals("checked", StringComparison.OrdinalIgnoreCase))
                    {
                        checkedState = ReadAxPropertyBool(prop);
                    }
                }
            }

            var rawNode = new RawAxNode(nodeId, ignored, hidden, role, name, value, backendDomNodeId, parentId, childIds, checkedState, disabled);
            rawNodes.Add(rawNode);
            byId[nodeId] = rawNode;
        }

        // Link parentId from childIds when parentId is omitted in CDP output
        var parentByChild = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var n in rawNodes)
        {
            if (!string.IsNullOrWhiteSpace(n.ParentId))
            {
                parentByChild[n.NodeId] = n.ParentId!;
            }
            foreach (var cid in n.ChildIds)
            {
                parentByChild.TryAdd(cid, n.NodeId);
            }
        }

        // Traverse in tree order if root exists, otherwise preserve input order
        var orderedNodes = OrderAxNodes(rawNodes, byId, parentByChild);
        var keptNodes = new List<BrowserAxNode>();
        var lines = new List<string>();
        var truncated = false;
        var nextIndex = 1;

        foreach (var (raw, depth) in orderedNodes)
        {
            if (raw.Ignored || raw.Hidden)
            {
                continue;
            }

            if (CollapsedNoiseRoles.Contains(raw.Role))
            {
                continue;
            }

            if (raw.Role.Equals("StaticText", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(raw.Name))
                {
                    continue;
                }

                if (parentByChild.TryGetValue(raw.NodeId, out var pid) &&
                    byId.TryGetValue(pid, out var parentNode) &&
                    !CollapsedNoiseRoles.Contains(parentNode.Role) &&
                    string.Equals(parentNode.Name.Trim(), raw.Name.Trim(), StringComparison.Ordinal))
                {
                    continue;
                }
            }

            var hasName = !string.IsNullOrWhiteSpace(raw.Name);
            var hasValue = !string.IsNullOrWhiteSpace(raw.Value);
            var isInteractive = InteractiveRoles.Contains(raw.Role);

            if (!hasName && !hasValue && (!isInteractive || StructuralContainerRoles.Contains(raw.Role)))
            {
                continue;
            }

            if (raw.BackendDomNodeId <= 0)
            {
                continue;
            }

            if (keptNodes.Count >= maxNodes)
            {
                truncated = true;
                break;
            }

            var refId = $"e{nextIndex++}";
            var cleanName = TruncateText(CollapseWhitespace(raw.Name), MaxAxNodeNameLength);
            var cleanValue = raw.Value is null ? null : TruncateText(CollapseWhitespace(raw.Value), MaxAxNodeValueLength);
            var axNode = new BrowserAxNode(
                refId,
                raw.Role,
                cleanName,
                raw.BackendDomNodeId,
                cleanValue,
                raw.Checked,
                raw.Disabled,
                depth);
            keptNodes.Add(axNode);

            var line = new StringBuilder();
            line.Append('[').Append(refId).Append("] ").Append(raw.Role);
            if (!string.IsNullOrEmpty(cleanName) || isInteractive)
            {
                line.Append(" \"").Append(cleanName.Replace("\"", "\\\"", StringComparison.Ordinal)).Append('"');
            }
            if (!string.IsNullOrEmpty(cleanValue) && !string.Equals(cleanValue, cleanName, StringComparison.Ordinal))
            {
                line.Append(" value=\"").Append(cleanValue.Replace("\"", "\\\"", StringComparison.Ordinal)).Append('"');
            }
            if (raw.Checked.HasValue)
            {
                line.Append(" checked=").Append(raw.Checked.Value ? "true" : "false");
            }
            if (raw.Disabled == true)
            {
                line.Append(" [disabled]");
            }
            lines.Add(line.ToString());
        }

        var snapshotText = lines.Count == 0
            ? "(no semantic interactive nodes found)"
            : string.Join('\n', lines) + (truncated ? $"\n... (truncated at {maxNodes} nodes)" : string.Empty);

        return (snapshotText, keptNodes, rawNodes.Count, truncated);
    }

    private static List<(RawAxNode Node, int Depth)> OrderAxNodes(
        List<RawAxNode> rawNodes,
        Dictionary<string, RawAxNode> byId,
        Dictionary<string, string> parentByChild)
    {
        var result = new List<(RawAxNode, int)>(Math.Min(rawNodes.Count, MaxRawAxNodes));
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<(RawAxNode Node, int Depth)>();

        void TraverseIterative(RawAxNode startNode)
        {
            stack.Push((startNode, 0));
            while (stack.Count > 0 && result.Count < MaxRawAxNodes)
            {
                var (node, depth) = stack.Pop();
                if (!visited.Add(node.NodeId))
                {
                    continue;
                }

                result.Add((node, depth));
                if (depth >= MaxAxTreeDepth)
                {
                    continue;
                }

                for (var i = node.ChildIds.Count - 1; i >= 0; i--)
                {
                    if (byId.TryGetValue(node.ChildIds[i], out var child) && !visited.Contains(child.NodeId))
                    {
                        stack.Push((child, depth + 1));
                    }
                }
            }

            stack.Clear();
        }

        foreach (var node in rawNodes)
        {
            if (result.Count >= MaxRawAxNodes)
            {
                break;
            }

            if (!parentByChild.TryGetValue(node.NodeId, out var pid) || !byId.ContainsKey(pid))
            {
                TraverseIterative(node);
            }
        }

        return result;
    }

    internal static (string Content, int RowCount) FormatExtractedContent(string mode, string raw)
    {
        var trimmed = raw.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return (string.Empty, 0);
        }

        if (mode == "table_csv")
        {
            var htmlRows = TryParseHtmlTableRows(trimmed);
            if (htmlRows is not null)
            {
                return (CapExtractedOutput(FormatRowsAsCsv(htmlRows)), htmlRows.Count);
            }

            var jsonRows = TryParseJsonTableRows(trimmed);
            if (jsonRows is not null)
            {
                return (CapExtractedOutput(FormatRowsAsCsv(jsonRows)), jsonRows.Count);
            }

            var lines = trimmed.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            return (CapExtractedOutput(string.Join('\n', lines)), lines.Length);
        }

        if (mode == "markdown")
        {
            var htmlRows = TryParseHtmlTableRows(trimmed);
            if (htmlRows is not null && !trimmed.Contains("<p", StringComparison.OrdinalIgnoreCase) && !trimmed.Contains("<h1", StringComparison.OrdinalIgnoreCase))
            {
                return (CapExtractedOutput(FormatRowsAsMarkdownTable(htmlRows)), htmlRows.Count);
            }

            if (trimmed.Contains('<') && trimmed.Contains('>'))
            {
                return (CapExtractedOutput(WebFetchTool.HtmlToMarkdown(trimmed)), 0);
            }

            return (CapExtractedOutput(trimmed), 0);
        }

        if (mode == "json")
        {
            var htmlRows = TryParseHtmlTableRows(trimmed);
            if (htmlRows is not null)
            {
                var json = JsonSerializer.Serialize(htmlRows, RpcJsonOptions.Default);
                return (CapExtractedOutput(json), htmlRows.Count);
            }

            return (CapExtractedOutput(trimmed), 0);
        }

        return (CapExtractedOutput(trimmed), 0);
    }

    private static string TruncateText(string text, int maxLength)
        => text.Length <= maxLength ? text : text[..maxLength] + "...";

    private static string CapExtractedOutput(string text)
        => text.Length <= MaxExtractedContentLength
            ? text
            : text[..MaxExtractedContentLength] + "\n... (output truncated)";

    private static List<List<string>>? TryParseHtmlTableRows(string input)
    {
        if (!input.Contains("<tr", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var rows = new List<List<string>>();
        foreach (Match rowMatch in TableRowRegex().Matches(input))
        {
            var cells = new List<string>();
            foreach (Match cellMatch in TableCellRegex().Matches(rowMatch.Groups[1].Value))
            {
                var plain = AnyHtmlTagRegex().Replace(cellMatch.Groups[1].Value, string.Empty);
                plain = CollapseWhitespace(WebUtility.HtmlDecode(plain));
                cells.Add(plain);
            }

            if (cells.Count > 0)
            {
                rows.Add(cells);
            }
        }

        return rows.Count > 0 ? rows : null;
    }

    private static List<List<string>>? TryParseJsonTableRows(string input)
    {
        if (!input.StartsWith('[') && !input.StartsWith('{'))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(input);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                var rows = new List<List<string>>();
                var items = root.EnumerateArray().ToList();
                if (items.Count == 0)
                {
                    return [];
                }

                if (items[0].ValueKind == JsonValueKind.Array)
                {
                    foreach (var rowEl in items)
                    {
                        if (rowEl.ValueKind != JsonValueKind.Array) continue;
                        rows.Add(rowEl.EnumerateArray().Select(FormatJsonCell).ToList());
                    }
                    return rows;
                }

                if (items[0].ValueKind == JsonValueKind.Object)
                {
                    var headers = items[0].EnumerateObject().Select(p => p.Name).ToList();
                    rows.Add(headers);
                    foreach (var objEl in items)
                    {
                        if (objEl.ValueKind != JsonValueKind.Object) continue;
                        var row = new List<string>(headers.Count);
                        foreach (var h in headers)
                        {
                            row.Add(objEl.TryGetProperty(h, out var val) ? FormatJsonCell(val) : string.Empty);
                        }
                        rows.Add(row);
                    }
                    return rows;
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    private static string FormatJsonCell(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString() ?? string.Empty,
        JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
        _ => el.GetRawText()
    };

    private static string FormatRowsAsCsv(List<List<string>> rows)
    {
        var sb = new StringBuilder();
        foreach (var row in rows)
        {
            for (var i = 0; i < row.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(EscapeCsvCell(row[i]));
            }
            sb.AppendLine();
        }

        return sb.ToString().TrimEnd('\r', '\n');
    }

    private static string EscapeCsvCell(string cell)
    {
        if (cell.IndexOfAny([',', '"', '\r', '\n']) >= 0)
        {
            return $"\"{cell.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
        }
        return cell;
    }

    private static string FormatRowsAsMarkdownTable(List<List<string>> rows)
    {
        if (rows.Count == 0)
        {
            return string.Empty;
        }

        var colCount = rows.Max(r => r.Count);
        var sb = new StringBuilder();

        void AppendRow(List<string> row)
        {
            sb.Append('|');
            for (var c = 0; c < colCount; c++)
            {
                var cell = c < row.Count ? row[c].Replace("|", "\\|", StringComparison.Ordinal) : string.Empty;
                sb.Append(' ').Append(cell).Append(" |");
            }
            sb.AppendLine();
        }

        AppendRow(rows[0]);
        sb.Append('|');
        for (var c = 0; c < colCount; c++)
        {
            sb.Append(" --- |");
        }
        sb.AppendLine();

        for (var r = 1; r < rows.Count; r++)
        {
            AppendRow(rows[r]);
        }

        return sb.ToString().TrimEnd('\r', '\n');
    }

    private static (int? Width, int? Height) TryReadPngDimensions(byte[] bytes)
    {
        // PNG signature (8 bytes) + IHDR length/type (8 bytes) + width (4) + height (4) = 24 bytes
        if (bytes.Length >= 24 &&
            bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
            bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
        {
            var width = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4));
            var height = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4));
            if (width > 0 && height > 0)
            {
                return (width, height);
            }
        }

        return (null, null);
    }

    private static string? GetStringProperty(JsonElement obj, string name)
    {
        if (obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String)
        {
            return el.GetString();
        }
        return null;
    }

    private static string? ReadAxValueString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el))
        {
            return null;
        }

        if (el.ValueKind == JsonValueKind.String)
        {
            return el.GetString();
        }

        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("value", out var inner))
        {
            return inner.ValueKind switch
            {
                JsonValueKind.String => inner.GetString(),
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => inner.GetRawText(),
                _ => null
            };
        }

        return null;
    }

    private static bool? ReadAxPropertyBool(JsonElement prop)
    {
        if (!prop.TryGetProperty("value", out var valWrapper))
        {
            return null;
        }

        var target = valWrapper.ValueKind == JsonValueKind.Object && valWrapper.TryGetProperty("value", out var inner)
            ? inner
            : valWrapper;

        return target.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(target.GetString(), out var b) => b,
            _ => null
        };
    }

    private static string CollapseWhitespace(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }
        return MultiWhitespaceRegex().Replace(text.Trim(), " ");
    }

    private sealed record RawAxNode(
        string NodeId,
        bool Ignored,
        bool Hidden,
        string Role,
        string Name,
        string? Value,
        int BackendDomNodeId,
        string? ParentId,
        List<string> ChildIds,
        bool? Checked,
        bool? Disabled);

    [GeneratedRegex(@"<tr[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase | RegexOptions.Compiled, matchTimeoutMilliseconds: 1000)]
    private static partial Regex TableRowRegex();

    [GeneratedRegex(@"<t[hd][^>]*>([\s\S]*?)</t[hd]>", RegexOptions.IgnoreCase | RegexOptions.Compiled, matchTimeoutMilliseconds: 1000)]
    private static partial Regex TableCellRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.Compiled, matchTimeoutMilliseconds: 1000)]
    private static partial Regex AnyHtmlTagRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled, matchTimeoutMilliseconds: 1000)]
    private static partial Regex MultiWhitespaceRegex();

    public void Dispose()
    {
        List<PendingHandoffEntry> remaining;
        lock (_handoffSync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            remaining = _pendingHandoffs.Values.ToList();
            _pendingHandoffs.Clear();
            _handoffFifoOrder.Clear();
        }

        try
        {
            _disposeCts.Cancel();
        }
        catch
        {
            // Ignore dispose cancellation errors.
        }

        foreach (var entry in remaining)
        {
            entry.Tcs.TrySetCanceled();
        }

        _disposeCts.Dispose();
        _opLock.Dispose();
    }
}
