using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WorkFunny.Engine.Tools;

public sealed record RgMatch(string File, int Line, string Text, bool IsContext = false);

public sealed record RgSearchOptions(
    string? SubPath = null,
    string? Glob = null,
    bool CaseInsensitive = false,
    string OutputMode = "content",
    int ContextLines = 0,
    int MaxMatches = 100);

public sealed record RgSearchResult(
    IReadOnlyList<RgMatch> Matches,
    bool Truncated,
    bool UsedRipgrep,
    string OutputMode = "content",
    IReadOnlyDictionary<string, int>? FileCounts = null);

/// <summary>
/// Ripgrep (rg.exe) search tool with unified options (case sensitivity, glob, outputMode, contextLines) and C# fallback.
/// </summary>
public sealed class RgSearchTool
{
    private const int DefaultMaxMatches = 100;
    private const int ReadChunkBytes = 16384;
    private const int MaxCachedRegexes = 64;
    private static readonly SafePathResolver DefaultPathResolver = new(SafePathResolverOptions.CreateDefault());
    private static readonly ConcurrentDictionary<(string Pattern, bool CaseInsensitive), Regex> s_regexCache = new();

    public Task<RgSearchResult> SearchAsync(
        string workspaceRoot,
        string pattern,
        string? subPath = null,
        CancellationToken ct = default)
        => SearchAsync(workspaceRoot, pattern, new RgSearchOptions(SubPath: subPath), ct);

    public Task<RgSearchResult> SearchAsync(
        string workspaceRoot,
        string pattern,
        RgSearchOptions options,
        CancellationToken ct = default)
        => SearchInternalAsync(workspaceRoot, pattern, options, forceFallback: false, ct);

    internal async Task<RgSearchResult> SearchInternalAsync(
        string workspaceRoot,
        string pattern,
        RgSearchOptions options,
        bool forceFallback,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            throw new ArgumentException("Search pattern is required.", nameof(pattern));
        }

        ArgumentNullException.ThrowIfNull(options);

        var outputMode = NormalizeOutputMode(options.OutputMode);
        var maxMatches = Math.Clamp(options.MaxMatches, 1, 1000);
        var contextLines = Math.Clamp(options.ContextLines, 0, 20);
        var normalizedOptions = options with
        {
            OutputMode = outputMode,
            MaxMatches = maxMatches,
            ContextLines = contextLines
        };

        var root = Path.GetFullPath(workspaceRoot);
        var target = WorkspaceFileTools.ResolvePath(root, normalizedOptions.SubPath);
        if (!File.Exists(target) && !Directory.Exists(target))
        {
            if (TryResolveUniqueNestedTarget(root, normalizedOptions.SubPath, out var nestedTarget))
            {
                target = nestedTarget;
            }
            else
            {
                throw new DirectoryNotFoundException($"Search target not found: {target}");
            }
        }

        if ((File.Exists(target) || Directory.Exists(target)) && IsL0ForbiddenSearchPath(target, root))
        {
            var emptyCounts = outputMode == "count" ? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) : null;
            return new RgSearchResult([], Truncated: false, UsedRipgrep: false, outputMode, emptyCounts);
        }

        var rgPath = forceFallback ? null : FindRipgrepExecutable();
        if (rgPath is not null)
        {
            return await RunRipgrepAsync(rgPath, root, target, pattern, normalizedOptions, ct).ConfigureAwait(false);
        }

        return FallbackSearch(root, target, pattern, normalizedOptions, ct);
    }

    public static string FormatMatches(RgSearchResult result)
    {
        if (result.Matches.Count == 0 && (result.FileCounts is null || result.FileCounts.Count == 0))
        {
            return "No matches found.";
        }

        var sb = new StringBuilder();
        if (string.Equals(result.OutputMode, "files_with_matches", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var m in result.Matches)
            {
                sb.AppendLine(m.File);
            }
        }
        else if (string.Equals(result.OutputMode, "count", StringComparison.OrdinalIgnoreCase))
        {
            if (result.FileCounts is not null && result.FileCounts.Count > 0)
            {
                foreach (var kv in result.FileCounts)
                {
                    sb.AppendLine($"{kv.Key}: {kv.Value}");
                }
            }
            else
            {
                foreach (var m in result.Matches)
                {
                    sb.AppendLine($"{m.File}: {m.Text}");
                }
            }
        }
        else
        {
            foreach (var m in result.Matches)
            {
                var text = m.Text.Length > 240 ? $"{m.Text[..240]}..." : m.Text;
                sb.AppendLine(m.IsContext
                    ? $"{m.File}-{m.Line}- {text}"
                    : $"{m.File}:{m.Line}: {text}");
            }
        }

        if (result.Truncated)
        {
            sb.AppendLine($"... (truncated at {DefaultMaxMatches} or configured max matches)");
        }

        return sb.ToString().TrimEnd();
    }

    private static string ResolveRipgrepTargetArg(string root, string target)
    {
        var rel = Path.GetRelativePath(root, target);
        if (rel == ".")
        {
            return ".";
        }

        if (!Path.IsPathRooted(rel) &&
            !rel.Equals("..", StringComparison.Ordinal) &&
            !rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !rel.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
        {
            return rel.Replace('\\', '/');
        }

        return target;
    }

    private static readonly HashSet<string> s_skippedNestedLookupDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", ".hg", ".vs", ".vite", ".idea", "node_modules", "bin", "obj", "dist", "coverage", "packages"
    };

    private static bool TryResolveUniqueNestedTarget(string root, string? rawSubPath, out string resolvedTarget)
    {
        resolvedTarget = string.Empty;
        if (string.IsNullOrWhiteSpace(rawSubPath) || !Directory.Exists(root))
        {
            return false;
        }

        var trimmed = rawSubPath.Trim();
        if (Path.IsPathRooted(trimmed))
        {
            return false;
        }

        var segments = trimmed
            .Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Where(s => s != ".")
            .ToArray();
        if (segments.Length == 0 || segments.Any(s => s == ".."))
        {
            return false;
        }

        // Walk down from workspace root to find the deepest existing ancestor directory
        var ancestor = root;
        var splitIndex = 0;
        while (splitIndex < segments.Length)
        {
            var next = Path.Combine(ancestor, segments[splitIndex]);
            if (Directory.Exists(next))
            {
                ancestor = next;
                splitIndex++;
            }
            else
            {
                break;
            }
        }

        if (splitIndex >= segments.Length)
        {
            return false;
        }

        var remainingTail = Path.Combine(segments[splitIndex..]);
        var matches = new List<string>(2);
        SearchUniqueTailUnderAncestor(root, ancestor, remainingTail, currentDepth: 0, maxDepth: 2, matches);
        if (matches.Count == 1)
        {
            resolvedTarget = matches[0];
            return true;
        }

        return false;
    }

    private static void SearchUniqueTailUnderAncestor(
        string workspaceRoot,
        string currentDir,
        string remainingTail,
        int currentDepth,
        int maxDepth,
        List<string> matches)
    {
        if (currentDepth >= maxDepth || matches.Count > 1)
        {
            return;
        }

        IEnumerable<string> childDirs;
        try
        {
            childDirs = Directory.EnumerateDirectories(currentDir);
        }
        catch
        {
            return;
        }

        foreach (var childDir in childDirs)
        {
            if (matches.Count > 1)
            {
                return;
            }

            var name = Path.GetFileName(childDir);
            if (string.IsNullOrEmpty(name) ||
                name.StartsWith('.') ||
                s_skippedNestedLookupDirs.Contains(name) ||
                SafePathResolver.IsSymlinkOrJunctionPath(childDir) ||
                IsL0ForbiddenSearchPath(childDir, workspaceRoot))
            {
                continue;
            }

            var candidate = Path.GetFullPath(Path.Combine(childDir, remainingTail));
            if ((Directory.Exists(candidate) || File.Exists(candidate)) &&
                !SafePathResolver.IsSymlinkOrJunctionPath(candidate) &&
                !IsL0ForbiddenSearchPath(candidate, workspaceRoot))
            {
                matches.Add(candidate);
                if (matches.Count > 1)
                {
                    return;
                }
            }

            SearchUniqueTailUnderAncestor(workspaceRoot, childDir, remainingTail, currentDepth + 1, maxDepth, matches);
        }
    }

    private static string NormalizeOutputMode(string? outputMode)
    {
        if (string.IsNullOrWhiteSpace(outputMode))
        {
            return "content";
        }

        var normalized = outputMode.Trim().ToLowerInvariant();
        return normalized switch
        {
            "content" or "files_with_matches" or "count" => normalized,
            _ => throw new ArgumentException(
                $"Unsupported outputMode '{outputMode}'. Expected 'content', 'files_with_matches', or 'count'.",
                nameof(outputMode))
        };
    }

    private static async Task<RgSearchResult> RunRipgrepAsync(
        string rgPath,
        string root,
        string target,
        string pattern,
        RgSearchOptions options,
        CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

        var psi = new ProcessStartInfo
        {
            FileName = rgPath,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = root,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (options.OutputMode == "files_with_matches")
        {
            psi.ArgumentList.Add("--files-with-matches");
        }
        else if (options.OutputMode == "count")
        {
            psi.ArgumentList.Add("--count");
            psi.ArgumentList.Add("--with-filename");
        }
        else
        {
            psi.ArgumentList.Add("--json");
            psi.ArgumentList.Add("--max-count");
            psi.ArgumentList.Add(options.MaxMatches.ToString());
            if (options.ContextLines > 0)
            {
                psi.ArgumentList.Add("-C");
                psi.ArgumentList.Add(options.ContextLines.ToString());
            }
        }

        if (options.CaseInsensitive)
        {
            psi.ArgumentList.Add("-i");
        }
        else
        {
            psi.ArgumentList.Add("--case-sensitive");
        }

        if (!string.IsNullOrWhiteSpace(options.Glob))
        {
            psi.ArgumentList.Add("--glob");
            psi.ArgumentList.Add(options.Glob.Trim());
        }

        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(pattern);
        psi.ArgumentList.Add(ResolveRipgrepTargetArg(root, target));

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start rg.exe.");
        try { proc.StandardInput.Close(); } catch { }
        var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
        var matches = new List<RgMatch>();
        var fileCounts = options.OutputMode == "count" ? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) : null;
        var truncated = false;
        var matchHitCount = 0;
        var trailingContextRemaining = 0;

        try
        {
            while (!timeoutCts.Token.IsCancellationRequested)
            {
                var line = await proc.StandardOutput.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (options.OutputMode == "files_with_matches")
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    var rawLine = line.Trim();
                    var fullMatchPath = ResolveCandidateFullPath(root, rawLine);
                    if (IsL0ForbiddenSearchPath(fullMatchPath, root))
                    {
                        continue;
                    }

                    var rel = NormalizeRelativePath(root, rawLine);
                    matches.Add(new RgMatch(rel, 0, string.Empty));
                    if (matches.Count >= options.MaxMatches)
                    {
                        truncated = true;
                        TryKill(proc);
                        break;
                    }
                }
                else if (options.OutputMode == "count")
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    var lastColon = line.LastIndexOf(':');
                    if (lastColon <= 0)
                    {
                        continue;
                    }

                    var rawPath = line[..lastColon].Trim();
                    if (!int.TryParse(line[(lastColon + 1)..].Trim(), out var count) || count <= 0)
                    {
                        continue;
                    }

                    var fullMatchPath = ResolveCandidateFullPath(root, rawPath);
                    if (IsL0ForbiddenSearchPath(fullMatchPath, root))
                    {
                        continue;
                    }

                    var rel = NormalizeRelativePath(root, rawPath);
                    fileCounts![rel] = count;
                    matches.Add(new RgMatch(rel, 0, count.ToString()));
                    if (matches.Count >= options.MaxMatches)
                    {
                        truncated = true;
                        TryKill(proc);
                        break;
                    }
                }
                else
                {
                    if (!TryParseRgFrame(root, line, options.ContextLines > 0, out var frameType, out var match))
                    {
                        continue;
                    }

                    if (matchHitCount >= options.MaxMatches)
                    {
                        if (frameType == "context" && trailingContextRemaining > 0 && match is not null)
                        {
                            matches.Add(match);
                            trailingContextRemaining--;
                            continue;
                        }

                        truncated = true;
                        TryKill(proc);
                        break;
                    }

                    if (match is null)
                    {
                        continue;
                    }

                    matches.Add(match);
                    if (!match.IsContext)
                    {
                        matchHitCount++;
                        if (matchHitCount >= options.MaxMatches)
                        {
                            if (options.ContextLines == 0)
                            {
                                truncated = true;
                                TryKill(proc);
                                break;
                            }

                            trailingContextRemaining = options.ContextLines;
                        }
                    }
                }
            }

            if (!proc.HasExited)
            {
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }

            _ = await stderrTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(proc);
            if (ct.IsCancellationRequested)
            {
                throw;
            }
            truncated = true;
        }

        return new RgSearchResult(matches, truncated, UsedRipgrep: true, options.OutputMode, fileCounts);
    }

    private static void TryKill(Process proc)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
    }

    private static bool TryParseRgFrame(
        string root,
        string jsonLine,
        bool includeContext,
        out string frameType,
        out RgMatch? match)
    {
        frameType = string.Empty;
        match = null;
        try
        {
            using var doc = JsonDocument.Parse(jsonLine);
            var rootEl = doc.RootElement;
            if (!rootEl.TryGetProperty("type", out var typeEl))
            {
                return false;
            }

            frameType = typeEl.GetString() ?? string.Empty;
            var isContext = frameType == "context";
            if (frameType != "match" && !(includeContext && isContext))
            {
                return frameType is "begin" or "end" or "summary";
            }

            var data = rootEl.GetProperty("data");
            var rawPath = data.GetProperty("path").GetProperty("text").GetString() ?? string.Empty;
            var fullMatchPath = ResolveCandidateFullPath(root, rawPath);
            if (IsL0ForbiddenSearchPath(fullMatchPath, root))
            {
                return false;
            }

            var lineNum = data.GetProperty("line_number").GetInt32();
            var lineText = data.GetProperty("lines").GetProperty("text").GetString()?.TrimEnd('\r', '\n') ?? string.Empty;

            var rel = NormalizeRelativePath(root, rawPath);
            match = new RgMatch(rel, lineNum, lineText, IsContext: isContext);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static RgSearchResult FallbackSearch(
        string root,
        string target,
        string pattern,
        RgSearchOptions options,
        CancellationToken ct)
    {
        var regex = GetOrCompileRegex(pattern, options.CaseInsensitive);
        var matcher = GitIgnoreMatcher.Load(root);
        var globFilter = string.IsNullOrWhiteSpace(options.Glob) ? null : GlobMatcher.Compile(options.Glob);

        var matches = new List<RgMatch>();
        var fileCounts = options.OutputMode == "count" ? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) : null;
        var truncated = false;
        var matchHitCount = 0;

        IEnumerable<string> files;
        if (File.Exists(target))
        {
            files = IsL0ForbiddenSearchPath(target, root) || SafePathResolver.IsSymlinkOrJunctionPath(target)
                ? Enumerable.Empty<string>()
                : [target];
        }
        else
        {
            files = IsL0ForbiddenSearchPath(target, root)
                ? Enumerable.Empty<string>()
                : EnumerateSafeFilesWithoutFollowingJunctions(root, target, matcher, ct);
        }

        var byteBuf = ArrayPool<byte>.Shared.Rent(ReadChunkBytes);
        var chunkBuf = ArrayPool<char>.Shared.Rent(32768);
        var lineAccBuf = ArrayPool<char>.Shared.Rent(4096);
        var priorRing = options.OutputMode == "content" && options.ContextLines > 0
            ? new PriorContextRing(options.ContextLines)
            : null;

        try
        {
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();

                var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (matcher.IsIgnored(rel))
                {
                    continue;
                }

                if (globFilter is not null && !globFilter(rel))
                {
                    continue;
                }

                var info = new FileInfo(file);
                if (info.Length > 1024 * 1024)
                {
                    continue;
                }

                var prevMatchCount = matches.Count;
                var prevHitCount = matchHitCount;
                var prevTruncated = truncated;

                try
                {
                    var stopAll = SearchSingleFileStreaming(
                        file,
                        rel,
                        regex,
                        options,
                        byteBuf,
                        chunkBuf,
                        ref lineAccBuf,
                        priorRing,
                        matches,
                        fileCounts,
                        ref matchHitCount,
                        ref truncated,
                        ct);

                    if (stopAll)
                    {
                        return new RgSearchResult(matches, truncated, UsedRipgrep: false, options.OutputMode, fileCounts);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    if (matches.Count > prevMatchCount)
                    {
                        matches.RemoveRange(prevMatchCount, matches.Count - prevMatchCount);
                    }
                    matchHitCount = prevHitCount;
                    truncated = prevTruncated;
                    priorRing?.Clear();
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(byteBuf);
            ArrayPool<char>.Shared.Return(chunkBuf);
            ArrayPool<char>.Shared.Return(lineAccBuf);
            priorRing?.Dispose();
        }

        return new RgSearchResult(matches, truncated, UsedRipgrep: false, options.OutputMode, fileCounts);
    }

    private static bool SearchSingleFileStreaming(
        string file,
        string rel,
        Regex regex,
        RgSearchOptions options,
        byte[] byteBuf,
        char[] chunkBuf,
        ref char[] lineAccBuf,
        PriorContextRing? priorRing,
        List<RgMatch> matches,
        Dictionary<string, int>? fileCounts,
        ref int matchHitCount,
        ref bool truncated,
        CancellationToken ct)
    {
        using var fs = new FileStream(
            file,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1);

        var (encodingName, encoding, bomBytes) = WorkspaceFileTools.DetectEncodingFromStream(fs);
        var savedMatchCount = matches.Count;
        var savedHitCount = matchHitCount;
        var savedTruncated = truncated;

        try
        {
            fs.Position = bomBytes;
            return ScanFileWithEncoding(
                fs,
                encoding,
                rel,
                regex,
                options,
                byteBuf,
                chunkBuf,
                ref lineAccBuf,
                priorRing,
                matches,
                fileCounts,
                ref matchHitCount,
                ref truncated,
                ct);
        }
        catch (DecoderFallbackException) when (bomBytes == 0 && encodingName == "utf-8")
        {
            if (matches.Count > savedMatchCount)
            {
                matches.RemoveRange(savedMatchCount, matches.Count - savedMatchCount);
            }
            matchHitCount = savedHitCount;
            truncated = savedTruncated;
            priorRing?.Clear();

            fs.Position = 0;
            var gbk = Encoding.GetEncoding(936);
            return ScanFileWithEncoding(
                fs,
                gbk,
                rel,
                regex,
                options,
                byteBuf,
                chunkBuf,
                ref lineAccBuf,
                priorRing,
                matches,
                fileCounts,
                ref matchHitCount,
                ref truncated,
                ct);
        }
    }

    private static bool ScanFileWithEncoding(
        Stream stream,
        Encoding encoding,
        string rel,
        Regex regex,
        RgSearchOptions options,
        byte[] byteBuf,
        char[] chunkBuf,
        ref char[] lineAccBuf,
        PriorContextRing? priorRing,
        List<RgMatch> matches,
        Dictionary<string, int>? fileCounts,
        ref int matchHitCount,
        ref bool truncated,
        CancellationToken ct)
    {
        priorRing?.Clear();
        var decoder = encoding.GetDecoder();

        var lineNum = 1;
        var lineAccLen = 0;
        var pendingCr = false;
        var fileCountHits = 0;
        var lastEmittedLine = 0;
        var trailingRemaining = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var bytesRead = stream.Read(byteBuf, 0, ReadChunkBytes);
            var isEof = bytesRead == 0;
            int charsRead;
            try
            {
                charsRead = decoder.GetChars(byteBuf, 0, bytesRead, chunkBuf, 0, flush: isEof);
            }
            catch (DecoderFallbackException)
            {
                decoder.Reset();
                throw;
            }

            if (charsRead == 0)
            {
                if (isEof)
                {
                    break;
                }
                continue;
            }

            var span = chunkBuf.AsSpan(0, charsRead);
            var pos = 0;

            if (pendingCr)
            {
                pendingCr = false;
                if (span[0] == '\n')
                {
                    pos = 1;
                }
            }

            while (pos < span.Length)
            {
                var relIdx = span[pos..].IndexOfAny('\r', '\n');
                if (relIdx < 0)
                {
                    AppendToLineAcc(span[pos..], ref lineAccBuf, ref lineAccLen);
                    break;
                }

                var idx = pos + relIdx;
                ReadOnlySpan<char> lineSpan;
                if (lineAccLen == 0)
                {
                    lineSpan = span[pos..idx];
                }
                else
                {
                    AppendToLineAcc(span[pos..idx], ref lineAccBuf, ref lineAccLen);
                    lineSpan = lineAccBuf.AsSpan(0, lineAccLen);
                    lineAccLen = 0;
                }

                var outcome = ProcessScannedLine(
                    lineSpan,
                    lineNum,
                    rel,
                    regex,
                    options,
                    priorRing,
                    matches,
                    ref matchHitCount,
                    ref truncated,
                    ref fileCountHits,
                    ref lastEmittedLine,
                    ref trailingRemaining);

                if (outcome == LineOutcome.StopAll)
                {
                    return true;
                }
                if (outcome == LineOutcome.StopFile)
                {
                    return false;
                }

                lineNum++;
                if (span[idx] == '\r')
                {
                    if (idx + 1 < span.Length)
                    {
                        pos = span[idx + 1] == '\n' ? idx + 2 : idx + 1;
                    }
                    else
                    {
                        pendingCr = true;
                        pos = idx + 1;
                    }
                }
                else
                {
                    pos = idx + 1;
                }
            }

            if (isEof)
            {
                break;
            }
        }

        // Final line (or single empty line for 0-byte file)
        ReadOnlySpan<char> finalSpan = lineAccLen > 0
            ? lineAccBuf.AsSpan(0, lineAccLen)
            : ReadOnlySpan<char>.Empty;

        var finalOutcome = ProcessScannedLine(
            finalSpan,
            lineNum,
            rel,
            regex,
            options,
            priorRing,
            matches,
            ref matchHitCount,
            ref truncated,
            ref fileCountHits,
            ref lastEmittedLine,
            ref trailingRemaining);

        if (finalOutcome == LineOutcome.StopAll)
        {
            return true;
        }
        if (finalOutcome == LineOutcome.StopFile)
        {
            return false;
        }

        if (options.OutputMode == "count" && fileCountHits > 0)
        {
            fileCounts![rel] = fileCountHits;
            matches.Add(new RgMatch(rel, 0, fileCountHits.ToString()));
            if (matches.Count >= options.MaxMatches)
            {
                truncated = true;
                return true;
            }
        }

        return truncated;
    }

    private enum LineOutcome
    {
        Continue,
        StopFile,
        StopAll
    }

    private static LineOutcome ProcessScannedLine(
        ReadOnlySpan<char> lineSpan,
        int lineNum,
        string rel,
        Regex regex,
        RgSearchOptions options,
        PriorContextRing? priorRing,
        List<RgMatch> matches,
        ref int matchHitCount,
        ref bool truncated,
        ref int fileCountHits,
        ref int lastEmittedLine,
        ref int trailingRemaining)
    {
        if (options.OutputMode == "files_with_matches")
        {
            if (regex.IsMatch(lineSpan))
            {
                matches.Add(new RgMatch(rel, 0, string.Empty));
                if (matches.Count >= options.MaxMatches)
                {
                    truncated = true;
                    return LineOutcome.StopAll;
                }
                return LineOutcome.StopFile;
            }
            return LineOutcome.Continue;
        }

        if (options.OutputMode == "count")
        {
            if (regex.IsMatch(lineSpan))
            {
                fileCountHits++;
            }
            return LineOutcome.Continue;
        }

        // OutputMode == "content"
        if (options.ContextLines == 0)
        {
            if (regex.IsMatch(lineSpan))
            {
                matches.Add(new RgMatch(rel, lineNum, lineSpan.ToString(), IsContext: false));
                matchHitCount++;
                if (matchHitCount >= options.MaxMatches)
                {
                    truncated = true;
                    return LineOutcome.StopAll;
                }
            }
            return LineOutcome.Continue;
        }

        if (!truncated && regex.IsMatch(lineSpan))
        {
            priorRing!.FlushAbove(lastEmittedLine, rel, matches, ref lastEmittedLine);
            matches.Add(new RgMatch(rel, lineNum, lineSpan.ToString(), IsContext: false));
            lastEmittedLine = lineNum;
            matchHitCount++;
            trailingRemaining = options.ContextLines;
            if (matchHitCount >= options.MaxMatches)
            {
                truncated = true;
            }
            return LineOutcome.Continue;
        }

        if (trailingRemaining > 0)
        {
            if (lineNum > lastEmittedLine)
            {
                matches.Add(new RgMatch(rel, lineNum, lineSpan.ToString(), IsContext: true));
                lastEmittedLine = lineNum;
            }
            trailingRemaining--;
            if (truncated && trailingRemaining == 0)
            {
                return LineOutcome.StopAll;
            }
            return LineOutcome.Continue;
        }

        if (truncated)
        {
            return LineOutcome.StopAll;
        }

        priorRing!.Push(lineNum, lineSpan);
        return LineOutcome.Continue;
    }

    private static void AppendToLineAcc(ReadOnlySpan<char> seg, ref char[] lineAccBuf, ref int lineAccLen)
    {
        if (seg.IsEmpty)
        {
            return;
        }

        var needed = lineAccLen + seg.Length;
        if (needed > lineAccBuf.Length)
        {
            var newSize = Math.Max(lineAccBuf.Length * 2, needed);
            var nextBuf = ArrayPool<char>.Shared.Rent(newSize);
            lineAccBuf.AsSpan(0, lineAccLen).CopyTo(nextBuf);
            ArrayPool<char>.Shared.Return(lineAccBuf);
            lineAccBuf = nextBuf;
        }

        seg.CopyTo(lineAccBuf.AsSpan(lineAccLen));
        lineAccLen = needed;
    }

    private sealed class PriorContextRing : IDisposable
    {
        private readonly (int LineNum, char[] Buffer, int Length)[] _slots;
        private int _head;
        private int _count;

        public PriorContextRing(int capacity)
        {
            _slots = new (int, char[], int)[capacity];
            for (var i = 0; i < capacity; i++)
            {
                _slots[i] = (0, ArrayPool<char>.Shared.Rent(256), 0);
            }
        }

        public void Clear()
        {
            _head = 0;
            _count = 0;
        }

        public void Push(int lineNum, ReadOnlySpan<char> text)
        {
            var cap = _slots.Length;
            var writeIdx = (_head + _count) % cap;
            if (_count == cap)
            {
                _head = (_head + 1) % cap;
            }
            else
            {
                _count++;
            }

            var buf = _slots[writeIdx].Buffer;
            if (text.Length > buf.Length)
            {
                ArrayPool<char>.Shared.Return(buf);
                buf = ArrayPool<char>.Shared.Rent(text.Length);
            }

            text.CopyTo(buf);
            _slots[writeIdx] = (lineNum, buf, text.Length);
        }

        public void FlushAbove(int minExclusiveLine, string rel, List<RgMatch> matches, ref int lastEmittedLine)
        {
            var cap = _slots.Length;
            for (var i = 0; i < _count; i++)
            {
                var idx = (_head + i) % cap;
                var slot = _slots[idx];
                if (slot.LineNum > minExclusiveLine)
                {
                    matches.Add(new RgMatch(rel, slot.LineNum, new string(slot.Buffer, 0, slot.Length), IsContext: true));
                    lastEmittedLine = slot.LineNum;
                }
            }
            Clear();
        }

        public void Dispose()
        {
            for (var i = 0; i < _slots.Length; i++)
            {
                if (_slots[i].Buffer.Length > 0)
                {
                    ArrayPool<char>.Shared.Return(_slots[i].Buffer);
                    _slots[i] = (0, [], 0);
                }
            }
        }
    }

    private static IEnumerable<string> EnumerateSafeFilesWithoutFollowingJunctions(
        string root,
        string startDir,
        GitIgnoreMatcher matcher,
        CancellationToken ct)
    {
        if (SafePathResolver.IsSymlinkOrJunctionPath(startDir))
        {
            yield break;
        }

        var stack = new Stack<string>();
        stack.Push(startDir);

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var currentDir = stack.Pop();

            IEnumerable<string> subFiles;
            try
            {
                subFiles = Directory.EnumerateFiles(currentDir);
            }
            catch
            {
                continue;
            }

            foreach (var file in subFiles)
            {
                ct.ThrowIfCancellationRequested();
                if (SafePathResolver.IsSymlinkOrJunctionPath(file) || DefaultPathResolver.TryGetL0ForbiddenReason(file, out _))
                {
                    continue;
                }

                yield return file;
            }

            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(currentDir);
            }
            catch
            {
                continue;
            }

            foreach (var subDir in subDirs)
            {
                ct.ThrowIfCancellationRequested();
                if (SafePathResolver.IsSymlinkOrJunctionPath(subDir) ||
                    DefaultPathResolver.TryGetL0ForbiddenReason(subDir, out _))
                {
                    continue;
                }

                var relDir = Path.GetRelativePath(root, subDir).Replace('\\', '/');
                if (matcher.IsIgnored(relDir))
                {
                    continue;
                }

                stack.Push(subDir);
            }
        }
    }

    private static string ResolveCandidateFullPath(string root, string rawPath)
    {
        var trimmed = rawPath.Trim();
        return Path.IsPathRooted(trimmed)
            ? Path.GetFullPath(trimmed)
            : Path.GetFullPath(Path.Combine(root, trimmed));
    }

    private static Regex GetOrCompileRegex(string pattern, bool caseInsensitive)
    {
        var key = (pattern, caseInsensitive);
        if (s_regexCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        if (s_regexCache.Count >= MaxCachedRegexes)
        {
            s_regexCache.Clear();
        }

        var regexOptions = RegexOptions.Compiled | (caseInsensitive ? RegexOptions.IgnoreCase : RegexOptions.None);
        var compiled = new Regex(pattern, regexOptions);
        s_regexCache.TryAdd(key, compiled);
        return compiled;
    }

    private static bool IsL0ForbiddenSearchPath(string fullPath, string root)
        => DefaultPathResolver.TryGetL0ForbiddenReason(fullPath, out _) ||
           DefaultPathResolver.ResolveAndClassify(fullPath, root).IsL0Forbidden;

    private static string NormalizeRelativePath(string root, string rawPath)
    {
        var trimmed = rawPath.Trim();
        var normalized = Path.IsPathRooted(trimmed)
            ? Path.GetRelativePath(root, trimmed).Replace('\\', '/')
            : trimmed.Replace('\\', '/');

        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized;
    }

    private static string? FindRipgrepExecutable()
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "tools", "rg.exe"),
            Path.Combine(AppContext.BaseDirectory, "rg.exe"),
            Path.Combine(Directory.GetCurrentDirectory(), "desktop", "tools", "rg.exe"),
            Path.Combine(Directory.GetCurrentDirectory(), "tools", "rg.exe")
        };

        foreach (var startDir in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(startDir);
            for (var depth = 0; depth < 7 && dir is not null; depth++, dir = dir.Parent)
            {
                candidates.Add(Path.Combine(dir.FullName, "tools", "rg.exe"));
                candidates.Add(Path.Combine(dir.FullName, "desktop", "tools", "rg.exe"));
            }
        }

        foreach (var c in candidates)
        {
            if (File.Exists(c))
            {
                return c;
            }
        }

        return null;
    }
}

internal static class GlobMatcher
{
    public static Func<string, bool> Compile(string glob)
    {
        var raw = glob.Trim().Replace('\\', '/');
        var negated = false;
        if (raw.StartsWith('!'))
        {
            negated = true;
            raw = raw[1..].Trim();
        }

        if (raw.StartsWith("./", StringComparison.Ordinal))
        {
            raw = raw[2..];
        }

        raw = raw.TrimStart('/');
        if (string.IsNullOrEmpty(raw))
        {
            return _ => !negated;
        }

        var hasSlash = raw.Contains('/');
        var regexPattern = ConvertGlobToRegex(raw);
        var regexOptions = OperatingSystem.IsWindows()
            ? RegexOptions.IgnoreCase | RegexOptions.Compiled
            : RegexOptions.Compiled;
        var regex = new Regex($"^{regexPattern}$", regexOptions);

        return relativePath =>
        {
            var norm = relativePath.Replace('\\', '/').TrimStart('/');
            var candidate = hasSlash ? norm : Path.GetFileName(norm);
            var matched = regex.IsMatch(candidate);
            return negated ? !matched : matched;
        };
    }

    private static string ConvertGlobToRegex(string glob)
    {
        var sb = new StringBuilder();
        var i = 0;
        while (i < glob.Length)
        {
            if (i + 2 < glob.Length && glob[i] == '*' && glob[i + 1] == '*' && glob[i + 2] == '/')
            {
                sb.Append("(?:.*/)?");
                i += 3;
                continue;
            }

            if (i + 1 < glob.Length && glob[i] == '*' && glob[i + 1] == '*')
            {
                sb.Append(".*");
                i += 2;
                continue;
            }

            var ch = glob[i];
            switch (ch)
            {
                case '*':
                    sb.Append("[^/]*");
                    i++;
                    break;
                case '?':
                    sb.Append("[^/]");
                    i++;
                    break;
                case '{':
                {
                    var closeIdx = glob.IndexOf('}', i + 1);
                    if (closeIdx > i + 1)
                    {
                        var inner = glob.Substring(i + 1, closeIdx - i - 1);
                        var parts = inner.Split(',');
                        sb.Append("(?:");
                        for (var p = 0; p < parts.Length; p++)
                        {
                            if (p > 0)
                            {
                                sb.Append('|');
                            }
                            sb.Append(ConvertGlobToRegex(parts[p]));
                        }
                        sb.Append(')');
                        i = closeIdx + 1;
                    }
                    else
                    {
                        sb.Append(Regex.Escape("{"));
                        i++;
                    }
                    break;
                }
                default:
                    sb.Append(Regex.Escape(ch.ToString()));
                    i++;
                    break;
            }
        }

        return sb.ToString();
    }
}
