using Microsoft.Data.Sqlite;

namespace VirtualOffice.Api;

public sealed partial class OfficeStore
{
    private static ConsultationView[] ReadConsultations(SqliteConnection connection, SqliteTransaction tx)
    {
        using var cmd = Command(connection, tx, """
            SELECT c.id,c.source_run_id,c.source_task_id,c.from_agent_id,c.to_agent_id,c.question,c.origin,c.status,c.created_at,
                   c.reply_task_id,c.reply_work_item_id,w.status,c.reply_run_id,r.runtime_id,r.output,c.continued_at
            FROM consultations c LEFT JOIN work_items w ON w.id=c.reply_work_item_id
            LEFT JOIN agent_runs r ON r.id=c.reply_run_id ORDER BY c.rowid
            """);
        using var reader = cmd.ExecuteReader();
        var result = new List<ConsultationView>();
        while (reader.Read()) result.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
            reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7), reader.GetString(8),
            NullableString(reader, 9), NullableString(reader, 10), NullableString(reader, 11), NullableString(reader, 12),
            reader.IsDBNull(13) ? null : RuntimeBindings.Origin(reader.GetString(13)), NullableString(reader, 14), NullableString(reader, 15)));
        return result.ToArray();
    }

    private static ConsultationView FindConsultation(SqliteConnection connection, SqliteTransaction tx, string id) =>
        ReadConsultations(connection, tx).FirstOrDefault(x => x.Id == id) ?? throw new OfficeApiException(404, "Консультация не найдена.");

    private static bool IsConsultationWork(SqliteConnection connection, SqliteTransaction tx, string workItemId) =>
        Scalar(connection, tx, "SELECT id FROM consultations WHERE reply_work_item_id=$id", ("$id", workItemId)) is not null;

    public ConsultationView ContinueConsultation(string id) => Write((connection, tx) =>
    {
        var c = FindConsultation(connection, tx, id);
        if (c.ContinuedAt is not null) return c;
        if (c.Status != "answered" || c.ReplyOrigin is not ("claude-code" or "codex-cli"))
            throw Conflict("Продолжение доступно после реального ответа.");
        var source = FindRun(connection, tx, c.SourceRunId);
        if (IsOwnerChatWork(connection, tx, source.WorkItemId)) throw Conflict("Продолжите личный разговор новым сообщением.");
        var work = FindWorkItem(connection, tx, source.WorkItemId);
        var task = FindTask(connection, tx, source.TaskId);
        if (!RuntimeBindings.IsLive(source.RuntimeId) || work.Status != "completed" || task.Status == "done" ||
            work.AssigneeId != source.AgentId || task.AssigneeId != source.AgentId ||
            ReadExecutionAgent(connection, tx, source.AgentId, task.Id).RuntimeId != source.RuntimeId ||
            (Scalar(connection, tx, "SELECT id FROM agent_runs WHERE work_item_id=$work ORDER BY attempt DESC LIMIT 1", ("$work", work.Id)) as string) != source.Id)
            throw Conflict("Исходная работа уже изменена; продолжение безопаснее создать вручную.");
        _ = UpdateWorkItem(connection, tx, work, "pending", checked(work.Fence + 1), null,
            "Продолжение после консультации; требуется явный запуск.", "work.queued", "Продолжение после консультации.", "manual");
        Execute(connection, tx, "UPDATE consultations SET continued_at=$now WHERE id=$id", ("$now", Now()), ("$id", id));
        return FindConsultation(connection, tx, id);
    });

    public ConsultationView ProposeConsultation(ProposeConsultationRequest request)
    {
        var runId = Required(request.SourceRunId, "sourceRunId", 100);
        var recipient = Required(request.ToAgentId, "toAgentId", 100);
        var question = Required(request.Question, "question", 1000);
        return Write((connection, tx) =>
        {
            var run = FindRun(connection, tx, runId);
            if (IsEngineeringDocumentWork(connection, tx, run.WorkItemId) || FindTask(connection, tx, run.TaskId).ProjectId is not null)
                throw Conflict("Инженерная задача недоступна для консультации через старую очередь.");
            if (IsTeamWorkItem(connection, tx, run.WorkItemId))
                throw Conflict("Совместная проработка ограничена тремя согласованными этапами.");
            if (run.Status != "succeeded" || IsConsultationWork(connection, tx, run.WorkItemId))
                throw Conflict("Консультация доступна только для успешного исходного запуска; вложенные консультации запрещены.");
            if (recipient == run.AgentId) throw Bad("Нельзя консультироваться с собой.");
            EnsureAgent(connection, tx, recipient);
            var existing = ReadConsultations(connection, tx).FirstOrDefault(x => x.SourceRunId == runId);
            if (existing is not null)
            {
                if (existing.ToAgentId == recipient && existing.Question == question) return existing;
                throw Conflict("Для этого запуска уже есть консультация.");
            }
            return InsertConsultation(connection, tx, run, recipient, question, "manual");
        });
    }

    private static ConsultationView InsertConsultation(SqliteConnection connection, SqliteTransaction tx, RuntimeRunView run,
        string recipient, string question, string origin)
    {
        var id = Guid.NewGuid().ToString("N");
        Execute(connection, tx, """
            INSERT INTO consultations(id,source_run_id,source_task_id,from_agent_id,to_agent_id,question,origin,status,created_at)
            VALUES($id,$run,$task,$from,$to,$question,$origin,'proposed',$now)
            """, ("$id", id), ("$run", run.Id), ("$task", run.TaskId), ("$from", run.AgentId), ("$to", recipient),
            ("$question", question), ("$origin", origin), ("$now", Now()));
        // No recipient movement or message until the operator approves the actual question.
        Event(connection, tx, "consultation.proposed", run.AgentId, null, run.TaskId,
            "Предложена консультация. Ожидается подтверждение.", origin);
        return FindConsultation(connection, tx, id);
    }

    public ConsultationView DecideConsultation(string id, bool approved) => Write((connection, tx) =>
    {
        var item = FindConsultation(connection, tx, id);
        if (item.Status != "proposed")
        {
            if ((approved && item.Status is "awaiting_reply" or "answered") || (!approved && item.Status == "declined")) return item;
            throw Conflict("По консультации уже принято решение.");
        }
        if (!approved)
        {
            Execute(connection, tx, "UPDATE consultations SET status='declined' WHERE id=$id", ("$id", id));
            Event(connection, tx, "consultation.declined", null, item.FromAgentId, item.SourceTaskId, "Консультация отклонена владельцем.", "manual");
            return FindConsultation(connection, tx, id);
        }
        var source = FindTask(connection, tx, item.SourceTaskId);
        var task = InsertTask(connection, tx, Guid.NewGuid().ToString("N"), Bound("Консультация: " + source.Title, 200),
            $"Вопрос от {item.FromAgentId} по задаче «{source.Title}» (источник: {item.Origin}).\n{item.Question}\nОтветь по существу; укажи ограничения данных. Это консультация, не приёмка исходной задачи.",
            item.ToAgentId, source.Priority);
        var work = Guid.NewGuid().ToString("N");
        var now = Now();
        Execute(connection, tx, """
            INSERT INTO work_items(id,task_id,assignee_id,status,fence,created_at,updated_at)
            VALUES($id,$task,$agent,'pending',0,$now,$now)
            """, ("$id", work), ("$task", task.Id), ("$agent", item.ToAgentId), ("$now", now));
        Execute(connection, tx, """
            UPDATE consultations SET status='awaiting_reply',reply_task_id=$task,reply_work_item_id=$work WHERE id=$id
            """, ("$task", task.Id), ("$work", work), ("$id", id));
        // Only the explicitly approved question crosses the employee boundary, not their whole context.
        InsertMessage(connection, tx, item.FromAgentId, item.ToAgentId, item.Question, item.SourceTaskId,
            "consultation.requested", item.Origin);
        Event(connection, tx, "work.queued", null, item.ToAgentId, task.Id, "Консультация поставлена в очередь владельцем.", "manual");
        return FindConsultation(connection, tx, id);
    });

    private static void ProcessConsultationResult(SqliteConnection connection, SqliteTransaction tx, RuntimeRunView run,
        ConsultationProposal? proposal, string output)
    {
        var replyId = Scalar(connection, tx, "SELECT id FROM consultations WHERE reply_work_item_id=$work AND status='awaiting_reply'",
            ("$work", run.WorkItemId)) as string;
        if (replyId is not null)
        {
            var item = FindConsultation(connection, tx, replyId);
            if (item.ToAgentId != run.AgentId) throw Conflict("Ответ получен от другого сотрудника.");
            var origin = RuntimeBindings.Origin(run.RuntimeId);
            InsertMessage(connection, tx, run.AgentId, item.FromAgentId, output, item.SourceTaskId, "consultation.answered", origin);
            AppendContextEntry(connection, tx, item.FromAgentId, "note", Bound($"Ответ на консультацию от {run.AgentId} ({origin}):\n{output}", 4000),
                item.SourceTaskId, origin, null);
            Execute(connection, tx, "UPDATE consultations SET status='answered',reply_run_id=$run WHERE id=$id",
                ("$run", run.Id), ("$id", item.Id));
            return;
        }
        // Structured suggestions are untrusted: validate recipient/length; malformed optional output does not dispatch work.
        if (RuntimeBindings.IsLive(run.RuntimeId) && proposal is not null &&
            proposal.Question.Trim().Length is >= 1 and <= 1000 && proposal.ToAgentId != run.AgentId &&
            Scalar(connection, tx, "SELECT id FROM agents WHERE id=$id", ("$id", proposal.ToAgentId)) is not null)
            InsertConsultation(connection, tx, run, proposal.ToAgentId, proposal.Question.Trim(), RuntimeBindings.Origin(run.RuntimeId));
    }
}
