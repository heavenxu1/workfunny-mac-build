using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Extensions;

/// <summary>
/// Validates skill bundled asset paths (references/, templates/, scripts/) and workspace copy destinations,
/// blocking traversal, rooted paths, and symlink/NTFS-junction escapes outside the root directory.
/// </summary>
public static class SkillAssetPathGuard
{
    private static readonly HashSet<string> AllowedTopLevelDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "references",
        "templates",
        "scripts"
    };

    public static string ValidateAndResolveAssetPath(string skillRootDir, string assetPath)
    {
        if (string.IsNullOrWhiteSpace(skillRootDir))
        {
            throw new ArgumentException("Skill root directory is required.", nameof(skillRootDir));
        }

        if (string.IsNullOrWhiteSpace(assetPath))
        {
            throw new ArgumentException("Asset path is required.", nameof(assetPath));
        }

        var segments = ValidateRelativeAssetSegments(assetPath);

        if (!Directory.Exists(skillRootDir))
        {
            throw new DirectoryNotFoundException($"Skill directory not found: '{skillRootDir}'.");
        }

        var canonicalSkillRoot = CanonicalizeExistingPath(skillRootDir);
        var current = canonicalSkillRoot;

        for (var i = 0; i < segments.Length; i++)
        {
            var seg = segments[i];
            var next = Path.GetFullPath(Path.Combine(current, seg));

            if (!PermissionGuard.IsInsideDirectory(canonicalSkillRoot, next))
            {
                throw new UnauthorizedAccessException(
                    $"Asset path '{assetPath}' escapes skill root '{canonicalSkillRoot}'.");
            }

            // Check if segment exists as a directory or file and inspect reparse points / symlinks / junctions.
            if (Directory.Exists(next))
            {
                var resolved = ResolveLinkIfReparsePoint(new DirectoryInfo(next));
                if (resolved is not null)
                {
                    if (!PermissionGuard.IsInsideDirectory(canonicalSkillRoot, resolved))
                    {
                        throw new UnauthorizedAccessException(
                            $"Symlink or junction '{next}' resolves outside skill root '{canonicalSkillRoot}' to '{resolved}'.");
                    }

                    current = resolved;
                    continue;
                }
            }
            else if (File.Exists(next))
            {
                var resolved = ResolveLinkIfReparsePoint(new FileInfo(next));
                if (resolved is not null)
                {
                    if (!PermissionGuard.IsInsideDirectory(canonicalSkillRoot, resolved))
                    {
                        throw new UnauthorizedAccessException(
                            $"Symlink '{next}' resolves outside skill root '{canonicalSkillRoot}' to '{resolved}'.");
                    }

                    current = resolved;
                    continue;
                }
            }
            else if (HasReparsePointAttribute(next))
            {
                // Broken or unresolvable symlink/junction: fail closed.
                throw new UnauthorizedAccessException(
                    $"Unresolvable symlink or reparse point detected at '{next}'.");
            }

            current = next;
        }

        if (!PermissionGuard.IsInsideDirectory(canonicalSkillRoot, current))
        {
            throw new UnauthorizedAccessException(
                $"Resolved asset path '{current}' escapes skill root '{canonicalSkillRoot}'.");
        }

        return current;
    }

    public static string ValidateWorkspaceTargetPath(string workspaceRoot, string destinationRelativeOrFull)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            throw new ArgumentException("Workspace root directory is required.", nameof(workspaceRoot));
        }

        if (string.IsNullOrWhiteSpace(destinationRelativeOrFull))
        {
            throw new ArgumentException("Destination path is required.", nameof(destinationRelativeOrFull));
        }

        if (destinationRelativeOrFull.IndexOf('\0') >= 0)
        {
            throw new UnauthorizedAccessException("Destination path contains invalid null character.");
        }

        if (!Directory.Exists(workspaceRoot))
        {
            throw new DirectoryNotFoundException($"Workspace directory not found: '{workspaceRoot}'.");
        }

        var canonicalWorkspace = CanonicalizeExistingPath(workspaceRoot);
        var trimmed = destinationRelativeOrFull.Trim();

        string candidate;
        if (Path.IsPathRooted(trimmed))
        {
            candidate = Path.GetFullPath(trimmed);
        }
        else
        {
            var normalizedRel = trimmed.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            candidate = Path.GetFullPath(Path.Combine(canonicalWorkspace, normalizedRel));
        }

        if (!PermissionGuard.IsInsideDirectory(canonicalWorkspace, candidate) ||
            string.Equals(
                candidate.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                canonicalWorkspace.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException(
                $"Destination path '{destinationRelativeOrFull}' escapes workspace root '{canonicalWorkspace}'.");
        }

        // Walk each segment under canonicalWorkspace to ensure no existing intermediate directory or target file is a symlink/junction escaping workspace.
        var relativeFromWorkspace = Path.GetRelativePath(canonicalWorkspace, candidate);
        var parts = relativeFromWorkspace.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        var current = canonicalWorkspace;
        foreach (var part in parts)
        {
            if (part is "." or "..")
            {
                throw new UnauthorizedAccessException(
                    $"Destination path '{destinationRelativeOrFull}' contains invalid traversal segment.");
            }

            var next = Path.GetFullPath(Path.Combine(current, part));
            if (Directory.Exists(next))
            {
                var resolved = ResolveLinkIfReparsePoint(new DirectoryInfo(next));
                if (resolved is not null)
                {
                    if (!PermissionGuard.IsInsideDirectory(canonicalWorkspace, resolved))
                    {
                        throw new UnauthorizedAccessException(
                            $"Workspace directory symlink/junction '{next}' resolves outside workspace '{canonicalWorkspace}' to '{resolved}'.");
                    }

                    current = resolved;
                    continue;
                }
            }
            else if (File.Exists(next))
            {
                var resolved = ResolveLinkIfReparsePoint(new FileInfo(next));
                if (resolved is not null)
                {
                    if (!PermissionGuard.IsInsideDirectory(canonicalWorkspace, resolved))
                    {
                        throw new UnauthorizedAccessException(
                            $"Workspace file symlink '{next}' resolves outside workspace '{canonicalWorkspace}' to '{resolved}'.");
                    }

                    current = resolved;
                    continue;
                }
            }
            else if (HasReparsePointAttribute(next))
            {
                throw new UnauthorizedAccessException(
                    $"Unresolvable symlink or reparse point detected at '{next}'.");
            }

            current = next;
        }

        if (!PermissionGuard.IsInsideDirectory(canonicalWorkspace, current))
        {
            throw new UnauthorizedAccessException(
                $"Resolved destination path '{current}' escapes workspace root '{canonicalWorkspace}'.");
        }

        return current;
    }

    internal static bool IsSafeAssetFile(string skillRootDir, string assetPath)
    {
        try
        {
            var resolved = ValidateAndResolveAssetPath(skillRootDir, assetPath);
            return File.Exists(resolved);
        }
        catch
        {
            return false;
        }
    }

    private static string[] ValidateRelativeAssetSegments(string assetPath)
    {
        if (assetPath.IndexOf('\0') >= 0)
        {
            throw new UnauthorizedAccessException("Asset path contains invalid null byte.");
        }

        var trimmed = assetPath.Trim();
        if (trimmed.StartsWith('/') || trimmed.StartsWith('\\') ||
            Path.IsPathRooted(trimmed) || Path.IsPathFullyQualified(trimmed))
        {
            throw new UnauthorizedAccessException($"Asset path '{assetPath}' must be a relative path inside the skill directory.");
        }

        if (trimmed.Contains(':', StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException($"Asset path '{assetPath}' must not contain drive or stream specifiers.");
        }

        var rawSegments = trimmed.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (rawSegments.Length == 0)
        {
            throw new UnauthorizedAccessException($"Asset path '{assetPath}' is invalid.");
        }

        foreach (var seg in rawSegments)
        {
            if (seg is "." or "..")
            {
                throw new UnauthorizedAccessException($"Asset path '{assetPath}' must not contain path traversal segments.");
            }
        }

        if (!AllowedTopLevelDirs.Contains(rawSegments[0]))
        {
            throw new UnauthorizedAccessException(
                $"Asset path '{assetPath}' must reside under 'references/', 'templates/', or 'scripts/'.");
        }

        return rawSegments;
    }

    internal static string CanonicalizeExistingPath(string path)
    {
        var full = StripDevicePrefix(Path.GetFullPath(path))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (string.IsNullOrEmpty(full))
        {
            return path;
        }

        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root))
        {
            return full;
        }

        var remainder = full[root.Length..];
        var parts = remainder.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);

        var current = root;
        foreach (var part in parts)
        {
            var next = Path.Combine(current, part);
            if (Directory.Exists(next))
            {
                var resolved = ResolveLinkIfReparsePoint(new DirectoryInfo(next));
                current = resolved ?? next;
            }
            else if (File.Exists(next))
            {
                var resolved = ResolveLinkIfReparsePoint(new FileInfo(next));
                current = resolved ?? next;
            }
            else
            {
                current = next;
            }
        }

        return StripDevicePrefix(Path.GetFullPath(current))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static bool HasReparsePointAttribute(string path)
    {
        try
        {
            var attr = File.GetAttributes(path);
            return (attr & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static string? ResolveLinkIfReparsePoint(FileSystemInfo fsi)
    {
        var isReparse = (fsi.Attributes & FileAttributes.ReparsePoint) != 0 || fsi.LinkTarget is not null;
        if (!isReparse)
        {
            return null;
        }

        try
        {
            var resolved = fsi.ResolveLinkTarget(returnFinalTarget: true);
            if (resolved is not null)
            {
                return StripDevicePrefix(Path.GetFullPath(resolved.FullName));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UnauthorizedAccessException($"Failed to resolve symlink/junction '{fsi.FullName}'.", ex);
        }

        if (!string.IsNullOrWhiteSpace(fsi.LinkTarget))
        {
            var rawTarget = StripDevicePrefix(fsi.LinkTarget);
            if (Path.IsPathRooted(rawTarget))
            {
                return Path.GetFullPath(rawTarget);
            }

            var parent = Path.GetDirectoryName(fsi.FullName) ?? string.Empty;
            return Path.GetFullPath(Path.Combine(parent, rawTarget));
        }

        // Reparse point without LinkTarget (e.g., broken link or non-symlink reparse point)
        if ((fsi.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new UnauthorizedAccessException($"Unresolvable reparse point at '{fsi.FullName}'.");
        }

        return null;
    }

    private static string StripDevicePrefix(string path)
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
