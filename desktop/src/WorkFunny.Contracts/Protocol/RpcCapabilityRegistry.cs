using System.Collections.Frozen;
using System.Text.Json;

namespace WorkFunny.Contracts.Protocol;

/// <summary>
/// Identifies the WebView trust tier originating an RPC call.
/// </summary>
public enum RpcTrustLevel
{
    MainWebView = 0,
    QuickAskWebView = 1,
    CompanionWebView = 2
}

/// <summary>
/// Semantic capability classification for RPC methods.
/// </summary>
public enum RpcCapabilityClass
{
    ReadOnly,
    WorkspaceRead,
    WorkspaceWrite,
    SessionInteraction,
    HostControl,
    PrivilegedConfigOrExtension,
    Diagnostics
}

/// <summary>
/// Determines whether an RPC call requires an out-of-band native WPF elevation confirmation dialog.
/// </summary>
public enum NativeConfirmationRule
{
    Never = 0,
    Always = 1,
    Conditional = 2
}

/// <summary>
/// Execution context attached to an inbound RPC invocation.
/// </summary>
public sealed record RpcExecutionContext(
    string ConnectionId,
    RpcTrustLevel TrustLevel,
    bool NativeConfirmed = false)
{
    public static RpcExecutionContext Main(string connectionId = "main", bool nativeConfirmed = false)
        => new(connectionId, RpcTrustLevel.MainWebView, nativeConfirmed);

    public static RpcExecutionContext QuickAsk(string connectionId = "quick-ask")
        => new(connectionId, RpcTrustLevel.QuickAskWebView, NativeConfirmed: false);

    public static RpcExecutionContext Companion(string connectionId = "companion")
        => new(connectionId, RpcTrustLevel.CompanionWebView, NativeConfirmed: false);
}

/// <summary>
/// Capability metadata for a single registered Engine or Host RPC method.
/// </summary>
public sealed record RpcCapabilityDescriptor(
    string Method,
    RpcCapabilityClass CapabilityClass,
    RpcTrustLevel[] AllowedTrustLevels,
    NativeConfirmationRule ConfirmationRule,
    string Description);

/// <summary>
/// Result of evaluating an RPC call against <see cref="RpcCapabilityRegistry"/>.
/// </summary>
public sealed record RpcAccessEvaluation(
    bool IsRegistered,
    bool IsTrustLevelAllowed,
    bool RequiresNativeConfirmation,
    string? DenialReason,
    RpcCapabilityDescriptor? Descriptor);

/// <summary>
/// Elevation confirmation request passed to a native Host dialog service.
/// </summary>
public sealed record RpcElevationRequest(
    string Method,
    string ConnectionId,
    RpcTrustLevel TrustLevel,
    RpcCapabilityClass CapabilityClass,
    string Description,
    JsonElement? Params = null);

/// <summary>
/// Abstraction implemented by the native Host shell to confirm privileged RPC calls out-of-band.
/// </summary>
public interface IRpcElevationConfirmService
{
    Task<bool> ConfirmAsync(RpcElevationRequest request, CancellationToken ct = default);
}

/// <summary>
/// Default fail-closed elevation confirmation service used when no interactive native Host UI is attached.
/// </summary>
public sealed class FailClosedElevationConfirmService : IRpcElevationConfirmService
{
    public static readonly FailClosedElevationConfirmService Instance = new();

    public Task<bool> ConfirmAsync(RpcElevationRequest request, CancellationToken ct = default)
        => Task.FromResult(false);
}

/// <summary>
/// Central registry classifying every Engine and Host RPC method by capability, allowed trust levels,
/// and native elevation confirmation requirements.
/// </summary>
public static class RpcCapabilityRegistry
{
    private const string DefaultApiBaseUrl = "https://work.funny.gs.cn";

    private static readonly RpcTrustLevel[] MainOnly = [RpcTrustLevel.MainWebView];
    private static readonly RpcTrustLevel[] MainAndQuickAsk = [RpcTrustLevel.MainWebView, RpcTrustLevel.QuickAskWebView];

    /// <summary>
    /// Complete list of all registered Engine and Host RPC capability descriptors.
    /// CompanionWebView is intentionally excluded from all descriptors (zero internal RPC permissions).
    /// </summary>
    public static IReadOnlyList<RpcCapabilityDescriptor> All { get; } =
    [
        // App & Diagnostics (Engine)
        Reg("app.getSettings", RpcCapabilityClass.ReadOnly, MainAndQuickAsk, NativeConfirmationRule.Never, "Load persisted application settings."),
        Reg("app.saveSettings", RpcCapabilityClass.PrivilegedConfigOrExtension, MainOnly, NativeConfirmationRule.Conditional, "Update application settings (requires native confirmation when apiBaseUrl changes)."),
        Reg("app.logClient", RpcCapabilityClass.Diagnostics, MainAndQuickAsk, NativeConfirmationRule.Never, "Write a sanitized frontend error or diagnostic log entry."),
        Reg("app.getLogsInfo", RpcCapabilityClass.Diagnostics, MainOnly, NativeConfirmationRule.Never, "Get local diagnostic log directory summary."),
        Reg("app.exportDiagnostics", RpcCapabilityClass.Diagnostics, MainOnly, NativeConfirmationRule.Never, "Export sanitized diagnostic logs archive."),

        // App & Host Control (Host)
        Reg("app.windowControl", RpcCapabilityClass.HostControl, MainOnly, NativeConfirmationRule.Never, "Control main window state (minimize/maximize/restore/close/drag)."),
        Reg("app.heartbeat", RpcCapabilityClass.HostControl, MainAndQuickAsk, NativeConfirmationRule.Never, "Report renderer heartbeat to the UI update watchdog."),
        Reg("app.applyUiUpdate", RpcCapabilityClass.PrivilegedConfigOrExtension, MainOnly, NativeConfirmationRule.Never, "Switch WebView virtual host mapping to downloaded UI update bundle."),
        Reg("app.checkUpdate", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "Check for desktop installer updates."),
        Reg("app.downloadUpdate", RpcCapabilityClass.PrivilegedConfigOrExtension, MainOnly, NativeConfirmationRule.Conditional, "Download latest desktop installer update (requires native confirmation when autoInstall is enabled)."),
        Reg("app.installUpdate", RpcCapabilityClass.PrivilegedConfigOrExtension, MainOnly, NativeConfirmationRule.Always, "Verify and launch desktop installer update."),
        Reg("app.openLogsDir", RpcCapabilityClass.HostControl, MainOnly, NativeConfirmationRule.Never, "Open the local diagnostic logs folder in OS file explorer."),
        Reg("app.revealDiagnosticExport", RpcCapabilityClass.HostControl, MainOnly, NativeConfirmationRule.Never, "Reveal an exported diagnostic archive in OS file explorer."),
        Reg("app.openExternal", RpcCapabilityClass.HostControl, MainOnly, NativeConfirmationRule.Never, "Open an http/https external URL in the default OS browser."),
        Reg("host.capture", RpcCapabilityClass.HostControl, MainAndQuickAsk, NativeConfirmationRule.Never, "Trigger native screen capture overlay."),
        Reg("host.issueDragDropGrants", RpcCapabilityClass.SessionInteraction, MainAndQuickAsk, NativeConfirmationRule.Never, "Issue connection-bound read-only grant tokens for files dropped via WebView2 AdditionalObjects."),
        Reg("host.contextMenuStatus", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "Inspect Windows Explorer context menu registration status."),
        Reg("host.setContextMenu", RpcCapabilityClass.PrivilegedConfigOrExtension, MainOnly, NativeConfirmationRule.Always, "Register or unregister Windows Explorer 'Open with WorkFunny' context menu entries under HKCU."),
        Reg("quickAsk.readClipboard", RpcCapabilityClass.HostControl, MainAndQuickAsk, NativeConfirmationRule.Never, "Read clipboard text on demand for QuickAsk when explicitly enabled."),
        Reg("quickAsk.hide", RpcCapabilityClass.HostControl, MainAndQuickAsk, NativeConfirmationRule.Never, "Hide the keep-warm QuickAsk window without destroying its WebView2 instance."),
        Reg("quickAsk.openInMain", RpcCapabilityClass.HostControl, MainAndQuickAsk, NativeConfirmationRule.Never, "Activate the main window and focus the specified QuickAsk session."),
        Reg("bridge.createUploadTicket", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Issue a single-use upload ticket for >1MB same-origin blob RPC requests."),

        // Auth (Engine)
        Reg("auth.login", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Sign in with WorkFunny cloud account (phone, email, or username + password)."),
        Reg("auth.loginSms", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Sign in with mobile phone number and 6-digit SMS verification code."),
        Reg("auth.sendSmsCode", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Request a 6-digit SMS verification code."),
        Reg("auth.sendEmailCode", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Request a 6-digit email verification code."),
        Reg("auth.resetPassword", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Reset account password via SMS or email verification code."),
        Reg("auth.register", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Register a new WorkFunny cloud account via phone SMS or email."),
        Reg("auth.registrationConfig", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "Fetch registration configuration."),
        Reg("auth.registration-config", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "Fetch registration configuration (kebab-case alias)."),
        Reg("auth.getRegistrationConfig", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "Fetch registration configuration (verb alias)."),
        Reg("auth.me", RpcCapabilityClass.ReadOnly, MainAndQuickAsk, NativeConfirmationRule.Never, "Fetch current authenticated user profile."),
        Reg("auth.status", RpcCapabilityClass.ReadOnly, MainAndQuickAsk, NativeConfirmationRule.Never, "Read cached local authentication status."),
        Reg("auth.logout", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Clear local authentication session."),

        // Billing (Engine)
        Reg("billing.summary", RpcCapabilityClass.ReadOnly, MainAndQuickAsk, NativeConfirmationRule.Never, "Fetch account billing and credits summary."),
        Reg("billing.checkin", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Claim daily check-in credits."),
        Reg("billing.redeemCode", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Redeem a credit card key code."),
        Reg("billing.customerService", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "Fetch official customer service contacts for purchasing card keys."),
        Reg("billing.models", RpcCapabilityClass.ReadOnly, MainAndQuickAsk, NativeConfirmationRule.Never, "Fetch accessible model catalog and pricing."),
        Reg("billing.transactions", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "Fetch remote billing transaction history."),
        Reg("billing.localUsage", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "List local turn usage logs."),

        // Chat & User Interaction (Engine)
        Reg("chat.listSessions", RpcCapabilityClass.ReadOnly, MainAndQuickAsk, NativeConfirmationRule.Never, "List chat sessions."),
        Reg("chat.createSession", RpcCapabilityClass.SessionInteraction, MainAndQuickAsk, NativeConfirmationRule.Never, "Create a new chat session."),
        Reg("chat.getSession", RpcCapabilityClass.ReadOnly, MainAndQuickAsk, NativeConfirmationRule.Never, "Load messages and metadata for a chat session."),
        Reg("chat.deleteSession", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Delete a chat session."),
        Reg("chat.renameSession", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Rename a chat session."),
        Reg("chat.getTraces", RpcCapabilityClass.ReadOnly, MainAndQuickAsk, NativeConfirmationRule.Never, "Load tool execution traces for a session."),
        Reg("chat.getUsageLogs", RpcCapabilityClass.ReadOnly, MainAndQuickAsk, NativeConfirmationRule.Never, "Load token and credit usage logs for a session."),
        Reg("chat.send", RpcCapabilityClass.SessionInteraction, MainAndQuickAsk, NativeConfirmationRule.Never, "Send a user prompt and start an Agent turn."),
        Reg("chat.abort", RpcCapabilityClass.SessionInteraction, MainAndQuickAsk, NativeConfirmationRule.Never, "Abort an active Agent turn."),
        Reg("chat.compact", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Manually compact conversation context."),
        Reg("chat.answerQuestion", RpcCapabilityClass.SessionInteraction, MainAndQuickAsk, NativeConfirmationRule.Never, "Submit an answer to a pending ask_user_question prompt."),
        Reg("chat.answerUserQuestion", RpcCapabilityClass.SessionInteraction, MainAndQuickAsk, NativeConfirmationRule.Never, "Submit an answer to a pending ask_user_question prompt (alias)."),
        Reg("chat.attachExternalFile", RpcCapabilityClass.SessionInteraction, MainAndQuickAsk, NativeConfirmationRule.Never, "Attach an external read-only file reference via Host grantToken."),

        // Plan, Hooks & Tool Confirmations (Engine)
        Reg("plan.approve", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Approve a pending execution plan."),
        Reg("plan.reject", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Reject a pending execution plan."),
        Reg("plan.get", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "Get the latest execution plan for a session."),
        Reg("hooks.trustWorkspace", RpcCapabilityClass.PrivilegedConfigOrExtension, MainOnly, NativeConfirmationRule.Always, "Trust workspace .workfunny/hooks.json commands."),
        Reg("hooks.getWorkspaceStatus", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "Inspect workspace hooks trust status."),
        Reg("workspace.trust", RpcCapabilityClass.PrivilegedConfigOrExtension, MainOnly, NativeConfirmationRule.Always, "Trust or untrust a workspace for local hooks, workspace plugins, and LSP servers."),
        Reg("workspace.getTrustStatus", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "Inspect workspace trust status."),
        Reg("tool.confirm", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Resolve a standard interactive tool confirmation prompt."),

        // Filesystem & Workspace (Engine + Host)
        Reg("fs.listWorkspaces", RpcCapabilityClass.WorkspaceRead, MainOnly, NativeConfirmationRule.Never, "List recently opened workspaces."),
        Reg("fs.openWorkspace", RpcCapabilityClass.WorkspaceWrite, MainOnly, NativeConfirmationRule.Never, "Open a workspace directory."),
        Reg("fs.switchWorkspace", RpcCapabilityClass.WorkspaceWrite, MainOnly, NativeConfirmationRule.Never, "Switch active workspace."),
        Reg("fs.selectWorkspace", RpcCapabilityClass.HostControl, MainOnly, NativeConfirmationRule.Never, "Show native OS folder picker to select a workspace."),
        Reg("fs.openInExplorer", RpcCapabilityClass.HostControl, MainOnly, NativeConfirmationRule.Never, "Reveal a path in OS file explorer."),
        Reg("fs.listDir", RpcCapabilityClass.WorkspaceRead, MainOnly, NativeConfirmationRule.Never, "List entries in a workspace directory."),
        Reg("fs.findFiles", RpcCapabilityClass.WorkspaceRead, MainOnly, NativeConfirmationRule.Never, "Search files within the active workspace."),
        Reg("fs.readFile", RpcCapabilityClass.WorkspaceRead, MainOnly, NativeConfirmationRule.Never, "Read file contents within workspace or grantToken scope."),
        Reg("fs.saveFile", RpcCapabilityClass.WorkspaceWrite, MainOnly, NativeConfirmationRule.Never, "Save file contents within workspace or grantToken scope."),
        Reg("fs.undo", RpcCapabilityClass.WorkspaceWrite, MainOnly, NativeConfirmationRule.Never, "Undo latest Agent edit to a file."),
        Reg("fs.undoSnapshot", RpcCapabilityClass.WorkspaceWrite, MainOnly, NativeConfirmationRule.Never, "Revert a specific edit snapshot."),

        // Code Editor & LSP (Engine)
        Reg("editor.openFile", RpcCapabilityClass.WorkspaceRead, MainOnly, NativeConfirmationRule.Never, "Open a file losslessly for editing within workspace or grantToken scope."),
        Reg("editor.saveFile", RpcCapabilityClass.WorkspaceWrite, MainOnly, NativeConfirmationRule.Never, "Save edited file contents atomically with ETag and encoding checks."),
        Reg("editor.stat", RpcCapabilityClass.WorkspaceRead, MainOnly, NativeConfirmationRule.Never, "Check file existence, ETag, size, and modification time for one or more paths."),
        Reg("editor.getDiffPreview", RpcCapabilityClass.WorkspaceRead, MainOnly, NativeConfirmationRule.Never, "Inspect a snapshot diff preview and detect user edits before undo."),
        Reg("lsp.didOpen", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Notify workspace LSP coordinator that an editor document was opened."),
        Reg("lsp.didChange", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Sync incremental editor buffer state with workspace LSP coordinator."),
        Reg("lsp.didClose", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Release editor document ownership from workspace LSP coordinator."),
        Reg("lsp.diagnostics", RpcCapabilityClass.WorkspaceRead, MainOnly, NativeConfirmationRule.Never, "Query workspace LSP diagnostics for an open or workspace file."),
        Reg("lsp.definition", RpcCapabilityClass.WorkspaceRead, MainOnly, NativeConfirmationRule.Never, "Query go-to-definition locations via workspace LSP or AST fallback."),
        Reg("lsp.references", RpcCapabilityClass.WorkspaceRead, MainOnly, NativeConfirmationRule.Never, "Query symbol references via workspace LSP or ripgrep fallback."),
        Reg("lsp.hover", RpcCapabilityClass.WorkspaceRead, MainOnly, NativeConfirmationRule.Never, "Query symbol hover documentation via workspace LSP or AST fallback."),
        Reg("lsp.symbols", RpcCapabilityClass.WorkspaceRead, MainOnly, NativeConfirmationRule.Never, "Query document or workspace symbols via workspace LSP or AST fallback."),
        Reg("lsp.completion", RpcCapabilityClass.WorkspaceRead, MainOnly, NativeConfirmationRule.Never, "Query code completion items via workspace LSP."),
        Reg("lsp.status", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "Inspect active workspace LSP trust and language server statuses."),

        // Extensions: MCP, Skills, Experts, Marketplace, Plugins (Engine)
        Reg("ext.listMcps", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "List configured MCP servers."),
        Reg("ext.saveMcp", RpcCapabilityClass.PrivilegedConfigOrExtension, MainOnly, NativeConfirmationRule.Always, "Save or update an executable MCP server configuration."),
        Reg("ext.toggleMcp", RpcCapabilityClass.PrivilegedConfigOrExtension, MainOnly, NativeConfirmationRule.Conditional, "Enable or disable an MCP server (requires native confirmation when enabling)."),
        Reg("ext.deleteMcp", RpcCapabilityClass.PrivilegedConfigOrExtension, MainOnly, NativeConfirmationRule.Never, "Delete an MCP server configuration."),
        Reg("ext.importMcpJson", RpcCapabilityClass.PrivilegedConfigOrExtension, MainOnly, NativeConfirmationRule.Always, "Import MCP servers from JSON configuration."),
        Reg("ext.testMcp", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Probe an already configured MCP server."),
        Reg("ext.listSkills", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "List installed skills."),
        Reg("ext.getSkillContent", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "Read a skill markdown definition."),
        Reg("ext.saveSkill", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Create or update a local skill."),
        Reg("ext.deleteSkill", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Delete a local skill."),
        Reg("ext.listExperts", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "List configured experts."),
        Reg("ext.saveExpert", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Create or update a local expert preset."),
        Reg("ext.deleteExpert", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Delete a local expert preset."),
        Reg("ext.listExpertSeeds", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "List built-in expert seed templates."),
        Reg("ext.getExpertSeedCategories", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "List built-in expert seed categories."),
        Reg("ext.installExpertSeed", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Install a built-in expert seed preset."),
        Reg("ext.installSeedExpert", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Install a built-in expert seed preset (alias)."),
        Reg("ext.getMarketplace", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "Fetch extension marketplace items."),
        Reg("ext.installMarketplaceItem", RpcCapabilityClass.PrivilegedConfigOrExtension, MainOnly, NativeConfirmationRule.Always, "Install an item from the extension marketplace."),
        Reg("ext.listQuickCommands", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "List quick commands contributed by plugins and built-in packs."),
        Reg("ext.listPlugins", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "List installed capability pack plugins."),
        Reg("ext.installPlugin", RpcCapabilityClass.PrivilegedConfigOrExtension, MainOnly, NativeConfirmationRule.Always, "Install a capability pack or local plugin directory."),
        Reg("ext.togglePlugin", RpcCapabilityClass.PrivilegedConfigOrExtension, MainOnly, NativeConfirmationRule.Conditional, "Enable or disable a plugin (requires native confirmation when enabling)."),
        Reg("ext.uninstallPlugin", RpcCapabilityClass.PrivilegedConfigOrExtension, MainOnly, NativeConfirmationRule.Never, "Uninstall a plugin."),
        Reg("ext.trustPluginHooks", RpcCapabilityClass.PrivilegedConfigOrExtension, MainOnly, NativeConfirmationRule.Always, "Trust command hooks declared by a plugin."),

        // Memory, Knowledge & Automations (Engine)
        Reg("memory.list", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "List stored memories."),
        Reg("memory.save", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Save a memory entry."),
        Reg("memory.delete", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Delete a memory entry."),
        Reg("memory.search", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "Search stored memories."),
        Reg("knowledge.list", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "List indexed knowledge documents."),
        Reg("knowledge.indexFolder", RpcCapabilityClass.WorkspaceRead, MainOnly, NativeConfirmationRule.Never, "Index documents from a folder into the local knowledge base."),
        Reg("knowledge.search", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "Search the local knowledge base."),
        Reg("knowledge.delete", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Delete a document from the local knowledge base."),
        Reg("automation.list", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "List scheduled automations."),
        Reg("automation.save", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Create or update an automation rule."),
        Reg("automation.toggle", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Enable or disable an automation rule."),
        Reg("automation.delete", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Delete an automation rule."),
        Reg("automation.runNow", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Trigger an automation rule immediately."),
        Reg("automation.listRuns", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "List execution history for an automation rule."),

        // Local Models, OCR, Voice, Browser & Sandbox
        Reg("model.status", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "Check local ONNX/OCR model download statuses."),
        Reg("model.download", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Download a local ONNX/OCR model."),
        Reg("ocr.recognize", RpcCapabilityClass.WorkspaceRead, MainOnly, NativeConfirmationRule.Never, "Run local OCR on an image file or data URL."),
        Reg("voice.status", RpcCapabilityClass.ReadOnly, MainAndQuickAsk, NativeConfirmationRule.Never, "Check voice capture and Whisper model status."),
        Reg("voice.ensureModel", RpcCapabilityClass.HostControl, MainAndQuickAsk, NativeConfirmationRule.Never, "Ensure the local voice recognition model is available."),
        Reg("voice.start", RpcCapabilityClass.HostControl, MainAndQuickAsk, NativeConfirmationRule.Never, "Start microphone voice capture."),
        Reg("voice.stop", RpcCapabilityClass.HostControl, MainAndQuickAsk, NativeConfirmationRule.Never, "Stop microphone voice capture."),
        Reg("browser.completeHandoff", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Complete a companion browser human handoff."),
        Reg("sandbox.status", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "Inspect sandbox and egress proxy status."),
        Reg("sandbox.approveEgressDomain", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Approve an outbound egress domain for a sandbox session."),

        // Interactive ConPTY Terminal (Engine)
        Reg("terminal.create", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Create a persistent ConPTY terminal session within the active workspace."),
        Reg("terminal.write", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Write input bytes to an active ConPTY terminal session."),
        Reg("terminal.resize", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Resize an active ConPTY terminal session."),
        Reg("terminal.close", RpcCapabilityClass.SessionInteraction, MainOnly, NativeConfirmationRule.Never, "Close and terminate a ConPTY terminal session."),
        Reg("terminal.list", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "List active ConPTY terminal sessions."),
        Reg("terminal.getSnapshot", RpcCapabilityClass.ReadOnly, MainOnly, NativeConfirmationRule.Never, "Get the OSC 633 command tracker snapshot for a terminal session.")
    ];

    private static readonly FrozenDictionary<string, RpcCapabilityDescriptor> ByMethod = BuildLookup(All);

    public static bool TryGet(string method, out RpcCapabilityDescriptor? descriptor)
    {
        if (string.IsNullOrWhiteSpace(method))
        {
            descriptor = null;
            return false;
        }

        return ByMethod.TryGetValue(method, out descriptor);
    }

    public static RpcAccessEvaluation EvaluateAccess(
        RpcExecutionContext context,
        string method,
        JsonElement? paramsElement = null,
        string? currentApiBaseUrl = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        return EvaluateAccess(method, context.TrustLevel, paramsElement, currentApiBaseUrl);
    }

    public static RpcAccessEvaluation EvaluateAccess(
        string method,
        RpcTrustLevel trustLevel,
        JsonElement? paramsElement = null,
        string? currentApiBaseUrl = null)
    {
        if (string.IsNullOrWhiteSpace(method) || !ByMethod.TryGetValue(method, out var descriptor))
        {
            return new RpcAccessEvaluation(
                IsRegistered: false,
                IsTrustLevelAllowed: false,
                RequiresNativeConfirmation: false,
                DenialReason: $"Unregistered RPC method '{method}'.",
                Descriptor: null);
        }

        var requiresConfirmation = EvaluateNativeConfirmation(descriptor, paramsElement, currentApiBaseUrl);
        var trustAllowed = Array.IndexOf(descriptor.AllowedTrustLevels, trustLevel) >= 0;

        if (!trustAllowed)
        {
            return new RpcAccessEvaluation(
                IsRegistered: true,
                IsTrustLevelAllowed: false,
                RequiresNativeConfirmation: requiresConfirmation,
                DenialReason: $"RPC method '{method}' is not allowed for trust level '{trustLevel}'.",
                Descriptor: descriptor);
        }

        return new RpcAccessEvaluation(
            IsRegistered: true,
            IsTrustLevelAllowed: true,
            RequiresNativeConfirmation: requiresConfirmation,
            DenialReason: null,
            Descriptor: descriptor);
    }

    private static bool EvaluateNativeConfirmation(
        RpcCapabilityDescriptor descriptor,
        JsonElement? paramsElement,
        string? currentApiBaseUrl)
    {
        return descriptor.ConfirmationRule switch
        {
            NativeConfirmationRule.Never => false,
            NativeConfirmationRule.Always => true,
            NativeConfirmationRule.Conditional => descriptor.Method switch
            {
                "ext.toggleMcp" or "ext.togglePlugin" => EvaluateToggleConfirmation(paramsElement),
                "app.saveSettings" => EvaluateSaveSettingsConfirmation(paramsElement, currentApiBaseUrl),
                "app.downloadUpdate" => EvaluateDownloadUpdateConfirmation(paramsElement),
                _ => true // Fail-closed for any unknown conditional method.
            },
            _ => true
        };
    }

    private static bool EvaluateToggleConfirmation(JsonElement? paramsElement)
    {
        if (paramsElement is null || paramsElement.Value.ValueKind != JsonValueKind.Object)
        {
            // Fail-closed: cannot prove this is a disable action.
            return true;
        }

        if (!TryGetSinglePropertyCaseInsensitive(paramsElement.Value, "enabled", out var enabledEl, out var hasDuplicates) || hasDuplicates)
        {
            // Fail-closed: missing or duplicate case-insensitive keys (parser differential protection).
            return true;
        }

        // Only explicitly disabling (enabled == false) skips native elevation confirmation.
        return enabledEl.ValueKind != JsonValueKind.False;
    }

    private static bool EvaluateDownloadUpdateConfirmation(JsonElement? paramsElement)
    {
        if (paramsElement is null || paramsElement.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return false;
        }

        if (paramsElement.Value.ValueKind != JsonValueKind.Object)
        {
            // Fail-closed on malformed params object.
            return true;
        }

        if (!TryGetSinglePropertyCaseInsensitive(paramsElement.Value, "autoInstall", out var autoInstallEl, out var hasDuplicates))
        {
            return false;
        }

        if (hasDuplicates)
        {
            // Fail-closed on duplicate case-insensitive autoInstall keys (parser differential protection).
            return true;
        }

        // Only explicit boolean false skips native elevation confirmation; true or non-boolean values fail closed.
        return autoInstallEl.ValueKind != JsonValueKind.False;
    }

    private static bool EvaluateSaveSettingsConfirmation(JsonElement? paramsElement, string? currentApiBaseUrl)
    {
        if (paramsElement is null || paramsElement.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return false;
        }

        if (paramsElement.Value.ValueKind != JsonValueKind.Object)
        {
            // Fail-closed on malformed params object.
            return true;
        }

        if (!TryGetSinglePropertyCaseInsensitive(paramsElement.Value, "apiBaseUrl", out var apiBaseUrlEl, out var hasDuplicates))
        {
            return false;
        }

        if (hasDuplicates)
        {
            // Fail-closed on duplicate case-insensitive apiBaseUrl keys (parser differential protection).
            return true;
        }

        if (apiBaseUrlEl.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return false;
        }

        if (apiBaseUrlEl.ValueKind != JsonValueKind.String)
        {
            // Fail-closed on non-string apiBaseUrl.
            return true;
        }

        var requestedRaw = apiBaseUrlEl.GetString();
        if (currentApiBaseUrl is null)
        {
            // Caller did not provide currentApiBaseUrl baseline; fail-closed whenever apiBaseUrl is specified.
            return true;
        }

        var normalizedRequested = NormalizeApiBaseUrl(requestedRaw);
        var normalizedCurrent = NormalizeApiBaseUrl(currentApiBaseUrl);
        return !string.Equals(normalizedRequested, normalizedCurrent, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeApiBaseUrl(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? DefaultApiBaseUrl : raw.Trim().TrimEnd('/');

    private static bool TryGetSinglePropertyCaseInsensitive(
        JsonElement obj,
        string propertyName,
        out JsonElement lastValue,
        out bool hasDuplicates)
    {
        var count = 0;
        lastValue = default;

        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                count++;
                lastValue = prop.Value;
            }
        }

        hasDuplicates = count > 1;
        return count > 0;
    }

    private static RpcCapabilityDescriptor Reg(
        string method,
        RpcCapabilityClass capabilityClass,
        RpcTrustLevel[] allowedTrustLevels,
        NativeConfirmationRule confirmationRule,
        string description)
        => new(method, capabilityClass, allowedTrustLevels, confirmationRule, description);

    private static FrozenDictionary<string, RpcCapabilityDescriptor> BuildLookup(IReadOnlyList<RpcCapabilityDescriptor> descriptors)
    {
        var dict = new Dictionary<string, RpcCapabilityDescriptor>(descriptors.Count, StringComparer.Ordinal);
        foreach (var descriptor in descriptors)
        {
            if (!dict.TryAdd(descriptor.Method, descriptor))
            {
                throw new InvalidOperationException($"Duplicate RPC capability registration for '{descriptor.Method}'.");
            }
        }
        return dict.ToFrozenDictionary(StringComparer.Ordinal);
    }
}
