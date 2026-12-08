using System.Collections.Frozen;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Rpc;

/// <summary>
/// Pure .NET WebView2 security policy enforcing strict origin allowlists for WebMessage/navigation,
/// production-only Content-Security-Policy headers, safe external URL validation, and virtual-host file mapping.
/// </summary>
public static class WebViewSecurityPolicy
{
    public const string VirtualHostName = "app.workfunny.local";
    public const string ProductionOrigin = "https://app.workfunny.local";
    public const string WorkspaceImagePathPrefix = "/__workspace/image/";
    public const string ProductionContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; font-src 'self' data:; img-src 'self' data: blob:; worker-src 'self' blob:";

    private static readonly FrozenSet<string> AllowedReadmeImageExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".png",
            ".jpg",
            ".jpeg",
            ".gif",
            ".webp",
            ".svg",
        }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> MimeTypes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".html"] = "text/html; charset=utf-8",
            [".htm"] = "text/html; charset=utf-8",
            [".js"] = "application/javascript; charset=utf-8",
            [".mjs"] = "application/javascript; charset=utf-8",
            [".css"] = "text/css; charset=utf-8",
            [".svg"] = "image/svg+xml",
            [".png"] = "image/png",
            [".jpg"] = "image/jpeg",
            [".jpeg"] = "image/jpeg",
            [".gif"] = "image/gif",
            [".webp"] = "image/webp",
            [".woff2"] = "font/woff2",
            [".woff"] = "font/woff",
            [".json"] = "application/json; charset=utf-8",
            [".wasm"] = "application/wasm",
            [".ico"] = "image/x-icon",
            [".txt"] = "text/plain; charset=utf-8",
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves the allowed dev-server origin (<c>http(s)://host[:port]</c>) ONLY in Debug builds.
    /// Release builds always return <c>null</c> and never honor <c>WORKFUNNY_UI_DEV_URL</c>.
    /// </summary>
    public static string? ResolveAllowedDevOrigin(string? devUrl, bool isDebugBuild)
    {
        if (!isDebugBuild || string.IsNullOrWhiteSpace(devUrl))
        {
            return null;
        }

        return TryExtractHttpOrigin(devUrl, out var origin) ? origin : null;
    }

    /// <summary>
    /// Validates <c>CoreWebView2WebMessageReceivedEventArgs.Source</c> against the exact allowed origin(s).
    /// </summary>
    public static bool IsMessageSourceAllowed(string? sourceUri, bool isDebugBuild, string? devUrl)
        => IsOriginAllowed(sourceUri, isDebugBuild, devUrl);

    /// <summary>
    /// Validates <c>CoreWebView2NavigationStartingEventArgs.Uri</c> against the exact same-origin allowlist.
    /// </summary>
    public static bool IsNavigationAllowed(string? targetUri, bool isDebugBuild, string? devUrl)
        => IsOriginAllowed(targetUri, isDebugBuild, devUrl);

    /// <summary>
    /// Determines whether production CSP response header injection should run for the given request URI.
    /// Returns <c>false</c> in dev-server mode so Vite HMR WebSocket and dev modules are never blocked.
    /// </summary>
    public static bool ShouldInjectProductionCsp(string? requestUri, bool isDevServerMode)
    {
        if (isDevServerMode)
        {
            return false;
        }

        return TryExtractHttpOrigin(requestUri, out var origin) &&
               string.Equals(origin, ProductionOrigin, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Validates an external URL before passing it to the OS shell.
    /// Only absolute <c>http://</c> or <c>https://</c> URLs with a non-empty host and no control characters are permitted.
    /// </summary>
    public static bool ValidateExternalUrl(string? rawUrl, out Uri? safeUri, out string? errorReason)
    {
        safeUri = null;
        errorReason = null;

        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            errorReason = "External URL is required.";
            return false;
        }

        foreach (var ch in rawUrl)
        {
            if (char.IsControl(ch))
            {
                errorReason = "External URL contains forbidden control characters.";
                return false;
            }
        }

        var trimmed = rawUrl.Trim();
        if (trimmed.StartsWith("\\\\", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            errorReason = "UNC or network-share paths are not allowed as external URLs.";
            return false;
        }

        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            errorReason = "Only http:// and https:// external URLs are allowed.";
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed))
        {
            errorReason = "External URL is not a valid absolute URI.";
            return false;
        }

        if (parsed.IsFile || parsed.IsUnc)
        {
            errorReason = "File and UNC URIs are not allowed as external URLs.";
            return false;
        }

        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            errorReason = $"URI scheme '{parsed.Scheme}' is not allowed; only http and https are permitted.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(parsed.Host))
        {
            errorReason = "External URL must specify a valid host.";
            return false;
        }

        safeUri = parsed;
        return true;
    }

    /// <summary>
    /// Safely resolves <c>https://app.workfunny.local/&lt;rel&gt;</c> into <paramref name="uiRootDir"/>,
    /// blocking directory traversal and returning the appropriate Content-Type header value.
    /// </summary>
    public static bool TryResolveVirtualHostFile(
        string uiRootDir,
        string requestUri,
        out string fullPath,
        out string contentType)
    {
        fullPath = string.Empty;
        contentType = string.Empty;

        if (string.IsNullOrWhiteSpace(uiRootDir) || string.IsNullOrWhiteSpace(requestUri))
        {
            return false;
        }

        foreach (var ch in requestUri)
        {
            if (char.IsControl(ch))
            {
                return false;
            }
        }

        var trimmed = requestUri.Trim();
        if (!TryExtractHttpOrigin(trimmed, out var origin) ||
            !string.Equals(origin, ProductionOrigin, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return false;
        }

        // Inspect raw path before System.Uri normalizes dot segments (/../) so traversal attempts fail closed.
        var rawPath = ExtractRawUriPath(trimmed);
        if (rawPath is null || !ValidateRawAndDecodedSegments(rawPath) || !ValidateRawAndDecodedSegments(uri.AbsolutePath))
        {
            return false;
        }

        var unescapedPath = Uri.UnescapeDataString(uri.AbsolutePath).TrimStart('/');
        if (string.IsNullOrEmpty(unescapedPath))
        {
            unescapedPath = "index.html";
        }

        var segments = unescapedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            segments = ["index.html"];
        }

        foreach (var segment in segments)
        {
            if (segment is "." or ".." ||
                segment.IndexOf('\\') >= 0 ||
                segment.IndexOf(':') >= 0 ||
                segment.IndexOf('\0') >= 0)
            {
                return false;
            }
        }

        string canonicalRoot;
        string candidate;
        try
        {
            canonicalRoot = Path.GetFullPath(uiRootDir)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var rootCheckPath = canonicalRoot.Length == 2 && canonicalRoot[1] == ':'
                ? canonicalRoot + Path.DirectorySeparatorChar
                : canonicalRoot;
            var rootWithSep = canonicalRoot + Path.DirectorySeparatorChar;
            candidate = Path.GetFullPath(Path.Combine([canonicalRoot, .. segments]));

            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (!candidate.StartsWith(rootWithSep, comparison))
            {
                return false;
            }

            if (IsReparsePointOrLink(rootCheckPath))
            {
                return false;
            }

            var current = rootCheckPath;
            foreach (var segment in segments)
            {
                current = Path.Combine(current, segment);
                if (IsReparsePointOrLink(current))
                {
                    return false;
                }
            }
        }
        catch
        {
            return false;
        }

        var ext = Path.GetExtension(candidate);
        contentType = MimeTypes.TryGetValue(ext, out var mapped)
            ? mapped
            : "application/octet-stream";
        fullPath = candidate;
        return true;
    }

    /// <summary>
    /// Returns <c>true</c> when <paramref name="requestUri"/> targets the controlled workspace README image virtual path.
    /// </summary>
    public static bool IsWorkspaceReadmeImageRequestUri(string? requestUri)
        => !string.IsNullOrWhiteSpace(requestUri) &&
           Uri.TryCreate(requestUri.Trim(), UriKind.Absolute, out var uri) &&
           uri.AbsolutePath.StartsWith(WorkspaceImagePathPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves a local relative image referenced by a workspace README under <c>/__workspace/image/&lt;rel&gt;</c>.
    /// Enforces origin allowlist, strict segment traversal checks, image-only extension allowlist,
    /// and <see cref="SafePathResolver"/> L0 + L1 workspace boundary authorization.
    /// </summary>
    public static bool TryResolveWorkspaceReadmeImage(
        string? workspaceRoot,
        string? requestUri,
        SafePathResolver pathResolver,
        bool isDebugBuild,
        string? devUrl,
        out string fullPath,
        out string contentType,
        out int statusCode,
        out string? denialReason)
    {
        ArgumentNullException.ThrowIfNull(pathResolver);
        fullPath = string.Empty;
        contentType = string.Empty;
        statusCode = 403;
        denialReason = null;

        if (string.IsNullOrWhiteSpace(requestUri))
        {
            denialReason = "Request URI is required.";
            return false;
        }

        if (!IsOriginAllowed(requestUri, isDebugBuild, devUrl))
        {
            denialReason = "Workspace image request origin is not allowed.";
            return false;
        }

        var trimmed = requestUri.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            denialReason = "Invalid workspace image request URI.";
            return false;
        }

        var rawPath = ExtractRawUriPath(trimmed);
        if (rawPath is null || !ValidateRawAndDecodedSegments(rawPath) || !ValidateRawAndDecodedSegments(uri.AbsolutePath))
        {
            denialReason = "Workspace image URI contains forbidden path traversal or control characters.";
            return false;
        }

        if (!uri.AbsolutePath.StartsWith(WorkspaceImagePathPrefix, StringComparison.OrdinalIgnoreCase))
        {
            denialReason = "URI does not target the workspace image virtual path.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
        {
            denialReason = "No active workspace directory is open.";
            return false;
        }

        var rawRelative = uri.AbsolutePath[WorkspaceImagePathPrefix.Length..];
        string unescapedRelative;
        try
        {
            unescapedRelative = Uri.UnescapeDataString(rawRelative).TrimStart('/');
        }
        catch
        {
            denialReason = "Malformed escape sequence in workspace image path.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(unescapedRelative) ||
            unescapedRelative.StartsWith("~", StringComparison.Ordinal))
        {
            denialReason = "Relative workspace image path is required.";
            return false;
        }

        var segments = unescapedRelative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            denialReason = "Workspace image path is empty.";
            return false;
        }

        foreach (var segment in segments)
        {
            if (IsUnsafeSegment(segment))
            {
                denialReason = "Workspace image path contains an unsafe segment.";
                return false;
            }
        }

        var ext = Path.GetExtension(segments[^1]);
        if (string.IsNullOrEmpty(ext) || !AllowedReadmeImageExtensions.Contains(ext))
        {
            denialReason = $"File extension '{ext}' is not an allowed workspace README image format.";
            return false;
        }

        var combinedCandidate = Path.Combine([workspaceRoot, .. segments]);
        var resolved = pathResolver.ResolveAndClassify(combinedCandidate, workspaceRoot);
        if (resolved.IsL0Forbidden || resolved.IsUnresolvableReparsePoint || resolved.Zone != PathZone.L1Workspace)
        {
            denialReason = resolved.ForbiddenReason ??
                           $"Workspace image path '{unescapedRelative}' is outside the authorized L1 workspace boundary.";
            return false;
        }

        if (!File.Exists(resolved.CanonicalPath))
        {
            statusCode = 404;
            denialReason = $"Workspace image '{unescapedRelative}' was not found.";
            return false;
        }

        fullPath = resolved.CanonicalPath;
        contentType = MimeTypes.TryGetValue(ext, out var mapped)
            ? mapped
            : "application/octet-stream";
        statusCode = 200;
        return true;
    }

    /// <summary>
    /// Validates whether <paramref name="rawUri"/> belongs to the exact allowed production virtual-host origin
    /// or (in Debug builds only) the configured dev-server origin.
    /// </summary>
    public static bool IsOriginAllowed(string? rawUri, bool isDebugBuild, string? devUrl)
    {
        if (!TryExtractHttpOrigin(rawUri, out var origin))
        {
            return false;
        }

        if (string.Equals(origin, ProductionOrigin, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var allowedDevOrigin = ResolveAllowedDevOrigin(devUrl, isDebugBuild);
        return allowedDevOrigin is not null &&
               string.Equals(origin, allowedDevOrigin, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryExtractHttpOrigin(string? rawUri, out string origin)
    {
        origin = string.Empty;
        if (string.IsNullOrWhiteSpace(rawUri))
        {
            return false;
        }

        foreach (var ch in rawUri)
        {
            if (char.IsControl(ch))
            {
                return false;
            }
        }

        var trimmed = rawUri.Trim();
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (uri.IsFile || uri.IsUnc || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            return false;
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        var host = uri.IdnHost.ToLowerInvariant();
        origin = uri.IsDefaultPort ? $"{scheme}://{host}" : $"{scheme}://{host}:{uri.Port}";
        return true;
    }

    private static string? ExtractRawUriPath(string trimmedUri)
    {
        var schemeSep = trimmedUri.IndexOf("://", StringComparison.Ordinal);
        if (schemeSep < 0)
        {
            return null;
        }

        var afterScheme = schemeSep + 3;
        var pathStart = trimmedUri.IndexOfAny(['/', '?', '#'], afterScheme);
        if (pathStart < 0 || trimmedUri[pathStart] is '?' or '#')
        {
            return "/";
        }

        var queryOrFrag = trimmedUri.IndexOfAny(['?', '#'], pathStart);
        return queryOrFrag < 0 ? trimmedUri[pathStart..] : trimmedUri[pathStart..queryOrFrag];
    }

    private static bool ValidateRawAndDecodedSegments(string path)
    {
        if (path.IndexOf('\\') >= 0 || path.IndexOf(':') >= 0 || path.IndexOf('\0') >= 0)
        {
            return false;
        }

        foreach (var rawSeg in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (rawSeg is "." or "..")
            {
                return false;
            }

            string decodedOnce;
            string decodedTwice;
            try
            {
                decodedOnce = Uri.UnescapeDataString(rawSeg);
                decodedTwice = Uri.UnescapeDataString(decodedOnce);
            }
            catch
            {
                return false;
            }

            if (IsUnsafeSegment(decodedOnce) || IsUnsafeSegment(decodedTwice))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsReparsePointOrLink(string path)
    {
        var existsAsDir = Directory.Exists(path);
        var existsAsFile = !existsAsDir && File.Exists(path);
        if (existsAsDir || existsAsFile)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }

            FileSystemInfo fsi = existsAsDir ? new DirectoryInfo(path) : new FileInfo(path);
            if (!string.IsNullOrEmpty(fsi.LinkTarget) ||
                fsi.ResolveLinkTarget(returnFinalTarget: true) is not null)
            {
                return true;
            }

            return false;
        }

        // Catch dangling/broken reparse points where Exists() returns false.
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static bool IsUnsafeSegment(string segment)
        => segment is "." or ".." ||
           segment.IndexOf('/') >= 0 ||
           segment.IndexOf('\\') >= 0 ||
           segment.IndexOf(':') >= 0 ||
           segment.IndexOf('\0') >= 0;
}
