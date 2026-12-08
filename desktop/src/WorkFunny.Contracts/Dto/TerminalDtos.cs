namespace WorkFunny.Contracts.Dto;

public sealed record TerminalCreateRequest(
    string? Cwd = null,
    string? Shell = null,
    int Cols = 120,
    int Rows = 30);

public sealed record TerminalWriteRequest(
    string SessionId,
    string Data);

public sealed record TerminalResizeRequest(
    string SessionId,
    int Cols,
    int Rows);

public sealed record TerminalCloseRequest(
    string SessionId);

public sealed record TerminalSnapshotRequest(
    string SessionId);

public sealed record TerminalSessionDto(
    string SessionId,
    string Shell,
    string Cwd,
    int Cols,
    int Rows,
    string Osc633Nonce,
    DateTimeOffset CreatedAtUtc,
    bool IsRunning,
    int? ExitCode = null);

public sealed record TerminalListResult(
    IReadOnlyList<TerminalSessionDto> Sessions);

public sealed record TerminalOutputEvent(
    string SessionId,
    string Data);

public sealed record TerminalExitEvent(
    string SessionId,
    int ExitCode);

public sealed record TerminalCommandEntryDto(
    long Id,
    string CommandLine,
    string Cwd,
    string Status,
    int? ExitCode,
    long StartedAtUnixMs,
    long? FinishedAtUnixMs,
    string Output,
    int ByteLength,
    bool Truncated);

public sealed record TerminalTrackerSnapshotDto(
    string SessionId,
    string Phase,
    string Cwd,
    int? LastExitCode,
    IReadOnlyList<TerminalCommandEntryDto> Commands,
    TerminalCommandEntryDto? ActiveCommand,
    long TotalBytes,
    int MaxEntries,
    long MaxTotalBytes,
    int RejectedCount,
    int EvictedCount);
