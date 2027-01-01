using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace VirtualOffice.Api;

/// <summary>Durable evidence for scoped, local source changes. An applied change is not a reviewed or tested one.</summary>
public sealed record EngineeringCodeView(string TaskId, string ClientId, string WorkspaceId, string RunId,
    string Status, EngineeringCodeBaseline[] Baselines, EngineeringCodeChange[]? Changes, string? ProposalSha256,
    string? Error, string CreatedAt, string UpdatedAt, string? AppliedAt, string AuthorId, string ReviewerId,
    bool CanRecover = false, bool Recovered = false, EngineeringCodePublication? Publication = null,
    EngineeringPrReviewView? Review = null, EngineeringCodeRound[]? Rounds = null, bool CorrectionEnabled = false,
    CodeQaView[]? Qa = null);

internal sealed record EngineeringCodeStart(EngineeringCodeView View, ClaimedRun? Claim);
internal sealed record EngineeringCodeApply(EngineeringCodeView View, bool Reserved,
    EngineeringCodeBaseline[]? Baselines, EngineeringCodeChange[]? Changes);

public sealed partial class OfficeStore
{
    private static readonly JsonSerializerOptions CodeJson = new(JsonSerializerDefaults.Web);
    private const string CodeInterrupted = "Операция с исходниками прервана. Автоматический повтор запрещён; требуется проверка рабочей копии.";
    private sealed record EngineeringCodeRow(EngineeringCodeView View, string ProjectFingerprint, string Branch,
        string BaseCommit, string WorkItemId);

    private static EngineeringCodeRow? FindEngineeringCode(SqliteConnection connection, SqliteTransaction tx, string taskId)
    {
        var pair = EngineeringPair(connection, tx, taskId);
        using var cmd = Command(connection, tx, """
            SELECT task_id,client_id,workspace_id,run_id,status,baselines_json,changes_json,proposal_sha256,error,
                   created_at,updated_at,applied_at,project_fingerprint,branch,base_commit,work_item_id,recovered
            FROM engineering_code_current WHERE task_id=$task
            """, ("$task", taskId));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var files = JsonSerializer.Deserialize<EngineeringCodeBaseline[]>(r.GetString(5), CodeJson);
        var changes = r.IsDBNull(6) ? null : JsonSerializer.Deserialize<EngineeringCodeChange[]>(r.GetString(6), CodeJson);
        var hash = NullableString(r, 7);
        if (!pair.IsPeer || files is null || !EngineeringCodeGateway.ValidBaselines(files) ||
            (changes is null ? hash is not null : !EngineeringCodeGateway.ValidChanges(files, changes) || CodeHash(files, changes) != hash))
            throw new InvalidOperationException("Corrupt scoped code evidence.");
        var result = new EngineeringCodeRow(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), files, changes,
            hash, NullableString(r, 8), r.GetString(9), r.GetString(10), NullableString(r, 11), pair.AuthorId,
            pair.ReviewerId, Recovered: r.GetBoolean(16)), r.GetString(12), r.GetString(13), r.GetString(14), r.GetString(15));
        r.Close();
        return ProjectCodeRounds(connection, tx, result with { View = result.View with {
            CanRecover = EligibleForRecovery(connection, tx, result),
            Publication = ReadCodePublication(connection, tx, result.View),
            Review = FindCodeReview(connection, tx, taskId)?.Pr,
            Qa = ReadCodeQa(connection, tx, taskId) is { Length: > 0 } qa ? qa : null,
            CorrectionEnabled = Scalar(connection, tx, "SELECT 1 FROM engineering_code_reviews WHERE task_id=$id AND auto_correct=1",
                ("$id",taskId)) is not null
        } });
    }

    private static EngineeringCodeRow RequireEngineeringCode(SqliteConnection connection, SqliteTransaction tx, string taskId) =>
        FindEngineeringCode(connection, tx, taskId) ?? throw Conflict("Предложение изменений исходников ещё не создано.");

    internal static string CodeHash(EngineeringCodeBaseline[] files, EngineeringCodeChange[] changes) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { files, changes }, CodeJson)))).ToLowerInvariant();

    internal EngineeringCodeView? GetEngineeringCode(string taskId)
    {
        RecoverExpiredWork();
        lock (_gate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction(deferred: true);
            _ = ReadEngineeringTask(connection, tx, taskId);
            var result = FindEngineeringCode(connection, tx, taskId)?.View;
            tx.Commit();
            return result;
        }
    }

    private static EngineeringCodeRow? ExistingEngineeringCode(SqliteConnection connection, SqliteTransaction tx,
        string taskId, string client, string workspaceId, string[] paths)
    {
        var row = FindEngineeringCode(connection, tx, taskId);
        if (row is not null)
        {
            if (row.View.ClientId != client || row.View.WorkspaceId != workspaceId ||
                !row.View.Baselines.Select(f => f.Path).SequenceEqual(paths, StringComparer.Ordinal))
                throw Conflict("Для задачи уже закреплены другие исходники или другая попытка. Повторная отправка запрещена.");
            return row;
        }
        if (FindEngineeringDocument(connection, tx, taskId) is not null ||
            Scalar(connection, tx, "SELECT task_id FROM engineering_code_runs WHERE client_id=$client UNION ALL SELECT task_id FROM engineering_document_runs WHERE client_id=$client LIMIT 1", ("$client", client)) is not null)
            throw Conflict("Задача или идентификатор уже используются для другой инженерной операции.");
        return null;
    }

    internal EngineeringCodeView? ExistingEngineeringCode(string taskId, string clientId, string expectedWorkspaceId, string[] paths)
    {
        var client = NormalizeEngineeringClientId(clientId);
        ValidateEngineeringDocumentIds(taskId, expectedWorkspaceId);
        if (!EngineeringCodeGateway.ValidPaths(paths)) throw Bad("Недопустимый набор исходников.");
        RecoverExpiredWork();
        lock (_gate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction(deferred: true);
            _ = ReadEngineeringTask(connection, tx, taskId);
            var result = ExistingEngineeringCode(connection, tx, taskId, client, expectedWorkspaceId, paths)?.View;
            tx.Commit();
            return result;
        }
    }

    private static bool CodeWorkspaceAuthorized(SqliteConnection connection, SqliteTransaction tx, EngineeringTaskView task,
        string fingerprint, string workspaceId, EngineeringCodeRow? row = null)
    {
        var pair = EngineeringPair(connection, tx, task.TaskId);
        return pair.IsPeer && EngineeringPairReady(connection, tx, pair) &&
            EngineeringDocumentWorkspaceAuthorized(connection, tx, task, fingerprint, workspaceId) && task.Error is null &&
            (row is null || row.View.TaskId == task.TaskId && row.View.WorkspaceId == workspaceId &&
                row.ProjectFingerprint == fingerprint && row.Branch == task.Branch && row.BaseCommit == task.BaseCommit);
    }

    internal EngineeringCodeStart StartEngineeringCode(string taskId, string clientId, string expectedWorkspaceId,
        EngineeringProject project, EngineeringCodeBaseline[] baselines)
    {
        var client = NormalizeEngineeringClientId(clientId);
        ValidateEngineeringDocumentIds(taskId, expectedWorkspaceId);
        ArgumentNullException.ThrowIfNull(project);
        if (!EngineeringCodeGateway.ValidBaselines(baselines)) throw Bad("Недопустимое подтверждение исходников.");
        var context = JsonSerializer.Serialize(baselines, CodeJson);
        if (context.Length > 80_000) throw Bad("Слишком большой контекст исходников.");
        RecoverExpiredWork();
        return Write((connection, tx) =>
        {
            var (engineering, fingerprint) = ReadEngineeringTask(connection, tx, taskId);
            var existing = ExistingEngineeringCode(connection, tx, taskId, client, expectedWorkspaceId,
                baselines.Select(f => f.Path).ToArray());
            if (existing is not null)
            {
                if (!existing.View.Baselines.SequenceEqual(baselines)) throw Conflict("Снимок исходников изменился.");
                return new EngineeringCodeStart(existing.View, null);
            }
            if (Scalar(connection,tx,"SELECT snapshot FROM backlog_cycles WHERE task_id=$id AND active=1",("$id",taskId)) is string snapshot &&
                (client!=taskId || !JsonSerializer.Deserialize<BacklogCycle>(snapshot)!.Matches(baselines)))
                throw Conflict("Область изменений не совпадает с заданием цикла.");
            var pair = ReserveEngineeringPair(connection, tx, engineering, peerReview: true);
            if (!EngineeringDocumentProjectMatches(project, engineering, fingerprint) ||
                !CodeWorkspaceAuthorized(connection, tx, engineering, fingerprint, expectedWorkspaceId) ||
                WorkspacePolicyError(connection, tx, engineering) is not null || IsTeamWorkTask(connection, tx, taskId))
                throw Conflict("Рабочая копия и задача не соответствуют разрешённой операции.");
            if (Scalar(connection, tx, "SELECT id FROM work_items WHERE assignee_id=$agent AND status='running'", ("$agent", pair.AuthorId)) is not null ||
                IsTeamContextProtected(connection, tx, pair.AuthorId)) throw Conflict("Разработчик уже выполняет другую работу.");

            var now = Now();
            var workId = Guid.NewGuid().ToString("N");
            var runId = Guid.NewGuid().ToString("N");
            var agent = ReadExecutionAgent(connection, tx, pair.AuthorId, taskId);
            var session = Scalar(connection, tx, "SELECT session_ref FROM agent_runtime_sessions WHERE agent_id=$agent AND runtime_id=$runtime",
                ("$agent", agent.Id), ("$runtime", agent.RuntimeId)) as string;
            if (baselines.Any(f => f.Content is not null && ContainsEngineeringSessionReference(f.Content, session)))
                throw Conflict("Исходники содержат приватную ссылку сеанса; запрос не отправлен.");
            var origin = RuntimeBindings.Origin(agent.RuntimeId);
            var lease = DateTimeOffset.UtcNow.AddSeconds(EngineeringPrReviewTiming.WorkLeaseSeconds).ToString("O", CultureInfo.InvariantCulture);
            var task = UpdateStatus(connection, tx, taskId, "in_progress", agent.Id, origin);
            Execute(connection, tx, """
                INSERT INTO work_items(id,task_id,assignee_id,status,fence,lease_expires_at,created_at,updated_at)
                VALUES($id,$task,$agent,'running',1,$lease,$now,$now)
                """, ("$id", workId), ("$task", taskId), ("$agent", agent.Id), ("$lease", lease), ("$now", now));
            var run = new RuntimeRunView(runId, workId, taskId, agent.Id, agent.RuntimeId, 1, 1, "running", now,
                null, null, null, session);
            Execute(connection, tx, """
                INSERT INTO agent_runs(id,work_item_id,task_id,agent_id,runtime_id,fence,attempt,status,created_at,session_ref)
                VALUES($run,$work,$task,$agent,$runtime,1,1,'running',$now,$session)
                """, ("$run", runId), ("$work", workId), ("$task", taskId), ("$agent", agent.Id),
                ("$runtime", agent.RuntimeId), ("$now", now), ("$session", session));
            Execute(connection, tx, """
                INSERT INTO engineering_code_runs(task_id,client_id,workspace_id,project_fingerprint,branch,base_commit,
                    work_item_id,run_id,status,baselines_json,created_at,updated_at)
                VALUES($task,$client,$workspace,$fingerprint,$branch,$base,$work,$run,'proposing',$files,$now,$now)
                """, ("$task", taskId), ("$client", client), ("$workspace", expectedWorkspaceId), ("$fingerprint", fingerprint),
                ("$branch", engineering.Branch), ("$base", engineering.BaseCommit), ("$work", workId), ("$run", runId),
                ("$files", context), ("$now", now));
            Event(connection, tx, "engineering.code.proposing", agent.Id, null, taskId,
                "Разработчик готовит предложение для ограниченного набора исходников. Изменения ещё не применены.", origin);
            Event(connection, tx, "runtime.started", agent.Id, null, taskId, $"{RuntimeBindings.Label(agent.RuntimeId)}: запуск {runId}, попытка 1.", origin);
            var request = new AgentExecutionRequest(runId, 1, agent, task, ReadContext(connection, tx, agent.Id), session,
                EngineeringCodeContext: context);
            return new EngineeringCodeStart(RequireEngineeringCode(connection, tx, taskId).View, new(run, request));
        });
    }

    private static bool CodeProposalAuthorized(SqliteConnection connection, SqliteTransaction tx, RuntimeRunView run, EngineeringCodeRow row)
    {
        var pair = EngineeringPair(connection, tx, run.TaskId);
        if (row.View.Status != "proposing" || row.View.RunId != run.Id || row.WorkItemId != run.WorkItemId ||
            run.AgentId != pair.AuthorId || run.RuntimeId != pair.AuthorRuntimeId || run.Attempt != 1 || run.Fence != 1)
            return false;
        var (task, fingerprint) = ReadEngineeringTask(connection, tx, run.TaskId);
        return task.TaskStatus == "in_progress" && CodeWorkspaceAuthorized(connection, tx, task, fingerprint, row.View.WorkspaceId, row);
    }

    private static bool TryParseCodeProposal(SqliteConnection db, SqliteTransaction tx, string output, RuntimeRunView run, string? sessionRef, EngineeringCodeRow row,
        out EngineeringCodeChange[]? changes)
    {
        if (!EngineeringCodeGateway.TryParseProposal(output, row.View.Baselines, out changes) || changes is null) return false;
        if (changes.Length != row.View.Baselines.Length &&
            Scalar(db,tx,"SELECT 1 FROM backlog_cycles WHERE task_id=$id OR json_extract(snapshot,'$.FirstTaskId')=$id",
                ("$id",row.View.TaskId)) is not null) return false;
        if (changes.Any(f => ContainsEngineeringSessionReference(f.Content, run.SessionRef, sessionRef)))
        {
            changes = null;
            return false;
        }
        return true;
    }

    private static void SaveEngineeringCodeProposal(SqliteConnection connection, SqliteTransaction tx, RuntimeRunView run,
        EngineeringCodeRow row, EngineeringCodeChange[] changes)
    {
        using var cmd = Command(connection, tx, """
            UPDATE engineering_code_runs SET status='proposal_ready',changes_json=$changes,proposal_sha256=$sha,updated_at=$now
            WHERE run_id=$run AND status='proposing'
            """, ("$changes", JsonSerializer.Serialize(changes, CodeJson)), ("$sha", CodeHash(row.View.Baselines, changes)),
            ("$now", Now()), ("$run", run.Id));
        if (cmd.ExecuteNonQuery() != 1) throw Conflict("Резерв предложения изменений потерян.");
        Event(connection, tx, "engineering.code.proposal_ready", run.AgentId, null, run.TaskId,
            "Предложение изменений зафиксировано. Для записи в рабочую копию требуется подтверждение владельца.", RuntimeBindings.Origin(run.RuntimeId));
    }

    internal EngineeringCodeApply ReserveEngineeringCodeApply(string taskId, string expectedWorkspaceId, string runId,
        string expectedProposalSha256, EngineeringProject project)
    {
        ValidateEngineeringDocumentIds(taskId, expectedWorkspaceId);
        if (!IsLowerHex(runId, 32) || !IsLowerHex(expectedProposalSha256, 64)) throw Bad("Недопустимый идентификатор предложения.");
        ArgumentNullException.ThrowIfNull(project);
        return Write((connection, tx) =>
        {
            var row = RequireEngineeringCode(connection, tx, taskId);
            var (task, fingerprint) = ReadEngineeringTask(connection, tx, taskId);
            if (row.View.WorkspaceId != expectedWorkspaceId || row.View.RunId != runId || row.View.ProposalSha256 != expectedProposalSha256 ||
                !EngineeringDocumentProjectMatches(project, task, fingerprint) ||
                !CodeWorkspaceAuthorized(connection, tx, task, fingerprint, expectedWorkspaceId, row) || task.TaskStatus != "in_progress")
                throw Conflict("Рабочая копия или подтверждение изменились.");
            if (row.View.Status is "applying" or "applied") return new EngineeringCodeApply(row.View, false, null, null);
            if (row.View.Status != "proposal_ready" || row.View.Changes is null ||
                !PreservesEarlierContract(connection,tx,row.View,row.View.Changes)) throw Conflict("Предложение недоступно; автоматического повтора нет.");
            var pair = EngineeringPair(connection, tx, taskId);
            CheckCodeProvenance(connection, tx, row);
            var table = row.View.Recovered ? "engineering_code_recoveries" : "engineering_code_runs";
            using var reserve = Command(connection, tx, $"UPDATE {table} SET status='applying',updated_at=$now WHERE task_id=$task AND status='proposal_ready'",
                ("$now", Now()), ("$task", taskId));
            if (reserve.ExecuteNonQuery() != 1) throw Conflict("Резерв записи исходников потерян.");
            Event(connection, tx, "engineering.code.apply_reserved", null, pair.AuthorId, taskId,
                "Запись в рабочую копию зарезервирована единожды. Git и тесты не запускаются.", "manual");
            return new EngineeringCodeApply(RequireEngineeringCode(connection, tx, taskId).View, true, row.View.Baselines, row.View.Changes);
        });
    }

    internal EngineeringCodeView FinishEngineeringCodeApply(string taskId, string workspaceId, string runId,
        string expectedProposalSha256, bool applied, string? gatewayError = null)
    {
        ValidateEngineeringDocumentIds(taskId, workspaceId);
        if (!IsLowerHex(runId, 32) || !IsLowerHex(expectedProposalSha256, 64)) throw Bad("Недопустимый идентификатор предложения.");
        return Write((connection, tx) =>
        {
            var row = RequireEngineeringCode(connection, tx, taskId);
            if (row.View.WorkspaceId != workspaceId || row.View.RunId != runId || row.View.ProposalSha256 != expectedProposalSha256 || row.View.Status != "applying")
                throw Conflict("Результат записи не соответствует резерву.");
            var (task, fingerprint) = ReadEngineeringTask(connection, tx, taskId);
            var verified = applied && row.View.Changes is not null &&
                CodeHash(row.View.Baselines, row.View.Changes) == expectedProposalSha256 &&
                CodeWorkspaceAuthorized(connection, tx, task, fingerprint, workspaceId, row) && task.TaskStatus == "in_progress";
            var now = Now();
            var error = verified ? null : (applied ? null : gatewayError) switch
            {
                "code_source_not_clean_or_pinned" => "Основной репозиторий изменился или не соответствует базовому коммиту. Запись не выполнена; автоматического повтора нет.",
                "code_workspace_dirty" or "code_workspace_not_clean_or_pinned" or "code_workspace_ref_changed" or
                "code_index_or_tree_changed" or "code_baseline_changed" or "code_target_conflict" =>
                    "Рабочая копия или исходные файлы не соответствуют зафиксированному снимку. Автоматический повтор запрещён.",
                "code_target_attributes_unsupported" or "code_target_content_unsupported" or "code_scope_too_large" or
                "code_target_ignored" or "code_proposal_invalid" or "code_scope_invalid" or "code_unsafe_tree" =>
                    "Предложение или исходники больше не соответствуют разрешённому объёму и формату. Автоматический повтор запрещён.",
                "code_engineering_disabled" => "Изменение исходников отключено. Автоматический повтор запрещён.",
                "code_workspace_identity" or "code_workspace_path" or "code_git_metadata_invalid" or
                "code_git_metadata_changed" or "code_workspace_unavailable" or "git_unavailable" =>
                    "Проверка рабочей копии и Git не пройдена. Автоматический повтор запрещён.",
                _ => "Запись исходников не подтверждена; возможны частичные изменения. Требуется проверка рабочей копии, автоматический повтор запрещён."
            };
            var table = row.View.Recovered ? "engineering_code_recoveries" : "engineering_code_runs";
            Execute(connection, tx, $"""
                UPDATE {table} SET status=$status,error=$error,applied_at=$applied,updated_at=$now
                WHERE task_id=$task AND status='applying'
                """, ("$status", verified ? "applied" : "blocked"), ("$error", error), ("$applied", verified ? now : null),
                ("$now", now), ("$task", taskId));
            Event(connection, tx, verified ? "engineering.code.applied" : "engineering.code.blocked", null, row.View.AuthorId, taskId,
                verified ? "Исходники записаны и проверены по хешам. Задача остаётся в работе; тесты, PR и независимое ревью ещё не выполнены." : error!, "manual");
            return RequireEngineeringCode(connection, tx, taskId).View;
        });
    }

    private static void BlockEngineeringCodeForWork(SqliteConnection connection, SqliteTransaction tx, string workItemId, string error)
    {
        BlockCodeRoundForWork(connection, tx, workItemId, error);
        var taskId = Scalar(connection, tx, "SELECT task_id FROM engineering_code_runs WHERE work_item_id=$work AND status='proposing'", ("$work", workItemId)) as string;
        if (taskId is null) return;
        error = Bound(error, 500);
        Execute(connection, tx, "UPDATE engineering_code_runs SET status='blocked',error=$error,updated_at=$now WHERE task_id=$task AND status='proposing'",
            ("$error", error), ("$now", Now()), ("$task", taskId));
        var author=EngineeringPair(connection,tx,taskId).AuthorId;
        Event(connection, tx, "engineering.code.blocked", null, author, taskId, error, "manual");
        if(error is CodeProposalProtocol.Restricted or CodeProposalProtocol.InvalidProposal)
            Event(connection,tx,"engineering.code.rejected",author,"steve",taskId,
                PublicationAudit.Rejected(taskId,author,error),"manual");
    }

    private static void RecoverEngineeringCode(SqliteConnection connection, SqliteTransaction tx)
    {
        InterruptCodeDelivery(connection, tx);
        var tasks = new List<string>();
        using (var cmd = Command(connection, tx, "SELECT task_id FROM engineering_code_runs WHERE status IN ('proposing','applying')"))
        using (var reader = cmd.ExecuteReader()) while (reader.Read()) tasks.Add(reader.GetString(0));
        Execute(connection, tx, "UPDATE engineering_code_runs SET status='blocked',error=$error,updated_at=$now WHERE status IN ('proposing','applying')",
            ("$error", CodeInterrupted), ("$now", Now()));
        foreach (var id in tasks)
            Event(connection, tx, "engineering.code.blocked", null, EngineeringPair(connection, tx, id).AuthorId, id, CodeInterrupted, "manual");
    }
}
