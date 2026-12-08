using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;

namespace WorkFunny.Engine.Tools;

/// <summary>
/// Watches the active workspace directory with debouncing and emits fs.changed RPC events.
/// </summary>
public sealed class WorkspaceWatcherService : IDisposable
{
    private static readonly HashSet<string> IgnoredSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        ".workfunny",
        "node_modules",
        "bin",
        "obj",
        ".vs",
        "dist",
        "target",
        ".venv",
        "__pycache__"
    };

    private readonly object _lock = new();
    private readonly HashSet<string> _pendingPaths = new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? _watcher;
    private Timer? _debounceTimer;
    private string? _currentPath;
    private string _lastKind = "changed";

    public event Action<RpcEvent>? EventEmitted;

    public string? CurrentWorkspacePath
    {
        get
        {
            lock (_lock)
            {
                return _currentPath;
            }
        }
    }

    public void Watch(string workspacePath)
    {
        var fullPath = Path.GetFullPath(workspacePath);
        if (!Directory.Exists(fullPath))
        {
            throw new DirectoryNotFoundException($"Workspace directory '{fullPath}' does not exist.");
        }

        lock (_lock)
        {
            StopInternal();
            _currentPath = fullPath;

            var watcher = new FileSystemWatcher(fullPath)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 32768,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = true
            };

            watcher.Changed += OnFsEvent;
            watcher.Created += OnFsEvent;
            watcher.Deleted += OnFsEvent;
            watcher.Renamed += OnFsRenamed;
            watcher.Error += OnFsError;
            _watcher = watcher;
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            StopInternal();
        }
    }

    private void OnFsEvent(object sender, FileSystemEventArgs e)
        => EnqueueChange(e.FullPath, e.ChangeType.ToString().ToLowerInvariant());

    private void OnFsRenamed(object sender, RenamedEventArgs e)
        => EnqueueChange(e.FullPath, "renamed");

    private void OnFsError(object sender, ErrorEventArgs e)
        => HandleWatcherError(e);

    internal void HandleWatcherError(ErrorEventArgs e)
    {
        _ = e;
        string? wsPath;
        lock (_lock)
        {
            if (_currentPath is null)
            {
                return;
            }

            wsPath = _currentPath;
            _pendingPaths.Clear();
            _debounceTimer?.Dispose();
            _debounceTimer = null;
        }

        EventEmitted?.Invoke(RpcEvent.Create("fs.changed", new FsChangedEvent(wsPath, Array.Empty<string>(), "overflow")));
    }

    internal static bool IsIgnoredRelativePath(string relativePath) => ShouldIgnore(relativePath);

    private void EnqueueChange(string fullPath, string kind)
    {
        lock (_lock)
        {
            if (_currentPath is null)
            {
                return;
            }

            var rel = Path.GetRelativePath(_currentPath, fullPath);
            if (ShouldIgnore(rel))
            {
                return;
            }

            _pendingPaths.Add(rel.Replace('\\', '/'));
            _lastKind = kind;
            _debounceTimer?.Dispose();
            _debounceTimer = new Timer(FlushChanges, null, 150, Timeout.Infinite);
        }
    }

    private void FlushChanges(object? state)
    {
        string? wsPath;
        string[] paths;
        string kind;

        lock (_lock)
        {
            if (_currentPath is null || _pendingPaths.Count == 0)
            {
                return;
            }

            wsPath = _currentPath;
            paths = _pendingPaths.ToArray();
            kind = _lastKind;
            _pendingPaths.Clear();
        }

        EventEmitted?.Invoke(RpcEvent.Create("fs.changed", new FsChangedEvent(wsPath, paths, kind)));
    }

    private static bool ShouldIgnore(string relativePath)
    {
        var parts = relativePath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Any(p => IgnoredSegments.Contains(p));
    }

    private void StopInternal()
    {
        _debounceTimer?.Dispose();
        _debounceTimer = null;
        _pendingPaths.Clear();
        if (_watcher is not null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Changed -= OnFsEvent;
            _watcher.Created -= OnFsEvent;
            _watcher.Deleted -= OnFsEvent;
            _watcher.Renamed -= OnFsRenamed;
            _watcher.Error -= OnFsError;
            _watcher.Dispose();
            _watcher = null;
        }
        _currentPath = null;
    }

    public void Dispose() => Stop();
}
