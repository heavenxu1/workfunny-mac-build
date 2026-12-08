using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace WorkFunny.Engine.Cloud;

/// <summary>
/// Provides 3 decoupled HttpClient channels so short control calls, long-lived SSE streams,
/// and large asset downloads never starve or time out each other.
/// Security hardening (P2-1):
/// - Disables AllowAutoRedirect on credential-bearing channels (ControlApi / SseStream) so 3xx responses can never leak Bearer tokens.
/// - Keeps AllowAutoRedirect enabled on AssetDownloadHttpClient (unauthenticated public downloads such as voice models/installers over CDN 302 mirrors).
/// - Supports optional official-domain SPKI SHA-256 certificate pinning (configured via release pins).
/// </summary>
public sealed class HttpClientChannels : IDisposable
{
    public const string OfficialApiHost = "work.funny.gs.cn";

    private bool _disposed;

    public HttpClientChannels(
        TimeSpan? assetDownloadTimeout = null,
        IReadOnlyCollection<string>? officialDomainSpkiPinsSha256 = null)
    {
        var pins = officialDomainSpkiPinsSha256 is { Count: > 0 }
            ? new HashSet<string>(officialDomainSpkiPinsSha256.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()), StringComparer.OrdinalIgnoreCase)
            : null;

        ControlApiHttpClient = new HttpClient(CreateHardenedHandler(isSse: false, pins, allowAutoRedirect: false), disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };

        SseStreamHttpClient = new HttpClient(CreateHardenedHandler(isSse: true, pins, allowAutoRedirect: false), disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        AssetDownloadHttpClient = new HttpClient(CreateHardenedHandler(isSse: false, pins, allowAutoRedirect: true), disposeHandler: true)
        {
            Timeout = assetDownloadTimeout ?? TimeSpan.FromMinutes(10)
        };
    }

    public HttpClient ControlApiHttpClient { get; }
    public HttpClient SseStreamHttpClient { get; }
    public HttpClient AssetDownloadHttpClient { get; }

    public static SocketsHttpHandler CreateHardenedHandler(
        bool isSse = false,
        IReadOnlySet<string>? officialDomainSpkiPinsSha256 = null,
        bool allowAutoRedirect = false)
    {
        var handler = new SocketsHttpHandler
        {
            // P2-1: Disable auto-redirect on authenticated API/SSE channels so Bearer tokens never leak across 3xx redirects;
            // public unauthenticated asset downloads opt into redirects for CDN/mirror downloads.
            AllowAutoRedirect = allowAutoRedirect,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            ConnectTimeout = TimeSpan.FromSeconds(15),
            // Disable automatic gzip/deflate on SSE channels so Accept-Encoding: gzip never triggers
            // reverse-proxy gzip buffering (e.g. Nginx gzip_buffers holding small SSE chunks until 16KB/EOF).
            AutomaticDecompression = isSse
                ? DecompressionMethods.None
                : (DecompressionMethods.GZip | DecompressionMethods.Deflate)
        };

        if (isSse)
        {
            handler.KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always;
            handler.KeepAlivePingDelay = TimeSpan.FromSeconds(20);
            handler.KeepAlivePingTimeout = TimeSpan.FromSeconds(10);
        }

        if (officialDomainSpkiPinsSha256 is { Count: > 0 })
        {
            handler.SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (sender, cert, chain, sslPolicyErrors) =>
                    ValidateCertificateWithOptionalPinning(sender, cert, chain, sslPolicyErrors, officialDomainSpkiPinsSha256)
            };
        }

        return handler;
    }

    internal static bool ValidateCertificateWithOptionalPinning(
        object? sender,
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors sslPolicyErrors,
        IReadOnlySet<string> pinnedSpkiSha256)
    {
        if (sslPolicyErrors != SslPolicyErrors.None || certificate is null)
        {
            return false;
        }

        var targetHost = (sender as SslStream)?.TargetHostName;
        if (string.IsNullOrWhiteSpace(targetHost) ||
            !string.Equals(targetHost, OfficialApiHost, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (chain is not null)
        {
            foreach (var element in chain.ChainElements)
            {
                var spkiHash = ComputeSpkiSha256Base64(element.Certificate);
                if (pinnedSpkiSha256.Contains(spkiHash))
                {
                    return true;
                }
            }
        }

        using var leaf = new X509Certificate2(certificate);
        return pinnedSpkiSha256.Contains(ComputeSpkiSha256Base64(leaf));
    }

    public static string ComputeSpkiSha256Base64(X509Certificate2 cert)
    {
        var spkiBytes = cert.PublicKey.ExportSubjectPublicKeyInfo();
        return Convert.ToBase64String(SHA256.HashData(spkiBytes));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ControlApiHttpClient.Dispose();
        SseStreamHttpClient.Dispose();
        AssetDownloadHttpClient.Dispose();
    }
}
