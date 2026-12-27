using Microsoft.Data.Sqlite;

namespace VirtualOffice.Api;

public sealed partial class OfficeStore
{
    internal static string NormalizeOwnerChatId(string? value)
    {
        if (!Guid.TryParse(value, out var parsed) || parsed == Guid.Empty)
            throw Bad("Некорректный идентификатор сообщения.");
        return parsed.ToString("N");
    }

    private static bool IsOwnerChatWork(SqliteConnection connection, SqliteTransaction tx, string id) =>
        Scalar(connection, tx, "SELECT id FROM owner_chat_turns WHERE work_item_id=$id", ("$id", id)) is not null;
    private static bool IsOwnerChatTask(SqliteConnection connection, SqliteTransaction tx, string id) =>
        Scalar(connection, tx, "SELECT id FROM owner_chat_turns WHERE task_id=$id", ("$id", id)) is not null;

    private static OwnerChatTurnView[] ReadOwnerChatTurns(SqliteConnection connection, SqliteTransaction tx)
    {
        using var cmd = Command(connection, tx, """
            SELECT c.id,c.agent_id,c.text,c.created_at,
                   COALESCE(r.status,CASE WHEN w.status='blocked' THEN 'interrupted' ELSE w.status END),
                   c.task_id,r.id,r.output,r.runtime_id,
                   COALESCE(r.error,CASE WHEN w.status='blocked' THEN w.note ELSE NULL END),r.finished_at
            FROM owner_chat_turns c JOIN work_items w ON w.id=c.work_item_id
            LEFT JOIN agent_runs r ON r.id=(SELECT id FROM agent_runs WHERE work_item_id=w.id ORDER BY attempt DESC LIMIT 1)
            ORDER BY c.rowid
            """);
        using var reader = cmd.ExecuteReader();
        var results = new List<OwnerChatTurnView>();
        while (reader.Read()) results.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
            reader.GetString(4), reader.GetString(5), NullableString(reader, 6), NullableString(reader, 7),
            reader.IsDBNull(8) ? null : RuntimeBindings.Origin(reader.GetString(8)), NullableString(reader, 9), NullableString(reader, 10)));
        return results.ToArray();
    }

    internal OwnerChatTurnView OwnerChatTurn(string agentId, string id)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction(deferred: true);
            var turn = ReadOwnerChatTurns(connection, tx).FirstOrDefault(t => t.Id == id && t.AgentId == agentId)
                ?? throw new OfficeApiException(404, "Сообщение не найдено.");
            tx.Commit();
            return turn;
        }
    }

    // The caller holds the orchestrator dispatch gate; creation is idempotent before any provider call.
    internal (string WorkItemId, bool Created) CreateOwnerChat(string agentId, OwnerChatRequest request, string expectedRuntime)
    {
        var id = NormalizeOwnerChatId(request.ClientTurnId);
        var text = Required(request.Text, "text", 3000);
        RecoverExpiredWork();
        return Write((connection, tx) =>
        {
            var existing = ReadOwnerChatTurns(connection, tx).FirstOrDefault(t => t.Id == id);
            if (existing is not null)
            {
                if (existing.AgentId != agentId || existing.Text != text) throw Conflict("Идентификатор сообщения уже использован.");
                var oldWork = (string)Scalar(connection, tx, "SELECT work_item_id FROM owner_chat_turns WHERE id=$id", ("$id", id))!;
                return (oldWork, false);
            }
            var employee = ReadExecutionAgent(connection, tx, agentId, null);
            if (!RuntimeBindings.IsLive(expectedRuntime) || employee.RuntimeId != expectedRuntime || RuntimeBindings.Employee(expectedRuntime) != employee.Id)
                throw Conflict("Сотрудник пока не подключён к реальному AI.");
            if (Scalar(connection, tx, "SELECT id FROM work_items WHERE assignee_id=$agent AND status='running'", ("$agent", agentId)) is not null)
                throw Conflict("Сотрудник занят. Попробуйте после завершения текущего ответа.");
            var task = InsertTask(connection, tx, Guid.NewGuid().ToString("N"), "Личный разговор с владельцем", text, agentId, "medium");
            var work = Guid.NewGuid().ToString("N");
            var now = Now();
            Execute(connection, tx, """
                INSERT INTO work_items(id,task_id,assignee_id,status,fence,created_at,updated_at)
                VALUES($id,$task,$agent,'pending',0,$now,$now)
                """, ("$id", work), ("$task", task.Id), ("$agent", agentId), ("$now", now));
            Execute(connection, tx, """
                INSERT INTO owner_chat_turns(id,agent_id,text,created_at,task_id,work_item_id)
                VALUES($id,$agent,$text,$now,$task,$work)
                """, ("$id", id), ("$agent", agentId), ("$text", text), ("$now", now), ("$task", task.Id), ("$work", work));
            AppendContextEntry(connection, tx, agentId, "note", "Владелец: " + text, null, "manual", null);
            Event(connection, tx, "chat.received", null, agentId, task.Id, "Получено личное сообщение владельца.", "manual");
            return (work, true);
        });
    }
}
