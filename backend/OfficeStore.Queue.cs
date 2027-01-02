using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace VirtualOffice.Api;

public sealed partial class OfficeStore
{
    private static BacklogCycle InsertCycle(SqliteConnection db,SqliteTransaction tx,BacklogCycle cycle)
    {
        Execute(db,tx,"""
            INSERT INTO backlog_cycles(id,active,revision,parent_id,snapshot) VALUES($id,1,0,$parent,$state)
            """,("$id",cycle.Id),("$parent",cycle.ParentId),("$state",JsonSerializer.Serialize(cycle)));
        Event(db,tx,"backlog.started",null,"sam",cycle.ParentId,cycle.Note,"manual");
        return cycle;
    }

    private static bool MergedSlice(SqliteConnection db,SqliteTransaction tx,BacklogCycle cycle)
    {
        if(cycle.TaskId is not string task || cycle.MergeSha is not string merge ||
           cycle.PrNumber is not int pr || !IsLowerHex(merge,40) ||
           FindTask(db,tx,task).Status!="done") return false;
        var q=ReadCodeQa(db,tx,task).SingleOrDefault(x=>x.Merge?.MergeSha==merge);
        return q is {Status:"passed", ChangedHead:null, Report.Decision:"passed", Merge.Status:"merged",
            Acceptance:[{Employee:"steve",Status:"approve"},{Employee:"kitty",Status:"approve"},{Employee:"sam",Status:"ready"}]} &&
            q.PrNumber==pr && q.Report.CommitSha==q.CommitSha && FindTask(db,tx,q.CardId).Status=="done" &&
            q.Evidence?.Contains("PASS backlog contract "+cycle.Contract,StringComparison.Ordinal)==true &&
            (cycle.Followup is null || q.Evidence.Contains("\nPASS backlog contract "+cycle.Followup.Earlier+"\n",StringComparison.Ordinal)) &&
            (cycle.Delivery?.Kind!="workspace" || q.Evidence.Contains(GitHubPullRequestGateway.NativeSignal+"\n",StringComparison.Ordinal)) &&
            (cycle.Repair is null && !cycle.Automatic ||
                q.Evidence.StartsWith("PASS GitHub Actions · office-verify · "+q.CommitSha+" · job ",StringComparison.Ordinal) &&
                q.Evidence.Contains(GitHubPullRequestGateway.WorkspaceSignal,StringComparison.Ordinal) &&
                q.Evidence.Contains("PASS backlog contract "+cycle.Contract+"\n",StringComparison.Ordinal)) &&
            FindCodeReview(db,tx,task)?.Pr is {Status:"commented",Decision:"approve"} review &&
            review.PrNumber==pr && review.CommitSha==q.CommitSha;
    }

    private static bool EligibleParent(SqliteConnection db,SqliteTransaction tx,string id) =>
        Scalar(db,tx,"""
            SELECT 1 FROM tasks t WHERE t.id=$id AND t.status='in_progress'
            AND t.id IN (SELECT task_id FROM product_revision_tasks UNION SELECT task_id FROM product_workflow_tasks)
            AND NOT EXISTS(SELECT 1 FROM work_items WHERE task_id=t.id)
            AND NOT EXISTS(SELECT 1 FROM engineering_tasks WHERE task_id=t.id)
            """,("$id",id)) is not null;

    internal BacklogCycle StartQueue(string clientId) => BeginQueue(clientId,false);
    internal BacklogCycle StartRecovery(string clientId) => BeginQueue(clientId,true);
    private BacklogCycle BeginQueue(string clientId,bool repair) => Write((db,tx) =>
    {
        var id=NormalizeEngineeringClientId(clientId);
        if(Scalar(db,tx,"SELECT snapshot FROM backlog_cycles WHERE id=$id",("$id",id)) is string saved)
        {
            var prior=JsonSerializer.Deserialize<BacklogCycle>(saved)!;
            if(prior.Series!=id || (prior.Pending is not null)!=repair) throw Conflict("Другой режим запуска.");
            return prior;
        }
        if(Scalar(db,tx,"SELECT 1 FROM backlog_cycles WHERE active=1") is not null)
            throw Conflict("Офис уже выполняет задачу.");
        if(!Enumerable.Range(1,3).All(i=>BoundForAcceptance(db,tx,i)) || !LuisBound(db,tx) || !AnalystBound(db,tx))
            throw Conflict("Проверьте привязки команды.");
        var waiting=BacklogCandidates(db,tx).Where(t=>t.ProjectId is null).Select(t=>t.Id).ToArray();
        var queue=new BacklogCycle(id,"select","Сэм выбирает следующую задачу.",Now(),Series:id,Remaining:string.Join(',',waiting));
        if(repair)
        {
            queue=queue with {Pending=string.Join(',',PendingRepairs(db,tx))};
            if(NextRepair(db,tx,queue) is { } active) return InsertCycle(db,tx,active);
        }
        // Only resume the last accepted delivery. Never silently continue a failed or ambiguous attempt.
        if(Scalar(db,tx,"SELECT snapshot FROM backlog_cycles ORDER BY rowid DESC LIMIT 1") is string last &&
            JsonSerializer.Deserialize<BacklogCycle>(last) is {Phase:"merged",ParentId:string parent} previous &&
            EligibleParent(db,tx,parent) && MergedSlice(db,tx,previous))
        {
            var ticket=FindTask(db,tx,parent);
            queue=queue with { Phase="analysis",ParentId=parent,ParentTitle=ticket.Title,ParentSnapshot=JsonSerializer.Serialize(ticket),
                Reason="Завершить исходную задачу с учётом уже принятых результатов.",
                Note=$"Сквирри проверяет оставшиеся требования после PR #{previous.PrNumber}." };
        }
        else if(waiting.Length==0) throw Conflict("Нет свободных задач из продуктового бэклога.");
        return InsertCycle(db,tx,queue);
    });

    internal bool StopQueue(string series) => Write((db,tx) =>
    {
        if(Scalar(db,tx,"SELECT snapshot FROM backlog_cycles WHERE active=1") is not string current ||
            JsonSerializer.Deserialize<BacklogCycle>(current)?.Series!=NormalizeEngineeringClientId(series))
            throw Conflict("Очередь изменилась.");
        if(ReadPickup(db,tx).Enabled) SavePickup(db,tx,false);
        Execute(db,tx,"INSERT OR REPLACE INTO settings(key,value) VALUES('stop_queue',$id)",("$id",NormalizeEngineeringClientId(series)));
        return true;
    });

    internal bool QueueStopping(string? series)
    {
        if(series is null) return false;
        lock(_gate)
        {
            using var db=Open();
            using var tx=db.BeginTransaction(deferred:true);
            return Scalar(db,tx,"SELECT value FROM settings WHERE key='stop_queue'") as string==series;
        }
    }

    private static TaskView[] CycleCandidates(SqliteConnection db,SqliteTransaction tx,BacklogCycle cycle)
    {
        if(cycle.Automatic && cycle.ParentId is string chosen && cycle.ParentSnapshot!=null)
        {
            var item=FindTask(db,tx,chosen);
            if(JsonSerializer.Serialize(item)!=cycle.ParentSnapshot) return [];
            if(cycle.Delivery!=null) return BoundCurrent(db,tx,cycle,chosen) ? [item] : [];
            if(item.Status=="backlog" && item.ProjectId is null && ProductCard(db,tx,chosen) &&
                Scalar(db,tx,"SELECT 1 FROM work_items WHERE task_id=$id",("$id",chosen)) is null) return [item];
            return EligibleParent(db,tx,chosen) ? [item] : [];
        }
        if(cycle.ParentId is string id && cycle.Series is not null && cycle.ParentSnapshot is string snapshot &&
           (EligibleParent(db,tx,id) || (cycle.Repair?.Parent==id && BacklogCandidates(db,tx).Any(t=>t.Id==id))))
        {
            var parent=FindTask(db,tx,id);
            return JsonSerializer.Serialize(parent)==snapshot ? [parent] : [];
        }
        if(cycle.ParentSnapshot is not null && cycle.Repair is not null) return [];
        return BacklogCandidates(db,tx).Where(t=>(cycle.ParentId is null || t.Id==cycle.ParentId) &&
            (cycle.Series is null || cycle.Remaining!.Split(',').Contains(t.Id))).ToArray();
    }

    private static string PriorEvidence(SqliteConnection db,SqliteTransaction tx,BacklogCycle cycle)
    {
        if(cycle.ParentId is null) return "";
        using var cmd=Command(db,tx,"SELECT snapshot FROM backlog_cycles WHERE parent_id=$id AND task_id IS NOT NULL ORDER BY rowid DESC LIMIT 6",
            ("$id",cycle.ParentId));
        using var reader=cmd.ExecuteReader();
        var history=new List<BacklogCycle>();
        while(reader.Read()) history.Add(JsonSerializer.Deserialize<BacklogCycle>(reader.GetString(0))!);
        reader.Close();
        var notes=new List<string>();
        foreach(var entry in history.Where(h=>h.MergeSha is not null && MergedSlice(db,tx,h)))
        {
            var q=ReadCodeQa(db,tx,entry.TaskId).Single(x=>x.Merge?.MergeSha==entry.MergeSha);
            var child=FindTask(db,tx,entry.TaskId!);
            notes.Add($"PR #{entry.PrNumber} · {entry.MergeSha}, push и проверка SHA {q.CommitSha}, ревью, CI, QA, приёмка, слияние подтверждены. " +
                $"{child.Title}. {entry.Contract}. {q.Evidence} Луис: {string.Join(" ",q.Report!.Checks)}. {entry.Assessment}");
        }
        return string.Join("\n",notes);
    }

    private static BacklogCycle FinishItem(SqliteConnection db,SqliteTransaction tx,BacklogCycle state,
        TaskView parent,string decision,string reason)
    {
        var done=decision=="done";
        var more=decision=="continue" && state.Iteration<3;
        if(done)
        {
            if(state.Phase!="assess" || !MergedSlice(db,tx,state) || !(EligibleParent(db,tx,parent.Id) || BoundCurrent(db,tx,state,parent.Id)))
                throw Conflict("Нет подтверждения результата по родительской задаче.");
            if(state.Followup is {} scope)
            {
                UpdateStatus(db,tx,scope.Task,"review","kitty","codex-cli");
                UpdateStatus(db,tx,scope.Task,"done","kitty","codex-cli",state);
                Event(db,tx,"backlog.superseded","kitty","steve",scope.Task,
                    $"PR #{scope.Pr} не принят. Замена в PR #{state.PrNumber} · {state.MergeSha}.","codex-cli");
            }
            UpdateStatus(db,tx,parent.Id,"review","kitty","codex-cli");
            UpdateStatus(db,tx,parent.Id,"done","kitty","codex-cli",state);
            if(state.Repair is { } hold)
            {
                if(hold.Parent!=parent.Id || FindTask(db,tx,hold.Ticket) is not {Status:"in_progress",AssigneeId:"steve"})
                    throw Conflict("Назначение Стива изменилось.");
                foreach(var phase in new[]{"review","done"}) UpdateStatus(db,tx,hold.Ticket,phase,"steve","manual");
                Event(db,tx,"backlog.repaired","kitty","steve",hold.Ticket,reason,"codex-cli");
            }
            Event(db,tx,"backlog.parent_done","kitty","sam",parent.Id,reason,"codex-cli");
        }
        var summary=done ? $"Китти приняла задачу «{parent.Title}» целиком. PR #{state.PrNumber} в main." :
            more ? $"После PR #{state.PrNumber} остались критерии. {reason}" : $"Стиву передано препятствие. {reason}";
        var end=SaveCycle(db,tx,state with {Phase=done || more ? "merged" : "blocked",Note=summary,Assessment=reason});
        if(state.Series is null || Scalar(db,tx,"SELECT value FROM settings WHERE key='stop_queue'") as string==state.Series)
            return end;
        var remaining=string.Join(',',state.Remaining!.Split(',').Where(id=>id.Length>0 && id!=parent.Id));
        var next=new BacklogCycle(Guid.NewGuid().ToString("N"),"select","Сэм выбирает следующую задачу.",Now(),
            Series:state.Series,Remaining:remaining,Pending:state.Pending);
        if(more)
            next=next with {Phase="analysis",Automatic=state.Automatic,Delivery=state.Delivery,Proof=state.Proof,Repair=state.Repair,Iteration=state.Iteration+1,Reason=reason,Note="Сквирри проверяет оставшиеся критерии.",
                ParentId=parent.Id,ParentTitle=parent.Title,ParentSnapshot=JsonSerializer.Serialize(parent)};
        else
        {
            if(!done && state.Pending is not null && state.Repair is null && state.Iteration<3)
                next=next with {Pending=state.Id+","+state.Pending,Remaining=state.Remaining};
            if(NextRepair(db,tx,next) is { } active) return InsertCycle(db,tx,active);
            next=next with {Remaining=remaining,Pending=state.Pending is null?null:""};
            if(CycleCandidates(db,tx,next).Length==0) return end;
        }
        return InsertCycle(db,tx,next);
    }
}
