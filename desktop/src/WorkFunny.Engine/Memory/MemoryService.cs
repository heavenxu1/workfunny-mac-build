using System.Text;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Context;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Storage;

namespace WorkFunny.Engine.Memory;

public static class CanonicalMemoryCategories
{
    public const string UserProfile = "user_profile";
    public const string FeedbackRule = "feedback_rule";
    public const string ProjectContext = "project_context";
    public const string EntityReference = "entity_reference";

    public static bool IsCanonical(string? category)
        => category is UserProfile or FeedbackRule or ProjectContext or EntityReference;
}

public static class MemoryScopes
{
    public const string Global = "global";
    public const string Workspace = "workspace";
}

public static class MemoryStatuses
{
    public const string Active = "active";
    public const string Superseded = "superseded";
    public const string Archived = "archived";
}

public sealed record MemoryEvolutionRecord(
    string Id,
    string Category,
    string Scope,
    string Status,
    string SubjectKey,
    string Title,
    string Content,
    double Confidence,
    string? WorkspaceId,
    string? SupersededBy,
    string? EffectiveDate,
    string? EvidenceJson,
    int HitCount,
    DateTimeOffset? LastHitAt,
    string SearchTokens,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record WeightedMemoryHit(
    MemoryEvolutionRecord Memory,
    double Score,
    double CategoryWeight)
{
    public MemoryDto ToDto() => new(
        Memory.Id,
        Memory.Category,
        Memory.Content,
        Memory.WorkspaceId,
        Memory.CreatedAt,
        Memory.UpdatedAt);
}

public interface IMemoryEvolutionStore
{
    IReadOnlyList<MemoryEvolutionRecord> ListAll(string? workspaceId = null, string? status = null);
    MemoryEvolutionRecord? GetById(string id);
    MemoryEvolutionRecord? FindActiveBySubjectKey(string subjectKey, string scope, string? workspaceId);
    MemoryEvolutionRecord Upsert(MemoryEvolutionRecord record);
    bool MarkSuperseded(string oldId, string newId, DateTimeOffset updatedAt);
    bool MarkArchived(string id, DateTimeOffset updatedAt);
    void RecordHit(string id, DateTimeOffset hitAt);
    bool Delete(string id);
}

public sealed class InMemoryMemoryEvolutionStore : IMemoryEvolutionStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, MemoryEvolutionRecord> _records = new(StringComparer.Ordinal);

    public IReadOnlyList<MemoryEvolutionRecord> ListAll(string? workspaceId = null, string? status = null)
    {
        lock (_gate)
        {
            return _records.Values
                .Where(r => string.IsNullOrWhiteSpace(status) || string.Equals(r.Status, status, StringComparison.OrdinalIgnoreCase))
                .Where(r => string.IsNullOrWhiteSpace(workspaceId)
                         || string.Equals(r.Scope, MemoryScopes.Global, StringComparison.OrdinalIgnoreCase)
                         || string.IsNullOrWhiteSpace(r.WorkspaceId)
                         || string.Equals(r.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(r => r.UpdatedAt)
                .ThenBy(r => r.Id, StringComparer.Ordinal)
                .ToList();
        }
    }

    public MemoryEvolutionRecord? GetById(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        lock (_gate)
        {
            return _records.TryGetValue(id.Trim(), out var record) ? record : null;
        }
    }

    public MemoryEvolutionRecord? FindActiveBySubjectKey(string subjectKey, string scope, string? workspaceId)
    {
        if (string.IsNullOrWhiteSpace(subjectKey))
        {
            return null;
        }

        var normalizedKey = subjectKey.Trim();
        lock (_gate)
        {
            return _records.Values
                .Where(r => string.Equals(r.Status, MemoryStatuses.Active, StringComparison.OrdinalIgnoreCase))
                .Where(r => string.Equals(r.SubjectKey, normalizedKey, StringComparison.OrdinalIgnoreCase))
                .Where(r => string.Equals(r.Scope, scope, StringComparison.OrdinalIgnoreCase))
                .Where(r => string.Equals(scope, MemoryScopes.Global, StringComparison.OrdinalIgnoreCase)
                         || string.Equals(r.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(r => r.UpdatedAt)
                .FirstOrDefault();
        }
    }

    public MemoryEvolutionRecord Upsert(MemoryEvolutionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (_gate)
        {
            _records[record.Id] = record;
            return record;
        }
    }

    public bool MarkSuperseded(string oldId, string newId, DateTimeOffset updatedAt)
    {
        if (string.IsNullOrWhiteSpace(oldId) || string.IsNullOrWhiteSpace(newId))
        {
            return false;
        }

        lock (_gate)
        {
            if (!_records.TryGetValue(oldId.Trim(), out var existing))
            {
                return false;
            }

            _records[existing.Id] = existing with
            {
                Status = MemoryStatuses.Superseded,
                SupersededBy = newId.Trim(),
                UpdatedAt = updatedAt
            };
            return true;
        }
    }

    public bool MarkArchived(string id, DateTimeOffset updatedAt)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        lock (_gate)
        {
            if (!_records.TryGetValue(id.Trim(), out var existing))
            {
                return false;
            }

            _records[existing.Id] = existing with
            {
                Status = MemoryStatuses.Archived,
                UpdatedAt = updatedAt
            };
            return true;
        }
    }

    public void RecordHit(string id, DateTimeOffset hitAt)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        lock (_gate)
        {
            if (_records.TryGetValue(id.Trim(), out var existing))
            {
                _records[existing.Id] = existing with
                {
                    HitCount = existing.HitCount + 1,
                    LastHitAt = hitAt
                };
            }
        }
    }

    public bool Delete(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        lock (_gate)
        {
            return _records.Remove(id.Trim());
        }
    }
}

/// <summary>
/// Cross-session long-term memory service supporting canonical categories
/// (user_profile, feedback_rule, project_context, entity_reference), dual global/workspace scopes,
/// 3.0x feedback_rule retrieval weighting, and evolution audit trails.
/// </summary>
public sealed class MemoryService
{
    public const double FeedbackRuleWeight = 3.0;
    public const double DefaultCategoryWeight = 1.0;

    private readonly AppDatabase _db;
    private readonly IMemoryEvolutionStore _evolutionStore;

    public MemoryService(AppDatabase db, IMemoryEvolutionStore? evolutionStore = null)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _evolutionStore = evolutionStore ?? new InMemoryMemoryEvolutionStore();
    }

    internal IMemoryEvolutionStore EvolutionStore => _evolutionStore;

    public static string NormalizeCategory(string? category)
    {
        if (string.IsNullOrWhiteSpace(category))
        {
            return CanonicalMemoryCategories.EntityReference;
        }

        return category.Trim().ToLowerInvariant() switch
        {
            "user_profile" or "preference" => CanonicalMemoryCategories.UserProfile,
            "feedback_rule" or "feedback" or "rule" => CanonicalMemoryCategories.FeedbackRule,
            "project_context" or "project" => CanonicalMemoryCategories.ProjectContext,
            "entity_reference" or "fact" => CanonicalMemoryCategories.EntityReference,
            _ => CanonicalMemoryCategories.EntityReference
        };
    }

    public static string ToLegacyCategory(string? category)
    {
        return NormalizeCategory(category) switch
        {
            CanonicalMemoryCategories.UserProfile => MemoryCategories.Preference,
            CanonicalMemoryCategories.FeedbackRule => MemoryCategories.Preference,
            CanonicalMemoryCategories.ProjectContext => MemoryCategories.Project,
            _ => MemoryCategories.Fact
        };
    }

    public static string ResolveScope(string? scope, string? workspaceId)
    {
        if (!string.IsNullOrWhiteSpace(scope))
        {
            var normalized = scope.Trim().ToLowerInvariant();
            if (normalized is MemoryScopes.Global or MemoryScopes.Workspace)
            {
                return normalized == MemoryScopes.Workspace && string.IsNullOrWhiteSpace(workspaceId)
                    ? MemoryScopes.Global
                    : normalized;
            }
        }

        return string.IsNullOrWhiteSpace(workspaceId) ? MemoryScopes.Global : MemoryScopes.Workspace;
    }

    public IReadOnlyList<MemoryDto> List(string? workspaceId = null, int limit = 50)
        => _db.ListMemories(workspaceId, limit);

    public MemoryDto Save(MemorySaveRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Content))
        {
            throw new ArgumentException("Memory content is required.", nameof(request));
        }

        if (MemoryExtractionWorker.ContainsSensitiveData(request.Content, out var sensitiveReason))
        {
            throw new ArgumentException(
                $"Memory content rejected because it contains sensitive data ({sensitiveReason}).",
                nameof(request));
        }

        var canonicalCategory = NormalizeCategory(request.Category);
        var dbCategory = MemoryCategories.IsValid(request.Category)
            ? request.Category
            : ToLegacyCategory(canonicalCategory);

        var saved = _db.SaveMemory(new MemorySaveRequest(
            request.Id,
            dbCategory,
            request.Content,
            request.WorkspaceId));

        var scope = ResolveScope(null, saved.WorkspaceId);
        var existing = _evolutionStore.GetById(saved.Id);
        var tokens = BuildSearchTokens(existing?.Title ?? string.Empty, saved.Content, existing?.SubjectKey ?? string.Empty);

        var record = new MemoryEvolutionRecord(
            Id: saved.Id,
            Category: canonicalCategory,
            Scope: scope,
            Status: MemoryStatuses.Active,
            SubjectKey: existing?.SubjectKey ?? BuildSubjectKey(canonicalCategory, saved.Content),
            Title: existing?.Title ?? BuildDefaultTitle(saved.Content),
            Content: saved.Content,
            Confidence: existing?.Confidence ?? 1.0,
            WorkspaceId: scope == MemoryScopes.Global ? null : saved.WorkspaceId,
            SupersededBy: null,
            EffectiveDate: existing?.EffectiveDate,
            EvidenceJson: existing?.EvidenceJson,
            HitCount: existing?.HitCount ?? 0,
            LastHitAt: existing?.LastHitAt,
            SearchTokens: tokens,
            CreatedAt: saved.CreatedAt,
            UpdatedAt: saved.UpdatedAt);

        _evolutionStore.Upsert(record);

        return CanonicalMemoryCategories.IsCanonical(request.Category)
            ? saved with { Category = canonicalCategory }
            : saved;
    }

    public MemoryEvolutionRecord SaveEvolutionRecord(MemoryEvolutionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (string.Equals(record.Status, MemoryStatuses.Active, StringComparison.OrdinalIgnoreCase) &&
            (MemoryExtractionWorker.ContainsSensitiveData(record.Content, out var sensitiveReason) ||
             MemoryExtractionWorker.ContainsSensitiveData(record.Title, out sensitiveReason) ||
             MemoryExtractionWorker.ContainsSensitiveData(record.SubjectKey, out sensitiveReason) ||
             MemoryExtractionWorker.ContainsSensitiveData(record.EvidenceJson, out sensitiveReason)))
        {
            throw new ArgumentException(
                $"Memory record rejected because it contains sensitive data ({sensitiveReason}).",
                nameof(record));
        }

        var canonicalCategory = NormalizeCategory(record.Category);
        var scope = ResolveScope(record.Scope, record.WorkspaceId);
        var effectiveWorkspaceId = scope == MemoryScopes.Global ? null : record.WorkspaceId;
        var tokens = string.IsNullOrWhiteSpace(record.SearchTokens)
            ? BuildSearchTokens(record.Title, record.Content, record.SubjectKey)
            : record.SearchTokens;

        var normalized = record with
        {
            Category = canonicalCategory,
            Scope = scope,
            WorkspaceId = effectiveWorkspaceId,
            SearchTokens = tokens
        };

        if (string.Equals(normalized.Status, MemoryStatuses.Active, StringComparison.OrdinalIgnoreCase))
        {
            if (!ReferenceEquals(_evolutionStore, _db))
            {
                _db.SaveMemory(new MemorySaveRequest(
                    normalized.Id,
                    ToLegacyCategory(canonicalCategory),
                    normalized.Content,
                    effectiveWorkspaceId));
            }
        }
        else if (!ReferenceEquals(_evolutionStore, _db))
        {
            _db.DeleteMemory(normalized.Id);
        }

        return _evolutionStore.Upsert(normalized);
    }

    public bool SupersedeMemory(string oldId, MemoryEvolutionRecord replacement)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(oldId);
        ArgumentNullException.ThrowIfNull(replacement);

        if (MemoryExtractionWorker.ContainsSensitiveData(replacement.Content, out var sensitiveReason) ||
            MemoryExtractionWorker.ContainsSensitiveData(replacement.Title, out sensitiveReason) ||
            MemoryExtractionWorker.ContainsSensitiveData(replacement.SubjectKey, out sensitiveReason) ||
            MemoryExtractionWorker.ContainsSensitiveData(replacement.EvidenceJson, out sensitiveReason))
        {
            throw new ArgumentException(
                $"Replacement memory rejected because it contains sensitive data ({sensitiveReason}).",
                nameof(replacement));
        }

        var replacementId = string.IsNullOrWhiteSpace(replacement.Id) ? Guid.NewGuid().ToString("N") : replacement.Id;
        var canonicalCategory = NormalizeCategory(replacement.Category);
        var scope = ResolveScope(replacement.Scope, replacement.WorkspaceId);
        var effectiveWorkspaceId = scope == MemoryScopes.Global ? null : replacement.WorkspaceId;
        var tokens = string.IsNullOrWhiteSpace(replacement.SearchTokens)
            ? BuildSearchTokens(replacement.Title, replacement.Content, replacement.SubjectKey)
            : replacement.SearchTokens;

        var effectiveReplacement = replacement with
        {
            Id = replacementId,
            Category = canonicalCategory,
            Scope = scope,
            WorkspaceId = effectiveWorkspaceId,
            Status = MemoryStatuses.Active,
            SupersededBy = null,
            SearchTokens = tokens
        };

        if (ReferenceEquals(_evolutionStore, _db))
        {
            return _db.SupersedeMemoryRecord(oldId, effectiveReplacement);
        }

        var marked = _evolutionStore.MarkSuperseded(oldId, replacementId, effectiveReplacement.UpdatedAt);
        _ = SaveEvolutionRecord(effectiveReplacement);
        _db.DeleteMemory(oldId);
        return marked;
    }

    public bool ArchiveMemory(string id, DateTimeOffset? updatedAt = null)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        var marked = _evolutionStore.MarkArchived(id, updatedAt ?? DateTimeOffset.UtcNow);
        if (!ReferenceEquals(_evolutionStore, _db))
        {
            _db.DeleteMemory(id);
        }
        return marked;
    }

    public MemoryEvolutionRecord? GetEvolutionRecord(string id)
        => _evolutionStore.GetById(id);

    public IReadOnlyList<MemoryEvolutionRecord> ListEvolutionRecords(
        string? workspaceId = null,
        string? status = MemoryStatuses.Active)
    {
        SyncLegacyDbRecordsIntoEvolutionStore(workspaceId);
        return _evolutionStore.ListAll(workspaceId, status);
    }

    public bool Delete(string id)
    {
        var evolutionDeleted = _evolutionStore.Delete(id);
        var dbDeleted = _db.DeleteMemory(id);
        return evolutionDeleted || dbDeleted;
    }

    public IReadOnlyList<MemoryDto> Search(MemorySearchRequest request)
        => _db.SearchMemories(request.Query, request.Category, request.WorkspaceId, request.Limit);

    /// <summary>
    /// Searches active memories across global + workspace scopes, applying a 3.0x retrieval boost
    /// to feedback_rule memories and recording hit counts.
    /// </summary>
    public IReadOnlyList<WeightedMemoryHit> SearchWeighted(
        string? query,
        string? workspaceId = null,
        int limit = 20)
    {
        var clampedLimit = Math.Clamp(limit, 1, 200);
        SyncLegacyDbRecordsIntoEvolutionStore(workspaceId);

        var active = _evolutionStore.ListAll(workspaceId, MemoryStatuses.Active);
        if (active.Count == 0)
        {
            return [];
        }

        var now = DateTimeOffset.UtcNow;
        var hasQuery = !string.IsNullOrWhiteSpace(query);
        var queryTokens = hasQuery
            ? ToolSearchIndex.Tokenize(query).Distinct(StringComparer.Ordinal).ToList()
            : [];

        var scored = new List<WeightedMemoryHit>();

        foreach (var record in active)
        {
            var categoryWeight = string.Equals(record.Category, CanonicalMemoryCategories.FeedbackRule, StringComparison.OrdinalIgnoreCase)
                ? FeedbackRuleWeight
                : DefaultCategoryWeight;

            double baseScore;
            if (!hasQuery || queryTokens.Count == 0)
            {
                baseScore = 0.5 + 0.5 * Math.Clamp(record.Confidence, 0.0, 1.0);
            }
            else
            {
                baseScore = ComputeLexicalScore(record, queryTokens, active.Count);
                if (baseScore <= 0.0)
                {
                    continue;
                }

                baseScore *= 0.8 + 0.2 * Math.Clamp(record.Confidence, 0.0, 1.0);
            }

            var finalScore = baseScore * categoryWeight;
            scored.Add(new WeightedMemoryHit(record, finalScore, categoryWeight));
        }

        var top = scored
            .OrderByDescending(h => h.Score)
            .ThenByDescending(h => h.Memory.UpdatedAt)
            .ThenBy(h => h.Memory.Id, StringComparer.Ordinal)
            .Take(clampedLimit)
            .ToList();

        if (hasQuery)
        {
            foreach (var hit in top)
            {
                _evolutionStore.RecordHit(hit.Memory.Id, now);
            }
        }

        return top;
    }

    public string BuildSystemPromptSection(string? workspaceId = null)
    {
        var memories = _db.ListMemories(workspaceId, limit: 10);
        if (memories.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        sb.AppendLine("Long-term memories from previous sessions:");
        foreach (var m in memories)
        {
            sb.AppendLine($"- [{m.Category}] {m.Content}");
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Builds a deterministic Zone B frozen memory index capped at maxItems (50) and maxChars (2500),
    /// excluding superseded/archived memories and prioritizing feedback_rule entries.
    /// </summary>
    public string BuildFrozenMemoryIndex(
        string? workspaceId = null,
        int maxItems = 50,
        int maxChars = 2_500,
        bool globalOnly = false)
    {
        if (maxItems <= 0 || maxChars <= 0)
        {
            return string.Empty;
        }

        SyncLegacyDbRecordsIntoEvolutionStore(workspaceId);
        var active = _evolutionStore.ListAll(workspaceId, MemoryStatuses.Active);
        if (globalOnly)
        {
            active = active
                .Where(m => string.Equals(m.Scope, MemoryScopes.Global, StringComparison.OrdinalIgnoreCase)
                         && string.IsNullOrWhiteSpace(m.WorkspaceId))
                .ToList();
        }
        if (active.Count == 0)
        {
            return string.Empty;
        }

        var selected = active
            .Where(m => !string.IsNullOrWhiteSpace(m.Content))
            .OrderByDescending(m => string.Equals(m.Category, CanonicalMemoryCategories.FeedbackRule, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(m => m.UpdatedAt)
            .ThenBy(m => m.Id, StringComparer.Ordinal)
            .Take(maxItems)
            .OrderBy(m => m.Category, StringComparer.Ordinal)
            .ThenBy(m => m.Id, StringComparer.Ordinal)
            .ToList();

        if (selected.Count == 0)
        {
            return string.Empty;
        }

        const string header = "Long-term memories from previous sessions:";
        var sb = new StringBuilder(header);
        var addedCount = 0;

        foreach (var mem in selected)
        {
            var singleLine = mem.Content.Trim().ReplaceLineEndings(" ");
            var line = string.IsNullOrWhiteSpace(mem.Title) ||
                       singleLine.StartsWith(mem.Title.Trim(), StringComparison.OrdinalIgnoreCase)
                ? $"\n- [{mem.Category}] {singleLine}"
                : $"\n- [{mem.Category}] {mem.Title.Trim()}: {singleLine}";

            if (sb.Length + line.Length > maxChars)
            {
                if (addedCount == 0)
                {
                    var remaining = maxChars - sb.Length;
                    if (remaining > 8)
                    {
                        sb.Append(line[..remaining]);
                        addedCount++;
                    }
                }
                break;
            }

            sb.Append(line);
            addedCount++;
        }

        return addedCount == 0 ? string.Empty : sb.ToString();
    }

    internal static string BuildSearchTokens(string title, string content, string subjectKey)
        => string.Join(' ', ToolSearchIndex.Tokenize($"{title} {subjectKey} {content}"));

    internal static string BuildSubjectKey(string category, string content)
    {
        var normalized = (content ?? string.Empty).Trim();
        var tokens = ToolSearchIndex.Tokenize(normalized).Take(8);
        var joined = string.Join('_', tokens);
        var hash = CanonicalJsonSerializer.ComputeSha256HexFromText(normalized.ToLowerInvariant())[..12];
        return string.IsNullOrWhiteSpace(joined)
            ? $"{category}:{hash}"
            : $"{category}:{joined}:{hash}";
    }

    internal static string BuildDefaultTitle(string content)
    {
        var single = (content ?? string.Empty).Trim().ReplaceLineEndings(" ");
        return single.Length <= 48 ? single : string.Concat(single.AsSpan(0, 48), "...");
    }

    private void SyncLegacyDbRecordsIntoEvolutionStore(string? workspaceId)
    {
        if (ReferenceEquals(_evolutionStore, _db))
        {
            return;
        }

        var dbMemories = _db.ListMemories(workspaceId, limit: 200);
        foreach (var m in dbMemories)
        {
            if (_evolutionStore.GetById(m.Id) is not null)
            {
                continue;
            }

            var canonicalCategory = NormalizeCategory(m.Category);
            var scope = ResolveScope(null, m.WorkspaceId);
            _evolutionStore.Upsert(new MemoryEvolutionRecord(
                Id: m.Id,
                Category: canonicalCategory,
                Scope: scope,
                Status: MemoryStatuses.Active,
                SubjectKey: BuildSubjectKey(canonicalCategory, m.Content),
                Title: BuildDefaultTitle(m.Content),
                Content: m.Content,
                Confidence: 1.0,
                WorkspaceId: scope == MemoryScopes.Global ? null : m.WorkspaceId,
                SupersededBy: null,
                EffectiveDate: null,
                EvidenceJson: null,
                HitCount: 0,
                LastHitAt: null,
                SearchTokens: BuildSearchTokens(string.Empty, m.Content, string.Empty),
                CreatedAt: m.CreatedAt,
                UpdatedAt: m.UpdatedAt));
        }
    }

    private static double ComputeLexicalScore(
        MemoryEvolutionRecord record,
        IReadOnlyList<string> queryTokens,
        int corpusSize)
    {
        var docTokens = string.IsNullOrWhiteSpace(record.SearchTokens)
            ? ToolSearchIndex.Tokenize($"{record.Title} {record.SubjectKey} {record.Content}")
            : record.SearchTokens.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        var tf = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var tok in docTokens)
        {
            tf[tok] = tf.TryGetValue(tok, out var c) ? c + 1 : 1;
        }

        double score = 0.0;
        const double k1 = 1.2;
        var normLen = Math.Max(1.0, docTokens.Count / 16.0);

        foreach (var term in queryTokens)
        {
            if (term.Length == 1 && ToolSearchIndex.IsCjkChar(term[0]))
            {
                if (record.Content.Contains(term[0]) || record.Title.Contains(term[0]))
                {
                    score += 1.0;
                }
                continue;
            }

            if (tf.TryGetValue(term, out var count) && count > 0)
            {
                var idf = Math.Log(1.0 + Math.Max(1, corpusSize));
                score += idf * (count * (k1 + 1.0)) / (count + k1 * normLen);
            }
        }

        return score;
    }
}
