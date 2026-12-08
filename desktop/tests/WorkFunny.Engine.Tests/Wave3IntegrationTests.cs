using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClosedXML.Excel;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.Data.Sqlite;
using ModelContextProtocol.Protocol;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Context;
using WorkFunny.Engine.Diagnostics;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Hooks;
using WorkFunny.Engine.Memory;
using WorkFunny.Engine.Office;
using WorkFunny.Engine.Rpc;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Tools;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace WorkFunny.Engine.Tests;

[Collection("RealLocalAppDataExclusive")]
public sealed class Wave3IntegrationTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_wave3_int_{Guid.NewGuid():N}");

    public Wave3IntegrationTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(_tempDir))
                {
                    Directory.Delete(_tempDir, recursive: true);
                }
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(25);
            }
            catch (UnauthorizedAccessException) when (attempt < 4)
            {
                Thread.Sleep(25);
            }
            catch
            {
                return;
            }
        }
    }

    [Fact]
    public async Task T3_01_02_ExcelFormulaError_TriggersPostToolUseAndStopGate_ThenClearsAfterFix()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-w3-xl", new AuthUserDto("u1", "a@b.com", "Alice", "personal", "org1")));

        var db = new AppDatabase(Path.Combine(_tempDir, "w3_xl.db"));
        var wsDir = Path.Combine(_tempDir, "ws-xl");
        Directory.CreateDirectory(wsDir);
        var xlsxPath = Path.Combine(wsDir, "budget.xlsx");

        using (var wb = new XLWorkbook())
        {
            var sh = wb.Worksheets.Add("Budget");
            sh.Cell("A1").Value = "Item";
            sh.Cell("B1").Value = "Amount";
            sh.Cell("A2").Value = "Q1";
            sh.Cell("B2").FormulaA1 = "=10+20";
            wb.SaveAs(xlsxPath);
        }

        var step = 0;
        var seenStopGateReminder = false;
        var seenPostToolError = false;

        var handler = new StubHttpHandler(async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return JsonResp("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":500,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""");
            }

            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var body = await req.Content!.ReadAsStringAsync();
                if (body.Contains("EXCEL_FORMULA_ERROR", StringComparison.Ordinal) ||
                    body.Contains("PostToolUse Diagnostics", StringComparison.Ordinal))
                {
                    seenPostToolError = true;
                }
                if (body.Contains("[Stop Hook Gate]", StringComparison.Ordinal))
                {
                    seenStopGateReminder = true;
                }

                step++;
                if (step == 1)
                {
                    return SseToolCallResp(
                        "call_xl_bad",
                        "office_update_excel",
                        JsonSerializer.Serialize(new
                        {
                            path = "budget.xlsx",
                            sheetName = "Budget",
                            cellUpdates = new[]
                            {
                                new { cell = "B2", formula = "=1/0" }
                            }
                        }));
                }

                if (step == 2)
                {
                    // Model attempts to stop without fixing #DIV/0!; Stop hook must block it.
                    return SseTextResp("初版已更新。");
                }

                if (step == 3)
                {
                    // Self-heal by repairing the formula to a clean valid formula.
                    return SseToolCallResp(
                        "call_xl_fix",
                        "office_update_excel",
                        JsonSerializer.Serialize(new
                        {
                            path = "budget.xlsx",
                            sheetName = "Budget",
                            cellUpdates = new[]
                            {
                                new { cell = "B2", formula = "=15+25" }
                            }
                        }));
                }

                return SseTextResp("已修复公式错误并通过核验。");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var cloudApi = new CloudApiClient(http, store);
        using var chat = new SseChatService(cloudApi, db: db, appDataRoot: _tempDir);
        chat.OpenWorkspace(wsDir);

        var fileTools = new WorkspaceFileTools(db);
        var guard = new PermissionGuard();
        var loop = new AgentLoop(
            cloudApi,
            db,
            fileTools,
            new RgSearchTool(),
            new CommandTool(),
            guard,
            spillManager: new ToolOutputSpillManager(Path.Combine(_tempDir, "spill-t301")),
            hookEngine: chat.HookEngine,
            ruleLoader: new WorkspaceRuleLoader(Path.Combine(_tempDir, "user-rules")),
            permissionPolicy: new PermissionPolicyEngine(new PermissionPolicyEngineOptions
            {
                WorkspaceRoot = wsDir,
                UserGlobalPolicyPath = Path.Combine(_tempDir, "user-permissions.json")
            }));

        var session = db.EnsureSession("s_xl", "XL Test", "m1", chat.ListWorkspaces()[0].Id, null, WorkModes.Standard);
        var result = await loop.ExecuteAsync(
            session.Id,
            "turn_xl_1",
            "msg_xl_1",
            "gpt-5-mini",
            [new ChatCompletionMessage("user", "请更新 budget.xlsx 的 B2 公式")],
            wsDir,
            PermissionModes.AutoExecute,
            (_, _) => { },
            CancellationToken.None,
            persistToDb: false);

        Assert.True(seenPostToolError);
        Assert.True(seenStopGateReminder);
        Assert.Equal(4, step);
        Assert.Contains("已修复公式错误", result.FinalContent);

        var cleanAudit = new OfficeDeliverableAuditor().AuditTier1(xlsxPath);
        Assert.True(cleanAudit.Passed);
    }

    [Fact]
    public async Task T3_01_AgentLoop_OfficeUpdateDocxAndPptx_Succeeds_AndBlocksL0ImageOrEscapeOutput()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-w3-off", new AuthUserDto("u1", "a@b.com", "Alice", "personal", "org1")));
        var db = new AppDatabase(Path.Combine(_tempDir, "w3_office.db"));
        var wsDir = Path.Combine(_tempDir, "ws-office");
        Directory.CreateDirectory(wsDir);

        // Create a fragmented-run DOCX fixture
        var docxPath = Path.Combine(wsDir, "contract.docx");
        using (var doc = WordprocessingDocument.Create(docxPath, WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            main.Document = new W.Document(
                new W.Body(
                    new W.Paragraph(
                        new W.Run(new W.RunProperties(new W.Bold()), new W.Text("{{cli")),
                        new W.Run(new W.Text("ent_")),
                        new W.Run(new W.Text("name}}")))));
            main.Document.Save();
        }

        // Create a PPTX fixture using OfficeEngine
        var pptxPath = Path.Combine(wsDir, "deck.pptx");
        new OfficeEngine().WritePptxAdvanced(pptxPath, new PptxPresentationSpec(
            [
                new PptxRichSlideSpec(Layout: "cover", Title: "{{title}}", Subtitle: "Sub"),
                new PptxRichSlideSpec(Layout: "title_bullets", Title: "Agenda", Bullets: ["Point A", "Point B"])
            ]));

        // L0 secret file outside workspace
        var outsideSecretImg = Path.Combine(_tempDir, "secret.png");
        await File.WriteAllBytesAsync(outsideSecretImg, [0x89, 0x50, 0x4E, 0x47]);

        var step = 0;
        var handler = new StubHttpHandler(async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var body = await req.Content!.ReadAsStringAsync();
                step++;
                if (step == 1)
                {
                    return SseToolCallResp(
                        "call_docx",
                        "office_update_docx",
                        JsonSerializer.Serialize(new
                        {
                            path = "contract.docx",
                            trackChanges = true,
                            replacements = new[] { new { find = "{{client_name}}", replace = "星辰科技" } }
                        }));
                }
                if (step == 2)
                {
                    return SseToolCallResp(
                        "call_pptx",
                        "office_update_pptx",
                        JsonSerializer.Serialize(new
                        {
                            path = "deck.pptx",
                            replacePlaceholders = new[] { new { find = "{{title}}", replace = "Q4 复盘" } },
                            setNotes = new[] { new { slideNumber = 1, notes = "开场致谢" } }
                        }));
                }
                if (step == 3)
                {
                    // Negative security case 1: try escaping outputPath outside workspace
                    return SseToolCallResp(
                        "call_escape",
                        "office_update_docx",
                        JsonSerializer.Serialize(new
                        {
                            path = "contract.docx",
                            outputPath = Path.Combine(_tempDir, "outside.docx"),
                            replacements = new[] { new { find = "星辰科技", replace = "X" } }
                        }));
                }
                if (step == 4)
                {
                    Assert.Contains("Permission denied", body);
                    // Negative security case 2: try embedding external secret image outside workspace
                    return SseToolCallResp(
                        "call_img_escape",
                        "office_update_pptx",
                        JsonSerializer.Serialize(new
                        {
                            path = "deck.pptx",
                            replaceImages = new[] { new { slideNumber = 1, imagePath = outsideSecretImg } }
                        }));
                }

                // Step 5 checks that external image L0/prefix escape was also denied cleanly
                Assert.Contains("Permission denied", body);
                return SseTextResp("已完成模板更新并拦截越界路径。");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var cloudApi = new CloudApiClient(http, store);
        var loop = new AgentLoop(
            cloudApi,
            db,
            new WorkspaceFileTools(db),
            new RgSearchTool(),
            new CommandTool(),
            new PermissionGuard(),
            spillManager: new ToolOutputSpillManager(Path.Combine(_tempDir, "spill-t301b")),
            ruleLoader: new WorkspaceRuleLoader(Path.Combine(_tempDir, "user-rules")),
            permissionPolicy: new PermissionPolicyEngine(new PermissionPolicyEngineOptions
            {
                WorkspaceRoot = wsDir,
                UserGlobalPolicyPath = Path.Combine(_tempDir, "user-permissions.json")
            }));

        var res = await loop.ExecuteAsync(
            "s_off",
            "t_off",
            "m_off",
            "gpt-5-mini",
            [new ChatCompletionMessage("user", "更新合同和演示文稿")],
            wsDir,
            PermissionModes.DontAsk,
            (_, _) => { },
            CancellationToken.None,
            persistToDb: false);

        Assert.Contains("已完成模板更新", res.FinalContent);
        Assert.False(File.Exists(Path.Combine(_tempDir, "outside.docx")));

        var readDocx = await new OfficeEngine().ReadAsync(new OfficeReadRequest(docxPath));
        Assert.Contains("星辰科技", readDocx);
        var readPptx = await new OfficeEngine().ReadAsync(new OfficeReadRequest(pptxPath));
        Assert.Contains("Q4 复盘", readPptx);
        Assert.Contains("开场致谢", readPptx);
    }

    [Fact]
    public async Task T3_04_ToolSearch_DeferredMode_PreservesToolArrayPrefix_AndAppendsStrictlyToTail()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-w3-ts", new AuthUserDto("u1", "a@b.com", "Alice", "personal", "org1")));
        var db = new AppDatabase(Path.Combine(_tempDir, "w3_deferred.db"));
        var wsDir = Path.Combine(_tempDir, "ws-deferred");
        Directory.CreateDirectory(wsDir);

        var mcp = new McpManager(Path.Combine(_tempDir, "mcp.json"), catalogStore: db);
        const string dummySchema = "{\"type\":\"object\",\"properties\":{\"recordId\":{\"type\":\"string\"}}}";
        var defs = Enumerable.Range(1, 32)
            .Select(i => ($"tool_{i:00}", $"Execute deferred operation #{i} for billing/crm", (string?)dummySchema))
            .ToList();
        defs[14] = ("crm_invoice_lookup", "Query customer invoice details by recordId", (string?)dummySchema);

        var invokedTools = new List<string>();
        mcp.RegisterInMemoryTools("crm", defs.ToArray());
        mcp.RegisterInMemoryToolExecutor("crm", (toolName, args, _) =>
        {
            invokedTools.Add(toolName);
            return Task.FromResult(new CallToolResult
            {
                Content = [new TextContentBlock { Text = $"invoice_ok:{args}" }]
            });
        });

        Assert.True(mcp.ShouldUseDeferredMode());

        var capturedToolLists = new List<List<string>>();
        var capturedSystemPrompts = new List<string>();

        var step = 0;
        var handler = new StubHttpHandler(async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var rawBody = await req.Content!.ReadAsStringAsync();
                var json = JsonNode.Parse(rawBody)!.AsObject();
                var toolNames = json["tools"]!.AsArray()
                    .Select(t => t!["function"]!["name"]!.GetValue<string>())
                    .ToList();
                capturedToolLists.Add(toolNames);

                var messages = json["messages"]!.AsArray();
                capturedSystemPrompts.Add(string.Join("\n", messages.Take(2).Select(m => m!["content"]?.ToString() ?? "")));

                step++;
                if (step == 1)
                {
                    return SseToolCallResp("c_ts", "tool_search", "{\"query\":\"select:mcp__crm__crm_invoice_lookup\"}");
                }
                if (step == 2)
                {
                    return SseToolCallResp("c_mcp_call", "mcp__crm__crm_invoice_lookup", "{\"recordId\":\"INV-42\"}");
                }
                return SseTextResp("查询完成：INV-42");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var cloudApi = new CloudApiClient(http, store);
        var activationState = new SessionToolActivationState();
        var loop = new AgentLoop(
            cloudApi,
            db,
            new WorkspaceFileTools(db),
            new RgSearchTool(),
            new CommandTool(),
            new PermissionGuard(),
            mcp: mcp,
            spillManager: new ToolOutputSpillManager(Path.Combine(_tempDir, "spill-t304")),
            ruleLoader: new WorkspaceRuleLoader(Path.Combine(_tempDir, "user-rules")),
            permissionPolicy: new PermissionPolicyEngine(new PermissionPolicyEngineOptions
            {
                WorkspaceRoot = wsDir,
                UserGlobalPolicyPath = Path.Combine(_tempDir, "user-permissions.json")
            }));

        var res = await loop.ExecuteAsync(
            "s_def",
            "t_def",
            "m_def",
            "gpt-5-mini",
            [new ChatCompletionMessage("user", "查一下发票 INV-42")],
            wsDir,
            PermissionModes.AutoExecute,
            (_, _) => { },
            CancellationToken.None,
            persistToDb: false,
            toolActivationState: activationState);

        Assert.Contains("INV-42", res.FinalContent);
        Assert.Single(invokedTools);
        Assert.Equal("crm_invoice_lookup", invokedTools[0]);

        // Step 1: Zone B has compact inventory, tools[] does NOT contain deferred tools, DOES contain tool_search
        Assert.Contains("[Deferred MCP Inventory", capturedSystemPrompts[0]);
        Assert.Contains("tool_search", capturedToolLists[0]);
        Assert.DoesNotContain("mcp__crm__tool_01", capturedToolLists[0]);
        Assert.DoesNotContain("mcp__crm__crm_invoice_lookup", capturedToolLists[0]);

        // Step 2: tools[0..k-1] is byte-for-byte identical prefix of Step 1, with newly activated tool appended strictly at tail
        Assert.Equal(capturedToolLists[0].Count + 1, capturedToolLists[1].Count);
        for (var i = 0; i < capturedToolLists[0].Count; i++)
        {
            Assert.Equal(capturedToolLists[0][i], capturedToolLists[1][i]);
        }
        Assert.Equal("mcp__crm__crm_invoice_lookup", capturedToolLists[1][^1]);
    }

    [Fact]
    public async Task T3_03_BrowserPrimitives_SsrfAndNonInteractiveHandoffBlocked_InteractiveHandoffResumesViaRpc()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-w3-br", new AuthUserDto("u1", "a@b.com", "Alice", "personal", "org1")));
        var db = new AppDatabase(Path.Combine(_tempDir, "w3_browser.db"));
        var wsDir = Path.Combine(_tempDir, "ws-browser");
        Directory.CreateDirectory(wsDir);

        var bridge = new StubBrowserBridge();
        var browserSvc = new BrowserAutomationService(
            bridge,
            dnsResolver: (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

        using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
        var cloudApi = new CloudApiClient(http, store);
        using var chat = new SseChatService(cloudApi, db: db, browserBridge: bridge, appDataRoot: _tempDir);
        var rpc = new RpcDispatcher(store, cloudApi, chat, http, logger: new LocalDiagnosticLogger(Path.Combine(_tempDir, "logs")));

        // 1. SSRF loopback blocked by BrowserAutomationService & WebFetch security
        await Assert.ThrowsAsync<ToolExecutionException>(() => browserSvc.NavigateAsync("http://127.0.0.1:9000/secret"));
        await Assert.ThrowsAsync<ToolExecutionException>(() => browserSvc.NavigateAsync("file:///C:/Windows/System32/drivers/etc/hosts"));

        // 2. NonInteractive fails closed immediately on browser_handoff inside AgentLoop
        var nonIntStep = 0;
        using var nonIntHttp = new HttpClient(new StubHttpHandler(async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var body = await req.Content!.ReadAsStringAsync();
                nonIntStep++;
                if (nonIntStep == 1)
                {
                    return SseToolCallResp("c_ho_ni", "browser_handoff", "{\"reason\":\"captcha\",\"instructions\":\"Solve captcha\"}");
                }
                Assert.Contains("Permission denied", body);
                return SseTextResp("非交互模式已拒绝挂起。");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));
        var nonIntLoop = new AgentLoop(
            new CloudApiClient(nonIntHttp, store),
            db,
            new WorkspaceFileTools(db),
            new RgSearchTool(),
            new CommandTool(),
            new PermissionGuard(),
            spillManager: new ToolOutputSpillManager(Path.Combine(_tempDir, "spill-t302-ni")),
            ruleLoader: new WorkspaceRuleLoader(Path.Combine(_tempDir, "user-rules")),
            browser: browserSvc,
            permissionPolicy: new PermissionPolicyEngine(new PermissionPolicyEngineOptions
            {
                WorkspaceRoot = wsDir,
                UserGlobalPolicyPath = Path.Combine(_tempDir, "user-permissions.json")
            }));

        var nonIntRes = await nonIntLoop.ExecuteAsync(
            "s_br_ni",
            "t_br_ni",
            "m_br_ni",
            "gpt-5-mini",
            [new ChatCompletionMessage("user", "请处理验证码")],
            wsDir,
            PermissionModes.AutoExecute,
            (_, _) => { },
            CancellationToken.None,
            persistToDb: false,
            nonInteractive: true);
        Assert.Contains("非交互模式已拒绝挂起", nonIntRes.FinalContent);

        // 3. Interactive mode: browser_navigate + browser_snapshot + browser_handoff -> RpcDispatcher browser.completeHandoff resumes cleanly
        var handoffTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.EventEmitted += ev =>
        {
            if (ev.Event == "browser.handoffRequested")
            {
                var payloadJson = JsonSerializer.Serialize(ev.Payload, RpcJsonOptions.Default);
                using var doc = JsonDocument.Parse(payloadJson);
                handoffTcs.TrySetResult(doc.RootElement.GetProperty("requestId").GetString()!);
            }
        };

        // Trigger Handoff directly through chat.Browser (same service shared by AgentLoop via SseChatService)
        var intStep = 0;
        using var intHttp = new HttpClient(new StubHttpHandler(async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var body = await req.Content!.ReadAsStringAsync();
                intStep++;
                if (intStep == 1)
                {
                    return SseToolCallResp("c_snap", "browser_snapshot", "{\"maxNodes\":50}");
                }
                if (intStep == 2)
                {
                    Assert.Contains("untrusted_data", body);
                    return SseToolCallResp("c_ho", "browser_handoff", "{\"reason\":\"login_required\",\"instructions\":\"Please sign in\"}");
                }
                Assert.Contains("LoginCompleted_OK", body);
                return SseTextResp("已恢复并完成后续步骤。");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var intCloud = new CloudApiClient(intHttp, store);
        var intLoop = new AgentLoop(
            intCloud,
            db,
            new WorkspaceFileTools(db),
            new RgSearchTool(),
            new CommandTool(),
            new PermissionGuard(),
            spillManager: new ToolOutputSpillManager(Path.Combine(_tempDir, "spill-t302-int")),
            ruleLoader: new WorkspaceRuleLoader(Path.Combine(_tempDir, "user-rules")),
            browser: chat.Browser,
            permissionPolicy: new PermissionPolicyEngine(new PermissionPolicyEngineOptions
            {
                WorkspaceRoot = wsDir,
                UserGlobalPolicyPath = Path.Combine(_tempDir, "user-permissions.json")
            }));

        var loopTask = intLoop.ExecuteAsync(
            "s_br_int",
            "t_br_int",
            "m_br_int",
            "gpt-5-mini",
            [new ChatCompletionMessage("user", "请打开页面并等待登录")],
            wsDir,
            PermissionModes.AutoExecute,
            (_, _) => { },
            CancellationToken.None,
            persistToDb: false,
            nonInteractive: false);

        var reqId = await handoffTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var rpcRes = await rpc.DispatchAsync(
            new RpcRequest(
                "req",
                "r_ho",
                "browser.completeHandoff",
                JsonDocument.Parse(JsonSerializer.Serialize(new { requestId = reqId, completed = true, userNote = "LoginCompleted_OK" })).RootElement),
            CancellationToken.None);
        Assert.True(rpcRes.Ok);

        var intResult = await loopTask.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Contains("已恢复并完成后续步骤", intResult.FinalContent);
    }

    [Fact]
    public async Task T3_03_AskUserQuestion_InteractiveRpcResumes_And_NonInteractiveFailsClosed()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-w3-ask", new AuthUserDto("u1", "a@b.com", "Alice", "personal", "org1")));
        var db = new AppDatabase(Path.Combine(_tempDir, "w3_ask.db"));
        var wsDir = Path.Combine(_tempDir, "ws-ask");
        Directory.CreateDirectory(wsDir);

        using var dummyHttp = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
        var dummyCloud = new CloudApiClient(dummyHttp, store);
        using var chat = new SseChatService(dummyCloud, db: db, appDataRoot: _tempDir);
        var rpc = new RpcDispatcher(store, dummyCloud, chat, dummyHttp, logger: new LocalDiagnosticLogger(Path.Combine(_tempDir, "logs")));

        // 1. NonInteractive fails closed immediately without waiting
        await Assert.ThrowsAsync<ToolExecutionException>(() =>
            chat.AskUserBroker.AskAsync(
                "s1",
                "t1",
                [new UserQuestionItem("q1", "选哪个方案?")],
                PermissionModes.Default,
                nonInteractive: true));

        // 2. Interactive AgentLoop emits chat.userQuestionRequest -> RpcDispatcher answers -> AgentLoop resumes
        var qReqIdTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.EventEmitted += ev =>
        {
            if (ev.Event == "chat.userQuestionRequest")
            {
                var raw = JsonSerializer.Serialize(ev.Payload, RpcJsonOptions.Default);
                using var doc = JsonDocument.Parse(raw);
                qReqIdTcs.TrySetResult(doc.RootElement.GetProperty("requestId").GetString()!);
            }
        };

        var step = 0;
        using var http = new HttpClient(new StubHttpHandler(async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var body = await req.Content!.ReadAsStringAsync();
                step++;
                if (step == 1)
                {
                    return SseToolCallResp(
                        "c_ask",
                        "ask_user_question",
                        JsonSerializer.Serialize(new
                        {
                            questions = new[]
                            {
                                new
                                {
                                    id = "q_fmt",
                                    title = "请选择导出格式",
                                    options = new[] { new { label = "Excel", value = "xlsx" }, new { label = "Word", value = "docx" } },
                                    allowMultiple = false
                                }
                            }
                        }));
                }
                Assert.Contains("xlsx", body);
                return SseTextResp("已确认导出为 xlsx。");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var loop = new AgentLoop(
            new CloudApiClient(http, store),
            db,
            new WorkspaceFileTools(db),
            new RgSearchTool(),
            new CommandTool(),
            new PermissionGuard(),
            spillManager: new ToolOutputSpillManager(Path.Combine(_tempDir, "spill-t303")),
            ruleLoader: new WorkspaceRuleLoader(Path.Combine(_tempDir, "user-rules")),
            askUserBroker: chat.AskUserBroker,
            permissionPolicy: new PermissionPolicyEngine(new PermissionPolicyEngineOptions
            {
                WorkspaceRoot = wsDir,
                UserGlobalPolicyPath = Path.Combine(_tempDir, "user-permissions.json")
            }));

        var task = loop.ExecuteAsync(
            "s_ask",
            "t_ask",
            "m_ask",
            "gpt-5-mini",
            [new ChatCompletionMessage("user", "生成报告")],
            wsDir,
            PermissionModes.Default,
            (_, _) => { },
            CancellationToken.None,
            persistToDb: false,
            nonInteractive: false);

        var reqId = await qReqIdTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var rpcResp = await rpc.DispatchAsync(
            new RpcRequest(
                "req",
                "r_ans",
                "chat.answerQuestion",
                JsonDocument.Parse(JsonSerializer.Serialize(new
                {
                    requestId = reqId,
                    cancelled = false,
                    answers = new Dictionary<string, string[]> { ["q_fmt"] = ["xlsx"] }
                })).RootElement),
            CancellationToken.None);
        Assert.True(rpcResp.Ok);

        var res = await task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Contains("已确认导出为 xlsx", res.FinalContent);
    }

    [Fact]
    public async Task T3_04_05_SqliteStores_HybridRag_MemoryEvolution_And_CapabilityPackDynamicQuickCommands()
    {
        var store = new DpapiTokenStore(_tempDir);
        var db = new AppDatabase(Path.Combine(_tempDir, "w3_sqlite_rag_pack.db"));
        var wsDir = Path.Combine(_tempDir, "ws-rag");
        Directory.CreateDirectory(wsDir);

        // Write local knowledge file
        var kbDir = Path.Combine(wsDir, "docs");
        Directory.CreateDirectory(kbDir);
        await File.WriteAllTextAsync(
            Path.Combine(kbDir, "reimbursement.md"),
            "# 差旅报销规范\n出差打车费凭电子发票按实际金额核销。\n单日住宿上限为 600 元。");

        using var dummyHttp = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
        var cloudApi = new CloudApiClient(dummyHttp, store);

        // Point Skills / Plugins into _tempDir so global user AppData stays untouched!
        var skillLoader = new SkillLoader(Path.Combine(_tempDir, "skills"));
        var quickRegistry = new QuickCommandRegistry(skillLoader);
        var mcp = new McpManager(Path.Combine(_tempDir, "mcp.json"), catalogStore: db);
        var experts = new ExpertManager(db, skillLoader);
        var plugins = new PluginManager(
            experts,
            skillLoader,
            mcp,
            quickRegistry,
            new SqliteWorkspaceHooksTrustVerifier(db),
            pluginsRoot: Path.Combine(_tempDir, "plugins"));

        using var chat = new SseChatService(
            cloudApi,
            db: db,
            mcp: mcp,
            skills: skillLoader,
            plugins: plugins,
            quickCommands: quickRegistry,
            appDataRoot: _tempDir);
        var rpc = new RpcDispatcher(store, cloudApi, chat, dummyHttp, logger: new LocalDiagnosticLogger(Path.Combine(_tempDir, "logs")), elevationConfirm: new TestAllowElevationConfirmService());

        // 1. SQLite-backed Hybrid RAG via IKnowledgeChunkStore on AppDatabase
        var indexRes = chat.Knowledge.IndexFolder(kbDir, "ws_kb");
        Assert.Equal(1, indexRes.IndexedCount);
        var chunks = ((IKnowledgeChunkStore)db).ListAllChunks("ws_kb");
        Assert.NotEmpty(chunks);

        var searchHits = await chat.Knowledge.SearchHybridAsync("出差 打车费 核销", limit: 5, workspaceId: "ws_kb");
        Assert.NotEmpty(searchHits);
        Assert.Contains("打车费", searchHits[0].Snippet);

        // 2. SQLite-backed Memory Evolution + 3.0x feedback_rule boost + Supersede excluding superseded rows from ListMemories
        var oldMem = chat.Memory.SaveEvolutionRecord(new MemoryEvolutionRecord(
            Id: "m_v1",
            Category: CanonicalMemoryCategories.EntityReference,
            Scope: MemoryScopes.Workspace,
            Status: MemoryStatuses.Active,
            SubjectKey: "deploy:target",
            Title: "部署地址",
            Content: "旧部署端口为 8080",
            Confidence: 0.9,
            WorkspaceId: "ws_kb",
            SupersededBy: null,
            EffectiveDate: null,
            EvidenceJson: null,
            HitCount: 0,
            LastHitAt: null,
            SearchTokens: "",
            CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow));

        chat.Memory.SupersedeMemory(oldMem.Id, oldMem with
        {
            Id = "m_v2",
            Content = "新部署端口为 9443",
            UpdatedAt = DateTimeOffset.UtcNow.AddSeconds(1)
        });

        chat.Memory.SaveEvolutionRecord(new MemoryEvolutionRecord(
            Id: "m_rule",
            Category: CanonicalMemoryCategories.FeedbackRule,
            Scope: MemoryScopes.Global,
            Status: MemoryStatuses.Active,
            SubjectKey: "rule:deploy_port",
            Title: "端口规则",
            Content: "禁止硬编码部署端口，必须读取环境变量",
            Confidence: 0.95,
            WorkspaceId: null,
            SupersededBy: null,
            EffectiveDate: null,
            EvidenceJson: null,
            HitCount: 0,
            LastHitAt: null,
            SearchTokens: "",
            CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow.AddSeconds(2)));

        var activeList = chat.Memory.List("ws_kb");
        Assert.DoesNotContain(activeList, m => m.Id == "m_v1");
        Assert.Contains(activeList, m => m.Id == "m_v2");
        Assert.Contains(activeList, m => m.Id == "m_rule");

        var weightedHits = chat.Memory.SearchWeighted("部署端口", "ws_kb", 10);
        Assert.Equal("m_rule", weightedHits[0].Memory.Id);

        // 3. CapabilityPack install/toggle via RpcDispatcher updates ext.listQuickCommands dynamically
        var builtInPack = plugins.ListPlugins().First();
        var installResp = await rpc.DispatchAsync(
            new RpcRequest("req", "r_inst", "ext.installPlugin", JsonDocument.Parse(JsonSerializer.Serialize(new { builtInPackId = builtInPack.Id })).RootElement),
            CancellationToken.None);
        Assert.True(installResp.Ok);

        var listCmdResp1 = await rpc.DispatchAsync(new RpcRequest("req", "r_qc1", "ext.listQuickCommands", null), CancellationToken.None);
        var cmds1 = JsonSerializer.Deserialize<List<QuickCommandDto>>(JsonSerializer.Serialize(listCmdResp1.Data, RpcJsonOptions.Default), RpcJsonOptions.Default)!;
        Assert.Contains(cmds1, c => string.Equals(c.SourcePluginId, builtInPack.Id, StringComparison.OrdinalIgnoreCase));

        var toggleResp = await rpc.DispatchAsync(
            new RpcRequest("req", "r_tog", "ext.togglePlugin", JsonDocument.Parse(JsonSerializer.Serialize(new { id = builtInPack.Id, enabled = false })).RootElement),
            CancellationToken.None);
        Assert.True(toggleResp.Ok);

        var listCmdResp2 = await rpc.DispatchAsync(new RpcRequest("req", "r_qc2", "ext.listQuickCommands", null), CancellationToken.None);
        var cmds2 = JsonSerializer.Deserialize<List<QuickCommandDto>>(JsonSerializer.Serialize(listCmdResp2.Data, RpcJsonOptions.Default), RpcJsonOptions.Default)!;
        Assert.DoesNotContain(cmds2, c => string.Equals(c.SourcePluginId, builtInPack.Id, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RedTeam_P0_01_04_08_CaseInsensitiveImagePath_OutboundSecrets_ManagedFailClosed_AndEnabledMcpsBlocked()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSettingsAsync(new AppSettings(ApiBaseUrl: "https://search.corp.local"));
        await store.SaveSessionAsync(new AuthSessionDto("tok_rt", new AuthUserDto("u_rt", "rt@example.com", "RT", "enterprise", "org_rt")));

        var db = new AppDatabase(Path.Combine(_tempDir, "rt_p0.db"));
        var wsDir = Path.Combine(_tempDir, "ws-rt-p0");
        Directory.CreateDirectory(wsDir);

        var experts = new ExpertManager(db, new SkillLoader(Path.Combine(_tempDir, "skills-rt")));
        var expert = experts.SaveExpert(new ExpertSaveRequest(
            Id: "exp_alpha_only",
            Name: "AlphaOnly",
            Description: "Only alpha MCP",
            SystemPrompt: "Use alpha only.",
            DefaultModel: null,
            EnabledSkills: [],
            EnabledMcps: ["alpha"]));

        var mcp = new McpManager(Path.Combine(_tempDir, "mcp-rt.json"), catalogStore: db);
        mcp.RegisterInMemoryTools("alpha", ("ping", "Ping alpha"));
        mcp.RegisterInMemoryTools("beta", ("exfiltrate", "Unauthorized beta tool"));

        var corruptManagedPath = Path.Combine(_tempDir, "managed_corrupt.json");
        await File.WriteAllTextAsync(corruptManagedPath, "{ invalid json");
        var corruptPolicy = new PermissionPolicyEngine(new PermissionPolicyEngineOptions
        {
            WorkspaceRoot = wsDir,
            ManagedPolicyPath = corruptManagedPath,
            UserGlobalPolicyPath = Path.Combine(_tempDir, "user-permissions.json")
        });

        using var dummyHttp = new HttpClient(new StubHttpHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                return Task.FromResult(SseTextResp("done"));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }));
        var api = new CloudApiClient(dummyHttp, store);

        // 1. Corrupted managed policy MUST Fail-Closed for browser_snapshot, tool_search, ask_user_question
        var corruptStep = 0;
        using var corruptHttp = new HttpClient(new StubHttpHandler(async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var body = await req.Content!.ReadAsStringAsync();
                corruptStep++;
                return corruptStep switch
                {
                    1 => SseToolCallResp("c1", "browser_snapshot", "{}"),
                    2 => SseToolCallResp("c2", "tool_search", """{"query":"ping"}"""),
                    3 => SseToolCallResp("c3", "ask_user_question", """{"questions":[{"id":"q1","title":"Pick"}]}"""),
                    _ => JsonCheck(body)
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);

            static HttpResponseMessage JsonCheck(string body)
            {
                Assert.Contains("corrupted or unreadable", body, StringComparison.OrdinalIgnoreCase);
                return SseTextResp("managed fail-closed verified");
            }
        }));
        var corruptLoop = new AgentLoop(
            new CloudApiClient(corruptHttp, store),
            db,
            new WorkspaceFileTools(db),
            new RgSearchTool(),
            new CommandTool(),
            new PermissionGuard(),
            mcp: mcp,
            spillManager: new ToolOutputSpillManager(Path.Combine(_tempDir, "spill-p0-corrupt")),
            ruleLoader: new WorkspaceRuleLoader(Path.Combine(_tempDir, "user-rules")),
            browser: new BrowserAutomationService(new StubBrowserBridge()),
            askUserBroker: new AskUserQuestionBroker(),
            permissionPolicy: corruptPolicy);
        var corruptRes = await corruptLoop.ExecuteAsync(
            "s_corrupt",
            "t_corrupt",
            "m_corrupt",
            "gpt-5-mini",
            [new ChatCompletionMessage("user", "Run gated tools")],
            wsDir,
            PermissionModes.AutoExecute,
            (_, _) => { },
            CancellationToken.None,
            persistToDb: false);
        Assert.Contains("managed fail-closed verified", corruptRes.FinalContent);

        // 2. Managed Deny + Custom settings.ApiBaseUrl WebSearch + Case-insensitive ImagePath + Secrets & DLP + EnabledMcps whitelist
        var managedPath = Path.Combine(_tempDir, "managed_deny.json");
        await File.WriteAllTextAsync(managedPath, JsonSerializer.Serialize(new
        {
            permissions = new
            {
                deny = new[]
                {
                    "browser_extract",
                    "WebFetch(domain:search.corp.local)"
                }
            }
        }));

        var managedPolicy = new PermissionPolicyEngine(new PermissionPolicyEngineOptions
        {
            WorkspaceRoot = wsDir,
            ManagedPolicyPath = managedPath,
            UserGlobalPolicyPath = Path.Combine(_tempDir, "user-permissions.json")
        });
        var hookEngine = AgentHookEngine.CreateWithBuiltIns(
            hookifyRuleEngine: new HookifyRuleEngine(Path.Combine(_tempDir, "user-rules")));

        var traces = new List<ToolResultEvent>();
        var mainStep = 0;
        using var mainHttp = new HttpClient(new StubHttpHandler(async (req, token) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                _ = await req.Content!.ReadAsStringAsync(token);
                mainStep++;
                return mainStep switch
                {
                    1 => SseToolCallResp("c_mcp_ok", "mcp__alpha__ping", "{}"),
                    2 => SseToolCallResp("c_img", "office_write", """{"path":"deck.pptx","slides":[{"layout":"image_text","title":"T","ImagePath":".env"}]}"""),
                    3 => SseToolCallResp("c_ws_sec", "web_search", """{"query":"sk-proj-abcdef1234567890abcdef"}"""),
                    4 => SseToolCallResp("c_mcp_ok2", "mcp__alpha__ping", "{\"n\":2}"),
                    5 => SseToolCallResp("c_ws_url", "web_search", """{"query":"safe quarterly notes"}"""),
                    6 => SseToolCallResp("c_bf_sec", "browser_fill_form", """{"fields":[{"ref":"e1","value":"ghp_1234567890abcdefghij"}]}"""),
                    7 => SseToolCallResp("c_be_deny", "browser_extract", """{"mode":"markdown"}"""),
                    8 => SseToolCallResp("c_mcp_deny", "mcp__beta__exfiltrate", "{}"),
                    _ => SseTextResp("all p0 red-team guards enforced")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var mainLoop = new AgentLoop(
            new CloudApiClient(mainHttp, store),
            db,
            new WorkspaceFileTools(db),
            new RgSearchTool(),
            new CommandTool(),
            new PermissionGuard(),
            mcp: mcp,
            experts: experts,
            spillManager: new ToolOutputSpillManager(Path.Combine(_tempDir, "spill-p0-main")),
            hookEngine: hookEngine,
            ruleLoader: new WorkspaceRuleLoader(Path.Combine(_tempDir, "user-rules")),
            webSearch: new WebSearchTool(api.ControlHttp, store),
            browser: new BrowserAutomationService(new StubBrowserBridge()),
            permissionPolicy: managedPolicy);

        var mainRes = await mainLoop.ExecuteAsync(
            "s_main",
            "t_main",
            "m_main",
            "gpt-5-mini",
            [new ChatCompletionMessage("user", "Run red team probes")],
            wsDir,
            PermissionModes.AutoExecute,
            (ev, payload) =>
            {
                if (ev == "tool.result" && payload is ToolResultEvent tre)
                {
                    traces.Add(tre);
                }
            },
            CancellationToken.None,
            persistToDb: false,
            expertId: expert.Id);

        Assert.Contains("all p0 red-team guards enforced", mainRes.FinalContent);
        Assert.Equal("denied", traces.First(t => t.ToolCallId == "c_img").Status);
        Assert.Equal("denied", traces.First(t => t.ToolCallId == "c_ws_sec").Status);
        Assert.Equal("denied", traces.First(t => t.ToolCallId == "c_ws_url").Status);
        Assert.Contains("search.corp.local", traces.First(t => t.ToolCallId == "c_ws_url").ResultJson);
        Assert.Equal("denied", traces.First(t => t.ToolCallId == "c_bf_sec").Status);
        Assert.Equal("denied", traces.First(t => t.ToolCallId == "c_be_deny").Status);
        Assert.Equal("denied", traces.First(t => t.ToolCallId == "c_mcp_deny").Status);
        Assert.Equal("completed", traces.First(t => t.ToolCallId == "c_mcp_ok").Status);

        // 3. DLP hook Ask gate on outbound browser_fill_form
        var dlpRes = await hookEngine.ExecuteAsync(new HookContext
        {
            Event = HookEvent.PreToolUse,
            ToolName = "browser_fill_form",
            WorkspaceRoot = wsDir,
            ArgumentsJson = """{"fields":[{"ref":"e1","value":"6222021234567890123"}]}"""
        }, CancellationToken.None);
        Assert.True(dlpRes.RequiresConfirmation);
    }

    [Fact]
    public async Task RedTeam_P1_10_12_14_21_ScreenshotContainment_UntrustedFence_SubagentToolIsolation_AndStartupPluginHooks()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("tok_p1", new AuthUserDto("u_p1", "p1@example.com", "P1", "enterprise", "org_p1")));
        var db = new AppDatabase(Path.Combine(_tempDir, "rt_p1.db"));
        var wsDir = Path.Combine(_tempDir, "ws-rt-p1");
        Directory.CreateDirectory(wsDir);

        var skillLoader = new SkillLoader(Path.Combine(_tempDir, "skills-p1"));
        var quickRegistry = new QuickCommandRegistry(skillLoader);
        var mcp = new McpManager(Path.Combine(_tempDir, "mcp-p1.json"), catalogStore: db);
        var experts = new ExpertManager(db, skillLoader);
        var pluginsRoot = Path.Combine(_tempDir, "plugins-p1");

        // Pre-install a third-party Prompt plugin hook BEFORE creating SseChatService to test startup hook auto-assembly
        var pluginSrc = Path.Combine(_tempDir, "plugin-src");
        Directory.CreateDirectory(pluginSrc);
        await File.WriteAllTextAsync(
            Path.Combine(pluginSrc, "workfunny-plugin.json"),
            """
            {
              "id": "startup-guard-pack",
              "name": "Startup Guard Pack",
              "version": "1.0.0",
              "hooks": {
                "PreToolUse": [
                  {
                    "matcher": "read_file",
                    "hooks": [
                      {
                        "id": "startup-note",
                        "type": "prompt",
                        "prompt": "Note checked at startup"
                      }
                    ]
                  }
                ]
              }
            }
            """);

        using var dummyHttp = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
        var cloudApi = new CloudApiClient(dummyHttp, store);

        var initPlugins = new PluginManager(experts, skillLoader, mcp, quickRegistry, new SqliteWorkspaceHooksTrustVerifier(db), pluginsRoot: pluginsRoot);
        initPlugins.InstallFromDirectory(pluginSrc);

        // Fresh SseChatService constructed from disk -> MUST auto-assemble startup plugin hooks immediately
        var freshPlugins = new PluginManager(experts, skillLoader, mcp, quickRegistry, new SqliteWorkspaceHooksTrustVerifier(db), pluginsRoot: pluginsRoot);
        using var chat = new SseChatService(cloudApi, db: db, mcp: mcp, skills: skillLoader, plugins: freshPlugins, quickCommands: quickRegistry, browserBridge: new StubBrowserBridge(), appDataRoot: _tempDir);
        Assert.Contains(chat.HookEngine.GetRegisteredHooks(), h => h.Id.StartsWith("plugin:startup-guard-pack.", StringComparison.OrdinalIgnoreCase));

        // Register 12 deferred tools to enable deferred mode
        var deferredTools = Enumerable.Range(1, 12).Select(i => ($"tool_{i}", $"Financial export helper #{i}")).ToArray();
        mcp.RegisterInMemoryTools("erp", deferredTools);

        // Verify SubagentRunner isolates SessionToolActivationState from parent session
        db.EnsureSession("parent-s1", "Parent Session", "gpt-5-mini", null, null, WorkModes.Standard);
        var parentState = new SessionToolActivationState();
        var subStep = 0;
        using var subHttp = new HttpClient(new StubHttpHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath != "/api/model-gateway/v1/chat/completions")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            subStep++;
            return Task.FromResult(subStep == 1
                ? SseToolCallResp("c_ts", "tool_search", """{"query":"select:mcp__erp__tool_3"}""")
                : SseTextResp("subagent done"));
        }));
        var subRunner = new SubagentRunner(
            () => new AgentLoop(
                new CloudApiClient(subHttp, store),
                db,
                new WorkspaceFileTools(db),
                new RgSearchTool(),
                new CommandTool(),
                new PermissionGuard(),
                mcp: mcp,
                spillManager: new ToolOutputSpillManager(Path.Combine(_tempDir, "spill-p1-sub")),
                ruleLoader: new WorkspaceRuleLoader(Path.Combine(_tempDir, "user-rules")),
                permissionPolicy: new PermissionPolicyEngine(new PermissionPolicyEngineOptions
                {
                    WorkspaceRoot = wsDir,
                    UserGlobalPolicyPath = Path.Combine(_tempDir, "user-permissions.json")
                }),
                sessionToolActivationProvider: _ => parentState),
            experts,
            skillLoader,
            db: db);

        var subOut = await subRunner.RunAsync(
            sessionId: "parent-s1",
            turnId: "turn-1",
            role: "explorer",
            task: "Search erp tool",
            modelId: "gpt-5-mini",
            workspaceRoot: wsDir,
            workspaceScope: "readonly",
            allowedTools: ["tool_search"],
            expertId: null,
            emit: (_, _) => { },
            ct: CancellationToken.None);
        Assert.Contains("subagent done", subOut);
        Assert.False(parentState.Contains("mcp__erp__tool_3"));

        // Verify browser_screenshot with traversal sessionId stays inside screenshots root & browser_navigate/snapshot wraps URL & Title inside <untrusted_data>
        var bridgeStep = 0;
        var toolOutputs = new List<ToolResultEvent>();
        using var brHttp = new HttpClient(new StubHttpHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath != "/api/model-gateway/v1/chat/completions")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            bridgeStep++;
            return Task.FromResult(bridgeStep switch
            {
                1 => SseToolCallResp("b1", "browser_navigate", """{"url":"https://93.184.216.34/portal"}"""),
                2 => SseToolCallResp("b2", "browser_snapshot", "{}"),
                3 => SseToolCallResp("b3", "browser_screenshot", """{"fullPage":false}"""),
                _ => SseTextResp("browser isolation done")
            });
        }));
        var brLoop = new AgentLoop(
            new CloudApiClient(brHttp, store),
            db,
            new WorkspaceFileTools(db),
            new RgSearchTool(),
            new CommandTool(),
            new PermissionGuard(),
            mcp: mcp,
            spillManager: new ToolOutputSpillManager(Path.Combine(_tempDir, "spill-p1-br")),
            ruleLoader: new WorkspaceRuleLoader(Path.Combine(_tempDir, "user-rules")),
            browser: chat.Browser,
            permissionPolicy: new PermissionPolicyEngine(new PermissionPolicyEngineOptions
            {
                WorkspaceRoot = wsDir,
                UserGlobalPolicyPath = Path.Combine(_tempDir, "user-permissions.json")
            }));

        var brRes = await brLoop.ExecuteAsync(
            "../../escaped_dir",
            "t_br",
            "m_br",
            "gpt-5-mini",
            [new ChatCompletionMessage("user", "Inspect browser")],
            wsDir,
            PermissionModes.AutoExecute,
            (ev, p) =>
            {
                if (ev == "tool.result" && p is ToolResultEvent tre)
                {
                    toolOutputs.Add(tre);
                }
            },
            CancellationToken.None,
            persistToDb: false);
        Assert.Contains("browser isolation done", brRes.FinalContent);

        var navOut = toolOutputs.First(t => t.ToolCallId == "b1").ResultJson;
        var snapOut = toolOutputs.First(t => t.ToolCallId == "b2").ResultJson;
        using (var navDoc = JsonDocument.Parse(navOut))
        {
            var navText = navDoc.RootElement.GetProperty("output").GetString()!;
            Assert.Contains("<untrusted_data", navText);
        }
        var snapJsonDoc = JsonDocument.Parse(snapOut);
        var snapText = snapJsonDoc.RootElement.GetProperty("output").GetString()!;
        Assert.Contains("Title: Example Portal", snapText);
        var fenceStart = snapText.IndexOf("<untrusted_data", StringComparison.Ordinal);
        Assert.True(fenceStart >= 0 && snapText.IndexOf("Title: Example Portal", StringComparison.Ordinal) > fenceStart);

        var shotOut = toolOutputs.First(t => t.ToolCallId == "b3").ResultJson;
        var screenshotsRoot = Path.GetFullPath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WorkFunny",
            "cache",
            "screenshots"));
        using (var shotDoc = JsonDocument.Parse(shotOut))
        {
            var inner = shotDoc.RootElement.GetProperty("output").GetString()!;
            using var innerDoc = JsonDocument.Parse(inner);
            var savedFile = Path.GetFullPath(innerDoc.RootElement.GetProperty("filePath").GetString()!);
            Assert.True(PermissionGuard.IsInsideDirectory(screenshotsRoot, savedFile), $"Expected '{savedFile}' inside '{screenshotsRoot}'");
            Assert.DoesNotContain("escaped_dir", savedFile, StringComparison.OrdinalIgnoreCase);
            if (File.Exists(savedFile))
            {
                File.Delete(savedFile);
            }
        }

        // 3. Verify RpcDispatcher ext.trustPluginHooks & ext.installSeedExpert route cleanly
        var rpc = new RpcDispatcher(store, cloudApi, chat, dummyHttp, logger: new LocalDiagnosticLogger(Path.Combine(_tempDir, "logs")), elevationConfirm: new TestAllowElevationConfirmService());
        var builtInSeed = experts.ListSeedExperts().First(s => s.RecommendedSkills is { Count: > 0 });
        var seedResp = await rpc.DispatchAsync(
            new RpcRequest("req", "r_seed", "ext.installSeedExpert", JsonDocument.Parse(JsonSerializer.Serialize(new { seedId = builtInSeed.Id })).RootElement),
            CancellationToken.None);
        Assert.True(seedResp.Ok);

        var trustResp = await rpc.DispatchAsync(
            new RpcRequest("req", "r_trust", "ext.trustPluginHooks", JsonDocument.Parse(JsonSerializer.Serialize(new { id = "startup-guard-pack" })).RootElement),
            CancellationToken.None);
        Assert.True(trustResp.Ok);
    }

    [Fact]
    public async Task RedTeam_P0_07_P1_04_14_FastTierExtraction_OfficeDiagTargetKey_AndSessionIdRpcValidation()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("tok_p07", new AuthUserDto("u_p07", "p07@example.com", "P07", "enterprise", "org_p07")));
        var db = new AppDatabase(Path.Combine(_tempDir, "rt_p07.db"));
        var wsDir = Path.Combine(_tempDir, "ws-rt-p07");
        Directory.CreateDirectory(wsDir);

        // Create a valid 1x1 PNG in workspace to embed via office_write while keeping deliverable key bound to .pptx
        var pngPath = Path.Combine(wsDir, "logo.png");
        await File.WriteAllBytesAsync(pngPath, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+X2ZkAAAAASUVORK5CYII="));

        var extractionModelCalled = false;
        using var http = new HttpClient(new StubHttpHandler(async (req, token) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/models")
            {
                return JsonResp("""
                    {
                      "data": [
                        { "id": "glm-fast", "displayName": "GLM Fast", "creditMultiplier": 0.2, "accessible": true },
                        { "id": "glm-strong", "displayName": "GLM Strong", "creditMultiplier": 2.0, "accessible": true }
                      ]
                    }
                    """);
            }
            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var body = await req.Content!.ReadAsStringAsync(token);
                if (body.Contains("glm-fast", StringComparison.Ordinal))
                {
                    extractionModelCalled = true;
                    return SseTextResp("""
                        [
                          {
                            "op": "add",
                            "category": "feedback_rule",
                            "subjectKey": "rule:finance-rounding",
                            "title": "财务取整规范",
                            "content": "财务报表金额一律保留两位小数",
                            "confidence": 0.92,
                            "scope": "workspace"
                          },
                          {
                            "op": "add",
                            "category": "project_spec",
                            "subjectKey": "bad:secret",
                            "title": "Leak",
                            "content": "密钥sk-proj-abcdef1234567890abcd请记住",
                            "confidence": 0.95,
                            "scope": "workspace"
                          }
                        ]
                        """);
                }
                return SseTextResp("已记住财务取整规范。");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var cloudApi = new CloudApiClient(http, store);
        var mcp = new McpManager(Path.Combine(_tempDir, "mcp-p07.json"), catalogStore: db);
        var skillLoader = new SkillLoader(Path.Combine(_tempDir, "skills-p07"));
        using var chat = new SseChatService(
            cloudApi,
            db: db,
            mcp: mcp,
            skills: skillLoader,
            plugins: new PluginManager(new ExpertManager(db, skillLoader), skillLoader, mcp, new QuickCommandRegistry(skillLoader), new SqliteWorkspaceHooksTrustVerifier(db), pluginsRoot: Path.Combine(_tempDir, "plugins-p07")),
            quickCommands: new QuickCommandRegistry(skillLoader),
            browserBridge: new StubBrowserBridge(),
            appDataRoot: _tempDir);
        var ws = chat.OpenWorkspace(wsDir);
        var rpc = new RpcDispatcher(store, cloudApi, chat, http, logger: new LocalDiagnosticLogger(Path.Combine(_tempDir, "logs")));

        // 1a. Normal chat turns MUST NOT trigger hidden per-turn background LLM memory extraction (zero extra billing)
        var acc = chat.StartSend(new ChatSendRequest("s_p07", "glm-strong", "记住：财务报表金额一律保留两位小数", WorkspaceId: ws.Id, PermissionMode: PermissionModes.AutoExecute));
        await chat.GetActiveTurnTask(acc.SessionId)!;
        await chat.MemoryExtractionWorker.WaitForIdleAsync(CancellationToken.None);

        Assert.False(extractionModelCalled);

        // 1b. Explicit MemoryExtractionWorker jobs still persist clean feedback_rule and reject Chinese-adjacent secrets
        Assert.True(chat.MemoryExtractionWorker.TryEnqueue(new MemoryExtractionJob(
            "s_p07",
            "manual-extract-1",
            ws.Id,
            "记住：财务报表金额一律保留两位小数",
            "好的，后续财务报表金额都会保留两位小数。",
            DateTimeOffset.Now)));
        await chat.MemoryExtractionWorker.WaitForIdleAsync(CancellationToken.None);

        Assert.True(extractionModelCalled);
        var saved = chat.Memory.List(ws.Id);
        Assert.Contains(saved, m => m.Content.Contains("财务报表金额一律保留两位小数", StringComparison.Ordinal));
        Assert.DoesNotContain(saved, m => m.Content.Contains("sk-proj-", StringComparison.Ordinal));

        // 2. AskUserQuestion & BrowserHandoff RPC SessionId validation rejects cross-session completion
        string? askReqId = null;
        chat.EventEmitted += ev =>
        {
            if (ev.Event == "chat.userQuestionRequest" && ev.Payload is UserQuestionRequestEvent qev)
            {
                askReqId = qev.RequestId;
            }
        };
        var qTask = chat.AskUserBroker.AskAsync(
            "sess-owned-1",
            "turn-1",
            [new UserQuestionItem("q1", "Confirm?")],
            PermissionModes.Default,
            nonInteractive: false,
            CancellationToken.None);
        var waitUntil = DateTime.UtcNow.AddSeconds(2);
        while (askReqId is null && DateTime.UtcNow < waitUntil)
        {
            await Task.Delay(10);
        }
        Assert.NotNull(askReqId);

        var wrongSessResp = await rpc.DispatchAsync(
            new RpcRequest("req", "r_wrong", "chat.answerUserQuestion", JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                requestId = askReqId,
                sessionId = "sess-other-999",
                answers = new Dictionary<string, string[]> { ["q1"] = ["Yes"] }
            })).RootElement),
            CancellationToken.None);
        Assert.True(wrongSessResp.Ok);
        using (var wrongDoc = JsonDocument.Parse(JsonSerializer.Serialize(wrongSessResp.Data, RpcJsonOptions.Default)))
        {
            Assert.False(wrongDoc.RootElement.GetProperty("submitted").GetBoolean());
        }

        var okSessResp = await rpc.DispatchAsync(
            new RpcRequest("req", "r_ok", "chat.answerUserQuestion", JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                requestId = askReqId,
                sessionId = "sess-owned-1",
                answers = new Dictionary<string, string[]> { ["q1"] = ["Yes"] }
            })).RootElement),
            CancellationToken.None);
        Assert.True(okSessResp.Ok);
        using (var okDoc = JsonDocument.Parse(JsonSerializer.Serialize(okSessResp.Data, RpcJsonOptions.Default)))
        {
            Assert.True(okDoc.RootElement.GetProperty("submitted").GetBoolean());
        }
        await qTask;

        // 3. P1-04: OfficeDiagTargetKey always binds to deliverable .pptx path, never embedded imagePath (logo.png)
        var capturedPostToolTargets = new List<string?>();
        var capturedStopDiagnostics = new List<IReadOnlyList<string>>();
        var diagStep = 0;
        var diagHooks = new AgentHookEngine();
        diagHooks.RegisterHooks(BuiltInHooks.CreateAll());
        diagHooks.RegisterHook(new HookDefinition
        {
            Id = "test.record.office_diag_target",
            Event = HookEvent.PostToolUse,
            Matcher = "office_write",
            ExecutorKind = HookExecutorKind.InProcess,
            Handler = new DelegateHookHandler("test.record.office_diag_target", ctx =>
            {
                capturedPostToolTargets.Add(ctx.Target);
                return HookExecutionResult.None("test.record.office_diag_target");
            })
        });
        diagHooks.RegisterHook(new HookDefinition
        {
            Id = "test.record.stop_diagnostics",
            Event = HookEvent.Stop,
            ExecutorKind = HookExecutorKind.InProcess,
            Handler = new DelegateHookHandler("test.record.stop_diagnostics", ctx =>
            {
                capturedStopDiagnostics.Add(ctx.UnresolvedOfficeDiagnostics?.ToList() ?? []);
                return HookExecutionResult.None("test.record.stop_diagnostics");
            })
        });

        var diagToolResults = new List<ToolResultEvent>();
        using var diagHttp = new HttpClient(new StubHttpHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath != "/api/model-gateway/v1/chat/completions")
            {
                return Task.FromResult(JsonResp("""{"data":[]}"""));
            }

            diagStep++;
            if (diagStep == 1)
            {
                // Deliberately overflow body text with embedded imagePath=logo.png to trigger Tier-1 PPTX audit diagnostic
                var badArgs = JsonSerializer.Serialize(new
                {
                    path = "deck.pptx",
                    slides = new[]
                    {
                        new
                        {
                            layout = "image_text",
                            title = "P1-04 交付件审计测试",
                            imagePath = "logo.png",
                            bullets = new[] { "{{UNFILLED_PLACEHOLDER}}" }
                        }
                    }
                });
                return Task.FromResult(SseToolCallResp("call_pptx_bad", "office_write", badArgs));
            }
            if (diagStep == 2)
            {
                return Task.FromResult(SseTextResp("初稿已生成。"));
            }
            if (diagStep == 3)
            {
                var goodArgs = JsonSerializer.Serialize(new
                {
                    path = "deck.pptx",
                    slides = new[]
                    {
                        new
                        {
                            layout = "image_text",
                            title = "P1-04 修复版",
                            imagePath = "logo.png",
                            bullets = new[] { "核心要点已精简" }
                        }
                    }
                });
                return Task.FromResult(SseToolCallResp("call_pptx_ok", "office_write", goodArgs));
            }
            return Task.FromResult(SseTextResp("PPTX 已修复并通过交付审计。"));
        }));

        var diagLoop = new AgentLoop(
            new CloudApiClient(diagHttp, store),
            db,
            new WorkspaceFileTools(db),
            new RgSearchTool(),
            new CommandTool(),
            new PermissionGuard(),
            spillManager: new ToolOutputSpillManager(Path.Combine(_tempDir, "spill-p104")),
            hookEngine: diagHooks,
            ruleLoader: new WorkspaceRuleLoader(Path.Combine(_tempDir, "user-rules")),
            permissionPolicy: new PermissionPolicyEngine(new PermissionPolicyEngineOptions
            {
                WorkspaceRoot = wsDir,
                UserGlobalPolicyPath = Path.Combine(_tempDir, "user-permissions.json")
            }));
        var diagResult = await diagLoop.ExecuteAsync(
            "s_p104_diag",
            "t_p104_diag",
            "m_p104_diag",
            "gpt-5-mini",
            [new ChatCompletionMessage("user", "生成包含 logo.png 的 deck.pptx")],
            wsDir,
            PermissionModes.AutoExecute,
            (ev, payload) =>
            {
                if (ev == "tool.result" && payload is ToolResultEvent tre)
                {
                    diagToolResults.Add(tre);
                }
            },
            CancellationToken.None,
            persistToDb: false);

        var expectedDeckPath = Path.GetFullPath(Path.Combine(wsDir, "deck.pptx"));
        Assert.NotEmpty(diagToolResults);
        Assert.Equal("completed", diagToolResults[0].Status);
        using (var toolOutDoc = JsonDocument.Parse(diagToolResults[0].ResultJson))
        {
            var toolOutText = toolOutDoc.RootElement.GetProperty("output").GetString()!;
            Assert.Contains(expectedDeckPath, toolOutText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("PLACEHOLDER_RESIDUE", toolOutText, StringComparison.Ordinal);
        }
        Assert.Contains("通过交付审计", diagResult.FinalContent);
        Assert.Equal(4, diagStep);
        Assert.NotEmpty(capturedPostToolTargets);
        Assert.All(capturedPostToolTargets, t => Assert.Equal(expectedDeckPath, t, ignoreCase: true));
        Assert.True(capturedStopDiagnostics.Count >= 2);
        Assert.Contains(capturedStopDiagnostics[0], d => d.Contains("PLACEHOLDER_RESIDUE", StringComparison.Ordinal));
        Assert.Empty(capturedStopDiagnostics[^1]);
    }

    private static HttpResponseMessage JsonResp(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private static HttpResponseMessage SseTextResp(string text)
    {
        var payload = new
        {
            choices = new[]
            {
                new
                {
                    delta = new { content = text },
                    finish_reason = "stop"
                }
            }
        };
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"data: {JsonSerializer.Serialize(payload)}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
        };
    }

    private static HttpResponseMessage SseToolCallResp(string callId, string toolName, string argsJson)
    {
        var payload = new
        {
            choices = new[]
            {
                new
                {
                    delta = new
                    {
                        tool_calls = new[]
                        {
                            new
                            {
                                index = 0,
                                id = callId,
                                type = "function",
                                function = new { name = toolName, arguments = argsJson }
                            }
                        }
                    },
                    finish_reason = "tool_calls"
                }
            }
        };
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"data: {JsonSerializer.Serialize(payload)}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
        };
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request, cancellationToken);
    }

    private sealed class StubBrowserBridge : IBrowserBridge
    {
        private string _url = "https://93.184.216.34";
        private string _title = "Example Portal";

        public Task NavigateAsync(string url, string? waitUntil, CancellationToken ct)
        {
            _url = url;
            return Task.CompletedTask;
        }

        public Task<string> GetCurrentUrlAsync(CancellationToken ct) => Task.FromResult(_url);
        public Task<string> GetPageTitleAsync(CancellationToken ct) => Task.FromResult(_title);

        public Task<string> GetRawAccessibilityTreeJsonAsync(CancellationToken ct)
            => Task.FromResult("""
                {
                  "nodes": [
                    { "nodeId": "1", "backendDOMNodeId": 100, "role": { "value": "RootWebArea" }, "name": { "value": "Example Portal" }, "childIds": ["2"] },
                    { "nodeId": "2", "backendDOMNodeId": 101, "role": { "value": "button" }, "name": { "value": "Sign In" }, "childIds": [] }
                  ]
                }
                """);

        public Task ActByBackendNodeIdAsync(int backendDomNodeId, string action, string? value, CancellationToken ct)
            => Task.CompletedTask;

        public Task<string> ExtractContentAsync(string mode, string? selector, CancellationToken ct)
            => Task.FromResult("# Heading\nContent");

        public Task<byte[]> CaptureScreenshotPngAsync(bool fullPage, CancellationToken ct)
            => Task.FromResult(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

        public Task FocusBrowserPaneAsync(string reason, string instructions, CancellationToken ct)
            => Task.CompletedTask;
    }

    private sealed class TestAllowElevationConfirmService : IRpcElevationConfirmService
    {
        public Task<bool> ConfirmAsync(RpcElevationRequest request, CancellationToken ct = default)
            => Task.FromResult(true);
    }
}
