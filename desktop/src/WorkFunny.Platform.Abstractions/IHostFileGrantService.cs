namespace WorkFunny.Platform.Abstractions;

public enum HostFileGrantAccess
{
    ReadOnly = 0,
    WriteOnce = 1
}

public sealed record HostFileGrantToken(
    string Token,
    string CanonicalPath,
    HostFileGrantAccess Access,
    string BoundConnectionId,
    DateTimeOffset ExpiresAtUtc);

/// <summary>
/// Manages short-lived, in-memory, connection-bound grant tokens for host-authorized access
/// to files/directories outside the active workspace.
/// </summary>
public interface IHostFileGrantService
{
    int ActiveTokenCount { get; }

    HostFileGrantToken IssueToken(
        string rawPath,
        HostFileGrantAccess access,
        string boundConnectionId,
        TimeSpan? ttl = null);

    string ValidateAndResolveAccess(
        string? rawPath,
        string? workspaceRoot,
        string? grantToken,
        string connectionId,
        HostFileGrantAccess requiredAccess);

    bool RevokeToken(string grantToken);
}
