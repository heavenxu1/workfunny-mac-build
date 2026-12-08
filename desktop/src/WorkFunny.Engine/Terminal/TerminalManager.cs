using System.Collections.Concurrent;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Terminal;

/// <summary>
/// Manages persistent interactive ConPTY terminal sessions, enforcing workspace-scoped
/// <see cref="SafePathResolver"/> checks on <c>cwd</c> and guaranteed cleanup on close/dispose.
/// </summary>
public sealed class TerminalManager : IDisposable
{
    public const int MaxConcurrentSessions = 16;
    public static readonly TimeSpan DefaultStaleInitScriptMaxAge = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<string, ITerminalSession> _sessions = new(StringComparer.Ordinal);
    private readonly SafePathResolver _pathResolver;
    private readonly Action<string, object>? _emitEvent;
    private int _disposed;

    public TerminalManager(Action<string, object>? emitEvent = null, SafePathResolver? pathResolver = null)
    {
        _emitEvent = emitEvent;
        _pathResolver = pathResolver ?? new SafePathResolver();
        CleanupStaleInitScripts();
    }

    public TerminalSessionDto CreateSession(string workspaceRoot, TerminalCreateRequest? req = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            throw new InvalidOperationException("No active workspace is open.");
        }

        if (_sessions.Count >= MaxConcurrentSessions)
        {
            throw new InvalidOperationException($"Maximum concurrent terminal sessions ({MaxConcurrentSessions}) reached.");
        }

        var rawCwd = string.IsNullOrWhiteSpace(req?.Cwd) ? workspaceRoot : req!.Cwd!;
        var resolved = _pathResolver.ResolveAndClassify(rawCwd, workspaceRoot);
        if (resolved.IsL0Forbidden || resolved.IsUnresolvableReparsePoint || resolved.Zone != PathZone.L1Workspace)
        {
            throw new UnauthorizedAccessException(
                resolved.ForbiddenReason ?? $"Terminal cwd '{rawCwd}' is outside the active workspace '{workspaceRoot}'.");
        }

        if (!Directory.Exists(resolved.CanonicalPath))
        {
            throw new DirectoryNotFoundException($"Terminal working directory does not exist: '{resolved.CanonicalPath}'.");
        }

        ITerminalSession session = OperatingSystem.IsWindows()
            ? ConPtySession.Start(
                cwd: resolved.CanonicalPath,
                shell: req?.Shell,
                cols: req?.Cols ?? 120,
                rows: req?.Rows ?? 30,
                onOutput: (sid, data) => _emitEvent?.Invoke("terminal.output", new TerminalOutputEvent(sid, data)),
                onExit: (sid, exitCode) => _emitEvent?.Invoke("terminal.exit", new TerminalExitEvent(sid, exitCode)))
            : PosixPtySession.Start(
                cwd: resolved.CanonicalPath,
                shell: req?.Shell,
                cols: req?.Cols ?? 120,
                rows: req?.Rows ?? 30,
                onOutput: (sid, data) => _emitEvent?.Invoke("terminal.output", new TerminalOutputEvent(sid, data)),
                onExit: (sid, exitCode) => _emitEvent?.Invoke("terminal.exit", new TerminalExitEvent(sid, exitCode)));

        if (!_sessions.TryAdd(session.SessionId, session))
        {
            session.Dispose();
            throw new InvalidOperationException("Failed to register terminal session.");
        }

        return session.ToDto();
    }

    public void Write(string sessionId, string data)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var session = GetRequiredSession(sessionId);
        session.Write(data);
    }

    public void Resize(string sessionId, int cols, int rows)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var session = GetRequiredSession(sessionId);
        session.Resize(cols, rows);
    }

    public bool Close(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return false;
        }

        if (_sessions.TryRemove(sessionId, out var session))
        {
            session.Dispose();
            return true;
        }

        return false;
    }

    public TerminalListResult ListSessions()
    {
        var list = _sessions.Values
            .OrderBy(s => s.CreatedAtUtc)
            .Select(s => s.ToDto())
            .ToList();
        return new TerminalListResult(list);
    }

    public TerminalTrackerSnapshotDto GetSnapshot(string sessionId)
    {
        var session = GetRequiredSession(sessionId);
        return session.Tracker.GetSnapshot(session.SessionId);
    }

    /// <summary>
    /// Best-effort cleanup of orphaned ConPTY PowerShell init scripts (<c>wf-osc633-*.ps1</c>)
    /// left behind in temp storage after an unclean host exit. Swallows I/O errors so active or
    /// locked scripts from concurrent processes are never disrupted.
    /// </summary>
    public int CleanupStaleInitScripts(string? tempDirectory = null, TimeSpan? maxAge = null)
    {
        var dir = string.IsNullOrWhiteSpace(tempDirectory) ? Path.GetTempPath() : tempDirectory;
        if (!Directory.Exists(dir))
        {
            return 0;
        }

        var effectiveMaxAge = maxAge ?? DefaultStaleInitScriptMaxAge;
        if (effectiveMaxAge < TimeSpan.Zero)
        {
            effectiveMaxAge = TimeSpan.Zero;
        }

        var cutoffUtc = DateTime.UtcNow - effectiveMaxAge;
        var activeScripts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var session in _sessions.Values)
        {
            if (session is ConPtySession conPty && !string.IsNullOrWhiteSpace(conPty.InitScriptPath))
            {
                try
                {
                    activeScripts.Add(Path.GetFullPath(conPty.InitScriptPath));
                }
                catch
                {
                }
            }
        }

        var deleted = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, ConPtySession.InitScriptSearchPattern, SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var fullPath = Path.GetFullPath(file);
                    if (activeScripts.Contains(fullPath))
                    {
                        continue;
                    }

                    var lastWriteUtc = File.GetLastWriteTimeUtc(fullPath);
                    if (lastWriteUtc <= cutoffUtc)
                    {
                        File.Delete(fullPath);
                        deleted++;
                    }
                }
                catch
                {
                    // Swallow per-file I/O or permission errors (e.g. locked by a concurrent process).
                }
            }
        }
        catch
        {
            // Swallow directory enumeration errors.
        }

        return deleted;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var kv in _sessions)
        {
            if (_sessions.TryRemove(kv.Key, out var session))
            {
                session.Dispose();
            }
        }
    }

    private ITerminalSession GetRequiredSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId, out var session))
        {
            throw new KeyNotFoundException($"Terminal session '{sessionId}' was not found.");
        }

        return session;
    }
}
