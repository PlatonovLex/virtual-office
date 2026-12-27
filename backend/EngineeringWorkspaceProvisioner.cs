using System.ComponentModel;
using System.Runtime.InteropServices;

namespace VirtualOffice.Api;

public sealed record EngineeringWorkspaceResult(bool Success, string? Branch, string? BaseCommit, string? Error);

/// <summary>
/// Explicitly opted-in local workspace creation. Only a registered source, its
/// configured local base branch, and service-generated IDs reach the Git gateway.
/// The destination is anchored to the original database's directory, not a request.
/// </summary>
public sealed class EngineeringWorkspaceProvisioner(IConfiguration configuration, GitRepositoryGateway git, string dataDirectory)
{
    public bool Enabled { get; } = bool.TryParse(configuration["VirtualOffice:Engineering:AllowWorkspaceCreation"], out var enabled) && enabled;

    public Task<EngineeringWorkspaceResult> PrepareAsync(EngineeringProject project, string taskId, string workspaceId, CancellationToken ct)
        => Enabled
            ? git.PrepareWorkspaceAsync(project, taskId, workspaceId, dataDirectory, ct)
            : Task.FromResult(new EngineeringWorkspaceResult(false, null, null, "disabled"));
}

public sealed partial class GitRepositoryGateway
{
    private const int MetadataEntryLimit = 250_000;
    private const int TreeOutputLimit = 4 * 1024 * 1024;
    private static readonly TimeSpan WorkspaceTimeout = TimeSpan.FromSeconds(90);

    // No generic write command or arbitrary path/ref interface is exposed. All Git
    // commands below are fixed, and the only mutable repository is a newly reserved
    // independent local copy. The source remains read-only.
    internal async Task<EngineeringWorkspaceResult> PrepareWorkspaceAsync(EngineeringProject project, string taskId,
        string workspaceId, string dataDirectory, CancellationToken ct)
    {
        EngineeringWorkspaceResult Block(string reason) => new(false, null, null, reason);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(WorkspaceTimeout);
        var token = timeout.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!IsReservedId(taskId) || !IsReservedId(workspaceId) || !EngineeringProjectRegistry.IsValidBranchName(project.BaseBranch) ||
                !EngineeringProjectRegistry.TryNormalizeRemote(project.RemoteUrl, out var expectedRemote) ||
                !SafeAbsoluteDirectoryPath(dataDirectory) || !SafeAbsoluteDirectoryPath(project.RepositoryPath))
                return Block("workspace_root_invalid");

            var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.RepositoryPath));
            var sourceGit = Path.Combine(source, ".git");
            var data = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
            var root = Path.Combine(data, "engineering-workspaces");
            var destination = Path.Combine(root, workspaceId);
            var taskBranch = "vo/task-" + taskId;
            if (!OrdinaryDirectory(data) || IsInside(data, sourceGit) || IsInside(root, sourceGit) || IsInside(source, root) ||
                !OrdinaryDirectory(sourceGit) || (Exists(root) && !OrdinaryDirectory(root)))
                return Block("workspace_root_invalid");
            if (Exists(destination)) return Block("destination_exists");

            var executable = ResolveExecutable(source);
            if (executable is null || IsInside(executable, root))
                return Block("git_unavailable");
            // Check source metadata *before* any Git command selects the source repo.
            // This is stricter than the V8.0 read-only diagnostic: no executable or
            // redirecting local configuration, partial/shallow stores, or links.
            var config = await InspectCloneSourceAsync(executable, sourceGit, token);
            if (config is null) return Block("source_metadata_invalid");

            var preflight = await PreflightAsync(project, token);
            if (preflight.State != "ready" || preflight.RepositoryRootMatches != true || preflight.RemoteMatches != true)
                return Block(preflight.State == "timeout" ? "timeout" : "preflight_failed");

            // A root nested in the source is permitted only when it is ignored and
            // contains no tracked paths. No implicit .gitignore edit is performed.
            if (IsInside(root, source))
            {
                var relative = Path.GetRelativePath(source, root).Replace('\\', '/') + "/";
                var ignored = await RunAsync(executable, source, ResultLimit, token, "check-ignore", "--quiet", "--", relative);
                var tracked = await RunAsync(executable, source, 1, token, "ls-files", "-z", "--", relative);
                if (!Succeeded(ignored) || !Succeeded(tracked) || tracked.Output.Length != 0)
                    return Block("root_not_ignored");
            }

            // Pin the configured local base, not the current source HEAD/index/work
            // tree. Ref names cannot originate from the HTTP request.
            var baseRef = "refs/heads/" + project.BaseBranch;
            var pinned = await RunAsync(executable, source, ResultLimit, token,
                "rev-parse", "--verify", "--quiet", "--end-of-options", baseRef + "^{commit}");
            if (!Succeeded(pinned) || !TrySingleLine(pinned.Output, out var baseCommit) || !IsObjectId(baseCommit))
                return Block("base_missing");

            // No symlinks, submodules, special file modes, ambiguous path names, or
            // excessively large tree lists in this MVP. Checkout requires only
            // ordinary files from committed Git objects.
            var tree = await RunAsync(executable, source, TreeOutputLimit, token, "ls-tree", "-r", "-z", "--full-tree", baseCommit);
            if (!Succeeded(tree) || !SafeCheckoutTree(tree.Output))
                return Block("unsafe_tree");

            if (!string.Equals(config, await InspectCloneSourceAsync(executable, sourceGit, token), StringComparison.Ordinal))
                return Block("configuration_changed");
            if (!OrdinaryDirectory(data) || (Exists(root) && !OrdinaryDirectory(root)))
                return Block("workspace_root_invalid");
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(root);
            if (!OrdinaryDirectory(root)) return Block("workspace_root_invalid");
            if (Exists(destination)) return Block("destination_exists");
            if (!CreateExclusiveDirectory(destination)) return Block(Exists(destination) ? "destination_exists" : "workspace_root_invalid");
            if (!OrdinaryDirectory(destination) || Directory.EnumerateFileSystemEntries(destination).Any())
                return Block("destination_exists");

            // From here failures intentionally leave any existing partial directory
            // quarantined under the reserved ID. Neither cleanup nor retry is attempted.
            // --local avoids the remote transport, --no-hardlinks makes the object
            // store independent, and --no-checkout prevents any automatic checkout.
            var clone = await RunCoreAsync(executable, null, ResultLimit, token, true,
                "clone", "--local", "--no-hardlinks", "--no-checkout", "--single-branch", "--branch", project.BaseBranch,
                "--no-tags", "--no-recurse-submodules", "--template=", "--", source, destination);
            if (!Succeeded(clone)) return Block("clone_failed");
            var clonedGit = Path.Combine(destination, ".git");
            if (!string.Equals(config, await InspectCloneSourceAsync(executable, sourceGit, token), StringComparison.Ordinal))
                return Block("source_changed");
            if (!OrdinaryDirectory(destination) || await InspectCloneSourceAsync(executable, clonedGit, token) is null)
                return Block("verification_failed");

            // Ref movement racing with clone must not silently change the requested
            // base. Prove that the clone imported exactly the previously pinned commit.
            var clonedHead = await RunAsync(executable, destination, ResultLimit, token, "rev-parse", "--verify", "HEAD");
            var clonedBase = await RunAsync(executable, destination, ResultLimit, token,
                "rev-parse", "--verify", "--quiet", "--end-of-options", baseRef + "^{commit}");
            if (!MatchesCommit(clonedHead, baseCommit) || !MatchesCommit(clonedBase, baseCommit))
                return Block("source_changed");

            // Work branch has no upstream yet; this only writes the new copy.
            // Origin is changed locally to the registered GitHub URL without contact.
            var checkout = await RunAsync(executable, destination, ResultLimit, token,
                "switch", "--no-track", "-c", taskBranch, baseCommit);
            if (!Succeeded(checkout)) return Block("checkout_failed");
            var origin = await RunAsync(executable, destination, ResultLimit, token,
                "remote", "set-url", "origin", expectedRemote);
            if (!Succeeded(origin)) return Block("verification_failed");

            var verify = await PreflightAsync(project with { RepositoryPath = destination, BaseBranch = taskBranch }, token);
            if (verify.State != "ready" || verify.RepositoryRootMatches != true || verify.RemoteMatches != true || verify.IsClean != true ||
                !string.Equals(verify.Branch, taskBranch, StringComparison.Ordinal) || !string.Equals(verify.Head, baseCommit, StringComparison.OrdinalIgnoreCase) ||
                await InspectCloneSourceAsync(executable, clonedGit, token) is null)
                return Block(verify.State == "timeout" ? "timeout" : "verification_failed");

            return new EngineeringWorkspaceResult(true, taskBranch, baseCommit.ToLowerInvariant(), null);
        }
        catch (OperationCanceledException)
        { return Block(ct.IsCancellationRequested ? "cancelled" : "timeout"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        { return Block("clone_failed"); }
    }

    private static bool IsReservedId(string? id) => id is not null && id.Length == 32 &&
        id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') && Guid.TryParseExact(id, "N", out var parsed) && parsed != Guid.Empty;

    private static bool MatchesCommit(CommandResult result, string expected)
        => Succeeded(result) && TrySingleLine(result.Output, out var actual) && string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);

    private static bool SafeAbsoluteDirectoryPath(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 2048 || value != value.Trim() || value.Any(char.IsControl) || !Path.IsPathFullyQualified(value)) return false;
        if (OperatingSystem.IsWindows())
        {
            if (value.Length < 3 || !char.IsAsciiLetter(value[0]) || value[1] != ':' || (value[2] != '\\' && value[2] != '/') || value[2..].Contains(':')) return false;
        }
        else if (!value.StartsWith('/') || value.StartsWith("//", StringComparison.Ordinal)) return false;
        var root = Path.GetPathRoot(value);
        return !string.IsNullOrEmpty(root) && value[root.Length..].Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries)
            .All(segment => segment is not "." and not ".." && (!OperatingSystem.IsWindows() || (SafeWindowsName(segment) && !segment.Contains('~'))));
    }

    private async Task<string?> InspectCloneSourceAsync(string executable, string gitDirectory, CancellationToken token)
    {
        if (!OrdinaryDirectory(gitDirectory) || !OrdinaryDirectory(Path.Combine(gitDirectory, "objects")) ||
            !OrdinaryFile(Path.Combine(gitDirectory, "config")) ||
            new[] { "commondir", "config.worktree", "shallow", "worktrees", Path.Combine("refs", "replace"),
                Path.Combine("objects", "info", "alternates"), Path.Combine("objects", "info", "http-alternates") }
                .Any(path => Exists(Path.Combine(gitDirectory, path)))) return null;
        // Local cloning copies the object store directly. A link or unfinished
        // metadata write is a refusal condition, not a reason to traverse it.
        var pending = new Stack<string>();
        pending.Push(gitDirectory);
        var entries = 0;
        while (pending.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            if (!OrdinaryDirectory(directory)) return null;
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                token.ThrowIfCancellationRequested();
                if (++entries > MetadataEntryLimit) return null;
                var attrs = File.GetAttributes(path);
                if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                    path.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".promisor", StringComparison.OrdinalIgnoreCase)) return null;
                if ((attrs & FileAttributes.Directory) != 0) pending.Push(path);
            }
        }

        if (!OrdinaryFile(Path.Combine(gitDirectory, "config"))) return null;
        var config = await RunAsync(executable, null, ConfigLimit, token,
            "config", "--file", Path.Combine(gitDirectory, "config"), "--no-includes", "--null", "--list");
        if (!Succeeded(config) || !SafeCloneConfig(config.Output)) return null;
        return config.Output;
    }

    private static bool SafeCloneConfig(string output)
    {
        if (!SafeLocalConfig(output)) return false;
        foreach (var entry in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var newline = entry.IndexOf('\n');
            var key = (newline < 0 ? entry : entry[..newline]).ToLowerInvariant();
            if (key == "remote.origin.tagopt")
            {
                if (newline < 0 || entry[(newline + 1)..] != "--no-tags") return false;
                continue;
            }
            // Conservative allowlist: only common local repository/branch/identity
            // configuration, and the one registered origin. No aliases, filters,
            // includes, uploadpack callbacks, external programs, URL rewrites, etc.
            if (key is "core.repositoryformatversion" or "core.filemode" or "core.bare" or "core.logallrefupdates" or
                "core.symlinks" or "core.ignorecase" or "core.precomposeunicode" or "core.autocrlf" or "core.eol" or "core.safecrlf" or
                "core.longpaths" or "extensions.objectformat" or "remote.origin.url" or "remote.origin.fetch" or "remote.origin.pushurl" or
                "user.name" or "user.email") continue;
            if (key.StartsWith("branch.", StringComparison.Ordinal) &&
                new[] { ".remote", ".merge", ".rebase" }.Any(suffix => key.EndsWith(suffix, StringComparison.Ordinal) && key.Length > "branch.".Length + suffix.Length)) continue;
            return false;
        }
        return true;
    }

    private static bool SafeCheckoutTree(string output)
    {
        if (output.Length == 0) return true;
        if (!output.EndsWith('\0')) return false;
        // Windows cannot faithfully check out case-colliding files/directories.
        var prefixes = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var entry in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = entry.IndexOf('\t');
            if (tab < 0) return false;
            var header = entry[..tab].Split(' ');
            if (header.Length != 3 || header[0] is not ("100644" or "100755") || header[1] != "blob" || !IsObjectId(header[2])) return false;
            var path = entry[(tab + 1)..];
            if (path.Length == 0 || path.Length > 2048 || path.Any(c => char.IsControl(c) || c == '\uFFFD') || path.Contains('\\')) return false;
            var prefix = string.Empty;
            foreach (var segment in path.Split('/'))
            {
                if (segment.Length == 0 || segment.Length > 255 || segment is "." or ".." || segment.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                    (OperatingSystem.IsWindows() && (!SafeWindowsName(segment) || segment.Contains('~')))) return false;
                prefix = prefix.Length == 0 ? segment : prefix + "/" + segment;
                if (prefixes.TryGetValue(prefix, out var known) && !string.Equals(known, prefix, StringComparison.Ordinal)) return false;
                prefixes[prefix] = prefix;
            }
        }
        return true;
    }

    private static bool SafeWindowsName(string segment)
    {
        if (segment.Length == 0 || segment.EndsWith('.') || segment.EndsWith(' ') || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        var stem = segment.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") return false;
        if (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
            (stem[3] is >= '0' and <= '9' or '¹' or '²' or '³')) return false;
        return true;
    }

    // Directory.CreateDirectory silently reuses a directory; reserve atomically
    // instead. A collision fails even if the other directory is empty.
    private static bool CreateExclusiveDirectory(string path)
        => OperatingSystem.IsWindows() ? CreateDirectoryW(path, IntPtr.Zero) : MkDir(path, 0x1c0) == 0;

    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, IntPtr securityAttributes);

    [DllImport("libc", EntryPoint = "mkdir", SetLastError = true)]
    private static extern int MkDir([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);
}
