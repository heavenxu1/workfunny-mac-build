using System.Text;
using WorkFunny.Contracts.Dto;

namespace WorkFunny.Engine.Agent;

public sealed record TaskGraphValidationResult(
    bool IsValid,
    IReadOnlyList<string> TopologicalOrder,
    string? ErrorMessage,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> CycleNodeIds);

public sealed record TaskStatusUpdateResult(
    bool Succeeded,
    IReadOnlyList<TaskNodeDto> UpdatedTasks,
    TaskNodeDto? UpdatedTask,
    string? ErrorCode,
    string? ErrorMessage);

public sealed record PlanTransitionResult(
    bool Succeeded,
    string CurrentState,
    string TargetState,
    string ResultingState,
    string? ErrorMessage);

/// <summary>
/// Validates Plan/TaskGraph DAG acyclicity (Kahn's algorithm), enforces dependency and
/// verification-note gates on status updates, and governs the Plan Mode state machine.
/// </summary>
public static class TaskGraphEngine
{
    private static readonly IReadOnlyDictionary<string, HashSet<string>> AllowedPlanTransitions =
        new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            [PlanStates.Idle] = [PlanStates.Planning],
            [PlanStates.Planning] = [PlanStates.AwaitingApproval],
            [PlanStates.AwaitingApproval] = [PlanStates.Executing, PlanStates.Planning],
            [PlanStates.Executing] = [PlanStates.Verifying, PlanStates.Planning],
            [PlanStates.Verifying] = [PlanStates.Completed, PlanStates.Executing],
            [PlanStates.Completed] = []
        };

    public static TaskGraphValidationResult ValidateAcyclicAndReferences(IReadOnlyList<TaskNodeDto> tasks)
    {
        ArgumentNullException.ThrowIfNull(tasks);

        if (tasks.Count == 0)
        {
            return new TaskGraphValidationResult(
                IsValid: true,
                TopologicalOrder: Array.Empty<string>(),
                ErrorMessage: null,
                Errors: Array.Empty<string>(),
                CycleNodeIds: Array.Empty<string>());
        }

        var errors = new List<string>();
        var nodesById = new Dictionary<string, TaskNodeDto>(StringComparer.OrdinalIgnoreCase);

        foreach (var task in tasks)
        {
            if (string.IsNullOrWhiteSpace(task.Id))
            {
                errors.Add("Task node ID cannot be empty or whitespace.");
                continue;
            }

            if (!nodesById.TryAdd(task.Id, task))
            {
                errors.Add($"Duplicate task node ID '{task.Id}'.");
            }

            if (!TaskNodeStatus.IsValid(task.Status))
            {
                errors.Add($"Task '{task.Id}' has invalid status '{task.Status}'.");
            }
        }

        if (errors.Count > 0)
        {
            return new TaskGraphValidationResult(
                IsValid: false,
                TopologicalOrder: Array.Empty<string>(),
                ErrorMessage: string.Join(" ", errors),
                Errors: errors,
                CycleNodeIds: Array.Empty<string>());
        }

        var inDegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var dependents = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var task in tasks)
        {
            inDegree[task.Id] = 0;
            dependents[task.Id] = new List<string>();
        }

        var selfLoopIds = new List<string>();
        var hasStructuralDepError = false;
        foreach (var task in tasks)
        {
            if (task.DependsOn is null || task.DependsOn.Count == 0)
            {
                continue;
            }

            var seenDeps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawDepId in task.DependsOn)
            {
                if (string.IsNullOrWhiteSpace(rawDepId))
                {
                    errors.Add($"Task '{task.Id}' contains an empty dependency ID.");
                    hasStructuralDepError = true;
                    continue;
                }

                if (!nodesById.TryGetValue(rawDepId, out var depNode))
                {
                    errors.Add($"Task '{task.Id}' depends on unknown task '{rawDepId}'.");
                    hasStructuralDepError = true;
                    continue;
                }

                if (string.Equals(task.Id, depNode.Id, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"Task '{task.Id}' cannot depend on itself.");
                    if (!selfLoopIds.Contains(task.Id, StringComparer.OrdinalIgnoreCase))
                    {
                        selfLoopIds.Add(task.Id);
                    }
                }

                if (seenDeps.Add(depNode.Id))
                {
                    dependents[depNode.Id].Add(task.Id);
                    inDegree[task.Id]++;
                }
            }
        }

        if (hasStructuralDepError)
        {
            return new TaskGraphValidationResult(
                IsValid: false,
                TopologicalOrder: Array.Empty<string>(),
                ErrorMessage: string.Join(" ", errors),
                Errors: errors,
                CycleNodeIds: selfLoopIds);
        }

        // Kahn's topological sort
        var queue = new Queue<string>();
        foreach (var task in tasks)
        {
            if (inDegree[task.Id] == 0)
            {
                queue.Enqueue(task.Id);
            }
        }

        var topoOrder = new List<string>(tasks.Count);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (queue.Count > 0)
        {
            var currentId = queue.Dequeue();
            topoOrder.Add(currentId);
            visited.Add(currentId);

            foreach (var nextId in dependents[currentId])
            {
                inDegree[nextId]--;
                if (inDegree[nextId] == 0)
                {
                    queue.Enqueue(nextId);
                }
            }
        }

        if (topoOrder.Count != tasks.Count)
        {
            var cycleNodes = tasks
                .Where(t => !visited.Contains(t.Id))
                .Select(t => t.Id)
                .ToList();
            var cycleMsg = selfLoopIds.Count > 0 && cycleNodes.All(id => selfLoopIds.Contains(id, StringComparer.OrdinalIgnoreCase))
                ? string.Join(" ", errors)
                : $"Task graph contains a dependency cycle involving: {string.Join(", ", cycleNodes)}.";
            if (!errors.Contains(cycleMsg, StringComparer.Ordinal))
            {
                errors.Add(cycleMsg);
            }
            return new TaskGraphValidationResult(
                IsValid: false,
                TopologicalOrder: topoOrder,
                ErrorMessage: string.Join(" ", errors),
                Errors: errors,
                CycleNodeIds: cycleNodes);
        }

        return new TaskGraphValidationResult(
            IsValid: true,
            TopologicalOrder: topoOrder,
            ErrorMessage: null,
            Errors: Array.Empty<string>(),
            CycleNodeIds: Array.Empty<string>());
    }

    public static TaskStatusUpdateResult UpdateTaskStatus(
        IReadOnlyList<TaskNodeDto> tasks,
        string taskId,
        string newStatus,
        string? verificationNote = null,
        IReadOnlyList<string>? artifacts = null)
    {
        ArgumentNullException.ThrowIfNull(tasks);

        if (string.IsNullOrWhiteSpace(taskId))
        {
            return new TaskStatusUpdateResult(false, tasks, null, "INVALID_TASK_ID", "Task ID cannot be empty.");
        }

        if (!TaskNodeStatus.IsValid(newStatus))
        {
            return new TaskStatusUpdateResult(false, tasks, null, "INVALID_STATUS", $"Invalid task status '{newStatus}'.");
        }

        var targetIndex = -1;
        for (var i = 0; i < tasks.Count; i++)
        {
            if (string.Equals(tasks[i].Id, taskId, StringComparison.OrdinalIgnoreCase))
            {
                targetIndex = i;
                break;
            }
        }

        if (targetIndex < 0)
        {
            return new TaskStatusUpdateResult(false, tasks, null, "TASK_NOT_FOUND", $"Task '{taskId}' was not found in task graph.");
        }

        var target = tasks[targetIndex];
        var graphValidation = ValidateAcyclicAndReferences(tasks);
        if (!graphValidation.IsValid)
        {
            return new TaskStatusUpdateResult(
                false,
                tasks,
                null,
                graphValidation.CycleNodeIds.Count > 0 ? "TASK_GRAPH_CYCLE" : "INVALID_TASK_GRAPH",
                graphValidation.ErrorMessage);
        }

        if (newStatus is TaskNodeStatus.InProgress or TaskNodeStatus.Done && target.DependsOn is { Count: > 0 })
        {
            var tasksById = tasks.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);
            var incompleteDeps = new List<string>();
            foreach (var depId in target.DependsOn)
            {
                if (!tasksById.TryGetValue(depId, out var depTask))
                {
                    incompleteDeps.Add($"{depId}(missing)");
                }
                else if (!string.Equals(depTask.Status, TaskNodeStatus.Done, StringComparison.Ordinal))
                {
                    incompleteDeps.Add($"{depTask.Id}({depTask.Status})");
                }
            }

            if (incompleteDeps.Count > 0)
            {
                return new TaskStatusUpdateResult(
                    false,
                    tasks,
                    null,
                    "DEPENDENCY_NOT_DONE",
                    $"Cannot transition task '{target.Id}' to '{newStatus}' before all dependencies are '{TaskNodeStatus.Done}': {string.Join(", ", incompleteDeps)}.");
            }
        }

        var effectiveVerificationNote = !string.IsNullOrWhiteSpace(verificationNote)
            ? verificationNote.Trim()
            : target.VerificationNote;

        if (string.Equals(newStatus, TaskNodeStatus.Done, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(target.AcceptanceCriteria) &&
            string.IsNullOrWhiteSpace(effectiveVerificationNote))
        {
            return new TaskStatusUpdateResult(
                false,
                tasks,
                null,
                "VERIFICATION_NOTE_REQUIRED",
                $"Task '{target.Id}' defines AcceptanceCriteria and cannot be marked '{TaskNodeStatus.Done}' without a non-empty VerificationNote.");
        }

        var updatedTask = target with
        {
            Status = newStatus,
            VerificationNote = effectiveVerificationNote,
            Artifacts = artifacts ?? target.Artifacts
        };

        var updatedList = tasks.ToList();
        updatedList[targetIndex] = updatedTask;

        return new TaskStatusUpdateResult(true, updatedList, updatedTask, null, null);
    }

    public static PlanTransitionResult TransitionPlanState(string currentState, string targetState)
    {
        if (!PlanStates.IsValid(currentState))
        {
            return new PlanTransitionResult(
                false,
                currentState,
                targetState,
                currentState,
                $"Invalid current plan state '{currentState}'.");
        }

        if (!PlanStates.IsValid(targetState))
        {
            return new PlanTransitionResult(
                false,
                currentState,
                targetState,
                currentState,
                $"Invalid target plan state '{targetState}'.");
        }

        if (!AllowedPlanTransitions.TryGetValue(currentState, out var allowedTargets) ||
            !allowedTargets.Contains(targetState))
        {
            return new PlanTransitionResult(
                false,
                currentState,
                targetState,
                currentState,
                $"Illegal plan state transition '{currentState}' -> '{targetState}'.");
        }

        return new PlanTransitionResult(
            true,
            currentState,
            targetState,
            targetState,
            null);
    }

    public static bool HasPendingOrInProgressTasks(IReadOnlyList<TaskNodeDto>? tasks)
    {
        if (tasks is null || tasks.Count == 0)
        {
            return false;
        }

        foreach (var task in tasks)
        {
            if (task.Status is TaskNodeStatus.Pending or TaskNodeStatus.InProgress)
            {
                return true;
            }
        }

        return false;
    }

    public static bool HasIncompleteTasks(IReadOnlyList<TaskNodeDto>? tasks)
    {
        if (tasks is null || tasks.Count == 0)
        {
            return false;
        }

        foreach (var task in tasks)
        {
            if (task.Status is TaskNodeStatus.Pending or TaskNodeStatus.InProgress or TaskNodeStatus.Blocked or TaskNodeStatus.Failed)
            {
                return true;
            }
        }

        return false;
    }

    public static IReadOnlyList<TaskNodeDto> GetReadyTasks(IReadOnlyList<TaskNodeDto>? tasks)
    {
        if (tasks is null || tasks.Count == 0)
        {
            return Array.Empty<TaskNodeDto>();
        }

        var byId = tasks.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);
        var ready = new List<TaskNodeDto>();

        foreach (var task in tasks)
        {
            if (!string.Equals(task.Status, TaskNodeStatus.Pending, StringComparison.Ordinal))
            {
                continue;
            }

            var depsDone = task.DependsOn is null || task.DependsOn.Count == 0 ||
                task.DependsOn.All(depId =>
                    byId.TryGetValue(depId, out var dep) &&
                    string.Equals(dep.Status, TaskNodeStatus.Done, StringComparison.Ordinal));

            if (depsDone)
            {
                ready.Add(task);
            }
        }

        return ready;
    }

    public static string FormatZoneDSummary(SessionPlanDto? plan)
    {
        if (plan is null)
        {
            return string.Empty;
        }

        return FormatZoneDSummary(plan.Tasks, plan.State, plan.Title);
    }

    public static string FormatZoneDSummary(
        IReadOnlyList<TaskNodeDto>? tasks,
        string? planState = null,
        string? planTitle = null)
    {
        var hasTasks = tasks is { Count: > 0 };
        if (!hasTasks && string.IsNullOrWhiteSpace(planState) && string.IsNullOrWhiteSpace(planTitle))
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(planTitle))
        {
            sb.Append(planTitle.Trim());
        }

        if (!string.IsNullOrWhiteSpace(planState))
        {
            if (sb.Length > 0) sb.Append(' ');
            sb.Append($"(state={planState})");
        }

        if (tasks is { Count: > 0 } taskList)
        {
            var doneCount = taskList.Count(t => t.Status == TaskNodeStatus.Done);
            var inProgressCount = taskList.Count(t => t.Status == TaskNodeStatus.InProgress);
            var pendingCount = taskList.Count(t => t.Status == TaskNodeStatus.Pending);
            var blockedCount = taskList.Count(t => t.Status == TaskNodeStatus.Blocked);
            var failedCount = taskList.Count(t => t.Status == TaskNodeStatus.Failed);

            if (sb.Length > 0) sb.Append(" | ");
            sb.Append($"progress={doneCount}/{taskList.Count} (in_progress={inProgressCount}, pending={pendingCount}");
            if (blockedCount > 0)
            {
                sb.Append($", blocked={blockedCount}");
            }
            if (failedCount > 0)
            {
                sb.Append($", failed={failedCount}");
            }
            sb.Append(')');

            var items = taskList.Select(t =>
            {
                var deps = t.DependsOn is { Count: > 0 }
                    ? $" <- [{string.Join(",", t.DependsOn)}]"
                    : string.Empty;
                return $"[{t.Status}] {t.Id}: {t.Title}{deps}";
            });
            sb.Append(" | ");
            sb.Append(string.Join("; ", items));
        }

        return sb.ToString();
    }
}
