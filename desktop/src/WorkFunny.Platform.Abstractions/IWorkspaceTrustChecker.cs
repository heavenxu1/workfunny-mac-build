namespace WorkFunny.Platform.Abstractions;

public enum WorkspaceTrustState
{
    Untrusted = 0,
    Trusted = 1
}

public sealed record WorkspaceTrustDecision(
    bool IsTrusted,
    string CanonicalWorkspaceRoot,
    string? Reason = null,
    DateTimeOffset? TrustedAtUtc = null);

/// <summary>
/// Point-of-use workspace trust boundary queried before starting workspace LSP servers,
/// loading workspace hooks, or activating workspace-scoped plugins.
/// </summary>
public interface IWorkspaceTrustChecker
{
    bool IsTrusted(string workspaceRoot);

    WorkspaceTrustDecision CheckTrust(string workspaceRoot);
}
