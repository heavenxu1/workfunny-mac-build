using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Updates;

namespace WorkFunny.Host.Services;

/// <summary>
/// Checks {apiBase}/downloads/latest.yml on startup and every 4 hours,
/// notifies Vue 3 via app.updateAvailable, downloads .exe with app.updateProgress,
/// verifies SHA-512 and Windows Authenticode publisher certificate pinning,
/// launches installer and gracefully exits old process.
/// </summary>
public sealed class AppUpdateService : IDisposable
{
    public const string DefaultLatestYmlUrl = "https://work.funny.gs.cn/downloads/latest.yml";

    private readonly AppUpdateClient _client;
    private readonly Func<string, AuthenticodeVerificationResult>? _authenticodeVerifier;
    private readonly Action? _onRequestForceExit;
    private readonly string _downloadDir;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateLock = new();
    private readonly object _launchLock = new();

    private PeriodicTimer? _timer;
    private CancellationTokenSource? _loopCts;
    private AppUpdateManifestDto? _latestManifest;
    private string? _downloadedInstallerPath;
    private string? _downloadedInstallerSha512;

    public AppUpdateService(
        HttpClient httpClient,
        string? downloadDir = null,
        AuthenticodePinningVerifier? authenticodeVerifier = null)
        : this(
            httpClient,
            downloadDir,
            (authenticodeVerifier ?? new AuthenticodePinningVerifier()).Verify)
    {
    }

    public AppUpdateService(
        HttpClient httpClient,
        string? downloadDir,
        Func<string, AuthenticodeVerificationResult>? authenticodeVerifier,
        Action? onRequestForceExit = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _authenticodeVerifier = authenticodeVerifier;
        _onRequestForceExit = onRequestForceExit;
        _client = new AppUpdateClient(httpClient, _authenticodeVerifier);
        _downloadDir = string.IsNullOrWhiteSpace(downloadDir)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WorkFunny",
                "updates")
            : downloadDir;
    }

    public string CurrentVersion
    {
        get
        {
            var ver = Assembly.GetExecutingAssembly().GetName().Version;
            return ver is not null ? $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}" : "3.2.0";
        }
    }

    public AppUpdateManifestDto? LatestManifest
    {
        get
        {
            lock (_stateLock)
            {
                return _latestManifest;
            }
        }
    }

    public event Action<AppUpdateAvailableEvent>? UpdateAvailable;
    public event Action<AppUpdateProgressEvent>? UpdateProgress;

    public void StartPeriodicChecks(Func<Task<string>> getApiBaseUrl, CancellationToken shutdownCt)
    {
        _loopCts?.Cancel();
        _loopCts?.Dispose();
        _loopCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownCt);
        var ct = _loopCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                // Initial silent check shortly after launch
                await Task.Delay(TimeSpan.FromSeconds(4), ct).ConfigureAwait(false);
                var apiBase = await getApiBaseUrl().ConfigureAwait(false);
                await CheckForUpdateAsync(ResolveLatestYmlUrl(apiBase), ct).ConfigureAwait(false);

                _timer = new PeriodicTimer(TimeSpan.FromHours(4));
                while (await _timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                {
                    apiBase = await getApiBaseUrl().ConfigureAwait(false);
                    await CheckForUpdateAsync(ResolveLatestYmlUrl(apiBase), ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Shutdown
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[AppUpdateService] Periodic check loop error: {ex.Message}");
            }
        }, ct);
    }

    public async Task<AppUpdateAvailableEvent?> CheckForUpdateAsync(string? latestYmlUrl = null, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var url = string.IsNullOrWhiteSpace(latestYmlUrl) ? DefaultLatestYmlUrl : latestYmlUrl;
            var manifest = await _client.FetchLatestManifestAsync(url, ct).ConfigureAwait(false);
            if (manifest is null)
            {
                return null;
            }

            if (!AppUpdateClient.IsNewerSemVer(manifest.Version, CurrentVersion))
            {
                return null;
            }

            lock (_stateLock)
            {
                _latestManifest = manifest;
            }
            var evt = new AppUpdateAvailableEvent(
                CurrentVersion,
                manifest.Version,
                manifest.DownloadUrl,
                manifest.Sha512,
                manifest.SizeBytes,
                manifest.ReleaseDate,
                manifest.FileName);
            UpdateAvailable?.Invoke(evt);
            return evt;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AppUpdateService] Check failed: {ex.Message}");
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string> DownloadLatestAndInstallAsync(bool launchInstaller = true, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        string installerPath;
        try
        {
            AppUpdateManifestDto manifest;
            lock (_stateLock)
            {
                manifest = _latestManifest
                    ?? throw new InvalidOperationException("No pending update manifest found.");
            }

            installerPath = await _client.DownloadAndVerifyInstallerAsync(
                manifest,
                _downloadDir,
                progress => UpdateProgress?.Invoke(progress),
                ct).ConfigureAwait(false);

            lock (_stateLock)
            {
                _downloadedInstallerPath = installerPath;
                _downloadedInstallerSha512 = manifest.Sha512;
            }
        }
        catch
        {
            lock (_stateLock)
            {
                _downloadedInstallerPath = null;
                _downloadedInstallerSha512 = null;
            }
            throw;
        }
        finally
        {
            _gate.Release();
        }

        if (launchInstaller)
        {
            LaunchInstallerAndExit(installerPath);
        }

        return installerPath;
    }

    public void LaunchInstallerAndExit(string? installerPath = null)
    {
        lock (_launchLock)
        {
            string? target;
            string? expectedSha512;
            lock (_stateLock)
            {
                target = installerPath ?? _downloadedInstallerPath;
                if (installerPath is null ||
                    string.Equals(target, _downloadedInstallerPath, StringComparison.OrdinalIgnoreCase))
                {
                    expectedSha512 = _downloadedInstallerSha512 ?? _latestManifest?.Sha512;
                }
                else
                {
                    expectedSha512 = _latestManifest?.Sha512;
                }
            }

            if (string.IsNullOrWhiteSpace(target) || !File.Exists(target))
            {
                throw new FileNotFoundException("Downloaded installer executable was not found.", target);
            }

            var requireSha512 = installerPath is null || !string.IsNullOrWhiteSpace(expectedSha512);
            if (requireSha512 &&
                (string.IsNullOrWhiteSpace(expectedSha512) || !AppUpdateClient.VerifySha512(target, expectedSha512)))
            {
                CleanupRejectedInstaller(target);
                throw new InvalidOperationException("Installer SHA-512 checksum verification failed before launch.");
            }

            if (_authenticodeVerifier is not null)
            {
                var authResult = _authenticodeVerifier(target);
                if (!authResult.IsValid)
                {
                    CleanupRejectedInstaller(target);
                    throw new InvalidOperationException(
                        authResult.ErrorReason ?? "Installer Authenticode signature and publisher certificate pinning verification failed before launch.");
                }
            }

            if (!File.Exists(target) ||
                (requireSha512 && !AppUpdateClient.VerifySha512(target, expectedSha512!)))
            {
                CleanupRejectedInstaller(target);
                throw new InvalidOperationException("Installer verification failed immediately before launch.");
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = target,
                UseShellExecute = true
            });

            if (_onRequestForceExit is not null)
            {
                _onRequestForceExit();
            }
            else
            {
                Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    Application.Current.Shutdown(0);
                });
            }
        }
    }

    private void CleanupRejectedInstaller(string target)
    {
        try
        {
            if (File.Exists(target))
            {
                File.Delete(target);
            }
        }
        catch
        {
            // Ignore best-effort cleanup failure.
        }

        lock (_stateLock)
        {
            if (string.Equals(target, _downloadedInstallerPath, StringComparison.OrdinalIgnoreCase))
            {
                _downloadedInstallerPath = null;
                _downloadedInstallerSha512 = null;
            }
        }
    }

    public static string ResolveLatestYmlUrl(string? apiBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(apiBaseUrl))
        {
            return DefaultLatestYmlUrl;
        }

        return $"{apiBaseUrl.TrimEnd('/')}/downloads/latest.yml";
    }

    public void Dispose()
    {
        _loopCts?.Cancel();
        _loopCts?.Dispose();
        _timer?.Dispose();
        _gate.Dispose();
    }
}
