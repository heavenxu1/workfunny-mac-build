using System.IO.Compression;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Diagnostics;
using WorkFunny.Engine.Rpc;
using WorkFunny.Engine.Storage;

namespace WorkFunny.Engine.Tests;

public sealed class LocalDiagnosticLoggerTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_diag_tests_{Guid.NewGuid():N}");

    public LocalDiagnosticLoggerTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void Log_RedactsSecretsJwtBearerKeysAndTruncatesLongMessages()
    {
        var logsDir = Path.Combine(_tempDir, "logs_redact");
        var fixedNow = new DateTimeOffset(2026, 12, 3, 15, 0, 0, TimeSpan.Zero);
        var logger = new LocalDiagnosticLogger(logsDir, utcNowProvider: () => fixedNow);

        var rawJwt = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJ1c2VyXzEyMyJ9.signaturePart_1234567890";
        var rawOpenAi = "sk-proj-abc1234567890XYZ987654";
        var rawPassword = "SuperSecretPassword99!";

        logger.Error(
            "rpc.test",
            $"Auth failed Authorization: Bearer {rawJwt} apiKey={rawOpenAi} password={rawPassword} " + new string('A', 2500),
            new InvalidOperationException($"Inner token=ghp_1234567890abcdefghij1234567890"),
            new { secret = "top_secret_val_42", safeField = "visible_ok" });

        var logPath = Path.Combine(logsDir, "workfunny-2026-12-03.jsonl");
        Assert.True(File.Exists(logPath));
        var content = File.ReadAllText(logPath);

        Assert.DoesNotContain(rawJwt, content, StringComparison.Ordinal);
        Assert.DoesNotContain(rawOpenAi, content, StringComparison.Ordinal);
        Assert.DoesNotContain(rawPassword, content, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_1234567890abcdefghij1234567890", content, StringComparison.Ordinal);
        Assert.DoesNotContain("top_secret_val_42", content, StringComparison.Ordinal);

        Assert.Contains("[REDACTED_JWT]", content, StringComparison.Ordinal);
        Assert.Contains("[REDACTED_KEY]", content, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", content, StringComparison.Ordinal);
        Assert.Contains("visible_ok", content, StringComparison.Ordinal);
        Assert.Contains("...[truncated]", content, StringComparison.Ordinal);

        using var doc = JsonDocument.Parse(content.Trim());
        Assert.Equal("ERROR", doc.RootElement.GetProperty("level").GetString());
        Assert.Equal("rpc.test", doc.RootElement.GetProperty("category").GetString());
    }

    [Fact]
    public void Log_RollsFilesWhenSizeExceedsLimitAndPrunesExpiredFiles()
    {
        var logsDir = Path.Combine(_tempDir, "logs_roll");
        Directory.CreateDirectory(logsDir);

        var expiredFile = Path.Combine(logsDir, "workfunny-2026-11-01.jsonl");
        var recentFile = Path.Combine(logsDir, "workfunny-2026-12-01.jsonl");
        File.WriteAllText(expiredFile, "{\"old\":true}\n");
        File.WriteAllText(recentFile, "{\"recent\":true}\n");

        var fixedNow = new DateTimeOffset(2026, 12, 3, 15, 0, 0, TimeSpan.Zero);
        var logger = new LocalDiagnosticLogger(logsDir, maxFileBytes: 1200, retentionDays: 14, utcNowProvider: () => fixedNow);

        for (var i = 0; i < 12; i++)
        {
            logger.Info("op.roll", $"Entry {i}: " + new string('X', 220));
        }

        Assert.False(File.Exists(expiredFile), "Expired log file older than retentionDays must be pruned.");
        Assert.True(File.Exists(recentFile), "Recent log file within retentionDays must be preserved.");
        Assert.True(File.Exists(Path.Combine(logsDir, "workfunny-2026-12-03.jsonl")));
        Assert.True(File.Exists(Path.Combine(logsDir, "workfunny-2026-12-03.1.jsonl")), "Oversized daily log must roll to .1.jsonl.");

        var info = logger.GetLogsInfo();
        Assert.True(info.FileCount >= 3);
        Assert.True(info.TotalBytes > 0);
        Assert.NotNull(info.LatestLogFile);
    }

    [Fact]
    public async Task Log_ConcurrentWritesProduceValidJsonLinesWithoutDataCorruption()
    {
        var logsDir = Path.Combine(_tempDir, "logs_concurrent");
        var fixedNow = new DateTimeOffset(2026, 12, 3, 15, 0, 0, TimeSpan.Zero);
        var logger = new LocalDiagnosticLogger(logsDir, utcNowProvider: () => fixedNow);

        var tasks = Enumerable.Range(0, 24)
            .Select(i => Task.Run(() => logger.Info("concurrent", $"worker-{i}", new { idx = i })))
            .ToArray();
        await Task.WhenAll(tasks);

        var logPath = Path.Combine(logsDir, "workfunny-2026-12-03.jsonl");
        var lines = File.ReadAllLines(logPath);
        Assert.Equal(24, lines.Length);
        foreach (var line in lines)
        {
            using var doc = JsonDocument.Parse(line);
            Assert.Equal("concurrent", doc.RootElement.GetProperty("category").GetString());
        }
    }

    [Fact]
    public void ExportDiagnosticsZip_PackagesLogsAndSystemInfoWithoutSecrets()
    {
        var logsDir = Path.Combine(_tempDir, "logs_export");
        var fixedNow = new DateTimeOffset(2026, 12, 3, 15, 30, 0, TimeSpan.Zero);
        var logger = new LocalDiagnosticLogger(logsDir, utcNowProvider: () => fixedNow);
        logger.Info("host.lifecycle", "started successfully");
        logger.Warn("rpc.warn", "failed with Bearer secret_token_1234567890");

        var export = logger.ExportDiagnosticsZip();
        Assert.True(File.Exists(export.ArchivePath));
        Assert.Equal(1, export.IncludedFileCount);
        Assert.True(export.ArchiveBytes > 0);

        using var zip = ZipFile.OpenRead(export.ArchivePath);
        var names = zip.Entries.Select(e => e.FullName).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("logs/workfunny-2026-12-03.jsonl", names);
        Assert.Contains("system-info.json", names);

        using var reader = new StreamReader(zip.GetEntry("logs/workfunny-2026-12-03.jsonl")!.Open());
        var exportedLog = reader.ReadToEnd();
        Assert.Contains("started successfully", exportedLog, StringComparison.Ordinal);
        Assert.DoesNotContain("secret_token_1234567890", exportedLog, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RpcDispatcher_LogsClientErrorsAuditedOpsAndFailuresAndExportsDiagnostics()
    {
        var logsDir = Path.Combine(_tempDir, "logs_rpc");
        var fixedNow = new DateTimeOffset(2026, 12, 3, 15, 45, 0, TimeSpan.Zero);
        var logger = new LocalDiagnosticLogger(logsDir, utcNowProvider: () => fixedNow);

        var store = new DpapiTokenStore(_tempDir);
        using var http = new HttpClient();
        var cloudApi = new CloudApiClient(http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "diag.db"));
        using var chat = new SseChatService(
            cloudApi,
            db,
            mcp: new WorkFunny.Engine.Extensions.McpManager(Path.Combine(_tempDir, "mcp.json")),
            appDataRoot: _tempDir);
        var dispatcher = new RpcDispatcher(store, cloudApi, chat, http, logger);

        // 1. Frontend error logging
        var logRes = await dispatcher.DispatchAsync(new RpcRequest(
            "req",
            "req_1",
            "app.logClient",
            JsonSerializer.SerializeToElement(
                new ClientLogRequest("ERROR", "vue", "Render crash Bearer my_secret_987654321", "hook=setup", "at App.vue:12"),
                RpcJsonOptions.Default)));
        Assert.True(logRes.Ok);

        // 2. Audited operation (app.saveSettings)
        var saveRes = await dispatcher.DispatchAsync(new RpcRequest(
            "req",
            "req_2",
            "app.saveSettings",
            JsonSerializer.SerializeToElement(
                new SaveSettingsRequest(Theme: ThemeNames.ObsidianJade),
                RpcJsonOptions.Default)));
        Assert.True(saveRes.Ok);

        // 3. Unknown RPC failure should be recorded as WARN
        var unknownRes = await dispatcher.DispatchAsync(new RpcRequest("req", "req_3", "nonexistent.method", null));
        Assert.False(unknownRes.Ok);
        Assert.Equal("METHOD_NOT_FOUND", unknownRes.Error?.Code);

        // 4. Query logs info & export zip via RPC
        var infoRes = await dispatcher.DispatchAsync(new RpcRequest("req", "req_4", "app.getLogsInfo", null));
        Assert.True(infoRes.Ok);
        var info = Assert.IsType<DiagnosticLogsInfoDto>(infoRes.Data);
        Assert.Equal(logsDir, info.LogsDirectory);
        Assert.Equal(1, info.FileCount);

        var exportRes = await dispatcher.DispatchAsync(new RpcRequest("req", "req_5", "app.exportDiagnostics", null));
        Assert.True(exportRes.Ok);
        var export = Assert.IsType<ExportDiagnosticsResultDto>(exportRes.Data);
        Assert.True(File.Exists(export.ArchivePath));

        var rawLog = File.ReadAllText(Path.Combine(logsDir, "workfunny-2026-12-03.jsonl"));
        Assert.Contains("ui.vue", rawLog, StringComparison.Ordinal);
        Assert.Contains("app.saveSettings succeeded", rawLog, StringComparison.Ordinal);
        Assert.Contains("nonexistent.method failed (METHOD_NOT_FOUND)", rawLog, StringComparison.Ordinal);
        Assert.DoesNotContain("my_secret_987654321", rawLog, StringComparison.Ordinal);
    }
}
