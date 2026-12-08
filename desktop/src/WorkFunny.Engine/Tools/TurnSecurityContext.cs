using System.Net;
using System.Text.RegularExpressions;

namespace WorkFunny.Engine.Tools;

/// <summary>
/// Thread-safe per-turn security and data-taint tracker implementing the "Lethal Trifecta"
/// exfiltration fuse: when both untrusted external input and private/sensitive data have been
/// observed in the current turn, outbound network/MCP operations are escalated to non-persistable Ask.
/// </summary>
public sealed partial class TurnSecurityContext
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly Lock _gate = new();
    private readonly List<string> _untrustedSources = [];
    private readonly HashSet<string> _untrustedSourceSet = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _privateDataSources = [];
    private readonly HashSet<string> _privateDataSourceSet = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _gestureAuthorizedReadPaths = [];
    private readonly HashSet<string> _gestureAuthorizedReadPathSet = new(PathComparer);
    private readonly List<string> _sessionAllowedReadPaths = [];
    private readonly HashSet<string> _sessionAllowedReadPathSet = new(PathComparer);
    private readonly List<string> _sessionOfficeReadDirs = [];
    private readonly HashSet<string> _sessionOfficeReadDirSet = new(PathComparer);
    private readonly HashSet<string> _whitelistedDomains = new(StringComparer.OrdinalIgnoreCase);

    public bool HasUntrustedInput
    {
        get
        {
            lock (_gate)
            {
                return _untrustedSources.Count > 0;
            }
        }
    }

    public bool HasPrivateData
    {
        get
        {
            lock (_gate)
            {
                return _privateDataSources.Count > 0;
            }
        }
    }

    public bool IsTaintFuseActive
    {
        get
        {
            lock (_gate)
            {
                return _untrustedSources.Count > 0 && _privateDataSources.Count > 0;
            }
        }
    }

    public IReadOnlyList<string> UntrustedSources
    {
        get
        {
            lock (_gate)
            {
                return _untrustedSources.ToArray();
            }
        }
    }

    public IReadOnlyList<string> PrivateDataSources
    {
        get
        {
            lock (_gate)
            {
                return _privateDataSources.ToArray();
            }
        }
    }

    public IReadOnlyList<string> GestureAuthorizedReadPaths
    {
        get
        {
            lock (_gate)
            {
                return _gestureAuthorizedReadPaths.ToArray();
            }
        }
    }

    public IReadOnlyList<string> SessionAllowedReadPaths
    {
        get
        {
            lock (_gate)
            {
                return _sessionAllowedReadPaths.ToArray();
            }
        }
    }

    public IReadOnlyList<string> SessionOfficeReadDirs
    {
        get
        {
            lock (_gate)
            {
                return _sessionOfficeReadDirs.ToArray();
            }
        }
    }

    public void MarkUntrustedInput(string source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return;
        }

        var normalized = SanitizeSourceLabel(source);
        lock (_gate)
        {
            if (_untrustedSourceSet.Add(normalized))
            {
                _untrustedSources.Add(normalized);
            }
        }
    }

    public void MarkPrivateData(string source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return;
        }

        var normalized = SanitizeSourceLabel(source);
        lock (_gate)
        {
            if (_privateDataSourceSet.Add(normalized))
            {
                _privateDataSources.Add(normalized);
            }
        }
    }

    public void AuthorizeGestureReadPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var canonical = NormalizePathForComparison(path);
        lock (_gate)
        {
            if (_gestureAuthorizedReadPathSet.Add(canonical))
            {
                _gestureAuthorizedReadPaths.Add(canonical);
            }
        }
    }

    public bool IsGestureAuthorizedReadPath(string canonicalPath)
    {
        if (string.IsNullOrWhiteSpace(canonicalPath))
        {
            return false;
        }

        var normalized = NormalizePathForComparison(canonicalPath);
        lock (_gate)
        {
            return _gestureAuthorizedReadPathSet.Contains(normalized);
        }
    }

    public void AddSessionAllowedReadPath(string canonicalPath)
    {
        if (string.IsNullOrWhiteSpace(canonicalPath))
        {
            return;
        }

        var normalized = NormalizePathForComparison(canonicalPath);
        lock (_gate)
        {
            if (_sessionAllowedReadPathSet.Add(normalized))
            {
                _sessionAllowedReadPaths.Add(normalized);
            }
        }
    }

    public bool IsSessionAllowedReadPath(string canonicalPath)
    {
        if (string.IsNullOrWhiteSpace(canonicalPath))
        {
            return false;
        }

        var normalized = NormalizePathForComparison(canonicalPath);
        lock (_gate)
        {
            return _sessionAllowedReadPathSet.Contains(normalized);
        }
    }

    public void AddSessionOfficeReadDir(string dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath))
        {
            return;
        }

        var canonical = NormalizePathForComparison(dirPath);
        lock (_gate)
        {
            if (_sessionOfficeReadDirSet.Add(canonical))
            {
                _sessionOfficeReadDirs.Add(canonical);
            }
        }
    }

    public bool IsInSessionOfficeReadDir(string canonicalPath)
    {
        if (string.IsNullOrWhiteSpace(canonicalPath))
        {
            return false;
        }

        var normalized = NormalizePathForComparison(canonicalPath);
        lock (_gate)
        {
            foreach (var dir in _sessionOfficeReadDirs)
            {
                if (PermissionGuard.IsInsideDirectory(dir, normalized))
                {
                    return true;
                }
            }

            return false;
        }
    }

    public void AddWhitelistedDomain(string domainPattern)
    {
        if (string.IsNullOrWhiteSpace(domainPattern))
        {
            return;
        }

        lock (_gate)
        {
            _whitelistedDomains.Add(domainPattern.Trim().ToLowerInvariant());
        }
    }

    public bool IsDomainWhitelisted(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var normalizedHost = host.Trim().ToLowerInvariant();
        lock (_gate)
        {
            foreach (var pattern in _whitelistedDomains)
            {
                if (MatchesDomainPattern(normalizedHost, pattern))
                {
                    return true;
                }
            }

            return false;
        }
    }

    public string BuildTaintDetail(string vectorDescription)
    {
        string untrusted;
        string priv;
        lock (_gate)
        {
            untrusted = _untrustedSources.Count == 0
                ? "none"
                : string.Join(", ", _untrustedSources.Take(3)) + (_untrustedSources.Count > 3 ? $" (+{_untrustedSources.Count - 3})" : string.Empty);
            priv = _privateDataSources.Count == 0
                ? "none"
                : string.Join(", ", _privateDataSources.Take(3)) + (_privateDataSources.Count > 3 ? $" (+{_privateDataSources.Count - 3})" : string.Empty);
        }

        return $"Taint exfiltration guard triggered for {vectorDescription}: turn contains both untrusted external input [{untrusted}] and private/local data [{priv}].";
    }

    /// <summary>
    /// Marks <paramref name="source"/> as untrusted input for this turn and wraps <paramref name="content"/>
    /// in &lt;untrusted_data source="..."&gt;...&lt;/untrusted_data&gt; with embedded closing tags safely escaped.
    /// </summary>
    public string WrapUntrustedData(string source, string content)
    {
        var effectiveSource = SanitizeSourceLabel(source);
        MarkUntrustedInput(effectiveSource);
        return FormatUntrustedData(effectiveSource, content);
    }

    public static string FormatUntrustedData(string source, string content)
    {
        var safeSource = WebUtility.HtmlEncode(SanitizeSourceLabel(source));
        var body = content ?? string.Empty;

        // Neutralize embedded <untrusted_data ...> or </untrusted_data> tags (including whitespace variants) so injected payloads cannot break out.
        body = EmbeddedUntrustedTagRegex().Replace(body, match =>
            match.Value.Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal));

        return $"<untrusted_data source=\"{safeSource}\">\n{body}\n</untrusted_data>";
    }

    private static string SanitizeSourceLabel(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return "external";
        }

        var span = source.Trim().AsSpan();
        var chars = new char[span.Length];
        var len = 0;
        var prevSpace = false;

        foreach (var ch in span)
        {
            if (ch is '\r' or '\n' || char.IsControl(ch))
            {
                if (!prevSpace && len > 0)
                {
                    chars[len++] = ' ';
                    prevSpace = true;
                }
                continue;
            }

            chars[len++] = ch;
            prevSpace = ch == ' ';
        }

        var cleaned = new string(chars, 0, len).Trim();
        return string.IsNullOrEmpty(cleaned) ? "external" : cleaned;
    }

    internal static bool MatchesDomainPattern(string host, string pattern)
    {
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(pattern))
        {
            return false;
        }

        if (pattern == "*")
        {
            return false;
        }

        if (pattern.StartsWith("*.", StringComparison.Ordinal))
        {
            var suffix = pattern[1..]; // ".example.com"
            return host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(host, pattern[2..], StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(host, pattern, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePathForComparison(string path)
    {
        try
        {
            return SafePathResolver.StripDevicePrefix(Path.GetFullPath(path))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    [GeneratedRegex(@"<\s*/?\s*untrusted_data(?=\s|>|/|$)[^>]*>?", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex EmbeddedUntrustedTagRegex();
}
