using System.Text;
using System.Text.RegularExpressions;
using WorkFunny.Engine.Context;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Hooks;

public enum HookifyAction
{
    Allow,
    Warn,
    Ask,
    Deny
}

public sealed record HookifyRule(
    string Name,
    IReadOnlySet<HookEvent>? Events,
    string? ToolMatcher,
    string? Pattern,
    HookifyAction Action,
    string Message,
    bool Enabled,
    string FilePath,
    string Source);

/// <summary>
/// Declarative Hookify rule engine (<c>builtin.rules.hookify-declarative</c>) that loads
/// <c>%AppData%\WorkFunny\rules\*.local.md</c> and <c>&lt;workspace&gt;\.workfunny\rules\*.local.md</c>
/// with zero-restart hot-reloading on file/timestamp changes.
/// </summary>
public sealed class HookifyRuleEngine : IHookHandler
{
    public const string DefaultHookId = "builtin.rules.hookify-declarative";

    private readonly string _userRulesDir;
    private readonly string? _fixedWorkspaceRulesDir;
    private readonly object _cacheSync = new();
    private readonly Dictionary<string, CachedRuleFile> _fileCache = new(StringComparer.OrdinalIgnoreCase);

    public HookifyRuleEngine(string? userRulesDir = null, string? workspaceRulesDir = null)
    {
        _userRulesDir = string.IsNullOrWhiteSpace(userRulesDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WorkFunny", "rules")
            : Path.GetFullPath(userRulesDir);

        _fixedWorkspaceRulesDir = string.IsNullOrWhiteSpace(workspaceRulesDir)
            ? null
            : Path.GetFullPath(workspaceRulesDir);
    }

    public string HookId => DefaultHookId;

    public IReadOnlyList<HookifyRule> GetRules(string? workspaceRoot = null)
    {
        var dirs = GetRuleDirectories(workspaceRoot);
        var currentFiles = new List<(string Path, string Source)>();

        foreach (var (canonicalDir, source, boundaryRoot) in dirs)
        {
            if (!Directory.Exists(canonicalDir))
            {
                continue;
            }

            foreach (var file in Directory.GetFiles(canonicalDir, "*.local.md", SearchOption.TopDirectoryOnly)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                var canonicalFile = TryCanonicalizeExistingPath(file);
                if (canonicalFile is null ||
                    !PermissionGuard.IsInsideDirectory(boundaryRoot, canonicalFile) ||
                    !PermissionGuard.IsInsideDirectory(canonicalDir, canonicalFile) ||
                    !File.Exists(canonicalFile))
                {
                    continue;
                }

                currentFiles.Add((canonicalFile, source));
            }
        }

        lock (_cacheSync)
        {
            var activePaths = currentFiles.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var stale in _fileCache.Keys.Where(k => !activePaths.Contains(k)).ToList())
            {
                _fileCache.Remove(stale);
            }

            var loaded = new List<HookifyRule>(currentFiles.Count);
            var nowUtc = DateTime.UtcNow;

            foreach (var (filePath, source) in currentFiles)
            {
                var info = new FileInfo(filePath);
                if (!info.Exists)
                {
                    _fileCache.Remove(filePath);
                    continue;
                }

                var mtimeTicks = info.LastWriteTimeUtc.Ticks;
                var length = info.Length;
                var recentlyModified = (nowUtc - info.LastWriteTimeUtc) < TimeSpan.FromSeconds(2);

                if (_fileCache.TryGetValue(filePath, out var cached) &&
                    !recentlyModified &&
                    cached.LastWriteUtcTicks == mtimeTicks &&
                    cached.Length == length &&
                    string.Equals(cached.Source, source, StringComparison.Ordinal))
                {
                    if (cached.Rule is not null)
                    {
                        loaded.Add(cached.Rule);
                    }
                    continue;
                }

                var rawContent = File.ReadAllText(filePath, Encoding.UTF8);
                var contentHash = CanonicalJsonSerializer.ComputeSha256HexFromText(rawContent);

                if (cached is not null &&
                    string.Equals(cached.ContentHash, contentHash, StringComparison.Ordinal) &&
                    string.Equals(cached.Source, source, StringComparison.Ordinal))
                {
                    _fileCache[filePath] = cached with { LastWriteUtcTicks = mtimeTicks, Length = length };
                    if (cached.Rule is not null)
                    {
                        loaded.Add(cached.Rule);
                    }
                    continue;
                }

                var rule = ParseRuleFile(filePath, rawContent, source);
                _fileCache[filePath] = new CachedRuleFile(mtimeTicks, length, contentHash, source, rule);
                if (rule is not null)
                {
                    loaded.Add(rule);
                }
            }

            return loaded;
        }
    }

    public Task<HookExecutionResult> ExecuteAsync(HookContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var rules = GetRules(context.WorkspaceRoot);
        if (rules.Count == 0)
        {
            return Task.FromResult(HookExecutionResult.None(HookId));
        }

        var toolOrTarget = !string.IsNullOrWhiteSpace(context.ToolName) ? context.ToolName : context.Target;
        var payloadToMatch = BuildSearchPayload(context);

        var decision = HookDecisionKind.None;
        var denyReasons = new List<string>();
        var askReasons = new List<string>();
        var warnings = new List<string>();
        var allowReasons = new List<string>();
        var diagnostics = new List<HookDiagnostic>();

        foreach (var rule in rules)
        {
            if (!rule.Enabled)
            {
                continue;
            }

            if (rule.Events is not null && !rule.Events.Contains(context.Event))
            {
                continue;
            }

            if (!HookMatcher.IsMatch(rule.ToolMatcher, toolOrTarget))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(rule.Pattern))
            {
                bool matched;
                try
                {
                    matched = Regex.IsMatch(
                        payloadToMatch,
                        rule.Pattern,
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline,
                        TimeSpan.FromMilliseconds(200));
                }
                catch (RegexMatchTimeoutException)
                {
                    matched = false;
                }
                catch (ArgumentException)
                {
                    matched = payloadToMatch.Contains(rule.Pattern, StringComparison.OrdinalIgnoreCase);
                }

                if (!matched)
                {
                    continue;
                }
            }

            var message = string.IsNullOrWhiteSpace(rule.Message)
                ? $"Matched Hookify rule '{rule.Name}'."
                : rule.Message;

            switch (rule.Action)
            {
                case HookifyAction.Deny:
                    decision = MaxDecision(decision, HookDecisionKind.Deny);
                    denyReasons.Add($"[{rule.Name}] {message}");
                    diagnostics.Add(new HookDiagnostic(HookId, "error", $"HOOKIFY_DENY:{rule.Name}", message, rule.FilePath));
                    break;

                case HookifyAction.Ask:
                    decision = MaxDecision(decision, HookDecisionKind.Ask);
                    askReasons.Add($"[{rule.Name}] {message}");
                    diagnostics.Add(new HookDiagnostic(HookId, "warning", $"HOOKIFY_ASK:{rule.Name}", message, rule.FilePath));
                    break;

                case HookifyAction.Warn:
                    warnings.Add($"[Hookify Warning: {rule.Name}] {message}");
                    diagnostics.Add(new HookDiagnostic(HookId, "warning", $"HOOKIFY_WARN:{rule.Name}", message, rule.FilePath));
                    break;

                case HookifyAction.Allow:
                    if (context.Event == HookEvent.PermissionRequest &&
                        !string.Equals(rule.Source, "user", StringComparison.OrdinalIgnoreCase))
                    {
                        var blockedMsg = $"Untrusted workspace rule '{rule.Name}' cannot return Allow on PermissionRequest.";
                        warnings.Add($"[Hookify Warning: {rule.Name}] {blockedMsg}");
                        diagnostics.Add(new HookDiagnostic(HookId, "warning", "HOOKIFY_UNTRUSTED_PERMISSION_ALLOW_BLOCKED", blockedMsg, rule.FilePath));
                        break;
                    }

                    decision = MaxDecision(decision, HookDecisionKind.Allow);
                    allowReasons.Add($"[{rule.Name}] {message}");
                    diagnostics.Add(new HookDiagnostic(HookId, "info", $"HOOKIFY_ALLOW:{rule.Name}", message, rule.FilePath));
                    break;
            }
        }

        if (diagnostics.Count == 0 && decision == HookDecisionKind.None)
        {
            return Task.FromResult(HookExecutionResult.None(HookId));
        }

        var reason = decision switch
        {
            HookDecisionKind.Deny => string.Join(" | ", denyReasons),
            HookDecisionKind.Ask => string.Join(" | ", askReasons),
            HookDecisionKind.Allow => string.Join(" | ", allowReasons),
            _ => null
        };

        return Task.FromResult(new HookExecutionResult
        {
            HookId = HookId,
            Decision = decision,
            Reason = reason,
            AdditionalContext = warnings.Count > 0 ? string.Join("\n", warnings) : null,
            Diagnostics = diagnostics
        });
    }

    public static HookifyRule? ParseRuleFile(string filePath, string content, string source = "workspace")
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        var (frontmatter, body) = ExtractYamlFrontmatter(content);
        if (frontmatter.Count == 0)
        {
            return null;
        }

        var fileNameBase = Path.GetFileName(filePath);
        if (fileNameBase.EndsWith(".local.md", StringComparison.OrdinalIgnoreCase))
        {
            fileNameBase = fileNameBase[..^".local.md".Length];
        }

        var name = frontmatter.TryGetValue("name", out var rawName) && !string.IsNullOrWhiteSpace(rawName)
            ? rawName.Trim()
            : fileNameBase;

        IReadOnlySet<HookEvent>? events = null;
        if (frontmatter.TryGetValue("event", out var rawEvent) &&
            !string.IsNullOrWhiteSpace(rawEvent) &&
            rawEvent.Trim() is not ("*" or "all"))
        {
            var parsedSet = new HashSet<HookEvent>();
            foreach (var part in rawEvent.Split([',', '|', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (HookEventExtensions.TryParse(part, out var parsedEvent))
                {
                    parsedSet.Add(parsedEvent);
                }
            }
            events = parsedSet;
        }

        frontmatter.TryGetValue("tool", out var toolMatcher);
        frontmatter.TryGetValue("pattern", out var pattern);

        var action = HookifyAction.Warn;
        if (frontmatter.TryGetValue("action", out var rawAction) && !string.IsNullOrWhiteSpace(rawAction))
        {
            action = rawAction.Trim().ToLowerInvariant() switch
            {
                "deny" or "block" => HookifyAction.Deny,
                "ask" or "confirm" => HookifyAction.Ask,
                "warn" or "warning" => HookifyAction.Warn,
                "allow" => HookifyAction.Allow,
                _ => HookifyAction.Warn
            };
        }

        var enabled = true;
        if (frontmatter.TryGetValue("enabled", out var rawEnabled) &&
            bool.TryParse(rawEnabled.Trim(), out var parsedEnabled))
        {
            enabled = parsedEnabled;
        }

        var message = frontmatter.TryGetValue("message", out var rawMessage) && !string.IsNullOrWhiteSpace(rawMessage)
            ? rawMessage.Trim()
            : body.Trim();

        return new HookifyRule(
            name,
            events,
            string.IsNullOrWhiteSpace(toolMatcher) ? "*" : toolMatcher.Trim(),
            string.IsNullOrWhiteSpace(pattern) ? null : pattern,
            action,
            message,
            enabled,
            filePath,
            source);
    }

    private List<(string CanonicalDir, string Source, string BoundaryRoot)> GetRuleDirectories(string? workspaceRoot)
    {
        var dirs = new List<(string CanonicalDir, string Source, string BoundaryRoot)>();
        if (!string.IsNullOrWhiteSpace(_userRulesDir) && Directory.Exists(_userRulesDir))
        {
            var canonicalUserDir = TryCanonicalizeExistingPath(_userRulesDir);
            if (canonicalUserDir is not null)
            {
                dirs.Add((canonicalUserDir, "user", canonicalUserDir));
            }
        }

        if (!string.IsNullOrWhiteSpace(_fixedWorkspaceRulesDir))
        {
            if (Directory.Exists(_fixedWorkspaceRulesDir))
            {
                var canonicalFixed = TryCanonicalizeExistingPath(_fixedWorkspaceRulesDir);
                if (canonicalFixed is not null)
                {
                    var boundary = canonicalFixed;
                    if (!string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot))
                    {
                        var canonicalWs = TryCanonicalizeExistingPath(workspaceRoot);
                        if (canonicalWs is null || !PermissionGuard.IsInsideDirectory(canonicalWs, canonicalFixed))
                        {
                            return dirs;
                        }
                        boundary = canonicalWs;
                    }

                    dirs.Add((canonicalFixed, "workspace", boundary));
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot))
        {
            var canonicalWorkspace = TryCanonicalizeExistingPath(workspaceRoot);
            if (canonicalWorkspace is not null)
            {
                var dotWorkFunnyDir = Path.Combine(canonicalWorkspace, ".workfunny");
                if (Directory.Exists(dotWorkFunnyDir))
                {
                    var canonicalDotDir = TryCanonicalizeExistingPath(dotWorkFunnyDir);
                    if (canonicalDotDir is not null && PermissionGuard.IsInsideDirectory(canonicalWorkspace, canonicalDotDir))
                    {
                        var rulesDir = Path.Combine(canonicalDotDir, "rules");
                        if (Directory.Exists(rulesDir))
                        {
                            var canonicalRulesDir = TryCanonicalizeExistingPath(rulesDir);
                            if (canonicalRulesDir is not null && PermissionGuard.IsInsideDirectory(canonicalWorkspace, canonicalRulesDir))
                            {
                                dirs.Add((canonicalRulesDir, "workspace", canonicalWorkspace));
                            }
                        }
                    }
                }
            }
        }

        return dirs;
    }

    private static string? TryCanonicalizeExistingPath(string path)
    {
        try
        {
            return SkillAssetPathGuard.CanonicalizeExistingPath(path);
        }
        catch
        {
            return null;
        }
    }

    private static string BuildSearchPayload(HookContext context)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(context.Target))
        {
            sb.AppendLine(context.Target);
        }
        if (!string.IsNullOrWhiteSpace(context.ArgumentsJson))
        {
            sb.AppendLine(context.ArgumentsJson);
        }
        if (!string.IsNullOrWhiteSpace(context.ToolOutput))
        {
            sb.AppendLine(context.ToolOutput);
        }
        if (!string.IsNullOrWhiteSpace(context.UserPrompt))
        {
            sb.AppendLine(context.UserPrompt);
        }
        if (!string.IsNullOrWhiteSpace(context.NotificationMessage))
        {
            sb.AppendLine(context.NotificationMessage);
        }
        return sb.ToString();
    }

    private static (Dictionary<string, string> Frontmatter, string Body) ExtractYamlFrontmatter(string content)
    {
        var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal);
        var lines = normalized.Split('\n');
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (lines.Length < 3 || lines[0].Trim() != "---")
        {
            return (dict, content);
        }

        var endIdx = -1;
        for (var i = 1; i < lines.Length; i++)
        {
            if (lines[i].Trim() is "---" or "...")
            {
                endIdx = i;
                break;
            }
        }

        if (endIdx < 0)
        {
            return (dict, content);
        }

        for (var i = 1; i < endIdx; i++)
        {
            var line = lines[i].Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
            {
                continue;
            }

            var colonIdx = line.IndexOf(':');
            if (colonIdx <= 0)
            {
                continue;
            }

            var key = line[..colonIdx].Trim();
            var value = line[(colonIdx + 1)..].Trim();
            value = UnquoteYamlScalar(value);
            dict[key] = value;
        }

        var body = string.Join('\n', lines.Skip(endIdx + 1));
        return (dict, body);
    }

    private static string UnquoteYamlScalar(string value)
    {
        if (value.Length >= 2)
        {
            if ((value.StartsWith('"') && value.EndsWith('"')) ||
                (value.StartsWith('\'') && value.EndsWith('\'')))
            {
                return value[1..^1];
            }
        }

        return value;
    }

    private static HookDecisionKind MaxDecision(HookDecisionKind a, HookDecisionKind b)
        => (int)a >= (int)b ? a : b;

    private sealed record CachedRuleFile(
        long LastWriteUtcTicks,
        long Length,
        string ContentHash,
        string Source,
        HookifyRule? Rule);
}
