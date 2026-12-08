using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;

namespace WorkFunny.Engine.Tools;

public enum PermissionDecision
{
    Allowed,
    NeedsConfirmation,
    Denied
}

public sealed record PermissionCheckResult(PermissionDecision Decision, string? Reason = null);

public sealed record ToolConfirmResult(
    bool Approved,
    string Scope = "once",
    string? SelectedRule = null,
    string? DenyFeedback = null);

/// <summary>
/// Permission guard enforcing canonical modes (plan / read_only / default / accept_edits / auto_execute / dont_ask)
/// with interactive confirmation support.
/// </summary>
public sealed partial class PermissionGuard
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ToolConfirmResult>> _pending = new();

    public event Action<RpcEvent>? EventEmitted;

    public static PermissionCheckResult CheckFileAccess(string mode, string workspaceRoot, string targetPath, bool isWrite)
    {
        var normalizedMode = PermissionModes.Normalize(mode);
        var insideWorkspace = IsInsideDirectory(workspaceRoot, targetPath);

        if (!isWrite)
        {
            if (insideWorkspace)
            {
                return new PermissionCheckResult(PermissionDecision.Allowed);
            }

            if (normalizedMode == PermissionModes.DontAsk)
            {
                return new PermissionCheckResult(PermissionDecision.Denied, "DontAsk mode does not allow reading files outside the active workspace.");
            }

            return new PermissionCheckResult(PermissionDecision.NeedsConfirmation, "Reading a file outside the active workspace requires confirmation.");
        }

        if (normalizedMode is PermissionModes.ReadOnly or PermissionModes.Plan)
        {
            return new PermissionCheckResult(PermissionDecision.Denied, $"{normalizedMode} mode does not allow modifying files.");
        }

        if (insideWorkspace)
        {
            return new PermissionCheckResult(PermissionDecision.Allowed);
        }

        if (normalizedMode == PermissionModes.DontAsk)
        {
            return new PermissionCheckResult(PermissionDecision.Denied, "DontAsk mode does not allow modifying files outside the active workspace.");
        }

        return new PermissionCheckResult(PermissionDecision.NeedsConfirmation, "Modifying a file outside the active workspace requires confirmation.");
    }

    public static PermissionCheckResult CheckCommand(string mode, string command)
    {
        var normalizedMode = PermissionModes.Normalize(mode);
        if (normalizedMode is PermissionModes.ReadOnly or PermissionModes.Plan)
        {
            return new PermissionCheckResult(PermissionDecision.Denied, $"{normalizedMode} mode does not allow running terminal commands.");
        }

        if (normalizedMode == PermissionModes.AutoExecute)
        {
            return new PermissionCheckResult(PermissionDecision.Allowed);
        }

        if (IsHighRiskCommand(command))
        {
            if (normalizedMode == PermissionModes.DontAsk)
            {
                return new PermissionCheckResult(PermissionDecision.Denied, "DontAsk mode blocks high-risk commands.");
            }

            return new PermissionCheckResult(PermissionDecision.NeedsConfirmation, "High-risk command requires user confirmation.");
        }

        return new PermissionCheckResult(PermissionDecision.Allowed);
    }

    public static PermissionCheckResult CheckWebFetch(string mode, string url)
    {
        var normalizedMode = PermissionModes.Normalize(mode);
        if (normalizedMode == PermissionModes.AutoExecute)
        {
            return new PermissionCheckResult(PermissionDecision.Allowed);
        }

        if (normalizedMode == PermissionModes.DontAsk)
        {
            return new PermissionCheckResult(PermissionDecision.Denied, "DontAsk mode does not allow unapproved external web_fetch requests.");
        }

        return new PermissionCheckResult(
            PermissionDecision.NeedsConfirmation,
            $"Fetching external URL '{url}' requires user confirmation.");
    }

    public static PermissionCheckResult CheckMcpTool(string mode, string qualifiedToolName)
    {
        var normalizedMode = PermissionModes.Normalize(mode);
        if (!IsDangerousMcpTool(qualifiedToolName))
        {
            return new PermissionCheckResult(PermissionDecision.Allowed);
        }

        if (normalizedMode is PermissionModes.ReadOnly or PermissionModes.Plan)
        {
            return new PermissionCheckResult(
                PermissionDecision.Denied,
                $"{normalizedMode} mode does not allow mutating or outbound MCP tool '{qualifiedToolName}'.");
        }

        if (normalizedMode == PermissionModes.DontAsk)
        {
            return new PermissionCheckResult(
                PermissionDecision.Denied,
                $"DontAsk mode blocks mutating or outbound MCP tool '{qualifiedToolName}'.");
        }

        if (normalizedMode == PermissionModes.AutoExecute)
        {
            return new PermissionCheckResult(PermissionDecision.Allowed);
        }

        return new PermissionCheckResult(
            PermissionDecision.NeedsConfirmation,
            $"MCP tool '{qualifiedToolName}' may modify data or send external messages and requires confirmation.");
    }

    private static readonly HashSet<string> DangerousMcpActionTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "write", "create", "update", "edit", "modify", "insert", "upsert", "append", "patch", "put", "post",
        "set", "add", "delete", "del", "remove", "drop", "truncate", "clear", "purge", "destroy",
        "send", "reply", "publish", "broadcast", "notify", "email",
        "exec", "execute", "run", "eval", "submit", "transfer", "pay"
    };

    public static bool IsDangerousMcpTool(string qualifiedToolName)
    {
        if (string.IsNullOrWhiteSpace(qualifiedToolName))
        {
            return false;
        }

        // Extract action segment after mcp__<server>__ when present
        var actionPart = qualifiedToolName;
        if (qualifiedToolName.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase))
        {
            var rest = qualifiedToolName["mcp__".Length..];
            var sep = rest.IndexOf("__", StringComparison.Ordinal);
            actionPart = sep >= 0 ? rest[(sep + 2)..] : rest;
        }

        foreach (var token in SplitIdentifierTokens(actionPart))
        {
            if (DangerousMcpActionTokens.Contains(token))
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<string> SplitIdentifierTokens(string identifier)
    {
        var start = 0;
        for (var i = 0; i < identifier.Length; i++)
        {
            var ch = identifier[i];
            if (ch is '_' or '-' or '.' or ' ' or '/' or ':')
            {
                if (i > start)
                {
                    yield return identifier[start..i];
                }
                start = i + 1;
                continue;
            }

            if (i > start && char.IsUpper(ch))
            {
                var prev = identifier[i - 1];
                var nextIsLower = i + 1 < identifier.Length && char.IsLower(identifier[i + 1]);
                if (char.IsLower(prev) || char.IsDigit(prev) || (char.IsUpper(prev) && nextIsLower))
                {
                    yield return identifier[start..i];
                    start = i;
                }
            }
        }

        if (start < identifier.Length)
        {
            yield return identifier[start..];
        }
    }

    public static string MinPrivilege(string? parentMode, string? requestedMode)
    {
        var parent = PermissionModes.Normalize(parentMode);
        var requested = PermissionModes.Normalize(requestedMode);

        if (parent is PermissionModes.Plan or PermissionModes.ReadOnly)
        {
            return parent;
        }

        if (parent == PermissionModes.DontAsk)
        {
            return requested is PermissionModes.Plan or PermissionModes.ReadOnly
                ? requested
                : PermissionModes.DontAsk;
        }

        return GetPrivilegeRank(requested) <= GetPrivilegeRank(parent) ? requested : parent;
    }

    private static int GetPrivilegeRank(string canonicalMode) => canonicalMode switch
    {
        PermissionModes.Plan => 0,
        PermissionModes.ReadOnly => 1,
        PermissionModes.Default => 2,
        PermissionModes.DontAsk => 2,
        PermissionModes.AcceptEdits => 3,
        PermissionModes.AutoExecute => 4,
        _ => 2
    };

    public static bool IsInsideDirectory(string rootDir, string targetPath)
    {
        var root = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var target = Path.GetFullPath(targetPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (string.Equals(root, target, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsHighRiskCommand(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        return HighRiskRegex().IsMatch(command);
    }

    public async Task<bool> RequestConfirmationAsync(
        string sessionId,
        string turnId,
        string toolCallId,
        string toolName,
        string reason,
        string target,
        string argumentsJson,
        CancellationToken ct)
    {
        var detailed = await RequestConfirmationDetailedAsync(
            sessionId,
            turnId,
            toolCallId,
            toolName,
            reason,
            target,
            argumentsJson,
            ct: ct).ConfigureAwait(false);
        return detailed.Approved;
    }

    public async Task<ToolConfirmResult> RequestConfirmationDetailedAsync(
        string sessionId,
        string turnId,
        string toolCallId,
        string toolName,
        string reason,
        string target,
        string argumentsJson,
        string riskLevel = "medium",
        bool taintWarning = false,
        string? taintDetail = null,
        IReadOnlyList<string>? suggestedRules = null,
        IReadOnlyList<string>? allowedScopes = null,
        CancellationToken ct = default)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<ToolConfirmResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[requestId] = tcs;

        using var reg = ct.Register(() => tcs.TrySetCanceled(ct));

        EventEmitted?.Invoke(RpcEvent.Create(
            "tool.confirmRequest",
            new ToolConfirmRequestEvent(
                requestId,
                sessionId,
                turnId,
                toolCallId,
                toolName,
                reason,
                target,
                argumentsJson,
                riskLevel,
                taintWarning,
                taintDetail,
                suggestedRules,
                allowedScopes)));

        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(requestId, out _);
        }
    }

    public bool ResolveConfirmation(string requestId, bool approved)
        => ResolveConfirmation(requestId, approved, "once", null, null);

    public bool ResolveConfirmation(
        string requestId,
        bool approved,
        string scope = "once",
        string? selectedRule = null,
        string? denyFeedback = null)
    {
        if (_pending.TryRemove(requestId, out var tcs))
        {
            var normalizedScope = string.IsNullOrWhiteSpace(scope) ? "once" : scope.Trim().ToLowerInvariant();
            return tcs.TrySetResult(new ToolConfirmResult(approved, normalizedScope, selectedRule, denyFeedback));
        }
        return false;
    }

    [GeneratedRegex(
        @"(\brm\s+-[rf]*r[rf]*\b|\bdel\s+/[fqsa]|\brd\s+/s|\brmdir\s+/s|\bformat\s+[a-z]:|\bremove-item\b[^\r\n]*-recurse|\bdiskpart\b|\breg\s+delete\b|\bshutdown\b|\bmkfs\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex HighRiskRegex();
}
