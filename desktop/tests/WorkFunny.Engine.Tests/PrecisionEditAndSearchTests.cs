using System.Text;
using Microsoft.Data.Sqlite;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Tests;

public sealed class PrecisionEditAndSearchTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_precision_test_{Guid.NewGuid():N}");

    public PrecisionEditAndSearchTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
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
    public void EditFile_PreservesCrlfAndLfLineEndings_AndGbkUtf8BomUtf16Encodings()
    {
        var tools = new WorkspaceFileTools();

        // 1. CRLF + GBK
        var gbk = Encoding.GetEncoding(936);
        var gbkPath = Path.Combine(_tempDir, "legacy_gbk.txt");
        File.WriteAllBytes(gbkPath, gbk.GetBytes("第一行\r\n第二行目标\r\n第三行\r\n"));

        var gbkEdit = tools.EditFile(_tempDir, "legacy_gbk.txt", "第二行目标", "第二行已修改");
        Assert.True(gbkEdit.Saved);

        var gbkBytes = File.ReadAllBytes(gbkPath);
        var (gbkText, gbkEnc) = WorkspaceFileTools.DecodeText(gbkBytes);
        Assert.Equal("gbk", gbkEnc);
        Assert.Equal("第一行\r\n第二行已修改\r\n第三行\r\n", gbkText);
        Assert.Equal("\r\n", WorkspaceFileTools.DetectLineEnding(gbkText));

        // 2. LF + UTF-8 without BOM
        var lfPath = Path.Combine(_tempDir, "unix_utf8.txt");
        File.WriteAllBytes(lfPath, new UTF8Encoding(false).GetBytes("alpha\nbeta\ngamma\n"));
        tools.EditFile(_tempDir, "unix_utf8.txt", "beta", "beta_updated");
        var lfBytes = File.ReadAllBytes(lfPath);
        var (lfText, lfEnc) = WorkspaceFileTools.DecodeText(lfBytes);
        Assert.Equal("utf-8", lfEnc);
        Assert.Equal("alpha\nbeta_updated\ngamma\n", lfText);
        Assert.DoesNotContain("\r\n", lfText);

        // 3. CRLF + UTF-8 with BOM
        var bomPath = Path.Combine(_tempDir, "bom.txt");
        var utf8Bom = new UTF8Encoding(true);
        File.WriteAllBytes(bomPath, utf8Bom.GetPreamble().Concat(utf8Bom.GetBytes("one\r\ntwo\r\nthree\r\n")).ToArray());
        tools.EditFile(_tempDir, "bom.txt", "two", "two_bom");
        var bomBytes = File.ReadAllBytes(bomPath);
        Assert.Equal(0xEF, bomBytes[0]);
        Assert.Equal(0xBB, bomBytes[1]);
        Assert.Equal(0xBF, bomBytes[2]);
        var (bomText, bomEnc) = WorkspaceFileTools.DecodeText(bomBytes);
        Assert.Equal("utf-8-bom", bomEnc);
        Assert.Equal("one\r\ntwo_bom\r\nthree\r\n", bomText);

        // 4. UTF-16LE + CRLF
        var u16Path = Path.Combine(_tempDir, "u16le.txt");
        var u16 = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
        File.WriteAllBytes(u16Path, u16.GetPreamble().Concat(u16.GetBytes("head\r\nbody\r\ntail\r\n")).ToArray());
        tools.EditFile(_tempDir, "u16le.txt", "body", "body_u16");
        var u16Bytes = File.ReadAllBytes(u16Path);
        Assert.Equal(0xFF, u16Bytes[0]);
        Assert.Equal(0xFE, u16Bytes[1]);
        var (u16Text, u16Enc) = WorkspaceFileTools.DecodeText(u16Bytes);
        Assert.Equal("utf-16le", u16Enc);
        Assert.Equal("head\r\nbody_u16\r\ntail\r\n", u16Text);
    }

    [Fact]
    public void EditFile_DuplicateMatches_ThrowsTargetNotUniqueWithAllLineNumbers_AndReplaceAllUpdatesAll()
    {
        var tools = new WorkspaceFileTools();
        var filePath = Path.Combine(_tempDir, "dup.cs");
        var original = string.Join('\n',
            "line 1",
            "var target = 1;",
            "line 3",
            "line 4",
            "var target = 1;",
            "line 6",
            "var target = 1;");
        File.WriteAllText(filePath, original, new UTF8Encoding(false));

        var ex = Assert.Throws<ToolExecutionException>(() =>
            tools.EditFile(_tempDir, "dup.cs", "var target = 1;", "var target = 2;", replaceAll: false));

        Assert.Equal(ToolErrorCode.TARGET_NOT_UNIQUE, ex.ErrorCode);
        Assert.True(ex.Retryable);
        var envelope = ex.ToEnvelopeText();
        Assert.Contains("2", envelope);
        Assert.Contains("5", envelope);
        Assert.Contains("7", envelope);
        Assert.Equal(original, File.ReadAllText(filePath));

        var replaced = tools.EditFile(_tempDir, "dup.cs", "var target = 1;", "var target = 2;", replaceAll: true);
        Assert.True(replaced.Saved);
        var updated = File.ReadAllText(filePath);
        Assert.DoesNotContain("var target = 1;", updated);
        Assert.Equal(3, updated.Split("var target = 2;").Length - 1);
    }

    [Fact]
    public void EditFile_TargetNotFound_ThrowsWithFuzzyContextClues()
    {
        var tools = new WorkspaceFileTools();
        var filePath = Path.Combine(_tempDir, "service.cs");
        File.WriteAllText(filePath, string.Join('\n',
            "public class DemoService",
            "{",
            "    public int ComputeTotal(int price, int count)",
            "    {",
            "        return price * count;",
            "    }",
            "}"), new UTF8Encoding(false));

        var ex = Assert.Throws<ToolExecutionException>(() =>
            tools.EditFile(
                _tempDir,
                "service.cs",
                "public int ComputeTotal(int price, int counts)\n{\nreturn price * count;\n}",
                "public int ComputeTotal(int price, int count)\n{\nreturn price * count;\n}"));

        Assert.Equal(ToolErrorCode.TARGET_NOT_FOUND, ex.ErrorCode);
        Assert.True(ex.Retryable);
        Assert.NotNull(ex.Diagnostics);
        Assert.Contains("ComputeTotal", ex.Diagnostics);
        Assert.Contains("3", ex.Diagnostics);
    }

    [Fact]
    public void EditFile_SessionReadBeforeEditAndMtimeGuard_EnforcesReadAndFreshness()
    {
        var tools = new WorkspaceFileTools();
        var filePath = Path.Combine(_tempDir, "guarded.cs");
        File.WriteAllText(filePath, "int x = 1;\nint y = 2;\n", new UTF8Encoding(false));

        // Editing in session s1 before reading fails
        var unreadEx = Assert.Throws<ToolExecutionException>(() =>
            tools.EditFile(_tempDir, "guarded.cs", "int x = 1;", "int x = 10;", sessionId: "s1"));
        Assert.Equal(ToolErrorCode.READ_BEFORE_EDIT_REQUIRED, unreadEx.ErrorCode);

        // Read in s1
        tools.ReadFile(_tempDir, "guarded.cs", sessionId: "s1");

        // Session s2 still cannot edit without reading in s2
        var otherSessionEx = Assert.Throws<ToolExecutionException>(() =>
            tools.EditFile(_tempDir, "guarded.cs", "int x = 1;", "int x = 10;", sessionId: "s2"));
        Assert.Equal(ToolErrorCode.READ_BEFORE_EDIT_REQUIRED, otherSessionEx.ErrorCode);

        // Consecutive edits in s1 succeed because mtime tracker is updated after each edit
        tools.EditFile(_tempDir, "guarded.cs", "int x = 1;", "int x = 10;", sessionId: "s1");
        tools.EditFile(_tempDir, "guarded.cs", "int y = 2;", "int y = 20;", sessionId: "s1");
        Assert.Equal("int x = 10;\nint y = 20;\n", File.ReadAllText(filePath));

        // Simulate external modification after last read/edit
        File.WriteAllText(filePath, "int x = 999;\nint y = 20;\n", new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(filePath, DateTime.UtcNow.AddSeconds(5));

        var staleEx = Assert.Throws<ToolExecutionException>(() =>
            tools.EditFile(_tempDir, "guarded.cs", "int y = 20;", "int y = 30;", sessionId: "s1"));
        Assert.Equal(ToolErrorCode.STALE_FILE_MTIME, staleEx.ErrorCode);

        // Re-reading refreshes mtime and allows editing again
        tools.ReadFile(_tempDir, "guarded.cs", sessionId: "s1");
        tools.EditFile(_tempDir, "guarded.cs", "int y = 20;", "int y = 30;", sessionId: "s1");
        Assert.Equal("int x = 999;\nint y = 30;\n", File.ReadAllText(filePath));
    }

    [Fact]
    public void MultiEditFile_RollsBackAtomicallyOnSecondHunkFailure_AndCommitsSingleSnapshotOnSuccess()
    {
        var dbPath = Path.Combine(_tempDir, "snapshots.db");
        var db = new AppDatabase(dbPath);
        var tools = new WorkspaceFileTools(db);
        var gbk = Encoding.GetEncoding(936);
        var filePath = Path.Combine(_tempDir, "atomic.txt");
        var initialBytes = gbk.GetBytes("第一段\r\n第二段\r\n第三段\r\n");
        File.WriteAllBytes(filePath, initialBytes);
        var initialMtime = File.GetLastWriteTimeUtc(filePath);

        // Read before edit in session s1
        tools.ReadFile(_tempDir, "atomic.txt", sessionId: "s1");

        // Second hunk fails -> entire transaction must abort without touching disk or DB snapshots
        var ex = Assert.Throws<ToolExecutionException>(() =>
            tools.MultiEditFile(
                _tempDir,
                "atomic.txt",
                [
                    new FileEditHunk("第一段", "第一段_已改"),
                    new FileEditHunk("不存在的片段", "不会写入")
                ],
                sessionId: "s1"));

        Assert.Equal(ToolErrorCode.TARGET_NOT_FOUND, ex.ErrorCode);
        Assert.Equal(initialBytes, File.ReadAllBytes(filePath));
        Assert.Equal(initialMtime, File.GetLastWriteTimeUtc(filePath));
        Assert.Equal(0, CountSnapshots(dbPath));

        // Now valid multi-hunk edit (including sequential dependency where hunk 2 matches hunk 1's output)
        var result = tools.MultiEditFile(
            _tempDir,
            "atomic.txt",
            [
                new FileEditHunk("第一段", "第一段_v1"),
                new FileEditHunk("第一段_v1", "第一段_v2"),
                new FileEditHunk("第三段", "第三段_v2")
            ],
            sessionId: "s1");

        Assert.True(result.Saved);
        Assert.NotNull(result.SnapshotId);

        var finalBytes = File.ReadAllBytes(filePath);
        var (finalText, finalEnc) = WorkspaceFileTools.DecodeText(finalBytes);
        Assert.Equal("gbk", finalEnc);
        Assert.Equal("第一段_v2\r\n第二段\r\n第三段_v2\r\n", finalText);

        Assert.Equal(1, CountSnapshots(dbPath));
        var snap = db.GetFileSnapshot(result.SnapshotId!);
        Assert.NotNull(snap);
        Assert.Equal("multi_edit_file", snap!.ToolName);

        // UndoSnapshot restores exact original GBK/CRLF bytes
        var undo = tools.UndoSnapshot(result.SnapshotId!);
        Assert.True(undo.Restored);
        Assert.Equal(initialBytes, File.ReadAllBytes(filePath));
    }

    [Fact]
    public void FindFiles_SupportsGlobPatterns_SortsByMtimeDesc_AndReportsTruncation()
    {
        Directory.CreateDirectory(Path.Combine(_tempDir, "src", "nested"));
        Directory.CreateDirectory(Path.Combine(_tempDir, "docs"));

        var fOld = Path.Combine(_tempDir, "src", "Old.cs");
        var fMid = Path.Combine(_tempDir, "src", "nested", "Mid.cs");
        var fNew = Path.Combine(_tempDir, "RootNew.cs");
        var fTs = Path.Combine(_tempDir, "src", "app.ts");
        var fNestedTs = Path.Combine(_tempDir, "src", "nested", "deep.ts");
        var fMd = Path.Combine(_tempDir, "docs", "readme.md");

        File.WriteAllText(fOld, "// old");
        File.WriteAllText(fMid, "// mid");
        File.WriteAllText(fNew, "// new");
        File.WriteAllText(fTs, "// ts");
        File.WriteAllText(fNestedTs, "// deep ts");
        File.WriteAllText(fMd, "# docs");

        var baseTime = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(fOld, baseTime.AddMinutes(1));
        File.SetLastWriteTimeUtc(fMid, baseTime.AddMinutes(2));
        File.SetLastWriteTimeUtc(fNew, baseTime.AddMinutes(3));

        var tools = new WorkspaceFileTools();

        // Glob **/*.cs sorted by mtime desc with truncation
        var csLimited = tools.FindFiles(_tempDir, "**/*.cs", maxResults: 2);
        Assert.Equal(3, csLimited.TotalMatched);
        Assert.True(csLimited.Truncated);
        Assert.Equal(new[] { "RootNew.cs", "src/nested/Mid.cs" }, csLimited.Files);

        var csAll = tools.FindFiles(_tempDir, "**/*.cs", maxResults: 10);
        Assert.Equal(3, csAll.TotalMatched);
        Assert.False(csAll.Truncated);
        Assert.Equal(new[] { "RootNew.cs", "src/nested/Mid.cs", "src/Old.cs" }, csAll.Files);

        // Single-level glob src/*.ts excludes nested
        var tsRes = tools.FindFiles(_tempDir, "src/*.ts");
        Assert.Equal(new[] { "src/app.ts" }, tsRes.Files);
        Assert.Equal(1, tsRes.TotalMatched);
        Assert.False(tsRes.Truncated);

        // Plain substring fallback still works
        var subRes = tools.FindFiles(_tempDir, "readme");
        Assert.Equal(new[] { "docs/readme.md" }, subRes.Files);
    }

    [Fact]
    public async Task RgSearchTool_ParityBetweenRipgrepAndFallback_ForCaseGlobOutputModeAndContext()
    {
        Directory.CreateDirectory(Path.Combine(_tempDir, "src"));
        Directory.CreateDirectory(Path.Combine(_tempDir, "docs"));

        File.WriteAllText(Path.Combine(_tempDir, "src", "alpha.cs"), string.Join('\n',
            "line 1",
            "line 2",
            "public class AlphaToken {}",
            "line 4",
            "public string alphaToken = \"lower\";",
            "line 6"), new UTF8Encoding(false));

        File.WriteAllText(Path.Combine(_tempDir, "src", "beta.cs"), string.Join('\n',
            "AlphaToken first",
            "other line",
            "AlphaToken second"), new UTF8Encoding(false));

        File.WriteAllText(Path.Combine(_tempDir, "docs", "notes.md"), "AlphaToken in markdown\n", new UTF8Encoding(false));

        var rg = new RgSearchTool();

        // 1. Default case-sensitive vs CaseInsensitive=true (both rg.exe and fallback)
        var rgSensitive = await rg.SearchInternalAsync(_tempDir, "AlphaToken", new RgSearchOptions(), forceFallback: false);
        var fbSensitive = await rg.SearchInternalAsync(_tempDir, "AlphaToken", new RgSearchOptions(), forceFallback: true);
        Assert.True(rgSensitive.UsedRipgrep);
        Assert.False(fbSensitive.UsedRipgrep);
        Assert.Equal(4, rgSensitive.Matches.Count); // 1 in alpha.cs, 2 in beta.cs, 1 in notes.md
        Assert.Equal(rgSensitive.Matches.Count, fbSensitive.Matches.Count);

        var rgInsensitive = await rg.SearchInternalAsync(_tempDir, "AlphaToken", new RgSearchOptions(CaseInsensitive: true), forceFallback: false);
        var fbInsensitive = await rg.SearchInternalAsync(_tempDir, "AlphaToken", new RgSearchOptions(CaseInsensitive: true), forceFallback: true);
        Assert.Equal(5, rgInsensitive.Matches.Count); // includes lowercase alphaToken in alpha.cs
        Assert.Equal(rgInsensitive.Matches.Count, fbInsensitive.Matches.Count);

        // 2. Glob filtering (*.cs)
        var rgGlob = await rg.SearchInternalAsync(_tempDir, "AlphaToken", new RgSearchOptions(Glob: "*.cs"), forceFallback: false);
        var fbGlob = await rg.SearchInternalAsync(_tempDir, "AlphaToken", new RgSearchOptions(Glob: "*.cs"), forceFallback: true);
        Assert.Equal(3, rgGlob.Matches.Count);
        Assert.DoesNotContain(rgGlob.Matches, m => m.File.EndsWith(".md", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(rgGlob.Matches.Select(m => (m.File, m.Line)).OrderBy(x => x), fbGlob.Matches.Select(m => (m.File, m.Line)).OrderBy(x => x));

        // 3. OutputMode = files_with_matches
        var rgFiles = await rg.SearchInternalAsync(_tempDir, "AlphaToken", new RgSearchOptions(Glob: "*.cs", OutputMode: "files_with_matches"), forceFallback: false);
        var fbFiles = await rg.SearchInternalAsync(_tempDir, "AlphaToken", new RgSearchOptions(Glob: "*.cs", OutputMode: "files_with_matches"), forceFallback: true);
        Assert.Equal(new[] { "src/alpha.cs", "src/beta.cs" }, rgFiles.Matches.Select(m => m.File).OrderBy(x => x));
        Assert.Equal(new[] { "src/alpha.cs", "src/beta.cs" }, fbFiles.Matches.Select(m => m.File).OrderBy(x => x));

        // 4. OutputMode = count
        var rgCount = await rg.SearchInternalAsync(_tempDir, "AlphaToken", new RgSearchOptions(Glob: "*.cs", OutputMode: "count"), forceFallback: false);
        var fbCount = await rg.SearchInternalAsync(_tempDir, "AlphaToken", new RgSearchOptions(Glob: "*.cs", OutputMode: "count"), forceFallback: true);
        Assert.NotNull(rgCount.FileCounts);
        Assert.NotNull(fbCount.FileCounts);
        Assert.Equal(1, rgCount.FileCounts!["src/alpha.cs"]);
        Assert.Equal(2, rgCount.FileCounts["src/beta.cs"]);
        Assert.Equal(1, fbCount.FileCounts!["src/alpha.cs"]);
        Assert.Equal(2, fbCount.FileCounts["src/beta.cs"]);
        var formattedCount = RgSearchTool.FormatMatches(rgCount);
        Assert.Contains("src/beta.cs: 2", formattedCount);

        // 5. ContextLines = 1 (-C 1)
        var rgCtx = await rg.SearchInternalAsync(_tempDir, "AlphaToken", new RgSearchOptions(SubPath: "src/alpha.cs", ContextLines: 1), forceFallback: false);
        var fbCtx = await rg.SearchInternalAsync(_tempDir, "AlphaToken", new RgSearchOptions(SubPath: "src/alpha.cs", ContextLines: 1), forceFallback: true);
        Assert.Equal(3, rgCtx.Matches.Count); // lines 2 (ctx), 3 (match), 4 (ctx)
        Assert.Equal(rgCtx.Matches, fbCtx.Matches);
        Assert.True(rgCtx.Matches[0].IsContext);
        Assert.False(rgCtx.Matches[1].IsContext);
        Assert.True(rgCtx.Matches[2].IsContext);
        var formattedCtx = RgSearchTool.FormatMatches(rgCtx);
        Assert.Contains("src/alpha.cs-2- line 2", formattedCtx);
        Assert.Contains("src/alpha.cs:3: public class AlphaToken {}", formattedCtx);

        // 6. C# fallback decodes GBK cleanly without garbling
        var gbkPath = Path.Combine(_tempDir, "docs", "gbk_notes.txt");
        File.WriteAllBytes(gbkPath, Encoding.GetEncoding(936).GetBytes("第一行\n关键字检索测试\n最后一行\n"));
        var fbGbk = await rg.SearchInternalAsync(_tempDir, "关键字检索", new RgSearchOptions(SubPath: "docs/gbk_notes.txt"), forceFallback: true);
        Assert.Single(fbGbk.Matches);
        Assert.Equal(2, fbGbk.Matches[0].Line);
        Assert.Equal("关键字检索测试", fbGbk.Matches[0].Text);

        // 7. Directory-prefixed Glob (e.g. "src/*.cs" combined with SubPath: "src") matches identically in ripgrep and fallback
        var rgPathGlob = await rg.SearchInternalAsync(_tempDir, "AlphaToken", new RgSearchOptions(SubPath: "src", Glob: "src/*.cs"), forceFallback: false);
        var fbPathGlob = await rg.SearchInternalAsync(_tempDir, "AlphaToken", new RgSearchOptions(SubPath: "src", Glob: "src/*.cs"), forceFallback: true);
        Assert.Equal(3, rgPathGlob.Matches.Count);
        Assert.Equal(3, fbPathGlob.Matches.Count);

        // 8. Unique nested subdirectory auto-resolution (e.g. "miniapp/pkg_marketing" -> "miniapp/miniprogram/pkg_marketing")
        var nestedDir = Path.Combine(_tempDir, "miniapp", "miniprogram", "pkg_marketing");
        Directory.CreateDirectory(nestedDir);
        File.WriteAllText(Path.Combine(nestedDir, "games.ts"), "export const game = '大转盘抽奖';\n", new UTF8Encoding(false));

        var nestedHit = await rg.SearchAsync(
            _tempDir,
            "大转盘",
            new RgSearchOptions(SubPath: "miniapp/pkg_marketing", Glob: "miniapp/**/*.ts"));
        Assert.Single(nestedHit.Matches);
        Assert.Equal("miniapp/miniprogram/pkg_marketing/games.ts", nestedHit.Matches[0].File);

        // Counter-example: ambiguous nested directories or truly non-existent target still throw DirectoryNotFoundException
        Directory.CreateDirectory(Path.Combine(_tempDir, "miniapp", "branchA", "dup_pkg"));
        Directory.CreateDirectory(Path.Combine(_tempDir, "miniapp", "branchB", "dup_pkg"));
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
            rg.SearchAsync(_tempDir, "大转盘", "miniapp/dup_pkg"));
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
            rg.SearchAsync(_tempDir, "大转盘", "miniapp/completely_missing_dir"));
    }

    [Fact]
    public void WorkspaceFileTools_Utf16Be_WriteFileSessionTracking_AndErrorCodes()
    {
        var tools = new WorkspaceFileTools();

        // 1. UTF-16BE + CRLF preservation
        var bePath = Path.Combine(_tempDir, "u16be.txt");
        var u16be = new UnicodeEncoding(bigEndian: true, byteOrderMark: true);
        File.WriteAllBytes(bePath, u16be.GetPreamble().Concat(u16be.GetBytes("alpha\r\nbeta\r\n")).ToArray());
        tools.EditFile(_tempDir, "u16be.txt", "beta", "beta_be");
        var beBytes = File.ReadAllBytes(bePath);
        Assert.Equal(0xFE, beBytes[0]);
        Assert.Equal(0xFF, beBytes[1]);
        var (beText, beEnc) = WorkspaceFileTools.DecodeText(beBytes);
        Assert.Equal("utf-16be", beEnc);
        Assert.Equal("alpha\r\nbeta_be\r\n", beText);

        // 2. WriteFile with sessionId records mtime so subsequent EditFile succeeds without re-reading
        tools.WriteFile(_tempDir, "created.txt", "first\nsecond\n", sessionId: "s_create");
        var editAfterWrite = tools.EditFile(_tempDir, "created.txt", "second", "second_edited", sessionId: "s_create");
        Assert.True(editAfterWrite.Saved);
        Assert.Equal("first\nsecond_edited\n", File.ReadAllText(Path.Combine(_tempDir, "created.txt")));

        // 3. Empty oldText throws SCHEMA_VALIDATION; missing file throws FILE_NOT_FOUND
        var schemaEx = Assert.Throws<ToolExecutionException>(() =>
            tools.EditFile(_tempDir, "created.txt", "", "x"));
        Assert.Equal(ToolErrorCode.SCHEMA_VALIDATION, schemaEx.ErrorCode);

        var notFoundEx = Assert.Throws<ToolExecutionException>(() =>
            tools.EditFile(_tempDir, "does_not_exist.txt", "a", "b"));
        Assert.Equal(ToolErrorCode.FILE_NOT_FOUND, notFoundEx.ErrorCode);
    }

    private static long CountSnapshots(string dbPath)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM file_snapshots;";
        return (long)(cmd.ExecuteScalar() ?? 0L);
    }
}
