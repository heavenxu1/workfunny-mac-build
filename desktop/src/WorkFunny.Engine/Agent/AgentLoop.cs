using System.Diagnostics;
using System.Text;
using System.Text.Json;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.A2ui;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Context;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Hooks;
using WorkFunny.Engine.Memory;
using WorkFunny.Engine.Ocr;
using WorkFunny.Engine.Office;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Agent;

public sealed record AgentLoopResult(
    string FinalContent,
    string? FinishReason,
    int? PromptTokens,
    int? CompletionTokens,
    IReadOnlyList<PlanStepDto>? PlanSteps,
    TurnUsageSummaryDto? UsageSummary,
    string? PlanId = null,
    bool AwaitingPlanApproval = false,
    IReadOnlyList<TaskNodeDto>? FinalTaskGraph = null,
    IReadOnlyList<ChatCompletionMessage>? FinalWorkingMessages = null);

/// <summary>
/// Multi-turn Agent Loop supporting 3 work modes, 40 iterations, parallel read-only/subagent calls,
/// 4-zone prompt cache locking, 3-tier context compaction, lifecycle hooks, DAG plan/task graph,
/// unified 5-layer permissions + taint guard, background processes, and 500ms SQLite throttling.
/// </summary>
public sealed class AgentLoop
{
    public const int MaxLoopIterations = 40;
    private const int DefaultCompactionCharThreshold = 14_000;
    private const int MaxConsecutiveErrorSteps = 4;
    private const int ReadOnlyStallNudgeSteps = 12;

    private static readonly HashSet<string> PlanAllowedTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "list_dir", "find_files", "read_file", "rg_search", "office_read", "ocr_recognize",
        "code_outline", "find_symbol", "lsp_diagnostics", "lsp_definition", "lsp_references",
        "lsp_hover", "lsp_symbols", "lsp_rename_preview",
        "load_skill", "spawn_subagent", "exit_plan_mode",
        "read_background_output", "web_fetch", "web_search", "browser_snapshot", "browser_extract",
        "ask_user_question", "tool_search", "search_memory", "search_knowledge", "update_plan", "render_a2ui"
    };

    private static readonly HashSet<string> AskBlockedTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "write_file", "edit_file", "multi_edit_file", "office_write", "office_update_excel",
        "office_update_docx", "office_update_pptx",
        "browser_navigate", "browser_act", "browser_fill_form", "browser_screenshot", "browser_handoff",
        "run_command", "start_background_command", "stop_background_command", "update_plan", "exit_plan_mode"
    };

    private static readonly HashSet<string> ReadOnlyParallelTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "read_file", "rg_search", "list_dir", "find_files", "office_read", "ocr_recognize",
        "code_outline", "find_symbol", "lsp_diagnostics", "lsp_definition", "lsp_references",
        "lsp_hover", "lsp_symbols", "lsp_rename_preview", "read_background_output",
        "web_fetch", "web_search", "tool_search", "search_knowledge", "search_memory", "render_a2ui",
        "desktop_screenshot"
    };

    private static readonly HashSet<string> WriteOrMutatingTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "write_file", "edit_file", "multi_edit_file", "run_command",
        "office_write", "office_update_excel", "office_update_docx", "office_update_pptx",
        "browser_act", "browser_fill_form",
        "desktop_mouse", "desktop_keyboard",
        "start_background_command", "stop_background_command"
    };

    internal static string BuildStepIdempotencyKey(string sessionId, string turnId, int stepNumber, string? subagentId = null)
    {
        var raw = string.IsNullOrWhiteSpace(subagentId)
            ? $"{sessionId}:{turnId}:step{stepNumber}"
            : $"{sessionId}:{turnId}:sub:{subagentId}:step{stepNumber}";

        if (raw.Length <= 64)
        {
            return raw;
        }

        // Keep key strictly <= 64 chars (matching WrokAdmin credit_holds.request_id limit)
        // without prefix truncation that would drop the :stepN / subagentId discriminator.
        var hashHex = CanonicalJsonSerializer.ComputeSha256HexFromText(raw);
        return $"wf_{hashHex[..48]}";
    }

    internal static bool IsSafeForParallelExecution(ChatToolCallPayload call)
    {
        if (ReadOnlyParallelTools.Contains(call.Function.Name))
        {
            return true;
        }

        if (string.Equals(call.Function.Name, "load_skill", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Function.Arguments) ? "{}" : call.Function.Arguments);
                var copyTo = doc.RootElement.TryGetProperty("copyTemplateTo", out var ctEl) && ctEl.ValueKind == JsonValueKind.String
                    ? ctEl.GetString()
                    : null;
                return string.IsNullOrWhiteSpace(copyTo);
            }
            catch
            {
                return false;
            }
        }

        if (string.Equals(call.Function.Name, "spawn_subagent", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Function.Arguments) ? "{}" : call.Function.Arguments);
                if (doc.RootElement.TryGetProperty("workspaceScope", out var scopeEl) && scopeEl.ValueKind == JsonValueKind.String)
                {
                    return string.Equals(scopeEl.GetString(), "readonly", StringComparison.OrdinalIgnoreCase);
                }

                // When workspaceScope is omitted, 'executor' preset defaults to 'write' (must NOT run in parallel).
                if (doc.RootElement.TryGetProperty("preset", out var presetEl) && presetEl.ValueKind == JsonValueKind.String &&
                    string.Equals(presetEl.GetString(), SubagentPresets.Executor.Name, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                // Default workspaceScope for non-executor presets is readonly
                return true;
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    private bool IsCallSafeForParallelExecution(ChatToolCallPayload call)
    {
        if (!IsSafeForParallelExecution(call))
        {
            return false;
        }

        if (string.Equals(call.Function.Name, "load_skill", StringComparison.OrdinalIgnoreCase) && _skills is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Function.Arguments) ? "{}" : call.Function.Arguments);
                var skillName = GetString(doc.RootElement, "name");
                var assetPath = GetString(doc.RootElement, "assetPath");
                if (!string.IsNullOrWhiteSpace(skillName) && string.IsNullOrWhiteSpace(assetPath))
                {
                    var meta = _skills.GetSkillMetadata(skillName);
                    if (meta is not null &&
                        string.Equals(meta.Context, "fork", StringComparison.OrdinalIgnoreCase) &&
                        (meta.AllowedTools.Count == 0 || meta.AllowedTools.Any(WriteOrMutatingTools.Contains)))
                    {
                        return false;
                    }
                }
            }
            catch
            {
                return false;
            }
        }

        return true;
    }

    private readonly CloudApiClient _cloudApi;
    private readonly AppDatabase _db;
    private readonly WorkspaceFileTools _fileTools;
    private readonly RgSearchTool _rgTool;
    private readonly CommandTool _cmdTool;
    private readonly PermissionGuard _guard;
    private readonly OfficeEngine _office;
    private readonly LocalOcrService? _ocr;
    private readonly WebFetchTool _webFetch;
    private readonly CodeAstAnalyzer _codeAst;
    private readonly McpManager? _mcp;
    private readonly SubagentRunner? _subagents;
    private readonly MemoryService _memory;
    private readonly KnowledgeService _knowledge;
    private readonly ExpertManager? _experts;
    private readonly SkillLoader? _skills;
    private readonly ToolOutputSpillManager _spillManager;
    private readonly AgentHookEngine? _hookEngine;
    private readonly ContextCompactor _compactor;
    private readonly WorkspaceRuleLoader _ruleLoader;
    private readonly PermissionPolicyEngine _permissionPolicy;
    private readonly BackgroundProcessManager? _backgroundProcesses;
    private readonly WebSearchTool? _webSearch;
    private readonly BrowserAutomationService? _browser;
    private readonly AskUserQuestionBroker? _askUserBroker;
    private readonly Func<string, SessionToolActivationState>? _sessionToolActivationProvider;
    private readonly Func<string, SandboxExecutionOptions?>? _sandboxOptionsProvider;
    private readonly LspToolHandler? _lspTools;
    private readonly Lazy<DesktopAutomationService> _desktopAutomation;

    public AgentLoop(
        CloudApiClient cloudApi,
        AppDatabase db,
        WorkspaceFileTools fileTools,
        RgSearchTool rgTool,
        CommandTool cmdTool,
        PermissionGuard guard,
        OfficeEngine? office = null,
        McpManager? mcp = null,
        SubagentRunner? subagents = null,
        MemoryService? memory = null,
        KnowledgeService? knowledge = null,
        WebFetchTool? webFetch = null,
        CodeAstAnalyzer? codeAst = null,
        LocalOcrService? ocr = null,
        ExpertManager? experts = null,
        SkillLoader? skills = null,
        ToolOutputSpillManager? spillManager = null,
        AgentHookEngine? hookEngine = null,
        ContextCompactor? compactor = null,
        WorkspaceRuleLoader? ruleLoader = null,
        PermissionPolicyEngine? permissionPolicy = null,
        BackgroundProcessManager? backgroundProcesses = null,
        WebSearchTool? webSearch = null,
        BrowserAutomationService? browser = null,
        AskUserQuestionBroker? askUserBroker = null,
        Func<string, SessionToolActivationState>? sessionToolActivationProvider = null,
        Func<string, SandboxExecutionOptions?>? sandboxOptionsProvider = null,
        LspToolHandler? lspTools = null,
        DesktopAutomationService? desktopAutomation = null)
    {
        _cloudApi = cloudApi;
        _db = db;
        _fileTools = fileTools;
        _rgTool = rgTool;
        _cmdTool = cmdTool;
        _guard = guard;
        _ocr = ocr;
        _office = office ?? new OfficeEngine(_ocr);
        _webFetch = webFetch ?? new WebFetchTool();
        _codeAst = codeAst ?? new CodeAstAnalyzer();
        _mcp = mcp;
        _subagents = subagents;
        _memory = memory ?? new MemoryService(_db);
        _knowledge = knowledge ?? new KnowledgeService(_db, _office);
        _experts = experts;
        _skills = skills;
        _spillManager = spillManager ?? new ToolOutputSpillManager();
        _hookEngine = hookEngine;
        _compactor = compactor ?? new ContextCompactor();
        _ruleLoader = ruleLoader ?? new WorkspaceRuleLoader();
        _permissionPolicy = permissionPolicy ?? new PermissionPolicyEngine();
        _backgroundProcesses = backgroundProcesses;
        _webSearch = webSearch;
        _browser = browser;
        _askUserBroker = askUserBroker;
        _sessionToolActivationProvider = sessionToolActivationProvider;
        _sandboxOptionsProvider = sandboxOptionsProvider;
        _lspTools = lspTools;
        _desktopAutomation = new Lazy<DesktopAutomationService>(() => desktopAutomation ?? new DesktopAutomationService());
    }

    public static IReadOnlyList<ToolDefinition> BuiltInTools { get; } =
    [
        CreateTool("list_dir", "List files and subdirectories in a workspace directory (respects .gitignore).",
            new
            {
                type = "object",
                properties = new { path = new { type = "string", description = "Relative or absolute directory path (optional, defaults to workspace root)." } }
            }),
        CreateTool("find_files", "Search for files in the workspace by glob pattern (e.g. **/*.cs) or partial path/name, sorted by most recently modified.",
            new
            {
                type = "object",
                properties = new
                {
                    query = new { type = "string", description = "Glob pattern or substring to match against relative file paths." },
                    maxResults = new { type = "integer", description = "Maximum files to return (default 100)." }
                }
            }),
        CreateTool("read_file", "Read lines from a file with line numbers (supports UTF-8 and GBK).",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "File path relative to workspace root." },
                    startLine = new { type = "integer", description = "1-based start line (default 1)." },
                    lineCount = new { type = "integer", description = "Number of lines to read (default 300)." }
                },
                required = new[] { "path" }
            }),
        CreateTool("write_file", "Create or overwrite a file in the workspace.",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "File path relative to workspace root." },
                    content = new { type = "string", description = "Full file content." }
                },
                required = new[] { "path", "content" }
            }),
        CreateTool("edit_file", "Replace an exact text block in an existing workspace file (requires read_file first in session; preserves original CRLF/LF and encoding).",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "File path relative to workspace root." },
                    oldText = new { type = "string", description = "Exact existing text to replace." },
                    newText = new { type = "string", description = "Replacement text." },
                    replaceAll = new { type = "boolean", description = "Optional. Set true to replace all occurrences instead of requiring a single unique match." }
                },
                required = new[] { "path", "oldText", "newText" }
            }),
        CreateTool("multi_edit_file", "Atomically apply multiple exact text edits to a single workspace file (all hunks must match or the file remains unchanged).",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "File path relative to workspace root." },
                    edits = new
                    {
                        type = "array",
                        description = "Ordered list of edits to apply atomically.",
                        items = new
                        {
                            type = "object",
                            properties = new
                            {
                                oldText = new { type = "string", description = "Exact existing text to replace." },
                                newText = new { type = "string", description = "Replacement text." },
                                replaceAll = new { type = "boolean", description = "Optional. Replace all occurrences for this hunk." }
                            },
                            required = new[] { "oldText", "newText" }
                        }
                    }
                },
                required = new[] { "path", "edits" }
            }),
        CreateTool("rg_search", "Search workspace files using ripgrep regex.",
            new
            {
                type = "object",
                properties = new
                {
                    pattern = new { type = "string", description = "Regex or text pattern to search for." },
                    path = new { type = "string", description = "Optional subdirectory or file to scope search." },
                    glob = new { type = "string", description = "Optional glob filter (e.g. '*.cs', '**/*.ts')." },
                    caseInsensitive = new { type = "boolean", description = "Optional. Case-insensitive matching (default false)." },
                    outputMode = new { type = "string", description = "Optional: 'content' (default), 'files_with_matches', or 'count'." },
                    contextLines = new { type = "integer", description = "Optional number of context lines around each match (-C)." }
                },
                required = new[] { "pattern" }
            }),
        CreateTool("code_outline", "Parse local AST/symbol outline (classes, interfaces, methods, functions with exact line numbers) for C#, TS/JS, Vue, Python, or Go.",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "Source file path relative to workspace root." }
                },
                required = new[] { "path" }
            }),
        CreateTool("find_symbol", "Find symbol definitions and references/call-sites across C#, TS/JS, Vue, Python, or Go files.",
            new
            {
                type = "object",
                properties = new
                {
                    name = new { type = "string", description = "Symbol name to search for." },
                    path = new { type = "string", description = "Optional file or subdirectory path to narrow search." }
                },
                required = new[] { "name" }
            }),
        CreateTool("run_command", "Run a PowerShell command in the workspace directory.",
            new
            {
                type = "object",
                properties = new
                {
                    command = new { type = "string", description = "PowerShell command to execute." }
                },
                required = new[] { "command" }
            }),
        CreateTool("office_read", "Read .xlsx, .docx, .pptx, or .pdf files with overview/content/inventory modes and pagination (headers/footers, textboxes, comments, tracked changes, slide notes, shapes).",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "Office file path (relative to workspace root, or a full absolute path in temporary sessions)." },
                    mode = new { type = "string", description = "'overview' | 'content' | 'inventory' (default 'content')." },
                    sheetName = new { type = "string", description = "Optional Excel sheet filter." },
                    range = new { type = "string", description = "Optional Excel range filter (e.g. 'A1:F30')." },
                    rowOffset = new { type = "integer", description = "Excel row offset (default 0)." },
                    rowLimit = new { type = "integer", description = "Excel max rows per read (default 200)." },
                    includeFormulas = new { type = "boolean", description = "Include raw A1 formulas in Excel cells." },
                    paragraphStart = new { type = "integer", description = "DOCX start paragraph index (default 0)." },
                    paragraphLimit = new { type = "integer", description = "DOCX max paragraphs to return (default 200)." },
                    pageStart = new { type = "integer", description = "1-based start slide/page for PPTX/PDF (default 1)." },
                    pageLimit = new { type = "integer", description = "Max slides/pages for PPTX/PDF (default 50)." }
                },
                required = new[] { "path" }
            }),
        CreateTool("ocr_recognize", "Run local offline SimdPaddleOCR on an image (.png/.jpg/.webp/.bmp/.tiff) or scanned PDF to extract Chinese/English text and table contents.",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "Image or scanned PDF file path (relative to workspace root, or a full absolute path in temporary sessions)." }
                },
                required = new[] { "path" }
            }),
        CreateTool("office_write", "Create a commercial-grade native .xlsx workbook (themes/formats/charts/totalRow), .docx document (styles/numbering/docConfig/callouts/tables/images), or .pptx presentation (themes + 7 overflow-safe layouts).",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "Target .xlsx, .docx, or .pptx path (relative to workspace root, or a full absolute path when no workspace is open)." },
                    sheets = new { type = "array", description = "For .xlsx: array of { name, headers, rows, theme, columnFormats, freezeTopRow, autoFilter, totalRow, totalRowFunction, totalColumns, chart }." },
                    blocks = new { type = "array", description = "For .docx: array of { type: 'heading'|'paragraph'|'bullet_list'|'numbered_list'|'callout'|'table'|'image'|'page_break', text, level, items, rows, repeatHeaderRow, columnWidthsPct, imagePath, widthPx, heightPx, calloutTitle, calloutStyle }." },
                    docConfig = new { type = "object", description = "Optional .docx config: { paperSize, marginTopInches, marginBottomInches, marginLeftInches, marginRightInches, headerText, footerPageNumbers, footerText, theme }." },
                    slides = new { type = "array", description = "For .pptx: array of { layout: 'cover'|'section'|'title_bullets'|'two_column'|'kpi_cards'|'table_slide'|'image_text', title, subtitle, bullets, leftColumn, rightColumn, leftTitle, rightTitle, kpiCards, tableRows, imagePath, notes, themeName }." },
                    themeName = new { type = "string", description = "Optional presentation theme name (default 'corporate_blue')." },
                    title = new { type = "string", description = "Optional presentation title." }
                },
                required = new[] { "path" }
            }),
        CreateTool("office_update_excel", "Update cells/formulas, append style-inheriting rows with relative formula adjustment, or add/clone/delete sheets in an existing .xlsx workbook.",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "Existing .xlsx path (relative to workspace root, or a full absolute path in temporary sessions)." },
                    outputPath = new { type = "string", description = "Optional save-as output path (relative to workspace root or full absolute path) to preserve original template." },
                    sheetName = new { type = "string", description = "Optional worksheet name (defaults to first sheet)." },
                    cellUpdates = new { type = "array", description = "Array of { cell: 'B2', value?, formula?, numberFormat? }." },
                    appendRows = new { description = "Either { rows, inheritStyleFromRow?, adjustRelativeFormulas? } or string[][] rows array." },
                    sheetOps = new { type = "array", description = "Optional sheet operations: { action: 'add'|'clone'|'delete'|'rename', sheetName, sourceSheetName?, newSheetName? }." }
                },
                required = new[] { "path" }
            }),
        CreateTool("office_update_docx", "Losslessly update an existing .docx template: cross-run text replacement preserving styling, table cell/row cloning, paragraph operations, risk highlight + native Word comments (annotations), and optional native track changes.",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "Existing .docx file path (relative to workspace root, or a full absolute path in temporary sessions)." },
                    outputPath = new { type = "string", description = "Optional output .docx path (relative to workspace root or full absolute path; preserves original template if specified)." },
                    trackChanges = new { type = "boolean", description = "Emit native w:ins/w:del revision nodes instead of direct overwrite." },
                    author = new { type = "string", description = "Track changes / comment author name (default 'WorkFunny')." },
                    replacements = new { type = "array", description = "Array of { find, replace, matchCase?, wholeWord? }." },
                    tableOps = new { type = "array", description = "Array of { action: 'set_cell'|'append_rows'|'clone_template_row'|'delete_row', tableIndex, rowIndex?, columnIndex?, value?, rows?, templateRowIndex?, insertAfterRowIndex? }." },
                    paragraphOps = new { type = "array", description = "Array of { action, paragraphIndex?, anchorText?, text?, styleId? }." },
                    annotations = new { type = "array", description = "Array of { find, comment?, highlightColor?: 'red'|'orange'|'yellow'|'green'|'cyan'|'none', riskLevel?: '高'|'中'|'低', author?, initials?, matchCase?, fallbackToFirstParagraph? } to highlight clauses and attach native Word comments." }
                },
                required = new[] { "path" }
            }),
        CreateTool("office_update_pptx", "Losslessly update an existing .pptx deck while preserving masters: placeholder replacement, shape text updates, tables, slide cloning/deleting/reordering, notes, and image replacement.",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "Existing .pptx file path (relative to workspace root, or a full absolute path in temporary sessions)." },
                    outputPath = new { type = "string", description = "Optional output .pptx path (relative to workspace root or full absolute path; preserves original template if specified)." },
                    replacePlaceholders = new { type = "array", description = "Array of { find, replace, slideNumber?, matchCase? }." },
                    setShapeTexts = new { type = "array", description = "Array of { slideNumber, shapeName?, shapeId?, text?, lines?, find?, replace? }." },
                    updateTables = new { type = "array", description = "Array of { slideNumber, tableIndex?, shapeName?, shapeId?, rowIndex, columnIndex, value }." },
                    cloneSlides = new { type = "array", description = "Array of { sourceSlideNumber, insertAfterSlideNumber? }." },
                    deleteSlides = new { type = "array", description = "Array of 1-based slide numbers to delete." },
                    reorderSlides = new { type = "array", description = "New 1-based slide order array." },
                    setNotes = new { type = "array", description = "Array of { slideNumber, notes }." },
                    replaceImages = new { type = "array", description = "Array of { slideNumber, imagePath, shapeName?, shapeId? }." }
                },
                required = new[] { "path" }
            }),
        CreateTool("web_fetch", "Fetch an http/https webpage and convert HTML to clean Markdown (SSRF-protected).",
            new
            {
                type = "object",
                properties = new
                {
                    url = new { type = "string", description = "Target http:// or https:// URL." }
                },
                required = new[] { "url" }
            }),
        CreateTool("web_search", "Search the public web via WorkFunny Cloud search service with domain filtering and freshness controls.",
            new
            {
                type = "object",
                properties = new
                {
                    query = new { type = "string", description = "Web search query." },
                    maxResults = new { type = "integer", description = "Maximum results 1..10 (default 5)." },
                    allowedDomains = new { type = "array", description = "Optional domain allowlist." },
                    blockedDomains = new { type = "array", description = "Optional domain blocklist." },
                    freshness = new { type = "string", description = "Optional freshness window (day|week|month|year)." }
                },
                required = new[] { "query" }
            }),
        CreateTool("browser_navigate", "Navigate the companion browser to an http/https URL (SSRF-protected).",
            new
            {
                type = "object",
                properties = new
                {
                    url = new { type = "string", description = "Target http:// or https:// URL." },
                    waitUntil = new { type = "string", description = "Optional load condition (e.g. 'load'|'domcontentloaded')." }
                },
                required = new[] { "url" }
            }),
        CreateTool("browser_snapshot", "Capture a compressed accessibility tree of the current browser page with compact [eN] element references.",
            new
            {
                type = "object",
                properties = new
                {
                    maxNodes = new { type = "integer", description = "Maximum interactive/structural nodes to return (default 120)." }
                }
            }),
        CreateTool("browser_act", "Perform a single interaction (click/type/press/select/scroll) on an element reference [eN] from browser_snapshot.",
            new
            {
                type = "object",
                properties = new
                {
                    @ref = new { type = "string", description = "Element reference ID (e.g. 'e1')." },
                    action = new { type = "string", description = "'click' | 'type' | 'press' | 'select' | 'scroll'." },
                    value = new { type = "string", description = "Text/key/option/scroll delta when applicable." }
                },
                required = new[] { "ref", "action" }
            }),
        CreateTool("browser_fill_form", "Fill multiple form fields cleanly by [eN] references.",
            new
            {
                type = "object",
                properties = new
                {
                    fields = new { type = "array", description = "Array of { ref, value } objects." }
                },
                required = new[] { "fields" }
            }),
        CreateTool("browser_extract", "Extract structured content from the current page as markdown, table_csv, or json.",
            new
            {
                type = "object",
                properties = new
                {
                    mode = new { type = "string", description = "'markdown' | 'table_csv' | 'json'." },
                    selector = new { type = "string", description = "Optional CSS selector scope." }
                },
                required = new[] { "mode" }
            }),
        CreateTool("browser_screenshot", "Take a screenshot of the current browser page and save it to session cache.",
            new
            {
                type = "object",
                properties = new
                {
                    fullPage = new { type = "boolean", description = "Capture full scrollable page if true." }
                }
            }),
        CreateTool("browser_handoff", "Pause and hand off control of the companion browser to the human user for login, MFA, CAPTCHA, or payment.",
            new
            {
                type = "object",
                properties = new
                {
                    reason = new { type = "string", description = "Short reason for handoff (e.g. 'login_required', 'captcha')." },
                    instructions = new { type = "string", description = "Clear instructions telling the user what to complete." }
                },
                required = new[] { "reason", "instructions" }
            }),
        CreateTool("desktop_screenshot", "Capture a screenshot of the Windows desktop (primary screen or specified region) to inspect GUI coordinates before clicking/typing.",
            new
            {
                type = "object",
                properties = new
                {
                    x = new { type = "integer", description = "Optional left X coordinate." },
                    y = new { type = "integer", description = "Optional top Y coordinate." },
                    width = new { type = "integer", description = "Optional capture width in pixels." },
                    height = new { type = "integer", description = "Optional capture height in pixels." }
                }
            }),
        CreateTool("desktop_window", "List visible desktop application windows or bring a target window (e.g. WeChat, Excel, ERP) to the foreground.",
            new
            {
                type = "object",
                properties = new
                {
                    action = new { type = "string", description = "'list' (enumerate visible windows and bounds) or 'focus' (restore & activate target window)." },
                    titleContains = new { type = "string", description = "Optional case-insensitive window title substring filter." },
                    handle = new { type = "integer", description = "Optional window handle returned by action='list'." },
                    maxResults = new { type = "integer", description = "Optional max results for list (1..100, default 30)." }
                },
                required = new[] { "action" }
            }),
        CreateTool("desktop_mouse", "Simulate desktop mouse movement, click, double-click, right-click, drag, or wheel scroll at screen coordinates.",
            new
            {
                type = "object",
                properties = new
                {
                    action = new { type = "string", description = "'move' | 'click' | 'double_click' | 'right_click' | 'drag' | 'scroll'." },
                    x = new { type = "integer", description = "Target X screen coordinate." },
                    y = new { type = "integer", description = "Target Y screen coordinate." },
                    endX = new { type = "integer", description = "End X coordinate for 'drag'." },
                    endY = new { type = "integer", description = "End Y coordinate for 'drag'." },
                    delta = new { type = "integer", description = "Wheel scroll delta (default -120 for scroll down, +120 for scroll up)." },
                    button = new { type = "string", description = "Mouse button ('left' | 'right' | 'middle', default 'left')." }
                },
                required = new[] { "action", "x", "y" }
            }),
        CreateTool("desktop_keyboard", "Simulate desktop keyboard Unicode text typing, single key press, or hotkey combination (e.g. ['ctrl','c']).",
            new
            {
                type = "object",
                properties = new
                {
                    action = new { type = "string", description = "'type' | 'press' | 'hotkey'." },
                    text = new { type = "string", description = "Unicode text to type when action='type' (supports Chinese/English/symbols)." },
                    keys = new { type = "array", description = "Key names for 'press' or 'hotkey', e.g. ['ctrl','v'] or ['enter']." }
                },
                required = new[] { "action" }
            }),
        CreateTool("ask_user_question", "Ask the user 1+ structured single/multi-select clarification questions interactively before proceeding.",
            new
            {
                type = "object",
                properties = new
                {
                    questions = new { type = "array", description = "Array of { id?, title, description?, options?: [{ label, value?, description? }], allowMultiple?, allowCustomInput? }." }
                },
                required = new[] { "questions" }
            }),
        CreateTool("tool_search", "Discover and activate deferred MCP tools using BM25F keywords, 'select:<name>', or 'regex:<pattern>'. Activated tools become callable immediately on the next step.",
            new
            {
                type = "object",
                properties = new
                {
                    query = new { type = "string", description = "Keyword query, 'select:<tool_or_qualified_name>', or 'regex:<pattern>'." },
                    maxResults = new { type = "integer", description = "Maximum matching tools to activate (default 8, max 20)." }
                },
                required = new[] { "query" }
            }),
        CreateTool("update_plan", "Publish or update the live step-by-step execution checklist shown to the user. Use for multi-step tasks (3+ steps): send the full list, mark the active step 'in_progress' and others 'pending', update as you progress, and mark all 'done' before finishing. Skip for simple 1-2 step replies.",
            new
            {
                type = "object",
                properties = new
                {
                    title = new { type = "string", description = "Optional plan title." },
                    steps = new
                    {
                        type = "array",
                        items = new
                        {
                            type = "object",
                            properties = new
                            {
                                id = new { type = "string", description = "Optional step ID (auto-generated as step_1, step_2... if omitted)." },
                                title = new { type = "string", description = "Short imperative step title (2-8 words)." },
                                status = new { type = "string", description = "'pending' | 'in_progress' | 'done' | 'blocked' | 'skipped' | 'failed'" },
                                dependsOn = new { type = "array", items = new { type = "string" } },
                                owner = new { type = "string" },
                                acceptanceCriteria = new { type = "string" },
                                verificationNote = new { type = "string" },
                                artifacts = new { type = "array", items = new { type = "string" } }
                            },
                            required = new[] { "title", "status" }
                        }
                    }
                },
                required = new[] { "steps" }
            }),
        CreateTool("render_a2ui", "Render a validated A2UI 1.0 declarative UI surface with forced AI-generated attribution.",
            new
            {
                type = "object",
                properties = new
                {
                    surfaceId = new { type = "string", description = "Unique surface identifier." },
                    root = new { type = "string", description = "Root component id." },
                    components = new
                    {
                        type = "array",
                        description = "Component graph nodes ({ id, type, props?, children?, child? }).",
                        items = new
                        {
                            type = "object",
                            properties = new
                            {
                                id = new { type = "string" },
                                type = new { type = "string" },
                                props = new { type = "object" },
                                children = new { type = "array", items = new { type = "string" } },
                                child = new { type = "string" }
                            },
                            required = new[] { "id", "type" }
                        }
                    },
                    data = new { type = "object", description = "Optional bound data context for allowlisted expressions." },
                    mode = new { type = "string", description = "'Strict' (default) or 'Lenient'." }
                },
                required = new[] { "surfaceId", "root", "components" }
            }),
        CreateTool("exit_plan_mode", "Validate the TaskGraph DAG, save the plan markdown to .workfunny/plans/, and submit the plan for user approval.",
            new
            {
                type = "object",
                properties = new
                {
                    title = new { type = "string", description = "Plan title." },
                    planMarkdown = new { type = "string", description = "Complete markdown implementation plan." },
                    tasks = new
                    {
                        type = "array",
                        description = "Optional DAG task nodes with dependsOn and acceptanceCriteria.",
                        items = new
                        {
                            type = "object",
                            properties = new
                            {
                                id = new { type = "string" },
                                title = new { type = "string" },
                                status = new { type = "string" },
                                dependsOn = new { type = "array", items = new { type = "string" } },
                                owner = new { type = "string" },
                                acceptanceCriteria = new { type = "string" },
                                verificationNote = new { type = "string" },
                                artifacts = new { type = "array", items = new { type = "string" } }
                            },
                            required = new[] { "id", "title", "status" }
                        }
                    }
                },
                required = new[] { "title", "planMarkdown" }
            }),
        CreateTool("spawn_subagent", "Launch an isolated parallel subagent for an independent subtask.",
            new
            {
                type = "object",
                properties = new
                {
                    role = new { type = "string", description = "Short role name or preset ('explore', 'doc-analyst', 'planner', 'executor')." },
                    task = new { type = "string", description = "Clear, self-contained task description." },
                    preset = new { type = "string", description = "Optional built-in preset ('explore' | 'doc-analyst' | 'planner' | 'executor')." },
                    modelTier = new { type = "string", description = "Optional model tier ('fast' | 'balanced' | 'strong' | 'inherit')." },
                    maxSteps = new { type = "integer", description = "Optional step cap." },
                    resumeSubagentId = new { type = "string", description = "Optional prior subagentId in the same session to resume." },
                    allowedTools = new { type = "array", items = new { type = "string" }, description = "Optional tool name whitelist." },
                    disallowedTools = new { type = "array", items = new { type = "string" }, description = "Optional tool name blacklist." },
                    allowedPaths = new { type = "array", items = new { type = "string" }, description = "Optional workspace path prefix fence." },
                    workspaceScope = new { type = "string", description = "'readonly' (default) or 'write'." },
                    expertId = new { type = "string", description = "Optional Expert preset ID." },
                    outputJsonSchema = new { type = "string", description = "Optional JSON schema for structured extraction." }
                },
                required = new[] { "role", "task" }
            }),
        CreateTool("start_background_command", "Start a long-running background PowerShell command with Job Object isolation and 128KB output ring buffer.",
            new
            {
                type = "object",
                properties = new
                {
                    command = new { type = "string", description = "PowerShell command to execute in background." },
                    readyPattern = new { type = "string", description = "Optional regex to match in output before returning." },
                    readyPort = new { type = "integer", description = "Optional localhost TCP port to probe for readiness." },
                    readyTimeoutMs = new { type = "integer", description = "Readiness wait timeout in milliseconds (default 5000)." }
                },
                required = new[] { "command" }
            }),
        CreateTool("read_background_output", "Read incremental stdout/stderr output from a background process started by start_background_command.",
            new
            {
                type = "object",
                properties = new
                {
                    processId = new { type = "string", description = "Background process ID." },
                    fromOffset = new { type = "integer", description = "Optional byte offset cursor; omit to read incrementally." }
                },
                required = new[] { "processId" }
            }),
        CreateTool("stop_background_command", "Stop a running background process tree and collect any remaining output.",
            new
            {
                type = "object",
                properties = new
                {
                    processId = new { type = "string", description = "Background process ID to stop." }
                },
                required = new[] { "processId" }
            }),
        CreateTool("save_memory", "Save a cross-session long-term memory (preference, fact, or project note).",
            new
            {
                type = "object",
                properties = new
                {
                    category = new { type = "string", description = "'preference', 'fact', or 'project'." },
                    content = new { type = "string", description = "Concise memory content to persist." }
                },
                required = new[] { "category", "content" }
            }),
        CreateTool("search_memory", "Search cross-session memories by keyword.",
            new
            {
                type = "object",
                properties = new
                {
                    query = new { type = "string", description = "Keyword to search in saved memories." }
                },
                required = new[] { "query" }
            }),
        CreateTool("search_knowledge", "Full-text search (FTS5) across indexed local knowledge base documents.",
            new
            {
                type = "object",
                properties = new
                {
                    query = new { type = "string", description = "Search query." },
                    limit = new { type = "integer", description = "Maximum hits (default 10)." }
                },
                required = new[] { "query" }
            }),
        CreateTool("load_skill", "Load a local skill's SKILL.md instructions, read bundled references/scripts, or copy a bundled template to the workspace.",
            new
            {
                type = "object",
                properties = new
                {
                    name = new { type = "string", description = "Skill name (from the available skills summary)." },
                    assetPath = new { type = "string", description = "Optional relative asset path under 'references/', 'templates/', or 'scripts/'." },
                    copyTemplateTo = new { type = "string", description = "Optional workspace destination path to losslessly copy a template from 'templates/'." }
                },
                required = new[] { "name" }
            }),
        CreateTool("lsp_diagnostics", "Query LSP compiler diagnostics (errors/warnings) for a specific workspace file (read-only; never replaces running tests or builds).",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "Relative workspace file path (directory or empty path is not allowed)." },
                    previousResultId = new { type = "string", description = "Optional previous pull-diagnostics resultId." }
                },
                required = new[] { "path" }
            }),
        CreateTool("lsp_definition", "Go to symbol definition at a 1-based line and column using workspace LSP (falls back read-only to AST/search when unavailable).",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "Relative workspace file path." },
                    line = new { type = "integer", description = "1-based line number." },
                    character = new { type = "integer", description = "1-based character/column number." }
                },
                required = new[] { "path", "line", "character" }
            }),
        CreateTool("lsp_references", "Find symbol references at a 1-based line and column using workspace LSP (falls back read-only to ripgrep/AST).",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "Relative workspace file path." },
                    line = new { type = "integer", description = "1-based line number." },
                    character = new { type = "integer", description = "1-based character/column number." },
                    includeDeclaration = new { type = "boolean", description = "Include the declaration location (default true)." }
                },
                required = new[] { "path", "line", "character" }
            }),
        CreateTool("lsp_hover", "Inspect type signature and documentation hover at a 1-based line and column via workspace LSP.",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "Relative workspace file path." },
                    line = new { type = "integer", description = "1-based line number." },
                    character = new { type = "integer", description = "1-based character/column number." }
                },
                required = new[] { "path", "line", "character" }
            }),
        CreateTool("lsp_symbols", "List document or workspace symbols via workspace LSP (falls back read-only to AST analyzer).",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "Optional workspace file path for document symbols; omit for workspace-wide query." },
                    query = new { type = "string", description = "Optional symbol name filter." }
                }
            }),
        CreateTool("lsp_rename_preview", "Preview symbol rename edits across workspace files via LSP without writing to disk (strictly read-only).",
            new
            {
                type = "object",
                properties = new
                {
                    path = new { type = "string", description = "Relative workspace file path." },
                    line = new { type = "integer", description = "1-based line number." },
                    character = new { type = "integer", description = "1-based character/column number." },
                    newName = new { type = "string", description = "Proposed new identifier name." }
                },
                required = new[] { "path", "line", "character", "newName" }
            })
    ];

    public async Task<AgentLoopResult> ExecuteAsync(
        string sessionId,
        string turnId,
        string assistantMessageId,
        string modelId,
        List<ChatCompletionMessage> conversation,
        string? workspaceRoot,
        string permissionMode,
        Action<string, object> emit,
        CancellationToken ct,
        bool persistToDb = true,
        IReadOnlySet<string>? allowedToolNames = null,
        bool allowSubagents = true,
        string workMode = WorkModes.Standard,
        string? subagentId = null,
        string? workspaceId = null,
        string? expertId = null,
        string? frozenBaselineText = null,
        string? epochId = null,
        string? promptCacheKey = null,
        int initialNonCurrentCount = 0,
        int? maxStepsOverride = null,
        TurnBudgetTracker? budgetTracker = null,
        SubagentBudgetSlice? subagentBudgetSlice = null,
        IReadOnlyList<string>? allowedPathPrefixes = null,
        TurnSecurityContext? securityContext = null,
        int modelContextWindow = 128_000,
        bool disableStopHook = false,
        IReadOnlyList<string>? initialExtraReminders = null,
        IReadOnlyList<string>? initialMessageIds = null,
        string? activePlanSummaryOverride = null,
        IReadOnlySet<string>? disallowedToolNames = null,
        bool nonInteractive = false,
        CompactionAnchor? initialCompactionAnchor = null,
        SessionToolActivationState? toolActivationState = null,
        CustomAgentBashRulesDto? bashRules = null)
    {
        var persistTraces = persistToDb || !string.IsNullOrWhiteSpace(subagentId);
        var resolvedWorkMode = WorkModes.IsValid(workMode) ? workMode : WorkModes.Standard;
        var effectiveMaxSteps = Math.Clamp(maxStepsOverride ?? budgetTracker?.MaxSteps ?? MaxLoopIterations, 1, MaxLoopIterations);
        var effectiveBudget = budgetTracker ?? (subagentBudgetSlice is null ? new TurnBudgetTracker(effectiveMaxSteps) : null);
        var turnSecurity = securityContext ?? new TurnSecurityContext();
        var activeToolActivation = toolActivationState
            ?? _sessionToolActivationProvider?.Invoke(sessionId)
            ?? new SessionToolActivationState();

        IReadOnlyList<string>? enabledMcps = null;
        var effectiveAllowedPaths = allowedPathPrefixes;
        var effectiveAllowedTools = allowedToolNames;
        var effectiveDisallowedTools = disallowedToolNames;
        var effectivePermissionMode = permissionMode;
        var effectiveBashRules = bashRules;

        if (_experts is not null && !string.IsNullOrWhiteSpace(expertId))
        {
            var customAgent = _experts.ResolveCustomAgent(expertId, workspaceRoot);
            if (customAgent is not null)
            {
                if (customAgent.EnabledMcps is { Count: > 0 })
                {
                    enabledMcps = customAgent.EnabledMcps;
                }

                if (customAgent.AllowedPaths is { Count: > 0 })
                {
                    effectiveAllowedPaths = SubagentRunner.IntersectAllowedPaths(
                        effectiveAllowedPaths,
                        customAgent.AllowedPaths,
                        workspaceRoot);
                }

                if (customAgent.AllowedTools is { Count: > 0 })
                {
                    var agentAllowed = new HashSet<string>(customAgent.AllowedTools, StringComparer.OrdinalIgnoreCase);
                    effectiveAllowedTools = effectiveAllowedTools is not null
                        ? new HashSet<string>(effectiveAllowedTools.Where(t => agentAllowed.Contains(t)), StringComparer.OrdinalIgnoreCase)
                        : agentAllowed;
                }

                if (customAgent.DisallowedTools is { Count: > 0 })
                {
                    var mergedDisallowed = effectiveDisallowedTools is not null
                        ? new HashSet<string>(effectiveDisallowedTools, StringComparer.OrdinalIgnoreCase)
                        : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var d in customAgent.DisallowedTools)
                    {
                        if (!string.IsNullOrWhiteSpace(d))
                        {
                            mergedDisallowed.Add(d);
                        }
                    }
                    effectiveDisallowedTools = mergedDisallowed;
                }

                if (string.Equals(customAgent.WorkspaceScope, "readonly", StringComparison.OrdinalIgnoreCase))
                {
                    effectivePermissionMode = PermissionGuard.MinPrivilege(effectivePermissionMode, PermissionModes.ReadOnly);
                }

                if (customAgent.MaxSteps is > 0)
                {
                    effectiveMaxSteps = Math.Min(effectiveMaxSteps, customAgent.MaxSteps.Value);
                    if (budgetTracker is null && subagentBudgetSlice is null)
                    {
                        effectiveBudget = new TurnBudgetTracker(effectiveMaxSteps);
                    }
                }

                effectiveBashRules ??= customAgent.Bash;
            }
            else
            {
                var expert = _experts.GetExpert(expertId);
                if (expert?.EnabledMcps is { Count: > 0 })
                {
                    enabledMcps = expert.EnabledMcps;
                }
            }
        }

        permissionMode = effectivePermissionMode;

        // Zone A: Build frozen tool registry once per turn; only strictly monotonic tail-append via tool_search is allowed.
        var (tools, isDeferredMcpMode) = await BuildFrozenToolRegistryAsync(
            workspaceRoot,
            effectiveAllowedTools,
            effectiveDisallowedTools,
            allowSubagents,
            enabledMcps,
            activeToolActivation,
            ct).ConfigureAwait(false);
        var modelPricingProfile = await _cloudApi.GetModelPricingAsync(modelId, ct).ConfigureAwait(false);
        var modelPricingSpec = new ModelPricingSpec(
            modelPricingProfile.InputCreditsPer1k,
            modelPricingProfile.OutputCreditsPer1k,
            modelPricingProfile.CreditMultiplier,
            modelPricingProfile.CachedInputRate,
            modelPricingProfile.CacheWriteRate,
            RoundUpToInteger: modelPricingProfile.RoundUpToInteger);
        var creditMultiplier = modelPricingSpec.CreditMultiplier;
        var providerKind = PromptAssembler.ResolveProviderKind(modelId);
        var effectiveEpochId = string.IsNullOrWhiteSpace(epochId) ? "epoch-0" : epochId.Trim();
        var effectiveCacheKey = !string.IsNullOrWhiteSpace(promptCacheKey)
            ? promptCacheKey.Trim()
            : (providerKind == CacheProviderKind.OpenAI
                ? PromptAssembler.ComputePromptCacheKey(workspaceId, sessionId, effectiveEpochId)
                : null);

        // Separate Zone A + Zone B from Zone C working messages; never leave mid-conversation role="system".
        string zoneASystem;
        string zoneBFrozenBaseline;
        List<ChatCompletionMessage> workingMessages;
        List<string> workingMessageIds;
        if (frozenBaselineText is not null)
        {
            zoneASystem = PromptAssembler.StaticSystemBlock0;
            zoneBFrozenBaseline = frozenBaselineText.Trim();
            workingMessages = new List<ChatCompletionMessage>();
            workingMessageIds = new List<string>();
            for (var i = 0; i < conversation.Count; i++)
            {
                if (!string.Equals(conversation[i].Role, "system", StringComparison.OrdinalIgnoreCase))
                {
                    workingMessages.Add(conversation[i]);
                    workingMessageIds.Add(initialMessageIds is not null && i < initialMessageIds.Count
                        ? initialMessageIds[i]
                        : $"hist_{i}");
                }
            }
        }
        else if (conversation.Count > 0 && string.Equals(conversation[0].Role, "system", StringComparison.OrdinalIgnoreCase))
        {
            zoneASystem = conversation[0].Content?.ToString() ?? PromptAssembler.StaticSystemBlock0;
            zoneBFrozenBaseline = string.Empty;
            workingMessages = new List<ChatCompletionMessage>();
            workingMessageIds = new List<string>();
            for (var i = 1; i < conversation.Count; i++)
            {
                var m = conversation[i];
                workingMessages.Add(string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase)
                    ? new ChatCompletionMessage("user", $"[Context Note]\n{m.Content}")
                    : m);
                workingMessageIds.Add(initialMessageIds is not null && i < initialMessageIds.Count
                    ? initialMessageIds[i]
                    : $"hist_{i}");
            }
        }
        else
        {
            zoneASystem = PromptAssembler.StaticSystemBlock0;
            zoneBFrozenBaseline = string.Empty;
            workingMessages = conversation.ToList();
            workingMessageIds = Enumerable.Range(0, workingMessages.Count)
                .Select(i => initialMessageIds is not null && i < initialMessageIds.Count ? initialMessageIds[i] : $"hist_{i}")
                .ToList();
        }

        if (isDeferredMcpMode && _mcp is not null &&
            !zoneBFrozenBaseline.Contains("[Deferred MCP Inventory", StringComparison.Ordinal))
        {
            var zoneBInventory = _mcp.BuildZoneBServerInventory(enabledMcps);
            if (!string.IsNullOrWhiteSpace(zoneBInventory))
            {
                zoneBFrozenBaseline = string.IsNullOrWhiteSpace(zoneBFrozenBaseline)
                    ? zoneBInventory
                    : $"{zoneBFrozenBaseline}\n\n{zoneBInventory}";
            }
        }

        var apiBaseUrl = _cloudApi.ControlHttp.BaseAddress?.ToString().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(apiBaseUrl))
        {
            apiBaseUrl = "https://work.funny.gs.cn";
        }
        try
        {
            var settings = await _cloudApi.TokenStore.LoadSettingsAsync(ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(settings?.ApiBaseUrl))
            {
                apiBaseUrl = settings.ApiBaseUrl.Trim();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Keep default base URL when local settings are unavailable in tests.
        }

        var turnState = new TurnExecutionState
        {
            BudgetTracker = effectiveBudget,
            SubagentBudgetSlice = subagentBudgetSlice,
            SecurityContext = turnSecurity,
            AllowedPathPrefixes = effectiveAllowedPaths,
            AllowedToolNames = effectiveAllowedTools,
            DisallowedToolNames = effectiveDisallowedTools,
            BashRules = effectiveBashRules,
            AllowSubagents = allowSubagents,
            NonInteractive = nonInteractive,
            ToolActivationState = activeToolActivation,
            EnabledMcps = enabledMcps,
            MutableTools = tools,
            ApiBaseUrl = apiBaseUrl
        };

        if (persistToDb)
        {
            var latestPlan = _db.GetLatestSessionPlan(sessionId);
            if (latestPlan is not null &&
                latestPlan.State is PlanStates.Executing or PlanStates.Verifying or PlanStates.AwaitingApproval)
            {
                turnState.ActivePlanId = latestPlan.Id;
                turnState.ActivePlanTitle = latestPlan.Title;
                turnState.ActivePlanState = latestPlan.State;
                turnState.ActivePlanMarkdown = latestPlan.PlanMarkdown;
                turnState.TaskGraph = latestPlan.Tasks;
                turnState.PlanSteps = latestPlan.Tasks
                    .Select(t => new PlanStepDto(t.Id, t.Title, t.Status))
                    .ToList();
            }
        }

        var existingViewMutations = persistToDb
            ? new Dictionary<string, ContextViewMutationRecord>(_db.GetContextViewMutations(sessionId, effectiveEpochId), StringComparer.Ordinal)
            : new Dictionary<string, ContextViewMutationRecord>(StringComparer.Ordinal);
        var pinnedMessageIds = persistToDb
            ? _db.GetPinnedMessageIds(sessionId)
            : new HashSet<string>(StringComparer.Ordinal);
        CompactionAnchor? currentCompactionAnchor = initialCompactionAnchor;

        string? finishReason = null;
        int totalPromptTokens = 0;
        int totalCompletionTokens = 0;
        int totalCachedTokens = 0;
        int totalCacheWriteTokens = 0;
        long totalDurationMs = 0;
        double totalCredits = 0;
        int executedSteps = 0;
        bool hasAnyTokenUsage = false;
        var currentAssistantId = assistantMessageId;

        int lastStepPromptTokens = 0;
        int lastStepCompletionTokens = 0;
        int anchoredMessageCount = 0;
        int stepsSinceLastTier0 = ContextCompactor.MinStepsBetweenTier0;
        int tier2CountInTurn = 0;

        // Weighted soft/hard tool circuit breaker + consecutive error & stall guards
        var circuitBreaker = new ToolCircuitBreaker();
        var consecutiveErrorSteps = 0;
        var consecutiveReadOnlySteps = 0;
        var forceSummaryReason = (string?)null;
        var creditFallbackAttempted = false;
        var pendingNudges = new List<string>();
        var pendingExtraReminders = initialExtraReminders is { Count: > 0 }
            ? initialExtraReminders.Where(r => !string.IsNullOrWhiteSpace(r)).ToList()
            : new List<string>();

        try
        {
        for (var step = 0; step < effectiveMaxSteps; step++)
        {
            ct.ThrowIfCancellationRequested();

            var hardBudgetAlreadyExceeded = (subagentBudgetSlice?.IsHardBudgetExceeded ?? false) ||
                                            (effectiveBudget?.IsHardBudgetExceeded ?? false);
            if (hardBudgetAlreadyExceeded)
            {
                var budgetSummaryText = LocalDegradedSummaryBuilder.Build(workingMessages, turnState.SnapshotToolExecutions());
                if (string.IsNullOrWhiteSpace(budgetSummaryText))
                {
                    budgetSummaryText = "[Budget Exceeded] Turn stopped because shared hard budget was exhausted.";
                }

                if (persistToDb)
                {
                    _db.UpdateMessageContent(currentAssistantId, budgetSummaryText);
                    _db.UpdateMessageStatus(currentAssistantId, "completed");
                }
                emit("chat.delta", new ChatDeltaEvent(sessionId, turnId, currentAssistantId, budgetSummaryText));

                var budgetSummary = BuildCombinedUsageSummary(
                    executedSteps,
                    totalPromptTokens,
                    totalCompletionTokens,
                    totalCachedTokens,
                    totalCacheWriteTokens,
                    totalDurationMs,
                    totalCredits,
                    turnState,
                    hasAnyTokenUsage,
                    out var budgetPromptTokens,
                    out var budgetCompletionTokens,
                    out var budgetAnyUsage);

                return new AgentLoopResult(
                    budgetSummaryText,
                    "budget_exceeded",
                    budgetAnyUsage ? budgetPromptTokens : null,
                    budgetAnyUsage ? budgetCompletionTokens : null,
                    turnState.PlanSteps,
                    budgetSummary,
                    turnState.ActivePlanId,
                    turnState.AwaitingPlanApproval,
                    turnState.TaskGraph,
                    workingMessages.AsReadOnly());
            }

            // 3-tier progressive context compaction (non-destructive Tier 0/1 views, PreCompact + Fork-Cache Tier 2)
            var compactionResult = await RunContextCompactionAsync(
                sessionId,
                turnId,
                modelId,
                modelContextWindow,
                effectiveEpochId,
                effectiveCacheKey,
                providerKind,
                workspaceRoot ?? string.Empty,
                permissionMode,
                resolvedWorkMode,
                zoneBFrozenBaseline,
                tools,
                workingMessages,
                workingMessageIds,
                turnState,
                existingViewMutations,
                pinnedMessageIds,
                currentCompactionAnchor,
                lastStepPromptTokens,
                lastStepCompletionTokens,
                anchoredMessageCount,
                stepsSinceLastTier0,
                tier2CountInTurn,
                forceCompact: false,
                triggerReason: "auto",
                allowLlmSummary: true,
                persistToDb: persistToDb,
                ct: ct).ConfigureAwait(false);

            int? stepCompactionTier = compactionResult.TierApplied;
            var viewMessagesForStep = compactionResult.ViewMessages;
            if (compactionResult.NewMutations.Count > 0)
            {
                foreach (var mut in compactionResult.NewMutations)
                {
                    existingViewMutations[mut.TargetMessageId] = mut;
                }
            }

            if (compactionResult.TierApplied == 0)
            {
                stepsSinceLastTier0 = 0;
            }
            else
            {
                stepsSinceLastTier0++;
            }

            if (compactionResult.TierApplied == 2 && compactionResult.WasCompacted)
            {
                if (persistToDb && compactionResult.Anchor is not null)
                {
                    (effectiveEpochId, effectiveCacheKey) = PersistMidTurnTier2Checkpoint(
                        sessionId,
                        workspaceId,
                        effectiveEpochId,
                        effectiveCacheKey,
                        providerKind,
                        zoneBFrozenBaseline,
                        workingMessages,
                        workingMessageIds,
                        compactionResult,
                        triggerReason: "auto");
                    existingViewMutations.Clear();
                }

                tier2CountInTurn++;
                currentCompactionAnchor = compactionResult.Anchor;
                workingMessages = compactionResult.ViewMessages.ToList();
                workingMessageIds = Enumerable.Range(0, workingMessages.Count)
                    .Select(idx => $"cmp_{effectiveEpochId}_{tier2CountInTurn}_{idx}")
                    .ToList();
                viewMessagesForStep = workingMessages;
                lastStepPromptTokens = 0;
                lastStepCompletionTokens = 0;
                anchoredMessageCount = 0;
            }

            string? activePlanSummary;
            List<string>? extraRemindersSnapshot;
            lock (turnState.SyncRoot)
            {
                activePlanSummary = turnState.TaskGraph is { Count: > 0 }
                    ? TaskGraphEngine.FormatZoneDSummary(turnState.TaskGraph, turnState.ActivePlanState, turnState.ActivePlanTitle)
                    : activePlanSummaryOverride;
                extraRemindersSnapshot = pendingExtraReminders.Count > 0 ? pendingExtraReminders.ToList() : null;
                if (forceSummaryReason is null)
                {
                    pendingExtraReminders.Clear();
                }
            }

            var stepMessages = PromptAssembler.AppendContextReminder(
                viewMessagesForStep,
                new ContextReminderData(
                    CurrentDate: DateOnly.FromDateTime(DateTime.Now),
                    WorkMode: resolvedWorkMode,
                    ActivePlanSteps: turnState.PlanSteps,
                    ActivePlanSummary: string.IsNullOrWhiteSpace(activePlanSummary) ? null : activePlanSummary,
                    ForceSummaryReason: forceSummaryReason,
                    Nudges: pendingNudges.Count > 0 ? pendingNudges.ToList() : null,
                    ExtraReminders: extraRemindersSnapshot));

            pendingNudges.Clear();

            var nonCurrentCount = step == 0 && initialNonCurrentCount > 0
                ? Math.Min(initialNonCurrentCount, Math.Max(0, stepMessages.Count - 1))
                : Math.Max(0, stepMessages.Count - 1);
            var stepAssembled = new AssembledPrompt(zoneASystem, zoneBFrozenBaseline, stepMessages, nonCurrentCount);

            var idempotencyKey = BuildStepIdempotencyKey(sessionId, turnId, step + 1, subagentId);
            var reqOptions = new ChatRequestOptions(
                ToolChoice: forceSummaryReason is not null ? "none" : null,
                PromptCacheKey: effectiveCacheKey,
                CacheProviderHint: providerKind,
                IdempotencyKey: idempotencyKey,
                AssembledPrompt: stepAssembled,
                WorkspaceId: workspaceId,
                SessionId: sessionId,
                EpochId: effectiveEpochId);

            var textBuffer = new StringBuilder();
            var assembledCalls = new Dictionary<int, AssembledToolCall>();
            finishReason = null;
            int? stepPromptTokens = null;
            int? stepCompletionTokens = null;
            int? stepCachedTokens = null;
            int? stepCacheWriteTokens = null;
            var stepSw = Stopwatch.StartNew();
            var lastFlushTick = Environment.TickCount64;
            var hasUnflushedText = false;

            try
            {
                IReadOnlyList<ToolDefinition>? stepToolsSnapshot;
                lock (turnState.SyncRoot)
                {
                    stepToolsSnapshot = tools is { Count: > 0 } ? tools.ToList() : null;
                }

                await foreach (var chunk in _cloudApi.StreamChatCompletionsAsync(
                    modelId,
                    stepAssembled.ToOpenAiMessages(),
                    stepToolsSnapshot,
                    reqOptions,
                    ct).ConfigureAwait(false))
                {
                    if (!string.IsNullOrEmpty(chunk.ReasoningDelta))
                    {
                        emit("chat.reasoning", new ChatReasoningDeltaEvent(sessionId, turnId, currentAssistantId, chunk.ReasoningDelta));
                    }

                    if (!string.IsNullOrEmpty(chunk.DeltaText))
                    {
                        textBuffer.Append(chunk.DeltaText);
                        hasUnflushedText = true;
                        if (persistToDb && Environment.TickCount64 - lastFlushTick >= 500)
                        {
                            _db.UpdateMessageContent(currentAssistantId, textBuffer.ToString());
                            lastFlushTick = Environment.TickCount64;
                            hasUnflushedText = false;
                        }
                        emit("chat.delta", new ChatDeltaEvent(sessionId, turnId, currentAssistantId, chunk.DeltaText));
                    }

                    if (chunk.ToolCalls is { Count: > 0 })
                    {
                        foreach (var tc in chunk.ToolCalls)
                        {
                            if (!assembledCalls.TryGetValue(tc.Index, out var entry))
                            {
                                entry = new AssembledToolCall(
                                    tc.Id ?? $"call_{Guid.NewGuid():N}",
                                    tc.Name ?? string.Empty);
                                assembledCalls[tc.Index] = entry;
                            }
                            else
                            {
                                if (!string.IsNullOrEmpty(tc.Id))
                                {
                                    entry.Id = tc.Id;
                                }
                                if (!string.IsNullOrEmpty(tc.Name))
                                {
                                    entry.Name += tc.Name;
                                }
                            }

                            if (!string.IsNullOrEmpty(tc.ArgumentsDelta))
                            {
                                entry.Arguments.Append(tc.ArgumentsDelta);
                            }
                        }
                    }

                    if (chunk.FinishReason is not null)
                    {
                        finishReason = chunk.FinishReason;
                    }
                    if (chunk.PromptTokens is not null)
                    {
                        stepPromptTokens = chunk.PromptTokens;
                    }
                    if (chunk.CompletionTokens is not null)
                    {
                        stepCompletionTokens = chunk.CompletionTokens;
                    }
                    var chunkCacheRead = chunk.CacheReadTokens ?? chunk.CachedTokens;
                    if (chunkCacheRead is not null)
                    {
                        stepCachedTokens = chunkCacheRead;
                    }
                    if (chunk.CacheWriteTokens is not null)
                    {
                        stepCacheWriteTokens = chunk.CacheWriteTokens;
                    }
                }
            }
            catch (SseStreamInterruptedException ex)
            {
                if (persistToDb)
                {
                    _db.UpdateMessageContent(currentAssistantId, textBuffer.ToString());
                    _db.UpdateMessageStatus(currentAssistantId, "aborted");
                    hasUnflushedText = false;
                }

                emit("chat.streamInterrupted", new ChatStreamInterruptedEvent(
                    sessionId,
                    turnId,
                    currentAssistantId,
                    ex.Reason,
                    textBuffer.Length,
                    CanResume: true));

                var interruptedSummary = BuildCombinedUsageSummary(
                    executedSteps,
                    totalPromptTokens,
                    totalCompletionTokens,
                    totalCachedTokens,
                    totalCacheWriteTokens,
                    totalDurationMs,
                    totalCredits,
                    turnState,
                    hasAnyTokenUsage,
                    out var intPromptTokens,
                    out var intCompletionTokens,
                    out var intAnyUsage);

                return new AgentLoopResult(
                    textBuffer.ToString(),
                    "stream_interrupted",
                    intAnyUsage ? intPromptTokens : null,
                    intAnyUsage ? intCompletionTokens : null,
                    turnState.PlanSteps,
                    interruptedSummary,
                    turnState.ActivePlanId,
                    turnState.AwaitingPlanApproval,
                    turnState.TaskGraph,
                    workingMessages.AsReadOnly());
            }
            catch (CloudApiException ex) when (
                !creditFallbackAttempted &&
                step > 0 &&
                (ex.StatusCode == System.Net.HttpStatusCode.PaymentRequired ||
                 string.Equals(ex.ErrorCode, "INSUFFICIENT_CREDITS", StringComparison.OrdinalIgnoreCase)))
            {
                // Mid-turn graceful degradation: run deterministic Tier 2 fallback (no extra LLM call)
                // and retry ONCE with tool_choice="none" while preserving frozen tools[] for prompt cache.
                creditFallbackAttempted = true;
                forceSummaryReason = "credits_low_summary";
                var recovery = await RunContextCompactionAsync(
                    sessionId,
                    turnId,
                    modelId,
                    modelContextWindow,
                    effectiveEpochId,
                    effectiveCacheKey,
                    providerKind,
                    workspaceRoot ?? string.Empty,
                    permissionMode,
                    resolvedWorkMode,
                    zoneBFrozenBaseline,
                    tools,
                    workingMessages,
                    workingMessageIds,
                    turnState,
                    existingViewMutations,
                    pinnedMessageIds,
                    currentCompactionAnchor,
                    lastStepPromptTokens,
                    lastStepCompletionTokens,
                    anchoredMessageCount,
                    stepsSinceLastTier0,
                    tier2CountInTurn,
                    forceCompact: true,
                    triggerReason: "402_recovery",
                    allowLlmSummary: false,
                    persistToDb: persistToDb,
                    ct: ct).ConfigureAwait(false);

                if (recovery.WasCompacted)
                {
                    if (persistToDb && recovery.Anchor is not null)
                    {
                        (effectiveEpochId, effectiveCacheKey) = PersistMidTurnTier2Checkpoint(
                            sessionId,
                            workspaceId,
                            effectiveEpochId,
                            effectiveCacheKey,
                            providerKind,
                            zoneBFrozenBaseline,
                            workingMessages,
                            workingMessageIds,
                            recovery,
                            triggerReason: "402_recovery");
                        existingViewMutations.Clear();
                    }

                    tier2CountInTurn++;
                    currentCompactionAnchor = recovery.Anchor;
                    workingMessages = recovery.ViewMessages.ToList();
                    workingMessageIds = Enumerable.Range(0, workingMessages.Count)
                        .Select(idx => $"cmp_{effectiveEpochId}_{tier2CountInTurn}_{idx}")
                        .ToList();
                    lastStepPromptTokens = 0;
                    lastStepCompletionTokens = 0;
                    anchoredMessageCount = 0;
                }
                else
                {
                    CompactConversationIfNeeded(workingMessages, 2_500, forceCompact: true);
                }

                pendingExtraReminders.Add(
                    "当前账号剩余积分已较低，已自动暂停继续调用工具。请立即基于前面已经读取到的所有文件与信息，为用户输出一份完整、清晰的中文总结。");
                continue;
            }
            catch (CloudApiException ex) when (
                creditFallbackAttempted &&
                (ex.StatusCode == System.Net.HttpStatusCode.PaymentRequired ||
                 string.Equals(ex.ErrorCode, "INSUFFICIENT_CREDITS", StringComparison.OrdinalIgnoreCase)))
            {
                var localSummary = LocalDegradedSummaryBuilder.Build(workingMessages, turnState.SnapshotToolExecutions());
                if (persistToDb)
                {
                    _db.UpdateMessageContent(currentAssistantId, localSummary);
                    _db.UpdateMessageStatus(currentAssistantId, "completed");
                    hasUnflushedText = false;
                }
                emit("chat.delta", new ChatDeltaEvent(sessionId, turnId, currentAssistantId, localSummary));
                var degradedSummary = BuildCombinedUsageSummary(
                    executedSteps,
                    totalPromptTokens,
                    totalCompletionTokens,
                    totalCachedTokens,
                    totalCacheWriteTokens,
                    totalDurationMs,
                    totalCredits,
                    turnState,
                    hasAnyTokenUsage,
                    out var degradedPromptTokens,
                    out var degradedCompletionTokens,
                    out var degradedAnyUsage);

                return new AgentLoopResult(
                    localSummary,
                    "credits_exhausted_local_summary",
                    degradedAnyUsage ? degradedPromptTokens : null,
                    degradedAnyUsage ? degradedCompletionTokens : null,
                    turnState.PlanSteps,
                    degradedSummary,
                    turnState.ActivePlanId,
                    turnState.AwaitingPlanApproval,
                    turnState.TaskGraph,
                    workingMessages.AsReadOnly());
            }
            catch (OperationCanceledException)
            {
                if (persistToDb)
                {
                    if (hasUnflushedText)
                    {
                        _db.UpdateMessageContent(currentAssistantId, textBuffer.ToString());
                        hasUnflushedText = false;
                    }
                    _db.UpdateMessageStatus(currentAssistantId, "aborted");
                }
                throw;
            }
            catch
            {
                if (persistToDb)
                {
                    _db.UpdateMessageStatus(currentAssistantId, "error");
                }
                throw;
            }
            finally
            {
                if (persistToDb && hasUnflushedText)
                {
                    _db.UpdateMessageContent(currentAssistantId, textBuffer.ToString());
                }
            }

            stepSw.Stop();
            var stepDurationMs = Math.Max(1, stepSw.ElapsedMilliseconds);
            var pt = stepPromptTokens ?? 0;
            var ctTokens = stepCompletionTokens ?? 0;
            var cached = stepCachedTokens ?? 0;
            var cacheWrite = stepCacheWriteTokens ?? 0;
            if (stepPromptTokens.HasValue || stepCompletionTokens.HasValue)
            {
                hasAnyTokenUsage = true;
                lastStepPromptTokens = pt;
                lastStepCompletionTokens = ctTokens;
                anchoredMessageCount = workingMessages.Count;
            }

            var tokPerSec = ctTokens > 0 ? Math.Round(ctTokens / (stepDurationMs / 1000.0), 2) : 0;
            var stepCredits = subagentBudgetSlice is not null
                ? subagentBudgetSlice.RecordStep(pt, ctTokens, cached, creditMultiplier, cacheWrite, stepDurationMs, modelPricingSpec).StepCredits
                : (effectiveBudget is not null
                    ? effectiveBudget.RecordStep(pt, ctTokens, cached, creditMultiplier, cacheWrite, stepDurationMs, subagentId, modelPricingSpec).StepCredits
                    : TurnBudgetTracker.ComputeStepCredits(pt, ctTokens, cached, modelPricingSpec, cacheWrite));
            var stepToolNames = assembledCalls.OrderBy(kv => kv.Key).Select(kv => kv.Value.Name).ToList();

            executedSteps++;
            totalPromptTokens += pt;
            totalCompletionTokens += ctTokens;
            totalCachedTokens += cached;
            totalCacheWriteTokens += cacheWrite;
            totalDurationMs += stepDurationMs;
            totalCredits = Math.Round(totalCredits + stepCredits, 4);

            var stepUsageLog = new TurnUsageLogDto(
                Guid.NewGuid().ToString("N"),
                sessionId,
                turnId,
                currentAssistantId,
                step + 1,
                modelId,
                pt,
                ctTokens,
                cached,
                stepDurationMs,
                tokPerSec,
                stepCredits,
                stepToolNames,
                DateTimeOffset.UtcNow,
                subagentId,
                CacheWriteTokens: cacheWrite,
                CompactionTierApplied: stepCompactionTier);

            if (persistTraces)
            {
                _db.InsertTurnUsageLog(stepUsageLog);
            }
            emit("chat.stepUsage", stepUsageLog);

            if (assembledCalls.Count == 0 || forceSummaryReason is not null)
            {
                var finalContent = textBuffer.ToString();

                // T2-01: Fire Stop delivery verification hook when model attempts normal completion
                if (assembledCalls.Count == 0 &&
                    forceSummaryReason is null &&
                    !disableStopHook &&
                    subagentId is null &&
                    _hookEngine is not null)
                {
                    var stopHookResult = await _hookEngine.ExecuteAsync(new HookContext
                    {
                        SessionId = sessionId,
                        TurnId = turnId,
                        Event = HookEvent.Stop,
                        WorkspaceRoot = workspaceRoot ?? string.Empty,
                        PermissionMode = permissionMode,
                        WorkMode = resolvedWorkMode,
                        ActivePlanSteps = resolvedWorkMode == WorkModes.Plan || turnState.ActivePlanState == PlanStates.AwaitingApproval
                            ? null
                            : turnState.PlanSteps,
                        TouchedFiles = turnState.SnapshotTouchedFilePaths(),
                        EditedCsFiles = turnState.SnapshotEditedCsFiles(),
                        HasPassingBuildOrTestSinceLastEdit = turnState.HasPassingBuildOrTestSinceLastEdit,
                        UnresolvedOfficeDiagnostics = turnState.SnapshotUnresolvedOfficeDiagnostics(),
                        LoadedSkills = turnState.SnapshotLoadedSkills()
                    }, ct).ConfigureAwait(false);

                    if (stopHookResult.IsBlocked)
                    {
                        if (!string.IsNullOrWhiteSpace(finalContent))
                        {
                            workingMessages.Add(new ChatCompletionMessage("assistant", finalContent));
                            workingMessageIds.Add(currentAssistantId);
                        }

                        var blockNotice = $"[Stop Hook Gate] {stopHookResult.BlockReason ?? "Delivery verification failed."}";
                        var reminderMsg = new ChatCompletionMessage("user", blockNotice);
                        workingMessages.Add(reminderMsg);
                        var reminderId = Guid.NewGuid().ToString("N");
                        workingMessageIds.Add(reminderId);
                        if (persistToDb)
                        {
                            _db.UpdateMessageContent(currentAssistantId, finalContent);
                            _db.UpdateMessageStatus(currentAssistantId, "completed");
                        }
                        pendingExtraReminders.Add(blockNotice);

                        currentAssistantId = Guid.NewGuid().ToString("N");
                        if (persistToDb)
                        {
                            _db.InsertMessage(
                                sessionId,
                                new ChatMessageDto(currentAssistantId, "assistant", string.Empty, DateTimeOffset.UtcNow, modelId, true),
                                effectiveEpochId,
                                status: "streaming");
                        }
                        continue;
                    }
                }

                if (string.Equals(finishReason, "length", StringComparison.OrdinalIgnoreCase) &&
                    forceSummaryReason is null &&
                    subagentId is null)
                {
                    const string truncationNotice = "\n\n> ⚠️ 本轮输出已达到单次最大长度上限，内容可能未显示完整；回复「继续」可接着输出。";
                    finalContent += truncationNotice;
                    emit("chat.delta", new ChatDeltaEvent(sessionId, turnId, currentAssistantId, truncationNotice));
                }

                if (persistToDb)
                {
                    _db.UpdateMessageContent(currentAssistantId, finalContent);
                    _db.UpdateMessageStatus(currentAssistantId, "completed");
                }
                var summary = BuildCombinedUsageSummary(
                    executedSteps,
                    totalPromptTokens,
                    totalCompletionTokens,
                    totalCachedTokens,
                    totalCacheWriteTokens,
                    totalDurationMs,
                    totalCredits,
                    turnState,
                    hasAnyTokenUsage,
                    out var combinedPromptTokens,
                    out var combinedCompletionTokens,
                    out var anyUsage);

                return new AgentLoopResult(
                    finalContent,
                    forceSummaryReason ?? finishReason ?? "stop",
                    anyUsage ? combinedPromptTokens : null,
                    anyUsage ? combinedCompletionTokens : null,
                    turnState.PlanSteps,
                    summary,
                    turnState.ActivePlanId,
                    turnState.AwaitingPlanApproval,
                    turnState.TaskGraph,
                    workingMessages.AsReadOnly());
            }

            var toolPayloads = assembledCalls
                .OrderBy(kv => kv.Key)
                .Select(kv => new ChatToolCallPayload(
                    kv.Value.Id,
                    "function",
                    new ChatToolCallFunction(kv.Value.Name, kv.Value.Arguments.Length == 0 ? "{}" : kv.Value.Arguments.ToString())))
                .ToList();

            var toolCallsJson = JsonSerializer.Serialize(toolPayloads, RpcJsonOptions.Default);
            if (persistToDb)
            {
                _db.UpdateMessageContent(currentAssistantId, textBuffer.ToString(), toolCallsJson);
                _db.UpdateMessageStatus(currentAssistantId, "completed");
            }
            workingMessages.Add(new ChatCompletionMessage("assistant", textBuffer.Length == 0 ? null : textBuffer.ToString(), ToolCalls: toolPayloads));
            workingMessageIds.Add(currentAssistantId);

            // Pre-check ToolCircuitBreaker before executing tools (identical fingerprint blocked on 2nd call)
            var preChecks = new CircuitBreakerCheckResult[toolPayloads.Count];
            var doomLoopTripped = false;
            var errorBreakerTripped = false;
            var executableIndices = new List<int>(toolPayloads.Count);
            for (var i = 0; i < toolPayloads.Count; i++)
            {
                var check = circuitBreaker.ShouldBlockBeforeExecution(toolPayloads[i].Function.Name, toolPayloads[i].Function.Arguments);
                preChecks[i] = check;
                if (check.Blocked)
                {
                    if (string.Equals(check.Reason, "doom_loop", StringComparison.Ordinal))
                    {
                        doomLoopTripped = true;
                    }
                    else
                    {
                        errorBreakerTripped = true;
                    }
                }
                else
                {
                    executableIndices.Add(i);
                }
            }

            var outputs = new ToolSingleExecutionResult[toolPayloads.Count];
            for (var i = 0; i < toolPayloads.Count; i++)
            {
                if (preChecks[i].Blocked)
                {
                    outputs[i] = new ToolSingleExecutionResult(
                        preChecks[i].Message ?? $"[CIRCUIT BREAKER] Call to '{toolPayloads[i].Function.Name}' blocked.",
                        IsError: true,
                        Retryable: false,
                        PreBlocked: true);
                }
            }

            if (executableIndices.Count > 1 && executableIndices.All(idx => IsCallSafeForParallelExecution(toolPayloads[idx])))
            {
                var parallelTasks = executableIndices.Select(async idx => (
                    Index: idx,
                    Result: await ExecuteSingleToolAsync(
                        sessionId,
                        turnId,
                        toolPayloads[idx],
                        modelId,
                        workspaceRoot ?? string.Empty,
                        workspaceId,
                        permissionMode,
                        resolvedWorkMode,
                        emit,
                        persistTraces,
                        subagentId,
                        turnState,
                        pendingExtraReminders,
                        ct).ConfigureAwait(false)));
                var completed = await Task.WhenAll(parallelTasks).ConfigureAwait(false);
                foreach (var item in completed)
                {
                    outputs[item.Index] = item.Result;
                }
            }
            else
            {
                foreach (var idx in executableIndices)
                {
                    ct.ThrowIfCancellationRequested();
                    outputs[idx] = await ExecuteSingleToolAsync(
                        sessionId,
                        turnId,
                        toolPayloads[idx],
                        modelId,
                        workspaceRoot ?? string.Empty,
                        workspaceId,
                        permissionMode,
                        resolvedWorkMode,
                        emit,
                        persistTraces,
                        subagentId,
                        turnState,
                        pendingExtraReminders,
                        ct).ConfigureAwait(false);
                }
            }

            var allFailedThisStep = outputs.Length > 0 && outputs.All(o => o.IsError);
            var hadHardFailureThisStep = false;

            for (var i = 0; i < toolPayloads.Count; i++)
            {
                var call = toolPayloads[i];
                var res = outputs[i];

                if (!res.PreBlocked)
                {
                    var rec = circuitBreaker.RecordResult(call.Function.Name, call.Function.Arguments, res.IsError, res.Retryable, res.ErrorCode);
                    if (rec.Tripped)
                    {
                        errorBreakerTripped = true;
                    }
                    if (res.IsError && rec.AppliedWeight >= ToolCircuitBreaker.HardErrorWeight)
                    {
                        hadHardFailureThisStep = true;
                    }
                }
                else
                {
                    hadHardFailureThisStep = true;
                }

                var spillResult = _spillManager.Process(
                    sessionId,
                    call.Id,
                    call.Function.Name,
                    res.Output,
                    res.ReadStartLine,
                    res.ReadLineCount,
                    res.ReadTotalLines);
                var toolOutput = spillResult.InlineOutput;
                var toolMsgId = Guid.NewGuid().ToString("N");

                if (persistToDb)
                {
                    var toolMsg = new ChatMessageDto(
                        toolMsgId,
                        "tool",
                        toolOutput,
                        DateTimeOffset.UtcNow,
                        modelId,
                        false,
                        call.Id);
                    _db.InsertMessage(
                        sessionId,
                        toolMsg,
                        effectiveEpochId,
                        status: "completed",
                        estimatedTokens: ContextCompactor.EstimateTokensForText(toolOutput),
                        spillFilePath: spillResult.SpillFilePath);
                }
                workingMessages.Add(new ChatCompletionMessage("tool", toolOutput, ToolCallId: call.Id));
                workingMessageIds.Add(toolMsgId);
                turnState.MessageMetadataById[toolMsgId] = new ContextMessageMetadata(
                    MessageId: toolMsgId,
                    ToolName: call.Function.Name,
                    TargetPath: res.TargetPath,
                    SpillFilePath: spillResult.SpillFilePath,
                    IsError: res.IsError,
                    IsErrorResolved: !res.IsError);
            }

            consecutiveErrorSteps = allFailedThisStep && hadHardFailureThisStep
                ? consecutiveErrorSteps + 1
                : (allFailedThisStep ? consecutiveErrorSteps : 0);

            // Evaluate circuit breakers, budget soft convergence, & stall guard via Zone D <context_reminder>
            if (doomLoopTripped)
            {
                forceSummaryReason = "doom_loop_stopped";
                pendingExtraReminders.Add(
                    "Tool execution was halted because you repeated the exact same tool call. Do not call any tools. Concisely summarize what you found and what blocked progress.");
            }
            else if (errorBreakerTripped || consecutiveErrorSteps >= MaxConsecutiveErrorSteps)
            {
                forceSummaryReason = "error_circuit_breaker";
                pendingExtraReminders.Add(
                    "Tool execution was halted because tools failed repeatedly. Do not call any tools. Clearly explain the errors encountered and suggest next steps to the user.");
            }
            else if (subagentBudgetSlice?.ShouldSoftConverge == true || effectiveBudget?.ShouldSoftConverge == true)
            {
                forceSummaryReason = "budget_soft_converge";
                pendingExtraReminders.Add(
                    "已达到本轮步数或积分预算软收敛阈值（85%），请立即停止调用工具并总结当前阶段成果。");
            }
            else if (turnState.AwaitingPlanApproval)
            {
                forceSummaryReason = "plan_awaiting_approval";
                pendingExtraReminders.Add(
                    "已通过 exit_plan_mode 提交计划并保存至 .workfunny/plans/，请直接向用户简要说明方案等待审批。");
            }
            else if (toolPayloads.All(IsCallSafeForParallelExecution))
            {
                consecutiveReadOnlySteps++;
                if (consecutiveReadOnlySteps == ReadOnlyStallNudgeSteps)
                {
                    pendingNudges.Add(
                        $"You have executed {ReadOnlyStallNudgeSteps} consecutive read-only steps without making edits or concluding. Synthesize your findings or proceed to concrete action now.");
                }
            }
            else
            {
                consecutiveReadOnlySteps = 0;
            }

            currentAssistantId = Guid.NewGuid().ToString("N");
            if (persistToDb)
            {
                _db.InsertMessage(
                    sessionId,
                    new ChatMessageDto(currentAssistantId, "assistant", string.Empty, DateTimeOffset.UtcNow, modelId, true),
                    effectiveEpochId,
                    status: "streaming");
            }
        }

        var finalSummary = BuildCombinedUsageSummary(
            executedSteps,
            totalPromptTokens,
            totalCompletionTokens,
            totalCachedTokens,
            totalCacheWriteTokens,
            totalDurationMs,
            totalCredits,
            turnState,
            hasAnyTokenUsage,
            out var maxIterPromptTokens,
            out var maxIterCompletionTokens,
            out var maxIterAnyUsage);

        return new AgentLoopResult(
            "[Max tool iterations reached]",
            "length",
            maxIterAnyUsage ? maxIterPromptTokens : null,
            maxIterAnyUsage ? maxIterCompletionTokens : null,
            turnState.PlanSteps,
            finalSummary,
            turnState.ActivePlanId,
            turnState.AwaitingPlanApproval,
            turnState.TaskGraph,
            workingMessages.AsReadOnly());
        }
        finally
        {
            _hookEngine?.ResetTurnState(turnId);
        }
    }

    private static TurnUsageSummaryDto BuildCombinedUsageSummary(
        int mainSteps,
        int mainPromptTokens,
        int mainCompletionTokens,
        int mainCachedTokens,
        int mainCacheWriteTokens,
        long mainDurationMs,
        double mainCredits,
        TurnExecutionState turnState,
        bool mainHasUsage,
        out int combinedPromptTokens,
        out int combinedCompletionTokens,
        out bool anyUsage)
    {
        var subUsages = turnState.SnapshotSubagentUsages();
        combinedPromptTokens = mainPromptTokens + subUsages.Sum(u => u.PromptTokens);
        combinedCompletionTokens = mainCompletionTokens + subUsages.Sum(u => u.CompletionTokens);
        var combinedCachedTokens = mainCachedTokens + subUsages.Sum(u => u.CachedTokens);
        var combinedCacheWriteTokens = mainCacheWriteTokens + subUsages.Sum(u => u.CacheWriteTokens);
        var combinedSteps = mainSteps + subUsages.Sum(u => u.StepCount);
        var combinedCredits = Math.Round(mainCredits + subUsages.Sum(u => u.EstimatedCredits), 4);
        anyUsage = mainHasUsage || subUsages.Any(u => u.PromptTokens > 0 || u.CompletionTokens > 0);

        return new TurnUsageSummaryDto(
            combinedSteps,
            combinedPromptTokens,
            combinedCompletionTokens,
            combinedCachedTokens,
            mainDurationMs,
            combinedCredits,
            combinedCacheWriteTokens);
    }

    internal static double EstimateStepCredits(int promptTokens, int completionTokens, int cachedTokens, double creditMultiplier = 1.0)
    {
        if (promptTokens <= 0 && completionTokens <= 0)
        {
            return 0;
        }
        var uncachedPrompt = Math.Max(0, promptTokens - cachedTokens);
        var multiplier = creditMultiplier > 0 ? creditMultiplier : 1.0;
        var credits = ((uncachedPrompt * 0.5 + cachedTokens * 0.1 + completionTokens * 1.5) / 1000.0) * multiplier;
        return Math.Round(Math.Max(0.01, credits), 4);
    }

    internal static string BuildToolFingerprint(string toolName, string? argsJson)
        => ToolCircuitBreaker.BuildFingerprint(toolName, argsJson);

    internal static bool CompactConversationIfNeeded(
        List<ChatCompletionMessage> conversation,
        int charThreshold = DefaultCompactionCharThreshold,
        bool forceCompact = false)
    {
        if (!forceCompact && conversation.Count <= 8)
        {
            return false;
        }

        if (!forceCompact && EstimateConversationChars(conversation) <= charThreshold)
        {
            return false;
        }

        if (conversation.Count < 2)
        {
            return false;
        }

        // Preserve leading system message (if caller passed one) and recent tail messages.
        var startIdx = string.Equals(conversation[0].Role, "system", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        var keepTail = forceCompact
            ? Math.Min(2, Math.Max(0, conversation.Count - startIdx - 1))
            : Math.Min(6, conversation.Count - startIdx);
        var cutIdx = conversation.Count - keepTail;

        // Avoid splitting an assistant tool_calls message from its tool responses.
        while (cutIdx > startIdx && string.Equals(conversation[cutIdx].Role, "tool", StringComparison.OrdinalIgnoreCase))
        {
            cutIdx--;
        }

        var minCompactable = forceCompact ? 1 : 2;
        if (cutIdx - startIdx < minCompactable)
        {
            return false;
        }

        var compactedCount = cutIdx - startIdx;
        var sb = new StringBuilder();
        sb.AppendLine($"[Earlier context compacted ({compactedCount} messages)]:");
        for (var i = startIdx; i < cutIdx; i++)
        {
            var msg = conversation[i];
            var text = msg.Content?.ToString() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }
            var snippet = text.Length > 180 ? $"{text[..180]}..." : text;
            sb.AppendLine($"- {msg.Role}: {snippet.ReplaceLineEndings(" ")}");
        }

        conversation.RemoveRange(startIdx, compactedCount);
        // Zone C compaction boundary pair (user summary + assistant ack), never a mid-conversation role="system".
        conversation.Insert(startIdx, new ChatCompletionMessage("user", sb.ToString().TrimEnd()));
        conversation.Insert(startIdx + 1, new ChatCompletionMessage("assistant", "已确认阶段上下文摘要，将继续按当前进度执行。"));
        return true;
    }

    private static int EstimateConversationChars(IReadOnlyList<ChatCompletionMessage> conversation)
    {
        var total = 0;
        foreach (var msg in conversation)
        {
            if (msg.Content is string s)
            {
                total += s.Length;
            }
            else if (msg.Content is not null)
            {
                total += 512;
            }
        }
        return total;
    }

    private async Task<ContextCompactionResult> RunContextCompactionAsync(
        string sessionId,
        string turnId,
        string modelId,
        int modelContextWindow,
        string epochId,
        string? cacheKey,
        CacheProviderKind providerKind,
        string workspaceRoot,
        string permissionMode,
        string workMode,
        string zoneBFrozenBaseline,
        IReadOnlyList<ToolDefinition>? frozenTools,
        IReadOnlyList<ChatCompletionMessage> workingMessages,
        IReadOnlyList<string> workingMessageIds,
        TurnExecutionState turnState,
        IReadOnlyDictionary<string, ContextViewMutationRecord> existingViewMutations,
        IReadOnlySet<string> pinnedMessageIds,
        CompactionAnchor? currentAnchor,
        int lastStepPromptTokens,
        int lastStepCompletionTokens,
        int anchoredMessageCount,
        int stepsSinceLastTier0,
        int tier2CountInTurn,
        bool forceCompact,
        string triggerReason,
        bool allowLlmSummary,
        bool persistToDb,
        CancellationToken ct)
    {
        var unresolvedErrorIds = turnState.MessageMetadataById
            .Where(kv => kv.Value.IsError && !kv.Value.IsErrorResolved)
            .Select(kv => kv.Key)
            .ToHashSet(StringComparer.Ordinal);

        var preCompactZoneDRules = WorkspaceRuleLoader.FormatForZoneD(turnState.LoadedSubdirRules);
        var preCompactInput = turnState.BuildPreCompactInput(
            string.IsNullOrWhiteSpace(preCompactZoneDRules) ? Array.Empty<string>() : [preCompactZoneDRules]);

        IReadOnlyList<PreCompactAnchor>? preCompactAnchors = null;
        var combinedSystemPrefix = string.IsNullOrWhiteSpace(zoneBFrozenBaseline)
            ? PromptAssembler.StaticSystemBlock0
            : $"{PromptAssembler.StaticSystemBlock0}\n\n{zoneBFrozenBaseline.Trim()}";
        var preWatermark = ContextCompactor.EstimateWatermark(new TokenWatermarkInput(
            modelContextWindow,
            workingMessages,
            lastStepPromptTokens,
            lastStepCompletionTokens,
            anchoredMessageCount,
            combinedSystemPrefix));

        if (_hookEngine is not null &&
            tier2CountInTurn < ContextCompactor.MaxTier2PerTurn &&
            (forceCompact || preWatermark.RecommendedTier == 2))
        {
            var hookResult = await _hookEngine.ExecuteAsync(new HookContext
            {
                SessionId = sessionId,
                TurnId = turnId,
                Event = HookEvent.PreCompact,
                WorkspaceRoot = workspaceRoot,
                PermissionMode = permissionMode,
                WorkMode = workMode,
                TouchedFiles = turnState.SnapshotTouchedFilePaths(),
                ActivePlanSteps = turnState.PlanSteps,
                LoadedSkills = turnState.SnapshotLoadedSkills(),
                OfficeRevisionLedger = turnState.SnapshotOfficeRevisionLedger(),
                Metadata = new Dictionary<string, object?>
                {
                    ["triggerReason"] = triggerReason
                }
            }, ct).ConfigureAwait(false);

            if (hookResult.IsBlocked)
            {
                return new ContextCompactionResult(
                    TierApplied: null,
                    Mode: "precompact_hook_blocked",
                    WasCompacted: false,
                    WasBlockedByLoopGuard: false,
                    WatermarkBefore: preWatermark,
                    AfterEstimatedTokens: preWatermark.EstimatedTokens,
                    SavedTokens: 0,
                    ViewMessages: workingMessages,
                    NewMutations: Array.Empty<ContextViewMutationRecord>(),
                    SkipReason: hookResult.BlockReason ?? "PreCompact hook blocked compaction.");
            }

            if (hookResult.PreCompactAnchors is { Count: > 0 })
            {
                preCompactAnchors = hookResult.PreCompactAnchors;
                preCompactInput = preCompactInput with { PreCompactAnchors = preCompactAnchors };
            }
        }

        Func<CompactionLlmRequest, CancellationToken, Task<CompactionLlmResult>>? llmCall = null;
        if (allowLlmSummary)
        {
            llmCall = async (req, token) =>
            {
                try
                {
                    var reqOptions = new ChatRequestOptions(
                        ToolChoice: req.ToolChoice,
                        PromptCacheKey: cacheKey,
                        CacheProviderHint: providerKind,
                        IdempotencyKey: BuildStepIdempotencyKey(sessionId, turnId, 900 + tier2CountInTurn, "compact"),
                        AssembledPrompt: req.Prompt,
                        SessionId: sessionId,
                        EpochId: epochId);

                    var sb = new StringBuilder();
                    await foreach (var chunk in _cloudApi.StreamChatCompletionsAsync(
                        modelId,
                        req.Prompt.ToOpenAiMessages(),
                        req.FrozenTools,
                        reqOptions,
                        token).ConfigureAwait(false))
                    {
                        if (!string.IsNullOrEmpty(chunk.DeltaText))
                        {
                            sb.Append(chunk.DeltaText);
                        }
                    }

                    var summary = sb.ToString().Trim();
                    return string.IsNullOrWhiteSpace(summary)
                        ? new CompactionLlmResult(false, null, ErrorMessage: "Empty compaction summary returned by model.")
                        : new CompactionLlmResult(true, summary);
                }
                catch (CloudApiException cex)
                {
                    return new CompactionLlmResult(false, null, (int)cex.StatusCode, cex.Message);
                }
                catch (Exception ex)
                {
                    return new CompactionLlmResult(false, null, ErrorMessage: ex.Message);
                }
            };
        }

        var result = await _compactor.CompactAsync(
            new ContextCompactionRequest(
                SessionId: sessionId,
                EpochId: epochId,
                ModelContextWindow: modelContextWindow,
                Messages: workingMessages,
                MessageIds: workingMessageIds,
                MetadataById: turnState.MessageMetadataById,
                PinnedMessageIds: pinnedMessageIds,
                UnresolvedErrorMessageIds: unresolvedErrorIds,
                ExistingMutations: existingViewMutations,
                LastStepPromptTokens: lastStepPromptTokens,
                LastStepCompletionTokens: lastStepCompletionTokens,
                AnchoredMessageCount: anchoredMessageCount,
                StepsSinceLastTier0: stepsSinceLastTier0,
                Tier2CountInCurrentTurn: tier2CountInTurn,
                ForceCompact: forceCompact,
                TriggerReason: triggerReason,
                FrozenBaselineText: zoneBFrozenBaseline,
                ExistingCompactionAnchor: currentAnchor,
                FrozenTools: frozenTools,
                PreCompactInput: preCompactInput,
                CompactionLlmCall: llmCall,
                PreCompactAnchors: preCompactAnchors),
            ct).ConfigureAwait(false);

        if (persistToDb && result.NewMutations.Count > 0)
        {
            _db.UpsertContextViewMutations(sessionId, epochId, result.NewMutations);
        }

        if (persistToDb && result.TierApplied == 2 && result.WasCompacted && !string.IsNullOrWhiteSpace(result.PreservedStateJson))
        {
            _db.UpdateSessionActivePlanAndWorkingState(sessionId, workingStateJson: result.PreservedStateJson);
        }

        return result;
    }

    private (string EpochId, string? CacheKey) PersistMidTurnTier2Checkpoint(
        string sessionId,
        string? workspaceId,
        string currentEpochId,
        string? currentCacheKey,
        CacheProviderKind providerKind,
        string zoneBFrozenBaseline,
        IReadOnlyList<ChatCompletionMessage> preCompactionMessages,
        IReadOnlyList<string> preCompactionMessageIds,
        ContextCompactionResult result,
        string triggerReason)
    {
        if (_db.GetSession(sessionId) is null || result.Anchor is null)
        {
            return (currentEpochId, currentCacheKey);
        }

        var bodyStartIndex = preCompactionMessages.Count >= 2 &&
                             string.Equals(preCompactionMessages[0].Role, "user", StringComparison.OrdinalIgnoreCase) &&
                             (preCompactionMessages[0].Content?.ToString() ?? string.Empty).StartsWith("[Compaction Summary]", StringComparison.Ordinal) &&
                             string.Equals(preCompactionMessages[1].Role, "assistant", StringComparison.OrdinalIgnoreCase)
            ? 2
            : 0;

        var lastTurnStartIdx = -1;
        for (var i = preCompactionMessages.Count - 1; i >= bodyStartIndex; i--)
        {
            if (string.Equals(preCompactionMessages[i].Role, "user", StringComparison.OrdinalIgnoreCase))
            {
                lastTurnStartIdx = i;
                break;
            }
        }

        string? upToMessageId = null;
        if (lastTurnStartIdx > bodyStartIndex)
        {
            for (var i = lastTurnStartIdx - 1; i >= bodyStartIndex && i < preCompactionMessageIds.Count; i--)
            {
                var candidateId = preCompactionMessageIds[i];
                if (!string.IsNullOrWhiteSpace(candidateId) &&
                    !candidateId.StartsWith("cmp_", StringComparison.Ordinal) &&
                    !candidateId.StartsWith("hist_", StringComparison.Ordinal) &&
                    !candidateId.StartsWith("t1_folded_", StringComparison.Ordinal))
                {
                    upToMessageId = candidateId;
                    break;
                }
            }
        }

        upToMessageId ??= _db.GetLatestCompactionCheckpoint(sessionId)?.UpToMessageId;

        var newEpochId = $"ep_{Guid.NewGuid():N}"[..16];
        var newCacheKey = PromptAssembler.ComputePromptCacheKey(workspaceId, sessionId, newEpochId);
        var baselineHash = _db.GetSessionEpochBaseline(sessionId)?.FrozenBaselineHash
                           ?? CanonicalJsonSerializer.ComputeSha256HexFromText(zoneBFrozenBaseline);
        _db.SaveSessionEpochBaseline(
            sessionId,
            newEpochId,
            newCacheKey,
            baselineHash,
            zoneBFrozenBaseline,
            upToMessageId: upToMessageId,
            parentEpochId: currentEpochId,
            triggerReason: triggerReason,
            mode: result.Mode,
            summaryMarkdown: result.Anchor.SummaryMarkdown,
            preservedStateJson: result.PreservedStateJson ?? "{}",
            beforeTokens: result.WatermarkBefore.EstimatedTokens,
            afterTokens: result.AfterEstimatedTokens);

        var nextCacheKey = currentCacheKey is not null || providerKind == CacheProviderKind.OpenAI
            ? newCacheKey
            : null;
        return (newEpochId, nextCacheKey);
    }

    internal async Task<IReadOnlyList<ToolDefinition>?> BuildFrozenToolRegistryForSessionAsync(
        string? workspaceRoot,
        string? expertId,
        CancellationToken ct = default,
        SessionToolActivationState? activationState = null)
    {
        IReadOnlyList<string>? enabledMcps = null;
        if (_experts is not null && !string.IsNullOrWhiteSpace(expertId))
        {
            var expert = _experts.GetExpert(expertId);
            if (expert?.EnabledMcps is { Count: > 0 })
            {
                enabledMcps = expert.EnabledMcps;
            }
        }

        var (tools, _) = await BuildFrozenToolRegistryAsync(
            workspaceRoot,
            allowedToolNames: null,
            disallowedToolNames: null,
            allowSubagents: true,
            enabledMcps: enabledMcps,
            activationState: activationState ?? new SessionToolActivationState(),
            ct: ct).ConfigureAwait(false);
        return tools?.ToList();
    }

    private async Task<(List<ToolDefinition>? Tools, bool IsDeferredMode)> BuildFrozenToolRegistryAsync(
        string? workspaceRoot,
        IReadOnlySet<string>? allowedToolNames,
        IReadOnlySet<string>? disallowedToolNames,
        bool allowSubagents,
        IReadOnlyList<string>? enabledMcps,
        SessionToolActivationState activationState,
        CancellationToken ct)
    {
        var baseTools = new List<ToolDefinition>();
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            baseTools.AddRange(BuiltInTools);
        }
        else
        {
            baseTools.AddRange(BuiltInTools.Where(t => t.Function.Name is
                "spawn_subagent" or "save_memory" or "search_memory" or
                "office_read" or "office_write" or "office_update_excel" or "office_update_docx" or "office_update_pptx" or "ocr_recognize" or
                "web_fetch" or "web_search" or "browser_navigate" or "browser_snapshot" or
                "browser_act" or "browser_fill_form" or "browser_extract" or "browser_screenshot" or
                "browser_handoff" or "desktop_screenshot" or "desktop_window" or
                "desktop_mouse" or "desktop_keyboard" or "ask_user_question" or "tool_search" or
                "update_plan" or "exit_plan_mode" or "load_skill" or "render_a2ui"));
        }

        if (!allowSubagents || _subagents is null)
        {
            baseTools.RemoveAll(t => t.Function.Name == "spawn_subagent");
        }

        if (allowedToolNames is { Count: > 0 })
        {
            baseTools.RemoveAll(t => !allowedToolNames.Contains(t.Function.Name));
        }

        if (disallowedToolNames is { Count: > 0 })
        {
            baseTools.RemoveAll(t => disallowedToolNames.Contains(t.Function.Name));
        }

        var isDeferredMode = _mcp is not null && _mcp.ShouldUseDeferredMode(enabledMcps);
        if (_mcp is null)
        {
            var frozenNoMcp = PromptAssembler.BuildFrozenTools(baseTools, null);
            return (frozenNoMcp.Count == 0 ? null : frozenNoMcp.ToList(), false);
        }

        if (isDeferredMode)
        {
            var frozenBase = PromptAssembler.BuildFrozenTools(baseTools, null).ToList();
            var activatedSet = activationState.ActivatedDeferredTools;
            if (activatedSet.Count > 0)
            {
                foreach (var qualifiedName in activatedSet)
                {
                    if (enabledMcps is { Count: > 0 } && !McpManager.IsToolFromAllowedServers(qualifiedName, enabledMcps))
                    {
                        continue;
                    }
                    if (allowedToolNames is { Count: > 0 } && !allowedToolNames.Contains(qualifiedName))
                    {
                        continue;
                    }
                    if (disallowedToolNames is { Count: > 0 } && disallowedToolNames.Contains(qualifiedName))
                    {
                        continue;
                    }
                    if (frozenBase.Any(t => string.Equals(t.Function.Name, qualifiedName, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }
                    var def = _mcp.GetToolDefinitionByQualifiedName(qualifiedName);
                    if (def is not null)
                    {
                        frozenBase.Add(PromptAssembler.CanonicalizeToolDefinition(def));
                    }
                }
            }

            return (frozenBase.Count == 0 ? null : frozenBase, true);
        }

        var rawMcp = await _mcp.GetEnabledToolDefinitionsAsync(enabledMcps, ct).ConfigureAwait(false);
        if (enabledMcps is { Count: > 0 })
        {
            rawMcp = rawMcp.Where(t => McpManager.IsToolFromAllowedServers(t.Function.Name, enabledMcps)).ToList();
        }
        if (allowedToolNames is { Count: > 0 })
        {
            rawMcp = rawMcp.Where(t => allowedToolNames.Contains(t.Function.Name)).ToList();
        }
        if (disallowedToolNames is { Count: > 0 })
        {
            rawMcp = rawMcp.Where(t => !disallowedToolNames.Contains(t.Function.Name)).ToList();
        }

        var frozen = PromptAssembler.BuildFrozenTools(baseTools, rawMcp);
        return (frozen.Count == 0 ? null : frozen.ToList(), false);
    }

    private sealed record ToolCoreResult(
        string Output,
        string? Diff = null,
        string? SnapshotId = null,
        int? ReadStartLine = null,
        int? ReadLineCount = null,
        int? ReadTotalLines = null,
        string? TargetPath = null,
        OfficeAuditPreSnapshot? OfficePreSnapshot = null);

    private sealed record ToolSingleExecutionResult(
        string Output,
        bool IsError,
        bool Retryable,
        bool PreBlocked = false,
        int? ReadStartLine = null,
        int? ReadLineCount = null,
        int? ReadTotalLines = null,
        ToolErrorCode? ErrorCode = null,
        string? TargetPath = null);

    private async Task<ToolSingleExecutionResult> ExecuteSingleToolAsync(
        string sessionId,
        string turnId,
        ChatToolCallPayload call,
        string modelId,
        string workspaceRoot,
        string? workspaceId,
        string permissionMode,
        string workMode,
        Action<string, object> emit,
        bool persistTraces,
        string? subagentId,
        TurnExecutionState turnState,
        List<string>? pendingExtraReminders,
        CancellationToken ct)
    {
        var toolName = call.Function.Name;
        var argsJson = call.Function.Arguments;
        var traceId = Guid.NewGuid().ToString("N");
        var sw = Stopwatch.StartNew();

        emit("tool.start", new ToolStartEvent(sessionId, turnId, call.Id, toolName, argsJson));
        if (persistTraces)
        {
            _db.InsertToolTrace(new ToolTraceDto(
                traceId,
                sessionId,
                turnId,
                call.Id,
                toolName,
                argsJson,
                null,
                "running",
                0,
                DateTimeOffset.UtcNow,
                SubagentId: subagentId));
        }

        string status = "completed";
        string? diff = null;
        string? snapshotId = null;
        string outputText;
        var target = string.Empty;
        string? resolvedTargetPath = null;
        var retryable = true;
        ToolErrorCode? errorCode = null;
        int? readStartLine = null;
        int? readLineCount = null;
        int? readTotalLines = null;

        try
        {
            var effectiveArgsJson = string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson;
            JsonDocument? argsDoc = null;
            try
            {
                argsDoc = JsonDocument.Parse(effectiveArgsJson);
                var root = argsDoc.RootElement;

                // T2-01: PreToolUse hooks (may block, require confirmation, or rewrite tool arguments JSON)
                HookDecisionKind? preHookDecision = null;
                string? preHookReason = null;
                if (_hookEngine is not null)
                {
                    var preliminaryTarget = ExtractPreliminaryTarget(toolName, root);
                    var preHookResult = await _hookEngine.ExecuteAsync(new HookContext
                    {
                        SessionId = sessionId,
                        TurnId = turnId,
                        Event = HookEvent.PreToolUse,
                        WorkspaceRoot = workspaceRoot,
                        PermissionMode = permissionMode,
                        WorkMode = workMode,
                        ToolName = toolName,
                        ToolCallId = call.Id,
                        Target = preliminaryTarget,
                        ArgumentsJson = effectiveArgsJson,
                        SubagentId = subagentId,
                        AllowSubagents = subagentId is null
                    }, ct).ConfigureAwait(false);

                    if (preHookResult.IsBlocked)
                    {
                        status = "denied";
                        outputText = $"Blocked by PreToolUse hook: {preHookResult.BlockReason ?? "Operation denied."}";
                        retryable = false;
                        errorCode = ToolErrorCode.PERMISSION_DENIED;
                        sw.Stop();
                        var hookDeniedJson = JsonSerializer.Serialize(new { output = outputText }, RpcJsonOptions.Default);
                        if (persistTraces)
                        {
                            _db.UpdateToolTrace(traceId, status, hookDeniedJson, sw.ElapsedMilliseconds);
                        }
                        emit("tool.result", new ToolResultEvent(sessionId, turnId, call.Id, toolName, status, hookDeniedJson, sw.ElapsedMilliseconds));
                        return new ToolSingleExecutionResult(outputText, IsError: true, Retryable: false, ErrorCode: errorCode);
                    }

                    if (!string.IsNullOrWhiteSpace(preHookResult.UpdatedInputJson))
                    {
                        var updatedApplied = false;
                        try
                        {
                            var updatedDoc = JsonDocument.Parse(preHookResult.UpdatedInputJson);
                            argsDoc.Dispose();
                            argsDoc = updatedDoc;
                            root = argsDoc.RootElement;
                            effectiveArgsJson = preHookResult.UpdatedInputJson;
                            updatedApplied = true;
                        }
                        catch (JsonException)
                        {
                            // Keep original arguments if hook emitted invalid JSON.
                        }

                        if (updatedApplied && _hookEngine is not null)
                        {
                            var updatedTarget = ExtractPreliminaryTarget(toolName, root);
                            var recheckResult = await _hookEngine.ExecuteAsync(new HookContext
                            {
                                SessionId = sessionId,
                                TurnId = turnId,
                                Event = HookEvent.PreToolUse,
                                WorkspaceRoot = workspaceRoot,
                                PermissionMode = permissionMode,
                                WorkMode = workMode,
                                ToolName = toolName,
                                ToolCallId = call.Id,
                                Target = updatedTarget,
                                ArgumentsJson = effectiveArgsJson,
                                SubagentId = subagentId,
                                AllowSubagents = subagentId is null
                            }, ct).ConfigureAwait(false);

                            if (recheckResult.IsBlocked)
                            {
                                status = "denied";
                                outputText = $"Blocked by security hook after UpdatedInput: {recheckResult.BlockReason ?? "Operation denied."}";
                                retryable = false;
                                errorCode = ToolErrorCode.PERMISSION_DENIED;
                                sw.Stop();
                                var recheckDeniedJson = JsonSerializer.Serialize(new { output = outputText }, RpcJsonOptions.Default);
                                if (persistTraces)
                                {
                                    _db.UpdateToolTrace(traceId, status, recheckDeniedJson, sw.ElapsedMilliseconds);
                                }
                                emit("tool.result", new ToolResultEvent(sessionId, turnId, call.Id, toolName, status, recheckDeniedJson, sw.ElapsedMilliseconds));
                                return new ToolSingleExecutionResult(outputText, IsError: true, Retryable: false, ErrorCode: errorCode);
                            }

                            if (recheckResult.RequiresConfirmation)
                            {
                                preHookDecision = HookDecisionKind.Ask;
                                preHookReason = recheckResult.AskReason ?? "PreToolUse hook requires user confirmation after UpdatedInput.";
                            }
                        }
                    }

                    if (preHookResult.RequiresConfirmation && preHookDecision != HookDecisionKind.Ask)
                    {
                        preHookDecision = HookDecisionKind.Ask;
                        preHookReason = preHookResult.AskReason ?? "PreToolUse hook requires user confirmation.";
                    }
                    else if (preHookResult.Decision == HookDecisionKind.Allow && preHookDecision is null)
                    {
                        preHookDecision = HookDecisionKind.Allow;
                    }
                }

                if ((turnState.SubagentBudgetSlice?.IsHardBudgetExceeded ?? false) ||
                    (turnState.BudgetTracker?.IsHardBudgetExceeded ?? false))
                {
                    status = "denied";
                    outputText = "Budget exceeded: hard turn budget exhausted before tool execution.";
                    retryable = false;
                    errorCode = ToolErrorCode.PERMISSION_DENIED;
                    sw.Stop();
                    var budgetDeniedJson = JsonSerializer.Serialize(new { output = outputText }, RpcJsonOptions.Default);
                    if (persistTraces)
                    {
                        _db.UpdateToolTrace(traceId, status, budgetDeniedJson, sw.ElapsedMilliseconds);
                    }
                    emit("tool.result", new ToolResultEvent(sessionId, turnId, call.Id, toolName, status, budgetDeniedJson, sw.ElapsedMilliseconds));
                    return new ToolSingleExecutionResult(outputText, IsError: true, Retryable: false, ErrorCode: errorCode);
                }

                var eval = EvaluatePermission(sessionId, toolName, root, workspaceRoot, permissionMode, workMode, turnState, out target);
                resolvedTargetPath = eval.ResolvedPath;

                var decision = eval.Decision;
                var reason = eval.Reason;
                if (decision == PermissionDecision.Allowed && preHookDecision == HookDecisionKind.Ask)
                {
                    decision = PermissionDecision.NeedsConfirmation;
                    reason = preHookReason;
                }

                if (decision == PermissionDecision.NeedsConfirmation &&
                    (turnState.NonInteractive || PermissionModes.Normalize(permissionMode) == PermissionModes.DontAsk))
                {
                    decision = PermissionDecision.Denied;
                    reason = string.IsNullOrWhiteSpace(reason)
                        ? "Permission denied: non-interactive/dont_ask mode fails closed on confirmation-required operations."
                        : $"{reason} (Denied automatically in {(turnState.NonInteractive ? "non-interactive" : "dont_ask")} mode.)";
                }

                if (decision == PermissionDecision.Denied)
                {
                    status = "denied";
                    outputText = $"Permission denied: {reason}";
                    retryable = false;
                    errorCode = ToolErrorCode.PERMISSION_DENIED;
                }
                else
                {
                    if (decision == PermissionDecision.NeedsConfirmation)
                    {
                        bool? hookAutoDecision = null;
                        string? hookDenialReason = null;
                        if (_hookEngine is not null)
                        {
                            var permHookRes = await _hookEngine.ExecuteAsync(new HookContext
                            {
                                SessionId = sessionId,
                                TurnId = turnId,
                                Event = HookEvent.PermissionRequest,
                                WorkspaceRoot = workspaceRoot,
                                PermissionMode = permissionMode,
                                WorkMode = workMode,
                                ToolName = toolName,
                                ToolCallId = call.Id,
                                Target = target,
                                ArgumentsJson = effectiveArgsJson,
                                SubagentId = subagentId
                            }, ct).ConfigureAwait(false);

                            if (permHookRes.IsBlocked)
                            {
                                hookAutoDecision = false;
                                hookDenialReason = permHookRes.BlockReason;
                            }
                            else if (permHookRes.Decision == HookDecisionKind.Allow && !eval.TaintWarning)
                            {
                                hookAutoDecision = true;
                            }
                        }

                        var confirmResult = hookAutoDecision.HasValue
                            ? new ToolConfirmResult(hookAutoDecision.Value, DenyFeedback: hookDenialReason)
                            : await _guard.RequestConfirmationDetailedAsync(
                                sessionId,
                                turnId,
                                call.Id,
                                toolName,
                                reason ?? "Confirmation required.",
                                target,
                                effectiveArgsJson,
                                eval.RiskLevel,
                                eval.TaintWarning,
                                eval.TaintDetail,
                                eval.SuggestedRules,
                                eval.CanPersistRule ? eval.AllowedScopes : ["once"],
                                ct).ConfigureAwait(false);

                        if (!confirmResult.Approved)
                        {
                            status = "denied";
                            outputText = string.IsNullOrWhiteSpace(confirmResult.DenyFeedback)
                                ? "User denied tool execution."
                                : $"User denied tool execution: {confirmResult.DenyFeedback}";
                            sw.Stop();
                            var deniedJson = JsonSerializer.Serialize(new { output = outputText }, RpcJsonOptions.Default);
                            if (persistTraces)
                            {
                                _db.UpdateToolTrace(traceId, status, deniedJson, sw.ElapsedMilliseconds);
                            }
                            emit("tool.result", new ToolResultEvent(sessionId, turnId, call.Id, toolName, status, deniedJson, sw.ElapsedMilliseconds));
                            return new ToolSingleExecutionResult(outputText, IsError: true, Retryable: false, ErrorCode: ToolErrorCode.PERMISSION_DENIED, TargetPath: resolvedTargetPath);
                        }

                        if (eval.CanPersistRule &&
                            !eval.TaintWarning &&
                            !string.IsNullOrWhiteSpace(confirmResult.SelectedRule) &&
                            TryParsePolicyLayer(confirmResult.Scope, out var targetLayer))
                        {
                            _permissionPolicy.PersistRule(
                                targetLayer,
                                confirmResult.SelectedRule,
                                RuleAction.Allow,
                                string.IsNullOrWhiteSpace(workspaceRoot) ? null : workspaceRoot,
                                sessionId: sessionId);
                        }
                    }

                    var core = await RunToolCoreAsync(
                        sessionId,
                        turnId,
                        toolName,
                        root,
                        modelId,
                        workspaceRoot,
                        workspaceId,
                        permissionMode,
                        workMode,
                        call.Id,
                        turnState,
                        pendingExtraReminders,
                        emit,
                        chunk => emit("tool.progress", new ToolProgressEvent(sessionId, turnId, call.Id, toolName, chunk)),
                        ct).ConfigureAwait(false);

                    outputText = core.Output;
                    diff = core.Diff;
                    snapshotId = core.SnapshotId;
                    readStartLine = core.ReadStartLine;
                    readLineCount = core.ReadLineCount;
                    readTotalLines = core.ReadTotalLines;
                    resolvedTargetPath = core.TargetPath ?? resolvedTargetPath;

                    var isOfficeMutation = toolName is "office_write" or "office_update_excel" or "office_update_docx" or "office_update_pptx";
                    string? normalizedOfficeTarget = null;
                    if (isOfficeMutation)
                    {
                        var rawOfficeKey = core.TargetPath ?? resolvedTargetPath ?? target ?? toolName;
                        normalizedOfficeTarget = !string.IsNullOrWhiteSpace(rawOfficeKey) && !string.IsNullOrWhiteSpace(workspaceRoot)
                            ? WorkspaceFileTools.ResolvePath(workspaceRoot, rawOfficeKey)
                            : rawOfficeKey;
                        resolvedTargetPath = normalizedOfficeTarget;
                        var firstLine = (core.Output ?? string.Empty).Split('\n')[0].Trim();
                        turnState.RecordOfficeRevision($"{toolName}: {normalizedOfficeTarget} | {firstLine}");
                    }

                    // T2-01 / T3-02: PostToolUse hooks & diagnostics
                    if (_hookEngine is not null)
                    {
                        Dictionary<string, object?>? postMetadata = core.OfficePreSnapshot is not null
                            ? new Dictionary<string, object?>(StringComparer.Ordinal)
                            {
                                ["OfficeAuditPreSnapshot"] = core.OfficePreSnapshot
                            }
                            : null;

                        var postHookRes = await _hookEngine.ExecuteAsync(new HookContext
                        {
                            SessionId = sessionId,
                            TurnId = turnId,
                            Event = HookEvent.PostToolUse,
                            WorkspaceRoot = workspaceRoot,
                            PermissionMode = permissionMode,
                            WorkMode = workMode,
                            ToolName = toolName,
                            ToolCallId = call.Id,
                            Target = normalizedOfficeTarget ?? resolvedTargetPath ?? target,
                            ArgumentsJson = effectiveArgsJson,
                            ToolOutput = outputText,
                            ToolSucceeded = true,
                            SubagentId = subagentId,
                            Metadata = postMetadata
                        }, ct).ConfigureAwait(false);

                        if (isOfficeMutation)
                        {
                            var officeDiagFileKey = normalizedOfficeTarget ?? core.TargetPath ?? resolvedTargetPath ?? target ?? toolName;
                            var errorDiags = postHookRes.Diagnostics
                                .Where(d => string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase))
                                .Select(d => $"{d.Code}: {d.Message}")
                                .ToList();
                            turnState.SetOfficeDiagnosticsForFile(officeDiagFileKey, errorDiags);
                        }

                        if (postHookRes.Diagnostics.Count > 0)
                        {
                            var diagLines = postHookRes.Diagnostics.Select(d => $"[{d.Severity}] {d.Code}: {d.Message}");
                            var diagText = string.Join('\n', diagLines);
                            outputText = $"{outputText}\n\n[PostToolUse Diagnostics]\n{diagText}".Trim();
                        }

                        if (!string.IsNullOrWhiteSpace(postHookRes.CombinedAdditionalContext))
                        {
                            outputText = $"{outputText}\n\n[Hook Context]\n{postHookRes.CombinedAdditionalContext}".Trim();
                        }

                        if (postHookRes.IsBlocked && !string.IsNullOrWhiteSpace(postHookRes.BlockReason))
                        {
                            outputText = $"{outputText}\n\n[PostToolUse Warning] {postHookRes.BlockReason}".Trim();
                        }
                    }

                    turnState.RecordToolExecution(toolName, resolvedTargetPath ?? target ?? string.Empty, outputText, status, snapshotId);
                }
            }
            finally
            {
                argsDoc?.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
            status = "aborted";
            outputText = "Tool execution aborted.";
            sw.Stop();
            var abortedJson = JsonSerializer.Serialize(new { output = outputText }, RpcJsonOptions.Default);
            if (persistTraces)
            {
                _db.UpdateToolTrace(traceId, status, abortedJson, sw.ElapsedMilliseconds);
            }
            emit("tool.result", new ToolResultEvent(sessionId, turnId, call.Id, toolName, status, abortedJson, sw.ElapsedMilliseconds));
            throw;
        }
        catch (ToolExecutionException tee)
        {
            status = "error";
            outputText = tee.ToEnvelopeText();
            retryable = tee.Retryable;
            errorCode = tee.ErrorCode;
            turnState.RecordToolExecution(toolName, resolvedTargetPath ?? target, outputText, status, null);
            await FirePostToolFailureHookAsync(sessionId, turnId, toolName, call.Id, resolvedTargetPath ?? target, argsJson, outputText, errorCode?.ToString(), workspaceRoot, permissionMode, workMode, subagentId, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            status = "error";
            var envelope = ToolErrorEnvelope.FromException(toolName, ex, string.IsNullOrWhiteSpace(target) ? null : target);
            outputText = envelope.ToEnvelopeText();
            retryable = envelope.Retryable;
            errorCode = envelope.ErrorCode;
            turnState.RecordToolExecution(toolName, resolvedTargetPath ?? target, outputText, status, null);
            await FirePostToolFailureHookAsync(sessionId, turnId, toolName, call.Id, resolvedTargetPath ?? target, argsJson, outputText, errorCode?.ToString(), workspaceRoot, permissionMode, workMode, subagentId, ct).ConfigureAwait(false);
        }

        sw.Stop();
        var resultJson = JsonSerializer.Serialize(new { output = outputText, diff, snapshotId }, RpcJsonOptions.Default);
        if (persistTraces)
        {
            _db.UpdateToolTrace(traceId, status, resultJson, sw.ElapsedMilliseconds, snapshotId);
        }
        emit("tool.result", new ToolResultEvent(sessionId, turnId, call.Id, toolName, status, resultJson, sw.ElapsedMilliseconds, diff, snapshotId));
        return new ToolSingleExecutionResult(
            outputText,
            IsError: status is "error" or "denied",
            Retryable: retryable,
            PreBlocked: false,
            ReadStartLine: readStartLine,
            ReadLineCount: readLineCount,
            ReadTotalLines: readTotalLines,
            ErrorCode: errorCode,
            TargetPath: resolvedTargetPath);
    }

    private async Task FirePostToolFailureHookAsync(
        string sessionId,
        string turnId,
        string toolName,
        string toolCallId,
        string target,
        string argsJson,
        string outputText,
        string? errorCode,
        string workspaceRoot,
        string permissionMode,
        string workMode,
        string? subagentId,
        CancellationToken ct)
    {
        if (_hookEngine is null)
        {
            return;
        }

        try
        {
            await _hookEngine.ExecuteAsync(new HookContext
            {
                SessionId = sessionId,
                TurnId = turnId,
                Event = HookEvent.PostToolUseFailure,
                WorkspaceRoot = workspaceRoot,
                PermissionMode = permissionMode,
                WorkMode = workMode,
                ToolName = toolName,
                ToolCallId = toolCallId,
                Target = target,
                ArgumentsJson = argsJson,
                ToolOutput = outputText,
                ToolSucceeded = false,
                ToolErrorCode = errorCode,
                SubagentId = subagentId
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Hook telemetry failures must not mask tool failure envelopes.
        }
    }

    private async Task<ToolCoreResult> RunToolCoreAsync(
        string sessionId,
        string turnId,
        string toolName,
        JsonElement args,
        string modelId,
        string workspaceRoot,
        string? workspaceId,
        string permissionMode,
        string workMode,
        string toolCallId,
        TurnExecutionState turnState,
        List<string>? pendingExtraReminders,
        Action<string, object> emit,
        Action<string> onProgress,
        CancellationToken ct)
    {
        switch (toolName)
        {
            case "list_dir":
            {
                var path = GetString(args, "path");
                FsListDirResult res;
                if (string.IsNullOrWhiteSpace(workspaceRoot))
                {
                    var resolvedDir = ResolveToolPathOrThrow(workspaceRoot, path, "Cannot list directory without an active workspace.");
                    res = _fileTools.ListDir(resolvedDir, null);
                }
                else
                {
                    res = _fileTools.ListDir(workspaceRoot, path);
                }
                var lines = res.Entries.Select(e => e.IsDirectory ? $"[dir]  {e.Name}/" : $"[file] {e.Name} ({e.Size} B)");
                return new ToolCoreResult(string.Join('\n', lines));
            }
            case "find_files":
            {
                if (string.IsNullOrWhiteSpace(workspaceRoot))
                {
                    throw new UnauthorizedAccessException("Cannot search files without an active workspace.");
                }
                var query = GetString(args, "query");
                var max = GetInt(args, "maxResults") ?? 100;
                var res = _fileTools.FindFiles(workspaceRoot, query, max);
                if (res.Files.Count == 0)
                {
                    return new ToolCoreResult("No files found.");
                }
                var output = string.Join('\n', res.Files);
                if (res.Truncated)
                {
                    output += $"\n... (showing {res.Files.Count} of {res.TotalMatched} matched files; narrow query/glob to see more)";
                }
                return new ToolCoreResult(output);
            }
            case "read_file":
            {
                var path = GetRequiredString(args, "path");
                var startLine = GetInt(args, "startLine") ?? 1;
                var lineCount = GetInt(args, "lineCount") ?? 300;
                var effectiveRoot = string.IsNullOrWhiteSpace(workspaceRoot) && _spillManager.IsSessionSpillFile(sessionId, path)
                    ? _spillManager.CacheRoot
                    : workspaceRoot;
                FsReadFileResult res;
                string resolvedReadPath;
                if (string.IsNullOrWhiteSpace(effectiveRoot))
                {
                    if (!TryResolveToolFilePath(effectiveRoot, path, out resolvedReadPath, out var resolveError))
                    {
                        throw new UnauthorizedAccessException(resolveError ?? $"Cannot resolve path '{path}' without an active workspace.");
                    }

                    var externalBaseDir = Path.GetDirectoryName(resolvedReadPath)
                        ?? Path.GetPathRoot(resolvedReadPath)
                        ?? resolvedReadPath;
                    res = _fileTools.ReadFile(externalBaseDir, resolvedReadPath, startLine, lineCount, sessionId: sessionId);
                }
                else
                {
                    res = _fileTools.ReadFile(effectiveRoot, path, startLine, lineCount, sessionId: sessionId);
                    resolvedReadPath = WorkspaceFileTools.ResolvePath(effectiveRoot, path);
                }
                turnState.RecordFileTouch(resolvedReadPath, "read");
                var isSpillRead = _spillManager.IsSessionSpillFile(sessionId, resolvedReadPath);
                if (!isSpillRead)
                {
                    var readZone = _permissionPolicy.PathResolver.ResolveAndClassify(resolvedReadPath, workspaceRoot).Zone;
                    if (readZone is PathZone.L1Workspace or PathZone.L2OfficeCommon or PathZone.L3External)
                    {
                        turnState.SecurityContext.MarkPrivateData(resolvedReadPath);
                    }
                }
                InjectSubdirectoryRules(workspaceRoot, resolvedReadPath, turnState, pendingExtraReminders);
                var readCount = res.EndLine >= res.StartLine ? res.EndLine - res.StartLine + 1 : 0;
                var formattedRead = WorkspaceFileTools.FormatNumberedLines(res);
                if (OfficeEngine.IsOfficeFile(resolvedReadPath))
                {
                    formattedRead = turnState.SecurityContext.WrapUntrustedData($"office:{resolvedReadPath}", formattedRead);
                }
                return new ToolCoreResult(
                    formattedRead,
                    ReadStartLine: res.StartLine,
                    ReadLineCount: readCount,
                    ReadTotalLines: res.TotalLines,
                    TargetPath: resolvedReadPath);
            }
            case "write_file":
            {
                var path = GetRequiredString(args, "path");
                var content = GetString(args, "content") ?? string.Empty;
                if (!TryResolveToolFilePath(workspaceRoot, path, out var fullPath, out var resolveError))
                {
                    throw new UnauthorizedAccessException(resolveError ?? $"Cannot resolve path '{path}' without an active workspace.");
                }
                var writeRoot = !string.IsNullOrWhiteSpace(workspaceRoot)
                    ? workspaceRoot
                    : (Path.GetDirectoryName(fullPath) ?? Path.GetPathRoot(fullPath) ?? fullPath);
                var writeTarget = !string.IsNullOrWhiteSpace(workspaceRoot) ? path : fullPath;
                var res = _fileTools.WriteFile(writeRoot, writeTarget, content, sessionId: sessionId);
                turnState.RecordFileTouch(fullPath, "write", res.SnapshotId);
                InjectSubdirectoryRules(workspaceRoot, fullPath, turnState, pendingExtraReminders);
                var snapText = res.SnapshotId is not null ? $" (snapshotId: {res.SnapshotId})" : string.Empty;
                return new ToolCoreResult($"Wrote {res.RelativePath}{snapText}.", res.Diff, res.SnapshotId, TargetPath: fullPath);
            }
            case "edit_file":
            {
                var path = GetRequiredString(args, "path");
                var oldText = GetRequiredString(args, "oldText");
                var newText = GetString(args, "newText") ?? string.Empty;
                var replaceAll = GetBool(args, "replaceAll") ?? false;
                if (!TryResolveToolFilePath(workspaceRoot, path, out var fullPath, out var resolveError))
                {
                    throw new UnauthorizedAccessException(resolveError ?? $"Cannot resolve path '{path}' without an active workspace.");
                }
                var editRoot = !string.IsNullOrWhiteSpace(workspaceRoot)
                    ? workspaceRoot
                    : (Path.GetDirectoryName(fullPath) ?? Path.GetPathRoot(fullPath) ?? fullPath);
                var editTarget = !string.IsNullOrWhiteSpace(workspaceRoot) ? path : fullPath;
                var res = _fileTools.EditFile(editRoot, editTarget, oldText, newText, replaceAll: replaceAll, sessionId: sessionId);
                turnState.RecordFileTouch(fullPath, "edit", res.SnapshotId);
                InjectSubdirectoryRules(workspaceRoot, fullPath, turnState, pendingExtraReminders);
                var snapText = res.SnapshotId is not null ? $" (snapshotId: {res.SnapshotId})" : string.Empty;
                return new ToolCoreResult($"Edited {res.RelativePath}{snapText}.", res.Diff, res.SnapshotId, TargetPath: fullPath);
            }
            case "multi_edit_file":
            {
                var path = GetRequiredString(args, "path");
                if (!args.TryGetProperty("edits", out var editsEl) || editsEl.ValueKind != JsonValueKind.Array)
                {
                    throw new ArgumentException("Missing 'edits' array for multi_edit_file.");
                }

                var edits = new List<FileEditHunk>();
                foreach (var item in editsEl.EnumerateArray())
                {
                    var oldText = GetRequiredString(item, "oldText");
                    var newText = GetString(item, "newText") ?? string.Empty;
                    var replaceAll = GetBool(item, "replaceAll") ?? false;
                    edits.Add(new FileEditHunk(oldText, newText, replaceAll));
                }

                if (!TryResolveToolFilePath(workspaceRoot, path, out var fullPath, out var resolveError))
                {
                    throw new UnauthorizedAccessException(resolveError ?? $"Cannot resolve path '{path}' without an active workspace.");
                }
                var multiRoot = !string.IsNullOrWhiteSpace(workspaceRoot)
                    ? workspaceRoot
                    : (Path.GetDirectoryName(fullPath) ?? Path.GetPathRoot(fullPath) ?? fullPath);
                var multiTarget = !string.IsNullOrWhiteSpace(workspaceRoot) ? path : fullPath;
                var res = _fileTools.MultiEditFile(multiRoot, multiTarget, edits, sessionId: sessionId);
                turnState.RecordFileTouch(fullPath, "edit", res.SnapshotId);
                InjectSubdirectoryRules(workspaceRoot, fullPath, turnState, pendingExtraReminders);
                var snapText = res.SnapshotId is not null ? $" (snapshotId: {res.SnapshotId})" : string.Empty;
                return new ToolCoreResult($"Multi-edited {res.RelativePath} ({edits.Count} edit(s)){snapText}.", res.Diff, res.SnapshotId, TargetPath: fullPath);
            }
            case "rg_search":
            {
                var pattern = GetRequiredString(args, "pattern");
                var path = GetString(args, "path");
                var glob = GetString(args, "glob");
                var caseInsensitive = GetBool(args, "caseInsensitive") ?? false;
                var outputMode = GetString(args, "outputMode") ?? "content";
                var contextLines = GetInt(args, "contextLines") ?? 0;
                string searchRoot;
                string? subPath = path;
                if (string.IsNullOrWhiteSpace(workspaceRoot))
                {
                    var resolvedSearch = ResolveToolPathOrThrow(workspaceRoot, path, "Cannot search without an active workspace.");
                    searchRoot = Directory.Exists(resolvedSearch)
                        ? resolvedSearch
                        : GetEffectiveSnapshotRoot(workspaceRoot, resolvedSearch);
                    subPath = Directory.Exists(resolvedSearch) ? null : Path.GetFileName(resolvedSearch);
                }
                else
                {
                    searchRoot = workspaceRoot;
                }
                var res = await _rgTool.SearchAsync(
                    searchRoot,
                    pattern,
                    new RgSearchOptions(
                        SubPath: subPath,
                        Glob: glob,
                        CaseInsensitive: caseInsensitive,
                        OutputMode: outputMode,
                        ContextLines: contextLines),
                    ct).ConfigureAwait(false);
                return new ToolCoreResult(RgSearchTool.FormatMatches(res));
            }
            case "code_outline":
            {
                var path = GetRequiredString(args, "path");
                var fullPath = ResolveToolPathOrThrow(workspaceRoot, path, $"Cannot resolve path '{path}' without an active workspace.");
                var outlineRoot = GetEffectiveSnapshotRoot(workspaceRoot, fullPath);
                var outlineTarget = !string.IsNullOrWhiteSpace(workspaceRoot) ? path : fullPath;
                var outline = _codeAst.GetOutline(outlineRoot, outlineTarget);
                return new ToolCoreResult(CodeAstAnalyzer.FormatOutline(outline));
            }
            case "find_symbol":
            {
                var name = GetRequiredString(args, "name");
                var path = GetString(args, "path");
                string symbolRoot;
                string? symbolTarget = path;
                if (string.IsNullOrWhiteSpace(workspaceRoot))
                {
                    var fullPath = ResolveToolPathOrThrow(workspaceRoot, path, "Cannot search symbols without an active workspace.");
                    symbolRoot = Directory.Exists(fullPath)
                        ? fullPath
                        : GetEffectiveSnapshotRoot(workspaceRoot, fullPath);
                    symbolTarget = Directory.Exists(fullPath) ? null : fullPath;
                }
                else
                {
                    symbolRoot = workspaceRoot;
                }
                var matches = _codeAst.FindSymbol(symbolRoot, name, symbolTarget);
                return new ToolCoreResult(CodeAstAnalyzer.FormatSymbolMatches(name, matches));
            }
            case "run_command":
            {
                var command = GetRequiredString(args, "command");
                var sandboxOptions = _sandboxOptionsProvider?.Invoke(sessionId);
                var res = await _cmdTool.RunAsync(workspaceRoot, command, onProgress, 60, ct, sandboxOptions: sandboxOptions).ConfigureAwait(false);
                if (res.ExitCode == 0 && !res.TimedOut)
                {
                    turnState.HasPassingBuildOrTestSinceLastEdit = true;
                }
                var summary = res.TimedOut ? $"[timed out]\n{res.Output}" : $"[exit {res.ExitCode}]\n{res.Output}";
                return new ToolCoreResult(summary.Trim());
            }
            case "start_background_command":
            {
                if (_backgroundProcesses is null)
                {
                    throw new NotSupportedException("BackgroundProcessManager is not configured.");
                }
                var command = GetRequiredString(args, "command");
                var readyPattern = GetString(args, "readyPattern");
                var readyPort = GetInt(args, "readyPort");
                var readyTimeoutMs = GetInt(args, "readyTimeoutMs") ?? 5000;
                var sandboxOptions = _sandboxOptionsProvider?.Invoke(sessionId);
                var bgRes = await _backgroundProcesses.StartAsync(
                    new BackgroundStartRequest(
                        Command: command,
                        WorkspaceRoot: string.IsNullOrWhiteSpace(workspaceRoot) ? null : workspaceRoot,
                        ReadyPattern: readyPattern,
                        ReadyPort: readyPort,
                        ReadyTimeoutMs: Math.Clamp(readyTimeoutMs, 200, 60_000),
                        SandboxOptions: sandboxOptions),
                    ct).ConfigureAwait(false);
                var json = JsonSerializer.Serialize(new
                {
                    processId = bgRes.ProcessId,
                    pid = bgRes.Pid,
                    ready = bgRes.Ready,
                    isRunning = bgRes.IsRunning,
                    exitCode = bgRes.ExitCode,
                    nextOffset = bgRes.NextOffset,
                    initialOutput = bgRes.InitialOutput
                }, RpcJsonOptions.Default);
                return new ToolCoreResult(json);
            }
            case "read_background_output":
            {
                if (_backgroundProcesses is null)
                {
                    throw new NotSupportedException("BackgroundProcessManager is not configured.");
                }
                var processId = GetRequiredString(args, "processId");
                long? fromOffset = args.TryGetProperty("fromOffset", out var foEl) && foEl.TryGetInt64(out var fo) ? fo : null;
                var chunk = _backgroundProcesses.ReadOutput(processId, fromOffset);
                var json = JsonSerializer.Serialize(new
                {
                    processId = chunk.ProcessId,
                    fromOffset = chunk.FromOffset,
                    nextOffset = chunk.NextOffset,
                    droppedBeforeOffset = chunk.DroppedBeforeOffset,
                    wasTruncated = chunk.WasTruncated,
                    isRunning = chunk.IsRunning,
                    exitCode = chunk.ExitCode,
                    output = chunk.Output
                }, RpcJsonOptions.Default);
                return new ToolCoreResult(json);
            }
            case "stop_background_command":
            {
                if (_backgroundProcesses is null)
                {
                    throw new NotSupportedException("BackgroundProcessManager is not configured.");
                }
                var processId = GetRequiredString(args, "processId");
                var stopRes = await _backgroundProcesses.StopAsync(processId, ct).ConfigureAwait(false);
                var json = JsonSerializer.Serialize(new
                {
                    processId = stopRes.ProcessId,
                    found = stopRes.Found,
                    stopped = stopRes.Stopped,
                    exitCode = stopRes.ExitCode,
                    remainingOutput = stopRes.RemainingOutput
                }, RpcJsonOptions.Default);
                return new ToolCoreResult(json);
            }
            case "office_read":
            {
                var path = GetRequiredString(args, "path");
                if (!TryResolveToolFilePath(workspaceRoot, path, out var fullPath, out var resolveError))
                {
                    throw new UnauthorizedAccessException(resolveError ?? $"Cannot resolve path '{path}' without an active workspace.");
                }
                var req = new OfficeReadRequest(
                    Path: fullPath,
                    Mode: GetString(args, "mode") ?? "content",
                    SheetName: GetString(args, "sheetName"),
                    Range: GetString(args, "range"),
                    RowOffset: GetInt(args, "rowOffset") ?? 0,
                    RowLimit: GetInt(args, "rowLimit") ?? 200,
                    IncludeFormulas: GetBool(args, "includeFormulas") ?? false,
                    ParagraphStart: GetInt(args, "paragraphStart") ?? 0,
                    ParagraphLimit: GetInt(args, "paragraphLimit") ?? 200,
                    PageStart: GetInt(args, "pageStart") ?? 1,
                    PageLimit: GetInt(args, "pageLimit") ?? 50);
                var md = await _office.ReadAsync(req, ct).ConfigureAwait(false);
                turnState.RecordFileTouch(fullPath, "read");
                var officeZone = _permissionPolicy.PathResolver.ResolveAndClassify(fullPath, workspaceRoot).Zone;
                if (officeZone is PathZone.L2OfficeCommon or PathZone.L3External)
                {
                    turnState.SecurityContext.MarkPrivateData(fullPath);
                }
                InjectSubdirectoryRules(workspaceRoot, fullPath, turnState, pendingExtraReminders);
                var wrappedOffice = turnState.SecurityContext.WrapUntrustedData($"office:{fullPath}", md);
                return new ToolCoreResult(wrappedOffice, TargetPath: fullPath);
            }
            case "ocr_recognize":
            {
                var path = GetRequiredString(args, "path");
                if (!TryResolveToolFilePath(workspaceRoot, path, out var fullPath, out var resolveError))
                {
                    throw new UnauthorizedAccessException(resolveError ?? $"Cannot resolve path '{path}' without an active workspace.");
                }
                if (!File.Exists(fullPath))
                {
                    throw new FileNotFoundException($"File not found: {fullPath}", fullPath);
                }

                var ocrZone = _permissionPolicy.PathResolver.ResolveAndClassify(fullPath, workspaceRoot).Zone;
                if (ocrZone is PathZone.L2OfficeCommon or PathZone.L3External)
                {
                    turnState.SecurityContext.MarkPrivateData(fullPath);
                }

                if (Path.GetExtension(fullPath).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
                {
                    var pdfMd = await _office.ReadAsMarkdownAsync(fullPath, ct: ct).ConfigureAwait(false);
                    var wrappedPdf = turnState.SecurityContext.WrapUntrustedData($"ocr:{fullPath}", pdfMd);
                    return new ToolCoreResult(wrappedPdf, TargetPath: fullPath);
                }

                if (_ocr is null)
                {
                    throw new NotSupportedException("LocalOcrService is not configured.");
                }

                var ocrMd = await _ocr.FormatFileOcrMarkdownAsync(
                    fullPath,
                    autoDownloadModel: true,
                    onDownloadProgress: p => emit("model.downloadProgress", p),
                    ct: ct).ConfigureAwait(false);
                var wrappedOcr = turnState.SecurityContext.WrapUntrustedData($"ocr:{fullPath}", ocrMd);
                return new ToolCoreResult(wrappedOcr, TargetPath: fullPath);
            }
            case "office_write":
            {
                var path = GetRequiredString(args, "path");
                var fullPath = ResolveToolPathOrThrow(workspaceRoot, path, $"Cannot resolve path '{path}' without an active workspace.");
                var parentDir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrWhiteSpace(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }
                var effectiveRoot = GetEffectiveSnapshotRoot(workspaceRoot, fullPath);
                var ext = Path.GetExtension(fullPath).ToLowerInvariant();
                var overwriteSnapshotId = File.Exists(fullPath)
                    ? _fileTools.CaptureSnapshotBeforeModify(effectiveRoot, fullPath, "office_write")
                    : null;

                if (ext == ".xlsx")
                {
                    if (!args.TryGetProperty("sheets", out var sheetsEl))
                    {
                        throw new ArgumentException("Missing 'sheets' array for .xlsx.");
                    }
                    var preSnap = File.Exists(fullPath) ? OfficeAuditPreSnapshot.CaptureFromExcel(fullPath) : null;
                    var sheets = JsonSerializer.Deserialize<List<ExcelSheetWriteSpec>>(sheetsEl.GetRawText(), RpcJsonOptions.Default) ?? [];
                    _office.WriteExcelAdvanced(fullPath, sheets);
                    turnState.RecordFileTouch(fullPath, "write", overwriteSnapshotId);
                    return new ToolCoreResult(
                        $"Wrote Excel workbook {path} ({sheets.Count} sheet(s)).",
                        SnapshotId: overwriteSnapshotId,
                        TargetPath: fullPath,
                        OfficePreSnapshot: preSnap);
                }
                if (ext == ".docx")
                {
                    if (!args.TryGetProperty("blocks", out var blocksEl))
                    {
                        throw new ArgumentException("Missing 'blocks' array for .docx.");
                    }
                    var rawBlocks = JsonSerializer.Deserialize<List<DocxRichBlockSpec>>(blocksEl.GetRawText(), RpcJsonOptions.Default) ?? [];
                    var blocks = rawBlocks
                        .Select(b => string.IsNullOrWhiteSpace(b.ImagePath)
                            ? b
                            : b with { ImagePath = ResolveToolPathOrThrow(workspaceRoot, b.ImagePath, $"Cannot resolve image path '{b.ImagePath}' without an active workspace.") })
                        .ToList();
                    var docConfig = args.TryGetProperty("docConfig", out var dcEl) && dcEl.ValueKind == JsonValueKind.Object
                        ? JsonSerializer.Deserialize<DocxConfigSpec>(dcEl.GetRawText(), RpcJsonOptions.Default)
                        : null;
                    _office.WriteDocxAdvanced(fullPath, blocks, docConfig);
                    turnState.RecordFileTouch(fullPath, "write", overwriteSnapshotId);
                    return new ToolCoreResult(
                        $"Wrote Word document {path} ({blocks.Count} block(s)).",
                        SnapshotId: overwriteSnapshotId,
                        TargetPath: fullPath);
                }
                if (ext == ".pptx")
                {
                    if (!args.TryGetProperty("slides", out var slidesEl) || slidesEl.ValueKind != JsonValueKind.Array)
                    {
                        throw new ArgumentException("Missing 'slides' array for .pptx.");
                    }
                    var rawSlides = JsonSerializer.Deserialize<List<PptxRichSlideSpec>>(slidesEl.GetRawText(), RpcJsonOptions.Default) ?? [];
                    var slideJsonItems = slidesEl.EnumerateArray().ToList();
                    var slides = new List<PptxRichSlideSpec>(rawSlides.Count);
                    for (var i = 0; i < rawSlides.Count; i++)
                    {
                        var slide = rawSlides[i];
                        var hasExplicitLayout = i < slideJsonItems.Count &&
                                                slideJsonItems[i].TryGetProperty("layout", out var layoutEl) &&
                                                layoutEl.ValueKind == JsonValueKind.String &&
                                                !string.IsNullOrWhiteSpace(layoutEl.GetString());
                        var effectiveLayout = hasExplicitLayout
                            ? slide.Layout
                            : (slide.TableRows is { Count: > 0 } && slide.Bullets is not { Count: > 0 }
                                ? "table_slide"
                                : slide.Layout);
                        var resolvedImg = string.IsNullOrWhiteSpace(slide.ImagePath)
                            ? null
                            : ResolveToolPathOrThrow(workspaceRoot, slide.ImagePath, $"Cannot resolve image path '{slide.ImagePath}' without an active workspace.");
                        slides.Add(slide with { Layout = effectiveLayout, ImagePath = resolvedImg });
                    }

                    var themeName = GetString(args, "themeName") ?? "corporate_blue";
                    var deckTitle = GetString(args, "title");
                    _office.WritePptxAdvanced(fullPath, new PptxPresentationSpec(slides, themeName, deckTitle));
                    turnState.RecordFileTouch(fullPath, "write", overwriteSnapshotId);
                    return new ToolCoreResult(
                        $"Wrote PowerPoint presentation {path} ({slides.Count} slide(s)).",
                        SnapshotId: overwriteSnapshotId,
                        TargetPath: fullPath);
                }
                throw new NotSupportedException($"office_write supports .xlsx, .docx, and .pptx (got '{ext}').");
            }
            case "office_update_excel":
            {
                var path = GetRequiredString(args, "path");
                var fullPath = ResolveToolPathOrThrow(workspaceRoot, path, $"Cannot resolve path '{path}' without an active workspace.");
                var outputPathArg = GetString(args, "outputPath");
                var resolvedOutput = string.IsNullOrWhiteSpace(outputPathArg)
                    ? fullPath
                    : ResolveToolPathOrThrow(workspaceRoot, outputPathArg, $"Cannot resolve output path '{outputPathArg}' without an active workspace.");
                var effectiveRoot = GetEffectiveSnapshotRoot(workspaceRoot, resolvedOutput);
                var sheetName = GetString(args, "sheetName");

                IReadOnlyList<ExcelCellUpdateSpec>? updates = args.TryGetProperty("cellUpdates", out var cuEl) && cuEl.ValueKind == JsonValueKind.Array
                    ? JsonSerializer.Deserialize<List<ExcelCellUpdateSpec>>(cuEl.GetRawText(), RpcJsonOptions.Default)
                    : null;

                ExcelAppendRowsSpec? appendSpec = null;
                if (args.TryGetProperty("appendRows", out var arEl))
                {
                    if (arEl.ValueKind == JsonValueKind.Array)
                    {
                        var rows = JsonSerializer.Deserialize<List<List<string>>>(arEl.GetRawText(), RpcJsonOptions.Default)
                            ?.Select(r => (IReadOnlyList<string>)r)
                            .ToList();
                        if (rows is { Count: > 0 })
                        {
                            appendSpec = new ExcelAppendRowsSpec(rows);
                        }
                    }
                    else if (arEl.ValueKind == JsonValueKind.Object)
                    {
                        appendSpec = JsonSerializer.Deserialize<ExcelAppendRowsSpec>(arEl.GetRawText(), RpcJsonOptions.Default);
                    }
                }

                IReadOnlyList<ExcelSheetOp>? sheetOps = args.TryGetProperty("sheetOps", out var soEl) && soEl.ValueKind == JsonValueKind.Array
                    ? JsonSerializer.Deserialize<List<ExcelSheetOp>>(soEl.GetRawText(), RpcJsonOptions.Default)
                    : null;

                var preSnap = OfficeAuditPreSnapshot.CaptureFromExcel(fullPath);
                var excelSnapshotId = File.Exists(resolvedOutput)
                    ? _fileTools.CaptureSnapshotBeforeModify(effectiveRoot, resolvedOutput, "office_update_excel")
                    : null;

                var request = new ExcelUpdateRequest(
                    Path: fullPath,
                    OutputPath: string.IsNullOrWhiteSpace(outputPathArg) ? null : resolvedOutput,
                    SheetName: sheetName,
                    CellUpdates: updates,
                    AppendRows: appendSpec,
                    SheetOps: sheetOps);

                var res = new OfficeExcelUpdater().Update(request);
                turnState.RecordFileTouch(res.OutputPath, "edit", excelSnapshotId);
                var snapInfo = excelSnapshotId is not null ? $" (snapshotId: {excelSnapshotId})" : string.Empty;
                return new ToolCoreResult(
                    $"Updated {res.OutputPath}: {res.UpdatedCells} cell(s) updated, {res.AppendedRows} row(s) appended, {res.SheetOpsApplied} sheet op(s){snapInfo}.",
                    SnapshotId: excelSnapshotId,
                    TargetPath: res.OutputPath,
                    OfficePreSnapshot: preSnap);
            }
            case "office_update_docx":
            {
                var path = GetRequiredString(args, "path");
                var fullPath = ResolveToolPathOrThrow(workspaceRoot, path, $"Cannot resolve path '{path}' without an active workspace.");
                var outputPathArg = GetString(args, "outputPath");
                var resolvedOutput = string.IsNullOrWhiteSpace(outputPathArg)
                    ? fullPath
                    : ResolveToolPathOrThrow(workspaceRoot, outputPathArg, $"Cannot resolve output path '{outputPathArg}' without an active workspace.");
                var effectiveRoot = GetEffectiveSnapshotRoot(workspaceRoot, resolvedOutput);

                var docxSnapshotId = File.Exists(resolvedOutput)
                    ? _fileTools.CaptureSnapshotBeforeModify(effectiveRoot, resolvedOutput, "office_update_docx")
                    : null;

                var replacements = args.TryGetProperty("replacements", out var repEl) && repEl.ValueKind == JsonValueKind.Array
                    ? JsonSerializer.Deserialize<List<DocxTextReplacement>>(repEl.GetRawText(), RpcJsonOptions.Default)
                    : null;
                var tableOps = args.TryGetProperty("tableOps", out var toEl) && toEl.ValueKind == JsonValueKind.Array
                    ? JsonSerializer.Deserialize<List<DocxTableOp>>(toEl.GetRawText(), RpcJsonOptions.Default)
                    : null;
                var paragraphOps = args.TryGetProperty("paragraphOps", out var poEl) && poEl.ValueKind == JsonValueKind.Array
                    ? JsonSerializer.Deserialize<List<DocxParagraphOp>>(poEl.GetRawText(), RpcJsonOptions.Default)
                    : null;
                var annotations = args.TryGetProperty("annotations", out var annEl) && annEl.ValueKind == JsonValueKind.Array
                    ? JsonSerializer.Deserialize<List<DocxAnnotationOp>>(annEl.GetRawText(), RpcJsonOptions.Default)
                    : null;

                var req = new DocxUpdateRequest(
                    Path: fullPath,
                    OutputPath: string.IsNullOrWhiteSpace(outputPathArg) ? null : resolvedOutput,
                    TrackChanges: GetBool(args, "trackChanges") ?? false,
                    Author: GetString(args, "author") ?? "WorkFunny",
                    Replacements: replacements,
                    TableOps: tableOps,
                    ParagraphOps: paragraphOps,
                    Annotations: annotations);

                var res = new OfficeDocxUpdater().Update(req);
                turnState.RecordFileTouch(res.OutputPath, "edit", docxSnapshotId);
                return new ToolCoreResult(
                    $"Updated {res.OutputPath}: {res.ReplacementsApplied} replacement(s), {res.TableOpsApplied} table op(s), {res.ParagraphOpsApplied} paragraph op(s), {res.AnnotationsApplied} annotation(s).",
                    SnapshotId: docxSnapshotId,
                    TargetPath: res.OutputPath);
            }
            case "office_update_pptx":
            {
                var path = GetRequiredString(args, "path");
                var fullPath = ResolveToolPathOrThrow(workspaceRoot, path, $"Cannot resolve path '{path}' without an active workspace.");
                var outputPathArg = GetString(args, "outputPath");
                var resolvedOutput = string.IsNullOrWhiteSpace(outputPathArg)
                    ? fullPath
                    : ResolveToolPathOrThrow(workspaceRoot, outputPathArg, $"Cannot resolve output path '{outputPathArg}' without an active workspace.");
                var effectiveRoot = GetEffectiveSnapshotRoot(workspaceRoot, resolvedOutput);

                var pptxSnapshotId = File.Exists(resolvedOutput)
                    ? _fileTools.CaptureSnapshotBeforeModify(effectiveRoot, resolvedOutput, "office_update_pptx")
                    : null;

                var replacePlaceholders = args.TryGetProperty("replacePlaceholders", out var rpEl) && rpEl.ValueKind == JsonValueKind.Array
                    ? JsonSerializer.Deserialize<List<PptxPlaceholderReplacement>>(rpEl.GetRawText(), RpcJsonOptions.Default)
                    : null;
                var setShapeTexts = args.TryGetProperty("setShapeTexts", out var sstEl) && sstEl.ValueKind == JsonValueKind.Array
                    ? JsonSerializer.Deserialize<List<PptxShapeTextOp>>(sstEl.GetRawText(), RpcJsonOptions.Default)
                    : null;
                var updateTables = args.TryGetProperty("updateTables", out var utEl) && utEl.ValueKind == JsonValueKind.Array
                    ? JsonSerializer.Deserialize<List<PptxTableUpdateOp>>(utEl.GetRawText(), RpcJsonOptions.Default)
                    : null;
                var cloneSlides = args.TryGetProperty("cloneSlides", out var csEl) && csEl.ValueKind == JsonValueKind.Array
                    ? JsonSerializer.Deserialize<List<PptxSlideCloneOp>>(csEl.GetRawText(), RpcJsonOptions.Default)
                    : null;
                var deleteSlides = args.TryGetProperty("deleteSlides", out var dsEl) && dsEl.ValueKind == JsonValueKind.Array
                    ? JsonSerializer.Deserialize<List<int>>(dsEl.GetRawText(), RpcJsonOptions.Default)
                    : null;
                var reorderSlides = args.TryGetProperty("reorderSlides", out var rsEl) && rsEl.ValueKind == JsonValueKind.Array
                    ? JsonSerializer.Deserialize<List<int>>(rsEl.GetRawText(), RpcJsonOptions.Default)
                    : null;
                var setNotes = args.TryGetProperty("setNotes", out var snEl) && snEl.ValueKind == JsonValueKind.Array
                    ? JsonSerializer.Deserialize<List<PptxSlideNotesOp>>(snEl.GetRawText(), RpcJsonOptions.Default)
                    : null;
                var rawImages = args.TryGetProperty("replaceImages", out var riEl) && riEl.ValueKind == JsonValueKind.Array
                    ? JsonSerializer.Deserialize<List<PptxImageReplaceOp>>(riEl.GetRawText(), RpcJsonOptions.Default)
                    : null;
                var replaceImages = rawImages
                    ?.Select(img => string.IsNullOrWhiteSpace(img.ImagePath)
                        ? img
                        : img with { ImagePath = ResolveToolPathOrThrow(workspaceRoot, img.ImagePath, $"Cannot resolve image path '{img.ImagePath}' without an active workspace.") })
                    .ToList();

                var req = new PptxUpdateRequest(
                    Path: fullPath,
                    OutputPath: string.IsNullOrWhiteSpace(outputPathArg) ? null : resolvedOutput,
                    ReplacePlaceholders: replacePlaceholders,
                    SetShapeTexts: setShapeTexts,
                    UpdateTables: updateTables,
                    CloneSlides: cloneSlides,
                    DeleteSlides: deleteSlides,
                    ReorderSlides: reorderSlides,
                    SetNotes: setNotes,
                    ReplaceImages: replaceImages);

                var res = new OfficePptxUpdater().Update(req);
                turnState.RecordFileTouch(res.OutputPath, "edit", pptxSnapshotId);
                return new ToolCoreResult(
                    $"Updated {res.OutputPath}: {res.PlaceholdersReplaced} placeholder(s), {res.ShapesUpdated} shape(s), {res.TablesUpdated} table cell(s), {res.SlidesCloned} cloned, {res.SlidesDeleted} deleted.",
                    SnapshotId: pptxSnapshotId,
                    TargetPath: res.OutputPath);
            }
            case "web_fetch":
            {
                var url = GetRequiredString(args, "url");
                var res = await _webFetch.FetchAsync(url, ct).ConfigureAwait(false);
                var wrapped = turnState.SecurityContext.WrapUntrustedData(url, res.Content);
                return new ToolCoreResult(wrapped, TargetPath: url);
            }
            case "web_search":
            {
                if (_webSearch is null)
                {
                    throw new ToolExecutionException(
                        ToolErrorCode.SCHEMA_VALIDATION,
                        retryable: false,
                        summary: "web_search is not configured in this AgentLoop instance.");
                }

                var query = GetRequiredString(args, "query");
                var maxResults = GetInt(args, "maxResults") ?? 5;
                var allowedDomains = ParseStringList(args, "allowedDomains");
                var blockedDomains = ParseStringList(args, "blockedDomains");
                var freshness = GetString(args, "freshness");
                var searchRes = await _webSearch.SearchAsync(query, maxResults, allowedDomains, blockedDomains, freshness, ct).ConfigureAwait(false);
                var wrapped = turnState.SecurityContext.WrapUntrustedData($"web_search:{query}", searchRes.FormattedText);
                return new ToolCoreResult(wrapped, TargetPath: query);
            }
            case "browser_navigate":
            {
                var browser = RequireBrowserService();
                var url = GetRequiredString(args, "url");
                var waitUntil = GetString(args, "waitUntil");
                var navRes = await browser.NavigateAsync(url, waitUntil, ct, sessionId: sessionId).ConfigureAwait(false);
                turnState.SecurityContext.MarkUntrustedInput(navRes.Url);
                var json = JsonSerializer.Serialize(navRes, RpcJsonOptions.Default);
                var wrappedNav = turnState.SecurityContext.WrapUntrustedData(
                    string.IsNullOrWhiteSpace(navRes.Url) ? "browser:navigate" : navRes.Url,
                    json);
                return new ToolCoreResult(wrappedNav, TargetPath: navRes.Url);
            }
            case "browser_snapshot":
            {
                var browser = RequireBrowserService();
                var maxNodes = GetInt(args, "maxNodes") ?? 120;
                var snapRes = await browser.SnapshotAsync(maxNodes, ct, sessionId: sessionId).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(snapRes.Url))
                {
                    turnState.SecurityContext.MarkUntrustedInput(snapRes.Url);
                }
                var body = $"URL: {snapRes.Url}\nTitle: {snapRes.Title}\nNodes: {snapRes.ReturnedNodes}/{snapRes.TotalNodesBeforeCompression}{(snapRes.Truncated ? " (truncated)" : string.Empty)}\n{snapRes.SnapshotText}";
                var wrappedTree = turnState.SecurityContext.WrapUntrustedData(
                    string.IsNullOrWhiteSpace(snapRes.Url) ? "browser:current" : snapRes.Url,
                    body);
                return new ToolCoreResult(wrappedTree, TargetPath: snapRes.Url);
            }
            case "browser_act":
            {
                var browser = RequireBrowserService();
                var refId = GetRequiredString(args, "ref");
                var action = GetRequiredString(args, "action");
                var value = GetString(args, "value");
                var actRes = await browser.ActAsync(refId, action, value, ct, sessionId: sessionId).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(actRes.Url))
                {
                    turnState.SecurityContext.MarkUntrustedInput(actRes.Url);
                }
                var actJson = JsonSerializer.Serialize(actRes, RpcJsonOptions.Default);
                var wrappedAct = turnState.SecurityContext.WrapUntrustedData(
                    string.IsNullOrWhiteSpace(actRes.Url) ? "browser:act" : actRes.Url,
                    actJson);
                return new ToolCoreResult(wrappedAct, TargetPath: actRes.Url);
            }
            case "browser_fill_form":
            {
                var browser = RequireBrowserService();
                if (!args.TryGetProperty("fields", out var fieldsEl) || fieldsEl.ValueKind != JsonValueKind.Array)
                {
                    throw new ToolExecutionException(
                        ToolErrorCode.SCHEMA_VALIDATION,
                        retryable: true,
                        summary: "browser_fill_form requires a 'fields' array of { ref, value }.");
                }
                var fields = JsonSerializer.Deserialize<List<BrowserFillField>>(fieldsEl.GetRawText(), RpcJsonOptions.Default) ?? [];
                var fillRes = await browser.FillFormAsync(fields, ct, sessionId: sessionId).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(fillRes.Url))
                {
                    turnState.SecurityContext.MarkUntrustedInput(fillRes.Url);
                }
                var fillJson = JsonSerializer.Serialize(fillRes, RpcJsonOptions.Default);
                var wrappedFill = turnState.SecurityContext.WrapUntrustedData(
                    string.IsNullOrWhiteSpace(fillRes.Url) ? "browser:fill_form" : fillRes.Url,
                    fillJson);
                return new ToolCoreResult(wrappedFill, TargetPath: fillRes.Url);
            }
            case "browser_extract":
            {
                var browser = RequireBrowserService();
                var mode = GetRequiredString(args, "mode");
                var selector = GetString(args, "selector");
                var extractRes = await browser.ExtractAsync(mode, selector, ct, sessionId: sessionId).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(extractRes.Url))
                {
                    turnState.SecurityContext.MarkUntrustedInput(extractRes.Url);
                }
                var extractBody = $"Mode: {extractRes.Mode} | URL: {extractRes.Url} | Rows: {extractRes.RowCount}\n{extractRes.Content}";
                var wrapped = turnState.SecurityContext.WrapUntrustedData(
                    string.IsNullOrWhiteSpace(extractRes.Url) ? "browser:extract" : extractRes.Url,
                    extractBody);
                return new ToolCoreResult(wrapped, TargetPath: extractRes.Url);
            }
            case "browser_screenshot":
            {
                var browser = RequireBrowserService();
                var fullPage = GetBool(args, "fullPage") ?? false;
                var baseScreenshotsDir = Path.GetFullPath(Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "WorkFunny",
                    "cache",
                    "screenshots"));
                var safeSessionSegment = SanitizeScreenshotSessionSegment(sessionId);
                var cacheDir = Path.GetFullPath(Path.Combine(baseScreenshotsDir, safeSessionSegment));
                if (!PermissionGuard.IsInsideDirectory(baseScreenshotsDir, cacheDir))
                {
                    throw new ToolExecutionException(
                        ToolErrorCode.PERMISSION_DENIED,
                        retryable: false,
                        summary: $"Invalid session screenshot cache path for session '{sessionId}'.");
                }
                var shotRes = await browser.ScreenshotAsync(cacheDir, fullPage, ct, sessionId: sessionId).ConfigureAwait(false);
                turnState.RecordFileTouch(shotRes.FilePath, "write");
                return new ToolCoreResult(JsonSerializer.Serialize(shotRes, RpcJsonOptions.Default), TargetPath: shotRes.FilePath);
            }
            case "browser_handoff":
            {
                var browser = RequireBrowserService();
                var reason = GetRequiredString(args, "reason");
                var instructions = GetRequiredString(args, "instructions");
                var handoffRes = await browser.HandoffAsync(sessionId, turnId, reason, instructions, turnState.NonInteractive, ct, permissionMode: permissionMode).ConfigureAwait(false);
                return new ToolCoreResult(JsonSerializer.Serialize(handoffRes, RpcJsonOptions.Default), TargetPath: handoffRes.CurrentUrl);
            }
            case "desktop_screenshot":
            {
                var x = GetInt(args, "x");
                var y = GetInt(args, "y");
                var width = GetInt(args, "width");
                var height = GetInt(args, "height");
                var shot = _desktopAutomation.Value.CaptureScreenshot(x, y, width, height);
                turnState.RecordFileTouch(shot.FilePath, "write");
                return new ToolCoreResult(JsonSerializer.Serialize(shot, RpcJsonOptions.Default), TargetPath: shot.FilePath);
            }
            case "desktop_window":
            {
                var action = GetRequiredString(args, "action").Trim().ToLowerInvariant();
                var titleContains = GetString(args, "titleContains");
                long? handle = args.TryGetProperty("handle", out var hEl) && hEl.ValueKind == JsonValueKind.Number && hEl.TryGetInt64(out var hv) ? hv : null;
                if (action == "list")
                {
                    var maxResults = GetInt(args, "maxResults") ?? 30;
                    var windows = _desktopAutomation.Value.ListWindows(titleContains, maxResults);
                    return new ToolCoreResult(JsonSerializer.Serialize(new { count = windows.Count, windows }, RpcJsonOptions.Default));
                }
                if (action == "focus")
                {
                    var focusRes = _desktopAutomation.Value.FocusWindow(titleContains, handle);
                    return new ToolCoreResult(JsonSerializer.Serialize(focusRes, RpcJsonOptions.Default));
                }
                throw new ToolExecutionException(ToolErrorCode.SCHEMA_VALIDATION, false, $"Unsupported desktop_window action '{action}'. Expected 'list' or 'focus'.");
            }
            case "desktop_mouse":
            {
                var action = GetRequiredString(args, "action");
                var x = GetInt(args, "x") ?? throw new ToolExecutionException(ToolErrorCode.SCHEMA_VALIDATION, false, "desktop_mouse requires integer 'x'.");
                var y = GetInt(args, "y") ?? throw new ToolExecutionException(ToolErrorCode.SCHEMA_VALIDATION, false, "desktop_mouse requires integer 'y'.");
                var endX = GetInt(args, "endX");
                var endY = GetInt(args, "endY");
                var delta = GetInt(args, "delta") ?? -120;
                var button = GetString(args, "button") ?? "left";
                var mouseRes = _desktopAutomation.Value.PerformMouse(action, x, y, endX, endY, delta, button);
                return new ToolCoreResult(JsonSerializer.Serialize(mouseRes, RpcJsonOptions.Default));
            }
            case "desktop_keyboard":
            {
                var action = GetRequiredString(args, "action");
                var text = GetString(args, "text");
                IReadOnlyList<string>? keys = args.TryGetProperty("keys", out var kEl) && kEl.ValueKind == JsonValueKind.Array
                    ? kEl.EnumerateArray().Select(e => e.GetString() ?? string.Empty).Where(s => !string.IsNullOrWhiteSpace(s)).ToList()
                    : null;
                var kbRes = _desktopAutomation.Value.PerformKeyboard(action, text, keys);
                return new ToolCoreResult(JsonSerializer.Serialize(kbRes, RpcJsonOptions.Default));
            }
            case "ask_user_question":
            {
                if (_askUserBroker is null)
                {
                    throw new ToolExecutionException(
                        ToolErrorCode.SCHEMA_VALIDATION,
                        retryable: false,
                        summary: "ask_user_question broker is not configured in this AgentLoop instance.");
                }
                if (!args.TryGetProperty("questions", out var qEl) || qEl.ValueKind != JsonValueKind.Array)
                {
                    throw new ToolExecutionException(
                        ToolErrorCode.SCHEMA_VALIDATION,
                        retryable: true,
                        summary: "ask_user_question requires a 'questions' array.");
                }
                var questions = JsonSerializer.Deserialize<List<UserQuestionItem>>(qEl.GetRawText(), RpcJsonOptions.Default) ?? [];
                var answerRes = await _askUserBroker.AskAsync(
                    sessionId,
                    turnId,
                    questions,
                    permissionMode,
                    turnState.NonInteractive,
                    ct).ConfigureAwait(false);
                return new ToolCoreResult(JsonSerializer.Serialize(answerRes, RpcJsonOptions.Default), TargetPath: "ask_user_question");
            }
            case "tool_search":
            {
                if (_mcp is null)
                {
                    return new ToolCoreResult("No MCP manager is configured.", TargetPath: "tool_search");
                }
                var query = GetRequiredString(args, "query");
                var maxResults = GetInt(args, "maxResults") ?? ToolSearchIndex.DefaultMaxResults;
                var searchRes = _mcp.BuildToolSearchIndex(turnState.EnabledMcps).SearchDetailed(query, maxResults);
                var filteredHits = searchRes.Hits
                    .Where(h => (turnState.EnabledMcps is not { Count: > 0 } || McpManager.IsToolFromAllowedServers(h.Entry.QualifiedName, turnState.EnabledMcps))
                             && (turnState.AllowedToolNames is not { Count: > 0 } || turnState.AllowedToolNames.Contains(h.Entry.QualifiedName))
                             && (turnState.DisallowedToolNames is not { Count: > 0 } || !turnState.DisallowedToolNames.Contains(h.Entry.QualifiedName)))
                    .ToList();
                var candidateNames = filteredHits
                    .Select(h => h.Entry.QualifiedName)
                    .ToList();

                var newlyActivated = turnState.ToolActivationState.ActivateRange(candidateNames);
                if (newlyActivated.Count > 0)
                {
                    var defsToAppend = new List<ToolDefinition>(newlyActivated.Count);
                    foreach (var q in newlyActivated)
                    {
                        var def = _mcp.GetToolDefinitionByQualifiedName(q);
                        if (def is not null)
                        {
                            defsToAppend.Add(def);
                        }
                    }
                    turnState.AppendActivatedTools(defsToAppend);
                }

                var payload = new
                {
                    query,
                    mode = searchRes.Mode,
                    timedOut = searchRes.TimedOut,
                    error = searchRes.Error,
                    matched = filteredHits.Select(h => new
                    {
                        qualifiedName = h.Entry.QualifiedName,
                        server = h.Entry.ServerName,
                        tool = h.Entry.ToolName,
                        description = h.Entry.Description,
                        score = Math.Round(h.Score, 3),
                        mode = h.MatchMode,
                        alreadyActive = turnState.ToolActivationState.Contains(h.Entry.QualifiedName)
                    }),
                    newlyActivated,
                    totalActiveDeferred = turnState.ToolActivationState.Count
                };
                return new ToolCoreResult(JsonSerializer.Serialize(payload, RpcJsonOptions.Default), TargetPath: "tool_search");
            }
            case "update_plan":
            {
                JsonElement stepsEl;
                if (args.TryGetProperty("steps", out var sEl) && sEl.ValueKind == JsonValueKind.Array)
                {
                    stepsEl = sEl;
                }
                else if (args.TryGetProperty("tasks", out var tEl) && tEl.ValueKind == JsonValueKind.Array)
                {
                    stepsEl = tEl;
                }
                else
                {
                    throw new ArgumentException("Missing 'steps' array for update_plan.");
                }

                var submittedNodes = ParseTaskNodes(stepsEl);
                var existingGraph = turnState.TaskGraph;
                var existingById = existingGraph is { Count: > 0 }
                    ? existingGraph.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase)
                    : null;
                var sharesAnyId = existingById is not null && submittedNodes.Any(n => existingById.ContainsKey(n.Id));

                var mergedList = new List<TaskNodeDto>(submittedNodes.Count);
                foreach (var node in submittedNodes)
                {
                    if (sharesAnyId && existingById!.TryGetValue(node.Id, out var prev))
                    {
                        mergedList.Add(node with
                        {
                            DependsOn = node.DependsOn.Count > 0 ? node.DependsOn : prev.DependsOn,
                            Owner = node.Owner ?? prev.Owner,
                            AcceptanceCriteria = !string.IsNullOrWhiteSpace(node.AcceptanceCriteria)
                                ? node.AcceptanceCriteria
                                : prev.AcceptanceCriteria,
                            VerificationNote = !string.IsNullOrWhiteSpace(node.VerificationNote)
                                ? node.VerificationNote
                                : prev.VerificationNote,
                            Artifacts = node.Artifacts ?? prev.Artifacts
                        });
                    }
                    else
                    {
                        mergedList.Add(node);
                    }
                }

                // Preserve unmentioned tasks if caller issued a partial update against an existing TaskGraph
                if (sharesAnyId && existingGraph is not null && submittedNodes.Count < existingGraph.Count)
                {
                    var submittedIds = new HashSet<string>(submittedNodes.Select(n => n.Id), StringComparer.OrdinalIgnoreCase);
                    foreach (var existingNode in existingGraph)
                    {
                        if (!submittedIds.Contains(existingNode.Id))
                        {
                            mergedList.Add(existingNode);
                        }
                    }
                }

                var dagCheck = TaskGraphEngine.ValidateAcyclicAndReferences(mergedList);
                if (!dagCheck.IsValid)
                {
                    throw new ArgumentException($"Invalid plan task graph: {dagCheck.ErrorMessage}");
                }

                // Enforce DependsOn and VerificationNote gates via TaskGraphEngine.UpdateTaskStatus
                IReadOnlyList<TaskNodeDto> enforcedGraph = mergedList.Select(n =>
                {
                    if (sharesAnyId && existingById!.TryGetValue(n.Id, out var prev))
                    {
                        return n with
                        {
                            Status = prev.Status,
                            VerificationNote = prev.VerificationNote
                        };
                    }
                    return n with
                    {
                        Status = TaskNodeStatus.Pending,
                        VerificationNote = null
                    };
                }).ToList();

                var desiredById = mergedList.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
                foreach (var orderedId in dagCheck.TopologicalOrder)
                {
                    var desired = desiredById[orderedId];
                    var current = enforcedGraph.First(n => string.Equals(n.Id, orderedId, StringComparison.OrdinalIgnoreCase));
                    if (!string.Equals(current.Status, desired.Status, StringComparison.Ordinal) ||
                        desired.Status is TaskNodeStatus.InProgress or TaskNodeStatus.Done)
                    {
                        var updateRes = TaskGraphEngine.UpdateTaskStatus(
                            enforcedGraph,
                            desired.Id,
                            desired.Status,
                            desired.VerificationNote,
                            desired.Artifacts);
                        if (!updateRes.Succeeded)
                        {
                            throw new ArgumentException($"{updateRes.ErrorCode}: {updateRes.ErrorMessage}");
                        }
                        enforcedGraph = updateRes.UpdatedTasks;
                    }
                }

                var taskNodes = enforcedGraph;
                var steps = taskNodes
                    .Select(t => new PlanStepDto(t.Id, t.Title, t.Status))
                    .ToList();
                var title = GetString(args, "title") ?? turnState.ActivePlanTitle ?? "Execution Plan";
                var planMarkdown = GetString(args, "planMarkdown") ?? turnState.ActivePlanMarkdown ?? FormatTaskNodesMarkdown(title, taskNodes);

                turnState.PlanSteps = steps;
                turnState.TaskGraph = taskNodes;
                turnState.ActivePlanTitle = title;
                turnState.ActivePlanMarkdown = planMarkdown;
                if (string.IsNullOrWhiteSpace(turnState.ActivePlanState) || turnState.ActivePlanState == PlanStates.Idle)
                {
                    turnState.ActivePlanState = workMode == WorkModes.Plan ? PlanStates.Planning : PlanStates.Executing;
                }

                if (_db.GetSession(sessionId) is not null)
                {
                    var planId = turnState.ActivePlanId ??= $"plan_{Guid.NewGuid():N}"[..16];
                    var existingPlan = _db.GetSessionPlan(planId);
                    var now = DateTimeOffset.UtcNow;
                    var planDto = new SessionPlanDto(
                        planId,
                        sessionId,
                        turnState.ActivePlanState,
                        title,
                        planMarkdown,
                        taskNodes,
                        existingPlan?.ClearedContextOnApprove ?? false,
                        existingPlan?.CreatedAt ?? now,
                        now);
                    _db.SaveSessionPlan(planDto);
                    _db.UpdateSessionActivePlanAndWorkingState(sessionId, activePlanJson: JsonSerializer.Serialize(planDto, RpcJsonOptions.Default));
                }

                emit("chat.planUpdated", new ChatPlanUpdatedEvent(sessionId, turnId, steps));
                return new ToolCoreResult($"Plan updated ({steps.Count} step(s)).");
            }
            case "exit_plan_mode":
            {
                var title = GetRequiredString(args, "title");
                var planMarkdown = GetRequiredString(args, "planMarkdown");
                var currentState = string.IsNullOrWhiteSpace(turnState.ActivePlanState)
                    ? PlanStates.Idle
                    : turnState.ActivePlanState!;
                if (currentState is PlanStates.Idle or PlanStates.Executing or PlanStates.AwaitingApproval)
                {
                    var toPlanning = TaskGraphEngine.TransitionPlanState(currentState, PlanStates.Planning);
                    if (!toPlanning.Succeeded)
                    {
                        throw new ArgumentException($"INVALID_PLAN_TRANSITION: {toPlanning.ErrorMessage}");
                    }
                    currentState = toPlanning.ResultingState;
                }
                var toApproval = TaskGraphEngine.TransitionPlanState(currentState, PlanStates.AwaitingApproval);
                if (!toApproval.Succeeded)
                {
                    throw new ArgumentException($"INVALID_PLAN_TRANSITION: {toApproval.ErrorMessage}");
                }

                IReadOnlyList<TaskNodeDto> taskNodes = [];
                if (args.TryGetProperty("tasks", out var tasksEl) && tasksEl.ValueKind == JsonValueKind.Array)
                {
                    taskNodes = ValidateInitialSubmittedPlanTasks(ParseTaskNodes(tasksEl));
                }
                else if (args.TryGetProperty("steps", out var stepsEl) && stepsEl.ValueKind == JsonValueKind.Array)
                {
                    taskNodes = ValidateInitialSubmittedPlanTasks(ParseTaskNodes(stepsEl));
                }
                else if (turnState.TaskGraph is { Count: > 0 })
                {
                    taskNodes = turnState.TaskGraph;
                }

                var steps = taskNodes.Select(t => new PlanStepDto(t.Id, t.Title, t.Status)).ToList();
                var planId = turnState.ActivePlanId ??= $"plan_{Guid.NewGuid():N}"[..16];
                var now = DateTimeOffset.UtcNow;
                var planDto = new SessionPlanDto(
                    planId,
                    sessionId,
                    PlanStates.AwaitingApproval,
                    title,
                    planMarkdown,
                    taskNodes,
                    ClearedContextOnApprove: false,
                    CreatedAt: now,
                    UpdatedAt: now);

                string? savedPlanFile = null;
                if (!string.IsNullOrWhiteSpace(workspaceRoot))
                {
                    var plansDir = Path.Combine(workspaceRoot, ".workfunny", "plans");
                    Directory.CreateDirectory(plansDir);
                    savedPlanFile = Path.Combine(plansDir, $"{planId}.md");
                    var fullDoc = $"# {title}\n\n{planMarkdown}\n";
                    await File.WriteAllTextAsync(savedPlanFile, fullDoc, Encoding.UTF8, ct).ConfigureAwait(false);
                }

                if (_db.GetSession(sessionId) is not null)
                {
                    _db.SaveSessionPlan(planDto);
                    _db.UpdateSessionActivePlanAndWorkingState(sessionId, activePlanJson: JsonSerializer.Serialize(planDto, RpcJsonOptions.Default));
                }

                turnState.ActivePlanTitle = title;
                turnState.ActivePlanMarkdown = planMarkdown;
                turnState.ActivePlanState = PlanStates.AwaitingApproval;
                turnState.TaskGraph = taskNodes;
                turnState.PlanSteps = steps;
                turnState.AwaitingPlanApproval = true;

                emit("chat.planReady", new PlanReadyEvent(sessionId, turnId, planMarkdown, steps, planId, taskNodes));
                var fileNote = savedPlanFile is not null ? $" Saved to '{savedPlanFile}'." : string.Empty;
                return new ToolCoreResult($"Plan '{title}' submitted (planId={planId}, state={PlanStates.AwaitingApproval}).{fileNote}");
            }
            case "spawn_subagent":
            {
                if (_subagents is null)
                {
                    throw new NotSupportedException("SubagentRunner is not configured.");
                }
                var role = GetRequiredString(args, "role");
                var task = GetRequiredString(args, "task");
                var scope = GetString(args, "workspaceScope");
                var expertId = GetString(args, "expertId");
                var preset = GetString(args, "preset");
                var modelTier = GetString(args, "modelTier");
                var maxSteps = GetInt(args, "maxSteps");
                var resumeSubagentId = GetString(args, "resumeSubagentId");
                var outputJsonSchema = GetString(args, "outputJsonSchema");
                IReadOnlyList<string>? allowed = ParseStringList(args, "allowedTools");
                IReadOnlyList<string>? disallowed = ParseStringList(args, "disallowedTools");
                IReadOnlyList<string>? allowedPaths = ParseStringList(args, "allowedPaths");

                var subResult = await _subagents.RunWithResultAsync(
                    sessionId,
                    turnId,
                    role,
                    task,
                    modelId,
                    string.IsNullOrWhiteSpace(workspaceRoot) ? null : workspaceRoot,
                    scope ?? string.Empty,
                    allowed,
                    expertId,
                    emit,
                    ct,
                    parentPermissionMode: permissionMode,
                    workspaceId: workspaceId,
                    workMode: workMode,
                    preset: preset,
                    modelTierOverride: modelTier,
                    maxStepsOverride: maxSteps,
                    budgetTracker: turnState.BudgetTracker,
                    resumeSubagentId: resumeSubagentId,
                    parentToolCallId: toolCallId,
                    allowedPaths: allowedPaths,
                    disallowedTools: disallowed,
                    outputJsonSchema: outputJsonSchema,
                    securityContext: turnState.SecurityContext,
                    parentAllowedPaths: turnState.AllowedPathPrefixes,
                    parentBashRules: turnState.BashRules).ConfigureAwait(false);
                if (subResult.UsageSummary is not null)
                {
                    turnState.AddSubagentUsage(subResult.UsageSummary);
                }
                return new ToolCoreResult(subResult.FinalContent);
            }
            case "save_memory":
            {
                var category = GetString(args, "category") ?? MemoryCategories.Fact;
                var content = GetRequiredString(args, "content");
                var saved = _memory.Save(new MemorySaveRequest(null, category, content, workspaceId));
                return new ToolCoreResult($"Saved memory [{saved.Category}] (id={saved.Id}).");
            }
            case "search_memory":
            {
                var query = GetRequiredString(args, "query");
                var weightedHits = _memory.SearchWeighted(query, workspaceId, 20);
                if (string.IsNullOrWhiteSpace(workspaceId))
                {
                    weightedHits = weightedHits
                        .Where(h => string.Equals(h.Memory.Scope, MemoryScopes.Global, StringComparison.OrdinalIgnoreCase)
                                 && string.IsNullOrWhiteSpace(h.Memory.WorkspaceId))
                        .ToList();
                }
                if (weightedHits.Count == 0)
                {
                    return new ToolCoreResult("No matching memories found.");
                }
                turnState.SecurityContext.MarkPrivateData($"memory:{query}");
                var formatted = string.Join('\n', weightedHits.Select(h =>
                    $"- [{h.Memory.Category}] ({h.Memory.Title}) {h.Memory.Content}"));
                return new ToolCoreResult(formatted);
            }
            case "render_a2ui":
            {
                var resultJson = A2uiToolHandler.Execute(args);
                return new ToolCoreResult(resultJson, TargetPath: "render_a2ui");
            }
            case "search_knowledge":
            {
                if (string.IsNullOrWhiteSpace(workspaceId))
                {
                    return new ToolCoreResult("Current session is a temporary session with no bound workspace; workspace knowledge search is disabled to prevent cross-project data leakage.");
                }
                var query = GetRequiredString(args, "query");
                var limit = GetInt(args, "limit") ?? 10;
                var hits = await _knowledge.SearchHybridAsync(query, limit, workspaceId, ct).ConfigureAwait(false);
                if (hits.Count == 0)
                {
                    return new ToolCoreResult("No matching knowledge base documents found.");
                }
                turnState.SecurityContext.MarkPrivateData($"knowledge:{query}");
                return new ToolCoreResult(string.Join('\n', hits.Select(h => $"[{h.Title}] ({h.Path}): {h.Snippet}")));
            }
            case "load_skill":
            {
                if (_skills is null)
                {
                    throw new NotSupportedException("SkillLoader is not configured.");
                }

                var name = GetRequiredString(args, "name");
                var assetPath = GetString(args, "assetPath");
                var copyTemplateTo = GetString(args, "copyTemplateTo");

                SkillLoader? scopedSkills = null;
                var effectiveSkills = _skills;
                if (!string.IsNullOrWhiteSpace(workspaceRoot))
                {
                    scopedSkills = new SkillLoader(_skills.SkillsRoot, workspaceRoot);
                    effectiveSkills = scopedSkills;
                }
                else if (!string.IsNullOrWhiteSpace(_skills.WorkspaceSkillsRoot))
                {
                    scopedSkills = new SkillLoader(_skills.SkillsRoot, workspaceRoot: null);
                    effectiveSkills = scopedSkills;
                }

                try
                {
                var meta = effectiveSkills.GetSkillMetadata(name);
                var varCtx = new ExtensionVariableContext(
                    SkillDir: meta?.SkillDir ?? string.Empty,
                    PluginRoot: meta?.SkillDir,
                    WorkspaceDir: string.IsNullOrWhiteSpace(workspaceRoot) ? null : workspaceRoot,
                    SessionId: sessionId);

                var loaded = effectiveSkills.LoadSkillAsset(name, assetPath, copyTemplateTo, varCtx);
                turnState.RecordLoadedSkill(loaded.Name);

                if (loaded.IsFork &&
                    string.IsNullOrWhiteSpace(assetPath) &&
                    string.IsNullOrWhiteSpace(copyTemplateTo) &&
                    _subagents is not null)
                {
                    var isReadOnlyWorkMode = workMode is WorkModes.Plan or WorkModes.Ask;
                    var forkModel = !string.IsNullOrWhiteSpace(loaded.Model) ? loaded.Model! : modelId;
                    var allowedTools = loaded.AllowedTools is { Count: > 0 } ? loaded.AllowedTools : null;
                    var forkScope = !isReadOnlyWorkMode &&
                        allowedTools is not null &&
                        allowedTools.Any(WriteOrMutatingTools.Contains)
                        ? "write"
                        : "readonly";
                    var forkParentPermission = isReadOnlyWorkMode
                        ? PermissionGuard.MinPrivilege(permissionMode, PermissionModes.ReadOnly)
                        : permissionMode;

                    var forkResult = await _subagents.RunWithResultAsync(
                        sessionId,
                        turnId,
                        role: $"skill:{loaded.Name}",
                        task: loaded.Content,
                        modelId: forkModel,
                        workspaceRoot: string.IsNullOrWhiteSpace(workspaceRoot) ? null : workspaceRoot,
                        workspaceScope: forkScope,
                        allowedTools: allowedTools,
                        expertId: null,
                        emit: emit,
                        ct: ct,
                        parentPermissionMode: forkParentPermission,
                        workspaceId: workspaceId,
                        workMode: workMode,
                        modelTierOverride: isReadOnlyWorkMode ? ModelTiers.Fast : null,
                        budgetTracker: turnState.BudgetTracker,
                        parentToolCallId: toolCallId,
                        securityContext: turnState.SecurityContext).ConfigureAwait(false);

                    if (forkResult.UsageSummary is not null)
                    {
                        turnState.AddSubagentUsage(forkResult.UsageSummary);
                    }

                    return new ToolCoreResult(forkResult.FinalContent);
                }

                var sb = new StringBuilder();
                sb.AppendLine($"# Skill: {loaded.Name}");
                if (!string.IsNullOrWhiteSpace(loaded.Description))
                {
                    sb.AppendLine($"Description: {loaded.Description}");
                }
                sb.AppendLine($"SkillDir: {loaded.SkillDir}");
                if (loaded.CopiedToPath is not null)
                {
                    sb.AppendLine($"CopiedTo: {loaded.CopiedToPath} ({loaded.CopiedBytes ?? 0} bytes)");
                }
                sb.AppendLine();
                sb.AppendLine(loaded.Content);

                if (string.IsNullOrWhiteSpace(assetPath))
                {
                    if (loaded.References.Count > 0)
                    {
                        sb.AppendLine();
                        sb.AppendLine($"References: {string.Join(", ", loaded.References)}");
                    }
                    if (loaded.Templates.Count > 0)
                    {
                        sb.AppendLine($"Templates: {string.Join(", ", loaded.Templates)}");
                    }
                    if (loaded.Scripts.Count > 0)
                    {
                        sb.AppendLine($"Scripts: {string.Join(", ", loaded.Scripts)}");
                    }
                }

                return new ToolCoreResult(sb.ToString().TrimEnd());
                }
                finally
                {
                    scopedSkills?.Dispose();
                }
            }
            case "lsp_diagnostics":
            {
                if (_lspTools is null)
                {
                    throw new NotSupportedException("LspToolHandler is not configured.");
                }
                var path = GetRequiredString(args, "path");
                var previousResultId = GetString(args, "previousResultId");
                var diagRes = await _lspTools.DiagnosticsAsync(workspaceRoot, path, previousResultId, ct).ConfigureAwait(false);
                // Read-only diagnostic query must NEVER set HasPassingBuildOrTestSinceLastEdit.
                return new ToolCoreResult(FormatLspDiagnosticsResult(diagRes));
            }
            case "lsp_definition":
            {
                if (_lspTools is null)
                {
                    throw new NotSupportedException("LspToolHandler is not configured.");
                }
                var path = GetRequiredString(args, "path");
                var line = GetInt(args, "line") ?? throw new ArgumentException("Parameter 'line' is required.");
                var character = GetInt(args, "character") ?? throw new ArgumentException("Parameter 'character' is required.");
                var defRes = await _lspTools.DefinitionAsync(workspaceRoot, path, line, character, ct).ConfigureAwait(false);
                return new ToolCoreResult(FormatLspLocationsResult("Definition", defRes));
            }
            case "lsp_references":
            {
                if (_lspTools is null)
                {
                    throw new NotSupportedException("LspToolHandler is not configured.");
                }
                var path = GetRequiredString(args, "path");
                var line = GetInt(args, "line") ?? throw new ArgumentException("Parameter 'line' is required.");
                var character = GetInt(args, "character") ?? throw new ArgumentException("Parameter 'character' is required.");
                var includeDeclaration = GetBool(args, "includeDeclaration") ?? true;
                var refRes = await _lspTools.ReferencesAsync(workspaceRoot, path, line, character, includeDeclaration, ct).ConfigureAwait(false);
                return new ToolCoreResult(FormatLspLocationsResult("References", refRes));
            }
            case "lsp_hover":
            {
                if (_lspTools is null)
                {
                    throw new NotSupportedException("LspToolHandler is not configured.");
                }
                var path = GetRequiredString(args, "path");
                var line = GetInt(args, "line") ?? throw new ArgumentException("Parameter 'line' is required.");
                var character = GetInt(args, "character") ?? throw new ArgumentException("Parameter 'character' is required.");
                var hoverRes = await _lspTools.HoverAsync(workspaceRoot, path, line, character, ct).ConfigureAwait(false);
                var dirtyNote = hoverRes.BufferDirty ? " [bufferDirty]" : string.Empty;
                return new ToolCoreResult(hoverRes.Found
                    ? $"Hover ({hoverRes.Source}{dirtyNote}):\n{hoverRes.Markdown}"
                    : $"No hover information found (source: {hoverRes.Source}{dirtyNote}).");
            }
            case "lsp_symbols":
            {
                if (_lspTools is null)
                {
                    throw new NotSupportedException("LspToolHandler is not configured.");
                }
                var path = GetString(args, "path");
                var query = GetString(args, "query");
                var symRes = await _lspTools.SymbolsAsync(workspaceRoot, path, query, ct).ConfigureAwait(false);
                return new ToolCoreResult(FormatLspSymbolsResult(symRes));
            }
            case "lsp_rename_preview":
            {
                if (_lspTools is null)
                {
                    throw new NotSupportedException("LspToolHandler is not configured.");
                }
                var path = GetRequiredString(args, "path");
                var line = GetInt(args, "line") ?? throw new ArgumentException("Parameter 'line' is required.");
                var character = GetInt(args, "character") ?? throw new ArgumentException("Parameter 'character' is required.");
                var newName = GetRequiredString(args, "newName");
                var renameRes = await _lspTools.RenamePreviewAsync(workspaceRoot, path, line, character, newName, ct).ConfigureAwait(false);
                return new ToolCoreResult(renameRes.PreviewText);
            }
            default:
            {
                if (toolName.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase) &&
                    turnState.EnabledMcps is { Count: > 0 } &&
                    !McpManager.IsToolFromAllowedServers(toolName, turnState.EnabledMcps))
                {
                    throw new ToolExecutionException(
                        ToolErrorCode.PERMISSION_DENIED,
                        retryable: false,
                        summary: $"MCP tool '{toolName}' is not in the active expert's allowed MCP whitelist.");
                }
                if (_mcp is not null)
                {
                    var (handled, mcpOutput) = await _mcp.TryInvokeMcpToolAsync(toolName, args, ct).ConfigureAwait(false);
                    if (handled)
                    {
                        var output = toolName.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase)
                            ? turnState.SecurityContext.WrapUntrustedData($"mcp:{toolName}", mcpOutput)
                            : mcpOutput;
                        return new ToolCoreResult(output);
                    }
                }
                throw new NotSupportedException($"Unknown tool '{toolName}'.");
            }
        }
    }

    private PermissionEvaluationResult EvaluatePermission(
        string sessionId,
        string toolName,
        JsonElement args,
        string workspaceRoot,
        string permissionMode,
        string workMode,
        TurnExecutionState turnState,
        out string target)
    {
        if (string.Equals(toolName, "spawn_subagent", StringComparison.OrdinalIgnoreCase) && !turnState.AllowSubagents)
        {
            target = toolName;
            return new PermissionEvaluationResult(
                PermissionDecision.Denied,
                RiskLevel: "medium",
                Reason: "Subagents are disabled for this execution scope.",
                CanPersistRule: false);
        }

        if (turnState.DisallowedToolNames is { Count: > 0 } && turnState.DisallowedToolNames.Contains(toolName))
        {
            target = toolName;
            return new PermissionEvaluationResult(
                PermissionDecision.Denied,
                RiskLevel: "medium",
                Reason: $"Tool '{toolName}' is disallowed by execution policy.",
                CanPersistRule: false);
        }

        if (turnState.AllowedToolNames is { Count: > 0 } && !turnState.AllowedToolNames.Contains(toolName))
        {
            target = toolName;
            return new PermissionEvaluationResult(
                PermissionDecision.Denied,
                RiskLevel: "medium",
                Reason: $"Tool '{toolName}' is not in the allowed tools set for this execution scope.",
                CanPersistRule: false);
        }

        if (workMode == WorkModes.Plan && !PlanAllowedTools.Contains(toolName))
        {
            target = toolName;
            return new PermissionEvaluationResult(
                PermissionDecision.Denied,
                RiskLevel: "medium",
                Reason: $"Plan mode forbids '{toolName}'; only read-only inspection, load_skill, spawn_subagent, exit_plan_mode, and update_plan are allowed.",
                CanPersistRule: false);
        }

        if (workMode == WorkModes.Ask && AskBlockedTools.Contains(toolName))
        {
            target = toolName;
            return new PermissionEvaluationResult(
                PermissionDecision.Denied,
                RiskLevel: "medium",
                Reason: $"Ask mode forbids '{toolName}'.",
                CanPersistRule: false);
        }

        if (toolName == "tool_search")
        {
            target = GetString(args, "query") ?? toolName;
            var policyEval = _permissionPolicy.EvaluateNamedToolPolicy(toolName, permissionMode, target, sessionId);
            if (policyEval is not null && policyEval.Decision != PermissionDecision.Allowed)
            {
                return policyEval;
            }
            return new PermissionEvaluationResult(PermissionDecision.Allowed, RiskLevel: "low");
        }

        if (toolName is "spawn_subagent" or "save_memory" or "search_memory" or "search_knowledge" or "update_plan" or "exit_plan_mode" or "read_background_output" or "render_a2ui")
        {
            target = toolName;
            return new PermissionEvaluationResult(PermissionDecision.Allowed, RiskLevel: "low");
        }

        if (toolName == "ask_user_question")
        {
            target = "ask_user_question";
            var askPolicyEval = _permissionPolicy.EvaluateNamedToolPolicy(toolName, permissionMode, target, sessionId);
            if (askPolicyEval is not null && askPolicyEval.Decision != PermissionDecision.Allowed)
            {
                return askPolicyEval;
            }
            if (turnState.NonInteractive || PermissionModes.Normalize(permissionMode) == PermissionModes.DontAsk)
            {
                return new PermissionEvaluationResult(
                    PermissionDecision.Denied,
                    RiskLevel: "medium",
                    Reason: "ask_user_question is blocked in non-interactive or dont_ask mode.",
                    CanPersistRule: false);
            }
            return new PermissionEvaluationResult(PermissionDecision.Allowed, RiskLevel: "low");
        }

        if (toolName == "web_search")
        {
            var query = GetString(args, "query") ?? string.Empty;
            target = query;
            var normMode = PermissionModes.Normalize(permissionMode);
            var apiBase = string.IsNullOrWhiteSpace(turnState.ApiBaseUrl)
                ? "https://work.funny.gs.cn"
                : turnState.ApiBaseUrl.TrimEnd('/');
            var searchEndpointUrl = $"{apiBase}/api/tools/web-search";
            var cloudSearchEval = _permissionPolicy.EvaluateWebFetch(
                searchEndpointUrl,
                PermissionModes.AutoExecute,
                turnState.SecurityContext,
                sessionId: sessionId);
            if (cloudSearchEval.Decision == PermissionDecision.Denied)
            {
                return cloudSearchEval;
            }
            if (turnState.SecurityContext.HasPrivateData)
            {
                if (normMode == PermissionModes.DontAsk)
                {
                    return new PermissionEvaluationResult(
                        PermissionDecision.Denied,
                        RiskLevel: "high",
                        Reason: "Private data taint blocks automatic web_search in dont_ask mode.",
                        TaintWarning: true,
                        TaintDetail: "Private workspace/L2/L3 data was read in this turn before outbound web_search.",
                        CanPersistRule: false);
                }
                return new PermissionEvaluationResult(
                    PermissionDecision.NeedsConfirmation,
                    RiskLevel: "high",
                    Reason: "Private data was read in this turn; confirm before sending query to web_search.",
                    TaintWarning: true,
                    TaintDetail: "Private workspace/L2/L3 data was read in this turn before outbound web_search.",
                    CanPersistRule: false);
            }
            return cloudSearchEval.Decision == PermissionDecision.NeedsConfirmation
                ? cloudSearchEval
                : new PermissionEvaluationResult(PermissionDecision.Allowed, RiskLevel: "low");
        }

        if (toolName == "browser_navigate")
        {
            var url = GetString(args, "url") ?? string.Empty;
            target = url;
            return _permissionPolicy.EvaluateWebFetch(url, permissionMode, turnState.SecurityContext, sessionId: sessionId);
        }

        if (toolName is "browser_snapshot" or "browser_extract" or "browser_screenshot" or "desktop_screenshot")
        {
            target = toolName;
            var browserReadEval = _permissionPolicy.EvaluateNamedToolPolicy(toolName, permissionMode, target, sessionId);
            if (browserReadEval is not null && browserReadEval.Decision != PermissionDecision.Allowed)
            {
                return browserReadEval;
            }
            return new PermissionEvaluationResult(PermissionDecision.Allowed, RiskLevel: "low");
        }

        if (toolName == "desktop_window")
        {
            var winAction = (GetString(args, "action") ?? "list").Trim().ToLowerInvariant();
            target = $"desktop_window:{winAction}:{GetString(args, "titleContains") ?? string.Empty}";
            if (winAction == "list")
            {
                var listEval = _permissionPolicy.EvaluateNamedToolPolicy(toolName, permissionMode, target, sessionId);
                return listEval is not null && listEval.Decision != PermissionDecision.Allowed
                    ? listEval
                    : new PermissionEvaluationResult(PermissionDecision.Allowed, RiskLevel: "low");
            }
            var normWinMode = PermissionModes.Normalize(permissionMode);
            if (normWinMode is PermissionModes.Plan or PermissionModes.ReadOnly)
            {
                return new PermissionEvaluationResult(PermissionDecision.Denied, RiskLevel: "medium", Reason: $"{normWinMode} mode does not allow focusing desktop windows.", CanPersistRule: false);
            }
            return normWinMode == PermissionModes.AutoExecute
                ? new PermissionEvaluationResult(PermissionDecision.Allowed, RiskLevel: "medium")
                : new PermissionEvaluationResult(PermissionDecision.NeedsConfirmation, RiskLevel: "medium", Reason: $"Focusing desktop window '{target}' switches foreground UI and requires confirmation.", CanPersistRule: false);
        }

        if (toolName is "desktop_mouse" or "desktop_keyboard")
        {
            target = toolName == "desktop_mouse"
                ? $"{GetString(args, "action") ?? "mouse"}({GetInt(args, "x")},{GetInt(args, "y")})"
                : $"{GetString(args, "action") ?? "keyboard"}";
            var normGuiMode = PermissionModes.Normalize(permissionMode);
            var guiPolicy = _permissionPolicy.EvaluateNamedToolPolicy(toolName, permissionMode, target, sessionId);
            if (guiPolicy is not null && guiPolicy.Decision == PermissionDecision.Denied)
            {
                return guiPolicy;
            }
            if (normGuiMode is PermissionModes.Plan or PermissionModes.ReadOnly)
            {
                return new PermissionEvaluationResult(PermissionDecision.Denied, RiskLevel: "high", Reason: $"{normGuiMode} mode does not allow desktop GUI mouse/keyboard input.", CanPersistRule: false);
            }
            if (guiPolicy is not null && guiPolicy.Decision != PermissionDecision.Allowed)
            {
                return guiPolicy;
            }
            if (normGuiMode == PermissionModes.AutoExecute)
            {
                return new PermissionEvaluationResult(PermissionDecision.Allowed, RiskLevel: "high");
            }
            return normGuiMode == PermissionModes.DontAsk
                ? new PermissionEvaluationResult(PermissionDecision.Denied, RiskLevel: "high", Reason: "DontAsk mode blocks desktop GUI mouse/keyboard automation without explicit approval.", CanPersistRule: false)
                : new PermissionEvaluationResult(PermissionDecision.NeedsConfirmation, RiskLevel: "high", Reason: $"Desktop GUI control '{target}' sends real mouse/keyboard input and requires confirmation.", CanPersistRule: false);
        }

        if (toolName is "browser_act" or "browser_fill_form")
        {
            target = toolName == "browser_act"
                ? $"{GetString(args, "action") ?? "act"}:{GetString(args, "ref") ?? string.Empty}"
                : "browser_fill_form";
            var normMode = PermissionModes.Normalize(permissionMode);
            var browserActPolicy = _permissionPolicy.EvaluateNamedToolPolicy(toolName, permissionMode, target, sessionId);
            if (browserActPolicy is not null && browserActPolicy.Decision == PermissionDecision.Denied)
            {
                return browserActPolicy;
            }
            if (normMode is PermissionModes.Plan or PermissionModes.ReadOnly)
            {
                return new PermissionEvaluationResult(
                    PermissionDecision.Denied,
                    RiskLevel: "medium",
                    Reason: $"{normMode} mode does not allow mutating browser actions.",
                    CanPersistRule: false);
            }
            if (turnState.SecurityContext.HasPrivateData)
            {
                return normMode == PermissionModes.DontAsk
                    ? new PermissionEvaluationResult(
                        PermissionDecision.Denied,
                        RiskLevel: "high",
                        Reason: "Private data taint blocks browser DOM interaction in dont_ask mode.",
                        TaintWarning: true,
                        TaintDetail: "Private data was read before browser form/click interaction.",
                        CanPersistRule: false)
                    : new PermissionEvaluationResult(
                        PermissionDecision.NeedsConfirmation,
                        RiskLevel: "high",
                        Reason: "Private data was read in this turn; confirm before interacting with browser page.",
                        TaintWarning: true,
                        TaintDetail: "Private data was read before browser form/click interaction.",
                        CanPersistRule: false);
            }
            if (browserActPolicy is not null && browserActPolicy.Decision == PermissionDecision.NeedsConfirmation)
            {
                return browserActPolicy;
            }
            if (browserActPolicy is not null && browserActPolicy.Decision == PermissionDecision.Allowed)
            {
                return browserActPolicy;
            }
            if (normMode == PermissionModes.AutoExecute)
            {
                return new PermissionEvaluationResult(PermissionDecision.Allowed, RiskLevel: "medium");
            }
            if (normMode == PermissionModes.DontAsk)
            {
                return new PermissionEvaluationResult(
                    PermissionDecision.Denied,
                    RiskLevel: "medium",
                    Reason: "DontAsk mode blocks interactive browser page mutation without explicit approval.",
                    CanPersistRule: false);
            }
            return new PermissionEvaluationResult(
                PermissionDecision.NeedsConfirmation,
                RiskLevel: "medium",
                Reason: $"Browser interaction '{target}' modifies remote page state and requires confirmation.",
                CanPersistRule: false);
        }

        if (toolName == "browser_handoff")
        {
            target = GetString(args, "reason") ?? "browser_handoff";
            var handoffPolicy = _permissionPolicy.EvaluateNamedToolPolicy(toolName, permissionMode, target, sessionId);
            if (handoffPolicy is not null && handoffPolicy.Decision != PermissionDecision.Allowed)
            {
                return handoffPolicy;
            }
            if (turnState.NonInteractive || PermissionModes.Normalize(permissionMode) == PermissionModes.DontAsk)
            {
                return new PermissionEvaluationResult(
                    PermissionDecision.Denied,
                    RiskLevel: "medium",
                    Reason: "browser_handoff is blocked in non-interactive or dont_ask mode.",
                    CanPersistRule: false);
            }
            return new PermissionEvaluationResult(PermissionDecision.Allowed, RiskLevel: "low");
        }

        if (toolName == "load_skill")
        {
            var copyTo = GetString(args, "copyTemplateTo");
            if (string.IsNullOrWhiteSpace(copyTo))
            {
                var skillName = GetString(args, "name") ?? "load_skill";
                var assetPath = GetString(args, "assetPath");
                target = string.IsNullOrWhiteSpace(assetPath) ? skillName : $"{skillName}:{assetPath}";
                return new PermissionEvaluationResult(PermissionDecision.Allowed, RiskLevel: "low");
            }

            if (workMode is WorkModes.Plan or WorkModes.Ask)
            {
                target = copyTo;
                return new PermissionEvaluationResult(PermissionDecision.Denied, RiskLevel: "medium", Reason: $"{workMode} mode forbids load_skill copyTemplateTo.", CanPersistRule: false);
            }

            if (string.IsNullOrWhiteSpace(workspaceRoot))
            {
                target = copyTo;
                return new PermissionEvaluationResult(PermissionDecision.Denied, RiskLevel: "medium", Reason: "Workspace root is required to copy a skill template.", CanPersistRule: false);
            }

            var resolvedCopy = WorkspaceFileTools.ResolvePath(workspaceRoot, copyTo);
            target = resolvedCopy;
            if (!IsUnderAllowedPrefixes(resolvedCopy, workspaceRoot, turnState.AllowedPathPrefixes))
            {
                return new PermissionEvaluationResult(
                    PermissionDecision.Denied,
                    RiskLevel: "medium",
                    Reason: $"Subagent path scope restricts load_skill copyTemplateTo outside allowedPaths for '{resolvedCopy}'.",
                    CanPersistRule: false,
                    ResolvedPath: resolvedCopy);
            }
            var copyAccess = _permissionPolicy.EvaluateFileAccess(resolvedCopy, isWrite: true, permissionMode, workspaceRoot, turnState.SecurityContext, toolName, sessionId: sessionId);
            if (copyAccess.Decision == PermissionDecision.Denied)
            {
                return copyAccess;
            }
            if (!PermissionGuard.IsInsideDirectory(workspaceRoot, resolvedCopy))
            {
                return new PermissionEvaluationResult(PermissionDecision.Denied, RiskLevel: "high", Reason: $"PERMISSION_DENIED: copyTemplateTo '{copyTo}' escapes workspace root.", CanPersistRule: false);
            }
            return copyAccess;
        }

        if (toolName == "web_fetch")
        {
            var url = GetString(args, "url") ?? string.Empty;
            target = url;
            return _permissionPolicy.EvaluateWebFetch(url, permissionMode, turnState.SecurityContext, sessionId: sessionId);
        }

        if (toolName.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase))
        {
            target = toolName;
            if (turnState.EnabledMcps is { Count: > 0 } &&
                !McpManager.IsToolFromAllowedServers(toolName, turnState.EnabledMcps))
            {
                return new PermissionEvaluationResult(
                    PermissionDecision.Denied,
                    RiskLevel: "high",
                    Reason: $"Expert MCP whitelist forbids calling '{toolName}'.",
                    CanPersistRule: false);
            }
            return _permissionPolicy.EvaluateMcpTool(toolName, permissionMode, turnState.SecurityContext, sessionId: sessionId);
        }

        if (toolName is "run_command" or "start_background_command")
        {
            var cmd = GetString(args, "command") ?? string.Empty;
            target = cmd;
            if (!CheckCommandAllowedPathScope(cmd, args, workspaceRoot, turnState.AllowedPathPrefixes, _permissionPolicy.PathResolver, out var scopeDenialReason))
            {
                return new PermissionEvaluationResult(
                    PermissionDecision.Denied,
                    RiskLevel: "medium",
                    Reason: scopeDenialReason,
                    CanPersistRule: false);
            }

            var bashEval = BashRuleEvaluator.Evaluate(cmd, turnState.BashRules);
            if (bashEval.Decision == BashRuleDecision.Deny)
            {
                return new PermissionEvaluationResult(
                    PermissionDecision.Denied,
                    RiskLevel: "high",
                    Reason: bashEval.Reason ?? "Command blocked by agent bash rules.",
                    CanPersistRule: false);
            }

            var policyEval = _permissionPolicy.EvaluateCommand(cmd, permissionMode, workspaceRoot, turnState.SecurityContext, sessionId: sessionId);
            if (policyEval.Decision == PermissionDecision.Denied)
            {
                return policyEval;
            }

            if (bashEval.Decision == BashRuleDecision.Ask)
            {
                return new PermissionEvaluationResult(
                    PermissionDecision.NeedsConfirmation,
                    RiskLevel: policyEval.RiskLevel,
                    Reason: bashEval.Reason ?? "Agent bash rules require confirmation for this command.",
                    CanPersistRule: false);
            }

            if (bashEval.Decision == BashRuleDecision.Allow && policyEval.Decision == PermissionDecision.NeedsConfirmation)
            {
                return new PermissionEvaluationResult(
                    PermissionDecision.Allowed,
                    RiskLevel: policyEval.RiskLevel,
                    Reason: "Allowed by agent bash.allow rule.",
                    CanPersistRule: false);
            }

            return policyEval;
        }

        if (toolName == "stop_background_command")
        {
            var pid = GetString(args, "processId") ?? string.Empty;
            target = pid;
            var normMode = PermissionModes.Normalize(permissionMode);
            if (normMode is PermissionModes.Plan or PermissionModes.ReadOnly)
            {
                return new PermissionEvaluationResult(PermissionDecision.Denied, RiskLevel: "medium", Reason: $"{normMode} mode does not allow stopping background processes.", CanPersistRule: false);
            }
            return new PermissionEvaluationResult(PermissionDecision.Allowed, RiskLevel: "low");
        }

        var path = GetString(args, "path");

        // R1.2 Invariant 3: Short-circuit read_file on the current session's spill logs BEFORE SafePathResolver / PermissionPolicyEngine
        // so spill reads under %LOCALAPPDATA%\WorkFunny\cache\spill are never blocked by L0 rules.
        if (toolName == "read_file" && !string.IsNullOrWhiteSpace(path))
        {
            var spillCandidate = string.IsNullOrWhiteSpace(workspaceRoot)
                ? (Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : null)
                : WorkspaceFileTools.ResolvePath(workspaceRoot, path);
            if (!string.IsNullOrWhiteSpace(spillCandidate) && _spillManager.IsSessionSpillFile(sessionId, spillCandidate))
            {
                target = spillCandidate;
                return new PermissionEvaluationResult(PermissionDecision.Allowed, RiskLevel: "low", ResolvedPath: spillCandidate);
            }
        }

        if (!TryResolveToolFilePath(workspaceRoot, path, out var resolved, out var pathError))
        {
            target = path ?? string.Empty;
            return new PermissionEvaluationResult(
                PermissionDecision.Denied,
                RiskLevel: "medium",
                Reason: pathError,
                CanPersistRule: false,
                ResolvedPath: target);
        }
        target = resolved;

        var primaryIsWrite = toolName is "write_file" or "edit_file" or "multi_edit_file" or "office_write";
        var outputPathArg = toolName is "office_update_excel" or "office_update_docx" or "office_update_pptx"
            ? GetString(args, "outputPath")
            : null;
        if (toolName is "office_update_excel" or "office_update_docx" or "office_update_pptx")
        {
            primaryIsWrite = string.IsNullOrWhiteSpace(outputPathArg);
        }

        var primaryEval = EvaluateSingleFilePathPermission(resolved, primaryIsWrite, workspaceRoot, permissionMode, turnState, toolName, sessionId);
        if (primaryEval.Decision == PermissionDecision.Denied)
        {
            return primaryEval;
        }

        var combinedEval = primaryEval;
        if (!string.IsNullOrWhiteSpace(outputPathArg))
        {
            if (!TryResolveToolFilePath(workspaceRoot, outputPathArg, out var resolvedOutput, out var outError))
            {
                target = outputPathArg;
                return new PermissionEvaluationResult(
                    PermissionDecision.Denied,
                    RiskLevel: "high",
                    Reason: outError,
                    CanPersistRule: false,
                    ResolvedPath: outputPathArg);
            }
            target = resolvedOutput;
            var outEval = EvaluateSingleFilePathPermission(resolvedOutput, isWrite: true, workspaceRoot, permissionMode, turnState, toolName, sessionId);
            if (outEval.Decision == PermissionDecision.Denied)
            {
                return outEval;
            }
            if (outEval.Decision == PermissionDecision.NeedsConfirmation || combinedEval.Decision == PermissionDecision.Allowed)
            {
                combinedEval = outEval;
            }
        }

        // Verify secondary image paths embedded via office_write or office_update_pptx against L0 & prefix fences.
        var extraImagePaths = ExtractSecondaryImagePaths(toolName, args);
        foreach (var imgPath in extraImagePaths)
        {
            if (!TryResolveToolFilePath(workspaceRoot, imgPath, out var resolvedImg, out var imgError))
            {
                target = imgPath;
                return new PermissionEvaluationResult(
                    PermissionDecision.Denied,
                    RiskLevel: "medium",
                    Reason: imgError,
                    CanPersistRule: false,
                    ResolvedPath: imgPath);
            }
            var imgEval = EvaluateSingleFilePathPermission(resolvedImg, isWrite: false, workspaceRoot, permissionMode, turnState, toolName, sessionId);
            if (imgEval.Decision == PermissionDecision.Denied)
            {
                target = resolvedImg;
                return imgEval;
            }
            if (imgEval.Decision == PermissionDecision.NeedsConfirmation && combinedEval.Decision == PermissionDecision.Allowed)
            {
                combinedEval = imgEval with { ResolvedPath = combinedEval.ResolvedPath ?? target };
            }
        }

        return combinedEval;
    }

    private static string ResolveToolPathOrThrow(string? workspaceRoot, string? rawPath, string fallbackMessage)
    {
        if (!TryResolveToolFilePath(workspaceRoot, rawPath, out var resolved, out var error))
        {
            throw new UnauthorizedAccessException(error ?? fallbackMessage);
        }

        return resolved;
    }

    private static string GetEffectiveSnapshotRoot(string? workspaceRoot, string fullPath)
        => !string.IsNullOrWhiteSpace(workspaceRoot)
            ? workspaceRoot
            : (Path.GetDirectoryName(fullPath) ?? Path.GetPathRoot(fullPath) ?? fullPath);

    private static bool TryResolveToolFilePath(
        string? workspaceRoot,
        string? rawPath,
        out string resolvedPath,
        out string? errorReason)
    {
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            resolvedPath = WorkspaceFileTools.ResolvePath(workspaceRoot, rawPath);
            errorReason = null;
            return true;
        }

        if (string.IsNullOrWhiteSpace(rawPath) || !Path.IsPathFullyQualified(rawPath.Trim()))
        {
            resolvedPath = string.Empty;
            errorReason = "No active workspace is open; relative file paths cannot be resolved.";
            return false;
        }

        resolvedPath = Path.GetFullPath(rawPath.Trim());
        errorReason = null;
        return true;
    }

    private PermissionEvaluationResult EvaluateSingleFilePathPermission(
        string resolvedPath,
        bool isWrite,
        string workspaceRoot,
        string permissionMode,
        TurnExecutionState turnState,
        string toolName,
        string sessionId)
    {
        if (!IsUnderAllowedPrefixes(resolvedPath, workspaceRoot, turnState.AllowedPathPrefixes))
        {
            return new PermissionEvaluationResult(
                PermissionDecision.Denied,
                RiskLevel: "medium",
                Reason: $"Subagent path scope restricts access outside allowedPaths for '{resolvedPath}'.",
                CanPersistRule: false,
                ResolvedPath: resolvedPath);
        }

        return _permissionPolicy.EvaluateFileAccess(resolvedPath, isWrite, permissionMode, workspaceRoot, turnState.SecurityContext, toolName, sessionId: sessionId);
    }

    private static IReadOnlyList<string> ExtractSecondaryImagePaths(string toolName, JsonElement args)
    {
        if (toolName is not ("office_write" or "office_update_pptx" or "office_update_docx" or "office_update_excel"))
        {
            return [];
        }

        var paths = new List<string>();
        CollectNestedSecondaryPaths(args, depth: 0, paths);
        return paths;
    }

    private static void CollectNestedSecondaryPaths(JsonElement element, int depth, List<string> paths)
    {
        if (depth > 32)
        {
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                foreach (var prop in element.EnumerateObject())
                {
                    if (depth == 0 &&
                        (string.Equals(prop.Name, "path", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(prop.Name, "outputPath", StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    var isPathKey = prop.Name.EndsWith("path", StringComparison.OrdinalIgnoreCase) ||
                                    prop.Name.EndsWith("file", StringComparison.OrdinalIgnoreCase) ||
                                    prop.Name.EndsWith("paths", StringComparison.OrdinalIgnoreCase) ||
                                    prop.Name.EndsWith("files", StringComparison.OrdinalIgnoreCase);

                    if (prop.Value.ValueKind == JsonValueKind.String && isPathKey)
                    {
                        var val = prop.Value.GetString();
                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            paths.Add(val);
                        }
                    }
                    else if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        CollectNestedSecondaryPaths(prop.Value, depth + 1, paths);
                    }
                }
                break;
            }
            case JsonValueKind.Array:
            {
                foreach (var item in element.EnumerateArray())
                {
                    CollectNestedSecondaryPaths(item, depth + 1, paths);
                }
                break;
            }
        }
    }

    private static string SanitizeScreenshotSessionSegment(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return "default";
        }

        var trimmed = sessionId.Trim();
        if (trimmed.Length <= 64)
        {
            var isSafe = true;
            foreach (var ch in trimmed)
            {
                if (!((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch is '_' or '-'))
                {
                    isSafe = false;
                    break;
                }
            }
            if (isSafe)
            {
                return trimmed;
            }
        }

        return $"s_{CanonicalJsonSerializer.ComputeSha256HexFromText(trimmed)[..16]}";
    }

    private BrowserAutomationService RequireBrowserService()
        => _browser ?? throw new ToolExecutionException(
            ToolErrorCode.SCHEMA_VALIDATION,
            retryable: false,
            summary: "Companion browser service is not configured in this AgentLoop instance.");

    private void InjectSubdirectoryRules(
        string workspaceRoot,
        string fullFilePath,
        TurnExecutionState turnState,
        List<string>? pendingExtraReminders)
    {
        if (pendingExtraReminders is null || string.IsNullOrWhiteSpace(workspaceRoot) || string.IsNullOrWhiteSpace(fullFilePath))
        {
            return;
        }

        try
        {
            IReadOnlyList<LoadedRuleFile> newlyLoaded;
            lock (turnState.SyncRoot)
            {
                var res = _ruleLoader.LoadSubdirectoryRulesForPath(workspaceRoot, fullFilePath, turnState.LoadedSubdirRuleDirs);
                newlyLoaded = res.NewlyLoadedRules;
            }
            if (newlyLoaded.Count > 0)
            {
                turnState.AddSubdirRules(newlyLoaded);
                var block = WorkspaceRuleLoader.FormatForZoneD(newlyLoaded);
                if (!string.IsNullOrWhiteSpace(block))
                {
                    lock (turnState.SyncRoot)
                    {
                        pendingExtraReminders.Add(block);
                    }
                }
            }
        }
        catch
        {
            // Rule loading must never crash file operations.
        }
    }

    private bool IsUnderAllowedPrefixes(string resolvedPath, string workspaceRoot, IReadOnlyList<string>? allowedPrefixes)
    {
        if (allowedPrefixes is null || allowedPrefixes.Count == 0)
        {
            return true;
        }

        var pathResolver = _permissionPolicy.PathResolver;
        var canonicalTarget = CanonicalizeForScopeCheck(resolvedPath, workspaceRoot, pathResolver);
        var targetTrimmed = canonicalTarget.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        foreach (var prefix in allowedPrefixes)
        {
            if (string.IsNullOrWhiteSpace(prefix))
            {
                continue;
            }
            var candidateDir = Path.IsPathFullyQualified(prefix)
                ? Path.GetFullPath(prefix)
                : (!string.IsNullOrWhiteSpace(workspaceRoot) ? WorkspaceFileTools.ResolvePath(workspaceRoot, prefix) : Path.GetFullPath(prefix));
            var canonicalPrefix = CanonicalizeForScopeCheck(candidateDir, workspaceRoot, pathResolver);
            var prefixTrimmed = canonicalPrefix.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (PermissionGuard.IsInsideDirectory(canonicalPrefix, canonicalTarget) ||
                string.Equals(targetTrimmed, prefixTrimmed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string CanonicalizeForScopeCheck(string rawPath, string workspaceRoot, SafePathResolver pathResolver)
    {
        try
        {
            var resolved = pathResolver.ResolveAndClassify(rawPath, string.IsNullOrWhiteSpace(workspaceRoot) ? null : workspaceRoot);
            return string.IsNullOrWhiteSpace(resolved.CanonicalPath) ? Path.GetFullPath(rawPath) : resolved.CanonicalPath;
        }
        catch
        {
            return Path.GetFullPath(rawPath);
        }
    }

    private bool CheckCommandAllowedPathScope(
        string command,
        JsonElement args,
        string workspaceRoot,
        IReadOnlyList<string>? allowedPrefixes,
        SafePathResolver pathResolver,
        out string denialReason)
    {
        denialReason = string.Empty;
        if (allowedPrefixes is null || allowedPrefixes.Count == 0)
        {
            return true;
        }

        var explicitCwd = GetString(args, "workingDirectory") ?? GetString(args, "cwd");
        if (!string.IsNullOrWhiteSpace(explicitCwd))
        {
            var resolvedCwd = !string.IsNullOrWhiteSpace(workspaceRoot)
                ? WorkspaceFileTools.ResolvePath(workspaceRoot, explicitCwd)
                : Path.GetFullPath(explicitCwd);
            if (!IsUnderAllowedPrefixes(resolvedCwd, workspaceRoot, allowedPrefixes))
            {
                denialReason = $"Subagent path scope restricts command workingDirectory '{resolvedCwd}' outside allowedPaths.";
                return false;
            }
        }

        var effectiveBase = !string.IsNullOrWhiteSpace(explicitCwd)
            ? (!string.IsNullOrWhiteSpace(workspaceRoot) ? WorkspaceFileTools.ResolvePath(workspaceRoot, explicitCwd) : Path.GetFullPath(explicitCwd))
            : workspaceRoot;

        var analysis = new PowerShellCommandAnalyzer().Analyze(command);
        if (analysis.IsFailClosed || analysis.HasDynamicInvocation || analysis.HasObfuscation || analysis.HasInvalidEncoding)
        {
            denialReason = "Subagent path scope blocks dynamically resolved or fail-closed shell commands when allowedPaths is restricted.";
            return false;
        }

        foreach (var redirectTarget in analysis.RedirectWritePaths)
        {
            if (string.IsNullOrWhiteSpace(redirectTarget))
            {
                continue;
            }
            var resolvedTarget = !string.IsNullOrWhiteSpace(effectiveBase)
                ? WorkspaceFileTools.ResolvePath(effectiveBase, redirectTarget)
                : Path.GetFullPath(redirectTarget);
            if (!IsUnderAllowedPrefixes(resolvedTarget, workspaceRoot, allowedPrefixes))
            {
                denialReason = $"Subagent path scope restricts command write target '{resolvedTarget}' outside allowedPaths.";
                return false;
            }
        }

        foreach (var stmt in analysis.Statements)
        {
            foreach (var arg in stmt.Arguments)
            {
                if (string.IsNullOrWhiteSpace(arg))
                {
                    continue;
                }
                var trimmed = arg.Trim().Trim('"', '\'');
                if (trimmed.StartsWith('-') ||
                    trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (trimmed.Length <= 3 && trimmed.StartsWith('/'))
                {
                    continue;
                }

                var looksLikePath = Path.IsPathRooted(trimmed) ||
                                    trimmed.Contains('\\') ||
                                    trimmed.Contains('/') ||
                                    trimmed.Contains("..", StringComparison.Ordinal);
                if (!looksLikePath && !string.IsNullOrWhiteSpace(effectiveBase))
                {
                    var probe = Path.Combine(effectiveBase, trimmed);
                    looksLikePath = File.Exists(probe) || Directory.Exists(probe);
                }

                if (looksLikePath)
                {
                    var resolvedArg = !string.IsNullOrWhiteSpace(effectiveBase)
                        ? WorkspaceFileTools.ResolvePath(effectiveBase, trimmed)
                        : Path.GetFullPath(trimmed);
                    if (!IsUnderAllowedPrefixes(resolvedArg, workspaceRoot, allowedPrefixes))
                    {
                        denialReason = $"Subagent path scope restricts command path argument '{resolvedArg}' outside allowedPaths.";
                        return false;
                    }
                }
            }
        }

        return true;
    }

    private static IReadOnlyList<TaskNodeDto> ValidateInitialSubmittedPlanTasks(IReadOnlyList<TaskNodeDto> submittedNodes)
    {
        var dagCheck = TaskGraphEngine.ValidateAcyclicAndReferences(submittedNodes);
        if (!dagCheck.IsValid)
        {
            throw new ArgumentException($"Invalid plan task graph: {dagCheck.ErrorMessage}");
        }

        IReadOnlyList<TaskNodeDto> enforcedGraph = submittedNodes
            .Select(n => n with { Status = TaskNodeStatus.Pending, VerificationNote = null })
            .ToList();
        var desiredById = submittedNodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);

        foreach (var orderedId in dagCheck.TopologicalOrder)
        {
            var desired = desiredById[orderedId];
            if (string.Equals(desired.Status, TaskNodeStatus.Done, StringComparison.Ordinal))
            {
                throw new ArgumentException($"INVALID_INITIAL_TASK_STATUS: Task '{desired.Id}' cannot start as 'done' when submitting a plan for approval.");
            }
            if (!string.Equals(desired.Status, TaskNodeStatus.Pending, StringComparison.Ordinal))
            {
                var updateRes = TaskGraphEngine.UpdateTaskStatus(
                    enforcedGraph,
                    desired.Id,
                    desired.Status,
                    desired.VerificationNote,
                    desired.Artifacts);
                if (!updateRes.Succeeded)
                {
                    throw new ArgumentException($"{updateRes.ErrorCode}: {updateRes.ErrorMessage}");
                }
                enforcedGraph = updateRes.UpdatedTasks;
            }
        }

        return enforcedGraph;
    }

    private static IReadOnlyList<TaskNodeDto> ParseTaskNodes(JsonElement stepsEl)
    {
        var nodes = new List<TaskNodeDto>();
        var idx = 0;
        foreach (var item in stepsEl.EnumerateArray())
        {
            idx++;
            var id = GetString(item, "id") ?? $"step_{idx}";
            var title = GetString(item, "title") ?? $"Step {idx}";
            var status = TaskNodeStatus.Normalize(GetString(item, "status"));
            var deps = ParseStringList(item, "dependsOn") ?? Array.Empty<string>();
            var owner = GetString(item, "owner");
            var criteria = GetString(item, "acceptanceCriteria");
            var verification = GetString(item, "verificationNote");
            var artifacts = ParseStringList(item, "artifacts");
            nodes.Add(new TaskNodeDto(id, title, status, deps, owner, criteria, verification, artifacts));
        }
        return nodes;
    }

    private static string FormatTaskNodesMarkdown(string title, IReadOnlyList<TaskNodeDto> nodes)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"## {title}");
        foreach (var node in nodes)
        {
            var deps = node.DependsOn.Count > 0 ? $" (depends on: {string.Join(", ", node.DependsOn)})" : string.Empty;
            sb.AppendLine($"- [{node.Status}] **{node.Id}**: {node.Title}{deps}");
        }
        return sb.ToString().TrimEnd();
    }

    private static IReadOnlyList<string>? ParseStringList(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        return arr.EnumerateArray()
            .Where(x => x.ValueKind == JsonValueKind.String)
            .Select(x => x.GetString()!)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();
    }

    private static string? ExtractPreliminaryTarget(string toolName, JsonElement args)
    {
        if (toolName is "run_command" or "start_background_command")
        {
            return GetString(args, "command");
        }
        if (toolName is "web_fetch" or "browser_navigate")
        {
            return GetString(args, "url");
        }
        if (toolName is "web_search" or "tool_search")
        {
            return GetString(args, "query");
        }
        if (toolName == "browser_act")
        {
            return GetString(args, "ref") ?? toolName;
        }
        if (toolName == "stop_background_command" || toolName == "read_background_output")
        {
            return GetString(args, "processId");
        }
        return GetString(args, "outputPath")
            ?? GetString(args, "path")
            ?? GetString(args, "copyTemplateTo")
            ?? GetString(args, "name")
            ?? toolName;
    }

    private static bool TryParsePolicyLayer(string? scope, out string normalizedScope)
    {
        normalizedScope = (scope ?? string.Empty).Trim().ToLowerInvariant();
        return normalizedScope is "session" or "project_local" or "project_shared" or "user_global";
    }

    private static string? GetString(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String ? val.GetString() : null;

    private static string GetRequiredString(JsonElement el, string prop)
        => GetString(el, prop) ?? throw new ArgumentException($"Missing required argument '{prop}'.");

    private static int? GetInt(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var val) && val.TryGetInt32(out var n) ? n : null;

    private static bool? GetBool(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var val) && val.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? val.GetBoolean()
            : null;

    private static ToolDefinition CreateTool(string name, string description, object parameters)
        => new("function", new ToolFunctionDefinition(name, description, parameters));

    private sealed class AssembledToolCall(string id, string name)
    {
        public string Id { get; set; } = id;
        public string Name { get; set; } = name;
        public StringBuilder Arguments { get; } = new();
    }

    internal sealed record RecordedToolExecution(
        string ToolName,
        string Target,
        string Output,
        string Status,
        string? SnapshotId);

    private sealed class TurnExecutionState
    {
        private readonly object _lock = new();
        private readonly List<TurnUsageSummaryDto> _subagentUsages = [];
        private readonly List<RecordedToolExecution> _toolExecutions = [];
        private readonly List<TouchedFileSnapshot> _touchedFiles = [];
        private readonly List<string> _officeRevisionLedger = [];
        private readonly HashSet<string> _editedCsFiles = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> _officeDiagnosticsByFile = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _loadedSkills = [];
        private readonly List<LoadedRuleFile> _loadedSubdirRules = [];

        public TurnBudgetTracker? BudgetTracker { get; init; }
        public SubagentBudgetSlice? SubagentBudgetSlice { get; init; }
        public TurnSecurityContext SecurityContext { get; init; } = new();
        public IReadOnlyList<string>? AllowedPathPrefixes { get; init; }
        public IReadOnlySet<string>? AllowedToolNames { get; init; }
        public IReadOnlySet<string>? DisallowedToolNames { get; init; }
        public CustomAgentBashRulesDto? BashRules { get; init; }
        public bool AllowSubagents { get; init; } = true;
        public bool NonInteractive { get; init; }
        public SessionToolActivationState ToolActivationState { get; init; } = new();
        public IReadOnlyList<string>? EnabledMcps { get; init; }
        public string? ApiBaseUrl { get; init; }
        public List<ToolDefinition>? MutableTools { get; init; }
        public Dictionary<string, ContextMessageMetadata> MessageMetadataById { get; } = new(StringComparer.Ordinal);
        public HashSet<string> LoadedSubdirRuleDirs { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void AppendActivatedTools(IReadOnlyList<ToolDefinition> newTools)
        {
            if (MutableTools is null || newTools is null || newTools.Count == 0)
            {
                return;
            }

            lock (_lock)
            {
                foreach (var def in newTools)
                {
                    var canonical = PromptAssembler.CanonicalizeToolDefinition(def);
                    if (!MutableTools.Any(t => string.Equals(t.Function.Name, canonical.Function.Name, StringComparison.OrdinalIgnoreCase)))
                    {
                        MutableTools.Add(canonical);
                    }
                }
            }
        }

        public object SyncRoot => _lock;

        public IReadOnlyList<PlanStepDto>? PlanSteps { get; set; }
        public IReadOnlyList<TaskNodeDto>? TaskGraph { get; set; }
        public string? ActivePlanId { get; set; }
        public string? ActivePlanTitle { get; set; }
        public string? ActivePlanState { get; set; }
        public string? ActivePlanMarkdown { get; set; }
        public bool AwaitingPlanApproval { get; set; }
        public bool HasPassingBuildOrTestSinceLastEdit { get; set; } = true;

        public IReadOnlyList<LoadedRuleFile> LoadedSubdirRules
        {
            get
            {
                lock (_lock)
                {
                    return _loadedSubdirRules.ToList();
                }
            }
        }

        public void AddSubdirRules(IReadOnlyList<LoadedRuleFile> rules)
        {
            lock (_lock)
            {
                _loadedSubdirRules.AddRange(rules);
            }
        }

        public void RecordFileTouch(string path, string operation, string? snapshotId = null)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }
            lock (_lock)
            {
                _touchedFiles.Add(new TouchedFileSnapshot(path, operation, snapshotId));
                if (operation is "write" or "edit" &&
                    path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                {
                    _editedCsFiles.Add(path);
                    HasPassingBuildOrTestSinceLastEdit = false;
                }
            }
        }

        public void AddOfficeDiagnostic(string diagnostic)
        {
            if (string.IsNullOrWhiteSpace(diagnostic))
            {
                return;
            }
            lock (_lock)
            {
                if (!_officeDiagnosticsByFile.TryGetValue("_global", out var list))
                {
                    list = [];
                    _officeDiagnosticsByFile["_global"] = list;
                }
                list.Add(diagnostic);
            }
        }

        public void SetOfficeDiagnosticsForFile(string fileKey, IReadOnlyList<string> diagnostics)
        {
            var key = string.IsNullOrWhiteSpace(fileKey) ? "_global" : fileKey.Trim();
            lock (_lock)
            {
                if (diagnostics is null || diagnostics.Count == 0)
                {
                    _officeDiagnosticsByFile.Remove(key);
                }
                else
                {
                    _officeDiagnosticsByFile[key] = diagnostics.ToList();
                }
            }
        }

        public void RecordLoadedSkill(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return;
            }
            lock (_lock)
            {
                if (!_loadedSkills.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    _loadedSkills.Add(name);
                }
            }
        }

        public void RecordOfficeRevision(string entry)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                return;
            }
            lock (_lock)
            {
                _officeRevisionLedger.Add(entry.Trim());
            }
        }

        public IReadOnlyList<string> SnapshotOfficeRevisionLedger()
        {
            lock (_lock)
            {
                return _officeRevisionLedger.ToList();
            }
        }

        public IReadOnlyList<string> SnapshotTouchedFilePaths()
        {
            lock (_lock)
            {
                return _touchedFiles.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }
        }

        public IReadOnlyList<string> SnapshotEditedCsFiles()
        {
            lock (_lock)
            {
                return _editedCsFiles.ToList();
            }
        }

        public IReadOnlyList<string> SnapshotUnresolvedOfficeDiagnostics()
        {
            lock (_lock)
            {
                return _officeDiagnosticsByFile.Values.SelectMany(v => v).ToList();
            }
        }

        public IReadOnlyList<string> SnapshotLoadedSkills()
        {
            lock (_lock)
            {
                return _loadedSkills.ToList();
            }
        }

        public PreCompactContextInput BuildPreCompactInput(IReadOnlyList<string> activeDirRules)
        {
            lock (_lock)
            {
                var unresolved = MessageMetadataById.Values
                    .Where(m => m.IsError && !m.IsErrorResolved)
                    .Select(m => $"{m.ToolName ?? "tool"} ({m.TargetPath ?? m.MessageId})")
                    .ToList();
                return new PreCompactContextInput(
                    ActivePlan: PlanSteps,
                    TouchedFiles: _touchedFiles.ToList(),
                    ActiveDirRules: activeDirRules,
                    UnresolvedErrors: unresolved);
            }
        }

        public void AddSubagentUsage(TurnUsageSummaryDto summary)
        {
            lock (_lock)
            {
                _subagentUsages.Add(summary);
            }
        }

        public IReadOnlyList<TurnUsageSummaryDto> SnapshotSubagentUsages()
        {
            lock (_lock)
            {
                return _subagentUsages.ToList();
            }
        }

        public void RecordToolExecution(string toolName, string target, string output, string status, string? snapshotId)
        {
            lock (_lock)
            {
                _toolExecutions.Add(new RecordedToolExecution(toolName, target, output, status, snapshotId));
            }
        }

        public IReadOnlyList<RecordedToolExecution> SnapshotToolExecutions()
        {
            lock (_lock)
            {
                return _toolExecutions.ToList();
            }
        }
    }

    internal static class LocalDegradedSummaryBuilder
    {
        internal static string Build(
            IReadOnlyList<ChatCompletionMessage> conversation,
            IReadOnlyList<RecordedToolExecution> executions)
        {
            var sb = new StringBuilder();
            sb.AppendLine("⚠️ 当前账号积分已耗尽，已自动停止继续调用云端模型。以下为本次已执行步骤与读取成果的本地零消耗阶段总结：");
            sb.AppendLine();

            if (executions.Count > 0)
            {
                sb.AppendLine($"### 已执行工具步骤（共 {executions.Count} 项）");
                foreach (var exec in executions)
                {
                    var targetInfo = string.IsNullOrWhiteSpace(exec.Target) ? string.Empty : $"（目标：`{exec.Target}`）";
                    var snapInfo = string.IsNullOrWhiteSpace(exec.SnapshotId) ? string.Empty : $" [快照 `{exec.SnapshotId}`]";
                    sb.AppendLine($"- **{exec.ToolName}**{targetInfo} — 状态：`{exec.Status}`{snapInfo}");
                    if (!string.IsNullOrWhiteSpace(exec.Output))
                    {
                        var snippet = exec.Output.Length > 600 ? $"{exec.Output[..600]}..." : exec.Output;
                        sb.AppendLine($"  > {snippet.ReplaceLineEndings(" ")}");
                    }
                }
            }
            else
            {
                var toolMsgs = conversation.Where(m => m.Role == "tool").ToList();
                if (toolMsgs.Count > 0)
                {
                    sb.AppendLine("### 已收集工具输出");
                    foreach (var tm in toolMsgs)
                    {
                        var text = tm.Content?.ToString() ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(text)) continue;
                        var snippet = text.Length > 600 ? $"{text[..600]}..." : text;
                        sb.AppendLine($"- {snippet.ReplaceLineEndings(" ")}");
                    }
                }
                else
                {
                    sb.AppendLine("当前尚未产生可汇总的工具执行成果。");
                }
            }

            sb.AppendLine();
            sb.AppendLine("请在完成每日签到或积分充值后继续提问，以上已采集成果已保留在当前会话中。");
            return sb.ToString().TrimEnd();
        }
    }

    private static string FormatLspDiagnosticsResult(LspDiagnosticsResult result)
    {
        var sb = new StringBuilder();
        var dirtyTag = result.BufferDirty ? ", bufferDirty=true" : string.Empty;
        sb.AppendLine($"LSP Diagnostics for `{result.Path}` (source={result.Source}, freshness={result.Freshness}{dirtyTag}): errors={result.Summary.ErrorCount}, warnings={result.Summary.WarningCount}, info={result.Summary.InformationCount}, hints={result.Summary.HintCount}");
        foreach (var d in result.Diagnostics)
        {
            var sev = d.Severity switch
            {
                1 => "error",
                2 => "warning",
                3 => "info",
                4 => "hint",
                _ => $"sev({d.Severity})"
            };
            var codeSuffix = string.IsNullOrWhiteSpace(d.Code) ? string.Empty : $" [{d.Code}]";
            sb.AppendLine($"- {sev}{codeSuffix} L{d.StartLine}:{d.StartCharacter}-L{d.EndLine}:{d.EndCharacter}: {d.Message}");
        }
        return sb.ToString().TrimEnd();
    }

    private static string FormatLspLocationsResult(string title, LspLocationsResult result)
    {
        var dirtyTag = result.BufferDirty ? ", bufferDirty=true" : string.Empty;
        var sb = new StringBuilder();
        sb.AppendLine($"LSP {title} (source={result.Source}{dirtyTag}): {result.Locations.Count} location(s)");
        foreach (var loc in result.Locations)
        {
            var preview = string.IsNullOrWhiteSpace(loc.Preview) ? string.Empty : $" — {loc.Preview}";
            sb.AppendLine($"- {loc.Path}:L{loc.StartLine}:{loc.StartCharacter}{preview}");
        }
        return sb.ToString().TrimEnd();
    }

    private static string FormatLspSymbolsResult(LspSymbolsResult result)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"LSP Symbols (source={result.Source}): {result.Symbols.Count} symbol(s)");
        foreach (var sym in result.Symbols)
        {
            var container = string.IsNullOrWhiteSpace(sym.ContainerName) ? string.Empty : $" in {sym.ContainerName}";
            sb.AppendLine($"- {sym.Kind} `{sym.Name}`{container} ({sym.Path}:L{sym.StartLine}:{sym.StartCharacter})");
        }
        return sb.ToString().TrimEnd();
    }
}
