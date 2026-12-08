using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Context;
using WorkFunny.Engine.Hooks;

namespace WorkFunny.Engine.Tests;

public sealed class ContextCompactorAndRulesTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_t202_test_{Guid.NewGuid():N}");

    public ContextCompactorAndRulesTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            RemoveJunctionsRecursively(_tempDir);
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private static void RemoveJunctionsRecursively(string root)
    {
        foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                     .OrderByDescending(d => d.Length))
        {
            try
            {
                var info = new DirectoryInfo(dir);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    info.Delete(recursive: false);
                }
            }
            catch
            {
                // Best-effort cleanup
            }
        }
    }

    private static void CreateJunction(string linkPath, string targetDir)
    {
        var psi = new ProcessStartInfo("cmd.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add("mklink");
        psi.ArgumentList.Add("/J");
        psi.ArgumentList.Add(linkPath);
        psi.ArgumentList.Add(targetDir);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start cmd.exe for mklink /J.");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(10_000);
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"mklink /J failed ({proc.ExitCode}): {stdout} {stderr}");
        }
    }

    private static ToolDefinition MakeTool(string name)
        => new("function", new ToolFunctionDefinition(
            name,
            $"Tool {name}",
            JsonDocument.Parse("""{"type":"object","properties":{"path":{"type":"string"}}}""").RootElement));

    private static ChatCompletionMessage MakeToolCallMessage(string callId, string toolName, string argsJson)
        => new("assistant", null, ToolCalls: [new ChatToolCallPayload(callId, "function", new ChatToolCallFunction(toolName, argsJson))]);

    [Fact]
    public void Watermark_UsesServerAnchorPlusIncrementalDelta_AndHandlesCjkAsciiImagesAndFallback()
    {
        Assert.Equal(115_712, ContextCompactor.ComputeEffectiveBudget(128_000));
        Assert.Equal(4_096, ContextCompactor.ComputeEffectiveBudget(10_000));

        // CJK (~1.5 chars/tok), ASCII (~3.8 chars/tok), Image (1200 tok/img)
        var cjkTokens = ContextCompactor.EstimateTokensForText(new string('中', 150));
        var asciiTokens = ContextCompactor.EstimateTokensForText(new string('a', 380));
        Assert.Equal(100, cjkTokens);
        Assert.Equal(100, asciiTokens);

        var imageMsg = new ChatCompletionMessage("user", new object[]
        {
            new { type = "text", text = new string('a', 38) },
            new { type = "image_url", image_url = new { url = "data:image/png;base64,AAAA" } }
        });
        var imageMsgTokens = ContextCompactor.EstimateTokensForMessage(imageMsg);
        Assert.True(imageMsgTokens >= 1210, $"Expected >= 1210 tokens for image+text, got {imageMsgTokens}");

        var msgs = new List<ChatCompletionMessage>
        {
            new("user", "old message"),
            new("assistant", "old reply"),
            new("user", new string('汉', 300)) // +200 tok + 4 overhead = 204
        };

        // Anchored at 2 messages with server usage = 50_000 + 2_000
        var anchored = ContextCompactor.EstimateWatermark(new TokenWatermarkInput(
            ModelContextWindow: 100_000, // effective = 87,712
            Messages: msgs,
            LastStepPromptTokens: 50_000,
            LastStepCompletionTokens: 2_000,
            AnchoredMessageCount: 2));

        Assert.True(anchored.UsedServerAnchor);
        Assert.Equal(204, anchored.DeltaTokens);
        Assert.Equal(52_204, anchored.EstimatedTokens);
        Assert.Equal(0, anchored.RecommendedTier); // 52204 / 87712 ~= 0.595 (Tier 0 range 0.55..0.72)

        // Fallback when lastStepPromptTokens == 0
        var fallback = ContextCompactor.EstimateWatermark(new TokenWatermarkInput(
            ModelContextWindow: 100_000,
            Messages: msgs,
            LastStepPromptTokens: 0,
            SystemPrefixText: new string('x', 380)));

        Assert.False(fallback.UsedServerAnchor);
        Assert.Null(fallback.RecommendedTier);
        Assert.True(fallback.EstimatedTokens > 250 && fallback.EstimatedTokens < 400);
    }

    [Fact]
    public async Task Tier0_RespectsStepGapAndClearAtLeastThreshold_NegativeCases()
    {
        var compactor = new ContextCompactor();
        // EffectiveBudget = 60,000 - 8,192 - 4,096 = 47,712; ClearAtLeast = max(6000, 0.12 * 47712) = 6000
        // Set server anchor at 28,000 (~58.7% -> Tier 0)
        var msgs = new List<ChatCompletionMessage>
        {
            new("user", "analyze"),
            MakeToolCallMessage("c1", "read_file", """{"path":"a.cs"}"""),
            new("tool", new string('x', 8_000), ToolCallId: "c1"), // ~2105 tokens (< 6000 ClearAtLeast)
            MakeToolCallMessage("c2", "read_file", """{"path":"b.cs"}"""),
            new("tool", new string('x', 1_000), ToolCallId: "c2"),
            MakeToolCallMessage("c3", "read_file", """{"path":"c.cs"}"""),
            new("tool", new string('x', 1_000), ToolCallId: "c3"),
            MakeToolCallMessage("c4", "read_file", """{"path":"d.cs"}"""),
            new("tool", new string('x', 1_000), ToolCallId: "c4"),
            MakeToolCallMessage("c5", "read_file", """{"path":"e.cs"}"""),
            new("tool", new string('x', 1_000), ToolCallId: "c5")
        };

        // 1) Step-gap guard (< 2 steps)
        var blockedByGap = await compactor.CompactAsync(new ContextCompactionRequest(
            SessionId: "s1",
            EpochId: "ep1",
            ModelContextWindow: 60_000,
            Messages: msgs,
            LastStepPromptTokens: 28_000,
            LastStepCompletionTokens: 0,
            AnchoredMessageCount: msgs.Count,
            StepsSinceLastTier0: 1));

        Assert.False(blockedByGap.WasCompacted);
        Assert.Null(blockedByGap.TierApplied);
        Assert.Contains("step_gap", blockedByGap.SkipReason);

        // 2) ClearAtLeast threshold guard (reclaimable ~2105 < 6000)
        var blockedByThreshold = await compactor.CompactAsync(new ContextCompactionRequest(
            SessionId: "s1",
            EpochId: "ep1",
            ModelContextWindow: 60_000,
            Messages: msgs,
            LastStepPromptTokens: 28_000,
            LastStepCompletionTokens: 0,
            AnchoredMessageCount: msgs.Count,
            StepsSinceLastTier0: 2));

        Assert.False(blockedByThreshold.WasCompacted);
        Assert.Null(blockedByThreshold.TierApplied);
        Assert.Contains("clear_at_least", blockedByThreshold.SkipReason);
    }

    [Fact]
    public async Task Tier0_ProtectsLast4ToolResults_PlanMemory_UnresolvedErrors_AndPinned_WithoutMutatingRawMessages()
    {
        var compactor = new ContextCompactor();
        // EffectiveBudget = 128,000 - 12,288 = 115,712; ClearAtLeast = (int)(0.12 * 115,712) = 13,885
        // Watermark at 68,000 (~58.8% -> Tier 0)
        var largeOldContent1 = new string('A', 30_000) + "\n[OUTPUT_SPILLED_TO_DISK] C:\\cache\\s1\\c_old1.log";
        var largeOldContent2 = new string('B', 30_000);
        var largePlanContent = new string('P', 10_000);
        var largePinnedContent = new string('N', 10_000);
        var largeErrContent = "[TOOL_ERROR] CS1002 " + new string('E', 10_000);

        var msgs = new List<ChatCompletionMessage>
        {
            new("user", "start"),
            MakeToolCallMessage("c_old1", "office_read", """{"path":"docs/contract.pdf","pageStart":1,"pageLimit":5}"""),
            new("tool", largeOldContent1, ToolCallId: "c_old1"),     // idx 2 -> compactable
            MakeToolCallMessage("c_plan", "update_plan", """{}"""),
            new("tool", largePlanContent, ToolCallId: "c_plan"),     // idx 4 -> protected (update_plan)
            MakeToolCallMessage("c_pin", "read_file", """{"path":"pinned.txt"}"""),
            new("tool", largePinnedContent, ToolCallId: "c_pin"),    // idx 6 -> protected (pinned=1)
            MakeToolCallMessage("c_err", "run_command", """{"command":"dotnet build"}"""),
            new("tool", largeErrContent, ToolCallId: "c_err"),       // idx 8 -> protected (unresolved error)
            MakeToolCallMessage("c_old2", "read_file", """{"path":"src/Big.cs","startLine":1,"lineCount":200}"""),
            new("tool", largeOldContent2, ToolCallId: "c_old2"),     // idx 10 -> compactable
            // Recent 4 tool results (indices 12, 14, 16, 18) -> protected
            MakeToolCallMessage("c_r1", "read_file", """{"path":"r1.cs"}"""),
            new("tool", new string('R', 8_000), ToolCallId: "c_r1"),
            MakeToolCallMessage("c_r2", "read_file", """{"path":"r2.cs"}"""),
            new("tool", new string('R', 8_000), ToolCallId: "c_r2"),
            MakeToolCallMessage("c_r3", "read_file", """{"path":"r3.cs"}"""),
            new("tool", new string('R', 8_000), ToolCallId: "c_r3"),
            MakeToolCallMessage("c_r4", "read_file", """{"path":"r4.cs"}"""),
            new("tool", new string('R', 8_000), ToolCallId: "c_r4")
        };

        var messageIds = Enumerable.Range(0, msgs.Count).Select(i => $"m_{i}").ToList();
        var pinnedIds = new HashSet<string>(StringComparer.Ordinal) { "m_6" };
        var unresolvedErrorIds = new HashSet<string>(StringComparer.Ordinal) { "m_8" };

        var result = await compactor.CompactAsync(new ContextCompactionRequest(
            SessionId: "s1",
            EpochId: "ep1",
            ModelContextWindow: 128_000,
            Messages: msgs,
            MessageIds: messageIds,
            PinnedMessageIds: pinnedIds,
            UnresolvedErrorMessageIds: unresolvedErrorIds,
            LastStepPromptTokens: 68_000,
            LastStepCompletionTokens: 0,
            AnchoredMessageCount: msgs.Count,
            StepsSinceLastTier0: 2));

        Assert.True(result.WasCompacted);
        Assert.Equal(0, result.TierApplied);
        Assert.Equal("tier0_micro_compact", result.Mode);
        Assert.True(result.SavedTokens >= ContextCompactor.ComputeClearAtLeastTokens(result.WatermarkBefore.EffectiveBudget));

        // Only m_2 and m_10 should be mutated
        Assert.Equal(2, result.NewMutations.Count);
        Assert.Contains(result.NewMutations, m => m.TargetMessageId == "m_2" && m.Tier == 0);
        Assert.Contains(result.NewMutations, m => m.TargetMessageId == "m_10" && m.Tier == 0);

        // Dense handle must be single-line and include tool name, path, page/cursor, spill path
        var m2 = result.NewMutations.Single(m => m.TargetMessageId == "m_2");
        Assert.DoesNotContain('\n', m2.ReplacementText);
        Assert.Contains("office_read", m2.ReplacementText);
        Assert.Contains("docs/contract.pdf", m2.ReplacementText);
        Assert.Contains("pages=1-5", m2.ReplacementText);
        Assert.Contains(@"C:\cache\s1\c_old1.log", m2.ReplacementText);

        // Protected items remain verbatim in ViewMessages
        Assert.Equal(largePlanContent, result.ViewMessages[4].Content);
        Assert.Equal(largePinnedContent, result.ViewMessages[6].Content);
        Assert.Equal(largeErrContent, result.ViewMessages[8].Content);
        Assert.Equal(new string('R', 8_000), result.ViewMessages[12].Content);
        Assert.Equal(new string('R', 8_000), result.ViewMessages[18].Content);

        // Non-destructive invariant: original raw messages untouched
        Assert.Equal(largeOldContent1, msgs[2].Content);
        Assert.Equal(largeOldContent2, msgs[10].Content);
    }

    [Fact]
    public async Task Tier1_PreservesLast2Turns_NeverSplitsToolPairs_AndEmitsZeroMidSystem()
    {
        var compactor = new ContextCompactor();
        // EffectiveBudget = 128,000 - 12,288 = 115,712; 78% => 90,255 (Tier 1: 72%..85%)
        var msgs = new List<ChatCompletionMessage>
        {
            // Turn 1 (older, foldable)
            new("user", "Turn 1: check config"),
            MakeToolCallMessage("t1_c1", "read_file", """{"path":"appsettings.json"}"""),
            new("tool", new string('C', 2_000), ToolCallId: "t1_c1"),
            MakeToolCallMessage("t1_c2", "rg_search", """{"query":"Timeout"}"""),
            new("tool", new string('S', 2_000), ToolCallId: "t1_c2"),
            new("assistant", "Turn 1 conclusion: timeout is 30s."),

            // Turn 2 (older, with a pinned tool result so its tool_call+tool pair must NOT be split!)
            new("user", "Turn 2: inspect contract"),
            MakeToolCallMessage("t2_c1", "office_read", """{"path":"contract.docx"}"""),
            new("tool", "Pinned clause: penalty 5%", ToolCallId: "t2_c1"),
            MakeToolCallMessage("t2_c2", "read_file", """{"path":"notes.txt"}"""),
            new("tool", new string('N', 1_500), ToolCallId: "t2_c2"),
            new("assistant", "Turn 2 conclusion: penalty clause verified."),

            // Legacy mid-conversation system message inside Turn 3 (must be converted, never role="system")
            // Turn 3 (recent #2, preserved intact)
            new("user", "Turn 3: edit file"),
            new("system", "legacy mid-turn note"),
            MakeToolCallMessage("t3_c1", "edit_file", """{"path":"Program.cs"}"""),
            new("tool", "edit ok", ToolCallId: "t3_c1"),
            new("assistant", "Turn 3 done."),

            // Turn 4 (recent #1, preserved intact)
            new("user", "Turn 4: run tests"),
            MakeToolCallMessage("t4_c1", "run_command", """{"command":"dotnet test"}"""),
            new("tool", "All 10 passed", ToolCallId: "t4_c1"),
            new("assistant", "Turn 4 done.")
        };

        var msgIds = Enumerable.Range(0, msgs.Count).Select(i => $"m_{i}").ToList();
        var pinnedIds = new HashSet<string>(StringComparer.Ordinal) { "m_8" }; // t2_c1 tool response

        var result = await compactor.CompactAsync(new ContextCompactionRequest(
            SessionId: "s1",
            EpochId: "ep1",
            ModelContextWindow: 128_000,
            Messages: msgs,
            MessageIds: msgIds,
            PinnedMessageIds: pinnedIds,
            LastStepPromptTokens: 90_000,
            LastStepCompletionTokens: 255,
            AnchoredMessageCount: msgs.Count));

        Assert.True(result.WasCompacted);
        Assert.Equal(1, result.TierApplied);
        Assert.Equal("tier1_history_folding", result.Mode);

        // Zero role="system" anywhere in ViewMessages
        Assert.DoesNotContain(result.ViewMessages, m => string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase));

        // Turn 1 folded into user + assistant trajectory+conclusion
        Assert.Contains(result.ViewMessages, m => m.Role == "user" && (string?)m.Content == "Turn 1: check config");
        Assert.Contains(result.ViewMessages, m => m.Role == "assistant" &&
            ((string?)m.Content)!.Contains("[Tier 1 folded trajectory", StringComparison.Ordinal) &&
            ((string?)m.Content)!.Contains("Turn 1 conclusion: timeout is 30s.", StringComparison.Ordinal));

        // Turn 2 kept pinned t2_c1 paired with its assistant(tool_calls) while folding t2_c2
        var t2PinnedCallIdx = result.ViewMessages.ToList().FindIndex(m =>
            m.Role == "assistant" && m.ToolCalls is { Count: 1 } && m.ToolCalls[0].Id == "t2_c1");
        Assert.True(t2PinnedCallIdx >= 0);
        Assert.Equal("tool", result.ViewMessages[t2PinnedCallIdx + 1].Role);
        Assert.Equal("t2_c1", result.ViewMessages[t2PinnedCallIdx + 1].ToolCallId);

        // Turn 3 and Turn 4 completely intact (with legacy system converted to user)
        Assert.Contains(result.ViewMessages, m => m.ToolCallId == "t3_c1");
        Assert.Contains(result.ViewMessages, m => m.ToolCallId == "t4_c1");
        Assert.Contains(result.ViewMessages, m => m.Role == "user" && ((string?)m.Content)!.Contains("legacy mid-turn note"));

        // Global pairing invariant: every assistant(tool_calls) is immediately followed by matching tool responses
        for (var i = 0; i < result.ViewMessages.Count; i++)
        {
            var m = result.ViewMessages[i];
            if (m.Role == "assistant" && m.ToolCalls is { Count: > 0 })
            {
                for (var k = 0; k < m.ToolCalls.Count; k++)
                {
                    Assert.True(i + 1 + k < result.ViewMessages.Count);
                    var toolResp = result.ViewMessages[i + 1 + k];
                    Assert.Equal("tool", toolResp.Role);
                    Assert.Equal(m.ToolCalls[k].Id, toolResp.ToolCallId);
                }
            }
        }
    }

    [Fact]
    public async Task Tier2_ForkCachePreservesPrefixAnd3RoundOfficeRevisionLedger_EnforcesLoopGuard_AndFallsBackOn402()
    {
        var compactor = new ContextCompactor();
        var frozenTools = PromptAssembler.BuildFrozenTools([MakeTool("office_read"), MakeTool("office_write")]);
        var baselineText = "Expert: Legal Counsel\n[Workspace Rules]\nAlways verify contract numbers.";

        var msgs = new List<ChatCompletionMessage>
        {
            new("user", "第1轮：起草 500 万元采购合同 v1，交货期 2026-12-20。"),
            MakeToolCallMessage("c1", "office_write", """{"path":"contract_v1.docx"}"""),
            new("tool", """{"status":"ok","snapshotId":"snap_v1"}""", ToolCallId: "c1"),
            new("assistant", "已生成 v1。"),
            new("user", "第2轮领导批注：违约金上调至合同总额的 8%，保留原交货期。"),
            new("assistant", "已记录第2轮批注，准备生成 v2。"),
            new("user", "第3轮领导批注：付款条件改为验收后 15 个工作日内电汇 100%，并生成 v3。"),
            MakeToolCallMessage("c2", "office_read", """{"path":"ledger.xlsx","sheetName":"Budget","rowOffset":1,"rowLimit":40}"""),
            new("tool", "Sheet Budget rows 1-40 loaded", ToolCallId: "c2"),
            new("assistant", "正在整合第3轮批注生成 v3。")
        };

        var preCompactInput = new PreCompactContextInput(
            ActivePlan:
            [
                new PlanStepDto("p1", "生成 v1 初稿", "done"),
                new PlanStepDto("p2", "落实 3 轮领导修订并输出 v3", "in_progress")
            ],
            TouchedFiles:
            [
                new TouchedFileSnapshot("contract_v1.docx", "office_write", "snap_v1"),
                new TouchedFileSnapshot("contract_v2.docx", "office_update_docx", "snap_v2")
            ],
            OfficeArtifacts:
            [
                new OfficeArtifactState("contract_v3.docx", "docx", "pages 1-15", "v1 -> v2 -> v3", "已合并第1-2轮批注"),
                new OfficeArtifactState("ledger.xlsx", "xlsx", "Budget rows 1-40", "v1", "含 500 万元预算表")
            ],
            RevisionLedger:
            [
                new RevisionLedgerEntry(1, "user", "金额 500 万元，交货期 2026-12-20", true, "v1 已写入"),
                new RevisionLedgerEntry(2, "leader", "违约金上调至 8%", true, "v2 已更新"),
                new RevisionLedgerEntry(3, "leader", "验收后 15 个工作日内电汇 100%", false, "待写入 v3")
            ],
            ActiveDirRules: ["contracts/WORKFUNNY.md"],
            UnresolvedErrors: ["OFFICE_QA_BLOCKED: 第8页占位符待替换"]);

        CompactionLlmRequest? capturedRequest = null;

        // 1) Positive Fork-Cache Tier 2 (/compact)
        var forkResult = await compactor.CompactAsync(new ContextCompactionRequest(
            SessionId: "s_office",
            EpochId: "ep1",
            ModelContextWindow: 128_000,
            Messages: msgs,
            ForceCompact: true,
            TriggerReason: "slash_compact",
            FrozenBaselineText: baselineText,
            FrozenTools: frozenTools,
            PreCompactInput: preCompactInput,
            CompactionLlmCall: (req, _) =>
            {
                capturedRequest = req;
                return Task.FromResult(new CompactionLlmResult(true, "## 1. 目标交付物\n合同 v3\n## 2. 全部用户红线与修订台账\n3轮批注完整保留"));
            }));

        Assert.True(forkResult.WasCompacted);
        Assert.Equal(2, forkResult.TierApplied);
        Assert.Equal("fork_cache_llm", forkResult.Mode);
        Assert.False(forkResult.WasBlockedByLoopGuard);
        Assert.NotNull(capturedRequest);
        Assert.Equal("none", capturedRequest!.ToolChoice);
        Assert.Same(frozenTools, capturedRequest.FrozenTools);
        Assert.Equal(PromptAssembler.StaticSystemBlock0, capturedRequest.Prompt.ZoneASystem);
        Assert.Equal(baselineText, capturedRequest.Prompt.ZoneBFrozenBaseline);
        Assert.Contains("10. 不可丢弃原文锚点", capturedRequest.InstructionText);
        Assert.NotNull(forkResult.Snapshot);
        Assert.Equal(3, forkResult.Snapshot!.RevisionLedger.Count);
        Assert.Equal(3, forkResult.Snapshot.OfficeArtifacts.Count);
        Assert.Contains(forkResult.Snapshot.OfficeArtifacts, o => o.FilePath == "contract_v3.docx" && o.VersionLineage == "v1 -> v2 -> v3");
        Assert.Contains(forkResult.Snapshot.OfficeArtifacts, o => o.FilePath == "ledger.xlsx" && o.CursorOrPages == "Budget rows 1-40");
        Assert.Contains(forkResult.Snapshot.OfficeArtifacts, o => o.FilePath == "contract_v1.docx");
        Assert.Contains("v1 -> v2 -> v3", forkResult.PreservedStateJson);
        Assert.Contains("验收后 15 个工作日内电汇 100%", forkResult.PreservedStateJson);

        // 2) Simulated 402 failure triggers Deterministic Fallback preserving 3 rounds + office artifacts
        var fallbackResult = await compactor.CompactAsync(new ContextCompactionRequest(
            SessionId: "s_office",
            EpochId: "ep1",
            ModelContextWindow: 128_000,
            Messages: msgs,
            ForceCompact: true,
            TriggerReason: "credits_low_402",
            FrozenBaselineText: baselineText,
            FrozenTools: frozenTools,
            PreCompactInput: preCompactInput,
            Tier2CountInCurrentTurn: 1,
            CompactionLlmCall: (_, _) => Task.FromResult(new CompactionLlmResult(false, null, (int)HttpStatusCode.PaymentRequired, "Insufficient credits"))));

        Assert.True(fallbackResult.WasCompacted);
        Assert.Equal(2, fallbackResult.TierApplied);
        Assert.Equal("deterministic_fallback", fallbackResult.Mode);
        Assert.NotNull(fallbackResult.Anchor);
        Assert.Contains("Round 1", fallbackResult.Anchor!.SummaryMarkdown);
        Assert.Contains("Round 2", fallbackResult.Anchor.SummaryMarkdown);
        Assert.Contains("Round 3", fallbackResult.Anchor.SummaryMarkdown);
        Assert.Contains("v1 -> v2 -> v3", fallbackResult.Anchor.SummaryMarkdown);
        Assert.Contains("Budget rows 1-40", fallbackResult.Anchor.SummaryMarkdown);
        Assert.Contains("500 万元", fallbackResult.Anchor.SummaryMarkdown);
        Assert.Contains("snap_v1", fallbackResult.Anchor.SummaryMarkdown);

        // 3) Anti-infinite-loop guard: 3rd Tier 2 in same turn is refused!
        var loopBlocked = await compactor.CompactAsync(new ContextCompactionRequest(
            SessionId: "s_office",
            EpochId: "ep1",
            ModelContextWindow: 128_000,
            Messages: msgs,
            ForceCompact: true,
            Tier2CountInCurrentTurn: ContextCompactor.MaxTier2PerTurn));

        Assert.False(loopBlocked.WasCompacted);
        Assert.True(loopBlocked.WasBlockedByLoopGuard);
        Assert.Null(loopBlocked.TierApplied);
        Assert.Equal("loop_guard_blocked", loopBlocked.Mode);
    }

    [Fact]
    public void WorkspaceRuleLoader_DiscoversL1ToL3_WithFallbackProbeOrder_AndIntegratesWithZoneB()
    {
        var userGlobalDir = Path.Combine(_tempDir, "appdata-workfunny");
        var wsDir = Path.Combine(_tempDir, "repo");
        var dotWorkFunny = Path.Combine(wsDir, ".workfunny");
        var dotRules = Path.Combine(dotWorkFunny, "rules");
        Directory.CreateDirectory(userGlobalDir);
        Directory.CreateDirectory(dotRules);

        // L1: both WORKFUNNY.md and CLAUDE.md exist -> WORKFUNNY.md wins
        File.WriteAllText(Path.Combine(userGlobalDir, "WORKFUNNY.md"), "L1 global rule");
        File.WriteAllText(Path.Combine(userGlobalDir, "CLAUDE.md"), "L1 ignored fallback");

        // L2: only AGENTS.md exists -> AGENTS.md wins over CLAUDE.md
        File.WriteAllText(Path.Combine(wsDir, "AGENTS.md"), "L2 repo agents rule");
        File.WriteAllText(Path.Combine(wsDir, "CLAUDE.md"), "L2 ignored fallback");

        // L3: .workfunny/CLAUDE.md + .workfunny/rules/api.md + .workfunny/rules/hookify.local.md (local.md skipped by rule loader)
        File.WriteAllText(Path.Combine(dotWorkFunny, "CLAUDE.md"), "L3 dot dir rule");
        File.WriteAllText(Path.Combine(dotRules, "api.md"), "L3 api convention");
        File.WriteAllText(Path.Combine(dotRules, "block.local.md"), "Hookify declarative rule");

        var loader = new WorkspaceRuleLoader(userGlobalDir);
        var loaded = loader.LoadBaselineRules(wsDir);

        Assert.Equal(4, loaded.Rules.Count);
        Assert.Contains(loaded.Rules, r => r.Layer == RuleLayer.L1UserGlobal && r.Content == "L1 global rule");
        Assert.Contains(loaded.Rules, r => r.Layer == RuleLayer.L2WorkspaceRoot && r.Content == "L2 repo agents rule");
        Assert.Contains(loaded.Rules, r => r.Layer == RuleLayer.L3ProjectConfig && r.Content == "L3 dot dir rule");
        Assert.Contains(loaded.Rules, r => r.Layer == RuleLayer.L3ProjectConfig && r.Content == "L3 api convention");
        Assert.DoesNotContain(loaded.Rules, r => r.Content.Contains("Hookify declarative rule", StringComparison.Ordinal));
        Assert.DoesNotContain(loaded.Rules, r => r.Content.Contains("ignored fallback", StringComparison.Ordinal));

        var zoneBRules = WorkspaceRuleLoader.FormatForZoneB(loaded);
        var baseline = PromptAssembler.BuildFrozenBaseline(new FrozenBaselineInput(WorkspaceRules: zoneBRules));
        Assert.Contains("[Workspace Rules]", baseline.Text);
        Assert.Contains("L1 global rule", baseline.Text);
        Assert.Contains("L2 repo agents rule", baseline.Text);
        Assert.Contains("L3 api convention", baseline.Text);
    }

    [Fact]
    public void WorkspaceRuleLoader_Enforces200LineAnd12KbCaps_AndSafeAtIncludeDepthCycleAndEscapeBlocking()
    {
        var userGlobalDir = Path.Combine(_tempDir, "appdata-caps");
        var wsDir = Path.Combine(_tempDir, "ws-caps");
        var outsideDir = Path.Combine(_tempDir, "outside-secret");
        Directory.CreateDirectory(userGlobalDir);
        Directory.CreateDirectory(Path.Combine(wsDir, "docs"));
        Directory.CreateDirectory(outsideDir);

        File.WriteAllText(Path.Combine(outsideDir, "secret.txt"), "TOP_SECRET_KEY=12345");
        var junctionPath = Path.Combine(wsDir, "docs", "escape_junction");
        CreateJunction(junctionPath, outsideDir);

        // Depth chain: root (0) -> d1 (1) -> d2 (2) -> d3 (3) -> d4 (4, blocked)
        // Plus cycle: d1 -> cycle.md -> d1.md
        // Plus traversal escape: @../outside-secret/secret.txt
        // Plus junction escape: @docs/escape_junction/secret.txt
        // Plus rooted escape: @C:\Windows\win.ini
        File.WriteAllText(Path.Combine(wsDir, "docs", "d4.md"), "DEPTH_4_SHOULD_NOT_LOAD");
        File.WriteAllText(Path.Combine(wsDir, "docs", "d3.md"), "Depth3 OK\n@d4.md");
        File.WriteAllText(Path.Combine(wsDir, "docs", "d2.md"), "Depth2 OK\n@d3.md");
        File.WriteAllText(Path.Combine(wsDir, "docs", "cycle.md"), "InCycle\n@d1.md");
        File.WriteAllText(Path.Combine(wsDir, "docs", "d1.md"), "Depth1 OK\n@d2.md\n@cycle.md");

        var manyLines = string.Join('\n', Enumerable.Range(1, 250).Select(i => $"Line {i}"));
        File.WriteAllText(Path.Combine(wsDir, "docs", "big_lines.md"), manyLines);
        File.WriteAllText(Path.Combine(wsDir, "docs", "big_bytes.md"), new string('B', 20_000));

        File.WriteAllText(
            Path.Combine(wsDir, "WORKFUNNY.md"),
            "Header\n@docs/d1.md\n@../outside-secret/secret.txt\n@docs/escape_junction/secret.txt\n@C:\\Windows\\win.ini\nEmail user@example.com stays literal.");

        var loader = new WorkspaceRuleLoader(userGlobalDir);
        var loaded = loader.LoadBaselineRules(wsDir);

        var rootRule = Assert.Single(loaded.Rules);
        Assert.Contains("Depth1 OK", rootRule.Content);
        Assert.Contains("Depth2 OK", rootRule.Content);
        Assert.Contains("Depth3 OK", rootRule.Content);
        Assert.DoesNotContain("DEPTH_4_SHOULD_NOT_LOAD", rootRule.Content);
        Assert.DoesNotContain("TOP_SECRET_KEY", rootRule.Content);
        Assert.Contains("user@example.com", rootRule.Content);
        Assert.Contains("[include skipped: max depth 3", rootRule.Content);
        Assert.Contains("[include skipped: cycle detected", rootRule.Content);
        Assert.True(loaded.BlockedIncludes.Count >= 4);

        // Verify 200-line & 12KB caps directly
        var (cappedLinesText, lineCount, _, truncatedLines) = WorkspaceRuleLoader.EnforceRuleCaps(manyLines);
        Assert.True(truncatedLines);
        Assert.True(lineCount <= WorkspaceRuleLoader.MaxLinesPerRuleFile);
        Assert.Contains("[TRUNCATED:", cappedLinesText);

        var (_, _, byteCount, truncatedBytes) = WorkspaceRuleLoader.EnforceRuleCaps(new string('汉', 10_000)); // 30KB UTF-8
        Assert.True(truncatedBytes);
        Assert.True(byteCount <= WorkspaceRuleLoader.MaxBytesPerRuleFile);
    }

    [Fact]
    public void WorkspaceRuleLoader_LazyLoadsL4SubdirectoryRules_Deduplicates_AndBlocksOutsideWorkspace()
    {
        var wsDir = Path.Combine(_tempDir, "ws-l4");
        var subDir = Path.Combine(wsDir, "src", "billing");
        var outsideFile = Path.Combine(_tempDir, "outside.txt");
        Directory.CreateDirectory(subDir);
        File.WriteAllText(outsideFile, "outside");

        File.WriteAllText(Path.Combine(wsDir, "src", "AGENTS.md"), "Src layer rule");
        File.WriteAllText(Path.Combine(subDir, "WORKFUNNY.md"), "Billing decimal rule");
        var targetFile = Path.Combine(subDir, "Invoice.cs");
        File.WriteAllText(targetFile, "// code");

        var loader = new WorkspaceRuleLoader(Path.Combine(_tempDir, "empty-appdata"));
        var loadedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // First access loads src/AGENTS.md and src/billing/WORKFUNNY.md
        var first = loader.LoadSubdirectoryRulesForPath(wsDir, targetFile, loadedDirs);
        Assert.Equal(2, first.NewlyLoadedRules.Count);
        Assert.Equal("Src layer rule", first.NewlyLoadedRules[0].Content);
        Assert.Equal("Billing decimal rule", first.NewlyLoadedRules[1].Content);

        var zoneD = WorkspaceRuleLoader.FormatForZoneD(first.NewlyLoadedRules);
        Assert.Contains("<subdirectory_rules>", zoneD);
        Assert.Contains("Billing decimal rule", zoneD);

        // Second access in same directory returns empty (deduplicated)
        var second = loader.LoadSubdirectoryRulesForPath(wsDir, Path.Combine(subDir, "Tax.cs"), loadedDirs);
        Assert.Empty(second.NewlyLoadedRules);

        // Path outside workspace is rejected safely
        var escaped = loader.LoadSubdirectoryRulesForPath(wsDir, outsideFile, loadedDirs);
        Assert.Empty(escaped.NewlyLoadedRules);
        Assert.NotEmpty(escaped.Warnings);
    }

    [Fact]
    public async Task ExistingMutations_Tier0AndTier1_StayAppliedInViewMessagesAcrossStepGapAndBelowThreshold()
    {
        var compactor = new ContextCompactor();
        var rawBig1 = new string('A', 20_000);
        var rawBig2 = new string('B', 20_000);
        var msgs = new List<ChatCompletionMessage>
        {
            new("user", "Turn 1"),
            MakeToolCallMessage("c1", "read_file", """{"path":"a.txt"}"""),
            new("tool", rawBig1, ToolCallId: "c1"),
            new("assistant", "Turn 1 done."),
            new("user", "Turn 2"),
            MakeToolCallMessage("c2", "read_file", """{"path":"b.txt"}"""),
            new("tool", rawBig2, ToolCallId: "c2"),
            new("assistant", "Turn 2 done."),
            new("user", "Turn 3"),
            new("assistant", "Turn 3 done."),
            new("user", "Turn 4")
        };
        var ids = Enumerable.Range(0, msgs.Count).Select(i => $"m_{i}").ToList();

        // 1) Tier 0 mutation persists even when StepsSinceLastTier0 < 2 OR below Tier 0 threshold
        var tier0Mutations = new Dictionary<string, ContextViewMutationRecord>(StringComparer.Ordinal)
        {
            ["m_2"] = new ContextViewMutationRecord("m_2", 0, "[compacted tier=0 tool=read_file path=\"a.txt\" orig_chars=20000]", 5000)
        };

        var belowThreshold = await compactor.CompactAsync(new ContextCompactionRequest(
            SessionId: "s-mut",
            EpochId: "ep1",
            ModelContextWindow: 128_000,
            Messages: msgs,
            MessageIds: ids,
            ExistingMutations: tier0Mutations,
            LastStepPromptTokens: 20_000, // below 55%
            AnchoredMessageCount: msgs.Count));

        Assert.False(belowThreshold.WasCompacted);
        Assert.Equal("[compacted tier=0 tool=read_file path=\"a.txt\" orig_chars=20000]", belowThreshold.ViewMessages[2].Content);
        Assert.Equal(rawBig1, msgs[2].Content); // Raw list untouched

        var gapGuarded = await compactor.CompactAsync(new ContextCompactionRequest(
            SessionId: "s-mut",
            EpochId: "ep1",
            ModelContextWindow: 128_000,
            Messages: msgs,
            MessageIds: ids,
            ExistingMutations: tier0Mutations,
            LastStepPromptTokens: 68_000, // Tier 0 range
            AnchoredMessageCount: msgs.Count,
            StepsSinceLastTier0: 1)); // < 2

        Assert.False(gapGuarded.WasCompacted);
        Assert.Equal("[compacted tier=0 tool=read_file path=\"a.txt\" orig_chars=20000]", gapGuarded.ViewMessages[2].Content);

        // 2) Tier 1 mutation stays folded on subsequent step even if watermark drops below 72%
        var tier1Mutations = new Dictionary<string, ContextViewMutationRecord>(StringComparer.Ordinal)
        {
            ["m_1"] = new ContextViewMutationRecord("m_1", 1, "[Tier 1 folded trajectory (1 steps): read_file(a.txt)]", 2500),
            ["m_2"] = new ContextViewMutationRecord("m_2", 1, "[Tier 1 folded trajectory (1 steps): read_file(a.txt)]", 2500)
        };

        var afterTier1Drop = await compactor.CompactAsync(new ContextCompactionRequest(
            SessionId: "s-mut",
            EpochId: "ep1",
            ModelContextWindow: 128_000,
            Messages: msgs,
            MessageIds: ids,
            ExistingMutations: tier1Mutations,
            LastStepPromptTokens: 20_000,
            AnchoredMessageCount: msgs.Count));

        Assert.False(afterTier1Drop.WasCompacted);
        Assert.DoesNotContain(afterTier1Drop.ViewMessages, m => string.Equals(m.Content?.ToString(), rawBig1, StringComparison.Ordinal));
        Assert.Contains(afterTier1Drop.ViewMessages, m => m.Role == "assistant" && (m.Content?.ToString() ?? "").Contains("[Tier 1 folded trajectory (1 steps): read_file(a.txt)]", StringComparison.Ordinal));
        Assert.DoesNotContain(afterTier1Drop.ViewMessages, m => m.Role == "tool" && m.ToolCallId == "c1");
    }

    [Fact]
    public void WorkspaceRuleLoader_BlocksL0AtIncludes_PreservesFrontendAliases_EnforcesExpansionBudget_AndSkipsDotWorkFunnyInL4()
    {
        var userGlobalDir = Path.Combine(_tempDir, "appdata-t202-hardening");
        var wsDir = Path.Combine(_tempDir, "ws-t202-hardening");
        var dotRulesDir = Path.Combine(wsDir, ".workfunny", "rules");
        var certsDir = Path.Combine(wsDir, "certs");
        var keysDir = Path.Combine(wsDir, "keys");
        var docsDir = Path.Combine(wsDir, "docs");
        Directory.CreateDirectory(userGlobalDir);
        Directory.CreateDirectory(dotRulesDir);
        Directory.CreateDirectory(certsDir);
        Directory.CreateDirectory(keysDir);
        Directory.CreateDirectory(docsDir);

        // L0 secrets inside workspace that MUST be blocked when referenced via @path
        File.WriteAllText(Path.Combine(wsDir, ".env"), "SECRET_TOKEN=live_secret_123");
        File.WriteAllText(Path.Combine(wsDir, ".env."), "TRAILING_DOT_SECRET=456");
        File.WriteAllText(Path.Combine(certsDir, "server.pem"), "-----BEGIN PRIVATE KEY-----\nSECRET");
        File.WriteAllText(Path.Combine(keysDir, "id_rsa"), "SSH_PRIVATE_KEY_DATA");
        File.WriteAllText(Path.Combine(wsDir, ".env.example"), "EXAMPLE_ENV=ok");

        // Rules inside .workfunny/rules (covered by L3; L4 must skip .workfunny/rules/)
        File.WriteAllText(Path.Combine(dotRulesDir, "WORKFUNNY.md"), "L3_RULES_DIR_CONTENT");
        File.WriteAllText(Path.Combine(dotRulesDir, "api.md"), "L3_API_CONTENT");

        // Normal include + frontend alias + L0 includes + Billion Laughs fan-out (> 20 includes)
        var includeSb = new StringBuilder();
        includeSb.AppendLine("Frontend alias @/components/Button.vue and @/utils/format.ts must stay literal.");
        includeSb.AppendLine("Blocked secrets: @.env @certs/server.pem @keys/id_rsa");
        includeSb.AppendLine("Allowed template: @.env.example");

        for (var i = 1; i <= 25; i++)
        {
            var incPath = Path.Combine(docsDir, $"inc_{i:D2}.md");
            File.WriteAllText(incPath, $"Include item {i}");
            includeSb.AppendLine($"@docs/inc_{i:D2}.md");
        }

        File.WriteAllText(Path.Combine(wsDir, "WORKFUNNY.md"), includeSb.ToString());

        var loader = new WorkspaceRuleLoader(userGlobalDir);
        var baseline = loader.LoadBaselineRules(wsDir);

        var rootRule = Assert.Single(baseline.Rules, r => r.Layer == RuleLayer.L2WorkspaceRoot);
        Assert.DoesNotContain("live_secret_123", rootRule.Content);
        Assert.DoesNotContain("TRAILING_DOT_SECRET", rootRule.Content);
        Assert.DoesNotContain("BEGIN PRIVATE KEY", rootRule.Content);
        Assert.DoesNotContain("SSH_PRIVATE_KEY_DATA", rootRule.Content);
        Assert.Contains("EXAMPLE_ENV=ok", rootRule.Content);

        // Frontend path aliases MUST remain literal (not rewritten to [include blocked: ...])
        Assert.Contains("@/components/Button.vue", rootRule.Content);
        Assert.Contains("@/utils/format.ts", rootRule.Content);
        Assert.DoesNotContain(baseline.BlockedIncludes, b => b.Contains("@/components/Button.vue", StringComparison.Ordinal));

        // L0 includes were blocked
        Assert.Contains(baseline.BlockedIncludes, b => b.StartsWith("@.env ", StringComparison.Ordinal));
        Assert.Contains(baseline.BlockedIncludes, b => b.StartsWith("@certs/server.pem ", StringComparison.Ordinal));
        Assert.Contains(baseline.BlockedIncludes, b => b.StartsWith("@keys/id_rsa ", StringComparison.Ordinal));

        // Expansion budget capped at <= 20 included files
        Assert.True(rootRule.IncludedFiles.Count <= WorkspaceRuleLoader.MaxTotalIncludedFilesPerRule);
        Assert.Contains(baseline.BlockedIncludes, b => b.Contains("max_include_files_20", StringComparison.Ordinal));

        // L4 probing inside .workfunny/rules/ must skip to prevent duplicate loading with L3
        var loadedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var l4DotRules = loader.LoadSubdirectoryRulesForPath(wsDir, Path.Combine(dotRulesDir, "api.md"), loadedDirs);
        Assert.Empty(l4DotRules.NewlyLoadedRules);

        // Also verify cumulative 64KB byte budget across large included files
        var wsBytesDir = Path.Combine(_tempDir, "ws-bytes-budget");
        Directory.CreateDirectory(Path.Combine(wsBytesDir, "chunks"));
        var rootBytesSb = new StringBuilder();
        for (var i = 1; i <= 10; i++)
        {
            File.WriteAllText(Path.Combine(wsBytesDir, "chunks", $"c{i}.md"), new string((char)('A' + i - 1), 11 * 1024));
            rootBytesSb.AppendLine($"@chunks/c{i}.md");
        }
        File.WriteAllText(Path.Combine(wsBytesDir, "WORKFUNNY.md"), rootBytesSb.ToString());
        var bytesResult = loader.LoadBaselineRules(wsBytesDir);
        var bytesRule = Assert.Single(bytesResult.Rules);
        Assert.True(bytesRule.IncludedFiles.Count < 10);
        Assert.Contains(bytesResult.BlockedIncludes, b => b.Contains("max_expanded_bytes_", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Tier2_SingleTurn15StepToolLoop_ReducesTokens_AndMaintainsStrictPairing()
    {
        var compactor = new ContextCompactor();
        var msgs = new List<ChatCompletionMessage>
        {
            new("user", "Inspect 16 source modules and summarize findings.")
        };

        for (var i = 1; i <= 16; i++)
        {
            var callId = $"call_{i}";
            msgs.Add(MakeToolCallMessage(callId, "read_file", $"{{\"path\":\"src/Module{i}.cs\"}}"));
            msgs.Add(new("tool", $"Module{i} content: " + new string((char)('A' + (i % 26)), 1_200), ToolCallId: callId));
        }

        var result = await compactor.CompactAsync(new ContextCompactionRequest(
            SessionId: "s-single-turn",
            EpochId: "ep1",
            ModelContextWindow: 128_000,
            Messages: msgs,
            ForceCompact: true,
            TriggerReason: "auto_tier2",
            CompactionLlmCall: (_, _) => Task.FromResult(new CompactionLlmResult(
                true,
                "## 1. 目标交付物\n模块分析\n## 8. 当前步骤\n已完成16步读取"))));

        Assert.True(result.WasCompacted);
        Assert.Equal(2, result.TierApplied);
        Assert.True(
            result.AfterEstimatedTokens < result.WatermarkBefore.EstimatedTokens,
            $"Expected AfterEstimatedTokens ({result.AfterEstimatedTokens}) < WatermarkBefore ({result.WatermarkBefore.EstimatedTokens})");

        // Only trailing 1~2 tool groups preserved (not all 16!)
        var toolCount = result.ViewMessages.Count(m => m.Role == "tool");
        Assert.InRange(toolCount, 1, 2);
        Assert.DoesNotContain(result.ViewMessages, m => m.ToolCallId == "call_1");
        Assert.Contains(result.ViewMessages, m => m.ToolCallId == "call_16");

        // Pairing invariant
        for (var i = 0; i < result.ViewMessages.Count; i++)
        {
            var m = result.ViewMessages[i];
            if (m.Role == "assistant" && m.ToolCalls is { Count: > 0 })
            {
                for (var k = 0; k < m.ToolCalls.Count; k++)
                {
                    Assert.True(i + 1 + k < result.ViewMessages.Count);
                    Assert.Equal("tool", result.ViewMessages[i + 1 + k].Role);
                    Assert.Equal(m.ToolCalls[k].Id, result.ViewMessages[i + 1 + k].ToolCallId);
                }
            }
        }
    }

    [Fact]
    public async Task ContextCompactor_EqualLengthRepair_NoDoubleSummary_ToolErrorFallback_AndPreCompactAnchors()
    {
        var compactor = new ContextCompactor();

        // 1. Equal-length repair: drop orphan tool (-1) + insert [TOOL_INTERRUPTED] (+1) => Count stays 3!
        // Plus mid-conversation role="system" must be converted on early-return path too.
        var danglingEqualLength = new List<ChatCompletionMessage>
        {
            new("tool", "orphan output", ToolCallId: "orphan_0"),
            new("system", "mid system note"),
            MakeToolCallMessage("c_dangling", "read_file", """{"path":"x.cs"}"""),
            new("user", "continue after interrupt")
        };

        var earlyReturn = await compactor.CompactAsync(new ContextCompactionRequest(
            SessionId: "s-eq",
            EpochId: "ep1",
            ModelContextWindow: 128_000,
            Messages: danglingEqualLength,
            LastStepPromptTokens: 1_000));

        Assert.False(earlyReturn.WasCompacted);
        Assert.DoesNotContain(earlyReturn.ViewMessages, m => string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(earlyReturn.ViewMessages, m => m.ToolCallId == "orphan_0");
        var callIdx = earlyReturn.ViewMessages.ToList().FindIndex(m => m.Role == "assistant" && m.ToolCalls is { Count: 1 });
        Assert.True(callIdx >= 0);
        Assert.Equal("tool", earlyReturn.ViewMessages[callIdx + 1].Role);
        Assert.Equal("c_dangling", earlyReturn.ViewMessages[callIdx + 1].ToolCallId);
        Assert.Contains("[TOOL_INTERRUPTED]", earlyReturn.ViewMessages[callIdx + 1].Content?.ToString());

        // 2. No double [Compaction Summary] when Messages already starts with [Compaction Summary] AND ExistingCompactionAnchor is set
        var existingSummaryMsgs = new List<ChatCompletionMessage>
        {
            new("user", "[Compaction Summary]\nPrevious summary"),
            new("assistant", "Ack"),
            new("user", "Next task"),
            MakeToolCallMessage("c_err_txt", "run_command", """{"command":"dotnet build"}"""),
            new("tool", "[TOOL_ERROR] CS1002 ; expected", ToolCallId: "c_err_txt"),
            new("assistant", "Fixing error.")
        };
        var msgIds = Enumerable.Range(0, existingSummaryMsgs.Count).Select(i => $"id_{i}").ToList();
        // Metadata exists with default IsError=false, IsErrorResolved=false -> text fallback MUST still detect [TOOL_ERROR]
        var metaById = new Dictionary<string, ContextMessageMetadata>(StringComparer.Ordinal)
        {
            ["id_4"] = new ContextMessageMetadata("id_4", ToolName: "run_command", IsError: false, IsErrorResolved: false)
        };

        CompactionLlmRequest? captured = null;
        var anchors = new[]
        {
            new PreCompactAnchor("loaded_skills", "Loaded Skills", "office-audit, legal-review")
        };

        var tier2Res = await compactor.CompactAsync(new ContextCompactionRequest(
            SessionId: "s-double",
            EpochId: "ep1",
            ModelContextWindow: 128_000,
            Messages: existingSummaryMsgs,
            MessageIds: msgIds,
            MetadataById: metaById,
            ForceCompact: true,
            ExistingCompactionAnchor: new CompactionAnchor("Previous summary"),
            PreCompactAnchors: anchors,
            CompactionLlmCall: (req, _) =>
            {
                captured = req;
                return Task.FromResult(new CompactionLlmResult(false, null, 402, "fallback"));
            }));

        Assert.NotNull(captured);
        var summaryCount = captured!.Prompt.ZoneCAndDMessages.Count(m =>
            m.Role == "user" && (m.Content?.ToString() ?? "").StartsWith("[Compaction Summary]", StringComparison.Ordinal));
        Assert.Equal(1, summaryCount);

        // Text fallback detected [TOOL_ERROR] even when metadata object existed with IsError=false
        Assert.NotNull(tier2Res.Snapshot);
        Assert.Contains(tier2Res.Snapshot!.UnresolvedErrors, e => e.Contains("[TOOL_ERROR] CS1002", StringComparison.Ordinal));

        // PreCompactAnchors merged into Snapshot & deterministic fallback summary
        Assert.NotNull(tier2Res.Snapshot.PreCompactAnchors);
        Assert.Contains(tier2Res.Snapshot.PreCompactAnchors!, a => a.Key == "loaded_skills" && a.Content.Contains("office-audit", StringComparison.Ordinal));
        Assert.Contains("office-audit", tier2Res.PreservedStateJson);
        Assert.Contains("office-audit", tier2Res.Anchor!.SummaryMarkdown);
    }
}
