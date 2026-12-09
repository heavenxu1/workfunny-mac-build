using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Diagnostics;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Rpc;

/// <summary>
/// Dispatches JSON-RPC 2.0 requests from the WebView2 host to Engine services.
/// </summary>
public sealed class RpcDispatcher
{
    private static readonly HashSet<string> AuditedOperationMethods = new(StringComparer.Ordinal)
    {
        "app.saveSettings",
        "app.exportDiagnostics",
        "auth.login",
        "auth.register",
        "auth.logout",
        "billing.checkin",
        "billing.redeemCode",
        "chat.createSession",
        "chat.deleteSession",
        "chat.renameSession",
        "chat.send",
        "chat.abort",
        "chat.compact",
        "chat.attachExternalFile",
        "plan.approve",
        "plan.reject",
        "hooks.trustWorkspace",
        "workspace.trust",
        "tool.confirm",
        "fs.openWorkspace",
        "fs.switchWorkspace",
        "fs.saveFile",
        "fs.undo",
        "fs.undoSnapshot",
        "editor.saveFile",
        "ext.saveMcp",
        "ext.toggleMcp",
        "ext.deleteMcp",
        "ext.importMcpJson",
        "ext.saveSkill",
        "ext.deleteSkill",
        "ext.installPlugin",
        "ext.togglePlugin",
        "ext.uninstallPlugin",
        "ext.trustPluginHooks",
        "ext.installMarketplaceItem",
        "automation.save",
        "automation.toggle",
        "automation.delete",
        "automation.runNow",
        "sandbox.approveEgressDomain",
        "terminal.create",
        "terminal.close",
    };

    private readonly record struct InFlightKey(string ConnectionId, string RequestId);

    private readonly DpapiTokenStore _store;
    private readonly CloudApiClient _cloudApi;
    private readonly SseChatService _chat;
    private readonly MarketplaceService _marketplace;
    private readonly LocalDiagnosticLogger? _logger;
    private readonly IRpcElevationConfirmService _elevationConfirm;
    private readonly bool _requireExplicitExecutionContext;
    private readonly SafePathResolver _pathResolver = new();
    private readonly ConcurrentDictionary<InFlightKey, CancellationTokenSource> _inFlightRequests = new();

    public RpcDispatcher(
        DpapiTokenStore store,
        CloudApiClient cloudApi,
        SseChatService chat,
        HttpClient? marketplaceHttp = null,
        LocalDiagnosticLogger? logger = null,
        IRpcElevationConfirmService? elevationConfirm = null,
        bool requireExplicitExecutionContext = false)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _cloudApi = cloudApi ?? throw new ArgumentNullException(nameof(cloudApi));
        _chat = chat ?? throw new ArgumentNullException(nameof(chat));
        _logger = logger;
        _elevationConfirm = elevationConfirm ?? FailClosedElevationConfirmService.Instance;
        _requireExplicitExecutionContext = requireExplicitExecutionContext;
        _marketplace = new MarketplaceService(
            marketplaceHttp ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) },
            _store,
            _chat.Mcp,
            _chat.Skills,
            _chat.Experts);
    }

    public bool TryCancelRequest(string requestId)
        => TryCancelRequest(requestId, expectedConnectionId: null);

    public bool TryCancelRequest(string requestId, string? expectedConnectionId)
    {
        if (string.IsNullOrWhiteSpace(requestId))
        {
            return false;
        }

        if (expectedConnectionId is not null)
        {
            if (string.IsNullOrWhiteSpace(expectedConnectionId))
            {
                return false;
            }

            if (_inFlightRequests.TryGetValue(new InFlightKey(expectedConnectionId, requestId), out var entryCts))
            {
                try
                {
                    entryCts.Cancel();
                    return true;
                }
                catch (ObjectDisposedException)
                {
                    return false;
                }
            }

            return false;
        }

        var anyCancelled = false;
        foreach (var kv in _inFlightRequests)
        {
            if (!string.Equals(kv.Key.RequestId, requestId, StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                kv.Value.Cancel();
                anyCancelled = true;
            }
            catch (ObjectDisposedException)
            {
            }
        }

        return anyCancelled;
    }

    public Task<string> DispatchJsonAsync(string json, CancellationToken ct = default)
        => DispatchJsonAsync(json, executionContext: null, ct);

    public async Task<string> DispatchJsonAsync(string json, RpcExecutionContext? executionContext, CancellationToken ct = default)
    {
        if (_requireExplicitExecutionContext && executionContext is null)
        {
            return JsonSerializer.Serialize(
                RpcResponse.Fail(string.Empty, "PERMISSION_DENIED", "Explicit RpcExecutionContext is required for Host/production RPC dispatch."),
                RpcJsonOptions.Default);
        }

        if (BridgeBlobUploadRegistry.TryParseCancelFrame(
                json,
                out var cancelId,
                out var cancelErrCode,
                out var cancelErrMsg))
        {
            var cancelled = TryCancelRequest(cancelId!, executionContext?.ConnectionId);
            return JsonSerializer.Serialize(
                RpcResponse.Success(cancelId!, new { cancelled }),
                RpcJsonOptions.Default);
        }

        if (!string.IsNullOrEmpty(cancelErrCode))
        {
            return JsonSerializer.Serialize(
                RpcResponse.Fail(cancelId ?? string.Empty, cancelErrCode, cancelErrMsg ?? "Invalid cancel frame."),
                RpcJsonOptions.Default);
        }

        RpcRequest? request;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                EnsureObjectHasNoDuplicateCaseInsensitiveKeys(doc.RootElement, "request");
            }
            request = doc.RootElement.Deserialize<RpcRequest>(RpcJsonOptions.Default);
        }
        catch (ArgumentException ex)
        {
            var invalid = RpcResponse.Fail(string.Empty, "INVALID_PARAMS", ex.Message);
            return JsonSerializer.Serialize(invalid, RpcJsonOptions.Default);
        }
        catch (JsonException ex)
        {
            var invalid = RpcResponse.Fail(string.Empty, "PARSE_ERROR", ex.Message);
            return JsonSerializer.Serialize(invalid, RpcJsonOptions.Default);
        }

        if (request is null || string.IsNullOrWhiteSpace(request.Id) || string.IsNullOrWhiteSpace(request.Method))
        {
            var invalid = RpcResponse.Fail(request?.Id ?? string.Empty, "INVALID_REQUEST", "Request id and method are required.");
            return JsonSerializer.Serialize(invalid, RpcJsonOptions.Default);
        }

        var response = await DispatchAsync(request, executionContext, ct).ConfigureAwait(false);
        return JsonSerializer.Serialize(response, RpcJsonOptions.Default);
    }

    public Task<RpcResponse> DispatchAsync(RpcRequest request, CancellationToken ct = default)
        => DispatchAsync(request, executionContext: null, ct);

    public async Task<RpcResponse> DispatchAsync(RpcRequest request, RpcExecutionContext? executionContext, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var sw = Stopwatch.StartNew();
        CancellationTokenSource? linkedCts = null;
        InFlightKey? inFlightKey = null;

        try
        {
            if (_requireExplicitExecutionContext && executionContext is null)
            {
                throw new UnauthorizedAccessException("Explicit RpcExecutionContext is required for Host/production RPC dispatch.");
            }

            var ctx = executionContext ?? RpcExecutionContext.Main();
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var effectiveCt = linkedCts.Token;
            if (!string.IsNullOrWhiteSpace(request.Id))
            {
                var key = new InFlightKey(ctx.ConnectionId, request.Id);
                inFlightKey = key;
                _inFlightRequests[key] = linkedCts;
            }

            string? currentApiBaseUrl = null;
            if (string.Equals(request.Method, "app.saveSettings", StringComparison.Ordinal))
            {
                currentApiBaseUrl = (await _store.LoadSettingsAsync(effectiveCt).ConfigureAwait(false)).ApiBaseUrl;
            }

            var accessEval = RpcCapabilityRegistry.EvaluateAccess(ctx, request.Method, request.Params, currentApiBaseUrl);
            if (!accessEval.IsRegistered)
            {
                throw new MissingMethodException(accessEval.DenialReason ?? $"Unknown RPC method '{request.Method}'.");
            }

            if (!accessEval.IsTrustLevelAllowed)
            {
                throw new UnauthorizedAccessException(accessEval.DenialReason ?? $"RPC method '{request.Method}' is not allowed for trust level '{ctx.TrustLevel}'.");
            }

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
                    effectiveCt).ConfigureAwait(false);
                if (!confirmed)
                {
                    sw.Stop();
                    LogRpcFailure(request, "ELEVATION_DECLINED", new UnauthorizedAccessException($"Native confirmation declined for '{request.Method}'."), sw.ElapsedMilliseconds);
                    return RpcResponse.Fail(request.Id, "ELEVATION_DECLINED", $"Native confirmation is required and was declined for '{request.Method}'.");
                }
            }

            object? result = request.Method switch
            {
                "app.getSettings" => await _store.LoadSettingsAsync(effectiveCt).ConfigureAwait(false),
                "app.saveSettings" => await _store.UpdateSettingsAsync(DeserializeOptionalParams<SaveSettingsRequest>(request.Params) ?? new SaveSettingsRequest(), effectiveCt).ConfigureAwait(false),
                "app.logClient" => LogClientEntry(DeserializeRequiredParams<ClientLogRequest>(request.Params)),
                "app.getLogsInfo" => (_logger ?? LocalDiagnosticLogger.Default).GetLogsInfo(),
                "app.exportDiagnostics" => (_logger ?? LocalDiagnosticLogger.Default).ExportDiagnosticsZip(),

                "auth.login" => await _cloudApi.LoginAsync(DeserializeRequiredParams<AuthLoginRequest>(request.Params), effectiveCt).ConfigureAwait(false),
                "auth.loginSms" => await _cloudApi.LoginWithSmsAsync(DeserializeRequiredParams<AuthSmsLoginRequest>(request.Params), effectiveCt).ConfigureAwait(false),
                "auth.sendSmsCode" => await _cloudApi.SendSmsCodeAsync(DeserializeRequiredParams<AuthSendSmsCodeRequest>(request.Params), effectiveCt).ConfigureAwait(false),
                "auth.sendEmailCode" => await _cloudApi.SendEmailCodeAsync(DeserializeRequiredParams<AuthSendEmailCodeRequest>(request.Params), effectiveCt).ConfigureAwait(false),
                "auth.resetPassword" => await _cloudApi.ResetPasswordAsync(DeserializeRequiredParams<AuthResetPasswordRequest>(request.Params), effectiveCt).ConfigureAwait(false),
                "auth.register" => await _cloudApi.RegisterAsync(DeserializeRequiredParams<AuthRegisterRequest>(request.Params), effectiveCt).ConfigureAwait(false),
                "auth.registrationConfig" or "auth.registration-config" or "auth.getRegistrationConfig" => await _cloudApi.GetRegistrationConfigAsync(effectiveCt).ConfigureAwait(false),
                "auth.me" => await _cloudApi.GetMeAsync(effectiveCt).ConfigureAwait(false),
                "auth.status" => await GetAuthStatusAsync(effectiveCt).ConfigureAwait(false),
                "auth.logout" => await LogoutAsync(effectiveCt).ConfigureAwait(false),

                "billing.summary" => await _cloudApi.GetBillingSummaryAsync(effectiveCt).ConfigureAwait(false),
                "billing.checkin" => await _cloudApi.CheckinAsync(effectiveCt).ConfigureAwait(false),
                "billing.redeemCode" => await _cloudApi.RedeemCodeAsync(DeserializeRequiredParams<BillingRedeemCodeRequest>(request.Params).Code, effectiveCt).ConfigureAwait(false),
                "billing.customerService" => await _cloudApi.GetCustomerServiceContactsAsync(effectiveCt).ConfigureAwait(false),
                "billing.models" => await _cloudApi.GetModelsAsync(effectiveCt).ConfigureAwait(false),
                "billing.transactions" => await GetBillingTransactionsAsync(DeserializeOptionalParams<BillingTransactionsRequest>(request.Params), effectiveCt).ConfigureAwait(false),
                "billing.localUsage" => _chat.ListRecentUsageLogs(DeserializeOptionalParams<LocalUsageListRequest>(request.Params)?.Limit ?? 50),

                "chat.listSessions" => _chat.ListSessions(),
                "chat.createSession" => _chat.CreateSession(DeserializeOptionalParams<ChatCreateSessionRequest>(request.Params)),
                "chat.getSession" => _chat.GetSession(DeserializeRequiredParams<ChatGetSessionRequest>(request.Params).SessionId),
                "chat.deleteSession" => new { deleted = _chat.DeleteSession(DeserializeRequiredParams<ChatDeleteSessionRequest>(request.Params).SessionId) },
                "chat.renameSession" => RenameChatSession(DeserializeRequiredParams<ChatRenameSessionRequest>(request.Params)),
                "chat.getTraces" => _chat.GetTraces(DeserializeRequiredParams<ChatGetTracesRequest>(request.Params).SessionId),
                "chat.getUsageLogs" => _chat.GetUsageLogs(DeserializeRequiredParams<ChatGetUsageLogsRequest>(request.Params).SessionId),
                "chat.send" => _chat.StartSend(DeserializeRequiredParams<ChatSendRequest>(request.Params)),
                "chat.abort" => AbortChat(DeserializeRequiredParams<ChatAbortRequest>(request.Params)),
                "chat.compact" => await _chat.CompactSessionAsync(DeserializeRequiredParams<ChatCompactRequest>(request.Params), effectiveCt).ConfigureAwait(false),

                "plan.approve" => _chat.ApprovePlan(DeserializeRequiredParams<PlanApproveRequest>(request.Params)),
                "plan.reject" => _chat.RejectPlan(DeserializeRequiredParams<PlanRejectRequest>(request.Params)),
                "plan.get" => _chat.GetLatestPlan(DeserializeRequiredParams<PlanGetRequest>(request.Params).SessionId),

                "hooks.trustWorkspace" => await _chat.TrustWorkspaceHooksAsync(DeserializeRequiredParams<TrustWorkspaceHooksRequest>(request.Params), effectiveCt).ConfigureAwait(false),
                "hooks.getWorkspaceStatus" => await _chat.LoadWorkspaceHooksAsync(DeserializeOptionalParams<FsOpenWorkspaceRequest>(request.Params)?.Path ?? _chat.ActiveWorkspacePath, effectiveCt).ConfigureAwait(false),
                "workspace.trust" => await _chat.TrustWorkspaceAsync(DeserializeRequiredParams<WorkspaceTrustRequest>(request.Params), effectiveCt).ConfigureAwait(false),
                "workspace.getTrustStatus" => _chat.GetWorkspaceTrustStatus(ExtractOptionalWorkspacePath(request.Params)),

                "tool.confirm" => ConfirmTool(DeserializeRequiredParams<ToolConfirmRequest>(request.Params)),

                "fs.listWorkspaces" => _chat.ListWorkspaces(),
                "fs.openWorkspace" => await OpenWorkspaceSafeAsync(DeserializeRequiredParams<FsOpenWorkspaceRequest>(request.Params).Path, effectiveCt).ConfigureAwait(false),
                "fs.switchWorkspace" => await SwitchWorkspaceSafeAsync(DeserializeRequiredParams<FsSwitchWorkspaceRequest>(request.Params).WorkspaceId, effectiveCt).ConfigureAwait(false),
                "fs.deleteWorkspace" => new { deleted = _chat.DeleteWorkspace(DeserializeRequiredParams<FsSwitchWorkspaceRequest>(request.Params).WorkspaceId) },
                "fs.listDir" => ListDir(DeserializeOptionalParams<FsListDirRequest>(request.Params), ctx),
                "fs.findFiles" => FindFiles(DeserializeOptionalParams<FsFindFilesRequest>(request.Params), ctx),
                "fs.readFile" => ReadFile(DeserializeRequiredParams<FsReadFileRequest>(request.Params), ctx),
                "fs.saveFile" => SaveFile(DeserializeRequiredParams<FsSaveFileRequest>(request.Params), ctx),
                "fs.undo" => UndoFile(DeserializeRequiredParams<FsUndoRequest>(request.Params), ctx),
                "fs.undoSnapshot" => UndoSnapshotSafe(DeserializeRequiredParams<FsUndoSnapshotRequest>(request.Params), ctx),
                "editor.openFile" => EditorOpenFile(DeserializeRequiredParams<EditorOpenFileRequest>(request.Params), ctx),
                "editor.saveFile" => EditorSaveFile(DeserializeRequiredParams<EditorSaveFileRequest>(request.Params), ctx),
                "editor.stat" => EditorStat(DeserializeRequiredParams<EditorStatRequest>(request.Params), ctx),
                "editor.getDiffPreview" => await EditorGetDiffPreviewAsync(DeserializeRequiredParams<EditorDiffPreviewRequest>(request.Params), ctx, effectiveCt).ConfigureAwait(false),
                "lsp.didOpen" => await _chat.LspTools.DidOpenAsync(RequireWorkspaceRoot(), DeserializeRequiredParams<LspDidOpenRequest>(request.Params), effectiveCt).ConfigureAwait(false),
                "lsp.didChange" => await _chat.LspTools.DidChangeAsync(RequireWorkspaceRoot(), DeserializeRequiredParams<LspDidChangeRequest>(request.Params), effectiveCt).ConfigureAwait(false),
                "lsp.didClose" => await _chat.LspTools.DidCloseAsync(RequireWorkspaceRoot(), DeserializeRequiredParams<LspDidCloseRequest>(request.Params), effectiveCt).ConfigureAwait(false),
                "lsp.diagnostics" => await LspDiagnosticsAsync(DeserializeRequiredParams<LspDiagnosticsRequest>(request.Params), effectiveCt).ConfigureAwait(false),
                "lsp.definition" => await LspDefinitionAsync(DeserializeRequiredParams<LspPositionRequest>(request.Params), effectiveCt).ConfigureAwait(false),
                "lsp.references" => await LspReferencesAsync(DeserializeRequiredParams<LspPositionRequest>(request.Params), effectiveCt).ConfigureAwait(false),
                "lsp.hover" => await LspHoverAsync(DeserializeRequiredParams<LspPositionRequest>(request.Params), effectiveCt).ConfigureAwait(false),
                "lsp.symbols" => await LspSymbolsAsync(DeserializeOptionalParams<LspSymbolsRequest>(request.Params), effectiveCt).ConfigureAwait(false),
                "lsp.completion" => await _chat.LspTools.CompletionAsync(RequireWorkspaceRoot(), DeserializeRequiredParams<LspCompletionRequest>(request.Params), effectiveCt).ConfigureAwait(false),
                "lsp.status" => _chat.LspTools.GetStatus(_chat.ActiveWorkspacePath),

                "ext.listMcps" => _chat.Mcp.ListMcps(),
                "ext.saveMcp" => SaveMcpAndRefresh(DeserializeRequiredParams<McpSaveRequest>(request.Params)),
                "ext.toggleMcp" => ToggleMcp(DeserializeRequiredParams<McpToggleRequest>(request.Params)),
                "ext.deleteMcp" => _chat.Mcp.DeleteMcp(DeserializeRequiredParams<McpNameRequest>(request.Params).Name),
                "ext.importMcpJson" => ImportMcpJsonAndRefresh(DeserializeRequiredParams<McpImportJsonRequest>(request.Params).Json),
                "ext.testMcp" => await _chat.Mcp.TestMcpAsync(DeserializeRequiredParams<McpNameRequest>(request.Params).Name, effectiveCt).ConfigureAwait(false),

                "ext.listSkills" => _chat.Skills.ListSkills(),
                "ext.getSkillContent" => _chat.Skills.GetSkillContent(DeserializeRequiredParams<SkillNameRequest>(request.Params).Name),
                "ext.saveSkill" => _chat.Skills.SaveSkill(DeserializeRequiredParams<SkillSaveRequest>(request.Params)),
                "ext.deleteSkill" => new { deleted = _chat.Skills.DeleteSkill(DeserializeRequiredParams<SkillNameRequest>(request.Params).Name) },

                "ext.listExperts" => _chat.Experts.ListExperts(),
                "ext.listCustomAgents" => ListCustomAgents(DeserializeOptionalParams<CustomAgentListRequest>(request.Params)),
                "ext.saveCustomAgent" => SaveCustomAgent(DeserializeRequiredParams<CustomAgentSaveRequest>(request.Params)),
                "ext.deleteCustomAgent" => new { deleted = DeleteCustomAgent(DeserializeRequiredParams<CustomAgentDeleteRequest>(request.Params)) },
                "ext.saveExpert" => _chat.Experts.SaveExpert(DeserializeRequiredParams<ExpertSaveRequest>(request.Params)),
                "ext.deleteExpert" => new { deleted = _chat.Experts.DeleteExpert(DeserializeRequiredParams<ExpertDeleteRequest>(request.Params).Id) },
                "ext.listExpertSeeds" => ListExpertSeeds(DeserializeOptionalParams<ExpertSeedListRequest>(request.Params)),
                "ext.getExpertSeedCategories" => _chat.Experts.GetSeedCategories(),
                "ext.installExpertSeed" or "ext.installSeedExpert" => InstallExpertSeed(DeserializeRequiredParams<ExpertSeedInstallRequest>(request.Params)),

                "ext.getMarketplace" => await _marketplace.GetItemsAsync(effectiveCt).ConfigureAwait(false),
                "ext.installMarketplaceItem" => await _marketplace.InstallItemAsync(DeserializeRequiredParams<MarketplaceInstallRequest>(request.Params).Id, effectiveCt).ConfigureAwait(false),

                "memory.list" => _chat.Memory.List(),
                "memory.save" => _chat.Memory.Save(DeserializeRequiredParams<MemorySaveRequest>(request.Params)),
                "memory.delete" => new { deleted = _chat.Memory.Delete(DeserializeRequiredParams<MemoryDeleteRequest>(request.Params).Id) },
                "memory.search" => _chat.Memory.Search(DeserializeOptionalParams<MemorySearchRequest>(request.Params) ?? new MemorySearchRequest()),

                "knowledge.list" => _chat.Knowledge.List(),
                "knowledge.indexFolder" => IndexKnowledgeFolder(DeserializeOptionalParams<KnowledgeIndexFolderRequest>(request.Params), ctx),
                "knowledge.search" => await SearchKnowledgeAsync(DeserializeRequiredParams<KnowledgeSearchRequest>(request.Params), effectiveCt).ConfigureAwait(false),
                "knowledge.delete" => new { deleted = _chat.Knowledge.Delete(DeserializeRequiredParams<KnowledgeDeleteRequest>(request.Params).DocId) },

                "automation.list" => _chat.Automations.List(),
                "automation.save" => _chat.Automations.Save(DeserializeRequiredParams<AutomationSaveRequest>(request.Params)),
                "automation.toggle" => ToggleAutomation(DeserializeRequiredParams<AutomationToggleRequest>(request.Params)),
                "automation.delete" => new { deleted = _chat.Automations.Delete(DeserializeRequiredParams<AutomationIdRequest>(request.Params).Id) },
                "automation.runNow" => await _chat.Automations.RunNowAsync(DeserializeRequiredParams<AutomationIdRequest>(request.Params).Id, effectiveCt).ConfigureAwait(false),
                "automation.listRuns" => _chat.Automations.ListRuns(DeserializeRequiredParams<AutomationIdRequest>(request.Params).Id),

                "model.status" => _chat.Models.ListStatuses(),
                "model.download" => await DownloadModelAsync(DeserializeRequiredParams<ModelDownloadRequest>(request.Params), effectiveCt).ConfigureAwait(false),
                "ocr.recognize" => await RecognizeOcrAsync(DeserializeRequiredParams<OcrRecognizeRequest>(request.Params), ctx, effectiveCt).ConfigureAwait(false),

                "chat.attachExternalFile" => AttachExternalFile(DeserializeRequiredParams<AttachExternalFileRequest>(request.Params), ctx),
                "chat.answerQuestion" or "chat.answerUserQuestion" => new
                {
                    submitted = _chat.AskUserBroker.SubmitAnswer(
                        DeserializeRequiredParams<UserQuestionAnswerRequest>(request.Params),
                        ExtractValidatedOptionalSessionId(request.Params))
                },
                "browser.completeHandoff" => new
                {
                    completed = _chat.Browser.CompleteHandoff(
                        DeserializeRequiredParams<BrowserHandoffCompleteRequest>(request.Params),
                        ExtractValidatedOptionalSessionId(request.Params))
                },

                "ext.listQuickCommands" => ListQuickCommands(DeserializeOptionalParams<QuickCommandListRequest>(request.Params)),
                "ext.listPlugins" => _chat.Plugins.ListPlugins(),
                "ext.installPlugin" => await InstallPluginAsync(DeserializeRequiredParams<PluginInstallRequest>(request.Params), effectiveCt).ConfigureAwait(false),
                "ext.togglePlugin" => await TogglePluginAsync(DeserializeRequiredParams<PluginToggleRequest>(request.Params), effectiveCt).ConfigureAwait(false),
                "ext.uninstallPlugin" => await UninstallPluginAsync(DeserializeRequiredParams<PluginIdRequest>(request.Params), effectiveCt).ConfigureAwait(false),
                "ext.trustPluginHooks" => await TrustPluginHooksAsync(DeserializeRequiredParams<PluginTrustHooksRequest>(request.Params), effectiveCt).ConfigureAwait(false),

                "sandbox.status" => _chat.GetSandboxStatus(ExtractValidatedOptionalSessionId(request.Params)),
                "sandbox.approveEgressDomain" => ApproveSandboxEgressDomain(request.Params),

                "terminal.create" => CreateTerminalSession(DeserializeOptionalParams<TerminalCreateRequest>(request.Params)),
                "terminal.write" => WriteTerminalSession(DeserializeRequiredParams<TerminalWriteRequest>(request.Params)),
                "terminal.resize" => ResizeTerminalSession(DeserializeRequiredParams<TerminalResizeRequest>(request.Params)),
                "terminal.close" => CloseTerminalSession(DeserializeRequiredParams<TerminalCloseRequest>(request.Params)),
                "terminal.list" => _chat.Terminals.ListSessions(),
                "terminal.getSnapshot" => _chat.Terminals.GetSnapshot(DeserializeRequiredParams<TerminalSnapshotRequest>(request.Params).SessionId),

                _ => throw new MissingMethodException($"Unknown RPC method '{request.Method}'.")
            };

            sw.Stop();
            if (_logger is not null && AuditedOperationMethods.Contains(request.Method))
            {
                _logger.Info("op.rpc", $"{request.Method} succeeded", new { method = request.Method, requestId = request.Id, durationMs = sw.ElapsedMilliseconds });
            }

            return RpcResponse.Success(request.Id, result);
        }
        catch (OperationCanceledException) when (linkedCts is not null && linkedCts.IsCancellationRequested)
        {
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            var cancelEx = new OperationCanceledException($"Request '{request.Id}' was cancelled.");
            LogRpcFailure(request, "CANCELLED", cancelEx, sw.ElapsedMilliseconds);
            return RpcResponse.Fail(request.Id, "CANCELLED", "Request was cancelled.");
        }
        catch (RpcCodedException ex)
        {
            LogRpcFailure(request, ex.ErrorCode, ex, sw.ElapsedMilliseconds);
            return RpcResponse.Fail(request.Id, ex.ErrorCode, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            LogRpcFailure(request, "PERMISSION_DENIED", ex, sw.ElapsedMilliseconds);
            return RpcResponse.Fail(request.Id, "PERMISSION_DENIED", ex.Message);
        }
        catch (MissingMethodException ex)
        {
            LogRpcFailure(request, "METHOD_NOT_FOUND", ex, sw.ElapsedMilliseconds);
            return RpcResponse.Fail(request.Id, "METHOD_NOT_FOUND", ex.Message);
        }
        catch (CloudApiException ex)
        {
            LogRpcFailure(request, ex.ErrorCode, ex, sw.ElapsedMilliseconds);
            return RpcResponse.Fail(request.Id, ex.ErrorCode, ex.Message);
        }
        catch (KeyNotFoundException ex)
        {
            LogRpcFailure(request, "NOT_FOUND", ex, sw.ElapsedMilliseconds);
            return RpcResponse.Fail(request.Id, "NOT_FOUND", ex.Message);
        }
        catch (FileNotFoundException ex)
        {
            LogRpcFailure(request, "NOT_FOUND", ex, sw.ElapsedMilliseconds);
            return RpcResponse.Fail(request.Id, "NOT_FOUND", ex.Message);
        }
        catch (DirectoryNotFoundException ex)
        {
            LogRpcFailure(request, "NOT_FOUND", ex, sw.ElapsedMilliseconds);
            return RpcResponse.Fail(request.Id, "NOT_FOUND", ex.Message);
        }
        catch (ArgumentException ex)
        {
            LogRpcFailure(request, "INVALID_PARAMS", ex, sw.ElapsedMilliseconds);
            return RpcResponse.Fail(request.Id, "INVALID_PARAMS", ex.Message);
        }
        catch (JsonException ex)
        {
            LogRpcFailure(request, "INVALID_PARAMS", ex, sw.ElapsedMilliseconds);
            return RpcResponse.Fail(request.Id, "INVALID_PARAMS", ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            LogRpcFailure(request, "INVALID_STATE", ex, sw.ElapsedMilliseconds);
            return RpcResponse.Fail(request.Id, "INVALID_STATE", ex.Message);
        }
        catch (Exception ex)
        {
            LogRpcFailure(request, "INTERNAL_ERROR", ex, sw.ElapsedMilliseconds, includeStack: true);
            return RpcResponse.Fail(request.Id, "INTERNAL_ERROR", ex.Message);
        }
        finally
        {
            if (inFlightKey is { } key && linkedCts is not null)
            {
                _inFlightRequests.TryRemove(new KeyValuePair<InFlightKey, CancellationTokenSource>(key, linkedCts));
            }
            linkedCts?.Dispose();
        }
    }

    private object LogClientEntry(ClientLogRequest req)
    {
        (_logger ?? LocalDiagnosticLogger.Default).LogClient(req);
        return new { logged = true };
    }

    private ChatSessionDto RenameChatSession(ChatRenameSessionRequest req)
        => _chat.RenameSession(req.SessionId, req.Title);

    private void LogRpcFailure(RpcRequest request, string errorCode, Exception ex, long durationMs, bool includeStack = false)
    {
        if (_logger is null || string.Equals(request.Method, "app.logClient", StringComparison.Ordinal))
        {
            return;
        }

        if (includeStack)
        {
            _logger.Error("rpc.error", $"{request.Method} failed ({errorCode}): {ex.Message}", ex, new { method = request.Method, requestId = request.Id, errorCode, durationMs });
        }
        else
        {
            _logger.Warn("rpc.warn", $"{request.Method} failed ({errorCode}): {ex.Message}", new { method = request.Method, requestId = request.Id, errorCode, durationMs });
        }
    }

    private Task<WorkspaceDto> OpenWorkspaceSafeAsync(string path, CancellationToken ct)
    {
        var resolved = _pathResolver.ResolveAndClassify(path, workspaceRoot: null);
        if (resolved.IsL0Forbidden || resolved.IsUnresolvableReparsePoint || resolved.Zone == PathZone.L0Forbidden)
        {
            throw new UnauthorizedAccessException(resolved.ForbiddenReason ?? $"Opening L0 forbidden path '{path}' as workspace is denied.");
        }

        return _chat.OpenWorkspaceAsync(resolved.CanonicalPath, ct);
    }

    private Task<WorkspaceDto> SwitchWorkspaceSafeAsync(string workspaceId, CancellationToken ct)
    {
        var existing = _chat.ListWorkspaces().FirstOrDefault(w => string.Equals(w.Id, workspaceId, StringComparison.Ordinal));
        if (existing is not null)
        {
            var resolved = _pathResolver.ResolveAndClassify(existing.Path, workspaceRoot: null);
            if (resolved.IsL0Forbidden || resolved.IsUnresolvableReparsePoint || resolved.Zone == PathZone.L0Forbidden)
            {
                throw new UnauthorizedAccessException(resolved.ForbiddenReason ?? $"Switching to L0 forbidden workspace '{existing.Path}' is denied.");
            }
        }

        return _chat.SwitchWorkspaceAsync(workspaceId, ct);
    }

    private string RequireWorkspaceRoot()
    {
        var path = _chat.ActiveWorkspacePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("No active workspace is open.");
        }
        return path;
    }

    private FsListDirResult ListDir(FsListDirRequest? req, RpcExecutionContext ctx)
    {
        var hasGrant = !string.IsNullOrWhiteSpace(req?.GrantToken);
        var workspaceRoot = hasGrant ? _chat.ActiveWorkspacePath : RequireWorkspaceRoot();
        var rawPath = string.IsNullOrWhiteSpace(req?.Path) && !hasGrant ? "." : req?.Path;
        _chat.GrantTokens.ValidateAndResolveAccess(rawPath, workspaceRoot, req?.GrantToken, ctx.ConnectionId, isWrite: false, out var canonicalDir);
        var effectiveRoot = !string.IsNullOrWhiteSpace(workspaceRoot) &&
            (!hasGrant || _pathResolver.ResolveAndClassify(canonicalDir, workspaceRoot).Zone == PathZone.L1Workspace)
            ? workspaceRoot!
            : canonicalDir;
        return _chat.FileTools.ListDir(effectiveRoot, canonicalDir);
    }

    private FsFindFilesResult FindFiles(FsFindFilesRequest? req, RpcExecutionContext ctx)
    {
        var workspaceRoot = RequireWorkspaceRoot();
        _chat.GrantTokens.ValidateAndResolveAccess(".", workspaceRoot, grantToken: null, ctx.ConnectionId, isWrite: false, out var canonicalRoot);
        return _chat.FileTools.FindFiles(canonicalRoot, req?.Query, req?.MaxResults ?? 200);
    }

    private FsReadFileResult ReadFile(FsReadFileRequest req, RpcExecutionContext ctx)
    {
        var hasGrant = !string.IsNullOrWhiteSpace(req.GrantToken);
        var workspaceRoot = hasGrant ? _chat.ActiveWorkspacePath : RequireWorkspaceRoot();
        _chat.GrantTokens.ValidateAndResolveAccess(req.Path, workspaceRoot, req.GrantToken, ctx.ConnectionId, isWrite: false, out var canonicalPath);
        var effectiveRoot = !string.IsNullOrWhiteSpace(workspaceRoot) ? workspaceRoot! : (Path.GetDirectoryName(canonicalPath) ?? canonicalPath);
        return _chat.FileTools.ReadFile(effectiveRoot, canonicalPath, req.StartLine, req.LineCount);
    }

    private FsSaveFileResult SaveFile(FsSaveFileRequest req, RpcExecutionContext ctx)
    {
        var hasGrant = !string.IsNullOrWhiteSpace(req.GrantToken);
        var workspaceRoot = hasGrant ? _chat.ActiveWorkspacePath : RequireWorkspaceRoot();
        _chat.GrantTokens.ValidateAndResolveAccess(req.Path, workspaceRoot, req.GrantToken, ctx.ConnectionId, isWrite: true, out var canonicalPath);
        var effectiveRoot = !string.IsNullOrWhiteSpace(workspaceRoot) ? workspaceRoot! : (Path.GetDirectoryName(canonicalPath) ?? canonicalPath);
        return _chat.FileTools.WriteFile(effectiveRoot, canonicalPath, req.Content);
    }

    private FsUndoResult UndoFile(FsUndoRequest req, RpcExecutionContext ctx)
    {
        var hasGrant = !string.IsNullOrWhiteSpace(req.GrantToken);
        var workspaceRoot = hasGrant ? _chat.ActiveWorkspacePath : RequireWorkspaceRoot();
        _chat.GrantTokens.ValidateAndResolveAccess(req.Path, workspaceRoot, req.GrantToken, ctx.ConnectionId, isWrite: true, out var canonicalPath);
        var effectiveRoot = !string.IsNullOrWhiteSpace(workspaceRoot) ? workspaceRoot! : (Path.GetDirectoryName(canonicalPath) ?? canonicalPath);
        return _chat.FileTools.Undo(effectiveRoot, canonicalPath);
    }

    private FsUndoSnapshotResultDto UndoSnapshotSafe(FsUndoSnapshotRequest req, RpcExecutionContext ctx)
    {
        var snapPath = _chat.FileTools.GetSnapshotFilePath(req.SnapshotId);
        if (!string.IsNullOrWhiteSpace(snapPath))
        {
            _chat.GrantTokens.ValidateAndResolveAccess(snapPath, RequireWorkspaceRoot(), grantToken: null, ctx.ConnectionId, isWrite: true, out _);
        }

        return _chat.FileTools.UndoSnapshot(req.SnapshotId);
    }

    private EditorOpenFileResult EditorOpenFile(EditorOpenFileRequest req, RpcExecutionContext ctx)
    {
        var hasGrant = !string.IsNullOrWhiteSpace(req.GrantToken);
        var workspaceRoot = hasGrant ? _chat.ActiveWorkspacePath : RequireWorkspaceRoot();
        _chat.GrantTokens.ValidateAndResolveAccess(req.Path, workspaceRoot, req.GrantToken, ctx.ConnectionId, isWrite: false, out var canonicalPath);
        var effectiveRoot = !string.IsNullOrWhiteSpace(workspaceRoot) ? workspaceRoot! : (Path.GetDirectoryName(canonicalPath) ?? canonicalPath);
        return _chat.Editor.OpenFile(effectiveRoot, canonicalPath);
    }

    private EditorSaveFileResult EditorSaveFile(EditorSaveFileRequest req, RpcExecutionContext ctx)
    {
        var hasGrant = !string.IsNullOrWhiteSpace(req.GrantToken);
        var workspaceRoot = hasGrant ? _chat.ActiveWorkspacePath : RequireWorkspaceRoot();
        _chat.GrantTokens.ValidateAndResolveAccess(req.Path, workspaceRoot, req.GrantToken, ctx.ConnectionId, isWrite: true, out var canonicalPath);
        var effectiveRoot = !string.IsNullOrWhiteSpace(workspaceRoot) ? workspaceRoot! : (Path.GetDirectoryName(canonicalPath) ?? canonicalPath);
        return _chat.Editor.SaveFile(
            effectiveRoot,
            canonicalPath,
            req.Content,
            req.Encoding,
            req.HasBom,
            req.Eol,
            req.ExpectedEtag,
            "user_save"); // Always lock RPC editor saves to user_save so clients cannot forge agent snapshots.
    }

    private EditorStatResult EditorStat(EditorStatRequest req, RpcExecutionContext ctx)
    {
        if (req.Paths is null)
        {
            throw new ArgumentException("Paths list is required for editor.stat.");
        }

        var items = new List<EditorStatItemDto>(req.Paths.Count);
        foreach (var rawPath in req.Paths)
        {
            string? itemGrant = null;
            if (req.GrantTokens is not null && req.GrantTokens.TryGetValue(rawPath, out var perItem))
            {
                itemGrant = perItem;
            }
            else
            {
                itemGrant = req.GrantToken;
            }

            var hasGrant = !string.IsNullOrWhiteSpace(itemGrant);
            var workspaceRoot = hasGrant ? _chat.ActiveWorkspacePath : RequireWorkspaceRoot();
            _chat.GrantTokens.ValidateAndResolveAccess(rawPath, workspaceRoot, itemGrant, ctx.ConnectionId, isWrite: false, out var canonicalPath);
            items.Add(_chat.Editor.StatFile(canonicalPath));
        }

        return new EditorStatResult(items);
    }

    private Task<EditorDiffPreviewResult> EditorGetDiffPreviewAsync(EditorDiffPreviewRequest req, RpcExecutionContext ctx, CancellationToken ct)
        => _chat.Editor.GetDiffPreviewAsync(_chat.ActiveWorkspacePath, req, ctx.ConnectionId, ct);

    private Task<LspDiagnosticsResult> LspDiagnosticsAsync(LspDiagnosticsRequest req, CancellationToken ct)
        => _chat.LspTools.DiagnosticsAsync(RequireWorkspaceRoot(), req.Path, req.PreviousResultId, ct);

    private Task<LspLocationsResult> LspDefinitionAsync(LspPositionRequest req, CancellationToken ct)
        => _chat.LspTools.DefinitionAsync(RequireWorkspaceRoot(), req.Path, req.Line, req.Character, ct);

    private Task<LspLocationsResult> LspReferencesAsync(LspPositionRequest req, CancellationToken ct)
        => _chat.LspTools.ReferencesAsync(RequireWorkspaceRoot(), req.Path, req.Line, req.Character, req.IncludeDeclaration, ct);

    private Task<LspHoverResult> LspHoverAsync(LspPositionRequest req, CancellationToken ct)
        => _chat.LspTools.HoverAsync(RequireWorkspaceRoot(), req.Path, req.Line, req.Character, ct);

    private Task<LspSymbolsResult> LspSymbolsAsync(LspSymbolsRequest? req, CancellationToken ct)
        => _chat.LspTools.SymbolsAsync(RequireWorkspaceRoot(), req?.Path, req?.Query, ct);

    private static string? ExtractOptionalWorkspacePath(JsonElement? element)
    {
        if (element is null || element.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        EnsureNoDuplicateCaseInsensitiveJsonKeys(element.Value, "params");
        if (element.Value.ValueKind == JsonValueKind.Object)
        {
            if (element.Value.TryGetProperty("workspacePath", out var wp) && wp.ValueKind == JsonValueKind.String)
            {
                return wp.GetString();
            }
            if (element.Value.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String)
            {
                return p.GetString();
            }
        }
        return null;
    }

    private AttachExternalFileResult AttachExternalFile(AttachExternalFileRequest req, RpcExecutionContext ctx)
        => _chat.AttachExternalFileToSession(req.SessionId, req.GrantToken, ctx.ConnectionId);

    private object ConfirmTool(ToolConfirmRequest req)
        => new { resolved = _chat.Guard.ResolveConfirmation(req.RequestId, req.Approved, req.Scope, req.SelectedRule, req.DenyFeedback) };

    private Task<BillingTransactionsPageDto> GetBillingTransactionsAsync(BillingTransactionsRequest? req, CancellationToken ct)
        => _cloudApi.GetBillingTransactionsAsync(req?.Limit ?? 20, req?.Offset ?? 0, ct);

    private IReadOnlyList<ExpertSeedDto> ListExpertSeeds(ExpertSeedListRequest? req)
        => _chat.Experts.ListSeedExperts(req?.Category, req?.Query);

    private IReadOnlyList<CustomAgentDto> ListCustomAgents(CustomAgentListRequest? req)
        => _chat.Experts.ListCustomAgents(string.IsNullOrWhiteSpace(req?.WorkspaceRoot) ? _chat.ActiveWorkspacePath : req.WorkspaceRoot);

    private CustomAgentDto SaveCustomAgent(CustomAgentSaveRequest req)
        => _chat.Experts.SaveCustomAgent(req, _chat.ActiveWorkspacePath);

    private bool DeleteCustomAgent(CustomAgentDeleteRequest req)
        => _chat.Experts.DeleteCustomAgent(req, _chat.ActiveWorkspacePath);

    private ExpertDto InstallExpertSeed(ExpertSeedInstallRequest req)
        => _chat.Plugins.InstallSeedExpertWithRecommendedSkills(req.SeedId, req.CloneForEdit);

    private IReadOnlyList<McpServerConfigDto> SaveMcpAndRefresh(McpSaveRequest req)
    {
        var list = _chat.Mcp.SaveMcp(req);
        _ = _chat.Mcp.StartBackgroundCatalogRefresh();
        return list;
    }

    private IReadOnlyList<McpServerConfigDto> ImportMcpJsonAndRefresh(string json)
    {
        var list = _chat.Mcp.ImportMcpJson(json);
        _ = _chat.Mcp.StartBackgroundCatalogRefresh();
        return list;
    }

    private IReadOnlyList<McpServerConfigDto> ToggleMcp(McpToggleRequest req)
    {
        var list = _chat.Mcp.ToggleMcp(req.Name, req.Enabled);
        if (req.Enabled)
        {
            _ = _chat.Mcp.StartBackgroundCatalogRefresh();
        }
        return list;
    }

    private static string? ExtractValidatedOptionalSessionId(JsonElement? element)
    {
        if (element is null || element.Value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        EnsureNoDuplicateCaseInsensitiveJsonKeys(element.Value, "params");

        if (!element.Value.TryGetProperty("sessionId", out var sidEl) ||
            sidEl.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (sidEl.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException("Invalid 'sessionId' parameter type.");
        }

        var sid = sidEl.GetString()?.Trim();
        if (string.IsNullOrWhiteSpace(sid))
        {
            throw new ArgumentException("Provided 'sessionId' cannot be empty.");
        }

        return sid;
    }

    private SandboxStatusDto ApproveSandboxEgressDomain(JsonElement? paramsElement)
    {
        var req = DeserializeRequiredParams<SandboxApproveEgressDomainRequest>(paramsElement);
        var sid = ExtractValidatedOptionalSessionId(paramsElement) ?? req.SessionId;
        return _chat.ApproveSandboxEgressDomain(req.Host, sid);
    }

    private KnowledgeIndexResultDto IndexKnowledgeFolder(KnowledgeIndexFolderRequest? req, RpcExecutionContext ctx)
    {
        var workspaceRoot = RequireWorkspaceRoot();
        var targetFolder = string.IsNullOrWhiteSpace(req?.FolderPath) ? workspaceRoot : req.FolderPath;
        _chat.GrantTokens.ValidateAndResolveAccess(targetFolder, workspaceRoot, grantToken: null, ctx.ConnectionId, isWrite: false, out var canonicalFolder);
        return _chat.Knowledge.IndexFolder(canonicalFolder, req?.WorkspaceId);
    }

    private Task<IReadOnlyList<KnowledgeSearchHitDto>> SearchKnowledgeAsync(KnowledgeSearchRequest req, CancellationToken ct)
        => _chat.Knowledge.SearchHybridAsync(req.Query, req.Limit, null, ct);

    private AutomationDto ToggleAutomation(AutomationToggleRequest req)
        => _chat.Automations.Toggle(req.Id, req.Enabled);

    private async Task<ModelStatusDto> DownloadModelAsync(ModelDownloadRequest req, CancellationToken ct)
    {
        var settings = await _store.LoadSettingsAsync(ct).ConfigureAwait(false);
        await _chat.Models.EnsureModelAsync(
            req.ModelId,
            settings.ApiBaseUrl,
            progress => _chat.Emit("model.downloadProgress", progress),
            ct).ConfigureAwait(false);
        return _chat.Models.GetStatus(req.ModelId);
    }

    private async Task<OcrResultDto> RecognizeOcrAsync(OcrRecognizeRequest req, RpcExecutionContext ctx, CancellationToken ct)
    {
        var settings = await _store.LoadSettingsAsync(ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(req.ImageDataUrl))
        {
            return await _chat.Ocr.RecognizeDataUrlAsync(
                req.ImageDataUrl,
                req.AutoDownloadModel,
                settings.ApiBaseUrl,
                progress => _chat.Emit("model.downloadProgress", progress),
                ct).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(req.Path))
        {
            _chat.GrantTokens.ValidateAndResolveAccess(req.Path, RequireWorkspaceRoot(), grantToken: null, ctx.ConnectionId, isWrite: false, out var fullPath);
            return await _chat.Ocr.RecognizeImageFileAsync(
                fullPath,
                req.AutoDownloadModel,
                settings.ApiBaseUrl,
                progress => _chat.Emit("model.downloadProgress", progress),
                ct).ConfigureAwait(false);
        }

        throw new ArgumentException("Either 'path' or 'imageDataUrl' is required for ocr.recognize.");
    }

    private async Task<AuthStatusDto> GetAuthStatusAsync(CancellationToken ct)
    {
        var session = await _store.LoadSessionAsync(ct).ConfigureAwait(false);
        return session is null
            ? new AuthStatusDto(false, null)
            : new AuthStatusDto(true, session.User);
    }

    private async Task<object> LogoutAsync(CancellationToken ct)
    {
        await _cloudApi.LogoutServerBestEffortAsync(ct).ConfigureAwait(false);
        _store.ClearSession();
        return new { loggedOut = true };
    }

    private object AbortChat(ChatAbortRequest req)
        => new { aborted = _chat.Abort(req.SessionId, req.TurnId) };

    private TerminalSessionDto CreateTerminalSession(TerminalCreateRequest? req)
        => _chat.Terminals.CreateSession(RequireWorkspaceRoot(), req);

    private object WriteTerminalSession(TerminalWriteRequest req)
    {
        _chat.Terminals.Write(req.SessionId, req.Data);
        return new { written = true };
    }

    private object ResizeTerminalSession(TerminalResizeRequest req)
    {
        _chat.Terminals.Resize(req.SessionId, req.Cols, req.Rows);
        return new { resized = true };
    }

    private object CloseTerminalSession(TerminalCloseRequest req)
        => new { closed = _chat.Terminals.Close(req.SessionId) };

    private IReadOnlyList<QuickCommandDto> ListQuickCommands(QuickCommandListRequest? req)
        => _chat.QuickCommands.ListCommands(req?.Category, req?.SubCategory, req?.Query);

    private async Task<CapabilityPackInfoDto> InstallPluginAsync(PluginInstallRequest req, CancellationToken ct)
    {
        CapabilityPackInfoDto info;
        if (!string.IsNullOrWhiteSpace(req.BuiltInPackId))
        {
            info = _chat.Plugins.InstallBuiltInPack(req.BuiltInPackId);
        }
        else if (!string.IsNullOrWhiteSpace(req.SourceDir))
        {
            info = _chat.Plugins.InstallFromDirectory(req.SourceDir);
        }
        else
        {
            throw new ArgumentException("Either 'builtInPackId' or 'sourceDir' is required for ext.installPlugin.");
        }

        await _chat.RefreshPluginHooksAsync(ct).ConfigureAwait(false);
        return info;
    }

    private async Task<CapabilityPackInfoDto> TogglePluginAsync(PluginToggleRequest req, CancellationToken ct)
    {
        var info = _chat.Plugins.TogglePlugin(req.Id, req.Enabled);
        await _chat.RefreshPluginHooksAsync(ct).ConfigureAwait(false);
        return info;
    }

    private async Task<object> UninstallPluginAsync(PluginIdRequest req, CancellationToken ct)
    {
        var uninstalled = _chat.Plugins.UninstallPlugin(req.Id);
        await _chat.RefreshPluginHooksAsync(ct).ConfigureAwait(false);
        return new { uninstalled };
    }

    private async Task<CapabilityPackInfoDto> TrustPluginHooksAsync(PluginTrustHooksRequest req, CancellationToken ct)
    {
        var info = await _chat.Plugins.TrustPluginHooksAsync(req, ct).ConfigureAwait(false);
        await _chat.RefreshPluginHooksAsync(ct).ConfigureAwait(false);
        return info;
    }

    private static T? DeserializeOptionalParams<T>(JsonElement? element) where T : class
    {
        if (element is null || element.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        EnsureNoDuplicateCaseInsensitiveJsonKeys(element.Value, "params");
        return JsonSerializer.Deserialize<T>(element.Value.GetRawText(), RpcJsonOptions.Default);
    }

    private static T DeserializeRequiredParams<T>(JsonElement? element)
    {
        if (element is null || element.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            throw new ArgumentException($"Missing required params for {typeof(T).Name}.");
        }

        EnsureNoDuplicateCaseInsensitiveJsonKeys(element.Value, "params");
        return JsonSerializer.Deserialize<T>(element.Value.GetRawText(), RpcJsonOptions.Default)
            ?? throw new ArgumentException($"Invalid params for {typeof(T).Name}.");
    }

    private static void EnsureObjectHasNoDuplicateCaseInsensitiveKeys(JsonElement obj, string path)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in obj.EnumerateObject())
        {
            if (!seen.Add(prop.Name))
            {
                throw new ArgumentException($"Duplicate case-insensitive JSON property '{prop.Name}' at '{path}' is not permitted.");
            }
        }
    }

    internal static void EnsureNoDuplicateCaseInsensitiveJsonKeys(JsonElement element, string path)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in element.EnumerateObject())
                {
                    if (!seen.Add(prop.Name))
                    {
                        throw new ArgumentException($"Duplicate case-insensitive JSON property '{prop.Name}' at '{path}' is not permitted.");
                    }

                    EnsureNoDuplicateCaseInsensitiveJsonKeys(prop.Value, $"{path}.{prop.Name}");
                }
                break;
            }
            case JsonValueKind.Array:
            {
                var idx = 0;
                foreach (var item in element.EnumerateArray())
                {
                    EnsureNoDuplicateCaseInsensitiveJsonKeys(item, $"{path}[{idx++}]");
                }
                break;
            }
        }
    }
}
