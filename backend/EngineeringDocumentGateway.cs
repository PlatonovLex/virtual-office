using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;

namespace VirtualOffice.Api;

public sealed record EngineeringDocumentWorkspaceCheck(bool Success, string? Context, string? Error);
public sealed record EngineeringDocumentWriteResult(bool Success, string? Sha256, string? Error);

/// <summary>
/// First deliberately narrow engineering capability: Victor can propose one new Markdown
/// policy document, and a separate confirmed operation may apply it to his reserved copy.
/// This is not a general file API, a Git mutation API or an OS sandbox. All input paths,
/// command arguments and context sources are service-selected. Both opt-ins are required.
/// </summary>
public sealed class EngineeringDocumentGateway(IConfiguration configuration, GitRepositoryGateway git, string dataDirectory)
{
    public const string DocumentPath = "docs/github-publishing-policy.md";
    public const int MaxDocumentChars = 10_000;

    public bool Enabled { get; } =
        bool.TryParse(configuration["VirtualOffice:Engineering:AllowWorkspaceCreation"], out var workspace) && workspace &&
        bool.TryParse(configuration["VirtualOffice:Engineering:AllowDocumentEngineering"], out var document) && document;

    public Task<EngineeringDocumentWorkspaceCheck> CheckDocumentAsync(EngineeringProject project, EngineeringTaskView task, CancellationToken ct)
        => Enabled ? git.CheckDocumentWorkspaceAsync(project, task, dataDirectory, ct)
            : Task.FromResult(new EngineeringDocumentWorkspaceCheck(false, null, "document_engineering_disabled"));

    public Task<EngineeringDocumentWriteResult> WriteDocumentAsync(EngineeringProject project, EngineeringTaskView task,
        string content, string expectedSha256, CancellationToken ct)
        => Enabled ? git.WriteDocumentWorkspaceAsync(project, task, dataDirectory, content, expectedSha256, ct)
            : Task.FromResult(new EngineeringDocumentWriteResult(false, null, "document_engineering_disabled"));

    // Hash bytes exactly as the on-disk UTF-8 document would be written. No BOM, no
    // newline normalization. Reject malformed UTF-16, control data and obvious secrets.
    public static bool TryDocumentBytes(string? content, out byte[] bytes, out string? sha256)
    {
        bytes = []; sha256 = null;
        if (string.IsNullOrWhiteSpace(content) || content.Length > MaxDocumentChars ||
            content.Any(c => (char.IsControl(c) && c is not ('\n' or '\r' or '\t')) || c == '\uFFFD') ||
            content.Contains("PRIVATE KEY-----", StringComparison.OrdinalIgnoreCase) ||
            content.Contains("github_pat_", StringComparison.Ordinal) ||
            new[] { "ghp_", "gho_", "ghu_", "ghs_", "ghr_", "sk-proj-", "sk-ant-" }
                .Any(marker => content.Contains(marker, StringComparison.Ordinal))) return false;
        try { bytes = new UTF8Encoding(false, true).GetBytes(content); }
        catch (EncoderFallbackException) { return false; }
        sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return true;
    }
}

public sealed partial class GitRepositoryGateway
{
    private const string DocumentProjectId = "virtual-office";
    private const string DocumentOriginSsh = "git@github.com:PlatonovLex/virtual-office.git";
    private const string DocumentOriginHttps = "https://github.com/PlatonovLex/virtual-office.git";
    private const string DocumentAuthor = "victor";
    private static readonly TimeSpan DocumentTimeout = TimeSpan.FromSeconds(90);

    internal async Task<EngineeringDocumentWorkspaceCheck> CheckDocumentWorkspaceAsync(EngineeringProject project,
        EngineeringTaskView task, string dataDirectory, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(DocumentTimeout);
        try
        {
            var check = await VerifyDocumentWorkspaceAsync(project, task, dataDirectory, null, timeout.Token);
            if (check.Error is not null) return new(false, null, check.Error);
            // No arbitrary files, git config text, credentials, provider/session data or
            // operator home paths are included. Explicitly distinguish facts and unknowns.
            var context = "Approved engineering scope: propose a new UTF-8 Markdown file at " + EngineeringDocumentGateway.DocumentPath +
                ". The registered Virtual Office repository is GitHub.com PlatonovLex/virtual-office, base branch main. " +
                "Local source main and Victor's reserved task branch were verified clean and pinned to commit " + task.BaseCommit + ". " +
                "Target document does not exist. MVP uses separate local Git working copies without Docker. " +
                "Document recommended GitHub rulesets/branch protection, pull requests, no direct/force push to main, " +
                "review invalidation after changes, and what an authorized operator must check before enabling publication. " +
                "No network or GitHub repository settings were checked by this gateway: do not claim current rules, memberships, " +
                "approval permissions, authenticated remote write access, executed commands or an applied change. " +
                "No settings changes, commits, pushes, tools, source reads or additional paths are authorized by this step.";
            return new(true, context, null);
        }
        catch (OperationCanceledException) { return new(false, null, ct.IsCancellationRequested ? "cancelled" : "timeout"); }
        catch (Exception error) when (DocumentIoFailure(error)) { return new(false, null, "document_workspace_unavailable"); }
    }

    internal async Task<EngineeringDocumentWriteResult> WriteDocumentWorkspaceAsync(EngineeringProject project,
        EngineeringTaskView task, string dataDirectory, string content, string expectedSha256, CancellationToken ct)
    {
        if (!EngineeringDocumentGateway.TryDocumentBytes(content, out var bytes, out var sha256) ||
            !string.Equals(sha256, expectedSha256, StringComparison.Ordinal)) return new(false, null, "invalid_document_evidence");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(DocumentTimeout);
        var token = timeout.Token;
        var touched = false;
        try
        {
            var check = await VerifyDocumentWorkspaceAsync(project, task, dataDirectory, null, token);
            if (check.Error is not null) return new(false, null, check.Error);

            var target = DocumentFile(check.Destination!);
            var docs = Path.GetDirectoryName(target)!;
            // Create a new ordinary sibling in the validated directory; no replace,
            // no fallback to direct partial writes. Atomic same-directory no-overwrite
            // move publishes only complete, flushed bytes. On uncertain failure retain
            // any partial file/temp for inspection; never remove/overwrite it or retry.
            var temporary = Path.Combine(docs, ".vo-document-" + Guid.NewGuid().ToString("N") + ".tmp");
            token.ThrowIfCancellationRequested();
            if (!OrdinaryDirectory(docs) || Exists(target) || Exists(temporary)) return new(false, null, "document_target_conflict");
            // A create attempt itself may have side effects even if opening the
            // stream throws. Conservatively classify the outcome as uncertain.
            touched = true;
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       4096, FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes.AsMemory(), token);
                stream.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            if (!OrdinaryDirectory(docs) || !OrdinaryFile(temporary) || Exists(target) ||
                !await MatchesDocumentBytesAsync(temporary, bytes, token)) return new(false, null, "document_write_uncertain");
            File.Move(temporary, target, overwrite: false);
            // Revalidate source, whole task workspace, index, exact untracked status,
            // target path and bytes. A file existing on disk is not proof of success.
            check = await VerifyDocumentWorkspaceAsync(project, task, dataDirectory, bytes, token);
            if (check.Error is not null) return new(false, null, "document_write_uncertain");
            return new(true, sha256, null);
        }
        catch (OperationCanceledException) { return new(false, null, touched ? "document_write_uncertain" : ct.IsCancellationRequested ? "cancelled" : "timeout"); }
        catch (Exception error) when (DocumentIoFailure(error)) { return new(false, null, touched ? "document_write_uncertain" : "document_workspace_unavailable"); }
    }

    private sealed record DocumentWorkspaceResult(string? Destination, string? Error);

    // expectedBytes null => clean worktree + absent target. Non-null => only exact
    // untracked target bytes. No path, refs or arguments are supplied by model/HTTP.
    private async Task<DocumentWorkspaceResult> VerifyDocumentWorkspaceAsync(EngineeringProject project,
        EngineeringTaskView task, string dataDirectory, byte[]? expectedBytes, CancellationToken token)
    {
        DocumentWorkspaceResult Block(string code) => new(null, code);
        token.ThrowIfCancellationRequested();
        if (!string.Equals(project.Id, DocumentProjectId, StringComparison.Ordinal) ||
            !string.Equals(task.ProjectId, project.Id, StringComparison.Ordinal) || project.BaseBranch != "main" ||
            !EngineeringProjectRegistry.TryNormalizeRemote(project.RemoteUrl, out var remote) ||
            !(string.Equals(remote, DocumentOriginSsh, StringComparison.OrdinalIgnoreCase) ||
              string.Equals(remote, DocumentOriginHttps, StringComparison.OrdinalIgnoreCase)) ||
            task.AssigneeId != DocumentAuthor || task.WorkspaceAssigneeId != DocumentAuthor ||
            task.WorkspaceState != "ready" || task.TaskStatus is not ("backlog" or "in_progress") ||
            !IsReservedId(task.TaskId) || !IsReservedId(task.WorkspaceId) || task.Branch != "vo/task-" + task.TaskId ||
            task.BaseCommit is null || !IsObjectId(task.BaseCommit) || task.BaseCommit != task.BaseCommit.ToLowerInvariant() ||
            task.Error is not null) return Block("document_workspace_identity");
        if (!SafeAbsoluteDirectoryPath(dataDirectory) || !SafeAbsoluteDirectoryPath(project.RepositoryPath))
            return Block("document_workspace_path");
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.RepositoryPath));
        var data = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
        var root = Path.Combine(data, "engineering-workspaces");
        var destination = Path.Combine(root, task.WorkspaceId!);
        var sourceGit = Path.Combine(source, ".git");
        var taskGit = Path.Combine(destination, ".git");
        // The only permitted overlap is the pre-existing ignored workspace root
        // nested under the source. Neither source .git nor sibling data is touched.
        if (!OrdinaryDirectory(source) || !OrdinaryDirectory(data) || !OrdinaryDirectory(root) || !OrdinaryDirectory(destination) ||
            !OrdinaryDirectory(sourceGit) || !OrdinaryDirectory(taskGit) || IsInside(data, sourceGit) ||
            IsInside(root, sourceGit) || IsInside(source, root) || !SamePath(Path.GetDirectoryName(destination)!, root) ||
            !SamePath(Path.GetDirectoryName(root)!, data)) return Block("document_workspace_path");

        var executable = ResolveExecutable(source);
        if (executable is null || IsInside(executable, root)) return Block("git_unavailable");
        var sourceConfig = await InspectCloneSourceAsync(executable, sourceGit, token);
        var taskConfig = await InspectCloneSourceAsync(executable, taskGit, token);
        if (sourceConfig is null || taskConfig is null) return Block("document_git_metadata_invalid");
        if (IsInside(root, source))
        {
            var relative = Path.GetRelativePath(source, root).Replace('\\', '/') + "/";
            var ignored = await RunAsync(executable, source, ResultLimit, token, "check-ignore", "--quiet", "--", relative);
            var tracked = await RunAsync(executable, source, 1, token, "ls-files", "-z", "--", relative);
            if (!Succeeded(ignored) || !Succeeded(tracked) || tracked.Output.Length != 0) return Block("document_workspace_path");
        }

        var sourceState = await PreflightAsync(project, token);
        if (sourceState.State != "ready" || sourceState.IsClean != true || sourceState.RepositoryRootMatches != true ||
            sourceState.RemoteMatches != true || sourceState.Branch != project.BaseBranch || sourceState.Head != task.BaseCommit)
            return Block("document_source_not_clean_or_pinned");
        var baseRef = "refs/heads/" + project.BaseBranch;
        var sourceBase = await RunAsync(executable, source, ResultLimit, token, "rev-parse", "--verify", "--quiet", "--end-of-options", baseRef + "^{commit}");
        var clonedBase = await RunAsync(executable, destination, ResultLimit, token, "rev-parse", "--verify", "--quiet", "--end-of-options", baseRef + "^{commit}");
        if (!MatchesCommit(sourceBase, task.BaseCommit) || !MatchesCommit(clonedBase, task.BaseCommit))
            return Block("document_source_not_clean_or_pinned");

        var tree = await RunAsync(executable, source, TreeOutputLimit, token, "ls-tree", "-r", "-z", "--full-tree", task.BaseCommit);
        if (!Succeeded(tree) || !SafeCheckoutTree(tree.Output)) return Block("document_unsafe_tree");
        var paths = tree.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(entry => entry[(entry.IndexOf('\t') + 1)..]).ToArray();
        // Target must be absent from the pinned source tree (even case-colliding).
        // Ensure every tracked path resolves to an ordinary file in both copies;
        // symlink/device paths are refused even if Git would report a clean checkout.
        if (paths.Any(p => p.Equals(EngineeringDocumentGateway.DocumentPath, StringComparison.OrdinalIgnoreCase) ||
            !OrdinaryFile(Path.Combine(source, p.Replace('/', Path.DirectorySeparatorChar))) ||
            !OrdinaryFile(Path.Combine(destination, p.Replace('/', Path.DirectorySeparatorChar)))))
            return Block("document_unsafe_tree");
        if (!await MatchesDocumentIndexAsync(executable, source, tree.Output, paths, token) ||
            !await MatchesDocumentIndexAsync(executable, destination, tree.Output, paths, token))
            return Block("document_index_changed");

        var state = await PreflightAsync(project with { RepositoryPath = destination, BaseBranch = task.Branch }, token);
        if (state.State != "ready" || state.RepositoryRootMatches != true || state.RemoteMatches != true ||
            state.Branch != task.Branch || state.Head != task.BaseCommit || state.IsClean != (expectedBytes is null))
            return Block("document_workspace_not_clean_or_pinned");
        var status = await RunAsync(executable, destination, ResultLimit, token, "status", "--porcelain=v1", "-z", "--ignore-submodules=none", "--untracked-files=all");
        var expectedStatus = expectedBytes is null ? "" : "?? " + EngineeringDocumentGateway.DocumentPath + "\0";
        if (!Succeeded(status) || status.Output != expectedStatus) return Block("document_workspace_dirty");
        var ignoredFiles = await RunAsync(executable, destination, 1, token, "ls-files", "--others", "--ignored", "--exclude-standard", "-z");
        if (!Succeeded(ignoredFiles) || ignoredFiles.Output.Length != 0) return Block("document_workspace_dirty");

        var target = DocumentFile(destination);
        if (!OrdinaryDirectory(Path.GetDirectoryName(target)!) ||
            (expectedBytes is null ? Exists(target) : !await MatchesDocumentBytesAsync(target, expectedBytes, token)))
            return Block("document_target_conflict");
        // Also cover ignored or empty directories, reparse points and device entries
        // not visible in status. No generated/test files are expected in this slice.
        if (!OrdinaryDocumentTree(destination, token)) return Block("document_unsafe_tree");

        if (!string.Equals(sourceConfig, await InspectCloneSourceAsync(executable, sourceGit, token), StringComparison.Ordinal) ||
            !string.Equals(taskConfig, await InspectCloneSourceAsync(executable, taskGit, token), StringComparison.Ordinal))
            return Block("document_git_metadata_changed");
        return new(destination, null);
    }

    private async Task<bool> MatchesDocumentIndexAsync(string executable, string repository, string tree, string[] paths, CancellationToken ct)
    {
        // Verify exact pinned entries plus the tracked-file flags that otherwise hide
        // dirty changes (assume-unchanged or skip-worktree). No index refresh or writes.
        var expected = string.Concat(tree.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(entry =>
        {
            var tab = entry.IndexOf('\t');
            var header = entry[..tab].Split(' ');
            return header[0] + " " + header[2] + " 0\t" + entry[(tab + 1)..] + "\0";
        }));
        var staged = await RunAsync(executable, repository, TreeOutputLimit, ct, "ls-files", "--stage", "-z");
        var flags = await RunAsync(executable, repository, TreeOutputLimit, ct, "ls-files", "-v", "-z");
        return Succeeded(staged) && Succeeded(flags) && staged.Output == expected &&
            flags.Output == string.Concat(paths.Select(path => "H " + path + "\0"));
    }

    private static string DocumentFile(string repository)
        => Path.Combine(repository, "docs", "github-publishing-policy.md");

    private static async Task<bool> MatchesDocumentBytesAsync(string path, byte[] expected, CancellationToken ct)
    {
        if (!OrdinaryFile(path)) return false;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length != expected.Length) return false;
        var bytes = new byte[expected.Length];
        await stream.ReadExactlyAsync(bytes.AsMemory(), ct);
        return stream.ReadByte() == -1 && CryptographicOperations.FixedTimeEquals(bytes, expected);
    }

    private static bool OrdinaryDocumentTree(string repository, CancellationToken ct)
    {
        var stack = new Stack<string>();
        stack.Push(repository);
        var count = 0;
        while (stack.TryPop(out var directory))
        {
            ct.ThrowIfCancellationRequested();
            if (!OrdinaryDirectory(directory)) return false;
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                if (++count > MetadataEntryLimit) return false;
                var attributes = File.GetAttributes(entry);
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) return false;
                if ((attributes & FileAttributes.Directory) != 0 && !SamePath(entry, Path.Combine(repository, ".git")))
                    stack.Push(entry);
            }
        }
        return true;
    }

    private static bool DocumentIoFailure(Exception error) => error is IOException or UnauthorizedAccessException or Win32Exception or
        InvalidOperationException or ArgumentException or NotSupportedException or System.Security.SecurityException;
}
