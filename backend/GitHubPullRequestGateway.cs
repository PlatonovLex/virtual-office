using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security;
using System.Text;
using System.Text.Json;

[assembly: InternalsVisibleTo("GitHubPullRequestContract")]

namespace VirtualOffice.Api;

public sealed record EngineeringPullRequestResult(bool Success, int? Number, string? Url, string? Error);

/// <summary>
/// Narrow GitHub publication adapter. Uses the installed, independently authenticated gh CLI as
/// the transport; never reads or exposes its token, accepts model commands or approves PRs.
/// Only one fixed same-repository PR per reserved task branch is permitted by this slice.
/// </summary>
public sealed partial class GitHubPullRequestGateway
{
    private const string Repository = "PlatonovLex/virtual-office";
    private const string RepoEndpoint = "repos/" + Repository;
    private const string PullsEndpoint = RepoEndpoint + "/pulls";
    private const string Remote = "git@github.com:" + Repository + ".git";
    private const string UsageSortTask = "eb007b7ebf304de784ca01c5392a9152";
    private const int OutputLimit = 262_144;
    private readonly string? _configuredExecutable;
    private readonly bool _enabled;
    private readonly bool _codeEnabled;
    private readonly Func<string[], CancellationToken, Task<CliResult>>? _contractRunner;

    // The only production constructor. No PATH lookup, repo-local binary, shell, or network
    // endpoint override. The caller must explicitly opt in and name the installed executable.
    public GitHubPullRequestGateway(IConfiguration config)
    {
        var section = config.GetSection("VirtualOffice:Engineering");
        _configuredExecutable = section["GitHubCliExecutable"];
        _enabled = bool.TryParse(section["AllowDocumentPublication"], out var value) && value;
        _codeEnabled = bool.TryParse(section["AllowScopedCodePublication"], out var code) && code;
    }

    // Explicit in-memory command runner solely for offline contract tests. No config switch or
    // public endpoint can inject a runner or permit a fixture executable in production.
    internal GitHubPullRequestGateway(Func<string[], CancellationToken, Task<CliResult>> contractRunner)
    {
        _contractRunner = contractRunner;
        _enabled = true;
        _codeEnabled = true;
    }

    public bool Available => _enabled && (_contractRunner is not null || ResolveInstalledCli() is not null);

    public async Task<EngineeringPullRequestResult> PreflightAsync(EngineeringProject project, CancellationToken ct)
    {
        if (!Available) return Block("github_cli_unavailable");
        if (!AllowedProject(project)) return Block("github_repository_not_allowed");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            var result = await InvokeAsync(["api", "--hostname", "github.com", "--method", "GET", RepoEndpoint], timeout.Token);
            if (result.ExitCode != 0 || result.Truncated) return Block("github_repository_access_failed");
            using var json = Parse(result.Output);
            var root = json.RootElement;
            if (!StringEquals(root, "full_name", Repository, StringComparison.OrdinalIgnoreCase) ||
                !TryProperty(root, "permissions", out var permissions) ||
                !TryProperty(permissions, "push", out var push) || push.ValueKind != JsonValueKind.True ||
                !FalseOrMissing(root, "archived") || !FalseOrMissing(root, "disabled")) return Block("github_repository_access_not_confirmed");
            return new(true, null, null, null);
        }
        catch (OperationCanceledException) { return Block(ct.IsCancellationRequested ? "github_cancelled" : "github_preflight_timeout"); }
        catch (Exception error) when (SafeFailure(error)) { return Block("github_repository_access_failed"); }
    }

    private enum PullAction { PublishDocument, PublishCode, CheckCode }

    public Task<EngineeringPullRequestResult> CreateOrFindAsync(EngineeringProject project,
        EngineeringTaskView task, string expectedCommit, CancellationToken ct) =>
        ResolvePullAsync(project, task, expectedCommit, PullAction.PublishDocument, ct);

    internal Task<EngineeringPullRequestResult> CreateOrFindCodeAsync(EngineeringProject project,
        EngineeringTaskView task, string expectedCommit, CancellationToken ct) =>
        ResolvePullAsync(project, task, expectedCommit, PullAction.PublishCode, ct);

    internal Task<EngineeringPullRequestResult> CheckCodePullRequestAsync(EngineeringProject project,
        EngineeringTaskView task, string expectedCommit, CancellationToken ct) =>
        ResolvePullAsync(project, task, expectedCommit, PullAction.CheckCode, ct);

    private async Task<EngineeringPullRequestResult> ResolvePullAsync(EngineeringProject project,
        EngineeringTaskView task, string expectedCommit, PullAction action, CancellationToken ct)
    {
        var code = action != PullAction.PublishDocument;
        if (code && !_codeEnabled) return Block("github_code_publication_disabled");
        if (!Available) return Block("github_cli_unavailable");
        var allowedStatus = action switch
        {
            PullAction.PublishDocument => task.TaskStatus == "review",
            PullAction.PublishCode => task.TaskStatus == "in_progress",
            PullAction.CheckCode => task.TaskStatus is "in_progress" or "review",
            _ => false
        };
        if (!AllowedProject(project) || task.ProjectId != project.Id || task.AssigneeId is not (RuntimeBindings.VictorEmployee or RuntimeBindings.FoxyEmployee) ||
            task.WorkspaceAssigneeId != task.AssigneeId || task.WorkspaceState != "ready" || !allowedStatus ||
            code && (task.Error is not null || task.TaskId == UsageSortTask && task.AssigneeId != RuntimeBindings.FoxyEmployee) ||
            !LowerHex(task.TaskId, 32) || !LowerHex(task.WorkspaceId, 32) || !LowerHex(task.BaseCommit, 40) ||
            task.Branch != "vo/task-" + task.TaskId || !LowerHex(expectedCommit, 40) || expectedCommit == task.BaseCommit)
            return Block("github_publication_identity");

        var authorName = task.AssigneeId == RuntimeBindings.FoxyEmployee ? "Foxy" : "Victor";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(65));
        var postStarted = false;
        try
        {
            // The account publishing the PR is distinct from its Virtual Office
            // developer. Reconcile only PRs owned by the active GitHub account.
            long accountId = 0;
            if (code)
            {
                accountId = await ReadAccountAsync(timeout.Token);
                if (accountId <= 0) return Block("github_account_unconfirmed");
            }
            EngineeringPullRequestResult? Match(JsonElement pull)
            {
                if (code && (!TryProperty(pull, "draft", out var draft) || draft.ValueKind != JsonValueKind.False ||
                    !TryProperty(pull, "base", out var target) || !StringEquals(target, "sha", task.BaseCommit!) ||
                    !MatchesUser(pull, accountId))) return null;
                return Validate(pull, task.Branch!, expectedCommit);
            }

            // Search ALL prior states. A closed or mismatching prior PR is not permission to
            // create another one; fail closed. GET with -f places fields in the query string.
            var list = await InvokeAsync(["api", "--hostname", "github.com", "--method", "GET", PullsEndpoint,
                "--raw-field", "state=all", "--raw-field", "head=PlatonovLex:" + task.Branch,
                "--raw-field", "base=main", "--raw-field", "per_page=2"], timeout.Token);
            if (list.ExitCode != 0 || list.Truncated) return Block("github_pull_request_lookup_failed");
            using (var json = Parse(list.Output))
            {
                var root = json.RootElement;
                if (root.ValueKind != JsonValueKind.Array) return Block("github_pull_request_lookup_failed");
                var count = root.GetArrayLength();
                if (count > 1) return Block("github_pull_request_conflict");
                if (count == 1) return Match(root[0]) ?? Block("github_pull_request_conflict");
            }
            if (action == PullAction.CheckCode) return Block("github_pull_request_missing");
            timeout.Token.ThrowIfCancellationRequested();
            // Service-authored metadata only. No model text, --fill, implicit
            // push/fork, review decisions or duplicate POST.
            var title = "Virtual Office: GitHub publication policy (" + authorName + ")";
            var body = "Virtual Office engineering task " + task.TaskId + ". Prepared by " + authorName + ". Review in GitHub; no approval or merge is implied.";
            if (code)
            {
                var usage = task.TaskId == UsageSortTask;
                title = usage ? "Sort the token usage report by confirmed consumption" : "Virtual Office code changes for task " + task.TaskId;
                var reviewer = task.AssigneeId == RuntimeBindings.FoxyEmployee ? "Victor" : "Foxy";
                body = (usage ? "Show confirmed token totals in descending order, including measured zero. Keep ties stable and list unknown totals last in their original order.\n\n" : "") +
                    "Virtual Office task " + task.TaskId + ". Prepared by " + authorName + ". Intended peer reviewer: " + reviewer + ".";
            }
            postStarted = true;
            var created = await InvokeAsync(["api", "--hostname", "github.com", "--method", "POST", PullsEndpoint,
                "--raw-field", "title=" + title, "--raw-field", "body=" + body,
                "--raw-field", "head=" + task.Branch, "--raw-field", "base=main"], timeout.Token);
            if (created.ExitCode != 0 || created.Truncated) return Block("github_pull_request_creation_unconfirmed");
            using var response = Parse(created.Output);
            return Match(response.RootElement) ?? Block("github_pull_request_creation_unconfirmed");
        }
        catch (OperationCanceledException)
        {
            return Block(postStarted ? "github_pull_request_creation_unconfirmed" : ct.IsCancellationRequested ? "github_cancelled" : "github_pull_request_lookup_timeout");
        }
        catch (Exception error) when (SafeFailure(error))
        {
            return Block(postStarted ? "github_pull_request_creation_unconfirmed" : "github_pull_request_lookup_failed");
        }
    }

    private async Task<long> ReadAccountAsync(CancellationToken token)
    {
        var me = await InvokeAsync(["api", "--hostname", "github.com", "--method", "GET", "user"], token);
        if (me.ExitCode != 0 || me.Truncated) return 0;
        using var account = Parse(me.Output);
        return TryProperty(account.RootElement, "id", out var id) && id.ValueKind == JsonValueKind.Number &&
            id.TryGetInt64(out var accountId) && accountId > 0 ? accountId : 0;
    }

    private static bool MatchesUser(JsonElement obj, long accountId) =>
        TryProperty(obj, "user", out var user) && TryProperty(user, "id", out var id) &&
        id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var author) && author == accountId;

    private static EngineeringPullRequestResult? Validate(JsonElement value, string branch, string sha, bool merged=false)
    {
        if (!TryProperty(value, "number", out var numberValue) || numberValue.ValueKind != JsonValueKind.Number ||
            !numberValue.TryGetInt32(out var number) || number <= 0 ||
            !StringEquals(value, "state", merged ? "closed" : "open") || !FalseOrMissing(value, "draft") || !TryProperty(value, "head", out var head) ||
            !TryProperty(value, "base", out var @base) || !StringEquals(head, "ref", branch) ||
            !StringEquals(head, "sha", sha) || !StringEquals(@base, "ref", "main") ||
            !TryProperty(head, "repo", out var headRepo) || !TryProperty(@base, "repo", out var baseRepo) ||
            !StringEquals(headRepo, "full_name", Repository, StringComparison.OrdinalIgnoreCase) ||
            !StringEquals(baseRepo, "full_name", Repository, StringComparison.OrdinalIgnoreCase)) return null;
        var url = "https://github.com/" + Repository + "/pull/" + number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        // Return a freshly constructed URL only; the remote HTML URL must agree exactly.
        if (!StringEquals(value, "html_url", url)) return null;
        return new(true, number, url, null);
    }

    private static bool AllowedProject(EngineeringProject project) => project.Id == "virtual-office" && project.BaseBranch == "main" &&
        string.Equals(project.RemoteUrl, Remote, StringComparison.Ordinal);
    private static bool LowerHex(string? value, int length) => value is not null && value.Length == length && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool TryProperty(JsonElement obj, string name, out JsonElement value)
    {
        value = default;
        if (obj.ValueKind != JsonValueKind.Object) return false;
        // Reject duplicate keys rather than allowing two competing interpretations of evidence.
        var count = 0;
        foreach (var item in obj.EnumerateObject()) if (item.NameEquals(name)) { value = item.Value; count++; }
        return count == 1;
    }
    private static bool StringEquals(JsonElement obj, string key, string expected, StringComparison comparison = StringComparison.Ordinal) =>
        TryProperty(obj, key, out var value) && value.ValueKind == JsonValueKind.String && string.Equals(value.GetString(), expected, comparison);
    private static bool FalseOrMissing(JsonElement obj, string key)
    {
        if (obj.ValueKind != JsonValueKind.Object) return false;
        var count = 0;
        foreach (var item in obj.EnumerateObject()) if (item.NameEquals(key))
        {
            if (++count > 1 || item.Value.ValueKind != JsonValueKind.False) return false;
        }
        return true;
    }
    private static JsonDocument Parse(string data) => JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 24 });
    private static EngineeringPullRequestResult Block(string code) => new(false, null, null, code);
    private static bool SafeFailure(Exception error) => error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or
        ArgumentException or NotSupportedException or SecurityException or Win32Exception;

    private string? ResolveInstalledCli()
    {
        var configured = _configuredExecutable;
        if (string.IsNullOrEmpty(configured) || configured != configured.Trim() || configured.Any(char.IsControl)) return null;
        try
        {
            if (!Path.IsPathFullyQualified(configured)) return null;
            var full = Path.GetFullPath(configured);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            // No traversal aliases, untrusted PATH installations, task worktrees, network shares,
            // reparse points or device paths. MSI/WinGet standard gh installation locations only.
            if (!string.Equals(configured, full, comparison)) return null;
            var candidates = OperatingSystem.IsWindows()
                ? new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) }
                    .Where(path => !string.IsNullOrEmpty(path)).Select(path => Path.Combine(path, "GitHub CLI", "gh.exe"))
                : new[] { "/usr/bin/gh", "/usr/local/bin/gh" };
            if (!candidates.Any(path => string.Equals(full, path, comparison)) || !File.Exists(full)) return null;
            for (string? current = full; current is not null; current = Path.GetDirectoryName(current))
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return null;
            if ((File.GetAttributes(full) & (FileAttributes.Directory | FileAttributes.Device)) != 0) return null;
            return full;
        }
        catch (Exception error) when (SafeFailure(error)) { return null; }
    }

    private async Task<CliResult> InvokeAsync(string[] args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_contractRunner is not null) return await _contractRunner(args, ct);
        var executable = ResolveInstalledCli();
        if (executable is null) return new(-1, "", false);
        var directory = Path.GetDirectoryName(executable)!;
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        // Never inherit AI tokens, GH_TOKEN/GITHUB_TOKEN, GH_HOST, GH_CONFIG_DIR, debug, proxy or
        // path overrides. Use gh's normal user-session credential manager under the same OS user;
        // no token is read by Virtual Office, serialized to the DB, or supplied to a model.
        start.Environment.Clear();
        void Folder(string name, Environment.SpecialFolder folder)
        {
            var value = Environment.GetFolderPath(folder);
            if (!string.IsNullOrEmpty(value)) start.Environment[name] = value;
        }
        Folder("HOME", Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            Folder("USERPROFILE", Environment.SpecialFolder.UserProfile);
            Folder("APPDATA", Environment.SpecialFolder.ApplicationData);
            Folder("LOCALAPPDATA", Environment.SpecialFolder.LocalApplicationData);
            Folder("ProgramFiles", Environment.SpecialFolder.ProgramFiles);
            var windows = Path.GetDirectoryName(Environment.SystemDirectory)!;
            start.Environment["SystemRoot"] = windows;
            start.Environment["WINDIR"] = windows;
            start.Environment["PATH"] = directory + Path.PathSeparator + Environment.SystemDirectory;
            var temp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp");
            if (Directory.Exists(temp)) { start.Environment["TEMP"] = temp; start.Environment["TMP"] = temp; }
        }
        else start.Environment["PATH"] = directory + Path.PathSeparator + "/usr/bin:/bin";
        start.Environment["GH_PROMPT_DISABLED"] = "1";
        start.Environment["GH_NO_UPDATE_NOTIFIER"] = "1";
        start.Environment["GH_NO_EXTENSION_UPDATE_NOTIFIER"] = "1";
        start.Environment["GH_PAGER"] = "";
        start.Environment["NO_COLOR"] = "1";
        foreach (var argument in args) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        var started = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            started = process.Start();
            if (!started) return new(-1, "", false);
            process.StandardInput.Close();
            var stdout = ReadBoundedAsync(process.StandardOutput, OutputLimit, ct);
            var stderr = ReadBoundedAsync(process.StandardError, 0, ct);
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(ct));
            var (output, truncated) = await stdout;
            return new(process.ExitCode, output, truncated);
        }
        finally
        {
            if (started) try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
                }
            }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception or TimeoutException) { }
        }
    }

    private static async Task<(string Text, bool Truncated)> ReadBoundedAsync(StreamReader reader, int limit, CancellationToken ct)
    {
        var output = new StringBuilder(Math.Min(limit, 4096));
        var buffer = new char[2048];
        var truncated = false;
        while (true)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(), ct);
            if (count == 0) return (output.ToString(), truncated);
            var retain = Math.Min(count, Math.Max(0, limit - output.Length));
            if (retain > 0) output.Append(buffer, 0, retain);
            if (retain < count) truncated = true;
        }
    }

    internal sealed record CliResult(int ExitCode, string Output, bool Truncated);
}
