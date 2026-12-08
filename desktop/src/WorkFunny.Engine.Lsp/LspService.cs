using System.Buffers;
using System.Collections;
using System.Text.Json;
using WorkFunny.Engine.Lsp.Protocol;
using WorkFunny.Platform.Abstractions;

namespace WorkFunny.Engine.Lsp;

public sealed class LspWorkspaceUntrustedException : UnauthorizedAccessException
{
    public LspWorkspaceUntrustedException(string canonicalWorkspaceRoot)
        : base($"Refused to start LSP server in untrusted workspace '{canonicalWorkspaceRoot}'.")
    {
        CanonicalWorkspaceRoot = canonicalWorkspaceRoot;
    }

    public string CanonicalWorkspaceRoot { get; }
}

public enum DiagnosticFreshness
{
    Fresh = 0,
    Stale = 1,
    Unknown = 2
}

public sealed record DiagnosticsSummary(
    int ErrorCount,
    int WarningCount,
    int InformationCount,
    int HintCount)
{
    public static DiagnosticsSummary Empty { get; } = new(0, 0, 0, 0);

    public static DiagnosticsSummary FromDiagnostics(IEnumerable<Diagnostic> diagnostics)
    {
        var errors = 0;
        var warnings = 0;
        var infos = 0;
        var hints = 0;

        foreach (var diag in diagnostics)
        {
            switch (diag.Severity)
            {
                case DiagnosticSeverity.Error:
                case null:
                    errors++;
                    break;
                case DiagnosticSeverity.Warning:
                    warnings++;
                    break;
                case DiagnosticSeverity.Information:
                    infos++;
                    break;
                case DiagnosticSeverity.Hint:
                    hints++;
                    break;
            }
        }

        return new DiagnosticsSummary(errors, warnings, infos, hints);
    }
}

public sealed record PullDiagnosticsResult(
    DiagnosticFreshness Freshness,
    bool BufferDirty,
    string? ResultId,
    IReadOnlyList<Diagnostic> Diagnostics,
    DiagnosticsSummary Summary);

public sealed record PushDiagnosticsFlushEvent(
    PathKey WorkspaceKey,
    PathKey FilePathKey,
    string Uri,
    int? DocumentVersion,
    IReadOnlyList<Diagnostic> Diagnostics,
    DiagnosticsSummary FileSummary,
    DiagnosticsSummary WorkspaceSummary);

public sealed record PlannedTextDocumentEdit(
    string CanonicalPath,
    int? Version,
    IReadOnlyList<TextEdit> Edits);

public sealed record PlannedResourceOperation(
    string Kind,
    string CanonicalSourcePath,
    string? CanonicalDestinationPath = null);

public sealed record WorkspaceEditPlan(
    bool IsValid,
    string? RejectedReason,
    string? RejectedUri,
    IReadOnlyList<PlannedTextDocumentEdit> TextEdits,
    IReadOnlyList<PlannedResourceOperation> ResourceOperations)
{
    public static WorkspaceEditPlan Reject(string uri, string reason) => new(
        IsValid: false,
        RejectedReason: reason,
        RejectedUri: uri,
        TextEdits: [],
        ResourceOperations: []);
}

public sealed record LspServiceOptions
{
    public int MaxActiveServers { get; init; } = 4;
    public TimeSpan DiagnosticsDebounceInterval { get; init; } = TimeSpan.FromMilliseconds(150);
    public string? LocalAppDataOverride { get; init; }
    public TimeSpan InitializeTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan WriteTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public int WriterChannelCapacity { get; init; } = 256;
    public long JobMemoryLimitBytes { get; init; } = 0;
    public int JobActiveProcessLimit { get; init; } = 16;
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}

/// <summary>
/// Coordinates workspace-scoped LSP servers with global LRU eviction, point-of-use workspace trust gating,
/// <c>%LOCALAPPDATA%\WorkFunny\lsp-tmp</c> temp isolation, restricted server options, pull-diagnostics freshness,
/// debounced push-diagnostics coalescing, and fail-closed <see cref="WorkspaceEdit"/> path validation.
/// </summary>
public sealed class LspService : IAsyncDisposable
{
    private readonly IProcessSupervisor _processSupervisor;
    private readonly IWorkspaceTrustChecker _workspaceTrustChecker;
    private readonly IPathSafetyChecker _pathSafetyChecker;
    private readonly IEnvScrubber _envScrubber;
    private readonly LspServerRegistry _serverRegistry;
    private readonly LspServiceOptions _options;
    private readonly LspDocumentOwnershipCoordinator _ownershipCoordinator;

    private readonly Lock _poolLock = new();
    private readonly Dictionary<PoolKey, PoolEntry> _pool = new();
    private readonly LinkedList<PoolKey> _lruOrder = new();
    private readonly Dictionary<PoolKey, Task<LspClientSession>> _inFlightStarts = new();
    private long _workspaceEpoch;
    private CancellationTokenSource _inFlightEpochCts = new();

    private readonly Lock _diagLock = new();
    private readonly Dictionary<PathKey, PendingDiagnosticsState> _pendingDiagnostics = new();
    private readonly Dictionary<PathKey, StoredFileDiagnostics> _publishedDiagnostics = new();

    private int _disposed;

    public LspService(
        IProcessSupervisor processSupervisor,
        IWorkspaceTrustChecker workspaceTrustChecker,
        IPathSafetyChecker pathSafetyChecker,
        IEnvScrubber envScrubber,
        LspServerRegistry serverRegistry,
        LspServiceOptions? options = null,
        LspDocumentOwnershipCoordinator? ownershipCoordinator = null)
    {
        _processSupervisor = processSupervisor ?? throw new ArgumentNullException(nameof(processSupervisor));
        _workspaceTrustChecker = workspaceTrustChecker ?? throw new ArgumentNullException(nameof(workspaceTrustChecker));
        _pathSafetyChecker = pathSafetyChecker ?? throw new ArgumentNullException(nameof(pathSafetyChecker));
        _envScrubber = envScrubber ?? throw new ArgumentNullException(nameof(envScrubber));
        _serverRegistry = serverRegistry ?? throw new ArgumentNullException(nameof(serverRegistry));
        _options = options ?? new LspServiceOptions();
        _ownershipCoordinator = ownershipCoordinator ?? new LspDocumentOwnershipCoordinator();

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_options.MaxActiveServers, 0);
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.DiagnosticsDebounceInterval, TimeSpan.Zero);
    }

    public LspDocumentOwnershipCoordinator Ownership => _ownershipCoordinator;

    public int ActiveServerCount
    {
        get
        {
            lock (_poolLock)
            {
                return _pool.Count;
            }
        }
    }

    public event Action<PushDiagnosticsFlushEvent>? DiagnosticsFlushed;

    public async Task<LspClientSession> StartServerAsync(
        string workspaceRoot,
        string serverNameOrLanguageId,
        Func<LspServerDescriptor, CancellationToken, Task<Stream>>? downloadFetcher = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverNameOrLanguageId);
        ct.ThrowIfCancellationRequested();

        var canonicalWorkspace = PathKey.Normalize(workspaceRoot);
        var workspaceKey = PathKey.From(canonicalWorkspace);

        // Point-of-use workspace trust gate BEFORE resolving/spawning any LSP server binary.
        if (!_workspaceTrustChecker.IsTrusted(canonicalWorkspace))
        {
            throw new LspWorkspaceUntrustedException(canonicalWorkspace);
        }

        long entryEpoch;
        lock (_poolLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            entryEpoch = _workspaceEpoch;
        }

        var resolved = await _serverRegistry
            .ResolveAsync(serverNameOrLanguageId, downloadFetcher, ct)
            .ConfigureAwait(false);

        var poolKey = new PoolKey(workspaceKey, resolved.ServerName);

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            LspClientSession? existingReady = null;
            Task<LspClientSession>? inFlightTask = null;
            TaskCompletionSource<LspClientSession>? leaderTcs = null;
            long startEpoch = 0;
            CancellationToken epochToken = default;

            lock (_poolLock)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

                if (_pool.TryGetValue(poolKey, out var existing) &&
                    existing.Session.State is LspSessionState.Ready or LspSessionState.Initializing)
                {
                    TouchLruLocked(existing);
                    existingReady = existing.Session;
                }
                else if (_inFlightStarts.TryGetValue(poolKey, out var activeStart))
                {
                    inFlightTask = activeStart;
                }
                else if (_workspaceEpoch != entryEpoch)
                {
                    throw new OperationCanceledException(
                        $"Workspace epoch changed while resolving LSP server '{resolved.ServerName}' for '{canonicalWorkspace}'.");
                }
                else
                {
                    startEpoch = _workspaceEpoch;
                    epochToken = _inFlightEpochCts.Token;
                    leaderTcs = new TaskCompletionSource<LspClientSession>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _inFlightStarts[poolKey] = leaderTcs.Task;
                }
            }

            if (existingReady is not null)
            {
                return existingReady;
            }

            if (inFlightTask is not null)
            {
                try
                {
                    return await inFlightTask.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }
            }

            var startTask = ExecuteSingleFlightStartAsync(
                canonicalWorkspace,
                workspaceKey,
                resolved,
                poolKey,
                startEpoch,
                epochToken,
                leaderTcs!);

            try
            {
                return await startTask.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
        }
    }

    private async Task<LspClientSession> ExecuteSingleFlightStartAsync(
        string canonicalWorkspace,
        PathKey workspaceKey,
        LspServerResolutionResult resolved,
        PoolKey poolKey,
        long startEpoch,
        CancellationToken epochToken,
        TaskCompletionSource<LspClientSession> leaderTcs)
    {
        LspClientSession? session = null;
        try
        {
            var scrubbedEnv = BuildServerEnvironment(canonicalWorkspace);
            var restrictedInitOptions = BuildRestrictedInitializationOptions(resolved.ServerName);

            var launchSpec = new ProcessLaunchSpec
            {
                FileName = resolved.ExecutablePath,
                Arguments = resolved.Arguments,
                WorkingDirectory = canonicalWorkspace,
                FullEnvironment = scrubbedEnv,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                ResolveCmdShim = true,
                LimitOptions = JobObjectLimitOptions.ForLspServer(
                    _options.JobMemoryLimitBytes,
                    _options.JobActiveProcessLimit)
            };

            session = new LspClientSession(
                _processSupervisor,
                new LspClientSessionOptions
                {
                    ServerName = resolved.ServerName,
                    LaunchSpec = launchSpec,
                    WorkspaceRoot = canonicalWorkspace,
                    InitializationOptions = restrictedInitOptions,
                    InitializeTimeout = _options.InitializeTimeout,
                    ShutdownTimeout = _options.ShutdownTimeout,
                    WriteTimeout = _options.WriteTimeout,
                    WriterChannelCapacity = _options.WriterChannelCapacity,
                    TimeProvider = _options.TimeProvider
                });

            session.DiagnosticsPublished += payload => OnSessionDiagnosticsPublished(workspaceKey, payload);

            await session.InitializeAsync(epochToken).ConfigureAwait(false);

            var isDisposed = false;
            var isEpochStale = false;
            var isUntrusted = false;
            var evictedSessions = new List<LspClientSession>();

            lock (_poolLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    isDisposed = true;
                }
                else if (_workspaceEpoch != startEpoch)
                {
                    isEpochStale = true;
                }
                else if (!_workspaceTrustChecker.IsTrusted(canonicalWorkspace))
                {
                    isUntrusted = true;
                }
                else
                {
                    if (_pool.TryGetValue(poolKey, out var previous))
                    {
                        _lruOrder.Remove(previous.LruNode);
                        _pool.Remove(poolKey);
                        evictedSessions.Add(previous.Session);
                    }

                    while (_pool.Count >= _options.MaxActiveServers && _lruOrder.Last is { } oldestNode)
                    {
                        var oldestKey = oldestNode.Value;
                        _lruOrder.RemoveLast();
                        if (_pool.Remove(oldestKey, out var evicted))
                        {
                            evictedSessions.Add(evicted.Session);
                        }
                    }

                    var node = _lruOrder.AddFirst(poolKey);
                    _pool[poolKey] = new PoolEntry(poolKey, session, node);
                }

                RemoveInFlightStartLocked(poolKey, leaderTcs.Task);
            }

            if (isDisposed)
            {
                await session.DisposeAsync().ConfigureAwait(false);
                throw new ObjectDisposedException(nameof(LspService));
            }

            if (isEpochStale)
            {
                await SafeShutdownAndDisposeAsync(session).ConfigureAwait(false);
                throw new OperationCanceledException(
                    $"LSP server '{resolved.ServerName}' startup aborted because workspace '{canonicalWorkspace}' switched or was evicted.");
            }

            if (isUntrusted)
            {
                await session.DisposeAsync().ConfigureAwait(false);
                throw new LspWorkspaceUntrustedException(canonicalWorkspace);
            }

            foreach (var evicted in evictedSessions)
            {
                await SafeShutdownAndDisposeAsync(evicted).ConfigureAwait(false);
            }

            leaderTcs.TrySetResult(session);
            return session;
        }
        catch (Exception ex)
        {
            if (session is not null)
            {
                var shouldDispose = true;
                lock (_poolLock)
                {
                    if (_pool.TryGetValue(poolKey, out var pooled) && ReferenceEquals(pooled.Session, session))
                    {
                        shouldDispose = false;
                    }
                }

                if (shouldDispose)
                {
                    try
                    {
                        await session.DisposeAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }
            }

            Exception mappedEx = ex;
            if (Volatile.Read(ref _disposed) != 0 && ex is not ObjectDisposedException)
            {
                mappedEx = new ObjectDisposedException(nameof(LspService), ex);
            }
            else if (ex is OperationCanceledException && ex.GetType() != typeof(OperationCanceledException))
            {
                mappedEx = new OperationCanceledException(ex.Message, ex);
            }

            leaderTcs.TrySetException(mappedEx);
            if (ReferenceEquals(mappedEx, ex))
            {
                throw;
            }
            throw mappedEx;
        }
        finally
        {
            lock (_poolLock)
            {
                RemoveInFlightStartLocked(poolKey, leaderTcs.Task);
            }
        }
    }

    private void RemoveInFlightStartLocked(PoolKey poolKey, Task<LspClientSession> expectedTask)
    {
        if (_inFlightStarts.TryGetValue(poolKey, out var current) && ReferenceEquals(current, expectedTask))
        {
            _inFlightStarts.Remove(poolKey);
        }
    }

    public bool TryGetActiveSession(string workspaceRoot, string serverNameOrLanguageId, out LspClientSession session)
    {
        if (!PathKey.TryNormalize(workspaceRoot, out var normalized))
        {
            session = default!;
            return false;
        }

        var workspaceKey = PathKey.From(normalized);
        var serverName = _serverRegistry.TryGetDescriptor(serverNameOrLanguageId, out var desc)
            ? desc.Name
            : serverNameOrLanguageId;

        var poolKey = new PoolKey(workspaceKey, serverName);
        lock (_poolLock)
        {
            if (_pool.TryGetValue(poolKey, out var entry))
            {
                TouchLruLocked(entry);
                session = entry.Session;
                return true;
            }
        }

        session = default!;
        return false;
    }

    /// <summary>
    /// Evicts and closes all LSP servers belonging to workspaces other than <paramref name="newWorkspaceRoot"/>
    /// (or all servers when <paramref name="newWorkspaceRoot"/> is null/whitespace).
    /// </summary>
    public async Task SwitchWorkspaceAsync(string? newWorkspaceRoot, CancellationToken ct = default)
    {
        PathKey? targetWorkspace = null;
        if (!string.IsNullOrWhiteSpace(newWorkspaceRoot) &&
            PathKey.TryNormalize(newWorkspaceRoot, out var normalized))
        {
            targetWorkspace = PathKey.From(normalized);
        }

        var toEvict = new List<LspClientSession>();
        CancellationTokenSource ctsToCancel;
        lock (_poolLock)
        {
            _workspaceEpoch++;
            ctsToCancel = _inFlightEpochCts;
            _inFlightEpochCts = new CancellationTokenSource();

            var keysToRemove = new List<PoolKey>();
            foreach (var kv in _pool)
            {
                if (!targetWorkspace.HasValue || kv.Key.WorkspaceKey != targetWorkspace.Value)
                {
                    keysToRemove.Add(kv.Key);
                }
            }

            foreach (var key in keysToRemove)
            {
                if (_pool.Remove(key, out var entry))
                {
                    _lruOrder.Remove(entry.LruNode);
                    toEvict.Add(entry.Session);
                }
            }
        }

        try
        {
            ctsToCancel.Cancel();
        }
        catch
        {
        }
        ctsToCancel.Dispose();

        ClearDiagnosticsNotMatchingWorkspace(targetWorkspace);
        _ownershipCoordinator.EvictOtherWorkspaces(targetWorkspace);

        foreach (var session in toEvict)
        {
            ct.ThrowIfCancellationRequested();
            await SafeShutdownAndDisposeAsync(session).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Evicts and closes all LSP servers and pending/published diagnostics belonging to
    /// <paramref name="workspaceRoot"/>.
    /// </summary>
    public async Task EvictWorkspaceAsync(string workspaceRoot, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) ||
            !PathKey.TryNormalize(workspaceRoot, out var normalized))
        {
            return;
        }

        var targetWorkspace = PathKey.From(normalized);
        var toEvict = new List<LspClientSession>();
        CancellationTokenSource ctsToCancel;
        lock (_poolLock)
        {
            _workspaceEpoch++;
            ctsToCancel = _inFlightEpochCts;
            _inFlightEpochCts = new CancellationTokenSource();

            var keysToRemove = new List<PoolKey>();
            foreach (var kv in _pool)
            {
                if (kv.Key.WorkspaceKey == targetWorkspace)
                {
                    keysToRemove.Add(kv.Key);
                }
            }

            foreach (var key in keysToRemove)
            {
                if (_pool.Remove(key, out var entry))
                {
                    _lruOrder.Remove(entry.LruNode);
                    toEvict.Add(entry.Session);
                }
            }
        }

        try
        {
            ctsToCancel.Cancel();
        }
        catch
        {
        }
        ctsToCancel.Dispose();

        ClearDiagnosticsForWorkspace(targetWorkspace);
        _ownershipCoordinator.EvictWorkspace(targetWorkspace);

        foreach (var session in toEvict)
        {
            ct.ThrowIfCancellationRequested();
            await SafeShutdownAndDisposeAsync(session).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Builds a scrubbed environment for an LSP child process, forcing <c>TEMP</c>/<c>TMP</c>/<c>TMPDIR</c>
    /// into <c>%LOCALAPPDATA%\WorkFunny\lsp-tmp</c> (never <c>&lt;ws&gt;/.workfunny/tmp</c>) and setting
    /// restricted toolchain defaults such as <c>GOTOOLCHAIN=local</c>.
    /// </summary>
    public Dictionary<string, string?> BuildServerEnvironment(
        string workspaceRoot,
        IReadOnlyDictionary<string, string?>? baseEnvironment = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);

        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (baseEnvironment is not null)
        {
            foreach (var kv in baseEnvironment)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key))
                {
                    env[kv.Key] = kv.Value;
                }
            }
        }
        else
        {
            foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                if (entry.Key is string key && !string.IsNullOrWhiteSpace(key))
                {
                    env[key] = entry.Value as string;
                }
            }
        }

        _envScrubber.ScrubEnvironment(
            env,
            new EnvScrubOptions(
                WorkspaceRoot: workspaceRoot,
                IsLspProcess: true,
                LocalAppDataOverride: _options.LocalAppDataOverride));

        var lspTempDir = _envScrubber.ResolveLspTempDirectory(_options.LocalAppDataOverride);
        Directory.CreateDirectory(lspTempDir);

        env["TEMP"] = lspTempDir;
        env["TMP"] = lspTempDir;
        env["TMPDIR"] = lspTempDir;
        env["GOTOOLCHAIN"] = "local";

        return env;
    }

    public static JsonElement? BuildRestrictedInitializationOptions(
        string serverName,
        JsonElement? baseOptions = null)
    {
        if (string.IsNullOrWhiteSpace(serverName))
        {
            return baseOptions;
        }

        if (serverName.Contains("rust-analyzer", StringComparison.OrdinalIgnoreCase))
        {
            var writerBuffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(writerBuffer))
            {
                writer.WriteStartObject();
                writer.WriteStartObject("cargo");
                writer.WriteStartObject("buildScripts");
                writer.WriteBoolean("enable", false);
                writer.WriteEndObject();
                writer.WriteEndObject();
                writer.WriteStartObject("procMacro");
                writer.WriteBoolean("enable", false);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            using var doc = JsonDocument.Parse(writerBuffer.WrittenMemory);
            return doc.RootElement.Clone();
        }

        if (serverName.Contains("typescript", StringComparison.OrdinalIgnoreCase) ||
            serverName.Contains("tsserver", StringComparison.OrdinalIgnoreCase) ||
            serverName.Contains("vtsls", StringComparison.OrdinalIgnoreCase))
        {
            var writerBuffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(writerBuffer))
            {
                writer.WriteStartObject();
                writer.WriteStartObject("tsserver");
                writer.WriteBoolean("useWorkspaceTsdk", false);
                writer.WriteEndObject();
                writer.WriteStartObject("preferences");
                writer.WriteBoolean("includePackageJsonAutoImports", false);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            using var doc = JsonDocument.Parse(writerBuffer.WrittenMemory);
            return doc.RootElement.Clone();
        }

        return baseOptions;
    }

    public async Task<PullDiagnosticsResult> QueryPullDiagnosticsAsync(
        LspClientSession session,
        string filePath,
        int expectedDocVersion,
        string? previousResultId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var normalizedPath = PathKey.Normalize(filePath);
        var bufferDirtyBefore = false;
        if (_ownershipCoordinator.TryGetSnapshot(normalizedPath, out var beforeSnap))
        {
            bufferDirtyBefore = beforeSnap.EditorOpen;
            if (beforeSnap.Version > expectedDocVersion)
            {
                return new PullDiagnosticsResult(
                    DiagnosticFreshness.Stale,
                    bufferDirtyBefore,
                    null,
                    [],
                    DiagnosticsSummary.Empty);
            }
        }

        var report = await session.SendRequestAsync(
            "textDocument/diagnostic",
            new DocumentDiagnosticParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = LspUri.FromPath(normalizedPath) },
                PreviousResultId = previousResultId
            },
            LspJsonSerializerContext.Default.DocumentDiagnosticParams,
            LspJsonSerializerContext.Default.DocumentDiagnosticReport,
            ct).ConfigureAwait(false);

        var bufferDirtyAfter = bufferDirtyBefore;
        if (_ownershipCoordinator.TryGetSnapshot(normalizedPath, out var afterSnap))
        {
            bufferDirtyAfter = afterSnap.EditorOpen;
            if (afterSnap.Version > expectedDocVersion)
            {
                // Discard stale diagnostics produced for an older document version.
                return new PullDiagnosticsResult(
                    DiagnosticFreshness.Stale,
                    bufferDirtyAfter,
                    report?.ResultId,
                    [],
                    DiagnosticsSummary.Empty);
            }
        }

        var items = report?.Items ?? [];
        var summary = DiagnosticsSummary.FromDiagnostics(items);
        return new PullDiagnosticsResult(
            DiagnosticFreshness.Fresh,
            bufferDirtyAfter,
            report?.ResultId,
            items,
            summary);
    }

    /// <summary>
    /// Feeds a push-diagnostics notification into the per-<see cref="PathKey"/> debouncer.
    /// Typically wired automatically from active sessions, and also callable directly in tests.
    /// </summary>
    public void IngestPushDiagnostics(string workspaceRoot, PublishDiagnosticsParams payload)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentNullException.ThrowIfNull(payload);
        OnSessionDiagnosticsPublished(PathKey.From(workspaceRoot), payload);
    }

    public DiagnosticsSummary GetWorkspaceDiagnosticsSummary(string workspaceRoot)
    {
        if (!PathKey.TryNormalize(workspaceRoot, out var normalized))
        {
            return DiagnosticsSummary.Empty;
        }

        var wsKey = PathKey.From(normalized);
        lock (_diagLock)
        {
            return ComputeWorkspaceSummaryLocked(wsKey);
        }
    }

    public IReadOnlyList<Diagnostic> GetFileDiagnostics(string filePath)
    {
        if (!PathKey.TryNormalize(filePath, out var normalized))
        {
            return [];
        }

        var fileKey = PathKey.From(normalized);
        lock (_diagLock)
        {
            return _publishedDiagnostics.TryGetValue(fileKey, out var stored)
                ? stored.Diagnostics
                : [];
        }
    }

    /// <summary>
    /// Decodes all URIs in <paramref name="edit"/> using <see cref="LspUri.TryToLocalPath(string?, bool, out string)"/>
    /// (with <c>allowUnc: false</c>) and validates every target path with
    /// <see cref="IPathSafetyChecker.CheckPath(string, string?, bool)"/> (<c>allowWrite: true</c>).
    /// Rejects the entire edit if any URI is non-<c>file:</c>, UNC, symlink/L0-forbidden, or escapes the workspace.
    /// </summary>
    public WorkspaceEditPlan ValidateAndPlanWorkspaceEdit(WorkspaceEdit edit, string workspaceRoot)
    {
        ArgumentNullException.ThrowIfNull(edit);
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !PathKey.TryNormalize(workspaceRoot, out var canonicalWorkspace))
        {
            return WorkspaceEditPlan.Reject(string.Empty, "Invalid workspace root.");
        }

        var plannedEdits = new List<PlannedTextDocumentEdit>();
        var plannedResourceOps = new List<PlannedResourceOperation>();

        if (edit.Changes is not null)
        {
            foreach (var kv in edit.Changes)
            {
                if (!TryValidateTargetUri(kv.Key, canonicalWorkspace, out var canonicalPath, out var errorReason))
                {
                    return WorkspaceEditPlan.Reject(kv.Key, errorReason!);
                }

                plannedEdits.Add(new PlannedTextDocumentEdit(canonicalPath, Version: null, kv.Value));
            }
        }

        if (edit.DocumentChanges is not null)
        {
            foreach (var change in edit.DocumentChanges)
            {
                if (change.TextDocumentEdit is { } textEdit)
                {
                    var uri = textEdit.TextDocument.Uri;
                    if (!TryValidateTargetUri(uri, canonicalWorkspace, out var canonicalPath, out var errorReason))
                    {
                        return WorkspaceEditPlan.Reject(uri, errorReason!);
                    }

                    plannedEdits.Add(new PlannedTextDocumentEdit(
                        canonicalPath,
                        textEdit.TextDocument.Version,
                        textEdit.Edits));
                }
                else if (change.CreateFile is { } createOp)
                {
                    if (!TryValidateTargetUri(createOp.Uri, canonicalWorkspace, out var canonicalPath, out var errorReason))
                    {
                        return WorkspaceEditPlan.Reject(createOp.Uri, errorReason!);
                    }

                    plannedResourceOps.Add(new PlannedResourceOperation("create", canonicalPath));
                }
                else if (change.RenameFile is { } renameOp)
                {
                    if (!TryValidateTargetUri(renameOp.OldUri, canonicalWorkspace, out var oldPath, out var oldErr))
                    {
                        return WorkspaceEditPlan.Reject(renameOp.OldUri, oldErr!);
                    }

                    if (!TryValidateTargetUri(renameOp.NewUri, canonicalWorkspace, out var newPath, out var newErr))
                    {
                        return WorkspaceEditPlan.Reject(renameOp.NewUri, newErr!);
                    }

                    plannedResourceOps.Add(new PlannedResourceOperation("rename", oldPath, newPath));
                }
                else if (change.DeleteFile is { } deleteOp)
                {
                    if (!TryValidateTargetUri(deleteOp.Uri, canonicalWorkspace, out var canonicalPath, out var errorReason))
                    {
                        return WorkspaceEditPlan.Reject(deleteOp.Uri, errorReason!);
                    }

                    plannedResourceOps.Add(new PlannedResourceOperation("delete", canonicalPath));
                }
            }
        }

        return new WorkspaceEditPlan(
            IsValid: true,
            RejectedReason: null,
            RejectedUri: null,
            TextEdits: plannedEdits,
            ResourceOperations: plannedResourceOps);
    }

    private bool TryValidateTargetUri(
        string? uri,
        string canonicalWorkspace,
        out string canonicalPath,
        out string? reason)
    {
        canonicalPath = string.Empty;
        if (!LspUri.TryToLocalPath(uri, allowUnc: false, out var localPath))
        {
            reason = $"Rejected unsafe or unsupported LSP URI '{uri}'.";
            return false;
        }

        var check = _pathSafetyChecker.CheckPath(localPath, canonicalWorkspace, allowWrite: true);
        if (!check.IsAllowed ||
            check.IsForbidden ||
            check.IsSymlinkOrJunction ||
            !_pathSafetyChecker.IsInsideWorkspace(check.CanonicalPath, canonicalWorkspace))
        {
            reason = check.Reason ?? $"Path '{localPath}' failed workspace safety policy.";
            return false;
        }

        canonicalPath = check.CanonicalPath;
        reason = null;
        return true;
    }

    private void OnSessionDiagnosticsPublished(PathKey workspaceKey, PublishDiagnosticsParams payload)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (!LspUri.TryToLocalPath(payload.Uri, allowUnc: false, out var localPath))
        {
            return;
        }

        var fileKey = PathKey.From(localPath);
        if (_ownershipCoordinator.TryGetSnapshot(localPath, out var snapshot) &&
            payload.Version.HasValue &&
            payload.Version.Value < snapshot.Version)
        {
            // Drop stale push diagnostics for older document version.
            return;
        }

        if (_options.DiagnosticsDebounceInterval <= TimeSpan.Zero)
        {
            FlushPendingDiagnostics(workspaceKey, fileKey, payload);
            return;
        }

        CancellationToken token;
        long sequence;
        lock (_diagLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (_pendingDiagnostics.TryGetValue(fileKey, out var existing))
            {
                existing.TimerCts.Cancel();
                existing.TimerCts.Dispose();
                sequence = existing.Sequence + 1;
            }
            else
            {
                sequence = 1;
            }

            var cts = new CancellationTokenSource();
            token = cts.Token;
            _pendingDiagnostics[fileKey] = new PendingDiagnosticsState(workspaceKey, payload, cts, sequence);
        }

        _ = DebounceAndFlushAsync(fileKey, sequence, token);
    }

    private async Task DebounceAndFlushAsync(PathKey fileKey, long sequence, CancellationToken token)
    {
        try
        {
            await Task.Delay(_options.DiagnosticsDebounceInterval, _options.TimeProvider, token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        PendingDiagnosticsState? ready = null;
        lock (_diagLock)
        {
            if (_pendingDiagnostics.TryGetValue(fileKey, out var current) && current.Sequence == sequence)
            {
                _pendingDiagnostics.Remove(fileKey);
                ready = current;
            }
        }

        if (ready is not null)
        {
            ready.TimerCts.Dispose();
            FlushPendingDiagnostics(ready.WorkspaceKey, fileKey, ready.Payload);
        }
    }

    private void FlushPendingDiagnostics(PathKey workspaceKey, PathKey fileKey, PublishDiagnosticsParams payload)
    {
        var fileSummary = DiagnosticsSummary.FromDiagnostics(payload.Diagnostics);
        DiagnosticsSummary workspaceSummary;

        lock (_diagLock)
        {
            _publishedDiagnostics[fileKey] = new StoredFileDiagnostics(
                workspaceKey,
                payload.Uri,
                payload.Version,
                payload.Diagnostics,
                fileSummary);

            workspaceSummary = ComputeWorkspaceSummaryLocked(workspaceKey);
        }

        DiagnosticsFlushed?.Invoke(new PushDiagnosticsFlushEvent(
            workspaceKey,
            fileKey,
            payload.Uri,
            payload.Version,
            payload.Diagnostics,
            fileSummary,
            workspaceSummary));
    }

    private DiagnosticsSummary ComputeWorkspaceSummaryLocked(PathKey workspaceKey)
    {
        var errors = 0;
        var warnings = 0;
        var infos = 0;
        var hints = 0;

        foreach (var stored in _publishedDiagnostics.Values)
        {
            if (stored.WorkspaceKey != workspaceKey)
            {
                continue;
            }

            errors += stored.Summary.ErrorCount;
            warnings += stored.Summary.WarningCount;
            infos += stored.Summary.InformationCount;
            hints += stored.Summary.HintCount;
        }

        return new DiagnosticsSummary(errors, warnings, infos, hints);
    }

    private void ClearDiagnosticsNotMatchingWorkspace(PathKey? keepWorkspace)
        => ClearDiagnosticsCore(keepWorkspace, removeMatching: false);

    private void ClearDiagnosticsForWorkspace(PathKey targetWorkspace)
        => ClearDiagnosticsCore(targetWorkspace, removeMatching: true);

    private void ClearDiagnosticsCore(PathKey? workspaceKey, bool removeMatching)
    {
        lock (_diagLock)
        {
            var pendingToRemove = new List<PathKey>();
            foreach (var kv in _pendingDiagnostics)
            {
                var shouldRemove = removeMatching
                    ? workspaceKey.HasValue && kv.Value.WorkspaceKey == workspaceKey.Value
                    : !workspaceKey.HasValue || kv.Value.WorkspaceKey != workspaceKey.Value;
                if (shouldRemove)
                {
                    kv.Value.TimerCts.Cancel();
                    kv.Value.TimerCts.Dispose();
                    pendingToRemove.Add(kv.Key);
                }
            }

            foreach (var key in pendingToRemove)
            {
                _pendingDiagnostics.Remove(key);
            }

            var publishedToRemove = new List<PathKey>();
            foreach (var kv in _publishedDiagnostics)
            {
                var shouldRemove = removeMatching
                    ? workspaceKey.HasValue && kv.Value.WorkspaceKey == workspaceKey.Value
                    : !workspaceKey.HasValue || kv.Value.WorkspaceKey != workspaceKey.Value;
                if (shouldRemove)
                {
                    publishedToRemove.Add(kv.Key);
                }
            }

            foreach (var key in publishedToRemove)
            {
                _publishedDiagnostics.Remove(key);
            }
        }
    }

    private void TouchLruLocked(PoolEntry entry)
    {
        _lruOrder.Remove(entry.LruNode);
        _lruOrder.AddFirst(entry.LruNode);
    }

    private static async Task SafeShutdownAndDisposeAsync(LspClientSession session)
    {
        try
        {
            await session.ShutdownAsync().ConfigureAwait(false);
        }
        catch
        {
        }

        try
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await SwitchWorkspaceAsync(null).ConfigureAwait(false);
    }

    private readonly record struct PoolKey(PathKey WorkspaceKey, string ServerName) : IEquatable<PoolKey>
    {
        public bool Equals(PoolKey other)
            => WorkspaceKey.Equals(other.WorkspaceKey) &&
               string.Equals(ServerName, other.ServerName, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode()
            => HashCode.Combine(WorkspaceKey, StringComparer.OrdinalIgnoreCase.GetHashCode(ServerName));
    }

    private sealed class PoolEntry(PoolKey key, LspClientSession session, LinkedListNode<PoolKey> lruNode)
    {
        public PoolKey Key { get; } = key;
        public LspClientSession Session { get; } = session;
        public LinkedListNode<PoolKey> LruNode { get; } = lruNode;
    }

    private sealed class PendingDiagnosticsState(
        PathKey workspaceKey,
        PublishDiagnosticsParams payload,
        CancellationTokenSource timerCts,
        long sequence)
    {
        public PathKey WorkspaceKey { get; } = workspaceKey;
        public PublishDiagnosticsParams Payload { get; } = payload;
        public CancellationTokenSource TimerCts { get; } = timerCts;
        public long Sequence { get; } = sequence;
    }

    private sealed record StoredFileDiagnostics(
        PathKey WorkspaceKey,
        string Uri,
        int? Version,
        IReadOnlyList<Diagnostic> Diagnostics,
        DiagnosticsSummary Summary);
}
