using System.Net;
using System.Security.Cryptography;
using System.Text;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Updates;

namespace WorkFunny.Engine.Tests;

public sealed class AuthenticodePinningTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_auth_pin_test_{Guid.NewGuid():N}");

    public AuthenticodePinningTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void Verify_UnsignedExecutable_FailsClosed()
    {
        var unsignedExe = Path.Combine(_tempDir, "unsigned-setup.exe");
        File.WriteAllBytes(unsignedExe, Encoding.ASCII.GetBytes("MZ-not-a-signed-pe-installer-payload"));

        // Even with a plausible pin configured, WinVerifyTrust must reject unsigned binaries.
        var verifier = new AuthenticodePinningVerifier(new[] { new string('A', 64) });
        var result = verifier.Verify(unsignedExe);

        Assert.False(result.IsValid);
        Assert.NotNull(result.ErrorReason);
        Assert.Throws<InvalidOperationException>(() => verifier.VerifyOrThrow(unsignedExe));
    }

    [Fact]
    public void Verify_SignedExecutableWithMismatchedPin_FailsPinning()
    {
        var signedExe = ResolveEmbeddedSignedWindowsExe();
        var wrongThumbprint = new string('0', 64);

        var verifier = new AuthenticodePinningVerifier(new[] { wrongThumbprint });
        var result = verifier.Verify(signedExe);

        Assert.False(result.IsValid);
        Assert.False(string.IsNullOrWhiteSpace(result.SignerThumbprint));
        Assert.False(string.IsNullOrWhiteSpace(result.SignerSubject));
        Assert.Contains("pinned", result.ErrorReason, StringComparison.OrdinalIgnoreCase);
        Assert.Throws<InvalidOperationException>(() => verifier.VerifyOrThrow(signedExe));
    }

    [Fact]
    public void Verify_TamperedSignedExecutable_FailsWinVerifyTrust()
    {
        var signedExe = ResolveEmbeddedSignedWindowsExe();
        var signer = AuthenticodePinningVerifier.TryExtractVerifiedSignerInfo(signedExe);
        Assert.NotNull(signer);

        var tamperedExe = Path.Combine(_tempDir, "tampered-signed.exe");
        var bytes = File.ReadAllBytes(signedExe);
        Assert.True(bytes.Length > 512);
        // Flip a byte inside the PE body after the DOS/PE header to invalidate the Authenticode digest.
        var offset = Math.Min(bytes.Length - 64, 512);
        bytes[offset] ^= 0xFF;
        File.WriteAllBytes(tamperedExe, bytes);

        // Even when the expected legitimate publisher thumbprint is pinned, tampered bytes must fail WinVerifyTrust.
        var verifier = new AuthenticodePinningVerifier(new[] { signer.Sha256Thumbprint });
        var result = verifier.Verify(tamperedExe);

        Assert.False(result.IsValid);
        Assert.NotNull(result.ErrorReason);
        Assert.Throws<InvalidOperationException>(() => verifier.VerifyOrThrow(tamperedExe));
    }

    [Fact]
    public void Verify_EmptyPinListOrMissingFile_FailsClosed()
    {
        var signedExe = ResolveEmbeddedSignedWindowsExe();

        var defaultVerifier = new AuthenticodePinningVerifier();
        var emptyPinResult = defaultVerifier.Verify(signedExe);
        Assert.False(emptyPinResult.IsValid);
        Assert.Contains("fail-closed", emptyPinResult.ErrorReason, StringComparison.OrdinalIgnoreCase);

        var explicitEmptyVerifier = new AuthenticodePinningVerifier(Array.Empty<string>());
        Assert.False(explicitEmptyVerifier.Verify(signedExe).IsValid);

        var signer = AuthenticodePinningVerifier.TryExtractVerifiedSignerInfo(signedExe);
        Assert.NotNull(signer);
        var validVerifier = new AuthenticodePinningVerifier(new[] { signer.Sha256Thumbprint });
        var missingResult = validVerifier.Verify(Path.Combine(_tempDir, "does-not-exist.exe"));
        Assert.False(missingResult.IsValid);
    }

    [Fact]
    public void Verify_SignedExecutableWithMatchingPin_PassesForSha256Sha1AndSpkiPins()
    {
        var signedExe = ResolveEmbeddedSignedWindowsExe();
        var signer = AuthenticodePinningVerifier.TryExtractVerifiedSignerInfo(signedExe);
        Assert.NotNull(signer);

        var sha256Verifier = new AuthenticodePinningVerifier(new[] { $"sha256:{signer.Sha256Thumbprint.ToLowerInvariant()}" });
        var sha256Result = sha256Verifier.VerifyOrThrow(signedExe);
        Assert.True(sha256Result.IsValid);
        Assert.Equal(signer.Sha256Thumbprint, sha256Result.SignerThumbprint);
        Assert.Equal(signer.Subject, sha256Result.SignerSubject);
        Assert.Null(sha256Result.ErrorReason);

        var sha1Verifier = new AuthenticodePinningVerifier(new[] { signer.Sha1Thumbprint });
        Assert.True(sha1Verifier.Verify(signedExe).IsValid);

        var spkiVerifier = new AuthenticodePinningVerifier(new[] { $"spki-sha256:{signer.SpkiSha256Base64}" });
        Assert.True(spkiVerifier.Verify(signedExe).IsValid);
    }

    [Fact]
    public async Task AppUpdateClient_EnforcesSha512AndAuthenticodePinning_AndCleansUpBadInstallers()
    {
        var signedExe = ResolveEmbeddedSignedWindowsExe();
        var signedBytes = await File.ReadAllBytesAsync(signedExe);
        var signedSha512 = Convert.ToBase64String(SHA512.HashData(signedBytes));

        var signer = AuthenticodePinningVerifier.TryExtractVerifiedSignerInfo(signedExe);
        Assert.NotNull(signer);

        var unsignedBytes = Encoding.UTF8.GetBytes("MZ-unsigned-evil-payload");
        var unsignedSha512 = Convert.ToBase64String(SHA512.HashData(unsignedBytes));

        var downloadDir = Path.Combine(_tempDir, "updates");
        var existingInstaller = Path.Combine(downloadDir, "WorkFunny-Setup.exe");
        Directory.CreateDirectory(downloadDir);
        await File.WriteAllTextAsync(existingInstaller, "previous-verified-placeholder");

        byte[] servedPayload = unsignedBytes;
        using var handler = new StubHttpHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(servedPayload)
            });
        using var http = new HttpClient(handler);

        // 1. Empty Sha512 must be rejected fail-closed.
        var pinningVerifier = new AuthenticodePinningVerifier(new[] { signer.Sha256Thumbprint });
        var client = new AppUpdateClient(http, pinningVerifier);
        var missingHashManifest = new AppUpdateManifestDto(
            "3.3.0",
            "https://work.funny.gs.cn/downloads/WorkFunny-Setup.exe",
            string.Empty,
            unsignedBytes.Length,
            FileName: "WorkFunny-Setup.exe");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.DownloadAndVerifyInstallerAsync(missingHashManifest, downloadDir));
        Assert.Empty(Directory.GetFiles(downloadDir, "*.part"));
        Assert.Equal("previous-verified-placeholder", await File.ReadAllTextAsync(existingInstaller));

        // 2. Valid SHA-512 but unsigned binary must be rejected by Authenticode pinning without overwriting finalPath.
        var unsignedManifest = missingHashManifest with { Sha512 = unsignedSha512 };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.DownloadAndVerifyInstallerAsync(unsignedManifest, downloadDir));
        Assert.Empty(Directory.GetFiles(downloadDir, "*.part"));
        Assert.Equal("previous-verified-placeholder", await File.ReadAllTextAsync(existingInstaller));

        // 3. Valid SHA-512 + valid signed binary with wrong pin must also be rejected without overwriting finalPath.
        servedPayload = signedBytes;
        var wrongPinClient = new AppUpdateClient(http, new AuthenticodePinningVerifier(new[] { new string('F', 64) }));
        var signedManifest = new AppUpdateManifestDto(
            "3.3.0",
            "https://work.funny.gs.cn/downloads/WorkFunny-Setup.exe",
            signedSha512,
            signedBytes.Length,
            FileName: "WorkFunny-Setup.exe");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            wrongPinClient.DownloadAndVerifyInstallerAsync(signedManifest, downloadDir));
        Assert.Empty(Directory.GetFiles(downloadDir, "*.part"));
        Assert.Equal("previous-verified-placeholder", await File.ReadAllTextAsync(existingInstaller));

        // 4. Valid SHA-512 + valid signed binary + matching pinned thumbprint succeeds.
        var savedPath = await client.DownloadAndVerifyInstallerAsync(signedManifest, downloadDir);
        Assert.Equal(existingInstaller, savedPath);
        Assert.True(File.Exists(savedPath));
        Assert.Empty(Directory.GetFiles(downloadDir, "*.part"));
        Assert.True(AppUpdateClient.VerifySha512(savedPath, signedSha512));
    }

    [Fact]
    public async Task CreateHostVerifier_UnpinnedUsesSha512AndReusesCachedInstaller()
    {
        var payload = Encoding.UTF8.GetBytes("MZ-fake-unsigned-installer-v3.2.1");
        var sha512 = Convert.ToBase64String(SHA512.HashData(payload));
        var downloadCalls = 0;

        using var http = new HttpClient(new StubHttpHandler((_, _) =>
        {
            downloadCalls++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            };
        }));

        var hostVerifier = AuthenticodePinningVerifier.CreateHostVerifier();
        Assert.Null(hostVerifier);

        var client = new AppUpdateClient(http, hostVerifier);
        var manifest = new AppUpdateManifestDto(
            "3.2.1",
            "https://work.funny.gs.cn/downloads/WorkFunny-3.2.1-x64-Setup.exe",
            sha512,
            payload.Length,
            "2026-12-07T07:54:22.134Z",
            "WorkFunny-3.2.1-x64-Setup.exe");

        var firstPath = await client.DownloadAndVerifyInstallerAsync(manifest, _tempDir);
        Assert.True(File.Exists(firstPath));
        Assert.Equal(1, downloadCalls);

        // Second call with matching cached SHA-512 must not re-download over HTTP.
        var stages = new List<string>();
        var secondPath = await client.DownloadAndVerifyInstallerAsync(
            manifest,
            _tempDir,
            p => stages.Add(p.Stage));
        Assert.Equal(firstPath, secondPath);
        Assert.Equal(1, downloadCalls);
        Assert.Contains("ready", stages);
    }

    [Fact]
    public async Task CreateHostVerifier_StillRejectsTamperedSha512()
    {
        var payload = Encoding.UTF8.GetBytes("MZ-tampered-bytes");
        var wrongSha512 = Convert.ToBase64String(SHA512.HashData(Encoding.UTF8.GetBytes("MZ-expected-bytes")));

        using var http = new HttpClient(new StubHttpHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            }));

        var client = new AppUpdateClient(http, AuthenticodePinningVerifier.CreateHostVerifier());
        var manifest = new AppUpdateManifestDto(
            "3.2.1",
            "https://work.funny.gs.cn/downloads/WorkFunny-3.2.1-x64-Setup.exe",
            wrongSha512,
            payload.Length,
            "2026-12-07T07:54:22.134Z",
            "WorkFunny-3.2.1-x64-Setup.exe");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.DownloadAndVerifyInstallerAsync(manifest, _tempDir));
        Assert.Contains("SHA-512", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveEmbeddedSignedWindowsExe()
    {
        var candidates = new List<string?>
        {
            Environment.GetEnvironmentVariable("DOTNET_HOST_PATH"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "dotnet", "dotnet.exe")
        };

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                candidates.Add(Path.Combine(dir.Trim(), "dotnet.exe"));
            }
        }

        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) &&
                File.Exists(candidate) &&
                AuthenticodePinningVerifier.TryExtractVerifiedSignerInfo(candidate) is not null)
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("Could not locate an embedded Authenticode-signed Windows executable (e.g. dotnet.exe) for testing.");
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> _handler;

        public StubHttpHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_handler(request, cancellationToken));
    }
}
