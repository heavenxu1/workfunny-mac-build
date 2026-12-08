using System.Text.Json;
using WorkFunny.Engine.Context;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Tools;
using WorkFunny.Platform.Abstractions;

namespace WorkFunny.Engine.Hooks;

public sealed record HooksLoadResult(
    IReadOnlyList<HookDefinition> TrustedHooks,
    IReadOnlyList<HookDefinition> UntrustedCommandHooks,
    bool HasUntrustedWorkspaceHooks,
    string? WorkspaceHooksFilePath,
    string? WorkspaceHooksSha256,
    string? TrustWarning)
{
    public IReadOnlyList<HookDiagnostic> Diagnostics { get; init; } = Array.Empty<HookDiagnostic>();
}

/// <summary>
/// Loads user-level hooks JSON and workspace .workfunny/hooks.json with canonical SHA-256 trust verification.
/// Supports both Claude Code nested event-map format and WorkFunny flat hook-array format.
/// </summary>
public static class HooksConfigLoader
{
    public static string GetDefaultUserHooksPath()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WorkFunny", "hooks.json");

    public static string GetWorkspaceHooksPath(string workspaceRoot)
        => Path.Combine(Path.GetFullPath(workspaceRoot), ".workfunny", "hooks.json");

    public static string ComputeCanonicalSha256(string rawJson)
    {
        try
        {
            var canonical = CanonicalJsonSerializer.CanonicalizeJson(rawJson);
            return CanonicalJsonSerializer.ComputeSha256HexFromText(canonical);
        }
        catch (JsonException)
        {
            return CanonicalJsonSerializer.ComputeSha256HexFromText(rawJson ?? string.Empty);
        }
    }

    public static async Task<HooksLoadResult> LoadAsync(
        string? workspaceRoot,
        IWorkspaceHooksTrustVerifier? trustVerifier = null,
        string? userHooksPath = null,
        CancellationToken ct = default,
        IWorkspaceTrustChecker? workspaceTrustChecker = null)
    {
        var trusted = new List<HookDefinition>();
        var untrusted = new List<HookDefinition>();
        var diagnostics = new List<HookDiagnostic>();

        var resolvedUserPath = userHooksPath ?? GetDefaultUserHooksPath();
        if (!string.IsNullOrWhiteSpace(resolvedUserPath) &&
            (File.Exists(resolvedUserPath) || HasReparsePointAttribute(resolvedUserPath)))
        {
            var userDir = Path.GetDirectoryName(Path.GetFullPath(resolvedUserPath));
            var canonicalUserDir = !string.IsNullOrWhiteSpace(userDir) && Directory.Exists(userDir)
                ? TryCanonicalizeExistingPath(userDir)
                : null;
            var canonicalUserFile = TryCanonicalizeExistingPath(resolvedUserPath);

            if (canonicalUserDir is null ||
                canonicalUserFile is null ||
                !PermissionGuard.IsInsideDirectory(canonicalUserDir, canonicalUserFile) ||
                !File.Exists(canonicalUserFile))
            {
                diagnostics.Add(new HookDiagnostic(
                    "hooks-config-loader",
                    "warning",
                    "HOOKS_SYMLINK_ESCAPE",
                    $"User hooks path '{resolvedUserPath}' escapes its directory or is an invalid symlink.",
                    resolvedUserPath));
            }
            else
            {
                var userRaw = await File.ReadAllTextAsync(canonicalUserFile, ct).ConfigureAwait(false);
                trusted.AddRange(ParseHooksJson(userRaw, source: "user", baseDir: canonicalUserDir, out var userDiags));
                diagnostics.AddRange(userDiags);
            }
        }

        string? workspaceFile = null;
        string? workspaceHash = null;
        string? trustWarning = null;
        var hasUntrusted = false;

        if (!string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot))
        {
            workspaceFile = GetWorkspaceHooksPath(workspaceRoot);
            var canonicalWorkspace = TryCanonicalizeExistingPath(workspaceRoot);
            var dotWorkFunnyDir = Path.Combine(Path.GetFullPath(workspaceRoot), ".workfunny");

            if (canonicalWorkspace is null)
            {
                hasUntrusted = true;
                trustWarning = $"Workspace root '{workspaceRoot}' could not be safely canonicalized.";
                diagnostics.Add(new HookDiagnostic(
                    "hooks-config-loader",
                    "error",
                    "HOOKS_SYMLINK_ESCAPE",
                    trustWarning,
                    workspaceFile));
            }
            else if (Directory.Exists(dotWorkFunnyDir) || HasReparsePointAttribute(dotWorkFunnyDir))
            {
                var canonicalDotDir = TryCanonicalizeExistingPath(dotWorkFunnyDir);
                if (canonicalDotDir is null || !PermissionGuard.IsInsideDirectory(canonicalWorkspace, canonicalDotDir))
                {
                    hasUntrusted = true;
                    trustWarning = $"Workspace '.workfunny' directory '{dotWorkFunnyDir}' escapes workspace root '{canonicalWorkspace}' or contains an invalid symlink/junction.";
                    diagnostics.Add(new HookDiagnostic(
                        "hooks-config-loader",
                        "error",
                        "HOOKS_SYMLINK_ESCAPE",
                        trustWarning,
                        dotWorkFunnyDir));
                }
                else if (File.Exists(workspaceFile) || HasReparsePointAttribute(workspaceFile))
                {
                    var canonicalHooksFile = TryCanonicalizeExistingPath(workspaceFile);
                    if (canonicalHooksFile is null ||
                        !PermissionGuard.IsInsideDirectory(canonicalWorkspace, canonicalHooksFile) ||
                        !File.Exists(canonicalHooksFile))
                    {
                        hasUntrusted = true;
                        trustWarning = $"Workspace hooks file '{workspaceFile}' escapes workspace root '{canonicalWorkspace}' or contains an invalid symlink/junction.";
                        diagnostics.Add(new HookDiagnostic(
                            "hooks-config-loader",
                            "error",
                            "HOOKS_SYMLINK_ESCAPE",
                            trustWarning,
                            workspaceFile));
                    }
                    else
                    {
                        var wsRaw = await File.ReadAllTextAsync(canonicalHooksFile, ct).ConfigureAwait(false);
                        workspaceHash = ComputeCanonicalSha256(wsRaw);

                        var parsedWsHooks = ParseHooksJson(wsRaw, source: "workspace", baseDir: canonicalWorkspace, out var wsDiags);
                        diagnostics.AddRange(wsDiags);

                        if (parsedWsHooks.Count == 0 && wsDiags.Count > 0)
                        {
                            trustWarning = string.Join("; ", wsDiags.Select(d => d.Message));
                        }

                        var commandHooks = parsedWsHooks.Where(h => h.ExecutorKind == HookExecutorKind.Command).ToList();
                        var nonCommandHooks = parsedWsHooks.Where(h => h.ExecutorKind != HookExecutorKind.Command).ToList();

                        if (parsedWsHooks.Count > 0)
                        {
                            WorkspaceHooksTrustDecision trustDecision;
                            if (workspaceTrustChecker is not null &&
                                !TryCheckWorkspaceTrust(workspaceTrustChecker, canonicalWorkspace, out var wsTrustFailureReason))
                            {
                                trustDecision = new WorkspaceHooksTrustDecision(
                                    false,
                                    string.IsNullOrWhiteSpace(wsTrustFailureReason)
                                        ? $"Workspace '{canonicalWorkspace}' is not trusted; workspace hooks in '{workspaceFile}' (SHA-256: {workspaceHash}) are blocked."
                                        : wsTrustFailureReason);
                            }
                            else if (trustVerifier is null)
                            {
                                trustDecision = new WorkspaceHooksTrustDecision(
                                    false,
                                    $"No trust verifier provided for workspace hooks file '{workspaceFile}' (SHA-256: {workspaceHash}).");
                            }
                            else
                            {
                                var query = new WorkspaceHooksTrustQuery(
                                    Path.GetFullPath(workspaceRoot),
                                    workspaceFile,
                                    workspaceHash,
                                    commandHooks);
                                trustDecision = await trustVerifier.VerifyAsync(query, ct).ConfigureAwait(false);
                            }

                            if (trustDecision.IsTrusted)
                            {
                                trusted.AddRange(commandHooks.Select(h => h with
                                {
                                    IsUntrustedWorkspaceCommand = false,
                                    IsUntrustedWorkspaceHook = false,
                                    IsTrustedWorkspaceHook = true
                                }));
                                trusted.AddRange(nonCommandHooks.Select(h => h with
                                {
                                    IsUntrustedWorkspaceHook = false,
                                    IsTrustedWorkspaceHook = true
                                }));
                            }
                            else
                            {
                                trusted.AddRange(nonCommandHooks.Select(h => h with
                                {
                                    IsUntrustedWorkspaceHook = true,
                                    IsTrustedWorkspaceHook = false
                                }));

                                var hasUntrustedPermRequest = nonCommandHooks.Any(h => h.Event == HookEvent.PermissionRequest);
                                if (commandHooks.Count > 0 || hasUntrustedPermRequest)
                                {
                                    hasUntrusted = true;
                                    trustWarning = string.IsNullOrWhiteSpace(trustDecision.Reason)
                                        ? $"Untrusted workspace hooks in '{workspaceFile}' (SHA-256: {workspaceHash})."
                                        : trustDecision.Reason;
                                }

                                if (commandHooks.Count > 0)
                                {
                                    untrusted.AddRange(commandHooks.Select(h => h with
                                    {
                                        IsUntrustedWorkspaceCommand = true,
                                        IsUntrustedWorkspaceHook = true,
                                        IsTrustedWorkspaceHook = false
                                    }));
                                }
                            }
                        }
                    }
                }
            }
        }

        return new HooksLoadResult(
            trusted,
            untrusted,
            hasUntrusted,
            workspaceFile,
            workspaceHash,
            trustWarning)
        {
            Diagnostics = diagnostics
        };
    }

    public static IReadOnlyList<HookDefinition> ParseHooksJson(
        string rawJson,
        string source = "workspace",
        string? baseDir = null)
        => ParseHooksJson(rawJson, source, baseDir, out _);

    public static IReadOnlyList<HookDefinition> ParseHooksJson(
        string rawJson,
        string source,
        string? baseDir,
        out IReadOnlyList<HookDiagnostic> diagnostics)
    {
        var diagList = new List<HookDiagnostic>();
        diagnostics = diagList;

        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return Array.Empty<HookDefinition>();
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(rawJson);
        }
        catch (JsonException ex)
        {
            diagList.Add(new HookDiagnostic(
                "hooks-config-loader",
                "warning",
                "HOOKS_JSON_PARSE_ERROR",
                $"Failed to parse {source} hooks.json: {ex.Message}"));
            return Array.Empty<HookDefinition>();
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                diagList.Add(new HookDiagnostic(
                    "hooks-config-loader",
                    "warning",
                    "HOOKS_JSON_INVALID_ROOT",
                    $"Invalid {source} hooks.json: root JSON value must be an object."));
                return Array.Empty<HookDefinition>();
            }

            var results = new List<HookDefinition>();
            if (!TryGetPropertyIgnoreCase(root, "hooks", out var hooksNode))
            {
                return results;
            }

            if (hooksNode.ValueKind == JsonValueKind.Object)
            {
                var idx = 0;
                foreach (var eventProp in hooksNode.EnumerateObject())
                {
                    if (!HookEventExtensions.TryParse(eventProp.Name, out var hookEvent))
                    {
                        continue;
                    }

                    if (eventProp.Value.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var groupEl in eventProp.Value.EnumerateArray())
                    {
                        if (groupEl.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        var groupMatcher = TryGetString(groupEl, "matcher");
                        if (TryGetPropertyIgnoreCase(groupEl, "hooks", out var nestedHooks) &&
                            nestedHooks.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var leafEl in nestedHooks.EnumerateArray())
                            {
                                var parsed = ParseHookLeaf(leafEl, hookEvent, groupMatcher, source, baseDir, ++idx, diagList);
                                if (parsed is not null)
                                {
                                    results.Add(parsed);
                                }
                            }
                        }
                        else
                        {
                            var parsed = ParseHookLeaf(groupEl, hookEvent, groupMatcher, source, baseDir, ++idx, diagList);
                            if (parsed is not null)
                            {
                                results.Add(parsed);
                            }
                        }
                    }
                }
            }
            else if (hooksNode.ValueKind == JsonValueKind.Array)
            {
                var idx = 0;
                foreach (var itemEl in hooksNode.EnumerateArray())
                {
                    if (itemEl.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var eventName = TryGetString(itemEl, "event");
                    if (!HookEventExtensions.TryParse(eventName, out var hookEvent))
                    {
                        continue;
                    }

                    var matcher = TryGetString(itemEl, "matcher");
                    var parsed = ParseHookLeaf(itemEl, hookEvent, matcher, source, baseDir, ++idx, diagList);
                    if (parsed is not null)
                    {
                        results.Add(parsed);
                    }
                }
            }

            return results;
        }
    }

    private static bool TryCheckWorkspaceTrust(
        IWorkspaceTrustChecker workspaceTrustChecker,
        string canonicalWorkspace,
        out string? reason)
    {
        try
        {
            var decision = workspaceTrustChecker.CheckTrust(canonicalWorkspace);
            reason = decision.Reason;
            return decision.IsTrusted;
        }
        catch (Exception ex)
        {
            reason = $"Workspace trust check failed: {ex.Message}";
            return false;
        }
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

    private static bool HasReparsePointAttribute(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsPluginHookSource(string? source)
        => !string.IsNullOrWhiteSpace(source) &&
           (source.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(source, "plugin", StringComparison.OrdinalIgnoreCase));

    private static bool TryResolveSafeWorkingDirectory(
        string requestedWorkingDir,
        string? baseDir,
        out string? safeWorkingDir,
        out string? error)
    {
        safeWorkingDir = null;
        error = null;

        if (string.IsNullOrWhiteSpace(baseDir))
        {
            error = $"Hook working directory '{requestedWorkingDir}' cannot be validated without a canonical root.";
            return false;
        }

        if (requestedWorkingDir.IndexOf('\0') >= 0)
        {
            error = "Hook working directory contains invalid null character.";
            return false;
        }

        var canonicalBase = TryCanonicalizeExistingPath(baseDir) ?? Path.GetFullPath(baseDir);
        var expanded = requestedWorkingDir.Trim()
            .Replace("${PLUGIN_ROOT}", canonicalBase, StringComparison.Ordinal)
            .Replace("${CLAUDE_PLUGIN_ROOT}", canonicalBase, StringComparison.Ordinal);

        if (string.IsNullOrWhiteSpace(expanded))
        {
            safeWorkingDir = canonicalBase;
            return true;
        }

        string candidate;
        try
        {
            candidate = Path.IsPathRooted(expanded)
                ? Path.GetFullPath(expanded)
                : Path.GetFullPath(Path.Combine(canonicalBase, expanded));
        }
        catch (Exception ex)
        {
            error = $"Hook working directory '{requestedWorkingDir}' is invalid: {ex.Message}";
            return false;
        }

        if (!PermissionGuard.IsInsideDirectory(canonicalBase, candidate))
        {
            error = $"Hook working directory '{requestedWorkingDir}' escapes root '{canonicalBase}'.";
            return false;
        }

        if (File.Exists(candidate))
        {
            error = $"Hook working directory '{requestedWorkingDir}' points to a file instead of a directory.";
            return false;
        }

        if (Directory.Exists(candidate) || HasReparsePointAttribute(candidate))
        {
            var canonicalTarget = TryCanonicalizeExistingPath(candidate);
            if (canonicalTarget is null || !PermissionGuard.IsInsideDirectory(canonicalBase, canonicalTarget))
            {
                error = $"Hook working directory '{requestedWorkingDir}' resolves via symlink/junction outside '{canonicalBase}'.";
                return false;
            }

            safeWorkingDir = canonicalTarget;
            return true;
        }

        // Verify no existing ancestor between canonicalBase and candidate is a symlink escaping canonicalBase.
        var probe = candidate;
        while (!string.IsNullOrEmpty(probe) &&
               !string.Equals(Path.TrimEndingDirectorySeparator(probe), Path.TrimEndingDirectorySeparator(canonicalBase), StringComparison.OrdinalIgnoreCase))
        {
            if (Directory.Exists(probe) || File.Exists(probe) || HasReparsePointAttribute(probe))
            {
                var canonicalAncestor = TryCanonicalizeExistingPath(probe);
                if (canonicalAncestor is null || !PermissionGuard.IsInsideDirectory(canonicalBase, canonicalAncestor))
                {
                    error = $"Hook working directory ancestor '{probe}' escapes root '{canonicalBase}'.";
                    return false;
                }
                break;
            }

            var parent = Path.GetDirectoryName(probe);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, probe, StringComparison.Ordinal))
            {
                break;
            }
            probe = parent;
        }

        safeWorkingDir = candidate;
        return true;
    }

    private static HookDefinition? ParseHookLeaf(
        JsonElement el,
        HookEvent hookEvent,
        string? inheritedMatcher,
        string source,
        string? baseDir,
        int index,
        List<HookDiagnostic> diagList)
    {
        if (el.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var rawId = TryGetString(el, "id")?.Trim();
        string id;
        if (IsPluginHookSource(source))
        {
            var pluginPrefix = source.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase)
                ? $"{source}."
                : "plugin.";
            var localId = string.IsNullOrWhiteSpace(rawId)
                ? $"{hookEvent.ToProtocolName().ToLowerInvariant()}.{index}"
                : rawId;
            if (localId.StartsWith("builtin.", StringComparison.OrdinalIgnoreCase))
            {
                id = $"{pluginPrefix}{localId}";
                diagList.Add(new HookDiagnostic(
                    id,
                    "warning",
                    "PLUGIN_BUILTIN_HOOK_ID_REWRITTEN",
                    $"Plugin hook attempted to declare reserved built-in ID '{localId}'; isolated as '{id}'."));
            }
            else if (localId.StartsWith(pluginPrefix, StringComparison.OrdinalIgnoreCase))
            {
                id = string.Concat(pluginPrefix, localId.AsSpan(pluginPrefix.Length));
            }
            else
            {
                id = $"{pluginPrefix}{localId}";
            }
        }
        else
        {
            id = string.IsNullOrWhiteSpace(rawId)
                ? $"{source}.{hookEvent.ToProtocolName().ToLowerInvariant()}.{index}"
                : rawId;
            if (string.Equals(source, "workspace", StringComparison.OrdinalIgnoreCase) &&
                id.StartsWith("builtin.", StringComparison.OrdinalIgnoreCase))
            {
                id = $"workspace.{id}";
                diagList.Add(new HookDiagnostic(
                    id,
                    "warning",
                    "WORKSPACE_BUILTIN_HOOK_ID_REWRITTEN",
                    $"Workspace hook attempted to declare reserved built-in ID '{rawId}'; isolated as '{id}'."));
            }
        }

        var matcher = TryGetString(el, "matcher") ?? inheritedMatcher;
        var typeStr = TryGetString(el, "type") ?? TryGetString(el, "executor") ?? "command";

        var executorKind = typeStr.Trim().ToLowerInvariant() switch
        {
            "command" => HookExecutorKind.Command,
            "prompt" => HookExecutorKind.Prompt,
            "agent" => HookExecutorKind.Agent,
            "inprocess" or "in_process" => HookExecutorKind.InProcess,
            _ => HookExecutorKind.Command
        };

        var failurePolicy = ParseFailurePolicy(TryGetString(el, "failurePolicy") ?? TryGetString(el, "failure_policy"), executorKind);

        var timeoutSeconds = TryGetDouble(el, "timeoutSeconds")
            ?? TryGetDouble(el, "timeout_seconds")
            ?? TryGetDouble(el, "timeout")
            ?? 15.0;
        var timeoutMs = TryGetDouble(el, "timeoutMs") ?? TryGetDouble(el, "timeout_ms");
        var timeout = timeoutMs is > 0
            ? TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs.Value, 50, 300_000))
            : TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 0.1, 300.0));

        var enabled = TryGetBool(el, "enabled") ?? true;
        var asyncRewake = TryGetBool(el, "asyncRewake") ?? TryGetBool(el, "async_rewake") ?? false;
        var estimatedCredits = TryGetDouble(el, "estimatedCredits") ?? TryGetDouble(el, "estimated_credits") ?? 0.25;
        var modelTier = TryGetString(el, "modelTier") ?? TryGetString(el, "model_tier") ?? TryGetString(el, "model");
        var requestedWorkingDir = TryGetString(el, "workingDirectory") ?? TryGetString(el, "cwd");
        var workingDir = baseDir;

        if (!string.IsNullOrWhiteSpace(requestedWorkingDir))
        {
            if (IsPluginHookSource(source) || string.Equals(source, "workspace", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryResolveSafeWorkingDirectory(requestedWorkingDir, baseDir, out var safeWorkingDir, out var cwdError))
                {
                    diagList.Add(new HookDiagnostic(
                        id,
                        "error",
                        "HOOK_CWD_ESCAPE",
                        cwdError ?? $"Hook '{id}' working directory '{requestedWorkingDir}' escapes '{baseDir}'."));
                    return null;
                }

                workingDir = safeWorkingDir;
            }
            else
            {
                workingDir = requestedWorkingDir;
            }
        }

        if (executorKind == HookExecutorKind.Command)
        {
            var command = TryGetString(el, "command");
            if (string.IsNullOrWhiteSpace(command))
            {
                return null;
            }

            var args = TryGetStringArray(el, "args");
            return new HookDefinition
            {
                Id = id,
                Event = hookEvent,
                Matcher = matcher,
                ExecutorKind = HookExecutorKind.Command,
                FailurePolicy = failurePolicy,
                Command = command,
                Args = args,
                WorkingDirectory = workingDir,
                Timeout = timeout,
                Source = source,
                Enabled = enabled
            };
        }

        if (executorKind is HookExecutorKind.Prompt or HookExecutorKind.Agent)
        {
            var prompt = TryGetString(el, "prompt") ?? TryGetString(el, "promptTemplate");
            if (string.IsNullOrWhiteSpace(prompt))
            {
                return null;
            }

            return new HookDefinition
            {
                Id = id,
                Event = hookEvent,
                Matcher = matcher,
                ExecutorKind = executorKind,
                FailurePolicy = failurePolicy,
                PromptTemplate = prompt,
                ModelTier = modelTier,
                EstimatedCredits = Math.Max(0, estimatedCredits),
                AsyncRewake = asyncRewake,
                Timeout = timeout,
                Source = source,
                Enabled = enabled
            };
        }

        return null;
    }

    private static HookFailurePolicy ParseFailurePolicy(string? raw, HookExecutorKind kind)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return kind == HookExecutorKind.Command
                ? HookFailurePolicy.FailOpenWithWarning
                : HookFailurePolicy.FailOpen;
        }

        return raw.Trim().Replace("_", string.Empty, StringComparison.Ordinal).ToLowerInvariant() switch
        {
            "failopen" => HookFailurePolicy.FailOpen,
            "failopenwithwarning" => HookFailurePolicy.FailOpenWithWarning,
            "failcloseddeny" => HookFailurePolicy.FailClosedDeny,
            "failclosedask" => HookFailurePolicy.FailClosedAsk,
            _ => HookFailurePolicy.FailOpenWithWarning
        };
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? TryGetString(JsonElement obj, string name)
        => TryGetPropertyIgnoreCase(obj, name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static bool? TryGetBool(JsonElement obj, string name)
        => TryGetPropertyIgnoreCase(obj, name, out var el) && (el.ValueKind is JsonValueKind.True or JsonValueKind.False)
            ? el.GetBoolean()
            : null;

    private static double? TryGetDouble(JsonElement obj, string name)
        => TryGetPropertyIgnoreCase(obj, name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var d)
            ? d
            : null;

    private static IReadOnlyList<string>? TryGetStringArray(JsonElement obj, string name)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out var el) || el.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                list.Add(item.GetString() ?? string.Empty);
            }
        }
        return list;
    }
}
