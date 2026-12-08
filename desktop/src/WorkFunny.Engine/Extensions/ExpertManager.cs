using System.Reflection;
using System.Text.Json;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Storage;

namespace WorkFunny.Engine.Extensions;

/// <summary>
/// Manages custom SQLite Expert presets and the built-in 100+ industry Expert seed library.
/// </summary>
public sealed class ExpertManager
{
    private static readonly Lazy<IReadOnlyList<ExpertSeedDto>> BuiltInSeeds = new(LoadEmbeddedSeeds);
    private readonly AppDatabase _db;
    private readonly SkillLoader? _skills;
    private readonly CustomAgentLoader _customAgents;

    public ExpertManager(AppDatabase db, SkillLoader? skills = null, CustomAgentLoader? customAgents = null)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _skills = skills;
        _customAgents = customAgents ?? new CustomAgentLoader();
    }

    public IReadOnlyList<CustomAgentDto> ListCustomAgents(string? workspaceRoot = null)
        => _customAgents.LoadAll(workspaceRoot);

    public CustomAgentDto? ResolveCustomAgent(string? idOrName, string? workspaceRoot = null)
        => _customAgents.Resolve(idOrName, workspaceRoot);

    public CustomAgentDto SaveCustomAgent(CustomAgentSaveRequest request, string? activeWorkspaceRoot = null)
        => _customAgents.Save(request, activeWorkspaceRoot);

    public bool DeleteCustomAgent(CustomAgentDeleteRequest request, string? activeWorkspaceRoot = null)
        => _customAgents.Delete(request.Id, request.Scope, request.WorkspaceRoot ?? activeWorkspaceRoot);

    public IReadOnlyList<ExpertDto> ListExperts() => _db.ListExperts();

    public ExpertDto? GetExpert(string id) => _db.GetExpert(id);

    public ExpertDto SaveExpert(ExpertSaveRequest request) => _db.UpsertExpert(request);

    public bool DeleteExpert(string id) => _db.DeleteExpert(id);

    public IReadOnlyList<ExpertSeedDto> ListSeedExperts(string? category = null, string? query = null)
    {
        IEnumerable<ExpertSeedDto> seq = BuiltInSeeds.Value;
        if (!string.IsNullOrWhiteSpace(category) && !string.Equals(category, "all", StringComparison.OrdinalIgnoreCase))
        {
            var cat = category.Trim();
            seq = seq.Where(x => string.Equals(x.Category, cat, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            var q = query.Trim();
            seq = seq.Where(x =>
                x.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                x.Description.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                x.Category.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                (x.Tags?.Any(t => t.Contains(q, StringComparison.OrdinalIgnoreCase)) ?? false));
        }

        return seq.ToList();
    }

    public IReadOnlyList<string> GetSeedCategories()
        => BuiltInSeeds.Value.Select(x => x.Category).Distinct(StringComparer.Ordinal).ToList();

    public ExpertSeedDto? GetSeedExpert(string id)
        => BuiltInSeeds.Value.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));

    public ExpertDto InstallSeedExpert(string seedId, bool cloneForEdit = false)
    {
        var seed = GetSeedExpert(seedId)
            ?? throw new KeyNotFoundException($"Seed expert '{seedId}' not found.");

        EnsureRecommendedSkillsInstalled(seed.RecommendedSkills);

        var targetId = cloneForEdit ? null : seed.Id;
        var name = cloneForEdit ? $"{seed.Name}（自定义副本）" : seed.Name;
        return _db.UpsertExpert(new ExpertSaveRequest(
            targetId,
            name,
            seed.Description,
            seed.SystemPrompt,
            EnabledSkills: seed.RecommendedSkills ?? [],
            EnabledMcps: []));
    }

    public void EnsureSeedSkillsInstalled(ExpertSeedDto seed)
    {
        ArgumentNullException.ThrowIfNull(seed);
        EnsureRecommendedSkillsInstalled(seed.RecommendedSkills);
    }

    public static string ComposeSeedSystemPrompt(ExpertSeedDto seed)
    {
        ArgumentNullException.ThrowIfNull(seed);
        var validSkills = seed.RecommendedSkills?
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .ToArray();
        if (validSkills is not { Length: > 0 })
        {
            return seed.SystemPrompt;
        }

        var calls = string.Join("、", validSkills.Select(s => $"load_skill(\"{s}\")"));
        return $"{seed.SystemPrompt}\n\n【专家关联技能】已就绪推荐技能：{calls}；遇到匹配工作流时优先按需加载遵循。";
    }

    private void EnsureRecommendedSkillsInstalled(IReadOnlyList<string>? recommendedSkills)
    {
        if (_skills is null || recommendedSkills is not { Count: > 0 })
        {
            return;
        }

        var installed = new HashSet<string>(
            _skills.ListSkills().Select(s => s.Name),
            StringComparer.OrdinalIgnoreCase);

        foreach (var skillName in recommendedSkills)
        {
            if (string.IsNullOrWhiteSpace(skillName))
            {
                continue;
            }

            var trimmed = skillName.Trim();
            if (installed.Contains(trimmed))
            {
                continue;
            }

            var catalogItem = MarketplaceService.BuiltInCatalog.FirstOrDefault(item =>
                string.Equals(item.Kind, "skill", StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(item.Name, trimmed, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(item.Id, trimmed, StringComparison.OrdinalIgnoreCase)));

            var req = catalogItem is not null
                ? JsonSerializer.Deserialize<SkillSaveRequest>(catalogItem.PayloadJson, RpcJsonOptions.Default)
                : BuiltInCapabilityPacks.FindBuiltInSkill(trimmed);

            if (req is null || string.IsNullOrWhiteSpace(req.Name))
            {
                continue;
            }

            if (installed.Contains(req.Name.Trim()))
            {
                continue;
            }

            _skills.SaveSkill(req);
            installed.Add(req.Name.Trim());
        }
    }

    public static string ComposeCustomAgentSystemPrompt(CustomAgentDto agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(agent.SystemPrompt))
        {
            parts.Add(agent.SystemPrompt.Trim());
        }
        else if (!string.IsNullOrWhiteSpace(agent.Description))
        {
            parts.Add($"You are '{agent.Name}': {agent.Description.Trim()}");
        }

        if (agent.AllowedPaths is { Count: > 0 })
        {
            parts.Add($"[Agent Path Scope]\nYou are strictly restricted to these paths: {string.Join(", ", agent.AllowedPaths)}.");
        }

        if (agent.Bash is not null)
        {
            var bashNotes = new List<string>();
            if (agent.Bash.Allow is { Count: > 0 })
            {
                bashNotes.Add($"allow=[{string.Join(", ", agent.Bash.Allow)}]");
            }
            if (agent.Bash.Ask is { Count: > 0 })
            {
                bashNotes.Add($"ask=[{string.Join(", ", agent.Bash.Ask)}]");
            }
            if (agent.Bash.Deny is { Count: > 0 })
            {
                bashNotes.Add($"deny=[{string.Join(", ", agent.Bash.Deny)}]");
            }
            if (!string.IsNullOrWhiteSpace(agent.Bash.DefaultAction))
            {
                bashNotes.Add($"defaultAction={agent.Bash.DefaultAction}");
            }
            if (bashNotes.Count > 0)
            {
                parts.Add($"[Agent Bash Policy]\n{string.Join("; ", bashNotes)}");
            }
        }

        return string.Join("\n\n", parts);
    }

    private static IReadOnlyList<ExpertSeedDto> LoadEmbeddedSeeds()
    {
        var asm = Assembly.GetExecutingAssembly();
        var resName = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("experts-seed.json", StringComparison.OrdinalIgnoreCase));
        if (resName is null)
        {
            return [];
        }

        using var stream = asm.GetManifestResourceStream(resName);
        if (stream is null)
        {
            return [];
        }

        return JsonSerializer.Deserialize<List<ExpertSeedDto>>(stream, RpcJsonOptions.Default) ?? [];
    }
}
