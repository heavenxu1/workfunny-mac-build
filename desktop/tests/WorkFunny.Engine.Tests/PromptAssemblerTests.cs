using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Context;
using WorkFunny.Engine.Storage;

namespace WorkFunny.Engine.Tests;

public sealed class PromptAssemblerTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_pa_test_{Guid.NewGuid():N}");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void CanonicalJsonSerializer_SortsObjectKeysDeterministically_AcrossDifferentInsertionOrders()
    {
        var schemaA = new Dictionary<string, object?>
        {
            ["required"] = new[] { "path", "oldText" },
            ["type"] = "object",
            ["properties"] = new Dictionary<string, object?>
            {
                ["oldText"] = new Dictionary<string, object?> { ["description"] = "old", ["type"] = "string" },
                ["path"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "file" }
            }
        };

        var schemaB = new Dictionary<string, object?>
        {
            ["properties"] = new Dictionary<string, object?>
            {
                ["path"] = new Dictionary<string, object?> { ["description"] = "file", ["type"] = "string" },
                ["oldText"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "old" }
            },
            ["type"] = "object",
            ["required"] = new[] { "path", "oldText" }
        };

        var jsonA = CanonicalJsonSerializer.Serialize(schemaA);
        var jsonB = CanonicalJsonSerializer.Serialize(schemaB);

        Assert.Equal(jsonA, jsonB);
        Assert.Equal(
            CanonicalJsonSerializer.ComputeSha256Hex(schemaA),
            CanonicalJsonSerializer.ComputeSha256Hex(schemaB));
        // Array order must be preserved, NOT sorted
        Assert.Contains("[\"path\",\"oldText\"]", jsonA, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildFrozenTools_ProducesByteIdenticalSha256_AcrossWorkModesAndForceSummary_AndAppendsMcpAtTail()
    {
        var reversedInput = AgentLoop.BuiltInTools.Reverse().ToList();
        var mcp1 = new ToolDefinition("function", new ToolFunctionDefinition(
            "mcp__docs__search",
            "Search docs",
            new Dictionary<string, object?>
            {
                ["type"] = "object",
                ["properties"] = new Dictionary<string, object?>
                {
                    ["z_limit"] = new { type = "integer" },
                    ["a_query"] = new { type = "string" }
                }
            }));

        var standardTools = PromptAssembler.BuildFrozenTools(AgentLoop.BuiltInTools, [mcp1]);
        var planTools = PromptAssembler.BuildFrozenTools(reversedInput, [mcp1]);
        var askTools = PromptAssembler.BuildFrozenTools(AgentLoop.BuiltInTools, [mcp1]);
        var forceSummaryTools = PromptAssembler.BuildFrozenTools(reversedInput, [mcp1]);

        var shaStandard = CanonicalJsonSerializer.ComputeSha256Hex(standardTools);
        var shaPlan = CanonicalJsonSerializer.ComputeSha256Hex(planTools);
        var shaAsk = CanonicalJsonSerializer.ComputeSha256Hex(askTools);
        var shaForceSummary = CanonicalJsonSerializer.ComputeSha256Hex(forceSummaryTools);

        Assert.Equal(shaStandard, shaPlan);
        Assert.Equal(shaStandard, shaAsk);
        Assert.Equal(shaStandard, shaForceSummary);
        Assert.Equal("mcp__docs__search", standardTools[^1].Function.Name);

        // Monotonic tail append: adding mcp2 keeps all prior indices identical
        var mcp2 = new ToolDefinition("function", new ToolFunctionDefinition(
            "mcp__aaa__alpha",
            "Alpha tool",
            new { type = "object", properties = new { } }));
        var extendedTools = PromptAssembler.BuildFrozenTools(AgentLoop.BuiltInTools, [mcp1, mcp2]);
        Assert.Equal(standardTools.Count + 1, extendedTools.Count);
        for (var i = 0; i < standardTools.Count; i++)
        {
            Assert.Equal(standardTools[i].Function.Name, extendedTools[i].Function.Name);
        }
        Assert.Equal("mcp__aaa__alpha", extendedTools[^1].Function.Name);
    }

    [Fact]
    public void BuildFrozenBaseline_IsDeterministic_CapsMemoriesAt50And2500Chars_AndIncludesWorkspaceRulesSlot()
    {
        var skillsA = new List<SkillSummaryDto>
        {
            new("z-skill", "Last skill", "/tmp/z/SKILL.md"),
            new("a-skill", "First skill", "/tmp/a/SKILL.md")
        };
        var skillsB = new List<SkillSummaryDto> { skillsA[1], skillsA[0] };

        var memories = Enumerable.Range(1, 65)
            .Select(i => new MemoryDto(
                $"mem_{i:000}",
                i % 2 == 0 ? MemoryCategories.Preference : MemoryCategories.Fact,
                $"Deterministic project memory entry #{i:000} with enough text to test truncation boundaries cleanly.",
                "ws-1",
                DateTimeOffset.UtcNow.AddMinutes(-i),
                DateTimeOffset.UtcNow.AddMinutes(-i)))
            .ToList();
        var reversedMemories = memories.AsEnumerable().Reverse().ToList();

        var baselineA = PromptAssembler.BuildFrozenBaseline(new FrozenBaselineInput(
            BasePrompt: "Custom base instruction.",
            ExpertSystemPrompt: "Senior C# & Office Specialist.",
            Skills: skillsA,
            Memories: memories,
            WorkspaceRules: ["Always run dotnet test after edits."]));

        var baselineB = PromptAssembler.BuildFrozenBaseline(new FrozenBaselineInput(
            BasePrompt: "Custom base instruction.",
            ExpertSystemPrompt: "Senior C# & Office Specialist.",
            Skills: skillsB,
            Memories: reversedMemories,
            WorkspaceRules: ["Always run dotnet test after edits."]));

        Assert.Equal(baselineA.Text, baselineB.Text);
        Assert.Equal(baselineA.Sha256Hash, baselineB.Sha256Hash);
        Assert.Contains("[Workspace Rules]", baselineA.Text, StringComparison.Ordinal);
        Assert.True(baselineA.Text.IndexOf("- a-skill:", StringComparison.Ordinal) <
                    baselineA.Text.IndexOf("- z-skill:", StringComparison.Ordinal));

        var memoryIndex = PromptAssembler.BuildFrozenMemoryIndex(memories);
        Assert.True(memoryIndex.Length <= PromptAssembler.MaxFrozenMemoryIndexChars);
        var lineCount = memoryIndex.Split('\n').Count(l => l.StartsWith("- [", StringComparison.Ordinal));
        Assert.InRange(lineCount, 1, PromptAssembler.MaxFrozenMemories);
    }

    [Fact]
    public void Assemble_EnforcesFourZones_ZeroMidConversationSystem_AndMutableZoneD()
    {
        var baseline = PromptAssembler.BuildFrozenBaseline(new FrozenBaselineInput(
            BasePrompt: "Base prompt",
            ExpertSystemPrompt: "Expert prompt"));

        var history = new List<ChatCompletionMessage>
        {
            new("user", "Initial question"),
            new("system", "Legacy mid-conversation system injection"),
            new("assistant", "Initial answer")
        };

        var assembledStandard = PromptAssembler.Assemble(new PromptAssemblyInput(
            History: history,
            CurrentUserMessage: new ChatCompletionMessage("user", "Follow up"),
            FrozenBaselineText: baseline.Text,
            CompactionAnchor: new CompactionAnchor("Compacted summary text"),
            ContextReminder: new ContextReminderData(
                CurrentDate: new DateOnly(2026, 12, 2),
                WorkMode: WorkModes.Standard,
                ActivePlanSteps: [new PlanStepDto("1", "Inspect code", "in_progress")])));

        var assembledPlan = PromptAssembler.Assemble(new PromptAssemblyInput(
            History: history,
            CurrentUserMessage: new ChatCompletionMessage("user", "Follow up"),
            FrozenBaselineText: baseline.Text,
            CompactionAnchor: new CompactionAnchor("Compacted summary text"),
            ContextReminder: new ContextReminderData(
                CurrentDate: new DateOnly(2026, 12, 2),
                WorkMode: WorkModes.Plan,
                ForceSummaryReason: "credits_low_summary",
                Nudges: ["Please wrap up within 2 steps."])));

        // Zone A and Zone B are identical across work modes and have no work_mode or timestamps
        Assert.Equal(assembledStandard.ZoneASystem, assembledPlan.ZoneASystem);
        Assert.Equal(assembledStandard.ZoneBFrozenBaseline, assembledPlan.ZoneBFrozenBaseline);
        Assert.Equal(assembledStandard.MergedSystemPrompt, assembledPlan.MergedSystemPrompt);
        Assert.DoesNotContain("当前模式", assembledStandard.ZoneASystem, StringComparison.Ordinal);

        // Zero mid-conversation role="system" in Zone C + D
        Assert.DoesNotContain(
            assembledStandard.ZoneCAndDMessages,
            m => string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase));

        // OpenAI conversion has exactly 1 system message at index 0
        var openAiMsgs = assembledPlan.ToOpenAiMessages();
        Assert.Equal("system", openAiMsgs[0].Role);
        Assert.Equal(1, openAiMsgs.Count(m => m.Role == "system"));

        // Zone D reminder is appended as a standalone trailing user message (never mutating prior messages)
        var lastContent = assembledPlan.ZoneCAndDMessages[^1].Content?.ToString() ?? string.Empty;
        Assert.Equal("user", assembledPlan.ZoneCAndDMessages[^1].Role);
        Assert.Contains("<context_reminder>", lastContent, StringComparison.Ordinal);
        Assert.Contains("current_date: 2026-12-02 (Wednesday)", lastContent, StringComparison.Ordinal);
        Assert.Contains("work_mode: plan", lastContent, StringComparison.Ordinal);
        Assert.Contains("force_summary: credits_low_summary", lastContent, StringComparison.Ordinal);
        Assert.Contains("nudge: Please wrap up within 2 steps.", lastContent, StringComparison.Ordinal);

        // Multimodal user message stays byte-identical; Zone D reminder is appended as trailing user message
        var multiUser = new ChatCompletionMessage("user", new object[]
        {
            new { type = "text", text = "Describe this image" },
            new { type = "image_url", image_url = new { url = "data:image/png;base64,AAAA" } }
        });
        var appendedMulti = PromptAssembler.AppendContextReminder([multiUser], new ContextReminderData(new DateOnly(2026, 12, 2)));
        Assert.Equal(2, appendedMulti.Count);
        var parts = Assert.IsAssignableFrom<IReadOnlyList<object>>(appendedMulti[0].Content);
        Assert.Equal(2, parts.Count);
        Assert.Contains("<context_reminder>", appendedMulti[1].Content?.ToString() ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public void AppendContextReminder_PreservesByteIdenticalPrefixAcrossTurnsAndToolSteps()
    {
        var userTurn1 = new ChatCompletionMessage("user", "具体工具能力");
        var turn1 = PromptAssembler.AppendContextReminder(
            [userTurn1],
            new ContextReminderData(new DateOnly(2026, 12, 9), WorkModes.Standard));

        // Turn 2: history contains userTurn1 + assistant reply + new userTurn2
        var assistantTurn1 = new ChatCompletionMessage("assistant", "已收到。");
        var userTurn2 = new ChatCompletionMessage("user", "继续");
        var turn2 = PromptAssembler.AppendContextReminder(
            [userTurn1, assistantTurn1, userTurn2],
            new ContextReminderData(new DateOnly(2026, 12, 9), WorkModes.Standard));

        // Prior userTurn1 in turn2 must be 100% byte-identical to turn1[0] (no <context_reminder> stripped/mutated)
        Assert.Equal(turn1[0].Content?.ToString(), turn2[0].Content?.ToString());
        Assert.Equal("具体工具能力", turn2[0].Content?.ToString());
        Assert.Equal("继续", turn2[2].Content?.ToString());
        Assert.Contains("<context_reminder>", turn2[^1].Content?.ToString() ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public void RepairDanglingHistory_RemovesEmptyShells_RepairsDanglingToolCalls_AndDropsOrphanTools()
    {
        var toolCall1 = new ChatToolCallPayload("call_1", "function", new ChatToolCallFunction("read_file", "{\"path\":\"a.txt\"}"));
        var toolCall2 = new ChatToolCallPayload("call_2", "function", new ChatToolCallFunction("rg_search", "{\"pattern\":\"foo\"}"));
        var toolCall3 = new ChatToolCallPayload("call_3", "function", new ChatToolCallFunction("list_dir", "{}"));

        var dirty = new List<ChatCompletionMessage>
        {
            new("tool", "orphan at start", "orphan_0"),
            new("user", "Step 1"),
            new("assistant", "", ToolCalls: null), // empty shell
            new("assistant", "   ", ToolCalls: []), // whitespace empty shell
            new("assistant", null, ToolCalls: [toolCall1, toolCall2]),
            new("tool", "file contents", "call_1"),
            // call_2 missing before next user turn!
            new("tool", "orphan mismatched id", "wrong_id"),
            new("user", "Step 2"),
            new("assistant", "Checking dir", ToolCalls: [toolCall3]),
            new("assistant", "   ") // trailing empty shell left by crash before tool_3 ran
        };

        var repaired = PromptAssembler.RepairDanglingHistory(dirty);

        // Verify no empty assistant shells remain
        Assert.DoesNotContain(repaired, m =>
            m.Role == "assistant" &&
            string.IsNullOrWhiteSpace(m.Content?.ToString()) &&
            (m.ToolCalls is null || m.ToolCalls.Count == 0));

        // Verify orphan tools were dropped
        Assert.DoesNotContain(repaired, m => m.Role == "tool" && m.ToolCallId is "orphan_0" or "wrong_id");

        // Exact expected sequence:
        // user("Step 1") -> assistant(call_1, call_2) -> tool(call_1) -> tool(call_2 interrupted) -> user("Step 2") -> assistant(call_3) -> tool(call_3 interrupted)
        Assert.Equal(7, repaired.Count);
        Assert.Equal("user", repaired[0].Role);
        Assert.Equal("assistant", repaired[1].Role);
        Assert.Equal("tool", repaired[2].Role);
        Assert.Equal("call_1", repaired[2].ToolCallId);
        Assert.Equal("tool", repaired[3].Role);
        Assert.Equal("call_2", repaired[3].ToolCallId);
        Assert.Contains("[TOOL_INTERRUPTED]", repaired[3].Content?.ToString(), StringComparison.Ordinal);
        Assert.Equal("user", repaired[4].Role);
        Assert.Equal("assistant", repaired[5].Role);
        Assert.Equal("tool", repaired[6].Role);
        Assert.Equal("call_3", repaired[6].ToolCallId);
        Assert.Contains("[TOOL_INTERRUPTED]", repaired[6].Content?.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AdaptForProvider_FormatsDeepSeek_AnthropicWith3Breakpoints_AndOpenAiWithCacheKey_AndParsesUsage()
    {
        var tools = PromptAssembler.BuildFrozenTools(AgentLoop.BuiltInTools.Take(2).ToList());
        var baseline = PromptAssembler.BuildFrozenBaseline(new FrozenBaselineInput(
            BasePrompt: "Project instructions",
            ExpertSystemPrompt: "Auditor"));

        var call1 = new ChatToolCallPayload("tc_1", "function", new ChatToolCallFunction("find_files", "{\"query\":\"cs\"}"));
        var history = new List<ChatCompletionMessage>
        {
            new("user", "Turn 1 user"),
            new("assistant", null, ToolCalls: [call1]),
            new("tool", "found a.cs", "tc_1"),
            new("assistant", "Turn 1 answer")
        };

        var assembled = PromptAssembler.Assemble(new PromptAssemblyInput(
            History: history,
            CurrentUserMessage: new ChatCompletionMessage("user", "Turn 2 question"),
            FrozenBaselineText: baseline.Text,
            ContextReminder: new ContextReminderData(new DateOnly(2026, 12, 2), WorkModes.Standard)));

        // 1. DeepSeek
        var dsPayload = PromptAssembler.AdaptForProvider(assembled, CacheProviderKind.DeepSeek, tools, "deepseek-chat");
        Assert.Equal("/api/model-gateway/v1/chat/completions", dsPayload.EndpointPath);
        var dsMsgs = dsPayload.Body["messages"]!.AsArray();
        Assert.Equal("system", dsMsgs[0]!["role"]!.GetValue<string>());
        Assert.DoesNotContain(dsMsgs.Skip(1), m => m!["role"]!.GetValue<string>() == "system");
        var dsUsage = PromptAssembler.ParseUsage(CacheProviderKind.DeepSeek, "{\"prompt_tokens\":1000,\"completion_tokens\":50,\"prompt_cache_hit_tokens\":896}");
        Assert.Equal(896, dsUsage.CachedReadTokens);

        // 2. Anthropic Claude (3 breakpoints: BP1 last tool, BP2 Zone B system block, BP3 second-to-last non-current Zone C msg)
        var claudePayload = PromptAssembler.AdaptForProvider(assembled, CacheProviderKind.Anthropic, tools, "claude-sonnet-4");
        Assert.Equal("/api/model-gateway/v1/messages", claudePayload.EndpointPath);
        Assert.Equal(3, claudePayload.CacheBreakpointsCount);
        var claudeTools = claudePayload.Body["tools"]!.AsArray();
        Assert.Null(claudeTools[0]!["cache_control"]);
        Assert.Equal("ephemeral", claudeTools[^1]!["cache_control"]!["type"]!.GetValue<string>());
        var claudeSystem = claudePayload.Body["system"]!.AsArray();
        Assert.Equal(2, claudeSystem.Count);
        Assert.Null(claudeSystem[0]!["cache_control"]);
        Assert.Equal("ephemeral", claudeSystem[1]!["cache_control"]!["type"]!.GetValue<string>());
        var claudeMsgs = claudePayload.Body["messages"]!.AsArray();
        // Non-current messages: [0]=Turn 1 user, [1]=assistant(tool_use), [2]=user(tool_result), [3]=Turn 1 answer; [4]=current
        // Second-to-last non-current is [2]
        var bp3Content = claudeMsgs[2]!["content"]!.AsArray();
        Assert.Equal("ephemeral", bp3Content[^1]!["cache_control"]!["type"]!.GetValue<string>());
        var claudeUsage = PromptAssembler.ParseUsage(
            CacheProviderKind.Anthropic,
            "{\"input_tokens\":200,\"output_tokens\":80,\"cache_read_input_tokens\":1600,\"cache_creation_input_tokens\":300}");
        Assert.Equal(200, claudeUsage.PromptTokens);
        Assert.Equal(80, claudeUsage.CompletionTokens);
        Assert.Equal(1600, claudeUsage.CachedReadTokens);
        Assert.Equal(300, claudeUsage.CacheWriteTokens);

        // Counter-example: Anthropic with < 2 non-current messages only emits 2 breakpoints (no BP3)
        var shortAssembled = PromptAssembler.Assemble(new PromptAssemblyInput(
            History: [new ChatCompletionMessage("user", "Single prior")],
            CurrentUserMessage: new ChatCompletionMessage("user", "Current"),
            FrozenBaselineText: baseline.Text));
        var shortClaude = PromptAssembler.AdaptForProvider(shortAssembled, CacheProviderKind.Anthropic, tools, "claude-sonnet-4");
        Assert.Equal(2, shortClaude.CacheBreakpointsCount);

        // 3. OpenAI
        var oai1 = PromptAssembler.AdaptForProvider(assembled, CacheProviderKind.OpenAI, tools, "gpt-5-mini", "ws-1", "sess-1", "ep-1");
        var oai2 = PromptAssembler.AdaptForProvider(assembled, CacheProviderKind.OpenAI, tools, "gpt-5-mini", "ws-1", "sess-1", "ep-1");
        var oaiDiffEpoch = PromptAssembler.AdaptForProvider(assembled, CacheProviderKind.OpenAI, tools, "gpt-5-mini", "ws-1", "sess-1", "ep-2");
        Assert.NotNull(oai1.PromptCacheKey);
        Assert.StartsWith("wf:", oai1.PromptCacheKey, StringComparison.Ordinal);
        Assert.Equal(19, oai1.PromptCacheKey!.Length); // "wf:" + 16 hex
        Assert.Equal(oai1.PromptCacheKey, oai2.PromptCacheKey);
        Assert.NotEqual(oai1.PromptCacheKey, oaiDiffEpoch.PromptCacheKey);
        Assert.Equal(oai1.PromptCacheKey, oai1.Body["prompt_cache_key"]!.GetValue<string>());
        var oaiUsage = PromptAssembler.ParseUsage(
            CacheProviderKind.OpenAI,
            "{\"prompt_tokens\":500,\"completion_tokens\":40,\"prompt_tokens_details\":{\"cached_tokens\":384}}");
        Assert.Equal(384, oaiUsage.CachedReadTokens);
    }

    [Fact]
    public void AppDatabase_T101Migrations_EpochBaselineRoundTrip_AndMessageStatusLifecycle()
    {
        var dbPath = Path.Combine(_tempDir, "t101.db");
        var db = new AppDatabase(dbPath);
        var session = db.CreateSession("Cache Epoch Test", "deepseek-chat");

        var baseline = PromptAssembler.BuildFrozenBaseline(new FrozenBaselineInput(
            BasePrompt: "Always check tests.",
            ExpertSystemPrompt: "Dotnet Engineer"));
        var cacheKey = PromptAssembler.ComputePromptCacheKey(null, session.Id, "ep-1");

        var saved = db.SaveSessionEpochBaseline(
            session.Id,
            epochId: "ep-1",
            promptCacheKey: cacheKey,
            frozenBaselineHash: baseline.Sha256Hash,
            frozenBaselineText: baseline.Text,
            upToMessageId: "m0");

        var loaded = db.GetSessionEpochBaseline(session.Id);
        Assert.NotNull(loaded);
        Assert.Equal("ep-1", loaded.ActiveEpochId);
        Assert.Equal(cacheKey, loaded.PromptCacheKey);
        Assert.Equal(baseline.Sha256Hash, loaded.FrozenBaselineHash);
        Assert.Equal(baseline.Text, loaded.FrozenBaselineText);
        Assert.Equal(saved, loaded);

        var msgId = Guid.NewGuid().ToString("N");
        db.InsertMessage(session.Id, new ChatMessageDto(msgId, "assistant", "", DateTimeOffset.UtcNow, "deepseek-chat"), "ep-1", "streaming");
        Assert.Equal("streaming", db.GetMessageStatus(msgId));
        Assert.Equal("ep-1", db.GetMessageEpochId(msgId));

        db.UpdateMessageStatus(msgId, "aborted");
        Assert.Equal("aborted", db.GetMessageStatus(msgId));

        db.InsertTurnUsageLog(new TurnUsageLogDto(
            Guid.NewGuid().ToString("N"),
            session.Id,
            "turn-1",
            msgId,
            0,
            "claude-sonnet-4",
            1000,
            200,
            800,
            450,
            44.0,
            1.5,
            ["read_file"],
            DateTimeOffset.UtcNow,
            SubagentId: null,
            CacheWriteTokens: 256,
            CompactionTierApplied: 1));

        var logs = db.GetTurnUsageLogs(session.Id);
        Assert.Single(logs);
        Assert.Equal(256, logs[0].CacheWriteTokens);
        Assert.Equal(1, logs[0].CompactionTierApplied);
    }

    [Fact]
    public void AdaptForProvider_AnthropicMergesAdjacentUserMessages_AndOmitsToolChoiceWhenToolsEmpty()
    {
        var tc = new ChatToolCallPayload("tc_a", "function", new ChatToolCallFunction("read_file", "{\"path\":\"a.txt\"}"));
        // Simulate history where an interrupted assistant shell was stripped, leaving:
        // user -> assistant(tool_calls) -> tool -> user("resume") -> user("extra note")
        var history = new List<ChatCompletionMessage>
        {
            new("user", "First prompt"),
            new("assistant", null, ToolCalls: [tc]),
            new("tool", "file content", "tc_a"),
            new("assistant", "   "), // empty shell stripped by RepairDanglingHistory
            new("user", "Resume after interruption")
        };

        var assembled = PromptAssembler.Assemble(new PromptAssemblyInput(
            History: history,
            CurrentUserMessage: new ChatCompletionMessage("user", "One more follow-up"),
            FrozenBaselineText: string.Empty));

        var claude = PromptAssembler.AdaptForProvider(
            assembled,
            CacheProviderKind.Anthropic,
            frozenTools: null,
            modelId: "claude-sonnet-4",
            toolChoice: "none");

        // No tool_choice when tools are absent (Anthropic & OpenAI both reject tool_choice without tools)
        Assert.Null(claude.Body["tools"]);
        Assert.Null(claude.Body["tool_choice"]);

        var openAi = PromptAssembler.AdaptForProvider(
            assembled,
            CacheProviderKind.OpenAI,
            frozenTools: null,
            modelId: "gpt-5-mini",
            toolChoice: "none");
        Assert.Null(openAi.Body["tools"]);
        Assert.Null(openAi.Body["tool_choice"]);

        // Messages must strictly alternate user / assistant / user with merged content blocks
        var msgs = claude.Body["messages"]!.AsArray();
        Assert.Equal(3, msgs.Count);
        Assert.Equal("user", msgs[0]!["role"]!.GetValue<string>());
        Assert.Equal("assistant", msgs[1]!["role"]!.GetValue<string>());
        Assert.Equal("user", msgs[2]!["role"]!.GetValue<string>());

        var mergedUserBlocks = msgs[2]!["content"]!.AsArray();
        Assert.Equal(3, mergedUserBlocks.Count);
        Assert.Equal("tool_result", mergedUserBlocks[0]!["type"]!.GetValue<string>());
        Assert.Equal("text", mergedUserBlocks[1]!["type"]!.GetValue<string>());
        Assert.Contains("Resume after interruption", mergedUserBlocks[1]!["text"]!.GetValue<string>());
        Assert.Equal("text", mergedUserBlocks[2]!["type"]!.GetValue<string>());
        Assert.Contains("One more follow-up", mergedUserBlocks[2]!["text"]!.GetValue<string>());
    }

    [Fact]
    public void LiveChecklist_PromptAndUpdatePlanSchema_EnableMultiStepChecklistWithoutMandatoryId()
    {
        Assert.Contains("update_plan", PromptAssembler.StaticSystemBlock0, StringComparison.Ordinal);
        Assert.Contains("in_progress", PromptAssembler.StaticSystemBlock0, StringComparison.Ordinal);

        var updatePlanTool = AgentLoop.BuiltInTools.Single(t => t.Function.Name == "update_plan");
        var schemaJson = JsonSerializer.Serialize(updatePlanTool.Function.Parameters);
        using var doc = JsonDocument.Parse(schemaJson);
        var required = doc.RootElement
            .GetProperty("properties")
            .GetProperty("steps")
            .GetProperty("items")
            .GetProperty("required")
            .EnumerateArray()
            .Select(x => x.GetString())
            .ToArray();

        Assert.Contains("title", required);
        Assert.Contains("status", required);
        Assert.DoesNotContain("id", required);
    }
}
