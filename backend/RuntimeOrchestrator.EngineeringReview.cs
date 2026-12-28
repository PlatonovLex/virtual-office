namespace VirtualOffice.Api;

public sealed record EngineeringReviewCapabilityView(bool Available, string? Reason, bool Busy, bool Automatic);

public sealed partial class RuntimeOrchestrator
{
    public EngineeringReviewCapabilityView EngineeringReviewCapability(EngineeringDocumentGateway gateway)
    {
        var automatic = _store.EngineeringReviewAutomationEnabled();
        var busy = _dispatch.CurrentCount == 0;
        lock (_control)
        {
            if (_draining || _lifetime.ApplicationStopping.IsCancellationRequested)
                return new(false, "Офис останавливается.", busy, automatic);
            if (gateway.PublicationEnabled) return new(false, "Ревью выполняется после публикации Pull Request в GitHub; локальное ревью не является обязательным этапом.", busy, automatic);
            if (!gateway.ReviewEnabled) return new(false, "Автоматическое инженерное ревью не разрешено конфигурацией.", busy, automatic);
            if (_claudeAdapter is not ClaudeCodeRuntimeAdapter || !_store.EngineeringReviewBindingsReady())
                return new(false, "Нужны закреплённые Стив (Claude Code) и Виктор (Codex).", busy, automatic);
            return new(true, null, busy, automatic);
        }
    }

    public EngineeringReviewCapabilityView SetEngineeringReviewAutomation(EngineeringDocumentGateway gateway, bool enabled)
    {
        lock (_control)
        {
            if (enabled && (_draining || _lifetime.ApplicationStopping.IsCancellationRequested || gateway.PublicationEnabled || !gateway.ReviewEnabled ||
                _claudeAdapter is not ClaudeCodeRuntimeAdapter || !_store.EngineeringReviewBindingsReady()))
                throw new OfficeApiException(409, "Автоматическое ревью недоступно; настройка не изменена.");
            _store.SetEngineeringReviewAutomation(enabled);
        }
        return EngineeringReviewCapability(gateway);
    }

    // This narrow dispatcher consumes only durable, verified applied documentation work.
    // It never takes generic backlog, changes employee bindings, retries a provider, or publishes Git.
    internal async Task DispatchEngineeringReviewAsync(EngineeringProjectRegistry projects, EngineeringDocumentGateway gateway,
        CancellationToken cancellationToken)
    {
        if (gateway.PublicationEnabled || !gateway.ReviewEnabled || !_store.EngineeringReviewAutomationEnabled() ||
            _claudeAdapter is not ClaudeCodeRuntimeAdapter || !_store.EngineeringReviewBindingsReady()) return;
        if (!await _dispatch.WaitAsync(0, cancellationToken)) return;
        var changed = false;
        try
        {
            if (!EngineeringReviewCapability(gateway).Available || !_store.EngineeringReviewAutomationEnabled()) return;
            var taskId = _store.PendingEngineeringDocumentReviews().FirstOrDefault();
            if (taskId is null) return;
            var task = _store.GetEngineeringTask(taskId);
            var doc = _store.GetEngineeringDocument(taskId);
            if (doc?.Status != "applied" || doc.ProposalContent is null || doc.ProposalSha256 is null) return;
            var project = projects.Get(task.ProjectId);
            var check = await gateway.CheckReviewAsync(project, task, doc.ProposalContent, doc.ProposalSha256, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            EngineeringDocumentReviewStart start;
            lock (_control)
            {
                if (_draining || _lifetime.ApplicationStopping.IsCancellationRequested || !_store.EngineeringReviewAutomationEnabled()) return;
                if (!check.Success || check.Context is null)
                {
                    _store.BlockPendingEngineeringDocumentReview(taskId, project, doc.ProposalSha256,
                        "Файл рабочей копии не прошёл проверку. AI не вызван; требуется разбор.");
                    changed = true;
                    return;
                }
                start = _store.StartEngineeringDocumentReview(taskId, project, doc.ProposalSha256, check.Context);
            }
            if (start.Claim is null) return;
            changed = true;
            // An accepted call has the existing timeout/fence/usage/cancellation semantics;
            // managed restart waits for the same dispatch gate and does not interrupt it.
            try
            {
                await ExecuteClaimedAsync(start.Claim, CancellationToken.None, async ct =>
                {
                    var currentTask = _store.GetEngineeringTask(taskId);
                    var currentDoc = _store.GetEngineeringDocument(taskId);
                    if (currentDoc?.Status != "applied" || currentDoc.RunId != doc.RunId || currentDoc.ProposalSha256 != doc.ProposalSha256 ||
                        currentDoc.WorkspaceId != doc.WorkspaceId || currentDoc.ProposalContent != doc.ProposalContent) return false;
                    var final = await gateway.CheckReviewAsync(project, currentTask, doc.ProposalContent, doc.ProposalSha256, ct);
                    return final.Success && final.Context == check.Context;
                });
            }
            catch
            {
                try { _store.CancelRun(start.Claim.Run.Id); } catch { /* retain original failure */ }
                _logger.LogWarning("Accepted engineering review did not complete normally; no automatic replay.");
            }
        }
        finally
        {
            _dispatch.Release();
            if (changed) await NotifyAsync();
        }
    }
}
