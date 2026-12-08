using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WorkFunny.Engine.Lsp.Protocol;
using WorkFunny.Platform.Abstractions;
using LspRange = WorkFunny.Engine.Lsp.Protocol.Range;

namespace WorkFunny.Engine.Lsp.Tests;

public sealed class LspServiceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        $"wf_lsp_service_{Guid.NewGuid():N}");

    public LspServiceTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            RemoveReparsePointsRecursively(_tempDir);
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task StartServerAsync_RejectsUntrustedWorkspaceBeforeSpawningChildProcess()
    {
        var supervisor = new TestOsPipeProcessSupervisor();
        var trust = new TestWorkspaceTrustChecker();
        var localAppData = Path.Combine(_tempDir, "localappdata");
        var workspace = Path.Combine(_tempDir, "untrusted-ws");
        Directory.CreateDirectory(workspace);

        var registry = CreateMockRegistry();
        await using var service = new LspService(
            supervisor,
            trust,
            new TestPathSafetyChecker(),
            new TestEnvScrubber(localAppData),
            registry,
            new LspServiceOptions { LocalAppDataOverride = localAppData });

        var ex = await Assert.ThrowsAsync<LspWorkspaceUntrustedException>(() =>
            service.StartServerAsync(workspace, "csharp"));

        Assert.Equal(PathKey.Normalize(workspace), ex.CanonicalWorkspaceRoot);
        Assert.Equal(0, supervisor.StartCount);
        Assert.Equal(0, service.ActiveServerCount);
    }

    [Fact]
    public async Task StartServerAsync_IsolatesLspTempDirectoryAndSetsRestrictedEnvAndInitOptions()
    {
        var supervisor = new TestOsPipeProcessSupervisor();
        var trust = new TestWorkspaceTrustChecker();
        var localAppData = Path.Combine(_tempDir, "localappdata");
        var workspace = Path.Combine(_tempDir, "trusted-ws");
        Directory.CreateDirectory(workspace);
        trust.Trust(workspace);

        var registry = CreateMockRegistry();
        await using var service = new LspService(
            supervisor,
            trust,
            new TestPathSafetyChecker(),
            new TestEnvScrubber(localAppData),
            registry,
            new LspServiceOptions { LocalAppDataOverride = localAppData });

        var session = await service.StartServerAsync(workspace, "csharp");
        Assert.Equal(LspSessionState.Ready, session.State);

        var spec = supervisor.LastLaunchSpec;
        Assert.NotNull(spec);
        Assert.NotNull(spec!.FullEnvironment);

        var expectedLspTmp = PathKey.Normalize(Path.Combine(localAppData, "WorkFunny", "lsp-tmp"));
        Assert.Equal(expectedLspTmp, spec.FullEnvironment!["TEMP"]);
        Assert.Equal(expectedLspTmp, spec.FullEnvironment["TMP"]);
        Assert.Equal(expectedLspTmp, spec.FullEnvironment["TMPDIR"]);
        Assert.DoesNotContain(".workfunny", expectedLspTmp, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("local", spec.FullEnvironment["GOTOOLCHAIN"]);

        // Also verify restricted initialization options for rust-analyzer & typescript
        var rustInit = LspService.BuildRestrictedInitializationOptions("rust-analyzer");
        Assert.NotNull(rustInit);
        Assert.False(rustInit!.Value.GetProperty("cargo").GetProperty("buildScripts").GetProperty("enable").GetBoolean());
        Assert.False(rustInit.Value.GetProperty("procMacro").GetProperty("enable").GetBoolean());

        var tsInit = LspService.BuildRestrictedInitializationOptions("typescript-language-server");
        Assert.NotNull(tsInit);
        Assert.False(tsInit!.Value.GetProperty("tsserver").GetProperty("useWorkspaceTsdk").GetBoolean());
    }

    [Fact]
    public async Task PoolLruAndSwitchWorkspace_EvictsLeastRecentlyUsedAndOldWorkspaceServers()
    {
        var supervisor = new TestOsPipeProcessSupervisor();
        var trust = new TestWorkspaceTrustChecker();
        var localAppData = Path.Combine(_tempDir, "localappdata");
        var ws1 = Path.Combine(_tempDir, "ws1");
        var ws2 = Path.Combine(_tempDir, "ws2");
        Directory.CreateDirectory(ws1);
        Directory.CreateDirectory(ws2);
        trust.Trust(ws1);
        trust.Trust(ws2);

        var registry = CreateMockRegistry("srvA", "srvB", "srvC");
        await using var service = new LspService(
            supervisor,
            trust,
            new TestPathSafetyChecker(),
            new TestEnvScrubber(localAppData),
            registry,
            new LspServiceOptions
            {
                LocalAppDataOverride = localAppData,
                MaxActiveServers = 2
            });

        var sA = await service.StartServerAsync(ws1, "srvA");
        var sB = await service.StartServerAsync(ws1, "srvB");
        Assert.Equal(2, service.ActiveServerCount);

        // Touch sA so sB becomes LRU, then start sC -> sB should be evicted & closed!
        Assert.True(service.TryGetActiveSession(ws1, "srvA", out _));
        var sC = await service.StartServerAsync(ws1, "srvC");

        Assert.Equal(2, service.ActiveServerCount);
        Assert.Equal(LspSessionState.Closed, sB.State);
        Assert.Equal(LspSessionState.Ready, sA.State);
        Assert.Equal(LspSessionState.Ready, sC.State);

        // SwitchWorkspaceAsync(ws2) evicts all ws1 servers (sA and sC).
        await service.SwitchWorkspaceAsync(ws2);
        Assert.Equal(0, service.ActiveServerCount);
        Assert.Equal(LspSessionState.Closed, sA.State);
        Assert.Equal(LspSessionState.Closed, sC.State);
    }

    [Fact]
    public void ValidateAndPlanWorkspaceEdit_AcceptsValidWorkspaceFiles_AndRejectsUnsafeUrisAndEscapes()
    {
        var trust = new TestWorkspaceTrustChecker();
        var workspace = Path.Combine(_tempDir, "ws-edit");
        var outsideDir = Path.Combine(_tempDir, "outside");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(outsideDir);

        var insideFile = Path.Combine(workspace, "src", "App.cs");
        var outsideFile = Path.Combine(outsideDir, "secret.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(insideFile)!);
        File.WriteAllText(insideFile, "class App {}");
        File.WriteAllText(outsideFile, "secret");

        var service = new LspService(
            new TestOsPipeProcessSupervisor(),
            trust,
            new TestPathSafetyChecker(),
            new TestEnvScrubber(_tempDir),
            new LspServerRegistry(_tempDir));

        // Positive: valid workspace edits
        var validEdit = new WorkspaceEdit
        {
            Changes = new Dictionary<string, IReadOnlyList<TextEdit>>
            {
                [LspUri.FromPath(insideFile)] =
                [
                    new TextEdit { Range = new LspRange(new Position(0, 0), new Position(0, 5)), NewText = "public class" }
                ]
            },
            DocumentChanges =
            [
                DocumentChange.FromCreateFile(new CreateFile { Uri = LspUri.FromPath(Path.Combine(workspace, "src", "New.cs")) }),
                DocumentChange.FromRenameFile(new RenameFile
                {
                    OldUri = LspUri.FromPath(insideFile),
                    NewUri = LspUri.FromPath(Path.Combine(workspace, "src", "Renamed.cs"))
                })
            ]
        };

        var validPlan = service.ValidateAndPlanWorkspaceEdit(validEdit, workspace);
        Assert.True(validPlan.IsValid);
        Assert.Single(validPlan.TextEdits);
        Assert.Equal(2, validPlan.ResourceOperations.Count);

        // Negative counter-examples: non-file schemes, UNC, workspace escape, L0 forbidden path
        string[] unsafeUris =
        [
            "https://evil.example/payload.cs",
            "http://127.0.0.1/a.cs",
            "vscode-vfs://github/owner/repo/a.cs",
            "file://fileserver/share/a.cs",
            LspUri.FromPath(outsideFile),
            LspUri.FromPath(Path.Combine(workspace, ".ssh", "id_rsa"))
        ];

        foreach (var badUri in unsafeUris)
        {
            var badEdit = new WorkspaceEdit
            {
                Changes = new Dictionary<string, IReadOnlyList<TextEdit>>
                {
                    [LspUri.FromPath(insideFile)] = [new TextEdit { Range = default, NewText = "ok" }],
                    [badUri] = [new TextEdit { Range = default, NewText = "bad" }]
                }
            };

            var rejected = service.ValidateAndPlanWorkspaceEdit(badEdit, workspace);
            Assert.False(rejected.IsValid, $"Expected rejection for URI '{badUri}'.");
            Assert.Equal(badUri, rejected.RejectedUri);
            Assert.Empty(rejected.TextEdits);
        }

        // Negative: RenameFile escaping workspace via NewUri must also be rejected
        var escapeRenameEdit = new WorkspaceEdit
        {
            DocumentChanges =
            [
                DocumentChange.FromRenameFile(new RenameFile
                {
                    OldUri = LspUri.FromPath(insideFile),
                    NewUri = LspUri.FromPath(outsideFile)
                })
            ]
        };
        Assert.False(service.ValidateAndPlanWorkspaceEdit(escapeRenameEdit, workspace).IsValid);

        // Negative (Windows junction): symlink/junction inside workspace pointing outside MUST be rejected
        if (OperatingSystem.IsWindows())
        {
            var junctionPath = Path.Combine(workspace, "linked-outside");
            CreateJunction(junctionPath, outsideDir);
            var junctionFileUri = LspUri.FromPath(Path.Combine(junctionPath, "secret.txt"));
            var junctionEdit = new WorkspaceEdit
            {
                Changes = new Dictionary<string, IReadOnlyList<TextEdit>>
                {
                    [junctionFileUri] = [new TextEdit { Range = default, NewText = "escape" }]
                }
            };
            Assert.False(service.ValidateAndPlanWorkspaceEdit(junctionEdit, workspace).IsValid);
        }
    }

    [Fact]
    public async Task PushDiagnosticsDebounce_CoalescesBurstsOver150ms_DropsStaleVersions_AndComputesSummaryCounts()
    {
        var workspace = Path.Combine(_tempDir, "ws-diag");
        Directory.CreateDirectory(workspace);
        var filePath = Path.Combine(workspace, "Main.cs");
        var fileUri = LspUri.FromPath(filePath);
        var timeProvider = new DeterministicTimerTimeProvider();

        await using var service = new LspService(
            new TestOsPipeProcessSupervisor(),
            new TestWorkspaceTrustChecker(),
            new TestPathSafetyChecker(),
            new TestEnvScrubber(_tempDir),
            new LspServerRegistry(_tempDir),
            new LspServiceOptions
            {
                DiagnosticsDebounceInterval = TimeSpan.FromMilliseconds(150),
                TimeProvider = timeProvider
            });

        service.Ownership.AcquireOpen(filePath, DocumentOwner.Editor, "csharp", version: 3, text: "v3");

        var flushes = new ConcurrentQueue<PushDiagnosticsFlushEvent>();
        var firstFlush = new TaskCompletionSource<PushDiagnosticsFlushEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.DiagnosticsFlushed += evt =>
        {
            flushes.Enqueue(evt);
            firstFlush.TrySetResult(evt);
        };

        // Stale push (version 1 < current version 3) MUST be dropped.
        service.IngestPushDiagnostics(workspace, new PublishDiagnosticsParams
        {
            Uri = fileUri,
            Version = 1,
            Diagnostics = [new Diagnostic { Severity = DiagnosticSeverity.Error, Message = "stale" }]
        });

        // Rapid burst of 4 updates at version 3 -> must coalesce into 1 flush after ~150ms!
        for (var i = 1; i <= 4; i++)
        {
            service.IngestPushDiagnostics(workspace, new PublishDiagnosticsParams
            {
                Uri = fileUri,
                Version = 3,
                Diagnostics =
                [
                    new Diagnostic { Severity = DiagnosticSeverity.Error, Message = $"err-{i}" },
                    new Diagnostic { Severity = DiagnosticSeverity.Warning, Message = $"warn-{i}" }
                ]
            });
        }

        // Before crossing the 150ms debounce window, no flush may fire.
        timeProvider.Advance(TimeSpan.FromMilliseconds(100));
        await Task.Yield();
        Assert.Empty(flushes);
        Assert.False(firstFlush.Task.IsCompleted);

        // Advancing another 80ms crosses 150ms and flushes the coalesced burst once.
        timeProvider.Advance(TimeSpan.FromMilliseconds(80));
        var flushed = await firstFlush.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Advancing further confirms no extra uncoalesced flushes fire.
        timeProvider.Advance(TimeSpan.FromMilliseconds(300));
        await Task.Yield();

        Assert.Single(flushes);
        Assert.Equal(1, flushed.FileSummary.ErrorCount);
        Assert.Equal(1, flushed.FileSummary.WarningCount);
        Assert.Equal("err-4", flushed.Diagnostics[0].Message);

        var wsSummary = service.GetWorkspaceDiagnosticsSummary(workspace);
        Assert.Equal(1, wsSummary.ErrorCount);
        Assert.Equal(1, wsSummary.WarningCount);
    }

    [Fact]
    public async Task P2_1_HighFrequencyDiagnosticsBurstConcurrentWithDisposeAndSwitch_NeverThrowsObjectDisposedException()
    {
        var workspace = Path.Combine(_tempDir, "ws-p2-1");
        Directory.CreateDirectory(workspace);
        var filePath = Path.Combine(workspace, "Hot.cs");
        var fileUri = LspUri.FromPath(filePath);

        var unhandled = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        for (var round = 0; round < 5; round++)
        {
            var service = new LspService(
                new TestOsPipeProcessSupervisor(),
                new TestWorkspaceTrustChecker(),
                new TestPathSafetyChecker(),
                new TestEnvScrubber(_tempDir),
                new LspServerRegistry(_tempDir),
                new LspServiceOptions
                {
                    DiagnosticsDebounceInterval = TimeSpan.FromMilliseconds(5)
                });

            var producer = Task.Run(() =>
            {
                try
                {
                    for (var i = 0; i < 40; i++)
                    {
                        service.IngestPushDiagnostics(workspace, new PublishDiagnosticsParams
                        {
                            Uri = fileUri,
                            Version = i + 1,
                            Diagnostics = [new Diagnostic { Severity = DiagnosticSeverity.Warning, Message = $"w-{i}" }]
                        });
                    }
                }
                catch (Exception ex)
                {
                    unhandled.Enqueue(ex);
                }
            });

            var switcher = Task.Run(async () =>
            {
                try
                {
                    for (var i = 0; i < 5; i++)
                    {
                        await service.EvictWorkspaceAsync(workspace);
                    }
                }
                catch (Exception ex)
                {
                    unhandled.Enqueue(ex);
                }
            });

            await service.DisposeAsync();
            await Task.WhenAll(producer, switcher);
        }

        Assert.Empty(unhandled);
    }

    [Fact]
    public async Task P2_2_DisposeDuringInFlightStartServer_DisposesSessionWithoutPoolLeak_AndEvictWorkspaceTargetsOnlyTargetWorkspace()
    {
        var ws1 = Path.Combine(_tempDir, "ws1-evict");
        var ws2 = Path.Combine(_tempDir, "ws2-keep");
        Directory.CreateDirectory(ws1);
        Directory.CreateDirectory(ws2);

        var trust = new TestWorkspaceTrustChecker();
        trust.Trust(ws1);
        trust.Trust(ws2);

        // 1. EvictWorkspaceAsync evicts only target workspace (ws1) while keeping ws2 intact
        var supervisor1 = new TestOsPipeProcessSupervisor();
        var registry1 = CreateMockRegistry("csharp-ls");
        await using (var service = new LspService(
            supervisor1,
            trust,
            new TestPathSafetyChecker(),
            new TestEnvScrubber(_tempDir),
            registry1,
            new LspServiceOptions { LocalAppDataOverride = _tempDir, MaxActiveServers = 4 }))
        {
            var s1 = await service.StartServerAsync(ws1, "csharp");
            var s2 = await service.StartServerAsync(ws2, "csharp");
            Assert.Equal(2, service.ActiveServerCount);

            await service.EvictWorkspaceAsync(ws1);
            Assert.Equal(1, service.ActiveServerCount);
            Assert.Equal(LspSessionState.Closed, s1.State);
            Assert.False(service.TryGetActiveSession(ws1, "csharp", out _));
            Assert.True(service.TryGetActiveSession(ws2, "csharp", out var active2));
            Assert.Same(s2, active2);
            Assert.Equal(LspSessionState.Ready, s2.State);
        }

        // 2. Concurrent DisposeAsync while StartServerAsync is awaiting InitializeAsync must dispose session & throw ObjectDisposedException
        var pausingSupervisor = new PausingInitializePipeSupervisor();
        var registry2 = CreateMockRegistry("csharp-ls");
        var raceService = new LspService(
            pausingSupervisor,
            trust,
            new TestPathSafetyChecker(),
            new TestEnvScrubber(_tempDir),
            registry2,
            new LspServiceOptions { LocalAppDataOverride = _tempDir });

        var startTask = raceService.StartServerAsync(ws1, "csharp");
        Assert.True(await pausingSupervisor.WaitForInitializeReceivedAsync(TimeSpan.FromSeconds(5)));

        // Dispose LspService while InitializeAsync is paused mid-flight
        var disposeTask = raceService.DisposeAsync().AsTask();
        await disposeTask;

        // Release InitializeAsync response now that LspService is disposed
        pausingSupervisor.ReleaseInitializeResponse();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => startTask);
        Assert.Equal(0, raceService.ActiveServerCount);
        Assert.NotNull(pausingSupervisor.LastHandle);
        Assert.True(pausingSupervisor.LastHandle!.HasExited);
    }

    [Fact]
    public async Task Round2_P1_1_SwitchWorkspaceAndEvictWorkspace_EvictOwnershipEntriesForAffectedWorkspacesOnly()
    {
        var wsA = Path.Combine(_tempDir, "ws-own-a");
        var wsB = Path.Combine(_tempDir, "ws-own-b");
        Directory.CreateDirectory(wsA);
        Directory.CreateDirectory(wsB);

        var fileA = Path.Combine(wsA, "A.cs");
        var fileB = Path.Combine(wsB, "B.cs");
        File.WriteAllText(fileA, "class A {}");
        File.WriteAllText(fileB, "class B {}");

        var trust = new TestWorkspaceTrustChecker();
        trust.Trust(wsA);
        trust.Trust(wsB);

        await using var service = new LspService(
            new TestOsPipeProcessSupervisor(),
            trust,
            new TestPathSafetyChecker(),
            new TestEnvScrubber(_tempDir),
            CreateMockRegistry("csharp-ls"),
            new LspServiceOptions { LocalAppDataOverride = _tempDir, MaxActiveServers = 4 });

        var openA1 = service.Ownership.AcquireOpen(fileA, DocumentOwner.Editor, "csharp", version: 1, text: "class A {}");
        var openB1 = service.Ownership.AcquireOpen(fileB, DocumentOwner.Editor, "csharp", version: 1, text: "class B {}");
        Assert.True(openA1.Accepted);
        Assert.True(openA1.ShouldSendDidOpen);
        Assert.True(openB1.Accepted);
        Assert.True(openB1.ShouldSendDidOpen);

        // Counter-example while active: duplicate open is still rejected before eviction.
        var dupA = service.Ownership.AcquireOpen(fileA, DocumentOwner.Editor, "csharp", version: 1, text: "class A {}");
        Assert.False(dupA.Accepted);

        // EvictWorkspaceAsync(wsA) clears wsA ownership while preserving wsB ownership.
        await service.EvictWorkspaceAsync(wsA);
        Assert.False(service.Ownership.TryGetSnapshot(fileA, out _));
        Assert.True(service.Ownership.TryGetSnapshot(fileB, out _));

        var reopenA = service.Ownership.AcquireOpen(fileA, DocumentOwner.Editor, "csharp", version: 1, text: "class A {}");
        Assert.True(reopenA.Accepted);
        Assert.True(reopenA.ShouldSendDidOpen);

        // SwitchWorkspaceAsync(wsB) clears wsA ownership while keeping wsB ownership intact.
        await service.SwitchWorkspaceAsync(wsB);
        Assert.False(service.Ownership.TryGetSnapshot(fileA, out _));
        Assert.True(service.Ownership.TryGetSnapshot(fileB, out _));

        var reopenAAfterSwitch = service.Ownership.AcquireOpen(fileA, DocumentOwner.Editor, "csharp", version: 1, text: "class A {}");
        Assert.True(reopenAAfterSwitch.Accepted);
        Assert.True(reopenAAfterSwitch.ShouldSendDidOpen);

        // SwitchWorkspaceAsync(null) clears all remaining ownership entries.
        await service.SwitchWorkspaceAsync(null);
        Assert.Empty(service.Ownership.GetOpenDocuments());
    }

    [Fact]
    public async Task Round2_P2_4_StartServerAsync_RejectsAndDisposesWhenTrustRevokedDuringInitializeAsync()
    {
        var workspace = Path.Combine(_tempDir, "ws-toctou");
        Directory.CreateDirectory(workspace);

        var trust = new TestWorkspaceTrustChecker();
        trust.Trust(workspace);

        var pausingSupervisor = new PausingInitializePipeSupervisor();
        await using var service = new LspService(
            pausingSupervisor,
            trust,
            new TestPathSafetyChecker(),
            new TestEnvScrubber(_tempDir),
            CreateMockRegistry("csharp-ls"),
            new LspServiceOptions { LocalAppDataOverride = _tempDir });

        var startTask = service.StartServerAsync(workspace, "csharp");
        Assert.True(await pausingSupervisor.WaitForInitializeReceivedAsync(TimeSpan.FromSeconds(5)));

        // Revoke trust mid-flight while InitializeAsync is blocked.
        trust.Untrust(workspace);
        pausingSupervisor.ReleaseInitializeResponse();

        var ex = await Assert.ThrowsAsync<LspWorkspaceUntrustedException>(() => startTask);
        Assert.Equal(PathKey.Normalize(workspace), ex.CanonicalWorkspaceRoot);
        Assert.Equal(0, service.ActiveServerCount);
        Assert.NotNull(pausingSupervisor.LastHandle);
        Assert.True(pausingSupervisor.LastHandle!.HasExited);
    }

    [Fact]
    public async Task Round3_P1_1a_OwnershipLatestTextAndPerSessionOpenedDocumentTracking_MaintainSyncAcrossRestart()
    {
        var file = Path.Combine(_tempDir, "SyncTest.cs");
        var uri = LspUri.FromPath(file);
        var coord = new LspDocumentOwnershipCoordinator();

        // 1. Disk open -> Disk -> Editor promotion -> RecordChange updates LatestText
        var diskOpen = coord.AcquireOpen(file, DocumentOwner.Disk, "csharp", version: 1, text: "disk-v1");
        Assert.True(diskOpen.Accepted);
        Assert.True(coord.TryGetSnapshot(file, out var diskSnap));
        Assert.Equal("disk-v1", diskSnap.LatestText);

        var editorPromote = coord.AcquireOpen(file, DocumentOwner.Editor, "csharp", version: 2, text: "editor-v2");
        Assert.True(editorPromote.Accepted);
        Assert.True(coord.TryGetSnapshot(file, out var promoteSnap));
        Assert.Equal("editor-v2", promoteSnap.LatestText);

        // Disk RecordChange while Editor owns buffer MUST NOT overwrite LatestText
        var blockedDiskChange = coord.RecordChange(file, DocumentOwner.Disk, version: 3, text: "stale-disk-overwrite");
        Assert.True(blockedDiskChange.Accepted);
        Assert.False(blockedDiskChange.ShouldSendDidChange);
        Assert.True(coord.TryGetSnapshot(file, out var afterDiskSnap));
        Assert.Equal("editor-v2", afterDiskSnap.LatestText);

        var editorChange = coord.RecordChange(file, DocumentOwner.Editor, version: 3, text: "editor-v3");
        Assert.True(editorChange.Accepted);
        Assert.True(coord.TryGetSnapshot(file, out var v3Snap));
        Assert.Equal("editor-v3", v3Snap.LatestText);

        // 2. Per-session opened URI tracking & clearing on shutdown/restart
        var ws = Path.Combine(_tempDir, "ws-session-track");
        Directory.CreateDirectory(ws);
        var trust = new TestWorkspaceTrustChecker();
        trust.Trust(ws);

        await using var service = new LspService(
            new TestOsPipeProcessSupervisor(),
            trust,
            new TestPathSafetyChecker(),
            new TestEnvScrubber(_tempDir),
            CreateMockRegistry("csharp-ls"),
            new LspServiceOptions { LocalAppDataOverride = _tempDir });

        var session = await service.StartServerAsync(ws, "csharp");
        Assert.False(session.HasOpenedDocument(uri));
        session.MarkDocumentOpened(uri);
        Assert.True(session.HasOpenedDocument(uri));
        session.MarkDocumentClosed(uri);
        Assert.False(session.HasOpenedDocument(uri));

        session.MarkDocumentOpened(uri);
        await session.ShutdownAsync();
        Assert.False(session.HasOpenedDocument(uri));
    }

    [Fact]
    public async Task P1_5_ConcurrentStartServer_SingleFlightsProcess_AndFirstCallerCancelDoesNotAbortOthers()
    {
        var workspace = Path.Combine(_tempDir, "ws-p1-5-sf");
        Directory.CreateDirectory(workspace);

        var trust = new TestWorkspaceTrustChecker();
        trust.Trust(workspace);

        var supervisor = new PausingInitializePipeSupervisor();
        await using var service = new LspService(
            supervisor,
            trust,
            new TestPathSafetyChecker(),
            new TestEnvScrubber(_tempDir),
            CreateMockRegistry("typescript"),
            new LspServiceOptions { LocalAppDataOverride = _tempDir });

        using var cts1 = new CancellationTokenSource();
        var t1 = service.StartServerAsync(workspace, "typescript", ct: cts1.Token);
        var t2 = service.StartServerAsync(workspace, "typescript");
        var t3 = service.StartServerAsync(workspace, "typescript");
        var t4 = service.StartServerAsync(workspace, "typescript");
        var t5 = service.StartServerAsync(workspace, "typescript");

        Assert.True(await supervisor.WaitForInitializeReceivedAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, supervisor.StartCount);

        // Cancelling the first caller must fail only t1 without aborting shared startup for t2..t5.
        cts1.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => t1);

        supervisor.ReleaseInitializeResponse();
        var sessions = await Task.WhenAll(t2, t3, t4, t5);

        Assert.Equal(1, supervisor.StartCount);
        Assert.Equal(1, service.ActiveServerCount);
        Assert.Equal(LspSessionState.Ready, sessions[0].State);
        for (var i = 1; i < sessions.Length; i++)
        {
            Assert.Same(sessions[0], sessions[i]);
        }
    }

    [Fact]
    public async Task P1_5_SwitchWorkspaceDuringSlowInitialize_PreventsGhostResurrection()
    {
        var ws1 = Path.Combine(_tempDir, "ws1-ghost");
        var ws2 = Path.Combine(_tempDir, "ws2-active");
        Directory.CreateDirectory(ws1);
        Directory.CreateDirectory(ws2);

        var trust = new TestWorkspaceTrustChecker();
        trust.Trust(ws1);
        trust.Trust(ws2);

        var supervisor = new PausingInitializePipeSupervisor();
        await using var service = new LspService(
            supervisor,
            trust,
            new TestPathSafetyChecker(),
            new TestEnvScrubber(_tempDir),
            CreateMockRegistry("typescript"),
            new LspServiceOptions { LocalAppDataOverride = _tempDir });

        var startWs1Task = service.StartServerAsync(ws1, "typescript");
        Assert.True(await supervisor.WaitForInitializeReceivedAsync(TimeSpan.FromSeconds(5)));
        var ws1Handle = supervisor.LastHandle;
        Assert.NotNull(ws1Handle);

        await service.SwitchWorkspaceAsync(ws2);
        supervisor.ReleaseInitializeResponse();

        await Assert.ThrowsAsync<OperationCanceledException>(() => startWs1Task);
        Assert.Equal(0, service.ActiveServerCount);
        Assert.False(service.TryGetActiveSession(ws1, "typescript", out _));
        Assert.True(ws1Handle!.HasExited);

        // Positive follow-up: starting ws2 after switch succeeds cleanly.
        var ws2Session = await service.StartServerAsync(ws2, "typescript");
        Assert.Equal(LspSessionState.Ready, ws2Session.State);
        Assert.Equal(1, service.ActiveServerCount);
        Assert.True(service.TryGetActiveSession(ws2, "typescript", out var activeWs2));
        Assert.Same(ws2Session, activeWs2);
    }

    [Fact]
    public async Task P1_5_And_P2_4_EnsureDocumentOpened_DeduplicatesConcurrentCalls_AndWorkspaceConfigurationDoesNotLeak()
    {
        var workspace = Path.Combine(_tempDir, "ws-p1-5-didopen");
        Directory.CreateDirectory(workspace);
        var file1 = Path.Combine(workspace, "One.ts");
        var file2 = Path.Combine(workspace, "Two.ts");
        var uri1 = LspUri.FromPath(file1);
        var uri2 = LspUri.FromPath(file2);

        var trust = new TestWorkspaceTrustChecker();
        trust.Trust(workspace);

        var supervisor = new NotificationCountingPipeSupervisor();
        await using var service = new LspService(
            supervisor,
            trust,
            new TestPathSafetyChecker(),
            new TestEnvScrubber(_tempDir),
            CreateMockRegistry("typescript"),
            new LspServiceOptions { LocalAppDataOverride = _tempDir });

        var session = await service.StartServerAsync(workspace, "typescript");

        // Concurrent EnsureDocumentOpenedAsync on same (session, uri1) must send textDocument/didOpen at most once.
        var openTasks = Enumerable.Range(0, 8)
            .Select(_ => session.EnsureDocumentOpenedAsync(uri1, "typescript", 1, "export const x = 1;"))
            .ToArray();
        var openResults = await Task.WhenAll(openTasks);

        Assert.Equal(1, openResults.Count(r => r));
        Assert.Equal(7, openResults.Count(r => !r));
        Assert.True(session.HasOpenedDocument(uri1));
        Assert.True(await supervisor.WaitForDidOpenAsync(uri1, TimeSpan.FromSeconds(5)));
        Assert.Equal(1, supervisor.GetDidOpenCount(uri1));

        // Negative counter-example: cancelled EnsureDocumentOpenedAsync must NOT mark uri2 opened; retry succeeds once.
        using var cancelledCts = new CancellationTokenSource();
        cancelledCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            session.EnsureDocumentOpenedAsync(uri2, "typescript", 1, "export const y = 2;", cancelledCts.Token));
        Assert.False(session.HasOpenedDocument(uri2));
        Assert.Equal(0, supervisor.GetDidOpenCount(uri2));

        Assert.True(await session.EnsureDocumentOpenedAsync(uri2, "typescript", 1, "export const y = 2;"));
        Assert.True(session.HasOpenedDocument(uri2));
        Assert.True(await supervisor.WaitForDidOpenAsync(uri2, TimeSpan.FromSeconds(5)));
        Assert.Equal(1, supervisor.GetDidOpenCount(uri2));

        // [P2-4] workspace/configuration reverse request returns expected null array without leaking JsonDocument.
        var configResponse = await session.SendRequestAsync(
            "test/triggerWorkspaceConfiguration",
            new WorkspaceSymbolParams { Query = string.Empty },
            LspJsonSerializerContext.Default.WorkspaceSymbolParams,
            LspJsonSerializerContext.Default.JsonElement);
        Assert.Equal(JsonValueKind.Array, configResponse.ValueKind);
        Assert.Equal(2, configResponse.GetArrayLength());
        Assert.Equal(JsonValueKind.Null, configResponse[0].ValueKind);
        Assert.Equal(JsonValueKind.Null, configResponse[1].ValueKind);
        Assert.Equal(1, supervisor.GetDidOpenCount(uri1));
        Assert.Equal(1, supervisor.GetDidOpenCount(uri2));
        Assert.Equal(2, session.TrackedDocumentOpenLockCountForTest);

        await session.ShutdownAsync();
        Assert.Equal(0, session.TrackedDocumentOpenLockCountForTest);
    }

    [Fact]
    public async Task LspClientSession_ShutdownAndDispose_ClearDocumentOpenLocksWithoutLeak()
    {
        var workspace = Path.Combine(_tempDir, "ws-lock-cleanup");
        Directory.CreateDirectory(workspace);
        var file1 = Path.Combine(workspace, "A.ts");
        var file2 = Path.Combine(workspace, "B.ts");
        var uri1 = LspUri.FromPath(file1);
        var uri2 = LspUri.FromPath(file2);

        var trust = new TestWorkspaceTrustChecker();
        trust.Trust(workspace);

        var supervisor = new NotificationCountingPipeSupervisor();
        await using var service = new LspService(
            supervisor,
            trust,
            new TestPathSafetyChecker(),
            new TestEnvScrubber(_tempDir),
            CreateMockRegistry("typescript"),
            new LspServiceOptions { LocalAppDataOverride = _tempDir });

        var session1 = await service.StartServerAsync(workspace, "typescript");
        Assert.Equal(0, session1.TrackedDocumentOpenLockCountForTest);
        Assert.True(await session1.EnsureDocumentOpenedAsync(uri1, "typescript", 1, "const a = 1;"));
        Assert.True(await session1.EnsureDocumentOpenedAsync(uri2, "typescript", 1, "const b = 2;"));
        Assert.Equal(2, session1.TrackedDocumentOpenLockCountForTest);

        await session1.ShutdownAsync();
        Assert.Equal(0, session1.TrackedDocumentOpenLockCountForTest);

        // Restart into a fresh session and verify DisposeAsync also clears tracked locks.
        var session2 = await service.StartServerAsync(workspace, "typescript");
        Assert.NotSame(session1, session2);
        Assert.True(await session2.EnsureDocumentOpenedAsync(uri1, "typescript", 1, "const a = 1;"));
        Assert.Equal(1, session2.TrackedDocumentOpenLockCountForTest);

        await session2.DisposeAsync();
        Assert.Equal(0, session2.TrackedDocumentOpenLockCountForTest);
    }

    private sealed class PausingInitializePipeSupervisor : IProcessSupervisor
    {
        private readonly TaskCompletionSource<bool> _initReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseInit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _startCount;

        public SupervisedProcessHandle? LastHandle { get; private set; }
        public int StartCount => Volatile.Read(ref _startCount);

        public Task<bool> WaitForInitializeReceivedAsync(TimeSpan timeout)
            => _initReceived.Task.WaitAsync(timeout);

        public void ReleaseInitializeResponse()
            => _releaseInit.TrySetResult(true);

        public SupervisedProcessHandle Start(ProcessLaunchSpec spec)
        {
            Interlocked.Increment(ref _startCount);
            var c2sWrite = new AnonymousPipeServerStream(PipeDirection.Out);
            var c2sRead = new AnonymousPipeClientStream(PipeDirection.In, c2sWrite.ClientSafePipeHandle);
            var s2cWrite = new AnonymousPipeServerStream(PipeDirection.Out);
            var s2cRead = new AnonymousPipeClientStream(PipeDirection.In, s2cWrite.ClientSafePipeHandle);
            var errWrite = new AnonymousPipeServerStream(PipeDirection.Out);
            var errRead = new AnonymousPipeClientStream(PipeDirection.In, errWrite.ClientSafePipeHandle);

            var handle = new PausingPipeHandle(
                spec.FileName,
                spec.Arguments,
                c2sWrite,
                s2cRead,
                errRead,
                c2sRead,
                s2cWrite,
                errWrite,
                _initReceived,
                _releaseInit);
            LastHandle = handle;
            return handle;
        }

        private sealed class PausingPipeHandle : SupervisedProcessHandle
        {
            private readonly AnonymousPipeServerStream _clientStdin;
            private readonly AnonymousPipeClientStream _clientStdout;
            private readonly AnonymousPipeClientStream _clientStderr;
            private readonly AnonymousPipeClientStream _serverIn;
            private readonly AnonymousPipeServerStream _serverOut;
            private readonly AnonymousPipeServerStream _serverErr;
            private readonly TaskCompletionSource<bool> _initReceived;
            private readonly TaskCompletionSource<bool> _releaseInit;
            private readonly CancellationTokenSource _cts = new();
            private readonly Task _loop;
            private int _exited;

            public PausingPipeHandle(
                string fileName,
                IReadOnlyList<string> args,
                AnonymousPipeServerStream clientStdin,
                AnonymousPipeClientStream clientStdout,
                AnonymousPipeClientStream clientStderr,
                AnonymousPipeClientStream serverIn,
                AnonymousPipeServerStream serverOut,
                AnonymousPipeServerStream serverErr,
                TaskCompletionSource<bool> initReceived,
                TaskCompletionSource<bool> releaseInit)
            {
                ResolvedFileName = fileName;
                ResolvedArguments = args;
                _clientStdin = clientStdin;
                _clientStdout = clientStdout;
                _clientStderr = clientStderr;
                _serverIn = serverIn;
                _serverOut = serverOut;
                _serverErr = serverErr;
                _initReceived = initReceived;
                _releaseInit = releaseInit;
                _loop = Task.Run(RunAsync);
            }

            public override int ProcessId => Environment.ProcessId;
            public override bool AssignedToJob => false;
            public override bool HasExited => Volatile.Read(ref _exited) != 0;
            public override string ResolvedFileName { get; }
            public override IReadOnlyList<string> ResolvedArguments { get; }
            public override Stream? StandardInput => _clientStdin;
            public override Stream? StandardOutput => _clientStdout;
            public override Stream? StandardError => _clientStderr;

            public override bool TryGetExitCode(out int exitCode)
            {
                exitCode = 0;
                return HasExited;
            }

            public override Task WaitForExitAsync(CancellationToken ct = default)
                => _loop.WaitAsync(ct);

            public override void KillTree()
            {
                _cts.Cancel();
                Volatile.Write(ref _exited, 1);
                try { _serverOut.Dispose(); } catch { }
                try { _serverErr.Dispose(); } catch { }
                try { _serverIn.Dispose(); } catch { }
            }

            public override void Dispose()
            {
                KillTree();
                try { _clientStdin.Dispose(); } catch { }
                try { _clientStdout.Dispose(); } catch { }
                try { _clientStderr.Dispose(); } catch { }
                _cts.Dispose();
            }

            private async Task RunAsync()
            {
                try
                {
                    while (!_cts.IsCancellationRequested)
                    {
                        var frame = await LspMessageFraming.ReadFrameAsync(_serverIn, _cts.Token).ConfigureAwait(false);
                        if (frame is null)
                        {
                            break;
                        }

                        var msg = JsonSerializer.Deserialize(frame, LspJsonSerializerContext.Default.JsonRpcMessage);
                        if (msg is null || !msg.IsRequest || !msg.Id.HasValue)
                        {
                            continue;
                        }

                        if (msg.Method == "initialize")
                        {
                            _initReceived.TrySetResult(true);
                            await _releaseInit.Task.WaitAsync(_cts.Token).ConfigureAwait(false);
                            var initRes = new InitializeResult
                            {
                                Capabilities = new ServerCapabilities { PositionEncoding = "utf-16" },
                                ServerInfo = new LspServerInfo { Name = "PausingMock", Version = "1.0.0" }
                            };
                            var resp = new JsonRpcResponse
                            {
                                Id = msg.Id.Value,
                                Result = LspJsonSerializerContext.SerializeToElement(initRes, LspJsonSerializerContext.Default.InitializeResult)
                            };
                            var bytes = JsonSerializer.SerializeToUtf8Bytes(resp, LspJsonSerializerContext.Default.JsonRpcResponse);
                            await LspMessageFraming.WriteFrameAsync(_serverOut, bytes, _cts.Token).ConfigureAwait(false);
                        }
                    }
                }
                catch
                {
                }
                finally
                {
                    Volatile.Write(ref _exited, 1);
                    try { _serverOut.Dispose(); } catch { }
                    try { _serverErr.Dispose(); } catch { }
                }
            }
        }
    }

    private sealed class NotificationCountingPipeSupervisor : IProcessSupervisor
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _didOpenCounts = new(StringComparer.Ordinal);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource<bool>> _didOpenWaiters = new(StringComparer.Ordinal);

        public int GetDidOpenCount(string uri)
            => _didOpenCounts.TryGetValue(uri, out var count) ? count : 0;

        public async Task<bool> WaitForDidOpenAsync(string uri, TimeSpan timeout)
        {
            if (GetDidOpenCount(uri) >= 1)
            {
                return true;
            }
            var tcs = _didOpenWaiters.GetOrAdd(uri, _ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
            if (GetDidOpenCount(uri) >= 1)
            {
                return true;
            }
            try
            {
                return await tcs.Task.WaitAsync(timeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        public SupervisedProcessHandle Start(ProcessLaunchSpec spec)
        {
            var c2sWrite = new AnonymousPipeServerStream(PipeDirection.Out);
            var c2sRead = new AnonymousPipeClientStream(PipeDirection.In, c2sWrite.ClientSafePipeHandle);
            var s2cWrite = new AnonymousPipeServerStream(PipeDirection.Out);
            var s2cRead = new AnonymousPipeClientStream(PipeDirection.In, s2cWrite.ClientSafePipeHandle);
            var errWrite = new AnonymousPipeServerStream(PipeDirection.Out);
            var errRead = new AnonymousPipeClientStream(PipeDirection.In, errWrite.ClientSafePipeHandle);

            return new PipeHandle(
                spec.FileName,
                spec.Arguments,
                c2sWrite,
                s2cRead,
                errRead,
                c2sRead,
                s2cWrite,
                errWrite,
                _didOpenCounts,
                _didOpenWaiters);
        }

        private sealed class PipeHandle : SupervisedProcessHandle
        {
            private readonly AnonymousPipeServerStream _clientStdin;
            private readonly AnonymousPipeClientStream _clientStdout;
            private readonly AnonymousPipeClientStream _clientStderr;
            private readonly AnonymousPipeClientStream _serverIn;
            private readonly AnonymousPipeServerStream _serverOut;
            private readonly AnonymousPipeServerStream _serverErr;
            private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _didOpenCounts;
            private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource<bool>> _didOpenWaiters;
            private readonly SemaphoreSlim _writeLock = new(1, 1);
            private readonly CancellationTokenSource _cts = new();
            private readonly Task _loop;
            private readonly System.Collections.Concurrent.ConcurrentDictionary<long, TaskCompletionSource<JsonElement?>> _pendingReverse = new();
            private long _reverseId;
            private int _exited;

            public PipeHandle(
                string fileName,
                IReadOnlyList<string> args,
                AnonymousPipeServerStream clientStdin,
                AnonymousPipeClientStream clientStdout,
                AnonymousPipeClientStream clientStderr,
                AnonymousPipeClientStream serverIn,
                AnonymousPipeServerStream serverOut,
                AnonymousPipeServerStream serverErr,
                System.Collections.Concurrent.ConcurrentDictionary<string, int> didOpenCounts,
                System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource<bool>> didOpenWaiters)
            {
                ResolvedFileName = fileName;
                ResolvedArguments = args;
                _clientStdin = clientStdin;
                _clientStdout = clientStdout;
                _clientStderr = clientStderr;
                _serverIn = serverIn;
                _serverOut = serverOut;
                _serverErr = serverErr;
                _didOpenCounts = didOpenCounts;
                _didOpenWaiters = didOpenWaiters;
                _loop = Task.Run(RunAsync);
            }

            public override int ProcessId => Environment.ProcessId;
            public override bool AssignedToJob => true;
            public override bool HasExited => Volatile.Read(ref _exited) != 0;
            public override string ResolvedFileName { get; }
            public override IReadOnlyList<string> ResolvedArguments { get; }
            public override Stream? StandardInput => _clientStdin;
            public override Stream? StandardOutput => _clientStdout;
            public override Stream? StandardError => _clientStderr;

            public override bool TryGetExitCode(out int exitCode)
            {
                exitCode = 0;
                return HasExited;
            }

            public override Task WaitForExitAsync(CancellationToken ct = default)
                => _loop.WaitAsync(ct);

            public override void KillTree()
            {
                _cts.Cancel();
                Volatile.Write(ref _exited, 1);
                try { _serverOut.Dispose(); } catch { }
                try { _serverErr.Dispose(); } catch { }
                try { _serverIn.Dispose(); } catch { }
            }

            public override void Dispose()
            {
                KillTree();
                try { _clientStdin.Dispose(); } catch { }
                try { _clientStdout.Dispose(); } catch { }
                try { _clientStderr.Dispose(); } catch { }
                _writeLock.Dispose();
                _cts.Dispose();
            }

            private async Task RunAsync()
            {
                try
                {
                    while (!_cts.IsCancellationRequested)
                    {
                        var frame = await LspMessageFraming.ReadFrameAsync(_serverIn, _cts.Token).ConfigureAwait(false);
                        if (frame is null)
                        {
                            break;
                        }

                        var msg = JsonSerializer.Deserialize(frame, LspJsonSerializerContext.Default.JsonRpcMessage);
                        if (msg is null)
                        {
                            continue;
                        }

                        if (msg.IsResponse && msg.Id.HasValue && msg.Id.Value.TryGetInt64(out var revId))
                        {
                            if (_pendingReverse.TryRemove(revId, out var tcs))
                            {
                                tcs.TrySetResult(msg.Result);
                            }
                            continue;
                        }

                        if (msg.IsNotification)
                        {
                            if (msg.Method == "textDocument/didOpen" && msg.Params.HasValue)
                            {
                                var p = msg.Params.Value.Deserialize(LspJsonSerializerContext.Default.DidOpenTextDocumentParams);
                                if (p is not null)
                                {
                                    _didOpenCounts.AddOrUpdate(p.TextDocument.Uri, 1, (_, c) => c + 1);
                                    if (_didOpenWaiters.TryGetValue(p.TextDocument.Uri, out var waiter))
                                    {
                                        waiter.TrySetResult(true);
                                    }
                                }
                            }
                            else if (msg.Method == "exit")
                            {
                                break;
                            }
                            continue;
                        }

                        if (!msg.IsRequest || !msg.Id.HasValue || msg.Method is null)
                        {
                            continue;
                        }

                        var reqId = msg.Id.Value;
                        if (msg.Method == "initialize")
                        {
                            var initRes = new InitializeResult
                            {
                                Capabilities = new ServerCapabilities { PositionEncoding = "utf-16" },
                                ServerInfo = new LspServerInfo { Name = "CountingMock", Version = "1.0.0" }
                            };
                            await SendResponseAsync(reqId, LspJsonSerializerContext.SerializeToElement(initRes, LspJsonSerializerContext.Default.InitializeResult)).ConfigureAwait(false);
                        }
                        else if (msg.Method == "test/triggerWorkspaceConfiguration")
                        {
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    var rId = Interlocked.Increment(ref _reverseId);
                                    var tcs = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
                                    _pendingReverse[rId] = tcs;

                                    using var doc = JsonDocument.Parse("{\"items\":[{\"section\":\"a\"},{\"section\":\"b\"}]}");
                                    var revReq = new JsonRpcRequest
                                    {
                                        Id = new JsonRpcId(rId),
                                        Method = "workspace/configuration",
                                        Params = doc.RootElement.Clone()
                                    };
                                    var reqBytes = JsonSerializer.SerializeToUtf8Bytes(revReq, LspJsonSerializerContext.Default.JsonRpcRequest);
                                    await _writeLock.WaitAsync(_cts.Token).ConfigureAwait(false);
                                    try
                                    {
                                        await LspMessageFraming.WriteFrameAsync(_serverOut, reqBytes, _cts.Token).ConfigureAwait(false);
                                    }
                                    finally
                                    {
                                        _writeLock.Release();
                                    }

                                    var cfgRes = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5), _cts.Token).ConfigureAwait(false);
                                    await SendResponseAsync(reqId, cfgRes).ConfigureAwait(false);
                                }
                                catch
                                {
                                    await SendResponseAsync(reqId, null).ConfigureAwait(false);
                                }
                            });
                        }
                        else
                        {
                            await SendResponseAsync(reqId, null).ConfigureAwait(false);
                        }
                    }
                }
                catch
                {
                }
                finally
                {
                    Volatile.Write(ref _exited, 1);
                    try { _serverOut.Dispose(); } catch { }
                    try { _serverErr.Dispose(); } catch { }
                }
            }

            private async Task SendResponseAsync(JsonRpcId id, JsonElement? result)
            {
                var resp = new JsonRpcResponse { Id = id, Result = result };
                var bytes = JsonSerializer.SerializeToUtf8Bytes(resp, LspJsonSerializerContext.Default.JsonRpcResponse);
                await _writeLock.WaitAsync(_cts.Token).ConfigureAwait(false);
                try
                {
                    await LspMessageFraming.WriteFrameAsync(_serverOut, bytes, _cts.Token).ConfigureAwait(false);
                }
                finally
                {
                    _writeLock.Release();
                }
            }
        }
    }

    private sealed class DeterministicTimerTimeProvider : TimeProvider
    {
        private readonly Lock _lock = new();
        private readonly List<DeterministicTimer> _timers = [];
        private DateTimeOffset _utcNow = new(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);
        private long _nextId;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock)
            {
                return _utcNow;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            ArgumentNullException.ThrowIfNull(callback);
            if (dueTime != Timeout.InfiniteTimeSpan && dueTime < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(dueTime));
            }

            if (period != Timeout.InfiniteTimeSpan && period < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(period));
            }

            var timer = new DeterministicTimer(this, Interlocked.Increment(ref _nextId), callback, state);
            bool fireImmediately;
            lock (_lock)
            {
                _timers.Add(timer);
                fireImmediately = timer.UpdateScheduleLocked(_utcNow.UtcTicks, dueTime, period);
            }

            if (fireImmediately)
            {
                ThreadPool.QueueUserWorkItem(static t => ((DeterministicTimer)t!).InvokeIfActive(), timer);
            }

            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(delta, TimeSpan.Zero);

            long targetTicks;
            lock (_lock)
            {
                _utcNow = _utcNow.Add(delta);
                targetTicks = _utcNow.UtcTicks;
            }

            while (true)
            {
                DeterministicTimer? nextTimer = null;
                long earliestDue = long.MaxValue;

                lock (_lock)
                {
                    foreach (var timer in _timers)
                    {
                        if (!timer.IsDisposed &&
                            timer.DueTicks <= targetTicks &&
                            (timer.DueTicks < earliestDue || (timer.DueTicks == earliestDue && timer.Id < nextTimer!.Id)))
                        {
                            earliestDue = timer.DueTicks;
                            nextTimer = timer;
                        }
                    }

                    if (nextTimer is null)
                    {
                        break;
                    }

                    nextTimer.RescheduleAfterTriggerLocked(earliestDue);
                }

                nextTimer.InvokeIfActive();
            }
        }

        private void RemoveTimer(DeterministicTimer timer)
        {
            lock (_lock)
            {
                _timers.Remove(timer);
            }
        }

        private sealed class DeterministicTimer : ITimer
        {
            private readonly DeterministicTimerTimeProvider _owner;
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private TimeSpan _period = Timeout.InfiniteTimeSpan;
            private long _dueTicks = long.MaxValue;
            private volatile bool _disposed;

            public DeterministicTimer(DeterministicTimerTimeProvider owner, long id, TimerCallback callback, object? state)
            {
                _owner = owner;
                Id = id;
                _callback = callback;
                _state = state;
            }

            public long Id { get; }
            public long DueTicks => _dueTicks;
            public bool IsDisposed => _disposed;

            public bool UpdateScheduleLocked(long nowTicks, TimeSpan dueTime, TimeSpan period)
            {
                if (_disposed)
                {
                    return false;
                }

                _period = period;
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    _dueTicks = long.MaxValue;
                    return false;
                }

                if (dueTime == TimeSpan.Zero)
                {
                    _dueTicks = period == Timeout.InfiniteTimeSpan || period == TimeSpan.Zero
                        ? long.MaxValue
                        : nowTicks + period.Ticks;
                    return true;
                }

                _dueTicks = nowTicks + dueTime.Ticks;
                return false;
            }

            public void RescheduleAfterTriggerLocked(long firedDueTicks)
            {
                if (_disposed)
                {
                    _dueTicks = long.MaxValue;
                    return;
                }

                if (_period == Timeout.InfiniteTimeSpan || _period <= TimeSpan.Zero)
                {
                    _dueTicks = long.MaxValue;
                }
                else
                {
                    _dueTicks = firedDueTicks + _period.Ticks;
                }
            }

            public void InvokeIfActive()
            {
                if (!_disposed)
                {
                    _callback(_state);
                }
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (_disposed)
                {
                    return false;
                }

                bool fireImmediately;
                lock (_owner._lock)
                {
                    if (_disposed)
                    {
                        return false;
                    }

                    fireImmediately = UpdateScheduleLocked(_owner._utcNow.UtcTicks, dueTime, period);
                }

                if (fireImmediately)
                {
                    ThreadPool.QueueUserWorkItem(static t => ((DeterministicTimer)t!).InvokeIfActive(), this);
                }

                return true;
            }

            public void Dispose()
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _dueTicks = long.MaxValue;
                _owner.RemoveTimer(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private LspServerRegistry CreateMockRegistry(params string[] names)
    {
        var serverNames = names.Length == 0 ? ["csharp-ls"] : names;
        var dotnetPath = ResolveDotnetHostPath();
        var mockDll = Path.Combine(AppContext.BaseDirectory, "WorkFunny.Lsp.MockServer.dll");
        var sha = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(dotnetPath)));

        var registry = new LspServerRegistry(Path.Combine(_tempDir, "localappdata"));
        foreach (var name in serverNames)
        {
            registry.Register(new LspServerDescriptor
            {
                Name = name,
                Version = "1.0.0",
                LanguageIds = name == "csharp-ls" ? ["csharp"] : [name],
                ExecutableRelativePath = "mock.exe",
                ExplicitExecutablePath = dotnetPath,
                ExpectedSha256 = sha,
                Arguments = [mockDll, "--mode", "happy"]
            });
        }

        return registry;
    }

    private static string ResolveDotnetHostPath()
    {
        var envHost = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(envHost) &&
            Path.GetFileNameWithoutExtension(envHost).Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(envHost))
        {
            return envHost;
        }

        var candidate = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe")
            : "/usr/bin/dotnet";

        if (File.Exists(candidate))
        {
            return candidate;
        }

        throw new FileNotFoundException("Could not locate dotnet host executable for test LspServerRegistry descriptor.");
    }

    private static void CreateJunction(string linkPath, string targetPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add("mklink");
        psi.ArgumentList.Add("/J");
        psi.ArgumentList.Add(linkPath);
        psi.ArgumentList.Add(targetPath);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start cmd.exe for mklink /J.");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(10_000);
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"mklink /J failed ({proc.ExitCode}): {stdout} {stderr}");
        }
    }

    private static void RemoveReparsePointsRecursively(string root)
    {
        if (!Directory.Exists(root))
        {
            return;
        }

        foreach (var dir in Directory.GetDirectories(root, "*", SearchOption.AllDirectories))
        {
            try
            {
                var info = new DirectoryInfo(dir);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    info.Delete(false);
                }
            }
            catch
            {
            }
        }
    }
}
