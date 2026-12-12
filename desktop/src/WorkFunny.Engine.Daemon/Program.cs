using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Diagnostics;
using WorkFunny.Engine.Models;
using WorkFunny.Engine.Rpc;
using WorkFunny.Engine.Tools;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("WorkFunny.Engine.Tests")]

namespace WorkFunny.Engine.Daemon;

public static class Program
{
    private static int _inFlightRpcOperations;
    private static int _parentGoneForceExitArmed;
    private static readonly string[] RecentRpcMethods = new string[10];
    private static int _recentRpcCursor;
    private static readonly object RecentRpcGate = new();

    public static async Task<int> Main(string[] args)
    {
        Console.InputEncoding = Encoding.UTF8;
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        var bootClock = Stopwatch.StartNew();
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
        LogBootStage(logger, bootClock, "daemon_boot");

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
            CancelShutdown(shutdownCts);
        };

        PosixSignalRegistration? sigtermRegistration = null;
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                sigtermRegistration = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
                {
                    context.Cancel = true;
                    CancelShutdown(shutdownCts);
                });
            }

            var parentPid = TryParseParentPid(args);
            if (!OperatingSystem.IsWindows() && parentPid is int expectedParentPid)
            {
                var parentWatchdog = new DaemonParentExitWatchdog(
                    expectedParentPid,
                    DaemonPosixParent.GetParentPid,
                    TimeSpan.FromSeconds(2),
                    () =>
                    {
                        CancelShutdown(shutdownCts);
                        ArmParentGoneForceExit();
                    });
                _ = parentWatchdog.RunAsync(shutdownCts.Token);
            }

            var bridge = new DaemonHostBridge(Console.Out);
            using var httpChannels = new HttpClientChannels();
            var tokenStore = new DpapiTokenStore();
            var cloudApi = new CloudApiClient(httpChannels.ControlApiHttpClient, httpChannels.SseStreamHttpClient, tokenStore);
            var modelDownloads = new ModelDownloadService(httpChannels.AssetDownloadHttpClient);
            using var chatService = new SseChatService(cloudApi, models: modelDownloads);
            LogBootStage(logger, bootClock, "db_ready");
            chatService.Skills.EnableHotReload();
            LogBootStage(logger, bootClock, "skills_plugins_ready");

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
            LogBootStage(logger, bootClock, "rpc_ready");

            _ = MonitorCpuAsync(shutdownCts.Token, logger, chatService);

            // Background ReadLine thread. Do not dispose Console.In: POSIX read(0) would deadlock on Dispose.
            var stdinPump = new DaemonStdinPump(
                Console.In,
                message => logger.Warn("daemon.stdin", message));

            try
            {
                await foreach (var line in stdinPump.Reader.ReadAllAsync(shutdownCts.Token).ConfigureAwait(false))
                {
                    _ = Task.Run(() => HandleInboundLineAsync(line, router, bridge, logger, shutdownCts));
                }

                logger.Info("daemon.lifecycle", "stdin EOF received; shutting down daemon cleanly");
            }
            catch (OperationCanceledException)
            {
                // shutdown / SIGTERM / SIGINT unblocked the channel read.
            }
            catch (Exception ex)
            {
                logger.Error("daemon.lifecycle", "Fatal error in stdin dispatch loop", ex);
                return 1;
            }
            finally
            {
                CancelShutdown(shutdownCts);
                logger.Info("daemon.lifecycle", "WorkFunny.Engine.Daemon stopped");
            }
        }
        finally
        {
            CancelShutdown(shutdownCts);
            sigtermRegistration?.Dispose();
        }

        return 0;
    }

    internal static int? TryParseParentPid(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, "--parent-pid", StringComparison.Ordinal))
            {
                if (i + 1 < args.Length &&
                    int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) &&
                    pid > 0)
                {
                    return pid;
                }

                return null;
            }

            const string prefix = "--parent-pid=";
            if (arg.StartsWith(prefix, StringComparison.Ordinal) &&
                int.TryParse(arg.AsSpan(prefix.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var inlinePid) &&
                inlinePid > 0)
            {
                return inlinePid;
            }
        }

        return null;
    }

    internal static RpcTrustLevel MapDaemonTrustLevel(JsonElement root)
    {
        if (!root.TryGetProperty("trustLevel", out var trustProp) ||
            trustProp.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return RpcTrustLevel.MainWebView;
        }

        var trustLevel = trustProp.ValueKind == JsonValueKind.String ? trustProp.GetString() : null;
        return MapDaemonTrustLevelToken(trustLevel);
    }

    internal static RpcTrustLevel MapDaemonTrustLevelToken(string? trustLevel)
    {
        if (trustLevel is null)
        {
            return RpcTrustLevel.MainWebView;
        }

        return trustLevel switch
        {
            "main" => RpcTrustLevel.MainWebView,
            "quick-ask" => RpcTrustLevel.QuickAskWebView,
            "companion" => RpcTrustLevel.CompanionWebView,
            _ => RpcTrustLevel.CompanionWebView
        };
    }

    internal static bool ShouldWarnSustainedSingleCoreCpu(bool isIdle, double previousWindowRatio, double currentWindowRatio)
        => isIdle && previousWindowRatio > 0.85 && currentWindowRatio > 0.85;

    internal static double ComputeCpuWindowRatio(TimeSpan deltaCpu, TimeSpan deltaWall)
    {
        var wallSeconds = deltaWall.TotalSeconds;
        if (wallSeconds <= 0)
        {
            return 0;
        }

        var ratio = deltaCpu.TotalSeconds / wallSeconds;
        return ratio < 0 ? 0 : ratio;
    }

    internal static void NoteRpcMethod(string method)
    {
        if (string.IsNullOrWhiteSpace(method))
        {
            return;
        }

        lock (RecentRpcGate)
        {
            RecentRpcMethods[_recentRpcCursor % RecentRpcMethods.Length] = method;
            _recentRpcCursor++;
        }
    }

    internal static string[] SnapshotRecentRpcMethods()
    {
        lock (RecentRpcGate)
        {
            var count = Math.Min(_recentRpcCursor, RecentRpcMethods.Length);
            if (count == 0)
            {
                return [];
            }

            var start = _recentRpcCursor - count;
            var list = new string[count];
            for (var i = 0; i < count; i++)
            {
                list[i] = RecentRpcMethods[(start + i) % RecentRpcMethods.Length];
            }

            return list;
        }
    }

    private static void LogBootStage(LocalDiagnosticLogger logger, Stopwatch bootClock, string stage)
    {
        logger.Info("daemon.boot", stage, new
        {
            stage,
            elapsedMs = bootClock.ElapsedMilliseconds
        });
    }

    private static void CancelShutdown(CancellationTokenSource shutdownCts)
    {
        try
        {
            shutdownCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void ArmParentGoneForceExit()
    {
        if (Interlocked.Exchange(ref _parentGoneForceExitArmed, 1) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            Environment.Exit(0);
        });
    }

    private static async Task MonitorCpuAsync(CancellationToken ct, LocalDiagnosticLogger logger, SseChatService chat)
    {
        var process = Process.GetCurrentProcess();
        var lastCpu = process.TotalProcessorTime;
        var lastWall = Stopwatch.GetTimestamp();
        double? previousRatio = null;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(60));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                process.Refresh();
                var cpu = process.TotalProcessorTime;
                var wall = Stopwatch.GetTimestamp();
                var deltaCpu = cpu - lastCpu;
                var deltaWall = Stopwatch.GetElapsedTime(lastWall, wall);
                lastCpu = cpu;
                lastWall = wall;
                var ratio = ComputeCpuWindowRatio(deltaCpu, deltaWall);
                var idle = Volatile.Read(ref _inFlightRpcOperations) == 0;
                if (previousRatio is double previous && ShouldWarnSustainedSingleCoreCpu(idle, previous, ratio))
                {
                    logger.Warn(
                        "daemon.cpu",
                        "Sustained single-core CPU above 85% while idle",
                        BuildCpuWarnSnapshot(chat, deltaCpu, deltaWall, ratio));
                }

                previousRatio = ratio;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static object BuildCpuWarnSnapshot(SseChatService chat, TimeSpan deltaCpu, TimeSpan deltaWall, double ratio)
    {
        int? terminalCount = null;
        int? mcpCount = null;
        int? lspCount = null;
        string? watcherPath = null;
        var threadCount = 0;
        try
        {
            threadCount = Process.GetCurrentProcess().Threads.Count;
        }
        catch (Exception)
        {
        }

        try
        {
            terminalCount = chat.Terminals.ListSessions().Sessions.Count;
        }
        catch (Exception)
        {
        }

        try
        {
            mcpCount = chat.Mcp.ListMcps().Count;
        }
        catch (Exception)
        {
        }

        try
        {
            lspCount = chat.Lsp.ActiveServerCount;
        }
        catch (Exception)
        {
        }

        try
        {
            watcherPath = chat.Watcher.CurrentWorkspacePath;
        }
        catch (Exception)
        {
        }

        return new
        {
            deltaCpuMs = deltaCpu.TotalMilliseconds,
            deltaWallMs = deltaWall.TotalMilliseconds,
            singleCoreRatio = ratio,
            inFlightRpc = Volatile.Read(ref _inFlightRpcOperations),
            threadCount,
            gcHeapBytes = GC.GetTotalMemory(forceFullCollection: false),
            recentRpcMethods = SnapshotRecentRpcMethods(),
            terminalCount,
            mcpCount,
            lspCount,
            watcherPath
        };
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
                    CancelShutdown(shutdownCts);
                    return;
                case "rpc":
                {
                    Interlocked.Increment(ref _inFlightRpcOperations);
                    try
                    {
                        var connectionId = root.TryGetProperty("connectionId", out var connProp) && !string.IsNullOrWhiteSpace(connProp.GetString())
                            ? connProp.GetString()!
                            : "main";
                        var trustLevel = MapDaemonTrustLevel(root);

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
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _inFlightRpcOperations);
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

        Program.NoteRpcMethod(request.Method);
        string? currentApiBaseUrl = null;
        if (string.Equals(request.Method, "app.saveSettings", StringComparison.Ordinal))
        {
            currentApiBaseUrl = (await _tokenStore.LoadSettingsAsync(ct).ConfigureAwait(false)).ApiBaseUrl;
        }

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

internal sealed class DaemonStdinPump
{
    internal const int BlankLineWindowMs = 100;
    internal const int BlankLineBurstThreshold = 64;
    internal const int BlankLineBackoffMs = 50;
    internal const int MaxConsecutiveBlankBackoffs = 32;
    internal const int InboundChannelCapacity = 256;

    private readonly TextReader _reader;
    private readonly Action<string>? _warn;
    private readonly Func<long> _nowMs;
    private readonly Action<int> _sleep;
    private readonly Channel<string> _channel;
    private readonly Thread _thread;
    private readonly bool _readerIsBackground;
    private readonly ManualResetEventSlim _loopStarted = new(false);

    public DaemonStdinPump(TextReader reader, Action<string>? warn = null, Func<long>? nowMs = null, Action<int>? sleep = null)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _warn = warn;
        _nowMs = nowMs ?? (() => Environment.TickCount64);
        _sleep = sleep ?? Thread.Sleep;
        _channel = Channel.CreateBounded<string>(new BoundedChannelOptions(InboundChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true
        });
        _thread = new Thread(ReadLoop)
        {
            IsBackground = true,
            Name = "daemon-stdin"
        };
        _readerIsBackground = _thread.IsBackground;
        _thread.Start();
    }

    public ChannelReader<string> Reader => _channel.Reader;

    public bool ReaderIsBackground => _readerIsBackground;

    public WaitHandle LoopStarted => _loopStarted.WaitHandle;

    private void ReadLoop()
    {
        _loopStarted.Set();
        try
        {
            Pump();
            _channel.Writer.TryComplete();
        }
        catch (Exception ex)
        {
            _channel.Writer.TryComplete(ex);
        }
    }

    private void Pump()
    {
        var blankCount = 0;
        var consecutiveBackoffs = 0;
        var windowStartMs = _nowMs();

        while (true)
        {
            string? line;
            try
            {
                line = _reader.ReadLine();
            }
            catch (IOException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (line is null)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                var now = _nowMs();
                if (now - windowStartMs >= BlankLineWindowMs)
                {
                    windowStartMs = now;
                    blankCount = 0;
                }

                blankCount++;
                if (blankCount >= BlankLineBurstThreshold)
                {
                    _warn?.Invoke(
                        $"stdin blank-line burst: {blankCount} blank lines within {BlankLineWindowMs}ms; backing off {BlankLineBackoffMs}ms");
                    _sleep(BlankLineBackoffMs);
                    consecutiveBackoffs++;
                    blankCount = 0;
                    windowStartMs = _nowMs();
                    if (consecutiveBackoffs >= MaxConsecutiveBlankBackoffs)
                    {
                        return;
                    }
                }

                continue;
            }

            blankCount = 0;
            consecutiveBackoffs = 0;
            windowStartMs = _nowMs();
            try
            {
                WriteBlocking(_channel.Writer, line);
            }
            catch (ChannelClosedException)
            {
                return;
            }
        }
    }

    private static void WriteBlocking(ChannelWriter<string> writer, string line)
    {
        if (!writer.TryWrite(line))
        {
            writer.WriteAsync(line).AsTask().GetAwaiter().GetResult();
        }
    }
}

internal sealed class DaemonParentExitWatchdog
{
    private readonly int _expectedParentPid;
    private readonly Func<int> _getCurrentPpid;
    private readonly TimeSpan _interval;
    private readonly Action _onParentGone;

    public DaemonParentExitWatchdog(int expectedParentPid, Func<int> getCurrentPpid, TimeSpan interval, Action onParentGone)
    {
        if (expectedParentPid <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedParentPid));
        }

        _expectedParentPid = expectedParentPid;
        _getCurrentPpid = getCurrentPpid ?? throw new ArgumentNullException(nameof(getCurrentPpid));
        _interval = interval <= TimeSpan.Zero ? TimeSpan.FromSeconds(2) : interval;
        _onParentGone = onParentGone ?? throw new ArgumentNullException(nameof(onParentGone));
    }

    public static bool ShouldExitBecauseParentGone(int currentPpid, int expectedParentPid)
        => currentPpid == 1 || currentPpid != expectedParentPid;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_interval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                int ppid;
                try
                {
                    ppid = _getCurrentPpid();
                }
                catch (Exception)
                {
                    continue;
                }

                if (ShouldExitBecauseParentGone(ppid, _expectedParentPid))
                {
                    _onParentGone();
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}

internal static class DaemonPosixParent
{
    [DllImport("libc", EntryPoint = "getppid")]
    private static extern int LibcGetPpid();

    public static int GetParentPid()
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("getppid is only called on macOS and Linux.");
        }

        return LibcGetPpid();
    }
}
