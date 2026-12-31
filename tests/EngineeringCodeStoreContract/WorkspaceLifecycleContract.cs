using System;
using VirtualOffice.Api;

public sealed class WorkspaceLifecycleContract : IBacklogContract
{
    public void Verify(OfficeStore store, EngineeringProject project, Func<OfficeStore> reopen)
    {
        EngineeringTaskView Reserve(string scenario)
        {
            var taskId = store.CreateTask(new CreateTaskRequest(
                $"Workspace contract: {scenario}", "Synthetic workspace lifecycle fixture.",
                "victor", "high", project.Id), project).Id;
            var reservation = store.ReserveEngineeringWorkspace(taskId, project);
            Require(reservation.Created && reservation.Task.TaskId == taskId &&
                reservation.Task.WorkspaceState == "preparing" && reservation.Task.WorkspaceId is not null,
                $"{scenario}: first reservation must create a preparing workspace for the task");
            return reservation.Task;
        }

        var ready40 = Reserve("40-character commit");
        var ready64 = Reserve("64-character commit");
        var repeated = store.ReserveEngineeringWorkspace(ready40.TaskId, project);
        Require(!repeated.Created && repeated.Task.TaskId == ready40.TaskId &&
            repeated.Task.WorkspaceId == ready40.WorkspaceId && repeated.Task.WorkspaceState == "preparing",
            "Repeat reservation must return the original preparing workspace");

        var branch40 = "vo/task-" + ready40.TaskId;
        var sha40 = new string('a', 40);
        Conflict(() => store.FinishEngineeringWorkspace(ready40.TaskId, ready64.WorkspaceId!,
            true, branch40, sha40, null), "Finish with another task's workspace ID");
        var unchanged = store.GetEngineeringTask(ready40.TaskId);
        Require(unchanged is not null && unchanged.WorkspaceState == "preparing" &&
            unchanged.WorkspaceId == ready40.WorkspaceId && unchanged.Branch is null && unchanged.BaseCommit is null,
            "Wrong workspace ID must leave the original reservation intact");

        CheckReady(store.FinishEngineeringWorkspace(ready40.TaskId, ready40.WorkspaceId!,
            true, branch40, sha40, null), branch40, sha40, "Finish with 40-character commit");
        Conflict(() => store.FinishEngineeringWorkspace(ready40.TaskId, ready40.WorkspaceId!,
            true, branch40, sha40, null), "Repeat finish of a ready workspace");

        var branch64 = "vo/task-" + ready64.TaskId;
        var sha64 = new string('b', 64);
        CheckReady(store.FinishEngineeringWorkspace(ready64.TaskId, ready64.WorkspaceId!,
            true, branch64, sha64, null), branch64, sha64, "Finish with 64-character commit");

        const string wrongBranch = "vo/task-unexpected-contract-branch";
        const string rawError = "synthetic-raw-workspace-error";
        var badBranch = Reserve("wrong branch");
        CheckBlocked(store.FinishEngineeringWorkspace(badBranch.TaskId, badBranch.WorkspaceId!,
            true, wrongBranch, sha40, rawError), "Wrong branch", wrongBranch, sha40, rawError);

        var badSha = Reserve("non-hex commit");
        var validBranch = "vo/task-" + badSha.TaskId;
        var wrongSha = new string('c', 39) + "g";
        CheckBlocked(store.FinishEngineeringWorkspace(badSha.TaskId, badSha.WorkspaceId!,
            true, validBranch, wrongSha, rawError), "Non-hex commit", validBranch, wrongSha, rawError);

        var interrupted = Reserve("interrupted preparation");
        var reopened = reopen();
        CheckBlocked(reopened.GetEngineeringTask(interrupted.TaskId), "Interrupted preparation after reopen");
        CheckReady(reopened.GetEngineeringTask(ready40.TaskId), branch40, sha40, "40-character commit after reopen");
        CheckReady(reopened.GetEngineeringTask(ready64.TaskId), branch64, sha64, "64-character commit after reopen");
    }

    private static void CheckReady(EngineeringTaskView? task, string branch, string sha, string scenario)
    {
        Require(task is not null && task.WorkspaceState == "ready" &&
            task.Branch == branch && task.BaseCommit == sha, $"{scenario}: expected ready with the given branch and commit");
    }

    private static void CheckBlocked(EngineeringTaskView? task, string scenario, params string[] rawInputs)
    {
        Require(task is not null && task.WorkspaceState == "blocked" &&
            task.Branch is null && task.BaseCommit is null, $"{scenario}: expected blocked without branch or commit");
        if (rawInputs.Length == 0)
            return;

        var error = task?.Error;
        Require(!string.IsNullOrWhiteSpace(error), $"{scenario}: expected a diagnostic");
        foreach (var input in rawInputs)
            Require(error?.Contains(input, StringComparison.Ordinal) == false,
                $"{scenario}: diagnostic must not expose raw input");
    }

    private static void Conflict(Action finish, string scenario)
    {
        try
        {
            finish();
        }
        catch (OfficeApiException ex)
        {
            Require(ex.Status == 409, $"{scenario}: expected HTTP 409, got {ex.Status}");
            return;
        }
        throw new InvalidOperationException($"{scenario}: expected OfficeApiException with HTTP 409");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
