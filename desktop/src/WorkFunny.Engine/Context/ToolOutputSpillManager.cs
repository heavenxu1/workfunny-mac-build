using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Context;

public enum ToolOutputCategory
{
    CodeRead,
    Search,
    Command,
    RichOrMcp
}

public sealed record ToolSpillResult(
    string InlineOutput,
    string? SpillFilePath,
    ToolOutputCategory Category,
    bool WasTruncated,
    bool SpilledToDisk,
    int OriginalCharCount);

/// <summary>
/// Four-tier tool output truncation and disk spill manager.
/// Replaces the legacy 6,000-char prefix-only truncation with tool-aware inline budgets
/// and deterministic disk spilling under %LOCALAPPDATA%\WorkFunny\cache\tool-outputs.
/// </summary>
public sealed class ToolOutputSpillManager
{
    public const int CodeReadInlineCap = 18_000;
    public const int CodeReadLineCap = 2_000;
    public const int SearchInlineCap = 12_000;
    public const int SearchMaxHitsPerFile = 8;
    public const int CommandInlineCap = 12_000;
    public const int CommandMaxMiddleErrorLines = 20;
    public const int RichOrMcpInlineCap = 16_000;
    public const long MaxSpillBytes = 20L * 1024 * 1024;
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(24);

    private static readonly Regex SearchLineRegex = new(
        @"^(?<file>(?:[A-Za-z]:)?[^:\r\n]+?):(?<line>\d+)(?::|\s|$)",
        RegexOptions.Compiled);

    private static readonly Regex CommandErrorLineRegex = new(
        @"(?:\berror\b|[A-Za-z0-9_.]*Exception\b|\bFAILED\b|\bFAIL\b|\bFatal\b|\bUnhandled\b|\bCS\d{4}\b|\bMSB\d{4}\b|\bNU\d{4}\b|\bNETSDK\d{4}\b|Traceback)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public ToolOutputSpillManager(string? cacheRoot = null)
    {
        var rawRoot = string.IsNullOrWhiteSpace(cacheRoot)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WorkFunny",
                "cache",
                "tool-outputs")
            : cacheRoot;
        CacheRoot = Path.GetFullPath(rawRoot);
    }

    public string CacheRoot { get; }

    /// <summary>
    /// Returns true only when <paramref name="targetPath"/> resolves (after symlink/junction canonicalization)
    /// to a path strictly inside the active session's spill directory under <see cref="CacheRoot"/>.
    /// </summary>
    public bool IsSessionSpillFile(string sessionId, string? targetPath)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(targetPath))
        {
            return false;
        }

        try
        {
            var safeSession = SanitizeSegment(sessionId, "default-session");
            var sessionDir = Path.Combine(CacheRoot, safeSession);
            if (!Directory.Exists(sessionDir))
            {
                return false;
            }

            var canonicalSessionDir = SkillAssetPathGuard.CanonicalizeExistingPath(sessionDir);
            var canonicalTarget = SkillAssetPathGuard.CanonicalizeExistingPath(targetPath);

            if (string.Equals(canonicalSessionDir, canonicalTarget, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return PermissionGuard.IsInsideDirectory(canonicalSessionDir, canonicalTarget);
        }
        catch
        {
            return false;
        }
    }

    public static ToolOutputCategory ClassifyTool(string? toolName)
    {
        var name = (toolName ?? string.Empty).Trim();
        if (string.Equals(name, "read_file", StringComparison.OrdinalIgnoreCase))
        {
            return ToolOutputCategory.CodeRead;
        }

        if (name.Equals("rg_search", StringComparison.OrdinalIgnoreCase)
            || name.Equals("find_files", StringComparison.OrdinalIgnoreCase)
            || name.Equals("find_symbol", StringComparison.OrdinalIgnoreCase)
            || name.Equals("search_knowledge", StringComparison.OrdinalIgnoreCase))
        {
            return ToolOutputCategory.Search;
        }

        if (name.Equals("run_command", StringComparison.OrdinalIgnoreCase))
        {
            return ToolOutputCategory.Command;
        }

        return ToolOutputCategory.RichOrMcp;
    }

    public ToolSpillResult Process(
        string sessionId,
        string toolCallId,
        string toolName,
        string rawOutput,
        int? readStartLine = null,
        int? readLineCount = null,
        int? readTotalLines = null)
    {
        var text = rawOutput ?? string.Empty;
        var category = ClassifyTool(toolName);

        return category switch
        {
            ToolOutputCategory.CodeRead => ProcessCodeRead(text, readStartLine, readLineCount, readTotalLines),
            ToolOutputCategory.Search => ProcessSearch(sessionId, toolCallId, text),
            ToolOutputCategory.Command => ProcessCommand(sessionId, toolCallId, text),
            _ => ProcessRichOrMcp(sessionId, toolCallId, text)
        };
    }

    public int CleanupExpired(TimeSpan? ttl = null)
    {
        if (!Directory.Exists(CacheRoot))
        {
            return 0;
        }

        var effectiveTtl = ttl ?? DefaultTtl;
        if (effectiveTtl < TimeSpan.Zero)
        {
            effectiveTtl = TimeSpan.Zero;
        }

        var cutoffUtc = DateTime.UtcNow - effectiveTtl;
        var deletedFiles = 0;

        foreach (var file in Directory.EnumerateFiles(CacheRoot, "*", SearchOption.AllDirectories))
        {
            try
            {
                var lastWriteUtc = File.GetLastWriteTimeUtc(file);
                if (lastWriteUtc <= cutoffUtc)
                {
                    File.Delete(file);
                    deletedFiles++;
                }
            }
            catch
            {
                // Ignore transient file lock during best-effort cleanup
            }
        }

        foreach (var dir in Directory.EnumerateDirectories(CacheRoot, "*", SearchOption.AllDirectories)
                     .OrderByDescending(d => d.Length))
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(dir).Any())
                {
                    Directory.Delete(dir, recursive: false);
                }
            }
            catch
            {
                // Ignore transient lock
            }
        }

        return deletedFiles;
    }

    private static ToolSpillResult ProcessCodeRead(
        string rawOutput,
        int? readStartLine,
        int? readLineCount,
        int? readTotalLines)
    {
        var normalized = rawOutput.Replace("\r\n", "\n").Replace('\r', '\n');
        var rawLines = normalized.Split('\n');
        var anyLineCapped = false;

        var processedLines = new string[rawLines.Length];
        for (var i = 0; i < rawLines.Length; i++)
        {
            var line = rawLines[i];
            if (line.Length > CodeReadLineCap)
            {
                anyLineCapped = true;
                var suffix = $"... [line truncated; {line.Length} chars]";
                var keep = Math.Max(0, CodeReadLineCap - suffix.Length);
                processedLines[i] = string.Concat(line.AsSpan(0, keep), suffix);
            }
            else
            {
                processedLines[i] = line;
            }
        }

        var totalProcessedLength = processedLines.Sum(l => l.Length) + Math.Max(0, processedLines.Length - 1);
        if (totalProcessedLength <= CodeReadInlineCap && !anyLineCapped)
        {
            return new ToolSpillResult(
                InlineOutput: rawOutput,
                SpillFilePath: null,
                Category: ToolOutputCategory.CodeRead,
                WasTruncated: false,
                SpilledToDisk: false,
                OriginalCharCount: rawOutput.Length);
        }

        if (totalProcessedLength <= CodeReadInlineCap)
        {
            return new ToolSpillResult(
                InlineOutput: string.Join('\n', processedLines),
                SpillFilePath: null,
                Category: ToolOutputCategory.CodeRead,
                WasTruncated: true,
                SpilledToDisk: false,
                OriginalCharCount: rawOutput.Length);
        }

        const int reservedHintChars = 220;
        var lineBudget = CodeReadInlineCap - reservedHintChars;
        var sb = new StringBuilder(CodeReadInlineCap);
        var includedLines = 0;

        for (var i = 0; i < processedLines.Length; i++)
        {
            var candidate = processedLines[i];
            var needed = candidate.Length + (includedLines > 0 ? 1 : 0);
            if (includedLines > 0 && sb.Length + needed > lineBudget)
            {
                break;
            }

            if (includedLines == 0 && candidate.Length > lineBudget)
            {
                sb.Append(candidate.AsSpan(0, lineBudget));
                includedLines = 1;
                break;
            }

            if (includedLines > 0)
            {
                sb.Append('\n');
            }

            sb.Append(candidate);
            includedLines++;
        }

        var startLine = Math.Max(1, readStartLine ?? 1);
        var nextStartLine = startLine + includedLines;
        var suggestedLineCount = Math.Clamp(readLineCount ?? 300, 1, 2000);
        var totalInfo = readTotalLines.HasValue ? $" of {readTotalLines.Value} total lines" : string.Empty;

        sb.Append('\n');
        sb.Append($"[TRUNCATED: read_file inline budget {CodeReadInlineCap:N0} chars reached after {includedLines} lines{totalInfo}. Continue with read_file(startLine: {nextStartLine}, lineCount: {suggestedLineCount}).]");

        return new ToolSpillResult(
            InlineOutput: sb.ToString(),
            SpillFilePath: null,
            Category: ToolOutputCategory.CodeRead,
            WasTruncated: true,
            SpilledToDisk: false,
            OriginalCharCount: rawOutput.Length);
    }

    private ToolSpillResult ProcessSearch(string sessionId, string toolCallId, string rawOutput)
    {
        var normalized = rawOutput.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');

        var perFileCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var perFileOmitted = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var keptLines = new List<string>(lines.Length);
        var totalMatchedLines = 0;
        var totalOmittedByPerFileCap = 0;

        foreach (var line in lines)
        {
            var match = SearchLineRegex.Match(line);
            if (match.Success)
            {
                var fileKey = match.Groups["file"].Value.Trim();
                totalMatchedLines++;
                var count = perFileCounts.TryGetValue(fileKey, out var prev) ? prev + 1 : 1;
                perFileCounts[fileKey] = count;

                if (count <= SearchMaxHitsPerFile)
                {
                    keptLines.Add(line);
                }
                else
                {
                    perFileOmitted[fileKey] = perFileOmitted.TryGetValue(fileKey, out var om) ? om + 1 : 1;
                    totalOmittedByPerFileCap++;
                }
            }
            else
            {
                keptLines.Add(line);
            }
        }

        if (totalOmittedByPerFileCap == 0 && rawOutput.Length <= SearchInlineCap)
        {
            return new ToolSpillResult(
                InlineOutput: rawOutput,
                SpillFilePath: null,
                Category: ToolOutputCategory.Search,
                WasTruncated: false,
                SpilledToDisk: false,
                OriginalCharCount: rawOutput.Length);
        }

        // Spill full raw output to .txt
        var spillPath = WriteSpillFile(sessionId, toolCallId, ".txt", rawOutput);

        var summaryBuilder = new StringBuilder();
        if (perFileCounts.Count > 0)
        {
            summaryBuilder.Append($"[Search summary: {totalMatchedLines} hit(s) across {perFileCounts.Count} file(s)");
            if (totalOmittedByPerFileCap > 0)
            {
                summaryBuilder.Append($", {totalOmittedByPerFileCap} hit(s) omitted by {SearchMaxHitsPerFile}-per-file cap");
            }

            summaryBuilder.Append(']');
            if (perFileOmitted.Count > 0)
            {
                var topOmitted = perFileOmitted
                    .OrderByDescending(kv => kv.Value)
                    .Take(5)
                    .Select(kv => $"{kv.Key}(+{kv.Value})");
                summaryBuilder.Append(" Omitted: ").Append(string.Join(", ", topOmitted));
            }
        }

        var footer = BuildSpillFooter(spillPath, summaryBuilder.Length > 0 ? summaryBuilder.ToString() : null);
        var contentBudget = Math.Max(512, SearchInlineCap - footer.Length - 1);

        var bodySb = new StringBuilder(contentBudget);
        var linesOmittedByBudget = 0;
        for (var i = 0; i < keptLines.Count; i++)
        {
            var line = keptLines[i];
            var needed = line.Length + (bodySb.Length > 0 ? 1 : 0);
            if (bodySb.Length > 0 && bodySb.Length + needed > contentBudget)
            {
                linesOmittedByBudget = keptLines.Count - i;
                break;
            }

            if (bodySb.Length == 0 && line.Length > contentBudget)
            {
                bodySb.Append(line.AsSpan(0, contentBudget));
                linesOmittedByBudget = keptLines.Count - 1;
                break;
            }

            if (bodySb.Length > 0)
            {
                bodySb.Append('\n');
            }

            bodySb.Append(line);
        }

        if (linesOmittedByBudget > 0)
        {
            var extraNote = $"\n... ({linesOmittedByBudget} additional line(s) truncated at {SearchInlineCap:N0} char inline cap)";
            if (bodySb.Length + extraNote.Length <= contentBudget)
            {
                bodySb.Append(extraNote);
            }
        }

        var inline = bodySb.Length > 0
            ? string.Concat(bodySb.ToString(), "\n", footer)
            : footer;

        return new ToolSpillResult(
            InlineOutput: inline,
            SpillFilePath: spillPath,
            Category: ToolOutputCategory.Search,
            WasTruncated: true,
            SpilledToDisk: true,
            OriginalCharCount: rawOutput.Length);
    }

    private ToolSpillResult ProcessCommand(string sessionId, string toolCallId, string rawOutput)
    {
        var spillPath = WriteSpillFile(sessionId, toolCallId, ".log", rawOutput);
        var footer = BuildSpillFooter(spillPath);

        if (rawOutput.Length + footer.Length + 1 <= CommandInlineCap)
        {
            var inlineShort = string.IsNullOrEmpty(rawOutput)
                ? footer
                : string.Concat(rawOutput, "\n", footer);
            return new ToolSpillResult(
                InlineOutput: inlineShort,
                SpillFilePath: spillPath,
                Category: ToolOutputCategory.Command,
                WasTruncated: false,
                SpilledToDisk: true,
                OriginalCharCount: rawOutput.Length);
        }

        if (rawOutput.Length <= CommandInlineCap)
        {
            // Raw output fits within 12k, only footer would push slightly over; trim head slightly or keep raw + footer
            return new ToolSpillResult(
                InlineOutput: string.Concat(rawOutput, "\n", footer),
                SpillFilePath: spillPath,
                Category: ToolOutputCategory.Command,
                WasTruncated: false,
                SpilledToDisk: true,
                OriginalCharCount: rawOutput.Length);
        }

        // > 12,000 chars: 20% Head + middle extracted error lines (<= 20) + 80% Tail
        const int baseHeadBudget = (int)(CommandInlineCap * 0.20); // 2,400
        const int baseTailBudget = CommandInlineCap - baseHeadBudget; // 9,600

        var initialMiddleStart = Math.Min(baseHeadBudget, rawOutput.Length);
        var initialMiddleEnd = Math.Max(initialMiddleStart, rawOutput.Length - baseTailBudget);
        var middleErrorLines = ExtractMiddleErrorLines(
            rawOutput.AsSpan(initialMiddleStart, initialMiddleEnd - initialMiddleStart),
            CommandMaxMiddleErrorLines);

        var middleBlockSb = new StringBuilder();
        if (middleErrorLines.Count > 0)
        {
            middleBlockSb.AppendLine($"\n--- [MIDDLE_ERRORS_EXTRACTED ({middleErrorLines.Count} line(s) from omitted middle)] ---");
            foreach (var errLine in middleErrorLines)
            {
                middleBlockSb.AppendLine(errLine);
            }
            middleBlockSb.Append("--- [TAIL_80_PERCENT] ---\n");
        }
        else
        {
            middleBlockSb.Append($"\n--- [OMITTED_MIDDLE ({initialMiddleEnd - initialMiddleStart:N0} chars omitted); TAIL_80_PERCENT] ---\n");
        }

        var middleBlock = middleBlockSb.ToString();
        var overhead = middleBlock.Length + footer.Length + 1;
        var contentBudget = Math.Max(1024, CommandInlineCap - overhead);
        var headBudget = (int)(contentBudget * 0.20);
        var tailBudget = contentBudget - headBudget;

        var headSlice = SliceHeadAtLineBoundary(rawOutput, headBudget);
        var tailSlice = SliceTailAtLineBoundary(rawOutput, tailBudget);

        var combined = string.Concat(headSlice, middleBlock, tailSlice, "\n", footer);
        return new ToolSpillResult(
            InlineOutput: combined,
            SpillFilePath: spillPath,
            Category: ToolOutputCategory.Command,
            WasTruncated: true,
            SpilledToDisk: true,
            OriginalCharCount: rawOutput.Length);
    }

    private ToolSpillResult ProcessRichOrMcp(string sessionId, string toolCallId, string rawOutput)
    {
        if (rawOutput.Length <= RichOrMcpInlineCap)
        {
            return new ToolSpillResult(
                InlineOutput: rawOutput,
                SpillFilePath: null,
                Category: ToolOutputCategory.RichOrMcp,
                WasTruncated: false,
                SpilledToDisk: false,
                OriginalCharCount: rawOutput.Length);
        }

        var ext = LooksLikeJson(rawOutput) ? ".json" : ".md";
        var spillPath = WriteSpillFile(sessionId, toolCallId, ext, rawOutput);
        var footer = BuildSpillFooter(spillPath);
        var budget = Math.Max(512, RichOrMcpInlineCap - footer.Length - 1);
        var head = SliceHeadAtLineBoundary(rawOutput, budget);
        var inline = string.Concat(head, "\n", footer);

        return new ToolSpillResult(
            InlineOutput: inline,
            SpillFilePath: spillPath,
            Category: ToolOutputCategory.RichOrMcp,
            WasTruncated: true,
            SpilledToDisk: true,
            OriginalCharCount: rawOutput.Length);
    }

    private string WriteSpillFile(string sessionId, string toolCallId, string extension, string content)
    {
        var safeSession = SanitizeSegment(sessionId, "default-session");
        var safeCallId = SanitizeSegment(toolCallId, Guid.NewGuid().ToString("N"));
        var sessionDir = Path.Combine(CacheRoot, safeSession);
        Directory.CreateDirectory(sessionDir);

        var filePath = Path.Combine(sessionDir, $"{safeCallId}{extension}");
        var bytes = Encoding.UTF8.GetBytes(content);
        if (bytes.LongLength > MaxSpillBytes)
        {
            // Keep head 4 MB + tail 16 MB so errors at the tail are never dropped even at the 20 MB ceiling
            const int headCap = 4 * 1024 * 1024;
            const int tailCap = 15 * 1024 * 1024;
            var marker = Encoding.UTF8.GetBytes($"\n... [SPILL CAPPED AT 20 MB; omitted {bytes.LongLength - headCap - tailCap:N0} bytes] ...\n");
            using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.Read);
            fs.Write(bytes, 0, headCap);
            fs.Write(marker, 0, marker.Length);
            fs.Write(bytes, bytes.Length - tailCap, tailCap);
        }
        else
        {
            File.WriteAllBytes(filePath, bytes);
        }

        return filePath;
    }

    private static string BuildSpillFooter(string spillPath, string? extraSummary = null)
    {
        var sb = new StringBuilder(256);
        if (!string.IsNullOrWhiteSpace(extraSummary))
        {
            sb.AppendLine(extraSummary);
        }

        sb.AppendLine("[OUTPUT_SPILLED_TO_DISK]");
        sb.Append("path: ").AppendLine(spillPath);
        sb.Append($"hint: Use read_file(path: \"{spillPath}\", startLine: 1, lineCount: 200) to inspect full output.");
        return sb.ToString();
    }

    private static List<string> ExtractMiddleErrorLines(ReadOnlySpan<char> middle, int maxLines)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (middle.IsEmpty)
        {
            return results;
        }

        var middleText = middle.ToString().Replace("\r\n", "\n").Replace('\r', '\n');
        var totalBudget = 1_800;
        var used = 0;

        foreach (var rawLine in middleText.Split('\n'))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || !CommandErrorLineRegex.IsMatch(trimmed))
            {
                continue;
            }

            if (trimmed.Length > 220)
            {
                trimmed = string.Concat(trimmed.AsSpan(0, 217), "...");
            }

            if (!seen.Add(trimmed))
            {
                continue;
            }

            if (used + trimmed.Length + 1 > totalBudget && results.Count > 0)
            {
                break;
            }

            results.Add(trimmed);
            used += trimmed.Length + 1;

            if (results.Count >= maxLines)
            {
                break;
            }
        }

        return results;
    }

    private static string SliceHeadAtLineBoundary(string text, int maxChars)
    {
        if (text.Length <= maxChars)
        {
            return text;
        }

        var cut = text.LastIndexOf('\n', maxChars);
        if (cut >= maxChars / 2)
        {
            return text[..cut].TrimEnd('\r');
        }

        return text[..maxChars];
    }

    private static string SliceTailAtLineBoundary(string text, int maxChars)
    {
        if (text.Length <= maxChars)
        {
            return text;
        }

        var start = text.Length - maxChars;
        var nextNewline = text.IndexOf('\n', start);
        if (nextNewline >= 0 && nextNewline - start <= maxChars / 4 && nextNewline + 1 < text.Length)
        {
            return text[(nextNewline + 1)..];
        }

        return text[start..];
    }

    private static bool LooksLikeJson(string text)
    {
        var span = text.AsSpan().TrimStart();
        if (span.IsEmpty || (span[0] != '{' && span[0] != '['))
        {
            return false;
        }

        try
        {
            using var _ = JsonDocument.Parse(text);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string SanitizeSegment(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw.Trim())
        {
            if (ch == '.' || ch == '/' || ch == '\\' || Array.IndexOf(invalid, ch) >= 0)
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(ch);
            }
        }

        var cleaned = sb.ToString().Trim('_');
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }
}
