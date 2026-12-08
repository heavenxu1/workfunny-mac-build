using System.IO;
using System.Windows;

namespace WorkFunny.Host.Services;

/// <summary>
/// Abstraction over clipboard data access so <see cref="ClipboardReaderService"/> can be tested
/// deterministically without requiring an STA thread or OS clipboard lock.
/// </summary>
public interface IClipboardDataSource
{
    bool ContainsFormat(string format);
    bool TryGetDwordFormat(string format, out int value);
    bool ContainsText();
    string? GetText();
}

/// <summary>
/// Result of an on-demand clipboard read.
/// </summary>
public sealed record ClipboardReadResult(
    bool Allowed,
    string? Text,
    string? BlockedReason = null)
{
    public static ClipboardReadResult Success(string? text)
        => new(Allowed: true, Text: text, BlockedReason: null);

    public static ClipboardReadResult Blocked(string reason)
        => new(Allowed: false, Text: null, BlockedReason: reason);
}

/// <summary>
/// On-demand clipboard reader for QuickAsk. Never registers a permanent <c>AddClipboardFormatListener</c>
/// and filters out password-manager private clipboard formats (<c>ExcludeClipboardContentFromMonitorProcessing</c>
/// and <c>CanIncludeInClipboardHistory</c>).
/// </summary>
public sealed class ClipboardReaderService
{
    public const string FormatExcludeFromMonitorProcessing = "ExcludeClipboardContentFromMonitorProcessing";
    public const string FormatCanIncludeInClipboardHistory = "CanIncludeInClipboardHistory";

    private readonly IClipboardDataSource _dataSource;
    private readonly Func<Func<ClipboardReadResult>, Task<ClipboardReadResult>>? _staDispatcher;

    public ClipboardReaderService(
        IClipboardDataSource? dataSource = null,
        Func<Func<ClipboardReadResult>, Task<ClipboardReadResult>>? staDispatcher = null)
    {
        _dataSource = dataSource ?? new WpfClipboardDataSource();
        _staDispatcher = staDispatcher;
    }

    /// <summary>
    /// Reads clipboard text ONLY when <paramref name="toggleEnabled"/> is true, filtering sensitive
    /// password-manager formats.
    /// </summary>
    public ClipboardReadResult ReadOnDemand(bool toggleEnabled)
    {
        if (!toggleEnabled)
        {
            return ClipboardReadResult.Blocked("Clipboard attach toggle is disabled.");
        }

        if (_dataSource.ContainsFormat(FormatExcludeFromMonitorProcessing))
        {
            return ClipboardReadResult.Blocked($"Blocked sensitive clipboard format '{FormatExcludeFromMonitorProcessing}'.");
        }

        if (_dataSource.ContainsFormat(FormatCanIncludeInClipboardHistory))
        {
            // Password managers set CanIncludeInClipboardHistory = 0 (DWORD) to opt out of history/monitoring.
            // Fail-closed if the format is present and either equals 0 or cannot be read as non-zero.
            if (!_dataSource.TryGetDwordFormat(FormatCanIncludeInClipboardHistory, out var allowHistory) ||
                allowHistory == 0)
            {
                return ClipboardReadResult.Blocked($"Blocked sensitive clipboard format '{FormatCanIncludeInClipboardHistory}=0'.");
            }
        }

        if (!_dataSource.ContainsText())
        {
            return ClipboardReadResult.Success(null);
        }

        var text = _dataSource.GetText();
        return ClipboardReadResult.Success(string.IsNullOrEmpty(text) ? null : text);
    }

    /// <summary>
    /// Reads clipboard text on the UI/STA thread if a dispatcher is configured.
    /// </summary>
    public Task<ClipboardReadResult> ReadOnDemandAsync(bool toggleEnabled, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!toggleEnabled)
        {
            return Task.FromResult(ClipboardReadResult.Blocked("Clipboard attach toggle is disabled."));
        }

        if (_staDispatcher is not null)
        {
            return _staDispatcher(() => ReadOnDemand(toggleEnabled));
        }

        var app = Application.Current;
        if (app?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            return dispatcher.InvokeAsync(() => ReadOnDemand(toggleEnabled)).Task;
        }

        return Task.FromResult(ReadOnDemand(toggleEnabled));
    }
}

/// <summary>
/// Production WPF <see cref="Clipboard"/> data source. Must be invoked on an STA thread.
/// </summary>
public sealed class WpfClipboardDataSource : IClipboardDataSource
{
    public bool ContainsFormat(string format)
    {
        try
        {
            var data = Clipboard.GetDataObject();
            return data is not null && data.GetDataPresent(format, autoConvert: false);
        }
        catch
        {
            return false;
        }
    }

    public bool TryGetDwordFormat(string format, out int value)
    {
        value = 0;
        try
        {
            var data = Clipboard.GetDataObject();
            if (data is null || !data.GetDataPresent(format, autoConvert: false))
            {
                return false;
            }

            var raw = data.GetData(format, autoConvert: false);
            switch (raw)
            {
                case int intVal:
                    value = intVal;
                    return true;
                case byte[] bytes when bytes.Length >= 4:
                    value = BitConverter.ToInt32(bytes, 0);
                    return true;
                case MemoryStream ms:
                {
                    var buf = ms.ToArray();
                    if (buf.Length >= 4)
                    {
                        value = BitConverter.ToInt32(buf, 0);
                        return true;
                    }
                    return false;
                }
                default:
                    return false;
            }
        }
        catch
        {
            return false;
        }
    }

    public bool ContainsText()
    {
        try
        {
            return Clipboard.ContainsText();
        }
        catch
        {
            return false;
        }
    }

    public string? GetText()
    {
        try
        {
            return Clipboard.ContainsText() ? Clipboard.GetText() : null;
        }
        catch
        {
            return null;
        }
    }
}
