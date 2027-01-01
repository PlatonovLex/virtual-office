using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace VirtualOffice.Api;

public sealed record EngineeringCodePublication(string Status, string? CommitSha, int? PullRequestNumber,
    string? PullRequestUrl, string? Error);

internal sealed record CodeRecoveryInput(EngineeringCodeView Code, RuntimeRunView Run, TaskView Task);

public sealed partial class OfficeStore
{
    private static bool EligibleForRecovery(SqliteConnection db, SqliteTransaction tx, EngineeringCodeRow row)
    {
        var c = row.View;
        if (c is not { Status: "blocked", Recovered: false, Changes: null, AppliedAt: null,
            AuthorId: RuntimeBindings.FoxyEmployee, ReviewerId: RuntimeBindings.VictorEmployee } ||
            c.Error is not ("Предложение исходников не подтверждено. Автоматический повтор запрещён." or CodeProposalProtocol.InvalidProposal))
            return false;
        var run = FindRun(db, tx, c.RunId);
        var work = FindWorkItem(db, tx, row.WorkItemId);
        return run.Status == "failed" && run.Error == c.Error && run.Output is null &&
            run.AgentId == c.AuthorId && run.RuntimeId == RuntimeBindings.FoxyClaude &&
            run.TaskId == c.TaskId && run.WorkItemId == work.Id && run.Fence == 1 && run.Attempt == 1 &&
            work.Status == "blocked" && work.AssigneeId == run.AgentId && work.TaskId == c.TaskId && work.Fence == 1 &&
            run.FinishedAt is not null && Guid.TryParseExact(run.SessionRef, "D", out var session) && session != Guid.Empty &&
            Scalar(db, tx, """
                SELECT 1 FROM agent_runtime_sessions s JOIN agent_run_usage u ON u.run_id=$run
                WHERE s.agent_id=$agent AND s.runtime_id=$runtime AND s.session_ref=$session AND u.output_tokens>0
                """, ("$run", run.Id), ("$agent", run.AgentId), ("$runtime", run.RuntimeId), ("$session", run.SessionRef)) is not null;
    }

    private static EngineeringCodeRow RequireCodeIdentity(SqliteConnection db, SqliteTransaction tx, EngineeringProject project,
        string taskId, string workspaceId, string runId)
    {
        var row = RequireEngineeringCode(db, tx, taskId);
        var (task, fingerprint) = ReadEngineeringTask(db, tx, taskId);
        if (row.View.RunId != runId || row.View.WorkspaceId != workspaceId ||
            !EngineeringDocumentProjectMatches(project, task, fingerprint) ||
            !CodeWorkspaceAuthorized(db, tx, task, fingerprint, workspaceId, row) ||
            task.TaskStatus != (row.View.Publication?.Status == "published" ? "review" : "in_progress"))
            throw Conflict("Назначение, запуск или рабочая копия задачи изменились.");
        return row;
    }

    internal CodeRecoveryInput ReadRecoveryInput(EngineeringProject project, string taskId, string workspaceId, string runId)
        => Write((db, tx) =>
        {
            var c = RequireCodeIdentity(db, tx, project, taskId, workspaceId, runId).View;
            if (!c.CanRecover && !c.Recovered) throw Conflict("Для этой попытки восстановление недоступно.");
            return new CodeRecoveryInput(c, FindRun(db, tx, runId), FindTask(db, tx, taskId));
        });

    internal EngineeringCodeView SaveRecoveredCode(EngineeringProject project, CodeRecoveryInput input, string json)
        => Write((db, tx) =>
        {
            var id = input.Task.Id;
            var row = RequireCodeIdentity(db, tx, project, id, input.Code.WorkspaceId, input.Run.Id);
            if (row.View.Recovered) return row.View;
            var run = FindRun(db, tx, row.View.RunId);
            if (!row.View.CanRecover || run != input.Run || FindTask(db, tx, id) != input.Task ||
                !row.View.Baselines.SequenceEqual(input.Code.Baselines) ||
                !TryParseCodeProposal(db, tx, json, run, run.SessionRef, row, out var changes) || changes is null)
                throw Conflict("Не удалось подтвердить сохранённый ответ и его связь с исходной попыткой.");
            var digest = CodeHash(row.View.Baselines, changes);
            Execute(db, tx, """
                INSERT INTO engineering_code_recoveries(task_id,run_id,status,changes_json,proposal_sha256,created_at,updated_at)
                VALUES($task,$run,'proposal_ready',$changes,$sha,$now,$now)
                """, ("$task", id), ("$run", run.Id), ("$changes", JsonSerializer.Serialize(changes, CodeJson)),
                ("$sha", digest), ("$now", Now()));
            // Complete the waiting work item, never rewrite the failed run, session, context or usage.
            _ = UpdateWorkItem(db, tx, FindWorkItem(db, tx, row.WorkItemId), "completed", 1, null,
                "Восстановлено из сохранённого ответа", "work.completed", "Ответ разработчика восстановлен без повторного обращения к AI.");
            Event(db, tx, "engineering.code.recovered", run.AgentId, null, id,
                $"Восстановлены изменения из исходного ответа. Файлов: {changes.Length}. SHA-256 {digest}. Требуется подтверждение записи.", "manual");
            return RequireEngineeringCode(db, tx, id).View;
        });

    private static void CheckCodeProvenance(SqliteConnection db, SqliteTransaction tx, EngineeringCodeRow row)
    {
        var code = row.View;
        var pair = EngineeringPair(db, tx, code.TaskId);
        var run = FindRun(db, tx, code.RunId);
        var work = FindWorkItem(db, tx, row.WorkItemId);
        if (run.Status != (code.Recovered ? "failed" : "succeeded") ||
            (code.Recovered && (run.AgentId != RuntimeBindings.FoxyEmployee || run.RuntimeId != RuntimeBindings.FoxyClaude)) ||
            run.AgentId != pair.AuthorId || run.RuntimeId != pair.AuthorRuntimeId ||
            run.TaskId != code.TaskId || run.WorkItemId != work.Id || run.Fence != work.Fence || run.Fence != 1 || run.Attempt != 1 ||
            work.TaskId != code.TaskId || work.AssigneeId != run.AgentId || work.Status != "completed" ||
            code.Changes is null || CodeHash(code.Baselines, code.Changes) != code.ProposalSha256)
            throw Conflict("Доказательство исходного запуска не прошло проверку.");
    }

    private static string CodePrUrl(int number) =>
        "https://github.com/PlatonovLex/virtual-office/pull/" + number.ToString(CultureInfo.InvariantCulture);

    private static EngineeringCodePublication? ReadCodePublication(SqliteConnection db, SqliteTransaction tx, EngineeringCodeView code)
    {
        using var cmd = Command(db, tx, """
            SELECT status, commit_sha, pr_number, error, run_id, proposal_sha256
            FROM engineering_code_publications WHERE task_id=$task
            """, ("$task", code.TaskId));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        if (reader.GetString(4) != code.RunId || reader.GetString(5) != code.ProposalSha256 || code.Status != "applied")
            throw new InvalidOperationException("Corrupt code publication evidence.");
        int? number = reader.IsDBNull(2) ? null : reader.GetInt32(2);
        return new(reader.GetString(0), NullableString(reader, 1), number, number is int n ? CodePrUrl(n) : null, NullableString(reader, 3));
    }

    internal EngineeringCodeView ReserveCodePublication(EngineeringProject project, string taskId, string workspaceId,
        string runId, string digest) => Write((db, tx) =>
    {
        var row = RequireCodeIdentity(db, tx, project, taskId, workspaceId, runId);
        var code = row.View;
        if (code.Status != "applied" || digest != code.ProposalSha256 || row.BaseCommit.Length != 40)
            throw Conflict("Опубликовать можно только применённые изменения с подтверждённым SHA-256.");
        CheckCodeProvenance(db, tx, row);
        if (code.Publication is not null) return code;
        Execute(db, tx, """
            INSERT INTO engineering_code_publications(task_id,run_id,proposal_sha256,status,created_at,updated_at)
            VALUES($task,$run,$digest,'publishing',$now,$now)
            """, ("$task", taskId), ("$run", runId), ("$digest", digest), ("$now", Now()));
        Event(db, tx, "engineering.code.publishing", code.AuthorId, null, taskId,
            "Зарезервирована публикация исходников в отдельной ветке задачи.", "manual");
        return code; // Null Publication is the one caller that obtained the reservation.
    });

    internal EngineeringCodeView RecordCodeCommit(EngineeringProject project, EngineeringCodeView code, string commit)
        => Write((db, tx) =>
        {
            var row = RequireCodeIdentity(db, tx, project, code.TaskId, code.WorkspaceId, code.RunId);
            CheckCodeProvenance(db, tx, row);
            if (!IsLowerHex(commit, 40) || commit == row.BaseCommit || row.View.ProposalSha256 != code.ProposalSha256 ||
                row.View.Publication is not { Status: "publishing", CommitSha: null })
                throw Conflict("Коммит не соответствует резерву публикации.");
            Execute(db, tx, """
                UPDATE engineering_code_publications SET commit_sha=$sha, updated_at=$now
                WHERE task_id=$task AND status='publishing' AND commit_sha IS NULL
                """, ("$sha", commit), ("$now", Now()), ("$task", code.TaskId));
            Event(db, tx, "engineering.code.committed", code.AuthorId, null, code.TaskId,
                $"В рабочей копии создан проверенный коммит {commit}.", "manual");
            return RequireEngineeringCode(db, tx, code.TaskId).View;
        });

    internal EngineeringCodeView FinishCodePublication(EngineeringProject project, EngineeringCodeView code,
        EngineeringPullRequestResult result, bool withReview, bool automatic) => Write((db, tx) =>
    {
        var row = RequireCodeIdentity(db, tx, project, code.TaskId, code.WorkspaceId, code.RunId);
        CheckCodeProvenance(db, tx, row);
        if (row.View.Publication is not { Status: "publishing" } pub || code.ProposalSha256 != row.View.ProposalSha256 ||
            pub.CommitSha != code.Publication?.CommitSha) throw Conflict("Данные публикации изменились.");
        bool verified = result.Success && result.Number is > 0 && pub.CommitSha is not null &&
            result.Url == CodePrUrl(result.Number.Value);
        string? error = verified ? null : "Публикация не подтверждена. Проверьте Git и GitHub перед повтором. " +
            (result.Error is { Length: > 0 and < 100 } e && e.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? e : "verification_failed");
        Execute(db, tx, """
            UPDATE engineering_code_publications SET status=$status, pr_number=$pr, error=$error, updated_at=$now
            WHERE task_id=$task AND status='publishing'
            """, ("$status", verified ? "published" : "blocked"), ("$pr", verified ? result.Number : null),
            ("$error", error), ("$now", Now()), ("$task", code.TaskId));
        if (verified) _ = UpdateStatus(db, tx, code.TaskId, "review", code.AuthorId, "manual");
        Event(db, tx, verified ? "engineering.code.published" : "engineering.code.publication_blocked",
            code.AuthorId, verified ? code.ReviewerId : null, code.TaskId,
            PublicationAudit.Describe(code.TaskId, code.AuthorId, pub.CommitSha, verified ? result.Number : null, error), "manual");
        if (verified && withReview)
            return EnqueueCodeReview(db, tx, project, code.TaskId, code.WorkspaceId, code.RunId,
                code.ProposalSha256!, pub.CommitSha!, result.Number!.Value, automatic);
        return RequireEngineeringCode(db, tx, code.TaskId).View;
    });

    private static void InterruptCodeDelivery(SqliteConnection db, SqliteTransaction tx)
    {
        Execute(db, tx, "UPDATE engineering_code_recoveries SET status='blocked',error=$error,updated_at=$now WHERE status='applying'",
            ("$error", CodeInterrupted), ("$now", Now()));
        Execute(db, tx, "UPDATE engineering_code_publications SET status='blocked',error=$error,updated_at=$now WHERE status='publishing'",
            ("$error", "Публикация прервана. Проверьте ветку и GitHub. Автоматического повтора нет."), ("$now", Now()));
    }
}
