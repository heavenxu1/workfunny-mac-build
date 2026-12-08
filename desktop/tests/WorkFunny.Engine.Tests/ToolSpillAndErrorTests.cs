using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Context;
using WorkFunny.Engine.Office;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Tests;

public sealed class ToolSpillAndErrorTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_t102_test_{Guid.NewGuid():N}");

    public ToolSpillAndErrorTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void SpillManager_Command50KbWithTailCs1002_PreservesTailInlineAndFullLogOnDisk()
    {
        var manager = new ToolOutputSpillManager(Path.Combine(_tempDir, "cache"));
        var sb = new StringBuilder();
        sb.AppendLine("HEAD_BUILD_START: dotnet build WorkFunny.sln");
        for (var i = 1; i <= 650; i++)
        {
            if (i == 150)
            {
                sb.AppendLine("src/Middle.cs(12,5): error CS0103: The name 'missingVar' does not exist");
            }
            else if (i == 220)
            {
                sb.AppendLine("System.InvalidOperationException: Middle failure marker");
            }
            else
            {
                sb.AppendLine($"[build step {i:D4}] Compiling module WorkFunny.Module{i:D4}.cs with detailed diagnostics output padding...");
            }
        }
        sb.AppendLine("src/Program.cs(42,18): error CS1002: ; expected");
        sb.AppendLine("Build FAILED.");

        var raw = sb.ToString();
        Assert.True(raw.Length > 50_000);

        var result = manager.Process("sess-1", "call-cmd-1", "run_command", raw);

        Assert.Equal(ToolOutputCategory.Command, result.Category);
        Assert.True(result.WasTruncated);
        Assert.True(result.SpilledToDisk);
        Assert.NotNull(result.SpillFilePath);
        Assert.EndsWith(".log", result.SpillFilePath, StringComparison.OrdinalIgnoreCase);
        Assert.True(result.InlineOutput.Length <= ToolOutputSpillManager.CommandInlineCap);

        Assert.Contains("HEAD_BUILD_START", result.InlineOutput);
        Assert.Contains("error CS0103", result.InlineOutput);
        Assert.Contains("Middle failure marker", result.InlineOutput);
        Assert.Contains("error CS1002: ; expected", result.InlineOutput);
        Assert.Contains("[OUTPUT_SPILLED_TO_DISK]", result.InlineOutput);
        Assert.Contains(result.SpillFilePath, result.InlineOutput);

        Assert.True(File.Exists(result.SpillFilePath));
        var onDisk = File.ReadAllText(result.SpillFilePath, Encoding.UTF8);
        Assert.Equal(raw, onDisk);
    }

    [Fact]
    public void SpillManager_CommandMiddleErrors_CapsAt20Lines()
    {
        var manager = new ToolOutputSpillManager(Path.Combine(_tempDir, "cache"));
        var sb = new StringBuilder();
        sb.AppendLine("HEAD_LINE_001");
        for (var i = 0; i < 60; i++)
        {
            sb.AppendLine(new string('A', 100));
        }

        for (var i = 1; i <= 35; i++)
        {
            sb.AppendLine($"[mid] error CS{1000 + i}: Middle error item #{i}");
        }

        for (var i = 0; i < 160; i++)
        {
            sb.AppendLine($"[tail padding line {i:D3}] " + new string('T', 60));
        }
        sb.AppendLine("FINAL_TAIL_STATUS: OK");

        var result = manager.Process("sess-cap", "call-cap", "run_command", sb.ToString());

        Assert.True(result.WasTruncated);
        Assert.True(result.InlineOutput.Length <= ToolOutputSpillManager.CommandInlineCap);
        Assert.Contains("FINAL_TAIL_STATUS: OK", result.InlineOutput);
        Assert.Contains("MIDDLE_ERRORS_EXTRACTED (20 line(s)", result.InlineOutput);
    }

    [Fact]
    public void SpillManager_CodeRead_Respects18kLineBoundaryLineCapAndNoDiskSpill()
    {
        var manager = new ToolOutputSpillManager(Path.Combine(_tempDir, "cache"));

        var longSingleLine = new string('X', 2_600);
        var sb = new StringBuilder();
        sb.AppendLine(longSingleLine);
        for (var i = 2; i <= 260; i++)
        {
            sb.AppendLine($"Line {i:D4}: " + new string('c', 95));
        }

        var raw = sb.ToString();
        Assert.True(raw.Length > 24_000);

        var result = manager.Process(
            "sess-read",
            "call-read-1",
            "read_file",
            raw,
            readStartLine: 10,
            readLineCount: 260,
            readTotalLines: 500);

        Assert.Equal(ToolOutputCategory.CodeRead, result.Category);
        Assert.True(result.WasTruncated);
        Assert.False(result.SpilledToDisk);
        Assert.Null(result.SpillFilePath);
        Assert.True(result.InlineOutput.Length <= ToolOutputSpillManager.CodeReadInlineCap);

        var lines = result.InlineOutput.Split('\n');
        Assert.True(lines[0].Length <= ToolOutputSpillManager.CodeReadLineCap);
        Assert.Contains("line truncated", lines[0]);

        // Ensure clean line boundary before the truncation footer
        var secondLastLine = lines[^2];
        Assert.StartsWith("Line ", secondLastLine);
        Assert.EndsWith(new string('c', 95), secondLastLine);

        var footerLine = lines[^1];
        Assert.Contains("startLine:", footerLine);
        Assert.Contains("lineCount:", footerLine);
        Assert.Contains("500 total lines", footerLine);
    }

    [Fact]
    public void SpillManager_Search_Enforces12kAnd8HitsPerFileAndSpillsTxt()
    {
        Assert.Equal(ToolOutputCategory.Search, ToolOutputSpillManager.ClassifyTool("rg_search"));
        Assert.Equal(ToolOutputCategory.Search, ToolOutputSpillManager.ClassifyTool("find_files"));
        Assert.Equal(ToolOutputCategory.Search, ToolOutputSpillManager.ClassifyTool("find_symbol"));
        Assert.Equal(ToolOutputCategory.Search, ToolOutputSpillManager.ClassifyTool("search_knowledge"));

        var manager = new ToolOutputSpillManager(Path.Combine(_tempDir, "cache"));
        var sb = new StringBuilder();
        for (var i = 1; i <= 20; i++)
        {
            sb.AppendLine($"src/HeavyFile.cs:{i}: var match_{i} = ComputeValue({i});");
        }
        for (var i = 1; i <= 5; i++)
        {
            sb.AppendLine($"src/OtherFile.cs:{i}: var other_{i} = true;");
        }

        var raw = sb.ToString();
        var result = manager.Process("sess-search", "call-search-1", "rg_search", raw);

        Assert.Equal(ToolOutputCategory.Search, result.Category);
        Assert.True(result.WasTruncated);
        Assert.True(result.SpilledToDisk);
        Assert.NotNull(result.SpillFilePath);
        Assert.EndsWith(".txt", result.SpillFilePath, StringComparison.OrdinalIgnoreCase);
        Assert.True(result.InlineOutput.Length <= ToolOutputSpillManager.SearchInlineCap);

        Assert.Contains("src/HeavyFile.cs:8:", result.InlineOutput);
        Assert.DoesNotContain("src/HeavyFile.cs:9:", result.InlineOutput);
        Assert.Contains("src/OtherFile.cs:5:", result.InlineOutput);
        Assert.Contains("25 hit(s) across 2 file(s)", result.InlineOutput);
        Assert.Contains("[OUTPUT_SPILLED_TO_DISK]", result.InlineOutput);
        Assert.Equal(raw, File.ReadAllText(result.SpillFilePath, Encoding.UTF8));
    }

    [Fact]
    public void SpillManager_RichOrMcp_Respects16kAndSpillsMdOrJson()
    {
        Assert.Equal(ToolOutputCategory.RichOrMcp, ToolOutputSpillManager.ClassifyTool("office_read"));
        Assert.Equal(ToolOutputCategory.RichOrMcp, ToolOutputSpillManager.ClassifyTool("ocr_recognize"));
        Assert.Equal(ToolOutputCategory.RichOrMcp, ToolOutputSpillManager.ClassifyTool("web_fetch"));
        Assert.Equal(ToolOutputCategory.RichOrMcp, ToolOutputSpillManager.ClassifyTool("mcp__github__list_issues"));
        Assert.Equal(ToolOutputCategory.RichOrMcp, ToolOutputSpillManager.ClassifyTool("unknown_custom_tool"));

        var manager = new ToolOutputSpillManager(Path.Combine(_tempDir, "cache"));

        var mdBuilder = new StringBuilder();
        for (var i = 0; i < 400; i++)
        {
            mdBuilder.AppendLine($"## Section {i}: Detailed document paragraph with markdown content for testing.");
        }
        var mdRaw = mdBuilder.ToString();
        var mdResult = manager.Process("sess-rich", "call-office", "office_read", mdRaw);

        Assert.Equal(ToolOutputCategory.RichOrMcp, mdResult.Category);
        Assert.True(mdResult.WasTruncated);
        Assert.True(mdResult.SpilledToDisk);
        Assert.EndsWith(".md", mdResult.SpillFilePath!, StringComparison.OrdinalIgnoreCase);
        Assert.True(mdResult.InlineOutput.Length <= ToolOutputSpillManager.RichOrMcpInlineCap);
        Assert.Contains("[OUTPUT_SPILLED_TO_DISK]", mdResult.InlineOutput);
        Assert.Equal(mdRaw, File.ReadAllText(mdResult.SpillFilePath!, Encoding.UTF8));

        var items = Enumerable.Range(1, 500).Select(i => new { id = i, title = $"Issue #{i} with payload" });
        var jsonRaw = JsonSerializer.Serialize(items);
        var jsonResult = manager.Process("sess-rich", "call-mcp", "mcp__github__list_issues", jsonRaw);

        Assert.True(jsonResult.WasTruncated);
        Assert.True(jsonResult.SpilledToDisk);
        Assert.EndsWith(".json", jsonResult.SpillFilePath!, StringComparison.OrdinalIgnoreCase);
        Assert.True(jsonResult.InlineOutput.Length <= ToolOutputSpillManager.RichOrMcpInlineCap);
        Assert.Equal(jsonRaw, File.ReadAllText(jsonResult.SpillFilePath!, Encoding.UTF8));
    }

    [Fact]
    public void SpillManager_CleanupExpired_RemovesOldFilesAndPreservesFreshFiles()
    {
        var cacheRoot = Path.Combine(_tempDir, "ttl-cache");
        var manager = new ToolOutputSpillManager(cacheRoot);

        var expiredResult = manager.Process("old-session", "call-old", "run_command", "old log");
        var freshResult = manager.Process("new-session", "call-new", "run_command", "new log");

        File.SetLastWriteTimeUtc(expiredResult.SpillFilePath!, DateTime.UtcNow.AddHours(-25));
        File.SetLastWriteTimeUtc(freshResult.SpillFilePath!, DateTime.UtcNow.AddHours(-1));

        var removed = manager.CleanupExpired();

        Assert.Equal(1, removed);
        Assert.False(File.Exists(expiredResult.SpillFilePath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(expiredResult.SpillFilePath)!));
        Assert.True(File.Exists(freshResult.SpillFilePath));
    }

    [Fact]
    public void ToolErrorEnvelope_SupportsAll12CodesAndTop5SimilarFileSuggestions()
    {
        var allCodes = Enum.GetValues<ToolErrorCode>();
        Assert.Equal(12, allCodes.Length);

        foreach (var code in allCodes)
        {
            var tee = new ToolExecutionException(code, retryable: code != ToolErrorCode.PERMISSION_DENIED, $"Summary for {code}", "Diag", "Next");
            var text = tee.ToEnvelopeText();
            Assert.Contains("[TOOL_ERROR]", text);
            Assert.Contains($"code: {code}", text);
            Assert.Contains($"summary: Summary for {code}", text);
            Assert.Contains("diagnostics: Diag", text);
            Assert.Contains("nextAction: Next", text);
        }

        var searchDir = Path.Combine(_tempDir, "src");
        Directory.CreateDirectory(searchDir);
        var expectedSimilar = new[]
        {
            "UserService.cs",
            "UserServices.cs",
            "UserSession.cs",
            "UserSettings.cs",
            "UserStore.cs"
        };
        foreach (var f in expectedSimilar)
        {
            File.WriteAllText(Path.Combine(searchDir, f), "// ok");
        }
        File.WriteAllText(Path.Combine(searchDir, "ZebraReport.txt"), "unrelated");
        File.WriteAllText(Path.Combine(searchDir, "BillingInvoice.sql"), "unrelated");
        File.WriteAllText(Path.Combine(searchDir, "QuantumGraph.md"), "unrelated");

        var missingPath = Path.Combine(searchDir, "UserServce.cs");
        var mappedNotFound = ToolErrorEnvelope.FromException(
            "read_file",
            new FileNotFoundException("Could not find file.", missingPath),
            missingPath);

        Assert.Equal(ToolErrorCode.FILE_NOT_FOUND, mappedNotFound.ErrorCode);
        Assert.True(mappedNotFound.Retryable);
        Assert.NotNull(mappedNotFound.Diagnostics);
        foreach (var sim in expectedSimilar)
        {
            Assert.Contains(sim, mappedNotFound.Diagnostics);
        }
        Assert.DoesNotContain("QuantumGraph.md", mappedNotFound.Diagnostics);

        var denied = ToolErrorEnvelope.FromException("write_file", new UnauthorizedAccessException("Access denied"), missingPath);
        Assert.Equal(ToolErrorCode.PERMISSION_DENIED, denied.ErrorCode);
        Assert.False(denied.Retryable);

        var officeLockEx = new IOException("The process cannot access the file because it is being used by another process.", unchecked((int)0x80070020));
        var locked = ToolErrorEnvelope.FromException("office_write", officeLockEx, Path.Combine(_tempDir, "report.xlsx"));
        Assert.Equal(ToolErrorCode.TRANSIENT_IO, locked.ErrorCode);
        Assert.True(locked.Retryable);
        Assert.Contains("outputPath", locked.NextAction);

        var schemaArg = ToolErrorEnvelope.FromException("edit_file", new ArgumentException("Missing oldText", "oldText"));
        Assert.Equal(ToolErrorCode.SCHEMA_VALIDATION, schemaArg.ErrorCode);
        Assert.True(schemaArg.Retryable);

        var schemaJson = ToolErrorEnvelope.FromException("edit_file", new JsonException("Unexpected token"));
        Assert.Equal(ToolErrorCode.SCHEMA_VALIDATION, schemaJson.ErrorCode);
        Assert.True(schemaJson.Retryable);

        var timeout = ToolErrorEnvelope.FromException("web_fetch", new TimeoutException("Timed out"));
        Assert.Equal(ToolErrorCode.TRANSIENT_IO, timeout.ErrorCode);
        Assert.True(timeout.Retryable);

        var mcpErr = ToolErrorEnvelope.FromException("mcp__docs__search", new InvalidOperationException("Server closed"));
        Assert.Equal(ToolErrorCode.MCP_UNAVAILABLE, mcpErr.ErrorCode);
        Assert.True(mcpErr.Retryable);
    }

    [Fact]
    public void ToolCircuitBreaker_DistinguishesSoftModifiedRetriesVsHardFailuresAndIdenticalDoomLoop()
    {
        var breaker = new ToolCircuitBreaker();

        // 4 soft retries with modified arguments -> 4 * 0.5 = 2.0 < 5.0 (NOT tripped)
        for (var i = 1; i <= 4; i++)
        {
            var args = $"{{\"path\":\"missing_{i}.cs\"}}";
            var pre = breaker.ShouldBlockBeforeExecution("read_file", args);
            Assert.False(pre.Blocked);

            var rec = breaker.RecordResult("read_file", args, isError: true, retryable: true);
            Assert.False(rec.Tripped);
            Assert.Equal(0.5, rec.AppliedWeight);
            Assert.Equal(i * 0.5, rec.CurrentScore);
        }

        Assert.False(breaker.IsToolTripped("read_file"));
        Assert.Equal(2.0, breaker.GetToolFailureScore("read_file"));

        // Identical fingerprint (even with different JSON property order/whitespace) blocked on 2nd call
        var check1 = breaker.ShouldBlockBeforeExecution("edit_file", "{\"b\":2,\"a\":1}");
        Assert.False(check1.Blocked);
        breaker.RecordResult("edit_file", "{\"b\":2,\"a\":1}", isError: true, retryable: true);

        var check2 = breaker.ShouldBlockBeforeExecution("edit_file", "{ \"a\" : 1 , \"b\" : 2 }");
        Assert.True(check2.Blocked);
        Assert.Equal("doom_loop", check2.Reason);
        Assert.Equal(2, check2.CallCount);

        // Non-retryable hard errors trip at 3.0 (3 * 1.0)
        var hard1 = breaker.RecordResult("write_file", "{\"path\":\"/restricted/1\"}", isError: true, retryable: false);
        var hard2 = breaker.RecordResult("write_file", "{\"path\":\"/restricted/2\"}", isError: true, retryable: false);
        Assert.False(hard1.Tripped);
        Assert.False(hard2.Tripped);
        var hard3 = breaker.RecordResult("write_file", "{\"path\":\"/restricted/3\"}", isError: true, retryable: false);
        Assert.True(hard3.Tripped);
        Assert.Equal(3.0, hard3.CurrentScore);
        Assert.True(breaker.IsToolTripped("write_file"));

        // Success resets tool failure score and tripped state
        var resetRec = breaker.RecordResult("write_file", "{\"path\":\"allowed.txt\"}", isError: false);
        Assert.False(resetRec.Tripped);
        Assert.Equal(0.0, breaker.GetToolFailureScore("write_file"));
        Assert.False(breaker.IsToolTripped("write_file"));
    }

    [Fact]
    public void ToolCircuitBreaker_AllowsReadRecoveryAfterStaleMtimeAndReadBeforeEditRequired()
    {
        var breaker = new ToolCircuitBreaker();
        const string readFooArgs = "{\"path\":\"foo.cs\"}";
        const string editFooArgs = "{\"path\":\"foo.cs\",\"oldText\":\"a\",\"newText\":\"b\"}";

        // 1. read_file("foo.cs") -> external mtime change -> edit_file("foo.cs") returns STALE_FILE_MTIME -> exact read_file("foo.cs") -> exact edit_file("foo.cs")
        Assert.False(breaker.ShouldBlockBeforeExecution("read_file", readFooArgs).Blocked);
        breaker.RecordResult("read_file", readFooArgs, isError: false);

        Assert.False(breaker.ShouldBlockBeforeExecution("edit_file", editFooArgs).Blocked);
        breaker.RecordResult("edit_file", editFooArgs, isError: true, retryable: true, errorCode: ToolErrorCode.STALE_FILE_MTIME);

        var reRead = breaker.ShouldBlockBeforeExecution("read_file", readFooArgs);
        Assert.False(reRead.Blocked);
        breaker.RecordResult("read_file", readFooArgs, isError: false);

        var retryEdit = breaker.ShouldBlockBeforeExecution("edit_file", editFooArgs);
        Assert.False(retryEdit.Blocked);
        breaker.RecordResult("edit_file", editFooArgs, isError: false);

        // 2. edit_file("bar.cs") returns READ_BEFORE_EDIT_REQUIRED -> read_file("bar.cs") -> exact edit_file("bar.cs")
        const string readBarArgs = "{\"path\":\"bar.cs\"}";
        const string editBarArgs = "{\"path\":\"bar.cs\",\"oldText\":\"x\",\"newText\":\"y\"}";

        Assert.False(breaker.ShouldBlockBeforeExecution("edit_file", editBarArgs).Blocked);
        breaker.RecordResult("edit_file", editBarArgs, isError: true, retryable: true, errorCode: ToolErrorCode.READ_BEFORE_EDIT_REQUIRED);

        Assert.False(breaker.ShouldBlockBeforeExecution("read_file", readBarArgs).Blocked);
        breaker.RecordResult("read_file", readBarArgs, isError: false);

        var retryBarEdit = breaker.ShouldBlockBeforeExecution("edit_file", editBarArgs);
        Assert.False(retryBarEdit.Blocked);
        breaker.RecordResult("edit_file", editBarArgs, isError: false);
    }

    [Fact]
    public void ToolCircuitBreaker_AllowsPostEditCommandRerun_AndAssignsSoftWeightAfterPriorSuccess()
    {
        var breaker = new ToolCircuitBreaker();
        const string verifyCmdArgs = "{\"command\":\"echo verify\"}";
        const string editArgs = "{\"path\":\"foo.cs\",\"oldText\":\"1\",\"newText\":\"2\"}";

        // run_command -> edit_file -> exact same run_command succeeds
        Assert.False(breaker.ShouldBlockBeforeExecution("run_command", verifyCmdArgs).Blocked);
        breaker.RecordResult("run_command", verifyCmdArgs, isError: false);

        Assert.False(breaker.ShouldBlockBeforeExecution("edit_file", editArgs).Blocked);
        breaker.RecordResult("edit_file", editArgs, isError: false);

        Assert.False(breaker.ShouldBlockBeforeExecution("run_command", verifyCmdArgs).Blocked);
        breaker.RecordResult("run_command", verifyCmdArgs, isError: false);

        // Failing run_command -> edit_file -> exact same run_command succeeds
        const string testCmdArgs = "{\"command\":\"dotnet test\"}";
        Assert.False(breaker.ShouldBlockBeforeExecution("run_command", testCmdArgs).Blocked);
        breaker.RecordResult("run_command", testCmdArgs, isError: true, retryable: true);

        Assert.False(breaker.ShouldBlockBeforeExecution("edit_file", editArgs).Blocked);
        breaker.RecordResult("edit_file", editArgs, isError: false);

        Assert.False(breaker.ShouldBlockBeforeExecution("run_command", testCmdArgs).Blocked);
        breaker.RecordResult("run_command", testCmdArgs, isError: false);

        // Prior successful call that later fails with retryable: true gets 0.5 soft weight (NOT 1.0 hard weight)
        const string readArgs = "{\"path\":\"ephemeral.cs\"}";
        Assert.False(breaker.ShouldBlockBeforeExecution("read_file", readArgs).Blocked);
        breaker.RecordResult("read_file", readArgs, isError: false);

        // Intervening tool so it's not blocked as consecutive identical
        Assert.False(breaker.ShouldBlockBeforeExecution("list_dir", "{}").Blocked);
        breaker.RecordResult("list_dir", "{}", isError: false);

        Assert.False(breaker.ShouldBlockBeforeExecution("read_file", readArgs).Blocked);
        var laterFail = breaker.RecordResult("read_file", readArgs, isError: true, retryable: true, errorCode: ToolErrorCode.FILE_NOT_FOUND);
        Assert.Equal(ToolCircuitBreaker.SoftErrorWeight, laterFail.AppliedWeight);
        Assert.Equal(ToolCircuitBreaker.SoftTripThreshold, laterFail.ActiveThreshold);
        Assert.False(laterFail.Tripped);
    }

    [Fact]
    public void ToolCircuitBreaker_BlocksConsecutiveIdenticalAndUnresolvedRepeatedFailures()
    {
        var breaker = new ToolCircuitBreaker();
        const string readArgs = "{\"path\":\"a.txt\"}";

        // 1. Two consecutive identical calls -> blocked on 2nd attempt
        Assert.False(breaker.ShouldBlockBeforeExecution("read_file", readArgs).Blocked);
        breaker.RecordResult("read_file", readArgs, isError: false);

        var consecutiveDup = breaker.ShouldBlockBeforeExecution("read_file", readArgs);
        Assert.True(consecutiveDup.Blocked);
        Assert.Equal("doom_loop", consecutiveDup.Reason);
        Assert.Equal(2, consecutiveDup.CallCount);

        // 2. Failing call -> unrelated read-only call -> exact same failing call -> blocked on 2nd attempt
        var breaker2 = new ToolCircuitBreaker();
        const string badCmdArgs = "{\"command\":\"bad-cmd\"}";
        Assert.False(breaker2.ShouldBlockBeforeExecution("run_command", badCmdArgs).Blocked);
        breaker2.RecordResult("run_command", badCmdArgs, isError: true, retryable: true);

        Assert.False(breaker2.ShouldBlockBeforeExecution("list_dir", "{}").Blocked);
        breaker2.RecordResult("list_dir", "{}", isError: false);

        var unresolvedRepeat = breaker2.ShouldBlockBeforeExecution("run_command", badCmdArgs);
        Assert.True(unresolvedRepeat.Blocked);
        Assert.Equal("doom_loop", unresolvedRepeat.Reason);
        Assert.Equal(2, unresolvedRepeat.CallCount);

        // 3. TARGET_NOT_FOUND on edit_file is NOT resolved by read_file; repeating identical edit_file still blocks
        var breaker3 = new ToolCircuitBreaker();
        const string badEditArgs = "{\"path\":\"a.txt\",\"oldText\":\"missing\",\"newText\":\"x\"}";
        Assert.False(breaker3.ShouldBlockBeforeExecution("edit_file", badEditArgs).Blocked);
        breaker3.RecordResult("edit_file", badEditArgs, isError: true, retryable: true, errorCode: ToolErrorCode.TARGET_NOT_FOUND);

        Assert.False(breaker3.ShouldBlockBeforeExecution("read_file", readArgs).Blocked);
        breaker3.RecordResult("read_file", readArgs, isError: false);

        var unresolvedEditRepeat = breaker3.ShouldBlockBeforeExecution("edit_file", badEditArgs);
        Assert.True(unresolvedEditRepeat.Blocked);
        Assert.Equal("doom_loop", unresolvedEditRepeat.Reason);
    }

    [Fact]
    public async Task CommandTool_PreservesOver32KbTailOutputAndChineseUtf8OnWindows()
    {
        var tool = new CommandTool();

        // Generate > 45 KB output with deterministic tail marker
        var lineBody = new string('Z', 64);
        var largeCmd = $"foreach ($i in 1..700) {{ \"LINE_${{i}}_{lineBody}\" }}; Write-Output 'error CS1002: ; expected'";
        var largeResult = await tool.RunAsync(_tempDir, largeCmd, timeoutSeconds: 90);

        Assert.Equal(0, largeResult.ExitCode);
        Assert.False(largeResult.TimedOut);
        Assert.False(largeResult.Truncated);
        Assert.True(largeResult.Output.Length > 45_000, $"Expected >45KB output, got {largeResult.Output.Length}");
        Assert.Contains("error CS1002: ; expected", largeResult.Output);

        // Feed real CommandTool output through ToolOutputSpillManager
        var manager = new ToolOutputSpillManager(Path.Combine(_tempDir, "cmd-spill"));
        var spill = manager.Process("sess-e2e", "call-e2e", "run_command", largeResult.Output);
        Assert.True(spill.WasTruncated);
        Assert.Contains("error CS1002: ; expected", spill.InlineOutput);
        Assert.Equal(largeResult.Output, File.ReadAllText(spill.SpillFilePath!, Encoding.UTF8));

        // Verify UTF-8 Chinese characters survive Windows PowerShell execution cleanly
        var utf8Cmd = "Write-Output '中文控制台输出验证_WorkFunny'";
        var utf8Result = await tool.RunAsync(_tempDir, utf8Cmd, timeoutSeconds: 90);
        Assert.Equal(0, utf8Result.ExitCode);
        Assert.Contains("中文控制台输出验证_WorkFunny", utf8Result.Output);
    }

    [Fact]
    public void SpillManager_SmallOutputsAndErrorEnvelopePassthrough_HandleBoundaryCases()
    {
        var manager = new ToolOutputSpillManager(Path.Combine(_tempDir, "boundary-cache"));

        var smallCode = "line 1\nline 2\nline 3";
        var codeRes = manager.Process("s1", "c1", "read_file", smallCode);
        Assert.False(codeRes.WasTruncated);
        Assert.False(codeRes.SpilledToDisk);
        Assert.Equal(smallCode, codeRes.InlineOutput);

        var smallSearch = "src/A.cs:1: hit1\nsrc/A.cs:2: hit2";
        var searchRes = manager.Process("s1", "c2", "find_files", smallSearch);
        Assert.False(searchRes.WasTruncated);
        Assert.False(searchRes.SpilledToDisk);
        Assert.Equal(smallSearch, searchRes.InlineOutput);

        var smallRich = "# Summary\nEverything succeeded.";
        var richRes = manager.Process("s1", "c3", "web_fetch", smallRich);
        Assert.False(richRes.WasTruncated);
        Assert.False(richRes.SpilledToDisk);
        Assert.Equal(smallRich, richRes.InlineOutput);

        var existingSub = Path.Combine(_tempDir, "OrdersModule");
        Directory.CreateDirectory(existingSub);
        var missingSub = Path.Combine(_tempDir, "OrderModule", "file.cs");
        var dirMapped = ToolErrorEnvelope.FromException("list_dir", new DirectoryNotFoundException("Directory not found"), missingSub);
        Assert.Equal(ToolErrorCode.FILE_NOT_FOUND, dirMapped.ErrorCode);
        Assert.True(dirMapped.Retryable);
        Assert.Contains("OrdersModule/", dirMapped.Diagnostics);

        var original = new ToolExecutionException(ToolErrorCode.OFFICE_ANCHOR_NOT_FOUND, retryable: true, "Sheet not found");
        var passthrough = ToolErrorEnvelope.FromException("office_read", original);
        Assert.Same(original, passthrough);
    }

    [Fact]
    public async Task CommandTool_NormalMultilineStdoutAndStderr_CapturesAllLinesWithoutTimeout()
    {
        var tool = new CommandTool();
        var cmd =
            "Write-Output 'STDOUT_LINE_1'; " +
            "[Console]::Error.WriteLine('STDERR_LINE_1'); " +
            "Write-Output 'STDOUT_LINE_2'; " +
            "[Console]::Error.WriteLine('STDERR_LINE_2'); " +
            "Write-Output 'STDOUT_LINE_3'";

        var result = await tool.RunAsync(_tempDir, cmd, timeoutSeconds: 30);

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.Contains("STDOUT_LINE_1", result.Output, StringComparison.Ordinal);
        Assert.Contains("STDOUT_LINE_2", result.Output, StringComparison.Ordinal);
        Assert.Contains("STDOUT_LINE_3", result.Output, StringComparison.Ordinal);
        Assert.Contains("[stderr] STDERR_LINE_1", result.Output, StringComparison.Ordinal);
        Assert.Contains("[stderr] STDERR_LINE_2", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CommandTool_DetachedChildHoldingInheritedPipes_DoesNotFalseTimeoutAndPreservesStdout()
    {
        var tool = new CommandTool();
        var childExe = OperatingSystem.IsWindows() ? "powershell.exe" : "sh";
        var childArgs = OperatingSystem.IsWindows()
            ? "-NoLogo -NoProfile -NonInteractive -Command \"Start-Sleep -Seconds 20\""
            : "-c \"sleep 20\"";

        var cmd =
            "Write-Output 'BEFORE_DETACH_MARKER'; " +
            $"$psi = [System.Diagnostics.ProcessStartInfo]::new('{childExe}', '{childArgs.Replace("'", "''")}'); " +
            "$psi.UseShellExecute = $false; " +
            "$psi.CreateNoWindow = $true; " +
            "$child = [System.Diagnostics.Process]::Start($psi); " +
            "Write-Output \"DETACHED_CHILD_PID=$($child.Id)\"";

        var sw = Stopwatch.StartNew();
        var result = await tool.RunAsync(_tempDir, cmd, timeoutSeconds: 30);
        sw.Stop();

        try
        {
            Assert.True(
                sw.ElapsedMilliseconds < 8_000,
                $"Expected fast return after root exit, but took {sw.ElapsedMilliseconds} ms.");
            Assert.False(result.TimedOut);
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("BEFORE_DETACH_MARKER", result.Output, StringComparison.Ordinal);

            if (OperatingSystem.IsWindows())
            {
                // Verify the sandboxed runner path also handles detached pipe holders without false timeout.
                var sandboxSw = Stopwatch.StartNew();
                var sandboxResult = await tool.RunAsync(
                    _tempDir,
                    cmd,
                    timeoutSeconds: 30,
                    sandboxOptions: new SandboxExecutionOptions(EnableRestrictedToken: true));
                sandboxSw.Stop();

                Assert.True(
                    sandboxSw.ElapsedMilliseconds < 8_000,
                    $"Expected fast return on sandboxed path, but took {sandboxSw.ElapsedMilliseconds} ms.");
                Assert.False(sandboxResult.TimedOut);
                Assert.Equal(0, sandboxResult.ExitCode);
                Assert.Contains("BEFORE_DETACH_MARKER", sandboxResult.Output, StringComparison.Ordinal);
            }
        }
        finally
        {
            TryKillReportedChildPid(result.Output);
        }
    }

    [Fact]
    public async Task CommandTool_RootCommandExceedsTimeout_SetsTimedOutTrue()
    {
        var tool = new CommandTool();
        var cmd = "Write-Output 'BEFORE_SLEEP'; Start-Sleep -Seconds 20; Write-Output 'AFTER_SLEEP'";

        var sw = Stopwatch.StartNew();
        var result = await tool.RunAsync(_tempDir, cmd, timeoutSeconds: 1);
        sw.Stop();

        Assert.True(result.TimedOut);
        Assert.True(
            sw.ElapsedMilliseconds < 10_000,
            $"Expected timeout kill well before 20s sleep, took {sw.ElapsedMilliseconds} ms.");
        Assert.DoesNotContain("AFTER_SLEEP", result.Output, StringComparison.Ordinal);
    }

    private static void TryKillReportedChildPid(string output)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("DETACHED_CHILD_PID=", StringComparison.Ordinal)
                && int.TryParse(line["DETACHED_CHILD_PID=".Length..], out var pid)
                && pid > 0)
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    if (!p.HasExited)
                    {
                        p.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                }
            }
        }
    }

    [Fact]
    public void WorkspaceFileTools_WriteFile_NewFileWithoutPriorRead_SucceedsAtomically()
    {
        var tools = new WorkspaceFileTools();
        var res = tools.WriteFile(_tempDir, "brand-new.txt", "hello atomic", sessionId: "sess-new");

        Assert.True(res.Saved);
        Assert.Equal("hello atomic", File.ReadAllText(res.Path, Encoding.UTF8));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
    }

    [Fact]
    public void WorkspaceFileTools_WriteFile_ExistingFileWithoutPriorRead_ThrowsReadBeforeEditRequiredAndPreservesContent()
    {
        var tools = new WorkspaceFileTools();
        var fullPath = Path.Combine(_tempDir, "existing.txt");
        File.WriteAllText(fullPath, "original content", new UTF8Encoding(false));

        var ex = Assert.Throws<ToolExecutionException>(() =>
            tools.WriteFile(_tempDir, "existing.txt", "overwritten", sessionId: "sess-unread"));

        Assert.Equal(ToolErrorCode.READ_BEFORE_EDIT_REQUIRED, ex.ErrorCode);
        Assert.Equal("original content", File.ReadAllText(fullPath, Encoding.UTF8));
    }

    [Fact]
    public void WorkspaceFileTools_WriteFile_ExistingFileAfterReadFile_Succeeds()
    {
        var tools = new WorkspaceFileTools();
        var fullPath = Path.Combine(_tempDir, "editable.txt");
        File.WriteAllText(fullPath, "v1", new UTF8Encoding(false));

        tools.ReadFile(_tempDir, "editable.txt", sessionId: "sess-read");
        var res1 = tools.WriteFile(_tempDir, "editable.txt", "v2", sessionId: "sess-read");
        Assert.True(res1.Saved);
        Assert.Equal("v2", File.ReadAllText(fullPath, Encoding.UTF8));

        // Subsequent write in the same session also succeeds because WriteFile updates read state.
        var res2 = tools.WriteFile(_tempDir, "editable.txt", "v3", sessionId: "sess-read");
        Assert.True(res2.Saved);
        Assert.Equal("v3", File.ReadAllText(fullPath, Encoding.UTF8));
    }

    [Fact]
    public async Task WorkspaceFileTools_WriteFile_WaitsForSharedFileMutationLock()
    {
        var tools = new WorkspaceFileTools();
        var fullPath = Path.Combine(_tempDir, "locked.txt");
        File.WriteAllText(fullPath, "initial", new UTF8Encoding(false));

        var lockHandle = FileMutationLockRegistry.Shared.Acquire(fullPath);
        Task<FsSaveFileResult> writeTask;
        try
        {
            writeTask = Task.Run(() => tools.WriteFile(_tempDir, "locked.txt", "from-tool"));
            await Task.Delay(120);
            Assert.False(writeTask.IsCompleted);
            Assert.Equal("initial", File.ReadAllText(fullPath, Encoding.UTF8));
        }
        finally
        {
            lockHandle.Dispose();
        }

        var res = await writeTask;
        Assert.True(res.Saved);
        Assert.Equal("from-tool", File.ReadAllText(fullPath, Encoding.UTF8));
    }

    [Fact]
    public async Task AgentLoop_EmptyWorkspaceRoot_WriteFileAndListDir_FailWithPermissionErrorInsteadOfArgumentNull()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-empty-ws", new AuthUserDto("u1", "a@b.com", "Alice", "personal", "org1")));

        var db = new AppDatabase(Path.Combine(_tempDir, "agent.db"));
        var sess = db.CreateSession("Empty WS Test", "glm-5.3-high");

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":200,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""", Encoding.UTF8, "application/json")
                };
            }

            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var body = await req.Content!.ReadAsStringAsync();
                if (!body.Contains("\"tool_call_id\":\"c_write_nullws\"", StringComparison.Ordinal))
                {
                    var sse = BuildToolCallSse("c_write_nullws", "write_file", """{"path":"rel.txt","content":"x"}""");
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                    };
                }
                if (!body.Contains("\"tool_call_id\":\"c_listdir_nullws\"", StringComparison.Ordinal))
                {
                    var sse = BuildToolCallSse("c_listdir_nullws", "list_dir", """{}""");
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"Handled safely.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, store);
        var loop = new AgentLoop(
            api,
            db,
            new WorkspaceFileTools(db),
            new RgSearchTool(),
            new CommandTool(),
            new PermissionGuard(),
            new OfficeEngine(),
            spillManager: new ToolOutputSpillManager(Path.Combine(_tempDir, "spill-empty-ws")),
            ruleLoader: new WorkspaceRuleLoader(Path.Combine(_tempDir, "user-rules")),
            permissionPolicy: new PermissionPolicyEngine(new PermissionPolicyEngineOptions
            {
                WorkspaceRoot = null,
                UserGlobalPolicyPath = Path.Combine(_tempDir, "user-permissions.json")
            }));

        var res = await loop.ExecuteAsync(
            sess.Id,
            "turn_empty_ws",
            "ast_empty_ws",
            "glm-5.3-high",
            [new ChatCompletionMessage("user", "Try writing and listing without workspace")],
            workspaceRoot: null!,
            PermissionModes.AutoExecute,
            (_, _) => { },
            CancellationToken.None);

        Assert.Contains("Handled safely.", res.FinalContent);
        var traces = db.GetToolTraces(sess.Id);
        Assert.Contains(traces, t => t.ToolName == "write_file" && t.Status == "denied" && (t.ResultJson ?? string.Empty).Contains("No active workspace", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(traces, t => t.ToolName == "list_dir" && t.Status == "denied" && (t.ResultJson ?? string.Empty).Contains("No active workspace", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void WorkspaceFileTools_WriteFile_ExternalModificationAfterRead_ThrowsStaleFileMtimeAndPreservesDiskContent()
    {
        var tools = new WorkspaceFileTools();
        var fullPath = Path.Combine(_tempDir, "stale-write.txt");
        File.WriteAllText(fullPath, "initial v1\n", new UTF8Encoding(false));

        tools.ReadFile(_tempDir, "stale-write.txt", sessionId: "sess-stale-write");

        const string externalContent = "external edit on disk\nline 2 preserved\n";
        File.WriteAllText(fullPath, externalContent, new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(fullPath, DateTime.UtcNow.AddSeconds(5));

        var ex = Assert.Throws<ToolExecutionException>(() =>
            tools.WriteFile(_tempDir, "stale-write.txt", "stale overwrite attempt", sessionId: "sess-stale-write"));

        Assert.Equal(ToolErrorCode.STALE_FILE_MTIME, ex.ErrorCode);
        Assert.Equal(externalContent, File.ReadAllText(fullPath, Encoding.UTF8));
    }

    [Fact]
    public async Task WorkspaceFileTools_WriteFile_And_EditorService_SaveFile_ConcurrentWrites_SerializeWithoutTearing()
    {
        var sharedLockRegistry = new FileMutationLockRegistry();
        var tools = new WorkspaceFileTools(lockRegistry: sharedLockRegistry);
        var editor = new EditorService(tools, sharedLockRegistry);
        var fullPath = Path.Combine(_tempDir, "concurrent-shared.txt");
        File.WriteAllText(fullPath, "seed\n", new UTF8Encoding(false));

        const int workersPerWriter = 6;
        const int iterationsPerWorker = 10;
        var validPayloads = new HashSet<string>(StringComparer.Ordinal);
        var tasks = new List<Task>(workersPerWriter * 2);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        for (var w = 0; w < workersPerWriter; w++)
        {
            var workerId = w;
            var toolPayloads = new List<string>(iterationsPerWorker);
            var editorPayloads = new List<string>(iterationsPerWorker);
            for (var i = 0; i < iterationsPerWorker; i++)
            {
                var toolBody = string.Join('\n', Enumerable.Range(1, 32).Select(line => $"TOOL_W{workerId:D2}_I{i:D2}_L{line:D2}"));
                var toolPayload = $"TOOL_START_W{workerId:D2}_I{i:D2}\n{toolBody}\nTOOL_END_W{workerId:D2}_I{i:D2}";
                toolPayloads.Add(toolPayload);
                validPayloads.Add(toolPayload);

                var editorBody = string.Join('\n', Enumerable.Range(1, 32).Select(line => $"EDITOR_W{workerId:D2}_I{i:D2}_L{line:D2}"));
                var editorPayload = $"EDITOR_START_W{workerId:D2}_I{i:D2}\n{editorBody}\nEDITOR_END_W{workerId:D2}_I{i:D2}";
                editorPayloads.Add(editorPayload);
                validPayloads.Add(editorPayload);
            }

            tasks.Add(Task.Run(async () =>
            {
                await startGate.Task.ConfigureAwait(false);
                foreach (var payload in toolPayloads)
                {
                    var res = tools.WriteFile(_tempDir, "concurrent-shared.txt", payload);
                    Assert.True(res.Saved);
                }
            }));

            tasks.Add(Task.Run(async () =>
            {
                await startGate.Task.ConfigureAwait(false);
                foreach (var payload in editorPayloads)
                {
                    var res = editor.SaveFile(_tempDir, "concurrent-shared.txt", payload, encoding: "utf-8", hasBom: false, eol: "\n");
                    Assert.True(res.Saved);
                }
            }));
        }

        startGate.SetResult();
        await Task.WhenAll(tasks);

        var finalContent = File.ReadAllText(fullPath, Encoding.UTF8);
        Assert.Contains(finalContent, validPayloads);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
    }

    [Fact]
    public async Task AgentLoop_EmptyWorkspaceRoot_OfficeWrite_FailsWithPermissionErrorInsteadOfArgumentNull()
    {
        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-empty-ws-office", new AuthUserDto("u1", "a@b.com", "Alice", "personal", "org1")));

        var db = new AppDatabase(Path.Combine(_tempDir, "agent-office.db"));
        var sess = db.CreateSession("Empty WS Office Test", "glm-5.3-high");

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":200,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""", Encoding.UTF8, "application/json")
                };
            }

            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                var body = await req.Content!.ReadAsStringAsync();
                if (!body.Contains("\"tool_call_id\":\"c_office_write_nullws\"", StringComparison.Ordinal))
                {
                    var sse = BuildToolCallSse("c_office_write_nullws", "office_write", """{"path":"out.docx","blocks":[{"type":"heading","text":"No Workspace"}]}""");
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"Office denied safely.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, store);
        var loop = new AgentLoop(
            api,
            db,
            new WorkspaceFileTools(db),
            new RgSearchTool(),
            new CommandTool(),
            new PermissionGuard(),
            new OfficeEngine(),
            spillManager: new ToolOutputSpillManager(Path.Combine(_tempDir, "spill-empty-ws-office")),
            ruleLoader: new WorkspaceRuleLoader(Path.Combine(_tempDir, "user-rules")),
            permissionPolicy: new PermissionPolicyEngine(new PermissionPolicyEngineOptions
            {
                WorkspaceRoot = null,
                UserGlobalPolicyPath = Path.Combine(_tempDir, "user-permissions.json")
            }));

        var res = await loop.ExecuteAsync(
            sess.Id,
            "turn_empty_ws_office",
            "ast_empty_ws_office",
            "glm-5.3-high",
            [new ChatCompletionMessage("user", "Try office_write without workspace")],
            workspaceRoot: null!,
            PermissionModes.AutoExecute,
            (_, _) => { },
            CancellationToken.None);

        Assert.Contains("Office denied safely.", res.FinalContent);
        var traces = db.GetToolTraces(sess.Id);
        Assert.Contains(traces, t =>
            t.ToolName == "office_write" &&
            t.Status == "denied" &&
            (t.ResultJson ?? string.Empty).Contains("No active workspace", StringComparison.OrdinalIgnoreCase));
        Assert.False(File.Exists(Path.Combine(_tempDir, "out.docx")));
    }

    private static string BuildToolCallSse(string toolCallId, string toolName, string argsJson)
    {
        var payload = JsonSerializer.Serialize(new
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
                                id = toolCallId,
                                type = "function",
                                function = new
                                {
                                    name = toolName,
                                    arguments = argsJson
                                }
                            }
                        }
                    },
                    finish_reason = "tool_calls"
                }
            }
        });
        return $"data: {payload}\n\ndata: [DONE]\n\n";
    }
}
