namespace WorkFunny.Contracts.Dto;

// --- M6A.1: App Auto-Update ---

public sealed record AppUpdateManifestDto(
    string Version,
    string DownloadUrl,
    string Sha512,
    long SizeBytes,
    string? ReleaseDate = null,
    string? FileName = null);

public sealed record AppUpdateAvailableEvent(
    string CurrentVersion,
    string LatestVersion,
    string DownloadUrl,
    string Sha512,
    long SizeBytes,
    string? ReleaseDate = null,
    string? FileName = null);

public sealed record AppUpdateProgressEvent(
    string Version,
    long BytesDownloaded,
    long TotalBytes,
    double Percent,
    string Stage,
    string? Error = null);

// --- M6A.2: Turn Step Usage & Billing Transactions ---

public sealed record TurnUsageLogDto(
    string Id,
    string SessionId,
    string TurnId,
    string? MessageId,
    int StepIndex,
    string ModelId,
    int PromptTokens,
    int CompletionTokens,
    int CachedTokens,
    long DurationMs,
    double TokPerSec,
    double EstimatedCredits,
    IReadOnlyList<string> ToolNames,
    DateTimeOffset CreatedAt,
    string? SubagentId = null,
    int CacheWriteTokens = 0,
    int? CompactionTierApplied = null);

public sealed record TurnUsageSummaryDto(
    int StepCount,
    int PromptTokens,
    int CompletionTokens,
    int CachedTokens,
    long TotalDurationMs,
    double EstimatedCredits,
    int CacheWriteTokens = 0);

public sealed record ChatGetUsageLogsRequest(
    string SessionId);

public sealed record BillingTransactionsRequest(
    int Limit = 20,
    int Offset = 0);

public sealed record BillingTransactionDto(
    string Id,
    long Amount,
    long BalanceAfter,
    string TxType,
    string? ModelId,
    int? PromptTokens,
    int? CompletionTokens,
    string? ReferenceId,
    string? Remark,
    DateTimeOffset CreatedAt);

public sealed record BillingTransactionsPageDto(
    IReadOnlyList<BillingTransactionDto> Items,
    long Total);

public sealed record LocalUsageListRequest(
    int Limit = 50);

// --- M6A.3: AST Code Symbols & File Snapshots ---

public sealed record CodeSymbolDto(
    string Name,
    string Kind,
    string Signature,
    string? ParentName,
    int StartLine,
    int EndLine);

public sealed record CodeOutlineResultDto(
    string RelativePath,
    string Language,
    IReadOnlyList<CodeSymbolDto> Symbols);

public sealed record SymbolMatchDto(
    string RelativePath,
    string Kind,
    string Name,
    string Signature,
    int StartLine,
    int EndLine,
    bool IsDefinition);

public sealed record FsUndoSnapshotRequest(
    string SnapshotId);

public sealed record FsUndoSnapshotResultDto(
    string SnapshotId,
    string Path,
    string RelativePath,
    bool Restored,
    string Message);

// --- M6A.4: MCP Templates & 100+ Industry Expert Seed Library ---

public sealed record McpTemplateParamDto(
    string Key,
    string Label,
    string? Placeholder = null,
    bool Required = true,
    bool Secret = false,
    string? DefaultValue = null,
    string Target = "env");

public sealed record ExpertSeedDto(
    string Id,
    string Category,
    string Name,
    string Description,
    string SystemPrompt,
    IReadOnlyList<string>? Tags = null,
    IReadOnlyList<string>? RecommendedSkills = null);

public sealed record ExpertSeedListRequest(
    string? Category = null,
    string? Query = null);

public sealed record ExpertSeedInstallRequest(
    string SeedId,
    bool CloneForEdit = false);

// --- M6B: On-demand AI Models, Offline Voice (sherpa-onnx) & Local OCR (SimdPaddleOCR) ---

public sealed record ModelStatusDto(
    string ModelId,
    string DisplayName,
    bool Installed,
    string LocalDirectory,
    long EstimatedSizeMb,
    string? DownloadUrl = null);

public sealed record ModelDownloadRequest(
    string ModelId);

public sealed record ModelDownloadProgressEvent(
    string ModelId,
    string Stage,
    long BytesDownloaded,
    long TotalBytes,
    double Percent,
    string? LocalDirectory = null,
    string? Error = null);

public sealed record VoiceStatusDto(
    bool ModelInstalled,
    bool IsRecording,
    string ModelDirectory);

public sealed record VoiceStartRequest(
    bool AutoSend = false);

public sealed record VoicePartialEvent(
    string Text,
    bool IsSpeechDetected);

public sealed record VoiceFinalEvent(
    string Text,
    bool AutoSend);

public sealed record VoiceLevelEvent(
    double Level);

public sealed record VoiceStateEvent(
    bool IsRecording,
    string State,
    string? Message = null);

public sealed record OcrRecognizeRequest(
    string? Path = null,
    string? ImageDataUrl = null,
    bool AutoDownloadModel = true);

public sealed record OcrLineDto(
    string Text,
    double Score);

public sealed record OcrResultDto(
    string Text,
    IReadOnlyList<OcrLineDto> Lines,
    long DurationMs,
    bool UsedOcr = true);
