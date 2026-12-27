using Microsoft.Data.Sqlite;

namespace VirtualOffice.Api;

public sealed partial class OfficeStore
{
    private static readonly HashSet<string> ContextKinds = new(StringComparer.Ordinal)
        { "note", "checkpoint", "decision" };

    public AgentContextView Context(string agentId)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction(deferred: true);
            var context = ReadContext(connection, tx, agentId);
            tx.Commit();
            return context;
        }
    }

    public AgentContextView AppendContext(string agentId, AppendContextRequest request)
    {
        var kind = Required(request.Kind, "kind", 100);
        if (!ContextKinds.Contains(kind)) throw Bad("Неизвестный тип записи контекста.");
        var text = Required(request.Text, "text", 4000);
        var taskId = string.IsNullOrWhiteSpace(request.TaskId) ? null : Required(request.TaskId, "taskId", 100);
        if (request.ExpectedRevision is null or < 0) throw Bad("expectedRevision обязателен и не может быть отрицательным.");
        return Write((connection, tx) =>
        {
            if ((taskId is not null && IsTeamWorkTask(connection, tx, taskId)) || IsTeamContextProtected(connection, tx, agentId))
                throw Conflict("Контекст активной совместной проработки не редактируется вручную.");
            AppendContextEntry(connection, tx, agentId, kind, text, taskId, "manual", request.ExpectedRevision);
            return ReadContext(connection, tx, agentId);
        });
    }

    private static string FindContextId(SqliteConnection connection, SqliteTransaction tx, string agentId) =>
        Scalar(connection, tx, "SELECT context_id FROM agents WHERE id=$id", ("$id", agentId)) as string
            ?? throw new OfficeApiException(404, "Сотрудник не найден.");

    private static AgentContextView ReadContext(SqliteConnection connection, SqliteTransaction tx, string agentId)
    {
        var contextId = FindContextId(connection, tx, agentId);
        using var cmd = Command(connection, tx, """
            SELECT id,kind,text,created_at,task_id,origin,revision
            FROM context_entries WHERE agent_id=$agent ORDER BY revision
            """, ("$agent", agentId));
        using var reader = cmd.ExecuteReader();
        var entries = new List<AgentContextEntryView>();
        long revision = 0;
        while (reader.Read())
        {
            revision = reader.GetInt64(6);
            entries.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                NullableString(reader, 4), reader.GetString(5), revision));
        }
        return new(agentId, contextId, revision, entries.ToArray());
    }

    // expectedRevision == null is reserved for internal runtime writes. Public appends always compare revisions.
    private static void AppendContextEntry(SqliteConnection connection, SqliteTransaction tx, string agentId,
        string kind, string text, string? taskId, string origin, long? expectedRevision)
    {
        _ = FindContextId(connection, tx, agentId);
        var revision = (long)(Scalar(connection, tx,
            "SELECT COALESCE(MAX(revision),0) FROM context_entries WHERE agent_id=$id", ("$id", agentId)) ?? 0L);
        if (expectedRevision is not null && expectedRevision.Value != revision)
            throw new OfficeApiException(409, $"Контекст уже изменён: текущая ревизия {revision}.");
        if (taskId is not null) _ = FindTask(connection, tx, taskId);
        var nextRevision = checked(revision + 1);
        Execute(connection, tx, """
            INSERT INTO context_entries(id,agent_id,revision,kind,text,task_id,created_at,origin)
            VALUES($id,$agent,$revision,$kind,$text,$task,$now,$origin)
            """, ("$id", Guid.NewGuid().ToString("N")), ("$agent", agentId), ("$revision", nextRevision),
            ("$kind", kind), ("$text", text), ("$task", taskId), ("$now", Now()), ("$origin", origin));
        // Shared office journal discloses only that the revision exists, never the private context text.
        Event(connection, tx, "context.entry.saved", null, agentId, taskId,
            $"{kind}, rev. {nextRevision}", origin);
    }
}
