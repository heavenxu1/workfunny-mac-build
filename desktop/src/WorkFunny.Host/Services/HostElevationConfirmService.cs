using System.Windows;
using System.Windows.Threading;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Diagnostics;
using WorkFunny.Host.Views;

namespace WorkFunny.Host.Services;

/// <summary>
/// Marshals privileged RPC elevation confirmation requests to the WPF UI dispatcher,
/// presents <see cref="ElevationConfirmWindow"/>, and fails closed (<c>false</c>) on any error or cancellation.
/// </summary>
public sealed class HostElevationConfirmService : IRpcElevationConfirmService
{
    private readonly Dispatcher _dispatcher;
    private readonly Func<Window?>? _ownerProvider;
    private readonly Func<CancellationToken, Task<string?>>? _currentApiBaseUrlProvider;
    private readonly LocalDiagnosticLogger? _logger;

    public HostElevationConfirmService(
        Dispatcher dispatcher,
        Func<Window?>? ownerProvider = null,
        Func<CancellationToken, Task<string?>>? currentApiBaseUrlProvider = null,
        LocalDiagnosticLogger? logger = null)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _ownerProvider = ownerProvider;
        _currentApiBaseUrlProvider = currentApiBaseUrlProvider;
        _logger = logger;
    }

    public async Task<bool> ConfirmAsync(RpcElevationRequest request, CancellationToken ct = default)
    {
        if (request is null || ct.IsCancellationRequested)
        {
            return false;
        }

        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            return false;
        }

        string? currentApiBaseUrl = null;
        if (string.Equals(request.Method, "app.saveSettings", StringComparison.Ordinal) &&
            _currentApiBaseUrlProvider is not null)
        {
            try
            {
                currentApiBaseUrl = await _currentApiBaseUrlProvider(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                _logger?.Warn("host.elevation", $"Failed to load current apiBaseUrl for elevation dialog: {ex.Message}");
            }
        }

        try
        {
            var result = await _dispatcher.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested ||
                    _dispatcher.HasShutdownStarted ||
                    _dispatcher.HasShutdownFinished)
                {
                    return false;
                }

                var window = new ElevationConfirmWindow(request, currentApiBaseUrl);
                var owner = _ownerProvider?.Invoke();
                if (owner is not null && owner.IsLoaded && owner.IsVisible)
                {
                    window.Owner = owner;
                }
                else
                {
                    window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                }

                using var cancelReg = ct.Register(() =>
                {
                    if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
                    {
                        return;
                    }

                    _ = _dispatcher.BeginInvoke(() =>
                    {
                        try
                        {
                            if (window.IsLoaded)
                            {
                                window.DialogResult = false;
                                window.Close();
                            }
                        }
                        catch
                        {
                            // Ignore close races during shutdown/cancellation.
                        }
                    });
                });

                return window.ShowDialog() == true;
            }, DispatcherPriority.Normal, ct).Task.ConfigureAwait(false);

            return result;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger?.Error("host.elevation", $"Elevation confirmation failed closed for '{request.Method}'", ex);
            return false;
        }
    }
}
