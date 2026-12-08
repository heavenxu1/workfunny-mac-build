using System.Text;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Cloud;

namespace WorkFunny.Engine.Tests;

public sealed class DpapiTokenStoreTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_test_{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Session_Roundtrip_EncryptsOnWindowsAndClears()
    {
        var store = new DpapiTokenStore(_tempDir);
        var session = new AuthSessionDto(
            "secret.jwt.token.value",
            new AuthUserDto("u1", "user@example.com", "Alice", "personal", "org1"),
            CreditsBalance: 200,
            PlanCode: "free");

        await store.SaveSessionAsync(session);

        Assert.True(File.Exists(store.AuthFilePath));
        if (OperatingSystem.IsWindows())
        {
            var rawBytes = await File.ReadAllBytesAsync(store.AuthFilePath);
            var rawText = Encoding.UTF8.GetString(rawBytes);
            Assert.DoesNotContain("secret.jwt.token.value", rawText, StringComparison.Ordinal);
        }

        var loaded = await store.LoadSessionAsync();
        Assert.NotNull(loaded);
        Assert.Equal("secret.jwt.token.value", loaded.Token);
        Assert.Equal("Alice", loaded.User.DisplayName);
        Assert.Equal(200, loaded.CreditsBalance);

        store.ClearSession();
        Assert.False(File.Exists(store.AuthFilePath));
        Assert.Null(await store.LoadSessionAsync());
    }

    [Fact]
    public async Task CorruptedAuthFile_ReturnsNull()
    {
        var store = new DpapiTokenStore(_tempDir);
        Directory.CreateDirectory(_tempDir);
        await File.WriteAllBytesAsync(store.AuthFilePath, [1, 2, 3, 4, 5]);

        var loaded = await store.LoadSessionAsync();
        Assert.Null(loaded);
    }

    [Fact]
    public async Task Settings_DefaultsAndPartialUpdate_WorkAndValidateTheme()
    {
        var store = new DpapiTokenStore(_tempDir);

        var defaults = await store.LoadSettingsAsync();
        Assert.Equal(ThemeNames.WarmJade, defaults.Theme);
        Assert.Equal("https://work.funny.gs.cn", defaults.ApiBaseUrl);

        var updated = await store.UpdateSettingsAsync(new SaveSettingsRequest(
            Theme: ThemeNames.AppleGlacier,
            ApiBaseUrl: "https://custom.example.com/"));

        Assert.Equal(ThemeNames.AppleGlacier, updated.Theme);
        Assert.Equal("https://custom.example.com", updated.ApiBaseUrl);

        var reloaded = await store.LoadSettingsAsync();
        Assert.Equal(ThemeNames.AppleGlacier, reloaded.Theme);
        Assert.Equal("https://custom.example.com", reloaded.ApiBaseUrl);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.UpdateSettingsAsync(new SaveSettingsRequest(Theme: "invalid-theme")));
    }
}
