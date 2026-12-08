using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Automation;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Context;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Memory;
using WorkFunny.Engine.Office;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Tests;

public sealed class BackgroundProcessAndCronTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_bg_cron_test_{Guid.NewGuid():N}");

    public BackgroundProcessAndCronTests()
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
                // Best effort cleanup for temp files.
            }
        }
    }

    [Fact]
    public void EnvironmentScrubber_RemovesSecretsAndRedirectsTempToWorkspace()
    {
        var psi = new ProcessStartInfo { FileName = "powershell.exe" };
        psi.Environment["OPENAI_API_KEY"] = "sk-test-123";
        psi.Environment["MY_TOKEN"] = "tok-xyz";
        psi.Environment["WORKFUNNY_SECRET"] = "wf-secret";
        psi.Environment["WORKFUNNY_INTERNAL_ENDPOINT"] = "https://internal.local";
        psi.Environment["DB_PASSWORD"] = "p@ssw0rd";
        psi.Environment["AZURE_CREDENTIAL"] = "cred-val";
        psi.Environment["DATABASE_URL"] = "postgres://user:pass@localhost/db";
        psi.Environment["CONNECTION_STRING"] = "Server=.;Database=Test;";
        psi.Environment["AWS_ACCESS_KEY_ID"] = "AKIAEXAMPLE";
        psi.Environment["SAFE_PUBLIC_VAR"] = "keep-me";
        psi.Environment["ALLOWED_CUSTOM_TOKEN"] = "allow-this-one";

        var result = EnvironmentScrubber.Scrub(
            psi,
            workspaceRoot: _tempDir,
            allowlist: ["ALLOWED_CUSTOM_TOKEN"]);

        Assert.False(psi.Environment.ContainsKey("OPENAI_API_KEY"));
        Assert.False(psi.Environment.ContainsKey("MY_TOKEN"));
        Assert.False(psi.Environment.ContainsKey("WORKFUNNY_SECRET"));
        Assert.False(psi.Environment.ContainsKey("WORKFUNNY_INTERNAL_ENDPOINT"));
        Assert.False(psi.Environment.ContainsKey("DB_PASSWORD"));
        Assert.False(psi.Environment.ContainsKey("AZURE_CREDENTIAL"));
        Assert.False(psi.Environment.ContainsKey("DATABASE_URL"));
        Assert.False(psi.Environment.ContainsKey("CONNECTION_STRING"));
        Assert.False(psi.Environment.ContainsKey("AWS_ACCESS_KEY_ID"));

        Assert.Equal("keep-me", psi.Environment["SAFE_PUBLIC_VAR"]);
        Assert.Equal("allow-this-one", psi.Environment["ALLOWED_CUSTOM_TOKEN"]);

        var expectedTemp = Path.Combine(Path.GetFullPath(_tempDir), ".workfunny", "tmp");
        Assert.Equal(expectedTemp, result.TempDirectory);
        Assert.Equal(expectedTemp, psi.Environment["TEMP"]);
        Assert.Equal(expectedTemp, psi.Environment["TMP"]);
        Assert.True(Directory.Exists(expectedTemp));
        Assert.Contains("OPENAI_API_KEY", result.RemovedVariables);
        Assert.Contains("DB_PASSWORD", result.RemovedVariables);
    }

    [Fact]
    public void EnvironmentScrubber_EmptyWorkspace_UsesIsolatedTempSubdirectory()
    {
        var psi = new ProcessStartInfo { FileName = "powershell.exe" };
        psi.Environment["SECRET_TOKEN"] = "should-be-removed";

        var result = EnvironmentScrubber.Scrub(psi, workspaceRoot: null);

        Assert.False(psi.Environment.ContainsKey("SECRET_TOKEN"));
        Assert.StartsWith(
            Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar),
            result.TempDirectory,
            StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(
            Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar),
            result.TempDirectory.TrimEnd(Path.DirectorySeparatorChar));
        Assert.Equal(result.TempDirectory, psi.Environment["TEMP"]);
        Assert.Equal(result.TempDirectory, psi.Environment["TMP"]);
        Assert.True(Directory.Exists(result.TempDirectory));
    }

    [Fact]
    public void WindowsJobObject_ConfiguresLimits_QueriesKernel_AndDisposesCleanly()
    {
        const long customMemory = 512L * 1024 * 1024;
        using var job = new WindowsJobObject(jobMemoryLimitBytes: customMemory, activeProcessLimit: 64);

        var expectedFlags = WindowsJobObject.JobObjectLimitKillOnJobClose
            | WindowsJobObject.JobObjectLimitActiveProcess
            | WindowsJobObject.JobObjectLimitJobMemory
            | WindowsJobObject.JobObjectLimitDieOnUnhandledException;

        Assert.Equal(expectedFlags, job.LimitFlags);
        Assert.Equal(64, job.ActiveProcessLimit);
        Assert.Equal(customMemory, job.JobMemoryLimitBytes);

        if (OperatingSystem.IsWindows())
        {
            Assert.True(job.IsActive);
            var queried = job.TryQueryLimits(out var osFlags, out var osActiveLimit, out var osMemoryLimit);
            Assert.True(queried);
            Assert.Equal(expectedFlags, osFlags);
            Assert.Equal(64, osActiveLimit);
            Assert.Equal(customMemory, osMemoryLimit);
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => new WindowsJobObject(jobMemoryLimitBytes: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WindowsJobObject(activeProcessLimit: 0));
    }

    [Fact]
    public void WindowsJobObject_AssignProcess_HandlesExitedProcessSafely()
    {
        using var job = new WindowsJobObject();
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "sh",
            Arguments = OperatingSystem.IsWindows() ? "/c exit 0" : "-c \"exit 0\"",
            UseShellExecute = false,
            CreateNoWindow = true
        })!;

        proc.WaitForExit(5000);
        Assert.True(proc.HasExited);

        // Should return false cleanly without throwing or leaking handles.
        var assigned = job.AssignProcess(proc);
        Assert.False(assigned);
    }

    [Fact]
    public async Task BackgroundProcessManager_ReadyPattern_AndUtf8ChineseOutput_WorkEndToEnd()
    {
        using var manager = new BackgroundProcessManager();

        var start = await manager.StartAsync(new BackgroundStartRequest(
            Command: "Write-Output 'booting...'; Start-Sleep -Milliseconds 120; Write-Output 'READY_OK 中文日志测试'; Start-Sleep -Seconds 30",
            WorkspaceRoot: _tempDir,
            ReadyPattern: @"READY_OK\s+中文日志测试",
            ReadyTimeoutMs: 20000));

        try
        {
            Assert.True(start.Ready);
            Assert.True(start.IsRunning);
            Assert.Contains("READY_OK 中文日志测试", start.InitialOutput);
            Assert.True(start.NextOffset > 0);
            Assert.Contains(manager.ListProcesses(), p => p.ProcessId == start.ProcessId && p.IsRunning);
        }
        finally
        {
            var stop = await manager.StopAsync(start.ProcessId);
            Assert.True(stop.Found);
            Assert.True(stop.Stopped);
        }
    }

    [Fact]
    public async Task BackgroundProcessManager_ReadyPatternTimeout_ReturnsReadyFalse()
    {
        using var manager = new BackgroundProcessManager();

        var start = await manager.StartAsync(new BackgroundStartRequest(
            Command: "Write-Output 'starting_without_token'; Start-Sleep -Seconds 10",
            WorkspaceRoot: _tempDir,
            ReadyPattern: "NEVER_PRINTED_MARKER",
            ReadyTimeoutMs: 300));

        try
        {
            Assert.False(start.Ready);
            Assert.True(start.IsRunning);
        }
        finally
        {
            await manager.StopAsync(start.ProcessId);
        }
    }

    [Fact]
    public async Task BackgroundProcessManager_ReadyPort_ProbesRealTcpListener()
    {
        int freePort;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            freePort = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        using var manager = new BackgroundProcessManager();
        var script =
            $"Start-Sleep -Milliseconds 150; " +
            $"$listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, {freePort}); " +
            $"$listener.Start(); " +
            $"Write-Output 'TCP_LISTENING'; " +
            $"try {{ Start-Sleep -Seconds 30 }} finally {{ $listener.Stop() }}";

        var start = await manager.StartAsync(new BackgroundStartRequest(
            Command: script,
            WorkspaceRoot: _tempDir,
            ReadyPattern: "TCP_LISTENING",
            ReadyPort: freePort,
            ReadyTimeoutMs: 20000));

        try
        {
            Assert.True(start.Ready);
            Assert.True(start.IsRunning);
            Assert.Contains("TCP_LISTENING", start.InitialOutput);
        }
        finally
        {
            await manager.StopAsync(start.ProcessId);
        }
    }

    [Fact]
    public async Task BackgroundProcessManager_RingBuffer128KbWrap_AndIncrementalCursorRead()
    {
        using var manager = new BackgroundProcessManager();

        // Write ~190 KB of output containing ASCII + Chinese characters so the 128 KB ring buffer wraps cleanly.
        var script =
            "1..2400 | ForEach-Object { Write-Output ('LINE_' + $_.ToString('D4') + '_中文填充_' + ('X' * 65)) }; " +
            "Write-Output 'TAIL_MARKER_END'; " +
            "Start-Sleep -Seconds 30";

        var start = await manager.StartAsync(new BackgroundStartRequest(
            Command: script,
            WorkspaceRoot: _tempDir,
            ReadyPattern: "TAIL_MARKER_END",
            ReadyTimeoutMs: 30000));

        try
        {
            Assert.True(start.Ready);

            // Re-read from offset 0: must reflect ring truncation and valid UTF-8 decoding.
            var fullFromZero = manager.ReadOutput(start.ProcessId, fromOffset: 0);
            Assert.True(fullFromZero.DroppedBeforeOffset > 0);
            Assert.True(fullFromZero.WasTruncated);
            Assert.True(fullFromZero.FromOffset >= fullFromZero.DroppedBeforeOffset);
            Assert.Contains("TAIL_MARKER_END", fullFromZero.Output);
            Assert.DoesNotContain("\uFFFD", fullFromZero.Output);
            Assert.DoesNotContain("LINE_0001_中文填充_", fullFromZero.Output);
            Assert.True(Encoding.UTF8.GetByteCount(fullFromZero.Output) <= BackgroundProcessManager.RingBufferCapacityBytes);

            // Auto-advancing cursor: next call with no new output returns empty chunk at same offset.
            var incrementalEmpty = manager.ReadOutput(start.ProcessId);
            Assert.Equal(start.NextOffset, incrementalEmpty.NextOffset);
            Assert.Equal(string.Empty, incrementalEmpty.Output);
        }
        finally
        {
            await manager.StopAsync(start.ProcessId);
        }
    }

    [Fact]
    public async Task BackgroundProcessManager_IncrementalCursor_ReadsOnlyNewOutput()
    {
        using var manager = new BackgroundProcessManager();
        var gateFile = Path.Combine(_tempDir, "cursor_gate.txt");
        var escapedGate = gateFile.Replace("'", "''");

        var script =
            $"Write-Output 'CHUNK_ONE'; " +
            $"while (-not (Test-Path '{escapedGate}')) {{ Start-Sleep -Milliseconds 30 }}; " +
            $"Write-Output 'CHUNK_TWO'; " +
            $"Start-Sleep -Seconds 15";

        var start = await manager.StartAsync(new BackgroundStartRequest(
            Command: script,
            WorkspaceRoot: _tempDir,
            ReadyPattern: "CHUNK_ONE",
            ReadyTimeoutMs: 25000));

        try
        {
            Assert.True(start.Ready);
            Assert.Contains("CHUNK_ONE", start.InitialOutput);
            Assert.DoesNotContain("CHUNK_TWO", start.InitialOutput);

            await File.WriteAllTextAsync(gateFile, "go");

            var deadline = DateTimeOffset.UtcNow.AddSeconds(8);
            var accumulatedSecond = new StringBuilder();
            long lastOffset = start.NextOffset;
            while (DateTimeOffset.UtcNow < deadline)
            {
                var delta = manager.ReadOutput(start.ProcessId);
                Assert.True(delta.FromOffset >= lastOffset);
                lastOffset = delta.NextOffset;
                accumulatedSecond.Append(delta.Output);
                if (accumulatedSecond.ToString().Contains("CHUNK_TWO", StringComparison.Ordinal))
                {
                    break;
                }

                await Task.Delay(50);
            }

            var secondText = accumulatedSecond.ToString();
            Assert.Contains("CHUNK_TWO", secondText);
            Assert.DoesNotContain("CHUNK_ONE", secondText);
        }
        finally
        {
            await manager.StopAsync(start.ProcessId);
        }
    }

    [Fact]
    public async Task BackgroundProcessManager_ScrubsParentSecretsFromChildProcess()
    {
        var prevApiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        var prevWfSecret = Environment.GetEnvironmentVariable("WORKFUNNY_SECRET");
        try
        {
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", "sk-leak-check");
            Environment.SetEnvironmentVariable("WORKFUNNY_SECRET", "wf-leak-check");

            using var manager = new BackgroundProcessManager();
            var start = await manager.StartAsync(new BackgroundStartRequest(
                Command: "Write-Output \"KEY=[$env:OPENAI_API_KEY] WF=[$env:WORKFUNNY_SECRET] TEMP=[$env:TEMP] DONE\"",
                WorkspaceRoot: _tempDir,
                ReadyPattern: "DONE",
                ReadyTimeoutMs: 25000));

            // Allow brief drain in case Done arrived before exit.
            await manager.StopAsync(start.ProcessId);

            var all = manager.ReadOutput(start.ProcessId, fromOffset: 0);
            Assert.Contains("KEY=[]", all.Output);
            Assert.Contains("WF=[]", all.Output);
            var expectedTemp = Path.Combine(Path.GetFullPath(_tempDir), ".workfunny", "tmp");
            Assert.Contains($"TEMP=[{expectedTemp}]", all.Output);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", prevApiKey);
            Environment.SetEnvironmentVariable("WORKFUNNY_SECRET", prevWfSecret);
        }
    }

    [Fact]
    public async Task BackgroundProcessManager_StopAndDispose_KillEntireChildProcessTree()
    {
        var pidFile1 = Path.Combine(_tempDir, "grandchild1.pid");
        var pidFile2 = Path.Combine(_tempDir, "grandchild2.pid");

        var manager1 = new BackgroundProcessManager();
        var cmd1 =
            $"$child = Start-Process -FilePath powershell.exe -ArgumentList '-NoLogo','-NoProfile','-NonInteractive','-Command','Start-Sleep -Seconds 60' -WindowStyle Hidden -PassThru; " +
            $"Set-Content -Path '{pidFile1.Replace("'", "''")}' -Value $child.Id; " +
            $"Write-Output 'CHILD_SPAWNED'; " +
            $"Start-Sleep -Seconds 60";

        var start1 = await manager1.StartAsync(new BackgroundStartRequest(
            Command: cmd1,
            WorkspaceRoot: _tempDir,
            ReadyPattern: "CHILD_SPAWNED",
            ReadyTimeoutMs: 25000));

        Assert.True(start1.Ready);
        var grandchildPid1 = await WaitForPidFileAsync(pidFile1, TimeSpan.FromSeconds(15));

        var stopResult = await manager1.StopAsync(start1.ProcessId);
        Assert.True(stopResult.Stopped);

        await WaitForProcessExitAsync(grandchildPid1, TimeSpan.FromSeconds(15));
        if (start1.Pid is int parentPid1)
        {
            await WaitForProcessExitAsync(parentPid1, TimeSpan.FromSeconds(15));
        }

        manager1.Dispose();

        // Also test manager.Dispose() directly without prior StopAsync.
        int? parentPid2;
        int grandchildPid2;
        using (var manager2 = new BackgroundProcessManager())
        {
            var cmd2 =
                $"$child = Start-Process -FilePath powershell.exe -ArgumentList '-NoLogo','-NoProfile','-NonInteractive','-Command','Start-Sleep -Seconds 60' -WindowStyle Hidden -PassThru; " +
                $"Set-Content -Path '{pidFile2.Replace("'", "''")}' -Value $child.Id; " +
                $"Write-Output 'CHILD2_SPAWNED'; " +
                $"Start-Sleep -Seconds 60";

            var start2 = await manager2.StartAsync(new BackgroundStartRequest(
                Command: cmd2,
                WorkspaceRoot: _tempDir,
                ReadyPattern: "CHILD2_SPAWNED",
                ReadyTimeoutMs: 25000));

            Assert.True(start2.Ready);
            parentPid2 = start2.Pid;
            grandchildPid2 = await WaitForPidFileAsync(pidFile2, TimeSpan.FromSeconds(15));
        }

        await WaitForProcessExitAsync(grandchildPid2, TimeSpan.FromSeconds(15));
        if (parentPid2 is int p2)
        {
            await WaitForProcessExitAsync(p2, TimeSpan.FromSeconds(15));
        }
    }

    [Fact]
    public void CronScheduleParser_StandardFiveField_TimeZones_AndLegacyFormats()
    {
        // 1. Weekday 09:00 in Asia/Shanghai (UTC+8): Friday 2026-12-04 01:30Z is 09:30 CST,
        //    so next run must skip Saturday & Sunday and hit Monday 2026-12-07 09:00 CST = 01:00Z.
        var fridayAfterNineUtc = new DateTimeOffset(2026, 12, 4, 1, 30, 0, TimeSpan.Zero);
        var nextWeekday = CronScheduleParser.ComputeNextRun("0 9 * * MON-FRI", "Asia/Shanghai", fridayAfterNineUtc);
        Assert.Equal(new DateTimeOffset(2026, 12, 7, 1, 0, 0, TimeSpan.Zero), nextWeekday);

        // Windows timezone ID equivalence ("China Standard Time" == "Asia/Shanghai").
        var nextWinTz = CronScheduleParser.ComputeNextRun("0 9 * * 1-5", "China Standard Time", fridayAfterNineUtc);
        Assert.Equal(nextWeekday, nextWinTz);

        // 2. Step & range & comma list + Sunday 0 and 7 equivalence.
        var baseUtc = new DateTimeOffset(2026, 12, 6, 9, 50, 0, TimeSpan.Zero); // Sunday
        var sunday7 = CronScheduleParser.ComputeNextRun("0 10 * * 7", "UTC", baseUtc);
        var sunday0 = CronScheduleParser.ComputeNextRun("0 10 * * SUN", "UTC", baseUtc);
        Assert.Equal(new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero), sunday7);
        Assert.Equal(sunday7, sunday0);

        var stepNext = CronScheduleParser.ComputeNextRun("10-50/15 * * * *", "UTC", new DateTimeOffset(2026, 12, 1, 12, 26, 0, TimeSpan.Zero));
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 12, 40, 0, TimeSpan.Zero), stepNext);

        // 3. Vixie DOM/DOW union: 15th OR Monday. Dec 2026: Dec 7 is Monday, Dec 15 is Tuesday.
        var dec6 = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);
        var vixie1 = CronScheduleParser.ComputeNextRun("0 9 15 * 1", "UTC", dec6);
        Assert.Equal(new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero), vixie1);
        var vixie2 = CronScheduleParser.ComputeNextRun("0 9 15 * 1", "UTC", new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero));
        Assert.Equal(new DateTimeOffset(2026, 12, 15, 9, 0, 0, TimeSpan.Zero), vixie2);

        // 4. Month aliases + leap day Feb 29.
        var leapNext = CronScheduleParser.ComputeNextRun("0 0 29 FEB *", "UTC", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal(new DateTimeOffset(2028, 2, 29, 0, 0, 0, TimeSpan.Zero), leapNext);

        // 5. DST Spring Forward in America/New_York (2026-03-08 02:00 jumps to 03:00):
        //    02:30 local doesn't exist on 2026-03-08, so next 02:30 after 2026-03-08 06:00Z (01:00 EST) is 2026-03-09 02:30 EDT (06:30Z).
        var beforeSpringDst = new DateTimeOffset(2026, 3, 8, 6, 0, 0, TimeSpan.Zero);
        var afterSpringDst = CronScheduleParser.ComputeNextRun("30 2 * * *", "America/New_York", beforeSpringDst);
        Assert.Equal(new DateTimeOffset(2026, 3, 9, 6, 30, 0, TimeSpan.Zero), afterSpringDst);

        // 6. Legacy formats: manual, every:<N>(s|m|h), daily:HH:mm.
        Assert.Null(CronScheduleParser.ComputeNextRun("manual", "UTC", baseUtc));
        Assert.Equal(baseUtc.AddSeconds(45), CronScheduleParser.ComputeNextRun("every:45s", "UTC", baseUtc));
        Assert.Equal(baseUtc.AddMinutes(15), CronScheduleParser.ComputeNextRun("every:15m", "UTC", baseUtc));
        Assert.Equal(baseUtc.AddHours(2), CronScheduleParser.ComputeNextRun("every:2h", "UTC", baseUtc));

        var dailyNext = CronScheduleParser.ComputeNextRun("daily:09:30", "Asia/Shanghai", new DateTimeOffset(2026, 12, 1, 1, 0, 0, TimeSpan.Zero));
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 1, 30, 0, TimeSpan.Zero), dailyNext);
    }

    [Theory]
    [InlineData("", "UTC")]
    [InlineData("* * * *", "UTC")]
    [InlineData("* * * * * *", "UTC")]
    [InlineData("60 * * * *", "UTC")]
    [InlineData("0 25 * * *", "UTC")]
    [InlineData("0 0 32 * *", "UTC")]
    [InlineData("0 0 0 * *", "UTC")]
    [InlineData("0 0 * 13 *", "UTC")]
    [InlineData("0 0 * 0 *", "UTC")]
    [InlineData("0 0 * * 8", "UTC")]
    [InlineData("0 0 31 2 *", "UTC")]
    [InlineData("*/0 * * * *", "UTC")]
    [InlineData("10-5 * * * *", "UTC")]
    [InlineData("1,,2 * * * *", "UTC")]
    [InlineData("every:0m", "UTC")]
    [InlineData("every:-5m", "UTC")]
    [InlineData("every:5d", "UTC")]
    [InlineData("daily:25:00", "UTC")]
    [InlineData("0 9 * * *", "Mars/Olympus_Mons")]
    public void CronScheduleParser_RejectsMalformedAndOutOfRangeExpressions(string schedule, string timeZoneId)
    {
        var valid = CronScheduleParser.TryValidate(schedule, timeZoneId, out var error);
        Assert.False(valid);
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Throws<ArgumentException>(() => CronScheduleParser.ValidateOrThrow(schedule, timeZoneId));
    }

    [Fact]
    public void CronScheduleParser_ComputeLatestMissedSlot_HandlesAllMisfirePolicies()
    {
        // Schedule: daily at 09:00 UTC.
        var anchor = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
        // Slept across 3 days: missed Dec 1 09:00, Dec 2 09:00, Dec 3 09:00.
        var nowInsideWindow = new DateTimeOffset(2026, 12, 3, 10, 30, 0, TimeSpan.Zero); // 90m after Dec 3 09:00
        var nowOutsideWindow = new DateTimeOffset(2026, 12, 3, 11, 30, 0, TimeSpan.Zero); // 150m after Dec 3 09:00
        var expectedLatest = new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);

        // 1. skip -> always null
        Assert.Null(CronScheduleParser.ComputeLatestMissedSlot(
            "0 9 * * *", "UTC", anchor, nowInsideWindow, MisfirePolicies.Skip, 120));

        // 2. manual -> always null
        Assert.Null(CronScheduleParser.ComputeLatestMissedSlot(
            "manual", "UTC", anchor, nowInsideWindow, MisfirePolicies.FireOnceAlways, 120));

        // 3. fire_once inside 120m window -> returns single latest slot (Dec 3 09:00)
        var inside = CronScheduleParser.ComputeLatestMissedSlot(
            "0 9 * * *", "UTC", anchor, nowInsideWindow, MisfirePolicies.FireOnce, 120);
        Assert.Equal(expectedLatest, inside);

        // 4. fire_once outside 120m window -> returns null
        var outside = CronScheduleParser.ComputeLatestMissedSlot(
            "0 9 * * *", "UTC", anchor, nowOutsideWindow, MisfirePolicies.FireOnce, 120);
        Assert.Null(outside);

        // 5. fire_once_always outside window -> still returns single latest slot
        var always = CronScheduleParser.ComputeLatestMissedSlot(
            "0 9 * * *", "UTC", anchor, nowOutsideWindow, MisfirePolicies.FireOnceAlways, 120);
        Assert.Equal(expectedLatest, always);

        // 6. No missed slot yet (now < next slot) -> returns null
        var beforeSlot = new DateTimeOffset(2026, 12, 1, 8, 45, 0, TimeSpan.Zero);
        Assert.Null(CronScheduleParser.ComputeLatestMissedSlot(
            "0 9 * * *", "UTC", anchor, beforeSlot, MisfirePolicies.FireOnceAlways, 120));

        // 7. Interval schedule every:15m missed slots
        var everyAnchor = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
        var everyNow = new DateTimeOffset(2026, 12, 1, 9, 20, 0, TimeSpan.Zero); // slots: 08:15..09:15
        var everyMissed = CronScheduleParser.ComputeLatestMissedSlot(
            "every:15m", "UTC", everyAnchor, everyNow, MisfirePolicies.FireOnce, 10);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 9, 15, 0, TimeSpan.Zero), everyMissed);

        // 8. Invalid misfire policy throws ArgumentException
        Assert.Throws<ArgumentException>(() => CronScheduleParser.ComputeLatestMissedSlot(
            "0 9 * * *", "UTC", anchor, nowInsideWindow, "unknown_policy", 120));

        // 9. ComputeLatestMissedSlotFromDueAt for every:* handles 5m < lag < interval without dropping dueAt or -1s shift
        var everyDueAt = new DateTimeOffset(2026, 12, 1, 8, 15, 0, TimeSpan.Zero);
        var tenMinLate = everyDueAt.AddMinutes(10); // 10m < 15m interval
        var shortLagSlot = CronScheduleParser.ComputeLatestMissedSlotFromDueAt(
            "every:15m", "UTC", everyDueAt, tenMinLate, MisfirePolicies.FireOnce, 120);
        Assert.Equal(everyDueAt, shortLagSlot);

        var multiSlotLate = everyDueAt.AddMinutes(40); // 08:15, 08:30, 08:45 -> 08:45
        var multiSlot = CronScheduleParser.ComputeLatestMissedSlotFromDueAt(
            "every:15m", "UTC", everyDueAt, multiSlotLate, MisfirePolicies.FireOnce, 120);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 8, 45, 0, TimeSpan.Zero), multiSlot);
    }

    [Fact]
    public async Task BackgroundProcessManager_DuplicateStopAsync_IsIdempotentWithoutObjectDisposedException()
    {
        using var manager = new BackgroundProcessManager();
        var started = await manager.StartAsync(new BackgroundStartRequest(
            Command: "Write-Output 'DUP_STOP_READY'; Start-Sleep -Seconds 30",
            WorkspaceRoot: _tempDir,
            ReadyPattern: "DUP_STOP_READY",
            ReadyTimeoutMs: 25_000));

        Assert.True(started.Ready);

        var firstStop = await manager.StopAsync(started.ProcessId);
        Assert.True(firstStop.Found);
        Assert.True(firstStop.Stopped);

        var secondStop = await manager.StopAsync(started.ProcessId);
        Assert.True(secondStop.Found);
        Assert.True(secondStop.Stopped);
    }

    [Fact]
    public void CronScheduleParser_DstFallBack_DoesNotSkip59MinutesOrMissMisfireSlots()
    {
        // America/New_York 2026-11-01 02:00 EDT falls back to 01:00 EST:
        // 01:00..01:59 EDT = 05:00Z..05:59Z, 01:00..01:59 EST = 06:00Z..06:59Z.
        var at0100Edt = new DateTimeOffset(2026, 11, 1, 5, 0, 0, TimeSpan.Zero);
        var nextMin = CronScheduleParser.ComputeNextRun("* * * * *", "America/New_York", at0100Edt);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 5, 1, 0, TimeSpan.Zero), nextMin);

        var at0159Edt = new DateTimeOffset(2026, 11, 1, 5, 59, 0, TimeSpan.Zero);
        var nextEst = CronScheduleParser.ComputeNextRun("* * * * *", "America/New_York", at0159Edt);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 6, 0, 0, TimeSpan.Zero), nextEst);

        // "30 1 * * *" fires twice on 2026-11-01: 05:30Z (EDT) and 06:30Z (EST)
        var first0130 = CronScheduleParser.ComputeNextRun("30 1 * * *", "America/New_York", at0100Edt);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 5, 30, 0, TimeSpan.Zero), first0130);
        var second0130 = CronScheduleParser.ComputeNextRun("30 1 * * *", "America/New_York", first0130!.Value);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 6, 30, 0, TimeSpan.Zero), second0130);

        // Misfire lookup in the repeated hour (anchor 06:00Z, now 06:15Z) must NOT prematurely return null
        var missedRepeated = CronScheduleParser.ComputeLatestMissedSlot(
            "* 1 * * *",
            "America/New_York",
            lastAnchorUtc: new DateTimeOffset(2026, 11, 1, 6, 0, 0, TimeSpan.Zero),
            nowUtc: new DateTimeOffset(2026, 11, 1, 6, 15, 0, TimeSpan.Zero),
            misfirePolicy: MisfirePolicies.FireOnce,
            misfireWindowMinutes: 120);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 6, 15, 0, TimeSpan.Zero), missedRepeated);

        // Misfire lookup at 06:15Z for "30 1 * * *" anchored at 05:00Z must still catch 05:30Z (EDT)
        var missedFirstHalf = CronScheduleParser.ComputeLatestMissedSlot(
            "30 1 * * *",
            "America/New_York",
            lastAnchorUtc: at0100Edt,
            nowUtc: new DateTimeOffset(2026, 11, 1, 6, 15, 0, TimeSpan.Zero),
            misfirePolicy: MisfirePolicies.FireOnce,
            misfireWindowMinutes: 120);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 5, 30, 0, TimeSpan.Zero), missedFirstHalf);
    }

    [Fact]
    public void CronScheduleParser_RejectsStepOverflow_AndSupportsDow7Step()
    {
        Assert.False(CronScheduleParser.TryValidate("1/2147483647 * * * *", "UTC", out var overflowErr));
        Assert.False(string.IsNullOrWhiteSpace(overflowErr));

        Assert.True(CronScheduleParser.TryValidate("0 9 * * 7/2", "UTC", out var dowErr), dowErr);

        // 7/2 normalizes 7->0 before stepping by 2 => Sun(0), Tue(2), Thu(4), Sat(6)
        var sunMorning = new DateTimeOffset(2026, 12, 6, 8, 0, 0, TimeSpan.Zero); // Sunday
        var r1 = CronScheduleParser.ComputeNextRun("0 9 * * 7/2", "UTC", sunMorning);
        Assert.Equal(new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero), r1); // Sun
        var r2 = CronScheduleParser.ComputeNextRun("0 9 * * 7/2", "UTC", r1!.Value);
        Assert.Equal(new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero), r2); // Tue
        var r3 = CronScheduleParser.ComputeNextRun("0 9 * * 7/2", "UTC", r2!.Value);
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.Zero), r3); // Thu
        var r4 = CronScheduleParser.ComputeNextRun("0 9 * * 7/2", "UTC", r3!.Value);
        Assert.Equal(new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.Zero), r4); // Sat
    }

    [Fact]
    public async Task HeadlessAutomationExecutor_PreservesForegroundSkillRoot_AndReturnsNullSessionIdOnPreflightFailures()
    {
        var fgWs = Path.Combine(_tempDir, "fg-ws");
        var autoWs = Path.Combine(_tempDir, "auto-ws");
        var userSkills = Path.Combine(_tempDir, "user-skills");
        Directory.CreateDirectory(Path.Combine(fgWs, ".workfunny", "skills", "fg-skill"));
        Directory.CreateDirectory(Path.Combine(autoWs, ".workfunny", "skills", "auto-skill"));
        Directory.CreateDirectory(userSkills);
        File.WriteAllText(Path.Combine(fgWs, ".workfunny", "skills", "fg-skill", "SKILL.md"), "---\nname: fg-skill\ndescription: fg\n---\nbody");
        File.WriteAllText(Path.Combine(autoWs, ".workfunny", "skills", "auto-skill", "SKILL.md"), "---\nname: auto-skill\ndescription: auto\n---\nbody");

        var db = new AppDatabase(Path.Combine(_tempDir, "headless.db"));
        var ws = db.UpsertWorkspace(autoWs);
        var store = new DpapiTokenStore(_tempDir);
        var billingCredits = 100.0;
        var modelAccessible = true;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":{{billingCredits}},"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""", Encoding.UTF8, "application/json")
                });
            }
            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/models")
            {
                var json = modelAccessible
                    ? """{"data":[{"id":"glm-5.3-high","displayName":"GLM","creditMultiplier":1.0,"accessible":true}]}"""
                    : """{"data":[]}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                });
            }
            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"HEADLESS_OK\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5}}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, store);
        using var sharedSkills = new SkillLoader(userSkills, fgWs);
        var expectedFgSkillsRoot = sharedSkills.WorkspaceSkillsRoot;
        var experts = new ExpertManager(db, sharedSkills);
        var memory = new MemoryService(db);
        var ruleLoader = new WorkspaceRuleLoader(Path.Combine(_tempDir, "user-rules"));

        var executor = new HeadlessAutomationExecutor(
            db,
            api,
            sharedSkills,
            experts,
            memory,
            ruleLoader,
            () => new AgentLoop(
                api,
                db,
                new WorkspaceFileTools(db),
                new RgSearchTool(),
                new CommandTool(),
                new PermissionGuard(),
                new OfficeEngine(),
                experts: experts,
                skills: sharedSkills,
                spillManager: new ToolOutputSpillManager(Path.Combine(_tempDir, "spill")),
                ruleLoader: ruleLoader,
                permissionPolicy: new PermissionPolicyEngine(new PermissionPolicyEngineOptions
                {
                    WorkspaceRoot = fgWs,
                    UserGlobalPolicyPath = Path.Combine(_tempDir, "user-permissions.json")
                })));

        var auto = db.SaveAutomation(new AutomationSaveRequest(null, "Check", "Run", "manual", ws.Id, true, DailyCreditsCap: 1.0), null);

        // 1. unauthenticated -> SessionId is null
        var unauth = await executor.ExecuteAsync(new AutomationExecutionContext(auto, "r1", "s-unauth", "t1", null, "manual"));
        Assert.Equal("unauthenticated", unauth.StopReason);
        Assert.Null(unauth.SessionId);
        Assert.Null(db.GetSession("s-unauth"));

        await store.SaveSessionAsync(new AuthSessionDto("jwt-auto", new AuthUserDto("u1", "a@b.com", "Alice", "personal", "org1")));

        // 2. daily_credits_cap_exceeded -> SessionId is null
        db.InsertAutomationRun(auto.Id, "completed", "ok", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, estimatedCredits: 2.0);
        var dailyCap = await executor.ExecuteAsync(new AutomationExecutionContext(auto, "r2", "s-daily", "t2", null, "manual"));
        Assert.Equal("daily_credits_cap_exceeded", dailyCap.StopReason);
        Assert.Null(dailyCap.SessionId);
        Assert.Null(db.GetSession("s-daily"));

        // 3. insufficient_credits -> SessionId is null
        var uncappedAuto = db.SaveAutomation(new AutomationSaveRequest(null, "Uncapped", "Run", "manual", ws.Id, true, DailyCreditsCap: 0, ModelId: null), null);
        billingCredits = 0;
        var noCredits = await executor.ExecuteAsync(new AutomationExecutionContext(uncappedAuto, "r3", "s-cred", "t3", null, "manual"));
        Assert.Equal("insufficient_credits", noCredits.StopReason);
        Assert.Null(noCredits.SessionId);
        Assert.Null(db.GetSession("s-cred"));
        billingCredits = 100.0;

        // 4. no_model -> SessionId is null
        modelAccessible = false;
        var noModel = await executor.ExecuteAsync(new AutomationExecutionContext(uncappedAuto, "r4", "s-nomodel", "t4", null, "manual"));
        Assert.Equal("no_model", noModel.StopReason);
        Assert.Null(noModel.SessionId);
        Assert.Null(db.GetSession("s-nomodel"));
        modelAccessible = true;

        // 5. Successful run must NOT mutate sharedSkills.WorkspaceSkillsRoot
        var ok = await executor.ExecuteAsync(new AutomationExecutionContext(uncappedAuto, "r5", "s-ok", "t5", null, "manual"));
        Assert.Equal("completed", ok.Status);
        Assert.Equal("s-ok", ok.SessionId);
        Assert.Equal(expectedFgSkillsRoot, sharedSkills.WorkspaceSkillsRoot);
    }

    [Fact]
    public async Task AutomationSchedulerService_ConcurrentLongTaskDoesNotStarveOtherTasks_PreservesManualNextRun_AndDisposesWithoutObjectDisposedException()
    {
        var db = new AppDatabase(Path.Combine(_tempDir, "sched.db"));
        var longEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLong = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var longCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var scheduler = new AutomationSchedulerService(db, async (auto, ct) =>
        {
            if (auto.Name == "LongTask")
            {
                longEntered.TrySetResult();
                try
                {
                    await releaseLong.Task.WaitAsync(ct);
                    return "long-done";
                }
                catch (OperationCanceledException)
                {
                    longCanceled.TrySetResult();
                    throw;
                }
            }

            fastCompleted.TrySetResult();
            return "fast-done";
        });

        var now = DateTimeOffset.UtcNow;
        var longAuto = db.SaveAutomation(new AutomationSaveRequest(null, "LongTask", "Long", "every:60m", Enabled: true), now.AddMinutes(-1));
        var fastAuto = db.SaveAutomation(new AutomationSaveRequest(null, "FastTask", "Fast", "every:60m", Enabled: true), now.AddMinutes(30));

        // Corrupt row inserted directly into DB must not break CheckDueAutomationsAsync for healthy rows
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_tempDir, "sched.db")}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO automations (id, name, prompt, schedule, enabled, next_run_at, created_at, time_zone_id, misfire_policy)
                VALUES ('corrupt-1', 'Corrupt', 'Bad', 'invalid cron expr', 1, $next, $created, 'Mars/Bad', 'skip');
                """;
            cmd.Parameters.AddWithValue("$next", now.AddMinutes(-1).ToString("O"));
            cmd.Parameters.AddWithValue("$created", now.ToString("O"));
            cmd.ExecuteNonQuery();
        }

        // Tick 1 starts LongTask
        var tick1 = scheduler.CheckDueAutomationsAsync(nowOverride: now);
        await longEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // While LongTask is still running, make FastTask due and run Tick 2 -> must NOT be blocked by _ticking!
        db.UpdateAutomationNextRun(fastAuto.Id, now.AddSeconds(1));
        var tick2 = scheduler.CheckDueAutomationsAsync(nowOverride: now.AddSeconds(2));
        await tick2.WaitAsync(TimeSpan.FromSeconds(5));
        await fastCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(scheduler.ListRuns(fastAuto.Id));
        Assert.Equal("completed", scheduler.ListRuns(fastAuto.Id)[0].Status);

        // Manual RunNowAsync on FastTask must NOT overwrite its scheduled NextRunAt
        var scheduledNext = db.GetAutomation(fastAuto.Id)!.NextRunAt;
        var manualRun = await scheduler.RunNowAsync(fastAuto.Id);
        Assert.Equal("completed", manualRun.Status);
        Assert.Equal(scheduledNext, db.GetAutomation(fastAuto.Id)!.NextRunAt);

        // Delete cleans up gate cleanly
        Assert.True(scheduler.Delete(fastAuto.Id));

        // Dispose while LongTask is still actively running must cancel it cleanly without ObjectDisposedException
        var disposeException = Record.Exception(() => scheduler.Dispose());
        Assert.Null(disposeException);
        await longCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await tick1.WaitAsync(TimeSpan.FromSeconds(5));

        // Second Dispose must also be idempotent and safe
        Assert.Null(Record.Exception(() => scheduler.Dispose()));
    }

    private static async Task<int> WaitForPidFileAsync(string pidFilePath, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (File.Exists(pidFilePath))
            {
                var content = File.ReadAllText(pidFilePath).Trim();
                if (int.TryParse(content, out var pid) && pid > 0)
                {
                    return pid;
                }
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Timed out waiting for PID file '{pidFilePath}'.");
    }

    private static async Task WaitForProcessExitAsync(int pid, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                if (p.HasExited)
                {
                    return;
                }
            }
            catch (ArgumentException)
            {
                // Process no longer exists.
                return;
            }
            catch (InvalidOperationException)
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail($"Process {pid} was still running after {timeout.TotalSeconds:0.0}s.");
    }
}
