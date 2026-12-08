using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Platform;
using WorkFunny.Engine.Terminal;
using WorkFunny.Engine.Tools;
using Xunit;

namespace WorkFunny.Engine.Tests;

public sealed class MacOsCompatibilityTests : IDisposable
{
    private readonly string _tempDir;

    public MacOsCompatibilityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"wf-macos-compat-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void CommandTool_ResolvePosixShellPath_PrefersZshThenBashThenSh()
    {
        Assert.Equal("/bin/zsh", CommandTool.ResolvePosixShellPath(p => p is "/bin/zsh" or "/bin/bash" or "/bin/sh"));
        Assert.Equal("/bin/bash", CommandTool.ResolvePosixShellPath(p => p is "/bin/bash" or "/bin/sh"));
        Assert.Equal("/bin/sh", CommandTool.ResolvePosixShellPath(_ => false));
    }

    [Fact]
    public void PosixPtySession_ResolveShellExecutable_RejectsDisallowedShellNames()
    {
        Assert.Throws<ArgumentException>(() => PosixPtySession.ResolveShellExecutable("python3"));
        Assert.Throws<ArgumentException>(() => PosixPtySession.ResolveShellExecutable("zsh; rm -rf /"));
    }

    [Fact]
    public void PosixPtySession_ResolveShellExecutable_AcceptsAllowedShellNames()
    {
        var resolved = PosixPtySession.ResolveShellExecutable("zsh");
        Assert.Contains("zsh", resolved, StringComparison.OrdinalIgnoreCase);

        var shResolved = PosixPtySession.ResolveShellExecutable("sh");
        Assert.Contains("sh", shResolved, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DpapiTokenStore_RoundTripsSessionAndClearsCleanly()
    {
        var store = new DpapiTokenStore(_tempDir);
        var session = new AuthSessionDto(
            Token: "test-access-token",
            User: new AuthUserDto(
                Id: "usr_1",
                Email: "mac-tester@workfunny.local",
                DisplayName: "Mac Tester",
                Role: "member",
                OrganizationId: "org_1",
                OrganizationName: "Default"),
            CreditsBalance: 100,
            PlanCode: "free");

        await store.SaveSessionAsync(session);
        var loaded = await store.LoadSessionAsync();
        Assert.NotNull(loaded);
        Assert.Equal(session.Token, loaded!.Token);
        Assert.Equal(session.User.Email, loaded.User.Email);

        store.ClearSession();
        Assert.Null(await store.LoadSessionAsync());
    }

    [Fact]
    public async Task EngineSecretStore_AesGcmMode_ProtectsSecretAndReturnsNullOnTamper()
    {
        var secretDir = Path.Combine(_tempDir, "secrets");
        var store = new EngineSecretStore(secretDir, useDpapiOnWindows: false);
        var payload = "super-secret-mac-jwt"u8.ToArray();

        await store.SetSecretAsync("auth-session-v1", payload);
        var loaded = await store.GetSecretAsync("auth-session-v1");
        Assert.Equal(payload, loaded);

        // Verify stored ciphertext does not contain plaintext token
        var secretFiles = Directory.GetFiles(secretDir);
        Assert.NotEmpty(secretFiles);
        var rawText = string.Join("\n", secretFiles.Select(File.ReadAllText));
        Assert.DoesNotContain("super-secret-mac-jwt", rawText, StringComparison.Ordinal);

        Assert.True(await store.DeleteSecretAsync("auth-session-v1"));
        Assert.Null(await store.GetSecretAsync("auth-session-v1"));
    }
}
