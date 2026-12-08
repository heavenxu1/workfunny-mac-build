using System.Security.Cryptography;
using WorkFunny.Platform.Abstractions;

namespace WorkFunny.Engine.Lsp;

public sealed class LspServerVerificationException : Exception
{
    public LspServerVerificationException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

public sealed record LspServerDescriptor
{
    public required string Name { get; init; }
    public required string Version { get; init; }
    public IReadOnlyList<string> LanguageIds { get; init; } = [];
    public required string ExecutableRelativePath { get; init; }
    public IReadOnlyList<string> Arguments { get; init; } = [];
    public string? ExpectedSha256 { get; init; }
    public string? DownloadUrl { get; init; }
    public string? ExplicitExecutablePath { get; init; }
}

public sealed record LspServerResolutionResult(
    string ServerName,
    string Version,
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    bool IsManagedBinary,
    bool Sha256Verified);

/// <summary>
/// Controlled LSP server manifest and binary resolver under
/// <c>%LOCALAPPDATA%\WorkFunny\lsp\&lt;name&gt;\&lt;ver&gt;</c> with fail-closed SHA-256 verification.
/// Never auto-probes workspace <c>node_modules/.bin</c>, <c>.venv</c>, or workspace executables.
/// </summary>
public sealed class LspServerRegistry
{
    private readonly Dictionary<string, LspServerDescriptor> _descriptors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _languageToServer = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _lock = new();
    private readonly string? _localAppDataOverride;

    public LspServerRegistry(string? localAppDataOverride = null)
    {
        _localAppDataOverride = localAppDataOverride;
    }

    public void Register(LspServerDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ValidateSegment(descriptor.Name, nameof(descriptor.Name));
        ValidateSegment(descriptor.Version, nameof(descriptor.Version));
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.ExecutableRelativePath);

        lock (_lock)
        {
            _descriptors[descriptor.Name] = descriptor;
            foreach (var lang in descriptor.LanguageIds)
            {
                if (!string.IsNullOrWhiteSpace(lang))
                {
                    _languageToServer[lang.Trim()] = descriptor.Name;
                }
            }
        }
    }

    public bool TryGetDescriptor(string nameOrLanguageId, out LspServerDescriptor descriptor)
    {
        if (string.IsNullOrWhiteSpace(nameOrLanguageId))
        {
            descriptor = default!;
            return false;
        }

        var key = nameOrLanguageId.Trim();
        lock (_lock)
        {
            if (_descriptors.TryGetValue(key, out var direct))
            {
                descriptor = direct;
                return true;
            }

            if (_languageToServer.TryGetValue(key, out var mappedName) &&
                _descriptors.TryGetValue(mappedName, out var mapped))
            {
                descriptor = mapped;
                return true;
            }
        }

        descriptor = default!;
        return false;
    }

    public string GetManagedInstallDirectory(string name, string version)
    {
        ValidateSegment(name, nameof(name));
        ValidateSegment(version, nameof(version));

        var baseDir = !string.IsNullOrWhiteSpace(_localAppDataOverride)
            ? _localAppDataOverride
            : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Path.GetTempPath();
        }

        return PathKey.Normalize(Path.Combine(baseDir, "WorkFunny", "lsp", name, version));
    }

    public string GetManagedExecutablePath(LspServerDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var installDir = GetManagedInstallDirectory(descriptor.Name, descriptor.Version);
        var candidate = Path.Combine(installDir, descriptor.ExecutableRelativePath);
        var normalized = PathKey.Normalize(candidate);

        if (!PathKey.IsInsideDirectory(installDir, normalized))
        {
            throw new LspServerVerificationException(
                $"Executable relative path '{descriptor.ExecutableRelativePath}' escapes managed install directory '{installDir}'.");
        }

        return normalized;
    }

    /// <summary>
    /// Installs a server binary stream into a staging file under the controlled directory,
    /// verifies its fixed SHA-256 digest before promoting, and deletes any partial or corrupt
    /// staging/target files on mismatch (fail-closed).
    /// </summary>
    public async Task<string> InstallAndVerifyAsync(
        LspServerDescriptor descriptor,
        Stream contentStream,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(contentStream);

        var expectedSha = ValidateSha256Hex(descriptor.ExpectedSha256);
        var targetPath = GetManagedExecutablePath(descriptor);
        var targetDir = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(targetDir);

        var stagingPath = Path.Combine(targetDir, $".staging_{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var fs = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await contentStream.CopyToAsync(fs, ct).ConfigureAwait(false);
                await fs.FlushAsync(ct).ConfigureAwait(false);
            }

            var actualSha = await ComputeFileSha256HexAsync(stagingPath, ct).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.ASCII.GetBytes(actualSha),
                    System.Text.Encoding.ASCII.GetBytes(expectedSha)))
            {
                TryDeleteFile(stagingPath);
                TryDeleteFile(targetPath);
                throw new LspServerVerificationException(
                    $"SHA-256 verification failed for '{descriptor.Name}@{descriptor.Version}': expected '{expectedSha}', got '{actualSha}'.");
            }

            File.Move(stagingPath, targetPath, overwrite: true);
            return targetPath;
        }
        catch (Exception ex) when (ex is not LspServerVerificationException)
        {
            TryDeleteFile(stagingPath);
            throw new LspServerVerificationException(
                $"Failed to stage and verify '{descriptor.Name}@{descriptor.Version}': {ex.Message}",
                ex);
        }
        finally
        {
            TryDeleteFile(stagingPath);
        }
    }

    /// <summary>
    /// Resolves a verified managed binary or an explicitly configured absolute binary path.
    /// Never probes workspace directories (<c>node_modules/.bin</c>, <c>.venv</c>, etc.).
    /// </summary>
    public async Task<LspServerResolutionResult> ResolveAsync(
        string nameOrLanguageId,
        Func<LspServerDescriptor, CancellationToken, Task<Stream>>? downloadFetcher = null,
        CancellationToken ct = default)
    {
        if (!TryGetDescriptor(nameOrLanguageId, out var descriptor))
        {
            throw new KeyNotFoundException($"No LSP server registered for '{nameOrLanguageId}'.");
        }

        if (!string.IsNullOrWhiteSpace(descriptor.ExplicitExecutablePath))
        {
            var explicitNormalized = ResolveExplicitTrustedPath(descriptor.ExplicitExecutablePath);
            var shaVerified = false;

            if (!string.IsNullOrWhiteSpace(descriptor.ExpectedSha256))
            {
                var expected = ValidateSha256Hex(descriptor.ExpectedSha256);
                var actual = await ComputeFileSha256HexAsync(explicitNormalized, ct).ConfigureAwait(false);
                if (!CryptographicOperations.FixedTimeEquals(
                        System.Text.Encoding.ASCII.GetBytes(actual),
                        System.Text.Encoding.ASCII.GetBytes(expected)))
                {
                    throw new LspServerVerificationException(
                        $"SHA-256 verification failed for explicit LSP executable '{explicitNormalized}': expected '{expected}', got '{actual}'.");
                }
                shaVerified = true;
            }

            return new LspServerResolutionResult(
                descriptor.Name,
                descriptor.Version,
                explicitNormalized,
                descriptor.Arguments,
                IsManagedBinary: false,
                Sha256Verified: shaVerified);
        }

        var expectedManagedSha = ValidateSha256Hex(descriptor.ExpectedSha256);
        var managedPath = GetManagedExecutablePath(descriptor);

        if (File.Exists(managedPath))
        {
            var actual = await ComputeFileSha256HexAsync(managedPath, ct).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.ASCII.GetBytes(actual),
                    System.Text.Encoding.ASCII.GetBytes(expectedManagedSha)))
            {
                // Fail-closed: purge tampered managed binary before throwing or re-downloading.
                TryDeleteFile(managedPath);
                throw new LspServerVerificationException(
                    $"Managed LSP binary '{managedPath}' failed SHA-256 integrity check and was removed.");
            }

            return new LspServerResolutionResult(
                descriptor.Name,
                descriptor.Version,
                managedPath,
                descriptor.Arguments,
                IsManagedBinary: true,
                Sha256Verified: true);
        }

        if (downloadFetcher is not null)
        {
            await using var stream = await downloadFetcher(descriptor, ct).ConfigureAwait(false);
            var installedPath = await InstallAndVerifyAsync(descriptor, stream, ct).ConfigureAwait(false);
            return new LspServerResolutionResult(
                descriptor.Name,
                descriptor.Version,
                installedPath,
                descriptor.Arguments,
                IsManagedBinary: true,
                Sha256Verified: true);
        }

        throw new LspServerVerificationException(
            $"Managed LSP binary '{managedPath}' is not installed and no download fetcher was provided.");
    }

    private static string ResolveExplicitTrustedPath(string explicitPath)
    {
        if (!Path.IsPathRooted(explicitPath))
        {
            throw new LspServerVerificationException(
                $"Explicit LSP executable path '{explicitPath}' must be an absolute path.");
        }

        var normalized = PathKey.Normalize(explicitPath);
        if (!File.Exists(normalized))
        {
            throw new LspServerVerificationException(
                $"Explicit LSP executable path '{normalized}' does not exist.");
        }

        return normalized;
    }

    private static string ValidateSha256Hex(string? sha256)
    {
        if (string.IsNullOrWhiteSpace(sha256))
        {
            throw new LspServerVerificationException("ExpectedSha256 is required for fail-closed LSP binary verification.");
        }

        var trimmed = sha256.Trim();
        if (trimmed.Length != 64)
        {
            throw new LspServerVerificationException($"Invalid SHA-256 hex length ({trimmed.Length}); expected 64 hex characters.");
        }

        for (var i = 0; i < trimmed.Length; i++)
        {
            if (!Uri.IsHexDigit(trimmed[i]))
            {
                throw new LspServerVerificationException($"Invalid character '{trimmed[i]}' in ExpectedSha256.");
            }
        }

        return trimmed.ToLowerInvariant();
    }

    public static async Task<string> ComputeFileSha256HexAsync(string filePath, CancellationToken ct = default)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    private static void ValidateSegment(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Value cannot be null or whitespace.", paramName);
        }

        if (value.Contains("..", StringComparison.Ordinal) ||
            value.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, ':']) >= 0 ||
            value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException($"Invalid path segment '{value}'.", paramName);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}
