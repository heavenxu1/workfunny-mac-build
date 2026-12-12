using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Tests;

public sealed class WorkspaceWatcherHardeningTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_watcher_harden_{Guid.NewGuid():N}");

    public WorkspaceWatcherHardeningTests()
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
    public void SelfDataDirectoryWrites_DoNotEmitFsChanged_ButSrcLogsDoes()
    {
        var workspace = Path.Combine(_tempDir, "ws-self");
        var logsDir = Path.Combine(workspace, "wf-self-logs");
        Directory.CreateDirectory(logsDir);

        var prefixRoot = Path.Combine(_tempDir, "prefix-root");
        Directory.CreateDirectory(prefixRoot);
        Assert.True(WorkspaceWatcherService.IsPathUnderDirectoryPrefix(
            Path.Combine(prefixRoot, "a.log"),
            prefixRoot + Path.DirectorySeparatorChar));
        Assert.True(WorkspaceWatcherService.IsPathUnderDirectoryPrefix(prefixRoot, prefixRoot));
        Assert.False(WorkspaceWatcherService.IsPathUnderDirectoryPrefix(
            prefixRoot + "Extra" + Path.DirectorySeparatorChar + "a.log",
            prefixRoot));
        Assert.True(WorkspaceWatcherService.IsPathUnderDirectoryPrefix(
            prefixRoot.ToUpperInvariant(),
            prefixRoot.ToLowerInvariant()));

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            var libraryLogs = Path.Combine(profile, "Library", "Logs", "WorkFunny");
            Assert.True(WorkspaceWatcherService.IsPathUnderDirectoryPrefix(
                Path.Combine(libraryLogs, "host.log"),
                libraryLogs));
            Assert.False(WorkspaceWatcherService.IsPathUnderDirectoryPrefix(
                Path.Combine(profile, "src", "logs", "a.ts"),
                libraryLogs));
        }

        using var watcher = new WorkspaceWatcherService();
        watcher.DebounceDueOverrideMs = Timeout.Infinite;
        var events = new ConcurrentQueue<RpcEvent>();
        watcher.EventEmitted += events.Enqueue;

        var previousLogs = Environment.GetEnvironmentVariable("WORKFUNNY_LOGS_DIR");
        try
        {
            Environment.SetEnvironmentVariable("WORKFUNNY_LOGS_DIR", logsDir);
            watcher.Watch(workspace);
        }
        finally
        {
            Environment.SetEnvironmentVariable("WORKFUNNY_LOGS_DIR", previousLogs);
        }

        SettleWatcher(watcher);
        events.Clear();

        for (var i = 0; i < 20; i++)
        {
            var file = Path.Combine(logsDir, $"evt-{i}.jsonl");
            File.WriteAllText(file, "log-line-" + i);
            watcher.SimulateNativeCallback(file);
        }

        SimulateSelfDataPath(watcher, Environment.SpecialFolder.ApplicationData);
        SimulateSelfDataPath(watcher, Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            watcher.SimulateNativeCallback(Path.Combine(profile, "Library", "Logs", "WorkFunny", "host.log"));
        }

        Thread.Sleep(400);
        watcher.FlushDebouncedChanges();
        Thread.Sleep(200);
        watcher.FlushDebouncedChanges();
        Assert.DoesNotContain(events, e => e.Event == "fs.changed");

        events.Clear();
        var business = Path.Combine(workspace, "src", "logs", "a.ts");
        Directory.CreateDirectory(Path.GetDirectoryName(business)!);
        File.WriteAllText(business, "export const a = 1;\n");
        watcher.SimulateNativeCallback(business);
        Thread.Sleep(250);
        watcher.FlushDebouncedChanges();

        Assert.Contains(events, e =>
            e.Event == "fs.changed" &&
            e.Payload is FsChangedEvent fs &&
            fs.ChangedPaths.Any(p => p.Contains("src/logs/a.ts", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void BroadRoot_DisablesRecursionAndEmitsDegraded_NormalDirectoryStaysRecursive()
    {
        var driveRoot = Path.GetPathRoot(Path.GetFullPath(_tempDir));
        Assert.False(string.IsNullOrWhiteSpace(driveRoot));
        Assert.True(WorkspaceWatcherService.IsBroadWatchRoot("/"));
        Assert.True(WorkspaceWatcherService.IsBroadWatchRoot(driveRoot!));
        Assert.False(WorkspaceWatcherService.IsBroadWatchRoot(Path.Combine(driveRoot!, "Windows")));

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.False(string.IsNullOrWhiteSpace(profile));
        Assert.True(WorkspaceWatcherService.IsBroadWatchRoot(profile));
        Assert.False(WorkspaceWatcherService.IsBroadWatchRoot(Path.Combine(profile, "Documents")));
        Assert.False(WorkspaceWatcherService.IsBroadWatchRoot(_tempDir));

        using var watcher = new WorkspaceWatcherService();
        TryAssertLiveBroadWatch(watcher, driveRoot!);
        TryAssertLiveBroadWatch(watcher, profile);

        var normal = Path.Combine(_tempDir, "normal-ws");
        Directory.CreateDirectory(normal);
        var events = new ConcurrentQueue<RpcEvent>();
        watcher.EventEmitted += events.Enqueue;
        watcher.Watch(normal);
        Assert.True(watcher.IncludeSubdirectories);
        Assert.True(watcher.EnableRaisingEvents);
        Assert.False(watcher.IsCircuitOpen);
        Assert.DoesNotContain(events, e => e.Event == "watcher.degraded");
        watcher.Stop();
    }

    [Fact]
    public void IgnoredSegments_IncludePlatformNoise_ButNotGenericLogs()
    {
        Assert.True(WorkspaceWatcherService.IsIgnoredRelativePath(".local/share/x"));
        Assert.True(WorkspaceWatcherService.IsIgnoredRelativePath(".config/app/x"));
        Assert.True(WorkspaceWatcherService.IsIgnoredRelativePath(".cache/x"));
        Assert.True(WorkspaceWatcherService.IsIgnoredRelativePath("Library/Logs/x"));
        Assert.True(WorkspaceWatcherService.IsIgnoredRelativePath(".Trash/x"));
        Assert.True(WorkspaceWatcherService.IsIgnoredRelativePath("docs/.DS_Store"));
        Assert.True(WorkspaceWatcherService.IsIgnoredRelativePath(".Spotlight-V100/Store"));
        Assert.True(WorkspaceWatcherService.IsIgnoredRelativePath(".fseventsd/x"));
        Assert.True(WorkspaceWatcherService.IsIgnoredRelativePath("DerivedData/Build/x"));
        Assert.True(WorkspaceWatcherService.IsIgnoredRelativePath(".build/checkouts/x"));
        Assert.True(WorkspaceWatcherService.IsIgnoredRelativePath("Pods/Pod.x"));
        Assert.True(WorkspaceWatcherService.IsIgnoredRelativePath("vendor/pkg/x"));
        Assert.True(WorkspaceWatcherService.IsIgnoredRelativePath(".next/cache/x"));
        Assert.True(WorkspaceWatcherService.IsIgnoredRelativePath(".nuxt/dist/x"));
        Assert.True(WorkspaceWatcherService.IsIgnoredRelativePath(".turbo/cache/x"));
        Assert.True(WorkspaceWatcherService.IsIgnoredRelativePath(".gradle/caches/x"));
        Assert.True(WorkspaceWatcherService.IsIgnoredRelativePath(".idea/workspace.xml"));
        Assert.True(WorkspaceWatcherService.IsIgnoredRelativePath(".svelte-kit/output/x"));
        Assert.True(WorkspaceWatcherService.IsIgnoredRelativePath("coverage/lcov.info"));
        Assert.False(WorkspaceWatcherService.IsIgnoredRelativePath("src/logs/a.ts"));
        Assert.False(WorkspaceWatcherService.IsIgnoredRelativePath("logs/app.log"));
        Assert.False(WorkspaceWatcherService.IsIgnoredRelativePath("src/Program.cs"));
    }

    [Fact]
    public void DebounceMilliseconds_Is350OnMacOs_And150OnOtherPlatforms()
    {
        var expected = OperatingSystem.IsMacOS() ? 350 : 150;
        Assert.Equal(expected, WorkspaceWatcherService.DebounceMilliseconds);
        if (OperatingSystem.IsMacOS())
        {
            Assert.Equal(350, WorkspaceWatcherService.DebounceMilliseconds);
        }
        else
        {
            Assert.Equal(150, WorkspaceWatcherService.DebounceMilliseconds);
            Assert.NotEqual(350, WorkspaceWatcherService.DebounceMilliseconds);
        }
    }

    [Fact]
    public void CircuitBreaker_FewCallbacks_DoNotTripAndReuseOneTimer()
    {
        var clock = new MutableClock();
        using var watcher = WatchFrozen(Path.Combine(_tempDir, "few"), clock);
        Assert.Equal(TimeSpan.FromSeconds(30), watcher.CircuitCooldown);
        Assert.Equal(1, watcher.DebounceTimerAllocations);
        for (var i = 0; i < 32; i++)
        {
            watcher.SimulateNativeCallback(Path.Combine(watcher.CurrentWorkspacePath!, $"few-{i}.txt"));
        }

        Assert.False(watcher.IsCircuitOpen);
        Assert.True(watcher.EnableRaisingEvents);
        Assert.Equal(1, watcher.DebounceTimerAllocations);
        Assert.Equal(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), clock.UtcNow);
    }

    [Fact]
    public void CircuitBreaker_ThreeThousandCallbacks_TripAndKeepSingleTimer()
    {
        var dir = Path.Combine(_tempDir, "burst");
        using var watcher = WatchFrozen(dir, new MutableClock());
        for (var i = 0; i < 2000; i++)
        {
            watcher.SimulateNativeCallback(Path.Combine(dir, $"f{i}.txt"));
        }

        Assert.False(watcher.IsCircuitOpen);
        Assert.True(watcher.EnableRaisingEvents);
        Assert.Equal(1, watcher.DebounceTimerAllocations);

        watcher.SimulateNativeCallback(Path.Combine(dir, "f2000.txt"));
        Assert.True(watcher.IsCircuitOpen);
        Assert.False(watcher.EnableRaisingEvents);

        for (var i = 2001; i < 3000; i++)
        {
            watcher.SimulateNativeCallback(Path.Combine(dir, $"f{i}.txt"));
        }

        Assert.True(watcher.IsCircuitOpen);
        Assert.False(watcher.EnableRaisingEvents);
        Assert.Equal(1, watcher.DebounceTimerAllocations);
    }

    [Fact]
    public void CircuitBreaker_ThreeErrorsInsideTenSeconds_Trip_StaleErrorsDoNot()
    {
        var clock = new MutableClock();
        using var watcher = WatchFrozen(Path.Combine(_tempDir, "errors"), clock);
        var overflows = new List<FsChangedEvent>();
        watcher.EventEmitted += evt =>
        {
            if (evt.Payload is FsChangedEvent fs && fs.Kind == "overflow")
            {
                overflows.Add(fs);
            }
        };

        watcher.SimulateWatcherError();
        watcher.SimulateWatcherError();
        Assert.False(watcher.IsCircuitOpen);
        Assert.True(watcher.EnableRaisingEvents);
        Assert.Equal(2, overflows.Count);

        clock.UtcNow = clock.UtcNow.AddSeconds(11);
        watcher.SimulateWatcherError();
        watcher.SimulateWatcherError();
        Assert.False(watcher.IsCircuitOpen);
        Assert.True(watcher.EnableRaisingEvents);
        Assert.Equal(4, overflows.Count);

        watcher.SimulateWatcherError();
        Assert.True(watcher.IsCircuitOpen);
        Assert.False(watcher.EnableRaisingEvents);
        Assert.Equal(1, watcher.DebounceTimerAllocations);
        Assert.Equal(5, overflows.Count);
        Assert.All(overflows, fs =>
        {
            Assert.Equal("overflow", fs.Kind);
            Assert.Empty(fs.ChangedPaths);
        });
    }

    [Fact]
    public void CircuitBreaker_RecoversAfterCooldownUsingInjectedClock()
    {
        var dir = Path.Combine(_tempDir, "recover");
        var clock = new MutableClock();
        using var watcher = WatchFrozen(dir, clock);
        Assert.Equal(TimeSpan.FromSeconds(30), watcher.CircuitCooldown);
        for (var i = 0; i < 2001; i++)
        {
            watcher.SimulateNativeCallback(Path.Combine(dir, $"r{i}.txt"));
        }

        Assert.True(watcher.IsCircuitOpen);
        Assert.False(watcher.EnableRaisingEvents);

        clock.UtcNow = clock.UtcNow.AddSeconds(29);
        watcher.SimulateNativeCallback(Path.Combine(dir, "still-open.txt"));
        Assert.True(watcher.IsCircuitOpen);
        Assert.False(watcher.EnableRaisingEvents);

        clock.UtcNow = clock.UtcNow.AddSeconds(1);
        watcher.SimulateNativeCallback(Path.Combine(dir, "after-cooldown.txt"));
        Assert.False(watcher.IsCircuitOpen);
        Assert.True(watcher.EnableRaisingEvents);
        Assert.Equal(1, watcher.DebounceTimerAllocations);
    }

    [Fact]
    public void PendingPaths_At500StayListed_Over500CollapseToOneRefresh()
    {
        var dir = Path.Combine(_tempDir, "pending");
        Directory.CreateDirectory(dir);
        using var watcher = new WorkspaceWatcherService();
        watcher.DebounceDueOverrideMs = Timeout.Infinite;
        var events = new ConcurrentQueue<RpcEvent>();
        watcher.EventEmitted += events.Enqueue;
        watcher.Watch(dir);

        for (var i = 0; i < 500; i++)
        {
            watcher.SimulateNativeCallback(Path.Combine(dir, $"keep-{i}.txt"));
        }

        watcher.FlushDebouncedChanges();
        var listed = SingleFs(events);
        Assert.Equal(500, listed.ChangedPaths.Count);
        Assert.Contains("keep-0.txt", listed.ChangedPaths);
        Assert.Contains("keep-499.txt", listed.ChangedPaths);
        Assert.NotEqual("overflow", listed.Kind);
        Assert.False(watcher.IsCircuitOpen);

        events.Clear();
        for (var i = 0; i < 501; i++)
        {
            watcher.SimulateNativeCallback(Path.Combine(dir, $"fold-{i}.txt"));
        }

        watcher.FlushDebouncedChanges();
        var collapsed = SingleFs(events);
        Assert.Empty(collapsed.ChangedPaths);
        Assert.Equal("changed", collapsed.Kind);
        Assert.NotEqual("overflow", collapsed.Kind);
        Assert.Equal(1, watcher.DebounceTimerAllocations);
    }

    [Fact]
    public void SseChatService_Dispose_LeavesInjectedSkillLoaderAndWatcherUsable()
    {
        var skillsRoot = Path.Combine(_tempDir, "shared-skills");
        var appRoot = Path.Combine(_tempDir, "app-external");
        Directory.CreateDirectory(skillsRoot);
        using var skills = new SkillLoader(skillsRoot);
        using var watcher = new WorkspaceWatcherService();
        using var http = new HttpClient(new ImmediateNotFoundHandler());
        var api = new CloudApiClient(http, new DpapiTokenStore(Path.Combine(_tempDir, "auth-external")));
        var chat = new SseChatService(api, skills: skills, watcher: watcher, appDataRoot: appRoot);
        chat.Dispose();

        skills.Refresh();
        Assert.NotNull(skills.ListSkillMetadata());
        skills.SaveSkill(new SkillSaveRequest("StillAlive", "shared loader", "body"));
        Assert.Contains(skills.ListSkillMetadata(), s => s.Name == "StillAlive");

        var rewatch = Path.Combine(_tempDir, "rewatch");
        Directory.CreateDirectory(rewatch);
        watcher.Watch(rewatch);
        Assert.True(watcher.IncludeSubdirectories);
        Assert.True(watcher.EnableRaisingEvents);
        Assert.Equal(Path.GetFullPath(rewatch), watcher.CurrentWorkspacePath, StringComparer.OrdinalIgnoreCase);
        watcher.Stop();
    }

    [Fact]
    public void SseChatService_Dispose_ReleasesOwnedSkillLoaderAndWatcher()
    {
        using var http = new HttpClient(new ImmediateNotFoundHandler());
        var api = new CloudApiClient(http, new DpapiTokenStore(Path.Combine(_tempDir, "auth-owned")));
        var chat = new SseChatService(api, appDataRoot: Path.Combine(_tempDir, "app-owned"));
        var skills = chat.Skills;
        var watcher = chat.Watcher;
        chat.Dispose();

        Assert.Throws<ObjectDisposedException>(() => skills.Refresh());
        Assert.Throws<ObjectDisposedException>(() => skills.ListSkillMetadata());
        var ws = Path.Combine(_tempDir, "owned-ws");
        Directory.CreateDirectory(ws);
        Assert.Throws<ObjectDisposedException>(() => watcher.Watch(ws));
    }

    [Fact]
    public void WaitAsyncDispose_HungTaskReturnsWithinTwoSeconds_CompletedTaskDoesNotWait()
    {
        Assert.Equal(TimeSpan.FromSeconds(1.5), SseChatService.AsyncDisposeTimeout);

        var completed = Stopwatch.StartNew();
        var completedError = Record.Exception(() =>
            SseChatService.WaitAsyncDispose(Task.CompletedTask, SseChatService.AsyncDisposeTimeout));
        completed.Stop();
        Assert.Null(completedError);
        Assert.InRange(completed.ElapsedMilliseconds, 0, 500);

        var faultedError = Record.Exception(() =>
            SseChatService.WaitAsyncDispose(
                Task.FromException(new InvalidOperationException("dispose failed")),
                SseChatService.AsyncDisposeTimeout));
        Assert.Null(faultedError);

        var hung = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        long elapsedMs = -1;
        Exception? threadError = null;
        var thread = new Thread(() =>
        {
            try
            {
                var sw = Stopwatch.StartNew();
                SseChatService.WaitAsyncDispose(hung, SseChatService.AsyncDisposeTimeout);
                sw.Stop();
                elapsedMs = sw.ElapsedMilliseconds;
            }
            catch (Exception ex)
            {
                threadError = ex;
            }
        })
        {
            IsBackground = true,
            Name = "wf-dispose-timeout"
        };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(3)), "WaitAsyncDispose blocked past 3 seconds.");
        Assert.Null(threadError);
        Assert.InRange(elapsedMs, 1200, 2500);
    }

    [Fact]
    public void SkillLoader_SimulateWatcherError_DegradesHotReloadWithoutThrowing()
    {
        using (var bare = new SkillLoader(Path.Combine(_tempDir, "bare-skills")))
        {
            var bareError = Record.Exception(() => bare.SimulateWatcherError());
            Assert.Null(bareError);
            Assert.True(bare.IsHotReloadDegraded);
            Assert.False(bare.IsHotReloadRaisingEvents);
        }

        var root = Path.Combine(_tempDir, "hot-skills");
        using var loader = new SkillLoader(root);
        loader.EnableHotReload();
        loader.Refresh();
        Assert.Empty(loader.ListSkillMetadata());
        Assert.False(loader.IsHotReloadDegraded);
        Assert.True(loader.IsHotReloadRaisingEvents);

        var simulateError = Record.Exception(() => loader.SimulateWatcherError());
        Assert.Null(simulateError);
        Assert.True(loader.IsHotReloadDegraded);
        Assert.False(loader.IsHotReloadRaisingEvents);

        var skillDir = Path.Combine(root, "demo");
        Directory.CreateDirectory(skillDir);
        File.WriteAllText(
            Path.Combine(skillDir, "SKILL.md"),
            "---\nname: Demo\ndescription: after degrade\n---\nbody\n");
        var listed = loader.ListSkillMetadata();
        Assert.Contains(listed, s => string.Equals(s.Name, "Demo", StringComparison.OrdinalIgnoreCase));
        loader.Refresh();
        Assert.Contains(loader.ListSkillMetadata(), s => s.Name == "Demo");
    }

    private static void SimulateSelfDataPath(WorkspaceWatcherService watcher, Environment.SpecialFolder folder)
    {
        var root = Environment.GetFolderPath(folder);
        if (string.IsNullOrWhiteSpace(root))
        {
            return;
        }

        watcher.SimulateNativeCallback(Path.Combine(root, "WorkFunny", "state.db"));
    }

    private static void SettleWatcher(WorkspaceWatcherService watcher)
    {
        Thread.Sleep(300);
        watcher.FlushDebouncedChanges();
        Thread.Sleep(100);
        watcher.FlushDebouncedChanges();
    }

    private static WorkspaceWatcherService WatchFrozen(string directory, MutableClock clock)
    {
        Directory.CreateDirectory(directory);
        clock.UtcNow = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var watcher = new WorkspaceWatcherService
        {
            DebounceDueOverrideMs = Timeout.Infinite,
            UtcNow = () => clock.UtcNow
        };
        watcher.Watch(directory);
        return watcher;
    }

    private sealed class MutableClock
    {
        public DateTime UtcNow { get; set; }
    }

    private static void TryAssertLiveBroadWatch(WorkspaceWatcherService watcher, string path)
    {
        var events = new ConcurrentQueue<RpcEvent>();
        void OnEvent(RpcEvent evt) => events.Enqueue(evt);
        watcher.EventEmitted += OnEvent;
        try
        {
            try
            {
                watcher.Watch(path);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException or System.Security.SecurityException or PlatformNotSupportedException)
            {
                return;
            }

            Assert.False(watcher.IncludeSubdirectories);
            Assert.True(watcher.EnableRaisingEvents);
            var degraded = Assert.Single(events.Where(e => e.Event == "watcher.degraded"));
            var payload = Assert.IsType<WorkspaceWatcherService.WatcherDegradedPayload>(degraded.Payload);
            Assert.Equal("broad-root", payload.Reason);
            Assert.Equal(Path.GetFullPath(path), payload.WorkspacePath, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            watcher.EventEmitted -= OnEvent;
            watcher.Stop();
        }
    }

    private static FsChangedEvent SingleFs(IEnumerable<RpcEvent> events)
    {
        var matches = events.Where(e => e.Event == "fs.changed").Select(e => e.Payload).OfType<FsChangedEvent>().ToList();
        return Assert.Single(matches);
    }

    private sealed class ImmediateNotFoundHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
