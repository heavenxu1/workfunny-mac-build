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
        using var logger = new LocalDiagnosticLogger(logsDir, utcNowProvider: () => fixedNow);

        var rawJwt = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJ1c2VyXzEyMyJ9.signaturePart_1234567890";
        var rawOpenAi = "sk-proj-abc1234567890XYZ987654";
        var rawPassword = "SuperSecretPassword99!";

        logger.Error(
            "rpc.test",
            $"Auth failed Authorization: Bearer {rawJwt} apiKey={rawOpenAi} password={rawPassword} " + new string('A', 2500),
            new InvalidOperationException($"Inner token=ghp_1234567890abcdefghij1234567890"),
            new { secret = "top_secret_val_42", safeField = "visible_ok" });

        Assert.True(logger.Flush());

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
        using var logger = new LocalDiagnosticLogger(logsDir, maxFileBytes: 1200, retentionDays: 14, utcNowProvider: () => fixedNow);

        for (var i = 0; i < 12; i++)
        {
            logger.Info("op.roll", $"Entry {i}: " + new string('X', 220));
        }

        Assert.True(logger.Flush());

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
        using var logger = new LocalDiagnosticLogger(logsDir, utcNowProvider: () => fixedNow);

        var tasks = Enumerable.Range(0, 24)
            .Select(i => Task.Run(() => logger.Info("concurrent", $"worker-{i}", new { idx = i })))
            .ToArray();
        await Task.WhenAll(tasks);

        Assert.True(logger.Flush());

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
        Assert.True(logger.Flush(TimeSpan.FromSeconds(2)));

        var rawLog = File.ReadAllText(Path.Combine(logsDir, "workfunny-2026-12-03.jsonl"));
        Assert.Contains("ui.vue", rawLog, StringComparison.Ordinal);
        Assert.Contains("app.saveSettings succeeded", rawLog, StringComparison.Ordinal);
        Assert.Contains("nonexistent.method failed (METHOD_NOT_FOUND)", rawLog, StringComparison.Ordinal);
        Assert.DoesNotContain("my_secret_987654321", rawLog, StringComparison.Ordinal);
    }

    [Fact]
    public void GetDefaultLogsDirectory_WhenEnvVarSet_UsesOverrideDirectory()
    {
        var previous = Environment.GetEnvironmentVariable("WORKFUNNY_LOGS_DIR");
        var overrideDir = Path.Combine(_tempDir, "env_override_logs");
        try
        {
            Environment.SetEnvironmentVariable("WORKFUNNY_LOGS_DIR", $"  {overrideDir}  ");

            var resolved = LocalDiagnosticLogger.GetDefaultLogsDirectory();

            Assert.Equal(Path.GetFullPath(overrideDir), resolved);
        }
        finally
        {
            Environment.SetEnvironmentVariable("WORKFUNNY_LOGS_DIR", previous);
        }
    }

    [Fact]
    public void DotnetTest_UsingDefaultLogger_DoesNotTouchUserLocalAppDataLogs()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userLogsDir = Path.GetFullPath(Path.Combine(
            string.IsNullOrWhiteSpace(localAppData) ? Path.GetTempPath() : localAppData,
            "WorkFunny",
            "logs"));

        var existedBefore = Directory.Exists(userLogsDir);
        var snapshotBefore = existedBefore
            ? Directory.GetFiles(userLogsDir, "*", SearchOption.AllDirectories)
                .ToDictionary(
                    p => p,
                    p =>
                    {
                        var fi = new FileInfo(p);
                        return (fi.LastWriteTimeUtc, fi.Length);
                    },
                    StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, (DateTime LastWriteTimeUtc, long Length)>(StringComparer.OrdinalIgnoreCase);

        var defaultLogger = LocalDiagnosticLogger.Default;
        var constructedDefaultLogger = new LocalDiagnosticLogger();

        Assert.NotEqual(userLogsDir, Path.GetFullPath(defaultLogger.LogsDirectory), StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual(userLogsDir, Path.GetFullPath(constructedDefaultLogger.LogsDirectory), StringComparer.OrdinalIgnoreCase);

        defaultLogger.Info("test.isolation", "default singleton log entry");
        constructedDefaultLogger.Info("test.isolation", "default constructor log entry");

        Assert.True(defaultLogger.Flush());
        var info = constructedDefaultLogger.GetLogsInfo();
        Assert.True(info.FileCount >= 1);
        Assert.NotNull(info.LatestLogFile);
        Assert.True(File.Exists(info.LatestLogFile));

        if (!existedBefore)
        {
            Assert.False(Directory.Exists(userLogsDir), "Test run must not create %LocalAppData%\\WorkFunny\\logs.");
        }
        else
        {
            var filesAfter = Directory.GetFiles(userLogsDir, "*", SearchOption.AllDirectories);
            Assert.Equal(snapshotBefore.Count, filesAfter.Length);
            foreach (var file in filesAfter)
            {
                Assert.True(snapshotBefore.TryGetValue(file, out var beforeMeta), $"Unexpected new file in user logs dir: {file}");
                var fiAfter = new FileInfo(file);
                Assert.Equal(beforeMeta.LastWriteTimeUtc, fiAfter.LastWriteTimeUtc);
                Assert.Equal(beforeMeta.Length, fiAfter.Length);
            }
        }
    }

    [Fact]
    public async Task Log_64Threads50ItemsEach_FlushProducesExact3200ValidJsonlLines()
    {
        var logsDir = Path.Combine(_tempDir, "logs_64x50");
        var fixedNow = new DateTimeOffset(2026, 12, 3, 16, 0, 0, TimeSpan.Zero);
        using var logger = new LocalDiagnosticLogger(logsDir, maxFileBytes: 50 * 1024 * 1024, utcNowProvider: () => fixedNow);

        const int threadCount = 64;
        const int itemsPerThread = 50;
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, threadCount)
            .Select(t => Task.Run(async () =>
            {
                await startGate.Task;
                for (var i = 0; i < itemsPerThread; i++)
                {
                    logger.Info("perf.concurrent", $"t{t}-item{i}", new { t, i });
                }
            }))
            .ToArray();

        startGate.SetResult();
        await Task.WhenAll(tasks);

        Assert.True(logger.Flush(TimeSpan.FromSeconds(10)));
        Assert.Equal(0, logger.DroppedCount);

        var logPath = Path.Combine(logsDir, "workfunny-2026-12-03.jsonl");
        Assert.True(File.Exists(logPath));
        var lines = File.ReadAllLines(logPath);
        Assert.Equal(threadCount * itemsPerThread, lines.Length);

        foreach (var line in lines)
        {
            using var doc = JsonDocument.Parse(line);
            Assert.Equal("perf.concurrent", doc.RootElement.GetProperty("category").GetString());
        }
    }

    [Fact]
    public void ExportDiagnosticsZip_WithoutManualFlush_IncludesJustWrittenLogs()
    {
        var logsDir = Path.Combine(_tempDir, "logs_export_autoflush");
        var fixedNow = new DateTimeOffset(2026, 12, 3, 16, 15, 0, TimeSpan.Zero);
        using var logger = new LocalDiagnosticLogger(logsDir, utcNowProvider: () => fixedNow);

        var marker = $"just-written-{Guid.NewGuid():N}";
        logger.Info("host.autoflush", marker);

        var export = logger.ExportDiagnosticsZip();
        Assert.True(File.Exists(export.ArchivePath));
        Assert.Equal(1, export.IncludedFileCount);

        using var zip = ZipFile.OpenRead(export.ArchivePath);
        var entry = zip.GetEntry("logs/workfunny-2026-12-03.jsonl");
        Assert.NotNull(entry);

        using var reader = new StreamReader(entry!.Open());
        var content = reader.ReadToEnd();
        Assert.Contains(marker, content, StringComparison.Ordinal);
    }

    [Fact]
    public void Flush_ReleasesAllFileHandles_DirectoryDeleteSucceedsImmediately()
    {
        var logsDir = Path.Combine(_tempDir, "logs_zero_handles");
        var fixedNow = new DateTimeOffset(2026, 12, 3, 16, 30, 0, TimeSpan.Zero);
        using var logger = new LocalDiagnosticLogger(logsDir, utcNowProvider: () => fixedNow);

        for (var i = 0; i < 20; i++)
        {
            logger.Info("handles.test", $"entry-{i}");
        }

        Assert.True(logger.Flush());
        Assert.True(Directory.Exists(logsDir));

        // Must succeed immediately without IOException / sharing violation.
        Directory.Delete(logsDir, recursive: true);
        Assert.False(Directory.Exists(logsDir));
    }

    [Fact]
    public void Log_BurstExceedingQueueCapacityAndInvalidDirectory_DegradesSilentlyWithoutBlockingOrThrowing()
    {
        var burstLogsDir = Path.Combine(_tempDir, "logs_burst");
        var fixedNow = new DateTimeOffset(2026, 12, 3, 16, 45, 0, TimeSpan.Zero);
        using (var burstLogger = new LocalDiagnosticLogger(burstLogsDir, maxFileBytes: 50 * 1024 * 1024, utcNowProvider: () => fixedNow))
        {
            for (var i = 0; i < 10_000; i++)
            {
                burstLogger.Info("burst.test", $"burst-{i}");
            }

            Assert.True(burstLogger.Flush(TimeSpan.FromSeconds(10)));
            var logPath = Path.Combine(burstLogsDir, "workfunny-2026-12-03.jsonl");
            Assert.True(File.Exists(logPath));
        }

        // Invalid/unwritable directory (parent path is an existing regular file).
        var blockingFile = Path.Combine(_tempDir, "not_a_directory.txt");
        File.WriteAllText(blockingFile, "occupied");
        var invalidLogsDir = Path.Combine(blockingFile, "nested_logs");

        using var invalidLogger = new LocalDiagnosticLogger(invalidLogsDir, utcNowProvider: () => fixedNow);
        for (var i = 0; i < 50; i++)
        {
            invalidLogger.Error("invalid.dir", $"should-not-throw-{i}");
        }

        Assert.True(invalidLogger.Flush(TimeSpan.FromSeconds(5)));
        Assert.False(Directory.Exists(invalidLogsDir));
    }
}
