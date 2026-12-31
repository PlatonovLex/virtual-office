using System.Globalization;
using Microsoft.Data.Sqlite;

namespace VirtualOffice.Api;

public sealed partial class OfficeStore
{
    private const string WorkColumns = "id,task_id,assignee_id,status,fence,lease_expires_at,created_at,updated_at,note";

    /// <summary>Administrative queue only. No runtime calls, tools or task completion side effects.</summary>
    public WorkItemView[] WorkItems() => Write((connection, tx) =>
    {
        RecoverWorkItems(connection, tx, allRunning: false);
        return ReadWorkItems(connection, tx);
    });

    public WorkItemView QueueWork(QueueWorkRequest request)
    {
        var taskId = Required(request.TaskId, "taskId", 100);
        return Write((connection, tx) =>
        {
            var task = FindTask(connection, tx, taskId);
            if (task.ProjectId is not null || BacklogManaged(connection,tx,taskId) || IsAcceptanceCard(connection,tx,taskId) || IsQaCard(connection, tx, taskId))
                throw Conflict("Инженерная задача не может исполняться в текстовой очереди или DEMO.");
            if (IsOwnerChatTask(connection, tx, taskId)) throw Conflict("Личные сообщения отправляются только из чата.");
            if (IsTeamWorkTask(connection, tx, taskId)) throw Conflict("Совместная проработка не исполняется в обычной очереди.");
            var existing = Scalar(connection, tx, "SELECT id FROM work_items WHERE task_id=$task", ("$task", taskId)) as string;
            // A repeated request is idempotent even if the task was advanced meanwhile.
            if (existing is not null) return FindWorkItem(connection, tx, existing);
            if (task.Status == "done") throw Conflict("Завершённая задача не может быть поставлена в очередь.");
            var id = Guid.NewGuid().ToString("N");
            var now = Now();
            Execute(connection, tx, """
                INSERT INTO work_items(id,task_id,assignee_id,status,fence,created_at,updated_at)
                VALUES($id,$task,$assignee,'pending',0,$now,$now)
                """, ("$id", id), ("$task", taskId), ("$assignee", task.AssigneeId), ("$now", now));
            Event(connection, tx, "work.queued", null, task.AssigneeId, taskId, "Ручная постановка в очередь", "manual");
            return FindWorkItem(connection, tx, id);
        });
    }

    public WorkItemView ClaimWork(string id, ClaimWorkRequest request)
    {
        var fence = RequiredFence(request.ExpectedFence, "expectedFence");
        var duration = request.LeaseSeconds ?? 30;
        if (duration is < 1 or > 3600) throw Bad("leaseSeconds должен быть от 1 до 3600.");
        RecoverExpiredWork();
        return Write((connection, tx) =>
        {
            var item = FindWorkItem(connection, tx, id);
            if (IsEngineeringDocumentWork(connection, tx, id) || FindTask(connection, tx, item.TaskId).ProjectId is not null)
                throw Conflict("Инженерная задача недоступна для старой очереди.");
            if (IsOwnerChatWork(connection, tx, id)) throw Conflict("Личные сообщения исполняются только из чата.");
            if (IsTeamWorkItem(connection, tx, id)) throw Conflict("Аренда этапа совместной проработки принадлежит её оркестратору.");
            if (IsTeamContextProtected(connection, tx, item.AssigneeId))
                throw Conflict("Сотрудник участвует в активной совместной проработке. Дождитесь её завершения.");
            CheckFence(item, fence);
            if (item.Status != "pending") throw Conflict("Элемент очереди не ожидает исполнения.");
            if (FindTask(connection, tx, item.TaskId).Status == "done") throw Conflict("Задача уже завершена.");
            if (Scalar(connection, tx, "SELECT id FROM work_items WHERE assignee_id=$agent AND status='running'",
                ("$agent", item.AssigneeId)) is not null)
                throw Conflict("У сотрудника уже есть активная аренда.");
            var expires = DateTimeOffset.UtcNow.AddSeconds(duration).ToString("O", CultureInfo.InvariantCulture);
            return UpdateWorkItem(connection, tx, item, "running", checked(fence + 1), expires,
                null, "work.claimed", "Ручное получение аренды; AI не выполняется.");
        });
    }

    public WorkItemView FinishWork(string id, FinishWorkRequest request, bool blocked)
    {
        var fence = RequiredFence(request.Fence, "fence");
        var note = blocked ? Required(request.Note, "note", 4000) : Optional(request.Note, "note", 4000);
        RecoverExpiredWork();
        return Write((connection, tx) =>
        {
            var item = FindWorkItem(connection, tx, id);
            if (IsEngineeringDocumentWork(connection, tx, id) || FindTask(connection, tx, item.TaskId).ProjectId is not null)
                throw Conflict("Инженерная задача недоступна для старой очереди.");
            if (IsOwnerChatWork(connection, tx, id)) throw Conflict("Личные сообщения исполняются только из чата.");
            if (IsTeamWorkItem(connection, tx, id)) throw Conflict("Результат этапа определяется только фактическим запуском.");
            CheckFence(item, fence);
            if (item.Status != "running" || item.LeaseExpiresAt is null ||
                DateTimeOffset.Parse(item.LeaseExpiresAt, CultureInfo.InvariantCulture) <= DateTimeOffset.UtcNow)
                throw Conflict("Действующая аренда отсутствует.");
            if (Scalar(connection, tx, "SELECT id FROM agent_runs WHERE work_item_id=$id AND fence=$fence AND status='running'",
                ("$id", item.Id), ("$fence", item.Fence)) is not null)
                throw Conflict("Аренда принадлежит оркестратору; ручное завершение запрещено.");
            if (!blocked && IsConsultationWork(connection, tx, item.Id))
                throw Conflict("Ответ на консультацию фиксируется только фактическим запуском сотрудника.");
            return UpdateWorkItem(connection, tx, item, blocked ? "blocked" : "completed", fence, null,
                note.Length == 0 ? null : note, blocked ? "work.blocked" : "work.completed",
                blocked ? "Элемент очереди остановлен вручную" : "Элемент очереди закрыт вручную; статус задачи не изменён.");
        });
    }

    public WorkItemView RetryWork(string id, RetryWorkRequest request)
    {
        var fence = RequiredFence(request.ExpectedFence, "expectedFence");
        return Write((connection, tx) =>
        {
            var item = FindWorkItem(connection, tx, id);
            if (IsEngineeringDocumentWork(connection, tx, id) || FindTask(connection, tx, item.TaskId).ProjectId is not null)
                throw Conflict("Инженерная задача недоступна для старой очереди.");
            if (IsOwnerChatWork(connection, tx, id)) throw Conflict("Личные сообщения не повторяются автоматически или через очередь.");
            if (IsTeamWorkItem(connection, tx, id)) throw Conflict("Этап совместной проработки нельзя повторять через очередь.");
            CheckFence(item, fence);
            if (item.Status != "blocked") throw Conflict("Повтор доступен только для заблокированного элемента.");
            if (FindTask(connection, tx, item.TaskId).Status == "done") throw Conflict("Задача уже завершена.");
            return UpdateWorkItem(connection, tx, item, "pending", checked(fence + 1), null, null,
                "work.retried", "Элемент очереди возвращён в ожидание вручную.");
        });
    }

    private void RecoverExpiredWork() => Write((connection, tx) =>
    {
        RecoverWorkItems(connection, tx, allRunning: false);
        return true;
    });

    private static void RecoverWorkItems(SqliteConnection connection, SqliteTransaction tx, bool allRunning)
    {
        var abandoned = new List<WorkItemView>();
        using (var command = Command(connection, tx, $"""
            SELECT {WorkColumns} FROM work_items
            WHERE status='running' AND ($all=1 OR lease_expires_at <= $now)
            ORDER BY rowid
            """, ("$all", allRunning ? 1 : 0), ("$now", Now())))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) abandoned.Add(ReadWorkItem(reader));
        foreach (var item in abandoned)
        {
            var reason = allRunning ? "Перезапуск локального сервера" : "Истечение аренды";
            var origin = InterruptRunForLease(connection, tx, item, reason) ?? "manual";
            var live = origin is "claude-code" or "codex-cli";
            var note = live ? reason + ": исход внешнего запуска неизвестен, автоматический повтор запрещён." : reason;
            _ = UpdateWorkItem(connection, tx, item, live ? "blocked" : "pending", checked(item.Fence + 1), null, note,
                live ? "work.blocked" : "work.recovered", note + ": прежний fence недействителен.", origin);
            var workflowId = Scalar(connection, tx, "SELECT workflow_id FROM team_workflow_steps WHERE work_item_id=$id",
                ("$id", item.Id)) as string;
            if (workflowId is not null)
                _ = BlockTeamWorkInTransaction(connection, tx, workflowId, "interrupted");
            var productId = Scalar(connection, tx, "SELECT workflow_id FROM product_workflow_steps WHERE work_item_id=$id",
                ("$id", item.Id)) as string;
            if (productId is not null)
                _ = BlockProductWorkInTransaction(connection, tx, productId, "interrupted");
            var revisionId = Scalar(connection, tx, "SELECT revision_id FROM product_revision_steps WHERE work_item_id=$id",
                ("$id", item.Id)) as string;
            if (revisionId is not null)
                _ = BlockProductRevisionInTransaction(connection, tx, revisionId, "interrupted");
            BlockEngineeringDocumentForWork(connection, tx, item.Id, EngineeringDocumentInterrupted);
        }
    }

    private static WorkItemView UpdateWorkItem(SqliteConnection connection, SqliteTransaction tx, WorkItemView item,
        string status, long fence, string? expires, string? note, string eventType, string eventText, string origin = "manual")
    {
        var now = Now();
        using var cmd = Command(connection, tx, """
            UPDATE work_items SET status=$status, fence=$fence, lease_expires_at=$expires,
                note=$note, updated_at=$now
            WHERE id=$id AND fence=$previous AND status=$previousStatus
            """, ("$status", status), ("$fence", fence), ("$expires", expires), ("$note", note),
            ("$now", now), ("$id", item.Id), ("$previous", item.Fence), ("$previousStatus", item.Status));
        if (cmd.ExecuteNonQuery() != 1) throw Conflict("Элемент очереди уже изменён.");
        Event(connection, tx, eventType, null, item.AssigneeId, item.TaskId, eventText, origin);
        return item with { Status = status, Fence = fence, LeaseExpiresAt = expires, Note = note, UpdatedAt = now };
    }

    private static WorkItemView FindWorkItem(SqliteConnection connection, SqliteTransaction tx, string id)
    {
        using var cmd = Command(connection, tx, $"SELECT {WorkColumns} FROM work_items WHERE id=$id", ("$id", id));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadWorkItem(reader) : throw new OfficeApiException(404, "Элемент очереди не найден.");
    }

    private static WorkItemView[] ReadWorkItems(SqliteConnection connection, SqliteTransaction tx)
    {
        using var cmd = Command(connection, tx, $"""
            SELECT {WorkColumns} FROM work_items
            WHERE id NOT IN (SELECT work_item_id FROM owner_chat_turns)
                AND NOT EXISTS(SELECT 1 FROM team_workflow_steps s WHERE s.work_item_id=work_items.id)
                AND NOT EXISTS(SELECT 1 FROM product_workflow_steps s WHERE s.work_item_id=work_items.id)
                AND NOT EXISTS(SELECT 1 FROM product_revision_steps s WHERE s.work_item_id=work_items.id)
                AND NOT EXISTS(SELECT 1 FROM engineering_document_runs d WHERE d.work_item_id=work_items.id)
                AND NOT EXISTS(SELECT 1 FROM engineering_document_reviews d WHERE d.work_item_id=work_items.id)
                AND NOT EXISTS(SELECT 1 FROM engineering_pr_reviews d WHERE d.work_item_id=work_items.id)
                AND NOT EXISTS(SELECT 1 FROM engineering_code_reviews d WHERE d.work_item_id=work_items.id)
                AND NOT EXISTS(SELECT 1 FROM backlog_review_retries d WHERE d.work_item_id=work_items.id)
                AND NOT EXISTS(SELECT 1 FROM engineering_code_rounds d WHERE d.work_item_id=work_items.id)
                AND NOT EXISTS(SELECT 1 FROM engineering_pr_review_retries d WHERE d.prior_work_item_id=work_items.id)
                AND NOT EXISTS(SELECT 1 FROM engineering_document_revisions d WHERE d.victor_work_item_id=work_items.id OR d.steve_work_item_id=work_items.id)
                AND NOT EXISTS(SELECT 1 FROM engineering_revision_author_retries d WHERE d.previous_victor_work_item_id=work_items.id)
            ORDER BY rowid
            """);
        using var reader = cmd.ExecuteReader();
        var result = new List<WorkItemView>();
        while (reader.Read()) result.Add(ReadWorkItem(reader));
        return result.ToArray();
    }

    private static WorkItemView ReadWorkItem(SqliteDataReader reader) => new(reader.GetString(0), reader.GetString(1),
        reader.GetString(2), reader.GetString(3), reader.GetInt64(4), NullableString(reader, 5), reader.GetString(6),
        reader.GetString(7), NullableString(reader, 8));

    private static long RequiredFence(long? fence, string name) => fence is not null and >= 0
        ? fence.Value : throw Bad($"Поле {name} обязательно и не может быть отрицательным.");

    private static void CheckFence(WorkItemView item, long expected)
    {
        if (item.Fence != expected) throw Conflict($"Fence устарел: текущий fence {item.Fence}.");
    }

    private static OfficeApiException Conflict(string message) => new(409, message);
}
