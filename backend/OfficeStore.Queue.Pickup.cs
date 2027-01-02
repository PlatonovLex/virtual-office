using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace VirtualOffice.Api;

public sealed record PickupMode(bool Enabled,string Revision);
public sealed record ParentDelivery(string Kind,string Fingerprint,int? PriorPr=null,string? PriorSha=null,long? ReviewId=null)
{
    internal string? Module => Kind switch {
        "workspace" => "backend/WorkspaceGuidance.cs",
        "policy" => "backend/RepositoryPolicy.cs", _=>null };
}

public sealed partial class OfficeStore
{
    private static PickupMode ReadPickup(SqliteConnection db,SqliteTransaction tx) =>
        Scalar(db,tx,"SELECT value FROM settings WHERE key='backlog_pickup'") is string json
            ? JsonSerializer.Deserialize<PickupMode>(json)! : new(false,"initial");

    internal string DeliveryReports()
    {
        var reports=new List<string>();
        lock(_gate)
        {
            using var db=Open();
            using var tx=db.BeginTransaction(deferred:true);
            using var cmd=Command(db,tx,"""
                SELECT snapshot FROM backlog_cycles WHERE active=0
                  AND json_extract(snapshot,'$.Phase')='merged'
                  AND json_extract(snapshot,'$.Proof.Facts') IS NOT NULL ORDER BY rowid DESC LIMIT 12
                """);
            using var reader=cmd.ExecuteReader();
            var history=new List<BacklogCycle>();
            while(reader.Read()) history.Add(JsonSerializer.Deserialize<BacklogCycle>(reader.GetString(0))!);
            reader.Close();
            var reported=new HashSet<string>();
            foreach(var item in history)
            {
                if(!MergedSlice(db,tx,item) || item.ParentId==null || FindTask(db,tx,item.ParentId).Status!="done" ||
                   !reported.Add(item.ParentId)) continue;
                var summary=item.Delivery!.Kind=="policy"
                    ? RepositoryPolicy.Describe(item.Proof!.Approvals!.Value,item.Proof.DismissStale!.Value)+
                      "\nhttps://docs.github.com/en/repositories/configuring-branches-and-merges-in-your-repository/managing-protected-branches/about-protected-branches"
                    : "Памятка по состояниям рабочей копии (примеры)\n"+
                      "Прервана подготовка — "+WorkspaceGuidance.Describe(true,false,false)+
                      "\nЛокальные изменения — "+WorkspaceGuidance.Describe(false,false,true)+
                      "\nНет слияния — "+WorkspaceGuidance.Describe(false,true,false)+
                      "\nПосле слияния — "+WorkspaceGuidance.Describe(false,true,true);
                reports.Add($"{item.ParentTitle}\n{item.UpdatedAt} · PR #{item.PrNumber} · main {item.MergeSha}\n"+
                    $"https://github.com/PlatonovLex/virtual-office/pull/{item.PrNumber}\n\n"+
                    item.Proof!.Facts+"\n\n"+summary+"\n\nРешение Китти\n"+item.Assessment);
            }
        }
        return reports.Count>0 ? string.Join("\n\n────────────────────\n\n",reports) :
            "Пока нет принятых отчётов о защите репозитория и рабочих копиях.";
    }

    internal PickupMode Pickup()
    {
        lock(_gate)
        {
            using var db=Open();
            using var tx=db.BeginTransaction(deferred:true);
            return ReadPickup(db,tx);
        }
    }

    private static PickupMode SavePickup(SqliteConnection db,SqliteTransaction tx,bool enabled)
    {
        var mode=new PickupMode(enabled,Guid.NewGuid().ToString("N"));
        Execute(db,tx,"INSERT OR REPLACE INTO settings(key,value) VALUES('backlog_pickup',$value)",
            ("$value",JsonSerializer.Serialize(mode)));
        Event(db,tx,"backlog.pickup",null,"sam",null,enabled?"Автоподхват включён.":"Автоподхват выключен.","manual");
        return mode;
    }

    internal PickupMode SetPickup(bool enabled,string revision) => Write((db,tx)=>
    {
        var mode=ReadPickup(db,tx);
        if(mode.Enabled==enabled) return mode;
        if(mode.Revision!=revision) throw Conflict("Режим уже изменился. Обновите состояние очереди.");
        if(enabled && (!Enumerable.Range(1,3).All(i=>BoundForAcceptance(db,tx,i)) || !LuisBound(db,tx) || !AnalystBound(db,tx)))
            throw Conflict("Не подтверждены привязки команды.");
        return SavePickup(db,tx,enabled);
    });

    private static bool ProductCard(SqliteConnection db,SqliteTransaction tx,string id) =>
        Scalar(db,tx,"""
            SELECT 1 FROM tasks WHERE id=$id AND id IN
              (SELECT task_id FROM product_revision_tasks UNION SELECT task_id FROM product_workflow_tasks)
            """,("$id",id)) is not null;

    // Old engineering cards are not unclaimed work. Only resume a signed-off
    // single-slice workspace delivery or an approved, still-open policy document.
    private static ParentDelivery? BoundDelivery(SqliteConnection db,SqliteTransaction tx,TaskView parent)
    {
        if(parent.ProjectId!="virtual-office" || !ProductCard(db,tx,parent.Id)) return null;
        var (task,fp)=ReadEngineeringTask(db,tx,parent.Id);
        if(task.Error!=null || Scalar(db,tx,"SELECT 1 FROM engineering_code_runs WHERE task_id=$id",("$id",parent.Id))!=null)
            return null;
        if(task.WorkspaceState=="not_prepared" && task.WorkspaceId is null &&
           Scalar(db,tx,"SELECT 1 FROM work_items WHERE task_id=$id",("$id",parent.Id)) is null)
        {
            if(Scalar(db,tx,"""
                SELECT snapshot FROM backlog_cycles WHERE parent_id=$id AND active=0
                    AND json_extract(snapshot,'$.Series') IS NULL ORDER BY rowid DESC LIMIT 1
                """,("$id",parent.Id)) is string raw &&
                JsonSerializer.Deserialize<BacklogCycle>(raw) is {Phase:"merged",Contract:"WorkspaceLifecycleContract",
                    TaskId:not null,PrNumber:>0} prior && MergedSlice(db,tx,prior))
                return new("workspace",fp,prior.PrNumber,prior.MergeSha);
            if(Scalar(db,tx,"SELECT 1 FROM backlog_cycles WHERE parent_id=$id AND task_id IS NOT NULL AND json_extract(snapshot,'$.Delivery') IS NULL",
                ("$id",parent.Id)) is null) return new("bound",fp);
        }
        if(parent.Status=="review" && task.WorkspaceState=="ready" && task.Branch=="vo/task-"+parent.Id &&
           FindEngineeringRevision(db,tx,parent.Id) is {View:{Status:"commented",Decision:"approve",ReviewId:>0,
               CommitSha:string sha,Error:null,Findings:[],ReviewerId:"steve",AuthorId:"victor"} v} row &&
           v.WorkspaceId==task.WorkspaceId && v.ReviewUrl==v.PrUrl+"#pullrequestreview-"+v.ReviewId &&
           RevisionOriginalMatches(db,tx,row) && RevisionProposalConfirmed(db,tx,row) && RevisionVerdictConfirmed(db,tx,row))
            return new("policy",fp,v.PrNumber,sha,v.ReviewId);
        return null;
    }

    private static bool BoundCurrent(SqliteConnection db,SqliteTransaction tx,BacklogCycle cycle,string id)
    {
        if(cycle.Delivery is not {} delivery || cycle.ParentId!=id || !cycle.Automatic) return false;
        var task=FindTask(db,tx,id);
        return JsonSerializer.Serialize(task)==cycle.ParentSnapshot && BoundDelivery(db,tx,task)==delivery;
    }

    private static bool VerifiedParentDelivery(SqliteConnection db,SqliteTransaction tx,string id,BacklogCycle? cycle)
    {
        if(cycle is not {Phase:"assess",Delivery:{} prior,TaskId:string child,Series:not null} ||
           child==id || cycle.ParentId!=id || !cycle.Automatic ||
           Scalar(db,tx,"SELECT snapshot FROM backlog_cycles WHERE active=1 AND task_id=$id AND parent_id=$parent",
               ("$id",child),("$parent",id)) is not string raw || JsonSerializer.Deserialize<BacklogCycle>(raw)!=cycle ||
           !ProductCard(db,tx,id) || !MergedSlice(db,tx,cycle)) return false;
        var code=RequireEngineeringCode(db,tx,child);
        return code.ProjectFingerprint==prior.Fingerprint && code.View.ClientId==child &&
            code.BaseCommit!=cycle.MergeSha && cycle.Matches(code.View.Baselines) &&
            (prior.Module is null || cycle.Module==prior.Module && cycle.Proof is not null &&
                code.View.Changes?.Any(x=>x.Path==prior.Module)==true);
    }

    // A receipt and the first cycle share one transaction. Even a failed selection
    // cannot make a polling loop spend more requests on the same card.
    internal BacklogCycle? PickupNext(EngineeringProject project) => Write<BacklogCycle?>((db,tx)=>
    {
        if(!ReadPickup(db,tx).Enabled || project.Id!="virtual-office" || project.BaseBranch!="main" ||
           project.RemoteUrl!=EngineeringPublicationRepository ||
           Scalar(db,tx,"SELECT 1 FROM backlog_cycles WHERE active=1")!=null ||
           Scalar(db,tx,"SELECT 1 FROM agent_runs WHERE status='running'")!=null ||
           !Enumerable.Range(1,3).All(i=>BoundForAcceptance(db,tx,i)) || !LuisBound(db,tx) || !AnalystBound(db,tx)) return null;
        using var cmd=Command(db,tx,"""
            SELECT t.id FROM tasks t LEFT JOIN engineering_tasks e ON e.task_id=t.id
            WHERE t.id IN (SELECT task_id FROM product_revision_tasks UNION SELECT task_id FROM product_workflow_tasks)
              AND NOT EXISTS(SELECT 1 FROM backlog_cycles b WHERE b.parent_id=t.id AND
                 (json_extract(b.snapshot,'$.Automatic')=1 OR json_extract(b.snapshot,'$.Series') IS NOT NULL
                   OR json_extract(b.snapshot,'$.Phase')<>'merged'))
              AND ((t.status='backlog' AND (e.task_id IS NULL OR (e.state='not_prepared' AND e.project_id='virtual-office'))
                    AND NOT EXISTS(SELECT 1 FROM work_items w WHERE w.task_id=t.id)
                    AND NOT EXISTS(SELECT 1 FROM backlog_cycles b WHERE b.parent_id=t.id))
                OR (t.status IN ('review','in_progress') AND e.project_id='virtual-office'))
            ORDER BY CASE t.status WHEN 'in_progress' THEN 0 WHEN 'review' THEN 1 ELSE 2 END,
                CASE t.priority WHEN 'high' THEN 1 WHEN 'medium' THEN 2 ELSE 3 END,t.rowid
            """);
        var ids=new List<string>();
        using(var r=cmd.ExecuteReader()) while(r.Read()) ids.Add(r.GetString(0));
        foreach(var id in ids)
        {
            var parent=FindTask(db,tx,id);
            var delivery=BoundDelivery(db,tx,parent);
            if(parent.ProjectId!=null && (delivery==null || delivery.Fingerprint!=ProjectFingerprint(project))) continue;
            if(parent.Status!="backlog" && delivery?.Kind is not ("workspace" or "policy")) continue;
            var next=Guid.NewGuid().ToString("N");
            var continuation=parent.Status!="backlog";
            var note=continuation ? $"Сквирри сверяет требования с результатами PR #{delivery!.PriorPr}." :
                $"Сэм проверяет готовность задачи «{parent.Title}».";
            return InsertCycle(db,tx,new BacklogCycle(next,continuation?"analysis":"select",note,Now(),
                ParentId:id,ParentTitle:parent.Title,ParentSnapshot:JsonSerializer.Serialize(parent),
                Series:next,Remaining:id,Pending:"",Reason:note,Automatic:true,Delivery:delivery));
        }
        return null;
    });
}
