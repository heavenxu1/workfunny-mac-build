using System.Security.Cryptography;
using WorkFunny.Contracts.Dto;

namespace WorkFunny.Engine.Tools;

/// <summary>
/// Manages short-lived, in-memory, connection-bound grant tokens for host-authorized access
/// to files/directories outside the active workspace. Never persisted to disk or SQLite.
/// </summary>
public sealed class FileGrantTokenService : IDisposable
{
    public const string AccessReadOnly = "read_only";
    public const string AccessWriteOnce = "write_once";

    private static readonly TimeSpan DefaultTokenTtl = TimeSpan.FromHours(4);
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, GrantEntry> _tokens = new(StringComparer.Ordinal);
    private readonly SafePathResolver _pathResolver;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _defaultTtl;
    private bool _disposed;

    public FileGrantTokenService(
        SafePathResolver? pathResolver = null,
        TimeProvider? timeProvider = null,
        TimeSpan? defaultTtl = null)
    {
        _pathResolver = pathResolver ?? new SafePathResolver();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _defaultTtl = defaultTtl ?? DefaultTokenTtl;
    }

    public int ActiveTokenCount
    {
        get
        {
            lock (_gate)
            {
                return _tokens.Count;
            }
        }
    }

    public FileGrantTokenDto IssueToken(
        string rawPath,
        string access,
        string boundConnectionId,
        TimeSpan? ttl = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (access is not (AccessReadOnly or AccessWriteOnce))
        {
            throw new ArgumentException(
                $"Invalid grant access '{access}'. Must be '{AccessReadOnly}' or '{AccessWriteOnce}'.",
                nameof(access));
        }

        if (string.IsNullOrWhiteSpace(boundConnectionId))
        {
            throw new ArgumentException("Bound connection ID is required.", nameof(boundConnectionId));
        }

        var info = _pathResolver.ResolveAndClassify(rawPath, workspaceRoot: null);
        if (info.IsL0Forbidden ||
            info.IsUnresolvableReparsePoint ||
            info.Zone == PathZone.L0Forbidden ||
            string.IsNullOrWhiteSpace(info.CanonicalPath))
        {
            throw new UnauthorizedAccessException(
                info.ForbiddenReason ?? $"Cannot issue grant token for L0 forbidden or unresolvable path '{rawPath}'.");
        }

        Span<byte> randomBytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(randomBytes);
        var token = Convert.ToHexStringLower(randomBytes);
        var expiresAt = _timeProvider.GetUtcNow() + (ttl ?? _defaultTtl);
        var entry = new GrantEntry(token, info.CanonicalPath, access, boundConnectionId, expiresAt);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _tokens[token] = entry;
        }

        return new FileGrantTokenDto(
            entry.Token,
            entry.CanonicalPath,
            entry.Access,
            entry.BoundConnectionId,
            entry.ExpiresAt);
    }

    public void ValidateAndResolveAccess(
        string? rawPath,
        string? workspaceRoot,
        string? grantToken,
        string connectionId,
        bool isWrite,
        out string canonicalPath)
    {
        canonicalPath = string.Empty;

        if (!string.IsNullOrWhiteSpace(grantToken))
        {
            if (string.IsNullOrWhiteSpace(connectionId))
            {
                throw new UnauthorizedAccessException("Connection ID is required when validating a grant token.");
            }

            GrantEntry entry;
            lock (_gate)
            {
                if (!_tokens.TryGetValue(grantToken, out entry!))
                {
                    throw new UnauthorizedAccessException("Invalid or unknown grant token.");
                }

                if (_timeProvider.GetUtcNow() >= entry.ExpiresAt)
                {
                    _tokens.Remove(grantToken);
                    throw new UnauthorizedAccessException("Grant token has expired.");
                }

                if (!string.Equals(entry.BoundConnectionId, connectionId, StringComparison.Ordinal))
                {
                    throw new UnauthorizedAccessException("Grant token is bound to a different connection.");
                }

                if (isWrite && !string.Equals(entry.Access, AccessWriteOnce, StringComparison.Ordinal))
                {
                    throw new UnauthorizedAccessException("Read-only grant token cannot be used for write operations.");
                }
            }

            // Re-check L0 forbidden zone on the granted canonical path in case disk links changed.
            var recheck = _pathResolver.ResolveAndClassify(entry.CanonicalPath, workspaceRoot: null);
            if (recheck.IsL0Forbidden ||
                recheck.IsUnresolvableReparsePoint ||
                recheck.Zone == PathZone.L0Forbidden ||
                string.IsNullOrWhiteSpace(recheck.CanonicalPath))
            {
                lock (_gate)
                {
                    _tokens.Remove(grantToken);
                }

                throw new UnauthorizedAccessException(
                    recheck.ForbiddenReason ?? $"Grant token target '{entry.CanonicalPath}' is in the L0 forbidden zone.");
            }

            // If rawPath was also supplied, ensure it resolves to the exact same canonical path.
            if (!string.IsNullOrEmpty(rawPath))
            {
                var supplied = _pathResolver.ResolveAndClassify(rawPath, workspaceRoot);
                if (supplied.IsL0Forbidden ||
                    supplied.IsUnresolvableReparsePoint ||
                    supplied.Zone == PathZone.L0Forbidden ||
                    string.IsNullOrWhiteSpace(supplied.CanonicalPath))
                {
                    throw new UnauthorizedAccessException(
                        supplied.ForbiddenReason ?? $"Requested path '{rawPath}' is in the L0 forbidden zone.");
                }

                if (!string.Equals(supplied.CanonicalPath, recheck.CanonicalPath, PathComparison))
                {
                    throw new UnauthorizedAccessException(
                        $"Grant token path mismatch: requested '{supplied.CanonicalPath}' does not match granted '{recheck.CanonicalPath}'.");
                }
            }

            lock (_gate)
            {
                if (!_tokens.TryGetValue(grantToken, out var latest) ||
                    !ReferenceEquals(latest, entry) ||
                    _timeProvider.GetUtcNow() >= latest.ExpiresAt)
                {
                    _tokens.Remove(grantToken);
                    throw new UnauthorizedAccessException("Grant token is no longer valid or was already consumed.");
                }

                if (isWrite)
                {
                    _tokens.Remove(grantToken);
                }
            }

            canonicalPath = recheck.CanonicalPath;
            return;
        }

        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            throw new UnauthorizedAccessException("Active workspace root is required when no grant token is provided.");
        }

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            throw new UnauthorizedAccessException("Path is required when no grant token is provided.");
        }

        var info = _pathResolver.ResolveAndClassify(rawPath, workspaceRoot);
        if (info.IsL0Forbidden ||
            info.IsUnresolvableReparsePoint ||
            info.Zone == PathZone.L0Forbidden ||
            string.IsNullOrWhiteSpace(info.CanonicalPath))
        {
            throw new UnauthorizedAccessException(
                info.ForbiddenReason ?? $"Access to L0 forbidden path '{rawPath}' is denied.");
        }

        if (info.Zone != PathZone.L1Workspace)
        {
            throw new UnauthorizedAccessException(
                $"Path '{info.CanonicalPath}' is outside the active workspace ({info.Zone}) and requires a valid grant token.");
        }

        canonicalPath = info.CanonicalPath;
    }

    public int RevokeConnection(string connectionId)
    {
        if (string.IsNullOrWhiteSpace(connectionId))
        {
            return 0;
        }

        lock (_gate)
        {
            var keysToRemove = new List<string>();
            foreach (var (token, entry) in _tokens)
            {
                if (string.Equals(entry.BoundConnectionId, connectionId, StringComparison.Ordinal))
                {
                    keysToRemove.Add(token);
                }
            }

            foreach (var key in keysToRemove)
            {
                _tokens.Remove(key);
            }

            return keysToRemove.Count;
        }
    }

    public bool RevokeToken(string grantToken)
    {
        if (string.IsNullOrWhiteSpace(grantToken))
        {
            return false;
        }

        lock (_gate)
        {
            return _tokens.Remove(grantToken);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _tokens.Clear();
            _disposed = true;
        }
    }

    private sealed record GrantEntry(
        string Token,
        string CanonicalPath,
        string Access,
        string BoundConnectionId,
        DateTimeOffset ExpiresAt);
}

/// <summary>
/// Thread-safe per-session registry of host-granted read-only external file paths
/// attached as conversation references (converted from grantToken to SessionAllowedReadPaths).
/// Never grants write access and always re-enforces L0 forbidden zone checks.
/// </summary>
public sealed class SessionReadPathRegistry
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, SessionBucket> _sessions = new(StringComparer.Ordinal);
    private readonly SafePathResolver _pathResolver;

    public SessionReadPathRegistry(SafePathResolver? pathResolver = null)
    {
        _pathResolver = pathResolver ?? new SafePathResolver();
    }

    public AttachExternalFileResult AttachFromGrantToken(
        string sessionId,
        string grantToken,
        string connectionId,
        FileGrantTokenService grantService)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new ArgumentException("Session ID is required.", nameof(sessionId));
        }

        ArgumentNullException.ThrowIfNull(grantService);

        if (string.IsNullOrWhiteSpace(grantToken))
        {
            throw new UnauthorizedAccessException("Grant token is required to attach an external file.");
        }

        grantService.ValidateAndResolveAccess(
            rawPath: null,
            workspaceRoot: null,
            grantToken: grantToken,
            connectionId: connectionId,
            isWrite: false,
            out var canonicalPath);

        var recheck = _pathResolver.ResolveAndClassify(canonicalPath, workspaceRoot: null);
        if (recheck.IsL0Forbidden ||
            recheck.IsUnresolvableReparsePoint ||
            recheck.Zone == PathZone.L0Forbidden ||
            string.IsNullOrWhiteSpace(recheck.CanonicalPath))
        {
            throw new UnauthorizedAccessException(
                recheck.ForbiddenReason ?? $"Cannot attach L0 forbidden path '{canonicalPath}' to session.");
        }

        var normalizedSessionId = sessionId.Trim();
        lock (_gate)
        {
            if (!_sessions.TryGetValue(normalizedSessionId, out var bucket))
            {
                bucket = new SessionBucket(PathComparer);
                _sessions[normalizedSessionId] = bucket;
            }

            bucket.Add(recheck.CanonicalPath);
        }

        return new AttachExternalFileResult(recheck.CanonicalPath, normalizedSessionId, ReadOnlyAttached: true);
    }

    public IReadOnlyList<string> GetAllowedReadPaths(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return [];
        }

        lock (_gate)
        {
            return _sessions.TryGetValue(sessionId.Trim(), out var bucket)
                ? bucket.ToArray()
                : [];
        }
    }

    public void ApplyToTurnContext(string sessionId, TurnSecurityContext securityContext)
    {
        ArgumentNullException.ThrowIfNull(securityContext);
        foreach (var path in GetAllowedReadPaths(sessionId))
        {
            securityContext.AddSessionAllowedReadPath(path);
        }
    }

    public void ClearSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        lock (_gate)
        {
            _sessions.Remove(sessionId.Trim());
        }
    }

    private sealed class SessionBucket(StringComparer comparer)
    {
        private readonly HashSet<string> _set = new(comparer);
        private readonly List<string> _list = [];

        public void Add(string canonicalPath)
        {
            if (_set.Add(canonicalPath))
            {
                _list.Add(canonicalPath);
            }
        }

        public string[] ToArray() => _list.ToArray();
    }
}
