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
Console.WriteLine($"PASS {pass} scoped code checks; local Git fixtures only; no model, clone/remote, build/test execution of model code, proposed-code commit/push, or production mutation.");
