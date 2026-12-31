using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using VirtualOffice.Api;

if (args.Length != 2) throw new ArgumentException("Expected disposable QA directory and schema.");
var root = Path.GetFullPath(args[0]);
if (!Directory.Exists(root) || !Path.GetFileName(root).StartsWith("pr-review-store-", StringComparison.Ordinal) ||
    Path.GetFileName(Path.GetDirectoryName(root)) != ".runs" || Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(root))) != "qa")
    throw new ArgumentException("Expected fresh qa/.runs/pr-review-store-* directory.");
for (var directory = new DirectoryInfo(root); directory is not null; directory = directory.Parent)
    if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) throw new ArgumentException("Reparse fixture path.");
var db = Path.Combine(root, "fixture.db");
if (File.Exists(db)) throw new ArgumentException("Fixture database already exists.");
var schema = Path.GetFullPath(args[1]);
const string content = "# Synthetic Markdown\n\nReview evidence through a pull request.\n";
const string verdict = """{"decision":"changes_requested","summary":"Add a test description","findings":["Missing test evidence."]}""";
var project = new EngineeringProject("virtual-office","QA only",Path.Combine(root,"synthetic"),"git@github.com:PlatonovLex/virtual-office.git","main");
var sha = Hash(content);
var fingerprint = Hash(JsonSerializer.Serialize(new[]{project.Id,project.RepositoryPath,project.RemoteUrl,project.BaseBranch}));
var baseCommit = new string('a',40); var commit = new string('b',40);
var tasks = Enumerable.Range(1,11).Select(i=>new Fixture(Guid.NewGuid().ToString("N"),Guid.NewGuid().ToString("N"),
    Guid.NewGuid().ToString("N"),Guid.NewGuid().ToString("N"),Guid.NewGuid().ToString("N"),i)).ToArray();
var (a,b,c,d,e,f,g,h)=(tasks[0],tasks[1],tasks[2],tasks[3],tasks[4],tasks[5],tasks[6],tasks[7]);
var (i,j,k)=(tasks[8],tasks[9],tasks[10]);
var pass=0;
void Check(bool ok,string name) { if(!ok) throw new Exception("FAIL "+name); pass++; Console.WriteLine("PASS "+name); }
static string Hash(string s)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
OfficeStore OpenStore()=>new(db,schema,new DeterministicDemoAdapter());
SqliteConnection OpenDb(){var conn=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=db,ForeignKeys=true,Pooling=false}.ToString());conn.Open();return conn;}
static object? Scalar(SqliteConnection c,string sql){using var cmd=c.CreateCommand();cmd.CommandText=sql;return cmd.ExecuteScalar();}
static void Exec(SqliteConnection c,string sql,params (string,object)[] parameters){using var cmd=c.CreateCommand();cmd.CommandText=sql;foreach(var(k,v)in parameters)cmd.Parameters.AddWithValue(k,v);cmd.ExecuteNonQuery();}
static object? Call(OfficeStore s,string name,params object?[] parameters)
{
    var method=typeof(OfficeStore).GetMethod(name,BindingFlags.Instance|BindingFlags.NonPublic)??throw new Exception("Missing "+name);
    try{return method.Invoke(s,parameters);}catch(TargetInvocationException ex)when(ex.InnerException is not null){System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();throw;}
}
void Reject(int status,Action a,string label){try{a();}catch(OfficeApiException ex)when(ex.Status==status){Check(true,label);return;}throw new Exception("FAIL expected "+status+": "+label);}
void Seed(SqliteConnection c,Fixture x,bool published=true,string? peerAuthor=null)
{
    var author=peerAuthor??"victor";
    var authorRuntime=author=="foxy"?"claude-code-foxy-sonnet-v1":"codex-cli-victor-v1";
    Exec(c,"""
        INSERT INTO tasks VALUES($task,'Review fixture','Synthetic','backlog',$author,'medium','now','now');
        INSERT INTO engineering_tasks VALUES($task,'virtual-office',$fingerprint,'ready',$workspace,$author,$branch,$base,NULL,'now','now');
        """,("$task",x.Task),("$workspace",x.Workspace),("$fingerprint",fingerprint),("$branch","vo/task-"+x.Task),
        ("$base",baseCommit),("$author",author));
    if(peerAuthor is not null)
        Exec(c,"""
            INSERT INTO engineering_peer_assignments(task_id,author_id,author_runtime_id,reviewer_id,reviewer_runtime_id,created_at)
            VALUES($task,$author,$authorRuntime,$reviewer,$reviewerRuntime,'now');
            """,("$task",x.Task),("$author",author),("$authorRuntime",authorRuntime),
            ("$reviewer",author=="foxy"?"victor":"foxy"),("$reviewerRuntime",author=="foxy"?"codex-cli-victor-v1":"claude-code-foxy-sonnet-v1"));
    Exec(c,"""
        UPDATE tasks SET status='review' WHERE id=$task;
        INSERT INTO work_items VALUES($work,$task,$author,'completed',1,NULL,NULL,'now','now');
        INSERT INTO agent_runs VALUES($run,$work,$task,$author,$authorRuntime,1,1,'succeeded','now','now',NULL,'policy',NULL);
        INSERT INTO engineering_document_runs VALUES($task,$client,$workspace,$fingerprint,$branch,$base,$work,$run,'applied',
            'docs/github-publishing-policy.md',$content,$sha,NULL,'now','now','now');
        """,("$task",x.Task),("$workspace",x.Workspace),("$client",x.Client),("$work",x.Work),("$run",x.Run),
        ("$fingerprint",fingerprint),("$branch","vo/task-"+x.Task),("$base",baseCommit),("$content",content),("$sha",sha),
        ("$author",author),("$authorRuntime",authorRuntime));
    if(published)
        Exec(c,"""
            INSERT INTO engineering_document_publications(task_id,workspace_id,document_run_id,document_sha256,status,commit_sha,
                pr_number,pr_url,created_at,updated_at,committed_at,pushed_at)
            VALUES($task,$workspace,$run,$sha,'pr_created',$commit,$number,$url,'now','now','now','now');
            """,("$task",x.Task),("$workspace",x.Workspace),("$run",x.Run),("$sha",sha),("$commit",commit),("$number",x.Number),("$url",x.Url));
}
EngineeringPrReviewView? View(OfficeStore s,Fixture x)=>(EngineeringPrReviewView?)Call(s,"GetEngineeringPrReview",x.Task);
string[] Pending(OfficeStore s)=>(string[])Call(s,"PendingEngineeringPrReviews")!;
RuntimeRunView? Start(OfficeStore s,Fixture x,string? c=null,int? n=null,string? text=null,EngineeringProject? p=null)
{
    var result=Call(s,"StartEngineeringPrReview",x.Task,p??project,sha,text??content,c??commit,n??x.Number)!;
    var claim=result.GetType().GetProperty("Claim")!.GetValue(result);
    return claim is null?null:(RuntimeRunView)claim.GetType().GetProperty("Run")!.GetValue(claim)!;
}
RuntimeRunView Retry(OfficeStore s,Fixture x,string previous,string? c=null,int? n=null,string? text=null,EngineeringProject? p=null)
{
    var result=Call(s,"RetryEngineeringPrReview",x.Task,p??project,sha,text??content,c??commit,n??x.Number,previous)!;
    var claim=result.GetType().GetProperty("Claim")!.GetValue(result)??throw new Exception("Missing fresh retry claim");
    return (RuntimeRunView)claim.GetType().GetProperty("Run")!.GetValue(claim)!;
}
RuntimeRunView Fail(OfficeStore s,RuntimeRunView run,string outcome="timeout")=>(RuntimeRunView)Call(s,"CompleteRun",run.Id,
    new AgentExecutionResult(outcome,"Synthetic failed review",run.SessionRef))!;
RuntimeRunView Complete(OfficeStore s,RuntimeRunView run,string output=verdict)=>(RuntimeRunView)Call(s,"CompleteRun",run.Id,
    new AgentExecutionResult("succeeded",output,run.SessionRef??Guid.NewGuid().ToString("D")))!;
EngineeringPrReviewView Reserve(OfficeStore s,Fixture x)=>(EngineeringPrReviewView)Call(s,"ReserveEngineeringPrReviewComment",x.Task,commit,x.Number)!;
EngineeringPrReviewView Finish(OfficeStore s,Fixture x,long? id=null,string? url=null,string? error=null)
    =>(EngineeringPrReviewView)Call(s,"FinishEngineeringPrReviewComment",x.Task,commit,x.Number,id,url,error)!;
EngineeringPrReviewView Block(OfficeStore s,Fixture x,string error="Remote HEAD no longer matches")
    =>(EngineeringPrReviewView)Call(s,"BlockPendingEngineeringPrReview",x.Task,project,sha,commit,x.Number,error)!;
int Handoffs(OfficeStore s,Fixture x)=>s.Snapshot().Messages.Count(m=>m.TaskId==x.Task&&m.FromAgentId=="steve"&&m.ToAgentId=="victor");

using(var initial=OpenStore()){}
using(var conn=OpenDb())
{
    Exec(conn,"DROP TRIGGER engineering_revision_campaigns_identity; DROP TABLE engineering_revision_author_retries; DROP TABLE engineering_document_revisions; DROP TABLE engineering_revision_campaigns; DROP TABLE engineering_pr_review_retries; DROP TABLE engineering_pr_reviews; UPDATE settings SET value='17' WHERE key='schema_version';");
    Exec(conn,"UPDATE agents SET runtime_id='codex-cli-victor-v1' WHERE id='victor'; UPDATE agents SET runtime_id='claude-code-sonnet-v1' WHERE id='steve';");
    foreach(var x in tasks)Seed(conn,x,x!=h);
}
using(var s=OpenStore())
{
    Check(!(bool)Call(s,"EngineeringPrReviewAutomationEnabled")!&&Pending(s).Length==0,"V17 migration preserves publication, explicit PR review opt-in off");
    Reject(409,()=>Start(s,a),"disabled PR review cannot invoke Steve");
    Check((bool)Call(s,"SetEngineeringPrReviewAutomation",true)!&&Pending(s).Length==10,"published exact eligible cards only");
    Reject(409,()=>Start(s,h),"missing PR cannot invoke model");
    Reject(409,()=>Start(s,a,c:baseCommit),"pinned base not reviewable head");
    Reject(409,()=>Start(s,a,n:b.Number),"wrong PR number fenced");
    Reject(400,()=>Start(s,a,text:content+" changed"),"content hash fenced");
    Reject(409,()=>Start(s,a,p:project with {RemoteUrl="git@github.com:other/repo.git"}),"foreign project rejected");
    Reject(409,()=>Call(s,"StartEngineeringDocumentReview",a.Task,project,sha,content),"PR-first route cannot run old local review");
    var r=Start(s,a)!;
    Check(r.AgentId=="steve"&&r.RuntimeId=="claude-code-sonnet-v1"&&r.TaskId!=a.Task&&View(s,a)?.Status=="running","isolated permanent Steve claim");
    using(var conn=OpenDb())Check(DateTimeOffset.Parse((string)Scalar(conn,$"SELECT lease_expires_at FROM work_items WHERE id='{r.WorkItemId}'")!)-DateTimeOffset.Parse(r.CreatedAt)>TimeSpan.FromSeconds(320),"PR first attempt receives extended lease");
    Check(!s.Snapshot().Tasks.Any(t=>t.Id==r.TaskId)&&!s.WorkItems().Any(w=>w.Id==r.WorkItemId)
        &&s.Snapshot().Agents.Single(x=>x.Id=="steve").CurrentTaskId==a.Task,"hidden work protected and active parent projected");
    Check(Call(s,"GetEngineeringDocumentReview",a.Task) is null,"legacy result remains separate");
    Check(Start(s,a) is null,"start replay has no claim"); 
    Reject(409,()=>Start(s,b),"no concurrent review claim");
    Reject(409,()=>Reserve(s,a),"unconfirmed model result cannot post");
    Check(Complete(s,r).Status=="succeeded","strict structured native result accepted");
    Check(View(s,a)?.Status=="verdict_ready"&&View(s,a)?.Decision=="changes_requested"&&Handoffs(s,a)==0,
        "verdict durable before any remote operation or handoff");
    Check(Pending(s).First()==a.Task,"persisted verdict is available for one review comment");
    Call(s,"SetEngineeringPrReviewAutomation",false);
    Reject(409,()=>Reserve(s,a),"comment requires current opt-in");
    Call(s,"SetEngineeringPrReviewAutomation",true);
    Check(Reserve(s,a).Status=="posting","durable comment reservation");
    Reject(409,()=>Reserve(s,a),"no duplicate comment reservation");
    Reject(400,()=>Finish(s,a,123,b.Url+"#pullrequestreview-123"),"wrong review URL fenced");
    Check(Finish(s,a,123,a.Url+"#pullrequestreview-123").Status=="commented","exact verified COMMENT evidence persisted");
    Check(Handoffs(s,a)==1&&s.Snapshot().Messages.Any(m=>m.TaskId==a.Task&&m.Text.Contains("Missing test evidence.")&&m.Text.Contains(a.Url+"#pullrequestreview-123")),"findings and real review link delivered once");
    Reject(409,()=>Finish(s,a,123,a.Url+"#pullrequestreview-123"),"completed comment cannot be repeated");
    Check(s.GetEngineeringTask(a.Task).TaskStatus=="review"&&Start(s,a) is null,"parent Review retained; completed task not re-run");
    Check(Block(s,b).Status=="blocked"&&View(s,b)?.RunId is null&&Start(s,b) is null,"failed remote preflight permanently blocks without model");
    var rc=Start(s,c)!;
    Check(Complete(s,rc,"not valid JSON").Status=="failed"&&View(s,c)?.Status=="blocked","malformed verdict blocks without post");
    var rd=Start(s,d)!;
    Check(Complete(s,rd).Status=="succeeded"&&Block(s,d).Status=="blocked"&&View(s,d)?.Decision=="changes_requested"&&Handoffs(s,d)==0,"revision drift blocks retained local verdict");
    var re=Start(s,e)!;
    Complete(s,re); Reserve(s,e);
    Check(Finish(s,e,error:"remote receipt unavailable").Status=="blocked"&&View(s,e)?.Findings.Length==1&&Handoffs(s,e)==0,
        "unknown result blocks retaining findings and no handoff");
    var rf=Start(s,f)!;
    Complete(s,rf); Reserve(s,f);
}
using(var s=OpenStore())
{
    Check(View(s,f)?.Status=="blocked"&&View(s,f)?.Decision=="changes_requested"&&Handoffs(s,f)==0&&!Pending(s).Contains(f.Task),
        "interrupted posting is quarantined with no retry");
    Start(s,g);
}
using(var s=OpenStore())
{
    Check(View(s,g)?.Status=="blocked"&&View(s,g)?.RunId is not null&&!Pending(s).Contains(g.Task),"interrupted model is blocked; no duplicate claim");
    Check(View(s,a)?.Status=="commented"&&View(s,a)?.ReviewId==123&&Handoffs(s,a)==1,"confirmed evidence and unique handoff survive restart");
    Check(Pending(s).Length==3,"blocked/completed/unpublished task not scheduled");
    foreach(var rejected in new[]{a,b,c,d,e,f,g})
    {
        Check(View(s,rejected)?.RetryAvailable==false,$"non-timeout case {rejected.Number} is not eligible");
        Reject(409,()=>Retry(s,rejected,View(s,rejected)?.RunId??Guid.NewGuid().ToString("N")),"no retry for commented/failed/uncertain/interrupted result");
    }
}
RuntimeRunView old;
EngineeringPrReviewView oldReview;
using(var s=OpenStore())
{
    var ri=Start(s,i)!; old=Fail(s,ri); oldReview=View(s,i)!;
    Check(old.Status=="timeout"&&oldReview.RetryAvailable&&oldReview.PreviousRunId is null&&oldReview.RetryCount==0&&!Pending(s).Contains(i.Task),"timeout eligible only for explicit command; no auto retry");
}
// Actual V18-to-V19 migration of an existing timed-out review with preserved
// author, run, work and task data. No lineage existed at V18.
using(var conn=OpenDb())Exec(conn,"DROP TRIGGER engineering_revision_campaigns_identity; DROP TABLE engineering_revision_author_retries; DROP TABLE engineering_document_revisions; DROP TABLE engineering_revision_campaigns; DROP TABLE engineering_pr_review_retries; UPDATE settings SET value='18' WHERE key='schema_version';");
RuntimeRunView retry;
using(var s=OpenStore())
{
    Check(View(s,i)?.RetryAvailable==true&&View(s,i)?.RunId==old.Id&&!Pending(s).Contains(i.Task),"V18 timeout row safely migrates and is not dispatched on restart");
    Reject(409,()=>Retry(s,i,Guid.NewGuid().ToString("N")),"exact previous run required");
    Reject(409,()=>Retry(s,i,old.Id,c:baseCommit),"wrong commit rejected");
    Reject(409,()=>Retry(s,i,old.Id,n:j.Number),"wrong PR number rejected");
    Reject(400,()=>Retry(s,i,old.Id,text:content+" changed"),"document hash mismatch rejected");
    Call(s,"SetEngineeringPrReviewAutomation",false);
    Check(View(s,i)?.RetryAvailable==false,"automation opt-out disables explicit retry");
    Reject(409,()=>Retry(s,i,old.Id),"opt-out fenced");
    Call(s,"SetEngineeringPrReviewAutomation",true);
    var rj=Start(s,j)!;
    Check(View(s,i)?.RetryAvailable==false,"current busy Steve blocks timeout retry");
    Reject(409,()=>Retry(s,i,old.Id),"no concurrent review retry");
    Fail(s,rj);
    retry=Retry(s,i,old.Id);
    Check(retry.Id!=old.Id&&retry.TaskId!=old.TaskId&&retry.WorkItemId!=old.WorkItemId&&retry.Fence==1&&retry.Attempt==1&&retry.SessionRef==old.SessionRef,"fresh hidden claim, original session retained");
    Check(View(s,i) is {RetryCount:1,RetryAvailable:false,Status:"running"}&&View(s,i)?.PreviousRunId==old.Id,"durable one retry lineage");
    Check(!s.Snapshot().Tasks.Any(t=>t.Id==old.TaskId||t.Id==retry.TaskId)&&!s.WorkItems().Any(w=>w.Id==old.WorkItemId||w.Id==retry.WorkItemId),"old and new hidden task/work excluded from board and queue");
    Reject(409,()=>s.RetryWork(old.WorkItemId,new(old.Fence)),"archived work cannot use generic retry");
    Reject(409,()=>s.QueueWork(new(old.TaskId)),"archived hidden task cannot use generic queue");
    Reject(409,()=>s.ClaimWork(old.WorkItemId,new(old.Fence,120)),"archived work cannot use generic claim");
    Reject(409,()=>Retry(s,i,old.Id),"replaying explicit retry cannot create a claim");
    Reject(409,()=>Retry(s,j,rj.Id),"other timeout cannot claim while retry running");
    Check(Complete(s,old).Status=="timeout"&&View(s,i)?.RunId==retry.Id,"late old result leaves new attempt untouched");
    Check(Complete(s,retry).Status=="succeeded"&&View(s,i)?.Status=="verdict_ready","new review can confirm fresh verdict");
    Reserve(s,i);
    Check(Finish(s,i,456,i.Url+"#pullrequestreview-456").Status=="commented"&&Handoffs(s,i)==1,"new verdict/comment completed once");
    var nj=Retry(s,j,rj.Id); Fail(s,nj);
    Check(View(s,j) is {RetryCount:1,RetryAvailable:false,Status:"blocked"}&&!Pending(s).Contains(j.Task),"second timeout never receives another explicit or automatic retry");
    Reject(409,()=>Retry(s,j,nj.Id),"one retry maximum for exact new run");
    var rk=Start(s,k)!; Fail(s,rk,"quota");
    Check(View(s,k)?.RetryAvailable==false,"quota is not a timeout and must not be retried");
    Reject(409,()=>Retry(s,k,rk.Id),"quota timeout-retry denied");
}
using(var s=OpenStore())
{
    Check(View(s,i) is {Status:"commented",RetryCount:1,RetryAvailable:false}&&View(s,i)?.PreviousRunId==old.Id&&Handoffs(s,i)==1&&Pending(s).Length==0,"commented retry lineage and one handoff survive restart");
    Check(View(s,j) is {Status:"blocked",RetryCount:1,RetryAvailable:false},"second timeout remains blocked across restart");
}
using(var conn=OpenDb())
{
    Check((string?)Scalar(conn,"SELECT value FROM settings WHERE key='schema_version'")=="30"&&
        (string?)Scalar(conn,"PRAGMA integrity_check")=="ok"&&Scalar(conn,"PRAGMA foreign_key_check") is null,"V23 migration and integrity");
    Check((string?)Scalar(conn,$"SELECT status FROM agent_runs WHERE id='{old.Id}'")=="timeout"&&
        (string?)Scalar(conn,$"SELECT error FROM agent_runs WHERE id='{old.Id}'")==old.Error&&
        Scalar(conn,$"SELECT output FROM agent_runs WHERE id='{old.Id}'") is DBNull&&
        (string?)Scalar(conn,$"SELECT status FROM work_items WHERE id='{old.WorkItemId}'")=="blocked"&&
        (string?)Scalar(conn,$"SELECT status FROM tasks WHERE id='{old.TaskId}'")=="in_progress","old run, error, output, work and hidden task unchanged");
    Check((string?)Scalar(conn,$"SELECT prior_error FROM engineering_pr_review_retries WHERE task_id='{i.Task}'")==oldReview.Error&&
        (string?)Scalar(conn,$"SELECT new_run_id FROM engineering_pr_review_retries WHERE task_id='{i.Task}'")==retry.Id&&
        (long)Scalar(conn,"SELECT COUNT(*) FROM engineering_pr_review_retries")! ==2,"one durable audit per retried task with prior snapshot");
}
Console.WriteLine($"PASS {pass} PR review SQLite contract assertions; no external calls.");

// Exact V19-to-V20 migration of a confirmed COMMENT following the timeout retry.
// Preserve historical rows and terminal evidence; one explicit correction round only.
string revisedContent = content + "\n## Test evidence\nSynthetic regression coverage.\n";
string revisedCommit = new string('c',40);
string proposal = JsonSerializer.Serialize(new { path=EngineeringDocumentGateway.DocumentPath, content=revisedContent });
EngineeringRevisionView? Revision(OfficeStore s, Fixture x)=>(EngineeringRevisionView?)Call(s,"GetEngineeringRevision",x.Task);
RuntimeRunView? ClaimFrom(object? start)
{
    var claim=start!.GetType().GetProperty("Claim")!.GetValue(start);
    return claim is null?null:(RuntimeRunView)claim.GetType().GetProperty("Run")!.GetValue(claim)!;
}
RuntimeRunView? Correct(OfficeStore s,Fixture x,long reviewId,string? oldHead=null,string? text=null,EngineeringProject? p=null,int rounds=1,string? campaign=null)
    =>ClaimFrom(Call(s,"StartEngineeringRevision",x.Task,p??project,oldHead??commit,reviewId,text??content,rounds,campaign));
RuntimeRunView? ReReview(OfficeStore s,Fixture x,string? newHead=null,string? text=null,int? round=null)
    =>ClaimFrom(Call(s,"StartEngineeringRevisionReview",x.Task,project,newHead??revisedCommit,text??revisedContent,round));
EngineeringRevisionView Advance(OfficeStore s,Fixture x,string before,string after,string? head=null,string? error=null,long? reviewId=null,string? url=null,int? round=null)
    =>(EngineeringRevisionView)Call(s,"AdvanceEngineeringRevision",x.Task,before,after,head,error,reviewId,url,round)!;
string beforeOriginal, beforePublication, beforeDocument;
using(var s=OpenStore())
{
    beforeOriginal=JsonSerializer.Serialize(View(s,i));
    beforePublication=JsonSerializer.Serialize(Call(s,"GetEngineeringDocumentPublication",i.Task));
    beforeDocument=JsonSerializer.Serialize(Call(s,"GetEngineeringDocument",i.Task));
}
using(var conn=OpenDb())Exec(conn,"DROP TRIGGER engineering_revision_campaigns_identity; DROP TABLE engineering_revision_author_retries; DROP TABLE engineering_document_revisions; UPDATE settings SET value='19' WHERE key='schema_version';");
RuntimeRunView author, reviewer;
using(var s=OpenStore())
{
    Check(Revision(s,i) is null&&JsonSerializer.Serialize(View(s,i))==beforeOriginal,"V19 COMMENT migrates unchanged; no implicit correction claim");
    Reject(409,()=>Correct(s,i,456),"correction requires publication and review opt-ins");
    Call(s,"SetEngineeringPublicationAutomation",true);
    Reject(409,()=>Correct(s,b,456),"blocked initial review cannot trigger correction");
    Reject(409,()=>Correct(s,i,123),"exact previously confirmed review ID fenced");
    Reject(409,()=>Correct(s,i,456,oldHead:baseCommit),"old head mismatch fenced");
    Reject(409,()=>Correct(s,i,456,text:content+"changed"),"exact reviewed original bytes fenced");
    Reject(409,()=>Correct(s,i,456,p:project with {RemoteUrl="git@github.com:other/repo.git"}),"wrong registered project fenced");
    author=Correct(s,i,456)!;
    Check(author.AgentId=="victor"&&author.RuntimeId=="codex-cli-victor-v1"&&author.TaskId!=i.Task&&Revision(s,i)?.Status=="revising","new dedicated hidden author claim");
    Check(!s.Snapshot().Tasks.Any(t=>t.Id==author.TaskId)&&!s.WorkItems().Any(w=>w.Id==author.WorkItemId)&&s.Snapshot().Agents.Single(x=>x.Id=="victor").CurrentTaskId==i.Task,"revision author activity projected to visible parent, hidden work excluded");
    Check(Correct(s,i,456) is null,"duplicate correction command does not claim again");
    Reject(409,()=>Correct(s,a,123),"only one active correction globally");
    Reject(409,()=>s.QueueWork(new(author.TaskId)),"hidden revision task cannot use legacy queue");
    Reject(409,()=>s.ClaimWork(author.WorkItemId,new(author.Fence,120)),"hidden revision work cannot use legacy claim");
    Reject(409,()=>Advance(s,i,"revising","pushing"),"cannot skip proposal/commit reservation");
    Check(Complete(s,author,proposal).Status=="succeeded"&&Revision(s,i) is {Status:"proposal_ready"} ready&&ready.Content==revisedContent&&ready.DocumentSha256==Hash(revisedContent),"strict changed Markdown proposal persisted before file effects");
    Call(s,"SetEngineeringPublicationAutomation",false);
    Reject(409,()=>Advance(s,i,"proposal_ready","committing"),"disabled publication prevents reservation");
    Call(s,"SetEngineeringPublicationAutomation",true);
    Advance(s,i,"proposal_ready","committing");
    Reject(409,()=>Advance(s,i,"committing","committed",head:commit),"no same commit confirmation");
    Call(s,"SetEngineeringPublicationAutomation",false);
    Check(Advance(s,i,"committing","committed",head:revisedCommit).CommitSha==revisedCommit,"confirmed commit milestone preserved after opt-out");
    Reject(409,()=>Advance(s,i,"committed","pushing"),"opt-out prevents push reservation");
    Call(s,"SetEngineeringPublicationAutomation",true);
    Advance(s,i,"committed","pushing");
    Reject(409,()=>ReReview(s,i),"re-review requires confirmed new head push");
    Call(s,"SetEngineeringPrReviewAutomation",false);
    Check(Advance(s,i,"pushing","pushed").Status=="pushed","confirmed push milestone retained after opt-out");
    Reject(409,()=>ReReview(s,i),"opt-out prevents Steve claim");
    Call(s,"SetEngineeringPrReviewAutomation",true);
    Reject(409,()=>ReReview(s,i,newHead:commit),"Steve cannot review old head as new revision");
    Reject(409,()=>ReReview(s,i,text:content),"new review requires exact corrected bytes");
    reviewer=ReReview(s,i)!;
    Check(reviewer.AgentId=="steve"&&reviewer.RuntimeId=="claude-code-sonnet-v1"&&reviewer.SessionRef==retry.SessionRef&&reviewer.Id!=retry.Id&&reviewer.TaskId!=retry.TaskId,"fresh separate hidden Steve claim retains permanent session");
    Check(!s.Snapshot().Tasks.Any(t=>t.Id==reviewer.TaskId)&&!s.WorkItems().Any(w=>w.Id==reviewer.WorkItemId)&&s.Snapshot().Agents.Single(x=>x.Id=="steve").CurrentTaskId==i.Task,"re-review projected to parent, hidden work protected");
    Check(ReReview(s,i) is null,"re-review replay cannot claim");
    Check(Complete(s,reviewer,"""{"decision":"approve","summary":"The correction is satisfactory.","findings":[]}""").Status=="succeeded"&&Revision(s,i)?.Status=="verdict_ready","Steve structured re-review persisted");
    Advance(s,i,"verdict_ready","posting");
    Reject(409,()=>Advance(s,i,"posting","commented",reviewId:456,url:i.Url+"#pullrequestreview-456"),"initial review ID cannot be reused");
    Reject(409,()=>Advance(s,i,"posting","commented",reviewId:900,url:a.Url+"#pullrequestreview-900"),"wrong same-PR remote URL fenced");
    Call(s,"SetEngineeringPrReviewAutomation",false);
    Check(Advance(s,i,"posting","commented",reviewId:900,url:i.Url+"#pullrequestreview-900").Status=="commented","confirmed COMMENT remains recorded even after mid-flight opt-out");
    Check(s.GetEngineeringTask(i.Task).TaskStatus=="review"&&Handoffs(s,i)==2&&s.Snapshot().Messages.Count(m=>m.TaskId==i.Task&&m.FromAgentId=="victor"&&m.ToAgentId=="steve")==1,"one new author handoff and one final Steve handoff; parent stays Review");
    Reject(409,()=>Advance(s,i,"commented","blocked",error:"late call"),"terminal correction history immutable by service");
    Check(Correct(s,i,456) is null&&ReReview(s,i) is null,"completed correction cannot replay either model");
    Check(JsonSerializer.Serialize(View(s,i))==beforeOriginal&&JsonSerializer.Serialize(Call(s,"GetEngineeringDocumentPublication",i.Task))==beforePublication&&JsonSerializer.Serialize(Call(s,"GetEngineeringDocument",i.Task))==beforeDocument,"original author, publication, review and retry unchanged after correction");
    Call(s,"SetEngineeringPrReviewAutomation",true);
    var authorA=Correct(s,a,123)!;
    // No-op result must not authorize a Git change.
    Check(Complete(s,authorA,JsonSerializer.Serialize(new{path=EngineeringDocumentGateway.DocumentPath,content})).Status=="failed"&&Revision(s,a)?.Status=="blocked","unchanged correction blocks; no automatic replay");
    Check(Correct(s,a,123) is null,"blocked correction cannot claim again");
}
using(var s=OpenStore())
{
    Check(Revision(s,i) is {Status:"commented",ReviewId:900,Decision:"approve"}&&Handoffs(s,i)==2&&Revision(s,a)?.Status=="blocked","terminal correction and unique handoffs survive restart");
}
Fixture Extra(int number)=>new(Guid.NewGuid().ToString("N"),Guid.NewGuid().ToString("N"),Guid.NewGuid().ToString("N"),Guid.NewGuid().ToString("N"),Guid.NewGuid().ToString("N"),number);
var interruptedAuthorTask=Extra(21); var uncertainPushTask=Extra(22);
using(var conn=OpenDb()) {Seed(conn,interruptedAuthorTask);Seed(conn,uncertainPushTask);}
RuntimeRunView interruptedAuthor;
using(var s=OpenStore())
{
    Complete(s,Start(s,interruptedAuthorTask)!); Reserve(s,interruptedAuthorTask);
    Finish(s,interruptedAuthorTask,921,interruptedAuthorTask.Url+"#pullrequestreview-921");
    interruptedAuthor=Correct(s,interruptedAuthorTask,921)!;
}
using(var s=OpenStore())
{
    Check(Revision(s,interruptedAuthorTask)?.Status=="blocked"&&Complete(s,interruptedAuthor,proposal).Status=="interrupted"&&Correct(s,interruptedAuthorTask,921) is null,"restart interrupts the author lease and rejects late result/replay");
    Complete(s,Start(s,uncertainPushTask)!); Reserve(s,uncertainPushTask);
    Finish(s,uncertainPushTask,922,uncertainPushTask.Url+"#pullrequestreview-922");
    var u=Correct(s,uncertainPushTask,922)!;
    Complete(s,u,proposal);
    Advance(s,uncertainPushTask,"proposal_ready","committing");
    Advance(s,uncertainPushTask,"committing","committed",head:new string('d',40));
    Advance(s,uncertainPushTask,"committed","pushing");
}
using(var s=OpenStore())
{
    Check(Revision(s,uncertainPushTask) is {Status:"blocked",SteveRunId:null} uncertain&&uncertain.CommitSha==new string('d',40)&&Correct(s,uncertainPushTask,922) is null,"restart quarantines uncertain push and retains confirmed commit; no Steve claim");
    Reject(409,()=>ReReview(s,uncertainPushTask,newHead:new string('d',40)),"no re-review after unknown push outcome");
}
using(var conn=OpenDb())
{
    Check((long)Scalar(conn,"SELECT COUNT(*) FROM engineering_document_revisions")! ==4&&
        (long)Scalar(conn,"SELECT COUNT(*) FROM engineering_pr_review_retries")! ==2&&
        (string?)Scalar(conn,"PRAGMA integrity_check")=="ok"&&Scalar(conn,"PRAGMA foreign_key_check") is null,"V20 correction histories and V19 retry rows remain intact");
}
// A real V20-shaped table with a confirmed round-1 COMMENT, converted while
// the original publication, review, and hidden work remain untouched.
var legacy=Extra(23); var between=Extra(24); var capped=Extra(25);
using(var conn=OpenDb()){Seed(conn,legacy);Seed(conn,between);Seed(conn,capped);}
EngineeringRevisionView[] History(OfficeStore s,Fixture x)=>(EngineeringRevisionView[])Call(s,"GetEngineeringRevisionHistory",x.Task)!;
EngineeringRevisionCampaignView? Campaign(OfficeStore s,Fixture x)=>(EngineeringRevisionCampaignView?)Call(s,"GetEngineeringRevisionCampaign",x.Task);
void Initial(OfficeStore s,Fixture x,long id)
{
    Complete(s,Start(s,x)!); Reserve(s,x);
    Finish(s,x,id,x.Url+"#pullrequestreview-"+id);
}
void CompleteRound(OfficeStore s,Fixture x,RuntimeRunView authorRun,string nextContent,string nextCommit,long id,int round,string outcome=verdict)
{
    Check(Complete(s,authorRun,JsonSerializer.Serialize(new {path=EngineeringDocumentGateway.DocumentPath,content=nextContent})).Status=="succeeded","round "+round+" proposal validated");
    Advance(s,x,"proposal_ready","committing",round:round); Advance(s,x,"committing","committed",head:nextCommit,round:round);
    Advance(s,x,"committed","pushing",round:round); Advance(s,x,"pushing","pushed",round:round);
    var reviewerRun=ReReview(s,x,nextCommit,nextContent,round)!;
    Check(Complete(s,reviewerRun,outcome).Status=="succeeded","round "+round+" re-review exact proposal");
    Advance(s,x,"verdict_ready","posting",round:round);
    Advance(s,x,"posting","commented",reviewId:id,url:x.Url+"#pullrequestreview-"+id,round:round);
}
var oneContent=content+"\nLegacy correction.\n"; var oneCommit=new string('e',40);
string originalLegacy, roundOneLegacy;
using(var s=OpenStore())
{
    Initial(s,legacy,930);
    originalLegacy=JsonSerializer.Serialize(View(s,legacy));
    CompleteRound(s,legacy,Correct(s,legacy,930)!,oneContent,oneCommit,931,1);
    roundOneLegacy=JsonSerializer.Serialize(Revision(s,legacy)! with {CampaignId=null,CampaignLastRound=null});
}
const string v20Columns="task_id,workspace_id,pr_number,pr_url,previous_commit,previous_review_id,previous_review_run_id,previous_document_sha256,status,victor_task_id,victor_work_item_id,victor_run_id,content,document_sha256,commit_sha,steve_task_id,steve_work_item_id,steve_run_id,decision,summary,findings_json,review_id,review_url,error,created_at,updated_at";
using(var c20=OpenDb())
{
    // Reconstruct V20 DDL (the exact former single-row PK, repeated-identity
    // unique constraints, no campaign metadata). Test only a disposable DB.
    var schemaText=File.ReadAllText(schema);
    var definition=schemaText[schemaText.IndexOf("CREATE TABLE IF NOT EXISTS engineering_document_revisions (",StringComparison.Ordinal)..];
    definition=definition[..definition.IndexOf("\n);",StringComparison.Ordinal)]+"\n);";
    definition=definition.Replace("task_id TEXT NOT NULL REFERENCES engineering_pr_reviews(task_id)","task_id TEXT PRIMARY KEY REFERENCES engineering_pr_reviews(task_id)")
        .Replace("workspace_id TEXT NOT NULL REFERENCES engineering_tasks(workspace_id)","workspace_id TEXT NOT NULL UNIQUE REFERENCES engineering_tasks(workspace_id)")
        .Replace("pr_number INTEGER NOT NULL CHECK","pr_number INTEGER NOT NULL UNIQUE CHECK")
        .Replace("pr_url TEXT NOT NULL CHECK","pr_url TEXT NOT NULL UNIQUE CHECK");
    var campaignColumns=definition.IndexOf("    round_number INTEGER",StringComparison.Ordinal);
    var checks=definition.IndexOf("    CHECK((status='blocked')",campaignColumns,StringComparison.Ordinal);
    definition=(definition[..campaignColumns]+definition[checks..]).Replace("length(content) BETWEEN 1 AND 20000","length(content) BETWEEN 1 AND 10000");
    Exec(c20,"DROP TRIGGER engineering_revision_campaigns_identity; DROP TABLE engineering_revision_author_retries; DROP TRIGGER engineering_document_revisions_no_delete; DROP TRIGGER engineering_document_revisions_identity; DROP TRIGGER engineering_document_revisions_exact_lineage; DROP INDEX ux_engineering_document_revision_active; ALTER TABLE engineering_document_revisions RENAME TO old_v21_fixture;");
    Exec(c20,definition);
    Exec(c20,$"INSERT INTO engineering_document_revisions({v20Columns}) SELECT {v20Columns} FROM old_v21_fixture; DROP TABLE old_v21_fixture; DROP TABLE engineering_revision_campaigns; UPDATE settings SET value='20' WHERE key='schema_version';");
    Exec(c20,"CREATE UNIQUE INDEX ux_engineering_document_revision_active ON engineering_document_revisions((1)) WHERE status NOT IN ('commented','blocked'); CREATE TRIGGER engineering_document_revisions_no_delete BEFORE DELETE ON engineering_document_revisions BEGIN SELECT RAISE(ABORT,'Immutable revision lineage'); END;");
}
var twoContent=oneContent+"\nSecond correction.\n"; var twoCommit=new string('f',40);
var threeContent=twoContent+"\nThird correction.\n"; var threeCommit=new string('1',40);
var fourContent=threeContent+"\nFourth correction.\n"; var fourCommit=new string('2',40);
using(var s=OpenStore())
{
    Check(History(s,legacy).Length==1 && JsonSerializer.Serialize(Revision(s,legacy))==roundOneLegacy &&
        JsonSerializer.Serialize(View(s,legacy))==originalLegacy && Campaign(s,legacy) is null,"exact V20 terminal row preserved during migration");
    Reject(409,()=>Correct(s,legacy,931,oneCommit,content,rounds:2),"old review bytes cannot be substituted");
    Reject(400,()=>Correct(s,legacy,931,oneCommit,oneContent,rounds:4),"campaign budget limited to 3");
    var r2=Correct(s,legacy,931,oneCommit,oneContent,rounds:2)!;
    var campaign=Campaign(s,legacy)!;
    Check(campaign is {FirstRound:2,LastRound:3,Status:"running"} && History(s,legacy).Length==2 && Revision(s,legacy) is {RoundNumber:2},"second round consumes new bounded campaign");
    Reject(409,()=>Advance(s,legacy,"revising","blocked",error:"late callback",round:1),"stale V20 callback cannot mutate round 2");
    Check(Correct(s,legacy,931,oneCommit,oneContent,rounds:2) is null,"duplicate explicit campaign intent creates no second claim");
    Reject(409,()=>Correct(s,legacy,931,oneCommit,oneContent,rounds:1),"conflicting duplicate budget rejected");
    CompleteRound(s,legacy,r2,twoContent,twoCommit,932,2);
    Check(Campaign(s,legacy)?.Status=="running" && Revision(s,legacy)?.ReviewId==932,"changes requested before cap allows continuation");
    Reject(409,()=>Correct(s,legacy,932,twoCommit,twoContent,campaign:new string('0',32)),"wrong campaign cannot continue");
    Reject(409,()=>Correct(s,legacy,932,twoCommit,twoContent),"no parallel explicit campaign");
    var r3=Correct(s,legacy,932,twoCommit,twoContent,campaign:campaign.Id)!;
    Check(r3.SessionRef==r2.SessionRef&&r3.Id!=r2.Id&&r3.WorkItemId!=r2.WorkItemId,"next round keeps author context with a fresh lease");
    CompleteRound(s,legacy,r3,threeContent,threeCommit,933,3);
    Check(Campaign(s,legacy)?.Status=="budget_exhausted" && History(s,legacy).Select(x=>x.RoundNumber).SequenceEqual(new[]{1,2,3}),"campaign budget exhausted with all rounds retained");
    Check(JsonSerializer.Serialize(History(s,legacy)[0])==roundOneLegacy && JsonSerializer.Serialize(View(s,legacy))==originalLegacy,"later rounds do not rewrite V20 or initial review evidence");
    Reject(409,()=>Correct(s,legacy,933,threeCommit,threeContent,campaign:campaign.Id),"exhausted campaign cannot resume");
    var r4=Correct(s,legacy,933,threeCommit,threeContent,rounds:3)!;
    CompleteRound(s,legacy,r4,fourContent,fourCommit,934,4,"""{"decision":"approve","summary":"Fixed","findings":[]}""");
    Check(Campaign(s,legacy) is {FirstRound:4,LastRound:6,Status:"approved"} && History(s,legacy).Length==4,"approval stops campaign before budget consumed");
    Reject(409,()=>Correct(s,legacy,934,fourCommit,fourContent),"approved latest cannot start another correction");
    Initial(s,between,940);
    var next=Correct(s,between,940,rounds:2)!;
    CompleteRound(s,between,next,oneContent,new string('3',40),941,1);
    Check(Campaign(s,between)?.Status=="running","between-round campaign persisted before crash");
}
using(var s=OpenStore())
{
    var stopped=Campaign(s,between)!;
    Check(stopped.Status=="interrupted"&&Revision(s,between)?.Status=="commented","restart stops between-round continuation without mutating confirmed evidence");
    Reject(409,()=>Correct(s,between,941,new string('3',40),oneContent,campaign:stopped.Id),"restart never auto-resumes interrupted campaign");
    var explicitResume=Correct(s,between,941,new string('3',40),oneContent,rounds:2)!;
    CompleteRound(s,between,explicitResume,twoContent,new string('4',40),942,2);
    var current=Campaign(s,between)!;
    Check((EngineeringRevisionCampaignView)Call(s,"StopEngineeringRevisionCampaign",between.Task,current.Id,"Synthetic safe stop")! is {Status:"interrupted"} &&
        Revision(s,between) is {Status:"commented",ReviewId:942},"safe manual stop between rounds preserves confirmed COMMENT");
    Reject(409,()=>Correct(s,between,942,new string('4',40),twoContent,campaign:current.Id),"stopped campaign cannot auto-continue");
    var resumeAfterStop=Correct(s,between,942,new string('4',40),twoContent)!;
    current=Campaign(s,between)!;
    Check((EngineeringRevisionCampaignView)Call(s,"StopEngineeringRevisionCampaign",between.Task,current.Id,"Synthetic active stop")! is {Status:"blocked"} &&
        Revision(s,between)?.Status=="blocked"&&Complete(s,resumeAfterStop,proposal).Status=="interrupted","active stop fences current lease");

    Initial(s,capped,950);
    var capContent=content; var capHead=commit; long capReview=950;
    for(var r=1;r<=6;r++)
    {
        var capAuthor=Correct(s,capped,capReview,capHead,capContent,rounds:r is 1 or 4?3:1,
            campaign:r is 1 or 4?null:Campaign(s,capped)!.Id)!;
        capContent+="\nCorrection cap fixture "+r+".\n";
        capHead=Hash("synthetic unique commit "+r)[..40];
        capReview++;
        CompleteRound(s,capped,capAuthor,capContent,capHead,capReview,r);
        if(r==3) Check(Campaign(s,capped)?.Status=="budget_exhausted","first triple budget exhausted");
    }
    Check(Campaign(s,capped) is {LastRound:6,Status:"budget_exhausted"} && History(s,capped).Length==6,"lifetime six-round cap reached");
    Reject(409,()=>Correct(s,capped,capReview,capHead,capContent),"round 7 cannot be authorized even explicitly");
    var snapshot=(EngineeringRevisionSnapshotView)Call(s,"GetEngineeringRevisionSnapshot",capped.Task)!;
    Check(snapshot.Revision==snapshot.History.Last()&&snapshot.Campaign?.LastRound==6,"atomic latest/history/campaign snapshot agrees");
}
using(var conn=OpenDb())
    Check((string?)Scalar(conn,"SELECT value FROM settings WHERE key='schema_version'")=="30" &&
        (string?)Scalar(conn,"PRAGMA integrity_check")=="ok"&&Scalar(conn,"PRAGMA foreign_key_check") is null,"V21 migration, campaign history and multiple rounds retain FK integrity");

// Reproduce V21 terminal history + a failed exact author pass. A V22 retry
// must reuse the same round but a new hidden work item and immutable audit.
var recover=Extra(26); var failAgain=Extra(27);
using(var conn=OpenDb()){Seed(conn,recover);Seed(conn,failAgain);}
var recoveryContent=content+"\nPrior confirmed correction.\n";var recoveryCommit=Hash("recovery prior")[..40];
RuntimeRunView failedAuthor;
string oldHistory, oldCampaign;
using(var s=OpenStore())
{
    Initial(s,recover,960);
    CompleteRound(s,recover,Correct(s,recover,960)!,recoveryContent,recoveryCommit,961,1);
    failedAuthor=Correct(s,recover,961,recoveryCommit,recoveryContent,rounds:2)!;
    var failed=Fail(s,failedAuthor,"failed");
    Check(failed.Status=="failed"&&Revision(s,recover) is {Status:"blocked",Content:null,CommitSha:null,AuthorRetryAvailable:true} &&
        Campaign(s,recover)?.Status=="blocked","failed pre-proposal native author is eligible for explicit retry");
    Check(s.Snapshot().Agents.Single(x=>x.Id=="victor") is {Status:"blocked",StatusReason:not null} blocked&&blocked.CurrentTaskId==recover.Task,
        "latest unresolved Review is projected as blocked instead of idle");
    oldHistory=JsonSerializer.Serialize(History(s,recover));
    oldCampaign=JsonSerializer.Serialize(Campaign(s,recover));
}
using(var c21=OpenDb())
{
    var schemaText=File.ReadAllText(schema);
    var definition=schemaText[schemaText.IndexOf("CREATE TABLE IF NOT EXISTS engineering_document_revisions (",StringComparison.Ordinal)..];
    definition=(definition[..definition.IndexOf("\n);",StringComparison.Ordinal)]+"\n);")
        .Replace("length(content) BETWEEN 1 AND 20000","length(content) BETWEEN 1 AND 10000");
    Exec(c21,"DROP TRIGGER engineering_revision_campaigns_identity; DROP TABLE engineering_revision_author_retries; DROP TRIGGER engineering_document_revisions_no_delete; DROP TRIGGER engineering_document_revisions_identity; DROP TRIGGER engineering_document_revisions_exact_lineage; DROP INDEX ux_engineering_document_revision_active; ALTER TABLE engineering_document_revisions RENAME TO old_v21_fixture;");
    Exec(c21,definition);
    Exec(c21,$"INSERT INTO engineering_document_revisions({v20Columns},round_number,campaign_id) SELECT {v20Columns},round_number,campaign_id FROM old_v21_fixture; DROP TABLE old_v21_fixture; UPDATE settings SET value='21' WHERE key='schema_version';");
    Exec(c21,"CREATE UNIQUE INDEX ux_engineering_document_revision_active ON engineering_document_revisions((1)) WHERE status NOT IN ('commented','blocked'); CREATE TRIGGER engineering_document_revisions_no_delete BEFORE DELETE ON engineering_document_revisions BEGIN SELECT RAISE(ABORT,'Immutable revision lineage'); END; CREATE TRIGGER engineering_revision_campaigns_identity BEFORE UPDATE ON engineering_revision_campaigns WHEN OLD.status<>'running' BEGIN SELECT RAISE(ABORT,'Immutable revision campaign'); END;");
}
RuntimeRunView? RetryAuthor(OfficeStore s,Fixture fixture,int round,string runId,string head,long reviewId,string text)
    => ClaimFrom(Call(s,"RetryEngineeringRevisionAuthor",fixture.Task,project,round,runId,head,reviewId,text));
RuntimeRunView recoveredRun;
using(var s=OpenStore())
{
    Check(JsonSerializer.Serialize(History(s,recover))==oldHistory&&JsonSerializer.Serialize(Campaign(s,recover))==oldCampaign,
        "V21 confirmed and failed rounds plus terminal campaign preserved exactly in V22 migration");
    Reject(409,()=>RetryAuthor(s,interruptedAuthorTask,1,interruptedAuthor.Id,commit,921,content),"interrupted pre-proposal failure cannot use author retry");
    Reject(409,()=>RetryAuthor(s,uncertainPushTask,1,Revision(s,uncertainPushTask)!.VictorRunId!,commit,922,content),"uncertain push cannot use author retry");
    Reject(409,()=>RetryAuthor(s,recover,2,new string('0',32),recoveryCommit,961,recoveryContent),"wrong old run rejected");
    Reject(409,()=>RetryAuthor(s,recover,2,failedAuthor.Id,commit,961,recoveryContent),"wrong old commit rejected");
    Reject(409,()=>RetryAuthor(s,recover,2,failedAuthor.Id,recoveryCommit,960,recoveryContent),"wrong old review rejected");
    Reject(409,()=>RetryAuthor(s,recover,2,failedAuthor.Id,recoveryCommit,961,recoveryContent+"changed"),"wrong old bytes rejected");
    Call(s,"SetEngineeringPublicationAutomation",false);
    Reject(409,()=>RetryAuthor(s,recover,2,failedAuthor.Id,recoveryCommit,961,recoveryContent),"opt-out prevents retry");
    Call(s,"SetEngineeringPublicationAutomation",true);
    recoveredRun=RetryAuthor(s,recover,2,failedAuthor.Id,recoveryCommit,961,recoveryContent)!;
    Check(recoveredRun.Id!=failedAuthor.Id&&recoveredRun.TaskId!=failedAuthor.TaskId&&recoveredRun.WorkItemId!=failedAuthor.WorkItemId&&
        recoveredRun.SessionRef==failedAuthor.SessionRef&&History(s,recover).Length==2&&
        Revision(s,recover) is {Status:"revising",RoundNumber:2,AuthorRetryAvailable:false,PreviousVictorError:not null} fresh&&
        fresh.PreviousVictorRunId==failedAuthor.Id&&fresh.VictorRunId==recoveredRun.Id&&Campaign(s,recover) is {Status:"running",FirstRound:2,LastRound:3},
        "single explicit retry preserves round and permanent session but issues fresh fixed claim");
    Check(!s.Snapshot().Tasks.Any(t=>t.Id==failedAuthor.TaskId)&&!s.WorkItems().Any(w=>w.Id==failedAuthor.WorkItemId)&&
        s.Snapshot().Agents.Single(a=>a.Id=="victor") is {Status:"working",StatusReason:null},
        "old hidden work stays hidden; active run overrides blocked projection");
    Reject(409,()=>s.QueueWork(new(failedAuthor.TaskId)),"old hidden author task cannot be queued");
    Reject(409,()=>s.ClaimWork(failedAuthor.WorkItemId,new(failedAuthor.Fence,120)),"old hidden author work cannot be claimed");
    Check(Complete(s,failedAuthor,proposal).Status=="failed"&&Revision(s,recover)?.Status=="revising",
        "late old author result cannot mutate new claim");
    Check(RetryAuthor(s,recover,2,failedAuthor.Id,recoveryCommit,961,recoveryContent) is null,
        "exact author retry replay only returns existing evidence");
    Reject(409,()=>RetryAuthor(s,recover,2,recoveredRun.Id,recoveryCommit,961,recoveryContent),"current run cannot consume another retry");
    var largeContent= "# Larger corrected policy\n"+new string('x',10779);
    Check(largeContent.Length==10805,"realistic oversized-old-limit document fixture");
    CompleteRound(s,recover,recoveredRun,largeContent,Hash("recovery published")[..40],962,2);
    Check(Revision(s,recover)?.Content==largeContent&&Revision(s,recover)?.PreviousVictorRunId==failedAuthor.Id&&
        Campaign(s,recover)?.Status=="running","retried 10,805-character document accepted and independently reviewed");
    var reopened=Campaign(s,recover)!;
    Call(s,"StopEngineeringRevisionCampaign",recover.Task,reopened.Id,"Explicit retry completed");
    var finalAuthor=Correct(s,recover,962,Hash("recovery published")[..40],largeContent)!;
    CompleteRound(s,recover,finalAuthor,largeContent+"\nOne more change.",Hash("recovery approved")[..40],963,3,
        """{"decision":"approve","summary":"Fixed","findings":[]}""");
    Check(RetryAuthor(s,recover,2,failedAuthor.Id,recoveryCommit,961,recoveryContent) is null &&
        History(s,recover)[1].PreviousVictorRunId==failedAuthor.Id&&Campaign(s,recover)?.Status=="approved",
        "historical exact retry replay cannot restart after later successful round");

    Initial(s,failAgain,970);
    var failedFirst=Correct(s,failAgain,970)!;
    Check(Fail(s,failedFirst,"failed").Status=="failed"&&Revision(s,failAgain)?.AuthorRetryAvailable==true,
        "new author failure eligible for a single retry");
    var retryFirst=RetryAuthor(s,failAgain,1,failedFirst.Id,commit,970,content)!;
    var tooLarge=JsonSerializer.Serialize(new {path=EngineeringDocumentGateway.DocumentPath,content=new string('x',20001)});
    Check(Complete(s,retryFirst,tooLarge).Status=="failed"&&Revision(s,failAgain) is {Status:"blocked",AuthorRetryAvailable:false},
        "new 20,000-character bound enforced; failed retry is not retryable again");
    Reject(409,()=>RetryAuthor(s,failAgain,1,retryFirst.Id,commit,970,content),"second retry denied even after failure");
}
using(var conn=OpenDb())
{
    Check((string?)Scalar(conn,$"SELECT status FROM agent_runs WHERE id='{failedAuthor.Id}'")=="failed"&&
        (string?)Scalar(conn,$"SELECT status FROM work_items WHERE id='{failedAuthor.WorkItemId}'")=="blocked"&&
        (string?)Scalar(conn,$"SELECT new_victor_run_id FROM engineering_revision_author_retries WHERE task_id='{recover.Task}' AND round_number=2")==recoveredRun.Id&&
        (long)Scalar(conn,"SELECT COUNT(*) FROM engineering_revision_author_retries")! ==2,"original claim and both immutable retry audit records preserved");
    try { Exec(conn,"UPDATE engineering_revision_author_retries SET previous_error='tampered'"); throw new Exception("Audit mutation accepted"); }
    catch(SqliteException){Check(true,"retry audit immutable at SQL level");}
    Check((string?)Scalar(conn,"SELECT value FROM settings WHERE key='schema_version'")=="30"&&
        (string?)Scalar(conn,"PRAGMA integrity_check")=="ok"&&Scalar(conn,"PRAGMA foreign_key_check") is null,"V23 bounded retries preserve integrity and all FK evidence");
}

// Reciprocal peer workflows. Fixtures intentionally contain only synthetic metadata,
// and simulated output traverses the same public store completion fences.
var victorPeer=Extra(31); var foxyPeer=Extra(32); var unavailablePeer=Extra(33);
using(var conn=OpenDb())
{
    Exec(conn,"UPDATE agents SET runtime_id='claude-code-foxy-sonnet-v1',role='Developer' WHERE id='foxy'");
    Seed(conn,victorPeer,peerAuthor:"victor"); Seed(conn,foxyPeer,peerAuthor:"foxy"); Seed(conn,unavailablePeer,peerAuthor:"victor");
    try { Exec(conn,$"UPDATE engineering_peer_assignments SET reviewer_id='victor' WHERE task_id='{victorPeer.Task}'"); throw new Exception("Pair tampering accepted"); }
    catch(SqliteException){Check(true,"peer assignment immutable at SQL level");}
    Exec(conn,"UPDATE agents SET runtime_id='demo-script-v1' WHERE id='foxy'");
}
using(var s=OpenStore())
{
    Check(!Pending(s).Contains(unavailablePeer.Task),"missing pinned reviewer excluded from scheduler");
    Reject(409,()=>Start(s,unavailablePeer),"unavailable Foxy never substituted by Steve");
    using(var conn=OpenDb())Exec(conn,"UPDATE agents SET runtime_id='claude-code-foxy-sonnet-v1',role='Developer' WHERE id='foxy'");
    foreach(var item in new[]{(Fixture:victorPeer,Author:"victor",Reviewer:"foxy",ReviewerRuntime:"claude-code-foxy-sonnet-v1",Origin:"claude-code",Id:1100L),
        (Fixture:foxyPeer,Author:"foxy",Reviewer:"victor",ReviewerRuntime:"codex-cli-victor-v1",Origin:"codex-cli",Id:1200L)})
    {
        var x=item.Fixture;
        Reject(409,()=>Call(s,"StartEngineeringDocumentReview",x.Task,project,sha,content),"peer cannot use legacy local review");
        Check(Pending(s).Contains(x.Task),"peer PR eligible for its immutable reviewer");
        var run=Start(s,x)!;
        Check(run.AgentId==item.Reviewer&&run.RuntimeId==item.ReviewerRuntime&&run.AgentId!=item.Author&&
            View(s,x) is {Status:"running"} v&&v.AuthorId==item.Author&&v.ReviewerId==item.Reviewer,
            "peer review claims correct fixed reviewer, never self-review");
        Check(Complete(s,run).Status=="succeeded","peer structured verdict validated");
        Reserve(s,x); Finish(s,x,item.Id,x.Url+"#pullrequestreview-"+item.Id);
        Check(s.Snapshot().Messages.Count(m=>m.TaskId==x.Task&&m.FromAgentId==item.Reviewer&&m.ToAgentId==item.Author&&m.Origin==item.Origin)==1,
            "peer findings delivered once with correct provider origin");
        var authorRun=Correct(s,x,item.Id)!;
        Check(authorRun.AgentId==item.Author&&Revision(s,x) is {Status:"revising"} rv&&rv.AuthorId==item.Author&&rv.ReviewerId==item.Reviewer,
            "correction uses same immutable original author and reviewer");
        if(item.Author=="foxy")
        {
            Check(Fail(s,authorRun,"failed").Status=="failed"&&Revision(s,x)?.AuthorRetryAvailable==true,"Foxy author failure eligible for exact same-author retry");
            authorRun=RetryAuthor(s,x,1,authorRun.Id,commit,item.Id,content)!;
            Check(authorRun.AgentId=="foxy"&&authorRun.RuntimeId=="claude-code-foxy-sonnet-v1","Foxy retry retains fixed author identity through V23 trigger");
        }
        var head=Hash("peer corrected "+item.Author)[..40]; var next=content+"\nPeer correction by "+item.Author;
        var proposalJson=JsonSerializer.Serialize(new {path=EngineeringDocumentGateway.DocumentPath,content=next});
        Check(Complete(s,authorRun,proposalJson).Status=="succeeded","peer author proposal validated");
        Advance(s,x,"proposal_ready","committing"); Advance(s,x,"committing","committed",head:head);
        Advance(s,x,"committed","pushing"); Advance(s,x,"pushing","pushed");
        var again=ReReview(s,x,head,next)!;
        Check(again.AgentId==item.Reviewer&&again.RuntimeId==item.ReviewerRuntime,"corrected SHA reviewed by the same peer");
        Check(Complete(s,again,"""{"decision":"approve","summary":"Fixed","findings":[]}""").Status=="succeeded","peer re-review approved internally");
        Advance(s,x,"verdict_ready","posting");
        Advance(s,x,"posting","commented",reviewId:item.Id+1,url:x.Url+"#pullrequestreview-"+(item.Id+1));
        Check(Campaign(s,x)?.Status=="approved"&&s.GetEngineeringTask(x.Task).TaskStatus=="review"&&
            s.Snapshot().Messages.Count(m=>m.TaskId==x.Task&&m.FromAgentId==item.Reviewer&&m.ToAgentId==item.Author)==2,
            "approved peer correction terminal, parent Review and two confirmed handoffs retained");
    }
    Check(View(s,a)?.ReviewerId=="steve"&&View(s,a)?.AuthorId=="victor","legacy lineage preserved after both peer workflows");
}
using(var s=OpenStore())
{
    Check(View(s,victorPeer)?.ReviewerId=="foxy"&&Revision(s,foxyPeer)?.ReviewerId=="victor"&&
        Campaign(s,foxyPeer)?.Status=="approved","reciprocal pair and history survive restart");
}
using(var conn=OpenDb())Check((string?)Scalar(conn,"PRAGMA integrity_check")=="ok"&&Scalar(conn,"PRAGMA foreign_key_check") is null,"V23 peer fixtures preserve SQLite integrity");
Console.WriteLine($"PASS {pass} combined PR review/correction SQLite assertions; no external calls.");
record Fixture(string Task,string Workspace,string Client,string Work,string Run,int Number)
{ public string Url=>$"https://github.com/PlatonovLex/virtual-office/pull/{Number}"; }
