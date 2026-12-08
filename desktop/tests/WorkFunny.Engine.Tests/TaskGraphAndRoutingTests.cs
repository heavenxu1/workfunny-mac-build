using System.Net;
using System.Text;
using System.Text.Json;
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

public sealed class TaskGraphAndRoutingTests
{
    private sealed class ManualTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = startUtc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private static IReadOnlyList<ModelInfoDto> CreateSampleCatalog() =>
    [
        new("model-inaccessible-cheap", "Blocked Cheap", 0.05m, "enterprise", Accessible: false),
        new("model-fast", "Fast Mini", 0.2m, "free", Accessible: true),
        new("model-balanced", "Balanced Pro", 1.0m, "pro", Accessible: true),
        new("model-strong", "Strong Ultra", 3.5m, "pro", Accessible: true),
        new("model-inaccessible-ultra", "Blocked Ultra", 10.0m, "enterprise", Accessible: false)
    ];

    [Fact]
    public void SubagentPresets_ExposeExpectedFourPresetsAndToolPolicies()
    {
        Assert.Equal(4, SubagentPresets.All.Count);

        var explore = SubagentPresets.Resolve("explore");
        Assert.NotNull(explore);
        Assert.Equal(ModelTiers.Fast, explore.ModelTier);
        Assert.Equal("readonly", explore.WorkspaceScope);
        Assert.Equal(10, explore.MaxSteps);
        Assert.False(explore.SupportsOutputSchema);

        var docAnalyst = SubagentPresets.Resolve("DOC-ANALYST");
        Assert.NotNull(docAnalyst);
        Assert.Equal(ModelTiers.Fast, docAnalyst.ModelTier);
        Assert.Equal("readonly", docAnalyst.WorkspaceScope);
        Assert.Equal(8, docAnalyst.MaxSteps);
        Assert.True(docAnalyst.SupportsOutputSchema);
        Assert.NotNull(docAnalyst.AllowedTools);
        Assert.Contains("office_read", docAnalyst.AllowedTools);
        Assert.Contains("ocr_recognize", docAnalyst.AllowedTools);

        var planner = SubagentPresets.Resolve("planner");
        Assert.NotNull(planner);
        Assert.Equal(ModelTiers.Balanced, planner.ModelTier);
        Assert.Equal("readonly", planner.WorkspaceScope);
        Assert.Equal(12, planner.MaxSteps);

        var executor = SubagentPresets.Resolve("executor");
        Assert.NotNull(executor);
        Assert.Equal(ModelTiers.Inherit, executor.ModelTier);
        Assert.Equal("write", executor.WorkspaceScope);
        Assert.Equal(20, executor.MaxSteps);

        Assert.Null(SubagentPresets.Resolve("non-existent-preset"));
    }

    [Fact]
    public async Task SubagentModelRouter_SelectsByTier_ExcludingInaccessibleModels()
    {
        var router = new SubagentModelRouter(_ => Task.FromResult(CreateSampleCatalog()));

        var inherit = await router.SelectModelAsync(ModelTiers.Inherit, "parent-model");
        Assert.Equal("parent-model", inherit.ModelId);
        Assert.Equal(ModelTiers.Inherit, inherit.Tier);
        Assert.False(inherit.UsedFallback);

        var fast = await router.SelectModelAsync(ModelTiers.Fast, "parent-model");
        Assert.Equal("model-fast", fast.ModelId);
        Assert.Equal(0.2, fast.CreditMultiplier);
        Assert.False(fast.UsedFallback);

        var balanced = await router.SelectModelAsync(ModelTiers.Balanced, "parent-model");
        Assert.Equal("model-balanced", balanced.ModelId);
        Assert.Equal(1.0, balanced.CreditMultiplier);
        Assert.False(balanced.UsedFallback);

        var strong = await router.SelectModelAsync(ModelTiers.Strong, "parent-model");
        Assert.Equal("model-strong", strong.ModelId);
        Assert.Equal(3.5, strong.CreditMultiplier);
        Assert.False(strong.UsedFallback);
    }

    [Fact]
    public async Task SubagentModelRouter_BalancedSelectionIsNotSkewedByOutlierMultiplier()
    {
        IReadOnlyList<ModelInfoDto> skewed =
        [
            new("m-low", "Low", 0.1m, "free", Accessible: true),
            new("m-mid", "Mid", 0.3m, "free", Accessible: true),
            new("m-huge", "Huge", 20.0m, "pro", Accessible: true)
        ];
        var router = new SubagentModelRouter(_ => Task.FromResult(skewed));

        var balanced = await router.SelectModelAsync(ModelTiers.Balanced, "m-huge");
        Assert.Equal("m-mid", balanced.ModelId);
    }

    [Fact]
    public async Task SubagentModelRouter_DeterministicTieBreakOnEqualMultiplier()
    {
        IReadOnlyList<ModelInfoDto> tied =
        [
            new("zeta-fast", "Zeta", 0.25m, "free", Accessible: true),
            new("alpha-fast", "Alpha", 0.25m, "free", Accessible: true)
        ];
        var router = new SubagentModelRouter(_ => Task.FromResult(tied));

        var fast = await router.SelectModelAsync(ModelTiers.Fast, "parent-model");
        Assert.Equal("alpha-fast", fast.ModelId);
    }

    [Fact]
    public async Task SubagentModelRouter_RanksByRealPer1kCreditsWhenMultipliersAreUniform_NeverPicksExpensiveOpusForFast()
    {
        IReadOnlyList<ModelInfoDto> prodLikeCatalog =
        [
            new("claude-opus-5-5-high", "Claude Opus 5.5 High", 1.0m, "pro", Accessible: true, InputCreditsPer1k: 35m, OutputCreditsPer1k: 140m, DefaultMaxOutput: 16384),
            new("gemini-4-carbon-high", "Gemini 4 Carbon High", 1.0m, "free", Accessible: true, InputCreditsPer1k: 6m, OutputCreditsPer1k: 20m, DefaultMaxOutput: 16384),
            new("glm-5.3", "GLM-5.3", 1.0m, "free", Accessible: true, InputCreditsPer1k: 2.5m, OutputCreditsPer1k: 7.5m, DefaultMaxOutput: 16384),
            new("glm-5.3-flashx-legal", "GLM-5.3 FlashX Legal", 1.0m, "free", Accessible: true, InputCreditsPer1k: 1.0m, OutputCreditsPer1k: 2.0m, DefaultMaxOutput: 16384),
            new("glm-5.3-flash", "GLM-5.3 Flash", 1.0m, "free", Accessible: true, InputCreditsPer1k: 1.0m, OutputCreditsPer1k: 2.0m, DefaultMaxOutput: 16384)
        ];
        var router = new SubagentModelRouter(_ => Task.FromResult(prodLikeCatalog));

        var fast = await router.SelectModelAsync(ModelTiers.Fast, "glm-5.3");
        Assert.Equal("glm-5.3-flash", fast.ModelId);

        var strong = await router.SelectModelAsync(ModelTiers.Strong, "glm-5.3");
        Assert.Equal("claude-opus-5-5-high", strong.ModelId);

        var balanced = await router.SelectModelAsync(ModelTiers.Balanced, "glm-5.3");
        Assert.Equal("glm-5.3", balanced.ModelId);
    }

    [Fact]
    public async Task SubagentModelRouter_FallsBackToParent_WhenCatalogEmptyFetchFailsOrNoneAccessible()
    {
        var emptyRouter = new SubagentModelRouter(_ => Task.FromResult<IReadOnlyList<ModelInfoDto>>([]));
        var emptySel = await emptyRouter.SelectModelAsync(ModelTiers.Fast, "parent-fallback");
        Assert.Equal("parent-fallback", emptySel.ModelId);
        Assert.True(emptySel.UsedFallback);

        var failingRouter = new SubagentModelRouter(_ => throw new HttpRequestException("gateway offline"));
        var failSel = await failingRouter.SelectModelAsync(ModelTiers.Strong, "parent-fallback");
        Assert.Equal("parent-fallback", failSel.ModelId);
        Assert.True(failSel.UsedFallback);

        IReadOnlyList<ModelInfoDto> allLocked =
        [
            new("locked-1", "Locked 1", 0.2m, "pro", Accessible: false),
            new("locked-2", "Locked 2", 2.0m, "enterprise", Accessible: false)
        ];
        var lockedRouter = new SubagentModelRouter(_ => Task.FromResult(allLocked));
        var lockedSel = await lockedRouter.SelectModelAsync(ModelTiers.Balanced, "parent-fallback");
        Assert.Equal("parent-fallback", lockedSel.ModelId);
        Assert.True(lockedSel.UsedFallback);
    }

    [Fact]
    public async Task SubagentModelRouter_UsesTenMinuteCatalogCache_AndRefreshesAfterExpiry()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero));
        var fetchCount = 0;
        var currentFastId = "fast-v1";

        var router = new SubagentModelRouter(
            _ =>
            {
                Interlocked.Increment(ref fetchCount);
                IReadOnlyList<ModelInfoDto> catalog =
                [
                    new(currentFastId, "Fast", 0.2m, "free", Accessible: true),
                    new("strong-v1", "Strong", 2.0m, "pro", Accessible: true)
                ];
                return Task.FromResult(catalog);
            },
            timeProvider: clock);

        var first = await router.SelectModelAsync(ModelTiers.Fast, "parent-model");
        Assert.Equal("fast-v1", first.ModelId);
        Assert.Equal(1, fetchCount);

        // Within 10 minutes: cache hit, fetcher not called again
        clock.Advance(TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(59));
        currentFastId = "fast-v2";
        var second = await router.SelectModelAsync(ModelTiers.Fast, "parent-model");
        Assert.Equal("fast-v1", second.ModelId);
        Assert.Equal(1, fetchCount);

        // Past 10 minutes: cache expired, fetcher called again
        clock.Advance(TimeSpan.FromSeconds(2));
        var third = await router.SelectModelAsync(ModelTiers.Fast, "parent-model");
        Assert.Equal("fast-v2", third.ModelId);
        Assert.Equal(2, fetchCount);
    }

    [Fact]
    public async Task SubagentModelRouter_PresetRoutingForcesReadOnlyAndDowngradesInPlanOrAskMode()
    {
        var router = new SubagentModelRouter(_ => Task.FromResult(CreateSampleCatalog()));

        var executorInPlan = await router.ResolvePresetRoutingAsync(
            "executor",
            "parent-model",
            requestedTierOverride: ModelTiers.Strong,
            requestedScope: "write",
            isReadOnlyWorkMode: true);

        Assert.Equal("readonly", executorInPlan.WorkspaceScope);
        Assert.Equal(ModelTiers.Fast, executorInPlan.Tier);
        Assert.Equal("model-fast", executorInPlan.ModelId);

        var executorInStandard = await router.ResolvePresetRoutingAsync(
            "executor",
            "parent-model",
            isReadOnlyWorkMode: false);

        Assert.Equal("write", executorInStandard.WorkspaceScope);
        Assert.Equal(ModelTiers.Inherit, executorInStandard.Tier);
        Assert.Equal("parent-model", executorInStandard.ModelId);
        Assert.Equal(20, executorInStandard.MaxSteps);
    }

    [Fact]
    public void TurnBudgetTracker_ComputesCreditsWithMultiplier_AndEnforcesSoftAndHardLimits()
    {
        var singleBase = TurnBudgetTracker.ComputeStepCredits(1000, 1000, cachedTokens: 200, creditMultiplier: 1.0);
        var singleDouble = TurnBudgetTracker.ComputeStepCredits(1000, 1000, cachedTokens: 200, creditMultiplier: 2.0);
        // uncached=800*0.5=400, cached=200*0.1=20, completion=1000*1.5=1500 -> 1920/1000 = 1.92
        Assert.Equal(1.92, singleBase);
        Assert.Equal(3.84, singleDouble);
        Assert.Equal(0.0, TurnBudgetTracker.ComputeStepCredits(0, 0, 0, 2.0));

        var tracker = new TurnBudgetTracker(maxSteps: 10, maxCredits: 10.0, softConvergenceRatio: 0.85);
        for (var i = 0; i < 8; i++)
        {
            tracker.RecordStep(100, 100, 0, creditMultiplier: 1.0);
        }

        // 8/10 = 0.80 < 0.85
        Assert.False(tracker.ShouldSoftConverge);
        Assert.False(tracker.IsHardBudgetExceeded);

        // 9/10 = 0.90 >= 0.85 -> soft convergence triggered
        var step9 = tracker.RecordStep(100, 100, 0, creditMultiplier: 1.0);
        Assert.True(step9.ShouldSoftConverge);
        Assert.False(step9.IsHardBudgetExceeded);
        Assert.Equal("turn_step_soft_limit", step9.ConvergenceReason);

        // 10/10 -> hard exceeded
        var step10 = tracker.RecordStep(100, 100, 0, creditMultiplier: 1.0);
        Assert.True(step10.ShouldSoftConverge);
        Assert.True(step10.IsHardBudgetExceeded);

        // Credit-based soft & hard triggers
        var creditTracker = new TurnBudgetTracker(maxSteps: 100, maxCredits: 10.0, softConvergenceRatio: 0.85);
        var first = creditTracker.RecordStep(2000, 2000, 0, creditMultiplier: 2.15); // (1000+3000)/1000 * 2.15 = 8.6 >= 8.5
        Assert.True(first.ShouldSoftConverge);
        Assert.False(first.IsHardBudgetExceeded);
        Assert.Equal("turn_credit_soft_limit", first.ConvergenceReason);

        var second = creditTracker.RecordStep(1000, 1000, 0, creditMultiplier: 1.0); // +2.0 = 10.6 >= 10.0
        Assert.True(second.IsHardBudgetExceeded);
    }

    [Fact]
    public async Task TurnBudgetTracker_ConcurrentSubagentRecordingIsThreadSafe_AndRespectsSliceAndParentCaps()
    {
        var tracker = new TurnBudgetTracker(maxSteps: 50, maxCredits: 100.0, softConvergenceRatio: 0.85);
        var sliceA = tracker.CreateSubagentSlice("sub-a", maxSteps: 10, maxCredits: 20.0);
        var sliceB = tracker.CreateSubagentSlice("sub-b", maxSteps: 10, maxCredits: 20.0);

        var tasks = new List<Task>();
        for (var i = 0; i < 8; i++)
        {
            tasks.Add(Task.Run(() =>
            {
                sliceA.RecordStep(500, 200, 100, creditMultiplier: 1.0, cacheWriteTokens: 0, durationMs: 10);
                sliceB.RecordStep(600, 300, 200, creditMultiplier: 1.5, cacheWriteTokens: 0, durationMs: 15);
                tracker.RecordStep(400, 100, 50, creditMultiplier: 1.0, cacheWriteTokens: 0, durationMs: 5);
            }));
        }

        await Task.WhenAll(tasks);

        Assert.Equal(24, tracker.TotalSteps);
        Assert.Equal(8 * (500 + 600 + 400), tracker.PromptTokens);
        Assert.Equal(8 * (200 + 300 + 100), tracker.CompletionTokens);
        Assert.Equal(8 * (100 + 200 + 50), tracker.CachedTokens);

        var usageA = tracker.GetSubagentUsage("sub-a");
        var usageB = tracker.GetSubagentUsage("sub-b");
        Assert.NotNull(usageA);
        Assert.NotNull(usageB);
        Assert.Equal(8, usageA.StepCount);
        Assert.Equal(8, usageB.StepCount);
        Assert.Equal(sliceA.EstimatedCredits, usageA.EstimatedCredits);
        Assert.Equal(sliceB.EstimatedCredits, usageB.EstimatedCredits);

        // Slice A at 8/10 = 0.80 -> not soft converged yet; 9/10 -> slice soft converged even though parent is 25/50
        Assert.False(sliceA.ShouldSoftConverge);
        sliceA.RecordStep(100, 100, 0);
        Assert.True(sliceA.ShouldSoftConverge);
        Assert.False(tracker.ShouldSoftConverge);

        sliceA.RecordStep(100, 100, 0);
        Assert.True(sliceA.IsHardBudgetExceeded);
        Assert.False(tracker.IsHardBudgetExceeded);

        // Now test parent hard cap propagating down to a fresh slice with remaining local budget
        var tightParent = new TurnBudgetTracker(maxSteps: 3, maxCredits: 50.0);
        var childSlice = tightParent.CreateSubagentSlice("sub-c", maxSteps: 20, maxCredits: 50.0);
        tightParent.RecordStep(100, 100, 0);
        tightParent.RecordStep(100, 100, 0);
        tightParent.RecordStep(100, 100, 0);

        Assert.True(tightParent.IsHardBudgetExceeded);
        Assert.True(childSlice.IsHardBudgetExceeded);
        Assert.True(childSlice.ShouldSoftConverge);
    }

    [Fact]
    public void TaskGraphEngine_ValidateAcyclicAndReferences_SupportsValidDag_AndDetectsCyclesAndMissingDeps()
    {
        var validDag = new List<TaskNodeDto>
        {
            new("t1", "Read spec", TaskNodeStatus.Pending, []),
            new("t2", "Build router", TaskNodeStatus.Pending, ["t1"]),
            new("t3", "Build tracker", TaskNodeStatus.Pending, ["t1"]),
            new("t4", "Run tests", TaskNodeStatus.Pending, ["t2", "t3"])
        };

        var ok = TaskGraphEngine.ValidateAcyclicAndReferences(validDag);
        Assert.True(ok.IsValid);
        Assert.Equal(4, ok.TopologicalOrder.Count);
        var orderIndex = ok.TopologicalOrder.Select((id, idx) => (id, idx)).ToDictionary(x => x.id, x => x.idx);
        Assert.True(orderIndex["t1"] < orderIndex["t2"]);
        Assert.True(orderIndex["t1"] < orderIndex["t3"]);
        Assert.True(orderIndex["t2"] < orderIndex["t4"]);
        Assert.True(orderIndex["t3"] < orderIndex["t4"]);

        // 2-node cycle: A <-> B
        var twoNodeCycle = new List<TaskNodeDto>
        {
            new("A", "Step A", TaskNodeStatus.Pending, ["B"]),
            new("B", "Step B", TaskNodeStatus.Pending, ["A"])
        };
        var cycle2 = TaskGraphEngine.ValidateAcyclicAndReferences(twoNodeCycle);
        Assert.False(cycle2.IsValid);
        Assert.Contains("A", cycle2.CycleNodeIds);
        Assert.Contains("B", cycle2.CycleNodeIds);

        // 3-node cycle with an acyclic root R -> C1 -> C2 -> C3 -> C1
        var threeNodeCycle = new List<TaskNodeDto>
        {
            new("R", "Root", TaskNodeStatus.Pending, []),
            new("C1", "Cycle 1", TaskNodeStatus.Pending, ["R", "C3"]),
            new("C2", "Cycle 2", TaskNodeStatus.Pending, ["C1"]),
            new("C3", "Cycle 3", TaskNodeStatus.Pending, ["C2"])
        };
        var cycle3 = TaskGraphEngine.ValidateAcyclicAndReferences(threeNodeCycle);
        Assert.False(cycle3.IsValid);
        Assert.DoesNotContain("R", cycle3.CycleNodeIds);
        Assert.Equal(3, cycle3.CycleNodeIds.Count);

        // Missing dependency reference
        var missingDep = new List<TaskNodeDto>
        {
            new("t1", "Task 1", TaskNodeStatus.Pending, ["ghost-task"])
        };
        var missingResult = TaskGraphEngine.ValidateAcyclicAndReferences(missingDep);
        Assert.False(missingResult.IsValid);
        Assert.Contains("ghost-task", missingResult.ErrorMessage);

        // Duplicate task IDs
        var duplicateIds = new List<TaskNodeDto>
        {
            new("dup", "First", TaskNodeStatus.Pending, []),
            new("dup", "Second", TaskNodeStatus.Pending, [])
        };
        var dupResult = TaskGraphEngine.ValidateAcyclicAndReferences(duplicateIds);
        Assert.False(dupResult.IsValid);
        Assert.Contains("Duplicate", dupResult.ErrorMessage);
    }

    [Fact]
    public void TaskGraphEngine_UpdateTaskStatus_BlocksStepSkipping_AndRequiresVerificationNoteForAcceptanceCriteria()
    {
        IReadOnlyList<TaskNodeDto> tasks =
        [
            new("t1", "Implement core", TaskNodeStatus.Pending, [], AcceptanceCriteria: "Builds cleanly"),
            new("t2", "Verify core", TaskNodeStatus.Pending, ["t1"], AcceptanceCriteria: "All unit tests pass")
        ];

        // Negative: cannot start or complete t2 while t1 is still pending
        var skipToInProgress = TaskGraphEngine.UpdateTaskStatus(tasks, "t2", TaskNodeStatus.InProgress);
        Assert.False(skipToInProgress.Succeeded);
        Assert.Equal("DEPENDENCY_NOT_DONE", skipToInProgress.ErrorCode);

        var skipToDone = TaskGraphEngine.UpdateTaskStatus(tasks, "t2", TaskNodeStatus.Done, verificationNote: "Tried to skip");
        Assert.False(skipToDone.Succeeded);
        Assert.Equal("DEPENDENCY_NOT_DONE", skipToDone.ErrorCode);

        // Positive: move t1 to in_progress
        var startT1 = TaskGraphEngine.UpdateTaskStatus(tasks, "t1", TaskNodeStatus.InProgress);
        Assert.True(startT1.Succeeded);

        // Negative: cannot start t2 while t1 is only in_progress
        var skipWhileInProgress = TaskGraphEngine.UpdateTaskStatus(startT1.UpdatedTasks, "t2", TaskNodeStatus.InProgress);
        Assert.False(skipWhileInProgress.Succeeded);
        Assert.Equal("DEPENDENCY_NOT_DONE", skipWhileInProgress.ErrorCode);

        // Negative: t1 has AcceptanceCriteria, so marking done without VerificationNote must be blocked
        var doneWithoutNote = TaskGraphEngine.UpdateTaskStatus(startT1.UpdatedTasks, "t1", TaskNodeStatus.Done, verificationNote: "   ");
        Assert.False(doneWithoutNote.Succeeded);
        Assert.Equal("VERIFICATION_NOTE_REQUIRED", doneWithoutNote.ErrorCode);

        // Positive: mark t1 done with VerificationNote & artifacts
        var doneT1 = TaskGraphEngine.UpdateTaskStatus(
            startT1.UpdatedTasks,
            "t1",
            TaskNodeStatus.Done,
            verificationNote: "dotnet build passed with 0 errors",
            artifacts: ["TaskGraphEngine.cs"]);
        Assert.True(doneT1.Succeeded);
        Assert.Equal(TaskNodeStatus.Done, doneT1.UpdatedTask!.Status);
        Assert.Equal("dotnet build passed with 0 errors", doneT1.UpdatedTask.VerificationNote);
        Assert.Equal(["TaskGraphEngine.cs"], doneT1.UpdatedTask.Artifacts);

        // Positive: now t2 can transition to in_progress and done (with VerificationNote)
        var startT2 = TaskGraphEngine.UpdateTaskStatus(doneT1.UpdatedTasks, "t2", TaskNodeStatus.InProgress);
        Assert.True(startT2.Succeeded);
        var doneT2 = TaskGraphEngine.UpdateTaskStatus(startT2.UpdatedTasks, "t2", TaskNodeStatus.Done, verificationNote: "12/12 tests passed");
        Assert.True(doneT2.Succeeded);
        Assert.False(TaskGraphEngine.HasPendingOrInProgressTasks(doneT2.UpdatedTasks));
    }

    [Fact]
    public void TaskGraphEngine_TransitionPlanState_EnforcesValidAndRejectsIllegalTransitions()
    {
        // Happy path
        Assert.True(TaskGraphEngine.TransitionPlanState(PlanStates.Idle, PlanStates.Planning).Succeeded);
        Assert.True(TaskGraphEngine.TransitionPlanState(PlanStates.Planning, PlanStates.AwaitingApproval).Succeeded);
        Assert.True(TaskGraphEngine.TransitionPlanState(PlanStates.AwaitingApproval, PlanStates.Executing).Succeeded);
        Assert.True(TaskGraphEngine.TransitionPlanState(PlanStates.Executing, PlanStates.Verifying).Succeeded);
        Assert.True(TaskGraphEngine.TransitionPlanState(PlanStates.Verifying, PlanStates.Completed).Succeeded);

        // Valid recovery / feedback transitions
        Assert.True(TaskGraphEngine.TransitionPlanState(PlanStates.AwaitingApproval, PlanStates.Planning).Succeeded);
        Assert.True(TaskGraphEngine.TransitionPlanState(PlanStates.Executing, PlanStates.Planning).Succeeded);
        Assert.True(TaskGraphEngine.TransitionPlanState(PlanStates.Verifying, PlanStates.Executing).Succeeded);

        // Illegal transitions
        Assert.False(TaskGraphEngine.TransitionPlanState(PlanStates.Idle, PlanStates.Executing).Succeeded);
        Assert.False(TaskGraphEngine.TransitionPlanState(PlanStates.Idle, PlanStates.Completed).Succeeded);
        Assert.False(TaskGraphEngine.TransitionPlanState(PlanStates.Planning, PlanStates.Completed).Succeeded);
        Assert.False(TaskGraphEngine.TransitionPlanState(PlanStates.Planning, PlanStates.Executing).Succeeded);
        Assert.False(TaskGraphEngine.TransitionPlanState(PlanStates.AwaitingApproval, PlanStates.Completed).Succeeded);
        Assert.False(TaskGraphEngine.TransitionPlanState(PlanStates.Completed, PlanStates.Executing).Succeeded);
        Assert.False(TaskGraphEngine.TransitionPlanState("unknown_state", PlanStates.Planning).Succeeded);
    }

    [Fact]
    public void TaskGraphEngine_ZoneDSummaryAndHelpers_ReflectPendingAndReadyTasks()
    {
        IReadOnlyList<TaskNodeDto> tasks =
        [
            new("t1", "Survey codebase", TaskNodeStatus.Done, []),
            new("t2", "Implement engine", TaskNodeStatus.InProgress, ["t1"]),
            new("t3", "Run QA", TaskNodeStatus.Pending, ["t2"]),
            new("t4", "Update docs", TaskNodeStatus.Pending, ["t1"])
        ];

        Assert.True(TaskGraphEngine.HasPendingOrInProgressTasks(tasks));
        var ready = TaskGraphEngine.GetReadyTasks(tasks);
        Assert.Single(ready);
        Assert.Equal("t4", ready[0].Id);

        var plan = new SessionPlanDto(
            "plan-1",
            "sess-1",
            PlanStates.Executing,
            "Wave 2 Core",
            "# Plan",
            tasks,
            ClearedContextOnApprove: true,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);

        var summary = TaskGraphEngine.FormatZoneDSummary(plan);
        Assert.Contains("Wave 2 Core", summary);
        Assert.Contains("state=executing", summary);
        Assert.Contains("progress=1/4", summary);
        Assert.Contains("[in_progress] t2: Implement engine <- [t1]", summary);
        Assert.Contains("[pending] t3: Run QA <- [t2]", summary);
    }

    [Fact]
    public async Task SubagentModelRouter_ConcurrentGetCatalogAndInvalidateCache_RemainConsistent()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero));
        var generation = 0;

        var router = new SubagentModelRouter(
            async ct =>
            {
                await Task.Yield();
                var gen = Interlocked.Increment(ref generation);
                IReadOnlyList<ModelInfoDto> list =
                [
                    new($"fast-gen-{gen}", "Fast", 0.2m, "free", Accessible: true),
                    new($"strong-gen-{gen}", "Strong", 2.0m, "pro", Accessible: true)
                ];
                return list;
            },
            timeProvider: clock);

        var workers = new List<Task>();
        for (var i = 0; i < 24; i++)
        {
            var idx = i;
            workers.Add(Task.Run(async () =>
            {
                for (var iter = 0; iter < 10; iter++)
                {
                    if ((idx + iter) % 5 == 0)
                    {
                        router.InvalidateCache();
                    }

                    var catalog = await router.GetCatalogAsync();
                    Assert.NotEmpty(catalog);
                    Assert.All(catalog, m => Assert.False(string.IsNullOrWhiteSpace(m.Id)));

                    var sel = await router.SelectModelAsync(ModelTiers.Fast, "parent-model");
                    Assert.StartsWith("fast-gen-", sel.ModelId, StringComparison.Ordinal);
                    Assert.False(sel.UsedFallback);
                }
            }));
        }

        await Task.WhenAll(workers);
    }

    [Fact]
    public void TurnBudgetTracker_ClampsCachedTokensAndExtremeMultipliers_WithoutInfinityPollution()
    {
        // cachedTokens > promptTokens must be clamped to promptTokens (1000 cached * 0.1 / 1000 = 0.1)
        var clamped = TurnBudgetTracker.ComputeStepCredits(promptTokens: 1000, completionTokens: 0, cachedTokens: 9_999_999, creditMultiplier: 1.0);
        Assert.Equal(0.1, clamped);

        // Negative promptTokens clamps cachedTokens to 0
        var negPrompt = TurnBudgetTracker.ComputeStepCredits(promptTokens: -500, completionTokens: 1000, cachedTokens: 500, creditMultiplier: 1.0);
        Assert.Equal(1.5, negPrompt);

        // All negative/zero tokens -> 0.0
        Assert.Equal(0.0, TurnBudgetTracker.ComputeStepCredits(-10, -20, -30, creditMultiplier: 5.0, cacheWriteTokens: -40));

        // Negative, NaN, Infinity multipliers fall back to 1.0; huge finite multiplier must stay finite
        Assert.Equal(2.0, TurnBudgetTracker.ComputeStepCredits(1000, 1000, 0, creditMultiplier: -3.0));
        Assert.Equal(2.0, TurnBudgetTracker.ComputeStepCredits(1000, 1000, 0, creditMultiplier: double.NaN));
        Assert.Equal(2.0, TurnBudgetTracker.ComputeStepCredits(1000, 1000, 0, creditMultiplier: double.PositiveInfinity));
        Assert.Equal(2.0, TurnBudgetTracker.ComputeStepCredits(1000, 1000, 0, creditMultiplier: double.NegativeInfinity));

        var huge = TurnBudgetTracker.ComputeStepCredits(1000, 1000, 0, creditMultiplier: 1e308);
        Assert.True(double.IsFinite(huge));
        Assert.True(huge > 0);

        var tracker = new TurnBudgetTracker(maxSteps: 10, maxCredits: 5.0);
        var step = tracker.RecordStep(1000, 1000, 5000, creditMultiplier: 1e308);
        Assert.True(double.IsFinite(step.StepCredits));
        Assert.True(double.IsFinite(tracker.EstimatedCredits));
        Assert.True(step.IsHardBudgetExceeded);
        Assert.True(tracker.IsHardBudgetExceeded);
        Assert.Equal(1000, tracker.CachedTokens);
    }

    [Fact]
    public void TaskGraphEngine_SupportsFailedStatus_AndReportsSelfLoopAsTaskGraphCycle()
    {
        Assert.True(TaskNodeStatus.IsValid(TaskNodeStatus.Failed));
        Assert.Equal(TaskNodeStatus.Failed, TaskNodeStatus.Normalize("FAILED"));

        IReadOnlyList<TaskNodeDto> failedTasks =
        [
            new("t1", "Build", TaskNodeStatus.Done, []),
            new("t2", "Verify", TaskNodeStatus.Failed, ["t1"])
        ];
        Assert.False(TaskGraphEngine.HasPendingOrInProgressTasks(failedTasks));
        Assert.True(TaskGraphEngine.HasIncompleteTasks(failedTasks));
        Assert.Contains("failed=1", TaskGraphEngine.FormatZoneDSummary(failedTasks, PlanStates.Executing, "Build Plan"));

        // Self-loop must return CycleNodeIds = ["self-1"] and UpdateTaskStatus must report TASK_GRAPH_CYCLE
        IReadOnlyList<TaskNodeDto> selfLoopGraph =
        [
            new("root", "Root", TaskNodeStatus.Pending, []),
            new("self-1", "Self loop", TaskNodeStatus.Pending, ["self-1"])
        ];

        var validation = TaskGraphEngine.ValidateAcyclicAndReferences(selfLoopGraph);
        Assert.False(validation.IsValid);
        Assert.Equal(["self-1"], validation.CycleNodeIds);

        var update = TaskGraphEngine.UpdateTaskStatus(selfLoopGraph, "root", TaskNodeStatus.Done);
        Assert.False(update.Succeeded);
        Assert.Equal("TASK_GRAPH_CYCLE", update.ErrorCode);
    }

    [Fact]
    public void SubagentRunner_MonotonicNarrowingHelpers_NeverWidenScopeAndFailClosedOnDisjoint()
    {
        // Allowlist intersection
        Assert.Equal(["read_file"], SubagentRunner.IntersectAllowlists(["read_file", "rg_search"], ["read_file", "write_file"]));
        Assert.Equal(["read_file", "rg_search"], SubagentRunner.IntersectAllowlists(["read_file", "rg_search"], null));
        Assert.Empty(SubagentRunner.IntersectAllowlists(["read_file"], ["rg_search"])!);

        // AllowedPaths intersection (semantic prefix containment + disjoint sentinel)
        var narrowedSub = SubagentRunner.IntersectAllowedPaths(["src"], ["src/Engine"], @"C:\repo");
        Assert.Equal(["src/Engine"], narrowedSub);

        var keptParent = SubagentRunner.IntersectAllowedPaths(["src/Engine"], ["src"], @"C:\repo");
        Assert.Equal(["src/Engine"], keptParent);

        var disjoint = SubagentRunner.IntersectAllowedPaths(["src"], ["tests"], @"C:\repo");
        Assert.NotNull(disjoint);
        Assert.Equal(["__workfunny_no_allowed_paths__"], disjoint);

        // JsonElement normalization
        using var doc = JsonDocument.Parse("""{"s":"hello","n":null,"arr":[1,2]}""");
        Assert.Equal("hello", SubagentRunner.NormalizeMessageContent(doc.RootElement.GetProperty("s")));
        Assert.Null(SubagentRunner.NormalizeMessageContent(doc.RootElement.GetProperty("n")));
        Assert.IsType<JsonElement>(SubagentRunner.NormalizeMessageContent(doc.RootElement.GetProperty("arr")));
    }

    [Fact]
    public async Task SubagentRunner_PersistsIntermediateToolMessages_PreservesPresetAndRepairsDanglingOnResume()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"wf_subrunner_tgr_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var wsDir = Path.Combine(tempDir, "ws");
            Directory.CreateDirectory(Path.Combine(wsDir, "sub"));
            File.WriteAllText(Path.Combine(wsDir, "sub", "data.txt"), "SUBAGENT_DATA_99");

            var store = new DpapiTokenStore(tempDir);
            await store.SaveSessionAsync(new AuthSessionDto("jwt-sub-tgr", new AuthUserDto("u1", "a@b.com", "Alice", "personal", "org1")));

            var seenResumedRequestBodies = new List<string>();
            var handler = new StubHttpMessageHandler(async (req, _) =>
            {
                if (req.RequestUri!.AbsolutePath == "/api/model-gateway/v1/chat/completions")
                {
                    var body = await req.Content!.ReadAsStringAsync();
                    if (body.Contains("RESUME_AFTER_CRASH", StringComparison.Ordinal))
                    {
                        seenResumedRequestBodies.Add(body);
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(
                                "data: {\"choices\":[{\"delta\":{\"content\":\"RESUMED_OK\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":30,\"completion_tokens\":10}}\n\ndata: [DONE]\n\n",
                                Encoding.UTF8,
                                "text/event-stream")
                        };
                    }

                    if (!body.Contains("\"role\":\"tool\"", StringComparison.Ordinal))
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(
                                """
                                data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_sub_read_1","type":"function","function":{"name":"read_file","arguments":"{\"path\":\"sub/data.txt\"}"}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":20,"completion_tokens":8}}

                                data: [DONE]

                                """,
                                Encoding.UTF8,
                                "text/event-stream")
                        };
                    }

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            "data: {\"choices\":[{\"delta\":{\"content\":\"FOUND_99\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":25,\"completion_tokens\":6}}\n\ndata: [DONE]\n\n",
                            Encoding.UTF8,
                            "text/event-stream")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var http = new HttpClient(handler);
            var api = new CloudApiClient(http, store);
            var db = new AppDatabase(Path.Combine(tempDir, "sub.db"));
            var skills = new SkillLoader(Path.Combine(tempDir, "skills"));
            var experts = new ExpertManager(db, skills);
            experts.SaveExpert(new ExpertSaveRequest(
                Id: "exp-override",
                Name: "Override Expert",
                Description: "Test",
                SystemPrompt: "Expert prompt",
                EnabledSkills: [],
                DefaultModel: "expert-should-not-win-over-preset"));

            var router = new SubagentModelRouter(_ => Task.FromResult(CreateSampleCatalog()));
            var runner = new SubagentRunner(
                () => new AgentLoop(
                    api,
                    db,
                    new WorkspaceFileTools(db),
                    new RgSearchTool(),
                    new CommandTool(),
                    new PermissionGuard(),
                    new OfficeEngine(),
                    experts: experts,
                    skills: skills,
                    spillManager: new ToolOutputSpillManager(Path.Combine(tempDir, "spill")),
                    ruleLoader: new WorkspaceRuleLoader(Path.Combine(tempDir, "user-rules")),
                    permissionPolicy: new PermissionPolicyEngine(new PermissionPolicyEngineOptions
                    {
                        WorkspaceRoot = wsDir,
                        UserGlobalPolicyPath = Path.Combine(tempDir, "user-permissions.json")
                    })),
                experts,
                skills,
                db: db,
                modelRouter: router);

            db.EnsureSession("sess-sub", "Sub Session", "parent-model", null, null, WorkModes.Standard);

            // Role matches "explore" preset with preset=null -> routingPlan.PresetName is "explore", so expert.DefaultModel must NOT override!
            var first = await runner.RunWithResultAsync(
                sessionId: "sess-sub",
                turnId: "t1",
                role: "explore",
                task: "Read sub/data.txt",
                modelId: "parent-model",
                workspaceRoot: wsDir,
                workspaceScope: "write",
                allowedTools: null,
                expertId: "exp-override",
                emit: (_, _) => { },
                ct: CancellationToken.None,
                parentPermissionMode: PermissionModes.AutoExecute);

            Assert.Equal("explore", first.Preset);
            Assert.Equal("model-fast", first.ModelId);
            Assert.Equal("FOUND_99", first.FinalContent);

            var savedRun = db.GetSubagentRun(first.SubagentId)!;
            Assert.Equal("explore", savedRun.Preset);
            Assert.Equal("readonly", savedRun.WorkspaceScope);
            Assert.Contains("call_sub_read_1", savedRun.MessagesJson);
            Assert.Contains("SUBAGENT_DATA_99", savedRun.MessagesJson);
            Assert.Contains("FOUND_99", savedRun.MessagesJson);

            // Inject a dangling assistant(tool_calls) into MessagesJson and resume while trying to switch to preset="executor"
            var parsedMsgs = JsonSerializer.Deserialize<List<ChatCompletionMessage>>(savedRun.MessagesJson, RpcJsonOptions.Default)!;
            parsedMsgs.Add(new ChatCompletionMessage(
                "assistant",
                null,
                ToolCalls: [new ChatToolCallPayload("dangling_call_99", "function", new ChatToolCallFunction("read_file", "{\"path\":\"sub/data.txt\"}"))]));
            db.SaveSubagentRun(savedRun with { MessagesJson = JsonSerializer.Serialize(parsedMsgs, RpcJsonOptions.Default) });

            var resumed = await runner.RunWithResultAsync(
                sessionId: "sess-sub",
                turnId: "t2",
                role: "executor",
                task: "RESUME_AFTER_CRASH",
                modelId: "parent-model",
                workspaceRoot: wsDir,
                workspaceScope: "write",
                allowedTools: null,
                expertId: null,
                emit: (_, _) => { },
                ct: CancellationToken.None,
                parentPermissionMode: PermissionModes.AutoExecute,
                preset: "executor",
                resumeSubagentId: first.SubagentId,
                allowedPaths: ["sub"]);

            Assert.Equal("explore", resumed.Preset);
            Assert.Single(seenResumedRequestBodies);
            var reqBody = seenResumedRequestBodies[0];
            Assert.Contains("[TOOL_INTERRUPTED]", reqBody);
            Assert.Contains("dangling_call_99", reqBody);
            Assert.Contains("Allowed path scope: sub.", reqBody);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }
}
