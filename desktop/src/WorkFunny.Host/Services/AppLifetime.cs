using System.Diagnostics;
using WorkFunny.Engine.Diagnostics;
using WorkFunny.Engine.Tools;
using WorkFunny.Platform.Abstractions;

namespace WorkFunny.Host.Services;

/// <summary>
/// Coordinates application lifetime, close-to-tray policy, and unified shutdown across all
/// Engine and Host services within a bounded 2-second graceful budget. Child process trees
/// (LSP, MCP, ConPTY, background commands) are isolated in their own per-subsystem
/// <c>KILL_ON_JOB_CLOSE</c> Job Objects so the Host process itself is never terminated by a
/// Job Object close and detached launches (update installer, external browser) survive exit.
/// </summary>
public sealed class AppLifetime : IDisposable
{
    public static readonly TimeSpan DefaultGracefulBudget = TimeSpan.FromSeconds(2);

    private readonly object _cleanupLock = new();
    private readonly List<(string Name, Func<CancellationToken, Task> Cleanup)> _cleanupTargets = [];
    private readonly TimeSpan _gracefulBudget;
    private readonly Action? _shutdownCallback;
    private readonly LocalDiagnosticLogger _logger;
    private readonly IDisposable? _hostJobObject;

    private int _exitStarted;
    private int _disposed;
    private volatile bool _isExiting;
    private volatile bool _isSessionEnding;
    private volatile bool _forceExitRequested;
    private volatile bool _timedOut;
    private volatile bool _jobObjectDisposed;
    private Task? _exitTask;

    public AppLifetime(
        TimeSpan? gracefulBudget = null,
        IDisposable? hostJobObject = null,
        bool createDefaultJobObject = false,
        Action? shutdownCallback = null,
        LocalDiagnosticLogger? logger = null)
    {
        _gracefulBudget = gracefulBudget ?? DefaultGracefulBudget;
        if (_gracefulBudget <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(gracefulBudget), "Graceful budget must be positive.");
        }

        _shutdownCallback = shutdownCallback;
        _logger = logger ?? LocalDiagnosticLogger.Default;

        if (hostJobObject is not null)
        {
            _hostJobObject = hostJobObject;
        }
        else if (createDefaultJobObject)
        {
            // Never assign Process.GetCurrentProcess() to a KILL_ON_JOB_CLOSE Job Object:
            // closing that handle in ExitAsync() would immediately TerminateProcess(self)
            // before Shutdown(0)/OnClosed/OnExit and kill detached update installers or
            // app.openExternal child processes. Child subsystems own their own Job Objects.
            _hostJobObject = null;
        }
    }

    public bool IsExiting => _isExiting;
    public bool IsSessionEnding => _isSessionEnding;
    public bool IsForceExitRequested => _forceExitRequested;
    public bool TimedOut => _timedOut;
    public bool JobObjectDisposed => _jobObjectDisposed;
    public TimeSpan GracefulBudget => _gracefulBudget;

    public void RegisterCleanup(string name, Action cleanup)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        RegisterCleanup(name, _ =>
        {
            cleanup();
            return Task.CompletedTask;
        });
    }

    public void RegisterCleanup(string name, Func<CancellationToken, Task> cleanup)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Cleanup target name is required.", nameof(name));
        }
        ArgumentNullException.ThrowIfNull(cleanup);

        lock (_cleanupLock)
        {
            _cleanupTargets.Add((name, cleanup));
        }
    }

    public void MarkSessionEnding()
    {
        _isSessionEnding = true;
        _forceExitRequested = true;
    }

    public void MarkForceExit()
    {
        _forceExitRequested = true;
    }

    /// <summary>
    /// Evaluates whether a <c>MainWindow.Closing</c> event should be intercepted and hidden to tray.
    /// Only user-initiated window closes (<c>X</c>) when <paramref name="closeToTrayEnabled"/> is true
    /// are intercepted; Windows <c>SessionEnding</c>, <c>AppUpdateService.LaunchInstallerAndExit</c>,
    /// and explicit tray Exit always proceed.
    /// </summary>
    public bool ShouldCancelMainWindowClose(bool closeToTrayEnabled)
    {
        if (!closeToTrayEnabled)
        {
            return false;
        }

        if (_isExiting || _isSessionEnding || _forceExitRequested)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Runs all registered graceful cleanup targets in parallel within <see cref="GracefulBudget"/> (default 2s).
    /// On completion or timeout, disposes the host <c>KILL_ON_JOB_CLOSE</c> Job Object so zero descendant
    /// processes remain, and invokes the host shutdown callback without blocking the UI thread.
    /// </summary>
    public Task ExitAsync(string reason = "user_exit", CancellationToken ct = default)
    {
        if (Interlocked.CompareExchange(ref _exitStarted, 1, 0) != 0)
        {
            return _exitTask ?? Task.CompletedTask;
        }

        _isExiting = true;
        _forceExitRequested = true;
        _exitTask = ExecuteExitAsync(reason, ct);
        return _exitTask;
    }

    private async Task ExecuteExitAsync(string reason, CancellationToken ct)
    {
        _logger.Info("host.lifetime", "Unified ExitAsync started", new { reason, budgetMs = _gracefulBudget.TotalMilliseconds });

        List<(string Name, Func<CancellationToken, Task> Cleanup)> snapshot;
        lock (_cleanupLock)
        {
            snapshot = [.. _cleanupTargets];
        }

        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budgetCts.CancelAfter(_gracefulBudget);

        try
        {
            if (snapshot.Count > 0)
            {
                var tasks = snapshot.Select(target => RunTargetSafelyAsync(target.Name, target.Cleanup, budgetCts.Token)).ToArray();
                var allTask = Task.WhenAll(tasks);
                var delayTask = Task.Delay(_gracefulBudget, ct);
                var completed = await Task.WhenAny(allTask, delayTask).ConfigureAwait(false);
                if (completed != allTask || !allTask.IsCompletedSuccessfully || _timedOut || budgetCts.IsCancellationRequested)
                {
                    _timedOut = true;
                    _logger.Warn("host.lifetime", "Graceful cleanup exceeded 2s budget; terminating host JobObject", new { reason });
                }
            }
        }
        catch (OperationCanceledException)
        {
            _timedOut = true;
        }
        catch (Exception ex)
        {
            _logger.Warn("host.lifetime", $"Unexpected error during ExitAsync: {ex.Message}");
        }
        finally
        {
            DisposeHostJobObject();
            try
            {
                _shutdownCallback?.Invoke();
            }
            catch (Exception ex)
            {
                _logger.Warn("host.lifetime", $"Shutdown callback failed: {ex.Message}");
            }
        }
    }

    private async Task RunTargetSafelyAsync(string name, Func<CancellationToken, Task> cleanup, CancellationToken ct)
    {
        try
        {
            await Task.Run(() => cleanup(ct), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _timedOut = true;
            _logger.Warn("host.lifetime", $"Cleanup target '{name}' timed out or cancelled.");
        }
        catch (Exception ex)
        {
            _logger.Warn("host.lifetime", $"Cleanup target '{name}' failed: {ex.Message}");
        }
    }

    private void DisposeHostJobObject()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_hostJobObject is not null)
        {
            try
            {
                _hostJobObject.Dispose();
                _jobObjectDisposed = true;
            }
            catch (Exception ex)
            {
                _logger.Warn("host.lifetime", $"Host JobObject dispose failed: {ex.Message}");
            }
        }
        else
        {
            _jobObjectDisposed = true;
        }
    }

    public void Dispose()
    {
        DisposeHostJobObject();
    }
}
