using System.Text;

namespace VirtualOffice.Api;

public sealed partial class GitRepositoryGateway
{
    // A revision replaces existing files in the published task branch only. All
    // cumulative hashes and trees remain relative to the original pinned main.
    private sealed record CodeRevision(EngineeringCodeChange[] Current, string[] History,
        EngineeringCodeChange[] Replacements);

    private static bool ValidRevisionHistory(EngineeringTaskView task, string[]? history) =>
        history is { Length: >= 1 and <= 3 } && task.BaseCommit?.Length == 40 &&
        history.All(commit => IsPublicationCommit(commit, task.BaseCommit)) &&
        history.Distinct(StringComparer.Ordinal).Count() == history.Length;

    private static bool RevisionMatchesTask(EngineeringTaskView task, EngineeringCodeView code) =>
        task.TaskStatus == "in_progress" && task.TaskId == code.TaskId && task.WorkspaceId == code.WorkspaceId &&
        task.AssigneeId == code.AuthorId && task.WorkspaceAssigneeId == code.AuthorId &&
        (code.AuthorId, code.ReviewerId) is (RuntimeBindings.FoxyEmployee, RuntimeBindings.VictorEmployee) or
            (RuntimeBindings.VictorEmployee, RuntimeBindings.FoxyEmployee) &&
        code.Status == "applied" && code.Error is null && code.Changes is not null &&
        EngineeringCodeGateway.ValidChanges(code.Baselines, code.Changes) &&
        OfficeStore.CodeHash(code.Baselines, code.Changes) == code.ProposalSha256;

    private static Task<EngineeringPublicationGitResult> InvalidCodeRevision() =>
        Task.FromResult(new EngineeringPublicationGitResult(false, null, "code_revision_invalid_evidence"));

    internal Task<EngineeringPublicationGitResult> ReviseCodeAsync(EngineeringProject project, EngineeringTaskView task,
        string dataDirectory, EngineeringCodeView current, EngineeringCodeView next, string[] previousCommits, CancellationToken ct)
    {
        if (!ValidRevisionHistory(task, previousCommits) || !RevisionMatchesTask(task, current) ||
            !RevisionMatchesTask(task, next) || next.Publication is not null ||
            current.Publication is not { Status: "published", Error: null } published ||
            published.CommitSha != previousCommits[^1] || !current.Baselines.SequenceEqual(next.Baselines) ||
            current.Changes!.Length != next.Changes!.Length) return InvalidCodeRevision();
        var before = current.Changes.ToDictionary(file => file.Path, StringComparer.Ordinal);
        if (next.Changes.Any(file => !before.ContainsKey(file.Path))) return InvalidCodeRevision();
        var replacements = next.Changes.Where(file => file != before[file.Path]).ToArray();
        if (replacements.Length == 0 || replacements.Any(file =>
            file.Content.Replace("\r\n", "\n") == before[file.Path].Content.Replace("\r\n", "\n")))
            return InvalidCodeRevision();
        return CommitCodeCoreAsync(project, task, dataDirectory, next.Baselines.ToArray(), next.Changes.ToArray(), ct,
            new CodeRevision(current.Changes.ToArray(), previousCommits.ToArray(), replacements));
    }

    internal Task<EngineeringPublicationGitResult> PushCodeRevisionAsync(EngineeringProject project, EngineeringTaskView task,
        string dataDirectory, EngineeringCodeView next, string[] previousCommits, string commit, CancellationToken ct)
    {
        if (!ValidRevisionHistory(task, previousCommits) || !RevisionMatchesTask(task, next) ||
            next.Publication is not null || !IsPublicationCommit(commit, task.BaseCommit) ||
            previousCommits.Contains(commit, StringComparer.Ordinal)) return InvalidCodeRevision();
        return PushCodeCoreAsync(project, task, dataDirectory, next.Baselines.ToArray(), next.Changes!.ToArray(),
            commit, ct, previousCommits.ToArray());
    }

    private static string CodeRevisionMessage(EngineeringTaskView task) =>
        "fix: address peer review for Virtual Office task " + task.TaskId;

    // Each historical commit must have precisely the initial changed path set.
    // The SHA list comes from durable review evidence and is never read from HEAD.
    private static bool PriorCodeTree(string pinnedTree, string tree, EngineeringCodeChange[] changes)
    {
        var expected = changes.Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
        var pinned = pinnedTree.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in tree.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = entry[(entry.IndexOf('\t') + 1)..];
            if (expected.Remove(name))
            {
                if (!entry.StartsWith("100644 blob ", StringComparison.Ordinal) || pinned.Contains(entry)) return false;
            }
            else if (!pinned.Remove(entry)) return false;
        }
        var replaced = changes.Where(c => c.BeforeSha256 is not null).Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
        return expected.Count == 0 && replaced.SetEquals(pinned.Select(e => e[(e.IndexOf('\t') + 1)..]));
    }

    private async Task<string?> ReadCodeCommitTreeAsync(string executable, string repo, EngineeringTaskView task,
        string commit, string parent, CancellationToken token)
    {
        var ancestry = await RunAsync(executable, repo, ResultLimit, token, "rev-list", "--parents", "-n", "1", commit);
        if (!Succeeded(ancestry) || !TrySingleLine(ancestry.Output, out var relation) || relation != commit + " " + parent ||
            !await VerifyPublicationIdentityAsync(executable, repo, commit, task.AssigneeId, token)) return null;
        var message = await RunAsync(executable, repo, ResultLimit, token,
            "show", "--no-patch", "--no-notes", "--format=format:%B", commit);
        var expected = parent == task.BaseCommit ? CodeCommitMessage(task) : CodeRevisionMessage(task);
        if (!Succeeded(message) || message.Output != expected + "\n") return null;
        var tree = await RunAsync(executable, repo, TreeOutputLimit, token, "ls-tree", "-r", "-z", "--full-tree", commit);
        return Succeeded(tree) && SafeCheckoutTree(tree.Output) ? tree.Output : null;
    }

    private static async Task<bool> ReplaceCodeRevisionAsync(string repo, CodeRevision revision, CancellationToken token)
    {
        foreach (var file in revision.Replacements)
        {
            token.ThrowIfCancellationRequested();
            var target = CodeTargetFile(repo, file.Path);
            var before = revision.Current.Single(c => c.Path == file.Path);
            var parent = Path.GetDirectoryName(target)!;
            var temporary = Path.Combine(parent, ".vo-code-" + Guid.NewGuid().ToString("N") + ".tmp");
            if (!ExactCodePath(repo, file.Path, true) || !await CodeMatches(target, before.Content, token) ||
                !OrdinaryDirectory(parent) || Exists(temporary)) return false;
            var bytes = Encoding.UTF8.GetBytes(file.Content);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes.AsMemory(), token);
                stream.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            if (!ExactCodePath(repo, file.Path, true) || !await CodeMatches(target, before.Content, token) ||
                !OrdinaryFile(temporary) || !await MatchesDocumentBytesAsync(temporary, bytes, token)) return false;
            File.Move(temporary, target, overwrite: true);
        }
        return true;
    }
}
