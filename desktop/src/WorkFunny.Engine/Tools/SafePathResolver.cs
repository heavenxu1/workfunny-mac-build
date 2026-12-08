using System.Net;
using System.Runtime.InteropServices;
using WorkFunny.Contracts.Dto;

namespace WorkFunny.Engine.Tools;

public enum PathZone
{
    L0Forbidden = 0,
    L1Workspace = 1,
    L2OfficeCommon = 2,
    L3External = 3
}

public sealed record SafePathResolverOptions
{
    public string? UserProfileDir { get; init; }
    public string? AppDataDir { get; init; }
    public string? LocalAppDataDir { get; init; }
    public string? WindowsDir { get; init; }
    public string? DesktopDir { get; init; }
    public string? DownloadsDir { get; init; }
    public string? DocumentsDir { get; init; }
    public IReadOnlyList<string>? ExtraBrowserCredentialRoots { get; init; }
    internal Func<string, uint?>? ReparseTagResolverForTests { get; init; }

    public static SafePathResolverOptions CreateDefault()
    {
        var userProfile = SafeGetFolderPath(Environment.SpecialFolder.UserProfile);
        return new SafePathResolverOptions
        {
            UserProfileDir = userProfile,
            AppDataDir = SafeGetFolderPath(Environment.SpecialFolder.ApplicationData),
            LocalAppDataDir = SafeGetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            WindowsDir = SafeGetFolderPath(Environment.SpecialFolder.Windows),
            DesktopDir = SafeGetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            DocumentsDir = SafeGetFolderPath(Environment.SpecialFolder.MyDocuments),
            DownloadsDir = string.IsNullOrWhiteSpace(userProfile) ? null : Path.Combine(userProfile, "Downloads")
        };
    }

    private static string? SafeGetFolderPath(Environment.SpecialFolder folder)
    {
        try
        {
            var p = Environment.GetFolderPath(folder);
            return string.IsNullOrWhiteSpace(p) ? null : p;
        }
        catch
        {
            return null;
        }
    }
}

public sealed record ResolvedPathInfo(
    string RawPath,
    string CanonicalPath,
    PathZone Zone,
    bool IsSymlinkOrJunction,
    bool IsL0Forbidden,
    string? ForbiddenReason = null,
    bool IsUnresolvableReparsePoint = false);

public sealed record SafePathAccessResult(
    ResolvedPathInfo PathInfo,
    PermissionDecision Decision,
    string? Reason = null,
    bool AuthorizedByGesture = false,
    bool AuthorizedBySessionOfficeDir = false);

/// <summary>
/// Resolves NTFS symlinks and junctions segment-by-segment (including non-existent leaf paths under
/// linked directories), enforces the L0 absolute forbidden zone, and classifies paths into L0/L1/L2/L3.
/// </summary>
public sealed class SafePathResolver
{
    private const int MaxReparseResolutions = 32;
    internal const uint IoReparseTagMountPoint = 0xA0000003;
    internal const uint IoReparseTagSymlink = 0xA000000C;
    private const uint FileAttributeReparsePoint = 0x0400;

    private static readonly string[] PosixForbiddenSystemDirs =
    [
        "/etc",
        "/private/etc",
        "/System",
        "/Library/Keychains",
        "/proc",
        "/sys"
    ];

    private static readonly HashSet<string> AllowedEnvSampleNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".env.example",
        ".env.sample",
        ".env.template"
    };

    private static readonly HashSet<string> ForbiddenPrivateKeyExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pem",
        ".key",
        ".pfx",
        ".p12"
    };

    private static readonly HashSet<string> ForbiddenPrivateKeyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "id_rsa",
        "id_ed25519",
        "id_ecdsa",
        "id_dsa"
    };

    private static readonly HashSet<string> BrowserCredentialFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Login Data",
        "Login Data For Account",
        "Cookies",
        "Local State",
        "Web Data",
        "logins.json",
        "key4.db",
        "cookies.sqlite"
    };

    private static readonly string[] BrowserProfileSubpathMarkers =
    [
        @"\Google\Chrome\User Data\",
        @"\Microsoft\Edge\User Data\",
        @"\Mozilla\Firefox\Profiles\",
        @"\BraveSoftware\Brave-Browser\User Data\",
        @"\Chromium\User Data\",
        @"/Google/Chrome/User Data/",
        @"/Microsoft/Edge/User Data/",
        @"/Mozilla/Firefox/Profiles/",
        @"/BraveSoftware/Brave-Browser/User Data/",
        @"/Chromium/User Data/"
    ];

    private readonly SafePathResolverOptions _options;
    private readonly string? _userProfile;
    private readonly string? _sshDir;
    private readonly string? _awsDir;
    private readonly string? _appDataWorkFunnyDir;
    private readonly string? _localAppDataWorkFunnyDir;
    private readonly string? _windowsDir;
    private readonly IReadOnlyList<string> _l2OfficeDirs;
    private readonly IReadOnlyList<string> _browserRoots;

    public SafePathResolver(SafePathResolverOptions? options = null)
    {
        _options = options ?? SafePathResolverOptions.CreateDefault();
        _userProfile = NormalizeOptionalRoot(_options.UserProfileDir);
        _sshDir = string.IsNullOrWhiteSpace(_userProfile) ? null : NormalizeOptionalRoot(Path.Combine(_userProfile, ".ssh"));
        _awsDir = string.IsNullOrWhiteSpace(_userProfile) ? null : NormalizeOptionalRoot(Path.Combine(_userProfile, ".aws"));

        var appData = NormalizeOptionalRoot(_options.AppDataDir);
        var localAppData = NormalizeOptionalRoot(_options.LocalAppDataDir);
        _appDataWorkFunnyDir = string.IsNullOrWhiteSpace(appData) ? null : NormalizeOptionalRoot(Path.Combine(appData, "WorkFunny"));
        _localAppDataWorkFunnyDir = string.IsNullOrWhiteSpace(localAppData) ? null : NormalizeOptionalRoot(Path.Combine(localAppData, "WorkFunny"));
        _windowsDir = NormalizeOptionalRoot(_options.WindowsDir) ?? (OperatingSystem.IsWindows() ? @"C:\Windows" : null);

        var l2 = new List<string>();
        AddIfPresent(l2, _options.DesktopDir);
        AddIfPresent(l2, _options.DownloadsDir);
        AddIfPresent(l2, _options.DocumentsDir);
        _l2OfficeDirs = l2;

        var browserRoots = new List<string>();
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            AddIfPresent(browserRoots, Path.Combine(localAppData, "Google", "Chrome", "User Data"));
            AddIfPresent(browserRoots, Path.Combine(localAppData, "Microsoft", "Edge", "User Data"));
            AddIfPresent(browserRoots, Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "User Data"));
            AddIfPresent(browserRoots, Path.Combine(localAppData, "Chromium", "User Data"));
        }

        if (!string.IsNullOrWhiteSpace(appData))
        {
            AddIfPresent(browserRoots, Path.Combine(appData, "Mozilla", "Firefox", "Profiles"));
        }

        if (_options.ExtraBrowserCredentialRoots is not null)
        {
            foreach (var extra in _options.ExtraBrowserCredentialRoots)
            {
                AddIfPresent(browserRoots, extra);
            }
        }

        _browserRoots = browserRoots;
    }

    public ResolvedPathInfo ResolveAndClassify(string rawPath, string? workspaceRoot = null)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return new ResolvedPathInfo(
                rawPath ?? string.Empty,
                string.Empty,
                PathZone.L0Forbidden,
                IsSymlinkOrJunction: false,
                IsL0Forbidden: true,
                ForbiddenReason: "Empty or whitespace path is forbidden.");
        }

        if (rawPath.IndexOf('\0') >= 0)
        {
            return new ResolvedPathInfo(
                rawPath,
                string.Empty,
                PathZone.L0Forbidden,
                IsSymlinkOrJunction: false,
                IsL0Forbidden: true,
                ForbiddenReason: "Path contains invalid null byte.");
        }

        var trimmed = rawPath.Trim();
        var strippedInput = StripDevicePrefix(trimmed);
        if (TryGetLoopbackUncForbiddenReason(strippedInput, out var loopbackReason, out var mappedLocal))
        {
            return new ResolvedPathInfo(
                rawPath,
                mappedLocal ?? strippedInput,
                PathZone.L0Forbidden,
                IsSymlinkOrJunction: false,
                IsL0Forbidden: true,
                ForbiddenReason: loopbackReason);
        }

        if (HasNtfsAlternateDataStream(trimmed))
        {
            return new ResolvedPathInfo(
                rawPath,
                trimmed,
                PathZone.L0Forbidden,
                IsSymlinkOrJunction: false,
                IsL0Forbidden: true,
                ForbiddenReason: $"NTFS Alternate Data Stream syntax is forbidden in path '{rawPath}'.");
        }

        string candidate;
        try
        {
            var expanded = trimmed;
            if (expanded == "~" || expanded.StartsWith("~/", StringComparison.Ordinal) || expanded.StartsWith("~\\", StringComparison.Ordinal))
            {
                var home = _userProfile;
                if (string.IsNullOrWhiteSpace(home))
                {
                    return new ResolvedPathInfo(
                        rawPath,
                        trimmed,
                        PathZone.L0Forbidden,
                        IsSymlinkOrJunction: false,
                        IsL0Forbidden: true,
                        ForbiddenReason: $"Cannot safely resolve tilde path '{rawPath}' without a configured user profile directory.");
                }

                expanded = expanded.Length == 1
                    ? home
                    : Path.Combine(home, expanded[2..].Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar));
            }

            if (Path.IsPathRooted(expanded))
            {
                candidate = StripDevicePrefix(Path.GetFullPath(expanded));
            }
            else if (!string.IsNullOrWhiteSpace(workspaceRoot))
            {
                var baseDir = StripDevicePrefix(Path.GetFullPath(workspaceRoot));
                candidate = StripDevicePrefix(Path.GetFullPath(Path.Combine(baseDir, expanded)));
            }
            else
            {
                candidate = StripDevicePrefix(Path.GetFullPath(expanded));
            }
        }
        catch (Exception ex)
        {
            return new ResolvedPathInfo(
                rawPath,
                trimmed,
                PathZone.L0Forbidden,
                IsSymlinkOrJunction: false,
                IsL0Forbidden: true,
                ForbiddenReason: $"Invalid path '{rawPath}': {ex.Message}");
        }

        var canonical = CanonicalizeWithReparseWalking(
            candidate,
            out var isSymlinkOrJunction,
            out var unresolvableReparse,
            out var reparseError,
            _options.ReparseTagResolverForTests);

        if (unresolvableReparse)
        {
            return new ResolvedPathInfo(
                rawPath,
                canonical,
                PathZone.L0Forbidden,
                IsSymlinkOrJunction: true,
                IsL0Forbidden: true,
                ForbiddenReason: reparseError ?? $"Unresolvable symlink/junction at '{rawPath}'.",
                IsUnresolvableReparsePoint: true);
        }

        if (TryGetL0ForbiddenReason(canonical, out var l0Reason))
        {
            return new ResolvedPathInfo(
                rawPath,
                canonical,
                PathZone.L0Forbidden,
                isSymlinkOrJunction,
                IsL0Forbidden: true,
                ForbiddenReason: l0Reason);
        }

        var canonicalWorkspace = string.IsNullOrWhiteSpace(workspaceRoot)
            ? null
            : CanonicalizeWorkspaceRoot(workspaceRoot);

        if (!string.IsNullOrWhiteSpace(canonicalWorkspace) &&
            PermissionGuard.IsInsideDirectory(canonicalWorkspace, canonical))
        {
            return new ResolvedPathInfo(
                rawPath,
                canonical,
                PathZone.L1Workspace,
                isSymlinkOrJunction,
                IsL0Forbidden: false);
        }

        foreach (var l2Dir in _l2OfficeDirs)
        {
            if (PermissionGuard.IsInsideDirectory(l2Dir, canonical))
            {
                return new ResolvedPathInfo(
                    rawPath,
                    canonical,
                    PathZone.L2OfficeCommon,
                    isSymlinkOrJunction,
                    IsL0Forbidden: false);
            }
        }

        return new ResolvedPathInfo(
            rawPath,
            canonical,
            PathZone.L3External,
            isSymlinkOrJunction,
            IsL0Forbidden: false);
    }

    public SafePathAccessResult CheckAccess(
        string rawPath,
        string? workspaceRoot,
        bool isWrite,
        TurnSecurityContext? securityContext = null,
        string permissionMode = PermissionModes.Default)
    {
        var normalizedMode = PermissionModes.Normalize(permissionMode);
        var info = ResolveAndClassify(rawPath, workspaceRoot);

        if (info.IsL0Forbidden || info.Zone == PathZone.L0Forbidden)
        {
            return new SafePathAccessResult(
                info,
                PermissionDecision.Denied,
                info.ForbiddenReason ?? $"Path '{info.CanonicalPath}' is in the L0 forbidden zone.");
        }

        if (isWrite && normalizedMode is PermissionModes.Plan or PermissionModes.ReadOnly)
        {
            return new SafePathAccessResult(
                info,
                PermissionDecision.Denied,
                $"{normalizedMode} mode does not allow modifying files.");
        }

        if (info.Zone == PathZone.L1Workspace)
        {
            return new SafePathAccessResult(info, PermissionDecision.Allowed);
        }

        if (!isWrite && securityContext is not null)
        {
            if (securityContext.IsGestureAuthorizedReadPath(info.CanonicalPath))
            {
                return new SafePathAccessResult(
                    info,
                    PermissionDecision.Allowed,
                    "Allowed by explicit user gesture read authorization for this turn.",
                    AuthorizedByGesture: true);
            }

            if (securityContext.IsSessionAllowedReadPath(info.CanonicalPath))
            {
                return new SafePathAccessResult(
                    info,
                    PermissionDecision.Allowed,
                    "Allowed by session-attached read-only external file path.");
            }

            if (info.Zone == PathZone.L2OfficeCommon &&
                securityContext.IsInSessionOfficeReadDir(info.CanonicalPath))
            {
                return new SafePathAccessResult(
                    info,
                    PermissionDecision.Allowed,
                    "Allowed by session-authorized L2 office read-only directory.",
                    AuthorizedBySessionOfficeDir: true);
            }
        }

        if (normalizedMode == PermissionModes.DontAsk)
        {
            return new SafePathAccessResult(
                info,
                PermissionDecision.Denied,
                $"DontAsk mode blocks {(isWrite ? "writing" : "reading")} path outside active workspace ({info.Zone}): '{info.CanonicalPath}'.");
        }

        var zoneLabel = info.Zone == PathZone.L2OfficeCommon ? "office common directory" : "external path";
        return new SafePathAccessResult(
            info,
            PermissionDecision.NeedsConfirmation,
            $"{(isWrite ? "Modifying" : "Reading")} {zoneLabel} '{info.CanonicalPath}' requires confirmation.");
    }

    public bool TryGetL0ForbiddenReason(string canonicalPath, out string reason)
    {
        reason = string.Empty;
        if (string.IsNullOrWhiteSpace(canonicalPath))
        {
            reason = "Empty path is forbidden.";
            return true;
        }

        var normalized = StripDevicePrefix(canonicalPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (TryGetLoopbackUncForbiddenReason(normalized, out var loopbackReason, out _))
        {
            reason = loopbackReason;
            return true;
        }

        if (!string.IsNullOrWhiteSpace(_sshDir) && PermissionGuard.IsInsideDirectory(_sshDir, normalized))
        {
            reason = $"L0 Forbidden Zone: SSH directory '{_sshDir}' is strictly blocked.";
            return true;
        }

        if (!string.IsNullOrWhiteSpace(_awsDir) && PermissionGuard.IsInsideDirectory(_awsDir, normalized))
        {
            reason = $"L0 Forbidden Zone: AWS credentials directory '{_awsDir}' is strictly blocked.";
            return true;
        }

        if (!string.IsNullOrWhiteSpace(_appDataWorkFunnyDir) &&
            PermissionGuard.IsInsideDirectory(_appDataWorkFunnyDir, normalized))
        {
            reason = $"L0 Forbidden Zone: WorkFunny AppData directory '{_appDataWorkFunnyDir}' is strictly blocked.";
            return true;
        }

        if (!string.IsNullOrWhiteSpace(_localAppDataWorkFunnyDir) &&
            PermissionGuard.IsInsideDirectory(_localAppDataWorkFunnyDir, normalized))
        {
            reason = $"L0 Forbidden Zone: WorkFunny LocalAppData directory '{_localAppDataWorkFunnyDir}' is strictly blocked.";
            return true;
        }

        if (!string.IsNullOrWhiteSpace(_windowsDir) &&
            PermissionGuard.IsInsideDirectory(_windowsDir, normalized))
        {
            reason = $"L0 Forbidden Zone: Windows system directory '{_windowsDir}' is strictly blocked.";
            return true;
        }

        if (!OperatingSystem.IsWindows())
        {
            foreach (var posixSystemDir in PosixForbiddenSystemDirs)
            {
                if (PermissionGuard.IsInsideDirectory(posixSystemDir, normalized))
                {
                    reason = $"L0 Forbidden Zone: POSIX/macOS system directory '{posixSystemDir}' is strictly blocked.";
                    return true;
                }
            }
        }

        if (IsBrowserCredentialPath(normalized))
        {
            reason = $"L0 Forbidden Zone: browser credential store '{normalized}' is strictly blocked.";
            return true;
        }

        // Check filename / extension rules (strip Windows trailing dots/spaces to defeat bypasses like '.env.').
        var rawFileName = Path.GetFileName(normalized);
        var cleanFileName = rawFileName.TrimEnd('.', ' ');
        if (!string.IsNullOrEmpty(cleanFileName))
        {
            if (string.Equals(cleanFileName, ".env", StringComparison.OrdinalIgnoreCase))
            {
                reason = $"L0 Forbidden Zone: secret environment file '{rawFileName}' is strictly blocked.";
                return true;
            }

            if (cleanFileName.StartsWith(".env.", StringComparison.OrdinalIgnoreCase) &&
                !AllowedEnvSampleNames.Contains(cleanFileName))
            {
                reason = $"L0 Forbidden Zone: environment file '{rawFileName}' is strictly blocked (only .env.example/.env.sample/.env.template are allowed).";
                return true;
            }

            if (ForbiddenPrivateKeyNames.Contains(cleanFileName))
            {
                reason = $"L0 Forbidden Zone: private key file '{rawFileName}' is strictly blocked.";
                return true;
            }

            var ext = Path.GetExtension(cleanFileName);
            if (!string.IsNullOrEmpty(ext) && ForbiddenPrivateKeyExtensions.Contains(ext))
            {
                reason = $"L0 Forbidden Zone: certificate/private key extension '{ext}' on '{rawFileName}' is strictly blocked.";
                return true;
            }
        }

        return false;
    }

    private bool IsBrowserCredentialPath(string normalizedPath)
    {
        var fileName = Path.GetFileName(normalizedPath).TrimEnd('.', ' ');
        var baseName = StripSqliteSidecarSuffix(fileName);
        if (!BrowserCredentialFileNames.Contains(fileName) &&
            !BrowserCredentialFileNames.Contains(baseName))
        {
            return false;
        }

        foreach (var root in _browserRoots)
        {
            if (PermissionGuard.IsInsideDirectory(root, normalizedPath))
            {
                return true;
            }
        }

        foreach (var marker in BrowserProfileSubpathMarkers)
        {
            if (normalizedPath.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string StripSqliteSidecarSuffix(string fileName)
    {
        foreach (var suffix in new[] { "-wal", "-journal", "-shm" })
        {
            if (fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && fileName.Length > suffix.Length)
            {
                return fileName[..^suffix.Length];
            }
        }

        return fileName;
    }

    private static bool TryGetLoopbackUncForbiddenReason(
        string path,
        out string reason,
        out string? mappedLocalPath)
    {
        reason = string.Empty;
        mappedLocalPath = null;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var normalized = StripDevicePrefix(path.Trim()).Replace('/', '\\');
        if (!normalized.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return false;
        }

        var withoutPrefix = normalized[2..];
        var serverEnd = withoutPrefix.IndexOf('\\');
        var server = serverEnd >= 0 ? withoutPrefix[..serverEnd] : withoutPrefix;
        if (!IsLoopbackHost(server))
        {
            return false;
        }

        if (serverEnd >= 0)
        {
            var afterServer = withoutPrefix[(serverEnd + 1)..];
            var shareEnd = afterServer.IndexOf('\\');
            var share = shareEnd >= 0 ? afterServer[..shareEnd] : afterServer;
            if (share.Length == 2 && char.IsLetter(share[0]) && share[1] == '$')
            {
                var rest = shareEnd >= 0 ? afterServer[(shareEnd + 1)..] : string.Empty;
                mappedLocalPath = string.IsNullOrEmpty(rest)
                    ? $"{char.ToUpperInvariant(share[0])}:\\"
                    : $"{char.ToUpperInvariant(share[0])}:\\{rest}";
            }
        }

        reason = $"L0 Forbidden Zone: local loopback UNC/admin share '{path}' is strictly blocked.";
        return true;
    }

    private static bool IsLoopbackHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var clean = host.Trim().Trim('[', ']').TrimEnd('.');
        if (string.Equals(clean, "localhost", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(clean, "0--1.ipv6-literal.net", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(clean, "--1.ipv6-literal.net", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (IPAddress.TryParse(clean, out var ip))
        {
            return IPAddress.IsLoopback(ip);
        }

        return false;
    }

    private string CanonicalizeWorkspaceRoot(string workspaceRoot)
    {
        try
        {
            var full = StripDevicePrefix(Path.GetFullPath(workspaceRoot));
            return CanonicalizeWithReparseWalking(full, out _, out var unresolvable, out _, _options.ReparseTagResolverForTests)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) is var resolved && !unresolvable
                ? resolved
                : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return workspaceRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    private static string CanonicalizeWithReparseWalking(
        string fullPath,
        out bool sawReparsePoint,
        out bool unresolvableReparse,
        out string? reparseError,
        Func<string, uint?>? reparseTagResolver = null)
    {
        sawReparsePoint = false;
        unresolvableReparse = false;
        reparseError = null;

        var clean = StripDevicePrefix(fullPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (string.IsNullOrEmpty(clean))
        {
            return fullPath;
        }

        var root = Path.GetPathRoot(clean);
        if (string.IsNullOrEmpty(root))
        {
            return clean;
        }

        var remainder = clean[root.Length..];
        var queue = new Queue<string>(
            remainder.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries));

        var current = root;
        var reparseResolutions = 0;

        while (queue.Count > 0)
        {
            var part = queue.Dequeue();
            if (part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                var parent = Path.GetDirectoryName(current.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (!string.IsNullOrEmpty(parent))
                {
                    current = parent;
                }
                continue;
            }

            var next = Path.Combine(current, part);
            if (TryResolveReparseTarget(next, out var isReparse, out var resolvedTarget, out var error, reparseTagResolver))
            {
                if (isReparse)
                {
                    sawReparsePoint = true;
                    reparseResolutions++;
                    if (reparseResolutions > MaxReparseResolutions)
                    {
                        unresolvableReparse = true;
                        reparseError = $"Exceeded maximum symlink/junction resolution depth ({MaxReparseResolutions}) at '{next}'.";
                        return next;
                    }

                    if (resolvedTarget is null)
                    {
                        unresolvableReparse = true;
                        reparseError = error ?? $"Unresolvable symlink/junction at '{next}'.";
                        return next;
                    }

                    // Re-walk the resolved target from its root + remaining segments so nested symlinks are caught too.
                    var targetClean = StripDevicePrefix(Path.GetFullPath(resolvedTarget))
                        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    var targetRoot = Path.GetPathRoot(targetClean);
                    if (string.IsNullOrEmpty(targetRoot))
                    {
                        current = targetClean;
                    }
                    else
                    {
                        var remainingParts = queue.ToArray();
                        queue.Clear();
                        var targetParts = targetClean[targetRoot.Length..]
                            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
                        foreach (var tp in targetParts)
                        {
                            queue.Enqueue(tp);
                        }
                        foreach (var rp in remainingParts)
                        {
                            queue.Enqueue(rp);
                        }
                        current = targetRoot;
                    }

                    continue;
                }
            }
            else if (error is not null)
            {
                sawReparsePoint = true;
                unresolvableReparse = true;
                reparseError = error;
                return next;
            }

            current = next;
        }

        return StripDevicePrefix(Path.GetFullPath(current))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    internal static bool IsLinkReparsePoint(string? linkTarget, uint? win32ReparseTag)
        => !string.IsNullOrEmpty(linkTarget) ||
           win32ReparseTag is IoReparseTagSymlink or IoReparseTagMountPoint;

    internal static bool IsSymlinkOrJunctionPath(string path, Func<string, uint?>? reparseTagResolver = null)
    {
        try
        {
            FileSystemInfo? fsi = Directory.Exists(path)
                ? new DirectoryInfo(path)
                : File.Exists(path)
                    ? new FileInfo(path)
                    : HasReparsePointAttribute(path)
                        ? new DirectoryInfo(path)
                        : null;

            if (fsi is null)
            {
                return false;
            }

            if (!string.IsNullOrEmpty(fsi.LinkTarget))
            {
                return true;
            }

            if ((fsi.Attributes & FileAttributes.ReparsePoint) == 0)
            {
                return false;
            }

            var tag = (reparseTagResolver ?? TryGetWin32ReparseTag)(path);
            return IsLinkReparsePoint(fsi.LinkTarget, tag);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryResolveReparseTarget(
        string candidatePath,
        out bool isReparsePoint,
        out string? resolvedTarget,
        out string? error,
        Func<string, uint?>? reparseTagResolver = null)
    {
        isReparsePoint = false;
        resolvedTarget = null;
        error = null;

        FileSystemInfo? fsi = null;
        if (Directory.Exists(candidatePath))
        {
            fsi = new DirectoryInfo(candidatePath);
        }
        else if (File.Exists(candidatePath))
        {
            fsi = new FileInfo(candidatePath);
        }
        else if (HasReparsePointAttribute(candidatePath))
        {
            // Broken/dangling symlink or junction whose target does not yet exist.
            fsi = new DirectoryInfo(candidatePath);
        }

        if (fsi is null)
        {
            return true;
        }

        string? linkTarget;
        bool hasReparseAttr;
        uint? injectedTag = reparseTagResolver?.Invoke(candidatePath);
        try
        {
            linkTarget = fsi.LinkTarget;
            hasReparseAttr = (fsi.Attributes & FileAttributes.ReparsePoint) != 0 ||
                             linkTarget is not null ||
                             injectedTag is not null;
        }
        catch
        {
            linkTarget = null;
            hasReparseAttr = HasReparsePointAttribute(candidatePath) || injectedTag is not null;
        }

        if (!hasReparseAttr)
        {
            return true;
        }

        // Only treat real symlinks/junctions (LinkTarget != null or IO_REPARSE_TAG_SYMLINK / IO_REPARSE_TAG_MOUNT_POINT)
        // as reparse links; allow OneDrive Cloud Files (IO_REPARSE_TAG_CLOUD*) and non-link placeholders through normally.
        uint? win32Tag = injectedTag;
        if (string.IsNullOrEmpty(linkTarget))
        {
            win32Tag ??= TryGetWin32ReparseTag(candidatePath);
            if (!IsLinkReparsePoint(linkTarget, win32Tag))
            {
                return true;
            }
        }

        isReparsePoint = true;

        try
        {
            var finalTarget = fsi.ResolveLinkTarget(returnFinalTarget: true);
            if (finalTarget is not null)
            {
                resolvedTarget = StripDevicePrefix(Path.GetFullPath(finalTarget.FullName));
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Fall through to LinkTarget check before failing closed.
            error = $"Failed to resolve symlink/junction '{candidatePath}': {ex.Message}";
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(linkTarget))
            {
                var rawTarget = StripDevicePrefix(linkTarget);
                if (Path.IsPathRooted(rawTarget))
                {
                    resolvedTarget = Path.GetFullPath(rawTarget);
                }
                else
                {
                    var parentDir = Path.GetDirectoryName(candidatePath) ?? string.Empty;
                    resolvedTarget = Path.GetFullPath(Path.Combine(parentDir, rawTarget));
                }

                error = null;
                return true;
            }
        }
        catch (Exception ex)
        {
            error = $"Failed to inspect LinkTarget for '{candidatePath}': {ex.Message}";
            return false;
        }

        error ??= $"Unresolvable symlink/junction reparse point detected at '{candidatePath}' (tag=0x{win32Tag ?? 0:X8}).";
        return false;
    }

    private static uint? TryGetWin32ReparseTag(string path)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length == 0 || (trimmed.Length == 2 && trimmed[1] == ':'))
        {
            return null;
        }

        var handle = FindFirstFileW(trimmed, out var findData);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1))
        {
            return null;
        }

        try
        {
            if ((findData.dwFileAttributes & FileAttributeReparsePoint) != 0)
            {
                return findData.dwReserved0;
            }

            return null;
        }
        finally
        {
            FindClose(handle);
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "FindFirstFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstFileW(string lpFileName, out Win32FindData lpFindFileData);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr hFindFile);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Win32FindData
    {
        public uint dwFileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint dwReserved0;
        public uint dwReserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string cFileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
        public string cAlternateFileName;
    }

    private static bool HasReparsePointAttribute(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasNtfsAlternateDataStream(string path)
    {
        var stripped = StripDevicePrefix(path);
        var searchStart = stripped.Length >= 2 && char.IsLetter(stripped[0]) && stripped[1] == ':' ? 2 : 0;
        return stripped.IndexOf(':', searchStart) >= 0;
    }

    private string? NormalizeOptionalRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var full = StripDevicePrefix(Path.GetFullPath(path.Trim()));
            return CanonicalizeWithReparseWalking(full, out _, out var unresolvable, out _)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) is var resolved && !unresolvable
                ? resolved
                : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    private static void AddIfPresent(List<string> list, string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
        {
            return;
        }

        try
        {
            var full = StripDevicePrefix(Path.GetFullPath(dir.Trim()))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!list.Contains(full, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(full);
            }
        }
        catch
        {
            // Ignore malformed optional folder config.
        }
    }

    internal static string StripDevicePrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + path[@"\\?\UNC\".Length..];
        }

        if (path.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(@"\??\", StringComparison.OrdinalIgnoreCase))
        {
            return path[4..];
        }

        return path;
    }
}
