using System.Security.Cryptography;
using System.Text;

namespace WorkFunny.Engine.Cloud;

/// <summary>
/// Signs outgoing WorkFunny Desktop model-gateway HTTP requests with a dynamic HMAC-SHA256
/// signature, Unix timestamp, and per-request nonce so raw packet-captured URL + Bearer token
/// cannot be trivially replayed in external scripts or third-party clients.
/// </summary>
public static class GatewayClientSigner
{
    public const string HeaderClientVersion = "X-WF-Client-Version";
    public const string HeaderTimestamp = "X-WF-Ts";
    public const string HeaderNonce = "X-WF-Nonce";
    public const string HeaderSignature = "X-WF-Sig";

    internal const string DefaultSigningSecret = "wf-gw-sig-v1-8f3c9a2e7b41d06e5c1f9a83b2d4e701";

    private static readonly string ClientVersion = ResolveClientVersion();

    public static void SignRequest(
        HttpRequestMessage request,
        string rawBearerToken,
        string? secretOverride = null,
        DateTimeOffset? utcNow = null,
        string? nonceOverride = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.RequestUri is null)
        {
            return;
        }

        var path = request.RequestUri.IsAbsoluteUri
            ? request.RequestUri.AbsolutePath
            : ExtractPath(request.RequestUri.OriginalString);

        var method = request.Method.Method.Trim().ToUpperInvariant();
        var ts = (utcNow ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds().ToString();
        var nonce = string.IsNullOrWhiteSpace(nonceOverride)
            ? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))
            : nonceOverride.Trim();
        var secret = string.IsNullOrWhiteSpace(secretOverride) ? DefaultSigningSecret : secretOverride.Trim();
        var sig = ComputeSignature(secret, method, path, ts, nonce, rawBearerToken);

        request.Headers.Remove(HeaderClientVersion);
        request.Headers.Remove(HeaderTimestamp);
        request.Headers.Remove(HeaderNonce);
        request.Headers.Remove(HeaderSignature);

        request.Headers.TryAddWithoutValidation(HeaderClientVersion, ClientVersion);
        request.Headers.TryAddWithoutValidation(HeaderTimestamp, ts);
        request.Headers.TryAddWithoutValidation(HeaderNonce, nonce);
        request.Headers.TryAddWithoutValidation(HeaderSignature, sig);
    }

    public static string ComputeSignature(
        string secret,
        string httpMethod,
        string requestPath,
        string timestampSeconds,
        string nonce,
        string rawBearerToken)
    {
        var tokenHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rawBearerToken ?? string.Empty)));
        var canonical = $"{httpMethod.Trim().ToUpperInvariant()}\n{requestPath.Trim()}\n{timestampSeconds.Trim()}\n{nonce.Trim()}\n{tokenHash}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var mac = hmac.ComputeHash(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexStringLower(mac);
    }

    private static string ExtractPath(string rawUri)
    {
        var qIdx = rawUri.IndexOf('?');
        return qIdx >= 0 ? rawUri[..qIdx] : rawUri;
    }

    private static string ResolveClientVersion()
    {
        var ver = typeof(GatewayClientSigner).Assembly.GetName().Version;
        return ver is not null ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : "3.2.12";
    }
}
