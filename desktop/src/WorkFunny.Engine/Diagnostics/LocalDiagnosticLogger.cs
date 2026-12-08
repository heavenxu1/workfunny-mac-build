using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WorkFunny.Contracts.Dto;

namespace WorkFunny.Engine.Diagnostics;

/// <summary>
/// Thread-safe, fail-safe rolling JSONL local operation & diagnostic logger with automatic secret/PII redaction.
/// Writes to <c>%LOCALAPPDATA%\WorkFunny\logs\workfunny-YYYY-MM-DD.jsonl</c> by default so Release builds retain
/// actionable crash, RPC, engine, and frontend diagnostic trails.
/// </summary>
public sealed partial class LocalDiagnosticLogger
{
    public const long DefaultMaxFileBytes = 10 * 1024 * 1024;
    public const int DefaultRetentionDays = 14;
    private const int MaxMessageChars = 2000;
    private const int MaxDetailChars = 4000;
    private const int MaxExportFiles = 20;

    private static readonly Lazy<LocalDiagnosticLogger> DefaultInstance = new(
        () => new LocalDiagnosticLogger(GetDefaultLogsDirectory()),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _gate = new();
    private readonly long _maxFileBytes;
    private readonly int _retentionDays;
    private readonly Func<DateTimeOffset> _utcNow;
    private DateOnly _lastPruneDate = DateOnly.MinValue;

    public static LocalDiagnosticLogger Default => DefaultInstance.Value;

    public string LogsDirectory { get; }

    public LocalDiagnosticLogger(
        string? logsDirectory = null,
        long maxFileBytes = DefaultMaxFileBytes,
        int retentionDays = DefaultRetentionDays,
        Func<DateTimeOffset>? utcNowProvider = null)
    {
        LogsDirectory = string.IsNullOrWhiteSpace(logsDirectory)
            ? GetDefaultLogsDirectory()
            : Path.GetFullPath(logsDirectory);
        _maxFileBytes = Math.Max(1024, maxFileBytes);
        _retentionDays = Math.Max(1, retentionDays);
        _utcNow = utcNowProvider ?? (() => DateTimeOffset.UtcNow);
    }

    public static string GetDefaultLogsDirectory()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Path.GetTempPath();
        }
        return Path.Combine(baseDir, "WorkFunny", "logs");
    }

    public void Info(string category, string message, object? data = null)
        => Log("INFO", category, message, data);

    public void Warn(string category, string message, object? data = null)
        => Log("WARN", category, message, data);

    public void Error(string category, string message, Exception? exception = null, object? data = null)
    {
        var detail = exception is null ? null : FormatException(exception);
        Log("ERROR", category, message, data, detail);
    }

    public void LogClient(ClientLogRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var level = NormalizeLevel(request.Level);
        var category = string.IsNullOrWhiteSpace(request.Category)
            ? "ui.general"
            : request.Category.StartsWith("ui.", StringComparison.OrdinalIgnoreCase)
                ? request.Category.Trim()
                : $"ui.{request.Category.Trim()}";
        var combinedDetail = string.IsNullOrWhiteSpace(request.Stack)
            ? request.Detail
            : string.IsNullOrWhiteSpace(request.Detail)
                ? request.Stack
                : $"{request.Detail}\n{request.Stack}";
        Log(level, category, request.Message, data: null, detail: combinedDetail);
    }

    public void Log(string level, string category, string message, object? data = null, string? detail = null)
    {
        try
        {
            var now = _utcNow();
            var normalizedLevel = NormalizeLevel(level);
            var safeCategory = string.IsNullOrWhiteSpace(category) ? "general" : Truncate(category.Trim(), 80);
            var safeMessage = Truncate(Redact(message), MaxMessageChars);
            var safeDetail = string.IsNullOrWhiteSpace(detail) ? null : Truncate(Redact(detail), MaxDetailChars);
            string? safeDataJson = null;

            if (data is not null)
            {
                var serialized = JsonSerializer.Serialize(data, JsonOptions);
                safeDataJson = Truncate(Redact(serialized), MaxDetailChars);
            }

            var entry = new DiagnosticLogEntry(
                TimestampUtc: now.ToString("O", CultureInfo.InvariantCulture),
                Level: normalizedLevel,
                Category: safeCategory,
                Pid: Environment.ProcessId,
                ThreadId: Environment.CurrentManagedThreadId,
                Message: safeMessage,
                Detail: safeDetail,
                Data: safeDataJson);

            var line = JsonSerializer.Serialize(entry, JsonOptions) + Environment.NewLine;

            lock (_gate)
            {
                Directory.CreateDirectory(LogsDirectory);
                PruneExpiredFilesLocked(now);
                var targetFile = ResolveWritableFileLocked(now, Encoding.UTF8.GetByteCount(line));
                using var stream = new FileStream(targetFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                writer.Write(line);
                writer.Flush();
            }
        }
        catch
        {
            // Logging must never crash host or engine operations.
        }
    }

    public DiagnosticLogsInfoDto GetLogsInfo()
    {
        lock (_gate)
        {
            Directory.CreateDirectory(LogsDirectory);
            var files = EnumerateLogFilesLocked();
            long totalBytes = 0;
            foreach (var f in files)
            {
                totalBytes += f.Length;
            }

            var latest = files.Count > 0 ? files[0].FullName : null;
            return new DiagnosticLogsInfoDto(LogsDirectory, files.Count, totalBytes, latest);
        }
    }

    public ExportDiagnosticsResultDto ExportDiagnosticsZip(string? outputDirectory = null)
    {
        var now = _utcNow();
        var exportDir = string.IsNullOrWhiteSpace(outputDirectory)
            ? Path.Combine(LogsDirectory, "exports")
            : Path.GetFullPath(outputDirectory);

        lock (_gate)
        {
            Directory.CreateDirectory(LogsDirectory);
            Directory.CreateDirectory(exportDir);
            PruneExpiredFilesLocked(now);

            var stamp = now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var archivePath = Path.Combine(exportDir, $"workfunny-diagnostics-{stamp}.zip");
            var suffix = 1;
            while (File.Exists(archivePath))
            {
                archivePath = Path.Combine(exportDir, $"workfunny-diagnostics-{stamp}-{suffix++}.zip");
            }

            var files = EnumerateLogFilesLocked().Take(MaxExportFiles).ToList();
            var included = 0;

            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                foreach (var file in files)
                {
                    try
                    {
                        var entry = archive.CreateEntry($"logs/{file.Name}", CompressionLevel.Optimal);
                        using var entryStream = entry.Open();
                        using var src = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        src.CopyTo(entryStream);
                        included++;
                    }
                    catch
                    {
                        // Skip individual locked/unreadable file rather than aborting export.
                    }
                }

                var sysInfo = new
                {
                    exportedAtUtc = now.ToString("O", CultureInfo.InvariantCulture),
                    appVersion = Assembly.GetEntryAssembly()?.GetName().Version?.ToString()
                        ?? typeof(LocalDiagnosticLogger).Assembly.GetName().Version?.ToString()
                        ?? "unknown",
                    osDescription = RuntimeInformation.OSDescription,
                    osArchitecture = RuntimeInformation.OSArchitecture.ToString(),
                    framework = RuntimeInformation.FrameworkDescription,
                    processorCount = Environment.ProcessorCount,
                    includedLogFiles = included,
                };

                var infoEntry = archive.CreateEntry("system-info.json", CompressionLevel.Optimal);
                using var infoWriter = new StreamWriter(infoEntry.Open(), new UTF8Encoding(false));
                infoWriter.Write(JsonSerializer.Serialize(sysInfo, new JsonSerializerOptions { WriteIndented = true }));
            }

            var info = new FileInfo(archivePath);
            return new ExportDiagnosticsResultDto(archivePath, included, info.Length);
        }
    }

    public static string Redact(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var text = input;
        text = JwtRegex().Replace(text, "[REDACTED_JWT]");
        text = BearerRegex().Replace(text, "$1[REDACTED_TOKEN]");
        text = ProviderKeyRegex().Replace(text, "[REDACTED_KEY]");
        text = KeyValueSecretRegex().Replace(text, "$1[REDACTED]$3");
        return text;
    }

    private string ResolveWritableFileLocked(DateTimeOffset now, int incomingBytes)
    {
        var datePrefix = $"workfunny-{now:yyyy-MM-dd}";
        var basePath = Path.Combine(LogsDirectory, $"{datePrefix}.jsonl");

        if (!File.Exists(basePath) || new FileInfo(basePath).Length + incomingBytes <= _maxFileBytes)
        {
            return basePath;
        }

        for (var i = 1; i <= 999; i++)
        {
            var rolled = Path.Combine(LogsDirectory, $"{datePrefix}.{i}.jsonl");
            if (!File.Exists(rolled) || new FileInfo(rolled).Length + incomingBytes <= _maxFileBytes)
            {
                return rolled;
            }
        }

        return Path.Combine(LogsDirectory, $"{datePrefix}.overflow.jsonl");
    }

    private void PruneExpiredFilesLocked(DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        if (_lastPruneDate == today)
        {
            return;
        }

        _lastPruneDate = today;
        var cutoffDate = today.AddDays(-_retentionDays);

        foreach (var path in Directory.EnumerateFiles(LogsDirectory, "workfunny-*.jsonl"))
        {
            var fileName = Path.GetFileName(path);
            var match = LogFileDateRegex().Match(fileName);
            if (match.Success &&
                DateOnly.TryParseExact(match.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fileDate))
            {
                if (fileDate < cutoffDate)
                {
                    TryDelete(path);
                }
            }
            else
            {
                var lastWrite = File.GetLastWriteTimeUtc(path);
                if (lastWrite < now.UtcDateTime.AddDays(-_retentionDays))
                {
                    TryDelete(path);
                }
            }
        }

        var exportsDir = Path.Combine(LogsDirectory, "exports");
        if (Directory.Exists(exportsDir))
        {
            var exportCutoff = now.UtcDateTime.AddDays(-7);
            foreach (var zip in Directory.EnumerateFiles(exportsDir, "workfunny-diagnostics-*.zip"))
            {
                if (File.GetLastWriteTimeUtc(zip) < exportCutoff)
                {
                    TryDelete(zip);
                }
            }
        }
    }

    private List<FileInfo> EnumerateLogFilesLocked()
    {
        if (!Directory.Exists(LogsDirectory))
        {
            return [];
        }

        return Directory.EnumerateFiles(LogsDirectory, "workfunny-*.jsonl")
            .Select(p => new FileInfo(p))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ThenByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string NormalizeLevel(string? level)
    {
        if (string.IsNullOrWhiteSpace(level))
        {
            return "INFO";
        }

        return level.Trim().ToUpperInvariant() switch
        {
            "DEBUG" => "DEBUG",
            "WARN" or "WARNING" => "WARN",
            "ERROR" or "FATAL" or "CRITICAL" => "ERROR",
            _ => "INFO",
        };
    }

    private static string FormatException(Exception ex)
    {
        var sb = new StringBuilder();
        var current = ex;
        var depth = 0;
        while (current is not null && depth < 4)
        {
            if (depth > 0)
            {
                sb.AppendLine("--- InnerException ---");
            }
            sb.Append(current.GetType().FullName).Append(": ").AppendLine(current.Message);
            if (!string.IsNullOrWhiteSpace(current.StackTrace))
            {
                sb.AppendLine(current.StackTrace);
            }
            current = current.InnerException;
            depth++;
        }
        return sb.ToString().TrimEnd();
    }

    private static string Truncate(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars)
        {
            return text;
        }
        return string.Concat(text.AsSpan(0, maxChars), "...[truncated]");
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // Ignore locked files during retention cleanup.
        }
    }

    private sealed record DiagnosticLogEntry(
        string TimestampUtc,
        string Level,
        string Category,
        int Pid,
        int ThreadId,
        string Message,
        string? Detail,
        string? Data);

    [GeneratedRegex(@"eyJ[A-Za-z0-9_-]{8,}\.eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}", RegexOptions.CultureInvariant)]
    private static partial Regex JwtRegex();

    [GeneratedRegex(@"(?i)(Bearer\s+)[A-Za-z0-9._~+/=-]{8,}", RegexOptions.CultureInvariant)]
    private static partial Regex BearerRegex();

    [GeneratedRegex(@"\b(?:sk-[A-Za-z0-9_-]{16,}|ghp_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|xox[baprs]-[A-Za-z0-9-]{10,}|AKIA[0-9A-Z]{16})\b", RegexOptions.CultureInvariant)]
    private static partial Regex ProviderKeyRegex();

    [GeneratedRegex(@"(?i)((?:""?(?:password|passwd|secret|api[_-]?key|access[_-]?token|refresh[_-]?token|authorization|cookie|private[_-]?key)""?\s*[:=]\s*""?))([^\s"",;&}\]]+)(""?)", RegexOptions.CultureInvariant)]
    private static partial Regex KeyValueSecretRegex();

    [GeneratedRegex(@"^workfunny-(\d{4}-\d{2}-\d{2})(?:\.\d+)?\.jsonl$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LogFileDateRegex();
}
