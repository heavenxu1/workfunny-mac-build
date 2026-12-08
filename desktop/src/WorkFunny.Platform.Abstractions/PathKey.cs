using System.Diagnostics.CodeAnalysis;

namespace WorkFunny.Platform.Abstractions;

/// <summary>
/// Canonical filesystem path representation and normalization helpers.
/// Resolves symlink/junction reparse segments (including non-existent leaf paths),
/// strips Win32 device prefixes, trims trailing separators while preserving roots,
/// and applies OS-appropriate case comparison semantics.
/// </summary>
public readonly struct PathKey : IEquatable<PathKey>
{
    private const int MaxReparseResolutions = 32;

    public PathKey(string path)
    {
        Value = Normalize(path);
    }

    public string Value { get; }

    public string NormalizedKey => NormalizeForCompare(Value);

    public static StringComparer EqualityComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static StringComparison Comparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static PathKey From(string path) => new(path);

    public static string Normalize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var trimmed = path.Trim();
        if (trimmed.IndexOf('\0') >= 0)
        {
            throw new ArgumentException("Path cannot contain null characters.", nameof(path));
        }

        var stripped = StripDevicePrefix(trimmed);
        var fullPath = StripDevicePrefix(Path.GetFullPath(stripped));
        var resolved = ResolveReparseSegments(fullPath);
        var normalized = TrimTrailingSeparatorsPreservingRoot(StripDevicePrefix(Path.GetFullPath(resolved)));

        if (OperatingSystem.IsWindows() &&
            normalized.Length >= 2 &&
            char.IsAsciiLetter(normalized[0]) &&
            normalized[1] == ':')
        {
            var upperDrive = char.ToUpperInvariant(normalized[0]);
            if (upperDrive != normalized[0])
            {
                normalized = string.Concat(upperDrive.ToString(), normalized.AsSpan(1));
            }
        }

        return normalized;
    }

    public static bool TryNormalize(string? path, out string normalizedPath)
    {
        normalizedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            normalizedPath = Normalize(path);
            return !string.IsNullOrEmpty(normalizedPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static string NormalizeForCompare(string path)
    {
        var normalized = Normalize(path);
        return OperatingSystem.IsWindows()
            ? normalized.ToLowerInvariant()
            : normalized;
    }

    public static bool Equals(string? left, string? right)
    {
        if (left is null && right is null)
        {
            return true;
        }

        if (!TryNormalize(left, out var normLeft) || !TryNormalize(right, out var normRight))
        {
            return false;
        }

        return string.Equals(normLeft, normRight, Comparison);
    }

    public static bool IsInsideDirectory(string baseDirectory, string candidatePath)
    {
        if (!TryNormalize(baseDirectory, out var normBase) || !TryNormalize(candidatePath, out var normCandidate))
        {
            return false;
        }

        if (string.Equals(normBase, normCandidate, Comparison))
        {
            return true;
        }

        var prefix = normBase.EndsWith(Path.DirectorySeparatorChar)
            ? normBase
            : normBase + Path.DirectorySeparatorChar;

        return normCandidate.StartsWith(prefix, Comparison);
    }

    public bool Equals(PathKey other)
        => string.Equals(Value, other.Value, Comparison);

    public override bool Equals([NotNullWhen(true)] object? obj)
        => obj is PathKey other && Equals(other);

    public override int GetHashCode()
        => Value is null ? 0 : EqualityComparer.GetHashCode(Value);

    public override string ToString()
        => Value ?? string.Empty;

    public static bool operator ==(PathKey left, PathKey right) => left.Equals(right);

    public static bool operator !=(PathKey left, PathKey right) => !left.Equals(right);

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

    private static string ResolveReparseSegments(string fullPath)
    {
        var clean = TrimTrailingSeparatorsPreservingRoot(fullPath);
        var root = Path.GetPathRoot(clean);
        if (string.IsNullOrEmpty(root))
        {
            return clean;
        }

        var remainder = clean.Length > root.Length ? clean[root.Length..] : string.Empty;
        if (string.IsNullOrEmpty(remainder))
        {
            return root;
        }

        var queue = new Queue<string>(
            remainder.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries));

        var current = root;
        var reparseResolutions = 0;

        while (queue.Count > 0)
        {
            var segment = queue.Dequeue();
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                var parent = Path.GetDirectoryName(TrimTrailingSeparatorsPreservingRoot(current));
                if (!string.IsNullOrEmpty(parent))
                {
                    current = parent;
                }
                continue;
            }

            var next = Path.Combine(current, segment);
            if (TryResolveSingleLinkTarget(next, out var resolvedTarget))
            {
                reparseResolutions++;
                if (reparseResolutions > MaxReparseResolutions)
                {
                    throw new IOException($"Exceeded maximum symlink/junction resolution depth ({MaxReparseResolutions}) at '{next}'.");
                }

                var targetClean = TrimTrailingSeparatorsPreservingRoot(StripDevicePrefix(Path.GetFullPath(resolvedTarget)));
                var targetRoot = Path.GetPathRoot(targetClean);
                if (string.IsNullOrEmpty(targetRoot))
                {
                    current = targetClean;
                }
                else
                {
                    var remaining = queue.ToArray();
                    queue.Clear();

                    if (targetClean.Length > targetRoot.Length)
                    {
                        var targetParts = targetClean[targetRoot.Length..]
                            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
                        foreach (var tp in targetParts)
                        {
                            queue.Enqueue(tp);
                        }
                    }

                    foreach (var rp in remaining)
                    {
                        queue.Enqueue(rp);
                    }

                    current = targetRoot;
                }

                continue;
            }

            current = next;
        }

        return current;
    }

    private static bool TryResolveSingleLinkTarget(string candidatePath, out string resolvedTarget)
    {
        resolvedTarget = string.Empty;

        try
        {
            FileSystemInfo? fsi = Directory.Exists(candidatePath)
                ? new DirectoryInfo(candidatePath)
                : File.Exists(candidatePath)
                    ? new FileInfo(candidatePath)
                    : null;

            if (fsi is null)
            {
                // Check for dangling symlink/junction whose target does not exist yet.
                try
                {
                    var attrs = File.GetAttributes(candidatePath);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        fsi = new DirectoryInfo(candidatePath);
                    }
                }
                catch
                {
                    return false;
                }
            }

            if (fsi is null)
            {
                return false;
            }

            if (string.IsNullOrEmpty(fsi.LinkTarget) && (fsi.Attributes & FileAttributes.ReparsePoint) == 0)
            {
                return false;
            }

            var targetInfo = fsi.ResolveLinkTarget(returnFinalTarget: true);
            if (targetInfo is not null)
            {
                resolvedTarget = targetInfo.FullName;
                return true;
            }

            if (!string.IsNullOrWhiteSpace(fsi.LinkTarget))
            {
                var rawTarget = StripDevicePrefix(fsi.LinkTarget);
                resolvedTarget = Path.IsPathRooted(rawTarget)
                    ? rawTarget
                    : Path.Combine(Path.GetDirectoryName(candidatePath) ?? string.Empty, rawTarget);
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return false;
    }

    private static string TrimTrailingSeparatorsPreservingRoot(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        var trimmed = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!string.IsNullOrEmpty(root) && trimmed.Length < root.Length)
        {
            return root;
        }

        return string.IsNullOrEmpty(trimmed) ? (root ?? fullPath) : trimmed;
    }
}

/// <summary>
/// Safe conversion helpers between canonical filesystem paths and LSP <c>file://</c> document URIs.
/// </summary>
public static class LspUri
{
    public static string FromPath(string path)
    {
        var normalized = PathKey.Normalize(path);
        return new Uri(normalized, UriKind.Absolute).AbsoluteUri;
    }

    public static bool TryToLocalPath(string? uri, out string localPath)
        => TryToLocalPath(uri, allowUnc: false, out localPath);

    public static bool TryToLocalPath(string? uri, bool allowUnc, out string localPath)
    {
        localPath = string.Empty;
        if (string.IsNullOrWhiteSpace(uri))
        {
            return false;
        }

        var trimmed = uri.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed))
        {
            return false;
        }

        if (!string.Equals(parsed.Scheme, Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(parsed.Query) || !string.IsNullOrEmpty(parsed.Fragment))
        {
            return false;
        }

        if (!allowUnc)
        {
            if (parsed.IsUnc)
            {
                return false;
            }

            if (!string.IsNullOrEmpty(parsed.Host) &&
                !string.Equals(parsed.Host, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        var candidate = parsed.LocalPath;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        // Handle VS Code style percent-encoded Windows drive colon (e.g. file:///c%3A/path).
        if (OperatingSystem.IsWindows() &&
            candidate.Length >= 5 &&
            (candidate[0] == '\\' || candidate[0] == '/') &&
            char.IsAsciiLetter(candidate[1]) &&
            candidate.AsSpan(2, 3).Equals("%3A", StringComparison.OrdinalIgnoreCase))
        {
            candidate = string.Concat(candidate[1].ToString(), ":", candidate.AsSpan(5));
        }

        return PathKey.TryNormalize(candidate, out localPath);
    }
}
