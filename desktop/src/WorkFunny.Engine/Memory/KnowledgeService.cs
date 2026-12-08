using System.Collections.Concurrent;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Office;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Memory;

public sealed record KnowledgeChunkRecord(
    string ChunkId,
    string DocId,
    string Title,
    string Path,
    string? WorkspaceId,
    int ChunkIndex,
    string? Heading,
    string Content,
    string ContentHash,
    string SearchTokens,
    float[]? Embedding,
    DateTimeOffset IndexedAt);

public sealed record KnowledgeChunkHit(
    string DocId,
    string ChunkId,
    string Title,
    string Path,
    string? Heading,
    string Content,
    double Score);

public interface IKnowledgeChunkStore
{
    string? GetDocumentContentHash(string fullPath);
    void UpsertDocumentChunks(
        string docId,
        string title,
        string fullPath,
        string? workspaceId,
        string documentContentHash,
        IReadOnlyList<KnowledgeChunkRecord> chunks);
    bool DeleteByDocId(string docId);
    IReadOnlyList<KnowledgeChunkRecord> ListAllChunks(string? workspaceId = null);
    IReadOnlyList<KnowledgeChunkHit> SearchBm25(string query, int limit = 20, string? workspaceId = null);
}

public sealed class InMemoryKnowledgeChunkStore : IKnowledgeChunkStore
{
    private const double Bm25K1 = 1.2;
    private const double Bm25B = 0.75;

    private readonly object _gate = new();
    private readonly Dictionary<string, string> _docHashesByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _pathByDocId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<KnowledgeChunkRecord>> _chunksByDocId = new(StringComparer.Ordinal);

    public string? GetDocumentContentHash(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return null;
        }

        lock (_gate)
        {
            return _docHashesByPath.TryGetValue(fullPath, out var hash) ? hash : null;
        }
    }

    public void UpsertDocumentChunks(
        string docId,
        string title,
        string fullPath,
        string? workspaceId,
        string documentContentHash,
        IReadOnlyList<KnowledgeChunkRecord> chunks)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(docId);
        ArgumentNullException.ThrowIfNull(chunks);

        lock (_gate)
        {
            _docHashesByPath[fullPath] = documentContentHash;
            _pathByDocId[docId] = fullPath;
            _chunksByDocId[docId] = chunks.ToList();
        }
    }

    public bool DeleteByDocId(string docId)
    {
        if (string.IsNullOrWhiteSpace(docId))
        {
            return false;
        }

        lock (_gate)
        {
            if (_pathByDocId.Remove(docId, out var path))
            {
                _docHashesByPath.Remove(path);
            }
            return _chunksByDocId.Remove(docId);
        }
    }

    public IReadOnlyList<KnowledgeChunkRecord> ListAllChunks(string? workspaceId = null)
    {
        lock (_gate)
        {
            return _chunksByDocId.Values
                .SelectMany(list => list)
                .Where(c => string.IsNullOrWhiteSpace(workspaceId)
                         || string.IsNullOrWhiteSpace(c.WorkspaceId)
                         || string.Equals(c.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
    }

    public IReadOnlyList<KnowledgeChunkHit> SearchBm25(string query, int limit = 20, string? workspaceId = null)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var sanitized = query.Replace("\0", string.Empty, StringComparison.Ordinal).Trim();
        var queryTokens = ToolSearchIndex.Tokenize(sanitized)
            .Distinct(StringComparer.Ordinal)
            .Take(32)
            .ToList();
        if (queryTokens.Count == 0)
        {
            return [];
        }

        var chunks = ListAllChunks(workspaceId);
        if (chunks.Count == 0)
        {
            return [];
        }

        var tokenizedDocs = new List<(KnowledgeChunkRecord Chunk, Dictionary<string, int> Tf, int Length)>(chunks.Count);
        var df = new Dictionary<string, int>(StringComparer.Ordinal);
        double totalLen = 0;

        foreach (var chunk in chunks)
        {
            var docTokens = new List<string>();
            if (!string.IsNullOrWhiteSpace(chunk.SearchTokens))
            {
                docTokens.AddRange(chunk.SearchTokens.Split(' ', StringSplitOptions.RemoveEmptyEntries));
            }
            else
            {
                docTokens.AddRange(ToolSearchIndex.Tokenize($"{chunk.Heading} {chunk.Content}"));
            }

            foreach (var titleTok in ToolSearchIndex.Tokenize(chunk.Title))
            {
                docTokens.Add(titleTok);
                docTokens.Add(titleTok);
            }

            var tf = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var tok in docTokens)
            {
                tf[tok] = tf.TryGetValue(tok, out var c) ? c + 1 : 1;
            }

            foreach (var uniqueTok in tf.Keys)
            {
                df[uniqueTok] = df.TryGetValue(uniqueTok, out var count) ? count + 1 : 1;
            }

            totalLen += docTokens.Count;
            tokenizedDocs.Add((chunk, tf, docTokens.Count));
        }

        var n = tokenizedDocs.Count;
        var avgdl = Math.Max(1.0, totalLen / n);
        var hits = new List<KnowledgeChunkHit>();

        foreach (var (chunk, tf, len) in tokenizedDocs)
        {
            double score = 0;
            foreach (var term in queryTokens)
            {
                if (term.Length == 1 && ToolSearchIndex.IsCjkChar(term[0]))
                {
                    if (chunk.Content.Contains(term[0]) ||
                        (chunk.Heading?.Contains(term[0]) ?? false) ||
                        chunk.Title.Contains(term[0]))
                    {
                        var charDf = chunks.Count(c =>
                            c.Content.Contains(term[0]) ||
                            (c.Heading?.Contains(term[0]) ?? false) ||
                            c.Title.Contains(term[0]));
                        var charIdf = Math.Log(1.0 + (n - charDf + 0.5) / (charDf + 0.5));
                        score += charIdf;
                    }
                    continue;
                }

                if (!tf.TryGetValue(term, out var termTf) || termTf <= 0)
                {
                    continue;
                }

                var termDf = df.GetValueOrDefault(term, 1);
                var idf = Math.Log(1.0 + (n - termDf + 0.5) / (termDf + 0.5));
                var denom = termTf + Bm25K1 * (1.0 - Bm25B + Bm25B * (len / avgdl));
                score += idf * (termTf * (Bm25K1 + 1.0)) / Math.Max(0.0001, denom);
            }

            if (score > 0)
            {
                hits.Add(new KnowledgeChunkHit(
                    chunk.DocId,
                    chunk.ChunkId,
                    chunk.Title,
                    chunk.Path,
                    chunk.Heading,
                    chunk.Content,
                    score));
            }
        }

        return hits
            .OrderByDescending(h => h.Score)
            .ThenBy(h => h.DocId, StringComparer.Ordinal)
            .Take(Math.Clamp(limit, 1, 100))
            .ToList();
    }
}

/// <summary>
/// Local knowledge base service combining SQLite FTS5, chunk-level BM25,
/// optional local bge-small-zh-v1.5 vector embeddings, and Reciprocal Rank Fusion (RRF, k=60).
/// </summary>
public sealed class KnowledgeService
{
    public const double RrfK = 60.0;

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".txt", ".json", ".yaml", ".yml", ".cs", ".ts", ".tsx", ".js", ".vue",
        ".py", ".sql", ".xml", ".html", ".css", ".xlsx", ".docx", ".pptx", ".pdf"
    };

    private readonly AppDatabase _db;
    private readonly OfficeEngine _office;
    private readonly IKnowledgeChunkStore _chunkStore;
    private readonly LocalEmbeddingService _embeddingService;
    private readonly KnowledgeChunker _chunker;
    private readonly SafePathResolver _pathResolver;

    public KnowledgeService(
        AppDatabase db,
        OfficeEngine? office = null,
        IKnowledgeChunkStore? chunkStore = null,
        LocalEmbeddingService? embeddingService = null,
        KnowledgeChunker? chunker = null,
        SafePathResolver? pathResolver = null)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _office = office ?? new OfficeEngine();
        _chunkStore = chunkStore ?? new InMemoryKnowledgeChunkStore();
        _embeddingService = embeddingService ?? new LocalEmbeddingService();
        _chunker = chunker ?? new KnowledgeChunker();
        _pathResolver = pathResolver ?? new SafePathResolver();
    }

    public IReadOnlyList<KnowledgeDocDto> List() => _db.ListKnowledgeDocs();

    public IReadOnlyList<KnowledgeSearchHitDto> Search(string query, int limit = 20, string? workspaceId = null)
        => _db.SearchKnowledge(query, limit, workspaceId);

    public Task<IReadOnlyList<KnowledgeSearchHitDto>> SearchHybridAsync(
        string query,
        int limit = 20,
        CancellationToken ct = default)
        => SearchHybridAsync(query, limit, workspaceId: null, ct);

    public async Task<IReadOnlyList<KnowledgeSearchHitDto>> SearchHybridAsync(
        string query,
        int limit,
        string? workspaceId,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var clampedLimit = Math.Clamp(limit, 1, 100);
        var candidateLimit = Math.Max(clampedLimit * 3, 30);

        // 1. Lexical leg (chunk BM25 + SQLite FTS5 fallback)
        var chunkLexicalHits = _chunkStore.SearchBm25(query, candidateLimit, workspaceId);
        var lexicalDocs = new List<(string DocId, string Title, string Path, string Snippet, double LexicalScore)>();

        if (chunkLexicalHits.Count > 0)
        {
            foreach (var grp in chunkLexicalHits
                .GroupBy(h => h.DocId, StringComparer.Ordinal)
                .Select(g => g.OrderByDescending(x => x.Score).First())
                .OrderByDescending(x => x.Score))
            {
                lexicalDocs.Add((grp.DocId, grp.Title, grp.Path, BuildSnippet(grp.Heading, grp.Content), grp.Score));
            }
        }
        else
        {
            var ftsHits = _db.SearchKnowledge(query, candidateLimit, workspaceId);
            foreach (var hit in ftsHits)
            {
                lexicalDocs.Add((hit.DocId, hit.Title, hit.Path, hit.Snippet, -hit.Rank));
            }
        }

        // 2. Vector leg (skipped gracefully when embedding model is unavailable)
        var vectorDocs = new List<(string DocId, string Title, string Path, string Snippet, double CosineScore)>();
        if (_embeddingService.IsAvailable)
        {
            var queryVector = await _embeddingService.EmbedAsync(query, ct).ConfigureAwait(false);
            if (queryVector is { Length: > 0 })
            {
                var allChunks = _chunkStore.ListAllChunks(workspaceId);
                var scoredChunks = new List<(KnowledgeChunkRecord Chunk, double Sim)>();

                foreach (var chunk in allChunks)
                {
                    if (chunk.Embedding is null || chunk.Embedding.Length != queryVector.Length)
                    {
                        continue;
                    }

                    var sim = LocalEmbeddingService.CosineSimilarity(queryVector, chunk.Embedding);
                    if (sim > 0.0)
                    {
                        scoredChunks.Add((chunk, sim));
                    }
                }

                foreach (var grp in scoredChunks
                    .GroupBy(x => x.Chunk.DocId, StringComparer.Ordinal)
                    .Select(g => g.OrderByDescending(x => x.Sim).First())
                    .OrderByDescending(x => x.Sim)
                    .Take(candidateLimit))
                {
                    vectorDocs.Add((
                        grp.Chunk.DocId,
                        grp.Chunk.Title,
                        grp.Chunk.Path,
                        BuildSnippet(grp.Chunk.Heading, grp.Chunk.Content),
                        grp.Sim));
                }
            }
        }

        // 3. Reciprocal Rank Fusion (RRF, k = 60)
        var rrfScores = new Dictionary<string, RrfCandidate>(StringComparer.Ordinal);

        for (var i = 0; i < lexicalDocs.Count; i++)
        {
            var doc = lexicalDocs[i];
            var contribution = 1.0 / (RrfK + (i + 1));
            if (!rrfScores.TryGetValue(doc.DocId, out var cand))
            {
                cand = new RrfCandidate(doc.DocId, doc.Title, doc.Path, doc.Snippet);
                rrfScores[doc.DocId] = cand;
            }
            cand.Score += contribution;
        }

        for (var i = 0; i < vectorDocs.Count; i++)
        {
            var doc = vectorDocs[i];
            var contribution = 1.0 / (RrfK + (i + 1));
            if (!rrfScores.TryGetValue(doc.DocId, out var cand))
            {
                cand = new RrfCandidate(doc.DocId, doc.Title, doc.Path, doc.Snippet);
                rrfScores[doc.DocId] = cand;
            }
            cand.Score += contribution;
        }

        return rrfScores.Values
            .OrderByDescending(c => c.Score)
            .ThenBy(c => c.DocId, StringComparer.Ordinal)
            .Take(clampedLimit)
            .Select(c => new KnowledgeSearchHitDto(c.DocId, c.Title, c.Path, c.Snippet, c.Score))
            .ToList();
    }

    public bool Delete(string docId)
    {
        _chunkStore.DeleteByDocId(docId);
        return _db.DeleteKnowledgeDoc(docId);
    }

    public KnowledgeIndexResultDto IndexFolder(string folderPath, string? workspaceId = null)
        => IndexFolderAsync(folderPath, workspaceId, CancellationToken.None).GetAwaiter().GetResult();

    public async Task<KnowledgeIndexResultDto> IndexFolderAsync(
        string folderPath,
        string? workspaceId = null,
        CancellationToken ct = default)
    {
        var root = Path.GetFullPath(folderPath);
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException($"Folder not found: {root}");
        }

        var matcher = GitIgnoreMatcher.Load(root);
        var indexed = 0;
        var skipped = 0;
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seenValidPaths = new HashSet<string>(pathComparer);
        var erroredPaths = new HashSet<string>(pathComparer);

        var visitedDirs = new HashSet<string>(pathComparer);
        var safeFiles = new List<string>();
        CollectSafeFiles(root, root, matcher, visitedDirs, safeFiles, ref skipped);
        foreach (var file in safeFiles)
        {
            ct.ThrowIfCancellationRequested();

            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            var ext = Path.GetExtension(file);
            if (!SupportedExtensions.Contains(ext))
            {
                skipped++;
                continue;
            }

            var fullFilePath = Path.GetFullPath(file);
            var info = new FileInfo(fullFilePath);
            if (!info.Exists || info.Length == 0 || info.Length > 2 * 1024 * 1024)
            {
                skipped++;
                continue;
            }

            try
            {
                var content = OfficeEngine.IsOfficeFile(fullFilePath)
                    ? _office.ReadAsMarkdown(fullFilePath)
                    : WorkspaceFileTools.DecodeText(File.ReadAllBytes(fullFilePath)).Text;

                if (string.IsNullOrWhiteSpace(content))
                {
                    skipped++;
                    continue;
                }

                seenValidPaths.Add(fullFilePath);
                var updated = await IndexDocumentContentAsync(rel, fullFilePath, content, workspaceId, info.Length, ct)
                    .ConfigureAwait(false);
                if (updated)
                {
                    indexed++;
                }
                else
                {
                    skipped++;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                erroredPaths.Add(fullFilePath);
                skipped++;
            }
        }

        // Prune stale docs & orphan chunks for deleted, renamed, emptied, or newly .gitignored files under this root/workspace.
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var normalizedRoot = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        foreach (var existingDoc in _db.ListKnowledgeDocs())
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(existingDoc.Path))
            {
                continue;
            }

            var existingFullPath = Path.GetFullPath(existingDoc.Path);
            if (!existingFullPath.StartsWith(normalizedRoot, pathComparison))
            {
                continue;
            }

            if (!SameWorkspace(existingDoc.WorkspaceId, workspaceId))
            {
                continue;
            }

            if (!seenValidPaths.Contains(existingFullPath) && !erroredPaths.Contains(existingFullPath))
            {
                Delete(existingDoc.Id);
            }
        }

        return new KnowledgeIndexResultDto(indexed, skipped);
    }

    public async Task<bool> IndexDocumentAsync(
        string filePath,
        string? workspaceId = null,
        string? title = null,
        CancellationToken ct = default)
    {
        var fullPath = Path.GetFullPath(filePath);
        var info = new FileInfo(fullPath);
        if (!info.Exists || info.Length == 0 || info.Length > 2 * 1024 * 1024)
        {
            return false;
        }

        var content = OfficeEngine.IsOfficeFile(fullPath)
            ? _office.ReadAsMarkdown(fullPath)
            : WorkspaceFileTools.DecodeText(await File.ReadAllBytesAsync(fullPath, ct).ConfigureAwait(false)).Text;

        if (string.IsNullOrWhiteSpace(content))
        {
            return false;
        }

        var effectiveTitle = string.IsNullOrWhiteSpace(title) ? Path.GetFileName(fullPath) : title;
        return await IndexDocumentContentAsync(effectiveTitle, fullPath, content, workspaceId, info.Length, ct)
            .ConfigureAwait(false);
    }

    private async Task<bool> IndexDocumentContentAsync(
        string title,
        string fullPath,
        string content,
        string? workspaceId,
        long sizeBytes,
        CancellationToken ct)
    {
        var docHash = KnowledgeChunker.ComputeDocumentHash(content);
        var existingDoc = _db.GetKnowledgeDocByPath(fullPath);
        var existingHash = _chunkStore.GetDocumentContentHash(fullPath);
        if (existingDoc is not null &&
            SameWorkspace(existingDoc.WorkspaceId, workspaceId) &&
            string.Equals(existingHash, docHash, StringComparison.Ordinal))
        {
            return false;
        }

        var docId = existingDoc?.Id ?? Guid.NewGuid().ToString("N");
        var existingEmbeddingsByHash = _chunkStore
            .ListAllChunks(workspaceId)
            .Where(c => string.Equals(c.DocId, docId, StringComparison.Ordinal) && c.Embedding is { Length: > 0 })
            .GroupBy(c => c.ContentHash, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Embedding!, StringComparer.Ordinal);

        // Perform chunking + embedding generation BEFORE opening any SQLite write transaction.
        var chunks = _chunker.ChunkDocument(content);
        var now = DateTimeOffset.UtcNow;
        var records = new List<KnowledgeChunkRecord>(chunks.Count);

        foreach (var chunk in chunks)
        {
            ct.ThrowIfCancellationRequested();
            float[]? embedding = null;
            if (existingEmbeddingsByHash.TryGetValue(chunk.ContentHash, out var cachedEmbedding))
            {
                embedding = cachedEmbedding;
            }
            else if (_embeddingService.IsAvailable)
            {
                embedding = await _embeddingService.EmbedAsync(chunk.Content, ct).ConfigureAwait(false);
            }

            records.Add(new KnowledgeChunkRecord(
                ChunkId: $"{docId}:{chunk.ChunkIndex}",
                DocId: docId,
                Title: title,
                Path: fullPath,
                WorkspaceId: workspaceId,
                ChunkIndex: chunk.ChunkIndex,
                Heading: chunk.Heading,
                Content: chunk.Content,
                ContentHash: chunk.ContentHash,
                SearchTokens: chunk.SearchTokens,
                Embedding: embedding,
                IndexedAt: now));
        }

        if (ReferenceEquals(_chunkStore, _db))
        {
            _db.UpsertDocumentAtomically(docId, title, fullPath, workspaceId, docHash, content, sizeBytes, records);
        }
        else
        {
            var docDto = _db.UpsertKnowledgeDoc(title, fullPath, content, workspaceId, sizeBytes, docId, docHash);
            _chunkStore.UpsertDocumentChunks(docDto.Id, title, fullPath, workspaceId, docHash, records);
        }

        return true;
    }

    private void CollectSafeFiles(
        string root,
        string currentDir,
        GitIgnoreMatcher matcher,
        HashSet<string> visitedDirs,
        List<string> results,
        ref int skipped)
    {
        var dirInfo = _pathResolver.ResolveAndClassify(currentDir, root);
        if (dirInfo.IsL0Forbidden || dirInfo.IsUnresolvableReparsePoint || dirInfo.Zone != PathZone.L1Workspace)
        {
            skipped++;
            return;
        }

        if (!visitedDirs.Add(dirInfo.CanonicalPath))
        {
            return;
        }

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(currentDir);
        }
        catch
        {
            return;
        }

        foreach (var file in files)
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (matcher.IsIgnored(rel))
            {
                skipped++;
                continue;
            }

            var fileInfo = _pathResolver.ResolveAndClassify(file, root);
            if (fileInfo.IsL0Forbidden || fileInfo.IsUnresolvableReparsePoint || fileInfo.Zone != PathZone.L1Workspace)
            {
                skipped++;
                continue;
            }

            results.Add(file);
        }

        IEnumerable<string> dirs;
        try
        {
            dirs = Directory.EnumerateDirectories(currentDir);
        }
        catch
        {
            return;
        }

        foreach (var dir in dirs)
        {
            var rel = Path.GetRelativePath(root, dir).Replace('\\', '/');
            if (matcher.IsIgnored(rel))
            {
                skipped++;
                continue;
            }

            CollectSafeFiles(root, dir, matcher, visitedDirs, results, ref skipped);
        }
    }

    private static bool SameWorkspace(string? a, string? b)
        => (string.IsNullOrWhiteSpace(a) && string.IsNullOrWhiteSpace(b))
        || string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string BuildSnippet(string? heading, string content)
    {
        var trimmed = content.Trim().ReplaceLineEndings(" ");
        if (trimmed.Length > 220)
        {
            trimmed = string.Concat(trimmed.AsSpan(0, 220), "...");
        }
        return string.IsNullOrWhiteSpace(heading) ? trimmed : $"{heading} — {trimmed}";
    }

    private sealed class RrfCandidate(string docId, string title, string path, string snippet)
    {
        public string DocId { get; } = docId;
        public string Title { get; } = title;
        public string Path { get; } = path;
        public string Snippet { get; } = snippet;
        public double Score { get; set; }
    }
}
