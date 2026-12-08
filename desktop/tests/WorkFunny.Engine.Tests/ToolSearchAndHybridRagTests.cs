using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Memory;
using WorkFunny.Engine.Office;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Tests;

public sealed class ToolSearchAndHybridRagTests : IDisposable
{
    private readonly string _tempDir;

    public ToolSearchAndHybridRagTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"wf_t304_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task DeferredMode_TriggersAt30PlusTools_DropsFirstTurnTokensOver80Percent_AndUsesZeroEagerConnections()
    {
        Assert.False(ToolSearchIndex.ShouldUseDeferredMode(10, 3_000));
        Assert.True(ToolSearchIndex.ShouldUseDeferredMode(11, 100));
        Assert.True(ToolSearchIndex.ShouldUseDeferredMode(4, 3_001));

        var mcpPath = Path.Combine(_tempDir, "mcp.json");
        var catalogStore = new InMemoryMcpToolCatalogStore();
        await using var mcp = new McpManager(mcpPath, catalogStore);

        // Configure an enabled server with a bogus command to prove GetEnabledToolDefinitionsAsync
        // does NOT eagerly spawn or connect to it.
        mcp.SaveMcp(new McpSaveRequest(
            "github",
            "stdio",
            Command: "nonexistent-mcp-binary-should-not-run",
            Args: ["--stdio"],
            Enabled: true));

        var richSchema = """
            {
              "type": "object",
              "properties": {
                "repositoryOwner": { "type": "string", "description": "GitHub organization or owner handle" },
                "repositoryName": { "type": "string", "description": "Target repository slug" },
                "issueTitle": { "type": "string", "description": "Concise issue summary title" },
                "issueBody": { "type": "string", "description": "Detailed Markdown description and reproduction steps" },
                "labels": { "type": "array", "items": { "type": "string" }, "description": "Optional issue labels" },
                "assignees": { "type": "array", "items": { "type": "string" }, "description": "Optional assignee usernames" }
              },
              "required": ["repositoryOwner", "repositoryName", "issueTitle"]
            }
            """;

        var preCachedEntries = Enumerable.Range(1, 16)
            .Select(i => new McpToolCatalogEntry(
                McpManager.BuildQualifiedToolName("github", $"repo_action_{i}"),
                "github",
                $"repo_action_{i}",
                $"Performs GitHub repository action #{i} with full parameter validation and audit metadata.",
                richSchema,
                "hash",
                "repositoryOwner repositoryName issueTitle issueBody labels assignees",
                ReadOnlyHint: i % 2 == 0,
                DestructiveHint: false,
                DateTimeOffset.UtcNow))
            .ToList();
        mcp.RegisterCatalogEntries(preCachedEntries);

        mcp.RegisterInMemoryTools(
            "crm",
            Enumerable.Range(1, 16)
                .Select(i => (
                    $"customer_op_{i}",
                    $"Executes CRM customer operation #{i} for order reconciliation and billing lookup.",
                    (string?)richSchema))
                .ToArray());

        var defs = await mcp.GetEnabledToolDefinitionsAsync();
        Assert.Equal(32, defs.Count);
        Assert.Equal(0, mcp.ConnectedClientCount);
        Assert.True(mcp.ShouldUseDeferredMode());

        var fullTokens = ToolSearchIndex.EstimateSchemaTokens(defs);
        var zoneBInventory = mcp.BuildZoneBServerInventory();
        var toolSearchStub = new ToolDefinition(
            "function",
            new ToolFunctionDefinition(
                "tool_search",
                "Discover deferred MCP tools by keyword, select:<name>, or regex:<pattern>.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        query = new { type = "string" },
                        maxResults = new { type = "integer" }
                    },
                    required = new[] { "query" }
                }));

        var firstTurnDeferredTokens = (zoneBInventory.Length + 3) / 4
            + ToolSearchIndex.EstimateSchemaTokens([toolSearchStub]);

        var reductionRatio = (fullTokens - firstTurnDeferredTokens) / (double)fullTokens;
        Assert.True(reductionRatio >= 0.80, $"Expected >= 80% token reduction, got {reductionRatio:P1} ({firstTurnDeferredTokens}/{fullTokens}).");
        Assert.Contains("github (16)", zoneBInventory);
        Assert.Contains("crm (16)", zoneBInventory);
    }

    [Fact]
    public void ToolSearchIndex_SupportsEnglishCamelSnake_ChineseBigram_SelectExact_AndRegex_WithFieldWeights()
    {
        var entries = new[]
        {
            new McpToolCatalogEntry(
                "mcp__github__create_issue",
                "github",
                "create_issue",
                "Creates a new tracker item in a repository.",
                "{}",
                "h1",
                "owner repo title body",
                false,
                false,
                DateTimeOffset.UtcNow),
            new McpToolCatalogEntry(
                "mcp__docs__write_note",
                "docs",
                "write_note",
                "Used to create an issue summary note inside local markdown.",
                "{}",
                "h2",
                "path content",
                false,
                false,
                DateTimeOffset.UtcNow),
            new McpToolCatalogEntry(
                "mcp__finance__parseInvoiceOcr",
                "finance",
                "parseInvoiceOcr",
                "识别发票明细并核验税号金额，支持财务报表导出。",
                "{}",
                "h3",
                "invoiceImage taxCode amount",
                true,
                false,
                DateTimeOffset.UtcNow),
            new McpToolCatalogEntry(
                "mcp__excel__export_sheet",
                "excel",
                "export_sheet",
                "导出工作簿为表格文件。",
                "{}",
                "h4",
                "workbookPath sheetName",
                true,
                false,
                DateTimeOffset.UtcNow)
        };

        var index = new ToolSearchIndex(entries);

        // English snake_case & field weights (tool_name 3.5x > description 1.5x)
        var engHits = index.Search("create issue");
        Assert.NotEmpty(engHits);
        Assert.Equal("mcp__github__create_issue", engHits[0].Entry.QualifiedName);

        // Chinese bigram query
        var zhHits = index.Search("发票识别");
        Assert.NotEmpty(zhHits);
        Assert.Equal("mcp__finance__parseInvoiceOcr", zhHits[0].Entry.QualifiedName);

        // Single CJK character query fallback
        var singleCharHits = index.Search("票");
        Assert.Contains(singleCharHits, h => h.Entry.QualifiedName == "mcp__finance__parseInvoiceOcr");

        // Exact select:<name>
        var selectByToolName = index.Search("select:parseInvoiceOcr");
        Assert.Single(selectByToolName);
        Assert.Equal("mcp__finance__parseInvoiceOcr", selectByToolName[0].Entry.QualifiedName);

        var selectByQualified = index.Search("select:mcp__excel__export_sheet");
        Assert.Single(selectByQualified);
        Assert.Equal("export_sheet", selectByQualified[0].Entry.ToolName);

        // Regex search
        var regexHits = index.Search("regex:^parseInvoice.*");
        Assert.Single(regexHits);
        Assert.Equal("mcp__finance__parseInvoiceOcr", regexHits[0].Entry.QualifiedName);
    }

    [Fact]
    public void SessionToolActivationState_IsStrictlyMonotonicAppendOnly_AndCapsAt30()
    {
        var state = new SessionToolActivationState();

        Assert.True(state.TryActivate("mcp__s__tool_b"));
        Assert.True(state.TryActivate("mcp__s__tool_a"));
        // Duplicate must not reorder or duplicate
        Assert.False(state.TryActivate("mcp__s__tool_b"));
        Assert.Equal(["mcp__s__tool_b", "mcp__s__tool_a"], state.ActivatedDeferredTools);

        var batch = Enumerable.Range(1, 35).Select(i => $"mcp__s__extra_{i:D2}").ToList();
        var added = state.ActivateRange(batch);

        Assert.Equal(SessionToolActivationState.MaxActivatedTools, state.Count);
        Assert.Equal(28, added.Count);
        Assert.Equal("mcp__s__tool_b", state.ActivatedDeferredTools[0]);
        Assert.Equal("mcp__s__tool_a", state.ActivatedDeferredTools[1]);
        Assert.False(state.TryActivate("mcp__s__extra_35"));
    }

    [Fact]
    public void ToolSearchIndex_ReDoSPattern_TimesOutGracefullyWithoutHangingOrThrowing()
    {
        var entries = new[]
        {
            new McpToolCatalogEntry(
                "mcp__evil__backtrack",
                "evil",
                "backtrack",
                new string('a', 32) + "!",
                "{}",
                "h",
                "input",
                true,
                false,
                DateTimeOffset.UtcNow)
        };

        var index = new ToolSearchIndex(entries);
        var sw = Stopwatch.StartNew();
        var response = index.SearchDetailed("regex:(a+)+$");
        sw.Stop();

        Assert.Equal("regex", response.Mode);
        Assert.True(response.TimedOut);
        Assert.Empty(response.Hits);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"ReDoS protection took too long: {sw.Elapsed}");

        // Malformed regex also fails gracefully
        var invalid = index.SearchDetailed("regex:[unclosed");
        Assert.Empty(invalid.Hits);
        Assert.NotNull(invalid.Error);
    }

    [Fact]
    public async Task McpManager_UnpacksMultiBlockContent_AndThrowsToolExecutionExceptionOnIsError()
    {
        await using var mcp = new McpManager(Path.Combine(_tempDir, "mcp-exec.json"));
        mcp.RegisterInMemoryTools("multi", ("inspect", "Returns text, image, and embedded resource"), ("fail", "Fails with isError"));

        mcp.RegisterInMemoryToolExecutor("multi", (toolName, _, _) =>
        {
            if (toolName == "fail")
            {
                return Task.FromResult(new CallToolResult
                {
                    IsError = true,
                    Content = [new TextContentBlock { Text = "Upstream rate limit exceeded" }]
                });
            }

            return Task.FromResult(new CallToolResult
            {
                IsError = false,
                Content =
                [
                    new TextContentBlock { Text = "Summary line 1" },
                    ImageContentBlock.FromBytes(new byte[] { 1, 2, 3, 4 }, "image/png"),
                    new EmbeddedResourceBlock
                    {
                        Resource = new TextResourceContents
                        {
                            Uri = "file:///report.md",
                            MimeType = "text/markdown",
                            Text = "# Embedded Heading"
                        }
                    }
                ]
            });
        });

        var args = JsonDocument.Parse("{}").RootElement;
        var (handled, output) = await mcp.TryInvokeMcpToolAsync("mcp__multi__inspect", args);
        Assert.True(handled);
        Assert.Contains("Summary line 1", output);
        Assert.Contains("image/png", output);
        Assert.Contains("bytes=4", output);
        Assert.Contains("file:///report.md", output);
        Assert.Contains("# Embedded Heading", output);
        Assert.DoesNotContain("ModelContextProtocol.Protocol", output);

        var ex = await Assert.ThrowsAsync<ToolExecutionException>(
            () => mcp.TryInvokeMcpToolAsync("mcp__multi__fail", args));
        Assert.Equal(ToolErrorCode.MCP_UNAVAILABLE, ex.ErrorCode);
        Assert.Contains("Upstream rate limit exceeded", ex.Diagnostics);
    }

    [Fact]
    public void KnowledgeChunker_Produces400To600CharChunksWithOverlap_AndKnowledgeServiceSkipsUnchangedHashes()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# 第一章 架构设计");
        for (var i = 1; i <= 12; i++)
        {
            sb.AppendLine($"第 {i} 段描述本地知识库的分片流水线、中文二元分词器与增量哈希对比机制，确保每次索引稳定可靠且不重复计算向量嵌入。");
        }
        sb.AppendLine("## 第二章 混合检索");
        for (var i = 1; i <= 12; i++)
        {
            sb.AppendLine($"Paragraph {i}: Hybrid retrieval combines SQLite FTS5 BM25 scores with optional BGE vector similarity via RRF k=60 fusion.");
        }

        var chunker = new KnowledgeChunker();
        var chunks = chunker.ChunkDocument(sb.ToString());

        Assert.True(chunks.Count >= 3);
        for (var i = 0; i < chunks.Count; i++)
        {
            Assert.Equal(i, chunks[i].ChunkIndex);
            Assert.Equal(64, chunks[i].ContentHash.Length);
            Assert.False(string.IsNullOrWhiteSpace(chunks[i].SearchTokens));

            if (i < chunks.Count - 1)
            {
                Assert.InRange(chunks[i].Content.Length, 400, 600);
                // Verify overlap with next chunk
                var tailProbe = chunks[i].Content[^20..].Trim();
                Assert.Contains(tailProbe, chunks[i + 1].Content);
            }
            else
            {
                Assert.True(chunks[i].Content.Length <= 600);
            }
        }

        // Incremental hash skip in KnowledgeService
        var kbDir = Path.Combine(_tempDir, "kb");
        Directory.CreateDirectory(kbDir);
        var docAPath = Path.Combine(kbDir, "guide.md");
        var docBPath = Path.Combine(kbDir, "notes.md");
        File.WriteAllText(docAPath, sb.ToString());
        File.WriteAllText(docBPath, "# Notes\nInitial release notes for desktop engine.");

        var db = new AppDatabase(Path.Combine(_tempDir, "kb_inc.db"));
        var kb = new KnowledgeService(db);

        var firstRun = kb.IndexFolder(kbDir);
        Assert.Equal(2, firstRun.IndexedCount);

        var secondRun = kb.IndexFolder(kbDir);
        Assert.Equal(0, secondRun.IndexedCount);
        Assert.Equal(2, secondRun.SkippedCount);

        File.WriteAllText(docBPath, "# Notes\nUpdated release notes with new hybrid RAG pipeline.");
        var thirdRun = kb.IndexFolder(kbDir);
        Assert.Equal(1, thirdRun.IndexedCount);
        Assert.Equal(1, thirdRun.SkippedCount);
    }

    [Fact]
    public async Task HybridRag_RrfOutperformsKeywordOnlyOnSynonyms_AndDegradesToFts5WhenEmbeddingUnavailable()
    {
        var kbDir = Path.Combine(_tempDir, "hybrid_kb");
        Directory.CreateDirectory(kbDir);
        File.WriteAllText(Path.Combine(kbDir, "expense.md"), "# 财务制度\n员工申请差旅报销与发票核销流程，需在月底前提交电子凭证。");
        File.WriteAllText(Path.Combine(kbDir, "ops.md"), "# 运维手册\n生产服务器日常巡检步骤与磁盘告警处理规范。");

        var db = new AppDatabase(Path.Combine(_tempDir, "hybrid.db"));
        var mockBackend = new SynonymMockEmbeddingBackend();
        var embeddingSvc = new LocalEmbeddingService(mockBackend);
        var chunkStore = new InMemoryKnowledgeChunkStore();
        var kb = new KnowledgeService(db, chunkStore: chunkStore, embeddingService: embeddingSvc);

        var idxResult = await kb.IndexFolderAsync(kbDir);
        Assert.Equal(2, idxResult.IndexedCount);

        // Query has ZERO literal keyword overlap with "差旅报销与发票核销流程"
        const string synonymQuery = "出差打车费如何核准";
        var keywordOnlyHits = kb.Search(synonymQuery);
        Assert.Empty(keywordOnlyHits);

        var hybridHits = await kb.SearchHybridAsync(synonymQuery, limit: 5);
        Assert.NotEmpty(hybridHits);
        Assert.Equal("expense.md", hybridHits[0].Title);
        Assert.Equal(1.0 / (KnowledgeService.RrfK + 1), hybridHits[0].Rank, precision: 6);

        // Now verify graceful degradation when bge-small-zh-v1.5 is NOT installed
        var missingModelsRoot = Path.Combine(_tempDir, "missing_models");
        var unavailableEmbedding = new LocalEmbeddingService(missingModelsRoot);
        Assert.False(unavailableEmbedding.IsAvailable);
        Assert.Null(await unavailableEmbedding.EmbedAsync("差旅报销"));

        var degradedKb = new KnowledgeService(
            new AppDatabase(Path.Combine(_tempDir, "degraded.db")),
            embeddingService: unavailableEmbedding);
        degradedKb.IndexFolder(kbDir);

        var degradedHits = await degradedKb.SearchHybridAsync("差旅报销", limit: 5);
        Assert.NotEmpty(degradedHits);
        Assert.Equal("expense.md", degradedHits[0].Title);

        // Verify OnnxModelProbeEmbeddingBackend + vector serialization helpers
        var modelDir = Path.Combine(missingModelsRoot, OnnxModelProbeEmbeddingBackend.ModelFolderName);
        Directory.CreateDirectory(modelDir);
        File.WriteAllBytes(Path.Combine(modelDir, "model.onnx"), [1, 2, 3]);
        File.WriteAllText(Path.Combine(modelDir, "vocab.txt"), "token");
        var probeNoBridge = new OnnxModelProbeEmbeddingBackend(missingModelsRoot);
        Assert.True(probeNoBridge.HasModelFiles);
        Assert.False(probeNoBridge.IsAvailable);

        var rawVec = new float[] { 0.6f, 0.8f, 0.0f };
        var bytes = LocalEmbeddingService.SerializeEmbedding(rawVec);
        var roundTrip = LocalEmbeddingService.DeserializeEmbedding(bytes);
        Assert.Equal(rawVec, roundTrip);
        Assert.Equal(1.0, LocalEmbeddingService.CosineSimilarity(rawVec, roundTrip), precision: 5);
    }

    [Fact]
    public async Task MemoryExtractionWorker_EnforcesGates_SupersedeAudit_FeedbackBoost_Dreaming_AndCleanDispose()
    {
        var db = new AppDatabase(Path.Combine(_tempDir, "mem_worker.db"));
        var memory = new MemoryService(db);
        var now = new DateTimeOffset(2026, 12, 02, 10, 0, 0, TimeSpan.Zero);

        var missingFilePath = Path.Combine(_tempDir, "does_not_exist_report.xlsx");

        // 1. Seed initial active memory to be superseded later
        var oldRecord = new MemoryEvolutionRecord(
            Id: "mem-old-db",
            Category: CanonicalMemoryCategories.ProjectContext,
            Scope: MemoryScopes.Workspace,
            Status: MemoryStatuses.Active,
            SubjectKey: "db_engine",
            Title: "Database Engine",
            Content: "Project uses MySQL 8.0 for primary storage.",
            Confidence: 0.9,
            WorkspaceId: "ws-1",
            SupersededBy: null,
            EffectiveDate: null,
            EvidenceJson: null,
            HitCount: 0,
            LastHitAt: null,
            SearchTokens: MemoryService.BuildSearchTokens("Database Engine", "Project uses MySQL 8.0 for primary storage.", "db_engine"),
            CreatedAt: now.AddDays(-5),
            UpdatedAt: now.AddDays(-5));
        memory.SaveEvolutionRecord(oldRecord);

        // Verify legacy category normalization
        Assert.Equal(CanonicalMemoryCategories.UserProfile, MemoryService.NormalizeCategory(MemoryCategories.Preference));
        Assert.Equal(CanonicalMemoryCategories.EntityReference, MemoryService.NormalizeCategory(MemoryCategories.Fact));
        Assert.Equal(CanonicalMemoryCategories.ProjectContext, MemoryService.NormalizeCategory(MemoryCategories.Project));

        await using var worker = new MemoryExtractionWorker(memory, (job, _) =>
        {
            IReadOnlyList<MemoryCandidateOp> ops =
            [
                // Rejected: confidence < 0.6
                new(MemoryOpKind.Add, CanonicalMemoryCategories.EntityReference, "low_conf", "Low confidence", "Maybe prefers tabs", 0.59),
                // Rejected: OpenAI key secret
                new(MemoryOpKind.Add, CanonicalMemoryCategories.EntityReference, "secret1", "API Key", "Use key sk-proj-abcdef1234567890", 0.95),
                // Rejected: GitHub token
                new(MemoryOpKind.Add, CanonicalMemoryCategories.EntityReference, "secret2", "Token", "ghp_1234567890abcdefghij", 0.95),
                // Rejected: AWS AKIA + password= + PEM
                new(MemoryOpKind.Add, CanonicalMemoryCategories.EntityReference, "secret3", "AWS", "AKIAIOSFODNN7EXAMPLE password=supersecret", 0.95),
                new(MemoryOpKind.Add, CanonicalMemoryCategories.EntityReference, "secret4", "PEM", "-----BEGIN PRIVATE KEY-----", 0.95),
                // Rejected: 18-digit Chinese ID & 16-digit bank card
                new(MemoryOpKind.Add, CanonicalMemoryCategories.UserProfile, "id_card", "ID", "身份证号 11010119900101123X", 0.95),
                new(MemoryOpKind.Add, CanonicalMemoryCategories.UserProfile, "bank_card", "Card", "银行卡 6222020200012345678", 0.95),

                // Valid #1: SUPERSEDE old db_engine record
                new(MemoryOpKind.Supersede, CanonicalMemoryCategories.ProjectContext, "db_engine", "Database Engine", "Project uses SQLite FTS5 for primary storage.", 0.92, TargetMemoryId: "mem-old-db"),
                // Valid #2: feedback_rule (3.0x weight)
                new(MemoryOpKind.Add, CanonicalMemoryCategories.FeedbackRule, "rule_sqlite", "SQLite Rule", "Always run SQLite migrations inside a transaction for primary storage.", 0.90, Scope: MemoryScopes.Global),
                // Valid #3: relative date record for Dreaming normalization
                new(MemoryOpKind.Add, CanonicalMemoryCategories.ProjectContext, "rel_date", "Deploy note", "昨天 completed primary storage benchmark", 0.85),
                // Valid #4: missing path pointer for Dreaming stale check
                new(MemoryOpKind.Add, CanonicalMemoryCategories.EntityReference, "missing_ref", "Missing Report", $"See {missingFilePath} for audit details", 0.85),
                // Valid #5: entity_reference (hits 5/turn cap!)
                new(MemoryOpKind.Add, CanonicalMemoryCategories.EntityReference, "cap_5", "Fifth item", "Fifth persisted item in this turn.", 0.80),
                // Exceeds 5/turn cap -> rejected!
                new(MemoryOpKind.Add, CanonicalMemoryCategories.EntityReference, "cap_6", "Sixth item", "Sixth item must be capped out.", 0.95)
            ];
            return Task.FromResult(ops);
        });

        await worker.EnqueueAsync(new MemoryExtractionJob(
            "sess-1",
            "turn-1",
            "ws-1",
            "We migrated to SQLite FTS5",
            "Noted.",
            now));

        await worker.WaitForIdleAsync();

        Assert.Equal(1, worker.ProcessedJobsCount);
        Assert.Equal(5, worker.PersistedOpsCount);
        Assert.Equal(8, worker.RejectedOpsCount);

        // Verify SUPERSEDE audit chain
        var oldAfter = memory.GetEvolutionRecord("mem-old-db");
        Assert.NotNull(oldAfter);
        Assert.Equal(MemoryStatuses.Superseded, oldAfter.Status);
        Assert.False(string.IsNullOrWhiteSpace(oldAfter.SupersededBy));

        var newAfter = memory.GetEvolutionRecord(oldAfter.SupersededBy!);
        Assert.NotNull(newAfter);
        Assert.Equal(MemoryStatuses.Active, newAfter.Status);
        Assert.Contains("SQLite FTS5", newAfter.Content);

        // Verify sixth capped item was not persisted
        var activeAll = memory.ListEvolutionRecords("ws-1", MemoryStatuses.Active);
        Assert.DoesNotContain(activeAll, m => m.SubjectKey == "cap_6");
        Assert.DoesNotContain(activeAll, m => m.Content.Contains("sk-proj", StringComparison.Ordinal));
        Assert.DoesNotContain(activeAll, m => m.Content.Contains("11010119900101123X", StringComparison.Ordinal));
        Assert.DoesNotContain(activeAll, m => m.Content.Contains("6222020200012345678", StringComparison.Ordinal));

        // Verify feedback_rule 3.0x weighting beats equal/similar project_context
        var weightedHits = memory.SearchWeighted("primary storage", "ws-1", limit: 10);
        Assert.True(weightedHits.Count >= 2);
        Assert.Equal(CanonicalMemoryCategories.FeedbackRule, weightedHits[0].Memory.Category);
        Assert.Equal(3.0, weightedHits[0].CategoryWeight);
        Assert.DoesNotContain(weightedHits, h => h.Memory.Id == "mem-old-db");

        // Verify Zone B Frozen Memory Index excludes superseded and stays <= 2500 chars
        var frozenIndex = memory.BuildFrozenMemoryIndex("ws-1");
        Assert.DoesNotContain("MySQL 8.0", frozenIndex);
        Assert.Contains("SQLite FTS5", frozenIndex);
        Assert.True(frozenIndex.Length <= 2_500);

        // Seed duplicate & 95-day cold record for Dreaming consolidation
        memory.SaveEvolutionRecord(new MemoryEvolutionRecord(
            Id: "mem-dup-1",
            Category: CanonicalMemoryCategories.EntityReference,
            Scope: MemoryScopes.Workspace,
            Status: MemoryStatuses.Active,
            SubjectKey: "cap_5",
            Title: "Fifth item",
            Content: "Fifth persisted item in this turn.",
            Confidence: 0.70,
            WorkspaceId: "ws-1",
            SupersededBy: null,
            EffectiveDate: null,
            EvidenceJson: null,
            HitCount: 1,
            LastHitAt: now,
            SearchTokens: MemoryService.BuildSearchTokens("Fifth item", "Fifth persisted item in this turn.", "cap_5"),
            CreatedAt: now,
            UpdatedAt: now));

        memory.SaveEvolutionRecord(new MemoryEvolutionRecord(
            Id: "mem-cold-old",
            Category: CanonicalMemoryCategories.EntityReference,
            Scope: MemoryScopes.Workspace,
            Status: MemoryStatuses.Active,
            SubjectKey: "cold_item",
            Title: "Cold item",
            Content: "Old note untouched for over 90 days.",
            Confidence: 0.85,
            WorkspaceId: "ws-1",
            SupersededBy: null,
            EffectiveDate: null,
            EvidenceJson: null,
            HitCount: 0,
            LastHitAt: null,
            SearchTokens: "cold item",
            CreatedAt: now.AddDays(-95),
            UpdatedAt: now.AddDays(-95)));

        var dreamResult = await worker.RunDreamingConsolidationAsync("ws-1", nowOverride: now, pathExistsOverride: null);
        Assert.Equal(1, dreamResult.RelativeDatesNormalized);
        Assert.Equal(1, dreamResult.StalePathsMarked);
        Assert.Equal(1, dreamResult.DuplicatesMerged);
        Assert.Equal(1, dreamResult.ColdMemoriesArchived);

        var activeAfterDream = memory.ListEvolutionRecords("ws-1", MemoryStatuses.Active);
        var normalizedRel = activeAfterDream.Single(m => m.SubjectKey == "rel_date");
        Assert.Contains("2026-12-01", normalizedRel.Content);
        Assert.Equal("2026-12-01", normalizedRel.EffectiveDate);

        var coldRecord = memory.GetEvolutionRecord("mem-cold-old");
        Assert.Equal(MemoryStatuses.Archived, coldRecord?.Status);

        var dupRecord = memory.GetEvolutionRecord("mem-dup-1");
        Assert.Equal(MemoryStatuses.Superseded, dupRecord?.Status);

        var missingRef = memory.ListEvolutionRecords("ws-1", MemoryStatuses.Archived)
            .Single(m => m.SubjectKey == "missing_ref");
        Assert.Contains("[stale_path]", missingRef.Content);

        // Verify clean DisposeAsync with zero exceptions
        await worker.DisposeAsync();
        await worker.DisposeAsync();
    }

    [Fact]
    public async Task SensitiveMemoryGuard_BlocksChineseAdjacentSecretsAndPii_InBothExtractionWorkerAndMemoryServiceSave()
    {
        var db = new AppDatabase(Path.Combine(_tempDir, "sec_mem.db"));
        var memory = new MemoryService(db, evolutionStore: db);

        var sensitivePayloads = new[]
        {
            "密钥sk-proj-abcdef1234567890请保存",
            "令牌ghp_1234567890abcdefghij已配置",
            "登录password=supersecret123",
            "配置sk_live_1234567890abcdef成功",
            "凭证github_pat_11AAAAAA0123456789abcdef有效",
            "通知机器人xoxb-1234567890-abcdef123456",
            "手机号13812345678请勿外传",
            "令牌eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3OCJ9.sig123456",
            "数据库连接https://admin:secretpass@db.internal:5432/prod",
            "密钥：abc123456"
        };

        foreach (var payload in sensitivePayloads)
        {
            Assert.True(MemoryExtractionWorker.ContainsSensitiveData(payload, out var reason), $"Expected sensitive detection for: {payload}");
            Assert.False(string.IsNullOrWhiteSpace(reason));
            Assert.Throws<ArgumentException>(() => memory.Save(new MemorySaveRequest(null, MemoryCategories.Fact, payload, "ws-sec")));
        }

        // Verify EvidenceJson is also scanned by MemoryExtractionWorker
        await using var worker = new MemoryExtractionWorker(memory, (_, _) =>
        {
            IReadOnlyList<MemoryCandidateOp> ops =
            [
                new(MemoryOpKind.Add, CanonicalMemoryCategories.EntityReference, "ev_secret", "Normal title", "Normal safe content", 0.95,
                    EvidenceJson: "{\"raw\":\"令牌ghp_1234567890abcdefghij已配置\"}"),
                new(MemoryOpKind.Add, CanonicalMemoryCategories.EntityReference, "zh_adj", "Key", "密钥sk-proj-abcdef1234567890请保存", 0.95),
                new(MemoryOpKind.Add, CanonicalMemoryCategories.EntityReference, "benign_ok", "Safe Note", "项目使用 SQLite FTS5，端口 8080", 0.95)
            ];
            return Task.FromResult(ops);
        });

        await worker.EnqueueAsync(new MemoryExtractionJob("s1", "t1", "ws-sec", "u", "a", DateTimeOffset.UtcNow));
        await worker.WaitForIdleAsync();

        Assert.Equal(1, worker.PersistedOpsCount);
        Assert.Equal(2, worker.RejectedOpsCount);

        var saved = memory.ListEvolutionRecords("ws-sec", MemoryStatuses.Active);
        Assert.Single(saved);
        Assert.Equal("benign_ok", saved[0].SubjectKey);
    }

    [Fact]
    public void KnowledgeChunker_RejectsInvalidOverlapCombinations_AndTerminatesCleanlyOnTightBoundaries()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new KnowledgeChunker(50, 50, 50, 48));
        Assert.Throws<ArgumentOutOfRangeException>(() => new KnowledgeChunker(100, 150, 200, 100));

        // Tightest valid boundary (50, 50, 50, 46) must strictly consume remaining without infinite loop / OOM
        var tightChunker = new KnowledgeChunker(50, 50, 50, 46);
        var text = string.Join("\n\n", Enumerable.Range(1, 30).Select(i => $"第{i}段连续无空格长文本ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789测试边界收敛"));
        var chunks = tightChunker.ChunkDocument(text);

        Assert.NotEmpty(chunks);
        Assert.All(chunks, c => Assert.True(c.Content.Length <= 50));
    }

    [Fact]
    public async Task SqliteKnowledgeBase_EnforcesWorkspaceIsolation_SingleCharCjk_PptxAndOrphanCleanup()
    {
        var db = new AppDatabase(Path.Combine(_tempDir, "kb_real.db"));
        var kb = new KnowledgeService(db, chunkStore: db);

        var dirA = Path.Combine(_tempDir, "ws_a");
        var dirB = Path.Combine(_tempDir, "ws_b");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);

        var fileKeep = Path.Combine(dirA, "travel.md");
        var fileDelete = Path.Combine(dirA, "old_note.md");
        var fileEmptyLater = Path.Combine(dirA, "emptied.md");
        var fileIgnoreLater = Path.Combine(dirA, "ignored_later.md");
        var filePptx = Path.Combine(dirA, "roadmap.pptx");
        var fileB = Path.Combine(dirB, "secret_b.md");

        File.WriteAllText(fileKeep, "# 差旅报销\n出差打车费凭电子发票核销。");
        File.WriteAllText(fileDelete, "# 过期文档\n即将被删除的旧文件。");
        File.WriteAllText(fileEmptyLater, "# 临时草稿\n稍后将被清空的内容。");
        File.WriteAllText(fileIgnoreLater, "# 即将忽略\n稍后加入 gitignore 的文件。");
        new OfficeEngine().WritePptx(filePptx, [new PptxSlideSpec("季度路线图", ["完成混合检索优化"])]);
        File.WriteAllText(fileB, "# 机密计划\n仅属于工作区B的独占暗号 XylophoneVault。");

        var resA = await kb.IndexFolderAsync(dirA, "ws-a");
        var resB = await kb.IndexFolderAsync(dirB, "ws-b");
        Assert.Equal(5, resA.IndexedCount);
        Assert.Equal(1, resB.IndexedCount);

        // Cross-workspace isolation (hybrid + fallback FTS)
        Assert.Empty(await kb.SearchHybridAsync("XylophoneVault", limit: 10, workspaceId: "ws-a"));
        Assert.Empty(kb.Search("XylophoneVault", limit: 10, workspaceId: "ws-a"));
        Assert.NotEmpty(await kb.SearchHybridAsync("XylophoneVault", limit: 10, workspaceId: "ws-b"));

        // PPTX was indexed and searchable
        var pptxHits = await kb.SearchHybridAsync("混合检索优化", limit: 5, workspaceId: "ws-a");
        Assert.Contains(pptxHits, h => h.Title == "roadmap.pptx");

        // Single-character CJK search on real SQLite
        var singleCjkHits = await kb.SearchHybridAsync("车", limit: 5, workspaceId: "ws-a");
        Assert.Contains(singleCjkHits, h => h.Title == "travel.md");

        // Malformed / NUL / overly long FTS queries do not throw SqliteException
        Assert.Empty(db.SearchBm25("a\0b \"\"\" ***", 10, "ws-a"));
        Assert.Empty(db.SearchKnowledge("a\0b \"\"\" ***", 10, "ws-a"));
        var longQuery = string.Join(' ', Enumerable.Range(1, 60).Select(i => $"tok{i}"));
        _ = db.SearchBm25(longQuery, 10, "ws-a");
        _ = db.SearchKnowledge(longQuery, 10, "ws-a");

        // Delete, empty, and gitignore files, then re-index -> stale docs & orphan chunks cleaned up
        File.Delete(fileDelete);
        File.WriteAllText(fileEmptyLater, string.Empty);
        File.WriteAllText(Path.Combine(dirA, ".gitignore"), "ignored_later.md\n");

        await kb.IndexFolderAsync(dirA, "ws-a");

        var remainingDocs = db.ListKnowledgeDocs().Where(d => d.WorkspaceId == "ws-a").ToList();
        Assert.Equal(2, remainingDocs.Count);
        Assert.DoesNotContain(remainingDocs, d => d.Path.EndsWith("old_note.md", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(remainingDocs, d => d.Path.EndsWith("emptied.md", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(remainingDocs, d => d.Path.EndsWith("ignored_later.md", StringComparison.OrdinalIgnoreCase));

        var remainingChunks = db.ListAllChunks("ws-a");
        Assert.All(remainingChunks, c =>
        {
            Assert.False(c.Path.EndsWith("old_note.md", StringComparison.OrdinalIgnoreCase));
            Assert.False(c.Path.EndsWith("emptied.md", StringComparison.OrdinalIgnoreCase));
            Assert.False(c.Path.EndsWith("ignored_later.md", StringComparison.OrdinalIgnoreCase));
        });
    }

    [Fact]
    public async Task SqliteMemoryEvolution_HandlesSupersedeResave_RuleCollision_ZeroFtsGhosts_AndDreamingSafeguards()
    {
        var dbPath = Path.Combine(_tempDir, "mem_evolution_real.db");
        var db = new AppDatabase(dbPath);
        var memory = new MemoryService(db, evolutionStore: db);

        // 1. Two distinct rules sharing the same first 7+ Chinese chars do NOT collide or overwrite each other
        memory.Save(new MemorySaveRequest(null, CanonicalMemoryCategories.FeedbackRule, "禁止硬编码环境变量配置方案甲", "ws-1"));
        memory.Save(new MemorySaveRequest(null, CanonicalMemoryCategories.FeedbackRule, "禁止硬编码环境变量配置方案乙", "ws-1"));

        var rules = memory.ListEvolutionRecords("ws-1", MemoryStatuses.Active)
            .Where(r => r.Category == CanonicalMemoryCategories.FeedbackRule)
            .ToList();
        Assert.Equal(2, rules.Count);

        // 2. Re-saving a previously superseded memory ID does NOT crash on uq_memories_active_subject and leaves zero FTS ghost rows
        var m1 = memory.SaveEvolutionRecord(new MemoryEvolutionRecord(
            Id: "m-resave-1",
            Category: CanonicalMemoryCategories.ProjectContext,
            Scope: MemoryScopes.Workspace,
            Status: MemoryStatuses.Active,
            SubjectKey: "deploy:endpoint",
            Title: "Endpoint",
            Content: "Old endpoint token AlphaEndpoint",
            Confidence: 0.9,
            WorkspaceId: "ws-1",
            SupersededBy: null,
            EffectiveDate: null,
            EvidenceJson: null,
            HitCount: 0,
            LastHitAt: null,
            SearchTokens: string.Empty,
            CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow));

        memory.SupersedeMemory(m1.Id, m1 with
        {
            Id = "m-resave-2",
            Content = "New endpoint token BetaEndpoint",
            UpdatedAt = DateTimeOffset.UtcNow.AddSeconds(1)
        });

        // Re-save m-resave-1 via SaveMemory (must supersede m-resave-2 atomically without unique index crash)
        var reSaved = memory.Save(new MemorySaveRequest("m-resave-1", MemoryCategories.Project, "Restored endpoint GammaEndpoint", "ws-1"));
        Assert.Equal("m-resave-1", reSaved.Id);
        Assert.Equal(MemoryStatuses.Superseded, memory.GetEvolutionRecord("m-resave-2")?.Status);

        // Verify zero FTS ghost rows for m-resave-2
        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var ftsCmd = conn.CreateCommand();
            ftsCmd.CommandText = "SELECT COUNT(*) FROM memories_fts WHERE memory_id = 'm-resave-2';";
            var ghostCount = Convert.ToInt64(ftsCmd.ExecuteScalar());
            Assert.Equal(0, ghostCount);
        }

        // 3. Cross-workspace TargetMemoryId overwrite is rejected in FindTargetRecord, and Dreaming safeguards hold
        var now = new DateTimeOffset(2026, 12, 05, 10, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 05)));
        memory.SaveEvolutionRecord(new MemoryEvolutionRecord(
            Id: "ws1-protected",
            Category: CanonicalMemoryCategories.ProjectContext,
            Scope: MemoryScopes.Workspace,
            Status: MemoryStatuses.Active,
            SubjectKey: "ws1:key",
            Title: "WS1 Secret",
            Content: "WS1 original setting",
            Confidence: 0.9,
            WorkspaceId: "ws-1",
            SupersededBy: null,
            EffectiveDate: null,
            EvidenceJson: null,
            HitCount: 0,
            LastHitAt: null,
            SearchTokens: string.Empty,
            CreatedAt: now,
            UpdatedAt: now));

        memory.SaveEvolutionRecord(new MemoryEvolutionRecord(
            Id: "api-route-mem",
            Category: CanonicalMemoryCategories.EntityReference,
            Scope: MemoryScopes.Workspace,
            Status: MemoryStatuses.Active,
            SubjectKey: "billing:route",
            Title: "Billing API",
            Content: "调用 /api/v1/billing 接口查询账单状态",
            Confidence: 0.9,
            WorkspaceId: "ws-2",
            SupersededBy: null,
            EffectiveDate: null,
            EvidenceJson: null,
            HitCount: 0,
            LastHitAt: null,
            SearchTokens: string.Empty,
            CreatedAt: now,
            UpdatedAt: now));

        memory.SaveEvolutionRecord(new MemoryEvolutionRecord(
            Id: "daqiantian-mem",
            Category: CanonicalMemoryCategories.ProjectContext,
            Scope: MemoryScopes.Workspace,
            Status: MemoryStatuses.Active,
            SubjectKey: "bench:daqiantian",
            Title: "Benchmark",
            Content: "大前天完成了数据库压测",
            Confidence: 0.9,
            WorkspaceId: "ws-2",
            SupersededBy: null,
            EffectiveDate: null,
            EvidenceJson: null,
            HitCount: 0,
            LastHitAt: null,
            SearchTokens: string.Empty,
            CreatedAt: now,
            UpdatedAt: now));

        memory.SaveEvolutionRecord(new MemoryEvolutionRecord(
            Id: "idle-feedback-rule",
            Category: CanonicalMemoryCategories.FeedbackRule,
            Scope: MemoryScopes.Workspace,
            Status: MemoryStatuses.Active,
            SubjectKey: "rule:evergreen",
            Title: "Evergreen Rule",
            Content: "今天或昨天提交前都必须跑单测",
            Confidence: 0.95,
            WorkspaceId: "ws-2",
            SupersededBy: null,
            EffectiveDate: null,
            EvidenceJson: null,
            HitCount: 0,
            LastHitAt: null,
            SearchTokens: string.Empty,
            CreatedAt: now.AddDays(-120),
            UpdatedAt: now.AddDays(-120)));

        await using var worker = new MemoryExtractionWorker(memory, (_, _) =>
        {
            IReadOnlyList<MemoryCandidateOp> ops =
            [
                new(MemoryOpKind.Supersede, CanonicalMemoryCategories.ProjectContext, "ws2:hijack", "Hijack", "Hijacked by ws-2", 0.95,
                    Scope: MemoryScopes.Workspace, TargetMemoryId: "ws1-protected")
            ];
            return Task.FromResult(ops);
        });

        await worker.EnqueueAsync(new MemoryExtractionJob("s2", "t2", "ws-2", "u", "a", now));
        await worker.WaitForIdleAsync();

        // ws1-protected must NOT be superseded by ws-2 job
        Assert.Equal(MemoryStatuses.Active, memory.GetEvolutionRecord("ws1-protected")?.Status);

        var dream = await worker.RunDreamingConsolidationAsync("ws-2", nowOverride: now, pathExistsOverride: _ => false);

        // /api/v1/billing must NOT be marked [stale_path]
        var apiRouteAfter = memory.GetEvolutionRecord("api-route-mem");
        Assert.NotNull(apiRouteAfter);
        Assert.Equal(MemoryStatuses.Active, apiRouteAfter.Status);
        Assert.DoesNotContain("[stale_path]", apiRouteAfter.Content);

        // 大前天 resolved to 2026-12-02 (not "大2026-12-03")
        var daqiantianAfter = memory.GetEvolutionRecord("daqiantian-mem");
        Assert.NotNull(daqiantianAfter);
        Assert.Contains("2026-12-02", daqiantianAfter.Content);
        Assert.DoesNotContain("大2026", daqiantianAfter.Content);

        // feedback_rule survives 120 days idle AND keeps its relative time words untouched
        var evergreenAfter = memory.GetEvolutionRecord("idle-feedback-rule");
        Assert.NotNull(evergreenAfter);
        Assert.Equal(MemoryStatuses.Active, evergreenAfter.Status);
        Assert.Equal("今天或昨天提交前都必须跑单测", evergreenAfter.Content);
        Assert.Equal(0, dream.ColdMemoriesArchived);
    }

    [Fact]
    public async Task MemoryExtractionWorker_DropOldestCompletesWaitForIdle_AndDisposeHonorsBoundedTimeout()
    {
        var db = new AppDatabase(Path.Combine(_tempDir, "worker_drop.db"));
        var memory = new MemoryService(db, evolutionStore: db);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var dropWorker = new MemoryExtractionWorker(
            memory,
            async (job, _) =>
            {
                firstStarted.TrySetResult();
                await gate.Task.ConfigureAwait(false);
                return [];
            },
            channelCapacity: 2);

        Assert.True(dropWorker.TryEnqueue(new MemoryExtractionJob("s", "t0", null, "u0", "a0", DateTimeOffset.UtcNow)));
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Overflow bounded channel (capacity 2) with 10 jobs -> DropOldest triggers itemDropped callback
        for (var i = 1; i <= 10; i++)
        {
            Assert.True(dropWorker.TryEnqueue(new MemoryExtractionJob("s", $"t{i}", null, $"u{i}", $"a{i}", DateTimeOffset.UtcNow)));
        }

        gate.SetResult();
        await dropWorker.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(dropWorker.ProcessedJobsCount <= 3);

        // Non-cooperative extractor ignoring CancellationToken must NOT hang DisposeAsync
        var hungStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hungWorker = new MemoryExtractionWorker(
            memory,
            async (_, _) =>
            {
                hungStarted.TrySetResult();
                await Task.Delay(TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false);
                return [];
            },
            channelCapacity: 4,
            shutdownTimeout: TimeSpan.FromMilliseconds(350));

        Assert.True(hungWorker.TryEnqueue(new MemoryExtractionJob("s", "hung", null, "u", "a", DateTimeOffset.UtcNow)));
        await hungStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var sw = Stopwatch.StartNew();
        await hungWorker.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2.5), $"DisposeAsync exceeded bounded timeout: {sw.Elapsed}");
    }

    [Fact]
    public async Task McpManager_ConcurrentConnectSpawnsOnce_EvictsFaultedClient_ScrubsEnv_AndThrowsOnMissingOrDisabled()
    {
        var mcpPath = Path.Combine(_tempDir, "mcp_conc.json");
        var db = new AppDatabase(Path.Combine(_tempDir, "mcp_conc.db"));

        var connectCalls = 0;
        var failNextToolCall = false;

        await using var mcp = new McpManager(mcpPath, catalogStore: db)
        {
            ConnectClientOverride = async (server, ct) =>
            {
                Interlocked.Increment(ref connectCalls);
                await Task.Delay(50, ct).ConfigureAwait(false);
                var transport = new InMemoryTestClientTransport(
                    server.Name,
                    () => failNextToolCall);
                return await McpClient.CreateAsync(transport, cancellationToken: ct).ConfigureAwait(false);
            }
        };

        mcp.SaveMcp(new McpSaveRequest("demo", "stdio", Command: "dummy-cmd", Args: ["--stdio"], Enabled: true));
        mcp.RegisterCatalogEntries(
        [
            new McpToolCatalogEntry(
                McpManager.BuildQualifiedToolName("demo", "ping"),
                "demo",
                "ping",
                "Ping tool",
                "{}",
                "h",
                string.Empty,
                true,
                false,
                DateTimeOffset.UtcNow)
        ]);

        // 8 concurrent invocations must connect ONLY ONCE via per-server SemaphoreSlim
        var emptyArgs = JsonDocument.Parse("{}").RootElement;
        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => mcp.TryInvokeMcpToolAsync("mcp__demo__ping", emptyArgs)));

        Assert.All(results, r =>
        {
            Assert.True(r.Handled);
            Assert.Equal("pong", r.Output);
        });
        Assert.Equal(1, connectCalls);
        Assert.Equal(1, mcp.ConnectedClientCount);

        // Fault during invocation evicts & disposes dead client so next call reconnects
        failNextToolCall = true;
        await Assert.ThrowsAnyAsync<Exception>(() => mcp.TryInvokeMcpToolAsync("mcp__demo__ping", emptyArgs));
        Assert.Equal(0, mcp.ConnectedClientCount);

        failNextToolCall = false;
        var recovered = await mcp.TryInvokeMcpToolAsync("mcp__demo__ping", emptyArgs);
        Assert.Equal("pong", recovered.Output);
        Assert.Equal(2, connectCalls);
        Assert.Equal(1, mcp.ConnectedClientCount);

        // SaveMcp disabling server invalidates catalog & throws ToolExecutionException on invoke
        mcp.SaveMcp(new McpSaveRequest("demo", "stdio", Command: "dummy-cmd", Args: ["--stdio"], Enabled: false));
        Assert.Empty(mcp.GetCatalogEntries());
        Assert.Equal(0, mcp.ConnectedClientCount);
        var disabledEx = await Assert.ThrowsAsync<ToolExecutionException>(() => mcp.TryInvokeMcpToolAsync("mcp__demo__ping", emptyArgs));
        Assert.Equal(ToolErrorCode.MCP_UNAVAILABLE, disabledEx.ErrorCode);

        // Missing MCP server also throws ToolExecutionException
        var missingEx = await Assert.ThrowsAsync<ToolExecutionException>(() => mcp.TryInvokeMcpToolAsync("mcp__missing__op", emptyArgs));
        Assert.Equal(ToolErrorCode.MCP_UNAVAILABLE, missingEx.ErrorCode);

        // EnvironmentScrubber removes sensitive host vars (explicitly mapped to null for StdioClientTransport)
        var prevSecret = Environment.GetEnvironmentVariable("WORKFUNNY_TEST_SECRET");
        var prevApiKey = Environment.GetEnvironmentVariable("TEST_HOST_API_KEY");
        try
        {
            Environment.SetEnvironmentVariable("WORKFUNNY_TEST_SECRET", "top-secret");
            Environment.SetEnvironmentVariable("TEST_HOST_API_KEY", "sk-host-secret");
            var scrubbed = McpManager.BuildScrubbedStdioEnvironment(new Dictionary<string, string>
            {
                ["NODE_ENV"] = "production"
            });

            Assert.Equal("production", scrubbed["NODE_ENV"]);
            Assert.True(scrubbed.TryGetValue("WORKFUNNY_TEST_SECRET", out var wfVal) && wfVal is null);
            Assert.True(scrubbed.TryGetValue("TEST_HOST_API_KEY", out var apiVal) && apiVal is null);
        }
        finally
        {
            Environment.SetEnvironmentVariable("WORKFUNNY_TEST_SECRET", prevSecret);
            Environment.SetEnvironmentVariable("TEST_HOST_API_KEY", prevApiKey);
        }
    }

    [Fact]
    public async Task ToolSearchIndex_And_LocalEmbeddingService_Hardening()
    {
        var index = new ToolSearchIndex(
        [
            new McpToolCatalogEntry("mcp__s__a", null!, null!, null!, "{}", "h", null!, false, false, DateTimeOffset.UtcNow),
            new McpToolCatalogEntry("mcp__s__b", "s", "b", "财务凭证单字测试", "{}", "h2", "id", true, false, DateTimeOffset.UtcNow)
        ]);

        Assert.Single(index.Search("凭"));
        var oversized = index.SearchDetailed("regex:" + new string('a', ToolSearchIndex.MaxRegexPatternLength + 1));
        Assert.Empty(oversized.Hits);
        Assert.NotNull(oversized.Error);

        using var badVecSvc = new LocalEmbeddingService(new InvalidVectorMockEmbeddingBackend());
        Assert.Equal("semantic_vector", badVecSvc.StatusMode);
        Assert.Null(await badVecSvc.EmbedAsync("nan"));
        Assert.Null(await badVecSvc.EmbedAsync("wrong_dim"));
        Assert.Equal(0.0, LocalEmbeddingService.CosineSimilarity([1f, float.NaN], [1f, 0f]));
        Assert.Equal(0.0, LocalEmbeddingService.CosineSimilarity([1f, 0f], [1f]));

        badVecSvc.Dispose();
        Assert.False(badVecSvc.IsAvailable);
        Assert.Equal("lexical_bm25_fallback", badVecSvc.StatusMode);
    }

    private sealed class InvalidVectorMockEmbeddingBackend : IEmbeddingBackend
    {
        public bool IsAvailable => true;
        public int Dimensions => 3;

        public Task<float[]?> EmbedAsync(string text, CancellationToken ct = default)
        {
            return text switch
            {
                "nan" => Task.FromResult<float[]?>([1.0f, float.NaN, 0.0f]),
                "wrong_dim" => Task.FromResult<float[]?>([1.0f, 0.0f]),
                _ => Task.FromResult<float[]?>([1.0f, 0.0f, 0.0f])
            };
        }
    }

    private sealed class InMemoryTestClientTransport(string name, Func<bool> shouldFailToolCall) : IClientTransport
    {
        public string Name => name;

        public Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<ITransport>(new InMemoryTransportSession(shouldFailToolCall));

        private sealed class InMemoryTransportSession(Func<bool> shouldFailToolCall) : ITransport
        {
            private readonly Channel<JsonRpcMessage> _inbound = Channel.CreateUnbounded<JsonRpcMessage>();

            public string? SessionId => "in-memory-test";
            public ChannelReader<JsonRpcMessage> MessageReader => _inbound.Reader;

            public async Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
            {
                if (message is not JsonRpcRequest req)
                {
                    return;
                }

                if (req.Method == "initialize")
                {
                    var initResult = new InitializeResult
                    {
                        ProtocolVersion = "2024-11-05",
                        Capabilities = new ServerCapabilities(),
                        ServerInfo = new Implementation { Name = "test-server", Version = "1.0.0" }
                    };
                    await _inbound.Writer.WriteAsync(new JsonRpcResponse
                    {
                        Id = req.Id,
                        Result = JsonSerializer.SerializeToNode(initResult)
                    }, cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (req.Method == "tools/call")
                {
                    if (shouldFailToolCall())
                    {
                        throw new IOException("Simulated broken stdio pipe");
                    }

                    var callResult = new CallToolResult
                    {
                        Content = [new TextContentBlock { Text = "pong" }]
                    };
                    await _inbound.Writer.WriteAsync(new JsonRpcResponse
                    {
                        Id = req.Id,
                        Result = JsonSerializer.SerializeToNode(callResult)
                    }, cancellationToken).ConfigureAwait(false);
                }
            }

            public ValueTask DisposeAsync()
            {
                _inbound.Writer.TryComplete();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class SynonymMockEmbeddingBackend : IEmbeddingBackend
    {
        public bool IsAvailable => true;
        public int Dimensions => 4;

        public Task<float[]?> EmbedAsync(string text, CancellationToken ct = default)
        {
            if (text.Contains("差旅报销", StringComparison.Ordinal) ||
                text.Contains("发票核销", StringComparison.Ordinal) ||
                text.Contains("打车费", StringComparison.Ordinal) ||
                text.Contains("出差", StringComparison.Ordinal))
            {
                return Task.FromResult<float[]?>([0.98f, 0.10f, 0.0f, 0.0f]);
            }

            if (text.Contains("运维", StringComparison.Ordinal) ||
                text.Contains("巡检", StringComparison.Ordinal))
            {
                return Task.FromResult<float[]?>([0.0f, 0.99f, 0.05f, 0.0f]);
            }

            return Task.FromResult<float[]?>([0.0f, 0.0f, 1.0f, 0.0f]);
        }
    }
}
