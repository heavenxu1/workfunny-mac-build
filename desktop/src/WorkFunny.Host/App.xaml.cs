using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using WorkFunny.Engine.Diagnostics;
using WorkFunny.Host.Services;

namespace WorkFunny.Host;

public partial class App : Application
{
    private SingleInstanceIpcService? _singleInstanceIpc;
    private readonly ConcurrentQueue<string> _pendingStartupPaths = new();

    public AppLifetime Lifetime { get; private set; } = null!;
    public PkceAuthCoordinator PkceCoordinator { get; } = new();

    public event Action<IReadOnlyList<string>>? StartupPathsReceived;
    public event Action<DeepLinkHandleResult>? OAuthCallbackReceived;

    public IReadOnlyList<string> DrainPendingStartupPaths()
    {
        var paths = new List<string>();
        while (_pendingStartupPaths.TryDequeue(out var path))
        {
            paths.Add(path);
        }

        return paths;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        SessionEnding += OnAppSessionEnding;

        Lifetime = new AppLifetime(
            gracefulBudget: AppLifetime.DefaultGracefulBudget,
            createDefaultJobObject: true,
            shutdownCallback: () =>
            {
                if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                {
                    return;
                }
                _ = Dispatcher.InvokeAsync(() => Shutdown(0));
            },
            logger: LocalDiagnosticLogger.Default);

        // Acquire single-instance lock and start Named Pipe server BEFORE MainWindow / WebView2 initialization.
        _singleInstanceIpc = new SingleInstanceIpcService(logger: LocalDiagnosticLogger.Default);
        if (!_singleInstanceIpc.TryAcquirePrimaryInstance(out var wasAbandoned))
        {
            var forwarded = false;
            try
            {
                forwarded = Task.Run(() => _singleInstanceIpc.TryForwardArgsAsync(e.Args))
                    .GetAwaiter()
                    .GetResult();
            }
            catch (Exception ex)
            {
                LocalDiagnosticLogger.Default.Warn(
                    "host.single_instance",
                    "Failed to forward startup arguments to primary instance",
                    new { error = ex.Message });
            }

            LocalDiagnosticLogger.Default.Info(
                "host.single_instance",
                "Secondary instance exiting after forwarding args",
                new { forwarded, argCount = e.Args.Length });

            _singleInstanceIpc.Dispose();
            _singleInstanceIpc = null;
            Shutdown(0);
            return;
        }

        if (_singleInstanceIpc is not null)
        {
            _singleInstanceIpc.ActivationReceived += OnSecondInstanceActivated;
            _singleInstanceIpc.StartServer();
            Lifetime.RegisterCleanup("SingleInstanceIpc", () =>
            {
                _singleInstanceIpc.ActivationReceived -= OnSecondInstanceActivated;
                _singleInstanceIpc.Dispose();
                _singleInstanceIpc = null;
            });
        }

        if (wasAbandoned)
        {
            LocalDiagnosticLogger.Default.Warn(
                "host.single_instance",
                "Primary instance recovered an abandoned single-instance mutex");
        }

        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";
        LocalDiagnosticLogger.Default.Info(
            "host.lifecycle",
            "WorkFunny.Host starting",
            new
            {
                version,
                os = RuntimeInformation.OSDescription,
                arch = RuntimeInformation.OSArchitecture.ToString(),
                framework = RuntimeInformation.FrameworkDescription,
                logsDir = LocalDiagnosticLogger.Default.LogsDirectory,
            });

        ProcessIncomingArguments(e.Args);
        base.OnStartup(e);
    }

    private void OnAppSessionEnding(object sender, SessionEndingCancelEventArgs e)
    {
        LocalDiagnosticLogger.Default.Info(
            "host.lifecycle",
            "Windows SessionEnding received; initiating unified ExitAsync",
            new { reason = e.ReasonSessionEnding.ToString() });
        Lifetime?.MarkSessionEnding();
        _ = Lifetime?.ExitAsync($"session_ending:{e.ReasonSessionEnding}");
    }

    protected override void OnExit(ExitEventArgs e)
    {
        LocalDiagnosticLogger.Default.Info("host.lifecycle", "WorkFunny.Host exiting", new { exitCode = e.ApplicationExitCode });
        SessionEnding -= OnAppSessionEnding;
        if (_singleInstanceIpc is not null)
        {
            _singleInstanceIpc.ActivationReceived -= OnSecondInstanceActivated;
            _singleInstanceIpc.Dispose();
            _singleInstanceIpc = null;
        }

        Lifetime?.Dispose();
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
        base.OnExit(e);
    }

    private void OnSecondInstanceActivated(SingleInstanceActivationMessage message)
    {
        ProcessIncomingArguments(message.Args);
        _ = Dispatcher.InvokeAsync(ActivateMainWindow);
    }

    private void ProcessIncomingArguments(IEnumerable<string>? args)
    {
        var classified = SingleInstanceIpcService.ClassifyArguments(args);

        foreach (var deepLink in classified.DeepLinks)
        {
            var result = PkceCoordinator.HandleDeepLink(deepLink);
            if (result.IsAccepted)
            {
                LocalDiagnosticLogger.Default.Info(
                    "host.pkce",
                    "Accepted workfunny:// OAuth callback",
                    new { state = result.State });
                OAuthCallbackReceived?.Invoke(result);
            }
            else
            {
                LocalDiagnosticLogger.Default.Warn(
                    "host.pkce",
                    "Rejected unsolicited or invalid deep link with zero side effects",
                    new { reason = result.Reason });
            }
        }

        if (classified.Paths.Count > 0)
        {
            foreach (var path in classified.Paths)
            {
                _pendingStartupPaths.Enqueue(path);
            }

            StartupPathsReceived?.Invoke(classified.Paths);
        }
    }

    private void ActivateMainWindow()
    {
        var mainWindow = Current?.MainWindow;
        if (mainWindow is null)
        {
            return;
        }

        TrayAndNotificationService.ActivateWindowWithForegroundFallback(mainWindow);
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Debug.WriteLine($"[WorkFunny.Host] DispatcherUnhandledException: {e.Exception}");
        LocalDiagnosticLogger.Default.Error("host.crash", "Unhandled UI dispatcher exception", e.Exception);
        e.Handled = true;
    }

    private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        Debug.WriteLine($"[WorkFunny.Host] UnhandledException: {e.ExceptionObject}");
        if (e.ExceptionObject is Exception ex)
        {
            LocalDiagnosticLogger.Default.Error("host.crash", "Unhandled AppDomain exception", ex, new { isTerminating = e.IsTerminating });
        }
        else
        {
            LocalDiagnosticLogger.Default.Log("ERROR", "host.crash", $"Unhandled non-Exception object: {e.ExceptionObject}", new { isTerminating = e.IsTerminating });
        }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        Debug.WriteLine($"[WorkFunny.Host] UnobservedTaskException: {e.Exception}");
        LocalDiagnosticLogger.Default.Error("host.crash", "Unobserved background task exception", e.Exception);
        e.SetObserved();
    }
}
