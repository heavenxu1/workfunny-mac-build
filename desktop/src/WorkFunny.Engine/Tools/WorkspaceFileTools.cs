using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Office;
using WorkFunny.Engine.Storage;

namespace WorkFunny.Engine.Tools;

internal readonly record struct FileReadStamp(long LastWriteTimeUtcTicks, long Length);

internal sealed class FileReadStateTracker
{
    private readonly ConcurrentDictionary<string, FileReadStamp> _stamps = new(StringComparer.Ordinal);

    public void RecordRead(string sessionId, string fullPath)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        var info = new FileInfo(fullPath);
        if (!info.Exists)
        {
            return;
        }

        var key = BuildKey(sessionId, fullPath);
        _stamps[key] = new FileReadStamp(info.LastWriteTimeUtc.Ticks, info.Length);
    }

    public bool TryGetStamp(string sessionId, string fullPath, out FileReadStamp stamp)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            stamp = default;
            return false;
        }

        return _stamps.TryGetValue(BuildKey(sessionId, fullPath), out stamp);
    }

    public void ClearSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        var prefix = $"{sessionId.Trim()}\n";
        foreach (var key in _stamps.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal))
            {
                _stamps.TryRemove(key, out _);
            }
        }
    }

    private static string BuildKey(string sessionId, string fullPath)
    {
        var normPath = Path.GetFullPath(fullPath);
        if (OperatingSystem.IsWindows())
        {
            normPath = normPath.ToUpperInvariant();
        }

        return $"{sessionId.Trim()}\n{normPath}";
    }
}

/// <summary>
/// Built-in workspace file tools: list_dir, find_files, read_file (UTF-8/UTF-16/GBK), write_file, edit_file, multi_edit_file, undo, snapshots.
/// </summary>
public sealed class WorkspaceFileTools
{
    private static readonly UTF8Encoding s_utf8Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UTF8Encoding s_utf8Lenient = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private readonly ConcurrentDictionary<string, byte[]?> _undoSnapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly FileReadStateTracker _readTracker = new();
    private readonly AppDatabase? _db;
    private readonly SafePathResolver _pathResolver;
    private readonly FileMutationLockRegistry _lockRegistry;

    public WorkspaceFileTools(
        AppDatabase? db = null,
        SafePathResolver? pathResolver = null,
        FileMutationLockRegistry? lockRegistry = null)
    {
        _db = db;
        _pathResolver = pathResolver ?? new SafePathResolver();
        _lockRegistry = lockRegistry ?? FileMutationLockRegistry.Shared;
    }

    internal FileMutationLockRegistry LockRegistry => _lockRegistry;

    internal SafePathResolver PathResolver => _pathResolver;

    static WorkspaceFileTools()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static string ResolvePath(string workspaceRoot, string? path)
    {
        var root = Path.GetFullPath(workspaceRoot);
        if (string.IsNullOrWhiteSpace(path))
        {
            return root;
        }

        var trimmed = path.Trim();
        if (trimmed is "." or "./" or ".\\" or "/" or "\\")
        {
            return root;
        }

        // On Windows, Path.IsPathRooted("/src") returns true and resolves to drive root (e.g. D:\src).
        // Treat leading slash without drive letter (and not UNC \\server) as workspace-relative.
        var isWindowsDriveRooted = trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':';
        var isUnc = trimmed.StartsWith(@"\\", StringComparison.Ordinal);
        if (!isWindowsDriveRooted && !isUnc && (trimmed.StartsWith('/') || trimmed.StartsWith('\\')))
        {
            trimmed = trimmed.TrimStart('/', '\\');
            return string.IsNullOrEmpty(trimmed) ? root : Path.GetFullPath(Path.Combine(root, trimmed));
        }

        return Path.IsPathRooted(trimmed)
            ? Path.GetFullPath(trimmed)
            : Path.GetFullPath(Path.Combine(root, trimmed));
    }

    public FsListDirResult ListDir(string workspaceRoot, string? path = null)
    {
        var root = Path.GetFullPath(workspaceRoot);
        var targetDir = ResolvePath(root, path);
        if (!Directory.Exists(targetDir))
        {
            throw new DirectoryNotFoundException($"Directory not found: {targetDir}");
        }

        var matcher = GitIgnoreMatcher.Load(root);
        var entries = new List<FsEntryDto>();

        foreach (var entryPath in Directory.EnumerateFileSystemEntries(targetDir))
        {
            var rel = Path.GetRelativePath(root, entryPath).Replace('\\', '/');
            if (matcher.IsIgnored(rel))
            {
                continue;
            }

            var resolved = _pathResolver.ResolveAndClassify(entryPath, root);
            if (resolved.IsL0Forbidden || resolved.IsUnresolvableReparsePoint || resolved.Zone != PathZone.L1Workspace)
            {
                continue;
            }

            var isDir = Directory.Exists(entryPath);
            var name = Path.GetFileName(entryPath);
            if (isDir)
            {
                entries.Add(new FsEntryDto(name, rel, entryPath, true));
            }
            else
            {
                var info = new FileInfo(entryPath);
                entries.Add(new FsEntryDto(name, rel, entryPath, false, info.Length, info.LastWriteTimeUtc));
            }
        }

        var sorted = entries
            .OrderByDescending(e => e.IsDirectory)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new FsListDirResult(root, targetDir, sorted);
    }

    public FsFindFilesResult FindFiles(string workspaceRoot, string? query = null, int maxResults = 200)
    {
        var root = Path.GetFullPath(workspaceRoot);
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException($"Workspace not found: {root}");
        }

        var matcher = GitIgnoreMatcher.Load(root);
        var matched = new List<(string RelPath, long LastWriteTicks)>();
        var limit = Math.Clamp(maxResults, 1, 1000);
        var q = query?.Trim();
        var hasWildcards = !string.IsNullOrEmpty(q) && (q.Contains('*') || q.Contains('?'));
        var globFilter = hasWildcards ? GlobMatcher.Compile(q!) : null;
        var substringQuery = !hasWildcards && !string.IsNullOrEmpty(q) ? q!.Replace('\\', '/') : null;

        var visitedDirs = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var file in EnumerateFilesFiltered(root, root, matcher, visitedDirs))
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            var isMatch = globFilter is not null
                ? globFilter(rel)
                : string.IsNullOrEmpty(substringQuery) || rel.Contains(substringQuery, StringComparison.OrdinalIgnoreCase);

            if (!isMatch)
            {
                continue;
            }

            long mtimeTicks;
            try
            {
                mtimeTicks = File.GetLastWriteTimeUtc(file).Ticks;
            }
            catch
            {
                mtimeTicks = 0;
            }

            matched.Add((rel, mtimeTicks));
        }

        matched.Sort(static (a, b) =>
        {
            var cmp = b.LastWriteTicks.CompareTo(a.LastWriteTicks);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.RelPath, b.RelPath);
        });

        var totalMatched = matched.Count;
        var truncated = totalMatched > limit;
        var files = matched.Take(limit).Select(m => m.RelPath).ToList();

        return new FsFindFilesResult(files, totalMatched, truncated);
    }

    public FsReadFileResult ReadFile(
        string workspaceRoot,
        string path,
        int startLine = 1,
        int lineCount = 300,
        string? sessionId = null)
    {
        var root = Path.GetFullPath(workspaceRoot);
        var fullPath = ResolvePath(root, path);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"File not found: {fullPath}", fullPath);
        }

        var start = Math.Max(1, startLine);
        var count = Math.Clamp(lineCount, 1, 2000);

        string content;
        string encodingName;
        string language;
        int end;
        int totalLines;

        if (OfficeEngine.IsOfficeFile(fullPath))
        {
            var text = new OfficeEngine().ReadAsMarkdown(fullPath);
            encodingName = "office-markdown";
            language = "markdown";
            SliceLinesFromSpan(text.AsSpan(), start, count, out content, out end, out totalLines);
        }
        else
        {
            (content, encodingName, end, totalLines) = StreamReadLineSlice(fullPath, start, count);
            language = InferLanguage(fullPath);
        }

        var truncated = end < totalLines;
        var rel = Path.GetRelativePath(root, fullPath).Replace('\\', '/');

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            _readTracker.RecordRead(sessionId, fullPath);
        }

        return new FsReadFileResult(
            fullPath,
            rel,
            content,
            encodingName,
            start,
            end,
            totalLines,
            truncated,
            language);
    }

    internal bool TryReadFileBytesSafe(
        string? workspaceRoot,
        string fullPath,
        long maxBytes,
        out byte[] bytes,
        out bool tooLarge,
        out bool exists,
        out string canonicalPath,
        bool allowGrantedExternal = false)
    {
        var resolved = _pathResolver.ResolveAndClassify(fullPath, workspaceRoot);
        if (resolved.IsL0Forbidden ||
            resolved.IsUnresolvableReparsePoint ||
            resolved.Zone == PathZone.L0Forbidden ||
            string.IsNullOrWhiteSpace(resolved.CanonicalPath))
        {
            throw new UnauthorizedAccessException(
                resolved.ForbiddenReason ?? $"Access to '{fullPath}' is blocked.");
        }

        if (!allowGrantedExternal && resolved.Zone != PathZone.L1Workspace)
        {
            throw new UnauthorizedAccessException(
                $"Path '{resolved.CanonicalPath}' is outside the active workspace ({resolved.Zone}).");
        }

        canonicalPath = resolved.CanonicalPath;

        using var _ = _lockRegistry.Acquire(canonicalPath);
        if (!File.Exists(canonicalPath))
        {
            bytes = [];
            tooLarge = false;
            exists = false;
            return false;
        }

        exists = true;
        var info = new FileInfo(canonicalPath);
        if (info.Length > maxBytes)
        {
            bytes = [];
            tooLarge = true;
            return false;
        }

        tooLarge = false;
        using var fs = new FileStream(canonicalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var len = (int)fs.Length;
        bytes = new byte[len];
        var totalRead = 0;
        while (totalRead < len)
        {
            var n = fs.Read(bytes, totalRead, len - totalRead);
            if (n == 0)
            {
                break;
            }
            totalRead += n;
        }

        if (totalRead != len)
        {
            Array.Resize(ref bytes, totalRead);
        }
        return true;
    }

    private static (string Content, string EncodingName, int EndLine, int TotalLines) StreamReadLineSlice(
        string fullPath,
        int start,
        int count)
    {
        using var fs = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 16384);

        var (encodingName, encoding, bomBytes) = DetectEncodingFromStream(fs);
        try
        {
            fs.Position = bomBytes;
            var (content, end, totalLines) = ReadSliceWithEncoding(fs, encoding, start, count);
            return (content, encodingName, end, totalLines);
        }
        catch (DecoderFallbackException) when (bomBytes == 0 && encodingName == "utf-8")
        {
            fs.Position = 0;
            var gbk = Encoding.GetEncoding(936);
            var (content, end, totalLines) = ReadSliceWithEncoding(fs, gbk, start, count);
            return (content, "gbk", end, totalLines);
        }
    }

    internal static (string EncodingName, Encoding Encoding, int BomBytes) DetectEncodingFromStream(Stream stream)
    {
        Span<byte> bom = stackalloc byte[3];
        var read = 0;
        while (read < 3)
        {
            var n = stream.Read(bom[read..]);
            if (n == 0)
            {
                break;
            }
            read += n;
        }

        if (read >= 3 && bom[0] == 0xEF && bom[1] == 0xBB && bom[2] == 0xBF)
        {
            return ("utf-8-bom", s_utf8Lenient, 3);
        }

        if (read >= 2 && bom[0] == 0xFF && bom[1] == 0xFE)
        {
            return ("utf-16le", Encoding.Unicode, 2);
        }

        if (read >= 2 && bom[0] == 0xFE && bom[1] == 0xFF)
        {
            return ("utf-16be", Encoding.BigEndianUnicode, 2);
        }

        return ("utf-8", s_utf8Strict, 0);
    }

    private static (string Content, int EndLine, int TotalLines) ReadSliceWithEncoding(
        Stream stream,
        Encoding encoding,
        int start,
        int count)
    {
        using var reader = new StreamReader(
            stream,
            encoding,
            detectEncodingFromByteOrderMarks: false,
            bufferSize: 16384,
            leaveOpen: true);

        var buf = ArrayPool<char>.Shared.Rent(16384);
        try
        {
            var sliceEnd = (long)start + count - 1;
            var totalLines = 1;
            var linesCollected = 0;
            var lastLineStarted = 0;
            var pendingCr = false;
            var sb = new StringBuilder();

            int charsRead;
            while ((charsRead = reader.Read(buf, 0, buf.Length)) > 0)
            {
                var span = buf.AsSpan(0, charsRead);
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
                    var rel = span[pos..].IndexOfAny('\r', '\n');
                    if (rel < 0)
                    {
                        if (totalLines >= start && totalLines <= sliceEnd)
                        {
                            AppendSegment(
                                span[pos..],
                                totalLines,
                                start,
                                sliceEnd,
                                sb,
                                ref linesCollected,
                                ref lastLineStarted);
                        }
                        break;
                    }

                    var idx = pos + rel;
                    if (totalLines >= start && totalLines <= sliceEnd)
                    {
                        AppendSegment(
                            span[pos..idx],
                            totalLines,
                            start,
                            sliceEnd,
                            sb,
                            ref linesCollected,
                            ref lastLineStarted);
                    }

                    totalLines++;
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
            }

            if (totalLines >= start && totalLines <= sliceEnd)
            {
                AppendSegment(
                    ReadOnlySpan<char>.Empty,
                    totalLines,
                    start,
                    sliceEnd,
                    sb,
                    ref linesCollected,
                    ref lastLineStarted);
            }

            var endLine = linesCollected == 0 ? start - 1 : start + linesCollected - 1;
            return (sb.ToString(), endLine, totalLines);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buf);
        }
    }

    private static void SliceLinesFromSpan(
        ReadOnlySpan<char> span,
        int start,
        int count,
        out string content,
        out int endLine,
        out int totalLines)
    {
        var sliceEnd = (long)start + count - 1;
        totalLines = 1;
        var linesCollected = 0;
        var lastLineStarted = 0;
        var sb = new StringBuilder();
        var pos = 0;

        while (pos < span.Length)
        {
            var rel = span[pos..].IndexOfAny('\r', '\n');
            if (rel < 0)
            {
                if (totalLines >= start && totalLines <= sliceEnd)
                {
                    AppendSegment(
                        span[pos..],
                        totalLines,
                        start,
                        sliceEnd,
                        sb,
                        ref linesCollected,
                        ref lastLineStarted);
                }
                pos = span.Length;
                break;
            }

            var idx = pos + rel;
            if (totalLines >= start && totalLines <= sliceEnd)
            {
                AppendSegment(
                    span[pos..idx],
                    totalLines,
                    start,
                    sliceEnd,
                    sb,
                    ref linesCollected,
                    ref lastLineStarted);
            }

            totalLines++;
            if (span[idx] == '\r' && idx + 1 < span.Length && span[idx + 1] == '\n')
            {
                pos = idx + 2;
            }
            else
            {
                pos = idx + 1;
            }
        }

        if (totalLines >= start && totalLines <= sliceEnd)
        {
            AppendSegment(
                ReadOnlySpan<char>.Empty,
                totalLines,
                start,
                sliceEnd,
                sb,
                ref linesCollected,
                ref lastLineStarted);
        }

        endLine = linesCollected == 0 ? start - 1 : start + linesCollected - 1;
        content = sb.ToString();
    }

    private static void AppendSegment(
        ReadOnlySpan<char> segment,
        int lineNum,
        int start,
        long sliceEnd,
        StringBuilder sb,
        ref int linesCollected,
        ref int lastLineStarted)
    {
        if (lineNum < start || lineNum > sliceEnd)
        {
            return;
        }

        if (lastLineStarted != lineNum)
        {
            if (linesCollected > 0)
            {
                sb.Append('\n');
            }
            linesCollected++;
            lastLineStarted = lineNum;
        }

        if (!segment.IsEmpty)
        {
            sb.Append(segment);
        }
    }

    internal static string InferLanguage(string fullPath)
        => Path.GetExtension(fullPath).ToLowerInvariant() switch
        {
            ".ts" or ".mts" or ".cts" => "typescript",
            ".tsx" => "typescriptreact",
            ".js" or ".mjs" or ".cjs" => "javascript",
            ".jsx" => "javascriptreact",
            ".cs" => "csharp",
            ".vue" => "vue",
            ".json" or ".jsonc" => "json",
            ".md" or ".markdown" => "markdown",
            ".html" or ".htm" => "html",
            ".css" => "css",
            ".scss" => "scss",
            ".less" => "less",
            ".xml" or ".xaml" or ".csproj" or ".props" or ".targets" or ".sln" => "xml",
            ".yaml" or ".yml" => "yaml",
            ".py" => "python",
            ".ps1" or ".psm1" => "powershell",
            ".sh" or ".bash" => "shellscript",
            ".sql" => "sql",
            ".rs" => "rust",
            ".go" => "go",
            ".java" => "java",
            ".cpp" or ".cc" or ".cxx" or ".hpp" or ".h" => "cpp",
            ".c" => "c",
            _ => "plaintext"
        };

    public static string FormatNumberedLines(FsReadFileResult result)
    {
        if (string.IsNullOrEmpty(result.Content) && result.EndLine < result.StartLine)
        {
            return "(empty file)";
        }

        var lines = result.Content.Split('\n');
        var sb = new StringBuilder();
        for (var i = 0; i < lines.Length; i++)
        {
            sb.Append(result.StartLine + i).Append(": ").AppendLine(lines[i]);
        }

        if (result.Truncated)
        {
            sb.AppendLine($"... (showing lines {result.StartLine}-{result.EndLine} of {result.TotalLines})");
        }

        return sb.ToString().TrimEnd();
    }

    public FsSaveFileResult WriteFile(string workspaceRoot, string path, string content, string? sessionId = null)
    {
        var root = Path.GetFullPath(workspaceRoot);
        var fullPath = ResolvePath(root, path);
        var rel = Path.GetRelativePath(root, fullPath).Replace('\\', '/');

        using var _ = _lockRegistry.Acquire(fullPath);

        var existed = File.Exists(fullPath);
        if (existed && !string.IsNullOrWhiteSpace(sessionId))
        {
            ValidateReadState(sessionId, fullPath, path);
        }

        string oldText;
        byte[]? oldBytes = null;
        if (existed)
        {
            oldBytes = File.ReadAllBytes(fullPath);
            oldText = DecodeText(oldBytes).Text;
            _undoSnapshots[fullPath] = oldBytes;
        }
        else
        {
            oldText = string.Empty;
            _undoSnapshots[fullPath] = null;
        }

        var snapshotId = _db?.SaveFileSnapshot(root, fullPath, rel, "write_file", existed, oldBytes);
        WriteBytesAtomically(fullPath, EncodeTextWithPreamble(content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)));

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            _readTracker.RecordRead(sessionId, fullPath);
        }

        var diff = UnifiedDiff.Generate(rel, oldText, content);
        return new FsSaveFileResult(fullPath, rel, diff, true, snapshotId);
    }

    public FsSaveFileResult EditFile(
        string workspaceRoot,
        string path,
        string oldText,
        string newText,
        bool replaceAll = false,
        string? sessionId = null)
    {
        var root = Path.GetFullPath(workspaceRoot);
        var fullPath = ResolvePath(root, path);
        using var _ = _lockRegistry.Acquire(fullPath);
        if (!File.Exists(fullPath))
        {
            throw new ToolExecutionException(
                ToolErrorCode.FILE_NOT_FOUND,
                retryable: true,
                summary: $"File not found: '{path}'.",
                diagnostics: BuildSimilarFilesDiagnostics(fullPath),
                nextAction: "Verify the file path with find_files or list_dir, or use write_file to create a new file.");
        }

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            ValidateReadState(sessionId, fullPath, path);
        }

        var oldBytes = File.ReadAllBytes(fullPath);
        var (currentText, encodingName) = DecodeText(oldBytes);
        var dominantNewline = DetectLineEnding(currentText);
        var normCurrent = currentText.Replace("\r\n", "\n");

        var updatedNorm = ApplyHunk(normCurrent, oldText, newText, replaceAll, path, hunkIndex: null);

        _undoSnapshots[fullPath] = oldBytes;
        var rel = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
        var snapshotId = _db?.SaveFileSnapshot(root, fullPath, rel, "edit_file", true, oldBytes);

        var finalContent = dominantNewline == "\r\n"
            ? updatedNorm.Replace("\n", "\r\n")
            : updatedNorm;
        WriteBytesAtomically(fullPath, EncodeTextWithPreamble(finalContent, GetWriteEncoding(encodingName)));

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            _readTracker.RecordRead(sessionId, fullPath);
        }

        var diff = UnifiedDiff.Generate(rel, normCurrent, updatedNorm);
        return new FsSaveFileResult(fullPath, rel, diff, true, snapshotId);
    }

    public FsSaveFileResult MultiEditFile(
        string workspaceRoot,
        string path,
        IReadOnlyList<FileEditHunk> edits,
        string? sessionId = null)
    {
        if (edits is null || edits.Count == 0)
        {
            throw new ToolExecutionException(
                ToolErrorCode.SCHEMA_VALIDATION,
                retryable: true,
                summary: "multi_edit_file requires at least one FileEditHunk.",
                nextAction: "Provide a non-empty list of edit hunks with oldText and newText.");
        }

        var root = Path.GetFullPath(workspaceRoot);
        var fullPath = ResolvePath(root, path);
        using var _ = _lockRegistry.Acquire(fullPath);
        if (!File.Exists(fullPath))
        {
            throw new ToolExecutionException(
                ToolErrorCode.FILE_NOT_FOUND,
                retryable: true,
                summary: $"File not found: '{path}'.",
                diagnostics: BuildSimilarFilesDiagnostics(fullPath),
                nextAction: "Verify the file path with find_files or list_dir.");
        }

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            ValidateReadState(sessionId, fullPath, path);
        }

        var oldBytes = File.ReadAllBytes(fullPath);
        var (currentText, encodingName) = DecodeText(oldBytes);
        var dominantNewline = DetectLineEnding(currentText);
        var originalNorm = currentText.Replace("\r\n", "\n");
        var workingNorm = originalNorm;

        // Apply all hunks strictly in-memory first for atomic transaction semantics.
        for (var i = 0; i < edits.Count; i++)
        {
            var hunk = edits[i];
            workingNorm = ApplyHunk(workingNorm, hunk.OldText, hunk.NewText, hunk.ReplaceAll, path, hunkIndex: i);
        }

        _undoSnapshots[fullPath] = oldBytes;
        var rel = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
        var snapshotId = _db?.SaveFileSnapshot(root, fullPath, rel, "multi_edit_file", true, oldBytes);

        var finalContent = dominantNewline == "\r\n"
            ? workingNorm.Replace("\n", "\r\n")
            : workingNorm;
        WriteBytesAtomically(fullPath, EncodeTextWithPreamble(finalContent, GetWriteEncoding(encodingName)));

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            _readTracker.RecordRead(sessionId, fullPath);
        }

        var diff = UnifiedDiff.Generate(rel, originalNorm, workingNorm);
        return new FsSaveFileResult(fullPath, rel, diff, true, snapshotId);
    }

    public string? CaptureSnapshotBeforeModify(string workspaceRoot, string fullPath, string toolName)
    {
        if (_db is null)
        {
            return null;
        }

        var root = Path.GetFullPath(workspaceRoot);
        var resolved = Path.GetFullPath(fullPath);
        var rel = Path.GetRelativePath(root, resolved).Replace('\\', '/');
        var existed = File.Exists(resolved);
        var bytes = existed ? File.ReadAllBytes(resolved) : null;
        return _db.SaveFileSnapshot(root, resolved, rel, toolName, existed, bytes);
    }

    internal string? GetSnapshotFilePath(string snapshotId)
        => string.IsNullOrWhiteSpace(snapshotId) ? null : _db?.GetFileSnapshot(snapshotId)?.FilePath;

    public FsUndoSnapshotResultDto UndoSnapshot(string snapshotId)
    {
        if (_db is null)
        {
            throw new InvalidOperationException("Snapshot storage is not configured.");
        }

        var snap = _db.GetFileSnapshot(snapshotId)
            ?? throw new KeyNotFoundException($"Snapshot '{snapshotId}' not found.");

        using var _ = _lockRegistry.Acquire(snap.FilePath);

        if (snap.Undone)
        {
            return new FsUndoSnapshotResultDto(snapshotId, snap.FilePath, snap.RelativePath, false, "该修改快照已被撤销。");
        }

        if (!snap.Existed)
        {
            if (File.Exists(snap.FilePath))
            {
                File.Delete(snap.FilePath);
            }
            _db.MarkSnapshotUndone(snapshotId);
            return new FsUndoSnapshotResultDto(snapshotId, snap.FilePath, snap.RelativePath, true, $"已删除新建文件 {snap.RelativePath}。");
        }

        WriteBytesAtomically(snap.FilePath, snap.OriginalBytes ?? []);
        _db.MarkSnapshotUndone(snapshotId);
        return new FsUndoSnapshotResultDto(snapshotId, snap.FilePath, snap.RelativePath, true, $"已还原 {snap.RelativePath} 至修改前状态。");
    }

    public FsUndoResult Undo(string workspaceRoot, string path)
    {
        var root = Path.GetFullPath(workspaceRoot);
        var fullPath = ResolvePath(root, path);

        using var _ = _lockRegistry.Acquire(fullPath);

        if (!_undoSnapshots.TryRemove(fullPath, out var previousBytes))
        {
            return new FsUndoResult(fullPath, false, "No undo snapshot available for this file.");
        }

        if (previousBytes is null)
        {
            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }
            return new FsUndoResult(fullPath, true, "Deleted newly created file.");
        }

        WriteBytesAtomically(fullPath, previousBytes);
        return new FsUndoResult(fullPath, true, "Restored previous file content.");
    }

    private static byte[] EncodeTextWithPreamble(string content, Encoding encoding)
    {
        var preamble = encoding.GetPreamble();
        var body = encoding.GetBytes(content);
        if (preamble.Length == 0)
        {
            return body;
        }

        var result = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, result, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, result, preamble.Length, body.Length);
        return result;
    }

    private static void WriteBytesAtomically(string fullPath, byte[] bytes)
    {
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var fileName = Path.GetFileName(fullPath);
        var tmpPath = Path.Combine(
            string.IsNullOrEmpty(dir) ? "." : dir,
            $".{fileName}.{Guid.NewGuid():N}.tmp");

        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            const int maxAttempts = 4;
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    if (File.Exists(fullPath))
                    {
                        File.Replace(tmpPath, fullPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                    }
                    else
                    {
                        File.Move(tmpPath, fullPath, overwrite: true);
                    }
                    break;
                }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < maxAttempts - 1)
                {
                    Thread.Sleep(15 * (1 << attempt));
                }
            }
        }
        finally
        {
            try
            {
                if (File.Exists(tmpPath))
                {
                    File.Delete(tmpPath);
                }
            }
            catch
            {
                // Best-effort cleanup of temp file.
            }
        }
    }

    internal void ClearSessionReadState(string sessionId) => _readTracker.ClearSession(sessionId);

    private void ValidateReadState(string sessionId, string fullPath, string displayPath)
    {
        if (!_readTracker.TryGetStamp(sessionId, fullPath, out var stamp))
        {
            throw new ToolExecutionException(
                ToolErrorCode.READ_BEFORE_EDIT_REQUIRED,
                retryable: true,
                summary: $"File '{displayPath}' must be read before editing in session '{sessionId}'.",
                nextAction: $"Call read_file on '{displayPath}' first to inspect its latest contents before editing.");
        }

        var info = new FileInfo(fullPath);
        if (!info.Exists)
        {
            throw new ToolExecutionException(
                ToolErrorCode.FILE_NOT_FOUND,
                retryable: true,
                summary: $"File not found: '{displayPath}'.",
                diagnostics: BuildSimilarFilesDiagnostics(fullPath),
                nextAction: "Verify the file path with find_files or list_dir.");
        }

        if (info.LastWriteTimeUtc.Ticks != stamp.LastWriteTimeUtcTicks || info.Length != stamp.Length)
        {
            throw new ToolExecutionException(
                ToolErrorCode.STALE_FILE_MTIME,
                retryable: true,
                summary: $"File '{displayPath}' was modified externally since it was last read.",
                diagnostics: $"Recorded mtime: {new DateTime(stamp.LastWriteTimeUtcTicks, DateTimeKind.Utc):O} (bytes={stamp.Length}); current mtime: {info.LastWriteTimeUtc:O} (bytes={info.Length}).",
                nextAction: $"Re-read '{displayPath}' with read_file to refresh its contents and timestamp before editing.");
        }
    }

    private static string ApplyHunk(
        string normCurrent,
        string oldText,
        string newText,
        bool replaceAll,
        string displayPath,
        int? hunkIndex)
    {
        var hunkLabel = hunkIndex.HasValue ? $" (hunk #{hunkIndex.Value + 1})" : string.Empty;
        if (string.IsNullOrEmpty(oldText))
        {
            throw new ToolExecutionException(
                ToolErrorCode.SCHEMA_VALIDATION,
                retryable: true,
                summary: $"oldText must not be empty{hunkLabel} for '{displayPath}'.",
                nextAction: "Provide the exact non-empty target snippet to replace.");
        }

        var normOld = oldText.Replace("\r\n", "\n");
        var normNew = (newText ?? string.Empty).Replace("\r\n", "\n");
        var matchIndices = FindAllOccurrences(normCurrent, normOld);

        if (matchIndices.Count == 0)
        {
            var fuzzyDiagnostics = BuildFuzzyMatchDiagnostics(normCurrent, normOld, displayPath);
            throw new ToolExecutionException(
                ToolErrorCode.TARGET_NOT_FOUND,
                retryable: true,
                summary: $"Target text not found in '{displayPath}'{hunkLabel}.",
                diagnostics: fuzzyDiagnostics,
                nextAction: "Check the closest candidate lines above or re-read the file with read_file to match exact whitespace and content.");
        }

        if (matchIndices.Count >= 2 && !replaceAll)
        {
            var lineNumbers = matchIndices.Select(idx => GetLineNumber(normCurrent, idx)).ToList();
            var joinedLines = string.Join(", ", lineNumbers);
            throw new ToolExecutionException(
                ToolErrorCode.TARGET_NOT_UNIQUE,
                retryable: true,
                summary: $"Target text matched {matchIndices.Count} occurrences in '{displayPath}'{hunkLabel} at lines: {joinedLines}.",
                diagnostics: $"Matched 1-based line numbers: {joinedLines}",
                nextAction: "Include more surrounding lines so the match is unique, or set replaceAll=true to replace all occurrences.");
        }

        var sb = new StringBuilder(normCurrent.Length);
        var cursor = 0;
        foreach (var idx in matchIndices)
        {
            sb.Append(normCurrent, cursor, idx - cursor);
            sb.Append(normNew);
            cursor = idx + normOld.Length;
        }
        sb.Append(normCurrent, cursor, normCurrent.Length - cursor);
        return sb.ToString();
    }

    private static List<int> FindAllOccurrences(string text, string needle)
    {
        var indices = new List<int>();
        var pos = 0;
        while (pos <= text.Length - needle.Length)
        {
            var idx = text.IndexOf(needle, pos, StringComparison.Ordinal);
            if (idx < 0)
            {
                break;
            }

            indices.Add(idx);
            pos = idx + needle.Length;
        }

        return indices;
    }

    private static int GetLineNumber(string text, int charIndex)
    {
        var line = 1;
        var limit = Math.Min(charIndex, text.Length);
        for (var i = 0; i < limit; i++)
        {
            if (text[i] == '\n')
            {
                line++;
            }
        }

        return line;
    }

    private static string BuildFuzzyMatchDiagnostics(string normCurrent, string normOld, string displayPath)
    {
        var fileLines = normCurrent.Split('\n');
        var oldLines = normOld.Split('\n');
        var windowSize = Math.Clamp(oldLines.Length, 1, fileLines.Length);
        var collapsedOldLines = oldLines.Select(CollapseWhitespace).ToArray();
        var collapsedOldJoined = string.Join('\n', collapsedOldLines);

        var bestScore = 0.0;
        var bestStart = -1;

        for (var i = 0; i <= fileLines.Length - windowSize; i++)
        {
            double score;
            if (windowSize == 1)
            {
                var cand = CollapseWhitespace(fileLines[i]);
                var target = collapsedOldLines[0];
                if (string.Equals(cand, target, StringComparison.Ordinal))
                {
                    score = 0.98;
                }
                else if (target.Length >= 4 && cand.Contains(target, StringComparison.OrdinalIgnoreCase))
                {
                    score = 0.85;
                }
                else
                {
                    score = ComputeDiceSimilarity(cand, target);
                }
            }
            else
            {
                var windowSum = 0.0;
                for (var j = 0; j < windowSize; j++)
                {
                    var candLine = CollapseWhitespace(fileLines[i + j]);
                    var targetLine = collapsedOldLines[j];
                    windowSum += string.Equals(candLine, targetLine, StringComparison.Ordinal)
                        ? 1.0
                        : ComputeDiceSimilarity(candLine, targetLine);
                }

                score = windowSum / windowSize;
                if (score >= 0.999)
                {
                    score = 0.98;
                }
                else if (collapsedOldJoined.Length > 0)
                {
                    var windowJoined = string.Join('\n', fileLines.Skip(i).Take(windowSize).Select(CollapseWhitespace));
                    score = Math.Max(score, ComputeDiceSimilarity(windowJoined, collapsedOldJoined));
                }
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestStart = i;
            }
        }

        if (bestStart < 0 || bestScore < 0.35)
        {
            return $"No close match found in '{displayPath}' ({fileLines.Length} lines).";
        }

        var snippetStart = Math.Max(0, bestStart - 1);
        var snippetEnd = Math.Min(fileLines.Length - 1, bestStart + windowSize);
        var sb = new StringBuilder();
        sb.AppendLine($"Closest fuzzy match around lines {bestStart + 1}-{bestStart + windowSize} (similarity {bestScore:P0}):");
        for (var k = snippetStart; k <= snippetEnd; k++)
        {
            sb.AppendLine($"{k + 1}: {fileLines[k]}");
        }

        return sb.ToString().TrimEnd();
    }

    private static string CollapseWhitespace(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(input.Length);
        var inSpace = false;
        foreach (var ch in input.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!inSpace)
                {
                    sb.Append(' ');
                    inSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                inSpace = false;
            }
        }

        return sb.ToString();
    }

    private static double ComputeDiceSimilarity(string a, string b)
    {
        if (string.IsNullOrEmpty(a) && string.IsNullOrEmpty(b))
        {
            return 1.0;
        }

        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
        {
            return 0.0;
        }

        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return 0.95;
        }

        if (a.Length == 1 || b.Length == 1)
        {
            return a.Contains(b, StringComparison.OrdinalIgnoreCase) || b.Contains(a, StringComparison.OrdinalIgnoreCase)
                ? 0.5
                : 0.0;
        }

        var bigramsA = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < a.Length - 1; i++)
        {
            var bg = a.Substring(i, 2);
            bigramsA[bg] = bigramsA.TryGetValue(bg, out var c) ? c + 1 : 1;
        }

        var intersection = 0;
        var totalB = b.Length - 1;
        for (var i = 0; i < totalB; i++)
        {
            var bg = b.Substring(i, 2);
            if (bigramsA.TryGetValue(bg, out var c) && c > 0)
            {
                intersection++;
                bigramsA[bg] = c - 1;
            }
        }

        return (2.0 * intersection) / ((a.Length - 1) + totalB);
    }

    private static string? BuildSimilarFilesDiagnostics(string fullPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(fullPath);
            var targetName = Path.GetFileName(fullPath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir) || string.IsNullOrEmpty(targetName))
            {
                return null;
            }

            var candidates = Directory.EnumerateFiles(dir)
                .Select(Path.GetFileName)
                .Where(n => !string.IsNullOrEmpty(n))
                .Select(n => (Name: n!, Score: ComputeDiceSimilarity(n!, targetName)))
                .OrderByDescending(x => x.Score)
                .Take(5)
                .Select(x => x.Name)
                .ToList();

            return candidates.Count > 0
                ? $"Files in same directory: {string.Join(", ", candidates)}"
                : null;
        }
        catch
        {
            return null;
        }
    }

    private IEnumerable<string> EnumerateFilesFiltered(
        string root,
        string currentDir,
        GitIgnoreMatcher matcher,
        HashSet<string> visitedDirs)
    {
        var dirInfo = _pathResolver.ResolveAndClassify(currentDir, root);
        if (dirInfo.IsL0Forbidden || dirInfo.IsUnresolvableReparsePoint || dirInfo.Zone != PathZone.L1Workspace)
        {
            yield break;
        }

        if (!visitedDirs.Add(dirInfo.CanonicalPath))
        {
            yield break;
        }

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(currentDir);
        }
        catch
        {
            yield break;
        }

        foreach (var file in files)
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (matcher.IsIgnored(rel))
            {
                continue;
            }

            var fileInfo = _pathResolver.ResolveAndClassify(file, root);
            if (!fileInfo.IsL0Forbidden && !fileInfo.IsUnresolvableReparsePoint && fileInfo.Zone == PathZone.L1Workspace)
            {
                yield return file;
            }
        }

        IEnumerable<string> dirs;
        try
        {
            dirs = Directory.EnumerateDirectories(currentDir);
        }
        catch
        {
            yield break;
        }

        foreach (var dir in dirs)
        {
            var rel = Path.GetRelativePath(root, dir).Replace('\\', '/');
            if (matcher.IsIgnored(rel))
            {
                continue;
            }

            foreach (var nested in EnumerateFilesFiltered(root, dir, matcher, visitedDirs))
            {
                yield return nested;
            }
        }
    }

    internal static string DetectLineEnding(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "\n";
        }

        var crlfCount = 0;
        var lfOnlyCount = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    crlfCount++;
                    i++;
                }
            }
            else if (text[i] == '\n')
            {
                lfOnlyCount++;
            }
        }

        return crlfCount > 0 && crlfCount >= lfOnlyCount ? "\r\n" : "\n";
    }

    internal static Encoding GetWriteEncoding(string encodingName) => encodingName switch
    {
        "utf-8-bom" => new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
        "utf-16le" => new UnicodeEncoding(bigEndian: false, byteOrderMark: true),
        "utf-16be" => new UnicodeEncoding(bigEndian: true, byteOrderMark: true),
        "gbk" => Encoding.GetEncoding(936),
        _ => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
    };

    internal static (string Text, string EncodingName) DecodeText(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return (Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3), "utf-8-bom");
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return (Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2), "utf-16le");
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return (Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2), "utf-16be");
        }

        try
        {
            var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            return (strictUtf8.GetString(bytes), "utf-8");
        }
        catch (DecoderFallbackException)
        {
            var gbk = Encoding.GetEncoding(936);
            return (gbk.GetString(bytes), "gbk");
        }
    }
}
