using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Storage;

namespace WorkFunny.Engine.Tests;

public sealed class AppDatabaseTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_db_test_{Guid.NewGuid():N}");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void Database_EnablesWalMode_AndPersistsWorkspacesSessionsMessagesAndTraces()
    {
        var dbPath = Path.Combine(_tempDir, "workfunny.db");
        var db = new AppDatabase(dbPath);

        Assert.Equal("wal", db.GetJournalMode(), ignoreCase: true);

        var wsPath = Path.Combine(_tempDir, "proj");
        Directory.CreateDirectory(wsPath);
        var ws = db.UpsertWorkspace(wsPath);
        Assert.Equal("proj", ws.Name);

        var session = db.CreateSession("Test Session", "glm-5.3-high", ws.Id);
        db.InsertMessage(session.Id, new ChatMessageDto("m1", "user", "Hi", DateTimeOffset.UtcNow, "glm-5.3-high"));

        var trace = new ToolTraceDto("t1", session.Id, "turn1", "call1", "read_file", "{\"path\":\"a.txt\"}", null, "running", 0, DateTimeOffset.UtcNow);
        db.InsertToolTrace(trace);
        db.UpdateToolTrace("t1", "completed", "{\"output\":\"ok\"}", 42);

        var loadedSession = db.GetSession(session.Id);
        Assert.NotNull(loadedSession);
        Assert.Single(loadedSession.Messages);
        Assert.Equal(ws.Id, loadedSession.WorkspaceId);

        var traces = db.GetToolTraces(session.Id);
        Assert.Single(traces);
        Assert.Equal("completed", traces[0].Status);
        Assert.Equal(42, traces[0].DurationMs);

        Assert.True(db.DeleteSession(session.Id));
        Assert.Null(db.GetSession(session.Id));
        Assert.Empty(db.GetToolTraces(session.Id));
    }

    [Fact]
    public void SaveMemory_Beyond200Records_UpdatesFirstWithoutThrowing()
    {
        var db = new AppDatabase(Path.Combine(_tempDir, "mem210.db"));
        var first = db.SaveMemory(new MemorySaveRequest(null, MemoryCategories.Fact, "First memory item", "ws-1"));

        for (var i = 2; i <= 210; i++)
        {
            db.SaveMemory(new MemorySaveRequest(null, MemoryCategories.Fact, $"Memory item #{i}", "ws-1"));
        }

        var updated = db.SaveMemory(new MemorySaveRequest(first.Id, MemoryCategories.Preference, "Updated first memory", "ws-1"));
        Assert.Equal(first.Id, updated.Id);
        Assert.Equal("Updated first memory", updated.Content);
        Assert.Equal(MemoryCategories.Preference, updated.Category);
        Assert.Equal("ws-1", updated.WorkspaceId);
    }
}
