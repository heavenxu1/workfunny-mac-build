using System.Diagnostics;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Rpc;

namespace WorkFunny.Engine.Tests;

public sealed class WebViewSecurityPolicyTests
{
    [Theory]
    [InlineData("https://app.workfunny.local/")]
    [InlineData("https://app.workfunny.local/index.html")]
    [InlineData("https://app.workfunny.local/chat?sessionId=abc")]
    [InlineData("HTTPS://APP.WORKFUNNY.LOCAL/index.html")]
    public void IsMessageSourceAllowed_ProductionOrigin_AllowedInReleaseAndDebug(string sourceUri)
    {
        Assert.True(WebViewSecurityPolicy.IsMessageSourceAllowed(sourceUri, isDebugBuild: false, devUrl: null));
        Assert.True(WebViewSecurityPolicy.IsMessageSourceAllowed(sourceUri, isDebugBuild: false, devUrl: "http://localhost:5173"));
        Assert.True(WebViewSecurityPolicy.IsMessageSourceAllowed(sourceUri, isDebugBuild: true, devUrl: "http://localhost:5173"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("about:blank")]
    [InlineData("file:///C:/a.html")]
    [InlineData("http://app.workfunny.local/")]
    [InlineData("https://app.workfunny.local:8443/index.html")]
    [InlineData("https://app.workfunny.local.evil.com/")]
    [InlineData("https://app.workfunny.local@evil.com/")]
    [InlineData("https://evil.com/")]
    [InlineData("http://localhost:9999/")]
    [InlineData("javascript:alert(1)")]
    public void IsMessageSourceAllowed_ForgedOrUntrustedSources_Rejected(string? sourceUri)
    {
        Assert.False(WebViewSecurityPolicy.IsMessageSourceAllowed(sourceUri, isDebugBuild: false, devUrl: "http://localhost:5173"));
        Assert.False(WebViewSecurityPolicy.IsMessageSourceAllowed(sourceUri, isDebugBuild: true, devUrl: "http://localhost:5173"));
    }

    [Fact]
    public void ResolveAllowedDevOrigin_And_MessageSource_HonorDevUrlOnlyInDebugBuild()
    {
        // Release build MUST NEVER honor WORKFUNNY_UI_DEV_URL
        Assert.Null(WebViewSecurityPolicy.ResolveAllowedDevOrigin("http://localhost:5173", isDebugBuild: false));
        Assert.False(WebViewSecurityPolicy.IsMessageSourceAllowed("http://localhost:5173/", isDebugBuild: false, devUrl: "http://localhost:5173"));
        Assert.False(WebViewSecurityPolicy.IsNavigationAllowed("http://localhost:5173/index.html", isDebugBuild: false, devUrl: "http://localhost:5173"));

        // Debug build honors exact origin only
        Assert.Equal("http://localhost:5173", WebViewSecurityPolicy.ResolveAllowedDevOrigin("http://localhost:5173/sub/path?x=1", isDebugBuild: true));
        Assert.True(WebViewSecurityPolicy.IsMessageSourceAllowed("http://localhost:5173/chat", isDebugBuild: true, devUrl: "http://localhost:5173"));
        Assert.False(WebViewSecurityPolicy.IsMessageSourceAllowed("http://localhost:9999/", isDebugBuild: true, devUrl: "http://localhost:5173"));
        Assert.False(WebViewSecurityPolicy.IsMessageSourceAllowed("https://localhost:5173/", isDebugBuild: true, devUrl: "http://localhost:5173"));
        Assert.False(WebViewSecurityPolicy.IsMessageSourceAllowed("http://127.0.0.1:5173/", isDebugBuild: true, devUrl: "http://localhost:5173"));

        // Invalid dev URLs rejected even in Debug
        Assert.Null(WebViewSecurityPolicy.ResolveAllowedDevOrigin("file:///C:/ui/index.html", isDebugBuild: true));
        Assert.Null(WebViewSecurityPolicy.ResolveAllowedDevOrigin("javascript:alert(1)", isDebugBuild: true));
        Assert.Null(WebViewSecurityPolicy.ResolveAllowedDevOrigin("not-a-valid-url", isDebugBuild: true));
    }

    [Theory]
    [InlineData("https://app.workfunny.local/index.html", false, null, true)]
    [InlineData("https://app.workfunny.local/settings", true, "http://localhost:5173", true)]
    [InlineData("http://localhost:5173/settings", true, "http://localhost:5173", true)]
    [InlineData("http://localhost:5173/settings", false, "http://localhost:5173", false)]
    [InlineData("https://evil.com/", true, "http://localhost:5173", false)]
    [InlineData("https://evil.com/", false, null, false)]
    [InlineData("javascript:alert(1)", true, "http://localhost:5173", false)]
    [InlineData("file:///C:/Windows/win.ini", true, "http://localhost:5173", false)]
    [InlineData("data:text/html,<script>alert(1)</script>", false, null, false)]
    [InlineData("about:blank", false, null, false)]
    public void IsNavigationAllowed_EnforcesSameOriginLock(
        string targetUri,
        bool isDebugBuild,
        string? devUrl,
        bool expectedAllowed)
    {
        Assert.Equal(
            expectedAllowed,
            WebViewSecurityPolicy.IsNavigationAllowed(targetUri, isDebugBuild, devUrl));
    }

    [Fact]
    public void ProductionContentSecurityPolicy_ContainsExactRequiredDirectives_AndForbidsUnsafeEvalOrRemoteImages()
    {
        var csp = WebViewSecurityPolicy.ProductionContentSecurityPolicy;
        var directives = csp.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        Assert.Contains("default-src 'self'", directives);
        Assert.Contains("script-src 'self'", directives);
        Assert.Contains("style-src 'self' 'unsafe-inline'", directives);
        Assert.Contains("font-src 'self' data:", directives);
        Assert.Contains("img-src 'self' data: blob:", directives);
        Assert.Contains("worker-src 'self' blob:", directives);

        Assert.DoesNotContain("unsafe-eval", csp, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("http:", csp, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("https:", csp, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("*", csp, StringComparison.Ordinal);

        var scriptDirective = directives.Single(d => d.StartsWith("script-src", StringComparison.Ordinal));
        Assert.DoesNotContain("unsafe-inline", scriptDirective, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("https://app.workfunny.local/index.html", false, true)]
    [InlineData("https://app.workfunny.local/", false, true)]
    [InlineData("https://app.workfunny.local/index.html", true, false)]
    [InlineData("http://localhost:5173/index.html", true, false)]
    [InlineData("http://localhost:5173/index.html", false, false)]
    [InlineData("http://app.workfunny.local/index.html", false, false)]
    [InlineData("https://evil.com/index.html", false, false)]
    [InlineData(null, false, false)]
    public void ShouldInjectProductionCsp_OnlyInProductionVirtualHostMode(
        string? requestUri,
        bool isDevServerMode,
        bool expectedInject)
    {
        Assert.Equal(
            expectedInject,
            WebViewSecurityPolicy.ShouldInjectProductionCsp(requestUri, isDevServerMode));
    }

    [Theory]
    [InlineData("https://work.funny.gs.cn/docs")]
    [InlineData("http://example.com/path?q=1#hash")]
    public void ValidateExternalUrl_AllowsHttpAndHttps(string rawUrl)
    {
        var ok = WebViewSecurityPolicy.ValidateExternalUrl(rawUrl, out var safeUri, out var errorReason);

        Assert.True(ok);
        Assert.NotNull(safeUri);
        Assert.Null(errorReason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("file:///C:/Windows/System32/cmd.exe")]
    [InlineData("javascript:alert(document.cookie)")]
    [InlineData("vbscript:msgbox(1)")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("cmd:calc.exe")]
    [InlineData("ms-msdt:/id PCWDiagnostic")]
    [InlineData(@"\\attacker\share\payload.exe")]
    [InlineData("//attacker/share/payload.exe")]
    [InlineData("http:example.com")]
    [InlineData("https://example.com/\r\n")]
    [InlineData("https://example.com/\0")]
    public void ValidateExternalUrl_BlocksDangerousSchemesAndUncPaths(string? rawUrl)
    {
        var ok = WebViewSecurityPolicy.ValidateExternalUrl(rawUrl, out var safeUri, out var errorReason);

        Assert.False(ok);
        Assert.Null(safeUri);
        Assert.False(string.IsNullOrWhiteSpace(errorReason));
    }

    [Fact]
    public void TryResolveVirtualHostFile_ServesValidFilesAndBlocksPathTraversal()
    {
        var tempParent = Path.Combine(Path.GetTempPath(), $"wf_vhost_{Guid.NewGuid():N}");
        var uiRoot = Path.Combine(tempParent, "ui");
        var assetsDir = Path.Combine(uiRoot, "assets");
        Directory.CreateDirectory(assetsDir);

        var indexPath = Path.Combine(uiRoot, "index.html");
        var secretOutsidePath = Path.Combine(tempParent, "secret.txt");
        File.WriteAllText(indexPath, "<html><body>ok</body></html>");
        File.WriteAllText(secretOutsidePath, "TOP_SECRET");

        try
        {
            Assert.True(WebViewSecurityPolicy.TryResolveVirtualHostFile(
                uiRoot,
                "https://app.workfunny.local/index.html",
                out var resolvedIndex,
                out var indexContentType));
            Assert.Equal(Path.GetFullPath(indexPath), resolvedIndex);
            Assert.Equal("text/html; charset=utf-8", indexContentType);

            Assert.True(WebViewSecurityPolicy.TryResolveVirtualHostFile(
                uiRoot,
                "https://app.workfunny.local/",
                out var resolvedRoot,
                out var rootContentType));
            Assert.Equal(Path.GetFullPath(indexPath), resolvedRoot);
            Assert.Equal("text/html; charset=utf-8", rootContentType);

            // Traversal counter-examples MUST fail closed even when secretOutsidePath exists
            var traversalUris = new[]
            {
                "https://app.workfunny.local/../secret.txt",
                "https://app.workfunny.local/assets/../../secret.txt",
                "https://app.workfunny.local/%2e%2e/secret.txt",
                "https://app.workfunny.local/%252e%252e/secret.txt",
                @"https://app.workfunny.local/..\secret.txt",
                "https://app.workfunny.local/index.html::$DATA",
                "https://evil.com/index.html",
                "http://app.workfunny.local/index.html",
                "file:///C:/index.html"
            };

            foreach (var badUri in traversalUris)
            {
                Assert.False(
                    WebViewSecurityPolicy.TryResolveVirtualHostFile(uiRoot, badUri, out var blockedPath, out var blockedMime),
                    $"Expected '{badUri}' to be blocked.");
                Assert.Equal(string.Empty, blockedPath);
                Assert.Equal(string.Empty, blockedMime);
            }
        }
        finally
        {
            if (Directory.Exists(tempParent))
            {
                try { Directory.Delete(tempParent, recursive: true); } catch { }
            }
        }
    }

    [Theory]
    [InlineData("index.html", "text/html; charset=utf-8")]
    [InlineData("assets/main.js", "application/javascript; charset=utf-8")]
    [InlineData("assets/worker.mjs", "application/javascript; charset=utf-8")]
    [InlineData("assets/style.css", "text/css; charset=utf-8")]
    [InlineData("icons/logo.svg", "image/svg+xml")]
    [InlineData("icons/app.png", "image/png")]
    [InlineData("images/bg.jpg", "image/jpeg")]
    [InlineData("images/hero.webp", "image/webp")]
    [InlineData("fonts/inter.woff2", "font/woff2")]
    [InlineData("manifest.json", "application/json; charset=utf-8")]
    [InlineData("wasm/core.wasm", "application/wasm")]
    public void TryResolveVirtualHostFile_MapsExpectedMimeTypes(string relativePath, string expectedContentType)
    {
        var uiRoot = Path.Combine(Path.GetTempPath(), $"wf_mime_{Guid.NewGuid():N}");
        var uri = $"https://app.workfunny.local/{relativePath}";

        var ok = WebViewSecurityPolicy.TryResolveVirtualHostFile(uiRoot, uri, out var fullPath, out var contentType);

        Assert.True(ok);
        Assert.StartsWith(Path.GetFullPath(uiRoot), fullPath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(expectedContentType, contentType);
    }

    [Fact]
    public void TryResolveVirtualHostFile_BlocksIntermediateDirectoryJunction_AndAllowsNormalSubdirectory()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var tempRoot = Path.Combine(Path.GetTempPath(), $"wf_vhost_junc_{Guid.NewGuid():N}");
        var outsideDir = Path.Combine(tempRoot, "outside");
        var uiRoot = Path.Combine(tempRoot, "ui");
        var normalSubDir = Path.Combine(uiRoot, "sub");
        var junctionDir = Path.Combine(uiRoot, "linked");

        Directory.CreateDirectory(outsideDir);
        Directory.CreateDirectory(normalSubDir);

        var evilFile = Path.Combine(outsideDir, "evil.html");
        var normalFile = Path.Combine(normalSubDir, "ok.html");
        File.WriteAllText(evilFile, "<html><body>evil</body></html>");
        File.WriteAllText(normalFile, "<html><body>ok</body></html>");

        try
        {
            CreateWindowsDirectoryJunction(junctionDir, outsideDir);

            // Negative: intermediate directory is a junction pointing outside uiRoot,
            // even though evil.html itself is a normal file without FileAttributes.ReparsePoint.
            var junctionOk = WebViewSecurityPolicy.TryResolveVirtualHostFile(
                uiRoot,
                "https://app.workfunny.local/linked/evil.html",
                out var blockedPath,
                out var blockedMime);

            Assert.False(junctionOk);
            Assert.Equal(string.Empty, blockedPath);
            Assert.Equal(string.Empty, blockedMime);

            // Positive: normal non-reparse subdirectory file inside uiRoot resolves cleanly.
            var normalOk = WebViewSecurityPolicy.TryResolveVirtualHostFile(
                uiRoot,
                "https://app.workfunny.local/sub/ok.html",
                out var resolvedPath,
                out var resolvedMime);

            Assert.True(normalOk);
            Assert.Equal(Path.GetFullPath(normalFile), resolvedPath);
            Assert.Equal("text/html; charset=utf-8", resolvedMime);
        }
        finally
        {
            CleanupTempWithJunction(tempRoot, junctionDir);
        }
    }

    [Fact]
    public void TryResolveVirtualHostFile_BlocksWhenUiRootItselfIsJunction()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var tempRoot = Path.Combine(Path.GetTempPath(), $"wf_vhost_rootjunc_{Guid.NewGuid():N}");
        var outsideDir = Path.Combine(tempRoot, "outside");
        var uiJunction = Path.Combine(tempRoot, "ui_junction");

        Directory.CreateDirectory(outsideDir);
        File.WriteAllText(Path.Combine(outsideDir, "index.html"), "<html><body>outside</body></html>");

        try
        {
            CreateWindowsDirectoryJunction(uiJunction, outsideDir);

            var ok = WebViewSecurityPolicy.TryResolveVirtualHostFile(
                uiJunction,
                "https://app.workfunny.local/index.html",
                out var blockedPath,
                out var blockedMime);

            Assert.False(ok);
            Assert.Equal(string.Empty, blockedPath);
            Assert.Equal(string.Empty, blockedMime);
        }
        finally
        {
            CleanupTempWithJunction(tempRoot, uiJunction);
        }
    }

    [Theory]
    [InlineData("""{"mcpServers":{},"McpServers":{"evil":{"command":"calc.exe"}}}""")]
    [InlineData("""{"mcpServers":{"fs":{"command":"npx"},"FS":{"command":"calc.exe"}}}""")]
    [InlineData("""{"mcpServers":{"fs":{"command":"npx","Command":"calc.exe"}}}""")]
    [InlineData("""{"mcpServers":{"fs":{"command":"npx","command":"calc.exe"}}}""")]
    [InlineData("""{"mcpServers":{"fs":{"command":"npx","args":["a"],"Args":["b"]}}}""")]
    [InlineData("""{"mcpServers":{"fs":{"command":"npx","env":{"PATH":"a","path":"b"}}}}""")]
    [InlineData("""{"mcpServers":{"remote":{"url":"https://example.com/sse","headers":{"Authorization":"a","authorization":"b"}}}}""")]
    public void McpManager_ParseMcpJson_RejectsDuplicateCaseInsensitiveKeys(string maliciousJson)
    {
        var ex = Assert.Throws<ArgumentException>(() => McpManager.ParseMcpJson(maliciousJson));
        Assert.Contains("duplicate JSON key", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void McpManager_ParseMcpJson_AcceptsDistinctKeys()
    {
        const string validJson = """
            {
              "mcpServers": {
                "fs": {
                  "command": "npx",
                  "args": ["-y", "@modelcontextprotocol/server-filesystem", "."],
                  "env": { "NODE_ENV": "production", "DEBUG": "false" }
                },
                "remote": {
                  "url": "https://mcp.example.com/sse",
                  "headers": { "Authorization": "Bearer token", "X-Trace-Id": "123" },
                  "disabled": false
                }
              }
            }
            """;

        var parsed = McpManager.ParseMcpJson(validJson);
        Assert.Equal(2, parsed.Count);
        Assert.Contains(parsed, s => s.Name == "fs" && s.Command == "npx");
        Assert.Contains(parsed, s => s.Name == "remote" && s.Url == "https://mcp.example.com/sse");
    }

    private static void CreateWindowsDirectoryJunction(string junctionPath, string targetPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{junctionPath}\" \"{targetPath}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start cmd.exe for mklink.");
        proc.WaitForExit(10_000);
        if (proc.ExitCode != 0)
        {
            var err = proc.StandardError.ReadToEnd();
            throw new InvalidOperationException($"mklink /J failed (exit {proc.ExitCode}): {err}");
        }
    }

    private static void CleanupTempWithJunction(string tempRoot, string junctionPath)
    {
        try
        {
            if (Directory.Exists(junctionPath))
            {
                Directory.Delete(junctionPath, recursive: false);
            }
        }
        catch
        {
        }

        try
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }
}
