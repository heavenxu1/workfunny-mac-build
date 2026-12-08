using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Cloud;

namespace WorkFunny.Engine.Extensions;

public sealed record McpToolCatalogEntry(
    string QualifiedName,
    string ServerName,
    string ToolName,
    string Description,
    string SchemaJson,
    string SchemaHash,
    string ParamNames,
    bool ReadOnlyHint,
    bool DestructiveHint,
    DateTimeOffset UpdatedAt);

public interface IMcpToolCatalogStore
{
    IReadOnlyList<McpToolCatalogEntry> ListEntries();
    void UpsertEntries(IReadOnlyList<McpToolCatalogEntry> entries);
    void DeleteByServer(string serverName);
}

public sealed class InMemoryMcpToolCatalogStore : IMcpToolCatalogStore
{
    private readonly ConcurrentDictionary<string, McpToolCatalogEntry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<McpToolCatalogEntry> ListEntries()
        => _entries.Values
            .OrderBy(e => e.ServerName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.ToolName, StringComparer.OrdinalIgnoreCase)
            .ToList();

    public void UpsertEntries(IReadOnlyList<McpToolCatalogEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.QualifiedName))
            {
                continue;
            }
            _entries[entry.QualifiedName] = entry;
        }
    }

    public void DeleteByServer(string serverName)
    {
        if (string.IsNullOrWhiteSpace(serverName))
        {
            return;
        }

        foreach (var kv in _entries)
        {
            if (string.Equals(kv.Value.ServerName, serverName, StringComparison.OrdinalIgnoreCase))
            {
                _entries.TryRemove(kv.Key, out _);
            }
        }
    }
}

/// <summary>
/// Strictly monotonic append-only activation state for deferred MCP tools in a session.
/// Preserves KV-cache prefix stability by never removing or reordering activated tools.
/// </summary>
public sealed class SessionToolActivationState
{
    public const int MaxActivatedTools = 30;

    private readonly object _gate = new();
    private readonly List<string> _activated = [];
    private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> ActivatedDeferredTools
    {
        get
        {
            lock (_gate)
            {
                return _activated.ToList();
            }
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _activated.Count;
            }
        }
    }

    public bool Contains(string qualifiedToolName)
    {
        if (string.IsNullOrWhiteSpace(qualifiedToolName))
        {
            return false;
        }

        lock (_gate)
        {
            return _seen.Contains(qualifiedToolName.Trim());
        }
    }

    public bool TryActivate(string qualifiedToolName)
    {
        if (string.IsNullOrWhiteSpace(qualifiedToolName))
        {
            return false;
        }

        var normalized = qualifiedToolName.Trim();
        lock (_gate)
        {
            if (_activated.Count >= MaxActivatedTools || !_seen.Add(normalized))
            {
                return false;
            }

            _activated.Add(normalized);
            return true;
        }
    }

    public IReadOnlyList<string> ActivateRange(IEnumerable<string> qualifiedToolNames)
    {
        ArgumentNullException.ThrowIfNull(qualifiedToolNames);
        var added = new List<string>();
        lock (_gate)
        {
            foreach (var name in qualifiedToolNames)
            {
                if (_activated.Count >= MaxActivatedTools)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var normalized = name.Trim();
                if (_seen.Add(normalized))
                {
                    _activated.Add(normalized);
                    added.Add(normalized);
                }
            }
        }
        return added;
    }
}

public sealed record ToolSearchHit(
    McpToolCatalogEntry Entry,
    double Score,
    string MatchMode);

public sealed record ToolSearchResponse(
    IReadOnlyList<ToolSearchHit> Hits,
    string Mode,
    bool TimedOut = false,
    string? Error = null);

/// <summary>
/// Four-field BM25F + exact select + timeout-bounded regex search index for MCP tools,
/// with mixed Chinese bigram and English camelCase/snake_case tokenization.
/// </summary>
public sealed class ToolSearchIndex
{
    public const double ToolNameWeight = 3.5;
    public const double ServerNameWeight = 2.5;
    public const double DescriptionWeight = 1.5;
    public const double ParamNamesWeight = 1.0;

    public const double Bm25K1 = 1.2;
    public const double Bm25B = 0.75;

    public const int DeferredToolCountThreshold = 10;
    public const int DeferredSchemaTokenThreshold = 3_000;
    public const int DefaultMaxResults = 8;
    public const int MaxAllowedResults = 20;
    public const int MaxRegexPatternLength = 256;

    public static readonly TimeSpan RegexMatchTimeout = TimeSpan.FromMilliseconds(200);
    public static readonly TimeSpan RegexTotalSearchTimeout = TimeSpan.FromMilliseconds(500);

    private readonly IReadOnlyList<IndexedToolDocument> _docs;
    private readonly Dictionary<string, int> _docFreq;
    private readonly Dictionary<char, int> _cjkCharDocFreq;
    private readonly double _avgToolNameLen;
    private readonly double _avgServerNameLen;
    private readonly double _avgDescriptionLen;
    private readonly double _avgParamNamesLen;

    public ToolSearchIndex(IEnumerable<McpToolCatalogEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var docs = new List<IndexedToolDocument>();
        var docFreq = new Dictionary<string, int>(StringComparer.Ordinal);
        var cjkCharDocFreq = new Dictionary<char, int>();

        double sumToolName = 0;
        double sumServerName = 0;
        double sumDesc = 0;
        double sumParams = 0;

        foreach (var entry in entries)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.QualifiedName))
            {
                continue;
            }

            var toolTokens = Tokenize(entry.ToolName);
            var serverTokens = Tokenize(entry.ServerName);
            var descTokens = Tokenize(entry.Description);
            var paramTokens = Tokenize(entry.ParamNames);

            var toolTf = BuildTermFreq(toolTokens);
            var serverTf = BuildTermFreq(serverTokens);
            var descTf = BuildTermFreq(descTokens);
            var paramTf = BuildTermFreq(paramTokens);

            var uniqueTerms = new HashSet<string>(StringComparer.Ordinal);
            foreach (var k in toolTf.Keys) uniqueTerms.Add(k);
            foreach (var k in serverTf.Keys) uniqueTerms.Add(k);
            foreach (var k in descTf.Keys) uniqueTerms.Add(k);
            foreach (var k in paramTf.Keys) uniqueTerms.Add(k);

            foreach (var term in uniqueTerms)
            {
                docFreq[term] = docFreq.TryGetValue(term, out var c) ? c + 1 : 1;
            }

            var cjkChars = CollectCjkChars(
                entry.ToolName,
                entry.ServerName,
                entry.Description,
                entry.ParamNames);

            foreach (var ch in cjkChars)
            {
                cjkCharDocFreq[ch] = cjkCharDocFreq.TryGetValue(ch, out var cc) ? cc + 1 : 1;
            }

            sumToolName += toolTokens.Count;
            sumServerName += serverTokens.Count;
            sumDesc += descTokens.Count;
            sumParams += paramTokens.Count;

            docs.Add(new IndexedToolDocument(
                entry,
                toolTokens.Count,
                serverTokens.Count,
                descTokens.Count,
                paramTokens.Count,
                toolTf,
                serverTf,
                descTf,
                paramTf,
                cjkChars));
        }

        _docs = docs;
        _docFreq = docFreq;
        _cjkCharDocFreq = cjkCharDocFreq;
        var n = Math.Max(1, docs.Count);
        _avgToolNameLen = sumToolName / n;
        _avgServerNameLen = sumServerName / n;
        _avgDescriptionLen = sumDesc / n;
        _avgParamNamesLen = sumParams / n;
    }

    public int Count => _docs.Count;

    public static bool ShouldUseDeferredMode(int enabledMcpToolCount, int estimatedSchemaTokens)
        => enabledMcpToolCount > DeferredToolCountThreshold || estimatedSchemaTokens > DeferredSchemaTokenThreshold;

    public static int EstimateSchemaTokens(IEnumerable<McpToolCatalogEntry> entries)
    {
        if (entries is null)
        {
            return 0;
        }

        var totalChars = 0;
        foreach (var entry in entries)
        {
            totalChars += (entry.QualifiedName?.Length ?? 0)
                        + (entry.Description?.Length ?? 0)
                        + (entry.SchemaJson?.Length ?? 0)
                        + 40;
        }

        return (totalChars + 3) / 4;
    }

    public static int EstimateSchemaTokens(IEnumerable<ToolDefinition> definitions)
    {
        if (definitions is null)
        {
            return 0;
        }

        var totalChars = 0;
        foreach (var def in definitions)
        {
            var paramJson = def.Function.Parameters is JsonElement je
                ? je.GetRawText()
                : JsonSerializer.Serialize(def.Function.Parameters, RpcJsonOptions.Default);
            totalChars += (def.Function.Name?.Length ?? 0)
                        + (def.Function.Description?.Length ?? 0)
                        + paramJson.Length
                        + 40;
        }

        return (totalChars + 3) / 4;
    }

    /// <summary>
    /// Builds a compact Zone B MCP server inventory (~100 tokens) so the model knows which
    /// deferred servers exist and can discover specific tools via tool_search.
    /// </summary>
    public static string BuildZoneBServerInventory(IReadOnlyList<McpToolCatalogEntry> entries, int maxChars = 420)
    {
        if (entries is null || entries.Count == 0 || maxChars <= 0)
        {
            return string.Empty;
        }

        var groups = entries
            .Where(e => e is not null)
            .GroupBy(e => string.IsNullOrWhiteSpace(e.ServerName) ? "unknown" : e.ServerName, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (groups.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        sb.Append($"[Deferred MCP Inventory ({entries.Count} tools; call tool_search to activate)]");

        foreach (var group in groups)
        {
            var sampleNames = group
                .Select(e => e.ToolName ?? e.QualifiedName ?? string.Empty)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .Take(3);
            var line = $"\n- {group.Key} ({group.Count()}): {string.Join(", ", sampleNames)}";
            if (group.Count() > 3)
            {
                line += ", ...";
            }

            if (sb.Length + line.Length > maxChars)
            {
                var remainingServers = groups.Count - groups.IndexOf(group);
                var suffix = $"\n- (+{remainingServers} more servers; search via tool_search)";
                if (sb.Length + suffix.Length <= maxChars + 40)
                {
                    sb.Append(suffix);
                }
                break;
            }

            sb.Append(line);
        }

        return sb.ToString();
    }

    public IReadOnlyList<ToolSearchHit> Search(string query, int maxResults = DefaultMaxResults)
        => SearchDetailed(query, maxResults).Hits;

    public ToolSearchResponse SearchDetailed(string query, int maxResults = DefaultMaxResults)
    {
        var clampedMax = Math.Clamp(maxResults, 1, MaxAllowedResults);
        if (string.IsNullOrWhiteSpace(query) || _docs.Count == 0)
        {
            return new ToolSearchResponse([], "bm25f");
        }

        var trimmed = query.Trim();

        if (trimmed.StartsWith("select:", StringComparison.OrdinalIgnoreCase))
        {
            var target = trimmed["select:".Length..].Trim();
            if (string.IsNullOrEmpty(target))
            {
                return new ToolSearchResponse([], "select");
            }

            var selectHits = _docs
                .Where(d => string.Equals(d.Entry.QualifiedName, target, StringComparison.OrdinalIgnoreCase)
                         || string.Equals(d.Entry.ToolName, target, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(d => string.Equals(d.Entry.QualifiedName, target, StringComparison.OrdinalIgnoreCase))
                .ThenBy(d => d.Entry.QualifiedName, StringComparer.Ordinal)
                .Take(clampedMax)
                .Select(d => new ToolSearchHit(d.Entry, 100.0, "select"))
                .ToList();

            return new ToolSearchResponse(selectHits, "select");
        }

        if (trimmed.StartsWith("regex:", StringComparison.OrdinalIgnoreCase))
        {
            var pattern = trimmed["regex:".Length..].Trim();
            if (string.IsNullOrEmpty(pattern))
            {
                return new ToolSearchResponse([], "regex", Error: "Empty regex pattern.");
            }

            if (pattern.Length > MaxRegexPatternLength)
            {
                return new ToolSearchResponse([], "regex", Error: $"Regex pattern exceeds maximum length of {MaxRegexPatternLength} characters.");
            }

            Regex regex;
            try
            {
                regex = new Regex(
                    pattern,
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                    RegexMatchTimeout);
            }
            catch (ArgumentException ex)
            {
                return new ToolSearchResponse([], "regex", Error: ex.Message);
            }

            var regexHits = new List<ToolSearchHit>();
            var regexBudgetSw = Stopwatch.StartNew();
            try
            {
                foreach (var doc in _docs)
                {
                    if (regexBudgetSw.Elapsed >= RegexTotalSearchTimeout)
                    {
                        return new ToolSearchResponse([], "regex", TimedOut: true, Error: "Regex search exceeded total wall-clock budget.");
                    }

                    double score = 0;
                    if (regex.IsMatch(doc.Entry.ToolName ?? string.Empty)) score += ToolNameWeight;
                    if (regex.IsMatch(doc.Entry.QualifiedName ?? string.Empty)) score += 2.0;
                    if (regex.IsMatch(doc.Entry.ServerName ?? string.Empty)) score += ServerNameWeight;
                    if (regex.IsMatch(doc.Entry.Description ?? string.Empty)) score += DescriptionWeight;
                    if (regex.IsMatch(doc.Entry.ParamNames ?? string.Empty)) score += ParamNamesWeight;

                    if (score > 0)
                    {
                        regexHits.Add(new ToolSearchHit(doc.Entry, score, "regex"));
                    }
                }
            }
            catch (RegexMatchTimeoutException ex)
            {
                return new ToolSearchResponse([], "regex", TimedOut: true, Error: ex.Message);
            }

            var orderedRegex = regexHits
                .OrderByDescending(h => h.Score)
                .ThenBy(h => h.Entry.QualifiedName, StringComparer.Ordinal)
                .Take(clampedMax)
                .ToList();

            return new ToolSearchResponse(orderedRegex, "regex");
        }

        var queryTokens = Tokenize(trimmed);
        if (queryTokens.Count == 0)
        {
            return new ToolSearchResponse([], "bm25f");
        }

        var uniqueQueryTokens = queryTokens.Distinct(StringComparer.Ordinal).ToList();
        var n = _docs.Count;
        var scored = new List<ToolSearchHit>();

        foreach (var doc in _docs)
        {
            double score = 0;
            foreach (var term in uniqueQueryTokens)
            {
                if (term.Length == 1 && IsCjkChar(term[0]))
                {
                    if (doc.CjkChars.Contains(term[0]) &&
                        _cjkCharDocFreq.TryGetValue(term[0], out var charDf) &&
                        charDf > 0)
                    {
                        var charIdf = Math.Log(1.0 + (n - charDf + 0.5) / (charDf + 0.5));
                        var charWeight = ComputeSingleCjkFieldWeight(doc.Entry, term[0]);
                        score += charIdf * (charWeight * (Bm25K1 + 1.0)) / (charWeight + Bm25K1);
                    }
                    continue;
                }

                if (!_docFreq.TryGetValue(term, out var df) || df == 0)
                {
                    continue;
                }

                var pseudoTf =
                    ToolNameWeight * NormalizeTf(doc.ToolNameTf, doc.ToolNameLen, _avgToolNameLen, term) +
                    ServerNameWeight * NormalizeTf(doc.ServerNameTf, doc.ServerNameLen, _avgServerNameLen, term) +
                    DescriptionWeight * NormalizeTf(doc.DescriptionTf, doc.DescriptionLen, _avgDescriptionLen, term) +
                    ParamNamesWeight * NormalizeTf(doc.ParamNamesTf, doc.ParamNamesLen, _avgParamNamesLen, term);

                if (pseudoTf <= 0)
                {
                    continue;
                }

                var idf = Math.Log(1.0 + (n - df + 0.5) / (df + 0.5));
                score += idf * (pseudoTf * (Bm25K1 + 1.0)) / (pseudoTf + Bm25K1);
            }

            if (score > 0)
            {
                scored.Add(new ToolSearchHit(doc.Entry, score, "bm25f"));
            }
        }

        var results = scored
            .OrderByDescending(h => h.Score)
            .ThenBy(h => h.Entry.QualifiedName, StringComparer.Ordinal)
            .Take(clampedMax)
            .ToList();

        return new ToolSearchResponse(results, "bm25f");
    }

    /// <summary>
    /// Mixed Chinese + English tokenizer:
    /// - ASCII alphanumeric tokens lowercased and split on snake_case / separators / camelCase boundaries
    /// - CJK character bigrams for contiguous runs >= 2, and single CJK chars for length-1 runs
    /// </summary>
    public static IReadOnlyList<string> Tokenize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var tokens = new List<string>();
        var asciiBuf = new StringBuilder();
        var cjkBuf = new StringBuilder();

        foreach (var ch in text)
        {
            if (IsCjkChar(ch))
            {
                FlushAsciiTokens(asciiBuf, tokens);
                cjkBuf.Append(ch);
            }
            else if (ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9'))
            {
                FlushCjkTokens(cjkBuf, tokens);
                asciiBuf.Append(ch);
            }
            else
            {
                FlushAsciiTokens(asciiBuf, tokens);
                FlushCjkTokens(cjkBuf, tokens);
            }
        }

        FlushAsciiTokens(asciiBuf, tokens);
        FlushCjkTokens(cjkBuf, tokens);
        return tokens;
    }

    public static bool IsCjkChar(char ch)
        => ch is (>= '\u4E00' and <= '\u9FFF')
              or (>= '\u3400' and <= '\u4DBF')
              or (>= '\uF900' and <= '\uFAFF');

    private static void FlushAsciiTokens(StringBuilder buf, List<string> tokens)
    {
        if (buf.Length == 0)
        {
            return;
        }

        var raw = buf.ToString();
        buf.Clear();

        var start = 0;
        for (var i = 1; i < raw.Length; i++)
        {
            var prev = raw[i - 1];
            var curr = raw[i];
            var next = i + 1 < raw.Length ? raw[i + 1] : '\0';

            var isCamelSplit = char.IsLower(prev) && char.IsUpper(curr);
            var isAcronymSplit = char.IsUpper(prev) && char.IsUpper(curr) && char.IsLower(next);
            var isDigitBoundary = (char.IsDigit(prev) != char.IsDigit(curr));

            if (isCamelSplit || isAcronymSplit || isDigitBoundary)
            {
                tokens.Add(raw[start..i].ToLowerInvariant());
                start = i;
            }
        }

        if (start < raw.Length)
        {
            tokens.Add(raw[start..].ToLowerInvariant());
        }
    }

    private static void FlushCjkTokens(StringBuilder buf, List<string> tokens)
    {
        if (buf.Length == 0)
        {
            return;
        }

        var run = buf.ToString();
        buf.Clear();

        if (run.Length == 1)
        {
            tokens.Add(run);
            return;
        }

        for (var i = 0; i < run.Length - 1; i++)
        {
            tokens.Add(run.Substring(i, 2));
        }
    }

    private static double NormalizeTf(
        Dictionary<string, int> tfMap,
        int docFieldLen,
        double avgFieldLen,
        string term)
    {
        if (!tfMap.TryGetValue(term, out var tf) || tf <= 0)
        {
            return 0.0;
        }

        var denom = avgFieldLen > 0.0
            ? (1.0 - Bm25B) + Bm25B * (docFieldLen / avgFieldLen)
            : 1.0;

        return tf / Math.Max(0.25, denom);
    }

    private static double ComputeSingleCjkFieldWeight(McpToolCatalogEntry entry, char cjkChar)
    {
        double weight = 0;
        if (entry.ToolName?.Contains(cjkChar) == true) weight += ToolNameWeight;
        if (entry.ServerName?.Contains(cjkChar) == true) weight += ServerNameWeight;
        if (entry.Description?.Contains(cjkChar) == true) weight += DescriptionWeight;
        if (entry.ParamNames?.Contains(cjkChar) == true) weight += ParamNamesWeight;
        return weight;
    }

    private static Dictionary<string, int> BuildTermFreq(IReadOnlyList<string> tokens)
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var t in tokens)
        {
            map[t] = map.TryGetValue(t, out var c) ? c + 1 : 1;
        }
        return map;
    }

    private static HashSet<char> CollectCjkChars(params string?[] fields)
    {
        var set = new HashSet<char>();
        foreach (var field in fields)
        {
            if (string.IsNullOrEmpty(field))
            {
                continue;
            }
            foreach (var ch in field)
            {
                if (IsCjkChar(ch))
                {
                    set.Add(ch);
                }
            }
        }
        return set;
    }

    private sealed record IndexedToolDocument(
        McpToolCatalogEntry Entry,
        int ToolNameLen,
        int ServerNameLen,
        int DescriptionLen,
        int ParamNamesLen,
        Dictionary<string, int> ToolNameTf,
        Dictionary<string, int> ServerNameTf,
        Dictionary<string, int> DescriptionTf,
        Dictionary<string, int> ParamNamesTf,
        HashSet<char> CjkChars);
}
