using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Media;

namespace WorkFunny.Host.Services;

/// <summary>
/// Resolved native WPF shell color tokens derived from <c>theme-tokens.json</c>.
/// </summary>
public sealed record ThemeShellPalette(
    string ThemeId,
    bool IsDark,
    string WindowBackground,
    string TitleBarBackground,
    string SurfaceBackground,
    string TextPrimary,
    string TextSecondary,
    string Accent,
    string BorderSubtle);

/// <summary>
/// Loads <c>theme-tokens.json</c> exported by <c>desktop/ui</c> so the WPF native shell
/// stays visually synchronized with the web UI without hardcoding theme palettes in C#.
/// </summary>
public sealed class ThemeTokenService
{
    private const string DefaultThemeId = "warm-jade";

    // Neutral-only emergency fallback used solely when theme-tokens.json cannot be located or parsed.
    private static readonly ThemeShellPalette NeutralFallbackPalette = new(
        ThemeId: "neutral-fallback",
        IsDark: false,
        WindowBackground: "#fafafa",
        TitleBarBackground: "#f5f5f5",
        SurfaceBackground: "#ffffff",
        TextPrimary: "#18181b",
        TextSecondary: "#52525b",
        Accent: "#52525b",
        BorderSubtle: "#e4e4e7");

    private readonly Dictionary<string, ThemeShellPalette> _palettes = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyCollection<string> AvailableThemes => _palettes.Keys;

    /// <summary>
    /// Attempts to locate and load <c>theme-tokens.json</c> from the active UI root, app output directory,
    /// or repository <c>desktop/ui/src/styles/theme-tokens.json</c>.
    /// </summary>
    public bool LoadDefault(string? uiRootDir = null)
    {
        var candidates = EnumerateCandidatePaths(uiRootDir);
        foreach (var path in candidates)
        {
            if (File.Exists(path) && LoadFromFile(path))
            {
                return true;
            }
        }

        return false;
    }

    public bool LoadFromFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return false;
        }

        try
        {
            var json = File.ReadAllText(filePath);
            return LoadFromJson(json);
        }
        catch
        {
            return false;
        }
    }

    public bool LoadFromJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("themes", out var themesEl) ||
                themesEl.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var parsed = new Dictionary<string, ThemeShellPalette>(StringComparer.OrdinalIgnoreCase);
            foreach (var themeProp in themesEl.EnumerateObject())
            {
                if (themeProp.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var colorScheme = themeProp.Value.TryGetProperty("colorScheme", out var schemeEl) &&
                                  schemeEl.ValueKind == JsonValueKind.String
                    ? schemeEl.GetString()
                    : "light";
                var isDark = string.Equals(colorScheme, "dark", StringComparison.OrdinalIgnoreCase);

                if (!themeProp.Value.TryGetProperty("tokens", out var tokensEl) ||
                    tokensEl.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var palette = new ThemeShellPalette(
                    ThemeId: themeProp.Name,
                    IsDark: isDark,
                    WindowBackground: ReadToken(tokensEl, "--bg-canvas", NeutralFallbackPalette.WindowBackground),
                    TitleBarBackground: ReadToken(tokensEl, "--bg-sidebar", NeutralFallbackPalette.TitleBarBackground),
                    SurfaceBackground: ReadToken(tokensEl, "--bg-surface", NeutralFallbackPalette.SurfaceBackground),
                    TextPrimary: ReadToken(tokensEl, "--text-primary", NeutralFallbackPalette.TextPrimary),
                    TextSecondary: ReadToken(tokensEl, "--text-secondary", NeutralFallbackPalette.TextSecondary),
                    Accent: ReadToken(tokensEl, "--accent", NeutralFallbackPalette.Accent),
                    BorderSubtle: ReadToken(tokensEl, "--border-subtle", NeutralFallbackPalette.BorderSubtle));

                parsed[themeProp.Name] = palette;
            }

            if (parsed.Count == 0)
            {
                return false;
            }

            _palettes.Clear();
            foreach (var kv in parsed)
            {
                _palettes[kv.Key] = kv.Value;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public ThemeShellPalette GetTheme(string? themeId)
    {
        if (!string.IsNullOrWhiteSpace(themeId) && _palettes.TryGetValue(themeId.Trim(), out var exact))
        {
            return exact;
        }

        if (_palettes.TryGetValue(DefaultThemeId, out var defaultPalette))
        {
            return defaultPalette;
        }

        return _palettes.Values.FirstOrDefault() ?? NeutralFallbackPalette;
    }

    public static SolidColorBrush ToFrozenBrush(string? cssColor, Color? fallback = null)
    {
        var color = TryParseCssColor(cssColor, out var a, out var r, out var g, out var b)
            ? Color.FromArgb(a, r, g, b)
            : fallback ?? Colors.Transparent;
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// Parses CSS hex (<c>#RGB</c>, <c>#RRGGBB</c>, <c>#AARRGGBB</c>) and <c>rgb()/rgba()</c> strings.
    /// </summary>
    public static bool TryParseCssColor(string? cssColor, out byte a, out byte r, out byte g, out byte b)
    {
        a = 255;
        r = 0;
        g = 0;
        b = 0;

        if (string.IsNullOrWhiteSpace(cssColor))
        {
            return false;
        }

        var trimmed = cssColor.Trim();
        if (trimmed.StartsWith('#'))
        {
            var hex = trimmed.AsSpan(1);
            if (hex.Length == 3 &&
                byte.TryParse(hex[..1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r3) &&
                byte.TryParse(hex.Slice(1, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g3) &&
                byte.TryParse(hex.Slice(2, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b3))
            {
                r = (byte)(r3 * 17);
                g = (byte)(g3 * 17);
                b = (byte)(b3 * 17);
                return true;
            }

            if (hex.Length == 6 &&
                byte.TryParse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r) &&
                byte.TryParse(hex.Slice(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g) &&
                byte.TryParse(hex.Slice(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b))
            {
                return true;
            }

            if (hex.Length == 8 &&
                byte.TryParse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out a) &&
                byte.TryParse(hex.Slice(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r) &&
                byte.TryParse(hex.Slice(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g) &&
                byte.TryParse(hex.Slice(6, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b))
            {
                return true;
            }

            return false;
        }

        var isRgba = trimmed.StartsWith("rgba(", StringComparison.OrdinalIgnoreCase);
        var isRgb = !isRgba && trimmed.StartsWith("rgb(", StringComparison.OrdinalIgnoreCase);
        if ((isRgba || isRgb) && trimmed.EndsWith(')'))
        {
            var openIdx = trimmed.IndexOf('(');
            var inner = trimmed[(openIdx + 1)..^1];
            var parts = inner.Split(',', StringSplitOptions.TrimEntries);
            if ((isRgb && parts.Length != 3) || (isRgba && parts.Length != 4))
            {
                return false;
            }

            if (!byte.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out r) ||
                !byte.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out g) ||
                !byte.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out b))
            {
                return false;
            }

            if (isRgba)
            {
                if (!double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var alpha))
                {
                    return false;
                }

                alpha = Math.Clamp(alpha, 0.0, 1.0);
                a = (byte)Math.Round(alpha * 255.0);
            }

            return true;
        }

        return false;
    }

    private static string ReadToken(JsonElement tokensEl, string tokenName, string fallback)
    {
        if (tokensEl.TryGetProperty(tokenName, out var valEl) &&
            valEl.ValueKind == JsonValueKind.String)
        {
            var value = valEl.GetString();
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return fallback;
    }

    private static IEnumerable<string> EnumerateCandidatePaths(string? uiRootDir)
    {
        if (!string.IsNullOrWhiteSpace(uiRootDir))
        {
            yield return Path.Combine(uiRootDir, "theme-tokens.json");
            var uiAssets = Path.Combine(uiRootDir, "assets");
            if (Directory.Exists(uiAssets))
            {
                foreach (var match in Directory.GetFiles(uiAssets, "theme-tokens*.json"))
                {
                    yield return match;
                }
            }
        }

        var baseDir = AppContext.BaseDirectory;
        yield return Path.Combine(baseDir, "theme-tokens.json");
        yield return Path.Combine(baseDir, "wwwroot", "theme-tokens.json");

        var wwwrootAssets = Path.Combine(baseDir, "wwwroot", "assets");
        if (Directory.Exists(wwwrootAssets))
        {
            foreach (var match in Directory.GetFiles(wwwrootAssets, "theme-tokens*.json"))
            {
                yield return match;
            }
        }

        var dir = new DirectoryInfo(baseDir);
        while (dir is not null)
        {
            yield return Path.Combine(dir.FullName, "desktop", "ui", "src", "styles", "theme-tokens.json");
            yield return Path.Combine(dir.FullName, "ui", "src", "styles", "theme-tokens.json");
            dir = dir.Parent;
        }
    }
}
