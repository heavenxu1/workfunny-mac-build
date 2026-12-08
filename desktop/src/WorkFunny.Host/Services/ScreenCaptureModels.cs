namespace WorkFunny.Host.Services;

/// <summary>
/// Represents an axis-aligned rectangle in physical screen pixels (virtual-screen coordinates).
/// </summary>
public readonly record struct PhysicalPixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    /// <summary>
    /// Clamps this rectangle to the specified bounding rectangle, returning an empty rectangle if disjoint.
    /// </summary>
    public PhysicalPixelRect Intersect(PhysicalPixelRect bounds)
    {
        var left = Math.Max(X, bounds.X);
        var top = Math.Max(Y, bounds.Y);
        var right = Math.Min(Right, bounds.Right);
        var bottom = Math.Min(Bottom, bounds.Bottom);

        if (right <= left || bottom <= top)
        {
            return new PhysicalPixelRect(left, top, 0, 0);
        }

        return new PhysicalPixelRect(left, top, right - left, bottom - top);
    }
}

/// <summary>
/// Represents an axis-aligned rectangle in WPF device-independent pixels (DIPs, 96 DPI baseline).
/// </summary>
public readonly record struct DipRect(double Left, double Top, double Width, double Height)
{
    public double Right => Left + Width;
    public double Bottom => Top + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;
}

/// <summary>
/// Describes a physical display monitor with its raw pixel bounds and per-monitor DPI.
/// </summary>
public sealed record MonitorDisplayInfo(
    IntPtr Handle,
    string DeviceName,
    PhysicalPixelRect PhysicalBounds,
    PhysicalPixelRect PhysicalWorkArea,
    uint DpiX,
    uint DpiY,
    bool IsPrimary)
{
    public double ScaleX => (DpiX == 0 ? 96u : DpiX) / 96.0;
    public double ScaleY => (DpiY == 0 ? 96u : DpiY) / 96.0;
}

/// <summary>
/// Result of a screen or region capture saved to the ACL-protected capture directory.
/// </summary>
public sealed record ScreenCaptureResult(
    string FilePath,
    int Width,
    int Height,
    PhysicalPixelRect CaptureBounds,
    string? MonitorDeviceName,
    uint MonitorDpi,
    string ColorSpaceNote,
    DateTimeOffset CapturedAtUtc);

/// <summary>
/// Summary of a TTL-based capture directory cleanup pass.
/// </summary>
public sealed record ScreenCaptureCleanupResult(
    int DeletedCount,
    int PreservedCount,
    int FailedCount);
