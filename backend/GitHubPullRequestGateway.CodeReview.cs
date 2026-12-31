using System.Globalization;
using System.Text;
using System.Text.Json;

namespace VirtualOffice.Api;

public sealed partial class GitHubPullRequestGateway
{
    internal async Task<string?> ReadQaHeadAsync(CodeQaView qa, CancellationToken ct)
    {
        if (!_codeEnabled || !Available || qa.PrNumber < 1) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var response = await InvokeAsync(["api","--hostname","github.com","--method","GET",
                PullsEndpoint + "/" + qa.PrNumber.ToString(CultureInfo.InvariantCulture)], timeout.Token);
            if (response.ExitCode != 0 || response.Truncated) return null;
            using var doc = Parse(response.Output);
            var root = doc.RootElement;
            return IntEquals(root,"number",qa.PrNumber) && TryProperty(root,"head",out var head) &&
                TryProperty(head,"sha",out var sha) && sha.ValueKind == JsonValueKind.String ? sha.GetString() : null;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception error) when (SafeFailure(error)) { return null; }
    }

    internal Task<EngineeringPrReviewSnapshot> ReadQaSnapshotAsync(EngineeringProject project, EngineeringTaskView task,
        EngineeringCodeView code, EngineeringPriorReviewEvidence[] history, CancellationToken ct)
    {
        var prior = RevisionReviews(task, code.Publication?.CommitSha, history, includesHead: true);
        return prior is not { Length: >= 1 and <= 4 } || code.Review is not { Status:"commented", Decision:"approve" } pr ||
            prior[^1].Id != pr.ReviewId || pr.CommitSha != code.Publication?.CommitSha || task.TaskStatus != "review"
            ? Task.FromResult(ReviewReadBlock("github_prior_review_identity"))
            : ReadCodeSnapshotAsync(project, task, code, prior, ct);
    }

    internal Task<EngineeringPrReviewSnapshot> ReadCodeReviewAsync(EngineeringProject project,
        EngineeringTaskView task, EngineeringCodeView code, CancellationToken ct) =>
        ReadCodeSnapshotAsync(project, task, code, [], ct);

    // Before a correction, history ends at the currently published (reviewed) head.
    // After a correction, the only extra commit permitted is the new unreviewed head.
    internal Task<EngineeringPrReviewSnapshot> ReadCodeRoundAsync(EngineeringProject project,
        EngineeringTaskView task, EngineeringCodeView code, EngineeringPriorReviewEvidence[] history, CancellationToken ct)
    {
        var head = code.Publication?.CommitSha;
        var prior = history is { Length: >= 1 and <= 3 }
            ? RevisionReviews(task, head, history, includesHead: history[^1]?.CommitSha == head) : null;
        return prior is null ? Task.FromResult(ReviewReadBlock("github_prior_review_identity")) :
            ReadCodeSnapshotAsync(project, task, code, prior, ct);
    }

    private async Task<EngineeringPrReviewSnapshot> ReadCodeSnapshotAsync(EngineeringProject project,
        EngineeringTaskView task, EngineeringCodeView code, PriorReview[] prior, CancellationToken ct)
    {
        if (!_codeEnabled || !Available) return ReviewReadBlock("github_cli_unavailable");
        if (!CodeReviewIdentity(project, task, code, prior.Length > 0)) return ReviewReadBlock("github_review_identity");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(55));
        try
        {
            var (snapshot, _) = await ReadCodeReviewCoreAsync(task, code, prior, posting: false, timeout.Token);
            return snapshot;
        }
        catch (OperationCanceledException)
        {
            return ReviewReadBlock(ct.IsCancellationRequested ? "github_cancelled" : "github_review_read_timeout");
        }
        catch (Exception error) when (SafeFailure(error)) { return ReviewReadBlock("github_review_read_failed"); }
    }

    internal Task<EngineeringPrReviewCommentResult> PostCodeReviewCommentAsync(EngineeringProject project,
        EngineeringTaskView task, EngineeringCodeView code, string body, CancellationToken ct) =>
        PublishCodeCommentAsync(project, task, code, [], body, ct);

    internal Task<EngineeringPrReviewCommentResult> PostCodeRoundAsync(EngineeringProject project,
        EngineeringTaskView task, EngineeringCodeView code, EngineeringPriorReviewEvidence[] history,
        string body, CancellationToken ct)
    {
        var prior = history is { Length: >= 1 and <= 3 }
            ? RevisionReviews(task, code.Publication?.CommitSha, history, includesHead: false) : null;
        return prior is null ? Task.FromResult(ReviewCommentBlock("github_prior_review_identity")) :
            PublishCodeCommentAsync(project, task, code, prior, body, ct);
    }

    private async Task<EngineeringPrReviewCommentResult> PublishCodeCommentAsync(EngineeringProject project,
        EngineeringTaskView task, EngineeringCodeView code, PriorReview[] prior, string body, CancellationToken ct)
    {
        if (!_codeEnabled || !Available) return ReviewCommentBlock("github_cli_unavailable");
        if (!CodeReviewIdentity(project, task, code, prior.Length > 0)) return ReviewCommentBlock("github_review_identity");
        if (!ReviewBody(body, out var marker)) return ReviewCommentBlock("github_review_body_invalid");
        if (prior.Any(r => r.Marker == marker)) return ReviewCommentBlock("github_prior_review_identity");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            var (snapshot, publication) = await ReadCodeReviewCoreAsync(task, code, prior, posting: true, timeout.Token);
            if (!snapshot.Success || publication is null)
                return ReviewCommentBlock(snapshot.Error ?? "github_review_read_failed");
            return await PublishVerifiedCommentAsync(task, publication, prior, marker, body, timeout.Token);
        }
        catch (OperationCanceledException)
        {
            return ReviewCommentBlock(ct.IsCancellationRequested ? "github_cancelled" : "github_review_comment_timeout");
        }
        catch (Exception error) when (SafeFailure(error)) { return ReviewCommentBlock("github_review_lookup_failed"); }
    }

    private static bool CodeReviewIdentity(EngineeringProject project, EngineeringTaskView task, EngineeringCodeView code,
        bool correction) =>
        AllowedProject(project) && task.ProjectId == project.Id && task.Error is null &&
        (task.TaskStatus == "review" || correction && task.TaskStatus == "in_progress") &&
        task.WorkspaceState == "ready" && task.WorkspaceAssigneeId == task.AssigneeId && task.AssigneeId == code.AuthorId &&
        (code.AuthorId, code.ReviewerId) is (RuntimeBindings.FoxyEmployee, RuntimeBindings.VictorEmployee)
            or (RuntimeBindings.VictorEmployee, RuntimeBindings.FoxyEmployee) &&
        (task.TaskId != UsageSortTask || task.AssigneeId == RuntimeBindings.FoxyEmployee) &&
        LowerHex(task.TaskId, 32) && LowerHex(task.WorkspaceId, 32) && LowerHex(task.BaseCommit, 40) &&
        task.Branch == "vo/task-" + task.TaskId && code.TaskId == task.TaskId && code.WorkspaceId == task.WorkspaceId &&
        code.Status == "applied" && code.Error is null && !code.CanRecover && !string.IsNullOrWhiteSpace(code.AppliedAt) &&
        LowerHex(code.RunId, 32) && LowerHex(code.ProposalSha256, 64) &&
        code.Publication is { Status: "published", Error: null, PullRequestNumber: > 0 } pub &&
        LowerHex(pub.CommitSha, 40) && pub.CommitSha != task.BaseCommit &&
        pub.PullRequestUrl == "https://github.com/" + Repository + "/pull/" + pub.PullRequestNumber.Value.ToString(CultureInfo.InvariantCulture) &&
        EngineeringCodeGateway.ValidChanges(code.Baselines, code.Changes);

    private async Task<(EngineeringPrReviewSnapshot Snapshot, ReviewTarget? Publication)> ReadCodeReviewCoreAsync(
        EngineeringTaskView task, EngineeringCodeView code, PriorReview[] prior, bool posting, CancellationToken token)
    {
        var accountId = await ReadAccountAsync(token);
        if (accountId <= 0) return (ReviewReadBlock("github_account_unconfirmed"), null);
        var pub = code.Publication!;
        var changes = code.Changes!;
        var commits = prior.Select(r => r.Commit).ToList();
        if (commits.Count == 0 || commits[^1] != pub.CommitSha) commits.Add(pub.CommitSha!);
        var target = new ReviewTarget(pub.PullRequestNumber!.Value, pub.PullRequestUrl!, pub.CommitSha!, changes.Length,
            accountId, commits.Count);
        if (!await VerifyReviewPullAsync(task, target, token))
            return (ReviewReadBlock("github_review_revision_changed"), null);
        if (prior.Length > 0 && !await VerifyCodeAncestryAsync(target, task.BaseCommit!, commits, token))
            return (ReviewReadBlock("github_review_ancestry_mismatch"), null);

        var list = await InvokeAsync(["api", "--hostname", "github.com", "--method", "GET", PullEndpoint(target) + "/files",
            "--raw-field", "per_page=" + (EngineeringCodeGateway.MaxFiles + 1).ToString(CultureInfo.InvariantCulture)], token);
        if (list.ExitCode != 0 || list.Truncated) return (ReviewReadBlock("github_review_files_failed"), null);
        var expected = changes.ToDictionary(c => c.Path, StringComparer.Ordinal);
        using (var files = Parse(list.Output))
        {
            if (files.RootElement.ValueKind != JsonValueKind.Array || files.RootElement.GetArrayLength() != changes.Length)
                return (ReviewReadBlock("github_review_files_mismatch"), null);
            foreach (var file in files.RootElement.EnumerateArray())
            {
                if (!TryProperty(file, "filename", out var name) || name.ValueKind != JsonValueKind.String ||
                    !expected.Remove(name.GetString()!, out var change) || HasProperty(file, "previous_filename") ||
                    !StringEquals(file, "status", change.BeforeSha256 is null ? "added" : "modified") ||
                    change.BeforeSha256 is null && !IntEquals(file, "deletions", 0) ||
                    !StringEquals(file, "sha", ReviewBlobSha(Encoding.UTF8.GetBytes(change.Content))))
                    return (ReviewReadBlock("github_review_files_mismatch"), null);
            }
        }

        // No GitHub-provided URL or path is ever used as an endpoint. For a new
        // file the PR must prove status=added. Every existing preimage is fetched
        // at the pinned base, every replacement at the exact published SHA.
        foreach (var change in changes)
        {
            var original = code.Baselines.Single(b => b.Path == change.Path).Content;
            if (original is not null)
            {
                var before = Encoding.UTF8.GetBytes(original);
                var error = await VerifyRemoteFileAsync(change.Path, task.BaseCommit!, before, ReviewBlobSha(before), token);
                if (error is not null) return (ReviewReadBlock(error), null);
            }
            var after = Encoding.UTF8.GetBytes(change.Content);
            var mismatch = await VerifyRemoteFileAsync(change.Path, target.CommitSha, after, ReviewBlobSha(after), token);
            if (mismatch is not null) return (ReviewReadBlock(mismatch), null);
        }
        // On POST the common publisher performs this verification with the current
        // marker too, allowing an exact already-submitted review to be reconciled.
        if (!posting && prior.Length > 0)
        {
            var (error, _) = await VerifyReviewHistoryAsync(target, prior, null, null, token);
            if (error is not null) return (ReviewReadBlock(error), null);
        }
        if (!await VerifyReviewPullAsync(task, target, token))
            return (ReviewReadBlock("github_review_revision_changed"), null);
        var diff = CodeReviewDiff(code.Baselines, changes);
        if (diff is null) return (ReviewReadBlock("github_review_diff_limit"), null);
        return (new(true, diff, null), target);
    }

    private async Task<bool> VerifyCodeAncestryAsync(ReviewTarget target, string parent, IReadOnlyList<string> expected,
        CancellationToken token)
    {
        // At most four commits (original + three corrections). The extra slot
        // and the PR's total prevent accepting a truncated first page as history.
        var list = await InvokeAsync(["api", "--hostname", "github.com", "--method", "GET",
            PullEndpoint(target) + "/commits", "--raw-field", "per_page=5"], token);
        if (list.ExitCode != 0 || list.Truncated) return false;
        using var json = Parse(list.Output);
        var commits = json.RootElement;
        if (commits.ValueKind != JsonValueKind.Array || commits.GetArrayLength() != expected.Count) return false;
        for (var i = 0; i < expected.Count; i++)
        {
            var commit = commits[i];
            if (!StringEquals(commit, "sha", expected[i]) ||
                !TryProperty(commit, "parents", out var parents) || parents.ValueKind != JsonValueKind.Array ||
                parents.GetArrayLength() != 1 || !StringEquals(parents[0], "sha", parent)) return false;
            parent = expected[i];
        }
        return parent == target.CommitSha;
    }

    // GitHub may omit or truncate a patch. Use only validated whole files, with
    // full context so line numbers, untouched code and missing final LFs survive.
    internal static string? CodeReviewDiff(EngineeringCodeBaseline[] baselines, EngineeringCodeChange[] changes)
    {
        if (!EngineeringCodeGateway.ValidChanges(baselines, changes)) return null;
        var diff = new StringBuilder();
        foreach (var change in changes.OrderBy(c => c.Path, StringComparer.Ordinal))
        {
            var original = baselines.Single(b => b.Path == change.Path).Content;
            var before = Lines(original ?? "");
            var after = Lines(change.Content);
            diff.Append("--- ").Append(original is null ? "/dev/null" : "a/" + change.Path)
                .Append("\n+++ b/").Append(change.Path).Append('\n')
                .Append(FormattableString.Invariant($"@@ -{(before.Length == 0 ? 0 : 1)},{before.Length} +1,{after.Length} @@\n"));

            // Trim exact prefix and suffix before solving the remaining line LCS.
            // For unusually many short lines fall back to one replacement hunk,
            // never an unbounded quadratic allocation or a truncated result.
            int i = 0, j = 0, n = before.Length, m = after.Length;
            while (i < n && j < m && before[i] == after[j]) { Write(' ', before[i++]); j++; }
            while (n > i && m > j && before[n - 1] == after[m - 1]) { n--; m--; }
            var width = m - j + 1;
            var cells = (n - i + 1) * width;
            if (cells <= 2_000_000 && i < n && j < m)
            {
                var common = new ushort[cells];
                int Cell(int a, int b) => (n - a) * width + m - b;
                for (int a = n - 1; a >= i; a--)
                    for (int b = m - 1; b >= j; b--)
                        common[Cell(a, b)] = before[a] == after[b]
                            ? (ushort)(1 + common[Cell(a + 1, b + 1)])
                            : Math.Max(common[Cell(a + 1, b)], common[Cell(a, b + 1)]);
                while (i < n && j < m)
                {
                    if (before[i] == after[j]) { Write(' ', before[i++]); j++; }
                    else if (common[Cell(i + 1, j)] >= common[Cell(i, j + 1)]) Write('-', before[i++]);
                    else Write('+', after[j++]);
                }
            }
            while (i < n) Write('-', before[i++]);
            while (j < m) Write('+', after[j++]);
            while (i < before.Length) Write(' ', before[i++]);
        }
        return diff.Length <= 48_000 ? diff.ToString() : null;

        static string[] Lines(string text)
        {
            var lines = new List<string>();
            for (var start = 0; start < text.Length;)
            {
                var end = text.IndexOf('\n', start);
                end = end < 0 ? text.Length : end + 1;
                lines.Add(text[start..end]);
                start = end;
            }
            return lines.ToArray();
        }
        void Write(char sign, string line)
        {
            diff.Append(sign).Append(line);
            if (!line.EndsWith('\n')) diff.Append("\n\\ No newline at end of file\n");
        }
    }
}
