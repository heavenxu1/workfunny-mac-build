using System.IO;
using Microsoft.Win32;

namespace WorkFunny.Host.Services;

/// <summary>
/// Abstraction over Windows registry key operations so context menu registration
/// can be verified in unit tests without mutating the real HKCU hive.
/// </summary>
public interface IRegistryStore
{
    void SetValue(string subKeyPath, string? valueName, string value);
    string? GetValue(string subKeyPath, string? valueName);
    void DeleteTree(string subKeyPath);
    bool KeyExists(string subKeyPath);
}

/// <summary>
/// Production HKCU registry store. Only invoked when the user explicitly requests registration/unregistration.
/// </summary>
public sealed class HkcuRegistryStore : IRegistryStore
{
    public void SetValue(string subKeyPath, string? valueName, string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(subKeyPath, writable: true)
            ?? throw new InvalidOperationException($"Failed to create or open HKCU\\{subKeyPath}.");
        key.SetValue(valueName, value, RegistryValueKind.String);
    }

    public string? GetValue(string subKeyPath, string? valueName)
    {
        using var key = Registry.CurrentUser.OpenSubKey(subKeyPath, writable: false);
        return key?.GetValue(valueName) as string;
    }

    public void DeleteTree(string subKeyPath)
    {
        Registry.CurrentUser.DeleteSubKeyTree(subKeyPath, throwOnMissingSubKey: false);
    }

    public bool KeyExists(string subKeyPath)
    {
        using var key = Registry.CurrentUser.OpenSubKey(subKeyPath, writable: false);
        return key is not null;
    }
}

/// <summary>
/// Isolated in-memory registry store for deterministic unit testing without touching real HKCU.
/// </summary>
public sealed class InMemoryRegistryStore : IRegistryStore
{
    private readonly Dictionary<string, Dictionary<string, string>> _keys = new(StringComparer.OrdinalIgnoreCase);

    public void SetValue(string subKeyPath, string? valueName, string value)
    {
        if (!_keys.TryGetValue(subKeyPath, out var values))
        {
            values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            _keys[subKeyPath] = values;
        }

        values[valueName ?? string.Empty] = value;
    }

    public string? GetValue(string subKeyPath, string? valueName)
    {
        if (_keys.TryGetValue(subKeyPath, out var values) &&
            values.TryGetValue(valueName ?? string.Empty, out var value))
        {
            return value;
        }

        return null;
    }

    public void DeleteTree(string subKeyPath)
    {
        var prefix = subKeyPath.TrimEnd('\\') + "\\";
        var toRemove = _keys.Keys
            .Where(k => string.Equals(k, subKeyPath, StringComparison.OrdinalIgnoreCase) ||
                        k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        foreach (var key in toRemove)
        {
            _keys.Remove(key);
        }
    }

    public bool KeyExists(string subKeyPath) => _keys.ContainsKey(subKeyPath);
}

/// <summary>
/// Manages traditional Windows Explorer "Open with WorkFunny" context menu entries under HKCU\Software\Classes.
/// <para>
/// Windows 11 note: Traditional <c>shell</c> registry verbs appear under "Show more options" (「显示更多选项」)
/// in Windows 11 Explorer unless packaged with an MSIX/sparse-package IExplorerCommand COM handler.
/// </para>
/// </summary>
public sealed class ShellContextMenuService
{
    public const string MenuVerbKeyName = "WorkFunny";
    public const string DefaultMenuLabel = "Open with WorkFunny";

    public const string FileShellKeyPath = @"Software\Classes\*\shell\" + MenuVerbKeyName;
    public const string DirectoryShellKeyPath = @"Software\Classes\Directory\shell\" + MenuVerbKeyName;
    public const string DirectoryBackgroundShellKeyPath = @"Software\Classes\Directory\Background\shell\" + MenuVerbKeyName;

    public const string Windows11BehaviorNote =
        "On Windows 11, traditional HKCU\\Software\\Classes\\...\\shell\\WorkFunny entries appear under 'Show more options' (「显示更多选项」).";

    public bool IsLegacyWin11Submenu => true;

    private readonly IRegistryStore _registry;

    public ShellContextMenuService(IRegistryStore? registry = null)
    {
        _registry = registry ?? new HkcuRegistryStore();
    }

    /// <summary>
    /// Validates and formats a safe quoted shell command line for the target executable and argument placeholder.
    /// </summary>
    public static string BuildQuotedCommand(string executablePath, string argumentPlaceholder)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            throw new ArgumentException("Executable path cannot be empty.", nameof(executablePath));
        }

        var trimmed = executablePath.Trim();
        if (trimmed.IndexOfAny(['"', '\0', '\r', '\n']) >= 0)
        {
            throw new ArgumentException("Executable path contains illegal quote or control characters.", nameof(executablePath));
        }

        if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            throw new ArgumentException("Executable path contains invalid path characters.", nameof(executablePath));
        }

        if (!Path.IsPathRooted(trimmed))
        {
            throw new ArgumentException("Executable path must be an absolute rooted path.", nameof(executablePath));
        }

        if (argumentPlaceholder is not ("%1" or "%V"))
        {
            throw new ArgumentException("Argument placeholder must be '%1' or '%V'.", nameof(argumentPlaceholder));
        }

        return $"\"{trimmed}\" \"{argumentPlaceholder}\"";
    }

    /// <summary>
    /// Explicitly registers "Open with WorkFunny" for files (*), directories (Directory), and directory backgrounds (Directory\Background).
    /// </summary>
    public void Register(string executablePath, string menuLabel = DefaultMenuLabel)
    {
        if (string.IsNullOrWhiteSpace(menuLabel))
        {
            throw new ArgumentException("Menu label cannot be empty.", nameof(menuLabel));
        }

        var fileCommand = BuildQuotedCommand(executablePath, "%1");
        var backgroundCommand = BuildQuotedCommand(executablePath, "%V");
        var iconValue = $"\"{executablePath.Trim()}\",0";

        RegisterVerb(FileShellKeyPath, menuLabel.Trim(), iconValue, fileCommand);
        RegisterVerb(DirectoryShellKeyPath, menuLabel.Trim(), iconValue, fileCommand);
        RegisterVerb(DirectoryBackgroundShellKeyPath, menuLabel.Trim(), iconValue, backgroundCommand);
    }

    /// <summary>
    /// Explicitly removes all WorkFunny context menu entries from HKCU\Software\Classes.
    /// </summary>
    public void Unregister()
    {
        _registry.DeleteTree(FileShellKeyPath);
        _registry.DeleteTree(DirectoryShellKeyPath);
        _registry.DeleteTree(DirectoryBackgroundShellKeyPath);
    }

    /// <summary>
    /// Returns true when all three traditional shell context menu entries are present.
    /// </summary>
    public bool IsRegistered()
    {
        return _registry.KeyExists(FileShellKeyPath + @"\command") &&
               _registry.KeyExists(DirectoryShellKeyPath + @"\command") &&
               _registry.KeyExists(DirectoryBackgroundShellKeyPath + @"\command");
    }

    private void RegisterVerb(string baseKeyPath, string menuLabel, string iconValue, string commandLine)
    {
        _registry.SetValue(baseKeyPath, null, menuLabel);
        _registry.SetValue(baseKeyPath, "Icon", iconValue);
        _registry.SetValue(baseKeyPath + @"\command", null, commandLine);
    }
}
