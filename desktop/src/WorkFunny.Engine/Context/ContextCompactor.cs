using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Hooks;

namespace WorkFunny.Engine.Context;

public sealed record TokenWatermarkInput(
    int ModelContextWindow,
    IReadOnlyList<ChatCompletionMessage> Messages,
    int LastStepPromptTokens = 0,
    int LastStepCompletionTokens = 0,
    int AnchoredMessageCount = 0,
    string? SystemPrefixText = null,
    int ReservedOutputTokens = ContextCompactor.DefaultReservedOutputTokens,
    int SafetyMarginTokens = ContextCompactor.DefaultSafetyMarginTokens);

public sealed record TokenWatermarkEstimate(
    int EffectiveBudget,
    int EstimatedTokens,
    double UtilizationRatio,
    bool UsedServerAnchor,
    int DeltaTokens,
    int? RecommendedTier);

public sealed record ContextMessageMetadata(
    string MessageId,
    string? ToolName = null,
    string? TargetPath = null,
    string? SpillFilePath = null,
    string? PageOrCursor = null,
    bool Pinned = false,
    bool IsError = false,
    bool IsErrorResolved = false);

public sealed record ContextViewMutationRecord(
    string TargetMessageId,
    int Tier,
    string ReplacementText,
    int SavedTokens,
    string? ToolName = null,
    string? TargetPath = null,
    string? SpillFilePath = null);

public sealed record TouchedFileSnapshot(
    string Path,
    string Operation,
    string? SnapshotId = null);

public sealed record OfficeArtifactState(
    string FilePath,
    string ArtifactKind,
    string? CursorOrPages = null,
    string? VersionLineage = null,
    string? Notes = null);

public sealed record RevisionLedgerEntry(
    int Round,
    string Author,
    string Instruction,
    bool Fulfilled,
    string? Evidence = null);

public sealed record PreCompactContextInput(
    IReadOnlyList<PlanStepDto>? ActivePlan = null,
    IReadOnlyList<TouchedFileSnapshot>? TouchedFiles = null,
    IReadOnlyList<OfficeArtifactState>? OfficeArtifacts = null,
    IReadOnlyList<RevisionLedgerEntry>? RevisionLedger = null,
    IReadOnlyList<string>? ActiveDirRules = null,
    IReadOnlyList<string>? UnresolvedErrors = null,
    IReadOnlyList<PreCompactAnchor>? PreCompactAnchors = null);

public sealed record PreCompactSnapshot(
    IReadOnlyList<PlanStepDto> ActivePlan,
    IReadOnlyList<TouchedFileSnapshot> TouchedFiles,
    IReadOnlyList<OfficeArtifactState> OfficeArtifacts,
    IReadOnlyList<RevisionLedgerEntry> RevisionLedger,
    IReadOnlyList<string> ActiveDirRules,
    IReadOnlyList<string> UnresolvedErrors,
    DateTimeOffset CapturedAtUtc,
    IReadOnlyList<PreCompactAnchor>? PreCompactAnchors = null);

public sealed record CompactionLlmRequest(
    AssembledPrompt Prompt,
    IReadOnlyList<ToolDefinition>? FrozenTools,
    string ToolChoice,
    PreCompactSnapshot Snapshot,
    string InstructionText,
    string TriggerReason);

public sealed record CompactionLlmResult(
    bool Success,
    string? SummaryMarkdown,
    int? StatusCode = null,
    string? ErrorMessage = null);

public sealed record ContextCompactionRequest(
    string SessionId,
    string EpochId,
    int ModelContextWindow,
    IReadOnlyList<ChatCompletionMessage> Messages,
    IReadOnlyList<string>? MessageIds = null,
    IReadOnlyDictionary<int, ContextMessageMetadata>? MetadataByIndex = null,
    IReadOnlyDictionary<string, ContextMessageMetadata>? MetadataById = null,
    IReadOnlySet<string>? PinnedMessageIds = null,
    IReadOnlySet<string>? UnresolvedErrorMessageIds = null,
    IReadOnlyDictionary<string, ContextViewMutationRecord>? ExistingMutations = null,
    int LastStepPromptTokens = 0,
    int LastStepCompletionTokens = 0,
    int AnchoredMessageCount = 0,
    int StepsSinceLastTier0 = 0,
    int Tier2CountInCurrentTurn = 0,
    bool ForceCompact = false,
    string TriggerReason = "auto",
    string? FrozenBaselineText = null,
    CompactionAnchor? ExistingCompactionAnchor = null,
    IReadOnlyList<ToolDefinition>? FrozenTools = null,
    PreCompactContextInput? PreCompactInput = null,
    Func<CompactionLlmRequest, CancellationToken, Task<CompactionLlmResult>>? CompactionLlmCall = null,
    int ReservedOutputTokens = ContextCompactor.DefaultReservedOutputTokens,
    int SafetyMarginTokens = ContextCompactor.DefaultSafetyMarginTokens,
    IReadOnlyList<PreCompactAnchor>? PreCompactAnchors = null);

public sealed record ContextCompactionResult(
    int? TierApplied,
    string Mode,
    bool WasCompacted,
    bool WasBlockedByLoopGuard,
    TokenWatermarkEstimate WatermarkBefore,
    int AfterEstimatedTokens,
    int SavedTokens,
    IReadOnlyList<ChatCompletionMessage> ViewMessages,
    IReadOnlyList<ContextViewMutationRecord> NewMutations,
    CompactionAnchor? Anchor = null,
    PreCompactSnapshot? Snapshot = null,
    string? PreservedStateJson = null,
    string? SkipReason = null);

/// <summary>
/// Three-tier progressive context compaction state machine:
/// - Tier 0 (55%-72% EffectiveBudget): non-destructive view micro-compaction of old large tool outputs.
/// - Tier 1 (72%-85% EffectiveBudget): lossless folding of older turns' intermediate tool chains while preserving last 2 turns and tool_calls/tool pairings.
/// - Tier 2 (>=85% EffectiveBudget or forced /compact / 402): PreCompact deterministic snapshot + Fork-Cache 10-section summary (tool_choice="none") with loop guard and deterministic fallback.
/// </summary>
public sealed partial class ContextCompactor
{
    public const int DefaultReservedOutputTokens = 8_192;
    public const int DefaultSafetyMarginTokens = 4_096;
    public const int MinEffectiveBudgetTokens = 4_096;

    public const double Tier0ThresholdRatio = 0.55;
    public const double Tier1ThresholdRatio = 0.72;
    public const double Tier2ThresholdRatio = 0.85;

    public const int MinClearAtLeastTokens = 6_000;
    public const double ClearAtLeastBudgetRatio = 0.12;
    public const int MinStepsBetweenTier0 = 2;

    public const int Tier0ProtectRecentToolResults = 4;
    public const int Tier0ProtectRecentUnresolvedErrors = 2;
    public const int Tier0MinLargeToolOutputChars = 600;
    public const int Tier1PreserveRecentTurns = 2;
    public const int MaxTier2PerTurn = 2;
    public const int TokensPerImage = 1_200;

    private static readonly JsonSerializerOptions SnapshotJsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly HashSet<string> ProtectedToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "update_plan",
        "save_memory",
        "search_memory"
    };

    [GeneratedRegex(@"\[OUTPUT_SPILLED_TO_DISK\]\s*(?:path\s*[:=]\s*)?(?<path>[^\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled, matchTimeoutMilliseconds: 200)]
    private static partial Regex SpillPathRegex();

    public static int ComputeEffectiveBudget(
        int modelContextWindow,
        int reservedOutputTokens = DefaultReservedOutputTokens,
        int safetyMarginTokens = DefaultSafetyMarginTokens)
    {
        var raw = modelContextWindow - Math.Max(0, reservedOutputTokens) - Math.Max(0, safetyMarginTokens);
        return Math.Max(MinEffectiveBudgetTokens, raw);
    }

    public static int ComputeClearAtLeastTokens(int effectiveBudget)
        => Math.Max(MinClearAtLeastTokens, (int)(ClearAtLeastBudgetRatio * Math.Max(MinEffectiveBudgetTokens, effectiveBudget)));

    public static int EstimateTokensForText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var cjkCount = 0;
        var nonCjkCount = 0;

        foreach (var ch in text)
        {
            if (IsCjkChar(ch))
            {
                cjkCount++;
            }
            else
            {
                nonCjkCount++;
            }
        }

        var tokens = (cjkCount / 1.5) + (nonCjkCount / 3.8);
        return Math.Max(1, (int)Math.Ceiling(tokens));
    }

    public static int EstimateTokensForMessage(ChatCompletionMessage? message)
    {
        if (message is null)
        {
            return 0;
        }

        var total = 4; // role/framing overhead
        if (!string.IsNullOrWhiteSpace(message.ToolCallId))
        {
            total += 4;
        }

        total += EstimateTokensForContent(message.Content);

        if (message.ToolCalls is { Count: > 0 })
        {
            foreach (var tc in message.ToolCalls)
            {
                if (tc is null)
                {
                    continue;
                }

                total += 8;
                total += EstimateTokensForText(tc.Function?.Name);
                total += EstimateTokensForText(tc.Function?.Arguments);
            }
        }

        return total;
    }

    public static int EstimateConversationTokens(
        IReadOnlyList<ChatCompletionMessage> messages,
        string? systemPrefixText = null)
    {
        var total = EstimateTokensForText(systemPrefixText);
        if (messages is null || messages.Count == 0)
        {
            return total;
        }

        foreach (var msg in messages)
        {
            total += EstimateTokensForMessage(msg);
        }

        return total;
    }

    public static TokenWatermarkEstimate EstimateWatermark(TokenWatermarkInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var effectiveBudget = ComputeEffectiveBudget(
            input.ModelContextWindow,
            input.ReservedOutputTokens,
            input.SafetyMarginTokens);

        var messages = input.Messages ?? Array.Empty<ChatCompletionMessage>();
        int estimatedTokens;
        bool usedServerAnchor;
        int deltaTokens;

        if (input.LastStepPromptTokens > 0)
        {
            usedServerAnchor = true;
            var anchorBase = input.LastStepPromptTokens + Math.Max(0, input.LastStepCompletionTokens);
            var anchoredCount = Math.Clamp(input.AnchoredMessageCount, 0, messages.Count);
            deltaTokens = 0;
            for (var i = anchoredCount; i < messages.Count; i++)
            {
                deltaTokens += EstimateTokensForMessage(messages[i]);
            }

            estimatedTokens = anchorBase + deltaTokens;
        }
        else
        {
            usedServerAnchor = false;
            estimatedTokens = EstimateConversationTokens(messages, input.SystemPrefixText);
            deltaTokens = estimatedTokens;
        }

        var ratio = effectiveBudget > 0 ? (double)estimatedTokens / effectiveBudget : 1.0;
        int? recommendedTier = ratio switch
        {
            >= Tier2ThresholdRatio => 2,
            >= Tier1ThresholdRatio => 1,
            >= Tier0ThresholdRatio => 0,
            _ => null
        };

        return new TokenWatermarkEstimate(
            effectiveBudget,
            estimatedTokens,
            ratio,
            usedServerAnchor,
            deltaTokens,
            recommendedTier);
    }

    public async Task<ContextCompactionResult> CompactAsync(
        ContextCompactionRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Messages);

        var systemPrefix = BuildCombinedSystemPrefix(request.FrozenBaselineText);
        var (projectedRequest, projectedMessages, appliedExistingTier1) = ApplyExistingMutationsToView(request);

        TokenWatermarkEstimate watermark;
        if (request.LastStepPromptTokens > 0)
        {
            watermark = EstimateWatermark(new TokenWatermarkInput(
                request.ModelContextWindow,
                request.Messages,
                request.LastStepPromptTokens,
                request.LastStepCompletionTokens,
                request.AnchoredMessageCount,
                systemPrefix,
                request.ReservedOutputTokens,
                request.SafetyMarginTokens));
        }
        else
        {
            watermark = EstimateWatermark(new TokenWatermarkInput(
                request.ModelContextWindow,
                projectedMessages,
                0,
                0,
                0,
                systemPrefix,
                request.ReservedOutputTokens,
                request.SafetyMarginTokens));
        }

        if (!request.ForceCompact && watermark.RecommendedTier is null)
        {
            return new ContextCompactionResult(
                TierApplied: null,
                Mode: "none",
                WasCompacted: false,
                WasBlockedByLoopGuard: false,
                WatermarkBefore: watermark,
                AfterEstimatedTokens: watermark.EstimatedTokens,
                SavedTokens: 0,
                ViewMessages: projectedMessages,
                NewMutations: Array.Empty<ContextViewMutationRecord>(),
                SkipReason: "below_tier0_threshold");
        }

        // Tier 2: >= 85% budget OR ForceCompact (/compact or 402 fallback)
        if (request.ForceCompact || watermark.RecommendedTier == 2)
        {
            return await ExecuteTier2Async(request, projectedRequest, watermark, projectedMessages, ct).ConfigureAwait(false);
        }

        // Tier 1: 72%–85% budget
        if (watermark.RecommendedTier == 1)
        {
            var tier1 = ExecuteTier1(projectedRequest, watermark, projectedMessages);
            if (tier1.WasCompacted)
            {
                return tier1;
            }

            // If there were no earlier turns to fold (e.g., single giant turn), try Tier 0 non-destructive micro-compaction.
            return ExecuteTier0(projectedRequest, watermark, projectedMessages);
        }

        // Tier 0: 55%–72% budget
        _ = appliedExistingTier1;
        return ExecuteTier0(projectedRequest, watermark, projectedMessages);
    }

    private static (ContextCompactionRequest ProjectedRequest, List<ChatCompletionMessage> ProjectedMessages, bool AppliedTier1)
        ApplyExistingMutationsToView(ContextCompactionRequest request)
    {
        var rawMessages = request.Messages;
        if (rawMessages.Count == 0)
        {
            return (request, [], false);
        }

        if (request.ExistingMutations is null || request.ExistingMutations.Count == 0)
        {
            var sanitized = rawMessages.ToList();
            EnsureNoSystemMessagesAndPairedTools(sanitized);
            var sanitizedReq = sanitized.Count == rawMessages.Count
                ? request with { Messages = sanitized }
                : request with { Messages = sanitized, MessageIds = null, MetadataByIndex = null };
            return (sanitizedReq, sanitized, false);
        }

        var rawIds = new string[rawMessages.Count];
        for (var i = 0; i < rawMessages.Count; i++)
        {
            var msgId = request.MessageIds is not null && i < request.MessageIds.Count && !string.IsNullOrWhiteSpace(request.MessageIds[i])
                ? request.MessageIds[i]
                : $"msg_{i}";
            if (request.MetadataByIndex is not null &&
                request.MetadataByIndex.TryGetValue(i, out var idxMeta) &&
                !string.IsNullOrWhiteSpace(idxMeta.MessageId))
            {
                msgId = idxMeta.MessageId;
            }
            rawIds[i] = msgId;
        }

        var tier0Applied = new List<ChatCompletionMessage>(rawMessages.Count);
        var hasTier1InMessages = false;
        for (var i = 0; i < rawMessages.Count; i++)
        {
            var msg = rawMessages[i];
            if (request.ExistingMutations.TryGetValue(rawIds[i], out var mut))
            {
                if (mut.Tier == 0)
                {
                    msg = msg with { Content = mut.ReplacementText };
                }
                else if (mut.Tier == 1)
                {
                    hasTier1InMessages = true;
                }
            }
            tier0Applied.Add(msg);
        }

        if (!hasTier1InMessages)
        {
            var originalCount = tier0Applied.Count;
            EnsureNoSystemMessagesAndPairedTools(tier0Applied);
            var projectedReq0 = tier0Applied.Count == originalCount
                ? request with { Messages = tier0Applied }
                : request with { Messages = tier0Applied, MessageIds = null, MetadataByIndex = null };
            return (projectedReq0, tier0Applied, false);
        }

        var bodyStartIndex = 0;
        if (tier0Applied.Count >= 2 &&
            IsRole(tier0Applied[0], "user") &&
            ExtractPlainText(tier0Applied[0].Content).StartsWith("[Compaction Summary]", StringComparison.Ordinal) &&
            IsRole(tier0Applied[1], "assistant"))
        {
            bodyStartIndex = 2;
        }

        var projected = new List<ChatCompletionMessage>(tier0Applied.Count);
        var projectedIds = new List<string>(tier0Applied.Count);
        Dictionary<int, ContextMessageMetadata>? projectedMetaByIndex = request.MetadataByIndex is not null
            ? new Dictionary<int, ContextMessageMetadata>()
            : null;

        void AddProjected(int srcIdx, ChatCompletionMessage m, string id)
        {
            var destIdx = projected.Count;
            projected.Add(IsRole(m, "system") ? ConvertLegacySystemToUser(m) : m);
            projectedIds.Add(id);
            if (projectedMetaByIndex is not null &&
                srcIdx >= 0 &&
                request.MetadataByIndex is not null &&
                request.MetadataByIndex.TryGetValue(srcIdx, out var srcMeta))
            {
                projectedMetaByIndex[destIdx] = srcMeta;
            }
        }

        for (var i = 0; i < bodyStartIndex; i++)
        {
            AddProjected(i, tier0Applied[i], rawIds[i]);
        }

        var turns = SegmentIntoTurns(tier0Applied, bodyStartIndex);
        foreach (var (turnStart, turnEnd) in turns)
        {
            string? trajectoryLine = null;
            for (var i = turnStart; i <= turnEnd; i++)
            {
                if (request.ExistingMutations.TryGetValue(rawIds[i], out var mut) && mut.Tier == 1)
                {
                    trajectoryLine ??= mut.ReplacementText;
                }
            }

            if (trajectoryLine is null)
            {
                for (var i = turnStart; i <= turnEnd; i++)
                {
                    AddProjected(i, tier0Applied[i], rawIds[i]);
                }
                continue;
            }

            var hasFinalAssistant = turnEnd >= turnStart &&
                                    IsRole(tier0Applied[turnEnd], "assistant") &&
                                    (tier0Applied[turnEnd].ToolCalls is null || tier0Applied[turnEnd].ToolCalls!.Count == 0) &&
                                    !(request.ExistingMutations.TryGetValue(rawIds[turnEnd], out var endMut) && endMut.Tier == 1);

            var bodyEnd = hasFinalAssistant ? turnEnd - 1 : turnEnd;
            for (var i = turnStart; i <= bodyEnd; i++)
            {
                if (request.ExistingMutations.TryGetValue(rawIds[i], out var mut) && mut.Tier == 1)
                {
                    continue;
                }
                AddProjected(i, tier0Applied[i], rawIds[i]);
            }

            if (hasFinalAssistant)
            {
                var origFinal = tier0Applied[turnEnd];
                var origText = ExtractPlainText(origFinal.Content).Trim();
                var merged = origText.StartsWith(trajectoryLine, StringComparison.Ordinal)
                    ? origText
                    : (string.IsNullOrEmpty(origText) ? trajectoryLine : $"{trajectoryLine}\n{origText}");
                AddProjected(turnEnd, origFinal with { Content = merged, ToolCalls = null }, rawIds[turnEnd]);
            }
            else
            {
                AddProjected(-1, new ChatCompletionMessage("assistant", trajectoryLine), $"t1_folded_{turnStart}");
            }
        }

        var beforeProjectedCount = projected.Count;
        EnsureNoSystemMessagesAndPairedTools(projected);
        var projectedReq1 = projected.Count == beforeProjectedCount
            ? request with
            {
                Messages = projected,
                MessageIds = projectedIds,
                MetadataByIndex = projectedMetaByIndex
            }
            : request with
            {
                Messages = projected,
                MessageIds = null,
                MetadataByIndex = null
            };
        return (projectedReq1, projected, true);
    }

    private ContextCompactionResult ExecuteTier0(
        ContextCompactionRequest request,
        TokenWatermarkEstimate watermark,
        List<ChatCompletionMessage> rawViewCopy)
    {
        if (request.StepsSinceLastTier0 < MinStepsBetweenTier0)
        {
            return new ContextCompactionResult(
                TierApplied: null,
                Mode: "none",
                WasCompacted: false,
                WasBlockedByLoopGuard: false,
                WatermarkBefore: watermark,
                AfterEstimatedTokens: watermark.EstimatedTokens,
                SavedTokens: 0,
                ViewMessages: rawViewCopy,
                NewMutations: Array.Empty<ContextViewMutationRecord>(),
                SkipReason: $"tier0_step_gap_guard({request.StepsSinceLastTier0}<{MinStepsBetweenTier0})");
        }

        var messages = request.Messages;
        var resolvedMeta = ResolveAllMessageMetadata(request);

        // Identify protected indices:
        // 1) Most recent 4 tool results
        var recentToolIndices = new HashSet<int>();
        for (var i = messages.Count - 1; i >= 0 && recentToolIndices.Count < Tier0ProtectRecentToolResults; i--)
        {
            if (IsRole(messages[i], "tool"))
            {
                recentToolIndices.Add(i);
            }
        }

        // 2) Most recent 2 unresolved errors
        var recentUnresolvedErrorIndices = new HashSet<int>();
        for (var i = messages.Count - 1; i >= 0 && recentUnresolvedErrorIndices.Count < Tier0ProtectRecentUnresolvedErrors; i--)
        {
            var meta = resolvedMeta[i];
            if (IsUnresolvedErrorMessage(messages[i], meta, request.UnresolvedErrorMessageIds))
            {
                recentUnresolvedErrorIndices.Add(i);
            }
        }

        var clearAtLeast = ComputeClearAtLeastTokens(watermark.EffectiveBudget);
        var candidateMutations = new List<(int Index, ContextViewMutationRecord Mutation)>();
        var totalSavedTokens = 0;

        for (var i = 0; i < messages.Count; i++)
        {
            var msg = messages[i];
            if (!IsRole(msg, "tool"))
            {
                continue;
            }

            var meta = resolvedMeta[i];
            if (request.ExistingMutations is not null &&
                request.ExistingMutations.ContainsKey(meta.MessageId))
            {
                continue;
            }

            if (recentToolIndices.Contains(i) || recentUnresolvedErrorIndices.Contains(i))
            {
                continue;
            }

            if (IsPinned(meta, request.PinnedMessageIds))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(meta.ToolName) && ProtectedToolNames.Contains(meta.ToolName))
            {
                continue;
            }

            var contentText = ExtractPlainText(msg.Content);
            if (contentText.Length <= Tier0MinLargeToolOutputChars)
            {
                continue;
            }

            var replacement = BuildTier0DenseHandle(msg, meta, contentText.Length);
            var beforeTok = EstimateTokensForText(contentText);
            var afterTok = EstimateTokensForText(replacement);
            var saved = beforeTok - afterTok;
            if (saved <= 0)
            {
                continue;
            }

            totalSavedTokens += saved;
            candidateMutations.Add((i, new ContextViewMutationRecord(
                meta.MessageId,
                Tier: 0,
                ReplacementText: replacement,
                SavedTokens: saved,
                ToolName: meta.ToolName,
                TargetPath: meta.TargetPath,
                SpillFilePath: meta.SpillFilePath)));
        }

        if (candidateMutations.Count == 0 || totalSavedTokens < clearAtLeast)
        {
            return new ContextCompactionResult(
                TierApplied: null,
                Mode: "none",
                WasCompacted: false,
                WasBlockedByLoopGuard: false,
                WatermarkBefore: watermark,
                AfterEstimatedTokens: watermark.EstimatedTokens,
                SavedTokens: 0,
                ViewMessages: rawViewCopy,
                NewMutations: Array.Empty<ContextViewMutationRecord>(),
                SkipReason: $"tier0_below_clear_at_least({totalSavedTokens}<{clearAtLeast})");
        }

        var viewMessages = new List<ChatCompletionMessage>(messages);
        var mutations = new List<ContextViewMutationRecord>(candidateMutations.Count);
        foreach (var (idx, mutation) in candidateMutations)
        {
            viewMessages[idx] = viewMessages[idx] with { Content = mutation.ReplacementText };
            mutations.Add(mutation);
        }

        var afterTokens = Math.Max(0, watermark.EstimatedTokens - totalSavedTokens);
        return new ContextCompactionResult(
            TierApplied: 0,
            Mode: "tier0_micro_compact",
            WasCompacted: true,
            WasBlockedByLoopGuard: false,
            WatermarkBefore: watermark,
            AfterEstimatedTokens: afterTokens,
            SavedTokens: totalSavedTokens,
            ViewMessages: viewMessages,
            NewMutations: mutations);
    }

    private ContextCompactionResult ExecuteTier1(
        ContextCompactionRequest request,
        TokenWatermarkEstimate watermark,
        List<ChatCompletionMessage> rawViewCopy)
    {
        var messages = request.Messages;
        var resolvedMeta = ResolveAllMessageMetadata(request);

        // Preserve any leading [Compaction Summary] boundary pair intact.
        var bodyStartIndex = 0;
        if (messages.Count >= 2 &&
            IsRole(messages[0], "user") &&
            ExtractPlainText(messages[0].Content).StartsWith("[Compaction Summary]", StringComparison.Ordinal) &&
            IsRole(messages[1], "assistant"))
        {
            bodyStartIndex = 2;
        }

        var turns = SegmentIntoTurns(messages, bodyStartIndex);
        if (turns.Count <= Tier1PreserveRecentTurns)
        {
            return new ContextCompactionResult(
                TierApplied: null,
                Mode: "none",
                WasCompacted: false,
                WasBlockedByLoopGuard: false,
                WatermarkBefore: watermark,
                AfterEstimatedTokens: watermark.EstimatedTokens,
                SavedTokens: 0,
                ViewMessages: rawViewCopy,
                NewMutations: Array.Empty<ContextViewMutationRecord>(),
                SkipReason: "tier1_not_enough_turns");
        }

        var foldTurnCutoff = turns.Count - Tier1PreserveRecentTurns;
        var viewMessages = new List<ChatCompletionMessage>(messages.Count);
        for (var i = 0; i < bodyStartIndex; i++)
        {
            var m = messages[i];
            viewMessages.Add(IsRole(m, "system") ? ConvertLegacySystemToUser(m) : m);
        }

        var mutations = new List<ContextViewMutationRecord>();
        var totalSavedTokens = 0;

        for (var t = 0; t < turns.Count; t++)
        {
            var (turnStart, turnEnd) = turns[t];
            if (t >= foldTurnCutoff)
            {
                for (var i = turnStart; i <= turnEnd; i++)
                {
                    var m = messages[i];
                    viewMessages.Add(IsRole(m, "system") ? ConvertLegacySystemToUser(m) : m);
                }
                continue;
            }

            // Earlier turn: preserve user prompt(s) and final assistant conclusion,
            // folding intermediate tool-call / tool-result chains into a single-line trajectory summary,
            // while NEVER splitting assistant(tool_calls) from its tool responses and NEVER emitting role="system".
            var turnFolded = FoldSingleTurn(
                messages,
                resolvedMeta,
                request.PinnedMessageIds,
                turnStart,
                turnEnd,
                out var foldedTurnMessages,
                out var turnMutations,
                out var turnSavedTokens);

            viewMessages.AddRange(foldedTurnMessages);
            if (turnFolded)
            {
                mutations.AddRange(turnMutations);
                totalSavedTokens += turnSavedTokens;
            }
        }

        if (mutations.Count == 0 || totalSavedTokens <= 0)
        {
            return new ContextCompactionResult(
                TierApplied: null,
                Mode: "none",
                WasCompacted: false,
                WasBlockedByLoopGuard: false,
                WatermarkBefore: watermark,
                AfterEstimatedTokens: watermark.EstimatedTokens,
                SavedTokens: 0,
                ViewMessages: rawViewCopy,
                NewMutations: Array.Empty<ContextViewMutationRecord>(),
                SkipReason: "tier1_nothing_foldable");
        }

        // Enforce structural safety invariants on the returned view.
        EnsureNoSystemMessagesAndPairedTools(viewMessages);

        var afterTokens = Math.Max(0, watermark.EstimatedTokens - totalSavedTokens);
        return new ContextCompactionResult(
            TierApplied: 1,
            Mode: "tier1_history_folding",
            WasCompacted: true,
            WasBlockedByLoopGuard: false,
            WatermarkBefore: watermark,
            AfterEstimatedTokens: afterTokens,
            SavedTokens: totalSavedTokens,
            ViewMessages: viewMessages,
            NewMutations: mutations);
    }

    private async Task<ContextCompactionResult> ExecuteTier2Async(
        ContextCompactionRequest rawRequest,
        ContextCompactionRequest projectedRequest,
        TokenWatermarkEstimate watermark,
        List<ChatCompletionMessage> projectedViewCopy,
        CancellationToken ct)
    {
        if (rawRequest.Tier2CountInCurrentTurn >= MaxTier2PerTurn)
        {
            return new ContextCompactionResult(
                TierApplied: null,
                Mode: "loop_guard_blocked",
                WasCompacted: false,
                WasBlockedByLoopGuard: true,
                WatermarkBefore: watermark,
                AfterEstimatedTokens: watermark.EstimatedTokens,
                SavedTokens: 0,
                ViewMessages: projectedViewCopy,
                NewMutations: Array.Empty<ContextViewMutationRecord>(),
                SkipReason: $"tier2_max_per_turn_reached({rawRequest.Tier2CountInCurrentTurn}>={MaxTier2PerTurn})");
        }

        var resolvedMeta = ResolveAllMessageMetadata(rawRequest);
        var snapshot = BuildPreCompactSnapshot(
            rawRequest.Messages,
            resolvedMeta,
            rawRequest.PreCompactInput,
            rawRequest.PreCompactAnchors);
        var preservedStateJson = SerializeSnapshot(snapshot);

        var summaryInstruction = BuildTier2SummaryInstruction(snapshot);
        var compactionUserMsg = new ChatCompletionMessage("user", summaryInstruction);

        var historyHasCompactionSummary =
            projectedRequest.Messages.Count >= 1 &&
            IsRole(projectedRequest.Messages[0], "user") &&
            ExtractPlainText(projectedRequest.Messages[0].Content).StartsWith("[Compaction Summary]", StringComparison.Ordinal);

        var effectiveExistingAnchor = historyHasCompactionSummary
            ? null
            : projectedRequest.ExistingCompactionAnchor;

        // Reuse exact Zone A + B + C prefix (including any active Tier 0/1 view mutations) so Fork-Cache hits 90% KV cache!
        var assembledForkPrompt = PromptAssembler.Assemble(new PromptAssemblyInput(
            History: projectedRequest.Messages,
            CurrentUserMessage: compactionUserMsg,
            FrozenBaselineText: projectedRequest.FrozenBaselineText,
            CompactionAnchor: effectiveExistingAnchor,
            ContextReminder: null));

        var llmRequest = new CompactionLlmRequest(
            Prompt: assembledForkPrompt,
            FrozenTools: rawRequest.FrozenTools,
            ToolChoice: "none",
            Snapshot: snapshot,
            InstructionText: summaryInstruction,
            TriggerReason: rawRequest.TriggerReason);

        string? llmSummary = null;
        var usedFallback = false;

        if (rawRequest.CompactionLlmCall is not null)
        {
            try
            {
                var llmResult = await rawRequest.CompactionLlmCall(llmRequest, ct).ConfigureAwait(false);
                if (llmResult is { Success: true } && !string.IsNullOrWhiteSpace(llmResult.SummaryMarkdown))
                {
                    llmSummary = llmResult.SummaryMarkdown.Trim();
                }
                else
                {
                    usedFallback = true;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                usedFallback = true;
            }
        }
        else
        {
            usedFallback = true;
        }

        var summaryMarkdown = !usedFallback && llmSummary is not null
            ? llmSummary
            : BuildDeterministicFallbackSummary(rawRequest.Messages, snapshot);

        var mode = usedFallback ? "deterministic_fallback" : "fork_cache_llm";
        var anchor = new CompactionAnchor(
            SummaryMarkdown: summaryMarkdown,
            AssistantAck: "已确认阶段上下文摘要与 PreCompact 硬快照，将继续按当前进度执行。");

        // Build compacted Zone C view: boundary anchor pair + recent tail (up to last complete turn or trailing 1-2 tool pairs without splitting).
        var beforeMessageTokens = EstimateConversationTokens(projectedRequest.Messages);
        var compactedView = BuildTier2CompactedView(
            projectedRequest.Messages,
            anchor,
            watermark.EffectiveBudget,
            beforeMessageTokens);
        EnsureNoSystemMessagesAndPairedTools(compactedView);

        var afterTokens = EstimateConversationTokens(compactedView, BuildCombinedSystemPrefix(rawRequest.FrozenBaselineText));
        var savedTokens = Math.Max(0, watermark.EstimatedTokens - afterTokens);

        return new ContextCompactionResult(
            TierApplied: 2,
            Mode: mode,
            WasCompacted: true,
            WasBlockedByLoopGuard: false,
            WatermarkBefore: watermark,
            AfterEstimatedTokens: afterTokens,
            SavedTokens: savedTokens,
            ViewMessages: compactedView,
            NewMutations: Array.Empty<ContextViewMutationRecord>(),
            Anchor: anchor,
            Snapshot: snapshot,
            PreservedStateJson: preservedStateJson);
    }

    public static PreCompactSnapshot BuildPreCompactSnapshot(
        IReadOnlyList<ChatCompletionMessage> messages,
        IReadOnlyList<ContextMessageMetadata>? resolvedMeta = null,
        PreCompactContextInput? explicitInput = null,
        IReadOnlyList<PreCompactAnchor>? explicitAnchors = null)
    {
        var activePlan = explicitInput?.ActivePlan?.ToList() ?? [];
        var touchedFiles = new List<TouchedFileSnapshot>();
        var touchedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (explicitInput?.TouchedFiles is { Count: > 0 })
        {
            foreach (var tf in explicitInput.TouchedFiles)
            {
                var key = $"{tf.Path}|{tf.Operation}|{tf.SnapshotId}";
                if (touchedKeys.Add(key))
                {
                    touchedFiles.Add(tf);
                }
            }
        }

        var officeArtifacts = new List<OfficeArtifactState>();
        var officeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var explicitOfficePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (explicitInput?.OfficeArtifacts is { Count: > 0 })
        {
            foreach (var oa in explicitInput.OfficeArtifacts)
            {
                var key = $"{oa.FilePath}|{oa.CursorOrPages}|{oa.VersionLineage}";
                if (officeKeys.Add(key))
                {
                    officeArtifacts.Add(oa);
                    explicitOfficePaths.Add(oa.FilePath);
                }
            }
        }

        var revisionLedger = explicitInput?.RevisionLedger?.ToList() ?? [];
        var activeDirRules = explicitInput?.ActiveDirRules?.Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];
        var unresolvedErrors = new List<string>();
        var errorSet = new HashSet<string>(StringComparer.Ordinal);
        if (explicitInput?.UnresolvedErrors is { Count: > 0 })
        {
            foreach (var err in explicitInput.UnresolvedErrors.Where(e => !string.IsNullOrWhiteSpace(e)))
            {
                if (errorSet.Add(err.Trim()))
                {
                    unresolvedErrors.Add(err.Trim());
                }
            }
        }

        // Deterministic code-extraction from conversation history
        var callById = new Dictionary<string, (string ToolName, string Arguments)>(StringComparer.Ordinal);
        for (var i = 0; i < messages.Count; i++)
        {
            var msg = messages[i];
            if (IsRole(msg, "assistant") && msg.ToolCalls is { Count: > 0 })
            {
                foreach (var tc in msg.ToolCalls)
                {
                    if (tc is not null && !string.IsNullOrWhiteSpace(tc.Id))
                    {
                        callById[tc.Id] = (tc.Function?.Name ?? string.Empty, tc.Function?.Arguments ?? string.Empty);
                    }
                }
            }

            if (IsRole(msg, "tool"))
            {
                var text = ExtractPlainText(msg.Content);
                var meta = resolvedMeta is not null && i < resolvedMeta.Count ? resolvedMeta[i] : null;
                var toolName = meta?.ToolName;
                var rawArgs = string.Empty;
                if (!string.IsNullOrWhiteSpace(msg.ToolCallId) && callById.TryGetValue(msg.ToolCallId, out var callInfo))
                {
                    toolName ??= callInfo.ToolName;
                    rawArgs = callInfo.Arguments;
                }

                var extractedPath = meta?.TargetPath ?? TryExtractPathFromArgs(rawArgs);
                var extractedCursor = meta?.PageOrCursor ?? TryExtractCursorFromArgs(rawArgs);

                if (!string.IsNullOrWhiteSpace(toolName) && !string.IsNullOrWhiteSpace(extractedPath))
                {
                    if (toolName is "write_file" or "edit_file" or "multi_edit_file" or "office_write" or "office_update_excel" or "office_update_docx" or "office_update_pptx")
                    {
                        var snapshotId = TryExtractSnapshotId(text);
                        var key = $"{extractedPath}|{toolName}|{snapshotId}";
                        if (touchedKeys.Add(key))
                        {
                            touchedFiles.Add(new TouchedFileSnapshot(extractedPath, toolName, snapshotId));
                        }
                    }

                    if (toolName.StartsWith("office_", StringComparison.OrdinalIgnoreCase) &&
                        !explicitOfficePaths.Contains(extractedPath) &&
                        !officeArtifacts.Any(o => string.Equals(o.FilePath, extractedPath, StringComparison.OrdinalIgnoreCase) &&
                                                  string.Equals(o.CursorOrPages, extractedCursor, StringComparison.OrdinalIgnoreCase)))
                    {
                        var kind = Path.GetExtension(extractedPath).TrimStart('.').ToLowerInvariant();
                        if (string.IsNullOrEmpty(kind)) kind = "office";
                        var key = $"{extractedPath}|{extractedCursor}|";
                        if (officeKeys.Add(key))
                        {
                            officeArtifacts.Add(new OfficeArtifactState(extractedPath, kind, extractedCursor));
                        }
                    }
                }

                var hasExplicitUnresolvedError = meta is { IsError: true, IsErrorResolved: false };
                var hasTextErrorMarker = (meta is null || (!meta.IsError && !meta.IsErrorResolved)) &&
                                         (text.Contains("[TOOL_ERROR]", StringComparison.OrdinalIgnoreCase) ||
                                          text.Contains("\"errorCode\"", StringComparison.OrdinalIgnoreCase));
                if ((hasExplicitUnresolvedError || hasTextErrorMarker) &&
                    !string.IsNullOrWhiteSpace(text))
                {
                    var line = TruncateSingleLine(text, 220);
                    if (errorSet.Add(line))
                    {
                        unresolvedErrors.Add(line);
                    }
                }
            }
        }

        var mergedAnchors = new List<PreCompactAnchor>();
        var anchorKeys = new HashSet<string>(StringComparer.Ordinal);
        void AddAnchors(IReadOnlyList<PreCompactAnchor>? source)
        {
            if (source is null || source.Count == 0)
            {
                return;
            }

            foreach (var a in source)
            {
                if (a is null || string.IsNullOrWhiteSpace(a.Content))
                {
                    continue;
                }

                var key = $"{a.Key}\0{a.Title}\0{a.Content}";
                if (anchorKeys.Add(key))
                {
                    mergedAnchors.Add(a);
                }
            }
        }

        AddAnchors(explicitInput?.PreCompactAnchors);
        AddAnchors(explicitAnchors);

        return new PreCompactSnapshot(
            activePlan,
            touchedFiles,
            officeArtifacts,
            revisionLedger,
            activeDirRules,
            unresolvedErrors,
            DateTimeOffset.UtcNow,
            mergedAnchors.Count > 0 ? mergedAnchors : null);
    }

    public static string BuildTier2SummaryInstruction(PreCompactSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var sb = new StringBuilder();
        sb.AppendLine("[COMPACTION_REQUEST]");
        sb.AppendLine("请立即对以上对话历史执行结构化上下文压缩（严禁调用任何工具）。你必须严格输出以下 10 个分段（缺一不可，保留全部精确数字、文件名、游标、修订台账与不可丢弃原文锚点）：");
        sb.AppendLine("1. 目标交付物 (Deliverable Goal)");
        sb.AppendLine("2. 全部用户红线与修订台账 (All User Redlines & Revision Ledger)");
        sb.AppendLine("3. 精确数据/金额/日期口径 (Exact Figures, Amounts, Dates & Definitions)");
        sb.AppendLine("4. 文件与阅读游标 (Files & Reading Cursors)");
        sb.AppendLine("5. 已完成修改与排除项 (Completed Edits & Exclusions)");
        sb.AppendLine("6. 报错与解法 (Errors & Fixes)");
        sb.AppendLine("7. 未完成审校待办 (Pending Review Items)");
        sb.AppendLine("8. 当前步骤 (Current Step)");
        sb.AppendLine("9. 精确下一步 (Exact Next Step)");
        sb.AppendLine("10. 不可丢弃原文锚点 (Non-Discardable Verbatim Anchors)");
        sb.AppendLine();
        sb.AppendLine("[PreCompact Deterministic Snapshot]");
        sb.AppendLine(SerializeSnapshot(snapshot));
        return sb.ToString().TrimEnd();
    }

    public static string SerializeSnapshot(PreCompactSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var canonical = CanonicalJsonSerializer.CanonicalizeToElement(snapshot);
        return JsonSerializer.Serialize(canonical, SnapshotJsonOptions);
    }

    public static string BuildDeterministicFallbackSummary(
        IReadOnlyList<ChatCompletionMessage> messages,
        PreCompactSnapshot snapshot)
    {
        var userPrompts = new List<string>();
        foreach (var msg in messages)
        {
            if (IsRole(msg, "user"))
            {
                var txt = ExtractPlainText(msg.Content).Trim();
                if (!string.IsNullOrEmpty(txt) && !txt.StartsWith("[Compaction Summary]", StringComparison.Ordinal))
                {
                    userPrompts.Add(TruncateSingleLine(txt, 240));
                }
            }
        }

        var bodyStartIndex = messages.Count >= 2 &&
                             IsRole(messages[0], "user") &&
                             ExtractPlainText(messages[0].Content).StartsWith("[Compaction Summary]", StringComparison.Ordinal)
            ? 2
            : 0;
        var turns = SegmentIntoTurns(messages, bodyStartIndex);
        var recentTurnsStart = turns.Count > Tier1PreserveRecentTurns
            ? turns[turns.Count - Tier1PreserveRecentTurns].Start
            : bodyStartIndex;

        var sb = new StringBuilder();
        sb.AppendLine("## 1. 目标交付物 (Deliverable Goal)");
        sb.AppendLine(userPrompts.Count > 0 ? $"- 初始需求: {userPrompts[0]}" : "- (无历史用户目标)");
        if (userPrompts.Count > 1)
        {
            sb.AppendLine($"- 最新需求: {userPrompts[^1]}");
        }
        sb.AppendLine();

        sb.AppendLine("## 2. 全部用户红线与修订台账 (All User Redlines & Revision Ledger)");
        if (snapshot.RevisionLedger.Count > 0)
        {
            foreach (var rev in snapshot.RevisionLedger)
            {
                var status = rev.Fulfilled ? "已履行" : "待履行";
                var ev = string.IsNullOrWhiteSpace(rev.Evidence) ? string.Empty : $" | 证据: {rev.Evidence}";
                sb.AppendLine($"- [Round {rev.Round}][{rev.Author}][{status}] {rev.Instruction}{ev}");
            }
        }
        else if (userPrompts.Count > 0)
        {
            foreach (var p in userPrompts)
            {
                sb.AppendLine($"- 用户原话: {p}");
            }
        }
        else
        {
            sb.AppendLine("- (暂无修订台账)");
        }
        sb.AppendLine();

        sb.AppendLine("## 3. 精确数据/金额/日期口径 (Exact Figures, Amounts, Dates & Definitions)");
        var dataAnchors = ExtractNumericOrDateAnchors(messages);
        if (dataAnchors.Count > 0)
        {
            foreach (var a in dataAnchors)
            {
                sb.AppendLine($"- {a}");
            }
        }
        else
        {
            sb.AppendLine("- (以 PreCompact 快照及原文件为准)");
        }
        sb.AppendLine();

        sb.AppendLine("## 4. 文件与阅读游标 (Files & Reading Cursors)");
        if (snapshot.OfficeArtifacts.Count > 0)
        {
            foreach (var oa in snapshot.OfficeArtifacts)
            {
                var cursor = string.IsNullOrWhiteSpace(oa.CursorOrPages) ? "full" : oa.CursorOrPages;
                var lineage = string.IsNullOrWhiteSpace(oa.VersionLineage) ? string.Empty : $" | 版本谱系: {oa.VersionLineage}";
                var notes = string.IsNullOrWhiteSpace(oa.Notes) ? string.Empty : $" | 备注: {oa.Notes}";
                sb.AppendLine($"- [{oa.ArtifactKind}] `{oa.FilePath}` | 游标: {cursor}{lineage}{notes}");
            }
        }
        else
        {
            sb.AppendLine("- (暂无文档游标记录)");
        }
        sb.AppendLine();

        sb.AppendLine("## 5. 已完成修改与排除项 (Completed Edits & Exclusions)");
        if (snapshot.TouchedFiles.Count > 0)
        {
            foreach (var tf in snapshot.TouchedFiles)
            {
                var snap = string.IsNullOrWhiteSpace(tf.SnapshotId) ? string.Empty : $" [SnapshotId={tf.SnapshotId}]";
                sb.AppendLine($"- `{tf.Path}` ({tf.Operation}){snap}");
            }
        }
        else
        {
            sb.AppendLine("- (暂无已写入文件修改)");
        }
        sb.AppendLine();

        sb.AppendLine("## 6. 报错与解法 (Errors & Fixes)");
        if (snapshot.UnresolvedErrors.Count > 0)
        {
            foreach (var err in snapshot.UnresolvedErrors)
            {
                sb.AppendLine($"- 未解决错误: {err}");
            }
        }
        else
        {
            sb.AppendLine("- (当前无未解决错误)");
        }
        sb.AppendLine();

        sb.AppendLine("## 7. 未完成审校待办 (Pending Review Items)");
        var pendingRevisions = snapshot.RevisionLedger.Where(r => !r.Fulfilled).ToList();
        var pendingPlan = snapshot.ActivePlan.Where(p => !string.Equals(p.Status, "done", StringComparison.OrdinalIgnoreCase)).ToList();
        if (pendingRevisions.Count > 0 || pendingPlan.Count > 0)
        {
            foreach (var rev in pendingRevisions)
            {
                sb.AppendLine($"- 待履行修订 Round {rev.Round}: {rev.Instruction}");
            }
            foreach (var step in pendingPlan)
            {
                sb.AppendLine($"- 待完成计划 [{step.Status}] {step.Id}: {step.Title}");
            }
        }
        else
        {
            sb.AppendLine("- (暂无未完成审校待办)");
        }
        sb.AppendLine();

        sb.AppendLine("## 8. 当前步骤 (Current Step)");
        var inProgress = snapshot.ActivePlan.FirstOrDefault(p => string.Equals(p.Status, "in_progress", StringComparison.OrdinalIgnoreCase));
        sb.AppendLine(inProgress is not null
            ? $"- 进行中: {inProgress.Id} — {inProgress.Title}"
            : "- 处于上下文压缩恢复点（Deterministic Fallback Checkpoint）");
        sb.AppendLine();

        sb.AppendLine("## 9. 精确下一步 (Exact Next Step)");
        if (pendingRevisions.Count > 0)
        {
            sb.AppendLine($"- 优先处理未履行修订 Round {pendingRevisions[0].Round}: {pendingRevisions[0].Instruction}");
        }
        else if (pendingPlan.Count > 0)
        {
            sb.AppendLine($"- 继续推进计划节点 {pendingPlan[0].Id}: {pendingPlan[0].Title}");
        }
        else
        {
            sb.AppendLine("- 基于最近两轮上下文继续完成用户最终交付物。");
        }
        sb.AppendLine();

        sb.AppendLine("## 10. 不可丢弃原文锚点 (Non-Discardable Verbatim Anchors)");
        if (snapshot.ActiveDirRules.Count > 0)
        {
            sb.AppendLine($"- 已激活目录规则: {string.Join(", ", snapshot.ActiveDirRules)}");
        }
        if (snapshot.PreCompactAnchors is { Count: > 0 })
        {
            foreach (var hookAnchor in snapshot.PreCompactAnchors)
            {
                sb.AppendLine($"- [{hookAnchor.Title}] {TruncateSingleLine(hookAnchor.Content, 300)}");
            }
        }
        sb.AppendLine("- 最近两轮关键原文:");
        for (var i = recentTurnsStart; i < messages.Count; i++)
        {
            var m = messages[i];
            if (IsRole(m, "user") || IsRole(m, "assistant"))
            {
                var txt = ExtractPlainText(m.Content).Trim();
                if (!string.IsNullOrEmpty(txt))
                {
                    sb.AppendLine($"  - [{m.Role}] {TruncateSingleLine(txt, 220)}");
                }
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static List<ChatCompletionMessage> BuildTier2CompactedView(
        IReadOnlyList<ChatCompletionMessage> originalMessages,
        CompactionAnchor anchor,
        int effectiveBudget,
        int beforeMessageTokens)
    {
        var result = new List<ChatCompletionMessage>
        {
            new("user", $"[Compaction Summary]\n{anchor.SummaryMarkdown.Trim()}"),
            new("assistant", string.IsNullOrWhiteSpace(anchor.AssistantAck)
                ? "已确认阶段上下文摘要，将继续按当前进度执行。"
                : anchor.AssistantAck.Trim())
        };

        var anchorTokens = EstimateConversationTokens(result);
        var bodyStartIndex = originalMessages.Count >= 2 &&
                             IsRole(originalMessages[0], "user") &&
                             ExtractPlainText(originalMessages[0].Content).StartsWith("[Compaction Summary]", StringComparison.Ordinal)
            ? 2
            : 0;

        var turns = SegmentIntoTurns(originalMessages, bodyStartIndex);
        if (turns.Count == 0)
        {
            return result;
        }

        var lastTurn = turns[^1];
        var lastTurnNormalized = new List<ChatCompletionMessage>(lastTurn.End - lastTurn.Start + 1);
        var lastTurnTokens = 0;
        for (var i = lastTurn.Start; i <= lastTurn.End; i++)
        {
            var msg = originalMessages[i];
            if (IsRole(msg, "system"))
            {
                msg = ConvertLegacySystemToUser(msg);
            }
            lastTurnNormalized.Add(msg);
            lastTurnTokens += EstimateTokensForMessage(msg);
        }

        var strictTailCap = beforeMessageTokens > anchorTokens
            ? beforeMessageTokens - anchorTokens - 1
            : 0;
        var budgetTailCap = Math.Max(512, effectiveBudget / 3);
        var maxTailTokens = Math.Min(strictTailCap, budgetTailCap);

        // Multi-turn conversation with a compact final turn: preserve the entire final turn intact.
        // If the original multi-turn chat is shorter than the anchor overhead (e.g. forceCompact on 402 recovery),
        // avoid dropping the active user turn and ending the message list on an assistant ack.
        var multiTurnTailCap = beforeMessageTokens <= anchorTokens ? budgetTailCap : maxTailTokens;
        if (turns.Count > 1 && lastTurnTokens <= multiTurnTailCap)
        {
            result.AddRange(lastTurnNormalized);
            return result;
        }

        // Single-turn long loop (turns.Count == 1) or oversized final turn:
        // NEVER copy the entire turn; keep only the trailing 1~2 complete atomic units (assistant(tool_calls)+tool) within budget.
        var units = SegmentTurnIntoAtomicUnits(lastTurnNormalized);
        if (units.Count == 0 || maxTailTokens <= 0)
        {
            return result;
        }

        var selectedUnits = new List<List<ChatCompletionMessage>>();
        var keptTokens = 0;
        var keptToolGroups = 0;
        const int maxTrailingToolGroups = 2;

        for (var u = units.Count - 1; u >= 0; u--)
        {
            var unit = units[u];
            if (unit.IsToolGroup)
            {
                if (keptToolGroups >= maxTrailingToolGroups)
                {
                    break;
                }
            }
            else if (selectedUnits.Count > 0 && keptToolGroups > 0)
            {
                // Stop once we have captured the trailing tool-call pair(s) and reached earlier plain user/assistant messages.
                break;
            }
            else if (selectedUnits.Count >= 2)
            {
                break;
            }

            if (keptTokens + unit.Tokens > maxTailTokens)
            {
                // If even the very last unit exceeds budget, stop without exceeding beforeMessageTokens.
                break;
            }

            selectedUnits.Add(unit.Messages);
            keptTokens += unit.Tokens;
            if (unit.IsToolGroup)
            {
                keptToolGroups++;
            }
        }

        for (var i = selectedUnits.Count - 1; i >= 0; i--)
        {
            result.AddRange(selectedUnits[i]);
        }

        return result;
    }

    private static List<(List<ChatCompletionMessage> Messages, int Tokens, bool IsToolGroup)> SegmentTurnIntoAtomicUnits(
        List<ChatCompletionMessage> turnMessages)
    {
        var units = new List<(List<ChatCompletionMessage> Messages, int Tokens, bool IsToolGroup)>();
        var idx = 0;
        while (idx < turnMessages.Count)
        {
            var msg = turnMessages[idx];
            if (IsRole(msg, "assistant") && msg.ToolCalls is { Count: > 0 })
            {
                var group = new List<ChatCompletionMessage> { msg };
                var tokens = EstimateTokensForMessage(msg);
                var end = idx;
                while (end + 1 < turnMessages.Count && IsRole(turnMessages[end + 1], "tool"))
                {
                    end++;
                    group.Add(turnMessages[end]);
                    tokens += EstimateTokensForMessage(turnMessages[end]);
                }

                units.Add((group, tokens, true));
                idx = end + 1;
                continue;
            }

            units.Add(([msg], EstimateTokensForMessage(msg), false));
            idx++;
        }

        return units;
    }

    private static bool FoldSingleTurn(
        IReadOnlyList<ChatCompletionMessage> messages,
        IReadOnlyList<ContextMessageMetadata> resolvedMeta,
        IReadOnlySet<string>? pinnedIds,
        int turnStart,
        int turnEnd,
        out List<ChatCompletionMessage> outputMessages,
        out List<ContextViewMutationRecord> mutations,
        out int savedTokens)
    {
        outputMessages = [];
        mutations = [];
        savedTokens = 0;

        // Identify trailing pure-text assistant conclusion (no tool calls)
        var finalAssistantIdx = -1;
        if (IsRole(messages[turnEnd], "assistant") &&
            (messages[turnEnd].ToolCalls is null || messages[turnEnd].ToolCalls!.Count == 0))
        {
            finalAssistantIdx = turnEnd;
        }

        var intermediateEnd = finalAssistantIdx >= 0 ? finalAssistantIdx - 1 : turnEnd;

        // Collect tool groups (assistant(tool_calls) + matching tool messages) and any plain messages in [turnStart..intermediateEnd].
        var trajectoryParts = new List<string>();
        var keptMessages = new List<ChatCompletionMessage>();
        var foldedSourceIds = new List<string>();
        var beforeFoldTokens = 0;

        var idx = turnStart;
        while (idx <= intermediateEnd)
        {
            var msg = messages[idx];
            if (IsRole(msg, "user"))
            {
                keptMessages.Add(msg);
                idx++;
                continue;
            }

            if (IsRole(msg, "system"))
            {
                keptMessages.Add(ConvertLegacySystemToUser(msg));
                idx++;
                continue;
            }

            if (IsRole(msg, "assistant") && msg.ToolCalls is { Count: > 0 })
            {
                // Find contiguous matching tool responses immediately following this assistant(tool_calls)
                var groupEnd = idx;
                while (groupEnd + 1 <= intermediateEnd && IsRole(messages[groupEnd + 1], "tool"))
                {
                    groupEnd++;
                }

                // Check if any message in this atomic group is pinned
                var groupHasPinned = false;
                for (var g = idx; g <= groupEnd; g++)
                {
                    if (IsPinned(resolvedMeta[g], pinnedIds))
                    {
                        groupHasPinned = true;
                        break;
                    }
                }

                if (groupHasPinned)
                {
                    // Never split assistant(tool_calls) from its tool responses: keep entire atomic group!
                    for (var g = idx; g <= groupEnd; g++)
                    {
                        keptMessages.Add(messages[g]);
                    }
                }
                else
                {
                    foreach (var tc in msg.ToolCalls)
                    {
                        var toolName = tc.Function?.Name ?? "tool";
                        var target = TryExtractPathFromArgs(tc.Function?.Arguments ?? string.Empty);
                        trajectoryParts.Add(string.IsNullOrWhiteSpace(target) ? toolName : $"{toolName}({target})");
                    }

                    for (var g = idx; g <= groupEnd; g++)
                    {
                        beforeFoldTokens += EstimateTokensForMessage(messages[g]);
                        foldedSourceIds.Add(resolvedMeta[g].MessageId);
                    }
                }

                idx = groupEnd + 1;
                continue;
            }

            // Intermediate assistant text without tool calls or orphan tool message
            if (IsPinned(resolvedMeta[idx], pinnedIds))
            {
                keptMessages.Add(msg);
            }
            else if (IsRole(msg, "assistant"))
            {
                var snippet = TruncateSingleLine(ExtractPlainText(msg.Content), 80);
                if (!string.IsNullOrWhiteSpace(snippet))
                {
                    trajectoryParts.Add($"thought(\"{snippet}\")");
                }
                beforeFoldTokens += EstimateTokensForMessage(msg);
                foldedSourceIds.Add(resolvedMeta[idx].MessageId);
            }
            else
            {
                // Orphan tool message: fold safely
                beforeFoldTokens += EstimateTokensForMessage(msg);
                foldedSourceIds.Add(resolvedMeta[idx].MessageId);
            }

            idx++;
        }

        if (foldedSourceIds.Count == 0)
        {
            for (var i = turnStart; i <= turnEnd; i++)
            {
                var m = messages[i];
                outputMessages.Add(IsRole(m, "system") ? ConvertLegacySystemToUser(m) : m);
            }
            return false;
        }

        var trajectoryLine = trajectoryParts.Count > 0
            ? $"[Tier 1 folded trajectory ({trajectoryParts.Count} steps): {string.Join(" -> ", trajectoryParts)}]"
            : $"[Tier 1 folded {foldedSourceIds.Count} intermediate messages]";

        outputMessages.AddRange(keptMessages);

        ChatCompletionMessage finalAssistantMsg;
        if (finalAssistantIdx >= 0)
        {
            var origFinal = messages[finalAssistantIdx];
            var origText = ExtractPlainText(origFinal.Content).Trim();
            var mergedContent = string.IsNullOrEmpty(origText)
                ? trajectoryLine
                : $"{trajectoryLine}\n{origText}";
            finalAssistantMsg = origFinal with { Content = mergedContent, ToolCalls = null };
            outputMessages.Add(finalAssistantMsg);
        }
        else
        {
            finalAssistantMsg = new ChatCompletionMessage("assistant", trajectoryLine);
            outputMessages.Add(finalAssistantMsg);
        }

        var trajectoryTokens = EstimateTokensForText(trajectoryLine);
        savedTokens = Math.Max(0, beforeFoldTokens - trajectoryTokens);

        var perItemSaved = foldedSourceIds.Count > 0 ? savedTokens / foldedSourceIds.Count : 0;
        foreach (var id in foldedSourceIds)
        {
            mutations.Add(new ContextViewMutationRecord(
                TargetMessageId: id,
                Tier: 1,
                ReplacementText: trajectoryLine,
                SavedTokens: perItemSaved));
        }

        return true;
    }

    private static List<(int Start, int End)> SegmentIntoTurns(
        IReadOnlyList<ChatCompletionMessage> messages,
        int startIndex)
    {
        var turns = new List<(int Start, int End)>();
        if (startIndex >= messages.Count)
        {
            return turns;
        }

        var currentStart = startIndex;
        for (var i = startIndex + 1; i < messages.Count; i++)
        {
            if (IsRole(messages[i], "user"))
            {
                turns.Add((currentStart, i - 1));
                currentStart = i;
            }
        }

        turns.Add((currentStart, messages.Count - 1));
        return turns;
    }

    private static void EnsureNoSystemMessagesAndPairedTools(List<ChatCompletionMessage> messages)
    {
        for (var i = 0; i < messages.Count; i++)
        {
            if (IsRole(messages[i], "system"))
            {
                messages[i] = ConvertLegacySystemToUser(messages[i]);
            }
        }

        // Unconditionally apply repaired output because equal-length fixes (e.g. drop orphan + insert missing tool response, or reorder) keep Count identical.
        var repaired = PromptAssembler.RepairDanglingHistory(messages);
        messages.Clear();
        messages.AddRange(repaired);
    }

    private static IReadOnlyList<ContextMessageMetadata> ResolveAllMessageMetadata(ContextCompactionRequest request)
    {
        var messages = request.Messages;
        var result = new ContextMessageMetadata[messages.Count];
        var toolCallLookup = new Dictionary<string, (string ToolName, string Arguments)>(StringComparer.Ordinal);

        for (var i = 0; i < messages.Count; i++)
        {
            var msg = messages[i];
            if (IsRole(msg, "assistant") && msg.ToolCalls is { Count: > 0 })
            {
                foreach (var tc in msg.ToolCalls)
                {
                    if (tc is not null && !string.IsNullOrWhiteSpace(tc.Id))
                    {
                        toolCallLookup[tc.Id] = (tc.Function?.Name ?? "tool", tc.Function?.Arguments ?? string.Empty);
                    }
                }
            }

            var msgId = request.MessageIds is not null && i < request.MessageIds.Count && !string.IsNullOrWhiteSpace(request.MessageIds[i])
                ? request.MessageIds[i]
                : $"msg_{i}";

            ContextMessageMetadata? meta = null;
            if (request.MetadataByIndex is not null && request.MetadataByIndex.TryGetValue(i, out var byIdx))
            {
                meta = byIdx;
                if (!string.IsNullOrWhiteSpace(meta.MessageId))
                {
                    msgId = meta.MessageId;
                }
            }
            else if (request.MetadataById is not null && request.MetadataById.TryGetValue(msgId, out var byId))
            {
                meta = byId;
            }

            string? toolName = meta?.ToolName;
            string? targetPath = meta?.TargetPath;
            string? pageOrCursor = meta?.PageOrCursor;
            string? spillPath = meta?.SpillFilePath;

            if (IsRole(msg, "tool") && !string.IsNullOrWhiteSpace(msg.ToolCallId) &&
                toolCallLookup.TryGetValue(msg.ToolCallId, out var callInfo))
            {
                toolName ??= callInfo.ToolName;
                targetPath ??= TryExtractPathFromArgs(callInfo.Arguments);
                pageOrCursor ??= TryExtractCursorFromArgs(callInfo.Arguments);
            }

            if (IsRole(msg, "tool") && string.IsNullOrWhiteSpace(spillPath))
            {
                var contentText = ExtractPlainText(msg.Content);
                try
                {
                    var spillMatch = SpillPathRegex().Match(contentText);
                    if (spillMatch.Success)
                    {
                        spillPath = spillMatch.Groups["path"].Value.Trim();
                    }
                }
                catch (RegexMatchTimeoutException)
                {
                    // Ignore timeout on adversarial spill text
                }
            }

            result[i] = new ContextMessageMetadata(
                MessageId: msgId,
                ToolName: toolName,
                TargetPath: targetPath,
                SpillFilePath: spillPath,
                PageOrCursor: pageOrCursor,
                Pinned: meta?.Pinned ?? false,
                IsError: meta?.IsError ?? false,
                IsErrorResolved: meta?.IsErrorResolved ?? false);
        }

        return result;
    }

    private static string BuildTier0DenseHandle(
        ChatCompletionMessage msg,
        ContextMessageMetadata meta,
        int originalChars)
    {
        var parts = new List<string> { "tier=0" };
        var toolName = string.IsNullOrWhiteSpace(meta.ToolName) ? "tool" : SanitizeSingleLineToken(meta.ToolName);
        parts.Add($"tool={toolName}");

        if (!string.IsNullOrWhiteSpace(meta.TargetPath))
        {
            parts.Add($"path=\"{SanitizeSingleLineToken(meta.TargetPath)}\"");
        }

        if (!string.IsNullOrWhiteSpace(meta.PageOrCursor))
        {
            parts.Add($"page=\"{SanitizeSingleLineToken(meta.PageOrCursor)}\"");
        }

        if (!string.IsNullOrWhiteSpace(meta.SpillFilePath))
        {
            parts.Add($"spill=\"{SanitizeSingleLineToken(meta.SpillFilePath)}\"");
        }

        if (!string.IsNullOrWhiteSpace(msg.ToolCallId))
        {
            parts.Add($"call_id={SanitizeSingleLineToken(msg.ToolCallId)}");
        }

        parts.Add($"orig_chars={originalChars}");
        return $"[compacted {string.Join(" ", parts)}]";
    }

    private static bool IsPinned(ContextMessageMetadata meta, IReadOnlySet<string>? pinnedIds)
        => meta.Pinned || (pinnedIds is not null && pinnedIds.Contains(meta.MessageId));

    private static bool IsUnresolvedErrorMessage(
        ChatCompletionMessage msg,
        ContextMessageMetadata meta,
        IReadOnlySet<string>? unresolvedIds)
    {
        if (meta.IsError)
        {
            return !meta.IsErrorResolved;
        }

        if (unresolvedIds is not null && unresolvedIds.Contains(meta.MessageId))
        {
            return true;
        }

        if (IsRole(msg, "tool"))
        {
            var text = ExtractPlainText(msg.Content);
            if (text.Contains("[TOOL_ERROR]", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("\"errorCode\"", StringComparison.OrdinalIgnoreCase))
            {
                return !meta.IsErrorResolved;
            }
        }

        return false;
    }

    private static ChatCompletionMessage ConvertLegacySystemToUser(ChatCompletionMessage msg)
    {
        var text = ExtractPlainText(msg.Content).Trim();
        return new ChatCompletionMessage("user", string.IsNullOrEmpty(text) ? "[Context Note]" : $"[Context Note]\n{text}");
    }

    private static string? BuildCombinedSystemPrefix(string? frozenBaselineText)
        => string.IsNullOrWhiteSpace(frozenBaselineText)
            ? PromptAssembler.StaticSystemBlock0
            : $"{PromptAssembler.StaticSystemBlock0}\n\n{frozenBaselineText.Trim()}";

    private static bool IsRole(ChatCompletionMessage msg, string expectedRole)
        => string.Equals(msg.Role, expectedRole, StringComparison.OrdinalIgnoreCase);

    private static int EstimateTokensForContent(object? content)
    {
        if (content is null)
        {
            return 0;
        }

        if (content is string s)
        {
            return EstimateTokensForText(s);
        }

        if (content is JsonElement je)
        {
            return EstimateTokensFromJsonElement(je);
        }

        if (content is JsonNode jn)
        {
            using var doc = JsonDocument.Parse(jn.ToJsonString());
            return EstimateTokensFromJsonElement(doc.RootElement);
        }

        if (content is IEnumerable<object> parts)
        {
            var total = 0;
            foreach (var part in parts)
            {
                if (part is null) continue;
                try
                {
                    var el = JsonSerializer.SerializeToElement(part);
                    total += EstimateTokensFromJsonElement(el);
                }
                catch
                {
                    total += EstimateTokensForText(part.ToString());
                }
            }
            return total;
        }

        return EstimateTokensForText(content.ToString());
    }

    private static int EstimateTokensFromJsonElement(JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.String:
                return EstimateTokensForText(el.GetString());

            case JsonValueKind.Array:
            {
                var sum = 0;
                foreach (var item in el.EnumerateArray())
                {
                    sum += EstimateTokensFromJsonElement(item);
                }
                return sum;
            }

            case JsonValueKind.Object:
            {
                if (el.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String)
                {
                    var typeVal = typeProp.GetString();
                    if (string.Equals(typeVal, "image_url", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(typeVal, "image", StringComparison.OrdinalIgnoreCase))
                    {
                        return TokensPerImage;
                    }

                    if (string.Equals(typeVal, "text", StringComparison.OrdinalIgnoreCase) &&
                        el.TryGetProperty("text", out var textProp) &&
                        textProp.ValueKind == JsonValueKind.String)
                    {
                        return EstimateTokensForText(textProp.GetString());
                    }
                }

                return EstimateTokensForText(el.GetRawText());
            }

            default:
                return EstimateTokensForText(el.GetRawText());
        }
    }

    private static string ExtractPlainText(object? content)
    {
        if (content is null)
        {
            return string.Empty;
        }

        if (content is string s)
        {
            return s;
        }

        if (content is IEnumerable<object> parts)
        {
            var sb = new StringBuilder();
            foreach (var p in parts)
            {
                if (p is null) continue;
                try
                {
                    var el = JsonSerializer.SerializeToElement(p);
                    if (el.ValueKind == JsonValueKind.Object &&
                        el.TryGetProperty("text", out var textProp) &&
                        textProp.ValueKind == JsonValueKind.String)
                    {
                        if (sb.Length > 0) sb.Append('\n');
                        sb.Append(textProp.GetString());
                    }
                    else if (el.ValueKind == JsonValueKind.Object &&
                             el.TryGetProperty("type", out var typeProp) &&
                             (string.Equals(typeProp.GetString(), "image_url", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(typeProp.GetString(), "image", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (sb.Length > 0) sb.Append('\n');
                        sb.Append("[image]");
                    }
                }
                catch
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(p.ToString());
                }
            }
            return sb.ToString();
        }

        return content.ToString() ?? string.Empty;
    }

    private static string? TryExtractPathFromArgs(string argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var key in new[] { "path", "filePath", "outputPath", "target", "command", "query", "url" })
            {
                if (doc.RootElement.TryGetProperty(key, out var val) &&
                    val.ValueKind == JsonValueKind.String)
                {
                    var str = val.GetString();
                    if (!string.IsNullOrWhiteSpace(str))
                    {
                        return TruncateSingleLine(str, 80);
                    }
                }
            }
        }
        catch
        {
            // Ignore malformed JSON arguments
        }

        return null;
    }

    private static string? TryExtractCursorFromArgs(string argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var root = doc.RootElement;
            var segs = new List<string>();
            if (root.TryGetProperty("sheetName", out var sheet) && sheet.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(sheet.GetString()))
            {
                segs.Add($"sheet={sheet.GetString()}");
            }
            if (root.TryGetProperty("range", out var range) && range.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(range.GetString()))
            {
                segs.Add($"range={range.GetString()}");
            }
            if (root.TryGetProperty("pageStart", out var pStart) && pStart.TryGetInt32(out var ps))
            {
                var pl = root.TryGetProperty("pageLimit", out var pLim) && pLim.TryGetInt32(out var l) ? l : 1;
                segs.Add($"pages={ps}-{ps + Math.Max(1, pl) - 1}");
            }
            if (root.TryGetProperty("startLine", out var sLine) && sLine.TryGetInt32(out var sl))
            {
                var lc = root.TryGetProperty("lineCount", out var lCnt) && lCnt.TryGetInt32(out var c) ? c : 0;
                segs.Add(lc > 0 ? $"lines={sl}-{sl + lc - 1}" : $"line={sl}");
            }
            if (root.TryGetProperty("rowOffset", out var rOff) && rOff.TryGetInt32(out var ro))
            {
                var rl = root.TryGetProperty("rowLimit", out var rLim) && rLim.TryGetInt32(out var c) ? c : 0;
                segs.Add(rl > 0 ? $"rows={ro}-{ro + rl - 1}" : $"row={ro}");
            }

            return segs.Count > 0 ? string.Join(",", segs) : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryExtractSnapshotId(string toolResultText)
    {
        if (string.IsNullOrWhiteSpace(toolResultText))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(toolResultText);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("snapshotId", out var snap) &&
                snap.ValueKind == JsonValueKind.String)
            {
                return snap.GetString();
            }
        }
        catch
        {
            // Not JSON
        }

        return null;
    }

    [GeneratedRegex(@"(?:\d{4}[-/年]\d{1,2}(?:[-/月]\d{1,2}日?)?|[¥$￥]\s?\d[\d,]*(?:\.\d+)?|\d[\d,]*(?:\.\d+)?\s*(?:万元|元|%|万))", RegexOptions.Compiled, matchTimeoutMilliseconds: 200)]
    private static partial Regex NumericOrDateAnchorRegex();

    private static List<string> ExtractNumericOrDateAnchors(IReadOnlyList<ChatCompletionMessage> messages)
    {
        var anchors = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var msg in messages)
        {
            if (!IsRole(msg, "user") && !IsRole(msg, "assistant"))
            {
                continue;
            }

            var txt = ExtractPlainText(msg.Content);
            try
            {
                foreach (Match m in NumericOrDateAnchorRegex().Matches(txt))
                {
                    var val = m.Value.Trim();
                    if (seen.Add(val))
                    {
                        anchors.Add(val);
                        if (anchors.Count >= 12)
                        {
                            return anchors;
                        }
                    }
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Skip remaining matches on timeout
            }
        }

        return anchors;
    }

    private static bool IsCjkChar(char ch)
        => (ch >= '\u4E00' && ch <= '\u9FFF') ||
           (ch >= '\u3400' && ch <= '\u4DBF') ||
           (ch >= '\u3000' && ch <= '\u303F') ||
           (ch >= '\u3040' && ch <= '\u30FF') ||
           (ch >= '\uAC00' && ch <= '\uD7AF') ||
           (ch >= '\uFF00' && ch <= '\uFFEF');

    private static string TruncateSingleLine(string text, int maxChars)
    {
        var single = text.ReplaceLineEndings(" ").Trim();
        return single.Length <= maxChars ? single : $"{single[..maxChars]}...";
    }

    private static string SanitizeSingleLineToken(string value)
        => value.ReplaceLineEndings(" ").Replace("\"", "'").Trim();
}
