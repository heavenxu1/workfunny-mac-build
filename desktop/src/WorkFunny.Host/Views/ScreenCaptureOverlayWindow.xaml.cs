using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using WorkFunny.Host.Services;

namespace WorkFunny.Host.Views;

/// <summary>
/// Per-monitor native WPF overlay window for mixed-DPI region selection.
/// Never embeds WebView2 (WPF Red Line 1 compliant); uses AllowsTransparency=True
/// solely for the translucent selection scrim and applies WDA_EXCLUDEFROMCAPTURE
/// so the overlay itself never appears in captured screenshots.
/// </summary>
public partial class ScreenCaptureOverlayWindow : Window
{
    private const int MinSelectionPhysicalPixels = 4;
    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNoActivate = 0x0010;

    private readonly MonitorDisplayInfo _monitor;
    private bool _isDragging;
    private Point _dragStartDip;
    private DipRect _currentDipRect;

    public ScreenCaptureOverlayWindow(MonitorDisplayInfo monitor)
    {
        _monitor = monitor ?? throw new ArgumentNullException(nameof(monitor));
        InitializeComponent();

        WindowStartupLocation = WindowStartupLocation.Manual;
        var initialDips = ScreenCaptureService.PhysicalToWindowDips(
            monitor.PhysicalBounds,
            monitor.DpiX,
            monitor.DpiY);
        Left = initialDips.Left;
        Top = initialDips.Top;
        Width = initialDips.Width;
        Height = initialDips.Height;

        SourceInitialized += OnSourceInitialized;
        Loaded += (_, _) => UpdateScrimGeometry(null);
        SizeChanged += (_, _) => UpdateScrimGeometry(_isDragging ? _currentDipRect : null);
    }

    public MonitorDisplayInfo Monitor => _monitor;

    public event Action<ScreenCaptureOverlayWindow, PhysicalPixelRect>? SelectionCompleted;
    public event Action<ScreenCaptureOverlayWindow>? SelectionCancelled;

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        // Exclude this overlay window from GDI/DWM/WGC screen captures.
        ScreenCaptureService.TrySetWindowExcludeFromCapture(hwnd, out _);

        // Position using exact physical monitor pixel bounds to avoid initial-DPI scaling drift
        // across mixed-DPI multi-monitor configurations.
        SetWindowPos(
            hwnd,
            HwndTopmost,
            _monitor.PhysicalBounds.X,
            _monitor.PhysicalBounds.Y,
            _monitor.PhysicalBounds.Width,
            _monitor.PhysicalBounds.Height,
            SwpNoActivate);
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            SelectionCancelled?.Invoke(this);
        }
    }

    private void OnCanvasMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        SelectionCancelled?.Invoke(this);
    }

    private void OnCanvasMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isDragging = true;
        _dragStartDip = e.GetPosition(RootGrid);
        _currentDipRect = new DipRect(_dragStartDip.X, _dragStartDip.Y, 0, 0);
        ScrimPath.CaptureMouse();
        UpdateSelectionVisuals(_currentDipRect);
    }

    private void OnCanvasMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragging)
        {
            return;
        }

        var current = e.GetPosition(RootGrid);
        var left = Math.Min(_dragStartDip.X, current.X);
        var top = Math.Min(_dragStartDip.Y, current.Y);
        var width = Math.Abs(current.X - _dragStartDip.X);
        var height = Math.Abs(current.Y - _dragStartDip.Y);

        _currentDipRect = new DipRect(left, top, width, height);
        UpdateSelectionVisuals(_currentDipRect);
    }

    private void OnCanvasMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging)
        {
            return;
        }

        _isDragging = false;
        if (ScrimPath.IsMouseCaptured)
        {
            ScrimPath.ReleaseMouseCapture();
        }

        var physical = ConvertLocalDipsToPhysical(_currentDipRect);
        if (physical.Width < MinSelectionPhysicalPixels || physical.Height < MinSelectionPhysicalPixels)
        {
            SelectionBorder.Visibility = Visibility.Collapsed;
            InfoBadge.Visibility = Visibility.Collapsed;
            UpdateScrimGeometry(null);
            return;
        }

        SelectionCompleted?.Invoke(this, physical);
    }

    private PhysicalPixelRect ConvertLocalDipsToPhysical(DipRect localDipRect)
    {
        var dpiScale = VisualTreeHelper.GetDpi(this);
        var dpiX = dpiScale.PixelsPerInchX > 0 ? (uint)Math.Round(dpiScale.PixelsPerInchX) : _monitor.DpiX;
        var dpiY = dpiScale.PixelsPerInchY > 0 ? (uint)Math.Round(dpiScale.PixelsPerInchY) : _monitor.DpiY;

        return ScreenCaptureService.LocalDipsToPhysicalRect(
            localDipRect,
            _monitor.PhysicalBounds,
            dpiX,
            dpiY);
    }

    private void UpdateSelectionVisuals(DipRect rect)
    {
        if (rect.IsEmpty)
        {
            SelectionBorder.Visibility = Visibility.Collapsed;
            InfoBadge.Visibility = Visibility.Collapsed;
            UpdateScrimGeometry(null);
            return;
        }

        Canvas.SetLeft(SelectionBorder, rect.Left);
        Canvas.SetTop(SelectionBorder, rect.Top);
        SelectionBorder.Width = rect.Width;
        SelectionBorder.Height = rect.Height;
        SelectionBorder.Visibility = Visibility.Visible;

        var physical = ConvertLocalDipsToPhysical(rect);
        InfoBadgeText.Text = $"{physical.Width} × {physical.Height} px  ({Math.Round(_monitor.ScaleX * 100)}%)";

        var badgeTop = rect.Top >= 32 ? rect.Top - 30 : rect.Bottom + 6;
        var badgeLeft = Math.Max(8, Math.Min(rect.Left, Math.Max(8, ActualWidth - 180)));
        Canvas.SetLeft(InfoBadge, badgeLeft);
        Canvas.SetTop(InfoBadge, badgeTop);
        InfoBadge.Visibility = Visibility.Visible;

        UpdateScrimGeometry(rect);
    }

    private void UpdateScrimGeometry(DipRect? cutout)
    {
        var fullWidth = ActualWidth > 0 ? ActualWidth : Width;
        var fullHeight = ActualHeight > 0 ? ActualHeight : Height;
        if (fullWidth <= 0 || fullHeight <= 0)
        {
            return;
        }

        var outer = new RectangleGeometry(new Rect(0, 0, fullWidth, fullHeight));
        if (cutout is { IsEmpty: false } active)
        {
            var inner = new RectangleGeometry(new Rect(active.Left, active.Top, active.Width, active.Height));
            ScrimPath.Data = new CombinedGeometry(GeometryCombineMode.Exclude, outer, inner);
        }
        else
        {
            ScrimPath.Data = outer;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);
}

/// <summary>
/// Coordinates one <see cref="ScreenCaptureOverlayWindow"/> per physical monitor on the WPF UI thread.
/// </summary>
public static class ScreenCaptureOverlayCoordinator
{
    public sealed record OverlaySelection(PhysicalPixelRect Region, MonitorDisplayInfo Monitor);

    /// <summary>
    /// Opens an overlay window on each physical monitor and awaits the user's region selection or cancellation.
    /// Returns null if the user cancels via Esc or right-click.
    /// </summary>
    public static Task<OverlaySelection?> SelectRegionAsync(CancellationToken ct = default)
    {
        var monitors = ScreenCaptureService.EnumerateMonitors();
        if (monitors.Count == 0)
        {
            return Task.FromResult<OverlaySelection?>(null);
        }

        var tcs = new TaskCompletionSource<OverlaySelection?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var windows = new List<ScreenCaptureOverlayWindow>(monitors.Count);
        var completed = 0;

        void CloseAll()
        {
            foreach (var win in windows)
            {
                try
                {
                    if (win.IsVisible)
                    {
                        win.Close();
                    }
                }
                catch
                {
                    // Ignore already-closing windows.
                }
            }
        }

        CancellationTokenRegistration ctr = default;
        if (ct.CanBeCanceled)
        {
            ctr = ct.Register(() =>
            {
                if (Interlocked.Exchange(ref completed, 1) == 0)
                {
                    var app = Application.Current;
                    if (app is not null && !app.Dispatcher.CheckAccess())
                    {
                        app.Dispatcher.BeginInvoke(CloseAll);
                    }
                    else
                    {
                        CloseAll();
                    }

                    tcs.TrySetCanceled(ct);
                }
            });
        }

        foreach (var monitor in monitors)
        {
            var overlay = new ScreenCaptureOverlayWindow(monitor);
            overlay.SelectionCompleted += (sender, region) =>
            {
                if (Interlocked.Exchange(ref completed, 1) == 0)
                {
                    ctr.Dispose();
                    CloseAll();
                    tcs.TrySetResult(new OverlaySelection(region, sender.Monitor));
                }
            };
            overlay.SelectionCancelled += _ =>
            {
                if (Interlocked.Exchange(ref completed, 1) == 0)
                {
                    ctr.Dispose();
                    CloseAll();
                    tcs.TrySetResult(null);
                }
            };
            overlay.Closed += (_, _) =>
            {
                if (Interlocked.Exchange(ref completed, 1) == 0)
                {
                    ctr.Dispose();
                    CloseAll();
                    tcs.TrySetResult(null);
                }
            };

            windows.Add(overlay);
        }

        foreach (var win in windows)
        {
            win.Show();
        }

        windows[0].Activate();
        return tcs.Task;
    }
}
