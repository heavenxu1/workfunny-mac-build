using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Tools;
using WorkFunny.Platform.Abstractions;

namespace WorkFunny.Engine.Terminal;

/// <summary>
/// Interactive POSIX terminal session for macOS and Linux.
/// Uses macOS/BSD <c>/usr/bin/script</c> when available to allocate a real PTY without brittle native ABI structs,
/// falling back cleanly to a redirected interactive shell process when PTY allocation is unavailable.
/// </summary>
public sealed class PosixPtySession : ITerminalSession
{
    private static readonly HashSet<string> AllowedShells = new(StringComparer.OrdinalIgnoreCase)
    {
        "zsh",
        "/bin/zsh",
        "bash",
        "/bin/bash",
        "sh",
        "/bin/sh"
    };

    private readonly Lock _writeLock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Action<string, string>? _onOutput;
    private readonly Action<string, int>? _onExit;
    private readonly Process _process;
    private readonly StreamWriter _stdinWriter;
    private readonly Task _stdoutTask;
    private readonly Task _stderrTask;
    private readonly Task _exitWatcherTask;

    private int _cols;
    private int _rows;
    private int _isRunning = 1;
    private int? _exitCode;
    private int _disposed;

    private PosixPtySession(
        string sessionId,
        string shell,
        string cwd,
        int cols,
        int rows,
        string osc633Nonce,
        Process process,
        Action<string, string>? onOutput,
        Action<string, int>? onExit)
    {
        SessionId = sessionId;
        Shell = shell;
        Cwd = cwd;
        _cols = cols;
        _rows = rows;
        Osc633Nonce = osc633Nonce;
        CreatedAtUtc = DateTimeOffset.UtcNow;
        Tracker = new ShellCommandTracker(expectedNonce: osc633Nonce);

        _process = process;
        _stdinWriter = process.StandardInput;
        _onOutput = onOutput;
        _onExit = onExit;

        _stdoutTask = Task.Run(() => PumpStreamAsync(process.StandardOutput));
        _stderrTask = Task.Run(() => PumpStreamAsync(process.StandardError));
        _exitWatcherTask = Task.Run(WatchProcessExitAsync);
    }

    public string SessionId { get; }
    public string Shell { get; }
    public string Cwd { get; }
    public int Cols => Volatile.Read(ref _cols);
    public int Rows => Volatile.Read(ref _rows);
    public string Osc633Nonce { get; }
    public DateTimeOffset CreatedAtUtc { get; }
    public ShellCommandTracker Tracker { get; }
    public bool IsRunning => Volatile.Read(ref _isRunning) != 0 && Volatile.Read(ref _disposed) == 0;

    public static string ResolveShellExecutable(string? requestedShell)
    {
        if (!string.IsNullOrWhiteSpace(requestedShell))
        {
            var trimmed = requestedShell.Trim();
            if (!AllowedShells.Contains(trimmed))
            {
                throw new ArgumentException($"Unsupported POSIX shell '{requestedShell}'. Allowed: zsh, bash, sh.", nameof(requestedShell));
            }

            if (Path.IsPathRooted(trimmed) && File.Exists(trimmed))
            {
                return trimmed;
            }

            var rooted = $"/bin/{trimmed}";
            if (File.Exists(rooted))
            {
                return rooted;
            }

            return trimmed;
        }

        if (File.Exists("/bin/zsh"))
        {
            return "/bin/zsh";
        }

        if (File.Exists("/bin/bash"))
        {
            return "/bin/bash";
        }

        return "/bin/sh";
    }

    public static PosixPtySession Start(
        string cwd,
        string? shell = null,
        int cols = 120,
        int rows = 30,
        Action<string, string>? onOutput = null,
        Action<string, int>? onExit = null)
    {
        if (string.IsNullOrWhiteSpace(cwd) || !Directory.Exists(cwd))
        {
            throw new DirectoryNotFoundException($"Terminal working directory does not exist: '{cwd}'.");
        }

        cols = Math.Clamp(cols, 20, 400);
        rows = Math.Clamp(rows, 5, 200);

        var shellExecutable = ResolveShellExecutable(shell);
        var sessionId = $"term_{Guid.NewGuid():N}"[..17];
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        var useMacScriptPty = OperatingSystem.IsMacOS() && File.Exists("/usr/bin/script");
        var psi = new ProcessStartInfo
        {
            FileName = useMacScriptPty ? "/usr/bin/script" : shellExecutable,
            WorkingDirectory = cwd,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (useMacScriptPty)
        {
            // macOS BSD script: script -q /dev/null <shell> -l
            psi.ArgumentList.Add("-q");
            psi.ArgumentList.Add("/dev/null");
            psi.ArgumentList.Add(shellExecutable);
            psi.ArgumentList.Add("-l");
        }
        else if (shellExecutable.EndsWith("zsh", StringComparison.OrdinalIgnoreCase) ||
                 shellExecutable.EndsWith("bash", StringComparison.OrdinalIgnoreCase))
        {
            psi.ArgumentList.Add("-i");
        }

        EnvironmentScrubber.Scrub(psi, cwd);
        psi.Environment["TERM"] = "xterm-256color";
        psi.Environment["COLORTERM"] = "truecolor";
        psi.Environment["COLUMNS"] = cols.ToString();
        psi.Environment["LINES"] = rows.ToString();
        psi.Environment["LANG"] = "en_US.UTF-8";
        psi.Environment["LC_ALL"] = "en_US.UTF-8";

        var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start POSIX terminal process '{psi.FileName}'.");

        return new PosixPtySession(
            sessionId,
            Path.GetFileName(shellExecutable),
            cwd,
            cols,
            rows,
            nonce,
            process,
            onOutput,
            onExit);
    }

    public void Write(string data)
    {
        if (string.IsNullOrEmpty(data) || !IsRunning)
        {
            return;
        }

        lock (_writeLock)
        {
            if (!IsRunning)
            {
                return;
            }

            try
            {
                _stdinWriter.Write(data);
                _stdinWriter.Flush();
            }
            catch (IOException)
            {
                // Terminal closed concurrently.
            }
            catch (ObjectDisposedException)
            {
                // Terminal disposed concurrently.
            }
        }
    }

    public void Resize(int cols, int rows)
    {
        cols = Math.Clamp(cols, 20, 400);
        rows = Math.Clamp(rows, 5, 200);
        Volatile.Write(ref _cols, cols);
        Volatile.Write(ref _rows, rows);
    }

    public TerminalSessionDto ToDto()
        => new(
            SessionId,
            Shell,
            Cwd,
            Cols,
            Rows,
            Osc633Nonce,
            CreatedAtUtc,
            IsRunning,
            _exitCode);

    private async Task PumpStreamAsync(StreamReader reader)
    {
        var buffer = new char[4096];
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var read = await reader.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                var chunk = new string(buffer, 0, read);
                Tracker.Feed(chunk);
                _onOutput?.Invoke(SessionId, chunk);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown.
        }
        catch (IOException)
        {
            // Stream closed on exit.
        }
        catch (ObjectDisposedException)
        {
            // Disposed during teardown.
        }
    }

    private async Task WatchProcessExitAsync()
    {
        try
        {
            await _process.WaitForExitAsync(_cts.Token).ConfigureAwait(false);
            var code = _process.HasExited ? _process.ExitCode : -1;
            _exitCode = code;
            if (Interlocked.Exchange(ref _isRunning, 0) == 1)
            {
                _onExit?.Invoke(SessionId, code);
            }
        }
        catch (OperationCanceledException)
        {
            // Disposed before exit.
        }
        catch
        {
            if (Interlocked.Exchange(ref _isRunning, 0) == 1)
            {
                _onExit?.Invoke(SessionId, -1);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _isRunning, 0);
        try { _cts.Cancel(); } catch { }
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch { }

        try { _stdinWriter.Dispose(); } catch { }
        try { _process.Dispose(); } catch { }
        try { _cts.Dispose(); } catch { }
    }
}
