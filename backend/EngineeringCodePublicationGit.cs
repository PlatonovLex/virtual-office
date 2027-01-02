using System.Runtime.CompilerServices;
using System.Text;

[assembly: InternalsVisibleTo("EngineeringCodeGatewayContract")]

namespace VirtualOffice.Api;

public sealed partial class GitRepositoryGateway
{
    private static string CodeCommitMessage(EngineeringTaskView task) =>
        "feat: implement scoped Virtual Office task " + task.TaskId;

    // Compare the entire tree, including unchanged paths and modes. Neither a
    // clean checkout nor a list of filenames proves what bytes Git will publish.
    private static bool ExactCodeTree(string pinned, string candidate, string parent,
        EngineeringCodeBaseline[] baselines, EngineeringCodeChange[] changes)
    {
        if (!EngineeringCodeGateway.ValidChanges(baselines, changes) ||
            !SafeCheckoutTree(pinned) || !SafeCheckoutTree(candidate)) return false;
        var entries = pinned.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var expected = entries.ToHashSet(StringComparer.Ordinal);
        if (expected.Count != entries.Length) return false;
        foreach (var change in changes)
        {
            var before = baselines.Single(b => b.Path == change.Path);
            string Entry(string content) => "100644 blob " + PublicationBlobId(Encoding.UTF8.GetBytes(content), parent) + "\t" + change.Path;
            if (before.Content is not null && !expected.Remove(Entry(before.Content))) return false;
            if (!expected.Add(Entry(change.Content))) return false;
        }
        var actual = candidate.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return actual.Length == expected.Count && expected.SetEquals(actual);
    }

    private async Task<string?> VerifyCodeCommitAsync(string executable, string repository, EngineeringTaskView task,
        string pinnedTree, EngineeringCodeBaseline[] baselines, EngineeringCodeChange[] changes, string commit, CancellationToken token,
        string[]? previousCommits = null)
    {
        if (!IsPublicationCommit(commit, task.BaseCommit) || !IsDocumentAuthor(task.AssigneeId) ||
            Exists(Path.Combine(repository, ".git", "info", "grafts"))) return null;
        var parent = task.BaseCommit!;
        var priorTree = pinnedTree;
        foreach (var prior in previousCommits ?? [])
        {
            var earlier = await ReadCodeCommitTreeAsync(executable, repository, task, prior, parent, token);
            if (earlier is null || earlier == priorTree ||
                !await PublicationHistory.AcceptsAsync(pinnedTree, earlier, changes,
                    oid => ReadSourceBlobAsync(executable, repository, oid, token))) return null;
            priorTree = earlier;
            parent = prior;
        }
        var tree = await ReadCodeCommitTreeAsync(executable, repository, task, commit, parent, token);
        if (tree is null || tree == priorTree || !ExactCodeTree(pinnedTree, tree, task.BaseCommit!, baselines, changes)) return null;
        foreach (var change in changes)
            if (!await VerifyPublicationBlobAsync(executable, repository, Encoding.UTF8.GetBytes(change.Content), task.BaseCommit!, token))
                return null;
        return tree;
    }

    internal Task<EngineeringPublicationGitResult> CommitCodeForPublicationAsync(EngineeringProject project,
        EngineeringTaskView task, string dataDirectory, EngineeringCodeBaseline[] baselines, EngineeringCodeChange[] changes,
        CancellationToken ct) => CommitCodeCoreAsync(project, task, dataDirectory, baselines, changes, ct, null);

    private async Task<EngineeringPublicationGitResult> CommitCodeCoreAsync(EngineeringProject project,
        EngineeringTaskView task, string dataDirectory, EngineeringCodeBaseline[] baselines, EngineeringCodeChange[] changes,
        CancellationToken ct, CodeRevision? revision)
    {
        static EngineeringPublicationGitResult Block(string error) => new(false, null, error);
        if (!PublicationProjectAllowed(project)) return Block("code_publication_remote_not_allowed");
        if (task.TaskStatus != "in_progress" || task.BaseCommit?.Length != 40 ||
            !EngineeringCodeGateway.ValidChanges(baselines, changes)) return Block("code_publication_invalid_evidence");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(DocumentTimeout);
        var token = timeout.Token;
        var touched = false;
        const string uncertain = "code_publication_commit_uncertain";
        try
        {
            var paths = baselines.Select(b => b.Path).ToArray();
            var parent = revision?.History[^1] ?? task.BaseCommit;
            var check = await VerifyCodeWorkspaceAsync(project, task, dataDirectory, paths, baselines,
                revision?.Current ?? changes, token, revision?.History[^1], revision?.History[..^1]);
            if (check.Error is not null) return Block(check.Error);
            var repo = check.Destination!;
            var executable = ResolveExecutable(project.RepositoryPath);
            var gitDir = Path.Combine(repo, ".git");
            if (executable is null || Exists(Path.Combine(gitDir, "info", "grafts"))) return Block("code_git_metadata_invalid");
            var metadata = await InspectCloneSourceAsync(executable, gitDir, token);
            if (metadata is null) return Block("code_git_metadata_invalid");
            var pinned = await RunAsync(executable, repo, TreeOutputLimit, token, "ls-tree", "-r", "-z", "--full-tree", task.BaseCommit);
            if (!Succeeded(pinned) || !SafeCheckoutTree(pinned.Output)) return Block("code_unsafe_tree");
            if (revision is not null)
            {
                if (!await HasDirectPublicationHeadAsync(executable, repo, task.Branch!, parent, token))
                    return Block("code_publication_head_invalid");
                touched = true;
                if (!await ReplaceCodeRevisionAsync(repo, revision, token)) return Block(uncertain);
            }

            // One index transaction for exactly the approved paths. Never use git add
            // or run path-dependent filters on the working tree.
            var index = new StringBuilder();
            foreach (var change in revision?.Replacements ?? changes)
            {
                var bytes = Encoding.UTF8.GetBytes(change.Content);
                var blob = PublicationBlobId(bytes, task.BaseCommit);
                touched = true;
                var stored = await RunCoreAsync(executable, repo, ResultLimit, token, false, null, bytes,
                    ["hash-object", "-w", "--stdin", "--no-filters"]);
                if (!MatchesCommit(stored, blob) || !await VerifyPublicationBlobAsync(executable, repo, bytes, task.BaseCommit, token))
                    return Block(uncertain);
                index.Append("100644 ").Append(blob).Append('\t').Append(change.Path).Append('\0');
            }
            var staged = await RunCoreAsync(executable, repo, ResultLimit, token, false, null, Encoding.UTF8.GetBytes(index.ToString()),
                ["update-index", "-z", "--index-info"]);
            if (!Succeeded(staged)) return Block(uncertain);
            var written = await RunAsync(executable, repo, ResultLimit, token, "write-tree");
            if (!Succeeded(written) || !TrySingleLine(written.Output, out var treeId) || !IsObjectId(treeId) || treeId.Length != 40)
                return Block(uncertain);
            var tree = await RunAsync(executable, repo, TreeOutputLimit, token, "ls-tree", "-r", "-z", "--full-tree", treeId);
            if (!Succeeded(tree) || !ExactCodeTree(pinned.Output, tree.Output, task.BaseCommit, baselines, changes))
                return Block("code_publication_tree_invalid");
            var stagedPaths = tree.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Select(entry => entry[(entry.IndexOf('\t') + 1)..]).ToArray();
            var expected = (revision?.Replacements ?? changes)
                .Select(c => (revision is null && c.BeforeSha256 is null ? "A  " : "M  ") + c.Path).ToHashSet(StringComparer.Ordinal);
            var status = await RunAsync(executable, repo, ResultLimit, token, "status", "--porcelain=v1", "-z",
                "--no-renames", "--ignore-submodules=none", "--untracked-files=all");
            var ignored = await RunAsync(executable, repo, 1, token, "ls-files", "--others", "--ignored", "--exclude-standard", "-z");
            var actual = status.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            if (!Succeeded(status) || !status.Output.EndsWith('\0') || actual.Length != expected.Count || !expected.SetEquals(actual) ||
                !Succeeded(ignored) || ignored.Output.Length != 0 || !OrdinaryDocumentTree(repo, token) ||
                !await MatchesDocumentIndexAsync(executable, repo, tree.Output, stagedPaths, token) ||
                metadata != await InspectCloneSourceAsync(executable, gitDir, token) ||
                !await HasDirectPublicationHeadAsync(executable, repo, task.Branch!, parent, token)) return Block(uncertain);
            foreach (var file in changes)
                if (!await CodeMatches(CodeTargetFile(repo, file.Path), file.Content, token)) return Block(uncertain);

            var committed = await RunAsync(executable, repo, ResultLimit, token,
                "-c", "user.name=" + PublicationAuthor(task.AssigneeId), "-c", "user.email=" + PublicationEmail(task.AssigneeId),
                "-c", "commit.gpgSign=false", "commit-tree", treeId, "-p", parent, "--no-gpg-sign", "-m",
                revision is null ? CodeCommitMessage(task) : CodeRevisionMessage(task));
            if (!Succeeded(committed) || !TrySingleLine(committed.Output, out var commit) ||
                await VerifyCodeCommitAsync(executable, repo, task, pinned.Output, baselines, changes, commit, token, revision?.History) != tree.Output ||
                !await HasDirectPublicationHeadAsync(executable, repo, task.Branch!, parent, token)) return Block(uncertain);
            var moved = await RunAsync(executable, repo, ResultLimit, token, "update-ref", "--no-deref",
                "refs/heads/" + task.Branch, commit, parent);
            if (!Succeeded(moved)) return Block(uncertain);
            check = await VerifyCodeWorkspaceAsync(project, task, dataDirectory, paths, baselines, changes, token, commit, revision?.History);
            if (check.Error is not null || check.Destination != repo ||
                metadata != await InspectCloneSourceAsync(executable, gitDir, token)) return Block(uncertain);
            return new(true, commit, null);
        }
        catch (OperationCanceledException) { return Block(touched ? uncertain : ct.IsCancellationRequested ? "cancelled" : "timeout"); }
        catch (Exception error) when (DocumentIoFailure(error)) { return Block(touched ? uncertain : "code_workspace_unavailable"); }
    }

    internal Task<EngineeringPublicationGitResult> PushCodePublicationAsync(EngineeringProject project,
        EngineeringTaskView task, string dataDirectory, EngineeringCodeBaseline[] baselines, EngineeringCodeChange[] changes,
        string expectedCommit, CancellationToken ct) =>
        PushCodeCoreAsync(project, task, dataDirectory, baselines, changes, expectedCommit, ct, null);

    internal Task<EngineeringPublicationGitResult> VerifyPublishedBranchAsync(EngineeringProject project,
        EngineeringTaskView task, string dataDirectory, EngineeringCodeBaseline[] baselines, EngineeringCodeChange[] changes,
        string expectedCommit, CancellationToken ct) =>
        PushCodeCoreAsync(project, task, dataDirectory, baselines, changes, expectedCommit, ct, null, verifyOnly:true);

    private async Task<EngineeringPublicationGitResult> PushCodeCoreAsync(EngineeringProject project,
        EngineeringTaskView task, string dataDirectory, EngineeringCodeBaseline[] baselines, EngineeringCodeChange[] changes,
        string expectedCommit, CancellationToken ct, string[]? previousCommits, bool verifyOnly=false)
    {
        static EngineeringPublicationGitResult Block(string error) => new(false, null, error);
        if (!PublicationProjectAllowed(project)) return Block("code_publication_remote_not_allowed");
        if (task.TaskStatus != "in_progress" || task.BaseCommit?.Length != 40 ||
            !EngineeringCodeGateway.ValidChanges(baselines, changes) || !IsPublicationCommit(expectedCommit, task.BaseCommit))
            return Block("code_publication_invalid_evidence");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(DocumentTimeout);
        var token = timeout.Token;
        var touched = false;
        const string uncertain = "code_publication_push_uncertain";
        try
        {
            var paths = baselines.Select(b => b.Path).ToArray();
            Task<CodeWorkspaceResult> Inspect() =>
                VerifyCodeWorkspaceAsync(project, task, dataDirectory, paths, baselines, changes, token, expectedCommit, previousCommits);
            var check = await Inspect();
            if (check.Error is not null) return Block(check.Error);
            var repo = check.Destination!;
            var executable = ResolveExecutable(project.RepositoryPath);
            var ssh = PublicationSystemSshCommand();
            if (executable is null || ssh is null) return Block("code_publication_transport_unavailable");
            var taskRef = "refs/heads/" + task.Branch;
            Task<CommandResult> Refs() => RunCoreAsync(executable, repo, ResultLimit, token, false, ssh, null, PublicationRefsArguments(taskRef));
            var refs = await Refs();
            if (!Succeeded(refs) || !TryPublicationRemoteRefs(refs.Output, taskRef, out var main, out var branch))
                return Block("code_publication_remote_unverified");
            if (main != task.BaseCommit) return Block("code_publication_remote_main_changed");
            if (verifyOnly && branch != expectedCommit ||
                (previousCommits is null ? branch is not null && branch != expectedCommit : branch != previousCommits[^1]))
                return Block("code_publication_remote_branch_conflict");
            // Only the first publication may create a ref or reconcile a matching SHA.
            // Revisions require the exact existing parent both before and after local inspection.
            if (!verifyOnly && (branch is null || previousCommits is not null))
            {
                check = await Inspect();
                if (check.Error is not null || check.Destination != repo) return Block("code_publication_head_invalid");
                if (previousCommits is not null)
                {
                    refs = await Refs();
                    if (!Succeeded(refs) || !TryPublicationRemoteRefs(refs.Output, taskRef, out main, out branch) ||
                        main != task.BaseCommit || branch != previousCommits[^1])
                        return Block("code_publication_remote_branch_conflict");
                }
                touched = true;
                var push = await RunCoreAsync(executable, repo, ResultLimit, token, false, ssh, null,
                    PublicationPushArguments(taskRef, expectedCommit));
                if (!Succeeded(push)) return Block(uncertain);
                refs = await Refs();
                if (!Succeeded(refs) || !TryPublicationRemoteRefs(refs.Output, taskRef, out main, out branch) ||
                    main != task.BaseCommit || branch != expectedCommit) return Block(uncertain);
            }
            check = await Inspect();
            if (check.Error is not null || check.Destination != repo) return Block(touched ? uncertain : "code_publication_head_invalid");
            return new(true, expectedCommit, null);
        }
        catch (OperationCanceledException) { return Block(touched ? uncertain : ct.IsCancellationRequested ? "cancelled" : "timeout"); }
        catch (Exception error) when (DocumentIoFailure(error)) { return Block(touched ? uncertain : "code_workspace_unavailable"); }
    }
}
