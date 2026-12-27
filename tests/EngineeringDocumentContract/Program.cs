using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using VirtualOffice.Api;

// Isolated local fixture only. Native Git is used for independent deterministic
// repositories at identical commits; this is a document-gateway test, NOT native
// clone acceptance or proof of GitHub remote write privileges. Never contacts remote.
if (args.Length is < 2 or > 3 || args.Length == 3 && args[2] != "--negative-only")
    throw new ArgumentException("Expected disposable QA directory, Git executable and optional --negative-only.");
var root = Path.GetFullPath(args[0]);
if (!Directory.Exists(root) || !Path.GetFileName(root).StartsWith("document-gateway-", StringComparison.Ordinal) ||
    Path.GetFileName(Path.GetDirectoryName(root)) != ".runs" || Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(root))) != "qa")
    throw new ArgumentException("Expected fresh QA .runs/document-gateway-* directory.");
for (var dir = new DirectoryInfo(root); dir is not null; dir = dir.Parent)
    if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) throw new ArgumentException("Reparse fixture path.");
var gitExe = Path.GetFullPath(args[1]);
if (!File.Exists(gitExe) || !string.Equals(Path.GetFileName(gitExe), OperatingSystem.IsWindows() ? "git.exe" : "git", StringComparison.OrdinalIgnoreCase))
    throw new ArgumentException("Expected installed Git CLI path.");
const string remote = "git@github.com:PlatonovLex/virtual-office.git";
const string title = "# GitHub publication policy\n\nProtect main; review pull requests; verify settings first.\n";
var source = Path.Combine(root, "synthetic-source");
var data = Path.Combine(root, "synthetic-data");
var taskId = Guid.NewGuid().ToString("N");
var workspaceId = Guid.NewGuid().ToString("N");
var branch = "vo/task-" + taskId;
var copy = Path.Combine(data, "engineering-workspaces", workspaceId);
var destinationFile = Path.Combine(copy, "docs", "github-publishing-policy.md");
var project = new EngineeringProject("virtual-office", "Synthetic QA", source, remote, "main");
var task = new EngineeringTaskView(taskId, project.Id, "victor", "backlog", "ready", workspaceId,
    "victor", branch, new string('a', 40), null);
var pass = 0;
void Check(bool ok, string label)
{
    if (!ok) throw new Exception("FAIL " + label);
    pass++; Console.WriteLine("PASS " + label);
}
IConfiguration Configuration(bool workspace, bool document) => new ConfigurationBuilder().AddInMemoryCollection(
    new Dictionary<string, string?> {
        ["VirtualOffice:Engineering:GitExecutable"] = gitExe,
        ["VirtualOffice:Engineering:AllowWorkspaceCreation"] = workspace.ToString(),
        ["VirtualOffice:Engineering:AllowDocumentEngineering"] = document.ToString()
    }).Build();
var config = Configuration(true, true);
var gateway = new EngineeringDocumentGateway(config, new GitRepositoryGateway(config), data);
var consent = CancellationToken.None;
Check(EngineeringDocumentGateway.TryDocumentBytes(title, out var bytes, out var sha) &&
    bytes.SequenceEqual(Encoding.UTF8.GetBytes(title)) && sha == Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
    "exact UTF-8 bytes and lowercase SHA256");
foreach (var content in new[] { "", "  ", new string('a', 10001), "\0bad", "\uFFFD", "\ud800", ("-----BEGIN " + "PRIVATE KEY-----"), "fake github_pat_sentinel" })
    Check(!EngineeringDocumentGateway.TryDocumentBytes(content, out _, out _), "reject empty/oversized/control/invalid/obvious-secret content");
foreach (var (workspace, doc) in new[] { (false, false), (true, false), (false, true) })
{
    var settings = Configuration(workspace, doc);
    var disabled = new EngineeringDocumentGateway(settings, new GitRepositoryGateway(settings), data);
    Check(!disabled.Enabled && (await disabled.CheckDocumentAsync(project, task, consent)).Error == "document_engineering_disabled" &&
        (await disabled.WriteDocumentAsync(project, task, title, sha!, consent)).Error == "document_engineering_disabled", "both configuration opt-ins required");
}
foreach (var (p, t) in new[] {
    (project with { Id = "other" }, task), (project with { RemoteUrl = "git@github.com:other-owner/virtual-office.git" }, task),
    (project with { BaseBranch = "other" }, task), (project, task with { AssigneeId = "anna" }),
    (project, task with { WorkspaceAssigneeId = "anna" }), (project, task with { WorkspaceState = "blocked" }),
    (project, task with { WorkspaceId = "../unsafe" }), (project, task with { Branch = "main" }),
    (project, task with { BaseCommit = "HEAD" }), (project, task with { TaskStatus = "review" }) })
    Check((await gateway.CheckDocumentAsync(p, t, consent)).Error == "document_workspace_identity", "reject incorrect project/remote/owner/reservation/pin/status");
Check((await gateway.WriteDocumentAsync(project, task, title, new string('0', 64), consent)).Error == "invalid_document_evidence", "reject non-matching proposal hash before path access");
Check((await gateway.CheckDocumentAsync(project, task, consent)).Error == "document_workspace_path" && !Directory.Exists(source) && !Directory.Exists(data),
    "missing workspace is not created or searched");
if (args.Length == 3)
{
    Console.WriteLine($"PASS {pass} negative-only document gateway checks; no native working-tree/write acceptance attempted.");
    return;
}

string InvokeGit(string directory, params string[] arguments)
{
    var start = new ProcessStartInfo(gitExe) {
        WorkingDirectory = Path.GetDirectoryName(gitExe)!, UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8
    };
    foreach (var key in start.Environment.Keys.ToArray())
        if (key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase) || key.StartsWith("GCM_", StringComparison.OrdinalIgnoreCase)) start.Environment.Remove(key);
    start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
    start.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
    start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
    start.Environment["GIT_TERMINAL_PROMPT"] = "0";
    start.Environment["GIT_ALLOW_PROTOCOL"] = "";
    start.Environment["GIT_NO_LAZY_FETCH"] = "1";
    start.Environment["GIT_AUTHOR_DATE"] = "2026-12-27T12:00:00Z";
    start.Environment["GIT_COMMITTER_DATE"] = "2026-12-27T12:00:00Z";
    start.ArgumentList.Add("-C"); start.ArgumentList.Add(directory);
    foreach (var arg in arguments) start.ArgumentList.Add(arg);
    using var process = Process.Start(start) ?? throw new Exception("Disposable fixture Git start failed.");
    process.StandardInput.Close();
    var stdout = process.StandardOutput.ReadToEndAsync();
    var stderr = process.StandardError.ReadToEndAsync();
    if (!process.WaitForExit(25_000)) { process.Kill(entireProcessTree: true); throw new Exception("Disposable fixture Git timeout."); }
    if (process.ExitCode != 0) throw new Exception($"Disposable fixture Git failed: {arguments[0]}. No permission workaround or retry.");
    return stdout.GetAwaiter().GetResult();
}
string MakeIndependentRepository(string path)
{
    Directory.CreateDirectory(Path.Combine(path, "docs"));
    File.WriteAllText(Path.Combine(path, "README.md"), "Synthetic QA\n", new UTF8Encoding(false));
    File.WriteAllText(Path.Combine(path, ".gitignore"), "ignored.tmp\n", new UTF8Encoding(false));
    File.WriteAllText(Path.Combine(path, "docs", "existing.md"), "Existing tracked document\n", new UTF8Encoding(false));
    InvokeGit(path, "init", "--template=", "-b", "main");
    InvokeGit(path, "remote", "add", "origin", remote);
    InvokeGit(path, "add", "--", "README.md", ".gitignore", "docs/existing.md");
    InvokeGit(path, "-c", "user.name=Document QA", "-c", "user.email=qa@example.invalid", "-c", "commit.gpgsign=false", "commit", "-m", "Synthetic deterministic baseline");
    return InvokeGit(path, "rev-parse", "HEAD").Trim();
}
var baseCommit = MakeIndependentRepository(source);
Check(MakeIndependentRepository(copy) == baseCommit, "two independent native fixtures with exact pinned base (not clone acceptance)");
InvokeGit(copy, "switch", "--no-track", "-c", branch, baseCommit);
task = task with { BaseCommit = baseCommit };
var context = await gateway.CheckDocumentAsync(project, task, consent);
Check(context.Success && context.Error is null && context.Context!.Contains("No network or GitHub repository settings", StringComparison.Ordinal) &&
    !context.Context.Contains(root, StringComparison.OrdinalIgnoreCase), "verified context reports local facts only and no local paths");

void MoveAside(string file, string name) => File.Move(file, Path.Combine(root, name), overwrite: false);
var dirtySource = Path.Combine(source, "untracked.txt"); File.WriteAllText(dirtySource, "synthetic dirty source");
Check((await gateway.CheckDocumentAsync(project, task, consent)).Error == "document_source_not_clean_or_pinned", "dirty source baseline blocks proposal");
MoveAside(dirtySource, "dirty-source-witness.txt");
var dirtyCopy = Path.Combine(copy, "untracked.txt"); File.WriteAllText(dirtyCopy, "unexpected workspace change");
Check(!(await gateway.CheckDocumentAsync(project, task, consent)).Success && !(await gateway.WriteDocumentAsync(project, task, title, sha!, consent)).Success &&
    !File.Exists(destinationFile), "dirty workspace blocks proposal and apply");
MoveAside(dirtyCopy, "dirty-workspace-witness.txt");
var ignored = Path.Combine(copy, "ignored.tmp"); File.WriteAllText(ignored, "unexpected ignored file");
Check((await gateway.CheckDocumentAsync(project, task, consent)).Error == "document_workspace_dirty", "ignored unexpected workspace file blocks proposal");
MoveAside(ignored, "ignored-workspace-witness.txt");
InvokeGit(copy, "update-index", "--assume-unchanged", "README.md");
Check((await gateway.CheckDocumentAsync(project, task, consent)).Error == "document_index_changed", "assume-unchanged index flags refuse hidden tracked changes");
InvokeGit(copy, "update-index", "--no-assume-unchanged", "README.md");
InvokeGit(copy, "update-index", "--skip-worktree", "README.md");
Check((await gateway.CheckDocumentAsync(project, task, consent)).Error == "document_index_changed", "skip-worktree index flags refused");
InvokeGit(copy, "update-index", "--no-skip-worktree", "README.md");
File.WriteAllText(destinationFile, "pre-existing content");
Check(!(await gateway.WriteDocumentAsync(project, task, title, sha!, consent)).Success && File.ReadAllText(destinationFile) == "pre-existing content",
    "add-only target collision never overwrites");
MoveAside(destinationFile, "target-conflict-witness.txt");

string SourceWitness() => string.Join('\n', Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(path =>
    Path.GetRelativePath(source, path) + ":" + File.GetLastWriteTimeUtc(path).Ticks + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))));
var witness = SourceWitness();
var applied = await gateway.WriteDocumentAsync(project, task, title, sha!, consent);
Check(applied.Success && applied.Sha256 == sha && applied.Error is null && File.ReadAllBytes(destinationFile).SequenceEqual(bytes),
    "verified real add-only document write with exact bytes and SHA256");
Check(InvokeGit(copy, "status", "--porcelain=v1", "-z", "--untracked-files=all") == "?? " + EngineeringDocumentGateway.DocumentPath + "\0" &&
    InvokeGit(copy, "rev-parse", "HEAD").Trim() == baseCommit && InvokeGit(copy, "symbolic-ref", "--short", "HEAD").Trim() == branch,
    "only expected untracked document; no commit, no branch movement");
Check(SourceWitness() == witness, "source files and Git metadata untouched during apply");
Check(!(await gateway.WriteDocumentAsync(project, task, title, sha!, consent)).Success && File.ReadAllBytes(destinationFile).SequenceEqual(bytes),
    "repeated apply refuses existing document, no overwrite");
Console.WriteLine($"PASS {pass} document gateway contract groups, independent native fixtures only, no clone acceptance or GitHub network.");
