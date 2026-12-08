using System.Security.Cryptography;
using System.Text;
using WorkFunny.Platform.Abstractions;

namespace WorkFunny.Engine.Lsp.Tests;

public sealed class LspOwnershipAndRegistryTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        $"wf_lsp_own_reg_{Guid.NewGuid():N}");

    public LspOwnershipAndRegistryTests()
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
    public void OwnershipCoordinator_ArbitratesEditorPriority_RefCounting_AndDidOpenCloseTransitions()
    {
        var coord = new LspDocumentOwnershipCoordinator();
        var filePath = Path.Combine(_tempDir, "Program.cs");

        // 0 -> 1 by Disk fires didOpen
        var diskOpen1 = coord.AcquireOpen(filePath, DocumentOwner.Disk, "csharp", version: 1, text: "class A {}");
        Assert.True(diskOpen1.Accepted);
        Assert.True(diskOpen1.ShouldSendDidOpen);
        Assert.False(diskOpen1.ShouldSendDidChange);
        Assert.Equal(DocumentOwner.Disk, diskOpen1.CurrentOwner);
        Assert.Equal(1, diskOpen1.TotalRefCount);

        // 1 -> 2 by Disk does NOT fire didOpen
        var diskOpen2 = coord.AcquireOpen(filePath, DocumentOwner.Disk, "csharp", version: 1, text: "class A {}");
        Assert.True(diskOpen2.Accepted);
        Assert.False(diskOpen2.ShouldSendDidOpen);
        Assert.Equal(2, diskOpen2.TotalRefCount);

        // Editor opens while Disk holds refs: Editor takes priority without second didOpen, emits didChange
        var editorOpen = coord.AcquireOpen(filePath, DocumentOwner.Editor, "csharp", version: 2, text: "class A { int x; }");
        Assert.True(editorOpen.Accepted);
        Assert.False(editorOpen.ShouldSendDidOpen);
        Assert.True(editorOpen.ShouldSendDidChange);
        Assert.Equal(DocumentOwner.Editor, editorOpen.CurrentOwner);
        Assert.Equal(3, editorOpen.TotalRefCount);

        // Disk change while Editor holds ownership MUST NOT emit didChange
        var diskWrite = coord.RecordChange(filePath, DocumentOwner.Disk, version: 3);
        Assert.True(diskWrite.Accepted);
        Assert.False(diskWrite.ShouldSendDidChange);

        // Editor monotonic version change succeeds
        var editorChange = coord.RecordChange(filePath, DocumentOwner.Editor, version: 3);
        Assert.True(editorChange.Accepted);
        Assert.True(editorChange.ShouldSendDidChange);

        // Editor closes while Disk refs remain -> owner reverts to Disk, didClose does NOT fire
        var editorClose = coord.ReleaseClose(filePath, DocumentOwner.Editor);
        Assert.True(editorClose.Accepted);
        Assert.False(editorClose.ShouldSendDidClose);
        Assert.Equal(DocumentOwner.Disk, editorClose.RemainingOwner);
        Assert.Equal(2, editorClose.RemainingRefCount);

        // Disk closes 2 -> 1 -> 0 -> didClose fires ONLY on 1 -> 0
        var diskClose1 = coord.ReleaseClose(filePath, DocumentOwner.Disk);
        Assert.True(diskClose1.Accepted);
        Assert.False(diskClose1.ShouldSendDidClose);
        Assert.Equal(1, diskClose1.RemainingRefCount);

        var diskClose2 = coord.ReleaseClose(filePath, DocumentOwner.Disk);
        Assert.True(diskClose2.Accepted);
        Assert.True(diskClose2.ShouldSendDidClose);
        Assert.Equal(DocumentOwner.None, diskClose2.RemainingOwner);
        Assert.Equal(0, diskClose2.RemainingRefCount);
    }

    [Fact]
    public void OwnershipCoordinator_RejectsStaleVersions_DuplicateEditorOpen_AndMismatchedLanguageOpens()
    {
        var coord = new LspDocumentOwnershipCoordinator();
        var filePath = Path.Combine(_tempDir, "App.ts");

        Assert.True(coord.AcquireOpen(filePath, DocumentOwner.Editor, "typescript", version: 5, text: "const x = 1;").Accepted);

        // Duplicate Editor open rejected
        var dupEditor = coord.AcquireOpen(filePath, DocumentOwner.Editor, "typescript", version: 6, text: "const x = 2;");
        Assert.False(dupEditor.Accepted);

        // Mismatched languageId rejected
        var mismatchedLang = coord.AcquireOpen(filePath, DocumentOwner.Disk, "javascript", version: 6, text: "const x = 1;");
        Assert.False(mismatchedLang.Accepted);

        // Stale / decreasing versions rejected
        Assert.False(coord.RecordChange(filePath, DocumentOwner.Editor, version: 5).Accepted);
        Assert.False(coord.RecordChange(filePath, DocumentOwner.Editor, version: 2).Accepted);

        // Closing by Disk when Disk has 0 refs rejected
        Assert.False(coord.ReleaseClose(filePath, DocumentOwner.Disk).Accepted);
    }

    [Fact]
    public async Task ServerRegistry_InstallsAndVerifiesSha256_UnderControlledLocalAppData()
    {
        var localAppData = Path.Combine(_tempDir, "localappdata");
        var payload = Encoding.UTF8.GetBytes("fake-lsp-binary-content-v1");
        var expectedSha = Convert.ToHexStringLower(SHA256.HashData(payload));

        var registry = new LspServerRegistry(localAppData);
        var descriptor = new LspServerDescriptor
        {
            Name = "csharp-ls",
            Version = "0.16.0",
            LanguageIds = ["csharp"],
            ExecutableRelativePath = "csharp-ls.exe",
            ExpectedSha256 = expectedSha
        };
        registry.Register(descriptor);

        await using var ms = new MemoryStream(payload);
        var resolved = await registry.ResolveAsync("csharp", (_, _) => Task.FromResult<Stream>(ms));

        Assert.True(resolved.IsManagedBinary);
        Assert.True(resolved.Sha256Verified);
        Assert.True(File.Exists(resolved.ExecutablePath));
        var expectedPrefix = PathKey.Normalize(Path.Combine(localAppData, "WorkFunny", "lsp", "csharp-ls", "0.16.0"));
        var actualPath = PathKey.Normalize(resolved.ExecutablePath);
        Assert.StartsWith(expectedPrefix, actualPath, PathKey.Comparison);
    }

    [Fact]
    public async Task ServerRegistry_FailsClosedOnSha256Mismatch_DeletesCorruptFiles_AndNeverProbesWorkspaceBins()
    {
        var localAppData = Path.Combine(_tempDir, "localappdata");
        var workspace = Path.Combine(_tempDir, "workspace");
        var nodeModulesBin = Path.Combine(workspace, "node_modules", ".bin");
        var venvBin = Path.Combine(workspace, ".venv", "Scripts");
        Directory.CreateDirectory(nodeModulesBin);
        Directory.CreateDirectory(venvBin);

        // Plant workspace binaries that MUST NEVER be auto-probed or executed.
        File.WriteAllText(Path.Combine(nodeModulesBin, "typescript-language-server.cmd"), "@echo pwned");
        File.WriteAllText(Path.Combine(venvBin, "pyright-langserver.exe"), "pwned");

        var registry = new LspServerRegistry(localAppData);
        var tamperedPayload = Encoding.UTF8.GetBytes("tampered-payload");
        var wrongSha = new string('a', 64);

        var descriptor = new LspServerDescriptor
        {
            Name = "typescript-language-server",
            Version = "4.3.0",
            LanguageIds = ["typescript"],
            ExecutableRelativePath = "ts-ls.exe",
            ExpectedSha256 = wrongSha
        };
        registry.Register(descriptor);

        // Even though workspace node_modules/.bin has a binary, ResolveAsync must fail closed rather than probing workspace!
        await using var ms = new MemoryStream(tamperedPayload);
        await Assert.ThrowsAsync<LspServerVerificationException>(() =>
            registry.ResolveAsync("typescript", (_, _) => Task.FromResult<Stream>(ms)));

        var expectedTarget = registry.GetManagedExecutablePath(descriptor);
        Assert.False(File.Exists(expectedTarget));

        var installDir = registry.GetManagedInstallDirectory(descriptor.Name, descriptor.Version);
        if (Directory.Exists(installDir))
        {
            Assert.Empty(Directory.GetFiles(installDir, "*.tmp"));
        }
    }
}
