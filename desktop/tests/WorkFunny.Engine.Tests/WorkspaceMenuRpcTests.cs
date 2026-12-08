using System.Net;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Storage;

namespace WorkFunny.Engine.Tests;

public sealed class WorkspaceMenuRpcTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_ws_menu_test_{Guid.NewGuid():N}");

    public WorkspaceMenuRpcTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void DeleteWorkspace_RemovesEntryWithoutDeletingDiskFiles_AndReturnsFalseForMissing()
    {
        var wsDir = Path.Combine(_tempDir, "my-project");
        Directory.CreateDirectory(wsDir);
        var markerFile = Path.Combine(wsDir, "keep-me.txt");
        File.WriteAllText(markerFile, "important");

        var db = new AppDatabase(Path.Combine(_tempDir, "ws.db"));
        var store = new DpapiTokenStore(_tempDir);
        using var http = new HttpClient(new StubHandler());
        var api = new CloudApiClient(http, store);
        using var chat = new SseChatService(api, db, appDataRoot: _tempDir);

        var ws = chat.OpenWorkspace(wsDir);
        Assert.Equal(Path.GetFullPath(wsDir), chat.ActiveWorkspacePath);
        Assert.Single(chat.ListWorkspaces());

        // Positive: deleting registered workspace removes it and clears active workspace, without touching disk files.
        Assert.True(chat.DeleteWorkspace(ws.Id));
        Assert.Empty(chat.ListWorkspaces());
        Assert.Null(chat.ActiveWorkspacePath);
        Assert.True(File.Exists(markerFile));

        // Negative: deleting non-existent or empty workspace ID returns false.
        Assert.False(chat.DeleteWorkspace(ws.Id));
        Assert.False(chat.DeleteWorkspace("non-existent-id"));
        Assert.False(chat.DeleteWorkspace(string.Empty));
    }

    [Fact]
    public void RpcCapabilityRegistry_RegistersWorkspaceRevealAndDeleteCapabilities()
    {
        Assert.True(RpcCapabilityRegistry.TryGet("fs.deleteWorkspace", out var deleteCap));
        Assert.NotNull(deleteCap);

        Assert.True(RpcCapabilityRegistry.TryGet("fs.revealWorkspace", out var revealCap));
        Assert.NotNull(revealCap);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
