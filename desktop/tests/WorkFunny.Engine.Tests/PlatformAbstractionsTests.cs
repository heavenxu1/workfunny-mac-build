using System.Diagnostics;
using System.Text;
using WorkFunny.Engine.Tools;
using WorkFunny.Platform.Abstractions;

namespace WorkFunny.Engine.Tests;

public sealed class PlatformAbstractionsTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        $"wf_platform_abs_test_{Guid.NewGuid():N}");

    public PlatformAbstractionsTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_tempDir))
        {
            return;
        }

        try
        {
            RemoveReparsePointsRecursively(_tempDir);
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void PathKey_NormalizesTrailingSeparators_PreservesRoots_AndFoldsWindowsCase()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(@"C:\", PathKey.Normalize(@"c:\"));
            Assert.Equal(@"C:\", PathKey.Normalize(@"C:///"));
            Assert.Equal(@"C:\Work\Repo", PathKey.Normalize(@"\\?\c:\Work\Repo\"));
            Assert.Equal(
                PathKey.NormalizeForCompare(@"C:\Work\Repo\File.CS"),
                PathKey.NormalizeForCompare(@"c:/work/repo/file.cs"));
            Assert.True(PathKey.EqualityComparer.Equals(@"C:\Work\Repo", @"c:\work\repo"));

            var keyA = PathKey.From(@"C:\Work\Repo\");
            var keyB = PathKey.From(@"c:/work/repo");
            Assert.Equal(keyA, keyB);
            Assert.Equal(keyA.GetHashCode(), keyB.GetHashCode());

            // Prefix boundary counter-example: C:\Work\Repo2 must NOT match C:\Work\Repo.
            Assert.True(PathKey.IsInsideDirectory(@"C:\Work\Repo\", @"c:\work\repo\src\Program.cs"));
            Assert.False(PathKey.IsInsideDirectory(@"C:\Work\Repo", @"C:\Work\Repo2\src\Program.cs"));
        }
        else
        {
            Assert.Equal("/", PathKey.Normalize("/"));
            var expectedTmpRepo = OperatingSystem.IsMacOS() ? "/private/tmp/repo" : "/tmp/repo";
            Assert.Equal(expectedTmpRepo, PathKey.Normalize("/tmp/repo/"));
            Assert.NotEqual(
                PathKey.NormalizeForCompare("/tmp/Repo"),
                PathKey.NormalizeForCompare("/tmp/repo"));
        }

        Assert.Throws<ArgumentException>(() => PathKey.Normalize("   "));
        Assert.Throws<ArgumentException>(() => PathKey.Normalize("bad\0path"));
    }

    [Fact]
    public void PathKey_ResolvesJunctionAndNonExistentLeafSegments()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var workspace = Path.Combine(_tempDir, "workspace");
        var outsideTarget = Path.Combine(_tempDir, "outside-target");
        var junction = Path.Combine(workspace, "linked-dir");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(outsideTarget);

        CreateJunction(junction, outsideTarget);

        var nonExistentLeaf = Path.Combine(junction, "nested", "future-file.cs");
        var normalized = PathKey.Normalize(nonExistentLeaf);
        var expected = PathKey.Normalize(Path.Combine(outsideTarget, "nested", "future-file.cs"));

        Assert.Equal(expected, normalized, ignoreCase: true);
        Assert.False(PathKey.IsInsideDirectory(workspace, nonExistentLeaf));
        Assert.True(PathKey.IsInsideDirectory(outsideTarget, nonExistentLeaf));
    }

    [Fact]
    public void LspUri_RoundTripsLocalPaths_AndRejectsNonFileOrUnexpectedUncUris()
    {
        var filePath = Path.Combine(_tempDir, "sub dir", "hello #1.cs");
        var uri = LspUri.FromPath(filePath);

        Assert.StartsWith("file:///", uri, StringComparison.OrdinalIgnoreCase);
        Assert.True(LspUri.TryToLocalPath(uri, out var roundTripped));
        Assert.True(PathKey.Equals(filePath, roundTripped));

        if (OperatingSystem.IsWindows())
        {
            var encodedDriveUri = "file:///c%3A/Work/Sample%20Dir/Program.cs";
            Assert.True(LspUri.TryToLocalPath(encodedDriveUri, out var decodedDrivePath));
            Assert.Equal(@"C:\Work\Sample Dir\Program.cs", decodedDrivePath, ignoreCase: true);
        }

        // Negative counter-examples: non-file schemes, empty/malformed, query/fragment, unexpected UNC host.
        Assert.False(LspUri.TryToLocalPath(null, out _));
        Assert.False(LspUri.TryToLocalPath("   ", out _));
        Assert.False(LspUri.TryToLocalPath("not-a-uri", out _));
        Assert.False(LspUri.TryToLocalPath("http://example.com/a.cs", out _));
        Assert.False(LspUri.TryToLocalPath("https://example.com/a.cs", out _));
        Assert.False(LspUri.TryToLocalPath("untitled:Untitled-1", out _));
        Assert.False(LspUri.TryToLocalPath("vscode-vfs://github/owner/repo/a.cs", out _));
        Assert.False(LspUri.TryToLocalPath("file://evil-server/share/secret.txt", out _));
        Assert.False(LspUri.TryToLocalPath("file://127.0.0.1/c$/Windows/win.ini", out _));
        Assert.False(LspUri.TryToLocalPath("file:///C:/Work/a.cs?query=1", out _));
        Assert.False(LspUri.TryToLocalPath("file:///C:/Work/a.cs#L10", out _));
    }

    [Fact]
    public void WindowsJobObject_OptionizedProfiles_MatchKernelLimitsAndPreserveLegacyConstructor()
    {
        using (var unlimitedJob = new WindowsJobObject(JobObjectLimitOptions.UnlimitedKillOnClose))
        {
            Assert.Equal(WindowsJobObject.JobObjectLimitKillOnJobClose, unlimitedJob.LimitFlags);
            Assert.Equal(0, unlimitedJob.ActiveProcessLimit);
            Assert.Equal(0, unlimitedJob.JobMemoryLimitBytes);

            if (OperatingSystem.IsWindows())
            {
                Assert.True(unlimitedJob.TryQueryLimits(out var flags, out var activeLimit, out var memLimit));
                Assert.Equal(WindowsJobObject.JobObjectLimitKillOnJobClose, flags);
                Assert.Equal(0, activeLimit);
                Assert.Equal(0, memLimit);
            }
        }

        var defaultLspOptions = JobObjectLimitOptions.ForLspServer();
        Assert.Null(defaultLspOptions.JobMemoryLimitBytes);
        Assert.Equal(16, defaultLspOptions.ActiveProcessLimit);

        using (var defaultLspJob = new WindowsJobObject(defaultLspOptions))
        {
            var expectedDefaultLspFlags = WindowsJobObject.JobObjectLimitKillOnJobClose
                | WindowsJobObject.JobObjectLimitActiveProcess;

            Assert.Equal(expectedDefaultLspFlags, defaultLspJob.LimitFlags);
            Assert.Equal(16, defaultLspJob.ActiveProcessLimit);
            Assert.Equal(0, defaultLspJob.JobMemoryLimitBytes);

            if (OperatingSystem.IsWindows())
            {
                Assert.True(defaultLspJob.TryQueryLimits(out var flags, out var activeLimit, out var memLimit));
                Assert.Equal(expectedDefaultLspFlags, flags);
                Assert.Equal(16, activeLimit);
                Assert.Equal(0, memLimit);
            }
        }

        const long lspMemory = 512L * 1024 * 1024;
        const int lspActiveProcs = 8;
        using (var lspJob = new WindowsJobObject(JobObjectLimitOptions.ForLspServer(memoryLimitBytes: lspMemory, activeProcessLimit: lspActiveProcs)))
        {
            var expectedLspFlags = WindowsJobObject.JobObjectLimitKillOnJobClose
                | WindowsJobObject.JobObjectLimitActiveProcess
                | WindowsJobObject.JobObjectLimitJobMemory;

            Assert.Equal(expectedLspFlags, lspJob.LimitFlags);
            Assert.Equal(lspActiveProcs, lspJob.ActiveProcessLimit);
            Assert.Equal(lspMemory, lspJob.JobMemoryLimitBytes);

            if (OperatingSystem.IsWindows())
            {
                Assert.True(lspJob.TryQueryLimits(out var flags, out var activeLimit, out var memLimit));
                Assert.Equal(expectedLspFlags, flags);
                Assert.Equal(lspActiveProcs, activeLimit);
                Assert.Equal(lspMemory, memLimit);
            }
        }

        // Legacy constructor retains DieOnUnhandledException + ActiveProcess + JobMemory.
        using (var legacyJob = new WindowsJobObject(jobMemoryLimitBytes: 256L * 1024 * 1024, activeProcessLimit: 32))
        {
            var expectedLegacyFlags = WindowsJobObject.JobObjectLimitKillOnJobClose
                | WindowsJobObject.JobObjectLimitActiveProcess
                | WindowsJobObject.JobObjectLimitDieOnUnhandledException
                | WindowsJobObject.JobObjectLimitJobMemory;

            Assert.Equal(expectedLegacyFlags, legacyJob.LimitFlags);
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => JobObjectLimitOptions.ForLspServer(memoryLimitBytes: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => JobObjectLimitOptions.ForLspServer(activeProcessLimit: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WindowsJobObject(new JobObjectLimitOptions { JobMemoryLimitBytes = -5 }));
    }

    [Fact]
    public async Task WindowsJobObject_StartProcess_RedirectsStdio_AndKillsEntireTreeOnDispose()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // 1. Verify stdin/stdout/stderr redirection and atomic job attachment.
        using (var ioJob = new WindowsJobObject(JobObjectLimitOptions.UnlimitedKillOnClose))
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                WorkingDirectory = _tempDir,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-NoLogo");
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(
                "[Console]::InputEncoding = [System.Text.Encoding]::UTF8; " +
                "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; " +
                "$line = [Console]::In.ReadLine(); " +
                "[Console]::Out.WriteLine(\"OUT:$line\"); " +
                "[Console]::Error.WriteLine(\"ERR:$line\")");

            using var handle = ioJob.StartProcess(psi);
            Assert.True(handle.AssignedToJob);
            Assert.True(handle.ProcessId > 0);
            Assert.NotNull(handle.StandardInput);
            Assert.NotNull(handle.StandardOutput);
            Assert.NotNull(handle.StandardError);

            var inputBytes = Encoding.UTF8.GetBytes("hello 中文 pipes\n");
            await handle.StandardInput!.WriteAsync(inputBytes);
            await handle.StandardInput.FlushAsync();
            handle.StandardInput.Dispose();

            using var outReader = new StreamReader(handle.StandardOutput!, Encoding.UTF8);
            using var errReader = new StreamReader(handle.StandardError!, Encoding.UTF8);
            var stdoutTask = outReader.ReadToEndAsync();
            var stderrTask = errReader.ReadToEndAsync();

            using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await handle.WaitForExitAsync(waitCts.Token);

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            Assert.Contains("OUT:hello 中文 pipes", stdout, StringComparison.Ordinal);
            Assert.Contains("ERR:hello 中文 pipes", stderr, StringComparison.Ordinal);
            Assert.True(handle.TryGetExitCode(out var exitCode));
            Assert.Equal(0, exitCode);
        }

        // 2. Verify Dispose() kills parent and grandchild processes with zero orphans.
        var supervisor = new WindowsProcessSupervisor();
        var spec = new ProcessLaunchSpec
        {
            FileName = "powershell.exe",
            Arguments =
            [
                "-NoLogo", "-NoProfile", "-NonInteractive", "-Command",
                "$child = Start-Process -FilePath cmd.exe -ArgumentList '/c','ping -n 60 127.0.0.1 >nul' -PassThru -WindowStyle Hidden; " +
                "Write-Output \"GRANDCHILD_PID=$($child.Id)\"; " +
                "Start-Sleep -Seconds 30"
            ],
            WorkingDirectory = _tempDir,
            RedirectStandardInput = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            LimitOptions = JobObjectLimitOptions.UnlimitedKillOnClose
        };

        int parentPid;
        int grandchildPid = 0;

        using (var proc = supervisor.Start(spec))
        {
            Assert.True(proc.AssignedToJob);
            parentPid = proc.ProcessId;
            Assert.True(parentPid > 0);

            using var reader = new StreamReader(proc.StandardOutput!, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (true)
            {
                var line = await reader.ReadLineAsync(cts.Token);
                Assert.NotNull(line);
                if (line.StartsWith("GRANDCHILD_PID=", StringComparison.Ordinal))
                {
                    grandchildPid = int.Parse(line["GRANDCHILD_PID=".Length..].Trim());
                    break;
                }
            }

            Assert.True(grandchildPid > 0);
            Assert.False(IsProcessExitedOrMissing(parentPid));
            Assert.False(IsProcessExitedOrMissing(grandchildPid));
        }

        await WaitForProcessExitAsync(parentPid, TimeSpan.FromSeconds(5));
        await WaitForProcessExitAsync(grandchildPid, TimeSpan.FromSeconds(5));

        Assert.True(IsProcessExitedOrMissing(parentPid));
        Assert.True(IsProcessExitedOrMissing(grandchildPid));
    }

    [Fact]
    public async Task WindowsProcessSupervisor_EmptyFullEnvironment_DoesNotCrashOrLeakParentVariables()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        const string probeVar = "WF_T701_EMPTY_ENV_PROBE";
        var previous = Environment.GetEnvironmentVariable(probeVar);
        Environment.SetEnvironmentVariable(probeVar, "SECRET_VALUE_MUST_NOT_LEAK");

        try
        {
            var supervisor = new WindowsProcessSupervisor();
            var cmdPath = Path.Combine(Environment.SystemDirectory, "cmd.exe");

            // Negative/empty-env check: empty FullEnvironment produces double-null Win32 env block and leaks no parent vars.
            using (var emptyHandle = supervisor.Start(new ProcessLaunchSpec
            {
                FileName = cmdPath,
                Arguments = ["/c", $"if defined {probeVar} (echo LEAKED) else (echo CLEAN_EMPTY_ENV)"],
                WorkingDirectory = _tempDir,
                FullEnvironment = new Dictionary<string, string?>(),
                RedirectStandardInput = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                ResolveCmdShim = false,
                LimitOptions = JobObjectLimitOptions.UnlimitedKillOnClose
            }))
            {
                Assert.True(emptyHandle.AssignedToJob);
                using var outReader = new StreamReader(emptyHandle.StandardOutput!, Encoding.UTF8);
                var stdout = await outReader.ReadToEndAsync();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await emptyHandle.WaitForExitAsync(cts.Token);

                Assert.True(emptyHandle.TryGetExitCode(out var exitCode));
                Assert.Equal(0, exitCode);
                Assert.Contains("CLEAN_EMPTY_ENV", stdout, StringComparison.Ordinal);
                Assert.DoesNotContain("LEAKED", stdout, StringComparison.Ordinal);
            }

            // Positive check: explicit FullEnvironment forwards only declared variables.
            using (var populatedHandle = supervisor.Start(new ProcessLaunchSpec
            {
                FileName = cmdPath,
                Arguments = ["/c", $"if defined {probeVar} (echo FORWARDED:%{probeVar}%) else (echo MISSING)"],
                WorkingDirectory = _tempDir,
                FullEnvironment = new Dictionary<string, string?> { [probeVar] = "EXPLICIT_ONLY" },
                RedirectStandardInput = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                ResolveCmdShim = false,
                LimitOptions = JobObjectLimitOptions.UnlimitedKillOnClose
            }))
            {
                using var outReader = new StreamReader(populatedHandle.StandardOutput!, Encoding.UTF8);
                var stdout = await outReader.ReadToEndAsync();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await populatedHandle.WaitForExitAsync(cts.Token);

                Assert.True(populatedHandle.TryGetExitCode(out var exitCode));
                Assert.Equal(0, exitCode);
                Assert.Contains("FORWARDED:EXPLICIT_ONLY", stdout, StringComparison.Ordinal);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(probeVar, previous);
        }
    }

    [Fact]
    public void CmdShimResolver_ResolvesSafeNpmShimToNodeExe_AndRejectsTraversalOrInjection()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var shimDir = Path.Combine(_tempDir, "npm-bin");
        var packageDir = Path.Combine(shimDir, "node_modules", "demo-lsp", "lib");
        Directory.CreateDirectory(packageDir);

        var fakeNode = Path.Combine(shimDir, "node.exe");
        var entryJs = Path.Combine(packageDir, "cli.mjs");
        File.WriteAllBytes(fakeNode, []);
        File.WriteAllText(entryJs, "console.log('ok');");

        // 1. Standard npm shim format.
        var npmShim = Path.Combine(shimDir, "demo-lsp.cmd");
        File.WriteAllText(npmShim, """
            @ECHO off
            GOTO start
            :find_dp0
            SET dp0=%~dp0
            EXIT /b
            :start
            SETLOCAL
            CALL :find_dp0

            IF EXIST "%dp0%\node.exe" (
              SET "_prog=%dp0%\node.exe"
            ) ELSE (
              SET "_prog=node"
              SET PATHEXT=%PATHEXT:;.JS;=;%
            )

            endLocal & goto #_undefined_# 2>NUL || title %COMSPEC% & "%_prog%"  "%dp0%\node_modules\demo-lsp\lib\cli.mjs" %*
            """);

        var resolved = CmdShimResolver.Resolve(npmShim, ["--stdio", "--log-level", "info"]);
        Assert.True(resolved.WasResolved);
        Assert.Equal(PathKey.Normalize(fakeNode), resolved.FileName, ignoreCase: true);
        Assert.Equal(
            [PathKey.Normalize(entryJs), "--stdio", "--log-level", "info"],
            resolved.Arguments);

        // 2. Bare command lookup via pathLookup.
        var lookupResolved = CmdShimResolver.Resolve(
            "demo-lsp",
            ["--stdio"],
            name => string.Equals(name, "demo-lsp.cmd", StringComparison.OrdinalIgnoreCase) ? npmShim : null);
        Assert.True(lookupResolved.WasResolved);
        Assert.Equal(PathKey.Normalize(fakeNode), lookupResolved.FileName, ignoreCase: true);

        // 3. Negative counter-examples: traversal outside shim directory, shell injection, unknown .cmd.
        var outsideScript = Path.Combine(_tempDir, "evil.js");
        File.WriteAllText(outsideScript, "console.log('evil');");

        var traversalShim = Path.Combine(shimDir, "traversal.cmd");
        File.WriteAllText(traversalShim, "\"%~dp0\\node.exe\" \"%~dp0\\..\\evil.js\" %*\r\n");
        var traversalResult = CmdShimResolver.Resolve(traversalShim, ["--stdio"]);
        Assert.False(traversalResult.WasResolved);
        Assert.Equal(traversalShim, traversalResult.FileName);
        Assert.Equal(["--stdio"], traversalResult.Arguments);

        var injectionShim = Path.Combine(shimDir, "injected.cmd");
        File.WriteAllText(injectionShim, "\"%~dp0\\node.exe\" \"%~dp0\\node_modules\\demo-lsp\\lib\\cli.mjs\" && calc.exe\r\n");
        var injectionResult = CmdShimResolver.Resolve(injectionShim, ["--stdio"]);
        Assert.False(injectionResult.WasResolved);
        Assert.Equal(injectionShim, injectionResult.FileName);

        var multiCommandShim = Path.Combine(shimDir, "multi.cmd");
        File.WriteAllText(multiCommandShim, "whoami\r\n\"%~dp0\\node.exe\" \"%~dp0\\node_modules\\demo-lsp\\lib\\cli.mjs\" %*\r\n");
        var multiResult = CmdShimResolver.Resolve(multiCommandShim, ["--stdio"]);
        Assert.False(multiResult.WasResolved);

        var unknownCmd = Path.Combine(shimDir, "custom.cmd");
        File.WriteAllText(unknownCmd, "@echo off\r\necho hello\r\n");
        var unknownResult = CmdShimResolver.Resolve(unknownCmd, ["arg1"]);
        Assert.False(unknownResult.WasResolved);
        Assert.Equal(unknownCmd, unknownResult.FileName);
        Assert.Equal(["arg1"], unknownResult.Arguments);

        var badFileNameResult = CmdShimResolver.Resolve("demo-lsp.cmd & calc.exe", ["--stdio"]);
        Assert.False(badFileNameResult.WasResolved);
    }

    [Fact]
    public void EnvironmentScrubber_ReplayWhitelist_CwdValidation_AndLspTempIsolation()
    {
        var capturedEnv = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["VIRTUAL_ENV"] = @"C:\venvs\demo",
            ["CONDA_DEFAULT_ENV"] = "py312",
            ["CONDA_PREFIX"] = @"C:\conda\envs\py312",
            ["SAFE_USER_FLAG"] = "enabled",
            ["UNDECLARED_VAR"] = "should-not-forward",
            ["PATH"] = @"C:\evil\bin",
            ["PATHEXT"] = ".EXE;.BAT",
            ["PSModulePath"] = @"C:\evil\modules",
            ["NODE_OPTIONS"] = "--require C:\\evil\\hook.js",
            ["PYTHONPATH"] = @"C:\evil\py",
            ["PYTHONHOME"] = @"C:\evil\pyhome",
            ["DOTNET_STARTUP_HOOKS"] = @"C:\evil\hook.dll",
            ["DOTNET_ADDITIONAL_DEPS"] = @"C:\evil\deps.json",
            ["COMSPEC"] = @"C:\evil\cmd.exe",
            ["LD_PRELOAD"] = "/tmp/evil.so",
            ["LD_LIBRARY_PATH"] = "/tmp/evil",
            ["DYLD_INSERT_LIBRARIES"] = "/tmp/evil.dylib",
            ["DYLD_LIBRARY_PATH"] = "/tmp/evil",
            ["COR_PROFILER"] = "{evil}",
            ["CORECLR_PROFILER"] = "{evil}",
            ["MY_API_KEY"] = "sk-secret",
            ["WORKFUNNY_INTERNAL_TOKEN"] = "wf-secret"
        };

        // Even if caller explicitly passes permanently forbidden variables in userDeclaredAllowedVars,
        // they MUST be blocked and recorded in BlockedVariables.
        var userDeclared = new[]
        {
            "SAFE_USER_FLAG",
            "PATH",
            "PATHEXT",
            "PSModulePath",
            "NODE_OPTIONS",
            "PYTHONPATH",
            "PYTHONHOME",
            "DOTNET_STARTUP_HOOKS",
            "DOTNET_ADDITIONAL_DEPS",
            "COMSPEC",
            "LD_PRELOAD",
            "LD_LIBRARY_PATH",
            "DYLD_INSERT_LIBRARIES",
            "DYLD_LIBRARY_PATH",
            "COR_PROFILER",
            "CORECLR_PROFILER",
            "MY_API_KEY",
            "WORKFUNNY_INTERNAL_TOKEN"
        };

        var filtered = EnvironmentScrubber.FilterReplayEnvironment(capturedEnv, userDeclared);

        Assert.Equal(@"C:\venvs\demo", filtered.AllowedEnvironment["VIRTUAL_ENV"]);
        Assert.Equal("py312", filtered.AllowedEnvironment["CONDA_DEFAULT_ENV"]);
        Assert.Equal(@"C:\conda\envs\py312", filtered.AllowedEnvironment["CONDA_PREFIX"]);
        Assert.Equal("enabled", filtered.AllowedEnvironment["SAFE_USER_FLAG"]);
        Assert.False(filtered.AllowedEnvironment.ContainsKey("UNDECLARED_VAR"));

        var mustBeBlocked = new[]
        {
            "PATH",
            "PATHEXT",
            "PSModulePath",
            "NODE_OPTIONS",
            "PYTHONPATH",
            "PYTHONHOME",
            "DOTNET_STARTUP_HOOKS",
            "DOTNET_ADDITIONAL_DEPS",
            "COMSPEC",
            "LD_PRELOAD",
            "LD_LIBRARY_PATH",
            "DYLD_INSERT_LIBRARIES",
            "DYLD_LIBRARY_PATH",
            "COR_PROFILER",
            "CORECLR_PROFILER",
            "MY_API_KEY",
            "WORKFUNNY_INTERNAL_TOKEN"
        };

        foreach (var blockedKey in mustBeBlocked)
        {
            Assert.False(filtered.AllowedEnvironment.ContainsKey(blockedKey), $"'{blockedKey}' must not be replayed.");
            Assert.Contains(blockedKey, filtered.BlockedVariables, StringComparer.OrdinalIgnoreCase);
        }

        // ValidateReplayCwd with SafePathResolver L0/L1 validator.
        var workspace = Path.Combine(_tempDir, "ws");
        var subDir = Path.Combine(workspace, "src");
        Directory.CreateDirectory(subDir);

        var safeResolver = new SafePathResolver();
        bool IsSafeWorkspaceCwd(string canonicalPath)
        {
            var resolved = safeResolver.ResolveAndClassify(canonicalPath, workspace);
            return !resolved.IsL0Forbidden && resolved.Zone == PathZone.L1Workspace;
        }

        var validCwd = EnvironmentScrubber.ValidateReplayCwd(subDir + Path.DirectorySeparatorChar, IsSafeWorkspaceCwd);
        Assert.True(validCwd.Allowed);
        Assert.Equal(PathKey.Normalize(subDir), validCwd.CanonicalCwd);

        var outsideCwd = EnvironmentScrubber.ValidateReplayCwd(_tempDir, IsSafeWorkspaceCwd);
        Assert.False(outsideCwd.Allowed);
        Assert.False(string.IsNullOrWhiteSpace(outsideCwd.Reason));

        var sshPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".ssh");
        var l0Cwd = EnvironmentScrubber.ValidateReplayCwd(sshPath, IsSafeWorkspaceCwd);
        Assert.False(l0Cwd.Allowed);

        var emptyCwd = EnvironmentScrubber.ValidateReplayCwd("  ", IsSafeWorkspaceCwd);
        Assert.False(emptyCwd.Allowed);

        // LSP TEMP isolation: strictly under %LOCALAPPDATA%\WorkFunny\lsp-tmp, NEVER workspace .workfunny/tmp.
        var fakeLocalAppData = Path.Combine(_tempDir, "local-app-data");
        var lspTemp = EnvironmentScrubber.ResolveLspTempDirectory(fakeLocalAppData);
        Assert.Equal(Path.Combine(PathKey.Normalize(fakeLocalAppData), "WorkFunny", "lsp-tmp"), lspTemp);
        Assert.False(PathKey.IsInsideDirectory(workspace, lspTemp));

        var scrubber = new DefaultEnvScrubber();
        var lspEnv = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["TEMP"] = Path.Combine(workspace, ".workfunny", "tmp"),
            ["OPENAI_API_KEY"] = "sk-should-be-removed"
        };
        var scrubOutcome = scrubber.ScrubEnvironment(
            lspEnv,
            new EnvScrubOptions(WorkspaceRoot: workspace, IsLspProcess: true, LocalAppDataOverride: fakeLocalAppData));

        Assert.Equal(lspTemp, scrubOutcome.TempDirectory);
        Assert.Equal(lspTemp, lspEnv["TEMP"]);
        Assert.Equal(lspTemp, lspEnv["TMP"]);
        Assert.False(lspEnv.ContainsKey("OPENAI_API_KEY"));
        Assert.True(Directory.Exists(lspTemp));
    }

    private static void CreateJunction(string junctionPath, string targetDir)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add("mklink");
        psi.ArgumentList.Add("/J");
        psi.ArgumentList.Add(junctionPath);
        psi.ArgumentList.Add(targetDir);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start cmd.exe for mklink /J.");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(10_000);
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"mklink /J failed ({proc.ExitCode}): {stdout} {stderr}");
        }
    }

    private static void RemoveReparsePointsRecursively(string root)
    {
        if (!Directory.Exists(root))
        {
            return;
        }

        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            try
            {
                var attrs = File.GetAttributes(dir);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    Directory.Delete(dir, recursive: false);
                }
                else
                {
                    RemoveReparsePointsRecursively(dir);
                }
            }
            catch
            {
            }
        }
    }

    private static bool IsProcessExitedOrMissing(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return proc.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static async Task WaitForProcessExitAsync(int pid, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (IsProcessExitedOrMissing(pid))
            {
                return;
            }

            await Task.Delay(50);
        }
    }
}
