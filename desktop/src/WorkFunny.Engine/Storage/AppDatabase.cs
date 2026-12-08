using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Context;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Memory;
using WorkFunny.Platform.Abstractions;

namespace WorkFunny.Engine.Storage;

public sealed record WorkspaceTrustRecord(
    string PathKey,
    string CanonicalPath,
    bool Trusted,
    DateTimeOffset TrustedAtUtc,
    string? Note = null);

/// <summary>
/// SQLite (WAL mode) persistence for workspaces, chat sessions, messages, and tool execution traces.
/// </summary>
public sealed class AppDatabase : IMcpToolCatalogStore, IKnowledgeChunkStore, IMemoryEvolutionStore, IDisposable
{
    private readonly string _dbPath;
    private readonly string _connectionString;
    private readonly object _writeLock = new();
    private long _lastEditorTimelineTicks;
    private int _disposed;

    public AppDatabase(string? dbPath = null)
    {
        _dbPath = string.IsNullOrWhiteSpace(dbPath)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "WorkFunny",
                "data",
                "workfunny.db")
            : dbPath;

        var dir = Path.GetDirectoryName(_dbPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        }.ToString();

        EnsureSchema();
    }

    public string DbPath => _dbPath;

    public string GetJournalMode()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode;";
        return cmd.ExecuteScalar()?.ToString() ?? string.Empty;
    }

    public WorkspaceDto UpsertWorkspace(string path)
    {
        var fullPath = Path.GetFullPath(path.Trim());
        var name = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(name))
        {
            name = fullPath;
        }

        var now = DateTimeOffset.UtcNow;
        var nowStr = FormatTime(now);

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var findCmd = conn.CreateCommand();
            findCmd.CommandText = "SELECT id, path, name, last_opened_at, created_at FROM workspaces WHERE path = $path COLLATE NOCASE;";
            findCmd.Parameters.AddWithValue("$path", fullPath);

            using (var reader = findCmd.ExecuteReader())
            {
                if (reader.Read())
                {
                    var existingId = reader.GetString(0);
                    var existingName = reader.GetString(2);
                    var createdAt = ParseTime(reader.GetString(4));
                    reader.Close();

                    using var updCmd = conn.CreateCommand();
                    updCmd.CommandText = "UPDATE workspaces SET last_opened_at = $now WHERE id = $id;";
                    updCmd.Parameters.AddWithValue("$now", nowStr);
                    updCmd.Parameters.AddWithValue("$id", existingId);
                    updCmd.ExecuteNonQuery();

                    return new WorkspaceDto(existingId, fullPath, existingName, now, createdAt);
                }
            }

            var id = Guid.NewGuid().ToString("N");
            using var insCmd = conn.CreateCommand();
            insCmd.CommandText = """
                INSERT INTO workspaces (id, path, name, last_opened_at, created_at)
                VALUES ($id, $path, $name, $now, $now);
                """;
            insCmd.Parameters.AddWithValue("$id", id);
            insCmd.Parameters.AddWithValue("$path", fullPath);
            insCmd.Parameters.AddWithValue("$name", name);
            insCmd.Parameters.AddWithValue("$now", nowStr);
            insCmd.ExecuteNonQuery();

            return new WorkspaceDto(id, fullPath, name, now, now);
        }
    }

    public IReadOnlyList<WorkspaceDto> ListWorkspaces()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, path, name, last_opened_at, created_at FROM workspaces ORDER BY last_opened_at DESC;";
        using var reader = cmd.ExecuteReader();

        var list = new List<WorkspaceDto>();
        while (reader.Read())
        {
            list.Add(new WorkspaceDto(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                ParseTime(reader.GetString(3)),
                ParseTime(reader.GetString(4))));
        }
        return list;
    }

    public WorkspaceDto? GetWorkspace(string workspaceId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, path, name, last_opened_at, created_at FROM workspaces WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", workspaceId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }
        return new WorkspaceDto(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            ParseTime(reader.GetString(3)),
            ParseTime(reader.GetString(4)));
    }

    public WorkspaceDto TouchWorkspace(string workspaceId)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE workspaces SET last_opened_at = $now WHERE id = $id;";
            cmd.Parameters.AddWithValue("$now", FormatTime(now));
            cmd.Parameters.AddWithValue("$id", workspaceId);
            if (cmd.ExecuteNonQuery() == 0)
            {
                throw new KeyNotFoundException($"Workspace '{workspaceId}' not found.");
            }
        }
        return GetWorkspace(workspaceId)!;
    }

    public bool DeleteWorkspace(string workspaceId)
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
        {
            return false;
        }

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM workspaces WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", workspaceId.Trim());
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public ChatSessionDto CreateSession(string? title, string? modelId, string? workspaceId = null, string? expertId = null, string? workMode = null, string sessionKind = "chat", string? automationRunId = null)
    {
        var id = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var resolvedTitle = string.IsNullOrWhiteSpace(title) ? "New Chat" : title.Trim();
        var resolvedMode = WorkModes.IsValid(workMode) ? workMode! : WorkModes.Standard;
        var resolvedKind = string.IsNullOrWhiteSpace(sessionKind) ? "chat" : sessionKind.Trim();
        var normalizedExpert = string.IsNullOrWhiteSpace(expertId) ? null : expertId.Trim();

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO sessions (id, workspace_id, title, model_id, expert_id, work_mode, session_kind, automation_run_id, created_at, updated_at)
                VALUES ($id, $ws, $title, $model, $expert, $mode, $kind, $runId, $now, $now);
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$ws", (object?)workspaceId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$title", resolvedTitle);
            cmd.Parameters.AddWithValue("$model", (object?)modelId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$expert", (object?)normalizedExpert ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$mode", resolvedMode);
            cmd.Parameters.AddWithValue("$kind", resolvedKind);
            cmd.Parameters.AddWithValue("$runId", (object?)automationRunId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", FormatTime(now));
            cmd.ExecuteNonQuery();
        }

        return new ChatSessionDto(id, resolvedTitle, modelId, now, now, [], workspaceId, normalizedExpert, resolvedMode, resolvedKind, automationRunId);
    }

    public ChatSessionDto EnsureSession(string sessionId, string title, string? modelId, string? workspaceId = null, string? expertId = null, string? workMode = null, string sessionKind = "chat", string? automationRunId = null)
    {
        var existing = GetSession(sessionId);
        if (existing is not null)
        {
            return existing;
        }

        var now = DateTimeOffset.UtcNow;
        var resolvedMode = WorkModes.IsValid(workMode) ? workMode! : WorkModes.Standard;
        var resolvedKind = string.IsNullOrWhiteSpace(sessionKind) ? "chat" : sessionKind.Trim();
        var normalizedExpert = string.IsNullOrWhiteSpace(expertId) ? null : expertId.Trim();
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR IGNORE INTO sessions (id, workspace_id, title, model_id, expert_id, work_mode, session_kind, automation_run_id, created_at, updated_at)
                VALUES ($id, $ws, $title, $model, $expert, $mode, $kind, $runId, $now, $now);
                """;
            cmd.Parameters.AddWithValue("$id", sessionId);
            cmd.Parameters.AddWithValue("$ws", (object?)workspaceId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$title", title);
            cmd.Parameters.AddWithValue("$model", (object?)modelId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$expert", (object?)normalizedExpert ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$mode", resolvedMode);
            cmd.Parameters.AddWithValue("$kind", resolvedKind);
            cmd.Parameters.AddWithValue("$runId", (object?)automationRunId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", FormatTime(now));
            cmd.ExecuteNonQuery();
        }

        return GetSession(sessionId)!;
    }

    public IReadOnlyList<ChatSessionSummaryDto> ListSessions(bool includeAutomation = false)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = includeAutomation
            ? """
              SELECT s.id, s.title, s.model_id, s.created_at, s.updated_at, s.workspace_id,
                     (SELECT COUNT(*) FROM messages m WHERE m.session_id = s.id) AS msg_count,
                     s.expert_id, s.work_mode, s.session_kind, s.automation_run_id
              FROM sessions s
              ORDER BY s.updated_at DESC;
              """
            : """
              SELECT s.id, s.title, s.model_id, s.created_at, s.updated_at, s.workspace_id,
                     (SELECT COUNT(*) FROM messages m WHERE m.session_id = s.id) AS msg_count,
                     s.expert_id, s.work_mode, s.session_kind, s.automation_run_id
              FROM sessions s
              WHERE COALESCE(s.session_kind, 'chat') != 'automation'
              ORDER BY s.updated_at DESC;
              """;

        using var reader = cmd.ExecuteReader();
        var list = new List<ChatSessionSummaryDto>();
        while (reader.Read())
        {
            list.Add(new ChatSessionSummaryDto(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                ParseTime(reader.GetString(3)),
                ParseTime(reader.GetString(4)),
                reader.GetInt32(6),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? WorkModes.Standard : reader.GetString(8),
                reader.IsDBNull(9) ? "chat" : reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetString(10)));
        }
        return list;
    }

    public ChatSessionDto? GetSession(string sessionId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, title, model_id, created_at, updated_at, workspace_id, expert_id, work_mode, session_kind, automation_run_id FROM sessions WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", sessionId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        var id = reader.GetString(0);
        var title = reader.GetString(1);
        var modelId = reader.IsDBNull(2) ? null : reader.GetString(2);
        var createdAt = ParseTime(reader.GetString(3));
        var updatedAt = ParseTime(reader.GetString(4));
        var workspaceId = reader.IsDBNull(5) ? null : reader.GetString(5);
        var expertId = reader.IsDBNull(6) ? null : reader.GetString(6);
        var workMode = reader.IsDBNull(7) ? WorkModes.Standard : reader.GetString(7);
        var sessionKind = reader.IsDBNull(8) ? "chat" : reader.GetString(8);
        var automationRunId = reader.IsDBNull(9) ? null : reader.GetString(9);
        reader.Close();

        var messages = new List<ChatMessageDto>();
        using var msgCmd = conn.CreateCommand();
        msgCmd.CommandText = """
            SELECT id, role, content, created_at, model_id, tool_call_id, tool_calls_json
            FROM messages
            WHERE session_id = $sid
            ORDER BY created_at ASC, rowid ASC;
            """;
        msgCmd.Parameters.AddWithValue("$sid", sessionId);
        using var msgReader = msgCmd.ExecuteReader();
        while (msgReader.Read())
        {
            messages.Add(new ChatMessageDto(
                msgReader.GetString(0),
                msgReader.GetString(1),
                msgReader.GetString(2),
                ParseTime(msgReader.GetString(3)),
                msgReader.IsDBNull(4) ? null : msgReader.GetString(4),
                false,
                msgReader.IsDBNull(5) ? null : msgReader.GetString(5),
                msgReader.IsDBNull(6) ? null : msgReader.GetString(6)));
        }

        return new ChatSessionDto(id, title, modelId, createdAt, updatedAt, messages, workspaceId, expertId, workMode, sessionKind, automationRunId);
    }

    public bool DeleteSession(string sessionId)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM sessions WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", sessionId);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public void UpdateSessionMeta(string sessionId, string? title = null, string? modelId = null, string? workMode = null)
    {
        var nowStr = FormatTime(DateTimeOffset.UtcNow);
        var validMode = WorkModes.IsValid(workMode) ? workMode : null;
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE sessions
                SET title = COALESCE($title, title),
                    model_id = COALESCE($model, model_id),
                    work_mode = COALESCE($mode, work_mode),
                    updated_at = $now
                WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$title", (object?)title ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$model", (object?)modelId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$mode", (object?)validMode ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", nowStr);
            cmd.Parameters.AddWithValue("$id", sessionId);
            cmd.ExecuteNonQuery();
        }
    }

    public void UpdateSessionWorkspace(string sessionId, string? workspaceId, string? sessionKind = null)
    {
        var nowStr = FormatTime(DateTimeOffset.UtcNow);
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE sessions
                SET workspace_id = $ws,
                    session_kind = COALESCE($kind, session_kind),
                    updated_at = $now
                WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$ws", string.IsNullOrWhiteSpace(workspaceId) ? DBNull.Value : workspaceId.Trim());
            cmd.Parameters.AddWithValue("$kind", string.IsNullOrWhiteSpace(sessionKind) ? DBNull.Value : sessionKind.Trim());
            cmd.Parameters.AddWithValue("$now", nowStr);
            cmd.Parameters.AddWithValue("$id", sessionId);
            cmd.ExecuteNonQuery();
        }
    }

    public void UpdateSessionExpert(string sessionId, string? expertId)
    {
        var nowStr = FormatTime(DateTimeOffset.UtcNow);
        var normalized = string.IsNullOrWhiteSpace(expertId) ? null : expertId.Trim();
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE sessions
                SET expert_id = $expert,
                    updated_at = $now
                WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$expert", (object?)normalized ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", nowStr);
            cmd.Parameters.AddWithValue("$id", sessionId);
            cmd.ExecuteNonQuery();
        }
    }

    public void InsertMessage(string sessionId, ChatMessageDto message)
        => InsertMessage(sessionId, message, epochId: null, status: message.IsStreaming ? "streaming" : "completed");

    public void InsertMessage(
        string sessionId,
        ChatMessageDto message,
        string? epochId,
        string status = "completed",
        int estimatedTokens = 0,
        string? spillFilePath = null,
        bool pinned = false)
    {
        var resolvedStatus = string.IsNullOrWhiteSpace(status) ? "completed" : status.Trim();
        var effectiveTokens = estimatedTokens > 0
            ? estimatedTokens
            : ContextCompactor.EstimateTokensForText(message.Content);
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO messages (id, session_id, role, content, model_id, tool_call_id, tool_calls_json, epoch_id, status, estimated_tokens, spill_file_path, pinned, created_at)
                VALUES ($id, $sid, $role, $content, $model, $tcid, $tcjson, $epochId, $status, $tokens, $spill, $pinned, $created);
                """;
            cmd.Parameters.AddWithValue("$id", message.Id);
            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.Parameters.AddWithValue("$role", message.Role);
            cmd.Parameters.AddWithValue("$content", message.Content);
            cmd.Parameters.AddWithValue("$model", (object?)message.ModelId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$tcid", (object?)message.ToolCallId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$tcjson", (object?)message.ToolCallsJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$epochId", (object?)epochId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$status", resolvedStatus);
            cmd.Parameters.AddWithValue("$tokens", effectiveTokens);
            cmd.Parameters.AddWithValue("$spill", (object?)spillFilePath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$pinned", pinned ? 1 : 0);
            cmd.Parameters.AddWithValue("$created", FormatTime(message.CreatedAt));
            cmd.ExecuteNonQuery();

            using var upd = conn.CreateCommand();
            upd.CommandText = "UPDATE sessions SET updated_at = $now WHERE id = $sid;";
            upd.Parameters.AddWithValue("$now", FormatTime(DateTimeOffset.UtcNow));
            upd.Parameters.AddWithValue("$sid", sessionId);
            upd.ExecuteNonQuery();
        }
    }

    public void UpdateMessageSpillAndTokens(string messageId, string? spillFilePath, int estimatedTokens)
    {
        if (string.IsNullOrWhiteSpace(messageId))
        {
            return;
        }

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE messages
                SET spill_file_path = COALESCE($spill, spill_file_path),
                    estimated_tokens = CASE WHEN $tokens > 0 THEN $tokens ELSE estimated_tokens END
                WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$spill", (object?)spillFilePath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$tokens", estimatedTokens);
            cmd.Parameters.AddWithValue("$id", messageId);
            cmd.ExecuteNonQuery();
        }
    }

    public void SetMessagePinned(string messageId, bool pinned)
    {
        if (string.IsNullOrWhiteSpace(messageId))
        {
            return;
        }

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE messages SET pinned = $pinned WHERE id = $id;";
            cmd.Parameters.AddWithValue("$pinned", pinned ? 1 : 0);
            cmd.Parameters.AddWithValue("$id", messageId);
            cmd.ExecuteNonQuery();
        }
    }

    public IReadOnlySet<string> GetPinnedMessageIds(string sessionId)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id FROM messages WHERE session_id = $sid AND pinned = 1;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            set.Add(reader.GetString(0));
        }
        return set;
    }

    /// <summary>
    /// Returns active context messages for LLM prompt assembly:
    /// full message history stays in SQLite for UI inspection, while any messages before or at
    /// the latest <c>role = 'system_checkpoint'</c> marker are excluded from active context.
    /// </summary>
    public IReadOnlyList<ChatMessageDto> GetActiveContextMessages(string sessionId, out ChatMessageDto? latestCheckpointMarker)
    {
        var session = GetSession(sessionId);
        if (session is null || session.Messages.Count == 0)
        {
            latestCheckpointMarker = null;
            return Array.Empty<ChatMessageDto>();
        }

        var checkpointIdx = -1;
        for (var i = session.Messages.Count - 1; i >= 0; i--)
        {
            if (string.Equals(session.Messages[i].Role, "system_checkpoint", StringComparison.OrdinalIgnoreCase))
            {
                checkpointIdx = i;
                break;
            }
        }

        if (checkpointIdx < 0)
        {
            latestCheckpointMarker = null;
            return session.Messages;
        }

        latestCheckpointMarker = session.Messages[checkpointIdx];
        return session.Messages.Skip(checkpointIdx + 1).ToList();
    }

    public void UpdateSessionActivePlanAndWorkingState(string sessionId, string? activePlanJson = null, string? workingStateJson = null)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE sessions
                SET active_plan_json = COALESCE($planJson, active_plan_json),
                    working_state_json = COALESCE($wsJson, working_state_json),
                    updated_at = $now
                WHERE id = $sid;
                """;
            cmd.Parameters.AddWithValue("$planJson", (object?)activePlanJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$wsJson", (object?)workingStateJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", FormatTime(DateTimeOffset.UtcNow));
            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.ExecuteNonQuery();
        }
    }

    public void UpdateMessageStatus(string messageId, string status)
    {
        if (string.IsNullOrWhiteSpace(messageId) || string.IsNullOrWhiteSpace(status))
        {
            return;
        }

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE messages SET status = $status WHERE id = $id;";
            cmd.Parameters.AddWithValue("$status", status.Trim());
            cmd.Parameters.AddWithValue("$id", messageId);
            cmd.ExecuteNonQuery();
        }
    }

    public string? GetMessageStatus(string messageId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT status FROM messages WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", messageId);
        return cmd.ExecuteScalar()?.ToString();
    }

    public string? GetMessageEpochId(string messageId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT epoch_id FROM messages WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", messageId);
        var res = cmd.ExecuteScalar();
        return res is DBNull or null ? null : res.ToString();
    }

    // --- T1-01: Session Epoch Baseline & Compaction Checkpoints ---

    public sealed record SessionEpochBaselineRecord(
        string SessionId,
        string? ActiveEpochId,
        string? PromptCacheKey,
        string? FrozenBaselineHash,
        string? FrozenBaselineText);

    public sealed record CompactionCheckpointRecord(
        string Id,
        string SessionId,
        string? ParentEpochId,
        string UpToMessageId,
        string TriggerReason,
        string Mode,
        string SummaryMarkdown,
        string PreservedStateJson,
        string FrozenBaselineHash,
        string FrozenBaselineText,
        int BeforeTokens,
        int AfterTokens,
        DateTimeOffset CreatedAt);

    public SessionEpochBaselineRecord? GetSessionEpochBaseline(string sessionId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT s.id, s.active_epoch_id, s.prompt_cache_key,
                   cc.frozen_baseline_hash, cc.frozen_baseline_text
            FROM sessions s
            LEFT JOIN compaction_checkpoints cc
              ON cc.id = s.active_epoch_id AND cc.session_id = s.id
            WHERE s.id = $sid;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        return new SessionEpochBaselineRecord(
            reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4));
    }

    public SessionEpochBaselineRecord SaveSessionEpochBaseline(
        string sessionId,
        string epochId,
        string promptCacheKey,
        string frozenBaselineHash,
        string frozenBaselineText,
        string? upToMessageId = null,
        string? parentEpochId = null,
        string triggerReason = "epoch_init",
        string mode = "baseline",
        string summaryMarkdown = "",
        string preservedStateJson = "{}",
        int beforeTokens = 0,
        int afterTokens = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(epochId);

        var nowStr = FormatTime(DateTimeOffset.UtcNow);
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            using (var updSession = conn.CreateCommand())
            {
                updSession.Transaction = tx;
                updSession.CommandText = """
                    UPDATE sessions
                    SET active_epoch_id = $epochId,
                        prompt_cache_key = $cacheKey,
                        updated_at = $now
                    WHERE id = $sid;
                    """;
                updSession.Parameters.AddWithValue("$epochId", epochId);
                updSession.Parameters.AddWithValue("$cacheKey", promptCacheKey);
                updSession.Parameters.AddWithValue("$now", nowStr);
                updSession.Parameters.AddWithValue("$sid", sessionId);
                if (updSession.ExecuteNonQuery() == 0)
                {
                    throw new KeyNotFoundException($"Session '{sessionId}' not found.");
                }
            }

            using (var cpCmd = conn.CreateCommand())
            {
                cpCmd.Transaction = tx;
                cpCmd.CommandText = """
                    INSERT INTO compaction_checkpoints (
                        id, session_id, parent_epoch_id, up_to_message_id, trigger_reason, mode,
                        summary_markdown, preserved_state_json, frozen_baseline_hash, frozen_baseline_text,
                        before_tokens, after_tokens, created_at)
                    VALUES (
                        $id, $sid, $parentEpoch, $upToMsg, $reason, $mode,
                        $summary, $preserved, $hash, $text,
                        $beforeTok, $afterTok, $created)
                    ON CONFLICT(id) DO UPDATE SET
                        parent_epoch_id = excluded.parent_epoch_id,
                        up_to_message_id = excluded.up_to_message_id,
                        trigger_reason = excluded.trigger_reason,
                        mode = excluded.mode,
                        summary_markdown = excluded.summary_markdown,
                        preserved_state_json = excluded.preserved_state_json,
                        frozen_baseline_hash = excluded.frozen_baseline_hash,
                        frozen_baseline_text = excluded.frozen_baseline_text,
                        before_tokens = excluded.before_tokens,
                        after_tokens = excluded.after_tokens;
                    """;
                cpCmd.Parameters.AddWithValue("$id", epochId);
                cpCmd.Parameters.AddWithValue("$sid", sessionId);
                cpCmd.Parameters.AddWithValue("$parentEpoch", (object?)parentEpochId ?? DBNull.Value);
                cpCmd.Parameters.AddWithValue("$upToMsg", upToMessageId ?? string.Empty);
                cpCmd.Parameters.AddWithValue("$reason", triggerReason);
                cpCmd.Parameters.AddWithValue("$mode", mode);
                cpCmd.Parameters.AddWithValue("$summary", summaryMarkdown ?? string.Empty);
                cpCmd.Parameters.AddWithValue("$preserved", string.IsNullOrWhiteSpace(preservedStateJson) ? "{}" : preservedStateJson);
                cpCmd.Parameters.AddWithValue("$hash", frozenBaselineHash);
                cpCmd.Parameters.AddWithValue("$text", frozenBaselineText);
                cpCmd.Parameters.AddWithValue("$beforeTok", beforeTokens);
                cpCmd.Parameters.AddWithValue("$afterTok", afterTokens);
                cpCmd.Parameters.AddWithValue("$created", nowStr);
                cpCmd.ExecuteNonQuery();
            }

            tx.Commit();
        }

        return new SessionEpochBaselineRecord(sessionId, epochId, promptCacheKey, frozenBaselineHash, frozenBaselineText);
    }

    public CompactionCheckpointRecord? GetLatestCompactionCheckpoint(string sessionId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, session_id, parent_epoch_id, up_to_message_id, trigger_reason, mode,
                   summary_markdown, preserved_state_json, frozen_baseline_hash, frozen_baseline_text,
                   before_tokens, after_tokens, created_at
            FROM compaction_checkpoints
            WHERE session_id = $sid
            ORDER BY created_at DESC, rowid DESC
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        return new CompactionCheckpointRecord(
            reader.GetString(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetString(7),
            reader.GetString(8),
            reader.GetString(9),
            reader.GetInt32(10),
            reader.GetInt32(11),
            ParseTime(reader.GetString(12)));
    }

    public void UpdateMessageContent(string messageId, string content, string? toolCallsJson = null)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE messages
                SET content = $content,
                    tool_calls_json = COALESCE($tcjson, tool_calls_json)
                WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$content", content);
            cmd.Parameters.AddWithValue("$tcjson", (object?)toolCallsJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$id", messageId);
            cmd.ExecuteNonQuery();
        }
    }

    public void InsertToolTrace(ToolTraceDto trace)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO tool_traces (id, session_id, turn_id, tool_call_id, tool_name, arguments_json, result_json, status, duration_ms, snapshot_id, subagent_id, created_at)
                VALUES ($id, $sid, $tid, $tcid, $name, $args, $res, $status, $dur, $snap, $subid, $created);
                """;
            cmd.Parameters.AddWithValue("$id", trace.Id);
            cmd.Parameters.AddWithValue("$sid", trace.SessionId);
            cmd.Parameters.AddWithValue("$tid", trace.TurnId);
            cmd.Parameters.AddWithValue("$tcid", trace.ToolCallId);
            cmd.Parameters.AddWithValue("$name", trace.ToolName);
            cmd.Parameters.AddWithValue("$args", trace.ArgumentsJson);
            cmd.Parameters.AddWithValue("$res", (object?)trace.ResultJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$status", trace.Status);
            cmd.Parameters.AddWithValue("$dur", trace.DurationMs);
            cmd.Parameters.AddWithValue("$snap", (object?)trace.SnapshotId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$subid", (object?)trace.SubagentId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$created", FormatTime(trace.CreatedAt));
            cmd.ExecuteNonQuery();
        }
    }

    public void UpdateToolTrace(string traceId, string status, string? resultJson, long durationMs, string? snapshotId = null)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE tool_traces
                SET status = $status, result_json = $res, duration_ms = $dur, snapshot_id = COALESCE($snap, snapshot_id)
                WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$status", status);
            cmd.Parameters.AddWithValue("$res", (object?)resultJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$dur", durationMs);
            cmd.Parameters.AddWithValue("$snap", (object?)snapshotId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$id", traceId);
            cmd.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<ToolTraceDto> GetToolTraces(string sessionId, bool includeSubagents = false)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = includeSubagents
            ? """
              SELECT id, session_id, turn_id, tool_call_id, tool_name, arguments_json, result_json, status, duration_ms, created_at, snapshot_id, subagent_id
              FROM tool_traces
              WHERE session_id = $sid
              ORDER BY created_at ASC, rowid ASC;
              """
            : """
              SELECT id, session_id, turn_id, tool_call_id, tool_name, arguments_json, result_json, status, duration_ms, created_at, snapshot_id, subagent_id
              FROM tool_traces
              WHERE session_id = $sid AND subagent_id IS NULL
              ORDER BY created_at ASC, rowid ASC;
              """;
        cmd.Parameters.AddWithValue("$sid", sessionId);

        using var reader = cmd.ExecuteReader();
        var list = new List<ToolTraceDto>();
        while (reader.Read())
        {
            list.Add(new ToolTraceDto(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.GetString(7),
                reader.GetInt64(8),
                ParseTime(reader.GetString(9)),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetString(11)));
        }
        return list;
    }

    // --- M6A.2: Turn Usage Logs ---

    public void InsertTurnUsageLog(TurnUsageLogDto log)
    {
        ArgumentNullException.ThrowIfNull(log);
        var toolNamesJson = JsonSerializer.Serialize(log.ToolNames ?? [], RpcJsonOptions.Default);
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO turn_usage_logs (
                    id, session_id, turn_id, message_id, step_index, model_id,
                    prompt_tokens, completion_tokens, cached_tokens, cache_write_tokens, compaction_tier_applied,
                    duration_ms, tok_per_sec, estimated_credits, tool_names_json, subagent_id, created_at)
                VALUES (
                    $id, $sid, $tid, $mid, $step, $model,
                    $pt, $ct, $cached, $cwrite, $tier,
                    $dur, $tps, $credits, $tools, $subid, $created);
                """;
            cmd.Parameters.AddWithValue("$id", log.Id);
            cmd.Parameters.AddWithValue("$sid", log.SessionId);
            cmd.Parameters.AddWithValue("$tid", log.TurnId);
            cmd.Parameters.AddWithValue("$mid", (object?)log.MessageId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$step", log.StepIndex);
            cmd.Parameters.AddWithValue("$model", log.ModelId);
            cmd.Parameters.AddWithValue("$pt", log.PromptTokens);
            cmd.Parameters.AddWithValue("$ct", log.CompletionTokens);
            cmd.Parameters.AddWithValue("$cached", log.CachedTokens);
            cmd.Parameters.AddWithValue("$cwrite", log.CacheWriteTokens);
            cmd.Parameters.AddWithValue("$tier", (object?)log.CompactionTierApplied ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$dur", log.DurationMs);
            cmd.Parameters.AddWithValue("$tps", log.TokPerSec);
            cmd.Parameters.AddWithValue("$credits", log.EstimatedCredits);
            cmd.Parameters.AddWithValue("$tools", toolNamesJson);
            cmd.Parameters.AddWithValue("$subid", (object?)log.SubagentId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$created", FormatTime(log.CreatedAt));
            cmd.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<TurnUsageLogDto> GetTurnUsageLogs(string sessionId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, session_id, turn_id, message_id, step_index, model_id,
                   prompt_tokens, completion_tokens, cached_tokens, duration_ms,
                   tok_per_sec, estimated_credits, tool_names_json, created_at, subagent_id,
                   cache_write_tokens, compaction_tier_applied
            FROM turn_usage_logs
            WHERE session_id = $sid
            ORDER BY created_at ASC, step_index ASC, rowid ASC;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);

        using var reader = cmd.ExecuteReader();
        var list = new List<TurnUsageLogDto>();
        while (reader.Read())
        {
            list.Add(ReadTurnUsageLog(reader));
        }
        return list;
    }

    public IReadOnlyList<TurnUsageLogDto> ListRecentTurnUsageLogs(int limit = 50)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, session_id, turn_id, message_id, step_index, model_id,
                   prompt_tokens, completion_tokens, cached_tokens, duration_ms,
                   tok_per_sec, estimated_credits, tool_names_json, created_at, subagent_id,
                   cache_write_tokens, compaction_tier_applied
            FROM turn_usage_logs
            ORDER BY created_at DESC, rowid DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 200));

        using var reader = cmd.ExecuteReader();
        var list = new List<TurnUsageLogDto>();
        while (reader.Read())
        {
            list.Add(ReadTurnUsageLog(reader));
        }
        return list;
    }

    private static TurnUsageLogDto ReadTurnUsageLog(SqliteDataReader reader)
    {
        IReadOnlyList<string> tools = [];
        if (!reader.IsDBNull(12))
        {
            try
            {
                tools = JsonSerializer.Deserialize<List<string>>(reader.GetString(12), RpcJsonOptions.Default) ?? [];
            }
            catch
            {
                tools = [];
            }
        }

        return new TurnUsageLogDto(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetInt32(4),
            reader.GetString(5),
            reader.GetInt32(6),
            reader.GetInt32(7),
            reader.GetInt32(8),
            reader.GetInt64(9),
            reader.GetDouble(10),
            reader.GetDouble(11),
            tools,
            ParseTime(reader.GetString(13)),
            reader.FieldCount > 14 && !reader.IsDBNull(14) ? reader.GetString(14) : null,
            reader.FieldCount > 15 && !reader.IsDBNull(15) ? reader.GetInt32(15) : 0,
            reader.FieldCount > 16 && !reader.IsDBNull(16) ? reader.GetInt32(16) : null);
    }

    // --- M6A.3: File Snapshots for One-Click Undo ---

    public sealed record FileSnapshotRecord(
        string Id,
        string WorkspaceRoot,
        string FilePath,
        string RelativePath,
        string ToolName,
        bool Existed,
        byte[]? OriginalBytes,
        bool Undone,
        DateTimeOffset CreatedAt);

    public string SaveFileSnapshot(
        string workspaceRoot,
        string filePath,
        string relativePath,
        string toolName,
        bool existed,
        byte[]? originalBytes)
    {
        var id = $"snap_{Guid.NewGuid():N}";
        var base64 = originalBytes is not null ? Convert.ToBase64String(originalBytes) : null;
        var pathKey = NormalizeEditorPathKey(filePath);

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            var now = NextEditorTimelineUtcNow(conn);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO file_snapshots (id, workspace_root, file_path, relative_path, tool_name, existed, content_base64, undone, created_at, path_key)
                VALUES ($id, $ws, $fp, $rel, $tool, $existed, $b64, 0, $created, $pathKey);
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$ws", workspaceRoot);
            cmd.Parameters.AddWithValue("$fp", filePath);
            cmd.Parameters.AddWithValue("$rel", relativePath);
            cmd.Parameters.AddWithValue("$tool", toolName);
            cmd.Parameters.AddWithValue("$existed", existed ? 1 : 0);
            cmd.Parameters.AddWithValue("$b64", (object?)base64 ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$created", FormatTime(now));
            cmd.Parameters.AddWithValue("$pathKey", pathKey);
            cmd.ExecuteNonQuery();
        }

        return id;
    }

    public FileSnapshotRecord? GetBaselineFileSnapshot(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        var pathKey = NormalizeEditorPathKey(filePath);
        var fullPath = Path.GetFullPath(filePath);

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, workspace_root, file_path, relative_path, tool_name, existed, content_base64, undone, created_at
            FROM file_snapshots
            WHERE undone = 0
              AND (path_key = $pk OR (path_key IS NULL AND file_path = $fp COLLATE NOCASE))
            ORDER BY created_at ASC, rowid ASC
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$pk", pathKey);
        cmd.Parameters.AddWithValue("$fp", fullPath);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        byte[]? bytes = null;
        if (!reader.IsDBNull(6))
        {
            bytes = Convert.FromBase64String(reader.GetString(6));
        }

        return new FileSnapshotRecord(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetInt32(5) != 0,
            bytes,
            reader.GetInt32(7) != 0,
            ParseTime(reader.GetString(8)));
    }

    public DateTimeOffset SaveUserEditMarker(string filePath, DateTimeOffset? savedAtUtc = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var fullPath = Path.GetFullPath(filePath);
        var pathKey = NormalizeEditorPathKey(fullPath);

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            var effectiveTime = savedAtUtc?.ToUniversalTime() ?? NextEditorTimelineUtcNow(conn);
            if (savedAtUtc.HasValue && effectiveTime.UtcTicks > _lastEditorTimelineTicks)
            {
                _lastEditorTimelineTicks = effectiveTime.UtcTicks;
            }

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO editor_user_edit_markers (path_key, file_path, last_user_save_utc)
                VALUES ($pk, $fp, $ts)
                ON CONFLICT(path_key) DO UPDATE SET
                    file_path = excluded.file_path,
                    last_user_save_utc = excluded.last_user_save_utc;
                """;
            cmd.Parameters.AddWithValue("$pk", pathKey);
            cmd.Parameters.AddWithValue("$fp", fullPath);
            cmd.Parameters.AddWithValue("$ts", FormatTime(effectiveTime));
            cmd.ExecuteNonQuery();
            return effectiveTime;
        }
    }

    public DateTimeOffset? GetLastUserSaveUtc(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        var pathKey = NormalizeEditorPathKey(filePath);
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT last_user_save_utc FROM editor_user_edit_markers WHERE path_key = $pk LIMIT 1;";
        cmd.Parameters.AddWithValue("$pk", pathKey);
        var scalar = cmd.ExecuteScalar();
        return scalar is string s && !string.IsNullOrWhiteSpace(s)
            ? ParseTime(s)
            : null;
    }

    private DateTimeOffset NextEditorTimelineUtcNow(SqliteConnection conn)
    {
        if (_lastEditorTimelineTicks == 0)
        {
            using var maxCmd = conn.CreateCommand();
            maxCmd.CommandText = """
                SELECT MAX(ts) FROM (
                    SELECT MAX(created_at) AS ts FROM file_snapshots
                    UNION ALL
                    SELECT MAX(last_user_save_utc) AS ts FROM editor_user_edit_markers
                );
                """;
            var scalar = maxCmd.ExecuteScalar();
            if (scalar is string maxStr && !string.IsNullOrWhiteSpace(maxStr))
            {
                _lastEditorTimelineTicks = ParseTime(maxStr).UtcTicks;
            }
        }

        var nowTicks = DateTimeOffset.UtcNow.UtcTicks;
        var nextTicks = Math.Max(nowTicks, _lastEditorTimelineTicks + 1);
        _lastEditorTimelineTicks = nextTicks;
        return new DateTimeOffset(nextTicks, TimeSpan.Zero);
    }

    private static string NormalizeEditorPathKey(string filePath)
        => PathKey.TryNormalize(filePath, out var normalized)
            ? (OperatingSystem.IsWindows() ? normalized.ToLowerInvariant() : normalized)
            : Path.GetFullPath(filePath);

    public FileSnapshotRecord? GetFileSnapshot(string snapshotId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, workspace_root, file_path, relative_path, tool_name, existed, content_base64, undone, created_at
            FROM file_snapshots
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", snapshotId);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        byte[]? bytes = null;
        if (!reader.IsDBNull(6))
        {
            bytes = Convert.FromBase64String(reader.GetString(6));
        }

        return new FileSnapshotRecord(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetInt32(5) != 0,
            bytes,
            reader.GetInt32(7) != 0,
            ParseTime(reader.GetString(8)));
    }

    public void MarkSnapshotUndone(string snapshotId)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE file_snapshots SET undone = 1 WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", snapshotId);
            cmd.ExecuteNonQuery();
        }
    }

    private void EnsureSchema()
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode=WAL;
                PRAGMA foreign_keys=ON;
                PRAGMA synchronous=NORMAL;

                CREATE TABLE IF NOT EXISTS workspaces (
                    id TEXT PRIMARY KEY,
                    path TEXT NOT NULL UNIQUE,
                    name TEXT NOT NULL,
                    last_opened_at TEXT NOT NULL,
                    created_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS sessions (
                    id TEXT PRIMARY KEY,
                    workspace_id TEXT NULL,
                    title TEXT NOT NULL,
                    model_id TEXT NULL,
                    expert_id TEXT NULL,
                    work_mode TEXT NOT NULL DEFAULT 'standard',
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    FOREIGN KEY(workspace_id) REFERENCES workspaces(id) ON DELETE SET NULL
                );

                CREATE TABLE IF NOT EXISTS messages (
                    id TEXT PRIMARY KEY,
                    session_id TEXT NOT NULL,
                    role TEXT NOT NULL,
                    content TEXT NOT NULL,
                    model_id TEXT NULL,
                    tool_call_id TEXT NULL,
                    tool_calls_json TEXT NULL,
                    created_at TEXT NOT NULL,
                    FOREIGN KEY(session_id) REFERENCES sessions(id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS tool_traces (
                    id TEXT PRIMARY KEY,
                    session_id TEXT NOT NULL,
                    turn_id TEXT NOT NULL,
                    tool_call_id TEXT NOT NULL,
                    tool_name TEXT NOT NULL,
                    arguments_json TEXT NOT NULL,
                    result_json TEXT NULL,
                    status TEXT NOT NULL,
                    duration_ms INTEGER NOT NULL,
                    snapshot_id TEXT NULL,
                    subagent_id TEXT NULL,
                    created_at TEXT NOT NULL,
                    FOREIGN KEY(session_id) REFERENCES sessions(id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS turn_usage_logs (
                    id TEXT PRIMARY KEY,
                    session_id TEXT NOT NULL,
                    turn_id TEXT NOT NULL,
                    message_id TEXT NULL,
                    step_index INTEGER NOT NULL,
                    model_id TEXT NOT NULL,
                    prompt_tokens INTEGER NOT NULL DEFAULT 0,
                    completion_tokens INTEGER NOT NULL DEFAULT 0,
                    cached_tokens INTEGER NOT NULL DEFAULT 0,
                    duration_ms INTEGER NOT NULL DEFAULT 0,
                    tok_per_sec REAL NOT NULL DEFAULT 0,
                    estimated_credits REAL NOT NULL DEFAULT 0,
                    tool_names_json TEXT NULL,
                    subagent_id TEXT NULL,
                    created_at TEXT NOT NULL,
                    FOREIGN KEY(session_id) REFERENCES sessions(id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS file_snapshots (
                    id TEXT PRIMARY KEY,
                    workspace_root TEXT NOT NULL,
                    file_path TEXT NOT NULL,
                    relative_path TEXT NOT NULL,
                    tool_name TEXT NOT NULL,
                    existed INTEGER NOT NULL,
                    content_base64 TEXT NULL,
                    undone INTEGER NOT NULL DEFAULT 0,
                    created_at TEXT NOT NULL,
                    path_key TEXT NULL
                );

                CREATE TABLE IF NOT EXISTS editor_user_edit_markers (
                    path_key TEXT PRIMARY KEY,
                    file_path TEXT NOT NULL,
                    last_user_save_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS experts (
                    id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    description TEXT NOT NULL,
                    system_prompt TEXT NOT NULL,
                    default_model TEXT NULL,
                    enabled_skills_json TEXT NOT NULL,
                    enabled_mcps_json TEXT NOT NULL,
                    knowledge_scope TEXT NULL,
                    created_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS memories (
                    id TEXT PRIMARY KEY,
                    category TEXT NOT NULL,
                    content TEXT NOT NULL,
                    workspace_id TEXT NULL,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS knowledge_docs (
                    id TEXT PRIMARY KEY,
                    title TEXT NOT NULL,
                    path TEXT NOT NULL UNIQUE,
                    workspace_id TEXT NULL,
                    size_bytes INTEGER NOT NULL,
                    indexed_at TEXT NOT NULL
                );

                CREATE VIRTUAL TABLE IF NOT EXISTS knowledge_fts USING fts5(
                    doc_id UNINDEXED,
                    title,
                    content
                );

                CREATE TABLE IF NOT EXISTS automations (
                    id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    prompt TEXT NOT NULL,
                    schedule TEXT NOT NULL,
                    workspace_id TEXT NULL,
                    enabled INTEGER NOT NULL DEFAULT 1,
                    last_run_at TEXT NULL,
                    next_run_at TEXT NULL,
                    created_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS automation_runs (
                    id TEXT PRIMARY KEY,
                    automation_id TEXT NOT NULL,
                    status TEXT NOT NULL,
                    output TEXT NOT NULL,
                    started_at TEXT NOT NULL,
                    finished_at TEXT NULL,
                    FOREIGN KEY(automation_id) REFERENCES automations(id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS compaction_checkpoints (
                    id TEXT PRIMARY KEY,
                    session_id TEXT NOT NULL,
                    parent_epoch_id TEXT NULL,
                    up_to_message_id TEXT NOT NULL,
                    trigger_reason TEXT NOT NULL,
                    mode TEXT NOT NULL,
                    summary_markdown TEXT NOT NULL,
                    preserved_state_json TEXT NOT NULL,
                    frozen_baseline_hash TEXT NOT NULL,
                    frozen_baseline_text TEXT NOT NULL,
                    before_tokens INTEGER NOT NULL DEFAULT 0,
                    after_tokens INTEGER NOT NULL DEFAULT 0,
                    created_at TEXT NOT NULL,
                    FOREIGN KEY(session_id) REFERENCES sessions(id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS context_view_mutations (
                    id TEXT PRIMARY KEY,
                    session_id TEXT NOT NULL,
                    epoch_id TEXT NOT NULL,
                    target_message_id TEXT NOT NULL,
                    tier INTEGER NOT NULL,
                    replacement_text TEXT NOT NULL,
                    saved_tokens INTEGER NOT NULL DEFAULT 0,
                    created_at TEXT NOT NULL,
                    FOREIGN KEY(session_id) REFERENCES sessions(id) ON DELETE CASCADE
                );
                CREATE UNIQUE INDEX IF NOT EXISTS uq_view_mutation_msg
                    ON context_view_mutations(epoch_id, target_message_id);

                CREATE TABLE IF NOT EXISTS subagent_runs (
                    id TEXT PRIMARY KEY,
                    session_id TEXT NOT NULL,
                    turn_id TEXT NOT NULL,
                    parent_tool_call_id TEXT NOT NULL,
                    role TEXT NOT NULL,
                    preset TEXT NULL,
                    model_id TEXT NOT NULL,
                    workspace_scope TEXT NOT NULL,
                    status TEXT NOT NULL,
                    task_prompt TEXT NOT NULL,
                    final_result TEXT NULL,
                    messages_json TEXT NOT NULL,
                    steps_executed INTEGER NOT NULL DEFAULT 0,
                    prompt_tokens INTEGER NOT NULL DEFAULT 0,
                    completion_tokens INTEGER NOT NULL DEFAULT 0,
                    cached_tokens INTEGER NOT NULL DEFAULT 0,
                    estimated_credits REAL NOT NULL DEFAULT 0,
                    duration_ms INTEGER NOT NULL DEFAULT 0,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    FOREIGN KEY(session_id) REFERENCES sessions(id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS session_plans (
                    id TEXT PRIMARY KEY,
                    session_id TEXT NOT NULL,
                    state TEXT NOT NULL,
                    title TEXT NOT NULL,
                    plan_markdown TEXT NOT NULL,
                    tasks_json TEXT NOT NULL,
                    cleared_context_on_approve INTEGER NOT NULL DEFAULT 0,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    FOREIGN KEY(session_id) REFERENCES sessions(id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS trusted_workspace_hooks (
                    workspace_path TEXT NOT NULL,
                    hooks_file_path TEXT NOT NULL,
                    sha256_hash TEXT NOT NULL,
                    trusted_at TEXT NOT NULL,
                    PRIMARY KEY(workspace_path, hooks_file_path)
                );

                CREATE TABLE IF NOT EXISTS trusted_workspaces (
                    path_key TEXT PRIMARY KEY,
                    canonical_path TEXT NOT NULL,
                    trusted INTEGER NOT NULL DEFAULT 1,
                    trusted_at TEXT NOT NULL,
                    note TEXT NULL
                );

                CREATE VIRTUAL TABLE IF NOT EXISTS memories_fts USING fts5(
                    memory_id UNINDEXED,
                    title,
                    content,
                    subject_key,
                    search_tokens
                );

                CREATE TABLE IF NOT EXISTS knowledge_chunks (
                    id TEXT PRIMARY KEY,
                    doc_id TEXT NOT NULL,
                    chunk_index INTEGER NOT NULL,
                    heading TEXT NOT NULL DEFAULT '',
                    content TEXT NOT NULL,
                    content_hash TEXT NOT NULL,
                    embedding_blob BLOB NULL,
                    title TEXT NOT NULL DEFAULT '',
                    path TEXT NOT NULL DEFAULT '',
                    workspace_id TEXT NULL,
                    search_tokens TEXT NOT NULL DEFAULT '',
                    indexed_at TEXT NOT NULL DEFAULT '',
                    FOREIGN KEY(doc_id) REFERENCES knowledge_docs(id) ON DELETE CASCADE
                );

                CREATE VIRTUAL TABLE IF NOT EXISTS knowledge_chunks_fts USING fts5(
                    chunk_id UNINDEXED,
                    doc_id UNINDEXED,
                    heading,
                    content,
                    search_tokens
                );

                CREATE TABLE IF NOT EXISTS mcp_tool_catalog (
                    qualified_name TEXT PRIMARY KEY,
                    server_name TEXT NOT NULL,
                    tool_name TEXT NOT NULL,
                    description TEXT NOT NULL,
                    schema_json TEXT NOT NULL,
                    schema_hash TEXT NOT NULL,
                    param_names TEXT NOT NULL DEFAULT '',
                    read_only_hint INTEGER NOT NULL DEFAULT 0,
                    destructive_hint INTEGER NOT NULL DEFAULT 0,
                    updated_at TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_messages_session ON messages(session_id, created_at);
                CREATE INDEX IF NOT EXISTS idx_traces_session ON tool_traces(session_id, created_at);
                CREATE INDEX IF NOT EXISTS idx_turn_usage_session ON turn_usage_logs(session_id, step_index);
                CREATE INDEX IF NOT EXISTS idx_memories_updated ON memories(updated_at DESC);
                CREATE INDEX IF NOT EXISTS idx_automation_runs_aid ON automation_runs(automation_id, started_at DESC);
                CREATE INDEX IF NOT EXISTS idx_compaction_checkpoints_session ON compaction_checkpoints(session_id, created_at DESC);
                CREATE INDEX IF NOT EXISTS idx_subagent_runs_session ON subagent_runs(session_id, created_at DESC);
                CREATE INDEX IF NOT EXISTS idx_session_plans_session ON session_plans(session_id, updated_at DESC);
                CREATE INDEX IF NOT EXISTS idx_knowledge_chunks_doc ON knowledge_chunks(doc_id, chunk_index);
                CREATE INDEX IF NOT EXISTS idx_mcp_tool_catalog_server ON mcp_tool_catalog(server_name, tool_name);
                CREATE INDEX IF NOT EXISTS idx_file_snapshots_path_key ON file_snapshots(path_key, undone, created_at);
                """;
            cmd.ExecuteNonQuery();

            EnsureColumnExists(conn, "sessions", "work_mode", "TEXT NOT NULL DEFAULT 'standard'");
            EnsureColumnExists(conn, "sessions", "active_epoch_id", "TEXT NULL");
            EnsureColumnExists(conn, "sessions", "prompt_cache_key", "TEXT NULL");
            EnsureColumnExists(conn, "sessions", "active_plan_json", "TEXT NULL");
            EnsureColumnExists(conn, "sessions", "working_state_json", "TEXT NULL");
            EnsureColumnExists(conn, "sessions", "session_kind", "TEXT NOT NULL DEFAULT 'chat'");
            EnsureColumnExists(conn, "sessions", "automation_run_id", "TEXT NULL");

            EnsureColumnExists(conn, "messages", "epoch_id", "TEXT NULL");
            EnsureColumnExists(conn, "messages", "status", "TEXT NOT NULL DEFAULT 'completed'");
            EnsureColumnExists(conn, "messages", "estimated_tokens", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(conn, "messages", "spill_file_path", "TEXT NULL");
            EnsureColumnExists(conn, "messages", "pinned", "INTEGER NOT NULL DEFAULT 0");

            EnsureColumnExists(conn, "tool_traces", "snapshot_id", "TEXT NULL");
            EnsureColumnExists(conn, "tool_traces", "subagent_id", "TEXT NULL");
            EnsureColumnExists(conn, "turn_usage_logs", "subagent_id", "TEXT NULL");
            EnsureColumnExists(conn, "turn_usage_logs", "cache_write_tokens", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(conn, "turn_usage_logs", "compaction_tier_applied", "INTEGER NULL");

            EnsureColumnExists(conn, "subagent_runs", "allowed_tools_json", "TEXT NULL");
            EnsureColumnExists(conn, "subagent_runs", "disallowed_tools_json", "TEXT NULL");
            EnsureColumnExists(conn, "subagent_runs", "allowed_paths_json", "TEXT NULL");

            EnsureColumnExists(conn, "automations", "time_zone_id", "TEXT NOT NULL DEFAULT 'Local'");
            EnsureColumnExists(conn, "automations", "misfire_policy", "TEXT NOT NULL DEFAULT 'fire_once'");
            EnsureColumnExists(conn, "automations", "misfire_window_minutes", "INTEGER NOT NULL DEFAULT 120");
            EnsureColumnExists(conn, "automations", "model_id", "TEXT NULL");
            EnsureColumnExists(conn, "automations", "expert_id", "TEXT NULL");
            EnsureColumnExists(conn, "automations", "permission_mode", "TEXT NOT NULL DEFAULT 'read_only'");
            EnsureColumnExists(conn, "automations", "max_steps_per_run", "INTEGER NOT NULL DEFAULT 15");
            EnsureColumnExists(conn, "automations", "max_credits_per_run", "REAL NOT NULL DEFAULT 20.0");
            EnsureColumnExists(conn, "automations", "daily_credits_cap", "REAL NOT NULL DEFAULT 50.0");
            EnsureColumnExists(conn, "automations", "timeout_seconds", "INTEGER NOT NULL DEFAULT 300");
            EnsureColumnExists(conn, "automations", "max_consecutive_failures", "INTEGER NOT NULL DEFAULT 3");
            EnsureColumnExists(conn, "automations", "consecutive_failures", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(conn, "automations", "notify_on_complete", "INTEGER NOT NULL DEFAULT 1");
            EnsureColumnExists(conn, "automations", "notify_on_error", "INTEGER NOT NULL DEFAULT 1");

            EnsureColumnExists(conn, "automation_runs", "scheduled_fire_at", "TEXT NULL");
            EnsureColumnExists(conn, "automation_runs", "trigger_source", "TEXT NOT NULL DEFAULT 'schedule'");
            EnsureColumnExists(conn, "automation_runs", "session_id", "TEXT NULL");
            EnsureColumnExists(conn, "automation_runs", "turn_id", "TEXT NULL");
            EnsureColumnExists(conn, "automation_runs", "model_id", "TEXT NULL");
            EnsureColumnExists(conn, "automation_runs", "steps_executed", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(conn, "automation_runs", "prompt_tokens", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(conn, "automation_runs", "completion_tokens", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(conn, "automation_runs", "estimated_credits", "REAL NOT NULL DEFAULT 0");
            EnsureColumnExists(conn, "automation_runs", "stop_reason", "TEXT NULL");

            EnsureColumnExists(conn, "memories", "scope", "TEXT NOT NULL DEFAULT 'workspace'");
            EnsureColumnExists(conn, "memories", "subject_key", "TEXT NULL");
            EnsureColumnExists(conn, "memories", "title", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, "memories", "confidence", "REAL NOT NULL DEFAULT 0.85");
            EnsureColumnExists(conn, "memories", "status", "TEXT NOT NULL DEFAULT 'active'");
            EnsureColumnExists(conn, "memories", "superseded_by", "TEXT NULL");
            EnsureColumnExists(conn, "memories", "effective_date", "TEXT NULL");
            EnsureColumnExists(conn, "memories", "evidence_json", "TEXT NULL");
            EnsureColumnExists(conn, "memories", "hit_count", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(conn, "memories", "last_hit_at", "TEXT NULL");
            EnsureColumnExists(conn, "memories", "search_tokens", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, "memories", "evolution_category", "TEXT NULL");

            EnsureColumnExists(conn, "knowledge_docs", "content_hash", "TEXT NULL");
            EnsureColumnExists(conn, "file_snapshots", "path_key", "TEXT NULL");
            EnsureColumnExists(conn, "knowledge_chunks", "title", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, "knowledge_chunks", "path", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, "knowledge_chunks", "workspace_id", "TEXT NULL");
            EnsureColumnExists(conn, "knowledge_chunks", "search_tokens", "TEXT NOT NULL DEFAULT ''");
            EnsureColumnExists(conn, "knowledge_chunks", "indexed_at", "TEXT NOT NULL DEFAULT ''");

            using var idxCmd = conn.CreateCommand();
            idxCmd.CommandText = """
                CREATE UNIQUE INDEX IF NOT EXISTS uq_automation_runs_slot
                    ON automation_runs(automation_id, scheduled_fire_at)
                    WHERE scheduled_fire_at IS NOT NULL;
                CREATE UNIQUE INDEX IF NOT EXISTS uq_memories_active_subject
                    ON memories(scope, COALESCE(workspace_id, ''), subject_key)
                    WHERE status = 'active' AND subject_key IS NOT NULL;
                """;
            idxCmd.ExecuteNonQuery();
        }
    }

    private static void EnsureColumnExists(SqliteConnection conn, string table, string column, string definition)
    {
        using var check = conn.CreateCommand();
        check.CommandText = $"PRAGMA table_info({table});";
        using var reader = check.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }
        reader.Close();

        using var alter = conn.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        alter.ExecuteNonQuery();
    }

    public IReadOnlyList<ExpertDto> ListExperts()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, name, description, system_prompt, default_model, enabled_skills_json, enabled_mcps_json, knowledge_scope, created_at
            FROM experts
            ORDER BY created_at DESC;
            """;

        using var reader = cmd.ExecuteReader();
        var list = new List<ExpertDto>();
        while (reader.Read())
        {
            list.Add(ReadExpert(reader));
        }
        return list;
    }

    public ExpertDto? GetExpert(string id)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, name, description, system_prompt, default_model, enabled_skills_json, enabled_mcps_json, knowledge_scope, created_at
            FROM experts
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", id);

        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadExpert(reader) : null;
    }

    public ExpertDto UpsertExpert(ExpertSaveRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            throw new ArgumentException("Expert name is required.", nameof(request));
        }

        var id = string.IsNullOrWhiteSpace(request.Id) ? Guid.NewGuid().ToString("N") : request.Id.Trim();
        var existing = GetExpert(id);
        var createdAt = existing?.CreatedAt ?? DateTimeOffset.UtcNow;
        var skillsJson = JsonSerializer.Serialize(request.EnabledSkills ?? [], RpcJsonOptions.Default);
        var mcpsJson = JsonSerializer.Serialize(request.EnabledMcps ?? [], RpcJsonOptions.Default);

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO experts (id, name, description, system_prompt, default_model, enabled_skills_json, enabled_mcps_json, knowledge_scope, created_at)
                VALUES ($id, $name, $desc, $prompt, $model, $skills, $mcps, $scope, $created)
                ON CONFLICT(id) DO UPDATE SET
                    name = excluded.name,
                    description = excluded.description,
                    system_prompt = excluded.system_prompt,
                    default_model = excluded.default_model,
                    enabled_skills_json = excluded.enabled_skills_json,
                    enabled_mcps_json = excluded.enabled_mcps_json,
                    knowledge_scope = excluded.knowledge_scope;
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$name", request.Name.Trim());
            cmd.Parameters.AddWithValue("$desc", request.Description ?? string.Empty);
            cmd.Parameters.AddWithValue("$prompt", request.SystemPrompt ?? string.Empty);
            cmd.Parameters.AddWithValue("$model", (object?)request.DefaultModel ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$skills", skillsJson);
            cmd.Parameters.AddWithValue("$mcps", mcpsJson);
            cmd.Parameters.AddWithValue("$scope", (object?)request.KnowledgeScope ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$created", FormatTime(createdAt));
            cmd.ExecuteNonQuery();
        }

        return GetExpert(id)!;
    }

    public bool DeleteExpert(string id)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM experts WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    private static ExpertDto ReadExpert(SqliteDataReader reader)
    {
        var skills = JsonSerializer.Deserialize<List<string>>(reader.GetString(5), RpcJsonOptions.Default) ?? [];
        var mcps = JsonSerializer.Deserialize<List<string>>(reader.GetString(6), RpcJsonOptions.Default) ?? [];
        return new ExpertDto(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            skills,
            mcps,
            reader.IsDBNull(7) ? null : reader.GetString(7),
            ParseTime(reader.GetString(8)));
    }

    // --- Memories ---

    public IReadOnlyList<MemoryDto> ListMemories(string? workspaceId = null, int limit = 50)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, category, content, workspace_id, created_at, updated_at
            FROM memories
            WHERE status = 'active'
              AND ($ws IS NULL OR workspace_id IS NULL OR workspace_id = $ws)
            ORDER BY updated_at DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$ws", (object?)workspaceId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 200));

        using var reader = cmd.ExecuteReader();
        var list = new List<MemoryDto>();
        while (reader.Read())
        {
            list.Add(ReadMemory(reader));
        }
        return list;
    }

    public IReadOnlyList<MemoryDto> SearchMemories(string? query, string? category = null, string? workspaceId = null, int limit = 20)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, category, content, workspace_id, created_at, updated_at
            FROM memories
            WHERE status = 'active'
              AND ($q IS NULL OR content LIKE '%' || $q || '%')
              AND ($cat IS NULL OR category = $cat)
              AND ($ws IS NULL OR workspace_id IS NULL OR workspace_id = $ws)
            ORDER BY updated_at DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$q", string.IsNullOrWhiteSpace(query) ? DBNull.Value : query.Trim());
        cmd.Parameters.AddWithValue("$cat", string.IsNullOrWhiteSpace(category) ? DBNull.Value : category.Trim());
        cmd.Parameters.AddWithValue("$ws", string.IsNullOrWhiteSpace(workspaceId) ? DBNull.Value : workspaceId.Trim());
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 200));

        using var reader = cmd.ExecuteReader();
        var list = new List<MemoryDto>();
        while (reader.Read())
        {
            list.Add(ReadMemory(reader));
        }
        return list;
    }

    public MemoryDto SaveMemory(MemorySaveRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Content))
        {
            throw new ArgumentException("Memory content is required.", nameof(request));
        }

        var category = MemoryCategories.IsValid(request.Category) ? request.Category : MemoryCategories.Fact;
        var id = string.IsNullOrWhiteSpace(request.Id) ? Guid.NewGuid().ToString("N") : request.Id.Trim();
        var trimmedContent = request.Content.Trim();
        var scope = string.IsNullOrWhiteSpace(request.WorkspaceId) ? MemoryScopes.Global : MemoryScopes.Workspace;
        var ws = scope == MemoryScopes.Global ? null : request.WorkspaceId;
        var now = DateTimeOffset.UtcNow;
        var nowStr = FormatTime(now);

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            string? existingSubjectKey = null;
            using (var checkCmd = conn.CreateCommand())
            {
                checkCmd.Transaction = tx;
                checkCmd.CommandText = "SELECT subject_key FROM memories WHERE id = $id LIMIT 1;";
                checkCmd.Parameters.AddWithValue("$id", id);
                var scalar = checkCmd.ExecuteScalar();
                existingSubjectKey = scalar is null || scalar == DBNull.Value ? null : scalar.ToString();
            }

            if (!string.IsNullOrWhiteSpace(existingSubjectKey))
            {
                SupersedeConflictingSubjectRows(conn, tx, id, scope, ws, existingSubjectKey, nowStr);
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO memories (id, category, content, workspace_id, status, scope, created_at, updated_at)
                    VALUES ($id, $cat, $content, $ws, 'active', $scope, $now, $now)
                    ON CONFLICT(id) DO UPDATE SET
                        category = excluded.category,
                        content = excluded.content,
                        workspace_id = excluded.workspace_id,
                        scope = excluded.scope,
                        status = 'active',
                        superseded_by = NULL,
                        updated_at = excluded.updated_at;
                    """;
                cmd.Parameters.AddWithValue("$id", id);
                cmd.Parameters.AddWithValue("$cat", category);
                cmd.Parameters.AddWithValue("$content", trimmedContent);
                cmd.Parameters.AddWithValue("$ws", (object?)ws ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$scope", scope);
                cmd.Parameters.AddWithValue("$now", nowStr);
                cmd.ExecuteNonQuery();
            }

            var tokens = string.Join(' ', ToolSearchIndex.Tokenize(trimmedContent));
            SyncMemoryFts(conn, tx, id, string.Empty, trimmedContent, existingSubjectKey ?? string.Empty, tokens, active: true);
            tx.Commit();
        }

        return GetMemory(id)!;
    }

    public MemoryDto? GetMemory(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, category, content, workspace_id, created_at, updated_at
            FROM memories
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", id.Trim());
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadMemory(reader) : null;
    }

    public bool DeleteMemory(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        var trimmedId = id.Trim();
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using (var delFts = conn.CreateCommand())
            {
                delFts.Transaction = tx;
                delFts.CommandText = "DELETE FROM memories_fts WHERE memory_id = $id;";
                delFts.Parameters.AddWithValue("$id", trimmedId);
                delFts.ExecuteNonQuery();
            }

            int affected;
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM memories WHERE id = $id;";
                cmd.Parameters.AddWithValue("$id", trimmedId);
                affected = cmd.ExecuteNonQuery();
            }

            tx.Commit();
            return affected > 0;
        }
    }

    private static MemoryDto ReadMemory(SqliteDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.IsDBNull(3) ? null : reader.GetString(3),
        ParseTime(reader.GetString(4)),
        ParseTime(reader.GetString(5)));

    // --- Knowledge Base (FTS5) ---

    public KnowledgeDocDto? GetKnowledgeDocByPath(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return null;
        }

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, title, path, workspace_id, size_bytes, indexed_at FROM knowledge_docs WHERE path = $path COLLATE NOCASE LIMIT 1;";
        cmd.Parameters.AddWithValue("$path", fullPath.Trim());
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        return new KnowledgeDocDto(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetInt64(4),
            ParseTime(reader.GetString(5)));
    }

    public KnowledgeDocDto UpsertKnowledgeDoc(
        string title,
        string fullPath,
        string content,
        string? workspaceId,
        long sizeBytes,
        string? docId = null,
        string? contentHash = null)
    {
        var now = DateTimeOffset.UtcNow;
        var nowStr = FormatTime(now);
        string resolvedDocId;

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var findCmd = conn.CreateCommand();
            findCmd.CommandText = "SELECT id FROM knowledge_docs WHERE path = $path COLLATE NOCASE;";
            findCmd.Parameters.AddWithValue("$path", fullPath);
            var existingId = findCmd.ExecuteScalar()?.ToString();
            resolvedDocId = !string.IsNullOrWhiteSpace(existingId)
                ? existingId
                : (!string.IsNullOrWhiteSpace(docId) ? docId.Trim() : Guid.NewGuid().ToString("N"));

            using var tx = conn.BeginTransaction();
            using (var docCmd = conn.CreateCommand())
            {
                docCmd.Transaction = tx;
                docCmd.CommandText = """
                    INSERT INTO knowledge_docs (id, title, path, workspace_id, size_bytes, indexed_at, content_hash)
                    VALUES ($id, $title, $path, $ws, $size, $now, $hash)
                    ON CONFLICT(path) DO UPDATE SET
                        title = excluded.title,
                        workspace_id = excluded.workspace_id,
                        size_bytes = excluded.size_bytes,
                        indexed_at = excluded.indexed_at,
                        content_hash = COALESCE(excluded.content_hash, knowledge_docs.content_hash);
                    """;
                docCmd.Parameters.AddWithValue("$id", resolvedDocId);
                docCmd.Parameters.AddWithValue("$title", title);
                docCmd.Parameters.AddWithValue("$path", fullPath);
                docCmd.Parameters.AddWithValue("$ws", (object?)workspaceId ?? DBNull.Value);
                docCmd.Parameters.AddWithValue("$size", sizeBytes);
                docCmd.Parameters.AddWithValue("$now", nowStr);
                docCmd.Parameters.AddWithValue("$hash", (object?)contentHash ?? DBNull.Value);
                docCmd.ExecuteNonQuery();
            }

            using (var delFts = conn.CreateCommand())
            {
                delFts.Transaction = tx;
                delFts.CommandText = "DELETE FROM knowledge_fts WHERE doc_id = $id;";
                delFts.Parameters.AddWithValue("$id", resolvedDocId);
                delFts.ExecuteNonQuery();
            }

            using (var insFts = conn.CreateCommand())
            {
                insFts.Transaction = tx;
                insFts.CommandText = "INSERT INTO knowledge_fts (doc_id, title, content) VALUES ($id, $title, $content);";
                insFts.Parameters.AddWithValue("$id", resolvedDocId);
                insFts.Parameters.AddWithValue("$title", title);
                insFts.Parameters.AddWithValue("$content", content);
                insFts.ExecuteNonQuery();
            }

            tx.Commit();
        }

        return new KnowledgeDocDto(resolvedDocId, title, fullPath, workspaceId, sizeBytes, now);
    }

    public IReadOnlyList<KnowledgeDocDto> ListKnowledgeDocs()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, title, path, workspace_id, size_bytes, indexed_at FROM knowledge_docs ORDER BY indexed_at DESC;";
        using var reader = cmd.ExecuteReader();
        var list = new List<KnowledgeDocDto>();
        while (reader.Read())
        {
            list.Add(new KnowledgeDocDto(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetInt64(4),
                ParseTime(reader.GetString(5))));
        }
        return list;
    }

    public IReadOnlyList<KnowledgeSearchHitDto> SearchKnowledge(string query, int limit = 20, string? workspaceId = null)
    {
        var sanitized = SanitizeSearchQuery(query);
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            return [];
        }

        var clampedLimit = Math.Clamp(limit, 1, 100);
        var wsParam = string.IsNullOrWhiteSpace(workspaceId) ? null : workspaceId.Trim();
        var ftsQuery = BuildSafeFtsQuery(sanitized);

        using var conn = OpenConnection();
        if (!string.IsNullOrWhiteSpace(ftsQuery))
        {
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT d.id, d.title, d.path, snippet(knowledge_fts, 2, '[', ']', '...', 24) AS snip, bm25(knowledge_fts) AS rank
                    FROM knowledge_fts
                    JOIN knowledge_docs d ON d.id = knowledge_fts.doc_id
                    WHERE knowledge_fts MATCH $q
                      AND ($ws IS NULL OR d.workspace_id IS NULL OR d.workspace_id = $ws)
                    ORDER BY rank
                    LIMIT $limit;
                    """;
                cmd.Parameters.AddWithValue("$q", ftsQuery);
                cmd.Parameters.AddWithValue("$ws", (object?)wsParam ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$limit", clampedLimit);

                using var reader = cmd.ExecuteReader();
                var list = new List<KnowledgeSearchHitDto>();
                while (reader.Read())
                {
                    list.Add(new KnowledgeSearchHitDto(
                        reader.GetString(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
                        reader.GetDouble(4)));
                }

                if (list.Count > 0)
                {
                    return list;
                }
            }
            catch (SqliteException)
            {
                // Fall back to LIKE search below.
            }
        }

        return SearchKnowledgeLikeFallback(conn, sanitized, clampedLimit, wsParam);
    }

    public bool DeleteKnowledgeDoc(string docId)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using (var delFts = conn.CreateCommand())
            {
                delFts.Transaction = tx;
                delFts.CommandText = "DELETE FROM knowledge_fts WHERE doc_id = $id;";
                delFts.Parameters.AddWithValue("$id", docId);
                delFts.ExecuteNonQuery();
            }

            using (var delChunksFts = conn.CreateCommand())
            {
                delChunksFts.Transaction = tx;
                delChunksFts.CommandText = "DELETE FROM knowledge_chunks_fts WHERE doc_id = $id;";
                delChunksFts.Parameters.AddWithValue("$id", docId);
                delChunksFts.ExecuteNonQuery();
            }

            using (var delChunks = conn.CreateCommand())
            {
                delChunks.Transaction = tx;
                delChunks.CommandText = "DELETE FROM knowledge_chunks WHERE doc_id = $id;";
                delChunks.Parameters.AddWithValue("$id", docId);
                delChunks.ExecuteNonQuery();
            }

            int affected;
            using (var delDoc = conn.CreateCommand())
            {
                delDoc.Transaction = tx;
                delDoc.CommandText = "DELETE FROM knowledge_docs WHERE id = $id;";
                delDoc.Parameters.AddWithValue("$id", docId);
                affected = delDoc.ExecuteNonQuery();
            }

            tx.Commit();
            return affected > 0;
        }
    }

    private const int MaxFtsQueryTokens = 32;

    private static string SanitizeSearchQuery(string? rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery))
        {
            return string.Empty;
        }

        return rawQuery.Replace("\0", string.Empty, StringComparison.Ordinal).Trim();
    }

    private static string EscapeLikeTerm(string term)
        => term
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    private static string BuildSafeFtsQuery(string rawQuery)
    {
        var tokens = rawQuery
            .Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.Ordinal)
            .Take(MaxFtsQueryTokens)
            .Select(t => $"\"{t.Replace("\"", "\"\"")}\"");
        return string.Join(" AND ", tokens);
    }

    private static IReadOnlyList<KnowledgeSearchHitDto> SearchKnowledgeLikeFallback(
        SqliteConnection conn,
        string sanitizedQuery,
        int clampedLimit,
        string? wsParam)
    {
        var terms = sanitizedQuery
            .Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal)
            .Take(MaxFtsQueryTokens)
            .ToList();
        if (terms.Count == 0)
        {
            return [];
        }

        using var cmd = conn.CreateCommand();
        var whereClauses = new List<string>(terms.Count);
        for (var i = 0; i < terms.Count; i++)
        {
            var paramName = $"$t{i}";
            cmd.Parameters.AddWithValue(paramName, $"%{EscapeLikeTerm(terms[i])}%");
            whereClauses.Add($"(d.title LIKE {paramName} ESCAPE '\\' OR COALESCE(c.content, '') LIKE {paramName} ESCAPE '\\')");
        }

        cmd.CommandText = $"""
            SELECT d.id, d.title, d.path, COALESCE(c.content, d.title) AS snip
            FROM knowledge_docs d
            LEFT JOIN knowledge_chunks c ON c.doc_id = d.id
            WHERE ($ws IS NULL OR d.workspace_id IS NULL OR d.workspace_id = $ws)
              AND ({string.Join(" AND ", whereClauses)})
            GROUP BY d.id
            ORDER BY d.indexed_at DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$ws", (object?)wsParam ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$limit", clampedLimit);

        try
        {
            using var reader = cmd.ExecuteReader();
            var list = new List<KnowledgeSearchHitDto>();
            while (reader.Read())
            {
                var rawSnippet = reader.IsDBNull(3) ? string.Empty : reader.GetString(3).Trim().ReplaceLineEndings(" ");
                if (rawSnippet.Length > 220)
                {
                    rawSnippet = string.Concat(rawSnippet.AsSpan(0, 220), "...");
                }

                list.Add(new KnowledgeSearchHitDto(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    rawSnippet,
                    -1.0));
            }
            return list;
        }
        catch (SqliteException)
        {
            return [];
        }
    }

    // --- Wave 2: Context View Mutations ---

    public void UpsertContextViewMutations(string sessionId, string epochId, IReadOnlyList<ContextViewMutationRecord> mutations)
    {
        if (mutations is null || mutations.Count == 0)
        {
            return;
        }

        var nowStr = FormatTime(DateTimeOffset.UtcNow);
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            foreach (var mut in mutations)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO context_view_mutations (
                        id, session_id, epoch_id, target_message_id, tier, replacement_text, saved_tokens, created_at)
                    VALUES ($id, $sid, $eid, $mid, $tier, $text, $saved, $now)
                    ON CONFLICT(epoch_id, target_message_id) DO UPDATE SET
                        tier = excluded.tier,
                        replacement_text = excluded.replacement_text,
                        saved_tokens = excluded.saved_tokens;
                    """;
                cmd.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
                cmd.Parameters.AddWithValue("$sid", sessionId);
                cmd.Parameters.AddWithValue("$eid", epochId);
                cmd.Parameters.AddWithValue("$mid", mut.TargetMessageId);
                cmd.Parameters.AddWithValue("$tier", mut.Tier);
                cmd.Parameters.AddWithValue("$text", mut.ReplacementText);
                cmd.Parameters.AddWithValue("$saved", mut.SavedTokens);
                cmd.Parameters.AddWithValue("$now", nowStr);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public IReadOnlyDictionary<string, ContextViewMutationRecord> GetContextViewMutations(string sessionId, string epochId)
    {
        var dict = new Dictionary<string, ContextViewMutationRecord>(StringComparer.Ordinal);
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT target_message_id, tier, replacement_text, saved_tokens
            FROM context_view_mutations
            WHERE session_id = $sid AND epoch_id = $eid;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$eid", epochId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var mid = reader.GetString(0);
            dict[mid] = new ContextViewMutationRecord(
                mid,
                reader.GetInt32(1),
                reader.GetString(2),
                reader.GetInt32(3));
        }
        return dict;
    }

    // --- Wave 2: Subagent Runs ---

    public void SaveSubagentRun(SubagentRunRecordDto record)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO subagent_runs (
                    id, session_id, turn_id, parent_tool_call_id, role, preset, model_id,
                    workspace_scope, status, task_prompt, final_result, messages_json,
                    steps_executed, prompt_tokens, completion_tokens, cached_tokens,
                    estimated_credits, duration_ms, created_at, updated_at,
                    allowed_tools_json, disallowed_tools_json, allowed_paths_json)
                VALUES (
                    $id, $sid, $tid, $ptcid, $role, $preset, $model,
                    $scope, $status, $prompt, $result, $msgs,
                    $steps, $pt, $ct, $cached,
                    $credits, $dur, $created, $updated,
                    $allowedTools, $disallowedTools, $allowedPaths)
                ON CONFLICT(id) DO UPDATE SET
                    status = excluded.status,
                    final_result = excluded.final_result,
                    messages_json = excluded.messages_json,
                    steps_executed = excluded.steps_executed,
                    prompt_tokens = excluded.prompt_tokens,
                    completion_tokens = excluded.completion_tokens,
                    cached_tokens = excluded.cached_tokens,
                    estimated_credits = excluded.estimated_credits,
                    duration_ms = excluded.duration_ms,
                    updated_at = excluded.updated_at,
                    allowed_tools_json = COALESCE(excluded.allowed_tools_json, subagent_runs.allowed_tools_json),
                    disallowed_tools_json = COALESCE(excluded.disallowed_tools_json, subagent_runs.disallowed_tools_json),
                    allowed_paths_json = COALESCE(excluded.allowed_paths_json, subagent_runs.allowed_paths_json);
                """;
            cmd.Parameters.AddWithValue("$id", record.Id);
            cmd.Parameters.AddWithValue("$sid", record.SessionId);
            cmd.Parameters.AddWithValue("$tid", record.TurnId);
            cmd.Parameters.AddWithValue("$ptcid", record.ParentToolCallId);
            cmd.Parameters.AddWithValue("$role", record.Role);
            cmd.Parameters.AddWithValue("$preset", (object?)record.Preset ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$model", record.ModelId);
            cmd.Parameters.AddWithValue("$scope", record.WorkspaceScope);
            cmd.Parameters.AddWithValue("$status", record.Status);
            cmd.Parameters.AddWithValue("$prompt", record.TaskPrompt);
            cmd.Parameters.AddWithValue("$result", (object?)record.FinalResult ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$msgs", record.MessagesJson);
            cmd.Parameters.AddWithValue("$steps", record.StepsExecuted);
            cmd.Parameters.AddWithValue("$pt", record.PromptTokens);
            cmd.Parameters.AddWithValue("$ct", record.CompletionTokens);
            cmd.Parameters.AddWithValue("$cached", record.CachedTokens);
            cmd.Parameters.AddWithValue("$credits", record.EstimatedCredits);
            cmd.Parameters.AddWithValue("$dur", record.DurationMs);
            cmd.Parameters.AddWithValue("$created", FormatTime(record.CreatedAt));
            cmd.Parameters.AddWithValue("$updated", FormatTime(record.UpdatedAt));
            cmd.Parameters.AddWithValue("$allowedTools", (object?)SerializeOptionalStringList(record.AllowedTools) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$disallowedTools", (object?)SerializeOptionalStringList(record.DisallowedTools) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$allowedPaths", (object?)SerializeOptionalStringList(record.AllowedPaths) ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    public SubagentRunRecordDto? GetSubagentRun(string subagentId)
    {
        if (string.IsNullOrWhiteSpace(subagentId))
        {
            return null;
        }

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, session_id, turn_id, parent_tool_call_id, role, preset, model_id,
                   workspace_scope, status, task_prompt, final_result, messages_json,
                   steps_executed, prompt_tokens, completion_tokens, cached_tokens,
                   estimated_credits, duration_ms, created_at, updated_at,
                   allowed_tools_json, disallowed_tools_json, allowed_paths_json
            FROM subagent_runs
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", subagentId.Trim());
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadSubagentRun(reader) : null;
    }

    public IReadOnlyList<SubagentRunRecordDto> ListSubagentRuns(string sessionId, string? turnId = null)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = string.IsNullOrWhiteSpace(turnId)
            ? """
              SELECT id, session_id, turn_id, parent_tool_call_id, role, preset, model_id,
                     workspace_scope, status, task_prompt, final_result, messages_json,
                     steps_executed, prompt_tokens, completion_tokens, cached_tokens,
                     estimated_credits, duration_ms, created_at, updated_at,
                     allowed_tools_json, disallowed_tools_json, allowed_paths_json
              FROM subagent_runs
              WHERE session_id = $sid
              ORDER BY created_at ASC;
              """
            : """
              SELECT id, session_id, turn_id, parent_tool_call_id, role, preset, model_id,
                     workspace_scope, status, task_prompt, final_result, messages_json,
                     steps_executed, prompt_tokens, completion_tokens, cached_tokens,
                     estimated_credits, duration_ms, created_at, updated_at,
                     allowed_tools_json, disallowed_tools_json, allowed_paths_json
              FROM subagent_runs
              WHERE session_id = $sid AND turn_id = $tid
              ORDER BY created_at ASC;
              """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        if (!string.IsNullOrWhiteSpace(turnId))
        {
            cmd.Parameters.AddWithValue("$tid", turnId);
        }
        using var reader = cmd.ExecuteReader();
        var list = new List<SubagentRunRecordDto>();
        while (reader.Read())
        {
            list.Add(ReadSubagentRun(reader));
        }
        return list;
    }

    private static SubagentRunRecordDto ReadSubagentRun(SqliteDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.GetString(6),
        reader.GetString(7),
        reader.GetString(8),
        reader.GetString(9),
        reader.IsDBNull(10) ? null : reader.GetString(10),
        reader.GetString(11),
        reader.GetInt32(12),
        reader.GetInt32(13),
        reader.GetInt32(14),
        reader.GetInt32(15),
        reader.GetDouble(16),
        reader.GetInt64(17),
        ParseTime(reader.GetString(18)),
        ParseTime(reader.GetString(19)),
        reader.IsDBNull(20) ? null : DeserializeOptionalStringList(reader.GetString(20)),
        reader.IsDBNull(21) ? null : DeserializeOptionalStringList(reader.GetString(21)),
        reader.IsDBNull(22) ? null : DeserializeOptionalStringList(reader.GetString(22)));

    private static string? SerializeOptionalStringList(IReadOnlyList<string>? items)
        => items is null ? null : JsonSerializer.Serialize(items, RpcJsonOptions.Default);

    private static IReadOnlyList<string>? DeserializeOptionalStringList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json, RpcJsonOptions.Default);
        }
        catch
        {
            return null;
        }
    }

    // --- Wave 2: Session Plans & TaskGraph ---

    public void SaveSessionPlan(SessionPlanDto plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var tasksJson = JsonSerializer.Serialize(plan.Tasks ?? [], RpcJsonOptions.Default);
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO session_plans (
                    id, session_id, state, title, plan_markdown, tasks_json, cleared_context_on_approve, created_at, updated_at)
                VALUES ($id, $sid, $state, $title, $md, $tasks, $cleared, $created, $updated)
                ON CONFLICT(id) DO UPDATE SET
                    state = excluded.state,
                    title = excluded.title,
                    plan_markdown = excluded.plan_markdown,
                    tasks_json = excluded.tasks_json,
                    cleared_context_on_approve = excluded.cleared_context_on_approve,
                    updated_at = excluded.updated_at;
                """;
            cmd.Parameters.AddWithValue("$id", plan.Id);
            cmd.Parameters.AddWithValue("$sid", plan.SessionId);
            cmd.Parameters.AddWithValue("$state", plan.State);
            cmd.Parameters.AddWithValue("$title", plan.Title);
            cmd.Parameters.AddWithValue("$md", plan.PlanMarkdown);
            cmd.Parameters.AddWithValue("$tasks", tasksJson);
            cmd.Parameters.AddWithValue("$cleared", plan.ClearedContextOnApprove ? 1 : 0);
            cmd.Parameters.AddWithValue("$created", FormatTime(plan.CreatedAt));
            cmd.Parameters.AddWithValue("$updated", FormatTime(plan.UpdatedAt));
            cmd.ExecuteNonQuery();
        }
    }

    public SessionPlanDto? GetSessionPlan(string planId)
    {
        if (string.IsNullOrWhiteSpace(planId))
        {
            return null;
        }

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, session_id, state, title, plan_markdown, tasks_json, cleared_context_on_approve, created_at, updated_at
            FROM session_plans
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", planId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadSessionPlan(reader) : null;
    }

    public SessionPlanDto? GetLatestSessionPlan(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, session_id, state, title, plan_markdown, tasks_json, cleared_context_on_approve, created_at, updated_at
            FROM session_plans
            WHERE session_id = $sid
            ORDER BY updated_at DESC, rowid DESC
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadSessionPlan(reader) : null;
    }

    private static SessionPlanDto ReadSessionPlan(SqliteDataReader reader)
    {
        var tasks = JsonSerializer.Deserialize<List<TaskNodeDto>>(reader.GetString(5), RpcJsonOptions.Default) ?? [];
        return new SessionPlanDto(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            tasks,
            reader.GetInt32(6) != 0,
            ParseTime(reader.GetString(7)),
            ParseTime(reader.GetString(8)));
    }

    // --- Wave 2: Trusted Workspace Hooks ---

    private static string NormalizeTrustedHookPath(string rawPath, string fallback = ".")
    {
        var candidate = string.IsNullOrWhiteSpace(rawPath) ? fallback : rawPath;
        var canonical = PathKey.Normalize(candidate);
        return OperatingSystem.IsWindows()
            ? canonical.ToLowerInvariant()
            : canonical;
    }

    public string? GetTrustedWorkspaceHookHash(string workspacePath, string hooksFilePath)
    {
        var normWs = NormalizeTrustedHookPath(workspacePath);
        var normFile = NormalizeTrustedHookPath(hooksFilePath, hooksFilePath);

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT sha256_hash
            FROM trusted_workspace_hooks
            WHERE workspace_path = $ws AND hooks_file_path = $file;
            """;
        cmd.Parameters.AddWithValue("$ws", normWs);
        cmd.Parameters.AddWithValue("$file", normFile);
        var result = cmd.ExecuteScalar();
        return result is DBNull or null ? null : result.ToString();
    }

    public void TrustWorkspaceHooks(string workspacePath, string hooksFilePath, string sha256Hash)
    {
        var normWs = NormalizeTrustedHookPath(workspacePath);
        var normFile = NormalizeTrustedHookPath(hooksFilePath, hooksFilePath);
        var nowStr = FormatTime(DateTimeOffset.UtcNow);

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO trusted_workspace_hooks (workspace_path, hooks_file_path, sha256_hash, trusted_at)
                VALUES ($ws, $file, $hash, $now)
                ON CONFLICT(workspace_path, hooks_file_path) DO UPDATE SET
                    sha256_hash = excluded.sha256_hash,
                    trusted_at = excluded.trusted_at;
                """;
            cmd.Parameters.AddWithValue("$ws", normWs);
            cmd.Parameters.AddWithValue("$file", normFile);
            cmd.Parameters.AddWithValue("$hash", sha256Hash);
            cmd.Parameters.AddWithValue("$now", nowStr);
            cmd.ExecuteNonQuery();
        }
    }

    public void RevokeWorkspaceHooks(string workspacePath, string hooksFilePath)
    {
        var normWs = NormalizeTrustedHookPath(workspacePath);
        var normFile = NormalizeTrustedHookPath(hooksFilePath, hooksFilePath);

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM trusted_workspace_hooks WHERE workspace_path = $ws AND hooks_file_path = $file;";
            cmd.Parameters.AddWithValue("$ws", normWs);
            cmd.Parameters.AddWithValue("$file", normFile);
            cmd.ExecuteNonQuery();
        }
    }

    // --- T7-04: Workspace Trust Boundaries ---

    private static bool TryBuildWorkspaceTrustKey(string? workspacePath, out string pathKey, out string canonicalPath)
    {
        pathKey = string.Empty;
        if (!PathKey.TryNormalize(workspacePath, out canonicalPath))
        {
            return false;
        }

        pathKey = OperatingSystem.IsWindows()
            ? canonicalPath.ToLowerInvariant()
            : canonicalPath;
        return true;
    }

    public WorkspaceTrustRecord? GetWorkspaceTrust(string workspacePath)
    {
        if (!TryBuildWorkspaceTrustKey(workspacePath, out var pathKey, out _))
        {
            return null;
        }

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT path_key, canonical_path, trusted, trusted_at, note
            FROM trusted_workspaces
            WHERE path_key = $key;
            """;
        cmd.Parameters.AddWithValue("$key", pathKey);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        return new WorkspaceTrustRecord(
            PathKey: reader.GetString(0),
            CanonicalPath: reader.GetString(1),
            Trusted: reader.GetInt32(2) != 0,
            TrustedAtUtc: ParseTime(reader.GetString(3)),
            Note: reader.IsDBNull(4) ? null : reader.GetString(4));
    }

    public bool IsWorkspaceTrusted(string workspacePath)
        => GetWorkspaceTrust(workspacePath)?.Trusted == true;

    public WorkspaceTrustRecord SetWorkspaceTrust(string workspacePath, bool trusted, string? note = null)
    {
        var canonicalPath = PathKey.Normalize(workspacePath);
        var pathKey = OperatingSystem.IsWindows()
            ? canonicalPath.ToLowerInvariant()
            : canonicalPath;
        var now = DateTimeOffset.UtcNow;
        var nowStr = FormatTime(now);
        var normalizedNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO trusted_workspaces (path_key, canonical_path, trusted, trusted_at, note)
                VALUES ($key, $canon, $trusted, $now, $note)
                ON CONFLICT(path_key) DO UPDATE SET
                    canonical_path = excluded.canonical_path,
                    trusted = excluded.trusted,
                    trusted_at = excluded.trusted_at,
                    note = excluded.note;
                """;
            cmd.Parameters.AddWithValue("$key", pathKey);
            cmd.Parameters.AddWithValue("$canon", canonicalPath);
            cmd.Parameters.AddWithValue("$trusted", trusted ? 1 : 0);
            cmd.Parameters.AddWithValue("$now", nowStr);
            cmd.Parameters.AddWithValue("$note", (object?)normalizedNote ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }

        return new WorkspaceTrustRecord(pathKey, canonicalPath, trusted, now, normalizedNote);
    }

    // --- Automations ---

    private const string SelectAutomationColumns = """
        id, name, prompt, schedule, workspace_id, enabled, last_run_at, next_run_at, created_at,
        time_zone_id, misfire_policy, misfire_window_minutes, model_id, expert_id, permission_mode,
        max_steps_per_run, max_credits_per_run, daily_credits_cap, timeout_seconds,
        max_consecutive_failures, consecutive_failures, notify_on_complete, notify_on_error
        """;

    public IReadOnlyList<AutomationDto> ListAutomations()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT {SelectAutomationColumns}
            FROM automations
            ORDER BY created_at DESC;
            """;
        using var reader = cmd.ExecuteReader();
        var list = new List<AutomationDto>();
        while (reader.Read())
        {
            list.Add(ReadAutomation(reader));
        }
        return list;
    }

    public AutomationDto? GetAutomation(string id)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT {SelectAutomationColumns}
            FROM automations
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadAutomation(reader) : null;
    }

    public AutomationDto SaveAutomation(AutomationSaveRequest request, DateTimeOffset? nextRunAt)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            throw new ArgumentException("Automation name is required.", nameof(request));
        }
        if (string.IsNullOrWhiteSpace(request.Prompt))
        {
            throw new ArgumentException("Automation prompt is required.", nameof(request));
        }

        var id = string.IsNullOrWhiteSpace(request.Id) ? Guid.NewGuid().ToString("N") : request.Id.Trim();
        var existing = GetAutomation(id);
        var createdAt = existing?.CreatedAt ?? DateTimeOffset.UtcNow;
        var tzId = string.IsNullOrWhiteSpace(request.TimeZoneId) ? "Local" : request.TimeZoneId.Trim();
        var misfirePolicy = string.IsNullOrWhiteSpace(request.MisfirePolicy) ? "fire_once" : request.MisfirePolicy.Trim().ToLowerInvariant();
        var misfireWindow = Math.Clamp(request.MisfireWindowMinutes, 0, 43_200);
        var permMode = PermissionModes.Normalize(request.PermissionMode);
        if (string.IsNullOrWhiteSpace(request.PermissionMode))
        {
            permMode = PermissionModes.ReadOnly;
        }
        var maxSteps = Math.Clamp(request.MaxStepsPerRun, 1, 100);
        var maxCreditsRun = request.MaxCreditsPerRun > 0 ? request.MaxCreditsPerRun : 20.0;
        var dailyCap = request.DailyCreditsCap > 0 ? request.DailyCreditsCap : 50.0;
        var timeoutSec = Math.Clamp(request.TimeoutSeconds, 10, 3600);
        var maxFailures = Math.Clamp(request.MaxConsecutiveFailures, 1, 20);

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO automations (
                    id, name, prompt, schedule, workspace_id, enabled, last_run_at, next_run_at, created_at,
                    time_zone_id, misfire_policy, misfire_window_minutes, model_id, expert_id, permission_mode,
                    max_steps_per_run, max_credits_per_run, daily_credits_cap, timeout_seconds,
                    max_consecutive_failures, consecutive_failures, notify_on_complete, notify_on_error)
                VALUES (
                    $id, $name, $prompt, $sched, $ws, $en, $last, $next, $created,
                    $tz, $mp, $mw, $model, $expert, $perm,
                    $maxSteps, $maxCred, $dailyCap, $timeout,
                    $maxFail, 0, $notifyOk, $notifyErr)
                ON CONFLICT(id) DO UPDATE SET
                    name = excluded.name,
                    prompt = excluded.prompt,
                    schedule = excluded.schedule,
                    workspace_id = excluded.workspace_id,
                    enabled = excluded.enabled,
                    next_run_at = excluded.next_run_at,
                    time_zone_id = excluded.time_zone_id,
                    misfire_policy = excluded.misfire_policy,
                    misfire_window_minutes = excluded.misfire_window_minutes,
                    model_id = excluded.model_id,
                    expert_id = excluded.expert_id,
                    permission_mode = excluded.permission_mode,
                    max_steps_per_run = excluded.max_steps_per_run,
                    max_credits_per_run = excluded.max_credits_per_run,
                    daily_credits_cap = excluded.daily_credits_cap,
                    timeout_seconds = excluded.timeout_seconds,
                    max_consecutive_failures = excluded.max_consecutive_failures,
                    notify_on_complete = excluded.notify_on_complete,
                    notify_on_error = excluded.notify_on_error;
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$name", request.Name.Trim());
            cmd.Parameters.AddWithValue("$prompt", request.Prompt.Trim());
            cmd.Parameters.AddWithValue("$sched", string.IsNullOrWhiteSpace(request.Schedule) ? "every:60m" : request.Schedule.Trim());
            cmd.Parameters.AddWithValue("$ws", (object?)request.WorkspaceId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$en", request.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$last", existing?.LastRunAt is not null ? FormatTime(existing.LastRunAt.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("$next", nextRunAt is not null ? FormatTime(nextRunAt.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("$created", FormatTime(createdAt));
            cmd.Parameters.AddWithValue("$tz", tzId);
            cmd.Parameters.AddWithValue("$mp", misfirePolicy);
            cmd.Parameters.AddWithValue("$mw", misfireWindow);
            cmd.Parameters.AddWithValue("$model", (object?)request.ModelId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$expert", (object?)request.ExpertId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$perm", permMode);
            cmd.Parameters.AddWithValue("$maxSteps", maxSteps);
            cmd.Parameters.AddWithValue("$maxCred", maxCreditsRun);
            cmd.Parameters.AddWithValue("$dailyCap", dailyCap);
            cmd.Parameters.AddWithValue("$timeout", timeoutSec);
            cmd.Parameters.AddWithValue("$maxFail", maxFailures);
            cmd.Parameters.AddWithValue("$notifyOk", request.NotifyOnComplete ? 1 : 0);
            cmd.Parameters.AddWithValue("$notifyErr", request.NotifyOnError ? 1 : 0);
            cmd.ExecuteNonQuery();
        }

        return GetAutomation(id)!;
    }

    public AutomationDto ToggleAutomation(string id, bool enabled, DateTimeOffset? nextRunAt)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE automations
                SET enabled = $en,
                    next_run_at = $next,
                    consecutive_failures = CASE WHEN $en = 1 THEN 0 ELSE consecutive_failures END
                WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$en", enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$next", nextRunAt is not null ? FormatTime(nextRunAt.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("$id", id);
            if (cmd.ExecuteNonQuery() == 0)
            {
                throw new KeyNotFoundException($"Automation '{id}' not found.");
            }
        }
        return GetAutomation(id)!;
    }

    public bool DeleteAutomation(string id)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM automations WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public void UpdateAutomationRunTimes(string id, DateTimeOffset lastRunAt, DateTimeOffset? nextRunAt)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE automations SET last_run_at = $last, next_run_at = $next WHERE id = $id;";
            cmd.Parameters.AddWithValue("$last", FormatTime(lastRunAt));
            cmd.Parameters.AddWithValue("$next", nextRunAt is not null ? FormatTime(nextRunAt.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    public void UpdateAutomationNextRun(string id, DateTimeOffset? nextRunAt)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE automations SET next_run_at = $next WHERE id = $id;";
            cmd.Parameters.AddWithValue("$next", nextRunAt is not null ? FormatTime(nextRunAt.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    public (int ConsecutiveFailures, bool AutoPaused) RecordAutomationOutcome(
        string id,
        bool succeeded,
        DateTimeOffset lastRunAt,
        DateTimeOffset? nextRunAt)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            if (succeeded)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    UPDATE automations
                    SET last_run_at = $last,
                        next_run_at = $next,
                        consecutive_failures = 0
                    WHERE id = $id;
                    """;
                cmd.Parameters.AddWithValue("$last", FormatTime(lastRunAt));
                cmd.Parameters.AddWithValue("$next", nextRunAt is not null ? FormatTime(nextRunAt.Value) : DBNull.Value);
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
                return (0, false);
            }

            int consecutive = 1;
            int maxAllowed = 3;
            using (var sel = conn.CreateCommand())
            {
                sel.CommandText = "SELECT consecutive_failures, max_consecutive_failures FROM automations WHERE id = $id;";
                sel.Parameters.AddWithValue("$id", id);
                using var r = sel.ExecuteReader();
                if (r.Read())
                {
                    consecutive = r.GetInt32(0) + 1;
                    maxAllowed = Math.Max(1, r.GetInt32(1));
                }
            }

            var autoPause = consecutive >= maxAllowed;
            using (var upd = conn.CreateCommand())
            {
                upd.CommandText = """
                    UPDATE automations
                    SET last_run_at = $last,
                        next_run_at = CASE WHEN $pause = 1 THEN NULL ELSE $next END,
                        consecutive_failures = $cf,
                        enabled = CASE WHEN $pause = 1 THEN 0 ELSE enabled END
                    WHERE id = $id;
                    """;
                upd.Parameters.AddWithValue("$last", FormatTime(lastRunAt));
                upd.Parameters.AddWithValue("$next", nextRunAt is not null ? FormatTime(nextRunAt.Value) : DBNull.Value);
                upd.Parameters.AddWithValue("$cf", consecutive);
                upd.Parameters.AddWithValue("$pause", autoPause ? 1 : 0);
                upd.Parameters.AddWithValue("$id", id);
                upd.ExecuteNonQuery();
            }

            return (consecutive, autoPause);
        }
    }

    public double GetAutomationDailyCreditsUsed(string automationId, DateTimeOffset utcNow)
    {
        var dayStart = new DateTimeOffset(utcNow.UtcDateTime.Date, TimeSpan.Zero);
        var dayEnd = dayStart.AddDays(1);

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COALESCE(SUM(estimated_credits), 0.0)
            FROM automation_runs
            WHERE automation_id = $aid
              AND started_at >= $start
              AND started_at < $end;
            """;
        cmd.Parameters.AddWithValue("$aid", automationId);
        cmd.Parameters.AddWithValue("$start", FormatTime(dayStart));
        cmd.Parameters.AddWithValue("$end", FormatTime(dayEnd));
        var scalar = cmd.ExecuteScalar();
        return scalar is DBNull or null ? 0.0 : Convert.ToDouble(scalar, CultureInfo.InvariantCulture);
    }

    public int MarkStaleRunningAutomationRunsAborted()
    {
        var nowStr = FormatTime(DateTimeOffset.UtcNow);
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE automation_runs
                SET status = 'aborted',
                    stop_reason = 'process_crashed',
                    finished_at = COALESCE(finished_at, $now),
                    output = CASE WHEN output = '' THEN 'Aborted due to previous host/process crash.' ELSE output END
                WHERE status = 'running';
                """;
            cmd.Parameters.AddWithValue("$now", nowStr);
            return cmd.ExecuteNonQuery();
        }
    }

    public bool TryReserveAutomationRunSlot(
        string automationId,
        DateTimeOffset? scheduledFireAt,
        string triggerSource,
        DateTimeOffset startedAt,
        string? sessionId,
        string? turnId,
        string? modelId,
        out string? runId)
    {
        var candidateId = Guid.NewGuid().ToString("N");
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO automation_runs (
                    id, automation_id, status, output, started_at, finished_at,
                    scheduled_fire_at, trigger_source, session_id, turn_id, model_id)
                VALUES (
                    $id, $aid, 'running', '', $start, NULL,
                    $slot, $source, $sid, $tid, $model);
                """;
            cmd.Parameters.AddWithValue("$id", candidateId);
            cmd.Parameters.AddWithValue("$aid", automationId);
            cmd.Parameters.AddWithValue("$start", FormatTime(startedAt));
            cmd.Parameters.AddWithValue("$slot", scheduledFireAt is not null ? FormatTime(scheduledFireAt.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("$source", string.IsNullOrWhiteSpace(triggerSource) ? "schedule" : triggerSource.Trim());
            cmd.Parameters.AddWithValue("$sid", (object?)sessionId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$tid", (object?)turnId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$model", (object?)modelId ?? DBNull.Value);

            try
            {
                cmd.ExecuteNonQuery();
                runId = candidateId;
                return true;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                runId = null;
                return false;
            }
        }
    }

    public AutomationRunDto CompleteAutomationRun(
        string runId,
        string status,
        string output,
        DateTimeOffset finishedAt,
        string? sessionId = null,
        string? turnId = null,
        string? modelId = null,
        int stepsExecuted = 0,
        int promptTokens = 0,
        int completionTokens = 0,
        double estimatedCredits = 0,
        string? stopReason = null)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE automation_runs
                SET status = $status,
                    output = $output,
                    finished_at = $finish,
                    session_id = COALESCE($sid, session_id),
                    turn_id = COALESCE($tid, turn_id),
                    model_id = COALESCE($model, model_id),
                    steps_executed = $steps,
                    prompt_tokens = $pt,
                    completion_tokens = $ct,
                    estimated_credits = $credits,
                    stop_reason = $stop
                WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$status", status);
            cmd.Parameters.AddWithValue("$output", output ?? string.Empty);
            cmd.Parameters.AddWithValue("$finish", FormatTime(finishedAt));
            cmd.Parameters.AddWithValue("$sid", (object?)sessionId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$tid", (object?)turnId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$model", (object?)modelId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$steps", stepsExecuted);
            cmd.Parameters.AddWithValue("$pt", promptTokens);
            cmd.Parameters.AddWithValue("$ct", completionTokens);
            cmd.Parameters.AddWithValue("$credits", estimatedCredits);
            cmd.Parameters.AddWithValue("$stop", (object?)stopReason ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$id", runId);
            cmd.ExecuteNonQuery();
        }

        return GetAutomationRun(runId)!;
    }

    public AutomationRunDto? GetAutomationRun(string runId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, automation_id, status, output, started_at, finished_at,
                   scheduled_fire_at, trigger_source, session_id, turn_id, model_id,
                   steps_executed, prompt_tokens, completion_tokens, estimated_credits, stop_reason
            FROM automation_runs
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", runId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadAutomationRun(reader) : null;
    }

    public AutomationRunDto InsertAutomationRun(
        string automationId,
        string status,
        string output,
        DateTimeOffset startedAt,
        DateTimeOffset? finishedAt = null,
        DateTimeOffset? scheduledFireAt = null,
        string triggerSource = "manual",
        string? sessionId = null,
        string? turnId = null,
        string? modelId = null,
        int stepsExecuted = 0,
        int promptTokens = 0,
        int completionTokens = 0,
        double estimatedCredits = 0,
        string? stopReason = null)
    {
        var id = Guid.NewGuid().ToString("N");
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO automation_runs (
                    id, automation_id, status, output, started_at, finished_at,
                    scheduled_fire_at, trigger_source, session_id, turn_id, model_id,
                    steps_executed, prompt_tokens, completion_tokens, estimated_credits, stop_reason)
                VALUES (
                    $id, $aid, $status, $output, $start, $finish,
                    $slot, $source, $sid, $tid, $model,
                    $steps, $pt, $ct, $credits, $stop);
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$aid", automationId);
            cmd.Parameters.AddWithValue("$status", status);
            cmd.Parameters.AddWithValue("$output", output);
            cmd.Parameters.AddWithValue("$start", FormatTime(startedAt));
            cmd.Parameters.AddWithValue("$finish", finishedAt is not null ? FormatTime(finishedAt.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("$slot", scheduledFireAt is not null ? FormatTime(scheduledFireAt.Value) : DBNull.Value);
            cmd.Parameters.AddWithValue("$source", string.IsNullOrWhiteSpace(triggerSource) ? "manual" : triggerSource.Trim());
            cmd.Parameters.AddWithValue("$sid", (object?)sessionId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$tid", (object?)turnId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$model", (object?)modelId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$steps", stepsExecuted);
            cmd.Parameters.AddWithValue("$pt", promptTokens);
            cmd.Parameters.AddWithValue("$ct", completionTokens);
            cmd.Parameters.AddWithValue("$credits", estimatedCredits);
            cmd.Parameters.AddWithValue("$stop", (object?)stopReason ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }

        return new AutomationRunDto(
            id, automationId, status, output, startedAt, finishedAt,
            scheduledFireAt, triggerSource, sessionId, turnId, modelId,
            stepsExecuted, promptTokens, completionTokens, estimatedCredits, stopReason);
    }

    public IReadOnlyList<AutomationRunDto> ListAutomationRuns(string automationId, int limit = 30)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, automation_id, status, output, started_at, finished_at,
                   scheduled_fire_at, trigger_source, session_id, turn_id, model_id,
                   steps_executed, prompt_tokens, completion_tokens, estimated_credits, stop_reason
            FROM automation_runs
            WHERE automation_id = $aid
            ORDER BY started_at DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$aid", automationId);
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 100));

        using var reader = cmd.ExecuteReader();
        var list = new List<AutomationRunDto>();
        while (reader.Read())
        {
            list.Add(ReadAutomationRun(reader));
        }
        return list;
    }

    private static AutomationRunDto ReadAutomationRun(SqliteDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        ParseTime(reader.GetString(4)),
        reader.IsDBNull(5) ? null : ParseTime(reader.GetString(5)),
        reader.IsDBNull(6) ? null : ParseTime(reader.GetString(6)),
        reader.IsDBNull(7) ? "schedule" : reader.GetString(7),
        reader.IsDBNull(8) ? null : reader.GetString(8),
        reader.IsDBNull(9) ? null : reader.GetString(9),
        reader.IsDBNull(10) ? null : reader.GetString(10),
        reader.IsDBNull(11) ? 0 : reader.GetInt32(11),
        reader.IsDBNull(12) ? 0 : reader.GetInt32(12),
        reader.IsDBNull(13) ? 0 : reader.GetInt32(13),
        reader.IsDBNull(14) ? 0 : reader.GetDouble(14),
        reader.IsDBNull(15) ? null : reader.GetString(15));

    private static AutomationDto ReadAutomation(SqliteDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetString(4),
        reader.GetInt32(5) != 0,
        reader.IsDBNull(6) ? null : ParseTime(reader.GetString(6)),
        reader.IsDBNull(7) ? null : ParseTime(reader.GetString(7)),
        ParseTime(reader.GetString(8)),
        reader.IsDBNull(9) ? "Local" : reader.GetString(9),
        reader.IsDBNull(10) ? "fire_once" : reader.GetString(10),
        reader.IsDBNull(11) ? 120 : reader.GetInt32(11),
        reader.IsDBNull(12) ? null : reader.GetString(12),
        reader.IsDBNull(13) ? null : reader.GetString(13),
        reader.IsDBNull(14) ? "read_only" : reader.GetString(14),
        reader.IsDBNull(15) ? 15 : reader.GetInt32(15),
        reader.IsDBNull(16) ? 20.0 : reader.GetDouble(16),
        reader.IsDBNull(17) ? 50.0 : reader.GetDouble(17),
        reader.IsDBNull(18) ? 300 : reader.GetInt32(18),
        reader.IsDBNull(19) ? 3 : reader.GetInt32(19),
        reader.IsDBNull(20) ? 0 : reader.GetInt32(20),
        reader.IsDBNull(21) || reader.GetInt32(21) != 0,
        reader.IsDBNull(22) || reader.GetInt32(22) != 0);

    // --- Wave 3: IMcpToolCatalogStore ---

    public IReadOnlyList<McpToolCatalogEntry> ListEntries()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT qualified_name, server_name, tool_name, description, schema_json,
                   schema_hash, param_names, read_only_hint, destructive_hint, updated_at
            FROM mcp_tool_catalog
            ORDER BY server_name COLLATE NOCASE, tool_name COLLATE NOCASE;
            """;

        using var reader = cmd.ExecuteReader();
        var list = new List<McpToolCatalogEntry>();
        while (reader.Read())
        {
            list.Add(new McpToolCatalogEntry(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.IsDBNull(6) ? string.Empty : reader.GetString(6),
                reader.GetInt32(7) != 0,
                reader.GetInt32(8) != 0,
                ParseTime(reader.GetString(9))));
        }

        return list;
    }

    public void UpsertEntries(IReadOnlyList<McpToolCatalogEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
        {
            return;
        }

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            foreach (var entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry.QualifiedName))
                {
                    continue;
                }

                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO mcp_tool_catalog (
                        qualified_name, server_name, tool_name, description, schema_json,
                        schema_hash, param_names, read_only_hint, destructive_hint, updated_at)
                    VALUES ($qname, $srv, $tool, $desc, $schema, $hash, $params, $ro, $destr, $upd)
                    ON CONFLICT(qualified_name) DO UPDATE SET
                        server_name = excluded.server_name,
                        tool_name = excluded.tool_name,
                        description = excluded.description,
                        schema_json = excluded.schema_json,
                        schema_hash = excluded.schema_hash,
                        param_names = excluded.param_names,
                        read_only_hint = excluded.read_only_hint,
                        destructive_hint = excluded.destructive_hint,
                        updated_at = excluded.updated_at;
                    """;
                cmd.Parameters.AddWithValue("$qname", entry.QualifiedName);
                cmd.Parameters.AddWithValue("$srv", entry.ServerName);
                cmd.Parameters.AddWithValue("$tool", entry.ToolName);
                cmd.Parameters.AddWithValue("$desc", entry.Description ?? string.Empty);
                cmd.Parameters.AddWithValue("$schema", entry.SchemaJson ?? "{}");
                cmd.Parameters.AddWithValue("$hash", entry.SchemaHash ?? string.Empty);
                cmd.Parameters.AddWithValue("$params", entry.ParamNames ?? string.Empty);
                cmd.Parameters.AddWithValue("$ro", entry.ReadOnlyHint ? 1 : 0);
                cmd.Parameters.AddWithValue("$destr", entry.DestructiveHint ? 1 : 0);
                cmd.Parameters.AddWithValue("$upd", FormatTime(entry.UpdatedAt));
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public void DeleteByServer(string serverName)
    {
        if (string.IsNullOrWhiteSpace(serverName))
        {
            return;
        }

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM mcp_tool_catalog WHERE server_name = $srv COLLATE NOCASE;";
            cmd.Parameters.AddWithValue("$srv", serverName.Trim());
            cmd.ExecuteNonQuery();
        }
    }

    // --- Wave 3: IKnowledgeChunkStore ---

    public string? GetDocumentContentHash(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return null;
        }

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT content_hash FROM knowledge_docs WHERE path = $path COLLATE NOCASE LIMIT 1;";
        cmd.Parameters.AddWithValue("$path", fullPath.Trim());
        var result = cmd.ExecuteScalar();
        return result is null || result == DBNull.Value ? null : result.ToString();
    }

    public void UpsertDocumentChunks(
        string docId,
        string title,
        string fullPath,
        string? workspaceId,
        string documentContentHash,
        IReadOnlyList<KnowledgeChunkRecord> chunks)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        var estimatedBytes = chunks.Sum(c => (long)System.Text.Encoding.UTF8.GetByteCount(c.Content ?? string.Empty));
        var joinedContent = string.Join('\n', chunks.Select(c => c.Content ?? string.Empty));
        UpsertDocumentAtomically(
            docId,
            title,
            fullPath,
            workspaceId,
            documentContentHash,
            joinedContent,
            estimatedBytes,
            chunks);
    }

    public void UpsertDocumentAtomically(
        string docId,
        string title,
        string fullPath,
        string? workspaceId,
        string documentContentHash,
        string fullContent,
        long sizeBytes,
        IReadOnlyList<KnowledgeChunkRecord> chunks)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(docId);
        ArgumentNullException.ThrowIfNull(chunks);

        var trimmedPath = fullPath?.Trim() ?? string.Empty;
        var nowStr = FormatTime(DateTimeOffset.UtcNow);

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            // Ensure parent knowledge_docs row matches docId without breaking path uniqueness.
            if (!string.IsNullOrWhiteSpace(trimmedPath))
            {
                string? conflictingDocId = null;
                using (var findCmd = conn.CreateCommand())
                {
                    findCmd.Transaction = tx;
                    findCmd.CommandText = "SELECT id FROM knowledge_docs WHERE path = $path COLLATE NOCASE LIMIT 1;";
                    findCmd.Parameters.AddWithValue("$path", trimmedPath);
                    conflictingDocId = findCmd.ExecuteScalar()?.ToString();
                }

                if (!string.IsNullOrWhiteSpace(conflictingDocId) &&
                    !string.Equals(conflictingDocId, docId, StringComparison.Ordinal))
                {
                    using (var delOldFts = conn.CreateCommand())
                    {
                        delOldFts.Transaction = tx;
                        delOldFts.CommandText = "DELETE FROM knowledge_chunks_fts WHERE doc_id = $oldId;";
                        delOldFts.Parameters.AddWithValue("$oldId", conflictingDocId);
                        delOldFts.ExecuteNonQuery();
                    }
                    using (var delOldMainFts = conn.CreateCommand())
                    {
                        delOldMainFts.Transaction = tx;
                        delOldMainFts.CommandText = "DELETE FROM knowledge_fts WHERE doc_id = $oldId;";
                        delOldMainFts.Parameters.AddWithValue("$oldId", conflictingDocId);
                        delOldMainFts.ExecuteNonQuery();
                    }
                    using (var delOldChunks = conn.CreateCommand())
                    {
                        delOldChunks.Transaction = tx;
                        delOldChunks.CommandText = "DELETE FROM knowledge_chunks WHERE doc_id = $oldId;";
                        delOldChunks.Parameters.AddWithValue("$oldId", conflictingDocId);
                        delOldChunks.ExecuteNonQuery();
                    }
                    using (var delOldDoc = conn.CreateCommand())
                    {
                        delOldDoc.Transaction = tx;
                        delOldDoc.CommandText = "DELETE FROM knowledge_docs WHERE id = $oldId;";
                        delOldDoc.Parameters.AddWithValue("$oldId", conflictingDocId);
                        delOldDoc.ExecuteNonQuery();
                    }
                }
            }

            using (var docCmd = conn.CreateCommand())
            {
                docCmd.Transaction = tx;
                docCmd.CommandText = """
                    INSERT INTO knowledge_docs (id, title, path, workspace_id, size_bytes, indexed_at, content_hash)
                    VALUES ($id, $title, $path, $ws, $size, $now, $hash)
                    ON CONFLICT(id) DO UPDATE SET
                        title = excluded.title,
                        path = excluded.path,
                        workspace_id = excluded.workspace_id,
                        size_bytes = excluded.size_bytes,
                        indexed_at = excluded.indexed_at,
                        content_hash = excluded.content_hash;
                    """;
                docCmd.Parameters.AddWithValue("$id", docId);
                docCmd.Parameters.AddWithValue("$title", title ?? string.Empty);
                docCmd.Parameters.AddWithValue("$path", trimmedPath);
                docCmd.Parameters.AddWithValue("$ws", (object?)workspaceId ?? DBNull.Value);
                docCmd.Parameters.AddWithValue("$size", sizeBytes);
                docCmd.Parameters.AddWithValue("$now", nowStr);
                docCmd.Parameters.AddWithValue("$hash", (object?)documentContentHash ?? DBNull.Value);
                docCmd.ExecuteNonQuery();
            }

            using (var delMainFts = conn.CreateCommand())
            {
                delMainFts.Transaction = tx;
                delMainFts.CommandText = "DELETE FROM knowledge_fts WHERE doc_id = $id;";
                delMainFts.Parameters.AddWithValue("$id", docId);
                delMainFts.ExecuteNonQuery();
            }

            using (var insMainFts = conn.CreateCommand())
            {
                insMainFts.Transaction = tx;
                insMainFts.CommandText = "INSERT INTO knowledge_fts (doc_id, title, content) VALUES ($id, $title, $content);";
                insMainFts.Parameters.AddWithValue("$id", docId);
                insMainFts.Parameters.AddWithValue("$title", title ?? string.Empty);
                insMainFts.Parameters.AddWithValue("$content", fullContent ?? string.Empty);
                insMainFts.ExecuteNonQuery();
            }

            using (var delChunks = conn.CreateCommand())
            {
                delChunks.Transaction = tx;
                delChunks.CommandText = "DELETE FROM knowledge_chunks WHERE doc_id = $id;";
                delChunks.Parameters.AddWithValue("$id", docId);
                delChunks.ExecuteNonQuery();
            }

            using (var delFts = conn.CreateCommand())
            {
                delFts.Transaction = tx;
                delFts.CommandText = "DELETE FROM knowledge_chunks_fts WHERE doc_id = $id;";
                delFts.Parameters.AddWithValue("$id", docId);
                delFts.ExecuteNonQuery();
            }

            foreach (var chunk in chunks)
            {
                using (var ins = conn.CreateCommand())
                {
                    ins.Transaction = tx;
                    ins.CommandText = """
                        INSERT INTO knowledge_chunks (
                            id, doc_id, chunk_index, heading, content, content_hash, embedding_blob,
                            title, path, workspace_id, search_tokens, indexed_at)
                        VALUES ($cid, $did, $idx, $head, $content, $chash, $emb, $title, $path, $ws, $tokens, $indexed);
                        """;
                    ins.Parameters.AddWithValue("$cid", chunk.ChunkId);
                    ins.Parameters.AddWithValue("$did", docId);
                    ins.Parameters.AddWithValue("$idx", chunk.ChunkIndex);
                    ins.Parameters.AddWithValue("$head", chunk.Heading ?? string.Empty);
                    ins.Parameters.AddWithValue("$content", chunk.Content ?? string.Empty);
                    ins.Parameters.AddWithValue("$chash", chunk.ContentHash ?? string.Empty);
                    var embBytes = SerializeEmbedding(chunk.Embedding);
                    ins.Parameters.AddWithValue("$emb", (object?)embBytes ?? DBNull.Value);
                    ins.Parameters.AddWithValue("$title", chunk.Title ?? title ?? string.Empty);
                    ins.Parameters.AddWithValue("$path", chunk.Path ?? trimmedPath);
                    ins.Parameters.AddWithValue("$ws", (object?)(chunk.WorkspaceId ?? workspaceId) ?? DBNull.Value);
                    ins.Parameters.AddWithValue("$tokens", chunk.SearchTokens ?? string.Empty);
                    ins.Parameters.AddWithValue("$indexed", FormatTime(chunk.IndexedAt));
                    ins.ExecuteNonQuery();
                }

                using (var insFts = conn.CreateCommand())
                {
                    insFts.Transaction = tx;
                    insFts.CommandText = """
                        INSERT INTO knowledge_chunks_fts (chunk_id, doc_id, heading, content, search_tokens)
                        VALUES ($cid, $did, $head, $content, $tokens);
                        """;
                    insFts.Parameters.AddWithValue("$cid", chunk.ChunkId);
                    insFts.Parameters.AddWithValue("$did", docId);
                    insFts.Parameters.AddWithValue("$head", chunk.Heading ?? string.Empty);
                    insFts.Parameters.AddWithValue("$content", chunk.Content ?? string.Empty);
                    insFts.Parameters.AddWithValue("$tokens", chunk.SearchTokens ?? string.Empty);
                    insFts.ExecuteNonQuery();
                }
            }

            tx.Commit();
        }
    }

    public bool DeleteByDocId(string docId)
    {
        if (string.IsNullOrWhiteSpace(docId))
        {
            return false;
        }

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using (var delFts = conn.CreateCommand())
            {
                delFts.Transaction = tx;
                delFts.CommandText = "DELETE FROM knowledge_chunks_fts WHERE doc_id = $id;";
                delFts.Parameters.AddWithValue("$id", docId.Trim());
                delFts.ExecuteNonQuery();
            }

            int affected;
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM knowledge_chunks WHERE doc_id = $id;";
                del.Parameters.AddWithValue("$id", docId.Trim());
                affected = del.ExecuteNonQuery();
            }

            tx.Commit();
            return affected > 0;
        }
    }

    public IReadOnlyList<KnowledgeChunkRecord> ListAllChunks(string? workspaceId = null)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT c.id, c.doc_id, COALESCE(NULLIF(c.title, ''), d.title, ''),
                   COALESCE(NULLIF(c.path, ''), d.path, ''), COALESCE(c.workspace_id, d.workspace_id),
                   c.chunk_index, c.heading, c.content, c.content_hash, c.search_tokens,
                   c.embedding_blob, c.indexed_at
            FROM knowledge_chunks c
            LEFT JOIN knowledge_docs d ON d.id = c.doc_id
            WHERE ($ws IS NULL OR COALESCE(c.workspace_id, d.workspace_id) IS NULL OR COALESCE(c.workspace_id, d.workspace_id) = $ws)
            ORDER BY c.doc_id, c.chunk_index;
            """;
        cmd.Parameters.AddWithValue("$ws", string.IsNullOrWhiteSpace(workspaceId) ? DBNull.Value : workspaceId.Trim());

        using var reader = cmd.ExecuteReader();
        var list = new List<KnowledgeChunkRecord>();
        while (reader.Read())
        {
            var blob = reader.IsDBNull(10) ? null : (byte[])reader.GetValue(10);
            var indexedAtStr = reader.IsDBNull(11) ? string.Empty : reader.GetString(11);
            var indexedAt = string.IsNullOrWhiteSpace(indexedAtStr) ? DateTimeOffset.UtcNow : ParseTime(indexedAtStr);
            list.Add(new KnowledgeChunkRecord(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetInt32(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.GetString(7),
                reader.GetString(8),
                reader.IsDBNull(9) ? string.Empty : reader.GetString(9),
                DeserializeEmbedding(blob),
                indexedAt));
        }

        return list;
    }

    public IReadOnlyList<KnowledgeChunkHit> SearchBm25(string query, int limit = 20, string? workspaceId = null)
    {
        var sanitized = SanitizeSearchQuery(query);
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            return [];
        }

        var clampedLimit = Math.Clamp(limit, 1, 100);
        var wsParam = string.IsNullOrWhiteSpace(workspaceId) ? null : workspaceId.Trim();
        var tokens = ToolSearchIndex.Tokenize(sanitized)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.Ordinal)
            .Take(MaxFtsQueryTokens)
            .ToList();

        var ftsTokens = tokens
            .Where(t => !(t.Length == 1 && ToolSearchIndex.IsCjkChar(t[0])))
            .ToList();
        var singleCjkTokens = tokens
            .Where(t => t.Length == 1 && ToolSearchIndex.IsCjkChar(t[0]))
            .ToList();

        using var conn = OpenConnection();
        var merged = new Dictionary<string, KnowledgeChunkHit>(StringComparer.Ordinal);

        if (ftsTokens.Count > 0)
        {
            var ftsQuery = string.Join(" OR ", ftsTokens.Select(t => $"\"{t.Replace("\"", "\"\"")}\""));
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT c.doc_id, c.id, COALESCE(NULLIF(c.title, ''), d.title, ''),
                       COALESCE(NULLIF(c.path, ''), d.path, ''), c.heading, c.content,
                       bm25(knowledge_chunks_fts) AS rank
                FROM knowledge_chunks_fts
                JOIN knowledge_chunks c ON c.id = knowledge_chunks_fts.chunk_id
                LEFT JOIN knowledge_docs d ON d.id = c.doc_id
                WHERE knowledge_chunks_fts MATCH $q
                  AND ($ws IS NULL OR COALESCE(c.workspace_id, d.workspace_id) IS NULL OR COALESCE(c.workspace_id, d.workspace_id) = $ws)
                ORDER BY rank
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$q", ftsQuery);
            cmd.Parameters.AddWithValue("$ws", (object?)wsParam ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$limit", clampedLimit * 2);

            try
            {
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var chunkId = reader.GetString(1);
                    merged[chunkId] = new KnowledgeChunkHit(
                        reader.GetString(0),
                        chunkId,
                        reader.GetString(2),
                        reader.GetString(3),
                        reader.IsDBNull(4) ? null : reader.GetString(4),
                        reader.GetString(5),
                        Math.Max(0.0001, -reader.GetDouble(6)));
                }
            }
            catch (SqliteException)
            {
                // Fall back to LIKE below.
            }
        }

        if (singleCjkTokens.Count > 0 || merged.Count == 0)
        {
            var likeTerms = singleCjkTokens.Count > 0
                ? singleCjkTokens
                : (tokens.Count > 0 ? tokens : [sanitized.Length > 64 ? sanitized[..64] : sanitized]);

            foreach (var term in likeTerms)
            {
                using var likeCmd = conn.CreateCommand();
                likeCmd.CommandText = """
                    SELECT c.doc_id, c.id, COALESCE(NULLIF(c.title, ''), d.title, ''),
                           COALESCE(NULLIF(c.path, ''), d.path, ''), c.heading, c.content
                    FROM knowledge_chunks c
                    LEFT JOIN knowledge_docs d ON d.id = c.doc_id
                    WHERE ($ws IS NULL OR COALESCE(c.workspace_id, d.workspace_id) IS NULL OR COALESCE(c.workspace_id, d.workspace_id) = $ws)
                      AND (
                           c.content LIKE $like ESCAPE '\'
                        OR COALESCE(c.heading, '') LIKE $like ESCAPE '\'
                        OR COALESCE(NULLIF(c.title, ''), d.title, '') LIKE $like ESCAPE '\'
                      )
                    LIMIT $limit;
                    """;
                likeCmd.Parameters.AddWithValue("$ws", (object?)wsParam ?? DBNull.Value);
                likeCmd.Parameters.AddWithValue("$like", $"%{EscapeLikeTerm(term)}%");
                likeCmd.Parameters.AddWithValue("$limit", clampedLimit * 2);

                try
                {
                    using var reader = likeCmd.ExecuteReader();
                    while (reader.Read())
                    {
                        var chunkId = reader.GetString(1);
                        var heading = reader.IsDBNull(4) ? null : reader.GetString(4);
                        var title = reader.GetString(2);
                        var content = reader.GetString(5);
                        var boost = 0.5
                            + (title.Contains(term, StringComparison.OrdinalIgnoreCase) ? 0.4 : 0.0)
                            + (heading?.Contains(term, StringComparison.OrdinalIgnoreCase) == true ? 0.25 : 0.0);

                        if (merged.TryGetValue(chunkId, out var existing))
                        {
                            merged[chunkId] = existing with { Score = existing.Score + boost };
                        }
                        else
                        {
                            merged[chunkId] = new KnowledgeChunkHit(
                                reader.GetString(0),
                                chunkId,
                                title,
                                reader.GetString(3),
                                heading,
                                content,
                                boost);
                        }
                    }
                }
                catch (SqliteException)
                {
                }
            }
        }

        return merged.Values
            .OrderByDescending(h => h.Score)
            .ThenBy(h => h.DocId, StringComparer.Ordinal)
            .ThenBy(h => h.ChunkId, StringComparer.Ordinal)
            .Take(clampedLimit)
            .ToList();
    }

    // --- Wave 3: IMemoryEvolutionStore ---

    public IReadOnlyList<MemoryEvolutionRecord> ListAll(string? workspaceId = null, string? status = null)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, COALESCE(NULLIF(evolution_category, ''), category), scope, status, subject_key, title, content, confidence,
                   workspace_id, superseded_by, effective_date, evidence_json,
                   hit_count, last_hit_at, search_tokens, created_at, updated_at
            FROM memories
            WHERE ($status IS NULL OR LOWER(status) = LOWER($status))
              AND ($ws IS NULL OR LOWER(scope) = 'global' OR workspace_id IS NULL OR workspace_id = $ws)
            ORDER BY updated_at DESC, id ASC;
            """;
        cmd.Parameters.AddWithValue("$status", string.IsNullOrWhiteSpace(status) ? DBNull.Value : status.Trim());
        cmd.Parameters.AddWithValue("$ws", string.IsNullOrWhiteSpace(workspaceId) ? DBNull.Value : workspaceId.Trim());

        using var reader = cmd.ExecuteReader();
        var list = new List<MemoryEvolutionRecord>();
        while (reader.Read())
        {
            list.Add(ReadMemoryEvolutionRecord(reader));
        }

        return list;
    }

    public MemoryEvolutionRecord? GetById(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, COALESCE(NULLIF(evolution_category, ''), category), scope, status, subject_key, title, content, confidence,
                   workspace_id, superseded_by, effective_date, evidence_json,
                   hit_count, last_hit_at, search_tokens, created_at, updated_at
            FROM memories
            WHERE id = $id
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$id", id.Trim());
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadMemoryEvolutionRecord(reader) : null;
    }

    public MemoryEvolutionRecord? FindActiveBySubjectKey(string subjectKey, string scope, string? workspaceId)
    {
        if (string.IsNullOrWhiteSpace(subjectKey))
        {
            return null;
        }

        var normalizedScope = string.Equals(scope, MemoryScopes.Global, StringComparison.OrdinalIgnoreCase)
            ? MemoryScopes.Global
            : MemoryScopes.Workspace;
        var wsFilter = normalizedScope == MemoryScopes.Global ? null : workspaceId?.Trim();

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, COALESCE(NULLIF(evolution_category, ''), category), scope, status, subject_key, title, content, confidence,
                   workspace_id, superseded_by, effective_date, evidence_json,
                   hit_count, last_hit_at, search_tokens, created_at, updated_at
            FROM memories
            WHERE status = 'active'
              AND subject_key = $skey COLLATE NOCASE
              AND LOWER(scope) = LOWER($scope)
              AND COALESCE(workspace_id, '') = COALESCE($ws, '')
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$skey", subjectKey.Trim());
        cmd.Parameters.AddWithValue("$scope", normalizedScope);
        cmd.Parameters.AddWithValue("$ws", (object?)wsFilter ?? DBNull.Value);

        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadMemoryEvolutionRecord(reader) : null;
    }

    public MemoryEvolutionRecord Upsert(MemoryEvolutionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        var id = string.IsNullOrWhiteSpace(record.Id) ? Guid.NewGuid().ToString("N") : record.Id.Trim();
        var scope = string.Equals(record.Scope, MemoryScopes.Global, StringComparison.OrdinalIgnoreCase)
            ? MemoryScopes.Global
            : MemoryScopes.Workspace;
        var ws = scope == MemoryScopes.Global ? null : record.WorkspaceId;
        var status = string.IsNullOrWhiteSpace(record.Status) ? MemoryStatuses.Active : record.Status.Trim().ToLowerInvariant();
        var subjectKey = string.IsNullOrWhiteSpace(record.SubjectKey) ? null : record.SubjectKey.Trim();
        var tokens = string.IsNullOrWhiteSpace(record.SearchTokens)
            ? string.Join(' ', ToolSearchIndex.Tokenize($"{record.Title} {subjectKey} {record.Content}"))
            : record.SearchTokens;
        var createdStr = FormatTime(record.CreatedAt);
        var updatedStr = FormatTime(record.UpdatedAt);

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            if (string.Equals(status, MemoryStatuses.Active, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(subjectKey))
            {
                SupersedeConflictingSubjectRows(conn, tx, id, scope, ws, subjectKey, updatedStr);
            }

            UpsertMemoryEvolutionRow(conn, tx, record, id, scope, ws, status, subjectKey, tokens, createdStr, updatedStr);

            tx.Commit();
        }

        return record with
        {
            Id = id,
            Scope = scope,
            WorkspaceId = ws,
            Status = status,
            SubjectKey = subjectKey ?? string.Empty,
            SearchTokens = tokens
        };
    }

    public bool SupersedeMemoryRecord(string oldId, MemoryEvolutionRecord replacement)
    {
        if (string.IsNullOrWhiteSpace(oldId))
        {
            return false;
        }
        ArgumentNullException.ThrowIfNull(replacement);

        var trimmedOldId = oldId.Trim();
        var id = string.IsNullOrWhiteSpace(replacement.Id) ? Guid.NewGuid().ToString("N") : replacement.Id.Trim();
        var scope = string.Equals(replacement.Scope, MemoryScopes.Global, StringComparison.OrdinalIgnoreCase)
            ? MemoryScopes.Global
            : MemoryScopes.Workspace;
        var ws = scope == MemoryScopes.Global ? null : replacement.WorkspaceId;
        var subjectKey = string.IsNullOrWhiteSpace(replacement.SubjectKey) ? null : replacement.SubjectKey.Trim();
        var tokens = string.IsNullOrWhiteSpace(replacement.SearchTokens)
            ? string.Join(' ', ToolSearchIndex.Tokenize($"{replacement.Title} {subjectKey} {replacement.Content}"))
            : replacement.SearchTokens;
        var createdStr = FormatTime(replacement.CreatedAt);
        var updatedStr = FormatTime(replacement.UpdatedAt);

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            int affected;
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE memories
                    SET status = 'superseded',
                        superseded_by = $newId,
                        updated_at = $upd
                    WHERE id = $oldId;
                    """;
                cmd.Parameters.AddWithValue("$newId", id);
                cmd.Parameters.AddWithValue("$upd", updatedStr);
                cmd.Parameters.AddWithValue("$oldId", trimmedOldId);
                affected = cmd.ExecuteNonQuery();
            }

            SyncMemoryFts(conn, tx, trimmedOldId, string.Empty, string.Empty, string.Empty, string.Empty, active: false);

            if (!string.IsNullOrWhiteSpace(subjectKey))
            {
                SupersedeConflictingSubjectRows(conn, tx, id, scope, ws, subjectKey, updatedStr);
            }

            var normalizedReplacement = replacement with
            {
                Id = id,
                Scope = scope,
                WorkspaceId = ws,
                Status = MemoryStatuses.Active,
                SupersededBy = null,
                SubjectKey = subjectKey ?? string.Empty,
                SearchTokens = tokens
            };

            UpsertMemoryEvolutionRow(
                conn,
                tx,
                normalizedReplacement,
                id,
                scope,
                ws,
                MemoryStatuses.Active,
                subjectKey,
                tokens,
                createdStr,
                updatedStr);

            tx.Commit();
            return affected > 0;
        }
    }

    private static void SupersedeConflictingSubjectRows(
        SqliteConnection conn,
        SqliteTransaction tx,
        string activeId,
        string scope,
        string? workspaceId,
        string subjectKey,
        string updatedStr)
    {
        var conflictingIds = new List<string>();
        using (var findCmd = conn.CreateCommand())
        {
            findCmd.Transaction = tx;
            findCmd.CommandText = """
                SELECT id
                FROM memories
                WHERE status = 'active'
                  AND LOWER(scope) = LOWER($scope)
                  AND COALESCE(workspace_id, '') = COALESCE($ws, '')
                  AND subject_key = $skey COLLATE NOCASE
                  AND id <> $id;
                """;
            findCmd.Parameters.AddWithValue("$scope", scope);
            findCmd.Parameters.AddWithValue("$ws", (object?)workspaceId ?? DBNull.Value);
            findCmd.Parameters.AddWithValue("$skey", subjectKey);
            findCmd.Parameters.AddWithValue("$id", activeId);

            using var reader = findCmd.ExecuteReader();
            while (reader.Read())
            {
                conflictingIds.Add(reader.GetString(0));
            }
        }

        if (conflictingIds.Count == 0)
        {
            return;
        }

        using (var supCmd = conn.CreateCommand())
        {
            supCmd.Transaction = tx;
            supCmd.CommandText = """
                UPDATE memories
                SET status = 'superseded',
                    superseded_by = $id,
                    updated_at = $upd
                WHERE status = 'active'
                  AND LOWER(scope) = LOWER($scope)
                  AND COALESCE(workspace_id, '') = COALESCE($ws, '')
                  AND subject_key = $skey COLLATE NOCASE
                  AND id <> $id;
                """;
            supCmd.Parameters.AddWithValue("$id", activeId);
            supCmd.Parameters.AddWithValue("$upd", updatedStr);
            supCmd.Parameters.AddWithValue("$scope", scope);
            supCmd.Parameters.AddWithValue("$ws", (object?)workspaceId ?? DBNull.Value);
            supCmd.Parameters.AddWithValue("$skey", subjectKey);
            supCmd.ExecuteNonQuery();
        }

        foreach (var oldId in conflictingIds)
        {
            SyncMemoryFts(conn, tx, oldId, string.Empty, string.Empty, string.Empty, string.Empty, active: false);
        }
    }

    private static void UpsertMemoryEvolutionRow(
        SqliteConnection conn,
        SqliteTransaction tx,
        MemoryEvolutionRecord record,
        string id,
        string scope,
        string? ws,
        string status,
        string? subjectKey,
        string tokens,
        string createdStr,
        string updatedStr)
    {
        var canonicalCat = MemoryService.NormalizeCategory(record.Category);
        var legacyCat = MemoryService.ToLegacyCategory(canonicalCat);

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO memories (
                    id, category, evolution_category, content, workspace_id, created_at, updated_at,
                    scope, subject_key, title, confidence, status, superseded_by,
                    effective_date, evidence_json, hit_count, last_hit_at, search_tokens)
                VALUES (
                    $id, $cat, $evoCat, $content, $ws, $created, $upd,
                    $scope, $skey, $title, $conf, $status, $sup,
                    $eff, $ev, $hits, $lhit, $tokens)
                ON CONFLICT(id) DO UPDATE SET
                    category = CASE
                        WHEN memories.category IN ('fact', 'preference', 'project') THEN memories.category
                        ELSE excluded.category
                    END,
                    evolution_category = excluded.evolution_category,
                    content = excluded.content,
                    workspace_id = excluded.workspace_id,
                    updated_at = excluded.updated_at,
                    scope = excluded.scope,
                    subject_key = excluded.subject_key,
                    title = excluded.title,
                    confidence = excluded.confidence,
                    status = excluded.status,
                    superseded_by = excluded.superseded_by,
                    effective_date = excluded.effective_date,
                    evidence_json = excluded.evidence_json,
                    hit_count = excluded.hit_count,
                    last_hit_at = excluded.last_hit_at,
                    search_tokens = excluded.search_tokens;
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$cat", legacyCat);
            cmd.Parameters.AddWithValue("$evoCat", canonicalCat);
            cmd.Parameters.AddWithValue("$content", record.Content);
            cmd.Parameters.AddWithValue("$ws", (object?)ws ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$created", createdStr);
            cmd.Parameters.AddWithValue("$upd", updatedStr);
            cmd.Parameters.AddWithValue("$scope", scope);
            cmd.Parameters.AddWithValue("$skey", (object?)subjectKey ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$title", record.Title ?? string.Empty);
            cmd.Parameters.AddWithValue("$conf", record.Confidence);
            cmd.Parameters.AddWithValue("$status", status);
            cmd.Parameters.AddWithValue("$sup", (object?)record.SupersededBy ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$eff", (object?)record.EffectiveDate ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ev", (object?)record.EvidenceJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$hits", record.HitCount);
            cmd.Parameters.AddWithValue("$lhit", record.LastHitAt is { } lh ? FormatTime(lh) : DBNull.Value);
            cmd.Parameters.AddWithValue("$tokens", tokens);
            cmd.ExecuteNonQuery();
        }

        SyncMemoryFts(
            conn,
            tx,
            id,
            record.Title ?? string.Empty,
            record.Content,
            subjectKey ?? string.Empty,
            tokens,
            string.Equals(status, MemoryStatuses.Active, StringComparison.OrdinalIgnoreCase));
    }

    public bool MarkSuperseded(string oldId, string newId, DateTimeOffset updatedAt)
    {
        if (string.IsNullOrWhiteSpace(oldId) || string.IsNullOrWhiteSpace(newId))
        {
            return false;
        }

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            int affected;
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE memories
                    SET status = 'superseded',
                        superseded_by = $newId,
                        updated_at = $upd
                    WHERE id = $oldId;
                    """;
                cmd.Parameters.AddWithValue("$newId", newId.Trim());
                cmd.Parameters.AddWithValue("$upd", FormatTime(updatedAt));
                cmd.Parameters.AddWithValue("$oldId", oldId.Trim());
                affected = cmd.ExecuteNonQuery();
            }

            SyncMemoryFts(conn, tx, oldId.Trim(), string.Empty, string.Empty, string.Empty, string.Empty, active: false);
            tx.Commit();
            return affected > 0;
        }
    }

    public bool MarkArchived(string id, DateTimeOffset updatedAt)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            int affected;
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE memories
                    SET status = 'archived',
                        updated_at = $upd
                    WHERE id = $id;
                    """;
                cmd.Parameters.AddWithValue("$upd", FormatTime(updatedAt));
                cmd.Parameters.AddWithValue("$id", id.Trim());
                affected = cmd.ExecuteNonQuery();
            }

            SyncMemoryFts(conn, tx, id.Trim(), string.Empty, string.Empty, string.Empty, string.Empty, active: false);
            tx.Commit();
            return affected > 0;
        }
    }

    public void RecordHit(string id, DateTimeOffset hitAt)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE memories
                SET hit_count = hit_count + 1,
                    last_hit_at = $hitAt
                WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$hitAt", FormatTime(hitAt));
            cmd.Parameters.AddWithValue("$id", id.Trim());
            cmd.ExecuteNonQuery();
        }
    }

    public bool Delete(string id) => DeleteMemory(id);

    private static void SyncMemoryFts(
        SqliteConnection conn,
        SqliteTransaction tx,
        string memoryId,
        string title,
        string content,
        string subjectKey,
        string searchTokens,
        bool active)
    {
        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM memories_fts WHERE memory_id = $id;";
            del.Parameters.AddWithValue("$id", memoryId);
            del.ExecuteNonQuery();
        }

        if (!active)
        {
            return;
        }

        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = """
            INSERT INTO memories_fts (memory_id, title, content, subject_key, search_tokens)
            VALUES ($id, $title, $content, $skey, $tokens);
            """;
        ins.Parameters.AddWithValue("$id", memoryId);
        ins.Parameters.AddWithValue("$title", title);
        ins.Parameters.AddWithValue("$content", content);
        ins.Parameters.AddWithValue("$skey", subjectKey);
        ins.Parameters.AddWithValue("$tokens", searchTokens);
        ins.ExecuteNonQuery();
    }

    private static MemoryEvolutionRecord ReadMemoryEvolutionRecord(SqliteDataReader reader)
    {
        var category = reader.GetString(1);
        var content = reader.GetString(6);
        var workspaceId = reader.IsDBNull(8) ? null : reader.GetString(8);
        var scope = reader.IsDBNull(2) || string.IsNullOrWhiteSpace(reader.GetString(2))
            ? (string.IsNullOrWhiteSpace(workspaceId) ? MemoryScopes.Global : MemoryScopes.Workspace)
            : reader.GetString(2);
        var subjectKey = reader.IsDBNull(4) ? string.Empty : reader.GetString(4);
        var title = reader.IsDBNull(5) ? string.Empty : reader.GetString(5);

        return new MemoryEvolutionRecord(
            Id: reader.GetString(0),
            Category: MemoryService.NormalizeCategory(category),
            Scope: scope,
            Status: reader.IsDBNull(3) ? MemoryStatuses.Active : reader.GetString(3),
            SubjectKey: string.IsNullOrWhiteSpace(subjectKey)
                ? MemoryService.BuildSubjectKey(MemoryService.NormalizeCategory(category), content)
                : subjectKey,
            Title: string.IsNullOrWhiteSpace(title) ? MemoryService.BuildDefaultTitle(content) : title,
            Content: content,
            Confidence: reader.IsDBNull(7) ? 0.85 : reader.GetDouble(7),
            WorkspaceId: scope == MemoryScopes.Global ? null : workspaceId,
            SupersededBy: reader.IsDBNull(9) ? null : reader.GetString(9),
            EffectiveDate: reader.IsDBNull(10) ? null : reader.GetString(10),
            EvidenceJson: reader.IsDBNull(11) ? null : reader.GetString(11),
            HitCount: reader.IsDBNull(12) ? 0 : reader.GetInt32(12),
            LastHitAt: reader.IsDBNull(13) ? null : ParseTime(reader.GetString(13)),
            SearchTokens: reader.IsDBNull(14) ? string.Empty : reader.GetString(14),
            CreatedAt: ParseTime(reader.GetString(15)),
            UpdatedAt: ParseTime(reader.GetString(16)));
    }

    private static byte[]? SerializeEmbedding(float[]? embedding)
    {
        if (embedding is null || embedding.Length == 0)
        {
            return null;
        }

        return MemoryMarshal.AsBytes(embedding.AsSpan()).ToArray();
    }

    private static float[]? DeserializeEmbedding(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0 || bytes.Length % sizeof(float) != 0)
        {
            return null;
        }

        return MemoryMarshal.Cast<byte, float>(bytes.AsSpan()).ToArray();
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys=ON;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private static string FormatTime(DateTimeOffset dt)
        => dt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTime(string value)
        => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        using var conn = new SqliteConnection(_connectionString);
        SqliteConnection.ClearPool(conn);
    }
}
