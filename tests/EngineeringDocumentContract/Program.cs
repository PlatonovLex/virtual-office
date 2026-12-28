using System.Diagnostics;
using System.Reflection;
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
const string title = "# GitHub publication policy\n\nProtect main; review pull requests; verify settings first.\r\nПроверить настройки.\n";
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
IConfiguration Configuration(bool workspace, bool document, bool? review = null, bool? publication = null) => new ConfigurationBuilder().AddInMemoryCollection(
    new Dictionary<string, string?> {
        ["VirtualOffice:Engineering:GitExecutable"] = gitExe,
        ["VirtualOffice:Engineering:AllowWorkspaceCreation"] = workspace.ToString(),
        ["VirtualOffice:Engineering:AllowDocumentEngineering"] = document.ToString(),
        ["VirtualOffice:Engineering:AllowDocumentReview"] = review?.ToString(),
        ["VirtualOffice:Engineering:AllowDocumentPublication"] = publication?.ToString()
    }).Build();
var config = Configuration(true, true, true);
var gateway = new EngineeringDocumentGateway(config, new GitRepositoryGateway(config), data);
var consent = CancellationToken.None;
Check(EngineeringDocumentGateway.TryDocumentBytes(title, out var bytes, out var sha) &&
    bytes.SequenceEqual(Encoding.UTF8.GetBytes(title)) && sha == Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
    "exact UTF-8 bytes and lowercase SHA256");
foreach (var content in new[] { "", "  ", new string('a', 20001), "\0bad", "\uFFFD", "\ud800", ("-----BEGIN " + "PRIVATE KEY-----"), "fake github_pat_sentinel" })
    Check(!EngineeringDocumentGateway.TryDocumentBytes(content, out _, out _), "reject empty/oversized/control/invalid/obvious-secret content");
var expanded = new string('я', 20_000);
Check(EngineeringDocumentGateway.TryDocumentBytes(expanded, out var expandedBytes, out var expandedSha) &&
    expandedBytes.SequenceEqual(Encoding.UTF8.GetBytes(expanded)) && expandedSha == Convert.ToHexStringLower(SHA256.HashData(expandedBytes)) &&
    !EngineeringDocumentGateway.TryInitialDocumentBytes(new string('a', 10001), out _, out _) &&
    EngineeringDocumentGateway.TryInitialDocumentBytes(new string('a', 10000), out _, out _),
    "expanded revision-only document bytes/hash and unchanged initial proposal bound");
Check((await gateway.WriteDocumentAsync(project, task, expanded, expandedSha!, consent)).Error == "invalid_document_evidence",
    "expanded revision evidence cannot be used for initial file write");
foreach (var (workspace, doc) in new[] { (false, false), (true, false), (false, true) })
{
    var settings = Configuration(workspace, doc, true, true);
    var disabled = new EngineeringDocumentGateway(settings, new GitRepositoryGateway(settings), data);
    Check(!disabled.Enabled && (await disabled.CheckDocumentAsync(project, task, consent)).Error == "document_engineering_disabled" &&
        (await disabled.WriteDocumentAsync(project, task, title, sha!, consent)).Error == "document_engineering_disabled", "both configuration opt-ins required");
    Check(!disabled.ReviewEnabled && (await disabled.CheckReviewAsync(project, task, title, sha!, consent)).Error == "document_review_disabled",
        "review cannot grant missing workspace/document opt-ins");
    Check(!disabled.PublicationEnabled && (await disabled.CommitForPublicationAsync(project, task, title, sha!, consent)).Error == "document_publication_disabled" &&
        (await disabled.PushPublicationAsync(project, task, title, sha!, new string('b', 40), consent)).Error == "document_publication_disabled",
        "publication cannot grant missing workspace/document opt-ins");
}
foreach (var enabled in new bool?[] { null, false })
{
    var settings = Configuration(true, true, true, enabled);
    var disabled = new EngineeringDocumentGateway(settings, new GitRepositoryGateway(settings), data);
    Check(disabled.Enabled && disabled.ReviewEnabled && !disabled.PublicationEnabled &&
        (await disabled.CommitForPublicationAsync(project, task, title, sha!, consent)).Error == "document_publication_disabled" &&
        (await disabled.PushPublicationAsync(project, task, title, sha!, new string('b', 40), consent)).Error == "document_publication_disabled",
        "review cannot grant publication authority; independent fail-closed opt-in");
}
var publicationConfig = Configuration(true, true, false, true);
var publisher = new EngineeringDocumentGateway(publicationConfig, new GitRepositoryGateway(publicationConfig), data);
Check(publisher.PublicationEnabled && !publisher.ReviewEnabled, "publication enabled independently of obsolete local review");
var testReview = task with { TaskStatus = "review" };
Check((await publisher.CommitForPublicationAsync(project with { RemoteUrl = "https://github.com/PlatonovLex/virtual-office.git" }, testReview, title, sha!, consent)).Error == "document_publication_remote_not_allowed" &&
    (await publisher.PushPublicationAsync(project with { RemoteUrl = "git@github.com:other-owner/virtual-office.git" }, testReview, title, sha!, new string('b', 40), consent)).Error == "document_publication_remote_not_allowed",
    "publication only on exact registered SSH project, never arbitrary/HTTPS remote");
Check((await publisher.CommitForPublicationAsync(project, testReview, title, new string('0', 64), consent)).Error == "invalid_document_evidence" &&
    (await publisher.PushPublicationAsync(project, testReview, title, sha!, "HEAD", consent)).Error == "invalid_document_evidence",
    "only exact document SHA and expected immutable commit allowed");

// Pure private command/parser tests use reflection: no production-injectable SSH
// command, fixture origin, environment variable, or real remote call is needed.
var taskRef = "refs/heads/" + branch;
var fixtureBase = new string('a', 40);
var fixtureCommit = new string('b', 40);
var refsMethod = typeof(GitRepositoryGateway).GetMethod("PublicationRefsArguments", BindingFlags.Static | BindingFlags.NonPublic)!;
var pushMethod = typeof(GitRepositoryGateway).GetMethod("PublicationPushArguments", BindingFlags.Static | BindingFlags.NonPublic)!;
var parseMethod = typeof(GitRepositoryGateway).GetMethod("TryPublicationRemoteRefs", BindingFlags.Static | BindingFlags.NonPublic)!;
Check(((string[])refsMethod.Invoke(null, [taskRef])!).SequenceEqual(new[] { "ls-remote", "--exit-code", "--refs", "--heads", "--", remote, "refs/heads/main", taskRef }),
    "SSH verification query is only the two fixed refs on the registered remote");
Check(((string[])pushMethod.Invoke(null, [taskRef, fixtureCommit])!).SequenceEqual(new[] { "push", "--porcelain", "--no-follow-tags", "--no-signed", "--recurse-submodules=no", "--", remote, fixtureCommit + ":" + taskRef }),
    "push plan has exactly one immutable SHA refspec to reserved branch; no force, main destination, tags or extra refspecs");
bool ParseRefs(string output, string? expectedBranch)
{
    object?[] input = [output, taskRef, null, null];
    return (bool)parseMethod.Invoke(null, input)! && (string?)input[2] == fixtureBase && (string?)input[3] == expectedBranch;
}
var mainRecord = fixtureBase + "\trefs/heads/main\n";
var taskRecord = fixtureCommit + "\t" + taskRef + "\n";
Check(ParseRefs(mainRecord, null) && ParseRefs(mainRecord + taskRecord, fixtureCommit) && ParseRefs((taskRecord + mainRecord).Replace("\n", "\r\n"), fixtureCommit),
    "remote parsing handles absent/exact task branch and unambiguous SHA evidence");
Check(!ParseRefs(mainRecord + mainRecord, null) && !ParseRefs(mainRecord + taskRecord + taskRecord, fixtureCommit) &&
    !ParseRefs(taskRecord, fixtureCommit) && !ParseRefs(mainRecord + fixtureCommit + "\trefs/heads/foreign\n", null) &&
    !ParseRefs(mainRecord.TrimEnd('\n'), null) && !ParseRefs(mainRecord + fixtureCommit.ToUpperInvariant() + "\t" + taskRef + "\n", fixtureCommit),
    "malformed, incomplete, duplicate, foreign and noncanonical remote refs refused");
var sshMethod = typeof(GitRepositoryGateway).GetMethod("PublicationSystemSshCommand", BindingFlags.Static | BindingFlags.NonPublic)!;
var ssh = (string?)sshMethod.Invoke(null, null);
Check(ssh is null || (ssh.Contains("/OpenSSH/ssh.exe\" -F NUL", StringComparison.OrdinalIgnoreCase) &&
    ssh.Contains("BatchMode=yes", StringComparison.Ordinal) && ssh.Contains("StrictHostKeyChecking=yes", StringComparison.Ordinal) &&
    ssh.Contains("UpdateHostKeys=no", StringComparison.Ordinal) && ssh.Contains("PermitLocalCommand=no", StringComparison.Ordinal)),
    "installed system SSH plan is batch/strict known hosts, or publication remains unavailable");
foreach (var enabled in new bool?[] { null, false })
{
    var settings = Configuration(true, true, enabled);
    var disabled = new EngineeringDocumentGateway(settings, new GitRepositoryGateway(settings), data);
    Check(disabled.Enabled && !disabled.ReviewEnabled && (await disabled.CheckReviewAsync(project, task, title, sha!, consent)).Error == "document_review_disabled",
        "review has an independent fail-closed opt-in");
}
foreach (var (p, t) in new[] {
    (project with { Id = "other" }, task), (project with { RemoteUrl = "git@github.com:other-owner/virtual-office.git" }, task),
    (project with { BaseBranch = "other" }, task), (project, task with { AssigneeId = "anna" }),
    (project, task with { WorkspaceAssigneeId = "anna" }), (project, task with { WorkspaceState = "blocked" }),
    (project, task with { WorkspaceId = "../unsafe" }), (project, task with { Branch = "main" }),
    (project, task with { BaseCommit = "HEAD" }), (project, task with { TaskStatus = "review" }) })
    Check((await gateway.CheckDocumentAsync(p, t, consent)).Error == "document_workspace_identity", "reject incorrect project/remote/owner/reservation/pin/status");
Check((await gateway.WriteDocumentAsync(project, task, title, new string('0', 64), consent)).Error == "invalid_document_evidence", "reject non-matching proposal hash before path access");
Check((await gateway.CheckReviewAsync(project, task with { TaskStatus = "review" }, title, new string('0', 64), consent)).Error == "invalid_document_evidence",
    "review rejects mismatched proposal hash before path access");
Check((await gateway.CheckReviewAsync(project, task, title, sha!, consent)).Error == "document_workspace_identity", "review requires exact Review status");
Check((await gateway.CheckReviewAsync(project, task with { TaskStatus = "done" }, title, sha!, consent)).Error == "document_workspace_identity", "review refuses completed tasks");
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

// V8.18: a distinct Foxy-owned task uses the same fixed one-file safety gates,
// not Victor's commit identity. This is an independent local native fixture, no push.
var foxyId = Guid.NewGuid().ToString("N"); var foxyWorkspace = Guid.NewGuid().ToString("N");
var foxyBranch = "vo/task-" + foxyId; var foxyCopy = Path.Combine(data,"engineering-workspaces",foxyWorkspace);
Check(MakeIndependentRepository(foxyCopy) == baseCommit,"Foxy separate pinned workspace");
InvokeGit(foxyCopy,"switch","--no-track","-c",foxyBranch,baseCommit);
var foxyTask = task with { TaskId=foxyId, WorkspaceId=foxyWorkspace, Branch=foxyBranch, AssigneeId="foxy", WorkspaceAssigneeId="foxy" };
var foxyBefore = SourceWitness();
Check((await gateway.CheckDocumentAsync(project,foxyTask,consent)).Success &&
    !(await gateway.CheckDocumentAsync(project,foxyTask with { WorkspaceAssigneeId="victor" },consent)).Success &&
    (await gateway.WriteDocumentAsync(project,foxyTask,title,sha!,consent)).Success,
    "Foxy proposal/apply accepts only matched owner and workspace");
var foxyReviewTask = foxyTask with { TaskStatus="review" };
var foxyCommit = await publisher.CommitForPublicationAsync(project,foxyReviewTask,title,sha!,consent);
Check(foxyCommit.Success && foxyCommit.CommitSha is not null &&
    InvokeGit(foxyCopy,"show","--no-patch","--format=%an%x00%ae%x00%cn%x00%ce",foxyCommit.CommitSha).TrimEnd('\r','\n') ==
        "Foxy (Virtual Office)\0foxy@virtual-office.invalid\0Foxy (Virtual Office)\0foxy@virtual-office.invalid",
    "Foxy exact local commit identity and one-file publication: " + foxyCommit.Error);
var foxyRevisionText = title + "\nPeer review correction.\n";
Check(EngineeringDocumentGateway.TryDocumentBytes(foxyRevisionText,out _,out var foxyRevisionSha),"Foxy correction evidence");
var foxyCommittedWitness = Witness(foxyCopy);
Check(!(await publisher.CheckRevisionAsync(project,foxyReviewTask with { AssigneeId="victor",WorkspaceAssigneeId="victor" },title,sha!,foxyCommit.CommitSha!,consent)).Success &&
    Witness(foxyCopy)==foxyCommittedWitness,
    "Foxy publication cannot be relabeled as Victor's before correction");
var foxyRevision = await publisher.CommitRevisionAsync(project,foxyReviewTask,title,sha!,foxyCommit.CommitSha!,foxyRevisionText,foxyRevisionSha!,consent);
Check(foxyRevision.Success && foxyRevision.CommitSha is not null &&
    InvokeGit(foxyCopy,"rev-list","--parents","-n","1",foxyRevision.CommitSha).Trim() == foxyRevision.CommitSha + " " + foxyCommit.CommitSha &&
    InvokeGit(foxyCopy,"show","--no-patch","--format=%an%x00%ae",foxyRevision.CommitSha).TrimEnd('\r','\n') == "Foxy (Virtual Office)\0foxy@virtual-office.invalid" &&
    SourceWitness()==foxyBefore,"Foxy same-author direct-child revision, source untouched: " + foxyRevision.Error);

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

string Witness(string directory) => string.Join('\n', Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(path =>
    Path.GetRelativePath(directory, path) + ":" + File.GetLastWriteTimeUtc(path).Ticks + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))));
string SourceWitness() => Witness(source);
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
var reviewTask = task with { TaskStatus = "review" };
var copyWitness = Witness(copy);
var review = await gateway.CheckReviewAsync(project, reviewTask, title, sha!, consent);
Check(gateway.ReviewEnabled && review.Success && review.Error is null && review.Context == title,
    "review receives exact saved proposal bytes from the actual untracked file, not a summary or sibling file");
Check(SourceWitness() == witness && Witness(copy) == copyWitness, "review makes no source/workspace file or metadata changes");

// A newer delivery changes the source. The reserved historical review must
// still read its exact pinned snapshot, not the current source working tree.
File.WriteAllText(Path.Combine(source, "README.md"), "New source delivery\n", new UTF8Encoding(false));
InvokeGit(source, "add", "--", "README.md");
InvokeGit(source, "-c", "user.name=Document QA", "-c", "user.email=qa@example.invalid", "-c", "commit.gpgsign=false", "commit", "-m", "Synthetic new delivery");
Check(InvokeGit(source, "rev-parse", "HEAD").Trim() != baseCommit, "fixture source advanced while workspace remains pinned");
File.WriteAllText(Path.Combine(source, "docs", "existing.md"), "Source-only work in progress\n", new UTF8Encoding(false));
File.WriteAllText(Path.Combine(source, "source-only.txt"), "Source-only untracked data\n", new UTF8Encoding(false));
InvokeGit(source, "add", "--", "docs/existing.md");
var latestSourceWitness = SourceWitness();
review = await gateway.CheckReviewAsync(project, reviewTask, title, sha!, consent);
Check(review.Success && review.Context == title && SourceWitness() == latestSourceWitness && Witness(copy) == copyWitness,
    "read-only review accepts historical pinned workspace while source HEAD/index/worktree advanced or dirty");
Check(!(await gateway.CheckDocumentAsync(project, task, consent)).Success && !(await gateway.WriteDocumentAsync(project, task, title, sha!, consent)).Success,
    "proposal/apply still reject dirty/advanced source; review opt-in grants no write authority");

File.WriteAllText(destinationFile, title.Replace("Protect", "Altered", StringComparison.Ordinal), new UTF8Encoding(false));
review = await gateway.CheckReviewAsync(project, reviewTask, title, sha!, consent);
Check(!review.Success && review.Error == "document_target_conflict" && review.Context is null,
    "same-length document tampering fails closed without leaking bytes");
File.WriteAllBytes(destinationFile, bytes);
MoveAside(destinationFile, "review-missing-witness.txt");
Check(!(await gateway.CheckReviewAsync(project, reviewTask, title, sha!, consent)).Success, "missing review document refuses context");
File.WriteAllBytes(destinationFile, bytes);
File.WriteAllText(dirtyCopy, "Unexpected review file");
Check((await gateway.CheckReviewAsync(project, reviewTask, title, sha!, consent)).Error == "document_workspace_dirty", "review refuses extra untracked file");
MoveAside(dirtyCopy, "review-extra-witness.txt");
File.WriteAllText(ignored, "Unexpected ignored review file");
Check((await gateway.CheckReviewAsync(project, reviewTask, title, sha!, consent)).Error == "document_workspace_dirty", "review refuses ignored extra file");
MoveAside(ignored, "review-ignored-witness.txt");
InvokeGit(copy, "update-index", "--assume-unchanged", "README.md");
Check((await gateway.CheckReviewAsync(project, reviewTask, title, sha!, consent)).Error == "document_index_changed", "review refuses concealed index flags");
InvokeGit(copy, "update-index", "--no-assume-unchanged", "README.md");
InvokeGit(copy, "update-index", "--skip-worktree", "README.md");
Check((await gateway.CheckReviewAsync(project, reviewTask, title, sha!, consent)).Error == "document_index_changed", "review also rejects skip-worktree flags");
InvokeGit(copy, "update-index", "--no-skip-worktree", "README.md");
InvokeGit(source, "remote", "set-url", "origin", "git@github.com:other-owner/virtual-office.git");
Check((await gateway.CheckReviewAsync(project, reviewTask, title, sha!, consent)).Error == "document_review_source_identity", "review rejects changed source origin even when pin matches");
InvokeGit(source, "remote", "set-url", "origin", remote);
InvokeGit(copy, "remote", "set-url", "origin", "git@github.com:other-owner/virtual-office.git");
Check(!(await gateway.CheckReviewAsync(project, reviewTask, title, sha!, consent)).Success, "review rejects changed workspace origin");
InvokeGit(copy, "remote", "set-url", "origin", remote);
InvokeGit(copy, "switch", "main");
Check(!(await gateway.CheckReviewAsync(project, reviewTask, title, sha!, consent)).Success, "review refuses wrong checked-out branch even at original commit");
InvokeGit(copy, "switch", branch);
Check((await gateway.CheckReviewAsync(project, reviewTask, title, sha!, consent)).Success, "verified pin and exact file remain reviewable after all fixture mutations restored");

// Publish ONLY the exact already-applied historical document. No CLI or provider
// request to GitHub; this suite never grants a production transport override.
var publicationWitness = SourceWitness();
var beforeCommit = Witness(copy);
Check(!(await publisher.CommitForPublicationAsync(project, task, title, sha!, consent)).Success && Witness(copy) == beforeCommit,
    "wrong task status prevents any publication mutation");
File.WriteAllText(destinationFile, title.Replace("Protect", "Altered", StringComparison.Ordinal), new UTF8Encoding(false));
var tamperedWitness = Witness(copy);
Check(!(await publisher.CommitForPublicationAsync(project, reviewTask, title, sha!, consent)).Success && Witness(copy) == tamperedWitness,
    "tampered applied bytes cannot be committed or rewritten");
File.WriteAllBytes(destinationFile, bytes);
File.WriteAllText(dirtyCopy, "Unexpected publication file");
var extraWitness = Witness(copy);
Check(!(await publisher.CommitForPublicationAsync(project, reviewTask, title, sha!, consent)).Success && Witness(copy) == extraWitness,
    "publication refuses extra workspace file before mutation");
MoveAside(dirtyCopy, "publication-extra-witness.txt");
InvokeGit(copy, "update-index", "--assume-unchanged", "README.md");
var flagWitness = Witness(copy);
Check(!(await publisher.CommitForPublicationAsync(project, reviewTask, title, sha!, consent)).Success && Witness(copy) == flagWitness,
    "publication refuses concealed index flags before mutation");
InvokeGit(copy, "update-index", "--no-assume-unchanged", "README.md");
Check(!(await publisher.PushPublicationAsync(project, reviewTask, title, sha!, fixtureCommit, consent)).Success,
    "push of a nonexistent uncommitted SHA fails before network");
var result = await publisher.CommitForPublicationAsync(project, reviewTask, title, sha!, consent);
Check(result.Success && result.Error is null && result.CommitSha is not null && result.CommitSha != baseCommit,
    "native local publication commit succeeds against historical pin: " + (result.Error ?? "none"));
var commit = result.CommitSha!;
Check(InvokeGit(copy, "rev-parse", "HEAD").Trim() == commit && InvokeGit(copy, "rev-list", "--parents", "-n", "1", "HEAD").Trim() == commit + " " + baseCommit &&
    InvokeGit(copy, "rev-parse", "main").Trim() == baseCommit && InvokeGit(copy, "symbolic-ref", "--short", "HEAD").Trim() == branch,
    "only reserved branch moved; exact single historical parent, local main unchanged");
Check(InvokeGit(copy, "diff-tree", "--no-commit-id", "--name-status", "-r", "-z", "HEAD") == "A\0" + EngineeringDocumentGateway.DocumentPath + "\0" &&
    InvokeGit(copy, "cat-file", "blob", "HEAD:" + EngineeringDocumentGateway.DocumentPath) == title && File.ReadAllBytes(destinationFile).SequenceEqual(bytes),
    "one exact added document in native Git tree, Unicode and mixed LF/CRLF preserved");
Check(InvokeGit(copy, "show", "--no-patch", "--format=%an%x00%ae%x00%cn%x00%ce", "HEAD").TrimEnd('\r', '\n') ==
    "Victor (Virtual Office)\0victor@virtual-office.invalid\0Victor (Virtual Office)\0victor@virtual-office.invalid",
    "transparent fixed service author and committer, no human identity attribution");
Check(InvokeGit(copy, "status", "--porcelain=v1", "-z", "--untracked-files=all") == "" && SourceWitness() == publicationWitness,
    "committed task workspace clean and dirty/advanced source files and metadata untouched");
var committedWitness = Witness(copy);
Check(!(await publisher.CommitForPublicationAsync(project, reviewTask, title, sha!, consent)).Success && Witness(copy) == committedWitness,
    "repeated local commit refuses mutation; never creates second commit");
File.WriteAllText(destinationFile, title.Replace("Protect", "Altered", StringComparison.Ordinal), new UTF8Encoding(false));
var postCommitTamper = Witness(copy);
Check(!(await publisher.PushPublicationAsync(project, reviewTask, title, sha!, commit, consent)).Success && Witness(copy) == postCommitTamper,
    "post-commit worktree tampering prevents any remote attempt or local repair");
File.WriteAllBytes(destinationFile, bytes);
Check(!(await publisher.PushPublicationAsync(project, reviewTask, title, new string('0', 64), commit, consent)).Success,
    "mismatched immutable approved document hash refuses push before network");

// V20 bounded first correction: exact original published commit remains immutable;
// new branch head is its direct child, modifies only the scoped document.
var oldSnapshot = Witness(copy);
var prior = await publisher.CheckRevisionAsync(project, reviewTask, title, sha!, commit, consent);
Check(prior.Success && prior.Context == title && Witness(copy) == oldSnapshot && SourceWitness() == publicationWitness,
    "revision preflight reads exact prior committed bytes without mutation");
var revisedTitle = title + "\n## Address review\r\nUse a verified authorized reviewer.\n" + new string('я', 10_806) + "\n";
Check(EngineeringDocumentGateway.TryDocumentBytes(revisedTitle, out var revisedBytes, out var revisedSha), "revision fixture exact bytes");
Check(!(await gateway.CheckRevisionAsync(project, reviewTask, title, sha!, commit, consent)).Success &&
    !(await gateway.CommitRevisionAsync(project, reviewTask, title, sha!, commit, revisedTitle, revisedSha!, consent)).Success &&
    !(await gateway.PushRevisionAsync(project, reviewTask, commit, revisedTitle, revisedSha!, fixtureCommit, consent)).Success,
    "revision requires publication opt-in for check, commit and push");
Check(!(await publisher.CommitRevisionAsync(project, reviewTask, title, sha!, commit, title, sha!, consent)).Success &&
    !(await publisher.CommitRevisionAsync(project, reviewTask, title, sha!, fixtureCommit, revisedTitle, revisedSha!, consent)).Success &&
    !(await publisher.CommitRevisionAsync(project, reviewTask, title, sha!, commit, revisedTitle, new string('0', 64), consent)).Success &&
    Witness(copy) == oldSnapshot, "unchanged proposal, stale parent or changed hash refuse mutation");
File.WriteAllText(dirtyCopy, "Unexpected revision file");
var revisionDirty = Witness(copy);
Check(!(await publisher.CheckRevisionAsync(project, reviewTask, title, sha!, commit, consent)).Success &&
    !(await publisher.CommitRevisionAsync(project, reviewTask, title, sha!, commit, revisedTitle, revisedSha!, consent)).Success &&
    Witness(copy) == revisionDirty, "extra workspace path blocks revision preflight/commit");
MoveAside(dirtyCopy, "revision-extra-witness.txt");
File.WriteAllText(destinationFile, "Tampered historical document", new UTF8Encoding(false));
var revisionTamper = Witness(copy);
Check(!(await publisher.CommitRevisionAsync(project, reviewTask, title, sha!, commit, revisedTitle, revisedSha!, consent)).Success &&
    Witness(copy) == revisionTamper, "edited historical bytes cannot be overwritten");
File.WriteAllBytes(destinationFile, bytes);
var revision = await publisher.CommitRevisionAsync(project, reviewTask, title, sha!, commit, revisedTitle, revisedSha!, consent);
Check(revision.Success && revision.CommitSha is not null && revision.CommitSha != commit, "local revision commit: " + revision.Error);
var newCommit = revision.CommitSha!;
Check(InvokeGit(copy, "rev-list", "--parents", "-n", "1", newCommit).Trim() == newCommit + " " + commit &&
    InvokeGit(copy, "rev-parse", "HEAD").Trim() == newCommit && InvokeGit(copy, "rev-parse", "main").Trim() == baseCommit &&
    InvokeGit(copy, "symbolic-ref", "--short", "HEAD").Trim() == branch, "new commit direct child of prior review head; branch/main preserved");
Check(InvokeGit(copy, "diff-tree", "--no-commit-id", "--name-status", "-r", "-z", commit, newCommit) == "M\0" + EngineeringDocumentGateway.DocumentPath + "\0" &&
    InvokeGit(copy, "diff-tree", "--no-commit-id", "--name-status", "-r", "-z", baseCommit, newCommit) == "A\0" + EngineeringDocumentGateway.DocumentPath + "\0" &&
    InvokeGit(copy, "cat-file", "blob", commit + ":" + EngineeringDocumentGateway.DocumentPath) == title &&
    InvokeGit(copy, "cat-file", "blob", newCommit + ":" + EngineeringDocumentGateway.DocumentPath) == revisedTitle &&
    File.ReadAllBytes(destinationFile).SequenceEqual(revisedBytes), "exact old/new blobs, one scoped change, original history intact");
Check(InvokeGit(copy, "status", "--porcelain=v1", "-z", "--untracked-files=all") == "" && SourceWitness() == publicationWitness,
    "revision worktree clean, source unchanged");
var revisedWitness = Witness(copy);
Check(!(await publisher.CommitRevisionAsync(project, reviewTask, title, sha!, commit, revisedTitle, revisedSha!, consent)).Success &&
    Witness(copy) == revisedWitness, "replay cannot generate another commit");
Check(!(await publisher.PushRevisionAsync(project, reviewTask, baseCommit, revisedTitle, revisedSha!, newCommit, consent)).Success &&
    !(await publisher.PushRevisionAsync(project, reviewTask, fixtureCommit, revisedTitle, revisedSha!, newCommit, consent)).Success &&
    !(await publisher.PushRevisionAsync(project, reviewTask, commit, revisedTitle, new string('0', 64), newCommit, consent)).Success &&
    Witness(copy) == revisedWitness, "invalid revision push parent/hash blocks before network");

// V21: the actual second correction requires the full chronological chain,
// not a guessed parent or merely the previously reviewed file's bytes.
EngineeringRevisionCommitEvidence[] history = [new(commit, sha!, title), new(newCommit, revisedSha!, revisedTitle)];
var thirdTitle = revisedTitle + "\nSecond bounded correction.\n";
Check(EngineeringDocumentGateway.TryDocumentBytes(thirdTitle, out var thirdBytes, out var thirdSha), "third revision bytes");
var historyRead = await publisher.CheckRevisionAsync(project, reviewTask, revisedTitle, revisedSha!, newCommit, history, consent);
Check(historyRead.Success && historyRead.Context == revisedTitle && Witness(copy) == revisedWitness,
    "complete two-commit history verifies read-only after revision");
Check(!(await publisher.CheckRevisionAsync(project, reviewTask, revisedTitle, revisedSha!, newCommit, consent)).Success,
    "old first-revision signature cannot bypass the full-history gate");
// An independently valid SHA/content pair for an older commit is insufficient.
EngineeringRevisionCommitEvidence[][] falseChains =
[
    [],
    [history[1]],
    [history[1], history[0]],
    [history[0], history[0], history[1]],
    [history[0] with { DocumentSha256 = thirdSha!, Content = thirdTitle }, history[1]],
    [history[0] with { CommitSha = fixtureCommit }, history[1]],
    [history[0], history[1] with { DocumentSha256 = sha! }]
];
foreach (var falseChain in falseChains)
{
    Check(!(await publisher.CheckRevisionAsync(project, reviewTask, revisedTitle, revisedSha!, newCommit, falseChain, consent)).Success &&
        !(await publisher.CommitRevisionAsync(project, reviewTask, revisedTitle, revisedSha!, newCommit, thirdTitle, thirdSha!, falseChain, consent)).Success &&
        Witness(copy) == revisedWitness,
        "incomplete, reversed, duplicated, forged or SHA-mismatching history fails before local mutation");
}
Check(!(await publisher.PushRevisionAsync(project, reviewTask, commit, revisedTitle, revisedSha!, newCommit,
        [history[0] with { DocumentSha256 = thirdSha!, Content = thirdTitle }], consent)).Success &&
    Witness(copy) == revisedWitness, "forged previous content blocks push before network");
var secondCorrection = await publisher.CommitRevisionAsync(project, reviewTask, revisedTitle, revisedSha!, newCommit, thirdTitle, thirdSha!, history, consent);
Check(secondCorrection.Success && secondCorrection.CommitSha is not null, "second correction commits on exact complete history: " + secondCorrection.Error);
var thirdCommit = secondCorrection.CommitSha!;
Check(InvokeGit(copy, "rev-list", "--parents", "-n", "1", thirdCommit).Trim() == thirdCommit + " " + newCommit &&
    InvokeGit(copy, "rev-parse", "main").Trim() == baseCommit &&
    InvokeGit(copy, "diff-tree", "--no-commit-id", "--name-status", "-r", "-z", newCommit, thirdCommit) == "M\0" + EngineeringDocumentGateway.DocumentPath + "\0" &&
    File.ReadAllBytes(destinationFile).SequenceEqual(thirdBytes) && SourceWitness() == publicationWitness,
    "second correction is sole document direct child, pinned main and original source unchanged");
EngineeringRevisionCommitEvidence[] thirdHistory = [.. history, new(thirdCommit, thirdSha!, thirdTitle)];
var thirdWitness = Witness(copy);
Check((await publisher.CheckRevisionAsync(project, reviewTask, thirdTitle, thirdSha!, thirdCommit, thirdHistory, consent)).Success &&
    !(await publisher.CommitRevisionAsync(project, reviewTask, revisedTitle, revisedSha!, newCommit, thirdTitle, thirdSha!, history, consent)).Success &&
    !(await publisher.PushRevisionAsync(project, reviewTask, newCommit, thirdTitle, thirdSha!, thirdCommit,
        [history[1]], consent)).Success &&
    Witness(copy) == thirdWitness,
    "third-head read succeeds, stale replay and skipped original-parent push fail closed before network");
Console.WriteLine($"PASS {pass} document gateway contract groups, independent native fixtures only, no clone acceptance or GitHub network.");
