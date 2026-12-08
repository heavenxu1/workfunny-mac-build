using System.Collections;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Tools;
using WorkFunny.Platform.Abstractions;

namespace WorkFunny.Engine.Terminal;

/// <summary>
/// Manages a single Windows ConPTY pseudo-terminal session backed by a <see cref="WindowsJobObject"/>
/// for guaranteed process-tree cleanup and <see cref="ShellCommandTracker"/> for nonce-verified OSC 633 tracking.
/// </summary>
public sealed class ConPtySession : ITerminalSession
{
    internal const string InitScriptSearchPattern = "wf-osc633-*.ps1";

    private static readonly HashSet<string> AllowedShells = new(StringComparer.OrdinalIgnoreCase)
    {
        "pwsh",
        "pwsh.exe",
        "powershell",
        "powershell.exe",
        "cmd",
        "cmd.exe"
    };

    private readonly Lock _writeLock = new();
    private readonly Lock _resizeLock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Action<string, string>? _onOutput;
    private readonly Action<string, int>? _onExit;
    private readonly string? _initScriptPath;
    private readonly WindowsJobObject _jobObject;
    private readonly SafePseudoConsoleHandle _pseudoConsole;
    private readonly SafeKernelHandle _processHandle;
    private readonly FileStream _inputStream;
    private readonly FileStream _outputStream;
    private readonly Task _readerTask;

    private int _cols;
    private int _rows;
    private int _isRunning = 1;
    private int? _exitCode;
    private int _disposed;

    private ConPtySession(
        string sessionId,
        string shell,
        string cwd,
        int cols,
        int rows,
        string osc633Nonce,
        string? initScriptPath,
        WindowsJobObject jobObject,
        SafePseudoConsoleHandle pseudoConsole,
        SafeKernelHandle processHandle,
        FileStream inputStream,
        FileStream outputStream,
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

        _initScriptPath = initScriptPath;
        _jobObject = jobObject;
        _pseudoConsole = pseudoConsole;
        _processHandle = processHandle;
        _inputStream = inputStream;
        _outputStream = outputStream;
        _onOutput = onOutput;
        _onExit = onExit;

        _readerTask = Task.Run(ReadOutputLoop);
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
    public int? ExitCode => _exitCode;
    internal string? InitScriptPath => _initScriptPath;

    public static ConPtySession Start(
        string cwd,
        string? shell = null,
        int cols = 120,
        int rows = 30,
        Action<string, string>? onOutput = null,
        Action<string, int>? onExit = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("ConPTY terminal sessions are only supported on Windows.");
        }

        if (string.IsNullOrWhiteSpace(cwd) || !Directory.Exists(cwd))
        {
            throw new DirectoryNotFoundException($"Terminal working directory does not exist: '{cwd}'.");
        }

        var clampedCols = Math.Clamp(cols <= 0 ? 120 : cols, 1, 1000);
        var clampedRows = Math.Clamp(rows <= 0 ? 30 : rows, 1, 500);

        var sessionId = $"term_{Guid.NewGuid():N}"[..17];
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var resolvedShell = ResolveShellExecutable(shell);
        var isPowerShell = IsPowerShellExecutable(resolvedShell);
        string? initScriptPath = null;

        SafeFileHandle? ptyInputRead = null;
        SafeFileHandle? ptyInputWrite = null;
        SafeFileHandle? ptyOutputRead = null;
        SafeFileHandle? ptyOutputWrite = null;
        SafePseudoConsoleHandle? pseudoConsole = null;
        WindowsJobObject? jobObject = null;
        SafeKernelHandle? processHandle = null;
        SafeKernelHandle? threadHandle = null;
        FileStream? inputStream = null;
        FileStream? outputStream = null;

        var attrListPtr = IntPtr.Zero;
        var attrListInitialized = false;
        var cmdLinePtr = IntPtr.Zero;
        var envPtr = IntPtr.Zero;

        try
        {
            var sa = new ConPtyNative.SecurityAttributes
            {
                nLength = Marshal.SizeOf<ConPtyNative.SecurityAttributes>(),
                lpSecurityDescriptor = IntPtr.Zero,
                bInheritHandle = 0
            };

            if (!ConPtyNative.CreatePipe(out ptyInputRead, out ptyInputWrite, ref sa, 0) ||
                !ConPtyNative.CreatePipe(out ptyOutputRead, out ptyOutputWrite, ref sa, 0))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to create ConPTY pipes.");
            }

            var size = new ConPtyNative.Coord
            {
                X = checked((short)clampedCols),
                Y = checked((short)clampedRows)
            };

            var hr = ConPtyNative.CreatePseudoConsole(size, ptyInputRead, ptyOutputWrite, 0, out var rawPseudoConsole);
            if (hr != 0 || rawPseudoConsole == IntPtr.Zero)
            {
                throw new Win32Exception(hr, $"CreatePseudoConsole failed with HRESULT 0x{hr:X8}.");
            }

            pseudoConsole = new SafePseudoConsoleHandle(rawPseudoConsole);

            // Close child-side pipe ends in parent immediately so ClosePseudoConsole cleanly triggers EOF on ptyOutputRead.
            ptyInputRead.Dispose();
            ptyInputRead = null;
            ptyOutputWrite.Dispose();
            ptyOutputWrite = null;

            if (isPowerShell)
            {
                initScriptPath = WritePowerShellIntegrationScript(sessionId);
            }

            var commandLine = BuildShellCommandLine(resolvedShell, initScriptPath);

            nuint attrListSize = 0;
            ConPtyNative.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attrListSize);
            if (attrListSize == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "InitializeProcThreadAttributeList size query failed.");
            }

            attrListPtr = Marshal.AllocHGlobal((nint)attrListSize);
            if (!ConPtyNative.InitializeProcThreadAttributeList(attrListPtr, 1, 0, ref attrListSize))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "InitializeProcThreadAttributeList failed.");
            }
            attrListInitialized = true;

            if (!ConPtyNative.UpdateProcThreadAttribute(
                    attrListPtr,
                    0,
                    ConPtyNative.ProcThreadAttributePseudoConsole,
                    pseudoConsole.DangerousGetHandle(),
                    (nuint)IntPtr.Size,
                    IntPtr.Zero,
                    IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "UpdateProcThreadAttribute(PSEUDOCONSOLE) failed.");
            }

            var startupInfo = new ConPtyNative.StartupInfoExW
            {
                StartupInfo = new ConPtyNative.StartupInfoW
                {
                    cb = Marshal.SizeOf<ConPtyNative.StartupInfoExW>(),
                    dwFlags = ConPtyNative.StartfUseStdHandles
                },
                lpAttributeList = attrListPtr
            };

            var envBlock = BuildScrubbedEnvironment(cwd, nonce);
            envPtr = MarshalUnicodeEnvironmentBlock(envBlock);
            cmdLinePtr = Marshal.StringToHGlobalUni(commandLine);

            jobObject = new WindowsJobObject();

            const uint creationFlags = ConPtyNative.CreateSuspended
                | ConPtyNative.ExtendedStartupInfoPresent
                | ConPtyNative.CreateUnicodeEnvironment;

            if (!ConPtyNative.CreateProcessW(
                    IntPtr.Zero,
                    cmdLinePtr,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    bInheritHandles: false,
                    creationFlags,
                    envPtr,
                    cwd,
                    ref startupInfo,
                    out var procInfo))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"CreateProcessW failed for shell '{resolvedShell}'.");
            }

            processHandle = new SafeKernelHandle(procInfo.hProcess);
            threadHandle = new SafeKernelHandle(procInfo.hThread);

            jobObject.TryAssignProcessHandle(procInfo.hProcess, out _);

            if (ConPtyNative.ResumeThread(threadHandle) == uint.MaxValue)
            {
                var err = Marshal.GetLastWin32Error();
                ConPtyNative.TerminateProcess(processHandle, 1);
                throw new Win32Exception(err, "ResumeThread failed for ConPTY shell process.");
            }

            threadHandle.Dispose();
            threadHandle = null;

            inputStream = new FileStream(ptyInputWrite, FileAccess.Write, bufferSize: 4096, isAsync: false);
            ptyInputWrite = null;

            outputStream = new FileStream(ptyOutputRead, FileAccess.Read, bufferSize: 4096, isAsync: false);
            ptyOutputRead = null;

            var session = new ConPtySession(
                sessionId,
                resolvedShell,
                cwd,
                clampedCols,
                clampedRows,
                nonce,
                initScriptPath,
                jobObject,
                pseudoConsole,
                processHandle,
                inputStream,
                outputStream,
                onOutput,
                onExit);

            // Ownership transferred to ConPtySession
            jobObject = null;
            pseudoConsole = null;
            processHandle = null;
            inputStream = null;
            outputStream = null;
            initScriptPath = null;

            return session;
        }
        finally
        {
            if (attrListInitialized && attrListPtr != IntPtr.Zero)
            {
                ConPtyNative.DeleteProcThreadAttributeList(attrListPtr);
            }
            if (attrListPtr != IntPtr.Zero) Marshal.FreeHGlobal(attrListPtr);
            if (cmdLinePtr != IntPtr.Zero) Marshal.FreeHGlobal(cmdLinePtr);
            if (envPtr != IntPtr.Zero) Marshal.FreeHGlobal(envPtr);

            threadHandle?.Dispose();
            inputStream?.Dispose();
            outputStream?.Dispose();
            ptyInputRead?.Dispose();
            ptyInputWrite?.Dispose();
            ptyOutputRead?.Dispose();
            ptyOutputWrite?.Dispose();
            pseudoConsole?.Dispose();
            processHandle?.Dispose();
            jobObject?.Dispose();

            if (!string.IsNullOrEmpty(initScriptPath))
            {
                TryDeleteFile(initScriptPath);
            }
        }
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
            ExitCode);

    public void Write(string data)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrEmpty(data))
        {
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(data);
        lock (_writeLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(ConPtySession));
            }

            _inputStream.Write(bytes, 0, bytes.Length);
            _inputStream.Flush();
        }
    }

    public void Resize(int cols, int rows)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var clampedCols = Math.Clamp(cols, 1, 1000);
        var clampedRows = Math.Clamp(rows, 1, 500);

        lock (_resizeLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            var size = new ConPtyNative.Coord
            {
                X = checked((short)clampedCols),
                Y = checked((short)clampedRows)
            };

            var hr = ConPtyNative.ResizePseudoConsole(_pseudoConsole, size);
            if (hr != 0)
            {
                throw new Win32Exception(hr, $"ResizePseudoConsole failed with HRESULT 0x{hr:X8}.");
            }

            Volatile.Write(ref _cols, clampedCols);
            Volatile.Write(ref _rows, clampedRows);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _isRunning, 0);

        try
        {
            _cts.Cancel();
        }
        catch
        {
        }

        lock (_writeLock)
        {
            try { _inputStream.Dispose(); } catch { }
        }

        lock (_resizeLock)
        {
            try { _pseudoConsole.Dispose(); } catch { }
        }

        try { _jobObject.Dispose(); } catch { }

        try
        {
            if (!_readerTask.IsCompleted)
            {
                _readerTask.Wait(TimeSpan.FromMilliseconds(500));
            }
        }
        catch
        {
        }

        try { _outputStream.Dispose(); } catch { }
        try { _processHandle.Dispose(); } catch { }
        try { _cts.Dispose(); } catch { }

        if (!string.IsNullOrEmpty(_initScriptPath))
        {
            TryDeleteFile(_initScriptPath);
        }
    }

    private void ReadOutputLoop()
    {
        var buffer = new byte[4096];
        var decoder = Encoding.UTF8.GetDecoder();
        var charBuffer = new char[4096];

        try
        {
            while (!_cts.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                var bytesRead = _outputStream.Read(buffer, 0, buffer.Length);
                if (bytesRead <= 0)
                {
                    break;
                }

                var charCount = decoder.GetChars(buffer, 0, bytesRead, charBuffer, 0, flush: false);
                if (charCount <= 0)
                {
                    continue;
                }

                var text = new string(charBuffer, 0, charCount);
                Tracker.Feed(text);
                _onOutput?.Invoke(SessionId, text);
            }

            var tailChars = decoder.GetChars(Array.Empty<byte>(), 0, 0, charBuffer, 0, flush: true);
            if (tailChars > 0)
            {
                var tailText = new string(charBuffer, 0, tailChars);
                Tracker.Feed(tailText);
                _onOutput?.Invoke(SessionId, tailText);
            }
        }
        catch
        {
            // Pipe closed or session disposed.
        }
        finally
        {
            var exitCode = ReadProcessExitCode();
            _exitCode = exitCode;
            Interlocked.Exchange(ref _isRunning, 0);
            if (Volatile.Read(ref _disposed) == 0)
            {
                _onExit?.Invoke(SessionId, exitCode);
            }
        }
    }

    private int ReadProcessExitCode()
    {
        try
        {
            if (!_processHandle.IsInvalid && !_processHandle.IsClosed)
            {
                ConPtyNative.WaitForSingleObject(_processHandle, 150);
                if (ConPtyNative.GetExitCodeProcess(_processHandle, out var rawCode) &&
                    rawCode != ConPtyNative.StillActive)
                {
                    return unchecked((int)rawCode);
                }
            }
        }
        catch
        {
        }

        return 0;
    }

    private static string ResolveShellExecutable(string? requestedShell)
    {
        if (string.IsNullOrWhiteSpace(requestedShell))
        {
            return IsExecutableOnPath("pwsh.exe") ? "pwsh.exe" : "powershell.exe";
        }

        var trimmed = requestedShell.Trim();
        if (!AllowedShells.Contains(trimmed))
        {
            throw new ArgumentException($"Unsupported shell '{requestedShell}'. Allowed shells: pwsh, powershell, cmd.");
        }

        return trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : trimmed + ".exe";
    }

    private static bool IsPowerShellExecutable(string shellExe)
        => shellExe.Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase) ||
           shellExe.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase);

    private static bool IsExecutableOnPath(string exeName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return false;
        }

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), exeName);
                if (File.Exists(candidate))
                {
                    return true;
                }
            }
            catch
            {
            }
        }

        return false;
    }

    private static string WritePowerShellIntegrationScript(string sessionId)
    {
        var path = Path.Combine(Path.GetTempPath(), $"wf-osc633-{sessionId}.ps1");
        const string script = """
            $global:__wfOscNonce = $env:WORKFUNNY_OSC633_NONCE
            Remove-Item Env:WORKFUNNY_OSC633_NONCE -ErrorAction SilentlyContinue
            $global:__wfPromptReady = $false
            function global:prompt {
                $ok = $?
                $ec = $global:LASTEXITCODE
                $code = if ($ok) { 0 } elseif ($null -ne $ec -and $ec -ne 0) { $ec } else { 1 }
                $esc = [char]27
                $bel = [char]7
                if ($global:__wfPromptReady) {
                    [Console]::Write("$esc]633;D;$code;$global:__wfOscNonce$bel")
                } else {
                    $global:__wfPromptReady = $true
                }
                $cwdRaw = $executionContext.SessionState.Path.CurrentLocation.Path
                $cwdEsc = $cwdRaw.Replace('\', '\\').Replace(';', '\x3b')
                [Console]::Write("$esc]633;P;Cwd=$cwdEsc$bel$esc]633;A$bel")
                $promptText = "PS $cwdRaw$('>' * ($nestedPromptLevel + 1)) "
                $global:LASTEXITCODE = $ec
                return "$promptText$esc]633;B$bel"
            }
            try {
                if (Get-Module PSReadLine) {
                    Set-PSReadLineKeyHandler -Key Enter -ScriptBlock {
                        $line = $null
                        $cursor = $null
                        [Microsoft.PowerShell.PSConsoleReadLine]::GetBufferState([ref]$line, [ref]$cursor)
                        if ($null -ne $line) {
                            $escaped = $line.Replace('\', '\\').Replace(';', '\x3b').Replace("`r", '').Replace("`n", '\x0a')
                            $esc = [char]27
                            $bel = [char]7
                            [Console]::Write("$esc]633;E;$escaped;$global:__wfOscNonce$bel$esc]633;C$bel")
                        }
                        [Microsoft.PowerShell.PSConsoleReadLine]::AcceptLine()
                    }
                }
            } catch {}
            """;

        File.WriteAllText(path, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    private static string BuildShellCommandLine(string shellExe, string? initScriptPath)
    {
        if (!string.IsNullOrEmpty(initScriptPath))
        {
            return $"\"{shellExe}\" -NoLogo -NoExit -ExecutionPolicy Bypass -File \"{initScriptPath}\"";
        }

        return $"\"{shellExe}\"";
    }

    private static Dictionary<string, string?> BuildScrubbedEnvironment(string cwd, string nonce)
    {
        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string k && !string.IsNullOrWhiteSpace(k))
            {
                env[k] = entry.Value?.ToString();
            }
        }

        EnvironmentScrubber.ScrubDictionary(env, new EnvScrubOptions { WorkspaceRoot = cwd });
        env["TERM"] = "xterm-256color";
        env["TERM_PROGRAM"] = "WorkFunny";
        env["COLORTERM"] = "truecolor";
        env["WORKFUNNY_OSC633_NONCE"] = nonce;
        return env;
    }

    private static IntPtr MarshalUnicodeEnvironmentBlock(Dictionary<string, string?> environment)
    {
        var sb = new StringBuilder();
        foreach (var kv in environment.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value is null)
            {
                continue;
            }

            sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
        }

        sb.Append('\0');
        var chars = sb.ToString().ToCharArray();
        var bytes = Encoding.Unicode.GetBytes(chars);
        var ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return ptr;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}
