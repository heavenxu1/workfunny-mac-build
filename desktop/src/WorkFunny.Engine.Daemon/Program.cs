using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Diagnostics;
using WorkFunny.Engine.Models;
using WorkFunny.Engine.Rpc;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Daemon;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.InputEncoding = Encoding.UTF8;
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        var logger = LocalDiagnosticLogger.Default;
        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "3.2.6";
        var platform = OperatingSystem.IsMacOS()
            ? $"macos-{RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()}"
            : $"{RuntimeInformation.OSDescription}";

        logger.Info("daemon.lifecycle", "WorkFunny.Engine.Daemon starting", new
        {
            version,
            platform,
            framework = RuntimeInformation.FrameworkDescription,
            logsDir = logger.LogsDirectory
        });

        // Smoke-check mode for CI validation: verify Engine boots cleanly and exit 0.
        if (args.Any(a => string.Equals(a, "--self-check", StringComparison.OrdinalIgnoreCase)))
        {
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new
            {
                ok = true,
                version,
                platform,
                logsDir = logger.LogsDirectory
            }, RpcJsonOptions.Default));
            return 0;
        }

        using var shutdownCts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            shutdownCts.Cancel();
        };

        var bridge = new DaemonHostBridge(Console.Out);
        using var httpChannels = new HttpClientChannels();
        var tokenStore = new DpapiTokenStore();
        var cloudApi = new CloudApiClient(httpChannels.ControlApiHttpClient, httpChannels.SseStreamHttpClient, tokenStore);
        var modelDownloads = new ModelDownloadService(httpChannels.AssetDownloadHttpClient);
        using var chatService = new SseChatService(cloudApi, models: modelDownloads);
        chatService.Skills.EnableHotReload();

        var pathResolver = new SafePathResolver();
        var blobUploads = new BridgeBlobUploadRegistry();
        var rpcDispatcher = new RpcDispatcher(
            tokenStore,
            cloudApi,
            chatService,
            httpChannels.ControlApiHttpClient,
            logger,
            bridge,
            requireExplicitExecutionContext: true);

        chatService.EventEmitted += evt =>
        {
            try
            {
                bridge.SendEvent(evt);
            }
            catch (Exception ex)
            {
                logger.Warn("daemon.bridge", "Failed to forward engine event", new { evt.Event, error = ex.Message });
            }
        };

        bridge.SendReady(version, logger.LogsDirectory, platform);

        var router = new DaemonRpcRouter(
            tokenStore,
            chatService,
            rpcDispatcher,
            bridge,
            pathResolver,
            blobUploads,
            logger,
            version);

        try
        {
            while (!shutdownCts.IsCancellationRequested)
            {
                var line = await Console.In.ReadLineAsync(shutdownCts.Token).ConfigureAwait(false);
                if (line is null)
                {
                    // Parent Swift shell closed stdin (normal exit or crash) -> tear down cleanly with zero orphans.
                    logger.Info("daemon.lifecycle", "stdin EOF received; shutting down daemon cleanly");
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                _ = Task.Run(() => HandleInboundLineAsync(line, router, bridge, logger, shutdownCts));
            }
        }
        catch (OperationCanceledException)
        {
            // Graceful shutdown.
        }
        catch (Exception ex)
        {
            logger.Error("daemon.lifecycle", "Fatal error in stdin dispatch loop", ex);
            return 1;
        }
        finally
        {
            logger.Info("daemon.lifecycle", "WorkFunny.Engine.Daemon stopped");
        }

        return 0;
    }

    private static async Task HandleInboundLineAsync(
        string line,
        DaemonRpcRouter router,
        DaemonHostBridge bridge,
        LocalDiagnosticLogger logger,
        CancellationTokenSource shutdownCts)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            var kind = root.TryGetProperty("kind", out var kindProp) ? kindProp.GetString() : null;

            switch (kind)
            {
                case "hostRes":
                {
                    var id = root.TryGetProperty("id", out var idProp) ? idProp.GetString() ?? string.Empty : string.Empty;
                    var ok = root.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.True;
                    JsonElement? data = root.TryGetProperty("data", out var dataProp) ? dataProp.Clone() : null;
                    var error = root.TryGetProperty("error", out var errProp) ? errProp.GetString() : null;
                    bridge.CompleteHostCall(id, ok, data, error);
                    return;
                }
                case "shutdown":
                    shutdownCts.Cancel();
                    return;
                case "rpc":
                {
                    var connectionId = root.TryGetProperty("connectionId", out var connProp) && !string.IsNullOrWhiteSpace(connProp.GetString())
                        ? connProp.GetString()!
                        : "main";
                    var trustLevelStr = root.TryGetProperty("trustLevel", out var trustProp) ? trustProp.GetString() : "main";
                    var trustLevel = trustLevelStr switch
                    {
                        "quick-ask" => RpcTrustLevel.QuickAskWebView,
                        "companion" => RpcTrustLevel.CompanionWebView,
                        _ => RpcTrustLevel.MainWebView
                    };

                    if (!root.TryGetProperty("payload", out var payload))
                    {
                        return;
                    }

                    var payloadJson = payload.GetRawText();
                    var responseJson = await router.HandleRpcJsonAsync(
                        payloadJson,
                        new RpcExecutionContext(connectionId, trustLevel),
                        shutdownCts.Token).ConfigureAwait(false);

                    if (!string.IsNullOrEmpty(responseJson))
                    {
                        bridge.SendRpcResponse(connectionId, responseJson);
                    }
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            logger.Warn("daemon.bridge", "Failed to process inbound line", new { error = ex.Message });
        }
    }
}

internal sealed class DaemonRpcRouter
{
    private readonly DpapiTokenStore _tokenStore;
    private readonly SseChatService _chatService;
    private readonly RpcDispatcher _rpcDispatcher;
    private readonly DaemonHostBridge _bridge;
    private readonly SafePathResolver _pathResolver;
    private readonly BridgeBlobUploadRegistry _blobUploads;
    private readonly LocalDiagnosticLogger _logger;
    private readonly string _version;

    public DaemonRpcRouter(
        DpapiTokenStore tokenStore,
        SseChatService chatService,
        RpcDispatcher rpcDispatcher,
        DaemonHostBridge bridge,
        SafePathResolver pathResolver,
        BridgeBlobUploadRegistry blobUploads,
        LocalDiagnosticLogger logger,
        string version)
    {
        _tokenStore = tokenStore;
        _chatService = chatService;
        _rpcDispatcher = rpcDispatcher;
        _bridge = bridge;
        _pathResolver = pathResolver;
        _blobUploads = blobUploads;
        _logger = logger;
        _version = version;
    }

    public async Task<string> HandleRpcJsonAsync(string payloadJson, RpcExecutionContext ctx, CancellationToken ct)
    {
        if (BridgeBlobUploadRegistry.TryParseCancelFrame(payloadJson, out var cancelId, out var cancelErrCode, out var cancelErrMsg))
        {
            var cancelled = _rpcDispatcher.TryCancelRequest(cancelId!, ctx.ConnectionId);
            return JsonSerializer.Serialize(RpcResponse.Success(cancelId!, new { cancelled }), RpcJsonOptions.Default);
        }

        if (!string.IsNullOrEmpty(cancelErrCode))
        {
            return JsonSerializer.Serialize(RpcResponse.Fail(cancelId ?? string.Empty, cancelErrCode, cancelErrMsg ?? "Invalid cancel frame."), RpcJsonOptions.Default);
        }

        RpcRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<RpcRequest>(payloadJson, RpcJsonOptions.Default);
        }
        catch (JsonException ex)
        {
            return JsonSerializer.Serialize(RpcResponse.Fail(string.Empty, "INVALID_JSON", ex.Message), RpcJsonOptions.Default);
        }

        if (request is null || string.IsNullOrWhiteSpace(request.Method))
        {
            return JsonSerializer.Serialize(RpcResponse.Fail(request?.Id ?? string.Empty, "INVALID_REQUEST", "RPC method is required."), RpcJsonOptions.Default);
        }

        var currentApiBaseUrl = (await _tokenStore.LoadSettingsAsync(ct).ConfigureAwait(false)).ApiBaseUrl;
        var access = RpcCapabilityRegistry.EvaluateAccess(request.Method, ctx.TrustLevel, request.Params, currentApiBaseUrl);
        if (!access.IsRegistered)
        {
            return JsonSerializer.Serialize(
                RpcResponse.Fail(request.Id, "UNKNOWN_METHOD", access.DenialReason ?? $"Unknown RPC method '{request.Method}'."),
                RpcJsonOptions.Default);
        }

        if (!access.IsTrustLevelAllowed)
        {
            return JsonSerializer.Serialize(
                RpcResponse.Fail(request.Id, "PERMISSION_DENIED", access.DenialReason ?? $"Permission denied for '{request.Method}'."),
                RpcJsonOptions.Default);
        }

        if (access.RequiresNativeConfirmation)
        {
            var confirmed = await _bridge.ConfirmAsync(
                new RpcElevationRequest(
                    request.Method,
                    ctx.ConnectionId,
                    ctx.TrustLevel,
                    access.Descriptor!.CapabilityClass,
                    access.Descriptor.Description,
                    request.Params),
                ct).ConfigureAwait(false);
            if (!confirmed)
            {
                return JsonSerializer.Serialize(
                    RpcResponse.Fail(request.Id, "USER_DECLINED", $"User declined privileged operation '{request.Method}'."),
                    RpcJsonOptions.Default);
            }

            ctx = ctx with { NativeConfirmed = true };
        }

        var hostHandled = await TryHandleHostMethodAsync(request, ctx, ct).ConfigureAwait(false);
        if (hostHandled is not null)
        {
            return JsonSerializer.Serialize(hostHandled, RpcJsonOptions.Default);
        }

        var rawEngineResponse = await _rpcDispatcher.DispatchJsonAsync(payloadJson, ctx, ct).ConfigureAwait(false);

        if (string.Equals(request.Method, "app.saveSettings", StringComparison.Ordinal) &&
            request.Params is { ValueKind: JsonValueKind.Object } p &&
            p.TryGetProperty("theme", out var themeProp) &&
            themeProp.ValueKind == JsonValueKind.String)
        {
            var theme = themeProp.GetString();
            if (!string.IsNullOrWhiteSpace(theme))
            {
                _bridge.NotifyHost("themeChanged", new { theme });
                _bridge.SendEvent(RpcEvent.Create("app.themeChanged", new { theme }));
            }
        }

        return rawEngineResponse;
    }

    private async Task<RpcResponse?> TryHandleHostMethodAsync(RpcRequest request, RpcExecutionContext ctx, CancellationToken ct)
    {
        switch (request.Method)
        {
            case "app.heartbeat":
                return RpcResponse.Success(request.Id, new { ok = true, version = _version, platform = "macos" });

            case "app.windowControl":
            {
                var action = request.Params is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty("action", out var a)
                    ? a.GetString()
                    : null;
                if (!string.IsNullOrWhiteSpace(action))
                {
                    _bridge.NotifyHost("windowControl", new { action });
                }
                return RpcResponse.Success(request.Id, new { ok = true });
            }

            case "app.openLogsDir":
            {
                var logsDir = _logger.LogsDirectory;
                Directory.CreateDirectory(logsDir);
                _bridge.NotifyHost("revealInFinder", new { path = logsDir });
                return RpcResponse.Success(request.Id, new { ok = true, path = logsDir });
            }

            case "app.openExternal":
            {
                var url = request.Params is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty("url", out var u)
                    ? u.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(url) ||
                    !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    return RpcResponse.Fail(request.Id, "INVALID_PARAMS", "Only http/https external URLs are allowed.");
                }

                _bridge.NotifyHost("openExternal", new { url = uri.ToString() });
                return RpcResponse.Success(request.Id, new { ok = true });
            }

            case "fs.selectWorkspace":
            {
                var initialPath = request.Params is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty("initialPath", out var ip)
                    ? ip.GetString()
                    : _chatService.ActiveWorkspacePath;
                var result = await _bridge.InvokeHostAsync("selectWorkspace", new { initialPath }, ct: ct).ConfigureAwait(false);
                var selected = result is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty("path", out var pathProp)
                    ? pathProp.GetString()
                    : null;

                if (string.IsNullOrWhiteSpace(selected))
                {
                    return RpcResponse.Success(request.Id, null);
                }

                var classified = _pathResolver.ResolveAndClassify(selected, workspaceRoot: null);
                if (classified.IsL0Forbidden || classified.IsUnresolvableReparsePoint || classified.Zone == PathZone.L0Forbidden)
                {
                    return RpcResponse.Fail(request.Id, "PERMISSION_DENIED", classified.ForbiddenReason ?? "Selected directory is forbidden.");
                }

                var workspace = await _chatService.OpenWorkspaceAsync(classified.CanonicalPath, ct).ConfigureAwait(false);
                return RpcResponse.Success(request.Id, workspace);
            }

            case "fs.openInExplorer":
            {
                var targetPath = request.Params is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty("path", out var tp)
                    ? tp.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(targetPath))
                {
                    return RpcResponse.Fail(request.Id, "INVALID_PARAMS", "Path is required.");
                }

                var workspaceRoot = _chatService.ActiveWorkspacePath;
                var classified = _pathResolver.ResolveAndClassify(targetPath, workspaceRoot);
                if (classified.IsL0Forbidden || classified.IsUnresolvableReparsePoint ||
                    (workspaceRoot is not null && classified.Zone != PathZone.L1Workspace))
                {
                    return RpcResponse.Fail(request.Id, "FORBIDDEN_PATH", classified.ForbiddenReason ?? "Path is outside active workspace.");
                }

                _bridge.NotifyHost("revealInFinder", new { path = classified.CanonicalPath });
                return RpcResponse.Success(request.Id, new { ok = true });
            }

            case "host.issueDragDropGrants":
            {
                var paths = new List<string>();
                if (request.Params is { ValueKind: JsonValueKind.Object } p &&
                    p.TryGetProperty("paths", out var arr) &&
                    arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in arr.EnumerateArray())
                    {
                        var raw = item.GetString();
                        if (!string.IsNullOrWhiteSpace(raw) && File.Exists(raw))
                        {
                            paths.Add(Path.GetFullPath(raw));
                        }
                    }
                }

                var grants = new List<object>();
                foreach (var path in paths)
                {
                    var grant = _chatService.GrantTokens.IssueToken(
                        path,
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

                return RpcResponse.Success(request.Id, new { grants });
            }

            case "bridge.createUploadTicket":
                return _blobUploads.HandleCreateUploadTicketRpc(request);

            case "app.checkUpdate":
                return RpcResponse.Success(request.Id, new { hasUpdate = false, currentVersion = _version, platform = "macos" });

            case "app.applyUiUpdate":
                return RpcResponse.Success(request.Id, new { applied = false });

            case "voice.status":
                return RpcResponse.Success(request.Id, new { available = false, isRecording = false, reason = "macOS native voice capture coming in M2" });

            case "host.contextMenuStatus":
                return RpcResponse.Success(request.Id, new { supported = false, enabled = false });

            case "host.setContextMenu":
                return RpcResponse.Success(request.Id, new { supported = false, enabled = false });

            default:
                return null;
        }
    }
}
