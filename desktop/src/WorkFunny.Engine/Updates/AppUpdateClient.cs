using System.Security.Cryptography;
using System.Text.RegularExpressions;
using WorkFunny.Contracts.Dto;

namespace WorkFunny.Engine.Updates;

/// <summary>
/// Pure .NET 10 update manifest parser, SemVer comparer, and SHA-512 + optional Authenticode-pinned installer downloader.
/// </summary>
public sealed class AppUpdateClient
{
    public const string DefaultDownloadsBaseUrl = "https://work.funny.gs.cn/downloads/";

    private readonly HttpClient _http;
    private readonly Func<string, AuthenticodeVerificationResult>? _authenticodeVerifier;

    public AppUpdateClient(
        HttpClient http,
        Func<string, AuthenticodeVerificationResult>? authenticodeVerifier = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _authenticodeVerifier = authenticodeVerifier;
    }

    public AppUpdateClient(HttpClient http, AuthenticodePinningVerifier authenticodeVerifier)
        : this(http, (authenticodeVerifier ?? throw new ArgumentNullException(nameof(authenticodeVerifier))).Verify)
    {
    }

    public async Task<AppUpdateManifestDto?> FetchLatestManifestAsync(string latestYmlUrl, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync(latestYmlUrl, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }

        var yaml = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var baseDirUrl = latestYmlUrl;
        var lastSlash = baseDirUrl.LastIndexOf('/');
        baseDirUrl = lastSlash >= 0 ? baseDirUrl[..(lastSlash + 1)] : DefaultDownloadsBaseUrl;

        return ParseLatestYml(yaml, baseDirUrl);
    }

    public async Task<string> DownloadAndVerifyInstallerAsync(
        AppUpdateManifestDto manifest,
        string destinationDirectory,
        Action<AppUpdateProgressEvent>? onProgress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        Directory.CreateDirectory(destinationDirectory);

        var fileName = !string.IsNullOrWhiteSpace(manifest.FileName)
            ? Path.GetFileName(manifest.FileName)
            : $"WorkFunny-Setup-{manifest.Version}.exe";
        if (!fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            fileName += ".exe";
        }

        var finalPath = Path.Combine(destinationDirectory, fileName);

        if (File.Exists(finalPath) && !string.IsNullOrWhiteSpace(manifest.Sha512))
        {
            var cachedShaOk = await VerifySha512Async(finalPath, manifest.Sha512, ct).ConfigureAwait(false);
            var cachedAuthOk = cachedShaOk && (_authenticodeVerifier is null || _authenticodeVerifier(finalPath).IsValid);
            if (cachedAuthOk)
            {
                var cachedSize = new FileInfo(finalPath).Length;
                onProgress?.Invoke(new AppUpdateProgressEvent(manifest.Version, cachedSize, cachedSize, 100, "ready"));
                return finalPath;
            }
        }

        var tempPath = finalPath + $".{Guid.NewGuid():N}.part";

        try
        {
            using var resp = await _http.GetAsync(manifest.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            var totalBytes = resp.Content.Headers.ContentLength ?? manifest.SizeBytes;
            long downloaded = 0;

            onProgress?.Invoke(new AppUpdateProgressEvent(manifest.Version, 0, totalBytes, 0, "downloading"));

            await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var dst = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                var lastReportTick = Environment.TickCount64;
                int read;
                while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    downloaded += read;

                    if (Environment.TickCount64 - lastReportTick >= 150 || (totalBytes > 0 && downloaded >= totalBytes))
                    {
                        var pct = totalBytes > 0 ? Math.Round(Math.Min(100.0, downloaded * 100.0 / totalBytes), 1) : 0;
                        onProgress?.Invoke(new AppUpdateProgressEvent(manifest.Version, downloaded, totalBytes, pct, "downloading"));
                        lastReportTick = Environment.TickCount64;
                    }
                }
            }

            onProgress?.Invoke(new AppUpdateProgressEvent(manifest.Version, downloaded, totalBytes > 0 ? totalBytes : downloaded, 100, "verifying"));

            if (string.IsNullOrWhiteSpace(manifest.Sha512))
            {
                throw new InvalidOperationException("Installer SHA-512 checksum is required in update manifest.");
            }

            var verified = await VerifySha512Async(tempPath, manifest.Sha512, ct).ConfigureAwait(false);
            if (!verified)
            {
                throw new InvalidOperationException("Installer SHA-512 checksum verification failed.");
            }

            if (_authenticodeVerifier is not null)
            {
                var authResult = _authenticodeVerifier(tempPath);
                if (!authResult.IsValid)
                {
                    throw new InvalidOperationException(
                        authResult.ErrorReason ?? "Installer Authenticode signature and publisher certificate pinning verification failed.");
                }
            }

            File.Move(tempPath, finalPath, overwrite: true);
            onProgress?.Invoke(new AppUpdateProgressEvent(manifest.Version, downloaded, totalBytes > 0 ? totalBytes : downloaded, 100, "ready"));
            return finalPath;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            onProgress?.Invoke(new AppUpdateProgressEvent(manifest.Version, 0, manifest.SizeBytes, 0, "error", ex.Message));
            throw;
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* ignore cleanup failure */ }
            }
        }
    }

    public static AppUpdateManifestDto? ParseLatestYml(string yaml, string baseDownloadUrl = DefaultDownloadsBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(yaml))
        {
            return null;
        }

        string? version = null;
        string? topPath = null;
        string? topSha512 = null;
        string? fileUrl = null;
        string? fileSha512 = null;
        long fileSize = 0;
        string? releaseDate = null;
        var inFiles = false;

        foreach (var rawLine in yaml.Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
            {
                continue;
            }

            if (trimmed.StartsWith("files:", StringComparison.OrdinalIgnoreCase))
            {
                inFiles = true;
                continue;
            }

            if (!rawLine.StartsWith(' ') && !rawLine.StartsWith('\t') && !trimmed.StartsWith('-'))
            {
                inFiles = false;
            }

            var line = trimmed.TrimStart('-').Trim();
            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var key = line[..colon].Trim();
            var val = StripQuotes(line[(colon + 1)..].Trim());

            if (inFiles)
            {
                switch (key.ToLowerInvariant())
                {
                    case "url":
                        fileUrl ??= val;
                        break;
                    case "sha512":
                        fileSha512 ??= val;
                        break;
                    case "size":
                        if (fileSize == 0 && long.TryParse(val, out var sz))
                        {
                            fileSize = sz;
                        }
                        break;
                }
            }
            else
            {
                switch (key.ToLowerInvariant())
                {
                    case "version":
                        version = val;
                        break;
                    case "path":
                        topPath = val;
                        break;
                    case "sha512":
                        topSha512 = val;
                        break;
                    case "releasedate":
                        releaseDate = val;
                        break;
                    case "size":
                        if (fileSize == 0 && long.TryParse(val, out var sz))
                        {
                            fileSize = sz;
                        }
                        break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(version))
        {
            return null;
        }

        var rawUrl = !string.IsNullOrWhiteSpace(fileUrl) ? fileUrl : topPath;
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return null;
        }

        var resolvedUrl = Uri.TryCreate(rawUrl, UriKind.Absolute, out var abs) && (abs.Scheme == "http" || abs.Scheme == "https")
            ? abs.ToString()
            : $"{baseDownloadUrl.TrimEnd('/')}/{rawUrl.TrimStart('/')}";

        var sha512 = !string.IsNullOrWhiteSpace(fileSha512) ? fileSha512 : (topSha512 ?? string.Empty);
        var fileName = Path.GetFileName(rawUrl.Split('?')[0]);

        return new AppUpdateManifestDto(version, resolvedUrl, sha512, fileSize, releaseDate, fileName);
    }

    public static bool VerifySha512(string filePath, string expectedSha512)
    {
        if (string.IsNullOrWhiteSpace(expectedSha512) || !File.Exists(filePath))
        {
            return false;
        }

        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: false);
        var hashBytes = SHA512.HashData(stream);
        return MatchesSha512Hash(hashBytes, expectedSha512);
    }

    public static async Task<bool> VerifySha512Async(string filePath, string expectedSha512, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(expectedSha512) || !File.Exists(filePath))
        {
            return false;
        }

        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hashBytes = await SHA512.HashDataAsync(stream, ct).ConfigureAwait(false);
        return MatchesSha512Hash(hashBytes, expectedSha512);
    }

    private static bool MatchesSha512Hash(byte[] hashBytes, string expectedSha512)
    {
        var actualBase64 = Convert.ToBase64String(hashBytes);
        var actualHex = Convert.ToHexString(hashBytes).ToLowerInvariant();
        var expected = expectedSha512.Trim();

        return string.Equals(actualBase64, expected, StringComparison.Ordinal)
            || string.Equals(actualHex, expected, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsNewerSemVer(string candidateVersion, string currentVersion)
        => CompareSemVer(candidateVersion, currentVersion) > 0;

    public static int CompareSemVer(string left, string right)
    {
        var l = ParseSemVer(left);
        var r = ParseSemVer(right);

        var cmp = l.Major.CompareTo(r.Major);
        if (cmp != 0) return cmp;
        cmp = l.Minor.CompareTo(r.Minor);
        if (cmp != 0) return cmp;
        cmp = l.Patch.CompareTo(r.Patch);
        if (cmp != 0) return cmp;

        if (string.IsNullOrEmpty(l.PreRelease) && string.IsNullOrEmpty(r.PreRelease)) return 0;
        if (string.IsNullOrEmpty(l.PreRelease)) return 1;
        if (string.IsNullOrEmpty(r.PreRelease)) return -1;

        var lp = l.PreRelease.Split('.');
        var rp = r.PreRelease.Split('.');
        var len = Math.Max(lp.Length, rp.Length);
        for (var i = 0; i < len; i++)
        {
            if (i >= lp.Length) return -1;
            if (i >= rp.Length) return 1;

            var liIsNum = int.TryParse(lp[i], out var liNum);
            var riIsNum = int.TryParse(rp[i], out var riNum);
            if (liIsNum && riIsNum)
            {
                cmp = liNum.CompareTo(riNum);
                if (cmp != 0) return cmp;
            }
            else if (liIsNum != riIsNum)
            {
                return liIsNum ? -1 : 1;
            }
            else
            {
                cmp = string.Compare(lp[i], rp[i], StringComparison.OrdinalIgnoreCase);
                if (cmp != 0) return cmp;
            }
        }

        return 0;
    }

    private static (int Major, int Minor, int Patch, string PreRelease) ParseSemVer(string version)
    {
        var clean = (version ?? string.Empty).Trim().TrimStart('v', 'V');
        var plusIdx = clean.IndexOf('+');
        if (plusIdx >= 0)
        {
            clean = clean[..plusIdx];
        }

        var pre = string.Empty;
        var dashIdx = clean.IndexOf('-');
        if (dashIdx >= 0)
        {
            pre = clean[(dashIdx + 1)..];
            clean = clean[..dashIdx];
        }

        var parts = clean.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var major = parts.Length > 0 && int.TryParse(Regex.Match(parts[0], @"^\d+").Value, out var maj) ? maj : 0;
        var minor = parts.Length > 1 && int.TryParse(Regex.Match(parts[1], @"^\d+").Value, out var min) ? min : 0;
        var patch = parts.Length > 2 && int.TryParse(Regex.Match(parts[2], @"^\d+").Value, out var pat) ? pat : 0;

        return (major, minor, patch, pre);
    }

    private static string StripQuotes(string value)
    {
        if (value.Length >= 2 &&
            ((value[0] == '\'' && value[^1] == '\'') || (value[0] == '"' && value[^1] == '"')))
        {
            return value[1..^1];
        }
        return value;
    }
}
