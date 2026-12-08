using System.Text.Json;
using System.Text.RegularExpressions;
using WorkFunny.Contracts.Dto;

namespace WorkFunny.Engine.Tools;

public enum PolicyLayer
{
    Managed = 0,
    Session = 1,
    ProjectLocal = 2,
    ProjectShared = 3,
    UserGlobal = 4
}

public enum RuleAction
{
    Deny = 0,
    Ask = 1,
    Allow = 2
}

public sealed record PolicyLayerConfig(
    IReadOnlyList<string>? Deny = null,
    IReadOnlyList<string>? Ask = null,
    IReadOnlyList<string>? Allow = null);

public sealed record PermissionRule(
    RuleAction Action,
    string ToolCategory,
    string? Specifier,
    PolicyLayer Layer,
    string RawRule)
{
    public static bool TryParse(string rawRule, RuleAction action, PolicyLayer layer, out PermissionRule? rule)
    {
        rule = null;
        if (string.IsNullOrWhiteSpace(rawRule))
        {
            return false;
        }

        var trimmed = rawRule.Trim();
        var openParen = trimmed.IndexOf('(');
        if (openParen < 0)
        {
            var cat = NormalizeToolCategory(trimmed);
            rule = new PermissionRule(action, cat, Specifier: null, layer, trimmed);
            return true;
        }

        if (openParen == 0 || !trimmed.EndsWith(')'))
        {
            return false;
        }

        var toolPart = trimmed[..openParen].Trim();
        var specPart = trimmed[(openParen + 1)..^1].Trim();
        if (string.IsNullOrWhiteSpace(toolPart))
        {
            return false;
        }

        var category = NormalizeToolCategory(toolPart);
        rule = new PermissionRule(
            action,
            category,
            string.IsNullOrEmpty(specPart) ? null : specPart,
            layer,
            trimmed);
        return true;
    }

    public static string NormalizeToolCategory(string toolName)
    {
        var trimmed = toolName.Trim();
        return trimmed.ToLowerInvariant() switch
        {
            "bash" or "run_command" or "command" or "shell" or "powershell" => "Bash",
            "read" or "read_file" or "list_dir" or "find_files" or "rg_search" or "office_read" or "ocr_recognize" or "code_outline" or "find_symbol" => "Read",
            "write" or "edit" or "write_file" or "edit_file" or "multi_edit_file" or "office_write" or "office_update_excel" or "office_update_docx" or "office_update_pptx" => "Write",
            "webfetch" or "web_fetch" or "websearch" or "web_search" => "WebFetch",
            "mcp" => "Mcp",
            _ when trimmed.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase) => "Mcp",
            _ => trimmed
        };
    }
}

public sealed record PermissionPolicyEngineOptions
{
    public string? WorkspaceRoot { get; init; }
    public string? ManagedPolicyPath { get; init; }
    public string? UserGlobalPolicyPath { get; init; }
    public SafePathResolverOptions? PathResolverOptions { get; init; }
    public IReadOnlyDictionary<PolicyLayer, PolicyLayerConfig>? InMemoryLayers { get; init; }
    public bool IsTrustedWorkspace { get; init; } = false;
}

public sealed record PermissionEvaluationResult(
    PermissionDecision Decision,
    string RiskLevel,
    string? Reason = null,
    string? MatchedRule = null,
    PolicyLayer? MatchedLayer = null,
    bool TaintWarning = false,
    string? TaintDetail = null,
    bool CanPersistRule = true,
    IReadOnlyList<string>? SuggestedRules = null,
    IReadOnlyList<string>? AllowedScopes = null,
    PathZone? ResolvedZone = null,
    string? ResolvedPath = null,
    CommandAnalysisResult? CommandAnalysis = null)
{
    public PermissionCheckResult ToLegacyResult() => new(Decision, Reason);
}

/// <summary>
/// 5-layer unified permission policy engine:
/// Managed > Session > ProjectLocal (.workfunny/permissions.local.json) > ProjectShared (.workfunny/permissions.json) > UserGlobal (%AppData%\WorkFunny\permissions.json).
/// Enforces strict Deny > Ask > Allow > Mode short-circuiting, SafePathResolver L0/L1/L2/L3 classification,
/// PowerShellCommandAnalyzer AST inspection, and TurnSecurityContext Taint exfiltration escalation.
/// </summary>
public sealed class PermissionPolicyEngine
{
    public static readonly IReadOnlyList<string> DefaultPersistScopes = ["once", "session", "project_local", "user_global"];
    public static readonly IReadOnlyList<string> TaintRestrictedScopes = ["once"];

    private static readonly PolicyLayer[] OrderedLayers =
    [
        PolicyLayer.Managed,
        PolicyLayer.Session,
        PolicyLayer.ProjectLocal,
        PolicyLayer.ProjectShared,
        PolicyLayer.UserGlobal
    ];

    private static readonly HashSet<string> OutboundMcpActionTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "send", "reply", "publish", "broadcast", "notify", "email", "post", "put",
        "upload", "export", "webhook", "transfer", "pay", "submit", "request", "sync",
        "push", "forward", "dispatch"
    };

    private readonly Lock _gate = new();
    private readonly Dictionary<PolicyLayer, List<PermissionRule>> _rulesByLayer = new();
    private readonly Dictionary<string, List<PermissionRule>> _sessionRulesById = new(StringComparer.Ordinal);
    private readonly PowerShellCommandAnalyzer _commandAnalyzer = new();
    private readonly SafePathResolver _pathResolver;
    private readonly string? _workspaceRoot;
    private readonly string? _managedPolicyPath;
    private readonly string _userGlobalPolicyPath;
    private readonly bool _isTrustedWorkspace;
    private bool _managedPolicyCorrupted;
    private string? _managedPolicyError;

    public PermissionPolicyEngine(PermissionPolicyEngineOptions? options = null)
    {
        options ??= new PermissionPolicyEngineOptions();
        _workspaceRoot = string.IsNullOrWhiteSpace(options.WorkspaceRoot) ? null : options.WorkspaceRoot.Trim();
        _managedPolicyPath = string.IsNullOrWhiteSpace(options.ManagedPolicyPath) ? null : options.ManagedPolicyPath.Trim();
        _userGlobalPolicyPath = string.IsNullOrWhiteSpace(options.UserGlobalPolicyPath)
            ? GetDefaultUserGlobalPolicyPath()
            : options.UserGlobalPolicyPath.Trim();
        _isTrustedWorkspace = options.IsTrustedWorkspace;
        _pathResolver = new SafePathResolver(options.PathResolverOptions);

        foreach (var layer in OrderedLayers)
        {
            _rulesByLayer[layer] = [];
        }

        ReloadFromDisk(_workspaceRoot);

        if (options.InMemoryLayers is not null)
        {
            foreach (var (layer, cfg) in options.InMemoryLayers)
            {
                if (layer == PolicyLayer.Session)
                {
                    LoadConstructorBaselineSessionConfig(cfg);
                }
                else
                {
                    LoadLayerConfig(layer, cfg);
                }
            }
        }
    }

    public SafePathResolver PathResolver => _pathResolver;
    public PowerShellCommandAnalyzer CommandAnalyzer => _commandAnalyzer;

    public void ReloadFromDisk(string? workspaceRoot = null)
    {
        var effectiveWorkspace = string.IsNullOrWhiteSpace(workspaceRoot) ? _workspaceRoot : workspaceRoot.Trim();
        lock (_gate)
        {
            _managedPolicyCorrupted = false;
            _managedPolicyError = null;
            _rulesByLayer[PolicyLayer.Managed].Clear();
            _rulesByLayer[PolicyLayer.ProjectLocal].Clear();
            _rulesByLayer[PolicyLayer.ProjectShared].Clear();
            _rulesByLayer[PolicyLayer.UserGlobal].Clear();

            if (!string.IsNullOrWhiteSpace(_managedPolicyPath))
            {
                LoadLayerFromFile(PolicyLayer.Managed, _managedPolicyPath);
            }

            if (!string.IsNullOrWhiteSpace(effectiveWorkspace))
            {
                LoadLayerFromFile(
                    PolicyLayer.ProjectLocal,
                    Path.Combine(effectiveWorkspace, ".workfunny", "permissions.local.json"));
                LoadLayerFromFile(
                    PolicyLayer.ProjectShared,
                    Path.Combine(effectiveWorkspace, ".workfunny", "permissions.json"));
            }

            LoadLayerFromFile(PolicyLayer.UserGlobal, _userGlobalPolicyPath);
        }
    }

    public void AddRule(PolicyLayer layer, RuleAction action, string rawRule, string? sessionId = null)
    {
        if (!PermissionRule.TryParse(rawRule, action, layer, out var parsed) || parsed is null)
        {
            throw new ArgumentException($"Invalid permission rule syntax: '{rawRule}'.", nameof(rawRule));
        }

        if (layer == PolicyLayer.ProjectShared &&
            action == RuleAction.Allow &&
            !_isTrustedWorkspace &&
            IsDangerousWildcardAllowRule(parsed))
        {
            return;
        }

        lock (_gate)
        {
            var list = GetRuleListLocked(layer, sessionId, createIfMissing: true)!;
            if (!list.Any(r => r.Action == parsed.Action &&
                               string.Equals(r.RawRule, parsed.RawRule, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(parsed);
            }
        }
    }

    public void ClearLayer(PolicyLayer layer, string? sessionId = null)
    {
        lock (_gate)
        {
            if (layer == PolicyLayer.Session)
            {
                if (sessionId is null)
                {
                    _sessionRulesById.Clear();
                    _rulesByLayer[PolicyLayer.Session].Clear();
                }
                else
                {
                    _sessionRulesById.Remove(NormalizeSessionBucket(sessionId));
                }
                return;
            }

            _rulesByLayer[layer].Clear();
        }
    }

    public void LoadLayerConfig(PolicyLayer layer, PolicyLayerConfig config, string? sessionId = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        lock (_gate)
        {
            AddRuleList(layer, RuleAction.Deny, config.Deny, sessionId);
            AddRuleList(layer, RuleAction.Ask, config.Ask, sessionId);
            AddRuleList(layer, RuleAction.Allow, config.Allow, sessionId);
        }
    }

    private void LoadConstructorBaselineSessionConfig(PolicyLayerConfig config)
    {
        lock (_gate)
        {
            var list = _rulesByLayer[PolicyLayer.Session];
            AddBaselineRulesLocked(list, RuleAction.Deny, config.Deny);
            AddBaselineRulesLocked(list, RuleAction.Ask, config.Ask);
            AddBaselineRulesLocked(list, RuleAction.Allow, config.Allow);
        }
    }

    private static void AddBaselineRulesLocked(List<PermissionRule> target, RuleAction action, IReadOnlyList<string>? rules)
    {
        if (rules is null)
        {
            return;
        }
        foreach (var raw in rules)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }
            if (!PermissionRule.TryParse(raw, action, PolicyLayer.Session, out var parsed) || parsed is null)
            {
                throw new ArgumentException($"Invalid permission rule syntax: '{raw}'.");
            }
            target.Add(parsed);
        }
    }

    public bool PersistRule(
        string scope,
        string ruleText,
        RuleAction action = RuleAction.Allow,
        string? workspaceRoot = null,
        string? sessionId = null)
    {
        if (string.IsNullOrWhiteSpace(ruleText))
        {
            return false;
        }

        var normalizedScope = (scope ?? "once").Trim().ToLowerInvariant();
        if (normalizedScope is "once" or "")
        {
            return false;
        }

        if (!PermissionRule.TryParse(ruleText, action, PolicyLayer.Session, out var parsed) || parsed is null)
        {
            throw new ArgumentException($"Invalid permission rule syntax: '{ruleText}'.", nameof(ruleText));
        }

        if (normalizedScope == "session")
        {
            AddRule(PolicyLayer.Session, action, parsed.RawRule, sessionId);
            return true;
        }

        var effectiveWorkspace = string.IsNullOrWhiteSpace(workspaceRoot) ? _workspaceRoot : workspaceRoot.Trim();
        PolicyLayer targetLayer;
        string targetFile;

        switch (normalizedScope)
        {
            case "project_local":
                if (string.IsNullOrWhiteSpace(effectiveWorkspace))
                {
                    throw new InvalidOperationException("WorkspaceRoot is required to persist a project_local rule.");
                }
                targetLayer = PolicyLayer.ProjectLocal;
                targetFile = Path.Combine(effectiveWorkspace, ".workfunny", "permissions.local.json");
                break;

            case "project_shared":
                if (string.IsNullOrWhiteSpace(effectiveWorkspace))
                {
                    throw new InvalidOperationException("WorkspaceRoot is required to persist a project_shared rule.");
                }
                targetLayer = PolicyLayer.ProjectShared;
                targetFile = Path.Combine(effectiveWorkspace, ".workfunny", "permissions.json");
                break;

            case "user_global":
                targetLayer = PolicyLayer.UserGlobal;
                targetFile = _userGlobalPolicyPath;
                break;

            default:
                throw new ArgumentException($"Unsupported persistence scope '{scope}'.", nameof(scope));
        }

        AddRule(targetLayer, action, parsed.RawRule);
        SaveRuleToJsonFile(targetFile, action, parsed.RawRule);
        return true;
    }

    public PermissionEvaluationResult EvaluateFileAccess(
        string rawPath,
        bool isWrite,
        string permissionMode,
        string? workspaceRoot = null,
        TurnSecurityContext? securityContext = null,
        string? toolNameOverride = null,
        string? sessionId = null)
    {
        var normalizedMode = PermissionModes.Normalize(permissionMode);
        var effectiveWorkspace = string.IsNullOrWhiteSpace(workspaceRoot) ? _workspaceRoot : workspaceRoot;
        var pathInfo = _pathResolver.ResolveAndClassify(rawPath, effectiveWorkspace);

        // 1. L0 Absolute Forbidden Zone (Hard Deny — cannot be overridden by any Allow rule or mode)
        if (pathInfo.IsL0Forbidden || pathInfo.Zone == PathZone.L0Forbidden)
        {
            return new PermissionEvaluationResult(
                PermissionDecision.Denied,
                RiskLevel: "critical",
                Reason: pathInfo.ForbiddenReason ?? $"Access to L0 forbidden path '{pathInfo.CanonicalPath}' is denied.",
                CanPersistRule: false,
                SuggestedRules: [],
                AllowedScopes: [],
                ResolvedZone: PathZone.L0Forbidden,
                ResolvedPath: pathInfo.CanonicalPath);
        }

        var ruleSnapshot = SnapshotRules(sessionId, out var managedError);
        if (managedError is not null)
        {
            return BuildManagedCorruptedDeny(managedError, resolvedZone: pathInfo.Zone, resolvedPath: pathInfo.CanonicalPath);
        }

        var category = isWrite ? "Write" : "Read";

        // 2. Strict Deny > Ask > Allow across all 5 layers
        var denyMatch = FindFirstMatchingFileRule(ruleSnapshot, RuleAction.Deny, category, toolNameOverride, pathInfo.CanonicalPath, rawPath, effectiveWorkspace);
        if (denyMatch is not null)
        {
            return new PermissionEvaluationResult(
                PermissionDecision.Denied,
                RiskLevel: "high",
                Reason: $"Blocked by {denyMatch.Layer} deny rule '{denyMatch.RawRule}'.",
                MatchedRule: FormatMatchedRule(denyMatch),
                MatchedLayer: denyMatch.Layer,
                CanPersistRule: false,
                SuggestedRules: [],
                AllowedScopes: [],
                ResolvedZone: pathInfo.Zone,
                ResolvedPath: pathInfo.CanonicalPath);
        }

        if (isWrite && normalizedMode is PermissionModes.Plan or PermissionModes.ReadOnly)
        {
            return new PermissionEvaluationResult(
                PermissionDecision.Denied,
                RiskLevel: "medium",
                Reason: $"{normalizedMode} mode does not allow modifying files.",
                CanPersistRule: false,
                SuggestedRules: [],
                AllowedScopes: [],
                ResolvedZone: pathInfo.Zone,
                ResolvedPath: pathInfo.CanonicalPath);
        }

        var suggestedFileRule = BuildSuggestedFileRule(category, pathInfo.CanonicalPath, effectiveWorkspace);

        var askMatch = FindFirstMatchingFileRule(ruleSnapshot, RuleAction.Ask, category, toolNameOverride, pathInfo.CanonicalPath, rawPath, effectiveWorkspace);
        if (askMatch is not null)
        {
            if (normalizedMode == PermissionModes.DontAsk)
            {
                return new PermissionEvaluationResult(
                    PermissionDecision.Denied,
                    RiskLevel: "high",
                    Reason: $"DontAsk mode denied path matching ask rule '{askMatch.RawRule}'.",
                    MatchedRule: FormatMatchedRule(askMatch),
                    MatchedLayer: askMatch.Layer,
                    CanPersistRule: false,
                    SuggestedRules: [],
                    AllowedScopes: [],
                    ResolvedZone: pathInfo.Zone,
                    ResolvedPath: pathInfo.CanonicalPath);
            }

            return new PermissionEvaluationResult(
                PermissionDecision.NeedsConfirmation,
                RiskLevel: isWrite ? "high" : "medium",
                Reason: $"Confirmation required by {askMatch.Layer} ask rule '{askMatch.RawRule}'.",
                MatchedRule: FormatMatchedRule(askMatch),
                MatchedLayer: askMatch.Layer,
                CanPersistRule: true,
                SuggestedRules: [suggestedFileRule],
                AllowedScopes: DefaultPersistScopes,
                ResolvedZone: pathInfo.Zone,
                ResolvedPath: pathInfo.CanonicalPath);
        }

        var allowMatch = FindFirstMatchingFileRule(ruleSnapshot, RuleAction.Allow, category, toolNameOverride, pathInfo.CanonicalPath, rawPath, effectiveWorkspace);
        if (allowMatch is not null)
        {
            return new PermissionEvaluationResult(
                PermissionDecision.Allowed,
                RiskLevel: "low",
                Reason: $"Allowed by {allowMatch.Layer} rule '{allowMatch.RawRule}'.",
                MatchedRule: FormatMatchedRule(allowMatch),
                MatchedLayer: allowMatch.Layer,
                CanPersistRule: false,
                SuggestedRules: [],
                AllowedScopes: [],
                ResolvedZone: pathInfo.Zone,
                ResolvedPath: pathInfo.CanonicalPath);
        }

        // 3. Mode & Zone fallback (L1/L2/L3 + Gesture/Session office read auth)
        var access = _pathResolver.CheckAccess(rawPath, effectiveWorkspace, isWrite, securityContext, normalizedMode);
        if (access.Decision == PermissionDecision.Allowed)
        {
            return new PermissionEvaluationResult(
                PermissionDecision.Allowed,
                RiskLevel: "low",
                Reason: access.Reason,
                CanPersistRule: false,
                SuggestedRules: [],
                AllowedScopes: [],
                ResolvedZone: pathInfo.Zone,
                ResolvedPath: pathInfo.CanonicalPath);
        }

        if (access.Decision == PermissionDecision.Denied)
        {
            return new PermissionEvaluationResult(
                PermissionDecision.Denied,
                RiskLevel: isWrite ? "high" : "medium",
                Reason: access.Reason,
                CanPersistRule: false,
                SuggestedRules: [],
                AllowedScopes: [],
                ResolvedZone: pathInfo.Zone,
                ResolvedPath: pathInfo.CanonicalPath);
        }

        return new PermissionEvaluationResult(
            PermissionDecision.NeedsConfirmation,
            RiskLevel: isWrite ? "high" : "medium",
            Reason: access.Reason,
            CanPersistRule: true,
            SuggestedRules: [suggestedFileRule],
            AllowedScopes: DefaultPersistScopes,
            ResolvedZone: pathInfo.Zone,
            ResolvedPath: pathInfo.CanonicalPath);
    }

    public PermissionEvaluationResult EvaluateCommand(
        string command,
        string permissionMode,
        string? workspaceRoot = null,
        TurnSecurityContext? securityContext = null,
        string? sessionId = null)
    {
        var normalizedMode = PermissionModes.Normalize(permissionMode);
        var effectiveWorkspace = string.IsNullOrWhiteSpace(workspaceRoot) ? _workspaceRoot : workspaceRoot;
        var analysis = _commandAnalyzer.Analyze(command);
        var ruleSnapshot = SnapshotRules(sessionId, out var managedError);
        if (managedError is not null)
        {
            return BuildManagedCorruptedDeny(managedError, commandAnalysis: analysis);
        }

        // 1. Validate all redirection write paths against L0 and Write rules FIRST.
        var hasExternalRedirectWrite = false;
        string? externalRedirectReason = null;
        foreach (var redirectPath in analysis.RedirectWritePaths)
        {
            if (PowerShellCommandAnalyzer.ContainsVariableOrEnvReference(redirectPath))
            {
                hasExternalRedirectWrite = true;
                externalRedirectReason ??= $"Command redirection target '{redirectPath}' contains unexpanded variable or environment reference (Fail-Closed).";
                continue;
            }

            var writeEval = EvaluateFileAccess(
                redirectPath,
                isWrite: true,
                normalizedMode,
                effectiveWorkspace,
                securityContext,
                toolNameOverride: "write_file",
                sessionId: sessionId);

            if (writeEval.Decision == PermissionDecision.Denied)
            {
                return writeEval with
                {
                    CommandAnalysis = analysis,
                    Reason = $"Command redirection write to '{redirectPath}' denied: {writeEval.Reason}"
                };
            }

            if (writeEval.Decision == PermissionDecision.NeedsConfirmation)
            {
                hasExternalRedirectWrite = true;
                externalRedirectReason ??= $"Command redirects output to external path '{writeEval.ResolvedPath ?? redirectPath}': {writeEval.Reason}";
            }
        }

        // 2. Check all Deny rules across all 5 layers (against full command + every parsed statement).
        var denyMatch = FindFirstMatchingBashRule(ruleSnapshot, RuleAction.Deny, command, analysis);
        if (denyMatch is not null)
        {
            return new PermissionEvaluationResult(
                PermissionDecision.Denied,
                RiskLevel: "critical",
                Reason: $"Command blocked by {denyMatch.Layer} deny rule '{denyMatch.RawRule}'.",
                MatchedRule: FormatMatchedRule(denyMatch),
                MatchedLayer: denyMatch.Layer,
                CanPersistRule: false,
                SuggestedRules: [],
                AllowedScopes: [],
                CommandAnalysis: analysis);
        }

        // 3. Plan / ReadOnly modes forbid shell execution.
        if (normalizedMode is PermissionModes.Plan or PermissionModes.ReadOnly)
        {
            return new PermissionEvaluationResult(
                PermissionDecision.Denied,
                RiskLevel: "medium",
                Reason: $"{normalizedMode} mode does not allow running terminal commands.",
                CanPersistRule: false,
                SuggestedRules: [],
                AllowedScopes: [],
                CommandAnalysis: analysis);
        }

        var suggestedRules = BuildSuggestedBashRules(command, analysis);

        // 4. Ask rules across all 5 layers.
        var askMatch = FindFirstMatchingBashRule(ruleSnapshot, RuleAction.Ask, command, analysis);
        if (askMatch is not null)
        {
            return BuildCommandAskOrDontAsk(
                normalizedMode,
                analysis,
                securityContext,
                RiskLevel: analysis.RiskLevel == "low" ? "medium" : analysis.RiskLevel,
                Reason: $"Confirmation required by {askMatch.Layer} ask rule '{askMatch.RawRule}'.",
                MatchedRule: FormatMatchedRule(askMatch),
                MatchedLayer: askMatch.Layer,
                suggestedRules);
        }

        // 4.5 Fail-Closed / Invalid Encoding / Dynamic Invocation MUST be enforced BEFORE Allow rules!
        if (analysis.IsFailClosed || analysis.HasInvalidEncoding)
        {
            return BuildCommandAskOrDontAsk(
                normalizedMode,
                analysis,
                securityContext,
                "critical",
                $"Fail-Closed security check triggered: {string.Join(" ", analysis.Findings)}",
                MatchedRule: null,
                MatchedLayer: null,
                suggestedRules: [],
                allowPersist: false);
        }

        if (analysis.HasDynamicInvocation)
        {
            return BuildCommandAskOrDontAsk(
                normalizedMode,
                analysis,
                securityContext,
                "high",
                $"Dynamic command invocation detected ({string.Join("; ", analysis.Findings)}); explicit confirmation required.",
                MatchedRule: null,
                MatchedLayer: null,
                suggestedRules: [],
                allowPersist: false);
        }

        // 5. Allow rules (only if NOT fail-closed/invalid-encoding/dynamic/obfuscated AND every statement is covered).
        if (!analysis.HasObfuscation)
        {
            var allowMatch = FindCoveringBashAllowRule(ruleSnapshot, command, analysis);
            if (allowMatch is not null && !hasExternalRedirectWrite)
            {
                return ApplyCommandTaintFuseIfNeeded(
                    new PermissionEvaluationResult(
                        PermissionDecision.Allowed,
                        RiskLevel: analysis.RiskLevel,
                        Reason: $"Allowed by {allowMatch.Layer} rule '{allowMatch.RawRule}'.",
                        MatchedRule: FormatMatchedRule(allowMatch),
                        MatchedLayer: allowMatch.Layer,
                        CanPersistRule: false,
                        SuggestedRules: [],
                        AllowedScopes: [],
                        CommandAnalysis: analysis),
                    normalizedMode,
                    analysis,
                    securityContext);
            }
        }

        // 6. Mode fallback + analyzer risk checks.
        if (hasExternalRedirectWrite)
        {
            return BuildCommandAskOrDontAsk(
                normalizedMode,
                analysis,
                securityContext,
                "high",
                externalRedirectReason ?? "Command redirects output outside workspace.",
                MatchedRule: null,
                MatchedLayer: null,
                suggestedRules);
        }

        if (normalizedMode == PermissionModes.AutoExecute)
        {
            return ApplyCommandTaintFuseIfNeeded(
                new PermissionEvaluationResult(
                    PermissionDecision.Allowed,
                    RiskLevel: analysis.RiskLevel,
                    Reason: "Allowed in auto_execute mode.",
                    CanPersistRule: false,
                    SuggestedRules: [],
                    AllowedScopes: [],
                    CommandAnalysis: analysis),
                normalizedMode,
                analysis,
                securityContext);
        }

        if (analysis.HasObfuscation || analysis.IsDestructive || analysis.HasNetworkCapability || analysis.RequiresConfirmation)
        {
            var reason = analysis.Findings.Count > 0
                ? string.Join(" ", analysis.Findings)
                : "Command requires user confirmation.";

            return BuildCommandAskOrDontAsk(
                normalizedMode,
                analysis,
                securityContext,
                analysis.RiskLevel == "low" ? "medium" : analysis.RiskLevel,
                reason,
                MatchedRule: null,
                MatchedLayer: null,
                suggestedRules);
        }

        return new PermissionEvaluationResult(
            PermissionDecision.Allowed,
            RiskLevel: "low",
            Reason: "Safe command allowed.",
            CanPersistRule: false,
            SuggestedRules: [],
            AllowedScopes: [],
            CommandAnalysis: analysis);
    }

    public PermissionEvaluationResult EvaluateWebFetch(
        string url,
        string permissionMode,
        TurnSecurityContext? securityContext = null,
        string? sessionId = null)
    {
        var normalizedMode = PermissionModes.Normalize(permissionMode);
        var ruleSnapshot = SnapshotRules(sessionId, out var managedError);
        if (managedError is not null)
        {
            return BuildManagedCorruptedDeny(managedError);
        }

        Uri.TryCreate(url, UriKind.Absolute, out var uri);
        var host = uri?.Host ?? string.Empty;
        var suggested = string.IsNullOrWhiteSpace(host) ? Array.Empty<string>() : new[] { $"WebFetch(domain:{host})" };

        // 1. Deny rules
        var denyMatch = FindFirstMatchingWebFetchRule(ruleSnapshot, RuleAction.Deny, url, host);
        if (denyMatch is not null)
        {
            return new PermissionEvaluationResult(
                PermissionDecision.Denied,
                RiskLevel: "high",
                Reason: $"Blocked by {denyMatch.Layer} deny rule '{denyMatch.RawRule}'.",
                MatchedRule: FormatMatchedRule(denyMatch),
                MatchedLayer: denyMatch.Layer,
                CanPersistRule: false,
                SuggestedRules: [],
                AllowedScopes: []);
        }

        // 2. Ask rules
        var askMatch = FindFirstMatchingWebFetchRule(ruleSnapshot, RuleAction.Ask, url, host);
        if (askMatch is not null)
        {
            var baseDecision = normalizedMode == PermissionModes.DontAsk
                ? PermissionDecision.Denied
                : PermissionDecision.NeedsConfirmation;

            var eval = new PermissionEvaluationResult(
                baseDecision,
                RiskLevel: "medium",
                Reason: baseDecision == PermissionDecision.Denied
                    ? $"DontAsk mode denied web_fetch matching ask rule '{askMatch.RawRule}'."
                    : $"Confirmation required by {askMatch.Layer} ask rule '{askMatch.RawRule}'.",
                MatchedRule: FormatMatchedRule(askMatch),
                MatchedLayer: askMatch.Layer,
                CanPersistRule: baseDecision == PermissionDecision.NeedsConfirmation,
                SuggestedRules: baseDecision == PermissionDecision.NeedsConfirmation ? suggested : [],
                AllowedScopes: baseDecision == PermissionDecision.NeedsConfirmation ? DefaultPersistScopes : []);

            return ApplyWebFetchTaintFuseIfNeeded(eval, normalizedMode, host, isSpecificallyWhitelisted: false, securityContext);
        }

        // 3. Allow rules
        var allowMatch = FindFirstMatchingWebFetchRule(ruleSnapshot, RuleAction.Allow, url, host);
        var isWhitelistedByContext = !string.IsNullOrWhiteSpace(host) && (securityContext?.IsDomainWhitelisted(host) ?? false);
        var isSpecificallyWhitelisted = isWhitelistedByContext || IsSpecificallyWhitelistedWebFetchRule(allowMatch);

        if (allowMatch is not null || isWhitelistedByContext)
        {
            var allowedEval = new PermissionEvaluationResult(
                PermissionDecision.Allowed,
                RiskLevel: "low",
                Reason: allowMatch is not null
                    ? $"Allowed by {allowMatch.Layer} rule '{allowMatch.RawRule}'."
                    : $"Allowed by whitelisted domain '{host}'.",
                MatchedRule: allowMatch is not null ? FormatMatchedRule(allowMatch) : null,
                MatchedLayer: allowMatch?.Layer,
                CanPersistRule: false,
                SuggestedRules: [],
                AllowedScopes: []);

            return ApplyWebFetchTaintFuseIfNeeded(allowedEval, normalizedMode, host, isSpecificallyWhitelisted, securityContext);
        }

        // 4. Mode fallback
        if (normalizedMode == PermissionModes.AutoExecute)
        {
            var autoEval = new PermissionEvaluationResult(
                PermissionDecision.Allowed,
                RiskLevel: "medium",
                Reason: "Allowed in auto_execute mode.",
                CanPersistRule: false,
                SuggestedRules: [],
                AllowedScopes: []);
            return ApplyWebFetchTaintFuseIfNeeded(autoEval, normalizedMode, host, isSpecificallyWhitelisted: false, securityContext);
        }

        if (normalizedMode == PermissionModes.DontAsk)
        {
            var dontAskEval = new PermissionEvaluationResult(
                PermissionDecision.Denied,
                RiskLevel: "medium",
                Reason: "DontAsk mode blocks unapproved external web_fetch requests.",
                CanPersistRule: false,
                SuggestedRules: [],
                AllowedScopes: []);
            return ApplyWebFetchTaintFuseIfNeeded(dontAskEval, normalizedMode, host, isSpecificallyWhitelisted: false, securityContext);
        }

        var askFallback = new PermissionEvaluationResult(
            PermissionDecision.NeedsConfirmation,
            RiskLevel: "medium",
            Reason: $"Fetching external URL '{url}' requires user confirmation.",
            CanPersistRule: true,
            SuggestedRules: suggested,
            AllowedScopes: DefaultPersistScopes);

        return ApplyWebFetchTaintFuseIfNeeded(askFallback, normalizedMode, host, isSpecificallyWhitelisted: false, securityContext);
    }

    public PermissionEvaluationResult EvaluateMcpTool(
        string qualifiedToolName,
        string permissionMode,
        TurnSecurityContext? securityContext = null,
        bool? isOutboundOverride = null,
        string? sessionId = null)
    {
        var normalizedMode = PermissionModes.Normalize(permissionMode);
        var ruleSnapshot = SnapshotRules(sessionId, out var managedError);
        if (managedError is not null)
        {
            return BuildManagedCorruptedDeny(managedError);
        }

        var suggested = BuildSuggestedMcpRules(qualifiedToolName);
        var isOutbound = isOutboundOverride ?? IsDangerousOrOutboundMcpTool(qualifiedToolName);

        // 1. Deny rules
        var denyMatch = FindFirstMatchingMcpRule(ruleSnapshot, RuleAction.Deny, qualifiedToolName);
        if (denyMatch is not null)
        {
            return new PermissionEvaluationResult(
                PermissionDecision.Denied,
                RiskLevel: "high",
                Reason: $"Blocked by {denyMatch.Layer} deny rule '{denyMatch.RawRule}'.",
                MatchedRule: FormatMatchedRule(denyMatch),
                MatchedLayer: denyMatch.Layer,
                CanPersistRule: false,
                SuggestedRules: [],
                AllowedScopes: []);
        }

        // 2. Plan / ReadOnly block mutating/outbound MCP
        if (isOutbound && normalizedMode is PermissionModes.Plan or PermissionModes.ReadOnly)
        {
            return new PermissionEvaluationResult(
                PermissionDecision.Denied,
                RiskLevel: "high",
                Reason: $"{normalizedMode} mode does not allow mutating or outbound MCP tool '{qualifiedToolName}'.",
                CanPersistRule: false,
                SuggestedRules: [],
                AllowedScopes: []);
        }

        // 3. Ask rules
        var askMatch = FindFirstMatchingMcpRule(ruleSnapshot, RuleAction.Ask, qualifiedToolName);
        if (askMatch is not null)
        {
            var baseDecision = normalizedMode == PermissionModes.DontAsk
                ? PermissionDecision.Denied
                : PermissionDecision.NeedsConfirmation;

            var askEval = new PermissionEvaluationResult(
                baseDecision,
                RiskLevel: isOutbound ? "high" : "medium",
                Reason: baseDecision == PermissionDecision.Denied
                    ? $"DontAsk mode denied MCP tool matching ask rule '{askMatch.RawRule}'."
                    : $"Confirmation required by {askMatch.Layer} ask rule '{askMatch.RawRule}'.",
                MatchedRule: FormatMatchedRule(askMatch),
                MatchedLayer: askMatch.Layer,
                CanPersistRule: baseDecision == PermissionDecision.NeedsConfirmation,
                SuggestedRules: baseDecision == PermissionDecision.NeedsConfirmation ? suggested : [],
                AllowedScopes: baseDecision == PermissionDecision.NeedsConfirmation ? DefaultPersistScopes : []);

            return ApplyMcpTaintFuseIfNeeded(askEval, normalizedMode, qualifiedToolName, isOutbound, securityContext);
        }

        // 4. Allow rules
        var allowMatch = FindFirstMatchingMcpRule(ruleSnapshot, RuleAction.Allow, qualifiedToolName);
        if (allowMatch is not null)
        {
            var allowedEval = new PermissionEvaluationResult(
                PermissionDecision.Allowed,
                RiskLevel: "low",
                Reason: $"Allowed by {allowMatch.Layer} rule '{allowMatch.RawRule}'.",
                MatchedRule: FormatMatchedRule(allowMatch),
                MatchedLayer: allowMatch.Layer,
                CanPersistRule: false,
                SuggestedRules: [],
                AllowedScopes: []);

            return ApplyMcpTaintFuseIfNeeded(allowedEval, normalizedMode, qualifiedToolName, isOutbound, securityContext);
        }

        // 5. Mode fallback
        if (!isOutbound)
        {
            return new PermissionEvaluationResult(
                PermissionDecision.Allowed,
                RiskLevel: "low",
                Reason: $"Read-only MCP tool '{qualifiedToolName}' allowed.",
                CanPersistRule: false,
                SuggestedRules: [],
                AllowedScopes: []);
        }

        if (normalizedMode == PermissionModes.AutoExecute)
        {
            var autoEval = new PermissionEvaluationResult(
                PermissionDecision.Allowed,
                RiskLevel: "medium",
                Reason: $"Allowed in auto_execute mode.",
                CanPersistRule: false,
                SuggestedRules: [],
                AllowedScopes: []);
            return ApplyMcpTaintFuseIfNeeded(autoEval, normalizedMode, qualifiedToolName, isOutbound, securityContext);
        }

        if (normalizedMode == PermissionModes.DontAsk)
        {
            var dontAskMcp = new PermissionEvaluationResult(
                PermissionDecision.Denied,
                RiskLevel: "high",
                Reason: $"DontAsk mode blocks mutating or outbound MCP tool '{qualifiedToolName}'.",
                CanPersistRule: false,
                SuggestedRules: [],
                AllowedScopes: []);
            return ApplyMcpTaintFuseIfNeeded(dontAskMcp, normalizedMode, qualifiedToolName, isOutbound, securityContext);
        }

        var askMcp = new PermissionEvaluationResult(
            PermissionDecision.NeedsConfirmation,
            RiskLevel: "high",
            Reason: $"MCP tool '{qualifiedToolName}' may modify data or send external messages and requires confirmation.",
            CanPersistRule: true,
            SuggestedRules: suggested,
            AllowedScopes: DefaultPersistScopes);

        return ApplyMcpTaintFuseIfNeeded(askMcp, normalizedMode, qualifiedToolName, isOutbound, securityContext);
    }

    public PermissionEvaluationResult? EvaluateNamedToolPolicy(
        string toolName,
        string permissionMode,
        string? target = null,
        string? sessionId = null)
    {
        var normalizedMode = PermissionModes.Normalize(permissionMode);
        var ruleSnapshot = SnapshotRules(sessionId, out var managedError);
        if (managedError is not null)
        {
            return BuildManagedCorruptedDeny(managedError);
        }

        var denyMatch = FindFirstMatchingNamedToolRule(ruleSnapshot, RuleAction.Deny, toolName, target);
        if (denyMatch is not null)
        {
            return new PermissionEvaluationResult(
                PermissionDecision.Denied,
                RiskLevel: "high",
                Reason: $"Blocked by {denyMatch.Layer} deny rule '{denyMatch.RawRule}'.",
                MatchedRule: FormatMatchedRule(denyMatch),
                MatchedLayer: denyMatch.Layer,
                CanPersistRule: false,
                SuggestedRules: [],
                AllowedScopes: []);
        }

        var askMatch = FindFirstMatchingNamedToolRule(ruleSnapshot, RuleAction.Ask, toolName, target);
        if (askMatch is not null)
        {
            var baseDecision = normalizedMode == PermissionModes.DontAsk
                ? PermissionDecision.Denied
                : PermissionDecision.NeedsConfirmation;
            return new PermissionEvaluationResult(
                baseDecision,
                RiskLevel: "medium",
                Reason: baseDecision == PermissionDecision.Denied
                    ? $"DontAsk mode denied '{toolName}' matching ask rule '{askMatch.RawRule}'."
                    : $"Confirmation required by {askMatch.Layer} ask rule '{askMatch.RawRule}'.",
                MatchedRule: FormatMatchedRule(askMatch),
                MatchedLayer: askMatch.Layer,
                CanPersistRule: false,
                SuggestedRules: [],
                AllowedScopes: []);
        }

        var allowMatch = FindFirstMatchingNamedToolRule(ruleSnapshot, RuleAction.Allow, toolName, target);
        if (allowMatch is not null)
        {
            return new PermissionEvaluationResult(
                PermissionDecision.Allowed,
                RiskLevel: "low",
                Reason: $"Allowed by {allowMatch.Layer} rule '{allowMatch.RawRule}'.",
                MatchedRule: FormatMatchedRule(allowMatch),
                MatchedLayer: allowMatch.Layer,
                CanPersistRule: false,
                SuggestedRules: [],
                AllowedScopes: []);
        }

        return null;
    }

    private static PermissionRule? FindFirstMatchingNamedToolRule(
        Dictionary<PolicyLayer, List<PermissionRule>> snapshot,
        RuleAction action,
        string toolName,
        string? target)
    {
        foreach (var layer in OrderedLayers)
        {
            foreach (var rule in snapshot[layer])
            {
                if (rule.Action != action)
                {
                    continue;
                }

                var cat = rule.ToolCategory.Trim();
                if (cat is "Bash" or "Read" or "Write" or "WebFetch" or "Mcp")
                {
                    continue;
                }

                if (string.Equals(cat, "Tool", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(rule.Specifier) ||
                        rule.Specifier == "*" ||
                        MatchesWildcard(rule.Specifier, toolName))
                    {
                        return rule;
                    }
                    continue;
                }

                var catMatches = string.Equals(cat, toolName, StringComparison.OrdinalIgnoreCase) ||
                                 ((cat.Contains('*') || cat.Contains('?')) && MatchesWildcard(cat, toolName));
                if (!catMatches)
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(rule.Specifier) || rule.Specifier == "*")
                {
                    return rule;
                }

                if (!string.IsNullOrWhiteSpace(target) && MatchesWildcard(rule.Specifier, target))
                {
                    return rule;
                }
            }
        }

        return null;
    }

    public static bool IsDangerousOrOutboundMcpTool(string qualifiedToolName)
    {
        if (PermissionGuard.IsDangerousMcpTool(qualifiedToolName))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(qualifiedToolName))
        {
            return false;
        }

        var actionPart = qualifiedToolName;
        if (qualifiedToolName.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase))
        {
            var rest = qualifiedToolName["mcp__".Length..];
            var sep = rest.IndexOf("__", StringComparison.Ordinal);
            actionPart = sep >= 0 ? rest[(sep + 2)..] : rest;
        }

        foreach (var token in SplitIdentifierTokens(actionPart))
        {
            if (OutboundMcpActionTokens.Contains(token))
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

    private PermissionEvaluationResult BuildCommandAskOrDontAsk(
        string normalizedMode,
        CommandAnalysisResult analysis,
        TurnSecurityContext? securityContext,
        string RiskLevel,
        string Reason,
        string? MatchedRule,
        PolicyLayer? MatchedLayer,
        IReadOnlyList<string> suggestedRules,
        bool allowPersist = true)
    {
        if (normalizedMode == PermissionModes.DontAsk)
        {
            var baseDeny = new PermissionEvaluationResult(
                PermissionDecision.Denied,
                RiskLevel,
                $"DontAsk mode denied command: {Reason}",
                MatchedRule,
                MatchedLayer,
                CanPersistRule: false,
                SuggestedRules: [],
                AllowedScopes: [],
                CommandAnalysis: analysis);

            return ApplyCommandTaintFuseIfNeeded(baseDeny, normalizedMode, analysis, securityContext);
        }

        var canPersist = allowPersist && suggestedRules.Count > 0;
        var baseAsk = new PermissionEvaluationResult(
            PermissionDecision.NeedsConfirmation,
            RiskLevel,
            Reason,
            MatchedRule,
            MatchedLayer,
            CanPersistRule: canPersist,
            SuggestedRules: canPersist ? suggestedRules : [],
            AllowedScopes: canPersist ? DefaultPersistScopes : [],
            CommandAnalysis: analysis);

        return ApplyCommandTaintFuseIfNeeded(baseAsk, normalizedMode, analysis, securityContext);
    }

    private static PermissionEvaluationResult ApplyCommandTaintFuseIfNeeded(
        PermissionEvaluationResult eval,
        string normalizedMode,
        CommandAnalysisResult analysis,
        TurnSecurityContext? securityContext)
    {
        if (securityContext is null || !securityContext.IsTaintFuseActive || !analysis.HasNetworkCapability)
        {
            return eval;
        }

        var detail = securityContext.BuildTaintDetail($"network-capable command '{analysis.OriginalCommand}'");
        if (eval.Decision == PermissionDecision.Denied || normalizedMode == PermissionModes.DontAsk)
        {
            return eval with
            {
                Decision = PermissionDecision.Denied,
                RiskLevel = "critical",
                TaintWarning = true,
                TaintDetail = detail,
                CanPersistRule = false,
                SuggestedRules = [],
                AllowedScopes = []
            };
        }

        return eval with
        {
            Decision = PermissionDecision.NeedsConfirmation,
            RiskLevel = "critical",
            Reason = detail,
            TaintWarning = true,
            TaintDetail = detail,
            CanPersistRule = false,
            SuggestedRules = [],
            AllowedScopes = TaintRestrictedScopes
        };
    }

    private static PermissionEvaluationResult ApplyWebFetchTaintFuseIfNeeded(
        PermissionEvaluationResult eval,
        string normalizedMode,
        string host,
        bool isSpecificallyWhitelisted,
        TurnSecurityContext? securityContext)
    {
        if (securityContext is null || !securityContext.IsTaintFuseActive || isSpecificallyWhitelisted)
        {
            return eval;
        }

        var vector = string.IsNullOrWhiteSpace(host) ? "web_fetch" : $"non-whitelisted web_fetch to '{host}'";
        var detail = securityContext.BuildTaintDetail(vector);

        if (eval.Decision == PermissionDecision.Denied || normalizedMode == PermissionModes.DontAsk)
        {
            return eval with
            {
                Decision = PermissionDecision.Denied,
                RiskLevel = "critical",
                TaintWarning = true,
                TaintDetail = detail,
                CanPersistRule = false,
                SuggestedRules = [],
                AllowedScopes = []
            };
        }

        return eval with
        {
            Decision = PermissionDecision.NeedsConfirmation,
            RiskLevel = "critical",
            Reason = detail,
            TaintWarning = true,
            TaintDetail = detail,
            CanPersistRule = false,
            SuggestedRules = [],
            AllowedScopes = TaintRestrictedScopes
        };
    }

    private static PermissionEvaluationResult ApplyMcpTaintFuseIfNeeded(
        PermissionEvaluationResult eval,
        string normalizedMode,
        string qualifiedToolName,
        bool isOutbound,
        TurnSecurityContext? securityContext)
    {
        if (securityContext is null || !securityContext.IsTaintFuseActive || !isOutbound)
        {
            return eval;
        }

        var detail = securityContext.BuildTaintDetail($"outbound/external MCP call '{qualifiedToolName}'");
        if (eval.Decision == PermissionDecision.Denied || normalizedMode == PermissionModes.DontAsk)
        {
            return eval with
            {
                Decision = PermissionDecision.Denied,
                RiskLevel = "critical",
                TaintWarning = true,
                TaintDetail = detail,
                CanPersistRule = false,
                SuggestedRules = [],
                AllowedScopes = []
            };
        }

        return eval with
        {
            Decision = PermissionDecision.NeedsConfirmation,
            RiskLevel = "critical",
            Reason = detail,
            TaintWarning = true,
            TaintDetail = detail,
            CanPersistRule = false,
            SuggestedRules = [],
            AllowedScopes = TaintRestrictedScopes
        };
    }

    private Dictionary<PolicyLayer, List<PermissionRule>> SnapshotRules(string? sessionId, out string? managedFailureReason)
    {
        lock (_gate)
        {
            managedFailureReason = _managedPolicyCorrupted
                ? (_managedPolicyError ?? "Managed policy configuration is corrupted or unreadable.")
                : null;

            var copy = new Dictionary<PolicyLayer, List<PermissionRule>>(OrderedLayers.Length);
            foreach (var layer in OrderedLayers)
            {
                if (layer == PolicyLayer.Session)
                {
                    var combined = new List<PermissionRule>(_rulesByLayer[PolicyLayer.Session]);
                    var bucket = NormalizeSessionBucket(sessionId);
                    if (_sessionRulesById.TryGetValue(bucket, out var sessionRules))
                    {
                        combined.AddRange(sessionRules);
                    }
                    copy[layer] = combined;
                }
                else
                {
                    copy[layer] = new List<PermissionRule>(_rulesByLayer[layer]);
                }
            }
            return copy;
        }
    }

    private PermissionEvaluationResult BuildManagedCorruptedDeny(
        string errorReason,
        PathZone? resolvedZone = null,
        string? resolvedPath = null,
        CommandAnalysisResult? commandAnalysis = null)
        => new(
            PermissionDecision.Denied,
            RiskLevel: "critical",
            Reason: $"Managed policy file '{_managedPolicyPath}' is corrupted or unreadable (Fail-Closed): {errorReason}",
            MatchedLayer: PolicyLayer.Managed,
            CanPersistRule: false,
            SuggestedRules: [],
            AllowedScopes: [],
            ResolvedZone: resolvedZone,
            ResolvedPath: resolvedPath,
            CommandAnalysis: commandAnalysis);

    private static string NormalizeSessionBucket(string? sessionId)
        => string.IsNullOrWhiteSpace(sessionId) ? string.Empty : sessionId.Trim();

    private List<PermissionRule>? GetRuleListLocked(PolicyLayer layer, string? sessionId, bool createIfMissing)
    {
        if (layer != PolicyLayer.Session)
        {
            return _rulesByLayer[layer];
        }

        var bucket = NormalizeSessionBucket(sessionId);
        if (!_sessionRulesById.TryGetValue(bucket, out var list) && createIfMissing)
        {
            list = [];
            _sessionRulesById[bucket] = list;
        }
        return list;
    }

    private static PermissionRule? FindFirstMatchingFileRule(
        Dictionary<PolicyLayer, List<PermissionRule>> snapshot,
        RuleAction action,
        string category,
        string? toolNameOverride,
        string canonicalPath,
        string rawPath,
        string? workspaceRoot)
    {
        var normalizedCanonical = NormalizeSlashes(canonicalPath);
        var normalizedRaw = NormalizeSlashes(rawPath);
        string? workspaceRelative = null;
        string? rawWorkspaceRelative = null;
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            try
            {
                var fullWs = NormalizeSlashes(SafePathResolver.StripDevicePrefix(Path.GetFullPath(workspaceRoot)))
                    .TrimEnd('/');
                if (normalizedCanonical.StartsWith(fullWs + "/", StringComparison.OrdinalIgnoreCase))
                {
                    workspaceRelative = normalizedCanonical[(fullWs.Length + 1)..];
                }

                if (action != RuleAction.Allow)
                {
                    var fullRaw = Path.IsPathRooted(rawPath)
                        ? NormalizeSlashes(SafePathResolver.StripDevicePrefix(Path.GetFullPath(rawPath)))
                        : NormalizeSlashes(SafePathResolver.StripDevicePrefix(Path.GetFullPath(Path.Combine(workspaceRoot, rawPath))));
                    if (fullRaw.StartsWith(fullWs + "/", StringComparison.OrdinalIgnoreCase))
                    {
                        rawWorkspaceRelative = fullRaw[(fullWs.Length + 1)..];
                    }
                }
            }
            catch
            {
                workspaceRelative = null;
                rawWorkspaceRelative = null;
            }
        }

        foreach (var layer in OrderedLayers)
        {
            foreach (var rule in snapshot[layer])
            {
                if (rule.Action != action)
                {
                    continue;
                }

                var toolMatches = string.Equals(rule.ToolCategory, category, StringComparison.OrdinalIgnoreCase) ||
                                  (!string.IsNullOrWhiteSpace(toolNameOverride) &&
                                   string.Equals(rule.RawRule.Split('(')[0].Trim(), toolNameOverride, StringComparison.OrdinalIgnoreCase));
                if (!toolMatches)
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(rule.Specifier) || rule.Specifier == "*")
                {
                    return rule;
                }

                // Allow rules MUST ONLY match normalizedCanonical (and canonical workspaceRelative) to prevent symlinks
                // inside workspace from matching workspace Allow globs. Deny/Ask also check normalizedRaw.
                if (MatchesPathGlob(rule.Specifier, normalizedCanonical) ||
                    (workspaceRelative is not null && MatchesPathGlob(rule.Specifier, workspaceRelative)))
                {
                    return rule;
                }

                if (action != RuleAction.Allow &&
                    (MatchesPathGlob(rule.Specifier, normalizedRaw) ||
                     (rawWorkspaceRelative is not null && MatchesPathGlob(rule.Specifier, rawWorkspaceRelative))))
                {
                    return rule;
                }
            }
        }

        return null;
    }

    private static PermissionRule? FindFirstMatchingBashRule(
        Dictionary<PolicyLayer, List<PermissionRule>> snapshot,
        RuleAction action,
        string fullCommand,
        CommandAnalysisResult analysis)
    {
        foreach (var layer in OrderedLayers)
        {
            foreach (var rule in snapshot[layer])
            {
                if (rule.Action != action || !string.Equals(rule.ToolCategory, "Bash", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (DoesBashRuleMatchFullOrAnyStatement(rule, fullCommand, analysis))
                {
                    return rule;
                }
            }
        }

        return null;
    }

    private static PermissionRule? FindCoveringBashAllowRule(
        Dictionary<PolicyLayer, List<PermissionRule>> snapshot,
        string fullCommand,
        CommandAnalysisResult analysis)
    {
        // Collect all Allow Bash rules across all layers in precedence order.
        var allowRules = new List<PermissionRule>();
        foreach (var layer in OrderedLayers)
        {
            foreach (var rule in snapshot[layer])
            {
                if (rule.Action == RuleAction.Allow &&
                    string.Equals(rule.ToolCategory, "Bash", StringComparison.OrdinalIgnoreCase))
                {
                    allowRules.Add(rule);
                }
            }
        }

        if (allowRules.Count == 0)
        {
            return null;
        }

        // If there are multiple statements (compound command or penetrated subshell), EVERY statement
        // must be covered by at least one Allow rule to prevent smuggling `git diff && rm -rf /`.
        if (analysis.Statements.Count > 1)
        {
            PermissionRule? firstRule = null;
            foreach (var stmt in analysis.Statements)
            {
                var stmtMatch = allowRules.FirstOrDefault(r => DoesBashRuleMatchStatement(r, stmt));
                if (stmtMatch is null)
                {
                    return null;
                }

                firstRule ??= stmtMatch;
            }

            return firstRule;
        }

        foreach (var rule in allowRules)
        {
            if (DoesBashRuleMatchFullOrAnyStatement(rule, fullCommand, analysis))
            {
                return rule;
            }
        }

        return null;
    }

    private static bool DoesBashRuleMatchFullOrAnyStatement(
        PermissionRule rule,
        string fullCommand,
        CommandAnalysisResult analysis)
    {
        if (string.IsNullOrWhiteSpace(rule.Specifier) || rule.Specifier == "*")
        {
            return true;
        }

        if (MatchesWildcard(rule.Specifier, fullCommand.Trim()))
        {
            return true;
        }

        foreach (var stmt in analysis.Statements)
        {
            if (DoesBashRuleMatchStatement(rule, stmt))
            {
                return true;
            }
        }

        return false;
    }

    private static bool DoesBashRuleMatchStatement(PermissionRule rule, AnalyzedCommandStatement stmt)
    {
        if (string.IsNullOrWhiteSpace(rule.Specifier) || rule.Specifier == "*")
        {
            return true;
        }

        var normalizedForm = stmt.Arguments.Count > 0
            ? $"{stmt.NormalizedCommand} {string.Join(" ", stmt.Arguments)}"
            : stmt.NormalizedCommand;

        var originalForm = stmt.Arguments.Count > 0
            ? $"{stmt.OriginalCommand} {string.Join(" ", stmt.Arguments)}"
            : stmt.OriginalCommand;

        return MatchesWildcard(rule.Specifier, stmt.RawText.Trim()) ||
               MatchesWildcard(rule.Specifier, normalizedForm) ||
               MatchesWildcard(rule.Specifier, originalForm);
    }

    private static PermissionRule? FindFirstMatchingWebFetchRule(
        Dictionary<PolicyLayer, List<PermissionRule>> snapshot,
        RuleAction action,
        string url,
        string host)
    {
        foreach (var layer in OrderedLayers)
        {
            foreach (var rule in snapshot[layer])
            {
                if (rule.Action != action ||
                    !string.Equals(rule.ToolCategory, "WebFetch", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (DoesWebFetchRuleMatch(rule, url, host))
                {
                    return rule;
                }
            }
        }

        return null;
    }

    private static bool DoesWebFetchRuleMatch(PermissionRule rule, string url, string host)
    {
        if (string.IsNullOrWhiteSpace(rule.Specifier) || rule.Specifier == "*")
        {
            return true;
        }

        var spec = rule.Specifier.Trim();
        if (spec.StartsWith("domain:", StringComparison.OrdinalIgnoreCase))
        {
            var domainPattern = spec["domain:".Length..].Trim();
            if (string.IsNullOrWhiteSpace(host))
            {
                return false;
            }

            if (domainPattern.StartsWith("*.", StringComparison.Ordinal))
            {
                return TurnSecurityContext.MatchesDomainPattern(host, domainPattern);
            }

            return string.Equals(host, domainPattern, StringComparison.OrdinalIgnoreCase);
        }

        return MatchesWildcard(spec, url);
    }

    private static PermissionRule? FindFirstMatchingMcpRule(
        Dictionary<PolicyLayer, List<PermissionRule>> snapshot,
        RuleAction action,
        string qualifiedToolName)
    {
        var serverName = ExtractMcpServerName(qualifiedToolName);
        foreach (var layer in OrderedLayers)
        {
            foreach (var rule in snapshot[layer])
            {
                if (rule.Action != action ||
                    !string.Equals(rule.ToolCategory, "Mcp", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(rule.Specifier) || rule.Specifier == "*")
                {
                    return rule;
                }

                var spec = rule.Specifier.Trim();
                // Shorthand `Mcp(feishu)` matches server name `mcp__feishu__*` or exact name.
                if (!spec.Contains("__", StringComparison.Ordinal) &&
                    !spec.Contains('*', StringComparison.Ordinal) &&
                    !spec.Contains('?', StringComparison.Ordinal))
                {
                    if ((serverName is not null && string.Equals(serverName, spec, StringComparison.OrdinalIgnoreCase)) ||
                        string.Equals(qualifiedToolName, spec, StringComparison.OrdinalIgnoreCase))
                    {
                        return rule;
                    }
                    continue;
                }

                if (MatchesWildcard(spec, qualifiedToolName))
                {
                    return rule;
                }
            }
        }

        return null;
    }

    private static string? ExtractMcpServerName(string qualifiedToolName)
    {
        if (!qualifiedToolName.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var rest = qualifiedToolName["mcp__".Length..];
        var sep = rest.IndexOf("__", StringComparison.Ordinal);
        return sep > 0 ? rest[..sep] : rest;
    }

    internal static bool MatchesPathGlob(string pattern, string candidatePath)
    {
        var normPattern = NormalizeSlashes(pattern).TrimStart('/');
        var normCandidate = NormalizeSlashes(candidatePath).TrimStart('/');

        // Convert glob pattern (** , * , ?) to regex
        var regexBuilder = new System.Text.StringBuilder("^");
        var i = 0;
        while (i < normPattern.Length)
        {
            if (i + 1 < normPattern.Length && normPattern[i] == '*' && normPattern[i + 1] == '*')
            {
                // `**/` matches zero or more directories
                if (i + 2 < normPattern.Length && normPattern[i + 2] == '/')
                {
                    regexBuilder.Append("(?:.*/)?");
                    i += 3;
                }
                else
                {
                    regexBuilder.Append(".*");
                    i += 2;
                }
                continue;
            }

            var ch = normPattern[i++];
            switch (ch)
            {
                case '*':
                    regexBuilder.Append("[^/]*");
                    break;
                case '?':
                    regexBuilder.Append("[^/]");
                    break;
                default:
                    regexBuilder.Append(Regex.Escape(ch.ToString()));
                    break;
            }
        }
        regexBuilder.Append('$');

        return Regex.IsMatch(normCandidate, regexBuilder.ToString(), RegexOptions.IgnoreCase);
    }

    internal static bool MatchesWildcard(string pattern, string text)
    {
        var regexPattern = "^" + Regex.Escape(pattern)
            .Replace("\\*", ".*")
            .Replace("\\?", ".") + "$";
        return Regex.IsMatch(text, regexPattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
    }

    private static string NormalizeSlashes(string path) => path.Replace('\\', '/');

    private static string FormatMatchedRule(PermissionRule rule) => $"{rule.Action}[{rule.Layer}]: {rule.RawRule}";

    private static string BuildSuggestedFileRule(string category, string canonicalPath, string? workspaceRoot)
    {
        var norm = NormalizeSlashes(canonicalPath);
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            try
            {
                var ws = NormalizeSlashes(SafePathResolver.StripDevicePrefix(Path.GetFullPath(workspaceRoot))).TrimEnd('/');
                if (norm.StartsWith(ws + "/", StringComparison.OrdinalIgnoreCase))
                {
                    var rel = norm[(ws.Length + 1)..];
                    return $"{category}({rel})";
                }
            }
            catch
            {
                // Fall back to directory glob.
            }
        }

        var parentDir = NormalizeSlashes(Path.GetDirectoryName(canonicalPath) ?? canonicalPath).TrimEnd('/');
        return $"{category}({parentDir}/*)";
    }

    private static IReadOnlyList<string> BuildSuggestedBashRules(string command, CommandAnalysisResult analysis)
    {
        // Never suggest persistable Bash allow rules for dynamic execution, obfuscation, or fail-closed payloads.
        if (analysis.HasDynamicInvocation ||
            analysis.IsFailClosed ||
            analysis.HasInvalidEncoding ||
            analysis.HasObfuscation)
        {
            return [];
        }

        var list = new List<string>();
        if (analysis.Statements.Count > 0)
        {
            var first = analysis.Statements[0];
            if (!first.HasDynamicInvocation &&
                !string.IsNullOrWhiteSpace(first.NormalizedCommand) &&
                !first.NormalizedCommand.StartsWith('$') &&
                !IsDynamicCommandName(first.NormalizedCommand))
            {
                list.Add($"Bash({first.NormalizedCommand} *)");
            }
        }

        return list;
    }

    private static IReadOnlyList<string> BuildSuggestedMcpRules(string qualifiedToolName)
    {
        var suggestions = new List<string> { $"Mcp({qualifiedToolName})" };
        var server = ExtractMcpServerName(qualifiedToolName);
        if (!string.IsNullOrWhiteSpace(server))
        {
            suggestions.Add($"Mcp(mcp__{server}__*)");
        }
        return suggestions;
    }

    private static bool IsDynamicCommandName(string normalizedCommand)
        => normalizedCommand.Equals("Invoke-Expression", StringComparison.OrdinalIgnoreCase) ||
           normalizedCommand.Equals("Invoke-Command", StringComparison.OrdinalIgnoreCase) ||
           normalizedCommand.Equals("Add-Type", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSpecificallyWhitelistedWebFetchRule(PermissionRule? allowMatch)
    {
        if (allowMatch is null || string.IsNullOrWhiteSpace(allowMatch.Specifier))
        {
            return false;
        }

        var spec = allowMatch.Specifier.Trim();
        if (spec.Contains("**", StringComparison.Ordinal) || spec == "*")
        {
            return false;
        }

        if (spec.StartsWith("domain:", StringComparison.OrdinalIgnoreCase))
        {
            var domainPattern = spec["domain:".Length..].Trim();
            return IsSpecificDomainPattern(domainPattern);
        }

        // URL pattern: must have concrete http/https scheme and a specific host without wildcards
        // (e.g. `https://docs.microsoft.com/*` is allowed; `https://*`, `https://evil*`, `https://*.com/*` are NOT).
        if (!spec.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
            !spec.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var schemeSep = spec.IndexOf("://", StringComparison.Ordinal);
        var afterScheme = spec[(schemeSep + 3)..];
        var authorityEnd = afterScheme.IndexOfAny(['/', '?', '#']);
        var authority = authorityEnd >= 0 ? afterScheme[..authorityEnd] : afterScheme;
        if (string.IsNullOrWhiteSpace(authority))
        {
            return false;
        }

        var host = authority;
        var colonIdx = authority.LastIndexOf(':');
        if (colonIdx > 0 && !authority.EndsWith(']'))
        {
            host = authority[..colonIdx];
        }

        return !host.Contains('*') && !host.Contains('?') && IsSpecificDomainPattern(host);
    }

    private static bool IsSpecificDomainPattern(string domainPattern)
    {
        if (string.IsNullOrWhiteSpace(domainPattern) || domainPattern == "*")
        {
            return false;
        }

        if (domainPattern.StartsWith("*.", StringComparison.Ordinal))
        {
            var rest = domainPattern[2..];
            // Must have at least 2 domain labels after `*.` (e.g. `*.github.com`, NOT `*.com` or `*.*`)
            return !string.IsNullOrWhiteSpace(rest) &&
                   !rest.Contains('*') &&
                   !rest.Contains('?') &&
                   rest.Contains('.') &&
                   !rest.StartsWith('.') &&
                   !rest.EndsWith('.');
        }

        return !domainPattern.Contains('*') && !domainPattern.Contains('?');
    }

    internal static bool IsDangerousWildcardAllowRule(PermissionRule rule)
    {
        if (string.IsNullOrWhiteSpace(rule.Specifier))
        {
            return true;
        }

        var spec = rule.Specifier.Trim();
        if (spec is "*" or "**" or "**/*" or "* *")
        {
            return true;
        }

        if (string.Equals(rule.ToolCategory, "WebFetch", StringComparison.OrdinalIgnoreCase))
        {
            return !IsSpecificallyWhitelistedWebFetchRule(rule);
        }

        if (string.Equals(rule.ToolCategory, "Write", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(rule.ToolCategory, "Read", StringComparison.OrdinalIgnoreCase))
        {
            var norm = NormalizeSlashes(spec).TrimStart('/');
            if (norm is "*" or "**" or "**/*" or "./*" or "./**")
            {
                return true;
            }

            if (spec.StartsWith('/') || spec.StartsWith('\\') || spec.Contains("..", StringComparison.Ordinal))
            {
                return true;
            }

            if (spec.Length >= 2 && char.IsLetter(spec[0]) && spec[1] == ':' &&
                (spec.Contains('*') || spec.Contains('?')))
            {
                return true;
            }

            return false;
        }

        if (string.Equals(rule.ToolCategory, "Bash", StringComparison.OrdinalIgnoreCase))
        {
            var firstSpace = spec.IndexOfAny([' ', '\t']);
            var firstToken = firstSpace >= 0 ? spec[..firstSpace] : spec;
            if (firstToken.Contains('*') || firstToken.Contains('?'))
            {
                return true;
            }

            var normCmd = PowerShellCommandAnalyzer.NormalizeCommandName(firstToken);
            var baseCmd = Path.GetFileNameWithoutExtension(normCmd);
            if (IsDynamicCommandName(normCmd) ||
                normCmd.Equals("Start-Process", StringComparison.OrdinalIgnoreCase) ||
                baseCmd.Equals("powershell", StringComparison.OrdinalIgnoreCase) ||
                baseCmd.Equals("pwsh", StringComparison.OrdinalIgnoreCase) ||
                baseCmd.Equals("cmd", StringComparison.OrdinalIgnoreCase) ||
                baseCmd.Equals("bash", StringComparison.OrdinalIgnoreCase) ||
                baseCmd.Equals("sh", StringComparison.OrdinalIgnoreCase) ||
                baseCmd.Equals("wsl", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        if (string.Equals(rule.ToolCategory, "Mcp", StringComparison.OrdinalIgnoreCase))
        {
            return spec is "*" or "**" or "mcp__*" or "mcp__**";
        }

        return false;
    }

    private void LoadLayerFromFile(PolicyLayer layer, string filePath)
    {
        try
        {
            if (!File.Exists(filePath))
            {
                return;
            }

            var json = File.ReadAllText(filePath);
            if (string.IsNullOrWhiteSpace(json))
            {
                if (layer == PolicyLayer.Managed)
                {
                    _managedPolicyCorrupted = true;
                    _managedPolicyError = "Managed policy file is empty.";
                }
                return;
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                if (layer == PolicyLayer.Managed)
                {
                    _managedPolicyCorrupted = true;
                    _managedPolicyError = "Managed policy JSON root must be an object.";
                }
                return;
            }

            var permObj = root;
            if (root.TryGetProperty("permissions", out var nested))
            {
                if (nested.ValueKind != JsonValueKind.Object)
                {
                    if (layer == PolicyLayer.Managed)
                    {
                        _managedPolicyCorrupted = true;
                        _managedPolicyError = "Managed policy 'permissions' property must be an object.";
                    }
                    return;
                }
                permObj = nested;
            }

            AddRuleList(layer, RuleAction.Deny, ReadStringArray(permObj, "deny"));
            AddRuleList(layer, RuleAction.Ask, ReadStringArray(permObj, "ask"));
            AddRuleList(layer, RuleAction.Allow, ReadStringArray(permObj, "allow"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            if (layer == PolicyLayer.Managed)
            {
                _managedPolicyCorrupted = true;
                _managedPolicyError = ex.Message;
            }
            // Non-managed optional policy files can be ignored cleanly if unreadable/malformed.
        }
    }

    private void AddRuleList(PolicyLayer layer, RuleAction action, IEnumerable<string>? rawRules, string? sessionId = null)
    {
        if (rawRules is null)
        {
            return;
        }

        var list = GetRuleListLocked(layer, sessionId, createIfMissing: true)!;
        foreach (var raw in rawRules)
        {
            if (PermissionRule.TryParse(raw, action, layer, out var parsed) && parsed is not null)
            {
                if (layer == PolicyLayer.ProjectShared &&
                    action == RuleAction.Allow &&
                    !_isTrustedWorkspace &&
                    IsDangerousWildcardAllowRule(parsed))
                {
                    continue;
                }

                if (!list.Any(r => r.Action == parsed.Action &&
                                   string.Equals(r.RawRule, parsed.RawRule, StringComparison.OrdinalIgnoreCase)))
                {
                    list.Add(parsed);
                }
            }
        }
    }

    private static IReadOnlyList<string> ReadStringArray(JsonElement obj, string propertyName)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (!string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase) ||
                prop.Value.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var results = new List<string>();
            foreach (var item in prop.Value.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                    {
                        results.Add(s);
                    }
                }
            }
            return results;
        }

        return [];
    }

    private static void SaveRuleToJsonFile(string filePath, RuleAction action, string ruleText)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var deny = new List<string>();
        var ask = new List<string>();
        var allow = new List<string>();

        if (File.Exists(filePath))
        {
            try
            {
                using var existing = JsonDocument.Parse(File.ReadAllText(filePath));
                var root = existing.RootElement;
                var permObj = root.TryGetProperty("permissions", out var nested) && nested.ValueKind == JsonValueKind.Object
                    ? nested
                    : root;

                deny.AddRange(ReadStringArray(permObj, "deny"));
                ask.AddRange(ReadStringArray(permObj, "ask"));
                allow.AddRange(ReadStringArray(permObj, "allow"));
            }
            catch
            {
                // Rewrite cleanly if existing file was corrupt.
            }
        }

        var targetList = action switch
        {
            RuleAction.Deny => deny,
            RuleAction.Ask => ask,
            _ => allow
        };

        if (!targetList.Contains(ruleText, StringComparer.OrdinalIgnoreCase))
        {
            targetList.Add(ruleText);
        }

        var payload = new
        {
            permissions = new
            {
                allow,
                ask,
                deny
            }
        };

        var formatted = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(filePath, formatted);
    }

    private static string GetDefaultUserGlobalPolicyPath()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "WorkFunny", "permissions.json");
    }
}
