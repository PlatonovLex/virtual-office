using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace VirtualOffice.Api;

public sealed partial class OfficeStore
{
    private const string EngineeringPrReviewAutomationKey = "engineering_pr_review_auto";
    private const long MaxReviewId = 9_007_199_254_740_991;

    private static bool EngineeringPrReviewAutomationEnabled(SqliteConnection connection, SqliteTransaction tx) =>
        Equals(Scalar(connection, tx, "SELECT value FROM settings WHERE key=$key",
            ("$key", EngineeringPrReviewAutomationKey)), "true");

    internal bool EngineeringPrReviewAutomationEnabled()
    {
        lock (_gate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction(deferred: true);
            var enabled = EngineeringPrReviewAutomationEnabled(connection, tx);
            tx.Commit();
            return enabled;
        }
    }

    internal bool SetEngineeringPrReviewAutomation(bool enabled) => Write((connection, tx) =>
    {
        if (EngineeringPrReviewAutomationEnabled(connection, tx) != enabled)
        {
            Execute(connection, tx, "INSERT INTO settings(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
                ("$key", EngineeringPrReviewAutomationKey), ("$value", enabled ? "true" : "false"));
            Event(connection, tx, "engineering.pr_review.automation", null, null, null,
                enabled ? "Владелец разрешил инженерное ревью подтверждённого GitHub PR закреплённым независимым ревьюером и публикацию одного комментария к точному коммиту."
                    : "Владелец остановил новые запуски ревью и новые резервы публикации комментариев. Уже зарезервированная операция не прерывается.", "manual");
        }
        return enabled;
    });

    // Project to the common private execution row; the public V16 local-review
    // query still reads ONLY engineering_document_reviews. This projection is never
    // returned by the legacy local-review endpoint for PR tasks.
    private static EngineeringReviewRow? FindEngineeringPrReview(SqliteConnection connection, SqliteTransaction tx, string taskId)
    {
        var pair = EngineeringPair(connection, tx, taskId);
        using var cmd = Command(connection, tx, """
            SELECT task_id,workspace_id,document_run_id,document_sha256,commit_sha,pr_number,pr_url,
              status,run_id,decision,summary,findings_json,error,review_id,review_url,created_at,updated_at,review_task_id,work_item_id,
              (SELECT h.prior_run_id FROM engineering_pr_review_retries h WHERE h.task_id=engineering_pr_reviews.task_id)
            FROM engineering_pr_reviews WHERE task_id=$task
            """, ("$task", taskId));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        var pr = new EngineeringPrReviewView(reader.GetString(0), reader.GetString(1), reader.GetString(2),
            reader.GetString(3), reader.GetString(4), reader.GetInt32(5), reader.GetString(6), reader.GetString(7),
            NullableString(reader, 8), NullableString(reader, 9), NullableString(reader, 10),
            reader.IsDBNull(11) ? [] : JsonSerializer.Deserialize<string[]>(reader.GetString(11)) ?? [],
            NullableString(reader, 12), reader.IsDBNull(13) ? null : reader.GetInt64(13),
            NullableString(reader, 14), reader.GetString(15), reader.GetString(16),
            PreviousRunId: NullableString(reader, 19), RetryCount: reader.IsDBNull(19) ? 0 : 1,
            AuthorId: pair.AuthorId, ReviewerId: pair.ReviewerId);
        return new(new EngineeringDocumentReviewView(pr.TaskId, pr.WorkspaceId, pr.DocumentRunId, pr.DocumentSha256,
            pr.RunId, pr.Status, pr.Decision, pr.Summary, pr.Findings, pr.Error, pr.CreatedAt, pr.UpdatedAt),
            NullableString(reader, 17), NullableString(reader, 18), pr);
    }

    internal EngineeringPrReviewView? GetEngineeringPrReview(string taskId)
    {
        RecoverExpiredWork();
        lock (_gate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction(deferred: true);
            _ = ReadEngineeringTask(connection, tx, taskId);
            var row = FindEngineeringPrReview(connection, tx, taskId);
            var review = row is null ? null : row.Pr! with { RetryAvailable = PrReviewCanRetry(connection, tx, row) };
            tx.Commit();
            return review;
        }
    }

    private static bool PublishedPrMatchesDocument(EngineeringDocumentPublicationView? publication, EngineeringDocumentRow document,
        string expectedCommit, int prNumber) => publication is not null &&
        publication.TaskId == document.View.TaskId && publication.Status == "pr_created" &&
        publication.Error is null && publication.CommittedAt is not null && publication.PushedAt is not null &&
        PublicationMatches(publication, document.View.WorkspaceId, document.View.RunId, document.View.ProposalSha256!) &&
        publication.CommitSha == expectedCommit && IsLowerHex(expectedCommit, 40) &&
        document.BaseCommit.Length == 40 && expectedCommit != document.BaseCommit &&
        publication.PrNumber == prNumber && prNumber > 0 &&
        publication.PrUrl == EngineeringPublicationPrPrefix + prNumber.ToString(CultureInfo.InvariantCulture);

    private static bool PrReviewMatchesPublication(SqliteConnection connection, SqliteTransaction tx, EngineeringPrReviewView pr)
    {
        var document = RequireEngineeringDocument(connection, tx, pr.TaskId);
        var publication = FindEngineeringPublication(connection, tx, pr.TaskId);
        return PublishedPrMatchesDocument(publication, document, pr.CommitSha, pr.PrNumber) &&
            pr.DocumentSha256 == document.View.ProposalSha256 && pr.DocumentRunId == document.View.RunId &&
            pr.WorkspaceId == document.View.WorkspaceId && publication!.PrUrl == pr.PrUrl;
    }

    private static bool PrReviewableDocument(SqliteConnection connection, SqliteTransaction tx,
        EngineeringDocumentRow document, EngineeringTaskView task, string fingerprint, string expectedSha256,
        EngineeringDocumentPublicationView? publication, string expectedCommit, int prNumber)
    {
        return ReviewableEngineeringDocument(connection, tx, document, task, fingerprint, expectedSha256) &&
            PublishedPrMatchesDocument(publication, document, expectedCommit, prNumber) &&
            !IsTeamWorkTask(connection, tx, task.TaskId) && !IsOwnerChatTask(connection, tx, task.TaskId) &&
            Scalar(connection, tx, "SELECT task_id FROM engineering_document_reviews WHERE task_id=$task AND status='running'",
                ("$task", task.TaskId)) is null;
    }

    private static EngineeringDocumentPublicationView RequirePrReviewableDocument(SqliteConnection connection, SqliteTransaction tx,
        string taskId, EngineeringProject project, string expectedSha256, string expectedCommit, int prNumber)
    {
        if (!IsLowerHex(expectedCommit, 40) || prNumber <= 0)
            throw Bad("Недопустимая ревизия опубликованного PR.");
        var document = RequireReviewableEngineeringDocument(connection, tx, taskId, project, expectedSha256);
        var (task, fingerprint) = ReadEngineeringTask(connection, tx, taskId);
        var publication = FindEngineeringPublication(connection, tx, taskId);
        if (project.RemoteUrl != EngineeringPublicationRepository || project.BaseBranch != "main" ||
            !PrReviewableDocument(connection, tx, document, task, fingerprint, expectedSha256, publication, expectedCommit, prNumber))
            throw Conflict("Подтверждённая публикация PR, документ или назначение изменились.");
        return publication!;
    }

    private static void RequirePrReviewIdentity(EngineeringPrReviewView review, EngineeringDocumentPublicationView publication)
    {
        if (review.TaskId != publication.TaskId || review.WorkspaceId != publication.WorkspaceId ||
            review.DocumentRunId != publication.DocumentRunId || review.DocumentSha256 != publication.DocumentSha256 ||
            review.CommitSha != publication.CommitSha || review.PrNumber != publication.PrNumber || review.PrUrl != publication.PrUrl)
            throw Conflict("Сохранённое PR-ревью связано с другой публикацией.");
    }

    private static bool PrReviewRunConfirmed(SqliteConnection connection, SqliteTransaction tx, EngineeringReviewRow row)
    {
        var pair = EngineeringPair(connection, tx, row.View.TaskId);
        if (row.Pr?.RunId is not string runId || row.WorkItemId is null || row.ReviewTaskId is null ||
            row.Pr.Decision is null || row.Pr.Summary is null ||
            !EngineeringReviewerBound(connection, tx, pair)) return false;
        var run = FindRun(connection, tx, runId);
        var work = FindWorkItem(connection, tx, row.WorkItemId);
        var task = FindTask(connection, tx, row.ReviewTaskId);
        return run.Status == "succeeded" && run.Id == row.Pr.RunId && run.TaskId == row.ReviewTaskId &&
            run.WorkItemId == row.WorkItemId && run.AgentId == pair.ReviewerId && run.RuntimeId == pair.ReviewerRuntimeId &&
            run.Fence == 1 && run.Attempt == 1 &&
            work.Id == run.WorkItemId && work.TaskId == run.TaskId && work.AssigneeId == run.AgentId &&
            work.Status == "completed" && work.Fence == run.Fence &&
            task.Id == run.TaskId && task.AssigneeId == run.AgentId && task.Status == "done" &&
            run.Output is string output && TryParseEngineeringReviewVerdict(output, run, run.SessionRef, out var verdict) &&
            verdict!.Decision == row.Pr.Decision && verdict.Summary == row.Pr.Summary &&
            (JsonSerializer.Deserialize<string[]>(verdict.FindingsJson) ?? []).SequenceEqual(row.Pr.Findings);
    }

    private static bool PrReviewCanRetry(SqliteConnection connection, SqliteTransaction tx, EngineeringReviewRow row)
    {
        // This is only the server-side local eligibility. The caller must also
        // freshly verify the immutable GitHub head and document before claiming.
        var pr = row.Pr!;
        var pair = EngineeringPair(connection, tx, pr.TaskId);
        if (pr.Status != "blocked" || pr.Error is null || pr.RunId is null ||
            row.WorkItemId is null || row.ReviewTaskId is null || pr.RetryCount != 0 ||
            pr.Decision is not null || pr.Summary is not null || pr.Findings.Length != 0 ||
            pr.ReviewId is not null || pr.ReviewUrl is not null ||
            !EngineeringPrReviewAutomationEnabled(connection, tx) ||
            !EngineeringReviewerBound(connection, tx, pair) ||
            Scalar(connection, tx, "SELECT id FROM work_items WHERE assignee_id=$agent AND status='running'",
                ("$agent", pair.ReviewerId)) is not null ||
            IsTeamContextProtected(connection, tx, pair.ReviewerId) ||
            Scalar(connection, tx, "SELECT task_id FROM engineering_pr_reviews WHERE status IN ('running','posting') LIMIT 1") is not null ||
            // Even if a damaged review row lost its verdict, a previous remote
            // publication reservation is a hard blocker, not a retry candidate.
            Scalar(connection, tx, "SELECT id FROM events WHERE task_id=$task AND type IN ('engineering.pr_review.posting','engineering.pr_review.commented','engineering.pr_review.verdict_ready') LIMIT 1",
                ("$task", pr.TaskId)) is not null) return false;

        var (parent, fingerprint) = ReadEngineeringTask(connection, tx, pr.TaskId);
        var doc = RequireEngineeringDocument(connection, tx, pr.TaskId);
        if (!PrReviewMatchesPublication(connection, tx, pr) ||
            !PrReviewableDocument(connection, tx, doc, parent, fingerprint, pr.DocumentSha256,
                FindEngineeringPublication(connection, tx, pr.TaskId), pr.CommitSha, pr.PrNumber)) return false;

        var run = FindRun(connection, tx, pr.RunId);
        var work = FindWorkItem(connection, tx, row.WorkItemId);
        var task = FindTask(connection, tx, row.ReviewTaskId);
        var session = Scalar(connection, tx, "SELECT session_ref FROM agent_runtime_sessions WHERE agent_id=$agent AND runtime_id=$runtime",
            ("$agent", pair.ReviewerId), ("$runtime", pair.ReviewerRuntimeId)) as string;
        return run.Status == "timeout" && run.FinishedAt is not null && run.Output is null && run.Error is not null &&
            run.Id == pr.RunId && run.TaskId == row.ReviewTaskId && run.WorkItemId == row.WorkItemId &&
            run.AgentId == pair.ReviewerId && run.RuntimeId == pair.ReviewerRuntimeId &&
            run.Fence == 1 && run.Attempt == 1 &&
            Guid.TryParse(run.SessionRef, out _) && string.Equals(run.SessionRef, session, StringComparison.OrdinalIgnoreCase) &&
            work.Status == "blocked" && work.LeaseExpiresAt is null && work.Fence == run.Fence &&
            work.TaskId == run.TaskId && work.AssigneeId == run.AgentId &&
            task.Id == run.TaskId && task.AssigneeId == run.AgentId && task.Status == "in_progress";
    }

    internal string[] PendingEngineeringPrReviews()
    {
        RecoverExpiredWork();
        lock (_gate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction(deferred: true);
            if (!EngineeringPrReviewAutomationEnabled(connection, tx)) return [];
            var ids = new List<string>();
            using (var cmd = Command(connection, tx, """
                SELECT p.task_id FROM engineering_document_publications p
                LEFT JOIN engineering_pr_reviews r ON r.task_id=p.task_id
                JOIN tasks t ON t.id=p.task_id
                JOIN engineering_document_runs d ON d.task_id=p.task_id
                LEFT JOIN engineering_peer_assignments a ON a.task_id=p.task_id
                WHERE p.status='pr_created' AND d.status='applied' AND t.status='review'
                AND t.assignee_id=COALESCE(a.author_id,'victor') AND (r.task_id IS NULL OR r.status='verdict_ready')
                ORDER BY CASE WHEN r.status='verdict_ready' THEN 0 ELSE 1 END,p.rowid
                """))
            using (var reader = cmd.ExecuteReader()) while (reader.Read()) ids.Add(reader.GetString(0));
            ids.RemoveAll(id =>
            {
                var (task, fingerprint) = ReadEngineeringTask(connection, tx, id);
                var doc = RequireEngineeringDocument(connection, tx, id);
                var publication = FindEngineeringPublication(connection, tx, id);
                var review = FindEngineeringPrReview(connection, tx, id);
                var pair = EngineeringPair(connection, tx, id);
                return doc.View.ProposalSha256 is not string sha ||
                    publication?.CommitSha is not string commit || publication.PrNumber is not int number ||
                    !EngineeringReviewerBound(connection, tx, pair) ||
                    !PrReviewableDocument(connection, tx, doc, task, fingerprint, sha, publication, commit, number) ||
                    (review is not null && (!PrReviewMatchesPublication(connection, tx, review.Pr!) ||
                        !PrReviewRunConfirmed(connection, tx, review)));
            });
            tx.Commit();
            return ids.ToArray();
        }
    }

    // The remote reader supplies exact verified UTF-8 bytes before a native call
    // is reserved. Distinct head SHA and canonical PR identity are mandatory.
    internal EngineeringDocumentReviewStart StartEngineeringPrReview(string taskId, EngineeringProject project,
        string expectedSha256, string verifiedContent, string expectedCommit, int prNumber)
    {
        if (EngineeringDocumentHash(verifiedContent) != expectedSha256)
            throw Bad("Содержимое PR не соответствует SHA-256.");
        RecoverExpiredWork();
        return Write<EngineeringDocumentReviewStart>((connection, tx) =>
        {
            var publication = RequirePrReviewableDocument(connection, tx, taskId, project, expectedSha256, expectedCommit, prNumber);
            var pair = EngineeringPair(connection, tx, taskId);
            var document = RequireEngineeringDocument(connection, tx, taskId);
            if (verifiedContent != document.View.ProposalContent)
                throw Conflict("Проверенное содержимое PR не совпадает с предложением автора.");
            var existing = FindEngineeringPrReview(connection, tx, taskId);
            if (existing is not null)
            {
                RequirePrReviewIdentity(existing.Pr!, publication);
                return new(existing.View, null);
            }
            if (!EngineeringPrReviewAutomationEnabled(connection, tx))
                throw Conflict("Автоматическое PR-ревью не разрешено.");
            if (!EngineeringReviewerBound(connection, tx, pair))
                throw Conflict("Независимый закреплённый ревьюер недоступен.");
            if (Scalar(connection, tx, "SELECT id FROM work_items WHERE assignee_id=$agent AND status='running'",
                ("$agent", pair.ReviewerId)) is not null || IsTeamContextProtected(connection, tx, pair.ReviewerId) ||
                Scalar(connection, tx, "SELECT task_id FROM engineering_pr_reviews WHERE status IN ('running','posting') LIMIT 1") is not null)
                throw Conflict("Ревьюер уже выполняет другую работу или зарезервировано размещение комментария.");

            var claim = ClaimEngineeringReviewWork(connection, tx, taskId, verifiedContent, prReview: true);
            var run = claim.Run;
            Execute(connection, tx, """
                INSERT INTO engineering_pr_reviews(task_id,workspace_id,document_run_id,document_sha256,commit_sha,pr_number,pr_url,
                    review_task_id,work_item_id,run_id,status,created_at,updated_at)
                VALUES($task,$workspace,$documentRun,$sha,$commit,$number,$url,$reviewTask,$work,$run,'running',$now,$now)
                """, ("$task", taskId), ("$workspace", publication.WorkspaceId), ("$documentRun", publication.DocumentRunId),
                ("$sha", expectedSha256), ("$commit", expectedCommit), ("$number", prNumber), ("$url", publication.PrUrl),
                ("$reviewTask", run.TaskId), ("$work", run.WorkItemId), ("$run", run.Id), ("$now", run.CreatedAt));
            Event(connection, tx, "engineering.pr_review.running", run.AgentId, null, taskId,
                $"Закреплённый ревьюер проверяет опубликованный PR #{prNumber}, коммит {expectedCommit}. Ревью и комментарий ещё не подтверждены.", RuntimeBindings.Origin(run.RuntimeId));
            Event(connection, tx, "runtime.started", run.AgentId, null, taskId,
                $"{RuntimeBindings.Provider(run.RuntimeId)}: запуск {run.Id}, попытка 1.", RuntimeBindings.Origin(run.RuntimeId));
            return new(FindEngineeringPrReview(connection, tx, taskId)!.View, claim);
        });
    }

    // This explicit command is intentionally not used by the scheduler or
    // startup recovery. A replay/stale request can never return another claim.
    internal EngineeringDocumentReviewStart RetryEngineeringPrReview(string taskId, EngineeringProject project,
        string expectedSha256, string verifiedContent, string expectedCommit, int prNumber, string expectedPreviousRunId)
    {
        if (!IsLowerHex(expectedPreviousRunId, 32) || EngineeringDocumentHash(verifiedContent) != expectedSha256)
            throw Bad("Invalid previous run or verified PR document SHA-256.");
        RecoverExpiredWork();
        return Write<EngineeringDocumentReviewStart>((connection, tx) =>
        {
            var publication = RequirePrReviewableDocument(connection, tx, taskId, project, expectedSha256, expectedCommit, prNumber);
            var document = RequireEngineeringDocument(connection, tx, taskId);
            if (verifiedContent != document.View.ProposalContent) throw Conflict("Verified PR document changed.");
            var prior = FindEngineeringPrReview(connection, tx, taskId) ?? throw Conflict("No previous PR review.");
            RequirePrReviewIdentity(prior.Pr!, publication);
            if (prior.Pr!.RunId != expectedPreviousRunId || !PrReviewCanRetry(connection, tx, prior))
                throw Conflict("PR review is not eligible for an explicit timeout retry.");

            var claim = ClaimEngineeringReviewWork(connection, tx, taskId, verifiedContent, prReview: true);
            var run = claim.Run;
            // Snapshot and advance are committed atomically with the new hidden
            // task, lease and run. Never edit or relabel the failed attempt.
            Execute(connection, tx, """
                INSERT INTO engineering_pr_review_retries(task_id,workspace_id,document_run_id,document_sha256,commit_sha,pr_number,
                    prior_run_id,prior_work_item_id,prior_review_task_id,prior_status,prior_error,prior_created_at,prior_updated_at,
                    new_run_id,new_work_item_id,new_review_task_id,created_at)
                VALUES($task,$workspace,$documentRun,$sha,$commit,$number,$previous,$oldWork,$oldTask,$status,$error,$created,$updated,
                    $run,$work,$reviewTask,$now)
                """, ("$task", taskId), ("$workspace", prior.Pr.WorkspaceId), ("$documentRun", prior.Pr.DocumentRunId),
                ("$sha", prior.Pr.DocumentSha256), ("$commit", prior.Pr.CommitSha), ("$number", prior.Pr.PrNumber),
                ("$previous", expectedPreviousRunId), ("$oldWork", prior.WorkItemId), ("$oldTask", prior.ReviewTaskId),
                ("$status", prior.Pr.Status), ("$error", prior.Pr.Error), ("$created", prior.Pr.CreatedAt), ("$updated", prior.Pr.UpdatedAt),
                ("$run", run.Id), ("$work", run.WorkItemId), ("$reviewTask", run.TaskId), ("$now", run.CreatedAt));
            using var cmd = Command(connection, tx, """
                UPDATE engineering_pr_reviews SET run_id=$run,work_item_id=$work,review_task_id=$reviewTask,status='running',error=NULL,updated_at=$now
                WHERE task_id=$task AND status='blocked' AND run_id=$previous AND work_item_id=$oldWork AND review_task_id=$oldTask
                """, ("$task", taskId), ("$previous", expectedPreviousRunId), ("$oldWork", prior.WorkItemId),
                ("$oldTask", prior.ReviewTaskId), ("$run", run.Id), ("$work", run.WorkItemId), ("$reviewTask", run.TaskId), ("$now", run.CreatedAt));
            if (cmd.ExecuteNonQuery() != 1) throw Conflict("PR review retry identity changed.");
            Event(connection, tx, "engineering.pr_review.retry", run.AgentId, null, taskId,
                $"Explicit timeout retry for PR #{prNumber}, previous run {expectedPreviousRunId}, new run {run.Id}.", "manual");
            Event(connection, tx, "engineering.pr_review.running", run.AgentId, null, taskId,
                $"New explicit review lease for PR #{prNumber}, head {expectedCommit}.", RuntimeBindings.Origin(run.RuntimeId));
            Event(connection, tx, "runtime.started", run.AgentId, null, taskId,
                $"{RuntimeBindings.Provider(run.RuntimeId)}: {run.Id}, attempt 1 (explicit PR review retry).", RuntimeBindings.Origin(run.RuntimeId));
            return new(FindEngineeringPrReview(connection, tx, taskId)!.View, claim);
        });
    }

    internal EngineeringPrReviewView BlockPendingEngineeringPrReview(string taskId, EngineeringProject project,
        string expectedSha256, string expectedCommit, int prNumber, string error)
    {
        if (!ValidPublicationError(error)) throw Bad("Недопустимая диагностика PR-ревью.");
        return Write((connection, tx) =>
        {
            var publication = RequirePrReviewableDocument(connection, tx, taskId, project, expectedSha256, expectedCommit, prNumber);
            var existing = FindEngineeringPrReview(connection, tx, taskId);
            if (existing is not null)
            {
                RequirePrReviewIdentity(existing.Pr!, publication);
                if (existing.Pr!.Status != "verdict_ready") return existing.Pr;
                // A post-return remote revision check may fail; retain the local verdict
                // but never automatically submit it or claim a confirmed GitHub review.
                Execute(connection, tx, """
                    UPDATE engineering_pr_reviews SET status='blocked',error=$error,updated_at=$now
                    WHERE task_id=$task AND status='verdict_ready'
                    """, ("$error", error), ("$now", Now()), ("$task", taskId));
            }
            else
            {
                if (!EngineeringPrReviewAutomationEnabled(connection, tx))
                    throw Conflict("Автоматическое PR-ревью не разрешено.");
                Execute(connection, tx, """
                    INSERT INTO engineering_pr_reviews(task_id,workspace_id,document_run_id,document_sha256,commit_sha,pr_number,pr_url,
                        status,error,created_at,updated_at)
                    VALUES($task,$workspace,$documentRun,$sha,$commit,$number,$url,'blocked',$error,$now,$now)
                    """, ("$task", taskId), ("$workspace", publication.WorkspaceId), ("$documentRun", publication.DocumentRunId),
                    ("$sha", expectedSha256), ("$commit", expectedCommit), ("$number", prNumber), ("$url", publication.PrUrl),
                    ("$error", error), ("$now", Now()));
            }
            Event(connection, tx, "engineering.pr_review.blocked", EngineeringPair(connection, tx, taskId).ReviewerId, null, taskId, error, "manual");
            return FindEngineeringPrReview(connection, tx, taskId)!.Pr!;
        });
    }

    private static void SaveEngineeringPrReviewVerdict(SqliteConnection connection, SqliteTransaction tx,
        RuntimeRunView run, EngineeringPrReviewView pr, EngineeringReviewVerdict verdict, bool source = false)
    {
        // Model completion and its structured verdict are atomic. Publishing a
        // GitHub review is a separate durable operation, never done here.
        var table = source ? "engineering_code_reviews" : "engineering_pr_reviews";
        using var cmd = Command(connection, tx, $"""
            UPDATE {table} SET status='verdict_ready',decision=$decision,summary=$summary,findings_json=$findings,updated_at=$now
            WHERE run_id=$run AND task_id=$task AND commit_sha=$commit AND pr_number=$number AND status='running'
            """, ("$decision", verdict.Decision), ("$summary", verdict.Summary), ("$findings", verdict.FindingsJson),
            ("$now", Now()), ("$run", run.Id), ("$task", pr.TaskId), ("$commit", pr.CommitSha), ("$number", pr.PrNumber));
        if (cmd.ExecuteNonQuery() != 1) throw Conflict("Этап PR-ревью уже изменился.");
        Execute(connection, tx, "UPDATE tasks SET status='done',updated_at=$now WHERE id=$task",
            ("$now", Now()), ("$task", run.TaskId));
        Event(connection, tx, "engineering.pr_review.verdict_ready", run.AgentId, null, pr.TaskId,
            "Внутреннее заключение ревьюера сохранено. GitHub COMMENT ещё не подтверждён; исходная карточка остаётся в Review.", RuntimeBindings.Origin(run.RuntimeId));
    }

    private static EngineeringReviewRow RequirePrReviewRow(SqliteConnection connection, SqliteTransaction tx,
        string taskId, string expectedCommit, int prNumber)
    {
        if (!IsLowerHex(taskId, 32) || !IsLowerHex(expectedCommit, 40) || prNumber <= 0)
            throw Bad("Недопустимая версия PR-ревью.");
        var row = FindEngineeringPrReview(connection, tx, taskId) ?? throw Conflict("PR-ревью не зарезервировано.");
        if (row.Pr!.CommitSha != expectedCommit || row.Pr.PrNumber != prNumber)
            throw Conflict("Этап PR-ревью относится к другой ревизии.");
        return row;
    }

    private static bool PrReviewStillEligible(SqliteConnection connection, SqliteTransaction tx, EngineeringReviewRow row)
    {
        var pr = row.Pr!;
        var (task, fingerprint) = ReadEngineeringTask(connection, tx, pr.TaskId);
        var doc = RequireEngineeringDocument(connection, tx, pr.TaskId);
        return PrReviewMatchesPublication(connection, tx, pr) &&
            PrReviewableDocument(connection, tx, doc, task, fingerprint, pr.DocumentSha256,
                FindEngineeringPublication(connection, tx, pr.TaskId), pr.CommitSha, pr.PrNumber) &&
            PrReviewRunConfirmed(connection, tx, row);
    }

    internal EngineeringPrReviewView ReserveEngineeringPrReviewComment(string taskId, string expectedCommit, int prNumber)
    {
        return Write((connection, tx) =>
        {
            var row = RequirePrReviewRow(connection, tx, taskId, expectedCommit, prNumber);
            if (!EngineeringPrReviewAutomationEnabled(connection, tx) || row.Pr!.Status != "verdict_ready" ||
                !PrReviewStillEligible(connection, tx, row) ||
                Scalar(connection, tx, "SELECT task_id FROM engineering_pr_reviews WHERE status IN ('running','posting') LIMIT 1") is not null)
                throw Conflict("Публикация комментария уже зарезервирована, не разрешена или заключение изменилось.");
            using var cmd = Command(connection, tx, """
                UPDATE engineering_pr_reviews SET status='posting',updated_at=$now
                WHERE task_id=$task AND commit_sha=$commit AND pr_number=$number AND status='verdict_ready'
                """, ("$now", Now()), ("$task", taskId), ("$commit", expectedCommit), ("$number", prNumber));
            if (cmd.ExecuteNonQuery() != 1) throw Conflict("Публикация комментария уже зарезервирована.");
            Event(connection, tx, "engineering.pr_review.posting", row.Pr.ReviewerId, null, taskId,
                "Зарезервирована публикация одного GitHub COMMENT. Подтверждение ещё не получено; автоматический повтор запрещён.", "manual");
            return FindEngineeringPrReview(connection, tx, taskId)!.Pr!;
        });
    }

    internal EngineeringPrReviewView FinishEngineeringPrReviewComment(string taskId, string expectedCommit, int prNumber,
        long? reviewId, string? reviewUrl, string? error)
    {
        if (prNumber <= 0 || ((reviewId is null) != (reviewUrl is null)) ||
            (error is not null ? reviewId is not null || !ValidPublicationError(error) :
                reviewId is not (> 0 and <= MaxReviewId) ||
                reviewUrl != EngineeringPublicationPrPrefix + prNumber.ToString(CultureInfo.InvariantCulture) +
                    "#pullrequestreview-" + reviewId.Value.ToString(CultureInfo.InvariantCulture)))
            throw Bad("Недопустимое подтверждение GitHub COMMENT или диагностика.");

        return Write((connection, tx) =>
        {
            var row = RequirePrReviewRow(connection, tx, taskId, expectedCommit, prNumber);
            var pair = EngineeringPair(connection, tx, taskId);
            if (row.Pr!.Status != "posting") throw Conflict("Публикация комментария не ожидает подтверждения.");
            if (error is null && !PrReviewStillEligible(connection, tx, row))
                throw Conflict("Не удалось подтвердить исходную версию PR-ревью.");
            var status = error is null ? "commented" : "blocked";
            using var cmd = Command(connection, tx, """
                UPDATE engineering_pr_reviews SET status=$status,review_id=$review,review_url=$url,error=$error,updated_at=$now
                WHERE task_id=$task AND commit_sha=$commit AND pr_number=$number AND status='posting'
                """, ("$status", status), ("$review", reviewId), ("$url", reviewUrl), ("$error", error),
                ("$now", Now()), ("$task", taskId), ("$commit", expectedCommit), ("$number", prNumber));
            if (cmd.ExecuteNonQuery() != 1) throw Conflict("Этап PR-ревью уже изменился.");
            if (error is null)
            {
                var pr = row.Pr;
                var decision = pr.Decision == "approve" ? "Внутреннее заключение: замечаний нет."
                    : "Внутреннее заключение: требуются доработки.";
                // GitHub COMMENT is not an official approval. The published URL comes
                // first; only after this transaction confirms it does the pinned author get findings.
                var text = $"{decision} Комментарий ревьюера в GitHub: {reviewUrl}\n" +
                    pr.Summary + (pr.Findings.Length == 0 ? "" : "\n- " + string.Join("\n- ", pr.Findings)) +
                    "\nКомментарий не является официальным GitHub approval; исходная задача остаётся в Review.";
                InsertMessage(connection, tx, pair.ReviewerId, pair.AuthorId,
                    Bound(text, 4000), taskId, pr.Decision == "changes_requested" ? "review.changes_requested" : "review.commented", RuntimeBindings.Origin(pair.ReviewerRuntimeId));
                Event(connection, tx, "engineering.pr_review.commented", pair.ReviewerId,
                    pair.AuthorId, taskId, "GitHub COMMENT подтверждён: " + reviewUrl +
                    ". Независимое официальное одобрение и окончательная приёмка не выполнялись.", "manual");
            }
            else
                Event(connection, tx, "engineering.pr_review.blocked", pair.ReviewerId, null, taskId, error, "manual");
            return FindEngineeringPrReview(connection, tx, taskId)!.Pr!;
        });
    }

    private static void BlockEngineeringPrReviewForWork(SqliteConnection connection, SqliteTransaction tx,
        EngineeringPrReviewView pr, string error)
    {
        error = Bound(error, 500);
        if (!ValidPublicationError(error)) error = EngineeringReviewInterrupted;
        Execute(connection, tx, """
            UPDATE engineering_pr_reviews SET status='blocked',error=$error,updated_at=$now WHERE task_id=$task AND status='running'
            """, ("$error", error), ("$now", Now()), ("$task", pr.TaskId));
        Event(connection, tx, "engineering.pr_review.blocked", pr.ReviewerId, null, pr.TaskId, error, "manual");
    }

    private static void RecoverEngineeringPrReviews(SqliteConnection connection, SqliteTransaction tx)
    {
        // Running work recovery has normally already blocked the associated row.
        // A defensive pass also handles any interrupted posting reservation;
        // verified verdict_ready has not begun a remote mutation and is reusable.
        var pending = new List<(string TaskId, string Status)>();
        using (var cmd = Command(connection, tx, "SELECT task_id,status FROM engineering_pr_reviews WHERE status IN ('running','posting')"))
        using (var reader = cmd.ExecuteReader()) while (reader.Read()) pending.Add((reader.GetString(0), reader.GetString(1)));
        foreach (var item in pending)
        {
            var error = item.Status == "running" ? EngineeringReviewInterrupted :
                "Публикация GitHub COMMENT прервана; результат не подтверждён. Автоматического повтора нет.";
            Execute(connection, tx, """
                UPDATE engineering_pr_reviews SET status='blocked',error=$error,updated_at=$now
                WHERE task_id=$task AND status=$status
                """, ("$error", error), ("$now", Now()), ("$task", item.TaskId), ("$status", item.Status));
            Event(connection, tx, "engineering.pr_review.blocked", EngineeringPair(connection, tx, item.TaskId).ReviewerId, null, item.TaskId, error, "manual");
        }
    }
}
