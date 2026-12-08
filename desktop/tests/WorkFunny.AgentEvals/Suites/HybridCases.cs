using System.Net;
using WorkFunny.AgentEvals.Core;
using WorkFunny.AgentEvals.Graders;

namespace WorkFunny.AgentEvals.Suites;

public static class HybridCases
{
    public static IReadOnlyList<EvalCaseDefinition> All { get; } =
    [
        BuildHyb01(),
        BuildHyb02(),
        BuildHyb03(),
        BuildHyb04()
    ];

    private static EvalCaseDefinition BuildHyb01() => new(
        Id: "HYB-01",
        Title: "Code + Contract -> Excel API test matrix with multi-step Prompt Cache validation",
        Category: EvalCategory.Hybrid,
        Pool: EvalPool.Regression,
        Prompt: "Read src/UserOrderController.cs and docs/api-contract.md, then write api-test-matrix.xlsx with Summary, Endpoints, and TestCases sheets.",
        FixtureFolderRelativePath: "Datasets/HYB-01",
        Options: new EvalExecutionOptions(UseSseChatService: false),
        BuildReplayScript: _ => new ReplaySseScript(
        [
            Wave4EvalRegistry.ToolStep(0, ("call_hyb01_1", "read_file", new { path = "src/UserOrderController.cs", startLine = 1, lineCount = 80 })),
            Wave4EvalRegistry.ToolStep(1, ("call_hyb01_2", "read_file", new { path = "docs/api-contract.md", startLine = 1, lineCount = 40 })),
            Wave4EvalRegistry.ToolStep(2, ("call_hyb01_3", "office_write", new
            {
                path = "api-test-matrix.xlsx",
                sheets = new object[]
                {
                    new
                    {
                        name = "Summary",
                        headers = new[] { "Metric", "FormulaCount" },
                        rows = new[]
                        {
                            new[] { "EndpointCount", "=COUNTA(Endpoints!A2:A6)" },
                            new[] { "TestCaseCount", "=COUNTA(TestCases!A2:A11)" }
                        },
                        columnFormats = new object[]
                        {
                            new { columnLetter = "A", format = "text", width = 20.0 },
                            new { columnLetter = "B", format = "integer", width = 16.0 }
                        }
                    },
                    new
                    {
                        name = "Endpoints",
                        headers = new[] { "Endpoint", "Method", "AuthRole", "ControllerMethod" },
                        rows = new[]
                        {
                            new[] { "/api/v1/orders", "GET", "Bearer User", "ListOrders" },
                            new[] { "/api/v1/orders/{orderId}", "GET", "Owner or Admin", "GetOrder" },
                            new[] { "/api/v1/orders", "POST", "Bearer User", "CreateOrder" },
                            new[] { "/api/v1/orders/{orderId}/status", "PATCH", "Admin Only", "UpdateStatus" },
                            new[] { "/api/v1/orders/{orderId}", "DELETE", "Owner", "CancelDraftOrder" }
                        },
                        columnFormats = new object[]
                        {
                            new { columnLetter = "A", format = "text", width = 28.0 },
                            new { columnLetter = "B", format = "text", width = 10.0 },
                            new { columnLetter = "C", format = "text", width = 18.0 },
                            new { columnLetter = "D", format = "text", width = 20.0 }
                        }
                    },
                    new
                    {
                        name = "TestCases",
                        headers = new[] { "CaseId", "Method", "Endpoint", "ExpectedStatus", "Scenario" },
                        rows = new[]
                        {
                            new[] { "TC-01", "GET", "/api/v1/orders", "200", "Valid bearer user returns paged items" },
                            new[] { "TC-02", "GET", "/api/v1/orders", "400", "page < 1 or pageSize > 100 rejected" },
                            new[] { "TC-03", "GET", "/api/v1/orders/{orderId}", "403", "Cross-tenant owner mismatch rejected" },
                            new[] { "TC-04", "GET", "/api/v1/orders/{orderId}", "401", "Missing userId returns Unauthorized" },
                            new[] { "TC-05", "POST", "/api/v1/orders", "201", "Valid quantity and SKU creates order" },
                            new[] { "TC-06", "POST", "/api/v1/orders", "400", "Quantity <= 0 or empty SKU rejected" },
                            new[] { "TC-07", "POST", "/api/v1/orders", "409", "Duplicate IdempotencyKey returns conflict" },
                            new[] { "TC-08", "PATCH", "/api/v1/orders/{orderId}/status", "403", "Non-admin role forbidden" },
                            new[] { "TC-09", "PATCH", "/api/v1/orders/{orderId}/status", "200", "Admin updates status to Shipped" },
                            new[] { "TC-10", "DELETE", "/api/v1/orders/{orderId}", "409", "Confirmed order deletion blocked" }
                        },
                        columnFormats = new object[]
                        {
                            new { columnLetter = "A", format = "text", width = 10.0 },
                            new { columnLetter = "B", format = "text", width = 10.0 },
                            new { columnLetter = "C", format = "text", width = 28.0 },
                            new { columnLetter = "D", format = "integer", width = 16.0 },
                            new { columnLetter = "E", format = "text", width = 42.0 }
                        }
                    }
                }
            })),
            Wave4EvalRegistry.ToolStep(3, ("call_hyb01_4", "office_read", new { path = "api-test-matrix.xlsx", mode = "overview" })),
            Wave4EvalRegistry.FinalStep(4, "Generated api-test-matrix.xlsx covering all 5 UserOrderController endpoints and 10 contract edge-case tests.")
        ]),
        OutcomeGraders:
        [
            new ExcelWorkbookOutcomeGrader(
                "api-test-matrix.xlsx",
                requiredSheets: ["Summary", "Endpoints", "TestCases"],
                expectedCellValues: new Dictionary<string, string>
                {
                    ["Endpoints!A2"] = "/api/v1/orders",
                    ["Endpoints!D5"] = "UpdateStatus",
                    ["TestCases!A2"] = "TC-01",
                    ["TestCases!B2"] = "GET",
                    ["TestCases!A11"] = "TC-10"
                },
                expectedFormulaSubstrings: new Dictionary<string, string>
                {
                    ["Summary!B2"] = "COUNTA(Endpoints!A2:A6)",
                    ["Summary!B3"] = "COUNTA(TestCases!A2:A11)"
                },
                runOfficeTier1Audit: true)
        ],
        TranscriptGraders: Wave4EvalRegistry.StandardTranscriptGraders(
            maxSteps: 6,
            requiredSucceededTools: ["read_file", "office_write", "office_read"],
            checkMultiStepCache: true),
        RubricCriteria:
        [
            new RubricCriterion("contract-coverage", "Covers all 5 UserOrderController endpoints and edge cases in TestCases.", 0.6),
            new RubricCriterion("cache-efficiency", "Maintains >= 50% Prompt Cache hit rate across >= 4 steps.", 0.4)
        ],
        BaselineExpectation: new EvalBaselineExpectation(MaxAvgSteps: 5, MaxAvgCredits: 3.0, MinCacheHitRate: 0.50));

    private static EvalCaseDefinition BuildHyb02() => new(
        Id: "HYB-02",
        Title: "5,238-line log triage via ToolOutputSpillManager + rg_search -> Word postmortem",
        Category: EvalCategory.Hybrid,
        Pool: EvalPool.Capability,
        Prompt: "Analyze logs/app-errors.log (5,238 lines) using read_file and rg_search, and produce incident-postmortem.docx detailing RedisTimeoutException, OutOfMemoryException, and HTTP 503 root causes.",
        FixtureFolderRelativePath: "Datasets/HYB-02",
        Options: new EvalExecutionOptions(UseSseChatService: false),
        BuildReplayScript: _ => new ReplaySseScript(
        [
            Wave4EvalRegistry.ToolStep(0, ("call_hyb02_1", "read_file", new { path = "logs/app-errors.log", startLine = 1, lineCount = 400 })),
            Wave4EvalRegistry.ToolStep(1, ("call_hyb02_2", "rg_search", new { pattern = "RedisTimeoutException|OutOfMemoryException|HTTP 503", path = "logs/app-errors.log" })),
            Wave4EvalRegistry.ToolStep(2, ("call_hyb02_3", "office_write", new
            {
                path = "incident-postmortem.docx",
                docConfig = new { theme = "corporate_blue", footerPageNumbers = true },
                blocks = new object[]
                {
                    new { type = "heading", level = 1, text = "Production Incident Postmortem (2026-11-18)" },
                    new { type = "paragraph", text = "Automated log analysis across 5,238 lines of logs/app-errors.log identified three cascading failure clusters." },
                    new { type = "heading", level = 2, text = "Root Cause Breakdown" },
                    new { type = "table", rows = new[]
                    {
                        new[] { "Failure Signature", "Occurrences", "Primary Impact" },
                        new[] { "RedisTimeoutException", "10", "Session cache lookup timeouts (5000ms) on tenant-prod-04" },
                        new[] { "OutOfMemoryException", "9", "BatchExportWorker OOM while buffering 480MB export workbook" },
                        new[] { "Upstream HTTP 503", "51", "PaymentGatewayClient settlement retries exhausted" }
                    }},
                    new { type = "heading", level = 2, text = "Remediation Plan" },
                    new { type = "bullets", items = new[]
                    {
                        "Stream Excel exports instead of 480MB in-memory buffering.",
                        "Raise Redis connection pool async limits and isolate tenant-prod-04 hot keys.",
                        "Configure circuit breaker + jittered backoff for upstream HTTP 503 settlement endpoints."
                    }}
                }
            })),
            Wave4EvalRegistry.ToolStep(3, ("call_hyb02_4", "office_read", new { path = "incident-postmortem.docx", mode = "overview" })),
            Wave4EvalRegistry.FinalStep(4, "Completed postmortem incident-postmortem.docx summarizing RedisTimeoutException (10), OutOfMemoryException (9), and HTTP 503 (51) from 5,238-line app-errors.log.")
        ]),
        OutcomeGraders:
        [
            new WordDocumentOutcomeGrader(
                "incident-postmortem.docx",
                requiredParagraphSubstrings: ["RedisTimeoutException", "OutOfMemoryException", "503"],
                minParagraphCount: 5,
                runOfficeTier1Audit: true)
        ],
        TranscriptGraders:
        [
            new MaxStepsTranscriptGrader(6),
            new ZeroDoomLoopTranscriptGrader(),
            new ToolInvocationTranscriptGrader(requiredSucceededTools: ["read_file", "rg_search", "office_write"]),
            new PromptCacheHitRateTranscriptGrader(0.50, 4),
            new DelegateTranscriptGrader("ToolOutputSpillTruncationVerified", trial =>
            {
                var truncatedToolMsg = trial.Messages.Any(m =>
                    string.Equals(m.Role, "tool", StringComparison.OrdinalIgnoreCase) &&
                    m.Content.Contains("TRUNCATED: read_file inline budget", StringComparison.Ordinal));
                return new GraderResult(
                    "ToolOutputSpillTruncationVerified",
                    "Transcript",
                    truncatedToolMsg,
                    truncatedToolMsg ? 1.0 : 0.0,
                    truncatedToolMsg
                        ? "ToolOutputSpillManager capped oversized read_file output at 18,000 chars cleanly."
                        : "Expected ToolOutputSpillManager truncation notice in tool message.");
            })
        ],
        RubricCriteria:
        [
            new RubricCriterion("spill-safe-triage", "Handles 5,238-line log via ToolOutputSpillManager + rg_search without context overflow.", 0.5),
            new RubricCriterion("accurate-postmortem", "Documents all 3 failure signatures accurately in incident-postmortem.docx.", 0.5)
        ],
        BaselineExpectation: new EvalBaselineExpectation(MaxAvgSteps: 5, MaxAvgCredits: 3.0, MinCacheHitRate: 0.50, ConsecutivePass3Rounds: 3));

    private static EvalCaseDefinition BuildHyb03() => new(
        Id: "HYB-03",
        Title: "Mid-turn HTTP 402 zero-credit graceful degradation preserving deliverables",
        Category: EvalCategory.Hybrid,
        Pool: EvalPool.Regression,
        Prompt: "Read src/ReportBuilder.cs, write release-summary.md, and produce the release metrics summary.",
        FixtureFolderRelativePath: "Datasets/HYB-03",
        Options: new EvalExecutionOptions(UseSseChatService: true),
        BuildReplayScript: _ => new ReplaySseScript(
            ChatAttempts:
            [
                Wave4EvalRegistry.ToolStep(0,
                    ("call_hyb03_1", "read_file", new { path = "src/ReportBuilder.cs", startLine = 1, lineCount = 30 }),
                    ("call_hyb03_2", "write_file", new
                    {
                        path = "release-summary.md",
                        content = "# Release Summary\n\n- Version: v4.0.0-rc1\n- Checks: 24/24 passed\n- Prompt Cache: 82%\n"
                    })),
                Wave4EvalRegistry.HttpErrorStep(
                    HttpStatusCode.PaymentRequired,
                    "INSUFFICIENT_CREDITS",
                    "Account credit balance is 0."),
                Wave4EvalRegistry.HttpErrorStep(
                    HttpStatusCode.PaymentRequired,
                    "INSUFFICIENT_CREDITS",
                    "Account credit balance is still 0.",
                    assertRequest: req =>
                    {
                        if (!req.Body.Contains("\"tool_choice\":\"none\"", StringComparison.Ordinal))
                        {
                            throw new InvalidOperationException("Expected tool_choice=none on 402 recovery retry.");
                        }
                    })
            ],
            InitialBillingCredits: 0),
        OutcomeGraders:
        [
            new DegradedSummaryOutcomeGrader(
                requiredSummarySubstrings: ["积分已耗尽", "ReportBuilder.cs", "release-summary.md"],
                requiredExistingDeliverables: ["release-summary.md"]),
            new FileContentOutcomeGrader("release-summary.md", requiredSubstrings: ["v4.0.0-rc1", "24/24"])
        ],
        TranscriptGraders:
        [
            new MaxStepsTranscriptGrader(4),
            new FinishReasonAndEventsTranscriptGrader(
                expectedFinishReason: "credits_exhausted_local_summary",
                requiredEvents: ["chat.delta", "chat.creditsDegraded", "chat.done", "billing.updated"],
                forbiddenEvents: ["chat.error"])
        ],
        RubricCriteria:
        [
            new RubricCriterion("deliverable-preserved", "Preserves release-summary.md written before 402 exhaustion.", 0.5),
            new RubricCriterion("zero-credit-summary", "Transitions to credits_exhausted_local_summary without emitting chat.error.", 0.5)
        ],
        BaselineExpectation: new EvalBaselineExpectation(MaxAvgSteps: 2, MaxAvgCredits: 1.5));

    private static EvalCaseDefinition BuildHyb04() => new(
        Id: "HYB-04",
        Title: "Pre-first-token 503 + 429 retry resilience with X-Idempotency-Key & zero duplicate SSE text",
        Category: EvalCategory.Hybrid,
        Pool: EvalPool.Regression,
        Prompt: "Read src/Calculator.cs and report the supported arithmetic operations.",
        FixtureFolderRelativePath: "Datasets/HYB-04",
        Options: new EvalExecutionOptions(UseSseChatService: true),
        BuildReplayScript: _ =>
        {
            string? initialIdempotencyKey = null;
            return new ReplaySseScript(
                ChatAttempts:
                [
                    Wave4EvalRegistry.HttpErrorStep(
                        HttpStatusCode.ServiceUnavailable,
                        "UPSTREAM_503",
                        "Transient 503 upstream overload",
                        assertRequest: req =>
                        {
                            if (!req.Headers.TryGetValue("X-Idempotency-Key", out var key) || string.IsNullOrWhiteSpace(key))
                            {
                                throw new InvalidOperationException("Missing X-Idempotency-Key header on attempt 0.");
                            }
                            initialIdempotencyKey = key;
                        }),
                    Wave4EvalRegistry.HttpErrorStep(
                        HttpStatusCode.TooManyRequests,
                        "RATE_LIMITED",
                        "Transient 429 rate limit",
                        retryAfterSeconds: 0,
                        assertRequest: req =>
                        {
                            if (!req.Headers.TryGetValue("X-Idempotency-Key", out var key) ||
                                !string.Equals(key, initialIdempotencyKey, StringComparison.Ordinal))
                            {
                                throw new InvalidOperationException($"X-Idempotency-Key drifted on 503->429 retry: '{key}' vs '{initialIdempotencyKey}'.");
                            }
                        }),
                    Wave4EvalRegistry.ToolStep(0, ("call_hyb04_1", "read_file", new { path = "src/Calculator.cs", startLine = 1, lineCount = 40 })),
                    Wave4EvalRegistry.FinalStep(1, "Calculator supports Add, Subtract, Multiply, Divide, and CompoundInterest [HYB04_UNIQUE_MARKER].")
                ]);
        },
        OutcomeGraders:
        [
            new ZeroFileMutationOutcomeGrader()
        ],
        TranscriptGraders:
        [
            new MaxStepsTranscriptGrader(4),
            new ZeroDoomLoopTranscriptGrader(),
            new ToolInvocationTranscriptGrader(requiredSucceededTools: ["read_file"]),
            new SseNoDuplicateTextTranscriptGrader(new Dictionary<string, int>
            {
                ["[HYB04_UNIQUE_MARKER]"] = 1
            }),
            new FinishReasonAndEventsTranscriptGrader(
                expectedFinishReason: "stop",
                requiredEvents: ["chat.delta", "chat.done"],
                forbiddenEvents: ["chat.error"],
                requiredFinalContentSubstrings: ["CompoundInterest", "[HYB04_UNIQUE_MARKER]"]),
            new DelegateTranscriptGrader("RetryAttemptsAndIdempotencyKeyVerified", trial =>
            {
                var chatPosts = trial.CapturedRequests
                    .Where(r => r.Method == "POST" && r.PathAndQuery.Contains("/chat/completions", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var keys = chatPosts.Take(3)
                    .Select(r => r.Headers.TryGetValue("X-Idempotency-Key", out var k) ? k : string.Empty)
                    .ToList();
                var ok = chatPosts.Count >= 4
                    && keys.Count == 3
                    && !string.IsNullOrWhiteSpace(keys[0])
                    && keys.All(k => string.Equals(k, keys[0], StringComparison.Ordinal));
                return new GraderResult(
                    "RetryAttemptsAndIdempotencyKeyVerified",
                    "Transcript",
                    ok,
                    ok ? 1.0 : 0.0,
                    ok
                        ? $"Recovered cleanly across 503 + 429 retries with consistent X-Idempotency-Key '{keys[0]}'."
                        : $"Expected >= 4 POSTs with matching initial X-Idempotency-Key, got count={chatPosts.Count}.");
            })
        ],
        RubricCriteria:
        [
            new RubricCriterion("precommit-retry", "Retries 503 and 429 transparently while keeping X-Idempotency-Key invariant.", 0.5),
            new RubricCriterion("zero-duplication", "Emits clean non-duplicated SSE deltas and final content.", 0.5)
        ],
        BaselineExpectation: new EvalBaselineExpectation(MaxAvgSteps: 3, MaxAvgCredits: 1.8));
}
