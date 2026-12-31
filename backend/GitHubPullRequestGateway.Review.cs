using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VirtualOffice.Api;

public sealed record EngineeringPrReviewSnapshot(bool Success, string? Content, string? Error);
public sealed record EngineeringPrReviewCommentResult(bool Success, long? ReviewId, string? ReviewUrl, string? Error);
public sealed record EngineeringPriorReviewEvidence(long ReviewId, string CommitSha, string RunId, string Body);

public sealed partial class GitHubPullRequestGateway
{
    private const string ReviewMarkerPrefix = "<!-- virtual-office-review:";
    private const int ReviewBodyLimit = 6_000;
    private static readonly Regex ReviewMarker = new(@"(?m)^<!-- virtual-office-review:[a-f0-9]{32} -->\r?$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>
    /// Read only the exact previously published, single added document from the open PR.
    /// All revision metadata is checked before and after this bounded read. The current
    /// base SHA must still be the pinned base; a changed base requires a fresh workflow.
    /// </summary>
    public async Task<EngineeringPrReviewSnapshot> ReadReviewAsync(EngineeringProject project,
        EngineeringTaskView task, EngineeringDocumentPublicationView publication, string expectedDocument, CancellationToken ct)
    {
        if (!Available) return ReviewReadBlock("github_cli_unavailable");
        if (!ReviewIdentity(project, task, publication, expectedDocument, out var bytes, out var blobSha))
            return ReviewReadBlock("github_review_identity");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(65));
        try
        {
            return await ReadReviewCoreAsync(task, publication, expectedDocument, bytes, blobSha, timeout.Token);
        }
        catch (OperationCanceledException)
        {
            return ReviewReadBlock(ct.IsCancellationRequested ? "github_cancelled" : "github_review_read_timeout");
        }
        catch (Exception error) when (SafeFailure(error)) { return ReviewReadBlock("github_review_read_failed"); }
    }

    /// <summary>
    /// COMMENT-only review attached to the exact head commit with a durable caller-assigned
    /// run marker. The existing author login is never interpreted as independent GitHub approval.
    /// Checks prior reviews before POST; the caller must also reserve a single mutation durably.
    /// No automatic retry is performed on a possibly completed remote mutation.
    /// </summary>
    public Task<EngineeringPrReviewCommentResult> PostReviewCommentAsync(EngineeringProject project,
        EngineeringTaskView task, EngineeringDocumentPublicationView publication,
        string expectedDocument, string body, CancellationToken ct)
        => PostReviewCommentCoreAsync(project, task, publication, expectedDocument, body, [], ct);

    /// <summary>Exactly one further COMMENT for a new head of the existing PR. A known,
    /// previously verified Office review is the sole permitted historical Office marker.
    /// The full prior body is reconstructed by the caller from durable verdict history.</summary>
    public Task<EngineeringPrReviewCommentResult> PostRevisionReviewAsync(EngineeringProject project,
        EngineeringTaskView task, EngineeringDocumentPublicationView publication, string expectedDocument, string body,
        long priorReviewId, string priorCommit, string priorReviewRunId, string priorBody, CancellationToken ct)
    {
        if (priorReviewId <= 0 || !LowerHex(priorCommit, 40) || priorCommit == task.BaseCommit || priorCommit == publication.CommitSha ||
            !LowerHex(priorReviewRunId, 32) || !ReviewBody(priorBody, out var priorMarker) ||
            priorMarker != ReviewMarkerPrefix + priorReviewRunId + " -->")
            return Task.FromResult(ReviewCommentBlock("github_prior_review_identity"));
        return PostReviewCommentCoreAsync(project, task, publication, expectedDocument, body,
            [new PriorReview(priorReviewId, priorCommit, priorMarker, priorBody)], ct);
    }

    private sealed record PriorReview(long Id, string Commit, string Marker, string Body);

    // Both workflows share the same GitHub COMMENT transport and marker rules.
    // Only the evidence preceding that transport differs between documents and code.
    private sealed record ReviewTarget(int PrNumber, string PrUrl, string CommitSha, int FileCount, long? AccountId = null,
        int CommitCount = 1)
    {
        public static implicit operator ReviewTarget(EngineeringDocumentPublicationView document) =>
            new(document.PrNumber!.Value, document.PrUrl!, document.CommitSha!, 1);
    }

    // Each review is the immutable expected COMMENT reconstructed from persisted
    // evidence, not a hint obtained from a model or an arbitrary GitHub marker.
    private static PriorReview[]? RevisionReviews(EngineeringTaskView task, string? head,
        IReadOnlyList<EngineeringPriorReviewEvidence>? history, bool includesHead)
    {
        if (!LowerHex(head, 40) || history is null || history.Count < 1 || history.Count > (includesHead ? 7 : 6)) return null;
        var reviews = new List<PriorReview>();
        var ids = new HashSet<long>();
        var commits = new HashSet<string>(StringComparer.Ordinal);
        var markers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in history)
        {
            if (entry is null || entry.ReviewId <= 0 || !ids.Add(entry.ReviewId) || !LowerHex(entry.CommitSha, 40) ||
                entry.CommitSha == task.BaseCommit || !commits.Add(entry.CommitSha) ||
                !LowerHex(entry.RunId, 32) || !ReviewBody(entry.Body, out var marker) ||
                marker != ReviewMarkerPrefix + entry.RunId + " -->" || !markers.Add(marker)) return null;
            reviews.Add(new(entry.ReviewId, entry.CommitSha, marker, entry.Body));
        }
        if (includesHead ? reviews[^1].Commit != head : commits.Contains(head!))
            return null;
        return reviews.ToArray();
    }

    public Task<EngineeringPrReviewCommentResult> PostRevisionReviewHistoryAsync(EngineeringProject project,
        EngineeringTaskView task, EngineeringDocumentPublicationView newPublication, string newContent, string body,
        IReadOnlyList<EngineeringPriorReviewEvidence> history, CancellationToken ct)
    {
        var prior = RevisionReviews(task, newPublication.CommitSha, history, includesHead: false);
        return prior is null ? Task.FromResult(ReviewCommentBlock("github_prior_review_identity")) :
            PostReviewCommentCoreAsync(project, task, newPublication, newContent, body, prior, ct);
    }

    /// <summary>Revalidate the pinned old revision and every known Office COMMENT,
    /// before a correction. A foreign, duplicate, missing or edited marker blocks.</summary>
    public async Task<bool> CheckRevisionReviewHistoryAsync(EngineeringProject project, EngineeringTaskView task,
        EngineeringDocumentPublicationView oldPublication, string oldContent, IReadOnlyList<EngineeringPriorReviewEvidence> history,
        CancellationToken ct)
    {
        var prior = RevisionReviews(task, oldPublication.CommitSha, history, includesHead: true);
        if (!Available || prior is null || !ReviewIdentity(project, task, oldPublication, oldContent, out var bytes, out var blobSha)) return false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        try
        {
            var snapshot = await ReadReviewCoreAsync(task, oldPublication, oldContent, bytes, blobSha, token);
            if (!snapshot.Success) return false;
            var (error, _) = await VerifyReviewHistoryAsync(oldPublication, prior, null, null, token);
            return error is null && await VerifyReviewPullAsync(task, oldPublication, token);
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception error) when (SafeFailure(error)) { return false; }
    }

    /// <summary>Before a revision, re-read the old pinned head/content and its confirmed
    /// COMMENT. No mutation is performed when the PR or prior verdict was edited/deleted.</summary>
    public async Task<bool> CheckPriorRevisionReviewAsync(EngineeringProject project, EngineeringTaskView task,
        EngineeringDocumentPublicationView oldPublication, string oldContent, long priorId, string priorBody, CancellationToken ct)
    {
        if (!Available || priorId <= 0 || !ReviewIdentity(project, task, oldPublication, oldContent, out var bytes, out var blobSha) ||
            !ReviewBody(priorBody, out _)) return false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(65));
        var token = timeout.Token;
        try
        {
            var snapshot = await ReadReviewCoreAsync(task, oldPublication, oldContent, bytes, blobSha, token);
            if (!snapshot.Success) return false;
            var evidence = new EngineeringPrReviewCommentResult(true, priorId, oldPublication.PrUrl + "#pullrequestreview-" +
                priorId.ToString(CultureInfo.InvariantCulture), null);
            return await VerifyReviewCommentAsync(PullEndpoint(oldPublication) + "/reviews", evidence, oldPublication, priorBody, token) &&
                await VerifyReviewPullAsync(task, oldPublication, token);
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception error) when (SafeFailure(error)) { return false; }
    }

    private async Task<EngineeringPrReviewCommentResult> PostReviewCommentCoreAsync(EngineeringProject project,
        EngineeringTaskView task, EngineeringDocumentPublicationView publication,
        string expectedDocument, string body, IReadOnlyList<PriorReview> prior, CancellationToken ct)
    {
        if (!Available) return ReviewCommentBlock("github_cli_unavailable");
        if (!ReviewIdentity(project, task, publication, expectedDocument, out var bytes, out var blobSha))
            return ReviewCommentBlock("github_review_identity");
        if (!ReviewBody(body, out var marker)) return ReviewCommentBlock("github_review_body_invalid");
        if (prior.Any(review => review.Marker == marker)) return ReviewCommentBlock("github_prior_review_identity");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        try
        {
            var snapshot = await ReadReviewCoreAsync(task, publication, expectedDocument, bytes, blobSha, token);
            if (!snapshot.Success) return ReviewCommentBlock(snapshot.Error ?? "github_review_read_failed");
            return await PublishVerifiedCommentAsync(task, publication, prior, marker, body, token);
        }
        catch (OperationCanceledException)
        {
            return ReviewCommentBlock(ct.IsCancellationRequested ? "github_cancelled" : "github_review_comment_timeout");
        }
        catch (Exception error) when (SafeFailure(error)) { return ReviewCommentBlock("github_review_lookup_failed"); }
    }

    private async Task<EngineeringPrReviewCommentResult> PublishVerifiedCommentAsync(EngineeringTaskView task,
        ReviewTarget publication, IReadOnlyList<PriorReview> prior, string marker, string body, CancellationToken token)
    {
        var endpoint = PullEndpoint(publication) + "/reviews";
        var (historyError, existing) = await VerifyReviewHistoryAsync(publication, prior, marker, body, token);
        if (historyError is not null) return ReviewCommentBlock(historyError);
        // Metadata may have changed after the file verification while listing reviews.
        if (!await VerifyReviewPullAsync(task, publication, token))
            return ReviewCommentBlock("github_review_revision_changed");
        if (existing is not null)
        {
            return await VerifyReviewCommentAsync(endpoint, existing, publication, body, token) &&
                (publication.AccountId is null || await VerifyReviewPullAsync(task, publication, token))
                ? existing : ReviewCommentBlock("github_review_conflict");
        }
        token.ThrowIfCancellationRequested();
        try
        {
            var posted = await InvokeAsync(["api", "--hostname", "github.com", "--method", "POST", endpoint,
                "--raw-field", "event=COMMENT", "--raw-field", "commit_id=" + publication.CommitSha,
                "--raw-field", "body=" + body], token);
            if (posted.ExitCode != 0 || posted.Truncated) return ReviewCommentBlock("github_review_comment_unconfirmed");
            EngineeringPrReviewCommentResult? accepted;
            using (var json = Parse(posted.Output)) accepted = ValidateReviewComment(json.RootElement, publication, body);
            if (accepted is null || !await VerifyReviewCommentAsync(endpoint, accepted, publication, body, token) ||
                !await VerifyReviewPullAsync(task, publication, token))
                return ReviewCommentBlock("github_review_comment_unconfirmed");
            return accepted;
        }
        catch (Exception error) when (error is OperationCanceledException || SafeFailure(error))
        {
            return ReviewCommentBlock("github_review_comment_unconfirmed");
        }
    }

    private async Task<(string? Error, EngineeringPrReviewCommentResult? Existing)> VerifyReviewHistoryAsync(
        ReviewTarget publication, IReadOnlyList<PriorReview> prior, string? marker, string? body, CancellationToken token)
    {
        var endpoint = PullEndpoint(publication) + "/reviews";
        // A full page cannot demonstrate completeness. No --paginate: fail closed.
        var list = await InvokeAsync(["api", "--hostname", "github.com", "--method", "GET", endpoint,
            "--raw-field", "per_page=100", "--raw-field", "page=1"], token);
        if (list.ExitCode != 0 || list.Truncated) return ("github_review_lookup_failed", null);
        EngineeringPrReviewCommentResult? existing = null;
        var evidence = new Dictionary<long, EngineeringPrReviewCommentResult>();
        var known = prior.ToDictionary(review => review.Id);
        using (var json = Parse(list.Output))
        {
            var reviews = json.RootElement;
            if (reviews.ValueKind != JsonValueKind.Array || reviews.GetArrayLength() >= 100)
                return ("github_review_lookup_failed", null);
            foreach (var review in reviews.EnumerateArray())
            {
                if (!TryProperty(review, "body", out var reviewBody) ||
                    reviewBody.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                    return ("github_review_lookup_failed", null);
                if (TryProperty(review, "id", out var idElement) && idElement.ValueKind == JsonValueKind.Number &&
                    idElement.TryGetInt64(out var id) && known.TryGetValue(id, out var previous))
                {
                    var verified = ValidateReviewComment(review, publication with { CommitSha = previous.Commit }, previous.Body);
                    if (verified is null || !evidence.TryAdd(id, verified))
                        return ("github_prior_review_conflict", null);
                    continue;
                }
                if (marker is null && prior.Count>0 && prior[^1].Commit==publication.CommitSha &&
                    StringEquals(review,"state","CHANGES_REQUESTED"))
                    return ("github_prior_review_conflict",null);
                if (reviewBody.ValueKind == JsonValueKind.Null) continue;
                var text = reviewBody.GetString()!;
                if (!text.Contains(ReviewMarkerPrefix, StringComparison.Ordinal)) continue;
                // During correction preflight there must be no unrecognized marker at
                // all; posting allows only one exact matching current COMMENT for replay.
                if (marker is null || body is null || existing is not null || !text.Contains(marker, StringComparison.Ordinal) || text != body)
                    return ("github_review_conflict", null);
                existing = ValidateReviewComment(review, publication, body);
                if (existing is null) return ("github_review_conflict", null);
            }
        }
        if (evidence.Count != prior.Count) return ("github_prior_review_conflict", null);
        // Independent read-back of every exact prior id/commit/body, not just the
        // newest comment. Validation precedes any attempted POST.
        foreach (var previous in prior)
            if (!await VerifyReviewCommentAsync(endpoint, evidence[previous.Id], publication with { CommitSha = previous.Commit }, previous.Body, token))
                return ("github_prior_review_conflict", null);
        return (null, existing);
    }

    private async Task<EngineeringPrReviewSnapshot> ReadReviewCoreAsync(EngineeringTaskView task,
        EngineeringDocumentPublicationView publication, string document, byte[] expectedBytes, string blobSha,
        CancellationToken token)
    {
        if (!await VerifyReviewPullAsync(task, publication, token))
            return ReviewReadBlock("github_review_revision_changed");
        var files = await InvokeAsync(["api", "--hostname", "github.com", "--method", "GET", PullEndpoint(publication) + "/files",
            "--raw-field", "per_page=2"], token);
        if (files.ExitCode != 0 || files.Truncated) return ReviewReadBlock("github_review_files_failed");
        using (var json = Parse(files.Output))
        {
            var list = json.RootElement;
            // The exact blob must be the only new path in the remote change set. Never use
            // `patch` as content proof: GitHub may omit/truncate patches.
            if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() != 1 ||
                !StringEquals(list[0], "filename", EngineeringDocumentGateway.DocumentPath) ||
                !StringEquals(list[0], "status", "added") || !StringEquals(list[0], "sha", blobSha) ||
                !IntEquals(list[0], "deletions", 0) || HasProperty(list[0], "previous_filename"))
                return ReviewReadBlock("github_review_files_mismatch");
        }
        var error = await VerifyRemoteFileAsync(EngineeringDocumentGateway.DocumentPath, publication.CommitSha!, expectedBytes, blobSha, token);
        if (error is not null) return ReviewReadBlock(error);
        if (!await VerifyReviewPullAsync(task, publication, token))
            return ReviewReadBlock("github_review_revision_changed");
        return new(true, document, null);
    }

    private async Task<string?> VerifyRemoteFileAsync(string path, string commit, byte[] expectedBytes, string blobSha, CancellationToken token)
    {
        var content = await InvokeAsync(["api", "--hostname", "github.com", "--method", "GET",
            RepoEndpoint + "/contents/" + path, "--raw-field", "ref=" + commit], token);
        if (content.ExitCode != 0 || content.Truncated) return "github_review_content_failed";
        using (var json = Parse(content.Output))
        {
            var file = json.RootElement;
            if (!StringEquals(file, "path", path) || HasProperty(file, "submodule_git_url") || HasProperty(file, "target") ||
                !StringEquals(file, "type", "file") || !StringEquals(file, "encoding", "base64") ||
                !StringEquals(file, "sha", blobSha) || !IntEquals(file, "size", expectedBytes.Length) ||
                !TryProperty(file, "content", out var encoded) || encoded.ValueKind != JsonValueKind.String)
                return "github_review_content_mismatch";
            var base64 = encoded.GetString()!;
            // A 20000-UTF-16-unit document is at most 60000 UTF-8 bytes. Permit its base64
            // plus GitHub's wrapped lines, while bounding decoded allocation and stdout.
            if (base64.Length > 90_000) return "github_review_content_mismatch";
            byte[] remote;
            try { remote = Convert.FromBase64String(base64); }
            catch (FormatException) { return "github_review_content_mismatch"; }
            if (!remote.AsSpan().SequenceEqual(expectedBytes)) return "github_review_content_mismatch";
        }
        return null;
    }

    private async Task<bool> VerifyReviewPullAsync(EngineeringTaskView task, ReviewTarget publication,
        CancellationToken ct)
    {
        var result = await InvokeAsync(["api", "--hostname", "github.com", "--method", "GET", PullEndpoint(publication)], ct);
        if (result.ExitCode != 0 || result.Truncated) return false;
        using var json = Parse(result.Output);
        var value = json.RootElement;
        var valid = Validate(value, task.Branch!, publication.CommitSha!);
        return valid is not null && valid.Number == publication.PrNumber && valid.Url == publication.PrUrl &&
            TryProperty(value, "draft", out var draft) && draft.ValueKind == JsonValueKind.False &&
            TryProperty(value, "base", out var @base) && StringEquals(@base, "sha", task.BaseCommit!) &&
            IntEquals(value, "changed_files", publication.FileCount) &&
            (publication.AccountId is null ||
                IntEquals(value, "commits", publication.CommitCount) && MatchesUser(value, publication.AccountId.Value));
    }

    private async Task<bool> VerifyReviewCommentAsync(string endpoint, EngineeringPrReviewCommentResult evidence,
        ReviewTarget publication, string body, CancellationToken ct)
    {
        var result = await InvokeAsync(["api", "--hostname", "github.com", "--method", "GET",
            endpoint + "/" + evidence.ReviewId!.Value.ToString(CultureInfo.InvariantCulture)], ct);
        if (result.ExitCode != 0 || result.Truncated) return false;
        using var json = Parse(result.Output);
        return ValidateReviewComment(json.RootElement, publication, body) == evidence;
    }

    private static EngineeringPrReviewCommentResult? ValidateReviewComment(JsonElement review,
        ReviewTarget publication, string body)
    {
        if (!StringEquals(review, "state", "COMMENTED") || !StringEquals(review, "commit_id", publication.CommitSha!) ||
            publication.AccountId is long account && !MatchesUser(review, account) ||
            !StringEquals(review, "body", body) || !TryProperty(review, "id", out var idElement) ||
            idElement.ValueKind != JsonValueKind.Number || !idElement.TryGetInt64(out var id) || id <= 0) return null;
        var url = publication.PrUrl + "#pullrequestreview-" + id.ToString(CultureInfo.InvariantCulture);
        return StringEquals(review, "html_url", url) ? new(true, id, url, null) : null;
    }

    private static string PullEndpoint(ReviewTarget publication) =>
        PullsEndpoint + "/" + publication.PrNumber.ToString(CultureInfo.InvariantCulture);

    private static bool ReviewIdentity(EngineeringProject project, EngineeringTaskView task,
        EngineeringDocumentPublicationView publication, string expectedDocument, out byte[] bytes, out string blobSha)
    {
        bytes = []; blobSha = "";
        if (!AllowedProject(project) || task.ProjectId != project.Id || task.TaskStatus != "review" ||
            task.AssigneeId is not (RuntimeBindings.VictorEmployee or RuntimeBindings.FoxyEmployee) || task.WorkspaceAssigneeId != task.AssigneeId || task.WorkspaceState != "ready" ||
            task.Error is not null || !LowerHex(task.TaskId, 32) || !LowerHex(task.WorkspaceId, 32) ||
            !LowerHex(task.BaseCommit, 40) || task.Branch != "vo/task-" + task.TaskId ||
            publication.TaskId != task.TaskId || publication.WorkspaceId != task.WorkspaceId ||
            !LowerHex(publication.DocumentRunId, 32) || !LowerHex(publication.DocumentSha256, 64) ||
            publication.Status != "pr_created" || publication.Error is not null ||
            string.IsNullOrWhiteSpace(publication.CommittedAt) || string.IsNullOrWhiteSpace(publication.PushedAt) ||
            publication.PrNumber is not > 0 || publication.PrUrl != "https://github.com/" + Repository +
                "/pull/" + publication.PrNumber.Value.ToString(CultureInfo.InvariantCulture) ||
            !LowerHex(publication.CommitSha, 40) || publication.CommitSha == task.BaseCommit ||
            !EngineeringDocumentGateway.TryDocumentBytes(expectedDocument, out bytes, out var sha256) ||
            sha256 != publication.DocumentSha256) return false;
        // GitHub's Git SHA-1 blob identity is not the separate Office SHA-256 of raw bytes.
        // Both remote files and contents must refer to this exact blob (incl. line endings).
        blobSha = ReviewBlobSha(bytes);
        return true;
    }

    private static string ReviewBlobSha(byte[] bytes)
    {
        var header = Encoding.ASCII.GetBytes("blob " + bytes.Length.ToString(CultureInfo.InvariantCulture) + "\0");
        return Convert.ToHexStringLower(SHA1.HashData([.. header, .. bytes]));
    }

    private static bool ReviewBody(string body, out string marker)
    {
        marker = "";
        if (string.IsNullOrWhiteSpace(body) || body.Length > ReviewBodyLimit ||
            !EngineeringDocumentGateway.TryDocumentBytes(body, out _, out _) || body.Contains('@') ||
            body.Contains("://", StringComparison.Ordinal) || body.Contains("<img", StringComparison.OrdinalIgnoreCase) ||
            body.Contains("<script", StringComparison.OrdinalIgnoreCase)) return false;
        var matches = ReviewMarker.Matches(body);
        if (matches.Count != 1) return false;
        marker = matches[0].Value.TrimEnd('\r');
        return body.IndexOf(ReviewMarkerPrefix, StringComparison.Ordinal) == body.LastIndexOf(ReviewMarkerPrefix, StringComparison.Ordinal);
    }

    private static bool HasProperty(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.EnumerateObject().Any(item => item.NameEquals(key));
    private static bool IntEquals(JsonElement obj, string key, int expected) => TryProperty(obj, key, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var actual) && actual == expected;
    private static EngineeringPrReviewSnapshot ReviewReadBlock(string code) => new(false, null, code);
    private static EngineeringPrReviewCommentResult ReviewCommentBlock(string code) => new(false, null, null, code);
}
