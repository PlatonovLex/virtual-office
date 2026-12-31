using Microsoft.Data.Sqlite;

namespace VirtualOffice.Api;

public sealed record CodeMergeView(string Status, string? MergeSha, string? Reason, string UpdatedAt);

public sealed partial class OfficeStore
{
    // A timeout without a proposal can be handed to the other developer.
    // Bind the successor only after the reciprocal review of the same scope.
    internal void LinkReviewedHandoff(EngineeringProject project,string originalId,string failedRunId,
        string successorId,string sha) => Write((db,tx) =>
    {
        var original=RequireCodeIdentity(db,tx,project,originalId,
            ReadEngineeringTask(db,tx,originalId).Task.WorkspaceId!,failedRunId);
        var next=RequireEngineeringCode(db,tx,successorId);
        var first=original.View;
        var pr=next.View.Review;
        if (first is not {Status:"blocked",Changes:null,AppliedAt:null,Publication:null} ||
            FindRun(db,tx,failedRunId) is not {Status:"timeout",Output:null} ||
            original.BaseCommit!=next.BaseCommit || original.ProjectFingerprint!=next.ProjectFingerprint ||
            !first.Baselines.SequenceEqual(next.View.Baselines) || next.View.Changes?.Length!=first.Baselines.Length ||
            first.AuthorId!=next.View.ReviewerId || first.ReviewerId!=next.View.AuthorId ||
            pr is not {Status:"commented",Decision:"approve",ReviewId:>0} || pr.CommitSha!=sha ||
            !FindTask(db,tx,successorId).Description.StartsWith($"Реализация по карточке {originalId}.",StringComparison.Ordinal) ||
            !ReadCodeQa(db,tx,successorId).Any(q=>q.CommitSha==sha && q.ChangedHead is null && q.Merge is null) ||
            Scalar(db,tx,"SELECT 1 FROM engineering_code_handoffs WHERE original_id=$id OR successor_id=$next",
                ("$id",originalId),("$next",successorId)) is not null)
            throw Conflict("Нет подтверждённой передачи этой ревизии.");
        CheckCodeReview(db,tx,project,pr);
        Execute(db,tx,"""
            INSERT INTO engineering_code_handoffs(original_id,successor_id,commit_sha,created_at)
            VALUES($original,$next,$sha,$now)
            """,("$original",originalId),("$next",successorId),("$sha",sha),("$now",Now()));
        UpdateStatus(db,tx,originalId,"review",null,"manual");
        Event(db,tx,"engineering.code.handoff",null,"sam",originalId,
            $"Реализация после тайм-аута передана в {successorId}. PR #{pr.PrNumber} · {sha}.","manual");
        return true;
    });

    private static CodeMergeView? ReadMerge(SqliteConnection db, SqliteTransaction tx, string card)
    {
        using var cmd = Command(db,tx,"""
            SELECT status,merge_sha,reason,updated_at FROM engineering_code_merges WHERE qa_card_id=$card
            """,("$card",card));
        using var r = cmd.ExecuteReader();
        return r.Read() ? new(r.GetString(0),NullableString(r,1),NullableString(r,2),r.GetString(3)) : null;
    }

    internal CodeQaView[] PendingMerges()
    {
        lock (_gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction(deferred:true);
            return ReadCodeQa(db,tx).Where(q => q is { ChangedHead:null, Merge.Status: not null and not "merged" }).ToArray();
        }
    }

    private static bool CanCompleteMerge(SqliteConnection db, SqliteTransaction tx, EngineeringProject project, CodeQaView expected)
    {
        var q = ReadCodeQa(db,tx,expected.TaskId).SingleOrDefault(x=>x.CardId==expected.CardId);
        if (q is not { Merge: not null, Acceptance: [{Status:"approve"},{Status:"approve"},{Status:"ready"}] } ||
            q.Merge.Status=="merged" || q.CommitSha!=expected.CommitSha || q.PrNumber!=expected.PrNumber ||
            !CurrentQa(db,tx,q) || FindTask(db,tx,q.CardId) is not { AssigneeId:"luis", Status:"review" }) return false;
        CheckCodeReview(db,tx,project,FindCodeReview(db,tx,q.TaskId)!.Pr!);
        foreach (var step in q.Acceptance)
        {
            var (id,_,runtime) = AcceptanceRequest.Identity(step.Stage);
            if (Scalar(db,tx,"""
                SELECT 1 FROM engineering_code_acceptance a JOIN agent_runs r ON r.id=a.run_id
                WHERE a.qa_card_id=$card AND a.stage=$stage AND a.card_id=r.task_id AND a.work_item_id=r.work_item_id
                AND r.agent_id=$employee AND r.runtime_id=$runtime AND r.status='succeeded'
                """,("$card",q.CardId),("$stage",step.Stage),("$employee",id),("$runtime",runtime)) is null) return false;
        }
        return true;
    }

    // Commit the reservation before touching GitHub. Any crash or ambiguous transport
    // result leaves only GET reconciliation available, never a second PUT.
    internal bool ReserveMerge(EngineeringProject project, CodeQaView q) => Write((db,tx) =>
    {
        if (q.Merge?.Status!="pending" || ReadMerge(db,tx,q.CardId)?.Status!="pending" ||
            !CanCompleteMerge(db,tx,project,q)) return false;
        Execute(db,tx,"""
            UPDATE engineering_code_merges SET status='submitted',reason=NULL,updated_at=$now
            WHERE qa_card_id=$card AND status='pending'
            """,("$now",Now()),("$card",q.CardId));
        Event(db,tx,"engineering.code.merge_reserved","sam","steve",q.TaskId,
            $"Проверки пройдены. Слияние PR #{q.PrNumber} · {q.CommitSha} зарезервировано.","manual");
        return true;
    });

    internal bool WaitMerge(CodeQaView q, string reason) => Write((db,tx) =>
    {
        var current = ReadMerge(db,tx,q.CardId);
        if (current is null || current.Status=="merged" || current.Reason==reason) return false;
        Execute(db,tx,"""
            UPDATE engineering_code_merges SET reason=$reason,updated_at=$now WHERE qa_card_id=$card
            """,("$reason",reason),("$now",Now()),("$card",q.CardId));
        InsertMessage(db,tx,"sam","steve",$"PR #{q.PrNumber} · {reason}",q.TaskId,"engineering.code.merge_waiting","manual");
        return true;
    });

    internal bool ConfirmMerge(EngineeringProject project, CodeQaView q, string sha) => Write((db,tx) =>
    {
        if (!IsLowerHex(sha,40) || !CanCompleteMerge(db,tx,project,q) ||
            sha==ReadEngineeringTask(db,tx,q.TaskId).Task.BaseCommit) return false;
        Execute(db,tx,"""
            UPDATE engineering_code_merges SET status='merged',merge_sha=$sha,reason=NULL,updated_at=$now
            WHERE qa_card_id=$card AND status<>'merged'
            """,("$sha",sha),("$now",Now()),("$card",q.CardId));
        var title = FindTask(db,tx,q.TaskId).Title;
        UpdateStatus(db,tx,q.TaskId,"done","sam","manual");
        UpdateStatus(db,tx,q.CardId,"done","sam","manual");
        if (Scalar(db,tx,"SELECT original_id FROM engineering_code_handoffs WHERE successor_id=$id AND commit_sha=$sha",
            ("$id",q.TaskId),("$sha",q.CommitSha)) is string original)
        {
            UpdateStatus(db,tx,original,"done","sam","manual");
            Event(db,tx,"engineering.code.handoff_merged","sam","kitty",original,
                $"Связанная реализация {q.TaskId} завершена в PR #{q.PrNumber} · {sha}.","manual");
        }
        var text = $"GitHub подтвердил слияние PR #{q.PrNumber} в main · {sha}. {title}. Задача и QA завершены.";
        InsertMessage(db,tx,"sam","kitty",text,q.TaskId,"engineering.code.merged","manual");
        AppendContextEntry(db,tx,"kitty","checkpoint",text,q.TaskId,"manual",null);
        return true;
    });
}
