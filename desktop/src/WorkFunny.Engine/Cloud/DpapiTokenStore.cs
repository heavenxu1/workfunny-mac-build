using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Platform;

namespace WorkFunny.Engine.Cloud;

/// <summary>
/// Persists encrypted user auth sessions (Windows DPAPI on Windows; AES-256-GCM with 0600 key on macOS/Linux)
/// and app settings under the user's application data directory.
/// </summary>
public sealed class DpapiTokenStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("WorkFunny.Desktop.Auth.v1");
    private const string PosixAuthSecretKey = "auth-session-v1";
    private readonly string _baseDirectory;
    private readonly EngineSecretStore _posixSecretStore;
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private AppSettings? _cachedSettings;
    private DateTime? _cachedSettingsMtimeUtc;
    private bool _cachedSettingsFileMissing;
    private int _settingsDiskReadCount;

    public DpapiTokenStore(string? baseDirectory = null)
    {
        _baseDirectory = string.IsNullOrWhiteSpace(baseDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WorkFunny")
            : baseDirectory;
        _posixSecretStore = new EngineSecretStore(Path.Combine(_baseDirectory, "secrets"), useDpapiOnWindows: false);
    }

    public string BaseDirectory => _baseDirectory;
    public string AuthFilePath => Path.Combine(_baseDirectory, "auth.dat");
    public string SettingsFilePath => Path.Combine(_baseDirectory, "settings.json");

    internal int SettingsDiskReadCount => Volatile.Read(ref _settingsDiskReadCount);

    public async Task SaveSessionAsync(AuthSessionDto session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await SaveSessionCoreAsync(session, ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<bool> TrySaveSessionIfRefreshTokenMatchesAsync(
        AuthSessionDto session,
        string expectedRefreshToken,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await LoadSessionCoreAsync(ct).ConfigureAwait(false);
            if (current is null ||
                !string.Equals(current.RefreshToken, expectedRefreshToken, StringComparison.Ordinal))
            {
                return false;
            }

            await SaveSessionCoreAsync(session, ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<AuthSessionDto?> LoadSessionAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await LoadSessionCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public void ClearSession()
    {
        _ioLock.Wait();
        try
        {
            ClearSessionCore();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public bool TryClearSessionIfTokenMatches(string? expectedAccessToken)
    {
        _ioLock.Wait();
        try
        {
            var current = LoadSessionCoreAsync(CancellationToken.None).GetAwaiter().GetResult();
            if (current is null)
            {
                return false;
            }

            if (!string.IsNullOrEmpty(expectedAccessToken) &&
                !string.Equals(current.Token, expectedAccessToken, StringComparison.Ordinal))
            {
                return false;
            }

            ClearSessionCore();
            return true;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private async Task SaveSessionCoreAsync(AuthSessionDto session, CancellationToken ct)
    {
        Directory.CreateDirectory(_baseDirectory);
        var plainBytes = JsonSerializer.SerializeToUtf8Bytes(session, RpcJsonOptions.Default);
        if (OperatingSystem.IsWindows())
        {
            var protectedBytes = ProtectBytes(plainBytes);
            await File.WriteAllBytesAsync(AuthFilePath, protectedBytes, ct).ConfigureAwait(false);
        }
        else
        {
            await _posixSecretStore.SetSecretAsync(PosixAuthSecretKey, plainBytes, ct).ConfigureAwait(false);
        }
    }

    private async Task<AuthSessionDto?> LoadSessionCoreAsync(CancellationToken ct)
    {
        try
        {
            byte[]? plainBytes;
            if (OperatingSystem.IsWindows())
            {
                if (!File.Exists(AuthFilePath))
                {
                    return null;
                }

                var protectedBytes = await File.ReadAllBytesAsync(AuthFilePath, ct).ConfigureAwait(false);
                if (protectedBytes.Length == 0)
                {
                    return null;
                }

                plainBytes = UnprotectBytes(protectedBytes);
            }
            else
            {
                plainBytes = await _posixSecretStore.GetSecretAsync(PosixAuthSecretKey, ct).ConfigureAwait(false);
                if (plainBytes is null && File.Exists(AuthFilePath))
                {
                    // Legacy fallback if an unencrypted auth.dat exists from an older non-Windows run.
                    plainBytes = await File.ReadAllBytesAsync(AuthFilePath, ct).ConfigureAwait(false);
                }

                if (plainBytes is null || plainBytes.Length == 0)
                {
                    return null;
                }
            }

            return JsonSerializer.Deserialize<AuthSessionDto>(plainBytes, RpcJsonOptions.Default);
        }
        catch (CryptographicException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void ClearSessionCore()
    {
        if (File.Exists(AuthFilePath))
        {
            File.Delete(AuthFilePath);
        }

        if (!OperatingSystem.IsWindows())
        {
            _posixSecretStore.DeleteSecretAsync(PosixAuthSecretKey).GetAwaiter().GetResult();
        }
    }

    public async Task<AppSettings> LoadSettingsAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await LoadSettingsCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<AppSettings> SaveSettingsAsync(AppSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var normalized = NormalizeSettings(settings, strictTheme: true, strictPermissionMode: true, strictApiBaseUrl: true);

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await SaveSettingsCoreAsync(normalized, ct).ConfigureAwait(false);
            return normalized;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<AppSettings> UpdateSettingsAsync(SaveSettingsRequest patch, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(patch);

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await LoadSettingsCoreAsync(ct).ConfigureAwait(false);
            var merged = current with
            {
                Theme = patch.Theme ?? current.Theme,
                ApiBaseUrl = patch.ApiBaseUrl ?? current.ApiBaseUrl,
                LastWorkspacePath = patch.LastWorkspacePath ?? current.LastWorkspacePath,
                SidebarCollapsed = patch.SidebarCollapsed ?? current.SidebarCollapsed,
                PermissionMode = patch.PermissionMode ?? current.PermissionMode
            };

            var normalized = NormalizeSettings(
                merged,
                strictTheme: patch.Theme is not null,
                strictPermissionMode: patch.PermissionMode is not null,
                strictApiBaseUrl: patch.ApiBaseUrl is not null);
            await SaveSettingsCoreAsync(normalized, ct).ConfigureAwait(false);
            return normalized;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private async Task<AppSettings> LoadSettingsCoreAsync(CancellationToken ct)
    {
        if (!File.Exists(SettingsFilePath))
        {
            if (_cachedSettingsFileMissing && _cachedSettings is not null)
            {
                return _cachedSettings;
            }

            var defaults = new AppSettings();
            RememberSettingsCache(defaults, fileMissing: true, mtimeUtc: null);
            return defaults;
        }

        var mtime = File.GetLastWriteTimeUtc(SettingsFilePath);
        if (!_cachedSettingsFileMissing &&
            _cachedSettings is not null &&
            _cachedSettingsMtimeUtc.HasValue &&
            _cachedSettingsMtimeUtc.Value == mtime)
        {
            return _cachedSettings;
        }

        var json = await File.ReadAllTextAsync(SettingsFilePath, ct).ConfigureAwait(false);
        Interlocked.Increment(ref _settingsDiskReadCount);
        try
        {
            var loaded = JsonSerializer.Deserialize<AppSettings>(json, RpcJsonOptions.Default);
            var normalized = loaded is null
                ? new AppSettings()
                : NormalizeSettings(loaded, strictTheme: false, strictPermissionMode: false);
            RememberSettingsCache(normalized, fileMissing: false, mtime);
            return normalized;
        }
        catch (JsonException)
        {
            var defaults = new AppSettings();
            RememberSettingsCache(defaults, fileMissing: false, mtime);
            return defaults;
        }
    }

    private async Task SaveSettingsCoreAsync(AppSettings settings, CancellationToken ct)
    {
        Directory.CreateDirectory(_baseDirectory);
        var json = JsonSerializer.Serialize(settings, RpcJsonOptions.Default);
        await File.WriteAllTextAsync(SettingsFilePath, json, Encoding.UTF8, ct).ConfigureAwait(false);
        var mtime = File.Exists(SettingsFilePath) ? File.GetLastWriteTimeUtc(SettingsFilePath) : (DateTime?)null;
        RememberSettingsCache(settings, fileMissing: false, mtime);
    }

    private void RememberSettingsCache(AppSettings settings, bool fileMissing, DateTime? mtimeUtc)
    {
        _cachedSettings = settings;
        _cachedSettingsFileMissing = fileMissing;
        _cachedSettingsMtimeUtc = mtimeUtc;
    }

    public const string DefaultOfficialApiBaseUrl = "https://work.funny.gs.cn";

    public static bool IsLoopbackHttpAllowedByBuild
    {
        get
        {
#if DEBUG
            return true;
#else
            return false;
#endif
        }
    }

    public static bool TryValidateApiBaseUrl(string? rawUrl, bool allowLoopbackHttp, out string normalizedUrl, out string? error)
    {
        normalizedUrl = DefaultOfficialApiBaseUrl;
        error = null;

        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return true;
        }

        var trimmed = rawUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            error = $"Invalid API base URL '{rawUrl}'.";
            return false;
        }

        if (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            normalizedUrl = trimmed;
            return true;
        }

        var isLoopbackHttp = allowLoopbackHttp &&
                             string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                             (uri.IsLoopback ||
                              string.Equals(uri.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase));

        if (isLoopbackHttp)
        {
            normalizedUrl = trimmed;
            return true;
        }

        error = allowLoopbackHttp
            ? $"API base URL must use https:// (or http://127.0.0.1 in Debug builds): '{rawUrl}'."
            : $"API base URL must use https:// in Release builds: '{rawUrl}'.";
        return false;
    }

    private static AppSettings NormalizeSettings(
        AppSettings settings,
        bool strictTheme,
        bool strictPermissionMode = false,
        bool strictApiBaseUrl = false)
    {
        var theme = settings.Theme?.Trim();
        if (!ThemeNames.IsValid(theme))
        {
            if (strictTheme)
            {
                throw new ArgumentException($"Unsupported theme '{settings.Theme}'. Allowed: {string.Join(", ", ThemeNames.All)}.", nameof(settings));
            }
            theme = ThemeNames.WarmJade;
        }

        if (!PermissionModes.TryNormalize(settings.PermissionMode, out var permissionMode))
        {
            if (strictPermissionMode)
            {
                throw new ArgumentException(
                    $"Unsupported permissionMode '{settings.PermissionMode}'. Allowed: {PermissionModes.Plan}, {PermissionModes.ReadOnly}, {PermissionModes.Default}, {PermissionModes.AcceptEdits}, {PermissionModes.AutoExecute}, {PermissionModes.DontAsk}.",
                    nameof(settings));
            }
            permissionMode = PermissionModes.Default;
        }

        if (!TryValidateApiBaseUrl(settings.ApiBaseUrl, IsLoopbackHttpAllowedByBuild, out var apiBaseUrl, out var urlError))
        {
            if (strictApiBaseUrl)
            {
                throw new ArgumentException(urlError, nameof(settings));
            }
            apiBaseUrl = DefaultOfficialApiBaseUrl;
        }

        return settings with
        {
            Theme = theme!,
            ApiBaseUrl = apiBaseUrl,
            PermissionMode = permissionMode
        };
    }

    private static byte[] ProtectBytes(byte[] plainBytes)
    {
        if (OperatingSystem.IsWindows())
        {
            return ProtectedData.Protect(plainBytes, Entropy, DataProtectionScope.CurrentUser);
        }

        return plainBytes;
    }

    private static byte[] UnprotectBytes(byte[] protectedBytes)
    {
        if (OperatingSystem.IsWindows())
        {
            return ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
        }

        return protectedBytes;
    }
}
