using System.Diagnostics;
using System.Text;
using WorkFunny.Engine.Tools;
using WorkFunny.Platform.Abstractions;

namespace WorkFunny.Engine.Platform;

/// <summary>
/// Cross-platform <see cref="IShellExecutor"/> adapter.
/// Uses <see cref="CommandTool"/> (PowerShell + Windows Job Object) on Windows and
/// <c>/bin/sh</c> with scrubbed environment and bounded output on POSIX platforms.
/// </summary>
public sealed class EngineShellExecutor : IShellExecutor
{
    private readonly CommandTool _commandTool;

    public EngineShellExecutor(CommandTool? commandTool = null)
    {
        _commandTool = commandTool ?? new CommandTool();
    }

    public async Task<ShellExecutionResult> ExecuteAsync(ShellExecutionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Command);

        if (OperatingSystem.IsWindows())
        {
            var result = await _commandTool.RunAsync(
                request.WorkspaceRoot,
                request.Command,
                request.OnProgress,
                request.TimeoutSeconds,
                ct,
                request.EnvAllowlist).ConfigureAwait(false);

            return new ShellExecutionResult(
                result.ExitCode,
                result.Output,
                result.TimedOut,
                result.Truncated,
                ShellKind: "powershell");
        }

        return await ExecutePosixShellAsync(request, ct).ConfigureAwait(false);
    }

    private static async Task<ShellExecutionResult> ExecutePosixShellAsync(
        ShellExecutionRequest request,
        CancellationToken ct)
    {
        var workingDir = string.IsNullOrWhiteSpace(request.WorkingDirectoryOverride)
            ? request.WorkspaceRoot
            : request.WorkingDirectoryOverride;

        var psi = new ProcessStartInfo
        {
            FileName = "/bin/sh",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDir) ? Directory.GetCurrentDirectory() : workingDir,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(request.Command);

        EnvironmentScrubber.Scrub(psi, workingDir, request.EnvAllowlist);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start /bin/sh.");

        var outputBuilder = new StringBuilder();
        var truncated = false;
        var timedOut = false;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (request.TimeoutSeconds > 0)
        {
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(request.TimeoutSeconds));
        }

        async Task PumpAsync(StreamReader reader)
        {
            var buffer = new char[4096];
            while (true)
            {
                var read = await reader.ReadAsync(buffer, timeoutCts.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                var chunk = new string(buffer, 0, read);
                request.OnProgress?.Invoke(chunk);

                lock (outputBuilder)
                {
                    if (outputBuilder.Length + read > CommandTool.MaxOutputChars)
                    {
                        var remaining = Math.Max(0, CommandTool.MaxOutputChars - outputBuilder.Length);
                        if (remaining > 0)
                        {
                            outputBuilder.Append(buffer, 0, remaining);
                        }
                        truncated = true;
                        break;
                    }

                    outputBuilder.Append(buffer, 0, read);
                }
            }
        }

        try
        {
            var stdoutTask = PumpAsync(process.StandardOutput);
            var stderrTask = PumpAsync(process.StandardError);
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            timedOut = true;
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Ignore race on exit.
            }
        }

        var exitCode = timedOut ? -1 : process.ExitCode;
        return new ShellExecutionResult(exitCode, outputBuilder.ToString(), timedOut, truncated, ShellKind: "sh");
    }
}

/// <summary>
/// <see cref="IShellCommandAnalyzer"/> adapter backed by <see cref="PowerShellCommandAnalyzer"/>.
/// </summary>
public sealed class EngineShellCommandAnalyzer : IShellCommandAnalyzer
{
    private readonly PowerShellCommandAnalyzer _inner = new();

    public ShellCommandAnalysis Analyze(string command)
    {
        var result = _inner.Analyze(command);
        return new ShellCommandAnalysis(
            result.OriginalCommand,
            result.NormalizedCommands,
            result.RedirectWritePaths,
            result.HasDynamicInvocation,
            result.HasObfuscation,
            result.HasInvalidEncoding,
            result.IsFailClosed,
            result.HasNetworkCapability,
            result.IsDestructive,
            result.RequiresConfirmation,
            result.RiskLevel,
            result.Findings);
    }
}
