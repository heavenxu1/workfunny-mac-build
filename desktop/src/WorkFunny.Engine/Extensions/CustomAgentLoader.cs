using System.Text.Json;
using System.Text.RegularExpressions;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Extensions;

public enum BashRuleDecision
{
    Defer = 0,
    Allow = 1,
    Ask = 2,
    Deny = 3
}

public sealed record BashRuleEvaluationResult(
    BashRuleDecision Decision,
    string? MatchedRule = null,
    string? Reason = null);

/// <summary>
/// Loads OpenCode-style JSON custom agent definitions from global user directories
/// (%APPDATA%\WorkFunny\agents\*.json and ~/.workfunny/agents/*.json) and
/// workspace directory (&lt;workspace&gt;\.workfunny\agents\*.json).
/// Workspace definitions override global definitions with the same ID.
/// </summary>
public sealed class CustomAgentLoader
{
    private readonly IReadOnlyList<string>? _globalDirectoriesOverride;

    public CustomAgentLoader(IReadOnlyList<string>? globalDirectoriesOverride = null)
    {
        _globalDirectoriesOverride = globalDirectoriesOverride;
    }

    public static IReadOnlyList<string> GetDefaultGlobalAgentDirectories()
    {
        var dirs = new List<string>();
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            dirs.Add(Path.Combine(appData, "WorkFunny", "agents"));
        }

        var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userHome))
        {
            dirs.Add(Path.Combine(userHome, ".workfunny", "agents"));
        }

        return dirs;
    }

    public static string GetWorkspaceAgentsDirectory(string workspaceRoot)
        => Path.Combine(Path.GetFullPath(workspaceRoot), ".workfunny", "agents");

    public IReadOnlyList<CustomAgentDto> LoadAll(string? workspaceRoot = null)
    {
        var byId = new Dictionary<string, CustomAgentDto>(StringComparer.OrdinalIgnoreCase);

        var globalDirs = _globalDirectoriesOverride ?? GetDefaultGlobalAgentDirectories();
        foreach (var dir in globalDirs)
        {
            LoadFromDirectory(dir, source: "global", canonicalRootBoundary: null, byId);
        }

        if (!string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot))
        {
            var canonicalWorkspace = TryCanonicalizeExistingPath(workspaceRoot);
            if (!string.IsNullOrWhiteSpace(canonicalWorkspace))
            {
                var dotWorkFunnyDir = Path.Combine(Path.GetFullPath(workspaceRoot), ".workfunny");
                if (Directory.Exists(dotWorkFunnyDir) && !HasReparsePointEscape(canonicalWorkspace, dotWorkFunnyDir))
                {
                    var agentsDir = GetWorkspaceAgentsDirectory(workspaceRoot);
                    if (Directory.Exists(agentsDir) && !HasReparsePointEscape(canonicalWorkspace, agentsDir))
                    {
                        LoadFromDirectory(agentsDir, source: "workspace", canonicalRootBoundary: canonicalWorkspace, byId);
                    }
                }
            }
        }

        return byId.Values
            .OrderBy(a => string.Equals(a.Source, "workspace", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public CustomAgentDto? Resolve(string? idOrName, string? workspaceRoot = null)
    {
        if (string.IsNullOrWhiteSpace(idOrName))
        {
            return null;
        }

        var trimmed = idOrName.Trim();
        var all = LoadAll(workspaceRoot);
        return all.FirstOrDefault(a => string.Equals(a.Id, trimmed, StringComparison.OrdinalIgnoreCase))
            ?? all.FirstOrDefault(a => string.Equals(a.Name, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public CustomAgentDto Save(CustomAgentSaveRequest request, string? activeWorkspaceRoot = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var sanitizedId = SanitizeId(request.Id);
        if (string.IsNullOrWhiteSpace(sanitizedId))
        {
            throw new ArgumentException("Custom agent id is required.", nameof(request));
        }

        var isWorkspace = string.Equals(request.Scope, "workspace", StringComparison.OrdinalIgnoreCase);
        var targetDir = ResolveTargetAgentsDirectory(isWorkspace, request.WorkspaceRoot ?? activeWorkspaceRoot);
        Directory.CreateDirectory(targetDir);

        var canonicalDir = TryCanonicalizeExistingPath(targetDir)
            ?? throw new InvalidOperationException($"Unable to canonicalize agents directory '{targetDir}'.");
        var filePath = Path.GetFullPath(Path.Combine(canonicalDir, $"{sanitizedId}.json"));
        if (!PermissionGuard.IsInsideDirectory(canonicalDir, filePath))
        {
            throw new UnauthorizedAccessException($"Custom agent file path '{filePath}' escapes '{canonicalDir}'.");
        }

        var payload = new Dictionary<string, object?>
        {
            ["id"] = sanitizedId,
            ["name"] = string.IsNullOrWhiteSpace(request.Name) ? sanitizedId : request.Name.Trim(),
            ["description"] = request.Description?.Trim() ?? string.Empty,
            ["systemPrompt"] = request.SystemPrompt?.Trim() ?? string.Empty,
            ["model"] = string.IsNullOrWhiteSpace(request.Model) ? null : request.Model.Trim(),
            ["modelTier"] = string.IsNullOrWhiteSpace(request.ModelTier) ? null : request.ModelTier.Trim().ToLowerInvariant(),
            ["workspaceScope"] = NormalizeWorkspaceScope(request.WorkspaceScope),
            ["maxSteps"] = request.MaxSteps is > 0 ? request.MaxSteps : null,
            ["allowedPaths"] = request.AllowedPaths is { Count: > 0 } ? request.AllowedPaths : null,
            ["allowedTools"] = request.AllowedTools is { Count: > 0 } ? request.AllowedTools : null,
            ["disallowedTools"] = request.DisallowedTools is { Count: > 0 } ? request.DisallowedTools : null,
            ["enabledSkills"] = request.EnabledSkills is { Count: > 0 } ? request.EnabledSkills : null,
            ["enabledMcps"] = request.EnabledMcps is { Count: > 0 } ? request.EnabledMcps : null,
            ["bash"] = request.Bash,
            ["supportsOutputSchema"] = request.SupportsOutputSchema ? true : (bool?)null
        };

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });

        File.WriteAllText(filePath, json);
        return ParseAgentJson(json, filePath, isWorkspace ? "workspace" : "global")
            ?? throw new InvalidOperationException($"Failed to reload saved custom agent '{sanitizedId}'.");
    }

    public bool Delete(string id, string scope = "global", string? activeWorkspaceRoot = null)
    {
        var sanitizedId = SanitizeId(id);
        if (string.IsNullOrWhiteSpace(sanitizedId))
        {
            return false;
        }

        var isWorkspace = string.Equals(scope, "workspace", StringComparison.OrdinalIgnoreCase);
        if (isWorkspace && (string.IsNullOrWhiteSpace(activeWorkspaceRoot) || !Directory.Exists(activeWorkspaceRoot)))
        {
            return false;
        }

        var targetDirs = isWorkspace
            ? new[] { GetWorkspaceAgentsDirectory(activeWorkspaceRoot!) }
            : (_globalDirectoriesOverride ?? GetDefaultGlobalAgentDirectories()).ToArray();

        var deleted = false;
        foreach (var dir in targetDirs)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                continue;
            }

            var canonicalDir = TryCanonicalizeExistingPath(dir);
            if (string.IsNullOrWhiteSpace(canonicalDir))
            {
                continue;
            }

            var candidate = Path.GetFullPath(Path.Combine(canonicalDir, $"{sanitizedId}.json"));
            if (!PermissionGuard.IsInsideDirectory(canonicalDir, candidate) || !File.Exists(candidate))
            {
                continue;
            }

            var canonicalFile = TryCanonicalizeExistingPath(candidate);
            if (string.IsNullOrWhiteSpace(canonicalFile) || !PermissionGuard.IsInsideDirectory(canonicalDir, canonicalFile))
            {
                continue;
            }

            File.Delete(canonicalFile);
            deleted = true;
        }

        return deleted;
    }

    private string ResolveTargetAgentsDirectory(bool isWorkspace, string? workspaceRoot)
    {
        if (isWorkspace)
        {
            if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
            {
                throw new InvalidOperationException("No active workspace is open; cannot save workspace-scoped custom agent.");
            }

            var canonicalWorkspace = TryCanonicalizeExistingPath(workspaceRoot)
                ?? throw new InvalidOperationException($"Workspace root '{workspaceRoot}' cannot be canonicalized.");
            var dotWorkFunnyDir = Path.Combine(Path.GetFullPath(workspaceRoot), ".workfunny");
            if (Directory.Exists(dotWorkFunnyDir) && HasReparsePointEscape(canonicalWorkspace, dotWorkFunnyDir))
            {
                throw new UnauthorizedAccessException($"Workspace '.workfunny' directory '{dotWorkFunnyDir}' escapes workspace root.");
            }

            var agentsDir = GetWorkspaceAgentsDirectory(workspaceRoot);
            if (Directory.Exists(agentsDir) && HasReparsePointEscape(canonicalWorkspace, agentsDir))
            {
                throw new UnauthorizedAccessException($"Workspace agents directory '{agentsDir}' escapes workspace root.");
            }

            return agentsDir;
        }

        var globalDirs = _globalDirectoriesOverride ?? GetDefaultGlobalAgentDirectories();
        return globalDirs.FirstOrDefault()
            ?? throw new InvalidOperationException("No global custom agents directory is available.");
    }

    private static void LoadFromDirectory(
        string directoryPath,
        string source,
        string? canonicalRootBoundary,
        Dictionary<string, CustomAgentDto> target)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return;
        }

        var canonicalDir = TryCanonicalizeExistingPath(directoryPath);
        if (string.IsNullOrWhiteSpace(canonicalDir))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(canonicalRootBoundary) &&
            !PermissionGuard.IsInsideDirectory(canonicalRootBoundary, canonicalDir))
        {
            return;
        }

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(canonicalDir, "*.json", SearchOption.TopDirectoryOnly)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return;
        }

        foreach (var file in files)
        {
            try
            {
                var canonicalFile = TryCanonicalizeExistingPath(file);
                if (string.IsNullOrWhiteSpace(canonicalFile) || !File.Exists(canonicalFile))
                {
                    continue;
                }

                var boundary = canonicalRootBoundary ?? canonicalDir;
                if (!PermissionGuard.IsInsideDirectory(boundary, canonicalFile))
                {
                    continue;
                }

                var raw = File.ReadAllText(canonicalFile);
                var parsed = ParseAgentJson(raw, canonicalFile, source);
                if (parsed is not null)
                {
                    target[parsed.Id] = parsed;
                }
            }
            catch
            {
                // Skip malformed or unreadable agent JSON files without breaking other agents.
            }
        }
    }

    public static CustomAgentDto? ParseAgentJson(string rawJson, string filePath, string source)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(rawJson, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        });

        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var root = doc.RootElement;
        var defaultId = SanitizeId(Path.GetFileNameWithoutExtension(filePath));
        var id = SanitizeId(GetStringCI(root, "id") ?? defaultId);
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var name = GetStringCI(root, "name") ?? id;
        var description = GetStringCI(root, "description") ?? string.Empty;
        var systemPrompt = GetStringCI(root, "systemPrompt") ?? GetStringCI(root, "prompt") ?? string.Empty;
        var model = GetStringCI(root, "model");
        var modelTier = GetStringCI(root, "modelTier");
        var workspaceScope = NormalizeWorkspaceScope(GetStringCI(root, "workspaceScope"));
        var maxSteps = GetIntCI(root, "maxSteps");
        if (maxSteps is <= 0)
        {
            maxSteps = null;
        }

        var allowedPaths = GetStringListCI(root, "allowedPaths");
        var (allowedTools, disallowedFromToolsMap) = ParseToolsConfig(root);
        var explicitDisallowed = GetStringListCI(root, "disallowedTools");
        var disallowedTools = MergeDistinctLists(explicitDisallowed, disallowedFromToolsMap);
        var enabledSkills = GetStringListCI(root, "enabledSkills") ?? GetStringListCI(root, "skills");
        var enabledMcps = GetStringListCI(root, "enabledMcps") ?? GetStringListCI(root, "mcps");
        var bashRules = ParseBashRules(root);
        var supportsOutputSchema = GetBoolCI(root, "supportsOutputSchema") ?? false;

        return new CustomAgentDto(
            Id: id,
            Name: name.Trim(),
            Description: description.Trim(),
            SystemPrompt: systemPrompt.Trim(),
            Source: source,
            FilePath: filePath,
            Model: string.IsNullOrWhiteSpace(model) ? null : model.Trim(),
            ModelTier: string.IsNullOrWhiteSpace(modelTier) ? null : modelTier.Trim().ToLowerInvariant(),
            WorkspaceScope: workspaceScope,
            MaxSteps: maxSteps,
            AllowedPaths: allowedPaths,
            AllowedTools: allowedTools,
            DisallowedTools: disallowedTools,
            EnabledSkills: enabledSkills,
            EnabledMcps: enabledMcps,
            Bash: bashRules,
            SupportsOutputSchema: supportsOutputSchema);
    }

    private static (IReadOnlyList<string>? Allowed, IReadOnlyList<string>? Disallowed) ParseToolsConfig(JsonElement root)
    {
        var allowed = GetStringListCI(root, "allowedTools");
        if (allowed is not null)
        {
            return (allowed, null);
        }

        if (!TryGetPropertyCI(root, "tools", out var toolsEl))
        {
            return (null, null);
        }

        if (toolsEl.ValueKind == JsonValueKind.Array)
        {
            return (ReadStringArray(toolsEl), null);
        }

        if (toolsEl.ValueKind == JsonValueKind.Object)
        {
            var allowList = new List<string>();
            var denyList = new List<string>();
            foreach (var prop in toolsEl.EnumerateObject())
            {
                var toolName = prop.Name.Trim();
                if (string.IsNullOrWhiteSpace(toolName))
                {
                    continue;
                }

                if (prop.Value.ValueKind == JsonValueKind.True)
                {
                    allowList.Add(toolName);
                }
                else if (prop.Value.ValueKind == JsonValueKind.False)
                {
                    denyList.Add(toolName);
                }
            }

            return (
                allowList.Count > 0 ? allowList : null,
                denyList.Count > 0 ? denyList : null);
        }

        return (null, null);
    }

    private static CustomAgentBashRulesDto? ParseBashRules(JsonElement root)
    {
        if (!TryGetPropertyCI(root, "bash", out var bashEl) || bashEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var allow = GetStringListCI(bashEl, "allow");
        var deny = GetStringListCI(bashEl, "deny");
        var ask = GetStringListCI(bashEl, "ask");
        var defaultAction = NormalizeBashAction(GetStringCI(bashEl, "defaultAction") ?? GetStringCI(bashEl, "default"));

        if (allow is null && deny is null && ask is null && defaultAction is null)
        {
            return null;
        }

        return new CustomAgentBashRulesDto(allow, deny, ask, defaultAction);
    }

    private static string? NormalizeWorkspaceScope(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim().ToLowerInvariant();
        return trimmed is "readonly" or "write" ? trimmed : null;
    }

    private static string? NormalizeBashAction(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim().ToLowerInvariant();
        return trimmed is "allow" or "ask" or "deny" ? trimmed : null;
    }

    private static string SanitizeId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var cleaned = Regex.Replace(raw.Trim(), @"[^a-zA-Z0-9_\-\.]", "-").Trim('-');
        return cleaned;
    }

    private static IReadOnlyList<string>? MergeDistinctLists(
        IReadOnlyList<string>? first,
        IReadOnlyList<string>? second)
    {
        if ((first is null || first.Count == 0) && (second is null || second.Count == 0))
        {
            return null;
        }

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        if (first is not null)
        {
            foreach (var item in first)
            {
                if (!string.IsNullOrWhiteSpace(item) && set.Add(item.Trim()))
                {
                    result.Add(item.Trim());
                }
            }
        }
        if (second is not null)
        {
            foreach (var item in second)
            {
                if (!string.IsNullOrWhiteSpace(item) && set.Add(item.Trim()))
                {
                    result.Add(item.Trim());
                }
            }
        }

        return result.Count > 0 ? result : null;
    }

    private static bool TryGetPropertyCI(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in obj.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string? GetStringCI(JsonElement obj, string name)
        => TryGetPropertyCI(obj, name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static int? GetIntCI(JsonElement obj, string name)
        => TryGetPropertyCI(obj, name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var val)
            ? val
            : null;

    private static bool? GetBoolCI(JsonElement obj, string name)
        => TryGetPropertyCI(obj, name, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? el.GetBoolean()
            : null;

    private static IReadOnlyList<string>? GetStringListCI(JsonElement obj, string name)
        => TryGetPropertyCI(obj, name, out var el) && el.ValueKind == JsonValueKind.Array
            ? ReadStringArray(el)
            : null;

    private static IReadOnlyList<string>? ReadStringArray(JsonElement arrayEl)
    {
        var list = new List<string>();
        foreach (var item in arrayEl.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var s = item.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(s))
                {
                    list.Add(s);
                }
            }
        }

        return list.Count > 0 ? list : null;
    }

    private static bool HasReparsePointEscape(string canonicalRoot, string targetPath)
    {
        var canonical = TryCanonicalizeExistingPath(targetPath);
        return string.IsNullOrWhiteSpace(canonical) || !PermissionGuard.IsInsideDirectory(canonicalRoot, canonical);
    }

    private static string? TryCanonicalizeExistingPath(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            if (File.Exists(full))
            {
                var info = new FileInfo(full);
                var target = info.ResolveLinkTarget(returnFinalTarget: true);
                return Path.GetFullPath(target?.FullName ?? full);
            }
            if (Directory.Exists(full))
            {
                var info = new DirectoryInfo(full);
                var target = info.ResolveLinkTarget(returnFinalTarget: true);
                return Path.GetFullPath(target?.FullName ?? full);
            }
            return full;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// Evaluates shell commands against a custom agent's bash allow/deny/ask rules using
/// PowerShellCommandAnalyzer so compound statements, aliases, and nested shells cannot bypass rules.
/// </summary>
public static class BashRuleEvaluator
{
    public static BashRuleEvaluationResult Evaluate(
        string command,
        CustomAgentBashRulesDto? rules,
        PowerShellCommandAnalyzer? analyzer = null)
    {
        if (rules is null)
        {
            return new BashRuleEvaluationResult(BashRuleDecision.Defer);
        }

        var hasDeny = rules.Deny is { Count: > 0 };
        var hasAsk = rules.Ask is { Count: > 0 };
        var hasAllow = rules.Allow is { Count: > 0 };
        var defaultAction = rules.DefaultAction?.Trim().ToLowerInvariant();

        if (!hasDeny && !hasAsk && !hasAllow && string.IsNullOrWhiteSpace(defaultAction))
        {
            return new BashRuleEvaluationResult(BashRuleDecision.Defer);
        }

        var effectiveAnalyzer = analyzer ?? new PowerShellCommandAnalyzer();
        var analysis = effectiveAnalyzer.Analyze(command ?? string.Empty);

        if (analysis.IsFailClosed || analysis.HasDynamicInvocation || analysis.HasObfuscation || analysis.HasInvalidEncoding)
        {
            if (hasAllow || hasDeny || defaultAction is "deny" or "ask")
            {
                return new BashRuleEvaluationResult(
                    BashRuleDecision.Deny,
                    Reason: "Custom agent bash rules block dynamic, obfuscated, or unparseable shell commands.");
            }
        }

        if (analysis.Statements.Count == 0)
        {
            if (hasAllow || defaultAction == "deny")
            {
                return new BashRuleEvaluationResult(
                    BashRuleDecision.Deny,
                    Reason: "Empty or unrecognized shell command is not permitted by agent bash rules.");
            }
            if (defaultAction == "ask")
            {
                return new BashRuleEvaluationResult(
                    BashRuleDecision.Ask,
                    Reason: "Agent bash rules require confirmation for this command.");
            }
            return new BashRuleEvaluationResult(BashRuleDecision.Defer);
        }

        var sawAllow = false;
        var sawAsk = false;
        string? askRule = null;

        foreach (var stmt in analysis.Statements)
        {
            var candidates = BuildCandidateTexts(stmt);

            if (TryMatchAny(rules.Deny, candidates, out var matchedDeny))
            {
                return new BashRuleEvaluationResult(
                    BashRuleDecision.Deny,
                    MatchedRule: matchedDeny,
                    Reason: $"Command blocked by agent bash.deny rule '{matchedDeny}'.");
            }

            if (TryMatchAny(rules.Ask, candidates, out var matchedAsk))
            {
                sawAsk = true;
                askRule ??= matchedAsk;
                continue;
            }

            if (hasAllow)
            {
                if (TryMatchAny(rules.Allow, candidates, out _))
                {
                    sawAllow = true;
                    continue;
                }

                if (string.Equals(defaultAction, "allow", StringComparison.Ordinal))
                {
                    sawAllow = true;
                    continue;
                }

                if (string.Equals(defaultAction, "ask", StringComparison.Ordinal))
                {
                    sawAsk = true;
                    askRule ??= "defaultAction:ask";
                    continue;
                }

                return new BashRuleEvaluationResult(
                    BashRuleDecision.Deny,
                    Reason: $"Command '{stmt.OriginalCommand}' is not in agent bash.allow whitelist.");
            }

            if (string.Equals(defaultAction, "deny", StringComparison.Ordinal))
            {
                return new BashRuleEvaluationResult(
                    BashRuleDecision.Deny,
                    Reason: $"Command '{stmt.OriginalCommand}' denied by agent bash.defaultAction='deny'.");
            }

            if (string.Equals(defaultAction, "ask", StringComparison.Ordinal))
            {
                sawAsk = true;
                askRule ??= "defaultAction:ask";
            }
        }

        if (sawAsk)
        {
            return new BashRuleEvaluationResult(
                BashRuleDecision.Ask,
                MatchedRule: askRule,
                Reason: $"Agent bash rules require confirmation ({askRule}).");
        }

        if (sawAllow || string.Equals(defaultAction, "allow", StringComparison.Ordinal))
        {
            return new BashRuleEvaluationResult(BashRuleDecision.Allow);
        }

        return new BashRuleEvaluationResult(BashRuleDecision.Defer);
    }

    private static IReadOnlyList<string> BuildCandidateTexts(AnalyzedCommandStatement stmt)
    {
        var list = new List<string>(5);
        var raw = stmt.RawText.Trim();
        if (!string.IsNullOrWhiteSpace(raw))
        {
            list.Add(raw);
        }

        var argsJoined = stmt.Arguments.Count > 0 ? string.Join(" ", stmt.Arguments) : string.Empty;
        if (!string.IsNullOrWhiteSpace(stmt.OriginalCommand))
        {
            var withOrig = string.IsNullOrEmpty(argsJoined)
                ? stmt.OriginalCommand
                : $"{stmt.OriginalCommand} {argsJoined}";
            list.Add(withOrig);
            list.Add(stmt.OriginalCommand);
        }

        if (!string.IsNullOrWhiteSpace(stmt.NormalizedCommand) &&
            !string.Equals(stmt.NormalizedCommand, stmt.OriginalCommand, StringComparison.OrdinalIgnoreCase))
        {
            var withNorm = string.IsNullOrEmpty(argsJoined)
                ? stmt.NormalizedCommand
                : $"{stmt.NormalizedCommand} {argsJoined}";
            list.Add(withNorm);
            list.Add(stmt.NormalizedCommand);
        }

        return list;
    }

    private static bool TryMatchAny(
        IReadOnlyList<string>? patterns,
        IReadOnlyList<string> candidates,
        out string? matchedPattern)
    {
        matchedPattern = null;
        if (patterns is null || patterns.Count == 0)
        {
            return false;
        }

        foreach (var rawPattern in patterns)
        {
            if (string.IsNullOrWhiteSpace(rawPattern))
            {
                continue;
            }

            var pattern = rawPattern.Trim();
            foreach (var candidate in candidates)
            {
                if (IsPatternMatch(pattern, candidate))
                {
                    matchedPattern = pattern;
                    return true;
                }
            }
        }

        return false;
    }

    internal static bool IsPatternMatch(string pattern, string candidate)
    {
        if (string.Equals(pattern, "*", StringComparison.Ordinal))
        {
            return true;
        }

        if (!pattern.Contains('*') && !pattern.Contains('?'))
        {
            // Exact match or command prefix followed by whitespace (e.g. "git status" matches "git status -s").
            if (string.Equals(candidate, pattern, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return candidate.Length > pattern.Length &&
                   candidate.StartsWith(pattern, StringComparison.OrdinalIgnoreCase) &&
                   char.IsWhiteSpace(candidate[pattern.Length]);
        }

        var regexPattern = "^" + Regex.Escape(pattern)
            .Replace("\\*", ".*")
            .Replace("\\?", ".") + "$";
        return Regex.IsMatch(candidate, regexPattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
    }
}
