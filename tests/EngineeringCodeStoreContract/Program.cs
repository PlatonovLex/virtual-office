using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using VirtualOffice.Api;

// Disposable state-machine fixture. No native agents, filesystem apply, Git or network.
if (args.Length != 2) throw new ArgumentException("Expected QA .runs directory and schema.sql.");
var root = Path.GetFullPath(args[0]);
if (!Directory.Exists(root) || !Path.GetFileName(root).StartsWith("code-store-", StringComparison.Ordinal) ||
    Path.GetFileName(Path.GetDirectoryName(root)) != ".runs" || Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(root))) != "qa")
    throw new ArgumentException("Expected disposable code-store directory.");
for (var d = new DirectoryInfo(root); d is not null; d = d.Parent)
    if ((d.Attributes & FileAttributes.ReparsePoint) != 0) throw new ArgumentException("Reparse fixture path.");
var db = Path.Combine(root, "fixture.db");
if (File.Exists(db)) throw new ArgumentException("Fixture already exists.");
var schema = Path.GetFullPath(args[1]);
var project = new EngineeringProject("virtual-office", "code fixture", Path.Combine(root, "repo"),
    "git@github.com:PlatonovLex/virtual-office.git", "main");
var fingerprint = Hash(JsonSerializer.Serialize(new[] { project.Id, project.RepositoryPath, project.RemoteUrl, project.BaseBranch }));
var baseCommit = new string('a', 40);
var baselines = new EngineeringCodeBaseline[] { new("backend/Example.cs", Hash("class Before {}\n"), "class Before {}\n"), new("frontend/example.js", null, null) };
var paths = baselines.Select(b => b.Path).ToArray();
var proposal = JsonSerializer.Serialize(new { changes = new[] { new { path = paths[0], content = "class After {}\n" }, new { path = paths[1], content = "export const ready = true;\n" } } });
var count = 0;
void Check(bool ok, string label) { if (!ok) throw new Exception("FAIL " + label); count++; Console.WriteLine("PASS " + label); }
static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
OfficeStore OpenStore() => new(db, schema, new DeterministicDemoAdapter());
SqliteConnection OpenDb() { var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, ForeignKeys = true, Pooling = false }.ToString()); c.Open(); return c; }
static void Exec(SqliteConnection c, string sql, params (string Name, string Value)[] values)
{ using var cmd = c.CreateCommand(); cmd.CommandText = sql; foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value); cmd.ExecuteNonQuery(); }
static object? Scalar(SqliteConnection c, string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; return cmd.ExecuteScalar(); }
static object? Call(OfficeStore store, string method, params object?[] values)
{
    var m = typeof(OfficeStore).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new Exception("Missing " + method);
    try { return m.Invoke(store, values); }
    catch (TargetInvocationException e) when (e.InnerException is not null) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw(); throw; }
}
void Reject(int status, Action action, string label)
{ try { action(); } catch (OfficeApiException e) when (e.Status == status) { Check(true, label); return; } throw new Exception("Expected API " + status + ": " + label); }
void SqlReject(SqliteConnection c, string sql, string label)
{ try { Exec(c, sql); } catch (SqliteException e) when (e.SqliteErrorCode == 19) { Check(true, label); return; } throw new Exception("Expected SQL rejection: " + label); }
(string Task, string Workspace, string Client) Seed(string author)
{
    var f = (Task: Guid.NewGuid().ToString("N"), Workspace: Guid.NewGuid().ToString("N"), Client: Guid.NewGuid().ToString("N"));
    using var c = OpenDb();
    Exec(c, """
        INSERT INTO tasks VALUES($task,'Scoped source QA','Synthetic bounded task','backlog',$author,'medium','now','now');
        INSERT INTO engineering_tasks VALUES($task,'virtual-office',$fingerprint,'ready',$workspace,$author,$branch,$base,NULL,'now','now');
        """, ("$task", f.Task), ("$author", author), ("$fingerprint", fingerprint), ("$workspace", f.Workspace),
        ("$branch", "vo/task-" + f.Task), ("$base", baseCommit));
    return f;
}
(EngineeringCodeView View, RuntimeRunView? Run) Start(OfficeStore store, (string Task,string Workspace,string Client) f,
    EngineeringCodeBaseline[]? files = null)
{
    var result = Call(store, "StartEngineeringCode", f.Task, f.Client, f.Workspace, project, files ?? baselines)!;
    var claim = result.GetType().GetProperty("Claim")!.GetValue(result);
    return ((EngineeringCodeView)result.GetType().GetProperty("View")!.GetValue(result)!,
        claim is null ? null : (RuntimeRunView)claim.GetType().GetProperty("Run")!.GetValue(claim)!);
}
EngineeringCodeView? View(OfficeStore store, (string Task,string Workspace,string Client) f) => (EngineeringCodeView?)Call(store, "GetEngineeringCode", f.Task);
(EngineeringCodeView View, bool Reserved) Reserve(OfficeStore store, EngineeringCodeView v, string? hash = null)
{
    var result = Call(store, "ReserveEngineeringCodeApply", v.TaskId,v.WorkspaceId,v.RunId,hash ?? v.ProposalSha256,project)!;
    return ((EngineeringCodeView)result.GetType().GetProperty("View")!.GetValue(result)!, (bool)result.GetType().GetProperty("Reserved")!.GetValue(result)!);
}
EngineeringCodeView Finish(OfficeStore store, EngineeringCodeView v, bool success, string? error = null) => (EngineeringCodeView)Call(store, "FinishEngineeringCodeApply", v.TaskId,v.WorkspaceId,v.RunId,v.ProposalSha256,success,error)!;
RuntimeRunView Complete(OfficeStore store, RuntimeRunView run, string output, string? session = null) =>
    (RuntimeRunView)Call(store,"CompleteRun",run.Id,new AgentExecutionResult("succeeded", output, session ?? run.SessionRef ?? Guid.NewGuid().ToString("D")))!;

using (var initial = OpenStore()) { }
using (var c = OpenDb())
{
    Exec(c, "UPDATE settings SET value='23' WHERE key='schema_version'; UPDATE agents SET runtime_id='codex-cli-victor-v1' WHERE id='victor'; UPDATE agents SET runtime_id='claude-code-foxy-sonnet-v1' WHERE id='foxy';");
    // V23 did not have a code table or exclusivity trigger. Drop only the empty fixture table.
    Exec(c, "DROP TRIGGER engineering_document_runs_exclusive_code; DROP TABLE engineering_code_runs;");
}
var a = Seed("victor"); var b = Seed("foxy"); var rejected = Seed("victor"); var interrupted = Seed("victor"); var partial = Seed("foxy");
using (var store = OpenStore())
{
    using (var migration = OpenDb()) Check((string?)Scalar(migration,"SELECT value FROM settings WHERE key='schema_version'") == "24", "additive V23 to V24 migration");
    Check(View(store,a) is null, "new task initially has no code run");
    var first = Start(store,a);
    Check(first.Run is { AgentId: "victor", RuntimeId:"codex-cli-victor-v1" } && first.View is { Status:"proposing", AuthorId:"victor", ReviewerId:"foxy" }, "immutable Victor/Foxy author/reviewer and claimed native run");
    Check(Start(store,a).Run is null, "exact proposal replay consumes no new run");
    Reject(409, () => Call(store,"ExistingEngineeringCode",a.Task,a.Client,a.Workspace,paths.Reverse().ToArray()), "changed path order cannot replay");
    Reject(409, () => Call(store,"ExistingEngineeringDocument",a.Task,a.Client,a.Workspace,true), "code task cannot use legacy document route");
    Reject(409, () => store.ChangeStatus(a.Task,"review"), "manual review bypass rejected");
    var run = Complete(store,first.Run!,proposal);
    Check(run.Status == "succeeded" && !run.Output!.Contains("class After"), "proposal accepted, raw code excluded from checkpoint");
    var v = View(store,a)!;
    Check(v.Status == "proposal_ready" && v.Changes is {Length:2} && v.ProposalSha256 is {Length:64} && v.Baselines.SequenceEqual(baselines), "two-file evidence pinned and persisted");
    Reject(409, () => Reserve(store,v,new string('b',64)),"wrong proposal digest rejected");
    Check(Reserve(store,v).Reserved, "apply reserved once");
    Check(!Reserve(store,v).Reserved, "apply reservation replay cannot write again");
    Check(Finish(store,v,true).Status == "applied", "verified apply terminal state");
    Check(!Reserve(store,v).Reserved, "applied replay cannot write again");
    Check(store.GetEngineeringTask(a.Task).TaskStatus == "in_progress", "applied code is still untested and in progress");
    Reject(409, () => store.ChangeStatus(a.Task,"done"),"applied code cannot bypass QA and review");
    Reject(409, () => Finish(store,v,true),"duplicate completion rejected");
    var second = Start(store,b);
    Check(second.Run is { AgentId:"foxy",RuntimeId:"claude-code-foxy-sonnet-v1" } && second.View.ReviewerId=="victor", "reciprocal Foxy/Victor pair fixed");
    Check(Complete(store,second.Run!,proposal).Status=="succeeded", "Foxy proposal accepted");
    var other = View(store,b)!;
    Check(Reserve(store,other).Reserved && Finish(store,other,false,"code_apply_uncertain").Status=="blocked" &&
        View(store,b)!.Error!.Contains("частичные изменения"), "failed/uncertain apply blocked with safe reason");
    Reject(409, () => Reserve(store,other), "blocked apply cannot repeat");
    var bad = Start(store,rejected);
    Check(Complete(store,bad.Run!,"{\"changes\":[{\"path\":\"backend/Other.cs\",\"content\":\"class Outside {}\"}]}").Status=="failed" && View(store,rejected)!.Status=="blocked", "out-of-scope actual output rejected durably");
    var stale = Start(store,interrupted);
    Check(stale.Run is not null && View(store,interrupted)!.Status=="proposing", "running proposal prepared for restart check");
    var broken = Start(store,partial);
    Check(Complete(store,broken.Run!,proposal).Status=="succeeded" && Reserve(store,View(store,partial)!).Reserved, "apply prepared for restart interruption");
    using var c = OpenDb();
    SqlReject(c,$"UPDATE engineering_code_runs SET status='proposal_ready' WHERE task_id='{a.Task}'", "SQL cannot regress terminal state");
    SqlReject(c,$"UPDATE engineering_code_runs SET baselines_json='[]' WHERE task_id='{a.Task}'", "SQL cannot mutate scope");
    SqlReject(c,$"DELETE FROM engineering_code_runs WHERE task_id='{a.Task}'", "SQL cannot erase lineage");
}
using (var restarted = OpenStore())
{
    Check(View(restarted,a)!.Status=="applied" && View(restarted,a)!.Changes is {Length:2}, "applied evidence survives restart");
    Check(View(restarted,interrupted)!.Status=="blocked" && View(restarted,partial)!.Status=="blocked", "restart blocks running proposal and uncertain apply");
    Check(Start(restarted,interrupted).Run is null, "restart does not replay live provider");
    Reject(409, () => Reserve(restarted,View(restarted,partial)!),"interrupted apply never retries");
    using var c = OpenDb();
    Check((string?)Scalar(c,"PRAGMA integrity_check")=="ok" && Scalar(c,"PRAGMA foreign_key_check") is null,"integrity and foreign keys");
}
Console.WriteLine($"PASS {count} scoped code store assertions (disposable fixture only)");
