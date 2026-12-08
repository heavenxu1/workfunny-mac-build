using System.Net;
using System.Text;
using System.Text.Json;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Context;
using WorkFunny.Engine.Hooks;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Tests;

public sealed class DesktopAutomationTests : IDisposable
{
    private readonly string _tempDir;

    public DesktopAutomationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"WorkFunny_DesktopAuto_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of temp dir.
        }
    }

    private sealed class FakeDesktopDriver : IDesktopAutomationDriver
    {
        public DesktopScreenBounds Bounds { get; set; } = new(0, 0, 1920, 1080, 1920, 1080);
        public List<DesktopWindowInfo> Windows { get; } =
        [
            new(1001, "微信", 100, 100, 800, 600, false),
            new(1002, "Microsoft Excel - 财务报表.xlsx", 200, 150, 1200, 800, true),
        ];

        public List<string> Calls { get; } = [];

        public DesktopScreenBounds GetScreenBounds() => Bounds;

        public byte[] CaptureScreenPng(int x, int y, int width, int height)
        {
            Calls.Add($"capture:{x},{y},{width},{height}");
            // Minimal valid PNG header + IEND for deterministic unit test verification.
            return [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        }

        public IReadOnlyList<DesktopWindowInfo> ListVisibleWindows()
        {
            Calls.Add("list_windows");
            return Windows;
        }

        public DesktopWindowInfo? FocusWindow(string? titleContains, long? handle)
        {
            Calls.Add($"focus:{titleContains}:{handle}");
            return Windows.FirstOrDefault(w =>
                (handle is not null && w.Handle == handle.Value) ||
                (!string.IsNullOrWhiteSpace(titleContains) && w.Title.Contains(titleContains, StringComparison.OrdinalIgnoreCase)));
        }

        public void MoveMouse(int x, int y) => Calls.Add($"move:{x},{y}");

        public void MouseClick(int x, int y, string button, int clickCount) =>
            Calls.Add($"click:{x},{y}:{button}:{clickCount}");

        public void MouseDrag(int startX, int startY, int endX, int endY, string button) =>
            Calls.Add($"drag:{startX},{startY}->{endX},{endY}:{button}");

        public void MouseScroll(int x, int y, int delta) =>
            Calls.Add($"scroll:{x},{y}:{delta}");

        public void TypeText(string text) => Calls.Add($"type:{text}");

        public void SendHotkey(IReadOnlyList<string> keys) =>
            Calls.Add($"hotkey:{string.Join("+", keys)}");
    }

    [Fact]
    public void CaptureScreenshot_WritesPngAndPrunesOldFiles()
    {
        var shotsDir = Path.Combine(_tempDir, "shots");
        Directory.CreateDirectory(shotsDir);
        for (var i = 0; i < DesktopAutomationService.MaxScreenshotsPerDir + 5; i++)
        {
            var oldPath = Path.Combine(shotsDir, $"desktop-old-{i:D2}.png");
            File.WriteAllBytes(oldPath, [1, 2, 3]);
            File.SetLastWriteTimeUtc(oldPath, DateTime.UtcNow.AddMinutes(-100 + i));
        }

        var driver = new FakeDesktopDriver();
        var svc = new DesktopAutomationService(driver, shotsDir);

        var res = svc.CaptureScreenshot(10, 20, 800, 600);

        Assert.True(File.Exists(res.FilePath));
        Assert.Equal(800, res.Width);
        Assert.Equal(600, res.Height);
        Assert.Equal(8, res.SizeBytes);
        Assert.Contains("capture:10,20,800,600", driver.Calls);
        Assert.True(Directory.GetFiles(shotsDir, "desktop-*.png").Length <= DesktopAutomationService.MaxScreenshotsPerDir);
    }

    [Fact]
    public void CaptureScreenshot_OutOfBounds_ThrowsInvalidArguments()
    {
        var driver = new FakeDesktopDriver();
        var svc = new DesktopAutomationService(driver, Path.Combine(_tempDir, "shots"));

        var ex = Assert.Throws<ToolExecutionException>(() => svc.CaptureScreenshot(-10, 0, 500, 500));
        Assert.Equal(ToolErrorCode.SCHEMA_VALIDATION, ex.ErrorCode);

        var ex2 = Assert.Throws<ToolExecutionException>(() => svc.CaptureScreenshot(1500, 0, 600, 500));
        Assert.Equal(ToolErrorCode.SCHEMA_VALIDATION, ex2.ErrorCode);
    }

    [Fact]
    public void ListAndFocusWindow_PositiveAndNegative()
    {
        var driver = new FakeDesktopDriver();
        var svc = new DesktopAutomationService(driver, Path.Combine(_tempDir, "shots"));

        var list = svc.ListWindows("Excel");
        Assert.Single(list);
        Assert.Equal(1002, list[0].Handle);

        var focused = svc.FocusWindow(titleContains: "微信");
        Assert.True(focused.Ok);
        Assert.Contains("focus:微信:", driver.Calls);

        var missing = Assert.Throws<ToolExecutionException>(() => svc.FocusWindow(titleContains: "不存在的窗口"));
        Assert.Equal(ToolErrorCode.TARGET_NOT_FOUND, missing.ErrorCode);

        var badArgs = Assert.Throws<ToolExecutionException>(() => svc.FocusWindow());
        Assert.Equal(ToolErrorCode.SCHEMA_VALIDATION, badArgs.ErrorCode);
    }

    [Fact]
    public void PerformMouse_AllActionsAndOutOfBoundsRejection()
    {
        var driver = new FakeDesktopDriver();
        var svc = new DesktopAutomationService(driver, Path.Combine(_tempDir, "shots"));

        Assert.True(svc.PerformMouse("move", 100, 200).Ok);
        Assert.True(svc.PerformMouse("click", 120, 220, button: "left").Ok);
        Assert.True(svc.PerformMouse("double_click", 130, 230).Ok);
        Assert.True(svc.PerformMouse("right_click", 140, 240).Ok);
        Assert.True(svc.PerformMouse("drag", 100, 100, endX: 400, endY: 400).Ok);
        Assert.True(svc.PerformMouse("scroll", 300, 300, delta: -240).Ok);

        Assert.Contains("move:100,200", driver.Calls);
        Assert.Contains("click:120,220:left:1", driver.Calls);
        Assert.Contains("click:130,230:left:2", driver.Calls);
        Assert.Contains("click:140,240:right:1", driver.Calls);
        Assert.Contains("drag:100,100->400,400:left", driver.Calls);
        Assert.Contains("scroll:300,300:-240", driver.Calls);

        var oob = Assert.Throws<ToolExecutionException>(() => svc.PerformMouse("click", 5000, 100));
        Assert.Equal(ToolErrorCode.SCHEMA_VALIDATION, oob.ErrorCode);

        var badDrag = Assert.Throws<ToolExecutionException>(() => svc.PerformMouse("drag", 10, 10));
        Assert.Equal(ToolErrorCode.SCHEMA_VALIDATION, badDrag.ErrorCode);
    }

    [Fact]
    public void PerformKeyboard_UnicodeTypeAndHotkeyAndValidation()
    {
        var driver = new FakeDesktopDriver();
        var svc = new DesktopAutomationService(driver, Path.Combine(_tempDir, "shots"));

        var typed = svc.PerformKeyboard("type", text: "你好，WorkFunny！");
        Assert.True(typed.Ok);
        Assert.Contains("type:你好，WorkFunny！", driver.Calls);

        var hotkey = svc.PerformKeyboard("hotkey", keys: ["ctrl", "shift", "s"]);
        Assert.True(hotkey.Ok);
        Assert.Contains("hotkey:ctrl+shift+s", driver.Calls);

        var emptyText = Assert.Throws<ToolExecutionException>(() => svc.PerformKeyboard("type", text: ""));
        Assert.Equal(ToolErrorCode.SCHEMA_VALIDATION, emptyText.ErrorCode);

        var tooLong = Assert.Throws<ToolExecutionException>(() =>
            svc.PerformKeyboard("type", text: new string('a', DesktopAutomationService.MaxTypeTextLength + 1)));
        Assert.Equal(ToolErrorCode.SCHEMA_VALIDATION, tooLong.ErrorCode);

        var tooManyKeys = Assert.Throws<ToolExecutionException>(() =>
            svc.PerformKeyboard("hotkey", keys: ["ctrl", "alt", "shift", "win", "a", "b", "c"]));
        Assert.Equal(ToolErrorCode.SCHEMA_VALIDATION, tooManyKeys.ErrorCode);
    }

    [Fact]
    public void StaticSystemBlock0_ContainsDesktopAutomationGuidance()
    {
        Assert.Contains("desktop_screenshot", PromptAssembler.StaticSystemBlock0);
        Assert.Contains("desktop_window", PromptAssembler.StaticSystemBlock0);
        Assert.Contains("desktop_mouse", PromptAssembler.StaticSystemBlock0);
        Assert.Contains("desktop_keyboard", PromptAssembler.StaticSystemBlock0);
        Assert.Contains("browser_*", PromptAssembler.StaticSystemBlock0);
    }

    [Fact]
    public async Task AgentLoop_DesktopTools_RespectPermissionModesAndExecuteInAutoExecute()
    {
        var wsDir = Path.Combine(_tempDir, "ws");
        Directory.CreateDirectory(wsDir);
        var store = new DpapiTokenStore(Path.Combine(_tempDir, "tokens"));
        await store.SaveSessionAsync(new AuthSessionDto("jwt-da", new AuthUserDto("u-da", "da@test.local", "DA", "personal", "org-da")));

        var db = new AppDatabase(Path.Combine(_tempDir, "test.db"));
        db.UpsertWorkspace(wsDir);

        var driver = new FakeDesktopDriver();
        var desktopAutomation = new DesktopAutomationService(driver, Path.Combine(_tempDir, "shots"));

        var callCount = 0;
        using var http = new HttpClient(new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":500,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""", Encoding.UTF8, "application/json")
                };
            }

            if (req.RequestUri.AbsolutePath != "/api/model-gateway/v1/chat/completions")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            callCount++;
            if (callCount is 1 or 3)
            {
                var sse = string.Join("\n\n",
                    "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"tc_1\",\"type\":\"function\",\"function\":{\"name\":\"desktop_screenshot\",\"arguments\":\"{}\"}}]},\"finish_reason\":null}]}",
                    "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":1,\"id\":\"tc_2\",\"type\":\"function\",\"function\":{\"name\":\"desktop_mouse\",\"arguments\":\"{\\\"action\\\":\\\"click\\\",\\\"x\\\":120,\\\"y\\\":220}\"}}]},\"finish_reason\":\"tool_calls\"}]}",
                    "data: [DONE]",
                    "");
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                };
            }

            var finalSse = string.Join("\n\n",
                "data: {\"choices\":[{\"delta\":{\"content\":\"已完成处理。\"},\"finish_reason\":\"stop\"}]}",
                "data: [DONE]",
                "");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(finalSse, Encoding.UTF8, "text/event-stream")
            };
        }));

        var cloudApi = new CloudApiClient(http, store);
        var userRulesDir = Path.Combine(_tempDir, "user-rules");
        var userPolicyPath = Path.Combine(_tempDir, "policy.json");
        var loop = new AgentLoop(
            cloudApi,
            db,
            new WorkspaceFileTools(db),
            new RgSearchTool(),
            new CommandTool(),
            new PermissionGuard(),
            spillManager: new ToolOutputSpillManager(Path.Combine(_tempDir, "spill")),
            hookEngine: AgentHookEngine.CreateWithBuiltIns(hookifyRuleEngine: new HookifyRuleEngine(userRulesDir)),
            ruleLoader: new WorkspaceRuleLoader(userRulesDir),
            permissionPolicy: new PermissionPolicyEngine(new PermissionPolicyEngineOptions
            {
                WorkspaceRoot = wsDir,
                UserGlobalPolicyPath = userPolicyPath
            }),
            desktopAutomation: desktopAutomation);

        // 1. In ReadOnly mode, desktop_screenshot succeeds while desktop_mouse is denied.
        var sessionRo = db.EnsureSession("s-ro", "RO", "gpt-5-mini", null, null, WorkModes.Standard);
        var roResults = new List<ToolResultEvent>();
        var roRes = await loop.ExecuteAsync(
            sessionRo.Id,
            "t-ro",
            "m-ro",
            "gpt-5-mini",
            [new ChatCompletionMessage("user", "截屏并点击 (120,220)")],
            wsDir,
            PermissionModes.ReadOnly,
            (ev, payload) =>
            {
                if (ev == "tool.result" && payload is ToolResultEvent tre)
                {
                    roResults.Add(tre);
                }
            },
            CancellationToken.None,
            persistToDb: false);

        Assert.Contains("已完成处理。", roRes.FinalContent);
        Assert.Contains(roResults, r => r.ToolName == "desktop_screenshot" && r.Status == "completed");
        Assert.Contains(roResults, r => r.ToolName == "desktop_mouse" && r.Status == "denied");
        Assert.DoesNotContain("click:120,220:left:1", driver.Calls);

        // 2. In AutoExecute mode, both tools execute cleanly through AgentLoop.
        var sessionAuto = db.EnsureSession("s-auto", "Auto", "gpt-5-mini", null, null, WorkModes.Standard);
        var autoResults = new List<ToolResultEvent>();
        var autoRes = await loop.ExecuteAsync(
            sessionAuto.Id,
            "t-auto",
            "m-auto",
            "gpt-5-mini",
            [new ChatCompletionMessage("user", "截屏并点击 (120,220)")],
            wsDir,
            PermissionModes.AutoExecute,
            (ev, payload) =>
            {
                if (ev == "tool.result" && payload is ToolResultEvent tre)
                {
                    autoResults.Add(tre);
                }
            },
            CancellationToken.None,
            persistToDb: false);

        Assert.Contains("已完成处理。", autoRes.FinalContent);
        Assert.Equal(2, autoResults.Count);
        Assert.All(autoResults, r => Assert.Equal("completed", r.Status));
        Assert.Contains("click:120,220:left:1", driver.Calls);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
