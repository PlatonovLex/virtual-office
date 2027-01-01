using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using VirtualOffice.Api;

// Real SQLite/OfficeStore state transitions in a disposable fixture only. No
// provider invocation, Git command or remote access. Reflect over internal methods
// so production visibility is unchanged for this standalone contract executable.
if (args.Length != 2) throw new ArgumentException("Expected QA .runs directory and schema.sql.");
var root = Path.GetFullPath(args[0]);
if (!Directory.Exists(root) || !Path.GetFileName(root).StartsWith("publication-store-", StringComparison.Ordinal) ||
    Path.GetFileName(Path.GetDirectoryName(root)) != ".runs" || Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(root))) != "qa")
    throw new ArgumentException("Expected a fresh disposable qa/.runs/publication-store-* directory.");
for (var d = new DirectoryInfo(root); d is not null; d = d.Parent)
    if ((d.Attributes & FileAttributes.ReparsePoint) != 0) throw new ArgumentException("Reparse fixture path.");
var db = Path.Combine(root, "fixture.db");
if (File.Exists(db)) throw new ArgumentException("Fixture database already exists.");
var schema = Path.GetFullPath(args[1]);
const string remote = "git@github.com:PlatonovLex/virtual-office.git";
const string content = "# Synthetic policy\n\nReview changes through a pull request.\n";
var project = new EngineeringProject("virtual-office", "QA only", Path.Combine(root, "synthetic-repo"), remote, "main");
var sha = Hash(content);
var fingerprint = Hash(JsonSerializer.Serialize(new[] { project.Id, project.RepositoryPath, project.RemoteUrl, project.BaseBranch }));
var baseCommit = new string('a', 40);
var commit = new string('b', 40);
var a = MakeFixture(); var b = MakeFixture(); var c = MakeFixture();
var pass = 0;
void Check(bool ok, string label) { if (!ok) throw new Exception("FAIL " + label); pass++; Console.WriteLine("PASS " + label); }
static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
static Fixture MakeFixture() => new(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"));
OfficeStore OpenStore() => new(db, schema, new DeterministicDemoAdapter());
SqliteConnection OpenDb() { var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, ForeignKeys = true, Pooling = false }.ToString()); conn.Open(); return conn; }
static object? Call(OfficeStore store, string method, params object?[] values)
{
    var m = typeof(OfficeStore).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new Exception("Missing method: " + method);
    try { return m.Invoke(store, values); }
    catch (TargetInvocationException e) when (e.InnerException is not null) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw(); throw; }
}
void Reject(int status, Action action, string label)
{
    try { action(); } catch (OfficeApiException e) when (e.Status == status) { Check(true, label); return; }
    throw new Exception("FAIL expected API " + status + ": " + label);
}
static object? Scalar(SqliteConnection conn, string sql)
{ using var cmd = conn.CreateCommand(); cmd.CommandText = sql; return cmd.ExecuteScalar(); }
static void Exec(SqliteConnection conn, string sql, params (string, string)[] values)
{
    using var cmd = conn.CreateCommand(); cmd.CommandText = sql;
    foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value);
    cmd.ExecuteNonQuery();
}
void Seed(SqliteConnection conn, Fixture f)
{
    Exec(conn, """
        INSERT INTO tasks VALUES($task,'Synthetic policy','QA fixture','review','victor','medium','now','now');
        INSERT INTO engineering_tasks VALUES($task,'virtual-office',$fingerprint,'ready',$workspace,'victor',$branch,$base,NULL,'now','now');
        INSERT INTO work_items VALUES($work,$task,'victor','completed',1,NULL,NULL,'now','now');
        INSERT INTO agent_runs VALUES($run,$work,$task,'victor','codex-cli-victor-v1',1,1,'succeeded','now','now',NULL,'policy',NULL);
        INSERT INTO engineering_document_runs VALUES($task,$client,$workspace,$fingerprint,$branch,$base,$work,$run,'applied',
            'docs/github-publishing-policy.md',$content,$sha,NULL,'now','now','now');
        """, ("$task",f.Task), ("$workspace",f.Workspace), ("$client",f.Client), ("$work",f.Work), ("$run",f.Run),
        ("$branch","vo/task-"+f.Task), ("$fingerprint",fingerprint), ("$base",baseCommit), ("$content",content), ("$sha",sha));
}
void SeedPreparedPeer(SqliteConnection conn, Fixture f, string author)
{
    // Unlike the legacy migration fixtures, these are deliberately pre-execution.
    // The store itself must reserve the immutable peer identity and initial lease.
    Exec(conn, """
        INSERT INTO tasks VALUES($task,'Synthetic peer document','QA fixture','backlog',$author,'medium','now','now');
        INSERT INTO engineering_tasks VALUES($task,'virtual-office',$fingerprint,'ready',$workspace,$author,$branch,$base,NULL,'now','now');
        """, ("$task",f.Task), ("$author",author), ("$workspace",f.Workspace), ("$branch","vo/task-"+f.Task),
        ("$fingerprint",fingerprint), ("$base",baseCommit));
}
(EngineeringDocumentView View, RuntimeRunView? Run) StartDocument(OfficeStore s, Fixture f, bool peer = true)
{
    var result = Call(s,"StartEngineeringDocument",f.Task,f.Client,f.Workspace,project,"Synthetic verified context",peer)!;
    var claim = result.GetType().GetProperty("Claim")!.GetValue(result);
    return ((EngineeringDocumentView)result.GetType().GetProperty("View")!.GetValue(result)!,
        claim is null ? null : (RuntimeRunView)claim.GetType().GetProperty("Run")!.GetValue(claim)!);
}
(EngineeringDocumentPublicationView View, bool Reserved) Reserve(OfficeStore store, Fixture f, EngineeringProject? p = null, string? s = null)
{
    var result = Call(store, "ReserveEngineeringPublication", f.Task, p ?? project, s ?? sha)!;
    return ((EngineeringDocumentPublicationView)result.GetType().GetProperty("View")!.GetValue(result)!,
        (bool)result.GetType().GetProperty("Reserved")!.GetValue(result)!);
}
EngineeringDocumentPublicationView? View(OfficeStore store, Fixture f) => (EngineeringDocumentPublicationView?)Call(store, "GetEngineeringDocumentPublication", f.Task);
EngineeringDocumentPublicationView Advance(OfficeStore store, Fixture f, string prev, string next,
    string? commitSha = null, int? number = null, string? url = null, string? error = null, string? workspace = null)
    => (EngineeringDocumentPublicationView)Call(store, "AdvanceEngineeringPublication", f.Task, workspace ?? f.Workspace,
        f.Run, sha, prev, next, commitSha, number, url, error)!;

using (var initial = OpenStore()) { }
using (var conn = OpenDb())
{
    // Reconstruct the exact V16 legacy table set and three applied documents with
    // correct original successful Victor leases; no synthetic publication states yet.
    Exec(conn, "DROP TABLE engineering_revision_author_retries; DROP TABLE engineering_document_revisions; DROP TABLE engineering_revision_campaigns; DROP TABLE engineering_pr_review_retries; DROP TABLE engineering_pr_reviews; DROP TABLE engineering_document_publications; UPDATE settings SET value='16' WHERE key='schema_version';");
    Exec(conn, "UPDATE agents SET runtime_id='codex-cli-victor-v1' WHERE id='victor'; UPDATE agents SET runtime_id='claude-code-sonnet-v1' WHERE id='steve';");
    Seed(conn, a); Seed(conn, b); Seed(conn, c);
}
using (var store = OpenStore())
{
    Check(!(bool)Call(store,"EngineeringPublicationAutomationEnabled")!, "V16 to V17 migration starts with automation disabled");
    Check(((string[])Call(store,"PendingEngineeringPublications")!).SequenceEqual(new[] { a.Task,b.Task,c.Task }), "only exact applied author evidence is pending");
    Reject(409, () => Reserve(store,a), "reservation requires persisted explicit owner opt-in");
    Check((bool)Call(store,"SetEngineeringPublicationAutomation",true)!, "owner opt-in enabled");
    Reject(409, () => Reserve(store,a,project with { RemoteUrl="git@github.com:other/repo.git" }), "another repository cannot be reserved");
    Reject(409, () => Reserve(store,a,s:new string('c',64)), "wrong document hash cannot be reserved");
    Reject(409, () => Call(store,"StartEngineeringDocumentReview",a.Task,project,sha,content), "formal publication prevents local Steve-only review");
    var reserved=Reserve(store,a);
    Check(reserved.Reserved && reserved.View.Status=="committing" && reserved.View.CommitSha is null, "first durable reservation at committing");
    Check(Reserve(store,a)==(reserved.View,false), "exact reservation replay is read-only");
    Reject(409, () => Reserve(store,b), "another active publication cannot reserve");
    Reject(400, () => Advance(store,a,"committing","pushed"), "invalid phase skip rejected");
    Reject(409, () => Advance(store,a,"committing","committed",commit,workspace:b.Workspace), "wrong workspace advance rejected");
    Reject(409, () => Advance(store,a,"committing","committed",baseCommit), "pinned base cannot become authored commit");
    var committed=Advance(store,a,"committing","committed",commit);
    Check(committed.CommitSha==commit && committed.CommittedAt is not null && committed.PushedAt is null, "confirmed commit separately durable");
    Check(Advance(store,a,"committing","committed",commit)==committed, "exact phase replay immutable");
    Reject(409, () => Advance(store,a,"committing","committed",new string('c',40)), "different commit replay rejected");
    Advance(store,a,"committed","pushing");
    var pushed=Advance(store,a,"pushing","pushed",commit);
    Check(pushed.PushedAt is not null && pushed.CommitSha==commit && pushed.CommittedAt==committed.CommittedAt, "confirmed push retains authored commit");
    Advance(store,a,"pushed","creating_pr");
    Reject(400, () => Advance(store,a,"creating_pr","pr_created",number:12,url:"https://github.com/other/repo/pull/12"), "foreign PR URL rejected");
    var published=Advance(store,a,"creating_pr","pr_created",number:12,url:"https://github.com/PlatonovLex/virtual-office/pull/12");
    Check(published.PrNumber==12 && published.Status=="pr_created" && published.CommitSha==commit && published.PushedAt==pushed.PushedAt, "exact PR identity persisted");
    Check(Advance(store,a,"creating_pr","pr_created",number:12,url:published.PrUrl)==published, "exact PR replay immutable");
    Check(store.GetEngineeringTask(a.Task).TaskStatus=="review" && Reserve(store,a)==(published,false), "published PR remains Review, no repeated reservation");
    Reserve(store,b);
    Advance(store,b,"committing","committed",commit);
    Advance(store,b,"committed","pushing");
    Advance(store,b,"pushing","pushed",commit);
    Advance(store,b,"pushed","creating_pr");
}
using(var store=OpenStore())
{
    Check((bool)Call(store,"EngineeringPublicationAutomationEnabled")!, "opt-in survives restart");
    Check(View(store,a)?.Status=="pr_created", "confirmed PR survives restart");
    var blocked=View(store,b)!;
    Check(blocked.Status=="blocked" && blocked.CommitSha==commit && blocked.CommittedAt is not null && blocked.PushedAt is not null && blocked.PrUrl is null && !string.IsNullOrEmpty(blocked.Error), "ambiguous interrupted PR blocks with confirmed commit/push retained");
    Check(!Reserve(store,b).Reserved && ((string[])Call(store,"PendingEngineeringPublications")!).SequenceEqual(new[]{c.Task}), "ambiguous attempt never replayed");
    Check(store.GetEngineeringTask(b.Task).TaskStatus=="review", "interruption remains Review");
    Call(store,"SetEngineeringPublicationAutomation",false);
    Call(store,"StartEngineeringDocumentReview",c.Task,project,sha,content); // lease only; no provider call
    Call(store,"SetEngineeringPublicationAutomation",true);
    Reject(409, () => Reserve(store,c), "Steve's running local review prevents formal reservation");
    Check(((string[])Call(store,"PendingEngineeringPublications")!).Length==0, "running local review excluded from pending publication");
}
using(var conn=OpenDb())
{
    Check((string?)Scalar(conn,"SELECT value FROM settings WHERE key='schema_version'")=="35", "schema version 35");
    Check(Convert.ToInt32(Scalar(conn,"SELECT count(*) FROM messages WHERE from_agent_id='victor' AND to_agent_id='steve' AND text LIKE '%/pull/12%'"))==1, "PR handoff exactly once");
    Check(Convert.ToInt32(Scalar(conn,"SELECT count(*) FROM events WHERE type='engineering.publication.blocked'"))==1, "one durable interruption audit");
    Check((string?)Scalar(conn,"PRAGMA integrity_check")=="ok" && Scalar(conn,"PRAGMA foreign_key_check") is null, "fixture integrity and foreign keys");
}

// Exercise both explicitly pinned author/reviewer directions through the actual
// initial document claim, completion, apply, reserve and publication transitions.
// No provider, repository or network is consulted in this contract.
var peerCases = new[]
{
    (Fixture: MakeFixture(), Author:"victor", AuthorRuntime:"codex-cli-victor-v1", Reviewer:"foxy",
        ReviewerRuntime:"claude-code-foxy-sonnet-v1", Number: 101),
    (Fixture: MakeFixture(), Author:"foxy", AuthorRuntime:"claude-code-foxy-sonnet-v1", Reviewer:"victor",
        ReviewerRuntime:"codex-cli-victor-v1", Number: 102)
};
using (var conn=OpenDb())
{
    Exec(conn,"UPDATE agents SET runtime_id='claude-code-foxy-sonnet-v1',role='Developer' WHERE id='foxy'");
    foreach(var item in peerCases) SeedPreparedPeer(conn,item.Fixture,item.Author);
}
using (var store=OpenStore())
{
    foreach(var item in peerCases)
    {
        var f=item.Fixture;
        var label=item.Author+" -> "+item.Reviewer;
        // A provider cannot be silently substituted, even for the future reviewer.
        using (var conn=OpenDb()) Exec(conn,"UPDATE agents SET runtime_id='demo-script-v1' WHERE id=$reviewer",("$reviewer",item.Reviewer));
        Reject(409,()=>StartDocument(store,f),label+" missing reviewer binding rejects peer claim");
        using (var conn=OpenDb())
        {
            Check(Convert.ToInt32(Scalar(conn,$"SELECT count(*) FROM engineering_peer_assignments WHERE task_id='{f.Task}'"))==0 &&
                  Convert.ToInt32(Scalar(conn,$"SELECT count(*) FROM engineering_document_runs WHERE task_id='{f.Task}'"))==0,
                label+" rejected claim creates neither pair nor run");
            Exec(conn,"UPDATE agents SET runtime_id=$runtime WHERE id=$reviewer",("$runtime",item.ReviewerRuntime),("$reviewer",item.Reviewer));
            Exec(conn,"UPDATE agents SET role='Tech Lead' WHERE id=$author",("$author",item.Author));
        }
        Reject(409,()=>StartDocument(store,f),label+" wrong author role rejects peer claim");
        using(var conn=OpenDb()) Exec(conn,"UPDATE agents SET role='Developer' WHERE id=$author",("$author",item.Author));
        if(item.Author=="foxy") Reject(409,()=>StartDocument(store,f,peer:false),"Foxy cannot enter legacy Victor/Steve workflow");
        var started=StartDocument(store,f);
        var run=started.Run ?? throw new Exception("Missing claimed peer author");
        Check(run.AgentId==item.Author && run.RuntimeId==item.AuthorRuntime && run.TaskId==f.Task &&
              started.View.AuthorId==item.Author && started.View.ReviewerId==item.Reviewer,
            label+" fixed author and reciprocal reviewer durable at reservation");
        Check(StartDocument(store,f)==(started.View,null),label+" exact peer replay is read-only");
        Check((EngineeringDocumentView?)Call(store,"ExistingEngineeringDocument",f.Task,f.Client,f.Workspace,true)==started.View,
            label+" explicit preflight can read existing peer reservation");
        Reject(409,()=>StartDocument(store,f,false),label+" cannot switch peer to legacy after reservation");
        Reject(409,()=>Call(store,"ExistingEngineeringDocument",f.Task,f.Client,f.Workspace,false),label+" mode-changing preflight rejected");
        Reject(409,()=>StartDocument(store,f with {Client=Guid.NewGuid().ToString("N")}),label+" changed client identity rejected");
        var output=JsonSerializer.Serialize(new {path="docs/github-publishing-policy.md",content});
        var completed=(RuntimeRunView)Call(store,"CompleteRun",run.Id,new AgentExecutionResult("succeeded",output,run.SessionRef??Guid.NewGuid().ToString("D")))!;
        Check(completed.Status=="succeeded",label+" exact author completion accepted");
        var proposal=(EngineeringDocumentView)Call(store,"GetEngineeringDocument",f.Task)!;
        Check(proposal.Status=="proposal_ready" && proposal.ProposalContent==content && proposal.ProposalSha256==sha &&
              proposal.AuthorId==item.Author && proposal.ReviewerId==item.Reviewer,label+" proposal and pair preserved");
        f=f with {Run=run.Id};
        var apply=Call(store,"ReserveEngineeringDocumentApply",f.Task,f.Workspace,f.Run,sha,project)!;
        Check((bool)apply.GetType().GetProperty("Reserved")!.GetValue(apply)!,label+" exact apply reservation");
        var applied=(EngineeringDocumentView)Call(store,"FinishEngineeringDocumentApply",f.Task,f.Workspace,f.Run,sha,true,sha)!;
        Check(applied.Status=="applied" && store.GetEngineeringTask(f.Task).TaskStatus=="review",label+" confirmed applied document stays Review");
        Call(store,"SetEngineeringPublicationAutomation",false);
        Reject(409,()=>Call(store,"StartEngineeringDocumentReview",f.Task,project,sha,content),label+" peer cannot bypass GitHub through legacy local review");
        Call(store,"SetEngineeringPublicationAutomation",true);
        using(var conn=OpenDb()) Exec(conn,"UPDATE agents SET runtime_id='demo-script-v1' WHERE id=$author",("$author",item.Author));
        Check(!((string[])Call(store,"PendingEngineeringPublications")!).Contains(f.Task),label+" invalid author runtime excluded from pending");
        Reject(409,()=>Reserve(store,f),label+" invalid author runtime rejects publication");
        using(var conn=OpenDb()) Exec(conn,"UPDATE agents SET runtime_id=$runtime WHERE id=$author",("$author",item.Author),("$runtime",item.AuthorRuntime));
        Check(((string[])Call(store,"PendingEngineeringPublications")!).Contains(f.Task),label+" exact paired document eligible for publication");
        Check(Reserve(store,f).Reserved,label+" paired publication reserved");
        Advance(store,f,"committing","committed",commit);
        Advance(store,f,"committed","pushing");
        Advance(store,f,"pushing","pushed",commit);
        Advance(store,f,"pushed","creating_pr");
        var link=$"https://github.com/PlatonovLex/virtual-office/pull/{item.Number}";
        var published=Advance(store,f,"creating_pr","pr_created",number:item.Number,url:link);
        Check(Advance(store,f,"creating_pr","pr_created",number:item.Number,url:link)==published,label+" paired PR replay read-only");
        Check(store.Snapshot().Messages.Count(m=>m.TaskId==f.Task && m.FromAgentId==item.Author &&
                  m.ToAgentId==item.Reviewer && m.Text.Contains(link,StringComparison.Ordinal))==1 &&
              !store.Snapshot().Messages.Any(m=>m.TaskId==f.Task && m.ToAgentId=="steve"),
              label+" exactly one reciprocal handoff, no silent Steve fallback");
    }
}
using(var store=OpenStore())
{
    foreach(var item in peerCases)
    {
        var doc=(EngineeringDocumentView)Call(store,"GetEngineeringDocument",item.Fixture.Task)!;
        Check(doc.AuthorId==item.Author && doc.ReviewerId==item.Reviewer && View(store,item.Fixture)?.PrNumber==item.Number,
            item.Author+" peer assignment and PR survive restart");
    }
}
using(var conn=OpenDb())
{
    Check(Convert.ToInt32(Scalar(conn,"SELECT count(*) FROM engineering_peer_assignments"))==2,"precisely two peer pairs; legacy fixtures have no pair");
    Check((string?)Scalar(conn,"PRAGMA integrity_check")=="ok" && Scalar(conn,"PRAGMA foreign_key_check") is null,"paired fixture integrity and foreign keys");
}
Console.WriteLine($"PASS {pass} publication store contract checks; no Git, external write or model call.");
record Fixture(string Task,string Workspace,string Client,string Work,string Run);
