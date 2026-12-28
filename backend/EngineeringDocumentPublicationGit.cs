using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace VirtualOffice.Api;

public sealed record EngineeringPublicationGitResult(bool Success, string? CommitSha, string? Error);

public sealed partial class GitRepositoryGateway
{
    // Transparent local service identity; not a GitHub login, not a verified user
    // address, and not a claim that the human repository owner authored the file.
    private static string PublicationAuthor(string authorId) => authorId switch
    {
        RuntimeBindings.VictorEmployee => "Victor (Virtual Office)",
        RuntimeBindings.FoxyEmployee => "Foxy (Virtual Office)",
        _ => throw new InvalidOperationException("Unknown publication author.")
    };
    private static string PublicationEmail(string authorId) => authorId switch
    {
        RuntimeBindings.VictorEmployee => "victor@virtual-office.invalid",
        RuntimeBindings.FoxyEmployee => "foxy@virtual-office.invalid",
        _ => throw new InvalidOperationException("Unknown publication author.")
    };
    private const string PublicationMainRef = "refs/heads/main";
    private const string PublicationCommitMessage = "docs: describe GitHub publishing policy";

    private static bool IsPublicationCommit(string? value, string? baseCommit)
        => baseCommit is not null && value is not null && IsObjectId(baseCommit) && IsObjectId(value) && value.Length == baseCommit.Length &&
            value == value.ToLowerInvariant() && value != baseCommit;

    private static bool PublicationProjectAllowed(EngineeringProject project)
        => project.Id == DocumentProjectId && project.BaseBranch == "main" &&
            string.Equals(project.RemoteUrl, DocumentOriginSsh, StringComparison.OrdinalIgnoreCase);

    private static string PublicationBlobId(byte[] bytes, string baseCommit)
    {
        // Git defines a blob's object ID over the header and exact body bytes.
        // No CRLF conversion, clean filters, or path-dependent attributes.
        var header = Encoding.ASCII.GetBytes("blob " + bytes.Length.ToString(CultureInfo.InvariantCulture) + "\0");
        using var hash = IncrementalHash.CreateHash(baseCommit.Length == 64 ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA1);
        hash.AppendData(header);
        hash.AppendData(bytes);
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static bool IsExactPublicationTree(string pinnedTree, string proposedTree, byte[] document, string baseCommit)
    {
        if (!SafeCheckoutTree(pinnedTree) || !SafeCheckoutTree(proposedTree)) return false;
        var expected = pinnedTree.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var pinnedCount = expected.Count;
        if (!expected.Add("100644 blob " + PublicationBlobId(document, baseCommit) + "\t" + EngineeringDocumentGateway.DocumentPath)) return false;
        var actual = proposedTree.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return actual.Length == pinnedCount + 1 && expected.SetEquals(actual);
    }

    private async Task<bool> VerifyPublicationBlobAsync(string executable, string repository, byte[] bytes, string baseCommit, CancellationToken ct)
        => Succeeded(await RunCoreAsync(executable, repository, 0, ct, false, null, null,
            ["cat-file", "blob", PublicationBlobId(bytes, baseCommit)], expectedOutput: bytes));

    private async Task<bool> HasDirectPublicationHeadAsync(string executable, string repository, string branch, string head, CancellationToken ct)
    {
        var taskRef = "refs/heads/" + branch;
        var symbolic = await RunAsync(executable, repository, ResultLimit, ct, "symbolic-ref", "--quiet", "--no-recurse", "HEAD");
        var branchSymbolic = await RunAsync(executable, repository, ResultLimit, ct, "symbolic-ref", "--quiet", "--no-recurse", taskRef);
        var actual = await RunAsync(executable, repository, ResultLimit, ct, "rev-parse", "--verify", "--quiet", "--end-of-options", taskRef + "^{commit}");
        return Succeeded(symbolic) && TrySingleLine(symbolic.Output, out var reference) && reference == taskRef &&
            branchSymbolic.ExitCode == 1 && !branchSymbolic.Truncated && branchSymbolic.Output.Length == 0 && MatchesCommit(actual, head);
    }

    private async Task<bool> VerifyPublicationIdentityAsync(string executable, string repository, string commit, string authorId, CancellationToken ct)
    {
        if (!IsDocumentAuthor(authorId)) return false;
        var identity = await RunAsync(executable, repository, ResultLimit, ct, "show", "--no-patch", "--no-notes",
            "--format=%an%x00%ae%x00%cn%x00%ce", commit);
        return Succeeded(identity) && identity.Output.TrimEnd('\r', '\n') ==
            PublicationAuthor(authorId) + "\0" + PublicationEmail(authorId) + "\0" + PublicationAuthor(authorId) + "\0" + PublicationEmail(authorId);
    }

    internal async Task<EngineeringPublicationGitResult> CommitDocumentForPublicationAsync(EngineeringProject project,
        EngineeringTaskView task, string dataDirectory, string proposalContent, string expectedSha256, CancellationToken ct)
    {
        EngineeringPublicationGitResult Block(string error) => new(false, null, error);
        if (!PublicationProjectAllowed(project)) return Block("document_publication_remote_not_allowed");
        if (!EngineeringDocumentGateway.TryInitialDocumentBytes(proposalContent, out var bytes, out var hash) || hash != expectedSha256)
            return Block("invalid_document_evidence");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(DocumentTimeout);
        var token = timeout.Token;
        var touched = false;
        try
        {
            // Use exactly the already-applied historical snapshot even when local review
            // has not been opted in or the unrelated source worktree/index has advanced.
            var verified = await VerifyDocumentWorkspaceAsync(project, task, dataDirectory, bytes, token, review: true);
            if (verified.Error is not null) return Block(verified.Error);
            var repository = verified.Destination!;
            var executable = ResolveExecutable(project.RepositoryPath);
            if (executable is null || !await HasDirectPublicationHeadAsync(executable, repository, task.Branch!, task.BaseCommit!, token))
                return Block("document_publication_head_invalid");
            var metadata = await InspectCloneSourceAsync(executable, Path.Combine(repository, ".git"), token);
            if (metadata is null) return Block("document_git_metadata_invalid");
            var pinned = await RunAsync(executable, repository, TreeOutputLimit, token, "ls-tree", "-r", "-z", "--full-tree", task.BaseCommit!);
            if (!Succeeded(pinned) || !SafeCheckoutTree(pinned.Output)) return Block("document_unsafe_tree");

            // Native Git object creation from the verified bytes via stdin, then a single
            // index entry. No add -A, filters, shell, global config, or user-supplied path.
            var documentId = PublicationBlobId(bytes, task.BaseCommit!);
            touched = true;
            var blob = await RunCoreAsync(executable, repository, ResultLimit, token, false, null, bytes,
                ["hash-object", "-w", "--stdin", "--no-filters"]);
            if (!MatchesCommit(blob, documentId) || !await VerifyPublicationBlobAsync(executable, repository, bytes, task.BaseCommit!, token))
                return Block("document_publication_commit_uncertain");
            var staged = await RunAsync(executable, repository, ResultLimit, token, "update-index", "--add", "--cacheinfo",
                "100644," + documentId + "," + EngineeringDocumentGateway.DocumentPath);
            if (!Succeeded(staged)) return Block("document_publication_commit_uncertain");
            var writtenTree = await RunAsync(executable, repository, ResultLimit, token, "write-tree");
            if (!Succeeded(writtenTree) || !TrySingleLine(writtenTree.Output, out var treeId) || !IsObjectId(treeId) || treeId.Length != documentId.Length)
                return Block("document_publication_commit_uncertain");
            var tree = await RunAsync(executable, repository, TreeOutputLimit, token, "ls-tree", "-r", "-z", "--full-tree", treeId);
            if (!Succeeded(tree) || !IsExactPublicationTree(pinned.Output, tree.Output, bytes, task.BaseCommit!))
                return Block("document_publication_tree_invalid");

            var paths = tree.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(entry => entry[(entry.IndexOf('\t') + 1)..]).ToArray();
            var status = await RunAsync(executable, repository, ResultLimit, token, "status", "--porcelain=v1", "-z", "--ignore-submodules=none", "--untracked-files=all");
            var ignored = await RunAsync(executable, repository, 1, token, "ls-files", "--others", "--ignored", "--exclude-standard", "-z");
            if (!await MatchesDocumentIndexAsync(executable, repository, tree.Output, paths, token) ||
                !Succeeded(status) || status.Output != "A  " + EngineeringDocumentGateway.DocumentPath + "\0" ||
                !Succeeded(ignored) || ignored.Output.Length != 0 || !OrdinaryDocumentTree(repository, token) ||
                !await MatchesDocumentBytesAsync(DocumentFile(repository), bytes, token) ||
                !string.Equals(metadata, await InspectCloneSourceAsync(executable, Path.Combine(repository, ".git"), token), StringComparison.Ordinal) ||
                !await HasDirectPublicationHeadAsync(executable, repository, task.Branch!, task.BaseCommit!, token))
                return Block("document_publication_commit_uncertain");

            // commit-tree takes the immutable tree and pinned single parent. Updating the
            // reserved branch uses a compare-and-swap old SHA, never a force/reset/rebase.
            var committed = await RunAsync(executable, repository, ResultLimit, token, "-c", "user.name=" + PublicationAuthor(task.AssigneeId),
                "-c", "user.email=" + PublicationEmail(task.AssigneeId), "-c", "commit.gpgSign=false", "commit-tree", treeId,
                "-p", task.BaseCommit!, "--no-gpg-sign", "-m", PublicationCommitMessage);
            if (!Succeeded(committed) || !TrySingleLine(committed.Output, out var commit) || !IsPublicationCommit(commit, task.BaseCommit) ||
                !await VerifyPublicationIdentityAsync(executable, repository, commit, task.AssigneeId, token) ||
                !await HasDirectPublicationHeadAsync(executable, repository, task.Branch!, task.BaseCommit!, token))
                return Block("document_publication_commit_uncertain");
            var moved = await RunAsync(executable, repository, ResultLimit, token, "update-ref", "--no-deref",
                "refs/heads/" + task.Branch, commit, task.BaseCommit!);
            if (!Succeeded(moved)) return Block("document_publication_commit_uncertain");

            verified = await VerifyDocumentWorkspaceAsync(project, task, dataDirectory, bytes, token, review: true, publicationCommit: commit);
            if (verified.Error is not null || !await HasDirectPublicationHeadAsync(executable, repository, task.Branch!, commit, token))
                return Block("document_publication_commit_uncertain");
            return new(true, commit, null);
        }
        catch (OperationCanceledException) { return Block(touched ? "document_publication_commit_uncertain" : ct.IsCancellationRequested ? "cancelled" : "timeout"); }
        catch (Exception error) when (DocumentIoFailure(error)) { return Block(touched ? "document_publication_commit_uncertain" : "document_workspace_unavailable"); }
    }

    // The only network plan in this gateway. The fixed destination is never
    // passed in by CLI payloads, models, repository config, or test environment.
    private static string[] PublicationRefsArguments(string taskRef)
        => ["ls-remote", "--exit-code", "--refs", "--heads", "--", DocumentOriginSsh, PublicationMainRef, taskRef];
    private static string[] PublicationPushArguments(string taskRef, string expectedCommit)
        => ["push", "--porcelain", "--no-follow-tags", "--no-signed", "--recurse-submodules=no", "--", DocumentOriginSsh,
            expectedCommit + ":" + taskRef];

    private static string? PublicationSystemSshCommand()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var ssh = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
        if (!OrdinaryFile(ssh) || ssh.Any(c => char.IsControl(c) || c is '"' or '\'' or '$' or '`' or '!' or '%')) return null;
        return "\"" + ssh.Replace('\\', '/') + "\" -F NUL -o BatchMode=yes -o StrictHostKeyChecking=yes -o UpdateHostKeys=no" +
            " -o ConnectTimeout=10 -o ServerAliveInterval=5 -o ServerAliveCountMax=2 -o ClearAllForwardings=yes -o PermitLocalCommand=no";
    }

    // Every record must be exact (no duplicate/ambiguous/foreign refs). The task
    // ref may be absent, but main must be present and pinned to the original SHA.
    private static bool TryPublicationRemoteRefs(string output, string taskRef, out string? main, out string? branch)
    {
        main = branch = null;
        if (!output.EndsWith('\n')) return false;
        foreach (var raw in output[..^1].Split('\n'))
        {
            var line = raw.EndsWith('\r') ? raw[..^1] : raw;
            var fields = line.Split('\t');
            if (fields.Length != 2 || !IsObjectId(fields[0]) || fields[0] != fields[0].ToLowerInvariant()) return false;
            if (fields[1] == PublicationMainRef && main is null) main = fields[0];
            else if (fields[1] == taskRef && branch is null) branch = fields[0];
            else return false;
        }
        return main is not null && (branch is null || branch.Length == main.Length);
    }

    internal async Task<EngineeringPublicationGitResult> PushDocumentPublicationAsync(EngineeringProject project,
        EngineeringTaskView task, string dataDirectory, string proposalContent, string expectedSha256, string expectedCommit, CancellationToken ct)
    {
        EngineeringPublicationGitResult Block(string error) => new(false, null, error);
        if (!PublicationProjectAllowed(project)) return Block("document_publication_remote_not_allowed");
        if (!EngineeringDocumentGateway.TryInitialDocumentBytes(proposalContent, out var bytes, out var hash) || hash != expectedSha256 ||
            !IsPublicationCommit(expectedCommit, task.BaseCommit)) return Block("invalid_document_evidence");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(DocumentTimeout);
        var token = timeout.Token;
        var touchedRemote = false;
        try
        {
            // Revalidate the committed tree, exact Git blob, single parent, branch,
            // index flags, clean worktree, origin and document hash before any network.
            var verified = await VerifyDocumentWorkspaceAsync(project, task, dataDirectory, bytes, token, review: true, publicationCommit: expectedCommit);
            if (verified.Error is not null) return Block(verified.Error);
            var repository = verified.Destination!;
            var executable = ResolveExecutable(project.RepositoryPath);
            if (executable is null || !await HasDirectPublicationHeadAsync(executable, repository, task.Branch!, expectedCommit, token) ||
                !await VerifyPublicationIdentityAsync(executable, repository, expectedCommit, task.AssigneeId, token))
                return Block("document_publication_head_invalid");
            var ssh = PublicationSystemSshCommand();
            if (ssh is null) return Block("document_publication_system_ssh_unavailable");
            var taskRef = "refs/heads/" + task.Branch;
            var current = await RunCoreAsync(executable, repository, ResultLimit, token, false, ssh, null, PublicationRefsArguments(taskRef));
            if (!Succeeded(current) || !TryPublicationRemoteRefs(current.Output, taskRef, out var main, out var branch))
                return Block("document_publication_remote_unverified");
            if (main != task.BaseCommit) return Block("document_publication_remote_main_changed");
            if (branch is not null && branch != expectedCommit) return Block("document_publication_remote_branch_conflict");

            // On an already matching remote ref, reconcile read-only. Otherwise use
            // the validated immutable commit SHA as the *only* source and the reserved
            // branch as the *only* destination. Never force, push tags, or push main.
            if (branch is null)
            {
                verified = await VerifyDocumentWorkspaceAsync(project, task, dataDirectory, bytes, token, review: true, publicationCommit: expectedCommit);
                if (verified.Error is not null || !await HasDirectPublicationHeadAsync(executable, repository, task.Branch!, expectedCommit, token))
                    return Block("document_publication_head_invalid");
                touchedRemote = true;
                var push = await RunCoreAsync(executable, repository, ResultLimit, token, false, ssh, null, PublicationPushArguments(taskRef, expectedCommit));
                if (!Succeeded(push)) return Block("document_publication_push_uncertain");
                current = await RunCoreAsync(executable, repository, ResultLimit, token, false, ssh, null, PublicationRefsArguments(taskRef));
                if (!Succeeded(current) || !TryPublicationRemoteRefs(current.Output, taskRef, out main, out branch) ||
                    main != task.BaseCommit || branch != expectedCommit) return Block("document_publication_push_uncertain");
            }

            verified = await VerifyDocumentWorkspaceAsync(project, task, dataDirectory, bytes, token, review: true, publicationCommit: expectedCommit);
            if (verified.Error is not null || !await HasDirectPublicationHeadAsync(executable, repository, task.Branch!, expectedCommit, token) ||
                !await VerifyPublicationIdentityAsync(executable, repository, expectedCommit, task.AssigneeId, token))
                return Block(touchedRemote ? "document_publication_push_uncertain" : "document_publication_head_invalid");
            return new(true, expectedCommit, null);
        }
        catch (OperationCanceledException) { return Block(touchedRemote ? "document_publication_push_uncertain" : ct.IsCancellationRequested ? "cancelled" : "timeout"); }
        catch (Exception error) when (DocumentIoFailure(error)) { return Block(touchedRemote ? "document_publication_push_uncertain" : "document_workspace_unavailable"); }
    }
}
