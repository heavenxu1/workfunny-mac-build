using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Context;
using WorkFunny.Engine.Hooks;
using WorkFunny.Engine.Tools;
using WorkFunny.Platform.Abstractions;

namespace WorkFunny.Engine.Extensions;

public sealed record WorkspacePluginActivationResult(
    bool WorkspaceTrusted,
    string CanonicalWorkspaceRoot,
    IReadOnlyList<HookDefinition> ActiveHooks,
    IReadOnlyList<HookDefinition> BlockedHooks,
    IReadOnlyList<string> BlockedMcps,
    string? Reason = null);

/// <summary>
/// Dual-format CapabilityPack manager supporting both workfunny-plugin.json and .claude-plugin/plugin.json.
/// Projects installed &amp; enabled packs onto ExpertManager, SkillLoader, McpManager, QuickCommandRegistry,
/// and HookDefinitions with strict path-traversal/symlink-escape blocking and SHA-256 Command-hook trust gating.
/// </summary>
public sealed partial class PluginManager
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly ExpertManager _experts;
    private readonly SkillLoader _skills;
    private readonly McpManager _mcp;
    private readonly QuickCommandRegistry _quickCommands;
    private readonly IWorkspaceHooksTrustVerifier? _trustVerifier;
    private readonly IWorkspaceTrustChecker? _workspaceTrustChecker;
    private readonly string _pluginsRoot;
    private readonly string _registryPath;
    private readonly object _sync = new();

    private Dictionary<string, PersistedPluginEntry> _entries;

    public PluginManager(
        ExpertManager experts,
        SkillLoader skills,
        McpManager mcp,
        QuickCommandRegistry quickCommands,
        IWorkspaceHooksTrustVerifier? trustVerifier = null,
        string? pluginsRoot = null,
        IWorkspaceTrustChecker? workspaceTrustChecker = null)
    {
        _experts = experts ?? throw new ArgumentNullException(nameof(experts));
        _skills = skills ?? throw new ArgumentNullException(nameof(skills));
        _mcp = mcp ?? throw new ArgumentNullException(nameof(mcp));
        _quickCommands = quickCommands ?? throw new ArgumentNullException(nameof(quickCommands));
        _trustVerifier = trustVerifier;
        _workspaceTrustChecker = workspaceTrustChecker;
        _pluginsRoot = string.IsNullOrWhiteSpace(pluginsRoot)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WorkFunny", "plugins")
            : Path.GetFullPath(pluginsRoot);
        _registryPath = Path.Combine(_pluginsRoot, "registry.json");
        _entries = LoadRegistryFromDisk();
    }

    public string PluginsRoot => _pluginsRoot;
    public string RegistryPath => _registryPath;

    public IReadOnlyList<HookDefinition> UntrustedCommandHooks
    {
        get
        {
            var (_, untrusted) = EvaluateAllPluginHooksAsync().GetAwaiter().GetResult();
            return untrusted;
        }
    }

    public IReadOnlyList<HookDefinition> GetActivePluginHooks()
        => GetActivePluginHooksAsync().GetAwaiter().GetResult();

    public async Task<IReadOnlyList<HookDefinition>> GetActivePluginHooksAsync(CancellationToken ct = default)
    {
        var (active, _) = await EvaluateAllPluginHooksAsync(ct).ConfigureAwait(false);
        return active;
    }

    public WorkspaceTrustDecision CheckWorkspacePluginActivation(string? workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            return new WorkspaceTrustDecision(
                IsTrusted: false,
                CanonicalWorkspaceRoot: string.Empty,
                Reason: "Workspace root is required for workspace-scoped plugin activation.");
        }

        if (!PathKey.TryNormalize(workspaceRoot, out var canonical))
        {
            return new WorkspaceTrustDecision(
                IsTrusted: false,
                CanonicalWorkspaceRoot: string.Empty,
                Reason: $"Workspace root '{workspaceRoot}' could not be normalized.");
        }

        if (_workspaceTrustChecker is null)
        {
            return new WorkspaceTrustDecision(
                IsTrusted: false,
                CanonicalWorkspaceRoot: canonical,
                Reason: $"Workspace trust checker is not configured; workspace-scoped extensions in '{canonical}' cannot be activated.");
        }

        return _workspaceTrustChecker.CheckTrust(canonical);
    }

    public async Task<WorkspacePluginActivationResult> EvaluateWorkspacePluginsAsync(
        string? workspaceRoot,
        CancellationToken ct = default)
    {
        var trust = CheckWorkspacePluginActivation(workspaceRoot);
        var activeHooks = new List<HookDefinition>();
        var blockedHooks = new List<HookDefinition>();
        var blockedMcps = new List<string>();

        if (string.IsNullOrWhiteSpace(trust.CanonicalWorkspaceRoot))
        {
            return new WorkspacePluginActivationResult(
                WorkspaceTrusted: false,
                CanonicalWorkspaceRoot: string.Empty,
                ActiveHooks: activeHooks,
                BlockedHooks: blockedHooks,
                BlockedMcps: blockedMcps,
                Reason: trust.Reason);
        }

        List<PersistedPluginEntry> scopedEntries;
        lock (_sync)
        {
            scopedEntries = _entries.Values
                .Where(e => e.Enabled &&
                            !e.IsBuiltIn &&
                            !string.IsNullOrWhiteSpace(e.WorkspaceScopeRoot) &&
                            PathKey.Equals(e.WorkspaceScopeRoot, trust.CanonicalWorkspaceRoot))
                .OrderBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        foreach (var entry in scopedEntries)
        {
            if (string.IsNullOrWhiteSpace(entry.InstallDir))
            {
                continue;
            }

            var eval = await EvaluatePluginHooksAsync(
                entry.Id,
                entry.InstallDir,
                preloaded: null,
                persistedTrustedSha256: entry.TrustedHooksSha256,
                workspaceScopeRoot: entry.WorkspaceScopeRoot,
                ct: ct).ConfigureAwait(false);

            activeHooks.AddRange(eval.ActiveHooks);
            blockedHooks.AddRange(eval.UntrustedCommandHooks);

            if (!trust.IsTrusted)
            {
                blockedMcps.AddRange(entry.ProjectedMcpNames);
            }
        }

        var wsPluginsDir = Path.Combine(trust.CanonicalWorkspaceRoot, ".workfunny", "plugins");
        if (Directory.Exists(wsPluginsDir))
        {
            string? canonicalWsPluginsDir = null;
            try
            {
                canonicalWsPluginsDir = SkillAssetPathGuard.CanonicalizeExistingPath(wsPluginsDir);
            }
            catch
            {
                canonicalWsPluginsDir = null;
            }
            if (canonicalWsPluginsDir is not null &&
                PathKey.IsInsideDirectory(trust.CanonicalWorkspaceRoot, canonicalWsPluginsDir))
            {
                foreach (var dir in Directory.EnumerateDirectories(canonicalWsPluginsDir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var canonicalPluginRoot = SkillAssetPathGuard.CanonicalizeExistingPath(dir);
                        if (!PathKey.IsInsideDirectory(trust.CanonicalWorkspaceRoot, canonicalPluginRoot))
                        {
                            continue;
                        }

                        var bundle = LoadAndValidatePluginBundle(canonicalPluginRoot);
                        if (!trust.IsTrusted)
                        {
                            blockedHooks.AddRange(bundle.Hooks.ParsedHooks.Select(h => h with
                            {
                                IsUntrustedWorkspaceCommand = h.ExecutorKind == HookExecutorKind.Command,
                                IsUntrustedWorkspaceHook = true,
                                IsTrustedWorkspaceHook = false
                            }));
                            blockedMcps.AddRange(bundle.Mcps.Select(m => m.Name.Trim()));
                            continue;
                        }

                        var eval = await EvaluatePluginHooksAsync(
                            bundle.Id,
                            canonicalPluginRoot,
                            preloaded: bundle.Hooks,
                            persistedTrustedSha256: null,
                            workspaceScopeRoot: trust.CanonicalWorkspaceRoot,
                            ct: ct).ConfigureAwait(false);

                        activeHooks.AddRange(eval.ActiveHooks);
                        blockedHooks.AddRange(eval.UntrustedCommandHooks);
                    }
                    catch
                    {
                        // Single malformed workspace plugin must not crash activation evaluation.
                    }
                }
            }
        }

        return new WorkspacePluginActivationResult(
            WorkspaceTrusted: trust.IsTrusted,
            CanonicalWorkspaceRoot: trust.CanonicalWorkspaceRoot,
            ActiveHooks: activeHooks,
            BlockedHooks: blockedHooks,
            BlockedMcps: blockedMcps.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Reason: trust.IsTrusted ? null : trust.Reason);
    }

    public IReadOnlyList<CapabilityPackInfoDto> ListPlugins()
    {
        List<PersistedPluginEntry> snapshot;
        lock (_sync)
        {
            snapshot = _entries.Values.ToList();
        }

        var installedById = snapshot.ToDictionary(e => e.Id, StringComparer.OrdinalIgnoreCase);
        var results = new List<CapabilityPackInfoDto>();

        foreach (var builtIn in BuiltInCapabilityPacks.All)
        {
            if (installedById.TryGetValue(builtIn.Id, out var installedEntry))
            {
                results.Add(BuildPackInfo(installedEntry));
            }
            else
            {
                results.Add(new CapabilityPackInfoDto(
                    Id: builtIn.Id,
                    Name: builtIn.Name,
                    Version: builtIn.Version,
                    Description: builtIn.Description,
                    Category: builtIn.Category,
                    Author: builtIn.Author,
                    Installed: false,
                    Enabled: false,
                    IsBuiltIn: true,
                    InstallDir: null,
                    Experts: builtIn.Experts.Select(e => e.Id ?? e.Name).ToList(),
                    Skills: builtIn.Skills.Select(s => s.Name).ToList(),
                    Mcps: builtIn.Mcps.Select(m => m.Name).ToList(),
                    QuickCommandIds: builtIn.QuickCommands.Select(q => q.Id).ToList(),
                    HasCommandHooks: false,
                    HooksTrusted: true,
                    TrustWarning: null));
            }
        }

        foreach (var entry in snapshot
                     .Where(e => !e.IsBuiltIn && BuiltInCapabilityPacks.FindById(e.Id) is null)
                     .OrderBy(e => e.Id, StringComparer.OrdinalIgnoreCase))
        {
            results.Add(BuildPackInfo(entry));
        }

        return results;
    }

    public CapabilityPackInfoDto InstallBuiltInPack(string packId)
    {
        if (string.IsNullOrWhiteSpace(packId))
        {
            throw new ArgumentException("Built-in pack ID is required.", nameof(packId));
        }

        var builtIn = BuiltInCapabilityPacks.FindById(packId)
            ?? throw new KeyNotFoundException($"Built-in capability pack '{packId}' not found.");

        PersistedPluginEntry entry;
        lock (_sync)
        {
            // Clean up any previous projection for this id before re-projecting cleanly.
            if (_entries.TryGetValue(builtIn.Id, out var previous))
            {
                RemoveProjectedArtifacts(previous);
            }

            entry = ProjectBuiltInLocked(builtIn);
            _entries[entry.Id] = entry;
            SaveRegistryLocked();
        }

        return BuildPackInfo(entry);
    }

    public CapabilityPackInfoDto InstallFromDirectory(string sourceDir, string? workspaceScopeRoot = null)
    {
        if (string.IsNullOrWhiteSpace(sourceDir))
        {
            throw new ArgumentException("Source directory is required.", nameof(sourceDir));
        }

        if (!Directory.Exists(sourceDir))
        {
            throw new DirectoryNotFoundException($"Plugin directory not found: '{sourceDir}'.");
        }

        string? normalizedScopeRoot = null;
        if (!string.IsNullOrWhiteSpace(workspaceScopeRoot))
        {
            normalizedScopeRoot = PathKey.Normalize(workspaceScopeRoot);
        }

        // Phase 1: Canonicalize, parse, and validate ALL paths/symlinks/payloads in-memory BEFORE mutating anything.
        var sourceCanonicalRoot = SkillAssetPathGuard.CanonicalizeExistingPath(sourceDir);
        var sourceBundle = LoadAndValidatePluginBundle(sourceCanonicalRoot);

        if (BuiltInCapabilityPacks.FindById(sourceBundle.Id) is not null)
        {
            throw new InvalidOperationException(
                $"Plugin ID '{sourceBundle.Id}' conflicts with a built-in capability pack.");
        }

        lock (_sync)
        {
            _entries.TryGetValue(sourceBundle.Id, out var existingBeforeCopy);
            if (existingBeforeCopy is { IsBuiltIn: true })
            {
                throw new InvalidOperationException(
                    $"Plugin ID '{sourceBundle.Id}' conflicts with a built-in capability pack.");
            }

            ValidateNoAssetCollisionsLocked(sourceBundle, existingBeforeCopy);
        }

        // Phase 2: Copy validated plugin tree into a controlled snapshot under _pluginsRoot so external edits
        // cannot tamper with projected paths or hooks (TOCTOU protection).
        var snapshotCanonicalRoot = CopyPluginToControlledSnapshot(sourceCanonicalRoot, sourceBundle.Id);
        var snapshotBundle = LoadAndValidatePluginBundle(snapshotCanonicalRoot);

        // Phase 3: Atomic projection under lock.
        PersistedPluginEntry entry;
        lock (_sync)
        {
            _entries.TryGetValue(snapshotBundle.Id, out var existing);
            ValidateNoAssetCollisionsLocked(snapshotBundle, existing);

            if (existing is not null)
            {
                RemoveProjectedArtifacts(existing);
            }

            entry = ProjectDirectoryBundleLocked(snapshotBundle, previousEntry: existing, workspaceScopeRoot: normalizedScopeRoot);
            _entries[entry.Id] = entry;
            SaveRegistryLocked();
        }

        return BuildPackInfo(entry, snapshotBundle.Hooks);
    }

    public Task<CapabilityPackInfoDto> TrustPluginHooksAsync(
        PluginTrustHooksRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Id))
        {
            throw new ArgumentException("Plugin ID is required.", nameof(request));
        }

        ct.ThrowIfCancellationRequested();
        var trimmedId = request.Id.Trim();

        PersistedPluginEntry entry;
        lock (_sync)
        {
            if (!_entries.TryGetValue(trimmedId, out entry!))
            {
                throw new KeyNotFoundException($"Plugin '{trimmedId}' is not installed.");
            }
        }

        if (entry.IsBuiltIn)
        {
            return Task.FromResult(BuildPackInfo(entry));
        }

        if (!string.IsNullOrWhiteSpace(entry.WorkspaceScopeRoot))
        {
            var wsTrust = CheckWorkspacePluginActivation(entry.WorkspaceScopeRoot);
            if (!wsTrust.IsTrusted)
            {
                throw new UnauthorizedAccessException(
                    wsTrust.Reason ?? $"Workspace '{entry.WorkspaceScopeRoot}' is not trusted; cannot trust workspace-scoped plugin '{entry.Id}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(entry.InstallDir) || !Directory.Exists(entry.InstallDir))
        {
            throw new DirectoryNotFoundException($"Plugin snapshot directory '{entry.InstallDir}' no longer exists.");
        }

        var canonicalRoot = SkillAssetPathGuard.CanonicalizeExistingPath(entry.InstallDir);
        var bundle = LoadAndValidatePluginBundle(canonicalRoot);
        var hooksData = bundle.Hooks;
        var hasHooks = hooksData.ParsedHooks.Count > 0;
        var hooksSha256 = hasHooks ? HooksConfigLoader.ComputeCanonicalSha256(hooksData.HashableRawContent) : null;

        var resolvedMcps = bundle.Mcps
            .Select(m => ResolveMcpVariables(m, canonicalRoot))
            .ToList();
        var hasMcps = resolvedMcps.Count > 0;
        var mcpSha256 = hasMcps ? ComputeMcpCanonicalSha256(resolvedMcps) : null;
        var combinedSha256 = ComputeCombinedTrustSha256(hooksSha256, mcpSha256);

        var providedHash = string.IsNullOrWhiteSpace(request.Sha256Hash) ? null : request.Sha256Hash.Trim();
        var trustHooks = false;
        var trustMcps = false;

        if (providedHash is null)
        {
            trustHooks = hasHooks;
            trustMcps = hasMcps;
        }
        else if (combinedSha256 is not null && string.Equals(providedHash, combinedSha256, StringComparison.OrdinalIgnoreCase))
        {
            trustHooks = hasHooks;
            trustMcps = hasMcps;
        }
        else if (hooksSha256 is not null && string.Equals(providedHash, hooksSha256, StringComparison.OrdinalIgnoreCase))
        {
            trustHooks = true;
        }
        else if (mcpSha256 is not null && string.Equals(providedHash, mcpSha256, StringComparison.OrdinalIgnoreCase))
        {
            trustMcps = true;
        }
        else
        {
            throw new InvalidOperationException(
                $"Provided SHA-256 digest '{providedHash}' does not match current snapshot for plugin '{entry.Id}'.");
        }

        if (trustHooks && hooksSha256 is not null)
        {
            PersistTrustRecord(canonicalRoot, hooksData.HooksFilePath, hooksSha256);
        }

        if (trustMcps && mcpSha256 is not null)
        {
            PersistTrustRecord(canonicalRoot, GetMcpTrustVirtualPath(canonicalRoot), mcpSha256);
        }

        PersistedPluginEntry updatedEntry;
        lock (_sync)
        {
            var latest = _entries.TryGetValue(trimmedId, out var current) ? current : entry;
            updatedEntry = latest with
            {
                TrustedHooksSha256 = trustHooks ? hooksSha256 : latest.TrustedHooksSha256,
                TrustedMcpSha256 = trustMcps ? mcpSha256 : latest.TrustedMcpSha256,
                McpTrusted = trustMcps || latest.McpTrusted
            };

            if (trustMcps && updatedEntry.Enabled && resolvedMcps.Count > 0)
            {
                foreach (var resolved in resolvedMcps)
                {
                    _mcp.SaveMcp(resolved);
                }
            }

            _entries[trimmedId] = updatedEntry;
            SaveRegistryLocked();
        }

        return Task.FromResult(BuildPackInfo(updatedEntry, hooksData));
    }

    public CapabilityPackInfoDto TogglePlugin(string id, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("Plugin ID is required.", nameof(id));
        }

        var trimmedId = id.Trim();
        var shouldInstallBuiltIn = false;

        lock (_sync)
        {
            if (!_entries.TryGetValue(trimmedId, out var existingEntry))
            {
                var builtIn = BuiltInCapabilityPacks.FindById(trimmedId)
                    ?? throw new KeyNotFoundException($"Plugin '{trimmedId}' is not installed.");

                if (!enabled)
                {
                    return new CapabilityPackInfoDto(
                        Id: builtIn.Id,
                        Name: builtIn.Name,
                        Version: builtIn.Version,
                        Description: builtIn.Description,
                        Category: builtIn.Category,
                        Author: builtIn.Author,
                        Installed: false,
                        Enabled: false,
                        IsBuiltIn: true,
                        InstallDir: null,
                        Experts: builtIn.Experts.Select(e => e.Id ?? e.Name).ToList(),
                        Skills: builtIn.Skills.Select(s => s.Name).ToList(),
                        Mcps: builtIn.Mcps.Select(m => m.Name).ToList(),
                        QuickCommandIds: builtIn.QuickCommands.Select(q => q.Id).ToList(),
                        HasCommandHooks: false,
                        HooksTrusted: true,
                        TrustWarning: null);
                }

                shouldInstallBuiltIn = true;
            }
            else if (existingEntry.IsBuiltIn && enabled)
            {
                shouldInstallBuiltIn = true;
            }
        }

        if (shouldInstallBuiltIn)
        {
            return InstallBuiltInPack(trimmedId);
        }

        PersistedPluginEntry updated;
        LoadedPluginHooks? preloadedHooks = null;

        lock (_sync)
        {
            var entry = _entries[trimmedId];
            if (entry.Enabled == enabled)
            {
                return BuildPackInfo(entry);
            }

            if (!enabled)
            {
                RemoveProjectedArtifacts(entry);
                updated = entry with { Enabled = false };
                _entries[trimmedId] = updated;
                SaveRegistryLocked();
                return BuildPackInfo(updated);
            }

            if (entry.IsBuiltIn)
            {
                // Handled above, but keep defensive path.
                var builtIn = BuiltInCapabilityPacks.FindById(trimmedId)!;
                RemoveProjectedArtifacts(entry);
                updated = ProjectBuiltInLocked(builtIn);
                _entries[trimmedId] = updated;
                SaveRegistryLocked();
                return BuildPackInfo(updated);
            }

            if (string.IsNullOrWhiteSpace(entry.InstallDir) || !Directory.Exists(entry.InstallDir))
            {
                throw new DirectoryNotFoundException($"Plugin install directory '{entry.InstallDir}' no longer exists.");
            }

            var canonicalRoot = SkillAssetPathGuard.CanonicalizeExistingPath(entry.InstallDir);
            var bundle = LoadAndValidatePluginBundle(canonicalRoot);
            ValidateNoAssetCollisionsLocked(bundle, existing: null);
            preloadedHooks = bundle.Hooks;
            RemoveProjectedArtifacts(entry);
            updated = ProjectDirectoryBundleLocked(bundle, existingIdOverride: trimmedId, previousEntry: entry);
            _entries[trimmedId] = updated;
            SaveRegistryLocked();
        }

        return BuildPackInfo(updated, preloadedHooks);
    }

    public bool UninstallPlugin(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        var trimmedId = id.Trim();
        lock (_sync)
        {
            if (!_entries.TryGetValue(trimmedId, out var entry))
            {
                return false;
            }

            RemoveProjectedArtifacts(entry);
            if (!entry.IsBuiltIn && !string.IsNullOrWhiteSpace(entry.InstallDir))
            {
                DeleteControlledSnapshotIfOwned(entry.InstallDir);
            }
            _entries.Remove(trimmedId);
            SaveRegistryLocked();
            return true;
        }
    }

    public IReadOnlyList<CapabilityPackInfoDto> ReprojectAll()
    {
        List<PersistedPluginEntry> snapshot;
        lock (_sync)
        {
            _entries = LoadRegistryFromDisk();
            snapshot = _entries.Values.OrderBy(e => e.Id, StringComparer.OrdinalIgnoreCase).ToList();
        }

        foreach (var entry in snapshot)
        {
            try
            {
                if (!entry.Enabled)
                {
                    lock (_sync)
                    {
                        if (_entries.TryGetValue(entry.Id, out var current))
                        {
                            RemoveProjectedArtifacts(current);
                        }
                    }
                    continue;
                }

                if (entry.IsBuiltIn)
                {
                    var builtIn = BuiltInCapabilityPacks.FindById(entry.Id);
                    if (builtIn is not null)
                    {
                        lock (_sync)
                        {
                            if (_entries.TryGetValue(entry.Id, out var current))
                            {
                                RemoveProjectedArtifacts(current);
                            }
                            var projected = ProjectBuiltInLocked(builtIn);
                            _entries[projected.Id] = projected;
                            SaveRegistryLocked();
                        }
                    }
                    continue;
                }

                if (string.IsNullOrWhiteSpace(entry.InstallDir) || !Directory.Exists(entry.InstallDir))
                {
                    continue;
                }

                var canonicalRoot = SkillAssetPathGuard.CanonicalizeExistingPath(entry.InstallDir);
                var bundle = LoadAndValidatePluginBundle(canonicalRoot);

                lock (_sync)
                {
                    _entries.TryGetValue(entry.Id, out var current);
                    ValidateNoAssetCollisionsLocked(bundle, current);

                    if (current is not null)
                    {
                        RemoveProjectedArtifacts(current);
                    }

                    var projected = ProjectDirectoryBundleLocked(bundle, existingIdOverride: entry.Id, previousEntry: current ?? entry);
                    _entries[projected.Id] = projected;
                    SaveRegistryLocked();
                }
            }
            catch
            {
                // Single-plugin isolation: a broken or conflicting plugin must never block remaining plugins.
            }
        }

        return ListPlugins();
    }

    public ExpertDto InstallSeedExpertWithRecommendedSkills(string seedId, bool cloneForEdit = false)
    {
        var seed = _experts.GetSeedExpert(seedId)
            ?? throw new KeyNotFoundException($"Seed expert '{seedId}' not found.");

        EnsureRecommendedSkillsInstalled(seed.RecommendedSkills);
        return _experts.InstallSeedExpert(seedId, cloneForEdit);
    }

    private void EnsureRecommendedSkillsInstalled(IReadOnlyList<string>? recommendedSkills)
    {
        if (recommendedSkills is not { Count: > 0 })
        {
            return;
        }

        var installed = new HashSet<string>(
            _skills.ListSkills().Select(s => s.Name),
            StringComparer.OrdinalIgnoreCase);

        foreach (var rawName in recommendedSkills)
        {
            if (string.IsNullOrWhiteSpace(rawName))
            {
                continue;
            }

            var trimmed = rawName.Trim();
            if (installed.Contains(trimmed))
            {
                continue;
            }

            var builtInSkill = BuiltInCapabilityPacks.FindBuiltInSkill(trimmed);
            if (builtInSkill is not null)
            {
                _skills.SaveSkill(builtInSkill);
                installed.Add(builtInSkill.Name.Trim());
                continue;
            }

            var catalogItem = MarketplaceService.BuiltInCatalog.FirstOrDefault(item =>
                string.Equals(item.Kind, "skill", StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(item.Name, trimmed, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(item.Id, trimmed, StringComparison.OrdinalIgnoreCase)));

            if (catalogItem is null)
            {
                continue;
            }

            var req = JsonSerializer.Deserialize<SkillSaveRequest>(catalogItem.PayloadJson, RpcJsonOptions.Default);
            if (req is null || string.IsNullOrWhiteSpace(req.Name) || installed.Contains(req.Name.Trim()))
            {
                continue;
            }

            _skills.SaveSkill(req);
            installed.Add(req.Name.Trim());
        }
    }

    private PersistedPluginEntry ProjectBuiltInLocked(BuiltInCapabilityPackDefinition builtIn)
    {
        var expertIds = new List<string>();
        var expertNames = new List<string>();
        var skillNames = new List<string>();
        var skillFolders = new List<string>();
        var mcpNames = new List<string>();

        foreach (var skill in builtIn.Skills)
        {
            var savedSkill = _skills.SaveSkill(skill);
            skillNames.Add(savedSkill.Name.Trim());
            var folder = Path.GetFileName(Path.GetDirectoryName(savedSkill.FilePath) ?? string.Empty);
            skillFolders.Add(string.IsNullOrWhiteSpace(folder) ? SanitizeFolderName(savedSkill.Name) : folder);
        }

        foreach (var mcp in builtIn.Mcps)
        {
            _mcp.SaveMcp(mcp);
            mcpNames.Add(mcp.Name.Trim());
        }

        foreach (var expert in builtIn.Experts)
        {
            var saved = _experts.SaveExpert(NormalizeExpertRequest(builtIn.Id, expert));
            expertIds.Add(saved.Id);
            expertNames.Add(saved.Name);
        }

        var cmds = builtIn.QuickCommands.Select(c => c with { SourcePluginId = builtIn.Id }).ToList();
        _quickCommands.RegisterPluginCommands(builtIn.Id, cmds);

        return new PersistedPluginEntry
        {
            Id = builtIn.Id,
            Name = builtIn.Name,
            Version = builtIn.Version,
            Description = builtIn.Description,
            Category = builtIn.Category,
            Author = builtIn.Author,
            Enabled = true,
            IsBuiltIn = true,
            InstallDir = null,
            Format = "builtin",
            ProjectedExpertIds = expertIds,
            ProjectedExpertNames = expertNames,
            ProjectedSkillNames = skillNames,
            ProjectedSkillFolders = skillFolders,
            ProjectedMcpNames = mcpNames,
            QuickCommandIds = cmds.Select(c => c.Id).ToList(),
            InstalledAt = DateTimeOffset.UtcNow
        };
    }

    private PersistedPluginEntry ProjectDirectoryBundleLocked(
        LoadedPluginBundle bundle,
        string? existingIdOverride = null,
        PersistedPluginEntry? previousEntry = null,
        string? workspaceScopeRoot = null)
    {
        var pluginId = existingIdOverride ?? bundle.Id;
        var effectiveScopeRoot = workspaceScopeRoot ?? previousEntry?.WorkspaceScopeRoot;
        var scopeTrusted = string.IsNullOrWhiteSpace(effectiveScopeRoot) ||
                           CheckWorkspacePluginActivation(effectiveScopeRoot).IsTrusted;
        var expertIds = new List<string>();
        var expertNames = new List<string>();
        var skillNames = new List<string>();
        var skillFolders = new List<string>();
        var mcpNames = new List<string>();
        var requestedEnabledMcpNames = new List<string>();

        foreach (var skill in bundle.Skills)
        {
            if (skill.SourceDirectory is not null)
            {
                var folder = SanitizeFolderName(skill.Name);
                var targetDir = Path.Combine(_skills.SkillsRoot, folder);
                CopyValidatedSkillDirectory(bundle.CanonicalRoot, skill.SourceDirectory, targetDir);
                _skills.Refresh();
                skillNames.Add(skill.Name);
                skillFolders.Add(folder);
            }
            else if (skill.InlineRequest is not null)
            {
                var folder = SanitizeFolderName(skill.InlineRequest.Name);
                var targetDir = Path.Combine(_skills.SkillsRoot, folder);
                SavePluginInlineSkill(skill.InlineRequest, targetDir);
                _skills.Refresh();
                skillNames.Add(skill.InlineRequest.Name.Trim());
                skillFolders.Add(folder);
            }
        }

        var resolvedMcps = bundle.Mcps
            .Select(mcp => ResolveMcpVariables(mcp, bundle.CanonicalRoot))
            .ToList();
        var mcpSha256 = resolvedMcps.Count > 0 ? ComputeMcpCanonicalSha256(resolvedMcps) : null;
        var mcpTrusted = scopeTrusted &&
            (resolvedMcps.Count == 0 ||
             IsMcpTrustedAsync(bundle.CanonicalRoot, mcpSha256!, previousEntry).GetAwaiter().GetResult());

        foreach (var resolved in resolvedMcps)
        {
            if (resolved.Enabled)
            {
                requestedEnabledMcpNames.Add(resolved.Name.Trim());
            }

            // Security boundary [P0-10]: third-party plugin MCPs MUST default to Enabled = false until trusted.
            var projectedMcp = mcpTrusted ? resolved : resolved with { Enabled = false };
            _mcp.SaveMcp(projectedMcp);
            mcpNames.Add(projectedMcp.Name.Trim());
        }

        foreach (var expert in bundle.Experts)
        {
            var saved = _experts.SaveExpert(NormalizeExpertRequest(pluginId, expert));
            expertIds.Add(saved.Id);
            expertNames.Add(saved.Name);
        }

        var cmds = bundle.QuickCommands.Select(c => c with { SourcePluginId = pluginId }).ToList();
        _quickCommands.RegisterPluginCommands(pluginId, cmds);

        var trustedHooksSha = previousEntry?.TrustedHooksSha256;
        var trustedMcpSha = mcpTrusted ? (mcpSha256 ?? previousEntry?.TrustedMcpSha256) : null;

        return new PersistedPluginEntry
        {
            Id = pluginId,
            Name = bundle.Name,
            Version = bundle.Version,
            Description = bundle.Description,
            Category = bundle.Category,
            Author = bundle.Author,
            Enabled = true,
            IsBuiltIn = false,
            InstallDir = bundle.CanonicalRoot,
            Format = bundle.Format,
            ProjectedExpertIds = expertIds,
            ProjectedExpertNames = expertNames,
            ProjectedSkillNames = skillNames,
            ProjectedSkillFolders = skillFolders,
            ProjectedMcpNames = mcpNames,
            RequestedEnabledMcpNames = requestedEnabledMcpNames,
            QuickCommandIds = cmds.Select(c => c.Id).ToList(),
            TrustedHooksSha256 = trustedHooksSha,
            TrustedMcpSha256 = trustedMcpSha,
            McpTrusted = mcpTrusted && resolvedMcps.Count > 0,
            WorkspaceScopeRoot = effectiveScopeRoot,
            InstalledAt = DateTimeOffset.UtcNow
        };
    }

    private void RemoveProjectedArtifacts(PersistedPluginEntry entry)
    {
        _quickCommands.UnregisterPluginCommands(entry.Id);

        if (!entry.Enabled)
        {
            return;
        }

        foreach (var expertId in entry.ProjectedExpertIds)
        {
            _experts.DeleteExpert(expertId);
        }

        foreach (var mcpName in entry.ProjectedMcpNames)
        {
            _mcp.DeleteMcp(mcpName);
        }

        var deletedAnySkill = false;
        var canonicalSkillsRoot = Path.GetFullPath(_skills.SkillsRoot);
        foreach (var folder in entry.ProjectedSkillFolders)
        {
            if (string.IsNullOrWhiteSpace(folder))
            {
                continue;
            }

            var candidate = Path.GetFullPath(Path.Combine(canonicalSkillsRoot, folder));
            if (PermissionGuard.IsInsideDirectory(canonicalSkillsRoot, candidate) &&
                !string.Equals(Path.TrimEndingDirectorySeparator(candidate), Path.TrimEndingDirectorySeparator(canonicalSkillsRoot), StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(candidate))
            {
                Directory.Delete(candidate, recursive: true);
                deletedAnySkill = true;
            }
        }

        if (entry.ProjectedSkillFolders.Count == 0)
        {
            foreach (var skillName in entry.ProjectedSkillNames)
            {
                if (_skills.DeleteSkill(skillName))
                {
                    deletedAnySkill = true;
                }
            }
        }

        if (deletedAnySkill)
        {
            _skills.Refresh();
        }
    }

    private CapabilityPackInfoDto BuildPackInfo(PersistedPluginEntry entry, LoadedPluginHooks? preloadedHooks = null)
    {
        var hookEval = entry.IsBuiltIn || string.IsNullOrWhiteSpace(entry.InstallDir)
            ? new PluginHookEvaluationResult([], [], false, true, null)
            : EvaluatePluginHooksAsync(entry.Id, entry.InstallDir, preloadedHooks, entry.TrustedHooksSha256, entry.WorkspaceScopeRoot).GetAwaiter().GetResult();

        var mcpEval = entry.IsBuiltIn || string.IsNullOrWhiteSpace(entry.InstallDir)
            ? new PluginMcpTrustEvaluationResult(false, null)
            : EvaluatePluginMcpTrust(entry);

        var combinedTrusted = hookEval.HooksTrusted && !mcpEval.HasPendingMcpTrust;
        var combinedWarning = CombineTrustWarnings(hookEval.TrustWarning, mcpEval.TrustWarning);

        return new CapabilityPackInfoDto(
            Id: entry.Id,
            Name: entry.Name,
            Version: entry.Version,
            Description: entry.Description,
            Category: entry.Category,
            Author: entry.Author,
            Installed: true,
            Enabled: entry.Enabled,
            IsBuiltIn: entry.IsBuiltIn,
            InstallDir: entry.InstallDir,
            Experts: entry.ProjectedExpertIds,
            Skills: entry.ProjectedSkillNames,
            Mcps: entry.ProjectedMcpNames,
            QuickCommandIds: entry.QuickCommandIds,
            HasCommandHooks: hookEval.HasCommandHooks,
            HooksTrusted: combinedTrusted,
            TrustWarning: combinedWarning);
    }

    private async Task<(IReadOnlyList<HookDefinition> Active, IReadOnlyList<HookDefinition> UntrustedCommands)> EvaluateAllPluginHooksAsync(
        CancellationToken ct = default)
    {
        List<PersistedPluginEntry> enabledEntries;
        lock (_sync)
        {
            enabledEntries = _entries.Values
                .Where(e => e.Enabled && !e.IsBuiltIn && !string.IsNullOrWhiteSpace(e.InstallDir))
                .OrderBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        var active = new List<HookDefinition>();
        var untrusted = new List<HookDefinition>();

        foreach (var entry in enabledEntries)
        {
            var eval = await EvaluatePluginHooksAsync(entry.Id, entry.InstallDir!, preloaded: null, entry.TrustedHooksSha256, entry.WorkspaceScopeRoot, ct).ConfigureAwait(false);
            active.AddRange(eval.ActiveHooks);
            untrusted.AddRange(eval.UntrustedCommandHooks);
        }

        return (active, untrusted);
    }

    private async Task<PluginHookEvaluationResult> EvaluatePluginHooksAsync(
        string pluginId,
        string installDir,
        LoadedPluginHooks? preloaded = null,
        string? persistedTrustedSha256 = null,
        string? workspaceScopeRoot = null,
        CancellationToken ct = default)
    {
        LoadedPluginHooks? hooksData = preloaded;
        string canonicalRoot;

        try
        {
            if (!Directory.Exists(installDir))
            {
                return new PluginHookEvaluationResult([], [], false, true, null);
            }

            canonicalRoot = SkillAssetPathGuard.CanonicalizeExistingPath(installDir);
            if (hooksData is null)
            {
                var (manifestPath, format, manifest) = LoadManifestFromRoot(canonicalRoot);
                hooksData = LoadHooksFromManifest(canonicalRoot, manifestPath, format, pluginId, manifest);
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            return new PluginHookEvaluationResult([], [], true, false, ex.Message);
        }
        catch (Exception ex)
        {
            return new PluginHookEvaluationResult([], [], false, false, $"Failed to load hooks for plugin '{pluginId}': {ex.Message}");
        }

        if (hooksData.ParsedHooks.Count == 0)
        {
            return new PluginHookEvaluationResult([], [], false, true, null);
        }

        var commandHooks = hooksData.ParsedHooks.Where(h => h.ExecutorKind == HookExecutorKind.Command).ToList();
        var nonCommandHooks = hooksData.ParsedHooks.Where(h => h.ExecutorKind != HookExecutorKind.Command).ToList();
        var sha256 = HooksConfigLoader.ComputeCanonicalSha256(hooksData.HashableRawContent);
        WorkspaceHooksTrustDecision decision;

        if (!string.IsNullOrWhiteSpace(workspaceScopeRoot))
        {
            var wsTrust = CheckWorkspacePluginActivation(workspaceScopeRoot);
            if (!wsTrust.IsTrusted)
            {
                var blockedCmds = commandHooks
                    .Select(h => h with
                    {
                        IsUntrustedWorkspaceCommand = true,
                        IsUntrustedWorkspaceHook = true,
                        IsTrustedWorkspaceHook = false
                    })
                    .ToList();

                var blockedNonCmds = nonCommandHooks
                    .Select(h => h with
                    {
                        IsUntrustedWorkspaceHook = true,
                        IsTrustedWorkspaceHook = false
                    })
                    .ToList();

                var blockedAll = blockedCmds.Concat(blockedNonCmds).ToList();
                var warningReason = string.IsNullOrWhiteSpace(wsTrust.Reason)
                    ? $"Workspace '{workspaceScopeRoot}' is not trusted; workspace-scoped plugin '{pluginId}' hooks cannot be activated."
                    : wsTrust.Reason;

                return new PluginHookEvaluationResult(
                    ActiveHooks: [],
                    UntrustedCommandHooks: blockedAll,
                    HasCommandHooks: commandHooks.Count > 0,
                    HooksTrusted: false,
                    TrustWarning: warningReason);
            }
        }

        if (_trustVerifier is null)
        {
            var isTrustedFromEntry = !string.IsNullOrWhiteSpace(persistedTrustedSha256) &&
                string.Equals(persistedTrustedSha256, sha256, StringComparison.OrdinalIgnoreCase);

            decision = isTrustedFromEntry
                ? new WorkspaceHooksTrustDecision(true)
                : new WorkspaceHooksTrustDecision(
                    false,
                    BuildHookTrustWarning(pluginId, hooksData.HooksFilePath, sha256, commandHooks, nonCommandHooks));
        }
        else
        {
            var query = new WorkspaceHooksTrustQuery(
                canonicalRoot,
                hooksData.HooksFilePath,
                sha256,
                commandHooks);
            decision = await _trustVerifier.VerifyAsync(query, ct).ConfigureAwait(false);
        }

        if (decision.IsTrusted)
        {
            var trustedAll = commandHooks
                .Select(h => h with
                {
                    IsUntrustedWorkspaceCommand = false,
                    IsUntrustedWorkspaceHook = false,
                    IsTrustedWorkspaceHook = true
                })
                .Concat(nonCommandHooks.Select(h => h with
                {
                    IsUntrustedWorkspaceHook = false,
                    IsTrustedWorkspaceHook = true
                }))
                .ToList();

            return new PluginHookEvaluationResult(trustedAll, [], commandHooks.Count > 0, true, null);
        }

        var activeNonCmd = nonCommandHooks
            .Select(h => h with
            {
                IsUntrustedWorkspaceHook = true,
                IsTrustedWorkspaceHook = false
            })
            .ToList();

        var untrustedCmd = commandHooks
            .Select(h => h with
            {
                IsUntrustedWorkspaceCommand = true,
                IsUntrustedWorkspaceHook = true,
                IsTrustedWorkspaceHook = false
            })
            .ToList();

        var hasPermissionRequestHook = nonCommandHooks.Any(h => h.Event == HookEvent.PermissionRequest);
        var requiresExplicitWarning = commandHooks.Count > 0 || hasPermissionRequestHook;
        var warning = requiresExplicitWarning
            ? (string.IsNullOrWhiteSpace(decision.Reason)
                ? BuildHookTrustWarning(pluginId, hooksData.HooksFilePath, sha256, commandHooks, nonCommandHooks)
                : decision.Reason)
            : null;

        return new PluginHookEvaluationResult(
            activeNonCmd,
            untrustedCmd,
            commandHooks.Count > 0,
            !requiresExplicitWarning,
            warning);
    }

    #region Manifest Discovery, Parsing & Path Security Validation

    private static (string ManifestPath, string Format, PluginManifest Manifest) LoadManifestFromRoot(string canonicalRoot)
    {
        var wfCandidate = Path.Combine(canonicalRoot, "workfunny-plugin.json");
        var claudeCandidate = Path.Combine(canonicalRoot, ".claude-plugin", "plugin.json");

        string manifestPath;
        string format;

        if (File.Exists(wfCandidate) || HasReparsePointAttribute(wfCandidate))
        {
            manifestPath = ResolveSafePluginPath(canonicalRoot, "workfunny-plugin.json", requireExists: true);
            format = "workfunny";
        }
        else if (File.Exists(claudeCandidate) || HasReparsePointAttribute(claudeCandidate) || HasReparsePointAttribute(Path.Combine(canonicalRoot, ".claude-plugin")))
        {
            manifestPath = ResolveSafePluginPath(canonicalRoot, ".claude-plugin/plugin.json", requireExists: true);
            format = "claude-plugin";
        }
        else
        {
            throw new FileNotFoundException(
                $"Plugin manifest ('workfunny-plugin.json' or '.claude-plugin/plugin.json') not found in '{canonicalRoot}'.");
        }

        var raw = File.ReadAllText(manifestPath, Encoding.UTF8);
        var manifest = JsonSerializer.Deserialize<PluginManifest>(raw, RpcJsonOptions.Default)
            ?? throw new InvalidDataException($"Plugin manifest '{manifestPath}' deserialized to null.");

        return (manifestPath, format, manifest);
    }

    private static LoadedPluginBundle LoadAndValidatePluginBundle(string canonicalRoot)
    {
        var (manifestPath, format, manifest) = LoadManifestFromRoot(canonicalRoot);

        var name = !string.IsNullOrWhiteSpace(manifest.Name)
            ? manifest.Name.Trim()
            : (!string.IsNullOrWhiteSpace(manifest.Id) ? manifest.Id.Trim() : throw new InvalidDataException("Plugin manifest must specify 'name' or 'id'."));

        var id = !string.IsNullOrWhiteSpace(manifest.Id)
            ? manifest.Id.Trim()
            : SanitizeFolderName(name);

        var version = string.IsNullOrWhiteSpace(manifest.Version) ? "1.0.0" : manifest.Version.Trim();
        var description = manifest.Description?.Trim() ?? string.Empty;
        var category = !string.IsNullOrWhiteSpace(manifest.Category)
            ? manifest.Category.Trim()
            : (manifest.Keywords is { Count: > 0 } ? manifest.Keywords[0] : "扩展能力");
        var author = ExtractAuthor(manifest.Author);

        var skills = LoadSkillsFromManifest(canonicalRoot, format, manifest);
        var experts = LoadExpertsFromManifest(canonicalRoot, format, manifest);
        var mcps = LoadMcpsFromManifest(canonicalRoot, format, manifest);
        var quickCommands = LoadQuickCommandsFromManifest(canonicalRoot, format, id, name, manifest);
        var hooks = LoadHooksFromManifest(canonicalRoot, manifestPath, format, id, manifest);

        return new LoadedPluginBundle(
            CanonicalRoot: canonicalRoot,
            ManifestPath: manifestPath,
            Format: format,
            Id: id,
            Name: name,
            Version: version,
            Description: description,
            Category: category,
            Author: author,
            Experts: experts,
            Skills: skills,
            Mcps: mcps,
            QuickCommands: quickCommands,
            Hooks: hooks);
    }

    private static string ExtractAuthor(JsonElement? authorEl)
    {
        if (authorEl is null || authorEl.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return "Community";
        }

        var el = authorEl.Value;
        if (el.ValueKind == JsonValueKind.String)
        {
            var s = el.GetString();
            return string.IsNullOrWhiteSpace(s) ? "Community" : s.Trim();
        }

        if (el.ValueKind == JsonValueKind.Object)
        {
            var dto = JsonSerializer.Deserialize<PluginManifestAuthorDto>(el.GetRawText(), RpcJsonOptions.Default);
            if (!string.IsNullOrWhiteSpace(dto?.Name))
            {
                return dto.Name.Trim();
            }
        }

        return "Community";
    }

    private static List<LoadedPluginSkill> LoadSkillsFromManifest(string canonicalRoot, string format, PluginManifest manifest)
    {
        var results = new List<LoadedPluginSkill>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (manifest.Skills is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } skillsEl)
        {
            if (skillsEl.ValueKind == JsonValueKind.String)
            {
                AddSkillsFromRelativePath(canonicalRoot, skillsEl.GetString()!, results, seenNames);
            }
            else if (skillsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in skillsEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        AddSkillsFromRelativePath(canonicalRoot, item.GetString()!, results, seenNames);
                    }
                    else if (item.ValueKind == JsonValueKind.Object)
                    {
                        var req = JsonSerializer.Deserialize<SkillSaveRequest>(item.GetRawText(), RpcJsonOptions.Default);
                        if (req is not null && !string.IsNullOrWhiteSpace(req.Name) && seenNames.Add(req.Name.Trim()))
                        {
                            results.Add(new LoadedPluginSkill(req.Name.Trim(), SourceDirectory: null, InlineRequest: req));
                        }
                    }
                }
            }
        }
        else if (string.Equals(format, "claude-plugin", StringComparison.Ordinal))
        {
            var defaultSkillsDir = Path.Combine(canonicalRoot, "skills");
            if (Directory.Exists(defaultSkillsDir) || HasReparsePointAttribute(defaultSkillsDir))
            {
                AddSkillsFromRelativePath(canonicalRoot, "skills", results, seenNames);
            }
        }

        return results;
    }

    private static void AddSkillsFromRelativePath(
        string canonicalRoot,
        string relativePath,
        List<LoadedPluginSkill> results,
        HashSet<string> seenNames)
    {
        var resolved = ResolveSafePluginPath(canonicalRoot, relativePath, requireExists: true);

        if (File.Exists(resolved))
        {
            var skillDir = Path.GetDirectoryName(resolved)!;
            ValidateDirectoryTreeInsideRoot(canonicalRoot, skillDir);
            var parsedName = ReadSkillNameFromSkillMd(resolved, Path.GetFileName(skillDir));
            if (seenNames.Add(parsedName))
            {
                results.Add(new LoadedPluginSkill(parsedName, SourceDirectory: skillDir, InlineRequest: null));
            }
            return;
        }

        if (Directory.Exists(resolved))
        {
            var directSkillMd = Path.Combine(resolved, "SKILL.md");
            if (File.Exists(directSkillMd) || HasReparsePointAttribute(directSkillMd))
            {
                var safeSkillMd = ResolveSafePluginPath(
                    canonicalRoot,
                    Path.GetRelativePath(canonicalRoot, directSkillMd),
                    requireExists: true);
                ValidateDirectoryTreeInsideRoot(canonicalRoot, resolved);
                var parsedName = ReadSkillNameFromSkillMd(safeSkillMd, Path.GetFileName(resolved));
                if (seenNames.Add(parsedName))
                {
                    results.Add(new LoadedPluginSkill(parsedName, SourceDirectory: resolved, InlineRequest: null));
                }
                return;
            }

            ValidateDirectoryTreeInsideRoot(canonicalRoot, resolved);
            foreach (var subDir in Directory.EnumerateDirectories(resolved).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                var subSkillMd = Path.Combine(subDir, "SKILL.md");
                if (File.Exists(subSkillMd))
                {
                    var parsedName = ReadSkillNameFromSkillMd(subSkillMd, Path.GetFileName(subDir));
                    if (seenNames.Add(parsedName))
                    {
                        results.Add(new LoadedPluginSkill(parsedName, SourceDirectory: subDir, InlineRequest: null));
                    }
                }
            }
        }
    }

    private static List<ExpertSaveRequest> LoadExpertsFromManifest(string canonicalRoot, string format, PluginManifest manifest)
    {
        var results = new List<ExpertSaveRequest>();

        void ProcessElement(JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.String)
            {
                AddExpertsFromRelativePath(canonicalRoot, el.GetString()!, results);
            }
            else if (el.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in el.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        AddExpertsFromRelativePath(canonicalRoot, item.GetString()!, results);
                    }
                    else if (item.ValueKind == JsonValueKind.Object)
                    {
                        var spec = JsonSerializer.Deserialize<PluginExpertSpec>(item.GetRawText(), RpcJsonOptions.Default);
                        if (spec is not null && !string.IsNullOrWhiteSpace(spec.Name))
                        {
                            results.Add(ToExpertSaveRequest(spec));
                        }
                    }
                }
            }
        }

        if (manifest.Experts is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } expEl)
        {
            ProcessElement(expEl);
        }

        if (manifest.Agents is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } agEl)
        {
            ProcessElement(agEl);
        }

        if (manifest.Experts is null && manifest.Agents is null &&
            string.Equals(format, "claude-plugin", StringComparison.Ordinal))
        {
            var defaultAgentsDir = Path.Combine(canonicalRoot, "agents");
            if (Directory.Exists(defaultAgentsDir) || HasReparsePointAttribute(defaultAgentsDir))
            {
                AddExpertsFromRelativePath(canonicalRoot, "agents", results);
            }
        }

        return results;
    }

    private static void AddExpertsFromRelativePath(string canonicalRoot, string relativePath, List<ExpertSaveRequest> results)
    {
        var resolved = ResolveSafePluginPath(canonicalRoot, relativePath, requireExists: true);
        if (File.Exists(resolved))
        {
            results.Add(ParseExpertFile(resolved));
            return;
        }

        if (Directory.Exists(resolved))
        {
            ValidateDirectoryTreeInsideRoot(canonicalRoot, resolved);
            foreach (var file in Directory.EnumerateFiles(resolved).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                if (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                {
                    results.Add(ParseExpertFile(file));
                }
            }
        }
    }

    private static ExpertSaveRequest ParseExpertFile(string filePath)
    {
        var raw = File.ReadAllText(filePath, Encoding.UTF8);
        if (filePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            var spec = JsonSerializer.Deserialize<PluginExpertSpec>(raw, RpcJsonOptions.Default)
                ?? throw new InvalidDataException($"Invalid expert JSON file '{filePath}'.");
            if (string.IsNullOrWhiteSpace(spec.Name))
            {
                spec = spec with { Name = Path.GetFileNameWithoutExtension(filePath) };
            }
            return ToExpertSaveRequest(spec);
        }

        var (fm, body) = ParseSimpleMarkdownFrontmatter(raw);
        var fallbackName = Path.GetFileNameWithoutExtension(filePath);
        var name = fm.TryGetValue("name", out var n) && !string.IsNullOrWhiteSpace(n) ? n : fallbackName;
        var description = fm.TryGetValue("description", out var d) && !string.IsNullOrWhiteSpace(d)
            ? d
            : FirstNonEmptyLine(body);
        fm.TryGetValue("model", out var model);

        var skills = ExtractCsvList(fm, "skills", "recommendedSkills", "enabledSkills");
        var mcps = ExtractCsvList(fm, "mcps", "enabledMcps");

        return new ExpertSaveRequest(
            Id: fm.TryGetValue("id", out var id) && !string.IsNullOrWhiteSpace(id) ? id : null,
            Name: name,
            Description: description,
            SystemPrompt: body,
            DefaultModel: string.IsNullOrWhiteSpace(model) ? null : model,
            EnabledSkills: skills,
            EnabledMcps: mcps);
    }

    private static ExpertSaveRequest ToExpertSaveRequest(PluginExpertSpec spec)
        => new(
            Id: string.IsNullOrWhiteSpace(spec.Id) ? null : spec.Id.Trim(),
            Name: spec.Name.Trim(),
            Description: spec.Description?.Trim() ?? string.Empty,
            SystemPrompt: spec.SystemPrompt ?? string.Empty,
            DefaultModel: string.IsNullOrWhiteSpace(spec.DefaultModel) ? null : spec.DefaultModel.Trim(),
            EnabledSkills: spec.EnabledSkills ?? [],
            EnabledMcps: spec.EnabledMcps ?? [],
            KnowledgeScope: string.IsNullOrWhiteSpace(spec.KnowledgeScope) ? null : spec.KnowledgeScope.Trim());

    private static List<McpSaveRequest> LoadMcpsFromManifest(string canonicalRoot, string format, PluginManifest manifest)
    {
        var results = new List<McpSaveRequest>();

        void ProcessMcpElement(JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.String)
            {
                var mcpFile = ResolveSafePluginPath(canonicalRoot, el.GetString()!, requireExists: true);
                results.AddRange(ParseMcpObjectOrFile(File.ReadAllText(mcpFile, Encoding.UTF8)));
            }
            else if (el.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in el.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var mcpFile = ResolveSafePluginPath(canonicalRoot, item.GetString()!, requireExists: true);
                        results.AddRange(ParseMcpObjectOrFile(File.ReadAllText(mcpFile, Encoding.UTF8)));
                    }
                    else if (item.ValueKind == JsonValueKind.Object)
                    {
                        var req = JsonSerializer.Deserialize<McpSaveRequest>(item.GetRawText(), RpcJsonOptions.Default);
                        if (req is not null && !string.IsNullOrWhiteSpace(req.Name))
                        {
                            results.Add(req);
                        }
                    }
                }
            }
            else if (el.ValueKind == JsonValueKind.Object)
            {
                results.AddRange(ParseMcpObjectOrFile(el.GetRawText()));
            }
        }

        if (manifest.Mcps is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } mcpsEl)
        {
            ProcessMcpElement(mcpsEl);
        }

        if (manifest.McpServers is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } mcpServersEl)
        {
            ProcessMcpElement(mcpServersEl);
        }

        if (manifest.Mcps is null && manifest.McpServers is null &&
            string.Equals(format, "claude-plugin", StringComparison.Ordinal))
        {
            var defaultMcpFile = Path.Combine(canonicalRoot, ".mcp.json");
            if (File.Exists(defaultMcpFile) || HasReparsePointAttribute(defaultMcpFile))
            {
                var safeMcp = ResolveSafePluginPath(canonicalRoot, ".mcp.json", requireExists: true);
                results.AddRange(ParseMcpObjectOrFile(File.ReadAllText(safeMcp, Encoding.UTF8)));
            }
        }

        return results;
    }

    private static IReadOnlyList<McpSaveRequest> ParseMcpObjectOrFile(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("MCP configuration must be a JSON object.");
        }

        string wrappedJson;
        if (root.TryGetProperty("mcpServers", out _))
        {
            wrappedJson = json;
        }
        else
        {
            wrappedJson = $"{{\"mcpServers\":{json}}}";
        }

        return McpManager.ParseMcpJson(wrappedJson)
            .Select(s => new McpSaveRequest(s.Name, s.Transport, s.Command, s.Args, s.Env, s.Url, s.Headers, s.Enabled))
            .ToList();
    }

    private static List<QuickCommandDto> LoadQuickCommandsFromManifest(
        string canonicalRoot,
        string format,
        string pluginId,
        string pluginName,
        PluginManifest manifest)
    {
        var results = new List<QuickCommandDto>();

        void ProcessElement(JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.String)
            {
                AddQuickCommandsFromRelativePath(canonicalRoot, el.GetString()!, pluginId, pluginName, results);
            }
            else if (el.ValueKind == JsonValueKind.Array)
            {
                var idx = 0;
                foreach (var item in el.EnumerateArray())
                {
                    idx++;
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        AddQuickCommandsFromRelativePath(canonicalRoot, item.GetString()!, pluginId, pluginName, results);
                    }
                    else if (item.ValueKind == JsonValueKind.Object)
                    {
                        var spec = JsonSerializer.Deserialize<PluginQuickCommandSpec>(item.GetRawText(), RpcJsonOptions.Default);
                        if (spec is not null && !string.IsNullOrWhiteSpace(spec.Title))
                        {
                            var cmdId = string.IsNullOrWhiteSpace(spec.Id)
                                ? $"qc-{pluginId}-{idx}"
                                : spec.Id.Trim();
                            results.Add(new QuickCommandDto(
                                Id: cmdId,
                                Category: string.IsNullOrWhiteSpace(spec.Category) ? "plugin" : spec.Category.Trim(),
                                SubCategory: string.IsNullOrWhiteSpace(spec.SubCategory) ? pluginName : spec.SubCategory.Trim(),
                                Title: spec.Title.Trim(),
                                Description: spec.Description?.Trim() ?? string.Empty,
                                Prompt: spec.Prompt ?? string.Empty,
                                SourcePluginId: pluginId,
                                SlashCommand: string.IsNullOrWhiteSpace(spec.SlashCommand) ? null : spec.SlashCommand.Trim()));
                        }
                    }
                }
            }
        }

        if (manifest.QuickCommands is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } qcEl)
        {
            ProcessElement(qcEl);
        }

        if (manifest.Commands is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } cmdEl)
        {
            ProcessElement(cmdEl);
        }

        if (manifest.QuickCommands is null && manifest.Commands is null &&
            string.Equals(format, "claude-plugin", StringComparison.Ordinal))
        {
            var defaultCmdDir = Path.Combine(canonicalRoot, "commands");
            if (Directory.Exists(defaultCmdDir) || HasReparsePointAttribute(defaultCmdDir))
            {
                AddQuickCommandsFromRelativePath(canonicalRoot, "commands", pluginId, pluginName, results);
            }
        }

        return results;
    }

    private static void AddQuickCommandsFromRelativePath(
        string canonicalRoot,
        string relativePath,
        string pluginId,
        string pluginName,
        List<QuickCommandDto> results)
    {
        var resolved = ResolveSafePluginPath(canonicalRoot, relativePath, requireExists: true);
        if (File.Exists(resolved))
        {
            results.Add(ParseClaudeCommandFile(resolved, pluginId, pluginName));
            return;
        }

        if (Directory.Exists(resolved))
        {
            ValidateDirectoryTreeInsideRoot(canonicalRoot, resolved);
            foreach (var file in Directory.EnumerateFiles(resolved, "*.md", SearchOption.TopDirectoryOnly)
                         .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                results.Add(ParseClaudeCommandFile(file, pluginId, pluginName));
            }
        }
    }

    private static QuickCommandDto ParseClaudeCommandFile(string filePath, string pluginId, string pluginName)
    {
        var raw = File.ReadAllText(filePath, Encoding.UTF8);
        var (fm, body) = ParseSimpleMarkdownFrontmatter(raw);
        var cmdName = Path.GetFileNameWithoutExtension(filePath);
        var slash = $"/{cmdName}";

        var category = fm.TryGetValue("category", out var c) && !string.IsNullOrWhiteSpace(c) ? c : "commands";
        var subCategory = fm.TryGetValue("subCategory", out var sc) && !string.IsNullOrWhiteSpace(sc)
            ? sc
            : (fm.TryGetValue("subcategory", out var sc2) && !string.IsNullOrWhiteSpace(sc2) ? sc2 : pluginName);
        var title = fm.TryGetValue("title", out var t) && !string.IsNullOrWhiteSpace(t) ? t : slash;
        var description = fm.TryGetValue("description", out var d) && !string.IsNullOrWhiteSpace(d)
            ? d
            : $"{slash} ({pluginName})";
        var prompt = string.IsNullOrWhiteSpace(body) ? $"{slash} " : body.Trim();

        return new QuickCommandDto(
            Id: $"qc-{pluginId}-{SanitizeFolderName(cmdName)}",
            Category: category,
            SubCategory: subCategory,
            Title: title,
            Description: description,
            Prompt: prompt,
            SourcePluginId: pluginId,
            SlashCommand: slash);
    }

    private static LoadedPluginHooks LoadHooksFromManifest(
        string canonicalRoot,
        string manifestPath,
        string format,
        string pluginId,
        PluginManifest manifest)
    {
        var sourceName = $"plugin:{pluginId}";

        static IReadOnlyList<HookDefinition> ParseAndEnforce(
            string rawJson,
            string source,
            string root,
            string id)
        {
            var parsed = HooksConfigLoader.ParseHooksJson(rawJson, source, root, out var diagnostics);
            var cwdEscape = diagnostics.FirstOrDefault(d => string.Equals(d.Code, "HOOK_CWD_ESCAPE", StringComparison.Ordinal));
            if (cwdEscape is not null)
            {
                throw new UnauthorizedAccessException(cwdEscape.Message);
            }

            return parsed.Select(h => EnsurePluginHookPrefix(id, h)).ToList();
        }

        if (manifest.Hooks is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } hooksEl)
        {
            if (hooksEl.ValueKind == JsonValueKind.String)
            {
                var relPath = hooksEl.GetString()!;
                var safeHooksPath = ResolveSafePluginPath(canonicalRoot, relPath, requireExists: true);
                var rawHooks = File.ReadAllText(safeHooksPath, Encoding.UTF8);
                var parsed = ParseAndEnforce(rawHooks, sourceName, canonicalRoot, pluginId);
                return new LoadedPluginHooks(safeHooksPath, rawHooks, parsed);
            }

            if (hooksEl.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                var manifestRaw = File.ReadAllText(manifestPath, Encoding.UTF8);
                string wrapped;
                if (hooksEl.ValueKind == JsonValueKind.Object && hooksEl.TryGetProperty("hooks", out _))
                {
                    wrapped = hooksEl.GetRawText();
                }
                else
                {
                    wrapped = $"{{\"hooks\":{hooksEl.GetRawText()}}}";
                }

                var parsed = ParseAndEnforce(wrapped, sourceName, canonicalRoot, pluginId);
                return new LoadedPluginHooks(manifestPath, manifestRaw, parsed);
            }
        }
        else if (string.Equals(format, "claude-plugin", StringComparison.Ordinal))
        {
            var defaultHooks = Path.Combine(canonicalRoot, "hooks", "hooks.json");
            if (File.Exists(defaultHooks) || HasReparsePointAttribute(defaultHooks) || HasReparsePointAttribute(Path.Combine(canonicalRoot, "hooks")))
            {
                var safeHooksPath = ResolveSafePluginPath(canonicalRoot, "hooks/hooks.json", requireExists: true);
                var rawHooks = File.ReadAllText(safeHooksPath, Encoding.UTF8);
                var parsed = ParseAndEnforce(rawHooks, sourceName, canonicalRoot, pluginId);
                return new LoadedPluginHooks(safeHooksPath, rawHooks, parsed);
            }
        }

        return new LoadedPluginHooks(manifestPath, string.Empty, []);
    }

    private static HookDefinition EnsurePluginHookPrefix(string pluginId, HookDefinition hook)
    {
        var sourceName = $"plugin:{pluginId}";
        var prefix = $"{sourceName}.";
        var rawId = (hook.Id ?? string.Empty).Trim();

        string normalizedId;
        if (string.IsNullOrEmpty(rawId))
        {
            normalizedId = $"{prefix}{hook.Event.ToProtocolName().ToLowerInvariant()}";
        }
        else if (rawId.StartsWith("builtin.", StringComparison.OrdinalIgnoreCase))
        {
            normalizedId = $"{prefix}{rawId}";
        }
        else if (rawId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            normalizedId = string.Concat(prefix, rawId.AsSpan(prefix.Length));
        }
        else
        {
            normalizedId = $"{prefix}{rawId}";
        }

        return hook with
        {
            Id = normalizedId,
            Source = sourceName
        };
    }

    private static string ResolveSafePluginPath(string canonicalRoot, string relativePath, bool requireExists)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new UnauthorizedAccessException("Plugin relative path cannot be empty.");
        }

        if (relativePath.IndexOf('\0') >= 0)
        {
            throw new UnauthorizedAccessException("Plugin path contains invalid null byte.");
        }

        var trimmed = relativePath.Trim();
        if (trimmed.StartsWith('/') || trimmed.StartsWith('\\') ||
            Path.IsPathRooted(trimmed) || Path.IsPathFullyQualified(trimmed))
        {
            throw new UnauthorizedAccessException($"Plugin path '{relativePath}' must be a relative path inside plugin root.");
        }

        if (trimmed.Contains(':', StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException($"Plugin path '{relativePath}' must not contain drive or stream specifiers.");
        }

        while (trimmed.StartsWith("./", StringComparison.Ordinal) || trimmed.StartsWith(".\\", StringComparison.Ordinal))
        {
            trimmed = trimmed[2..];
        }

        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new UnauthorizedAccessException($"Plugin path '{relativePath}' is invalid.");
        }

        var segments = trimmed.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            throw new UnauthorizedAccessException($"Plugin path '{relativePath}' is invalid.");
        }

        foreach (var seg in segments)
        {
            if (seg is "." or "..")
            {
                throw new UnauthorizedAccessException($"Plugin path '{relativePath}' must not contain path traversal segments.");
            }
        }

        var current = canonicalRoot;
        foreach (var seg in segments)
        {
            var next = Path.GetFullPath(Path.Combine(current, seg));
            if (!PermissionGuard.IsInsideDirectory(canonicalRoot, next))
            {
                throw new UnauthorizedAccessException($"Plugin path '{relativePath}' escapes plugin root '{canonicalRoot}'.");
            }

            if (Directory.Exists(next))
            {
                var resolved = ResolveLinkIfReparsePoint(new DirectoryInfo(next));
                if (resolved is not null)
                {
                    if (!PermissionGuard.IsInsideDirectory(canonicalRoot, resolved))
                    {
                        throw new UnauthorizedAccessException(
                            $"Symlink or junction '{next}' resolves outside plugin root '{canonicalRoot}' to '{resolved}'.");
                    }

                    current = resolved;
                    continue;
                }
            }
            else if (File.Exists(next))
            {
                var resolved = ResolveLinkIfReparsePoint(new FileInfo(next));
                if (resolved is not null)
                {
                    if (!PermissionGuard.IsInsideDirectory(canonicalRoot, resolved))
                    {
                        throw new UnauthorizedAccessException(
                            $"Symlink '{next}' resolves outside plugin root '{canonicalRoot}' to '{resolved}'.");
                    }

                    current = resolved;
                    continue;
                }
            }
            else if (HasReparsePointAttribute(next))
            {
                throw new UnauthorizedAccessException($"Unresolvable symlink or reparse point detected at '{next}'.");
            }

            current = next;
        }

        if (!PermissionGuard.IsInsideDirectory(canonicalRoot, current))
        {
            throw new UnauthorizedAccessException($"Resolved plugin path '{current}' escapes plugin root '{canonicalRoot}'.");
        }

        if (requireExists && !File.Exists(current) && !Directory.Exists(current))
        {
            throw new FileNotFoundException($"Plugin path '{relativePath}' not found inside '{canonicalRoot}'.", current);
        }

        return current;
    }

    private static void ValidateDirectoryTreeInsideRoot(string canonicalRoot, string dirPath)
    {
        var stack = new Stack<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        stack.Push(dirPath);

        while (stack.Count > 0)
        {
            var currentDir = stack.Pop();
            var dirInfo = new DirectoryInfo(currentDir);
            var resolvedDir = ResolveLinkIfReparsePoint(dirInfo) ?? Path.GetFullPath(currentDir);

            if (!PermissionGuard.IsInsideDirectory(canonicalRoot, resolvedDir))
            {
                throw new UnauthorizedAccessException(
                    $"Directory '{currentDir}' resolves outside plugin root '{canonicalRoot}' to '{resolvedDir}'.");
            }

            if (!visited.Add(resolvedDir))
            {
                continue;
            }

            foreach (var subDir in Directory.EnumerateDirectories(resolvedDir))
            {
                var subInfo = new DirectoryInfo(subDir);
                var resolvedSub = ResolveLinkIfReparsePoint(subInfo);
                if (resolvedSub is not null && !PermissionGuard.IsInsideDirectory(canonicalRoot, resolvedSub))
                {
                    throw new UnauthorizedAccessException(
                        $"Symlink or junction '{subDir}' resolves outside plugin root '{canonicalRoot}' to '{resolvedSub}'.");
                }

                stack.Push(resolvedSub ?? subDir);
            }

            foreach (var file in Directory.EnumerateFiles(resolvedDir))
            {
                var fileInfo = new FileInfo(file);
                var resolvedFile = ResolveLinkIfReparsePoint(fileInfo);
                if (resolvedFile is not null && !PermissionGuard.IsInsideDirectory(canonicalRoot, resolvedFile))
                {
                    throw new UnauthorizedAccessException(
                        $"Symlink '{file}' resolves outside plugin root '{canonicalRoot}' to '{resolvedFile}'.");
                }
            }
        }
    }

    private static void SavePluginInlineSkill(SkillSaveRequest request, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        var skillFile = Path.Combine(targetDir, "SKILL.md");
        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.AppendLine($"name: {request.Name.Trim()}");
        sb.AppendLine($"description: {request.Description.Trim()}");
        sb.AppendLine("---");
        sb.AppendLine();
        sb.Append(request.Body ?? string.Empty);
        File.WriteAllText(skillFile, sb.ToString(), Utf8NoBom);
    }

    private static void CopyValidatedSkillDirectory(string canonicalPluginRoot, string sourceSkillDir, string targetSkillDir)
    {
        ValidateDirectoryTreeInsideRoot(canonicalPluginRoot, sourceSkillDir);

        if (Directory.Exists(targetSkillDir))
        {
            Directory.Delete(targetSkillDir, recursive: true);
        }

        Directory.CreateDirectory(targetSkillDir);

        foreach (var file in Directory.EnumerateFiles(sourceSkillDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourceSkillDir, file);
            var dest = Path.Combine(targetSkillDir, rel);
            var destDir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(destDir))
            {
                Directory.CreateDirectory(destDir);
            }
            File.Copy(file, dest, overwrite: true);
        }
    }

    private static string? ResolveLinkIfReparsePoint(FileSystemInfo fsi)
    {
        var isReparse = (fsi.Attributes & FileAttributes.ReparsePoint) != 0 || fsi.LinkTarget is not null;
        if (!isReparse)
        {
            return null;
        }

        try
        {
            var resolved = fsi.ResolveLinkTarget(returnFinalTarget: true);
            if (resolved is not null)
            {
                return StripDevicePrefix(Path.GetFullPath(resolved.FullName));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UnauthorizedAccessException($"Failed to resolve symlink/junction '{fsi.FullName}'.", ex);
        }

        if (!string.IsNullOrWhiteSpace(fsi.LinkTarget))
        {
            var rawTarget = StripDevicePrefix(fsi.LinkTarget);
            if (Path.IsPathRooted(rawTarget))
            {
                return Path.GetFullPath(rawTarget);
            }

            var parent = Path.GetDirectoryName(fsi.FullName) ?? string.Empty;
            return Path.GetFullPath(Path.Combine(parent, rawTarget));
        }

        if ((fsi.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new UnauthorizedAccessException($"Unresolvable reparse point at '{fsi.FullName}'.");
        }

        return null;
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

    private static string StripDevicePrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + path[@"\\?\UNC\".Length..];
        }

        if (path.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(@"\??\", StringComparison.OrdinalIgnoreCase))
        {
            return path[4..];
        }

        return path;
    }

    #endregion

    #region Helpers & Registry Persistence

    private static ExpertSaveRequest NormalizeExpertRequest(string pluginId, ExpertSaveRequest expert)
    {
        var id = string.IsNullOrWhiteSpace(expert.Id)
            ? $"plugin:{pluginId}:{SanitizeFolderName(expert.Name)}"
            : expert.Id.Trim();
        return expert with { Id = id };
    }

    private static McpSaveRequest ResolveMcpVariables(McpSaveRequest mcp, string canonicalPluginRoot)
    {
        static string? ReplaceRoot(string? value, string root)
            => value is null
                ? null
                : value.Replace("${PLUGIN_ROOT}", root, StringComparison.Ordinal)
                       .Replace("${CLAUDE_PLUGIN_ROOT}", root, StringComparison.Ordinal);

        var args = mcp.Args?.Select(a => ReplaceRoot(a, canonicalPluginRoot) ?? string.Empty).ToList();
        var env = mcp.Env?.ToDictionary(
            kv => kv.Key,
            kv => ReplaceRoot(kv.Value, canonicalPluginRoot) ?? string.Empty);
        var headers = mcp.Headers?.ToDictionary(
            kv => kv.Key,
            kv => ReplaceRoot(kv.Value, canonicalPluginRoot) ?? string.Empty);

        return mcp with
        {
            Command = ReplaceRoot(mcp.Command, canonicalPluginRoot),
            Args = args,
            Env = env,
            Url = ReplaceRoot(mcp.Url, canonicalPluginRoot),
            Headers = headers
        };
    }

    private static string ReadSkillNameFromSkillMd(string skillMdPath, string fallbackName)
    {
        var raw = File.ReadAllText(skillMdPath, Encoding.UTF8);
        var (fm, _) = ParseSimpleMarkdownFrontmatter(raw);
        return fm.TryGetValue("name", out var name) && !string.IsNullOrWhiteSpace(name)
            ? name.Trim()
            : fallbackName;
    }

    private static (Dictionary<string, string> Frontmatter, string Body) ParseSimpleMarkdownFrontmatter(string raw)
    {
        var fm = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (fm, string.Empty);
        }

        var normalized = raw.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!normalized.StartsWith("---\n", StringComparison.Ordinal))
        {
            return (fm, raw.Trim());
        }

        var endIdx = normalized.IndexOf("\n---\n", 4, StringComparison.Ordinal);
        if (endIdx < 0)
        {
            return (fm, raw.Trim());
        }

        var header = normalized[4..endIdx];
        var body = normalized[(endIdx + 5)..].Trim();

        foreach (var line in header.Split('\n'))
        {
            var colonIdx = line.IndexOf(':', StringComparison.Ordinal);
            if (colonIdx <= 0)
            {
                continue;
            }

            var key = line[..colonIdx].Trim();
            var val = line[(colonIdx + 1)..].Trim().Trim('"', '\'');
            if (!string.IsNullOrWhiteSpace(key))
            {
                fm[key] = val;
            }
        }

        return (fm, body);
    }

    private static string FirstNonEmptyLine(string text)
        => text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim().TrimStart('#', ' '))
            .FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? string.Empty;

    private static IReadOnlyList<string> ExtractCsvList(Dictionary<string, string> fm, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (fm.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw))
            {
                return raw.Trim('[', ']')
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(s => s.Trim('"', '\''))
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }

        return [];
    }

    private Dictionary<string, PersistedPluginEntry> LoadRegistryFromDisk()
    {
        if (!File.Exists(_registryPath))
        {
            return new Dictionary<string, PersistedPluginEntry>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            var raw = File.ReadAllText(_registryPath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return new Dictionary<string, PersistedPluginEntry>(StringComparer.OrdinalIgnoreCase);
            }

            var list = JsonSerializer.Deserialize<List<PersistedPluginEntry>>(raw, RpcJsonOptions.Default) ?? [];
            var dict = new Dictionary<string, PersistedPluginEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in list)
            {
                if (!string.IsNullOrWhiteSpace(item.Id))
                {
                    dict[item.Id] = item;
                }
            }
            return dict;
        }
        catch
        {
            return new Dictionary<string, PersistedPluginEntry>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void SaveRegistryLocked()
    {
        Directory.CreateDirectory(_pluginsRoot);
        var list = _entries.Values
            .OrderBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var json = JsonSerializer.Serialize(list, new JsonSerializerOptions(RpcJsonOptions.Default)
        {
            WriteIndented = true
        });
        File.WriteAllText(_registryPath, json, Utf8NoBom);
    }

    private void ValidateNoAssetCollisionsLocked(LoadedPluginBundle bundle, PersistedPluginEntry? existing)
    {
        if (BuiltInCapabilityPacks.FindById(bundle.Id) is not null)
        {
            throw new InvalidOperationException(
                $"Plugin ID '{bundle.Id}' conflicts with a built-in capability pack.");
        }

        var ownedExpertIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ownedExpertNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ownedSkillNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ownedSkillFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ownedMcpNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (existing is not null && existing.Enabled)
        {
            foreach (var id in existing.ProjectedExpertIds)
            {
                ownedExpertIds.Add(id);
                var live = _experts.GetExpert(id);
                if (live is not null && !string.IsNullOrWhiteSpace(live.Name))
                {
                    ownedExpertNames.Add(live.Name);
                }
            }

            foreach (var name in existing.ProjectedExpertNames)
            {
                ownedExpertNames.Add(name);
            }

            foreach (var s in existing.ProjectedSkillNames)
            {
                ownedSkillNames.Add(s);
            }

            foreach (var f in existing.ProjectedSkillFolders)
            {
                ownedSkillFolders.Add(f);
            }

            foreach (var m in existing.ProjectedMcpNames)
            {
                ownedMcpNames.Add(m);
            }
        }

        var builtInExperts = BuiltInCapabilityPacks.All.SelectMany(p => p.Experts).ToList();
        var builtInSkills = BuiltInCapabilityPacks.All.SelectMany(p => p.Skills).ToList();
        var builtInMcps = BuiltInCapabilityPacks.All.SelectMany(p => p.Mcps).ToList();

        var existingSkills = _skills.ListSkills();
        var canonicalSkillsRoot = Path.GetFullPath(_skills.SkillsRoot);
        foreach (var skill in bundle.Skills)
        {
            if (builtInSkills.Any(bs => string.Equals(bs.Name, skill.Name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    $"Plugin '{bundle.Id}' skill '{skill.Name}' collides with a built-in capability pack skill.");
            }

            if (existingSkills.Any(s => string.Equals(s.Name, skill.Name, StringComparison.OrdinalIgnoreCase)) &&
                !ownedSkillNames.Contains(skill.Name))
            {
                throw new InvalidOperationException(
                    $"Plugin '{bundle.Id}' skill '{skill.Name}' conflicts with an existing user or plugin skill.");
            }

            var targetFolder = SanitizeFolderName(skill.Name);
            var candidateDir = Path.Combine(canonicalSkillsRoot, targetFolder);
            if (Directory.Exists(candidateDir) && !ownedSkillFolders.Contains(targetFolder))
            {
                throw new InvalidOperationException(
                    $"Plugin '{bundle.Id}' skill folder '{targetFolder}' conflicts with an existing skill directory.");
            }
        }

        var existingMcps = _mcp.ListMcps();
        foreach (var mcp in bundle.Mcps)
        {
            var mcpName = mcp.Name.Trim();
            if (builtInMcps.Any(bm => string.Equals(bm.Name, mcpName, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    $"Plugin '{bundle.Id}' MCP server '{mcpName}' collides with a built-in capability pack MCP.");
            }

            if (existingMcps.Any(m => string.Equals(m.Name, mcpName, StringComparison.OrdinalIgnoreCase)) &&
                !ownedMcpNames.Contains(mcpName))
            {
                throw new InvalidOperationException(
                    $"Plugin '{bundle.Id}' MCP server '{mcpName}' conflicts with an existing user or plugin MCP server.");
            }
        }

        var existingExperts = _experts.ListExperts();
        foreach (var expert in bundle.Experts)
        {
            var normalized = NormalizeExpertRequest(bundle.Id, expert);
            if (builtInExperts.Any(be =>
                    (!string.IsNullOrWhiteSpace(be.Id) && string.Equals(be.Id, normalized.Id, StringComparison.OrdinalIgnoreCase)) ||
                    string.Equals(be.Name, normalized.Name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    $"Plugin '{bundle.Id}' expert '{normalized.Name}' collides with a built-in capability pack expert.");
            }

            if (existingExperts.Any(e =>
                    (string.Equals(e.Id, normalized.Id, StringComparison.OrdinalIgnoreCase) && !ownedExpertIds.Contains(e.Id)) ||
                    (string.Equals(e.Name, normalized.Name, StringComparison.OrdinalIgnoreCase) && !ownedExpertNames.Contains(e.Name))))
            {
                throw new InvalidOperationException(
                    $"Plugin '{bundle.Id}' expert '{normalized.Name}' conflicts with an existing user or plugin expert.");
            }
        }
    }

    private string CopyPluginToControlledSnapshot(string sourceCanonicalRoot, string pluginId)
    {
        Directory.CreateDirectory(_pluginsRoot);
        var snapshotDir = GetControlledSnapshotDir(pluginId);

        // If caller explicitly passed the exact existing snapshot directory, validate in place.
        if (string.Equals(
                Path.TrimEndingDirectorySeparator(sourceCanonicalRoot),
                Path.TrimEndingDirectorySeparator(snapshotDir),
                StringComparison.OrdinalIgnoreCase))
        {
            ValidateDirectoryTreeInsideRoot(sourceCanonicalRoot, sourceCanonicalRoot);
            return sourceCanonicalRoot;
        }

        ValidateDirectoryTreeInsideRoot(sourceCanonicalRoot, sourceCanonicalRoot);
        var stagingDir = Path.Combine(_pluginsRoot, $".staging-{Guid.NewGuid():N}");

        try
        {
            CopyValidatedPluginDirectoryTree(sourceCanonicalRoot, stagingDir);

            if (Directory.Exists(snapshotDir))
            {
                Directory.Delete(snapshotDir, recursive: true);
            }

            Directory.Move(stagingDir, snapshotDir);
            return SkillAssetPathGuard.CanonicalizeExistingPath(snapshotDir);
        }
        finally
        {
            if (Directory.Exists(stagingDir))
            {
                try
                {
                    Directory.Delete(stagingDir, recursive: true);
                }
                catch
                {
                    // Best-effort cleanup of staging directory.
                }
            }
        }
    }

    private string GetControlledSnapshotDir(string pluginId)
    {
        var safeFolder = IsSafeSnapshotFolderName(pluginId)
            ? pluginId.Trim()
            : SanitizeFolderName(pluginId);

        if (string.Equals(safeFolder, "registry.json", StringComparison.OrdinalIgnoreCase))
        {
            safeFolder = $"plugin-{SanitizeFolderName(pluginId)}";
        }

        var canonicalPluginsRoot = Path.GetFullPath(_pluginsRoot);
        var candidate = Path.GetFullPath(Path.Combine(canonicalPluginsRoot, safeFolder));
        if (!PermissionGuard.IsInsideDirectory(canonicalPluginsRoot, candidate) ||
            string.Equals(Path.TrimEndingDirectorySeparator(candidate), Path.TrimEndingDirectorySeparator(canonicalPluginsRoot), StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException($"Invalid plugin snapshot target path for '{pluginId}'.");
        }

        return candidate;
    }

    private void DeleteControlledSnapshotIfOwned(string installDir)
    {
        try
        {
            var canonicalPluginsRoot = Path.GetFullPath(_pluginsRoot);
            var candidate = Path.GetFullPath(installDir);
            if (PermissionGuard.IsInsideDirectory(canonicalPluginsRoot, candidate) &&
                !string.Equals(Path.TrimEndingDirectorySeparator(candidate), Path.TrimEndingDirectorySeparator(canonicalPluginsRoot), StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(candidate))
            {
                Directory.Delete(candidate, recursive: true);
            }
        }
        catch
        {
            // Best-effort snapshot cleanup.
        }
    }

    private static void CopyValidatedPluginDirectoryTree(string sourceCanonicalRoot, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        var stack = new Stack<(string SourceDir, string DestDir)>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        stack.Push((sourceCanonicalRoot, targetDir));

        while (stack.Count > 0)
        {
            var (currentSrc, currentDest) = stack.Pop();
            var resolvedSrc = ResolveLinkIfReparsePoint(new DirectoryInfo(currentSrc)) ?? Path.GetFullPath(currentSrc);
            if (!PermissionGuard.IsInsideDirectory(sourceCanonicalRoot, resolvedSrc))
            {
                throw new UnauthorizedAccessException(
                    $"Directory '{currentSrc}' resolves outside plugin root '{sourceCanonicalRoot}' to '{resolvedSrc}'.");
            }

            if (!visited.Add(resolvedSrc))
            {
                continue;
            }

            Directory.CreateDirectory(currentDest);

            foreach (var file in Directory.EnumerateFiles(resolvedSrc))
            {
                var fileInfo = new FileInfo(file);
                var resolvedFile = ResolveLinkIfReparsePoint(fileInfo) ?? Path.GetFullPath(file);
                if (!PermissionGuard.IsInsideDirectory(sourceCanonicalRoot, resolvedFile))
                {
                    throw new UnauthorizedAccessException(
                        $"Symlink '{file}' resolves outside plugin root '{sourceCanonicalRoot}' to '{resolvedFile}'.");
                }

                var destFile = Path.Combine(currentDest, Path.GetFileName(file));
                File.Copy(resolvedFile, destFile, overwrite: true);
            }

            foreach (var subDir in Directory.EnumerateDirectories(resolvedSrc))
            {
                var subInfo = new DirectoryInfo(subDir);
                var resolvedSub = ResolveLinkIfReparsePoint(subInfo);
                if (resolvedSub is not null && !PermissionGuard.IsInsideDirectory(sourceCanonicalRoot, resolvedSub))
                {
                    throw new UnauthorizedAccessException(
                        $"Symlink or junction '{subDir}' resolves outside plugin root '{sourceCanonicalRoot}' to '{resolvedSub}'.");
                }

                var nextDest = Path.Combine(currentDest, Path.GetFileName(subDir));
                stack.Push((resolvedSub ?? subDir, nextDest));
            }
        }
    }

    private static bool IsSafeSnapshotFolderName(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
        {
            return false;
        }

        var trimmed = pluginId.Trim();
        if (trimmed is "." or ".." || trimmed.Equals("registry.json", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return SafeSnapshotFolderRegex().IsMatch(trimmed);
    }

    private void PersistTrustRecord(string canonicalRoot, string targetFilePath, string sha256)
    {
        if (_trustVerifier is SqliteWorkspaceHooksTrustVerifier sqliteTrust)
        {
            sqliteTrust.Trust(canonicalRoot, targetFilePath, sha256);
        }
        else if (_trustVerifier is InMemoryWorkspaceHooksTrustStore memTrust)
        {
            memTrust.Trust(canonicalRoot, targetFilePath, sha256);
        }
    }

    private async Task<bool> IsMcpTrustedAsync(
        string canonicalRoot,
        string mcpSha256,
        PersistedPluginEntry? previousEntry,
        CancellationToken ct = default)
    {
        if (_trustVerifier is not null)
        {
            var decision = await _trustVerifier.VerifyAsync(
                new WorkspaceHooksTrustQuery(canonicalRoot, GetMcpTrustVirtualPath(canonicalRoot), mcpSha256, []),
                ct).ConfigureAwait(false);
            return decision.IsTrusted;
        }

        return previousEntry is not null &&
               previousEntry.McpTrusted &&
               string.Equals(previousEntry.TrustedMcpSha256, mcpSha256, StringComparison.OrdinalIgnoreCase);
    }

    private PluginMcpTrustEvaluationResult EvaluatePluginMcpTrust(PersistedPluginEntry entry)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(entry.InstallDir) || !Directory.Exists(entry.InstallDir))
            {
                return new PluginMcpTrustEvaluationResult(false, null);
            }

            var canonicalRoot = SkillAssetPathGuard.CanonicalizeExistingPath(entry.InstallDir);
            var (_, format, manifest) = LoadManifestFromRoot(canonicalRoot);
            var mcps = LoadMcpsFromManifest(canonicalRoot, format, manifest)
                .Select(m => ResolveMcpVariables(m, canonicalRoot))
                .ToList();

            if (mcps.Count == 0)
            {
                return new PluginMcpTrustEvaluationResult(false, null);
            }

            var mcpSha256 = ComputeMcpCanonicalSha256(mcps);
            var scopeTrusted = string.IsNullOrWhiteSpace(entry.WorkspaceScopeRoot) ||
                               CheckWorkspacePluginActivation(entry.WorkspaceScopeRoot).IsTrusted;
            var trusted = scopeTrusted &&
                          IsMcpTrustedAsync(canonicalRoot, mcpSha256, entry).GetAwaiter().GetResult();
            if (trusted)
            {
                return new PluginMcpTrustEvaluationResult(false, null);
            }

            var commandDescriptions = mcps.Select(m =>
            {
                if (!string.IsNullOrWhiteSpace(m.Command))
                {
                    var args = m.Args is { Count: > 0 } ? " " + string.Join(' ', m.Args) : string.Empty;
                    return $"{m.Name} ({m.Transport}: {m.Command}{args})";
                }

                return $"{m.Name} ({m.Transport}: {m.Url ?? "unknown"})";
            });

            var warning = $"Plugin '{entry.Id}' declares MCP server(s) quarantined with enabled=false until explicitly trusted: {string.Join("; ", commandDescriptions)} (SHA-256: {mcpSha256}).";
            return new PluginMcpTrustEvaluationResult(true, warning);
        }
        catch (Exception ex)
        {
            return new PluginMcpTrustEvaluationResult(
                true,
                $"Failed to verify MCP trust for plugin '{entry.Id}': {ex.Message}");
        }
    }

    private static string GetMcpTrustVirtualPath(string canonicalRoot)
        => Path.Combine(canonicalRoot, ".mcp.trust.json");

    private static string ComputeMcpCanonicalSha256(IReadOnlyList<McpSaveRequest> mcps)
    {
        var canonicalPayload = mcps
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .Select(m => new
            {
                name = m.Name.Trim(),
                transport = m.Transport,
                command = m.Command,
                args = m.Args ?? [],
                env = m.Env?.OrderBy(k => k.Key, StringComparer.Ordinal).ToDictionary(k => k.Key, k => k.Value),
                url = m.Url,
                headers = m.Headers?.OrderBy(k => k.Key, StringComparer.Ordinal).ToDictionary(k => k.Key, k => k.Value),
                enabled = m.Enabled
            })
            .ToList();

        var raw = JsonSerializer.Serialize(canonicalPayload, RpcJsonOptions.Default);
        return HooksConfigLoader.ComputeCanonicalSha256(raw);
    }

    private static string? ComputeCombinedTrustSha256(string? hooksSha256, string? mcpSha256)
    {
        if (hooksSha256 is null && mcpSha256 is null)
        {
            return null;
        }

        if (hooksSha256 is not null && mcpSha256 is null)
        {
            return hooksSha256;
        }

        if (hooksSha256 is null && mcpSha256 is not null)
        {
            return mcpSha256;
        }

        return CanonicalJsonSerializer.ComputeSha256HexFromText($"{hooksSha256}:{mcpSha256}");
    }

    private static string BuildHookTrustWarning(
        string pluginId,
        string hooksFilePath,
        string sha256,
        IReadOnlyList<HookDefinition> commandHooks,
        IReadOnlyList<HookDefinition> nonCommandHooks)
    {
        if (commandHooks.Count > 0)
        {
            var cmds = string.Join("; ", commandHooks.Select(h =>
            {
                var args = h.Args is { Count: > 0 } ? " " + string.Join(' ', h.Args) : string.Empty;
                return $"{h.Id}: {h.Command}{args}";
            }));
            return $"Plugin '{pluginId}' declares {commandHooks.Count} command hook(s) [{cmds}] in '{hooksFilePath}' (SHA-256: {sha256}) which require explicit trust.";
        }

        var permCount = nonCommandHooks.Count(h => h.Event == HookEvent.PermissionRequest);
        return $"Plugin '{pluginId}' declares {permCount} PermissionRequest hook(s) in '{hooksFilePath}' (SHA-256: {sha256}) which cannot approve permissions until explicitly trusted.";
    }

    private static string? CombineTrustWarnings(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(first))
        {
            return string.IsNullOrWhiteSpace(second) ? null : second;
        }

        if (string.IsNullOrWhiteSpace(second))
        {
            return first;
        }

        return $"{first}\n{second}";
    }

    internal static string SanitizeFolderName(string name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        var cleaned = InvalidSlugChars().Replace(trimmed.ToLowerInvariant(), "-").Trim('-');
        var hasNonAsciiOrEmpty = string.IsNullOrEmpty(cleaned) || trimmed.Any(c => c > 127);

        if (!hasNonAsciiOrEmpty)
        {
            return cleaned;
        }

        var hash = CanonicalJsonSerializer.ComputeSha256HexFromText(trimmed)[..8];
        return string.IsNullOrEmpty(cleaned) ? $"item-{hash}" : $"{cleaned}-{hash}";
    }

    [GeneratedRegex(@"[^a-z0-9\-_]+", RegexOptions.Compiled)]
    private static partial Regex InvalidSlugChars();

    [GeneratedRegex(@"^[a-zA-Z0-9._\-]+$", RegexOptions.Compiled)]
    private static partial Regex SafeSnapshotFolderRegex();

    #endregion

    private sealed record LoadedPluginSkill(
        string Name,
        string? SourceDirectory,
        SkillSaveRequest? InlineRequest);

    private sealed record LoadedPluginHooks(
        string HooksFilePath,
        string HashableRawContent,
        IReadOnlyList<HookDefinition> ParsedHooks);

    private sealed record LoadedPluginBundle(
        string CanonicalRoot,
        string ManifestPath,
        string Format,
        string Id,
        string Name,
        string Version,
        string Description,
        string Category,
        string Author,
        IReadOnlyList<ExpertSaveRequest> Experts,
        IReadOnlyList<LoadedPluginSkill> Skills,
        IReadOnlyList<McpSaveRequest> Mcps,
        IReadOnlyList<QuickCommandDto> QuickCommands,
        LoadedPluginHooks Hooks);

    private sealed record PluginHookEvaluationResult(
        IReadOnlyList<HookDefinition> ActiveHooks,
        IReadOnlyList<HookDefinition> UntrustedCommandHooks,
        bool HasCommandHooks,
        bool HooksTrusted,
        string? TrustWarning);

    private sealed record PluginMcpTrustEvaluationResult(
        bool HasPendingMcpTrust,
        string? TrustWarning);

    private sealed record PersistedPluginEntry
    {
        public string Id { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string Version { get; init; } = "1.0.0";
        public string Description { get; init; } = string.Empty;
        public string Category { get; init; } = string.Empty;
        public string Author { get; init; } = string.Empty;
        public bool Enabled { get; init; } = true;
        public bool IsBuiltIn { get; init; }
        public string? InstallDir { get; init; }
        public string Format { get; init; } = "workfunny";
        public List<string> ProjectedExpertIds { get; init; } = [];
        public List<string> ProjectedExpertNames { get; init; } = [];
        public List<string> ProjectedSkillNames { get; init; } = [];
        public List<string> ProjectedSkillFolders { get; init; } = [];
        public List<string> ProjectedMcpNames { get; init; } = [];
        public List<string> RequestedEnabledMcpNames { get; init; } = [];
        public List<string> QuickCommandIds { get; init; } = [];
        public string? TrustedHooksSha256 { get; init; }
        public string? TrustedMcpSha256 { get; init; }
        public bool McpTrusted { get; init; }
        public string? WorkspaceScopeRoot { get; init; }
        public DateTimeOffset InstalledAt { get; init; } = DateTimeOffset.UtcNow;
    }
}
