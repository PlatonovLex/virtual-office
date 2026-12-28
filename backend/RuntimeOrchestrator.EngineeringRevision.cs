namespace VirtualOffice.Api;

public sealed partial class RuntimeOrchestrator
{
    private sealed record RevisionInput(EngineeringProject Project, EngineeringTaskView Task,
        EngineeringDocumentPublicationView Publication, EngineeringPrReviewView Prior,
        string Content, string Digest, EngineeringRevisionCommitEvidence[] Commits, EngineeringPriorReviewEvidence[] Reviews);

    public EngineeringReviewCapabilityView EngineeringRevisionCapability(EngineeringDocumentGateway documents,
        GitHubPullRequestGateway github)
    {
        var previous = EngineeringPrReviewCapability(documents, github);
        var automatic = previous.Automatic && _store.EngineeringPublicationAutomationEnabled();
        if (!previous.Available) return previous with { Automatic = automatic };
        if (_victorCodexAdapter is not CodexCliRuntimeAdapter)
            return new(false, "Victor's fixed Codex runtime is unavailable.", previous.Busy, automatic);
        return new(true, null, previous.Busy, automatic);
    }

    private void RequireRevisionEnabled(EngineeringDocumentGateway documents, GitHubPullRequestGateway github, string id)
    {
        var cap = EngineeringRevisionCapability(documents, github);
        if (!cap.Available || !cap.Automatic)
            throw new OfficeApiException(409, cap.Reason ?? "GitHub publication and PR review must both remain enabled.");
        if (!EngineeringPairRuntimeReady(_store.GetEngineeringPair(id)))
            throw new OfficeApiException(409, "The task's fixed author/reviewer pair is unavailable.");
    }

    // Reconstruct only the durable chain on this task/PR. A prior accepted round remains
    // immutable and is never replaced by the currently running correction. Each remote
    // COMMENT/body and the exact document bytes are verified separately by the gateways.
    private RevisionInput BuildRevisionInput(string id, string expectedCommit, long expectedReviewId,
        EngineeringProject project, int? activeRound = null)
    {
        var task = _store.GetEngineeringTask(id);
        var pair = _store.GetEngineeringPair(id);
        var doc = _store.GetEngineeringDocument(id);
        var publication = _store.GetEngineeringDocumentPublication(id);
        var prior = _store.GetEngineeringPrReview(id);
        if (task.TaskStatus != "review" || doc?.Status != "applied" || doc.ProposalContent is not string content ||
            doc.ProposalSha256 is not string digest || publication?.Status != "pr_created" || publication.CommitSha is null ||
            prior?.Status != "commented" || prior.Decision != "changes_requested" || prior.ReviewId is not > 0 ||
            prior.CommitSha != publication.CommitSha || prior.RunId is null || prior.PrNumber != publication.PrNumber ||
            prior.DocumentRunId != doc.RunId || prior.DocumentSha256 != digest || prior.WorkspaceId != doc.WorkspaceId ||
            prior.AuthorId != pair.AuthorId || prior.ReviewerId != pair.ReviewerId || task.AssigneeId != pair.AuthorId)
            throw new OfficeApiException(409, "No confirmed changes-requested review for this task.");
        var commits = new List<EngineeringRevisionCommitEvidence>();
        var reviews = new List<EngineeringPriorReviewEvidence>();
        void AddEvidence()
        {
            if (!EngineeringDocumentGateway.TryDocumentBytes(content, out _, out var hash) || hash != digest ||
                prior!.Status != "commented" || prior.Decision != "changes_requested" || prior.Findings.Length == 0 ||
                prior.ReviewId is not > 0 || prior.RunId is null || prior.ReviewUrl != prior.PrUrl + "#pullrequestreview-" + prior.ReviewId ||
                commits.Any(c => c.CommitSha == prior.CommitSha) || reviews.Any(r => r.ReviewId == prior.ReviewId || r.RunId == prior.RunId))
                throw new OfficeApiException(409, "Invalid revision lineage.");
            var body = EngineeringPrReviewComment.Build(prior with { Status = "verdict_ready" });
            if (body is null) throw new OfficeApiException(409, "Prior review evidence cannot be validated.");
            commits.Add(new(prior.CommitSha, digest, content));
            reviews.Add(new(prior.ReviewId.Value, prior.CommitSha, prior.RunId, body));
        }
        AddEvidence();
        var all = _store.GetEngineeringRevisionHistory(id);
        var history = activeRound is int r ? all.Where(v => v.RoundNumber < r).ToArray() : all;
        if (history.Length > 6 || activeRound is int n && (all.Length != n || history.Length != n - 1))
            throw new OfficeApiException(409, "Revision history changed.");
        for (var i = 0; i < history.Length; i++)
        {
            var row = history[i];
            if (row.RoundNumber != i + 1 || row.TaskId != id || row.WorkspaceId != doc.WorkspaceId || row.PrNumber != prior!.PrNumber ||
                row.PrUrl != prior.PrUrl || row.PreviousCommit != prior.CommitSha || row.PreviousReviewId != prior.ReviewId ||
                row.PreviousReviewRunId != prior.RunId || row.PreviousDocumentSha256 != digest || row.Status != "commented" ||
                row.Content is not string revised || row.DocumentSha256 is not string revisedDigest || revisedDigest == digest ||
                row.CommitSha is null || row.VictorRunId is null || row.SteveRunId is null || row.ReviewId is not > 0 ||
                row.AuthorId != pair.AuthorId || row.ReviewerId != pair.ReviewerId)
                throw new OfficeApiException(409, "Revision history is incomplete or changed.");
            content = revised;
            digest = revisedDigest;
            prior = new EngineeringPrReviewView(id, row.WorkspaceId, row.VictorRunId, digest, row.CommitSha,
                row.PrNumber, row.PrUrl, row.Status, row.SteveRunId, row.Decision, row.Summary, row.Findings, row.Error,
                row.ReviewId, row.ReviewUrl, row.CreatedAt, row.UpdatedAt, AuthorId: row.AuthorId, ReviewerId: row.ReviewerId);
            AddEvidence();
        }
        if (prior.CommitSha != expectedCommit || prior.ReviewId != expectedReviewId)
            throw new OfficeApiException(409, "Expected review is not the latest confirmed changes-requested revision.");
        return new(project, task, publication with { CommitSha = prior.CommitSha, DocumentRunId = prior.DocumentRunId, DocumentSha256 = digest },
            prior, content, digest, commits.ToArray(), reviews.ToArray());
    }

    private async Task<RevisionInput> VerifyRevisionInputAsync(string id, string expectedCommit, long expectedReviewId,
        EngineeringProjectRegistry projects, EngineeringDocumentGateway documents, GitHubPullRequestGateway github, CancellationToken ct,
        int? activeRound = null)
    {
        RequireRevisionEnabled(documents, github, id);
        var project = projects.Get(_store.GetEngineeringTask(id).ProjectId);
        var input = BuildRevisionInput(id, expectedCommit, expectedReviewId, project, activeRound);
        var access = await github.PreflightAsync(project, ct);
        if (!access.Success) throw new OfficeApiException(409, "GitHub access not confirmed; no new revision started.");
        if (!await github.CheckRevisionReviewHistoryAsync(project, input.Task, input.Publication, input.Content, input.Reviews, ct))
            throw new OfficeApiException(409, "GitHub revision or review history changed; no new revision started.");
        var local = await documents.CheckRevisionAsync(project, input.Task, input.Content, input.Digest, expectedCommit, input.Commits, ct);
        if (!local.Success) throw new OfficeApiException(409, "Workspace not verified: " + SafePrReviewError(local.Error));
        return input;
    }

    // Each explicit POST authorizes a bounded campaign, not an infinite review loop. A replay
    // can observe a previously accepted predecessor but can never claim another round.
    public async Task<EngineeringRevisionView> StartEngineeringRevisionAsync(string id, string expectedCommit,
        long expectedReviewId, int maxRounds, EngineeringProjectRegistry projects, EngineeringDocumentGateway documents,
        GitHubPullRequestGateway github, CancellationToken ct)
    {
        if (maxRounds is < 1 or > 3) throw new OfficeApiException(400, "Invalid correction budget.");
        EngineeringRevisionView? Existing()
        {
            var history = _store.GetEngineeringRevisionHistory(id);
            var existing = history.FirstOrDefault(v => v.PreviousCommit == expectedCommit && v.PreviousReviewId == expectedReviewId);
            if (existing is null) return null;
            var exactIntent = existing.CampaignId is null ? maxRounds == 1 :
                history.First(v => v.CampaignId == existing.CampaignId).RoundNumber == existing.RoundNumber &&
                existing.CampaignLastRound == existing.RoundNumber + maxRounds - 1;
            if (!exactIntent) throw new OfficeApiException(409, "Correction budget does not match the original explicit reservation.");
            return existing;
        }
        if (Existing() is { } existing) return existing;
        RequireRevisionEnabled(documents, github, id);
        if (!await _dispatch.WaitAsync(0, ct)) throw new OfficeApiException(409, "Office is busy; no revision was started.");
        var transferred = false;
        try
        {
            if (Existing() is { } duplicate) return duplicate;
            var history = _store.GetEngineeringRevisionHistory(id);
            if (maxRounds is < 1 or > 3 || history.Length + maxRounds > 6 ||
                _store.GetEngineeringRevisionCampaign(id)?.Status == "running")
                throw new OfficeApiException(409, "Campaign budget or current campaign prevents a new start.");
            var input = await VerifyRevisionInputAsync(id, expectedCommit, expectedReviewId, projects, documents, github, ct);
            EngineeringRevisionStart start;
            lock (_control)
            {
                ct.ThrowIfCancellationRequested(); RequireRevisionEnabled(documents, github, id);
                start = _store.StartEngineeringRevision(id, input.Project, expectedCommit, expectedReviewId, input.Content, maxRounds, null);
            }
            if (start.Claim is null) return start.View;
            // Transfer gate ownership after durable reservation. Browser cancellation cannot
            // cancel/replay an accepted model call. The campaign only releases between rounds.
            transferred = true;
            _ = Task.Run(() => RunRevisionCampaignAsync(start, input, projects, documents, github), CancellationToken.None);
            return start.View;
        }
        finally { if (!transferred) _dispatch.Release(); }
    }

    // One explicit recovery of an author attempt that failed before a valid proposal
    // existed. The original failed run remains auditable; no remote mutation is retried.
    public async Task<EngineeringRevisionView> RetryEngineeringRevisionAuthorAsync(string id, int expectedRound,
        string expectedRunId, string expectedCommit, long expectedReviewId, EngineeringProjectRegistry projects,
        EngineeringDocumentGateway documents, GitHubPullRequestGateway github, CancellationToken ct)
    {
        EngineeringRevisionView? Replay()
        {
            var row = _store.GetEngineeringRevisionHistory(id).SingleOrDefault(v => v.RoundNumber == expectedRound);
            if (row?.PreviousVictorRunId != expectedRunId) return null;
            if (row.PreviousCommit != expectedCommit || row.PreviousReviewId != expectedReviewId)
                throw new OfficeApiException(409, "Recovery replay does not match the original predecessor.");
            return row;
        }
        if (Replay() is { } replay) return replay;
        RequireRevisionEnabled(documents, github, id);
        if (!await _dispatch.WaitAsync(0, ct)) throw new OfficeApiException(409, "Office busy; no recovery started.");
        var transferred = false;
        try
        {
            if (Replay() is { } duplicate) return duplicate;
            var latest = _store.GetEngineeringRevision(id);
            if (latest?.RoundNumber != expectedRound || latest.Status != "blocked" || latest.AuthorRetryAvailable != true ||
                latest.VictorRunId != expectedRunId || latest.PreviousCommit != expectedCommit ||
                latest.PreviousReviewId != expectedReviewId || latest.Content is not null || latest.CommitSha is not null ||
                latest.SteveRunId is not null)
                throw new OfficeApiException(409, "This author attempt is not eligible for pre-commit recovery.");
            var input = await VerifyRevisionInputAsync(id, expectedCommit, expectedReviewId, projects, documents, github, ct, expectedRound);
            EngineeringRevisionStart start;
            lock (_control)
            {
                ct.ThrowIfCancellationRequested(); RequireRevisionEnabled(documents, github, id);
                start = _store.RetryEngineeringRevisionAuthor(id, input.Project, expectedRound, expectedRunId,
                    expectedCommit, expectedReviewId, input.Content);
            }
            if (start.Claim is null) return start.View;
            transferred = true;
            _ = Task.Run(() => RunRevisionAuthorRetryAsync(start, input, documents, github), CancellationToken.None);
            return start.View;
        }
        finally { if (!transferred) _dispatch.Release(); }
    }

    private async Task RunRevisionAuthorRetryAsync(EngineeringRevisionStart start, RevisionInput input,
        EngineeringDocumentGateway documents, GitHubPullRequestGateway github)
    {
        // Recovery consent covers exactly this round. Even if the original campaign had
        // unused rounds, stop after the retried round, never silently enlarge consent.
        try { await RunRevisionRoundAsync(start.View, start.Claim!, input, documents, github); }
        finally
        {
            try
            {
                if (start.View.CampaignId is string campaign)
                    _store.StopEngineeringRevisionCampaign(start.View.TaskId, campaign, "author_retry_single_round_complete");
            }
            catch (Exception) { _logger.LogWarning("Could not finalize correction recovery; restart will quarantine unresolved work."); }
            finally { _dispatch.Release(); await NotifyAsync(); }
        }
    }

    private async Task RunRevisionCampaignAsync(EngineeringRevisionStart start, RevisionInput input,
        EngineeringProjectRegistry projects, EngineeringDocumentGateway documents, GitHubPullRequestGateway github)
    {
        var id = start.View.TaskId; var campaignId = start.View.CampaignId;
        var ct = _lifetime.ApplicationStopping;
        var gateHeld = true;
        try
        {
            while (true)
            {
                await RunRevisionRoundAsync(start.View, start.Claim!, input, documents, github);
                var campaign = _store.GetEngineeringRevisionCampaign(id);
                var latest = _store.GetEngineeringRevision(id);
                if (campaignId is null || campaign?.Id != campaignId || campaign.Status != "running") return;
                if (latest?.Status != "commented" || latest.Decision != "changes_requested" || latest.ReviewId is not > 0 ||
                    latest.CommitSha is null || latest.RoundNumber >= campaign.LastRound || latest.RoundNumber >= 6)
                    throw new InvalidOperationException("Campaign cannot safely proceed.");
                // Safe round boundary: permit managed restart to drain, or a human/worker to
                // acquire the gate. No suspended campaign silently resumes after interruption.
                _dispatch.Release(); gateHeld = false; await NotifyAsync();
                await Task.Delay(350, ct);
                if (!await _dispatch.WaitAsync(0, ct)) throw new OfficeApiException(409, "Office busy between rounds.");
                gateHeld = true;
                input = await VerifyRevisionInputAsync(id, latest.CommitSha, latest.ReviewId.Value, projects, documents, github, ct);
                lock (_control)
                {
                    ct.ThrowIfCancellationRequested(); RequireRevisionEnabled(documents, github, id);
                    start = _store.StartEngineeringRevision(id, input.Project, latest.CommitSha, latest.ReviewId.Value,
                        input.Content, 1, campaignId);
                }
                if (start.Claim is null) throw new InvalidOperationException("Continuation was not newly claimed.");
            }
        }
        catch (Exception)
        {
            try { if (campaignId is not null) _store.StopEngineeringRevisionCampaign(id, campaignId, "campaign_stopped_between_rounds"); } catch { }
            _logger.LogWarning("Review campaign stopped; no automatic replay.");
        }
        finally { if (gateHeld) _dispatch.Release(); await NotifyAsync(); }
    }

    private async Task RunRevisionRoundAsync(EngineeringRevisionView current, ClaimedRun victorClaim,
        RevisionInput input, EngineeringDocumentGateway documents, GitHubPullRequestGateway github)
    {
        var id = current.TaskId; var round = current.RoundNumber; var ct = _lifetime.ApplicationStopping;
        var (project, task, publication, prior, oldContent, oldDigest, commits, reviews) = input;
        ClaimedRun? activeClaim = victorClaim;
        async Task Advance(string next, string? commit = null, string? error = null, long? reviewId = null, string? reviewUrl = null)
        {
            lock (_control)
            {
                if (next is "committing" or "pushing" or "posting") { ct.ThrowIfCancellationRequested(); RequireRevisionEnabled(documents, github, id); }
                var latest = _store.GetEngineeringRevision(id);
                if (latest?.RoundNumber != round || latest.VictorRunId != victorClaim.Run.Id)
                    throw new OfficeApiException(409, "Correction attempt changed.");
                current = _store.AdvanceEngineeringRevision(id, current.Status, next, commit, error, reviewId, reviewUrl, round);
            }
            await NotifyAsync();
        }
        async Task Block(string? code)
        {
            var latest = _store.GetEngineeringRevision(id);
            if (latest?.RoundNumber != round || latest.VictorRunId != victorClaim.Run.Id) return;
            current = latest;
            if (current.Status is not ("blocked" or "commented")) await Advance("blocked", error: SafePrReviewError(code));
        }
        async Task<bool> OriginalStillExact(CancellationToken token, bool checkHistory = false)
        {
            RevisionInput rebuilt;
            try { rebuilt = BuildRevisionInput(id, prior.CommitSha, prior.ReviewId!.Value, project, round); }
            catch { return false; }
            if (rebuilt.Task.BaseCommit != task.BaseCommit || rebuilt.Task.Branch != task.Branch ||
                rebuilt.Content != oldContent || rebuilt.Digest != oldDigest || rebuilt.Publication != publication ||
                !rebuilt.Commits.SequenceEqual(commits) || !rebuilt.Reviews.SequenceEqual(reviews)) return false;
            if (checkHistory) return await github.CheckRevisionReviewHistoryAsync(project, task, publication, oldContent, reviews, token);
            var remote = await github.ReadReviewAsync(project, task, publication, oldContent, token);
            return remote.Success && remote.Content == oldContent;
        }
        try
        {
            RequireRevisionEnabled(documents, github, id);
            victorClaim = victorClaim with { Request = victorClaim.Request with { IsEngineeringRevision = true } };
            await ExecuteClaimedAsync(victorClaim, CancellationToken.None, token => OriginalStillExact(token));
            activeClaim = null;
            current = _store.GetEngineeringRevision(id) ?? current;
            if (current.RoundNumber != round || current.VictorRunId != victorClaim.Run.Id || current.Status != "proposal_ready") return;
            if (current.Content is not string content || current.DocumentSha256 is not string digest ||
                !EngineeringDocumentGateway.TryDocumentBytes(content, out _, out var computed) || computed != digest || digest == oldDigest)
            { await Block("revision_proposal_invalid"); return; }
            if (!await OriginalStillExact(ct, true)) { await Block("revision_original_changed"); return; }
            await Advance("committing");
            var committed = await documents.CommitRevisionAsync(project, task, oldContent, oldDigest, prior.CommitSha, content, digest, commits, ct);
            if (!committed.Success || committed.CommitSha is not string commit || commits.Any(c => c.CommitSha == commit))
            { await Block(committed.Error ?? "revision_commit_unconfirmed"); return; }
            await Advance("committed", commit);
            if (!await OriginalStillExact(ct, true)) { await Block("revision_original_changed_before_push"); return; }
            await Advance("pushing");
            var pushed = await documents.PushRevisionAsync(project, task, prior.CommitSha, content, digest, commit, commits, ct);
            if (!pushed.Success || pushed.CommitSha != commit) { await Block(pushed.Error ?? "revision_push_unconfirmed"); return; }
            await Advance("pushed");
            var updatedPublication = publication with { CommitSha = commit, DocumentSha256 = digest, DocumentRunId = current.VictorRunId! };
            var pair = _store.GetEngineeringPair(id);
            var identity = new EngineeringPrReviewIdentity(current.PrNumber, commit, task.BaseCommit!, prior.CommitSha, prior.Findings,
                AuthorId: pair.IsPeer ? pair.AuthorId : null);
            if (!identity.Valid) { await Block("revision_review_identity_invalid"); return; }
            var updated = await github.ReadReviewAsync(project, task, updatedPublication, content, ct);
            if (!updated.Success && updated.Error == "github_review_revision_changed")
            { await Task.Delay(TimeSpan.FromSeconds(2), ct); updated = await github.ReadReviewAsync(project, task, updatedPublication, content, ct); }
            if (!updated.Success || updated.Content != content) { await Block(updated.Error ?? "revision_head_unconfirmed"); return; }
            EngineeringRevisionStart reviewStart;
            lock (_control)
            {
                ct.ThrowIfCancellationRequested(); RequireRevisionEnabled(documents, github, id);
                reviewStart = _store.StartEngineeringRevisionReview(id, project, commit, content, round);
            }
            current = reviewStart.View;
            if (reviewStart.Claim is null) { await Block("revision_review_not_claimed"); return; }
            activeClaim = reviewStart.Claim with { Request = reviewStart.Claim.Request with { EngineeringPrReview = identity } };
            await ExecuteClaimedAsync(activeClaim, CancellationToken.None, async fence =>
            {
                var latest = _store.GetEngineeringRevision(id);
                if (latest?.RoundNumber != round || latest.VictorRunId != victorClaim.Run.Id || latest.Status != "reviewing" || latest.CommitSha != commit ||
                    latest.Content != content || latest.DocumentSha256 != digest) return false;
                var final = await github.ReadReviewAsync(project, task, updatedPublication, content, fence);
                return final.Success && final.Content == content;
            });
            activeClaim = null;
            current = _store.GetEngineeringRevision(id) ?? current;
            if (current.RoundNumber != round || current.VictorRunId != victorClaim.Run.Id || current.Status != "verdict_ready") return;
            var review = new EngineeringPrReviewView(id, current.WorkspaceId, current.VictorRunId!, digest, commit,
                current.PrNumber, current.PrUrl, current.Status, current.SteveRunId, current.Decision, current.Summary,
                current.Findings, current.Error, null, null, current.CreatedAt, current.UpdatedAt,
                AuthorId: current.AuthorId, ReviewerId: current.ReviewerId);
            var body = EngineeringPrReviewComment.Build(review);
            if (body is null) { await Block("revision_review_body_invalid"); return; }
            await Advance("posting");
            var result = await github.PostRevisionReviewHistoryAsync(project, task, updatedPublication, content, body, reviews, ct);
            if (!result.Success || result.ReviewId is not > 0 || result.ReviewUrl is null) { await Block(result.Error ?? "revision_comment_unconfirmed"); return; }
            current = _store.AdvanceEngineeringRevision(id, "posting", "commented", null, null, result.ReviewId, result.ReviewUrl, round);
            await NotifyAsync();
        }
        catch (Exception)
        {
            if (activeClaim is not null) { try { _store.CancelRun(activeClaim.Run.Id); } catch { } }
            try { await Block("revision_outcome_unconfirmed"); } catch { }
            _logger.LogWarning("Reserved revision round stopped; no automatic replay.");
        }
    }
}
