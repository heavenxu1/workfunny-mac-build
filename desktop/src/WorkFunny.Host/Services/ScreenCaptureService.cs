using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace WorkFunny.Host.Services;

/// <summary>
/// Provides mixed-DPI multi-monitor enumeration, WDA_EXCLUDEFROMCAPTURE window affinity,
/// GDI/DWM screen &amp; region capture with pure-managed PNG encoding, current-user-only NTFS ACLs,
/// and dual-timing (startup + exit) TTL cleanup for captured screenshots.
/// </summary>
public sealed class ScreenCaptureService
{
    /// <summary>
    /// Win32 SetWindowDisplayAffinity flag (Windows 10 2004+): excludes the window from screen captures
    /// (both GDI BitBlt and Windows.Graphics.Capture), rendering it invisible to capture APIs.
    /// </summary>
    public const uint WdaExcludeFromCapture = 0x00000011;

    /// <summary>
    /// Win32 SetWindowDisplayAffinity flag: restores default capture visibility.
    /// </summary>
    public const uint WdaNone = 0x00000000;

    /// <summary>
    /// Default retention window for temporary capture files when dual-timing cleanup runs at startup/exit.
    /// </summary>
    public static readonly TimeSpan DefaultRetentionTtl = TimeSpan.FromHours(24);

    /// <summary>
    /// Color-space metadata note for captured PNGs.
    /// Note on HDR compatibility: GDI BitBlt reads the DWM-composed desktop surface, where Windows
    /// automatically tone-maps HDR monitors to SDR white-level sRGB without crashing on mixed SDR/HDR
    /// setups. Preserving raw 16-bit scRGB/HDR luminance would require a Windows.Graphics.Capture +
    /// DXGI_FORMAT_R16G16B16A16_FLOAT tone-mapping pipeline as a future enhancement.
    /// </summary>
    public const string DefaultColorSpaceNote = "sRGB (DWM SDR tone-mapped BitBlt)";

    private const int Srccopy = 0x00CC0020;
    private const int CaptureBlt = 0x40000000;
    private const uint DibRgbColors = 0;
    private const uint BiRgb = 0;
    private const int MdtEffectiveDpi = 0;
    private const uint MonitorInfoPrimary = 0x00000001;
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    private readonly string _captureDirectory;

    public ScreenCaptureService(string? captureDirectory = null)
    {
        _captureDirectory = string.IsNullOrWhiteSpace(captureDirectory)
            ? GetDefaultCaptureDirectory()
            : Path.GetFullPath(captureDirectory);
    }

    public string CaptureDirectory => _captureDirectory;

    public static string GetDefaultCaptureDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "WorkFunny", "captures");
    }

    /// <summary>
    /// Creates the capture directory if missing and enforces a strict current-user-only NTFS ACL
    /// (inheritance disabled; all non-owner ACEs removed).
    /// </summary>
    [SupportedOSPlatform("windows")]
    public string EnsureSecureCaptureDirectory(string? directoryPath = null)
    {
        var targetDir = string.IsNullOrWhiteSpace(directoryPath)
            ? _captureDirectory
            : Path.GetFullPath(directoryPath);

        Directory.CreateDirectory(targetDir);

        var currentUser = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("Unable to resolve current Windows user SID for capture directory ACL.");

        var dirInfo = new DirectoryInfo(targetDir);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(currentUser);
        security.AddAccessRule(new FileSystemAccessRule(
            currentUser,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));

        dirInfo.SetAccessControl(security);
        return targetDir;
    }

    /// <summary>
    /// Dual-timing TTL cleanup (designed to be invoked on both host startup and host exit).
    /// Deletes capture files whose age is greater than or equal to <paramref name="ttl"/>,
    /// preserving non-expired files and ignoring missing directories or locked files without throwing.
    /// </summary>
    public ScreenCaptureCleanupResult CleanupExpiredCaptures(
        TimeSpan ttl,
        string? directoryPath = null,
        DateTimeOffset? utcNow = null)
    {
        if (ttl < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), ttl, "TTL must be non-negative.");
        }

        var targetDir = string.IsNullOrWhiteSpace(directoryPath)
            ? _captureDirectory
            : Path.GetFullPath(directoryPath);

        if (!Directory.Exists(targetDir))
        {
            return new ScreenCaptureCleanupResult(0, 0, 0);
        }

        var now = (utcNow ?? DateTimeOffset.UtcNow).UtcDateTime;
        var deleted = 0;
        var preserved = 0;
        var failed = 0;

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(targetDir, "*", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ScreenCaptureCleanupResult(0, 0, 1);
        }

        foreach (var file in files)
        {
            try
            {
                var lastWriteUtc = File.GetLastWriteTimeUtc(file);
                var age = now - lastWriteUtc;
                if (age >= ttl)
                {
                    File.Delete(file);
                    deleted++;
                }
                else
                {
                    preserved++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed++;
            }
        }

        return new ScreenCaptureCleanupResult(deleted, preserved, failed);
    }

    /// <summary>
    /// Applies <c>WDA_EXCLUDEFROMCAPTURE</c> to an overlay window HWND so it never appears in captures.
    /// Returns false without throwing if <paramref name="hwnd"/> is zero or the OS rejects the call.
    /// </summary>
    public static bool TrySetWindowExcludeFromCapture(IntPtr hwnd, out int win32Error)
    {
        if (hwnd == IntPtr.Zero)
        {
            win32Error = 6; // ERROR_INVALID_HANDLE
            return false;
        }

        var ok = SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture);
        win32Error = ok ? 0 : Marshal.GetLastWin32Error();
        return ok;
    }

    /// <summary>
    /// Converts a physical-pixel monitor rectangle into WPF device-independent pixels (96 DPI baseline).
    /// </summary>
    public static DipRect PhysicalToWindowDips(PhysicalPixelRect physicalBounds, uint dpiX, uint dpiY)
    {
        var scaleX = (dpiX == 0 ? 96u : dpiX) / 96.0;
        var scaleY = (dpiY == 0 ? 96u : dpiY) / 96.0;

        return new DipRect(
            physicalBounds.X / scaleX,
            physicalBounds.Y / scaleY,
            physicalBounds.Width / scaleX,
            physicalBounds.Height / scaleY);
    }

    /// <summary>
    /// Converts a window-local DIP selection rectangle on a specific monitor into virtual-screen
    /// physical pixel coordinates, clamped to that monitor's physical bounds.
    /// </summary>
    public static PhysicalPixelRect LocalDipsToPhysicalRect(
        DipRect localDipRect,
        PhysicalPixelRect monitorPhysicalBounds,
        uint dpiX,
        uint dpiY)
    {
        if (localDipRect.IsEmpty || monitorPhysicalBounds.IsEmpty)
        {
            return new PhysicalPixelRect(monitorPhysicalBounds.X, monitorPhysicalBounds.Y, 0, 0);
        }

        var scaleX = (dpiX == 0 ? 96u : dpiX) / 96.0;
        var scaleY = (dpiY == 0 ? 96u : dpiY) / 96.0;

        var left = monitorPhysicalBounds.X + (int)Math.Round(localDipRect.Left * scaleX, MidpointRounding.AwayFromZero);
        var top = monitorPhysicalBounds.Y + (int)Math.Round(localDipRect.Top * scaleY, MidpointRounding.AwayFromZero);
        var right = monitorPhysicalBounds.X + (int)Math.Round(localDipRect.Right * scaleX, MidpointRounding.AwayFromZero);
        var bottom = monitorPhysicalBounds.Y + (int)Math.Round(localDipRect.Bottom * scaleY, MidpointRounding.AwayFromZero);

        var raw = new PhysicalPixelRect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
        return raw.Intersect(monitorPhysicalBounds);
    }

    /// <summary>
    /// Converts a virtual-screen physical rectangle into window-local DIP coordinates for a monitor.
    /// </summary>
    public static DipRect PhysicalToLocalDips(
        PhysicalPixelRect physicalRect,
        PhysicalPixelRect monitorPhysicalBounds,
        uint dpiX,
        uint dpiY)
    {
        var scaleX = (dpiX == 0 ? 96u : dpiX) / 96.0;
        var scaleY = (dpiY == 0 ? 96u : dpiY) / 96.0;

        return new DipRect(
            (physicalRect.X - monitorPhysicalBounds.X) / scaleX,
            (physicalRect.Y - monitorPhysicalBounds.Y) / scaleY,
            physicalRect.Width / scaleX,
            physicalRect.Height / scaleY);
    }

    /// <summary>
    /// Enumerates all active physical monitors with their pixel bounds and effective per-monitor DPI.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static IReadOnlyList<MonitorDisplayInfo> EnumerateMonitors()
    {
        var monitors = new List<MonitorDisplayInfo>();

        bool Callback(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData)
        {
            var info = new MONITORINFOEXW
            {
                cbSize = (uint)Marshal.SizeOf<MONITORINFOEXW>()
            };

            if (!GetMonitorInfoW(hMonitor, ref info))
            {
                return true;
            }

            uint dpiX = 96;
            uint dpiY = 96;
            try
            {
                if (GetDpiForMonitor(hMonitor, MdtEffectiveDpi, out var dx, out var dy) == 0 && dx > 0 && dy > 0)
                {
                    dpiX = dx;
                    dpiY = dy;
                }
            }
            catch (DllNotFoundException)
            {
                // Fallback to 96 DPI on pre-8.1 environments if shcore.dll is unavailable.
            }
            catch (EntryPointNotFoundException)
            {
                // Fallback to 96 DPI.
            }

            var bounds = new PhysicalPixelRect(
                info.rcMonitor.Left,
                info.rcMonitor.Top,
                info.rcMonitor.Right - info.rcMonitor.Left,
                info.rcMonitor.Bottom - info.rcMonitor.Top);

            var workArea = new PhysicalPixelRect(
                info.rcWork.Left,
                info.rcWork.Top,
                info.rcWork.Right - info.rcWork.Left,
                info.rcWork.Bottom - info.rcWork.Top);

            monitors.Add(new MonitorDisplayInfo(
                hMonitor,
                info.szDevice ?? string.Empty,
                bounds,
                workArea,
                dpiX,
                dpiY,
                (info.dwFlags & MonitorInfoPrimary) != 0));

            return true;
        }

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, Callback, IntPtr.Zero);
        return monitors;
    }

    /// <summary>
    /// Returns the combined virtual-screen bounding rectangle in physical pixels.
    /// </summary>
    public static PhysicalPixelRect GetVirtualScreenBounds()
    {
        return new PhysicalPixelRect(
            GetSystemMetrics(SmXVirtualScreen),
            GetSystemMetrics(SmYVirtualScreen),
            GetSystemMetrics(SmCxVirtualScreen),
            GetSystemMetrics(SmCyVirtualScreen));
    }

    /// <summary>
    /// Captures the specified physical-pixel region via GDI BitBlt and writes an ACL-protected PNG file.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public Task<ScreenCaptureResult> CaptureRegionAsync(
        PhysicalPixelRect region,
        string? monitorDeviceName = null,
        uint monitorDpi = 96,
        CancellationToken ct = default)
    {
        if (region.IsEmpty)
        {
            throw new ArgumentException("Capture region must have positive width and height.", nameof(region));
        }

        ct.ThrowIfCancellationRequested();

        var bgra = CapturePhysicalRegionToBgra(region);
        ct.ThrowIfCancellationRequested();

        var pngBytes = EncodeBgraToPng(bgra, region.Width, region.Height);
        ct.ThrowIfCancellationRequested();

        var dir = EnsureSecureCaptureDirectory();
        var fileName = $"capture-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.png";
        var filePath = Path.Combine(dir, fileName);

        File.WriteAllBytes(filePath, pngBytes);

        return Task.FromResult(new ScreenCaptureResult(
            filePath,
            region.Width,
            region.Height,
            region,
            monitorDeviceName,
            monitorDpi == 0 ? 96u : monitorDpi,
            DefaultColorSpaceNote,
            DateTimeOffset.UtcNow));
    }

    /// <summary>
    /// Captures a single monitor (by device name, or primary if null) or the full virtual screen ("virtual").
    /// </summary>
    [SupportedOSPlatform("windows")]
    public Task<ScreenCaptureResult> CaptureScreenAsync(
        string? monitorDeviceName = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (string.Equals(monitorDeviceName, "virtual", StringComparison.OrdinalIgnoreCase))
        {
            var virtualBounds = GetVirtualScreenBounds();
            return CaptureRegionAsync(virtualBounds, "virtual", 96u, ct);
        }

        var monitors = EnumerateMonitors();
        MonitorDisplayInfo? target = null;

        if (!string.IsNullOrWhiteSpace(monitorDeviceName))
        {
            target = monitors.FirstOrDefault(m =>
                string.Equals(m.DeviceName, monitorDeviceName, StringComparison.OrdinalIgnoreCase));
        }

        target ??= monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();

        if (target is null)
        {
            var fallbackBounds = GetVirtualScreenBounds();
            return CaptureRegionAsync(fallbackBounds, monitorDeviceName, 96u, ct);
        }

        return CaptureRegionAsync(target.PhysicalBounds, target.DeviceName, target.DpiX, ct);
    }

    /// <summary>
    /// Captures a physical desktop region into a tightly packed 32-bit BGRA buffer (top-down).
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static byte[] CapturePhysicalRegionToBgra(PhysicalPixelRect region)
    {
        if (region.IsEmpty)
        {
            throw new ArgumentException("Capture region must have positive width and height.", nameof(region));
        }

        var screenDc = IntPtr.Zero;
        var memDc = IntPtr.Zero;
        var hBitmap = IntPtr.Zero;
        var oldObj = IntPtr.Zero;

        try
        {
            screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero)
            {
                throw new InvalidOperationException($"GetDC failed with Win32 error {Marshal.GetLastWin32Error()}.");
            }

            memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero)
            {
                throw new InvalidOperationException($"CreateCompatibleDC failed with Win32 error {Marshal.GetLastWin32Error()}.");
            }

            hBitmap = CreateCompatibleBitmap(screenDc, region.Width, region.Height);
            if (hBitmap == IntPtr.Zero)
            {
                throw new InvalidOperationException($"CreateCompatibleBitmap failed with Win32 error {Marshal.GetLastWin32Error()}.");
            }

            oldObj = SelectObject(memDc, hBitmap);
            if (!BitBlt(memDc, 0, 0, region.Width, region.Height, screenDc, region.X, region.Y, Srccopy | CaptureBlt))
            {
                throw new InvalidOperationException($"BitBlt failed with Win32 error {Marshal.GetLastWin32Error()}.");
            }

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = region.Width,
                    biHeight = -region.Height, // Top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BiRgb
                }
            };

            var buffer = new byte[checked(region.Width * region.Height * 4)];
            var scanlines = GetDIBits(memDc, hBitmap, 0, (uint)region.Height, buffer, ref bmi, DibRgbColors);
            if (scanlines == 0)
            {
                throw new InvalidOperationException($"GetDIBits failed with Win32 error {Marshal.GetLastWin32Error()}.");
            }

            return buffer;
        }
        finally
        {
            if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero)
            {
                SelectObject(memDc, oldObj);
            }

            if (hBitmap != IntPtr.Zero)
            {
                DeleteObject(hBitmap);
            }

            if (memDc != IntPtr.Zero)
            {
                DeleteDC(memDc);
            }

            if (screenDc != IntPtr.Zero)
            {
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }
    }

    /// <summary>
    /// Crops a sub-rectangle from a 32-bit BGRA buffer.
    /// </summary>
    public static byte[] CropBgraBuffer(
        byte[] sourceBgra,
        int sourceWidth,
        int sourceHeight,
        PhysicalPixelRect cropRect)
    {
        ArgumentNullException.ThrowIfNull(sourceBgra);
        if (sourceWidth <= 0 || sourceHeight <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceWidth), "Source dimensions must be positive.");
        }

        if (sourceBgra.Length < checked(sourceWidth * sourceHeight * 4))
        {
            throw new ArgumentException("Source buffer is smaller than expected for the given dimensions.", nameof(sourceBgra));
        }

        var clamped = cropRect.Intersect(new PhysicalPixelRect(0, 0, sourceWidth, sourceHeight));
        if (clamped.IsEmpty)
        {
            throw new ArgumentException("Crop rectangle does not intersect the source image bounds.", nameof(cropRect));
        }

        var output = new byte[checked(clamped.Width * clamped.Height * 4)];
        var srcStride = sourceWidth * 4;
        var dstStride = clamped.Width * 4;

        for (var y = 0; y < clamped.Height; y++)
        {
            var srcOffset = (clamped.Y + y) * srcStride + clamped.X * 4;
            var dstOffset = y * dstStride;
            Buffer.BlockCopy(sourceBgra, srcOffset, output, dstOffset, dstStride);
        }

        return output;
    }

    /// <summary>
    /// Encodes a top-down 32-bit BGRA pixel buffer into a standard 8-bit RGBA PNG byte array.
    /// Pure managed implementation using ZLibStream so it has zero WPF/GDI+ assembly dependencies.
    /// </summary>
    public static byte[] EncodeBgraToPng(byte[] bgraPixels, int width, int height, bool forceOpaqueAlpha = true)
    {
        ArgumentNullException.ThrowIfNull(bgraPixels);
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "PNG dimensions must be positive.");
        }

        var expectedBytes = checked(width * height * 4);
        if (bgraPixels.Length < expectedBytes)
        {
            throw new ArgumentException("Pixel buffer is smaller than width * height * 4.", nameof(bgraPixels));
        }

        var scanlineLength = checked(1 + width * 4);
        var rawScanlines = new byte[checked(scanlineLength * height)];

        for (var y = 0; y < height; y++)
        {
            var rowDst = y * scanlineLength;
            rawScanlines[rowDst] = 0; // Filter type 0 (None)
            var rowSrc = y * width * 4;

            for (var x = 0; x < width; x++)
            {
                var s = rowSrc + x * 4;
                var d = rowDst + 1 + x * 4;
                rawScanlines[d] = bgraPixels[s + 2];     // R
                rawScanlines[d + 1] = bgraPixels[s + 1]; // G
                rawScanlines[d + 2] = bgraPixels[s];     // B
                rawScanlines[d + 3] = forceOpaqueAlpha ? (byte)255 : bgraPixels[s + 3]; // A
            }
        }

        byte[] compressedIdat;
        using (var ms = new MemoryStream())
        {
            using (var zlib = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                zlib.Write(rawScanlines, 0, rawScanlines.Length);
            }

            compressedIdat = ms.ToArray();
        }

        using var png = new MemoryStream();
        // PNG signature
        png.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });

        // IHDR
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], height);
        ihdr[8] = 8;  // Bit depth
        ihdr[9] = 6;  // Color type 6 = RGBA
        ihdr[10] = 0; // Compression
        ihdr[11] = 0; // Filter
        ihdr[12] = 0; // Interlace
        WritePngChunk(png, "IHDR"u8, ihdr);

        // IDAT
        WritePngChunk(png, "IDAT"u8, compressedIdat);

        // IEND
        WritePngChunk(png, "IEND"u8, ReadOnlySpan<byte>.Empty);

        return png.ToArray();
    }

    private static void WritePngChunk(Stream output, ReadOnlySpan<byte> chunkType, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBytes, data.Length);
        output.Write(lenBytes);
        output.Write(chunkType);
        output.Write(data);

        var crc = ComputeCrc32(chunkType, data);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        output.Write(crcBytes);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> chunkType, ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in chunkType)
        {
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        foreach (var b in data)
        {
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return crc ^ 0xFFFFFFFFu;
    }

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            }

            table[i] = c;
        }

        return table;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEXW lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int cx, int cy);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(
        IntPtr hdc,
        int x,
        int y,
        int cx,
        int cy,
        IntPtr hdcSrc,
        int x1,
        int y1,
        int rop);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int GetDIBits(
        IntPtr hdc,
        IntPtr hbm,
        uint start,
        uint cLines,
        [Out] byte[] lpvBits,
        ref BITMAPINFO lpbmi,
        uint usage);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEXW
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }
}
