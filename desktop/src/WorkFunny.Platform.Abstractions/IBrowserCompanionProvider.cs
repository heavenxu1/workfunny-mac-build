namespace WorkFunny.Platform.Abstractions;

/// <summary>
/// Cross-platform companion browser automation bridge abstraction
/// (WebView2 on Windows, WKWebView on macOS, WebKitGTK on Linux).
/// </summary>
public interface IBrowserCompanionProvider
{
    bool IsAvailable { get; }

    string ProviderName { get; }

    Task NavigateAsync(string url, string? waitUntil = null, CancellationToken ct = default);

    Task<string> GetCurrentUrlAsync(CancellationToken ct = default);

    Task<string> GetPageTitleAsync(CancellationToken ct = default);

    Task<string> GetRawAccessibilityTreeJsonAsync(CancellationToken ct = default);

    Task ActByBackendNodeIdAsync(int backendDomNodeId, string action, string? value = null, CancellationToken ct = default);

    Task<string> ExtractContentAsync(string mode, string? selector = null, CancellationToken ct = default);

    Task<byte[]> CaptureScreenshotPngAsync(bool fullPage = false, CancellationToken ct = default);

    Task FocusBrowserPaneAsync(string reason, string instructions, CancellationToken ct = default);
}
