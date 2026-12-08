using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using WorkFunny.Engine.Diagnostics;

namespace WorkFunny.Host.Services;

/// <summary>
/// Manages the Windows system tray icon, native context menu (Show Main Window, Quick Ask, Exit),
/// foreground-lock-safe window activation, and Windows Toast / unpackaged fallback notifications
/// with AUMID shortcut registration.
/// </summary>
public sealed class TrayAndNotificationService : IDisposable
{
    public const string DefaultAumid = "WorkFunny.Desktop";
    private const int WmApp = 0x8000;
    private const int WmTrayCallback = WmApp + 0x42;
    private const int WmLButtonUp = 0x0202;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmRButtonUp = 0x0205;
    private const int WmContextMenu = 0x007B;
    private const int NinSelect = 0x0400;
    private const int NinBalloonUserClick = 0x0405;

    private const uint CmdShowMain = 1001;
    private const uint CmdQuickAsk = 1002;
    private const uint CmdExit = 1003;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NimSetVersion = 0x00000004;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint NifInfo = 0x00000010;
    private const uint NiifInfo = 0x00000001;
    private const uint NiifError = 0x00000003;
    private const uint NotifyIconVersion4 = 4;

    private const uint ImageIcon = 1;
    private const uint LrLoadFromFile = 0x00000010;
    private const uint LrDefaultSize = 0x00000040;
    private const int SmCxSmIcon = 49;
    private const int SmCySmIcon = 50;
    private static readonly IntPtr IdiApplication = new(32512);
    private static readonly IntPtr HwndMessage = new(-3);

    private readonly LocalDiagnosticLogger _logger;
    private readonly Action _onShowMainWindow;
    private readonly Action _onOpenQuickAsk;
    private readonly Action _onExitRequested;
    private readonly List<Window> _activeFallbackPopups = [];

    private HwndSource? _trayHwndSource;
    private IntPtr _hIcon;
    private bool _ownsIcon;
    private bool _trayAdded;
    private bool _disposed;
    private Action? _pendingBalloonClickAction;

    public TrayAndNotificationService(
        Action onShowMainWindow,
        Action onOpenQuickAsk,
        Action onExitRequested,
        LocalDiagnosticLogger? logger = null)
    {
        _onShowMainWindow = onShowMainWindow ?? throw new ArgumentNullException(nameof(onShowMainWindow));
        _onOpenQuickAsk = onOpenQuickAsk ?? throw new ArgumentNullException(nameof(onOpenQuickAsk));
        _onExitRequested = onExitRequested ?? throw new ArgumentNullException(nameof(onExitRequested));
        _logger = logger ?? LocalDiagnosticLogger.Default;
    }

    public bool IsTrayInitialized => _trayAdded && !_disposed;

    public bool Initialize()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        TryEnsureAumidShortcut(DefaultAumid, "WorkFunny");

        if (_trayAdded)
        {
            return true;
        }

        try
        {
            var parameters = new HwndSourceParameters("WorkFunnyTraySink")
            {
                Width = 0,
                Height = 0,
                PositionX = 0,
                PositionY = 0,
                WindowStyle = 0,
                ParentWindow = HwndMessage
            };

            _trayHwndSource = new HwndSource(parameters);
            _trayHwndSource.AddHook(TrayWndProc);

            LoadTrayIcon();

            var nid = CreateBaseNotifyIconData(_trayHwndSource.Handle);
            nid.uFlags = NifMessage | NifIcon | NifTip;
            nid.uCallbackMessage = WmTrayCallback;
            nid.hIcon = _hIcon;
            nid.szTip = "WorkFunny";

            _trayAdded = Shell_NotifyIconW(NimAdd, ref nid);
            if (_trayAdded)
            {
                nid.uTimeoutOrVersion = NotifyIconVersion4;
                Shell_NotifyIconW(NimSetVersion, ref nid);
                _logger.Info("host.tray", "System tray icon initialized");
            }
            else
            {
                _logger.Warn("host.tray", "Shell_NotifyIconW(NIM_ADD) returned false");
            }

            return _trayAdded;
        }
        catch (Exception ex)
        {
            _logger.Warn("host.tray", $"Tray initialization failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Best-effort AUMID process registration + Start Menu shortcut creation so Windows Toast
    /// notifications work for both packaged and unpackaged desktop installs without crashing.
    /// </summary>
    public bool TryEnsureAumidShortcut(string aumid, string appName)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(aumid))
        {
            return false;
        }

        try
        {
            _ = SetCurrentProcessExplicitAppUserModelID(aumid);

            var exePath = Process.GetCurrentProcess().MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                return false;
            }

            var programsDir = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            if (string.IsNullOrWhiteSpace(programsDir))
            {
                return false;
            }

            var shortcutPath = Path.Combine(programsDir, $"{appName}.lnk");
            if (File.Exists(shortcutPath))
            {
                return true;
            }

            var link = (IShellLinkW)new CShellLink();
            try
            {
                link.SetPath(exePath);
                link.SetWorkingDirectory(Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory);
                link.SetDescription(appName);

                var propertyStore = (IPropertyStore)link;
                var aumidKey = new PropertyKey(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 5);
                var propVariant = PropVariant.FromString(aumid);
                try
                {
                    propertyStore.SetValue(ref aumidKey, ref propVariant);
                    propertyStore.Commit();
                }
                finally
                {
                    propVariant.Dispose();
                }

                var persistFile = (IPersistFile)link;
                persistFile.Save(shortcutPath, true);
                return true;
            }
            finally
            {
                if (Marshal.IsComObject(link))
                {
                    Marshal.ReleaseComObject(link);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("host.toast", $"AUMID shortcut registration skipped (unpackaged fallback active): {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Shows a Windows notification (tray balloon when available) plus a lightweight unpackaged
    /// native WPF toast fallback so notifications never silently drop or crash on unpackaged builds.
    /// </summary>
    public void ShowNotification(
        string title,
        string message,
        bool isError = false,
        Action? onClick = null)
    {
        if (_disposed)
        {
            return;
        }

        _pendingBalloonClickAction = onClick;

        if (_trayAdded && _trayHwndSource is not null)
        {
            try
            {
                var nid = CreateBaseNotifyIconData(_trayHwndSource.Handle);
                nid.uFlags = NifInfo;
                nid.szInfoTitle = Truncate(title, 63);
                nid.szInfo = Truncate(message, 255);
                nid.dwInfoFlags = isError ? NiifError : NiifInfo;
                Shell_NotifyIconW(NimModify, ref nid);
            }
            catch (Exception ex)
            {
                _logger.Warn("host.toast", $"Tray balloon notification failed: {ex.Message}");
            }
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null)
        {
            _ = dispatcher.InvokeAsync(() => ShowFallbackWpfToast(title, message, isError, onClick));
        }
    }

    /// <summary>
    /// Restores and activates a WPF <see cref="Window"/> while bypassing Windows foreground
    /// activation lock restrictions using <c>AllowSetForegroundWindow</c> / <c>AttachThreadInput</c>
    /// and a safe <c>Topmost</c> fallback.
    /// </summary>
    public static void ActivateWindowWithForegroundFallback(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        if (!window.IsVisible)
        {
            window.Show();
        }

        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        if (OperatingSystem.IsWindows())
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero)
            {
                _ = AllowSetForegroundWindow(-1);
                var foregroundHwnd = GetForegroundWindow();
                var currentThreadId = GetCurrentThreadId();
                var foregroundThreadId = foregroundHwnd != IntPtr.Zero
                    ? GetWindowThreadProcessId(foregroundHwnd, out _)
                    : 0;

                var attached = false;
                try
                {
                    if (foregroundThreadId != 0 && foregroundThreadId != currentThreadId)
                    {
                        attached = AttachThreadInput(foregroundThreadId, currentThreadId, true);
                    }

                    ShowWindow(hwnd, SwShow);
                    BringWindowToTop(hwnd);
                    _ = SetForegroundWindow(hwnd);
                }
                finally
                {
                    if (attached)
                    {
                        AttachThreadInput(foregroundThreadId, currentThreadId, false);
                    }
                }
            }
        }

        var wasTopmost = window.Topmost;
        if (!wasTopmost)
        {
            window.Topmost = true;
            window.Topmost = false;
        }

        window.Activate();
        window.Focus();
    }

    private void ShowFallbackWpfToast(string title, string message, bool isError, Action? onClick)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            var toast = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                Topmost = true,
                Width = 340,
                SizeToContent = SizeToContent.Height,
                ShowActivated = false
            };

            var card = new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(isError ? Color.FromRgb(220, 38, 38) : Color.FromRgb(59, 130, 246)),
                Background = new SolidColorBrush(Color.FromRgb(24, 24, 27)),
                Padding = new Thickness(14, 12, 14, 12),
                Cursor = Cursors.Hand
            };

            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = title,
                Foreground = new SolidColorBrush(isError ? Color.FromRgb(248, 113, 113) : Color.FromRgb(96, 165, 250)),
                FontWeight = FontWeights.SemiBold,
                FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            stack.Children.Add(new TextBlock
            {
                Text = message,
                Foreground = new SolidColorBrush(Color.FromRgb(228, 228, 231)),
                FontSize = 12,
                Margin = new Thickness(0, 4, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 56
            });
            card.Child = stack;
            toast.Content = card;

            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
            void CloseToast()
            {
                timer.Stop();
                _activeFallbackPopups.Remove(toast);
                try
                {
                    if (toast.IsVisible)
                    {
                        toast.Close();
                    }
                }
                catch
                {
                    // Ignore close errors during shutdown.
                }
            }

            timer.Tick += (_, _) => CloseToast();
            toast.Closed += (_, _) =>
            {
                timer.Stop();
                _activeFallbackPopups.Remove(toast);
            };
            card.MouseLeftButtonUp += (_, _) =>
            {
                CloseToast();
                _onShowMainWindow();
                onClick?.Invoke();
            };

            _activeFallbackPopups.Add(toast);
            toast.Loaded += (_, _) =>
            {
                var area = SystemParameters.WorkArea;
                toast.Left = area.Right - toast.ActualWidth - 16;
                var stackOffset = Math.Max(0, (_activeFallbackPopups.Count - 1) * 96);
                toast.Top = Math.Max(area.Top + 16, area.Bottom - toast.ActualHeight - 16 - stackOffset);
            };
            toast.Show();
            timer.Start();
        }
        catch (Exception ex)
        {
            _logger.Warn("host.toast", $"Fallback WPF toast error: {ex.Message}");
        }
    }

    private IntPtr TrayWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmTrayCallback)
        {
            return IntPtr.Zero;
        }

        var eventCode = (int)(lParam.ToInt64() & 0xFFFF);
        switch (eventCode)
        {
            case WmLButtonUp:
            case WmLButtonDblClk:
            case NinSelect:
                handled = true;
                _onShowMainWindow();
                break;

            case NinBalloonUserClick:
                handled = true;
                _onShowMainWindow();
                _pendingBalloonClickAction?.Invoke();
                break;

            case WmRButtonUp:
            case WmContextMenu:
                handled = true;
                ShowNativeTrayContextMenu(hwnd);
                break;
        }

        return IntPtr.Zero;
    }

    private void ShowNativeTrayContextMenu(IntPtr hwnd)
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            return;
        }

        try
        {
            AppendMenuW(menu, MfString, (UIntPtr)CmdShowMain, "显示主窗口");
            AppendMenuW(menu, MfString, (UIntPtr)CmdQuickAsk, "快问 (Ctrl+Alt+Space)");
            AppendMenuW(menu, MfSeparator, UIntPtr.Zero, null);
            AppendMenuW(menu, MfString, (UIntPtr)CmdExit, "退出 WorkFunny");

            GetCursorPos(out var pt);
            SetForegroundWindow(hwnd);
            var selected = TrackPopupMenuEx(
                menu,
                TpmReturnCmd | TpmNonotify | TpmRightButton,
                pt.X,
                pt.Y,
                hwnd,
                IntPtr.Zero);

            switch (selected)
            {
                case CmdShowMain:
                    _onShowMainWindow();
                    break;
                case CmdQuickAsk:
                    _onOpenQuickAsk();
                    break;
                case CmdExit:
                    _onExitRequested();
                    break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private void LoadTrayIcon()
    {
        var cx = GetSystemMetrics(SmCxSmIcon);
        var cy = GetSystemMetrics(SmCySmIcon);
        if (cx <= 0) cx = 32;
        if (cy <= 0) cy = 32;

        // 1. Prefer crisp multi-res app-icon.ico shipped alongside the executable
        var iconPath = Path.Combine(AppContext.BaseDirectory, "assets", "app-icon.ico");
        if (!File.Exists(iconPath))
        {
            iconPath = Path.Combine(AppContext.BaseDirectory, "app-icon.ico");
        }

        if (File.Exists(iconPath))
        {
            var loaded = LoadImageW(IntPtr.Zero, iconPath, ImageIcon, cx, cy, LrLoadFromFile);
            if (loaded == IntPtr.Zero)
            {
                loaded = LoadImageW(IntPtr.Zero, iconPath, ImageIcon, 0, 0, LrLoadFromFile | LrDefaultSize);
            }
            if (loaded != IntPtr.Zero)
            {
                _hIcon = loaded;
                _ownsIcon = true;
                return;
            }
        }

        // 2. Fallback to the Win32 ApplicationIcon embedded in WorkFunny.Host.exe (resource ID 32512 / index 0)
        var moduleHandle = GetModuleHandleW(null);
        if (moduleHandle != IntPtr.Zero)
        {
            var fromModule = LoadImageW(moduleHandle, IdiApplication, ImageIcon, cx, cy, 0);
            if (fromModule != IntPtr.Zero)
            {
                _hIcon = fromModule;
                _ownsIcon = true;
                return;
            }
        }

        var exePath = Process.GetCurrentProcess().MainModule?.FileName;
        if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
        {
            var largeIcons = new IntPtr[1];
            var smallIcons = new IntPtr[1];
            var extracted = ExtractIconExW(exePath, 0, largeIcons, smallIcons, 1);
            if (extracted > 0)
            {
                var chosen = smallIcons[0] != IntPtr.Zero ? smallIcons[0] : largeIcons[0];
                if (smallIcons[0] != IntPtr.Zero && largeIcons[0] != IntPtr.Zero)
                {
                    DestroyIcon(largeIcons[0]);
                }
                if (chosen != IntPtr.Zero)
                {
                    _hIcon = chosen;
                    _ownsIcon = true;
                    return;
                }
            }
        }

        // 3. Last resort: generic Windows application icon
        _hIcon = LoadIconW(IntPtr.Zero, IdiApplication);
        _ownsIcon = false;
    }

    private static NotifyIconData CreateBaseNotifyIconData(IntPtr hwnd)
        => new()
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
            hWnd = hwnd,
            uID = 1,
            szTip = string.Empty,
            szInfo = string.Empty,
            szInfoTitle = string.Empty
        };

    private static string Truncate(string? value, int maxLen)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= maxLen ? value : value[..maxLen];
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        foreach (var popup in _activeFallbackPopups.ToList())
        {
            try
            {
                popup.Close();
            }
            catch
            {
                // Ignore popup cleanup errors.
            }
        }
        _activeFallbackPopups.Clear();

        if (_trayAdded && _trayHwndSource is not null)
        {
            try
            {
                var nid = CreateBaseNotifyIconData(_trayHwndSource.Handle);
                Shell_NotifyIconW(NimDelete, ref nid);
            }
            catch
            {
                // Ignore tray cleanup errors.
            }
            _trayAdded = false;
        }

        if (_ownsIcon && _hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
            _ownsIcon = false;
        }

        if (_trayHwndSource is not null)
        {
            _trayHwndSource.RemoveHook(TrayWndProc);
            _trayHwndSource.Dispose();
            _trayHwndSource = null;
        }
    }

    private const uint MfString = 0x00000000;
    private const uint MfSeparator = 0x00000800;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmNonotify = 0x0080;
    private const uint TpmReturnCmd = 0x0100;
    private const int SwShow = 5;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NotifyIconData lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appID);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImageW(IntPtr hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImageW(IntPtr hInst, IntPtr name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(
        string lpszFile,
        int nIconIndex,
        [Out] IntPtr[]? phiconLarge,
        [Out] IntPtr[]? phiconSmall,
        uint nIcons);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint TrackPopupMenuEx(IntPtr hmenu, uint fuFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int dwProcessId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class CShellLink { }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    private interface IPropertyStore
    {
        void GetCount(out uint cProps);
        void GetAt(uint iProp, out PropertyKey pkey);
        void GetValue(ref PropertyKey key, out PropVariant pv);
        void SetValue(ref PropertyKey key, ref PropVariant pv);
        void Commit();
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig]
        int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey
    {
        public Guid fmtid;
        public uint pid;

        public PropertyKey(Guid fmtid, uint pid)
        {
            this.fmtid = fmtid;
            this.pid = pid;
        }
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PropVariant : IDisposable
    {
        [FieldOffset(0)]
        public ushort vt;
        [FieldOffset(8)]
        public IntPtr pwszVal;

        private const ushort VtLpwstr = 31;

        public static PropVariant FromString(string value) => new()
        {
            vt = VtLpwstr,
            pwszVal = Marshal.StringToCoTaskMemUni(value)
        };

        public void Dispose()
        {
            if (pwszVal != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(pwszVal);
                pwszVal = IntPtr.Zero;
            }
            vt = 0;
        }
    }
}
