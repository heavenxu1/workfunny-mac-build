using WorkFunny.Contracts.Dto;
using WorkFunny.Platform.Abstractions;

namespace WorkFunny.Engine.Terminal;

/// <summary>
/// Platform-neutral contract for an interactive terminal session managed by <see cref="TerminalManager"/>.
/// Implemented by <see cref="ConPtySession"/> on Windows and <see cref="PosixPtySession"/> on macOS/Linux.
/// </summary>
public interface ITerminalSession : IDisposable
{
    string SessionId { get; }
    string Shell { get; }
    string Cwd { get; }
    int Cols { get; }
    int Rows { get; }
    string Osc633Nonce { get; }
    DateTimeOffset CreatedAtUtc { get; }
    ShellCommandTracker Tracker { get; }
    bool IsRunning { get; }

    void Write(string data);
    void Resize(int cols, int rows);
    TerminalSessionDto ToDto();
}
