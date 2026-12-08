using System.Net;
using System.Text;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Agent;
using WorkFunny.Engine.Cloud;
using WorkFunny.Engine.Storage;

namespace WorkFunny.Engine.Tests;

public sealed class SmartSessionTitleTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_smart_title_{Guid.NewGuid():N}");

    public SmartSessionTitleTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    [Fact]
    public void IsDefaultTitle_MatchesDefaultsAndPreservesCustomTitles()
    {
        Assert.True(SmartSessionTitleGenerator.IsDefaultTitle(null));
        Assert.True(SmartSessionTitleGenerator.IsDefaultTitle(""));
        Assert.True(SmartSessionTitleGenerator.IsDefaultTitle("新对话"));
        Assert.True(SmartSessionTitleGenerator.IsDefaultTitle("New Chat"));
        Assert.True(SmartSessionTitleGenerator.IsDefaultTitle("欢迎使用 WorkFunny Desktop"));
        Assert.True(SmartSessionTitleGenerator.IsDefaultTitle("临时对话"));

        Assert.False(SmartSessionTitleGenerator.IsDefaultTitle("FunnyPMS 合同风险审查"));
        Assert.False(SmartSessionTitleGenerator.IsDefaultTitle("Custom Title"));
    }

    [Fact]
    public void Generate_StripsFillersAndExtractsAssistantTopicForVaguePrompts()
    {
        var direct = SmartSessionTitleGenerator.Generate("你好，请帮我分析一下销售合同违约责任条款吗？");
        Assert.DoesNotContain("你好", direct);
        Assert.DoesNotContain("请帮我", direct);
        Assert.Contains("销售合同违约责任条款", direct);

        var quoted = SmartSessionTitleGenerator.Generate("@[Quote] @[File: d:/repo/ChatWorkspace.vue] 优化流式输出速度");
        Assert.DoesNotContain("@[Quote]", quoted);
        Assert.Contains("ChatWorkspace.vue", quoted);

        var vagueWithReply = SmartSessionTitleGenerator.Generate(
            "看看",
            "好的，以下是我为您整理的：\n\n## 商业合同审核与风险批注\n\n1. 付款节点与违约金");
        Assert.Equal("商业合同审核与风险批注", vagueWithReply);

        var imageOnly = SmartSessionTitleGenerator.Generate("", attachmentNames: ["报价单_2026.png"]);
        Assert.Equal("报价单_2026 分析", imageOnly);
    }

    [Fact]
    public void ListSessions_BackfillsDefaultTitledSessionsWithMessages_WithoutTouchingCustomOrEmpty()
    {
        var db = new AppDatabase(Path.Combine(_tempDir, "titles.db"));
        var store = new DpapiTokenStore(Path.Combine(_tempDir, "tokens"));
        using var http = new HttpClient(new StubHandler());
        var cloudApi = new CloudApiClient(http, store);
        using var chat = new SseChatService(cloudApi, db: db, appDataRoot: _tempDir);

        // 1. Existing "新对话" with messages -> must be auto-titled.
        var sUnnamed = db.CreateSession("新对话", "gemini-4", null, null, WorkModes.Standard);
        db.InsertMessage(sUnnamed.Id, new ChatMessageDto("m1", "user", "请帮我写一个微信小程序登录页", DateTimeOffset.UtcNow, "gemini-4", false));
        db.InsertMessage(sUnnamed.Id, new ChatMessageDto("m2", "assistant", "## 微信小程序登录页实现方案\n...", DateTimeOffset.UtcNow.AddSeconds(1), "gemini-4", false));

        // 2. Existing custom-named session -> must NOT be overwritten.
        var sCustom = db.CreateSession("我的专属项目名称", "gemini-4", null, null, WorkModes.Standard);
        db.InsertMessage(sCustom.Id, new ChatMessageDto("m3", "user", "随便问个问题", DateTimeOffset.UtcNow, "gemini-4", false));

        // 3. Empty "新对话" with 0 messages -> must stay "新对话".
        var sEmpty = db.CreateSession("新对话", "gemini-4", null, null, WorkModes.Standard);

        var summaries = chat.ListSessions();
        var unnamedSummary = summaries.Single(s => s.Id == sUnnamed.Id);
        var customSummary = summaries.Single(s => s.Id == sCustom.Id);
        var emptySummary = summaries.Single(s => s.Id == sEmpty.Id);

        Assert.NotEqual("新对话", unnamedSummary.Title);
        Assert.Contains("微信小程序登录页", unnamedSummary.Title);
        Assert.Equal("我的专属项目名称", customSummary.Title);
        Assert.Equal("新对话", emptySummary.Title);
    }

    [Fact]
    public void BuildReferencedSessionsReminder_ResolvesByIdAndTitle_AndGuardsSelfOrMissing()
    {
        var db = new AppDatabase(Path.Combine(_tempDir, "refs.db"));
        var store = new DpapiTokenStore(Path.Combine(_tempDir, "tokens_refs"));
        using var http = new HttpClient(new StubHandler());
        var cloudApi = new CloudApiClient(http, store);
        using var chat = new SseChatService(cloudApi, db: db, appDataRoot: _tempDir);

        var target = db.CreateSession("小程序需求讨论", "gemini-4", null, null, WorkModes.Standard);
        db.InsertMessage(target.Id, new ChatMessageDto("rm1", "user", "我想做一个点餐小程序，包含扫码下单和积分抵扣", DateTimeOffset.UtcNow, "gemini-4", false));
        db.InsertMessage(target.Id, new ChatMessageDto("rm2", "assistant", "建议先拆分为商品目录、购物车与微信支付三个模块。", DateTimeOffset.UtcNow.AddSeconds(1), "gemini-4", false));

        var current = db.CreateSession("新对话", "gemini-4", null, null, WorkModes.Standard);

        // Positive 1: explicit (#id)
        var byId = chat.BuildReferencedSessionsReminder(current.Id, $"[参考历史会话: 小程序需求讨论 (#{target.Id})] 请继续补充数据库设计");
        Assert.NotNull(byId);
        Assert.Contains("<referenced_session", byId);
        Assert.Contains("扫码下单和积分抵扣", byId);
        Assert.Contains("商品目录、购物车与微信支付", byId);

        // Positive 2: legacy title-only format without (#id)
        var byTitle = chat.BuildReferencedSessionsReminder(current.Id, "[参考历史会话: 小程序需求讨论] 总结一下");
        Assert.NotNull(byTitle);
        Assert.Contains("扫码下单和积分抵扣", byTitle);

        // Negative: self-reference or missing session returns null
        Assert.Null(chat.BuildReferencedSessionsReminder(target.Id, $"[参考历史会话: 小程序需求讨论 (#{target.Id})]"));
        Assert.Null(chat.BuildReferencedSessionsReminder(current.Id, "[参考历史会话: 不存在的会话 (#missing-999)]"));
        Assert.Null(chat.BuildReferencedSessionsReminder(current.Id, "普通对话消息没有引用任何会话"));
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            });
    }
}
