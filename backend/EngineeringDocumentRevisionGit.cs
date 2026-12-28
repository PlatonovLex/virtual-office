using System.Text;

namespace VirtualOffice.Api;

public sealed partial class GitRepositoryGateway
{
    private const string RevisionCommitMessage = "docs: address GitHub publication policy review";
    private const int MaxRevisionCommitEvidence = 7;

    // A history-aware operation accepts only a bounded, ordered chain of immutable
    // commit/content evidence. The last item must be the exact expected head.
    private static bool RevisionHistoryMatches(IReadOnlyList<EngineeringRevisionCommitEvidence> history,
        string head, byte[] expectedBytes, string? baseCommit)
    {
        if (history.Count is < 1 or > MaxRevisionCommitEvidence) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? priorHash = null;
        byte[]? finalBytes = null;
        foreach (var entry in history)
        {
            if (entry is null || !IsPublicationCommit(entry.CommitSha, baseCommit) || !seen.Add(entry.CommitSha) ||
                !EngineeringDocumentGateway.TryDocumentBytes(entry.Content, out var bytes, out var hash) ||
                hash != entry.DocumentSha256 || hash == priorHash) return false;
            priorHash = hash;
            finalBytes = bytes;
        }
        return history[^1].CommitSha == head && finalBytes!.AsSpan().SequenceEqual(expectedBytes);
    }

    private async Task<bool> VerifyRevisionCommitChainAsync(string executable, string repository, string pinnedTree,
        string baseCommit, string authorId, IReadOnlyList<EngineeringRevisionCommitEvidence> history, CancellationToken token)
    {
        var previous = baseCommit;
        foreach (var entry in history)
        {
            if (!EngineeringDocumentGateway.TryDocumentBytes(entry.Content, out var bytes, out _)) return false;
            var parent = await RunAsync(executable, repository, ResultLimit, token, "rev-list", "--parents", "-n", "1", entry.CommitSha);
            if (!Succeeded(parent) || !TrySingleLine(parent.Output, out var relation) || relation != entry.CommitSha + " " + previous)
                return false;
            var tree = await RunAsync(executable, repository, TreeOutputLimit, token, "ls-tree", "-r", "-z", "--full-tree", entry.CommitSha);
            if (!Succeeded(tree) || !IsExactPublicationTree(pinnedTree, tree.Output, bytes, baseCommit) ||
                !await VerifyPublicationBlobAsync(executable, repository, bytes, baseCommit, token) ||
                !await VerifyPublicationIdentityAsync(executable, repository, entry.CommitSha, authorId, token)) return false;
            previous = entry.CommitSha;
        }
        return true;
    }

    // A bounded first revision must descend from the original one-file publication.
    // The prior commit is fixed by persisted history. It must add precisely the same
    // ordinary file and no other changes, and its blob must differ from the new one.
    private static bool IsExactPriorPublicationTree(string pinnedTree, string previousTree, byte[] newBytes, string baseCommit)
    {
        if (!SafeCheckoutTree(pinnedTree) || !SafeCheckoutTree(previousTree)) return false;
        var pinned = pinnedTree.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var previous = previousTree.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var expected = pinned.ToHashSet(StringComparer.Ordinal);
        var additions = previous.Where(entry => !expected.Contains(entry)).ToArray();
        if (expected.Count != pinned.Length || previous.Length != pinned.Length + 1 || additions.Length != 1 ||
            !expected.IsSubsetOf(previous)) return false;
        const string prefix = "100644 blob ";
        var suffix = "\t" + EngineeringDocumentGateway.DocumentPath;
        var added = additions[0];
        if (!added.StartsWith(prefix, StringComparison.Ordinal) || !added.EndsWith(suffix, StringComparison.Ordinal) ||
            added.Length != prefix.Length + baseCommit.Length + suffix.Length) return false;
        var blob = added.Substring(prefix.Length, baseCommit.Length);
        return IsObjectId(blob) && blob == blob.ToLowerInvariant() && blob != PublicationBlobId(newBytes, baseCommit);
    }

    internal async Task<EngineeringDocumentWorkspaceCheck> CheckDocumentRevisionAsync(EngineeringProject project,
        EngineeringTaskView task, string dataDirectory, string oldContent, string oldSha, string oldCommit, CancellationToken ct,
        IReadOnlyList<EngineeringRevisionCommitEvidence>? history = null)
    {
        EngineeringDocumentWorkspaceCheck Block(string error) => new(false, null, error);
        if (!PublicationProjectAllowed(project)) return Block("document_publication_remote_not_allowed");
        if (!EngineeringDocumentGateway.TryDocumentBytes(oldContent, out var bytes, out var hash) || hash != oldSha ||
            !IsPublicationCommit(oldCommit, task.BaseCommit)) return Block("invalid_document_evidence");
        if (history is { Count: < 1 or > MaxRevisionCommitEvidence }) return Block("document_revision_history_invalid");
        history = history?.ToArray();
        if (history is not null && !RevisionHistoryMatches(history, oldCommit, bytes, task.BaseCommit))
            return Block("document_revision_history_invalid");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(DocumentTimeout);
        var token = timeout.Token;
        try
        {
            var verified = await VerifyDocumentWorkspaceAsync(project, task, dataDirectory, bytes, token, review: true,
                publicationCommit: oldCommit, revisionHistory: history);
            if (verified.Error is not null) return Block(verified.Error);
            var repository = verified.Destination!;
            var executable = ResolveExecutable(project.RepositoryPath);
            if (executable is null || !await HasDirectPublicationHeadAsync(executable, repository, task.Branch!, oldCommit, token) ||
                !await VerifyPublicationIdentityAsync(executable, repository, oldCommit, task.AssigneeId, token)) return Block("document_publication_head_invalid");
            var actual = await ReadMatchingDocumentBytesAsync(DocumentFile(repository), bytes, token);
            return actual is null ? Block("document_target_conflict") : new(true, new UTF8Encoding(false, true).GetString(actual), null);
        }
        catch (OperationCanceledException) { return Block(ct.IsCancellationRequested ? "cancelled" : "timeout"); }
        catch (Exception error) when (DocumentIoFailure(error)) { return Block("document_workspace_unavailable"); }
    }

    internal async Task<EngineeringPublicationGitResult> CommitDocumentRevisionAsync(EngineeringProject project,
        EngineeringTaskView task, string dataDirectory, string oldContent, string oldSha, string oldCommit,
        string newContent, string newSha, CancellationToken ct, IReadOnlyList<EngineeringRevisionCommitEvidence>? history = null)
    {
        EngineeringPublicationGitResult Block(string error) => new(false, null, error);
        if (!PublicationProjectAllowed(project)) return Block("document_publication_remote_not_allowed");
        if (!EngineeringDocumentGateway.TryDocumentBytes(oldContent, out var oldBytes, out var oldHash) || oldHash != oldSha ||
            !EngineeringDocumentGateway.TryDocumentBytes(newContent, out var bytes, out var hash) || hash != newSha ||
            oldHash == hash || !IsPublicationCommit(oldCommit, task.BaseCommit)) return Block("invalid_document_evidence");
        if (history is { Count: < 1 or >= MaxRevisionCommitEvidence }) return Block("document_revision_history_invalid");
        history = history?.ToArray();
        if (history is not null && (history.Count >= MaxRevisionCommitEvidence || !RevisionHistoryMatches(history, oldCommit, oldBytes, task.BaseCommit)))
            return Block("document_revision_history_invalid");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(DocumentTimeout);
        var token = timeout.Token;
        var touched = false;
        try
        {
            var verified = await VerifyDocumentWorkspaceAsync(project, task, dataDirectory, oldBytes, token, review: true,
                publicationCommit: oldCommit, revisionHistory: history);
            if (verified.Error is not null) return Block(verified.Error);
            var repository = verified.Destination!;
            var executable = ResolveExecutable(project.RepositoryPath);
            if (executable is null || !await HasDirectPublicationHeadAsync(executable, repository, task.Branch!, oldCommit, token) ||
                !await VerifyPublicationIdentityAsync(executable, repository, oldCommit, task.AssigneeId, token)) return Block("document_publication_head_invalid");
            var metadata = await InspectCloneSourceAsync(executable, Path.Combine(repository, ".git"), token);
            if (metadata is null) return Block("document_git_metadata_invalid");
            var pinned = await RunAsync(executable, repository, TreeOutputLimit, token, "ls-tree", "-r", "-z", "--full-tree", task.BaseCommit!);
            if (!Succeeded(pinned) || !SafeCheckoutTree(pinned.Output)) return Block("document_unsafe_tree");

            // Replace only the previously verified file atomically in the reserved copy.
            // A failed/uncertain operation is never rolled back or replayed automatically.
            var target = DocumentFile(repository);
            var directory = Path.GetDirectoryName(target)!;
            var temporary = Path.Combine(directory, ".vo-revision-" + Guid.NewGuid().ToString("N") + ".tmp");
            token.ThrowIfCancellationRequested();
            if (!OrdinaryDirectory(directory) || !await MatchesDocumentBytesAsync(target, oldBytes, token) || Exists(temporary))
                return Block("document_target_conflict");
            touched = true;
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes.AsMemory(), token);
                stream.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            if (!OrdinaryDirectory(directory) || !await MatchesDocumentBytesAsync(target, oldBytes, token) ||
                !await MatchesDocumentBytesAsync(temporary, bytes, token) ||
                !await HasDirectPublicationHeadAsync(executable, repository, task.Branch!, oldCommit, token))
                return Block("document_revision_commit_uncertain");
            File.Move(temporary, target, overwrite: true);

            // Service-owned bytes, immutable single entry, no add/filters or external tooling.
            var documentId = PublicationBlobId(bytes, task.BaseCommit!);
            var blob = await RunCoreAsync(executable, repository, ResultLimit, token, false, null, bytes,
                ["hash-object", "-w", "--stdin", "--no-filters"]);
            if (!MatchesCommit(blob, documentId) || !await VerifyPublicationBlobAsync(executable, repository, bytes, task.BaseCommit!, token))
                return Block("document_revision_commit_uncertain");
            var staged = await RunAsync(executable, repository, ResultLimit, token, "update-index", "--cacheinfo",
                "100644," + documentId + "," + EngineeringDocumentGateway.DocumentPath);
            if (!Succeeded(staged)) return Block("document_revision_commit_uncertain");
            var writtenTree = await RunAsync(executable, repository, ResultLimit, token, "write-tree");
            if (!Succeeded(writtenTree) || !TrySingleLine(writtenTree.Output, out var treeId) || !IsObjectId(treeId) || treeId.Length != documentId.Length)
                return Block("document_revision_commit_uncertain");
            var tree = await RunAsync(executable, repository, TreeOutputLimit, token, "ls-tree", "-r", "-z", "--full-tree", treeId);
            if (!Succeeded(tree) || !IsExactPublicationTree(pinned.Output, tree.Output, bytes, task.BaseCommit!))
                return Block("document_publication_tree_invalid");

            var paths = tree.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(entry => entry[(entry.IndexOf('\t') + 1)..]).ToArray();
            var status = await RunAsync(executable, repository, ResultLimit, token, "status", "--porcelain=v1", "-z", "--ignore-submodules=none", "--untracked-files=all");
            var ignored = await RunAsync(executable, repository, 1, token, "ls-files", "--others", "--ignored", "--exclude-standard", "-z");
            if (!await MatchesDocumentIndexAsync(executable, repository, tree.Output, paths, token) ||
                !Succeeded(status) || status.Output != "M  " + EngineeringDocumentGateway.DocumentPath + "\0" ||
                !Succeeded(ignored) || ignored.Output.Length != 0 || !OrdinaryDocumentTree(repository, token) ||
                !await MatchesDocumentBytesAsync(target, bytes, token) ||
                !string.Equals(metadata, await InspectCloneSourceAsync(executable, Path.Combine(repository, ".git"), token), StringComparison.Ordinal) ||
                !await HasDirectPublicationHeadAsync(executable, repository, task.Branch!, oldCommit, token))
                return Block("document_revision_commit_uncertain");

            var committed = await RunAsync(executable, repository, ResultLimit, token, "-c", "user.name=" + PublicationAuthor(task.AssigneeId),
                "-c", "user.email=" + PublicationEmail(task.AssigneeId), "-c", "commit.gpgSign=false", "commit-tree", treeId,
                "-p", oldCommit, "--no-gpg-sign", "-m", RevisionCommitMessage);
            if (!Succeeded(committed) || !TrySingleLine(committed.Output, out var commit) || !IsPublicationCommit(commit, task.BaseCommit) ||
                commit == oldCommit || !await VerifyPublicationIdentityAsync(executable, repository, commit, task.AssigneeId, token) ||
                !await HasDirectPublicationHeadAsync(executable, repository, task.Branch!, oldCommit, token))
                return Block("document_revision_commit_uncertain");
            var moved = await RunAsync(executable, repository, ResultLimit, token, "update-ref", "--no-deref",
                "refs/heads/" + task.Branch, commit, oldCommit);
            if (!Succeeded(moved)) return Block("document_revision_commit_uncertain");

            IReadOnlyList<EngineeringRevisionCommitEvidence>? nextHistory = history is null ? null : [.. history, new(commit, newSha, newContent)];
            verified = await VerifyDocumentWorkspaceAsync(project, task, dataDirectory, bytes, token, review: true,
                publicationCommit: commit, revisionParent: oldCommit, revisionHistory: nextHistory);
            if (verified.Error is not null || !await HasDirectPublicationHeadAsync(executable, repository, task.Branch!, commit, token))
                return Block("document_revision_commit_uncertain");
            return new(true, commit, null);
        }
        catch (OperationCanceledException) { return Block(touched ? "document_revision_commit_uncertain" : ct.IsCancellationRequested ? "cancelled" : "timeout"); }
        catch (Exception error) when (DocumentIoFailure(error)) { return Block(touched ? "document_revision_commit_uncertain" : "document_workspace_unavailable"); }
    }

    internal async Task<EngineeringPublicationGitResult> PushDocumentRevisionAsync(EngineeringProject project,
        EngineeringTaskView task, string dataDirectory, string oldCommit, string newContent, string newSha, string newCommit, CancellationToken ct,
        IReadOnlyList<EngineeringRevisionCommitEvidence>? history = null)
    {
        EngineeringPublicationGitResult Block(string error) => new(false, null, error);
        if (!PublicationProjectAllowed(project)) return Block("document_publication_remote_not_allowed");
        if (!EngineeringDocumentGateway.TryDocumentBytes(newContent, out var bytes, out var hash) || hash != newSha || oldCommit == newCommit ||
            !IsPublicationCommit(oldCommit, task.BaseCommit) || !IsPublicationCommit(newCommit, task.BaseCommit)) return Block("invalid_document_evidence");
        if (history is { Count: < 1 or >= MaxRevisionCommitEvidence }) return Block("document_revision_history_invalid");
        history = history?.ToArray();
        IReadOnlyList<EngineeringRevisionCommitEvidence>? nextHistory = null;
        if (history is not null)
        {
            if (history.Count is < 1 or >= MaxRevisionCommitEvidence || history[^1]?.CommitSha != oldCommit)
                return Block("document_revision_history_invalid");
            nextHistory = [.. history, new(newCommit, newSha, newContent)];
            if (!RevisionHistoryMatches(nextHistory, newCommit, bytes, task.BaseCommit))
                return Block("document_revision_history_invalid");
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(DocumentTimeout);
        var token = timeout.Token;
        var touchedRemote = false;
        try
        {
            var verified = await VerifyDocumentWorkspaceAsync(project, task, dataDirectory, bytes, token, review: true,
                publicationCommit: newCommit, revisionParent: oldCommit, revisionHistory: nextHistory);
            if (verified.Error is not null) return Block(verified.Error);
            var repository = verified.Destination!;
            var executable = ResolveExecutable(project.RepositoryPath);
            if (executable is null || !await HasDirectPublicationHeadAsync(executable, repository, task.Branch!, newCommit, token) ||
                !await VerifyPublicationIdentityAsync(executable, repository, newCommit, task.AssigneeId, token)) return Block("document_publication_head_invalid");
            var ssh = PublicationSystemSshCommand();
            if (ssh is null) return Block("document_publication_system_ssh_unavailable");
            var taskRef = "refs/heads/" + task.Branch;
            var current = await RunCoreAsync(executable, repository, ResultLimit, token, false, ssh, null, PublicationRefsArguments(taskRef));
            if (!Succeeded(current) || !TryPublicationRemoteRefs(current.Output, taskRef, out var main, out var branch))
                return Block("document_publication_remote_unverified");
            if (main != task.BaseCommit) return Block("document_publication_remote_main_changed");
            // Unlike first publication, an absent branch is a conflict: never create a
            // second branch or resurrect a deleted review. The caller reserves one push.
            if (branch != oldCommit) return Block("document_revision_remote_branch_conflict");
            verified = await VerifyDocumentWorkspaceAsync(project, task, dataDirectory, bytes, token, review: true,
                publicationCommit: newCommit, revisionParent: oldCommit, revisionHistory: nextHistory);
            if (verified.Error is not null || !await HasDirectPublicationHeadAsync(executable, repository, task.Branch!, newCommit, token))
                return Block("document_publication_head_invalid");
            touchedRemote = true;
            // Exactly one non-force push of the verified new SHA (direct child of
            // old SHA). No arbitrary refspec, tags, main, new PR or fallback.
            var push = await RunCoreAsync(executable, repository, ResultLimit, token, false, ssh, null, PublicationPushArguments(taskRef, newCommit));
            if (!Succeeded(push)) return Block("document_revision_push_uncertain");
            current = await RunCoreAsync(executable, repository, ResultLimit, token, false, ssh, null, PublicationRefsArguments(taskRef));
            if (!Succeeded(current) || !TryPublicationRemoteRefs(current.Output, taskRef, out main, out branch) ||
                main != task.BaseCommit || branch != newCommit) return Block("document_revision_push_uncertain");
            verified = await VerifyDocumentWorkspaceAsync(project, task, dataDirectory, bytes, token, review: true,
                publicationCommit: newCommit, revisionParent: oldCommit, revisionHistory: nextHistory);
            if (verified.Error is not null || !await HasDirectPublicationHeadAsync(executable, repository, task.Branch!, newCommit, token) ||
                !await VerifyPublicationIdentityAsync(executable, repository, newCommit, task.AssigneeId, token)) return Block("document_revision_push_uncertain");
            return new(true, newCommit, null);
        }
        catch (OperationCanceledException) { return Block(touchedRemote ? "document_revision_push_uncertain" : ct.IsCancellationRequested ? "cancelled" : "timeout"); }
        catch (Exception error) when (DocumentIoFailure(error)) { return Block(touchedRemote ? "document_revision_push_uncertain" : "document_workspace_unavailable"); }
    }
}
