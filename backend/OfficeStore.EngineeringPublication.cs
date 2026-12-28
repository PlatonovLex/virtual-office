using Microsoft.Data.Sqlite;

namespace VirtualOffice.Api;

public sealed partial class OfficeStore
{
    private const string EngineeringPublicationAutomationKey = "engineering_document_publication_auto";
    private const string EngineeringPublicationRepository = "git@github.com:PlatonovLex/virtual-office.git";
    private const string EngineeringPublicationPrPrefix = "https://github.com/PlatonovLex/virtual-office/pull/";

    private static bool EngineeringPublicationAutomationEnabled(SqliteConnection connection, SqliteTransaction tx) =>
        Equals(Scalar(connection, tx, "SELECT value FROM settings WHERE key=$key",
            ("$key", EngineeringPublicationAutomationKey)), "true");

    internal bool EngineeringPublicationAutomationEnabled()
    {
        lock (_gate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction(deferred: true);
            var enabled = EngineeringPublicationAutomationEnabled(connection, tx);
            tx.Commit();
            return enabled;
        }
    }

    internal bool SetEngineeringPublicationAutomation(bool enabled) => Write((connection, tx) =>
    {
        var old = EngineeringPublicationAutomationEnabled(connection, tx);
        if (old != enabled)
        {
            Execute(connection, tx, "INSERT INTO settings(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
                ("$key", EngineeringPublicationAutomationKey), ("$value", enabled ? "true" : "false"));
            Event(connection, tx, "engineering.publication.automation", null, RuntimeBindings.VictorEmployee, null,
                enabled ? "Владелец разрешил автоматическую публикацию подтверждённых документов разработчиков в отдельной ветке с созданием PR. Локальное ревью новых задач не запускается."
                    : "Владелец остановил приём новых задач публикации. Уже зарезервированная операция не прерывается.", "manual");
        }
        return enabled;
    });

    private static EngineeringDocumentPublicationView? FindEngineeringPublication(SqliteConnection connection, SqliteTransaction tx, string taskId)
    {
        using var cmd = Command(connection, tx, """
            SELECT task_id,workspace_id,document_run_id,document_sha256,status,commit_sha,pr_number,pr_url,error,
                created_at,updated_at,committed_at,pushed_at
            FROM engineering_document_publications WHERE task_id=$task
            """, ("$task", taskId));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
            reader.GetString(4), NullableString(reader, 5), reader.IsDBNull(6) ? null : reader.GetInt32(6),
            NullableString(reader, 7), NullableString(reader, 8), reader.GetString(9), reader.GetString(10),
            NullableString(reader, 11), NullableString(reader, 12));
    }

    internal EngineeringDocumentPublicationView? GetEngineeringDocumentPublication(string taskId)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction(deferred: true);
            _ = ReadEngineeringTask(connection, tx, taskId);
            var result = FindEngineeringPublication(connection, tx, taskId);
            tx.Commit();
            return result;
        }
    }

    internal string[] PendingEngineeringPublications()
    {
        RecoverExpiredWork();
        lock (_gate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction(deferred: true);
            var ids = new List<string>();
            using (var cmd = Command(connection, tx, """
                SELECT d.task_id FROM engineering_document_runs d
                JOIN tasks t ON t.id=d.task_id
                JOIN engineering_tasks e ON e.task_id=t.id
                JOIN agents a ON a.id=t.assignee_id
                JOIN agent_runs ar ON ar.id=d.run_id AND ar.work_item_id=d.work_item_id
                JOIN work_items wi ON wi.id=d.work_item_id
                WHERE d.status='applied' AND t.status='review' AND t.assignee_id IN ('victor','foxy')
                    AND a.role='Developer' AND a.runtime_id=ar.runtime_id
                    AND e.project_id='virtual-office' AND e.state='ready' AND e.workspace_assignee_id=t.assignee_id
                    AND e.workspace_id=d.workspace_id AND e.branch=d.branch AND e.base_commit=d.base_commit
                    AND e.project_fingerprint=d.project_fingerprint
                    AND ar.status='succeeded' AND ar.task_id=d.task_id AND ar.agent_id=t.assignee_id
                    AND ar.fence=1 AND ar.attempt=1 AND wi.fence=ar.fence AND wi.status='completed'
                    AND wi.task_id=d.task_id AND wi.assignee_id=t.assignee_id
                    AND NOT EXISTS(SELECT 1 FROM engineering_document_publications p WHERE p.task_id=d.task_id)
                    AND NOT EXISTS(SELECT 1 FROM engineering_document_reviews r WHERE r.task_id=d.task_id AND r.status='running')
                ORDER BY d.rowid
                """))
            using (var reader = cmd.ExecuteReader()) while (reader.Read()) ids.Add(reader.GetString(0));
            // The persisted hash must still match the immutable proposal bytes.
            // Do not let an ineligible or damaged candidate starve later reservations.
            ids.RemoveAll(id =>
            {
                var (task, fingerprint) = ReadEngineeringTask(connection, tx, id);
                var document = RequireEngineeringDocument(connection, tx, id);
                return document.View.ProposalSha256 is not string sha ||
                    !ReviewableEngineeringDocument(connection, tx, document, task, fingerprint, sha) ||
                    IsTeamWorkTask(connection, tx, id) || IsOwnerChatTask(connection, tx, id);
            });
            tx.Commit();
            return ids.ToArray();
        }
    }

    private static bool PublicationMatches(EngineeringDocumentPublicationView publication, string workspaceId, string documentRunId, string expectedSha256) =>
        publication.WorkspaceId == workspaceId && publication.DocumentRunId == documentRunId &&
        publication.DocumentSha256 == expectedSha256;

    // Eligibility uses the same strict applied-document provenance as independent review:
    // exact successful pinned author run/fence, immutable document hash, original workspace and task.
    // The Git gateway must separately verify the actual filesystem and remote.
    internal EngineeringPublicationStart ReserveEngineeringPublication(string taskId, EngineeringProject project, string expectedSha256)
    {
        if (!IsLowerHex(taskId, 32) || !IsLowerHex(expectedSha256, 64)) throw Bad("Недопустимый ID задачи или SHA-256 документа.");
        ArgumentNullException.ThrowIfNull(project);
        RecoverExpiredWork();
        return Write<EngineeringPublicationStart>((connection, tx) =>
        {
            var (task, fingerprint) = ReadEngineeringTask(connection, tx, taskId);
            var pair = EngineeringPair(connection, tx, taskId);
            var document = RequireEngineeringDocument(connection, tx, taskId);
            if (project.RemoteUrl != EngineeringPublicationRepository || project.BaseBranch != "main" ||
                !EngineeringDocumentProjectMatches(project, task, fingerprint) ||
                !ReviewableEngineeringDocument(connection, tx, document, task, fingerprint, expectedSha256))
                throw Conflict("Документ, проект или подтверждённое назначение изменились; публикация недоступна.");
            var existing = FindEngineeringPublication(connection, tx, taskId);
            if (existing is not null)
            {
                if (!PublicationMatches(existing, document.View.WorkspaceId, document.View.RunId, expectedSha256))
                    throw Conflict("Публикация относится к другой версии документа.");
                return new(existing, false);
            }
            if (!EngineeringPublicationAutomationEnabled(connection, tx))
                throw Conflict("Автоматическая публикация не разрешена владельцем.");
            if (Scalar(connection, tx, "SELECT task_id FROM engineering_document_publications WHERE status NOT IN ('pr_created','blocked') LIMIT 1") is not null)
                throw Conflict("Другая инженерная публикация ещё выполняется.");
            if (Scalar(connection, tx, "SELECT task_id FROM engineering_document_reviews WHERE task_id=$task AND status='running'",
                    ("$task", taskId)) is not null)
                throw Conflict("По этой задаче уже выполняется локальное ревью.");
            if (Scalar(connection, tx, "SELECT id FROM work_items WHERE assignee_id=$agent AND status='running'",
                    ("$agent", pair.AuthorId)) is not null ||
                IsTeamContextProtected(connection, tx, pair.AuthorId) || IsTeamWorkTask(connection, tx, taskId) ||
                IsOwnerChatTask(connection, tx, taskId))
                throw Conflict("Автор уже выполняет другую работу.");

            var now = Now();
            Execute(connection, tx, """
                INSERT INTO engineering_document_publications(task_id,workspace_id,document_run_id,document_sha256,status,created_at,updated_at)
                VALUES($task,$workspace,$run,$sha,'committing',$now,$now)
                """, ("$task", taskId), ("$workspace", document.View.WorkspaceId), ("$run", document.View.RunId),
                ("$sha", expectedSha256), ("$now", now));
            Event(connection, tx, "engineering.publication.committing", pair.AuthorId, null, taskId,
                "Подтверждённая публикация зарезервирована. Git ещё не изменён; автоматический повтор запрещён.", "manual");
            return new(FindEngineeringPublication(connection, tx, taskId)!, true);
        });
    }

    private static bool PublicationTransition(string expected, string next) => expected switch
    {
        "committing" => next is "committed" or "blocked",
        "committed" => next is "pushing" or "blocked",
        "pushing" => next is "pushed" or "blocked",
        "pushed" => next is "creating_pr" or "blocked",
        "creating_pr" => next is "pr_created" or "blocked",
        _ => false
    };

    private static bool ValidPublicationError(string? error) =>
        error is not null && error.Length <= 500 && !error.Any(char.IsControl) &&
        EngineeringDocumentGateway.TryDocumentBytes(error, out _, out _);

    internal EngineeringDocumentPublicationView AdvanceEngineeringPublication(string taskId, string workspaceId, string docRunId,
        string expectedSha256, string expectedStatus, string nextStatus, string? commitSha = null, int? prNumber = null,
        string? prUrl = null, string? error = null)
    {
        ValidateEngineeringDocumentIds(taskId, workspaceId);
        if (!IsLowerHex(docRunId, 32) || !IsLowerHex(expectedSha256, 64) || !PublicationTransition(expectedStatus, nextStatus))
            throw Bad("Недопустимый переход или версия инженерной публикации.");
        if ((nextStatus == "blocked") != (error is not null) || (error is not null && !ValidPublicationError(error)) ||
            (commitSha is not null && !(IsLowerHex(commitSha, 40) || IsLowerHex(commitSha, 64))) ||
            (nextStatus == "committed" && commitSha is null))
            throw Bad("Недопустимая диагностика или подтверждение коммита.");
        if (nextStatus == "pr_created")
        {
            if (prNumber is not > 0 || prUrl != EngineeringPublicationPrPrefix + prNumber.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))
                throw Bad("Недопустимый номер или URL подтверждённого Pull Request.");
        }
        else if (prNumber is not null || prUrl is not null)
            throw Bad("PR можно подтвердить только после этапа создания.");

        return Write((connection, tx) =>
        {
            var row = FindEngineeringPublication(connection, tx, taskId)
                ?? throw Conflict("Публикация инженерного документа не зарезервирована.");
            var pair = EngineeringPair(connection, tx, taskId);
            if (!PublicationMatches(row, workspaceId, docRunId, expectedSha256))
                throw Conflict("Резерв публикации относится к другой версии документа.");
            if (row.Status == nextStatus)
            {
                // Exact confirmed replay changes nothing. No method returns a new reservation.
                if ((commitSha is not null && commitSha != row.CommitSha) ||
                    row.PrNumber != prNumber || row.PrUrl != prUrl || row.Error != error)
                    throw Conflict("Повтор публикации содержит другие подтверждения.");
                return row;
            }
            if (row.Status != expectedStatus)
                throw Conflict("Этап инженерной публикации уже изменился.");
            if (nextStatus != "committed" && commitSha is not null && commitSha != row.CommitSha)
                throw Conflict("Подтверждённый коммит публикации нельзя изменить.");

            if (nextStatus != "blocked")
            {
                var (task, fingerprint) = ReadEngineeringTask(connection, tx, taskId);
                var document = RequireEngineeringDocument(connection, tx, taskId);
                if (document.View.RunId != docRunId || document.View.WorkspaceId != workspaceId ||
                    !ReviewableEngineeringDocument(connection, tx, document, task, fingerprint, expectedSha256) ||
                    (nextStatus == "committed" && (commitSha == document.BaseCommit || commitSha?.Length != document.BaseCommit.Length)))
                    throw Conflict("Документ, рабочее пространство или назначение публикации изменились.");
            }

            // Record verified milestones only at their successful transition. A blocked attempt
            // leaves these timestamps and the original commit untouched for manual reconciliation.
            var now = Now();
            using var cmd = Command(connection, tx, """
                UPDATE engineering_document_publications SET status=$next,
                    commit_sha=CASE WHEN $next='committed' THEN $commit ELSE commit_sha END,
                    committed_at=CASE WHEN $next='committed' THEN $now ELSE committed_at END,
                    pushed_at=CASE WHEN $next='pushed' THEN $now ELSE pushed_at END,
                    pr_number=$pr,pr_url=$url,error=$error,updated_at=$now
                WHERE task_id=$task AND status=$expected
                """, ("$next", nextStatus), ("$commit", commitSha), ("$now", now), ("$pr", prNumber), ("$url", prUrl),
                ("$error", error), ("$task", taskId), ("$expected", expectedStatus));
            if (cmd.ExecuteNonQuery() != 1) throw Conflict("Этап публикации уже изменился.");
            var text = nextStatus switch
            {
                "committed" => "Локальный коммит подтверждён: " + commitSha + ". Внешний push не подтверждён.",
                "pushing" => "Зарезервирована отправка только ветки задачи. Повтор автоматически не выполняется.",
                "pushed" => "Удалённая ветка и SHA подтверждены; Pull Request ещё не создан.",
                "creating_pr" => "Создание Pull Request зарезервировано. Автоматический повтор запрещён.",
                "pr_created" => "Pull Request подтверждён: " + prUrl + ". Инженерная задача остаётся в Review до формального ревью.",
                _ => error!
            };
            Event(connection, tx, "engineering.publication." + nextStatus, pair.AuthorId, null, taskId, text, "manual");
            if (nextStatus == "pr_created")
                InsertMessage(connection, tx, pair.AuthorId, pair.ReviewerId,
                    "Подтверждённый Pull Request для инженерного ревью: " + prUrl +
                    ". Рецензия через GitHub ещё не выполнена.", taskId, "review.requested", "manual");
            return FindEngineeringPublication(connection, tx, taskId)!;
        });
    }

    private static void RecoverEngineeringPublications(SqliteConnection connection, SqliteTransaction tx)
    {
        var active = new List<(string TaskId, string Status)>();
        using (var cmd = Command(connection, tx, "SELECT task_id,status FROM engineering_document_publications WHERE status NOT IN ('pr_created','blocked')"))
        using (var reader = cmd.ExecuteReader()) while (reader.Read()) active.Add((reader.GetString(0), reader.GetString(1)));
        foreach (var row in active)
        {
            var error = $"Публикация прервана на этапе {row.Status}; результат последнего действия не подтверждён. Автоматического повтора нет.";
            Execute(connection, tx, """
                UPDATE engineering_document_publications SET status='blocked',error=$error,updated_at=$now
                WHERE task_id=$task AND status=$previous
                """, ("$error", error), ("$now", Now()), ("$task", row.TaskId), ("$previous", row.Status));
            Event(connection, tx, "engineering.publication.blocked", EngineeringPair(connection, tx, row.TaskId).AuthorId, null, row.TaskId, error, "manual");
        }
    }
}
