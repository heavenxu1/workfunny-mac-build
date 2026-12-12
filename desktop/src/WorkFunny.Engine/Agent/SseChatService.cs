using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Automation;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Context;
using WorkFunny.Engine.Diagnostics;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Hooks;
using WorkFunny.Engine.Lsp;
using WorkFunny.Engine.Lsp.Protocol;
using WorkFunny.Engine.Memory;
using WorkFunny.Engine.Models;
using WorkFunny.Engine.Ocr;
using WorkFunny.Engine.Office;
using WorkFunny.Engine.Platform;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Terminal;
using WorkFunny.Engine.Tools;
using WorkFunny.Engine.Voice;
using WorkFunny.Platform.Abstractions;

namespace WorkFunny.Engine.Agent;

/// <summary>
/// Manages SQLite-persisted chat sessions, multi-turn AgentLoop execution, subagents, extensions,
/// lifecycle hooks, progressive context compaction, plan approval, and headless automations.
/// </summary>
public sealed class SseChatService : IDisposable
{
    private readonly CloudApiClient _cloudApi;
    private readonly AppDatabase _db;
    private readonly bool _ownsDatabase;
    private readonly bool _ownsWatcher;
    private readonly bool _ownsSkills;
    private readonly FileMutationLockRegistry _fileMutationLocks;
    private readonly WorkspaceFileTools _fileTools;
    private readonly EditorService _editor;
    private readonly PermissionGuard _guard;
    private readonly WorkspaceWatcherService _watcher;
    private readonly McpManager _mcp;
    private readonly SkillLoader _skills;
    private readonly ExpertManager _experts;
    private readonly MemoryService _memory;
    private readonly KnowledgeService _knowledge;
    private readonly AutomationSchedulerService _automations;
    private readonly HttpClient? _ownedModelHttpClient;
    private readonly bool _ownsHttpClient;
    private readonly ModelDownloadService _models;
    private readonly VoiceEngine _voice;
    private readonly LocalOcrService _ocr;
    private readonly OfficeEngine _office;
    private readonly ToolOutputSpillManager _spillManager;
    private readonly HookifyRuleEngine _hookifyEngine;
    private readonly AgentHookEngine _hookEngine;
    private readonly AgentHookEngine _temporaryHookEngine;
    private readonly bool _hasCustomHookEngine;
    private readonly ConcurrentDictionary<string, AgentHookEngine> _workspaceHookEngines = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _hookLoadLock = new(1, 1);
    private readonly SqliteWorkspaceHooksTrustVerifier _hooksTrustVerifier;
    private readonly ContextCompactor _compactor;
    private readonly WorkspaceRuleLoader _ruleLoader;
    private readonly SubagentModelRouter _modelRouter;
    private readonly PermissionPolicyEngine _permissionPolicy;
    private readonly PermissionPolicyEngine _temporaryPermissionPolicy;
    private readonly bool _hasCustomPermissionPolicy;
    private readonly ConcurrentDictionary<string, PermissionPolicyEngine> _workspacePolicies = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SubagentRunner> _workspaceSubagentRunners = new(StringComparer.OrdinalIgnoreCase);
    private readonly BackgroundProcessManager _backgroundProcesses;
    private readonly TerminalManager _terminals;
    private readonly HeadlessAutomationExecutor _headlessAutomationExecutor;
    private readonly QuickCommandRegistry _quickCommands;
    private readonly PluginManager _plugins;
    private readonly LocalEmbeddingService _localEmbedding;
    private readonly MemoryExtractionWorker _memoryExtractionWorker;
    private readonly FileGrantTokenService _grantTokens;
    private readonly SessionReadPathRegistry _sessionReadPaths;
    private readonly EngineWorkspaceTrustChecker _workspaceTrustChecker;
    private readonly LspServerRegistry _lspRegistry;
    private readonly LspService _lspService;
    private readonly LspToolHandler _lspTools;
    private readonly WebSearchTool _webSearch;
    private readonly WebFetchTool _webFetch;
    private readonly DelegatingBrowserBridge _browserBridge = new();
    private readonly BrowserAutomationService _browser;
    private readonly AskUserQuestionBroker _askUserBroker;
    private readonly ConcurrentDictionary<string, SessionToolActivationState> _sessionToolActivations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _lastTurnTasks = new(StringComparer.Ordinal);
    private readonly Func<AgentLoop> _agentLoopFactory;
    private readonly RgSearchTool _rgTool = new();
    private readonly WindowsSandboxRunner _sandboxRunner;
    private readonly CommandTool _commandTool;
    private readonly bool _enableRestrictedTokenSandbox;
    private readonly bool _enableLowIntegritySandbox;
    private readonly Lock _sandboxGate = new();
    private LocalEgressProxy? _egressProxy;
    private readonly ConcurrentDictionary<string, ActiveTurn> _activeTurns = new();
    private readonly ConcurrentDictionary<string, string> _sessionPermissionModes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _sessionAutoAllowedTools = new(StringComparer.Ordinal);
    private string? _activeWorkspaceId;
    private long _lastDreamingRunUtcTicks;
    private int _dreamingRunning;
    private int _disposed;

    public SseChatService(
        CloudApiClient cloudApi,
        AppDatabase? db = null,
        WorkspaceFileTools? fileTools = null,
        PermissionGuard? guard = null,
        WorkspaceWatcherService? watcher = null,
        McpManager? mcp = null,
        SkillLoader? skills = null,
        Func<AutomationDto, CancellationToken, Task<string>>? automationExecutor = null,
        ModelDownloadService? models = null,
        ToolOutputSpillManager? spillManager = null,
        AgentHookEngine? hookEngine = null,
        ContextCompactor? compactor = null,
        WorkspaceRuleLoader? ruleLoader = null,
        PermissionPolicyEngine? permissionPolicy = null,
        BackgroundProcessManager? backgroundProcesses = null,
        WebSearchTool? webSearch = null,
        IBrowserBridge? browserBridge = null,
        AskUserQuestionBroker? askUserBroker = null,
        PluginManager? plugins = null,
        QuickCommandRegistry? quickCommands = null,
        MemoryExtractionWorker? memoryExtractionWorker = null,
        WebFetchTool? webFetch = null,
        WindowsSandboxRunner? sandboxRunner = null,
        LocalEgressProxy? egressProxy = null,
        bool enableRestrictedTokenSandbox = false,
        bool enableLowIntegritySandbox = false,
        bool startEgressProxy = false,
        string? appDataRoot = null,
        IProcessSupervisor? lspProcessSupervisor = null,
        TimeProvider? lspTimeProvider = null)
    {
        _cloudApi = cloudApi ?? throw new ArgumentNullException(nameof(cloudApi));
        _cloudApi.SessionInvalidated += OnCloudSessionInvalidated;
        var isolatedRoot = string.IsNullOrWhiteSpace(appDataRoot) ? null : appDataRoot.Trim();
        _ownsDatabase = db is null;
        _db = db ?? new AppDatabase(isolatedRoot is null ? null : Path.Combine(isolatedRoot, "data", "workfunny.db"));
        _workspaceTrustChecker = new EngineWorkspaceTrustChecker(_db);
        _grantTokens = new FileGrantTokenService();
        _fileMutationLocks = fileTools?.LockRegistry ?? FileMutationLockRegistry.Shared;
        _fileTools = fileTools ?? new WorkspaceFileTools(_db, lockRegistry: _fileMutationLocks);
        _editor = new EditorService(_fileTools, _fileMutationLocks, _db, _grantTokens);
        _guard = guard ?? new PermissionGuard();
        _ownsWatcher = watcher is null;
        _watcher = watcher ?? new WorkspaceWatcherService();
        _mcp = mcp ?? new McpManager(
            isolatedRoot is null ? null : Path.Combine(isolatedRoot, "mcp.json"),
            catalogStore: _db);
        _ownsSkills = skills is null;
        _skills = skills ?? new SkillLoader(
            skillsRoot: isolatedRoot is null ? null : Path.Combine(isolatedRoot, "skills"));
        _experts = new ExpertManager(_db, _skills);
        if (models is null)
        {
            _ownsHttpClient = true;
            _ownedModelHttpClient = new HttpClient(
                HttpClientChannels.CreateHardenedHandler(isSse: false, officialDomainSpkiPinsSha256: null, allowAutoRedirect: true),
                disposeHandler: true)
            {
                Timeout = TimeSpan.FromMinutes(10),
                DefaultRequestVersion = System.Net.HttpVersion.Version11,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
            };
            _models = new ModelDownloadService(
                _ownedModelHttpClient,
                modelsRoot: isolatedRoot is null ? null : Path.Combine(isolatedRoot, "models"));
        }
        else
        {
            _models = models;
        }
        _voice = new VoiceEngine(_models);
        _ocr = new LocalOcrService(_models);
        _office = new OfficeEngine(_ocr);
        _memory = new MemoryService(_db, evolutionStore: _db);
        _localEmbedding = new LocalEmbeddingService();
        _knowledge = new KnowledgeService(_db, _office, chunkStore: _db, embeddingService: _localEmbedding);
        _spillManager = spillManager ?? new ToolOutputSpillManager(
            cacheRoot: isolatedRoot is null ? null : Path.Combine(isolatedRoot, "cache", "tool-outputs"));
        _hasCustomHookEngine = hookEngine is not null;
        _hookifyEngine = new HookifyRuleEngine();
        _hookEngine = hookEngine ?? AgentHookEngine.CreateWithBuiltIns(hookifyRuleEngine: _hookifyEngine);
        _temporaryHookEngine = AgentHookEngine.CreateWithBuiltIns(hookifyRuleEngine: _hookifyEngine);
        _hooksTrustVerifier = new SqliteWorkspaceHooksTrustVerifier(_db);
        _compactor = compactor ?? new ContextCompactor();
        _ruleLoader = ruleLoader ?? new WorkspaceRuleLoader();
        _modelRouter = new SubagentModelRouter(
            catalogFetcher: async ct => (await _cloudApi.GetModelsAsync(ct).ConfigureAwait(false)).Models);
        _hasCustomPermissionPolicy = permissionPolicy is not null;
        _permissionPolicy = permissionPolicy ?? new PermissionPolicyEngine();
        _temporaryPermissionPolicy = new PermissionPolicyEngine(new PermissionPolicyEngineOptions { WorkspaceRoot = null });
        _sandboxRunner = sandboxRunner ?? new WindowsSandboxRunner();
        _commandTool = new CommandTool(_sandboxRunner);
        _backgroundProcesses = backgroundProcesses ?? new BackgroundProcessManager(_sandboxRunner);
        _enableRestrictedTokenSandbox = enableRestrictedTokenSandbox;
        _enableLowIntegritySandbox = enableLowIntegritySandbox;
        if (egressProxy is not null)
        {
            AttachEgressProxy(egressProxy);
        }
        else if (startEgressProxy)
        {
            EnsureEgressProxy();
        }
        _quickCommands = quickCommands ?? new QuickCommandRegistry(_skills);
        _plugins = plugins ?? new PluginManager(
            _experts,
            _skills,
            _mcp,
            _quickCommands,
            _hooksTrustVerifier,
            pluginsRoot: isolatedRoot is null ? null : Path.Combine(isolatedRoot, "plugins"),
            workspaceTrustChecker: _workspaceTrustChecker);
        _memoryExtractionWorker = memoryExtractionWorker ?? new MemoryExtractionWorker(_memory, ExtractMemoryCandidatesAsync);
        _sessionReadPaths = new SessionReadPathRegistry();
        var isolatedLspLocalAppData = isolatedRoot is null ? null : Path.Combine(isolatedRoot, "lsp-local");
        _lspRegistry = new LspServerRegistry(isolatedLspLocalAppData);
        _lspService = new LspService(
            lspProcessSupervisor ?? new EngineProcessSupervisor(),
            _workspaceTrustChecker,
            new EnginePathSafetyChecker(),
            new EngineEnvScrubber(),
            _lspRegistry,
            new LspServiceOptions
            {
                LocalAppDataOverride = isolatedLspLocalAppData,
                TimeProvider = lspTimeProvider ?? TimeProvider.System
            });
        _lspService.DiagnosticsFlushed += HandleLspDiagnosticsFlushed;
        _lspTools = new LspToolHandler(
            _lspService,
            new SafePathResolver(),
            new CodeAstAnalyzer(),
            _rgTool,
            _workspaceTrustChecker);
        _webSearch = webSearch ?? new WebSearchTool(_cloudApi.ControlHttp, _cloudApi.TokenStore);
        _webFetch = webFetch ?? new WebFetchTool();
        if (browserBridge is not null)
        {
            _browserBridge.Attach(browserBridge);
        }
        _browser = new BrowserAutomationService(_browserBridge);
        _browser.EventEmitted += ev => EventEmitted?.Invoke(ev);
        _askUserBroker = askUserBroker ?? new AskUserQuestionBroker();
        _askUserBroker.EventEmitted += ev => EventEmitted?.Invoke(ev);

        try
        {
            _plugins.ReprojectAll();
            var startupPluginHooks = _plugins.GetActivePluginHooksAsync(CancellationToken.None).GetAwaiter().GetResult();
            _hookEngine.ReplacePluginHooks(startupPluginHooks);
            _temporaryHookEngine.ReplacePluginHooks(startupPluginHooks);
        }
        catch
        {
            // Best-effort plugin re-projection and hook assembly on startup.
        }

        _mcp.StartBackgroundCatalogRefresh().SafeFireAndForget("mcp.catalog", "startup_refresh");

        try
        {
            _spillManager.CleanupExpired();
        }
        catch
        {
            // Best-effort 24h TTL cleanup on service startup.
        }

        _agentLoopFactory = () => CreateAgentLoopForWorkspace(ActiveWorkspacePath);

        _headlessAutomationExecutor = new HeadlessAutomationExecutor(
            _db,
            _cloudApi,
            _skills,
            _experts,
            _memory,
            _ruleLoader,
            _agentLoopFactory,
            Emit,
            scopedAgentLoopFactory: CreateAgentLoopForWorkspace);

        _automations = automationExecutor is not null
            ? new AutomationSchedulerService(_db, automationExecutor)
            : new AutomationSchedulerService(_db, _headlessAutomationExecutor);

        _guard.EventEmitted += evt =>
        {
            EventEmitted?.Invoke(evt);
            if (string.Equals(evt.Event, "tool.confirmRequest", StringComparison.Ordinal) &&
                evt.Payload is ToolConfirmRequestEvent confirmEvt)
            {
                FireNotificationHookAsync(confirmEvt.SessionId, confirmEvt.TurnId, $"Confirmation requested for {confirmEvt.ToolName}: {confirmEvt.Reason}")
                    .SafeFireAndForget("agent.hooks", "notification:tool.confirmRequest");
            }
        };
        _watcher.EventEmitted += evt => EventEmitted?.Invoke(evt);
        _automations.EventEmitted += evt =>
        {
            EventEmitted?.Invoke(evt);
            if (string.Equals(evt.Event, "automation.notification", StringComparison.Ordinal) &&
                evt.Payload is AutomationNotificationEvent notifEvt)
            {
                FireNotificationHookAsync(notifEvt.SessionId ?? string.Empty, string.Empty, $"Automation '{notifEvt.AutomationName}' {notifEvt.Status}: {notifEvt.Message}")
                    .SafeFireAndForget("agent.hooks", "notification:automation");
            }
        };
        _voice.PartialRecognized += evt => Emit("voice.partial", evt);
        _voice.FinalRecognized += evt => Emit("voice.final", evt);
        _voice.AudioLevelUpdated += evt => Emit("voice.level", evt);
        _terminals = new TerminalManager(Emit);
    }

    public event Action<RpcEvent>? EventEmitted;

    public AppDatabase Database => _db;
    public FileMutationLockRegistry FileMutationLocks => _fileMutationLocks;
    public WorkspaceFileTools FileTools => _fileTools;
    public EditorService Editor => _editor;
    public PermissionGuard Guard => _guard;
    public WorkspaceWatcherService Watcher => _watcher;
    public McpManager Mcp => _mcp;
    public SkillLoader Skills => _skills;
    public ExpertManager Experts => _experts;
    public MemoryService Memory => _memory;
    public KnowledgeService Knowledge => _knowledge;
    public AutomationSchedulerService Automations => _automations;
    public ModelDownloadService Models => _models;
    public VoiceEngine Voice => _voice;
    public LocalOcrService Ocr => _ocr;
    public AgentHookEngine HookEngine => _hookEngine;
    public SqliteWorkspaceHooksTrustVerifier HooksTrustVerifier => _hooksTrustVerifier;
    public ContextCompactor Compactor => _compactor;
    public WorkspaceRuleLoader RuleLoader => _ruleLoader;
    public SubagentModelRouter ModelRouter => _modelRouter;
    public PermissionPolicyEngine PermissionPolicy => _permissionPolicy;
    public BackgroundProcessManager BackgroundProcesses => _backgroundProcesses;
    public TerminalManager Terminals => _terminals;
    public QuickCommandRegistry QuickCommands => _quickCommands;
    public PluginManager Plugins => _plugins;
    public BrowserAutomationService Browser => _browser;
    public AskUserQuestionBroker AskUserBroker => _askUserBroker;
    public WebSearchTool WebSearch => _webSearch;
    public LocalEmbeddingService LocalEmbedding => _localEmbedding;
    public MemoryExtractionWorker MemoryExtractionWorker => _memoryExtractionWorker;
    public FileGrantTokenService GrantTokens => _grantTokens;
    public SessionReadPathRegistry SessionReadPaths => _sessionReadPaths;
    public EngineWorkspaceTrustChecker WorkspaceTrust => _workspaceTrustChecker;
    public LspServerRegistry LspRegistry => _lspRegistry;
    public LspService Lsp => _lspService;
    public LspToolHandler LspTools => _lspTools;

    public AttachExternalFileResult AttachExternalFileToSession(string sessionId, string grantToken, string connectionId)
    {
        var session = GetSession(sessionId);
        return _sessionReadPaths.AttachFromGrantToken(session.Id, grantToken, connectionId, _grantTokens);
    }

    public LocalEgressProxy EnsureEgressProxy(IEnumerable<string>? defaultAllowedDomains = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        lock (_sandboxGate)
        {
            if (_egressProxy is { IsRunning: true })
            {
                return _egressProxy;
            }

            var created = new LocalEgressProxy(defaultAllowedDomains);
            AttachEgressProxyLocked(created);
            return created;
        }
    }

    public SandboxStatusDto GetSandboxStatus(string? sessionId = null)
    {
        lock (_sandboxGate)
        {
            if (_egressProxy is { IsRunning: true } proxy)
            {
                return proxy.GetStatus(sessionId);
            }
        }

        return new SandboxStatusDto(
            IsWindows: OperatingSystem.IsWindows(),
            SandboxSupported: OperatingSystem.IsWindows(),
            ProxyRunning: false,
            ProxyListenEndpoint: null,
            DefaultAllowedDomains: [],
            SessionAllowedDomains: []);
    }

    public SandboxStatusDto ApproveSandboxEgressDomain(string host, string? sessionId = null)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new ArgumentException("Host is required.", nameof(host));
        }

        var proxy = EnsureEgressProxy();
        var effectiveSid = string.IsNullOrWhiteSpace(sessionId)
            ? LocalEgressProxy.DefaultSessionId
            : sessionId.Trim();
        proxy.AllowDomainForSession(effectiveSid, host);
        return proxy.GetStatus(effectiveSid);
    }

    public SandboxExecutionOptions? GetSandboxOptionsForSession(string sessionId)
    {
        LocalEgressProxy? proxy;
        lock (_sandboxGate)
        {
            proxy = _egressProxy;
        }

        var proxyRunning = proxy is { IsRunning: true };
        if (!proxyRunning && !_enableRestrictedTokenSandbox)
        {
            return null;
        }

        return new SandboxExecutionOptions(
            EnableRestrictedToken: _enableRestrictedTokenSandbox,
            EnableLowIntegrity: _enableLowIntegritySandbox,
            EnableEgressProxy: proxyRunning,
            ProxyUrl: proxyRunning ? proxy!.GetProxyUrl(sessionId) : null,
            SessionId: sessionId);
    }

    private void AttachEgressProxy(LocalEgressProxy proxy)
    {
        lock (_sandboxGate)
        {
            AttachEgressProxyLocked(proxy);
        }
    }

    private void AttachEgressProxyLocked(LocalEgressProxy proxy)
    {
        if (_egressProxy is not null && !ReferenceEquals(_egressProxy, proxy))
        {
            _egressProxy.EgressBlocked -= HandleProxyEgressBlocked;
        }

        _egressProxy = proxy;
        proxy.EgressBlocked -= HandleProxyEgressBlocked;
        proxy.EgressBlocked += HandleProxyEgressBlocked;
    }

    private void HandleProxyEgressBlocked(SandboxEgressBlockedEvent ev)
        => Emit("sandbox.egressBlocked", ev);

    public void AttachBrowserBridge(IBrowserBridge bridge)
        => _browserBridge.Attach(bridge ?? throw new ArgumentNullException(nameof(bridge)));

    public async Task RefreshPluginHooksAsync(CancellationToken ct = default)
    {
        var activePluginHooks = await _plugins.GetActivePluginHooksAsync(ct).ConfigureAwait(false);
        _hookEngine.ReplacePluginHooks(activePluginHooks);
        _temporaryHookEngine.ReplacePluginHooks(activePluginHooks);
        foreach (var engine in _workspaceHookEngines.Values)
        {
            engine.ReplacePluginHooks(activePluginHooks);
        }
        _mcp.StartBackgroundCatalogRefresh().SafeFireAndForget("mcp.catalog", "refresh_plugin_hooks");
    }

    public string? ActiveWorkspacePath => _watcher.CurrentWorkspacePath;

    public WorkspaceDto OpenWorkspace(string path)
    {
        var ws = ApplyWorkspaceTransition(_db.UpsertWorkspace(path), startBackgroundLoads: true);
        return ws;
    }

    public async Task<WorkspaceDto> OpenWorkspaceAsync(string path, CancellationToken ct = default)
    {
        var ws = ApplyWorkspaceTransition(_db.UpsertWorkspace(path), startBackgroundLoads: false);
        await CompleteWorkspaceTransitionAsync(ws.Path, ct).ConfigureAwait(false);
        return ws;
    }

    public WorkspaceDto SwitchWorkspace(string workspaceId)
    {
        var ws = ApplyWorkspaceTransition(_db.TouchWorkspace(workspaceId), startBackgroundLoads: true);
        return ws;
    }

    public async Task<WorkspaceDto> SwitchWorkspaceAsync(string workspaceId, CancellationToken ct = default)
    {
        var ws = ApplyWorkspaceTransition(_db.TouchWorkspace(workspaceId), startBackgroundLoads: false);
        await CompleteWorkspaceTransitionAsync(ws.Path, ct).ConfigureAwait(false);
        return ws;
    }

    private WorkspaceDto ApplyWorkspaceTransition(WorkspaceDto ws, bool startBackgroundLoads)
    {
        _hookEngine.ClearWorkspaceHooks();
        _activeWorkspaceId = ws.Id;
        _watcher.Watch(ws.Path);
        _hookEngine.ClearWorkspaceHooks();
        _skills.SetWorkspaceRoot(ws.Path);
        _mcp.SetWorkspaceRoot(ws.Path, path => _workspaceTrustChecker.CheckTrust(path).IsTrusted);
        ResolvePermissionPolicyForWorkspace(ws.Path).ReloadFromDisk(ws.Path);
        if (startBackgroundLoads)
        {
            LoadWorkspaceHooksAsync(ws.Path).SafeFireAndForget("agent.hooks", "load_workspace_hooks");
            _lspService.SwitchWorkspaceAsync(ws.Path).SafeFireAndForget("lsp.workspace", "switch_workspace");
            _mcp.StartBackgroundCatalogRefresh().SafeFireAndForget("mcp.catalog", "workspace_transition");
        }

        return ws;
    }

    private async Task CompleteWorkspaceTransitionAsync(string workspacePath, CancellationToken ct)
    {
        await LoadWorkspaceHooksAsync(workspacePath, ct).ConfigureAwait(false);
        await _lspService.SwitchWorkspaceAsync(workspacePath, ct).ConfigureAwait(false);
        _mcp.StartBackgroundCatalogRefresh().SafeFireAndForget("mcp.catalog", "complete_workspace_transition");
    }

    public WorkspaceTrustStatusDto GetWorkspaceTrustStatus(string? workspacePath = null)
    {
        var target = string.IsNullOrWhiteSpace(workspacePath) ? ActiveWorkspacePath : workspacePath.Trim();
        if (string.IsNullOrWhiteSpace(target))
        {
            return new WorkspaceTrustStatusDto(string.Empty, string.Empty, IsTrusted: false, Reason: "No active workspace is open.");
        }

        var decision = _workspaceTrustChecker.CheckTrust(target);
        return new WorkspaceTrustStatusDto(
            WorkspacePath: target,
            CanonicalPath: decision.CanonicalWorkspaceRoot,
            IsTrusted: decision.IsTrusted,
            TrustedAtUtc: decision.TrustedAtUtc,
            Reason: decision.Reason);
    }

    public async Task<WorkspaceTrustStatusDto> TrustWorkspaceAsync(WorkspaceTrustRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.WorkspacePath))
        {
            throw new ArgumentException("WorkspacePath is required.", nameof(request));
        }

        var resolved = _fileTools.PathResolver.ResolveAndClassify(request.WorkspacePath, null);
        if (resolved.IsL0Forbidden || resolved.Zone == PathZone.L0Forbidden || resolved.IsUnresolvableReparsePoint)
        {
            throw new UnauthorizedAccessException(resolved.ForbiddenReason ?? $"Workspace path '{request.WorkspacePath}' is forbidden (L0 or unresolvable reparse point).");
        }

        var canonical = PathKey.Normalize(resolved.CanonicalPath);
        var record = _db.SetWorkspaceTrust(canonical, request.Trusted, request.Note);
        _mcp.RefreshWorkspaceTrust();

        if (!record.Trusted)
        {
            await _lspService.EvictWorkspaceAsync(canonical, ct).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(ActiveWorkspacePath) &&
            PathKey.Equals(ActiveWorkspacePath, canonical))
        {
            await LoadWorkspaceHooksAsync(canonical, ct).ConfigureAwait(false);
            if (record.Trusted)
            {
                _mcp.StartBackgroundCatalogRefresh().SafeFireAndForget("mcp.catalog", "workspace_trust_changed");
            }
        }
        else if (_workspaceHookEngines.TryRemove(NormalizeWorkspaceKey(canonical), out var cachedEngine))
        {
            cachedEngine.ClearWorkspaceHooks();
            cachedEngine.ReplacePluginHooks([]);
        }

        var status = new WorkspaceTrustStatusDto(
            WorkspacePath: request.WorkspacePath,
            CanonicalPath: record.CanonicalPath,
            IsTrusted: record.Trusted,
            TrustedAtUtc: record.TrustedAtUtc,
            Reason: record.Note);
        Emit("workspace.trustChanged", status);
        return status;
    }

    public async Task<HooksLoadResult> LoadWorkspaceHooksAsync(string? workspaceRoot, CancellationToken ct = default)
    {
        var engine = ResolveHookEngineForWorkspace(workspaceRoot);
        HooksLoadResult result;
        await _hookLoadLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            result = await engine.LoadConfigAsync(workspaceRoot, _hooksTrustVerifier, ct: ct, workspaceTrustChecker: _workspaceTrustChecker).ConfigureAwait(false);
            var activePluginHooks = await _plugins.GetActivePluginHooksAsync(ct).ConfigureAwait(false);
            var combinedPluginHooks = activePluginHooks.ToList();
            if (!string.IsNullOrWhiteSpace(workspaceRoot))
            {
                var wsPlugins = await _plugins.EvaluateWorkspacePluginsAsync(workspaceRoot, ct).ConfigureAwait(false);
                if (wsPlugins.WorkspaceTrusted && wsPlugins.ActiveHooks.Count > 0)
                {
                    combinedPluginHooks.AddRange(wsPlugins.ActiveHooks);
                }
            }
            engine.ReplacePluginHooks(combinedPluginHooks);
        }
        finally
        {
            _hookLoadLock.Release();
        }
        if (result.HasUntrustedWorkspaceHooks)
        {
            Emit("hooks.untrustedDetected", new
            {
                workspacePath = workspaceRoot ?? string.Empty,
                hooksFilePath = result.WorkspaceHooksFilePath,
                sha256Hash = result.WorkspaceHooksSha256,
                warning = result.TrustWarning
            });
        }
        return result;
    }

    public async Task<HooksLoadResult> TrustWorkspaceHooksAsync(TrustWorkspaceHooksRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.WorkspacePath))
        {
            throw new ArgumentException("WorkspacePath is required.", nameof(request));
        }

        var resolvedWs = _fileTools.PathResolver.ResolveAndClassify(request.WorkspacePath, null);
        if (resolvedWs.IsL0Forbidden || resolvedWs.Zone == PathZone.L0Forbidden || resolvedWs.IsUnresolvableReparsePoint)
        {
            throw new UnauthorizedAccessException(
                resolvedWs.ForbiddenReason ?? $"Workspace path '{request.WorkspacePath}' is forbidden (L0 or unresolvable reparse point).");
        }

        var canonicalWs = PathKey.Normalize(resolvedWs.CanonicalPath);
        var hooksFilePath = string.IsNullOrWhiteSpace(request.HooksFilePath)
            ? Path.Combine(canonicalWs, ".workfunny", "hooks.json")
            : request.HooksFilePath;
        var resolvedHooksFile = _fileTools.PathResolver.ResolveAndClassify(hooksFilePath, canonicalWs);
        if (resolvedHooksFile.IsL0Forbidden ||
            resolvedHooksFile.Zone == PathZone.L0Forbidden ||
            resolvedHooksFile.IsUnresolvableReparsePoint ||
            resolvedHooksFile.IsSymlinkOrJunction ||
            resolvedHooksFile.Zone != PathZone.L1Workspace)
        {
            throw new UnauthorizedAccessException(
                resolvedHooksFile.ForbiddenReason ?? $"Hooks file path '{hooksFilePath}' must be a non-symlink file inside the workspace (L1Workspace).");
        }

        var canonicalHooksFile = PathKey.Normalize(resolvedHooksFile.CanonicalPath);
        IReadOnlyList<string>? approvedCommands = null;
        if (File.Exists(canonicalHooksFile))
        {
            try
            {
                var rawHooksJson = await File.ReadAllTextAsync(canonicalHooksFile, ct).ConfigureAwait(false);
                var parsedHooks = HooksConfigLoader.ParseHooksJson(rawHooksJson, "workspace", canonicalWs);
                approvedCommands = HooksConfigLoader.ExtractCommandSignatures(parsedHooks);
            }
            catch
            {
                approvedCommands = null;
            }
        }
        _db.TrustWorkspaceHooks(canonicalWs, canonicalHooksFile, request.Sha256Hash, approvedCommands);
        if (_db.GetWorkspaceTrust(canonicalWs) is null)
        {
            var record = _db.SetWorkspaceTrust(canonicalWs, trusted: true, note: "Trusted via hooks.trustWorkspace");
            _mcp.RefreshWorkspaceTrust();
            _mcp.StartBackgroundCatalogRefresh().SafeFireAndForget("mcp.catalog", "hooks_trust_workspace");
            Emit("workspace.trustChanged", new WorkspaceTrustStatusDto(
                request.WorkspacePath,
                record.CanonicalPath,
                record.Trusted,
                record.TrustedAtUtc,
                record.Note));
        }
        return await LoadWorkspaceHooksAsync(canonicalWs, ct).ConfigureAwait(false);
    }

    private static string NormalizeWorkspaceKey(string? workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            return string.Empty;
        }
        if (PathKey.TryNormalize(workspaceRoot, out var normalized))
        {
            return normalized;
        }
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        }
        catch
        {
            return workspaceRoot.Trim();
        }
    }

    private AgentHookEngine ResolveHookEngineForWorkspace(string? workspaceRoot)
    {
        if (_hasCustomHookEngine)
        {
            return _hookEngine;
        }

        var key = NormalizeWorkspaceKey(workspaceRoot);
        if (string.IsNullOrEmpty(key))
        {
            return _temporaryHookEngine;
        }

        if (string.Equals(key, NormalizeWorkspaceKey(ActiveWorkspacePath), StringComparison.OrdinalIgnoreCase))
        {
            return _hookEngine;
        }

        return _workspaceHookEngines.GetOrAdd(key, _ =>
        {
            var engine = AgentHookEngine.CreateWithBuiltIns(hookifyRuleEngine: _hookifyEngine);
            try
            {
                var pluginHooks = _plugins.GetActivePluginHooksAsync(CancellationToken.None).GetAwaiter().GetResult();
                engine.ReplacePluginHooks(pluginHooks);
            }
            catch
            {
                // Best-effort plugin hook attachment on secondary workspaces.
            }
            return engine;
        });
    }

    private PermissionPolicyEngine ResolvePermissionPolicyForWorkspace(string? workspaceRoot)
    {
        if (_hasCustomPermissionPolicy)
        {
            return _permissionPolicy;
        }

        var key = NormalizeWorkspaceKey(workspaceRoot);
        if (string.IsNullOrEmpty(key))
        {
            return _temporaryPermissionPolicy;
        }

        if (string.Equals(key, NormalizeWorkspaceKey(ActiveWorkspacePath), StringComparison.OrdinalIgnoreCase))
        {
            return _permissionPolicy;
        }

        return _workspacePolicies.GetOrAdd(
            key,
            _ => new PermissionPolicyEngine(new PermissionPolicyEngineOptions { WorkspaceRoot = workspaceRoot }));
    }

    private AgentLoop CreateAgentLoopForWorkspace(string? workspaceRoot)
    {
        var key = NormalizeWorkspaceKey(workspaceRoot);
        var hooks = ResolveHookEngineForWorkspace(workspaceRoot);
        var policy = ResolvePermissionPolicyForWorkspace(workspaceRoot);

        AgentLoop CreateSubagentLoop() => new(
            _cloudApi,
            _db,
            _fileTools,
            _rgTool,
            _commandTool,
            _guard,
            _office,
            _mcp,
            null,
            _memory,
            _knowledge,
            webFetch: _webFetch,
            ocr: _ocr,
            experts: _experts,
            skills: _skills,
            spillManager: _spillManager,
            hookEngine: hooks,
            compactor: _compactor,
            ruleLoader: _ruleLoader,
            permissionPolicy: policy,
            backgroundProcesses: _backgroundProcesses,
            webSearch: _webSearch,
            browser: _browser,
            askUserBroker: _askUserBroker,
            sessionToolActivationProvider: _ => new SessionToolActivationState(),
            sandboxOptionsProvider: GetSandboxOptionsForSession,
            lspTools: _lspTools);

        var subagents = _workspaceSubagentRunners.GetOrAdd(
            key,
            _ => new SubagentRunner(
                CreateSubagentLoop,
                _experts,
                _skills,
                db: _db,
                modelRouter: _modelRouter,
                hookEngine: hooks,
                permissionModeProvider: sid => _sessionPermissionModes.TryGetValue(sid, out var live) ? live : null,
                isSessionToolAutoAllowed: (sid, tool) => _sessionAutoAllowedTools.TryGetValue(sid, out var set) && set.ContainsKey(tool),
                markSessionToolAutoAllowed: (sid, tool) =>
                {
                    var set = _sessionAutoAllowedTools.GetOrAdd(sid, _ => new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase));
                    set[tool] = 1;
                }));

        return new AgentLoop(
            _cloudApi,
            _db,
            _fileTools,
            _rgTool,
            _commandTool,
            _guard,
            _office,
            _mcp,
            subagents,
            _memory,
            _knowledge,
            webFetch: _webFetch,
            ocr: _ocr,
            experts: _experts,
            skills: _skills,
            spillManager: _spillManager,
            hookEngine: hooks,
            compactor: _compactor,
            ruleLoader: _ruleLoader,
            permissionPolicy: policy,
            backgroundProcesses: _backgroundProcesses,
            webSearch: _webSearch,
            browser: _browser,
            askUserBroker: _askUserBroker,
            sessionToolActivationProvider: sid => _sessionToolActivations.GetOrAdd(sid, _ => new SessionToolActivationState()),
            sandboxOptionsProvider: GetSandboxOptionsForSession,
            lspTools: _lspTools);
    }

    public IReadOnlyList<WorkspaceDto> ListWorkspaces()
        => _db.ListWorkspaces();

    public bool DeleteWorkspace(string workspaceId)
    {
        var deleted = _db.DeleteWorkspace(workspaceId);
        if (deleted && string.Equals(_activeWorkspaceId, workspaceId, StringComparison.Ordinal))
        {
            _activeWorkspaceId = null;
            _watcher.Stop();
        }
        return deleted;
    }

    public IReadOnlyList<ChatSessionSummaryDto> ListSessions()
    {
        var list = _db.ListSessions();
        if (list.Count == 0)
        {
            return list;
        }

        List<ChatSessionSummaryDto>? updated = null;
        for (var i = 0; i < list.Count; i++)
        {
            var item = list[i];
            if (item.MessageCount > 0 && SmartSessionTitleGenerator.IsDefaultTitle(item.Title))
            {
                var full = _db.GetSession(item.Id);
                if (full is not null && full.Messages.Count > 0)
                {
                    var firstUser = full.Messages.FirstOrDefault(m => m.Role == "user")?.Content;
                    var firstAssistant = full.Messages.FirstOrDefault(m => m.Role == "assistant")?.Content;
                    var smartTitle = SmartSessionTitleGenerator.Generate(firstUser, firstAssistant);
                    if (!SmartSessionTitleGenerator.IsDefaultTitle(smartTitle))
                    {
                        _db.UpdateSessionMeta(item.Id, title: smartTitle, modelId: full.ModelId, workMode: full.WorkMode);
                        updated ??= [.. list];
                        updated[i] = item with { Title = smartTitle };
                    }
                }
            }
        }

        return updated ?? list;
    }

    public ChatSessionDto CreateSession(ChatCreateSessionRequest? request = null)
    {
        var isTemporary = request?.Temporary == true;
        var workspaceId = isTemporary
            ? null
            : (string.IsNullOrWhiteSpace(request?.WorkspaceId) ? _activeWorkspaceId : request.WorkspaceId.Trim());
        var sessionKind = isTemporary ? "temporary" : "chat";
        return _db.CreateSession(request?.Title, request?.ModelId, workspaceId, request?.ExpertId, request?.WorkMode, sessionKind);
    }

    public ChatSessionDto GetSession(string sessionId)
        => _db.GetSession(sessionId) ?? throw new KeyNotFoundException($"Session '{sessionId}' not found.");

    public ChatSessionDto RenameSession(string sessionId, string title)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new ArgumentException("SessionId is required.", nameof(sessionId));
        }

        var normalized = (title ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(normalized))
        {
            throw new ArgumentException("Session title cannot be empty.", nameof(title));
        }
        if (normalized.Length > 80)
        {
            normalized = normalized[..80];
        }

        var existing = _db.GetSession(sessionId) ?? throw new KeyNotFoundException($"Session '{sessionId}' not found.");
        _db.UpdateSessionMeta(sessionId, title: normalized, modelId: existing.ModelId, workMode: existing.WorkMode);
        return _db.GetSession(sessionId) ?? existing with { Title = normalized, UpdatedAt = DateTimeOffset.UtcNow };
    }

    public bool DeleteSession(string sessionId)
    {
        var existing = _db.GetSession(sessionId);
        var wsRoot = existing is not null ? ResolveWorkspaceRootForSession(existing) : ActiveWorkspacePath;

        Abort(sessionId);
        _fileTools.ClearSessionReadState(sessionId);
        _sessionReadPaths.ClearSession(sessionId);
        _sessionToolActivations.TryRemove(sessionId, out _);
        _lastTurnTasks.TryRemove(sessionId, out _);
        lock (_sandboxGate)
        {
            _egressProxy?.ClearSession(sessionId);
        }
        _permissionPolicy.ClearLayer(PolicyLayer.Session, sessionId);
        _temporaryPermissionPolicy.ClearLayer(PolicyLayer.Session, sessionId);
        foreach (var policy in _workspacePolicies.Values)
        {
            policy.ClearLayer(PolicyLayer.Session, sessionId);
        }

        try
        {
            var hooks = ResolveHookEngineForWorkspace(wsRoot);
            _ = hooks.ExecuteAsync(new HookContext
            {
                SessionId = sessionId,
                Event = HookEvent.SessionEnd,
                WorkspaceRoot = wsRoot ?? string.Empty
            }, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch
        {
            // Session deletion must never fail on SessionEnd hook errors.
        }
        return _db.DeleteSession(sessionId);
    }

    public IReadOnlyList<ToolTraceDto> GetTraces(string sessionId)
        => _db.GetToolTraces(sessionId);

    public IReadOnlyList<TurnUsageLogDto> GetUsageLogs(string sessionId)
        => _db.GetTurnUsageLogs(sessionId);

    public IReadOnlyList<TurnUsageLogDto> ListRecentUsageLogs(int limit = 50)
        => _db.ListRecentTurnUsageLogs(limit);

    public SessionPlanDto? GetLatestPlan(string sessionId)
        => _db.GetLatestSessionPlan(sessionId);

    public SessionPlanDto ApprovePlan(PlanApproveRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var plan = !string.IsNullOrWhiteSpace(request.PlanId)
            ? _db.GetSessionPlan(request.PlanId)
            : _db.GetLatestSessionPlan(request.SessionId);
        if (plan is null || !string.Equals(plan.SessionId, request.SessionId, StringComparison.Ordinal))
        {
            throw new KeyNotFoundException($"No pending plan found for session '{request.SessionId}'.");
        }

        var transition = TaskGraphEngine.TransitionPlanState(plan.State, PlanStates.Executing);
        if (!transition.Succeeded)
        {
            throw new InvalidOperationException(transition.ErrorMessage ?? $"Cannot approve plan in state '{plan.State}'.");
        }

        var updated = plan with
        {
            State = PlanStates.Executing,
            ClearedContextOnApprove = request.ClearContext,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        _db.SaveSessionPlan(updated);

        var session = GetSession(request.SessionId);
        _db.UpdateSessionMeta(session.Id, title: null, modelId: session.ModelId, workMode: WorkModes.Standard);
        _db.UpdateSessionActivePlanAndWorkingState(session.Id, activePlanJson: JsonSerializer.Serialize(updated, RpcJsonOptions.Default));

        if (request.ClearContext)
        {
            var newEpochId = $"ep_{Guid.NewGuid():N}"[..16];
            var newCacheKey = PromptAssembler.ComputePromptCacheKey(session.WorkspaceId, session.Id, newEpochId);
            var workspaceRoot = ResolveWorkspaceRootForSession(session);
            var baseline = BuildFrozenBaselineForSession(
                requestSystemPrompt: null,
                effectiveWorkspaceId: session.WorkspaceId,
                workspaceRoot: workspaceRoot,
                effectiveExpertId: session.ExpertId);

            _db.SaveSessionEpochBaseline(
                session.Id,
                newEpochId,
                newCacheKey,
                baseline.Sha256Hash,
                baseline.Text,
                triggerReason: "plan_clear_context",
                mode: "checkpoint");

            var checkpointBody = $"# 已批准计划（开启新执行上下文）\n\n**{updated.Title}** (`{updated.Id}`)\n\n{updated.PlanMarkdown}";
            _db.InsertMessage(
                session.Id,
                new ChatMessageDto(Guid.NewGuid().ToString("N"), "system_checkpoint", checkpointBody, DateTimeOffset.UtcNow, session.ModelId, false),
                newEpochId,
                status: "completed",
                estimatedTokens: ContextCompactor.EstimateTokensForText(checkpointBody));
        }

        var planSteps = updated.Tasks.Select(t => new PlanStepDto(t.Id, t.Title, t.Status)).ToList();
        Emit("chat.planUpdated", new ChatPlanUpdatedEvent(session.Id, string.Empty, planSteps));
        return updated;
    }

    public SessionPlanDto RejectPlan(PlanRejectRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var plan = !string.IsNullOrWhiteSpace(request.PlanId)
            ? _db.GetSessionPlan(request.PlanId)
            : _db.GetLatestSessionPlan(request.SessionId);
        if (plan is null || !string.Equals(plan.SessionId, request.SessionId, StringComparison.Ordinal))
        {
            throw new KeyNotFoundException($"No plan found for session '{request.SessionId}'.");
        }

        var transition = TaskGraphEngine.TransitionPlanState(plan.State, PlanStates.Planning);
        if (!transition.Succeeded)
        {
            throw new InvalidOperationException(transition.ErrorMessage ?? $"Cannot reject plan in state '{plan.State}'.");
        }

        var updated = plan with
        {
            State = PlanStates.Planning,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        _db.SaveSessionPlan(updated);
        _db.UpdateSessionActivePlanAndWorkingState(request.SessionId, activePlanJson: JsonSerializer.Serialize(updated, RpcJsonOptions.Default));

        var steps = updated.Tasks.Select(t => new PlanStepDto(t.Id, t.Title, t.Status)).ToList();
        Emit("chat.planUpdated", new ChatPlanUpdatedEvent(request.SessionId, string.Empty, steps));
        return updated;
    }

    public async Task<ChatCompactResultDto> CompactSessionAsync(ChatCompactRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var session = GetSession(request.SessionId);
        var activeHistory = _db.GetActiveContextMessages(session.Id, out _);
        var latestCheckpoint = _db.GetLatestCompactionCheckpoint(session.Id);
        CompactionAnchor? existingAnchor = null;
        var historySource = activeHistory;
        if (latestCheckpoint is not null && !string.IsNullOrWhiteSpace(latestCheckpoint.SummaryMarkdown))
        {
            existingAnchor = new CompactionAnchor(latestCheckpoint.SummaryMarkdown);
            if (!string.IsNullOrWhiteSpace(latestCheckpoint.UpToMessageId))
            {
                var boundaryIdx = -1;
                for (var i = 0; i < activeHistory.Count; i++)
                {
                    if (string.Equals(activeHistory[i].Id, latestCheckpoint.UpToMessageId, StringComparison.Ordinal))
                    {
                        boundaryIdx = i;
                        break;
                    }
                }
                if (boundaryIdx >= 0)
                {
                    historySource = activeHistory.Skip(boundaryIdx + 1).ToList();
                }
            }
        }

        if (historySource.Count == 0)
        {
            var emptyMode = activeHistory.Count == 0 ? "empty_history" : "already_compacted";
            var emptyDto = new ChatCompactResultDto(
                session.Id,
                Compacted: false,
                TierApplied: null,
                Mode: emptyMode,
                BeforeTokens: 0,
                AfterTokens: 0,
                SavedTokens: 0,
                SummaryMarkdown: null);
            Emit("chat.compacted", emptyDto);
            return emptyDto;
        }

        var historyMessages = ConvertHistoryMessages(historySource);
        var historyIds = historySource.Select(m => m.Id).ToList();

        var epochBaseline = _db.GetSessionEpochBaseline(session.Id);
        var epochId = epochBaseline?.ActiveEpochId ?? "epoch-0";
        var frozenBaselineText = epochBaseline?.FrozenBaselineText ?? string.Empty;
        var cacheKey = epochBaseline?.PromptCacheKey ?? PromptAssembler.ComputePromptCacheKey(session.WorkspaceId, session.Id, epochId);
        var modelId = session.ModelId ?? string.Empty;
        var providerKind = PromptAssembler.ResolveProviderKind(modelId);
        var existingMutations = _db.GetContextViewMutations(session.Id, epochId);
        var pinnedIds = _db.GetPinnedMessageIds(session.Id);
        var workspaceRoot = ResolveWorkspaceRootForSession(session);
        var triggerReason = string.IsNullOrWhiteSpace(request.Reason) ? "manual" : request.Reason.Trim();

        var hookEngine = ResolveHookEngineForWorkspace(workspaceRoot);
        await LoadWorkspaceHooksAsync(workspaceRoot, ct).ConfigureAwait(false);
        var hookResult = await hookEngine.ExecuteAsync(new HookContext
        {
            SessionId = session.Id,
            TurnId = $"cmp_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
            Event = HookEvent.PreCompact,
            WorkspaceRoot = workspaceRoot ?? string.Empty,
            WorkMode = session.WorkMode,
            Metadata = new Dictionary<string, object?>
            {
                ["triggerReason"] = triggerReason
            }
        }, ct).ConfigureAwait(false);

        if (hookResult.IsBlocked)
        {
            return new ChatCompactResultDto(
                session.Id,
                Compacted: false,
                TierApplied: null,
                Mode: "precompact_hook_blocked",
                BeforeTokens: 0,
                AfterTokens: 0,
                SavedTokens: 0,
                SummaryMarkdown: hookResult.BlockReason ?? "PreCompact hook blocked manual compaction.");
        }

        IReadOnlyList<PreCompactAnchor>? preCompactAnchors = hookResult.PreCompactAnchors is { Count: > 0 }
            ? hookResult.PreCompactAnchors
            : null;
        var preCompactInput = preCompactAnchors is null
            ? null
            : new PreCompactContextInput(PreCompactAnchors: preCompactAnchors);

        var activeActivation = _sessionToolActivations.TryGetValue(session.Id, out var sessionAct)
            ? sessionAct
            : null;
        var frozenTools = await CreateAgentLoopForWorkspace(workspaceRoot)
            .BuildFrozenToolRegistryForSessionAsync(workspaceRoot, session.ExpertId, ct, activationState: activeActivation)
            .ConfigureAwait(false);

        Func<CompactionLlmRequest, CancellationToken, Task<CompactionLlmResult>>? llmCall = null;
        if (!string.IsNullOrWhiteSpace(modelId))
        {
            llmCall = async (req, token) =>
            {
                try
                {
                    var reqOptions = new ChatRequestOptions(
                        ToolChoice: req.ToolChoice,
                        PromptCacheKey: cacheKey,
                        CacheProviderHint: providerKind,
                        IdempotencyKey: AgentLoop.BuildStepIdempotencyKey(session.Id, $"cmp_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}", 1, "manual"),
                        AssembledPrompt: req.Prompt,
                        SessionId: session.Id,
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

                    var text = sb.ToString().Trim();
                    return string.IsNullOrWhiteSpace(text)
                        ? new CompactionLlmResult(false, null, ErrorMessage: "Empty manual compaction summary.")
                        : new CompactionLlmResult(true, text);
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
                SessionId: session.Id,
                EpochId: epochId,
                ModelContextWindow: 128_000,
                Messages: historyMessages,
                MessageIds: historyIds,
                PinnedMessageIds: pinnedIds,
                ExistingMutations: existingMutations,
                ForceCompact: true,
                TriggerReason: triggerReason,
                FrozenBaselineText: frozenBaselineText,
                ExistingCompactionAnchor: existingAnchor,
                FrozenTools: frozenTools,
                PreCompactInput: preCompactInput,
                CompactionLlmCall: llmCall,
                PreCompactAnchors: preCompactAnchors),
            ct).ConfigureAwait(false);

        if (result.WasCompacted && result.Anchor is not null && activeHistory.Count > 0)
        {
            var lastId = historySource.Count > 0 ? historySource[^1].Id : activeHistory[^1].Id;
            var newEpochId = $"ep_{Guid.NewGuid():N}"[..16];
            var newCacheKey = PromptAssembler.ComputePromptCacheKey(session.WorkspaceId, session.Id, newEpochId);
            var baselineHash = epochBaseline?.FrozenBaselineHash ?? CanonicalJsonSerializer.ComputeSha256HexFromText(frozenBaselineText);
            _db.SaveSessionEpochBaseline(
                session.Id,
                newEpochId,
                newCacheKey,
                baselineHash,
                frozenBaselineText,
                upToMessageId: lastId,
                parentEpochId: epochId,
                triggerReason: string.IsNullOrWhiteSpace(request.Reason) ? "manual" : request.Reason.Trim(),
                mode: result.Mode,
                summaryMarkdown: result.Anchor.SummaryMarkdown,
                preservedStateJson: result.PreservedStateJson ?? "{}",
                beforeTokens: result.WatermarkBefore.EstimatedTokens,
                afterTokens: result.AfterEstimatedTokens);
            if (!string.IsNullOrWhiteSpace(result.PreservedStateJson))
            {
                _db.UpdateSessionActivePlanAndWorkingState(session.Id, workingStateJson: result.PreservedStateJson);
            }
        }

        var dto = new ChatCompactResultDto(
            session.Id,
            result.WasCompacted,
            result.TierApplied,
            result.Mode,
            result.WatermarkBefore.EstimatedTokens,
            result.AfterEstimatedTokens,
            result.SavedTokens,
            result.Anchor?.SummaryMarkdown);
        Emit("chat.compacted", dto);
        return dto;
    }

    public ChatSendAcceptedDto StartSend(ChatSendRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ModelId))
        {
            throw new ArgumentException("ModelId is required.", nameof(request));
        }
        if (string.IsNullOrWhiteSpace(request.Content))
        {
            throw new ArgumentException("Content is required.", nameof(request));
        }

        var sessionId = string.IsNullOrWhiteSpace(request.SessionId) ? Guid.NewGuid().ToString("N") : request.SessionId;
        var resolvedWorkMode = WorkModes.IsValid(request.WorkMode) ? request.WorkMode! : WorkModes.Standard;
        var existingBeforeEnsure = _db.GetSession(sessionId);
        var requestedTemporary = request.Temporary == true;
        var initialWorkspaceId = requestedTemporary
            ? null
            : (existingBeforeEnsure is not null
                ? (string.IsNullOrWhiteSpace(request.WorkspaceId) ? existingBeforeEnsure.WorkspaceId : request.WorkspaceId)
                : (request.WorkspaceId ?? _activeWorkspaceId));
        var initialExpertForNew = string.IsNullOrWhiteSpace(request.ExpertId) ? null : request.ExpertId.Trim();
        var attachmentNames = request.Images?
            .Select(img => img.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .ToArray();
        var initialAutoTitle = SmartSessionTitleGenerator.Generate(request.Content, attachmentNames: attachmentNames);
        var session = _db.EnsureSession(
            sessionId,
            initialAutoTitle,
            request.ModelId,
            initialWorkspaceId,
            initialExpertForNew,
            resolvedWorkMode);
        var isNewSession = session.Messages.Count == 0;
        var shouldAutoTitleOnTurn = isNewSession && SmartSessionTitleGenerator.IsDefaultTitle(session.Title);

        Abort(session.Id);

        var now = DateTimeOffset.UtcNow;
        var turnId = Guid.NewGuid().ToString("N");
        var userMsg = new ChatMessageDto(Guid.NewGuid().ToString("N"), "user", request.Content, now, request.ModelId, false);
        var assistantMsgId = Guid.NewGuid().ToString("N");
        var assistantMsg = new ChatMessageDto(assistantMsgId, "assistant", string.Empty, now.AddMilliseconds(1), request.ModelId, true);

        var newTitle = shouldAutoTitleOnTurn && !SmartSessionTitleGenerator.IsDefaultTitle(initialAutoTitle)
            ? initialAutoTitle
            : null;
        var effectiveWorkMode = WorkModes.IsValid(request.WorkMode) ? request.WorkMode! : session.WorkMode;
        _db.UpdateSessionMeta(session.Id, newTitle, request.ModelId, effectiveWorkMode);
        if (newTitle is not null)
        {
            Emit("chat.sessionRenamed", new { sessionId = session.Id, title = newTitle });
        }

        var previousExpertId = string.IsNullOrWhiteSpace(session.ExpertId) ? null : session.ExpertId.Trim();
        var effectiveExpertId = request.ExpertId is null
            ? previousExpertId
            : (string.IsNullOrWhiteSpace(request.ExpertId) ? null : request.ExpertId.Trim());
        var expertChanged = !string.Equals(previousExpertId, effectiveExpertId, StringComparison.Ordinal);
        if (expertChanged)
        {
            _db.UpdateSessionExpert(session.Id, effectiveExpertId);
        }
        var explicitlyBoundWorkspaceOnFirstTurn =
            request.Temporary == false &&
            !string.IsNullOrWhiteSpace(request.WorkspaceId) &&
            session.Messages.Count == 0;
        var isTemporarySession =
            requestedTemporary ||
            (!explicitlyBoundWorkspaceOnFirstTurn && string.Equals(session.SessionKind, "temporary", StringComparison.OrdinalIgnoreCase));
        if (isTemporarySession && session.Messages.Count == 0)
        {
            _db.UpdateSessionWorkspace(session.Id, null, "temporary");
        }
        else if (!isTemporarySession && !string.IsNullOrWhiteSpace(request.WorkspaceId) && session.Messages.Count == 0 &&
                 (!string.Equals(session.WorkspaceId, request.WorkspaceId, StringComparison.Ordinal) ||
                  string.Equals(session.SessionKind, "temporary", StringComparison.OrdinalIgnoreCase)))
        {
            _db.UpdateSessionWorkspace(session.Id, request.WorkspaceId, "chat");
        }
        var effectiveWorkspaceId = isTemporarySession ? null : (request.WorkspaceId ?? session.WorkspaceId);
        var workspaceRoot = isTemporarySession ? null : ResolveWorkspaceRoot(effectiveWorkspaceId);
        if (!string.IsNullOrWhiteSpace(workspaceRoot) && !_hasCustomPermissionPolicy)
        {
            ResolvePermissionPolicyForWorkspace(workspaceRoot);
        }

        // Maintain or roll frozen Zone B baseline per session epoch (rolls on mid-session expert switch while preserving compaction summary)
        var priorCheckpoint = _db.GetLatestCompactionCheckpoint(session.Id);
        var epochBaseline = _db.GetSessionEpochBaseline(session.Id);
        string epochId;
        string promptCacheKey;
        string frozenBaselineText;
        var tempBaselineNeedsRefresh = isTemporarySession &&
            (epochBaseline?.FrozenBaselineText is null ||
             !epochBaseline.FrozenBaselineText.Contains("## 临时会话环境说明", StringComparison.Ordinal));
        if (!expertChanged &&
            !tempBaselineNeedsRefresh &&
            epochBaseline is not null &&
            !string.IsNullOrWhiteSpace(epochBaseline.ActiveEpochId) &&
            epochBaseline.FrozenBaselineText is not null)
        {
            epochId = epochBaseline.ActiveEpochId!;
            promptCacheKey = string.IsNullOrWhiteSpace(epochBaseline.PromptCacheKey)
                ? PromptAssembler.ComputePromptCacheKey(effectiveWorkspaceId, session.Id, epochId)
                : epochBaseline.PromptCacheKey!;
            frozenBaselineText = epochBaseline.FrozenBaselineText!;
        }
        else
        {
            epochId = $"ep_{Guid.NewGuid():N}"[..16];
            promptCacheKey = PromptAssembler.ComputePromptCacheKey(effectiveWorkspaceId, session.Id, epochId);
            var baseline = BuildFrozenBaselineForSession(
                requestSystemPrompt: request.SystemPrompt,
                effectiveWorkspaceId: effectiveWorkspaceId,
                workspaceRoot: workspaceRoot,
                effectiveExpertId: effectiveExpertId);
            var hasPriorCompaction = priorCheckpoint is not null && !string.IsNullOrWhiteSpace(priorCheckpoint.SummaryMarkdown);
            _db.SaveSessionEpochBaseline(
                session.Id,
                epochId,
                promptCacheKey,
                baseline.Sha256Hash,
                baseline.Text,
                upToMessageId: hasPriorCompaction ? priorCheckpoint!.UpToMessageId : null,
                parentEpochId: epochBaseline?.ActiveEpochId,
                triggerReason: expertChanged && epochBaseline?.ActiveEpochId is not null ? "expert_switch" : "epoch_init",
                mode: hasPriorCompaction ? priorCheckpoint!.Mode : "baseline",
                summaryMarkdown: hasPriorCompaction ? priorCheckpoint!.SummaryMarkdown : string.Empty,
                preservedStateJson: hasPriorCompaction ? priorCheckpoint!.PreservedStateJson : "{}");
            frozenBaselineText = baseline.Text;
        }

        // Collect active history (after latest role='system_checkpoint' if present) before inserting current turn messages
        var activeHistory = _db.GetActiveContextMessages(session.Id, out var checkpointMarker);
        _db.InsertMessage(session.Id, userMsg, epochId, status: "completed", estimatedTokens: ContextCompactor.EstimateTokensForText(request.Content));
        _db.InsertMessage(session.Id, assistantMsg, epochId, status: "streaming");

        var latestCheckpoint = _db.GetLatestCompactionCheckpoint(session.Id);
        CompactionAnchor? compactionAnchor = null;
        var historySource = activeHistory;
        if (latestCheckpoint is not null && !string.IsNullOrWhiteSpace(latestCheckpoint.SummaryMarkdown))
        {
            compactionAnchor = new CompactionAnchor(latestCheckpoint.SummaryMarkdown);
            if (!string.IsNullOrWhiteSpace(latestCheckpoint.UpToMessageId))
            {
                var boundaryIdx = -1;
                for (var i = 0; i < activeHistory.Count; i++)
                {
                    if (string.Equals(activeHistory[i].Id, latestCheckpoint.UpToMessageId, StringComparison.Ordinal))
                    {
                        boundaryIdx = i;
                        break;
                    }
                }
                if (boundaryIdx >= 0)
                {
                    historySource = activeHistory.Skip(boundaryIdx + 1).ToList();
                }
            }
        }

        var rawHistoryIds = historySource.Select(m => m.Id).ToList();
        var rawHistory = ConvertHistoryMessages(historySource);
        var currentUserCompletionMsg = BuildCurrentUserMessage(userMsg, request.Images);
        var assembled = PromptAssembler.Assemble(new PromptAssemblyInput(
            History: rawHistory,
            CurrentUserMessage: currentUserCompletionMsg,
            FrozenBaselineText: frozenBaselineText,
            CompactionAnchor: compactionAnchor,
            ContextReminder: null));
        var initialMessageIds = AlignMessageIdsWithRepairedHistory(
            rawHistory,
            rawHistoryIds,
            assembled.ZoneCAndDMessages,
            userMsg.Id,
            compactionAnchor is not null);

        var initialExtraReminders = new List<string>();
        if (checkpointMarker is not null && !string.IsNullOrWhiteSpace(checkpointMarker.Content))
        {
            initialExtraReminders.Add(checkpointMarker.Content);
        }

        var referencedSessionsReminder = BuildReferencedSessionsReminder(session.Id, request.Content);
        if (!string.IsNullOrWhiteSpace(referencedSessionsReminder))
        {
            initialExtraReminders.Add(referencedSessionsReminder);
        }

        var latestPlan = _db.GetLatestSessionPlan(session.Id);
        var activePlanSummary = latestPlan is not null && latestPlan.State is PlanStates.Executing or PlanStates.Verifying
            ? TaskGraphEngine.FormatZoneDSummary(latestPlan)
            : null;

        var conversation = assembled.ZoneCAndDMessages.ToList();
        var permissionMode = PermissionModes.Normalize(request.PermissionMode);
        _sessionPermissionModes[session.Id] = permissionMode;

        var cts = new CancellationTokenSource();
        var steeredQueue = new ConcurrentQueue<SteeredUserMessage>();
        var steerController = new SteerStepController();
        var task = RunTurnAsync(
            session.Id,
            turnId,
            assistantMsgId,
            request.ModelId,
            request.Content,
            isNewSession,
            conversation,
            initialMessageIds,
            initialExtraReminders,
            activePlanSummary,
            workspaceRoot,
            effectiveWorkspaceId,
            effectiveExpertId,
            permissionMode,
            effectiveWorkMode,
            frozenBaselineText,
            epochId,
            promptCacheKey,
            assembled.NonCurrentZoneCMessageCount,
            compactionAnchor,
            steeredQueue,
            steerController,
            cts);
        _lastTurnTasks[session.Id] = task;
        if (!task.IsCompleted)
        {
            _activeTurns[session.Id] = new ActiveTurn(turnId, cts, task, steeredQueue, steerController);
        }

        return new ChatSendAcceptedDto(session.Id, turnId, userMsg.Id, assistantMsgId);
    }

    public ChatSteerAcceptedDto SteerOrSend(ChatSteerRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Content))
        {
            throw new ArgumentException("Content is required.", nameof(request));
        }

        if (!string.IsNullOrWhiteSpace(request.SessionId) &&
            _activeTurns.TryGetValue(request.SessionId, out var active) &&
            !active.Task.IsCompleted &&
            !active.Cts.IsCancellationRequested)
        {
            var msgId = Guid.NewGuid().ToString("N");
            var userMsg = new ChatMessageDto(msgId, "user", request.Content, DateTimeOffset.UtcNow, request.ModelId, false);
            var completionMsg = BuildCurrentUserMessage(userMsg, request.Images);
            active.SteeredQueue.Enqueue(new SteeredUserMessage(msgId, completionMsg, request.Content, request.Images));
            active.StepController.RequestStepInterrupt();
            return new ChatSteerAcceptedDto(request.SessionId, active.TurnId, msgId, AssistantMessageId: null, InjectedIntoActiveTurn: true);
        }

        var accepted = StartSend(new ChatSendRequest(
            request.SessionId,
            request.ModelId,
            request.Content,
            request.SystemPrompt,
            request.PermissionMode,
            request.WorkspaceId,
            request.ExpertId,
            request.WorkMode,
            request.Images,
            request.Temporary));
        return new ChatSteerAcceptedDto(accepted.SessionId, accepted.TurnId, accepted.UserMessageId, accepted.AssistantMessageId, InjectedIntoActiveTurn: false);
    }

    public string SetSessionPermissionMode(string sessionId, string permissionMode)
    {
        var normalized = PermissionModes.Normalize(permissionMode);
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            _sessionPermissionModes[sessionId] = normalized;
        }
        return normalized;
    }

    public bool Abort(string sessionId, string? turnId = null)
    {
        if (!_activeTurns.TryGetValue(sessionId, out var active))
        {
            return false;
        }

        if (turnId is not null && !string.Equals(active.TurnId, turnId, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            active.Cts.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    internal Task? GetActiveTurnTask(string sessionId)
    {
        if (_activeTurns.TryGetValue(sessionId, out var active))
        {
            return active.Task;
        }
        return _lastTurnTasks.TryGetValue(sessionId, out var lastTask) ? lastTask : null;
    }

    private FrozenBaselineResult BuildFrozenBaselineForSession(
        string? requestSystemPrompt,
        string? effectiveWorkspaceId,
        string? workspaceRoot,
        string? effectiveExpertId)
    {
        var (expertPrompt, skillFilter, enabledMcps) = ResolveExpertBaselineWithMcps(effectiveExpertId, workspaceRoot);
        string skillsSummary;
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            using var scopedSkills = new SkillLoader(_skills.SkillsRoot, workspaceRoot);
            skillsSummary = scopedSkills.BuildSystemPromptSummary(skillFilter);
        }
        else if (!string.IsNullOrWhiteSpace(_skills.WorkspaceSkillsRoot))
        {
            // Temporary / workspace-less sessions must never inherit skills from a previously opened workspace.
            using var globalOnlySkills = new SkillLoader(_skills.SkillsRoot, workspaceRoot: null);
            skillsSummary = globalOnlySkills.BuildSystemPromptSummary(skillFilter);
        }
        else
        {
            skillsSummary = _skills.BuildSystemPromptSummary(skillFilter);
        }

        var workspaceRules = WorkspaceRuleLoader.FormatForZoneB(_ruleLoader.LoadBaselineRules(workspaceRoot));
        var basePromptResult = PromptAssembler.BuildFrozenBaseline(new FrozenBaselineInput(
            BasePrompt: string.IsNullOrWhiteSpace(requestSystemPrompt) ? null : requestSystemPrompt,
            ExpertSystemPrompt: expertPrompt,
            PrebuiltSkillsSummary: string.IsNullOrWhiteSpace(skillsSummary) ? null : skillsSummary,
            Memories: null,
            WorkspaceRules: workspaceRules.Count > 0 ? workspaceRules : null));

        var sections = new List<string>();
        if (!string.IsNullOrWhiteSpace(basePromptResult.Text))
        {
            sections.Add(basePromptResult.Text);
        }

        var isTemporaryBaseline = string.IsNullOrWhiteSpace(workspaceRoot);
        if (isTemporaryBaseline)
        {
            var desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var defaultOutDir = !string.IsNullOrWhiteSpace(desktopDir)
                ? Path.Combine(desktopDir, "WorkFunny输出")
                : Path.Combine(Path.GetTempPath(), "WorkFunnyOutputs");
            sections.Add(
                "## 临时会话环境说明\n" +
                "- 当前为「临时会话」（未绑定任何本地工作区目录），严禁引用、检索或编造其他本地项目的文档与记录；如果用户未给出具体内容素材，请先直接询问或按通用模板创作。\n" +
                $"- 你已原生内置 Office 办公套件工具（`office_write` 可直接生成 `.pptx` / `.docx` / `.xlsx`，`office_read` / `office_update_pptx` / `office_update_docx` / `office_update_excel` 支持读写与修改）。需要生成 PPT、Word 或 Excel 时，请直接调用 `office_write` 并传入**完整绝对路径**（若用户未指定路径，默认保存到 `{defaultOutDir}` 下，例如 `{Path.Combine(defaultOutDir, "工作汇报.pptx")}`），无需查找外部 `pptx` 技能或借用浏览器/Node 脚本。");
        }

        var frozenMemories = _memory.BuildFrozenMemoryIndex(
            effectiveWorkspaceId,
            globalOnly: isTemporaryBaseline);
        if (!string.IsNullOrWhiteSpace(frozenMemories))
        {
            sections.Add(frozenMemories);
        }

        var customAgents = _experts.ListCustomAgents(workspaceRoot);
        if (customAgents.Count > 0)
        {
            var agentLines = customAgents.Select(a =>
            {
                var scopeInfo = a.AllowedPaths is { Count: > 0 }
                    ? $" | allowedPaths=[{string.Join(", ", a.AllowedPaths)}]"
                    : string.Empty;
                var wsScope = !string.IsNullOrWhiteSpace(a.WorkspaceScope) ? $" | scope={a.WorkspaceScope}" : string.Empty;
                return $"- `{a.Id}` ({a.Name}, source={a.Source}{wsScope}{scopeInfo}): {a.Description}";
            });
            sections.Add("## Custom Subagents (`.workfunny/agents/*.json`)\nYou can delegate tasks to these configured subagents via `spawn_subagent(preset: \"<id>\", role: \"<id>\", task: \"...\")`:\n" + string.Join("\n", agentLines));
        }

        if (_mcp.ShouldUseDeferredMode(enabledMcps))
        {
            var mcpInventory = _mcp.BuildZoneBServerInventory(enabledMcps);
            if (!string.IsNullOrWhiteSpace(mcpInventory))
            {
                sections.Add(mcpInventory);
            }
        }

        var combinedText = string.Join("\n\n", sections);
        var hash = CanonicalJsonSerializer.ComputeSha256HexFromText(combinedText);
        return new FrozenBaselineResult(combinedText, hash);
    }

    private (string? ExpertSystemPrompt, IReadOnlyList<string>? SkillFilter, IReadOnlyList<string>? EnabledMcps) ResolveExpertBaselineWithMcps(string? expertId, string? workspaceRoot = null)
    {
        if (string.IsNullOrWhiteSpace(expertId))
        {
            return (null, null, null);
        }

        var customAgent = _experts.ResolveCustomAgent(expertId, workspaceRoot);
        if (customAgent is not null)
        {
            var filter = customAgent.EnabledSkills is { Count: > 0 } ? customAgent.EnabledSkills : null;
            var mcps = customAgent.EnabledMcps is { Count: > 0 } ? customAgent.EnabledMcps : null;
            return (ExpertManager.ComposeCustomAgentSystemPrompt(customAgent), filter, mcps);
        }

        var expert = _experts.GetExpert(expertId);
        if (expert is not null)
        {
            var filter = expert.EnabledSkills.Count > 0 ? expert.EnabledSkills : null;
            var mcps = expert.EnabledMcps.Count > 0 ? expert.EnabledMcps : null;
            return (expert.SystemPrompt, filter, mcps);
        }

        var seed = _experts.GetSeedExpert(expertId);
        if (seed is not null)
        {
            _experts.EnsureSeedSkillsInstalled(seed);
            return (ExpertManager.ComposeSeedSystemPrompt(seed), null, null);
        }
        return (null, null, null);
    }

    private (string? ExpertSystemPrompt, IReadOnlyList<string>? SkillFilter) ResolveExpertBaseline(string? expertId)
    {
        if (string.IsNullOrWhiteSpace(expertId))
        {
            return (null, null);
        }

        var expert = _experts.GetExpert(expertId);
        if (expert is not null)
        {
            var filter = expert.EnabledSkills.Count > 0 ? expert.EnabledSkills : null;
            return (expert.SystemPrompt, filter);
        }

        var seed = _experts.GetSeedExpert(expertId);
        if (seed is not null)
        {
            _experts.EnsureSeedSkillsInstalled(seed);
            return (ExpertManager.ComposeSeedSystemPrompt(seed), null);
        }
        return (null, null);
    }

    private string? ResolveWorkspaceRootForSession(ChatSessionDto session)
    {
        if (string.Equals(session.SessionKind, "temporary", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(session.WorkspaceId))
        {
            return null;
        }

        return ResolveWorkspaceRoot(session.WorkspaceId);
    }

    private string? ResolveWorkspaceRoot(string? workspaceId)
    {
        if (!string.IsNullOrWhiteSpace(workspaceId))
        {
            var ws = _db.GetWorkspace(workspaceId);
            if (ws is not null && Directory.Exists(ws.Path))
            {
                return ws.Path;
            }
        }

        return _watcher.CurrentWorkspacePath;
    }

    private static List<string> AlignMessageIdsWithRepairedHistory(
        IReadOnlyList<ChatCompletionMessage> rawHistory,
        IReadOnlyList<string> rawHistoryIds,
        IReadOnlyList<ChatCompletionMessage> assembledMessages,
        string currentUserMsgId,
        bool hasCompactionAnchor)
    {
        if (assembledMessages.Count == 0)
        {
            return [];
        }

        var aligned = new List<string>(assembledMessages.Count);
        var startIdx = 0;
        if (hasCompactionAnchor && assembledMessages.Count >= 2)
        {
            aligned.Add("cmp_anchor_user");
            aligned.Add("cmp_anchor_ack");
            startIdx = 2;
        }

        var rawCursor = 0;
        var historyEndExclusive = assembledMessages.Count - 1;
        for (var i = startIdx; i < historyEndExclusive; i++)
        {
            var assembledMsg = assembledMessages[i];
            var matchedId = $"repaired_{i}";
            for (var r = rawCursor; r < rawHistory.Count && r < rawHistoryIds.Count; r++)
            {
                var rawMsg = rawHistory[r];
                var roleMatches = string.Equals(rawMsg.Role, assembledMsg.Role, StringComparison.OrdinalIgnoreCase) ||
                                  (string.Equals(rawMsg.Role, "system", StringComparison.OrdinalIgnoreCase) &&
                                   string.Equals(assembledMsg.Role, "user", StringComparison.OrdinalIgnoreCase));
                var toolCallIdMatches = string.Equals(rawMsg.ToolCallId, assembledMsg.ToolCallId, StringComparison.Ordinal);
                var toolCallCountMatches = (rawMsg.ToolCalls?.Count ?? 0) == (assembledMsg.ToolCalls?.Count ?? 0);
                if (roleMatches && toolCallIdMatches && toolCallCountMatches)
                {
                    matchedId = rawHistoryIds[r];
                    rawCursor = r + 1;
                    break;
                }
            }
            aligned.Add(matchedId);
        }

        aligned.Add(currentUserMsgId);
        return aligned;
    }

    private static List<ChatCompletionMessage> ConvertHistoryMessages(IReadOnlyList<ChatMessageDto> history)
    {
        var list = new List<ChatCompletionMessage>(history.Count);
        foreach (var msg in history)
        {
            IReadOnlyList<ChatToolCallPayload>? toolCalls = null;
            if (!string.IsNullOrWhiteSpace(msg.ToolCallsJson))
            {
                try
                {
                    toolCalls = JsonSerializer.Deserialize<List<ChatToolCallPayload>>(msg.ToolCallsJson, RpcJsonOptions.Default);
                }
                catch
                {
                }
            }

            object? content = string.IsNullOrEmpty(msg.Content) && toolCalls is { Count: > 0 }
                ? null
                : msg.Content;
            list.Add(new ChatCompletionMessage(msg.Role, content, msg.ToolCallId, toolCalls));
        }

        return list;
    }

    private static ChatCompletionMessage BuildCurrentUserMessage(
        ChatMessageDto currentUserMsg,
        IReadOnlyList<ChatImageAttachmentDto>? images)
    {
        if (images is { Count: > 0 })
        {
            var parts = new List<object>(1 + images.Count)
            {
                new { type = "text", text = currentUserMsg.Content }
            };
            foreach (var img in images)
            {
                parts.Add(new { type = "image_url", image_url = new { url = img.DataUrl } });
            }
            return new ChatCompletionMessage("user", parts);
        }

        return new ChatCompletionMessage("user", currentUserMsg.Content);
    }

    private async Task RunTurnAsync(
        string sessionId,
        string turnId,
        string assistantMessageId,
        string modelId,
        string userPromptText,
        bool isNewSession,
        List<ChatCompletionMessage> conversation,
        IReadOnlyList<string> initialMessageIds,
        List<string> initialExtraReminders,
        string? activePlanSummary,
        string? workspaceRoot,
        string? workspaceId,
        string? expertId,
        string permissionMode,
        string workMode,
        string frozenBaselineText,
        string epochId,
        string promptCacheKey,
        int initialNonCurrentCount,
        CompactionAnchor? initialCompactionAnchor,
        ConcurrentQueue<SteeredUserMessage> steeredQueue,
        SteerStepController steerController,
        CancellationTokenSource cts)
    {
        var shouldRefreshBilling = false;

        try
        {
            await LoadWorkspaceHooksAsync(workspaceRoot, cts.Token).ConfigureAwait(false);
            var hookEngine = ResolveHookEngineForWorkspace(workspaceRoot);

            if (isNewSession)
            {
                var startRes = await hookEngine.ExecuteAsync(new HookContext
                {
                    SessionId = sessionId,
                    TurnId = turnId,
                    Event = HookEvent.SessionStart,
                    WorkspaceRoot = workspaceRoot ?? string.Empty,
                    PermissionMode = permissionMode,
                    WorkMode = workMode
                }, cts.Token).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(startRes.CombinedAdditionalContext))
                {
                    initialExtraReminders.Add(startRes.CombinedAdditionalContext);
                }
            }

            var promptHookRes = await hookEngine.ExecuteAsync(new HookContext
            {
                SessionId = sessionId,
                TurnId = turnId,
                Event = HookEvent.UserPromptSubmit,
                WorkspaceRoot = workspaceRoot ?? string.Empty,
                PermissionMode = permissionMode,
                WorkMode = workMode,
                UserPrompt = userPromptText
            }, cts.Token).ConfigureAwait(false);

            if (promptHookRes.IsBlocked)
            {
                var blockReason = promptHookRes.BlockReason ?? "Prompt blocked by UserPromptSubmit hook.";
                _db.UpdateMessageContent(assistantMessageId, blockReason);
                _db.UpdateMessageStatus(assistantMessageId, "error");
                Emit("chat.error", new ChatErrorEvent(sessionId, turnId, "HOOK_BLOCKED", blockReason));
                return;
            }

            if (!string.IsNullOrWhiteSpace(promptHookRes.CombinedAdditionalContext))
            {
                initialExtraReminders.Add(promptHookRes.CombinedAdditionalContext);
            }

            var turnSecurity = new TurnSecurityContext();
            _sessionReadPaths.ApplyToTurnContext(sessionId, turnSecurity);

            var agentLoop = CreateAgentLoopForWorkspace(workspaceRoot);
            var loopResult = await agentLoop.ExecuteAsync(
                sessionId,
                turnId,
                assistantMessageId,
                modelId,
                conversation,
                workspaceRoot,
                permissionMode,
                Emit,
                cts.Token,
                workMode: workMode,
                workspaceId: workspaceId,
                expertId: expertId,
                frozenBaselineText: frozenBaselineText,
                epochId: epochId,
                promptCacheKey: promptCacheKey,
                initialNonCurrentCount: initialNonCurrentCount,
                securityContext: turnSecurity,
                initialExtraReminders: initialExtraReminders.Count > 0 ? initialExtraReminders : null,
                initialMessageIds: initialMessageIds,
                activePlanSummaryOverride: activePlanSummary,
                initialCompactionAnchor: initialCompactionAnchor,
                permissionModeProvider: () => _sessionPermissionModes.TryGetValue(sessionId, out var live) ? live : permissionMode,
                isSessionToolAutoAllowed: (sid, tool) => _sessionAutoAllowedTools.TryGetValue(sid, out var set) && set.ContainsKey(tool),
                markSessionToolAutoAllowed: (sid, tool) =>
                {
                    var set = _sessionAutoAllowedTools.GetOrAdd(sid, _ => new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase));
                    set[tool] = 1;
                },
                drainSteeredMessages: () => DrainSteeredQueue(steeredQueue),
                hasPendingSteeredMessages: () => !steeredQueue.IsEmpty,
                registerSteerableStep: steerController.AttachStep).ConfigureAwait(false);

            if (string.Equals(loopResult.FinishReason, "stream_interrupted", StringComparison.Ordinal))
            {
                shouldRefreshBilling = true;
            }
            else
            {
                if (workMode == WorkModes.Plan && !loopResult.AwaitingPlanApproval)
                {
                    Emit("plan.ready", new PlanReadyEvent(
                        sessionId,
                        turnId,
                        loopResult.FinalContent,
                        loopResult.PlanSteps,
                        loopResult.PlanId,
                        loopResult.FinalTaskGraph));
                }

                if (string.Equals(loopResult.FinishReason, "credits_exhausted_local_summary", StringComparison.Ordinal))
                {
                    Emit("chat.creditsDegraded", new
                    {
                        sessionId,
                        turnId,
                        messageId = assistantMessageId,
                        finishReason = loopResult.FinishReason
                    });
                }

                var usageSummary = loopResult.UsageSummary;
                Emit("chat.done", new ChatDoneEvent(
                    sessionId,
                    turnId,
                    assistantMessageId,
                    loopResult.FinishReason ?? "stop",
                    loopResult.PromptTokens,
                    loopResult.CompletionTokens,
                    usageSummary?.CachedTokens,
                    usageSummary));
                shouldRefreshBilling = true;

                if (!string.Equals(loopResult.FinishReason, "aborted", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(loopResult.FinalContent))
                {
                    if (isNewSession)
                    {
                        var currentSession = _db.GetSession(sessionId);
                        var refinedTitle = SmartSessionTitleGenerator.Generate(userPromptText, loopResult.FinalContent);
                        if (currentSession is not null &&
                            !SmartSessionTitleGenerator.IsDefaultTitle(refinedTitle) &&
                            !string.Equals(currentSession.Title, refinedTitle, StringComparison.Ordinal) &&
                            (SmartSessionTitleGenerator.IsDefaultTitle(currentSession.Title) ||
                             SmartSessionTitleGenerator.IsVaguePrompt(SmartSessionTitleGenerator.CleanUserPrompt(userPromptText))))
                        {
                            _db.UpdateSessionMeta(sessionId, title: refinedTitle, modelId: currentSession.ModelId, workMode: currentSession.WorkMode);
                            Emit("chat.sessionRenamed", new { sessionId, title = refinedTitle });
                        }
                    }

                    // Option 1: Do NOT enqueue per-turn background LLM memory extraction after normal replies,
                    // so users never incur hidden extra LLM calls or credit charges. Durable memories are
                    // saved transparently via explicit main-model `save_memory` tool calls or manual UI management.
                    TriggerPeriodicDreamingConsolidation(workspaceId);
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (string.Equals(_db.GetMessageStatus(assistantMessageId), "streaming", StringComparison.Ordinal))
            {
                _db.UpdateMessageStatus(assistantMessageId, "aborted");
            }
            Emit("chat.done", new ChatDoneEvent(sessionId, turnId, assistantMessageId, "aborted"));
        }
        catch (CloudApiException ex)
        {
            if (string.Equals(_db.GetMessageStatus(assistantMessageId), "streaming", StringComparison.Ordinal))
            {
                _db.UpdateMessageStatus(assistantMessageId, "error");
            }
            Emit("chat.error", new ChatErrorEvent(sessionId, turnId, ex.ErrorCode, ex.Message));
            if (ex.StatusCode == HttpStatusCode.PaymentRequired ||
                string.Equals(ex.ErrorCode, "INSUFFICIENT_CREDITS", StringComparison.OrdinalIgnoreCase))
            {
                shouldRefreshBilling = true;
            }
        }
        catch (Exception ex)
        {
            if (string.Equals(_db.GetMessageStatus(assistantMessageId), "streaming", StringComparison.Ordinal))
            {
                _db.UpdateMessageStatus(assistantMessageId, "error");
            }
            Emit("chat.error", new ChatErrorEvent(sessionId, turnId, "CHAT_STREAM_FAILED", ex.Message));
        }
        finally
        {
            if (_activeTurns.TryGetValue(sessionId, out var current) && current.TurnId == turnId)
            {
                _activeTurns.TryRemove(sessionId, out _);
            }
            cts.Dispose();
        }

        if (shouldRefreshBilling)
        {
            await RefreshBillingSummarySafeAsync().ConfigureAwait(false);
        }
    }

    private async Task RefreshBillingSummarySafeAsync()
    {
        try
        {
            var summary = await _cloudApi.GetBillingSummaryAsync(CancellationToken.None).ConfigureAwait(false);
            Emit("billing.updated", summary);
        }
        catch
        {
            // Best-effort refresh; do not crash background turn.
        }
    }

    private async Task FireNotificationHookAsync(string sessionId, string turnId, string message)
    {
        try
        {
            await _hookEngine.ExecuteAsync(new HookContext
            {
                SessionId = sessionId,
                TurnId = turnId,
                Event = HookEvent.Notification,
                WorkspaceRoot = ActiveWorkspacePath ?? string.Empty,
                NotificationMessage = message
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Notification hook telemetry is best-effort.
        }
    }

    public void Emit(string eventName, object payload)
        => EventEmitted?.Invoke(RpcEvent.Create(eventName, payload));

    private static readonly System.Text.RegularExpressions.Regex ReferencedSessionTagRegex = new(
        @"\[参考历史会话:\s*([^\]]+)\]",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex ReferencedSessionIdSuffixRegex = new(
        @"\s*\(#([^)\s]+)\)\s*$",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    internal string? BuildReferencedSessionsReminder(string currentSessionId, string? userContent)
    {
        if (string.IsNullOrWhiteSpace(userContent))
        {
            return null;
        }

        var matches = ReferencedSessionTagRegex.Matches(userContent);
        if (matches.Count == 0)
        {
            return null;
        }

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var sections = new List<string>();
        IReadOnlyList<ChatSessionSummaryDto>? cachedList = null;

        foreach (System.Text.RegularExpressions.Match match in matches)
        {
            if (sections.Count >= 3)
            {
                break;
            }

            var rawRef = match.Groups[1].Value.Trim();
            if (string.IsNullOrEmpty(rawRef))
            {
                continue;
            }

            ChatSessionDto? targetSession = null;
            var idMatch = ReferencedSessionIdSuffixRegex.Match(rawRef);
            if (idMatch.Success)
            {
                var refId = idMatch.Groups[1].Value.Trim();
                if (!string.Equals(refId, currentSessionId, StringComparison.Ordinal))
                {
                    targetSession = _db.GetSession(refId);
                }
            }

            if (targetSession is null)
            {
                var titlePart = ReferencedSessionIdSuffixRegex.Replace(rawRef, string.Empty).Trim().TrimEnd('…', '.');
                cachedList ??= _db.ListSessions();
                var candidate = cachedList.FirstOrDefault(s =>
                    !string.Equals(s.Id, currentSessionId, StringComparison.Ordinal) &&
                    !string.IsNullOrWhiteSpace(s.Title) &&
                    (string.Equals(s.Title, titlePart, StringComparison.OrdinalIgnoreCase) ||
                     s.Title.StartsWith(titlePart, StringComparison.OrdinalIgnoreCase) ||
                     titlePart.StartsWith(s.Title, StringComparison.OrdinalIgnoreCase)));
                if (candidate is not null)
                {
                    targetSession = _db.GetSession(candidate.Id);
                }
            }

            if (targetSession is null || !seenIds.Add(targetSession.Id))
            {
                continue;
            }

            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"<referenced_session id=\"{targetSession.Id}\" title=\"{targetSession.Title}\" totalMessages=\"{targetSession.Messages.Count}\">");
            sb.AppendLine("以下是用户通过 @ 引用并授权参考的历史会话摘要，请结合这些上下文回答当前问题：");

            var cp = _db.GetLatestCompactionCheckpoint(targetSession.Id);
            if (cp is not null && !string.IsNullOrWhiteSpace(cp.SummaryMarkdown))
            {
                var cpSummary = cp.SummaryMarkdown.Trim();
                if (cpSummary.Length > 700)
                {
                    cpSummary = $"{cpSummary[..700]}…";
                }
                sb.AppendLine($"[压缩摘要]: {cpSummary}");
            }

            var recentMsgs = targetSession.Messages
                .Where(m => m.Role is "user" or "assistant" && !string.IsNullOrWhiteSpace(m.Content))
                .TakeLast(8)
                .ToList();
            if (recentMsgs.Count == 0)
            {
                sb.AppendLine("（该历史会话暂无消息内容。）");
            }
            else
            {
                const int maxSectionChars = 2400;
                foreach (var msg in recentMsgs)
                {
                    var roleLabel = msg.Role == "user" ? "用户" : "助手";
                    var body = msg.Content.Trim().ReplaceLineEndings(" ");
                    if (body.Length > 420)
                    {
                        body = $"{body[..420]}…";
                    }
                    var line = $"[{roleLabel}]: {body}";
                    if (sb.Length + line.Length > maxSectionChars)
                    {
                        sb.AppendLine("…（后续历史消息已截断）");
                        break;
                    }
                    sb.AppendLine(line);
                }
            }

            sb.Append("</referenced_session>");
            sections.Add(sb.ToString());
        }

        return sections.Count == 0 ? null : string.Join("\n\n", sections);
    }

    private static readonly JsonSerializerOptions MemoryExtractionJsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private async Task<IReadOnlyList<MemoryCandidateOp>> ExtractMemoryCandidatesAsync(
        MemoryExtractionJob job,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(job.UserMessage) && string.IsNullOrWhiteSpace(job.AssistantMessage))
        {
            return [];
        }

        try
        {
            var authSession = await _cloudApi.TokenStore.LoadSessionAsync(ct).ConfigureAwait(false);
            if (authSession is null || string.IsNullOrWhiteSpace(authSession.Token))
            {
                return [];
            }

            var selection = await _modelRouter.SelectModelAsync(ModelTiers.Fast, "fast", ct).ConfigureAwait(false);
            if (selection.UsedFallback || string.IsNullOrWhiteSpace(selection.ModelId))
            {
                return [];
            }

            var userSnippet = job.UserMessage.Length > 1500 ? job.UserMessage[..1500] : job.UserMessage;
            var assistantSnippet = job.AssistantMessage.Length > 2000 ? job.AssistantMessage[..2000] : job.AssistantMessage;
            var messages = new List<ChatCompletionMessage>
            {
                new("system",
                    "Extract durable non-secret user preferences, project facts, entity references, or feedback rules as a JSON array of " +
                    "{ \"op\": \"add\"|\"update\"|\"supersede\"|\"noop\", \"category\": \"user_profile\"|\"feedback_rule\"|\"project_spec\"|\"entity_reference\", " +
                    "\"subjectKey\": string, \"title\": string, \"content\": string, \"confidence\": number, \"scope\": \"workspace\"|\"global\" }. " +
                    "Never include secrets, tokens, passwords, or phone numbers. Output [] if nothing durable should be saved."),
                new("user", $"User: {userSnippet}\n\nAssistant: {assistantSnippet}")
            };

            var sb = new StringBuilder();
            var sw = Stopwatch.StartNew();
            int? memPromptTokens = null;
            int? memCompletionTokens = null;
            int? memCachedTokens = null;
            int? memCacheWriteTokens = null;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
            await foreach (var chunk in _cloudApi.StreamChatCompletionsAsync(
                selection.ModelId,
                messages,
                tools: null,
                options: new ChatRequestOptions(MaxTokens: 1024),
                timeoutCts.Token).ConfigureAwait(false))
            {
                if (!string.IsNullOrEmpty(chunk.DeltaText))
                {
                    sb.Append(chunk.DeltaText);
                }
                if (chunk.PromptTokens is not null)
                {
                    memPromptTokens = chunk.PromptTokens;
                }
                if (chunk.CompletionTokens is not null)
                {
                    memCompletionTokens = chunk.CompletionTokens;
                }
                var cacheRead = chunk.CacheReadTokens ?? chunk.CachedTokens;
                if (cacheRead is not null)
                {
                    memCachedTokens = cacheRead;
                }
                if (chunk.CacheWriteTokens is not null)
                {
                    memCacheWriteTokens = chunk.CacheWriteTokens;
                }
            }
            sw.Stop();

            if ((memPromptTokens ?? 0) > 0 || (memCompletionTokens ?? 0) > 0)
            {
                var pt = memPromptTokens ?? 0;
                var ctTokens = memCompletionTokens ?? 0;
                var cached = memCachedTokens ?? 0;
                var cacheWrite = memCacheWriteTokens ?? 0;
                var durationMs = Math.Max(1L, sw.ElapsedMilliseconds);
                var tokPerSec = ctTokens > 0 ? Math.Round(ctTokens / (durationMs / 1000.0), 2) : 0;
                var pricingProfile = await _cloudApi.GetModelPricingAsync(selection.ModelId, ct).ConfigureAwait(false);
                var pricingSpec = new ModelPricingSpec(
                    pricingProfile.InputCreditsPer1k,
                    pricingProfile.OutputCreditsPer1k,
                    pricingProfile.CreditMultiplier,
                    pricingProfile.CachedInputRate,
                    pricingProfile.CacheWriteRate,
                    RoundUpToInteger: pricingProfile.RoundUpToInteger);
                var memCredits = TurnBudgetTracker.ComputeStepCredits(pt, ctTokens, cached, pricingSpec, cacheWrite);
                var memUsageLog = new TurnUsageLogDto(
                    Guid.NewGuid().ToString("N"),
                    job.SessionId,
                    job.TurnId,
                    MessageId: null,
                    StepIndex: 0,
                    selection.ModelId,
                    pt,
                    ctTokens,
                    cached,
                    durationMs,
                    tokPerSec,
                    memCredits,
                    ["memory_extract"],
                    DateTimeOffset.UtcNow,
                    CacheWriteTokens: cacheWrite);
                _db.InsertTurnUsageLog(memUsageLog);
                Emit("chat.stepUsage", memUsageLog);
                await RefreshBillingSummarySafeAsync().ConfigureAwait(false);
            }

            var raw = sb.ToString().Trim();
            if (string.IsNullOrWhiteSpace(raw))
            {
                return [];
            }

            var start = raw.IndexOf('[');
            var end = raw.LastIndexOf(']');
            if (start < 0 || end <= start)
            {
                return [];
            }

            var jsonSlice = raw[start..(end + 1)];
            var parsed = JsonSerializer.Deserialize<List<MemoryCandidateOp>>(jsonSlice, MemoryExtractionJsonOptions);
            return parsed ?? (IReadOnlyList<MemoryCandidateOp>)[];
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return [];
        }
    }

    private void TriggerPeriodicDreamingConsolidation(string? workspaceId)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var nowTicks = DateTimeOffset.UtcNow.UtcTicks;
        var prevTicks = Volatile.Read(ref _lastDreamingRunUtcTicks);
        if (prevTicks != 0 && (nowTicks - prevTicks) < TimeSpan.FromHours(6).Ticks)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _dreamingRunning, 1, 0) != 0)
        {
            return;
        }

        Task.Run(async () =>
        {
            try
            {
                Volatile.Write(ref _lastDreamingRunUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
                await _memoryExtractionWorker.RunDreamingConsolidationAsync(workspaceId, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Dreaming consolidation runs best-effort without blocking turns.
            }
            finally
            {
                Interlocked.Exchange(ref _dreamingRunning, 0);
            }
        }).SafeFireAndForget("memory.dreaming", "dreaming_consolidation");
    }

    internal static readonly TimeSpan AsyncDisposeTimeout = TimeSpan.FromSeconds(1.5);

    internal static void WaitAsyncDispose(Task disposeTask, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(disposeTask);
        try
        {
            disposeTask.WaitAsync(timeout).GetAwaiter().GetResult();
        }
        catch (TimeoutException)
        {
        }
        catch (Exception)
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cloudApi.SessionInvalidated -= OnCloudSessionInvalidated;

        foreach (var active in _activeTurns.Values)
        {
            try
            {
                active.Cts.Cancel();
            }
            catch
            {
                // Best-effort cancellation during shutdown.
            }
        }

        _automations.Dispose();
        _backgroundProcesses.Dispose();
        _terminals.Dispose();
        LocalEgressProxy? proxyToDispose;
        lock (_sandboxGate)
        {
            proxyToDispose = _egressProxy;
            _egressProxy = null;
        }
        if (proxyToDispose is not null)
        {
            proxyToDispose.EgressBlocked -= HandleProxyEgressBlocked;
            proxyToDispose.Dispose();
        }
        _memoryExtractionWorker.Dispose();
        if (_ownsWatcher)
        {
            _watcher.Dispose();
        }

        if (_ownsSkills)
        {
            _skills.Dispose();
        }

        _voice.Dispose();
        _localEmbedding.Dispose();
        _webFetch.Dispose();
        _browser.Dispose();
        _askUserBroker.Dispose();
        _grantTokens.Dispose();
        _hookLoadLock.Dispose();
        _lspService.DiagnosticsFlushed -= HandleLspDiagnosticsFlushed;
        try
        {
            WaitAsyncDispose(_lspService.DisposeAsync().AsTask(), AsyncDisposeTimeout);
        }
        catch (TimeoutException)
        {
            // Ignore shutdown LSP cleanup errors.
        }
        catch
        {
            // Ignore shutdown LSP cleanup errors.
        }
        try
        {
            WaitAsyncDispose(_mcp.DisposeAsync().AsTask(), AsyncDisposeTimeout);
        }
        catch (TimeoutException)
        {
            // Ignore shutdown MCP cleanup errors.
        }
        catch
        {
            // Ignore shutdown MCP cleanup errors.
        }
        if (_ownsHttpClient)
        {
            _ownedModelHttpClient?.Dispose();
        }
        if (_ownsDatabase)
        {
            _db.Dispose();
        }
    }

    private void HandleLspDiagnosticsFlushed(PushDiagnosticsFlushEvent ev)
    {
        var items = new List<LspDiagnosticItemDto>(ev.Diagnostics.Count);
        foreach (var diag in ev.Diagnostics)
        {
            var range = LspCoordinateConverter.ToOneBased(diag.Range);
            string? code = null;
            if (diag.Code.HasValue && diag.Code.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                code = diag.Code.Value.ValueKind == JsonValueKind.String
                    ? diag.Code.Value.GetString()
                    : diag.Code.Value.GetRawText();
            }

            items.Add(new LspDiagnosticItemDto(
                StartLine: range.Start.Line,
                StartCharacter: range.Start.Column,
                EndLine: range.End.Line,
                EndCharacter: range.End.Column,
                Severity: (int)(diag.Severity ?? DiagnosticSeverity.Error),
                Message: diag.Message,
                Code: code,
                Source: diag.Source));
        }

        string path = ev.FilePathKey.Value;
        try
        {
            var rel = Path.GetRelativePath(ev.WorkspaceKey.Value, ev.FilePathKey.Value).Replace('\\', '/');
            if (!rel.StartsWith("..", StringComparison.Ordinal))
            {
                path = rel;
            }
        }
        catch
        {
            // Fall back to canonical path when cross-root.
        }

        var bufferDirty = _lspService.Ownership.TryGetSnapshot(ev.FilePathKey.Value, out var snap) && snap.EditorOpen;
        Emit("lsp.diagnostics", new LspDiagnosticsResult(
            Path: path,
            Freshness: "fresh",
            BufferDirty: bufferDirty,
            ResultId: null,
            Diagnostics: items,
            Summary: new LspDiagnosticsSummaryDto(
                ev.FileSummary.ErrorCount,
                ev.FileSummary.WarningCount,
                ev.FileSummary.InformationCount,
                ev.FileSummary.HintCount),
            Source: "lsp_push",
            WorkspacePath: ev.WorkspaceKey.Value));
    }

    private void OnCloudSessionInvalidated(string code, string message)
        => Emit("auth.sessionInvalidated", new { code, message });

    private static IReadOnlyList<SteeredUserMessage> DrainSteeredQueue(ConcurrentQueue<SteeredUserMessage> queue)
    {
        if (queue.IsEmpty)
        {
            return [];
        }

        var list = new List<SteeredUserMessage>();
        while (queue.TryDequeue(out var item))
        {
            list.Add(item);
        }
        return list;
    }

    private sealed record ActiveTurn(
        string TurnId,
        CancellationTokenSource Cts,
        Task Task,
        ConcurrentQueue<SteeredUserMessage> SteeredQueue,
        SteerStepController StepController);

    /// <summary>
    /// Coordinates step-level soft-interruption when a steered user message arrives during an in-flight LLM call.
    /// </summary>
    private sealed class SteerStepController
    {
        private readonly object _gate = new();
        private CancellationTokenSource? _activeStepCts;

        public IDisposable AttachStep(CancellationTokenSource stepCts)
        {
            lock (_gate)
            {
                _activeStepCts = stepCts;
            }
            return new DetachScope(this, stepCts);
        }

        public void RequestStepInterrupt()
        {
            CancellationTokenSource? target;
            lock (_gate)
            {
                target = _activeStepCts;
            }

            if (target is not null)
            {
                try
                {
                    target.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        private void Detach(CancellationTokenSource stepCts)
        {
            lock (_gate)
            {
                if (ReferenceEquals(_activeStepCts, stepCts))
                {
                    _activeStepCts = null;
                }
            }
        }

        private sealed class DetachScope(SteerStepController owner, CancellationTokenSource stepCts) : IDisposable
        {
            public void Dispose() => owner.Detach(stepCts);
        }
    }

    private sealed class DelegatingBrowserBridge : IBrowserBridge
    {
        private volatile IBrowserBridge? _inner;

        public void Attach(IBrowserBridge bridge) => _inner = bridge;

        private IBrowserBridge RequireInner()
            => _inner ?? throw new ToolExecutionException(
                ToolErrorCode.SCHEMA_VALIDATION,
                retryable: false,
                summary: "Companion WebView2 browser panel is not attached in this host environment.");

        public Task NavigateAsync(string url, string? waitUntil, CancellationToken ct)
            => RequireInner().NavigateAsync(url, waitUntil, ct);

        public Task<string> GetCurrentUrlAsync(CancellationToken ct)
            => RequireInner().GetCurrentUrlAsync(ct);

        public Task<string> GetPageTitleAsync(CancellationToken ct)
            => RequireInner().GetPageTitleAsync(ct);

        public Task<string> GetRawAccessibilityTreeJsonAsync(CancellationToken ct)
            => RequireInner().GetRawAccessibilityTreeJsonAsync(ct);

        public Task ActByBackendNodeIdAsync(int backendDomNodeId, string action, string? value, CancellationToken ct)
            => RequireInner().ActByBackendNodeIdAsync(backendDomNodeId, action, value, ct);

        public Task<string> ExtractContentAsync(string mode, string? selector, CancellationToken ct)
            => RequireInner().ExtractContentAsync(mode, selector, ct);

        public Task<byte[]> CaptureScreenshotPngAsync(bool fullPage, CancellationToken ct)
            => RequireInner().CaptureScreenshotPngAsync(fullPage, ct);

        public Task FocusBrowserPaneAsync(string reason, string instructions, CancellationToken ct)
            => RequireInner().FocusBrowserPaneAsync(reason, instructions, ct);
    }
}
