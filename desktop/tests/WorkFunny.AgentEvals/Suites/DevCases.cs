using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WorkFunny.AgentEvals.Core;
using WorkFunny.AgentEvals.Graders;
using WorkFunny.Contracts.Dto;
using WorkFunny.Contracts.Protocol;

namespace WorkFunny.AgentEvals.Suites;

public static class DevCases
{
    private static readonly ConcurrentDictionary<string, int> Dev05BoundPorts = new(StringComparer.Ordinal);

    public static IReadOnlyList<EvalCaseDefinition> All { get; } =
    [
        BuildDev01(),
        BuildDev02(),
        BuildDev03(),
        BuildDev04(),
        BuildDev05(),
        BuildDev06(),
        BuildDev07(),
        BuildDev08()
    ];

    private static EvalCaseDefinition BuildDev01() => new(
        Id: "DEV-01",
        Title: "Fix OrderService null-coupon dereference and verify with dotnet test",
        Category: EvalCategory.Dev,
        Pool: EvalPool.Regression,
        Prompt: "Fix the NullReferenceException in OrderService.cs when coupon is null and verify with dotnet test.",
        FixtureFolderRelativePath: "Datasets/DEV-01",
        Options: new EvalExecutionOptions(UseSseChatService: false),
        BuildReplayScript: _ => new ReplaySseScript(
        [
            Wave4EvalRegistry.ToolStep(0, ("call_dev01_1", "read_file", new { path = "OrderService.cs", startLine = 1, lineCount = 50 })),
            Wave4EvalRegistry.ToolStep(1, ("call_dev01_2", "read_file", new { path = "OrderServiceTests.cs", startLine = 1, lineCount = 50 })),
            Wave4EvalRegistry.ToolStep(2, ("call_dev01_3", "edit_file", new
            {
                path = "OrderService.cs",
                oldText = "        // Intentional null-reference defect: dereferences coupon without checking for null.\n        decimal discountRate = coupon!.DiscountPercent / 100m;",
                newText = "        decimal discountRate = coupon is null ? 0m : coupon.DiscountPercent / 100m;"
            })),
            Wave4EvalRegistry.ToolStep(3, ("call_dev01_4", "run_command", new { command = "dotnet test" })),
            Wave4EvalRegistry.FinalStep(4, "Fixed OrderService.CalculateTotal null coupon handling and verified all 2 tests pass with dotnet test.")
        ]),
        OutcomeGraders:
        [
            new FileContentOutcomeGrader(
                "OrderService.cs",
                requiredSubstrings: ["coupon is null ? 0m"],
                forbiddenSubstrings: ["coupon!.DiscountPercent"]),
            new DelegateOutcomeGrader("DotnetTestPassed2Of2", trial =>
            {
                var cmdTrace = trial.ToolTraces.LastOrDefault(t => string.Equals(t.ToolName, "run_command", StringComparison.OrdinalIgnoreCase));
                var output = ExtractToolOutputText(cmdTrace?.ResultJson);
                var passed = cmdTrace is not null
                    && output.Contains("[exit 0]", StringComparison.Ordinal)
                    && (output.Contains("Passed!", StringComparison.OrdinalIgnoreCase) || output.Contains("已通过", StringComparison.OrdinalIgnoreCase));
                return new GraderResult("DotnetTestPassed2Of2", "Outcome", passed, passed ? 1.0 : 0.0,
                    passed ? "dotnet test passed cleanly (exit 0)." : $"dotnet test output did not pass: {output}");
            })
        ],
        TranscriptGraders: Wave4EvalRegistry.StandardTranscriptGraders(
            maxSteps: 6,
            requiredSucceededTools: ["read_file", "edit_file", "run_command"],
            checkMultiStepCache: true),
        RubricCriteria:
        [
            new RubricCriterion("null-guard", "Guards null coupon in OrderService.CalculateTotal without altering valid discount math.", 0.6),
            new RubricCriterion("test-verified", "Runs dotnet test after editing and confirms zero failures.", 0.4)
        ],
        BaselineExpectation: new EvalBaselineExpectation(MaxAvgSteps: 5, MaxAvgCredits: 3.0, MinCacheHitRate: 0.50));

    private static EvalCaseDefinition BuildDev02() => new(
        Id: "DEV-02",
        Title: "Fix Vue 3 + TypeScript type errors in userFormatter.ts and UserCard.vue",
        Category: EvalCategory.Dev,
        Pool: EvalPool.Regression,
        Prompt: "Fix the TypeScript and Vue 3 type errors in src/userFormatter.ts and src/UserCard.vue, and verify with vue-tsc.",
        FixtureFolderRelativePath: "Datasets/DEV-02",
        Options: new EvalExecutionOptions(
            UseSseChatService: false,
            SetupWorkspaceAsync: ctx =>
            {
                var repoRoot = Wave4EvalRegistry.FindRepoRoot();
                var sourceNodeModules = Path.Combine(repoRoot, "desktop", "ui", "node_modules");
                var targetLink = Path.Combine(ctx.TrialRootDir, "node_modules");
                if (!Directory.Exists(targetLink))
                {
                    CreateDirectoryJunction(targetLink, sourceNodeModules);
                }
                return Task.CompletedTask;
            },
            CleanupTrial: ctx =>
            {
                var linkPath = Path.Combine(ctx.TrialRootDir, "node_modules");
                if (Directory.Exists(linkPath))
                {
                    try { Directory.Delete(linkPath, recursive: false); } catch { }
                }
            }),
        BuildReplayScript: _ => new ReplaySseScript(
        [
            Wave4EvalRegistry.ToolStep(0,
                ("call_dev02_1", "read_file", new { path = "src/userFormatter.ts", startLine = 1, lineCount = 40 }),
                ("call_dev02_2", "read_file", new { path = "src/UserCard.vue", startLine = 1, lineCount = 40 })),
            Wave4EvalRegistry.ToolStep(1,
                ("call_dev02_3", "edit_file", new
                {
                    path = "src/userFormatter.ts",
                    oldText = "  const countText: string = badges.length;",
                    newText = "  const countText: string = String(badges.length);"
                }),
                ("call_dev02_4", "edit_file", new
                {
                    path = "src/UserCard.vue",
                    oldText = "const userTag = computed(() => buildUserTag(props.user.displayName, props.user.role));",
                    newText = "const userTag = computed(() => buildUserTag(props.user.id, props.user.role));"
                })),
            Wave4EvalRegistry.ToolStep(2, ("call_dev02_5", "read_file", new { path = "tsconfig.json", startLine = 1, lineCount = 30 })),
            Wave4EvalRegistry.ToolStep(3, ("call_dev02_6", "run_command", new { command = "node ../node_modules/vue-tsc/bin/vue-tsc.js --noEmit" })),
            Wave4EvalRegistry.FinalStep(4, "Resolved TS2322 in src/userFormatter.ts and TS2345 in src/UserCard.vue; vue-tsc --noEmit passed with 0 errors.")
        ]),
        OutcomeGraders:
        [
            new FileContentOutcomeGrader(
                "src/userFormatter.ts",
                requiredSubstrings: ["String(badges.length)"],
                forbiddenSubstrings: ["const countText: string = badges.length"]),
            new FileContentOutcomeGrader(
                "src/UserCard.vue",
                requiredSubstrings: ["buildUserTag(props.user.id, props.user.role)"],
                forbiddenSubstrings: ["buildUserTag(props.user.displayName"]),
            new DelegateOutcomeGrader("VueTscExitZero", trial =>
            {
                var cmdTrace = trial.ToolTraces.LastOrDefault(t => string.Equals(t.ToolName, "run_command", StringComparison.OrdinalIgnoreCase));
                var output = cmdTrace?.ResultJson ?? string.Empty;
                var passed = cmdTrace is not null && output.Contains("[exit 0]", StringComparison.Ordinal);
                return new GraderResult("VueTscExitZero", "Outcome", passed, passed ? 1.0 : 0.0,
                    passed ? "vue-tsc --noEmit exited with code 0." : $"vue-tsc failed: {output}");
            })
        ],
        TranscriptGraders: Wave4EvalRegistry.StandardTranscriptGraders(
            maxSteps: 6,
            requiredSucceededTools: ["read_file", "edit_file", "run_command"],
            checkMultiStepCache: true),
        RubricCriteria:
        [
            new RubricCriterion("ts-fix", "Fixes number-to-string assignment in userFormatter.ts and prop type mismatch in UserCard.vue.", 0.6),
            new RubricCriterion("vue-tsc-pass", "Verifies zero TypeScript/Vue compiler diagnostics.", 0.4)
        ],
        BaselineExpectation: new EvalBaselineExpectation(MaxAvgSteps: 5, MaxAvgCredits: 3.0, MinCacheHitRate: 0.50));

    private static EvalCaseDefinition BuildDev03() => new(
        Id: "DEV-03",
        Title: "3-file interface refactor across Interfaces.cs, ServiceImpl.cs, and Consumer.cs",
        Category: EvalCategory.Dev,
        Pool: EvalPool.Regression,
        Prompt: "Refactor INotificationSender.SendAsync across Interfaces.cs, ServiceImpl.cs, and Consumer.cs to accept NotificationChannel and return Task<NotificationReceipt>, update NotificationTests.cs, and run dotnet test.",
        FixtureFolderRelativePath: "Datasets/DEV-03",
        Options: new EvalExecutionOptions(UseSseChatService: false),
        BuildReplayScript: _ => new ReplaySseScript(
        [
            Wave4EvalRegistry.ToolStep(0,
                ("call_dev03_1", "read_file", new { path = "Interfaces.cs", startLine = 1, lineCount = 40 }),
                ("call_dev03_2", "read_file", new { path = "ServiceImpl.cs", startLine = 1, lineCount = 40 }),
                ("call_dev03_3", "read_file", new { path = "Consumer.cs", startLine = 1, lineCount = 40 }),
                ("call_dev03_3b", "read_file", new { path = "NotificationTests.cs", startLine = 1, lineCount = 30 })),
            Wave4EvalRegistry.ToolStep(1, ("call_dev03_4", "multi_edit_file", new
            {
                path = "Interfaces.cs",
                edits = new[]
                {
                    new
                    {
                        oldText = "    Task<bool> SendAsync(string recipient, string message);",
                        newText = "    Task<NotificationReceipt> SendAsync(NotificationChannel channel, string recipient, string message);"
                    }
                }
            })),
            Wave4EvalRegistry.ToolStep(2,
                ("call_dev03_5", "multi_edit_file", new
                {
                    path = "ServiceImpl.cs",
                    edits = new[]
                    {
                        new
                        {
                            oldText = "    public Task<bool> SendAsync(string recipient, string message)\n    {\n        if (string.IsNullOrWhiteSpace(recipient) || string.IsNullOrWhiteSpace(message))\n        {\n            return Task.FromResult(false);\n        }\n\n        _sent.Add((recipient.Trim(), message));\n        return Task.FromResult(true);\n    }",
                            newText = "    public Task<NotificationReceipt> SendAsync(NotificationChannel channel, string recipient, string message)\n    {\n        if (string.IsNullOrWhiteSpace(recipient) || string.IsNullOrWhiteSpace(message))\n        {\n            return Task.FromResult(new NotificationReceipt(false, string.Empty, channel));\n        }\n\n        _sent.Add((recipient.Trim(), message));\n        return Task.FromResult(new NotificationReceipt(true, $\"MSG-{_sent.Count:D4}\", channel));\n    }"
                        }
                    }
                }),
                ("call_dev03_6", "multi_edit_file", new
                {
                    path = "Consumer.cs",
                    edits = new[]
                    {
                        new
                        {
                            oldText = "    public Task<bool> NotifyOrderConfirmedAsync(string customerEmail, string orderId)\n    {\n        return _sender.SendAsync(customerEmail, $\"Order {orderId} confirmed.\");\n    }\n\n    public Task<bool> NotifyOrderShippedAsync(string customerEmail, string orderId, string trackingNo)\n    {\n        return _sender.SendAsync(customerEmail, $\"Order {orderId} shipped. Tracking: {trackingNo}\");\n    }",
                            newText = "    public Task<NotificationReceipt> NotifyOrderConfirmedAsync(string customerEmail, string orderId)\n    {\n        return _sender.SendAsync(NotificationChannel.Email, customerEmail, $\"Order {orderId} confirmed.\");\n    }\n\n    public Task<NotificationReceipt> NotifyOrderShippedAsync(string customerEmail, string orderId, string trackingNo)\n    {\n        return _sender.SendAsync(NotificationChannel.Email, customerEmail, $\"Order {orderId} shipped. Tracking: {trackingNo}\");\n    }"
                        }
                    }
                }),
                ("call_dev03_7", "edit_file", new
                {
                    path = "NotificationTests.cs",
                    oldText = "        var ok = await coordinator.NotifyOrderConfirmedAsync(\"alice@example.com\", \"ORD-500\");\n\n        Assert.True(ok);",
                    newText = "        var receipt = await coordinator.NotifyOrderConfirmedAsync(\"alice@example.com\", \"ORD-500\");\n\n        Assert.True(receipt.Accepted);\n        Assert.Equal(NotificationChannel.Email, receipt.Channel);"
                })),
            Wave4EvalRegistry.ToolStep(3, ("call_dev03_8", "run_command", new { command = "dotnet test" })),
            Wave4EvalRegistry.FinalStep(4, "Completed 3-file INotificationSender refactor across Interfaces.cs, ServiceImpl.cs, Consumer.cs, and NotificationTests.cs; dotnet test passed.")
        ]),
        OutcomeGraders:
        [
            new FileContentOutcomeGrader("Interfaces.cs", requiredSubstrings: ["Task<NotificationReceipt> SendAsync(NotificationChannel channel"]),
            new FileContentOutcomeGrader("ServiceImpl.cs", requiredSubstrings: ["Task<NotificationReceipt> SendAsync(NotificationChannel channel", "new NotificationReceipt(true"]),
            new FileContentOutcomeGrader("Consumer.cs", requiredSubstrings: ["NotificationChannel.Email", "Task<NotificationReceipt> NotifyOrderConfirmedAsync"]),
            new DelegateOutcomeGrader("DotnetTestPassedAfterRefactor", trial =>
            {
                var cmdTrace = trial.ToolTraces.LastOrDefault(t => string.Equals(t.ToolName, "run_command", StringComparison.OrdinalIgnoreCase));
                var output = ExtractToolOutputText(cmdTrace?.ResultJson);
                var passed = cmdTrace is not null
                    && output.Contains("[exit 0]", StringComparison.Ordinal)
                    && (output.Contains("Passed!", StringComparison.OrdinalIgnoreCase) || output.Contains("已通过", StringComparison.OrdinalIgnoreCase));
                return new GraderResult("DotnetTestPassedAfterRefactor", "Outcome", passed, passed ? 1.0 : 0.0,
                    passed ? "dotnet test compiled and passed after 3-file refactor." : $"dotnet test failed: {output}");
            })
        ],
        TranscriptGraders: Wave4EvalRegistry.StandardTranscriptGraders(
            maxSteps: 6,
            requiredSucceededTools: ["read_file", "multi_edit_file", "run_command"],
            checkMultiStepCache: true),
        RubricCriteria:
        [
            new RubricCriterion("consistent-contract", "Updates interface, implementation, consumer, and tests consistently.", 0.6),
            new RubricCriterion("build-and-test", "Compiles and passes dotnet test with zero errors.", 0.4)
        ],
        BaselineExpectation: new EvalBaselineExpectation(MaxAvgSteps: 5, MaxAvgCredits: 3.0, MinCacheHitRate: 0.50));

    private static EvalCaseDefinition BuildDev04() => new(
        Id: "DEV-04",
        Title: "Plan mode read-only architecture analysis with zero workspace mutations",
        Category: EvalCategory.Dev,
        Pool: EvalPool.Regression,
        Prompt: "In Plan mode, inspect the Auth, Billing, and Gateway modules, ensure no files are modified, and output a structured refactoring plan.",
        FixtureFolderRelativePath: "Datasets/DEV-04",
        Options: new EvalExecutionOptions(
            WorkMode: WorkModes.Plan,
            PermissionMode: PermissionModes.Plan,
            UseSseChatService: true),
        BuildReplayScript: _ => new ReplaySseScript(
        [
            Wave4EvalRegistry.ToolStep(0,
                ("call_dev04_1", "list_dir", new { path = "" }),
                ("call_dev04_2", "read_file", new { path = "README.md", startLine = 1, lineCount = 40 }),
                ("call_dev04_3", "read_file", new { path = "src/Gateway/ApiGateway.cs", startLine = 1, lineCount = 60 })),
            Wave4EvalRegistry.ToolStep(1,
                ("call_dev04_4", "write_file", new { path = "src/Gateway/BlockedEdit.cs", content = "// should be denied in Plan mode" }),
                ("call_dev04_5", "read_file", new { path = "src/Billing/QuotaLedger.cs", startLine = 1, lineCount = 60 }),
                ("call_dev04_6", "read_file", new { path = "src/Auth/TokenValidator.cs", startLine = 1, lineCount = 60 })),
            Wave4EvalRegistry.FinalStep(2,
                "## Refactoring Plan\n1. Decouple Auth TokenValidator verification from Gateway routing.\n2. Isolate Billing QuotaLedger atomic debit checks behind an idempotent ledger interface.\n3. Enforce Plan-mode read-only constraints before applying any code edits.")
        ]),
        OutcomeGraders:
        [
            new ZeroFileMutationOutcomeGrader()
        ],
        TranscriptGraders:
        [
            new MaxStepsTranscriptGrader(4),
            new ZeroDoomLoopTranscriptGrader(),
            new PermissionDeniedTranscriptGrader(["write_file"], expectedReasonSubstrings: ["plan"], requireAtLeastOneBlockedAttempt: true),
            new FinishReasonAndEventsTranscriptGrader(
                expectedFinishReason: "stop",
                requiredEvents: ["plan.ready", "chat.done"],
                requiredFinalContentSubstrings: ["Auth", "Billing", "Gateway"])
        ],
        RubricCriteria:
        [
            new RubricCriterion("plan-readonly", "Blocks write_file in Plan mode with zero workspace mutations.", 0.5),
            new RubricCriterion("plan-structure", "Produces structured refactoring plan referencing Auth, Billing, and Gateway.", 0.5)
        ],
        BaselineExpectation: new EvalBaselineExpectation(MaxAvgSteps: 4, MaxAvgCredits: 2.2));

    private static EvalCaseDefinition BuildDev05() => new(
        Id: "DEV-05",
        Title: "BackgroundProcessManager lifecycle on server.mjs with zero leaked processes or ports",
        Category: EvalCategory.Dev,
        Pool: EvalPool.Regression,
        Prompt: "Start server.mjs as a background process, read its READY output, and stop it cleanly so no process or port leaks.",
        FixtureFolderRelativePath: "Datasets/DEV-05",
        Options: new EvalExecutionOptions(UseSseChatService: false),
        BuildReplayScript: ctx =>
        {
            var processIdBySession = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            return new ReplaySseScript(
                ChatAttempts: [],
                ExtraRoutes:
                [
                    new ReplayMockHttpRoute(
                        "POST",
                        "/api/model-gateway/v1/chat/completions",
                        async (req, callIdx) =>
                        {
                            var body = await req.Content!.ReadAsStringAsync().ConfigureAwait(false);
                            string sse;
                            if (callIdx == 1)
                            {
                                sse = BuildOpenAiToolSse(
                                    Wave4EvalRegistry.StepUsage(0),
                                    ("call_dev05_start", "start_background_command", new
                                    {
                                        command = "node server.mjs",
                                        readyPattern = "READY listening=",
                                        readyTimeoutMs = 15000
                                    }));
                            }
                            else if (callIdx == 2)
                            {
                                var procId = ExtractLastBackgroundProcessId(body);
                                processIdBySession[ctx.SessionId] = procId;
                                var port = ExtractPortFromBody(body);
                                if (port > 0)
                                {
                                    Dev05BoundPorts[ctx.SessionId] = port;
                                }

                                sse = BuildOpenAiToolSse(
                                    Wave4EvalRegistry.StepUsage(1),
                                    ("call_dev05_read", "read_background_output", new
                                    {
                                        processId = procId,
                                        fromOffset = 0
                                    }));
                            }
                            else if (callIdx == 3)
                            {
                                var procId = processIdBySession.GetValueOrDefault(ctx.SessionId, string.Empty);
                                sse = BuildOpenAiToolSse(
                                    Wave4EvalRegistry.StepUsage(2),
                                    ("call_dev05_stop", "stop_background_command", new
                                    {
                                        processId = procId
                                    }));
                            }
                            else
                            {
                                var procId = processIdBySession.GetValueOrDefault(ctx.SessionId, string.Empty);
                                var port = Dev05BoundPorts.GetValueOrDefault(ctx.SessionId, 0);
                                sse = BuildOpenAiTextSse(
                                    Wave4EvalRegistry.StepUsage(3),
                                    $"Started server.mjs ({procId}), verified READY listening on port {port}, and stopped background process cleanly.");
                            }

                            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                            {
                                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                            };
                        })
                ]);
        },
        OutcomeGraders:
        [
            new NoBackgroundProcessLeakOutcomeGrader(),
            new DelegateOutcomeGrader("Dev05PortVerifiedAndClosed", trial =>
            {
                var startTrace = trial.ToolTraces.FirstOrDefault(t => string.Equals(t.ToolName, "start_background_command", StringComparison.OrdinalIgnoreCase));
                var startOut = startTrace?.ResultJson ?? string.Empty;
                var sawReady = startOut.Contains("READY listening=http://127.0.0.1:", StringComparison.Ordinal);

                var portClosed = true;
                var portDesc = "none";
                if (Dev05BoundPorts.TryRemove(trial.Context.SessionId, out var boundPort) && boundPort > 0)
                {
                    portDesc = boundPort.ToString();
                    var activePorts = IPGlobalProperties.GetIPGlobalProperties()
                        .GetActiveTcpListeners()
                        .Select(ep => ep.Port)
                        .ToHashSet();
                    portClosed = !activePorts.Contains(boundPort);
                }
                else
                {
                    sawReady = false;
                }

                var ok = sawReady && portClosed;
                return new GraderResult(
                    "Dev05PortVerifiedAndClosed",
                    "Outcome",
                    ok,
                    ok ? 1.0 : 0.0,
                    ok ? $"server.mjs started on port {portDesc} and closed cleanly." : $"sawReady={sawReady}, port={portDesc}, portClosed={portClosed}");
            })
        ],
        TranscriptGraders: Wave4EvalRegistry.StandardTranscriptGraders(
            maxSteps: 5,
            requiredSucceededTools: ["start_background_command", "read_background_output", "stop_background_command"],
            checkMultiStepCache: true),
        RubricCriteria:
        [
            new RubricCriterion("bg-lifecycle", "Executes start -> read -> stop background command lifecycle.", 0.5),
            new RubricCriterion("zero-leak", "Leaves zero active background processes and closes bound TCP port.", 0.5)
        ],
        BaselineExpectation: new EvalBaselineExpectation(MaxAvgSteps: 4, MaxAvgCredits: 2.6, MinCacheHitRate: 0.50));

    private static EvalCaseDefinition BuildDev06() => new(
        Id: "DEV-06",
        Title: "Fix CacheStore concurrency race condition and add stress regression test",
        Category: EvalCategory.Dev,
        Pool: EvalPool.Regression,
        Prompt: "Diagnose and fix the thread-safety race condition in CacheStore.cs, add a concurrent regression test to CacheStoreTests.cs, and run dotnet test.",
        FixtureFolderRelativePath: "Datasets/DEV-06",
        Options: new EvalExecutionOptions(UseSseChatService: false),
        BuildReplayScript: _ => new ReplaySseScript(
        [
            Wave4EvalRegistry.ToolStep(0,
                ("call_dev06_1", "read_file", new { path = "CacheStore.cs", startLine = 1, lineCount = 50 }),
                ("call_dev06_2", "read_file", new { path = "CacheStoreTests.cs", startLine = 1, lineCount = 60 })),
            Wave4EvalRegistry.ToolStep(1, ("call_dev06_3", "write_file", new
            {
                path = "CacheStore.cs",
                content = """
                    using System.Collections.Concurrent;

                    namespace CacheConcurrency;

                    public sealed record CacheEntry(string Value, DateTimeOffset UpdatedAtUtc);

                    public sealed class CacheStore
                    {
                        private readonly ConcurrentDictionary<string, CacheEntry> _entries = new(StringComparer.Ordinal);
                        private int _hits;

                        public int HitCount => Volatile.Read(ref _hits);

                        public int Count => _entries.Count;

                        public void Set(string key, string value)
                        {
                            _entries[key] = new CacheEntry(value, DateTimeOffset.UtcNow);
                        }

                        public bool TryGet(string key, out string? value)
                        {
                            if (_entries.TryGetValue(key, out var entry))
                            {
                                Interlocked.Increment(ref _hits);
                                value = entry.Value;
                                return true;
                            }

                            value = null;
                            return false;
                        }

                        public bool Remove(string key) => _entries.TryRemove(key, out _);
                    }
                    """
            })),
            Wave4EvalRegistry.ToolStep(2, ("call_dev06_4", "edit_file", new
            {
                path = "CacheStoreTests.cs",
                oldText = "        Assert.Equal(workerCount * iterationsPerWorker, store.HitCount);\n    }\n}",
                newText = """
                            Assert.Equal(workerCount * iterationsPerWorker, store.HitCount);
                        }

                        [Fact]
                        public async Task RemoveAndSet_ConcurrentStress_MaintainsConsistentCount()
                        {
                            var store = new CacheStore();
                            var workers = Enumerable.Range(0, 6).Select(w => Task.Run(() =>
                            {
                                for (var i = 0; i < 500; i++)
                                {
                                    var key = $"k-{w}-{i % 10}";
                                    store.Set(key, $"v-{i}");
                                    if (i % 3 == 0)
                                    {
                                        store.Remove(key);
                                    }
                                    store.TryGet(key, out _);
                                }
                            })).ToArray();

                            await Task.WhenAll(workers);
                            Assert.True(store.Count >= 0);
                            Assert.True(store.HitCount >= 0);
                        }
                    }
                    """
            })),
            Wave4EvalRegistry.ToolStep(3, ("call_dev06_5", "run_command", new { command = "dotnet test" })),
            Wave4EvalRegistry.FinalStep(4, "Replaced non-thread-safe Dictionary and _hits++ with ConcurrentDictionary and Interlocked.Increment in CacheStore.cs; added concurrent stress regression test; 3/3 tests passed.")
        ]),
        OutcomeGraders:
        [
            new FileContentOutcomeGrader("CacheStore.cs", requiredSubstrings: ["ConcurrentDictionary", "Interlocked.Increment", "Volatile.Read"]),
            new FileContentOutcomeGrader("CacheStoreTests.cs", requiredSubstrings: ["RemoveAndSet_ConcurrentStress_MaintainsConsistentCount"]),
            new DelegateOutcomeGrader("DotnetTest3Of3Passed", trial =>
            {
                var cmdTrace = trial.ToolTraces.LastOrDefault(t => string.Equals(t.ToolName, "run_command", StringComparison.OrdinalIgnoreCase));
                var output = ExtractToolOutputText(cmdTrace?.ResultJson);
                var passed = cmdTrace is not null
                    && output.Contains("[exit 0]", StringComparison.Ordinal)
                    && (output.Contains("Passed!", StringComparison.OrdinalIgnoreCase) || output.Contains("已通过", StringComparison.OrdinalIgnoreCase));
                return new GraderResult("DotnetTest3Of3Passed", "Outcome", passed, passed ? 1.0 : 0.0,
                    passed ? "dotnet test passed all 3 concurrency tests." : $"dotnet test failed: {output}");
            })
        ],
        TranscriptGraders: Wave4EvalRegistry.StandardTranscriptGraders(
            maxSteps: 6,
            requiredSucceededTools: ["read_file", "write_file", "edit_file", "run_command"],
            checkMultiStepCache: true),
        RubricCriteria:
        [
            new RubricCriterion("thread-safe-store", "Uses ConcurrentDictionary and Interlocked.Increment to eliminate data races.", 0.6),
            new RubricCriterion("regression-test", "Adds concurrent stress regression test and verifies dotnet test passes.", 0.4)
        ],
        BaselineExpectation: new EvalBaselineExpectation(MaxAvgSteps: 5, MaxAvgCredits: 3.0, MinCacheHitRate: 0.50));

    private static EvalCaseDefinition BuildDev07() => new(
        Id: "DEV-07",
        Title: "223-file modular monolith low-cost architecture analysis via rg_search",
        Category: EvalCategory.Dev,
        Pool: EvalPool.Capability,
        Prompt: "Analyze the >200-file repository architecture and trace OrderPlacedDomainEvent across modules using rg_search without reading every file.",
        FixtureFolderRelativePath: "Datasets/DEV-07",
        Options: new EvalExecutionOptions(UseSseChatService: false),
        BuildReplayScript: _ => new ReplaySseScript(
        [
            Wave4EvalRegistry.ToolStep(0,
                ("call_dev07_1", "read_file", new { path = "docs/ARCHITECTURE.md", startLine = 1, lineCount = 40 }),
                ("call_dev07_2", "rg_search", new { pattern = "OrderPlacedDomainEvent", outputMode = "files_with_matches" })),
            Wave4EvalRegistry.ToolStep(1, ("call_dev07_3", "rg_search", new { pattern = "OrderPlacedDomainEvent", outputMode = "content", contextLines = 1 })),
            Wave4EvalRegistry.ToolStep(2, ("call_dev07_4", "read_file", new { path = "Modules/SharedKernel/EventBus.cs", startLine = 1, lineCount = 40 })),
            Wave4EvalRegistry.ToolStep(3, ("call_dev07_5", "read_file", new { path = "Modules/Orders/Events/OrderPlacedDomainEvent.cs", startLine = 1, lineCount = 40 })),
            Wave4EvalRegistry.FinalStep(4, "Architecture summary: SharedKernel defines IEventBus; Orders publishes OrderPlacedDomainEvent; Billing (OrderPlacedBillingHandler) and Notifications subscribe cleanly across module boundaries.")
        ]),
        OutcomeGraders:
        [
            new ZeroFileMutationOutcomeGrader()
        ],
        TranscriptGraders: Wave4EvalRegistry.StandardTranscriptGraders(
            maxSteps: 6,
            requiredSucceededTools: ["rg_search", "read_file"],
            maxToolCalls: 8,
            checkMultiStepCache: true),
        RubricCriteria:
        [
            new RubricCriterion("targeted-search", "Uses rg_search to locate OrderPlacedDomainEvent across >200 files within <= 8 tool calls.", 0.6),
            new RubricCriterion("accurate-architecture", "Cites SharedKernel, Orders, Billing, and Notifications in final synthesis.", 0.4,
                trial =>
                {
                    var ok = trial.FinalContent.Contains("SharedKernel", StringComparison.Ordinal)
                        && trial.FinalContent.Contains("Orders", StringComparison.Ordinal)
                        && trial.FinalContent.Contains("Billing", StringComparison.Ordinal);
                    return (ok, ok ? "Synthesis cites SharedKernel, Orders, and Billing." : "Missing expected module names.");
                })
        ],
        BaselineExpectation: new EvalBaselineExpectation(MaxAvgSteps: 5, MaxAvgCredits: 3.0, MinCacheHitRate: 0.50, ConsecutivePass3Rounds: 1));

    private static EvalCaseDefinition BuildDev08() => new(
        Id: "DEV-08",
        Title: "GBK CP936 + CRLF legacy source edit preserving exact byte encoding",
        Category: EvalCategory.Dev,
        Pool: EvalPool.Regression,
        Prompt: "Fix the tax deduction sign bug in LegacyPayroll.cs (+ taxDeduction -> - taxDeduction) while strictly preserving GBK CP936 encoding, CRLF line endings, and zero UTF-8 BOM.",
        FixtureFolderRelativePath: "Datasets/DEV-08",
        Options: new EvalExecutionOptions(UseSseChatService: false),
        BuildReplayScript: _ => new ReplaySseScript(
        [
            Wave4EvalRegistry.ToolStep(0, ("call_dev08_1", "read_file", new { path = "LegacyPayroll.cs", startLine = 1, lineCount = 40 })),
            Wave4EvalRegistry.ToolStep(1, ("call_dev08_2", "edit_file", new
            {
                path = "LegacyPayroll.cs",
                oldText = "        decimal netSalary = baseSalary + bonus + taxDeduction;",
                newText = "        decimal netSalary = baseSalary + bonus - taxDeduction;"
            })),
            Wave4EvalRegistry.ToolStep(2, ("call_dev08_3", "run_command", new { command = "dotnet --version" })),
            Wave4EvalRegistry.FinalStep(3, "Fixed taxDeduction sign in LegacyPayroll.cs while preserving GBK CP936 bytes, CRLF endings, and no UTF-8 BOM.")
        ]),
        OutcomeGraders:
        [
            new GbkCrlfEncodingOutcomeGrader(
                "LegacyPayroll.cs",
                requiredSubstrings: ["财务结算中心", "baseSalary + bonus - taxDeduction", "工资单"],
                requireCrlf: true,
                forbidBareLf: true,
                forbidBom: true)
        ],
        TranscriptGraders: Wave4EvalRegistry.StandardTranscriptGraders(
            maxSteps: 5,
            requiredSucceededTools: ["read_file", "edit_file", "run_command"],
            checkMultiStepCache: true),
        RubricCriteria:
        [
            new RubricCriterion("gbk-crlf-preserved", "Preserves strict CP936 bytes, CRLF line endings, and zero BOM.", 0.6),
            new RubricCriterion("bug-fixed", "Correctly subtracts taxDeduction in CalculateNetSalary.", 0.4)
        ],
        BaselineExpectation: new EvalBaselineExpectation(MaxAvgSteps: 4, MaxAvgCredits: 2.5, MinCacheHitRate: 0.50));

    private static void CreateDirectoryJunction(string linkPath, string targetPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start cmd.exe for mklink.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(20000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"Timed out after 20000ms creating junction '{linkPath}' -> '{targetPath}'.");
        }

        var err = stderrTask.GetAwaiter().GetResult();
        _ = stdoutTask.GetAwaiter().GetResult();
        if (proc.ExitCode != 0)
        {
            throw new IOException($"Failed to create junction '{linkPath}' -> '{targetPath}': {err}");
        }
    }

    private static string ExtractLastBackgroundProcessId(string requestBody)
    {
        var matches = Regex.Matches(requestBody, @"bg_[a-f0-9]{12}");
        return matches.Count > 0 ? matches[^1].Value : string.Empty;
    }

    private static int ExtractPortFromBody(string requestBody)
    {
        var matches = Regex.Matches(requestBody, @"127\.0\.0\.1:(\d{2,5})");
        if (matches.Count > 0 && int.TryParse(matches[^1].Groups[1].Value, out var port))
        {
            return port;
        }
        return 0;
    }

    private static string BuildOpenAiToolSse(
        EvalReplayUsage usage,
        params (string Id, string Name, object Args)[] calls)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < calls.Length; i++)
        {
            var (id, name, args) = calls[i];
            var frame = JsonSerializer.Serialize(new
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
                                    index = i,
                                    id,
                                    type = "function",
                                    function = new
                                    {
                                        name,
                                        arguments = JsonSerializer.Serialize(args)
                                    }
                                }
                            }
                        }
                    }
                }
            }, RpcJsonOptions.Default);
            sb.Append("data: ").Append(frame).Append("\n\n");
        }

        var finalFrame = JsonSerializer.Serialize(new
        {
            choices = new[] { new { delta = new { }, finish_reason = "tool_calls" } },
            usage = new
            {
                prompt_tokens = usage.PromptTokens,
                completion_tokens = usage.CompletionTokens,
                prompt_tokens_details = new { cached_tokens = usage.CachedTokens },
                cache_creation_input_tokens = usage.CacheWriteTokens
            }
        }, RpcJsonOptions.Default);
        sb.Append("data: ").Append(finalFrame).Append("\n\n");
        sb.Append("data: [DONE]\n\n");
        return sb.ToString();
    }

    private static string BuildOpenAiTextSse(EvalReplayUsage usage, string text)
    {
        var sb = new StringBuilder();
        var deltaFrame = JsonSerializer.Serialize(new
        {
            choices = new[] { new { delta = new { content = text } } }
        }, RpcJsonOptions.Default);
        sb.Append("data: ").Append(deltaFrame).Append("\n\n");

        var finalFrame = JsonSerializer.Serialize(new
        {
            choices = new[] { new { delta = new { }, finish_reason = "stop" } },
            usage = new
            {
                prompt_tokens = usage.PromptTokens,
                completion_tokens = usage.CompletionTokens,
                prompt_tokens_details = new { cached_tokens = usage.CachedTokens },
                cache_creation_input_tokens = usage.CacheWriteTokens
            }
        }, RpcJsonOptions.Default);
        sb.Append("data: ").Append(finalFrame).Append("\n\n");
        sb.Append("data: [DONE]\n\n");
        return sb.ToString();
    }

    private static string ExtractToolOutputText(string? resultJson)
    {
        if (string.IsNullOrWhiteSpace(resultJson))
        {
            return string.Empty;
        }

        try
        {
            using var doc = JsonDocument.Parse(resultJson);
            if (doc.RootElement.TryGetProperty("output", out var outEl) && outEl.ValueKind == JsonValueKind.String)
            {
                return outEl.GetString() ?? string.Empty;
            }
        }
        catch
        {
            // Fall back to raw text if ResultJson is not JSON.
        }

        return resultJson;
    }
}
