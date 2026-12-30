namespace VirtualOffice.Api;

public sealed partial class RuntimeOrchestrator
{
    internal async Task<EngineeringCodeView> RequestCodeReviewAsync(EngineeringProject project, EngineeringCodeGateway code,
        GitHubPullRequestGateway github, string id, string workspaceId, string runId, string digest, string commit, int prNumber, string action)
    {
        var capability = CodePublicationCapability(code, github);
        if (!capability.Available) throw new OfficeApiException(409, capability.Reason!);
        EngineeringCodeView view;
        lock (_control)
        {
            if (_draining || _lifetime.ApplicationStopping.IsCancellationRequested)
                throw new OfficeApiException(409, "Офис останавливается.");
            view = action switch
            {
                "correct" => _store.StartCodeCycle(project, id, workspaceId, runId, digest, commit, prNumber),
                "review-cycle" => _store.QueueReviewCycle(project, id, workspaceId, runId, digest, commit, prNumber),
                "review" => _store.QueueCodeReview(project, id, workspaceId, runId, digest, commit, prNumber),
                _ => throw new OfficeApiException(400, "Неизвестный этап проверки.")
            };
        }
        await NotifyAsync();
        return view;
    }

    internal async Task DispatchCodeReviewAsync(EngineeringProjectRegistry projects, EngineeringCodeGateway gateway,
        GitHubPullRequestGateway github, CancellationToken stop)
    {
        if (!gateway.PublicationEnabled || !github.Available || _store.PendingCodeReview() is not string id ||
            !await _dispatch.WaitAsync(0, stop)) return;
        EngineeringPrReviewView? current = null;
        ClaimedRun? claim = null;
        try
        {
            var code = _store.GetEngineeringCode(id);
            if (code?.Review is not { Status: "queued" or "verdict_ready" } review) return;
            current = review;
            var task = _store.GetEngineeringTask(id);
            var project = projects.Get(task.ProjectId);
            var cap = CodePublicationCapability(gateway, github);
            if (!cap.Available || !EngineeringPairRuntimeReady(_store.GetEngineeringPair(id)))
            {
                _store.BlockCodeReview(review, cap.Reason ?? "Закреплённый рецензент недоступен.");
                return;
            }
            if (review.Status == "queued")
            {
                var evidence = await VerifyCodeSnapshot(github, project, task, code, stop);
                stop.ThrowIfCancellationRequested();
                if (!evidence.Success || evidence.Content is not string diff)
                {
                    _store.BlockCodeReview(review, "GitHub не подтвердил файлы PR. Запрос AI не отправлен. " + SafePrReviewError(evidence.Error));
                    return;
                }
                lock (_control)
                {
                    if (_draining || stop.IsCancellationRequested) return;
                    claim = _store.ClaimCodeReview(project, review, diff);
                }
                if (claim is null) return;
                await NotifyAsync();
                await ExecuteClaimedAsync(claim, CancellationToken.None, async fence =>
                {
                    var latest = _store.GetEngineeringCode(id);
                    if (latest?.Review is not { Status: "running" } active || active.RunId != claim.Run.Id ||
                        latest.ProposalSha256 != code.ProposalSha256 || latest.Publication != code.Publication) return false;
                    var after = await VerifyCodeSnapshot(github, project, _store.GetEngineeringTask(id), latest, fence);
                    return after.Success && after.Content == diff;
                });
                claim = null;
                current = _store.GetEngineeringCode(id)?.Review;
                if (current?.Status != "verdict_ready") return;
            }

            // A reserved comment may have reached GitHub even when its response was lost.
            // Never schedule a POST from an in-flight, terminal or ambiguous state.
            var body = EngineeringPrReviewComment.Build(current);
            if (body is null)
            {
                _store.BlockCodeReview(current, "Текст заключения не прошёл проверку для GitHub.");
                return;
            }
            lock (_control)
            {
                if (_draining || stop.IsCancellationRequested) return;
                current = _store.ReserveCodeComment(project, current, body);
            }
            await NotifyAsync();
            var latestCode = _store.GetEngineeringCode(id)!;
            var posted = latestCode.Rounds is { Length: > 0 }
                ? await github.PostCodeRoundAsync(project, _store.GetEngineeringTask(id), latestCode, PriorCodeComments(latestCode), body, stop)
                : await github.PostCodeReviewCommentAsync(project, _store.GetEngineeringTask(id), latestCode, body, stop);
            if (!posted.Success)
            {
                _store.BlockCodeReview(current, "Комментарий не подтверждён. Проверьте GitHub. " + SafePrReviewError(posted.Error));
                return;
            }
            _store.ConfirmCodeComment(project, current, posted);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && claim is null && current?.Status != "posting")
        {
            // Only work that has not started an external write or model request is resumable.
        }
        catch (Exception)
        {
            if (claim is not null) _store.CancelRun(claim.Run.Id);
            if (current is not null)
                _store.BlockCodeReview(current, current.Status == "posting"
                    ? "Результат публикации не подтверждён. Проверьте GitHub. Повтор отключён."
                    : "Не удалось подтвердить ревизию или заключение. Автоматический повтор отключён.");
            _logger.LogWarning("Code review interrupted. No automatic replay of provider or GitHub writes.");
        }
        finally
        {
            _dispatch.Release();
            if (current is not null) await NotifyAsync();
        }
    }
}
