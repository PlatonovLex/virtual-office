namespace VirtualOffice.Api;

public sealed partial class RuntimeOrchestrator
{
    private static EngineeringPriorReviewEvidence[] PriorCodeComments(EngineeringCodeView code) =>
        (code.Rounds ?? []).Select(round =>
        {
            var pr = round.PriorReview;
            var body = EngineeringPrReviewComment.Build(pr with { Status = "verdict_ready" });
            if (pr is not { Status: "commented", ReviewId: > 0, RunId: not null, Decision: "changes_requested" } ||
                pr.CommitSha != round.PreviousCommit || body is null)
                throw new OfficeApiException(409, "Нет подтверждения предыдущего ревью.");
            return new EngineeringPriorReviewEvidence(pr.ReviewId.Value, pr.CommitSha, pr.RunId, body);
        }).ToArray();

    private static Task<EngineeringPrReviewSnapshot> VerifyCodeSnapshot(GitHubPullRequestGateway github,
        EngineeringProject project, EngineeringTaskView task, EngineeringCodeView code, CancellationToken token) =>
        code.Rounds is { Length: > 0 }
            ? github.ReadCodeRoundAsync(project, task, code, PriorCodeComments(code), token)
            : github.ReadCodeReviewAsync(project, task, code, token);

    internal async Task DispatchCodeCorrectionAsync(EngineeringProjectRegistry projects, EngineeringCodeGateway gateway,
        GitHubPullRequestGateway github, CancellationToken stop)
    {
        if (!gateway.PublicationEnabled || !github.Available || _store.PendingCodeCorrection() is not string id ||
            !await _dispatch.WaitAsync(0, stop)) return;
        ClaimedRun? claim = null;
        try
        {
            var code = _store.GetEngineeringCode(id);
            if (code?.Rounds?.LastOrDefault() is not { Status: "queued" or "proposed" } active) return;
            var task = _store.GetEngineeringTask(id);
            var project = projects.Get(task.ProjectId);
            void Block(string? error) => _store.BlockCorrection(id,
                "Доработка остановлена. Автоматического повтора нет. " + SafePrReviewError(error));
            if (!CodePublicationCapability(gateway, github).Available || !EngineeringPairRuntimeReady(_store.GetEngineeringPair(id)))
            {
                Block("peer_unavailable");
                return;
            }
            var evidence = await VerifyCodeSnapshot(github, project, task, code, stop);
            stop.ThrowIfCancellationRequested();
            if (!evidence.Success || evidence.Content is not string diff) { Block(evidence.Error); return; }
            if (active.Status == "queued")
            {
                lock (_control)
                {
                    if (_draining || stop.IsCancellationRequested) return;
                    claim = _store.ClaimCodeCorrection(project, code);
                }
                if (claim is null) return;
                await NotifyAsync();
                await ExecuteClaimedAsync(claim, CancellationToken.None, async fence =>
                {
                    var latest = _store.GetEngineeringCode(id);
                    if (latest?.Rounds?.LastOrDefault()?.AuthorRunId != claim.Run.Id || latest.Publication != code.Publication)
                        return false;
                    var check = await VerifyCodeSnapshot(github, project, _store.GetEngineeringTask(id), latest, fence);
                    return check.Success && check.Content == diff;
                });
                claim = null;
                code = _store.GetEngineeringCode(id);
                if (code?.Rounds?.LastOrDefault()?.Status != "proposed") return;
            }
            var commits = code.Rounds!.Select(r => r.PreviousCommit).ToArray();
            EngineeringCodeView next;
            lock (_control)
            {
                if (_draining || stop.IsCancellationRequested) return;
                next = _store.ReserveCorrectionCommit(project, code);
            }
            await NotifyAsync();
            var result = await gateway.ReviseAsync(project, task, code, next, commits, stop);
            if (!result.Success || result.CommitSha is not string sha) { Block(result.Error); return; }
            var checkBeforePush = await VerifyCodeSnapshot(github, project, task, code, stop);
            if (!checkBeforePush.Success || checkBeforePush.Content != diff) { Block(checkBeforePush.Error); return; }
            _store.ReserveCorrectionPush(project, code, sha);
            await NotifyAsync();
            var pushed = await gateway.PushRevisionAsync(project, task, next, commits, sha, stop);
            if (!pushed.Success || pushed.CommitSha != sha) { Block(pushed.Error); return; }
            var candidate = next with { Publication = code.Publication! with { CommitSha = sha } };
            var published = await VerifyCodeSnapshot(github, project, task, candidate, stop);
            if (!published.Success) { Block(published.Error); return; }
            _store.ConfirmCorrection(project, code, sha);
        }
        catch (Exception)
        {
            if (claim is not null) _store.CancelRun(claim.Run.Id);
            _store.BlockCorrection(id, "Не удалось подтвердить исправление. Сверьте историю задачи и PR. Повтор отключён.");
            _logger.LogWarning("Source correction interrupted. No automatic replay.");
        }
        finally { _dispatch.Release(); await NotifyAsync(); }
    }
}
