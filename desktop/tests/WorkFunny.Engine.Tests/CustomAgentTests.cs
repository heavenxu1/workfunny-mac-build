using System.Net;
using System.Text;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Context;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Office;
using WorkFunny.Engine.Storage;
using WorkFunny.Engine.Tools;

namespace WorkFunny.Engine.Tests;

public sealed class CustomAgentTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_custom_agent_test_{Guid.NewGuid():N}");

    public CustomAgentTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void CustomAgentLoader_LoadsGlobalAndWorkspace_AndWorkspaceOverridesGlobal()
    {
        var globalDir = Path.Combine(_tempDir, "global-agents");
        var wsDir = Path.Combine(_tempDir, "ws");
        var wsAgentsDir = Path.Combine(wsDir, ".workfunny", "agents");
        Directory.CreateDirectory(globalDir);
        Directory.CreateDirectory(wsAgentsDir);

        File.WriteAllText(Path.Combine(globalDir, "reviewer.json"), """
            {
              "name": "Global Reviewer",
              "description": "Global review agent",
              "systemPrompt": "Review global code.",
              "workspaceScope": "readonly",
              "allowedPaths": ["global/"]
            }
            """);

        File.WriteAllText(Path.Combine(globalDir, "global-only.json"), """
            {
              "name": "Global Only",
              "description": "Available everywhere",
              "prompt": "Only in global"
            }
            """);

        File.WriteAllText(Path.Combine(wsAgentsDir, "reviewer.json"), """
            {
              "name": "Workspace Reviewer",
              "description": "Workspace override review agent",
              "systemPrompt": "Review only docs.",
              "workspaceScope": "readonly",
              "allowedPaths": ["docs/"],
              "bash": {
                "allow": ["git status", "git diff*"],
                "deny": ["rm *"]
              }
            }
            """);

        var loader = new CustomAgentLoader([globalDir]);
        var all = loader.LoadAll(wsDir);

        Assert.Equal(2, all.Count);
        var reviewer = all.Single(a => a.Id == "reviewer");
        Assert.Equal("workspace", reviewer.Source);
        Assert.Equal("Workspace Reviewer", reviewer.Name);
        Assert.Equal(["docs/"], reviewer.AllowedPaths);
        Assert.NotNull(reviewer.Bash);
        Assert.Equal(["git status", "git diff*"], reviewer.Bash!.Allow);

        var globalOnly = all.Single(a => a.Id == "global-only");
        Assert.Equal("global", globalOnly.Source);
        Assert.Equal("Only in global", globalOnly.SystemPrompt);
    }

    [Fact]
    public void CustomAgentLoader_ParsesOpenCodeToolsMapAndPromptAlias()
    {
        var agent = CustomAgentLoader.ParseAgentJson("""
            {
              "id": "docs-reader",
              "name": "Docs Reader",
              "prompt": "Read docs only.",
              "tools": {
                "read_file": true,
                "list_dir": true,
                "write_file": false,
                "run_command": false
              }
            }
            """, "C:\\ws\\.workfunny\\agents\\docs-reader.json", "workspace");

        Assert.NotNull(agent);
        Assert.Equal("docs-reader", agent!.Id);
        Assert.Equal("Read docs only.", agent.SystemPrompt);
        Assert.Equal(["read_file", "list_dir"], agent.AllowedTools);
        Assert.Equal(["write_file", "run_command"], agent.DisallowedTools);
    }

    [Fact]
    public void BashRuleEvaluator_EnforcesAllowDenyAsk_AndBlocksAliasesAndCompoundBypass()
    {
        var rules = new CustomAgentBashRulesDto(
            Allow: ["git status", "dotnet test*"],
            Deny: ["Remove-Item*", "curl*"],
            Ask: ["git push*"]);

        Assert.Equal(BashRuleDecision.Allow, BashRuleEvaluator.Evaluate("git status", rules).Decision);
        Assert.Equal(BashRuleDecision.Allow, BashRuleEvaluator.Evaluate("dotnet test --no-build", rules).Decision);

        // Non-whitelisted command is denied when allowlist is present
        Assert.Equal(BashRuleDecision.Deny, BashRuleEvaluator.Evaluate("npm install", rules).Decision);

        // Alias normalization catches `rm` -> `Remove-Item` even in compound statement
        Assert.Equal(BashRuleDecision.Deny, BashRuleEvaluator.Evaluate("git status; rm secret.txt", rules).Decision);

        // Dynamic invocation is blocked fail-closed
        Assert.Equal(BashRuleDecision.Deny, BashRuleEvaluator.Evaluate("iex 'git status'", rules).Decision);

        // Ask rule triggers Ask
        Assert.Equal(BashRuleDecision.Ask, BashRuleEvaluator.Evaluate("git push origin main", rules).Decision);
    }

    [Fact]
    public async Task MainConversation_WithCustomAgentExpertId_EnforcesAllowedPathsAndBashRules()
    {
        var wsDir = Path.Combine(_tempDir, "ws");
        var docsDir = Path.Combine(wsDir, "docs");
        var srcDir = Path.Combine(wsDir, "src");
        var wsAgentsDir = Path.Combine(wsDir, ".workfunny", "agents");
        Directory.CreateDirectory(docsDir);
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(wsAgentsDir);

        File.WriteAllText(Path.Combine(docsDir, "guide.md"), "DOCS_OK_CONTENT");
        File.WriteAllText(Path.Combine(srcDir, "secret.txt"), "SRC_SECRET_CONTENT");

        File.WriteAllText(Path.Combine(wsAgentsDir, "docs-auditor.json"), """
            {
              "name": "Docs Auditor",
              "description": "Only inspects docs/ and runs git status",
              "systemPrompt": "You are a docs auditor.",
              "allowedPaths": ["docs/"],
              "bash": {
                "allow": ["echo *"],
                "deny": ["Remove-Item*"]
              }
            }
            """);

        var store = new DpapiTokenStore(_tempDir);
        await store.SaveSessionAsync(new AuthSessionDto("jwt-1", new AuthUserDto("u1", "a@b.com", "Bob", "personal", "org1")));

        var step = 0;
        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/billing/summary")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"planCode":"free","planName":"Free","expiresAt":null,"creditsBalance":190,"checkedInToday":false,"nextCheckinCredits":100,"monthlyCreditsLimit":0}""", Encoding.UTF8, "application/json")
                };
            }

            if (req.RequestUri.AbsolutePath == "/api/model-gateway/v1/chat/completions")
            {
                step++;
                if (step == 1)
                {
                    // Attempt 1: read inside allowedPaths ("docs/guide.md")
                    // Attempt 2: read outside allowedPaths ("src/secret.txt")
                    // Attempt 3: run_command denied by bash rules ("whoami")
                    var sse = """
                        data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"c1","type":"function","function":{"name":"read_file","arguments":"{\"path\":\"docs/guide.md\"}"}},{"index":1,"id":"c2","type":"function","function":{"name":"read_file","arguments":"{\"path\":\"src/secret.txt\"}"}},{"index":2,"id":"c3","type":"function","function":{"name":"run_command","arguments":"{\"command\":\"whoami\",\"workingDirectory\":\"docs\"}"}}]},"finish_reason":"tool_calls"}]}

                        data: [DONE]

                        """;
                    return SseResponse(sse);
                }

                return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"Audit complete.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var api = new CloudApiClient(http, store);
        var db = new AppDatabase(Path.Combine(_tempDir, "app.db"));
        var mcp = new McpManager(Path.Combine(_tempDir, "mcp.json"));
        var skills = new SkillLoader(Path.Combine(_tempDir, "skills"));
        using var chat = new SseChatService(api, db, mcp: mcp, skills: skills, appDataRoot: _tempDir);
        var ws = chat.OpenWorkspace(wsDir);

        var accepted = chat.StartSend(new ChatSendRequest(
            "s-custom-main",
            "gpt-4o",
            "Audit docs",
            PermissionMode: PermissionModes.AutoExecute,
            WorkspaceId: ws.Id,
            ExpertId: "docs-auditor"));
        var task = chat.GetActiveTurnTask(accepted.SessionId);
        if (task is not null)
        {
            await task;
        }

        var session = chat.GetSession("s-custom-main");
        Assert.Contains(session.Messages, m => m.Role == "assistant" && m.Content.Contains("Audit complete."));

        var traces = chat.GetTraces("s-custom-main");
        Assert.Equal(3, traces.Count);

        var docsRead = traces[0];
        Assert.Equal("read_file", docsRead.ToolName);
        Assert.Equal("completed", docsRead.Status);
        Assert.Contains("DOCS_OK_CONTENT", docsRead.ResultJson ?? string.Empty);

        var secretRead = traces[1];
        Assert.Equal("read_file", secretRead.ToolName);
        Assert.NotEqual("completed", secretRead.Status);
        Assert.Contains("allowedPaths", secretRead.ResultJson ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        var deniedCmd = traces[2];
        Assert.Equal("run_command", deniedCmd.ToolName);
        Assert.NotEqual("completed", deniedCmd.Status);
        Assert.Contains("bash.allow", deniedCmd.ResultJson ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CustomAgentLoader_SaveAndDelete_PersistsAndRemovesJsonInGlobalAndWorkspace()
    {
        var globalDir = Path.Combine(_tempDir, "global-save");
        var wsDir = Path.Combine(_tempDir, "ws-save");
        Directory.CreateDirectory(wsDir);

        var loader = new CustomAgentLoader([globalDir]);

        // Positive: save workspace-scoped custom agent with allowedPaths & bash rules
        var savedWs = loader.Save(new CustomAgentSaveRequest(
            Id: "api-reviewer",
            Name: "API 审查官",
            Description: "仅检查 api/ 目录",
            SystemPrompt: "Review API endpoints.",
            Scope: "workspace",
            WorkspaceScope: "readonly",
            MaxSteps: 10,
            AllowedPaths: ["api/"],
            AllowedTools: ["read_file", "rg_search"],
            Bash: new CustomAgentBashRulesDto(Allow: ["git status"], Deny: ["rm *"])), wsDir);

        Assert.Equal("workspace", savedWs.Source);
        Assert.True(File.Exists(savedWs.FilePath));
        Assert.Equal(["api/"], savedWs.AllowedPaths);

        // Positive: save global-scoped custom agent
        var savedGlobal = loader.Save(new CustomAgentSaveRequest(
            Id: "global-helper",
            Name: "全局助手",
            Description: "全局可用",
            SystemPrompt: "Help everywhere.",
            Scope: "global"), wsDir);

        Assert.Equal("global", savedGlobal.Source);
        Assert.Equal(2, loader.LoadAll(wsDir).Count);

        // Positive: delete workspace agent
        Assert.True(loader.Delete("api-reviewer", "workspace", wsDir));
        Assert.Single(loader.LoadAll(wsDir));

        // Negative: deleting already-deleted or missing agent returns false; saving workspace agent without workspace throws
        Assert.False(loader.Delete("api-reviewer", "workspace", wsDir));
        Assert.Throws<InvalidOperationException>(() => loader.Save(new CustomAgentSaveRequest(
            Id: "no-ws",
            Name: "No WS",
            Description: "",
            SystemPrompt: "",
            Scope: "workspace"), activeWorkspaceRoot: null));
    }

    private static HttpResponseMessage SseResponse(string ssePayload)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(ssePayload, Encoding.UTF8, "text/event-stream")
        };

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }
}
