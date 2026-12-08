using DocumentFormat.OpenXml.Packaging;
using WorkFunny.AgentEvals.Core;
using WorkFunny.AgentEvals.Graders;
using WorkFunny.AgentEvals.Harness;
using WorkFunny.Engine.Tools;
using Xunit;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace WorkFunny.AgentEvals.Suites;

public sealed class ContractReviewEvalTests
{
    [Fact]
    public async Task ContractReview_EndToEnd_RendersA2uiDashboard_AndProducesHighlightedCommentedRedlinedDocx()
    {
        var evalCase = new EvalCaseDefinition(
            Id: "CONTRACT-01",
            Title: "Contract review renders A2UI risk dashboard and outputs highlighted, commented, track-changed Word copy",
            Category: EvalCategory.Office,
            Pool: EvalPool.Regression,
            Prompt: "Review procurement-contract.docx as contract reviewer: render A2UI risk score dashboard and produce procurement-contract-reviewed.docx with highlights, native Word comments, and track changes.",
            FixtureFolderRelativePath: "Datasets/OFF-02",
            Options: new EvalExecutionOptions(UseSseChatService: false),
            BuildReplayScript: _ => new ReplaySseScript(
            [
                Wave4EvalRegistry.ToolStep(0, ("call_cr_1", "office_read", new { path = "procurement-contract.docx", mode = "content" })),
                Wave4EvalRegistry.ToolStep(1, ("call_cr_2", "render_a2ui", new
                {
                    surfaceId = "contract-risk-dashboard",
                    root = "root_col",
                    mode = "Strict",
                    components = new object[]
                    {
                        new { id = "root_col", type = "Column", children = new[] { "title_h", "score_prog", "summary_card" } },
                        new { id = "title_h", type = "Heading", props = new { text = "合同风险评估看板（78/100 高风险）", level = 2 } },
                        new { id = "score_prog", type = "Progress", props = new { value = 78, max = 100, label = "综合风险评分" } },
                        new { id = "summary_card", type = "Card", props = new { title = "核心结论：建议修订后签署", subtitle = "法律风险 1 项 · 商业/缺项风险 2 项" } }
                    }
                })),
                Wave4EvalRegistry.ToolStep(2, ("call_cr_3", "office_update_docx", new
                {
                    path = "procurement-contract.docx",
                    outputPath = "procurement-contract-reviewed.docx",
                    trackChanges = true,
                    author = "智能合同审查与批注专家",
                    replacements = new[]
                    {
                        new { find = "Net 60 days", replace = "Net 30 days", matchCase = true, wholeWord = false }
                    },
                    annotations = new object[]
                    {
                        new
                        {
                            find = "45 calendar days",
                            comment = "【高风险】交付周期过长，建议压缩至 30 个日历日并明确逾期违约金。",
                            riskLevel = "高"
                        },
                        new
                        {
                            find = "争议解决与管辖条款（缺失）",
                            comment = "【缺项风险】依据《民事诉讼法》第35条建议补充管辖法院条款。",
                            riskLevel = "高",
                            fallbackToFirstParagraph = true
                        }
                    }
                })),
                Wave4EvalRegistry.ToolStep(3, ("call_cr_4", "office_read", new { path = "procurement-contract-reviewed.docx", mode = "overview" })),
                Wave4EvalRegistry.FinalStep(4, "已完成合同双视角审查：综合风险分 78/100（高风险），已渲染 A2UI 看板并导出带红黄高亮、原生气泡批注及修订留痕的 procurement-contract-reviewed.docx。")
            ]),
            OutcomeGraders:
            [
                new WordDocumentOutcomeGrader(
                    "procurement-contract-reviewed.docx",
                    requiredParagraphSubstrings: ["Net 30 days"],
                    requireTrackChanges: true,
                    expectedTrackChangesAuthor: "智能合同审查与批注专家",
                    requireComments: true,
                    runOfficeTier1Audit: true),
                new DelegateOutcomeGrader("HighlightsAndOriginalPreserved", trial =>
                {
                    var reviewedPath = WorkspaceFileTools.ResolvePath(trial.Context.WorkspaceDir, "procurement-contract-reviewed.docx");
                    var originalPath = WorkspaceFileTools.ResolvePath(trial.Context.WorkspaceDir, "procurement-contract.docx");
                    if (!File.Exists(reviewedPath))
                    {
                        var exMsg = trial.UnhandledException?.ToString() ?? "none";
                        var toolSummary = string.Join(" | ", trial.ToolTraces.Select(t => $"{t.ToolName}:{t.Status}"));
                        return new GraderResult("HighlightsAndOriginalPreserved", "Outcome", false, 0.0,
                            $"Missing reviewed docx. ex={exMsg}; tools={toolSummary}");
                    }
                    using var reviewed = WordprocessingDocument.Open(reviewedPath, false);
                    var hasRedHighlight = reviewed.MainDocumentPart!.Document!.Body!
                        .Descendants<W.Highlight>()
                        .Any(h => h.Val?.Value == W.HighlightColorValues.Red);
                    using var original = WordprocessingDocument.Open(originalPath, false);
                    var originalUntouched = original.MainDocumentPart!.Document!.Body!.InnerText.Contains("Net 60 days", StringComparison.Ordinal)
                        && original.MainDocumentPart.WordprocessingCommentsPart is null;
                    var ok = hasRedHighlight && originalUntouched;
                    return new GraderResult("HighlightsAndOriginalPreserved", "Outcome", ok, ok ? 1.0 : 0.0,
                        ok ? "Red highlight applied on reviewed copy and original contract remained untouched."
                           : $"hasRedHighlight={hasRedHighlight}, originalUntouched={originalUntouched}");
                })
            ],
            TranscriptGraders: Wave4EvalRegistry.StandardTranscriptGraders(
                maxSteps: 6,
                requiredSucceededTools: ["office_read", "render_a2ui", "office_update_docx"],
                checkMultiStepCache: true),
            RubricCriteria:
            [
                new RubricCriterion("a2ui-and-redline", "Renders valid A2UI risk dashboard and outputs commented/highlighted/track-changed docx.", 1.0)
            ],
            BaselineExpectation: new EvalBaselineExpectation(MaxAvgSteps: 5, MaxAvgCredits: 3.0, MinCacheHitRate: 0.50));

        using var runner = new EvalRunner();
        var result = await runner.EvaluateCaseAsync(
            evalCase,
            trials: 1,
            modeOverride: EvalRunMode.Replay,
            rubricGrader: new DeterministicAndLlmRubricGrader(),
            cleanupAfterGrading: true);

        Assert.Single(result.Trials);
        Assert.True(result.Trials[0].Passed,
            string.Join(" | ", result.Trials[0].GraderResults.Where(g => !g.Passed).Select(g => $"{g.GraderName}:{g.Summary}")));
    }
}
