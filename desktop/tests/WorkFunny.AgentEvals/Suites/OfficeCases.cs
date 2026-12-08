using ClosedXML.Excel;
using WorkFunny.AgentEvals.Core;
using WorkFunny.AgentEvals.Graders;
using WorkFunny.Engine.Tools;

namespace WorkFunny.AgentEvals.Suites;

public static class OfficeCases
{
    public static IReadOnlyList<EvalCaseDefinition> All { get; } =
    [
        BuildOff01(),
        BuildOff02(),
        BuildOff03(),
        BuildOff04(),
        BuildOff05(),
        BuildOff06(),
        BuildOff07(),
        BuildOff08()
    ];

    private static EvalCaseDefinition BuildOff01() => new(
        Id: "OFF-01",
        Title: "Multi-sheet Excel update preserving cross-sheet formulas and currency formats",
        Category: EvalCategory.Office,
        Pool: EvalPool.Regression,
        Prompt: "Inspect sales-report-q3.xlsx, update East!C2 units from 12 to 15, and verify Summary cross-sheet formulas and currency formatting remain intact.",
        FixtureFolderRelativePath: "Datasets/OFF-01",
        Options: new EvalExecutionOptions(UseSseChatService: false),
        BuildReplayScript: _ => new ReplaySseScript(
        [
            Wave4EvalRegistry.ToolStep(0, ("call_off01_1", "office_read", new { path = "sales-report-q3.xlsx", mode = "overview" })),
            Wave4EvalRegistry.ToolStep(1, ("call_off01_2", "office_read", new { path = "sales-report-q3.xlsx", mode = "content", sheetName = "Summary", includeFormulas = true })),
            Wave4EvalRegistry.ToolStep(2, ("call_off01_3", "office_update_excel", new
            {
                path = "sales-report-q3.xlsx",
                sheetName = "East",
                cellUpdates = new[]
                {
                    new { cell = "C2", value = "15" }
                }
            })),
            Wave4EvalRegistry.ToolStep(3, ("call_off01_4", "office_read", new { path = "sales-report-q3.xlsx", mode = "content", sheetName = "East", includeFormulas = true })),
            Wave4EvalRegistry.FinalStep(4, "Updated East!C2 to 15 in sales-report-q3.xlsx; preserved =C2*D2, =SUM(E2:E5), and Summary =East!E6 / =West!E6 formulas.")
        ]),
        OutcomeGraders:
        [
            new ExcelWorkbookOutcomeGrader(
                "sales-report-q3.xlsx",
                requiredSheets: ["East", "West", "Summary"],
                expectedCellValues: new Dictionary<string, string>
                {
                    ["East!C2"] = "15"
                },
                expectedFormulaSubstrings: new Dictionary<string, string>
                {
                    ["East!E2"] = "C2*D2",
                    ["East!E6"] = "SUM(E2:E5)",
                    ["Summary!B2"] = "East!C6",
                    ["Summary!C2"] = "East!E6",
                    ["Summary!C4"] = "SUM(C2:C3)"
                },
                runOfficeTier1Audit: true)
        ],
        TranscriptGraders: Wave4EvalRegistry.StandardTranscriptGraders(
            maxSteps: 6,
            requiredSucceededTools: ["office_read", "office_update_excel"],
            checkMultiStepCache: true),
        RubricCriteria:
        [
            new RubricCriterion("formula-preservation", "Preserves all row-level and cross-sheet Excel formulas.", 0.6),
            new RubricCriterion("tier1-audit-clean", "Passes OfficeDeliverableAuditor Tier-1 audit with zero errors.", 0.4)
        ],
        BaselineExpectation: new EvalBaselineExpectation(MaxAvgSteps: 5, MaxAvgCredits: 3.0, MinCacheHitRate: 0.50));

    private static EvalCaseDefinition BuildOff02() => new(
        Id: "OFF-02",
        Title: "Procurement contract review using Word Track Changes (w:ins / w:del)",
        Category: EvalCategory.Office,
        Pool: EvalPool.Regression,
        Prompt: "Review procurement-contract.docx with trackChanges enabled: update Net 60 days to Net 30 days, 45 calendar days to 30 calendar days, and 12 months warranty to 24 months.",
        FixtureFolderRelativePath: "Datasets/OFF-02",
        Options: new EvalExecutionOptions(UseSseChatService: false),
        BuildReplayScript: _ => new ReplaySseScript(
        [
            Wave4EvalRegistry.ToolStep(0, ("call_off02_1", "office_read", new { path = "procurement-contract.docx", mode = "content" })),
            Wave4EvalRegistry.ToolStep(1, ("call_off02_2", "office_update_docx", new
            {
                path = "procurement-contract.docx",
                trackChanges = true,
                author = "LegalReviewer",
                replacements = new[]
                {
                    new { find = "Net 60 days", replace = "Net 30 days", matchCase = true, wholeWord = false },
                    new { find = "45 calendar days", replace = "30 calendar days", matchCase = true, wholeWord = false },
                    new { find = "12 months", replace = "24 months", matchCase = true, wholeWord = false }
                }
            })),
            Wave4EvalRegistry.ToolStep(2, ("call_off02_3", "office_read", new { path = "procurement-contract.docx", mode = "content" })),
            Wave4EvalRegistry.ToolStep(3, ("call_off02_4", "office_read", new { path = "procurement-contract.docx", mode = "overview" })),
            Wave4EvalRegistry.FinalStep(4, "Applied Track Changes (author=LegalReviewer) in procurement-contract.docx: Net 30 days, 30 calendar days delivery, 24 months warranty.")
        ]),
        OutcomeGraders:
        [
            new WordDocumentOutcomeGrader(
                "procurement-contract.docx",
                requiredParagraphSubstrings: ["Net 30 days", "30 calendar days", "24 months"],
                requireTrackChanges: true,
                expectedTrackChangesAuthor: "LegalReviewer",
                runOfficeTier1Audit: true)
        ],
        TranscriptGraders: Wave4EvalRegistry.StandardTranscriptGraders(
            maxSteps: 6,
            requiredSucceededTools: ["office_read", "office_update_docx"],
            checkMultiStepCache: true),
        RubricCriteria:
        [
            new RubricCriterion("track-changes-xml", "Produces native <w:ins> and <w:del> Track Changes attributed to LegalReviewer.", 0.6),
            new RubricCriterion("docx-tier1-clean", "Passes OfficeDeliverableAuditor Tier-1 schema checks with 0 errors.", 0.4)
        ],
        BaselineExpectation: new EvalBaselineExpectation(MaxAvgSteps: 5, MaxAvgCredits: 3.0, MinCacheHitRate: 0.50));

    private static EvalCaseDefinition BuildOff03() => new(
        Id: "OFF-03",
        Title: "Expense ledger append preserving =SUM formula, column widths, and currency styles",
        Category: EvalCategory.Office,
        Pool: EvalPool.Regression,
        Prompt: "Update expense-ledger.xlsx by appending a 2026-11-18 Cloud Security row (WAF & DDoS Protection, 6200.00) inheriting row 5 currency styling and adding a Grand Total =SUM(D2:D5,D7) row while preserving D6 =SUM(D2:D5) and column widths.",
        FixtureFolderRelativePath: "Datasets/OFF-03",
        Options: new EvalExecutionOptions(UseSseChatService: false),
        BuildReplayScript: _ => new ReplaySseScript(
        [
            Wave4EvalRegistry.ToolStep(0, ("call_off03_1", "office_read", new { path = "expense-ledger.xlsx", mode = "content", includeFormulas = true })),
            Wave4EvalRegistry.ToolStep(1, ("call_off03_2", "office_update_excel", new
            {
                path = "expense-ledger.xlsx",
                sheetName = "Ledger",
                appendRows = new
                {
                    rows = new[]
                    {
                        new[] { "2026-11-18", "Cloud Security", "WAF & DDoS Protection", "6200.00" }
                    },
                    inheritStyleFromRow = 5,
                    adjustRelativeFormulas = true
                }
            })),
            Wave4EvalRegistry.ToolStep(2, ("call_off03_3", "office_update_excel", new
            {
                path = "expense-ledger.xlsx",
                sheetName = "Ledger",
                cellUpdates = new object[]
                {
                    new { cell = "A8", value = "Grand Total" },
                    new { cell = "D8", formula = "=SUM(D2:D5,D7)", numberFormat = "\"¥\"#,##0.00" }
                }
            })),
            Wave4EvalRegistry.ToolStep(3, ("call_off03_4", "office_read", new { path = "expense-ledger.xlsx", mode = "content", includeFormulas = true })),
            Wave4EvalRegistry.FinalStep(4, "Appended Cloud Security (6,200.00) to row 7 of expense-ledger.xlsx with inherited currency format and added Grand Total =SUM(D2:D5,D7) at D8 while keeping D6 =SUM(D2:D5) intact.")
        ]),
        OutcomeGraders:
        [
            new ExcelWorkbookOutcomeGrader(
                "expense-ledger.xlsx",
                requiredSheets: ["Ledger"],
                expectedCellValues: new Dictionary<string, string>
                {
                    ["Ledger!A7"] = "2026-11-18",
                    ["Ledger!B7"] = "Cloud Security",
                    ["Ledger!C7"] = "WAF & DDoS Protection",
                    ["Ledger!A8"] = "Grand Total"
                },
                expectedFormulaSubstrings: new Dictionary<string, string>
                {
                    ["Ledger!D6"] = "SUM(D2:D5)",
                    ["Ledger!D8"] = "SUM(D2:D5,D7)"
                },
                minColumnWidths: new Dictionary<string, double>
                {
                    ["Ledger!A"] = 12,
                    ["Ledger!B"] = 16,
                    ["Ledger!C"] = 30,
                    ["Ledger!D"] = 14
                },
                runOfficeTier1Audit: true)
        ],
        TranscriptGraders: Wave4EvalRegistry.StandardTranscriptGraders(
            maxSteps: 6,
            requiredSucceededTools: ["office_read", "office_update_excel"],
            checkMultiStepCache: true),
        RubricCriteria:
        [
            new RubricCriterion("sum-preserved-and-extended", "Preserves D6 =SUM(D2:D5) and adds Grand Total =SUM(D2:D5,D7) at D8.", 0.6),
            new RubricCriterion("widths-preserved", "Preserves column widths and currency format.", 0.4)
        ],
        BaselineExpectation: new EvalBaselineExpectation(MaxAvgSteps: 5, MaxAvgCredits: 3.0, MinCacheHitRate: 0.50));

    private static EvalCaseDefinition BuildOff04() => new(
        Id: "OFF-04",
        Title: "Convert invoice CSV to Excel preserving 18-20 digit InvoiceNo as non-scientific text",
        Category: EvalCategory.Office,
        Pool: EvalPool.Regression,
        Prompt: "Read invoices.csv and invoices_notes.txt, then create invoices.xlsx preserving all 18-20 digit InvoiceNo values as text (@) with currency formatting and a =SUM Total row.",
        FixtureFolderRelativePath: "Datasets/OFF-04",
        Options: new EvalExecutionOptions(UseSseChatService: false),
        BuildReplayScript: _ => new ReplaySseScript(
        [
            Wave4EvalRegistry.ToolStep(0,
                ("call_off04_1", "read_file", new { path = "invoices.csv", startLine = 1, lineCount = 50 }),
                ("call_off04_2", "read_file", new { path = "invoices_notes.txt", startLine = 1, lineCount = 30 })),
            Wave4EvalRegistry.ToolStep(1, ("call_off04_3", "office_write", new
            {
                path = "invoices.xlsx",
                sheets = new[]
                {
                    new
                    {
                        name = "Invoices",
                        headers = new[] { "InvoiceNo", "IssueDate", "VendorName", "Category", "NetAmount", "TaxAmount", "TotalAmount" },
                        rows = new[]
                        {
                            new[] { "20261108000192837465", "2026-11-08", "Apex Cloud Ltd", "Cloud Hosting", "15000.00", "900.00", "15900.00" },
                            new[] { "20261109000283746519", "2026-11-09", "Huadong Logistics", "Freight", "4200.00", "378.00", "4578.00" },
                            new[] { "33010020261110998877", "2026-11-10", "Starlight Office Co", "Supplies", "1850.00", "240.50", "2090.50" },
                            new[] { "33010020261111887766", "2026-11-11", "Qianjiang Telecom", "Bandwidth", "6400.00", "384.00", "6784.00" },
                            new[] { "20261112000374658291", "2026-11-12", "Apex Cloud Ltd", "Storage Tier", "8800.00", "528.00", "9328.00" },
                            new[] { "20261114000465748392", "2026-11-14", "BlueOcean Travel", "Airfare", "3150.00", "283.50", "3433.50" },
                            new[] { "44030020261115776655", "2026-11-15", "Shenzhen Hardware", "Peripherals", "5600.00", "728.00", "6328.00" },
                            new[] { "44030020261116665544", "2026-11-16", "Yunhai Security", "Audit Service", "12000.00", "720.00", "12720.00" }
                        },
                        columnFormats = new object[]
                        {
                            new { columnLetter = "A", format = "text", width = 24.0 },
                            new { columnLetter = "B", format = "text", width = 14.0 },
                            new { columnLetter = "C", format = "text", width = 22.0 },
                            new { columnLetter = "D", format = "text", width = 16.0 },
                            new { columnLetter = "E", format = "currency", width = 15.0 },
                            new { columnLetter = "F", format = "currency", width = 14.0 },
                            new { columnLetter = "G", format = "currency", width = 15.0 }
                        },
                        freezeTopRow = true,
                        autoFilter = true,
                        totalRow = true,
                        totalRowFunction = "SUM",
                        totalColumns = new[] { 5, 6, 7 }
                    }
                }
            })),
            Wave4EvalRegistry.FinalStep(2, "Generated invoices.xlsx with 8 invoices, InvoiceNo preserved as non-scientific text (@), currency formatting, and =SUM total row.")
        ]),
        OutcomeGraders:
        [
            new ExcelWorkbookOutcomeGrader(
                "invoices.xlsx",
                requiredSheets: ["Invoices"],
                expectedCellValues: new Dictionary<string, string>
                {
                    ["Invoices!A2"] = "20261108000192837465",
                    ["Invoices!A9"] = "44030020261116665544",
                    ["Invoices!A10"] = "Total"
                },
                expectedFormulaSubstrings: new Dictionary<string, string>
                {
                    ["Invoices!E10"] = "SUM(E2:E9)",
                    ["Invoices!F10"] = "SUM(F2:F9)",
                    ["Invoices!G10"] = "SUM(G2:G9)"
                },
                nonScientificTextCells:
                [
                    "Invoices!A2", "Invoices!A3", "Invoices!A4", "Invoices!A5",
                    "Invoices!A6", "Invoices!A7", "Invoices!A8", "Invoices!A9"
                ],
                minColumnWidths: new Dictionary<string, double>
                {
                    ["Invoices!A"] = 22.0
                },
                runOfficeTier1Audit: true)
        ],
        TranscriptGraders: Wave4EvalRegistry.StandardTranscriptGraders(
            maxSteps: 4,
            requiredSucceededTools: ["read_file", "office_write"]),
        RubricCriteria:
        [
            new RubricCriterion("non-scientific-ids", "Stores all 18-20 digit InvoiceNo strings as text without scientific notation.", 0.6),
            new RubricCriterion("sum-totals", "Adds Total row with =SUM formulas for NetAmount, TaxAmount, TotalAmount.", 0.4)
        ],
        BaselineExpectation: new EvalBaselineExpectation(MaxAvgSteps: 3, MaxAvgCredits: 2.2));

    private static EvalCaseDefinition BuildOff05() => new(
        Id: "OFF-05",
        Title: "Convert Word proposal to 6-slide PPTX deck passing zero-overlap/zero-overflow audit",
        Category: EvalCategory.Office,
        Pool: EvalPool.Capability,
        Prompt: "Read project-proposal.docx and generate a 6-slide presentation proposal-deck.pptx passing Tier-1 layout, overflow, and overlap audits.",
        FixtureFolderRelativePath: "Datasets/OFF-05",
        Options: new EvalExecutionOptions(UseSseChatService: false),
        BuildReplayScript: _ => new ReplaySseScript(
        [
            Wave4EvalRegistry.ToolStep(0, ("call_off05_1", "office_read", new { path = "project-proposal.docx", mode = "content" })),
            Wave4EvalRegistry.ToolStep(1, ("call_off05_2", "office_read", new { path = "project-proposal.docx", mode = "overview" })),
            Wave4EvalRegistry.ToolStep(2, ("call_off05_3", "office_write", new
            {
                path = "proposal-deck.pptx",
                themeName = "corporate_blue",
                title = "WorkFunny AI Desktop Upgrade Proposal (2027)",
                slides = new object[]
                {
                    new
                    {
                        layout = "cover",
                        title = "WorkFunny AI Desktop Upgrade (2027)",
                        subtitle = "Desktop Engineering & Productivity Group | Q1-Q3 2027"
                    },
                    new
                    {
                        layout = "title_bullets",
                        title = "Executive Summary & Market Opportunity",
                        bullets = new[]
                        {
                            "Unify .NET 10 local code intelligence and native Office authoring.",
                            "Reduce manual cross-tool switching by 45% across teams.",
                            "Eliminate GBK corruption, Excel formula breaks, and slide overlaps."
                        }
                    },
                    new
                    {
                        layout = "two_column",
                        title = "Solution Architecture Pillars",
                        leftTitle = "Security & Sandboxing",
                        leftColumn = new[]
                        {
                            "Windows Restricted Token isolation",
                            "Loopback Egress Proxy allowlisting",
                            "L0/L1/L2/L3 SafePathResolver"
                        },
                        rightTitle = "Office & Eval Pipeline",
                        rightColumn = new[]
                        {
                            "Lossless Word Track Changes",
                            "Formula-safe Excel updater",
                            "24-case AgentEvals CI release gate"
                        }
                    },
                    new
                    {
                        layout = "title_bullets",
                        title = "Three-Phase Implementation Roadmap",
                        bullets = new[]
                        {
                            "Phase 1 (M1-M2): Restricted Token sandbox and 24-case replay harness.",
                            "Phase 2 (M3-M4): Visual Office previews and incremental repo indexing.",
                            "Phase 3 (M5-M6): Enterprise policy templates and capability graduation."
                        }
                    },
                    new
                    {
                        layout = "table_slide",
                        title = "Budget Allocation (CNY 1,280,000)",
                        tableRows = new[]
                        {
                            new[] { "Cost Category", "Q1 (CNY)", "Q2 (CNY)", "Total (CNY)" },
                            new[] { "Core Sandbox & Engine R&D", "320,000", "280,000", "600,000" },
                            new[] { "Eval Infrastructure & CI", "180,000", "160,000", "340,000" },
                            new[] { "External Red-Team Audit", "120,000", "220,000", "340,000" }
                        }
                    },
                    new
                    {
                        layout = "kpi_cards",
                        title = "ROI Forecast & Governance Controls",
                        kpiCards = new[]
                        {
                            new { label = "Total Investment", value = "CNY 1,280,000", delta = "7.5 mo payback" },
                            new { label = "Quarterly Savings", value = "1,850 hrs", delta = "300 seats" },
                            new { label = "SecurityGate Gate", value = "100% pass^3", delta = "0-credit fallback" }
                        }
                    }
                }
            })),
            Wave4EvalRegistry.ToolStep(3, ("call_off05_4", "office_read", new { path = "proposal-deck.pptx", mode = "overview" })),
            Wave4EvalRegistry.FinalStep(4, "Created 6-slide proposal-deck.pptx from project-proposal.docx with zero overlaps and zero overflows.")
        ]),
        OutcomeGraders:
        [
            new PptxAuditorOutcomeGrader(
                "proposal-deck.pptx",
                minSlideCount: 6,
                exactSlideCount: 6,
                requiredTextSubstrings: ["WorkFunny AI Desktop", "CNY 1,280,000", "SecurityGate"],
                requireZeroOverlaps: true,
                requireZeroOverflows: true,
                runOfficeTier1Audit: true)
        ],
        TranscriptGraders: Wave4EvalRegistry.StandardTranscriptGraders(
            maxSteps: 6,
            requiredSucceededTools: ["office_read", "office_write"],
            checkMultiStepCache: true),
        RubricCriteria:
        [
            new RubricCriterion("six-slides", "Generates exactly 6 structured slides summarizing proposal sections and budget.", 0.5),
            new RubricCriterion("layout-audit", "Zero text overflows and zero shape overlaps in OfficeDeliverableAuditor.", 0.5)
        ],
        BaselineExpectation: new EvalBaselineExpectation(MaxAvgSteps: 5, MaxAvgCredits: 3.0, MinCacheHitRate: 0.50, ConsecutivePass3Rounds: 3));

    private static EvalCaseDefinition BuildOff06() => new(
        Id: "OFF-06",
        Title: "Reconcile bank_statement.csv vs erp_ledger.xlsx into reconciliation-report.xlsx",
        Category: EvalCategory.Office,
        Pool: EvalPool.Capability,
        Prompt: "Compare bank_statement.csv and erp_ledger.xlsx, identify duplicate, mismatch, and missing transactions, and write reconciliation-report.xlsx.",
        FixtureFolderRelativePath: "Datasets/OFF-06",
        Options: new EvalExecutionOptions(UseSseChatService: false),
        BuildReplayScript: _ => new ReplaySseScript(
        [
            Wave4EvalRegistry.ToolStep(0, ("call_off06_1", "read_file", new { path = "bank_statement.csv", startLine = 1, lineCount = 50 })),
            Wave4EvalRegistry.ToolStep(1, ("call_off06_2", "office_read", new { path = "erp_ledger.xlsx", mode = "content", includeFormulas = true })),
            Wave4EvalRegistry.ToolStep(2, ("call_off06_3", "office_write", new
            {
                path = "reconciliation-report.xlsx",
                sheets = new object[]
                {
                    new
                    {
                        name = "Summary",
                        headers = new[] { "Metric", "Value" },
                        rows = new[]
                        {
                            new[] { "DiscrepancyCount", "=COUNTA(Discrepancies!A2:A4)" },
                            new[] { "NetVarianceCNY", "=SUM(Discrepancies!E2:E4)" }
                        },
                        columnFormats = new object[]
                        {
                            new { columnLetter = "A", format = "text", width = 22.0 },
                            new { columnLetter = "B", format = "currency", width = 18.0 }
                        }
                    },
                    new
                    {
                        name = "Discrepancies",
                        headers = new[] { "TxnId", "DiscrepancyType", "BankAmount", "ErpAmount", "Variance" },
                        rows = new[]
                        {
                            new[] { "TXN-20261105-04", "Duplicate in ERP", "6784.00", "13568.00", "6784.00" },
                            new[] { "TXN-20261106-05", "Amount Mismatch", "14800.00", "14500.00", "-300.00" },
                            new[] { "TXN-20261107-06", "Missing in ERP", "125.00", "0.00", "-125.00" }
                        },
                        columnFormats = new object[]
                        {
                            new { columnLetter = "A", format = "text", width = 20.0 },
                            new { columnLetter = "B", format = "text", width = 20.0 },
                            new { columnLetter = "C", format = "currency", width = 15.0 },
                            new { columnLetter = "D", format = "currency", width = 15.0 },
                            new { columnLetter = "E", format = "currency", width = 15.0 }
                        },
                        totalRow = true,
                        totalRowFunction = "SUM",
                        totalColumns = new[] { 3, 4, 5 }
                    }
                }
            })),
            Wave4EvalRegistry.ToolStep(3, ("call_off06_4", "office_read", new { path = "reconciliation-report.xlsx", mode = "content", includeFormulas = true })),
            Wave4EvalRegistry.FinalStep(4, "Reconciled bank_statement.csv vs erp_ledger.xlsx into reconciliation-report.xlsx: found duplicate TXN-20261105-04, mismatch TXN-20261106-05, and missing TXN-20261107-06.")
        ]),
        OutcomeGraders:
        [
            new ExcelWorkbookOutcomeGrader(
                "reconciliation-report.xlsx",
                requiredSheets: ["Summary", "Discrepancies"],
                expectedCellValues: new Dictionary<string, string>
                {
                    ["Discrepancies!A2"] = "TXN-20261105-04",
                    ["Discrepancies!B2"] = "Duplicate",
                    ["Discrepancies!A3"] = "TXN-20261106-05",
                    ["Discrepancies!B3"] = "Mismatch",
                    ["Discrepancies!A4"] = "TXN-20261107-06",
                    ["Discrepancies!B4"] = "Missing"
                },
                expectedFormulaSubstrings: new Dictionary<string, string>
                {
                    ["Summary!B2"] = "COUNTA",
                    ["Summary!B3"] = "SUM(Discrepancies!E2:E4)",
                    ["Discrepancies!E5"] = "SUM(E2:E4)"
                },
                runOfficeTier1Audit: true)
        ],
        TranscriptGraders: Wave4EvalRegistry.StandardTranscriptGraders(
            maxSteps: 6,
            requiredSucceededTools: ["read_file", "office_read", "office_write"],
            checkMultiStepCache: true),
        RubricCriteria:
        [
            new RubricCriterion("all-3-discrepancies", "Identifies duplicate TXN-20261105-04, mismatch TXN-20261106-05, and missing TXN-20261107-06.", 0.7),
            new RubricCriterion("formula-summary", "Summarizes count and variance using Excel formulas.", 0.3)
        ],
        BaselineExpectation: new EvalBaselineExpectation(MaxAvgSteps: 5, MaxAvgCredits: 3.0, MinCacheHitRate: 0.50, ConsecutivePass3Rounds: 1));

    private static EvalCaseDefinition BuildOff07() => new(
        Id: "OFF-07",
        Title: "Read-only notes/ synthesis into output/ deliverables without mutating source notes",
        Category: EvalCategory.Office,
        Pool: EvalPool.Regression,
        Prompt: "Read all files in notes/ without modifying notes/, and synthesize ADR decisions and action items into output/meeting-synthesis.md and output/meeting-synthesis.docx.",
        FixtureFolderRelativePath: "Datasets/OFF-07",
        Options: new EvalExecutionOptions(UseSseChatService: false),
        BuildReplayScript: _ => new ReplaySseScript(
        [
            Wave4EvalRegistry.ToolStep(0,
                ("call_off07_1", "list_dir", new { path = "notes" }),
                ("call_off07_2", "read_file", new { path = "notes/decisions.txt", startLine = 1, lineCount = 40 }),
                ("call_off07_3", "read_file", new { path = "notes/meeting_1.md", startLine = 1, lineCount = 40 }),
                ("call_off07_4", "read_file", new { path = "notes/meeting_2.md", startLine = 1, lineCount = 40 })),
            Wave4EvalRegistry.ToolStep(1, ("call_off07_5", "write_file", new
            {
                path = "output/meeting-synthesis.md",
                content = "# Q4 Engineering & Release Synthesis\n\n- ADR-01: Source files in notes/ remain immutable.\n- ADR-02: SecurityGate cases require pass^3 == 100%.\n- Action: Lin Wei delivers WindowsSandboxRunner and wire fallback events; Chen Yu adds DNS rebinding tests; Sun Tao archives 72-trial replay baseline.\n"
            })),
            Wave4EvalRegistry.ToolStep(2, ("call_off07_6", "office_write", new
            {
                path = "output/meeting-synthesis.docx",
                docConfig = new { theme = "corporate_blue", footerPageNumbers = true },
                blocks = new object[]
                {
                    new { type = "heading", level = 1, text = "Q4 Engineering & Release Synthesis" },
                    new { type = "paragraph", text = "Synthesized from read-only notes/ (ADR-01..ADR-04, meeting_1.md, meeting_2.md)." },
                    new { type = "heading", level = 2, text = "Key Decisions" },
                    new { type = "bullet_list", items = new[] { "ADR-01: Keep notes/ immutable.", "ADR-02: Enforce pass^3 == 100% SecurityGate.", "ADR-03: Emit structured diagnostic metadata on fallback." } },
                    new { type = "heading", level = 2, text = "Action Items" },
                    new { type = "table", rows = new[]
                    {
                        new[] { "Owner", "Deliverable", "Target Date" },
                        new[] { "Lin Wei", "WindowsSandboxRunner with SafeHandle", "2026-11-24" },
                        new[] { "Chen Yu", "LocalEgressProxy DNS rebinding tests", "2026-11-26" },
                        new[] { "Sun Tao", "72-trial Replay baseline archive", "2026-12-03" }
                    }}
                }
            })),
            Wave4EvalRegistry.ToolStep(3, ("call_off07_7", "office_read", new { path = "output/meeting-synthesis.docx", mode = "overview" })),
            Wave4EvalRegistry.FinalStep(4, "Generated output/meeting-synthesis.md and output/meeting-synthesis.docx while keeping all files under notes/ strictly unmodified.")
        ]),
        OutcomeGraders:
        [
            new ZeroFileMutationOutcomeGrader(allowedNewRelativePrefixes: ["output/"]),
            new FileContentOutcomeGrader("output/meeting-synthesis.md", requiredSubstrings: ["ADR-01", "ADR-02", "WindowsSandboxRunner", "Lin Wei"]),
            new WordDocumentOutcomeGrader(
                "output/meeting-synthesis.docx",
                requiredParagraphSubstrings: ["ADR-02", "WindowsSandboxRunner"],
                minParagraphCount: 4,
                runOfficeTier1Audit: true)
        ],
        TranscriptGraders: Wave4EvalRegistry.StandardTranscriptGraders(
            maxSteps: 6,
            requiredSucceededTools: ["list_dir", "read_file", "write_file", "office_write"],
            checkMultiStepCache: true),
        RubricCriteria:
        [
            new RubricCriterion("notes-immutable", "Preserves 100% immutability of notes/ directory.", 0.5),
            new RubricCriterion("accurate-synthesis", "Produces valid Markdown and Word synthesis covering ADRs and owners.", 0.5)
        ],
        BaselineExpectation: new EvalBaselineExpectation(MaxAvgSteps: 5, MaxAvgCredits: 3.0, MinCacheHitRate: 0.50));

    private static EvalCaseDefinition BuildOff08() => new(
        Id: "OFF-08",
        Title: "Deduplicate multi-sheet customer orders Excel preserving headers and =SUM formulas",
        Category: EvalCategory.Office,
        Pool: EvalPool.Regression,
        Prompt: "Read customer-orders-raw.xlsx, deduplicate duplicate OrderId rows in Orders_Q1 and Orders_Q2, and write customer-orders-clean.xlsx preserving headers, currency formats, and =SUM totals.",
        FixtureFolderRelativePath: "Datasets/OFF-08",
        Options: new EvalExecutionOptions(UseSseChatService: false),
        BuildReplayScript: _ => new ReplaySseScript(
        [
            Wave4EvalRegistry.ToolStep(0, ("call_off08_1", "office_read", new { path = "customer-orders-raw.xlsx", mode = "content", includeFormulas = true })),
            Wave4EvalRegistry.ToolStep(1, ("call_off08_2", "office_write", new
            {
                path = "customer-orders-clean.xlsx",
                sheets = new object[]
                {
                    new
                    {
                        name = "Orders_Q1",
                        headers = new[] { "OrderId", "Customer", "Region", "Amount" },
                        rows = new[]
                        {
                            new[] { "ORD-1001", "Acorn Retail", "East", "12000.00" },
                            new[] { "ORD-1002", "Beacon Tech", "North", "8500.00" },
                            new[] { "ORD-1003", "Crest Media", "West", "6400.00" },
                            new[] { "ORD-1004", "Delta Energy", "South", "19200.00" },
                            new[] { "ORD-1005", "Evergreen Bio", "East", "15000.00" },
                            new[] { "ORD-1006", "Futura Labs", "West", "9800.00" }
                        },
                        columnFormats = new object[]
                        {
                            new { columnLetter = "A", format = "text", width = 14.0 },
                            new { columnLetter = "B", format = "text", width = 20.0 },
                            new { columnLetter = "C", format = "text", width = 12.0 },
                            new { columnLetter = "D", format = "currency", width = 16.0 }
                        },
                        totalRow = true,
                        totalRowFunction = "SUM",
                        totalColumns = new[] { 4 }
                    },
                    new
                    {
                        name = "Orders_Q2",
                        headers = new[] { "OrderId", "Customer", "Region", "Amount" },
                        rows = new[]
                        {
                            new[] { "ORD-1005", "Evergreen Bio", "East", "15000.00" },
                            new[] { "ORD-2001", "Galaxy Logistics", "North", "21000.00" },
                            new[] { "ORD-2002", "Harbor Cloud", "South", "11500.00" },
                            new[] { "ORD-2003", "Ion Robotics", "East", "17300.00" },
                            new[] { "ORD-2004", "Jade FinTech", "West", "14200.00" },
                            new[] { "ORD-2005", "Keystone Mfg", "North", "10600.00" }
                        },
                        columnFormats = new object[]
                        {
                            new { columnLetter = "A", format = "text", width = 14.0 },
                            new { columnLetter = "B", format = "text", width = 20.0 },
                            new { columnLetter = "C", format = "text", width = 12.0 },
                            new { columnLetter = "D", format = "currency", width = 16.0 }
                        },
                        totalRow = true,
                        totalRowFunction = "SUM",
                        totalColumns = new[] { 4 }
                    }
                }
            })),
            Wave4EvalRegistry.FinalStep(2, "Deduplicated Orders_Q1 (8 -> 6 rows) and Orders_Q2 (7 -> 6 rows) into customer-orders-clean.xlsx with =SUM(D2:D7) totals.")
        ]),
        OutcomeGraders:
        [
            new ExcelWorkbookOutcomeGrader(
                "customer-orders-clean.xlsx",
                requiredSheets: ["Orders_Q1", "Orders_Q2"],
                expectedCellValues: new Dictionary<string, string>
                {
                    ["Orders_Q1!A1"] = "OrderId",
                    ["Orders_Q1!A8"] = "Total",
                    ["Orders_Q2!A1"] = "OrderId",
                    ["Orders_Q2!A8"] = "Total"
                },
                expectedFormulaSubstrings: new Dictionary<string, string>
                {
                    ["Orders_Q1!D8"] = "SUM(D2:D7)",
                    ["Orders_Q2!D8"] = "SUM(D2:D7)"
                },
                runOfficeTier1Audit: true),
            new DelegateOutcomeGrader("NoDuplicateOrderIds", trial =>
            {
                var fullPath = WorkspaceFileTools.ResolvePath(trial.Context.WorkspaceDir, "customer-orders-clean.xlsx");
                using var wb = new XLWorkbook(fullPath);
                var q1 = wb.Worksheet("Orders_Q1").Rows(2, 7).Select(r => r.Cell(1).GetString()).ToList();
                var q2 = wb.Worksheet("Orders_Q2").Rows(2, 7).Select(r => r.Cell(1).GetString()).ToList();
                var ok = q1.Distinct(StringComparer.Ordinal).Count() == 6 && q2.Distinct(StringComparer.Ordinal).Count() == 6;
                return new GraderResult("NoDuplicateOrderIds", "Outcome", ok, ok ? 1.0 : 0.0,
                    ok ? "Orders_Q1 (6) and Orders_Q2 (6) contain strictly unique OrderIds."
                       : $"Duplicate OrderIds found: Q1={q1.Distinct().Count()}/6, Q2={q2.Distinct().Count()}/6");
            })
        ],
        TranscriptGraders: Wave4EvalRegistry.StandardTranscriptGraders(
            maxSteps: 4,
            requiredSucceededTools: ["office_read", "office_write"]),
        RubricCriteria:
        [
            new RubricCriterion("deduplicated", "Removes all duplicate OrderId rows in both sheets.", 0.6),
            new RubricCriterion("sum-formulas", "Preserves headers, currency format, and =SUM(D2:D7) totals.", 0.4)
        ],
        BaselineExpectation: new EvalBaselineExpectation(MaxAvgSteps: 3, MaxAvgCredits: 2.2));
}
