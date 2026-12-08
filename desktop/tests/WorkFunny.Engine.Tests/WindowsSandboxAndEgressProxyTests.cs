using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Tests;

public sealed class WindowsSandboxAndEgressProxyTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_sandbox_test_{Guid.NewGuid():N}");

    public WindowsSandboxAndEgressProxyTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task WindowsSandboxRunner_RestrictedToken_ExecutesCommandAndStripsAdminPrivileges()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var tool = new CommandTool();
        var options = new SandboxExecutionOptions(
            EnableRestrictedToken: true,
            EnableLowIntegrity: false);

        var script =
            "$id = [Security.Principal.WindowsIdentity]::GetCurrent(); " +
            "$p = [Security.Principal.WindowsPrincipal]::new($id); " +
            "$isAdmin = $p.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator); " +
            "Write-Output \"ADMIN=$isAdmin\"; " +
            "Write-Output \"USER=$($id.Name)\"";

        var result = await tool.RunAsync(_tempDir, script, timeoutSeconds: 45, sandboxOptions: options);

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.Contains("ADMIN=False", result.Output, StringComparison.Ordinal);
        Assert.NotNull(result.SandboxDiagnostic);
        Assert.True(result.SandboxDiagnostic.SandboxRequested);
        Assert.True(result.SandboxDiagnostic.TokenRestricted);
        Assert.False(result.SandboxDiagnostic.LowIntegrityApplied);
        Assert.True(result.SandboxDiagnostic.JobObjectAttached);
        Assert.Null(result.SandboxDiagnostic.FallbackReason);
    }

    [Fact]
    public async Task WindowsSandboxRunner_StartSandboxedProcess_KillTreeTerminatesProcessTree()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var runner = new WindowsSandboxRunner();
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = _tempDir,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-NoLogo");
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(
            "$child = Start-Process -FilePath cmd.exe -ArgumentList '/c','ping -n 60 127.0.0.1 >nul' -PassThru -WindowStyle Hidden; " +
            "Write-Output \"GRANDCHILD_PID=$($child.Id)\"; " +
            "Start-Sleep -Seconds 30");

        EnvironmentScrubber.Scrub(psi, _tempDir);

        int parentPid;
        int grandchildPid = 0;

        using (var handle = runner.StartSandboxedProcess(psi, _tempDir, new SandboxExecutionOptions(EnableRestrictedToken: true)))
        {
            Assert.True(handle.Diagnostic.TokenRestricted);
            Assert.True(handle.Diagnostic.JobObjectAttached);
            parentPid = handle.Pid;
            Assert.True(parentPid > 0);

            using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (true)
            {
                var line = await handle.StandardOutput.ReadLineAsync(readCts.Token);
                Assert.NotNull(line);
                if (line.StartsWith("GRANDCHILD_PID=", StringComparison.Ordinal))
                {
                    grandchildPid = int.Parse(line["GRANDCHILD_PID=".Length..].Trim());
                    break;
                }
            }

            Assert.True(grandchildPid > 0);
            using (var gp = Process.GetProcessById(grandchildPid))
            {
                Assert.False(gp.HasExited);
            }

            handle.KillTree();
        }

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (IsProcessGone(parentPid) && IsProcessGone(grandchildPid))
            {
                break;
            }
            await Task.Delay(50);
        }

        Assert.True(IsProcessGone(parentPid), $"Parent PID {parentPid} should have been terminated by Job Object.");
        Assert.True(IsProcessGone(grandchildPid), $"Grandchild PID {grandchildPid} should have been terminated by Job Object.");
    }

    [Fact]
    public async Task WindowsSandboxRunner_LowIntegrity_ProtectsSensitiveDirsAndIsolatesWriteScope()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.False(WindowsSandboxRunner.IsSafeForLowIntegrityLabel(Path.Combine(userProfile, ".ssh")));
        Assert.False(WindowsSandboxRunner.IsSafeForLowIntegrityLabel(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)));
        Assert.False(WindowsSandboxRunner.IsSafeForLowIntegrityLabel(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));
        Assert.False(WindowsSandboxRunner.IsSafeForLowIntegrityLabel(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)));
        Assert.False(WindowsSandboxRunner.IsSafeForLowIntegrityLabel(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)));
        Assert.False(WindowsSandboxRunner.IsSafeForLowIntegrityLabel(Path.GetTempPath()));
        Assert.False(WindowsSandboxRunner.IsSafeForLowIntegrityLabel(Path.GetPathRoot(_tempDir)));
        Assert.True(WindowsSandboxRunner.IsSafeForLowIntegrityLabel(_tempDir));

        var outsideMediumDir = Path.Combine(Path.GetTempPath(), $"wf_medium_outside_{Guid.NewGuid():N}");
        Directory.CreateDirectory(outsideMediumDir);
        try
        {
            var tool = new CommandTool();
            var options = new SandboxExecutionOptions(
                EnableRestrictedToken: true,
                EnableLowIntegrity: true);

            var workspaceFile = Path.Combine(_tempDir, "low-ok.txt");
            var outsideFile = Path.Combine(outsideMediumDir, "escape-blocked.txt");

            var script =
                "$groups = (whoami /groups) | Out-String; " +
                "$hasLow = $groups -match 'S-1-16-4096'; " +
                "Write-Output \"LOW_IL=$hasLow\"; " +
                $"Set-Content -LiteralPath '{workspaceFile.Replace("'", "''")}' -Value 'inside-ok'; " +
                "try { " +
                $"  Set-Content -LiteralPath '{outsideFile.Replace("'", "''")}' -Value 'should-fail' -ErrorAction Stop; " +
                "  Write-Output 'OUTSIDE_WRITE=ALLOWED'; " +
                "} catch { " +
                "  Write-Output 'OUTSIDE_WRITE=BLOCKED'; " +
                "}";

            var result = await tool.RunAsync(_tempDir, script, timeoutSeconds: 45, sandboxOptions: options);

            Assert.Equal(0, result.ExitCode);
            Assert.NotNull(result.SandboxDiagnostic);
            Assert.True(result.SandboxDiagnostic.TokenRestricted);
            Assert.True(result.SandboxDiagnostic.LowIntegrityApplied);
            Assert.Contains("LOW_IL=True", result.Output, StringComparison.Ordinal);
            Assert.Contains("OUTSIDE_WRITE=BLOCKED", result.Output, StringComparison.Ordinal);
            Assert.True(File.Exists(workspaceFile));
            Assert.False(File.Exists(outsideFile));
        }
        finally
        {
            try { Directory.Delete(outsideMediumDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task WindowsSandboxRunner_Fallback_ReportsAccurateDiagnosticWithoutFakingSandbox()
    {
        var runner = new WindowsSandboxRunner(forceFallbackForTest: true);
        var psi = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "powershell.exe" : "pwsh",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = _tempDir,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-NoLogo");
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add("Write-Output 'fallback-ok'");

        EnvironmentScrubber.Scrub(psi, _tempDir);

        var result = await runner.RunAsync(
            psi,
            _tempDir,
            new SandboxExecutionOptions(EnableRestrictedToken: true, EnableLowIntegrity: true),
            timeoutSeconds: 45);

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.Contains("fallback-ok", result.Output, StringComparison.Ordinal);
        Assert.NotNull(result.SandboxDiagnostic);
        Assert.True(result.SandboxDiagnostic.SandboxRequested);
        Assert.False(result.SandboxDiagnostic.TokenRestricted);
        Assert.False(result.SandboxDiagnostic.LowIntegrityApplied);
        Assert.False(string.IsNullOrWhiteSpace(result.SandboxDiagnostic.FallbackReason));
        if (OperatingSystem.IsWindows())
        {
            Assert.True(result.SandboxDiagnostic.JobObjectAttached);
        }
    }

    [Fact]
    public async Task WindowsSandboxRunner_Fallback_ShortLivedImmediateExitProcess_StillAttachesJobAndPreservesOutput()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var runner = new WindowsSandboxRunner(forceFallbackForTest: true);
        for (var i = 0; i < 5; i++)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = _tempDir,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add($"echo FAST_LINE_A_{i} & echo FAST_LINE_B_{i} & exit /b 7");

            EnvironmentScrubber.Scrub(psi, _tempDir);

            var result = await runner.RunAsync(
                psi,
                _tempDir,
                new SandboxExecutionOptions(EnableRestrictedToken: true, EnableLowIntegrity: false),
                timeoutSeconds: 30);

            Assert.Equal(7, result.ExitCode);
            Assert.False(result.TimedOut);
            Assert.Contains($"FAST_LINE_A_{i}", result.Output, StringComparison.Ordinal);
            Assert.Contains($"FAST_LINE_B_{i}", result.Output, StringComparison.Ordinal);
            Assert.NotNull(result.SandboxDiagnostic);
            Assert.False(result.SandboxDiagnostic!.TokenRestricted);
            Assert.True(
                result.SandboxDiagnostic.JobObjectAttached,
                $"Iteration {i}: fast-exiting fallback child must be atomically attached to Job Object before exit.");
        }

        // Also verify CommandTool non-restricted Windows path attaches Job Object atomically
        var tool = new CommandTool();
        var cmdRes = await tool.RunAsync(
            _tempDir,
            "Write-Output 'CMDTOOL_ATOMIC_JOB_OK'",
            timeoutSeconds: 30,
            sandboxOptions: new SandboxExecutionOptions(EnableRestrictedToken: false));

        Assert.Equal(0, cmdRes.ExitCode);
        Assert.False(cmdRes.TimedOut);
        Assert.Contains("CMDTOOL_ATOMIC_JOB_OK", cmdRes.Output, StringComparison.Ordinal);
        Assert.NotNull(cmdRes.SandboxDiagnostic);
        Assert.True(cmdRes.SandboxDiagnostic!.JobObjectAttached);
    }

    [Fact]
    public async Task CommandTool_InjectsProxyEnvClearsNoProxyAndScrubsParentSecrets()
    {
        var psi = new ProcessStartInfo { FileName = "powershell.exe" };
        psi.Environment["NO_PROXY"] = "localhost,127.0.0.1,.corp";
        psi.Environment["no_proxy"] = "localhost";
        psi.Environment["OPENAI_API_KEY"] = "sk-must-be-scrubbed";

        var proxyUrl = "http://sess_test:secret123@127.0.0.1:45678";
        var opts = new SandboxExecutionOptions(
            EnableRestrictedToken: true,
            EnableEgressProxy: true,
            ProxyUrl: proxyUrl,
            SessionId: "sess_test");

        Assert.True(CommandTool.ApplyEgressProxyEnvironment(psi, opts));
        var scrub = EnvironmentScrubber.Scrub(psi, _tempDir);

        Assert.Equal(proxyUrl, psi.Environment["HTTP_PROXY"]);
        Assert.Equal(proxyUrl, psi.Environment["HTTPS_PROXY"]);
        Assert.Equal(proxyUrl, psi.Environment["ALL_PROXY"]);
        Assert.Equal(string.Empty, psi.Environment["NO_PROXY"]);
        Assert.False(psi.Environment.ContainsKey("OPENAI_API_KEY"));
        Assert.Contains("OPENAI_API_KEY", scrub.RemovedVariables);

        var tool = new CommandTool();
        var cmd =
            "Write-Output \"HTTP=$($env:HTTP_PROXY)\"; " +
            "Write-Output \"HTTPS=$($env:HTTPS_PROXY)\"; " +
            "Write-Output \"ALL=$($env:ALL_PROXY)\"; " +
            "Write-Output \"NOPROXY=[$($env:NO_PROXY)]\"";

        var result = await tool.RunAsync(_tempDir, cmd, timeoutSeconds: 45, sandboxOptions: opts);

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.Contains($"HTTP={proxyUrl}", result.Output, StringComparison.Ordinal);
        Assert.Contains($"HTTPS={proxyUrl}", result.Output, StringComparison.Ordinal);
        Assert.Contains($"ALL={proxyUrl}", result.Output, StringComparison.Ordinal);
        Assert.Contains("NOPROXY=[]", result.Output, StringComparison.Ordinal);
        Assert.NotNull(result.SandboxDiagnostic);
        Assert.True(result.SandboxDiagnostic.EgressProxyInjected);
    }

    [Fact]
    public async Task LocalEgressProxy_MissingOrInvalidProxyAuth_Returns407()
    {
        using var proxy = new LocalEgressProxy();

        var missingAuthResp = await SendRawHttpAsync(
            proxy.Port,
            "GET http://example.com/ HTTP/1.1\r\nHost: example.com\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 407 Proxy Authentication Required", missingAuthResp, StringComparison.Ordinal);
        Assert.Contains("Proxy-Authenticate: Basic", missingAuthResp, StringComparison.Ordinal);

        var wrongCreds = Convert.ToBase64String(Encoding.UTF8.GetBytes("default:wrong-token"));
        var wrongAuthResp = await SendRawHttpAsync(
            proxy.Port,
            $"GET http://example.com/ HTTP/1.1\r\nHost: example.com\r\nProxy-Authorization: Basic {wrongCreds}\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 407 Proxy Authentication Required", wrongAuthResp, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LocalEgressProxy_NonAllowlistedDomain_Returns403AndEmitsEgressBlockedEvent()
    {
        using var proxy = new LocalEgressProxy();
        var token = proxy.RegisterSession("sess-blocked");
        var blockedEvents = new List<SandboxEgressBlockedEvent>();
        proxy.EgressBlocked += evt =>
        {
            lock (blockedEvents)
            {
                blockedEvents.Add(evt);
            }
        };

        var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"sess-blocked:{token}"));
        var respGet = await SendRawHttpAsync(
            proxy.Port,
            $"GET http://blocked.example.com/secret HTTP/1.1\r\nHost: blocked.example.com\r\nProxy-Authorization: Basic {auth}\r\n\r\n");

        Assert.StartsWith("HTTP/1.1 403 Forbidden", respGet, StringComparison.Ordinal);

        var respConnect = await SendRawHttpAsync(
            proxy.Port,
            $"CONNECT blocked2.example.com:443 HTTP/1.1\r\nHost: blocked2.example.com:443\r\nProxy-Authorization: Basic {auth}\r\n\r\n");

        Assert.StartsWith("HTTP/1.1 403 Forbidden", respConnect, StringComparison.Ordinal);

        lock (blockedEvents)
        {
            Assert.Equal(2, blockedEvents.Count);
            Assert.Equal("sess-blocked", blockedEvents[0].SessionId);
            Assert.Equal("blocked.example.com", blockedEvents[0].Host);
            Assert.Equal(80, blockedEvents[0].Port);
            Assert.Equal("GET", blockedEvents[0].Method);
            Assert.False(string.IsNullOrWhiteSpace(blockedEvents[0].Reason));

            Assert.Equal("sess-blocked", blockedEvents[1].SessionId);
            Assert.Equal("blocked2.example.com", blockedEvents[1].Host);
            Assert.Equal(443, blockedEvents[1].Port);
            Assert.Equal("CONNECT", blockedEvents[1].Method);
        }
    }

    [Fact]
    public async Task LocalEgressProxy_AllowDomainForSession_ForwardsHttpAndConnectAndStripsProxyAuth()
    {
        var capturedHeaders = new List<string>();
        using var upstreamListener = new TcpListener(IPAddress.Loopback, 0);
        upstreamListener.Start();
        var upstreamPort = ((IPEndPoint)upstreamListener.LocalEndpoint).Port;

        using var upstreamCts = new CancellationTokenSource();
        var upstreamTask = Task.Run(async () =>
        {
            while (!upstreamCts.IsCancellationRequested)
            {
                TcpClient conn;
                try
                {
                    conn = await upstreamListener.AcceptTcpClientAsync(upstreamCts.Token);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    using (conn)
                    using (var stream = conn.GetStream())
                    {
                        var buf = new byte[8192];
                        var sb = new StringBuilder();
                        while (!sb.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                        {
                            var n = await stream.ReadAsync(buf, upstreamCts.Token);
                            if (n == 0) break;
                            sb.Append(Encoding.Latin1.GetString(buf, 0, n));
                        }

                        var raw = sb.ToString();
                        lock (capturedHeaders)
                        {
                            capturedHeaders.Add(raw);
                        }

                        var body = raw.StartsWith("GET /tunnel", StringComparison.Ordinal)
                            ? "tunnel-ok"
                            : "http-forward-ok";
                        var resp =
                            $"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(resp), upstreamCts.Token);
                        await stream.FlushAsync(upstreamCts.Token);
                    }
                }, CancellationToken.None);
            }
        });

        try
        {
            using var proxy = new LocalEgressProxy(
                defaultAllowedDomains: null,
                allowedPorts: [80, 443, upstreamPort],
                dnsResolver: (_, _) => Task.FromResult(new[] { IPAddress.Loopback }),
                allowLoopbackUpstreamForTest: true);

            var token = proxy.RegisterSession("sess-allow");
            proxy.AllowDomainForSession("sess-allow", "allowed.example.test");

            // 1. Plain HTTP forwarding via HttpClient + WebProxy
            using var handler = new HttpClientHandler
            {
                UseProxy = true,
                Proxy = new WebProxy(proxy.GetProxyUrl("sess-allow"))
                {
                    Credentials = new NetworkCredential("sess-allow", token)
                }
            };
            using var http = new HttpClient(handler);
            var body = await http.GetStringAsync($"http://allowed.example.test:{upstreamPort}/hello?x=1");
            Assert.Equal("http-forward-ok", body);

            // 2. HTTPS-style CONNECT tunnel forwarding (raw byte pipe, zero MITM)
            var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"sess-allow:{token}"));
            using (var client = new TcpClient())
            {
                await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
                using var stream = client.GetStream();
                var connectReq =
                    $"CONNECT allowed.example.test:{upstreamPort} HTTP/1.1\r\n" +
                    $"Host: allowed.example.test:{upstreamPort}\r\n" +
                    $"Proxy-Authorization: Basic {auth}\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(connectReq));
                await stream.FlushAsync();

                var establishLine = await ReadUntilDoubleCrlfAsync(stream);
                Assert.StartsWith("HTTP/1.1 200 Connection Established", establishLine, StringComparison.Ordinal);

                var tunneledReq =
                    $"GET /tunnel HTTP/1.1\r\nHost: allowed.example.test:{upstreamPort}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(tunneledReq));
                await stream.FlushAsync();

                var tunnelResp = await ReadAllAsciiAsync(stream);
                Assert.Contains("200 OK", tunnelResp, StringComparison.Ordinal);
                Assert.Contains("tunnel-ok", tunnelResp, StringComparison.Ordinal);
            }

            lock (capturedHeaders)
            {
                Assert.Equal(2, capturedHeaders.Count);
                Assert.StartsWith("GET /hello?x=1 HTTP/1.1", capturedHeaders[0], StringComparison.Ordinal);
                Assert.DoesNotContain("Proxy-Authorization", capturedHeaders[0], StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Proxy-Connection", capturedHeaders[0], StringComparison.OrdinalIgnoreCase);

                Assert.StartsWith("GET /tunnel HTTP/1.1", capturedHeaders[1], StringComparison.Ordinal);
                Assert.DoesNotContain("Proxy-Authorization", capturedHeaders[1], StringComparison.OrdinalIgnoreCase);
            }

            // 3. ClearSession revokes temporary approval
            proxy.ClearSession("sess-allow");
            var newToken = proxy.RegisterSession("sess-allow");
            var newAuth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"sess-allow:{newToken}"));
            var afterClear = await SendRawHttpAsync(
                proxy.Port,
                $"GET http://allowed.example.test:{upstreamPort}/after HTTP/1.1\r\nHost: allowed.example.test:{upstreamPort}\r\nProxy-Authorization: Basic {newAuth}\r\n\r\n");
            Assert.StartsWith("HTTP/1.1 403 Forbidden", afterClear, StringComparison.Ordinal);
        }
        finally
        {
            upstreamCts.Cancel();
            upstreamListener.Stop();
            await upstreamTask;
        }
    }

    [Theory]
    [InlineData("loopback-rebind.example.test", "127.0.0.1")]
    [InlineData("metadata-rebind.example.test", "169.254.169.254")]
    [InlineData("mapped-rebind.example.test", "::ffff:127.0.0.1")]
    [InlineData("rfc1918-rebind.example.test", "10.0.0.5")]
    public async Task LocalEgressProxy_AllowlistedDomainResolvingToPrivateOrMetadataIp_IsFailClosedBlocked(
        string domain,
        string resolvedIp)
    {
        var ip = IPAddress.Parse(resolvedIp);
        using var proxy = new LocalEgressProxy(
            defaultAllowedDomains: [domain],
            allowedPorts: [80, 443],
            dnsResolver: (_, _) => Task.FromResult(new[] { ip }),
            allowLoopbackUpstreamForTest: false);

        var token = proxy.RegisterSession("sess-ssrf");
        var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"sess-ssrf:{token}"));
        var resp = await SendRawHttpAsync(
            proxy.Port,
            $"GET http://{domain}/latest/meta-data HTTP/1.1\r\nHost: {domain}\r\nProxy-Authorization: Basic {auth}\r\n\r\n");

        Assert.StartsWith("HTTP/1.1 403 Forbidden", resp, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LocalEgressProxy_DnsFailureOrEmptyOrMixedPrivateIp_IsFailClosedBlocked()
    {
        using var proxyFailDns = new LocalEgressProxy(
            defaultAllowedDomains: ["fail.example.test", "empty.example.test", "mixed.example.test"],
            allowedPorts: null,
            dnsResolver: (host, _) => host switch
            {
                "fail.example.test" => throw new SocketException((int)SocketError.HostNotFound),
                "empty.example.test" => Task.FromResult(Array.Empty<IPAddress>()),
                "mixed.example.test" => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34"), IPAddress.Parse("192.168.1.10") }),
                _ => Task.FromResult(Array.Empty<IPAddress>())
            },
            allowLoopbackUpstreamForTest: false);

        var token = proxyFailDns.RegisterSession("sess-dns");
        var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"sess-dns:{token}"));

        foreach (var host in new[] { "fail.example.test", "empty.example.test", "mixed.example.test", "localhost", "0--1.ipv6-literal.net" })
        {
            var resp = await SendRawHttpAsync(
                proxyFailDns.Port,
                $"GET http://{host}/ HTTP/1.1\r\nHost: {host}\r\nProxy-Authorization: Basic {auth}\r\n\r\n");
            Assert.StartsWith("HTTP/1.1 403 Forbidden", resp, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task LocalEgressProxy_RejectsOversizedHeaders_SmugglingConflicts_AndDisallowedPorts()
    {
        using var proxy = new LocalEgressProxy(
            defaultAllowedDomains: ["allowed.example.test"],
            allowedPorts: [80, 443],
            maxHeaderBytes: 1024);

        var token = proxy.RegisterSession("sess-smuggle");
        var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"sess-smuggle:{token}"));

        // 1. Oversized headers (> 1024 bytes) -> 431
        var bigPad = new string('A', 1200);
        var oversizedResp = await SendRawHttpAsync(
            proxy.Port,
            $"GET http://allowed.example.test/ HTTP/1.1\r\nHost: allowed.example.test\r\nProxy-Authorization: Basic {auth}\r\nX-Big: {bigPad}\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 431", oversizedResp, StringComparison.Ordinal);

        // 2. Transfer-Encoding + Content-Length smuggling conflict -> 400
        var conflictResp = await SendRawHttpAsync(
            proxy.Port,
            $"POST http://allowed.example.test/ HTTP/1.1\r\nHost: allowed.example.test\r\nProxy-Authorization: Basic {auth}\r\nTransfer-Encoding: chunked\r\nContent-Length: 5\r\n\r\n0\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 400 Bad Request", conflictResp, StringComparison.Ordinal);

        // 3. Duplicate Content-Length -> 400
        var dupClResp = await SendRawHttpAsync(
            proxy.Port,
            $"POST http://allowed.example.test/ HTTP/1.1\r\nHost: allowed.example.test\r\nProxy-Authorization: Basic {auth}\r\nContent-Length: 5\r\nContent-Length: 5\r\n\r\nhello");
        Assert.StartsWith("HTTP/1.1 400 Bad Request", dupClResp, StringComparison.Ordinal);

        // 4. Disallowed port -> 403
        var badPortResp = await SendRawHttpAsync(
            proxy.Port,
            $"CONNECT allowed.example.test:22 HTTP/1.1\r\nHost: allowed.example.test:22\r\nProxy-Authorization: Basic {auth}\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 403 Forbidden", badPortResp, StringComparison.Ordinal);
    }

    [Fact]
    public void LocalEgressProxy_GetStatus_TracksDefaultAndSessionAllowlists()
    {
        using var proxy = new LocalEgressProxy(defaultAllowedDomains: ["api.openai.com"]);
        proxy.RegisterSession("sess-status");
        proxy.AllowDomainForSession("sess-status", "packages.nuget.org");

        var status = proxy.GetStatus("sess-status");
        Assert.Equal(OperatingSystem.IsWindows(), status.IsWindows);
        Assert.True(status.ProxyRunning);
        Assert.Equal(proxy.ListenEndpoint, status.ProxyListenEndpoint);
        Assert.Contains("api.openai.com", status.DefaultAllowedDomains);
        Assert.Contains("packages.nuget.org", status.SessionAllowedDomains);

        proxy.ClearSession("sess-status");
        var clearedStatus = proxy.GetStatus("sess-status");
        Assert.Empty(clearedStatus.SessionAllowedDomains);
    }

    [Fact]
    public void LocalEgressProxy_HostNormalization_HandlesTrailingDotIdnAndRejectsWildcardAll()
    {
        using var proxy = new LocalEgressProxy(defaultAllowedDomains: ["API.Example.COM.", "*.sub.example.org."]);
        proxy.RegisterSession("sess-norm");

        Assert.True(proxy.IsDomainAllowed("sess-norm", "api.example.com."));
        Assert.True(proxy.IsDomainAllowed("sess-norm", "deep.sub.example.org."));
        Assert.False(proxy.IsDomainAllowed("sess-norm", "other.example.org"));

        Assert.Throws<ArgumentException>(() => proxy.AllowDomainForSession("sess-norm", "*"));
        Assert.Equal("xn--bcher-kva.example", LocalEgressProxy.NormalizeHost("Bücher.EXAMPLE."));
        Assert.Equal("::1", LocalEgressProxy.NormalizeHost(" [::1]. "));
    }

    private static bool IsProcessGone(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private static async Task<string> SendRawHttpAsync(int port, string rawRequest)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using var stream = client.GetStream();
        var bytes = Encoding.ASCII.GetBytes(rawRequest);
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
        return await ReadAllAsciiAsync(stream);
    }

    private static async Task<string> ReadUntilDoubleCrlfAsync(NetworkStream stream)
    {
        var sb = new StringBuilder();
        var buf = new byte[1];
        while (!sb.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            var n = await stream.ReadAsync(buf);
            if (n == 0) break;
            sb.Append((char)buf[0]);
        }
        return sb.ToString();
    }

    private static async Task<string> ReadAllAsciiAsync(NetworkStream stream)
    {
        using var ms = new MemoryStream();
        var buf = new byte[4096];
        while (true)
        {
            var n = await stream.ReadAsync(buf);
            if (n == 0) break;
            ms.Write(buf, 0, n);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
