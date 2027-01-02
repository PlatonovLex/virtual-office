using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace VirtualOffice.Api;

internal sealed record PrRecovery(string TaskId,string Ticket,string Workspace,string Run,string Digest,string Sha);

public sealed partial class OfficeStore
{
    internal static bool UnconfirmedPull(BacklogCycle cycle) =>
        cycle is {Automatic:true,Phase:"blocked",Series:not null,ParentId:not null,ParentSnapshot:not null,
            TaskId:not null,BaseSha:not null,PrNumber:null,MergeSha:null,Repair:null} &&
        cycle.Note.EndsWith(" github_pull_request_creation_unconfirmed",StringComparison.Ordinal);

    private static PrRecovery? CheckPrRecovery(SqliteConnection db,SqliteTransaction tx,EngineeringProject project,
        BacklogCycle state,bool reserved)
    {
        if(!UnconfirmedPull(state) || !ReadPickup(db,tx).Enabled || project.Id!="virtual-office" ||
           project.RemoteUrl!=EngineeringPublicationRepository || project.BaseBranch!="main" ||
           Scalar(db,tx,"SELECT value FROM settings WHERE key='stop_queue'") as string==state.Series ||
           Scalar(db,tx,"SELECT 1 FROM backlog_cycles WHERE active=1")!=null ||
           Scalar(db,tx,"SELECT snapshot FROM backlog_cycles ORDER BY rowid DESC LIMIT 1") is not string json ||
           JsonSerializer.Deserialize<BacklogCycle>(json)!=state || CycleCandidates(db,tx,state).Length!=1 ||
           !Enumerable.Range(1,3).All(i=>BoundForAcceptance(db,tx,i)) || !LuisBound(db,tx) || !AnalystBound(db,tx))
            return null;
        var id=state.TaskId!;
        if(Scalar(db,tx,"""
            SELECT t.id FROM tasks t WHERE t.assignee_id='steve' AND t.status='backlog' AND t.title=$title AND t.description=$body
              AND NOT EXISTS(SELECT 1 FROM work_items w WHERE w.task_id=t.id)
              AND NOT EXISTS(SELECT 1 FROM engineering_tasks e WHERE e.task_id=t.id)
              AND EXISTS(SELECT 1 FROM events e WHERE e.task_id=t.id AND e.type='task.assigned'
                 AND e.from_agent_id='sam' AND e.to_agent_id='steve')
            """,("$title","Разобрать блокировку цикла "+state.Id[..8]),
            ("$body",$"Цикл {state.Id} · задача {id}\n{state.Note}")) is not string ticket) return null;
        var code=RequireEngineeringCode(db,tx,id).View;
        if(code.ClientId!=id || code.Status!="applied" || !state.Matches(code.Baselines) ||
           code.Changes?.Length!=code.Baselines.Length || code.ProposalSha256 is not string digest ||
           code.Publication is not {Status:"blocked",CommitSha:string sha,PullRequestNumber:null} pub ||
           pub.Error!=state.Note || code.Review!=null || code.Qa is {Length:>0} || code.Rounds is {Length:>0}) return null;
        var row=RequireCodeIdentity(db,tx,project,id,code.WorkspaceId,code.RunId);
        if(row.BaseCommit!=state.BaseSha || row.Branch!="vo/task-"+id || sha==row.BaseCommit) return null;
        CheckCodeProvenance(db,tx,row);
        if(reserved ? Scalar(db,tx,"""
            SELECT 1 FROM backlog_pr_receipts WHERE task_id=$task AND ticket=$ticket AND cycle_id=$cycle
                AND commit_sha=$sha AND pr_number IS NULL
            """,("$task",id),("$ticket",ticket),("$cycle",state.Id),("$sha",sha)) is null :
            Scalar(db,tx,"SELECT 1 FROM backlog_pr_receipts WHERE task_id=$task",("$task",id))!=null) return null;
        return new(id,ticket,code.WorkspaceId,code.RunId,digest,sha);
    }

    internal PrRecovery? PendingPrRecovery(EngineeringProject project,BacklogCycle state) =>
        Write((db,tx)=>CheckPrRecovery(db,tx,project,state,false));

    internal bool ReservePrRecovery(EngineeringProject project,BacklogCycle state,PrRecovery expected) => Write((db,tx)=>
    {
        if(CheckPrRecovery(db,tx,project,state,false)!=expected ||
           Scalar(db,tx,"SELECT 1 FROM agent_runs WHERE status='running'")!=null) return false;
        Execute(db,tx,"""
            INSERT INTO backlog_pr_receipts(task_id,cycle_id,ticket,commit_sha,created_at)
            VALUES($task,$cycle,$ticket,$sha,$now)
            """,("$task",expected.TaskId),("$cycle",state.Id),("$ticket",expected.Ticket),("$sha",expected.Sha),("$now",Now()));
        Event(db,tx,"backlog.pr_check","steve",null,expected.Ticket,
            $"Проверены база и ветка задачи. Сверяем PR для {expected.Sha} без повторного push.","manual");
        return true;
    });

    internal bool ConfirmPrRecovery(EngineeringProject project,BacklogCycle state,PrRecovery expected,
        EngineeringPullRequestResult result) => Write((db,tx)=>
    {
        if(!result.Success || result.Number is not int number || number<=0 || result.Url!=CodePrUrl(number) ||
           CheckPrRecovery(db,tx,project,state,true)!=expected) return false;
        var id=expected.TaskId;
        Execute(db,tx,"UPDATE backlog_pr_receipts SET pr_number=$pr WHERE task_id=$task AND pr_number IS NULL",
            ("$pr",number),("$task",id));
        Execute(db,tx,"UPDATE backlog_cycles SET active=1 WHERE id=$id AND active=0",("$id",state.Id));
        UpdateStatus(db,tx,id,"review",null,"manual");
        var code=EnqueueCodeReview(db,tx,project,id,expected.Workspace,expected.Run,expected.Digest,expected.Sha,number,true);
        foreach(var phase in new[]{"in_progress","review","done"}) UpdateStatus(db,tx,expected.Ticket,phase,"steve","manual");
        Event(db,tx,"backlog.pr_restored","steve",code.ReviewerId,expected.Ticket,
            $"Подтверждён PR #{number} · {expected.Sha}. Назначено независимое ревью.","manual");
        SaveCycle(db,tx,state with {Phase="delivery",PrNumber=number,Retries=0,
            Note=$"Стив подтвердил PR #{number}. Независимое ревью и CI."});
        return true;
    });
}

public sealed partial class RuntimeOrchestrator
{
    internal async Task<bool> ReconcilePullAsync(BacklogCycle state,EngineeringProject project,EngineeringCodeGateway gateway,
        GitHubPullRequestGateway github,CancellationToken ct)
    {
        if(!await _dispatch.WaitAsync(0,ct)) return false;
        try
        {
            if(_store.PendingPrRecovery(project,state) is not {} recovery) return false;
            var task=_store.GetEngineeringTask(recovery.TaskId);
            var code=_store.GetEngineeringCode(recovery.TaskId)!;
            var sha=recovery.Sha;
            if(!gateway.PublicationEnabled || !(await github.PreflightAsync(project,ct)).Success ||
               !await github.MainReadyAsync(state.BaseSha!,ct) ||
               (await gateway.VerifyBranchAsync(project,task,code,sha,ct)) is not {Success:true,CommitSha:var actual} ||
               sha!=actual) return false;
            lock(_control)
            {
                if(_draining || ct.IsCancellationRequested || _lifetime.ApplicationStopping.IsCancellationRequested ||
                   !_store.ReservePrRecovery(project,state,recovery)) return false;
            }
            // Search all PR states first. Only an empty result permits a single POST.
            // No more writes after that, even if GitHub loses another response.
            var stop=_lifetime.ApplicationStopping;
            var created=await github.CreateOrFindCodeAsync(project,task,sha,stop);
            if(!created.Success && created.Error!="github_pull_request_creation_unconfirmed") return false;
            var verified=await github.CheckCodePullRequestAsync(project,task,sha,stop);
            if(!verified.Success || created.Success && (verified.Number!=created.Number || verified.Url!=created.Url) ||
               !_store.ConfirmPrRecovery(project,state,recovery,verified)) return false;
            await NotifyAsync();
            return true;
        }
        finally { _dispatch.Release(); }
    }
}
