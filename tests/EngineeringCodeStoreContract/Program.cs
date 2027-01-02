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
if(Environment.GetEnvironmentVariable("VO_ISOLATED")=="1")
{
    if(!OperatingSystem.IsLinux() ||
        !File.ReadAllLines("/proc/self/status").Any(l=>l.StartsWith("Uid:") && l.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries).Skip(1).All(u=>u=="65534")) ||
        !File.ReadAllLines("/proc/self/status").Any(l=>l.StartsWith("CapEff:") && l.Split(':')[1].Trim().All(c=>c=='0')) ||
        root!="/tmp/qa/.runs/code-store-isolated" ||
        Environment.GetEnvironmentVariables().Keys.Cast<string>().Any(k=>k is not ("HOME" or "DOTNET_EnableDiagnostics" or "VO_ISOLATED" or "PWD")) ||
        Directory.EnumerateFileSystemEntries("/").Any(p=>p is not ("/usr" or "/lib" or "/lib64" or "/runtime" or "/app" or "/tmp" or "/dev" or "/proc" or "/drop")) ||
        File.ReadLines("/proc/net/dev").Skip(2).Any(line=>!line.TrimStart().StartsWith("lo:",StringComparison.Ordinal)) ||
        File.Exists("/app/virtual-office.db") || Directory.Exists("/app/.git") || Directory.Exists("/home"))
        throw new Exception("Unexpected worker environment");
    using var client=new System.Net.Sockets.TcpClient();
    try { client.Connect(System.Net.IPAddress.Loopback,5187); throw new Exception("Host listener reached"); }
    catch(System.Net.Sockets.SocketException e) when(e.SocketErrorCode is System.Net.Sockets.SocketError.ConnectionRefused or
        System.Net.Sockets.SocketError.NetworkUnreachable or System.Net.Sockets.SocketError.HostUnreachable) { }
    Console.WriteLine("PASS workspace isolation probe");
}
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
    Exec(c, "DROP TABLE engineering_code_reviews; DROP TABLE engineering_code_publications; DROP VIEW engineering_code_current; DROP TABLE engineering_code_recoveries; DROP TRIGGER engineering_document_runs_exclusive_code; DROP TABLE engineering_code_runs;");
}
var recovery = Seed("foxy"); var publishing = Seed("victor");
var a = Seed("victor"); var b = Seed("foxy"); var rejected = Seed("victor"); var interrupted = Seed("victor"); var partial = Seed("foxy");
using (var store = OpenStore())
{
    using (var migration = OpenDb()) Check((string?)Scalar(migration,"SELECT value FROM settings WHERE key='schema_version'") == "36", "additive V23 to V36 migration");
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
    var synthetic=Seed("victor");
    var secretRun=Start(store,synthetic).Run!;
    var canary="gh"+"p_"+"SyntheticCanary";
    var badContent=proposal.Replace("class After",canary,StringComparison.Ordinal);
    Check(Complete(store,secretRun,badContent).Status=="failed","synthetic marker blocks the real proposal");
    var refusal=View(store,synthetic)!.Error!;
    using(var proof=OpenDb())
    {
        var text=(string?)Scalar(proof,$"SELECT text FROM events WHERE type='engineering.code.rejected' AND task_id='{synthetic.Task}'");
        Check(refusal.Contains("маркер") && text==PublicationAudit.Rejected(synthetic.Task,"victor",refusal) &&
            !string.IsNullOrWhiteSpace(text) && !text.Contains(canary) &&
            Scalar(proof,$"SELECT 1 FROM events WHERE instr(text,'{canary}')>0") is null,
            "trusted SQLite refusal event matches formatter without synthetic marker");
    }
    var failed = Start(store,recovery).Run!;
    var usage = new AgentTokenUsage(5,7,0,0,null,12);
    _ = Call(store,"CompleteRun",failed.Id,new AgentExecutionResult("failed","invalid",Usage:usage));
    var blocked = View(store,recovery)!;
    Check(blocked.CanRecover && !blocked.Recovered && !View(store,b)!.CanRecover, "eligible failed Foxy proposal only, no uncertain apply");
    Reject(409,()=>Call(store,"ReadRecoveryInput",project,recovery.Task,recovery.Workspace,Guid.NewGuid().ToString("N")),"reject stale run");
    var input = Call(store,"ReadRecoveryInput",project,recovery.Task,recovery.Workspace,failed.Id)!;
    Reject(409,()=>Call(store,"SaveRecoveredCode",project,input,"{}"),"invalid recovery rejected");
    var ready=(EngineeringCodeView)Call(store,"SaveRecoveredCode",project,input,proposal)!;
    Check(ready is { Status:"proposal_ready",Recovered:true,CanRecover:false } && ready.RunId==failed.Id, "manual recovery into preview");
    Check(((EngineeringCodeView)Call(store,"SaveRecoveredCode",project,input,proposal)!).ProposalSha256==ready.ProposalSha256, "recovery replay is read-only");
    using (var proof=OpenDb())
    {
        Check((string?)Scalar(proof,$"SELECT status FROM agent_runs WHERE id='{failed.Id}'")=="failed" &&
            Convert.ToInt64(Scalar(proof,$"SELECT sum(total_tokens) FROM agent_run_usage WHERE run_id='{failed.Id}'"))==12 &&
            (string?)Scalar(proof,$"SELECT status FROM engineering_code_runs WHERE run_id='{failed.Id}'")=="blocked", "original failure and usage retained");
        SqlReject(proof,"UPDATE engineering_code_recoveries SET changes_json='[]'", "immutable recovery content");
    }
    EngineeringCodeView Publish(EngineeringCodeView code,string? digest=null) =>
        (EngineeringCodeView)Call(store,"ReserveCodePublication",project,code.TaskId,code.WorkspaceId,code.RunId,digest??code.ProposalSha256)!;
    Reject(409,()=>Publish(ready),"cannot publish before apply");
    Check(Reserve(store,ready).Reserved, "separate apply after recovery");
    var applied = Finish(store,ready,true);
    Reject(409,()=>Publish(applied,new string('0',64)),"publication bound to exact digest");
    Check(Publish(applied).Publication is null && Publish(applied).Publication?.Status=="publishing","one publication reservation only");
    Reject(409,()=>Call(store,"RecordCodeCommit",project,applied,baseCommit),"main cannot be the PR head");
    var committed=(EngineeringCodeView)Call(store,"RecordCodeCommit",project,applied,new string('b',40))!;
    var result=new EngineeringPullRequestResult(true,42,"https://github.com/PlatonovLex/virtual-office/pull/42",null);
    var published=(EngineeringCodeView)Call(store,"FinishCodePublication",project,committed,result,false,false)!;
    Check(published.Publication is {Status:"published",PullRequestNumber:42} && store.GetEngineeringTask(recovery.Task).TaskStatus=="review",
        "verified PR moves recovered task to review");
    Reject(409,()=>store.ChangeStatus(recovery.Task,"done"),"no premature acceptance");
    EngineeringCodeView Queue(EngineeringCodeView code,string? commit=null) =>
        (EngineeringCodeView)Call(store,"QueueCodeReview",project,code.TaskId,code.WorkspaceId,code.RunId,
            code.ProposalSha256,commit??code.Publication!.CommitSha,code.Publication!.PullRequestNumber)!;
    RuntimeRunView Take(EngineeringCodeView code)
    {
        var diff = (string)typeof(GitHubPullRequestGateway).GetMethod("CodeReviewDiff",BindingFlags.Static|BindingFlags.NonPublic)!
            .Invoke(null,[code.Baselines,code.Changes])!;
        var claim = Call(store,"ClaimCodeReview",project,code.Review,diff)!;
        var request = (AgentExecutionRequest)claim.GetType().GetProperty("Request")!.GetValue(claim)!;
        Check(request.Agent.Id==code.ReviewerId && request.EngineeringPrReview is { IsCodeReview:true } pr &&
              pr.AuthorId==code.AuthorId && pr.HeadSha==code.Publication!.CommitSha && request.EngineeringReviewContext!.Contains("class After"),
              "peer receives pinned revision and verified source context");
        var r=(RuntimeRunView)claim.GetType().GetProperty("Run")!.GetValue(claim)!;
        Check(store.Snapshot().Agents.Single(x=>x.Id==r.AgentId).CurrentTaskId==code.TaskId,"reviewer displayed on source task");
        Reject(409,()=>Call(store,"ClaimCodeReview",project,code.Review,diff),"competing reviewer claim rejected");
        return r;
    }
    EngineeringPrReviewView Post(EngineeringCodeView ready)
    {
        var body=(string)typeof(OfficeStore).Assembly.GetType("VirtualOffice.Api.EngineeringPrReviewComment")!
            .GetMethod("Build",BindingFlags.Static|BindingFlags.NonPublic)!.Invoke(null,[ready.Review])!;
        Reject(409,()=>Call(store,"ReserveCodeComment",project,ready.Review,"arbitrary text"),"cannot substitute a different review");
        var post=(EngineeringPrReviewView)Call(store,"ReserveCodeComment",project,ready.Review,body)!;
        Reject(409,()=>Call(store,"ReserveCodeComment",project,ready.Review,body),"second posting blocked");
        return post;
    }
    EngineeringPrReviewView Confirm(EngineeringPrReviewView post,long rid) =>
        (EngineeringPrReviewView)Call(store,"ConfirmCodeComment",project,post,
            new EngineeringPrReviewCommentResult(true,rid,post.PrUrl+"#pullrequestreview-"+rid,null))!;
    Check(Call(store,"PendingCodeReview") is null,"publication alone does not grant AI review");
    Reject(409,()=>Queue(published,baseCommit),"reject changed review head before model");
    var queued=Queue(published);
    Check(queued.Review is { Status:"queued",RunId:null,ReviewerId:"victor" } &&
        Queue(published).Review?.Status=="queued" && (string?)Call(store,"PendingCodeReview")==recovery.Task,"one review grant survives duplicate HTTP request");
    var reviewer=Take(queued);
    Check(reviewer.AgentId=="victor" && reviewer.RuntimeId=="codex-cli-victor-v1" && Call(store,"PendingCodeReview") is null,
        "one independent Codex claim for Foxy's recovered code");
    Check(Complete(store,reviewer,"""{"decision":"changes_requested","summary":"Fix the regression.","findings":["backend/Example.cs line 1 lost required behavior."]}""").Status=="succeeded",
        "structured decision recorded");
    var reviewed=View(store,recovery)!;
    Check(reviewed.Review is {Status:"verdict_ready",Decision:"changes_requested",ReviewId:null} &&
        store.GetEngineeringTask(recovery.Task).TaskStatus=="review","no author rework before remote readback");
    var posting=Post(reviewed);
    Reject(409,()=>Call(store,"ConfirmCodeComment",project,posting,new EngineeringPrReviewCommentResult(true,17,"https://example.invalid/17",null)),
        "reject wrong comment URL");
    Check(Confirm(posting,17) is {Status:"commented",ReviewId:17} && store.GetEngineeringTask(recovery.Task).TaskStatus=="in_progress",
        "confirmed changes return the card to the pinned author");
    Reject(409,()=>Confirm(posting,17),"repeated acknowledgment cannot double-send");
    Check(Queue(published).Review?.Status=="commented" && Call(store,"PendingCodeReview") is null,"terminal review can never consume another request");
    Check(store.Snapshot().Messages.Any(m=>m.TaskId==recovery.Task && m.Text.Contains("pullrequestreview-17") &&
        m.Text.Contains("lost required behavior")),"Foxy receives confirmed findings");
    EngineeringCodeView Cycle(EngineeringCodeView code, string? sha=null) =>
        (EngineeringCodeView)Call(store,"StartCodeCycle",project,code.TaskId,code.WorkspaceId,code.RunId,
            code.ProposalSha256,sha??code.Publication!.CommitSha,code.Publication!.PullRequestNumber)!;
    Reject(409,()=>Cycle(published,baseCommit),"stale authorization rejected");
    Check(Cycle(published).Rounds is [{Status:"queued",Number:1}] && Cycle(published).Rounds!.Length==1,
        "one manual correction request, no duplicate");
    for(int iteration=1;iteration<=3;iteration++)
    {
        var active=View(store,recovery)!;
        var claim=Call(store,"ClaimCodeCorrection",project,active)!;
        var request=(AgentExecutionRequest)claim.GetType().GetProperty("Request")!.GetValue(claim)!;
        var authorRun=(RuntimeRunView)claim.GetType().GetProperty("Run")!.GetValue(claim)!;
        Check(authorRun.AgentId=="foxy" && request.Task.Description.Contains("lost required behavior") &&
            request.EngineeringCodeContext!.Contains("class After"),"source correction reaches original author and exact findings");
        Reject(409,()=>Call(store,"ClaimCodeCorrection",project,active),"no concurrent author claim");
        var edited=JsonSerializer.Serialize(new {changes=new[]{new {path=paths[0],content=$"class After{iteration} {{}}\n"}}});
        Check(Complete(store,authorRun,edited).Status=="succeeded","correction accepted");
        var proposed=View(store,recovery)!;
        Check(proposed.Rounds![^1].Status=="proposed" && proposed.Publication==active.Publication,"uncommitted proposal does not alter displayed head");
        var next=(EngineeringCodeView)Call(store,"ReserveCorrectionCommit",project,proposed)!;
        Check(next.Changes![1]==active.Changes![1] && next.Changes[0].BeforeSha256==baselines[0].BeforeSha256 &&
              next.Changes[0].Content.Contains($"After{iteration}"),"carry unmodified file and original preimage through round");
        Reject(409,()=>Call(store,"ReserveCorrectionCommit",project,proposed),"duplicate Git reservation blocked");
        var head=new string("def"[iteration-1],40);
        _=Call(store,"ReserveCorrectionPush",project,proposed,head);
        Reject(409,()=>Call(store,"ConfirmCorrection",project,proposed,baseCommit),"predecessor never treated as a successful push");
        var readyForPeer=(EngineeringCodeView)Call(store,"ConfirmCorrection",project,proposed,head)!;
        Check(readyForPeer.Review is {Status:"queued"} && readyForPeer.Publication!.CommitSha==head &&
            readyForPeer.Rounds!.Length==iteration && readyForPeer.Rounds[^1].PriorReview.Status=="commented","next review bound to new SHA and prior evidence");
        var rerun=Take(readyForPeer);
        Check(Complete(store,rerun,"""{"decision":"changes_requested","summary":"Still needs a fix.","findings":["backend/Example.cs line 1 lost required behavior."]}""").Status=="succeeded","review of new head");
        Confirm(Post(View(store,recovery)!),20+iteration);
    }
    Check(Cycle(published).Rounds is [ {Status:"commented"},{Status:"commented"},{Status:"escalated"} ] &&
        Call(store,"PendingCodeCorrection") is null && Call(store,"PendingCodeReview") is null &&
        store.Snapshot().Tasks.Any(t=>t.AssigneeId=="steve" && t.Title.Contains("PR #42")),
        "three unsuccessful rounds escalate to Steve with no fourth call");
    EngineeringCodeView PublishAndReview(EngineeringCodeView original,int number,char head)
    {
        Check(Publish(original).Publication is null,"reserve for combined action");
        var commit=(EngineeringCodeView)Call(store,"RecordCodeCommit",project,original,new string(head,40))!;
        return (EngineeringCodeView)Call(store,"FinishCodePublication",project,commit,new EngineeringPullRequestResult(true,number,
            "https://github.com/PlatonovLex/virtual-office/pull/"+number,null),true,false)!;
    }
    var reciprocal=PublishAndReview(View(store,a)!,43,'c');
    var peer=Take(reciprocal);
    Check(peer.AgentId=="foxy" && Complete(store,peer,"""{"decision":"approve","summary":"No findings.","findings":[]}""").Status=="succeeded",
        "combined publish and review uses reciprocal Claude slot");
    Check(Confirm(Post(View(store,a)!),18).Decision=="approve" && store.GetEngineeringTask(a.Task).TaskStatus=="review",
        "clean review still needs QA and merge");
    var waiting = View(store,a)!.Qa!.Single();
    Check(waiting.Status=="waiting" && waiting.Error!.Contains("DEMO") && Call(store,"PendingCodeQa") is null,
        "DEMO has a visible assignment but no provider dispatch");
    Reject(409,()=>Call(store,"QueueCodeQa",a.Task,waiting.CommitSha),"DEMO cannot pass QA");
    Reject(409,()=>store.ChangeStatus(waiting.CardId,"in_progress"),"manual QA state change rejected");
    Call(store,"BindLive","luis","codex-cli-luis-v1");
    Reject(409,()=>Call(store,"QueueCodeQa",a.Task,baseCommit),"wrong SHA cannot start QA");
    var queuedQa = (CodeQaView)Call(store,"QueueCodeQa",a.Task,waiting.CommitSha)!;
    Check(queuedQa.Status=="queued" && queuedQa.Equals(Call(store,"QueueCodeQa",a.Task,waiting.CommitSha)),
        "repeated QA event preserves reservation");
    RuntimeRunView TakeQa(CodeQaView q)
    {
        var job = Call(store,"ClaimCodeQa",project,q,"verified diff",q.PrNumber==101 ?
            "PASS GitHub Actions · office-verify · "+q.CommitSha+" · job 1 · PASS isolated workspace: network, mounts, environment and SQLite " +
            "PASS backlog contract FixtureSeriesContract\n" : "PASS synthetic test")!;
        var request = (AgentExecutionRequest)job.GetType().GetProperty("Request")!.GetValue(job)!;
        Check(request.Agent.Id=="luis" && request.Agent.RuntimeId=="codex-cli-luis-v1" &&
            request.CodeQa?.CommitSha==q.CommitSha && request.Task.Id==q.CardId &&
            request.CodeQa.PrUrl.EndsWith("/"+q.PrNumber) && request.CodeQa.TaskId==q.TaskId,"isolated QA identity and criteria");
        Reject(409,()=>Call(store,"ClaimCodeQa",project,q,"verified diff","PASS synthetic test"),"concurrent QA claim rejected");
        return (RuntimeRunView)job.GetType().GetProperty("Run")!.GetValue(job)!;
    }
    var qaRun = TakeQa(queuedQa);
    using(var proof=OpenDb())
    {
        var text=(string?)Scalar(proof,$"SELECT text FROM events WHERE type='engineering.code.tests' AND task_id='{a.Task}'");
        Check(text==PublicationAudit.Tested(a.Task,"victor",queuedQa.CommitSha,true) &&
            !string.IsNullOrWhiteSpace(text) && !text.Contains("synthetic test"),
            "trusted SQLite test event matches formatter without runner output");
    }
    var terminal=queuedQa with {Evidence="PASS GitHub Actions · office-verify · "+queuedQa.CommitSha+
        " · job 42 · PASS isolated workspace: network, mounts, environment and SQLite · PASS backlog contract VerifiedWorkspaceContract\n"};
    Check(terminal.Terminal==WorkspaceReport.Describe(queuedQa.CommitSha,queuedQa.PrNumber,"VerifiedWorkspaceContract",true) &&
        !string.IsNullOrWhiteSpace(terminal.Terminal) && (terminal with {ChangedHead=baseCommit}).Terminal is null &&
        (terminal with {Evidence="PASS synthetic test"}).Terminal is null,"terminal requires isolated evidence for current head");
    string Answer(string commitSha, params string[] defects) => JsonSerializer.Serialize(new
        {commitSha, decision=defects.Length==0?"passed":"defect", checks=new[]{"replay input"}, defects});
    Check(Complete(store,qaRun,Answer(waiting.CommitSha)).Status=="succeeded" &&
        Complete(store,qaRun,Answer(waiting.CommitSha)).Status=="succeeded" && View(store,a)!.Qa!.Single().Status=="passed" &&
        store.Snapshot().Messages.Count(m=>m.FromAgentId=="luis" && m.ToAgentId=="steve" && m.TaskId==a.Task)==1 &&
        store.GetEngineeringTask(a.Task).TaskStatus=="review","one QA report to Steve, source still in review");
    CodeQaView NextStage() => (CodeQaView)Call(store,"PendingAcceptance")!;
    RuntimeRunView TakeStage(string employee, int stage)
    {
        var q=NextStage();
        var claim=Call(store,"ClaimAcceptance",project,q,"verified diff")!;
        var request=(AgentExecutionRequest)claim.GetType().GetProperty("Request")!.GetValue(claim)!;
        var run=(RuntimeRunView)claim.GetType().GetProperty("Run")!.GetValue(claim)!;
        Check(request.Agent.Id==employee && request.Acceptance?.Stage==stage &&
            request.Acceptance.Source.CommitSha==q.CommitSha && request.Acceptance.Approvals.Length==stage-1 &&
            store.Snapshot().Tasks.All(t=>t.Id!=run.TaskId),"one hidden acceptance task with prior evidence for "+employee);
        Reject(409,()=>Call(store,"ClaimAcceptance",project,q,"verified diff"),"cannot double claim acceptance");
        return run;
    }
    string Verdict(string commitSha,string decision) => JsonSerializer.Serialize(new {commitSha,decision,summary="Evaluated criteria."});
    var pendingAcceptance=NextStage();
    Reject(409,()=>Call(store,"ClaimAcceptance",project,pendingAcceptance,"diff"),"DEMO cannot accept");
    Call(store,"WaitAcceptance",pendingAcceptance,"No binding");
    Reject(409,()=>Call(store,"QueueAcceptance",a.Task,waiting.CommitSha),"no AI substitution");
    Call(store,"BindLive","steve","claude-code-sonnet-v1");
    Call(store,"BindLive","kitty","codex-cli-kitty-v1");
    Call(store,"BindLive","sam","claude-code-sam-sonnet-v1");
    Call(store,"QueueAcceptance",a.Task,waiting.CommitSha);
    Call(store,"QueueAcceptance",a.Task,waiting.CommitSha);
    foreach (var (employee,stage,status) in new[]{("steve",1,"approve"),("kitty",2,"approve"),("sam",3,"ready")})
    {
        var stageRun=TakeStage(employee,stage);
        Check(Complete(store,stageRun,Verdict(waiting.CommitSha,status)).Status=="succeeded" &&
            Complete(store,stageRun,Verdict(waiting.CommitSha,status)).Status=="succeeded" &&
            View(store,a)!.Qa!.Single().Acceptance!.Last().Stage==Math.Min(stage+1,3),"single decision by "+employee);
    }
    Check(((CodeQaView)Call(store,"QueueAcceptance",a.Task,waiting.CommitSha)!).Acceptance is
        [{Status:"approve"},{Status:"approve"},{Status:"ready"}] && Call(store,"PendingAcceptance")==null &&
        store.GetEngineeringTask(a.Task).TaskStatus=="review","PM ready is idempotent and never merges");
    using(var proof=OpenDb()) SqlReject(proof,"UPDATE engineering_code_acceptance SET status='queued' WHERE stage=3","terminal PM decision immutable");
    CodeQaView MergeCandidate() => ((CodeQaView[])Call(store,"PendingMerges")!).Single();
    var candidate=MergeCandidate();
    Check(candidate.Merge?.Status=="pending" && !(bool)Call(store,"ConfirmMerge",project,candidate,baseCommit)!,
        "PM grants reviewable work only, base SHA not merge evidence");
    Check((bool)Call(store,"ObserveQaHead",queuedQa,baseCommit)! && !(bool)Call(store,"ObserveQaHead",queuedQa,baseCommit)! &&
        View(store,a)!.Qa!.Single() is { ChangedHead:not null, Report.Decision:"passed" },"changed SHA invalidates current QA and preserves history");
    Reject(409,()=>Call(store,"QueueCodeQa",a.Task,waiting.CommitSha),"stale acceptance never reused");
    Check(!(bool)Call(store,"ReserveMerge",project,candidate)! &&
        !(bool)Call(store,"ConfirmMerge",project,candidate,new string('6',40))!,"stale team decision cannot merge or close");
    var automatic=Seed("foxy");
    var automatedRun=Start(store,automatic).Run!;
    Complete(store,automatedRun,proposal);
    var uncommitted=View(store,automatic)!;
    Reserve(store,uncommitted);
    var appliedAuto=Finish(store,uncommitted,true);
    Publish(appliedAuto);
    var committedAuto=(EngineeringCodeView)Call(store,"RecordCodeCommit",project,appliedAuto,new string('1',40))!;
    var auto=(EngineeringCodeView)Call(store,"FinishCodePublication",project,committedAuto,
        new EngineeringPullRequestResult(true,45,"https://github.com/PlatonovLex/virtual-office/pull/45",null),true,true)!;
    Check(auto.CorrectionEnabled && auto.Review?.Status=="queued","publish with review cycle carries exact grant");
    var reviewCycle=new BacklogCycle(Guid.NewGuid().ToString("N"),"delivery","Review","now",TaskId:auto.TaskId,PrNumber:45);
    using(var proof=OpenDb()) Exec(proof,"INSERT INTO backlog_cycles(id,active,revision,task_id,snapshot) VALUES($id,1,0,$task,$json)",
        ("$id",reviewCycle.Id),("$task",auto.TaskId),("$json",JsonSerializer.Serialize(reviewCycle)));
    var invalidReview=Take(auto);
    Check(!(bool)Call(store,"RetryBacklogReview",reviewCycle,project)!,"no retry of live review");
    var oversized=JsonSerializer.Serialize(new {decision="approve",summary=new string('x',1236),findings=Array.Empty<string>()});
    Check(Complete(store,invalidReview,oversized).Status=="failed","oversized verdict is not accepted or truncated");
    var failure=View(store,automatic)!.Review!;
    Check(failure is {Status:"blocked",Decision:null,ReviewId:null},"no posting of invalid response");
    using(var proof=OpenDb()) SqlReject(proof,"UPDATE engineering_code_reviews SET status='queued',run_id=NULL,work_item_id=NULL,review_task_id=NULL,error=NULL WHERE pr_number=45","blocked review needs dedicated retry grant");
    var halted=(BacklogCycle)Call(store,"RecordBacklog",reviewCycle with {Phase="blocked",Note=failure.Error!})!;
    Check(!(bool)Call(store,"RetryBacklogReview",halted with {PrNumber=46},project)! &&
        (bool)Call(store,"RetryBacklogReview",halted,project)! && !(bool)Call(store,"RetryBacklogReview",halted,project)!,
        "only one retry for the exact untouched backlog stop");
    var resumed=(BacklogCycle)Call(store,"LatestBacklog")!;
    auto=View(store,automatic)!;
    Check(auto.Review is {Status:"queued",RunId:null,RetryCount:1} attempt && attempt.PreviousRunId==invalidReview.Id &&
        attempt.CommitSha==failure.CommitSha && attempt.ReviewerId==failure.ReviewerId && !store.Snapshot().Tasks.Any(t=>t.Id==invalidReview.TaskId),
        "retain original failed attempt and retry exact SHA with same peer");
    using(var proof=OpenDb()) SqlReject(proof,"DELETE FROM backlog_review_retries","retain failed attempt history");
    Complete(store,Take(auto),"""{"decision":"changes_requested","summary":"Fix.","findings":["backend/Example.cs:1 lost required behavior."]}""");
    Check(!(bool)Call(store,"RetryBacklogReview",resumed,project)!,"no retry after decision");
    Call(store,"RecordBacklog",resumed with {Phase="blocked",Note="End of retry fixture"});
    Confirm(Post(View(store,automatic)!),111);
    var fix=View(store,automatic)!;
    Check(fix.Rounds is [{Status:"queued"}],"confirmed requested changes enqueue author without another click");
    var job=Call(store,"ClaimCodeCorrection",project,fix)!;
    var scoped=(AgentExecutionRequest)job.GetType().GetProperty("Request")!.GetValue(job)!;
    Check(!scoped.EngineeringCodeContext!.Contains("example.js") && scoped.EngineeringCodeContext!.Contains("Example.cs"),
        "explicit review path narrows the correction scope");
    var taskRun=(RuntimeRunView)job.GetType().GetProperty("Run")!.GetValue(job)!;
    Complete(store,taskRun,JsonSerializer.Serialize(new {changes=new[]{new {path=paths[0],content="class Verified {}\n"}}}));
    Call(store,"ReserveCorrectionCommit",project,fix);
    Call(store,"ReserveCorrectionPush",project,fix,new string('2',40));
    var retest=(EngineeringCodeView)Call(store,"ConfirmCorrection",project,fix,new string('2',40))!;
    Check(retest.Changes![0].Content.Contains("Verified"),"correction published");
    var repeat=(string)typeof(GitHubPullRequestGateway).GetMethod("CodeReviewDiff",BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null,[retest.Baselines,retest.Changes])!;
    var peerJob=Call(store,"ClaimCodeReview",project,retest.Review,repeat)!;
    var peerRequest=(AgentExecutionRequest)peerJob.GetType().GetProperty("Request")!.GetValue(peerJob)!;
    Check(peerRequest.EngineeringPrReview!.PriorHeadSha==auto.Publication!.CommitSha && peerRequest.EngineeringPrReview.PriorFindings!.Length==1,"re-review includes prior head and findings");
    Complete(store,(RuntimeRunView)peerJob.GetType().GetProperty("Run")!.GetValue(peerJob)!,
        """{"decision":"approve","summary":"Resolved.","findings":[]}""");
    Confirm(Post(View(store,automatic)!),112);
    Check(View(store,automatic)!.Rounds is [{Status:"commented"}] && Call(store,"PendingCodeCorrection") is null &&
        store.GetEngineeringTask(automatic.Task).TaskStatus=="review","first clean review ends the cycle, still awaits QA");
    var autoQa = View(store,automatic)!.Qa!.Single();
    Check(autoQa.Status=="queued" && autoQa.CommitSha==View(store,automatic)!.Publication!.CommitSha,"clean re-review hands off new SHA");
    Check(Complete(store,TakeQa(autoQa),Answer(autoQa.CommitSha,"sort incorrect")).Status=="succeeded" &&
        View(store,automatic)!.Qa!.Single() is { Status:"defect",Report.Defects.Length:1 } &&
        store.GetEngineeringTask(automatic.Task).TaskStatus=="review","defect reported, no automatic acceptance");
    CodeQaView FreshQa(int number, char sha)
    {
        var fixture=Seed("victor");
        Complete(store,Start(store,fixture).Run!,proposal);
        var current=View(store,fixture)!;
        Reserve(store,current);
        var pending=PublishAndReview(Finish(store,current,true),number,sha);
        Complete(store,Take(pending),"""{"decision":"approve","summary":"No findings.","findings":[]}""");
        Confirm(Post(View(store,fixture)!),number+500);
        return View(store,fixture)!.Qa!.Single();
    }
    Reject(409,()=>Call(store,"QueueAcceptance",a.Task,waiting.CommitSha),"stale QA cannot grant acceptance");
    CodeQaView FinishTeam(int number,char sha)
    {
        var current=FreshQa(number,sha);
        Complete(store,TakeQa(current),Answer(current.CommitSha));
        foreach(var (employee,stage,decision) in new[]{("steve",1,"approve"),("kitty",2,"approve"),("sam",3,"ready")})
            Check(Complete(store,TakeStage(employee,stage),Verdict(current.CommitSha,decision)).Status=="succeeded","accepted "+employee);
        return MergeCandidate();
    }
    var timedOut=Seed("foxy");
    var originalRun=Start(store,timedOut).Run!;
    Call(store,"CompleteRun",originalRun.Id,new AgentExecutionResult("timeout","No proposal"));
    var extra=FreshQa(110,'5');
    void Link(string sha)=>Call(store,"LinkReviewedHandoff",project,timedOut.Task,originalRun.Id,extra.TaskId,sha);
    Reject(409,()=>Link(extra.CommitSha),"unrelated card is not a handoff");
    using(var fixtureDb=OpenDb())
        Exec(fixtureDb,"UPDATE tasks SET description=$text WHERE id=$id",
            ("$text",$"Реализация по карточке {timedOut.Task}. Synthetic."),("$id",extra.TaskId));
    Reject(409,()=>Link(baseCommit),"handoff needs reviewed commit");
    Link(extra.CommitSha);
    Check(store.GetEngineeringTask(timedOut.Task).TaskStatus=="review","linked task waits for merge");
    Reject(409,()=>store.ChangeStatus(timedOut.Task,"done"),"link cannot bypass merge");
    Reject(409,()=>Link(extra.CommitSha),"one link only");
    var firstLuis=TakeQa(extra);
    var unsure=Answer(extra.CommitSha).Replace("passed","inconclusive");
    Check(Complete(store,firstLuis,unsure).Status=="succeeded" && Call(store,"PendingAcceptance") is null,
        "inconclusive QA never starts acceptance");
    var initial=store.Snapshot().Tasks.Single(t=>t.Id==extra.CardId).CodeQa!;
    var buildProof=$"PASS GitHub Actions · office-verify · {extra.CommitSha} · job 123 · PR #110";
    object? Supplement(CodeQaView q,string evidence)=>Call(store,"ClaimQaSupplement",project,q,"verified diff",evidence);
    Reject(409,()=>Supplement(initial,initial.Evidence!),"no repeated evidence");
    Reject(409,()=>Supplement(initial with {RunId=null},buildProof),"exact previous Luis run required");
    Reject(409,()=>Supplement(initial with {CommitSha=baseCommit},buildProof),"same reviewed SHA only");
    Reject(409,()=>Supplement(View(store,automatic)!.Qa!.Single(),buildProof.Replace(extra.CommitSha,autoQa.CommitSha)),"defect is final");
    var followup=Supplement(initial,buildProof)!;
    var nextLuis=(RuntimeRunView)followup.GetType().GetProperty("Run")!.GetValue(followup)!;
    Reject(409,()=>Supplement(initial,buildProof),"concurrent supplement blocked");
    Check(nextLuis.Id!=firstLuis.Id && Complete(store,nextLuis,Answer(extra.CommitSha)).Status=="succeeded" &&
        NextStage() is {PreviousReport.Decision:"inconclusive",Report.Decision:"passed"} secondReport &&
        secondReport.PreviousRunId==firstLuis.Id && secondReport.RunId==nextLuis.Id && secondReport.Evidence==buildProof,"two independent, preserved reports");
    Reject(409,()=>Supplement(initial,buildProof),"supplement not replayable");
    using(var audit=OpenDb())
    {
        SqlReject(audit,"UPDATE engineering_qa_supplements SET report=NULL","supplement immutable");
        SqlReject(audit,"DELETE FROM engineering_qa_supplements","supplement retained");
        SqlReject(audit,"UPDATE engineering_code_qa SET report=NULL WHERE status='inconclusive'","original report immutable");
    }
    foreach(var (person,n,stageDecision) in new[]{("steve",1,"approve"),("kitty",2,"approve"),("sam",3,"ready")})
        Check(Complete(store,TakeStage(person,n),Verdict(extra.CommitSha,stageDecision)).Status=="succeeded","supplement reviewed by "+person);
    var accepted=MergeCandidate();
    Check((bool)Call(store,"ReserveMerge",project,accepted)! &&
        (bool)Call(store,"ConfirmMerge",project,accepted,new string('1',40))!,"supplement must pass regular merge guards");
    Check(store.GetEngineeringTask(timedOut.Task).TaskStatus=="done" &&
        View(store,timedOut)!.Status=="blocked" && store.RuntimeRuns().Single(r=>r.Id==originalRun.Id).Status=="timeout",
        "merge closes the original card while retaining failed attempt");
    var merged=FinishTeam(101,'4');
    Check((bool)Call(store,"WaitMerge",merged,"waiting for CI")! && !(bool)Call(store,"WaitMerge",merged,"waiting for CI")!,
        "send blocker to Steve once");
    Check((bool)Call(store,"ReserveMerge",project,merged)! && !(bool)Call(store,"ReserveMerge",project,merged)! &&
        store.GetEngineeringTask(merged.TaskId).TaskStatus=="review","one reservation even under replay");
    var mergeSha=new string('6',40);
    Check((bool)Call(store,"ConfirmMerge",project,merged,mergeSha)! && !(bool)Call(store,"ConfirmMerge",project,merged,mergeSha)! &&
        store.GetEngineeringTask(merged.TaskId).TaskStatus=="done" &&
        store.Snapshot().Tasks.Single(t=>t.Id==merged.CardId) is {Status:"done",CodeQa.Merge.Status:"merged"} &&
        store.Snapshot().Messages.Count(m=>m.FromAgentId=="sam" && m.ToAgentId=="kitty" && m.TaskId==merged.TaskId)==1 &&
        !(bool)Call(store,"ObserveQaHead",merged,baseCommit)!,"confirmed result closes source and QA and informs Kitty once");
    var sent=FinishTeam(102,'3');
    Check((bool)Call(store,"ReserveMerge",project,sent)!,"simulate lost merge response");
    using(var proof=OpenDb())
    {
        SqlReject(proof,"UPDATE engineering_code_merges SET status='pending' WHERE status='submitted'","no retry after PUT");
        SqlReject(proof,"DELETE FROM engineering_code_merges","retain merge evidence");
    }
    var denied=FreshQa(95,'f');
    Call(store,"AwaitQaChecks",denied);
    Check(Call(store,"PendingCodeQa") is null,"CI wait throttles preflight without invoking Luis");
    Complete(store,TakeQa(denied),Answer(denied.CommitSha));
    Check(Complete(store,TakeStage("steve",1),Verdict(denied.CommitSha,"changes_requested")).Status=="succeeded" &&
        Call(store,"PendingAcceptance")==null && store.Snapshot().Messages.Any(m=>m.TaskId==denied.TaskId && m.ToAgentId=="sam" && m.FromAgentId=="steve"),
        "technical rejection stops product acceptance and informs Sam");
    var staleQa=FreshQa(96,'9');
    Complete(store,TakeQa(staleQa),Answer(staleQa.CommitSha));
    var staleStage=TakeStage("steve",1);
    Call(store,"ObserveQaHead",staleQa,baseCommit);
    Check(Complete(store,staleStage,Verdict(staleQa.CommitSha,"approve")).Status=="failed" &&
        Call(store,"PendingAcceptance")==null,"changed head while running blocks approval");
    var invalidQa=FreshQa(97,'8');
    Complete(store,TakeQa(invalidQa),Answer(invalidQa.CommitSha));
    Check(Complete(store,TakeStage("steve",1),Verdict(invalidQa.CommitSha,"ready")).Status=="failed" &&
        Call(store,"PendingAcceptance")==null,"Steve cannot issue PM decision");
    var unfinished=FreshQa(98,'7');
    Complete(store,TakeQa(unfinished),Answer(unfinished.CommitSha));
    TakeStage("steve",1);
    var wrong=FreshQa(93,'b');
    Check(Complete(store,TakeQa(wrong),Answer(baseCommit)).Status=="failed" &&
        store.Snapshot().Tasks.Single(t=>t.Id==wrong.CardId).CodeQa is { Status:"blocked",Report:null },
        "wrong SHA in QA response fails closed");
    var crash=FreshQa(94,'e');
    TakeQa(crash);
    var paused=Seed("victor");
    var pausedRun=Start(store,paused).Run!;
    Complete(store,pausedRun,proposal);
    var pausedCode=View(store,paused)!;
    Reserve(store,pausedCode);
    var pendingPost=PublishAndReview(Finish(store,pausedCode,true),44,'d');
    Complete(store,Take(pendingPost),"""{"decision":"approve","summary":"No findings.","findings":[]}""");
    Post(View(store,paused)!);
    using(var proof=OpenDb())
    {
        SqlReject(proof,"UPDATE engineering_code_reviews SET status='queued' WHERE pr_number=42","cannot replay terminal review");
        SqlReject(proof,"DELETE FROM engineering_code_reviews WHERE pr_number=43","review history cannot be erased");
    }
    var inFlight=Start(store,publishing);
    Complete(store,inFlight.Run!,proposal);
    var another=View(store,publishing)!;
    Reserve(store,another);
    Publish(Finish(store,another,true));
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
    var submitted=((CodeQaView[])Call(restarted,"PendingMerges")!).Single();
    Check(submitted.Merge?.Status=="submitted" && !(bool)Call(restarted,"ReserveMerge",project,submitted)! &&
        (bool)Call(restarted,"ConfirmMerge",project,submitted,new string('2',40))! &&
        ((CodeQaView[])Call(restarted,"PendingMerges")!).Length==0,"restart reconciles by readback only");
    Check(restarted.Snapshot().Tasks.Any(t=>t.CodeQa is {PrNumber:98, Acceptance:[{Status:"blocked"}]}) &&
        Call(restarted,"PendingAcceptance")==null,"restart interrupts acceptance without replay");
    Check(restarted.Snapshot().Tasks.Count(t=>t.CodeQa is {PrNumber:94, Status:"blocked",Report:null})==1 &&
        Call(restarted,"PendingCodeQa") is null && restarted.RuntimeRuns().Count(r=>r.AgentId=="luis")==12 &&
        restarted.Snapshot().Tasks.Single(t=>t.CodeQa?.PrNumber==110).CodeQa is
            {Status:"passed", PreviousReport.Decision:"inconclusive", Merge.Status:"merged"},
        "restart interrupts QA without duplicate assignment or request");
    Check(View(restarted,a)!.Qa!.Single() is { ChangedHead:not null, Report.Decision:"passed" },"historic QA preserved after restart");
    Check(View(restarted,recovery)?.Review is {Status:"commented",ReviewId:23} && View(restarted,recovery)!.Rounds![0].PriorReview.ReviewId==17 && Call(restarted,"PendingCodeReview") is null,"confirmed review survives restart");
    using(var proof=OpenDb()) Check((string?)Scalar(proof,"SELECT status FROM engineering_code_reviews WHERE pr_number=44")=="blocked","uncertain comment is never replayed");
    Check(View(restarted,recovery) is { Recovered:true, Publication.Status:"published" }, "published recovered proposal survives restart");
    Check(View(restarted,publishing)?.Publication?.Status=="blocked", "interrupted publication not retried");
    Check(View(restarted,a)!.Status=="applied" && View(restarted,a)!.Changes is {Length:2}, "applied evidence survives restart");
    Check(View(restarted,interrupted)!.Status=="blocked" && View(restarted,partial)!.Status=="blocked", "restart blocks running proposal and uncertain apply");
    Check(Start(restarted,interrupted).Run is null, "restart does not replay live provider");
    Reject(409, () => Reserve(restarted,View(restarted,partial)!),"interrupted apply never retries");
    using var c = OpenDb();
    Check((string?)Scalar(c,"PRAGMA integrity_check")=="ok" && Scalar(c,"PRAGMA foreign_key_check") is null,"integrity and foreign keys");
}
// One-shot permission. A manual card, demo card or hidden conversation cannot enter the PM list.
var cycleId=Guid.NewGuid().ToString("N");
var sourceId=Guid.NewGuid().ToString("N");
{
    const string earlier="tests/EngineeringCodeStoreContract/PriorLabelContract.cs";
    const string initial="  RequireEqual($\"{expected} · {label}\", value, \"check\");\n  Check(other);\n";
    const string suffix=" · READY";
    var expected=initial.Replace("{label}","{label}"+suffix);
    var scope=new ReviewRepair("cycle","task",10,baseCommit,"backend/Example.cs",Hash("module"),
        "NewLabelContract","PriorLabelContract",Hash(initial),suffix);
    string? Parse(string finding)=>(string?)typeof(ReviewRepair).GetMethod("RequestedSuffix",
        BindingFlags.Static|BindingFlags.NonPublic)!.Invoke(null,[earlier,finding]);
    bool Allowed(string after)=>(bool)typeof(ReviewRepair).GetMethod("PreservesTest",
        BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(scope,[initial,after])!;
    var finding=earlier+" (unchanged) — append «"+suffix+"»";
    Check(Parse(finding)==suffix && Parse("other/"+finding)==null && Parse(finding+" « · EXTRA»")==null &&
        Parse(finding.Replace("READY","R\\\""))==null,"one literal display suffix on the prior path only");
    Check(Allowed(expected) && Allowed(expected.ReplaceLineEndings("\r\n")) &&
        !Allowed(initial) && !Allowed(expected.Replace("RequireEqual","Contains")) &&
        !Allowed(expected.Replace("Check(other);","")) && !Allowed(initial.Replace("check","check"+suffix)) &&
        !Allowed(expected.Replace("READY","OTHER")),"preserve exact assertions, comments and negative cases");
    var redo=new BacklogCycle("id","delivery","Review","now",Contract:scope.Contract,Module:scope.Module,
        Analysis:"ok",Inventory:scope.Module,Followup:scope);
    EngineeringCodeBaseline[] files=[new(scope.Module,Hash("module"),"module"),new(earlier,Hash(initial),initial),
        new(redo.Path!,null,null)];
    bool Matches(BacklogCycle item,EngineeringCodeBaseline[] input)=>(bool)typeof(BacklogCycle).GetMethod("Matches",
        BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(item,[input])!;
    Check(Matches(redo,files) && Matches(JsonSerializer.Deserialize<BacklogCycle>(JsonSerializer.Serialize(redo))!,files) &&
        !Matches(redo with {Followup=null},files) && !Matches(redo with {Contract="OtherNewContract"},files) &&
        !Matches(redo,[files[0],files[1] with {BeforeSha256=Hash("other")},files[2]]) &&
        !Matches(redo,[files[0],files[2]]),"only the original module, earlier accepted test bytes and new contract");
    var proof=new CodeQaView("task","card",baseCommit,11,"passed",null,
        $"PASS GitHub Actions · office-verify · {baseCommit} · job 10 PASS isolated workspace: network, mounts, environment and SQLite\n"+
        "PASS backlog contract NewLabelContract\nPASS backlog contract PriorLabelContract\n",null,null,null,"now");
    Check(proof.Terminal==WorkspaceReport.Describe(baseCommit,11,"NewLabelContract",true),
        "both tests are recorded while the terminal identifies the new contract");
}
BacklogCycle cycle;
RuntimeRunView PlanRun(OfficeStore s,BacklogCycle state,string employee)
{
    var claim=Call(s,"ClaimBacklog",state)!;
    var run=(RuntimeRunView)claim.GetType().GetProperty("Run")!.GetValue(claim)!;
    var input=(AgentExecutionRequest)claim.GetType().GetProperty("Request")!.GetValue(claim)!;
    Check(run.AgentId==employee && input.Backlog?.Employee==employee && !input.IsOwnerChat &&
        input.Backlog.Text.Contains("Fixture backlog") && !input.Backlog.Text.Contains("Do not dispatch") &&
        Call(s,"ClaimBacklog",state) is null,"one dedicated "+employee+" lease, PM data only");
    return run;
}
using(var s=OpenStore())
{
    s.CreateTask(new("Do not dispatch","not a PM task","victor","high"));
    Reject(409,()=>Call(s,"StartBacklog",cycleId),"no eligible tasks");
    using(var proof=OpenDb()) Exec(proof,"""
        INSERT INTO tasks VALUES($source,'Fixture backlog','test scope','backlog','anna','high','now','now');
        INSERT INTO tasks VALUES($flow,'Epic','','review','steve','medium','now','now');
        INSERT INTO team_workflows VALUES($flow,$flow,'completed',3,NULL,'now','now');
        INSERT INTO product_workflows VALUES($flow,'planned',NULL,'now','now');
        INSERT INTO product_workflow_tasks VALUES($flow,1,$source);
        """,("$source",sourceId),("$flow",Guid.NewGuid().ToString("N")));
    Reject(409,()=>Call(s,"StartBacklog",cycleId),"analyst required before any dispatch");
    Call(s,"BindLive","squirry","codex-cli-squirry-v1");
    cycle=(BacklogCycle)Call(s,"StartBacklog",cycleId)!;
    Check(cycle.Phase=="select" && cycle.Equals(Call(s,"StartBacklog",cycleId)),"same client returns same cycle");
    Reject(409,()=>Call(s,"StartBacklog",Guid.NewGuid().ToString("N")),"single active cycle");
    var pm=PlanRun(s,cycle,"sam");
    Complete(s,pm,JsonSerializer.Serialize(new {number=1,reason=new string('я',520)}));
    cycle=(BacklogCycle)Call(s,"RecordBacklog",cycle with {Phase="blocked",Note="Не подтверждено обоснование Сэма."})!;
}
// Exercise the V33 constraint migration with a completed PM lease and an untouched ticket.
using(var old=OpenDb())
{
    var oldDdl=(string)Scalar(old,"SELECT sql FROM sqlite_master WHERE name='backlog_decisions'")!;
    Exec(old,"ALTER TABLE backlog_decisions RENAME TO decisions_fixture;");
    Exec(old,oldDdl.Replace("'squirry',","",StringComparison.Ordinal));
    Exec(old,"INSERT INTO backlog_decisions SELECT * FROM decisions_fixture; DROP TABLE decisions_fixture; UPDATE settings SET value='33' WHERE key='schema_version';");
}
using(var s=OpenStore())
{
    using(var migrated=OpenDb())
        Check((string?)Scalar(migrated,"SELECT value FROM settings WHERE key='schema_version'")=="36" &&
            Scalar(migrated,"PRAGMA foreign_key_check") is null,"V33 planning upgrade preserves references");
    Check(cycle.Equals(Call(s,"LatestBacklog")) && Call(s,"ClaimBacklog",cycle)==null,"restart never resends a paid planning request");
    var countBefore=s.RuntimeRuns().Length;
    Check(!(bool)Call(s,"ReconcileBacklogDecision",cycle with {Note="other failure"},project)!,"unrelated stop is not eligible");
    Check((bool)Call(s,"ReconcileBacklogDecision",cycle,project)! && !(bool)Call(s,"ReconcileBacklogDecision",cycle,project)!,
        "reconcile an untouched legacy ticket once");
    var plan=(BacklogCycle)Call(s,"LatestBacklog")!;
    Check(s.RuntimeRuns().Length==countBefore && plan.Reason?.Length==520 &&
        s.Snapshot().Tasks.Any(t=>t.AssigneeId=="steve" && t.Description.Contains(cycle.Note) && t.Status=="done"),
        "no replay, truncation or stale ticket");
    Check(plan.ParentId==sourceId && plan.Phase=="analysis","decision linked to original specialist card");
    Reject(409,()=>s.ChangeStatus(sourceId,"in_progress"),"parent reserved");
    var analyst=PlanRun(s,plan,"squirry");
    Check(analyst.RuntimeId=="codex-cli-squirry-v1","analyst uses dedicated GPT");
    Complete(s,analyst,"""{"analysis":"Verify clean and blocked content"}""");
    plan=(BacklogCycle)Call(s,"FinishBacklogPlan",plan,project)!;
    Check(plan.Phase=="plan" && plan.Analysis=="Verify clean and blocked content","analysis persisted for lead");
    var lead=PlanRun(s,plan,"steve");
    Complete(s,lead,"""{"module":"content","contract":"IsolatedStoreContract","title":"Store regression","criteria":"Verify isolation"}""");
    var delivery=(BacklogCycle)Call(s,"FinishBacklogPlan",plan,project)!;
    Check(delivery.Phase=="delivery" && delivery.Path=="tests/EngineeringCodeStoreContract/IsolatedStoreContract.cs" &&
        s.Snapshot().Tasks.Single(t=>t.Id==sourceId).Status=="in_progress","bounded slice leaves full task open");
    Reject(409,()=>Call(s,"RecordBacklog",plan),"stale update rejected");
    var id=delivery.TaskId!;
    var ws=s.ReserveEngineeringWorkspace(id,project).Task.WorkspaceId!;
    s.FinishEngineeringWorkspace(id,ws,true,"vo/task-"+id,baseCommit,null);
    Reject(409,()=>Start(s,(id,ws,id),baselines),"no scope substitution");
    Reject(409,()=>Start(s,(id,ws,id),[new(delivery.Path!,Hash("a"),"a")]),"new file only");
    Reject(409,()=>Start(s,(id,ws,id),[new(delivery.Path!,null,null)]),"test alone cannot replace product change");
    var product = new EngineeringCodeBaseline("backend/PublicationContent.cs",Hash("before"),"before");
    Reject(409,()=>Start(s,(id,ws,id),[product,new(delivery.Path!,Hash("a"),"a")]),"cannot overwrite prior test");
    Reject(409,()=>Start(s,(id,ws,id),[product with { Path="backend/Program.cs" },new(delivery.Path!,null,null)]),"cannot substitute product");
    var proposalRun=Start(s,(id,ws,id),[product,new(delivery.Path!,null,null)]).Run!;
    Reject(409,()=>Call(s,"TransferBacklog",delivery,project),"no transfer of active proposal");
    Call(s,"CompleteRun",proposalRun.Id,new AgentExecutionResult("timeout","No proposal"));
    var alternative=(BacklogCycle)Call(s,"TransferBacklog",delivery,project)!;
    Check(alternative.FirstTaskId==id && alternative.Path==delivery.Path &&
        s.GetEngineeringTask(alternative.TaskId!).AssigneeId=="foxy","timeout transfers same scope only once");
    Reject(409,()=>Call(s,"TransferBacklog",delivery,project),"no duplicate successor");
    var successor=alternative.TaskId!;
    var successorWs=s.ReserveEngineeringWorkspace(successor,project).Task.WorkspaceId!;
    s.FinishEngineeringWorkspace(successor,successorWs,true,"vo/task-"+successor,baseCommit,null);
    var retry=Start(s,(successor,successorWs,successor),[product,new(delivery.Path!,null,null)]).Run!;
    var subset=JsonSerializer.Serialize(new { changes=new[]{new {path=delivery.Path!,content="only a test"}} });
    Check(Complete(s,retry,subset).Status=="failed" && s.GetEngineeringTask(successor).TaskStatus=="in_progress",
        "developer cannot drop the product file from the proposal");
    var stopped=(BacklogCycle)Call(s,"RecordBacklog",alternative with { Phase="blocked",Note="Fixture stop" })!;
    Check(!stopped.Active && stopped.Equals(Call(s,"StartBacklog",cycleId)) &&
        s.Snapshot().Tasks.Any(t=>t.AssigneeId=="steve" && t.Description.Contains("Fixture stop")),"persistent escalation without replay");
    Reject(409,()=>Call(s,"StartBacklog",Guid.NewGuid().ToString("N")),"no dispatch of parent or successor");
}
// The queue resumes only an accepted PM parent, with no new run on replay.
using(var s=OpenStore())
{
    var seriesId=Guid.NewGuid().ToString("N");
    var queuedId=Guid.NewGuid().ToString("N");
    Reject(409,()=>Call(s,"StartQueue",seriesId),"no automatic replay of blocked work");
    var accepted=s.Snapshot().Tasks.Single(t=>t.CodeQa?.PrNumber==101).CodeQa!;
    var previous=new BacklogCycle(Guid.NewGuid().ToString("N"),"merged","Fixture","now",
        ParentId:sourceId,TaskId:accepted.TaskId,Contract:"FixtureSeriesContract",MergeSha:accepted.Merge!.MergeSha,PrNumber:101);
    using(var c=OpenDb()) Exec(c,"""
        INSERT INTO backlog_cycles VALUES($id,0,0,$parent,$child,$snapshot);
        INSERT INTO tasks VALUES($queued,'Fixture backlog next','queued','backlog','anna','medium','now','now');
        INSERT INTO product_workflow_tasks SELECT workflow_id,2,$queued FROM product_workflow_tasks WHERE task_id=$parent;
        """,("$id",previous.Id),("$parent",sourceId),("$child",accepted.TaskId),
        ("$snapshot",JsonSerializer.Serialize(previous)),("$queued",queuedId));
    var first=(BacklogCycle)Call(s,"StartQueue",seriesId)!;
    Check(first.Phase=="analysis" && first.ParentId==sourceId && first.Remaining==queuedId &&
        first.Equals(Call(s,"StartQueue",seriesId)),"continue last accepted parent before frozen PM list");
    Reject(409,()=>Call(s,"StartBacklog",seriesId),"queue cannot replay as single cycle");
    var analyst=PlanRun(s,first,"squirry");
    Complete(s,analyst,"""{"analysis":"One missing scenario"}""");
    var planning=(BacklogCycle)Call(s,"FinishBacklogPlan",first,project)!;
    planning=(BacklogCycle)Call(s,"RecordBacklog",planning with {Inventory="backend/PublicationHistory.cs,frontend/usage.js"})!;
    var lead=PlanRun(s,planning,"steve");
    Complete(s,lead,"""{"module":"backend/PublicationHistory.cs","title":"Validate series","criteria":"Check history","contract":"AnotherSeriesContract"}""");
    var slice=(BacklogCycle)Call(s,"FinishBacklogPlan",planning,project)!;
    Check(slice.Phase=="delivery" && slice.Paths[0]=="backend/PublicationHistory.cs","planning beyond original modules");
    var verify=(BacklogCycle)Call(s,"RecordBacklog",slice with {Phase="assess",TaskId=accepted.TaskId,
        Contract=previous.Contract,PrNumber=101,MergeSha=previous.MergeSha})!;
    Reject(409,()=>Call(s,"ClaimBacklog",verify with {MergeSha=new string('a',40)}),"no assessment on wrong proof");
    var po=PlanRun(s,verify,"kitty");
    Complete(s,po,"""{"decision":"done","reason":"verified scope"}""");
    var next=(BacklogCycle)Call(s,"FinishBacklogPlan",verify,project)!;
    Check(next.Phase=="select" && next.Series==seriesId && next.Id!=seriesId &&
        s.Snapshot().Tasks.Single(t=>t.Id==sourceId).Status=="done","verified owner acceptance starts next PM selection");
    Reject(409,()=>Call(s,"StopQueue",Guid.NewGuid().ToString("N")),"stop locked to current queue");
    Check((bool)Call(s,"StopQueue",seriesId)! && (bool)Call(s,"QueueStopping",seriesId)!,"durable stop request");
    var pm=PlanRun(s,next,"sam");
    Complete(s,pm,"""{"number":1,"reason":"ready now"}""");
    var check=(BacklogCycle)Call(s,"FinishBacklogPlan",next,project)!;
    var analysis=PlanRun(s,check,"squirry");
    Complete(s,analysis,"""{"blocked":"Missing proof"}""");
    var held=(BacklogCycle)Call(s,"FinishBacklogPlan",check,project)!;
    Check(!held.Active && held.Phase=="blocked" && s.Snapshot().Tasks.Single(t=>t.Id==queuedId).Status=="backlog",
        "unsupported item is not marked done and cannot cause an infinite replay");

    BacklogCycle RefuseSelection(string output,bool legacy=false)
    {
        var current=(BacklogCycle)Call(s,"StartQueue",Guid.NewGuid().ToString("N"))!;
        Complete(s,PlanRun(s,current,"sam"),output);
        return legacy
            ? (BacklogCycle)Call(s,"RecordBacklog",current with {Phase="blocked",Note="Нет однозначного решения sam"})!
            : (BacklogCycle)Call(s,"FinishBacklogPlan",current,project)!;
    }
    var invalid=RefuseSelection("""{"blocked":"conflict","number":1}""");
    Check(invalid.Phase=="blocked" && invalid.Assessment is null && invalid.ParentId is null,
        "mixed selection and refusal cannot select a parent");
    var unsafeReason=RefuseSelection(JsonSerializer.Serialize(new {blocked="gh"+"p_"+"test-marker"}));
    Check(unsafeReason.Assessment is null && !unsafeReason.Note.Contains("test-marker"),"unsafe reason stays out of ticket");
    var refusal=RefuseSelection("""{"blocked":"Host proof required"}""");
    Check(refusal.Phase=="blocked" && refusal.Assessment=="Host proof required" && refusal.ParentId==queuedId &&
        s.Snapshot().Tasks.Count(t=>t.AssigneeId=="steve" && t.Description.Contains("Host proof required"))==1,
        "explicit PM refusal reaches lead and leaves the selected item in backlog");
    var stale=RefuseSelection("""{"blocked":"Stale explanation"}""",true);
    using(var c=OpenDb()) Exec(c,"UPDATE tasks SET description='new scope' WHERE id=$id",("$id",queuedId));
    Check(!(bool)Call(s,"ReconcileBacklogDecision",stale,project)!,"changed PM snapshot prevents reconciliation");
    var legacy=RefuseSelection("""{"blocked":"Environment evidence missing"}""",true);
    var ticket=s.Snapshot().Tasks.Single(t=>t.AssigneeId=="steve" && t.Description.Contains(legacy.Id));
    var before=s.RuntimeRuns().Length;
    Check((bool)Call(s,"ReconcileBacklogDecision",legacy,project)! && !(bool)Call(s,"ReconcileBacklogDecision",legacy,project)!,
        "restore reason exactly once");
    var restored=(BacklogCycle)Call(s,"LatestBacklog")!;
    var open=s.Snapshot().Tasks;
    Check(restored.Phase=="blocked" && restored.ParentId==queuedId && restored.Assessment=="Environment evidence missing" &&
        open.Count(t=>t.AssigneeId=="steve" && t.Description.Contains(legacy.Id))==1 &&
        open.Any(t=>t.Id==ticket.Id && t.Status=="backlog" && t.Description.Contains(restored.Assessment)) &&
        open.Single(t=>t.Id==queuedId).Status=="backlog" && s.RuntimeRuns().Length==before,
        "same open ticket, no delivery, no paid replay");
    var secondId=Guid.NewGuid().ToString("N");
    using(var c=OpenDb()) Exec(c,"""
        INSERT INTO tasks VALUES($second,'Fixture backlog other','queued','backlog','anna','medium','now','now');
        INSERT INTO product_workflow_tasks SELECT workflow_id,3,$second FROM product_workflow_tasks WHERE task_id=$first;
        """,("$second",secondId),("$first",queuedId));
    var all=RefuseSelection("""{"blocked":"No ready candidates"}""");
    Check(all.Phase=="blocked" && all.ParentId is null && all.Assessment=="No ready candidates",
        "a queue-wide refusal never guesses which candidate to assign");

    // A PM hold plus a separate PO hold after a verified delivery.
    var another=(BacklogCycle)Call(s,"StartQueue",Guid.NewGuid().ToString("N"))!;
    Complete(s,PlanRun(s,another,"sam"),"""{"number":2,"reason":"second scope"}""");
    var selected=(BacklogCycle)Call(s,"FinishBacklogPlan",another,project)!;
    Complete(s,PlanRun(s,selected,"squirry"),"""{"analysis":"Test the integration"}""");
    var spec=(BacklogCycle)Call(s,"FinishBacklogPlan",selected,project)!;
    Complete(s,PlanRun(s,spec,"steve"),"""{"module":"audit","contract":"AnotherAuditContract","title":"Proof","criteria":"Verify results"}""");
    var work=(BacklogCycle)Call(s,"FinishBacklogPlan",spec,project)!;
    var pending=(BacklogCycle)Call(s,"RecordBacklog",work with {Phase="assess",TaskId=accepted.TaskId,
        Contract=previous.Contract,PrNumber=101,MergeSha=previous.MergeSha})!;
    Complete(s,PlanRun(s,pending,"kitty"),"""{"decision":"blocked","reason":"Need technical scope"}""");
    var after=(BacklogCycle)Call(s,"FinishBacklogPlan",pending,project)!;
    Check(after.Phase=="select","regular queue can pass a PO hold");
    Call(s,"RecordBacklog",after with {Phase="blocked",Note="Other failure"});
    var recoveryId=Guid.NewGuid().ToString("N");
    var repair=(BacklogCycle)Call(s,"StartRecovery",recoveryId)!;
    Check(repair.Phase=="resolve" && repair.Repair?.Ticket==ticket.Id && repair.ParentId==queuedId &&
        repair.Equals(Call(s,"StartRecovery",recoveryId)),"recovery accepts original PM assignment only once");
    Reject(409,()=>Call(s,"StartQueue",recoveryId),"plain request cannot replay recovery");
    Reject(409,()=>s.ChangeStatus(ticket.Id,"review"),"active technical assignment is reserved");
    var decision=PlanRun(s,repair,"steve");
    Complete(s,decision,"""{"resume":"Verified host now available"}""");
    var runsBefore=s.RuntimeRuns().Length;
    var retry=(BacklogCycle)Call(s,"FinishBacklogPlan",repair,project)!;
    Check(retry.Id!=repair.Id && retry.Phase=="analysis" && retry.Repair==repair.Repair &&
        retry.Reason=="Verified host now available" && s.RuntimeRuns().Length==runsBefore &&
        s.Snapshot().Tasks.Single(t=>t.Id==ticket.Id).Status=="in_progress","plan alone cannot close an escalation");
    Complete(s,PlanRun(s,retry,"squirry"),"""{"analysis":"Verify isolation in CI"}""");
    var leadBack=(BacklogCycle)Call(s,"FinishBacklogPlan",retry,project)!;
    var interruptedPlan=PlanRun(s,leadBack,"steve");
    const string unconfirmed="Claude Code не подтвердил ожидаемую сессию и единственный завершённый ответ.";
    Call(s,"CompleteRun",interruptedPlan.Id,new AgentExecutionResult("failed",unconfirmed));
    var legacyStop=(BacklogCycle)Call(s,"RecordBacklog",leadBack with {Phase="blocked",Note="Нет подтверждённого решения steve (failed). Повтора нет."})!;
    Reject(409,()=>Call(s,"ResumeLeadPlan",Guid.NewGuid().ToString("N")),"wrong checkpoint cannot restart a lead plan");
    var restoredPlan=(BacklogCycle)Call(s,"ResumeLeadPlan",legacyStop.Id)!;
    Check(restoredPlan.Analysis==leadBack.Analysis && restoredPlan.Repair==leadBack.Repair && restoredPlan.BaseSha is null &&
        restoredPlan.PreviousPlan==leadBack.Id && restoredPlan.Equals(Call(s,"ResumeLeadPlan",leadBack.Id)) &&
        s.RuntimeRuns().Single(r=>r.Id==interruptedPlan.Id).Status=="failed","single continuation with failed attempt retained");
    leadBack=restoredPlan;
    Complete(s,PlanRun(s,leadBack,"steve"),"""{"module":"content","contract":"WorkspaceScopeContract","title":"Isolation","criteria":"Check results"}""");
    var resumed=(BacklogCycle)Call(s,"FinishBacklogPlan",leadBack,project)!;
    Check(resumed.Phase=="delivery" && resumed.ParentId==queuedId && resumed.TaskId!=null,"separate planning lease returns item to engineering");
    var verifyAgain=(BacklogCycle)Call(s,"RecordBacklog",resumed with {Phase="assess",TaskId=accepted.TaskId,
        Contract=previous.Contract,PrNumber=101,MergeSha=previous.MergeSha})!;
    Complete(s,PlanRun(s,verifyAgain,"kitty"),"""{"decision":"done","reason":"verified delivery"}""");
    var last=(BacklogCycle)Call(s,"FinishBacklogPlan",verifyAgain,project)!;
    Check(last.Phase=="resolve" && last.ParentId==secondId && last.Repair?.Source==pending.Id &&
        s.Snapshot().Tasks.Where(t=>t.Id==ticket.Id || t.Id==queuedId).Count(t=>t.Status=="done")==2,
        "one verified repair closes both cards and advances to PO escalation");
    Complete(s,PlanRun(s,last,"steve"),"""{"resume":"Technical path"}""");
    var reviewItem=(BacklogCycle)Call(s,"FinishBacklogPlan",last,project)!;
    Complete(s,PlanRun(s,reviewItem,"squirry"),"""{"analysis":"Check technical solution"}""");
    var secondPlan=(BacklogCycle)Call(s,"FinishBacklogPlan",reviewItem,project)!;
    var failedPlan=PlanRun(s,secondPlan,"steve");
    Call(s,"CompleteRun",failedPlan.Id,new AgentExecutionResult("failed",unconfirmed));
    var automatic=(BacklogCycle)Call(s,"FinishBacklogPlan",secondPlan,project)!;
    Check(automatic.PreviousPlan==secondPlan.Id && automatic.Phase=="plan" && automatic.TaskId is null,
        "one automatic replacement only before an engineering task exists");
    Complete(s,PlanRun(s,automatic,"steve"),"""{"blocked":"Still no access"}""");
    var deferred=(BacklogCycle)Call(s,"FinishBacklogPlan",automatic,project)!;
    Reject(409,()=>Call(s,"ResumeLeadPlan",automatic.Id),"an explicit refusal cannot restart");
    Check(!deferred.Active && deferred.Phase=="blocked" && deferred.Assessment=="Still no access" &&
        s.Snapshot().Tasks.Count(t=>t.AssigneeId=="steve" && t.Title=="Разобрать блокировку цикла "+pending.Id[..8])==1,
        "same unresolved ticket stays open without a loop or duplicate");
}
// Persistent pickup is opt-in. Office restart, simultaneous ticks, negative
// decisions and unrelated cards must not cause extra paid turns.
var fresh=Guid.NewGuid().ToString("N");
var later=Guid.NewGuid().ToString("N");
void AddProduct(string id)
{
    using var proof=OpenDb();
    Exec(proof,"""
        INSERT INTO tasks VALUES($source,'Fixture backlog pickup','test scope','backlog','anna','high','now','now');
        INSERT INTO tasks VALUES($flow,'Epic','','review','steve','medium','now','now');
        INSERT INTO team_workflows VALUES($flow,$flow,'completed',3,NULL,'now','now');
        INSERT INTO product_workflows VALUES($flow,'planned',NULL,'now','now');
        INSERT INTO product_workflow_tasks VALUES($flow,1,$source);
        """,("$source",id),("$flow",Guid.NewGuid().ToString("N")));
}
using(var s=OpenStore())
{
    var off=(PickupMode)Call(s,"Pickup")!;
    Check(!off.Enabled && Call(s,"PickupNext",project)==null,"idle by default");
    Reject(409,()=>Call(s,"SetPickup",true,"stale"),"reject stale consent");
    var on=(PickupMode)Call(s,"SetPickup",true,off.Revision)!;
    Check(on.Enabled && on.Equals(Call(s,"SetPickup",true,off.Revision)) &&
        Call(s,"PickupNext",project)==null,"empty scan skips demo, holds and non-product tasks");
    AddProduct(fresh);
}
using(var s=OpenStore())
{
    var before=s.RuntimeRuns().Length;
    Check(((PickupMode)Call(s,"Pickup")!).Enabled && Call(s,"PickupNext",project with {BaseBranch="other"})==null,
        "consent survives restart and cannot target another branch");
    var attempts=Enumerable.Range(0,2).Select(i=>Task.Run(()=>Call(s,"PickupNext",project))).ToArray();
    Task.WaitAll(attempts);
    var picked=attempts.Select(t=>t.Result).OfType<BacklogCycle>().Single();
    Check(picked.Automatic && picked.ParentId==fresh && picked.Phase=="select" && s.RuntimeRuns().Length==before,
        "a single durable reservation precedes any call");
    AddProduct(later);
    Check(Call(s,"PickupNext",project)==null,"new work cannot overlap the current task");
    Complete(s,PlanRun(s,picked,"sam"),"""{"number":1,"reason":"Ready"}""");
    var analyzed=(BacklogCycle)Call(s,"FinishBacklogPlan",picked,project)!;
    Check(analyzed.Phase=="analysis" && analyzed.ParentId==fresh,"new arrivals cannot change the frozen candidate");
    Call(s,"RecordBacklog",analyzed with {Phase="blocked",Note="test failure"});
    var next=(BacklogCycle)Call(s,"PickupNext",project)!;
    Check(next.ParentId==later && next.Series!=picked.Series,"failed card stays parked and next arrival is picked");
    var token=((PickupMode)Call(s,"Pickup")!).Revision;
    Check((bool)Call(s,"StopQueue",next.Series)! && !((PickupMode)Call(s,"Pickup")!).Enabled,
        "stop also prevents a new automatic series");
    Reject(409,()=>Call(s,"SetPickup",true,token),"stale dashboard cannot re-enable pickup");
    Call(s,"RecordBacklog",next with {Phase="blocked",Note="stopped"});
    var off=(PickupMode)Call(s,"Pickup")!;
    var on=(PickupMode)Call(s,"SetPickup",true,off.Revision)!;
    Check(Call(s,"PickupNext",project)==null && s.RuntimeRuns().Length==before+1,
        "no repeated requests after stop and restart");
    Call(s,"SetPickup",false,on.Revision);
}
// A lost POST response leaves an immutable blocked publication, then one
// recovery receipt for that same task, scope and commit. No provider or Git calls.
BacklogCycle lost;
object receipt;
using(var s=OpenStore())
{
    AddProduct(Guid.NewGuid().ToString("N"));
    var off=(PickupMode)Call(s,"Pickup")!;
    Call(s,"SetPickup",true,off.Revision);
    var pick=(BacklogCycle)Call(s,"PickupNext",project)!;
    var work=(BacklogCycle)Call(s,"RecordBacklog",pick with {BaseSha=baseCommit})!;
    foreach(var (employee,answer) in new[]{
        ("sam","""{"number":1,"reason":"ready"}"""),
        ("squirry","""{"analysis":"Test PR delivery"}"""),
        ("steve","""{"module":"content","contract":"ReceiptFixtureContract","title":"Receipt","criteria":"Check receipt"}""")})
    {
        Complete(s,PlanRun(s,work,employee),answer);
        work=(BacklogCycle)Call(s,"FinishBacklogPlan",work,project)!;
    }
    var id=work.TaskId!;
    var ws=s.ReserveEngineeringWorkspace(id,project).Task.WorkspaceId!;
    s.FinishEngineeringWorkspace(id,ws,true,"vo/task-"+id,baseCommit,null);
    var src=new EngineeringCodeBaseline("backend/PublicationContent.cs",Hash("before"),"before");
    var claim=Start(s,(id,ws,id),[src,new(work.Path!,null,null)]).Run!;
    var body=JsonSerializer.Serialize(new {changes=new[]{new {path=src.Path,content="after"},new {path=work.Path!,content="test"}}});
    Complete(s,claim,body);
    var proposed=View(s,(id,ws,id))!;
    Reserve(s,proposed);
    var applied=Finish(s,proposed,true);
    Call(s,"ReserveCodePublication",project,id,ws,applied.RunId,applied.ProposalSha256);
    var committed=(EngineeringCodeView)Call(s,"RecordCodeCommit",project,applied,new string('4',40))!;
    var failure=new EngineeringPullRequestResult(false,null,null,"github_pull_request_creation_unconfirmed");
    var blocked=(EngineeringCodeView)Call(s,"FinishCodePublication",project,committed,failure,true,true)!;
    lost=(BacklogCycle)Call(s,"RecordBacklog",work with {Phase="blocked",Note=blocked.Publication!.Error!})!;
}
// Reopen an actual blocked record without the V36 receipt table or view.
using(var fixture=OpenDb())
{
    Exec(fixture,"""
        DROP TRIGGER engineering_code_review_grant;
        DROP VIEW effective_code_publications;
        DROP TABLE backlog_pr_receipts;
        CREATE TRIGGER engineering_code_review_grant BEFORE INSERT ON engineering_code_reviews
            BEGIN SELECT RAISE(ABORT,'V35 cannot consume receipt'); END;
        UPDATE settings SET value='35' WHERE key='schema_version';
        """);
}
using(var s=OpenStore())
{
    Check(Call(s,"PendingPrRecovery",project,lost with {BaseSha=new string('5',40)})==null &&
        Call(s,"PendingPrRecovery",project,lost with {Automatic=false})==null,"no stale or manual PR repair");
    var mode=(PickupMode)Call(s,"Pickup")!;
    var paused=(PickupMode)Call(s,"SetPickup",false,mode.Revision)!;
    Check(Call(s,"PendingPrRecovery",project,lost)==null,"off prevents PR recovery");
    Call(s,"SetPickup",true,paused.Revision);
    receipt=Call(s,"PendingPrRecovery",project,lost) ?? throw new Exception("Missing receipt");
    var races=Enumerable.Range(0,2).Select(i=>Task.Run(()=>(bool)Call(s,"ReservePrRecovery",project,lost,receipt)!)).ToArray();
    Task.WaitAll(races);
    Check(races.Count(r=>r.Result)==1,"only one publication recovery across simultaneous ticks");
}
using(var s=OpenStore())
{
    var countBefore=s.RuntimeRuns().Length;
    Check(Call(s,"PendingPrRecovery",project,lost)==null && !(bool)Call(s,"ReservePrRecovery",project,lost,receipt)!,
        "reservation survives restart and does not resend POST");
    var ok=new EngineeringPullRequestResult(true,303,"https://github.com/PlatonovLex/virtual-office/pull/303",null);
    Check(!(bool)Call(s,"ConfirmPrRecovery",project,lost,receipt,ok with {Number=304})! &&
        !(bool)Call(s,"ConfirmPrRecovery",project,lost,receipt,ok with {Success=false})! &&
        s.GetEngineeringTask(lost.TaskId!).TaskStatus=="in_progress","unverified receipt cannot advance the task");
    Check((bool)Call(s,"ConfirmPrRecovery",project,lost,receipt,ok)! &&
        !(bool)Call(s,"ConfirmPrRecovery",project,lost,receipt,ok)! &&
        Call(s,"LatestBacklog") is BacklogCycle {Phase:"delivery",PrNumber:303} &&
        Call(s,"GetEngineeringCode",lost.TaskId) is EngineeringCodeView {Review.Status:"queued",CorrectionEnabled:true} &&
        s.RuntimeRuns().Length==countBefore,"verified recovery queues independent review exactly once without repeating the proposal");
    using var proof=OpenDb();
    Check((string?)Scalar(proof,"SELECT status FROM engineering_code_publications WHERE task_id='"+lost.TaskId+"'")=="blocked" &&
        (string?)Scalar(proof,"SELECT status FROM tasks WHERE id=(SELECT ticket FROM backlog_pr_receipts)")=="done" &&
        Scalar(proof,"PRAGMA foreign_key_check")==null,"first failure is immutable and Steve's ticket is closed");
    SqlReject(proof,"UPDATE backlog_pr_receipts SET pr_number=304","cannot replace confirmed PR");
    SqlReject(proof,"DELETE FROM backlog_pr_receipts","cannot erase receipt");
}
BacklogContracts.Run(root,schema,project);
Console.WriteLine($"PASS {count} scoped code store assertions (disposable fixture only)");
