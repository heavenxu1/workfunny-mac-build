using System.Diagnostics;
using System.Text;
using Sdcb.SimdCodecs;
using Sdcb.SimdCodecs.Abstractions;
using Sdcb.SimdPaddleOCR;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Models;

namespace WorkFunny.Engine.Ocr;

/// <summary>
/// Local offline OCR service powered by sdcb/SimdPaddleOCR + pure-managed SimdCodecs.
/// Loads weights on demand from %LocalAppData%\WorkFunny\models\ocr\.
/// </summary>
public sealed class LocalOcrService : IDisposable
{
    private static readonly HashSet<string> SupportedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".tif", ".tiff"
    };

    private readonly ModelDownloadService _modelDownloader;
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private readonly object _runLock = new();

    private PaddleOcrAll? _ocr;
    private string? _loadedModelDir;

    public LocalOcrService(ModelDownloadService modelDownloader)
    {
        _modelDownloader = modelDownloader ?? throw new ArgumentNullException(nameof(modelDownloader));
    }

    public static bool IsImageFile(string path)
        => SupportedImageExtensions.Contains(Path.GetExtension(path));

    public bool IsModelInstalled()
        => _modelDownloader.IsModelInstalled(ModelIds.Ocr);

    public async Task<OcrResultDto> RecognizeImageFileAsync(
        string fullPath,
        bool autoDownloadModel = true,
        string? apiBaseUrl = null,
        Action<ModelDownloadProgressEvent>? onDownloadProgress = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Image file not found: {fullPath}", fullPath);
        }

        var bytes = await File.ReadAllBytesAsync(fullPath, ct).ConfigureAwait(false);
        return await RecognizeImageBytesAsync(bytes, autoDownloadModel, apiBaseUrl, onDownloadProgress, ct).ConfigureAwait(false);
    }

    public async Task<OcrResultDto> RecognizeDataUrlAsync(
        string dataUrl,
        bool autoDownloadModel = true,
        string? apiBaseUrl = null,
        Action<ModelDownloadProgressEvent>? onDownloadProgress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(dataUrl))
        {
            throw new ArgumentException("Image data URL is required.", nameof(dataUrl));
        }

        var comma = dataUrl.IndexOf(',');
        var base64 = comma >= 0 ? dataUrl[(comma + 1)..] : dataUrl;
        var bytes = Convert.FromBase64String(base64);
        return await RecognizeImageBytesAsync(bytes, autoDownloadModel, apiBaseUrl, onDownloadProgress, ct).ConfigureAwait(false);
    }

    public async Task<OcrResultDto> RecognizeImageBytesAsync(
        byte[] imageBytes,
        bool autoDownloadModel = true,
        string? apiBaseUrl = null,
        Action<ModelDownloadProgressEvent>? onDownloadProgress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(imageBytes);
        if (imageBytes.Length == 0)
        {
            return new OcrResultDto(string.Empty, [], 0);
        }

        var ocr = await EnsureLoadedAsync(autoDownloadModel, apiBaseUrl, onDownloadProgress, ct).ConfigureAwait(false);
        var sw = Stopwatch.StartNew();

        using PixelBuffer image = ImageCodecs.Decode(
            imageBytes,
            PixelFormat.Bgr24,
            new DecodeOptions { ApplyOrientation = true });

        PaddleOcrResult result;
        lock (_runLock)
        {
            result = ocr.Run(image.Pixels, image.Width, image.Height, image.Stride);
        }

        sw.Stop();
        var lines = result.Lines
            .Select(l => new OcrLineDto(l.Text ?? string.Empty, Math.Round(l.RecognitionScore, 4)))
            .ToList();

        return new OcrResultDto(result.Text?.Trim() ?? string.Empty, lines, sw.ElapsedMilliseconds, true);
    }

    public async Task<string> FormatFileOcrMarkdownAsync(
        string fullPath,
        bool autoDownloadModel = true,
        string? apiBaseUrl = null,
        Action<ModelDownloadProgressEvent>? onDownloadProgress = null,
        CancellationToken ct = default)
    {
        var result = await RecognizeImageFileAsync(fullPath, autoDownloadModel, apiBaseUrl, onDownloadProgress, ct).ConfigureAwait(false);
        var sb = new StringBuilder();
        sb.AppendLine($"# OCR 识别结果: {Path.GetFileName(fullPath)} ({result.DurationMs} ms)");
        sb.AppendLine();
        if (string.IsNullOrWhiteSpace(result.Text))
        {
            sb.AppendLine("_(未识别到有效文字)_");
        }
        else
        {
            sb.AppendLine(result.Text);
        }
        return sb.ToString().TrimEnd();
    }

    private async Task<PaddleOcrAll> EnsureLoadedAsync(
        bool autoDownloadModel,
        string? apiBaseUrl,
        Action<ModelDownloadProgressEvent>? onDownloadProgress,
        CancellationToken ct)
    {
        var dir = _modelDownloader.GetModelDirectory(ModelIds.Ocr);
        if (_ocr is not null && string.Equals(_loadedModelDir, dir, StringComparison.OrdinalIgnoreCase))
        {
            return _ocr;
        }

        await _initGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_ocr is not null && string.Equals(_loadedModelDir, dir, StringComparison.OrdinalIgnoreCase))
            {
                return _ocr;
            }

            if (!_modelDownloader.IsModelInstalled(ModelIds.Ocr))
            {
                if (!autoDownloadModel)
                {
                    throw new InvalidOperationException("离线 OCR 模型尚未下载，请先下载 OCR 模型包。");
                }
                dir = await _modelDownloader.EnsureModelAsync(ModelIds.Ocr, apiBaseUrl, onDownloadProgress, ct).ConfigureAwait(false);
            }

            if (!ModelDownloadService.TryResolveOcrFiles(dir, out var files) || files is null)
            {
                throw new FileNotFoundException($"OCR 模型目录不完整：{dir}");
            }

            _ocr?.Dispose();
            _ocr = await PaddleOcrAll.LoadAsync(
                detectionPath: files.DetectionPath,
                classificationPath: files.ClassificationPath,
                recognitionPath: files.RecognitionPath,
                dictionaryPath: files.DictionaryPath,
                cancellationToken: ct).ConfigureAwait(false);
            _loadedModelDir = dir;
            return _ocr;
        }
        finally
        {
            _initGate.Release();
        }
    }

    public void Dispose()
    {
        _ocr?.Dispose();
        _ocr = null;
        _initGate.Dispose();
    }
}
