using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("EngineeringPublicationPipelineContract")]

namespace VirtualOffice.Api;

internal sealed record EngineeringPublicationOperations(
    Func<CancellationToken, Task<EngineeringPullRequestResult>> CheckAccess,
    Func<CancellationToken, Task<EngineeringPublicationGitResult>> Commit,
    Func<string, CancellationToken, Task<EngineeringPublicationGitResult>> Push,
    Func<string, CancellationToken, Task<EngineeringPullRequestResult>> CreatePullRequest);

internal delegate EngineeringDocumentPublicationView PersistPublicationStage(EngineeringDocumentPublicationView current,
    string next, string? commitSha, int? prNumber, string? prUrl, string? error);

/// <summary>The only order allowed for an already-reserved publication. All external results
/// must be committed to SQLite before the next operation. No retry, merge, or reviewer call.</summary>
internal static class EngineeringPublicationPipeline
{
    internal static async Task<EngineeringDocumentPublicationView> RunAsync(EngineeringDocumentPublicationView reserved,
        EngineeringPublicationOperations operations, PersistPublicationStage persist, Func<Task> notify, CancellationToken ct)
    {
        if (reserved.Status != "committing") throw new InvalidOperationException("Expected new publication reservation.");
        var current = reserved;
        async Task<EngineeringDocumentPublicationView> Advance(string next, string? commit = null, int? number = null,
            string? url = null, string? error = null)
        {
            var nextView = persist(current, next, commit, number, url, error);
            if (nextView.Status != next || nextView.TaskId != reserved.TaskId || nextView.WorkspaceId != reserved.WorkspaceId ||
                nextView.DocumentRunId != reserved.DocumentRunId || nextView.DocumentSha256 != reserved.DocumentSha256 ||
                (commit is not null ? nextView.CommitSha != commit : nextView.CommitSha != current.CommitSha))
                throw new InvalidOperationException("Publication stage was not durably confirmed.");
            current = nextView;
            await notify();
            return current;
        }
        Task<EngineeringDocumentPublicationView> Block(string? error) => Advance("blocked", error: SafeError(error));
        try
        {
            ct.ThrowIfCancellationRequested();
            var access = await operations.CheckAccess(ct);
            if (!access.Success) return await Block("github_access_unconfirmed");

            var commit = await operations.Commit(ct);
            if (!commit.Success || !ObjectId(commit.CommitSha)) return await Block(commit.Error ?? "commit_unconfirmed");
            await Advance("committed", commit: commit.CommitSha);

            ct.ThrowIfCancellationRequested();
            await Advance("pushing");
            var push = await operations.Push(commit.CommitSha!, ct);
            if (!push.Success || push.CommitSha != commit.CommitSha) return await Block(push.Error ?? "push_unconfirmed");
            await Advance("pushed");

            ct.ThrowIfCancellationRequested();
            await Advance("creating_pr");
            var pr = await operations.CreatePullRequest(commit.CommitSha!, ct);
            if (!pr.Success || pr.Number is not > 0 || pr.Url != $"https://github.com/PlatonovLex/virtual-office/pull/{pr.Number}")
                return await Block(pr.Error ?? "pull_request_unconfirmed");
            return await Advance("pr_created", number: pr.Number, url: pr.Url);
        }
        catch (Exception)
        {
            // A persistence error may mean the stage was actually committed. Do not replace
            // confirmed evidence or repeat any external operation. If the guarded transition
            // fails, the remaining intermediate state is quarantined by startup recovery.
            if (current.Status is "pr_created" or "blocked") return current;
            return await Block("publication_outcome_unconfirmed");
        }
    }

    private static bool ObjectId(string? value) => value is { Length: 40 or 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static string SafeError(string? code) => code is { Length: > 0 and <= 100 } &&
        code.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_') ? code : "publication_outcome_unconfirmed";
}
