using WorkFunny.Platform.Abstractions;

namespace WorkFunny.Engine.Lsp;

public enum DocumentOwner
{
    None = 0,
    Disk = 1,
    Editor = 2
}

public sealed record DocumentOwnershipSnapshot(
    PathKey PathKey,
    string Uri,
    DocumentOwner Owner,
    string LanguageId,
    int Version,
    int ServerVersion,
    int TotalRefCount,
    bool EditorOpen,
    int DiskRefCount,
    string LatestText = "");

public sealed record DocumentOpenDecision(
    bool Accepted,
    bool ShouldSendDidOpen,
    bool ShouldSendDidChange,
    int EffectiveServerVersion,
    DocumentOwner CurrentOwner,
    int TotalRefCount,
    string? RejectionReason = null);

public sealed record DocumentChangeDecision(
    bool Accepted,
    bool ShouldSendDidChange,
    int EffectiveServerVersion,
    string? RejectionReason = null);

public sealed record DocumentCloseDecision(
    bool Accepted,
    bool ShouldSendDidClose,
    DocumentOwner RemainingOwner,
    int RemainingRefCount,
    string? RejectionReason = null);

/// <summary>
/// Arbitrates <see cref="DocumentOwner.Editor"/> vs <see cref="DocumentOwner.Disk"/> per canonical <see cref="PathKey"/>,
/// enforcing <c>didOpen</c> (<c>0 -&gt; 1</c>) / <c>didClose</c> (<c>1 -&gt; 0</c>) reference counting,
/// monotonic document version validation, and Editor priority over Disk.
/// </summary>
public sealed class LspDocumentOwnershipCoordinator
{
    private readonly Dictionary<PathKey, DocumentEntry> _entries = new();
    private readonly Lock _lock = new();

    public DocumentOpenDecision AcquireOpen(
        string path,
        DocumentOwner owner,
        string languageId,
        int version,
        string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(languageId);
        ArgumentNullException.ThrowIfNull(text);

        if (owner is not (DocumentOwner.Editor or DocumentOwner.Disk))
        {
            return new DocumentOpenDecision(
                Accepted: false,
                ShouldSendDidOpen: false,
                ShouldSendDidChange: false,
                EffectiveServerVersion: 0,
                CurrentOwner: DocumentOwner.None,
                TotalRefCount: 0,
                RejectionReason: $"Invalid document owner '{owner}'.");
        }

        if (version < 0)
        {
            return new DocumentOpenDecision(
                Accepted: false,
                ShouldSendDidOpen: false,
                ShouldSendDidChange: false,
                EffectiveServerVersion: 0,
                CurrentOwner: DocumentOwner.None,
                TotalRefCount: 0,
                RejectionReason: $"Document version {version} cannot be negative.");
        }

        var key = PathKey.From(path);
        var uri = LspUri.FromPath(key.Value);

        lock (_lock)
        {
            if (!_entries.TryGetValue(key, out var entry))
            {
                entry = new DocumentEntry(key, uri, languageId)
                {
                    EditorOpen = owner == DocumentOwner.Editor,
                    DiskRefCount = owner == DocumentOwner.Disk ? 1 : 0,
                    OwnerVersion = version,
                    ServerVersion = version,
                    LatestText = text
                };
                _entries[key] = entry;

                return new DocumentOpenDecision(
                    Accepted: true,
                    ShouldSendDidOpen: true,
                    ShouldSendDidChange: false,
                    EffectiveServerVersion: entry.ServerVersion,
                    CurrentOwner: entry.CurrentOwner,
                    TotalRefCount: entry.TotalRefCount);
            }

            if (!string.Equals(entry.LanguageId, languageId, StringComparison.Ordinal))
            {
                return new DocumentOpenDecision(
                    Accepted: false,
                    ShouldSendDidOpen: false,
                    ShouldSendDidChange: false,
                    EffectiveServerVersion: entry.ServerVersion,
                    CurrentOwner: entry.CurrentOwner,
                    TotalRefCount: entry.TotalRefCount,
                    RejectionReason: $"Mismatched languageId '{languageId}' for already-open document '{entry.LanguageId}'.");
            }

            if (owner == DocumentOwner.Editor)
            {
                if (entry.EditorOpen)
                {
                    return new DocumentOpenDecision(
                        Accepted: false,
                        ShouldSendDidOpen: false,
                        ShouldSendDidChange: false,
                        EffectiveServerVersion: entry.ServerVersion,
                        CurrentOwner: entry.CurrentOwner,
                        TotalRefCount: entry.TotalRefCount,
                        RejectionReason: $"Duplicate Editor open rejected for '{key.Value}'.");
                }

                if (version < entry.OwnerVersion)
                {
                    return new DocumentOpenDecision(
                        Accepted: false,
                        ShouldSendDidOpen: false,
                        ShouldSendDidChange: false,
                        EffectiveServerVersion: entry.ServerVersion,
                        CurrentOwner: entry.CurrentOwner,
                        TotalRefCount: entry.TotalRefCount,
                        RejectionReason: $"Stale Editor version {version} < current version {entry.OwnerVersion}.");
                }

                // Promote Disk -> Editor without emitting a second didOpen; emit didChange with monotonic ServerVersion.
                entry.EditorOpen = true;
                entry.OwnerVersion = version;
                entry.ServerVersion = Math.Max(entry.ServerVersion + 1, version);
                entry.LatestText = text;

                return new DocumentOpenDecision(
                    Accepted: true,
                    ShouldSendDidOpen: false,
                    ShouldSendDidChange: true,
                    EffectiveServerVersion: entry.ServerVersion,
                    CurrentOwner: entry.CurrentOwner,
                    TotalRefCount: entry.TotalRefCount);
            }

            // owner == DocumentOwner.Disk
            if (entry.EditorOpen)
            {
                // Editor already owns the buffer; increment Disk refcount without overwriting Editor version/content.
                entry.DiskRefCount++;
                return new DocumentOpenDecision(
                    Accepted: true,
                    ShouldSendDidOpen: false,
                    ShouldSendDidChange: false,
                    EffectiveServerVersion: entry.ServerVersion,
                    CurrentOwner: DocumentOwner.Editor,
                    TotalRefCount: entry.TotalRefCount);
            }

            if (version < entry.OwnerVersion)
            {
                return new DocumentOpenDecision(
                    Accepted: false,
                    ShouldSendDidOpen: false,
                    ShouldSendDidChange: false,
                    EffectiveServerVersion: entry.ServerVersion,
                    CurrentOwner: entry.CurrentOwner,
                    TotalRefCount: entry.TotalRefCount,
                    RejectionReason: $"Stale Disk version {version} < current version {entry.OwnerVersion}.");
            }

            entry.DiskRefCount++;
            return new DocumentOpenDecision(
                Accepted: true,
                ShouldSendDidOpen: false,
                ShouldSendDidChange: false,
                EffectiveServerVersion: entry.ServerVersion,
                CurrentOwner: DocumentOwner.Disk,
                TotalRefCount: entry.TotalRefCount);
        }
    }

    public DocumentChangeDecision RecordChange(
        string path,
        DocumentOwner owner,
        int version,
        string? text = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var key = PathKey.From(path);

        lock (_lock)
        {
            if (!_entries.TryGetValue(key, out var entry))
            {
                return new DocumentChangeDecision(
                    Accepted: false,
                    ShouldSendDidChange: false,
                    EffectiveServerVersion: 0,
                    RejectionReason: $"Document '{key.Value}' is not open.");
            }

            if (owner == DocumentOwner.Disk && entry.EditorOpen)
            {
                // While Editor holds the document, Disk writes MUST NOT emit didChange.
                return new DocumentChangeDecision(
                    Accepted: true,
                    ShouldSendDidChange: false,
                    EffectiveServerVersion: entry.ServerVersion);
            }

            if (owner != entry.CurrentOwner)
            {
                return new DocumentChangeDecision(
                    Accepted: false,
                    ShouldSendDidChange: false,
                    EffectiveServerVersion: entry.ServerVersion,
                    RejectionReason: $"Owner '{owner}' does not own document '{key.Value}' (current owner: '{entry.CurrentOwner}').");
            }

            if (version <= entry.OwnerVersion)
            {
                return new DocumentChangeDecision(
                    Accepted: false,
                    ShouldSendDidChange: false,
                    EffectiveServerVersion: entry.ServerVersion,
                    RejectionReason: $"Stale or non-monotonic version {version} <= current version {entry.OwnerVersion}.");
            }

            entry.OwnerVersion = version;
            entry.ServerVersion = Math.Max(entry.ServerVersion + 1, version);
            if (text is not null)
            {
                entry.LatestText = text;
            }

            return new DocumentChangeDecision(
                Accepted: true,
                ShouldSendDidChange: true,
                EffectiveServerVersion: entry.ServerVersion);
        }
    }

    public DocumentCloseDecision ReleaseClose(string path, DocumentOwner owner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var key = PathKey.From(path);

        lock (_lock)
        {
            if (!_entries.TryGetValue(key, out var entry))
            {
                return new DocumentCloseDecision(
                    Accepted: false,
                    ShouldSendDidClose: false,
                    RemainingOwner: DocumentOwner.None,
                    RemainingRefCount: 0,
                    RejectionReason: $"Document '{key.Value}' is not open.");
            }

            if (owner == DocumentOwner.Editor)
            {
                if (!entry.EditorOpen)
                {
                    return new DocumentCloseDecision(
                        Accepted: false,
                        ShouldSendDidClose: false,
                        RemainingOwner: entry.CurrentOwner,
                        RemainingRefCount: entry.TotalRefCount,
                        RejectionReason: $"Editor does not hold an open reference for '{key.Value}'.");
                }

                entry.EditorOpen = false;
            }
            else if (owner == DocumentOwner.Disk)
            {
                if (entry.DiskRefCount <= 0)
                {
                    return new DocumentCloseDecision(
                        Accepted: false,
                        ShouldSendDidClose: false,
                        RemainingOwner: entry.CurrentOwner,
                        RemainingRefCount: entry.TotalRefCount,
                        RejectionReason: $"Disk does not hold an open reference for '{key.Value}'.");
                }

                entry.DiskRefCount--;
            }
            else
            {
                return new DocumentCloseDecision(
                    Accepted: false,
                    ShouldSendDidClose: false,
                    RemainingOwner: entry.CurrentOwner,
                    RemainingRefCount: entry.TotalRefCount,
                    RejectionReason: $"Invalid close owner '{owner}'.");
            }

            if (entry.TotalRefCount == 0)
            {
                _entries.Remove(key);
                return new DocumentCloseDecision(
                    Accepted: true,
                    ShouldSendDidClose: true,
                    RemainingOwner: DocumentOwner.None,
                    RemainingRefCount: 0);
            }

            return new DocumentCloseDecision(
                Accepted: true,
                ShouldSendDidClose: false,
                RemainingOwner: entry.CurrentOwner,
                RemainingRefCount: entry.TotalRefCount);
        }
    }

    public bool TryGetSnapshot(string path, out DocumentOwnershipSnapshot snapshot)
    {
        if (!PathKey.TryNormalize(path, out var normalized))
        {
            snapshot = default!;
            return false;
        }

        var key = PathKey.From(normalized);
        lock (_lock)
        {
            if (_entries.TryGetValue(key, out var entry))
            {
                snapshot = entry.ToSnapshot();
                return true;
            }
        }

        snapshot = default!;
        return false;
    }

    public IReadOnlyList<DocumentOwnershipSnapshot> GetOpenDocuments()
    {
        lock (_lock)
        {
            var result = new List<DocumentOwnershipSnapshot>(_entries.Count);
            foreach (var entry in _entries.Values)
            {
                result.Add(entry.ToSnapshot());
            }
            return result;
        }
    }

    public int EvictWorkspace(PathKey workspaceKey)
    {
        var baseDir = workspaceKey.Value;
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            return 0;
        }

        lock (_lock)
        {
            var toRemove = new List<PathKey>();
            foreach (var kv in _entries)
            {
                if (PathKey.IsInsideDirectory(baseDir, kv.Key.Value))
                {
                    toRemove.Add(kv.Key);
                }
            }

            foreach (var key in toRemove)
            {
                _entries.Remove(key);
            }

            return toRemove.Count;
        }
    }

    public int EvictOtherWorkspaces(PathKey? keepWorkspaceKey)
    {
        lock (_lock)
        {
            if (!keepWorkspaceKey.HasValue || string.IsNullOrWhiteSpace(keepWorkspaceKey.Value.Value))
            {
                var count = _entries.Count;
                _entries.Clear();
                return count;
            }

            var keepDir = keepWorkspaceKey.Value.Value;
            var toRemove = new List<PathKey>();
            foreach (var kv in _entries)
            {
                if (!PathKey.IsInsideDirectory(keepDir, kv.Key.Value))
                {
                    toRemove.Add(kv.Key);
                }
            }

            foreach (var key in toRemove)
            {
                _entries.Remove(key);
            }

            return toRemove.Count;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _entries.Clear();
        }
    }

    private sealed class DocumentEntry(PathKey pathKey, string uri, string languageId)
    {
        public PathKey PathKey { get; } = pathKey;
        public string Uri { get; } = uri;
        public string LanguageId { get; } = languageId;
        public bool EditorOpen { get; set; }
        public int DiskRefCount { get; set; }
        public int OwnerVersion { get; set; }
        public int ServerVersion { get; set; }
        public string LatestText { get; set; } = string.Empty;

        public int TotalRefCount => (EditorOpen ? 1 : 0) + DiskRefCount;
        public DocumentOwner CurrentOwner => EditorOpen
            ? DocumentOwner.Editor
            : (DiskRefCount > 0 ? DocumentOwner.Disk : DocumentOwner.None);

        public DocumentOwnershipSnapshot ToSnapshot() => new(
            PathKey,
            Uri,
            CurrentOwner,
            LanguageId,
            OwnerVersion,
            ServerVersion,
            TotalRefCount,
            EditorOpen,
            DiskRefCount,
            LatestText);
    }
}
