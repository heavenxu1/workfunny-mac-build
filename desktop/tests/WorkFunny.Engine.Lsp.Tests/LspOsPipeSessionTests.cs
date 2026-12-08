using System.Text.Json;
using WorkFunny.Engine.Lsp.Protocol;
using WorkFunny.Platform.Abstractions;

namespace WorkFunny.Engine.Lsp.Tests;

public sealed class LspOsPipeSessionTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        $"wf_lsp_ospipe_{Guid.NewGuid():N}");

    public LspOsPipeSessionTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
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
    public async Task HappyPath_InitializeUtf16_Hover_Definition_PullDiagnosticsFreshness_AndGracefulShutdown()
    {
        var supervisor = new TestOsPipeProcessSupervisor();
        var workspace = Path.Combine(_tempDir, "ws-happy");
        Directory.CreateDirectory(workspace);
        var filePath = Path.Combine(workspace, "Program.cs");
        File.WriteAllText(filePath, "class Program { static void Main() {} }");

        await using var session = new LspClientSession(
            supervisor,
            new LspClientSessionOptions
            {
                ServerName = "mock-happy",
                LaunchSpec = TestOsPipeProcessSupervisor.CreateMockServerLaunchSpec("happy", workspace),
                WorkspaceRoot = workspace
            });

        var init = await session.InitializeAsync();
        Assert.Equal(LspSessionState.Ready, session.State);
        Assert.Equal("utf-16", session.NegotiatedPositionEncoding);
        Assert.Equal("WorkFunny.Lsp.MockServer", init.ServerInfo?.Name);
        Assert.True(init.Capabilities.SupportsHover);
        Assert.True(init.Capabilities.SupportsPullDiagnostics);

        var fileUri = LspUri.FromPath(filePath);
        var hover = await session.SendRequestAsync(
            "textDocument/hover",
            new TextDocumentPositionParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = fileUri },
                Position = new Position(0, 2)
            },
            LspJsonSerializerContext.Default.TextDocumentPositionParams,
            LspJsonSerializerContext.Default.Hover);
        Assert.Contains("mock-hover:happy", hover.GetDisplayText(), StringComparison.Ordinal);

        var defs = await session.SendRequestAsync(
            "textDocument/definition",
            new TextDocumentPositionParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = fileUri },
                Position = new Position(0, 6)
            },
            LspJsonSerializerContext.Default.TextDocumentPositionParams,
            LspJsonSerializerContext.Default.LocationArray);
        Assert.Single(defs);
        Assert.Equal(fileUri, defs[0].Uri);

        // Pull diagnostics freshness via LspService
        var trust = new TestWorkspaceTrustChecker();
        trust.Trust(workspace);
        await using var service = new LspService(
            supervisor,
            trust,
            new TestPathSafetyChecker(),
            new TestEnvScrubber(_tempDir),
            new LspServerRegistry(_tempDir));

        service.Ownership.AcquireOpen(filePath, DocumentOwner.Editor, "csharp", version: 1, text: "v1");

        var freshDiag = await service.QueryPullDiagnosticsAsync(session, filePath, expectedDocVersion: 1);
        Assert.Equal(DiagnosticFreshness.Fresh, freshDiag.Freshness);
        Assert.True(freshDiag.BufferDirty);
        Assert.Equal(1, freshDiag.Summary.ErrorCount);

        // Bump version while slow pull diagnostics is in-flight -> stale result MUST be discarded!
        var slowPullTask = service.QueryPullDiagnosticsAsync(
            session,
            filePath,
            expectedDocVersion: 1,
            previousResultId: "slow-pull");

        await Task.Delay(40);
        Assert.True(service.Ownership.RecordChange(filePath, DocumentOwner.Editor, version: 2).Accepted);

        var staleDiag = await slowPullTask;
        Assert.Equal(DiagnosticFreshness.Stale, staleDiag.Freshness);
        Assert.Empty(staleDiag.Diagnostics);

        await session.ShutdownAsync();
        Assert.Equal(LspSessionState.Closed, session.State);

        var handle = Assert.Single(supervisor.StartedHandles);
        await handle.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(handle.TryGetExitCode(out var exitCode));
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task Deadlock1_StderrBlastAbove128KB_IsDrainedContinuouslyWithoutBlocking()
    {
        var supervisor = new TestOsPipeProcessSupervisor();
        var workspace = Path.Combine(_tempDir, "ws-stderr");
        Directory.CreateDirectory(workspace);

        await using var session = new LspClientSession(
            supervisor,
            new LspClientSessionOptions
            {
                ServerName = "mock-stderr",
                LaunchSpec = TestOsPipeProcessSupervisor.CreateMockServerLaunchSpec("stderr-blast", workspace),
                WorkspaceRoot = workspace,
                MaxStderrRingBytes = 32 * 1024
            });

        await session.InitializeAsync();

        var hover = await session.SendRequestAsync(
            "textDocument/hover",
            new TextDocumentPositionParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = LspUri.FromPath(Path.Combine(workspace, "a.cs")) },
                Position = new Position(0, 0)
            },
            LspJsonSerializerContext.Default.TextDocumentPositionParams,
            LspJsonSerializerContext.Default.Hover);

        Assert.Contains("mock-hover:stderr-blast", hover.GetDisplayText(), StringComparison.Ordinal);
        // 192KB startup + 64KB initialize + 64KB hover = 320KB drained into 32KB bounded ring buffer
        Assert.True(session.TotalStderrBytesDrained >= 192 * 1024, $"Expected >= 192KB drained, got {session.TotalStderrBytesDrained}");
        var snapshot = session.GetStderrSnapshot();
        Assert.NotEmpty(snapshot);
        Assert.True(snapshot.Length <= 32 * 1024);

        await session.ShutdownAsync();
    }

    [Fact]
    public async Task Deadlock2_ReverseRequestWorkspaceConfigurationMidRequest_SucceedsOutsideReaderLoop()
    {
        var supervisor = new TestOsPipeProcessSupervisor();
        var workspace = Path.Combine(_tempDir, "ws-reverse");
        Directory.CreateDirectory(workspace);

        var reverseRequestObserved = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var session = new LspClientSession(
            supervisor,
            new LspClientSessionOptions
            {
                ServerName = "mock-reverse",
                LaunchSpec = TestOsPipeProcessSupervisor.CreateMockServerLaunchSpec("reverse-request", workspace),
                WorkspaceRoot = workspace,
                ReverseRequestHandler = (req, _) =>
                {
                    reverseRequestObserved.TrySetResult(req.Method);
                    var payload = JsonDocument.Parse("""[{"customSetting":42}]""").RootElement.Clone();
                    return ValueTask.FromResult<JsonElement?>(payload);
                }
            });

        await session.InitializeAsync();

        var hover = await session.SendRequestAsync(
            "textDocument/hover",
            new TextDocumentPositionParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = LspUri.FromPath(Path.Combine(workspace, "a.cs")) },
                Position = new Position(0, 0)
            },
            LspJsonSerializerContext.Default.TextDocumentPositionParams,
            LspJsonSerializerContext.Default.Hover).WaitAsync(TimeSpan.FromSeconds(10));

        var observedMethod = await reverseRequestObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("workspace/configuration", observedMethod);
        Assert.Contains("reverse=[{\"customSetting\":42}]", hover.GetDisplayText(), StringComparison.Ordinal);

        await session.ShutdownAsync();
    }

    [Fact]
    public async Task Deadlock3_ServerHangsReadingStdin_ShortWriteTimeoutKillsProcessAndFailsPendingRequests()
    {
        var supervisor = new TestOsPipeProcessSupervisor();
        var workspace = Path.Combine(_tempDir, "ws-stdinhang");
        Directory.CreateDirectory(workspace);

        await using var session = new LspClientSession(
            supervisor,
            new LspClientSessionOptions
            {
                ServerName = "mock-stdin-hang",
                LaunchSpec = TestOsPipeProcessSupervisor.CreateMockServerLaunchSpec("stdin-hang", workspace),
                WorkspaceRoot = workspace,
                WriterChannelCapacity = 2,
                WriteTimeout = TimeSpan.FromMilliseconds(350),
                ShutdownTimeout = TimeSpan.FromMilliseconds(500)
            });

        await session.InitializeAsync();
        var handle = Assert.Single(supervisor.StartedHandles);
        Assert.False(handle.HasExited);

        var docUri = LspUri.FromPath(Path.Combine(workspace, "big.cs"));
        var bigText = new string('x', 48 * 1024);

        // Fire a foreground request that will remain pending while we saturate the bounded writer + OS pipe.
        var pendingHover = session.SendRequestAsync(
            "textDocument/hover",
            new TextDocumentPositionParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = docUri },
                Position = new Position(0, 0)
            },
            LspJsonSerializerContext.Default.TextDocumentPositionParams,
            LspJsonSerializerContext.Default.Hover);

        // Saturate OS pipe buffer (typically 4-64KB) and bounded Writer channel (capacity 2).
        Exception? writeFailure = null;
        try
        {
            for (var i = 1; i <= 12; i++)
            {
                await session.SendNotificationAsync(
                    "textDocument/didChange",
                    new DidChangeTextDocumentParams
                    {
                        TextDocument = new VersionedTextDocumentIdentifier { Uri = docUri, Version = i },
                        ContentChanges = [new TextDocumentContentChangeEvent { Text = bigText }]
                    },
                    LspJsonSerializerContext.Default.DidChangeTextDocumentParams);
            }
        }
        catch (Exception ex)
        {
            writeFailure = ex;
        }

        // Either SendNotificationAsync hit LspWriteTimeoutException / IOException after fault, or pendingHover fails cleanly.
        var pendingEx = await Assert.ThrowsAnyAsync<Exception>(() => pendingHover.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(
            writeFailure is LspWriteTimeoutException or IOException ||
            pendingEx is LspWriteTimeoutException or IOException,
            $"Unexpected exceptions: writeFailure={writeFailure?.GetType().Name}, pendingEx={pendingEx.GetType().Name}");

        // Child process MUST have been killed by write-timeout kill hook.
        await handle.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(handle.HasExited);
        Assert.Equal(LspSessionState.Faulted, session.State);
    }

    [Fact]
    public async Task CancellationAndCircuitBreaker_ExcludesCancelledAndContentModified_RetriesServerCancelled_TripsAfterThreeCrashes()
    {
        var supervisor = new TestOsPipeProcessSupervisor();
        var workspace = Path.Combine(_tempDir, "ws-breaker");
        Directory.CreateDirectory(workspace);
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
        var fileUri = LspUri.FromPath(Path.Combine(workspace, "a.cs"));

        await using var session = new LspClientSession(
            supervisor,
            new LspClientSessionOptions
            {
                ServerName = "mock-cancel-retry",
                LaunchSpec = TestOsPipeProcessSupervisor.CreateMockServerLaunchSpec("cancel-and-retry", workspace),
                WorkspaceRoot = workspace,
                MaxConsecutiveFaults = 3,
                CircuitCooldown = TimeSpan.FromSeconds(30),
                ServerCancelledRetryCount = 2,
                ServerCancelledRetryDelay = TimeSpan.FromMilliseconds(10),
                TimeProvider = time
            });

        await session.InitializeAsync();

        // 1. Caller cancellation sends $/cancelRequest and does NOT trip or increment ConsecutiveFaults.
        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(60)))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                session.SendRequestAsync(
                    "textDocument/definition",
                    new TextDocumentPositionParams
                    {
                        TextDocument = new TextDocumentIdentifier { Uri = fileUri },
                        Position = new Position(0, 0)
                    },
                    LspJsonSerializerContext.Default.TextDocumentPositionParams,
                    LspJsonSerializerContext.Default.LocationArray,
                    cts.Token));
        }

        Assert.Equal(0, session.ConsecutiveFaults);
        Assert.Equal(LspSessionState.Ready, session.State);

        var hoverAfterCancel = await session.SendRequestAsync(
            "textDocument/hover",
            new TextDocumentPositionParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = fileUri },
                Position = new Position(0, 0)
            },
            LspJsonSerializerContext.Default.TextDocumentPositionParams,
            LspJsonSerializerContext.Default.Hover);
        Assert.Contains("canceled=", hoverAfterCancel.GetDisplayText(), StringComparison.Ordinal);

        // 2. -32800 (RequestCancelled) and -32802 (ContentModified) MUST NOT count toward breaker!
        var ex32800 = await Assert.ThrowsAsync<LspJsonRpcException>(() =>
            session.SendRequestAsync(
                "workspace/symbol",
                new WorkspaceSymbolParams { Query = "cancel" },
                LspJsonSerializerContext.Default.WorkspaceSymbolParams,
                LspJsonSerializerContext.Default.SymbolInformationArray));
        Assert.Equal(LspErrorCodes.RequestCancelled, ex32800.Code);
        Assert.Equal(0, session.ConsecutiveFaults);

        var ex32802 = await Assert.ThrowsAsync<LspJsonRpcException>(() =>
            session.SendRequestAsync(
                "textDocument/completion",
                new CompletionParams
                {
                    TextDocument = new TextDocumentIdentifier { Uri = fileUri },
                    Position = new Position(0, 0)
                },
                LspJsonSerializerContext.Default.CompletionParams,
                LspJsonSerializerContext.Default.CompletionList));
        Assert.Equal(LspErrorCodes.ContentModified, ex32802.Code);
        Assert.Equal(0, session.ConsecutiveFaults);

        // 3. -32801 (ServerCancelled) automatically retries and succeeds on 2nd attempt!
        var diagReport = await session.SendRequestAsync(
            "textDocument/diagnostic",
            new DocumentDiagnosticParams { TextDocument = new TextDocumentIdentifier { Uri = fileUri } },
            LspJsonSerializerContext.Default.DocumentDiagnosticParams,
            LspJsonSerializerContext.Default.DocumentDiagnosticReport);
        Assert.Equal("full", diagReport.Kind);
        Assert.Equal(0, session.ConsecutiveFaults);

        // 4. Three consecutive real server crashes trip circuit breaker!
        for (var crashAttempt = 1; crashAttempt <= 3; crashAttempt++)
        {
            if (crashAttempt > 1)
            {
                await session.InitializeAsync();
            }

            await Assert.ThrowsAnyAsync<Exception>(() =>
                session.SendRequestAsync(
                    "workspace/symbol",
                    new WorkspaceSymbolParams { Query = "crash" },
                    LspJsonSerializerContext.Default.WorkspaceSymbolParams,
                    LspJsonSerializerContext.Default.SymbolInformationArray));

            Assert.Equal(crashAttempt, session.ConsecutiveFaults);
        }

        Assert.Equal(LspSessionState.CircuitOpen, session.State);

        // While cooldown active, InitializeAsync must immediately throw LspCircuitOpenException without spawning!
        var countBeforeBlocked = supervisor.StartCount;
        await Assert.ThrowsAsync<LspCircuitOpenException>(() => session.InitializeAsync());
        Assert.Equal(countBeforeBlocked, supervisor.StartCount);

        // Advance past cooldown -> half-open recovery succeeds!
        time.Advance(TimeSpan.FromSeconds(31));
        await session.InitializeAsync();
        Assert.Equal(LspSessionState.Ready, session.State);
        Assert.Equal(0, session.ConsecutiveFaults);

        await session.ShutdownAsync();
    }
}
