using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Daemon;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Terminal;

namespace WorkFunny.Engine.Tests;

public class DaemonLifecycleHardeningTests
{
    [Fact(Timeout = 2000)]
    public async Task StdinBlankLines_CompleteWithin500ms_WithoutTightSpin()
    {
        var sleeps = 0;
        var warns = 0;
        var pump = new DaemonStdinPump(
            new RepeatingLineReader(string.Empty),
            _ => { Interlocked.Increment(ref warns); },
            () => 0L,
            _ => { Interlocked.Increment(ref sleeps); });

        var lines = new List<string>();
        var elapsed = Stopwatch.StartNew();
        await foreach (var line in pump.Reader.ReadAllAsync())
        {
            lines.Add(line);
        }

        elapsed.Stop();
        Assert.True(elapsed.ElapsedMilliseconds < 500, $"blank-line pump took {elapsed.ElapsedMilliseconds}ms");
        Assert.Empty(lines);
        Assert.Equal(DaemonStdinPump.MaxConsecutiveBlankBackoffs, sleeps);
        Assert.Equal(DaemonStdinPump.MaxConsecutiveBlankBackoffs, warns);
        Assert.True(pump.ReaderIsBackground);
    }

    [Fact(Timeout = 2000)]
    public async Task StdinEof_CompletesWithin500ms()
    {
        var pump = new DaemonStdinPump(new StringReader(string.Empty), nowMs: () => 0L, sleep: _ => { });
        var lines = new List<string>();
        var elapsed = Stopwatch.StartNew();
        await foreach (var line in pump.Reader.ReadAllAsync())
        {
            lines.Add(line);
        }

        elapsed.Stop();
        Assert.True(elapsed.ElapsedMilliseconds < 500, $"EOF pump took {elapsed.ElapsedMilliseconds}ms");
        Assert.Empty(lines);
    }

    [Fact(Timeout = 8000)]
    public async Task StdinCancellation_UnblocksWithin500ms_WithoutDisposingReader()
    {
        using var release = new ManualResetEventSlim(false);
        var pump = new DaemonStdinPump(new BlockingUntilReleaseReader(release), nowMs: () => 0L, sleep: _ => { });
        using var cts = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var elapsed = Stopwatch.StartNew();
        var pending = Task.Run(async () =>
        {
            entered.TrySetResult();
            await foreach (var line in pump.Reader.ReadAllAsync(cts.Token).ConfigureAwait(false))
            {
                _ = line;
            }
        });

        try
        {
            Assert.True(await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)), "consumer did not start");
            elapsed.Restart();
            cts.Cancel();
            var finished = await Task.WhenAny(pending, Task.Delay(500));
            elapsed.Stop();
            Assert.Same(pending, finished);
            var error = await Record.ExceptionAsync(() => pending);
            Assert.True(error is null or OperationCanceledException, error?.ToString());
            Assert.True(elapsed.ElapsedMilliseconds < 500, $"cancellation took {elapsed.ElapsedMilliseconds}ms");
            Assert.True(pump.ReaderIsBackground);
        }
        finally
        {
            release.Set();
        }
    }

    [Fact(Timeout = 8000)]
    public async Task StdinValidJsonLine_IsDelivered_NotDroppedAsBlank()
    {
        const string json = "{\"kind\":\"rpc\",\"trustLevel\":\"main\"}";
        var pump = new DaemonStdinPump(
            new SequenceTextReader(string.Empty, "   ", json),
            nowMs: () => 0L,
            sleep: _ => { });
        Assert.True(pump.LoopStarted.WaitOne(TimeSpan.FromSeconds(5)), "stdin thread did not start");
        var lines = new List<string>();
        var elapsed = Stopwatch.StartNew();
        await foreach (var line in pump.Reader.ReadAllAsync())
        {
            lines.Add(line);
        }

        elapsed.Stop();
        Assert.True(elapsed.ElapsedMilliseconds < 500, $"valid-line pump took {elapsed.ElapsedMilliseconds}ms");
        Assert.Equal(new[] { json }, lines);
    }

    [Fact]
    public void TrustLevel_UnknownAndEmpty_MapToCompanion_MainAndMissingStayMain()
    {
        using var missing = JsonDocument.Parse("{\"kind\":\"rpc\"}");
        Assert.Equal(RpcTrustLevel.MainWebView, Program.MapDaemonTrustLevel(missing.RootElement));
        Assert.Equal(RpcTrustLevel.MainWebView, Program.MapDaemonTrustLevelToken(null));

        using var nullLevel = JsonDocument.Parse("{\"trustLevel\":null}");
        Assert.Equal(RpcTrustLevel.MainWebView, Program.MapDaemonTrustLevel(nullLevel.RootElement));

        Assert.Equal(RpcTrustLevel.MainWebView, Program.MapDaemonTrustLevelToken("main"));
        Assert.Equal(RpcTrustLevel.QuickAskWebView, Program.MapDaemonTrustLevelToken("quick-ask"));
        Assert.Equal(RpcTrustLevel.CompanionWebView, Program.MapDaemonTrustLevelToken("companion"));
        Assert.Equal(RpcTrustLevel.CompanionWebView, Program.MapDaemonTrustLevelToken("admin"));
        Assert.Equal(RpcTrustLevel.CompanionWebView, Program.MapDaemonTrustLevelToken(string.Empty));

        using var admin = JsonDocument.Parse("{\"trustLevel\":\"admin\"}");
        Assert.Equal(RpcTrustLevel.CompanionWebView, Program.MapDaemonTrustLevel(admin.RootElement));
        using var empty = JsonDocument.Parse("{\"trustLevel\":\"\"}");
        Assert.Equal(RpcTrustLevel.CompanionWebView, Program.MapDaemonTrustLevel(empty.RootElement));
    }

    [Fact]
    public void ShouldExitBecauseParentGone_InitOrChangedPpid_Exits_MatchingNonInit_Stays()
    {
        Assert.True(DaemonParentExitWatchdog.ShouldExitBecauseParentGone(1, 4242));
        Assert.True(DaemonParentExitWatchdog.ShouldExitBecauseParentGone(1, 1));
        Assert.True(DaemonParentExitWatchdog.ShouldExitBecauseParentGone(99, 4242));
        Assert.False(DaemonParentExitWatchdog.ShouldExitBecauseParentGone(4242, 4242));
        Assert.False(DaemonParentExitWatchdog.ShouldExitBecauseParentGone(2, 2));
    }

    [Fact(Timeout = 2000)]
    public async Task ParentWatchdog_ShortInterval_CancelsWhenPpidChanges_WithoutWaitingSeconds()
    {
        using var cts = new CancellationTokenSource();
        var reads = 0;
        var watchdog = new DaemonParentExitWatchdog(
            expectedParentPid: 42,
            getCurrentPpid: () =>
            {
                var n = Interlocked.Increment(ref reads);
                return n == 1 ? 42 : 7;
            },
            interval: TimeSpan.FromMilliseconds(5),
            onParentGone: () => cts.Cancel());

        var elapsed = Stopwatch.StartNew();
        await watchdog.RunAsync(cts.Token);
        elapsed.Stop();

        Assert.True(cts.IsCancellationRequested);
        Assert.True(reads >= 2);
        Assert.True(elapsed.ElapsedMilliseconds < 500, $"parent watchdog took {elapsed.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void TryParseParentPid_ReadsSeparateAndEqualsForms()
    {
        Assert.Equal(42, Program.TryParseParentPid(new[] { "--parent-pid", "42" }));
        Assert.Equal(7, Program.TryParseParentPid(new[] { "--self-check", "--parent-pid=7" }));
        Assert.Null(Program.TryParseParentPid(new[] { "--parent-pid", "0" }));
        Assert.Null(Program.TryParseParentPid(Array.Empty<string>()));
    }

    [Fact]
    public async Task SettingsCache_HundredLoads_ReadDiskOnce_ExternalMtime_AndSaveRefresh()
    {
        var root = Path.Combine(Path.GetTempPath(), "wf-w002-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new DpapiTokenStore(root);
            var missing = await store.LoadSettingsAsync();
            Assert.Equal(DpapiTokenStore.DefaultOfficialApiBaseUrl, missing.ApiBaseUrl);
            Assert.Equal(0, store.SettingsDiskReadCount);
            var missingAgain = await store.LoadSettingsAsync();
            Assert.Equal(0, store.SettingsDiskReadCount);
            Assert.Equal(missing.ApiBaseUrl, missingAgain.ApiBaseUrl);

            const string urlA = "https://cache-a.example";
            await File.WriteAllTextAsync(
                store.SettingsFilePath,
                JsonSerializer.Serialize(new AppSettings(ApiBaseUrl: urlA), RpcJsonOptions.Default));
            File.SetLastWriteTimeUtc(store.SettingsFilePath, DateTime.UtcNow.AddMinutes(-30));

            var before = store.SettingsDiskReadCount;
            AppSettings? last = null;
            for (var i = 0; i < 100; i++)
            {
                last = await store.LoadSettingsAsync();
            }

            Assert.NotNull(last);
            Assert.Equal(urlA, last.ApiBaseUrl);
            Assert.Equal(before + 1, store.SettingsDiskReadCount);

            const string urlB = "https://cache-b.example";
            await File.WriteAllTextAsync(
                store.SettingsFilePath,
                JsonSerializer.Serialize(new AppSettings(ApiBaseUrl: urlB), RpcJsonOptions.Default));
            File.SetLastWriteTimeUtc(store.SettingsFilePath, DateTime.UtcNow.AddHours(3));
            var refreshed = await store.LoadSettingsAsync();
            Assert.Equal(urlB, refreshed.ApiBaseUrl);
            Assert.Equal(before + 2, store.SettingsDiskReadCount);

            const string urlC = "https://cache-c.example";
            var saved = await store.SaveSettingsAsync(new AppSettings(Theme: ThemeNames.NordFrost, ApiBaseUrl: urlC));
            var afterSave = await store.LoadSettingsAsync();
            Assert.Equal(urlC, saved.ApiBaseUrl);
            Assert.Equal(ThemeNames.NordFrost, saved.Theme);
            Assert.Equal(urlC, afterSave.ApiBaseUrl);
            Assert.Equal(ThemeNames.NordFrost, afterSave.Theme);
            Assert.Equal(PermissionModes.Default, afterSave.PermissionMode);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void AppDatabase_ConcurrentSessionWorkspaceAccess_NoErrors_BusyTimeoutAndDefaultCache()
    {
        var root = Path.Combine(Path.GetTempPath(), "wf-w002-db-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var db = new AppDatabase(Path.Combine(root, "workfunny.db"));
        try
        {
            Assert.DoesNotContain("Cache=Shared", db.ConnectionString, StringComparison.OrdinalIgnoreCase);
            var builder = new SqliteConnectionStringBuilder(db.ConnectionString);
            Assert.NotEqual(SqliteCacheMode.Shared, builder.Cache);

            using (var first = db.OpenConnectionForTest())
            using (var second = db.OpenConnectionForTest())
            {
                Assert.True(ReadBusyTimeout(first) >= 5000);
                Assert.True(ReadBusyTimeout(second) >= 5000);
            }

            var workspace = db.UpsertWorkspace(root);
            var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var workers = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
            {
                try
                {
                    for (var n = 0; n < 20; n++)
                    {
                        var session = db.CreateSession($"w{worker}-{n}", "model", workspace.Id);
                        var loaded = db.GetSession(session.Id);
                        if (loaded is null)
                        {
                            throw new InvalidOperationException($"session {session.Id} missing after create");
                        }

                        _ = db.ListSessions();
                        _ = db.ListWorkspaces();
                        var touched = db.TouchWorkspace(workspace.Id);
                        if (!string.Equals(touched.Id, workspace.Id, StringComparison.Ordinal))
                        {
                            throw new InvalidOperationException("workspace id changed");
                        }
                    }
                }
                catch (Exception ex)
                {
                    errors.Enqueue(ex.ToString());
                }
            })).ToArray();

            Task.WaitAll(workers);
            Assert.True(errors.IsEmpty, string.Join(Environment.NewLine, errors));
        }
        finally
        {
            db.Dispose();
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void PtyOutputCoalescer_MergesWithin16ms_FlushesOver8Kb_FlushesRemainder_KeepsCharacters()
    {
        var withinWindow = new List<string>();
        var coalescer = new PtyOutputCoalescer();
        foreach (var part in new[] { "a", "b", "c" })
        {
            var flushed = coalescer.Append(part, 50);
            if (flushed is not null)
            {
                withinWindow.Add(flushed);
            }
        }

        Assert.Empty(withinWindow);
        Assert.Null(coalescer.FlushDue(50 + PtyOutputCoalescer.FlushWindowMs - 1));
        var merged = coalescer.FlushDue(50 + PtyOutputCoalescer.FlushWindowMs);
        Assert.Equal("abc", merged);

        var exact = new string('a', PtyOutputCoalescer.FlushByteLimit);
        Assert.Null(coalescer.Append(exact, 2_000));
        Assert.Equal(exact + "Z", coalescer.Append("Z", 2_001));

        Assert.Null(coalescer.Append("tail", 3_000));
        Assert.Equal("tail", coalescer.FlushDue(3_000 + PtyOutputCoalescer.FlushWindowMs));
        Assert.Null(coalescer.FlushRemainder());

        var mixed = new PtyOutputCoalescer();
        var expected = new StringBuilder();
        var actual = new StringBuilder();
        var big = new string('m', PtyOutputCoalescer.FlushByteLimit + 100);
        expected.Append(big);
        AppendIfAny(actual, mixed.Append(big, 0));
        expected.Append("rest");
        AppendIfAny(actual, mixed.Append("rest", 4));
        AppendIfAny(actual, mixed.FlushDue(4 + PtyOutputCoalescer.FlushWindowMs));
        AppendIfAny(actual, mixed.FlushRemainder());
        Assert.Equal(expected.ToString(), actual.ToString());
    }

    [Fact]
    public void CpuWarn_IdleTwoWindowsOver85_True_ActiveOrSingleWindow_False()
    {
        Assert.True(Program.ShouldWarnSustainedSingleCoreCpu(isIdle: true, previousWindowRatio: 0.86, currentWindowRatio: 0.91));
        Assert.False(Program.ShouldWarnSustainedSingleCoreCpu(isIdle: false, previousWindowRatio: 0.99, currentWindowRatio: 0.99));
        Assert.False(Program.ShouldWarnSustainedSingleCoreCpu(isIdle: true, previousWindowRatio: 0.90, currentWindowRatio: 0.50));
        Assert.False(Program.ShouldWarnSustainedSingleCoreCpu(isIdle: true, previousWindowRatio: 0.40, currentWindowRatio: 0.99));
        Assert.False(Program.ShouldWarnSustainedSingleCoreCpu(isIdle: true, previousWindowRatio: 0.85, currentWindowRatio: 0.99));
        Assert.Equal(0.9, Program.ComputeCpuWindowRatio(TimeSpan.FromMilliseconds(900), TimeSpan.FromSeconds(1)), 3);
        Assert.Equal(0d, Program.ComputeCpuWindowRatio(TimeSpan.FromSeconds(1), TimeSpan.Zero));
    }

    private static long ReadBusyTimeout(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout;";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static void AppendIfAny(StringBuilder target, string? chunk)
    {
        if (chunk is not null)
        {
            target.Append(chunk);
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class RepeatingLineReader : TextReader
    {
        private readonly string? _line;

        public RepeatingLineReader(string? line) => _line = line;

        public override string? ReadLine() => _line;
    }

    private sealed class SequenceTextReader : TextReader
    {
        private readonly string?[] _lines;
        private int _index;

        public SequenceTextReader(params string?[] lines) => _lines = lines;

        public override string? ReadLine()
        {
            var index = Interlocked.Increment(ref _index) - 1;
            return index >= _lines.Length ? null : _lines[index];
        }
    }

    private sealed class BlockingUntilReleaseReader : TextReader
    {
        private readonly ManualResetEventSlim _release;

        public BlockingUntilReleaseReader(ManualResetEventSlim release) => _release = release;

        public override string? ReadLine()
        {
            _release.Wait();
            return null;
        }
    }
}
