using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Writer;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Diagnostics;
using WorkFunny.Engine.Models;
using WorkFunny.Engine.Ocr;
using WorkFunny.Engine.Office;
using WorkFunny.Engine.Rpc;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Voice;

namespace WorkFunny.Engine.Tests;

public sealed class M6BFeaturesTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_m6b_test_{Guid.NewGuid():N}");

    public M6BFeaturesTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(_tempDir))
                {
                    Directory.Delete(_tempDir, recursive: true);
                }
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(25);
            }
            catch (UnauthorizedAccessException) when (attempt < 4)
            {
                Thread.Sleep(25);
            }
            catch
            {
                return;
            }
        }
    }

    [Fact]
    public async Task ModelDownloadService_DownloadsVerifiesSha256AndExtractsSherpaAndOcrModels()
    {
        var sherpaZipBytes = CreateZipArchiveBytes(new Dictionary<string, byte[]>
        {
            ["zh-en/encoder-epoch-99.onnx"] = Encoding.UTF8.GetBytes("fake-encoder"),
            ["zh-en/decoder-epoch-99.onnx"] = Encoding.UTF8.GetBytes("fake-decoder"),
            ["zh-en/joiner-epoch-99.onnx"] = Encoding.UTF8.GetBytes("fake-joiner"),
            ["zh-en/tokens.txt"] = Encoding.UTF8.GetBytes("a 1\nb 2\n"),
            ["silero_vad.onnx"] = Encoding.UTF8.GetBytes("fake-vad")
        });
        var sherpaSha256 = Convert.ToHexString(SHA256.HashData(sherpaZipBytes)).ToLowerInvariant();

        var ocrZipBytes = CreateZipArchiveBytes(new Dictionary<string, byte[]>
        {
            ["ppocr/det.onnx"] = Encoding.UTF8.GetBytes("fake-det"),
            ["ppocr/cls.onnx"] = Encoding.UTF8.GetBytes("fake-cls"),
            ["ppocr/rec.onnx"] = Encoding.UTF8.GetBytes("fake-rec"),
            ["ppocr/ppocr_keys.txt"] = Encoding.UTF8.GetBytes("中\n文\n")
        });
        var ocrSha256 = Convert.ToHexString(SHA256.HashData(ocrZipBytes)).ToLowerInvariant();

        var manifestJson = JsonSerializer.Serialize(new[]
        {
            new { modelId = "sherpa-onnx", url = "https://cdn.test/models/sherpa.zip", sha256 = sherpaSha256, estimatedSizeMb = 92 },
            new { modelId = "ocr", url = "https://cdn.test/models/ocr.zip", sha256 = ocrSha256, estimatedSizeMb = 28 }
        });

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("manifest.json", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(manifestJson, Encoding.UTF8, "application/json")
                };
            }
            if (url.EndsWith("sherpa.zip", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(sherpaZipBytes) };
            }
            if (url.EndsWith("ocr.zip", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(ocrZipBytes) };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var modelsRoot = Path.Combine(_tempDir, "models");
        var downloader = new ModelDownloadService(http, modelsRoot);

        Assert.False(downloader.IsModelInstalled(ModelIds.SherpaOnnx));
        Assert.False(downloader.IsModelInstalled(ModelIds.Ocr));

        var stages = new List<string>();
        var sherpaDir = await downloader.EnsureModelAsync(
            ModelIds.SherpaOnnx,
            "https://work.funny.gs.cn",
            p => stages.Add(p.Stage));

        Assert.True(downloader.IsModelInstalled(ModelIds.SherpaOnnx));
        Assert.Contains("downloading", stages);
        Assert.Contains("verifying", stages);
        Assert.Contains("extracting", stages);
        Assert.Contains("ready", stages);
        Assert.True(ModelDownloadService.TryResolveSherpaFiles(sherpaDir, out var sherpaFiles));
        Assert.NotNull(sherpaFiles!.EncoderPath);
        Assert.NotNull(sherpaFiles.VadModelPath);

        var ocrDir = await downloader.EnsureModelAsync(ModelIds.Ocr, "https://work.funny.gs.cn");
        Assert.True(downloader.IsModelInstalled(ModelIds.Ocr));
        Assert.True(ModelDownloadService.TryResolveOcrFiles(ocrDir, out var ocrFiles));
        Assert.EndsWith("det.onnx", ocrFiles!.DetectionPath, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("ppocr_keys.txt", ocrFiles.DictionaryPath, StringComparison.OrdinalIgnoreCase);

        // Verify tampered checksum is rejected
        var badHandler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.ToString().EndsWith("manifest.json", StringComparison.OrdinalIgnoreCase))
            {
                var badManifest = JsonSerializer.Serialize(new[]
                {
                    new { modelId = "ocr", url = "https://cdn.test/models/ocr.zip", sha256 = new string('0', 64), estimatedSizeMb = 28 }
                });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(badManifest, Encoding.UTF8, "application/json") };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(ocrZipBytes) };
        });
        using var badHttp = new HttpClient(badHandler);
        var badDownloader = new ModelDownloadService(badHttp, Path.Combine(_tempDir, "models_bad"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => badDownloader.EnsureModelAsync(ModelIds.Ocr, "https://work.funny.gs.cn"));
    }

    [Fact]
    public void VoiceEngine_ValidatesMissingModel_BuildsConfig_AndComputesPcmRmsLevel()
    {
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound)));
        var downloader = new ModelDownloadService(http, Path.Combine(_tempDir, "voice_models"));
        using var voice = new VoiceEngine(downloader);

        var status = voice.GetStatus();
        Assert.False(status.ModelInstalled);
        Assert.False(status.IsRecording);

        Assert.Throws<InvalidOperationException>(() => voice.Start(autoSend: false));

        var cfg = VoiceEngine.BuildRecognizerConfig(new ModelDownloadService.SherpaModelFiles(
            "enc.onnx", "dec.onnx", "join.onnx", null, null, "tokens.txt", "silero_vad.onnx"));
        Assert.Equal(16000, cfg.FeatConfig.SampleRate);
        Assert.Equal(1, cfg.EnableEndpoint);
        Assert.Equal("enc.onnx", cfg.ModelConfig.Transducer.Encoder);

        Assert.Equal(0, VoiceEngine.ComputeRmsLevel(Array.Empty<float>()));
        var loudSamples = Enumerable.Repeat(0.25f, 512).ToArray();
        Assert.True(VoiceEngine.ComputeRmsLevel(loudSamples) > 0.5);

        double? emittedLevel = null;
        voice.AudioLevelUpdated += evt => emittedLevel = evt.Level;
        var pcm16 = new byte[1024];
        for (var i = 0; i < 512; i++)
        {
            short val = 8000;
            pcm16[i * 2] = (byte)(val & 0xFF);
            pcm16[i * 2 + 1] = (byte)((val >> 8) & 0xFF);
        }
        voice.FeedPcm16(pcm16);
        Assert.NotNull(emittedLevel);
        Assert.True(emittedLevel > 0);
    }

    [Fact]
    public async Task OcrService_AndOfficeEngineScannedPdfLinkage_AndRpcModelStatus()
    {
        var store = new DpapiTokenStore(_tempDir);
        var db = new AppDatabase(Path.Combine(_tempDir, "m6b.db"));
        var ocrZipBytes = CreateZipArchiveBytes(new Dictionary<string, byte[]>
        {
            ["det.onnx"] = Encoding.UTF8.GetBytes("fake-det"),
            ["rec.onnx"] = Encoding.UTF8.GetBytes("fake-rec"),
            ["ppocr_keys.txt"] = Encoding.UTF8.GetBytes("a\n")
        });

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.ToString().EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(ocrZipBytes) };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var models = new ModelDownloadService(http, Path.Combine(_tempDir, "rpc_models"));
        var api = new CloudApiClient(http, store);
        using var chat = new SseChatService(api, db, mcp: new WorkFunny.Engine.Extensions.McpManager(Path.Combine(_tempDir, "mcp.json")), models: models, appDataRoot: _tempDir);
        var dispatcher = new RpcDispatcher(store, api, chat, logger: new LocalDiagnosticLogger(Path.Combine(_tempDir, "logs")));

        var statusResp = await dispatcher.DispatchAsync(new RpcRequest("req", "ms1", "model.status"));
        Assert.True(statusResp.Ok);
        var statuses = Assert.IsAssignableFrom<IReadOnlyList<ModelStatusDto>>(statusResp.Data);
        Assert.Contains(statuses, s => s.ModelId == ModelIds.SherpaOnnx);
        Assert.Contains(statuses, s => s.ModelId == ModelIds.Ocr);

        var dlResp = await dispatcher.DispatchAsync(new RpcRequest(
            "req", "md1", "model.download",
            JsonSerializer.SerializeToElement(new ModelDownloadRequest(ModelIds.Ocr), RpcJsonOptions.Default)));
        Assert.True(dlResp.Ok);
        var dlStatus = Assert.IsType<ModelStatusDto>(dlResp.Data);
        Assert.True(dlStatus.Installed);

        Assert.True(LocalOcrService.IsImageFile("receipt.png"));
        Assert.True(LocalOcrService.IsImageFile("scan.JPEG"));
        Assert.False(LocalOcrService.IsImageFile("report.xlsx"));

        // Verify BuiltInTools includes ocr_recognize, code_outline, find_symbol
        Assert.Contains(AgentLoop.BuiltInTools, t => t.Function.Name == "ocr_recognize");
        Assert.Contains(AgentLoop.BuiltInTools, t => t.Function.Name == "code_outline");
        Assert.Contains(AgentLoop.BuiltInTools, t => t.Function.Name == "find_symbol");

        // Create a valid empty-text PDF (simulating scanned page) and verify OfficeEngine handles it gracefully
        var pdfPath = Path.Combine(_tempDir, "scanned.pdf");
        var builder = new PdfDocumentBuilder();
        builder.AddPage(PageSize.A4);
        File.WriteAllBytes(pdfPath, builder.Build());

        var office = new OfficeEngine(chat.Ocr);
        var md = await office.ReadAsMarkdownAsync(pdfPath);
        Assert.Contains("scanned.pdf", md);
        Assert.Contains("## Page 1", md);
    }

    private static byte[] CreateZipArchiveBytes(Dictionary<string, byte[]> entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, data) in entries)
            {
                var entry = zip.CreateEntry(name);
                using var s = entry.Open();
                s.Write(data, 0, data.Length);
            }
        }
        return ms.ToArray();
    }
}
