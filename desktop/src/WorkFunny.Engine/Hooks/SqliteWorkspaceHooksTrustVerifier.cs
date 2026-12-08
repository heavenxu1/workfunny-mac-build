using WorkFunny.Engine.Storage;

namespace WorkFunny.Engine.Hooks;

/// <summary>
/// SQLite-backed workspace hooks trust verifier using the <c>trusted_workspace_hooks</c> table.
/// </summary>
public sealed class SqliteWorkspaceHooksTrustVerifier : IWorkspaceHooksTrustVerifier
{
    private readonly AppDatabase _db;

    public SqliteWorkspaceHooksTrustVerifier(AppDatabase db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    public Task<WorkspaceHooksTrustDecision> VerifyAsync(WorkspaceHooksTrustQuery query, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var trustedHash = _db.GetTrustedWorkspaceHookHash(query.WorkspaceRoot, query.HooksFilePath);
        if (!string.IsNullOrWhiteSpace(trustedHash) &&
            string.Equals(trustedHash, query.Sha256Hash, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(new WorkspaceHooksTrustDecision(true));
        }

        if (!string.IsNullOrWhiteSpace(trustedHash))
        {
            return Task.FromResult(new WorkspaceHooksTrustDecision(
                false,
                $"Workspace hooks file '{query.HooksFilePath}' SHA-256 hash changed ({query.Sha256Hash}) and requires re-trust."));
        }

        return Task.FromResult(new WorkspaceHooksTrustDecision(
            false,
            $"Workspace hooks file '{query.HooksFilePath}' (SHA-256: {query.Sha256Hash}) is untrusted."));
    }

    public void Trust(string workspaceRoot, string hooksFilePath, string sha256Hash)
        => _db.TrustWorkspaceHooks(workspaceRoot, hooksFilePath, sha256Hash);

    public void Revoke(string workspaceRoot, string hooksFilePath)
        => _db.RevokeWorkspaceHooks(workspaceRoot, hooksFilePath);
}
