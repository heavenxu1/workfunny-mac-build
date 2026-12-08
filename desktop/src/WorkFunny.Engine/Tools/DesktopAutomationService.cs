using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace WorkFunny.Engine.Tools;

public sealed record DesktopScreenBounds(
    int VirtualLeft,
    int VirtualTop,
    int VirtualWidth,
    int VirtualHeight,
    int PrimaryWidth,
    int PrimaryHeight);

public sealed record DesktopWindowInfo(
    long Handle,
    string Title,
    int Left,
    int Top,
    int Width,
    int Height,
    bool IsMinimized);

public sealed record DesktopScreenshotResult(
    string FilePath,
    int Width,
    int Height,
    DesktopScreenBounds ScreenBounds,
    int SizeBytes);

public sealed record DesktopActionResult(
    bool Ok,
    string Action,
    string Summary);

public interface IDesktopAutomationDriver
{
    DesktopScreenBounds GetScreenBounds();
    byte[] CaptureScreenPng(int x, int y, int width, int height);
    IReadOnlyList<DesktopWindowInfo> ListVisibleWindows();
    DesktopWindowInfo? FocusWindow(string? titleContains, long? handle);
    void MoveMouse(int x, int y);
    void MouseClick(int x, int y, string button, int clickCount);
    void MouseDrag(int startX, int startY, int endX, int endY, string button);
    void MouseScroll(int x, int y, int delta);
    void TypeText(string text);
    void SendHotkey(IReadOnlyList<string> keys);
}

/// <summary>
/// Pure-managed + Win32 SendInput / GDI desktop GUI automation service (Computer Use):
/// full/region screen capture, window enumeration/focus, mouse click/drag/scroll, and Unicode keyboard input.
/// </summary>
public sealed class DesktopAutomationService
{
    public const int MaxTypeTextLength = 4000;
    public const int MaxHotkeyLength = 6;
    public const int MaxScreenshotsPerDir = 50;

    private readonly IDesktopAutomationDriver _driver;
    private readonly string _screenshotsDir;

    public DesktopAutomationService(
        IDesktopAutomationDriver? driver = null,
        string? screenshotsDir = null)
    {
        _driver = driver ?? CreateDefaultDriver();
        _screenshotsDir = string.IsNullOrWhiteSpace(screenshotsDir)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WorkFunny", "cache", "desktop-screenshots")
            : Path.GetFullPath(screenshotsDir);
    }

    private static IDesktopAutomationDriver CreateDefaultDriver()
        => OperatingSystem.IsWindows()
            ? new Win32DesktopAutomationDriver()
            : throw new PlatformNotSupportedException("Desktop GUI automation is currently only supported on Windows.");

    public DesktopScreenshotResult CaptureScreenshot(int? x = null, int? y = null, int? width = null, int? height = null)
    {
        var bounds = _driver.GetScreenBounds();
        var capX = x ?? 0;
        var capY = y ?? 0;
        var capW = width ?? bounds.PrimaryWidth;
        var capH = height ?? bounds.PrimaryHeight;

        if (capW <= 0 || capH <= 0)
        {
            throw new ToolExecutionException(
                ToolErrorCode.SCHEMA_VALIDATION,
                retryable: false,
                summary: "Screenshot width and height must be positive.",
                nextAction: "Provide positive width/height or omit them to capture the primary screen.");
        }

        ValidatePointInBounds(capX, capY, bounds);
        ValidatePointInBounds(capX + capW - 1, capY + capH - 1, bounds);

        var pngBytes = _driver.CaptureScreenPng(capX, capY, capW, capH);
        Directory.CreateDirectory(_screenshotsDir);
        PruneOldScreenshots(_screenshotsDir, MaxScreenshotsPerDir - 1);

        var fileName = $"desktop-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.png";
        var fullPath = Path.Combine(_screenshotsDir, fileName);
        File.WriteAllBytes(fullPath, pngBytes);

        return new DesktopScreenshotResult(fullPath, capW, capH, bounds, pngBytes.Length);
    }

    public IReadOnlyList<DesktopWindowInfo> ListWindows(string? titleContains = null, int maxResults = 30)
    {
        var all = _driver.ListVisibleWindows();
        IEnumerable<DesktopWindowInfo> seq = all;
        if (!string.IsNullOrWhiteSpace(titleContains))
        {
            var q = titleContains.Trim();
            seq = seq.Where(w => w.Title.Contains(q, StringComparison.OrdinalIgnoreCase));
        }
        return seq.Take(Math.Clamp(maxResults, 1, 100)).ToList();
    }

    public DesktopActionResult FocusWindow(string? titleContains = null, long? handle = null)
    {
        if (string.IsNullOrWhiteSpace(titleContains) && handle is null)
        {
            throw new ToolExecutionException(
                ToolErrorCode.SCHEMA_VALIDATION,
                retryable: false,
                summary: "Either 'titleContains' or 'handle' is required to focus a window.",
                nextAction: "Call desktop_window with action='list' first to inspect open windows.");
        }

        var win = _driver.FocusWindow(titleContains, handle);
        if (win is null)
        {
            throw new ToolExecutionException(
                ToolErrorCode.TARGET_NOT_FOUND,
                retryable: false,
                summary: $"No matching visible window found (title='{titleContains}', handle={handle}).",
                nextAction: "Call desktop_window with action='list' to inspect exact window titles.");
        }

        return new DesktopActionResult(true, "focus", $"Focused window '{win.Title}' (handle={win.Handle}, bounds=({win.Left},{win.Top},{win.Width}x{win.Height})).");
    }

    public DesktopActionResult PerformMouse(
        string action,
        int x,
        int y,
        int? endX = null,
        int? endY = null,
        int delta = -120,
        string button = "left")
    {
        if (string.IsNullOrWhiteSpace(action))
        {
            throw new ToolExecutionException(ToolErrorCode.SCHEMA_VALIDATION, false, "Mouse action is required.");
        }

        var bounds = _driver.GetScreenBounds();
        ValidatePointInBounds(x, y, bounds);

        var normAction = action.Trim().ToLowerInvariant();
        var normBtn = string.IsNullOrWhiteSpace(button) ? "left" : button.Trim().ToLowerInvariant();
        if (normBtn is not ("left" or "right" or "middle"))
        {
            throw new ToolExecutionException(ToolErrorCode.SCHEMA_VALIDATION, false, $"Unsupported mouse button '{button}'. Expected 'left', 'right', or 'middle'.");
        }

        switch (normAction)
        {
            case "move":
                _driver.MoveMouse(x, y);
                return new DesktopActionResult(true, normAction, $"Moved cursor to ({x}, {y}).");

            case "click":
                _driver.MouseClick(x, y, normBtn, clickCount: 1);
                return new DesktopActionResult(true, normAction, $"Clicked {normBtn} button at ({x}, {y}).");

            case "double_click":
                _driver.MouseClick(x, y, "left", clickCount: 2);
                return new DesktopActionResult(true, normAction, $"Double-clicked at ({x}, {y}).");

            case "right_click":
                _driver.MouseClick(x, y, "right", clickCount: 1);
                return new DesktopActionResult(true, normAction, $"Right-clicked at ({x}, {y}).");

            case "drag":
                if (endX is null || endY is null)
                {
                    throw new ToolExecutionException(ToolErrorCode.SCHEMA_VALIDATION, false, "Mouse drag requires both 'endX' and 'endY'.");
                }
                ValidatePointInBounds(endX.Value, endY.Value, bounds);
                _driver.MouseDrag(x, y, endX.Value, endY.Value, normBtn);
                return new DesktopActionResult(true, normAction, $"Dragged {normBtn} button from ({x}, {y}) to ({endX.Value}, {endY.Value}).");

            case "scroll":
                _driver.MouseScroll(x, y, delta);
                return new DesktopActionResult(true, normAction, $"Scrolled mouse wheel delta={delta} at ({x}, {y}).");

            default:
                throw new ToolExecutionException(ToolErrorCode.SCHEMA_VALIDATION, false, $"Unsupported mouse action '{action}'.");
        }
    }

    public DesktopActionResult PerformKeyboard(string action, string? text = null, IReadOnlyList<string>? keys = null)
    {
        if (string.IsNullOrWhiteSpace(action))
        {
            throw new ToolExecutionException(ToolErrorCode.SCHEMA_VALIDATION, false, "Keyboard action is required.");
        }

        var normAction = action.Trim().ToLowerInvariant();
        switch (normAction)
        {
            case "type":
                if (string.IsNullOrEmpty(text))
                {
                    throw new ToolExecutionException(ToolErrorCode.SCHEMA_VALIDATION, false, "Keyboard 'type' requires non-empty 'text'.");
                }
                if (text.Length > MaxTypeTextLength)
                {
                    throw new ToolExecutionException(ToolErrorCode.SCHEMA_VALIDATION, false, $"Text length {text.Length} exceeds max {MaxTypeTextLength} chars per call.");
                }
                _driver.TypeText(text);
                return new DesktopActionResult(true, normAction, $"Typed {text.Length} character(s).");

            case "press":
            case "hotkey":
                if (keys is null || keys.Count == 0)
                {
                    throw new ToolExecutionException(ToolErrorCode.SCHEMA_VALIDATION, false, $"Keyboard '{normAction}' requires non-empty 'keys' array.");
                }
                if (keys.Count > MaxHotkeyLength)
                {
                    throw new ToolExecutionException(ToolErrorCode.SCHEMA_VALIDATION, false, $"Hotkey key count {keys.Count} exceeds max {MaxHotkeyLength}.");
                }
                _driver.SendHotkey(keys);
                return new DesktopActionResult(true, normAction, $"Sent key sequence: {string.Join("+", keys)}.");

            default:
                throw new ToolExecutionException(ToolErrorCode.SCHEMA_VALIDATION, false, $"Unsupported keyboard action '{action}'.");
        }
    }

    private static void ValidatePointInBounds(int x, int y, DesktopScreenBounds bounds)
    {
        var right = bounds.VirtualLeft + bounds.VirtualWidth;
        var bottom = bounds.VirtualTop + bounds.VirtualHeight;
        if (x < bounds.VirtualLeft || x >= right || y < bounds.VirtualTop || y >= bottom)
        {
            throw new ToolExecutionException(
                ToolErrorCode.SCHEMA_VALIDATION,
                retryable: false,
                summary: $"Coordinate ({x}, {y}) is outside virtual screen bounds [{bounds.VirtualLeft}..{right - 1}, {bounds.VirtualTop}..{bottom - 1}].",
                nextAction: "Call desktop_screenshot first to inspect valid screen coordinates.");
        }
    }

    private static void PruneOldScreenshots(string dir, int keepCount)
    {
        try
        {
            var files = new DirectoryInfo(dir).GetFiles("desktop-*.png")
                .OrderByDescending(f => f.CreationTimeUtc)
                .Skip(Math.Max(0, keepCount))
                .ToList();
            foreach (var f in files)
            {
                f.Delete();
            }
        }
        catch
        {
            // Best-effort cache pruning.
        }
    }
}

[SupportedOSPlatform("windows")]
internal sealed class Win32DesktopAutomationDriver : IDesktopAutomationDriver
{
    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    private const int Srccopy = 0x00CC0020;
    private const int CaptureBlt = 0x40000000;
    private const uint DibRgbColors = 0;
    private const uint BiRgb = 0;
    private const int SwRestore = 9;

    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;
    private const uint MouseEventfMove = 0x0001;
    private const uint MouseEventfLeftDown = 0x0002;
    private const uint MouseEventfLeftUp = 0x0004;
    private const uint MouseEventfRightDown = 0x0008;
    private const uint MouseEventfRightUp = 0x0010;
    private const uint MouseEventfMiddleDown = 0x0020;
    private const uint MouseEventfMiddleUp = 0x0040;
    private const uint MouseEventfWheel = 0x0800;
    private const uint MouseEventfVirtualDesk = 0x4000;
    private const uint MouseEventfAbsolute = 0x8000;

    private const uint KeyEventfKeyUp = 0x0002;
    private const uint KeyEventfUnicode = 0x0004;

    public DesktopScreenBounds GetScreenBounds()
    {
        var vx = GetSystemMetrics(SmXVirtualScreen);
        var vy = GetSystemMetrics(SmYVirtualScreen);
        var vw = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen));
        var vh = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen));
        var pw = Math.Max(1, GetSystemMetrics(SmCxScreen));
        var ph = Math.Max(1, GetSystemMetrics(SmCyScreen));
        return new DesktopScreenBounds(vx, vy, vw, vh, pw, ph);
    }

    public byte[] CaptureScreenPng(int x, int y, int width, int height)
    {
        IntPtr screenDc = IntPtr.Zero;
        IntPtr memDc = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldObj = IntPtr.Zero;

        try
        {
            screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero)
            {
                throw new InvalidOperationException("GetDC(0) failed.");
            }

            memDc = CreateCompatibleDC(screenDc);
            hBitmap = CreateCompatibleBitmap(screenDc, width, height);
            if (memDc == IntPtr.Zero || hBitmap == IntPtr.Zero)
            {
                throw new InvalidOperationException($"Failed to allocate GDI bitmap ({width}x{height}).");
            }

            oldObj = SelectObject(memDc, hBitmap);
            if (!BitBlt(memDc, 0, 0, width, height, screenDc, x, y, Srccopy | CaptureBlt))
            {
                throw new InvalidOperationException($"BitBlt failed with Win32 error {Marshal.GetLastWin32Error()}.");
            }

            var bgra = new byte[checked(width * height * 4)];
            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BiRgb
                }
            };

            if (GetDIBits(memDc, hBitmap, 0, (uint)height, bgra, ref bmi, DibRgbColors) == 0)
            {
                throw new InvalidOperationException($"GetDIBits failed with Win32 error {Marshal.GetLastWin32Error()}.");
            }

            return EncodeBgra32AsPng(bgra, width, height);
        }
        finally
        {
            if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero) SelectObject(memDc, oldObj);
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    public IReadOnlyList<DesktopWindowInfo> ListVisibleWindows()
    {
        var list = new List<DesktopWindowInfo>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd))
            {
                return true;
            }

            var len = GetWindowTextLength(hwnd);
            if (len <= 0)
            {
                return true;
            }

            var sb = new StringBuilder(len + 1);
            if (GetWindowText(hwnd, sb, sb.Capacity) <= 0)
            {
                return true;
            }

            var title = sb.ToString().Trim();
            if (string.IsNullOrEmpty(title))
            {
                return true;
            }

            if (!GetWindowRect(hwnd, out var rect))
            {
                return true;
            }

            var w = rect.Right - rect.Left;
            var h = rect.Bottom - rect.Top;
            if (w <= 0 || h <= 0)
            {
                return true;
            }

            list.Add(new DesktopWindowInfo(hwnd.ToInt64(), title, rect.Left, rect.Top, w, h, IsIconic(hwnd)));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public DesktopWindowInfo? FocusWindow(string? titleContains, long? handle)
    {
        var windows = ListVisibleWindows();
        DesktopWindowInfo? target = handle.HasValue
            ? windows.FirstOrDefault(w => w.Handle == handle.Value)
            : windows.FirstOrDefault(w => w.Title.Contains(titleContains!, StringComparison.OrdinalIgnoreCase));

        if (target is null)
        {
            return null;
        }

        var hwnd = new IntPtr(target.Handle);
        if (IsIconic(hwnd))
        {
            ShowWindow(hwnd, SwRestore);
        }
        SetForegroundWindow(hwnd);
        return target;
    }

    public void MoveMouse(int x, int y)
    {
        var (ax, ay) = ToAbsoluteVirtualCoords(x, y);
        var inputs = new[]
        {
            CreateMouseInput(ax, ay, 0, MouseEventfMove | MouseEventfAbsolute | MouseEventfVirtualDesk)
        };
        SendInputsChecked(inputs);
    }

    public void MouseClick(int x, int y, string button, int clickCount)
    {
        var (ax, ay) = ToAbsoluteVirtualCoords(x, y);
        var (downFlag, upFlag) = button switch
        {
            "right" => (MouseEventfRightDown, MouseEventfRightUp),
            "middle" => (MouseEventfMiddleDown, MouseEventfMiddleUp),
            _ => (MouseEventfLeftDown, MouseEventfLeftUp)
        };

        var inputs = new List<INPUT>
        {
            CreateMouseInput(ax, ay, 0, MouseEventfMove | MouseEventfAbsolute | MouseEventfVirtualDesk)
        };
        for (var i = 0; i < Math.Clamp(clickCount, 1, 3); i++)
        {
            inputs.Add(CreateMouseInput(ax, ay, 0, downFlag | MouseEventfAbsolute | MouseEventfVirtualDesk));
            inputs.Add(CreateMouseInput(ax, ay, 0, upFlag | MouseEventfAbsolute | MouseEventfVirtualDesk));
        }
        SendInputsChecked(inputs.ToArray());
    }

    public void MouseDrag(int startX, int startY, int endX, int endY, string button)
    {
        var (sx, sy) = ToAbsoluteVirtualCoords(startX, startY);
        var (ex, ey) = ToAbsoluteVirtualCoords(endX, endY);
        var (downFlag, upFlag) = button switch
        {
            "right" => (MouseEventfRightDown, MouseEventfRightUp),
            "middle" => (MouseEventfMiddleDown, MouseEventfMiddleUp),
            _ => (MouseEventfLeftDown, MouseEventfLeftUp)
        };

        var inputs = new[]
        {
            CreateMouseInput(sx, sy, 0, MouseEventfMove | MouseEventfAbsolute | MouseEventfVirtualDesk),
            CreateMouseInput(sx, sy, 0, downFlag | MouseEventfAbsolute | MouseEventfVirtualDesk),
            CreateMouseInput(ex, ey, 0, MouseEventfMove | MouseEventfAbsolute | MouseEventfVirtualDesk),
            CreateMouseInput(ex, ey, 0, upFlag | MouseEventfAbsolute | MouseEventfVirtualDesk)
        };
        SendInputsChecked(inputs);
    }

    public void MouseScroll(int x, int y, int delta)
    {
        var (ax, ay) = ToAbsoluteVirtualCoords(x, y);
        var inputs = new[]
        {
            CreateMouseInput(ax, ay, 0, MouseEventfMove | MouseEventfAbsolute | MouseEventfVirtualDesk),
            CreateMouseInput(ax, ay, delta, MouseEventfWheel)
        };
        SendInputsChecked(inputs);
    }

    public void TypeText(string text)
    {
        var inputs = new List<INPUT>(text.Length * 2);
        foreach (var ch in text)
        {
            inputs.Add(new INPUT
            {
                type = InputKeyboard,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KeyEventfUnicode }
                }
            });
            inputs.Add(new INPUT
            {
                type = InputKeyboard,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KeyEventfUnicode | KeyEventfKeyUp }
                }
            });
        }
        SendInputsChecked(inputs.ToArray());
    }

    public void SendHotkey(IReadOnlyList<string> keys)
    {
        var vks = keys.Select(MapVirtualKey).ToArray();
        var inputs = new List<INPUT>(vks.Length * 2);
        foreach (var vk in vks)
        {
            inputs.Add(new INPUT
            {
                type = InputKeyboard,
                U = new InputUnion { ki = new KEYBDINPUT { wVk = vk } }
            });
        }
        for (var i = vks.Length - 1; i >= 0; i--)
        {
            inputs.Add(new INPUT
            {
                type = InputKeyboard,
                U = new InputUnion { ki = new KEYBDINPUT { wVk = vks[i], dwFlags = KeyEventfKeyUp } }
            });
        }
        SendInputsChecked(inputs.ToArray());
    }

    private (int AbsX, int AbsY) ToAbsoluteVirtualCoords(int x, int y)
    {
        var bounds = GetScreenBounds();
        var nx = (int)Math.Round((x - bounds.VirtualLeft) * 65535.0 / Math.Max(1, bounds.VirtualWidth - 1));
        var ny = (int)Math.Round((y - bounds.VirtualTop) * 65535.0 / Math.Max(1, bounds.VirtualHeight - 1));
        return (Math.Clamp(nx, 0, 65535), Math.Clamp(ny, 0, 65535));
    }

    private static INPUT CreateMouseInput(int dx, int dy, int mouseData, uint flags) => new()
    {
        type = InputMouse,
        U = new InputUnion
        {
            mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = unchecked((uint)mouseData), dwFlags = flags }
        }
    };

    private static void SendInputsChecked(INPUT[] inputs)
    {
        if (inputs.Length == 0) return;
        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent == 0)
        {
            throw new InvalidOperationException($"Win32 SendInput failed with error {Marshal.GetLastWin32Error()} (target window may be elevated/UIPI protected).");
        }
    }

    private static ushort MapVirtualKey(string keyName)
    {
        var k = (keyName ?? string.Empty).Trim().ToLowerInvariant();
        return k switch
        {
            "ctrl" or "control" => 0x11,
            "alt" or "menu" => 0x12,
            "shift" => 0x10,
            "win" or "lwin" or "meta" or "cmd" => 0x5B,
            "enter" or "return" => 0x0D,
            "tab" => 0x09,
            "esc" or "escape" => 0x1B,
            "space" => 0x20,
            "backspace" or "back" => 0x08,
            "delete" or "del" => 0x2E,
            "insert" or "ins" => 0x2D,
            "home" => 0x24,
            "end" => 0x23,
            "pgup" or "pageup" => 0x21,
            "pgdn" or "pagedown" => 0x22,
            "left" => 0x25,
            "up" => 0x26,
            "right" => 0x27,
            "down" => 0x28,
            "f1" => 0x70, "f2" => 0x71, "f3" => 0x72, "f4" => 0x73,
            "f5" => 0x74, "f6" => 0x75, "f7" => 0x76, "f8" => 0x77,
            "f9" => 0x78, "f10" => 0x79, "f11" => 0x7A, "f12" => 0x7B,
            _ when k.Length == 1 && k[0] >= 'a' && k[0] <= 'z' => (ushort)char.ToUpperInvariant(k[0]),
            _ when k.Length == 1 && k[0] >= '0' && k[0] <= '9' => (ushort)k[0],
            _ => throw new ToolExecutionException(ToolErrorCode.SCHEMA_VALIDATION, false, $"Unsupported key name '{keyName}'.")
        };
    }

    private static byte[] EncodeBgra32AsPng(byte[] bgra, int width, int height)
    {
        var stride = checked(width * 4);
        var raw = new byte[checked(height * (1 + width * 4))];
        for (var row = 0; row < height; row++)
        {
            var dst = row * (1 + width * 4);
            raw[dst] = 0; // filter None
            var src = row * stride;
            for (var col = 0; col < width; col++)
            {
                var s = src + col * 4;
                var d = dst + 1 + col * 4;
                raw[d] = bgra[s + 2];     // R
                raw[d + 1] = bgra[s + 1]; // G
                raw[d + 2] = bgra[s];     // B
                raw[d + 3] = 255;         // A
            }
        }

        using var idatMs = new MemoryStream();
        using (var zlib = new ZLibStream(idatMs, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(raw, 0, raw.Length);
        }

        using var ms = new MemoryStream();
        ms.Write([137, 80, 78, 71, 13, 10, 26, 10]);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[0..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WritePngChunk(ms, "IHDR"u8, ihdr);
        WritePngChunk(ms, "IDAT"u8, idatMs.ToArray());
        WritePngChunk(ms, "IEND"u8, ReadOnlySpan<byte>.Empty);
        return ms.ToArray();
    }

    private static void WritePngChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBytes, data.Length);
        stream.Write(lenBytes);
        stream.Write(type);
        stream.Write(data);

        var crc = Crc32(type, data);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        stream.Write(crcBytes);
    }

    private static uint Crc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        crc = UpdateCrc(crc, type);
        crc = UpdateCrc(crc, data);
        return ~crc;
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> span)
    {
        foreach (var b in span)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }
        return crc;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int GetWindowTextLength(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern bool BitBlt(IntPtr hdc, int x, int y, int cx, int cy, IntPtr hdcSrc, int x1, int y1, int rop);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint cLines, byte[] lpvBits, ref BITMAPINFO lpbmi, uint usage);

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFOHEADER { public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount; public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; }
    [StructLayout(LayoutKind.Sequential)] private struct INPUT { public uint type; public InputUnion U; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)] private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
}
