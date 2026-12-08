using WorkFunny.Contracts.Dto;

namespace WorkFunny.Engine.Agent;

public static class SubagentPresets
{
    public const string ExploreId = "explore";
    public const string DocAnalystId = "doc-analyst";
    public const string PlannerId = "planner";
    public const string ExecutorId = "executor";

    private static readonly IReadOnlyList<string> ReadOnlyCodeTools =
    [
        "list_dir",
        "find_files",
        "read_file",
        "rg_search",
        "code_outline",
        "find_symbol",
        "search_knowledge",
        "search_memory",
        "load_skill"
    ];

    private static readonly IReadOnlyList<string> ReadOnlyDocTools =
    [
        "list_dir",
        "find_files",
        "read_file",
        "rg_search",
        "office_read",
        "ocr_recognize",
        "search_knowledge",
        "search_memory",
        "load_skill"
    ];

    private static readonly IReadOnlyList<string> ReadOnlyPlannerTools =
    [
        "list_dir",
        "find_files",
        "read_file",
        "rg_search",
        "code_outline",
        "find_symbol",
        "office_read",
        "ocr_recognize",
        "web_fetch",
        "search_knowledge",
        "search_memory",
        "load_skill"
    ];

    private static readonly IReadOnlyList<string> ReadOnlyDisallowedTools =
    [
        "write_file",
        "edit_file",
        "multi_edit_file",
        "run_command",
        "office_write",
        "office_update_excel",
        "spawn_subagent",
        "update_plan",
        "save_memory"
    ];

    public static SubagentPresetDto Explore { get; } = new(
        Name: ExploreId,
        ModelTier: ModelTiers.Fast,
        WorkspaceScope: "readonly",
        MaxSteps: 10,
        AllowedTools: ReadOnlyCodeTools,
        DisallowedTools: ReadOnlyDisallowedTools,
        SupportsOutputSchema: false,
        Description: "Fast read-only workspace exploration and code discovery.");

    public static SubagentPresetDto DocAnalyst { get; } = new(
        Name: DocAnalystId,
        ModelTier: ModelTiers.Fast,
        WorkspaceScope: "readonly",
        MaxSteps: 8,
        AllowedTools: ReadOnlyDocTools,
        DisallowedTools: ReadOnlyDisallowedTools,
        SupportsOutputSchema: true,
        Description: "Fast read-only Office/PDF/OCR document analysis with optional structured schema output.");

    public static SubagentPresetDto Planner { get; } = new(
        Name: PlannerId,
        ModelTier: ModelTiers.Balanced,
        WorkspaceScope: "readonly",
        MaxSteps: 12,
        AllowedTools: ReadOnlyPlannerTools,
        DisallowedTools: ReadOnlyDisallowedTools,
        SupportsOutputSchema: false,
        Description: "Balanced read-only architecture and task-graph planning specialist.");

    public static SubagentPresetDto Executor { get; } = new(
        Name: ExecutorId,
        ModelTier: ModelTiers.Inherit,
        WorkspaceScope: "write",
        MaxSteps: 20,
        AllowedTools: null,
        DisallowedTools: ["spawn_subagent"],
        SupportsOutputSchema: false,
        Description: "Implementation subagent inheriting the parent model within parent permission boundaries.");

    public static IReadOnlyList<SubagentPresetDto> All { get; } =
    [
        Explore,
        DocAnalyst,
        Planner,
        Executor
    ];

    public static SubagentPresetDto? Resolve(string? nameOrRole)
        => TryResolve(nameOrRole, out var preset) ? preset : null;

    public static bool TryResolve(string? nameOrRole, out SubagentPresetDto? preset)
    {
        if (string.IsNullOrWhiteSpace(nameOrRole))
        {
            preset = null;
            return false;
        }

        switch (nameOrRole.Trim().ToLowerInvariant())
        {
            case ExploreId:
                preset = Explore;
                return true;
            case DocAnalystId:
            case "doc_analyst":
            case "docanalyst":
                preset = DocAnalyst;
                return true;
            case PlannerId:
                preset = Planner;
                return true;
            case ExecutorId:
                preset = Executor;
                return true;
            default:
                preset = null;
                return false;
        }
    }
}

public sealed record SubagentModelSelection(
    string ModelId,
    string Tier,
    double CreditMultiplier,
    bool UsedFallback,
    string Reason);

public sealed record SubagentRoutingPlan(
    string ModelId,
    string Tier,
    double CreditMultiplier,
    string WorkspaceScope,
    int MaxSteps,
    IReadOnlyList<string>? AllowedTools,
    IReadOnlyList<string>? DisallowedTools,
    bool SupportsOutputSchema,
    bool UsedFallback,
    string? PresetName = null);

/// <summary>
/// Routes subagents to cost/capability-appropriate models with a 10-minute catalog cache.
/// </summary>
public sealed class SubagentModelRouter
{
    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromMinutes(10);

    private sealed record CatalogCacheSnapshot(
        IReadOnlyList<ModelInfoDto> Catalog,
        DateTimeOffset CachedAt);

    private readonly Func<CancellationToken, Task<IReadOnlyList<ModelInfoDto>>>? _catalogFetcher;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _cacheTtl;
    private readonly SemaphoreSlim _cacheLock = new(1, 1);

    private volatile CatalogCacheSnapshot? _cacheSnapshot;

    public SubagentModelRouter(
        Func<CancellationToken, Task<IReadOnlyList<ModelInfoDto>>>? catalogFetcher = null,
        TimeProvider? timeProvider = null,
        TimeSpan? cacheTtl = null)
    {
        _catalogFetcher = catalogFetcher;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _cacheTtl = cacheTtl is { } ttl && ttl > TimeSpan.Zero ? ttl : DefaultCacheTtl;
    }

    public void InvalidateCache()
    {
        _cacheLock.Wait();
        try
        {
            _cacheSnapshot = null;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    public async Task<IReadOnlyList<ModelInfoDto>> GetCatalogAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        if (_catalogFetcher is null)
        {
            return Array.Empty<ModelInfoDto>();
        }

        var now = _timeProvider.GetUtcNow();
        var snapshot = _cacheSnapshot;
        if (!forceRefresh && snapshot is not null && (now - snapshot.CachedAt) < _cacheTtl)
        {
            return snapshot.Catalog;
        }

        await _cacheLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            now = _timeProvider.GetUtcNow();
            snapshot = _cacheSnapshot;
            if (!forceRefresh && snapshot is not null && (now - snapshot.CachedAt) < _cacheTtl)
            {
                return snapshot.Catalog;
            }

            try
            {
                var fetched = await _catalogFetcher(ct).ConfigureAwait(false);
                var normalized = (fetched?.Where(m => !string.IsNullOrWhiteSpace(m.Id)).ToList()
                    ?? new List<ModelInfoDto>()).AsReadOnly();
                _cacheSnapshot = new CatalogCacheSnapshot(normalized, _timeProvider.GetUtcNow());
                return normalized;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return Array.Empty<ModelInfoDto>();
            }
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    public async Task<double> GetMultiplierForModelAsync(string? modelId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return 1.0;
        }

        var catalog = await GetCatalogAsync(ct: ct).ConfigureAwait(false);
        var match = catalog.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase));
        if (match is not null && match.CreditMultiplier > 0)
        {
            return (double)match.CreditMultiplier;
        }

        return 1.0;
    }

    public async Task<SubagentModelSelection> SelectModelAsync(
        string? tier,
        string parentModelId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(parentModelId))
        {
            throw new ArgumentException("Parent model ID is required.", nameof(parentModelId));
        }

        var normalizedTier = ModelTiers.Normalize(tier);
        if (normalizedTier == ModelTiers.Inherit)
        {
            var cached = _cacheSnapshot?.Catalog;
            var parentMult = cached?.FirstOrDefault(m => string.Equals(m.Id, parentModelId, StringComparison.OrdinalIgnoreCase))?.CreditMultiplier;
            var mult = parentMult is > 0 ? (double)parentMult.Value : 1.0;
            return new SubagentModelSelection(parentModelId, ModelTiers.Inherit, mult, UsedFallback: false, "inherit_parent");
        }

        var catalog = await GetCatalogAsync(ct: ct).ConfigureAwait(false);
        var accessible = catalog
            .Where(m => m.Accessible && !string.IsNullOrWhiteSpace(m.Id))
            .OrderBy(ComputeEffectiveCostScore)
            .ThenBy(GetFastTierPreferenceRank)
            .ThenBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (accessible.Count == 0)
        {
            return new SubagentModelSelection(parentModelId, normalizedTier, 1.0, UsedFallback: true, "no_accessible_catalog_model");
        }

        ModelInfoDto selected = normalizedTier switch
        {
            ModelTiers.Fast => accessible[0],
            ModelTiers.Strong => accessible
                .OrderByDescending(ComputeEffectiveCostScore)
                .ThenBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
                .First(),
            ModelTiers.Balanced => SelectBalancedModel(accessible, parentModelId),
            _ => accessible[0]
        };

        var multiplier = selected.CreditMultiplier > 0 ? (double)selected.CreditMultiplier : 1.0;
        return new SubagentModelSelection(selected.Id, normalizedTier, multiplier, UsedFallback: false, $"tier_{normalizedTier}");
    }

    public async Task<SubagentRoutingPlan> ResolvePresetRoutingAsync(
        string? presetNameOrRole,
        string parentModelId,
        string? requestedTierOverride = null,
        string? requestedScope = null,
        int? requestedMaxSteps = null,
        IReadOnlyList<string>? requestedAllowedTools = null,
        bool isReadOnlyWorkMode = false,
        CancellationToken ct = default)
    {
        var preset = SubagentPresets.Resolve(presetNameOrRole);
        var effectiveTier = !string.IsNullOrWhiteSpace(requestedTierOverride)
            ? ModelTiers.Normalize(requestedTierOverride)
            : (preset?.ModelTier ?? ModelTiers.Inherit);

        if (isReadOnlyWorkMode && effectiveTier == ModelTiers.Strong)
        {
            effectiveTier = ModelTiers.Fast;
        }

        var selection = await SelectModelAsync(effectiveTier, parentModelId, ct).ConfigureAwait(false);

        var baseScope = preset?.WorkspaceScope ?? "readonly";
        var effectiveScope = isReadOnlyWorkMode || (preset is not null && string.Equals(baseScope, "readonly", StringComparison.OrdinalIgnoreCase))
            ? "readonly"
            : (!string.IsNullOrWhiteSpace(requestedScope) ? requestedScope.Trim().ToLowerInvariant() : baseScope);

        var effectiveMaxSteps = requestedMaxSteps is > 0
            ? requestedMaxSteps.Value
            : (preset?.MaxSteps ?? 15);

        IReadOnlyList<string>? effectiveAllowed;
        if (preset?.AllowedTools is not null && requestedAllowedTools is not null)
        {
            var requestedSet = new HashSet<string>(requestedAllowedTools.Where(t => !string.IsNullOrWhiteSpace(t)), StringComparer.OrdinalIgnoreCase);
            effectiveAllowed = preset.AllowedTools
                .Where(t => requestedSet.Contains(t))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        else if (requestedAllowedTools is not null)
        {
            effectiveAllowed = requestedAllowedTools.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        else
        {
            effectiveAllowed = preset?.AllowedTools;
        }

        var disallowed = preset?.DisallowedTools ?? ["spawn_subagent"];

        return new SubagentRoutingPlan(
            ModelId: selection.ModelId,
            Tier: selection.Tier,
            CreditMultiplier: selection.CreditMultiplier,
            WorkspaceScope: effectiveScope,
            MaxSteps: effectiveMaxSteps,
            AllowedTools: effectiveAllowed,
            DisallowedTools: disallowed,
            SupportsOutputSchema: preset?.SupportsOutputSchema ?? false,
            UsedFallback: selection.UsedFallback,
            PresetName: preset?.Name);
    }

    /// <summary>
    /// Computes the effective per-1k unit cost score for tier ranking.
    /// Uses real input/output credit rates when provided (since modern catalogs keep CreditMultiplier=1.0),
    /// and falls back to CreditMultiplier for legacy catalogs.
    /// </summary>
    internal static decimal ComputeEffectiveCostScore(ModelInfoDto model)
    {
        var mult = model.CreditMultiplier > 0 ? model.CreditMultiplier : 1.0m;
        if (model.InputCreditsPer1k is >= 0 && model.OutputCreditsPer1k is >= 0)
        {
            return (model.InputCreditsPer1k.Value + (model.OutputCreditsPer1k.Value * 2m)) * mult;
        }

        return mult;
    }

    private static int GetFastTierPreferenceRank(ModelInfoDto model)
    {
        var id = model.Id.ToLowerInvariant();
        if (id.Contains("legal", StringComparison.Ordinal) ||
            id.Contains("opus", StringComparison.Ordinal) ||
            id.Contains("xhigh", StringComparison.Ordinal) ||
            id.EndsWith("-high", StringComparison.Ordinal))
        {
            return 2;
        }

        if (id.Contains("flash", StringComparison.Ordinal) ||
            id.Contains("mini", StringComparison.Ordinal) ||
            id.Contains("haiku", StringComparison.Ordinal) ||
            id.EndsWith("-low", StringComparison.Ordinal))
        {
            return 0;
        }

        return 1;
    }

    private static ModelInfoDto SelectBalancedModel(IReadOnlyList<ModelInfoDto> sortedAscending, string parentModelId)
    {
        if (sortedAscending.Count == 1)
        {
            return sortedAscending[0];
        }

        var count = sortedAscending.Count;
        decimal medianCost = count % 2 == 1
            ? ComputeEffectiveCostScore(sortedAscending[count / 2])
            : (ComputeEffectiveCostScore(sortedAscending[(count / 2) - 1]) + ComputeEffectiveCostScore(sortedAscending[count / 2])) / 2m;

        var parentModel = sortedAscending.FirstOrDefault(m =>
            string.Equals(m.Id, parentModelId, StringComparison.OrdinalIgnoreCase));

        return sortedAscending
            .Select((model, index) => new
            {
                Model = model,
                Index = index,
                Distance = Math.Abs(ComputeEffectiveCostScore(model) - medianCost),
                IsParent = parentModel is not null && string.Equals(model.Id, parentModel.Id, StringComparison.OrdinalIgnoreCase)
            })
            .OrderBy(x => x.Distance)
            .ThenByDescending(x => x.IsParent)
            .ThenBy(x => Math.Abs(x.Index - ((count - 1) / 2.0)))
            .ThenBy(x => x.Model.Id, StringComparer.OrdinalIgnoreCase)
            .First()
            .Model;
    }
}
