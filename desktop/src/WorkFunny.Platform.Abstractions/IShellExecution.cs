namespace WorkFunny.Platform.Abstractions;

public sealed record ShellExecutionRequest(
    string WorkspaceRoot,
    string Command,
    int TimeoutSeconds = 60,
    IReadOnlyCollection<string>? EnvAllowlist = null,
    Action<string>? OnProgress = null,
    string? WorkingDirectoryOverride = null);

public sealed record ShellExecutionResult(
    int ExitCode,
    string Output,
    bool TimedOut,
    bool Truncated,
    string ShellKind = "powershell");

/// <summary>
/// Cross-platform shell execution abstraction (PowerShell/CMD on Windows, sh/bash/zsh on POSIX).
/// </summary>
public interface IShellExecutor
{
    Task<ShellExecutionResult> ExecuteAsync(ShellExecutionRequest request, CancellationToken ct = default);
}

public sealed record ShellCommandAnalysis(
    string OriginalCommand,
    IReadOnlyList<string> NormalizedCommands,
    IReadOnlyList<string> RedirectWritePaths,
    bool HasDynamicInvocation,
    bool HasObfuscation,
    bool HasInvalidEncoding,
    bool IsFailClosed,
    bool HasNetworkCapability,
    bool IsDestructive,
    bool RequiresConfirmation,
    string RiskLevel,
    IReadOnlyList<string> Findings)
{
    public bool IsReadOnlySafe =>
        !RequiresConfirmation &&
        !HasDynamicInvocation &&
        !HasObfuscation &&
        !HasInvalidEncoding &&
        !IsFailClosed &&
        !HasNetworkCapability &&
        !IsDestructive &&
        RedirectWritePaths.Count == 0;
}

/// <summary>
/// Fail-closed shell command AST/lexer analyzer classifying obfuscation, dynamic invocation,
/// network capability, destructive operations, and redirect write targets.
/// </summary>
public interface IShellCommandAnalyzer
{
    ShellCommandAnalysis Analyze(string command);
}
