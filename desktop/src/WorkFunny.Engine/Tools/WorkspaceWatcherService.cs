using System.Diagnostics;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;

namespace WorkFunny.Engine.Tools;

/// <summary>
/// Watches the active workspace directory with one reused debounce timer and emits fs.changed RPC events.
/// Filesystem roots and the user profile are non-recursive, WorkFunny data directories are dropped,
/// and native callback storms open a cooldown circuit.
/// </summary>
public sealed class WorkspaceWatcherService : IDisposable
{
    internal const int MaxPendingPaths = 500;
    private const int CallbacksPerTwoSecondsTrip = 2000;
    private const int ErrorsPerTenSecondsTrip = 3;
    private static readonly TimeSpan CallbackWindow = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ErrorWindow = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultCircuitCooldown = TimeSpan.FromSeconds(30);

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
        "__pycache__",
        ".local",
        ".config",
        ".cache",
        "Library",
        ".Trash",
        ".DS_Store",
        ".Spotlight-V100",
        ".fseventsd",
        "DerivedData",
        ".build",
        "Pods",
        "vendor",
        ".next",
        ".nuxt",
        ".turbo",
        ".gradle",
        ".idea",
        ".svelte-kit",
        "coverage"
    };

    private readonly object _lock = new();
    private readonly HashSet<string> _pendingPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<DateTime> _callbackWindow = new();
    private readonly Queue<DateTime> _errorWindow = new();
    private readonly List<string> _selfDataPrefixes = new();
    private FileSystemWatcher? _watcher;
    private Timer? _debounceTimer;
    private string? _currentPath;
    private string _lastKind = "changed";
    private bool _pendingCollapsed;
    private bool _circuitOpen;
    private bool _disposed;
    private DateTime _circuitRecoverAtUtc;
    private int _debounceTimerAllocations;

    /// <summary>Test clock. Production reads <see cref="DateTime.UtcNow"/>.</summary>
    internal Func<DateTime> UtcNow { get; set; } = static () => DateTime.UtcNow;

    /// <summary>Cooldown after a circuit trip. Production default is 30 seconds.</summary>
    internal TimeSpan CircuitCooldown { get; set; } = DefaultCircuitCooldown;

    /// <summary>
    /// When set, replaces the platform debounce delay. Production leaves this null.
    /// </summary>
    internal int? DebounceDueOverrideMs { get; set; }

    internal static int DebounceMilliseconds => OperatingSystem.IsMacOS() ? 350 : 150;

    internal int DebounceTimerAllocations
    {
        get
        {
            lock (_lock)
            {
                return _debounceTimerAllocations;
            }
        }
    }

    internal bool IncludeSubdirectories
    {
        get
        {
            lock (_lock)
            {
                return _watcher?.IncludeSubdirectories ?? false;
            }
        }
    }

    internal bool EnableRaisingEvents
    {
        get
        {
            lock (_lock)
            {
                return _watcher?.EnableRaisingEvents ?? false;
            }
        }
    }

    internal bool IsCircuitOpen
    {
        get
        {
            lock (_lock)
            {
                return _circuitOpen;
            }
        }
    }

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

        RpcEvent? degraded = null;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            StopInternal();

            var broad = IsBroadWatchRoot(fullPath);
            var watcher = new FileSystemWatcher(fullPath)
            {
                IncludeSubdirectories = !broad,
                InternalBufferSize = 32768,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = false
            };

            watcher.Changed += OnFsEvent;
            watcher.Created += OnFsEvent;
            watcher.Deleted += OnFsEvent;
            watcher.Renamed += OnFsRenamed;
            watcher.Error += OnFsError;

            _watcher = watcher;
            _currentPath = fullPath;
            RebuildSelfDataPrefixesLocked();
            _debounceTimer = new Timer(FlushChanges, null, Timeout.Infinite, Timeout.Infinite);
            _debounceTimerAllocations++;

            if (broad)
            {
                degraded = RpcEvent.Create(
                    "watcher.degraded",
                    new WatcherDegradedPayload(fullPath, "broad-root"));
            }

            try
            {
                watcher.EnableRaisingEvents = true;
            }
            catch
            {
                StopInternal();
                throw;
            }
        }

        if (degraded is not null)
        {
            Trace.TraceWarning(
                $"watcher.degraded_broad_root: workspace '{fullPath}' is the filesystem root or the user profile. Recursive monitoring is disabled (reason=broad-root).");
            EventEmitted?.Invoke(degraded);
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            StopInternal();
        }
    }

    internal void SimulateNativeCallback(string fullPath)
        => EnqueueChange(fullPath, "changed");

    internal void SimulateWatcherError()
        => HandleWatcherError(new ErrorEventArgs(new InternalBufferOverflowException("simulated watcher error")));

    internal void FlushDebouncedChanges() => FlushChanges(null);

    internal static bool IsIgnoredRelativePath(string relativePath) => ShouldIgnore(relativePath);

    internal static bool IsBroadWatchRoot(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return false;
        }

        string full;
        try
        {
            full = Path.GetFullPath(fullPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return false;
        }

        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) &&
            string.Equals(TrimDirectorySeparators(full), TrimDirectorySeparators(root), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(profile))
        {
            return false;
        }

        try
        {
            var profileFull = Path.GetFullPath(profile);
            return string.Equals(
                TrimDirectorySeparators(full),
                TrimDirectorySeparators(profileFull),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return false;
        }
    }

    internal static bool IsPathUnderDirectoryPrefix(string fullPath, string directoryPrefix)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || string.IsNullOrWhiteSpace(directoryPrefix))
        {
            return false;
        }

        string full;
        string prefix;
        try
        {
            full = Path.GetFullPath(fullPath);
            prefix = Path.GetFullPath(directoryPrefix);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return false;
        }

        if (string.Equals(full, prefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var prefixWithSeparator = prefix.EndsWith(Path.DirectorySeparatorChar) || prefix.EndsWith(Path.AltDirectorySeparatorChar)
            ? prefix
            : prefix + Path.DirectorySeparatorChar;
        if (full.StartsWith(prefixWithSeparator, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var alternateSeparator = Path.DirectorySeparatorChar == '\\' ? '/' : '\\';
        var prefixWithAlternate = prefix.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + alternateSeparator;
        return full.StartsWith(prefixWithAlternate, StringComparison.OrdinalIgnoreCase);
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
        var touchRaising = false;
        lock (_lock)
        {
            if (_disposed || _currentPath is null)
            {
                wsPath = null;
            }
            else
            {
                var now = CurrentUtcNow();
                touchRaising = TryRecoverCircuitLocked(now);
                if (!_circuitOpen && RecordErrorLocked(now))
                {
                    touchRaising = true;
                }

                wsPath = _currentPath;
                _pendingPaths.Clear();
                _pendingCollapsed = false;
            }
        }

        if (wsPath is null)
        {
            return;
        }

        ApplyRaisingEvents(touchRaising);
        EventEmitted?.Invoke(RpcEvent.Create("fs.changed", new FsChangedEvent(wsPath, Array.Empty<string>(), "overflow")));
    }

    private void EnqueueChange(string fullPath, string kind)
    {
        var touchRaising = false;
        lock (_lock)
        {
            touchRaising = EnqueueChangeLocked(fullPath, kind);
        }

        ApplyRaisingEvents(touchRaising);
    }

    private bool EnqueueChangeLocked(string fullPath, string kind)
    {
        var workspace = _currentPath;
        if (_disposed || workspace is null)
        {
            return false;
        }

        var now = CurrentUtcNow();
        var touchRaising = TryRecoverCircuitLocked(now);
        if (_circuitOpen)
        {
            return touchRaising;
        }

        if (RecordCallbackLocked(now))
        {
            touchRaising = true;
        }

        if (_circuitOpen)
        {
            return touchRaising;
        }

        if (IsUnderSelfDataPrefixLocked(fullPath))
        {
            return touchRaising;
        }

        var relative = Path.GetRelativePath(workspace, fullPath);
        if (ShouldIgnore(relative))
        {
            return touchRaising;
        }

        if (!_pendingCollapsed && _pendingPaths.Count >= MaxPendingPaths)
        {
            _pendingPaths.Clear();
            _pendingCollapsed = true;
        }

        if (!_pendingCollapsed)
        {
            _pendingPaths.Add(relative.Replace('\\', '/'));
        }

        _lastKind = kind;
        ArmDebounceLocked();
        return touchRaising;
    }

    private void FlushChanges(object? state)
    {
        RpcEvent? flushed = null;
        var touchRaising = false;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            var now = CurrentUtcNow();
            touchRaising = TryRecoverCircuitLocked(now);
            var workspace = _currentPath;
            if (_circuitOpen)
            {
                ScheduleCooldownLocked(now);
                touchRaising = false;
            }
            else if (workspace is not null && _pendingCollapsed)
            {
                _pendingCollapsed = false;
                _pendingPaths.Clear();
                flushed = RpcEvent.Create(
                    "fs.changed",
                    new FsChangedEvent(workspace, Array.Empty<string>(), "changed"));
            }
            else if (workspace is not null && _pendingPaths.Count > 0)
            {
                var paths = _pendingPaths.ToArray();
                var kind = _lastKind;
                _pendingPaths.Clear();
                flushed = RpcEvent.Create("fs.changed", new FsChangedEvent(workspace, paths, kind));
            }
        }

        ApplyRaisingEvents(touchRaising);
        if (flushed is not null)
        {
            EventEmitted?.Invoke(flushed);
        }
    }

    private bool RecordCallbackLocked(DateTime now)
    {
        PruneOlderThan(_callbackWindow, now, CallbackWindow);
        _callbackWindow.Enqueue(now);
        if (_callbackWindow.Count > CallbacksPerTwoSecondsTrip)
        {
            OpenCircuitLocked(now);
            return true;
        }

        return false;
    }

    private bool RecordErrorLocked(DateTime now)
    {
        PruneOlderThan(_errorWindow, now, ErrorWindow);
        _errorWindow.Enqueue(now);
        if (_errorWindow.Count >= ErrorsPerTenSecondsTrip)
        {
            OpenCircuitLocked(now);
            return true;
        }

        return false;
    }

    private void OpenCircuitLocked(DateTime now)
    {
        if (_circuitOpen)
        {
            return;
        }

        _circuitOpen = true;
        var cooldown = CircuitCooldown < TimeSpan.Zero ? TimeSpan.Zero : CircuitCooldown;
        _circuitRecoverAtUtc = now + cooldown;
        ScheduleCooldownLocked(now);
    }

    private bool TryRecoverCircuitLocked(DateTime now)
    {
        if (!_circuitOpen || now < _circuitRecoverAtUtc)
        {
            return false;
        }

        _circuitOpen = false;
        _callbackWindow.Clear();
        _errorWindow.Clear();
        return true;
    }

    private void ScheduleCooldownLocked(DateTime now)
    {
        var remaining = _circuitRecoverAtUtc - now;
        if (remaining < TimeSpan.Zero)
        {
            remaining = TimeSpan.Zero;
        }

        var dueMs = remaining.TotalMilliseconds >= int.MaxValue
            ? int.MaxValue
            : (int)remaining.TotalMilliseconds;
        _debounceTimer?.Change(dueMs, Timeout.Infinite);
    }

    private void ArmDebounceLocked()
    {
        var due = DebounceDueOverrideMs ?? DebounceMilliseconds;
        _debounceTimer?.Change(due, Timeout.Infinite);
    }

    private void ApplyRaisingEvents(bool touchRaising)
    {
        if (!touchRaising)
        {
            return;
        }

        FileSystemWatcher? watcher;
        bool shouldEnable;
        lock (_lock)
        {
            watcher = _watcher;
            shouldEnable = watcher is not null && !_disposed && !_circuitOpen;
        }

        if (watcher is null)
        {
            return;
        }

        try
        {
            watcher.EnableRaisingEvents = shouldEnable;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or ArgumentException or PlatformNotSupportedException or IOException or UnauthorizedAccessException)
        {
        }
    }

    private void RebuildSelfDataPrefixesLocked()
    {
        _selfDataPrefixes.Clear();
        AddSpecialFolderPrefix(Environment.SpecialFolder.ApplicationData);
        AddSpecialFolderPrefix(Environment.SpecialFolder.LocalApplicationData);

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            AddSelfDataPrefix(Path.Combine(profile, "Library", "Logs", "WorkFunny"));
        }

        var logsDir = Environment.GetEnvironmentVariable("WORKFUNNY_LOGS_DIR");
        if (!string.IsNullOrWhiteSpace(logsDir))
        {
            AddSelfDataPrefix(logsDir.Trim());
        }
    }

    private void AddSpecialFolderPrefix(Environment.SpecialFolder folder)
    {
        var root = Environment.GetFolderPath(folder);
        if (string.IsNullOrWhiteSpace(root))
        {
            return;
        }

        AddSelfDataPrefix(Path.Combine(root, "WorkFunny"));
    }

    private void AddSelfDataPrefix(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            var full = Path.GetFullPath(path);
            if (!string.IsNullOrWhiteSpace(full))
            {
                _selfDataPrefixes.Add(full);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
        }
    }

    private bool IsUnderSelfDataPrefixLocked(string fullPath)
    {
        foreach (var prefix in _selfDataPrefixes)
        {
            if (IsPathUnderDirectoryPrefix(fullPath, prefix))
            {
                return true;
            }
        }

        return false;
    }

    private DateTime CurrentUtcNow()
    {
        var clock = UtcNow;
        return clock is null ? DateTime.UtcNow : clock();
    }

    private static void PruneOlderThan(Queue<DateTime> window, DateTime now, TimeSpan span)
    {
        while (window.Count > 0 && now - window.Peek() > span)
        {
            window.Dequeue();
        }
    }

    private static bool ShouldIgnore(string relativePath)
    {
        var parts = relativePath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Any(p => IgnoredSegments.Contains(p));
    }

    private static string TrimDirectorySeparators(string path)
        => path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private void StopInternal()
    {
        _debounceTimer?.Dispose();
        _debounceTimer = null;
        _pendingPaths.Clear();
        _pendingCollapsed = false;
        _circuitOpen = false;
        _circuitRecoverAtUtc = default;
        _callbackWindow.Clear();
        _errorWindow.Clear();
        _selfDataPrefixes.Clear();
        if (_watcher is not null)
        {
            try
            {
                _watcher.EnableRaisingEvents = false;
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or ArgumentException or PlatformNotSupportedException or IOException or UnauthorizedAccessException)
            {
            }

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

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            StopInternal();
        }
    }

    internal sealed record WatcherDegradedPayload(string WorkspacePath, string Reason);
}
