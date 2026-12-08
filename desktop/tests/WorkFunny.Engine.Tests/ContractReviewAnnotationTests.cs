using DocumentFormat.OpenXml.Packaging;
using Microsoft.Data.Sqlite;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Extensions;
using WorkFunny.Engine.Office;
using WorkFunny.Engine.Storage;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace WorkFunny.Engine.Tests;

public sealed class ContractReviewAnnotationTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wf_contract_{Guid.NewGuid():N}");

    public ContractReviewAnnotationTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore transient cleanup locks.
        }
    }

    private string CreateSampleContractDocx(string fileName = "software-contract-traps.docx")
    {
        var path = Path.Combine(_tempDir, fileName);
        using var doc = WordprocessingDocument.Create(path, DocumentFormat.OpenXml.WordprocessingDocumentType.Document);
        var mainPart = doc.AddMainDocumentPart();
        var body = new W.Body();

        body.AppendChild(new W.Paragraph(new W.Run(new W.Text("软件技术开发合同（测试埋雷样本）"))));

        // Cross-run split clause (amount mismatch trap)
        var pAmount = new W.Paragraph();
        pAmount.AppendChild(new W.Run(new W.Text("第一条 合同金额：本项目总价款为人民币")));
        pAmount.AppendChild(new W.Run(new W.Text("¥100,000.00（大写：壹佰万元整）")));
        pAmount.AppendChild(new W.Run(new W.Text("。")));
        body.AppendChild(pAmount);

        // Missing silent acceptance trap
        body.AppendChild(new W.Paragraph(new W.Run(
            new W.Text("第二条 付款与验收：甲方验收合格后支付尾款30%，未约定静默验收期限。"))));

        // Uncapped indirect damages + background IP grab
        body.AppendChild(new W.Paragraph(new W.Run(
            new W.Text("第三条 违约与知识产权：乙方违约应赔偿甲方全部直接及间接预期利润损失；乙方所有既有底层框架与定制成果知识产权均归甲方所有。"))));

        // Table cell with full-width punctuation & extra spaces for fuzzy matching
        var table = new W.Table(
            new W.TableProperties(),
            new W.TableGrid(new W.GridColumn { Width = "9000" }));
        var row = new W.TableRow();
        var cell = new W.TableCell(new W.Paragraph(new W.Run(
            new W.Text("第四条 自动续约（SaaS）：到期自动续费且不设取消期。"))));
        row.AppendChild(cell);
        table.AppendChild(row);
        body.AppendChild(table);

        mainPart.Document = new W.Document(body);
        mainPart.Document.Save();
        return path;
    }

    [Fact]
    public void Update_AppliesCrossRunHighlights_NativeComments_AndTrackChanges_WithZeroTier1Errors()
    {
        var srcPath = CreateSampleContractDocx();
        var outPath = Path.Combine(_tempDir, "software-contract-redlined.docx");

        var updater = new OfficeDocxUpdater();
        var res = updater.Update(new DocxUpdateRequest(
            Path: srcPath,
            OutputPath: outPath,
            TrackChanges: true,
            Author: "法务审查官",
            Replacements:
            [
                new DocxTextReplacement("未约定静默验收期限", "甲方收到验收申请后5个工作日内未书面异议即视为验收通过")
            ],
            Annotations:
            [
                new DocxAnnotationOp(
                    Find: "¥100,000.00（大写：壹佰万元整）",
                    Comment: "【高风险】大小写金额严重不一致（10万 vs 100万），请核对并统一。",
                    RiskLevel: "高"),
                new DocxAnnotationOp(
                    Find: "乙方违约应赔偿甲方全部直接及间接预期利润损失",
                    Comment: "【高风险】依据《民法典》第584条及商业惯例，应排除间接损失并设置合同总额100%赔偿上限。",
                    HighlightColor: "red"),
                new DocxAnnotationOp(
                    Find: "第四条 自动续约(SaaS): 到期自动续费且不设取消期。",
                    Comment: "【中风险】建议改为到期前30日书面确认续约。",
                    RiskLevel: "中"),
                new DocxAnnotationOp(
                    Find: "不存在的争议解决条款",
                    Comment: "【缺项风险】合同缺少争议解决与管辖法院条款（《民事诉讼法》第35条），建议补充。",
                    RiskLevel: "高",
                    FallbackToFirstParagraph: true)
            ]));

        Assert.Equal(outPath, res.OutputPath);
        Assert.Equal(1, res.ReplacementsApplied);
        Assert.Equal(4, res.AnnotationsApplied);

        // Tier-1 OpenXmlValidator must pass with 0 errors
        var audit = new OfficeDeliverableAuditor().AuditTier1(outPath);
        Assert.DoesNotContain(audit.Issues, i => string.Equals(i.Severity, "error", StringComparison.OrdinalIgnoreCase));

        using var doc = WordprocessingDocument.Open(outPath, isEditable: false);
        var body = doc.MainDocumentPart!.Document!.Body!;
        var comments = doc.MainDocumentPart.WordprocessingCommentsPart?.Comments?.Elements<W.Comment>().ToList();
        Assert.NotNull(comments);
        Assert.Equal(4, comments!.Count);
        Assert.All(comments, c => Assert.Equal("法务审查官", c.Author?.Value));
        Assert.Contains(comments, c => c.InnerText.Contains("大小写金额严重不一致", StringComparison.Ordinal));
        Assert.Contains(comments, c => c.InnerText.Contains("《民法典》第584条", StringComparison.Ordinal));
        Assert.Contains(comments, c => c.InnerText.Contains("缺项风险", StringComparison.Ordinal));

        var highlights = body.Descendants<W.Highlight>().ToList();
        Assert.Contains(highlights, h => h.Val?.Value == W.HighlightColorValues.Red);
        Assert.Contains(highlights, h => h.Val?.Value == W.HighlightColorValues.Yellow);

        // Verify prefix "第一条 合同金额：本项目总价款为人民币" was NOT highlighted when targeting only the amount span
        var amountRun = body.Descendants<W.Run>()
            .First(r => r.InnerText.Contains("第一条 合同金额", StringComparison.Ordinal));
        Assert.Null(amountRun.RunProperties?.Highlight);

        // Verify TrackChanges coexists cleanly
        Assert.NotEmpty(body.Descendants<W.InsertedRun>());
        Assert.NotEmpty(body.Descendants<W.DeletedRun>());
        Assert.Equal(4, body.Descendants<W.CommentRangeStart>().Count());
        Assert.Equal(4, body.Descendants<W.CommentRangeEnd>().Count());
    }

    [Fact]
    public void Update_UnmatchedAnnotationWithoutFallback_RecordsUnmatchedAndKeepsDocValid()
    {
        var srcPath = CreateSampleContractDocx("unmatched.docx");
        var outPath = Path.Combine(_tempDir, "unmatched-out.docx");

        var res = new OfficeDocxUpdater().Update(new DocxUpdateRequest(
            Path: srcPath,
            OutputPath: outPath,
            Annotations:
            [
                new DocxAnnotationOp(
                    Find: "完全不存在的条款文本XYZ",
                    Comment: "不应挂接",
                    RiskLevel: "低",
                    FallbackToFirstParagraph: false)
            ]));

        Assert.Equal(0, res.AnnotationsApplied);
        Assert.Contains(res.Details, d => d.Contains("Unmatched", StringComparison.OrdinalIgnoreCase));

        var audit = new OfficeDeliverableAuditor().AuditTier1(outPath);
        Assert.DoesNotContain(audit.Issues, i => string.Equals(i.Severity, "error", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Update_EmptyAnnotationFindWithoutFallback_ThrowsArgumentException()
    {
        var srcPath = CreateSampleContractDocx("empty-find.docx");
        Assert.Throws<ArgumentException>(() => new OfficeDocxUpdater().Update(new DocxUpdateRequest(
            Path: srcPath,
            Annotations: [new DocxAnnotationOp(Find: "   ", Comment: "bad", FallbackToFirstParagraph: false)])));
    }

    [Fact]
    public void ContractReviewPackAndSeed_AreAlignedAndInstallRecommendedSkill()
    {
        var pack = BuiltInCapabilityPacks.FindById(BuiltInCapabilityPacks.BusinessContractReviewId);
        Assert.NotNull(pack);
        Assert.Contains(pack!.QuickCommands, q => q.SlashCommand == "/contract-audit");
        Assert.Contains(pack.QuickCommands, q => q.SlashCommand == "/contract-redline");
        Assert.Contains(pack.QuickCommands, q => q.SlashCommand == "/contract-missing-check");

        var expert = Assert.Single(pack!.Experts);
        Assert.Contains("spawn_subagent", expert.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("【合同出处】", expert.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("【依据出处】", expert.SystemPrompt, StringComparison.Ordinal);

        var skill = pack.Skills.FirstOrDefault(s => s.Name == "contract-review-clauses");
        Assert.NotNull(skill);
        Assert.Contains("render_a2ui", skill!.Body, StringComparison.Ordinal);
        Assert.Contains("依据出处", skill.Body, StringComparison.Ordinal);
        Assert.Contains("office_update_docx", skill.Body, StringComparison.Ordinal);
        Assert.Contains("《民法典》第 496 条", skill.Body, StringComparison.Ordinal);

        var dbPath = Path.Combine(_tempDir, "app.db");
        var skillsRoot = Path.Combine(_tempDir, "skills");
        using var db = new AppDatabase(dbPath);
        var skills = new SkillLoader(skillsRoot);
        var experts = new ExpertManager(db, skills);

        var installed = experts.InstallSeedExpert("seed-legal-contract-review");
        Assert.Contains("contract-review-clauses", installed.EnabledSkills);
        Assert.Contains(skills.ListSkills(), s => s.Name == "contract-review-clauses");
    }
}
