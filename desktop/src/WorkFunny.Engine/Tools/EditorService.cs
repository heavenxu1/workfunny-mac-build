using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Office;
using WorkFunny.Engine.Storage;
using WorkFunny.Platform.Abstractions;

namespace WorkFunny.Engine.Tools;

/// <summary>
/// Exception carrying a structured RPC error code (e.g. FILE_TOO_LARGE, FILE_CONFLICT,
/// BINARY_FILE_UNSUPPORTED, OFFICE_FILE_UNSUPPORTED, ENCODING_UNREPRESENTABLE).
/// </summary>
public sealed class RpcCodedException : Exception
{
    public string ErrorCode { get; }

    public RpcCodedException(string errorCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
    }
}

public sealed record SharedBufferEnvelopeMeta(
    bool SharedBuffer,
    int ByteLength,
    string? Kind = null,
    string? Id = null);

/// <summary>
/// Shared framing helper for >1MB WebView2 SharedBuffer bidirectional RPC payloads.
/// </summary>
public static class SharedBufferPayloadHelper
{
    public const int SharedBufferThresholdBytes = 1_048_576; // 1 MB

    public static bool RequiresSharedBuffer(string json)
        => !string.IsNullOrEmpty(json) && Encoding.UTF8.GetByteCount(json) > SharedBufferThresholdBytes;

    public static byte[] EncodeUtf8Payload(string json)
        => Encoding.UTF8.GetBytes(json);

    public static string DecodeUtf8Payload(ReadOnlySpan<byte> buffer, int byteLength)
    {
        if (byteLength < 0 || byteLength > buffer.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(byteLength), $"Invalid SharedBuffer byteLength {byteLength} for buffer length {buffer.Length}.");
        }

        return Encoding.UTF8.GetString(buffer[..byteLength]);
    }

    public static string BuildMetaJson(int byteLength, string? kind = null, string? id = null)
        => JsonSerializer.Serialize(new SharedBufferEnvelopeMeta(true, byteLength, kind, id), RpcJsonOptions.Default);

    public static bool TryParseMeta(string? json, out SharedBufferEnvelopeMeta? meta)
    {
        meta = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<SharedBufferEnvelopeMeta>(json, RpcJsonOptions.Default);
            if (parsed is { SharedBuffer: true, ByteLength: >= 0 })
            {
                meta = parsed;
                return true;
            }
        }
        catch (JsonException)
        {
            // Not a SharedBuffer metadata envelope.
        }

        return false;
    }
}

/// <summary>
/// Lossless code-editor file service supporting encoding/BOM/EOL preservation,
/// ETag optimistic concurrency, strict encoding validation, and atomic writes.
/// </summary>
public sealed class EditorService
{
    public const long MaxFileBytes = 5L * 1024 * 1024;
    private const int BinaryProbeBytes = 8192;

    private readonly WorkspaceFileTools _fileTools;
    private readonly FileMutationLockRegistry _lockRegistry;
    private readonly AppDatabase? _db;
    private readonly FileGrantTokenService? _grantTokens;

    static EditorService()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public EditorService(
        WorkspaceFileTools? fileTools = null,
        FileMutationLockRegistry? lockRegistry = null,
        AppDatabase? db = null,
        FileGrantTokenService? grantTokens = null)
    {
        _db = db;
        _fileTools = fileTools ?? new WorkspaceFileTools(_db);
        _lockRegistry = lockRegistry ?? FileMutationLockRegistry.Shared;
        _grantTokens = grantTokens;
    }

    public EditorOpenFileResult OpenFile(string workspaceRoot, string path)
    {
        var root = Path.GetFullPath(workspaceRoot);
        var fullPath = WorkspaceFileTools.ResolvePath(root, path);

        if (OfficeEngine.IsOfficeFile(fullPath))
        {
            throw new RpcCodedException(
                "OFFICE_FILE_UNSUPPORTED",
                $"Office or PDF file '{Path.GetFileName(fullPath)}' cannot be opened in the plain-text code editor.");
        }

        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"File not found: {fullPath}", fullPath);
        }

        var info = new FileInfo(fullPath);
        if (info.Length > MaxFileBytes)
        {
            throw new RpcCodedException(
                "FILE_TOO_LARGE",
                $"File '{Path.GetFileName(fullPath)}' is {info.Length} bytes, exceeding the {MaxFileBytes} byte editor limit.");
        }

        var bytes = File.ReadAllBytes(fullPath);
        if (bytes.Length > MaxFileBytes)
        {
            throw new RpcCodedException(
                "FILE_TOO_LARGE",
                $"File '{Path.GetFileName(fullPath)}' is {bytes.Length} bytes, exceeding the {MaxFileBytes} byte editor limit.");
        }

        if (!HasUtf16Bom(bytes) && LooksBinary(bytes))
        {
            throw new RpcCodedException(
                "BINARY_FILE_UNSUPPORTED",
                $"Binary file '{Path.GetFileName(fullPath)}' is not supported in the code editor.");
        }

        var (decodedText, encodingName, hasBom) = DecodeLossless(bytes);
        var (normalizedText, eol, mixedEolNormalized) = AnalyzeAndNormalizeEol(decodedText);
        var etag = ComputeEtag(info.LastWriteTimeUtc.Ticks, bytes);
        var rel = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
        var language = InferLanguage(fullPath);

        return new EditorOpenFileResult(
            fullPath,
            rel,
            normalizedText,
            encodingName,
            hasBom,
            eol,
            mixedEolNormalized,
            etag,
            bytes.Length,
            info.LastWriteTimeUtc,
            language);
    }

    public EditorSaveFileResult SaveFile(
        string workspaceRoot,
        string path,
        string content,
        string? encoding = null,
        bool? hasBom = null,
        string? eol = null,
        string? expectedEtag = null,
        string source = "user_save")
    {
        ArgumentNullException.ThrowIfNull(content);

        var root = Path.GetFullPath(workspaceRoot);
        var fullPath = WorkspaceFileTools.ResolvePath(root, path);

        if (OfficeEngine.IsOfficeFile(fullPath))
        {
            throw new RpcCodedException(
                "OFFICE_FILE_UNSUPPORTED",
                $"Office or PDF file '{Path.GetFileName(fullPath)}' cannot be saved through the plain-text code editor.");
        }

        using var _ = _lockRegistry.Acquire(fullPath);

        byte[]? existingBytes = null;
        string? existingEncoding = null;
        bool? existingHasBom = null;
        string? existingEol = null;

        var existed = File.Exists(fullPath);
        if (existed)
        {
            var existingInfo = new FileInfo(fullPath);
            existingBytes = File.ReadAllBytes(fullPath);
            var currentEtag = ComputeEtag(existingInfo.LastWriteTimeUtc.Ticks, existingBytes);

            if (!string.IsNullOrWhiteSpace(expectedEtag) &&
                !string.Equals(currentEtag, expectedEtag, StringComparison.Ordinal))
            {
                throw new RpcCodedException(
                    "FILE_CONFLICT",
                    $"File '{Path.GetFileName(fullPath)}' was modified on disk (expected '{expectedEtag}', actual '{currentEtag}').");
            }

            if (!HasUtf16Bom(existingBytes) && LooksBinary(existingBytes))
            {
                throw new RpcCodedException(
                    "BINARY_FILE_UNSUPPORTED",
                    $"Binary file '{Path.GetFileName(fullPath)}' cannot be overwritten by the code editor.");
            }

            var decoded = DecodeLossless(existingBytes);
            existingEncoding = decoded.EncodingName;
            existingHasBom = decoded.HasBom;
            existingEol = AnalyzeAndNormalizeEol(decoded.Text).Eol;
        }
        else if (!string.IsNullOrWhiteSpace(expectedEtag))
        {
            throw new RpcCodedException(
                "FILE_CONFLICT",
                $"File '{Path.GetFileName(fullPath)}' no longer exists on disk (expected '{expectedEtag}').");
        }

        var (targetEncodingName, targetHasBom, targetEncoding) = ResolveTargetEncoding(
            encoding ?? existingEncoding,
            hasBom ?? existingHasBom);

        var targetEol = NormalizeRequestedEol(eol) ?? existingEol ?? "\n";
        var normalizedContent = ApplyTargetEol(content, targetEol);

        byte[] encodedBytes;
        try
        {
            var preamble = targetEncoding.GetPreamble();
            var body = targetEncoding.GetBytes(normalizedContent);
            if (preamble.Length > 0)
            {
                encodedBytes = new byte[preamble.Length + body.Length];
                Buffer.BlockCopy(preamble, 0, encodedBytes, 0, preamble.Length);
                Buffer.BlockCopy(body, 0, encodedBytes, preamble.Length, body.Length);
            }
            else
            {
                encodedBytes = body;
            }
        }
        catch (EncoderFallbackException ex)
        {
            throw new RpcCodedException(
                "ENCODING_UNREPRESENTABLE",
                $"Content contains characters that cannot be represented in '{targetEncodingName}'.",
                ex);
        }

        var rel = Path.GetRelativePath(root, fullPath).Replace('\\', '/');

        // CRITICAL: user_save must never overwrite Agent _undoSnapshots in WorkspaceFileTools.
        var isUserSave = string.Equals(source, "user_save", StringComparison.Ordinal);
        if (!isUserSave)
        {
            _db?.SaveFileSnapshot(root, fullPath, rel, source, existed, existingBytes);
        }

        AtomicWriteBytes(fullPath, encodedBytes);

        if (isUserSave)
        {
            _db?.SaveUserEditMarker(fullPath);
        }

        var updatedInfo = new FileInfo(fullPath);
        var updatedEtag = ComputeEtag(updatedInfo.LastWriteTimeUtc.Ticks, encodedBytes);

        return new EditorSaveFileResult(
            fullPath,
            rel,
            updatedEtag,
            updatedInfo.Length,
            updatedInfo.LastWriteTimeUtc,
            targetEncodingName,
            targetHasBom,
            targetEol,
            Saved: true);
    }

    public EditorStatResult Stat(string workspaceRoot, IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var root = Path.GetFullPath(workspaceRoot);
        var items = new List<EditorStatItemDto>(paths.Count);
        foreach (var path in paths)
        {
            var fullPath = WorkspaceFileTools.ResolvePath(root, path);
            items.Add(StatFile(fullPath));
        }

        return new EditorStatResult(items);
    }

    public EditorStatItemDto StatFile(string fullPath)
    {
        var canonical = Path.GetFullPath(fullPath);
        if (!File.Exists(canonical))
        {
            return new EditorStatItemDto(canonical, Exists: false);
        }

        var info = new FileInfo(canonical);
        string etag;
        using (var fs = new FileStream(canonical, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            var hash = SHA256.HashData(fs);
            var hex16 = Convert.ToHexStringLower(hash).Substring(0, 16);
            etag = $"{info.LastWriteTimeUtc.Ticks}:{info.Length}:{hex16}";
        }

        return new EditorStatItemDto(canonical, Exists: true, etag, info.Length, info.LastWriteTimeUtc);
    }

    public Task<EditorDiffPreviewResult> GetDiffPreviewAsync(
        EditorDiffPreviewRequest request,
        CancellationToken ct = default)
        => GetDiffPreviewCoreAsync(workspaceRoot: null, request, connectionId: null, ct);

    public Task<EditorDiffPreviewResult> GetDiffPreviewAsync(
        string workspaceRoot,
        EditorDiffPreviewRequest request,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        return GetDiffPreviewCoreAsync(workspaceRoot, request, connectionId: null, ct);
    }

    public Task<EditorDiffPreviewResult> GetDiffPreviewAsync(
        string? workspaceRoot,
        EditorDiffPreviewRequest request,
        string? connectionId,
        CancellationToken ct = default)
        => GetDiffPreviewCoreAsync(workspaceRoot, request, connectionId, ct);

    private Task<EditorDiffPreviewResult> GetDiffPreviewCoreAsync(
        string? workspaceRoot,
        EditorDiffPreviewRequest request,
        string? connectionId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Path);
        ct.ThrowIfCancellationRequested();

        string canonicalTargetPath;
        bool allowGrantedExternal;
        string? effectiveWorkspaceRoot = string.IsNullOrWhiteSpace(workspaceRoot)
            ? null
            : Path.GetFullPath(workspaceRoot);

        if (!string.IsNullOrWhiteSpace(request.GrantToken))
        {
            if (_grantTokens is null)
            {
                throw new UnauthorizedAccessException(
                    "Grant token service is not configured for external diff preview.");
            }

            _grantTokens.ValidateAndResolveAccess(
                request.Path,
                effectiveWorkspaceRoot,
                request.GrantToken,
                connectionId ?? string.Empty,
                isWrite: false,
                out canonicalTargetPath);
            allowGrantedExternal = true;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(effectiveWorkspaceRoot))
            {
                throw new UnauthorizedAccessException(
                    "Active workspace root or a valid grant token is required for diff preview.");
            }

            var candidatePath = WorkspaceFileTools.ResolvePath(effectiveWorkspaceRoot, request.Path);
            var resolved = _fileTools.PathResolver.ResolveAndClassify(candidatePath, effectiveWorkspaceRoot);
            if (resolved.IsL0Forbidden ||
                resolved.IsUnresolvableReparsePoint ||
                resolved.Zone == PathZone.L0Forbidden ||
                string.IsNullOrWhiteSpace(resolved.CanonicalPath))
            {
                throw new UnauthorizedAccessException(
                    resolved.ForbiddenReason ?? $"Access to '{request.Path}' is blocked.");
            }

            if (resolved.Zone != PathZone.L1Workspace)
            {
                throw new UnauthorizedAccessException(
                    $"Path '{resolved.CanonicalPath}' is outside the active workspace ({resolved.Zone}).");
            }

            canonicalTargetPath = resolved.CanonicalPath;
            allowGrantedExternal = false;
        }

        if (OfficeEngine.IsOfficeFile(canonicalTargetPath))
        {
            throw new RpcCodedException(
                "OFFICE_FILE_UNSUPPORTED",
                $"Office or PDF file '{Path.GetFileName(canonicalTargetPath)}' cannot be diffed in the plain-text code editor.");
        }

        AppDatabase.FileSnapshotRecord? snap;
        if (!string.IsNullOrWhiteSpace(request.SnapshotId))
        {
            snap = _db?.GetFileSnapshot(request.SnapshotId)
                ?? throw new KeyNotFoundException($"Snapshot '{request.SnapshotId}' not found.");

            if (!PathKey.Equals(snap.FilePath, canonicalTargetPath))
            {
                throw new UnauthorizedAccessException(
                    "SnapshotId does not belong to the requested file path or workspace.");
            }

            if (!string.IsNullOrWhiteSpace(effectiveWorkspaceRoot) &&
                !string.IsNullOrWhiteSpace(snap.WorkspaceRoot) &&
                !PathKey.Equals(snap.WorkspaceRoot, effectiveWorkspaceRoot))
            {
                throw new UnauthorizedAccessException(
                    "SnapshotId does not belong to the requested file path or workspace.");
            }
        }
        else
        {
            snap = _db?.GetBaselineFileSnapshot(canonicalTargetPath);
            if (snap is not null &&
                !string.IsNullOrWhiteSpace(effectiveWorkspaceRoot) &&
                !string.IsNullOrWhiteSpace(snap.WorkspaceRoot) &&
                !PathKey.Equals(snap.WorkspaceRoot, effectiveWorkspaceRoot))
            {
                snap = null;
            }
        }

        ct.ThrowIfCancellationRequested();

        if (!_fileTools.TryReadFileBytesSafe(
                effectiveWorkspaceRoot,
                canonicalTargetPath,
                MaxFileBytes,
                out var currentBytes,
                out var tooLarge,
                out var currentExists,
                out var verifiedCanonicalPath,
                allowGrantedExternal) &&
            tooLarge)
        {
            throw new RpcCodedException(
                "FILE_TOO_LARGE",
                $"File '{Path.GetFileName(canonicalTargetPath)}' exceeds the {MaxFileBytes} byte editor diff limit.");
        }

        var lastUserSaveAtUtc = _db?.GetLastUserSaveUtc(verifiedCanonicalPath);
        var baselineCreatedAtUtc = snap?.CreatedAt;
        var containsUserEdits = baselineCreatedAtUtc.HasValue &&
                                lastUserSaveAtUtc.HasValue &&
                                lastUserSaveAtUtc.Value > baselineCreatedAtUtc.Value;

        var origBytes = snap is { Existed: true } ? snap.OriginalBytes ?? [] : [];
        var origBinary = origBytes.Length > 0 && !HasUtf16Bom(origBytes) && LooksBinary(origBytes);
        var curBinary = currentExists && currentBytes.Length > 0 && !HasUtf16Bom(currentBytes) && LooksBinary(currentBytes);

        if (origBinary || curBinary)
        {
            return Task.FromResult(new EditorDiffPreviewResult(
                verifiedCanonicalPath,
                snap?.Id ?? string.Empty,
                string.Empty,
                string.Empty,
                string.Empty,
                containsUserEdits,
                Binary: true,
                EncodingName: "binary",
                baselineCreatedAtUtc,
                lastUserSaveAtUtc));
        }

        string currentContent;
        string encodingName;
        if (currentExists)
        {
            var (curDecoded, curEnc, _) = DecodeLossless(currentBytes);
            currentContent = AnalyzeAndNormalizeEol(curDecoded).Text;
            encodingName = curEnc;
        }
        else
        {
            currentContent = string.Empty;
            encodingName = "utf-8";
        }

        string originalContent;
        if (snap is not null)
        {
            if (snap.Existed && origBytes.Length > 0)
            {
                var (origDecoded, origEnc, _) = DecodeLossless(origBytes);
                originalContent = AnalyzeAndNormalizeEol(origDecoded).Text;
                if (!currentExists)
                {
                    encodingName = origEnc;
                }
            }
            else
            {
                originalContent = string.Empty;
            }
        }
        else
        {
            originalContent = currentContent;
        }

        var rel = !string.IsNullOrWhiteSpace(effectiveWorkspaceRoot)
            ? Path.GetRelativePath(effectiveWorkspaceRoot, verifiedCanonicalPath).Replace('\\', '/')
            : (!string.IsNullOrWhiteSpace(snap?.RelativePath)
                ? snap.RelativePath
                : Path.GetFileName(verifiedCanonicalPath));

        var diff = UnifiedDiff.Generate(rel, originalContent, currentContent);

        return Task.FromResult(new EditorDiffPreviewResult(
            verifiedCanonicalPath,
            snap?.Id ?? string.Empty,
            originalContent,
            currentContent,
            diff,
            containsUserEdits,
            Binary: false,
            encodingName,
            baselineCreatedAtUtc,
            lastUserSaveAtUtc));
    }

    private static void AtomicWriteBytes(string fullPath, byte[] bytes)
    {
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var targetDir = string.IsNullOrEmpty(dir) ? "." : dir;
        var fileName = Path.GetFileName(fullPath);
        var tmpPath = Path.Combine(targetDir, $".{fileName}.{Guid.NewGuid():N}.tmp");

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
            if (File.Exists(tmpPath))
            {
                try
                {
                    File.Delete(tmpPath);
                }
                catch
                {
                    // Best-effort cleanup of temp file.
                }
            }
        }
    }

    private static bool HasUtf16Bom(byte[] bytes)
        => bytes.Length >= 2 &&
           ((bytes[0] == 0xFF && bytes[1] == 0xFE) ||
            (bytes[0] == 0xFE && bytes[1] == 0xFF));

    private static bool LooksBinary(byte[] bytes)
    {
        var sampleLen = Math.Min(bytes.Length, BinaryProbeBytes);
        if (sampleLen == 0)
        {
            return false;
        }

        var controlCount = 0;
        for (var i = 0; i < sampleLen; i++)
        {
            var b = bytes[i];
            if (b == 0x00)
            {
                return true;
            }

            if (b < 0x20 && b != (byte)'\r' && b != (byte)'\n' && b != (byte)'\t')
            {
                controlCount++;
            }
        }

        return controlCount * 10 > sampleLen;
    }

    private static (string Text, string EncodingName, bool HasBom) DecodeLossless(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: false);
            return (utf8Bom.GetString(bytes, 3, bytes.Length - 3), "utf-8-bom", true);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return (Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2), "utf-16le", true);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return (Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2), "utf-16be", true);
        }

        try
        {
            var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            return (strictUtf8.GetString(bytes), "utf-8", false);
        }
        catch (DecoderFallbackException)
        {
            var gbk = Encoding.GetEncoding(936);
            return (gbk.GetString(bytes), "gbk", false);
        }
    }

    private static (string EncodingName, bool HasBom, Encoding Encoding) ResolveTargetEncoding(string? encodingName, bool? hasBom)
    {
        var norm = (encodingName ?? "utf-8").Trim().ToLowerInvariant();
        switch (norm)
        {
            case "utf-8-bom":
            {
                var emitBom = hasBom ?? true;
                var name = emitBom ? "utf-8-bom" : "utf-8";
                return (name, emitBom, new UTF8Encoding(encoderShouldEmitUTF8Identifier: emitBom, throwOnInvalidBytes: true));
            }
            case "utf-8":
            case "utf8":
            {
                var emitBom = hasBom ?? false;
                var name = emitBom ? "utf-8-bom" : "utf-8";
                return (name, emitBom, new UTF8Encoding(encoderShouldEmitUTF8Identifier: emitBom, throwOnInvalidBytes: true));
            }
            case "utf-16le":
            case "utf16le":
            {
                var emitBom = hasBom ?? true;
                return ("utf-16le", emitBom, new UnicodeEncoding(bigEndian: false, byteOrderMark: emitBom, throwOnInvalidBytes: true));
            }
            case "utf-16be":
            case "utf16be":
            {
                var emitBom = hasBom ?? true;
                return ("utf-16be", emitBom, new UnicodeEncoding(bigEndian: true, byteOrderMark: emitBom, throwOnInvalidBytes: true));
            }
            case "gbk":
            case "cp936":
            case "gb2312":
            {
                var gbk = Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
                return ("gbk", false, gbk);
            }
            default:
                throw new ArgumentException($"Unsupported editor encoding '{encodingName}'.");
        }
    }

    private static (string Text, string Eol, bool MixedEolNormalized) AnalyzeAndNormalizeEol(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return (string.Empty, "\n", false);
        }

        var crlfCount = 0;
        var lfCount = 0;
        var crCount = 0;

        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    crlfCount++;
                    i++;
                }
                else
                {
                    crCount++;
                }
            }
            else if (text[i] == '\n')
            {
                lfCount++;
            }
        }

        var kinds = (crlfCount > 0 ? 1 : 0) + (lfCount > 0 ? 1 : 0) + (crCount > 0 ? 1 : 0);
        var dominantEol = crlfCount > 0 && crlfCount >= lfCount && crlfCount >= crCount
            ? "\r\n"
            : "\n";

        var mixed = kinds > 1 || crCount > 0;
        if (!mixed)
        {
            return (text, dominantEol, false);
        }

        var normalized = ApplyTargetEol(text, dominantEol);
        return (normalized, dominantEol, true);
    }

    private static string? NormalizeRequestedEol(string? eol)
    {
        if (string.IsNullOrEmpty(eol))
        {
            return null;
        }

        return eol switch
        {
            "\r\n" or "crlf" or "CRLF" => "\r\n",
            "\n" or "lf" or "LF" => "\n",
            _ => throw new ArgumentException($"Unsupported EOL '{eol}'. Expected '\\n' or '\\r\\n'.")
        };
    }

    private static string ApplyTargetEol(string text, string targetEol)
    {
        var lfOnly = text.Replace("\r\n", "\n").Replace('\r', '\n');
        return targetEol == "\r\n" ? lfOnly.Replace("\n", "\r\n") : lfOnly;
    }

    private static string ComputeEtag(long mtimeUtcTicks, byte[] bytes)
    {
        var hash = SHA256.HashData(bytes);
        var hex16 = Convert.ToHexStringLower(hash).Substring(0, 16);
        return $"{mtimeUtcTicks}:{bytes.Length}:{hex16}";
    }

    private static string InferLanguage(string fullPath)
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
}
