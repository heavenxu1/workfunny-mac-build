using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Context;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Hooks;
using WorkFunny.Engine.Storage;

namespace WorkFunny.Engine.Tests;

public sealed class SkillsAssetPackTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_t104_test_{Guid.NewGuid():N}");
    private readonly string _userSkillsDir;
    private readonly string _workspaceDir;
    private readonly string _outsideDir;

    static SkillsAssetPackTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public SkillsAssetPackTests()
    {
        _userSkillsDir = Path.Combine(_tempDir, "user-skills");
        _workspaceDir = Path.Combine(_tempDir, "workspace");
        _outsideDir = Path.Combine(_tempDir, "outside-secrets");
        Directory.CreateDirectory(_userSkillsDir);
        Directory.CreateDirectory(_workspaceDir);
        Directory.CreateDirectory(_outsideDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            RemoveJunctionsRecursively(_tempDir);
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void SkillLoader_ParsesFullYamlFrontmatter_ListsHooksAndContext()
    {
        var skillDir = Path.Combine(_userSkillsDir, "contract-pro");
        Directory.CreateDirectory(skillDir);
        File.WriteAllText(Path.Combine(skillDir, "SKILL.md"), """
            ---
            name: contract-pro
            description: >
              Review commercial contracts
              and detect risks.
            allowed-tools:
              - read_file
              - office_read
              - load_skill
            context: fork
            model: claude-sonnet-4-5
            disable-model-invocation: false
            hooks:
              PreToolUse:
                - matcher: office_write
                  hooks:
                    - type: command
                      command: echo check
            ---

            # Contract Pro Instructions
            Use ${SKILL_DIR}/references/checklist.md.
            """, new UTF8Encoding(false));

        var loader = new SkillLoader(_userSkillsDir);
        var meta = loader.GetSkillMetadata("contract-pro");

        Assert.NotNull(meta);
        Assert.Equal("contract-pro", meta.Name);
        Assert.Equal("Review commercial contracts and detect risks.", meta.Description);
        Assert.Equal(["read_file", "office_read", "load_skill"], meta.AllowedTools);
        Assert.Equal("fork", meta.Context);
        Assert.Equal("claude-sonnet-4-5", meta.Model);
        Assert.False(meta.DisableModelInvocation);
        Assert.NotNull(meta.Hooks);
        Assert.True(meta.Hooks.ContainsKey("PreToolUse"));
        Assert.NotNull(meta.HooksJson);
        Assert.Contains("office_write", meta.HooksJson);
    }

    [Fact]
    public void BuildSystemPromptSummary_ExcludesDisabled_SortsDeterministically_AndMentionsLoadSkill()
    {
        CreateSkill(_userSkillsDir, "zebra-skill", """
            ---
            name: zebra-skill
            description: Last alphabetically
            allowed-tools: [read_file, rg_search]
            ---
            Body Z
            """);

        CreateSkill(_userSkillsDir, "alpha-skill", """
            ---
            name: alpha-skill
            description: First alphabetically
            ---
            Body A
            """);

        CreateSkill(_userSkillsDir, "hidden-skill", """
            ---
            name: hidden-skill
            description: Manual only
            disable-model-invocation: true
            ---
            Hidden body
            """);

        var loader = new SkillLoader(_userSkillsDir);
        var summary = loader.BuildSystemPromptSummary();

        Assert.Contains("load_skill(name)", summary);
        Assert.DoesNotContain("read_file", summary);
        Assert.DoesNotContain("hidden-skill", summary);

        var alphaIdx = summary.IndexOf("alpha-skill", StringComparison.Ordinal);
        var zebraIdx = summary.IndexOf("zebra-skill", StringComparison.Ordinal);
        Assert.True(alphaIdx > 0 && zebraIdx > alphaIdx, $"Expected alpha-skill before zebra-skill in:\n{summary}");
    }

    [Fact]
    public void SkillLoader_WorkspaceSkillOverridesUserSkill_OnNameCollision()
    {
        CreateSkill(_userSkillsDir, "shared-skill", """
            ---
            name: shared-skill
            description: User version
            ---
            From user directory
            """);

        var wsSkills = Path.Combine(_workspaceDir, ".workfunny", "skills");
        CreateSkill(wsSkills, "shared-skill", """
            ---
            name: shared-skill
            description: Workspace version
            ---
            From workspace directory
            """);

        var loader = new SkillLoader(_userSkillsDir, _workspaceDir);
        var list = loader.ListSkills();

        Assert.Single(list);
        Assert.Equal("Workspace version", list[0].Description);
        Assert.Equal("workspace", list[0].Location);

        var loaded = loader.LoadSkillAsset("shared-skill");
        Assert.Contains("From workspace directory", loaded.Content);
    }

    [Fact]
    public void LoadSkillAsset_ReadsBodyTreeReferences_AndCapsAt12k()
    {
        var skillDir = CreateSkill(_userSkillsDir, "doc-pack", """
            ---
            name: doc-pack
            description: Document pack
            allowed-tools: [load_skill, office_write]
            context: inline
            ---
            Read ${SKILL_DIR}/references/guide.md in workspace ${WORKSPACE_DIR}.
            """);

        var refsDir = Path.Combine(skillDir, "references");
        var tplDir = Path.Combine(skillDir, "templates");
        var scrDir = Path.Combine(skillDir, "scripts");
        Directory.CreateDirectory(refsDir);
        Directory.CreateDirectory(tplDir);
        Directory.CreateDirectory(scrDir);

        File.WriteAllText(Path.Combine(refsDir, "guide.md"), "Guide for ${SESSION_ID} (${CONFIG:API_SECRET})", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(refsDir, "gbk-note.txt"), "中文GBK规范说明", Encoding.GetEncoding(936));
        File.WriteAllText(Path.Combine(refsDir, "huge.txt"), new string('X', 15_000), new UTF8Encoding(false));
        File.WriteAllBytes(Path.Combine(tplDir, "report.docx"), [0x50, 0x4B, 0x03, 0x04, 0x99]);
        File.WriteAllText(Path.Combine(scrDir, "validate.ps1"), "Write-Output 'ok'", new UTF8Encoding(false));

        var loader = new SkillLoader(_userSkillsDir);
        var ctx = new ExtensionVariableContext(
            skillDir,
            WorkspaceDir: _workspaceDir,
            SessionId: "sess-99",
            ConfigValues: new Dictionary<string, string> { ["API_SECRET"] = "super-secret-value" },
            SecretConfigKeys: new HashSet<string> { "API_SECRET" });

        // Mode 1: body + tree
        var bodyResult = loader.LoadSkillAsset("doc-pack", varCtx: ctx);
        Assert.Contains(skillDir, bodyResult.Content);
        Assert.Contains(_workspaceDir, bodyResult.Content);
        Assert.Contains("references/guide.md", bodyResult.References);
        Assert.Contains("templates/report.docx", bodyResult.Templates);
        Assert.Contains("scripts/validate.ps1", bodyResult.Scripts);

        // Mode 2: references/* with secret redaction & GBK decoding & 12k cap
        var guideResult = loader.LoadSkillAsset("doc-pack", "references/guide.md", varCtx: ctx);
        Assert.Contains("sess-99", guideResult.Content);
        Assert.DoesNotContain("super-secret-value", guideResult.Content);
        Assert.Contains("[REDACTED_CONFIG:API_SECRET]", guideResult.Content);

        var gbkResult = loader.LoadSkillAsset("doc-pack", "references/gbk-note.txt", varCtx: ctx);
        Assert.Equal("中文GBK规范说明", gbkResult.Content);

        var hugeResult = loader.LoadSkillAsset("doc-pack", "references/huge.txt", varCtx: ctx);
        Assert.Contains("[Truncated 3000 chars", hugeResult.Content);
        Assert.True(hugeResult.Content.Length < 12_200);
    }

    [Fact]
    public void LoadSkillAsset_CopiesTemplateBinaryLosslessly_WithoutDumpingBytes()
    {
        var skillDir = CreateSkill(_userSkillsDir, "tpl-skill", """
            ---
            name: tpl-skill
            description: Binary template copier
            ---
            Copy template to workspace.
            """);

        var tplDir = Path.Combine(skillDir, "templates");
        Directory.CreateDirectory(tplDir);

        // Simulate realistic non-UTF8 binary .docx archive bytes (including invalid UTF-8 sequences 0xFF 0xFE 0x80 0x00)
        var binaryPayload = new byte[4096];
        Random.Shared.NextBytes(binaryPayload);
        binaryPayload[0] = 0x50;
        binaryPayload[1] = 0x4B;
        binaryPayload[2] = 0x03;
        binaryPayload[3] = 0x04;
        binaryPayload[10] = 0xFF;
        binaryPayload[11] = 0xFE;
        binaryPayload[12] = 0x00;

        var srcPath = Path.Combine(tplDir, "quarterly.docx");
        File.WriteAllBytes(srcPath, binaryPayload);
        var expectedHash = SHA256.HashData(binaryPayload);

        var loader = new SkillLoader(_userSkillsDir);
        var ctx = new ExtensionVariableContext(skillDir, WorkspaceDir: _workspaceDir);

        var res = loader.LoadSkillAsset("tpl-skill", "templates/quarterly.docx", copyTemplateTo: "deliverables/q4.docx", varCtx: ctx);

        var copiedPath = Path.Combine(_workspaceDir, "deliverables", "q4.docx");
        Assert.True(File.Exists(copiedPath));
        Assert.Equal(copiedPath, res.CopiedToPath);
        Assert.Equal(binaryPayload.Length, res.CopiedBytes);
        Assert.Contains("Copied template", res.Content);
        Assert.Equal(expectedHash, SHA256.HashData(File.ReadAllBytes(copiedPath)));

        // Direct read of binary template without copyTemplateTo must be refused
        Assert.Throws<InvalidOperationException>(() =>
            loader.LoadSkillAsset("tpl-skill", "templates/quarterly.docx", varCtx: ctx));
    }

    [Fact]
    public void SkillAssetPathGuard_BlocksTraversalRootedDisallowedAndOutsideNtfsJunction()
    {
        var skillDir = CreateSkill(_userSkillsDir, "guarded-skill", """
            ---
            name: guarded-skill
            description: Guard test
            ---
            Body
            """);

        var refsDir = Path.Combine(skillDir, "references");
        var tplDir = Path.Combine(skillDir, "templates");
        Directory.CreateDirectory(refsDir);
        Directory.CreateDirectory(tplDir);
        File.WriteAllText(Path.Combine(refsDir, "ok.md"), "safe");
        File.WriteAllBytes(Path.Combine(tplDir, "safe.docx"), [1, 2, 3, 4]);

        var outsideFile = Path.Combine(_outsideDir, "secret.txt");
        File.WriteAllText(outsideFile, "TOP_SECRET_CREDENTIAL");

        // 1. Path traversal & rooted & disallowed top-level directory
        Assert.Throws<UnauthorizedAccessException>(() =>
            SkillAssetPathGuard.ValidateAndResolveAssetPath(skillDir, "../outside-secrets/secret.txt"));
        Assert.Throws<UnauthorizedAccessException>(() =>
            SkillAssetPathGuard.ValidateAndResolveAssetPath(skillDir, "references/../../outside-secrets/secret.txt"));
        Assert.Throws<UnauthorizedAccessException>(() =>
            SkillAssetPathGuard.ValidateAndResolveAssetPath(skillDir, outsideFile));
        Assert.Throws<UnauthorizedAccessException>(() =>
            SkillAssetPathGuard.ValidateAndResolveAssetPath(skillDir, @"\\server\share\secret.txt"));
        Assert.Throws<UnauthorizedAccessException>(() =>
            SkillAssetPathGuard.ValidateAndResolveAssetPath(skillDir, "assets/secret.txt"));
        Assert.Throws<UnauthorizedAccessException>(() =>
            SkillAssetPathGuard.ValidateAndResolveAssetPath(skillDir, "references/bad\0.md"));

        // 2. NTFS Junction inside references/ pointing outside skillDir (works without admin on Windows)
        var escapeJunction = Path.Combine(refsDir, "linked-outside");
        CreateNtfsJunction(escapeJunction, _outsideDir);

        var ex = Assert.Throws<UnauthorizedAccessException>(() =>
            SkillAssetPathGuard.ValidateAndResolveAssetPath(skillDir, "references/linked-outside/secret.txt"));
        Assert.Contains("outside skill root", ex.Message, StringComparison.OrdinalIgnoreCase);

        // LoadSkillAsset must also reject via SkillAssetPathGuard
        var loader = new SkillLoader(_userSkillsDir);
        Assert.Throws<UnauthorizedAccessException>(() =>
            loader.LoadSkillAsset("guarded-skill", "references/linked-outside/secret.txt"));

        // 3. Workspace target escape via ../ and NTFS Junction inside workspace
        Assert.Throws<UnauthorizedAccessException>(() =>
            SkillAssetPathGuard.ValidateWorkspaceTargetPath(_workspaceDir, "../outside-secrets/evil.docx"));

        var wsEscapeJunction = Path.Combine(_workspaceDir, "escape-out");
        CreateNtfsJunction(wsEscapeJunction, _outsideDir);
        Assert.Throws<UnauthorizedAccessException>(() =>
            SkillAssetPathGuard.ValidateWorkspaceTargetPath(_workspaceDir, "escape-out/evil.docx"));
        Assert.Throws<UnauthorizedAccessException>(() =>
            loader.LoadSkillAsset(
                "guarded-skill",
                "templates/safe.docx",
                copyTemplateTo: "escape-out/evil.docx",
                varCtx: new ExtensionVariableContext(skillDir, WorkspaceDir: _workspaceDir)));
    }

    [Fact]
    public void ExtensionVariableResolver_MasksSecretsInLlmText_AndInjectsInProcessEnv()
    {
        var skillDir = Path.Combine(_userSkillsDir, "var-skill");
        var pluginRoot = Path.Combine(_tempDir, "plugin-root");
        var ctx = new ExtensionVariableContext(
            SkillDir: skillDir,
            PluginRoot: pluginRoot,
            WorkspaceDir: _workspaceDir,
            SessionId: "sess-42",
            ConfigValues: new Dictionary<string, string>
            {
                ["SECRET"] = "sk-live-99999",
                ["ENDPOINT_URL"] = "https://internal.example.com"
            },
            SecretConfigKeys: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "SECRET" });

        var template = "plugin=${PLUGIN_ROOT};skill=${SKILL_DIR};ws=${WORKSPACE_DIR};sid=${SESSION_ID};os=${ENV:OS};sec=${CONFIG:SECRET};tok=${ENV:API_TOKEN};cfg=${CONFIG:ENDPOINT_URL}";
        var llmText = ExtensionVariableResolver.ResolveForLlm(template, ctx);

        Assert.Contains($"plugin={pluginRoot}", llmText);
        Assert.Contains($"skill={skillDir}", llmText);
        Assert.Contains($"ws={_workspaceDir}", llmText);
        Assert.Contains("sid=sess-42", llmText);
        Assert.Contains("[REDACTED_CONFIG:SECRET]", llmText);
        Assert.Contains("[REDACTED_ENV:API_TOKEN]", llmText);
        Assert.Contains("[REDACTED_CONFIG:ENDPOINT_URL]", llmText);
        Assert.DoesNotContain("sk-live-99999", llmText);

        var env = ExtensionVariableResolver.ResolveForProcessEnv(ctx);
        Assert.Equal("sk-live-99999", env["SECRET"]);
        Assert.Equal("https://internal.example.com", env["ENDPOINT_URL"]);
        Assert.Equal(skillDir, env["SKILL_DIR"]);
        Assert.Equal(pluginRoot, env["PLUGIN_ROOT"]);
        Assert.Equal(_workspaceDir, env["WORKSPACE_DIR"]);
        Assert.Equal("sess-42", env["SESSION_ID"]);
    }

    [Fact]
    public async Task SkillLoader_HotReload_DetectsDiskChangesWithDebounce()
    {
        CreateSkill(_userSkillsDir, "initial-skill", """
            ---
            name: initial-skill
            description: Initial
            ---
            v1
            """);

        using var loader = new SkillLoader(_userSkillsDir);
        var reloadedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        loader.SkillsReloaded += () => reloadedSignal.TrySetResult();

        Assert.Single(loader.ListSkills());
        loader.EnableHotReload();

        CreateSkill(_userSkillsDir, "hot-added-skill", """
            ---
            name: hot-added-skill
            description: Added at runtime
            ---
            v2
            """);

        var completed = await Task.WhenAny(reloadedSignal.Task, Task.Delay(TimeSpan.FromSeconds(15)));
        Assert.Same(reloadedSignal.Task, completed);

        var updated = loader.ListSkills();
        Assert.Equal(2, updated.Count);
        Assert.Contains(updated, s => s.Name == "hot-added-skill");
    }

    [Fact]
    public void ExpertManager_InstallSeedExpert_InstallsMissingRecommendedSkills_WithoutOverwritingExisting()
    {
        var db = new AppDatabase(Path.Combine(_tempDir, "experts.db"));
        var skills = new SkillLoader(_userSkillsDir);
        var mgr = new ExpertManager(db, skills);

        // seed-dev-dotnet-architect recommends "code-review"
        var expert = mgr.InstallSeedExpert("seed-dev-dotnet-architect");
        Assert.Contains("code-review", expert.EnabledSkills);

        var installed = skills.ListSkills();
        Assert.Contains(installed, s => s.Name == "code-review");

        // Customize code-review on disk and install another seed expert recommending code-review
        skills.SaveSkill(new SkillSaveRequest("code-review", "User custom review", "# Custom user rules"));
        mgr.InstallSeedExpert("seed-dev-vue-ts", cloneForEdit: true);

        var custom = skills.GetSkillContent("code-review");
        Assert.Equal("User custom review", custom.Description);
        Assert.Contains("Custom user rules", custom.Content);
    }

    [Fact]
    public void BuiltInWorkFunnyHooksSkill_IsDiscoverableViaSystemPromptAndLoadSkill_WithoutPollutingUserSkillList()
    {
        // System prompt guides local agent to load_skill("workfunny-hooks")
        Assert.Contains("workfunny-hooks", PromptAssembler.StaticSystemBlock0, StringComparison.Ordinal);
        Assert.Contains("hooks.json", PromptAssembler.StaticSystemBlock0, StringComparison.Ordinal);
        Assert.Contains("rules/*.local.md", PromptAssembler.StaticSystemBlock0, StringComparison.Ordinal);

        using var loader = new SkillLoader(_userSkillsDir, _workspaceDir);

        // User/workspace list stays clean when no disk skills exist
        Assert.Empty(loader.ListSkills());
        Assert.Null(loader.GetSkillMetadata("nonexistent-builtin-skill"));

        // On-demand load_skill("workfunny-hooks") returns full, accurate documentation
        var loaded = loader.LoadSkillAsset(BuiltInSystemSkills.WorkFunnyHooksSkillName);
        Assert.Equal("workfunny-hooks", loaded.Name);
        Assert.Empty(loaded.References);
        Assert.Empty(loaded.Templates);
        Assert.Empty(loaded.Scripts);

        foreach (var ev in Enum.GetValues<HookEvent>())
        {
            Assert.Contains(ev.ToProtocolName(), loaded.Content, StringComparison.Ordinal);
        }

        Assert.Contains(@"%APPDATA%\WorkFunny\hooks.json", loaded.Content, StringComparison.Ordinal);
        Assert.Contains(@".workfunny\hooks.json", loaded.Content, StringComparison.Ordinal);
        Assert.Contains(@"rules\*.local.md", loaded.Content, StringComparison.Ordinal);
        Assert.Contains("退出码 `2`", loaded.Content, StringComparison.Ordinal);

        // GetSkillContent also works for built-in virtual skills
        var detail = loader.GetSkillContent("WORKFUNNY-HOOKS");
        Assert.Equal("builtin", detail.Location);
        Assert.Contains("hooks.json", detail.Content, StringComparison.Ordinal);

        // Negative: requesting an external asset on a virtual built-in skill fails cleanly
        Assert.Throws<FileNotFoundException>(() =>
            loader.LoadSkillAsset("workfunny-hooks", assetPath: "references/missing.md"));
        Assert.Throws<ArgumentException>(() =>
            loader.LoadSkillAsset("workfunny-hooks", copyTemplateTo: "out.json"));
    }

    [Fact]
    public void BuiltInWorkFunnyHooksSkill_ExamplesParseCleanly_AndCanBeOverriddenByUserSkill()
    {
        using var loader = new SkillLoader(_userSkillsDir, _workspaceDir);
        var loaded = loader.LoadSkillAsset(BuiltInSystemSkills.WorkFunnyHooksSkillName);

        // Extract every ```json fenced block from the built-in skill body and verify real HooksConfigLoader parses it with 0 diagnostics
        var jsonMatches = Regex.Matches(loaded.Content, @"```json\s*\r?\n([\s\S]*?)\r?\n```");
        Assert.True(jsonMatches.Count >= 2, $"Expected at least 2 JSON config examples in workfunny-hooks, found {jsonMatches.Count}.");

        foreach (Match m in jsonMatches)
        {
            var hooks = HooksConfigLoader.ParseHooksJson(m.Groups[1].Value, source: "workspace", baseDir: _workspaceDir, out var diagnostics);
            Assert.Empty(diagnostics);
            Assert.NotEmpty(hooks);
        }

        // Extract the ```markdown fenced Hookify rule example and verify real HookifyRuleEngine parses it
        var mdMatch = Regex.Match(loaded.Content, @"```markdown\s*\r?\n([\s\S]*?)\r?\n```");
        Assert.True(mdMatch.Success, "Expected a markdown Hookify rule example in workfunny-hooks.");
        var rule = HookifyRuleEngine.ParseRuleFile(Path.Combine(_workspaceDir, ".workfunny", "rules", "block-force-push.local.md"), mdMatch.Groups[1].Value, source: "workspace");
        Assert.NotNull(rule);
        Assert.Equal("block-force-push", rule!.Name);
        Assert.Equal(HookifyAction.Deny, rule.Action);
        Assert.NotNull(rule.Events);
        Assert.Contains(HookEvent.PreToolUse, rule.Events!);

        // User-authored SKILL.md with the same name overrides the built-in guidance
        CreateSkill(_userSkillsDir, "workfunny-hooks", """
            ---
            name: workfunny-hooks
            description: Custom team hooks guide
            ---
            # Custom Team Hooks
            """);

        var overridden = loader.LoadSkillAsset("workfunny-hooks");
        Assert.Equal("Custom team hooks guide", overridden.Description);
        Assert.Contains("Custom Team Hooks", overridden.Content, StringComparison.Ordinal);
    }

    private static string CreateSkill(string rootDir, string folderName, string skillMdContent)
    {
        var dir = Path.Combine(rootDir, folderName);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "SKILL.md"), skillMdContent.TrimStart(), new UTF8Encoding(false));
        return dir;
    }

    private static void CreateNtfsJunction(string junctionPath, string targetDir)
    {
        var psi = new ProcessStartInfo("cmd.exe")
        {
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

    private static void RemoveJunctionsRecursively(string root)
    {
        foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
        {
            try
            {
                var info = new DirectoryInfo(dir);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    info.Delete(recursive: false);
                }
            }
            catch
            {
                // Ignore best-effort cleanup
            }
        }
    }
}
