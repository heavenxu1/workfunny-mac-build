using System.Net;
using System.Text;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Tests;

public sealed class ToolsAndPermissionTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_tools_test_{Guid.NewGuid():N}");

    public ToolsAndPermissionTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void PermissionGuard_EnforcesThreeLevelsAndHighRiskCommands()
    {
        var inside = Path.Combine(_tempDir, "src", "file.cs");
        var outside = Path.Combine(Path.GetTempPath(), "outside.cs");

        Assert.Equal(PermissionDecision.Denied, PermissionGuard.CheckFileAccess(PermissionModes.ReadOnly, _tempDir, inside, isWrite: true).Decision);
        Assert.Equal(PermissionDecision.Allowed, PermissionGuard.CheckFileAccess(PermissionModes.ReadOnly, _tempDir, inside, isWrite: false).Decision);
        Assert.Equal(PermissionDecision.Allowed, PermissionGuard.CheckFileAccess(PermissionModes.WorkspaceWrite, _tempDir, inside, isWrite: true).Decision);
        Assert.Equal(PermissionDecision.NeedsConfirmation, PermissionGuard.CheckFileAccess(PermissionModes.WorkspaceWrite, _tempDir, outside, isWrite: true).Decision);
        Assert.Equal(PermissionDecision.NeedsConfirmation, PermissionGuard.CheckFileAccess(PermissionModes.AutoExecute, _tempDir, outside, isWrite: true).Decision);

        Assert.Equal(PermissionDecision.Denied, PermissionGuard.CheckCommand(PermissionModes.ReadOnly, "dir").Decision);
        Assert.Equal(PermissionDecision.Allowed, PermissionGuard.CheckCommand(PermissionModes.WorkspaceWrite, "dotnet --version").Decision);
        Assert.Equal(PermissionDecision.NeedsConfirmation, PermissionGuard.CheckCommand(PermissionModes.WorkspaceWrite, "rm -rf ./dist").Decision);
        Assert.Equal(PermissionDecision.NeedsConfirmation, PermissionGuard.CheckCommand(PermissionModes.WorkspaceWrite, "Remove-Item -Recurse -Force build").Decision);
        Assert.Equal(PermissionDecision.NeedsConfirmation, PermissionGuard.CheckCommand(PermissionModes.WorkspaceWrite, "del /f /q foo.txt").Decision);
        Assert.Equal(PermissionDecision.Allowed, PermissionGuard.CheckCommand(PermissionModes.AutoExecute, "rm -rf ./dist").Decision);
    }

    [Fact]
    public void PermissionModes_Normalize_SupportsSnakeCaseAndLegacyPascalCase()
    {
        Assert.Equal(PermissionModes.Plan, PermissionModes.Normalize("plan"));
        Assert.Equal(PermissionModes.ReadOnly, PermissionModes.Normalize("read_only"));
        Assert.Equal(PermissionModes.ReadOnly, PermissionModes.Normalize("ReadOnly"));
        Assert.Equal(PermissionModes.Default, PermissionModes.Normalize("default"));
        Assert.Equal(PermissionModes.Default, PermissionModes.Normalize("workspace_write"));
        Assert.Equal(PermissionModes.Default, PermissionModes.Normalize("WorkspaceWrite"));
        Assert.Equal(PermissionModes.AcceptEdits, PermissionModes.Normalize("accept_edits"));
        Assert.Equal(PermissionModes.AcceptEdits, PermissionModes.Normalize("AcceptEdits"));
        Assert.Equal(PermissionModes.AutoExecute, PermissionModes.Normalize("auto_execute"));
        Assert.Equal(PermissionModes.AutoExecute, PermissionModes.Normalize("AutoExecute"));
        Assert.Equal(PermissionModes.DontAsk, PermissionModes.Normalize("dont_ask"));
        Assert.Equal(PermissionModes.DontAsk, PermissionModes.Normalize("DontAsk"));
        Assert.Equal(PermissionModes.Default, PermissionModes.Normalize("unknown_mode"));
        Assert.Equal(PermissionModes.Default, PermissionModes.Normalize(null));
        Assert.False(PermissionModes.IsValid("unknown_mode"));
        Assert.True(PermissionModes.IsValid("read_only"));
    }

    [Fact]
    public void PermissionGuard_FrontendSnakeCaseReadOnly_DeniesWriteAndCommand()
    {
        var inside = Path.Combine(_tempDir, "target.txt");
        Assert.Equal(PermissionDecision.Denied, PermissionGuard.CheckFileAccess("read_only", _tempDir, inside, isWrite: true).Decision);
        Assert.Equal(PermissionDecision.Denied, PermissionGuard.CheckCommand("read_only", "echo hi").Decision);
        Assert.Equal(PermissionDecision.Allowed, PermissionGuard.CheckFileAccess("read_only", _tempDir, inside, isWrite: false).Decision);
    }

    [Fact]
    public async Task PermissionGuard_ConcurrentConfirmations_AllResolveInOrderWithoutLoss()
    {
        var guard = new PermissionGuard();
        var emitted = new List<ToolConfirmRequestEvent>();
        var gate = new object();
        guard.EventEmitted += evt =>
        {
            if (evt.Event == "tool.confirmRequest" && evt.Payload is ToolConfirmRequestEvent req)
            {
                lock (gate)
                {
                    emitted.Add(req);
                }
            }
        };

        var t1 = guard.RequestConfirmationAsync("s1", "t1", "c1", "read_file", "outside", "C:\\ext\\1.txt", "{\"path\":\"C:\\\\ext\\\\1.txt\"}", CancellationToken.None);
        var t2 = guard.RequestConfirmationAsync("s1", "t1", "c2", "read_file", "outside", "C:\\ext\\2.txt", "{\"path\":\"C:\\\\ext\\\\2.txt\"}", CancellationToken.None);
        var t3 = guard.RequestConfirmationAsync("s1", "t1", "c3", "read_file", "outside", "C:\\ext\\3.txt", "{\"path\":\"C:\\\\ext\\\\3.txt\"}", CancellationToken.None);

        Assert.Equal(3, emitted.Count);
        Assert.All(emitted, e =>
        {
            Assert.False(string.IsNullOrWhiteSpace(e.Target));
            Assert.False(string.IsNullOrWhiteSpace(e.ArgumentsJson));
        });

        Assert.True(guard.ResolveConfirmation(emitted[0].RequestId, true));
        Assert.True(guard.ResolveConfirmation(emitted[1].RequestId, false));
        Assert.True(guard.ResolveConfirmation(emitted[2].RequestId, true));

        var results = await Task.WhenAll(t1, t2, t3);
        Assert.Equal(new[] { true, false, true }, results);
    }

    [Fact]
    public void PermissionGuard_MinPrivilege_MonotonicallyLowersSubagentMode()
    {
        Assert.Equal(PermissionModes.ReadOnly, PermissionGuard.MinPrivilege(PermissionModes.ReadOnly, PermissionModes.Default));
        Assert.Equal(PermissionModes.ReadOnly, PermissionGuard.MinPrivilege(PermissionModes.ReadOnly, PermissionModes.AutoExecute));
        Assert.Equal(PermissionModes.Plan, PermissionGuard.MinPrivilege(PermissionModes.Plan, PermissionModes.Default));
        Assert.Equal(PermissionModes.Default, PermissionGuard.MinPrivilege(PermissionModes.Default, PermissionModes.AutoExecute));
        Assert.Equal(PermissionModes.ReadOnly, PermissionGuard.MinPrivilege(PermissionModes.AutoExecute, PermissionModes.ReadOnly));
        Assert.Equal(PermissionModes.DontAsk, PermissionGuard.MinPrivilege(PermissionModes.DontAsk, PermissionModes.Default));
    }

    [Fact]
    public void PermissionGuard_CheckMcpToolAndWebFetch_EnforceConfirmationAndDeny()
    {
        Assert.Equal(PermissionDecision.NeedsConfirmation, PermissionGuard.CheckMcpTool(PermissionModes.Default, "mcp__db__delete_row").Decision);
        Assert.Equal(PermissionDecision.NeedsConfirmation, PermissionGuard.CheckMcpTool(PermissionModes.Default, "mcp__slack__send_message").Decision);
        Assert.Equal(PermissionDecision.NeedsConfirmation, PermissionGuard.CheckMcpTool(PermissionModes.Default, "mcp__fs__write_file").Decision);
        Assert.Equal(PermissionDecision.Denied, PermissionGuard.CheckMcpTool(PermissionModes.ReadOnly, "mcp__db__delete_row").Decision);
        Assert.Equal(PermissionDecision.Denied, PermissionGuard.CheckMcpTool(PermissionModes.DontAsk, "mcp__db__delete_row").Decision);
        Assert.Equal(PermissionDecision.Allowed, PermissionGuard.CheckMcpTool(PermissionModes.AutoExecute, "mcp__db__delete_row").Decision);
        Assert.Equal(PermissionDecision.Allowed, PermissionGuard.CheckMcpTool(PermissionModes.Default, "mcp__db__list_tables").Decision);

        Assert.Equal(PermissionDecision.NeedsConfirmation, PermissionGuard.CheckWebFetch(PermissionModes.Default, "https://example.com").Decision);
        Assert.Equal(PermissionDecision.Denied, PermissionGuard.CheckWebFetch(PermissionModes.DontAsk, "https://example.com").Decision);
        Assert.Equal(PermissionDecision.Allowed, PermissionGuard.CheckWebFetch(PermissionModes.AutoExecute, "https://example.com").Decision);
    }

    [Fact]
    public void WorkspaceFileTools_ListDir_RespectsGitIgnore()
    {
        File.WriteAllText(Path.Combine(_tempDir, ".gitignore"), "*.log\nignored_dir/\n");
        File.WriteAllText(Path.Combine(_tempDir, "keep.txt"), "ok");
        File.WriteAllText(Path.Combine(_tempDir, "debug.log"), "skip");
        Directory.CreateDirectory(Path.Combine(_tempDir, "ignored_dir"));
        Directory.CreateDirectory(Path.Combine(_tempDir, "node_modules"));
        Directory.CreateDirectory(Path.Combine(_tempDir, "src"));

        var tools = new WorkspaceFileTools();
        var list = tools.ListDir(_tempDir);
        var names = list.Entries.Select(e => e.Name).ToList();

        Assert.Contains("keep.txt", names);
        Assert.Contains("src", names);
        Assert.DoesNotContain("debug.log", names);
        Assert.DoesNotContain("ignored_dir", names);
        Assert.DoesNotContain("node_modules", names);
    }

    [Fact]
    public void WorkspaceFileTools_ListDir_SerializesDistinctPathAndFullPathForFrontendTree()
    {
        var dirA = Path.Combine(_tempDir, ".agents");
        var dirB = Path.Combine(_tempDir, "scripts");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        File.WriteAllText(Path.Combine(dirA, "hooks.json"), "{}");

        var tools = new WorkspaceFileTools();
        var list = tools.ListDir(_tempDir);
        var json = System.Text.Json.JsonSerializer.Serialize(
            list,
            new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase });
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var entries = doc.RootElement.GetProperty("entries").EnumerateArray().ToList();

        Assert.Equal(2, entries.Count);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in entries)
        {
            var path = item.GetProperty("path").GetString();
            var fullPath = item.GetProperty("fullPath").GetString();
            Assert.False(string.IsNullOrWhiteSpace(path));
            Assert.Equal(fullPath, path);
            Assert.True(paths.Add(path!));
        }

        // Expanding one directory path loads only its own children
        var subList = tools.ListDir(_tempDir, list.Entries.First(e => e.Name == ".agents").Path);
        Assert.Single(subList.Entries);
        Assert.Equal("hooks.json", subList.Entries[0].Name);
    }

    [Fact]
    public void WorkspaceFileTools_ReadFile_DetectsUtf8AndGbk()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var tools = new WorkspaceFileTools();

        var utf8Path = Path.Combine(_tempDir, "utf8.txt");
        File.WriteAllText(utf8Path, "你好 UTF-8\n第二行", new UTF8Encoding(false));
        var utf8Res = tools.ReadFile(_tempDir, "utf8.txt");
        Assert.Equal("utf-8", utf8Res.EncodingName);
        Assert.Contains("你好 UTF-8", utf8Res.Content);

        var gbkPath = Path.Combine(_tempDir, "gbk.txt");
        File.WriteAllBytes(gbkPath, Encoding.GetEncoding(936).GetBytes("中文 GBK 测试"));
        var gbkRes = tools.ReadFile(_tempDir, "gbk.txt");
        Assert.Equal("gbk", gbkRes.EncodingName);
        Assert.Equal("中文 GBK 测试", gbkRes.Content);
    }

    [Fact]
    public void WorkspaceFileTools_EditFile_GeneratesUnifiedDiff_AndUndoRestores()
    {
        var tools = new WorkspaceFileTools();
        var filePath = Path.Combine(_tempDir, "sample.txt");
        File.WriteAllText(filePath, "line1\nline2\nline3\n", new UTF8Encoding(false));

        var editRes = tools.EditFile(_tempDir, "sample.txt", "line2", "line2_edited");
        Assert.True(editRes.Saved);
        Assert.NotNull(editRes.Diff);
        Assert.Contains("-line2", editRes.Diff);
        Assert.Contains("+line2_edited", editRes.Diff);
        Assert.Contains("line2_edited", File.ReadAllText(filePath));

        var undoRes = tools.Undo(_tempDir, "sample.txt");
        Assert.True(undoRes.Restored);
        Assert.Equal("line1\nline2\nline3\n", File.ReadAllText(filePath));
    }

    [Fact]
    public async Task RgSearchTool_FindsPatternInWorkspace()
    {
        File.WriteAllText(Path.Combine(_tempDir, "hello.cs"), "public class HelloWorld {}\n");
        var rg = new RgSearchTool();

        var res = await rg.SearchAsync(_tempDir, "HelloWorld");
        Assert.Single(res.Matches);
        Assert.Equal("hello.cs", res.Matches[0].File);
        Assert.Equal(1, res.Matches[0].Line);
    }

    [Fact]
    public async Task WebFetchTool_Follows302RedirectTo200_AndReturnsContent()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsoluteUri == "https://93.184.216.34/start")
            {
                var redir = new HttpResponseMessage(HttpStatusCode.Redirect);
                redir.Headers.Location = new Uri("/final", UriKind.Relative);
                return redir;
            }

            if (req.RequestUri.AbsoluteUri == "https://93.184.216.34/final")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html><body><h1>Redirect Target</h1><p>Loaded cleanly.</p></body></html>", Encoding.UTF8, "text/html")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var tool = new WebFetchTool(http);

        var res = await tool.FetchAsync("https://93.184.216.34/start");
        Assert.Equal("https://93.184.216.34/final", res.Url);
        Assert.Contains("# Redirect Target", res.Content);
        Assert.Contains("Loaded cleanly.", res.Content);
    }

    [Theory]
    [InlineData("http://127.0.0.1/admin")]
    [InlineData("http://100.64.0.1/cgnat")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://224.0.0.1/multicast")]
    public async Task WebFetchTool_Blocks302RedirectToBlockedSsrfTarget(string evilLocation)
    {
        var secondHopCalled = false;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsoluteUri == "https://93.184.216.34/open-redirect")
            {
                var redir = new HttpResponseMessage(HttpStatusCode.Found);
                redir.Headers.Location = new Uri(evilLocation, UriKind.Absolute);
                return redir;
            }

            secondHopCalled = true;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var http = new HttpClient(handler);
        var tool = new WebFetchTool(http);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => tool.FetchAsync("https://93.184.216.34/open-redirect"));
        Assert.Contains("SSRF blocked", ex.Message);
        Assert.False(secondHopCalled);
    }

    [Fact]
    public async Task WebFetchTool_DecodesGbkChineseHtml_WithoutMojibake()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var gbk = Encoding.GetEncoding(936);
        var html = "<html><head><meta charset=\"gbk\"></head><body><h1>政务公告</h1><p>中文GBK正文内容</p></body></html>";
        var htmlBytes = gbk.GetBytes(html);

        var handler = new StubHttpMessageHandler((_, _) =>
        {
            var msg = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(htmlBytes)
            };
            msg.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/html")
            {
                CharSet = "gbk"
            };
            return msg;
        });

        using var http = new HttpClient(handler);
        var tool = new WebFetchTool(http);

        var res = await tool.FetchAsync("https://93.184.216.34/gov.html");
        Assert.Contains("# 政务公告", res.Content);
        Assert.Contains("中文GBK正文内容", res.Content);
        Assert.DoesNotContain('\uFFFD', res.Content);

        // Also verify fallback decoding when Content-Type charset header is absent
        var decodedFallback = WebFetchTool.DecodeBody(gbk.GetBytes("<h1>无头声明GBK</h1><p>测试解码</p>"), headerCharset: null);
        Assert.Contains("无头声明GBK", decodedFallback);
        Assert.Contains("测试解码", decodedFallback);
    }

    [Fact]
    public async Task WebFetchTool_ConnectCallback_BlocksDnsRebindingToPrivateOrCgnatIp()
    {
        using var socketsHandler = WebFetchTool.CreateSsrfSafeSocketsHandler((_, _) =>
            Task.FromResult(new[] { IPAddress.Parse("100.64.0.1") }));
        using var http = new HttpClient(socketsHandler);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync("http://rebind.example.com/"));
        Assert.IsType<InvalidOperationException>(ex.InnerException);
        Assert.Contains("SSRF blocked", ex.InnerException!.Message);

        Assert.True(WebFetchTool.IsBlockedIpAddress(IPAddress.Parse("100.64.0.1")));
        Assert.True(WebFetchTool.IsBlockedIpAddress(IPAddress.Parse("169.254.169.254")));
        Assert.True(WebFetchTool.IsBlockedIpAddress(IPAddress.Parse("224.0.0.1")));
        Assert.True(WebFetchTool.IsBlockedIpAddress(IPAddress.Parse("240.0.0.1")));
        Assert.True(WebFetchTool.IsBlockedIpAddress(IPAddress.Parse("ff02::1")));
        Assert.False(WebFetchTool.IsBlockedIpAddress(IPAddress.Parse("93.184.216.34")));
    }

    [Fact]
    public async Task WebFetchTool_AllowsTunFakeIpForPublicDomain_WhileBlockingDirectLiteralAndGatewayIps()
    {
        // Positive: Clash/Mihomo/sing-box TUN Fake-IP (198.18.1.240 & fdfe:dcba:9876::2:1) resolved for public domain is permitted
        var validatedUri = await WebFetchTool.ValidateUrlAndCheckSsrfAsync(
            "https://learn.microsoft.com/en-us/dotnet/core/releases-and-support",
            CancellationToken.None,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("198.18.1.240") }));
        Assert.Equal("learn.microsoft.com", validatedUri.DnsSafeHost);

        var (navAllowed, navReason) = await WebFetchTool.ValidateNavigationTargetAsync(
            "https://learn.microsoft.com/en-us/dotnet/core/releases-and-support",
            asyncDnsResolver: (_, _) => Task.FromResult(new[] { IPAddress.Parse("fdfe:dcba:9876::2:1") }));
        Assert.True(navAllowed, navReason);

        Assert.True(WebFetchTool.ValidateNavigationTargetSync(
            "https://learn.microsoft.com/en-us/dotnet/core/releases-and-support",
            out var syncReason,
            syncDnsResolver: _ => [IPAddress.Parse("198.19.42.88")]));
        Assert.Null(syncReason);

        // Counter-example 1: Direct IP literal 198.18.1.240 is STILL blocked
        var directEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WebFetchTool.ValidateUrlAndCheckSsrfAsync("https://198.18.1.240/secret"));
        Assert.Contains("SSRF blocked", directEx.Message, StringComparison.Ordinal);

        // Counter-example 2: Local TUN adapter gateway IP (198.18.0.1 / fdfe:dcba:9876::1) is STILL blocked even via hostname
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WebFetchTool.ValidateUrlAndCheckSsrfAsync(
                "https://tun-gateway.example.com/",
                CancellationToken.None,
                (_, _) => Task.FromResult(new[] { IPAddress.Parse("198.18.0.1") })));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WebFetchTool.ValidateUrlAndCheckSsrfAsync(
                "https://tun-v6-gateway.example.com/",
                CancellationToken.None,
                (_, _) => Task.FromResult(new[] { IPAddress.Parse("fdfe:dcba:9876::1") })));
    }

    [Theory]
    [InlineData("mcp__crm__get_address", false)]
    [InlineData("mcp__app__get_settings", false)]
    [InlineData("mcp__sys__get_runtime", false)]
    [InlineData("mcp__blog__list_posts", false)]
    [InlineData("mcp__docs__read_setup", false)]
    [InlineData("mcp__db__delete_row", true)]
    [InlineData("mcp__feishu__sendMessage", true)]
    [InlineData("mcp__db__executeSQL", true)]
    [InlineData("mcp__crm__addUser", true)]
    [InlineData("mcp__fs__writeFile", true)]
    [InlineData("mcp__cfg__setOption", true)]
    public void PermissionGuard_IsDangerousMcpTool_DistinguishesReadOnlyWordsFromCamelCaseMutations(string toolName, bool expectedDangerous)
    {
        Assert.Equal(expectedDangerous, PermissionGuard.IsDangerousMcpTool(toolName));
        var check = PermissionGuard.CheckMcpTool(PermissionModes.Default, toolName);
        Assert.Equal(expectedDangerous ? PermissionDecision.NeedsConfirmation : PermissionDecision.Allowed, check.Decision);
    }
}
