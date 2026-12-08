using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using WorkFunny.Contracts.Dto;

namespace WorkFunny.Engine.Tools;

/// <summary>
/// Loopback-only HTTP/HTTPS egress proxy enforcing per-session constant-time Proxy-Authorization,
/// credential stripping, domain &amp; port allowlisting, strict anti-smuggling request parsing,
/// and single-DNS IP-pinned SSRF/DNS-rebinding protection.
/// </summary>
public sealed class LocalEgressProxy : IDisposable
{
    public const string DefaultSessionId = "default";
    public const int DefaultMaxHeaderBytes = 16 * 1024;
    public const int DefaultMaxHeaderCount = 100;
    public const int DefaultMaxConcurrentConnections = 64;

    private static readonly IdnMapping Idn = new();
    private static readonly byte[] DummySecretHash = SHA256.HashData("workfunny-dummy-secret-for-constant-time"u8);

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _connectionLimiter;
    private readonly Task _acceptTask;

    private readonly ConcurrentDictionary<string, string> _sessionTokens = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte[]> _sessionTokenHashes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _sessionAllowlists = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, Socket> _activeSockets = new();

    private readonly HashSet<string> _defaultAllowedDomains;
    private readonly HashSet<int> _allowedPorts;
    private readonly TimeSpan _connectTimeout;
    private readonly TimeSpan _headerReadTimeout;
    private readonly TimeSpan _idleTimeout;
    private readonly int _maxHeaderBytes;
    private readonly int _maxHeaderCount;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _dnsResolver;
    private readonly bool _allowLoopbackUpstreamForTest;

    private long _nextSocketId;
    private int _disposed;

    public LocalEgressProxy(
        IEnumerable<string>? defaultAllowedDomains = null,
        IEnumerable<int>? allowedPorts = null,
        int maxConcurrentConnections = DefaultMaxConcurrentConnections,
        TimeSpan? connectTimeout = null,
        TimeSpan? headerReadTimeout = null,
        TimeSpan? idleTimeout = null,
        int maxHeaderBytes = DefaultMaxHeaderBytes,
        int maxHeaderCount = DefaultMaxHeaderCount)
        : this(
            defaultAllowedDomains,
            allowedPorts,
            dnsResolver: null,
            allowLoopbackUpstreamForTest: false,
            maxConcurrentConnections,
            connectTimeout,
            headerReadTimeout,
            idleTimeout,
            maxHeaderBytes,
            maxHeaderCount)
    {
    }

    internal LocalEgressProxy(
        IEnumerable<string>? defaultAllowedDomains,
        IEnumerable<int>? allowedPorts,
        Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver,
        bool allowLoopbackUpstreamForTest,
        int maxConcurrentConnections = DefaultMaxConcurrentConnections,
        TimeSpan? connectTimeout = null,
        TimeSpan? headerReadTimeout = null,
        TimeSpan? idleTimeout = null,
        int maxHeaderBytes = DefaultMaxHeaderBytes,
        int maxHeaderCount = DefaultMaxHeaderCount)
    {
        if (maxConcurrentConnections <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConcurrentConnections), "Must be at least 1.");
        }
        if (maxHeaderBytes < 512)
        {
            throw new ArgumentOutOfRangeException(nameof(maxHeaderBytes), "Must be at least 512 bytes.");
        }
        if (maxHeaderCount < 4)
        {
            throw new ArgumentOutOfRangeException(nameof(maxHeaderCount), "Must be at least 4 headers.");
        }

        _defaultAllowedDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (defaultAllowedDomains is not null)
        {
            foreach (var domain in defaultAllowedDomains)
            {
                var normalized = NormalizeDomainPattern(domain);
                if (!string.IsNullOrEmpty(normalized))
                {
                    _defaultAllowedDomains.Add(normalized);
                }
            }
        }

        _allowedPorts = new HashSet<int>(allowedPorts ?? [80, 443]);
        if (_allowedPorts.Count == 0)
        {
            _allowedPorts.Add(80);
            _allowedPorts.Add(443);
        }

        _connectionLimiter = new SemaphoreSlim(maxConcurrentConnections, maxConcurrentConnections);
        _connectTimeout = connectTimeout ?? TimeSpan.FromSeconds(10);
        _headerReadTimeout = headerReadTimeout ?? TimeSpan.FromSeconds(10);
        _idleTimeout = idleTimeout ?? TimeSpan.FromSeconds(60);
        _maxHeaderBytes = maxHeaderBytes;
        _maxHeaderCount = maxHeaderCount;
        _dnsResolver = dnsResolver ?? Dns.GetHostAddressesAsync;
        _allowLoopbackUpstreamForTest = allowLoopbackUpstreamForTest;

        RegisterSession(DefaultSessionId);

        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public int Port { get; }

    public string ListenEndpoint => $"127.0.0.1:{Port}";

    public bool IsRunning => Volatile.Read(ref _disposed) == 0;

    public event Action<SandboxEgressBlockedEvent>? EgressBlocked;

    public string RegisterSession(string sessionId)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var sid = NormalizeSessionId(sessionId);
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));

        _sessionTokens[sid] = token;
        _sessionTokenHashes[sid] = hash;
        _sessionAllowlists.GetOrAdd(sid, _ => new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase));
        return token;
    }

    public string GetProxyUrl(string? sessionId = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var sid = NormalizeSessionId(sessionId);
        if (!_sessionTokens.TryGetValue(sid, out var token))
        {
            token = RegisterSession(sid);
        }

        return $"http://{Uri.EscapeDataString(sid)}:{token}@127.0.0.1:{Port}";
    }

    public void AllowDomainForSession(string host)
        => AllowDomainForSession(DefaultSessionId, host);

    public void AllowDomainForSession(string sessionId, string host)
    {
        var sid = NormalizeSessionId(sessionId);
        var normalized = NormalizeDomainPattern(host);
        if (string.IsNullOrEmpty(normalized))
        {
            throw new ArgumentException("Domain pattern is invalid or wildcard-all.", nameof(host));
        }

        var set = _sessionAllowlists.GetOrAdd(sid, _ => new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase));
        set[normalized] = 0;
    }

    public bool IsDomainAllowed(string? sessionId, string host)
    {
        var normalizedHost = NormalizeHost(host);
        if (string.IsNullOrEmpty(normalizedHost))
        {
            return false;
        }

        foreach (var pattern in _defaultAllowedDomains)
        {
            if (TurnSecurityContext.MatchesDomainPattern(normalizedHost, pattern))
            {
                return true;
            }
        }

        var sid = NormalizeSessionId(sessionId);
        if (_sessionAllowlists.TryGetValue(sid, out var sessionSet))
        {
            foreach (var pattern in sessionSet.Keys)
            {
                if (TurnSecurityContext.MatchesDomainPattern(normalizedHost, pattern))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public void ClearSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        var sid = sessionId.Trim();
        _sessionAllowlists.TryRemove(sid, out _);

        if (!string.Equals(sid, DefaultSessionId, StringComparison.Ordinal))
        {
            _sessionTokens.TryRemove(sid, out _);
            _sessionTokenHashes.TryRemove(sid, out _);
        }
    }

    public SandboxStatusDto GetStatus(string? sessionId = null)
    {
        var sid = NormalizeSessionId(sessionId);
        var sessionAllowed = _sessionAllowlists.TryGetValue(sid, out var sessionSet)
            ? sessionSet.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray()
            : [];

        return new SandboxStatusDto(
            IsWindows: OperatingSystem.IsWindows(),
            SandboxSupported: OperatingSystem.IsWindows(),
            ProxyRunning: IsRunning,
            ProxyListenEndpoint: IsRunning ? ListenEndpoint : null,
            DefaultAllowedDomains: _defaultAllowedDomains.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray(),
            SessionAllowedDomains: sessionAllowed);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }

        foreach (var kv in _activeSockets)
        {
            try { kv.Value.Dispose(); } catch { }
        }
        _activeSockets.Clear();

        try { _acceptTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _cts.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }
                continue;
            }

            if (!_connectionLimiter.Wait(0))
            {
                try
                {
                    using (client)
                    using (var stream = client.GetStream())
                    {
                        await SendErrorResponseAsync(
                            stream,
                            503,
                            "Service Unavailable",
                            "Too many concurrent proxy connections.",
                            CancellationToken.None).ConfigureAwait(false);
                    }
                }
                catch
                {
                }
                continue;
            }

            _ = Task.Run(() => HandleClientWithLimiterAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task HandleClientWithLimiterAsync(TcpClient client, CancellationToken ct)
    {
        var socketId = Interlocked.Increment(ref _nextSocketId);
        _activeSockets[socketId] = client.Client;
        try
        {
            await HandleClientAsync(client, ct).ConfigureAwait(false);
        }
        catch
        {
            // Never crash background task on client socket errors.
        }
        finally
        {
            _activeSockets.TryRemove(socketId, out _);
            try { client.Dispose(); } catch { }
            try { _connectionLimiter.Release(); } catch { }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        client.NoDelay = true;
        using var clientStream = client.GetStream();

        ParsedHttpRequest? req;
        using (var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            headerCts.CancelAfter(_headerReadTimeout);
            var parseOutcome = await ReadAndParseRequestAsync(clientStream, headerCts.Token).ConfigureAwait(false);
            if (!parseOutcome.Success)
            {
                await SendErrorResponseAsync(
                    clientStream,
                    parseOutcome.StatusCode,
                    parseOutcome.ReasonPhrase,
                    parseOutcome.Detail,
                    ct).ConfigureAwait(false);
                await FinishErrorResponseAsync(client, clientStream).ConfigureAwait(false);
                return;
            }
            req = parseOutcome.Request!;
        }

        if (!TryAuthenticate(req.ProxyAuthorization, out var authenticatedSessionId))
        {
            await SendProxyAuthRequiredAsync(clientStream, ct).ConfigureAwait(false);
            await FinishErrorResponseAsync(client, clientStream).ConfigureAwait(false);
            return;
        }

        if (!TryExtractTarget(req, out var rawHost, out var port, out var originFormPath, out var targetError))
        {
            await SendErrorResponseAsync(clientStream, 400, "Bad Request", targetError!, ct).ConfigureAwait(false);
            await FinishErrorResponseAsync(client, clientStream).ConfigureAwait(false);
            return;
        }

        var normalizedHost = NormalizeHost(rawHost);
        if (string.IsNullOrEmpty(normalizedHost))
        {
            await SendErrorResponseAsync(clientStream, 400, "Bad Request", "Invalid target host.", ct).ConfigureAwait(false);
            await FinishErrorResponseAsync(client, clientStream).ConfigureAwait(false);
            return;
        }

        if (!_allowedPorts.Contains(port))
        {
            await SendErrorResponseAsync(
                clientStream,
                403,
                "Forbidden",
                $"Target port {port} is not in the allowed port list.",
                ct).ConfigureAwait(false);
            await FinishErrorResponseAsync(client, clientStream).ConfigureAwait(false);
            return;
        }

        if (IsBlockedHostname(normalizedHost))
        {
            await SendErrorResponseAsync(
                clientStream,
                403,
                "Forbidden",
                $"SSRF blocked: host '{normalizedHost}' is forbidden.",
                ct).ConfigureAwait(false);
            await FinishErrorResponseAsync(client, clientStream).ConfigureAwait(false);
            return;
        }

        var literalParsed = IPAddress.TryParse(normalizedHost, out var literalIp);
        if (literalParsed && !IsIpAllowed(literalIp!))
        {
            await SendErrorResponseAsync(
                clientStream,
                403,
                "Forbidden",
                $"SSRF blocked: IP '{literalIp}' is not allowed.",
                ct).ConfigureAwait(false);
            await FinishErrorResponseAsync(client, clientStream).ConfigureAwait(false);
            return;
        }

        if (!IsDomainAllowed(authenticatedSessionId, normalizedHost))
        {
            var reason = $"Domain '{normalizedHost}' is not in the session egress allowlist.";
            EmitEgressBlocked(new SandboxEgressBlockedEvent(
                authenticatedSessionId,
                normalizedHost,
                port,
                req.Method,
                reason,
                DateTimeOffset.UtcNow));

            await SendErrorResponseAsync(clientStream, 403, "Forbidden", reason, ct).ConfigureAwait(false);
            await FinishErrorResponseAsync(client, clientStream).ConfigureAwait(false);
            return;
        }

        IPAddress pinnedIp;
        if (literalParsed)
        {
            pinnedIp = literalIp!;
        }
        else
        {
            IPAddress[] addresses;
            try
            {
                using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                dnsCts.CancelAfter(_connectTimeout);
                addresses = await _dnsResolver(normalizedHost, dnsCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException or InvalidOperationException)
            {
                await SendErrorResponseAsync(
                    clientStream,
                    403,
                    "Forbidden",
                    $"SSRF blocked (fail-closed): DNS resolution failed for '{normalizedHost}'.",
                    ct).ConfigureAwait(false);
                await FinishErrorResponseAsync(client, clientStream).ConfigureAwait(false);
                return;
            }

            if (addresses is null || addresses.Length == 0)
            {
                await SendErrorResponseAsync(
                    clientStream,
                    403,
                    "Forbidden",
                    $"SSRF blocked (fail-closed): DNS resolution returned no addresses for '{normalizedHost}'.",
                    ct).ConfigureAwait(false);
                await FinishErrorResponseAsync(client, clientStream).ConfigureAwait(false);
                return;
            }

            foreach (var ip in addresses)
            {
                if (!IsIpAllowed(ip, allowTunFakeIp: true))
                {
                    await SendErrorResponseAsync(
                        clientStream,
                        403,
                        "Forbidden",
                        $"SSRF blocked: host '{normalizedHost}' resolved to blocked IP '{ip}'.",
                        ct).ConfigureAwait(false);
                    await FinishErrorResponseAsync(client, clientStream).ConfigureAwait(false);
                    return;
                }
            }

            pinnedIp = addresses[0];
        }

        using var upstream = new TcpClient { NoDelay = true };
        var upstreamSocketId = Interlocked.Increment(ref _nextSocketId);
        _activeSockets[upstreamSocketId] = upstream.Client;
        try
        {
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connectCts.CancelAfter(_connectTimeout);
                await upstream.ConnectAsync(new IPEndPoint(pinnedIp, port), connectCts.Token).ConfigureAwait(false);
            }

            using var upstreamStream = upstream.GetStream();

            if (req.IsConnect)
            {
                var established = "HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray();
                await clientStream.WriteAsync(established, ct).ConfigureAwait(false);
                await clientStream.FlushAsync(ct).ConfigureAwait(false);

                if (req.LeftoverBody.Length > 0)
                {
                    await upstreamStream.WriteAsync(req.LeftoverBody, ct).ConfigureAwait(false);
                    await upstreamStream.FlushAsync(ct).ConfigureAwait(false);
                }

                await RelayBidirectionalAsync(clientStream, upstreamStream, _idleTimeout, ct).ConfigureAwait(false);
                return;
            }

            await ForwardPlainHttpAsync(req, originFormPath!, rawHost, port, clientStream, upstreamStream, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            try
            {
                await SendErrorResponseAsync(
                    clientStream,
                    502,
                    "Bad Gateway",
                    "Upstream connection failed.",
                    ct).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        finally
        {
            _activeSockets.TryRemove(upstreamSocketId, out _);
        }
    }

    private async Task ForwardPlainHttpAsync(
        ParsedHttpRequest req,
        string originFormPath,
        string rawHost,
        int port,
        NetworkStream clientStream,
        NetworkStream upstreamStream,
        CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.Append(req.Method).Append(' ').Append(originFormPath).Append(' ').Append(req.Version).Append("\r\n");

        var hasHostHeader = false;
        foreach (var (name, value) in req.Headers)
        {
            if (string.Equals(name, "Proxy-Authorization", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "Proxy-Connection", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "Connection", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(name, "Host", StringComparison.OrdinalIgnoreCase))
            {
                hasHostHeader = true;
            }

            sb.Append(name).Append(": ").Append(value).Append("\r\n");
        }

        if (!hasHostHeader)
        {
            var hostHeader = port == 80 ? rawHost : $"{rawHost}:{port}";
            sb.Append("Host: ").Append(hostHeader).Append("\r\n");
        }

        sb.Append("Connection: close\r\n\r\n");

        var headerBytes = Encoding.Latin1.GetBytes(sb.ToString());
        await upstreamStream.WriteAsync(headerBytes, ct).ConfigureAwait(false);

        if (!req.HasTransferEncoding)
        {
            var expectedBody = req.ContentLength ?? 0;
            var alreadyRead = Math.Min(expectedBody, req.LeftoverBody.Length);
            if (alreadyRead > 0)
            {
                await upstreamStream.WriteAsync(req.LeftoverBody.AsMemory(0, (int)alreadyRead), ct).ConfigureAwait(false);
            }

            var remaining = expectedBody - alreadyRead;
            if (remaining > 0)
            {
                await CopyExactBytesAsync(clientStream, upstreamStream, remaining, _idleTimeout, ct).ConfigureAwait(false);
            }

            await upstreamStream.FlushAsync(ct).ConfigureAwait(false);
            await CopyUntilEofWithIdleTimeoutAsync(upstreamStream, clientStream, _idleTimeout, ct).ConfigureAwait(false);
            await clientStream.FlushAsync(ct).ConfigureAwait(false);
        }
        else
        {
            if (req.LeftoverBody.Length > 0)
            {
                await upstreamStream.WriteAsync(req.LeftoverBody, ct).ConfigureAwait(false);
            }

            await upstreamStream.FlushAsync(ct).ConfigureAwait(false);
            await RelayBidirectionalAsync(clientStream, upstreamStream, _idleTimeout, ct).ConfigureAwait(false);
        }
    }

    private static async Task CopyExactBytesAsync(
        Stream source,
        Stream destination,
        long bytesToCopy,
        TimeSpan idleTimeout,
        CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        var remaining = bytesToCopy;
        while (remaining > 0)
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(idleTimeout);
            var toRead = (int)Math.Min(buffer.Length, remaining);
            var read = await source.ReadAsync(buffer.AsMemory(0, toRead), readCts.Token).ConfigureAwait(false);
            if (read == 0)
            {
                throw new IOException("Unexpected EOF while reading request body.");
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            remaining -= read;
        }
    }

    private static async Task CopyUntilEofWithIdleTimeoutAsync(
        Stream source,
        Stream destination,
        TimeSpan idleTimeout,
        CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        while (true)
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(idleTimeout);
            var read = await source.ReadAsync(buffer, readCts.Token).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
    }

    private static async Task RelayBidirectionalAsync(
        NetworkStream clientStream,
        NetworkStream upstreamStream,
        TimeSpan idleTimeout,
        CancellationToken ct)
    {
        using var relayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var lastActivityTicks = DateTime.UtcNow.Ticks;

        async Task PumpAsync(NetworkStream src, NetworkStream dst)
        {
            var buf = new byte[16 * 1024];
            try
            {
                while (!relayCts.IsCancellationRequested)
                {
                    var n = await src.ReadAsync(buf, relayCts.Token).ConfigureAwait(false);
                    if (n == 0)
                    {
                        break;
                    }

                    Interlocked.Exchange(ref lastActivityTicks, DateTime.UtcNow.Ticks);
                    await dst.WriteAsync(buf.AsMemory(0, n), relayCts.Token).ConfigureAwait(false);
                    await dst.FlushAsync(relayCts.Token).ConfigureAwait(false);
                    Interlocked.Exchange(ref lastActivityTicks, DateTime.UtcNow.Ticks);
                }
            }
            catch
            {
            }
            finally
            {
                try { dst.Socket.Shutdown(SocketShutdown.Send); } catch { }
            }
        }

        async Task WatchIdleAsync()
        {
            var pollInterval = idleTimeout < TimeSpan.FromSeconds(1)
                ? idleTimeout
                : TimeSpan.FromMilliseconds(250);

            while (!relayCts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(pollInterval, relayCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                var elapsed = TimeSpan.FromTicks(DateTime.UtcNow.Ticks - Interlocked.Read(ref lastActivityTicks));
                if (elapsed >= idleTimeout)
                {
                    relayCts.Cancel();
                    break;
                }
            }
        }

        var c2u = PumpAsync(clientStream, upstreamStream);
        var u2c = PumpAsync(upstreamStream, clientStream);
        var watchdog = WatchIdleAsync();

        await Task.WhenAll(c2u, u2c).ConfigureAwait(false);
        relayCts.Cancel();
        await watchdog.ConfigureAwait(false);
    }

    private async Task<ParseOutcome> ReadAndParseRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[Math.Min(4096, _maxHeaderBytes + 1)];
        var totalRead = 0;
        var headerEndIndex = -1;

        while (headerEndIndex < 0)
        {
            if (totalRead >= _maxHeaderBytes)
            {
                return ParseOutcome.Fail(431, "Request Header Fields Too Large", "Request headers exceed maximum size limit.");
            }

            if (totalRead == buffer.Length)
            {
                var nextSize = Math.Min(_maxHeaderBytes + 1, buffer.Length * 2);
                Array.Resize(ref buffer, nextSize);
            }

            var read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), ct).ConfigureAwait(false);
            if (read == 0)
            {
                return ParseOutcome.Fail(400, "Bad Request", "Incomplete HTTP request.");
            }

            var searchStart = Math.Max(0, totalRead - 3);
            totalRead += read;
            headerEndIndex = FindHeaderTerminator(buffer.AsSpan(0, totalRead), searchStart);
            if (headerEndIndex > _maxHeaderBytes)
            {
                return ParseOutcome.Fail(431, "Request Header Fields Too Large", "Request headers exceed maximum size limit.");
            }
        }

        var headerText = Encoding.Latin1.GetString(buffer, 0, headerEndIndex);
        if (headerText.Contains('\0'))
        {
            return ParseOutcome.Fail(400, "Bad Request", "Null byte in HTTP headers.");
        }

        var lines = headerText.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0 || string.IsNullOrEmpty(lines[0]))
        {
            return ParseOutcome.Fail(400, "Bad Request", "Missing HTTP request line.");
        }

        foreach (var line in lines)
        {
            if (line.Contains('\r') || line.Contains('\n'))
            {
                return ParseOutcome.Fail(400, "Bad Request", "Bare CR/LF line ending is forbidden.");
            }
        }

        var reqLineParts = lines[0].Split(' ');
        if (reqLineParts.Length != 3)
        {
            return ParseOutcome.Fail(400, "Bad Request", "Malformed HTTP request line.");
        }

        var method = reqLineParts[0];
        var target = reqLineParts[1];
        var version = reqLineParts[2];

        if (!IsValidHttpToken(method) || string.IsNullOrEmpty(target))
        {
            return ParseOutcome.Fail(400, "Bad Request", "Invalid HTTP method or target.");
        }

        if (!string.Equals(version, "HTTP/1.1", StringComparison.Ordinal) &&
            !string.Equals(version, "HTTP/1.0", StringComparison.Ordinal))
        {
            return ParseOutcome.Fail(400, "Bad Request", $"Unsupported HTTP version '{version}'.");
        }

        if (lines.Length - 1 > _maxHeaderCount)
        {
            return ParseOutcome.Fail(431, "Request Header Fields Too Large", "Too many HTTP headers.");
        }

        var headers = new List<(string Name, string Value)>(lines.Length - 1);
        string? proxyAuth = null;
        string? hostHeader = null;
        var hasTransferEncoding = false;
        long? contentLength = null;

        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (string.IsNullOrEmpty(line))
            {
                return ParseOutcome.Fail(400, "Bad Request", "Unexpected empty header line.");
            }

            if (line[0] is ' ' or '\t')
            {
                return ParseOutcome.Fail(400, "Bad Request", "Obsolete header line folding is forbidden.");
            }

            var colonIdx = line.IndexOf(':');
            if (colonIdx <= 0)
            {
                return ParseOutcome.Fail(400, "Bad Request", "Malformed HTTP header.");
            }

            var name = line[..colonIdx];
            if (!IsValidHttpToken(name))
            {
                return ParseOutcome.Fail(400, "Bad Request", $"Invalid HTTP header name '{name}'.");
            }

            var value = line[(colonIdx + 1)..].Trim();
            headers.Add((name, value));

            if (string.Equals(name, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                if (hasTransferEncoding || !string.Equals(value, "chunked", StringComparison.OrdinalIgnoreCase))
                {
                    return ParseOutcome.Fail(400, "Bad Request", "Invalid or duplicate Transfer-Encoding header.");
                }
                hasTransferEncoding = true;
            }
            else if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedLen))
                {
                    return ParseOutcome.Fail(400, "Bad Request", "Invalid Content-Length header.");
                }

                if (contentLength.HasValue)
                {
                    return ParseOutcome.Fail(400, "Bad Request", "Duplicate Content-Length headers are forbidden.");
                }

                contentLength = parsedLen;
            }
            else if (string.Equals(name, "Proxy-Authorization", StringComparison.OrdinalIgnoreCase))
            {
                if (proxyAuth is not null)
                {
                    return ParseOutcome.Fail(400, "Bad Request", "Duplicate Proxy-Authorization headers are forbidden.");
                }
                proxyAuth = value;
            }
            else if (string.Equals(name, "Host", StringComparison.OrdinalIgnoreCase))
            {
                if (hostHeader is not null)
                {
                    return ParseOutcome.Fail(400, "Bad Request", "Duplicate Host headers are forbidden.");
                }
                hostHeader = value;
            }
        }

        if (hasTransferEncoding && contentLength.HasValue)
        {
            return ParseOutcome.Fail(400, "Bad Request", "Smuggling blocked: Transfer-Encoding and Content-Length cannot both be present.");
        }

        var isConnect = string.Equals(method, "CONNECT", StringComparison.OrdinalIgnoreCase);
        if (isConnect && (hasTransferEncoding || (contentLength.HasValue && contentLength.Value > 0)))
        {
            return ParseOutcome.Fail(400, "Bad Request", "CONNECT requests cannot contain a message body.");
        }

        var bodyStart = headerEndIndex + 4;
        var leftoverLength = Math.Max(0, totalRead - bodyStart);
        var leftover = leftoverLength > 0 ? buffer.AsSpan(bodyStart, leftoverLength).ToArray() : [];

        return ParseOutcome.Ok(new ParsedHttpRequest(
            method,
            target,
            version,
            isConnect,
            headers,
            proxyAuth,
            hostHeader,
            hasTransferEncoding,
            contentLength,
            leftover));
    }

    private bool TryAuthenticate(string? proxyAuthHeader, out string sessionId)
    {
        sessionId = DefaultSessionId;
        if (string.IsNullOrWhiteSpace(proxyAuthHeader))
        {
            return false;
        }

        const string prefix = "Basic ";
        if (!proxyAuthHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var b64 = proxyAuthHeader[prefix.Length..].Trim();
        byte[] decodedBytes;
        try
        {
            decodedBytes = Convert.FromBase64String(b64);
        }
        catch (FormatException)
        {
            return false;
        }

        var decoded = Encoding.UTF8.GetString(decodedBytes);
        var sep = decoded.IndexOf(':');
        if (sep <= 0)
        {
            return false;
        }

        var candidateUser = decoded[..sep];
        var candidateSecret = decoded[(sep + 1)..];
        var providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(candidateSecret));

        if (!_sessionTokenHashes.TryGetValue(candidateUser, out var expectedHash))
        {
            _ = CryptographicOperations.FixedTimeEquals(DummySecretHash, providedHash);
            return false;
        }

        if (!CryptographicOperations.FixedTimeEquals(expectedHash, providedHash))
        {
            return false;
        }

        sessionId = candidateUser;
        return true;
    }

    private static bool TryExtractTarget(
        ParsedHttpRequest req,
        out string rawHost,
        out int port,
        out string? originFormPath,
        out string? error)
    {
        rawHost = string.Empty;
        port = 0;
        originFormPath = null;
        error = null;

        if (req.IsConnect)
        {
            if (req.Target.Contains('/') || req.Target.Contains('?') || req.Target.Contains('@'))
            {
                error = "CONNECT target must be host:port without path or userinfo.";
                return false;
            }

            if (!TryParseAuthority(req.Target, requirePort: true, defaultPort: 443, out rawHost, out port))
            {
                error = "Invalid CONNECT host:port target.";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(req.HostHeader))
            {
                if (!TryParseAuthority(req.HostHeader, requirePort: false, defaultPort: port, out var headerHost, out var headerPort) ||
                    !string.Equals(NormalizeHost(headerHost), NormalizeHost(rawHost), StringComparison.OrdinalIgnoreCase) ||
                    headerPort != port)
                {
                    error = "Host header does not match CONNECT authority.";
                    return false;
                }
            }

            return true;
        }

        if (!Uri.TryCreate(req.Target, UriKind.Absolute, out var uri))
        {
            error = "HTTP proxy requests must use an absolute http:// URI.";
            return false;
        }

        if (!string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase))
        {
            error = $"Unsupported proxy URI scheme '{uri.Scheme}'.";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            error = "Userinfo in proxy target URI is forbidden.";
            return false;
        }

        rawHost = uri.Host;
        port = uri.Port;
        originFormPath = string.IsNullOrEmpty(uri.PathAndQuery) ? "/" : uri.PathAndQuery;

        if (!string.IsNullOrWhiteSpace(req.HostHeader))
        {
            if (!TryParseAuthority(req.HostHeader, requirePort: false, defaultPort: port, out var headerHost, out var headerPort) ||
                !string.Equals(NormalizeHost(headerHost), NormalizeHost(rawHost), StringComparison.OrdinalIgnoreCase) ||
                headerPort != port)
            {
                error = "Host header does not match request URI authority.";
                return false;
            }
        }

        return true;
    }

    private static bool TryParseAuthority(
        string authority,
        bool requirePort,
        int defaultPort,
        out string host,
        out int port)
    {
        host = string.Empty;
        port = defaultPort;

        if (string.IsNullOrWhiteSpace(authority))
        {
            return false;
        }

        var trimmed = authority.Trim();
        if (trimmed.StartsWith('['))
        {
            var closeBracket = trimmed.IndexOf(']');
            if (closeBracket <= 1)
            {
                return false;
            }

            host = trimmed[1..closeBracket];
            var rest = trimmed[(closeBracket + 1)..];
            if (string.IsNullOrEmpty(rest))
            {
                return !requirePort;
            }

            if (!rest.StartsWith(':') || !int.TryParse(rest[1..], NumberStyles.None, CultureInfo.InvariantCulture, out port))
            {
                return false;
            }

            return port is >= 1 and <= 65535;
        }

        var firstColon = trimmed.IndexOf(':');
        var lastColon = trimmed.LastIndexOf(':');
        if (firstColon != lastColon)
        {
            // Unbracketed IPv6 cannot carry an explicit port unambiguously.
            return false;
        }

        if (firstColon < 0)
        {
            host = trimmed;
            return !requirePort;
        }

        host = trimmed[..firstColon];
        if (string.IsNullOrEmpty(host) ||
            !int.TryParse(trimmed[(firstColon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port))
        {
            return false;
        }

        return port is >= 1 and <= 65535;
    }

    internal static string NormalizeHost(string? rawHost)
    {
        if (string.IsNullOrWhiteSpace(rawHost))
        {
            return string.Empty;
        }

        var trimmed = rawHost.Trim().TrimEnd('.');
        if (trimmed.StartsWith('[') && trimmed.EndsWith(']') && trimmed.Length > 2)
        {
            trimmed = trimmed[1..^1].TrimEnd('.');
        }

        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return string.Empty;
        }

        if (!trimmed.Contains(':'))
        {
            try
            {
                trimmed = Idn.GetAscii(trimmed);
            }
            catch (ArgumentException)
            {
                return string.Empty;
            }
        }

        return trimmed.ToLowerInvariant();
    }

    private static string NormalizeDomainPattern(string? rawPattern)
    {
        if (string.IsNullOrWhiteSpace(rawPattern))
        {
            return string.Empty;
        }

        var trimmed = rawPattern.Trim();
        if (trimmed == "*")
        {
            return string.Empty;
        }

        if (trimmed.StartsWith("*.", StringComparison.Ordinal))
        {
            var baseHost = NormalizeHost(trimmed[2..]);
            return string.IsNullOrEmpty(baseHost) ? string.Empty : $"*.{baseHost}";
        }

        return NormalizeHost(trimmed);
    }

    private static bool IsBlockedHostname(string normalizedHost)
    {
        if (WebFetchTool.IsBlockedHostname(normalizedHost))
        {
            return true;
        }

        return normalizedHost.Equals("ipv6-literal.net", StringComparison.OrdinalIgnoreCase)
            || normalizedHost.EndsWith(".ipv6-literal.net", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsIpAllowed(IPAddress ip, bool allowTunFakeIp = false)
    {
        if (_allowLoopbackUpstreamForTest &&
            !ip.IsIPv4MappedToIPv6 &&
            (ip.Equals(IPAddress.Loopback) || ip.Equals(IPAddress.IPv6Loopback)))
        {
            return true;
        }

        return allowTunFakeIp
            ? !WebFetchTool.IsBlockedResolvedAddressForHostname(ip)
            : !WebFetchTool.IsBlockedIpAddress(ip);
    }

    private void EmitEgressBlocked(SandboxEgressBlockedEvent evt)
    {
        try
        {
            EgressBlocked?.Invoke(evt);
        }
        catch
        {
        }
    }

    private static string NormalizeSessionId(string? sessionId)
        => string.IsNullOrWhiteSpace(sessionId) ? DefaultSessionId : sessionId.Trim();

    private static int FindHeaderTerminator(ReadOnlySpan<byte> span, int startIndex)
    {
        for (var i = startIndex; i <= span.Length - 4; i++)
        {
            if (span[i] == '\r' && span[i + 1] == '\n' && span[i + 2] == '\r' && span[i + 3] == '\n')
            {
                return i;
            }
        }
        return -1;
    }

    private static bool IsValidHttpToken(string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        foreach (var ch in token)
        {
            if (ch <= 0x20 || ch >= 0x7F || ch is '(' or ')' or '<' or '>' or '@' or ',' or ';' or ':' or '\\' or '"' or '/' or '[' or ']' or '?' or '=' or '{' or '}')
            {
                return false;
            }
        }
        return true;
    }

    private static async Task FinishErrorResponseAsync(TcpClient client, NetworkStream stream)
    {
        try
        {
            client.Client.Shutdown(SocketShutdown.Send);
        }
        catch
        {
        }

        try
        {
            var drain = new byte[1024];
            using var drainCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
            while (client.Available > 0 && !drainCts.IsCancellationRequested)
            {
                var n = await stream.ReadAsync(drain, drainCts.Token).ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }
            }
        }
        catch
        {
        }
    }

    private static async Task SendProxyAuthRequiredAsync(Stream stream, CancellationToken ct)
    {
        const string response =
            "HTTP/1.1 407 Proxy Authentication Required\r\n" +
            "Proxy-Authenticate: Basic realm=\"WorkFunny-Sandbox\"\r\n" +
            "Connection: close\r\n" +
            "Content-Length: 0\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task SendErrorResponseAsync(
        Stream stream,
        int statusCode,
        string reasonPhrase,
        string detail,
        CancellationToken ct)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(detail);
        var header =
            $"HTTP/1.1 {statusCode} {reasonPhrase}\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\n" +
            "Connection: close\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n\r\n";
        var headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private sealed record ParsedHttpRequest(
        string Method,
        string Target,
        string Version,
        bool IsConnect,
        IReadOnlyList<(string Name, string Value)> Headers,
        string? ProxyAuthorization,
        string? HostHeader,
        bool HasTransferEncoding,
        long? ContentLength,
        byte[] LeftoverBody);

    private readonly record struct ParseOutcome(
        bool Success,
        int StatusCode,
        string ReasonPhrase,
        string Detail,
        ParsedHttpRequest? Request)
    {
        public static ParseOutcome Ok(ParsedHttpRequest request)
            => new(true, 200, "OK", string.Empty, request);

        public static ParseOutcome Fail(int statusCode, string reasonPhrase, string detail)
            => new(false, statusCode, reasonPhrase, detail, null);
    }
}
