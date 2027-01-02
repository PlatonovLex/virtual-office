using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace VirtualOffice.Api;

/// <summary>
/// Bootstrapping store: one database owner, short atomic writes and a consistent office projection.
/// No provider call or external notification takes place inside a database transaction.
/// </summary>
public sealed partial class OfficeStore : IDisposable
{
    private const string DemoTaskId = "bootstrap-demo";
    private const string ImprovementDuty =
        " Замечай места для улучшения процесса; передавай Сэму проблему, предложение и ожидаемое улучшение.";
    private static readonly HashSet<string> TaskStatuses = new(StringComparer.Ordinal)
        { "backlog", "in_progress", "review", "done" };
    private static readonly HashSet<string> Priorities = new(StringComparer.Ordinal)
        { "low", "medium", "high" };
    private readonly object _gate = new();
    private readonly string _connectionString;
    private readonly FileStream _instanceLock;
    private readonly IAgentRuntimeAdapter _adapter;

    public OfficeStore(string dbPath, string schemaPath, IAgentRuntimeAdapter adapter)
    {
        _adapter = adapter;
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        // Holding a Windows-compatible exclusive file handle prevents two backend processes
        // from independently running the demo against the same local database.
        _instanceLock = new FileStream(dbPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true, Pooling = false, DefaultTimeout = 5
        }.ToString();
        try { Initialize(schemaPath); }
        catch { _instanceLock.Dispose(); throw; }
    }

    public void Dispose() => _instanceLock.Dispose();

    public OfficeSnapshot Snapshot()
    {
        lock (_gate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction(deferred: true);
            var tasks = ReadTasks(connection, tx);
            var qa = ReadCodeQa(connection, tx);
            for (int i = 0; i < tasks.Length; i++)
                if (qa.FirstOrDefault(q => q.CardId == tasks[i].Id) is { } check) tasks[i] = tasks[i] with { CodeQa = check };
            var agents = new List<AgentView>();
            using (var cmd = Command(connection, tx,
                "SELECT id,name,role,provider,skills_json,context_id,runtime_id,instructions FROM agents ORDER BY rowid"))
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    var id = reader.GetString(0);
                    var current = tasks.FirstOrDefault(task => task.AssigneeId == id && task.Status is "in_progress" or "review");
                    agents.Add(new(id, reader.GetString(1), reader.GetString(2),
                        "idle", reader.GetString(3),
                        JsonSerializer.Deserialize<string[]>(reader.GetString(4)) ?? [],
                        current?.Id, reader.GetString(6), reader.GetString(5), reader.GetString(7)));
                }
            }

            var messages = new List<MessageView>();
            using (var cmd = Command(connection, tx,
                "SELECT id,from_agent_id,to_agent_id,text,created_at,task_id,origin FROM messages ORDER BY rowid"))
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                    messages.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                        reader.GetString(3), reader.GetString(4), NullableString(reader, 5), reader.GetString(6)));
            }

            var events = new List<EventView>();
            using (var cmd = Command(connection, tx,
                "SELECT id,type,from_agent_id,to_agent_id,task_id,created_at,text,origin FROM events ORDER BY id"))
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                    events.Add(new(reader.GetInt64(0).ToString(CultureInfo.InvariantCulture), reader.GetString(1),
                        NullableString(reader, 2), NullableString(reader, 3), NullableString(reader, 4),
                        reader.GetString(5), reader.GetString(6), reader.GetString(7)));
            }
            // Runtime execution is authoritative even if the board status remains backlog/review.
            using (var cmd = Command(connection, tx, """
                SELECT r.agent_id,COALESCE(f.task_id,pf.task_id,rf.task_id,ca.task_id,aq.task_id,cr.task_id,pr.task_id,dr.task_id,er.task_id,r.task_id) FROM agent_runs r JOIN work_items w ON w.id=r.work_item_id
                LEFT JOIN team_workflow_steps s ON s.work_item_id=w.id
                LEFT JOIN team_workflows f ON f.id=s.workflow_id
                LEFT JOIN product_workflow_steps ps ON ps.work_item_id=w.id
                LEFT JOIN team_workflows pf ON pf.id=ps.workflow_id
                LEFT JOIN product_revision_steps rs ON rs.work_item_id=w.id
                LEFT JOIN product_revision_rounds rr ON rr.id=rs.revision_id
                LEFT JOIN team_workflows rf ON rf.id=rr.workflow_id
                LEFT JOIN engineering_document_reviews dr ON dr.work_item_id=w.id
                LEFT JOIN engineering_pr_reviews pr ON pr.work_item_id=w.id
                LEFT JOIN engineering_code_acceptance ac ON ac.work_item_id=w.id
                LEFT JOIN engineering_code_qa aq ON aq.card_id=ac.qa_card_id
                LEFT JOIN engineering_code_reviews cr ON cr.work_item_id=w.id
                LEFT JOIN engineering_code_rounds ca ON ca.work_item_id=w.id
                LEFT JOIN engineering_document_revisions er ON er.victor_work_item_id=w.id OR er.steve_work_item_id=w.id
                WHERE r.status='running' AND w.status='running' AND r.fence=w.fence AND w.lease_expires_at > $now
                """, ("$now", Now())))
            using (var reader = cmd.ExecuteReader())
                while (reader.Read())
                {
                    var agentId = reader.GetString(0);
                    var index = agents.FindIndex(a => a.Id == agentId);
                    if (index >= 0) agents[index] = agents[index] with { Status = "working", CurrentTaskId = reader.GetString(1) };
                }
            // A blocked Review is not idle work. Only the most recent unresolved
            // round for a still-open parent can override the responsible idle
            // employee; a real active run above always wins.
            using (var cmd = Command(connection, tx, """
                SELECT CASE WHEN r.status='blocked' AND r.steve_run_id IS NOT NULL THEN COALESCE(p.reviewer_id,'steve') ELSE COALESCE(p.author_id,'victor') END,
                    r.task_id,r.error,c.status FROM engineering_document_revisions r
                JOIN tasks t ON t.id=r.task_id AND t.status='review'
                LEFT JOIN engineering_revision_campaigns c ON c.id=r.campaign_id
                LEFT JOIN engineering_peer_assignments p ON p.task_id=r.task_id
                WHERE NOT EXISTS(SELECT 1 FROM engineering_document_revisions newer
                    WHERE newer.task_id=r.task_id AND newer.round_number>r.round_number)
                  AND (r.status='blocked' OR (r.status='commented' AND r.decision='changes_requested'
                    AND c.status IN ('budget_exhausted','interrupted')))
                ORDER BY r.updated_at DESC,r.task_id
                """))
            using (var reader = cmd.ExecuteReader())
                while (reader.Read())
                {
                    var index = agents.FindIndex(a => a.Id == reader.GetString(0));
                    if (index < 0 || agents[index].Status != "idle") continue;
                    var reason = NullableString(reader, 2) ??
                        (NullableString(reader, 3) == "budget_exhausted"
                            ? "Лимит согласованных раундов исчерпан; нужно решение о продолжении."
                            : "Серия раундов остановлена; нужно решение о продолжении.");
                    agents[index] = agents[index] with { Status = "blocked", CurrentTaskId = reader.GetString(1), StatusReason = reason };
                }
            using (var cmd = Command(connection, tx, """
                SELECT p.reviewer_id,r.task_id,r.status,r.error FROM engineering_code_reviews r
                JOIN engineering_peer_assignments p ON p.task_id=r.task_id
                JOIN tasks t ON t.id=r.task_id AND t.status='review'
                WHERE r.status IN ('queued','verdict_ready','posting','blocked')
                ORDER BY r.updated_at DESC
                """))
            using (var reader = cmd.ExecuteReader())
                while (reader.Read())
                {
                    var index = agents.FindIndex(a => a.Id == reader.GetString(0));
                    if (index < 0 || agents[index].Status != "idle") continue;
                    var phase = reader.GetString(2);
                    var reason = NullableString(reader, 3) ?? (phase == "queued"
                        ? "Ревью в очереди. Ожидается проверка файлов PR."
                        : "Заключение готово. Ожидается подтверждение GitHub.");
                    agents[index] = agents[index] with { Status = phase is "posting" ? "working" : "blocked",
                        CurrentTaskId = reader.GetString(1), StatusReason = reason };
                }
            // The author may be waiting for confirmation or for a correction after review.
            using (var cmd = Command(connection, tx, """
                SELECT p.author_id,c.task_id,COALESCE(rd.status,pub.status,c.status),COALESCE(rd.error,pub.error,c.error)
                FROM engineering_code_current c LEFT JOIN effective_code_publications pub ON pub.task_id=c.task_id
                LEFT JOIN engineering_code_rounds rd ON rd.task_id=c.task_id AND rd.number=(
                    SELECT MAX(number) FROM engineering_code_rounds WHERE task_id=c.task_id)
                JOIN engineering_peer_assignments p ON p.task_id=c.task_id
                JOIN tasks t ON t.id=c.task_id AND t.status='in_progress'
                WHERE c.status IN ('proposal_ready','applying','applied','blocked')
                ORDER BY c.updated_at DESC,c.task_id
                """))
            using (var reader = cmd.ExecuteReader())
                while (reader.Read())
                {
                    var index = agents.FindIndex(a => a.Id == reader.GetString(0));
                    if (index < 0 || agents[index].Status != "idle") continue;
                    var status = reader.GetString(2);
                    var reason = NullableString(reader, 3) ?? (status switch
                    {
                        "proposal_ready" => "Ожидается подтверждение записи предложенных исходников.",
                        "applying" => "Зарезервирована запись исходников; проверяется рабочая копия.",
                        "applied" => "Исходники записаны. Ожидается публикация PR.",
                        "published" => "Получены замечания коллеги. Требуется доработка кода.",
                        "queued" => "Получены замечания. Ожидается проверка ревизии.",
                        "proposed" or "committing" or "pushing" => "Проверяем и публикуем доработку в ветке PR.",
                        "escalated" => "После трёх раундов нужна помощь Стива.",
                        "publishing" => "Проверяем изменения и публикуем ветку задачи в GitHub.",
                        _ => "Задача с исходниками остановлена; необходимо решение владельца."
                    });
                    agents[index] = agents[index] with { Status = status is "applying" or "publishing" or "proposed" or "committing" or "pushing" ? "working" : "blocked", CurrentTaskId = reader.GetString(1), StatusReason = reason };
                }
            var step = ReadDemoStep(connection, tx);
            var consultations = ReadConsultations(connection, tx);
            var ownerChatTurns = ReadOwnerChatTurns(connection, tx);
            tx.Commit();
            return new(agents.ToArray(), tasks, messages.ToArray(), events.ToArray(),
                _adapter.IsSimulation, _adapter.Provider, step, consultations, ownerChatTurns);
        }
    }

    public TaskView CreateTask(CreateTaskRequest request, EngineeringProject? project = null)
    {
        var title = Required(request.Title, "title", 200);
        var description = Optional(request.Description, "description", 4000);
        var assignee = Required(request.AssigneeId, "assigneeId", 100);
        var priority = request.Priority?.Trim() ?? "medium";
        if (priority == "normal") priority = "medium";
        if (!Priorities.Contains(priority)) throw Bad("Неизвестный приоритет задачи.");
        if ((request.ProjectId is null) != (project is null) ||
            (project is not null && !string.Equals(request.ProjectId, project.Id, StringComparison.Ordinal)))
            throw Bad("Проект задачи должен быть разрешён сервером.");
        return Write((connection, tx) =>
        {
            EnsureAgent(connection, tx, assignee);
            var task = InsertTask(connection, tx, Guid.NewGuid().ToString("N"), title, description, assignee, priority);
            Event(connection, tx, "task.created", null, assignee, task.Id, task.Title, "manual");
            Event(connection, tx, "task.assigned", null, assignee, task.Id, task.Title, "manual");
            return project is null ? task : BindEngineeringTask(connection, tx, task, project);
        });
    }

    public TaskView ChangeStatus(string id, string? status)
    {
        var target = Required(status, "status", 100);
        if (!TaskStatuses.Contains(target)) throw Bad("Неизвестный статус задачи.");
        return Write((connection, tx) =>
        {
            if (IsOwnerChatTask(connection, tx, id)) throw Conflict("Личный разговор не является карточкой доски.");
            if (IsTeamWorkTask(connection, tx, id)) throw Conflict("Статус совместной проработки управляется её фактическими этапами.");
            var task = FindTask(connection, tx, id);
            if (BacklogManaged(connection,tx,id)) throw Conflict("Задачей управляет цикл бэклога.");
            if (IsAcceptanceCard(connection,tx,id)) throw Conflict("Статус этапа приёмки управляется офисом.");
            if (IsQaCard(connection, tx, id) && task.Status != target) throw Conflict("Статус QA зависит от заключения Луиса.");
            if (task.ProjectId is not null && task.Status != target &&
                (target is "review" or "done" || FindEngineeringDocument(connection, tx, id) is not null ||
                    FindEngineeringCode(connection, tx, id) is not null))
                throw Conflict("Статус инженерной задачи управляется подтверждённым исполнением; ручной переход запрещён.");
            return UpdateStatus(connection, tx, id, target, null, "manual");
        });
    }

    public MessageView CreateMessage(CreateMessageRequest request)
    {
        var from = Required(request.FromAgentId, "fromAgentId", 100);
        var to = Required(request.ToAgentId, "toAgentId", 100);
        var text = Required(request.Text, "text", 4000);
        var taskId = string.IsNullOrWhiteSpace(request.TaskId) ? null : Required(request.TaskId, "taskId", 100);
        return Write((connection, tx) =>
        {
            if (taskId is not null && IsTeamWorkTask(connection, tx, taskId))
                throw Conflict("Сообщения совместной проработки формируются только фактическими этапами.");
            return InsertMessage(connection, tx, from, to, text, taskId, "message.sent", "manual");
        });
    }

    public void DemoStep()
    {
        Write((connection, tx) =>
        {
            // The legacy fixture includes Steve as a scripted sender and recipient.
            // Once explicitly bound to a real runtime it must never impersonate him.
            if (Scalar(connection, tx, "SELECT id FROM agents WHERE runtime_id<>$demo LIMIT 1", ("$demo", RuntimeBindings.Demo)) is not null)
                throw Conflict("Этот старый демо-сценарий включает Стива; после привязки Claude Code он недоступен. Используйте отдельный демо-маршрут.");
            var step = ReadDemoStep(connection, tx);
            var runtimeId = Scalar(connection, tx, "SELECT runtime_id FROM agents WHERE id = 'victor'") as string
                ?? throw new InvalidOperationException("Demo employee not found.");
            // Demo Next is a pure scripted instruction, not an external runtime invocation.
            var action = _adapter.Next(runtimeId, step);
            if (action is null) return false;

            if (action.NewTaskStatus is not null)
            {
                var task = FindTask(connection, tx, DemoTaskId);
                // Manual edits to the demo task may already have advanced its status.
                // Do not regress a completed task or bypass the allowed workflow.
                if (CanTransition(task.Status, action.NewTaskStatus))
                    UpdateStatus(connection, tx, DemoTaskId, action.NewTaskStatus, action.FromAgentId, "scripted-demo");
            }
            InsertMessage(connection, tx, action.FromAgentId, action.ToAgentId, action.Text, DemoTaskId, action.EventType, "scripted-demo");
            AppendContextEntry(connection, tx, action.FromAgentId, "checkpoint", action.Text, DemoTaskId, "scripted-demo", null);
            Execute(connection, tx, "UPDATE settings SET value = $step WHERE key = 'demo_step'",
                ("$step", (step + 1).ToString(CultureInfo.InvariantCulture)));
            return true;
        });
    }

    private void Initialize(string schemaPath)
    {
        using var connection = Open();
        using (var cmd = Command(connection, null, "PRAGMA journal_mode=WAL"))
            cmd.ExecuteScalar();
        using var tx = connection.BeginTransaction();
        var schema = File.ReadAllText(schemaPath);
        // V20 has a task-only primary key; V21 retained all rounds but used a
        // 10,000-character bound for every revision. Recreate transactionally
        // before V22 introduces the audit table that references these rows.
        var revisionDdl = Scalar(connection, tx, "SELECT sql FROM sqlite_master WHERE type='table' AND name='engineering_document_revisions'") as string;
        var migrateV20 = revisionDdl is not null &&
            Scalar(connection, tx, "SELECT name FROM pragma_table_info('engineering_document_revisions') WHERE name='round_number'") is null;
        var migrateRevision = revisionDdl is not null && (migrateV20 ||
            !revisionDdl.Contains("length(content) BETWEEN 1 AND 20000", StringComparison.Ordinal));
        if (migrateRevision)
            Execute(connection, tx, """
                DROP TRIGGER IF EXISTS engineering_document_revisions_no_delete;
                DROP TRIGGER IF EXISTS engineering_document_revisions_identity;
                DROP TRIGGER IF EXISTS engineering_document_revisions_exact_lineage;
                DROP TRIGGER IF EXISTS engineering_revision_campaigns_identity;
                DROP INDEX IF EXISTS ux_engineering_document_revision_active;
                ALTER TABLE engineering_document_revisions RENAME TO engineering_document_revisions_pre_v22;
                """);
        if(Scalar(connection,tx,"SELECT name FROM sqlite_master WHERE type='table' AND name='backlog_review_retries'") is null)
            Execute(connection,tx,"DROP TRIGGER IF EXISTS engineering_code_review_fence");
        if(Scalar(connection,tx,"SELECT name FROM sqlite_master WHERE type='table' AND name='backlog_pr_receipts'") is null)
            Execute(connection,tx,"DROP TRIGGER IF EXISTS engineering_code_review_grant");
        var migrateCodeReviews = Scalar(connection, tx, "SELECT name FROM sqlite_master WHERE type='table' AND name='engineering_code_reviews'") is not null &&
            Scalar(connection, tx, "SELECT name FROM pragma_table_info('engineering_code_reviews') WHERE name='round_number'") is null;
        if (migrateCodeReviews)
            Execute(connection, tx, """
                DROP TRIGGER IF EXISTS engineering_code_review_grant;
                DROP TRIGGER IF EXISTS engineering_code_review_fence;
                DROP TRIGGER IF EXISTS engineering_code_review_keep;
                DROP INDEX IF EXISTS ux_code_review_active;
                ALTER TABLE engineering_code_reviews RENAME TO engineering_code_reviews_v26;
                """);
        var migratePlanning = Scalar(connection, tx,
            "SELECT sql FROM sqlite_master WHERE type='table' AND name='backlog_decisions'") is string ddl &&
            (!ddl.Contains("'squirry'", StringComparison.Ordinal) || !ddl.Contains("'kitty'", StringComparison.Ordinal));
        if (migratePlanning)
            Execute(connection, tx, "ALTER TABLE backlog_decisions RENAME TO backlog_decisions_v33");
        Execute(connection, tx, schema);
        if (migratePlanning)
            Execute(connection, tx, """
                INSERT INTO backlog_decisions(cycle_id,employee,card_id,run_id,candidates)
                SELECT cycle_id,employee,card_id,run_id,candidates FROM backlog_decisions_v33;
                DROP TABLE backlog_decisions_v33;
                """);
        if (migrateCodeReviews)
        {
            Execute(connection, tx, """
                DROP TRIGGER engineering_code_review_grant;
                INSERT INTO engineering_code_reviews SELECT *,0,0 FROM engineering_code_reviews_v26;
                DROP TABLE engineering_code_reviews_v26;
                """);
            Execute(connection, tx, schema);
        }
        if (migrateRevision)
        {
            // The original checks and FKs still apply. Historic terminal
            // campaigns are intentionally NOT required to be running to copy
            // their records. Restore the insert-only lineage fence afterward.
            Execute(connection, tx, "DROP TRIGGER engineering_document_revisions_exact_lineage");
            var lineageColumns = migrateV20 ? "1,NULL" : "round_number,campaign_id";
            Execute(connection, tx, $"""
                INSERT INTO engineering_document_revisions(task_id,workspace_id,pr_number,pr_url,previous_commit,previous_review_id,
                    previous_review_run_id,previous_document_sha256,status,victor_task_id,victor_work_item_id,victor_run_id,
                    content,document_sha256,commit_sha,steve_task_id,steve_work_item_id,steve_run_id,decision,summary,
                    findings_json,review_id,review_url,error,created_at,updated_at,round_number,campaign_id)
                SELECT task_id,workspace_id,pr_number,pr_url,previous_commit,previous_review_id,
                    previous_review_run_id,previous_document_sha256,status,victor_task_id,victor_work_item_id,victor_run_id,
                    content,document_sha256,commit_sha,steve_task_id,steve_work_item_id,steve_run_id,decision,summary,
                    findings_json,review_id,review_url,error,created_at,updated_at,{lineageColumns}
                    FROM engineering_document_revisions_pre_v22 ORDER BY task_id,created_at,previous_review_id;
                DROP TABLE engineering_document_revisions_pre_v22;
                """);
            Execute(connection, tx, schema);
        }
        Execute(connection, tx, "INSERT OR IGNORE INTO settings(key,value) VALUES('schema_version','36')");
        var version = Scalar(connection, tx, "SELECT value FROM settings WHERE key='schema_version'") as string;
        if (version is "1" or "2" or "3" or "4" or "5")
        {
            // SQLite CHECK constraints cannot be altered in place. These four tables have no incoming
            // foreign keys; recreate them transactionally, preserving IDs, history and revision order.
            Execute(connection, tx, """
                ALTER TABLE messages RENAME TO messages_pre_v4;
                ALTER TABLE events RENAME TO events_pre_v4;
                ALTER TABLE context_entries RENAME TO context_entries_pre_v4;
                ALTER TABLE consultations RENAME TO consultations_pre_v6;
                """);
            Execute(connection, tx, schema);
            Execute(connection, tx, """
                INSERT INTO messages SELECT * FROM messages_pre_v4 ORDER BY rowid;
                INSERT INTO events SELECT * FROM events_pre_v4 ORDER BY id;
                INSERT INTO context_entries SELECT * FROM context_entries_pre_v4 ORDER BY rowid;
                DROP TABLE messages_pre_v4;
                DROP TABLE events_pre_v4;
                DROP TABLE context_entries_pre_v4;
                INSERT INTO consultations(id,source_run_id,source_task_id,from_agent_id,to_agent_id,question,origin,status,created_at,reply_task_id,reply_work_item_id,reply_run_id)
                SELECT id,source_run_id,source_task_id,from_agent_id,to_agent_id,question,origin,status,created_at,reply_task_id,reply_work_item_id,reply_run_id FROM consultations_pre_v6 ORDER BY rowid;
                DROP TABLE consultations_pre_v6;
                UPDATE settings SET value='6' WHERE key='schema_version';
                """);
            // Renamed tables carried original index names until removed; restore indexes now.
            Execute(connection, tx, schema);
        }
        else if (version is not ("6" or "7" or "8" or "9" or "10" or "11" or "12" or "13" or "14" or "15" or "16" or "17" or "18" or "19" or "20" or "21" or "22" or "23" or "24" or "25" or "26" or "27" or "28" or "29" or "30" or "31" or "32" or "33" or "34" or "35" or "36"))
            throw new InvalidOperationException("Unsupported office schema version.");
        Execute(connection, tx, "UPDATE settings SET value='36' WHERE key='schema_version'");

        Execute(connection, tx, "INSERT OR IGNORE INTO settings(key,value) VALUES('demo_step','0')");
        SeedAgent(connection, tx, "kitty", "Китти", "Product Owner",
            ["Product backlog", "Приоритизация", "Бизнес-приёмка"], "Развивай продукт Virtual Office, уточняй требования и приоритеты.");
        SeedAgent(connection, tx, "sam", "Сэм", "Project Manager",
            ["Scrum", "Планирование", "Ретроспективы", "Контроль сроков и качества"],
            "Преобразуй инициативы PO в задачи, следи за сроками и доказательствами качества. Веди журнал ретро и action items.");
        SeedAgent(connection, tx, "squirry", "Сквирри", "System Analyst",
            ["Анализ требований", "Спецификации", "Критерии приёмки"], "Уточняй требования и фиксируй критерии готовности.");
        SeedAgent(connection, tx, "anna", "Анна", "Architect",
            ["Архитектура", "Интеграции", "ADR"], "Прорабатывай архитектуру и консультируй Стива.");
        SeedAgent(connection, tx, "steve", "Стив", "Tech Lead",
            ["Технические планы", "Техническое качество", "Инженерный процесс"], "Проверяй технические решения, консультируйся с Анной, не обходи независимые гейты.");
        SeedAgent(connection, tx, "victor", "Виктор", "Developer",
            ["C#", "TypeScript", "SQLite"], "Реализуй назначенные задачи и фиксируй доказательства тестов.");
        string[] foxySkills = ["C#", "TypeScript", "SQLite", "Code review", "Тестирование"];
        const string foxyInstructions = "Реализуй назначенные задачи, фиксируй доказательства тестов. Взаимно проверяй изменения с Виктором; никогда не принимай собственные изменения вместо независимого ревью. Конкретные дефекты обсуждай с автором, технические разногласия эскалируй Стиву, передавай результат Луису для QA. Не заявляй о работе с файлами или PR без подтверждённой операции сервиса.";
        SeedAgent(connection, tx, "foxy", "Фокси", "Developer", foxySkills, foxyInstructions);
        // Founder approved the role change. Update only the former seeded role; preserve identity,
        // binding, personal context, native sessions, tasks, historical messages and event order.
        using (var roleChange = Command(connection, tx, """
            UPDATE agents SET role='Developer', skills_json=$skills, instructions=$instructions
            WHERE id='foxy' AND role='Reviewer'
            """, ("$skills", JsonSerializer.Serialize(foxySkills)), ("$instructions", foxyInstructions + ImprovementDuty)))
            if (roleChange.ExecuteNonQuery() == 1)
                Event(connection, tx, "agent.role.changed", null, "foxy", null,
                    "Фокси: второй разработчик и peer reviewer Виктора. Контекст сохранён.", "manual");
        SeedAgent(connection, tx, "luis", "Луис", "QA Engineer",
            ["Тест-дизайн", "Интеграционные тесты", "Регрессия"], "Проверяй критерии приёмки и сохраняй воспроизводимые результаты.");

        if (Scalar(connection, tx, "SELECT id FROM tasks WHERE id=$id", ("$id", DemoTaskId)) is null)
        {
            var task = InsertTask(connection, tx, DemoTaskId, "Демо: локальный офис",
                "Тестовый сценарий назначения, консультации, ревью и передачи результата. Не реальная работа ИИ.",
                "victor", "high");
            Event(connection, tx, "task.created", "sam", "victor", task.Id,
                "ДЕМО: Создана сценарная задача; реальные AI-провайдеры не подключены.", "scripted-demo");
        }
        // New DB owner invalidates old leases and records interruptions; real runs recover blocked.
        InterruptEngineeringRevisionCampaigns(connection, tx);
        RecoverWorkItems(connection, tx, allRunning: true);
        // A crash between durable message creation and first claim must never replay an owner message.
        Execute(connection, tx, """
            UPDATE work_items SET status='blocked',fence=fence+1,note='Сервер перезапущен до отправки сообщения. Автоматического повтора нет.',updated_at=$now
            WHERE status='pending' AND id IN (SELECT work_item_id FROM owner_chat_turns)
            """, ("$now", Now()));
        RecoverEngineeringWorkspaces(connection, tx);
        RecoverEngineeringDocuments(connection, tx);
        RecoverEngineeringCode(connection, tx);
        RecoverEngineeringDocumentReviews(connection, tx);
        RecoverEngineeringPublications(connection, tx);
        RecoverEngineeringPrReviews(connection, tx);
        RecoverCodeReviews(connection, tx);
        RecoverCodeRounds(connection, tx);
        BackfillCodeQa(connection, tx);
        Execute(connection,tx,"""
            INSERT INTO engineering_code_merges(qa_card_id,status,updated_at)
            SELECT q.card_id,'observe',$now FROM engineering_code_qa q
            JOIN engineering_code_acceptance a ON a.qa_card_id=q.card_id AND a.stage=3 AND a.status='ready'
            WHERE q.changed_head IS NULL AND NOT EXISTS(
                SELECT 1 FROM engineering_code_merges m WHERE m.qa_card_id=q.card_id)
            """,("$now",Now()));
        RecoverEngineeringRevisions(connection, tx);
        RecoverTeamWorkflows(connection, tx);
        RecoverProductWorkflows(connection, tx);
        RecoverProductRevisions(connection, tx);
        RouteCompletedTeamWorkToProductReview(connection, tx);
        RouteRejectedProductWorkToRevision(connection, tx);
        tx.Commit();
    }

    private void SeedAgent(SqliteConnection connection, SqliteTransaction tx, string id, string name,
        string role, string[] skills, string instructions) =>
        Execute(connection, tx, """
            INSERT OR IGNORE INTO agents(id,name,role,provider,skills_json,instructions,context_id,runtime_id)
            VALUES($id,$name,$role,$provider,$skills,$instructions,$context,$runtime)
            """, ("$id", id), ("$name", name), ("$role", role), ("$provider", _adapter.Provider),
            ("$skills", JsonSerializer.Serialize(skills)), ("$instructions", instructions + ImprovementDuty),
            ("$context", $"context:{id}"), ("$runtime", _adapter.Id));

    private static TaskView InsertTask(SqliteConnection connection, SqliteTransaction tx, string id,
        string title, string description, string assignee, string priority)
    {
        var now = Now();
        Execute(connection, tx, """
            INSERT INTO tasks(id,title,description,status,assignee_id,priority,created_at,updated_at)
            VALUES($id,$title,$description,'backlog',$assignee,$priority,$now,$now)
            """, ("$id", id), ("$title", title), ("$description", description), ("$assignee", assignee),
            ("$priority", priority), ("$now", now));
        return new(id, title, description, "backlog", assignee, priority, now, now);
    }

    private static TaskView UpdateStatus(SqliteConnection connection, SqliteTransaction tx, string id, string target,
        string? from, string origin, BacklogCycle? replacement=null)
    {
        var task = FindTask(connection, tx, id);
        if (target == task.Status) return task;
        if (task.ProjectId is not null && target == "done" &&
            Scalar(connection,tx,"""
                SELECT 1 FROM engineering_code_qa q JOIN engineering_code_merges m ON m.qa_card_id=q.card_id
                WHERE q.changed_head IS NULL AND m.status='merged' AND (q.task_id=$id OR EXISTS(
                    SELECT 1 FROM engineering_code_handoffs h WHERE h.original_id=$id AND h.successor_id=q.task_id
                    AND h.commit_sha=q.commit_sha))
                """,("$id",id)) is null && !VerifiedReplacement(connection,tx,id,replacement) &&
            !VerifiedParentDelivery(connection,tx,id,replacement))
            throw Conflict("Инженерную задачу нельзя завершить без инженерных проверок.");
        if (!CanTransition(task.Status, target)) throw Bad($"Недопустимый переход {task.Status} → {target}.");
        var now = Now();
        Execute(connection, tx, "UPDATE tasks SET status=$status, updated_at=$now WHERE id=$id",
            ("$status", target), ("$now", now), ("$id", id));
        Event(connection, tx, "task.status.changed", from, task.AssigneeId, task.Id, $"{task.Status} → {target}", origin);
        return task with { Status = target, UpdatedAt = now };
    }

    private static bool CanTransition(string from, string to) =>
        from == to || (from, to) is ("backlog", "in_progress") or ("in_progress", "review")
            or ("review", "in_progress") or ("review", "done");

    private static MessageView InsertMessage(SqliteConnection connection, SqliteTransaction tx, string from,
        string to, string text, string? taskId, string eventType, string origin)
    {
        if (from == to) throw Bad("Отправитель и получатель должны различаться.");
        EnsureAgent(connection, tx, from);
        EnsureAgent(connection, tx, to);
        if (taskId is not null) FindTask(connection, tx, taskId);
        var message = new MessageView(Guid.NewGuid().ToString("N"), from, to, text, Now(), taskId, origin);
        Execute(connection, tx, """
            INSERT INTO messages(id,from_agent_id,to_agent_id,text,task_id,created_at,origin)
            VALUES($id,$from,$to,$text,$task,$now,$origin)
            """, ("$id", message.Id), ("$from", from), ("$to", to), ("$text", text), ("$task", taskId),
            ("$now", message.CreatedAt), ("$origin", origin));
        Event(connection, tx, eventType, from, to, taskId, text, origin);
        return message;
    }

    private static void Event(SqliteConnection connection, SqliteTransaction tx, string type,
        string? from, string? to, string? taskId, string text, string origin) =>
        Execute(connection, tx, """
            INSERT INTO events(type,from_agent_id,to_agent_id,task_id,created_at,text,origin)
            VALUES($type,$from,$to,$task,$now,$text,$origin)
            """, ("$type", type), ("$from", from), ("$to", to), ("$task", taskId), ("$now", Now()),
            ("$text", text), ("$origin", origin));

    private static TaskView FindTask(SqliteConnection connection, SqliteTransaction tx, string id)
    {
        using var cmd = Command(connection, tx,
            "SELECT t.id,t.title,t.description,t.status,t.assignee_id,t.priority,t.created_at,t.updated_at,e.project_id,e.state,f.id,f.status FROM tasks t LEFT JOIN engineering_tasks e ON e.task_id=t.id LEFT JOIN team_workflows f ON f.task_id=t.id WHERE t.id=$id",
            ("$id", id));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadTask(reader) : throw new OfficeApiException(404, "Задача не найдена.");
    }

    private static TaskView[] ReadTasks(SqliteConnection connection, SqliteTransaction tx)
    {
        using var cmd = Command(connection, tx,
            """
            SELECT t.id,t.title,t.description,t.status,t.assignee_id,t.priority,t.created_at,t.updated_at,e.project_id,e.state,f.id,f.status
            FROM tasks t LEFT JOIN engineering_tasks e ON e.task_id=t.id LEFT JOIN team_workflows f ON f.task_id=t.id
            WHERE t.id NOT IN (SELECT task_id FROM owner_chat_turns)
                AND NOT EXISTS(SELECT 1 FROM team_workflow_steps s WHERE s.task_id=t.id AND s.stage>1)
                AND NOT EXISTS(SELECT 1 FROM product_workflow_steps s WHERE s.task_id=t.id)
                AND NOT EXISTS(SELECT 1 FROM product_revision_steps s WHERE s.task_id=t.id)
                AND NOT EXISTS(SELECT 1 FROM engineering_document_reviews d WHERE d.review_task_id=t.id)
                AND NOT EXISTS(SELECT 1 FROM engineering_pr_reviews d WHERE d.review_task_id=t.id)
                AND NOT EXISTS(SELECT 1 FROM backlog_decisions d WHERE d.card_id=t.id)
                AND NOT EXISTS(SELECT 1 FROM engineering_code_acceptance d WHERE d.card_id=t.id)
                AND NOT EXISTS(SELECT 1 FROM engineering_code_reviews d WHERE d.review_task_id=t.id)
                AND NOT EXISTS(SELECT 1 FROM backlog_review_retries d WHERE d.card_id=t.id)
                  AND NOT EXISTS(SELECT 1 FROM engineering_code_rounds d WHERE d.author_task_id=t.id)
                AND NOT EXISTS(SELECT 1 FROM engineering_pr_review_retries d WHERE d.prior_review_task_id=t.id)
                AND NOT EXISTS(SELECT 1 FROM engineering_document_revisions d WHERE d.victor_task_id=t.id OR d.steve_task_id=t.id)
                AND NOT EXISTS(SELECT 1 FROM engineering_revision_author_retries d WHERE d.previous_victor_task_id=t.id)
            ORDER BY t.rowid
            """);
        using var reader = cmd.ExecuteReader();
        var result = new List<TaskView>();
        while (reader.Read()) result.Add(ReadTask(reader));
        return result.ToArray();
    }

    private static TaskView ReadTask(SqliteDataReader reader) =>
        new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
            reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7),
            NullableString(reader, 8), NullableString(reader, 9), NullableString(reader, 10), NullableString(reader, 11));

    private static void EnsureAgent(SqliteConnection connection, SqliteTransaction tx, string id)
    {
        if (Scalar(connection, tx, "SELECT id FROM agents WHERE id=$id", ("$id", id)) is null)
            throw Bad($"Неизвестный сотрудник: {id}");
    }

    private static int ReadDemoStep(SqliteConnection connection, SqliteTransaction tx) =>
        int.Parse((string)(Scalar(connection, tx, "SELECT value FROM settings WHERE key='demo_step'") ?? "0"),
            CultureInfo.InvariantCulture);

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var cmd = Command(connection, null, "PRAGMA busy_timeout=5000");
        cmd.ExecuteNonQuery();
        return connection;
    }

    private T Write<T>(Func<SqliteConnection, SqliteTransaction, T> write)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction();
            var result = write(connection, tx);
            tx.Commit();
            return result;
        }
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? tx, string sql,
        params (string Name, object? Value)[] values)
    {
        var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private static object? Scalar(SqliteConnection connection, SqliteTransaction tx, string sql,
        params (string Name, object? Value)[] values)
    {
        using var cmd = Command(connection, tx, sql, values);
        return cmd.ExecuteScalar();
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction tx, string sql,
        params (string Name, object? Value)[] values)
    {
        using var cmd = Command(connection, tx, sql, values);
        cmd.ExecuteNonQuery();
    }

    private static string? NullableString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static string Now() => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
    private static OfficeApiException Bad(string message) => new(400, message);
    private static string Required(string? value, string name, int max) =>
        string.IsNullOrWhiteSpace(value) ? throw Bad($"Поле {name} обязательно.") : Optional(value, name, max);
    private static string Optional(string? value, string name, int max)
    {
        var trimmed = value?.Trim() ?? "";
        if (trimmed.Length > max) throw Bad($"Длина {name} не должна превышать {max} символов.");
        return trimmed;
    }
}
