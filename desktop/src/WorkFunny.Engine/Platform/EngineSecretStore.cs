using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using WorkFunny.Platform.Abstractions;

namespace WorkFunny.Engine.Platform;

/// <summary>
/// Cross-platform <see cref="ISecretStore"/> implementation.
/// Uses Windows DPAPI (<c>ProtectedData</c>) on Windows and AES-256-GCM with a <c>0600</c>
/// user-scoped key file on macOS/Linux.
/// </summary>
public sealed class EngineSecretStore : ISecretStore
{
    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("WorkFunny.Desktop.SecretStore.v1");
    private static readonly byte[] AesMagic = "WFSEC1"u8.ToArray();
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private readonly string _baseDirectory;
    private readonly bool _useDpapiOnWindows;
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    public EngineSecretStore(string? baseDirectory = null, bool useDpapiOnWindows = true)
    {
        _baseDirectory = string.IsNullOrWhiteSpace(baseDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WorkFunny",
                "secrets")
            : baseDirectory;
        _useDpapiOnWindows = useDpapiOnWindows;
    }

    public string BaseDirectory => _baseDirectory;

    public async Task<byte[]?> GetSecretAsync(string key, CancellationToken ct = default)
    {
        var path = GetSecretFilePath(key);
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var protectedBytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            if (protectedBytes.Length == 0)
            {
                return null;
            }

            if (_useDpapiOnWindows && OperatingSystem.IsWindows())
            {
                return UnprotectWithDpapi(protectedBytes);
            }

            var masterKey = await LoadOrCreateMasterKeyAsync(ct).ConfigureAwait(false);
            return UnprotectWithAesGcm(protectedBytes, masterKey);
        }
        catch (CryptographicException)
        {
            return null;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SetSecretAsync(string key, byte[] secret, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(secret);
        var path = GetSecretFilePath(key);

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_baseDirectory);

            byte[] protectedBytes;
            if (_useDpapiOnWindows && OperatingSystem.IsWindows())
            {
                protectedBytes = ProtectWithDpapi(secret);
            }
            else
            {
                var masterKey = await LoadOrCreateMasterKeyAsync(ct).ConfigureAwait(false);
                protectedBytes = ProtectWithAesGcm(secret, masterKey);
            }

            await File.WriteAllBytesAsync(path, protectedBytes, ct).ConfigureAwait(false);
            ApplyOwnerOnlyPermissionsIfPosix(path);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<bool> DeleteSecretAsync(string key, CancellationToken ct = default)
    {
        var path = GetSecretFilePath(key);
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            File.Delete(path);
            return true;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken ct = default)
    {
        var path = GetSecretFilePath(key);
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return File.Exists(path);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private string GetSecretFilePath(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Secret key cannot be null or whitespace.", nameof(key));
        }

        if (key.IndexOfAny(['/', '\\', '\0']) >= 0 || key.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException("Secret key contains invalid path characters.", nameof(key));
        }

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        var safeFileName = Convert.ToHexStringLower(hashBytes) + ".secret";
        return Path.Combine(_baseDirectory, safeFileName);
    }

    [SupportedOSPlatform("windows")]
    private static byte[] ProtectWithDpapi(byte[] plainBytes)
        => ProtectedData.Protect(plainBytes, DpapiEntropy, DataProtectionScope.CurrentUser);

    [SupportedOSPlatform("windows")]
    private static byte[] UnprotectWithDpapi(byte[] protectedBytes)
        => ProtectedData.Unprotect(protectedBytes, DpapiEntropy, DataProtectionScope.CurrentUser);

    private async Task<byte[]> LoadOrCreateMasterKeyAsync(CancellationToken ct)
    {
        var keyPath = Path.Combine(_baseDirectory, ".master.key");
        if (File.Exists(keyPath))
        {
            var existing = await File.ReadAllBytesAsync(keyPath, ct).ConfigureAwait(false);
            if (existing.Length == 32)
            {
                return existing;
            }
        }

        var newKey = RandomNumberGenerator.GetBytes(32);
        await File.WriteAllBytesAsync(keyPath, newKey, ct).ConfigureAwait(false);
        ApplyOwnerOnlyPermissionsIfPosix(keyPath);
        return newKey;
    }

    private static byte[] ProtectWithAesGcm(byte[] plainBytes, byte[] key)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var ciphertext = new byte[plainBytes.Length];
        var tag = new byte[TagSize];

        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plainBytes, ciphertext, tag, AesMagic);

        var output = new byte[AesMagic.Length + NonceSize + TagSize + ciphertext.Length];
        Buffer.BlockCopy(AesMagic, 0, output, 0, AesMagic.Length);
        Buffer.BlockCopy(nonce, 0, output, AesMagic.Length, NonceSize);
        Buffer.BlockCopy(tag, 0, output, AesMagic.Length + NonceSize, TagSize);
        Buffer.BlockCopy(ciphertext, 0, output, AesMagic.Length + NonceSize + TagSize, ciphertext.Length);
        return output;
    }

    private static byte[] UnprotectWithAesGcm(byte[] protectedBytes, byte[] key)
    {
        var headerLength = AesMagic.Length + NonceSize + TagSize;
        if (protectedBytes.Length < headerLength)
        {
            throw new CryptographicException("Invalid encrypted secret payload length.");
        }

        if (!protectedBytes.AsSpan(0, AesMagic.Length).SequenceEqual(AesMagic))
        {
            throw new CryptographicException("Invalid encrypted secret magic header.");
        }

        var nonce = protectedBytes.AsSpan(AesMagic.Length, NonceSize);
        var tag = protectedBytes.AsSpan(AesMagic.Length + NonceSize, TagSize);
        var ciphertext = protectedBytes.AsSpan(headerLength);
        var plaintext = new byte[ciphertext.Length];

        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(nonce, ciphertext, tag, plaintext, AesMagic);
        return plaintext;
    }

    private static void ApplyOwnerOnlyPermissionsIfPosix(string filePath)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }
}
