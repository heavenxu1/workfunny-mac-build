using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace WorkFunny.Engine.Tools;

public sealed record WebFetchResult(
    string Url,
    string Content,
    bool Truncated);

/// <summary>
/// Safe HTTP/HTTPS web fetcher with SSRF protection and HTML-to-Markdown conversion.
/// </summary>
public sealed partial class WebFetchTool : IDisposable
{
    private const int MaxDownloadBytes = 512 * 1024;
    private const int MaxOutputChars = 16_000;
    private const int MaxRedirects = 5;
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>>? _dnsResolver;

    static WebFetchTool()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public WebFetchTool(
        HttpClient? httpClient = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver = null)
    {
        _dnsResolver = dnsResolver;
        _ownsHttpClient = httpClient is null;
        _http = httpClient ?? new HttpClient(CreateSsrfSafeSocketsHandler(dnsResolver))
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _http.Dispose();
        }
    }

    internal static SocketsHttpHandler CreateSsrfSafeSocketsHandler(
        Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver = null)
    {
        var resolver = dnsResolver ?? Dns.GetHostAddressesAsync;
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = async (context, cancellationToken) =>
            {
                var host = context.DnsEndPoint.Host;
                var port = context.DnsEndPoint.Port;

                if (context.InitialRequestMessage?.RequestUri is { } initialUri &&
                    IsSystemProxyConnectTarget(initialUri, host, port))
                {
                    var proxyAddresses = IPAddress.TryParse(host, out var proxyLiteral)
                        ? [proxyLiteral]
                        : await resolver(host, cancellationToken).ConfigureAwait(false);
                    if (proxyAddresses.Length == 0)
                    {
                        throw new InvalidOperationException($"SSRF blocked (fail-closed): system proxy DNS resolution returned no addresses for '{host}'.");
                    }

                    var proxySocket = new Socket(proxyAddresses[0].AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                    {
                        NoDelay = true
                    };
                    try
                    {
                        await proxySocket.ConnectAsync(new IPEndPoint(proxyAddresses[0], port), cancellationToken).ConfigureAwait(false);
                        return new NetworkStream(proxySocket, ownsSocket: true);
                    }
                    catch
                    {
                        proxySocket.Dispose();
                        throw;
                    }
                }

                if (IsBlockedHostname(host))
                {
                    throw new InvalidOperationException($"SSRF blocked: host '{host}' is not allowed.");
                }

                IPAddress targetIp;

                if (IPAddress.TryParse(host, out var literal))
                {
                    if (IsBlockedIpAddress(literal))
                    {
                        throw new InvalidOperationException($"SSRF blocked: private/reserved IP '{literal}' is not allowed.");
                    }
                    targetIp = literal;
                }
                else
                {
                    IPAddress[] addresses;
                    try
                    {
                        addresses = await resolver(host, cancellationToken).ConfigureAwait(false);
                    }
                    catch (SocketException ex)
                    {
                        throw new InvalidOperationException($"SSRF blocked (fail-closed): DNS resolution failed for '{host}'.", ex);
                    }

                    if (addresses.Length == 0)
                    {
                        throw new InvalidOperationException($"SSRF blocked (fail-closed): DNS resolution returned no addresses for '{host}'.");
                    }

                    var blocked = addresses.FirstOrDefault(IsBlockedResolvedAddressForHostname);
                    if (blocked is not null)
                    {
                        throw new InvalidOperationException($"SSRF blocked: host '{host}' resolved to blocked IP '{blocked}'.");
                    }

                    targetIp = addresses[0];
                }

                var socket = new Socket(targetIp.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true
                };
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(targetIp, port), cancellationToken).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
    }

    public async Task<WebFetchResult> FetchAsync(string url, CancellationToken ct = default)
    {
        var currentUri = await ValidateUrlAndCheckSsrfAsync(url, ct, _dnsResolver).ConfigureAwait(false);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

        HttpResponseMessage? resp = null;
        try
        {
            for (var hop = 0; ; hop++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
                req.Headers.UserAgent.ParseAdd("WorkFunny-Desktop/1.0");

                resp?.Dispose();
                resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);

                if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location is not null)
                {
                    if (hop >= MaxRedirects)
                    {
                        throw new InvalidOperationException($"Too many redirects (exceeded {MaxRedirects} hops).");
                    }

                    var redirectUri = resp.Headers.Location.IsAbsoluteUri
                        ? resp.Headers.Location
                        : new Uri(currentUri, resp.Headers.Location);
                    currentUri = await ValidateUrlAndCheckSsrfAsync(redirectUri.ToString(), timeoutCts.Token, _dnsResolver).ConfigureAwait(false);
                    continue;
                }

                break;
            }

            resp.EnsureSuccessStatusCode();
            var mediaType = resp.Content.Headers.ContentType?.MediaType ?? "text/plain";
            var headerCharset = resp.Content.Headers.ContentType?.CharSet;

            await using var stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            var buffer = new byte[MaxDownloadBytes];
            var totalRead = 0;
            while (totalRead < buffer.Length)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), timeoutCts.Token).ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }
                totalRead += n;
            }

            var raw = DecodeBody(buffer.AsSpan(0, totalRead), headerCharset);
            var markdown = mediaType.Contains("html", StringComparison.OrdinalIgnoreCase)
                ? HtmlToMarkdown(raw)
                : raw.Trim();

            var truncated = false;
            if (markdown.Length > MaxOutputChars)
            {
                markdown = markdown[..MaxOutputChars] + "\n... (output truncated at 16,000 chars)";
                truncated = true;
            }

            return new WebFetchResult(currentUri.ToString(), markdown, truncated);
        }
        finally
        {
            resp?.Dispose();
        }
    }

    internal static string DecodeBody(ReadOnlySpan<byte> bytes, string? headerCharset)
    {
        if (bytes.IsEmpty)
        {
            return string.Empty;
        }

        // 1. BOM check
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes[3..]);
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes[2..]);
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes[2..]);
        }

        // 2. Explicit Content-Type charset
        var encoding = TryResolveEncoding(headerCharset);
        if (encoding is not null)
        {
            return encoding.GetString(bytes);
        }

        // 3. HTML <meta charset="..."> or <meta http-equiv="Content-Type" content="...; charset=...">
        var headLen = Math.Min(bytes.Length, 4096);
        var asciiHead = Encoding.ASCII.GetString(bytes[..headLen]);
        var metaMatch = MetaCharsetRegex().Match(asciiHead);
        if (metaMatch.Success)
        {
            var metaEnc = TryResolveEncoding(metaMatch.Groups[1].Value);
            if (metaEnc is not null)
            {
                return metaEnc.GetString(bytes);
            }
        }

        // 4. Strict UTF-8 first, then GB18030 (superset of GBK / GB2312) fallback
        try
        {
            var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            return strictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding(54936).GetString(bytes);
        }
    }

    private static Encoding? TryResolveEncoding(string? rawCharset)
    {
        if (string.IsNullOrWhiteSpace(rawCharset))
        {
            return null;
        }

        var normalized = rawCharset.Trim().Trim('"', '\'').ToLowerInvariant();
        if (normalized is "gbk" or "gb2312" or "cp936" or "ms936" or "x-gbk")
        {
            return Encoding.GetEncoding(54936);
        }
        if (normalized is "utf8" or "utf-8")
        {
            return Encoding.UTF8;
        }

        try
        {
            return Encoding.GetEncoding(normalized);
        }
        catch
        {
            return null;
        }
    }

    public static async Task<Uri> ValidateUrlAndCheckSsrfAsync(
        string rawUrl,
        CancellationToken ct = default,
        Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver = null)
    {
        var uri = ValidateHttpUriStructure(rawUrl);
        var host = uri.DnsSafeHost;

        if (IPAddress.TryParse(host, out var directIp))
        {
            if (IsBlockedIpAddress(directIp))
            {
                throw new InvalidOperationException($"SSRF blocked: private/loopback IP '{directIp}' is not allowed.");
            }
            return uri;
        }

        try
        {
            var resolver = dnsResolver ?? Dns.GetHostAddressesAsync;
            var addresses = await resolver(host, ct).ConfigureAwait(false);
            if (addresses.Length == 0)
            {
                throw new InvalidOperationException($"SSRF blocked (fail-closed): DNS resolution returned no addresses for '{host}'.");
            }
            foreach (var ip in addresses)
            {
                if (IsBlockedResolvedAddressForHostname(ip))
                {
                    throw new InvalidOperationException($"SSRF blocked: host '{host}' resolves to blocked IP '{ip}'.");
                }
            }
        }
        catch (SocketException ex)
        {
            throw new InvalidOperationException($"SSRF blocked (fail-closed): DNS resolution failed for '{host}'.", ex);
        }

        return uri;
    }

    public static async Task<(bool Allowed, string? BlockReason)> ValidateNavigationTargetAsync(
        string? rawUrl,
        Func<string, CancellationToken, Task<IPAddress[]>>? asyncDnsResolver = null,
        bool allowAboutBlank = false,
        bool allowAboutSrcdoc = false,
        bool allowDataAndBlob = false,
        CancellationToken ct = default)
    {
        if (!TryValidateNavigationPrefixAndHost(
                rawUrl,
                allowAboutBlank,
                allowAboutSrcdoc,
                allowDataAndBlob,
                out var uri,
                out var earlyAllowed,
                out var blockReason))
        {
            return (false, blockReason);
        }

        if (earlyAllowed || uri is null)
        {
            return (true, null);
        }

        var host = uri.DnsSafeHost;
        if (IPAddress.TryParse(host, out var directIp))
        {
            if (IsBlockedIpAddress(directIp))
            {
                return (false, $"SSRF blocked: private/loopback IP '{directIp}' is not allowed.");
            }
            return (true, null);
        }

        try
        {
            var resolver = asyncDnsResolver ?? ((h, token) => Task.Run(() => Dns.GetHostAddressesAsync(h, token), token));
            var addresses = await resolver(host, ct).ConfigureAwait(false);
            if (addresses.Length == 0)
            {
                return (false, $"SSRF blocked (fail-closed): DNS resolution returned no addresses for '{host}'.");
            }
            foreach (var ip in addresses)
            {
                if (IsBlockedResolvedAddressForHostname(ip))
                {
                    return (false, $"SSRF blocked: host '{host}' resolved to blocked IP '{ip}'.");
                }
            }
        }
        catch (SocketException)
        {
            return (false, $"SSRF blocked (fail-closed): DNS resolution failed for '{host}'.");
        }

        return (true, null);
    }

    public static bool ValidateNavigationTargetPrefixAndIpSync(
        string? rawUrl,
        out string? blockReason,
        bool allowAboutBlank = false,
        bool allowAboutSrcdoc = false)
    {
        if (!TryValidateNavigationPrefixAndHost(
                rawUrl,
                allowAboutBlank,
                allowAboutSrcdoc,
                allowDataAndBlob: false,
                out var uri,
                out var earlyAllowed,
                out blockReason))
        {
            return false;
        }

        if (earlyAllowed || uri is null)
        {
            return true;
        }

        var host = uri.DnsSafeHost;
        if (IPAddress.TryParse(host, out var directIp) && IsBlockedIpAddress(directIp))
        {
            blockReason = $"SSRF blocked: private/loopback IP '{directIp}' is not allowed.";
            return false;
        }

        return true;
    }

    public static bool ValidateNavigationTargetSync(
        string? rawUrl,
        out string? blockReason,
        Func<string, IPAddress[]>? syncDnsResolver = null,
        bool allowAboutBlank = false,
        bool allowAboutSrcdoc = false)
    {
        if (!TryValidateNavigationPrefixAndHost(
                rawUrl,
                allowAboutBlank,
                allowAboutSrcdoc,
                allowDataAndBlob: false,
                out var uri,
                out var earlyAllowed,
                out blockReason))
        {
            return false;
        }

        if (earlyAllowed || uri is null)
        {
            return true;
        }

        var host = uri.DnsSafeHost;
        if (IPAddress.TryParse(host, out var directIp))
        {
            if (IsBlockedIpAddress(directIp))
            {
                blockReason = $"SSRF blocked: private/loopback IP '{directIp}' is not allowed.";
                return false;
            }
            return true;
        }

        try
        {
            var addresses = syncDnsResolver is not null ? syncDnsResolver(host) : Dns.GetHostAddresses(host);
            if (addresses.Length == 0)
            {
                blockReason = $"SSRF blocked (fail-closed): DNS resolution returned no addresses for '{host}'.";
                return false;
            }
            foreach (var ip in addresses)
            {
                if (IsBlockedResolvedAddressForHostname(ip))
                {
                    blockReason = $"SSRF blocked: host '{host}' resolved to blocked IP '{ip}'.";
                    return false;
                }
            }
        }
        catch (SocketException)
        {
            blockReason = $"SSRF blocked (fail-closed): DNS resolution failed for '{host}'.";
            return false;
        }

        return true;
    }

    private static bool TryValidateNavigationPrefixAndHost(
        string? rawUrl,
        bool allowAboutBlank,
        bool allowAboutSrcdoc,
        bool allowDataAndBlob,
        out Uri? uri,
        out bool earlyAllowed,
        out string? blockReason)
    {
        uri = null;
        earlyAllowed = false;
        blockReason = null;

        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            blockReason = "Navigation target URL cannot be empty.";
            return false;
        }

        var trimmed = rawUrl.Trim();
        if (allowAboutBlank && string.Equals(trimmed, "about:blank", StringComparison.OrdinalIgnoreCase))
        {
            earlyAllowed = true;
            return true;
        }
        if (allowAboutSrcdoc && string.Equals(trimmed, "about:srcdoc", StringComparison.OrdinalIgnoreCase))
        {
            earlyAllowed = true;
            return true;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out uri))
        {
            blockReason = $"Invalid navigation URL '{trimmed}'.";
            return false;
        }

        if (allowDataAndBlob &&
            (uri.Scheme.Equals("data", StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals("blob", StringComparison.OrdinalIgnoreCase)))
        {
            earlyAllowed = true;
            return true;
        }

        if (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            blockReason = $"SSRF/scheme blocked: unsupported URL scheme '{uri.Scheme}'. Only http and https are allowed.";
            return false;
        }

        var host = uri.DnsSafeHost;
        if (IsBlockedHostname(host))
        {
            blockReason = $"SSRF blocked: host '{host}' is not allowed.";
            return false;
        }

        return true;
    }

    private static Uri ValidateHttpUriStructure(string rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) || !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
        {
            throw new ArgumentException("Invalid URL.", nameof(rawUrl));
        }

        if (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Unsupported URL scheme '{uri.Scheme}'. Only http and https are allowed.", nameof(rawUrl));
        }

        var host = uri.DnsSafeHost;
        if (IsBlockedHostname(host))
        {
            throw new InvalidOperationException($"SSRF blocked: host '{host}' is not allowed.");
        }

        return uri;
    }

    internal static bool IsBlockedHostname(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return true;
        }

        var normalized = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return true;
        }

        return normalized == "localhost"
            || normalized.EndsWith(".localhost", StringComparison.Ordinal)
            || normalized.EndsWith(".local", StringComparison.Ordinal)
            || normalized.EndsWith(".internal", StringComparison.Ordinal)
            || normalized == "metadata.goog"
            || normalized == "metadata.google.internal";
    }

    internal static bool IsSystemProxyConnectTarget(Uri requestUri, string connectHost, int connectPort)
    {
        if (!requestUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
            !requestUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var targetHost = requestUri.DnsSafeHost;
        if (IsBlockedHostname(targetHost))
        {
            return false;
        }

        if (IPAddress.TryParse(targetHost, out var reqIp) && IsBlockedIpAddress(reqIp))
        {
            return false;
        }

        try
        {
            var systemProxy = HttpClient.DefaultProxy;
            if (systemProxy is null || systemProxy.IsBypassed(requestUri))
            {
                return false;
            }

            var proxyUri = systemProxy.GetProxy(requestUri);
            if (proxyUri is null)
            {
                return false;
            }

            // IWebProxy returns the original URI itself when no proxy applies.
            if (string.Equals(proxyUri.DnsSafeHost, targetHost, StringComparison.OrdinalIgnoreCase) &&
                proxyUri.Port == requestUri.Port)
            {
                return false;
            }

            return string.Equals(proxyUri.DnsSafeHost, connectHost, StringComparison.OrdinalIgnoreCase) &&
                   proxyUri.Port == connectPort;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Recognizes TUN virtual DNS Fake-IP pool addresses (RFC 2544 <c>198.18.0.2–198.19.255.254</c>
    /// and Clash/Mihomo/sing-box IPv6 <c>fdfe:dcba:9876::/48</c> pool, excluding gateway <c>.0.0/.0.1</c> and <c>::/::1</c>).
    /// Direct IP literal URLs still remain blocked by <see cref="IsBlockedIpAddress"/>; only verified public domain
    /// DNS resolutions permit TUN Fake-IP routing so Clash/Mihomo/Surge/sing-box TUN users can fetch public pages.
    /// </summary>
    public static bool IsTunFakeIpAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            return false;
        }

        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork && bytes.Length == 4)
        {
            if (bytes[0] != 198 || (bytes[1] != 18 && bytes[1] != 19))
            {
                return false;
            }

            // Exclude 198.18.0.0 (network), 198.18.0.1 (local TUN adapter gateway), and 198.19.255.255 (broadcast).
            if (bytes[1] == 18 && bytes[2] == 0 && (bytes[3] == 0 || bytes[3] == 1))
            {
                return false;
            }
            if (bytes[1] == 19 && bytes[2] == 255 && bytes[3] == 255)
            {
                return false;
            }

            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6 && bytes.Length == 16)
        {
            if (bytes[0] == 0xFD && bytes[1] == 0xFE && bytes[2] == 0xDC &&
                bytes[3] == 0xBA && bytes[4] == 0x98 && bytes[5] == 0x76)
            {
                // Exclude fdfe:dcba:9876:: and fdfe:dcba:9876::1 (local TUN IPv6 gateway)
                if (IsAllZero(bytes.AsSpan(6, 9)) && bytes[15] <= 1)
                {
                    return false;
                }
                return true;
            }
        }

        return false;
    }

    public static bool IsBlockedResolvedAddressForHostname(IPAddress ip)
        => IsBlockedIpAddress(ip) && !IsTunFakeIpAddress(ip);

    public static bool IsBlockedIpAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            // Block all ::ffff:0:0/96 IPv4-mapped IPv6 addresses directly as transitional range,
            // and also verify mapped IPv4 for clarity.
            return true;
        }

        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            // 0.0.0.0/8, 10.0.0.0/8, 100.64.0.0/10 (CGNAT), 127.0.0.0/8,
            // 169.254.0.0/16 (link-local & cloud metadata), 172.16.0.0/12,
            // 192.0.0.0/24, 192.0.2.0/24, 192.168.0.0/16, 198.18.0.0/15,
            // 198.51.100.0/24, 203.0.113.0/24, 224.0.0.0/4 (multicast & reserved 240.0.0.0/4)
            return bytes[0] == 0
                || bytes[0] == 10
                || (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127)
                || bytes[0] == 127
                || (bytes[0] == 169 && bytes[1] == 254)
                || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                || (bytes[0] == 192 && bytes[1] == 0 && (bytes[2] == 0 || bytes[2] == 2))
                || (bytes[0] == 192 && bytes[1] == 168)
                || (bytes[0] == 198 && (bytes[1] == 18 || bytes[1] == 19))
                || (bytes[0] == 198 && bytes[1] == 51 && bytes[2] == 100)
                || (bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113)
                || bytes[0] >= 224;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6 && bytes.Length == 16)
        {
            // Inspect raw 16 bytes directly (ignoring ScopeId):
            // 1) ::/96 (IPv4-compatible, includes :: and ::1)
            if (IsAllZero(bytes.AsSpan(0, 12)))
            {
                return true;
            }

            // 2) ::ffff:0:0/96 (IPv4-mapped)
            if (IsAllZero(bytes.AsSpan(0, 10)) && bytes[10] == 0xFF && bytes[11] == 0xFF)
            {
                return true;
            }

            // 3) ::ffff:0:0:0/96 (IPv4-translated RFC 2765)
            if (IsAllZero(bytes.AsSpan(0, 8)) && bytes[8] == 0xFF && bytes[9] == 0xFF && bytes[10] == 0x00 && bytes[11] == 0x00)
            {
                return true;
            }

            // 4) 64:ff9b::/96 (NAT64 well-known)
            if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xFF && bytes[3] == 0x9B && IsAllZero(bytes.AsSpan(4, 8)))
            {
                return true;
            }

            // 5) 64:ff9b:1::/48 (NAT64 local-use)
            if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xFF && bytes[3] == 0x9B && bytes[4] == 0x00 && bytes[5] == 0x01)
            {
                return true;
            }

            // 6) 2002::/16 (6to4)
            if (bytes[0] == 0x20 && bytes[1] == 0x02)
            {
                return true;
            }

            // 7) 2001::/32 (Teredo)
            if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x00 && bytes[3] == 0x00)
            {
                return true;
            }

            // 8) 2001:2::/48 (Benchmarking RFC 5180)
            if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x00 && bytes[3] == 0x02 && bytes[4] == 0x00 && bytes[5] == 0x00)
            {
                return true;
            }

            // 9) 2001:db8::/32 (Documentation)
            if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0D && bytes[3] == 0xB8)
            {
                return true;
            }

            // 10) 100::/64 (Discard-Only RFC 6666)
            if (bytes[0] == 0x01 && bytes[1] == 0x00 && IsAllZero(bytes.AsSpan(2, 6)))
            {
                return true;
            }

            // 11) fc00::/7 (Unique Local Address), fe80::/10 (Link-Local), fec0::/10 (Site-Local), ff00::/8 (Multicast)
            return (bytes[0] & 0xFE) == 0xFC
                || (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80)
                || (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0xC0)
                || bytes[0] == 0xFF;
        }

        return false;
    }

    private static bool IsAllZero(ReadOnlySpan<byte> span)
    {
        foreach (var b in span)
        {
            if (b != 0)
            {
                return false;
            }
        }
        return true;
    }

    internal static string HtmlToMarkdown(string html)
    {
        var text = ScriptStyleRegex().Replace(html, string.Empty);
        text = HeadingRegex().Replace(text, m =>
        {
            var level = int.Parse(m.Groups[1].Value);
            var inner = StripTags(m.Groups[2].Value).Trim();
            return $"\n\n{new string('#', level)} {inner}\n\n";
        });
        text = LinkRegex().Replace(text, m =>
        {
            var href = m.Groups[1].Value.Trim();
            var label = StripTags(m.Groups[2].Value).Trim();
            return string.IsNullOrEmpty(label) ? href : $"[{label}]({href})";
        });
        text = ListItemRegex().Replace(text, "\n- ");
        text = BlockBreakRegex().Replace(text, "\n");
        text = StripTags(text);
        text = WebUtility.HtmlDecode(text);
        text = MultiBlankLineRegex().Replace(text, "\n\n");
        return text.Trim();
    }

    private static string StripTags(string input) => AnyTagRegex().Replace(input, string.Empty);

    [GeneratedRegex(@"<(script|style|noscript|svg)[^>]*>[\s\S]*?</\1>", RegexOptions.IgnoreCase | RegexOptions.Compiled, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ScriptStyleRegex();

    [GeneratedRegex(@"<h([1-6])[^>]*>([\s\S]*?)</h\1>", RegexOptions.IgnoreCase | RegexOptions.Compiled, matchTimeoutMilliseconds: 1000)]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"<a\s+[^>]*href=[""']([^""']+)[""'][^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Compiled, matchTimeoutMilliseconds: 1000)]
    private static partial Regex LinkRegex();

    [GeneratedRegex(@"<li[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ListItemRegex();

    [GeneratedRegex(@"</?(p|div|br|tr|section|article|header|footer|blockquote|pre)[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled, matchTimeoutMilliseconds: 1000)]
    private static partial Regex BlockBreakRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.Compiled, matchTimeoutMilliseconds: 1000)]
    private static partial Regex AnyTagRegex();

    [GeneratedRegex(@"\n{3,}", RegexOptions.Compiled, matchTimeoutMilliseconds: 1000)]
    private static partial Regex MultiBlankLineRegex();

    [GeneratedRegex(@"charset\s*=\s*[""']?([a-zA-Z0-9_\-]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled, matchTimeoutMilliseconds: 1000)]
    private static partial Regex MetaCharsetRegex();
}
