using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace VirtualOffice.Api;

public sealed record TechnicalHold(string Source, string Ticket, string Parent, string Reason);

public sealed partial class OfficeStore
{
    // A title alone grants no authority. Only the latest confirmed planning/acceptance
    // decision for an unchanged product card can be reconsidered.
    private static TechnicalHold? Repairable(SqliteConnection db,SqliteTransaction tx,string id)
    {
        if(Scalar(db,tx,"""
            SELECT snapshot FROM backlog_cycles WHERE id=$id AND active=0 AND parent_id IS NOT NULL
              AND rowid=(SELECT max(rowid) FROM backlog_cycles b WHERE b.parent_id=backlog_cycles.parent_id)
            """,("$id",id)) is not string raw ||
            JsonSerializer.Deserialize<BacklogCycle>(raw) is not
                {Series:not null,Phase:"blocked",ParentId:string parent,Assessment:string reason,Repair:null} source ||
            reason.Length is <1 or >3000 || !EngineeringCodeGateway.TryCodeBytes(reason,out _,out _) ||
            source.TaskId is not null && !MergedSlice(db,tx,source)) return null;
        var item=FindTask(db,tx,parent);
        if(item.ProjectId is not null || !(EligibleParent(db,tx,parent) || BacklogCandidates(db,tx).Contains(item))) return null;
        using var cmd=Command(db,tx,"""
            SELECT d.employee,d.candidates,r.runtime_id,r.output,t.id FROM backlog_decisions d
            JOIN agent_runs r ON r.id=d.run_id AND r.agent_id=d.employee AND r.task_id=d.card_id
            JOIN tasks p ON p.id=d.card_id AND p.status='done' AND p.assignee_id=d.employee
            JOIN tasks t ON t.assignee_id='steve' AND t.status='backlog' AND t.title=$title AND t.description=$body
            WHERE d.cycle_id=$cycle AND r.status='succeeded' AND r.output IS NOT NULL
              AND NOT EXISTS(SELECT 1 FROM work_items WHERE task_id=t.id)
              AND NOT EXISTS(SELECT 1 FROM engineering_tasks WHERE task_id=t.id)
              AND EXISTS(SELECT 1 FROM events WHERE task_id=t.id AND type='task.assigned'
                  AND from_agent_id='sam' AND to_agent_id='steve')
            ORDER BY d.rowid DESC LIMIT 1
            """,("$cycle",id),("$title","Разобрать блокировку цикла "+id[..8]),
            ("$body",$"Цикл {id} · задача {source.TaskId ?? parent}\n{source.Note}"));
        using var reader=cmd.ExecuteReader();
        if(!reader.Read()) return null;
        var employee=reader.GetString(0);
        if(reader.GetString(2)!=RuntimeBindings.RuntimeIdForEmployee(employee) ||
           JsonSerializer.Deserialize<TaskView[]>(reader.GetString(1)) is not [var candidate] || candidate!=item ||
           (source.TaskId is not null)!=(employee=="kitty")) return null;
        try
        {
            var data=JsonSerializer.Deserialize<JsonElement>(SourceResponseEnvelope.Unwrap(reader.GetString(3)));
            if(data.ValueKind!=JsonValueKind.Object) return null;
            var key=data.EnumerateObject().Count()==1 ? "blocked" : "reason";
            if(key=="reason" && (employee!="kitty" || !data.TryGetProperty("decision",out var decision) ||
                decision.GetString() is not ("blocked" or "continue"))) return null;
            if(!data.TryGetProperty(key,out var field) || field.ValueKind!=JsonValueKind.String ||
               field.GetString()?.Trim().ReplaceLineEndings(" ").Replace('\t',' ')!=reason) return null;
            return new(id,reader.GetString(4),parent,reason);
        }
        catch(Exception e) when(e is JsonException or InvalidOperationException){return null;}
    }

    private static string[] PendingRepairs(SqliteConnection db,SqliteTransaction tx)
    {
        using var cmd=Command(db,tx,"""
            SELECT id FROM backlog_cycles WHERE active=0 AND parent_id IS NOT NULL
              AND json_extract(snapshot,'$.Phase')='blocked' AND json_extract(snapshot,'$.Assessment') IS NOT NULL
            ORDER BY rowid DESC LIMIT 40
            """);
        using var reader=cmd.ExecuteReader();
        var ids=new List<string>();
        while(reader.Read()) ids.Add(reader.GetString(0));
        reader.Close();
        return ids.Where(id=>Repairable(db,tx,id)!=null).Take(8).Reverse().ToArray();
    }

    private static BacklogCycle? NextRepair(SqliteConnection db,SqliteTransaction tx,BacklogCycle next)
    {
        if(next.Pending is null) return null;
        foreach(var id in next.Pending.Split(',',StringSplitOptions.RemoveEmptyEntries))
        {
            if(Repairable(db,tx,id) is not { } hold) continue;
            var parent=FindTask(db,tx,hold.Parent);
            UpdateStatus(db,tx,hold.Ticket,"in_progress","steve","manual");
            return next with {Phase="resolve",Repair=hold,Pending=string.Join(',',next.Pending.Split(',').SkipWhile(x=>x!=id).Skip(1)),
                ParentId=parent.Id,ParentTitle=parent.Title,ParentSnapshot=JsonSerializer.Serialize(parent),Reason=hold.Reason,
                Note=$"Стив разбирает техническую блокировку по задаче «{parent.Title}»."};
        }
        return null;
    }

    private static BacklogCycle ResolveHold(SqliteConnection db,SqliteTransaction tx,BacklogCycle state,
        TaskView parent,RuntimeRunView run,string plan)
    {
        if(state.Repair is not { } hold || hold.Parent!=parent.Id ||
           FindTask(db,tx,hold.Ticket) is not {Status:"in_progress",AssigneeId:"steve"} ||
           !EngineeringCodeGateway.TryCodeBytes(plan,out _,out _)) throw Conflict("Изменились условия разбора.");
        foreach(var phase in new[]{"review","done"}) UpdateStatus(db,tx,run.TaskId,phase,"steve","claude-code");
        Event(db,tx,"backlog.resume","steve","squirry",hold.Ticket,plan,"claude-code");
        var end=SaveCycle(db,tx,state with {Phase="resumed",Note=plan});
        // A new cycle gives Steve a separate, single-use lease for the implementation plan.
        return InsertCycle(db,tx,end with {Id=Guid.NewGuid().ToString("N"),Revision=0,Retries=0,Phase="analysis",
            Reason=plan,Note="Стив вернул задачу в работу. Сквирри сверяет решение с критериями."});
    }
}
