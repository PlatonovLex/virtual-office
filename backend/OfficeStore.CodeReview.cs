using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace VirtualOffice.Api;

public sealed partial class OfficeStore
{
    private static EngineeringReviewRow? FindCodeReview(SqliteConnection db, SqliteTransaction tx, string id, int? number = null)
    {
        var pair = EngineeringPair(db, tx, id);
        using var cmd = Command(db, tx, """
            SELECT workspace_id,code_run_id,proposal_sha256,commit_sha,pr_number,status,run_id,decision,summary,
                findings_json,error,review_id,created_at,updated_at,review_task_id,work_item_id
            FROM engineering_code_reviews WHERE task_id=$id AND ($n IS NULL OR round_number=$n)
            ORDER BY round_number DESC LIMIT 1
            """, ("$id", id), ("$n", number));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var url = CodePrUrl(r.GetInt32(4));
        long? reviewId = r.IsDBNull(11) ? null : r.GetInt64(11);
        var pr = new EngineeringPrReviewView(id, r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
            r.GetInt32(4), url, r.GetString(5), NullableString(r, 6), NullableString(r, 7), NullableString(r, 8),
            r.IsDBNull(9) ? [] : JsonSerializer.Deserialize<string[]>(r.GetString(9)) ?? [], NullableString(r, 10),
            reviewId, reviewId is null ? null : url + "#pullrequestreview-" + reviewId.Value.ToString(CultureInfo.InvariantCulture),
            r.GetString(12), r.GetString(13), AuthorId: pair.AuthorId, ReviewerId: pair.ReviewerId);
        if(number is null or 0 && Scalar(db,tx,
            "SELECT run_id FROM backlog_review_retries WHERE task_id=$id AND commit_sha=$sha",
            ("$id",id),("$sha",pr.CommitSha)) is string previous)
            pr=pr with {PreviousRunId=previous,RetryCount=1};
        return new(new(id, pr.WorkspaceId, pr.DocumentRunId, pr.DocumentSha256, pr.RunId, pr.Status, pr.Decision,
            pr.Summary, pr.Findings, pr.Error, pr.CreatedAt, pr.UpdatedAt), NullableString(r, 14), NullableString(r, 15), pr, true);
    }

    // A document and a code review share the verdict contract, never the source of proof.
    private static bool MatchesCodeReview(SqliteConnection db, SqliteTransaction tx, EngineeringPrReviewView pr)
    {
        var row = RequireEngineeringCode(db, tx, pr.TaskId);
        var code = row.View;
        var (task, fingerprint) = ReadEngineeringTask(db, tx, pr.TaskId);
        var pub = code.Publication;
        if (task.TaskStatus != "review" || task.WorkspaceState != "ready" || task.Error is not null ||
            task.ProjectId != "virtual-office" || task.AssigneeId != pr.AuthorId || task.WorkspaceAssigneeId != pr.AuthorId ||
            task.Branch != "vo/task-" + pr.TaskId || task.Branch != row.Branch || task.BaseCommit != row.BaseCommit ||
            row.ProjectFingerprint != fingerprint || task.BaseCommit == pr.CommitSha ||
            task.WorkspaceId != pr.WorkspaceId || code.WorkspaceId != pr.WorkspaceId ||
            code.Status != "applied" || code.AppliedAt is null || code.ProposalSha256 != pr.DocumentSha256 ||
            code.RunId != pr.DocumentRunId || code.AuthorId != pr.AuthorId || code.ReviewerId != pr.ReviewerId ||
            pr.AuthorId == pr.ReviewerId || !EngineeringPairReady(db, tx, EngineeringPair(db, tx, pr.TaskId)) ||
            pub is not { Status: "published", Error: null } || pub.CommitSha != pr.CommitSha ||
            pub.PullRequestNumber != pr.PrNumber || pub.PullRequestUrl != pr.PrUrl) return false;
        CheckCodeProvenance(db, tx, row);
        return true;
    }

    private static EngineeringCodeView EnqueueCodeReview(SqliteConnection db, SqliteTransaction tx,
        EngineeringProject project, string id, string workspaceId, string runId, string digest, string commit, int prNumber, bool automatic = false)
    {
        var code = RequireEngineeringCode(db, tx, id).View;
        var (task, fingerprint) = ReadEngineeringTask(db, tx, id);
        if (!EngineeringDocumentProjectMatches(project, task, fingerprint) || project.RemoteUrl != EngineeringPublicationRepository ||
            project.BaseBranch != "main" || code.Publication is not { Status: "published" } pub ||
            code.RunId != runId || code.WorkspaceId != workspaceId || code.ProposalSha256 != digest ||
            !IsLowerHex(commit, 40) || pub.CommitSha != commit || prNumber < 1 || pub.PullRequestNumber != prNumber)
            throw Conflict("Публикация, назначение или ревизия изменились. Обновите карточку.");
        if (code.Review is not null) return code;
        if (task.TaskStatus != "review") throw Conflict("Задача не ожидает ревью.");
        Execute(db, tx, """
            INSERT INTO engineering_code_reviews(task_id,workspace_id,code_run_id,proposal_sha256,commit_sha,pr_number,status,created_at,updated_at,auto_correct)
            VALUES($id,$workspace,$run,$digest,$commit,$pr,'queued',$now,$now,$auto)
            """, ("$id", id), ("$workspace", workspaceId), ("$run", runId), ("$digest", digest), ("$commit", commit),
            ("$pr", prNumber), ("$now", Now()), ("$auto", automatic ? 1 : 0));
        var pr = FindCodeReview(db, tx, id)!.Pr!;
        if (!MatchesCodeReview(db, tx, pr)) throw Conflict("Не подтверждена исходная публикация.");
        InsertMessage(db, tx, code.AuthorId, code.ReviewerId,
            $"Прошу проверить изменения в PR #{prNumber} на коммите {commit}. {pr.PrUrl}", id, "review.requested", "manual");
        Event(db, tx, "engineering.code.review_queued", code.AuthorId, code.ReviewerId, id,
            $"PR #{prNumber} передан на независимое ревью. Разрешён один запрос к закреплённому AI.", "manual");
        return code with { Review = pr, CorrectionEnabled = automatic };
    }

    internal EngineeringCodeView QueueReviewCycle(EngineeringProject project, string id, string workspaceId,
        string runId, string digest, string commit, int prNumber) =>
        Write((db, tx) => EnqueueCodeReview(db, tx, project, id, workspaceId, runId, digest, commit, prNumber, true));

    internal EngineeringCodeView QueueCodeReview(EngineeringProject project, string id, string workspaceId,
        string runId, string digest, string commit, int prNumber) =>
        Write((db, tx) => EnqueueCodeReview(db, tx, project, id, workspaceId, runId, digest, commit, prNumber));

    internal string? PendingCodeReview()
    {
        lock (_gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: true);
            return Scalar(db, tx, """
                SELECT task_id FROM engineering_code_reviews WHERE status IN ('queued','verdict_ready')
                ORDER BY (status='verdict_ready') DESC,rowid LIMIT 1
                """) as string;
        }
    }

    private static EngineeringReviewRow CheckCodeReview(SqliteConnection db, SqliteTransaction tx,
        EngineeringProject project, EngineeringPrReviewView expected)
    {
        var row = FindCodeReview(db, tx, expected.TaskId);
        var (task, fingerprint) = ReadEngineeringTask(db, tx, expected.TaskId);
        if (row?.Pr is not { } pr || !EngineeringDocumentProjectMatches(project, task, fingerprint) ||
            project.RemoteUrl != EngineeringPublicationRepository || project.BaseBranch != "main" ||
            pr.Status != expected.Status || pr.CommitSha != expected.CommitSha || pr.PrNumber != expected.PrNumber ||
            pr.RunId != expected.RunId || pr.DocumentRunId != expected.DocumentRunId || pr.WorkspaceId != expected.WorkspaceId ||
            pr.DocumentSha256 != expected.DocumentSha256 || !MatchesCodeReview(db, tx, pr))
            throw Conflict("Данные ревью изменились.");
        return row;
    }

    internal ClaimedRun? ClaimCodeReview(EngineeringProject project, EngineeringPrReviewView expected, string verifiedDiff) =>
        Write<ClaimedRun?>((db, tx) =>
        {
            if (expected.Status != "queued") throw Conflict("Ревью уже началось.");
            var id = expected.TaskId;
            var pr = CheckCodeReview(db, tx, project, expected).Pr!;
            if (IsTeamContextProtected(db, tx, pr.ReviewerId) ||
                Scalar(db, tx, "SELECT id FROM work_items WHERE assignee_id=$agent AND status='running'", ("$agent", pr.ReviewerId)) is not null)
                return null;
            var code = RequireEngineeringCode(db, tx, id).View;
            var context = CodeReviewProtocol.BuildContext(code, verifiedDiff);
            var claim = ClaimEngineeringReviewWork(db, tx, id, context, prReview: true);
            var run = claim.Run;
            Execute(db, tx, """
                UPDATE engineering_code_reviews SET status='running',review_task_id=$review,work_item_id=$work,run_id=$run,updated_at=$now
                WHERE task_id=$id AND status='queued'
                """, ("$review", run.TaskId), ("$work", run.WorkItemId), ("$run", run.Id), ("$now", run.CreatedAt), ("$id", id));
            Event(db, tx, "engineering.code.review_running", pr.ReviewerId, null, id,
                $"Проверяется diff PR #{pr.PrNumber} на коммите {pr.CommitSha}.", RuntimeBindings.Origin(run.RuntimeId));
            var previous = code.Rounds?.LastOrDefault()?.PriorReview;
            var identity = new EngineeringPrReviewIdentity(pr.PrNumber, pr.CommitSha, ReadEngineeringTask(db, tx, id).Task.BaseCommit!,
                previous?.CommitSha, previous?.Findings, AuthorId: pr.AuthorId, IsCodeReview: true);
            return claim with { Request = claim.Request with { EngineeringPrReview = identity } };
        });

    internal EngineeringPrReviewView ReserveCodeComment(EngineeringProject project, EngineeringPrReviewView expected, string body) =>
        Write((db, tx) =>
        {
            var row = CheckCodeReview(db, tx, project, expected);
            var pr = row.Pr!;
            if (pr.Status != "verdict_ready" || !PrReviewRunConfirmed(db, tx, row) ||
                string.IsNullOrWhiteSpace(body) || EngineeringPrReviewComment.Build(pr) != body)
                throw Conflict("Заключение не подтверждено.");
            Execute(db, tx, "UPDATE engineering_code_reviews SET status='posting',updated_at=$now WHERE task_id=$id AND status='verdict_ready'",
                ("$now", Now()), ("$id", pr.TaskId));
            Event(db, tx, "engineering.code.review_posting", pr.ReviewerId, null, pr.TaskId,
                $"Заключение готово. Ожидается подтверждение комментария к PR #{pr.PrNumber}.", "manual");
            return pr with { Status = "posting" };
        });

    internal EngineeringPrReviewView ConfirmCodeComment(EngineeringProject project, EngineeringPrReviewView expected,
        EngineeringPrReviewCommentResult result) => Write((db, tx) =>
    {
        var row = CheckCodeReview(db, tx, project, expected);
        var pr = row.Pr!;
        if (pr.Status != "posting" || !PrReviewRunConfirmed(db, tx, row) || !result.Success ||
            result.ReviewId is not (> 0 and <= MaxReviewId) || result.Error is not null ||
            result.ReviewUrl != pr.PrUrl + "#pullrequestreview-" + result.ReviewId.Value.ToString(CultureInfo.InvariantCulture))
            throw Conflict("GitHub не подтвердил комментарий к этой ревизии.");
        Execute(db, tx, """
            UPDATE engineering_code_reviews SET status='commented',review_id=$review,updated_at=$now WHERE task_id=$id AND status='posting'
            """, ("$review", result.ReviewId), ("$now", Now()), ("$id", pr.TaskId));
        var changes = pr.Decision == "changes_requested";
        var origin = RuntimeBindings.Origin(EngineeringPair(db, tx, pr.TaskId).ReviewerRuntimeId);
        var handoff = changes ? "Прошу доработать изменения." : "Замечаний к этой ревизии нет. Нужна проверка QA.";
        var text = $"{handoff} PR #{pr.PrNumber} · {result.ReviewUrl}\n{pr.Summary}" +
            (changes ? "\n- " + string.Join("\n- ", pr.Findings) : "");
        InsertMessage(db, tx, pr.ReviewerId, pr.AuthorId, Bound(text, 4000), pr.TaskId,
            changes ? "review.changes_requested" : "review.commented", origin);
        if (changes) _ = UpdateStatus(db, tx, pr.TaskId, "in_progress", pr.ReviewerId, origin);
        Event(db, tx, "engineering.code.review_commented", pr.ReviewerId, pr.AuthorId, pr.TaskId,
            $"{handoff} Комментарий подтверждён в GitHub. {result.ReviewUrl}", origin);
        var confirmed = FindCodeReview(db, tx, pr.TaskId)!.Pr!;
        RouteCodeReview(db, tx, confirmed);
        return confirmed;
    });

    private static void StopCodeReview(SqliteConnection db, SqliteTransaction tx, EngineeringPrReviewView pr, string reason)
    {
        using var cmd = Command(db, tx, """
            UPDATE engineering_code_reviews SET status='blocked',error=$reason,updated_at=$now
            WHERE task_id=$id AND status=$status AND status IN ('queued','running','verdict_ready','posting')
                AND commit_sha=$commit AND run_id IS $run
            """, ("$reason", Bound(reason, 500)), ("$now", Now()), ("$id", pr.TaskId), ("$status", pr.Status),
            ("$commit", pr.CommitSha), ("$run", pr.RunId));
        if (cmd.ExecuteNonQuery() == 1)
        {
            StopCodeRound(db, tx, pr.TaskId, reason);
            Event(db, tx, "engineering.code.review_blocked", pr.ReviewerId, null, pr.TaskId, Bound(reason, 500), "manual");
        }
    }

    internal void BlockCodeReview(EngineeringPrReviewView expected, string reason) =>
        Write((db, tx) => { StopCodeReview(db, tx, expected, reason); return true; });

    private static void RecoverCodeReviews(SqliteConnection db, SqliteTransaction tx)
    {
        var ids = new List<string>();
        using (var cmd = Command(db, tx, "SELECT task_id FROM engineering_code_reviews WHERE status IN ('running','posting')"))
        using (var r = cmd.ExecuteReader()) while (r.Read()) ids.Add(r.GetString(0));
        foreach (var id in ids)
        {
            var pr = FindCodeReview(db, tx, id)!.Pr!;
            StopCodeReview(db, tx, pr, pr.Status == "posting"
                ? "Публикация комментария прервана. Проверьте GitHub. Повтор отключён." : EngineeringReviewInterrupted);
        }
    }
}
