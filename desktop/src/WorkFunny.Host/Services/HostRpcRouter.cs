using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Diagnostics;
using WorkFunny.Engine.Rpc;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Host.Services;

/// <summary>
/// Centralizes Host-level RPC routing, capability registry enforcement, native elevation confirmation,
/// external URL validation, single-use blob upload ticket issuance, and L0 path guards before delegating
/// Engine RPCs to <see cref="RpcDispatcher"/>.
/// </summary>
public sealed class HostRpcRouter
{
    private readonly record struct InFlightKey(string ConnectionId, string RequestId);

    private readonly DpapiTokenStore _tokenStore;
    private readonly SseChatService _chatService;
    private readonly RpcDispatcher _rpcDispatcher;
    private readonly UiUpdateService _uiUpdateService;
    private readonly AppUpdateService _appUpdateService;
    private readonly VoiceCaptureService _voiceCaptureService;
    private readonly IRpcElevationConfirmService _elevationConfirm;
    private readonly SafePathResolver _pathResolver;
    private readonly LocalDiagnosticLogger _logger;
    private readonly Func<string, Task>? _windowControlHandler;
    private readonly Func<string, Task>? _applyUiRootMappingHandler;
    private readonly Func<string?, Task<string?>>? _selectWorkspaceFolderHandler;
    private readonly Func<RpcRequest, RpcResponse>? _createUploadTicketHandler;
    private readonly Func<CancellationToken, Task<ScreenCaptureResult?>>? _captureScreenHandler;
    private readonly ClipboardReaderService _clipboardReader;
    private readonly Action? _quickAskHideHandler;
    private readonly Action<string?>? _quickAskOpenInMainHandler;
    private readonly ShellContextMenuService _contextMenuService;
    private readonly Action<ProcessStartInfo> _processStarter;
    private readonly ConcurrentDictionary<InFlightKey, CancellationTokenSource> _inFlightRequests = new();

    public event Action<string>? ThemeChanged;

    public HostRpcRouter(
        DpapiTokenStore tokenStore,
        SseChatService chatService,
        RpcDispatcher rpcDispatcher,
        UiUpdateService uiUpdateService,
        AppUpdateService appUpdateService,
        VoiceCaptureService voiceCaptureService,
        IRpcElevationConfirmService? elevationConfirm = null,
        Func<string, Task>? windowControlHandler = null,
        Func<string, Task>? applyUiRootMappingHandler = null,
        Func<string?, Task<string?>>? selectWorkspaceFolderHandler = null,
        SafePathResolver? pathResolver = null,
        LocalDiagnosticLogger? logger = null,
        Action<ProcessStartInfo>? processStarter = null,
        Func<RpcRequest, RpcResponse>? createUploadTicketHandler = null)
        : this(
            tokenStore,
            chatService,
            rpcDispatcher,
            uiUpdateService,
            appUpdateService,
            voiceCaptureService,
            elevationConfirm,
            windowControlHandler,
            applyUiRootMappingHandler,
            selectWorkspaceFolderHandler,
            pathResolver,
            logger,
            processStarter,
            createUploadTicketHandler,
            captureScreenHandler: null)
    {
    }

    public HostRpcRouter(
        DpapiTokenStore tokenStore,
        SseChatService chatService,
        RpcDispatcher rpcDispatcher,
        UiUpdateService uiUpdateService,
        AppUpdateService appUpdateService,
        VoiceCaptureService voiceCaptureService,
        IRpcElevationConfirmService? elevationConfirm,
        Func<string, Task>? windowControlHandler,
        Func<string, Task>? applyUiRootMappingHandler,
        Func<string?, Task<string?>>? selectWorkspaceFolderHandler,
        SafePathResolver? pathResolver,
        LocalDiagnosticLogger? logger,
        Action<ProcessStartInfo>? processStarter,
        Func<RpcRequest, RpcResponse>? createUploadTicketHandler,
        Func<CancellationToken, Task<ScreenCaptureResult?>>? captureScreenHandler)
        : this(
            tokenStore,
            chatService,
            rpcDispatcher,
            uiUpdateService,
            appUpdateService,
            voiceCaptureService,
            elevationConfirm,
            windowControlHandler,
            applyUiRootMappingHandler,
            selectWorkspaceFolderHandler,
            pathResolver,
            logger,
            processStarter,
            createUploadTicketHandler,
            captureScreenHandler,
            clipboardReader: null,
            quickAskHideHandler: null,
            quickAskOpenInMainHandler: null)
    {
    }

    public HostRpcRouter(
        DpapiTokenStore tokenStore,
        SseChatService chatService,
        RpcDispatcher rpcDispatcher,
        UiUpdateService uiUpdateService,
        AppUpdateService appUpdateService,
        VoiceCaptureService voiceCaptureService,
        IRpcElevationConfirmService? elevationConfirm,
        Func<string, Task>? windowControlHandler,
        Func<string, Task>? applyUiRootMappingHandler,
        Func<string?, Task<string?>>? selectWorkspaceFolderHandler,
        SafePathResolver? pathResolver,
        LocalDiagnosticLogger? logger,
        Action<ProcessStartInfo>? processStarter,
        Func<RpcRequest, RpcResponse>? createUploadTicketHandler,
        Func<CancellationToken, Task<ScreenCaptureResult?>>? captureScreenHandler,
        ClipboardReaderService? clipboardReader,
        Action? quickAskHideHandler = null,
        Action<string?>? quickAskOpenInMainHandler = null,
        ShellContextMenuService? contextMenuService = null)
    {
        _tokenStore = tokenStore ?? throw new ArgumentNullException(nameof(tokenStore));
        _chatService = chatService ?? throw new ArgumentNullException(nameof(chatService));
        _rpcDispatcher = rpcDispatcher ?? throw new ArgumentNullException(nameof(rpcDispatcher));
        _uiUpdateService = uiUpdateService ?? throw new ArgumentNullException(nameof(uiUpdateService));
        _appUpdateService = appUpdateService ?? throw new ArgumentNullException(nameof(appUpdateService));
        _voiceCaptureService = voiceCaptureService ?? throw new ArgumentNullException(nameof(voiceCaptureService));
        _elevationConfirm = elevationConfirm ?? FailClosedElevationConfirmService.Instance;
        _windowControlHandler = windowControlHandler;
        _applyUiRootMappingHandler = applyUiRootMappingHandler;
        _selectWorkspaceFolderHandler = selectWorkspaceFolderHandler;
        _pathResolver = pathResolver ?? new SafePathResolver();
        _logger = logger ?? LocalDiagnosticLogger.Default;
        _processStarter = processStarter ?? (psi => Process.Start(psi));
        _createUploadTicketHandler = createUploadTicketHandler;
        _captureScreenHandler = captureScreenHandler;
        _clipboardReader = clipboardReader ?? new ClipboardReaderService();
        _quickAskHideHandler = quickAskHideHandler;
        _quickAskOpenInMainHandler = quickAskOpenInMainHandler;
        _contextMenuService = contextMenuService ?? new ShellContextMenuService();
    }

    public bool TryCancelRequest(string requestId, string connectionId)
    {
        if (string.IsNullOrWhiteSpace(requestId) || string.IsNullOrWhiteSpace(connectionId))
        {
            return false;
        }

        var cancelledHost = false;
        if (_inFlightRequests.TryGetValue(new InFlightKey(connectionId, requestId), out var entryCts))
        {
            try
            {
                entryCts.Cancel();
                cancelledHost = true;
            }
            catch (ObjectDisposedException)
            {
            }
        }

        var cancelledEngine = _rpcDispatcher.TryCancelRequest(requestId, connectionId);
        return cancelledHost || cancelledEngine;
    }

    public Task<RpcResponse> RouteAsync(
        RpcRequest request,
        RpcExecutionContext? executionContext = null,
        CancellationToken ct = default)
        => RouteAsync(request, executionContext, ct, additionalFilePaths: null);

    public async Task<RpcResponse> RouteAsync(
        RpcRequest request,
        RpcExecutionContext? executionContext,
        CancellationToken ct,
        IReadOnlyList<string>? additionalFilePaths)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.Id) || string.IsNullOrWhiteSpace(request.Method))
        {
            return RpcResponse.Fail(
                request.Id ?? string.Empty,
                "INVALID_REQUEST",
                "Request id and method are required.");
        }

        if (executionContext is null)
        {
            _logger.Warn("host.security", $"Blocked RPC call '{request.Method}' without explicit RpcExecutionContext.");
            return RpcResponse.Fail(
                request.Id,
                "PERMISSION_DENIED",
                "Explicit RpcExecutionContext is required.");
        }

        var ctx = executionContext;
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var requestCt = linkedCts.Token;
        var inFlightKey = new InFlightKey(ctx.ConnectionId, request.Id);
        _inFlightRequests[inFlightKey] = linkedCts;

        try
        {
            string? currentApiBaseUrl = null;
            if (string.Equals(request.Method, "app.saveSettings", StringComparison.Ordinal))
            {
                currentApiBaseUrl = (await _tokenStore.LoadSettingsAsync(requestCt).ConfigureAwait(false)).ApiBaseUrl;
            }

            var accessEval = RpcCapabilityRegistry.EvaluateAccess(ctx, request.Method, request.Params, currentApiBaseUrl);
            if (!accessEval.IsRegistered)
            {
                _logger.Warn("host.rpc", accessEval.DenialReason ?? $"Unknown RPC method '{request.Method}'.", new { request.Method, ctx.TrustLevel });
                return RpcResponse.Fail(request.Id, "METHOD_NOT_FOUND", accessEval.DenialReason ?? $"Unknown RPC method '{request.Method}'.");
            }

            if (!accessEval.IsTrustLevelAllowed)
            {
                _logger.Warn("host.rpc", accessEval.DenialReason ?? $"Permission denied for '{request.Method}'.", new { request.Method, ctx.TrustLevel });
                return RpcResponse.Fail(request.Id, "PERMISSION_DENIED", accessEval.DenialReason ?? $"RPC method '{request.Method}' is not allowed for trust level '{ctx.TrustLevel}'.");
            }

            var effectiveCtx = ctx;
            if (accessEval.RequiresNativeConfirmation && !ctx.NativeConfirmed)
            {
                var confirmed = await _elevationConfirm.ConfirmAsync(
                    new RpcElevationRequest(
                        request.Method,
                        ctx.ConnectionId,
                        ctx.TrustLevel,
                        accessEval.Descriptor!.CapabilityClass,
                        accessEval.Descriptor.Description,
                        request.Params),
                    requestCt).ConfigureAwait(false);

                if (!confirmed)
                {
                    _logger.Warn("host.rpc", $"Native confirmation declined for '{request.Method}'.", new { request.Method, ctx.ConnectionId, ctx.TrustLevel });
                    return RpcResponse.Fail(request.Id, "ELEVATION_DECLINED", $"Native confirmation is required and was declined for '{request.Method}'.");
                }

                effectiveCtx = ctx with { NativeConfirmed = true };
            }

            if (string.Equals(request.Method, "app.windowControl", StringComparison.Ordinal))
            {
                return await HandleWindowControlAsync(request).ConfigureAwait(false);
            }

            if (string.Equals(request.Method, "app.heartbeat", StringComparison.Ordinal))
            {
                // Only MainWebView participates in the 5-second first-screen rollback watchdog.
                if (effectiveCtx.TrustLevel == RpcTrustLevel.MainWebView)
                {
                    _uiUpdateService.NotifyHeartbeat();
                }

                return RpcResponse.Success(request.Id, new
                {
                    ok = true,
                    counted = effectiveCtx.TrustLevel == RpcTrustLevel.MainWebView
                });
            }

            if (string.Equals(request.Method, "app.applyUiUpdate", StringComparison.Ordinal))
            {
                return await HandleApplyUiUpdateAsync(request).ConfigureAwait(false);
            }

            if (string.Equals(request.Method, "app.checkUpdate", StringComparison.Ordinal))
            {
                var settings = await _tokenStore.LoadSettingsAsync(requestCt).ConfigureAwait(false);
                var found = await _appUpdateService.CheckForUpdateAsync(
                    AppUpdateService.ResolveLatestYmlUrl(settings.ApiBaseUrl),
                    requestCt).ConfigureAwait(false);
                return RpcResponse.Success(request.Id, new { currentVersion = _appUpdateService.CurrentVersion, update = found });
            }

            if (string.Equals(request.Method, "app.downloadUpdate", StringComparison.Ordinal))
            {
                var autoInstall = GetOptionalBooleanParam(request.Params, "autoInstall", defaultValue: false);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _appUpdateService.DownloadLatestAndInstallAsync(autoInstall, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // App shutting down
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[HostRpcRouter] App update download failed: {ex.Message}");
                        _logger.Error("host.update", "App update download failed", ex);
                    }
                }, ct);

                return RpcResponse.Success(request.Id, new { started = true });
            }

            if (string.Equals(request.Method, "app.installUpdate", StringComparison.Ordinal))
            {
                _appUpdateService.LaunchInstallerAndExit();
                return RpcResponse.Success(request.Id, new { launching = true });
            }

            if (string.Equals(request.Method, "app.openLogsDir", StringComparison.Ordinal))
            {
                return HandleOpenLogsDir(request);
            }

            if (string.Equals(request.Method, "app.revealDiagnosticExport", StringComparison.Ordinal))
            {
                return HandleRevealDiagnosticExport(request);
            }

            if (string.Equals(request.Method, "fs.revealWorkspace", StringComparison.Ordinal))
            {
                return HandleRevealWorkspace(request);
            }

            if (string.Equals(request.Method, "app.openExternal", StringComparison.Ordinal))
            {
                return HandleOpenExternal(request);
            }

            if (string.Equals(request.Method, "voice.status", StringComparison.Ordinal))
            {
                return RpcResponse.Success(request.Id, _voiceCaptureService.GetStatus());
            }

            if (string.Equals(request.Method, "voice.ensureModel", StringComparison.Ordinal))
            {
                var settings = await _tokenStore.LoadSettingsAsync(requestCt).ConfigureAwait(false);
                var status = await _voiceCaptureService.EnsureModelAsync(settings.ApiBaseUrl, requestCt).ConfigureAwait(false);
                return RpcResponse.Success(request.Id, status);
            }

            if (string.Equals(request.Method, "voice.start", StringComparison.Ordinal))
            {
                var autoSend = GetOptionalBooleanParam(request.Params, "autoSend", defaultValue: false);
                var settings = await _tokenStore.LoadSettingsAsync(requestCt).ConfigureAwait(false);
                var status = await _voiceCaptureService.StartAsync(autoSend, settings.ApiBaseUrl, requestCt).ConfigureAwait(false);
                return RpcResponse.Success(request.Id, status);
            }

            if (string.Equals(request.Method, "voice.stop", StringComparison.Ordinal))
            {
                var status = _voiceCaptureService.Stop();
                return RpcResponse.Success(request.Id, status);
            }

            if (string.Equals(request.Method, "fs.selectWorkspace", StringComparison.Ordinal))
            {
                return await HandleSelectWorkspaceAsync(request, requestCt).ConfigureAwait(false);
            }

            if (string.Equals(request.Method, "fs.openInExplorer", StringComparison.Ordinal))
            {
                return HandleOpenInExplorer(request, effectiveCtx);
            }

            if (string.Equals(request.Method, "host.capture", StringComparison.Ordinal))
            {
                return await HandleCaptureAsync(request, effectiveCtx, requestCt).ConfigureAwait(false);
            }

            if (string.Equals(request.Method, "host.issueDragDropGrants", StringComparison.Ordinal))
            {
                return HandleIssueDragDropGrants(request, effectiveCtx, additionalFilePaths);
            }

            if (string.Equals(request.Method, "host.contextMenuStatus", StringComparison.Ordinal))
            {
                return RpcResponse.Success(request.Id, BuildContextMenuStatusPayload());
            }

            if (string.Equals(request.Method, "host.setContextMenu", StringComparison.Ordinal))
            {
                return HandleSetContextMenu(request);
            }

            if (string.Equals(request.Method, "quickAsk.readClipboard", StringComparison.Ordinal))
            {
                var enabled = GetOptionalBooleanParam(request.Params, "enabled", defaultValue: false);
                var result = await _clipboardReader.ReadOnDemandAsync(enabled, requestCt).ConfigureAwait(false);
                return RpcResponse.Success(request.Id, new
                {
                    allowed = result.Allowed,
                    text = result.Text,
                    blockedReason = result.BlockedReason
                });
            }

            if (string.Equals(request.Method, "quickAsk.hide", StringComparison.Ordinal))
            {
                _quickAskHideHandler?.Invoke();
                return RpcResponse.Success(request.Id, new { hidden = true });
            }

            if (string.Equals(request.Method, "quickAsk.openInMain", StringComparison.Ordinal))
            {
                var sessionId = GetOptionalStringParam(request.Params, "sessionId");
                _quickAskOpenInMainHandler?.Invoke(sessionId);
                return RpcResponse.Success(request.Id, new { activated = true, sessionId });
            }

            if (string.Equals(request.Method, "bridge.createUploadTicket", StringComparison.Ordinal))
            {
                if (_createUploadTicketHandler is null)
                {
                    return RpcResponse.Fail(
                        request.Id,
                        "INVALID_STATE",
                        "Blob upload ticket handler is not configured.");
                }

                return _createUploadTicketHandler(request);
            }

            var effectiveRequest = request;
            if (effectiveCtx.TrustLevel == RpcTrustLevel.QuickAskWebView &&
                string.Equals(request.Method, "chat.send", StringComparison.Ordinal))
            {
                effectiveRequest = ClampQuickAskChatSendRequest(request);
            }

            var engineResponse = await _rpcDispatcher.DispatchAsync(effectiveRequest, effectiveCtx, requestCt).ConfigureAwait(false);
            if (string.Equals(request.Method, "app.saveSettings", StringComparison.Ordinal) &&
                engineResponse.Ok &&
                engineResponse.Data is WorkFunny.Contracts.Dto.AppSettings savedSettings)
            {
                ThemeChanged?.Invoke(savedSettings.Theme);
            }

            return engineResponse;
        }
        catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
        {
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            return RpcResponse.Fail(request.Id, "CANCELLED", "Request was cancelled.");
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.Warn("host.rpc", $"{request.Method} permission denied: {ex.Message}", new { request.Method, request.Id });
            return RpcResponse.Fail(request.Id, "PERMISSION_DENIED", ex.Message);
        }
        catch (ArgumentException ex)
        {
            _logger.Warn("host.rpc", $"{request.Method} invalid params: {ex.Message}", new { request.Method, request.Id });
            return RpcResponse.Fail(request.Id, "INVALID_PARAMS", ex.Message);
        }
        catch (JsonException ex)
        {
            _logger.Warn("host.rpc", $"{request.Method} invalid JSON params: {ex.Message}", new { request.Method, request.Id });
            return RpcResponse.Fail(request.Id, "INVALID_PARAMS", ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            _logger.Warn("host.rpc", $"{request.Method} invalid state: {ex.Message}", new { request.Method, request.Id });
            return RpcResponse.Fail(request.Id, "INVALID_STATE", ex.Message);
        }
        catch (Exception ex)
        {
            _logger.Error("host.rpc", $"Unhandled host RPC error for {request.Method}", ex);
            return RpcResponse.Fail(request.Id, "INTERNAL_ERROR", ex.Message);
        }
        finally
        {
            _inFlightRequests.TryRemove(new KeyValuePair<InFlightKey, CancellationTokenSource>(inFlightKey, linkedCts));
        }
    }

    private async Task<RpcResponse> HandleWindowControlAsync(RpcRequest request)
    {
        var action = GetOptionalStringParam(request.Params, "action") ?? string.Empty;
        if (_windowControlHandler is null)
        {
            return RpcResponse.Fail(request.Id, "INVALID_STATE", "Window control handler is not configured.");
        }

        await _windowControlHandler(action).ConfigureAwait(false);
        return RpcResponse.Success(request.Id, new { action });
    }

    private async Task<RpcResponse> HandleApplyUiUpdateAsync(RpcRequest request)
    {
        var newUiRootDir = _uiUpdateService.ResolveInitialUiRootDir();
        if (!Directory.Exists(newUiRootDir))
        {
            Directory.CreateDirectory(newUiRootDir);
        }

        if (_applyUiRootMappingHandler is not null)
        {
            await _applyUiRootMappingHandler(newUiRootDir).ConfigureAwait(false);
        }

        return RpcResponse.Success(request.Id, new { ok = true, uiRootDir = newUiRootDir });
    }

    private RpcResponse HandleOpenLogsDir(RpcRequest request)
    {
        var logsDir = _logger.LogsDirectory;
        Directory.CreateDirectory(logsDir);
        LaunchExplorerDirectory(logsDir);
        _logger.Info("op.host", "Opened local logs directory", new { logsDir });
        return RpcResponse.Success(request.Id, new { opened = true, path = logsDir });
    }

    private RpcResponse HandleRevealWorkspace(RpcRequest request)
    {
        if (!TryValidateParamsObject(request.Params, out var paramsObj, out var paramError))
        {
            return RpcResponse.Fail(request.Id, "INVALID_PARAMS", paramError ?? "Invalid parameters.");
        }

        if (!TryReadOptionalString(paramsObj, "workspaceId", out var workspaceId, out var propError) ||
            string.IsNullOrWhiteSpace(workspaceId))
        {
            return RpcResponse.Fail(request.Id, "INVALID_PARAMS", propError ?? "workspaceId is required.");
        }

        var ws = _chatService.ListWorkspaces().FirstOrDefault(w => string.Equals(w.Id, workspaceId.Trim(), StringComparison.Ordinal));
        if (ws is null)
        {
            return RpcResponse.Fail(request.Id, "NOT_FOUND", $"Workspace '{workspaceId}' not found.");
        }

        var resolved = _pathResolver.ResolveAndClassify(ws.Path, workspaceRoot: null);
        if (resolved.IsUnresolvableReparsePoint ||
            resolved.IsSymlinkOrJunction ||
            string.IsNullOrWhiteSpace(resolved.CanonicalPath))
        {
            return RpcResponse.Fail(
                request.Id,
                "PERMISSION_DENIED",
                resolved.ForbiddenReason ?? "Workspace path contains an unsafe symlink or junction.");
        }

        if (!Directory.Exists(resolved.CanonicalPath))
        {
            return RpcResponse.Fail(request.Id, "NOT_FOUND", $"Workspace directory not found: {resolved.CanonicalPath}");
        }

        LaunchExplorerDirectory(resolved.CanonicalPath);
        _logger.Info("op.host", "Revealed workspace directory", new { workspaceId = ws.Id, path = resolved.CanonicalPath });
        return RpcResponse.Success(request.Id, new { opened = true, path = resolved.CanonicalPath });
    }

    private RpcResponse HandleRevealDiagnosticExport(RpcRequest request)
    {
        if (!TryValidateParamsObject(request.Params, out var paramsObj, out var paramError))
        {
            return RpcResponse.Fail(request.Id, "INVALID_PARAMS", paramError ?? "Invalid parameters.");
        }

        if (!TryReadOptionalString(paramsObj, "archivePath", out var archivePath, out var propError))
        {
            return RpcResponse.Fail(request.Id, "INVALID_PARAMS", propError ?? "Invalid archivePath parameter.");
        }

        if (string.IsNullOrWhiteSpace(archivePath))
        {
            return RpcResponse.Fail(request.Id, "INVALID_PARAMS", "archivePath is required.");
        }

        if (ContainsInvalidPathCharacters(archivePath))
        {
            return RpcResponse.Fail(request.Id, "INVALID_PARAMS", "archivePath contains invalid control characters or quotes.");
        }

        if (IsUncOrNetworkPath(archivePath) || HasNtfsAlternateDataStream(archivePath))
        {
            _logger.Warn("host.security", $"Blocked unsafe app.revealDiagnosticExport path: {archivePath}");
            return RpcResponse.Fail(request.Id, "PERMISSION_DENIED", "Diagnostic export path is denied.");
        }

        var exportsDir = Path.GetFullPath(Path.Combine(_logger.LogsDirectory, "exports"));
        var exportsResolved = _pathResolver.ResolveAndClassify(exportsDir, workspaceRoot: null);
        if (exportsResolved.IsUnresolvableReparsePoint ||
            exportsResolved.IsSymlinkOrJunction ||
            string.IsNullOrWhiteSpace(exportsResolved.CanonicalPath))
        {
            _logger.Warn("host.security", $"Blocked app.revealDiagnosticExport due to unsafe exports directory: {exportsDir}");
            return RpcResponse.Fail(
                request.Id,
                "PERMISSION_DENIED",
                exportsResolved.ForbiddenReason ?? "Diagnostic exports directory contains an unsafe reparse point.");
        }

        var resolved = _pathResolver.ResolveAndClassify(archivePath, workspaceRoot: null);
        if (resolved.IsUnresolvableReparsePoint ||
            resolved.IsSymlinkOrJunction ||
            string.IsNullOrWhiteSpace(resolved.CanonicalPath))
        {
            _logger.Warn("host.security", $"Blocked app.revealDiagnosticExport symlink/reparse path: {archivePath}");
            return RpcResponse.Fail(
                request.Id,
                "PERMISSION_DENIED",
                resolved.ForbiddenReason ?? "Diagnostic export path contains an unsafe symlink or junction.");
        }

        var canonical = resolved.CanonicalPath;
        if (ContainsInvalidPathCharacters(canonical) ||
            IsUncOrNetworkPath(canonical) ||
            HasNtfsAlternateDataStream(canonical))
        {
            return RpcResponse.Fail(request.Id, "PERMISSION_DENIED", "Resolved diagnostic export path is invalid.");
        }

        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var canonicalExportsDir = exportsResolved.CanonicalPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parentDir = Path.GetDirectoryName(canonical)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(parentDir) ||
            !string.Equals(parentDir, canonicalExportsDir, pathComparison) ||
            !PermissionGuard.IsInsideDirectory(canonicalExportsDir, canonical))
        {
            _logger.Warn("host.security", $"Blocked app.revealDiagnosticExport path outside exports directory: {canonical}");
            return RpcResponse.Fail(
                request.Id,
                "PERMISSION_DENIED",
                "Diagnostic archive must reside directly inside the diagnostic exports directory.");
        }

        var fileName = Path.GetFileName(canonical);
        var hasValidPrefix = fileName.StartsWith("workfunny-diagnostics-", StringComparison.OrdinalIgnoreCase) ||
                             fileName.StartsWith("workfunny-diag-", StringComparison.OrdinalIgnoreCase);
        if (!hasValidPrefix || !fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            _logger.Warn("host.security", $"Blocked app.revealDiagnosticExport invalid archive name: {fileName}");
            return RpcResponse.Fail(
                request.Id,
                "PERMISSION_DENIED",
                "Diagnostic archive filename must start with 'workfunny-diagnostics-' (or 'workfunny-diag-') and end with '.zip'.");
        }

        if (!File.Exists(canonical))
        {
            return RpcResponse.Fail(request.Id, "NOT_FOUND", $"Diagnostic archive not found: {canonical}");
        }

        LaunchExplorerSelectFile(canonical);
        _logger.Info("op.host", "Revealed diagnostic export archive", new { archivePath = canonical });
        return RpcResponse.Success(request.Id, new { opened = true, path = canonical });
    }

    private RpcResponse HandleOpenExternal(RpcRequest request)
    {
        var rawUrl = GetOptionalStringParam(request.Params, "url");
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return RpcResponse.Fail(request.Id, "INVALID_PARAMS", "External URL is required.");
        }

        if (!WebViewSecurityPolicy.ValidateExternalUrl(rawUrl, out var safeUri, out var errorReason) ||
            safeUri is null)
        {
            _logger.Warn("host.security", $"Blocked unsafe external URL: {errorReason}", new { rawUrl });
            return RpcResponse.Fail(
                request.Id,
                "PERMISSION_DENIED",
                errorReason ?? "Only http:// and https:// external URLs are allowed.");
        }

        _processStarter(new ProcessStartInfo(safeUri.AbsoluteUri)
        {
            UseShellExecute = true
        });
        _logger.Info("op.host", "Opened external URL", new { host = safeUri.Host, scheme = safeUri.Scheme });
        return RpcResponse.Success(request.Id, new { opened = true, url = safeUri.AbsoluteUri });
    }

    private async Task<RpcResponse> HandleSelectWorkspaceAsync(RpcRequest request, CancellationToken ct)
    {
        if (_selectWorkspaceFolderHandler is null)
        {
            return RpcResponse.Fail(request.Id, "INVALID_STATE", "Workspace folder picker is not configured.");
        }

        var selectedFolder = await _selectWorkspaceFolderHandler(_chatService.ActiveWorkspacePath).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(selectedFolder))
        {
            return RpcResponse.Success(request.Id, null);
        }

        var resolved = _pathResolver.ResolveAndClassify(selectedFolder, workspaceRoot: null);
        if (resolved.IsL0Forbidden || resolved.IsUnresolvableReparsePoint || resolved.Zone == PathZone.L0Forbidden)
        {
            _logger.Warn("host.security", $"Blocked L0 forbidden workspace selection: {selectedFolder}");
            return RpcResponse.Fail(
                request.Id,
                "PERMISSION_DENIED",
                resolved.ForbiddenReason ?? $"Opening L0 forbidden path '{selectedFolder}' as workspace is denied.");
        }

        var workspace = await _chatService.OpenWorkspaceAsync(resolved.CanonicalPath, ct).ConfigureAwait(false);
        return RpcResponse.Success(request.Id, workspace);
    }

    private async Task<RpcResponse> HandleCaptureAsync(
        RpcRequest request,
        RpcExecutionContext ctx,
        CancellationToken ct)
    {
        if (_captureScreenHandler is null)
        {
            return RpcResponse.Fail(request.Id, "INVALID_STATE", "Screen capture handler is not configured.");
        }

        var result = await _captureScreenHandler(ct).ConfigureAwait(false);
        if (result is null)
        {
            _logger.Info("op.host", "Screen capture cancelled by user", new { ctx.ConnectionId, ctx.TrustLevel });
            return RpcResponse.Success(request.Id, new { cancelled = true });
        }

        var grant = _chatService.GrantTokens.IssueToken(
            result.FilePath,
            FileGrantTokenService.AccessReadOnly,
            ctx.ConnectionId);

        _logger.Info(
            "op.host",
            "Screen capture completed",
            new { filePath = grant.CanonicalPath, result.Width, result.Height, ctx.ConnectionId, ctx.TrustLevel });

        return RpcResponse.Success(request.Id, new
        {
            cancelled = false,
            filePath = grant.CanonicalPath,
            grantToken = grant.Token,
            grantExpiresAt = grant.ExpiresAt,
            width = result.Width,
            height = result.Height,
            monitorDeviceName = result.MonitorDeviceName,
            monitorDpi = result.MonitorDpi,
            colorSpaceNote = result.ColorSpaceNote,
            capturedAtUtc = result.CapturedAtUtc
        });
    }

    private RpcResponse HandleOpenInExplorer(RpcRequest request, RpcExecutionContext ctx)
    {
        if (!TryValidateParamsObject(request.Params, out var paramsObj, out var paramError))
        {
            return RpcResponse.Fail(request.Id, "INVALID_PARAMS", paramError ?? "Invalid parameters.");
        }

        if (!TryReadOptionalString(paramsObj, "path", out var targetPath, out var pathPropError))
        {
            return RpcResponse.Fail(request.Id, "INVALID_PARAMS", pathPropError ?? "Invalid path parameter.");
        }

        if (!TryReadOptionalString(paramsObj, "grantToken", out var grantToken, out var tokenPropError))
        {
            return RpcResponse.Fail(request.Id, "INVALID_PARAMS", tokenPropError ?? "Invalid grantToken parameter.");
        }

        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return RpcResponse.Fail(request.Id, "INVALID_PARAMS", "Path is required.");
        }

        if (ContainsInvalidPathCharacters(targetPath))
        {
            return RpcResponse.Fail(request.Id, "INVALID_PARAMS", "Path contains invalid control characters or quotes.");
        }

        var workspaceRoot = _chatService.ActiveWorkspacePath;
        if (IsUncOrNetworkPath(targetPath) && !IsSameUncWorkspaceRoot(targetPath, workspaceRoot))
        {
            _logger.Warn("host.security", $"Blocked UNC/network fs.openInExplorer path: {targetPath}");
            return RpcResponse.Fail(
                request.Id,
                "PERMISSION_DENIED",
                $"Opening external UNC/network path '{targetPath}' in explorer is denied.");
        }

        string canonicalPath;
        if (!string.IsNullOrWhiteSpace(grantToken))
        {
            _chatService.GrantTokens.ValidateAndResolveAccess(
                targetPath,
                workspaceRoot,
                grantToken,
                ctx.ConnectionId,
                isWrite: false,
                out canonicalPath);

            var recheck = _pathResolver.ResolveAndClassify(canonicalPath, workspaceRoot);
            if (recheck.IsL0Forbidden || recheck.IsUnresolvableReparsePoint || recheck.Zone == PathZone.L0Forbidden)
            {
                _logger.Warn("host.security", $"Blocked L0 forbidden granted fs.openInExplorer path: {canonicalPath}");
                return RpcResponse.Fail(
                    request.Id,
                    "PERMISSION_DENIED",
                    recheck.ForbiddenReason ?? $"Opening L0 forbidden path '{canonicalPath}' in explorer is denied.");
            }

            canonicalPath = recheck.CanonicalPath;
            if (IsUncOrNetworkPath(canonicalPath) && !IsSameUncWorkspaceRoot(canonicalPath, workspaceRoot))
            {
                _logger.Warn("host.security", $"Blocked UNC/network granted fs.openInExplorer path: {canonicalPath}");
                return RpcResponse.Fail(
                    request.Id,
                    "PERMISSION_DENIED",
                    $"Opening UNC/network path '{canonicalPath}' in explorer is denied.");
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(workspaceRoot))
            {
                _logger.Warn("host.security", $"Blocked fs.openInExplorer without active workspace or grantToken: {targetPath}");
                return RpcResponse.Fail(
                    request.Id,
                    "PERMISSION_DENIED",
                    "An active workspace or valid grantToken is required to open a path in explorer.");
            }

            var resolved = _pathResolver.ResolveAndClassify(targetPath, workspaceRoot);
            if (resolved.IsL0Forbidden || resolved.IsUnresolvableReparsePoint || resolved.Zone == PathZone.L0Forbidden)
            {
                _logger.Warn("host.security", $"Blocked L0 forbidden fs.openInExplorer path: {targetPath}");
                return RpcResponse.Fail(
                    request.Id,
                    "PERMISSION_DENIED",
                    resolved.ForbiddenReason ?? $"Opening L0 forbidden path '{targetPath}' in explorer is denied.");
            }

            if (resolved.Zone != PathZone.L1Workspace)
            {
                _logger.Warn("host.security", $"Blocked out-of-workspace fs.openInExplorer path ({resolved.Zone}): {resolved.CanonicalPath}");
                return RpcResponse.Fail(
                    request.Id,
                    "PERMISSION_DENIED",
                    $"Path '{resolved.CanonicalPath}' is outside the active workspace ({resolved.Zone}) and requires a valid grantToken.");
            }

            canonicalPath = resolved.CanonicalPath;
            if (IsUncOrNetworkPath(canonicalPath) && !IsSameUncWorkspaceRoot(canonicalPath, workspaceRoot))
            {
                _logger.Warn("host.security", $"Blocked resolved UNC/network fs.openInExplorer path: {canonicalPath}");
                return RpcResponse.Fail(
                    request.Id,
                    "PERMISSION_DENIED",
                    $"Opening UNC/network path '{canonicalPath}' in explorer is denied.");
            }
        }

        if (string.IsNullOrWhiteSpace(canonicalPath) || ContainsInvalidPathCharacters(canonicalPath))
        {
            return RpcResponse.Fail(request.Id, "PERMISSION_DENIED", "Resolved path contains invalid characters.");
        }

        if (File.Exists(canonicalPath))
        {
            LaunchExplorerSelectFile(canonicalPath);
        }
        else if (Directory.Exists(canonicalPath))
        {
            LaunchExplorerDirectory(canonicalPath);
        }
        else
        {
            return RpcResponse.Fail(request.Id, "NOT_FOUND", $"Path not found: {canonicalPath}");
        }

        return RpcResponse.Success(request.Id, new { opened = true, path = canonicalPath });
    }

    private void LaunchExplorerSelectFile(string filePath)
    {
        if (ContainsInvalidPathCharacters(filePath))
        {
            throw new ArgumentException("File path contains invalid control characters or quotes.", nameof(filePath));
        }

        _processStarter(new ProcessStartInfo("explorer.exe")
        {
            Arguments = $"/select,\"{filePath}\"",
            UseShellExecute = false
        });
    }

    private void LaunchExplorerDirectory(string dirPath)
    {
        if (ContainsInvalidPathCharacters(dirPath))
        {
            throw new ArgumentException("Directory path contains invalid control characters or quotes.", nameof(dirPath));
        }

        var psi = new ProcessStartInfo("explorer.exe")
        {
            UseShellExecute = false
        };
        psi.ArgumentList.Add(dirPath);
        _processStarter(psi);
    }

    private static bool TryValidateParamsObject(JsonElement? paramsElement, out JsonElement obj, out string? error)
    {
        error = null;
        if (paramsElement is not JsonElement el || el.ValueKind != JsonValueKind.Object)
        {
            obj = default;
            error = "Request params must be a JSON object.";
            return false;
        }

        if (HasDuplicateCaseInsensitiveKeys(el))
        {
            obj = default;
            error = "Duplicate case-insensitive JSON property keys are not allowed.";
            return false;
        }

        obj = el;
        return true;
    }

    private static bool HasDuplicateCaseInsensitiveKeys(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in element.EnumerateObject())
                {
                    if (!seen.Add(prop.Name) || HasDuplicateCaseInsensitiveKeys(prop.Value))
                    {
                        return true;
                    }
                }
                return false;
            }
            case JsonValueKind.Array:
            {
                foreach (var item in element.EnumerateArray())
                {
                    if (HasDuplicateCaseInsensitiveKeys(item))
                    {
                        return true;
                    }
                }
                return false;
            }
            default:
                return false;
        }
    }

    private static bool TryReadOptionalString(
        JsonElement obj,
        string propertyName,
        out string? value,
        out string? error)
    {
        value = null;
        error = null;
        var count = 0;

        foreach (var prop in obj.EnumerateObject())
        {
            if (!string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            count++;
            if (count > 1)
            {
                error = $"Duplicate case-insensitive property '{propertyName}'.";
                return false;
            }

            if (prop.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                value = null;
            }
            else if (prop.Value.ValueKind == JsonValueKind.String)
            {
                value = prop.Value.GetString();
            }
            else
            {
                error = $"Property '{propertyName}' must be a string.";
                return false;
            }
        }

        return true;
    }

    private static bool ContainsInvalidPathCharacters(string path)
    {
        foreach (var ch in path)
        {
            if (char.IsControl(ch) || ch == '"')
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsUncOrNetworkPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var trimmed = path.Trim();
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal) ||
            trimmed.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            return true;
        }

        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
               (uri.IsUnc || (string.Equals(uri.Scheme, Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(uri.Host)));
    }

    private static bool IsSameUncWorkspaceRoot(string candidatePath, string? workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !IsUncOrNetworkPath(workspaceRoot))
        {
            return false;
        }

        var candShare = TryExtractUncServerShare(candidatePath);
        var wsShare = TryExtractUncServerShare(workspaceRoot);
        return candShare is not null &&
               wsShare is not null &&
               string.Equals(candShare, wsShare, StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryExtractUncServerShare(string path)
    {
        var normalized = StripDevicePrefix(path.Trim()).Replace('/', '\\');
        if (!normalized.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return null;
        }

        var parts = normalized[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? $@"\\{parts[0]}\{parts[1]}" : null;
    }

    private static bool HasNtfsAlternateDataStream(string path)
    {
        var stripped = StripDevicePrefix(path.Trim());
        var searchStart = stripped.Length >= 2 && char.IsLetter(stripped[0]) && stripped[1] == ':' ? 2 : 0;
        return stripped.IndexOf(':', searchStart) >= 0;
    }

    private static string StripDevicePrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + path[@"\\?\UNC\".Length..];
        }

        if (path.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(@"\??\", StringComparison.OrdinalIgnoreCase))
        {
            return path[4..];
        }

        return path;
    }

    private static string? GetOptionalStringParam(JsonElement? paramsElement, string propertyName)
    {
        if (paramsElement is not JsonElement el || el.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!TryReadOptionalString(el, propertyName, out var value, out var error))
        {
            throw new ArgumentException(error ?? $"Invalid property '{propertyName}'.");
        }

        return value;
    }

    private static bool GetOptionalBooleanParam(JsonElement? paramsElement, string propertyName, bool defaultValue)
    {
        if (paramsElement is not JsonElement el || el.ValueKind != JsonValueKind.Object)
        {
            return defaultValue;
        }

        var count = 0;
        var result = defaultValue;
        foreach (var prop in el.EnumerateObject())
        {
            if (!string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            count++;
            if (count > 1)
            {
                throw new ArgumentException($"Duplicate case-insensitive property '{propertyName}'.");
            }

            if (prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                result = prop.Value.GetBoolean();
            }
        }

        return result;
    }

    private RpcResponse HandleIssueDragDropGrants(
        RpcRequest request,
        RpcExecutionContext ctx,
        IReadOnlyList<string>? additionalFilePaths)
    {
        if (additionalFilePaths is null || additionalFilePaths.Count == 0)
        {
            return RpcResponse.Fail(
                request.Id,
                "INVALID_PARAMS",
                "No dropped files were attached in WebView2 AdditionalObjects.");
        }

        var grants = new List<object>(additionalFilePaths.Count);
        foreach (var rawPath in additionalFilePaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                continue;
            }

            var grant = _chatService.GrantTokens.IssueToken(
                rawPath,
                FileGrantTokenService.AccessReadOnly,
                ctx.ConnectionId);

            grants.Add(new
            {
                grantToken = grant.Token,
                path = grant.CanonicalPath,
                fileName = Path.GetFileName(grant.CanonicalPath),
                access = grant.Access,
                expiresAt = grant.ExpiresAt
            });
        }

        if (grants.Count == 0)
        {
            return RpcResponse.Fail(
                request.Id,
                "INVALID_PARAMS",
                "No valid dropped file paths were found in AdditionalObjects.");
        }

        _logger.Info(
            "op.host",
            "Issued drag-drop read_only grant tokens",
            new { ctx.ConnectionId, ctx.TrustLevel, count = grants.Count });

        return RpcResponse.Success(request.Id, new { grants });
    }

    private object BuildContextMenuStatusPayload() => new
    {
        registered = _contextMenuService.IsRegistered(),
        isLegacyWin11Submenu = _contextMenuService.IsLegacyWin11Submenu,
        windows11Note = ShellContextMenuService.Windows11BehaviorNote
    };

    private RpcResponse HandleSetContextMenu(RpcRequest request)
    {
        if (!TryValidateParamsObject(request.Params, out var paramsObj, out var paramError))
        {
            return RpcResponse.Fail(request.Id, "INVALID_PARAMS", paramError ?? "Invalid parameters.");
        }

        if (!TryReadRequiredBoolean(paramsObj, "enabled", out var enabled, out var propError))
        {
            return RpcResponse.Fail(request.Id, "INVALID_PARAMS", propError ?? "Boolean 'enabled' parameter is required.");
        }

        if (enabled)
        {
            var executablePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(executablePath))
            {
                return RpcResponse.Fail(request.Id, "INVALID_STATE", "Unable to resolve current executable path.");
            }

            _contextMenuService.Register(executablePath);
            _logger.Info("op.host", "Registered Windows Explorer context menu", new { executablePath });
        }
        else
        {
            _contextMenuService.Unregister();
            _logger.Info("op.host", "Unregistered Windows Explorer context menu");
        }

        return RpcResponse.Success(request.Id, BuildContextMenuStatusPayload());
    }

    private static bool TryReadRequiredBoolean(
        JsonElement obj,
        string propertyName,
        out bool value,
        out string? error)
    {
        value = false;
        error = null;
        var count = 0;

        foreach (var prop in obj.EnumerateObject())
        {
            if (!string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            count++;
            if (count > 1)
            {
                error = $"Duplicate case-insensitive property '{propertyName}'.";
                return false;
            }

            if (prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                value = prop.Value.GetBoolean();
            }
            else
            {
                error = $"Property '{propertyName}' must be a boolean.";
                return false;
            }
        }

        if (count == 0)
        {
            error = $"Property '{propertyName}' is required.";
            return false;
        }

        return true;
    }

    private static RpcRequest ClampQuickAskChatSendRequest(RpcRequest request)
    {
        JsonObject obj;
        if (request.Params is JsonElement el && el.ValueKind == JsonValueKind.Object)
        {
            obj = JsonNode.Parse(el.GetRawText()) as JsonObject ?? new JsonObject();
        }
        else
        {
            obj = new JsonObject();
        }

        string? requestedMode = null;
        var keysToRemove = new List<string>();
        foreach (var kvp in obj)
        {
            if (string.Equals(kvp.Key, "permissionMode", StringComparison.OrdinalIgnoreCase))
            {
                keysToRemove.Add(kvp.Key);
                if (kvp.Value is JsonValue jv && jv.TryGetValue<string>(out var strVal))
                {
                    requestedMode = strVal;
                }
            }
        }

        foreach (var key in keysToRemove)
        {
            obj.Remove(key);
        }

        var cappedMode = string.Equals(requestedMode?.Trim(), PermissionModes.Plan, StringComparison.OrdinalIgnoreCase)
            ? PermissionModes.Plan
            : PermissionModes.ReadOnly;
        obj["permissionMode"] = cappedMode;

        using var doc = JsonDocument.Parse(obj.ToJsonString());
        return new RpcRequest(request.Type, request.Id, request.Method, doc.RootElement.Clone());
    }

    public static RpcEvent CreateStartupPathsEvent(IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var entries = new List<object>(paths.Count);
        var validPaths = new List<string>(paths.Count);

        foreach (var rawPath in paths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                continue;
            }

            validPaths.Add(rawPath);
            var isDirectory = Directory.Exists(rawPath);
            var isFile = !isDirectory && File.Exists(rawPath);
            entries.Add(new
            {
                path = rawPath,
                isDirectory,
                isFile,
                parentDirectory = isFile ? Path.GetDirectoryName(rawPath) : null,
                name = Path.GetFileName(rawPath)
            });
        }

        return RpcEvent.Create("app.startupPaths", new
        {
            paths = validPaths,
            entries
        });
    }

    public static RpcEvent CreateOAuthCallbackEvent(DeepLinkHandleResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return RpcEvent.Create("auth.oauthCallback", new
        {
            isAccepted = result.IsAccepted,
            kind = result.Kind.ToString(),
            reason = result.Reason,
            authorizationCode = result.AuthorizationCode,
            codeVerifier = result.CodeVerifier,
            state = result.State,
            errorCode = result.ErrorCode
        });
    }
}
