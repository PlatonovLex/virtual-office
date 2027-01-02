using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace VirtualOffice.Api;

public sealed partial class OfficeStore
{
    // Fingerprint a canonical, server-registered project rather than trusting paths or
    // refs submitted by a client. Keep raw configuration out of the task database/API.
    private static string ProjectFingerprint(EngineeringProject project) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[]
        {
            project.Id, project.RepositoryPath, project.RemoteUrl, project.BaseBranch
        })))).ToLowerInvariant();

    private static TaskView BindEngineeringTask(SqliteConnection connection, SqliteTransaction tx,
        TaskView task, EngineeringProject project)
    {
        var now = Now();
        Execute(connection, tx, """
            INSERT INTO engineering_tasks(task_id,project_id,project_fingerprint,state,created_at,updated_at)
            VALUES($task,$project,$fingerprint,'not_prepared',$now,$now)
            """, ("$task", task.Id), ("$project", project.Id),
            ("$fingerprint", ProjectFingerprint(project)), ("$now", now));
        Event(connection, tx, "engineering.task.bound", null, task.AssigneeId, task.Id,
            "Инженерная задача связана с зарегистрированным проектом.", "manual");
        return task with { ProjectId = project.Id, WorkspaceState = "not_prepared" };
    }

    // Existing PM proposals stay traceable to their original run and task ID. The owner may
    // clarify an untouched backlog item and attach it to the registered repository exactly once.
    // No provider call, shell, workspace reservation, assignment or status change is implied.
    internal TaskView BindExistingEngineeringTask(string taskId, EngineeringProject project,
        string expectedUpdatedAt, string title, string amendment)
    {
        taskId = Required(taskId, "taskId", 100);
        expectedUpdatedAt = Required(expectedUpdatedAt, "expectedUpdatedAt", 64);
        title = Required(title, "title", 200);
        amendment = Required(amendment, "amendment", 1500);
        if (!IsLowerHex(taskId, 32) || taskId == DemoTaskId)
            throw Bad("Укажите настоящую карточку backlog.");
        var suffix = "\n\nУточнение владельца:\n" + amendment;
        return Write((connection, tx) =>
        {
            var task = FindTask(connection, tx, taskId);
            if (task.ProjectId is not null)
            {
                var (_, fingerprint) = ReadEngineeringTask(connection, tx, taskId);
                if (task.ProjectId == project.Id && fingerprint == ProjectFingerprint(project) &&
                    task.Title == title && task.Description.EndsWith(suffix, StringComparison.Ordinal))
                    return task; // Exact applied intent; do not repeat update or add another event.
                throw Conflict("Карточка уже привязана к проекту; изменить её этим действием нельзя.");
            }
            var role = Scalar(connection, tx, "SELECT role FROM agents WHERE id=$agent", ("$agent", task.AssigneeId)) as string;
            if (BacklogManaged(connection,tx,taskId) || IsQaCard(connection, tx, taskId) || !string.Equals(task.UpdatedAt, expectedUpdatedAt, StringComparison.Ordinal) || task.Status != "backlog" ||
                role is not ("Developer" or "Tech Lead") || IsOwnerChatTask(connection, tx, taskId) ||
                IsTeamWorkTask(connection, tx, taskId) ||
                Scalar(connection, tx, "SELECT id FROM work_items WHERE task_id=$task", ("$task", taskId)) is not null)
                throw Conflict("Привязка допустима только для неизменённой задачи backlog разработчика или техлида без начатого выполнения.");
            var description = task.Description + suffix;
            if (description.Length > 4000) throw Bad("Описание с уточнением превышает 4000 символов.");
            var now = Now();
            Execute(connection, tx, "UPDATE tasks SET title=$title,description=$description,updated_at=$now WHERE id=$id",
                ("$title", title), ("$description", description), ("$now", now), ("$id", taskId));
            Event(connection, tx, "engineering.task.clarified", null, task.AssigneeId, taskId,
                $"Владелец уточнил исходную задачу «{task.Title}»: {amendment}", "manual");
            return BindEngineeringTask(connection, tx, task with { Title = title, Description = description, UpdatedAt = now }, project);
        });
    }

    public EngineeringTaskView GetEngineeringTask(string taskId)
    {
        taskId = Required(taskId, "taskId", 100);
        lock (_gate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction(deferred: true);
            var task = ReadEngineeringTask(connection, tx, taskId).Task;
            tx.Commit();
            return task;
        }
    }

    private static (EngineeringTaskView Task, string Fingerprint) ReadEngineeringTask(
        SqliteConnection connection, SqliteTransaction tx, string taskId)
    {
        using var command = Command(connection, tx, """
            SELECT t.id,e.project_id,t.assignee_id,t.status,e.state,e.workspace_id,e.workspace_assignee_id,
                e.branch,e.base_commit,e.error,e.project_fingerprint
            FROM engineering_tasks e JOIN tasks t ON t.id=e.task_id WHERE t.id=$task
            """, ("$task", taskId));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new OfficeApiException(404, "Инженерная задача не найдена.");
        return (new EngineeringTaskView(reader.GetString(0), reader.GetString(1), reader.GetString(2),
            reader.GetString(3), reader.GetString(4), NullableString(reader, 5), NullableString(reader, 6),
            NullableString(reader, 7), NullableString(reader, 8), NullableString(reader, 9)), reader.GetString(10));
    }

    // An engineering task never shares a legacy textual work item or hidden owner-chat turn.
    private static string? WorkspacePolicyError(SqliteConnection connection, SqliteTransaction tx,
        EngineeringTaskView task)
    {
        if (!IsLowerHex(task.TaskId, 32)) return "Недопустимый идентификатор инженерной задачи.";
        var role = Scalar(connection, tx, "SELECT role FROM agents WHERE id=$agent", ("$agent", task.AssigneeId)) as string;
        if (role is not ("Developer" or "Tech Lead"))
            return "Рабочее пространство доступно только разработчику или техлиду.";
        if (task.TaskStatus is not ("backlog" or "in_progress"))
            return "Подготовка рабочего пространства допустима только для задачи в очереди или в работе.";
        if (IsOwnerChatTask(connection, tx, task.TaskId) ||
            Scalar(connection, tx, "SELECT id FROM work_items WHERE task_id=$task", ("$task", task.TaskId)) is not null)
            return "Личная переписка и текстовая очередь несовместимы с инженерной задачей.";
        if (task.WorkspaceAssigneeId is not null && task.WorkspaceAssigneeId != task.AssigneeId)
            return "Исполнитель задачи изменился; рабочее пространство нельзя передавать автоматически.";
        return null;
    }

    public EngineeringWorkspaceReservation ReserveEngineeringWorkspace(string taskId, EngineeringProject project)
    {
        taskId = Required(taskId, "taskId", 100);
        ArgumentNullException.ThrowIfNull(project);
        return Write((connection, tx) =>
        {
            var (task, fingerprint) = ReadEngineeringTask(connection, tx, taskId);
            if (!string.Equals(project.Id, task.ProjectId, StringComparison.Ordinal) ||
                !string.Equals(ProjectFingerprint(project), fingerprint, StringComparison.Ordinal))
                throw Conflict("Конфигурация проекта задачи изменилась; подготовка рабочего пространства запрещена.");
            if (Scalar(connection,tx,"SELECT 1 FROM backlog_cycles WHERE active=1 AND parent_id=$id",("$id",taskId)) is not null)
                throw Conflict("Родительская задача уже зарезервирована очередью.");
            if (WorkspacePolicyError(connection, tx, task) is string policyError) throw Conflict(policyError);
            // Duplicate requests—including blocked or still preparing—never create another
            // reservation. Only the request which durably reserved it may provision files.
            if (task.WorkspaceState != "not_prepared") return new EngineeringWorkspaceReservation(task, false);
            var workspaceId = Guid.NewGuid().ToString("N");
            Execute(connection, tx, """
                UPDATE engineering_tasks SET state='preparing',workspace_id=$workspace,workspace_assignee_id=$agent,
                    updated_at=$now WHERE task_id=$task AND state='not_prepared'
                """, ("$workspace", workspaceId), ("$agent", task.AssigneeId), ("$now", Now()), ("$task", task.TaskId));
            Event(connection, tx, "engineering.workspace.reserved", null, task.AssigneeId, task.TaskId,
                "Зарезервировано рабочее пространство; подготовка ещё не завершена.", "manual");
            return new EngineeringWorkspaceReservation(ReadEngineeringTask(connection, tx, taskId).Task, true);
        });
    }

    public EngineeringTaskView FinishEngineeringWorkspace(string taskId, string workspaceId, bool success,
        string? branch, string? baseCommit, string? error)
    {
        taskId = Required(taskId, "taskId", 100);
        if (!IsLowerHex(workspaceId, 32)) throw Conflict("Недопустимый идентификатор резерва рабочего пространства.");
        return Write((connection, tx) =>
        {
            var task = ReadEngineeringTask(connection, tx, taskId).Task;
            if (task.WorkspaceState != "preparing" || task.WorkspaceId != workspaceId)
                throw Conflict("Резерв рабочего пространства отсутствует или больше не ожидает подтверждения.");

            // Recheck authorization after filesystem work: a concurrent manual status change
            // or reassignment must not promote an invalid reservation to ready.
            var failure = WorkspacePolicyError(connection, tx, task);
            if (failure is null && !success) failure = SafeWorkspaceError(error);
            if (failure is null && (branch != "vo/task-" + task.TaskId ||
                !(IsLowerHex(baseCommit, 40) || IsLowerHex(baseCommit, 64))))
                failure = "Подготовка не прошла проверку ветки или базового коммита.";
            var ready = failure is null;
            Execute(connection, tx, """
                UPDATE engineering_tasks SET state=$state,branch=$branch,base_commit=$commit,error=$error,updated_at=$now
                WHERE task_id=$task AND workspace_id=$workspace AND state='preparing'
                """, ("$state", ready ? "ready" : "blocked"), ("$branch", ready ? branch : null),
                ("$commit", ready ? baseCommit : null), ("$error", failure), ("$now", Now()),
                ("$task", task.TaskId), ("$workspace", workspaceId));
            Event(connection, tx, ready ? "engineering.workspace.ready" : "engineering.workspace.blocked",
                null, task.WorkspaceAssigneeId, task.TaskId,
                ready ? "Рабочее пространство проверено и подготовлено." : failure!, "manual");
            return ReadEngineeringTask(connection, tx, taskId).Task;
        });
    }

    private static bool IsLowerHex(string? value, int length) => value is not null && value.Length == length &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    // Never persist process stderr, exception text, raw paths, URLs, or user payloads.
    // Only predetermined nonsecret diagnostics are supported.
    private static string SafeWorkspaceError(string? code) => code switch
    {
        "cancelled" => "Подготовка рабочего пространства была прервана.",
        "timeout" => "Истекло время подготовки рабочего пространства.",
        "disabled" => "Подготовка рабочего пространства отключена.",
        "preflight_failed" => "Предварительная проверка рабочего пространства не пройдена.",
        "base_missing" => "Базовая ветка не найдена.",
        "destination_exists" => "Место для рабочего пространства уже занято.",
        "clone_failed" => "Не удалось подготовить локальный клон.",
        "checkout_failed" => "Не удалось подготовить ветку задачи.",
        "verification_failed" => "Проверка подготовленного рабочего пространства не пройдена.",
        "configuration_changed" => "Конфигурация проекта изменилась.",
        "root_not_ignored" => "Папка рабочих копий внутри проекта должна быть заранее исключена из Git и не содержать отслеживаемые файлы.",
        "git_unavailable" => "Не удалось найти доверенный Git CLI.",
        "source_metadata_invalid" => "Локальные метаданные или конфигурация Git не поддерживаются безопасной подготовкой копии.",
        "source_changed" => "Исходный репозиторий изменился во время проверки или клонирования.",
        "unsafe_tree" => "Базовая ветка содержит неподдерживаемые типы файлов, имена или слишком большой список файлов.",
        "workspace_root_invalid" => "Каталог рабочих копий недоступен или не соответствует ограничениям путей.",
        _ => "Подготовка рабочего пространства не завершена. Автоматический повтор запрещён."
    };

    private static void RecoverEngineeringWorkspaces(SqliteConnection connection, SqliteTransaction tx)
    {
        const string reason = "Подготовка рабочего пространства прервана перезапуском сервиса. Автоматический повтор запрещён.";
        var interrupted = new List<(string TaskId, string AssigneeId)>();
        using (var command = Command(connection, tx,
            "SELECT task_id,workspace_assignee_id FROM engineering_tasks WHERE state='preparing'"))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) interrupted.Add((reader.GetString(0), reader.GetString(1)));
        Execute(connection, tx, """
            UPDATE engineering_tasks SET state='blocked',error=$error,updated_at=$now WHERE state='preparing'
            """, ("$error", reason), ("$now", Now()));
        foreach (var task in interrupted)
            Event(connection, tx, "engineering.workspace.blocked", null, task.AssigneeId, task.TaskId, reason, "manual");
    }
}
