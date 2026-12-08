namespace WorkFunny.Platform.Abstractions;

public sealed record ShellCommandRecord(
    string CommandId,
    string CommandText,
    string? WorkingDirectory,
    int? ExitCode,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    bool NonceVerified);

public sealed record ShellCommandTrackOptions
{
    public const int DefaultMaxCommandEntries = 1000;
    public const long DefaultMaxBufferBytes = 16L * 1024 * 1024;

    public int MaxCommandEntries { get; init; } = DefaultMaxCommandEntries;
    public long MaxBufferBytes { get; init; } = DefaultMaxBufferBytes;
}

/// <summary>
/// Tracks persistent interactive terminal command boundaries (<c>OSC 633;E</c>/<c>OSC 633;D</c>)
/// with per-session nonce verification and bounded output buffering.
/// </summary>
public interface IShellCommandTracker
{
    IReadOnlyList<ShellCommandRecord> GetHistory();

    void RecordCommandStart(string commandId, string commandText, string? workingDirectory);

    bool TryCompleteCommand(string commandId, int exitCode, string nonce, string expectedNonce);

    void AppendOutput(string commandId, ReadOnlySpan<char> outputChunk);

    void Clear();
}
