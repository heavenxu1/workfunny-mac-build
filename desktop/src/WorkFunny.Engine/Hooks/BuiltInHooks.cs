using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using WorkFunny.Engine.Context;
using WorkFunny.Engine.Office;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Hooks;

/// <summary>
/// Factory and implementations for the first batch of dual-use built-in InProcess hooks.
/// </summary>
public static class BuiltInHooks
{
    public const string SecretAndPathGuardId = "builtin.security.secret-and-path-guard";
    public const string McpWriteGateId = "builtin.security.mcp-write-gate";
    public const string OfficeDlpOutboundGuardId = "builtin.office.dlp-outbound-guard";
    public const string CommandSafetyRewriteId = "builtin.dev.command-safety-rewrite";
    public const string PostEditQuickCheckId = "builtin.dev.post-edit-quick-check";
    public const string StopDeliveryVerificationId = "builtin.gate.stop-delivery-verification";
    public const string PreCompactAnchorId = "builtin.context.pre-compact-anchor";

    public static IReadOnlyList<HookDefinition> CreateAll(HookifyRuleEngine? hookifyRuleEngine = null)
        => CreateAll(hookifyRuleEngine, officeAuditor: null, officePreSnapshotProvider: null);

    public static IReadOnlyList<HookDefinition> CreateAll(
        HookifyRuleEngine? hookifyRuleEngine,
        OfficeDeliverableAuditor? officeAuditor,
        Func<HookContext, OfficeAuditPreSnapshot?>? officePreSnapshotProvider)
    {
        var list = new List<HookDefinition>
        {
            new()
            {
                Id = SecretAndPathGuardId,
                Event = HookEvent.PreToolUse,
                Matcher = "*",
                ExecutorKind = HookExecutorKind.InProcess,
                FailurePolicy = HookFailurePolicy.FailClosedDeny,
                Handler = new SecretAndPathGuardHook()
            },
            new()
            {
                Id = McpWriteGateId,
                Event = HookEvent.PreToolUse,
                Matcher = "mcp__*",
                ExecutorKind = HookExecutorKind.InProcess,
                FailurePolicy = HookFailurePolicy.FailClosedAsk,
                Handler = new McpWriteGateHook()
            },
            new()
            {
                Id = OfficeDlpOutboundGuardId,
                Event = HookEvent.PreToolUse,
                Matcher = "*",
                ExecutorKind = HookExecutorKind.InProcess,
                FailurePolicy = HookFailurePolicy.FailClosedAsk,
                Handler = new OfficeDlpOutboundGuardHook()
            },
            new()
            {
                Id = CommandSafetyRewriteId,
                Event = HookEvent.PreToolUse,
                Matcher = "run_command",
                ExecutorKind = HookExecutorKind.InProcess,
                FailurePolicy = HookFailurePolicy.FailOpen,
                Handler = new CommandSafetyRewriteHook()
            },
            new()
            {
                Id = PostEditQuickCheckId,
                Event = HookEvent.PostToolUse,
                Matcher = "write_file|edit_file|multi_edit_file",
                ExecutorKind = HookExecutorKind.InProcess,
                FailurePolicy = HookFailurePolicy.FailOpenWithWarning,
                Handler = new PostEditQuickCheckHook()
            },
            new()
            {
                Id = StopDeliveryVerificationId,
                Event = HookEvent.Stop,
                Matcher = "*",
                ExecutorKind = HookExecutorKind.InProcess,
                FailurePolicy = HookFailurePolicy.FailOpenWithWarning,
                Handler = new StopDeliveryVerificationHook()
            },
            new()
            {
                Id = PreCompactAnchorId,
                Event = HookEvent.PreCompact,
                Matcher = "*",
                ExecutorKind = HookExecutorKind.InProcess,
                FailurePolicy = HookFailurePolicy.FailOpen,
                Handler = new PreCompactAnchorHook()
            }
        };

        list.AddRange(BuiltInOfficeHooks.CreateDefinitions(officeAuditor, officePreSnapshotProvider));

        var hookify = hookifyRuleEngine ?? new HookifyRuleEngine();
        foreach (var hookEvent in Enum.GetValues<HookEvent>())
        {
            list.Add(new HookDefinition
            {
                Id = HookifyRuleEngine.DefaultHookId,
                Event = hookEvent,
                Matcher = "*",
                ExecutorKind = HookExecutorKind.InProcess,
                FailurePolicy = HookFailurePolicy.FailOpenWithWarning,
                Handler = hookify
            });
        }

        return list;
    }
}

public sealed partial class SecretAndPathGuardHook : IHookHandler
{
    private static readonly HashSet<string> FileContentTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "write_file",
        "edit_file",
        "multi_edit_file"
    };

    private static readonly HashSet<string> CommandTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "run_command",
        "start_background_command"
    };

    private static readonly HashSet<string> PathArgumentNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "path",
        "filePath",
        "file_path",
        "targetPath",
        "target",
        "copyTemplateTo",
        "sourcePath",
        "destinationPath",
        "outputPath",
        "templatePath",
        "from",
        "to"
    };

    private static readonly HashSet<string> CommandArgumentNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "command",
        "cmd",
        "workingDirectory",
        "cwd",
        "path",
        "target",
        "filePath",
        "file_path"
    };

    private static readonly HashSet<string> PayloadSecretTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "write_file",
        "edit_file",
        "multi_edit_file",
        "run_command",
        "start_background_command",
        "web_fetch",
        "web_search",
        "browser_navigate",
        "browser_act",
        "browser_fill_form",
        "office_write",
        "office_update_excel",
        "office_update_docx",
        "office_update_pptx"
    };

    private static readonly HashSet<string> PlaceholderTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "example",
        "sample",
        "placeholder",
        "changeme",
        "your_api_key",
        "your-api-key",
        "replace_me",
        "dummy",
        "test_only"
    };

    public string HookId => BuiltInHooks.SecretAndPathGuardId;

    public Task<HookExecutionResult> ExecuteAsync(HookContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var l0Probe = BuildL0PathProbe(context);
        if (TryDetectL0SensitivePath(l0Probe, out var pathReason))
        {
            return Task.FromResult(HookExecutionResult.Deny(
                HookId,
                pathReason,
                new[] { new HookDiagnostic(HookId, "error", "L0_SENSITIVE_PATH_BLOCKED", pathReason, context.Target) }));
        }

        var toolName = context.ToolName ?? string.Empty;
        var shouldScanSecrets = PayloadSecretTools.Contains(toolName) ||
            toolName.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase);

        if (shouldScanSecrets && TryDetectSecret(BuildSecretProbe(context), out var secretReason))
        {
            return Task.FromResult(HookExecutionResult.Deny(
                HookId,
                secretReason,
                new[] { new HookDiagnostic(HookId, "error", "SECRET_DETECTED", secretReason, context.Target) }));
        }

        return Task.FromResult(HookExecutionResult.None(HookId));
    }

    private static string BuildL0PathProbe(HookContext context)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(context.Target))
        {
            sb.AppendLine(context.Target);
        }

        var toolName = context.ToolName ?? string.Empty;
        var args = context.TryParseArgumentsElement();
        if (args is null)
        {
            // Never scan unparsed write/edit payload bodies as paths; command/other tools fall back safely.
            if (!FileContentTools.Contains(toolName) && !string.IsNullOrWhiteSpace(context.ArgumentsJson))
            {
                sb.AppendLine(context.ArgumentsJson);
            }
            return sb.ToString();
        }

        if (args.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
        {
            var isCommandTool = CommandTools.Contains(toolName);
            AppendJsonPathProbe(args.Value, isCommandTool, currentPropName: null, sb);
        }

        return sb.ToString();
    }

    private static bool IsPathOrFilePropertyName(string propName, bool isCommandTool)
    {
        if (isCommandTool && CommandArgumentNames.Contains(propName))
        {
            return true;
        }

        return PathArgumentNames.Contains(propName) ||
               propName.EndsWith("path", StringComparison.OrdinalIgnoreCase) ||
               propName.EndsWith("file", StringComparison.OrdinalIgnoreCase) ||
               propName.EndsWith("paths", StringComparison.OrdinalIgnoreCase) ||
               propName.EndsWith("files", StringComparison.OrdinalIgnoreCase);
    }

    private static void AppendJsonPathProbe(
        JsonElement element,
        bool isCommandTool,
        string? currentPropName,
        StringBuilder sb,
        int depth = 0)
    {
        if (depth > 32)
        {
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.String:
            {
                if (!string.IsNullOrEmpty(currentPropName) && IsPathOrFilePropertyName(currentPropName, isCommandTool))
                {
                    var val = element.GetString();
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        sb.AppendLine(val);
                    }
                }
                break;
            }
            case JsonValueKind.Array:
            {
                foreach (var item in element.EnumerateArray())
                {
                    AppendJsonPathProbe(item, isCommandTool, currentPropName, sb, depth + 1);
                }
                break;
            }
            case JsonValueKind.Object:
            {
                foreach (var prop in element.EnumerateObject())
                {
                    AppendJsonPathProbe(prop.Value, isCommandTool, prop.Name, sb, depth + 1);
                }
                break;
            }
        }
    }

    private static string BuildSecretProbe(HookContext context)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(context.Target))
        {
            sb.AppendLine(context.Target);
        }

        var args = context.TryParseArgumentsElement();
        if (args is null)
        {
            if (!string.IsNullOrWhiteSpace(context.ArgumentsJson))
            {
                sb.AppendLine(context.ArgumentsJson);
            }
            return sb.ToString();
        }

        AppendJsonSecretsProbe(args.Value, sb);
        return sb.ToString();
    }

    private static void AppendJsonSecretsProbe(JsonElement element, StringBuilder sb)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
            {
                var s = element.GetString();
                if (!string.IsNullOrWhiteSpace(s))
                {
                    sb.AppendLine(s);
                }
                break;
            }
            case JsonValueKind.Array:
            {
                foreach (var item in element.EnumerateArray())
                {
                    AppendJsonSecretsProbe(item, sb);
                }
                break;
            }
            case JsonValueKind.Object:
            {
                foreach (var prop in element.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        var val = prop.Value.GetString();
                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            sb.Append(prop.Name).Append("=\"").Append(val).AppendLine("\"");
                            sb.AppendLine(val);
                        }
                    }
                    else
                    {
                        AppendJsonSecretsProbe(prop.Value, sb);
                    }
                }
                break;
            }
        }
    }

    internal static bool TryDetectL0SensitivePath(string input, out string reason)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            reason = string.Empty;
            return false;
        }

        try
        {
            // Check .env files (including Windows trailing-dot variants like .env.) while explicitly allowing .env.example / .env.sample / .env.template
            foreach (Match match in EnvFileRegex().Matches(input))
            {
                var token = match.Value.Trim().Trim('"', '\'');
                var fileName = Path.GetFileName(token.TrimEnd('/', '\\'));
                var cleanName = fileName.TrimEnd('.', ' ');
                if (cleanName.Equals(".env.example", StringComparison.OrdinalIgnoreCase) ||
                    cleanName.Equals(".env.sample", StringComparison.OrdinalIgnoreCase) ||
                    cleanName.Equals(".env.template", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                reason = $"Access to L0 protected environment file '{fileName}' is blocked.";
                return true;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Continue with remaining L0 checks
        }

        try
        {
            if (PrivateKeyExtensionRegex().IsMatch(input))
            {
                reason = "Access to L0 protected key/certificate file (.pem/.key/.p12/.pfx) is blocked.";
                return true;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Continue with remaining L0 checks
        }

        try
        {
            if (SshOrAwsPathRegex().IsMatch(input))
            {
                reason = "Access to L0 protected credential directory (~/.ssh or ~/.aws) is blocked.";
                return true;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            if (ContainsSshOrAwsMarker(input))
            {
                reason = "Access to L0 protected credential directory (~/.ssh or ~/.aws) is blocked.";
                return true;
            }
        }

        try
        {
            if (BrowserCredentialRegex().IsMatch(input))
            {
                reason = "Access to L0 protected browser credential store is blocked.";
                return true;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Timeout does not crash tool execution
        }

        reason = string.Empty;
        return false;
    }

    private static bool ContainsSshOrAwsMarker(string input)
        => input.Contains("/.ssh/", StringComparison.OrdinalIgnoreCase) ||
           input.Contains(@"\.ssh\", StringComparison.OrdinalIgnoreCase) ||
           input.Contains("~/.ssh", StringComparison.OrdinalIgnoreCase) ||
           input.Contains("/.aws/", StringComparison.OrdinalIgnoreCase) ||
           input.Contains(@"\.aws\", StringComparison.OrdinalIgnoreCase) ||
           input.Contains("~/.aws", StringComparison.OrdinalIgnoreCase);

    internal static bool TryDetectSecret(string input, out string reason)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            reason = string.Empty;
            return false;
        }

        try
        {
            if (PrivateKeyHeaderRegex().IsMatch(input))
            {
                reason = "Blocked payload containing a private key block (BEGIN PRIVATE KEY).";
                return true;
            }

            if (KnownTokenPrefixRegex().IsMatch(input))
            {
                reason = "Blocked payload containing an API key/token literal (sk-/ghp_/AKIA/xox*).";
                return true;
            }

            foreach (Match match in SecretAssignmentRegex().Matches(input))
            {
                var val = match.Groups["val"].Value.Trim();
                if (val.Length < 20 || IsPlaceholder(val))
                {
                    continue;
                }

                if (ComputeShannonEntropy(val) >= 3.5)
                {
                    reason = "Blocked payload containing a high-entropy secret credential assignment.";
                    return true;
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            reason = string.Empty;
            return false;
        }

        reason = string.Empty;
        return false;
    }

    private static bool IsPlaceholder(string value)
    {
        foreach (var marker in PlaceholderTokens)
        {
            if (value.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return value.Distinct().Count() <= 3;
    }

    private static double ComputeShannonEntropy(string s)
    {
        var counts = new Dictionary<char, int>();
        foreach (var c in s)
        {
            counts[c] = counts.GetValueOrDefault(c) + 1;
        }

        var entropy = 0.0;
        var len = (double)s.Length;
        foreach (var count in counts.Values)
        {
            var p = count / len;
            entropy -= p * Math.Log2(p);
        }

        return entropy;
    }

    [GeneratedRegex(@"(?:^|[\s""':=,;\\/(])(?<file>\.env(?:\.[A-Za-z0-9_-]+)*\.*)(?=$|[\s""',;)/\\])", RegexOptions.IgnoreCase | RegexOptions.Compiled, matchTimeoutMilliseconds: 200)]
    private static partial Regex EnvFileRegex();

    [GeneratedRegex(@"(?:^|[\s""':=,;\\/(])[^\s""'\\/:;,]+\.(?:pem|key|p12|pfx)\.*(?=$|[\s""',;)/\\])", RegexOptions.IgnoreCase | RegexOptions.Compiled, matchTimeoutMilliseconds: 200)]
    private static partial Regex PrivateKeyExtensionRegex();

    [GeneratedRegex(@"(?:~|\$HOME|%USERPROFILE%|[A-Za-z]:|\\|/)[^\r\n""']*?[\\/](?:\.ssh|\.aws)(?:[\\/]|$|\s|""|')|~\.(?:ssh|aws)(?:[\\/]|$|\s|""|')|(?:^|[\s""'=])[\\/]?\.(?:ssh|aws)[\\/]", RegexOptions.IgnoreCase | RegexOptions.Compiled, matchTimeoutMilliseconds: 200)]
    private static partial Regex SshOrAwsPathRegex();

    [GeneratedRegex(@"(?:Chrome|Edge|Brave|Firefox|User Data|Profiles)[\\/][^\r\n""']*(?:Login Data|Cookies|Local State|Web Data|logins\.json|key4\.db)", RegexOptions.IgnoreCase | RegexOptions.Compiled, matchTimeoutMilliseconds: 200)]
    private static partial Regex BrowserCredentialRegex();

    [GeneratedRegex(@"-----BEGIN\s+(?:RSA\s+|EC\s+|DSA\s+|OPENSSH\s+|PGP\s+)?PRIVATE\s+KEY-----", RegexOptions.IgnoreCase | RegexOptions.Compiled, matchTimeoutMilliseconds: 200)]
    private static partial Regex PrivateKeyHeaderRegex();

    [GeneratedRegex(@"\b(?:sk-(?:proj-|ant-)?[A-Za-z0-9_-]{20,}|gh[pousr]_[A-Za-z0-9]{20,}|AKIA[0-9A-Z]{16}|xox[baprs]-[A-Za-z0-9-]{12,}|AIza[0-9A-Za-z_-]{35}|glpat-[A-Za-z0-9_-]{20,})\b", RegexOptions.Compiled, matchTimeoutMilliseconds: 200)]
    private static partial Regex KnownTokenPrefixRegex();

    [GeneratedRegex(@"(?i)(?:api[_-]?key|secret[_-]?key|access[_-]?token|auth[_-]?token|private[_-]?key|password)[""']?\s*[:=]\s*(?:(?<q>[""'])(?<val>[A-Za-z0-9+/_=-]{20,})\k<q>|(?<val>(?:sk-(?:proj-|ant-)?|gh[pousr]_|AKIA|xox[baprs]-|AIza|glpat-)[A-Za-z0-9+/_=-]{16,}))", RegexOptions.Compiled, matchTimeoutMilliseconds: 200)]
    private static partial Regex SecretAssignmentRegex();
}

public sealed class McpWriteGateHook : IHookHandler
{
    public string HookId => BuiltInHooks.McpWriteGateId;

    public Task<HookExecutionResult> ExecuteAsync(HookContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var toolName = context.ToolName ?? string.Empty;
        if (!toolName.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(HookExecutionResult.None(HookId));
        }

        if (!PermissionGuard.IsDangerousMcpTool(toolName))
        {
            return Task.FromResult(HookExecutionResult.None(HookId));
        }

        var reason = $"Mutating or outbound MCP tool '{toolName}' requires user confirmation.";
        return Task.FromResult(HookExecutionResult.Ask(
            HookId,
            reason,
            new[] { new HookDiagnostic(HookId, "warning", "MCP_WRITE_CONFIRMATION_REQUIRED", reason, context.Target) }));
    }
}

public sealed partial class OfficeDlpOutboundGuardHook : IHookHandler
{
    public string HookId => BuiltInHooks.OfficeDlpOutboundGuardId;

    public Task<HookExecutionResult> ExecuteAsync(HookContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (!IsOutboundToolCall(context))
        {
            return Task.FromResult(HookExecutionResult.None(HookId));
        }

        var payload = $"{context.Target}\n{context.ArgumentsJson}";
        if (string.IsNullOrWhiteSpace(payload))
        {
            return Task.FromResult(HookExecutionResult.None(HookId));
        }

        var findings = new List<string>();

        try
        {
            var idMatches = ChineseIdRegex().Matches(payload);
            if (idMatches.Count > 0)
            {
                findings.Add($"Chinese 18-digit ID number(s) detected ({idMatches.Count})");
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Continue remaining DLP checks
        }

        try
        {
            var cardCount = 0;
            foreach (Match match in BankCardRegex().Matches(payload))
            {
                var digits = match.Value;
                if (IsPlausibleBankCard(digits))
                {
                    cardCount++;
                }
            }
            if (cardCount > 0)
            {
                findings.Add($"Bank card number(s) detected ({cardCount})");
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Continue remaining DLP checks
        }

        try
        {
            if (ConfidentialityMarkerRegex().IsMatch(payload))
            {
                findings.Add("Salary/confidentiality marker detected (薪资/工资表/机密/绝密)");
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Continue
        }

        if (findings.Count == 0)
        {
            return Task.FromResult(HookExecutionResult.None(HookId));
        }

        var reason = $"Outbound DLP guard triggered for '{context.ToolName}': {string.Join("; ", findings)}. Confirmation required before sending externally.";
        return Task.FromResult(HookExecutionResult.Ask(
            HookId,
            reason,
            new[] { new HookDiagnostic(HookId, "warning", "OFFICE_DLP_OUTBOUND_DETECTED", reason, context.Target) }));
    }

    private static bool IsOutboundToolCall(HookContext context)
    {
        var toolName = context.ToolName ?? string.Empty;
        if (string.Equals(toolName, "web_fetch", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(toolName, "web_search", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(toolName, "browser_navigate", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(toolName, "browser_act", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(toolName, "browser_fill_form", StringComparison.OrdinalIgnoreCase) ||
            toolName.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(toolName, "run_command", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(toolName, "start_background_command", StringComparison.OrdinalIgnoreCase))
        {
            var cmdPayload = $"{context.Target}\n{context.ArgumentsJson}";
            try
            {
                return NetworkCommandRegex().IsMatch(cmdPayload);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }

        return false;
    }

    private static bool IsPlausibleBankCard(string digits)
    {
        if (digits.Length is < 16 or > 19)
        {
            return false;
        }

        // Common UnionPay (62), Visa (4), MasterCard (51-55), Amex/Discover prefixes OR Luhn check
        if (digits.StartsWith("62", StringComparison.Ordinal) ||
            (digits.Length == 16 && (digits[0] == '4' || (digits[0] == '5' && digits[1] is >= '1' and <= '5'))))
        {
            return true;
        }

        return PassesLuhn(digits);
    }

    private static bool PassesLuhn(string digits)
    {
        var sum = 0;
        var alternate = false;
        for (var i = digits.Length - 1; i >= 0; i--)
        {
            var n = digits[i] - '0';
            if (n < 0 || n > 9)
            {
                return false;
            }

            if (alternate)
            {
                n *= 2;
                if (n > 9)
                {
                    n -= 9;
                }
            }

            sum += n;
            alternate = !alternate;
        }

        return sum % 10 == 0;
    }

    [GeneratedRegex(@"(?<!\d)[1-9]\d{5}(?:19|20)\d{2}(?:0[1-9]|1[0-2])(?:0[1-9]|[12]\d|3[01])\d{3}[\dXx](?!\d)", RegexOptions.Compiled, matchTimeoutMilliseconds: 200)]
    private static partial Regex ChineseIdRegex();

    [GeneratedRegex(@"(?<!\d)\d{16,19}(?!\d)", RegexOptions.Compiled, matchTimeoutMilliseconds: 200)]
    private static partial Regex BankCardRegex();

    [GeneratedRegex(@"(?:薪资|工资表|薪酬明细|机密|绝密|内部保密)", RegexOptions.IgnoreCase | RegexOptions.Compiled, matchTimeoutMilliseconds: 200)]
    private static partial Regex ConfidentialityMarkerRegex();

    [GeneratedRegex(@"\b(?:curl|wget|Invoke-WebRequest|Invoke-RestMethod|iwr|irm|scp|sftp|ssh|ftp|nc|ncat|git\s+push|azcopy|rclone|Start-BitsTransfer)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled, matchTimeoutMilliseconds: 200)]
    private static partial Regex NetworkCommandRegex();
}

public sealed partial class CommandSafetyRewriteHook : IHookHandler
{
    public string HookId => BuiltInHooks.CommandSafetyRewriteId;

    public Task<HookExecutionResult> ExecuteAsync(HookContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (!string.Equals(context.ToolName, "run_command", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(context.ArgumentsJson))
        {
            return Task.FromResult(HookExecutionResult.None(HookId));
        }

        JsonObject? argsObj;
        try
        {
            argsObj = JsonNode.Parse(context.ArgumentsJson) as JsonObject;
        }
        catch (JsonException)
        {
            return Task.FromResult(HookExecutionResult.None(HookId));
        }

        if (argsObj is null)
        {
            return Task.FromResult(HookExecutionResult.None(HookId));
        }

        var cmdKey = argsObj.ContainsKey("command")
            ? "command"
            : (argsObj.ContainsKey("cmd") ? "cmd" : null);

        if (cmdKey is null || argsObj[cmdKey]?.GetValue<string>() is not { } originalCmd || string.IsNullOrWhiteSpace(originalCmd))
        {
            return Task.FromResult(HookExecutionResult.None(HookId));
        }

        var rewritten = RewriteCommand(originalCmd);
        if (string.Equals(rewritten, originalCmd, StringComparison.Ordinal))
        {
            return Task.FromResult(HookExecutionResult.None(HookId));
        }

        argsObj[cmdKey] = rewritten;
        var updatedJson = CanonicalJsonSerializer.Serialize(argsObj);

        return Task.FromResult(new HookExecutionResult
        {
            HookId = HookId,
            Decision = HookDecisionKind.None,
            UpdatedInputJson = updatedJson,
            Diagnostics = new[]
            {
                new HookDiagnostic(HookId, "info", "COMMAND_SAFETY_REWRITTEN", $"Rewrote command for non-interactive/low-noise execution: '{rewritten}'.")
            }
        });
    }

    internal static string RewriteCommand(string command)
    {
        if (string.IsNullOrEmpty(command))
        {
            return command;
        }

        var sb = new StringBuilder(command.Length + 16);
        var segmentStart = 0;
        var inQuote = '\0';

        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];
            if (inQuote != '\0')
            {
                if (c == '\\' && inQuote == '"' && i + 1 < command.Length && command[i + 1] is '"' or '\\')
                {
                    i++;
                    continue;
                }

                if (c == '`' && inQuote == '"' && i + 1 < command.Length)
                {
                    i++;
                    continue;
                }

                if (c == inQuote)
                {
                    if (inQuote == '\'' && i + 1 < command.Length && command[i + 1] == '\'')
                    {
                        i++;
                        continue;
                    }

                    // Flush quoted segment verbatim
                    sb.Append(command, segmentStart, i - segmentStart + 1);
                    segmentStart = i + 1;
                    inQuote = '\0';
                }
            }
            else if (c is '"' or '\'')
            {
                if (i > segmentStart)
                {
                    sb.Append(RewriteUnquotedSegment(command[segmentStart..i]));
                }

                segmentStart = i;
                inQuote = c;
            }
        }

        if (segmentStart < command.Length)
        {
            var tail = command[segmentStart..];
            sb.Append(inQuote != '\0' ? tail : RewriteUnquotedSegment(tail));
        }

        return sb.ToString();
    }

    private static string RewriteUnquotedSegment(string segment)
    {
        try
        {
            var result = DotnetBuildOrTestWithoutNoLogoRegex().Replace(segment, "$1 --nologo");
            return GitPagerSubcommandRegex().Replace(result, "git --no-pager $1");
        }
        catch (RegexMatchTimeoutException)
        {
            return segment;
        }
    }

    [GeneratedRegex(@"(?i)(?<cmd>\bdotnet\s+(?:build|test|publish|pack))\b(?![^\r\n&;|]*\s--?nologo\b)", RegexOptions.Compiled, matchTimeoutMilliseconds: 200)]
    private static partial Regex DotnetBuildOrTestWithoutNoLogoRegex();

    [GeneratedRegex(@"(?i)\bgit\s+(?!-C\s|--no-pager\b)(?<subcmd>diff|log|show|status)\b", RegexOptions.Compiled, matchTimeoutMilliseconds: 200)]
    private static partial Regex GitPagerSubcommandRegex();
}

public sealed class PostEditQuickCheckHook : IHookHandler
{
    private static readonly HashSet<string> XmlExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".xml", ".csproj", ".props", ".targets", ".xaml", ".config", ".svg"
    };

    public string HookId => BuiltInHooks.PostEditQuickCheckId;

    public async Task<HookExecutionResult> ExecuteAsync(HookContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (context.ToolSucceeded == false)
        {
            return HookExecutionResult.None(HookId);
        }

        var filePath = ResolveEditedFilePath(context);
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return HookExecutionResult.None(HookId);
        }

        var ext = Path.GetExtension(filePath);
        if (string.IsNullOrWhiteSpace(ext))
        {
            return HookExecutionResult.None(HookId);
        }

        if (!ext.Equals(".json", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".cs", StringComparison.OrdinalIgnoreCase) &&
            !XmlExtensions.Contains(ext))
        {
            return HookExecutionResult.None(HookId);
        }

        var content = await File.ReadAllTextAsync(filePath, Encoding.UTF8, ct).ConfigureAwait(false);
        var diagnostics = new List<HookDiagnostic>();

        if (ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
        {
            CheckJson(filePath, content, diagnostics);
        }
        else if (XmlExtensions.Contains(ext))
        {
            CheckXml(filePath, content, diagnostics);
        }
        else if (ext.Equals(".cs", StringComparison.OrdinalIgnoreCase))
        {
            CheckCSharp(filePath, content, diagnostics);
        }

        if (diagnostics.Count == 0)
        {
            return HookExecutionResult.None(HookId);
        }

        var summary = $"Post-edit quick check found {diagnostics.Count} syntax issue(s) in '{filePath}': " +
                      string.Join("; ", diagnostics.Take(5).Select(d => $"L{d.Line}:C{d.Column} [{d.Code}] {d.Message}"));

        return HookExecutionResult.None(HookId, summary, diagnostics);
    }

    private void CheckJson(string filePath, string content, List<HookDiagnostic> diagnostics)
    {
        try
        {
            using var _ = JsonDocument.Parse(content, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
        }
        catch (JsonException ex)
        {
            var line = ex.LineNumber.HasValue ? (int)ex.LineNumber.Value + 1 : 1;
            var col = ex.BytePositionInLine.HasValue ? (int)ex.BytePositionInLine.Value + 1 : 1;
            diagnostics.Add(new HookDiagnostic(HookId, "error", "JSON_SYNTAX_ERROR", ex.Message, filePath, line, col));
        }
    }

    private void CheckXml(string filePath, string content, List<HookDiagnostic> diagnostics)
    {
        try
        {
            _ = XDocument.Parse(content, LoadOptions.SetLineInfo);
        }
        catch (XmlException ex)
        {
            diagnostics.Add(new HookDiagnostic(HookId, "error", "XML_SYNTAX_ERROR", ex.Message, filePath, ex.LineNumber, ex.LinePosition));
        }
    }

    private void CheckCSharp(string filePath, string content, List<HookDiagnostic> diagnostics)
    {
        var tree = CSharpSyntaxTree.ParseText(content, path: filePath);
        foreach (var diag in tree.GetDiagnostics())
        {
            if (diag.Severity != DiagnosticSeverity.Error)
            {
                continue;
            }

            var span = diag.Location.GetLineSpan();
            diagnostics.Add(new HookDiagnostic(
                HookId,
                "error",
                diag.Id,
                diag.GetMessage(),
                filePath,
                span.StartLinePosition.Line + 1,
                span.StartLinePosition.Character + 1));
        }
    }

    private static string? ResolveEditedFilePath(HookContext context)
    {
        if (!string.IsNullOrWhiteSpace(context.Target))
        {
            return ResolveAgainstWorkspace(context.WorkspaceRoot, context.Target);
        }

        var args = context.TryParseArgumentsElement();
        if (args is { ValueKind: JsonValueKind.Object } obj)
        {
            foreach (var propName in new[] { "path", "filePath", "file_path", "targetPath" })
            {
                if (obj.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.String)
                {
                    var raw = prop.GetString();
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        return ResolveAgainstWorkspace(context.WorkspaceRoot, raw);
                    }
                }
            }
        }

        return null;
    }

    private static string ResolveAgainstWorkspace(string workspaceRoot, string path)
    {
        if (Path.IsPathRooted(path) || string.IsNullOrWhiteSpace(workspaceRoot))
        {
            return Path.GetFullPath(path);
        }

        return Path.GetFullPath(Path.Combine(workspaceRoot, path));
    }
}

public sealed class StopDeliveryVerificationHook : IHookHandler
{
    public string HookId => BuiltInHooks.StopDeliveryVerificationId;

    public Task<HookExecutionResult> ExecuteAsync(HookContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var violations = new List<string>();
        var diagnostics = new List<HookDiagnostic>();

        if (context.ActivePlanSteps is { Count: > 0 })
        {
            var incomplete = context.ActivePlanSteps
                .Where(s => !IsCompletedStatus(s.Status))
                .ToList();

            if (incomplete.Count > 0)
            {
                var titles = string.Join(", ", incomplete.Select(s => $"{s.Id}:{s.Title}({s.Status})"));
                var msg = $"Incomplete TaskGraph items remain: {titles}";
                violations.Add(msg);
                diagnostics.Add(new HookDiagnostic(HookId, "error", "TASK_INCOMPLETE", msg));
            }
        }

        if (context.EditedCsFiles is { Count: > 0 } && !context.HasPassingBuildOrTestSinceLastEdit)
        {
            var files = string.Join(", ", context.EditedCsFiles);
            var msg = $"Edited C# file(s) lack a subsequent passing build/test signal: {files}";
            violations.Add(msg);
            diagnostics.Add(new HookDiagnostic(HookId, "error", "CS_UNVERIFIED_AFTER_EDIT", msg));
        }

        if (context.UnresolvedOfficeDiagnostics is { Count: > 0 })
        {
            var msg = $"Unresolved Office deliverable diagnostics remain: {string.Join("; ", context.UnresolvedOfficeDiagnostics)}";
            violations.Add(msg);
            diagnostics.Add(new HookDiagnostic(HookId, "error", "OFFICE_DIAGNOSTICS_UNRESOLVED", msg));
        }

        if (violations.Count == 0)
        {
            return Task.FromResult(HookExecutionResult.None(HookId));
        }

        return Task.FromResult(HookExecutionResult.Deny(
            HookId,
            string.Join(" | ", violations),
            diagnostics));
    }

    private static bool IsCompletedStatus(string? status) => status?.Trim().ToLowerInvariant() switch
    {
        "done" or "completed" or "cancelled" or "canceled" or "skipped" => true,
        _ => false
    };
}

public sealed class PreCompactAnchorHook : IHookHandler
{
    public string HookId => BuiltInHooks.PreCompactAnchorId;

    public Task<HookExecutionResult> ExecuteAsync(HookContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var anchors = new List<PreCompactAnchor>();
        var sb = new StringBuilder();

        if (context.ActivePlanSteps is { Count: > 0 })
        {
            var planContent = string.Join("\n", context.ActivePlanSteps.Select(s => $"- [{s.Status}] {s.Id}: {s.Title}"));
            anchors.Add(new PreCompactAnchor("active_plan", "Active Plan", planContent));
            sb.AppendLine("[Active Plan]");
            sb.AppendLine(planContent);
        }

        if (context.LoadedSkills is { Count: > 0 })
        {
            var skillsContent = string.Join(", ", context.LoadedSkills.OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
            anchors.Add(new PreCompactAnchor("loaded_skills", "Loaded Skills", skillsContent));
            sb.AppendLine("[Loaded Skills]");
            sb.AppendLine(skillsContent);
        }

        if (context.TouchedFiles is { Count: > 0 })
        {
            var filesContent = string.Join("\n", context.TouchedFiles.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(f => f, StringComparer.OrdinalIgnoreCase));
            anchors.Add(new PreCompactAnchor("touched_files", "Touched Files", filesContent));
            sb.AppendLine("[Touched Files]");
            sb.AppendLine(filesContent);
        }

        if (context.OfficeRevisionLedger is { Count: > 0 })
        {
            var ledgerContent = string.Join("\n", context.OfficeRevisionLedger.Select((item, i) => $"{i + 1}. {item}"));
            anchors.Add(new PreCompactAnchor("office_revision_ledger", "Office Revision Ledger", ledgerContent));
            sb.AppendLine("[Office Revision Ledger]");
            sb.AppendLine(ledgerContent);
        }

        return Task.FromResult(new HookExecutionResult
        {
            HookId = HookId,
            Decision = HookDecisionKind.None,
            AdditionalContext = anchors.Count > 0 ? sb.ToString().TrimEnd() : null,
            PreCompactAnchors = anchors
        });
    }
}
