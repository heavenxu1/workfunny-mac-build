using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace WorkFunny.Host.Services;

public sealed record PkceAuthRequest(
    Uri AuthorizationUri,
    string State,
    string CodeChallenge,
    string CodeChallengeMethod,
    string RedirectUri,
    DateTimeOffset ExpiresAtUtc);

public enum DeepLinkOutcomeKind
{
    OAuthCallbackAccepted = 0,
    Rejected = 1,
}

public sealed record DeepLinkHandleResult(
    bool IsAccepted,
    DeepLinkOutcomeKind Kind,
    string Reason,
    string? AuthorizationCode = null,
    string? CodeVerifier = null,
    string? State = null,
    string? ErrorCode = null);

/// <summary>
/// Coordinates RFC 8252 / RFC 7636 PKCE OAuth flows over the workfunny:// custom URI scheme.
/// Unsolicited or invalid deep links are strictly rejected with zero side effects.
/// </summary>
public sealed class PkceAuthCoordinator
{
    public const string CustomScheme = "workfunny";
    public const string DefaultRedirectUri = "workfunny://auth/callback";
    public const string CodeChallengeMethodS256 = "S256";
    public static readonly TimeSpan DefaultFlowLifetime = TimeSpan.FromMinutes(10);

    private sealed record PendingAuthFlow(
        string State,
        string CodeVerifier,
        string RedirectUri,
        DateTimeOffset ExpiresAtUtc);

    private readonly ConcurrentDictionary<string, PendingAuthFlow> _pendingFlows = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _flowLifetime;

    public PkceAuthCoordinator(TimeProvider? timeProvider = null, TimeSpan? flowLifetime = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _flowLifetime = flowLifetime is { } lt && lt > TimeSpan.Zero ? lt : DefaultFlowLifetime;
    }

    public int PendingFlowCount => _pendingFlows.Count;

    /// <summary>
    /// Generates a cryptographic RFC 7636 code_verifier (43-128 unreserved characters).
    /// </summary>
    public static string GenerateCodeVerifier(int byteLength = 48)
    {
        if (byteLength is < 32 or > 96)
        {
            throw new ArgumentOutOfRangeException(nameof(byteLength), "Byte length must be between 32 and 96 to yield 43-128 base64url characters.");
        }

        var bytes = RandomNumberGenerator.GetBytes(byteLength);
        return Base64UrlEncode(bytes);
    }

    /// <summary>
    /// Computes the RFC 7636 S256 code_challenge = BASE64URL(SHA256(ASCII(code_verifier))).
    /// </summary>
    public static string ComputeS256Challenge(string codeVerifier)
    {
        if (string.IsNullOrEmpty(codeVerifier) || codeVerifier.Length is < 43 or > 128)
        {
            throw new ArgumentException("code_verifier must be between 43 and 128 characters.", nameof(codeVerifier));
        }

        var asciiBytes = Encoding.ASCII.GetBytes(codeVerifier);
        var hash = SHA256.HashData(asciiBytes);
        return Base64UrlEncode(hash);
    }

    /// <summary>
    /// Starts a new PKCE OAuth authorization flow and registers its pending state.
    /// </summary>
    public PkceAuthRequest BeginAuthFlow(
        Uri authorizationEndpoint,
        string clientId,
        string redirectUri = DefaultRedirectUri,
        IEnumerable<string>? scopes = null)
    {
        ArgumentNullException.ThrowIfNull(authorizationEndpoint);
        if (!authorizationEndpoint.IsAbsoluteUri ||
            (!string.Equals(authorizationEndpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
             !authorizationEndpoint.IsLoopback))
        {
            throw new ArgumentException("Authorization endpoint must be an absolute HTTPS URI (or loopback for local dev).", nameof(authorizationEndpoint));
        }

        if (string.IsNullOrWhiteSpace(clientId))
        {
            throw new ArgumentException("Client ID is required.", nameof(clientId));
        }

        if (!Uri.TryCreate(redirectUri, UriKind.Absolute, out var parsedRedirect) ||
            !string.Equals(parsedRedirect.Scheme, CustomScheme, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Redirect URI must use the {CustomScheme}:// scheme.", nameof(redirectUri));
        }

        PruneExpiredFlows();

        var codeVerifier = GenerateCodeVerifier();
        var codeChallenge = ComputeS256Challenge(codeVerifier);
        var state = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var expiresAt = _timeProvider.GetUtcNow().Add(_flowLifetime);

        var pending = new PendingAuthFlow(state, codeVerifier, redirectUri, expiresAt);
        _pendingFlows[state] = pending;

        var queryPairs = new List<string>
        {
            $"response_type=code",
            $"client_id={Uri.EscapeDataString(clientId)}",
            $"redirect_uri={Uri.EscapeDataString(redirectUri)}",
            $"state={Uri.EscapeDataString(state)}",
            $"code_challenge={Uri.EscapeDataString(codeChallenge)}",
            $"code_challenge_method={CodeChallengeMethodS256}",
        };

        var scopeList = scopes?.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
        if (scopeList is { Length: > 0 })
        {
            queryPairs.Add($"scope={Uri.EscapeDataString(string.Join(' ', scopeList))}");
        }

        var builder = new UriBuilder(authorizationEndpoint);
        var existingQuery = builder.Query.TrimStart('?');
        var combinedQuery = string.IsNullOrEmpty(existingQuery)
            ? string.Join('&', queryPairs)
            : $"{existingQuery}&{string.Join('&', queryPairs)}";
        builder.Query = combinedQuery;

        return new PkceAuthRequest(
            builder.Uri,
            state,
            codeChallenge,
            CodeChallengeMethodS256,
            redirectUri,
            expiresAt);
    }

    /// <summary>
    /// Validates and consumes a workfunny:// OAuth callback URI against an active pending flow.
    /// Rejects non-workfunny schemes, unsolicited callbacks, missing/mismatched state, and missing code
    /// without triggering any side effects.
    /// </summary>
    public DeepLinkHandleResult HandleDeepLink(string? rawUri)
    {
        if (string.IsNullOrWhiteSpace(rawUri) ||
            !Uri.TryCreate(rawUri.Trim(), UriKind.Absolute, out var uri))
        {
            return new DeepLinkHandleResult(false, DeepLinkOutcomeKind.Rejected, "Malformed deep-link URI.");
        }

        if (!string.Equals(uri.Scheme, CustomScheme, StringComparison.OrdinalIgnoreCase))
        {
            return new DeepLinkHandleResult(false, DeepLinkOutcomeKind.Rejected, $"Unsupported URI scheme '{uri.Scheme}'. Only '{CustomScheme}://' is accepted.");
        }

        if (!IsAllowedOAuthCallbackEndpoint(uri))
        {
            return new DeepLinkHandleResult(false, DeepLinkOutcomeKind.Rejected, "Deep-link path is not an authorized OAuth callback endpoint.");
        }

        var query = ParseQueryString(uri.Query);
        if (!query.TryGetValue("state", out var incomingState) || string.IsNullOrWhiteSpace(incomingState))
        {
            return new DeepLinkHandleResult(false, DeepLinkOutcomeKind.Rejected, "Missing OAuth 'state' parameter.");
        }

        PruneExpiredFlows();

        // Constant-time scan across active pending flows so state comparison never short-circuits on prefix bytes.
        PendingAuthFlow? matchedFlow = null;
        foreach (var candidate in _pendingFlows.Values)
        {
            if (ConstantTimeEquals(candidate.State, incomingState))
            {
                matchedFlow = candidate;
            }
        }

        if (matchedFlow is null)
        {
            return new DeepLinkHandleResult(false, DeepLinkOutcomeKind.Rejected, "No active pending PKCE auth flow matches the provided 'state'.");
        }

        // Single-use consumption: remove the pending flow once matched.
        if (!_pendingFlows.TryRemove(matchedFlow.State, out _))
        {
            return new DeepLinkHandleResult(false, DeepLinkOutcomeKind.Rejected, "PKCE auth flow was already consumed.");
        }

        if (matchedFlow.ExpiresAtUtc <= _timeProvider.GetUtcNow())
        {
            return new DeepLinkHandleResult(false, DeepLinkOutcomeKind.Rejected, "PKCE auth flow has expired.", State: matchedFlow.State);
        }

        if (query.TryGetValue("error", out var errorCode) && !string.IsNullOrWhiteSpace(errorCode))
        {
            return new DeepLinkHandleResult(
                false,
                DeepLinkOutcomeKind.Rejected,
                $"OAuth provider returned error '{errorCode}'.",
                State: matchedFlow.State,
                ErrorCode: errorCode);
        }

        if (!query.TryGetValue("code", out var authCode) || string.IsNullOrWhiteSpace(authCode))
        {
            return new DeepLinkHandleResult(false, DeepLinkOutcomeKind.Rejected, "Missing OAuth 'code' parameter.", State: matchedFlow.State);
        }

        return new DeepLinkHandleResult(
            IsAccepted: true,
            Kind: DeepLinkOutcomeKind.OAuthCallbackAccepted,
            Reason: "PKCE OAuth callback verified.",
            AuthorizationCode: authCode,
            CodeVerifier: matchedFlow.CodeVerifier,
            State: matchedFlow.State);
    }

    private void PruneExpiredFlows()
    {
        var now = _timeProvider.GetUtcNow();
        foreach (var kvp in _pendingFlows)
        {
            if (kvp.Value.ExpiresAtUtc <= now)
            {
                _pendingFlows.TryRemove(kvp.Key, out _);
            }
        }
    }

    private static bool IsAllowedOAuthCallbackEndpoint(Uri uri)
    {
        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath.TrimEnd('/').ToLowerInvariant();
        return (host == "auth" && path == "/callback") ||
               (host == "oauth" && path == "/callback");
    }

    private static bool ConstantTimeEquals(string expected, string actual)
    {
        var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        var actualHash = SHA256.HashData(Encoding.UTF8.GetBytes(actual));
        return CryptographicOperations.FixedTimeEquals(expectedHash, actualHash);
    }

    private static Dictionary<string, string> ParseQueryString(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(query))
        {
            return result;
        }

        var span = query.AsSpan();
        if (span[0] == '?')
        {
            span = span[1..];
        }

        while (!span.IsEmpty)
        {
            var ampIdx = span.IndexOf('&');
            var pair = ampIdx >= 0 ? span[..ampIdx] : span;
            span = ampIdx >= 0 ? span[(ampIdx + 1)..] : ReadOnlySpan<char>.Empty;

            if (pair.IsEmpty)
            {
                continue;
            }

            var eqIdx = pair.IndexOf('=');
            if (eqIdx <= 0)
            {
                continue;
            }

            var key = Uri.UnescapeDataString(pair[..eqIdx].ToString().Replace('+', ' '));
            var val = Uri.UnescapeDataString(pair[(eqIdx + 1)..].ToString().Replace('+', ' '));
            result[key] = val;
        }

        return result;
    }

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
