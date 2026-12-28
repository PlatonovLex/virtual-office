namespace VirtualOffice.Api;

public sealed partial class RuntimeOrchestrator
{
    private sealed record PrReviewRetryIntent(string TaskId, string RunId, string Commit, int Number);

    public EngineeringReviewCapabilityView EngineeringPrReviewCapability(EngineeringDocumentGateway documents, GitHubPullRequestGateway github)
    {
        var automatic = _store.EngineeringPrReviewAutomationEnabled();
        var busy = _dispatch.CurrentCount == 0;
        lock (_control)
        {
            if (_draining || _lifetime.ApplicationStopping.IsCancellationRequested)
                return new(false, "Офис останавливается.", busy, automatic);
            if (!documents.PublicationEnabled || !github.Available)
                return new(false, "Нужна подключённая публикация GitHub.", busy, automatic);
            if (!EngineeringPairRuntimeReady(EngineeringParticipants.For(false, RuntimeBindings.VictorEmployee)) && !EngineeringPeerRuntimeReady())
                return new(false, "Нет доступной закреплённой пары автора и ревьюера.", busy, automatic);
            return new(true, null, busy, automatic);
        }
    }

    public async Task<EngineeringReviewCapabilityView> SetEngineeringPrReviewAutomationAsync(EngineeringProjectRegistry projects,
        EngineeringDocumentGateway documents, GitHubPullRequestGateway github, bool enabled, CancellationToken ct)
    {
        if (!enabled)
        {
            lock (_control) _store.SetEngineeringPrReviewAutomation(false);
            await NotifyAsync();
            return EngineeringPrReviewCapability(documents, github);
        }
        if (!await _dispatch.WaitAsync(0, ct))
            throw new OfficeApiException(409, "Офис занят; ревью ещё не включено.");
        try
        {
            var cap = EngineeringPrReviewCapability(documents, github);
            if (!cap.Available) throw new OfficeApiException(409, cap.Reason!);
            var preflight = await github.PreflightAsync(projects.Get("virtual-office"), ct);
            if (!preflight.Success) throw new OfficeApiException(409, "Не подтверждён доступ GitHub к нужному репозиторию.");
            lock (_control)
            {
                ct.ThrowIfCancellationRequested();
                if (_draining || _lifetime.ApplicationStopping.IsCancellationRequested)
                    throw new OfficeApiException(409, "Офис останавливается.");
                _store.SetEngineeringReviewAutomation(false);
                _store.SetEngineeringPrReviewAutomation(true);
            }
        }
        finally { _dispatch.Release(); }
        await NotifyAsync();
        return EngineeringPrReviewCapability(documents, github);
    }

    // Existing publication is the only eligible input. The model receives the exact added
    // file from GitHub, not a workspace imitation. A single shared dispatch gate covers
    // provider and remote write phases, with durable store fences between them.
    internal async Task DispatchEngineeringPrReviewAsync(EngineeringProjectRegistry projects, EngineeringDocumentGateway documents,
        GitHubPullRequestGateway github, CancellationToken ct)
    {
        _ = await RunEngineeringPrReviewAsync(projects, documents, github, ct, null);
    }

    // Explicitly authorized one-time recovery of a known timeout before any verdict/
    // comment reservation. A duplicate request can read the new attempt but never
    // start another one. No HTTP parameter can select a different model or prompt.
    public async Task<EngineeringPrReviewView> RetryEngineeringPrReviewAsync(string id, string expectedRunId,
        string expectedCommit, int prNumber, EngineeringProjectRegistry projects, EngineeringDocumentGateway documents,
        GitHubPullRequestGateway github, CancellationToken ct)
    {
        var intent = new PrReviewRetryIntent(id, expectedRunId, expectedCommit, prNumber);
        return await RunEngineeringPrReviewAsync(projects, documents, github, ct, intent)
            ?? throw new OfficeApiException(409, "Повтор PR-ревью не зарезервирован.");
    }

    private async Task<EngineeringPrReviewView?> RunEngineeringPrReviewAsync(EngineeringProjectRegistry projects,
        EngineeringDocumentGateway documents, GitHubPullRequestGateway github, CancellationToken ct, PrReviewRetryIntent? retry)
    {
        if (retry is not null &&
            _store.GetEngineeringPrReview(retry.TaskId) is { } prior && MatchesRetry(prior, retry))
            return prior;
        if (!_store.EngineeringPrReviewAutomationEnabled() || !documents.PublicationEnabled || !github.Available)
        {
            if (retry is not null) throw new OfficeApiException(409, "PR-ревью не разрешено или GitHub недоступен.");
            return null;
        }
        if (!await _dispatch.WaitAsync(0, ct))
        {
            if (retry is not null) throw new OfficeApiException(409, "Офис выполняет другой запрос; новый повтор не запущен.");
            return null;
        }
        EngineeringPrReviewView? current = null;
        var changed = false;
        try
        {
            if (!EngineeringPrReviewCapability(documents, github).Available || !_store.EngineeringPrReviewAutomationEnabled()) return null;
            var id = retry?.TaskId ?? _store.PendingEngineeringPrReviews().FirstOrDefault(taskId => EngineeringPairRuntimeReady(_store.GetEngineeringPair(taskId)));
            if (id is null) return null;
            var pair = _store.GetEngineeringPair(id);
            if (!EngineeringPairRuntimeReady(pair))
            {
                if (retry is not null) throw new OfficeApiException(409, "Закреплённая пара автора и ревьюера недоступна.");
                return null;
            }
            var task = _store.GetEngineeringTask(id);
            var document = _store.GetEngineeringDocument(id);
            var publication = _store.GetEngineeringDocumentPublication(id);
            if (document?.Status != "applied" || document.ProposalContent is not string content || document.ProposalSha256 is not string digest ||
                publication?.Status != "pr_created" || publication.CommitSha is not string commit || publication.PrNumber is not int number ||
                !EngineeringDocumentGateway.TryDocumentBytes(content, out _, out var computed) || digest != computed) return null;
            var identity = new EngineeringPrReviewIdentity(number, commit, task.BaseCommit!, AuthorId: pair.IsPeer ? pair.AuthorId : null);
            if (!identity.Valid) return null;
            var project = projects.Get(task.ProjectId);
            current = _store.GetEngineeringPrReview(id);
            if (retry is not null)
            {
                if (current is not null && MatchesRetry(current, retry)) return current;
                if (current?.RetryAvailable != true || current.Status != "blocked" ||
                    current.RunId != retry.RunId || commit != retry.Commit || number != retry.Number || current.RetryCount != 0)
                    throw new OfficeApiException(409, "Этот таймаут не допускает нового повтора или ревизия изменилась.");
            }
            else if (current is not null && current.Status != "verdict_ready") return current;
            var evidence = await github.ReadReviewAsync(project, task, publication, content, ct);
            ct.ThrowIfCancellationRequested();
            if (!evidence.Success || evidence.Content != content)
            {
                lock (_control)
                {
                    if (_draining || !_store.EngineeringPrReviewAutomationEnabled())
                    {
                        if (retry is not null) throw new OfficeApiException(409, "Повтор не запущен: ревью остановлено.");
                        return current;
                    }
                    if (retry is not null)
                        throw new OfficeApiException(409, "Повтор не запущен: PR или точная ревизия не подтверждены.");
                    current = _store.BlockPendingEngineeringPrReview(id, project, digest, commit, number,
                        "PR или точная ревизия не подтверждены; новый AI-вызов и комментарий не выполнены.");
                }
                changed = true;
                return current;
            }

            if (current is null || retry is not null)
            {
                EngineeringDocumentReviewStart start;
                lock (_control)
                {
                    ct.ThrowIfCancellationRequested();
                    if (_draining || _lifetime.ApplicationStopping.IsCancellationRequested || !_store.EngineeringPrReviewAutomationEnabled())
                    {
                        if (retry is not null) throw new OfficeApiException(409, "Повтор не запущен: ревью остановлено.");
                        return current;
                    }
                    start = retry is null
                        ? _store.StartEngineeringPrReview(id, project, digest, evidence.Content, commit, number)
                        : _store.RetryEngineeringPrReview(id, project, digest, evidence.Content, commit, number, retry.RunId);
                }
                if (start.Claim is null) return _store.GetEngineeringPrReview(id);
                changed = true;
                // Accepted retry owns its native invocation, independently of a
                // browser request timeout; a later GET observes the durable state.
                if (retry is not null) ct = _lifetime.ApplicationStopping;
                var claim = start.Claim with { Request = start.Claim.Request with { EngineeringPrReview = identity } };
                try
                {
                    await ExecuteClaimedAsync(claim, CancellationToken.None, async fence =>
                    {
                        var latestPublication = _store.GetEngineeringDocumentPublication(id);
                        var latestTask = _store.GetEngineeringTask(id);
                        var latestDoc = _store.GetEngineeringDocument(id);
                        if (latestPublication != publication || latestDoc?.Status != "applied" ||
                            latestDoc.RunId != document.RunId || latestDoc.ProposalContent != content ||
                            latestDoc.ProposalSha256 != digest || latestDoc.WorkspaceId != document.WorkspaceId) return false;
                        var final = await github.ReadReviewAsync(project, latestTask, publication, content, fence);
                        return final.Success && final.Content == evidence.Content;
                    });
                }
                catch
                {
                    try { _store.CancelRun(claim.Run.Id); } catch { }
                    _logger.LogWarning("Accepted PR review did not complete; no automatic model replay.");
                }
                current = _store.GetEngineeringPrReview(id);
                if (current?.Status != "verdict_ready") return current;
            }

            // No public comment until the strict, revision-bound verdict durably exists.
            var body = EngineeringPrReviewComment.Build(current);
            lock (_control)
            {
                ct.ThrowIfCancellationRequested();
                if (_draining || _lifetime.ApplicationStopping.IsCancellationRequested || !_store.EngineeringPrReviewAutomationEnabled()) return current;
                if (body is null)
                {
                    current = _store.BlockPendingEngineeringPrReview(id, project, digest, commit, number,
                        "Решение Стива сохранено, но текст не прошёл проверку для публичного комментария.");
                    changed = true;
                    return current;
                }
                current = _store.ReserveEngineeringPrReviewComment(id, commit, number);
            }
            changed = true;
            await NotifyAsync();
            // The gateway independently rechecks the revision just before the sole POST.
            var comment = await github.PostReviewCommentAsync(project, task, publication, content, body, _lifetime.ApplicationStopping);
            current = comment.Success && comment.ReviewId is > 0 && comment.ReviewUrl is not null
                ? _store.FinishEngineeringPrReviewComment(id, commit, number, comment.ReviewId, comment.ReviewUrl, null)
                : _store.FinishEngineeringPrReviewComment(id, commit, number, null, null,
                    "Комментарий не подтверждён: " + SafePrReviewError(comment.Error) + ". Автоматического повтора нет.");
            return current;
        }
        catch (Exception) when (current?.Status == "posting")
        {
            // Never replay an ambiguous submission. Preserve the already validated verdict.
            try { current = _store.FinishEngineeringPrReviewComment(current.TaskId, current.CommitSha, current.PrNumber,
                null, null, "Исход отправки не подтверждён; автоматического повтора нет."); } catch { }
            _logger.LogWarning("Reserved GitHub review comment stopped; no automatic replay.");
            return current;
        }
        finally
        {
            _dispatch.Release();
            if (changed) await NotifyAsync();
        }
    }

    private static bool MatchesRetry(EngineeringPrReviewView review, PrReviewRetryIntent retry) =>
        review.RetryCount == 1 && review.PreviousRunId == retry.RunId && review.TaskId == retry.TaskId &&
        review.CommitSha == retry.Commit && review.PrNumber == retry.Number;

    private static string SafePrReviewError(string? value) =>
        value is { Length: > 0 and <= 100 } && value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_')
            ? value : "github_review_unconfirmed";
}
