using System.Runtime.InteropServices;
using System.Windows.Interop;
using WorkFunny.Engine.Diagnostics;

namespace WorkFunny.Host.Services;

/// <summary>
/// Registers and listens for the global <c>Ctrl + Alt + Space</c> QuickAsk hotkey on an
/// independent <c>HWND_MESSAGE</c> message-only window so it operates even when the main window is hidden.
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    public const int DefaultHotkeyId = 0x5746; // "WF"
    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModNoRepeat = 0x4000;
    public const uint VkSpace = 0x20;
    private const int WmHotkey = 0x0312;
    private static readonly IntPtr HwndMessage = new(-3);

    private readonly LocalDiagnosticLogger _logger;
    private HwndSource? _hwndSource;
    private bool _registered;
    private bool _disposed;

    public GlobalHotkeyService(LocalDiagnosticLogger? logger = null)
    {
        _logger = logger ?? LocalDiagnosticLogger.Default;
    }

    public bool IsRegistered => _registered && !_disposed;

    public event Action? HotkeyPressed;

    /// <summary>
    /// Creates the <c>HWND_MESSAGE</c> sink and registers <c>Ctrl + Alt + Space</c>.
    /// Returns false cleanly if registration fails (e.g., hotkey already claimed by another app).
    /// </summary>
    public bool Start(uint modifiers = ModControl | ModAlt | ModNoRepeat, uint virtualKey = VkSpace)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_registered)
        {
            return true;
        }

        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            var parameters = new HwndSourceParameters("WorkFunnyGlobalHotkeySink")
            {
                Width = 0,
                Height = 0,
                PositionX = 0,
                PositionY = 0,
                WindowStyle = 0,
                ParentWindow = HwndMessage
            };

            _hwndSource = new HwndSource(parameters);
            _hwndSource.AddHook(WndProc);

            _registered = RegisterHotKey(_hwndSource.Handle, DefaultHotkeyId, modifiers, virtualKey);
            if (!_registered)
            {
                var err = Marshal.GetLastWin32Error();
                _logger.Warn("host.hotkey", "Failed to register global hotkey Ctrl+Alt+Space", new { win32Error = err });
                CleanupHwnd();
                return false;
            }

            _logger.Info("host.hotkey", "Registered global hotkey Ctrl+Alt+Space on HWND_MESSAGE");
            return true;
        }
        catch (Exception ex)
        {
            _logger.Warn("host.hotkey", $"Global hotkey initialization failed: {ex.Message}");
            CleanupHwnd();
            return false;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == DefaultHotkeyId)
        {
            handled = true;
            HotkeyPressed?.Invoke();
        }

        return IntPtr.Zero;
    }

    private void CleanupHwnd()
    {
        if (_hwndSource is not null)
        {
            if (_registered && _hwndSource.Handle != IntPtr.Zero)
            {
                try
                {
                    UnregisterHotKey(_hwndSource.Handle, DefaultHotkeyId);
                }
                catch
                {
                    // Ignore teardown errors.
                }
            }

            _registered = false;
            _hwndSource.RemoveHook(WndProc);
            _hwndSource.Dispose();
            _hwndSource = null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CleanupHwnd();
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
