using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace VirtualOffice.Api;

public sealed partial class OfficeStore
{
    internal const string EngineeringDocumentPath = EngineeringDocumentGateway.DocumentPath;
    internal const int EngineeringDocumentMaxContextChars = 8000;
    internal const int EngineeringDocumentMaxOutputChars = CodexCliRuntimeAdapter.EngineeringResponseLimit;
    private const string RevisionDocumentTooLargeError = "Markdown исправления превышает локальный предел 20000 символов. Автоматического повтора нет.";
    private const string EngineeringDocumentInterrupted = "Инженерная операция прервана; результат не подтверждён. Автоматического повтора нет.";
    private sealed record EngineeringDocumentRow(EngineeringDocumentView View, string ProjectFingerprint,
        string Branch, string BaseCommit, string WorkItemId);
    private sealed record EngineeringDocumentProposal(string Content, string Sha256);

    private static string NormalizeEngineeringClientId(string? value) =>
        (Guid.TryParseExact(value, "D", out var guid) || Guid.TryParseExact(value, "N", out guid)) && guid != Guid.Empty
            ? guid.ToString("N") : throw Bad("clientId должен быть непустым UUID.");

    private static void ValidateEngineeringDocumentIds(string taskId, string workspaceId)
    {
        if (!IsLowerHex(taskId, 32) || !IsLowerHex(workspaceId, 32))
            throw Bad("Недопустимый идентификатор задачи или её рабочей копии.");
    }

    private static EngineeringDocumentRow? FindEngineeringDocument(SqliteConnection connection, SqliteTransaction tx, string taskId)
    {
        var pair = EngineeringPair(connection, tx, taskId);
        using var cmd = Command(connection, tx, """
            SELECT task_id,client_id,workspace_id,run_id,status,path,proposal_content,proposal_sha256,error,
                   created_at,updated_at,applied_at,project_fingerprint,branch,base_commit,work_item_id
            FROM engineering_document_runs WHERE task_id=$task
            """, ("$task", taskId));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return new(new EngineeringDocumentView(reader.GetString(0), reader.GetString(1), reader.GetString(2),
            reader.GetString(3), reader.GetString(4), reader.GetString(5), NullableString(reader, 6),
            NullableString(reader, 7), NullableString(reader, 8), reader.GetString(9), reader.GetString(10),
            NullableString(reader, 11), AuthorId: pair.AuthorId, ReviewerId: pair.ReviewerId), reader.GetString(12), reader.GetString(13), reader.GetString(14), reader.GetString(15));
    }

    private static EngineeringDocumentRow RequireEngineeringDocument(SqliteConnection connection, SqliteTransaction tx, string taskId) =>
        FindEngineeringDocument(connection, tx, taskId) ?? throw Conflict("Инженерное предложение ещё не создано.");

    private static bool IsEngineeringDocumentWork(SqliteConnection connection, SqliteTransaction tx, string workItemId) =>
        Scalar(connection, tx, "SELECT qa_card_id FROM engineering_code_acceptance WHERE work_item_id=$work UNION ALL SELECT task_id FROM engineering_code_qa WHERE work_item_id=$work UNION ALL SELECT task_id FROM engineering_qa_current WHERE work_item_id=$work UNION ALL SELECT task_id FROM engineering_code_runs WHERE work_item_id=$work UNION ALL SELECT task_id FROM engineering_document_runs WHERE work_item_id=$work UNION ALL SELECT task_id FROM engineering_document_reviews WHERE work_item_id=$work UNION ALL SELECT task_id FROM engineering_pr_reviews WHERE work_item_id=$work UNION ALL SELECT task_id FROM engineering_code_reviews WHERE work_item_id=$work UNION ALL SELECT task_id FROM engineering_code_rounds WHERE work_item_id=$work UNION ALL SELECT task_id FROM engineering_pr_review_retries WHERE prior_work_item_id=$work UNION ALL SELECT task_id FROM engineering_document_revisions WHERE victor_work_item_id=$work OR steve_work_item_id=$work UNION ALL SELECT task_id FROM engineering_revision_author_retries WHERE previous_victor_work_item_id=$work LIMIT 1", ("$work", workItemId)) is not null;

    private static EngineeringDocumentRow? ExistingEngineeringDocument(SqliteConnection connection, SqliteTransaction tx,
        string taskId, string clientId, string expectedWorkspaceId)
    {
        var row = FindEngineeringDocument(connection, tx, taskId);
        if (FindEngineeringCode(connection, tx, taskId) is not null ||
            Scalar(connection, tx, "SELECT task_id FROM engineering_code_runs WHERE client_id=$client", ("$client", clientId)) is not null)
            throw Conflict("Задача или идентификатор уже закреплены за изменением исходников.");
        if (row is not null)
        {
            if (row.View.ClientId != clientId || row.View.WorkspaceId != expectedWorkspaceId)
                throw Conflict("У этой рабочей копии уже есть инженерное исполнение; второй запуск запрещён.");
            return row;
        }
        if (Scalar(connection, tx, "SELECT task_id FROM engineering_document_runs WHERE client_id=$client",
                ("$client", clientId)) is not null)
            throw Conflict("clientId уже использован другой инженерной задачей.");
        return null;
    }

    internal EngineeringDocumentView? GetEngineeringDocument(string taskId)
    {
        RecoverExpiredWork();
        lock (_gate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction(deferred: true);
            _ = ReadEngineeringTask(connection, tx, taskId);
            var view = FindEngineeringDocument(connection, tx, taskId)?.View;
            tx.Commit();
            return view;
        }
    }

    internal EngineeringDocumentView? ExistingEngineeringDocument(string taskId, string clientId, string expectedWorkspaceId, bool peerReview = false)
    {
        var client = NormalizeEngineeringClientId(clientId);
        ValidateEngineeringDocumentIds(taskId, expectedWorkspaceId);
        RecoverExpiredWork();
        lock (_gate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction(deferred: true);
            _ = ReadEngineeringTask(connection, tx, taskId);
            var existing = ExistingEngineeringDocument(connection, tx, taskId, client, expectedWorkspaceId);
            if (existing is not null && EngineeringPair(connection, tx, taskId).IsPeer != peerReview)
                throw Conflict("Режим ревью зарезервированной инженерной задачи нельзя изменить.");
            var view = existing?.View;
            tx.Commit();
            return view;
        }
    }

    // The gateway provides the actual workspace checks and a bounded verified context. These
    // database checks independently enforce identity, state, project and pinned workspace evidence.
    private static bool EngineeringDocumentWorkspaceAuthorized(SqliteConnection connection, SqliteTransaction tx,
        EngineeringTaskView task, string fingerprint, string workspaceId, EngineeringDocumentRow? row = null)
    {
        var pair = EngineeringPair(connection, tx, task.TaskId);
        if (task.ProjectId != "virtual-office" || task.AssigneeId != pair.AuthorId ||
            task.TaskStatus is not ("backlog" or "in_progress") || task.WorkspaceState != "ready" ||
            task.WorkspaceAssigneeId != pair.AuthorId || task.WorkspaceId != workspaceId ||
            !IsLowerHex(workspaceId, 32) || task.Branch != "vo/task-" + task.TaskId ||
            !(IsLowerHex(task.BaseCommit, 40) || IsLowerHex(task.BaseCommit, 64)) ||
            !Equals(Scalar(connection, tx, "SELECT runtime_id FROM agents WHERE id=$id AND role='Developer'",
                ("$id", pair.AuthorId)), pair.AuthorRuntimeId)) return false;
        return row is null || row.View.TaskId == task.TaskId && row.View.WorkspaceId == workspaceId &&
            row.ProjectFingerprint == fingerprint && row.Branch == task.Branch && row.BaseCommit == task.BaseCommit;
    }

    private static bool EngineeringDocumentProjectMatches(EngineeringProject project, EngineeringTaskView task, string fingerprint) =>
        project.Id == "virtual-office" && project.Id == task.ProjectId && ProjectFingerprint(project) == fingerprint;

    internal EngineeringDocumentStart StartEngineeringDocument(string taskId, string clientId, string expectedWorkspaceId,
        EngineeringProject project, string context, bool peerReview = false)
    {
        var client = NormalizeEngineeringClientId(clientId);
        ValidateEngineeringDocumentIds(taskId, expectedWorkspaceId);
        if (string.IsNullOrWhiteSpace(context) || context.Length > EngineeringDocumentMaxContextChars)
            throw Bad("Контекст рабочей копии отсутствует или превышает допустимый размер.");
        ArgumentNullException.ThrowIfNull(project);
        RecoverExpiredWork();
        return Write((connection, tx) =>
        {
            var (engineering, fingerprint) = ReadEngineeringTask(connection, tx, taskId);
            var existing = ExistingEngineeringDocument(connection, tx, taskId, client, expectedWorkspaceId);
            if (existing is not null)
            {
                if (EngineeringPair(connection, tx, taskId).IsPeer != peerReview)
                    throw Conflict("Режим ревью зарезервированной инженерной задачи нельзя изменить.");
                return new EngineeringDocumentStart(existing.View, null);
            }
            var pair = ReserveEngineeringPair(connection, tx, engineering, peerReview);
            if (!EngineeringDocumentProjectMatches(project, engineering, fingerprint) ||
                !EngineeringDocumentWorkspaceAuthorized(connection, tx, engineering, fingerprint, expectedWorkspaceId) ||
                WorkspacePolicyError(connection, tx, engineering) is not null || IsTeamWorkTask(connection, tx, taskId))
                throw Conflict("Подготовленная рабочая копия и назначение автора не прошли инженерную проверку.");
            if (Scalar(connection, tx, "SELECT id FROM work_items WHERE assignee_id=$agent AND status='running'",
                    ("$agent", pair.AuthorId)) is not null || IsTeamContextProtected(connection, tx, pair.AuthorId))
                throw Conflict("Автор уже выполняет другую работу.");

            var now = Now();
            var workId = Guid.NewGuid().ToString("N");
            var runId = Guid.NewGuid().ToString("N");
            var agent = ReadExecutionAgent(connection, tx, pair.AuthorId, taskId);
            var sessionRef = Scalar(connection, tx, "SELECT session_ref FROM agent_runtime_sessions WHERE agent_id=$agent AND runtime_id=$runtime",
                ("$agent", agent.Id), ("$runtime", agent.RuntimeId)) as string;
            var lease = DateTimeOffset.UtcNow.AddSeconds(120).ToString("O", CultureInfo.InvariantCulture);
            var origin = RuntimeBindings.Origin(agent.RuntimeId);
            var task = UpdateStatus(connection, tx, taskId, "in_progress", agent.Id, origin);
            Execute(connection, tx, """
                INSERT INTO work_items(id,task_id,assignee_id,status,fence,lease_expires_at,created_at,updated_at)
                VALUES($id,$task,$agent,'running',1,$lease,$now,$now)
                """, ("$id", workId), ("$task", taskId), ("$agent", agent.Id), ("$lease", lease), ("$now", now));
            var run = new RuntimeRunView(runId, workId, taskId, agent.Id, agent.RuntimeId, 1, 1, "running", now,
                null, null, null, sessionRef);
            Execute(connection, tx, """
                INSERT INTO agent_runs(id,work_item_id,task_id,agent_id,runtime_id,fence,attempt,status,created_at,session_ref)
                VALUES($run,$work,$task,$agent,$runtime,1,1,'running',$now,$session)
                """, ("$run", runId), ("$work", workId), ("$task", taskId), ("$agent", agent.Id),
                ("$runtime", agent.RuntimeId), ("$now", now), ("$session", sessionRef));
            Execute(connection, tx, """
                INSERT INTO engineering_document_runs(task_id,client_id,workspace_id,project_fingerprint,branch,base_commit,
                    work_item_id,run_id,status,path,created_at,updated_at)
                VALUES($task,$client,$workspace,$fingerprint,$branch,$base,$work,$run,'proposing',$path,$now,$now)
                """, ("$task", taskId), ("$client", client), ("$workspace", expectedWorkspaceId), ("$fingerprint", fingerprint),
                ("$branch", engineering.Branch), ("$base", engineering.BaseCommit), ("$work", workId), ("$run", runId),
                ("$path", EngineeringDocumentPath), ("$now", now));
            Event(connection, tx, "engineering.document.proposing", agent.Id, null, taskId,
                "Автор готовит предложение нового Markdown-файла; Git и файловая система ещё не изменены.", origin);
            Event(connection, tx, "runtime.started", agent.Id, null, taskId, $"{RuntimeBindings.Label(agent.RuntimeId)}: запуск {runId}, попытка 1.", origin);
            var request = new AgentExecutionRequest(runId, 1, agent, task, ReadContext(connection, tx, agent.Id), sessionRef,
                EngineeringDocumentContext: context);
            return new EngineeringDocumentStart(RequireEngineeringDocument(connection, tx, taskId).View, new(run, request));
        });
    }

    private static bool TryParseEngineeringDocumentProposal(string output, RuntimeRunView run, string? sessionRef,
        out EngineeringDocumentProposal? proposal, bool revision, out bool documentTooLarge)
    {
        proposal = null;
        documentTooLarge = false;
        if (output.Length < 1 || output.Length > (revision ? CodexCliRuntimeAdapter.RevisionResponseLimit : EngineeringDocumentMaxOutputChars)) return false;
        try
        {
            using var document = JsonDocument.Parse(output, new JsonDocumentOptions { MaxDepth = 4 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            var fields = document.RootElement.EnumerateObject().ToArray();
            if (fields.Length != 2 || fields.Count(f => f.NameEquals("path")) != 1 || fields.Count(f => f.NameEquals("content")) != 1 ||
                fields.Any(f => f.Value.ValueKind != JsonValueKind.String) ||
                document.RootElement.GetProperty("path").GetString() != EngineeringDocumentPath) return false;
            var value = document.RootElement.GetProperty("content").GetString();
            documentTooLarge = value is not null &&
                value.Length > (revision ? EngineeringDocumentGateway.MaxDocumentChars : EngineeringDocumentGateway.MaxInitialDocumentChars);
            if (documentTooLarge ||
                !(revision
                    ? EngineeringDocumentGateway.TryDocumentBytes(value, out _, out var sha256)
                    : EngineeringDocumentGateway.TryInitialDocumentBytes(value, out _, out sha256)) ||
                ContainsEngineeringSessionReference(value!, run.SessionRef, sessionRef)) return false;
            proposal = new(value!, sha256!);
            return true;
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException) { return false; }
    }

    // A JSON escape could conceal a private UUID from raw-text redaction. Verify
    // the decoded document, including the common compact UUID representation.
    private static bool ContainsEngineeringSessionReference(string content, params string?[] references) =>
        references.Any(reference => Guid.TryParse(reference, out var id) &&
            (content.Contains(id.ToString("D"), StringComparison.OrdinalIgnoreCase) ||
             content.Contains(id.ToString("N"), StringComparison.OrdinalIgnoreCase)));

    private static bool EngineeringDocumentProposalAuthorized(SqliteConnection connection, SqliteTransaction tx,
        RuntimeRunView run, EngineeringDocumentRow row)
    {
        var pair = EngineeringPair(connection, tx, run.TaskId);
        if (row.View.Status != "proposing" || row.View.RunId != run.Id || row.WorkItemId != run.WorkItemId ||
            run.AgentId != pair.AuthorId || run.RuntimeId != pair.AuthorRuntimeId || run.Attempt != 1 || run.Fence != 1)
            return false;
        var (task, fingerprint) = ReadEngineeringTask(connection, tx, run.TaskId);
        return EngineeringDocumentWorkspaceAuthorized(connection, tx, task, fingerprint, row.View.WorkspaceId, row);
    }

    private static void SaveEngineeringDocumentProposal(SqliteConnection connection, SqliteTransaction tx, RuntimeRunView run,
        EngineeringDocumentProposal proposal)
    {
        using var cmd = Command(connection, tx, """
            UPDATE engineering_document_runs SET status='proposal_ready',proposal_content=$content,proposal_sha256=$sha,updated_at=$now
            WHERE run_id=$run AND status='proposing'
            """, ("$content", proposal.Content), ("$sha", proposal.Sha256), ("$now", Now()), ("$run", run.Id));
        if (cmd.ExecuteNonQuery() != 1) throw Conflict("Инженерное предложение уже изменилось.");
        Event(connection, tx, "engineering.document.proposal_ready", run.AgentId, null, run.TaskId,
            "Предложение Markdown сохранено. Для записи файла требуется отдельное подтверждение владельца.", RuntimeBindings.Origin(run.RuntimeId));
    }

    private static void BlockEngineeringDocumentForWork(SqliteConnection connection, SqliteTransaction tx, string workItemId, string error)
    {
        BlockAcceptance(connection, tx, workItemId, error);
        BlockCodeQaForWork(connection, tx, workItemId, error);
        BlockEngineeringCodeForWork(connection, tx, workItemId, error);
        BlockEngineeringRevisionForWork(connection, tx, workItemId, error);
        BlockEngineeringReviewForWork(connection, tx, workItemId, error);
        var taskId = Scalar(connection, tx, "SELECT task_id FROM engineering_document_runs WHERE work_item_id=$work AND status='proposing'",
            ("$work", workItemId)) as string;
        if (taskId is null) return;
        Execute(connection, tx, "UPDATE engineering_document_runs SET status='blocked',error=$error,updated_at=$now WHERE task_id=$task AND status='proposing'",
            ("$error", error), ("$now", Now()), ("$task", taskId));
        Event(connection, tx, "engineering.document.blocked", EngineeringPair(connection, tx, taskId).AuthorId, null, taskId, error, "manual");
    }

    internal EngineeringDocumentApply ReserveEngineeringDocumentApply(string taskId, string expectedWorkspaceId, string runId,
        string expectedProposalSha256, EngineeringProject project)
    {
        ValidateEngineeringDocumentIds(taskId, expectedWorkspaceId);
        if (!IsLowerHex(runId, 32) || !IsLowerHex(expectedProposalSha256, 64)) throw Bad("Недопустимый запуск или контрольная сумма предложения.");
        ArgumentNullException.ThrowIfNull(project);
        return Write((connection, tx) =>
        {
            var row = RequireEngineeringDocument(connection, tx, taskId);
            if (row.View.WorkspaceId != expectedWorkspaceId || row.View.RunId != runId || row.View.ProposalSha256 != expectedProposalSha256)
                throw Conflict("Рабочая копия, запуск или содержимое предложения изменились.");
            var (task, fingerprint) = ReadEngineeringTask(connection, tx, taskId);
            var pair = EngineeringPair(connection, tx, taskId);
            if (!EngineeringDocumentProjectMatches(project, task, fingerprint) || row.ProjectFingerprint != fingerprint ||
                task.WorkspaceId != row.View.WorkspaceId || task.WorkspaceAssigneeId != pair.AuthorId ||
                task.Branch != row.Branch || task.BaseCommit != row.BaseCommit || task.AssigneeId != pair.AuthorId ||
                task.WorkspaceState != "ready") throw Conflict("Рабочая копия больше не соответствует предложению.");
            if (row.View.Status is "applied" or "applying") return new EngineeringDocumentApply(row.View, false, null);
            if (row.View.Status != "proposal_ready" || row.View.ProposalContent is null ||
                !EngineeringDocumentWorkspaceAuthorized(connection, tx, task, fingerprint, expectedWorkspaceId, row))
                throw Conflict("Предложение не готово к записи; автоматический повтор запрещён.");
            var run = FindRun(connection, tx, runId);
            var work = FindWorkItem(connection, tx, row.WorkItemId);
            if (run.Status != "succeeded" || run.AgentId != pair.AuthorId || run.RuntimeId != pair.AuthorRuntimeId ||
                run.TaskId != taskId || run.WorkItemId != work.Id || run.Fence != work.Fence || run.Fence != 1 || run.Attempt != 1 ||
                work.TaskId != taskId || work.AssigneeId != run.AgentId || work.Status != "completed" ||
                EngineeringDocumentHash(row.View.ProposalContent) != expectedProposalSha256)
                throw Conflict("Запуск и сохранённое предложение не прошли проверку.");
            Execute(connection, tx, "UPDATE engineering_document_runs SET status='applying',updated_at=$now WHERE task_id=$task AND status='proposal_ready'",
                ("$now", Now()), ("$task", taskId));
            Event(connection, tx, "engineering.document.apply_reserved", null, pair.AuthorId, taskId,
                "Владелец подтвердил запись одного файла. Зарезервирована единственная попытка.", "manual");
            return new EngineeringDocumentApply(RequireEngineeringDocument(connection, tx, taskId).View, true, row.View.ProposalContent);
        });
    }

    private static string? EngineeringDocumentHash(string content) =>
        EngineeringDocumentGateway.TryDocumentBytes(content, out _, out var sha256) ? sha256 : null;

    internal EngineeringDocumentView FinishEngineeringDocumentApply(string taskId, string workspaceId, string runId,
        string expectedProposalSha256, bool applied, string? observedSha256)
    {
        ValidateEngineeringDocumentIds(taskId, workspaceId);
        if (!IsLowerHex(runId, 32) || !IsLowerHex(expectedProposalSha256, 64)) throw Bad("Недопустимый запуск или контрольная сумма предложения.");
        return Write((connection, tx) =>
        {
            var row = RequireEngineeringDocument(connection, tx, taskId);
            if (row.View.WorkspaceId != workspaceId || row.View.RunId != runId || row.View.ProposalSha256 != expectedProposalSha256 ||
                row.View.Status != "applying") throw Conflict("Резерв записи больше не ожидает подтверждения.");
            var (task, fingerprint) = ReadEngineeringTask(connection, tx, taskId);
            var pair = EngineeringPair(connection, tx, taskId);
            var verified = applied && observedSha256 == expectedProposalSha256 && row.View.ProposalContent is not null &&
                EngineeringDocumentHash(row.View.ProposalContent) == expectedProposalSha256 &&
                EngineeringDocumentWorkspaceAuthorized(connection, tx, task, fingerprint, workspaceId, row) &&
                task.TaskStatus == "in_progress";
            var now = Now();
            var error = verified ? null : "Запись или проверка файла не подтверждена; возможны локальные изменения. Автоматического повтора нет.";
            Execute(connection, tx, """
                UPDATE engineering_document_runs SET status=$status,error=$error,applied_at=$applied,updated_at=$now
                WHERE task_id=$task AND status='applying'
                """, ("$status", verified ? "applied" : "blocked"), ("$error", error), ("$applied", verified ? now : null),
                ("$now", now), ("$task", taskId));
            if (verified) _ = UpdateStatus(connection, tx, taskId, "review", pair.AuthorId, "manual");
            Event(connection, tx, verified ? "engineering.document.applied" : "engineering.document.blocked", null,
                pair.AuthorId, taskId, verified ? "Markdown-файл записан в свою рабочую копию и проверен по SHA-256; требуется независимое ревью." : error!, "manual");
            return RequireEngineeringDocument(connection, tx, taskId).View;
        });
    }

    private static void RecoverEngineeringDocuments(SqliteConnection connection, SqliteTransaction tx)
    {
        var abandoned = new List<string>();
        using (var cmd = Command(connection, tx, "SELECT task_id FROM engineering_document_runs WHERE status IN ('proposing','applying')"))
        using (var reader = cmd.ExecuteReader()) while (reader.Read()) abandoned.Add(reader.GetString(0));
        Execute(connection, tx, "UPDATE engineering_document_runs SET status='blocked',error=$error,updated_at=$now WHERE status IN ('proposing','applying')",
            ("$error", EngineeringDocumentInterrupted), ("$now", Now()));
        foreach (var taskId in abandoned)
            Event(connection, tx, "engineering.document.blocked", null, EngineeringPair(connection, tx, taskId).AuthorId, taskId,
                EngineeringDocumentInterrupted, "manual");
    }
}
