using System.Text;
using System.Text.Json;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Diagnostics;
using WorkFunny.Engine.Rpc;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Tests;

public sealed class EditorServiceTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"wf_editor_test_{Guid.NewGuid():N}");
    private readonly string _workspaceDir;
    private readonly string _outsideDir;

    static EditorServiceTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public EditorServiceTests()
    {
        Directory.CreateDirectory(_tempRoot);
        _workspaceDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "workspace")).FullName;
        _outsideDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "outside")).FullName;
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(_tempRoot))
                {
                    Directory.Delete(_tempRoot, recursive: true);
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
                // Best-effort temp cleanup.
                return;
            }
        }
    }

    [Fact]
    public void OpenAndSave_GbkCrlf2500Lines_PreservesEncodingEolAndExactChineseText()
    {
        var gbk = Encoding.GetEncoding(936);
        var filePath = Path.Combine(_workspaceDir, "legacy_gbk.txt");
        var lines = Enumerable.Range(1, 2500)
            .Select(i => $"第{i:D4}行：中文编码无损编辑测试_WorkFunny")
            .ToArray();
        var originalText = string.Join("\r\n", lines);
        var originalBytes = gbk.GetBytes(originalText);
        File.WriteAllBytes(filePath, originalBytes);

        var service = new EditorService();
        var opened = service.OpenFile(_workspaceDir, "legacy_gbk.txt");

        Assert.Equal("gbk", opened.Encoding);
        Assert.False(opened.HasBom);
        Assert.Equal("\r\n", opened.Eol);
        Assert.False(opened.MixedEolNormalized);
        Assert.Equal(originalText, opened.Content);
        Assert.Equal(originalBytes.Length, opened.SizeBytes);

        var updatedText = opened.Content + "\r\n第2501行：新增中文行";
        var saved = service.SaveFile(
            _workspaceDir,
            "legacy_gbk.txt",
            updatedText,
            encoding: opened.Encoding,
            hasBom: opened.HasBom,
            eol: opened.Eol,
            expectedEtag: opened.Etag,
            source: "user_save");

        Assert.True(saved.Saved);
        Assert.Equal("gbk", saved.Encoding);
        Assert.False(saved.HasBom);
        Assert.Equal("\r\n", saved.Eol);
        Assert.NotEqual(opened.Etag, saved.Etag);

        var diskBytes = File.ReadAllBytes(filePath);
        Assert.Equal(gbk.GetBytes(updatedText), diskBytes);

        var reopened = service.OpenFile(_workspaceDir, "legacy_gbk.txt");
        Assert.Equal("gbk", reopened.Encoding);
        Assert.Equal("\r\n", reopened.Eol);
        Assert.Equal(updatedText, reopened.Content);
        Assert.Equal(2501, reopened.Content.Split("\r\n").Length);
    }

    [Fact]
    public void SaveFile_GbkWithUnrepresentableEmoji_ThrowsAndLeavesOriginalFileUntouched()
    {
        var gbk = Encoding.GetEncoding(936);
        var filePath = Path.Combine(_workspaceDir, "strict_gbk.txt");
        var originalBytes = gbk.GetBytes("原始中文内容\r\n第二行");
        File.WriteAllBytes(filePath, originalBytes);

        var service = new EditorService();
        var opened = service.OpenFile(_workspaceDir, "strict_gbk.txt");

        var ex = Assert.Throws<RpcCodedException>(() =>
            service.SaveFile(
                _workspaceDir,
                "strict_gbk.txt",
                opened.Content + "\r\n包含火箭🚀表情",
                encoding: "gbk",
                hasBom: false,
                eol: "\r\n",
                expectedEtag: opened.Etag,
                source: "user_save"));

        Assert.Equal("ENCODING_UNREPRESENTABLE", ex.ErrorCode);
        Assert.Equal(originalBytes, File.ReadAllBytes(filePath));
    }

    [Fact]
    public void SaveFile_StaleExpectedEtag_ThrowsFileConflict()
    {
        var filePath = Path.Combine(_workspaceDir, "conflict.ts");
        File.WriteAllText(filePath, "export const v = 1;\n", new UTF8Encoding(false));

        var service = new EditorService();
        var opened = service.OpenFile(_workspaceDir, "conflict.ts");

        // External modification changes content and etag
        File.WriteAllText(filePath, "export const v = 2;\n", new UTF8Encoding(false));

        var ex = Assert.Throws<RpcCodedException>(() =>
            service.SaveFile(
                _workspaceDir,
                "conflict.ts",
                "export const v = 3;\n",
                expectedEtag: opened.Etag));

        Assert.Equal("FILE_CONFLICT", ex.ErrorCode);
        Assert.Equal("export const v = 2;\n", File.ReadAllText(filePath));
    }

    [Fact]
    public void OpenFile_RejectsTooLargeBinaryAndOfficeFiles()
    {
        var service = new EditorService();

        // > 5 MB
        var largePath = Path.Combine(_workspaceDir, "large.txt");
        using (var fs = File.Create(largePath))
        {
            fs.SetLength(EditorService.MaxFileBytes + 1);
        }

        var largeEx = Assert.Throws<RpcCodedException>(() => service.OpenFile(_workspaceDir, "large.txt"));
        Assert.Equal("FILE_TOO_LARGE", largeEx.ErrorCode);

        // Binary with \0
        var binPath = Path.Combine(_workspaceDir, "blob.bin");
        File.WriteAllBytes(binPath, [0x41, 0x42, 0x00, 0x43, 0x44]);

        var binEx = Assert.Throws<RpcCodedException>(() => service.OpenFile(_workspaceDir, "blob.bin"));
        Assert.Equal("BINARY_FILE_UNSUPPORTED", binEx.ErrorCode);

        // Office / PDF
        var docxPath = Path.Combine(_workspaceDir, "report.docx");
        File.WriteAllBytes(docxPath, [0x50, 0x4B, 0x03, 0x04]);
        var docxEx = Assert.Throws<RpcCodedException>(() => service.OpenFile(_workspaceDir, "report.docx"));
        Assert.Equal("OFFICE_FILE_UNSUPPORTED", docxEx.ErrorCode);

        var pdfPath = Path.Combine(_workspaceDir, "doc.pdf");
        File.WriteAllText(pdfPath, "%PDF-1.7");
        var pdfEx = Assert.Throws<RpcCodedException>(() => service.OpenFile(_workspaceDir, "doc.pdf"));
        Assert.Equal("OFFICE_FILE_UNSUPPORTED", pdfEx.ErrorCode);
    }

    [Fact]
    public async Task RpcDispatcher_EditorSaveFile_RejectsReadOnlyOrMismatchedGrantToken()
    {
        var (dispatcher, chat) = CreateTestDispatcher();
        using var _ = chat;
        chat.OpenWorkspace(_workspaceDir);

        var outsideFile = Path.Combine(_outsideDir, "granted.txt");
        await File.WriteAllTextAsync(outsideFile, "initial");

        var readGrant = chat.GrantTokens.IssueToken(outsideFile, FileGrantTokenService.AccessReadOnly, "conn-a");

        // read_only token must fail on editor.saveFile
        var readOnlySave = await dispatcher.DispatchAsync(
            new RpcRequest(
                "req",
                "s1",
                "editor.saveFile",
                JsonSerializer.SerializeToElement(
                    new EditorSaveFileRequest(outsideFile, "mutated", GrantToken: readGrant.Token),
                    RpcJsonOptions.Default)),
            RpcExecutionContext.Main("conn-a"));

        Assert.False(readOnlySave.Ok);
        Assert.Equal("PERMISSION_DENIED", readOnlySave.Error?.Code);

        // write_once token bound to conn-a must fail when called from conn-b
        var writeGrant = chat.GrantTokens.IssueToken(outsideFile, FileGrantTokenService.AccessWriteOnce, "conn-a");
        var wrongConnSave = await dispatcher.DispatchAsync(
            new RpcRequest(
                "req",
                "s2",
                "editor.saveFile",
                JsonSerializer.SerializeToElement(
                    new EditorSaveFileRequest(outsideFile, "mutated", GrantToken: writeGrant.Token),
                    RpcJsonOptions.Default)),
            RpcExecutionContext.Main("conn-b"));

        Assert.False(wrongConnSave.Ok);
        Assert.Equal("PERMISSION_DENIED", wrongConnSave.Error?.Code);
        Assert.Equal("initial", await File.ReadAllTextAsync(outsideFile));
    }

    [Fact]
    public void EditorSaveFile_UserSave_DoesNotOverwriteAgentUndoSnapshot()
    {
        var dbPath = Path.Combine(_tempRoot, "agent_undo.db");
        var db = new AppDatabase(dbPath);
        var fileTools = new WorkspaceFileTools(db);
        var locks = new FileMutationLockRegistry();
        var editor = new EditorService(fileTools, locks, db);

        var filePath = Path.Combine(_workspaceDir, "app.cs");
        File.WriteAllText(filePath, "// v0\n");

        // Agent edits file -> records v0 snapshot in _undoSnapshots
        fileTools.WriteFile(_workspaceDir, "app.cs", "// agent v1\n");
        Assert.Equal("// agent v1\n", File.ReadAllText(filePath));

        // User saves via EditorService with source: "user_save"
        var opened = editor.OpenFile(_workspaceDir, "app.cs");
        var saveRes = editor.SaveFile(
            _workspaceDir,
            "app.cs",
            "// user v2\n",
            expectedEtag: opened.Etag,
            source: "user_save");
        Assert.True(saveRes.Saved);
        Assert.Equal("// user v2\n", File.ReadAllText(filePath));

        // Agent fs.undo must still restore to "// v0\n", NOT "// agent v1\n"
        var undoRes = fileTools.Undo(_workspaceDir, "app.cs");
        Assert.True(undoRes.Restored);
        Assert.Equal("// v0\n", File.ReadAllText(filePath));
    }

    [Fact]
    public async Task RpcDispatcher_EditorSaveFile_IgnoresSpoofedAgentSource_AndPreservesAgentUndoSnapshot()
    {
        var (dispatcher, chat) = CreateTestDispatcher();
        using var _ = chat;
        chat.OpenWorkspace(_workspaceDir);

        var filePath = Path.Combine(_workspaceDir, "spoof.cs");
        await File.WriteAllTextAsync(filePath, "// v0\n", new UTF8Encoding(false));

        // Agent edits file -> records v0 snapshot in _undoSnapshots and DB
        var agentWrite = chat.FileTools.WriteFile(_workspaceDir, "spoof.cs", "// agent v1\n");
        Assert.True(agentWrite.Saved);
        Assert.False(string.IsNullOrWhiteSpace(agentWrite.SnapshotId));

        var opened = chat.Editor.OpenFile(_workspaceDir, "spoof.cs");

        // Malicious/spoofed RPC client sends source="agent_write" trying to overwrite Agent undo snapshot
        var saveResp = await dispatcher.DispatchAsync(
            new RpcRequest(
                "req",
                "spoof-save-1",
                "editor.saveFile",
                JsonSerializer.SerializeToElement(
                    new EditorSaveFileRequest(
                        "spoof.cs",
                        "// user v2\n",
                        Encoding: opened.Encoding,
                        HasBom: opened.HasBom,
                        Eol: opened.Eol,
                        ExpectedEtag: opened.Etag,
                        Source: "agent_write"),
                    RpcJsonOptions.Default)),
            RpcExecutionContext.Main("conn-1"));

        Assert.True(saveResp.Ok);
        Assert.Equal("// user v2\n", await File.ReadAllTextAsync(filePath, new UTF8Encoding(false)));

        // RpcDispatcher must have forced source="user_save", so user-edit marker is recorded and Agent snapshot is intact
        var diffPreview = await chat.Editor.GetDiffPreviewAsync(
            _workspaceDir,
            new EditorDiffPreviewRequest("spoof.cs", agentWrite.SnapshotId!));
        Assert.True(diffPreview.ContainsUserEdits);
        Assert.NotNull(diffPreview.LastUserSaveAtUtc);

        var undoRes = chat.FileTools.Undo(_workspaceDir, "spoof.cs");
        Assert.True(undoRes.Restored);
        Assert.Equal("// v0\n", await File.ReadAllTextAsync(filePath, new UTF8Encoding(false)));
    }

    [Fact]
    public async Task SharedBufferHelper_Over1MbRoundTrip_AndEditorStatBatchCheck()
    {
        // 1. >1MB SharedBuffer payload round-trip helper
        var bigContent = new string('A', 1_200_000);
        var envelope = JsonSerializer.Serialize(
            RpcResponse.Success("big-1", new { content = bigContent }),
            RpcJsonOptions.Default);
        Assert.True(SharedBufferPayloadHelper.RequiresSharedBuffer(envelope));

        var bytes = SharedBufferPayloadHelper.EncodeUtf8Payload(envelope);
        var metaJson = SharedBufferPayloadHelper.BuildMetaJson(bytes.Length, kind: "rpc", id: "big-1");
        Assert.True(SharedBufferPayloadHelper.TryParseMeta(metaJson, out var meta));
        Assert.NotNull(meta);
        Assert.True(meta!.SharedBuffer);
        Assert.Equal(bytes.Length, meta.ByteLength);

        var decoded = SharedBufferPayloadHelper.DecodeUtf8Payload(bytes, meta.ByteLength);
        Assert.Equal(envelope, decoded);

        // 2. editor.stat batch check via RpcDispatcher
        var (dispatcher, chat) = CreateTestDispatcher();
        using var _ = chat;
        chat.OpenWorkspace(_workspaceDir);

        var existingPath = Path.Combine(_workspaceDir, "exists.json");
        await File.WriteAllTextAsync(existingPath, "{\"ok\":true}", new UTF8Encoding(false));

        var statResp = await dispatcher.DispatchAsync(
            new RpcRequest(
                "req",
                "st1",
                "editor.stat",
                JsonSerializer.SerializeToElement(
                    new EditorStatRequest(["exists.json", "missing.json"]),
                    RpcJsonOptions.Default)),
            RpcExecutionContext.Main("conn-1"));

        Assert.True(statResp.Ok);
        var statRes = Assert.IsType<EditorStatResult>(statResp.Data);
        Assert.Equal(2, statRes.Items.Count);
        Assert.True(statRes.Items[0].Exists);
        Assert.False(string.IsNullOrWhiteSpace(statRes.Items[0].Etag));
        Assert.Equal(11, statRes.Items[0].SizeBytes);
        Assert.False(statRes.Items[1].Exists);
        Assert.Null(statRes.Items[1].Etag);
    }

    [Fact]
    public void BridgeBlobUploadRegistry_Over1MbUpload_ValidTicketAndOrigin_Succeeds()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));
        var registry = new BridgeBlobUploadRegistry(clock);

        var largeContent = new string('B', 1_200_000);
        var rpcReq = new RpcRequest(
            "req",
            "req_big_1",
            "editor.saveFile",
            JsonSerializer.SerializeToElement(
                new EditorSaveFileRequest("big.txt", largeContent),
                RpcJsonOptions.Default));
        var rawJson = JsonSerializer.Serialize(rpcReq, RpcJsonOptions.Default);
        var bodyBytes = Encoding.UTF8.GetBytes(rawJson);
        Assert.True(bodyBytes.Length > SharedBufferPayloadHelper.SharedBufferThresholdBytes);

        var ticketResp = registry.HandleCreateUploadTicketRpc(
            new RpcRequest(
                "req",
                "ticket_call_1",
                "bridge.createUploadTicket",
                JsonSerializer.SerializeToElement(
                    new { rpcRequestId = rpcReq.Id, expectedByteLength = bodyBytes.Length },
                    RpcJsonOptions.Default)));
        Assert.True(ticketResp.Ok);
        var ticketResult = Assert.IsType<BridgeUploadTicketResult>(ticketResp.Data);
        Assert.Equal(BridgeBlobUploadRegistry.UploadPath, ticketResult.UploadPath);
        Assert.Equal(30_000, ticketResult.ExpiresInMs);
        Assert.False(string.IsNullOrWhiteSpace(ticketResult.Ticket));

        // 1. Production virtual-host Origin + Referer succeeds
        var validation = registry.ConsumeAndValidateUpload(
            "POST",
            ticketResult.Ticket,
            "https://app.workfunny.local",
            "https://app.workfunny.local/index.html",
            bodyBytes,
            isDebugBuild: false,
            devUrl: null);

        Assert.True(validation.IsValid);
        Assert.Equal(200, validation.StatusCode);
        Assert.NotNull(validation.Request);
        Assert.Equal(rpcReq.Id, validation.Request!.Id);
        Assert.Equal("editor.saveFile", validation.Request.Method);
        Assert.Equal(rawJson, validation.RawJson);

        // 2. Debug dev-server Origin succeeds when isDebugBuild == true
        var devReq = rpcReq with { Id = "req_big_dev" };
        var devBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(devReq, RpcJsonOptions.Default));
        var devTicket = registry.CreateTicket("req_big_dev", devBytes.Length);
        var devValidation = registry.ConsumeAndValidateUpload(
            "POST",
            devTicket.Ticket,
            "http://localhost:5173",
            "http://localhost:5173/workspace",
            devBytes,
            isDebugBuild: true,
            devUrl: "http://localhost:5173");

        Assert.True(devValidation.IsValid);
        Assert.Equal(200, devValidation.StatusCode);
        Assert.Equal("req_big_dev", devValidation.Request?.Id);
    }

    [Fact]
    public void BridgeBlobUploadRegistry_NegativeSecurityAndValidationCases_FailClosed()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));
        var registry = new BridgeBlobUploadRegistry(clock);

        var validReq = new RpcRequest(
            "req",
            "req_1",
            "editor.saveFile",
            JsonSerializer.SerializeToElement(new EditorSaveFileRequest("a.txt", "hello"), RpcJsonOptions.Default));
        var validBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(validReq, RpcJsonOptions.Default));

        // 1. Cross-origin Origin rejected AND consumes ticket (prevents retry after cross-origin probe)
        var evilOriginTicket = registry.CreateTicket("req_1", validBytes.Length);
        var evilOriginRes = registry.ConsumeAndValidateUpload(
            "POST",
            evilOriginTicket.Ticket,
            "https://evil.example",
            null,
            validBytes,
            isDebugBuild: false,
            devUrl: null);
        Assert.False(evilOriginRes.IsValid);
        Assert.Equal(403, evilOriginRes.StatusCode);

        var retryAfterEvil = registry.ConsumeAndValidateUpload(
            "POST",
            evilOriginTicket.Ticket,
            "https://app.workfunny.local",
            null,
            validBytes,
            isDebugBuild: false,
            devUrl: null);
        Assert.False(retryAfterEvil.IsValid);
        Assert.Equal(403, retryAfterEvil.StatusCode);

        // 2. Cross-origin Referer rejected
        var evilRefererTicket = registry.CreateTicket("req_1", validBytes.Length);
        var evilRefererRes = registry.ConsumeAndValidateUpload(
            "POST",
            evilRefererTicket.Ticket,
            "https://app.workfunny.local",
            "https://evil.example/page",
            validBytes,
            isDebugBuild: false,
            devUrl: null);
        Assert.False(evilRefererRes.IsValid);
        Assert.Equal(403, evilRefererRes.StatusCode);

        // 3. Dev origin rejected in Release build
        var releaseDevTicket = registry.CreateTicket("req_1", validBytes.Length);
        var releaseDevRes = registry.ConsumeAndValidateUpload(
            "POST",
            releaseDevTicket.Ticket,
            "http://localhost:5173",
            null,
            validBytes,
            isDebugBuild: false,
            devUrl: "http://localhost:5173");
        Assert.False(releaseDevRes.IsValid);
        Assert.Equal(403, releaseDevRes.StatusCode);

        // 4. Ticket replay rejected on second use
        var replayTicket = registry.CreateTicket("req_1", validBytes.Length);
        var firstUse = registry.ConsumeAndValidateUpload(
            "POST",
            replayTicket.Ticket,
            "https://app.workfunny.local",
            null,
            validBytes,
            isDebugBuild: false,
            devUrl: null);
        Assert.True(firstUse.IsValid);

        var secondUse = registry.ConsumeAndValidateUpload(
            "POST",
            replayTicket.Ticket,
            "https://app.workfunny.local",
            null,
            validBytes,
            isDebugBuild: false,
            devUrl: null);
        Assert.False(secondUse.IsValid);
        Assert.Equal(403, secondUse.StatusCode);
        Assert.Equal("INVALID_TICKET", secondUse.ErrorCode);

        // 5. Expired ticket rejected via deterministic TimeProvider
        var expTicket = registry.CreateTicket("req_1", validBytes.Length);
        clock.Advance(TimeSpan.FromSeconds(31));
        var expiredRes = registry.ConsumeAndValidateUpload(
            "POST",
            expTicket.Ticket,
            "https://app.workfunny.local",
            null,
            validBytes,
            isDebugBuild: false,
            devUrl: null);
        Assert.False(expiredRes.IsValid);
        Assert.Equal(403, expiredRes.StatusCode);
        Assert.Equal("TICKET_EXPIRED", expiredRes.ErrorCode);

        // 6. CreateTicket rejects <=0 and >MaxUplinkPayloadBytes
        Assert.Throws<ArgumentOutOfRangeException>(() => registry.CreateTicket("req_1", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => registry.CreateTicket("req_1", -5));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            registry.CreateTicket("req_1", BridgeBlobUploadRegistry.MaxUplinkPayloadBytes + 1));
        Assert.Throws<ArgumentException>(() => registry.CreateTicket("  ", 128));

        // 7. Oversize body (> MaxUplinkPayloadBytes) rejected with 413
        var oversizeTicket = registry.CreateTicket("req_1", validBytes.Length);
        var oversizedBody = new byte[BridgeBlobUploadRegistry.MaxUplinkPayloadBytes + 1];
        var oversizeRes = registry.ConsumeAndValidateUpload(
            "POST",
            oversizeTicket.Ticket,
            "https://app.workfunny.local",
            null,
            oversizedBody,
            isDebugBuild: false,
            devUrl: null);
        Assert.False(oversizeRes.IsValid);
        Assert.Equal(413, oversizeRes.StatusCode);

        // 8. Byte-length mismatch rejected with 400
        var mismatchTicket = registry.CreateTicket("req_1", validBytes.Length + 10);
        var mismatchRes = registry.ConsumeAndValidateUpload(
            "POST",
            mismatchTicket.Ticket,
            "https://app.workfunny.local",
            null,
            validBytes,
            isDebugBuild: false,
            devUrl: null);
        Assert.False(mismatchRes.IsValid);
        Assert.Equal(400, mismatchRes.StatusCode);

        // 9. RpcRequest.Id != ticket.RpcRequestId rejected with 400
        var wrongIdTicket = registry.CreateTicket("req_expected", validBytes.Length);
        var wrongIdRes = registry.ConsumeAndValidateUpload(
            "POST",
            wrongIdTicket.Ticket,
            "https://app.workfunny.local",
            null,
            validBytes,
            isDebugBuild: false,
            devUrl: null);
        Assert.False(wrongIdRes.IsValid);
        Assert.Equal(400, wrongIdRes.StatusCode);

        // 10. Duplicate case-insensitive JSON keys rejected
        var dupBytes = Encoding.UTF8.GetBytes("""{"type":"req","id":"req_dup","method":"editor.saveFile","Method":"app.getSettings"}""");
        var dupTicket = registry.CreateTicket("req_dup", dupBytes.Length);
        var dupRes = registry.ConsumeAndValidateUpload(
            "POST",
            dupTicket.Ticket,
            "https://app.workfunny.local",
            null,
            dupBytes,
            isDebugBuild: false,
            devUrl: null);
        Assert.False(dupRes.IsValid);
        Assert.Equal(400, dupRes.StatusCode);
        Assert.Equal("INVALID_PARAMS", dupRes.ErrorCode);

        // 11. Non-POST method rejected with 405
        var getTicket = registry.CreateTicket("req_1", validBytes.Length);
        var getRes = registry.ConsumeAndValidateUpload(
            "GET",
            getTicket.Ticket,
            "https://app.workfunny.local",
            null,
            validBytes,
            isDebugBuild: false,
            devUrl: null);
        Assert.False(getRes.IsValid);
        Assert.Equal(405, getRes.StatusCode);
    }

    [Fact]
    public async Task SseChatService_EditorAndFileTools_ShareLockRegistryAndSerializeConcurrentSaves()
    {
        var (_, chat) = CreateTestDispatcher();
        using var _ = chat;
        chat.OpenWorkspace(_workspaceDir);

        Assert.Same(FileMutationLockRegistry.Shared, chat.FileMutationLocks);
        Assert.Same(chat.FileMutationLocks, chat.FileTools.LockRegistry);

        // Custom FileMutationLockRegistry passed via WorkspaceFileTools is also shared with EditorService
        var customLocks = new FileMutationLockRegistry();
        var customFileTools = new WorkspaceFileTools(chat.Database, lockRegistry: customLocks);
        var tokenStore = new DpapiTokenStore(Path.Combine(_tempRoot, "tokens_custom"));
        using var http = new HttpClient();
        using var customChat = new SseChatService(
            new CloudApiClient(http, http, tokenStore),
            db: chat.Database,
            fileTools: customFileTools,
            appDataRoot: _tempRoot);
        Assert.Same(customLocks, customChat.FileMutationLocks);
        Assert.Same(customLocks, customChat.FileTools.LockRegistry);

        var filePath = Path.Combine(_workspaceDir, "concurrent.txt");
        var editorPayload = string.Join("\n", Enumerable.Range(1, 200).Select(i => $"EDITOR_LINE_{i:D3}_OK")) + "\n";
        var agentPayload = string.Join("\n", Enumerable.Range(1, 200).Select(i => $"AGENT_LINE_{i:D3}_OK")) + "\n";
        await File.WriteAllTextAsync(filePath, editorPayload, new UTF8Encoding(false));

        using var gate = new ManualResetEventSlim(false);
        var tasks = new List<Task>();
        for (var i = 0; i < 24; i++)
        {
            var isEditor = i % 2 == 0;
            tasks.Add(Task.Run(() =>
            {
                gate.Wait();
                if (isEditor)
                {
                    var res = chat.Editor.SaveFile(_workspaceDir, "concurrent.txt", editorPayload, source: "user_save");
                    Assert.True(res.Saved);
                }
                else
                {
                    var res = chat.FileTools.WriteFile(_workspaceDir, "concurrent.txt", agentPayload);
                    Assert.True(res.Saved);
                }
            }));
        }

        gate.Set();
        await Task.WhenAll(tasks);

        var finalDiskContent = await File.ReadAllTextAsync(filePath, new UTF8Encoding(false));
        Assert.True(
            finalDiskContent == editorPayload || finalDiskContent == agentPayload,
            "Concurrent Editor.SaveFile and FileTools.WriteFile produced torn or unexpected file content.");
    }

    private sealed class ManualTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private (RpcDispatcher Dispatcher, SseChatService Chat) CreateTestDispatcher()
    {
        var tokenStore = new DpapiTokenStore(Path.Combine(_tempRoot, "tokens"));
        var http = new HttpClient();
        var cloudApi = new CloudApiClient(http, http, tokenStore);
        var db = new AppDatabase(Path.Combine(_tempRoot, "test.db"));
        var chat = new SseChatService(cloudApi, db: db, appDataRoot: _tempRoot);
        var dispatcher = new RpcDispatcher(tokenStore, cloudApi, chat, http, logger: new LocalDiagnosticLogger(Path.Combine(_tempRoot, "logs")), requireExplicitExecutionContext: true);
        return (dispatcher, chat);
    }
}
