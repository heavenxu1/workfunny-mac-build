using System.Diagnostics;
using System.Text;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Tools;
using Xunit.Abstractions;

namespace WorkFunny.Engine.Tests;

public sealed class DiffAndHotPathTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"wf_diff_hotpath_{Guid.NewGuid():N}");

    static DiffAndHotPathTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private readonly ITestOutputHelper _output = output;
    private string? _wsDirLazy;
    private string WorkspaceDir => _wsDirLazy ??= Directory.CreateDirectory(Path.Combine(_tempRoot, "workspace")).FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(_tempRoot))
                {
                    Directory.Delete(_tempRoot, recursive: true);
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

    // --- 1. UnifiedDiff Linear Myers + Boundary Shifting + Timeout & 20MB Guards ---

    [Fact]
    public void UnifiedDiff_ProducesSemanticallyEquivalentHunks_AndAlignsBlockBoundaries()
    {
        // Identical content (including CRLF vs LF) produces empty diff
        Assert.Equal(string.Empty, UnifiedDiff.Generate("a.cs", "line1\r\nline2", "line1\nline2"));

        // Multi-hunk scattered edit reconstruction check
        var oldLines = Enumerable.Range(1, 60).Select(i => $"line_{i:D2} = {i};").ToList();
        var newLines = new List<string>(oldLines)
        {
            [4] = "line_05 = 500; // modified",
            [45] = "line_46 = 4600; // modified"
        };
        newLines.Insert(25, "inserted_between_25_and_26();");
        newLines.RemoveAt(55);

        var oldText = string.Join('\n', oldLines);
        var newText = string.Join('\n', newLines);

        var diff = UnifiedDiff.Generate("src/sample.cs", oldText, newText);
        Assert.NotEmpty(diff);
        Assert.Contains("--- a/src/sample.cs", diff);
        Assert.Contains("+++ b/src/sample.cs", diff);

        var reconstructed = ApplyUnifiedDiff(oldText, diff);
        Assert.Equal(newText, reconstructed);

        // Boundary shifting: inserting a new method should align cleanly at blank-line / brace boundary
        var codeOld = string.Join('\n', [
            "void Foo()",
            "{",
            "    Work();",
            "}",
            "",
            "void Bar()",
            "{",
            "    Done();",
            "}"
        ]);
        var codeNew = string.Join('\n', [
            "void Foo()",
            "{",
            "    Work();",
            "}",
            "",
            "void Baz()",
            "{",
            "    Middle();",
            "}",
            "",
            "void Bar()",
            "{",
            "    Done();",
            "}"
        ]);

        var shiftedDiff = UnifiedDiff.Generate("Methods.cs", codeOld, codeNew);
        Assert.Equal(codeNew, ApplyUnifiedDiff(codeOld, shiftedDiff));
        // Must not split inside Foo()'s closing brace (should keep "void Baz()" cleanly grouped)
        Assert.Contains("+void Baz()", shiftedDiff);
        Assert.DoesNotContain("-}", shiftedDiff);
    }

    [Fact]
    public void UnifiedDiff_10kLinesSparseEdits_MeetsLatencyAndAllocationBudget()
    {
        var oldLines = new string[10_000];
        for (var i = 0; i < oldLines.Length; i++)
        {
            oldLines[i] = $"public static int ComputeStep_{i:D5}(int input) => input + {i}; // line payload padding";
        }

        var newLines = (string[])oldLines.Clone();
        // Scattered edits across the 10k-line file so prefix/suffix trim still leaves ~9,900 lines
        newLines[10] = "public static int ComputeStep_00010(int input) => input * 2; // edited near start";
        newLines[2500] = "// inserted comment 1";
        newLines[5000] = "public static int ComputeStep_05000(int input) => input - 1; // edited middle";
        newLines[7500] = "public static int ComputeStep_07500(int input) => input + 999; // edited 3/4";
        newLines[9985] = "public static int ComputeStep_09985(int input) => input + 42; // edited near end";

        var oldText = string.Join('\n', oldLines);
        var newText = string.Join('\n', newLines);

        // Warm up JIT (5 passes so Debug tiered compilation promotes to Tier-1) and ArrayPool buckets
        for (var w = 0; w < 5; w++)
        {
            _ = UnifiedDiff.GenerateResult("Warmup.cs", oldText, newText);
        }

        const int sampleCount = 3;
        var minElapsedMs = double.MaxValue;
        var maxElapsedMs = 0.0;
        long lastAllocBytes = 0;

        for (var s = 0; s < sampleCount; s++)
        {
            var allocBefore = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            var result = UnifiedDiff.GenerateResult("LargeFile.cs", oldText, newText);
            sw.Stop();
            var allocBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

            Assert.False(result.TimedOut);
            Assert.False(result.IsLargeFallback);
            Assert.Equal(newText, ApplyUnifiedDiff(oldText, result.Diff));
            Assert.True(allocBytes < 4L * 1024 * 1024, $"10k-line diff sample {s + 1} allocated {allocBytes} bytes (budget < 4MB).");

            var elapsedMs = sw.Elapsed.TotalMilliseconds;
            if (elapsedMs < minElapsedMs) minElapsedMs = elapsedMs;
            if (elapsedMs > maxElapsedMs) maxElapsedMs = elapsedMs;
            lastAllocBytes = allocBytes;
        }

        _output.WriteLine($"10k-line Myers diff (3 samples): min={minElapsedMs:F2} ms, max={maxElapsedMs:F2} ms, allocated={lastAllocBytes:N0} bytes ({lastAllocBytes / 1024.0:F1} KB)");
        Assert.True(minElapsedMs < 40, $"10k-line diff min elapsed {minElapsedMs:F2}ms (max {maxElapsedMs:F2}ms, budget < 40ms).");
    }

    [Fact]
    public void UnifiedDiff_Negative_TimeoutAnd20MbLargeFallback_NeverOomAndEmitValidHeaders()
    {
        // 1. Deterministic timeout fallback via TimeSpan.Zero and tiny TimeSpan on scrambled diff
        var aLines = Enumerable.Range(0, 1500).Select(i => $"alpha_{i:D4}");
        var bLines = Enumerable.Range(0, 1500).Reverse().Select(i => $"beta_{i:D4}");
        var aText = string.Join('\n', aLines);
        var bText = string.Join('\n', bLines);

        var zeroTimeoutRes = UnifiedDiff.GenerateResult("timeout_zero.txt", aText, bText, TimeSpan.Zero);
        Assert.True(zeroTimeoutRes.TimedOut);
        Assert.False(zeroTimeoutRes.IsLargeFallback);
        Assert.Contains("--- a/timeout_zero.txt", zeroTimeoutRes.Diff);
        Assert.Contains("+++ b/timeout_zero.txt", zeroTimeoutRes.Diff);
        Assert.Contains("@@ ", zeroTimeoutRes.Diff);

        var tinyTimeoutRes = UnifiedDiff.GenerateResult("timeout_tiny.txt", aText, bText, TimeSpan.FromTicks(1));
        Assert.True(tinyTimeoutRes.TimedOut);
        Assert.False(tinyTimeoutRes.IsLargeFallback);
        Assert.Contains("@@ ", tinyTimeoutRes.Diff);

        // 2. Giant 20MB input guard -> safe coarse summary hunk, no OutOfMemoryException
        var sb20Mb = new StringBuilder(20_000_000);
        const string lineChunk = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\n";
        while (sb20Mb.Length < 10_000_000)
        {
            sb20Mb.Append(lineChunk);
        }
        var tenMbOld = sb20Mb.ToString();
        var tenMbNew = "HEADER_CHANGED\n" + tenMbOld;

        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var largeRes = UnifiedDiff.GenerateResult("giant_20mb.log", tenMbOld, tenMbNew);
        var allocBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

        Assert.True(largeRes.IsLargeFallback);
        Assert.False(largeRes.TimedOut);
        Assert.Contains("--- a/giant_20mb.log", largeRes.Diff);
        Assert.Contains("+++ b/giant_20mb.log", largeRes.Diff);
        Assert.Contains("large file diff omitted", largeRes.Diff);
        Assert.True(largeRes.Diff.Length < 1024);
        Assert.True(allocBytes < 1024 * 1024, $"Large fallback allocated unexpected {allocBytes} bytes.");
    }

    // --- 2. WorkspaceWatcherService IgnoredSegments & Overflow ---

    [Fact]
    public void WorkspaceWatcherService_IgnoresExtendedSegments_AndEmitsOverflowOnError()
    {
        Assert.True(WorkspaceWatcherService.IsIgnoredRelativePath(".workfunny/state.db"));
        Assert.True(WorkspaceWatcherService.IsIgnoredRelativePath("crate/target/debug/main.exe"));
        Assert.True(WorkspaceWatcherService.IsIgnoredRelativePath(".venv/Lib/site-packages/mod.py"));
        Assert.True(WorkspaceWatcherService.IsIgnoredRelativePath("pkg/__pycache__/mod.cpython-312.pyc"));
        Assert.True(WorkspaceWatcherService.IsIgnoredRelativePath(".git/index"));
        Assert.True(WorkspaceWatcherService.IsIgnoredRelativePath("node_modules/pkg/index.js"));
        Assert.False(WorkspaceWatcherService.IsIgnoredRelativePath("src/Program.cs"));

        using var watcher = new WorkspaceWatcherService();
        var events = new List<FsChangedEvent>();
        watcher.EventEmitted += evt =>
        {
            if (evt.Payload is FsChangedEvent fsEvt)
            {
                events.Add(fsEvt);
            }
        };

        watcher.Watch(WorkspaceDir);
        watcher.HandleWatcherError(new ErrorEventArgs(new InternalBufferOverflowException("Too many changes")));

        var overflow = Assert.Single(events);
        Assert.Equal("overflow", overflow.Kind);
        Assert.Empty(overflow.ChangedPaths);
        Assert.Equal(Path.GetFullPath(WorkspaceDir), overflow.WorkspacePath);

        // Negative: after Stop(), HandleWatcherError must NOT emit stale events or throw
        events.Clear();
        watcher.Stop();
        watcher.HandleWatcherError(new ErrorEventArgs(new InternalBufferOverflowException("After stop")));
        Assert.Empty(events);

        // Negative: watching non-existent directory throws DirectoryNotFoundException
        Assert.Throws<DirectoryNotFoundException>(() => watcher.Watch(Path.Combine(_tempRoot, "missing_dir")));
    }

    // --- 3. WorkspaceFileTools.ReadFile Streaming & Encoding Fallback ---

    [Fact]
    public void WorkspaceFileTools_ReadFile_StreamsPartialSliceWithoutSplittingWholeFile_AndPreservesGbkFallback()
    {
        var tools = new WorkspaceFileTools();

        // 1. 10,000-line file (~700 KB) partial slice read allocates minimal heap
        var bigPath = Path.Combine(WorkspaceDir, "big_code.cs");
        using (var writer = new StreamWriter(bigPath, append: false, new UTF8Encoding(false)))
        {
            for (var i = 1; i <= 10_000; i++)
            {
                writer.Write($"line_{i:D5}: const string payload = \"abcdefghij0123456789abcdefghij\";\r\n");
            }
        }

        // Warmup once
        _ = tools.ReadFile(WorkspaceDir, "big_code.cs", startLine: 1, lineCount: 10);

        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var sliceRes = tools.ReadFile(WorkspaceDir, "big_code.cs", startLine: 500, lineCount: 50);
        var allocBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

        Assert.Equal(500, sliceRes.StartLine);
        Assert.Equal(549, sliceRes.EndLine);
        Assert.Equal(10_001, sliceRes.TotalLines); // trailing \r\n creates final empty line 10,001 matching Split('\n')
        Assert.True(sliceRes.Truncated);
        Assert.Equal("utf-8", sliceRes.EncodingName);
        var sliceLines = sliceRes.Content.Split('\n');
        Assert.Equal(50, sliceLines.Length);
        Assert.StartsWith("line_00500:", sliceLines[0]);
        Assert.StartsWith("line_00549:", sliceLines[^1]);
        Assert.True(allocBytes < 256 * 1024, $"Streaming partial ReadFile allocated {allocBytes} bytes (expected < 256KB).");

        // 2. Late GBK bytes after requested slice still trigger GBK encoding fallback cleanly
        var gbkLatePath = Path.Combine(WorkspaceDir, "late_gbk.txt");
        var gbkText = string.Join("\r\n", Enumerable.Range(1, 200).Select(i => i < 150 ? $"ascii_{i:D3}" : $"中文第{i}行"));
        File.WriteAllBytes(gbkLatePath, Encoding.GetEncoding(936).GetBytes(gbkText));

        var gbkSlice = tools.ReadFile(WorkspaceDir, "late_gbk.txt", startLine: 148, lineCount: 5);
        Assert.Equal("gbk", gbkSlice.EncodingName);
        Assert.Contains("ascii_149", gbkSlice.Content);
        Assert.Contains("中文第150行", gbkSlice.Content);
        Assert.Equal(200, gbkSlice.TotalLines);
        Assert.True(gbkSlice.Truncated);

        // 3. Negative: reading past EOF and empty file
        var emptyPath = Path.Combine(WorkspaceDir, "empty.txt");
        File.WriteAllBytes(emptyPath, []);
        var emptyRes = tools.ReadFile(WorkspaceDir, "empty.txt", startLine: 1, lineCount: 10);
        Assert.Equal(string.Empty, emptyRes.Content);
        Assert.Equal(1, emptyRes.TotalLines);
        Assert.Equal(1, emptyRes.EndLine);
        Assert.False(emptyRes.Truncated);

        var pastEof = tools.ReadFile(WorkspaceDir, "late_gbk.txt", startLine: 999, lineCount: 10);
        Assert.Equal(string.Empty, pastEof.Content);
        Assert.Equal(998, pastEof.EndLine);
        Assert.False(pastEof.Truncated);

        Assert.Throws<FileNotFoundException>(() => tools.ReadFile(WorkspaceDir, "missing.txt"));
    }

    // --- 4. RgSearchTool.FallbackSearch Span Streaming & >90% Allocation Reduction ---

    [Fact]
    public async Task RgSearchTool_FallbackSearch_20MbTextReducesHeapAllocationByOver90Percent_AndPreservesContextAndTruncation()
    {
        var searchDir = Directory.CreateDirectory(Path.Combine(WorkspaceDir, "corpus")).FullName;
        const int fileCount = 24;
        const int linesPerFile = 14_000; // ~910 KB/file -> ~21.8 MB (> 20 MiB) total
        for (var f = 0; f < fileCount; f++)
        {
            var filePath = Path.Combine(searchDir, $"data_{f:D2}.txt");
            using var sw = new StreamWriter(filePath, append: false, new UTF8Encoding(false));
            for (var line = 1; line <= linesPerFile; line++)
            {
                if (f % 6 == 0 && line == 6000)
                {
                    sw.Write($"line_{line:D5} NEEDLE_TOKEN_MATCH file={f}\n");
                }
                else
                {
                    sw.Write($"line_{line:D5} ordinary log payload 0123456789abcdef0123456789abcdef\n");
                }
            }
        }

        // Measure total corpus size (> 20 MB)
        var totalBytes = Directory.EnumerateFiles(searchDir).Sum(p => new FileInfo(p).Length);
        Assert.True(totalBytes >= 20L * 1024 * 1024, $"Expected >= 20MiB corpus, got {totalBytes}.");

        var rg = new RgSearchTool();

        // Warmup
        _ = await rg.SearchInternalAsync(WorkspaceDir, "NEEDLE_TOKEN_MATCH", new RgSearchOptions(SubPath: "corpus"), forceFallback: true);

        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var res = await rg.SearchInternalAsync(
            WorkspaceDir,
            "NEEDLE_TOKEN_MATCH",
            new RgSearchOptions(SubPath: "corpus", ContextLines: 1, MaxMatches: 50),
            forceFallback: true);
        var allocBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

        Assert.False(res.UsedRipgrep);
        Assert.False(res.Truncated);
        // 4 matching files (0, 6, 12, 18) * (1 before + 1 match + 1 after) = 12 entries
        Assert.Equal(12, res.Matches.Count);
        Assert.Equal(4, res.Matches.Count(m => !m.IsContext));
        Assert.Equal(8, res.Matches.Count(m => m.IsContext));
        Assert.All(res.Matches.Where(m => !m.IsContext), m => Assert.Equal(6000, m.Line));

        // Baseline naive File.ReadAllBytes + DecodeText + Replace + Split('\n') allocates > 5x raw file bytes (>100MB for 20MB).
        // Streaming Span search must stay well under 10% of the raw corpus size (< 2MB for 20MB).
        var ratioPct = (allocBytes * 100.0) / totalBytes;
        _output.WriteLine($"RgSearch FallbackSearch 20MB corpus: totalBytes={totalBytes:N0}, allocated={allocBytes:N0} bytes ({ratioPct:F2}% of raw corpus; reduction vs raw>{100.0 - ratioPct:F2}%)");
        Assert.True(
            allocBytes < totalBytes / 10,
            $"FallbackSearch allocated {allocBytes} bytes for {totalBytes} bytes corpus (must be < 10% for >90% reduction).");

        // Negative: MaxMatches truncation and L0 .env exclusion
        File.WriteAllText(Path.Combine(searchDir, ".env"), "NEEDLE_TOKEN_MATCH=secret");
        var truncRes = await rg.SearchInternalAsync(
            WorkspaceDir,
            "NEEDLE_TOKEN_MATCH",
            new RgSearchOptions(SubPath: "corpus", MaxMatches: 2),
            forceFallback: true);
        Assert.True(truncRes.Truncated);
        Assert.Equal(2, truncRes.Matches.Count);
        Assert.DoesNotContain(truncRes.Matches, m => m.File.EndsWith(".env", StringComparison.OrdinalIgnoreCase));

        // Negative: empty pattern throws ArgumentException
        await Assert.ThrowsAsync<ArgumentException>(() =>
            rg.SearchInternalAsync(WorkspaceDir, "   ", new RgSearchOptions(), forceFallback: true));
    }

    // --- 5. EditorService.GetDiffPreviewAsync & user_save Marker ---

    [Fact]
    public async Task EditorService_GetDiffPreview_TracksBaselineAndUserEditsMarker_PositiveAndNegative()
    {
        var dbPath = Path.Combine(_tempRoot, "diff_preview.db");
        var db = new AppDatabase(dbPath);
        var fileTools = new WorkspaceFileTools(db);
        var locks = new FileMutationLockRegistry();
        var editor = new EditorService(fileTools, locks, db);

        var filePath = Path.Combine(WorkspaceDir, "Service.cs");
        File.WriteAllText(filePath, "class Service\n{\n    int x = 1;\n}\n", new UTF8Encoding(false));

        // 1. User saves BEFORE any Agent edit -> marker is older than subsequent Agent baseline
        var opened0 = editor.OpenFile(WorkspaceDir, "Service.cs");
        editor.SaveFile(WorkspaceDir, "Service.cs", "class Service\n{\n    int x = 2;\n}\n", expectedEtag: opened0.Etag, source: "user_save");

        // 2. Agent edits twice -> creates snap1 (baseline) and snap2
        fileTools.ReadFile(WorkspaceDir, "Service.cs", sessionId: "s1");
        var edit1 = fileTools.EditFile(WorkspaceDir, "Service.cs", "int x = 2;", "int x = 10;", sessionId: "s1");
        var edit2 = fileTools.EditFile(WorkspaceDir, "Service.cs", "int x = 10;", "int x = 20;", sessionId: "s1");
        Assert.NotNull(edit1.SnapshotId);
        Assert.NotNull(edit2.SnapshotId);

        // Diff preview without SnapshotId selects earliest active baseline (snap1: x = 2 -> current: x = 20)
        var previewBeforeUserEdit = await editor.GetDiffPreviewAsync(WorkspaceDir, new EditorDiffPreviewRequest("Service.cs"));
        Assert.Equal(edit1.SnapshotId, previewBeforeUserEdit.SnapshotId);
        Assert.Contains("int x = 2;", previewBeforeUserEdit.OriginalContent);
        Assert.Contains("int x = 20;", previewBeforeUserEdit.CurrentContent);
        Assert.Contains("-    int x = 2;", previewBeforeUserEdit.UnifiedDiff);
        Assert.Contains("+    int x = 20;", previewBeforeUserEdit.UnifiedDiff);
        Assert.False(previewBeforeUserEdit.ContainsUserEdits);
        Assert.False(previewBeforeUserEdit.Binary);
        Assert.NotNull(previewBeforeUserEdit.BaselineCreatedAtUtc);
        Assert.NotNull(previewBeforeUserEdit.LastUserSaveAtUtc);
        Assert.True(previewBeforeUserEdit.LastUserSaveAtUtc < previewBeforeUserEdit.BaselineCreatedAtUtc);

        // 3. Now user saves manually AFTER baseline -> ContainsUserEdits MUST flip to true!
        var openedAfterAgent = editor.OpenFile(WorkspaceDir, "Service.cs");
        editor.SaveFile(
            WorkspaceDir,
            "Service.cs",
            "class Service\n{\n    int x = 99;\n}\n",
            expectedEtag: openedAfterAgent.Etag,
            source: "user_save");

        var previewAfterUserEdit = await editor.GetDiffPreviewAsync(WorkspaceDir, new EditorDiffPreviewRequest(filePath));
        Assert.Equal(edit1.SnapshotId, previewAfterUserEdit.SnapshotId);
        Assert.True(previewAfterUserEdit.ContainsUserEdits);
        Assert.NotNull(previewAfterUserEdit.LastUserSaveAtUtc);
        Assert.True(previewAfterUserEdit.LastUserSaveAtUtc > previewAfterUserEdit.BaselineCreatedAtUtc);
        Assert.Contains("int x = 99;", previewAfterUserEdit.CurrentContent);
        Assert.Contains("+    int x = 99;", previewAfterUserEdit.UnifiedDiff);

        // Explicit SnapshotId (snap2) also detects user_save after snap2
        var previewSnap2 = await editor.GetDiffPreviewAsync(WorkspaceDir, new EditorDiffPreviewRequest("Service.cs", edit2.SnapshotId));
        Assert.Equal(edit2.SnapshotId, previewSnap2.SnapshotId);
        Assert.Contains("int x = 10;", previewSnap2.OriginalContent);
        Assert.True(previewSnap2.ContainsUserEdits);

        // 4. Negative cases:
        // 4a. File with no snapshot -> empty diff, ContainsUserEdits == false
        var cleanPath = Path.Combine(WorkspaceDir, "Clean.cs");
        File.WriteAllText(cleanPath, "class Clean {}\n", new UTF8Encoding(false));
        var cleanPreview = await editor.GetDiffPreviewAsync(WorkspaceDir, new EditorDiffPreviewRequest("Clean.cs"));
        Assert.Equal(string.Empty, cleanPreview.SnapshotId);
        Assert.Equal(string.Empty, cleanPreview.UnifiedDiff);
        Assert.False(cleanPreview.ContainsUserEdits);
        Assert.False(cleanPreview.Binary);

        // 4b. Binary file -> Binary == true, empty diff
        var binPath = Path.Combine(WorkspaceDir, "data.bin");
        File.WriteAllBytes(binPath, [0x01, 0x00, 0x02, 0x03]);
        var binPreview = await editor.GetDiffPreviewAsync(WorkspaceDir, new EditorDiffPreviewRequest("data.bin"));
        Assert.True(binPreview.Binary);
        Assert.Equal("binary", binPreview.EncodingName);
        Assert.Equal(string.Empty, binPreview.UnifiedDiff);

        // 4c. Unknown SnapshotId -> KeyNotFoundException
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            editor.GetDiffPreviewAsync(WorkspaceDir, new EditorDiffPreviewRequest("Service.cs", "snap_does_not_exist")));

        // 4d. Office file -> OFFICE_FILE_UNSUPPORTED
        var docxPath = Path.Combine(WorkspaceDir, "doc.docx");
        File.WriteAllBytes(docxPath, [0x50, 0x4B, 0x03, 0x04]);
        var officeEx = await Assert.ThrowsAsync<RpcCodedException>(() =>
            editor.GetDiffPreviewAsync(WorkspaceDir, new EditorDiffPreviewRequest("doc.docx")));
        Assert.Equal("OFFICE_FILE_UNSUPPORTED", officeEx.ErrorCode);
    }

    [Fact]
    public async Task EditorService_GetDiffPreview_SecurityBoundaries_RejectsMismatchTraversalJunctionL0AndOver5Mb_AndAllowsReadGrantToken()
    {
        var dbPath = Path.Combine(_tempRoot, "diff_security.db");
        var db = new AppDatabase(dbPath);
        var pathResolver = new SafePathResolver(SafePathResolverOptions.CreateDefault());
        var fileTools = new WorkspaceFileTools(db, pathResolver);
        var grantTokens = new FileGrantTokenService(pathResolver);
        var editor = new EditorService(fileTools, new FileMutationLockRegistry(), db, grantTokens);

        var otherWs = Directory.CreateDirectory(Path.Combine(_tempRoot, "other_workspace")).FullName;
        var outsideDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "outside")).FullName;

        var fileA = Path.Combine(WorkspaceDir, "A.cs");
        var fileB = Path.Combine(WorkspaceDir, "B.cs");
        var otherWsFile = Path.Combine(otherWs, "Other.cs");
        var outsideFile = Path.Combine(outsideDir, "outside.txt");
        var envFile = Path.Combine(WorkspaceDir, ".env");

        File.WriteAllText(fileA, "class A { int v = 1; }\n", new UTF8Encoding(false));
        File.WriteAllText(fileB, "class B { int v = 1; }\n", new UTF8Encoding(false));
        File.WriteAllText(otherWsFile, "class Other {}\n", new UTF8Encoding(false));
        File.WriteAllText(outsideFile, "external_v1\n", new UTF8Encoding(false));
        File.WriteAllText(envFile, "API_KEY=secret\n", new UTF8Encoding(false));

        var snapA = db.SaveFileSnapshot(WorkspaceDir, fileA, "A.cs", "edit_file", true, Encoding.UTF8.GetBytes("class A { int v = 0; }\n"));
        var snapOtherWs = db.SaveFileSnapshot(otherWs, fileB, "B.cs", "edit_file", true, Encoding.UTF8.GetBytes("class B { int v = 0; }\n"));

        // 1. Cross-file SnapshotId mismatch rejected
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            editor.GetDiffPreviewAsync(WorkspaceDir, new EditorDiffPreviewRequest("B.cs", snapA)));

        // 2. Cross-workspace SnapshotId mismatch rejected (even if FilePath matches)
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            editor.GetDiffPreviewAsync(WorkspaceDir, new EditorDiffPreviewRequest("B.cs", snapOtherWs)));

        // 3. Relative traversal ../outside.txt rejected
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            editor.GetDiffPreviewAsync(WorkspaceDir, new EditorDiffPreviewRequest("../outside/outside.txt")));

        // 4. Symlink / NTFS junction inside workspace pointing outside workspace rejected
        var junctionPath = Path.Combine(WorkspaceDir, "linked_outside");
        CreateDirectoryLinkOrJunction(junctionPath, outsideDir);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            editor.GetDiffPreviewAsync(WorkspaceDir, new EditorDiffPreviewRequest("linked_outside/outside.txt")));

        // 5. L0 forbidden file (.env) rejected
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            editor.GetDiffPreviewAsync(WorkspaceDir, new EditorDiffPreviewRequest(".env")));

        // 6. Overload without workspaceRoot and without grantToken rejected (no self-fabricated root bypass)
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            editor.GetDiffPreviewAsync(new EditorDiffPreviewRequest(fileA)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            editor.GetDiffPreviewAsync(new EditorDiffPreviewRequest(outsideFile)));

        // 7. External file with valid read_only GrantToken & matching connectionId succeeds,
        //    while wrong connectionId or invalid token fails
        var readGrant = grantTokens.IssueToken(outsideFile, FileGrantTokenService.AccessReadOnly, "conn-diff");
        var grantedPreview = await editor.GetDiffPreviewAsync(
            workspaceRoot: null,
            new EditorDiffPreviewRequest(outsideFile, GrantToken: readGrant.Token),
            connectionId: "conn-diff");
        Assert.Contains("external_v1", grantedPreview.CurrentContent);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            editor.GetDiffPreviewAsync(
                workspaceRoot: null,
                new EditorDiffPreviewRequest(outsideFile, GrantToken: readGrant.Token),
                connectionId: "conn-wrong"));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            editor.GetDiffPreviewAsync(
                workspaceRoot: null,
                new EditorDiffPreviewRequest(outsideFile, GrantToken: "bogus_token"),
                connectionId: "conn-diff"));

        // 8. Current file > 5MB throws RpcCodedException("FILE_TOO_LARGE")
        var hugeFile = Path.Combine(WorkspaceDir, "huge.txt");
        using (var fs = File.Create(hugeFile))
        {
            fs.SetLength(EditorService.MaxFileBytes + 1);
        }

        var largeEx = await Assert.ThrowsAsync<RpcCodedException>(() =>
            editor.GetDiffPreviewAsync(WorkspaceDir, new EditorDiffPreviewRequest("huge.txt")));
        Assert.Equal("FILE_TOO_LARGE", largeEx.ErrorCode);
    }

    private static void CreateDirectoryLinkOrJunction(string linkPath, string targetPath)
    {
        if (OperatingSystem.IsWindows())
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi)!;
            proc.WaitForExit();
            if (proc.ExitCode == 0 && Directory.Exists(linkPath))
            {
                return;
            }
        }

        Directory.CreateSymbolicLink(linkPath, targetPath);
    }

    // --- Helper: parses UnifiedDiff hunks and applies them to oldText to verify semantic equivalence ---

    private static string ApplyUnifiedDiff(string oldText, string unifiedDiff)
    {
        if (string.IsNullOrEmpty(unifiedDiff))
        {
            return oldText;
        }

        var oldLines = oldText.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var diffLines = unifiedDiff.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

        var result = new List<string>();
        var oldCursor = 0; // 0-based index into oldLines
        var i = 0;

        while (i < diffLines.Length && (diffLines[i].StartsWith("--- ") || diffLines[i].StartsWith("+++ ")))
        {
            i++;
        }

        while (i < diffLines.Length)
        {
            var header = diffLines[i++];
            if (!header.StartsWith("@@ -", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Unexpected diff header line: '{header}'");
            }

            // Parse @@ -oldStart,oldCount +newStart,newCount @@
            var spaceIdx = header.IndexOf(' ', 4);
            var oldPart = header[4..spaceIdx];
            var commaIdx = oldPart.IndexOf(',');
            var oldStart = int.Parse(commaIdx >= 0 ? oldPart[..commaIdx] : oldPart);
            var targetOldIndex = Math.Max(0, oldStart - 1);

            while (oldCursor < targetOldIndex)
            {
                result.Add(oldLines[oldCursor++]);
            }

            while (i < diffLines.Length && !diffLines[i].StartsWith("@@ -", StringComparison.Ordinal))
            {
                var line = diffLines[i++];
                if (line.Length == 0)
                {
                    continue;
                }

                var kind = line[0];
                var body = line[1..];
                switch (kind)
                {
                    case ' ':
                        Assert.Equal(oldLines[oldCursor], body);
                        result.Add(oldLines[oldCursor++]);
                        break;
                    case '-':
                        Assert.Equal(oldLines[oldCursor], body);
                        oldCursor++;
                        break;
                    case '+':
                        result.Add(body);
                        break;
                    default:
                        throw new InvalidOperationException($"Unexpected diff op '{kind}' in line '{line}'");
                }
            }
        }

        while (oldCursor < oldLines.Length)
        {
            result.Add(oldLines[oldCursor++]);
        }

        return string.Join('\n', result);
    }

    [Fact]
    public async Task RgSearchTool_FallbackSearch_HandlesUtf8MultiByteAcross16KbChunkBoundary_AndGbkFallback()
    {
        var dir = Directory.CreateDirectory(Path.Combine(WorkspaceDir, "encoding_edge")).FullName;

        // Place a 3-byte UTF-8 character ('中' = E4 B8 AD) right across the 16384-byte chunk boundary
        var prefix = new string('a', 16383);
        var utf8File = Path.Combine(dir, "split_utf8.txt");
        await File.WriteAllTextAsync(utf8File, prefix + "中文NEEDLE_UTF8\n", new UTF8Encoding(false));

        // GBK (CP936) file without BOM so strict UTF-8 throws DecoderFallbackException and falls back cleanly
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var gbk = Encoding.GetEncoding(936);
        var gbkFile = Path.Combine(dir, "gbk_sample.txt");
        await File.WriteAllBytesAsync(gbkFile, gbk.GetBytes("第一行\n中文NEEDLE_GBK\n"));

        var rg = new RgSearchTool();
        var utf8Res = await rg.SearchInternalAsync(WorkspaceDir, "中文NEEDLE_UTF8", new RgSearchOptions(SubPath: "encoding_edge"), forceFallback: true);
        var m1 = Assert.Single(utf8Res.Matches);
        Assert.Equal(1, m1.Line);
        Assert.Contains("中文NEEDLE_UTF8", m1.Text);

        var gbkRes = await rg.SearchInternalAsync(WorkspaceDir, "中文NEEDLE_GBK", new RgSearchOptions(SubPath: "encoding_edge"), forceFallback: true);
        var m2 = Assert.Single(gbkRes.Matches);
        Assert.Equal(2, m2.Line);
        Assert.Equal("中文NEEDLE_GBK", m2.Text);
    }
}
