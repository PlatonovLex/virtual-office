using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using VirtualOffice.Api;

// Independent synthetic source and task Git repositories only. No real DB, remote,
// application workspace, model, system credentials or network command is used.
if (args.Length != 2) throw new ArgumentException("Expected disposable QA directory and installed Git executable.");
var root = Path.GetFullPath(args[0]);
if (!Directory.Exists(root) || !Path.GetFileName(root).StartsWith("code-gateway-", StringComparison.Ordinal) ||
    Path.GetFileName(Path.GetDirectoryName(root)) != ".runs" || Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(root))) != "qa")
    throw new ArgumentException("Expected fresh qa/.runs/code-gateway-*.");
for (var dir = new DirectoryInfo(root); dir is not null; dir = dir.Parent)
    if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) throw new ArgumentException("Reparse fixture path.");
var executable = Path.GetFullPath(args[1]);
if (!File.Exists(executable) || Path.GetFileName(executable) != (OperatingSystem.IsWindows() ? "git.exe" : "git"))
    throw new ArgumentException("Expected installed Git executable.");

const string remote = "git@github.com:PlatonovLex/virtual-office.git";
const string original = "export const value = 1;\n";
const string replacement = "export const value = 2;\n// exact UTF-8: \u00e9\n";
const string add = "export const helper = () => 3;\n";
const string sourcePath = "frontend/feature.mjs";
const string newPath = "frontend/helper.mjs";
var pass = 0;
void Check(bool ok, string label)
{
    if (!ok) throw new Exception("FAIL " + label);
    pass++; Console.WriteLine("PASS " + label);
}
string Sha(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
var baseline = new[] { new EngineeringCodeBaseline(newPath, null, null), new(sourcePath, Sha(original), original) };
var proposal = JsonSerializer.Serialize(new { changes = new[] { new { path = sourcePath, content = replacement }, new { path = newPath, content = add } } });
Check(EngineeringCodeGateway.ValidBaselines(baseline) && EngineeringCodeGateway.TryParseProposal(proposal, baseline, out var parsed) &&
    parsed is { Length: 2 } && parsed[0] == new EngineeringCodeChange(sourcePath, Sha(original), replacement, Sha(replacement)) &&
    parsed[1] == new EngineeringCodeChange(newPath, null, add, Sha(add)), "exact ordered UTF-8 preimage/postimage SHA-256 and new file");
_ = EngineeringCodeGateway.TryParseProposal(proposal, baseline, out var changes);
Check(EngineeringCodeGateway.ValidBaselines([new EngineeringCodeBaseline("frontend/empty.js", Sha(""), "")]), "empty baseline is present, not absent");
foreach (var bad in new[]
{
    "../frontend/evil.js", "frontend/../evil.js", "frontend\\evil.js", "C:/frontend/evil.js", "frontend//foobar.js", "Frontend/file.js",
    "frontend/file.JS", "frontend/.git/file.js", "frontend/data/file.js", "frontend/credentials.js", "frontend/build/file.js", "frontend/file.js ",
    "frontend/file.csproj", "frontend/CON.cs", "frontend/AUX.js", "frontend/LPT1.js", "backend/file.js:secret", "frontend/FILE~1.JS", "frontend/.env.js",
    "frontend/appsettings.js", "frontend/privatekey.js", "frontend/scripts/build.py", "docs/not-code.js", "frontend/aa..bb.js",
    "frontend/UserSecrets.js", "backend/password-cache/values.cs"
}) Check(!EngineeringCodeGateway.ValidPaths([bad]), "reject ambiguous, private, or unsupported path");
Check(!EngineeringCodeGateway.ValidPaths([sourcePath, sourcePath]) && !EngineeringCodeGateway.ValidPaths([sourcePath, "frontend/FEATURE.mjs"]) &&
    !EngineeringCodeGateway.ValidPaths(["frontend/Sub/a.js", "frontend/sub/b.js"]) &&
    !EngineeringCodeGateway.ValidPaths(["frontend/file.js", "frontend/file.js/nested.js"]) && !EngineeringCodeGateway.ValidPaths([]) &&
    !EngineeringCodeGateway.ValidPaths(["frontend/a.js", "frontend/b.js", "frontend/c.js", "frontend/d.js", "frontend/e.js"]), "case/prefix collisions and scope bound");
foreach (var bad in new[]
{
    "{}", "{\"changes\":[]}", "{\"changes\":[],\"changes\":[]}", "{\"changes\":[{\"path\":\"frontend/feature.mjs\",\"content\":\"x\",\"by\":\"owner\"}]}",
    "{\"changes\":[{\"path\":\"frontend/feature.mjs\",\"path\":\"frontend/feature.mjs\",\"content\":\"x\"}]}",
    "{\"changes\":[{\"path\":\"frontend/feature.mjs\",\"content\":null}]}",
    "{\"changes\":[{\"path\":\"frontend/feature.mjs\",\"content\":\"x\"},{\"path\":\"frontend/feature.mjs\",\"content\":\"y\"}]}",
    "{\"changes\":[{\"path\":\"frontend/FEATURE.mjs\",\"content\":\"x\"}]}", "{\"changes\":[{\"path\":\"frontend/outside.mjs\",\"content\":\"x\"}]}",
    JsonSerializer.Serialize(new { changes = new[] { new { path = sourcePath, content = original } } }),
    JsonSerializer.Serialize(new { changes = new[] { new { path = sourcePath, content = original.Replace("\n", "\r\n") } } }),
    JsonSerializer.Serialize(new { changes = new[] { new { path = sourcePath, content = "\0" } } }),
    JsonSerializer.Serialize(new { changes = new[] { new { path = sourcePath, content = "ghp_" + "obvious-sentinel" } } }),
    JsonSerializer.Serialize(new { changes = new[] { new { path = sourcePath, content = new string('x', 6001) }, new { path = newPath, content = new string('x', 6000) } } }),
    "{\"changes\":[{\"path\":\"frontend/feature.mjs\",\"content\":\"\\ud800\"}]}"
}) Check(!EngineeringCodeGateway.TryParseProposal(bad, baseline, out _), "reject invalid/out-of-scope/secret/unchanged/bounded proposal");
Check(!EngineeringCodeGateway.ValidBaselines([new(sourcePath, Sha(original), replacement)]) &&
    !EngineeringCodeGateway.ValidBaselines([new(sourcePath, Sha(original), null)]) &&
    !EngineeringCodeGateway.ValidChanges(baseline, [changes![0] with { Sha256 = Sha(add) }]), "reject forged hashes or ambiguous absence");

IConfiguration Configuration(bool workspace, bool document, bool? code) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
{
    ["VirtualOffice:Engineering:GitExecutable"] = executable,
    ["VirtualOffice:Engineering:AllowWorkspaceCreation"] = workspace.ToString(),
    ["VirtualOffice:Engineering:AllowDocumentEngineering"] = document.ToString(),
    ["VirtualOffice:Engineering:AllowScopedCodeEngineering"] = code?.ToString()
}).Build();
var source = Path.Combine(root, "source");
var data = Path.Combine(root, "data");
var taskId = Guid.NewGuid().ToString("N");
var workspaceId = Guid.NewGuid().ToString("N");
var branch = "vo/task-" + taskId;
var copy = Path.Combine(data, "engineering-workspaces", workspaceId);
var project = new EngineeringProject("virtual-office", "Disposable code QA", source, remote, "main");
var task = new EngineeringTaskView(taskId, project.Id, "victor", "backlog", "ready", workspaceId, "victor", branch, new string('a', 40), null);
foreach (var (workspace, doc, code) in new[] { (false, true, (bool?)true), (true, false, true), (true, true, false), (true, true, null) })
{
    var cfg = Configuration(workspace, doc, code);
    var disabled = new EngineeringCodeGateway(cfg, new GitRepositoryGateway(cfg), data);
    Check(!disabled.Enabled && (await disabled.CheckAsync(project, task, [sourcePath], default)).Error == "code_engineering_disabled" &&
        (await disabled.ApplyAsync(project, task, baseline, changes!, default)).Error == "code_engineering_disabled", "three explicit opt-ins required");
}
var configuration = Configuration(true, true, true);
var gateway = new EngineeringCodeGateway(configuration, new GitRepositoryGateway(configuration), data);
var scope = new[] { newPath, sourcePath };
Check((await gateway.CheckAsync(project, task, scope, default)).Error == "code_workspace_path" && !Directory.Exists(data), "missing workspace not created");
Check((await gateway.CheckAsync(project, task with { WorkspaceAssigneeId = "steve" }, scope, default)).Error == "code_workspace_identity", "reserved owner strict");

string Git(string directory, params string[] args)
{
    var start = new ProcessStartInfo(executable)
    {
        WorkingDirectory = Path.GetDirectoryName(executable)!, UseShellExecute = false, CreateNoWindow = true,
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
    foreach (var arg in args) start.ArgumentList.Add(arg);
    using var process = Process.Start(start)!;
    var stdout = process.StandardOutput.ReadToEndAsync();
    var stderr = process.StandardError.ReadToEndAsync();
    process.StandardInput.Close();
    if (!process.WaitForExit(15000)) { process.Kill(entireProcessTree: true); throw new Exception("Synthetic Git deadline."); }
    Task.WaitAll(stdout, stderr);
    if (process.ExitCode != 0) throw new Exception("Synthetic Git failed: " + args[0] + ": " + stderr.Result);
    return stdout.Result;
}
void Write(string directory, string path, string content) => File.WriteAllText(Path.Combine(directory, path.Replace('/', Path.DirectorySeparatorChar)), content, new UTF8Encoding(false));
void Init(string directory)
{
    Directory.CreateDirectory(directory);
    Directory.CreateDirectory(Path.Combine(directory, "frontend"));
    Write(directory, sourcePath, original);
    Write(directory, "frontend/other.js", "const unchanged = true;\n");
    Write(directory, ".gitignore", "frontend/ignored.js\n");
    Git(directory, "init", "--template=", "-b", "main");
    Git(directory, "config", "user.name", "Disposable QA");
    Git(directory, "config", "user.email", "qa@virtual-office.invalid");
    Git(directory, "config", "core.autocrlf", "false");
    Git(directory, "remote", "add", "origin", remote);
    Git(directory, "add", "--", ".");
    Git(directory, "commit", "-m", "Synthetic baseline");
}
Init(source); Init(copy);
var syncRepo=Path.Combine(root,"sync");
Init(syncRepo);
var repository=new GitRepositoryGateway(configuration);
var syncProject=project with {RepositoryPath=syncRepo};
var syncBase=Git(syncRepo,"rev-parse","HEAD").Trim();
var catalog=await repository.BacklogSourcesAsync(syncProject,syncBase,default);
Check(catalog?.Inventory=="frontend/other.js","source inventory is built from validated Git blobs");
Git(syncRepo,"switch","-c","vo/fixture");
Write(syncRepo,sourcePath,replacement);
Write(syncRepo,newPath,add);
Git(syncRepo,"add","--",sourcePath,newPath);
Git(syncRepo,"commit","-m","fixture");
var syncHead=Git(syncRepo,"rev-parse","HEAD").Trim();
var syncTree=Git(syncRepo,"rev-parse","HEAD^{tree}").Trim();
var syncTarget=Git(syncRepo,"commit-tree",syncTree,"-p",syncBase,"-p",syncHead,"-m","test merge").Trim();
Git(syncRepo,"switch","main");
Git(syncRepo,"update-ref","refs/remotes/origin/main",syncTarget);
var readConfig=typeof(GitRepositoryGateway).GetMethod("InspectCloneSourceAsync",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
var localConfig=await (Task<string?>)readConfig.Invoke(repository,[executable,Path.Combine(syncRepo,".git"),CancellationToken.None])!;
Task<bool> FF(string sha)=>repository.FastForwardBacklogAsync(syncProject,syncBase,syncTarget,sha,baseline,changes!,localConfig!,default);
Write(syncRepo,"frontend/other.js","unrelated");
Check(!await FF(syncHead) && Git(syncRepo,"rev-parse","HEAD").Trim()==syncBase,"dirty source preserved");
Write(syncRepo,"frontend/other.js","const unchanged = true;\n");
Check(!await FF(syncTarget) && Git(syncRepo,"rev-parse","HEAD").Trim()==syncBase,"mismatched merge proof rejected");
Check(await FF(syncHead) && await FF(syncHead) && Git(syncRepo,"rev-parse","HEAD").Trim()==syncTarget,
    "verified clean fast forward and read-only recovery after synchronization");
var pin = Git(source, "rev-parse", "HEAD").Trim();
Check(Git(copy, "rev-parse", "HEAD").Trim() == pin, "independent identical pinned Git fixtures");
Git(copy, "switch", "-c", branch);
task = task with { BaseCommit = pin };
var check = await gateway.CheckAsync(project, task, scope, default);
Check(check.Success && check.Files!.SequenceEqual(baseline), "real Git scoped snapshot ordered, exact tracked baseline plus absent path: " + check.Error);
Check((await gateway.CheckAsync(project, task with { AssigneeId = "foxy", WorkspaceAssigneeId = "foxy" }, scope, default)).Success,
    "Foxy and Victor use same gateway contract with bound owner");
Check(!(await gateway.CheckAsync(project, task, ["frontend/Feature.mjs"], default)).Success &&
    !(await gateway.CheckAsync(project, task, ["frontend/ignored.js"], default)).Success &&
    !(await gateway.CheckAsync(project, task, ["frontend/missing/new.js"], default)).Success, "case collision, ignored target or missing parent refused");
Write(source, sourcePath, replacement);
Check(!(await gateway.CheckAsync(project, task, scope, default)).Success, "dirty source refused; no proposal from stale baseline");
Write(source, sourcePath, original);
Write(copy, "frontend/other.js", "dirty\n");
Check(!(await gateway.ApplyAsync(project, task, baseline, changes!, default)).Success && !File.Exists(Path.Combine(copy, newPath)), "unrelated dirty path blocks before any apply");
Write(copy, "frontend/other.js", "const unchanged = true;\n");
Git(copy, "update-index", "--assume-unchanged", "--", sourcePath);
Check(!(await gateway.ApplyAsync(project, task, baseline, changes!, default)).Success && !File.Exists(Path.Combine(copy, newPath)), "hidden index flag refused");
Git(copy, "update-index", "--no-assume-unchanged", "--", sourcePath);
var wrongBaseline = new[] { baseline[0], baseline[1] with { Content = replacement, BeforeSha256 = Sha(replacement) } };
var wrongChanges = new[] { changes![0] with { BeforeSha256 = Sha(replacement), Content = add, Sha256 = Sha(add) }, changes[1] };
Check(!(await gateway.ApplyAsync(project, task, wrongBaseline, wrongChanges, default)).Success && !File.Exists(Path.Combine(copy, newPath)), "wrong baseline snapshot refused before any write");
var indexBefore = Git(copy, "ls-files", "--stage", "-z");
var result = await gateway.ApplyAsync(project, task, baseline, changes, default);
Check(result.Success, "real Git scoped modified + added file application: " + result.Error);
Check(File.ReadAllBytes(Path.Combine(copy, sourcePath)).SequenceEqual(Encoding.UTF8.GetBytes(replacement)) &&
    File.ReadAllBytes(Path.Combine(copy, newPath)).SequenceEqual(Encoding.UTF8.GetBytes(add)), "exact resulting UTF-8 bytes");
Check(Git(copy, "ls-files", "--stage", "-z") == indexBefore && Git(copy, "rev-parse", "HEAD").Trim() == pin &&
    Git(copy, "status", "--porcelain=v1", "-z") == " M " + sourcePath + "\0?? " + newPath + "\0", "exact worktree delta, index and head unchanged");
Check(Git(source, "status", "--porcelain=v1", "-z") == "" && File.ReadAllText(Path.Combine(source, sourcePath)) == original &&
    !File.Exists(Path.Combine(source, newPath)), "source unchanged; no replay or publication");
Check(!(await gateway.ApplyAsync(project, task, baseline, changes, default)).Success, "post-apply replay refused at filesystem boundary");

// The publication contract commits synthetic source only to this disposable copy.
// No successful push is reachable here, even if GitHub credentials exist.
var git = new GitRepositoryGateway(configuration);
var author = task with { AssigneeId = "foxy", WorkspaceAssigneeId = "foxy", TaskStatus = "in_progress" };
Check(!gateway.PublicationEnabled, "code publication opt-in defaults off");
Check(!(await git.CommitCodeForPublicationAsync(project, task, data, baseline, changes, default)).Success &&
    !(await git.CommitCodeForPublicationAsync(project with { RemoteUrl = "https://example.invalid/app" }, author, data, baseline, changes, default)).Success &&
    !(await git.CommitCodeForPublicationAsync(project, author, data, baseline, [changes[0] with { Sha256 = Sha(add) }], default)).Success,
    "wrong task status, project remote and invalid proposal cannot write");
Write(copy, sourcePath, "// tamper\n");
Check(!(await git.CommitCodeForPublicationAsync(project, author, data, baseline, changes, default)).Success &&
    Git(copy, "ls-files", "--stage", "-z") == indexBefore && Git(copy, "rev-parse", "HEAD").Trim() == pin, "tampered scoped bytes refused before staging");
Write(copy, sourcePath, replacement);
Write(copy, "frontend/unrelated.js", "extra\n");
Check(!(await git.CommitCodeForPublicationAsync(project, author, data, baseline, changes, default)).Success &&
    Git(copy, "ls-files", "--stage", "-z") == indexBefore, "unrelated task delta refused before staging");
File.Delete(Path.Combine(copy, "frontend", "unrelated.js"));
Write(source, sourcePath, "changed in source\n");
Check(!(await git.CommitCodeForPublicationAsync(project, author, data, baseline, changes, default)).Success, "scoped source drift blocks publication");
Write(source, sourcePath, original);
Write(source, "frontend/other.js", "// unrelated local edits\n");
var committed = await git.CommitCodeForPublicationAsync(project, author, data, baseline, changes, default);
Check(committed.Success && committed.CommitSha is { Length: 40 } && committed.CommitSha != pin,
    "pinned multi-file Git commit with unrelated unstaged source edits: " + committed.Error);
var commit = committed.CommitSha!;
Check(Git(copy, "rev-list", "--parents", "-n", "1", "HEAD").Trim() == commit + " " + pin &&
    Git(copy, "rev-parse", "main").Trim() == pin && Git(copy, "symbolic-ref", "--short", "HEAD").Trim() == branch &&
    Git(copy, "status", "--porcelain=v1", "-z") == "" &&
    Git(copy, "diff", "--name-status", "--no-renames", "-z", pin, commit) == "M\0" + sourcePath + "\0A\0" + newPath + "\0",
    "single parent, reserved ref only, clean Git state and exact paths");
Check(Git(copy, "show", "--no-notes", "-s", "--format=%an|%ae|%cn|%ce", commit).Trim() ==
    "Foxy (Virtual Office)|foxy@virtual-office.invalid|Foxy (Virtual Office)|foxy@virtual-office.invalid" &&
    Git(copy, "show", commit + ":" + sourcePath) == replacement && Git(copy, "show", commit + ":" + newPath) == add &&
    Git(copy, "show", commit + ":frontend/other.js") == "const unchanged = true;\n", "controlled identity and exact committed bytes, no source drift included");
Check(Git(source, "rev-parse", "HEAD").Trim() == pin && Git(source, "ls-files", "--stage", "-z") == indexBefore &&
    File.ReadAllText(Path.Combine(source, "frontend", "other.js")) == "// unrelated local edits\n" &&
    !File.Exists(Path.Combine(source, newPath)), "source checkout, local edits and index preserved");
Check(!(await git.CommitCodeForPublicationAsync(project, author, data, baseline, changes, default)).Success &&
    Git(copy, "rev-parse", "HEAD").Trim() == commit, "replay does not commit again");
Check((await git.PushCodePublicationAsync(project, author, data, baseline, changes, pin, default)).Error == "code_publication_invalid_evidence",
    "pushing main refused before any transport");

// Correction history is local only. Every PushRevisionAsync below must reject
// its arguments before network access. No valid credentials or live refs are used.
var enabled = Configuration(true, true, true);
enabled["VirtualOffice:Engineering:AllowScopedCodePublication"] = "true";
var revisions = new EngineeringCodeGateway(enabled, git, data);
EngineeringCodeView Version(EngineeringCodeChange[] delta, string? head = null) =>
    new(taskId, "fixture", workspaceId, "run", "applied", baseline, delta, OfficeStore.CodeHash(baseline, delta),
        null, "created", "updated", "applied", "foxy", "victor",
        Publication: head is null ? null : new("published", head, 11, "https://github.com/PlatonovLex/virtual-office/pull/11", null));
var current = Version(changes, commit);
const string correction = "export const value = 4;\n";
var next = Version([changes[0] with { Content = correction, Sha256 = Sha(correction) }, changes[1]]);
Check(!(await gateway.ReviseAsync(project, author, current, next, [commit], default)).Success &&
    !(await gateway.PushRevisionAsync(project, author, next, [commit], pin, default)).Success,
    "revision needs explicit code publication opt-in");
foreach (string[] history in new string[][] { [], [pin], [commit, commit], ["main"], [new('a',40), new('b',40), new('c',40), commit] })
    Check(!(await revisions.ReviseAsync(project, author, current, next, history, default)).Success,
        "empty, invalid, duplicated and excessive revision chains blocked");
foreach (var invalid in new[] {next with { WorkspaceId = "other" }, next with { TaskId = "foreign" },
    next with { ReviewerId = "foxy" }, next with { AuthorId = "victor" }, next with { ProposalSha256 = Sha("mismatch") },
    next with { Publication = current.Publication }, next with { Status = "proposal_ready" },
    Version(changes), Version([next.Changes![0]]), Version([changes[0] with { Content = add, Sha256 = Sha(correction) }, changes[1]])})
    Check(!(await revisions.ReviseAsync(project, author, current, invalid, [commit], default)).Success,
        "wrong identity, stale evidence, no-op and partial cumulative revision blocked");
Check(!(await revisions.ReviseAsync(project, author, current, next, [new('b',40),commit], default)).Success &&
    !(await revisions.ReviseAsync(project, author, current with { ProposalSha256 = Sha("tamper") }, next, [commit], default)).Success &&
    Git(copy, "rev-parse", "HEAD").Trim() == commit && Git(copy,"status","--porcelain=v1","-z") == "",
    "history cannot invent an earlier commit or replace the prior digest");
Write(copy, sourcePath, "unapproved edited bytes\n");
Check(!(await revisions.ReviseAsync(project, author, current, next, [commit], default)).Success &&
    File.ReadAllText(Path.Combine(copy, sourcePath)) == "unapproved edited bytes\n" &&
    Git(copy, "rev-parse", "HEAD").Trim() == commit, "dirty workspace blocks correction without overwriting edits");
Write(copy, sourcePath, replacement);
Check(!(await revisions.PushRevisionAsync(project, author, next, [commit], commit, default)).Success &&
    !(await revisions.PushRevisionAsync(project, author, next, [commit], pin, default)).Success &&
    !(await revisions.PushRevisionAsync(project with { RemoteUrl = "https://example.invalid/app" }, author, next,
        [commit], new('a',40), default)).Success, "revision rejects prior SHA, main and unregistered remote without network");

var lineage = new List<string> { commit };
for (var round = 1; round <= 3; round++)
{
    var prior = lineage[^1];
    var revised = await revisions.ReviseAsync(project, author, current, next, lineage.ToArray(), default);
    Check(revised.Success && revised.CommitSha is { Length: 40 } && !lineage.Contains(revised.CommitSha) &&
        Git(copy, "rev-list", "--parents", "-n", "1", "HEAD").Trim() == revised.CommitSha + " " + prior &&
        Git(copy, "symbolic-ref", "--short", "HEAD").Trim() == branch && Git(copy, "rev-parse", "main").Trim() == pin &&
        Git(copy, "status", "--porcelain=v1", "-z") == "", $"revision {round} made one clean direct child: " + revised.Error);
    Check(Git(copy, "show", "-s", "--format=%an|%cn|%s", "HEAD").Trim() ==
        "Foxy (Virtual Office)|Foxy (Virtual Office)|fix: address peer review for Virtual Office task " + taskId &&
        Git(copy, "diff", "--name-only", "-z", prior, "HEAD") == (round == 1 ? sourcePath : newPath) + "\0" &&
        next.Changes!.All(file => Git(copy,"show","HEAD:"+file.Path)==file.Content) &&
        Git(copy, "diff", "--name-status", "--no-renames", "-z", pin, "HEAD") == "M\0" + sourcePath + "\0A\0" + newPath + "\0",
        $"round {round} keeps original author, exact delta and cumulative changes including the added file");
    lineage.Add(revised.CommitSha!);
    current = Version(next.Changes!, revised.CommitSha);
    var updatedHelper = $"export const helper = () => {round+10};\n";
    next = Version([current.Changes![0], current.Changes[1] with { Content = updatedHelper, Sha256 = Sha(updatedHelper) }]);
}
Check(!(await revisions.ReviseAsync(project, author, current, next, lineage.ToArray(), default)).Success &&
    Git(copy, "rev-parse", "HEAD").Trim() == lineage[^1] && Git(source, "rev-parse", "HEAD").Trim() == pin &&
    Git(source, "ls-files", "--stage", "-z") == indexBefore &&
    File.ReadAllText(Path.Combine(source, "frontend", "other.js")) == "// unrelated local edits\n" &&
    File.ReadAllText(Path.Combine(source, sourcePath)) == original && !File.Exists(Path.Combine(source, newPath)),
    "fourth revision blocked and source commit, index, original bytes and local edits preserved");
Console.WriteLine($"PASS {pass} scoped code checks; local Git fixtures only; no model, clone/remote, execution of proposed code, push, or production mutation.");
