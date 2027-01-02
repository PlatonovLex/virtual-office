using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using VirtualOffice.Api;
using static VirtualOffice.Api.GitHubPullRequestGateway;

const string repository = "PlatonovLex/virtual-office";
const string repoApi = "repos/" + repository;
const string pullsApi = repoApi + "/pulls";
const string url = "https://github.com/" + repository + "/pull/42";
var taskId = new string('a', 32);
var branch = "vo/task-" + taskId;
var baseCommit = new string('b', 40);
var commit = new string('c', 40);
var workspaceId = new string('d', 32);
var project = new EngineeringProject("virtual-office", "Synthetic", Path.GetTempPath(), "git@github.com:" + repository + ".git", "main");
var task = new EngineeringTaskView(taskId, project.Id, "victor", "review", "ready", workspaceId, "victor", branch, baseCommit, null);
var goodRepository = JsonSerializer.Serialize(new { full_name = repository, permissions = new { push = true }, archived = false, disabled = false });
var goodPr = Pull();

string Pull(string? branchOverride = null, string? shaOverride = null, string? headRepository = null,
    string? baseRepository = null, string baseRef = "main", string state = "open", string? urlOverride = null,
    int number = 42, bool draft = false) => JsonSerializer.Serialize(new
{
    number, state, draft, html_url = urlOverride ?? url,
    head = new { @ref = branchOverride ?? branch, sha = shaOverride ?? commit, repo = new { full_name = headRepository ?? repository } },
    @base = new { @ref = baseRef, repo = new { full_name = baseRepository ?? repository } }
});
static CliResult Ok(string json) => new(0, json, false);
Check(BacklogPrompt.ValidName("WorkspaceRestartContract") && !BacklogPrompt.ValidName("../EscapeContract") &&
    !BacklogPrompt.ValidName("PrivateKeyContract"),"planner cannot select arbitrary files");
var signalTime=DateTimeOffset.Parse("2026-12-31T18:41:38Z");
const string inventory="backend/PublicationHistory.cs,frontend/usage.js,backend/PublicationAudit.cs,backend/PublicationContent.cs";
Check(BacklogPrompt.ValidSelection("backend/PublicationHistory.cs, frontend/usage.js",inventory) &&
    !BacklogPrompt.ValidSelection("backend/PublicationHistory.cs,backend/PublicationHistory.cs",inventory) &&
    !BacklogPrompt.ValidSelection("backend/Program.cs","backend/Program.cs") &&
    !BacklogPrompt.ValidSelection("backend/OfficeStore.CodeMerge.cs","backend/OfficeStore.CodeMerge.cs") &&
    !BacklogPrompt.ValidSelection("audit",inventory) && !BacklogPrompt.ValidSelection(inventory,inventory) &&
    !BacklogPrompt.ValidSelection("frontend/missing.js",inventory), "bounded product inventory and immutable controls");
var evidenceLine="2026-12-31T18:41:38.5631091Z PASS engineering publication allowlist contract";
Check(HasBuildSignal(evidenceLine+"\r\n",signalTime,signalTime),"only the exact timed build marker");
var backlogMarker="PASS backlog contract IsolatedStoreContract";
Check(HasBuildSignal(evidenceLine.Replace(AllowlistSignal,backlogMarker),signalTime,signalTime,backlogMarker) &&
    !HasBuildSignal(evidenceLine,signalTime,signalTime,backlogMarker),"a previous test cannot attest another task");
foreach (var invalid in new[]{evidenceLine+" (example)", evidenceLine.Replace(" PASS"," echo PASS"),"PASS engineering publication allowlist contract"})
    Check(!HasBuildSignal(invalid,signalTime,signalTime),"ignore embedded and untimed log lines");
Check(!HasBuildSignal(evidenceLine,signalTime.AddSeconds(1),signalTime.AddSeconds(2)),"reject signal from another step");

static void Check(bool condition, string label) { if (!condition) throw new Exception("FAIL " + label); }
static void Pass(string label) => Console.WriteLine("PASS " + label);
static void Block(EngineeringPullRequestResult result, string code, string label) =>
    Check(!result.Success && result.Number is null && result.Url is null && result.Error == code, label);
static (GitHubPullRequestGateway Gateway, List<string[]> Calls) Fixture(params CliResult[] responses)
{
    var queue = new Queue<CliResult>(responses);
    var calls = new List<string[]>();
    return (new GitHubPullRequestGateway((args, ct) =>
    {
        ct.ThrowIfCancellationRequested();
        calls.Add(args);
        Check(queue.Count > 0, "unexpected CLI call");
        return Task.FromResult(queue.Dequeue());
    }), calls);
}
{
    async Task<bool> Verified(string head,string expectedBranch,int appId,string step)
    {
        var (remote,calls)=Fixture(
            Ok(JsonSerializer.Serialize(new { total_count=1,check_runs=new[]{new {id=100L,head_sha=commit,
                name="workspace-verify",status="completed",conclusion="failure",app=new{id=appId,slug="github-actions"}}} })),
            Ok(JsonSerializer.Serialize(new {id=100L,run_id=300L,name="workspace-verify",head_sha=commit,
                status="completed",conclusion="failure",steps=new[]{new{name=step,conclusion="failure"}}})),
            Ok(JsonSerializer.Serialize(new {id=300L,head_sha=commit,status="completed",conclusion="failure",
                @event="pull_request",path=".github/workflows/office-verify.yml",head_branch=expectedBranch,
                pull_requests=new[]{new {number=42}}})),
            Ok(Pull(shaOverride:head).Insert(1,"\"merged\":false,")));
        var ok=await remote.FailedWorkspaceAsync(taskId,42,commit,default);
        Check(calls.All(a=>a.Contains("GET")),"failed workspace proof is read only");
        return ok;
    }
    const string step="Run isolated workspace";
    Check(await Verified(commit,branch,15368,step) && !await Verified(baseCommit,branch,15368,step) &&
        !await Verified(commit,branch+"-other",15368,step) && !await Verified(commit,branch,36,step) &&
        !await Verified(commit,branch,15368,"Checkout"),"review follow-up requires exact SHA, task, job and failed test step");
}
{
    async Task<DeliveryProof?> ReadPolicy(string head,int rules,bool stale,bool force)
    {
        var (api,calls)=Fixture(Ok(Pull(shaOverride:head).Insert(1,"\"merged\":false,\"changed_files\":1,")),
            Ok(JsonSerializer.Serialize(new{id=777L,commit_id=commit,state="COMMENTED"})),
            Ok(JsonSerializer.Serialize(new[]{new {filename=EngineeringDocumentGateway.DocumentPath}})),
            Ok(rules==0 ? "[]" : "[{}]"),
            Ok(JsonSerializer.Serialize(new {enforce_admins=new {enabled=true},allow_force_pushes=new {enabled=force},
                allow_deletions=new {enabled=false},required_pull_request_reviews=new {dismiss_stale_reviews=stale,
                    required_approving_review_count=0,require_last_push_approval=false,require_code_owner_reviews=false}})));
        var result=await api.PolicyProofAsync(taskId,new ParentDelivery("policy","test",42,commit,777),default);
        Check(calls.All(a=>a.Contains("GET")),"policy assessment cannot change GitHub");
        return result;
    }
    Check(await ReadPolicy(commit,0,true,false) is {Approvals:0,DismissStale:true} &&
        await ReadPolicy(commit,0,false,false) is {DismissStale:false} &&
        await ReadPolicy(baseCommit,0,true,false)==null && await ReadPolicy(commit,1,true,false)==null &&
        await ReadPolicy(commit,0,true,true)==null,"actual settings, head drift and unassessed rules fail closed");
    Pass("read-only policy report on original review and unchanged head");
}
static GitHubPullRequestGateway Configure(bool enabled, string? exe) => new(new ConfigurationBuilder().AddInMemoryCollection(
    new Dictionary<string, string?> { ["VirtualOffice:Engineering:AllowDocumentPublication"] = enabled.ToString(),
        ["VirtualOffice:Engineering:GitHubCliExecutable"] = exe }).Build());

foreach (var gateway in new[] { Configure(false, null), Configure(true, null), Configure(true, "gh.exe"),
    Configure(true, Path.Combine(Path.GetTempPath(), "gh.exe")), Configure(false, Path.Combine(Environment.CurrentDirectory, "gh.exe")) })
{
    Check(!gateway.Available, "production opt-in/trusted binary path");
    Block(await gateway.PreflightAsync(project, default), "github_cli_unavailable", "production constructor must not call CLI");
}
Pass("production opt-in requires an explicitly configured installed binary, not relative or untrusted paths");

var preflight = Fixture(Ok(goodRepository));
var verified = await preflight.Gateway.PreflightAsync(project, default);
Check(verified.Success && verified.Number is null && verified.Url is null && verified.Error is null, "repo preflight result");
Check(preflight.Calls.Count == 1 && preflight.Calls[0].SequenceEqual(new[] { "api", "--hostname", "github.com", "--method", "GET", repoApi }), "preflight fixed endpoint");
foreach (var bad in new[] {
    "{}", "[]", "{\"full_name\":\"another/repo\",\"permissions\":{\"push\":true}}",
    "{\"full_name\":\"" + repository + "\",\"permissions\":{\"push\":false}}",
    "{\"full_name\":\"" + repository + "\",\"permissions\":{\"push\":\"true\"}}",
    "{\"full_name\":\"" + repository + "\",\"permissions\":{\"push\":true,\"push\":true}}",
    goodRepository.Replace("\"archived\":false", "\"archived\":true"),
    goodRepository.Replace("\"disabled\":false", "\"disabled\":false,\"disabled\":true") })
{
    var denied = Fixture(Ok(bad));
    Block(await denied.Gateway.PreflightAsync(project, default), "github_repository_access_not_confirmed", "deny uncertain repo access");
}
foreach (var response in new[] { new CliResult(1, "PRIVATE_TOKEN_NEVER_LOG", false), new CliResult(0, goodRepository, true), Ok("{" ) })
{
    var denied = Fixture(response);
    Block(await denied.Gateway.PreflightAsync(project, default), "github_repository_access_failed", "malformed/auth/truncated preflight");
}
Pass("preflight fixed github.com repository and confirmed push permission; no branch-rules claim or raw error disclosure");

var expectedGet = new[] { "api", "--hostname", "github.com", "--method", "GET", pullsApi, "--raw-field", "state=all", "--raw-field", "head=PlatonovLex:" + branch, "--raw-field", "base=main", "--raw-field", "per_page=2" };
var expectedPost = new[] { "api", "--hostname", "github.com", "--method", "POST", pullsApi, "--raw-field", "title=Virtual Office: GitHub publication policy (Victor)", "--raw-field", "body=Virtual Office engineering task " + taskId + ". Prepared by Victor. Review in GitHub; no approval or merge is implied.", "--raw-field", "head=" + branch, "--raw-field", "base=main" };
foreach (var priorExists in new[] { false, true })
{
    var fixture = priorExists ? Fixture(Ok("[" + goodPr + "]")) : Fixture(Ok("[]"), Ok(goodPr));
    var result = await fixture.Gateway.CreateOrFindAsync(project, task, commit, default);
    Check(result.Success && result.Number == 42 && result.Url == url && result.Error is null, "exact PR result");
    Check(fixture.Calls.Count == (priorExists ? 1 : 2) && fixture.Calls[0].SequenceEqual(expectedGet), "lookup fixed args");
    if (!priorExists) Check(fixture.Calls[1].SequenceEqual(expectedPost), "single fixed POST args");
}
Pass("exact existing open PR accepted without POST; absent PR created with one fixed metadata-only POST");

var foxyTask = task with { AssigneeId = "foxy", WorkspaceAssigneeId = "foxy" };
var foxyPr = Fixture(Ok("[]"),Ok(goodPr));
Check((await foxyPr.Gateway.CreateOrFindAsync(project,foxyTask,commit,default)).Success &&
    foxyPr.Calls.Count == 2 && foxyPr.Calls[1].SequenceEqual(expectedPost.Select(x=>x.Replace("Victor","Foxy",StringComparison.Ordinal))),
    "Foxy-owned new PR transparent fixed service metadata");
var wrongFoxy = Fixture();
Block(await wrongFoxy.Gateway.CreateOrFindAsync(project,foxyTask with { WorkspaceAssigneeId="victor" },commit,default),"github_publication_identity","Foxy cannot publish Victor workspace");
Check(wrongFoxy.Calls.Count == 0,"Foxy mismatched workspace rejected before CLI");
Pass("Foxy publication fixed label and exact matching workspace owner");

foreach (var bad in new[] { Pull(branchOverride: "vo/task-other"), Pull(shaOverride: baseCommit),
    Pull(headRepository: "other/virtual-office"), Pull(baseRepository: "other/virtual-office"), Pull(baseRef: "other"),
    Pull(state: "closed"), Pull(urlOverride: "https://github.com/other/virtual-office/pull/42"),
    Pull(urlOverride: url + "?other=1"), Pull(urlOverride: "https://evil.example/pull/42"), Pull(number: 0), Pull(draft: true),
    goodPr.Replace("\"draft\":false", "\"draft\":false,\"draft\":true"),
    goodPr.Replace("\"number\":42", "\"number\":42,\"number\":42") })
{
    var existing = Fixture(Ok("[" + bad + "]"));
    Block(await existing.Gateway.CreateOrFindAsync(project, task, commit, default), "github_pull_request_conflict", "reject existing conflicting PR");
    Check(existing.Calls.Count == 1, "never POST on conflicting prior PR");
    var created = Fixture(Ok("[]"), Ok(bad));
    Block(await created.Gateway.CreateOrFindAsync(project, task, commit, default), "github_pull_request_creation_unconfirmed", "reject conflicting POST evidence");
    Check(created.Calls.Count == 2, "never retry conflicting POST");
}
var duplicate = Fixture(Ok("[" + goodPr + "," + goodPr + "]"));
Block(await duplicate.Gateway.CreateOrFindAsync(project, task, commit, default), "github_pull_request_conflict", "multiple prior PRs");
Check(duplicate.Calls.Count == 1, "no POST on multiple prior PRs");
Pass("closed, draft, wrong repo/head/base/SHA, invalid number, malicious URL, or duplicate prior PR blocks publication");

foreach (var response in new[] { Ok("{"), Ok("{}"), new CliResult(1, "PRIVATE_TOKEN_NEVER_LOG", false), new CliResult(0, "[]", true) })
{
    var lookup = Fixture(response);
    Block(await lookup.Gateway.CreateOrFindAsync(project, task, commit, default), "github_pull_request_lookup_failed", "uncertain lookup failed closed");
    Check(lookup.Calls.Count == 1, "no POST after uncertain lookup");
    var created = Fixture(Ok("[]"), response);
    Block(await created.Gateway.CreateOrFindAsync(project, task, commit, default), "github_pull_request_creation_unconfirmed", "uncertain POST failed closed");
    Check(created.Calls.Count == 2, "uncertain POST never retried");
}
var numberOfCalls = 0;
var timeout = new GitHubPullRequestGateway((args, _) => ++numberOfCalls == 1 ? Task.FromResult(Ok("[]")) : throw new OperationCanceledException());
Block(await timeout.CreateOrFindAsync(project, task, commit, default), "github_pull_request_creation_unconfirmed", "POST cancellation uncertain");
Check(numberOfCalls == 2, "POST timeout never retried");
Pass("malformed/truncated/failed transport and cancelled POST do not retry or expose raw errors");

foreach (var incorrect in new[] { task with { AssigneeId = "steve" }, task with { WorkspaceAssigneeId = "steve" },
    task with { TaskStatus = "done" }, task with { WorkspaceState = "preparing" }, task with { WorkspaceId = null },
    task with { TaskId = "task/path" }, task with { Branch = "main" }, task with { BaseCommit = null }, task with { ProjectId = "other" } })
{
    var fixture = Fixture();
    Block(await fixture.Gateway.CreateOrFindAsync(project, incorrect, commit, default), "github_publication_identity", "invalid task identity");
    Check(fixture.Calls.Count == 0, "identity gate before CLI call");
}
foreach (var wrongProject in new[] { project with { RemoteUrl = "https://evil.example/" }, project with { Id = "other" }, project with { BaseBranch = "other" } })
{
    var fixture = Fixture();
    Block(await fixture.Gateway.CreateOrFindAsync(wrongProject, task, commit, default), "github_publication_identity", "invalid project identity");
    Block(await fixture.Gateway.PreflightAsync(wrongProject, default), "github_repository_not_allowed", "invalid project preflight");
    Check(fixture.Calls.Count == 0, "allowlist gate before CLI call");
}
foreach (var badCommit in new[] { "bad", new string('A', 40), baseCommit })
{
    var fixture = Fixture();
    Block(await fixture.Gateway.CreateOrFindAsync(project, task, badCommit, default), "github_publication_identity", "bad expected SHA");
    Check(fixture.Calls.Count == 0, "expected commit gate before CLI call");
}
Pass("service allowlist and task/workspace/branch/commit identity gate all CLI calls");

// Code PRs require the same authenticated GitHub account and both immutable
// commits. Reconciliation may observe an already transitioned review task.
var codeTask = task with { TaskStatus = "in_progress" };
const string pilotId = "eb007b7ebf304de784ca01c5392a9152";
var pilot = foxyTask with { TaskStatus = "in_progress", TaskId = pilotId, Branch = "vo/task-" + pilotId };
var me = Ok("{\"id\":72001002}");
var accountGet = new[] { "api", "--hostname", "github.com", "--method", "GET", "user" };
string CodePull(EngineeringTaskView owner, string? parent = null, string? headSha = null, long account = 72001002) =>
    JsonSerializer.Serialize(new
    {
        number = 42, state = "open", draft = false, html_url = url, user = new { id = account },
        head = new { @ref = owner.Branch, sha = headSha ?? commit, repo = new { full_name = repository } },
        @base = new { @ref = "main", sha = parent ?? baseCommit, repo = new { full_name = repository } }
    });
foreach (var t in new[] { codeTask, pilot })
{
    var codeGet = expectedGet.Select(arg => arg.Replace(branch, t.Branch!, StringComparison.Ordinal)).ToArray();
    var create = Fixture(me, Ok("[]"), Ok(CodePull(t)));
    var codeResult = await create.Gateway.CreateOrFindCodeAsync(project, t, commit, default);
    Check(codeResult.Success && codeResult.Number == 42 && codeResult.Url == url &&
        create.Calls.Count == 3 && create.Calls[0].SequenceEqual(accountGet) && create.Calls[1].SequenceEqual(codeGet),
        "authenticated account, reserved branch and single code PR created");
    var argsPost = create.Calls[2];
    Check(argsPost.Length == expectedPost.Length && argsPost.Take(7).SequenceEqual(expectedPost.Take(7)) &&
        argsPost.Skip(10).SequenceEqual(new[] { "--raw-field", "head=" + t.Branch, "--raw-field", "base=main" }) &&
        argsPost[8] == "--raw-field" && argsPost[9].StartsWith("body=") && argsPost[9].Contains(t.TaskId), "controlled code POST fields");
    if (t == pilot)
        Check(argsPost[7] == "title=Sort the token usage report by confirmed consumption" &&
            new[] { "measured zero", "ties stable", "unknown totals last", "Prepared by Foxy", "Intended peer reviewer: Victor" }
                .All(part => argsPost[9].Contains(part, StringComparison.Ordinal)), "usage report PR title and authorship");
    else
        Check(argsPost[7] == "title=Virtual Office code changes for task " + taskId && argsPost[9].Contains("Prepared by Victor") &&
            argsPost[9].Contains("Intended peer reviewer: Foxy"), "other code tasks use neutral service title and opposite reviewer");
    var previous = Fixture(me, Ok("[" + CodePull(t) + "]"));
    Check(await previous.Gateway.CreateOrFindCodeAsync(project, t, commit, default) == codeResult &&
        previous.Calls.Count == 2 && previous.Calls.All(call => call[4] == "GET"), "matching code PR is not duplicated");
    foreach (var status in new[] { "in_progress", "review" })
    {
        var check = Fixture(me, Ok("[" + CodePull(t) + "]"));
        Check(await check.Gateway.CheckCodePullRequestAsync(project, t with { TaskStatus = status }, commit, default) == codeResult &&
            check.Calls.Count == 2 && check.Calls[0].SequenceEqual(accountGet) && check.Calls[1].SequenceEqual(codeGet),
            "exact code PR read-back is GET only in progress and review");
    }
}
var missingCode = Fixture(me, Ok("[]"));
Block(await missingCode.Gateway.CheckCodePullRequestAsync(project, codeTask, commit, default), "github_pull_request_missing", "absent PR lookup");
Check(missingCode.Calls.Count == 2 && missingCode.Calls.All(call => call[4] == "GET"), "absent code PR lookup cannot create");
var noAccount = Fixture(Ok("{\"id\":3,\"id\":4}"));
Block(await noAccount.Gateway.CreateOrFindCodeAsync(project, codeTask, commit, default), "github_account_unconfirmed", "ambiguous GitHub account");
Check(noAccount.Calls.Count == 1, "invalid account prevents POST");
foreach (var badCode in new[] { CodePull(codeTask, parent: commit), CodePull(codeTask, headSha: baseCommit), CodePull(codeTask, account: 42),
    CodePull(pilot), goodPr, CodePull(codeTask).Replace("\"draft\":false,", ""), CodePull(codeTask).Replace("\"open\"", "\"closed\""),
    CodePull(codeTask).Replace(repository, "foreign/fork"), CodePull(codeTask).Replace("\"id\":72001002", "\"id\":72001002,\"id\":72001002") })
{
    var conflict = Fixture(me, Ok("[" + badCode + "]"));
    Block(await conflict.Gateway.CreateOrFindCodeAsync(project, codeTask, commit, default), "github_pull_request_conflict", "wrong code PR evidence");
    Check(conflict.Calls.Count == 2 && conflict.Calls.All(call => call[4] == "GET"), "conflict cannot issue POST");
    var unmatched = Fixture(me, Ok("[]"), Ok(badCode));
    Block(await unmatched.Gateway.CreateOrFindCodeAsync(project, codeTask, commit, default), "github_pull_request_creation_unconfirmed", "unconfirmed code PR");
    Check(unmatched.Calls.Count == 3 && unmatched.Calls.Count(call => call[4] == "POST") == 1, "unconfirmed code POST never retried");
}
foreach (var badTask in new[] { task, codeTask with { WorkspaceAssigneeId = "foxy" }, codeTask with { Error = "blocked" },
    pilot with { AssigneeId = "victor", WorkspaceAssigneeId = "victor" }, codeTask with { Branch = "main" } })
{
    var refused = Fixture();
    Block(await refused.Gateway.CreateOrFindCodeAsync(project, badTask, commit, default), "github_publication_identity", "bad code PR task");
    Check(refused.Calls.Count == 0, "invalid code task blocked before CLI");
}
Block(await Configure(true, null).CreateOrFindCodeAsync(project, codeTask, commit, default),
    "github_code_publication_disabled", "separate code opt-in");
Pass("scoped code publication, actor, exact base/head, read-only reconciliation, missing PR, conflicts and ambiguous POST");

// Real PR review contract: all transport simulated; verify remote evidence rather than
// trusting the publication row, a caller-provided summary, or a patch.
const string reviewPath = "docs/github-publishing-policy.md";
const long reviewId = 123456789012;
var reviewDocument = "# Review rules\r\nТочное содержимое.\n" + new string('я', 4300) + "\n";
Check(EngineeringDocumentGateway.TryDocumentBytes(reviewDocument, out var reviewBytes, out var documentSha), "document evidence");
var blobHeader = Encoding.ASCII.GetBytes($"blob {reviewBytes.Length}\0");
var blobBytes = blobHeader.Concat(reviewBytes).ToArray();
var blobSha = Convert.ToHexStringLower(SHA1.HashData(blobBytes));
var publication = new EngineeringDocumentPublicationView(taskId, workspaceId, new string('e', 32), documentSha!,
    "pr_created", commit, 42, url, null, "2026-01-01", "2026-01-01", "2026-01-01", "2026-01-01");
var marker = "<!-- virtual-office-review:" + new string('f', 32) + " -->";
var reviewText = "Steve — internal technical review (not GitHub approval)\nFindings: correct.\n" + marker;
var reviewUrl = url + "#pullrequestreview-" + reviewId;
var prEndpoint = pullsApi + "/42";
var reviewEndpoint = prEndpoint + "/reviews";

string ReviewPull(string currentBase = "", string currentHead = "", int changedFiles = 1, bool draft = false,
    int number = 42, string state = "open") => JsonSerializer.Serialize(new
    {
        number, state, draft, html_url = url, changed_files = changedFiles,
        head = new { @ref = branch, sha = currentHead == "" ? commit : currentHead, repo = new { full_name = repository } },
        @base = new { @ref = "main", sha = currentBase == "" ? baseCommit : currentBase, repo = new { full_name = repository } }
    });
string ReviewFiles(string filename = reviewPath, string status = "added", string? sha = null, int deletions = 0)
    => JsonSerializer.Serialize(new[] { new { filename, status, sha = sha ?? blobSha, deletions, patch = "deliberately incomplete" } });
string ReviewContents(string? encoded = null, string path = reviewPath, string type = "file", string encoding = "base64",
    string? sha = null, int? size = null) => JsonSerializer.Serialize(new
    {
        path, type, encoding, sha = sha ?? blobSha, size = size ?? reviewBytes.Length,
        content = encoded ?? Convert.ToBase64String(reviewBytes, Base64FormattingOptions.InsertLineBreaks)
    });
string ReviewResponse(string? bodyOverride = null, string state = "COMMENTED", string? commitOverride = null,
    string? urlOverride = null, long id = reviewId) => JsonSerializer.Serialize(new
    {
        id, state, body = bodyOverride ?? reviewText, commit_id = commitOverride ?? commit, html_url = urlOverride ?? reviewUrl
    });
var goodReviewPr = ReviewPull();
var goodReviewFiles = ReviewFiles();
var goodReviewContents = ReviewContents();
var goodReviewComment = ReviewResponse();
CliResult[] ReadResponses() => [Ok(goodReviewPr), Ok(goodReviewFiles), Ok(goodReviewContents), Ok(goodReviewPr)];
string[] GetReviewArgs(string endpoint, params string[] tail) => ["api", "--hostname", "github.com", "--method", "GET", endpoint, .. tail];
var expectedReadCalls = new string[][]
{
    GetReviewArgs(prEndpoint), GetReviewArgs(prEndpoint + "/files", "--raw-field", "per_page=2"),
    GetReviewArgs(repoApi + "/contents/" + reviewPath, "--raw-field", "ref=" + commit), GetReviewArgs(prEndpoint)
};
void ReviewReadBlocked(EngineeringPrReviewSnapshot snapshot, string error) =>
    Check(!snapshot.Success && snapshot.Content is null && snapshot.Error == error, "review read block " + error + ": " + snapshot.Error);
void ReviewCommentBlocked(EngineeringPrReviewCommentResult response, string error) =>
    Check(!response.Success && response.ReviewId is null && response.ReviewUrl is null && response.Error == error,
        "review comment block " + error + ": " + response.Error);
bool CommentPost(string[] args) => args.Length > 4 && args[4] == "POST";

var reviewReader = Fixture(ReadResponses());
var snapshot = await reviewReader.Gateway.ReadReviewAsync(project, task, publication, reviewDocument, default);
Check(snapshot.Success && snapshot.Content == reviewDocument && snapshot.Error is null, "exact content preserved");
Check(reviewReader.Calls.Count == 4 && reviewReader.Calls.Zip(expectedReadCalls).All(pair => pair.First.SequenceEqual(pair.Second)),
    "all review reads fixed to expected endpoints and exact commit; no POST");
Pass("PR review snapshot verifies pinned base/head, same repository, one added file, Git blob and exact raw UTF-8 bytes before/after read");

foreach (var badPublication in new[] { publication with { Status = "blocked" }, publication with { WorkspaceId = taskId },
    publication with { TaskId = workspaceId }, publication with { DocumentRunId = "invalid" },
    publication with { DocumentSha256 = new string('a', 64) }, publication with { PrNumber = 43 },
    publication with { PrUrl = url + "?x=1" }, publication with { CommitSha = baseCommit }, publication with { PushedAt = null },
    publication with { Error = "failed" } })
{
    var bad = Fixture();
    ReviewReadBlocked(await bad.Gateway.ReadReviewAsync(project, task, badPublication, reviewDocument, default), "github_review_identity");
    ReviewCommentBlocked(await bad.Gateway.PostReviewCommentAsync(project, task, badPublication, reviewDocument, reviewText, default), "github_review_identity");
    Check(bad.Calls.Count == 0, "bad publication blocks both before CLI");
}
foreach (var badTask in new[] { task with { Error = "corrupt" }, task with { TaskStatus = "done" }, task with { AssigneeId = "steve" },
    task with { Branch = "main" }, task with { ProjectId = "other" } })
{
    var bad = Fixture();
    ReviewReadBlocked(await bad.Gateway.ReadReviewAsync(project, badTask, publication, reviewDocument, default), "github_review_identity");
    Check(bad.Calls.Count == 0, "bad task blocks before CLI");
}
var mismatchingDoc = Fixture();
ReviewReadBlocked(await mismatchingDoc.Gateway.ReadReviewAsync(project, task, publication, reviewDocument + "!", default), "github_review_identity");
Check(mismatchingDoc.Calls.Count == 0, "document byte mismatch before CLI");
Pass("PR review caller identity gate requires durable confirmed publication, correct commit, task/workspace/run and exact document SHA");

foreach (var invalidPr in new[] { ReviewPull(currentBase: new string('e', 40)), ReviewPull(currentHead: new string('f', 40)),
    ReviewPull(changedFiles: 2), ReviewPull(draft: true), ReviewPull(number: 43), ReviewPull(state: "closed"),
    goodReviewPr.Replace(repository, "wrong/repo"), goodReviewPr.Replace("\"draft\":false,", ""),
    goodReviewPr.Replace("\"changed_files\":1", "\"changed_files\":1,\"changed_files\":2") })
{
    var bad = Fixture(Ok(invalidPr));
    ReviewReadBlocked(await bad.Gateway.ReadReviewAsync(project, task, publication, reviewDocument, default), "github_review_revision_changed");
    Check(bad.Calls.Count == 1, "revision gate before reading files");
}
foreach (var result in new[] { Ok("[]"), Ok("{}"), Ok(ReviewFiles(status: "modified")), Ok(ReviewFiles(filename: "other")),
    Ok(ReviewFiles(deletions: 1)), Ok(ReviewFiles(sha: new string('0', 40))),
    Ok(goodReviewFiles.Replace("\"status\":\"added\"", "\"status\":\"added\",\"previous_filename\":\"other\"")),
    Ok("[" + goodReviewFiles[1..^1] + "," + goodReviewFiles[1..^1] + "]") })
{
    var bad = Fixture(Ok(goodReviewPr), result);
    ReviewReadBlocked(await bad.Gateway.ReadReviewAsync(project, task, publication, reviewDocument, default), "github_review_files_mismatch");
    Check(bad.Calls.Count == 2, "only allowed single added file");
}
foreach (var result in new[] { Ok(ReviewContents(encoded: "bad!")), Ok(ReviewContents(encoded: "YQ==")), Ok(ReviewContents(path: "other")),
    Ok(ReviewContents(type: "symlink")), Ok(ReviewContents(encoding: "none")), Ok(ReviewContents(sha: new string('0', 40))),
    Ok(ReviewContents(size: reviewBytes.Length + 1)),
    Ok(ReviewContents(encoded: Convert.ToBase64String(Encoding.UTF8.GetBytes(reviewDocument.Replace("\r\n", "\n"))))) })
{
    var bad = Fixture(Ok(goodReviewPr), Ok(goodReviewFiles), result);
    ReviewReadBlocked(await bad.Gateway.ReadReviewAsync(project, task, publication, reviewDocument, default), "github_review_content_mismatch");
    Check(bad.Calls.Count == 3, "remote bytes mismatch blocks before review");
}
var changedDuringRead = Fixture(Ok(goodReviewPr), Ok(goodReviewFiles), Ok(goodReviewContents), Ok(ReviewPull(currentHead: baseCommit)));
ReviewReadBlocked(await changedDuringRead.Gateway.ReadReviewAsync(project, task, publication, reviewDocument, default), "github_review_revision_changed");
Pass("PR review cannot read stale/foreign/draft/multiple-file/modified/symlink/byte-mismatching remote state or a changed revision");

var poster = Fixture([.. ReadResponses(), Ok("[]"), Ok(goodReviewPr), Ok(goodReviewComment), Ok(goodReviewComment), Ok(goodReviewPr)]);
var posted = await poster.Gateway.PostReviewCommentAsync(project, task, publication, reviewDocument, reviewText, default);
Check(posted.Success && posted.ReviewId == reviewId && posted.ReviewUrl == reviewUrl && posted.Error is null, "remote review comment confirmed");
var postCalls = poster.Calls.Where(CommentPost).ToArray();
Check(postCalls.Length == 1 && postCalls[0].SequenceEqual(new[] { "api", "--hostname", "github.com", "--method", "POST", reviewEndpoint,
    "--raw-field", "event=COMMENT", "--raw-field", "commit_id=" + commit, "--raw-field", "body=" + reviewText }),
    "only bounded COMMENT POST; never approve/request changes/merge");
Check(poster.Calls.Count == 9 &&
    poster.Calls[4].SequenceEqual(GetReviewArgs(reviewEndpoint, "--raw-field", "per_page=100", "--raw-field", "page=1")) &&
    poster.Calls[5].SequenceEqual(GetReviewArgs(prEndpoint)) &&
    poster.Calls[7].SequenceEqual(GetReviewArgs(reviewEndpoint + "/" + reviewId)), "lookup first and verify after POST");
var replayPoster = Fixture([.. ReadResponses(), Ok("[" + goodReviewComment + "]"), Ok(goodReviewPr), Ok(goodReviewComment)]);
Check(await replayPoster.Gateway.PostReviewCommentAsync(project, task, publication, reviewDocument, reviewText, default) == posted &&
    replayPoster.Calls.Count == 7 && replayPoster.Calls.All(args => !CommentPost(args)), "verified matching prior marker no duplicate POST");
Pass("PR review adds exactly one COMMENT on exact SHA, validates returned identity and GET evidence, matches prior marker without repost");

// Build service-authored comment attribution from the trusted immutable task pair.
var commentBuilder = typeof(EngineeringPrReviewView).Assembly.GetType("VirtualOffice.Api.EngineeringPrReviewComment")!
    .GetMethod("Build",System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic)!;
var peerVerdict = new EngineeringPrReviewView(taskId,workspaceId,publication.DocumentRunId,publication.DocumentSha256,commit,42,url,
    "verdict_ready",new string('f',32),"changes_requested","One concrete defect",["Check the exact SHA before review."],null,null,null,"","",AuthorId:"foxy",ReviewerId:"victor");
string? BuildPeer(EngineeringPrReviewView view) => (string?)commentBuilder.Invoke(null,[view]);
var victorBody = BuildPeer(peerVerdict);
var foxyBody = BuildPeer(peerVerdict with { AuthorId="victor", ReviewerId="foxy" });
Check(victorBody is not null && victorBody.StartsWith("### Victor · Developer / Peer Reviewer",StringComparison.Ordinal) &&
    foxyBody is not null && foxyBody.StartsWith("### Foxy · Developer / Peer Reviewer",StringComparison.Ordinal) &&
    BuildPeer(peerVerdict with { ReviewerId="foxy" }) is null &&
    BuildPeer(peerVerdict with { AuthorId="victor",ReviewerId="steve" })!.StartsWith("### Steve · Tech Lead",StringComparison.Ordinal),
    "peer comment identity complementary, self-review refused, legacy label preserved");
var victorReviewComment = ReviewResponse(bodyOverride:victorBody);
var victorPoster = Fixture([.. ReadResponses(),Ok("[]"),Ok(goodReviewPr),Ok(victorReviewComment),Ok(victorReviewComment),Ok(goodReviewPr)]);
Check((await victorPoster.Gateway.PostReviewCommentAsync(project,foxyTask,publication,reviewDocument,victorBody!,default)).Success &&
    victorPoster.Calls.Count(CommentPost)==1 && victorPoster.Calls.Single(CommentPost).Contains("body="+victorBody),
    "Victor peer COMMENT confirmed on exact Foxy PR head");
Pass("both peer identities in bounded COMMENT, no self-review or formal approval");

foreach (var list in new[] { Ok("[" + ReviewResponse(bodyOverride: reviewText + "x") + "]"),
    Ok("[" + ReviewResponse(state: "APPROVED") + "]"), Ok("[" + goodReviewComment + "," + goodReviewComment + "]"),
    Ok("[" + ReviewResponse(bodyOverride: reviewText.Replace(marker, marker.Replace(new string('f', 32), new string('e', 32)))) + "]") })
{
    var conflict = Fixture([.. ReadResponses(), list]);
    ReviewCommentBlocked(await conflict.Gateway.PostReviewCommentAsync(project, task, publication, reviewDocument, reviewText, default), "github_review_conflict");
    Check(conflict.Calls.Count == 5 && conflict.Calls.All(args => !CommentPost(args)), "conflicting marker must not authorize a POST");
}
foreach (var list in new[] { new CliResult(1, "raw-private-error", false), new CliResult(0, "[]", true), Ok("{}"),
    Ok("[" + string.Join(",", Enumerable.Repeat("{\"body\":null}", 100)) + "]") })
{
    var bad = Fixture([.. ReadResponses(), list]);
    ReviewCommentBlocked(await bad.Gateway.PostReviewCommentAsync(project, task, publication, reviewDocument, reviewText, default), "github_review_lookup_failed");
    Check(bad.Calls.Count == 5 && bad.Calls.All(args => !CommentPost(args)), "incomplete prior review list blocks");
}
foreach (var result in new[] { Ok(ReviewResponse(state: "APPROVED")), Ok(ReviewResponse(state: "CHANGES_REQUESTED")),
    Ok(ReviewResponse(commitOverride: baseCommit)), Ok(ReviewResponse(bodyOverride: "bad")), Ok(ReviewResponse(id: 0)),
    Ok(ReviewResponse(urlOverride: reviewUrl + "?bad=1")), new CliResult(1, "raw-private-error", false),
    new CliResult(0, goodReviewComment, true), Ok("{") })
{
    var bad = Fixture([.. ReadResponses(), Ok("[]"), Ok(goodReviewPr), result]);
    ReviewCommentBlocked(await bad.Gateway.PostReviewCommentAsync(project, task, publication, reviewDocument, reviewText, default),
        "github_review_comment_unconfirmed");
    Check(bad.Calls.Count == 7 && bad.Calls.Count(CommentPost) == 1, "uncertain POST result never retried");
}
var failedConfirm = Fixture([.. ReadResponses(), Ok("[]"), Ok(goodReviewPr), Ok(goodReviewComment), Ok(ReviewResponse(bodyOverride: "bad"))]);
ReviewCommentBlocked(await failedConfirm.Gateway.PostReviewCommentAsync(project, task, publication, reviewDocument, reviewText, default), "github_review_comment_unconfirmed");
Check(failedConfirm.Calls.Count(CommentPost) == 1, "GET mismatch not retried");
var changedAfterPost = Fixture([.. ReadResponses(), Ok("[]"), Ok(goodReviewPr), Ok(goodReviewComment), Ok(goodReviewComment), Ok(ReviewPull(currentHead: baseCommit))]);
ReviewCommentBlocked(await changedAfterPost.Gateway.PostReviewCommentAsync(project, task, publication, reviewDocument, reviewText, default), "github_review_comment_unconfirmed");
Check(changedAfterPost.Calls.Count(CommentPost) == 1, "changed head after POST not considered a confirmed current review");
var changedBeforePost = Fixture([.. ReadResponses(), Ok("[]"), Ok(ReviewPull(currentHead: baseCommit))]);
ReviewCommentBlocked(await changedBeforePost.Gateway.PostReviewCommentAsync(project, task, publication, reviewDocument, reviewText, default), "github_review_revision_changed");
Check(changedBeforePost.Calls.All(args => !CommentPost(args)), "changed head immediately before POST blocks");
Pass("PR review confirmation fails closed on conflicting/missing/full lookup, stale head, malformed/ambiguous POST/GET; never retries remote mutation");

foreach (var badBody in new[] { "unmarked", reviewText + "\n" + marker, reviewText + "\n@anyone", reviewText + "\nhttps://example.org",
    reviewText + "\n" + "github_" + "pat_" + "testtoken", reviewText + "\0", reviewText + new string('x', 6001) })
{
    var bad = Fixture();
    ReviewCommentBlocked(await bad.Gateway.PostReviewCommentAsync(project, task, publication, reviewDocument, badBody, default), "github_review_body_invalid");
    Check(bad.Calls.Count == 0, "no CLI with unsafe comment body");
}
var mockResponses = new Queue<CliResult>([.. ReadResponses(), Ok("[]"), Ok(goodReviewPr)]);
var ambiguousPosts = 0;
var cancelPoster = new GitHubPullRequestGateway((args, _) =>
{
    if (CommentPost(args)) { ambiguousPosts++; throw new OperationCanceledException(); }
    return Task.FromResult(mockResponses.Dequeue());
});
ReviewCommentBlocked(await cancelPoster.PostReviewCommentAsync(project, task, publication, reviewDocument, reviewText, default), "github_review_comment_unconfirmed");
Check(ambiguousPosts == 1, "timeout after accepted POST can only occur once");
Pass("review marker/body guards and cancelled POST reject locally or fail closed with zero automatic repeat");

// V20 correction: verify prior review before model invocation, accept precisely one
// prior known COMMENT marker and one exact current comment on the same PR's new head.
var preRevision = Fixture([.. ReadResponses(), Ok(goodReviewComment), Ok(goodReviewPr)]);
Check(await preRevision.Gateway.CheckPriorRevisionReviewAsync(project, task, publication, reviewDocument, reviewId, reviewText, default) &&
    preRevision.Calls.Count == 6 && preRevision.Calls.All(args => !CommentPost(args)), "prior review exact read-only preflight");
var alteredPrior = Fixture([.. ReadResponses(), Ok(ReviewResponse(bodyOverride: reviewText + " edited"))]);
Check(!await alteredPrior.Gateway.CheckPriorRevisionReviewAsync(project, task, publication, reviewDocument, reviewId, reviewText, default) &&
    alteredPrior.Calls.Count == 5 && alteredPrior.Calls.All(args => !CommentPost(args)), "edited prior review blocks revision preflight");
var newCommit = new string('d', 40);
var newDocument = reviewDocument + "Corrected policy\n" + new string('界', 10_806) + "\n";
Check(EngineeringDocumentGateway.TryDocumentBytes(newDocument, out var newBytes, out var newDocumentSha), "new document evidence");
var newBlob = Convert.ToHexStringLower(SHA1.HashData(Encoding.ASCII.GetBytes($"blob {newBytes.Length}\0").Concat(newBytes).ToArray()));
var newPublication = publication with { DocumentSha256 = newDocumentSha!, CommitSha = newCommit };
var newMarker = "<!-- virtual-office-review:" + new string('1', 32) + " -->";
var newBody = "Steve - second technical review\nCorrection checked.\n" + newMarker;
const long newReviewId = reviewId + 1;
var newReviewUrl = url + "#pullrequestreview-" + newReviewId;
var newResponse = ReviewResponse(bodyOverride: newBody, commitOverride: newCommit, urlOverride: newReviewUrl, id: newReviewId);
var newPull = ReviewPull(currentHead: newCommit);
CliResult[] RevisionReads() => [Ok(newPull), Ok(ReviewFiles(sha: newBlob)),
    Ok(ReviewContents(encoded: Convert.ToBase64String(newBytes), sha: newBlob, size: newBytes.Length)), Ok(newPull)];
Task<EngineeringPrReviewCommentResult> PostRevision(GitHubPullRequestGateway gateway) => gateway.PostRevisionReviewAsync(project, task,
    newPublication, newDocument, newBody, reviewId, commit, new string('f', 32), reviewText, default);

var revisionPoster = Fixture([.. RevisionReads(), Ok("[" + goodReviewComment + "]"), Ok(goodReviewComment), Ok(newPull),
    Ok(newResponse), Ok(newResponse), Ok(newPull)]);
var revisionPosted = await PostRevision(revisionPoster.Gateway);
Check(revisionPosted.Success && revisionPosted.ReviewId == newReviewId && revisionPosted.ReviewUrl == newReviewUrl &&
    revisionPoster.Calls.Count == 10 && revisionPoster.Calls.Count(CommentPost) == 1 &&
    revisionPoster.Calls.Single(CommentPost).SequenceEqual(new[] { "api", "--hostname", "github.com", "--method", "POST", reviewEndpoint,
        "--raw-field", "event=COMMENT", "--raw-field", "commit_id=" + newCommit, "--raw-field", "body=" + newBody }),
    "second COMMENT only on exact new SHA and original PR after prior body read-back");
var revisionReplay = Fixture([.. RevisionReads(), Ok("[" + goodReviewComment + "," + newResponse + "]"), Ok(goodReviewComment), Ok(newPull), Ok(newResponse)]);
Check(await PostRevision(revisionReplay.Gateway) == revisionPosted && revisionReplay.Calls.Count == 8 && revisionReplay.Calls.All(args => !CommentPost(args)),
    "exact confirmed second marker reconciles read-only without duplicate POST");
foreach (var list in new[] { "[]", "[" + ReviewResponse(bodyOverride: "no marker") + "]", "[" + ReviewResponse(bodyOverride: reviewText + " edited") + "]",
    "[" + ReviewResponse(commitOverride: newCommit) + "]", "[" + goodReviewComment + "," + goodReviewComment + "]", "[" + newResponse + "]" })
{
    var bad = Fixture([.. RevisionReads(), Ok(list)]);
    ReviewCommentBlocked(await PostRevision(bad.Gateway), "github_prior_review_conflict");
    Check(bad.Calls.Count == 5 && bad.Calls.All(args => !CommentPost(args)), "missing/tampered/duplicate prior review blocks second POST");
}
var unknownMarker = Fixture([.. RevisionReads(), Ok("[" + goodReviewComment + "," + ReviewResponse(bodyOverride: reviewText, id: reviewId + 8) + "]")]);
ReviewCommentBlocked(await PostRevision(unknownMarker.Gateway), "github_review_conflict");
Check(unknownMarker.Calls.All(args => !CommentPost(args)), "unknown Office marker blocks second review");
var editedDuringRead = Fixture([.. RevisionReads(), Ok("[" + goodReviewComment + "]"), Ok(ReviewResponse(bodyOverride: "changed prior body"))]);
ReviewCommentBlocked(await PostRevision(editedDuringRead.Gateway), "github_prior_review_conflict");
Check(editedDuringRead.Calls.All(args => !CommentPost(args)), "prior comment changed after list rejects mutation");
var wrongHead = Fixture([.. RevisionReads(), Ok("[" + goodReviewComment + "]"), Ok(goodReviewComment), Ok(goodReviewPr)]);
ReviewCommentBlocked(await PostRevision(wrongHead.Gateway), "github_review_revision_changed");
Check(wrongHead.Calls.All(args => !CommentPost(args)), "new PR head changed before second post");
var uncertainRevision = Fixture([.. RevisionReads(), Ok("[" + goodReviewComment + "]"), Ok(goodReviewComment), Ok(newPull), new CliResult(1, "private", false)]);
ReviewCommentBlocked(await PostRevision(uncertainRevision.Gateway), "github_review_comment_unconfirmed");
Check(uncertainRevision.Calls.Count(CommentPost) == 1, "ambiguous second POST never retried");
var sameMarker = Fixture();
ReviewCommentBlocked(await sameMarker.Gateway.PostRevisionReviewAsync(project, task, newPublication, newDocument, reviewText,
    reviewId, commit, new string('f', 32), reviewText, default), "github_prior_review_identity");
Check(sameMarker.Calls.Count == 0, "old and new markers cannot match");
Pass("V20 revision verifies old COMMENT, new PR head/bytes, distinct Office markers, exact confirmed same-PR second COMMENT; rejects tampering/replay");

// V21: a second correction and a third COMMENT must preserve and verify both
// prior exact review identities, including independent read-back for each.
EngineeringPriorReviewEvidence[] history =
[
    new(reviewId, commit, new string('f', 32), reviewText),
    new(newReviewId, newCommit, new string('1', 32), newBody)
];
string List(params string[] reviews) => "[" + string.Join(",", reviews) + "]";
var knownList = List(goodReviewComment, newResponse);
var historyPreflight = Fixture([.. RevisionReads(), Ok(knownList), Ok(goodReviewComment), Ok(newResponse), Ok(newPull)]);
Check(await historyPreflight.Gateway.CheckRevisionReviewHistoryAsync(project, task, newPublication, newDocument, history, default) &&
    historyPreflight.Calls.Count == 8 && historyPreflight.Calls.All(args => !CommentPost(args)),
    "second correction preflight checks all known old markers and exact old head");
foreach (var badHistoryList in new[]
{
    List(goodReviewComment), List(newResponse), List(goodReviewComment, goodReviewComment, newResponse),
    List(goodReviewComment, ReviewResponse(bodyOverride: newBody + " edited", commitOverride: newCommit, urlOverride: newReviewUrl, id: newReviewId)),
    List(goodReviewComment, newResponse, ReviewResponse(bodyOverride: newBody, id: newReviewId + 4))
})
{
    var bad = Fixture([.. RevisionReads(), Ok(badHistoryList)]);
    Check(!await bad.Gateway.CheckRevisionReviewHistoryAsync(project, task, newPublication, newDocument, history, default) &&
        bad.Calls.Count == 5 && bad.Calls.All(args => !CommentPost(args)), "history preflight blocks missing/edited/duplicated/foreign Office markers");
}
var readBackEdited = Fixture([.. RevisionReads(), Ok(knownList), Ok(ReviewResponse(bodyOverride: reviewText + " changed"))]);
Check(!await readBackEdited.Gateway.CheckRevisionReviewHistoryAsync(project, task, newPublication, newDocument, history, default),
    "oldest comment changed between list and GET blocks next correction");
var thirdCommit = new string('2', 40);
// Exercise the maximum-sized revision with wrapped base64. UTF-8 3-byte characters
// fill the largest valid blob while still being text within the revision character cap.
var thirdDocument = new string('界', 20_000);
Check(EngineeringDocumentGateway.TryDocumentBytes(thirdDocument, out var thirdBytes, out var thirdDocumentSha), "third document bytes/hash");
var thirdBlob = Convert.ToHexStringLower(SHA1.HashData(Encoding.ASCII.GetBytes($"blob {thirdBytes.Length}\0").Concat(thirdBytes).ToArray()));
var thirdPublication = newPublication with { DocumentSha256 = thirdDocumentSha!, CommitSha = thirdCommit };
var thirdMarker = "<!-- virtual-office-review:" + new string('2', 32) + " -->";
var thirdBody = "Steve - third technical review\n" + thirdMarker;
const long thirdReviewId = newReviewId + 1;
var thirdResponse = ReviewResponse(bodyOverride: thirdBody, commitOverride: thirdCommit, urlOverride: url + "#pullrequestreview-" + thirdReviewId, id: thirdReviewId);
var thirdPull = ReviewPull(currentHead: thirdCommit);
CliResult[] ThirdReads() => [Ok(thirdPull), Ok(ReviewFiles(sha: thirdBlob)),
    Ok(ReviewContents(encoded: Convert.ToBase64String(thirdBytes, Base64FormattingOptions.InsertLineBreaks), sha: thirdBlob, size: thirdBytes.Length)), Ok(thirdPull)];
Task<EngineeringPrReviewCommentResult> ThirdPost(GitHubPullRequestGateway gateway) => gateway.PostRevisionReviewHistoryAsync(project, task,
    thirdPublication, thirdDocument, thirdBody, history, default);

var thirdPoster = Fixture([.. ThirdReads(), Ok(knownList), Ok(goodReviewComment), Ok(newResponse), Ok(thirdPull),
    Ok(thirdResponse), Ok(thirdResponse), Ok(thirdPull)]);
var thirdPosted = await ThirdPost(thirdPoster.Gateway);
Check(thirdPosted.Success && thirdPosted.ReviewId == thirdReviewId && thirdPoster.Calls.Count == 11 &&
    thirdPoster.Calls.Count(CommentPost) == 1 &&
    thirdPoster.Calls.Single(CommentPost).SequenceEqual(new[] { "api", "--hostname", "github.com", "--method", "POST", reviewEndpoint,
        "--raw-field", "event=COMMENT", "--raw-field", "commit_id=" + thirdCommit, "--raw-field", "body=" + thirdBody }),
    "third COMMENT on exact new head of same PR after all previous evidence verified");
var thirdReplay = Fixture([.. ThirdReads(), Ok(List(newResponse, thirdResponse, goodReviewComment)), Ok(goodReviewComment), Ok(newResponse),
    Ok(thirdPull), Ok(thirdResponse)]);
Check(await ThirdPost(thirdReplay.Gateway) == thirdPosted && thirdReplay.Calls.All(args => !CommentPost(args)),
    "same exact third marker reconciles without mutation");
foreach (var badHistoryList in new[]
{
    List(newResponse), List(goodReviewComment), List(goodReviewComment, newResponse, goodReviewComment),
    List(goodReviewComment, newResponse, thirdResponse, thirdResponse),
    List(goodReviewComment, newResponse, ReviewResponse(bodyOverride: thirdBody, commitOverride: newCommit, id: thirdReviewId))
})
{
    var bad = Fixture([.. ThirdReads(), Ok(badHistoryList)]);
    Check(!(await ThirdPost(bad.Gateway)).Success && bad.Calls.Count == 5 && bad.Calls.All(args => !CommentPost(args)),
        "incomplete, duplicate, or wrong-head prior/current marker blocks third POST");
}
foreach (var badHistory in new EngineeringPriorReviewEvidence[][]
{
    [], [history[0], history[0]], [history[0], history[1] with { RunId = history[0].RunId }],
    [history[0], history[1] with { CommitSha = thirdCommit }], [history[0] with { Body = "unmarked" }, history[1]]
})
{
    var bad = Fixture();
    ReviewCommentBlocked(await bad.Gateway.PostRevisionReviewHistoryAsync(project, task, thirdPublication, thirdDocument, thirdBody, badHistory, default),
        "github_prior_review_identity");
    Check(bad.Calls.Count == 0, "malformed persisted history blocks before any CLI");
}
var stalePreflight = Fixture();
Check(!await stalePreflight.Gateway.CheckRevisionReviewHistoryAsync(project, task, newPublication, newDocument, [history[0]], default) &&
    stalePreflight.Calls.Count == 0, "history must end at current old publication head");
Pass("V21 second correction and third same-PR COMMENT with every previous marker verified; stale/edited/duplicate/missing histories fail closed");
await CodeReviewContract.RunAsync(project, pilot with { TaskStatus = "review" }, commit);
Console.WriteLine("Offline GitHub PR contract complete. In-memory fixture only: no real CLI, auth, API, remote or approval was exercised.");
