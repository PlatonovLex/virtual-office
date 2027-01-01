using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace VirtualOffice.Api;

public sealed partial class OfficeStore
{
    private const string RunColumns = "id,work_item_id,task_id,agent_id,runtime_id,fence,attempt," +
        "CASE WHEN status='failed' AND EXISTS(SELECT 1 FROM agent_run_failure_kinds k WHERE k.run_id=agent_runs.id AND k.kind='budget') THEN 'budget' ELSE status END," +
        "created_at,finished_at,error,output,session_ref";
    private static readonly string[] DemoStages = ["kitty", "sam", "victor", "foxy"];
    private static readonly HashSet<string> ExecutionOutcomes = new(StringComparer.Ordinal)
        { "succeeded", "failed", "quota", "budget", "timeout", "unavailable" };

    public RuntimeRunView[] RuntimeRuns()
    {
        RecoverExpiredWork();
        lock (_gate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction(deferred: true);
            var runs = new List<RuntimeRunView>();
            using (var cmd = Command(connection, tx, $"SELECT {RunColumns} FROM agent_runs ORDER BY rowid"))
            using (var reader = cmd.ExecuteReader())
                while (reader.Read()) runs.Add(RuntimeBindings.PublicRun(ReadRun(reader)));
            tx.Commit();
            return runs.ToArray();
        }
    }

    /// <summary>One permanent demo-to-real employee activation, explicitly requested by the operator.</summary>
    internal AgentView BindClaude(string? agentId) => BindLive(agentId, RuntimeBindings.Claude);
    internal AgentView BindCodex(string? agentId) => BindLive(agentId, RuntimeBindings.Codex);
    internal AgentView BindLive(string? agentId, string runtimeId)
    {
        if (agentId is null || agentId != RuntimeBindings.Employee(runtimeId)) throw Bad("Этот runtime разрешён только закреплённому сотруднику.");
        var provider = RuntimeBindings.Provider(runtimeId);
        RecoverExpiredWork();
        return Write((connection, tx) =>
        {
            var employee = ReadExecutionAgent(connection, tx, agentId, null);
            if (employee.RuntimeId != RuntimeBindings.Demo) throw Conflict("Сотрудник уже имеет закреплённый runtime. Повторная смена запрещена.");
            if (Scalar(connection, tx, "SELECT id FROM work_items WHERE assignee_id=$agent AND status='running'", ("$agent", agentId)) is not null)
                throw Conflict("Сначала завершите активную аренду сотрудника.");
            using var cmd = Command(connection, tx, "UPDATE agents SET runtime_id=$runtime,provider=$provider WHERE id=$agent AND runtime_id=$demo",
                ("$runtime", runtimeId), ("$provider", provider),
                ("$agent", agentId), ("$demo", RuntimeBindings.Demo));
            if (cmd.ExecuteNonQuery() != 1) throw Conflict("Привязка уже изменена.");
            if (runtimeId == RuntimeBindings.LuisCodex)
                Execute(connection, tx, "UPDATE engineering_code_qa SET error='Ожидается запуск QA по ревизии.',updated_at=$now WHERE status='waiting' AND error=$demo",
                    ("$now",Now()), ("$demo",QaDemo));
            // Context ID and historical entries are preserved; demo and live session rows are distinct.
            Event(connection, tx, "runtime.bound", null, agentId, null,
                $"Владелец явно привязал {employee.Name} к {provider}. Предыдущая демонстрационная история сохранена отдельно по источнику.", "manual");
            return employee with { RuntimeId = runtimeId, Provider = provider, Status = "idle" };
        });
    }

    internal ClaimedRun? ClaimRun(string? workItemId, string expectedRuntime = RuntimeBindings.Demo, bool ownerChat = false,
        string? teamWorkId = null, int? teamStage = null, string? productWorkId = null, int? productStage = null,
        string? revisionWorkId = null, string? revisionId = null, int? revisionStage = null)
    {
        var live = RuntimeBindings.IsLive(expectedRuntime);
        if (expectedRuntime != RuntimeBindings.Demo && !live) throw Bad("Неизвестный runtime.");
        if ((teamWorkId is null) != (teamStage is null) || (productWorkId is null) != (productStage is null) ||
            (revisionId is null) != (revisionStage is null) || (revisionId is null) != (revisionWorkId is null) ||
            ((teamWorkId is not null ? 1 : 0) + (productWorkId is not null ? 1 : 0) + (revisionId is not null ? 1 : 0) > 1) ||
            (teamWorkId is not null || productWorkId is not null || revisionId is not null) && (!live || ownerChat || workItemId is not null))
            throw Bad("Неверный режим запуска совместной проработки.");
        if (live && string.IsNullOrWhiteSpace(workItemId) && teamWorkId is null && productWorkId is null && revisionId is null)
            throw Bad("Укажите конкретный workItemId для реального runtime.");
        RecoverExpiredWork();
        return Write<ClaimedRun?>((connection, tx) =>
        {
            WorkItemView? item;
            var teamRow = teamWorkId is not null ? AuthorizeTeamStage(connection, tx, teamWorkId, teamStage!.Value, expectedRuntime) :
                productWorkId is not null ? AuthorizeProductStage(connection, tx, productWorkId, productStage!.Value, expectedRuntime) :
                revisionId is not null ? AuthorizeProductRevisionStage(connection, tx, revisionWorkId!, revisionId, revisionStage!.Value, expectedRuntime) : null;
            var requestedWorkId = teamRow?.WorkItemId ?? workItemId;
            if (requestedWorkId is not null)
            {
                item = FindWorkItem(connection, tx, requestedWorkId);
                if (item.Status != "pending") throw Conflict("Элемент очереди не ожидает исполнения.");
                if (FindTask(connection, tx, item.TaskId).Status == "done") throw Conflict("Задача уже завершена.");
                if (Scalar(connection, tx, "SELECT id FROM work_items WHERE assignee_id=$agent AND status='running'",
                    ("$agent", item.AssigneeId)) is not null)
                    throw Conflict("У сотрудника уже есть активная аренда.");
            }
            else
            {
                var nextId = Scalar(connection, tx, """
                    SELECT w.id FROM work_items w JOIN tasks t ON t.id=w.task_id JOIN agents a ON a.id=w.assignee_id
                    WHERE w.status='pending' AND t.status <> 'done' AND a.runtime_id=$runtime AND NOT EXISTS(
                      SELECT 1 FROM work_items r WHERE r.assignee_id=w.assignee_id AND r.status='running')
                    AND NOT EXISTS(SELECT 1 FROM team_workflow_steps s WHERE s.work_item_id=w.id)
                    AND NOT EXISTS(SELECT 1 FROM product_workflow_steps s WHERE s.work_item_id=w.id)
                    AND NOT EXISTS(SELECT 1 FROM product_revision_steps s WHERE s.work_item_id=w.id)
                    AND NOT EXISTS(SELECT 1 FROM engineering_document_runs d WHERE d.work_item_id=w.id)
                    AND NOT EXISTS(SELECT 1 FROM engineering_document_reviews d WHERE d.work_item_id=w.id)
                    AND NOT EXISTS(SELECT 1 FROM engineering_pr_reviews d WHERE d.work_item_id=w.id)
                    AND NOT EXISTS(SELECT 1 FROM engineering_code_reviews d WHERE d.work_item_id=w.id)
                    AND NOT EXISTS(SELECT 1 FROM engineering_code_rounds d WHERE d.work_item_id=w.id)
                    AND NOT EXISTS(SELECT 1 FROM engineering_pr_review_retries d WHERE d.prior_work_item_id=w.id)
                    AND NOT EXISTS(SELECT 1 FROM engineering_document_revisions d WHERE d.victor_work_item_id=w.id OR d.steve_work_item_id=w.id)
                    AND NOT EXISTS(SELECT 1 FROM engineering_revision_author_retries a WHERE a.previous_victor_work_item_id=w.id)
                    AND NOT EXISTS(SELECT 1 FROM engineering_tasks e WHERE e.task_id=t.id)
                    ORDER BY w.rowid LIMIT 1
                    """, ("$runtime", RuntimeBindings.Demo)) as string;
                if (nextId is null) return null;
                item = FindWorkItem(connection, tx, nextId);
            }
            var task = FindTask(connection, tx, item.TaskId);
            if (task.ProjectId is not null || IsEngineeringDocumentWork(connection, tx, item.Id))
                throw Conflict("Инженерная задача недоступна для старой очереди выполнения.");
            if (live && Scalar(connection, tx, "SELECT work_item_id FROM runtime_workflows WHERE work_item_id=$id AND status='active'", ("$id", item.Id)) is not null)
                throw Conflict("Учебный маршрут не исполняется реальной моделью. Передайте работу явно отдельным решением.");
            var isOwnerChat = IsOwnerChatWork(connection, tx, item.Id);
            if (isOwnerChat != ownerChat) throw Conflict("Личные сообщения исполняются только через отправку в чате.");
            if (IsTeamWorkItem(connection, tx, item.Id) != (teamRow is not null))
                throw Conflict("Совместная проработка запускается только по согласованному маршруту.");
            if (teamRow is null && IsTeamContextProtected(connection, tx, item.AssigneeId))
                throw Conflict("Контекст сотрудника занят согласованным маршрутом.");
            if (teamRow is not null && (teamRow.TaskId != task.Id || teamRow.AgentId != item.AssigneeId))
                throw Conflict("Назначение этапа совместной проработки изменилось.");
            if (task.AssigneeId != item.AssigneeId) throw Conflict("Назначение на карточке и в очереди не совпадает.");
            var agent = ReadExecutionAgent(connection, tx, item.AssigneeId, item.TaskId);
            if (agent.RuntimeId != expectedRuntime || (live && agent.Id != RuntimeBindings.Employee(expectedRuntime)))
                throw Conflict(live ? "Элемент должен быть назначен сотруднику с соответствующим закреплённым runtime." : "Этот сотрудник не закреплён за демо-runtime.");
            var context = ReadContext(connection, tx, agent.Id);
            var sessionRef = Scalar(connection, tx, """
                SELECT session_ref FROM agent_runtime_sessions WHERE agent_id=$agent AND runtime_id=$runtime
                """, ("$agent", agent.Id), ("$runtime", agent.RuntimeId)) as string;
            var attempt = checked((int)(long)(Scalar(connection, tx,
                "SELECT COALESCE(MAX(attempt),0) FROM agent_runs WHERE work_item_id=$item", ("$item", item.Id)) ?? 0L) + 1);
            // Adapter deadline is shorter than lease; lease is the final fence against late output.
            var origin = RuntimeBindings.Origin(expectedRuntime);
            var label = RuntimeBindings.Label(expectedRuntime);
            var expires = DateTimeOffset.UtcNow.AddSeconds(live ? 120 : 15).ToString("O", CultureInfo.InvariantCulture);
            var leased = UpdateWorkItem(connection, tx, item, "running", checked(item.Fence + 1), expires, null,
                "work.claimed", $"{label}: оркестратор получил аренду.", origin);
            var run = new RuntimeRunView(Guid.NewGuid().ToString("N"), leased.Id, task.Id, agent.Id,
                agent.RuntimeId, leased.Fence, attempt, "running", Now(), null, null, null, sessionRef);
            Execute(connection, tx, """
                INSERT INTO agent_runs(id,work_item_id,task_id,agent_id,runtime_id,fence,attempt,status,created_at,session_ref)
                VALUES($id,$item,$task,$agent,$runtime,$fence,$attempt,'running',$now,$session)
                """, ("$id", run.Id), ("$item", leased.Id), ("$task", task.Id), ("$agent", agent.Id),
                ("$runtime", run.RuntimeId), ("$fence", run.Fence), ("$attempt", attempt),
                ("$now", run.CreatedAt), ("$session", sessionRef));
            Event(connection, tx, "runtime.started", agent.Id, null, task.Id,
                $"{label}: запуск {run.Id}, попытка {attempt}.", origin);
            if (teamWorkId is not null)
            {
                RecordTeamStageClaim(connection, tx, teamWorkId, teamStage!.Value, run);
                task = task with { Description = TeamStagePrompt(connection, tx, teamWorkId, teamStage.Value) };
            }
            else if (productWorkId is not null)
            {
                RecordProductStageClaim(connection, tx, productWorkId, productStage!.Value, run);
                task = task with { Description = ProductStagePrompt(connection, tx, productWorkId, productStage.Value) };
            }
            else if (revisionId is not null)
            {
                RecordProductRevisionStageClaim(connection, tx, revisionWorkId!, revisionId, revisionStage!.Value, run);
                task = task with { Description = ProductRevisionStagePrompt(connection, tx, revisionWorkId!, revisionId, revisionStage.Value) };
            }
            return new ClaimedRun(run, new AgentExecutionRequest(run.Id, attempt, agent, task, context, sessionRef,
                teamWorkId is not null || productWorkId is not null || revisionId is not null || IsConsultationWork(connection, tx, item.Id), isOwnerChat,
                agent.Id == TeamProjectManager && expectedRuntime == RuntimeBindings.SamClaude &&
                (productWorkId is not null && productStage == 2 || revisionId is not null && revisionStage == 3)));
        });
    }

    internal RuntimeRunView CompleteRun(string runId, AgentExecutionResult result)
    {
        // An expired lease is recovered in a separate commit before checking its fence.
        RecoverExpiredWork();
        return Write((connection, tx) =>
        {
            var run = FindRun(connection, tx, runId);
            RecordRunUsage(connection, tx, run, result.Usage);
            if (run.Status != "running") return run;
            var live = RuntimeBindings.IsLive(run.RuntimeId);
            var origin = RuntimeBindings.Origin(run.RuntimeId);
            var label = RuntimeBindings.Label(run.RuntimeId);
            var item = FindWorkItem(connection, tx, run.WorkItemId);
            var task = FindTask(connection, tx, run.TaskId);
            var agent = ReadExecutionAgent(connection, tx, run.AgentId, task.Id);
            var preservesLease = item.Status == "running" && item.Fence == run.Fence && item.AssigneeId == run.AgentId;
            if (!preservesLease || item.LeaseExpiresAt is null ||
                DateTimeOffset.Parse(item.LeaseExpiresAt, CultureInfo.InvariantCulture) <= DateTimeOffset.UtcNow ||
                task.AssigneeId != run.AgentId || agent.RuntimeId != run.RuntimeId || task.Status == "done")
            {
                var interrupted = FinishRun(connection, tx, run, "interrupted", live
                    ? "Аренда или назначение изменилось; результат не сохранён, исход внешнего запуска неизвестен."
                    : "Аренда или назначение изменилось; результат отброшен.", null, run.SessionRef);
                if (preservesLease)
                    _ = UpdateWorkItem(connection, tx, item, "blocked", checked(item.Fence + 1), null,
                        interrupted.Error, "work.blocked", interrupted.Error!, origin);
                BlockEngineeringDocumentForWork(connection, tx, item.Id, EngineeringDocumentInterrupted);
                return interrupted;
            }

            var outcome = ExecutionOutcomes.Contains(result.Outcome) ? result.Outcome : "failed";
            if (outcome == "budget" && run.RuntimeId is not (RuntimeBindings.Claude or RuntimeBindings.SamClaude or RuntimeBindings.FoxyClaude)) outcome = "failed";
            var output = result.Output?.Trim() ?? "";
            var sessionRef = string.IsNullOrWhiteSpace(result.SessionRef) ? run.SessionRef : result.SessionRef.Trim();
            var recipient = result.MessageToAgentId;
            var message = result.MessageText?.Trim();
            var proposal = result.Consultation;
            var productPlanning = IsClaimedProductPlanning(connection, tx, run);
            var engineeringRow = FindEngineeringDocument(connection, tx, run.TaskId);
            var engineeringDocument = engineeringRow is not null && engineeringRow.WorkItemId == item.Id;
            var correctionParent=CodeCorrectionTask(connection,tx,item.Id);
            var codeRow = FindEngineeringCode(connection, tx, correctionParent ?? run.TaskId);
            var engineeringCode = codeRow is not null && (correctionParent is not null || codeRow.WorkItemId == item.Id);
            EngineeringCodeChange[]? codeChanges = null;
            var engineeringReview = FindEngineeringReviewByWork(connection, tx, item.Id);
            var correction = FindEngineeringRevisionByWork(connection, tx, item.Id);
            var correctionAuthor = correction is not null && correction.VictorWorkItemId == item.Id;
            EngineeringDocumentProposal? engineeringProposal = null;
            EngineeringReviewVerdict? engineeringVerdict = null;
            var revisionDocumentTooLarge = false;
            // Only recognize our own bounded diagnostic or a successful result whose measured
            // JSON length is excessive. Do not expose arbitrary provider response/error text.
            var revisionOutputTooLarge = correctionAuthor &&
                (outcome == "succeeded" && output.Length > CodexCliRuntimeAdapter.RevisionResponseLimit ||
                 outcome == "failed" && output == CodexCliRuntimeAdapter.RevisionOutputTooLargeError);
            var originalOutput = output;
            if (live)
            {
                // An opaque real session handle is never returned in the public run or stored as checkpoint text.
                output = RedactSession(output, run.SessionRef, sessionRef);
                if (message is not null) message = RedactSession(message, run.SessionRef, sessionRef);
                if (proposal is not null) proposal = proposal with { Question = RedactSession(proposal.Question, run.SessionRef, sessionRef) };
            }
            // Validate normalized text-only output before touching either the context or the queue.
            if (outcome == "succeeded" && (output.Length < 1 || output.Length > (correctionAuthor ? CodexCliRuntimeAdapter.RevisionResponseLimit : engineeringCode ? EngineeringCodeGateway.MaxProposalChars : engineeringDocument ? EngineeringDocumentMaxOutputChars : productPlanning ? ProductPlanningMaxOutputChars : 4000) ||
                ((productPlanning || engineeringDocument || engineeringCode || engineeringReview is not null || correction is not null) && proposal is not null) || sessionRef?.Length > 500 ||
                (live && (!Guid.TryParse(sessionRef, out _) || (run.SessionRef is not null && !string.Equals(run.SessionRef, sessionRef, StringComparison.OrdinalIgnoreCase)) ||
                    recipient is not null || message is not null)) ||
                (recipient is null) != string.IsNullOrWhiteSpace(message) || message?.Length > 4000 ||
                (recipient is not null && (recipient == run.AgentId || Scalar(connection, tx,
                    "SELECT id FROM agents WHERE id=$id", ("$id", recipient)) is null))))
            {
                outcome = "failed";
                output = "Адаптер вернул недопустимый текстовый результат.";
            }
            if (engineeringCode && outcome == "succeeded" &&
                (originalOutput != output || (correctionParent is not null
                    ? !ParseCorrection(connection, tx, codeRow!, run, sessionRef, output, out codeChanges)
                    : !CodeProposalAuthorized(connection, tx, run, codeRow!) ||
                      !TryParseCodeProposal(connection, tx, output, run, sessionRef, codeRow!, out codeChanges))))
            {
                outcome = "failed";
                output = CodeProposalProtocol.Rejection(output);
            }
            if (engineeringDocument && outcome == "succeeded" &&
                (!EngineeringDocumentProposalAuthorized(connection, tx, run, engineeringRow!) || originalOutput != output ||
                 !TryParseEngineeringDocumentProposal(output, run, sessionRef, out engineeringProposal, revision: false, out _)))
            {
                outcome = "failed";
                output = "Инженерное предложение не соответствует разрешённому формату или рабочее место изменилось.";
            }
            if (engineeringReview is not null && outcome == "succeeded" &&
                (!EngineeringReviewAuthorized(connection, tx, run, engineeringReview) || originalOutput != output ||
                 !TryParseEngineeringReviewVerdict(output, run, sessionRef, out engineeringVerdict)))
            {
                outcome = "failed";
                output = "Результат инженерного ревью не соответствует разрешённому формату или исходный документ изменился.";
            }
            if (correction is not null && outcome == "succeeded" &&
                (!RevisionRunAuthorized(connection, tx, run, correction, correctionAuthor) || originalOutput != output ||
                    (correctionAuthor
                        ? !TryParseEngineeringDocumentProposal(output, run, sessionRef, out engineeringProposal, revision: true, out revisionDocumentTooLarge) ||
                            engineeringProposal!.Sha256 == correction.View.PreviousDocumentSha256
                        : !TryParseEngineeringReviewVerdict(output, run, sessionRef, out engineeringVerdict))))
            {
                outcome = "failed";
                output = "Результат исправления или повторного ревью не прошёл проверку.";
            }
            var acceptance = IsAcceptanceCard(connection,tx,run.TaskId);
            AcceptanceResult? verdict = null;
            if (acceptance)
            {
                if (outcome=="succeeded" && proposal is null && originalOutput==output)
                    verdict = ParseAcceptance(connection,tx,run,output,sessionRef);
                if (verdict is null)
                {
                    if (outcome=="succeeded") outcome="failed";
                    output=$"Приёмка не подтверждена ({outcome}). Проверьте SHA, формат ответа и провайдера. Автоматического повтора нет.";
                }
            }
            var qa = IsQaCard(connection, tx, run.TaskId);
            CodeQaReport? report = null;
            if (qa)
            {
                if (outcome == "succeeded" && proposal is null && originalOutput == output)
                    report = ParseQa(connection, tx, run, output);
                if (report is null)
                {
                    if (outcome == "succeeded") outcome = "failed";
                    output = $"QA не подтверждено ({outcome}). Проверьте Codex, формат ответа и актуальность SHA. Автоматического повтора нет.";
                }
            }
            if (outcome != "succeeded")
            {
                if (engineeringCode) output = outcome switch
                {
                    "quota" => "Предложение исходников остановлено: лимит провайдера. Автоматический повтор запрещён.",
                    "budget" => "Предложение исходников остановлено: лимит бюджета. Автоматический повтор запрещён.",
                    "timeout" => "Предложение исходников не получено до истечения времени. Автоматический повтор запрещён.",
                    "unavailable" => "Провайдер разработчика недоступен. Автоматический повтор запрещён.",
                    "failed" when output == CodeProposalProtocol.Restricted => CodeProposalProtocol.Restricted,
                    "failed" when output == CodeProposalProtocol.InvalidProposal => CodeProposalProtocol.InvalidProposal,
                    _ => "Предложение исходников не подтверждено. Автоматический повтор запрещён."
                };
                if (correctionAuthor) output = revisionOutputTooLarge ? CodexCliRuntimeAdapter.RevisionOutputTooLargeError :
                    revisionDocumentTooLarge ? RevisionDocumentTooLargeError : outcome switch
                    {
                        "quota" => $"Исправление документа остановлено: адаптер {(run.RuntimeId == RuntimeBindings.FoxyClaude ? "Claude Code" : "Codex")} вернул ограничение квоты. Автоматического повтора нет.",
                        "timeout" => "Исправление документа не подтверждено за отведённое время. Автоматического повтора нет.",
                        "unavailable" => "Исправление документа недоступно: закреплённый адаптер не готов. Автоматического повтора нет.",
                        _ => "Исправление документа не подтверждено. Автоматического повтора нет."
                    };
                if (engineeringDocument) output = "Инженерное предложение не подтверждено. Автоматического повтора нет.";
                if (engineeringReview is not null || (correction is not null && !correctionAuthor)) output = outcome switch
                {
                    "budget" => "Инженерное ревью остановлено по локальному бюджету запуска Claude Code. Автоматического повтора нет.",
                    "quota" => $"Инженерное ревью остановлено: адаптер {(run.RuntimeId == RuntimeBindings.VictorCodex ? "Codex" : "Claude Code")} вернул ограничение квоты. Автоматического повтора нет.",
                    "timeout" => "Инженерное ревью не подтверждено за отведённое время. Автоматического повтора нет.",
                    "unavailable" => "Инженерное ревью недоступно: закреплённый адаптер не готов. Автоматического повтора нет.",
                    _ => "Инженерное ревью не подтверждено. Автоматического повтора нет."
                };
                var error = output.Length == 0 ? "Адаптер завершился без результата." : Bound(output, 4000);
                var failed = FinishRun(connection, tx, run, outcome, error, null, run.SessionRef);
                _ = UpdateWorkItem(connection, tx, item, "blocked", item.Fence, null, error,
                    "work.blocked", $"{label}: исполнение остановлено; требуется явный повтор или передача.", origin);
                BlockEngineeringDocumentForWork(connection, tx, item.Id, error);
                return failed;
            }

            // The SQLite transaction is the sole commit point: run, context, message and work item are atomic.
            var fullProductOutput = productPlanning ? output : null;
            if (productPlanning) output = ClipProductCheckpoint(output);
            if (engineeringProposal is not null)
                output = $"Предложен файл {EngineeringDocumentPath}, SHA-256 {engineeringProposal.Sha256}. Файл ещё не записан; требуется подтверждение.";
            if (codeChanges is not null)
                output = $"Предложены изменения исходников ({codeChanges.Length} файлов), SHA-256 {CodeHash(codeRow!.View.Baselines, codeChanges)}. Файлы ещё не записаны; требуется подтверждение.";
            if(correctionParent is not null && codeChanges is not null)
                output=$"Подготовлена доработка по замечаниям ревью. SHA-256 {CodeHash(codeRow!.View.Baselines,codeChanges)}. Ожидается проверка перед публикацией.";
            var ownerChat = IsOwnerChatWork(connection, tx, item.Id);
            AppendContextEntry(connection, tx, run.AgentId, "checkpoint", output, ownerChat ? null : verdict?.Qa.TaskId ?? correctionParent ?? correction?.View.TaskId ?? engineeringReview?.View.TaskId ?? task.Id, origin, null);
            if (sessionRef is not null)
                Execute(connection, tx, """
                    INSERT INTO agent_runtime_sessions(agent_id,runtime_id,session_ref,updated_at)
                    VALUES($agent,$runtime,$session,$now)
                    ON CONFLICT(agent_id,runtime_id) DO UPDATE SET session_ref=excluded.session_ref,updated_at=excluded.updated_at
                    """, ("$agent", run.AgentId), ("$runtime", run.RuntimeId), ("$session", sessionRef), ("$now", Now()));
            if (recipient is not null)
                InsertMessage(connection, tx, run.AgentId, recipient, message!, task.Id,
                    run.AgentId == "victor" && recipient == "foxy" ? "review.requested" : "message.sent", origin);
            var succeeded = FinishRun(connection, tx, run, "succeeded", null, output, sessionRef);
            if (fullProductOutput is not null) SaveProductOutput(connection, tx, succeeded.Id, fullProductOutput, "terminal");
            if (codeChanges is not null)
            {
                if (correctionParent is not null) SaveCorrection(connection,tx,succeeded,codeRow!.View,codeChanges);
                else SaveEngineeringCodeProposal(connection, tx, succeeded, codeRow!, codeChanges);
            }
            if (engineeringProposal is not null)
            {
                if (correction is not null) SaveEngineeringRevisionProposal(connection, tx, succeeded, correction, engineeringProposal);
                else SaveEngineeringDocumentProposal(connection, tx, succeeded, engineeringProposal);
            }
            if (engineeringReview is not null && engineeringVerdict is not null)
                SaveEngineeringReviewVerdict(connection, tx, succeeded, engineeringReview, engineeringVerdict, output);
            if (correction is not null && engineeringVerdict is not null)
                SaveEngineeringRevisionVerdict(connection, tx, succeeded, correction, engineeringVerdict);
            if (report is not null) FinishQa(connection, tx, succeeded, report);
            if (verdict is not null) FinishAcceptance(connection,tx,succeeded,verdict);
            if (!acceptance && !qa && !engineeringDocument && !engineeringCode && engineeringReview is null && correction is null && !IsTeamWorkItem(connection, tx, item.Id))
                ProcessConsultationResult(connection, tx, succeeded, proposal, output);
            if (ownerChat)
                Event(connection, tx, "chat.answered", run.AgentId, null, task.Id, "Сотрудник ответил владельцу.", origin);
            if (live || !AdvanceDemoWorkflow(connection, tx, item, run))
                _ = UpdateWorkItem(connection, tx, item, "completed", item.Fence, null,
                    acceptance ? "Решение по PR сохранено." : qa ? "Заключение передано Стиву." : live ? $"{label}: текстовый результат сохранён; статус карточки не изменён." : "ДЕМО: сценарный шаг сохранён; статус карточки не изменён.", "work.completed",
                    acceptance ? "Этап приёмки завершён." : qa ? "Заключение QA сохранено." : $"{label}: исполнение завершено; не независимая приёмка.", origin);
            return succeeded;
        });
    }

    internal RuntimeRunView CancelRun(string runId)
    {
        RecoverExpiredWork();
        return Write((connection, tx) =>
        {
            var run = FindRun(connection, tx, runId);
            if (run.Status != "running") return run;
            var live = RuntimeBindings.IsLive(run.RuntimeId);
            var item = FindWorkItem(connection, tx, run.WorkItemId);
            var interrupted = FinishRun(connection, tx, run, "interrupted", live
                ? "Внешнее исполнение прервано; результат не сохранён, исход неизвестен. Повтор только явно."
                : "Исполнение прервано; результат отброшен.", null, run.SessionRef);
            if (item.Status == "running" && item.Fence == run.Fence)
                _ = UpdateWorkItem(connection, tx, item, live ? "blocked" : "pending", checked(item.Fence + 1), null,
                    interrupted.Error, live ? "work.blocked" : "work.recovered", interrupted.Error!, RuntimeBindings.Origin(run.RuntimeId));
            BlockEngineeringDocumentForWork(connection, tx, item.Id, EngineeringDocumentInterrupted);
            return interrupted;
        });
    }

    public WorkItemView HandoffWork(string id, HandoffWorkRequest request)
    {
        var expectedFence = RequiredFence(request.ExpectedFence, "expectedFence");
        var assignee = Required(request.AssigneeId, "assigneeId", 100);
        var reason = Required(request.Reason, "reason", 1000);
        RecoverExpiredWork();
        return Write((connection, tx) =>
        {
            var item = FindWorkItem(connection, tx, id);
            if (IsEngineeringDocumentWork(connection, tx, item.Id) || FindTask(connection, tx, item.TaskId).ProjectId is not null)
                throw Conflict("Инженерная задача недоступна для передачи в старой очереди.");
            CheckFence(item, expectedFence);
            if (IsConsultationWork(connection, tx, item.Id)) throw Conflict("Адресная консультация не передаётся другому сотруднику.");
            if (IsOwnerChatWork(connection, tx, item.Id)) throw Conflict("Личное сообщение нельзя передать другому сотруднику.");
            if (IsTeamWorkItem(connection, tx, item.Id)) throw Conflict("Маршрут совместной проработки фиксирован и не передаётся.");
            if (item.Status == "running") throw Conflict("Сначала завершите или дождитесь истечения аренды.");
            if (item.AssigneeId == assignee) throw Bad("Передача требует другого сотрудника.");
            if (FindTask(connection, tx, item.TaskId).Status == "done") throw Conflict("Задача уже завершена.");
            EnsureAgent(connection, tx, assignee);
            // A manual decision supersedes the fictional automatic demo route.
            Execute(connection, tx, "UPDATE runtime_workflows SET status='cancelled' WHERE work_item_id=$id AND status='active'", ("$id", id));
            return ReassignWork(connection, tx, item, assignee, reason, "manual");
        });
    }

    public WorkItemView CreateRuntimeDemoScenario() => Write((connection, tx) =>
    {
        if (Scalar(connection, tx, "SELECT id FROM agents WHERE id IN ('kitty','sam','victor','foxy') AND runtime_id<>$demo LIMIT 1", ("$demo", RuntimeBindings.Demo)) is not null)
            throw Conflict("Учебный маршрут недоступен после привязки его участника к реальной модели.");
        var task = InsertTask(connection, tx, Guid.NewGuid().ToString("N"),
            "ДЕМО: Китти → Сэм → Виктор → Фокси", "Проверка маршрута оркестратора; не реальная инженерная работа или независимое ревью.", "kitty", "medium");
        var id = Guid.NewGuid().ToString("N");
        var now = Now();
        Execute(connection, tx, """
            INSERT INTO work_items(id,task_id,assignee_id,status,fence,created_at,updated_at)
            VALUES($id,$task,'kitty','pending',0,$now,$now)
            """, ("$id", id), ("$task", task.Id), ("$now", now));
        Execute(connection, tx, "INSERT INTO runtime_workflows(work_item_id,stage,status) VALUES($id,0,'active')", ("$id", id));
        Event(connection, tx, "task.created", null, "kitty", task.Id, "ДЕМО: создан маршрут команды.", "scripted-demo");
        Event(connection, tx, "work.queued", null, "kitty", task.Id, "ДЕМО: поставлен сценарий оркестратора.", "scripted-demo");
        return FindWorkItem(connection, tx, id);
    });

    private static bool AdvanceDemoWorkflow(SqliteConnection connection, SqliteTransaction tx, WorkItemView item, RuntimeRunView run)
    {
        var stageValue = Scalar(connection, tx, "SELECT stage FROM runtime_workflows WHERE work_item_id=$id AND status='active'", ("$id", item.Id));
        if (stageValue is not long stage || stage < 0 || stage >= DemoStages.Length || DemoStages[stage] != run.AgentId)
            return false;
        if (stage == DemoStages.Length - 1)
        {
            Execute(connection, tx, "UPDATE runtime_workflows SET status='completed' WHERE work_item_id=$id", ("$id", item.Id));
            return false;
        }
        var next = DemoStages[stage + 1];
        if (Scalar(connection, tx, "SELECT id FROM agents WHERE id=$next AND runtime_id=$demo", ("$next", next), ("$demo", RuntimeBindings.Demo)) is null)
        {
            Execute(connection, tx, "UPDATE runtime_workflows SET status='cancelled' WHERE work_item_id=$id", ("$id", item.Id));
            Event(connection, tx, "work.demo.stopped", null, null, item.TaskId,
                "ДЕМО-маршрут остановлен перед сотрудником, закреплённым за реальной моделью. Реальных вызовов нет.", "scripted-demo");
            return false;
        }
        _ = ReassignWork(connection, tx, item, next, "ДЕМО: передача по учебному маршруту, без смены AI сотрудника.", "scripted-demo");
        Execute(connection, tx, "UPDATE runtime_workflows SET stage=$stage WHERE work_item_id=$id", ("$stage", stage + 1), ("$id", item.Id));
        return true;
    }

    private static WorkItemView ReassignWork(SqliteConnection connection, SqliteTransaction tx, WorkItemView item,
        string assignee, string reason, string origin)
    {
        var now = Now();
        var fence = checked(item.Fence + 1);
        using var cmd = Command(connection, tx, """
            UPDATE work_items SET assignee_id=$assignee,status='pending',fence=$newFence,lease_expires_at=NULL,note=$reason,updated_at=$now
            WHERE id=$id AND fence=$fence AND assignee_id=$previous
            """, ("$assignee", assignee), ("$newFence", fence), ("$reason", reason), ("$now", now),
            ("$id", item.Id), ("$fence", item.Fence), ("$previous", item.AssigneeId));
        if (cmd.ExecuteNonQuery() != 1) throw Conflict("Элемент очереди уже изменён.");
        using var taskCmd = Command(connection, tx,
            "UPDATE tasks SET assignee_id=$assignee,updated_at=$now WHERE id=$task AND assignee_id=$previous AND status<>'done'",
            ("$assignee", assignee), ("$now", now), ("$task", item.TaskId), ("$previous", item.AssigneeId));
        if (taskCmd.ExecuteNonQuery() != 1) throw Conflict("Назначение задачи уже изменилось.");
        Event(connection, tx, "work.handed_off", item.AssigneeId, assignee, item.TaskId, reason, origin);
        return item with { AssigneeId = assignee, Status = "pending", Fence = fence, LeaseExpiresAt = null, Note = reason, UpdatedAt = now };
    }

    private static AgentView ReadExecutionAgent(SqliteConnection connection, SqliteTransaction tx, string agentId, string? taskId)
    {
        using var cmd = Command(connection, tx,
            "SELECT name,role,provider,skills_json,runtime_id,context_id,instructions FROM agents WHERE id=$id", ("$id", agentId));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) throw new OfficeApiException(404, "Сотрудник не найден.");
        return new AgentView(agentId, reader.GetString(0), reader.GetString(1), "working", reader.GetString(2),
            JsonSerializer.Deserialize<string[]>(reader.GetString(3)) ?? [], taskId, reader.GetString(4), reader.GetString(5), reader.GetString(6));
    }

    private static RuntimeRunView FindRun(SqliteConnection connection, SqliteTransaction tx, string id)
    {
        using var cmd = Command(connection, tx, $"SELECT {RunColumns} FROM agent_runs WHERE id=$id", ("$id", id));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadRun(reader) : throw new OfficeApiException(404, "Запуск не найден.");
    }

    private static RuntimeRunView ReadRun(SqliteDataReader reader) => new(reader.GetString(0), reader.GetString(1),
        reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetInt64(5), reader.GetInt32(6),
        reader.GetString(7), reader.GetString(8), NullableString(reader, 9), NullableString(reader, 10),
        NullableString(reader, 11), NullableString(reader, 12));

    private static RuntimeRunView FinishRun(SqliteConnection connection, SqliteTransaction tx, RuntimeRunView run,
        string status, string? error, string? output, string? sessionRef)
    {
        var now = Now();
        using var cmd = Command(connection, tx, """
            UPDATE agent_runs SET status=$status,finished_at=$now,error=$error,output=$output,session_ref=$session
            WHERE id=$id AND status='running' AND fence=$fence
            """, ("$status", status == "budget" ? "failed" : status), ("$now", now), ("$error", error), ("$output", output), ("$session", sessionRef),
            ("$id", run.Id), ("$fence", run.Fence));
        if (cmd.ExecuteNonQuery() != 1) throw Conflict("Запуск уже изменён.");
        if (status == "budget")
            Execute(connection, tx, "INSERT INTO agent_run_failure_kinds(run_id,kind) VALUES($id,'budget')", ("$id", run.Id));
        var type = status == "succeeded" ? "runtime.succeeded" : status == "interrupted" ? "runtime.interrupted" : "runtime.failed";
        Event(connection, tx, type, run.AgentId, null, run.TaskId, $"{RuntimeBindings.Label(run.RuntimeId)}: запуск {run.Id} — {status}.", RuntimeBindings.Origin(run.RuntimeId));
        return run with { Status = status, FinishedAt = now, Error = error, Output = output, SessionRef = sessionRef };
    }

    private static string? InterruptRunForLease(SqliteConnection connection, SqliteTransaction tx, WorkItemView item, string reason)
    {
        var runId = Scalar(connection, tx, "SELECT id FROM agent_runs WHERE work_item_id=$id AND fence=$fence AND status='running'",
            ("$id", item.Id), ("$fence", item.Fence)) as string;
        if (runId is not null)
        {
            var run = FindRun(connection, tx, runId);
            _ = FinishRun(connection, tx, run, "interrupted", reason + (RuntimeBindings.IsLive(run.RuntimeId)
                ? ": результат не сохранён, исход внешнего запуска неизвестен." : ": результат не сохранён."), null, run.SessionRef);
            return RuntimeBindings.Origin(run.RuntimeId);
        }
        return null;
    }

    private static string RedactSession(string value, params string?[] refs)
    {
        foreach (var reference in refs)
            if (Guid.TryParse(reference, out _))
                value = value.Replace(reference!, "[session redacted]", StringComparison.OrdinalIgnoreCase);
        return value;
    }

    private static string Bound(string value, int max) => value.Length <= max ? value : value[..max];
}
