using System.Text.Json.Serialization;

namespace WorkFunny.Contracts.Dto;

public sealed record WorkspaceDto(
    string Id,
    string Path,
    string Name,
    DateTimeOffset LastOpenedAt,
    DateTimeOffset CreatedAt);

public sealed record FsOpenWorkspaceRequest(
    string Path);

public sealed record FsSwitchWorkspaceRequest(
    string WorkspaceId);

public sealed record FsListDirRequest(
    string? Path = null,
    string? GrantToken = null);

public sealed record FsEntryDto(
    string Name,
    string RelativePath,
    string FullPath,
    bool IsDirectory,
    long? Size = null,
    DateTimeOffset? ModifiedAt = null)
{
    /// <summary>
    /// 与前端 FsEntry.path 字段对齐的别名，避免前后端字段名不一致。
    /// </summary>
    public string Path => FullPath;
}

public sealed record FsListDirResult(
    string WorkspacePath,
    string CurrentPath,
    IReadOnlyList<FsEntryDto> Entries);

public sealed record FsFindFilesRequest(
    string? Query = null,
    int MaxResults = 200);

public sealed record FsFindFilesResult(
    IReadOnlyList<string> Files,
    int TotalMatched = 0,
    bool Truncated = false);

public sealed record FileEditHunk(
    string OldText,
    string NewText,
    bool ReplaceAll = false);

public sealed record FsReadFileRequest(
    string Path,
    int StartLine = 1,
    int LineCount = 300,
    string? GrantToken = null);

public sealed record FsReadFileResult(
    string Path,
    string RelativePath,
    string Content,
    [property: JsonPropertyName("encoding")] string EncodingName,
    int StartLine,
    int EndLine,
    int TotalLines,
    bool Truncated,
    string? Language = null);

public sealed record FsSaveFileRequest(
    string Path,
    string Content,
    string? GrantToken = null);

public sealed record FsSaveFileResult(
    string Path,
    string RelativePath,
    string? Diff,
    bool Saved,
    string? SnapshotId = null);

public sealed record FsUndoRequest(
    string Path,
    string? GrantToken = null);

public sealed record FsUndoResult(
    string Path,
    bool Restored,
    string? Message = null);

public sealed record FsChangedEvent(
    string WorkspacePath,
    IReadOnlyList<string> ChangedPaths,
    string Kind);

public sealed record IssueFileGrantRequest(
    string Path,
    string Access = "read_only",
    string BoundConnectionId = "",
    int? TtlSeconds = null);

public sealed record FileGrantTokenDto(
    string Token,
    string CanonicalPath,
    string Access,
    string BoundConnectionId,
    DateTimeOffset ExpiresAt);

public sealed record AttachExternalFileRequest(
    string GrantToken,
    string SessionId);

public sealed record AttachExternalFileResult(
    string CanonicalPath,
    string SessionId,
    bool ReadOnlyAttached = true);

public sealed record FsOpenInExplorerRequest(
    string? Path = null,
    string? GrantToken = null);

public sealed record AppRevealDiagnosticExportRequest(
    string ArchivePath);

public sealed record EditorOpenFileRequest(
    string Path,
    string? GrantToken = null);

public sealed record EditorOpenFileResult(
    string Path,
    string RelativePath,
    string Content,
    string Encoding,
    bool HasBom,
    string Eol,
    bool MixedEolNormalized,
    string Etag,
    long SizeBytes,
    DateTimeOffset LastModifiedUtc,
    string Language);

public sealed record EditorSaveFileRequest(
    string Path,
    string Content,
    string? Encoding = null,
    bool? HasBom = null,
    string? Eol = null,
    string? ExpectedEtag = null,
    string Source = "user_save",
    string? GrantToken = null);

public sealed record EditorSaveFileResult(
    string Path,
    string RelativePath,
    string Etag,
    long SizeBytes,
    DateTimeOffset LastModifiedUtc,
    string Encoding,
    bool HasBom,
    string Eol,
    bool Saved = true);

public sealed record EditorStatRequest(
    IReadOnlyList<string> Paths,
    string? GrantToken = null,
    IReadOnlyDictionary<string, string>? GrantTokens = null);

public sealed record EditorStatItemDto(
    string Path,
    bool Exists,
    string? Etag = null,
    long? SizeBytes = null,
    DateTimeOffset? LastModifiedUtc = null);

public sealed record EditorStatResult(
    IReadOnlyList<EditorStatItemDto> Items);

public sealed record EditorDiffPreviewRequest(
    string Path,
    string? SnapshotId = null,
    string? GrantToken = null);

public sealed record EditorDiffPreviewResult(
    string Path,
    string SnapshotId,
    string OriginalContent,
    string CurrentContent,
    string UnifiedDiff,
    bool ContainsUserEdits,
    bool Binary,
    string EncodingName,
    DateTimeOffset? BaselineCreatedAtUtc,
    DateTimeOffset? LastUserSaveAtUtc);

// --- T7-04 / T8-04: Workspace Trust & LSP 3.17 Contracts ---

public sealed record WorkspaceTrustRequest(
    string WorkspacePath,
    bool Trusted = true,
    string? Note = null);

public sealed record WorkspaceTrustStatusDto(
    string WorkspacePath,
    string CanonicalPath,
    bool IsTrusted,
    DateTimeOffset? TrustedAtUtc = null,
    string? Reason = null);

public sealed record LspDidOpenRequest(
    string Path,
    string? LanguageId,
    string Text,
    int Version);

public sealed record LspDidChangeRequest(
    string Path,
    string Text,
    int Version,
    string? LanguageId = null);

public sealed record LspDidCloseRequest(
    string Path);

public sealed record LspDocumentSyncResult(
    bool Accepted,
    string DocumentOwner,
    int Version,
    bool DiagnosticsPending);

public sealed record LspDocumentCloseResult(
    bool Closed,
    string DocumentOwner);

public sealed record LspDiagnosticsRequest(
    string Path,
    string? PreviousResultId = null);

public sealed record LspDiagnosticItemDto(
    int StartLine,
    int StartCharacter,
    int EndLine,
    int EndCharacter,
    int Severity,
    string Message,
    string? Code = null,
    string? Source = null);

public sealed record LspDiagnosticsSummaryDto(
    int ErrorCount,
    int WarningCount,
    int InformationCount,
    int HintCount);

public sealed record LspDiagnosticsResult(
    string Path,
    string Freshness,
    bool BufferDirty,
    string? ResultId,
    IReadOnlyList<LspDiagnosticItemDto> Diagnostics,
    LspDiagnosticsSummaryDto Summary,
    string Source,
    string? WorkspacePath = null);

public sealed record LspPositionRequest(
    string Path,
    int Line,
    int Character,
    int? ExpectedVersion = null,
    bool IncludeDeclaration = true);

public sealed record LspLocationItemDto(
    string Path,
    int StartLine,
    int StartCharacter,
    int EndLine,
    int EndCharacter,
    string? Preview = null);

public sealed record LspLocationsResult(
    IReadOnlyList<LspLocationItemDto> Locations,
    string Source,
    bool BufferDirty);

public sealed record LspHoverResult(
    bool Found,
    string Markdown,
    string Source,
    bool BufferDirty);

public sealed record LspSymbolsRequest(
    string? Path = null,
    string? Query = null);

public sealed record LspSymbolItemDto(
    string Name,
    string Kind,
    string Path,
    int StartLine,
    int StartCharacter,
    int EndLine,
    int EndCharacter,
    string? ContainerName = null);

public sealed record LspSymbolsResult(
    IReadOnlyList<LspSymbolItemDto> Symbols,
    string Source);

public sealed record LspCompletionRequest(
    string Path,
    int Line,
    int Character,
    int? ExpectedVersion = null);

public sealed record LspCompletionItemDto(
    string Label,
    int Kind,
    string? Detail = null,
    string? InsertText = null,
    string? Documentation = null);

public sealed record LspCompletionResult(
    IReadOnlyList<LspCompletionItemDto> Items,
    bool IsIncomplete,
    string Source,
    int? DocumentVersion);

public sealed record LspWorkspaceStatusDto(
    string? WorkspacePath,
    bool WorkspaceTrusted,
    IReadOnlyList<string> ActiveLanguages);
