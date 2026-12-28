namespace VirtualOffice.Api;

public sealed record EngineeringPublicationCapabilityView(bool Available, string? Reason, bool Busy, bool Automatic);

public sealed partial class RuntimeOrchestrator
{
    public EngineeringPublicationCapabilityView EngineeringPublicationCapability(EngineeringDocumentGateway documents,
        GitHubPullRequestGateway github)
    {
        var automatic = _store.EngineeringPublicationAutomationEnabled();
        var busy = _dispatch.CurrentCount == 0;
        lock (_control)
        {
            if (_draining || _lifetime.ApplicationStopping.IsCancellationRequested)
                return new(false, "Офис останавливается.", busy, automatic);
            if (!documents.PublicationEnabled)
                return new(false, "GitHub-публикация не разрешена конфигурацией.", busy, automatic);
            if (!github.Available)
                return new(false, "Нужен настроенный GitHub CLI и явное разрешение публикации.", busy, automatic);
            // Availability is structural. Authenticated repository access is independently
            // checked through gh before arming; branch protection/approval is not inferred.
            return new(true, null, busy, automatic);
        }
    }

    public async Task<EngineeringPublicationCapabilityView> SetEngineeringPublicationAutomationAsync(
        EngineeringProjectRegistry projects, EngineeringDocumentGateway documents, GitHubPullRequestGateway github,
        bool enabled, CancellationToken cancellationToken)
    {
        if (!enabled)
        {
            lock (_control) _store.SetEngineeringPublicationAutomation(false);
            await NotifyAsync();
            return EngineeringPublicationCapability(documents, github);
        }
        if (!await _dispatch.WaitAsync(0, cancellationToken))
            throw new OfficeApiException(409, "Офис выполняет работу; публикация ещё не включена.");
        try
        {
            var cap = EngineeringPublicationCapability(documents, github);
            if (!cap.Available) throw new OfficeApiException(409, cap.Reason!);
            // No credentials are accepted by this endpoint. Native gh uses an existing
            // authorized normal-user login, with exact repository permission verification.
            var allowed = await github.PreflightAsync(projects.Get("virtual-office"), cancellationToken);
            if (!allowed.Success) throw new OfficeApiException(409, "GitHub CLI не подтвердил доступ к нужному репозиторию; публикация не включена.");
            lock (_control)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_draining || _lifetime.ApplicationStopping.IsCancellationRequested)
                    throw new OfficeApiException(409, "Офис останавливается; публикация не включена.");
                // The owner selected PR-first. Never run the old local-only reviewer as an
                // implicit prerequisite or a substitute for a GitHub pull request.
                _store.SetEngineeringReviewAutomation(false);
                _store.SetEngineeringPublicationAutomation(true);
            }
        }
        finally { _dispatch.Release(); }
        await NotifyAsync();
        return EngineeringPublicationCapability(documents, github);
    }

    // All stages run through the same gate as native model calls. A managed restart
    // cannot interrupt a reserved commit/push/PR operation between confirmed stages.
    internal async Task DispatchEngineeringPublicationAsync(EngineeringProjectRegistry projects,
        EngineeringDocumentGateway documents, GitHubPullRequestGateway github, CancellationToken cancellationToken)
    {
        if (!documents.PublicationEnabled || !github.Available || !_store.EngineeringPublicationAutomationEnabled()) return;
        if (!await _dispatch.WaitAsync(0, cancellationToken)) return;
        EngineeringDocumentPublicationView? current = null;
        var changed = false;
        try
        {
            if (!EngineeringPublicationCapability(documents, github).Available || !_store.EngineeringPublicationAutomationEnabled()) return;
            var id = _store.PendingEngineeringPublications().FirstOrDefault();
            if (id is null) return;
            var task = _store.GetEngineeringTask(id);
            var doc = _store.GetEngineeringDocument(id);
            if (doc?.Status != "applied" || doc.ProposalContent is null || doc.ProposalSha256 is null) return;
            var project = projects.Get(task.ProjectId);
            lock (_control)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_draining || _lifetime.ApplicationStopping.IsCancellationRequested || !_store.EngineeringPublicationAutomationEnabled()) return;
                var reservation = _store.ReserveEngineeringPublication(id, project, doc.ProposalSha256);
                if (!reservation.Reserved) return;
                current = reservation.View;
            }
            changed = true;
            await NotifyAsync();

            current = await EngineeringPublicationPipeline.RunAsync(current!, new(
                ct => github.PreflightAsync(project, ct),
                ct => documents.CommitForPublicationAsync(project, task, doc.ProposalContent, doc.ProposalSha256, ct),
                (sha, ct) => documents.PushPublicationAsync(project, task, doc.ProposalContent, doc.ProposalSha256, sha, ct),
                (sha, ct) => github.CreateOrFindAsync(project, task, sha, ct)),
                (before, next, commit, number, url, error) => current = _store.AdvanceEngineeringPublication(before.TaskId,
                    before.WorkspaceId, before.DocumentRunId, before.DocumentSha256, before.Status, next, commit, number, url, error),
                NotifyAsync, _lifetime.ApplicationStopping);
        }
        catch (Exception) when (changed && current is not null)
        {
            // Failure may be on either side of a remote mutation. Preserve known milestones,
            // but never repeat this reservation. On startup any remaining intermediate state
            // is blocked and requires explicit read-only reconciliation.
            if (current.Status is not ("pr_created" or "blocked"))
            {
                try { _store.AdvanceEngineeringPublication(current.TaskId, current.WorkspaceId, current.DocumentRunId,
                    current.DocumentSha256, current.Status, "blocked", error: "publication_outcome_unconfirmed"); } catch { }
            }
            _logger.LogWarning("Reserved engineering publication stopped; no automatic replay.");
        }
        finally
        {
            _dispatch.Release();
            if (changed) await NotifyAsync();
        }
    }

}
