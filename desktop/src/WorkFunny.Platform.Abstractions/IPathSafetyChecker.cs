namespace WorkFunny.Platform.Abstractions;

public enum PathSafetyZone
{
    Forbidden = 0,
    Workspace = 1,
    OfficeCommon = 2,
    External = 3
}

public sealed record PathSafetyCheckResult(
    bool IsAllowed,
    string CanonicalPath,
    PathSafetyZone Zone,
    bool IsSymlinkOrJunction,
    bool IsForbidden,
    string? Reason = null);

/// <summary>
/// Evaluates L0 forbidden-zone, symlink/junction reparse resolution, and workspace containment
/// without coupling protocol/LSP assemblies directly to <c>WorkFunny.Engine</c>.
/// </summary>
public interface IPathSafetyChecker
{
    PathSafetyCheckResult CheckPath(string candidatePath, string? workspaceRoot = null, bool allowWrite = false);

    bool IsInsideWorkspace(string candidatePath, string workspaceRoot);
}
