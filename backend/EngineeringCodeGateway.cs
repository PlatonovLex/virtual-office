using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VirtualOffice.Api;

public sealed record EngineeringCodeBaseline(string Path, string? BeforeSha256, string? Content);
public sealed record EngineeringCodeChange(string Path, string? BeforeSha256, string Content, string Sha256);
public sealed record EngineeringCodeCheck(bool Success, EngineeringCodeBaseline[]? Files, string? Error);
public sealed record EngineeringCodeApplyResult(bool Success, string? Error);

/// <summary>
/// Bounded, owner-approved source proposal/application. Paths are validated before any
/// filesystem access; the registered project and pinned task copy remain the authority.
/// Apply does not stage changes. Publication and revisions use a separate opt-in and
/// pinned task commits. No deletion, directory creation, build/test execution or provider tools.
/// Multiple atomic file replacements are not an atomic transaction: uncertain or partial
/// application must be quarantined by the caller, never automatically retried.
/// </summary>
public sealed class EngineeringCodeGateway(IConfiguration configuration, GitRepositoryGateway git, string dataDirectory)
{
    public const int MaxFiles = 4;
    public const int MaxTotalChars = 12_000;
    public const int MaxProposalChars = 80_000; // Bounds even fully escaped replacement text.
    public const int MaxPathChars = 240;

    public bool Enabled { get; } =
        bool.TryParse(configuration["VirtualOffice:Engineering:AllowWorkspaceCreation"], out var workspace) && workspace &&
        bool.TryParse(configuration["VirtualOffice:Engineering:AllowDocumentEngineering"], out var document) && document &&
        bool.TryParse(configuration["VirtualOffice:Engineering:AllowScopedCodeEngineering"], out var code) && code;

    public Task<EngineeringCodeCheck> CheckAsync(EngineeringProject project, EngineeringTaskView task, string[] paths, CancellationToken ct)
        => Enabled ? git.CheckCodeWorkspaceAsync(project, task, dataDirectory, paths, ct)
            : Task.FromResult(new EngineeringCodeCheck(false, null, "code_engineering_disabled"));

    public Task<EngineeringCodeApplyResult> ApplyAsync(EngineeringProject project, EngineeringTaskView task,
        EngineeringCodeBaseline[] baselines, EngineeringCodeChange[] changes, CancellationToken ct)
        => Enabled ? git.ApplyCodeWorkspaceAsync(project, task, dataDirectory, baselines, changes, ct)
            : Task.FromResult(new EngineeringCodeApplyResult(false, "code_engineering_disabled"));

    public bool PublicationEnabled => Enabled && publicationOptIn;
    private readonly bool publicationOptIn =
        bool.TryParse(configuration["VirtualOffice:Engineering:AllowScopedCodePublication"], out var publish) && publish;

    internal Task<EngineeringCodeCheck> RecheckAsync(EngineeringProject project, EngineeringTaskView task,
        EngineeringCodeBaseline[] files, CancellationToken ct) =>
        Enabled ? git.CheckCodeWorkspaceAsync(project, task, dataDirectory, files.Select(x => x.Path).ToArray(), ct, files)
                : Task.FromResult(new EngineeringCodeCheck(false, null, "code_engineering_disabled"));

    internal Task<EngineeringPublicationGitResult> CommitAsync(EngineeringProject project, EngineeringTaskView task,
        EngineeringCodeView code, CancellationToken ct) => PublicationEnabled && code.Changes is not null
        ? git.CommitCodeForPublicationAsync(project, task, dataDirectory, code.Baselines, code.Changes, ct)
        : Task.FromResult(new EngineeringPublicationGitResult(false, null, "code_publication_disabled"));

    internal Task<EngineeringPublicationGitResult> PushAsync(EngineeringProject project, EngineeringTaskView task,
        EngineeringCodeView code, string commit, CancellationToken ct) => PublicationEnabled && code.Changes is not null
        ? git.PushCodePublicationAsync(project, task, dataDirectory, code.Baselines, code.Changes, commit, ct)
        : Task.FromResult(new EngineeringPublicationGitResult(false, null, "code_publication_disabled"));

    internal Task<EngineeringPublicationGitResult> VerifyBranchAsync(EngineeringProject project, EngineeringTaskView task,
        EngineeringCodeView code, string commit, CancellationToken ct) => PublicationEnabled && code.Changes is not null
        ? git.VerifyPublishedBranchAsync(project, task, dataDirectory, code.Baselines, code.Changes, commit, ct)
        : Task.FromResult(new EngineeringPublicationGitResult(false, null, "code_publication_disabled"));

    internal Task<EngineeringPublicationGitResult> ReviseAsync(EngineeringProject project, EngineeringTaskView task,
        EngineeringCodeView current, EngineeringCodeView next, string[] previousCommits, CancellationToken ct) =>
        PublicationEnabled ? git.ReviseCodeAsync(project, task, dataDirectory, current, next, previousCommits, ct)
            : Task.FromResult(new EngineeringPublicationGitResult(false, null, "code_publication_disabled"));

    internal Task<EngineeringPublicationGitResult> PushRevisionAsync(EngineeringProject project, EngineeringTaskView task,
        EngineeringCodeView next, string[] previousCommits, string commit, CancellationToken ct) =>
        PublicationEnabled ? git.PushCodeRevisionAsync(project, task, dataDirectory, next, previousCommits, commit, ct)
            : Task.FromResult(new EngineeringPublicationGitResult(false, null, "code_publication_disabled"));

    // Reject ambiguous paths on *all* platforms (including Windows reserved names,
    // pathspec magic, trailing dot, ADS, short names, and case-colliding segments).
    private static readonly HashSet<string> BlockedSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "data", "bin", "obj", "dist", "build", "artifacts", "node_modules", "vendor", "packages", "coverage",
        "runtime", "runtimes", "sessions", "session", "home", "homes", "cache", "temp", "tmp", "logs", "private",
        "credentials", "credential", "secrets", "secret", "keys", "key", "tokens", "token", "config", "configuration",
        "scripts", "auth", "password", "certificates", "env", "environment", "con", "prn", "aux", "nul",
        "appdata", "usersecrets", "backups", "backup", "downloads", "resources", "generated"
    };
    private static readonly HashSet<string> BlockedFilenameWords = new(StringComparer.OrdinalIgnoreCase)
        { "config", "configuration", "credential", "credentials", "secrets", "secret", "password", "passwords", "token", "tokens", "privatekey", "apikey", "auth", "env", "environment" };
    private static readonly HashSet<string> SourceExtensions = new(StringComparer.Ordinal)
        { ".cs", ".js", ".mjs", ".css", ".html", ".py" };

    public static bool ValidPaths(string[]? paths)
    {
        if (paths is not { Length: > 0 and <= MaxFiles }) return false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Prefix spelling must also agree across new absent paths.
        var prefixes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (path is not { Length: > 0 and <= MaxPathChars } || !seen.Add(path)) return false;
            var parts = path.Split('/');
            if (parts.Length < 2 || parts[0] is not ("backend" or "frontend" or "tests") ||
                !SourceExtensions.Contains(System.IO.Path.GetExtension(parts[^1]))) return false;
            var prefix = "";
            foreach (var part in parts)
            {
                if (part is not { Length: > 0 and <= 100 } || !char.IsAsciiLetterOrDigit(part[0]) || part.EndsWith('.') ||
                    !part.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') || part.Contains("..", StringComparison.Ordinal)) return false;
                var stem = part.Split('.')[0];
                if (BlockedSegments.Contains(stem) || SensitiveCodeName(stem) || stem.Length == 4 &&
                    (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
                    char.IsAsciiDigit(stem[3])) return false;
                prefix = prefix.Length == 0 ? part : prefix + "/" + part;
                if (prefixes.TryGetValue(prefix, out var known) && known != prefix) return false;
                prefixes[prefix] = prefix;
            }
            var file = System.IO.Path.GetFileNameWithoutExtension(parts[^1]);
            if (file.Split('.', '-', '_').Any(word => BlockedFilenameWords.Contains(word)) || SensitiveCodeName(file)) return false;
        }
        return !paths.Any(path => paths.Any(other => other.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase)));
    }

    private static bool SensitiveCodeName(string name) => new[] { "appsettings", "privatekey", "apikey", "credential", "secret", "password" }
        .Any(marker => name.Contains(marker, StringComparison.OrdinalIgnoreCase));

    internal static bool ContainsRestrictedMarker(string content) =>
        content.Contains("PRIVATE KEY-----", StringComparison.OrdinalIgnoreCase) ||
        new[] { "github_pat_", "ghp_", "gho_", "ghu_", "ghs_", "ghr_", "sk-proj-", "sk-ant-", "AKIA", "ASIA" }
            .Any(marker => content.Contains(marker, StringComparison.Ordinal));

    public static bool TryCodeBytes(string? content, out byte[] bytes, out string? sha256)
    {
        bytes = []; sha256 = null;
        if (content is null || content.Length > MaxTotalChars ||
            content.Any(c => (char.IsControl(c) && c is not ('\n' or '\r' or '\t')) || c is '\uFFFD' or '\uFEFF') ||
            ContainsRestrictedMarker(content)) return false;
        try { bytes = new UTF8Encoding(false, true).GetBytes(content); }
        catch (EncoderFallbackException) { return false; }
        sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return true;
    }

    public static bool ValidBaselines(EngineeringCodeBaseline[]? baselines)
    {
        if (baselines is not { Length: > 0 and <= MaxFiles } || baselines.Any(file => file is null) ||
            !ValidPaths(baselines.Select(file => file.Path).ToArray())) return false;
        int chars = 0;
        foreach (var file in baselines)
        {
            if (file.Content is null) { if (file.BeforeSha256 is not null) return false; continue; }
            if (!TryCodeBytes(file.Content, out _, out var hash) || hash != file.BeforeSha256) return false;
            chars += file.Content.Length;
        }
        return chars <= MaxTotalChars;
    }

    public static bool ValidChanges(EngineeringCodeBaseline[]? baselines, EngineeringCodeChange[]? changes)
    {
        if (!ValidBaselines(baselines) || changes is not { Length: > 0 and <= MaxFiles } || changes.Any(change => change is null) ||
            !ValidPaths(changes.Select(change => change.Path).ToArray())) return false;
        var byPath = baselines!.ToDictionary(file => file.Path, StringComparer.Ordinal);
        int chars = 0;
        foreach (var change in changes)
        {
            if (!byPath.TryGetValue(change.Path, out var baseline) || change.BeforeSha256 != baseline.BeforeSha256 ||
                string.IsNullOrWhiteSpace(change.Content) || !TryCodeBytes(change.Content, out _, out var hash) || hash != change.Sha256 ||
                hash == baseline.BeforeSha256 ||
                baseline.Content is not null && baseline.Content.Replace("\r\n", "\n") == change.Content.Replace("\r\n", "\n")) return false;
            chars += change.Content.Length;
        }
        return chars <= MaxTotalChars;
    }

    public static bool TryParseProposal(string? output, EngineeringCodeBaseline[]? baselines, out EngineeringCodeChange[]? changes)
    {
        changes = null;
        if (!ValidBaselines(baselines) || output is not { Length: > 0 and <= MaxProposalChars }) return false;
        try
        {
            using var doc = JsonDocument.Parse(output, new JsonDocumentOptions { MaxDepth = 4 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            var fields = root.EnumerateObject().ToArray();
            if (fields.Length != 1 || !fields[0].NameEquals("changes") || fields[0].Value.ValueKind != JsonValueKind.Array ||
                fields[0].Value.GetArrayLength() is < 1 or > MaxFiles) return false;
            var byPath = baselines!.ToDictionary(file => file.Path, StringComparer.Ordinal);
            var parsed = new List<EngineeringCodeChange>();
            foreach (var item in fields[0].Value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) return false;
                var properties = item.EnumerateObject().ToArray();
                if (properties.Length != 2 || properties.Count(p => p.NameEquals("path")) != 1 ||
                    properties.Count(p => p.NameEquals("content")) != 1 || properties.Any(p => p.Value.ValueKind != JsonValueKind.String)) return false;
                var path = item.GetProperty("path").GetString();
                var content = item.GetProperty("content").GetString();
                if (path is null || !byPath.TryGetValue(path, out var baseline) || !TryCodeBytes(content, out _, out var hash)) return false;
                parsed.Add(new EngineeringCodeChange(path, baseline.BeforeSha256, content!, hash!));
            }
            if (!ValidChanges(baselines, parsed.ToArray()) || parsed.Any(file => !PublicationContent.Allows(file.Content)))
                return false;
            changes = parsed.ToArray();
            return true;
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException) { return false; }
    }
}

public sealed partial class GitRepositoryGateway
{
    private sealed record CodeWorkspaceResult(string? Destination, EngineeringCodeBaseline[]? Files, string? Error);

    internal async Task<EngineeringCodeCheck> CheckCodeWorkspaceAsync(EngineeringProject project, EngineeringTaskView task,
        string dataDirectory, string[] paths, CancellationToken ct, EngineeringCodeBaseline[]? pinned = null)
    {
        if (!EngineeringCodeGateway.ValidPaths(paths)) return new(false, null, "code_scope_invalid");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(DocumentTimeout);
        try
        {
            var result = await VerifyCodeWorkspaceAsync(project, task, dataDirectory, paths, pinned, null, timeout.Token);
            return result.Error is null ? new(true, result.Files, null) : new(false, null, result.Error);
        }
        catch (OperationCanceledException) { return new(false, null, ct.IsCancellationRequested ? "cancelled" : "timeout"); }
        catch (Exception error) when (DocumentIoFailure(error)) { return new(false, null, "code_workspace_unavailable"); }
    }

    internal async Task<EngineeringCodeApplyResult> ApplyCodeWorkspaceAsync(EngineeringProject project, EngineeringTaskView task,
        string dataDirectory, EngineeringCodeBaseline[] baselines, EngineeringCodeChange[] changes, CancellationToken ct)
    {
        if (!EngineeringCodeGateway.ValidChanges(baselines, changes)) return new(false, "code_proposal_invalid");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(DocumentTimeout);
        var token = timeout.Token;
        var touched = false;
        try
        {
            var paths = baselines.Select(file => file.Path).ToArray();
            var check = await VerifyCodeWorkspaceAsync(project, task, dataDirectory, paths, baselines, null, token);
            if (check.Error is not null) return new(false, check.Error);
            var destination = check.Destination!;
            var byPath = baselines.ToDictionary(file => file.Path, StringComparer.Ordinal);
            foreach (var change in changes)
            {
                token.ThrowIfCancellationRequested();
                var target = CodeTargetFile(destination, change.Path);
                var baseline = byPath[change.Path];
                if (!ExactCodePath(destination, change.Path, baseline.Content is not null) ||
                    !await CodeMatches(target, baseline.Content, token) ||
                    !EngineeringCodeGateway.TryCodeBytes(change.Content, out var bytes, out var sha256) || sha256 != change.Sha256)
                    return new(false, touched ? "code_apply_uncertain" : "code_target_conflict");
                var parent = Path.GetDirectoryName(target)!;
                var temporary = Path.Combine(parent, ".vo-code-" + Guid.NewGuid().ToString("N") + ".tmp");
                if (!OrdinaryDirectory(parent) || Exists(temporary)) return new(false, touched ? "code_apply_uncertain" : "code_target_conflict");
                touched = true;
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    await stream.WriteAsync(bytes.AsMemory(), token);
                    stream.Flush(flushToDisk: true);
                }
                token.ThrowIfCancellationRequested();
                if (!ExactCodePath(destination, change.Path, baseline.Content is not null) ||
                    !await CodeMatches(target, baseline.Content, token) ||
                    !OrdinaryFile(temporary) || !await MatchesDocumentBytesAsync(temporary, bytes, token))
                    return new(false, "code_apply_uncertain");
                // A same-directory move never writes into a target hardlink in place.
                // For new files it must never overwrite an unexpectedly appearing file.
                File.Move(temporary, target, overwrite: baseline.Content is not null);
            }
            check = await VerifyCodeWorkspaceAsync(project, task, dataDirectory, paths, baselines, changes, token);
            return check.Error is null ? new(true, null) : new(false, "code_apply_uncertain");
        }
        catch (OperationCanceledException) { return new(false, touched ? "code_apply_uncertain" : ct.IsCancellationRequested ? "cancelled" : "timeout"); }
        catch (Exception error) when (DocumentIoFailure(error)) { return new(false, touched ? "code_apply_uncertain" : "code_workspace_unavailable"); }
    }

    // New scopes need a clean source checkout. For an existing pinned snapshot the service
    // never reads replacement bytes from source. Require clean scoped paths and the entire
    // original tree/index, but allow unrelated unstaged edits in the owner's checkout.
    // After application the exact expected dirty paths are the only permissible delta; the
    // Git refs, whole tree, index and every changed target remain pinned. No cleanup/retry.
    private async Task<CodeWorkspaceResult> VerifyCodeWorkspaceAsync(EngineeringProject project, EngineeringTaskView task,
        string dataDirectory, string[] paths, EngineeringCodeBaseline[]? baselines, EngineeringCodeChange[]? applied,
        CancellationToken token, string? publicationCommit = null, string[]? previousCommits = null)
    {
        CodeWorkspaceResult Block(string error) => new(null, null, error);
        token.ThrowIfCancellationRequested();
        if (!EngineeringCodeGateway.ValidPaths(paths) ||
            !string.Equals(project.Id, DocumentProjectId, StringComparison.Ordinal) || task.ProjectId != project.Id || project.BaseBranch != "main" ||
            !EngineeringProjectRegistry.TryNormalizeRemote(project.RemoteUrl, out var remote) ||
            !(string.Equals(remote, DocumentOriginSsh, StringComparison.OrdinalIgnoreCase) || string.Equals(remote, DocumentOriginHttps, StringComparison.OrdinalIgnoreCase)) ||
            !IsDocumentAuthor(task.AssigneeId) || task.WorkspaceAssigneeId != task.AssigneeId || task.WorkspaceState != "ready" ||
            task.TaskStatus is not ("backlog" or "in_progress") || !IsReservedId(task.TaskId) || !IsReservedId(task.WorkspaceId) ||
            task.Branch != "vo/task-" + task.TaskId || task.BaseCommit is null || !IsObjectId(task.BaseCommit) ||
            task.BaseCommit != task.BaseCommit.ToLowerInvariant() || task.Error is not null)
            return Block("code_workspace_identity");
        if (!SafeAbsoluteDirectoryPath(dataDirectory) || !SafeAbsoluteDirectoryPath(project.RepositoryPath)) return Block("code_workspace_path");
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.RepositoryPath));
        var data = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
        var root = Path.Combine(data, "engineering-workspaces");
        var destination = Path.Combine(root, task.WorkspaceId!);
        var sourceGit = Path.Combine(source, ".git");
        var taskGit = Path.Combine(destination, ".git");
        if (!OrdinaryDirectory(source) || !OrdinaryDirectory(data) || !OrdinaryDirectory(root) || !OrdinaryDirectory(destination) ||
            !OrdinaryDirectory(sourceGit) || !OrdinaryDirectory(taskGit) || IsInside(data, sourceGit) || IsInside(root, sourceGit) ||
            IsInside(source, root) || !SamePath(Path.GetDirectoryName(destination)!, root) || !SamePath(Path.GetDirectoryName(root)!, data))
            return Block("code_workspace_path");
        var executable = ResolveExecutable(source);
        if (executable is null || IsInside(executable, root)) return Block("git_unavailable");
        var sourceConfig = await InspectCloneSourceAsync(executable, sourceGit, token);
        var taskConfig = await InspectCloneSourceAsync(executable, taskGit, token);
        if (sourceConfig is null || taskConfig is null) return Block("code_git_metadata_invalid");
        if (IsInside(root, source))
        {
            var relative = Path.GetRelativePath(source, root).Replace('\\', '/') + "/";
            var ignored = await RunAsync(executable, source, ResultLimit, token, "check-ignore", "--quiet", "--", relative);
            var tracked = await RunAsync(executable, source, 1, token, "ls-files", "-z", "--", relative);
            if (!Succeeded(ignored) || !Succeeded(tracked) || tracked.Output.Length != 0) return Block("code_workspace_path");
        }
        var sourceState = await PreflightAsync(project, token);
        var taskState = await PreflightAsync(project with { RepositoryPath = destination, BaseBranch = task.Branch }, token);
        if (publicationCommit is not null && (baselines is null || applied is null || !IsPublicationCommit(publicationCommit, task.BaseCommit)))
            return Block("code_publication_identity");
        if (sourceState.State != "ready" || sourceState.IsClean is null || sourceState.RepositoryRootMatches != true || sourceState.RemoteMatches != true ||
            sourceState.Branch != project.BaseBranch || sourceState.Head != task.BaseCommit) return Block("code_source_not_clean_or_pinned");
        if (sourceState.IsClean != true)
        {
            if (baselines is null || !EngineeringCodeGateway.ValidBaselines(baselines) ||
                !baselines.Select(b => b.Path).SequenceEqual(paths, StringComparer.Ordinal))
                return Block("code_source_not_clean_or_pinned");
            var scoped = await RunAsync(executable, source, ResultLimit, token,
                ["status", "--porcelain=v1", "-z", "--untracked-files=all", "--", .. paths]);
            if (!Succeeded(scoped) || scoped.Output.Length != 0) return Block("code_source_not_clean_or_pinned");
        }
        var taskCommit = publicationCommit ?? task.BaseCommit;
        if (taskState.State != "ready" || taskState.IsClean != (applied is null || publicationCommit is not null) || taskState.RepositoryRootMatches != true ||
            taskState.RemoteMatches != true || taskState.Branch != task.Branch || taskState.Head != taskCommit)
            return Block("code_workspace_not_clean_or_pinned");
        var baseRef = "refs/heads/" + project.BaseBranch;
        var sourceBase = await RunAsync(executable, source, ResultLimit, token, "rev-parse", "--verify", "--quiet", "--end-of-options", baseRef + "^{commit}");
        var cloneBase = await RunAsync(executable, destination, ResultLimit, token, "rev-parse", "--verify", "--quiet", "--end-of-options", baseRef + "^{commit}");
        if (!MatchesCommit(sourceBase, task.BaseCommit) || !MatchesCommit(cloneBase, task.BaseCommit) ||
            !await HasDirectPublicationHeadAsync(executable, source, project.BaseBranch, task.BaseCommit, token) ||
            !await HasDirectPublicationHeadAsync(executable, destination, task.Branch!, taskCommit, token)) return Block("code_workspace_ref_changed");
        var tree = await RunAsync(executable, source, TreeOutputLimit, token, "ls-tree", "-r", "-z", "--full-tree", task.BaseCommit);
        var copyTree = await RunAsync(executable, destination, TreeOutputLimit, token, "ls-tree", "-r", "-z", "--full-tree", task.BaseCommit);
        if (!Succeeded(tree) || !Succeeded(copyTree) || tree.Output != copyTree.Output || !SafeCheckoutTree(tree.Output)) return Block("code_unsafe_tree");
        var entries = tree.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToDictionary(entry => entry[(entry.IndexOf('\t') + 1)..],
            entry => entry[..entry.IndexOf('\t')].Split(' '), StringComparer.Ordinal);
        var trackedPaths = entries.Keys.ToArray();
        var workspaceTree = publicationCommit is null ? tree.Output :
            await VerifyCodeCommitAsync(executable, destination, task, tree.Output, baselines!, applied!, publicationCommit, token, previousCommits);
        if (workspaceTree is null) return Block("code_publication_commit_mismatch");
        var workspacePaths = workspaceTree.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(entry => entry[(entry.IndexOf('\t') + 1)..]).ToArray();
        if (trackedPaths.Any(path => !OrdinaryFile(CodeTargetFile(source, path)) || !OrdinaryFile(CodeTargetFile(destination, path))) ||
            !await MatchesDocumentIndexAsync(executable, source, tree.Output, trackedPaths, token) ||
            !await MatchesDocumentIndexAsync(executable, destination, workspaceTree, workspacePaths, token)) return Block("code_index_or_tree_changed");
        if (!OrdinaryDocumentTree(destination, token)) return Block("code_unsafe_tree");
        var status = await RunAsync(executable, destination, ResultLimit, token, "status", "--porcelain=v1", "-z", "--ignore-submodules=none", "--untracked-files=all");
        var wantedStatus = (publicationCommit is null ? applied ?? [] : Array.Empty<EngineeringCodeChange>()).Select(change => (change.BeforeSha256 is null ? "?? " : " M ") + change.Path).ToHashSet(StringComparer.Ordinal);
        var actualStatus = status.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (!Succeeded(status) || status.Output.Length != 0 && !status.Output.EndsWith('\0') ||
            actualStatus.Length != wantedStatus.Count || !wantedStatus.SetEquals(actualStatus)) return Block("code_workspace_dirty");
        var ignoredFiles = await RunAsync(executable, destination, 1, token, "ls-files", "--others", "--ignored", "--exclude-standard", "-z");
        if (!Succeeded(ignoredFiles) || ignoredFiles.Output.Length != 0) return Block("code_workspace_dirty");

        var snapshots = new List<EngineeringCodeBaseline>();
        var beforeByPath = baselines?.ToDictionary(file => file.Path, StringComparer.Ordinal);
        var appliedByPath = applied?.ToDictionary(file => file.Path, StringComparer.Ordinal);
        int chars = 0;
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            var tracked = entries.TryGetValue(path, out var entry);
            var parent = path[..path.LastIndexOf('/')];
            // The parent must exist in the pinned tree, not be an untracked empty dir.
            if (!trackedPaths.Any(name => name.StartsWith(parent + "/", StringComparison.Ordinal)) ||
                (!tracked && trackedPaths.Any(name => name.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase)))) return Block("code_target_conflict");
            var appliedChange = appliedByPath?.GetValueOrDefault(path);
            if (!ExactCodePath(destination, path, tracked || appliedChange is not null) ||
                !ExactCodePath(source, path, tracked)) return Block("code_target_conflict");
            // Executable files/custom attributes/normalization are not supported here.
            // Committed raw content must equal checked-out baseline bytes.
            var attributes = await RunAsync(executable, destination, ResultLimit, token, "check-attr", "-z", "--all", "--", path);
            if (!Succeeded(attributes) || attributes.Output.Length != 0 || tracked && entry![0] != "100644") return Block("code_target_attributes_unsupported");
            var target = CodeTargetFile(destination, path);
            EngineeringCodeBaseline snapshot;
            if (!tracked)
            {
                var ignored = await RunAsync(executable, destination, ResultLimit, token, "check-ignore", "--quiet", "--", path);
                if (ignored.ExitCode != 1 || ignored.Truncated) return Block("code_target_ignored");
                snapshot = new(path, null, null);
            }
            else
            {
                var original = appliedChange is not null ? beforeByPath?.GetValueOrDefault(path)?.Content : await ReadCodeTextAsync(target, token);
                if (!EngineeringCodeGateway.TryCodeBytes(original, out var bytes, out var hash) || PublicationBlobId(bytes, task.BaseCommit) != entry![2] ||
                    !await VerifyPublicationBlobAsync(executable, destination, bytes, task.BaseCommit, token)) return Block("code_target_content_unsupported");
                snapshot = new(path, hash, original);
                chars += original!.Length;
                if (chars > EngineeringCodeGateway.MaxTotalChars) return Block("code_scope_too_large");
            }
            if (beforeByPath is not null && (!beforeByPath.TryGetValue(path, out var before) || before != snapshot)) return Block("code_baseline_changed");
            if (!await CodeMatches(target, appliedChange?.Content ?? snapshot.Content, token)) return Block("code_target_conflict");
            snapshots.Add(snapshot);
        }
        if (!EngineeringCodeGateway.ValidBaselines(snapshots.ToArray()) ||
            !string.Equals(sourceConfig, await InspectCloneSourceAsync(executable, sourceGit, token), StringComparison.Ordinal) ||
            !string.Equals(taskConfig, await InspectCloneSourceAsync(executable, taskGit, token), StringComparison.Ordinal)) return Block("code_git_metadata_changed");
        return new(destination, snapshots.ToArray(), null);
    }

    private static string CodeTargetFile(string root, string path) => Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));

    // Reject aliases even on a case-insensitive filesystem, and do not traverse any
    // directory that is absent, reparse, or unexpectedly spelled. New files may only
    // be created under an already-existing ordinary directory with exact case.
    private static bool ExactCodePath(string root, string path, bool exists)
    {
        var parts = path.Split('/');
        var directory = root;
        for (var i = 0; i < parts.Length; i++)
        {
            if (!OrdinaryDirectory(directory)) return false;
            var names = Directory.EnumerateFileSystemEntries(directory).Where(entry =>
                Path.GetFileName(entry).Equals(parts[i], StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            var last = i == parts.Length - 1;
            if (last && !exists) return names.Length == 0 && !Exists(Path.Combine(directory, parts[i]));
            if (names.Length != 1 || Path.GetFileName(names[0]) != parts[i]) return false;
            directory = names[0];
            if (last) return OrdinaryFile(directory) && (File.GetAttributes(directory) & FileAttributes.Device) == 0;
        }
        return false;
    }

    private static async Task<string?> ReadCodeTextAsync(string file, CancellationToken ct)
    {
        if (!OrdinaryFile(file)) return null;
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > EngineeringCodeGateway.MaxTotalChars * 4) return null;
        var bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes.AsMemory(), ct);
        if (stream.ReadByte() != -1) return null;
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { return null; }
    }

    private static async Task<bool> CodeMatches(string target, string? expected, CancellationToken ct)
        => expected is null ? !Exists(target) : EngineeringCodeGateway.TryCodeBytes(expected, out var bytes, out _) &&
            await MatchesDocumentBytesAsync(target, bytes, ct);
}
