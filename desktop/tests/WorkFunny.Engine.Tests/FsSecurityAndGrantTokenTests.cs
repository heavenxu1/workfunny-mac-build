using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Diagnostics;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Memory;
using WorkFunny.Engine.Rpc;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Tests;

public sealed class FsSecurityAndGrantTokenTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"wf_fs_grant_test_{Guid.NewGuid():N}");
    private readonly string _workspaceDir;
    private readonly string _siblingDir;
    private readonly string _userProfileDir;
    private readonly string _windowsDir;
    private readonly SafePathResolverOptions _pathOptions;
    private readonly SafePathResolver _resolver;

    public FsSecurityAndGrantTokenTests()
    {
        Directory.CreateDirectory(_tempRoot);
        _workspaceDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "workspace")).FullName;
        _siblingDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "sibling")).FullName;
        _userProfileDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "profile")).FullName;
        _windowsDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "Windows")).FullName;

        _pathOptions = new SafePathResolverOptions
        {
            UserProfileDir = _userProfileDir,
            AppDataDir = Directory.CreateDirectory(Path.Combine(_userProfileDir, "AppData", "Roaming")).FullName,
            LocalAppDataDir = Directory.CreateDirectory(Path.Combine(_userProfileDir, "AppData", "Local")).FullName,
            WindowsDir = _windowsDir,
            DesktopDir = Directory.CreateDirectory(Path.Combine(_userProfileDir, "Desktop")).FullName,
            DownloadsDir = Directory.CreateDirectory(Path.Combine(_userProfileDir, "Downloads")).FullName,
            DocumentsDir = Directory.CreateDirectory(Path.Combine(_userProfileDir, "Documents")).FullName
        };

        _resolver = new SafePathResolver(_pathOptions);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_tempRoot))
        {
            return;
        }

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(_tempRoot, "*", SearchOption.AllDirectories).Reverse())
            {
                var info = new DirectoryInfo(dir);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    info.Delete(recursive: false);
                }
            }
        }
        catch
        {
            // Best-effort cleanup of test junctions.
        }

        try
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Best-effort cleanup of temp root.
        }
    }

    [Fact]
    public void CounterExample1_PathOutsideWorkspaceWithoutGrantToken_ThrowsUnauthorizedAccess()
    {
        using var service = new FileGrantTokenService(_resolver);

        var siblingFile = Path.Combine(_siblingDir, "outside.txt");
        File.WriteAllText(siblingFile, "external");

        var systemHosts = Path.Combine(_windowsDir, "System32", "drivers", "etc", "hosts");
        Directory.CreateDirectory(Path.GetDirectoryName(systemHosts)!);
        File.WriteAllText(systemHosts, "127.0.0.1 localhost");

        // Absolute sibling path without token
        Assert.Throws<UnauthorizedAccessException>(() =>
            service.ValidateAndResolveAccess(siblingFile, _workspaceDir, grantToken: null, "conn-A", isWrite: false, out _));

        // Relative traversal escaping workspace without token
        Assert.Throws<UnauthorizedAccessException>(() =>
            service.ValidateAndResolveAccess("../sibling/outside.txt", _workspaceDir, grantToken: null, "conn-A", isWrite: true, out _));

        // Windows system path without token
        Assert.Throws<UnauthorizedAccessException>(() =>
            service.ValidateAndResolveAccess(systemHosts, _workspaceDir, grantToken: null, "conn-A", isWrite: false, out _));

        // Junction inside workspace pointing to sibling directory must NOT bypass workspace closure
        var escapeLink = Path.Combine(_workspaceDir, "escape_link");
        CreateDirectoryLinkOrJunction(escapeLink, _siblingDir);
        Assert.Throws<UnauthorizedAccessException>(() =>
            service.ValidateAndResolveAccess(Path.Combine(escapeLink, "outside.txt"), _workspaceDir, grantToken: null, "conn-A", isWrite: false, out _));

        // Missing workspaceRoot or empty rawPath without token
        Assert.Throws<UnauthorizedAccessException>(() =>
            service.ValidateAndResolveAccess("src/app.cs", workspaceRoot: null, grantToken: null, "conn-A", isWrite: false, out _));
        Assert.Throws<UnauthorizedAccessException>(() =>
            service.ValidateAndResolveAccess(null, _workspaceDir, grantToken: null, "conn-A", isWrite: false, out _));
    }

    [Fact]
    public void CounterExample2_L0ForbiddenPaths_CannotBeIssuedOrAttachedEvenViaGrantToken()
    {
        using var service = new FileGrantTokenService(_resolver);
        var registry = new SessionReadPathRegistry(_resolver);

        var sshDir = Directory.CreateDirectory(Path.Combine(_userProfileDir, ".ssh")).FullName;
        var idRsa = Path.Combine(sshDir, "id_rsa");
        File.WriteAllText(idRsa, "PRIVATE-KEY");

        var awsKey = Path.Combine(Directory.CreateDirectory(Path.Combine(_userProfileDir, ".aws")).FullName, "credentials");
        File.WriteAllText(awsKey, "AWS_SECRET");

        var dotEnv = Path.Combine(_workspaceDir, ".env");
        File.WriteAllText(dotEnv, "API_KEY=secret");

        var winHosts = Path.Combine(_windowsDir, "System32", "drivers", "etc", "hosts");
        Directory.CreateDirectory(Path.GetDirectoryName(winHosts)!);
        File.WriteAllText(winHosts, "127.0.0.1 localhost");

        var linkToSsh = Path.Combine(_siblingDir, "ssh_alias");
        CreateDirectoryLinkOrJunction(linkToSsh, sshDir);

        foreach (var l0Path in new[] { idRsa, awsKey, dotEnv, winHosts, Path.Combine(linkToSsh, "id_rsa") })
        {
            Assert.Throws<UnauthorizedAccessException>(() =>
                service.IssueToken(l0Path, FileGrantTokenService.AccessReadOnly, "conn-A"));
            Assert.Throws<UnauthorizedAccessException>(() =>
                service.IssueToken(l0Path, FileGrantTokenService.AccessWriteOnce, "conn-A"));
        }

        // Defense-in-depth: even if an L0 path were directly added to TurnSecurityContext, CheckAccess MUST still deny it.
        var secCtx = new TurnSecurityContext();
        secCtx.AddSessionAllowedReadPath(idRsa);
        Assert.Equal(PermissionDecision.Denied, _resolver.CheckAccess(idRsa, _workspaceDir, isWrite: false, secCtx).Decision);
        Assert.Equal(PermissionDecision.Denied, _resolver.CheckAccess(idRsa, _workspaceDir, isWrite: true, secCtx).Decision);

        // Unresolvable/empty paths cannot be attached via SessionReadPathRegistry either.
        Assert.Throws<UnauthorizedAccessException>(() =>
            registry.AttachFromGrantToken("sess-1", "non-existent-token", "conn-A", service));
    }

    [Fact]
    public void CounterExample3_GrantToken_EnforcesConnectionBindingExpiryAccessModePathMatchAndSingleWriteUse()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        using var service = new FileGrantTokenService(_resolver, clock);

        var fileA = Path.Combine(_siblingDir, "fileA.txt");
        var fileB = Path.Combine(_siblingDir, "fileB.txt");
        File.WriteAllText(fileA, "A");
        File.WriteAllText(fileB, "B");

        // 1. Bound to conn-A, rejected for conn-B
        var readTokenA = service.IssueToken(fileA, FileGrantTokenService.AccessReadOnly, "conn-A", TimeSpan.FromMinutes(10));
        Assert.Throws<UnauthorizedAccessException>(() =>
            service.ValidateAndResolveAccess(fileA, _workspaceDir, readTokenA.Token, "conn-B", isWrite: false, out _));

        // 2. read_only token rejected for isWrite: true
        Assert.Throws<UnauthorizedAccessException>(() =>
            service.ValidateAndResolveAccess(fileA, _workspaceDir, readTokenA.Token, "conn-A", isWrite: true, out _));

        // 3. Token for fileA rejected when rawPath is fileB
        Assert.Throws<UnauthorizedAccessException>(() =>
            service.ValidateAndResolveAccess(fileB, _workspaceDir, readTokenA.Token, "conn-A", isWrite: false, out _));

        // 4. Expired token rejected
        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Throws<UnauthorizedAccessException>(() =>
            service.ValidateAndResolveAccess(fileA, _workspaceDir, readTokenA.Token, "conn-A", isWrite: false, out _));

        // 5. write_once token consumed atomically on first write, rejected on second write
        var writeTokenA = service.IssueToken(fileA, FileGrantTokenService.AccessWriteOnce, "conn-A", TimeSpan.FromMinutes(10));
        service.ValidateAndResolveAccess(fileA, _workspaceDir, writeTokenA.Token, "conn-A", isWrite: true, out var canonicalWrite);
        Assert.Equal(Path.GetFullPath(fileA), canonicalWrite, ignoreCase: OperatingSystem.IsWindows());

        Assert.Throws<UnauthorizedAccessException>(() =>
            service.ValidateAndResolveAccess(fileA, _workspaceDir, writeTokenA.Token, "conn-A", isWrite: true, out _));

        // 6. RevokeConnection clears all tokens bound to that connection
        var t1 = service.IssueToken(fileA, FileGrantTokenService.AccessReadOnly, "conn-A");
        var t2 = service.IssueToken(fileB, FileGrantTokenService.AccessReadOnly, "conn-B");
        Assert.Equal(1, service.RevokeConnection("conn-A"));
        Assert.Throws<UnauthorizedAccessException>(() =>
            service.ValidateAndResolveAccess(fileA, _workspaceDir, t1.Token, "conn-A", isWrite: false, out _));
        service.ValidateAndResolveAccess(fileB, _workspaceDir, t2.Token, "conn-B", isWrite: false, out _);

        // 7. Invalid arguments rejected on IssueToken
        Assert.Throws<ArgumentException>(() => service.IssueToken(fileA, "read_write", "conn-A"));
        Assert.Throws<ArgumentException>(() => service.IssueToken(fileA, FileGrantTokenService.AccessReadOnly, " "));

        // 8. Dispose clears all remaining tokens
        service.Dispose();
        Assert.Equal(0, service.ActiveTokenCount);
        Assert.Throws<UnauthorizedAccessException>(() =>
            service.ValidateAndResolveAccess(fileB, _workspaceDir, t2.Token, "conn-B", isWrite: false, out _));
        Assert.Throws<ObjectDisposedException>(() =>
            service.IssueToken(fileA, FileGrantTokenService.AccessReadOnly, "conn-A"));
    }

    [Fact]
    public void CounterExample4_SessionAllowedReadPaths_AllowsReadOnly_NeverAllowsWriteOrSiblingFiles()
    {
        using var service = new FileGrantTokenService(_resolver);
        var registry = new SessionReadPathRegistry(_resolver);

        var attachedFile = Path.Combine(_siblingDir, "reference.md");
        var unattachedSibling = Path.Combine(_siblingDir, "other.md");
        File.WriteAllText(attachedFile, "# Spec");
        File.WriteAllText(unattachedSibling, "# Other");

        var grant = service.IssueToken(attachedFile, FileGrantTokenService.AccessReadOnly, "conn-main");
        var attachResult = registry.AttachFromGrantToken("session-42", grant.Token, "conn-main", service);

        Assert.Equal(Path.GetFullPath(attachedFile), attachResult.CanonicalPath, ignoreCase: OperatingSystem.IsWindows());
        Assert.Equal("session-42", attachResult.SessionId);
        Assert.True(attachResult.ReadOnlyAttached);

        var secCtx = new TurnSecurityContext();
        registry.ApplyToTurnContext("session-42", secCtx);
        Assert.Single(secCtx.SessionAllowedReadPaths);

        // Read is allowed via SafePathResolver.CheckAccess
        var readCheck = _resolver.CheckAccess(attachedFile, _workspaceDir, isWrite: false, secCtx, PermissionModes.Default);
        Assert.Equal(PermissionDecision.Allowed, readCheck.Decision);
        Assert.False(readCheck.AuthorizedByGesture);
        Assert.Equal("Allowed by session-attached read-only external file path.", readCheck.Reason);

        // Write is NEVER allowed via SessionAllowedReadPaths (NeedsConfirmation in Default/AutoExecute, Denied in DontAsk/ReadOnly)
        Assert.Equal(PermissionDecision.NeedsConfirmation,
            _resolver.CheckAccess(attachedFile, _workspaceDir, isWrite: true, secCtx, PermissionModes.Default).Decision);
        Assert.Equal(PermissionDecision.NeedsConfirmation,
            _resolver.CheckAccess(attachedFile, _workspaceDir, isWrite: true, secCtx, PermissionModes.AutoExecute).Decision);
        Assert.Equal(PermissionDecision.Denied,
            _resolver.CheckAccess(attachedFile, _workspaceDir, isWrite: true, secCtx, PermissionModes.DontAsk).Decision);
        Assert.Equal(PermissionDecision.Denied,
            _resolver.CheckAccess(attachedFile, _workspaceDir, isWrite: true, secCtx, PermissionModes.ReadOnly).Decision);

        // Unattached sibling file in same external folder is NOT allowed
        Assert.Equal(PermissionDecision.NeedsConfirmation,
            _resolver.CheckAccess(unattachedSibling, _workspaceDir, isWrite: false, secCtx, PermissionModes.Default).Decision);
        Assert.Equal(PermissionDecision.Denied,
            _resolver.CheckAccess(unattachedSibling, _workspaceDir, isWrite: false, secCtx, PermissionModes.DontAsk).Decision);

        // Also verify end-to-end through PermissionPolicyEngine
        var policyEngine = new PermissionPolicyEngine(new PermissionPolicyEngineOptions
        {
            WorkspaceRoot = _workspaceDir,
            UserGlobalPolicyPath = Path.Combine(_userProfileDir, "AppData", "Roaming", "WorkFunny", "permissions.json"),
            PathResolverOptions = _pathOptions
        });
        Assert.Equal(PermissionDecision.Allowed,
            policyEngine.EvaluateFileAccess(attachedFile, isWrite: false, PermissionModes.Default, _workspaceDir, secCtx).Decision);
        Assert.Equal(PermissionDecision.NeedsConfirmation,
            policyEngine.EvaluateFileAccess(attachedFile, isWrite: true, PermissionModes.Default, _workspaceDir, secCtx).Decision);
        Assert.Equal(PermissionDecision.Denied,
            policyEngine.EvaluateFileAccess(attachedFile, isWrite: true, PermissionModes.DontAsk, _workspaceDir, secCtx).Decision);
    }

    [Fact]
    public void PositiveTests_WorkspaceRelativeAndInternalSymlink_TokenLifecycleAndRegistryClearSession()
    {
        using var service = new FileGrantTokenService(_resolver);
        var registry = new SessionReadPathRegistry(_resolver);

        // 1. Workspace-internal relative path
        var srcDir = Directory.CreateDirectory(Path.Combine(_workspaceDir, "src")).FullName;
        var insideFile = Path.Combine(srcDir, "program.cs");
        File.WriteAllText(insideFile, "// code");

        service.ValidateAndResolveAccess("src/program.cs", _workspaceDir, grantToken: null, "conn-A", isWrite: true, out var relResolved);
        Assert.Equal(Path.GetFullPath(insideFile), relResolved, ignoreCase: OperatingSystem.IsWindows());

        // 2. Symlink/junction inside workspace pointing to another directory INSIDE workspace is allowed
        var internalTargetDir = Directory.CreateDirectory(Path.Combine(_workspaceDir, "shared")).FullName;
        var sharedDoc = Path.Combine(internalTargetDir, "readme.md");
        File.WriteAllText(sharedDoc, "# readme");
        var internalLink = Path.Combine(_workspaceDir, "docs_link");
        CreateDirectoryLinkOrJunction(internalLink, internalTargetDir);

        service.ValidateAndResolveAccess(Path.Combine(internalLink, "readme.md"), _workspaceDir, grantToken: null, "conn-A", isWrite: false, out var linkResolved);
        Assert.Equal(Path.GetFullPath(sharedDoc), linkResolved, ignoreCase: OperatingSystem.IsWindows());

        // 3. Valid read_only token works with rawPath=null and exact rawPath, multiple times
        var extFile = Path.Combine(_siblingDir, "data.csv");
        File.WriteAllText(extFile, "a,b\n1,2");
        var readGrant = service.IssueToken(extFile, FileGrantTokenService.AccessReadOnly, "conn-1");
        Assert.Equal(64, readGrant.Token.Length); // 256-bit hex

        service.ValidateAndResolveAccess(null, _workspaceDir, readGrant.Token, "conn-1", isWrite: false, out var r1);
        service.ValidateAndResolveAccess(extFile, null, readGrant.Token, "conn-1", isWrite: false, out var r2);
        Assert.Equal(readGrant.CanonicalPath, r1);
        Assert.Equal(readGrant.CanonicalPath, r2);

        // 4. write_once token can be pre-read, then written once atomically
        var writeGrant = service.IssueToken(extFile, FileGrantTokenService.AccessWriteOnce, "conn-1");
        service.ValidateAndResolveAccess(extFile, null, writeGrant.Token, "conn-1", isWrite: false, out _);
        service.ValidateAndResolveAccess(extFile, null, writeGrant.Token, "conn-1", isWrite: true, out var w1);
        Assert.Equal(writeGrant.CanonicalPath, w1);
        Assert.Throws<UnauthorizedAccessException>(() =>
            service.ValidateAndResolveAccess(extFile, null, writeGrant.Token, "conn-1", isWrite: true, out _));

        // 5. SessionReadPathRegistry deduplicates and ClearSession isolates sessions
        registry.AttachFromGrantToken("sess-A", readGrant.Token, "conn-1", service);
        registry.AttachFromGrantToken("sess-A", readGrant.Token, "conn-1", service);
        Assert.Single(registry.GetAllowedReadPaths("sess-A"));
        Assert.Empty(registry.GetAllowedReadPaths("sess-B"));

        registry.ClearSession("sess-A");
        Assert.Empty(registry.GetAllowedReadPaths("sess-A"));

        // 6. DTO positional compatibility preserved
        var listReq = new FsListDirRequest("src");
        var readReq = new FsReadFileRequest("src/program.cs", 1, 100);
        var saveReq = new FsSaveFileRequest("src/program.cs", "content");
        var undoReq = new FsUndoRequest("src/program.cs");
        Assert.Null(listReq.GrantToken);
        Assert.Null(readReq.GrantToken);
        Assert.Null(saveReq.GrantToken);
        Assert.Null(undoReq.GrantToken);
    }

    [Fact]
    public async Task ConcurrentWriteOnceConsumption_AllowsExactlyOneWinner()
    {
        using var service = new FileGrantTokenService(_resolver);
        var extFile = Path.Combine(_siblingDir, "concurrent.txt");
        File.WriteAllText(extFile, "init");

        var writeGrant = service.IssueToken(extFile, FileGrantTokenService.AccessWriteOnce, "conn-race");
        var successCount = 0;
        var failCount = 0;

        var tasks = Enumerable.Range(0, 12).Select(idx => Task.Run(() =>
        {
            _ = idx;
            try
            {
                service.ValidateAndResolveAccess(extFile, null, writeGrant.Token, "conn-race", isWrite: true, out _);
                Interlocked.Increment(ref successCount);
            }
            catch (UnauthorizedAccessException)
            {
                Interlocked.Increment(ref failCount);
            }
        }));

        await Task.WhenAll(tasks);
        Assert.Equal(1, successCount);
        Assert.Equal(11, failCount);
    }

    [Fact]
    public async Task EndToEnd_RpcDispatcherAndAgentLoop_EnforcesWorkspaceClosure_GrantToken_AndSessionAllowedReadPaths()
    {
        var store = new DpapiTokenStore(Directory.CreateDirectory(Path.Combine(_tempRoot, "dpapi")).FullName);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-fs-e2e", new AuthUserDto("u_fs", "fs@test.local", "FS", "personal", "org_fs")));
        var db = new AppDatabase(Path.Combine(_tempRoot, "fs_e2e.db"));

        var step = 0;
        using var http = new HttpClient(new StubHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":200,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""", Encoding.UTF8, "application/json")
                };
            }
            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var body = await req.Content!.ReadAsStringAsync(ct);
                var currentStep = Interlocked.Increment(ref step);
                var externalPath = Path.Combine(_siblingDir, "attached-note.txt").Replace("\\", "\\\\");
                if (currentStep == 1)
                {
                    return SseTool("c_read_ext", "read_file", $$"""{"path":"{{externalPath}}"}""");
                }
                if (currentStep == 2)
                {
                    Assert.Contains("EXTERNAL_SECRET_READ_OK", body);
                    return SseTool("c_write_ext", "write_file", $$"""{"path":"{{externalPath}}","content":"hacked"}""");
                }
                return SseText("Done reading external file; write was blocked.");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var cloudApi = new CloudApiClient(http, store);
        using var chat = new SseChatService(cloudApi, db, mcp: new McpManager(Path.Combine(_tempRoot, "mcp.json")), appDataRoot: _tempRoot);
        var ws = chat.OpenWorkspace(_workspaceDir);
        var dispatcher = new RpcDispatcher(store, cloudApi, chat, http, logger: new LocalDiagnosticLogger(Path.Combine(_tempRoot, "logs")));

        var outsideFile = Path.Combine(_siblingDir, "attached-note.txt");
        await File.WriteAllTextAsync(outsideFile, "EXTERNAL_SECRET_READ_OK");

        // 1. Direct fs.readFile / fs.saveFile / fs.listDir on outside path without grantToken -> PERMISSION_DENIED
        var deniedRead = await dispatcher.DispatchAsync(
            new RpcRequest("req", "r1", "fs.readFile", JsonSerializer.SerializeToElement(new FsReadFileRequest(outsideFile), RpcJsonOptions.Default)),
            RpcExecutionContext.Main("conn-main"));
        Assert.False(deniedRead.Ok);
        Assert.Equal("PERMISSION_DENIED", deniedRead.Error?.Code);

        var deniedSave = await dispatcher.DispatchAsync(
            new RpcRequest("req", "r2", "fs.saveFile", JsonSerializer.SerializeToElement(new FsSaveFileRequest(outsideFile, "tamper"), RpcJsonOptions.Default)),
            RpcExecutionContext.Main("conn-main"));
        Assert.False(deniedSave.Ok);
        Assert.Equal("PERMISSION_DENIED", deniedSave.Error?.Code);
        Assert.Equal("EXTERNAL_SECRET_READ_OK", await File.ReadAllTextAsync(outsideFile));

        var deniedList = await dispatcher.DispatchAsync(
            new RpcRequest("req", "r3", "fs.listDir", JsonSerializer.SerializeToElement(new FsListDirRequest(_siblingDir), RpcJsonOptions.Default)),
            RpcExecutionContext.Main("conn-main"));
        Assert.False(deniedList.Ok);
        Assert.Equal("PERMISSION_DENIED", deniedList.Error?.Code);

        // 2. Host issues read_only grantToken bound to conn-main; cross-connection fails, matching connection succeeds
        var grant = chat.GrantTokens.IssueToken(outsideFile, FileGrantTokenService.AccessReadOnly, "conn-main");
        var wrongConnRead = await dispatcher.DispatchAsync(
            new RpcRequest("req", "r4", "fs.readFile", JsonSerializer.SerializeToElement(new FsReadFileRequest(outsideFile, GrantToken: grant.Token), RpcJsonOptions.Default)),
            RpcExecutionContext.Main("conn-other"));
        Assert.False(wrongConnRead.Ok);
        Assert.Equal("PERMISSION_DENIED", wrongConnRead.Error?.Code);

        var okRead = await dispatcher.DispatchAsync(
            new RpcRequest("req", "r5", "fs.readFile", JsonSerializer.SerializeToElement(new FsReadFileRequest(outsideFile, GrantToken: grant.Token), RpcJsonOptions.Default)),
            RpcExecutionContext.Main("conn-main"));
        Assert.True(okRead.Ok);

        // 3. Attach external file to session via chat.attachExternalFile -> Agent read_file allowed, write_file denied in DontAsk mode
        var session = chat.CreateSession(new ChatCreateSessionRequest("External Ref", WorkspaceId: ws.Id));
        var attachResp = await dispatcher.DispatchAsync(
            new RpcRequest("req", "r6", "chat.attachExternalFile", JsonSerializer.SerializeToElement(new AttachExternalFileRequest(grant.Token, session.Id), RpcJsonOptions.Default)),
            RpcExecutionContext.Main("conn-main"));
        Assert.True(attachResp.Ok);

        var acc = chat.StartSend(new ChatSendRequest(session.Id, "gpt-5-mini", "Read attached file then try writing it", WorkspaceId: ws.Id, PermissionMode: PermissionModes.DontAsk));
        await chat.GetActiveTurnTask(acc.SessionId)!;

        var traces = chat.GetTraces(session.Id);
        var readTrace = Assert.Single(traces, t => t.ToolName == "read_file");
        Assert.Equal("completed", readTrace.Status);
        var writeTrace = Assert.Single(traces, t => t.ToolName == "write_file");
        Assert.Equal("denied", writeTrace.Status);
        Assert.Equal("EXTERNAL_SECRET_READ_OK", await File.ReadAllTextAsync(outsideFile));
    }

    [Fact]
    public async Task RpcDispatcher_EnforcesClosureOnFindFilesListDirUndoSnapshotOpenSwitchWorkspaceOcrAndKnowledge()
    {
        var store = new DpapiTokenStore(Directory.CreateDirectory(Path.Combine(_tempRoot, "dpapi2")).FullName);
        var db = new AppDatabase(Path.Combine(_tempRoot, "fs_rpc_all.db"));
        using var http = new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
        var cloudApi = new CloudApiClient(http, store);
        var fileTools = new WorkspaceFileTools(db, _resolver);
        var knowledge = new KnowledgeService(db, pathResolver: _resolver);
        using var chat = new SseChatService(cloudApi, db, fileTools: fileTools, mcp: new McpManager(Path.Combine(_tempRoot, "mcp2.json")), appDataRoot: _tempRoot);
        chat.OpenWorkspace(_workspaceDir);
        var dispatcher = new RpcDispatcher(store, cloudApi, chat, http, logger: new LocalDiagnosticLogger(Path.Combine(_tempRoot, "logs")));

        // Setup workspace files, L0 secret inside workspace (.env), and escaping junction inside workspace -> _siblingDir
        await File.WriteAllTextAsync(Path.Combine(_workspaceDir, "keep.md"), "# Safe Workspace Doc\nTokenXYZ");
        await File.WriteAllTextAsync(Path.Combine(_workspaceDir, ".env"), "SECRET_ENV=123");
        var escapedDir = Directory.CreateDirectory(Path.Combine(_siblingDir, "escaped_target")).FullName;
        await File.WriteAllTextAsync(Path.Combine(escapedDir, "leak.md"), "# External Secret\nEscapedSecretABC");
        var escapeLink = Path.Combine(_workspaceDir, "escape_junction");
        CreateDirectoryLinkOrJunction(escapeLink, escapedDir);

        // 1. fs.listDir & fs.findFiles must filter out L0 (.env) and escaping junction targets
        var listResp = await dispatcher.DispatchAsync(new RpcRequest("req", "l1", "fs.listDir"), RpcExecutionContext.Main("conn-1"));
        Assert.True(listResp.Ok);
        var listRes = Assert.IsType<FsListDirResult>(listResp.Data);
        Assert.Contains(listRes.Entries, e => e.Name == "keep.md");
        Assert.DoesNotContain(listRes.Entries, e => e.Name == ".env");
        Assert.DoesNotContain(listRes.Entries, e => e.Name == "escape_junction");

        var findResp = await dispatcher.DispatchAsync(new RpcRequest("req", "f1", "fs.findFiles"), RpcExecutionContext.Main("conn-1"));
        Assert.True(findResp.Ok);
        var findRes = Assert.IsType<FsFindFilesResult>(findResp.Data);
        Assert.Contains("keep.md", findRes.Files);
        Assert.DoesNotContain(".env", findRes.Files);
        Assert.DoesNotContain(findRes.Files, f => f.Contains("leak.md", StringComparison.OrdinalIgnoreCase));

        // 2. KnowledgeService.IndexFolder & RpcDispatcher knowledge.indexFolder must reject outside folder & skip escaping junctions
        var outsideKnowledge = await dispatcher.DispatchAsync(
            new RpcRequest("req", "k1", "knowledge.indexFolder", JsonSerializer.SerializeToElement(new KnowledgeIndexFolderRequest(_siblingDir), RpcJsonOptions.Default)),
            RpcExecutionContext.Main("conn-1"));
        Assert.False(outsideKnowledge.Ok);
        Assert.Equal("PERMISSION_DENIED", outsideKnowledge.Error?.Code);

        var safeIdx = await knowledge.IndexFolderAsync(_workspaceDir, "ws_safe");
        Assert.Equal(1, safeIdx.IndexedCount);
        var docs = db.ListKnowledgeDocs();
        Assert.Contains(docs, d => d.Title == "keep.md");
        Assert.DoesNotContain(docs, d => d.Title == "leak.md");

        var rpcIdxNull = await dispatcher.DispatchAsync(
            new RpcRequest("req", "k2", "knowledge.indexFolder"),
            RpcExecutionContext.Main("conn-1"));
        Assert.True(rpcIdxNull.Ok);

        // 3. fs.undo & fs.undoSnapshot reject outside paths / external snapshots
        var outsideTarget = Path.Combine(_siblingDir, "outside-undo.txt");
        await File.WriteAllTextAsync(outsideTarget, "orig");
        var deniedUndo = await dispatcher.DispatchAsync(
            new RpcRequest("req", "u1", "fs.undo", JsonSerializer.SerializeToElement(new FsUndoRequest(outsideTarget), RpcJsonOptions.Default)),
            RpcExecutionContext.Main("conn-1"));
        Assert.False(deniedUndo.Ok);
        Assert.Equal("PERMISSION_DENIED", deniedUndo.Error?.Code);

        var extSnapId = db.SaveFileSnapshot(_workspaceDir, outsideTarget, "../sibling/outside-undo.txt", "write_file", true, "orig"u8.ToArray());
        var deniedUndoSnap = await dispatcher.DispatchAsync(
            new RpcRequest("req", "u2", "fs.undoSnapshot", JsonSerializer.SerializeToElement(new FsUndoSnapshotRequest(extSnapId), RpcJsonOptions.Default)),
            RpcExecutionContext.Main("conn-1"));
        Assert.False(deniedUndoSnap.Ok);
        Assert.Equal("PERMISSION_DENIED", deniedUndoSnap.Error?.Code);

        // 4. fs.openWorkspace rejects L0 forbidden path (C:\Windows), and fs.switchWorkspace rejects L0 workspace persisted in DB
        var deniedOpenWs = await dispatcher.DispatchAsync(
            new RpcRequest("req", "w1", "fs.openWorkspace", JsonSerializer.SerializeToElement(new FsOpenWorkspaceRequest(Environment.GetFolderPath(Environment.SpecialFolder.Windows)), RpcJsonOptions.Default)),
            RpcExecutionContext.Main("conn-1"));
        Assert.False(deniedOpenWs.Ok);
        Assert.Equal("PERMISSION_DENIED", deniedOpenWs.Error?.Code);

        var sshPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        var injectedWs = db.UpsertWorkspace(sshPath);
        var deniedSwitchWs = await dispatcher.DispatchAsync(
            new RpcRequest("req", "w2", "fs.switchWorkspace", JsonSerializer.SerializeToElement(new FsSwitchWorkspaceRequest(injectedWs.Id), RpcJsonOptions.Default)),
            RpcExecutionContext.Main("conn-1"));
        Assert.False(deniedSwitchWs.Ok);
        Assert.Equal("PERMISSION_DENIED", deniedSwitchWs.Error?.Code);

        // 5. ocr.recognize rejects outside file path without workspace closure
        var outsideImg = Path.Combine(_siblingDir, "secret.png");
        await File.WriteAllBytesAsync(outsideImg, [0x89, 0x50, 0x4E, 0x47]);
        var deniedOcr = await dispatcher.DispatchAsync(
            new RpcRequest("req", "o1", "ocr.recognize", JsonSerializer.SerializeToElement(new OcrRecognizeRequest(Path: outsideImg), RpcJsonOptions.Default)),
            RpcExecutionContext.Main("conn-1"));
        Assert.False(deniedOcr.Ok);
        Assert.Equal("PERMISSION_DENIED", deniedOcr.Error?.Code);
    }

    [Fact]
    public async Task WorkspacelessTemporarySession_AttachExternalFile_AllowsAgentReadFileWithoutNullWorkspaceCrash()
    {
        var store = new DpapiTokenStore(Directory.CreateDirectory(Path.Combine(_tempRoot, "dpapi_nows")).FullName);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-nows", new AuthUserDto("u_nows", "nows@test.local", "NoWs", "personal", "org_nows")));
        var db = new AppDatabase(Path.Combine(_tempRoot, "fs_nows.db"));

        var externalFile = Path.Combine(_siblingDir, "quickask-ref.txt");
        await File.WriteAllTextAsync(externalFile, "WORKSPACELESS_EXTERNAL_READ_OK");

        var step = 0;
        using var http = new HttpClient(new StubHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":200,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""", Encoding.UTF8, "application/json")
                };
            }
            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var body = await req.Content!.ReadAsStringAsync(ct);
                var currentStep = Interlocked.Increment(ref step);
                var escapedPath = externalFile.Replace("\\", "\\\\");
                if (currentStep == 1)
                {
                    return SseTool("c_nows_read", "read_file", $$"""{"path":"{{escapedPath}}"}""");
                }
                if (currentStep == 2)
                {
                    Assert.Contains("WORKSPACELESS_EXTERNAL_READ_OK", body);
                    return SseTool("c_nows_write", "write_file", $$"""{"path":"{{escapedPath}}","content":"overwrite"}""");
                }
                return SseText("Read ok without workspace; write denied.");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var cloudApi = new CloudApiClient(http, store);
        using var chat = new SseChatService(cloudApi, db, mcp: new McpManager(Path.Combine(_tempRoot, "mcp_nows.json")), appDataRoot: _tempRoot);
        // Intentionally DO NOT open any workspace! Create a temporary workspace-less session.
        var dispatcher = new RpcDispatcher(store, cloudApi, chat, http, logger: new LocalDiagnosticLogger(Path.Combine(_tempRoot, "logs")));
        var session = chat.CreateSession(new ChatCreateSessionRequest("QuickAsk Temp", Temporary: true));
        Assert.Null(chat.ActiveWorkspacePath);
        Assert.Null(session.WorkspaceId);

        var grant = chat.GrantTokens.IssueToken(externalFile, FileGrantTokenService.AccessReadOnly, "conn-qa");
        var attachResp = await dispatcher.DispatchAsync(
            new RpcRequest("req", "a1", "chat.attachExternalFile", JsonSerializer.SerializeToElement(new AttachExternalFileRequest(grant.Token, session.Id), RpcJsonOptions.Default)),
            RpcExecutionContext.QuickAsk("conn-qa"));
        Assert.True(attachResp.Ok);

        var acc = chat.StartSend(new ChatSendRequest(session.Id, "gpt-5-mini", "Read attached file", PermissionMode: PermissionModes.DontAsk));
        await chat.GetActiveTurnTask(acc.SessionId)!;

        var traces = chat.GetTraces(session.Id);
        var readTrace = Assert.Single(traces, t => t.ToolName == "read_file");
        Assert.Equal("completed", readTrace.Status);
        var writeTrace = Assert.Single(traces, t => t.ToolName == "write_file");
        Assert.Equal("denied", writeTrace.Status);
        Assert.Equal("WORKSPACELESS_EXTERNAL_READ_OK", await File.ReadAllTextAsync(externalFile));
    }

    [Fact]
    public async Task ExternalGrant_ListDir_WithActiveWorkspace_ReturnsGrantedDirectoryChildren()
    {
        var store = new DpapiTokenStore(Directory.CreateDirectory(Path.Combine(_tempRoot, "dpapi_listdir")).FullName);
        var db = new AppDatabase(Path.Combine(_tempRoot, "fs_listdir.db"));
        using var http = new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
        var cloudApi = new CloudApiClient(http, store);
        using var chat = new SseChatService(cloudApi, db, mcp: new McpManager(Path.Combine(_tempRoot, "mcp_listdir.json")), appDataRoot: _tempRoot);
        chat.OpenWorkspace(_workspaceDir);
        var dispatcher = new RpcDispatcher(store, cloudApi, chat, http, logger: new LocalDiagnosticLogger(Path.Combine(_tempRoot, "logs")));

        var grantedChild = Path.Combine(_siblingDir, "child-visible.txt");
        await File.WriteAllTextAsync(grantedChild, "hello");

        var grant = chat.GrantTokens.IssueToken(_siblingDir, FileGrantTokenService.AccessReadOnly, "conn-list");
        var listResp = await dispatcher.DispatchAsync(
            new RpcRequest("req", "l1", "fs.listDir", JsonSerializer.SerializeToElement(new FsListDirRequest(_siblingDir, GrantToken: grant.Token), RpcJsonOptions.Default)),
            RpcExecutionContext.Main("conn-list"));
        Assert.True(listResp.Ok);
        var listResult = Assert.IsType<FsListDirResult>(listResp.Data);
        Assert.Contains(listResult.Entries, e => string.Equals(e.Name, "child-visible.txt", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task WorkspacelessTemporarySession_OfficeAndOcrTools_DoNotThrowArgumentNullOnNullWorkspace()
    {
        var store = new DpapiTokenStore(Directory.CreateDirectory(Path.Combine(_tempRoot, "dpapi_nows_office")).FullName);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-nows2", new AuthUserDto("u_nows2", "nows2@test.local", "NoWs2", "personal", "org_nows2")));
        var db = new AppDatabase(Path.Combine(_tempRoot, "fs_nows_office.db"));

        var externalMissingImage = Path.Combine(_siblingDir, "missing-scan.png");
        var externalDocx = Path.Combine(_siblingDir, "bad.docx");
        await File.WriteAllTextAsync(externalDocx, "not-a-zip-docx");

        var step = 0;
        using var http = new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
        var http2 = new HttpClient(new StubHandler((req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":200,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""", Encoding.UTF8, "application/json")
                });
            }
            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var currentStep = Interlocked.Increment(ref step);
                if (currentStep == 1)
                {
                    return Task.FromResult(SseTool("c_nows_office", "office_read", $$"""{"path":"{{externalDocx.Replace("\\", "\\\\")}}"}"""));
                }
                if (currentStep == 2)
                {
                    return Task.FromResult(SseTool("c_nows_ocr", "ocr_recognize", $$"""{"path":"{{externalMissingImage.Replace("\\", "\\\\")}}"}"""));
                }
                return Task.FromResult(SseText("Handled without ArgumentNullException."));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }));

        try
        {
            var cloudApi = new CloudApiClient(http2, store);
            using var chat = new SseChatService(cloudApi, db, mcp: new McpManager(Path.Combine(_tempRoot, "mcp_nows_office.json")), appDataRoot: _tempRoot);
            var dispatcher = new RpcDispatcher(store, cloudApi, chat, http2, logger: new LocalDiagnosticLogger(Path.Combine(_tempRoot, "logs")));
            var session = chat.CreateSession(new ChatCreateSessionRequest("QuickAsk Office", Temporary: true));
            Assert.Null(chat.ActiveWorkspacePath);

            var grantDocx = chat.GrantTokens.IssueToken(externalDocx, FileGrantTokenService.AccessReadOnly, "conn-qa2");
            var attachDocx = await dispatcher.DispatchAsync(
                new RpcRequest("req", "a_docx", "chat.attachExternalFile", JsonSerializer.SerializeToElement(new AttachExternalFileRequest(grantDocx.Token, session.Id), RpcJsonOptions.Default)),
                RpcExecutionContext.QuickAsk("conn-qa2"));
            Assert.True(attachDocx.Ok);

            var grantImg = chat.GrantTokens.IssueToken(externalMissingImage, FileGrantTokenService.AccessReadOnly, "conn-qa2");
            var attachImg = await dispatcher.DispatchAsync(
                new RpcRequest("req", "a_img", "chat.attachExternalFile", JsonSerializer.SerializeToElement(new AttachExternalFileRequest(grantImg.Token, session.Id), RpcJsonOptions.Default)),
                RpcExecutionContext.QuickAsk("conn-qa2"));
            Assert.True(attachImg.Ok);

            var acc = chat.StartSend(new ChatSendRequest(session.Id, "gpt-5-mini", "Inspect office and ocr", PermissionMode: PermissionModes.DontAsk));
            await chat.GetActiveTurnTask(acc.SessionId)!;

            var traces = chat.GetTraces(session.Id);
            var officeTrace = Assert.Single(traces, t => t.ToolName == "office_read");
            Assert.DoesNotContain("Value cannot be null", officeTrace.ResultJson ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            var ocrTrace = Assert.Single(traces, t => t.ToolName == "ocr_recognize");
            Assert.DoesNotContain("Value cannot be null", ocrTrace.ResultJson ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            http2.Dispose();
        }
    }

    private static HttpResponseMessage SseTool(string callId, string name, string argsJson)
    {
        var payload = new
        {
            choices = new[]
            {
                new
                {
                    delta = new
                    {
                        tool_calls = new[]
                        {
                            new { index = 0, id = callId, type = "function", function = new { name, arguments = argsJson } }
                        }
                    },
                    finish_reason = "tool_calls"
                }
            }
        };
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"data: {JsonSerializer.Serialize(payload)}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
        };
    }

    private static HttpResponseMessage SseText(string text)
    {
        var payload = new { choices = new[] { new { delta = new { content = text }, finish_reason = "stop" } } };
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"data: {JsonSerializer.Serialize(payload)}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
        };
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => fn(request, cancellationToken);
    }

    private static void CreateDirectoryLinkOrJunction(string linkPath, string targetPath)
    {
        if (OperatingSystem.IsWindows())
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi)!;
            proc.WaitForExit();
            if (proc.ExitCode == 0 && Directory.Exists(linkPath))
            {
                return;
            }
        }

        Directory.CreateSymbolicLink(linkPath, targetPath);
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow += delta;
    }
}
