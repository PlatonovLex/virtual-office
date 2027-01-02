using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace VirtualOffice.Api;

public sealed partial class OfficeStore
{
    private static bool BacklogManaged(SqliteConnection db, SqliteTransaction tx, string id) =>
        Scalar(db,tx,"""
            SELECT 1 FROM backlog_cycles WHERE active=1 AND (parent_id=$id OR task_id=$id OR json_extract(snapshot,'$.Followup.Task')=$id OR json_extract(snapshot,'$.Repair.Ticket')=$id)
            UNION ALL SELECT 1 FROM backlog_decisions WHERE card_id=$id LIMIT 1
            """,("$id",id)) is not null;

    private static TaskView[] BacklogCandidates(SqliteConnection db, SqliteTransaction tx)
    {
        // Only real PM decomposition records. Do not infer permission from a title, priority or assignee.
        using var cmd=Command(db,tx,"""
            SELECT t.id FROM tasks t LEFT JOIN engineering_tasks e ON e.task_id=t.id
            WHERE t.status='backlog' AND (e.task_id IS NULL OR (e.project_id='virtual-office' AND e.state='not_prepared'))
              AND t.id IN (SELECT task_id FROM product_revision_tasks UNION SELECT task_id FROM product_workflow_tasks)
              AND NOT EXISTS(SELECT 1 FROM work_items w WHERE w.task_id=t.id)
              AND NOT EXISTS(SELECT 1 FROM backlog_cycles b WHERE b.parent_id=t.id AND b.task_id IS NOT NULL)
            ORDER BY CASE t.priority WHEN 'high' THEN 1 WHEN 'medium' THEN 2 ELSE 3 END,t.rowid LIMIT 8
            """);
        using var r=cmd.ExecuteReader();
        var ids=new List<string>();
        while(r.Read()) ids.Add(r.GetString(0));
        r.Close();
        return ids.Select(id=>FindTask(db,tx,id)).ToArray();
    }

    internal BacklogCycle? LatestBacklog()
    {
        lock (_gate)
        {
            using var db=Open();
            using var tx=db.BeginTransaction(deferred:true);
            return Scalar(db,tx,"SELECT snapshot FROM backlog_cycles ORDER BY rowid DESC LIMIT 1") is string json
                ? JsonSerializer.Deserialize<BacklogCycle>(json) : null;
        }
    }

    private static bool AnalystBound(SqliteConnection db, SqliteTransaction tx) =>
        Scalar(db,tx,"SELECT runtime_id FROM agents WHERE id='squirry' AND role='System Analyst'") as string == RuntimeBindings.SquirryCodex;

    private static bool PlannerBound(SqliteConnection db, SqliteTransaction tx, string employee) => employee switch
    {
        "sam" => BoundForAcceptance(db,tx,3),
        "squirry" => AnalystBound(db,tx),
        "kitty" => BoundForAcceptance(db,tx,2),
        "steve" => BoundForAcceptance(db,tx,1),
        _ => false
    };

    private static string Planner(string phase) => phase switch
    {
        "select" => "sam", "analysis" => "squirry", "resolve" or "plan" => "steve", "assess" => "kitty", _ => ""
    };

    internal BacklogCycle StartBacklog(string clientId) => Write((db,tx) =>
    {
        var id=NormalizeEngineeringClientId(clientId);
        if (Scalar(db,tx,"SELECT snapshot FROM backlog_cycles WHERE id=$id",("$id",id)) is string prior)
        {
            var existing=JsonSerializer.Deserialize<BacklogCycle>(prior)!;
            if(existing.Series is not null) throw Conflict("Другой режим запуска.");
            return existing;
        }
        if (Scalar(db,tx,"SELECT 1 FROM backlog_cycles WHERE active=1") is not null)
            throw Conflict("Офис уже выполняет задачу бэклога.");
        if (BacklogCandidates(db,tx).Length==0) throw Conflict("Нет свободных задач из декомпозиции Сэма.");
        if (!Enumerable.Range(1,3).All(i=>BoundForAcceptance(db,tx,i)) || !LuisBound(db,tx) || !AnalystBound(db,tx))
            throw Conflict("Проверьте привязки команды.");
        var cycle=new BacklogCycle(id,"select","Сэм выбирает задачу из бэклога.",Now());
        return InsertCycle(db,tx,cycle);
    });

    private static BacklogCycle SaveCycle(SqliteConnection db,SqliteTransaction tx,BacklogCycle state)
    {
        var next=state with { Revision=state.Revision+1,UpdatedAt=Now() };
        using var cmd=Command(db,tx,"""
            UPDATE backlog_cycles SET snapshot=$json,active=$active,revision=revision+1,parent_id=$parent,task_id=$task
            WHERE id=$id AND active=1 AND revision=$rev
            """,("$json",JsonSerializer.Serialize(next)),("$active",next.Active?1:0),("$parent",next.ParentId),
            ("$task",next.TaskId),("$id",next.Id),("$rev",state.Revision));
        if(cmd.ExecuteNonQuery()!=1) throw Conflict("Этап бэклога изменился.");
        Event(db,tx,"backlog."+next.Phase,null,next.Phase switch { "blocked" or "resolve" or "plan" => "steve", "analysis" => "squirry", _ => "sam" },
            next.TaskId ?? next.ParentId,next.Note,"manual");
        if(next.Phase=="blocked" && next.Repair is { } hold)
        {
            Event(db,tx,"backlog.repair_pending",null,"steve",hold.Ticket,next.Note,"manual");
        }
        else if(next.Phase=="blocked")
        {
            var ticket=InsertTask(db,tx,Guid.NewGuid().ToString("N"),"Разобрать блокировку цикла "+next.Id[..8],
                $"Цикл {next.Id} · задача {next.TaskId ?? next.ParentId ?? "выбор"}\n{next.Note}","steve","high");
            Event(db,tx,"task.assigned","sam","steve",ticket.Id,ticket.Title,"manual");
        }
        return next;
    }

    internal BacklogCycle RecordBacklog(BacklogCycle state) => Write((db,tx)=>SaveCycle(db,tx,state));

    internal ClaimedRun? ClaimBacklog(BacklogCycle cycle) => Write<ClaimedRun?>((db,tx) =>
    {
        var sam=cycle.Phase=="select";
        var employee=Planner(cycle.Phase);
        if (employee=="" || Scalar(db,tx,"""
              SELECT 1 FROM backlog_cycles WHERE id=$id AND revision=$rev AND active=1
              AND NOT EXISTS(SELECT 1 FROM backlog_decisions WHERE cycle_id=$id AND employee=$employee)
              """,("$id",cycle.Id),("$rev",cycle.Revision),("$employee",employee)) is null) return null;
        if(!PlannerBound(db,tx,employee) || IsTeamContextProtected(db,tx,employee) ||
           Scalar(db,tx,"SELECT 1 FROM work_items WHERE assignee_id=$id AND status='running'",("$id",employee)) is not null)
            throw Conflict("Планировщик занят.");
        var candidates=CycleCandidates(db,tx,cycle);
        if(candidates.Length==0) throw Conflict("Бэклог изменился.");
        if(cycle.Phase=="assess" && (!MergedSlice(db,tx,cycle) || cycle.Series is null))
            throw Conflict("Нет проверенного слияния.");
        if(!sam && cycle.ParentSnapshot is null)
        {
            var prior=(string)Scalar(db,tx,"SELECT candidates FROM backlog_decisions WHERE cycle_id=$id AND employee='sam'",("$id",cycle.Id))!;
            if(!JsonSerializer.Deserialize<TaskView[]>(prior)!.Contains(candidates.Single()))
                throw Conflict("Задача изменилась после выбора Сэма.");
        }
        var card=InsertTask(db,tx,Guid.NewGuid().ToString("N"),cycle.Phase=="resolve"?"Разбор технической блокировки":sam?"Выбор из бэклога":employee=="squirry"?"Анализ требований":employee=="kitty"?"Приёмка исходной задачи":"Критерии подзадачи",
            cycle.Note,employee,"high");
        card=UpdateStatus(db,tx,card.Id,"in_progress",employee,"manual");
        var (agent,run)=LeaseReviewCard(db,tx,card,true);
        Execute(db,tx,"""
            INSERT INTO backlog_decisions(cycle_id,employee,card_id,run_id,candidates) VALUES($id,$agent,$card,$run,$candidates)
            """,("$id",cycle.Id),("$agent",employee),("$card",card.Id),("$run",run.Id),("$candidates",JsonSerializer.Serialize(candidates)));
        Event(db,tx,"backlog.planning",employee,null,cycle.ParentId,card.Title,RuntimeBindings.Origin(run.RuntimeId));
        return new(run,new(run.Id,1,agent,card,ReadContext(db,tx,employee),run.SessionRef,
            Backlog:BacklogPrompt.For(employee,candidates,cycle,PriorEvidence(db,tx,cycle))));
    });

    // A PM refusal applies to the entire selection. Never invent a choice or start another run.
    private static BacklogCycle? SelectionHold(SqliteConnection db,SqliteTransaction tx,BacklogCycle state,
        TaskView[] candidates,JsonElement data)
    {
        if(data.ValueKind!=JsonValueKind.Object || data.EnumerateObject().Count()!=1 ||
           !data.TryGetProperty("blocked",out var field) || field.ValueKind!=JsonValueKind.String ||
           field.GetString()?.Trim() is not {Length:>0 and <=2000} reason ||
           !EngineeringCodeGateway.TryCodeBytes(reason,out _,out _) ||
           candidates.Length==0 || !candidates.SequenceEqual(CycleCandidates(db,tx,state))) return null;
        var only=candidates.Length==1 ? candidates[0] : null;
        reason=reason.ReplaceLineEndings(" ").Replace('\t',' ');
        return state with {Phase="blocked", ParentId=only?.Id, ParentTitle=only?.Title, Assessment=reason,
            Note="Сэм передал Стиву препятствие. "+reason};
    }

    // Restore only a confirmed decision behind an untouched, automatically created ticket.
    // V8.27 rejected long explanations. V8.30 mistook a valid PM refusal for a format error.
    internal bool ReconcileBacklogDecision(BacklogCycle state,EngineeringProject project) => Write((db,tx) =>
    {
        var refusal=state is {Series:not null,Note:"Нет однозначного решения sam"};
        if(state is not { Phase:"blocked", ParentId:null, TaskId:null } ||
           (!refusal && state.Note!="Не подтверждено обоснование Сэма.") ||
           Scalar(db,tx,"SELECT snapshot FROM backlog_cycles ORDER BY rowid DESC LIMIT 1") is not string snapshot ||
           JsonSerializer.Deserialize<BacklogCycle>(snapshot)!=state) return false;
        using var decision=Command(db,tx,"""
            SELECT t.id,d.candidates,d.card_id,r.output FROM tasks t
            JOIN backlog_decisions d ON d.cycle_id=$cycle AND d.employee='sam'
            JOIN agent_runs r ON r.id=d.run_id AND r.task_id=d.card_id AND r.agent_id=d.employee
            JOIN tasks p ON p.id=d.card_id AND p.assignee_id='sam' AND p.status='in_progress'
            WHERE t.status='backlog' AND t.assignee_id='steve' AND t.title=$title AND t.description=$body
              AND r.status='succeeded' AND r.runtime_id=$runtime AND length(r.output)>$min
              AND NOT EXISTS(SELECT 1 FROM work_items w WHERE w.task_id=t.id)
              AND NOT EXISTS(SELECT 1 FROM engineering_tasks e WHERE e.task_id=t.id)
              AND NOT EXISTS(SELECT 1 FROM backlog_decisions WHERE cycle_id=$cycle AND employee='steve')
              AND EXISTS(SELECT 1 FROM events e WHERE e.task_id=t.id AND e.type='task.assigned' AND e.from_agent_id='sam')
            """,("$cycle",state.Id),("$title","Разобрать блокировку цикла "+state.Id[..8]),
            ("$body",$"Цикл {state.Id} · задача выбор\n{state.Note}"),("$runtime",RuntimeBindings.SamClaude),
            ("$min",refusal?0:500));
        using var row=decision.ExecuteReader();
        if(!row.Read()) return false;
        var ticket=row.GetString(0);
        var saved=row.GetString(1);
        var card=row.GetString(2);
        var output=row.GetString(3);
        if(row.Read()) return false;
        row.Close();
        if(refusal)
        {
            // Leave the original escalation open and the queue inactive, including during recovery.
            if(!PlannerBound(db,tx,"sam")) return false;
            var candidates=JsonSerializer.Deserialize<TaskView[]>(saved)!;
            JsonElement data;
            try { data=JsonSerializer.Deserialize<JsonElement>(SourceResponseEnvelope.Unwrap(output)); }
            catch(JsonException) { return false; }
            if(SelectionHold(db,tx,state,candidates,data) is not { } hold) return false;
            var restored=hold with {Revision=state.Revision+1,UpdatedAt=Now()};
            using var update=Command(db,tx,"""
                UPDATE backlog_cycles SET snapshot=$json,parent_id=$parent,revision=revision+1
                WHERE id=$id AND active=0 AND revision=$rev
                """,("$json",JsonSerializer.Serialize(restored)),("$parent",restored.ParentId),("$id",state.Id),("$rev",state.Revision));
            if(update.ExecuteNonQuery()!=1) return false;
            Execute(db,tx,"UPDATE tasks SET description=$body,updated_at=$now WHERE id=$id",
                ("$body",$"Цикл {state.Id} · задача {restored.ParentId ?? "выбор"}\n{restored.Note}"),
                ("$now",restored.UpdatedAt),("$id",ticket));
            foreach(var phase in new[]{"review","done"}) UpdateStatus(db,tx,card,phase,"sam","claude-code");
            Event(db,tx,"backlog.reconciled","sam","steve",ticket,restored.Note,"claude-code");
            return true;
        }
        // Consume the original lease under the same transaction. Any failed revalidation
        // rolls back the entire reconciliation, including the active flag.
        Execute(db,tx,"UPDATE backlog_cycles SET active=1 WHERE id=$id AND active=0",("$id",state.Id));
        var next=ApplyBacklogDecision(db,tx,state with {Phase="select"},project);
        if(next.Phase!="analysis" || next.Reason is not {Length:>500}) throw Conflict("Обоснование не восстановлено.");
        foreach(var phase in new[]{"in_progress","review","done"}) UpdateStatus(db,tx,ticket,phase,null,"manual");
        Event(db,tx,"backlog.reconciled",null,"steve",ticket,"Сохранённый ответ Сэма проверен без повторного запроса. Выбор восстановлен.","manual");
        return true;
    });

    internal BacklogCycle FinishBacklogPlan(BacklogCycle state,EngineeringProject project) =>
        Write((db,tx)=>ApplyBacklogDecision(db,tx,state,project));

    private static BacklogCycle ApplyBacklogDecision(SqliteConnection db,SqliteTransaction tx,BacklogCycle state,EngineeringProject project)
    {
        var sam=state.Phase=="select";
        var emp=Planner(state.Phase);
        using var cmd=Command(db,tx,"SELECT run_id,candidates FROM backlog_decisions WHERE cycle_id=$id AND employee=$emp",
            ("$id",state.Id),("$emp",emp));
        using var row=cmd.ExecuteReader();
        if(!row.Read()) throw Conflict("Решение не запрошено.");
        var runId=row.GetString(0);
        var candidates=JsonSerializer.Deserialize<TaskView[]>(row.GetString(1))!;
        row.Close();
        var run=FindRun(db,tx,runId);
        if(run.Status=="running") return state;
        BacklogCycle Stop(string reason) => SaveCycle(db,tx,state with { Phase="blocked",Note=reason });
        if(state.Phase=="plan" && run.Status=="failed" && FailedLeadPlan(db,tx,state))
        {
            var previous=SaveCycle(db,tx,state with {Phase="superseded",Note="Стив не получил подтверждённого плана."});
            return ReplaceLeadPlan(db,tx,previous);
        }
        if(state.Phase=="plan" && state.PreviousPlan is not null && run is {Status:"failed",Output:null,
             AgentId:"steve",RuntimeId:RuntimeBindings.Claude,Error:ClaudeCodeRuntimeAdapter.UnconfirmedTurn} &&
           CycleCandidates(db,tx,state) is [var current] && candidates is [var candidate] && current==candidate)
            return FinishItem(db,tx,state,current,"blocked","Нет подтверждения повторного плана Стива. Поставка не начата.");
        if(run.Status!="succeeded" || run.Output is null || run.AgentId!=emp ||
           run.RuntimeId!=RuntimeBindings.RuntimeIdForEmployee(emp) || !PlannerBound(db,tx,emp))
            return Stop($"Нет подтверждённого решения {emp} ({run.Status}). Повтора нет.");
        static string? Field(JsonElement data,string key,int max) =>
            data.TryGetProperty(key,out var f) && f.ValueKind==JsonValueKind.String && f.GetString()?.Trim() is {Length:>0} v &&
            v.Length<=max && !v.Any(c=>char.IsControl(c) && c is not ('\r' or '\n' or '\t'))
                ? v.ReplaceLineEndings(" ").Replace('\t',' ') : null;
        JsonElement data;
        try { data=JsonSerializer.Deserialize<JsonElement>(SourceResponseEnvelope.Unwrap(run.Output)); }
        catch(JsonException) { return Stop("Ошибка формата решения "+emp); }
        if(sam && SelectionHold(db,tx,state,candidates,data) is { } hold)
        {
            foreach(var phase in new[]{"review","done"}) UpdateStatus(db,tx,run.TaskId,phase,emp,RuntimeBindings.Origin(run.RuntimeId));
            var end=SaveCycle(db,tx,hold);
            if(end.Pending is not null && end.ParentId is not null &&
               Scalar(db,tx,"SELECT value FROM settings WHERE key='stop_queue'") as string!=end.Series &&
               NextRepair(db,tx,new BacklogCycle(Guid.NewGuid().ToString("N"),"select","",Now(),
                   Series:end.Series,Remaining:end.Remaining,Pending:end.Id)) is { } active)
                return InsertCycle(db,tx,active);
            return end;
        }
        var deferred=data.ValueKind==JsonValueKind.Object && !sam && state.Series is not null &&
            data.EnumerateObject().Count()==1 && Field(data,"blocked",2000) is not null;
        if(data.ValueKind!=JsonValueKind.Object || !deferred && data.EnumerateObject().Count()!=(sam || emp=="kitty"?2:emp=="squirry" || state.Phase=="resolve"?1:4))
            return Stop("Нет однозначного решения "+emp);
        var n=1;
        if(sam && (!data.TryGetProperty("number",out var choice) || choice.ValueKind!=JsonValueKind.Number ||
                   !choice.TryGetInt32(out n) || n<1 || n>candidates.Length)) return Stop("Сэм не выбрал доступную задачу.");
        var parent=candidates[n-1];
        if(!CycleCandidates(db,tx,state).Contains(parent) || (!sam && parent.Id!=state.ParentId) ||
           (parent.ProjectId is not null && ReadEngineeringTask(db,tx,parent.Id).Fingerprint!=ProjectFingerprint(project)))
            return Stop("Исходная карточка или проект изменились. Решение устарело.");
        if(deferred || emp=="kitty")
        {
            var decision=deferred ? "blocked" : Field(data,"decision",16);
            var why=Field(data,deferred?"blocked":"reason",3000);
            if(decision is not ("done" or "continue" or "blocked") || why is null ||
                !EngineeringCodeGateway.TryCodeBytes(why,out _,out _) || state.Series is null ||
                emp=="kitty" && !MergedSlice(db,tx,state)) return Stop("Нет решения по исходной задаче.");
            UpdateStatus(db,tx,run.TaskId,"review",emp,RuntimeBindings.Origin(run.RuntimeId));
            UpdateStatus(db,tx,run.TaskId,"done",emp,RuntimeBindings.Origin(run.RuntimeId));
            return FinishItem(db,tx,state,parent,decision,why);
        }
        if(state.Phase=="resolve")
        {
            if(data.EnumerateObject().Count()!=1 || Field(data,"resume",2000) is not string plan ||
               !EngineeringCodeGateway.TryCodeBytes(plan,out _,out _)) return Stop("Стив не подтвердил путь возврата.");
            return ResolveHold(db,tx,state,parent,run,plan);
        }
        BacklogCycle next;
        if(sam)
        {
            if(Field(data,"reason",4000) is not string reason) return Stop("Не подтверждено обоснование Сэма.");
            next=state with {Phase="analysis",ParentId=parent.Id,ParentTitle=parent.Title,Reason=reason,Retries=0,
                Note="Сэм выбрал «"+parent.Title+"». "+reason};
        }
        else if(emp=="squirry")
        {
            if(Field(data,"analysis",3000) is not string analysis || !EngineeringCodeGateway.TryCodeBytes(analysis,out _,out _))
                return Stop("Сквирри не подтвердил требования.");
            next=state with {Phase="plan",Analysis=analysis,Retries=0,Note="Сквирри передал анализ Стиву."};
        }
        else
        {
            var name=Field(data,"contract",60);
            if(state.Analysis is null || Field(data,"module",450) is not string module || !BacklogPrompt.ValidSelection(module,state.Inventory) ||
               !BacklogPrompt.ValidName(name) || Field(data,"title",150) is not string title ||
               Field(data,"criteria",2000) is not string criteria) return Stop("Стив не подтвердил допустимый объём и критерии.");
            if(state.Followup is {} scope && (scope.Module!=module || scope.Contract!=name))
                return Stop("План выходит за границы проверенной доработки.");
            if(state.Delivery?.Module is string exact && (module!=exact || state.Proof is null))
                return Stop("План не соответствует подтверждённому заданию.");
            var description=BacklogPrompt.Assignment(parent.Id,module,name!,criteria);
            if(state.Delivery?.Module!=null)
                description=$"""
                    Подзадача {parent.Id}. Критерии приёмки: {criteria}
                    {BacklogPrompt.DeliveryContext(state)}
                    Измени {module} и добавь исполняемый тест .NET 10. Обязательны ровно оба файла. LF, без зависимостей.
                    Сохрани сигнатуру. Тест с using VirtualOffice.Api; в глобальном пространстве, public sealed class {name} : IBacklogContract
                    с public void Verify(OfficeStore store, EngineeringProject project, Func<OfficeStore> reopen).
                    Интерфейс уже есть. Вызывай публичную функцию, при несоответствии бросай исключение. Без Main, инструментов,
                    reflection, файлов, процессов, сети, переменных окружения, секретов, кода инициализации и реальных данных.
                    Отчёт предназначен для пользователя, на русском языке. Хост сам печатает PASS backlog contract {name}.
                    """;

            if(state.Followup is {} replacement) description=replacement.Instructions+"\n"+description;
            if(description.Length>3900 || !EngineeringCodeGateway.TryCodeBytes(title,out _,out _) || !EngineeringCodeGateway.TryCodeBytes(description,out _,out _))
                return Stop("Описание не прошло проверку объёма или содержимого.");
            if(state.Delivery?.Kind!="policy") parent=UpdateStatus(db,tx,parent.Id,"in_progress",emp,"claude-code");
            var child=BindEngineeringTask(db,tx,InsertTask(db,tx,Guid.NewGuid().ToString("N"),title,
                description,"victor",parent.Priority),project);
            Event(db,tx,"task.assigned",emp,child.AssigneeId,child.Id,child.Title,"claude-code");
            next=state with { Phase="delivery",TaskId=child.Id,Module=module,ParentSnapshot=JsonSerializer.Serialize(parent),Contract=name,Retries=0,Note="Стив передал Виктору задачу «"+title+"»." };
        }
        UpdateStatus(db,tx,run.TaskId,"review",emp,RuntimeBindings.Origin(run.RuntimeId));
        UpdateStatus(db,tx,run.TaskId,"done",emp,RuntimeBindings.Origin(run.RuntimeId));
        return SaveCycle(db,tx,next);
    }

    // Re-queue the existing SHA only. The regular dispatcher checks the remote PR before
    // requesting a fresh independent verdict. There is no reuse of rejected review text.
    internal bool RetryBacklogReview(BacklogCycle state,EngineeringProject project) => Write((db,tx) =>
    {
        if(state.Phase is not ("delivery" or "blocked") || state.TaskId is not string id ||
           Scalar(db,tx,"SELECT snapshot FROM backlog_cycles ORDER BY rowid DESC LIMIT 1") is not string json ||
           JsonSerializer.Deserialize<BacklogCycle>(json)!=state ||
           Scalar(db,tx,"SELECT 1 FROM backlog_review_retries WHERE cycle_id=$id",("$id",state.Id)) is not null)
            return false;
        var code=RequireEngineeringCode(db,tx,id).View;
        if(!code.CorrectionEnabled || code.Rounds is {Length:>0} ||
           code.Review is not { Status:"blocked",RunId:string runId,Decision:null,ReviewId:null } pr ||
           pr.PrNumber!=state.PrNumber || code.Qa is {Length:>0} ||
           FindRun(db,tx,runId) is not {Status:"failed",Output:null,Fence:1,Attempt:1} failed ||
           failed.AgentId!=pr.ReviewerId || failed.Error!=pr.Error || failed.RuntimeId!=RuntimeBindings.RuntimeIdForEmployee(pr.ReviewerId))
            return false;
        CheckCodeReview(db,tx,project,pr);
        string? ticket=null;
        if(!state.Active)
        {
            if(state.Note!=pr.Error) return false;
            ticket=Scalar(db,tx,"""
                SELECT t.id FROM tasks t WHERE t.assignee_id='steve' AND t.status='backlog' AND t.title=$title AND t.description=$body
                  AND NOT EXISTS(SELECT 1 FROM work_items w WHERE w.task_id=t.id)
                  AND NOT EXISTS(SELECT 1 FROM engineering_tasks e WHERE e.task_id=t.id)
                  AND EXISTS(SELECT 1 FROM events e WHERE e.task_id=t.id AND e.type='task.assigned' AND e.from_agent_id='sam')
                """,("$title","Разобрать блокировку цикла "+state.Id[..8]),
                ("$body",$"Цикл {state.Id} · задача {id}\n{state.Note}")) as string;
            if(ticket is null) return false;
            Execute(db,tx,"UPDATE backlog_cycles SET active=1 WHERE id=$id AND active=0",("$id",state.Id));
        }
        Execute(db,tx,"""
            INSERT INTO backlog_review_retries(cycle_id,task_id,commit_sha,card_id,run_id,work_item_id,created_at)
            VALUES($cycle,$id,$sha,$card,$run,$work,$now)
            """,("$cycle",state.Id),("$id",id),("$sha",pr.CommitSha),("$card",failed.TaskId),
            ("$run",runId),("$work",failed.WorkItemId),("$now",Now()));
        using var update=Command(db,tx,"""
            UPDATE engineering_code_reviews SET status='queued',review_task_id=NULL,run_id=NULL,work_item_id=NULL,
                error=NULL,updated_at=$now WHERE task_id=$id AND commit_sha=$sha AND run_id=$run AND status='blocked'
            """,("$id",id),("$sha",pr.CommitSha),("$run",runId),("$now",Now()));
        if(update.ExecuteNonQuery()!=1) throw Conflict("Состояние ревью изменилось.");
        if(ticket is not null)
        {
            foreach(var phase in new[]{"in_progress","review","done"}) UpdateStatus(db,tx,ticket,phase,null,"manual");
            Event(db,tx,"backlog.review_requeued",null,pr.ReviewerId,ticket,"Сбой до решения. Назначено новое ревью без повторной публикации PR.","manual");
        }
        SaveCycle(db,tx,state with {Phase="delivery",Retries=0,
            Note=$"PR #{pr.PrNumber} · {pr.CommitSha[..8]}. Первое ревью не подтверждено. Назначена одна повторная проверка того же SHA."});
        return true;
    });

    internal BacklogCycle TransferBacklog(BacklogCycle state,EngineeringProject project) => Write((db,tx) =>
    {
        var parent=FindTask(db,tx,state.TaskId!);
        var code=RequireEngineeringCode(db,tx,parent.Id).View;
        if(state.FirstTaskId is not null || code is not {Status:"blocked", AuthorId:"victor", Changes:null, AppliedAt:null, Publication:null}
            || FindRun(db,tx,code.RunId) is not { Status:"timeout",Output:null } || parent.Status!="in_progress")
            throw Conflict("Передача разрешена только после тайм-аута без изменений.");
        var child=BindEngineeringTask(db,tx,InsertTask(db,tx,Guid.NewGuid().ToString("N"),parent.Title,
            $"Реализация по карточке {parent.Id}.\n"+parent.Description,"foxy",parent.Priority),project);
        return SaveCycle(db,tx,state with { TaskId=child.Id, FirstTaskId=parent.Id,Retries=0,
            Note="Виктор не успел вернуть код. Фокси получила те же критерии и область в отдельной копии." });
    });
}
