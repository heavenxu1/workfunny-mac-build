using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Cloud;

namespace WorkFunny.Engine.Context;

public enum CacheProviderKind
{
    Generic = 0,
    DeepSeek = 1,
    Anthropic = 2,
    OpenAI = 3
}

public sealed record FrozenBaselineInput(
    string? BasePrompt = null,
    string? ExpertSystemPrompt = null,
    IReadOnlyList<SkillSummaryDto>? Skills = null,
    string? PrebuiltSkillsSummary = null,
    IReadOnlyList<MemoryDto>? Memories = null,
    IReadOnlyList<string>? WorkspaceRules = null);

public sealed record FrozenBaselineResult(
    string Text,
    string Sha256Hash);

public sealed record CompactionAnchor(
    string SummaryMarkdown,
    string? AssistantAck = null);

public sealed record ContextReminderData(
    DateOnly? CurrentDate = null,
    string WorkMode = WorkModes.Standard,
    IReadOnlyList<PlanStepDto>? ActivePlanSteps = null,
    string? ActivePlanSummary = null,
    string? ForceSummaryReason = null,
    IReadOnlyList<string>? Nudges = null,
    IReadOnlyList<string>? ExtraReminders = null);

public sealed record PromptAssemblyInput(
    IReadOnlyList<ChatCompletionMessage> History,
    ChatCompletionMessage? CurrentUserMessage = null,
    string? FrozenBaselineText = null,
    CompactionAnchor? CompactionAnchor = null,
    ContextReminderData? ContextReminder = null);

public sealed record AssembledPrompt(
    string ZoneASystem,
    string ZoneBFrozenBaseline,
    IReadOnlyList<ChatCompletionMessage> ZoneCAndDMessages,
    int NonCurrentZoneCMessageCount)
{
    public string MergedSystemPrompt =>
        string.IsNullOrWhiteSpace(ZoneBFrozenBaseline)
            ? ZoneASystem
            : $"{ZoneASystem}\n\n{ZoneBFrozenBaseline}";

    public IReadOnlyList<ChatCompletionMessage> ToOpenAiMessages()
    {
        var result = new List<ChatCompletionMessage>(1 + ZoneCAndDMessages.Count)
        {
            new("system", MergedSystemPrompt)
        };
        result.AddRange(ZoneCAndDMessages);
        return result;
    }
}

public sealed record ProviderAdaptedPayload(
    CacheProviderKind Provider,
    string EndpointPath,
    IReadOnlyDictionary<string, string> Headers,
    JsonObject Body,
    string? PromptCacheKey,
    int CacheBreakpointsCount);

public sealed record ProviderUsageMetrics(
    int PromptTokens,
    int CompletionTokens,
    int CachedReadTokens,
    int CacheWriteTokens);

/// <summary>
/// Deterministic JSON canonicalizer that sorts object properties using Ordinal comparison
/// so tool definitions and schema payloads produce byte-identical JSON across turns.
/// </summary>
public static class CanonicalJsonSerializer
{
    public static JsonElement CanonicalizeToElement(object? value)
    {
        if (value is null)
        {
            using var nullDoc = JsonDocument.Parse("null");
            return nullDoc.RootElement.Clone();
        }

        JsonElement rawElement;
        if (value is JsonElement je)
        {
            rawElement = je;
        }
        else if (value is JsonNode node)
        {
            using var nodeDoc = JsonDocument.Parse(node.ToJsonString());
            return CanonicalizeElement(nodeDoc.RootElement);
        }
        else
        {
            rawElement = JsonSerializer.SerializeToElement(value, RpcJsonOptions.Default);
        }

        return CanonicalizeElement(rawElement);
    }

    public static JsonNode? CanonicalizeNode(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        if (node is JsonObject obj)
        {
            var sorted = new JsonObject();
            foreach (var kv in obj.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                sorted[kv.Key] = CanonicalizeNode(kv.Value);
            }
            return sorted;
        }

        if (node is JsonArray arr)
        {
            var copy = new JsonArray();
            foreach (var item in arr)
            {
                copy.Add(CanonicalizeNode(item));
            }
            return copy;
        }

        return node.DeepClone();
    }

    public static string CanonicalizeJson(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return "{}";
        }

        using var doc = JsonDocument.Parse(rawJson);
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            WriteCanonicalElement(writer, doc.RootElement);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static string Serialize(object? value)
    {
        var element = CanonicalizeToElement(value);
        return JsonSerializer.Serialize(element, RpcJsonOptions.Default);
    }

    public static string ComputeSha256Hex(object? value)
        => ComputeSha256HexFromText(Serialize(value));

    public static string ComputeSha256HexFromText(string text)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text ?? string.Empty));
        return Convert.ToHexStringLower(bytes);
    }

    private static JsonElement CanonicalizeElement(JsonElement element)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            WriteCanonicalElement(writer, element);
        }

        using var canonicalDoc = JsonDocument.Parse(ms.ToArray());
        return canonicalDoc.RootElement.Clone();
    }

    private static void WriteCanonicalElement(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var prop in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(prop.Name);
                    WriteCanonicalElement(writer, prop.Value);
                }
                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonicalElement(writer, item);
                }
                writer.WriteEndArray();
                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }
}

/// <summary>
/// Four-zone prompt prefix locker, history crash-repairer, and 3-provider prompt cache adapter.
/// </summary>
public static class PromptAssembler
{
    public const int MaxFrozenMemories = 50;
    public const int MaxFrozenMemoryIndexChars = 2_500;

    /// <summary>
    /// Zone A: Globally invariant core system instructions (zero timestamps, zero workMode, zero dynamic state).
    /// </summary>
    public const string StaticSystemBlock0 =
        "你是 WorkFunny Desktop AI，运行在用户本地的高效智能办公与工程研发助手。\n" +
        "核心能力覆盖：工作区文件管理与全文检索、代码 AST 符号分析与精准修改、Excel/Word/PPT/PDF 原生读写、本地离线 OCR 识图、内置伴随浏览器网页操作（browser_*）、桌面 GUI 键鼠操控（desktop_screenshot/desktop_window/desktop_mouse/desktop_keyboard）、并行子代理、MCP 扩展与跨会话记忆。\n" +
        "工作原则：了解项目全貌优先调用 1 次 find_files 而非反复逐层 list_dir，读大文件用 code_outline 或按行分页（3-5 步内及时收敛总结，替用户节省积分）；网页任务优先使用 browser_* 工具，需操作微信/ERP/本地客户端等桌面窗口时可先用 desktop_window + desktop_screenshot 查看屏幕坐标再用 desktop_mouse / desktop_keyboard 操作；改动保持最小、准确、可回滚；修改代码后主动运行构建或测试验证；严禁编造文件路径、符号或执行结果；默认使用自然流畅的中文与用户交流，不生硬夹杂英文术语。\n" +
        "实时任务清单：对于 3 步及以上的多步骤任务，先调用 update_plan 发布有序清单（3-8 步，每步提供简短动宾标题 title 与 status），将当前步骤设为 in_progress、其余为 pending；每推进到下一步时调用 update_plan 同步全量清单状态（done / in_progress / pending）；全部完成后将所有步骤标为 done 再输出最终总结（1-2 步简单问答无需调用）。\n" +
        "生命周期钩子与规则：本地原生支持通过 %APPDATA%\\WorkFunny\\hooks.json 与 <workspace>\\.workfunny\\hooks.json 开放注册生命周期钩子，以及通过 rules/*.local.md 热重载声明式拦截规则；当用户询问或要求注册/配置钩子或拦截规则时，先调用 load_skill(\"workfunny-hooks\") 获取完整事件名、JSON 格式与信任生效步骤。";

    /// <summary>
    /// Builds a frozen, deterministic tool registry: built-in tools sorted Ordinally by Function.Name
    /// with canonicalized schemas, followed monotonically by activated MCP tools at the tail.
    /// Never filters tools by WorkMode or forceSummary so the KV-Cache tool prefix never mutates.
    /// </summary>
    public static IReadOnlyList<ToolDefinition> BuildFrozenTools(
        IReadOnlyList<ToolDefinition> builtInTools,
        IReadOnlyList<ToolDefinition>? activatedMcpTools = null)
    {
        ArgumentNullException.ThrowIfNull(builtInTools);

        var result = new List<ToolDefinition>(builtInTools.Count + (activatedMcpTools?.Count ?? 0));
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var tool in builtInTools.OrderBy(t => t.Function.Name, StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(tool.Function.Name) || !seen.Add(tool.Function.Name))
            {
                continue;
            }

            result.Add(CanonicalizeToolDefinition(tool));
        }

        if (activatedMcpTools is { Count: > 0 })
        {
            foreach (var mcpTool in activatedMcpTools)
            {
                if (string.IsNullOrWhiteSpace(mcpTool.Function.Name) || !seen.Add(mcpTool.Function.Name))
                {
                    continue;
                }

                result.Add(CanonicalizeToolDefinition(mcpTool));
            }
        }

        return result;
    }

    public static ToolDefinition CanonicalizeToolDefinition(ToolDefinition tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        var canonicalParams = CanonicalJsonSerializer.CanonicalizeToElement(tool.Function.Parameters);
        return new ToolDefinition(
            string.IsNullOrWhiteSpace(tool.Type) ? "function" : tool.Type,
            new ToolFunctionDefinition(
                tool.Function.Name,
                tool.Function.Description ?? string.Empty,
                canonicalParams));
    }

    /// <summary>
    /// Zone B: Builds a deterministic, epoch-frozen baseline prompt (and SHA-256 hash) from
    /// basePrompt, Expert.SystemPrompt, sorted Skills L1 summary, top-50 Frozen Memory Index (<= 2,500 chars),
    /// and reserved workspaceRules slot (for Wave 2 T2-02).
    /// </summary>
    public static FrozenBaselineResult BuildFrozenBaseline(FrozenBaselineInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var sections = new List<string>();

        if (!string.IsNullOrWhiteSpace(input.BasePrompt))
        {
            sections.Add(input.BasePrompt.Trim());
        }

        if (!string.IsNullOrWhiteSpace(input.ExpertSystemPrompt))
        {
            sections.Add(input.ExpertSystemPrompt.Trim());
        }

        if (input.Skills is { Count: > 0 })
        {
            var sortedSkills = input.Skills
                .Where(s => !string.IsNullOrWhiteSpace(s.Name))
                .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.Name, StringComparer.Ordinal)
                .ToList();

            if (sortedSkills.Count > 0)
            {
                var sb = new StringBuilder();
                sb.AppendLine("Available local skills (read SKILL.md if needed):");
                foreach (var skill in sortedSkills)
                {
                    sb.Append("- ").Append(skill.Name.Trim());
                    if (!string.IsNullOrWhiteSpace(skill.Description))
                    {
                        sb.Append(": ").Append(skill.Description.Trim().ReplaceLineEndings(" "));
                    }
                    sb.AppendLine();
                }
                sections.Add(sb.ToString().TrimEnd());
            }
        }
        else if (!string.IsNullOrWhiteSpace(input.PrebuiltSkillsSummary))
        {
            sections.Add(input.PrebuiltSkillsSummary.Trim());
        }

        if (input.WorkspaceRules is { Count: > 0 })
        {
            var rules = input.WorkspaceRules
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .Select(r => r.Trim())
                .ToList();
            if (rules.Count > 0)
            {
                var sb = new StringBuilder();
                sb.AppendLine("[Workspace Rules]");
                foreach (var rule in rules)
                {
                    sb.AppendLine(rule);
                }
                sections.Add(sb.ToString().TrimEnd());
            }
        }

        if (input.Memories is { Count: > 0 })
        {
            var memorySection = BuildFrozenMemoryIndex(input.Memories);
            if (!string.IsNullOrEmpty(memorySection))
            {
                sections.Add(memorySection);
            }
        }

        var baselineText = string.Join("\n\n", sections);
        var hash = CanonicalJsonSerializer.ComputeSha256HexFromText(baselineText);
        return new FrozenBaselineResult(baselineText, hash);
    }

    public static string BuildFrozenMemoryIndex(IReadOnlyList<MemoryDto> memories)
    {
        if (memories is null || memories.Count == 0)
        {
            return string.Empty;
        }

        var topMemories = memories
            .Where(m => !string.IsNullOrWhiteSpace(m.Content))
            .OrderByDescending(m => m.UpdatedAt)
            .ThenBy(m => m.Id, StringComparer.Ordinal)
            .Take(MaxFrozenMemories)
            .OrderBy(m => m.Category, StringComparer.Ordinal)
            .ThenBy(m => m.Id, StringComparer.Ordinal)
            .ToList();

        if (topMemories.Count == 0)
        {
            return string.Empty;
        }

        const string header = "Long-term memories from previous sessions:";
        var sb = new StringBuilder(header);
        var addedCount = 0;

        foreach (var mem in topMemories)
        {
            var singleLine = mem.Content.Trim().ReplaceLineEndings(" ");
            var line = $"\n- [{mem.Category}] {singleLine}";
            if (sb.Length + line.Length > MaxFrozenMemoryIndexChars)
            {
                if (addedCount == 0)
                {
                    var remaining = MaxFrozenMemoryIndexChars - sb.Length;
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

    /// <summary>
    /// Repairs crashed or aborted conversation history so that every assistant(tool_calls) message
    /// is immediately followed by matching role="tool" messages for every ToolCalls[i].Id,
    /// empty assistant shells are removed, and orphan role="tool" rows are removed.
    /// </summary>
    public static List<ChatCompletionMessage> RepairDanglingHistory(IReadOnlyList<ChatCompletionMessage> messages)
    {
        if (messages is null || messages.Count == 0)
        {
            return [];
        }

        var repaired = new List<ChatCompletionMessage>(messages.Count);
        var pendingIds = new List<string>();
        var pendingNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var answeredTools = new Dictionary<string, ChatCompletionMessage>(StringComparer.Ordinal);

        void FlushPendingToolCalls()
        {
            if (pendingIds.Count == 0)
            {
                return;
            }

            foreach (var id in pendingIds)
            {
                if (answeredTools.TryGetValue(id, out var existingToolMsg))
                {
                    repaired.Add(existingToolMsg);
                }
                else
                {
                    var toolName = pendingNames.TryGetValue(id, out var n) && !string.IsNullOrWhiteSpace(n)
                        ? n
                        : "tool";
                    repaired.Add(new ChatCompletionMessage(
                        "tool",
                        $"[TOOL_INTERRUPTED] Tool execution '{toolName}' (call_id={id}) was interrupted before returning a result.",
                        id));
                }
            }

            pendingIds.Clear();
            pendingNames.Clear();
            answeredTools.Clear();
        }

        foreach (var msg in messages)
        {
            if (msg is null)
            {
                continue;
            }

            var role = msg.Role?.Trim().ToLowerInvariant() ?? string.Empty;
            if (string.IsNullOrEmpty(role))
            {
                continue;
            }

            if (role == "assistant")
            {
                var validCalls = msg.ToolCalls?
                    .Where(tc => tc is not null && !string.IsNullOrWhiteSpace(tc.Id))
                    .ToList();
                var hasToolCalls = validCalls is { Count: > 0 };

                if (!hasToolCalls && IsContentEmpty(msg.Content))
                {
                    // Empty shell assistant row left behind by a crash/abort before streaming started.
                    continue;
                }

                FlushPendingToolCalls();

                if (hasToolCalls)
                {
                    repaired.Add(msg with { Role = "assistant", ToolCalls = validCalls });
                    foreach (var tc in validCalls!)
                    {
                        if (!pendingNames.ContainsKey(tc.Id))
                        {
                            pendingIds.Add(tc.Id);
                            pendingNames[tc.Id] = tc.Function?.Name ?? "tool";
                        }
                    }
                }
                else
                {
                    repaired.Add(msg with { Role = "assistant", ToolCalls = null });
                }

                continue;
            }

            if (role == "tool")
            {
                if (pendingIds.Count == 0 ||
                    string.IsNullOrWhiteSpace(msg.ToolCallId) ||
                    !pendingNames.ContainsKey(msg.ToolCallId) ||
                    answeredTools.ContainsKey(msg.ToolCallId))
                {
                    // Orphan or duplicate tool row with no active matching assistant(tool_calls).
                    continue;
                }

                answeredTools[msg.ToolCallId] = msg with { Role = "tool" };
                continue;
            }

            // user or legacy system message
            FlushPendingToolCalls();
            repaired.Add(msg with { Role = role });
        }

        FlushPendingToolCalls();
        return repaired;
    }

    /// <summary>
    /// Assembles the 4-zone prompt structure:
    /// Zone A (StaticSystemBlock0) + Zone B (frozen baseline) + Zone C (optional compaction boundary + repaired history,
    /// guaranteed zero mid-conversation role="system") + Zone D (&lt;context_reminder&gt; appended to latest user/tool).
    /// </summary>
    public static AssembledPrompt Assemble(PromptAssemblyInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var zoneC = new List<ChatCompletionMessage>();

        if (input.CompactionAnchor is not null &&
            !string.IsNullOrWhiteSpace(input.CompactionAnchor.SummaryMarkdown))
        {
            var ack = string.IsNullOrWhiteSpace(input.CompactionAnchor.AssistantAck)
                ? "已确认阶段上下文摘要，将继续按当前进度执行。"
                : input.CompactionAnchor.AssistantAck.Trim();

            zoneC.Add(new ChatCompletionMessage(
                "user",
                $"[Compaction Summary]\n{input.CompactionAnchor.SummaryMarkdown.Trim()}"));
            zoneC.Add(new ChatCompletionMessage("assistant", ack));
        }

        var repairedHistory = RepairDanglingHistory(input.History);
        foreach (var msg in repairedHistory)
        {
            if (string.Equals(msg.Role, "system", StringComparison.OrdinalIgnoreCase))
            {
                var sysText = msg.Content?.ToString();
                if (!string.IsNullOrWhiteSpace(sysText))
                {
                    zoneC.Add(new ChatCompletionMessage("user", $"[Context Note]\n{sysText.Trim()}"));
                }
                continue;
            }

            zoneC.Add(msg);
        }

        int nonCurrentCount;
        var allZoneMessages = new List<ChatCompletionMessage>(zoneC.Count + 1);
        allZoneMessages.AddRange(zoneC);

        if (input.CurrentUserMessage is not null)
        {
            nonCurrentCount = zoneC.Count;
            var curRole = string.Equals(input.CurrentUserMessage.Role, "system", StringComparison.OrdinalIgnoreCase)
                ? "user"
                : input.CurrentUserMessage.Role;
            allZoneMessages.Add(input.CurrentUserMessage with { Role = curRole });
        }
        else
        {
            nonCurrentCount = allZoneMessages.Count > 0 ? allZoneMessages.Count - 1 : 0;
        }

        IReadOnlyList<ChatCompletionMessage> finalMessages = input.ContextReminder is not null
            ? AppendContextReminder(allZoneMessages, input.ContextReminder)
            : allZoneMessages;

        return new AssembledPrompt(
            StaticSystemBlock0,
            input.FrozenBaselineText?.Trim() ?? string.Empty,
            finalMessages,
            nonCurrentCount);
    }

    public static string FormatContextReminder(ContextReminderData data)
    {
        ArgumentNullException.ThrowIfNull(data);

        var date = data.CurrentDate ?? DateOnly.FromDateTime(DateTime.Now);
        var mode = WorkModes.IsValid(data.WorkMode) ? data.WorkMode : WorkModes.Standard;
        var modeDesc = mode switch
        {
            WorkModes.Plan => "plan（只读规划模式：先调研工作区并通过 update_plan 输出分步计划等待批准，禁止修改文件或执行写入命令）",
            WorkModes.Ask => "ask（只读问答模式：简洁准确回答问题，禁止修改文件或执行命令）",
            _ => "standard（标准执行模式：合理调用工具完成任务，仅汇报真实验证结果）"
        };

        var sb = new StringBuilder();
        sb.AppendLine("<context_reminder>");
        sb.AppendLine($"current_date: {date.ToString("yyyy-MM-dd (dddd)", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"work_mode: {modeDesc}");

        if (!string.IsNullOrWhiteSpace(data.ActivePlanSummary))
        {
            sb.AppendLine($"active_plan: {data.ActivePlanSummary.Trim()}");
        }
        else if (data.ActivePlanSteps is { Count: > 0 })
        {
            var stepSummaries = data.ActivePlanSteps.Select(s => $"[{s.Status}] {s.Id}: {s.Title}");
            sb.AppendLine($"active_plan: {string.Join(" | ", stepSummaries)}");
        }

        if (!string.IsNullOrWhiteSpace(data.ForceSummaryReason))
        {
            sb.AppendLine($"force_summary: {data.ForceSummaryReason.Trim()}");
        }

        if (data.Nudges is { Count: > 0 })
        {
            foreach (var nudge in data.Nudges.Where(n => !string.IsNullOrWhiteSpace(n)))
            {
                sb.AppendLine($"nudge: {nudge.Trim()}");
            }
        }

        if (data.ExtraReminders is { Count: > 0 })
        {
            foreach (var extra in data.ExtraReminders.Where(e => !string.IsNullOrWhiteSpace(e)))
            {
                sb.AppendLine(extra.Trim());
            }
        }

        sb.Append("</context_reminder>");
        return sb.ToString();
    }

    /// <summary>
    /// Zone D: Appends &lt;context_reminder&gt; onto the latest user or tool message
    /// (never creating or mutating a mid-conversation role="system" message).
    /// </summary>
    public static List<ChatCompletionMessage> AppendContextReminder(
        IReadOnlyList<ChatCompletionMessage> messages,
        ContextReminderData data)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(data);

        var reminderText = FormatContextReminder(data);
        var list = new List<ChatCompletionMessage>(messages.Count + 1);
        list.AddRange(messages);

        var targetIndex = -1;
        for (var i = list.Count - 1; i >= 0; i--)
        {
            var role = list[i].Role;
            if (string.Equals(role, "user", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(role, "tool", StringComparison.OrdinalIgnoreCase))
            {
                targetIndex = i;
                break;
            }
        }

        if (targetIndex < 0)
        {
            list.Add(new ChatCompletionMessage("user", reminderText));
            return list;
        }

        var target = list[targetIndex];
        object updatedContent = target.Content switch
        {
            null => reminderText,
            string s => string.IsNullOrWhiteSpace(s) ? reminderText : $"{s}\n\n{reminderText}",
            IEnumerable<object> parts => BuildUpdatedMultipartContent(parts, reminderText),
            _ => $"{target.Content}\n\n{reminderText}"
        };

        list[targetIndex] = target with { Content = updatedContent };
        return list;
    }

    public static CacheProviderKind ResolveProviderKind(string? modelId, string? protocol = null)
    {
        if (!string.IsNullOrWhiteSpace(protocol))
        {
            if (protocol.Contains("anthropic", StringComparison.OrdinalIgnoreCase))
            {
                return CacheProviderKind.Anthropic;
            }
        }

        if (!string.IsNullOrWhiteSpace(modelId))
        {
            var id = modelId.Trim();
            if (id.Contains("claude", StringComparison.OrdinalIgnoreCase) ||
                id.Contains("anthropic", StringComparison.OrdinalIgnoreCase))
            {
                return CacheProviderKind.Anthropic;
            }

            if (id.Contains("deepseek", StringComparison.OrdinalIgnoreCase))
            {
                return CacheProviderKind.DeepSeek;
            }

            if (id.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase) ||
                id.StartsWith("o1", StringComparison.OrdinalIgnoreCase) ||
                id.StartsWith("o3", StringComparison.OrdinalIgnoreCase) ||
                id.StartsWith("o4", StringComparison.OrdinalIgnoreCase) ||
                id.Contains("openai", StringComparison.OrdinalIgnoreCase))
            {
                return CacheProviderKind.OpenAI;
            }
        }

        return CacheProviderKind.Generic;
    }

    public static string ComputePromptCacheKey(string? workspaceId, string sessionId, string epochId)
    {
        var raw = $"{workspaceId ?? string.Empty}:{sessionId}:{epochId}";
        var hash = CanonicalJsonSerializer.ComputeSha256HexFromText(raw);
        return $"wf:{hash[..16]}";
    }

    /// <summary>
    /// Adapts an assembled 4-zone prompt + frozen tools for DeepSeek, Anthropic Claude, or OpenAI.
    /// </summary>
    public static ProviderAdaptedPayload AdaptForProvider(
        AssembledPrompt assembled,
        CacheProviderKind provider,
        IReadOnlyList<ToolDefinition>? frozenTools,
        string modelId,
        string? workspaceId = null,
        string? sessionId = null,
        string? epochId = null,
        string? toolChoice = null,
        bool stream = true,
        int maxTokens = 8192)
    {
        ArgumentNullException.ThrowIfNull(assembled);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);

        if (provider == CacheProviderKind.Anthropic)
        {
            return BuildAnthropicPayload(assembled, frozenTools, modelId, toolChoice, stream, maxTokens);
        }

        var body = new JsonObject
        {
            ["model"] = modelId
        };

        var msgArray = new JsonArray();
        foreach (var msg in assembled.ToOpenAiMessages())
        {
            msgArray.Add(SerializeOpenAiMessage(msg));
        }
        body["messages"] = msgArray;
        body["stream"] = stream;
        if (stream)
        {
            body["stream_options"] = new JsonObject { ["include_usage"] = true };
        }

        if (frozenTools is { Count: > 0 })
        {
            var toolsArray = new JsonArray();
            foreach (var t in frozenTools)
            {
                toolsArray.Add(JsonSerializer.SerializeToNode(CanonicalizeToolDefinition(t), RpcJsonOptions.Default));
            }
            body["tools"] = toolsArray;

            if (!string.IsNullOrWhiteSpace(toolChoice))
            {
                body["tool_choice"] = toolChoice;
            }
        }

        string? cacheKey = null;
        if (provider == CacheProviderKind.OpenAI)
        {
            cacheKey = ComputePromptCacheKey(
                workspaceId,
                string.IsNullOrWhiteSpace(sessionId) ? "default" : sessionId,
                string.IsNullOrWhiteSpace(epochId) ? "epoch-0" : epochId);
            body["prompt_cache_key"] = cacheKey;
        }

        return new ProviderAdaptedPayload(
            provider,
            "/api/model-gateway/v1/chat/completions",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            body,
            cacheKey,
            CacheBreakpointsCount: 0);
    }

    public static ProviderUsageMetrics ParseUsage(CacheProviderKind provider, string usageJson)
    {
        if (string.IsNullOrWhiteSpace(usageJson))
        {
            return new ProviderUsageMetrics(0, 0, 0, 0);
        }

        using var doc = JsonDocument.Parse(usageJson);
        return ParseUsage(provider, doc.RootElement);
    }

    public static ProviderUsageMetrics ParseUsage(CacheProviderKind provider, JsonElement usageElement)
    {
        if (usageElement.ValueKind != JsonValueKind.Object)
        {
            return new ProviderUsageMetrics(0, 0, 0, 0);
        }

        if (usageElement.TryGetProperty("usage", out var nested) && nested.ValueKind == JsonValueKind.Object)
        {
            usageElement = nested;
        }

        var prompt = TryGetInt(usageElement, "prompt_tokens")
            ?? TryGetInt(usageElement, "input_tokens")
            ?? 0;
        var completion = TryGetInt(usageElement, "completion_tokens")
            ?? TryGetInt(usageElement, "output_tokens")
            ?? 0;

        var cacheRead = 0;
        var cacheWrite = 0;

        switch (provider)
        {
            case CacheProviderKind.Anthropic:
                cacheRead = TryGetInt(usageElement, "cache_read_input_tokens") ?? 0;
                cacheWrite = TryGetInt(usageElement, "cache_creation_input_tokens") ?? 0;
                break;

            case CacheProviderKind.DeepSeek:
                cacheRead = TryGetInt(usageElement, "prompt_cache_hit_tokens")
                    ?? TryGetNestedInt(usageElement, "prompt_tokens_details", "cached_tokens")
                    ?? TryGetInt(usageElement, "cached_tokens")
                    ?? 0;
                break;

            case CacheProviderKind.OpenAI:
            default:
                cacheRead = TryGetNestedInt(usageElement, "prompt_tokens_details", "cached_tokens")
                    ?? TryGetInt(usageElement, "cached_tokens")
                    ?? TryGetInt(usageElement, "prompt_cache_hit_tokens")
                    ?? 0;
                cacheWrite = TryGetInt(usageElement, "cache_creation_input_tokens") ?? 0;
                break;
        }

        return new ProviderUsageMetrics(prompt, completion, cacheRead, cacheWrite);
    }

    private static ProviderAdaptedPayload BuildAnthropicPayload(
        AssembledPrompt assembled,
        IReadOnlyList<ToolDefinition>? frozenTools,
        string modelId,
        string? toolChoice,
        bool stream,
        int maxTokens)
    {
        var breakpoints = 0;
        var body = new JsonObject
        {
            ["model"] = modelId,
            ["max_tokens"] = maxTokens > 0 ? maxTokens : 8192,
            ["stream"] = stream
        };

        // BP1: Last tool in frozenTools
        if (frozenTools is { Count: > 0 })
        {
            var toolsArray = new JsonArray();
            for (var i = 0; i < frozenTools.Count; i++)
            {
                var tool = CanonicalizeToolDefinition(frozenTools[i]);
                var toolObj = new JsonObject
                {
                    ["name"] = tool.Function.Name,
                    ["description"] = tool.Function.Description,
                    ["input_schema"] = JsonNode.Parse(CanonicalJsonSerializer.Serialize(tool.Function.Parameters))
                };
                if (i == frozenTools.Count - 1)
                {
                    toolObj["cache_control"] = CreateEphemeralCacheControl();
                    breakpoints++;
                }
                toolsArray.Add(toolObj);
            }
            body["tools"] = toolsArray;
        }

        // BP2: Last block of Zone B system (or Zone A if Zone B is empty)
        var systemBlocks = new JsonArray();
        var zoneABlock = new JsonObject
        {
            ["type"] = "text",
            ["text"] = assembled.ZoneASystem
        };

        if (string.IsNullOrWhiteSpace(assembled.ZoneBFrozenBaseline))
        {
            zoneABlock["cache_control"] = CreateEphemeralCacheControl();
            breakpoints++;
            systemBlocks.Add(zoneABlock);
        }
        else
        {
            systemBlocks.Add(zoneABlock);
            systemBlocks.Add(new JsonObject
            {
                ["type"] = "text",
                ["text"] = assembled.ZoneBFrozenBaseline,
                ["cache_control"] = CreateEphemeralCacheControl()
            });
            breakpoints++;
        }
        body["system"] = systemBlocks;

        // Convert Zone C + Zone D messages to Anthropic format, merging consecutive same-role messages
        // (Anthropic strictly requires alternating user/assistant roles) while tracking non-current boundary.
        var anthropicMsgs = new List<(JsonObject Msg, bool IsNonCurrent)>();
        var rawMsgs = assembled.ZoneCAndDMessages;
        var nonCurrentLimit = Math.Clamp(assembled.NonCurrentZoneCMessageCount, 0, rawMsgs.Count);

        var idx = 0;
        while (idx < rawMsgs.Count)
        {
            var msg = rawMsgs[idx];
            var isNonCurrent = idx < nonCurrentLimit;

            if (string.Equals(msg.Role, "tool", StringComparison.OrdinalIgnoreCase))
            {
                // Merge consecutive tool messages into a single user message with tool_result blocks.
                var blocks = new JsonArray();
                var groupNonCurrent = isNonCurrent;
                while (idx < rawMsgs.Count &&
                       string.Equals(rawMsgs[idx].Role, "tool", StringComparison.OrdinalIgnoreCase))
                {
                    groupNonCurrent = groupNonCurrent && (idx < nonCurrentLimit);
                    var toolMsg = rawMsgs[idx];
                    blocks.Add(new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = toolMsg.ToolCallId ?? string.Empty,
                        ["content"] = toolMsg.Content?.ToString() ?? string.Empty
                    });
                    idx++;
                }

                AppendOrMergeAnthropicMessage(anthropicMsgs, "user", blocks, groupNonCurrent);
                continue;
            }

            if (string.Equals(msg.Role, "assistant", StringComparison.OrdinalIgnoreCase))
            {
                var blocks = new JsonArray();
                var text = msg.Content?.ToString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    blocks.Add(new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = text
                    });
                }

                if (msg.ToolCalls is { Count: > 0 })
                {
                    foreach (var tc in msg.ToolCalls)
                    {
                        JsonNode inputNode;
                        try
                        {
                            var canonicalArgs = CanonicalJsonSerializer.CanonicalizeJson(tc.Function.Arguments);
                            inputNode = JsonNode.Parse(canonicalArgs) ?? new JsonObject();
                        }
                        catch
                        {
                            inputNode = new JsonObject();
                        }

                        blocks.Add(new JsonObject
                        {
                            ["type"] = "tool_use",
                            ["id"] = tc.Id,
                            ["name"] = tc.Function.Name,
                            ["input"] = inputNode
                        });
                    }
                }

                if (blocks.Count == 0)
                {
                    blocks.Add(new JsonObject { ["type"] = "text", ["text"] = string.Empty });
                }

                AppendOrMergeAnthropicMessage(anthropicMsgs, "assistant", blocks, isNonCurrent);
                idx++;
                continue;
            }

            // user message (or fallback)
            var userBlocks = ConvertContentToAnthropicBlocks(msg.Content);
            AppendOrMergeAnthropicMessage(anthropicMsgs, "user", userBlocks, isNonCurrent);
            idx++;
        }

        // BP3: Second-to-last non-current message in Zone C
        var nonCurrentAnthropicCount = anthropicMsgs.Count(m => m.IsNonCurrent);
        if (nonCurrentAnthropicCount >= 2)
        {
            var bp3Index = nonCurrentAnthropicCount - 2;
            var contentArray = anthropicMsgs[bp3Index].Msg["content"] as JsonArray;
            if (contentArray is { Count: > 0 } && contentArray[^1] is JsonObject lastBlock)
            {
                lastBlock["cache_control"] = CreateEphemeralCacheControl();
                breakpoints++;
            }
        }

        var msgJsonArray = new JsonArray();
        foreach (var (m, _) in anthropicMsgs)
        {
            msgJsonArray.Add(m);
        }
        body["messages"] = msgJsonArray;

        if (frozenTools is { Count: > 0 } && !string.IsNullOrWhiteSpace(toolChoice))
        {
            body["tool_choice"] = toolChoice.Equals("none", StringComparison.OrdinalIgnoreCase)
                ? new JsonObject { ["type"] = "none" }
                : new JsonObject { ["type"] = toolChoice };
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["anthropic-version"] = "2023-06-01"
        };

        return new ProviderAdaptedPayload(
            CacheProviderKind.Anthropic,
            "/api/model-gateway/v1/messages",
            headers,
            body,
            PromptCacheKey: null,
            CacheBreakpointsCount: breakpoints);
    }

    private static void AppendOrMergeAnthropicMessage(
        List<(JsonObject Msg, bool IsNonCurrent)> list,
        string role,
        JsonArray blocks,
        bool isNonCurrent)
    {
        if (list.Count > 0 &&
            string.Equals(list[^1].Msg["role"]?.GetValue<string>(), role, StringComparison.OrdinalIgnoreCase) &&
            list[^1].Msg["content"] is JsonArray prevBlocks)
        {
            foreach (var block in blocks)
            {
                if (block is not null)
                {
                    prevBlocks.Add(block.DeepClone());
                }
            }

            list[^1] = (list[^1].Msg, list[^1].IsNonCurrent && isNonCurrent);
            return;
        }

        list.Add((new JsonObject
        {
            ["role"] = role,
            ["content"] = blocks
        }, isNonCurrent));
    }

    private static JsonArray ConvertContentToAnthropicBlocks(object? content)
    {
        var blocks = new JsonArray();
        if (content is IEnumerable<object> parts)
        {
            foreach (var part in parts)
            {
                var node = JsonSerializer.SerializeToNode(part, RpcJsonOptions.Default) as JsonObject;
                if (node is null)
                {
                    continue;
                }

                var type = node["type"]?.GetValue<string>();
                if (string.Equals(type, "image_url", StringComparison.OrdinalIgnoreCase) &&
                    node["image_url"]?["url"]?.GetValue<string>() is { } url &&
                    url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    var comma = url.IndexOf(',');
                    var semi = url.IndexOf(';');
                    if (comma > 5 && semi > 5 && semi < comma)
                    {
                        var mediaType = url[5..semi];
                        var data = url[(comma + 1)..];
                        blocks.Add(new JsonObject
                        {
                            ["type"] = "image",
                            ["source"] = new JsonObject
                            {
                                ["type"] = "base64",
                                ["media_type"] = mediaType,
                                ["data"] = data
                            }
                        });
                        continue;
                    }
                }

                blocks.Add(node);
            }
        }
        else
        {
            blocks.Add(new JsonObject
            {
                ["type"] = "text",
                ["text"] = content?.ToString() ?? string.Empty
            });
        }

        if (blocks.Count == 0)
        {
            blocks.Add(new JsonObject { ["type"] = "text", ["text"] = string.Empty });
        }

        return blocks;
    }

    private static JsonObject SerializeOpenAiMessage(ChatCompletionMessage msg)
    {
        var obj = new JsonObject
        {
            ["role"] = msg.Role,
            ["content"] = msg.Content is null
                ? null
                : JsonSerializer.SerializeToNode(msg.Content, RpcJsonOptions.Default)
        };

        if (!string.IsNullOrWhiteSpace(msg.ToolCallId))
        {
            obj["tool_call_id"] = msg.ToolCallId;
        }

        if (msg.ToolCalls is { Count: > 0 })
        {
            obj["tool_calls"] = JsonSerializer.SerializeToNode(msg.ToolCalls, RpcJsonOptions.Default);
        }

        return obj;
    }

    private static JsonObject CreateEphemeralCacheControl()
        => new() { ["type"] = "ephemeral" };

    private static List<object> BuildUpdatedMultipartContent(IEnumerable<object> parts, string reminderText)
    {
        var copy = parts.ToList();
        copy.Add(new { type = "text", text = reminderText });
        return copy;
    }

    private static bool IsContentEmpty(object? content)
    {
        if (content is null)
        {
            return true;
        }

        if (content is string s)
        {
            return string.IsNullOrWhiteSpace(s);
        }

        if (content is IReadOnlyCollection<object> col)
        {
            return col.Count == 0;
        }

        return false;
    }

    private static int? TryGetInt(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var el) && el.TryGetInt32(out var val) && val >= 0 ? val : null;

    private static int? TryGetNestedInt(JsonElement obj, string parentName, string childName)
        => obj.TryGetProperty(parentName, out var parent) && parent.ValueKind == JsonValueKind.Object
            ? TryGetInt(parent, childName)
            : null;
}
