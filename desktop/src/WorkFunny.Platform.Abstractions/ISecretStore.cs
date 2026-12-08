namespace WorkFunny.Platform.Abstractions;

/// <summary>
/// Cross-platform OS-backed secret storage abstraction
/// (Windows DPAPI, macOS Keychain, Linux libsecret / encrypted user-only store).
/// </summary>
public interface ISecretStore
{
    Task<byte[]?> GetSecretAsync(string key, CancellationToken ct = default);

    Task SetSecretAsync(string key, byte[] secret, CancellationToken ct = default);

    Task<bool> DeleteSecretAsync(string key, CancellationToken ct = default);

    Task<bool> ExistsAsync(string key, CancellationToken ct = default);
}
