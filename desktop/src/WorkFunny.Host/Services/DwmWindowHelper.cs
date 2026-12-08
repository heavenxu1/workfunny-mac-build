using System.Runtime.InteropServices;

namespace WorkFunny.Host.Services;

/// <summary>
/// Windows 11 DWM corner rounding preference values for <c>DWMWA_WINDOW_CORNER_PREFERENCE</c>.
/// </summary>
public enum DwmWindowCornerPreference
{
    Default = 0,
    DoNotRound = 1,
    Round = 2,
    RoundSmall = 3
}

/// <summary>
/// Configures Windows DWM immersive dark mode and Windows 11 rounded window corners.
/// </summary>
public static class DwmWindowHelper
{
    /// <summary>
    /// Undocumented attribute ID used on Windows 10 builds 17763..19040 (before 20H1).
    /// </summary>
    public const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;

    /// <summary>
    /// Documented attribute ID used on Windows 10 20H1+ (build 19041+) and Windows 11.
    /// </summary>
    public const int DwmwaUseImmersiveDarkMode = 20;

    /// <summary>
    /// Windows 11 attribute ID controlling window corner rounding (<see cref="DwmWindowCornerPreference"/>).
    /// </summary>
    public const int DwmwaWindowCornerPreference = 33;

    private const int Win10DarkModeMinBuild = 17763;
    private const int Win1020H1Build = 19041;
    private const int Win11MinBuild = 22000;

    /// <summary>
    /// Selects the appropriate <c>DWMWA_USE_IMMERSIVE_DARK_MODE</c> attribute ID for the given OS version,
    /// returning <c>19</c> for pre-20H1 (17763..19040), <c>20</c> for 20H1+ / Win11 (19041+), or <c>null</c> if unsupported.
    /// </summary>
    public static int? ResolveImmersiveDarkModeAttribute(Version? osVersion = null)
    {
        var version = osVersion ?? Environment.OSVersion.Version;
        if (version.Major < 10)
        {
            return null;
        }

        if (version.Major == 10)
        {
            if (version.Build < Win10DarkModeMinBuild)
            {
                return null;
            }

            return version.Build < Win1020H1Build
                ? DwmwaUseImmersiveDarkModeBefore20H1
                : DwmwaUseImmersiveDarkMode;
        }

        return DwmwaUseImmersiveDarkMode;
    }

    /// <summary>
    /// Returns <c>true</c> on Windows 11+ (build 22000+) where <c>DWMWA_WINDOW_CORNER_PREFERENCE</c> is supported.
    /// </summary>
    public static bool IsWindowCornerPreferenceSupported(Version? osVersion = null)
    {
        var version = osVersion ?? Environment.OSVersion.Version;
        return version.Major > 10 || (version.Major == 10 && version.Build >= Win11MinBuild);
    }

    /// <summary>
    /// Applies DWM immersive dark mode to <paramref name="hwnd"/> when supported by the OS build.
    /// </summary>
    public static bool ApplyImmersiveDarkMode(IntPtr hwnd, bool enabled, Version? osVersion = null)
    {
        if (hwnd == IntPtr.Zero || !OperatingSystem.IsWindows())
        {
            return false;
        }

        var attribute = ResolveImmersiveDarkModeAttribute(osVersion);
        if (attribute is null)
        {
            return false;
        }

        var darkFlag = enabled ? 1 : 0;
        var hr = DwmSetWindowAttribute(hwnd, attribute.Value, ref darkFlag, sizeof(int));
        if (hr != 0 && attribute.Value == DwmwaUseImmersiveDarkMode)
        {
            hr = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref darkFlag, sizeof(int));
        }

        return hr == 0;
    }

    /// <summary>
    /// Applies Windows 11 rounded corner preference to <paramref name="hwnd"/> when supported.
    /// </summary>
    public static bool ApplyWindowCornerPreference(
        IntPtr hwnd,
        DwmWindowCornerPreference preference = DwmWindowCornerPreference.Round,
        Version? osVersion = null)
    {
        if (hwnd == IntPtr.Zero || !OperatingSystem.IsWindows() || !IsWindowCornerPreferenceSupported(osVersion))
        {
            return false;
        }

        var prefValue = (int)preference;
        return DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref prefValue, sizeof(int)) == 0;
    }

    /// <summary>
    /// Applies both DWM dark mode and Windows 11 corner preference to <paramref name="hwnd"/>.
    /// </summary>
    public static void ApplyWindowChrome(
        IntPtr hwnd,
        bool isDarkMode,
        DwmWindowCornerPreference cornerPreference = DwmWindowCornerPreference.Round,
        Version? osVersion = null)
    {
        ApplyImmersiveDarkMode(hwnd, isDarkMode, osVersion);
        ApplyWindowCornerPreference(hwnd, cornerPreference, osVersion);
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int dwAttribute,
        ref int pvAttribute,
        int cbAttribute);
}
