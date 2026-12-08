using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WorkFunny.Host.Services;

/// <summary>
/// Scheme B UI hot-update service:
/// - Built-in wwwroot/ fallback
/// - %LocalAppData%\WorkFunny\ui\active.json pointer
/// - Async manifest check, Ed25519 signature + anti-downgrade + SHA-256 verification, atomic switch
/// - 5-second first-screen heartbeat auto-rollback to built-in wwwroot/
/// </summary>
public sealed class UiUpdateService : IDisposable
{
    private const string ManifestDomainSeparator = "workfunny-ui-manifest-v1";
    private const string Ed25519Prefix = "ed25519:";

    /// <summary>
    /// Default WorkFunny UI hot-update Ed25519 public key allowlist (32-byte raw keys in hex or base64).
    /// Intentionally empty until the official production UI signing key is provisioned;
    /// verification remains strictly fail-closed when empty.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultPinnedPublicKeys = Array.Empty<string>();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly HttpClient _httpClient;
    private readonly string _builtInWwwRoot;
    private readonly string _uiCacheRoot;
    private readonly string _activePointerPath;
    private readonly IReadOnlyList<byte[]> _pinnedPublicKeys;

    private CancellationTokenSource? _heartbeatWatchdogCts;
    private bool _heartbeatReceived;
    private bool _usingUpdatedUi;
    private string? _activeVersion;

    public UiUpdateService(HttpClient? httpClient = null)
        : this(httpClient, builtInWwwRoot: null, uiCacheRoot: null, pinnedEd25519PublicKeys: null)
    {
    }

    public UiUpdateService(
        HttpClient? httpClient,
        string? builtInWwwRoot,
        string? uiCacheRoot,
        IEnumerable<string>? pinnedEd25519PublicKeys)
    {
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _builtInWwwRoot = string.IsNullOrWhiteSpace(builtInWwwRoot)
            ? Path.Combine(AppContext.BaseDirectory, "wwwroot")
            : builtInWwwRoot;
        _uiCacheRoot = string.IsNullOrWhiteSpace(uiCacheRoot)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WorkFunny",
                "ui")
            : uiCacheRoot;
        _activePointerPath = Path.Combine(_uiCacheRoot, "active.json");
        _pinnedPublicKeys = ParsePinnedPublicKeys(pinnedEd25519PublicKeys ?? DefaultPinnedPublicKeys);
        _activeVersion = ReadBuiltInVersion();
    }

    public string BuiltInWwwRoot => _builtInWwwRoot;
    public bool IsUsingUpdatedUi => _usingUpdatedUi;
    public string? ActiveVersion => _activeVersion;

    public event Action<string>? UpdateReady;

    /// <summary>
    /// Resolves the initial UI root folder on startup.
    /// Returns the active hot-updated folder if valid, otherwise falls back to built-in wwwroot/.
    /// </summary>
    public string ResolveInitialUiRootDir()
    {
        try
        {
            if (File.Exists(_activePointerPath))
            {
                var json = File.ReadAllText(_activePointerPath);
                var pointer = JsonSerializer.Deserialize<ActiveUiPointer>(json, JsonOptions);
                if (pointer is not null &&
                    !string.IsNullOrWhiteSpace(pointer.Path) &&
                    Directory.Exists(pointer.Path) &&
                    File.Exists(Path.Combine(pointer.Path, "index.html")))
                {
                    _usingUpdatedUi = true;
                    _heartbeatReceived = false;
                    _activeVersion = pointer.Version;
                    return pointer.Path;
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[UiUpdateService] Failed to read active.json, falling back to built-in wwwroot: {ex.Message}");
        }

        _usingUpdatedUi = false;
        _activeVersion = ReadBuiltInVersion();
        return _builtInWwwRoot;
    }

    /// <summary>
    /// Starts a 5-second watchdog when running a hot-updated UI bundle.
    /// If the frontend does not send `app.heartbeat` within 5 seconds, automatically rolls back to built-in wwwroot/.
    /// </summary>
    public void StartHeartbeatWatchdog(Action<string> onRollbackToBuiltIn)
    {
        if (!_usingUpdatedUi || _heartbeatReceived)
        {
            return;
        }

        _heartbeatWatchdogCts?.Cancel();
        _heartbeatWatchdogCts?.Dispose();
        _heartbeatWatchdogCts = new CancellationTokenSource();
        var token = _heartbeatWatchdogCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
                if (_heartbeatReceived || token.IsCancellationRequested)
                {
                    return;
                }

                Debug.WriteLine("[UiUpdateService] First-screen heartbeat timeout (5s). Rolling back to built-in wwwroot/.");
                RollbackToBuiltIn();
                onRollbackToBuiltIn(_builtInWwwRoot);
            }
            catch (OperationCanceledException)
            {
                // Heartbeat received in time.
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[UiUpdateService] Heartbeat watchdog error: {ex.Message}");
            }
        }, token);
    }

    /// <summary>
    /// Marks that the frontend has rendered and sent `app.heartbeat`.
    /// Cancels the rollback watchdog.
    /// </summary>
    public void NotifyHeartbeat()
    {
        _heartbeatReceived = true;
        _heartbeatWatchdogCts?.Cancel();
    }

    /// <summary>
    /// Clears active.json so current and future launches use built-in wwwroot/.
    /// </summary>
    public void RollbackToBuiltIn()
    {
        _usingUpdatedUi = false;
        _activeVersion = ReadBuiltInVersion();
        try
        {
            if (File.Exists(_activePointerPath))
            {
                File.Delete(_activePointerPath);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[UiUpdateService] Failed to delete active.json during rollback: {ex.Message}");
        }
    }

    /// <summary>
    /// Asynchronously checks GET {apiBase}/api/v1/desktop/ui-manifest,
    /// verifies Ed25519 signature against pinned public keys, enforces SemVer anti-downgrade,
    /// verifies SHA-256, extracts to %LocalAppData%\WorkFunny\ui\{uiVersion}\,
    /// and atomically updates active.json.
    /// </summary>
    public async Task CheckForUpdatesAsync(
        string apiBaseUrl,
        string currentHostVersion,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(apiBaseUrl))
        {
            return;
        }

        try
        {
            var manifestUrl = $"{apiBaseUrl.TrimEnd('/')}/api/v1/desktop/ui-manifest";
            using var response = await _httpClient.GetAsync(manifestUrl, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var manifest = JsonSerializer.Deserialize<UiManifestDto>(json, JsonOptions);
            if (manifest is null ||
                string.IsNullOrWhiteSpace(manifest.UiVersion) ||
                string.IsNullOrWhiteSpace(manifest.BundleUrl) ||
                string.IsNullOrWhiteSpace(manifest.Sha256) ||
                string.IsNullOrWhiteSpace(manifest.Ed25519Signature))
            {
                Debug.WriteLine("[UiUpdateService] Manifest missing required fields or Ed25519 signature (fail-closed).");
                return;
            }

            if (!VerifyManifestSignature(manifest))
            {
                Debug.WriteLine($"[UiUpdateService] Ed25519 signature verification failed for UI {manifest.UiVersion} (fail-closed).");
                return;
            }

            if (!IsVersionCompatible(currentHostVersion, manifest.MinHostVersion))
            {
                Debug.WriteLine($"[UiUpdateService] UI {manifest.UiVersion} requires host >= {manifest.MinHostVersion} (current {currentHostVersion}).");
                return;
            }

            var currentVersion = _activeVersion ?? ReadBuiltInVersion();
            if (!IsNewerVersion(manifest.UiVersion, currentVersion))
            {
                Debug.WriteLine($"[UiUpdateService] Rejected UI {manifest.UiVersion}: not newer than current version {currentVersion ?? "<none>"} (anti-downgrade).");
                return;
            }

            Directory.CreateDirectory(_uiCacheRoot);
            var targetDir = Path.Combine(_uiCacheRoot, SanitizeVersionFolder(manifest.UiVersion));
            var stagingDir = targetDir + ".staging";
            var tempZip = Path.Combine(_uiCacheRoot, $"ui-bundle-{Guid.NewGuid():N}.zip");
            var tmpPointerPath = _activePointerPath + ".tmp";
            var committed = false;
            var createdTargetDir = false;

            try
            {
                // Download bundle
                using (var bundleResponse = await _httpClient.GetAsync(manifest.BundleUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
                {
                    bundleResponse.EnsureSuccessStatusCode();
                    await using var fs = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None);
                    await bundleResponse.Content.CopyToAsync(fs, cancellationToken).ConfigureAwait(false);
                }

                // Verify SHA-256
                var actualHash = await ComputeSha256HexAsync(tempZip, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(actualHash, manifest.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    Debug.WriteLine($"[UiUpdateService] SHA-256 mismatch for UI {manifest.UiVersion}. Expected {manifest.Sha256}, got {actualHash}.");
                    return;
                }

                // Extract to staging folder then move atomically
                if (Directory.Exists(stagingDir))
                {
                    Directory.Delete(stagingDir, recursive: true);
                }

                ZipFile.ExtractToDirectory(tempZip, stagingDir, overwriteFiles: true);

                if (!File.Exists(Path.Combine(stagingDir, "index.html")))
                {
                    Debug.WriteLine($"[UiUpdateService] Extracted UI bundle {manifest.UiVersion} missing index.html.");
                    return;
                }

                if (Directory.Exists(targetDir))
                {
                    Directory.Delete(targetDir, recursive: true);
                }

                Directory.Move(stagingDir, targetDir);
                createdTargetDir = true;

                // Atomic switch of active.json
                var pointer = new ActiveUiPointer
                {
                    Version = manifest.UiVersion,
                    Path = targetDir,
                    Sha256 = actualHash,
                    UpdatedAtUtc = DateTimeOffset.UtcNow
                };

                var pointerJson = JsonSerializer.Serialize(pointer, JsonOptions);
                await File.WriteAllTextAsync(tmpPointerPath, pointerJson, cancellationToken).ConfigureAwait(false);
                File.Move(tmpPointerPath, _activePointerPath, overwrite: true);

                committed = true;
                _activeVersion = manifest.UiVersion;
                UpdateReady?.Invoke(manifest.UiVersion);
            }
            finally
            {
                if (File.Exists(tempZip))
                {
                    try { File.Delete(tempZip); } catch { /* ignore */ }
                }
                if (Directory.Exists(stagingDir))
                {
                    try { Directory.Delete(stagingDir, recursive: true); } catch { /* ignore */ }
                }
                if (File.Exists(tmpPointerPath))
                {
                    try { File.Delete(tmpPointerPath); } catch { /* ignore */ }
                }
                if (!committed && createdTargetDir && Directory.Exists(targetDir))
                {
                    try { Directory.Delete(targetDir, recursive: true); } catch { /* ignore */ }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[UiUpdateService] Update check skipped/failed: {ex.Message}");
        }
    }

    public static byte[] BuildCanonicalManifestPayload(
        string uiVersion,
        string? minHostVersion,
        string bundleUrl,
        string sha256Hex)
    {
        var canonical = string.Join(
            '\n',
            ManifestDomainSeparator,
            uiVersion.Trim(),
            minHostVersion?.Trim() ?? string.Empty,
            bundleUrl.Trim(),
            sha256Hex.Trim().ToLowerInvariant());
        return Encoding.UTF8.GetBytes(canonical);
    }

    public static bool VerifyEd25519(
        ReadOnlySpan<byte> publicKey,
        ReadOnlySpan<byte> message,
        ReadOnlySpan<byte> signature)
        => Ed25519Verifier.Verify(publicKey, message, signature);

    private bool VerifyManifestSignature(UiManifestDto manifest)
    {
        if (_pinnedPublicKeys.Count == 0)
        {
            return false;
        }

        if (!TryDecodeBytes(manifest.Ed25519Signature, 64, out var signatureBytes))
        {
            return false;
        }

        var payload = BuildCanonicalManifestPayload(
            manifest.UiVersion,
            manifest.MinHostVersion,
            manifest.BundleUrl,
            manifest.Sha256);

        foreach (var publicKey in _pinnedPublicKeys)
        {
            if (Ed25519Verifier.Verify(publicKey, payload, signatureBytes))
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<byte[]> ParsePinnedPublicKeys(IEnumerable<string> rawKeys)
    {
        var keys = new List<byte[]>();
        foreach (var raw in rawKeys)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var trimmed = raw.Trim();
            if (trimmed.StartsWith(Ed25519Prefix, StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed[Ed25519Prefix.Length..].Trim();
            }

            if (TryDecodeBytes(trimmed, 32, out var keyBytes))
            {
                keys.Add(keyBytes);
            }
        }

        return keys;
    }

    private static bool TryDecodeBytes(string? encoded, int expectedLength, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(encoded))
        {
            return false;
        }

        var trimmed = encoded.Trim();
        if (trimmed.Length == expectedLength * 2)
        {
            try
            {
                var hex = Convert.FromHexString(trimmed);
                if (hex.Length == expectedLength)
                {
                    bytes = hex;
                    return true;
                }
            }
            catch (FormatException)
            {
                // Fall through to base64 attempt.
            }
        }

        try
        {
            var decoded = Convert.FromBase64String(trimmed);
            if (decoded.Length == expectedLength)
            {
                bytes = decoded;
                return true;
            }
        }
        catch (FormatException)
        {
            return false;
        }

        return false;
    }

    private string? ReadBuiltInVersion()
    {
        try
        {
            var builtInManifest = Path.Combine(_builtInWwwRoot, "ui-manifest.json");
            if (!File.Exists(builtInManifest))
            {
                return null;
            }

            var json = File.ReadAllText(builtInManifest);
            var dto = JsonSerializer.Deserialize<UiManifestDto>(json, JsonOptions);
            return dto?.UiVersion;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string> ComputeSha256HexAsync(string filePath, CancellationToken ct)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static bool IsVersionCompatible(string currentHostVersion, string? minHostVersion)
    {
        if (string.IsNullOrWhiteSpace(minHostVersion))
        {
            return true;
        }

        if (SemVer.TryParse(currentHostVersion, out var current) &&
            SemVer.TryParse(minHostVersion, out var min))
        {
            return current >= min;
        }

        return false;
    }

    private static bool IsNewerVersion(string candidate, string? current)
    {
        if (!SemVer.TryParse(candidate, out var candVer))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(current))
        {
            return true;
        }

        if (!SemVer.TryParse(current, out var currVer))
        {
            return false;
        }

        return candVer > currVer;
    }

    private static string SanitizeVersionFolder(string version)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(version.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    public void Dispose()
    {
        _heartbeatWatchdogCts?.Cancel();
        _heartbeatWatchdogCts?.Dispose();
    }

    private sealed class ActiveUiPointer
    {
        public string Version { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        public DateTimeOffset UpdatedAtUtc { get; set; }
    }

    private sealed class UiManifestDto
    {
        [JsonPropertyName("uiVersion")]
        public string UiVersion { get; set; } = string.Empty;

        [JsonPropertyName("minHostVersion")]
        public string? MinHostVersion { get; set; }

        [JsonPropertyName("bundleUrl")]
        public string BundleUrl { get; set; } = string.Empty;

        [JsonPropertyName("sha256")]
        public string Sha256 { get; set; } = string.Empty;

        [JsonPropertyName("ed25519Signature")]
        public string? Ed25519Signature { get; set; }

        [JsonPropertyName("keyId")]
        public string? KeyId { get; set; }
    }

    private readonly record struct SemVer(int Major, int Minor, int Patch, string? Prerelease) : IComparable<SemVer>
    {
        public static bool TryParse(string? raw, out SemVer version)
        {
            version = default;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            var text = raw.Trim().TrimStart('v', 'V');
            var plusIdx = text.IndexOf('+');
            if (plusIdx >= 0)
            {
                text = text[..plusIdx];
            }

            string? prerelease = null;
            var dashIdx = text.IndexOf('-');
            if (dashIdx >= 0)
            {
                prerelease = text[(dashIdx + 1)..];
                if (string.IsNullOrWhiteSpace(prerelease))
                {
                    return false;
                }
                text = text[..dashIdx];
            }

            var parts = text.Split('.');
            if (parts.Length is < 2 or > 4)
            {
                return false;
            }

            if (!TryParsePart(parts[0], out var major) || !TryParsePart(parts[1], out var minor))
            {
                return false;
            }

            var patch = 0;
            if (parts.Length >= 3 && !TryParsePart(parts[2], out patch))
            {
                return false;
            }

            if (parts.Length == 4 && !TryParsePart(parts[3], out _))
            {
                return false;
            }

            version = new SemVer(major, minor, patch, prerelease);
            return true;
        }

        private static bool TryParsePart(string s, out int value)
        {
            if (string.IsNullOrEmpty(s) || s.Any(c => c < '0' || c > '9'))
            {
                value = 0;
                return false;
            }

            return int.TryParse(s, out value) && value >= 0;
        }

        public int CompareTo(SemVer other)
        {
            var cmp = Major.CompareTo(other.Major);
            if (cmp != 0) return cmp;
            cmp = Minor.CompareTo(other.Minor);
            if (cmp != 0) return cmp;
            cmp = Patch.CompareTo(other.Patch);
            if (cmp != 0) return cmp;

            if (Prerelease is null && other.Prerelease is null) return 0;
            if (Prerelease is null) return 1;
            if (other.Prerelease is null) return -1;

            var left = Prerelease.Split('.');
            var right = other.Prerelease.Split('.');
            var len = Math.Min(left.Length, right.Length);
            for (var i = 0; i < len; i++)
            {
                var lNum = int.TryParse(left[i], out var li);
                var rNum = int.TryParse(right[i], out var ri);
                cmp = (lNum, rNum) switch
                {
                    (true, true) => li.CompareTo(ri),
                    (true, false) => -1,
                    (false, true) => 1,
                    _ => string.Compare(left[i], right[i], StringComparison.Ordinal)
                };
                if (cmp != 0) return cmp;
            }

            return left.Length.CompareTo(right.Length);
        }

        public static bool operator >(SemVer left, SemVer right) => left.CompareTo(right) > 0;
        public static bool operator <(SemVer left, SemVer right) => left.CompareTo(right) < 0;
        public static bool operator >=(SemVer left, SemVer right) => left.CompareTo(right) >= 0;
        public static bool operator <=(SemVer left, SemVer right) => left.CompareTo(right) <= 0;
    }

    /// <summary>
    /// Pure managed RFC 8032 Ed25519 signature verifier.
    /// </summary>
    private static class Ed25519Verifier
    {
        private static readonly BigInteger P = (BigInteger.One << 255) - 19;
        private static readonly BigInteger L = (BigInteger.One << 252) + BigInteger.Parse("27742317777372353535851937790883648493");
        private static readonly BigInteger D = Mod(-121665 * ModInv(121666));
        private static readonly BigInteger TwoD = Mod(2 * D);
        private static readonly BigInteger SqrtM1 = BigInteger.ModPow(2, (P - 1) >> 2, P);
        private static readonly BigInteger ExpP3Div8 = (P + 3) >> 3;
        private static readonly ExtPoint BasePoint = CreateBasePoint();

        public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
        {
            if (publicKey.Length != 32 || signature.Length != 64)
            {
                return false;
            }

            if (!TryDecodePoint(publicKey, out var a))
            {
                return false;
            }

            var rBytes = signature[..32];
            if (!TryDecodePoint(rBytes, out var r))
            {
                return false;
            }

            var s = new BigInteger(signature[32..], isUnsigned: true, isBigEndian: false);
            if (s >= L)
            {
                return false;
            }

            var hashInput = new byte[64 + message.Length];
            rBytes.CopyTo(hashInput.AsSpan(0, 32));
            publicKey.CopyTo(hashInput.AsSpan(32, 32));
            message.CopyTo(hashInput.AsSpan(64));
            var hash = SHA512.HashData(hashInput);
            var k = new BigInteger(hash, isUnsigned: true, isBigEndian: false) % L;

            var lhs = ScalarMult(BasePoint, s);
            var rhs = PointAdd(r, ScalarMult(a, k));
            return PointEqual(lhs, rhs);
        }

        private static ExtPoint CreateBasePoint()
        {
            var by = Mod(4 * ModInv(5));
            var u = Mod(by * by - 1);
            var v = Mod(D * by * by + 1);
            var x2 = Mod(u * ModInv(v));
            var bx = BigInteger.ModPow(x2, ExpP3Div8, P);
            if (Mod(bx * bx) != x2)
            {
                bx = Mod(bx * SqrtM1);
            }

            if (!bx.IsEven)
            {
                bx = P - bx;
            }

            return new ExtPoint(bx, by, BigInteger.One, Mod(bx * by));
        }

        private static bool TryDecodePoint(ReadOnlySpan<byte> encoded, out ExtPoint point)
        {
            point = default;
            if (encoded.Length != 32)
            {
                return false;
            }

            Span<byte> yBytes = stackalloc byte[32];
            encoded.CopyTo(yBytes);
            var sign = (yBytes[31] & 0x80) != 0;
            yBytes[31] &= 0x7F;

            var y = new BigInteger(yBytes, isUnsigned: true, isBigEndian: false);
            if (y >= P)
            {
                return false;
            }

            var y2 = Mod(y * y);
            var u = Mod(y2 - 1);
            var v = Mod(D * y2 + 1);
            var x2 = Mod(u * ModInv(v));

            BigInteger x;
            if (x2.IsZero)
            {
                if (sign)
                {
                    return false;
                }
                x = BigInteger.Zero;
            }
            else
            {
                x = BigInteger.ModPow(x2, ExpP3Div8, P);
                if (Mod(x * x) != x2)
                {
                    x = Mod(x * SqrtM1);
                }

                if (Mod(x * x) != x2)
                {
                    return false;
                }

                var xIsOdd = !x.IsEven;
                if (xIsOdd != sign)
                {
                    x = P - x;
                }
            }

            point = new ExtPoint(x, y, BigInteger.One, Mod(x * y));
            return true;
        }

        private static ExtPoint PointAdd(in ExtPoint p1, in ExtPoint p2)
        {
            var a = Mod((p1.Y - p1.X) * (p2.Y - p2.X));
            var b = Mod((p1.Y + p1.X) * (p2.Y + p2.X));
            var c = Mod(p1.T * TwoD * p2.T);
            var d = Mod(p1.Z * 2 * p2.Z);
            var e = Mod(b - a);
            var f = Mod(d - c);
            var g = Mod(d + c);
            var h = Mod(b + a);
            return new ExtPoint(
                Mod(e * f),
                Mod(g * h),
                Mod(f * g),
                Mod(e * h));
        }

        private static ExtPoint ScalarMult(in ExtPoint p, BigInteger scalar)
        {
            var result = new ExtPoint(BigInteger.Zero, BigInteger.One, BigInteger.One, BigInteger.Zero);
            var addend = p;
            while (scalar > BigInteger.Zero)
            {
                if (!scalar.IsEven)
                {
                    result = PointAdd(result, addend);
                }
                addend = PointAdd(addend, addend);
                scalar >>= 1;
            }

            return result;
        }

        private static bool PointEqual(in ExtPoint p1, in ExtPoint p2)
        {
            var x1z2 = Mod(p1.X * p2.Z);
            var x2z1 = Mod(p2.X * p1.Z);
            var y1z2 = Mod(p1.Y * p2.Z);
            var y2z1 = Mod(p2.Y * p1.Z);
            return x1z2 == x2z1 && y1z2 == y2z1;
        }

        private static BigInteger Mod(BigInteger value)
        {
            var r = value % P;
            return r.Sign < 0 ? r + P : r;
        }

        private static BigInteger ModInv(BigInteger value)
            => BigInteger.ModPow(Mod(value), P - 2, P);

        private readonly record struct ExtPoint(BigInteger X, BigInteger Y, BigInteger Z, BigInteger T);
    }
}
