using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace VirtualOffice.Api;

public sealed partial class OfficeStore
{
    private const string EngineeringReviewInterrupted = "Инженерное ревью прервано; результат не подтверждён. Автоматического повтора нет.";
    private sealed record EngineeringReviewRow(EngineeringDocumentReviewView View, string? ReviewTaskId, string? WorkItemId,
        EngineeringPrReviewView? Pr = null, bool IsSource = false);
    private sealed record EngineeringReviewVerdict(string Decision, string Summary, string FindingsJson);

    private static EngineeringReviewRow? FindEngineeringDocumentReview(SqliteConnection connection, SqliteTransaction tx, string taskId)
    {
        using var cmd = Command(connection, tx, """
            SELECT task_id,workspace_id,document_run_id,document_sha256,run_id,status,decision,summary,findings_json,error,
                created_at,updated_at,review_task_id,work_item_id
            FROM engineering_document_reviews WHERE task_id=$task
            """, ("$task", taskId));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return new(new EngineeringDocumentReviewView(reader.GetString(0), reader.GetString(1), reader.GetString(2),
            reader.GetString(3), NullableString(reader, 4), reader.GetString(5), NullableString(reader, 6),
            NullableString(reader, 7), reader.IsDBNull(8) ? [] : JsonSerializer.Deserialize<string[]>(reader.GetString(8)) ?? [],
            NullableString(reader, 9), reader.GetString(10), reader.GetString(11)), NullableString(reader, 12), NullableString(reader, 13));
    }

    private static EngineeringReviewRow? FindEngineeringReviewByWork(SqliteConnection connection, SqliteTransaction tx, string workItemId)
    {
        var taskId = Scalar(connection, tx, "SELECT task_id FROM engineering_document_reviews WHERE work_item_id=$work", ("$work", workItemId)) as string;
        if (taskId is not null) return FindEngineeringDocumentReview(connection, tx, taskId);
        taskId = Scalar(connection, tx, "SELECT task_id FROM engineering_pr_reviews WHERE work_item_id=$work", ("$work", workItemId)) as string;
        if (taskId is not null) return FindEngineeringPrReview(connection, tx, taskId);
        taskId = Scalar(connection, tx, "SELECT task_id FROM engineering_code_reviews WHERE work_item_id=$work", ("$work", workItemId)) as string;
        return taskId is null ? null : FindCodeReview(connection, tx, taskId);
    }

    internal string[] PendingEngineeringDocumentReviews()
    {
        RecoverExpiredWork();
        lock (_gate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction(deferred: true);
            if (EngineeringPublicationAutomationEnabled(connection, tx)) return [];
            var ids = new List<string>();
            using (var cmd = Command(connection, tx, """
                SELECT d.task_id FROM engineering_document_runs d
                JOIN tasks t ON t.id=d.task_id
                WHERE d.status='applied' AND t.status='review'
                AND NOT EXISTS(SELECT 1 FROM engineering_document_reviews r WHERE r.task_id=d.task_id)
                AND NOT EXISTS(SELECT 1 FROM engineering_document_publications p WHERE p.task_id=d.task_id)
                AND NOT EXISTS(SELECT 1 FROM engineering_peer_assignments a WHERE a.task_id=d.task_id)
                ORDER BY d.rowid
                """))
            using (var reader = cmd.ExecuteReader()) while (reader.Read()) ids.Add(reader.GetString(0));
            tx.Commit();
            return ids.ToArray();
        }
    }

    internal EngineeringDocumentReviewView? GetEngineeringDocumentReview(string taskId)
    {
        RecoverExpiredWork();
        lock (_gate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction(deferred: true);
            _ = ReadEngineeringTask(connection, tx, taskId);
            var view = FindEngineeringDocumentReview(connection, tx, taskId)?.View;
            tx.Commit();
            return view;
        }
    }

    // An applied document is immutable in V15/V16. Recheck the original author,
    // persistent workspace fingerprint, successful author run/fence and exact hash.
    // This does not claim that the filesystem is unchanged: the gateway supplies
    // freshly verified bytes to the orchestrator before the review is started.
    private static bool ReviewableEngineeringDocument(SqliteConnection connection, SqliteTransaction tx,
        EngineeringDocumentRow row, EngineeringTaskView task, string fingerprint, string expectedSha256)
    {
        var pair = EngineeringPair(connection, tx, task.TaskId);
        var view = row.View;
        if (view.Status != "applied" || view.AppliedAt is null || view.Error is not null || view.Path != EngineeringDocumentPath ||
            view.ProposalSha256 != expectedSha256 || view.ProposalContent is null || EngineeringDocumentHash(view.ProposalContent) != expectedSha256 ||
            task.ProjectId != "virtual-office" || task.TaskId != view.TaskId || task.TaskStatus != "review" ||
            task.AssigneeId != pair.AuthorId || task.WorkspaceState != "ready" || task.WorkspaceId != view.WorkspaceId ||
            task.WorkspaceAssigneeId != pair.AuthorId || task.BaseCommit != row.BaseCommit || task.Branch != row.Branch || task.Error is not null ||
            row.ProjectFingerprint != fingerprint || !IsLowerHex(view.WorkspaceId, 32) || !IsLowerHex(view.RunId, 32) ||
            task.Branch != "vo/task-" + task.TaskId || !(IsLowerHex(task.BaseCommit, 40) || IsLowerHex(task.BaseCommit, 64)) ||
            !Equals(Scalar(connection, tx, "SELECT runtime_id FROM agents WHERE id=$id AND role='Developer'",
                ("$id", pair.AuthorId)), pair.AuthorRuntimeId)) return false;
        var run = FindRun(connection, tx, view.RunId);
        var work = FindWorkItem(connection, tx, row.WorkItemId);
        return run.Status == "succeeded" && run.TaskId == task.TaskId && run.AgentId == pair.AuthorId &&
            run.RuntimeId == pair.AuthorRuntimeId && run.WorkItemId == work.Id && run.Fence == work.Fence && run.Fence == 1 && run.Attempt == 1 &&
            work.TaskId == task.TaskId && work.AssigneeId == pair.AuthorId && work.Status == "completed";
    }

    private static EngineeringDocumentRow RequireReviewableEngineeringDocument(SqliteConnection connection, SqliteTransaction tx,
        string taskId, EngineeringProject project, string expectedSha256)
    {
        if (!IsLowerHex(taskId, 32) || !IsLowerHex(expectedSha256, 64)) throw Bad("Недопустимый ID задачи или SHA-256 документа.");
        ArgumentNullException.ThrowIfNull(project);
        var (task, fingerprint) = ReadEngineeringTask(connection, tx, taskId);
        var document = RequireEngineeringDocument(connection, tx, taskId);
        if (!EngineeringDocumentProjectMatches(project, task, fingerprint) ||
            !ReviewableEngineeringDocument(connection, tx, document, task, fingerprint, expectedSha256))
            throw Conflict("Документ, проект или подтверждённое назначение изменились; ревью недоступно.");
        return document;
    }

    private static EngineeringReviewRow? ExistingDocumentReview(SqliteConnection connection, SqliteTransaction tx, EngineeringDocumentRow document)
    {
        var row = FindEngineeringDocumentReview(connection, tx, document.View.TaskId);
        if (row is not null && (row.View.DocumentSha256 != document.View.ProposalSha256 || row.View.WorkspaceId != document.View.WorkspaceId ||
            row.View.DocumentRunId != document.View.RunId)) throw Conflict("Сохранённое ревью относится к другой версии документа.");
        return row;
    }

    internal EngineeringDocumentReviewStart StartEngineeringDocumentReview(string taskId, EngineeringProject project,
        string expectedSha256, string verifiedContent)
    {
        // The caller must pass the exact verified UTF-8 document, not a summary.
        if (EngineeringDocumentHash(verifiedContent) != expectedSha256) throw Bad("Полученное содержимое не соответствует SHA-256.");
        RecoverExpiredWork();
        return Write<EngineeringDocumentReviewStart>((connection, tx) =>
        {
            var document = RequireReviewableEngineeringDocument(connection, tx, taskId, project, expectedSha256);
            if (EngineeringPair(connection, tx, taskId).IsPeer)
                throw Conflict("Peer review requires the confirmed GitHub PR route.");
            if (verifiedContent != document.View.ProposalContent) throw Conflict("Проверенное содержимое не совпадает с предложением Виктора.");
            var existing = ExistingDocumentReview(connection, tx, document);
            if (existing is not null) return new(existing.View, null);
            if (EngineeringPublicationAutomationEnabled(connection, tx) || FindEngineeringPublication(connection, tx, taskId) is not null)
                throw Conflict("Local document review is disabled for the formal publication flow.");
            if (!Equals(Scalar(connection, tx, "SELECT runtime_id FROM agents WHERE id=$id AND role='Tech Lead'",
                ("$id", RuntimeBindings.ClaudeEmployee)), RuntimeBindings.Claude)) throw Conflict("Стив не привязан к независимому Claude Code.");
            if (Scalar(connection, tx, "SELECT id FROM work_items WHERE assignee_id=$agent AND status='running'",
                ("$agent", RuntimeBindings.ClaudeEmployee)) is not null || IsTeamContextProtected(connection, tx, RuntimeBindings.ClaudeEmployee))
                throw Conflict("Стив уже выполняет другую работу.");

            var claim = ClaimEngineeringReviewWork(connection, tx, taskId, verifiedContent);
            var run = claim.Run;
            var now = run.CreatedAt;
            Execute(connection, tx, """
                INSERT INTO engineering_document_reviews(task_id,workspace_id,document_run_id,document_sha256,review_task_id,work_item_id,run_id,status,created_at,updated_at)
                VALUES($task,$workspace,$documentRun,$sha,$reviewTask,$work,$run,'running',$now,$now)
                """, ("$task", taskId), ("$workspace", document.View.WorkspaceId), ("$documentRun", document.View.RunId), ("$sha", expectedSha256),
                ("$reviewTask", run.TaskId), ("$work", run.WorkItemId), ("$run", run.Id), ("$now", now));
            InsertMessage(connection, tx, RuntimeBindings.VictorEmployee, RuntimeBindings.ClaudeEmployee,
                $"Office автоматически передал подтверждённый файл {EngineeringDocumentPath} на независимое ревью Стиву (SHA-256 {expectedSha256}).",
                taskId, "review.requested", "manual");
            Event(connection, tx, "engineering.document.review_started", run.AgentId, null, taskId,
                "Стив проверяет точное содержимое записанного файла; автор и статус исходной карточки не меняются.", "claude-code");
            Event(connection, tx, "runtime.started", run.AgentId, null, taskId,
                $"Claude Code: запуск {run.Id}, попытка 1.", "claude-code");
            return new(FindEngineeringDocumentReview(connection, tx, taskId)!.View, claim);
        });
    }

    private static ClaimedRun ClaimEngineeringReviewWork(SqliteConnection connection, SqliteTransaction tx,
        string parentTaskId, string verifiedContent, bool prReview = false, string? sourceCorrection = null)
    {
        // Both review routes use the pinned reviewer's own isolated lease, dedicated hidden task
        // and existing private session. No author assignment or work item changes.
        var pair = EngineeringPair(connection, tx, parentTaskId);
        if ((!prReview && pair.IsPeer) || !EngineeringReviewerBound(connection, tx, pair))
            throw Conflict("The independent pinned reviewer is not available.");
        var parent = FindTask(connection, tx, parentTaskId);
        if (parent.AssigneeId != pair.AuthorId) throw Conflict("Engineering author assignment changed.");
        var employee = sourceCorrection is null ? pair.ReviewerId : pair.AuthorId;
        var reviewTask = InsertTask(connection, tx, Guid.NewGuid().ToString("N"), parent.Title, sourceCorrection ?? parent.Description,
            employee, parent.Priority);
        var now = Now();
        Execute(connection, tx, "UPDATE tasks SET status='in_progress',updated_at=$now WHERE id=$task",
            ("$now", now), ("$task", reviewTask.Id));
        var (agent, run) = LeaseReviewCard(connection, tx, reviewTask, prReview);
        var runId = run.Id;
        var sessionRef = run.SessionRef;
        var request = new AgentExecutionRequest(runId, 1, agent,
            reviewTask with { Status = "in_progress", ProjectId = parent.ProjectId, WorkspaceState = parent.WorkspaceState },
            ReadContext(connection, tx, agent.Id), sessionRef, IsConsultation: sourceCorrection is null,
            EngineeringReviewContext: sourceCorrection is null ? verifiedContent : null,
            EngineeringCodeContext: sourceCorrection is null ? null : verifiedContent);
        return new(run, request);
    }

    private static (AgentView Agent, RuntimeRunView Run) LeaseReviewCard(SqliteConnection connection, SqliteTransaction tx,
        TaskView reviewTask, bool prReview)
    {
        var employee = reviewTask.AssigneeId;
        var now = Now();
        var workId = Guid.NewGuid().ToString("N");
        var runId = Guid.NewGuid().ToString("N");
        var agent = ReadExecutionAgent(connection, tx, employee, reviewTask.Id);
        var sessionRef = Scalar(connection, tx, "SELECT session_ref FROM agent_runtime_sessions WHERE agent_id=$agent AND runtime_id=$runtime",
            ("$agent", agent.Id), ("$runtime", agent.RuntimeId)) as string;
        var lease = DateTimeOffset.UtcNow.AddSeconds(prReview ? EngineeringPrReviewTiming.WorkLeaseSeconds : 120).ToString("O", CultureInfo.InvariantCulture);
        Execute(connection, tx, """
            INSERT INTO work_items(id,task_id,assignee_id,status,fence,lease_expires_at,created_at,updated_at)
            VALUES($id,$task,$agent,'running',1,$lease,$now,$now)
            """, ("$id", workId), ("$task", reviewTask.Id), ("$agent", agent.Id), ("$lease", lease), ("$now", now));
        var run = new RuntimeRunView(runId, workId, reviewTask.Id, agent.Id, agent.RuntimeId, 1, 1, "running", now,
            null, null, null, sessionRef);
        Execute(connection, tx, """
            INSERT INTO agent_runs(id,work_item_id,task_id,agent_id,runtime_id,fence,attempt,status,created_at,session_ref)
            VALUES($run,$work,$task,$agent,$runtime,1,1,'running',$now,$session)
            """, ("$run", runId), ("$work", workId), ("$task", reviewTask.Id), ("$agent", agent.Id),
            ("$runtime", agent.RuntimeId), ("$now", now), ("$session", sessionRef));
        return (agent,run);
    }

    internal EngineeringDocumentReviewView BlockPendingEngineeringDocumentReview(string taskId, EngineeringProject project,
        string expectedSha256, string error)
    {
        // Preserve only a caller-selected bounded diagnostic, not provider output or paths.
        if (string.IsNullOrWhiteSpace(error) || error.Length > 500) throw Bad("Недопустимая диагностика проверки файла.");
        return Write((connection, tx) =>
        {
            var document = RequireReviewableEngineeringDocument(connection, tx, taskId, project, expectedSha256);
            if (EngineeringPair(connection, tx, taskId).IsPeer)
                throw Conflict("Peer review requires the confirmed GitHub PR route.");
            var existing = ExistingDocumentReview(connection, tx, document);
            if (existing is not null) return existing.View;
            if (EngineeringPublicationAutomationEnabled(connection, tx) || FindEngineeringPublication(connection, tx, taskId) is not null)
                throw Conflict("Local document review is disabled for the formal publication flow.");
            var now = Now();
            Execute(connection, tx, """
                INSERT INTO engineering_document_reviews(task_id,workspace_id,document_run_id,document_sha256,status,error,created_at,updated_at)
                VALUES($task,$workspace,$documentRun,$sha,'blocked',$error,$now,$now)
                """, ("$task", taskId), ("$workspace", document.View.WorkspaceId), ("$documentRun", document.View.RunId),
                ("$sha", expectedSha256), ("$error", error), ("$now", now));
            Event(connection, tx, "engineering.document.review_blocked", null, RuntimeBindings.ClaudeEmployee, taskId, error, "manual");
            return FindEngineeringDocumentReview(connection, tx, taskId)!.View;
        });
    }

    private static bool EngineeringReviewAuthorized(SqliteConnection connection, SqliteTransaction tx, RuntimeRunView run, EngineeringReviewRow row)
    {
        var review = row.View;
        var pair = EngineeringPair(connection, tx, review.TaskId);
        if (review.Status != "running" || review.RunId != run.Id || row.WorkItemId != run.WorkItemId || row.ReviewTaskId != run.TaskId ||
            run.AgentId != pair.ReviewerId || run.RuntimeId != pair.ReviewerRuntimeId || run.Attempt != 1 || run.Fence != 1 ||
            !EngineeringReviewerBound(connection, tx, pair) || (pair.IsPeer && row.Pr is null)) return false;
        if (row.IsSource) return row.Pr is not null && MatchesCodeReview(connection, tx, row.Pr);
        var (task, fingerprint) = ReadEngineeringTask(connection, tx, review.TaskId);
        var document = RequireEngineeringDocument(connection, tx, review.TaskId);
        return (row.Pr is null || PrReviewMatchesPublication(connection, tx, row.Pr)) &&
            document.View.RunId == review.DocumentRunId && document.View.WorkspaceId == review.WorkspaceId &&
            ReviewableEngineeringDocument(connection, tx, document, task, fingerprint, review.DocumentSha256);
    }

    private static bool EngineeringReviewerBound(SqliteConnection connection, SqliteTransaction tx, EngineeringParticipants pair) =>
        pair.AuthorId != pair.ReviewerId && RuntimeBindings.Employee(pair.ReviewerRuntimeId) == pair.ReviewerId &&
        Equals(Scalar(connection, tx, "SELECT runtime_id FROM agents WHERE id=$id AND role=$role",
            ("$id", pair.ReviewerId), ("$role", pair.ReviewerRole)), pair.ReviewerRuntimeId);

    private static bool TryParseEngineeringReviewVerdict(string output, RuntimeRunView run, string? sessionRef,
        out EngineeringReviewVerdict? verdict)
    {
        verdict = null;
        if (output.Length is < 1 or > 3500) return false;
        try
        {
            using var json = JsonDocument.Parse(output, new JsonDocumentOptions { MaxDepth = 4 });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
                if (!names.Add(property.Name) || property.Name is not ("decision" or "summary" or "findings")) return false;
            if (names.Count != 3 || root.GetProperty("decision").ValueKind != JsonValueKind.String ||
                root.GetProperty("summary").ValueKind != JsonValueKind.String || root.GetProperty("findings").ValueKind != JsonValueKind.Array)
                return false;
            var decision = root.GetProperty("decision").GetString();
            var summary = root.GetProperty("summary").GetString();
            var findings = new List<string>();
            foreach (var finding in root.GetProperty("findings").EnumerateArray())
            {
                if (finding.ValueKind != JsonValueKind.String || !ValidEngineeringReviewText(finding.GetString(), 1000, run.SessionRef, sessionRef)) return false;
                findings.Add(finding.GetString()!);
            }
            if (decision is not ("approve" or "changes_requested") || !ValidEngineeringReviewText(summary, 1200, run.SessionRef, sessionRef) ||
                findings.Count > 8 || (decision == "approve") != (findings.Count == 0)) return false;
            verdict = new(decision!, summary!, root.GetProperty("findings").GetRawText());
            return true;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException) { return false; }
    }

    private static bool ValidEngineeringReviewText(string? text, int max, params string?[] refs) =>
        text is not null && text.Length <= max && EngineeringDocumentGateway.TryDocumentBytes(text, out _, out _) &&
        !ContainsEngineeringSessionReference(text, refs);

    private static void SaveEngineeringReviewVerdict(SqliteConnection connection, SqliteTransaction tx,
        RuntimeRunView run, EngineeringReviewRow row, EngineeringReviewVerdict verdict, string output)
    {
        if (row.Pr is not null)
        {
            SaveEngineeringPrReviewVerdict(connection, tx, run, row.Pr, verdict, row.IsSource);
            return;
        }
        var status = verdict.Decision == "approve" ? "approved" : "changes_requested";
        // Preserve the already validated JSON array without reserializing Unicode or
        // changing its length; every decoded item was checked for session leakage.
        using var cmd = Command(connection, tx, """
            UPDATE engineering_document_reviews SET status=$status,decision=$decision,summary=$summary,findings_json=$findings,updated_at=$now
            WHERE run_id=$run AND status='running'
            """, ("$status", status), ("$decision", verdict.Decision), ("$summary", verdict.Summary), ("$findings", verdict.FindingsJson),
            ("$now", Now()), ("$run", run.Id));
        if (cmd.ExecuteNonQuery() != 1) throw Conflict("Инженерное ревью уже изменилось.");
        // Internal work finished; parent card still Review. Only actual publication/acceptance can finish it.
        Execute(connection, tx, "UPDATE tasks SET status='done',updated_at=$now WHERE id=$task", ("$now", Now()), ("$task", run.TaskId));
        InsertMessage(connection, tx, run.AgentId, RuntimeBindings.VictorEmployee,
            Bound((status == "approved" ? "Независимое инженерное ревью одобрено. " : "Стив запросил доработки. ") + output, 4000),
            row.View.TaskId, status == "approved" ? "review.approved" : "review.changes_requested", "claude-code");
        Event(connection, tx, status == "approved" ? "engineering.document.review_approved" : "engineering.document.review_changes_requested",
            run.AgentId, RuntimeBindings.VictorEmployee, row.View.TaskId,
            status == "approved" ? "Стив одобрил содержимое; публикация и окончательная приёмка не выполнялись."
                : "Стив передал замечания Виктору; исправление ещё не выполнено, файл и исходная карточка не изменены.", "claude-code");
    }

    private static void BlockEngineeringReviewForWork(SqliteConnection connection, SqliteTransaction tx, string workItemId, string error)
    {
        var row = FindEngineeringReviewByWork(connection, tx, workItemId);
        if (row is null || row.View.Status != "running") return;
        if (row.Pr is not null)
        {
            if (row.IsSource) StopCodeReview(connection, tx, row.Pr, error);
            else BlockEngineeringPrReviewForWork(connection, tx, row.Pr, error);
            return;
        }
        Execute(connection, tx, "UPDATE engineering_document_reviews SET status='blocked',error=$error,updated_at=$now WHERE task_id=$task AND status='running'",
            ("$error", Bound(error, 500)), ("$now", Now()), ("$task", row.View.TaskId));
        Event(connection, tx, "engineering.document.review_blocked", RuntimeBindings.ClaudeEmployee, RuntimeBindings.VictorEmployee,
            row.View.TaskId, Bound(error, 500), "manual");
    }

    private static void RecoverEngineeringDocumentReviews(SqliteConnection connection, SqliteTransaction tx)
    {
        var ids = new List<string>();
        using (var cmd = Command(connection, tx, "SELECT work_item_id FROM engineering_document_reviews WHERE status='running'"))
        using (var reader = cmd.ExecuteReader()) while (reader.Read()) ids.Add(reader.GetString(0));
        foreach (var id in ids) BlockEngineeringReviewForWork(connection, tx, id, EngineeringReviewInterrupted);
    }
}
