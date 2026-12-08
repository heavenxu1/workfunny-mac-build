using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Text;
using System.Text.Json;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Diagnostics;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Hooks;
using WorkFunny.Engine.Lsp;
using WorkFunny.Engine.Lsp.Protocol;
using WorkFunny.Engine.Rpc;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Tools;
using WorkFunny.Platform.Abstractions;
using LspRange = WorkFunny.Engine.Lsp.Protocol.Range;

namespace WorkFunny.Engine.Tests;

public sealed class T704HubIntegrationTests
{
    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private sealed class RecordingConfirmService(bool allow) : IRpcElevationConfirmService
    {
        public int Calls { get; private set; }
        public RpcElevationRequest? LastRequest { get; private set; }

        public Task<bool> ConfirmAsync(RpcElevationRequest request, CancellationToken ct = default)
        {
            Calls++;
            LastRequest = request;
            return Task.FromResult(allow);
        }
    }

    [Fact]
    public async Task WorkspaceTrust_RpcRequiresNativeConfirmation_AndUnlocksHooksAndLspTrustOnlyAfterConfirm()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"wf_t704_trust_{Guid.NewGuid():N}");
        var workspaceDir = Path.Combine(tempRoot, "ws");
        var wfHooksDir = Path.Combine(workspaceDir, ".workfunny");
        Directory.CreateDirectory(wfHooksDir);
        File.WriteAllText(Path.Combine(workspaceDir, "Program.cs"), "public class Program {}", Encoding.UTF8);

        var hooksJson = """
            {
              "hooks": {
                "PreToolUse": [
                  {
                    "matcher": "*",
                    "hooks": [
                      { "type": "command", "command": "echo workspace-hook" }
                    ]
                  }
                ]
              }
            }
            """;
        var hooksPath = Path.Combine(wfHooksDir, "hooks.json");
        File.WriteAllText(hooksPath, hooksJson, Encoding.UTF8);

        try
        {
            var store = new DpapiTokenStore(tempRoot);
            using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
            var cloud = new CloudApiClient(http, store);
            var db = new AppDatabase(Path.Combine(tempRoot, "trust.db"));
            using var chat = new SseChatService(cloud, db, mcp: new McpManager(Path.Combine(tempRoot, "mcp.json")), appDataRoot: tempRoot);

            chat.OpenWorkspace(workspaceDir);

            // Negative counter-example 1: untrusted workspace blocks workspace command hooks & refuses LSP trust
            var untrustedHooks = await chat.LoadWorkspaceHooksAsync(workspaceDir);
            Assert.True(untrustedHooks.HasUntrustedWorkspaceHooks);
            Assert.DoesNotContain(untrustedHooks.TrustedHooks, h => h.Source == "workspace");
            var lspStatusUntrusted = chat.LspTools.GetStatus(workspaceDir);
            Assert.False(lspStatusUntrusted.WorkspaceTrusted);
            await Assert.ThrowsAsync<LspWorkspaceUntrustedException>(() =>
                chat.Lsp.StartServerAsync(workspaceDir, "csharp"));

            // Negative counter-example 2: workspace.trust declined natively must fail closed & leave workspace untrusted
            var denyConfirm = new RecordingConfirmService(allow: false);
            var denyDispatcher = new RpcDispatcher(store, cloud, chat, http, new LocalDiagnosticLogger(Path.Combine(tempRoot, "logs")), denyConfirm, requireExplicitExecutionContext: true);
            var declinedResp = await denyDispatcher.DispatchAsync(
                new RpcRequest("req", "wt-deny", "workspace.trust", JsonSerializer.SerializeToElement(new WorkspaceTrustRequest(workspaceDir, true, "test"), RpcJsonOptions.Default)),
                RpcExecutionContext.Main("main-1"));
            Assert.False(declinedResp.Ok);
            Assert.Equal("ELEVATION_DECLINED", declinedResp.Error?.Code);
            Assert.Equal(1, denyConfirm.Calls);
            Assert.False(chat.WorkspaceTrust.IsTrusted(workspaceDir));

            // Negative counter-example 3: QuickAsk cannot call workspace.trust even if confirmed
            var allowConfirm = new RecordingConfirmService(allow: true);
            var allowDispatcher = new RpcDispatcher(store, cloud, chat, http, new LocalDiagnosticLogger(Path.Combine(tempRoot, "logs2")), allowConfirm, requireExplicitExecutionContext: true);
            var quickAskResp = await allowDispatcher.DispatchAsync(
                new RpcRequest("req", "wt-qa", "workspace.trust", JsonSerializer.SerializeToElement(new WorkspaceTrustRequest(workspaceDir, true, "qa"), RpcJsonOptions.Default)),
                RpcExecutionContext.QuickAsk("qa-1"));
            Assert.False(quickAskResp.Ok);
            Assert.Equal("PERMISSION_DENIED", quickAskResp.Error?.Code);
            Assert.Equal(0, allowConfirm.Calls);

            // Positive: MainWebView + native confirmation persists trust cleanly
            var trustedResp = await allowDispatcher.DispatchAsync(
                new RpcRequest("req", "wt-ok", "workspace.trust", JsonSerializer.SerializeToElement(new WorkspaceTrustRequest(workspaceDir, true, "approved"), RpcJsonOptions.Default)),
                RpcExecutionContext.Main("main-1"));
            Assert.True(trustedResp.Ok);
            Assert.Equal(1, allowConfirm.Calls);
            Assert.True(chat.WorkspaceTrust.IsTrusted(workspaceDir));

            var getStatusResp = await allowDispatcher.DispatchAsync(
                new RpcRequest("req", "wt-get", "workspace.getTrustStatus", JsonSerializer.SerializeToElement(new { workspacePath = workspaceDir }, RpcJsonOptions.Default)),
                RpcExecutionContext.Main("main-1"));
            Assert.True(getStatusResp.Ok);
            var statusDto = JsonSerializer.Deserialize<WorkspaceTrustStatusDto>(
                JsonSerializer.Serialize(getStatusResp.Data, RpcJsonOptions.Default),
                RpcJsonOptions.Default);
            Assert.NotNull(statusDto);
            Assert.True(statusDto!.IsTrusted);
            Assert.True(chat.LspTools.GetStatus(workspaceDir).WorkspaceTrusted);

            // Revoking trust succeeds natively and immediately flips IsTrusted back to false
            var revokeResp = await allowDispatcher.DispatchAsync(
                new RpcRequest("req", "wt-revoke", "workspace.trust", JsonSerializer.SerializeToElement(new WorkspaceTrustRequest(workspaceDir, false, "revoked"), RpcJsonOptions.Default)),
                RpcExecutionContext.Main("main-1"));
            Assert.True(revokeResp.Ok);
            Assert.False(chat.WorkspaceTrust.IsTrusted(workspaceDir));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task LspDiagnosticsTool_WithZeroErrors_DoesNotSatisfyStopHookOrSetPassingBuildFlag()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"wf_t704_stop_{Guid.NewGuid():N}");
        var workspaceDir = Path.Combine(tempRoot, "ws");
        Directory.CreateDirectory(workspaceDir);
        var filePath = Path.Combine(workspaceDir, "Demo.cs");
        File.WriteAllText(filePath, "public class Demo { }", Encoding.UTF8);

        try
        {
            var store = new DpapiTokenStore(tempRoot);
            using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
            var cloud = new CloudApiClient(http, store);
            var db = new AppDatabase(Path.Combine(tempRoot, "stop.db"));
            using var chat = new SseChatService(cloud, db, mcp: new McpManager(Path.Combine(tempRoot, "mcp.json")), appDataRoot: tempRoot);
            chat.OpenWorkspace(workspaceDir);

            // Invoke static Plan/ReadOnly LspToolHandler through SseChatService (0 errors returned from fallback/unavailable)
            var diag = await chat.LspTools.DiagnosticsAsync(workspaceDir, "Demo.cs");
            Assert.Equal(0, diag.Summary.ErrorCount);

            // Negative counter-example: editing a .cs file + running BuiltInHooks Stop gate with HasPassingBuildOrTestSinceLastEdit=false must still block even if lsp_diagnostics reported 0 errors
            var hookEngine = AgentHookEngine.CreateWithBuiltIns();
            var stopOutcome = await hookEngine.ExecuteAsync(new HookContext
            {
                Event = HookEvent.Stop,
                SessionId = "s-1",
                TurnId = "t-1",
                WorkspaceRoot = workspaceDir,
                EditedCsFiles = [filePath],
                HasPassingBuildOrTestSinceLastEdit = false
            });

            Assert.Equal(HookDecisionKind.Deny, stopOutcome.Decision);
            Assert.True(stopOutcome.IsBlocked);
            Assert.Contains(stopOutcome.Diagnostics, d => d.Code == "CS_UNVERIFIED_AFTER_EDIT");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task RpcDispatcher_RoutesEditorDiffPreview_LspReadOnlyCalls_AndCancelMessage()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"wf_t704_rpc_{Guid.NewGuid():N}");
        var workspaceDir = Path.Combine(tempRoot, "ws");
        Directory.CreateDirectory(workspaceDir);
        var csFile = Path.Combine(workspaceDir, "Hello.cs");
        File.WriteAllText(csFile, "public class Hello { public void Greet() {} }", Encoding.UTF8);

        try
        {
            var store = new DpapiTokenStore(tempRoot);
            using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
            var cloud = new CloudApiClient(http, store);
            var db = new AppDatabase(Path.Combine(tempRoot, "rpc.db"));
            using var chat = new SseChatService(cloud, db, mcp: new McpManager(Path.Combine(tempRoot, "mcp.json")), appDataRoot: tempRoot);
            chat.OpenWorkspace(workspaceDir);

            var dispatcher = new RpcDispatcher(store, cloud, chat, http, new LocalDiagnosticLogger(Path.Combine(tempRoot, "logs")), requireExplicitExecutionContext: true);
            var mainCtx = RpcExecutionContext.Main("main-rpc");

            // Read before write in session 's-diff' (read-before-edit invariant), then write to produce snapshotId and preview via editor.getDiffPreview RPC
            chat.FileTools.ReadFile(workspaceDir, "Hello.cs", sessionId: "s-diff");
            var writeRes = chat.FileTools.WriteFile(workspaceDir, "Hello.cs", "public class Hello { public int Count => 1; }", sessionId: "s-diff");
            Assert.NotNull(writeRes.SnapshotId);

            var previewResp = await dispatcher.DispatchAsync(
                new RpcRequest(
                    "req",
                    "diff-1",
                    "editor.getDiffPreview",
                    JsonSerializer.SerializeToElement(new EditorDiffPreviewRequest("Hello.cs", writeRes.SnapshotId), RpcJsonOptions.Default)),
                mainCtx);
            Assert.True(previewResp.Ok);
            var previewDto = JsonSerializer.Deserialize<EditorDiffPreviewResult>(
                JsonSerializer.Serialize(previewResp.Data, RpcJsonOptions.Default),
                RpcJsonOptions.Default);
            Assert.NotNull(previewDto);
            Assert.Equal(Path.GetFullPath(csFile), previewDto!.Path);
            Assert.False(previewDto.ContainsUserEdits);

            // LSP symbol & status RPC route cleanly even without active language server
            var symResp = await dispatcher.DispatchAsync(
                new RpcRequest(
                    "req",
                    "sym-1",
                    "lsp.symbols",
                    JsonSerializer.SerializeToElement(new LspSymbolsRequest("Hello.cs", "Hello"), RpcJsonOptions.Default)),
                mainCtx);
            Assert.True(symResp.Ok);
            var symDto = JsonSerializer.Deserialize<LspSymbolsResult>(
                JsonSerializer.Serialize(symResp.Data, RpcJsonOptions.Default),
                RpcJsonOptions.Default);
            Assert.NotNull(symDto);
            Assert.Contains(symDto!.Symbols, s => s.Name == "Hello");

            // Cancel frame handling through DispatchJsonAsync rejects missing id and cancels nonexistent cleanly
            var cancelMissingId = await dispatcher.DispatchJsonAsync("""{"type":"cancel"}""", mainCtx);
            Assert.Contains("INVALID_REQUEST", cancelMissingId);

            var cancelNonExistent = await dispatcher.DispatchJsonAsync("""{"type":"cancel","id":"unknown-req"}""", mainCtx);
            Assert.Contains("\"cancelled\":false", cancelNonExistent);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task P1_1_CancelFrameParsing_CrossConnectionIsolation_AndDispatchAsyncCancelPenetratesToLspServer()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"wf_p1_1_cancel_{Guid.NewGuid():N}");
        var workspaceDir = Path.Combine(tempRoot, "ws");
        Directory.CreateDirectory(workspaceDir);
        var csFile = Path.Combine(workspaceDir, "Widget.cs");
        await File.WriteAllTextAsync(csFile, "public class Widget { public int Value => 1; }\n", Encoding.UTF8);

        try
        {
            // 1. BridgeBlobUploadRegistry.TryParseCancelFrame positive + negative counter-examples
            Assert.True(BridgeBlobUploadRegistry.TryParseCancelFrame(
                """{"type":"cancel","id":"req-main-1"}""",
                out var parsedCancelId,
                out var parsedErrCode,
                out var parsedErrMsg));
            Assert.Equal("req-main-1", parsedCancelId);
            Assert.Null(parsedErrCode);
            Assert.Null(parsedErrMsg);

            // Counter-example: malformed RPC missing method (not a cancel frame) must NOT be misclassified as cancel
            Assert.False(BridgeBlobUploadRegistry.TryParseCancelFrame(
                """{"id":"req-no-method"}""",
                out _,
                out var nonCancelErrCode,
                out _));
            Assert.Null(nonCancelErrCode);

            // Counter-example: explicit cancel frame missing id or containing duplicate case-insensitive keys must fail
            Assert.False(BridgeBlobUploadRegistry.TryParseCancelFrame(
                """{"type":"cancel"}""",
                out _,
                out var missingIdErrCode,
                out _));
            Assert.Equal("INVALID_REQUEST", missingIdErrCode);

            Assert.False(BridgeBlobUploadRegistry.TryParseCancelFrame(
                """{"type":"cancel","id":"r1","ID":"r2"}""",
                out _,
                out var dupKeyErrCode,
                out _));
            Assert.Equal("INVALID_PARAMS", dupKeyErrCode);

            // 2. Wire SseChatService + RpcDispatcher with an in-memory anonymous pipe mock LSP server
            var pipeSupervisor = new InMemoryCancelPipeSupervisor();
            var fakeLspExe = Path.Combine(tempRoot, "mock-csharp-ls.exe");
            await File.WriteAllBytesAsync(fakeLspExe, [1, 2, 3, 4]);

            var store = new DpapiTokenStore(tempRoot);
            using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
            var cloud = new CloudApiClient(http, store);
            using var db = new AppDatabase(Path.Combine(tempRoot, "cancel.db"));
            using var chat = new SseChatService(
                cloud,
                db,
                mcp: new McpManager(Path.Combine(tempRoot, "mcp.json")),
                appDataRoot: tempRoot,
                lspProcessSupervisor: pipeSupervisor);

            chat.LspRegistry.Register(new LspServerDescriptor
            {
                Name = "csharp-ls",
                Version = "1.0.0",
                LanguageIds = ["csharp"],
                ExecutableRelativePath = "mock-csharp-ls.exe",
                ExplicitExecutablePath = fakeLspExe
            });

            db.SetWorkspaceTrust(workspaceDir, trusted: true);
            await chat.OpenWorkspaceAsync(workspaceDir);

            var dispatcher = new RpcDispatcher(
                store,
                cloud,
                chat,
                http,
                new LocalDiagnosticLogger(Path.Combine(tempRoot, "logs")),
                requireExplicitExecutionContext: true);

            var mainCtx = RpcExecutionContext.Main("main");
            var quickAskCtx = RpcExecutionContext.QuickAsk("quick-ask");

            var didOpenResp = await dispatcher.DispatchAsync(
                new RpcRequest("req", "open-1", "lsp.didOpen", JsonSerializer.SerializeToElement(
                    new LspDidOpenRequest("Widget.cs", "csharp", "public class Widget { public int Value => 1; }\n", Version: 1),
                    RpcJsonOptions.Default)),
                mainCtx);
            Assert.True(didOpenResp.Ok);

            // Start slow completion via DispatchAsync (simulating HostRouter -> RpcDispatcher.DispatchAsync)
            var slowReq = new RpcRequest(
                "req",
                "req-slow-lsp",
                "lsp.completion",
                JsonSerializer.SerializeToElement(new LspCompletionRequest("Widget.cs", 1, 99, ExpectedVersion: 1), RpcJsonOptions.Default));
            var inFlightTask = dispatcher.DispatchAsync(slowReq, mainCtx);
            Assert.True(await pipeSupervisor.WaitForSlowCompletionStartedAsync(TimeSpan.FromSeconds(5)));

            // Negative counter-example: QuickAskWebView MUST NOT cancel MainWebView's in-flight request!
            Assert.False(dispatcher.TryCancelRequest("req-slow-lsp", quickAskCtx.ConnectionId));
            var crossCancelJson = await dispatcher.DispatchJsonAsync("""{"type":"cancel","id":"req-slow-lsp"}""", quickAskCtx);
            Assert.Contains("\"cancelled\":false", crossCancelJson);
            Assert.False(inFlightTask.IsCompleted);
            Assert.False(pipeSupervisor.CancelObserved);

            // Positive: MainWebView parses cancel frame & cancels its own request -> penetrates to $/cancelRequest
            Assert.True(BridgeBlobUploadRegistry.TryParseCancelFrame(
                """{"type":"cancel","id":"req-slow-lsp"}""",
                out var mainCancelId,
                out _,
                out _));
            Assert.True(dispatcher.TryCancelRequest(mainCancelId!, mainCtx.ConnectionId));

            var cancelledResp = await inFlightTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(cancelledResp.Ok);
            Assert.Equal("CANCELLED", cancelledResp.Error?.Code);
            Assert.True(await pipeSupervisor.WaitForCancelObservedAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task P1_3_And_P2_4_WorkspaceSwitchClearsHooksSynchronously_RevokingInactiveTrustEvictsLspAndHooks_AndRejectsL0HooksTrust()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"wf_p1_3_ws_{Guid.NewGuid():N}");
        var wsA = Path.Combine(tempRoot, "wsA");
        var wsB = Path.Combine(tempRoot, "wsB");
        Directory.CreateDirectory(Path.Combine(wsA, ".workfunny"));
        Directory.CreateDirectory(wsB);

        var hooksPathA = Path.Combine(wsA, ".workfunny", "hooks.json");
        var hooksJsonA = """
            {
              "hooks": {
                "PreToolUse": [
                  {
                    "matcher": "*",
                    "hooks": [
                      { "type": "command", "command": "echo wsA-hook" }
                    ]
                  }
                ]
              }
            }
            """;
        await File.WriteAllTextAsync(hooksPathA, hooksJsonA, Encoding.UTF8);
        var shaA = HooksConfigLoader.ComputeCanonicalSha256(hooksJsonA);
        await File.WriteAllTextAsync(Path.Combine(wsA, "A.cs"), "public class A {}\n", Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(wsB, "B.cs"), "public class B {}\n", Encoding.UTF8);

        try
        {
            var pipeSupervisor = new InMemoryCancelPipeSupervisor();
            var fakeLspExe = Path.Combine(tempRoot, "mock-csharp-ls.exe");
            await File.WriteAllBytesAsync(fakeLspExe, [1, 2, 3, 4]);

            var store = new DpapiTokenStore(tempRoot);
            using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
            var cloud = new CloudApiClient(http, store);
            using var db = new AppDatabase(Path.Combine(tempRoot, "ws.db"));
            using var chat = new SseChatService(
                cloud,
                db,
                mcp: new McpManager(Path.Combine(tempRoot, "mcp.json")),
                appDataRoot: tempRoot,
                lspProcessSupervisor: pipeSupervisor);

            chat.LspRegistry.Register(new LspServerDescriptor
            {
                Name = "csharp-ls",
                Version = "1.0.0",
                LanguageIds = ["csharp"],
                ExecutableRelativePath = "mock-csharp-ls.exe",
                ExplicitExecutablePath = fakeLspExe
            });

            var allowConfirm = new RecordingConfirmService(allow: true);
            var dispatcher = new RpcDispatcher(
                store,
                cloud,
                chat,
                http,
                new LocalDiagnosticLogger(Path.Combine(tempRoot, "logs")),
                allowConfirm,
                requireExplicitExecutionContext: true);
            var mainCtx = RpcExecutionContext.Main("main");

            // [P2-4] Negative counter-example: TrustWorkspaceHooksAsync must reject L0 forbidden paths (.ssh, .env)
            var sshDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                chat.TrustWorkspaceHooksAsync(new TrustWorkspaceHooksRequest(sshDir, Path.Combine(sshDir, ".workfunny", "hooks.json"), "deadbeef")));
            Assert.Null(db.GetWorkspaceTrust(sshDir));

            var envWs = Path.Combine(wsA, ".env");
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                chat.TrustWorkspaceHooksAsync(new TrustWorkspaceHooksRequest(envWs, Path.Combine(envWs, "hooks.json"), "deadbeef")));

            // Open wsA via fs.openWorkspace RPC, trust wsA hooks with trailing slash -> persisted with normalized PathKey
            var openAResp = await dispatcher.DispatchAsync(
                new RpcRequest("req", "open-a", "fs.openWorkspace", JsonSerializer.SerializeToElement(new FsOpenWorkspaceRequest(wsA), RpcJsonOptions.Default)),
                mainCtx);
            Assert.True(openAResp.Ok);
            var wsADto = JsonSerializer.Deserialize<WorkspaceDto>(JsonSerializer.Serialize(openAResp.Data, RpcJsonOptions.Default), RpcJsonOptions.Default)!;

            var trustHooksRes = await chat.TrustWorkspaceHooksAsync(new TrustWorkspaceHooksRequest(wsA + Path.DirectorySeparatorChar, hooksPathA, shaA));
            Assert.False(trustHooksRes.HasUntrustedWorkspaceHooks);
            Assert.Contains(chat.HookEngine.GetRegisteredHooks(), h => h.Source == "workspace");
            Assert.Equal(shaA, db.GetTrustedWorkspaceHookHash(wsA, hooksPathA));

            // Switch to wsB via fs.openWorkspace -> must synchronously clear wsA workspace hooks & await LSP switch
            var openBResp = await dispatcher.DispatchAsync(
                new RpcRequest("req", "open-b", "fs.openWorkspace", JsonSerializer.SerializeToElement(new FsOpenWorkspaceRequest(wsB), RpcJsonOptions.Default)),
                mainCtx);
            Assert.True(openBResp.Ok);
            Assert.Equal(Path.GetFullPath(wsB), chat.ActiveWorkspacePath, ignoreCase: OperatingSystem.IsWindows());
            Assert.DoesNotContain(chat.HookEngine.GetRegisteredHooks(), h => h.Source == "workspace");

            // Start LSP server & cache HookEngine for INACTIVE workspace wsA while wsB remains active
            var sessionA = await chat.Lsp.StartServerAsync(wsA, "csharp");
            Assert.Equal(1, chat.Lsp.ActiveServerCount);
            var inactiveHooksBefore = await chat.LoadWorkspaceHooksAsync(wsA);
            Assert.Contains(inactiveHooksBefore.TrustedHooks, h => h.Source == "workspace");

            // [P1-3] Revoke trust on INACTIVE wsA -> must unconditionally evict wsA LSP session AND clear cached HookEngine!
            await chat.TrustWorkspaceAsync(new WorkspaceTrustRequest(wsA, Trusted: false, "revoked while inactive"));
            Assert.Equal(0, chat.Lsp.ActiveServerCount);
            Assert.Equal(LspSessionState.Closed, sessionA.State);

            var inactiveHooksAfter = await chat.LoadWorkspaceHooksAsync(wsA);
            Assert.True(inactiveHooksAfter.HasUntrustedWorkspaceHooks);
            Assert.DoesNotContain(inactiveHooksAfter.TrustedHooks, h => h.Source == "workspace");

            // Switching back to wsA via fs.switchWorkspace awaits hook & LSP transitions cleanly
            var switchAResp = await dispatcher.DispatchAsync(
                new RpcRequest("req", "switch-a", "fs.switchWorkspace", JsonSerializer.SerializeToElement(new FsSwitchWorkspaceRequest(wsADto.Id), RpcJsonOptions.Default)),
                mainCtx);
            Assert.True(switchAResp.Ok);
            Assert.Equal(Path.GetFullPath(wsA), chat.ActiveWorkspacePath, ignoreCase: OperatingSystem.IsWindows());
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task P2_3_FileMutationLockRegistry_SharesSameLockAcrossCaseAndSymlinkOrJunctionPaths()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"wf_p2_3_lock_{Guid.NewGuid():N}");
        var realDir = Path.Combine(tempRoot, "real");
        Directory.CreateDirectory(realDir);
        var realFile = Path.Combine(realDir, "Target.txt");
        await File.WriteAllTextAsync(realFile, "hello", Encoding.UTF8);

        try
        {
            var registry = new FileMutationLockRegistry();

            // 1. Windows case-variant path shares the same lock
            var variantPath = OperatingSystem.IsWindows()
                ? Path.Combine(realDir.ToUpperInvariant(), "target.txt")
                : realFile;

            var handle1 = await registry.AcquireAsync(realFile);
            try
            {
                using var shortTimeoutCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(120));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    registry.AcquireAsync(variantPath, shortTimeoutCts.Token));
            }
            finally
            {
                handle1.Dispose();
            }

            using (var reacquired = await registry.AcquireAsync(variantPath))
            {
                Assert.NotNull(reacquired);
            }

            // 2. Windows junction (or symlink) path shares the exact same canonical lock as realFile
            if (OperatingSystem.IsWindows())
            {
                var junctionDir = Path.Combine(tempRoot, "linked-dir");
                CreateJunction(junctionDir, realDir);
                var junctionFile = Path.Combine(junctionDir, "Target.txt");

                var realHandle = await registry.AcquireAsync(realFile);
                try
                {
                    using var blockedCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(120));
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                        registry.AcquireAsync(junctionFile, blockedCts.Token));
                }
                finally
                {
                    realHandle.Dispose();
                }

                using var junctionHandle = await registry.AcquireAsync(junctionFile);
                Assert.NotNull(junctionHandle);
            }
        }
        finally
        {
            RemoveReparsePointsRecursively(tempRoot);
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task Round2_P1_1_WorkspaceSwitchAndTrustRevoke_ClearOwnershipCoordinatorAndAllowDidOpenReopen()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"wf_r2_p1_1_{Guid.NewGuid():N}");
        var wsA = Path.Combine(tempRoot, "wsA");
        var wsB = Path.Combine(tempRoot, "wsB");
        Directory.CreateDirectory(wsA);
        Directory.CreateDirectory(wsB);

        var fileA = Path.Combine(wsA, "A.cs");
        await File.WriteAllTextAsync(fileA, "public class A {}\n", Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(wsB, "B.cs"), "public class B {}\n", Encoding.UTF8);

        try
        {
            var pipeSupervisor = new InMemoryCancelPipeSupervisor();
            var fakeLspExe = Path.Combine(tempRoot, "mock-csharp-ls.exe");
            await File.WriteAllBytesAsync(fakeLspExe, [1, 2, 3, 4]);

            var store = new DpapiTokenStore(tempRoot);
            using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
            var cloud = new CloudApiClient(http, store);
            using var db = new AppDatabase(Path.Combine(tempRoot, "r2_p1_1.db"));
            using var chat = new SseChatService(
                cloud,
                db,
                mcp: new McpManager(Path.Combine(tempRoot, "mcp.json")),
                appDataRoot: tempRoot,
                lspProcessSupervisor: pipeSupervisor);

            chat.LspRegistry.Register(new LspServerDescriptor
            {
                Name = "csharp-ls",
                Version = "1.0.0",
                LanguageIds = ["csharp"],
                ExecutableRelativePath = "mock-csharp-ls.exe",
                ExplicitExecutablePath = fakeLspExe
            });

            var allowConfirm = new RecordingConfirmService(allow: true);
            var dispatcher = new RpcDispatcher(
                store,
                cloud,
                chat,
                http,
                new LocalDiagnosticLogger(Path.Combine(tempRoot, "logs")),
                allowConfirm,
                requireExplicitExecutionContext: true);
            var mainCtx = RpcExecutionContext.Main("main");

            // 1. Open wsA, trust it, and didOpen A.cs
            var openAResp = await dispatcher.DispatchAsync(
                new RpcRequest("req", "open-a", "fs.openWorkspace", JsonSerializer.SerializeToElement(new FsOpenWorkspaceRequest(wsA), RpcJsonOptions.Default)),
                mainCtx);
            Assert.True(openAResp.Ok);
            var wsADto = JsonSerializer.Deserialize<WorkspaceDto>(JsonSerializer.Serialize(openAResp.Data, RpcJsonOptions.Default), RpcJsonOptions.Default)!;
            await chat.TrustWorkspaceAsync(new WorkspaceTrustRequest(wsA, Trusted: true, "trust A"));

            var didOpen1Resp = await dispatcher.DispatchAsync(
                new RpcRequest("req", "didopen-1", "lsp.didOpen", JsonSerializer.SerializeToElement(
                    new LspDidOpenRequest("A.cs", "csharp", "public class A {}\n", Version: 1),
                    RpcJsonOptions.Default)),
                mainCtx);
            Assert.True(didOpen1Resp.Ok);
            var sync1 = JsonSerializer.Deserialize<LspDocumentSyncResult>(JsonSerializer.Serialize(didOpen1Resp.Data, RpcJsonOptions.Default), RpcJsonOptions.Default)!;
            Assert.True(sync1.Accepted);

            // Duplicate open while active in wsA is still rejected.
            var didOpenDupResp = await dispatcher.DispatchAsync(
                new RpcRequest("req", "didopen-dup", "lsp.didOpen", JsonSerializer.SerializeToElement(
                    new LspDidOpenRequest("A.cs", "csharp", "public class A {}\n", Version: 1),
                    RpcJsonOptions.Default)),
                mainCtx);
            Assert.True(didOpenDupResp.Ok);
            var syncDup = JsonSerializer.Deserialize<LspDocumentSyncResult>(JsonSerializer.Serialize(didOpenDupResp.Data, RpcJsonOptions.Default), RpcJsonOptions.Default)!;
            Assert.False(syncDup.Accepted);

            // 2. Switch to wsB -> switch back to wsA -> didOpen A.cs MUST succeed (no stale "Duplicate Editor open rejected").
            var openBResp = await dispatcher.DispatchAsync(
                new RpcRequest("req", "open-b", "fs.openWorkspace", JsonSerializer.SerializeToElement(new FsOpenWorkspaceRequest(wsB), RpcJsonOptions.Default)),
                mainCtx);
            Assert.True(openBResp.Ok);
            var wsBDto = JsonSerializer.Deserialize<WorkspaceDto>(JsonSerializer.Serialize(openBResp.Data, RpcJsonOptions.Default), RpcJsonOptions.Default)!;

            var switchBResp = await dispatcher.DispatchAsync(
                new RpcRequest("req", "sw-b", "fs.switchWorkspace", JsonSerializer.SerializeToElement(new FsSwitchWorkspaceRequest(wsBDto.Id), RpcJsonOptions.Default)),
                mainCtx);
            Assert.True(switchBResp.Ok);
            Assert.False(chat.Lsp.Ownership.TryGetSnapshot(fileA, out _));

            var switchAResp = await dispatcher.DispatchAsync(
                new RpcRequest("req", "sw-a", "fs.switchWorkspace", JsonSerializer.SerializeToElement(new FsSwitchWorkspaceRequest(wsADto.Id), RpcJsonOptions.Default)),
                mainCtx);
            Assert.True(switchAResp.Ok);

            var didOpen2Resp = await dispatcher.DispatchAsync(
                new RpcRequest("req", "didopen-2", "lsp.didOpen", JsonSerializer.SerializeToElement(
                    new LspDidOpenRequest("A.cs", "csharp", "public class A {}\n", Version: 1),
                    RpcJsonOptions.Default)),
                mainCtx);
            Assert.True(didOpen2Resp.Ok);
            var sync2 = JsonSerializer.Deserialize<LspDocumentSyncResult>(JsonSerializer.Serialize(didOpen2Resp.Data, RpcJsonOptions.Default), RpcJsonOptions.Default)!;
            Assert.True(sync2.Accepted);

            // 3. Revoke trust on wsA -> re-trust wsA -> didOpen A.cs MUST succeed again.
            await chat.TrustWorkspaceAsync(new WorkspaceTrustRequest(wsA, Trusted: false, "revoke A"));
            Assert.False(chat.Lsp.Ownership.TryGetSnapshot(fileA, out _));
            Assert.Equal(0, chat.Lsp.ActiveServerCount);

            await chat.TrustWorkspaceAsync(new WorkspaceTrustRequest(wsA, Trusted: true, "re-trust A"));
            var didOpen3Resp = await dispatcher.DispatchAsync(
                new RpcRequest("req", "didopen-3", "lsp.didOpen", JsonSerializer.SerializeToElement(
                    new LspDidOpenRequest("A.cs", "csharp", "public class A {}\n", Version: 1),
                    RpcJsonOptions.Default)),
                mainCtx);
            Assert.True(didOpen3Resp.Ok);
            var sync3 = JsonSerializer.Deserialize<LspDocumentSyncResult>(JsonSerializer.Serialize(didOpen3Resp.Data, RpcJsonOptions.Default), RpcJsonOptions.Default)!;
            Assert.True(sync3.Accepted);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task Round2_P2_1_P2_2_StrictContextCancel_AndMultiConnectionSameRequestIdIsolation()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"wf_r2_p2_1_2_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var store = new DpapiTokenStore(tempRoot);
            await store.SaveSessionAsync(new AuthSessionDto("jwt-r2", new AuthUserDto("u1", "a@b.com", "Alice", "personal", "org1")));

            var bothInFlight = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRemaining = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var startedCount = 0;

            using var http = new HttpClient(new StubHttpHandler(async (_, ct) =>
            {
                if (Interlocked.Increment(ref startedCount) == 2)
                {
                    bothInFlight.TrySetResult(true);
                }

                await releaseRemaining.Task.WaitAsync(ct).ConfigureAwait(false);
                var payload = JsonSerializer.Serialize(
                    new BillingSummaryDto("pro", "Pro", null, 500, false, 10, 1000),
                    RpcJsonOptions.Default);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
            }));

            var cloud = new CloudApiClient(http, store);
            using var db = new AppDatabase(Path.Combine(tempRoot, "r2_rpc.db"));
            using var chat = new SseChatService(cloud, db, mcp: new McpManager(Path.Combine(tempRoot, "mcp.json")), appDataRoot: tempRoot);

            var dispatcher = new RpcDispatcher(
                store,
                cloud,
                chat,
                http,
                new LocalDiagnosticLogger(Path.Combine(tempRoot, "logs")),
                requireExplicitExecutionContext: true);

            // [P2-1] Counter-example 1: Missing executionContext in strict mode MUST reject cancel frame with PERMISSION_DENIED.
            var unauthCancelJson = await dispatcher.DispatchJsonAsync("""{"type":"cancel","id":"shared-id"}""");
            var unauthCancelResp = JsonSerializer.Deserialize<RpcResponse>(unauthCancelJson, RpcJsonOptions.Default);
            Assert.NotNull(unauthCancelResp);
            Assert.False(unauthCancelResp!.Ok);
            Assert.Equal("PERMISSION_DENIED", unauthCancelResp.Error?.Code);

            // [P2-1] Counter-example 2: Cancel frame with duplicate case-insensitive keys rejected via BridgeBlobUploadRegistry.TryParseCancelFrame.
            var mainCtx = RpcExecutionContext.Main("main-conn");
            var qaCtx = RpcExecutionContext.QuickAsk("qa-conn");
            var dupCancelJson = await dispatcher.DispatchJsonAsync("""{"type":"cancel","id":"r1","ID":"r2"}""", mainCtx);
            var dupCancelResp = JsonSerializer.Deserialize<RpcResponse>(dupCancelJson, RpcJsonOptions.Default);
            Assert.NotNull(dupCancelResp);
            Assert.False(dupCancelResp!.Ok);
            Assert.Equal("INVALID_PARAMS", dupCancelResp.Error?.Code);

            // [P2-2] Two connections send concurrent requests with the EXACT SAME request.Id ("shared-id").
            const string sharedId = "shared-id";
            var mainTask = dispatcher.DispatchAsync(new RpcRequest("req", sharedId, "billing.summary"), mainCtx);
            var qaTask = dispatcher.DispatchAsync(new RpcRequest("req", sharedId, "billing.summary"), qaCtx);

            Assert.True(await bothInFlight.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            // Cancel ONLY qaCtx's "shared-id" -> mainCtx's "shared-id" MUST NOT be overwritten or cancelled!
            var cancelQaJson = await dispatcher.DispatchJsonAsync($$"""{"type":"cancel","id":"{{sharedId}}"}""", qaCtx);
            var cancelQaResp = JsonSerializer.Deserialize<RpcResponse>(cancelQaJson, RpcJsonOptions.Default);
            Assert.NotNull(cancelQaResp);
            Assert.True(cancelQaResp!.Ok);
            Assert.Contains("\"cancelled\":true", cancelQaJson);

            var qaResult = await qaTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(qaResult.Ok);
            Assert.Equal("CANCELLED", qaResult.Error?.Code);
            Assert.False(mainTask.IsCompleted);

            // Release HTTP gate -> mainTask completes cleanly with Ok == true.
            releaseRemaining.TrySetResult(true);
            var mainResult = await mainTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(mainResult.Ok);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task Round2_P2_3_TrustWorkspaceHooksAsync_RejectsOutsideWorkspaceL2AndSymlinkOrJunctionPaths()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"wf_r2_p2_3_{Guid.NewGuid():N}");
        var wsDir = Path.Combine(tempRoot, "ws");
        var wfHooksDir = Path.Combine(wsDir, ".workfunny");
        var outsideDir = Path.Combine(tempRoot, "outside");
        Directory.CreateDirectory(wfHooksDir);
        Directory.CreateDirectory(outsideDir);

        var validHooksPath = Path.Combine(wfHooksDir, "hooks.json");
        var validHooksJson = """
            {
              "hooks": {
                "PreToolUse": [
                  {
                    "matcher": "*",
                    "hooks": [
                      { "type": "command", "command": "echo safe-hook" }
                    ]
                  }
                ]
              }
            }
            """;
        await File.WriteAllTextAsync(validHooksPath, validHooksJson, Encoding.UTF8);
        var validSha = HooksConfigLoader.ComputeCanonicalSha256(validHooksJson);

        var outsideHooksPath = Path.Combine(outsideDir, "hooks.json");
        await File.WriteAllTextAsync(outsideHooksPath, validHooksJson, Encoding.UTF8);

        try
        {
            var store = new DpapiTokenStore(tempRoot);
            using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
            var cloud = new CloudApiClient(http, store);
            using var db = new AppDatabase(Path.Combine(tempRoot, "r2_hooks.db"));
            using var chat = new SseChatService(cloud, db, mcp: new McpManager(Path.Combine(tempRoot, "mcp.json")), appDataRoot: tempRoot);

            // 1. Negative counter-example: L3 path outside workspace MUST be rejected.
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                chat.TrustWorkspaceHooksAsync(new TrustWorkspaceHooksRequest(wsDir, outsideHooksPath, validSha)));
            Assert.Null(db.GetWorkspaceTrust(wsDir));

            // 2. Negative counter-example: L2 OfficeCommon path (e.g., MyDocuments) MUST be rejected.
            var docsDir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (!string.IsNullOrWhiteSpace(docsDir))
            {
                var l2HooksPath = Path.Combine(docsDir, $"wf_untrusted_l2_{Guid.NewGuid():N}.json");
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                    chat.TrustWorkspaceHooksAsync(new TrustWorkspaceHooksRequest(wsDir, l2HooksPath, validSha)));
                Assert.Null(db.GetWorkspaceTrust(wsDir));
            }

            // 3. Negative counter-example (Windows junction): symlink/junction hooks path inside workspace MUST be rejected.
            if (OperatingSystem.IsWindows())
            {
                var junctionOutside = Path.Combine(wsDir, "linked-outside");
                CreateJunction(junctionOutside, outsideDir);
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                    chat.TrustWorkspaceHooksAsync(new TrustWorkspaceHooksRequest(wsDir, Path.Combine(junctionOutside, "hooks.json"), validSha)));

                var junctionToInside = Path.Combine(wsDir, "linked-inside");
                CreateJunction(junctionToInside, wfHooksDir);
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                    chat.TrustWorkspaceHooksAsync(new TrustWorkspaceHooksRequest(wsDir, Path.Combine(junctionToInside, "hooks.json"), validSha)));
                Assert.Null(db.GetWorkspaceTrust(wsDir));
            }

            // 4. Positive: canonical non-symlink file inside L1Workspace succeeds.
            var trusted = await chat.TrustWorkspaceHooksAsync(new TrustWorkspaceHooksRequest(wsDir, validHooksPath, validSha));
            Assert.False(trusted.HasUntrustedWorkspaceHooks);
            Assert.Contains(trusted.TrustedHooks, h => h.Source == "workspace");
            Assert.Equal(validSha, db.GetTrustedWorkspaceHookHash(wsDir, validHooksPath));
        }
        finally
        {
            RemoveReparsePointsRecursively(tempRoot);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task Round3_P1_1a_UntrustedDidOpenDoesNotPolluteOwnership_AndTrustUnlocksDidOpenDidChangeAndDiagnostics()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"wf_r3_p1_1a_trust_{Guid.NewGuid():N}");
        var wsDir = Path.Combine(tempRoot, "ws");
        Directory.CreateDirectory(wsDir);
        var csFile = Path.Combine(wsDir, "App.cs");
        const string diskText = "public class App { public int Value => 1; }\n";
        const string editedText = "public class App { public int Value => 42; }\n";
        await File.WriteAllTextAsync(csFile, diskText, Encoding.UTF8);

        try
        {
            var pipeSupervisor = new RecordingLspPipeSupervisor();
            var fakeLspExe = Path.Combine(tempRoot, "mock-csharp-ls.exe");
            await File.WriteAllBytesAsync(fakeLspExe, [1, 2, 3, 4]);

            var store = new DpapiTokenStore(tempRoot);
            using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
            var cloud = new CloudApiClient(http, store);
            using var db = new AppDatabase(Path.Combine(tempRoot, "r3_p1_1a_1.db"));
            using var chat = new SseChatService(
                cloud,
                db,
                mcp: new McpManager(Path.Combine(tempRoot, "mcp.json")),
                appDataRoot: tempRoot,
                lspProcessSupervisor: pipeSupervisor);

            chat.LspRegistry.Register(new LspServerDescriptor
            {
                Name = "csharp-ls",
                Version = "1.0.0",
                LanguageIds = ["csharp"],
                ExecutableRelativePath = "mock-csharp-ls.exe",
                ExplicitExecutablePath = fakeLspExe
            });

            var allowConfirm = new RecordingConfirmService(allow: true);
            var dispatcher = new RpcDispatcher(
                store,
                cloud,
                chat,
                http,
                new LocalDiagnosticLogger(Path.Combine(tempRoot, "logs")),
                allowConfirm,
                requireExplicitExecutionContext: true);
            var mainCtx = RpcExecutionContext.Main("main");

            await chat.OpenWorkspaceAsync(wsDir);

            // Negative counter-example: untrusted lsp.didOpen MUST be rejected BEFORE polluting OwnershipCoordinator or spawning LSP.
            var untrustedOpenResp = await dispatcher.DispatchAsync(
                new RpcRequest("req", "open-untrusted", "lsp.didOpen", JsonSerializer.SerializeToElement(
                    new LspDidOpenRequest("App.cs", "csharp", diskText, Version: 1),
                    RpcJsonOptions.Default)),
                mainCtx);
            Assert.True(untrustedOpenResp.Ok);
            var untrustedSync = JsonSerializer.Deserialize<LspDocumentSyncResult>(
                JsonSerializer.Serialize(untrustedOpenResp.Data, RpcJsonOptions.Default),
                RpcJsonOptions.Default)!;
            Assert.False(untrustedSync.Accepted);
            Assert.Equal("none", untrustedSync.DocumentOwner);
            Assert.Equal(0, untrustedSync.Version);
            Assert.False(untrustedSync.DiagnosticsPending);
            Assert.False(chat.Lsp.Ownership.TryGetSnapshot(csFile, out _));
            Assert.Empty(pipeSupervisor.Sessions);

            // Trust workspace via workspace.trust RPC -> subsequent lsp.didOpen, lsp.didChange, and lsp_diagnostics succeed cleanly.
            var trustResp = await dispatcher.DispatchAsync(
                new RpcRequest("req", "trust-ws", "workspace.trust", JsonSerializer.SerializeToElement(
                    new WorkspaceTrustRequest(wsDir, Trusted: true, "approved"),
                    RpcJsonOptions.Default)),
                mainCtx);
            Assert.True(trustResp.Ok);

            var openResp = await dispatcher.DispatchAsync(
                new RpcRequest("req", "open-trusted", "lsp.didOpen", JsonSerializer.SerializeToElement(
                    new LspDidOpenRequest("App.cs", "csharp", diskText, Version: 1),
                    RpcJsonOptions.Default)),
                mainCtx);
            Assert.True(openResp.Ok);
            var openSync = JsonSerializer.Deserialize<LspDocumentSyncResult>(
                JsonSerializer.Serialize(openResp.Data, RpcJsonOptions.Default),
                RpcJsonOptions.Default)!;
            Assert.True(openSync.Accepted);
            Assert.Equal("editor", openSync.DocumentOwner);
            Assert.True(openSync.DiagnosticsPending);

            var session = Assert.Single(pipeSupervisor.Sessions);
            var uri = LspUri.FromPath(PathKey.Normalize(csFile));
            Assert.True(await session.WaitForEventAsync(
                e => e.Method == "textDocument/didOpen" && e.Uri == uri && e.Text == diskText && e.Version == 1,
                TimeSpan.FromSeconds(5)));

            var changeResp = await dispatcher.DispatchAsync(
                new RpcRequest("req", "chg-trusted", "lsp.didChange", JsonSerializer.SerializeToElement(
                    new LspDidChangeRequest("App.cs", editedText, Version: 2),
                    RpcJsonOptions.Default)),
                mainCtx);
            Assert.True(changeResp.Ok);
            var changeSync = JsonSerializer.Deserialize<LspDocumentSyncResult>(
                JsonSerializer.Serialize(changeResp.Data, RpcJsonOptions.Default),
                RpcJsonOptions.Default)!;
            Assert.True(changeSync.Accepted);
            Assert.True(changeSync.DiagnosticsPending);
            Assert.True(await session.WaitForEventAsync(
                e => e.Method == "textDocument/didChange" && e.Uri == uri && e.Text == editedText && e.Version == 2,
                TimeSpan.FromSeconds(5)));

            var diag = await chat.LspTools.DiagnosticsAsync(wsDir, "App.cs");
            Assert.Equal("lsp", diag.Source);
            Assert.True(diag.BufferDirty);
            Assert.True(chat.Lsp.Ownership.TryGetSnapshot(csFile, out var snap));
            Assert.Equal(editedText, snap.LatestText);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task Round3_P1_1a_LspSessionLruEvictionAndRestart_ResyncsDidOpenWithLatestEditorTextOnDiagnosticsAndDidChange()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"wf_r3_p1_1a_lru_{Guid.NewGuid():N}");
        var wsDir = Path.Combine(tempRoot, "ws");
        Directory.CreateDirectory(wsDir);
        var csFile = Path.Combine(wsDir, "Buffer.cs");
        const string v1Text = "public class Buffer { public int V => 1; }\n";
        const string v2Text = "public class Buffer { public int V => 2; }\n";
        const string v3Text = "public class Buffer { public int V => 3; }\n";
        await File.WriteAllTextAsync(csFile, v1Text, Encoding.UTF8);

        try
        {
            var pipeSupervisor = new RecordingLspPipeSupervisor();
            var fakeLspExe = Path.Combine(tempRoot, "mock-lsp.exe");
            await File.WriteAllBytesAsync(fakeLspExe, [1, 2, 3, 4]);

            var store = new DpapiTokenStore(tempRoot);
            using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
            var cloud = new CloudApiClient(http, store);
            using var db = new AppDatabase(Path.Combine(tempRoot, "r3_p1_1a_2.db"));
            using var chat = new SseChatService(
                cloud,
                db,
                mcp: new McpManager(Path.Combine(tempRoot, "mcp.json")),
                appDataRoot: tempRoot,
                lspProcessSupervisor: pipeSupervisor);

            foreach (var (name, lang) in new[]
            {
                ("csharp-ls", "csharp"),
                ("srv1", "srv1"),
                ("srv2", "srv2"),
                ("srv3", "srv3"),
                ("srv4", "srv4")
            })
            {
                chat.LspRegistry.Register(new LspServerDescriptor
                {
                    Name = name,
                    Version = "1.0.0",
                    LanguageIds = [lang],
                    ExecutableRelativePath = "mock-lsp.exe",
                    ExplicitExecutablePath = fakeLspExe,
                    Arguments = [name]
                });
            }

            db.SetWorkspaceTrust(wsDir, trusted: true, note: "trusted");
            await chat.OpenWorkspaceAsync(wsDir);

            // 1. Open v1 and edit to v2 on initial csharp-ls session (session 1)
            var openRes = await chat.LspTools.DidOpenAsync(wsDir, new LspDidOpenRequest("Buffer.cs", "csharp", v1Text, Version: 1));
            Assert.True(openRes.Accepted);
            var chgV2Res = await chat.LspTools.DidChangeAsync(wsDir, new LspDidChangeRequest("Buffer.cs", v2Text, Version: 2));
            Assert.True(chgV2Res.Accepted);

            var session1Log = pipeSupervisor.Sessions.Single(s => s.ServerName == "csharp-ls");
            var uri = LspUri.FromPath(PathKey.Normalize(csFile));
            Assert.True(await session1Log.WaitForEventAsync(
                e => e.Method == "textDocument/didOpen" && e.Uri == uri && e.Version == 1 && e.Text == v1Text,
                TimeSpan.FromSeconds(5)));
            Assert.True(await session1Log.WaitForEventAsync(
                e => e.Method == "textDocument/didChange" && e.Uri == uri && e.Version == 2 && e.Text == v2Text,
                TimeSpan.FromSeconds(5)));

            // 2. Evict csharp-ls via LRU (MaxActiveServers == 4) without clearing OwnershipCoordinator
            foreach (var lang in new[] { "srv1", "srv2", "srv3", "srv4" })
            {
                await chat.Lsp.StartServerAsync(wsDir, lang);
            }
            Assert.False(chat.Lsp.TryGetActiveSession(wsDir, "csharp", out _));
            Assert.True(chat.Lsp.Ownership.TryGetSnapshot(csFile, out var snapBeforeDiag));
            Assert.True(snapBeforeDiag.EditorOpen);
            Assert.Equal(v2Text, snapBeforeDiag.LatestText);

            // 3. DiagnosticsAsync on new csharp-ls session (session 2) MUST resend textDocument/didOpen with v2Text before textDocument/diagnostic
            var diagRes = await chat.LspTools.DiagnosticsAsync(wsDir, "Buffer.cs");
            Assert.Equal("lsp", diagRes.Source);
            Assert.True(diagRes.BufferDirty);

            var csharpSessionsAfterDiag = pipeSupervisor.Sessions.Where(s => s.ServerName == "csharp-ls").ToList();
            Assert.Equal(2, csharpSessionsAfterDiag.Count);
            var session2Log = csharpSessionsAfterDiag[1];
            var diagIdx = session2Log.Events.FindIndex(e => e.Method == "textDocument/diagnostic" && e.Uri == uri);
            var openIdx = session2Log.Events.FindIndex(e => e.Method == "textDocument/didOpen" && e.Uri == uri && e.Version == 2 && e.Text == v2Text);
            Assert.True(openIdx >= 0);
            Assert.True(diagIdx > openIdx);

            // 4. Simulate session 2 crash/shutdown (without clearing OwnershipCoordinator), then call DidChangeAsync(v3) -> session 3 MUST send textDocument/didOpen(v3, v3Text), NEVER orphan didChange!
            Assert.True(chat.Lsp.TryGetActiveSession(wsDir, "csharp", out var activeSession2));
            await activeSession2.ShutdownAsync();
            Assert.Equal(LspSessionState.Closed, activeSession2.State);

            var chgV3Res = await chat.LspTools.DidChangeAsync(wsDir, new LspDidChangeRequest("Buffer.cs", v3Text, Version: 3));
            Assert.True(chgV3Res.Accepted);
            Assert.True(chgV3Res.DiagnosticsPending);

            var csharpSessionsAfterV3 = pipeSupervisor.Sessions.Where(s => s.ServerName == "csharp-ls").ToList();
            Assert.Equal(3, csharpSessionsAfterV3.Count);
            var session3Log = csharpSessionsAfterV3[2];
            Assert.True(await session3Log.WaitForEventAsync(
                e => e.Method == "textDocument/didOpen" && e.Uri == uri && e.Version == 3 && e.Text == v3Text,
                TimeSpan.FromSeconds(5)));
            Assert.DoesNotContain(session3Log.Events, e => e.Method == "textDocument/didChange");
            Assert.True(chat.Lsp.TryGetActiveSession(wsDir, "csharp", out var activeSession3));
            Assert.True(activeSession3.HasOpenedDocument(uri));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task Round3_P2_B_TrustWorkspaceHooksAsync_EmitsWorkspaceTrustChangedOnlyOnImplicitFirstTrust()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"wf_r3_p2_b_{Guid.NewGuid():N}");
        var wsDir = Path.Combine(tempRoot, "ws");
        var wfHooksDir = Path.Combine(wsDir, ".workfunny");
        Directory.CreateDirectory(wfHooksDir);

        var hooksPath = Path.Combine(wfHooksDir, "hooks.json");
        var hooksJson = """
            {
              "hooks": {
                "PreToolUse": [
                  {
                    "matcher": "*",
                    "hooks": [
                      { "type": "command", "command": "echo trusted-hook" }
                    ]
                  }
                ]
              }
            }
            """;
        await File.WriteAllTextAsync(hooksPath, hooksJson, Encoding.UTF8);
        var sha = HooksConfigLoader.ComputeCanonicalSha256(hooksJson);

        try
        {
            var store = new DpapiTokenStore(tempRoot);
            using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
            var cloud = new CloudApiClient(http, store);
            using var db = new AppDatabase(Path.Combine(tempRoot, "r3_p2_b.db"));
            using var chat = new SseChatService(cloud, db, mcp: new McpManager(Path.Combine(tempRoot, "mcp.json")), appDataRoot: tempRoot);

            var trustEvents = new List<WorkspaceTrustStatusDto>();
            chat.EventEmitted += evt =>
            {
                if (evt.Event == "workspace.trustChanged" && evt.Payload is WorkspaceTrustStatusDto dto)
                {
                    trustEvents.Add(dto);
                }
            };

            Assert.Null(db.GetWorkspaceTrust(wsDir));

            // First implicit trust via TrustWorkspaceHooksAsync emits workspace.trustChanged with IsTrusted == true
            await chat.TrustWorkspaceHooksAsync(new TrustWorkspaceHooksRequest(wsDir, hooksPath, sha));
            var emitted = Assert.Single(trustEvents);
            Assert.True(emitted.IsTrusted);
            Assert.Equal(PathKey.Normalize(wsDir), emitted.CanonicalPath);
            Assert.Equal("Trusted via hooks.trustWorkspace", emitted.Reason);

            // Second call when workspace trust record already exists must not emit duplicate trustChanged
            await chat.TrustWorkspaceHooksAsync(new TrustWorkspaceHooksRequest(wsDir, hooksPath, sha));
            Assert.Single(trustEvents);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task P1_2_AcquireDocumentLeaseAsync_RollsBackDiskRefCountOnDidOpenCancellation_AndDidCloseWorksNormally()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"wf_p1_2_lease_{Guid.NewGuid():N}");
        var wsDir = Path.Combine(tempRoot, "ws");
        Directory.CreateDirectory(wsDir);
        var csFile = Path.Combine(wsDir, "LeakCheck.cs");
        await File.WriteAllTextAsync(csFile, "public class LeakCheck { }\n", Encoding.UTF8);
        var fakeExe = Path.Combine(tempRoot, "mock-csharp-ls.exe");
        await File.WriteAllBytesAsync(fakeExe, [1, 2, 3, 4]);

        try
        {
            var supervisor = new BlockingWriteLspPipeSupervisor();
            var store = new DpapiTokenStore(tempRoot);
            using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
            var cloud = new CloudApiClient(http, store);
            using var db = new AppDatabase(Path.Combine(tempRoot, "p1_2.db"));
            using var chat = new SseChatService(
                cloud,
                db,
                mcp: new McpManager(Path.Combine(tempRoot, "mcp.json")),
                appDataRoot: tempRoot,
                lspProcessSupervisor: supervisor,
                lspTimeProvider: new FakeTimeProvider());

            chat.LspRegistry.Register(new LspServerDescriptor
            {
                Name = "csharp-ls",
                Version = "1.0.0",
                LanguageIds = ["csharp"],
                ExecutableRelativePath = "mock-csharp-ls.exe",
                ExplicitExecutablePath = fakeExe
            });

            db.SetWorkspaceTrust(wsDir, trusted: true, note: "trusted");
            await chat.OpenWorkspaceAsync(wsDir);

            var session = await chat.Lsp.StartServerAsync(wsDir, "csharp");
            Assert.Equal(LspSessionState.Ready, session.State);

            // Block writer loop and saturate the 256-slot outbound writer channel so didOpen blocks inside SendNotificationAsync.
            supervisor.PauseWrites();
            await session.SendNotificationAsync(
                "$/pauseAnchor",
                new InitializedParams(),
                LspJsonSerializerContext.Default.InitializedParams);
            Assert.True(await supervisor.WaitForBlockedWriteAsync(TimeSpan.FromSeconds(5)));

            for (var i = 0; i < 256; i++)
            {
                await session.SendNotificationAsync(
                    "$/fill",
                    new InitializedParams(),
                    LspJsonSerializerContext.Default.InitializedParams);
            }

            using var cts = new CancellationTokenSource();
            var diagTask = chat.LspTools.DiagnosticsAsync(wsDir, "LeakCheck.cs", ct: cts.Token);

            // Deterministically wait until AcquireOpen(DocumentOwner.Disk) has incremented DiskRefCount before cancelling didOpen send.
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                if (chat.Lsp.Ownership.TryGetSnapshot(csFile, out var inFlightSnap) && inFlightSnap.DiskRefCount > 0)
                {
                    break;
                }
                await Task.Delay(5);
            }
            Assert.True(chat.Lsp.Ownership.TryGetSnapshot(csFile, out var acquiredSnap) && acquiredSnap.DiskRefCount == 1);

            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => diagTask);

            // Counter-example invariant: DiskRefCount MUST roll back to 0 (no leak).
            if (chat.Lsp.Ownership.TryGetSnapshot(csFile, out var snapAfterCancel))
            {
                Assert.Equal(0, snapAfterCancel.DiskRefCount);
            }

            // Resume transport and verify Editor open + close triggers textDocument/didClose cleanly.
            supervisor.ResumeWrites();
            var uri = LspUri.FromPath(PathKey.Normalize(csFile));

            var openRes = await chat.LspTools.DidOpenAsync(wsDir, new LspDidOpenRequest("LeakCheck.cs", "csharp", "public class LeakCheck { }\n", Version: 1));
            Assert.True(openRes.Accepted);
            Assert.True(await supervisor.WaitForEventAsync("textDocument/didOpen", uri, TimeSpan.FromSeconds(5)));

            var closeRes = await chat.LspTools.DidCloseAsync(wsDir, new LspDidCloseRequest("LeakCheck.cs"));
            Assert.True(closeRes.Closed);
            Assert.Equal("none", closeRes.DocumentOwner);
            Assert.True(await supervisor.WaitForEventAsync("textDocument/didClose", uri, TimeSpan.FromSeconds(5)));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task P1_3_DidOpenAsync_RollsBackEditorOpenOnCancellationDuringInitAndSend_AllowingSubsequentDidOpen()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"wf_p1_3_didopen_{Guid.NewGuid():N}");
        var wsDir = Path.Combine(tempRoot, "ws");
        Directory.CreateDirectory(wsDir);
        var csFile = Path.Combine(wsDir, "OpenCancel.cs");
        await File.WriteAllTextAsync(csFile, "public class OpenCancel {}\n", Encoding.UTF8);
        var fakeExe = Path.Combine(tempRoot, "mock-csharp-ls.exe");
        await File.WriteAllBytesAsync(fakeExe, [1, 2, 3, 4]);

        try
        {
            // Part 1: Cancellation while TryGetReadySessionAsync is initializing
            var slowSupervisor = new PausingInitHubSupervisor();
            var store1 = new DpapiTokenStore(tempRoot);
            using var http1 = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
            var cloud1 = new CloudApiClient(http1, store1);
            using var db1 = new AppDatabase(Path.Combine(tempRoot, "p1_3_init.db"));
            using var chat1 = new SseChatService(
                cloud1,
                db1,
                mcp: new McpManager(Path.Combine(tempRoot, "mcp1.json")),
                appDataRoot: tempRoot,
                lspProcessSupervisor: slowSupervisor);

            chat1.LspRegistry.Register(new LspServerDescriptor
            {
                Name = "csharp-ls",
                Version = "1.0.0",
                LanguageIds = ["csharp"],
                ExecutableRelativePath = "mock-csharp-ls.exe",
                ExplicitExecutablePath = fakeExe
            });

            db1.SetWorkspaceTrust(wsDir, trusted: true, note: "trusted");
            await chat1.OpenWorkspaceAsync(wsDir);

            using var initCancelCts = new CancellationTokenSource();
            var didOpenInitTask = chat1.LspTools.DidOpenAsync(
                wsDir,
                new LspDidOpenRequest("OpenCancel.cs", "csharp", "public class OpenCancel {}\n", Version: 1),
                initCancelCts.Token);

            Assert.True(await slowSupervisor.WaitForInitializeReceivedAsync(TimeSpan.FromSeconds(5)));
            Assert.True(chat1.Lsp.Ownership.TryGetSnapshot(csFile, out var duringInitSnap) && duringInitSnap.EditorOpen);

            initCancelCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => didOpenInitTask);
            Assert.False(chat1.Lsp.Ownership.TryGetSnapshot(csFile, out var afterInitCancelSnap) && afterInitCancelSnap.EditorOpen);

            slowSupervisor.ReleaseInitializeResponse();
            var retryAfterInit = await chat1.LspTools.DidOpenAsync(
                wsDir,
                new LspDidOpenRequest("OpenCancel.cs", "csharp", "public class OpenCancel {}\n", Version: 1));
            Assert.True(retryAfterInit.Accepted);
            Assert.Equal("editor", retryAfterInit.DocumentOwner);

            // Part 2: Cancellation while sending textDocument/didOpen on a Ready session
            var writeSupervisor = new BlockingWriteLspPipeSupervisor();
            var store2 = new DpapiTokenStore(tempRoot);
            using var http2 = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
            var cloud2 = new CloudApiClient(http2, store2);
            using var db2 = new AppDatabase(Path.Combine(tempRoot, "p1_3_send.db"));
            using var chat2 = new SseChatService(
                cloud2,
                db2,
                mcp: new McpManager(Path.Combine(tempRoot, "mcp2.json")),
                appDataRoot: tempRoot,
                lspProcessSupervisor: writeSupervisor,
                lspTimeProvider: new FakeTimeProvider());

            chat2.LspRegistry.Register(new LspServerDescriptor
            {
                Name = "csharp-ls",
                Version = "1.0.0",
                LanguageIds = ["csharp"],
                ExecutableRelativePath = "mock-csharp-ls.exe",
                ExplicitExecutablePath = fakeExe
            });

            db2.SetWorkspaceTrust(wsDir, trusted: true, note: "trusted");
            await chat2.OpenWorkspaceAsync(wsDir);

            var session2 = await chat2.Lsp.StartServerAsync(wsDir, "csharp");
            writeSupervisor.PauseWrites();
            await session2.SendNotificationAsync(
                "$/pauseAnchor",
                new InitializedParams(),
                LspJsonSerializerContext.Default.InitializedParams);
            Assert.True(await writeSupervisor.WaitForBlockedWriteAsync(TimeSpan.FromSeconds(5)));

            for (var i = 0; i < 256; i++)
            {
                await session2.SendNotificationAsync(
                    "$/fill",
                    new InitializedParams(),
                    LspJsonSerializerContext.Default.InitializedParams);
            }

            using var sendCancelCts = new CancellationTokenSource();
            var didOpenSendTask = chat2.LspTools.DidOpenAsync(
                wsDir,
                new LspDidOpenRequest("OpenCancel.cs", "csharp", "public class OpenCancel {}\n", Version: 1),
                sendCancelCts.Token);

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                if (chat2.Lsp.Ownership.TryGetSnapshot(csFile, out var inFlightSnap) && inFlightSnap.EditorOpen)
                {
                    break;
                }
                await Task.Delay(5);
            }
            Assert.True(chat2.Lsp.Ownership.TryGetSnapshot(csFile, out var duringSendSnap) && duringSendSnap.EditorOpen);

            sendCancelCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => didOpenSendTask);
            Assert.False(chat2.Lsp.Ownership.TryGetSnapshot(csFile, out var afterSendCancelSnap) && afterSendCancelSnap.EditorOpen);

            writeSupervisor.ResumeWrites();
            var retryAfterSend = await chat2.LspTools.DidOpenAsync(
                wsDir,
                new LspDidOpenRequest("OpenCancel.cs", "csharp", "public class OpenCancel {}\n", Version: 1));
            Assert.True(retryAfterSend.Accepted);
            Assert.Equal("editor", retryAfterSend.DocumentOwner);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task P1_5_And_P2_2_ConcurrentDidOpenAndLeaseSendSingleDidOpen_AndPushDiagnosticsIncludesWorkspacePath()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"wf_p1_5_p2_2_{Guid.NewGuid():N}");
        var wsDir = Path.Combine(tempRoot, "ws");
        Directory.CreateDirectory(wsDir);
        var csFile = Path.Combine(wsDir, "Concurrent.cs");
        await File.WriteAllTextAsync(csFile, "public class Concurrent { public int X => 1; }\n", Encoding.UTF8);
        var fakeExe = Path.Combine(tempRoot, "mock-csharp-ls.exe");
        await File.WriteAllBytesAsync(fakeExe, [1, 2, 3, 4]);

        try
        {
            var pipeSupervisor = new RecordingLspPipeSupervisor();
            var store = new DpapiTokenStore(tempRoot);
            using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
            var cloud = new CloudApiClient(http, store);
            using var db = new AppDatabase(Path.Combine(tempRoot, "p1_5_p2_2.db"));
            using var chat = new SseChatService(
                cloud,
                db,
                mcp: new McpManager(Path.Combine(tempRoot, "mcp.json")),
                appDataRoot: tempRoot,
                lspProcessSupervisor: pipeSupervisor);

            chat.LspRegistry.Register(new LspServerDescriptor
            {
                Name = "csharp-ls",
                Version = "1.0.0",
                LanguageIds = ["csharp"],
                ExecutableRelativePath = "mock-csharp-ls.exe",
                ExplicitExecutablePath = fakeExe
            });

            db.SetWorkspaceTrust(wsDir, trusted: true, note: "trusted");
            await chat.OpenWorkspaceAsync(wsDir);
            await chat.Lsp.StartServerAsync(wsDir, "csharp");

            var uri = LspUri.FromPath(PathKey.Normalize(csFile));

            // 1. [P1-5] Concurrent DidOpenAsync + multiple DiagnosticsAsync + CompletionAsync on same (session, uri)
            var concurrentTasks = new List<Task>
            {
                chat.LspTools.DidOpenAsync(wsDir, new LspDidOpenRequest("Concurrent.cs", "csharp", "public class Concurrent { public int X => 1; }\n", Version: 1)),
                chat.LspTools.DiagnosticsAsync(wsDir, "Concurrent.cs"),
                chat.LspTools.DiagnosticsAsync(wsDir, "Concurrent.cs"),
                chat.LspTools.CompletionAsync(wsDir, new LspCompletionRequest("Concurrent.cs", 1, 5)),
                chat.LspTools.CompletionAsync(wsDir, new LspCompletionRequest("Concurrent.cs", 1, 5))
            };
            await Task.WhenAll(concurrentTasks);

            var sessionLog = Assert.Single(pipeSupervisor.Sessions);
            Assert.True(await sessionLog.WaitForEventAsync(e => e.Method == "textDocument/didOpen" && e.Uri == uri, TimeSpan.FromSeconds(5)));
            await Task.Delay(50);
            Assert.Equal(1, sessionLog.Events.Count(e => e.Method == "textDocument/didOpen" && e.Uri == uri));

            // 2. [P2-2] lsp.diagnostics push event MUST include WorkspacePath
            var diagTcs = new TaskCompletionSource<LspDiagnosticsResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            chat.EventEmitted += ev =>
            {
                if (ev.Event == "lsp.diagnostics" && ev.Payload is LspDiagnosticsResult res)
                {
                    diagTcs.TrySetResult(res);
                }
            };

            chat.Lsp.IngestPushDiagnostics(wsDir, new PublishDiagnosticsParams
            {
                Uri = uri,
                Version = 1,
                Diagnostics =
                [
                    new Diagnostic
                    {
                        Severity = DiagnosticSeverity.Error,
                        Message = "p2-2-diag",
                        Range = new LspRange(new Position(0, 0), new Position(0, 6))
                    }
                ]
            });

            var pushed = await diagTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("Concurrent.cs", pushed.Path);
            Assert.Equal(PathKey.Normalize(wsDir), pushed.WorkspacePath);
            Assert.Equal("lsp_push", pushed.Source);
            Assert.Equal(1, pushed.Summary.ErrorCount);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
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
        proc.WaitForExit(10_000);
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"mklink /J failed ({proc.ExitCode}).");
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

    private sealed class InMemoryCancelPipeSupervisor : IProcessSupervisor
    {
        private readonly TaskCompletionSource<bool> _slowCompletionStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _cancelObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool CancelObserved => _cancelObserved.Task.IsCompletedSuccessfully;

        public Task<bool> WaitForSlowCompletionStartedAsync(TimeSpan timeout)
            => _slowCompletionStarted.Task.WaitAsync(timeout);

        public Task<bool> WaitForCancelObservedAsync(TimeSpan timeout)
            => _cancelObserved.Task.WaitAsync(timeout);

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
                _slowCompletionStarted,
                _cancelObserved);
        }

        private sealed class PipeHandle : SupervisedProcessHandle
        {
            private readonly AnonymousPipeServerStream _clientStdin;
            private readonly AnonymousPipeClientStream _clientStdout;
            private readonly AnonymousPipeClientStream _clientStderr;
            private readonly AnonymousPipeClientStream _serverIn;
            private readonly AnonymousPipeServerStream _serverOut;
            private readonly AnonymousPipeServerStream _serverErr;
            private readonly TaskCompletionSource<bool> _slowStarted;
            private readonly TaskCompletionSource<bool> _cancelObserved;
            private readonly SemaphoreSlim _writeLock = new(1, 1);
            private readonly CancellationTokenSource _cts = new();
            private readonly Task _loop;
            private int _exited;
            private int _exitCode;

            public PipeHandle(
                string fileName,
                IReadOnlyList<string> args,
                AnonymousPipeServerStream clientStdin,
                AnonymousPipeClientStream clientStdout,
                AnonymousPipeClientStream clientStderr,
                AnonymousPipeClientStream serverIn,
                AnonymousPipeServerStream serverOut,
                AnonymousPipeServerStream serverErr,
                TaskCompletionSource<bool> slowStarted,
                TaskCompletionSource<bool> cancelObserved)
            {
                ResolvedFileName = fileName;
                ResolvedArguments = args;
                _clientStdin = clientStdin;
                _clientStdout = clientStdout;
                _clientStderr = clientStderr;
                _serverIn = serverIn;
                _serverOut = serverOut;
                _serverErr = serverErr;
                _slowStarted = slowStarted;
                _cancelObserved = cancelObserved;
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
                if (HasExited)
                {
                    exitCode = _exitCode;
                    return true;
                }
                exitCode = 0;
                return false;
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
                var shutdown = false;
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

                        if (msg.IsNotification)
                        {
                            if (msg.Method == "$/cancelRequest")
                            {
                                _cancelObserved.TrySetResult(true);
                            }
                            else if (msg.Method == "exit")
                            {
                                _exitCode = shutdown ? 0 : 1;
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
                                Capabilities = new ServerCapabilities
                                {
                                    PositionEncoding = "utf-16",
                                    CompletionProvider = new CompletionOptions()
                                },
                                ServerInfo = new LspServerInfo { Name = "MockCancelLsp", Version = "1.0.0" }
                            };
                            await SendResponseAsync(reqId, LspJsonSerializerContext.SerializeToElement(initRes, LspJsonSerializerContext.Default.InitializeResult)).ConfigureAwait(false);
                        }
                        else if (msg.Method == "shutdown")
                        {
                            shutdown = true;
                            await SendResponseAsync(reqId, null).ConfigureAwait(false);
                        }
                        else if (msg.Method == "textDocument/completion")
                        {
                            _slowStarted.TrySetResult(true);
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    await Task.Delay(5000, _cts.Token).ConfigureAwait(false);
                                    var list = new CompletionList { IsIncomplete = false, Items = [new CompletionItem { Label = "Late" }] };
                                    await SendResponseAsync(reqId, LspJsonSerializerContext.SerializeToElement(list, LspJsonSerializerContext.Default.CompletionList)).ConfigureAwait(false);
                                }
                                catch
                                {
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

    private sealed class RecordingLspPipeSupervisor : IProcessSupervisor
    {
        public sealed record RecordedEvent(string Method, string? Uri, int? Version, string? Text);

        public sealed class SessionLog(string serverName)
        {
            private readonly Lock _lock = new();
            private readonly List<RecordedEvent> _events = [];
            private readonly List<(Func<RecordedEvent, bool> Predicate, TaskCompletionSource<bool> Tcs)> _waiters = [];

            public string ServerName { get; } = serverName;

            public List<RecordedEvent> Events
            {
                get
                {
                    lock (_lock)
                    {
                        return [.. _events];
                    }
                }
            }

            public void Add(RecordedEvent evt)
            {
                lock (_lock)
                {
                    _events.Add(evt);
                    for (var i = _waiters.Count - 1; i >= 0; i--)
                    {
                        if (_waiters[i].Predicate(evt))
                        {
                            _waiters[i].Tcs.TrySetResult(true);
                            _waiters.RemoveAt(i);
                        }
                    }
                }
            }

            public async Task<bool> WaitForEventAsync(Func<RecordedEvent, bool> predicate, TimeSpan timeout)
            {
                TaskCompletionSource<bool> tcs;
                lock (_lock)
                {
                    if (_events.Any(predicate))
                    {
                        return true;
                    }
                    tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _waiters.Add((predicate, tcs));
                }

                try
                {
                    return await tcs.Task.WaitAsync(timeout).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    lock (_lock)
                    {
                        _waiters.RemoveAll(w => ReferenceEquals(w.Tcs, tcs));
                    }
                    return false;
                }
            }
        }

        private readonly Lock _sessionsLock = new();
        private readonly List<SessionLog> _sessions = [];

        public List<SessionLog> Sessions
        {
            get
            {
                lock (_sessionsLock)
                {
                    return [.. _sessions];
                }
            }
        }

        public SupervisedProcessHandle Start(ProcessLaunchSpec spec)
        {
            var serverName = spec.Arguments.Count > 0 && !string.IsNullOrWhiteSpace(spec.Arguments[0])
                ? spec.Arguments[0]
                : Path.GetFileNameWithoutExtension(spec.FileName);
            var log = new SessionLog(string.IsNullOrWhiteSpace(serverName) ? "mock" : serverName);
            lock (_sessionsLock)
            {
                _sessions.Add(log);
            }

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
                log);
        }

        private sealed class PipeHandle : SupervisedProcessHandle
        {
            private readonly AnonymousPipeServerStream _clientStdin;
            private readonly AnonymousPipeClientStream _clientStdout;
            private readonly AnonymousPipeClientStream _clientStderr;
            private readonly AnonymousPipeClientStream _serverIn;
            private readonly AnonymousPipeServerStream _serverOut;
            private readonly AnonymousPipeServerStream _serverErr;
            private readonly SessionLog _log;
            private readonly SemaphoreSlim _writeLock = new(1, 1);
            private readonly CancellationTokenSource _cts = new();
            private readonly Task _loop;
            private int _exited;
            private int _exitCode;

            public PipeHandle(
                string fileName,
                IReadOnlyList<string> args,
                AnonymousPipeServerStream clientStdin,
                AnonymousPipeClientStream clientStdout,
                AnonymousPipeClientStream clientStderr,
                AnonymousPipeClientStream serverIn,
                AnonymousPipeServerStream serverOut,
                AnonymousPipeServerStream serverErr,
                SessionLog log)
            {
                ResolvedFileName = fileName;
                ResolvedArguments = args;
                _clientStdin = clientStdin;
                _clientStdout = clientStdout;
                _clientStderr = clientStderr;
                _serverIn = serverIn;
                _serverOut = serverOut;
                _serverErr = serverErr;
                _log = log;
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
                if (HasExited)
                {
                    exitCode = _exitCode;
                    return true;
                }
                exitCode = 0;
                return false;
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
                var shutdown = false;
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

                        if (msg.IsNotification)
                        {
                            if (msg.Method == "textDocument/didOpen" && msg.Params.HasValue)
                            {
                                var p = msg.Params.Value.Deserialize(LspJsonSerializerContext.Default.DidOpenTextDocumentParams);
                                _log.Add(new RecordedEvent("textDocument/didOpen", p?.TextDocument.Uri, p?.TextDocument.Version, p?.TextDocument.Text));
                            }
                            else if (msg.Method == "textDocument/didChange" && msg.Params.HasValue)
                            {
                                var p = msg.Params.Value.Deserialize(LspJsonSerializerContext.Default.DidChangeTextDocumentParams);
                                var text = p?.ContentChanges is { Count: > 0 } ? p.ContentChanges[0].Text : null;
                                _log.Add(new RecordedEvent("textDocument/didChange", p?.TextDocument.Uri, p?.TextDocument.Version, text));
                            }
                            else if (msg.Method == "textDocument/didClose" && msg.Params.HasValue)
                            {
                                var p = msg.Params.Value.Deserialize(LspJsonSerializerContext.Default.DidCloseTextDocumentParams);
                                _log.Add(new RecordedEvent("textDocument/didClose", p?.TextDocument.Uri, null, null));
                            }
                            else if (msg.Method == "exit")
                            {
                                _exitCode = shutdown ? 0 : 1;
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
                                Capabilities = new ServerCapabilities
                                {
                                    PositionEncoding = "utf-16",
                                    HoverProvider = JsonDocument.Parse("true").RootElement.Clone(),
                                    DiagnosticProvider = JsonDocument.Parse("{\"interFileDependencies\":false,\"workspaceDiagnostics\":false}").RootElement.Clone()
                                },
                                ServerInfo = new LspServerInfo { Name = _log.ServerName, Version = "1.0.0" }
                            };
                            await SendResponseAsync(reqId, LspJsonSerializerContext.SerializeToElement(initRes, LspJsonSerializerContext.Default.InitializeResult)).ConfigureAwait(false);
                        }
                        else if (msg.Method == "shutdown")
                        {
                            shutdown = true;
                            await SendResponseAsync(reqId, null).ConfigureAwait(false);
                        }
                        else if (msg.Method == "textDocument/diagnostic" && msg.Params.HasValue)
                        {
                            var p = msg.Params.Value.Deserialize(LspJsonSerializerContext.Default.DocumentDiagnosticParams);
                            _log.Add(new RecordedEvent("textDocument/diagnostic", p?.TextDocument.Uri, null, null));
                            var report = new DocumentDiagnosticReport
                            {
                                Kind = "full",
                                ResultId = "diag-1",
                                Items = []
                            };
                            await SendResponseAsync(reqId, LspJsonSerializerContext.SerializeToElement(report, LspJsonSerializerContext.Default.DocumentDiagnosticReport)).ConfigureAwait(false);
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

    private sealed class PausingInitHubSupervisor : IProcessSupervisor
    {
        private readonly TaskCompletionSource<bool> _initReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseInit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool> WaitForInitializeReceivedAsync(TimeSpan timeout)
            => _initReceived.Task.WaitAsync(timeout);

        public void ReleaseInitializeResponse()
            => _releaseInit.TrySetResult(true);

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
                _initReceived,
                _releaseInit);
        }

        private sealed class PipeHandle : SupervisedProcessHandle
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

            public PipeHandle(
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
                _cts.Dispose();
            }

            private async Task RunAsync()
            {
                try
                {
                    while (!_cts.IsCancellationRequested)
                    {
                        var frame = await LspMessageFraming.ReadFrameAsync(_serverIn, _cts.Token).ConfigureAwait(false);
                        if (frame is null) break;
                        var msg = JsonSerializer.Deserialize(frame, LspJsonSerializerContext.Default.JsonRpcMessage);
                        if (msg is null || !msg.IsRequest || !msg.Id.HasValue) continue;
                        if (msg.Method == "initialize")
                        {
                            _initReceived.TrySetResult(true);
                            await _releaseInit.Task.WaitAsync(_cts.Token).ConfigureAwait(false);
                            var initRes = new InitializeResult
                            {
                                Capabilities = new ServerCapabilities { PositionEncoding = "utf-16" },
                                ServerInfo = new LspServerInfo { Name = "SlowInitMock", Version = "1.0.0" }
                            };
                            var resp = new JsonRpcResponse
                            {
                                Id = msg.Id.Value,
                                Result = LspJsonSerializerContext.SerializeToElement(initRes, LspJsonSerializerContext.Default.InitializeResult)
                            };
                            var bytes = JsonSerializer.SerializeToUtf8Bytes(resp, LspJsonSerializerContext.Default.JsonRpcResponse);
                            await LspMessageFraming.WriteFrameAsync(_serverOut, bytes, _cts.Token).ConfigureAwait(false);
                        }
                        else
                        {
                            var resp = new JsonRpcResponse { Id = msg.Id.Value, Result = null };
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

    private sealed class BlockingWriteLspPipeSupervisor : IProcessSupervisor
    {
        private readonly Lock _eventsLock = new();
        private readonly List<(string Method, string? Uri)> _events = [];
        private readonly List<(string Method, string? Uri, TaskCompletionSource<bool> Tcs)> _waiters = [];
        private volatile bool _pauseWrites;
        private TaskCompletionSource<bool> _blockedWriteStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource<bool> _resumeWrites = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void PauseWrites()
        {
            _blockedWriteStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _resumeWrites = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pauseWrites = true;
        }

        public void ResumeWrites()
        {
            _pauseWrites = false;
            _resumeWrites.TrySetResult(true);
        }

        public Task<bool> WaitForBlockedWriteAsync(TimeSpan timeout)
            => _blockedWriteStarted.Task.WaitAsync(timeout);

        public async Task<bool> WaitForEventAsync(string method, string? uri, TimeSpan timeout)
        {
            TaskCompletionSource<bool> tcs;
            lock (_eventsLock)
            {
                if (_events.Any(e => e.Method == method && e.Uri == uri))
                {
                    return true;
                }
                tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((method, uri, tcs));
            }

            try
            {
                return await tcs.Task.WaitAsync(timeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                lock (_eventsLock)
                {
                    _waiters.RemoveAll(w => ReferenceEquals(w.Tcs, tcs));
                }
                return false;
            }
        }

        private void RecordEvent(string method, string? uri)
        {
            lock (_eventsLock)
            {
                _events.Add((method, uri));
                for (var i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (_waiters[i].Method == method && _waiters[i].Uri == uri)
                    {
                        _waiters[i].Tcs.TrySetResult(true);
                        _waiters.RemoveAt(i);
                    }
                }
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
                this);
        }

        private sealed class PausableWriteStream(
            Stream inner,
            BlockingWriteLspPipeSupervisor owner,
            CancellationToken lifetimeToken) : Stream
        {
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() => inner.Flush();
            public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count)
                => inner.Write(buffer, offset, count);

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
                => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (owner._pauseWrites)
                {
                    owner._blockedWriteStarted.TrySetResult(true);
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetimeToken);
                    await owner._resumeWrites.Task.WaitAsync(linked.Token).ConfigureAwait(false);
                }
                await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    owner._resumeWrites.TrySetCanceled();
                    inner.Dispose();
                }
                base.Dispose(disposing);
            }
        }

        private sealed class PipeHandle : SupervisedProcessHandle
        {
            private readonly PausableWriteStream _clientStdin;
            private readonly AnonymousPipeClientStream _clientStdout;
            private readonly AnonymousPipeClientStream _clientStderr;
            private readonly AnonymousPipeClientStream _serverIn;
            private readonly AnonymousPipeServerStream _serverOut;
            private readonly AnonymousPipeServerStream _serverErr;
            private readonly BlockingWriteLspPipeSupervisor _owner;
            private readonly SemaphoreSlim _writeLock = new(1, 1);
            private readonly CancellationTokenSource _cts = new();
            private readonly Task _loop;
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
                BlockingWriteLspPipeSupervisor owner)
            {
                ResolvedFileName = fileName;
                ResolvedArguments = args;
                _owner = owner;
                _clientStdin = new PausableWriteStream(clientStdin, owner, _cts.Token);
                _clientStdout = clientStdout;
                _clientStderr = clientStderr;
                _serverIn = serverIn;
                _serverOut = serverOut;
                _serverErr = serverErr;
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
                _owner._resumeWrites.TrySetCanceled();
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
                        if (frame is null) break;
                        var msg = JsonSerializer.Deserialize(frame, LspJsonSerializerContext.Default.JsonRpcMessage);
                        if (msg is null) continue;

                        if (msg.IsNotification)
                        {
                            if (msg.Method == "textDocument/didOpen" && msg.Params.HasValue)
                            {
                                var p = msg.Params.Value.Deserialize(LspJsonSerializerContext.Default.DidOpenTextDocumentParams);
                                _owner.RecordEvent("textDocument/didOpen", p?.TextDocument.Uri);
                            }
                            else if (msg.Method == "textDocument/didClose" && msg.Params.HasValue)
                            {
                                var p = msg.Params.Value.Deserialize(LspJsonSerializerContext.Default.DidCloseTextDocumentParams);
                                _owner.RecordEvent("textDocument/didClose", p?.TextDocument.Uri);
                            }
                            else if (msg.Method == "exit")
                            {
                                break;
                            }
                            continue;
                        }

                        if (!msg.IsRequest || !msg.Id.HasValue || msg.Method is null) continue;

                        if (msg.Method == "initialize")
                        {
                            var initRes = new InitializeResult
                            {
                                Capabilities = new ServerCapabilities { PositionEncoding = "utf-16" },
                                ServerInfo = new LspServerInfo { Name = "BlockingWriteMock", Version = "1.0.0" }
                            };
                            await SendResponseAsync(msg.Id.Value, LspJsonSerializerContext.SerializeToElement(initRes, LspJsonSerializerContext.Default.InitializeResult)).ConfigureAwait(false);
                        }
                        else
                        {
                            await SendResponseAsync(msg.Id.Value, null).ConfigureAwait(false);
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

    /// <summary>
    /// Deterministic <see cref="TimeProvider"/> for LSP integration tests so paused-write saturation tests
    /// do not race against the 5s wall-clock <see cref="LspServiceOptions.WriteTimeout"/> under heavy load.
    /// </summary>
    private sealed class FakeTimeProvider : TimeProvider
    {
        private readonly Lock _sync = new();
        private readonly List<FakeTimer> _timers = [];
        private DateTimeOffset _utcNow;

        public FakeTimeProvider(DateTimeOffset? initialUtcNow = null)
        {
            _utcNow = initialUtcNow ?? new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);
        }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_sync)
            {
                return _utcNow;
            }
        }

        public override long GetTimestamp()
        {
            lock (_sync)
            {
                return _utcNow.UtcTicks;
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

            var timer = new FakeTimer(this, callback, state);
            lock (_sync)
            {
                _timers.Add(timer);
                timer.SetScheduleLocked(_utcNow, dueTime, period);
            }

            if (dueTime == TimeSpan.Zero)
            {
                Advance(TimeSpan.Zero);
            }

            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(delta, TimeSpan.Zero);

            List<(FakeTimer Timer, TimerCallback Callback, object? State)> due = [];
            lock (_sync)
            {
                _utcNow = _utcNow.Add(delta);
                foreach (var timer in _timers)
                {
                    if (timer.IsDisposed || timer.DueAt is not { } dueAt || dueAt > _utcNow)
                    {
                        continue;
                    }

                    due.Add((timer, timer.Callback, timer.State));
                    timer.DueAt = timer.Period != Timeout.InfiniteTimeSpan && timer.Period > TimeSpan.Zero
                        ? _utcNow + timer.Period
                        : null;
                }
            }

            foreach (var (timer, callback, state) in due)
            {
                if (!timer.IsDisposed)
                {
                    callback(state);
                }
            }
        }

        private sealed class FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            private volatile bool _disposed;
            public TimerCallback Callback { get; } = callback;
            public object? State { get; } = state;
            public DateTimeOffset? DueAt { get; set; }
            public TimeSpan Period { get; private set; } = Timeout.InfiniteTimeSpan;
            public bool IsDisposed => _disposed;

            public void SetScheduleLocked(DateTimeOffset now, TimeSpan dueTime, TimeSpan period)
            {
                Period = period;
                DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : now + dueTime;
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (dueTime != Timeout.InfiniteTimeSpan && dueTime < TimeSpan.Zero)
                {
                    throw new ArgumentOutOfRangeException(nameof(dueTime));
                }

                if (period != Timeout.InfiniteTimeSpan && period < TimeSpan.Zero)
                {
                    throw new ArgumentOutOfRangeException(nameof(period));
                }

                lock (owner._sync)
                {
                    if (_disposed)
                    {
                        return false;
                    }

                    SetScheduleLocked(owner._utcNow, dueTime, period);
                    return true;
                }
            }

            public void Dispose()
            {
                lock (owner._sync)
                {
                    _disposed = true;
                    DueAt = null;
                    owner._timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
