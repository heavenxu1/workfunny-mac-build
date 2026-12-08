using WorkFunny.Engine.Tools;
using WorkFunny.Platform.Abstractions;

namespace WorkFunny.Engine.Platform;

/// <summary>
/// Adapts <see cref="IBrowserBridge"/> to <see cref="IBrowserCompanionProvider"/>,
/// returning <c>IsAvailable = false</c> cleanly when no companion WebView is attached.
/// </summary>
public sealed class EngineBrowserCompanionAdapter : IBrowserCompanionProvider
{
    private readonly IBrowserBridge? _bridge;

    public EngineBrowserCompanionAdapter(IBrowserBridge? bridge = null, string? providerName = null)
    {
        _bridge = bridge;
        ProviderName = !string.IsNullOrWhiteSpace(providerName)
            ? providerName
            : bridge is not null
                ? (OperatingSystem.IsWindows() ? "WebView2" : "NativeWebView")
                : "Unavailable";
    }

    public bool IsAvailable => _bridge is not null;

    public string ProviderName { get; }

    public Task NavigateAsync(string url, string? waitUntil = null, CancellationToken ct = default)
        => RequireBridge().NavigateAsync(url, waitUntil, ct);

    public Task<string> GetCurrentUrlAsync(CancellationToken ct = default)
        => RequireBridge().GetCurrentUrlAsync(ct);

    public Task<string> GetPageTitleAsync(CancellationToken ct = default)
        => RequireBridge().GetPageTitleAsync(ct);

    public Task<string> GetRawAccessibilityTreeJsonAsync(CancellationToken ct = default)
        => RequireBridge().GetRawAccessibilityTreeJsonAsync(ct);

    public Task ActByBackendNodeIdAsync(int backendDomNodeId, string action, string? value = null, CancellationToken ct = default)
        => RequireBridge().ActByBackendNodeIdAsync(backendDomNodeId, action, value, ct);

    public Task<string> ExtractContentAsync(string mode, string? selector = null, CancellationToken ct = default)
        => RequireBridge().ExtractContentAsync(mode, selector, ct);

    public Task<byte[]> CaptureScreenshotPngAsync(bool fullPage = false, CancellationToken ct = default)
        => RequireBridge().CaptureScreenshotPngAsync(fullPage, ct);

    public Task FocusBrowserPaneAsync(string reason, string instructions, CancellationToken ct = default)
        => RequireBridge().FocusBrowserPaneAsync(reason, instructions, ct);

    private IBrowserBridge RequireBridge()
        => _bridge ?? throw new InvalidOperationException("Browser companion provider is not attached.");
}

/// <summary>
/// Adapts <see cref="FileGrantTokenService"/> to <see cref="IHostFileGrantService"/>.
/// </summary>
public sealed class EngineHostFileGrantService : IHostFileGrantService
{
    private readonly FileGrantTokenService _inner;

    public EngineHostFileGrantService(FileGrantTokenService? inner = null)
    {
        _inner = inner ?? new FileGrantTokenService();
    }

    public int ActiveTokenCount => _inner.ActiveTokenCount;

    public HostFileGrantToken IssueToken(
        string rawPath,
        HostFileGrantAccess access,
        string boundConnectionId,
        TimeSpan? ttl = null)
    {
        var accessString = access == HostFileGrantAccess.WriteOnce
            ? FileGrantTokenService.AccessWriteOnce
            : FileGrantTokenService.AccessReadOnly;

        var dto = _inner.IssueToken(rawPath, accessString, boundConnectionId, ttl);
        return new HostFileGrantToken(
            dto.Token,
            dto.CanonicalPath,
            access,
            dto.BoundConnectionId,
            dto.ExpiresAt);
    }

    public string ValidateAndResolveAccess(
        string? rawPath,
        string? workspaceRoot,
        string? grantToken,
        string connectionId,
        HostFileGrantAccess requiredAccess)
    {
        _inner.ValidateAndResolveAccess(
            rawPath,
            workspaceRoot,
            grantToken,
            connectionId,
            isWrite: requiredAccess == HostFileGrantAccess.WriteOnce,
            out var canonicalPath);
        return canonicalPath;
    }

    public bool RevokeToken(string grantToken) => _inner.RevokeToken(grantToken);
}

/// <summary>
/// Safe headless/non-native fallback <see cref="IAudioCaptureProvider"/> when no OS microphone backend is attached.
/// </summary>
public sealed class NullAudioCaptureProvider : IAudioCaptureProvider
{
    private readonly AudioCaptureFormat _format = new();

    public bool IsSupported => false;
    public AudioCaptureState State { get; private set; } = AudioCaptureState.Idle;
    public AudioCaptureFormat Format => _format;

    public event Action<ReadOnlyMemory<byte>>? AudioDataAvailable
    {
        add { }
        remove { }
    }
    public event Action<Exception?>? CaptureStopped;

    public void Start(AudioCaptureFormat? format = null)
    {
        State = AudioCaptureState.Faulted;
        var ex = new InvalidOperationException("No OS audio capture backend is configured.");
        CaptureStopped?.Invoke(ex);
        throw ex;
    }

    public void Stop()
    {
        State = AudioCaptureState.Stopped;
        CaptureStopped?.Invoke(null);
    }

    public void Dispose()
    {
        CaptureStopped = null;
    }
}
