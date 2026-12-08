using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http.Json;
using System.Security.Cryptography;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;

namespace WorkFunny.Engine.Models;

public static class ModelIds
{
    public const string SherpaOnnx = "sherpa-onnx";
    public const string Ocr = "ocr";
}

public sealed record ModelPackDescriptor(
    string ModelId,
    string DisplayName,
    string DefaultUrl,
    long EstimatedSizeMb,
    string? Sha256 = null);

/// <summary>
/// On-demand AI model downloader & SHA-256 verifier for sherpa-onnx (voice) and SimdPaddleOCR (OCR).
/// Keeps the base installer lightweight (~55-65 MB) by caching weights under %LocalAppData%\WorkFunny\models\.
/// </summary>
public sealed class ModelDownloadService
{
    public static readonly IReadOnlyDictionary<string, ModelPackDescriptor> BuiltInPacks =
        new Dictionary<string, ModelPackDescriptor>(StringComparer.OrdinalIgnoreCase)
        {
            [ModelIds.SherpaOnnx] = new ModelPackDescriptor(
                ModelIds.SherpaOnnx,
                "离线实时语音识别模型 (sherpa-onnx + Silero VAD)",
                "https://work.funny.gs.cn/downloads/models/sherpa-onnx-zh-en-streaming.zip",
                92),
            [ModelIds.Ocr] = new ModelPackDescriptor(
                ModelIds.Ocr,
                "本地高精度离线 OCR 模型 (PP-OCRv6 中文/表格/票据)",
                "https://work.funny.gs.cn/downloads/models/simdpaddleocr-zh-v6.zip",
                28)
        };

    private readonly HttpClient _http;
    private readonly string _modelsRoot;
    private readonly SemaphoreSlim _downloadGate = new(1, 1);

    public ModelDownloadService(HttpClient http, string? modelsRoot = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _modelsRoot = string.IsNullOrWhiteSpace(modelsRoot)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WorkFunny",
                "models")
            : modelsRoot;
    }

    public string ModelsRoot => _modelsRoot;

    public string GetModelDirectory(string modelId)
    {
        var pack = ResolveDescriptor(modelId);
        return Path.Combine(_modelsRoot, pack.ModelId);
    }

    public bool IsModelInstalled(string modelId)
    {
        var dir = GetModelDirectory(modelId);
        if (!Directory.Exists(dir))
        {
            return false;
        }

        if (string.Equals(modelId, ModelIds.SherpaOnnx, StringComparison.OrdinalIgnoreCase))
        {
            return TryResolveSherpaFiles(dir, out _);
        }

        if (string.Equals(modelId, ModelIds.Ocr, StringComparison.OrdinalIgnoreCase))
        {
            return TryResolveOcrFiles(dir, out _);
        }

        return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Any();
    }

    public IReadOnlyList<ModelStatusDto> ListStatuses()
        => BuiltInPacks.Values
            .Select(p => new ModelStatusDto(
                p.ModelId,
                p.DisplayName,
                IsModelInstalled(p.ModelId),
                GetModelDirectory(p.ModelId),
                p.EstimatedSizeMb,
                p.DefaultUrl))
            .ToList();

    public ModelStatusDto GetStatus(string modelId)
    {
        var pack = ResolveDescriptor(modelId);
        return new ModelStatusDto(
            pack.ModelId,
            pack.DisplayName,
            IsModelInstalled(pack.ModelId),
            GetModelDirectory(pack.ModelId),
            pack.EstimatedSizeMb,
            pack.DefaultUrl);
    }

    public async Task<string> EnsureModelAsync(
        string modelId,
        string? apiBaseUrl = null,
        Action<ModelDownloadProgressEvent>? onProgress = null,
        CancellationToken ct = default)
    {
        var pack = ResolveDescriptor(modelId);
        var targetDir = GetModelDirectory(pack.ModelId);
        if (IsModelInstalled(pack.ModelId))
        {
            onProgress?.Invoke(new ModelDownloadProgressEvent(pack.ModelId, "ready", 0, 0, 100, targetDir));
            return targetDir;
        }

        await _downloadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsModelInstalled(pack.ModelId))
            {
                onProgress?.Invoke(new ModelDownloadProgressEvent(pack.ModelId, "ready", 0, 0, 100, targetDir));
                return targetDir;
            }

            var resolvedPack = await ResolveRemoteManifestAsync(pack, apiBaseUrl, ct).ConfigureAwait(false);
            Directory.CreateDirectory(_modelsRoot);

            var ext = resolvedPack.DefaultUrl.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
                      resolvedPack.DefaultUrl.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)
                ? ".tar.gz"
                : ".zip";

            var tempArchive = Path.Combine(_modelsRoot, $"{pack.ModelId}-{Guid.NewGuid():N}{ext}");
            var stagingDir = Path.Combine(_modelsRoot, $"{pack.ModelId}.staging.{Guid.NewGuid():N}");

            try
            {
                onProgress?.Invoke(new ModelDownloadProgressEvent(pack.ModelId, "downloading", 0, 0, 0, targetDir));

                using (var resp = await _http.GetAsync(resolvedPack.DefaultUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    resp.EnsureSuccessStatusCode();
                    var totalBytes = resp.Content.Headers.ContentLength ?? (resolvedPack.EstimatedSizeMb * 1024L * 1024L);
                    long downloaded = 0;

                    await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    await using var dst = new FileStream(tempArchive, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                    var buffer = new byte[81920];
                    var lastReport = Environment.TickCount64;
                    int read;
                    while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        downloaded += read;

                        if (Environment.TickCount64 - lastReport >= 150 || (totalBytes > 0 && downloaded >= totalBytes))
                        {
                            var pct = totalBytes > 0 ? Math.Round(Math.Min(100.0, downloaded * 100.0 / totalBytes), 1) : 0;
                            onProgress?.Invoke(new ModelDownloadProgressEvent(pack.ModelId, "downloading", downloaded, totalBytes, pct, targetDir));
                            lastReport = Environment.TickCount64;
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(resolvedPack.Sha256))
                {
                    onProgress?.Invoke(new ModelDownloadProgressEvent(pack.ModelId, "verifying", 0, 0, 100, targetDir));
                    var ok = await VerifySha256Async(tempArchive, resolvedPack.Sha256, ct).ConfigureAwait(false);
                    if (!ok)
                    {
                        throw new InvalidOperationException($"SHA-256 checksum mismatch for model '{pack.ModelId}'.");
                    }
                }

                onProgress?.Invoke(new ModelDownloadProgressEvent(pack.ModelId, "extracting", 0, 0, 100, targetDir));
                Directory.CreateDirectory(stagingDir);

                if (ext == ".zip")
                {
                    ZipFile.ExtractToDirectory(tempArchive, stagingDir, overwriteFiles: true);
                }
                else
                {
                    await using var fs = new FileStream(tempArchive, FileMode.Open, FileAccess.Read, FileShare.Read);
                    await using var gz = new GZipStream(fs, CompressionMode.Decompress);
                    await TarFile.ExtractToDirectoryAsync(gz, stagingDir, overwriteFiles: true, ct).ConfigureAwait(false);
                }

                if (Directory.Exists(targetDir))
                {
                    Directory.Delete(targetDir, recursive: true);
                }
                Directory.Move(stagingDir, targetDir);

                if (!IsModelInstalled(pack.ModelId))
                {
                    throw new InvalidOperationException($"Extracted model archive '{pack.ModelId}' is missing required model files.");
                }

                onProgress?.Invoke(new ModelDownloadProgressEvent(pack.ModelId, "ready", 0, 0, 100, targetDir));
                return targetDir;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                onProgress?.Invoke(new ModelDownloadProgressEvent(pack.ModelId, "error", 0, 0, 0, targetDir, ex.Message));
                throw;
            }
            finally
            {
                if (File.Exists(tempArchive))
                {
                    try { File.Delete(tempArchive); } catch { /* ignore */ }
                }
                if (Directory.Exists(stagingDir))
                {
                    try { Directory.Delete(stagingDir, recursive: true); } catch { /* ignore */ }
                }
            }
        }
        finally
        {
            _downloadGate.Release();
        }
    }

    public static async Task<bool> VerifySha256Async(string filePath, string expectedHash, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(expectedHash) || !File.Exists(filePath))
        {
            return false;
        }

        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        var hex = Convert.ToHexString(hash).ToLowerInvariant();
        var b64 = Convert.ToBase64String(hash);
        var expected = expectedHash.Trim();

        return string.Equals(hex, expected, StringComparison.OrdinalIgnoreCase)
            || string.Equals(b64, expected, StringComparison.Ordinal);
    }

    public sealed record SherpaModelFiles(
        string? EncoderPath,
        string? DecoderPath,
        string? JoinerPath,
        string? ParaformerEncoderPath,
        string? ParaformerDecoderPath,
        string TokensPath,
        string? VadModelPath);

    public sealed record OcrModelFiles(
        string DetectionPath,
        string? ClassificationPath,
        string RecognitionPath,
        string DictionaryPath);

    public static bool TryResolveSherpaFiles(string rootDir, out SherpaModelFiles? files)
    {
        files = null;
        if (!Directory.Exists(rootDir))
        {
            return false;
        }

        var allFiles = Directory.GetFiles(rootDir, "*", SearchOption.AllDirectories);
        var tokens = allFiles.FirstOrDefault(f => Path.GetFileName(f).Equals("tokens.txt", StringComparison.OrdinalIgnoreCase));
        if (tokens is null)
        {
            return false;
        }

        var vad = allFiles.FirstOrDefault(f =>
            Path.GetExtension(f).Equals(".onnx", StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileName(f).Contains("vad", StringComparison.OrdinalIgnoreCase));

        var onnxFiles = allFiles.Where(f => Path.GetExtension(f).Equals(".onnx", StringComparison.OrdinalIgnoreCase) && f != vad).ToList();
        var encoder = onnxFiles.FirstOrDefault(f => Path.GetFileName(f).Contains("encoder", StringComparison.OrdinalIgnoreCase));
        var decoder = onnxFiles.FirstOrDefault(f => Path.GetFileName(f).Contains("decoder", StringComparison.OrdinalIgnoreCase));
        var joiner = onnxFiles.FirstOrDefault(f => Path.GetFileName(f).Contains("joiner", StringComparison.OrdinalIgnoreCase));

        if (encoder is not null && decoder is not null && joiner is not null)
        {
            files = new SherpaModelFiles(encoder, decoder, joiner, null, null, tokens, vad);
            return true;
        }

        if (encoder is not null && decoder is not null)
        {
            files = new SherpaModelFiles(null, null, null, encoder, decoder, tokens, vad);
            return true;
        }

        return false;
    }

    public static bool TryResolveOcrFiles(string rootDir, out OcrModelFiles? files)
    {
        files = null;
        if (!Directory.Exists(rootDir))
        {
            return false;
        }

        var allFiles = Directory.GetFiles(rootDir, "*", SearchOption.AllDirectories);
        var det = allFiles.FirstOrDefault(f =>
            Path.GetExtension(f).Equals(".onnx", StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileName(f).Contains("det", StringComparison.OrdinalIgnoreCase));
        var rec = allFiles.FirstOrDefault(f =>
            Path.GetExtension(f).Equals(".onnx", StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileName(f).Contains("rec", StringComparison.OrdinalIgnoreCase));
        var cls = allFiles.FirstOrDefault(f =>
            Path.GetExtension(f).Equals(".onnx", StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileName(f).Contains("cls", StringComparison.OrdinalIgnoreCase));
        var dict = allFiles.FirstOrDefault(f =>
            Path.GetExtension(f).Equals(".txt", StringComparison.OrdinalIgnoreCase) &&
            (Path.GetFileName(f).Contains("key", StringComparison.OrdinalIgnoreCase) ||
             Path.GetFileName(f).Contains("dict", StringComparison.OrdinalIgnoreCase)));

        if (det is null || rec is null || dict is null)
        {
            return false;
        }

        files = new OcrModelFiles(det, cls, rec, dict);
        return true;
    }

    private async Task<ModelPackDescriptor> ResolveRemoteManifestAsync(
        ModelPackDescriptor fallback,
        string? apiBaseUrl,
        CancellationToken ct)
    {
        try
        {
            var baseUrl = string.IsNullOrWhiteSpace(apiBaseUrl) ? "https://work.funny.gs.cn" : apiBaseUrl.TrimEnd('/');
            var manifestUrl = $"{baseUrl}/downloads/models/manifest.json";
            using var resp = await _http.GetAsync(manifestUrl, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return fallback;
            }

            var list = await resp.Content.ReadFromJsonAsync<List<RemoteModelEntry>>(RpcJsonOptions.Default, ct).ConfigureAwait(false);
            var hit = list?.FirstOrDefault(m => string.Equals(m.ModelId, fallback.ModelId, StringComparison.OrdinalIgnoreCase));
            if (hit is not null && !string.IsNullOrWhiteSpace(hit.Url))
            {
                return fallback with
                {
                    DefaultUrl = hit.Url,
                    Sha256 = hit.Sha256 ?? fallback.Sha256,
                    EstimatedSizeMb = hit.EstimatedSizeMb > 0 ? hit.EstimatedSizeMb : fallback.EstimatedSizeMb
                };
            }
        }
        catch
        {
            // Fall back cleanly to built-in default URL
        }

        return fallback;
    }

    private static ModelPackDescriptor ResolveDescriptor(string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId) || !BuiltInPacks.TryGetValue(modelId.Trim(), out var pack))
        {
            throw new ArgumentException($"Unknown model pack '{modelId}'.", nameof(modelId));
        }
        return pack;
    }

    private sealed record RemoteModelEntry(string ModelId, string Url, string? Sha256, long EstimatedSizeMb);
}
