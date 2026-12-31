using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VirtualOffice.Api;
using static VirtualOffice.Api.GitHubPullRequestGateway;

internal static class CodeReviewContract
{
    private const string Repo = "PlatonovLex/virtual-office";
    private const string Api = "repos/" + Repo;
    private const string Pull = Api + "/pulls/2";
    private const string Url = "https://github.com/" + Repo + "/pull/2";
    private const string CommentUrl = Url + "#pullrequestreview-510";
    private const string Reviews = Pull + "/reviews";
    private const string Source = "frontend/usage.js";
    private const string Added = "frontend/tests/usage-logic.mjs";
    private const string Before = "one\r\ntwo\nthree\nчетыре";
    private const string After = "one\r\nsecond\nthree\nчетыре\n";
    private const string NewFile = "test()\n";
    private const string Body = "Victor · Peer review\nПроверено.\n<!-- virtual-office-review:11111111111111111111111111111111 -->";

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new Exception("FAIL code PR " + label);
    }

    private static string Blob(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return Convert.ToHexStringLower(SHA1.HashData(Encoding.ASCII.GetBytes($"blob {bytes.Length}\0").Concat(bytes).ToArray()));
    }

    private static string Sha(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string FileJson(string path, string text, string? body = null) => JsonSerializer.Serialize(new
    {
        path, type = "file", encoding = "base64", size = Encoding.UTF8.GetByteCount(text), sha = Blob(text),
        content = Convert.ToBase64String(Encoding.UTF8.GetBytes(body ?? text))
    });

    private sealed record Step(string[] Args, CliResult Response);
    private static Step StepFor(string method, string endpoint, string json, params string[] fields) =>
        new(["api", "--hostname", "github.com", "--method", method, endpoint,
            .. fields.SelectMany(f => new[] { "--raw-field", f })], new(0, json, false));

    private static (GitHubPullRequestGateway Gateway, List<string[]> Calls) Fixture(IEnumerable<Step> sequence)
    {
        var remaining = new Queue<Step>(sequence);
        var calls = new List<string[]>();
        return (new GitHubPullRequestGateway((args, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            Check(remaining.Count > 0, "unexpected request");
            var step = remaining.Dequeue();
            Check(args.SequenceEqual(step.Args), "unexpected command or order for " + step.Args[5]);
            calls.Add(args);
            return Task.FromResult(step.Response);
        }), calls);
    }

    internal static async Task RunAsync(EngineeringProject project, EngineeringTaskView task, string commit)
    {
        var pub = new EngineeringCodePublication("published", commit, 2, Url, null);
        var code = new EngineeringCodeView(task.TaskId, new string('1', 32), task.WorkspaceId!, new string('e', 32), "applied",
            [new(Source, Sha(Before), Before), new(Added, null, null)],
            [new(Source, Sha(Before), After, Sha(After)), new(Added, null, NewFile, Sha(NewFile))],
            new string('a', 64), null, "2026-01-01", "2026-01-01", "2026-01-01", "foxy", "victor",
            Recovered: true, Publication: pub);
        var pr = JsonSerializer.Serialize(new
        {
            number = 2, user = new { id = 37 }, state = "open", draft = false, html_url = Url, changed_files = 2, commits = 1,
            head = new { @ref = task.Branch, sha = commit, repo = new { full_name = Repo } },
            @base = new { @ref = "main", sha = task.BaseCommit, repo = new { full_name = Repo } }
        });
        var fileList = JsonSerializer.Serialize(new[]
        {
            new { filename = Added, sha = Blob(NewFile), status = "added", deletions = 0, patch = "ignore truncated patch" },
            new { filename = Source, sha = Blob(After), status = "modified", deletions = 2, patch = "ignore untrusted patch" }
        });
        var comment = JsonSerializer.Serialize(new
        {
            id = 510, state = "COMMENTED", html_url = CommentUrl, commit_id = commit, body = Body, user = new { id = 37 }
        });
        var check = StepFor("GET", Pull, pr);
        Step[] read = [
            StepFor("GET", "user", "{\"id\":37}"), check,
            StepFor("GET", Pull + "/files", fileList, "per_page=5"),
            StepFor("GET", Api + "/contents/" + Source, FileJson(Source, Before), "ref=" + task.BaseCommit),
            StepFor("GET", Api + "/contents/" + Source, FileJson(Source, After), "ref=" + commit),
            StepFor("GET", Api + "/contents/" + Added, FileJson(Added, NewFile), "ref=" + commit), check
        ];
        var history = StepFor("GET", Reviews, "[]", "per_page=100", "page=1");
        var post = StepFor("POST", Reviews, comment, "event=COMMENT", "commit_id=" + commit, "body=" + Body);
        var verify = StepFor("GET", Reviews + "/510", comment);
        Step[] write = [.. read, history, check, post, verify, check];
        var good = Fixture(read);
        var snapshot = await good.Gateway.ReadCodeReviewAsync(project, task, code, default);
        Check(snapshot.Success && snapshot.Content ==
            "--- /dev/null\n+++ b/frontend/tests/usage-logic.mjs\n@@ -0,0 +1,1 @@\n+test()\n" +
            "--- a/frontend/usage.js\n+++ b/frontend/usage.js\n@@ -1,4 +1,4 @@\n one\r\n-two\n+second\n three\n-четыре\n\\ No newline at end of file\n+четыре\n" &&
            good.Calls.Count == read.Length, "exact unified diff from verified base/head, preserving newlines and ignoring PR patches");
        var many = new string('\n', 11_999) + "x";
        var other = "y" + new string('\n', 11_999);
        Check(CodeReviewDiff([new(Source, Sha(many), many)], [new(Source, Sha(many), other, Sha(other))]) is null,
            "oversized diff is rejected before posting");
        foreach (var invalid in new[]
        {
            code with { ReviewerId = "foxy" }, code with { AuthorId = "victor", ReviewerId = "foxy" },
            code with { ProposalSha256 = null }, code with { Status = "blocked" }, code with { WorkspaceId = task.TaskId },
            code with { Changes = [code.Changes![0] with { Content = "wrong" }] },
            code with { Publication = pub with { PullRequestNumber = 8 } },
            code with { Publication = pub with { CommitSha = task.BaseCommit } },
            code with { Publication = pub with { Status = "publishing" } }
        })
        {
            var bad = Fixture([]);
            Check(!(await bad.Gateway.ReadCodeReviewAsync(project, task, invalid, default)).Success &&
                !(await bad.Gateway.PostCodeReviewCommentAsync(project, task, invalid, Body, default)).Success,
                "invalid local evidence before CLI");
        }
        foreach (var invalid in new[] { task with { TaskStatus = "in_progress" }, task with { Branch = "main" },
            task with { ProjectId = "other" }, task with { WorkspaceAssigneeId = "victor" } })
            Check(!(await Fixture([]).Gateway.ReadCodeReviewAsync(project, invalid, code, default)).Success, "task binding");
        var unsafeBody = Fixture([]);
        Check(!(await unsafeBody.Gateway.PostCodeReviewCommentAsync(project, task, code, Body + "\n@mention", default)).Success &&
            !(await unsafeBody.Gateway.PostCodeReviewCommentAsync(project, task, code, "missing marker", default)).Success,
            "unsafe review body");
        Console.WriteLine("PASS code review identity, exact scoped GitHub blobs, deterministic unified diff and bounded output");

        static Step Substitute(Step step, string data) => step with { Response = new(0, data, false) };
        foreach (var (index, data) in new (int, string)[]
        {
            (0, "{\"id\":37,\"id\":37}"), (1, pr.Replace("\"id\":37", "\"id\":77")),
            (1, pr.Replace("\"changed_files\":2", "\"changed_files\":3")), (1, pr.Replace("\"commits\":1", "\"commits\":2")),
            (1, pr.Replace(task.BaseCommit!, commit)), (1, pr.Replace(Repo, "malicious/fork")),
            (1, pr.Replace("open", "closed")), (1, pr.Replace("\"number\":2", "\"number\":3")),
            (2, fileList.Replace(Added, Source)), (2, fileList.Replace(Added, "frontend/other.js")),
            (2, fileList.Replace("modified", "renamed")), (2, fileList.Replace("added", "modified")),
            (2, fileList.Replace(Blob(After), Blob(Before))), (2, fileList.Replace("\"deletions\":0", "\"deletions\":1")),
            (2, fileList.Replace("\"filename\":", "\"previous_filename\":\"other\",\"filename\":")),
            (3, FileJson(Source, Before, "wrong")), (4, FileJson(Source, After, "bad")), (5, FileJson(Added, NewFile, "fake")),
            (6, pr.Replace(commit, task.BaseCommit!))
        })
        {
            var altered = read.ToArray();
            altered[index] = Substitute(read[index], data);
            var bad = Fixture(altered);
            var failed = await bad.Gateway.ReadCodeReviewAsync(project, task, code, default);
            Check(!failed.Success && failed.Content is null && bad.Calls.Count == index + 1, "bad or stale evidence at " + index);
            var blocked = Fixture(altered);
            Check(!(await blocked.Gateway.PostCodeReviewCommentAsync(project, task, code, Body, default)).Success &&
                blocked.Calls.All(c => c[4] == "GET"), "pre-post revalidation");
        }
        Console.WriteLine("PASS code review refuses changed PR owner, branch state, commit, files, renames and incorrect bytes before any write");
        var sent = Fixture(write);
        var accepted = await sent.Gateway.PostCodeReviewCommentAsync(project, task, code, Body, default);
        Check(accepted == new EngineeringPrReviewCommentResult(true, 510, CommentUrl, null) &&
            sent.Calls.Count == write.Length && sent.Calls.Count(c => c[4] == "POST") == 1, "COMMENT readback");
        var existing = Fixture([.. read, Substitute(history, "[" + comment + "]"), check, verify, check]);
        Check(await existing.Gateway.PostCodeReviewCommentAsync(project, task, code, Body, default) == accepted &&
            existing.Calls.All(c => c[4] == "GET"), "existing COMMENT idempotent");
        foreach (var (index, data) in new (int, string)[]
        {
            (7, "[" + comment + "," + comment + "]"), (7, "[" + comment.Replace("Victor", "Changed") + "]"),
            (7, "[" + comment.Replace("\"id\":37", "\"id\":47") + "]"), (8, pr.Replace(commit, task.BaseCommit!)),
            (9, comment.Replace("COMMENTED", "APPROVED")), (9, "broken JSON"),
            (10, comment.Replace("\"id\":37", "\"id\":88")), (10, comment.Replace("Victor", "edited")),
            (11, pr.Replace(commit, task.BaseCommit!))
        })
        {
            var steps = write.ToArray();
            steps[index] = Substitute(write[index], data);
            var bad = Fixture(steps);
            var failed = await bad.Gateway.PostCodeReviewCommentAsync(project, task, code, Body, default);
            Check(!failed.Success && failed.ReviewUrl is null && bad.Calls.Count == index + 1 &&
                bad.Calls.Count(a => a[4] == "POST") == (index < 9 ? 0 : 1), "conflict/uncertain write at " + index);
        }
        Console.WriteLine("PASS code COMMENT once, exact marker reconciliation, no duplicates, no approval, fresh readback and head verification");
        await RunRoundsAsync(project, task, code, read, history, post, verify);
    }

    private static async Task MergeContract(EngineeringProject project, EngineeringTaskView task, EngineeringCodeView source,
        EngineeringPriorReviewEvidence[] prior, Step[] snapshot, Step metadata)
    {
        var head=source.Publication!.CommitSha!;
        var sha=new string('9',40);
        var code=source with { Review=new(task.TaskId,task.WorkspaceId!,source.RunId,source.ProposalSha256!,
            head,2,Url,"commented",prior[0].RunId,"approve","ok",[],null,prior[0].ReviewId,CommentUrl,"","") };
        var ready=new CodeQaView(task.TaskId,new string('8',32),head,2,"passed",new string('7',32),"PASS test",
            new(head,"passed",["checked"],[]),null,null,"",[
                new(1,"steve","approve","s","ok",null,""),new(2,"kitty","approve","k","ok",null,""),
                new(3,"sam","ready","p","ok",null,"")],new("pending",null,null,""));
        var open=metadata.Response.Output[..^1]+",\"merged\":false,\"mergeable\":true,\"mergeable_state\":\"clean\",\"merge_commit_sha\":\""+sha+"\"}";
        var closed=open.Replace("\"open\"","\"closed\"").Replace("\"merged\":false","\"merged\":true,\"merged_at\":\"2026-12-31T12:30:00Z\"");
        var get=StepFor("GET",Pull,open);
        var merged=StepFor("GET",Pull,closed);
        var check=StepFor("GET",Api+"/commits/"+head+"/check-runs",JsonSerializer.Serialize(new {
            total_count=1,check_runs=new[]{new {head_sha=head,name="office-verify",app=new {slug="github-actions"},status="completed",conclusion="success"}}}),"per_page=100");
        var status=StepFor("GET",Api+"/commits/"+head+"/status",JsonSerializer.Serialize(new {sha=head,total_count=0}));
        var rules=StepFor("GET",Api+"/branches/main/protection","{\"required_status_checks\":{\"strict\":true,\"contexts\":[\"office-verify\"]},\"enforce_admins\":{\"enabled\":true}}");
        var put=StepFor("PUT",Pull+"/merge","{\"merged\":true}","sha="+head,"merge_method=merge");
        Step[] preflight=[get,check,status,rules,..snapshot,get];
        async Task<MergeObservation> Run(Step[] responses,CodeQaView input,int writes=0,bool reserve=true)
        {
            var f=Fixture(responses);
            int count=0;
            var result=await f.Gateway.ReconcileMergeAsync(project,task,code,input,prior,()=>{ count++;return reserve; },default);
            Check(f.Calls.Count==responses.Length && f.Calls.Count(c=>c[4]=="PUT")==writes &&
                count==(reserve?writes:1),"bounded SHA-pinned merge requests");
            return result;
        }
        Check((await Run([..preflight,put,merged],ready,1)).MergeSha==sha,"one PUT and independent GET");
        var extra=snapshot[..^2];
        extra[^1]=extra[^1] with {Response=new(0,extra[^1].Response.Output[..^1]+",{\"id\":765,\"body\":\"fix\",\"state\":\"CHANGES_REQUESTED\"}]",false)};
        Check((await Run([get,check,status,rules,..extra],ready)).MergeSha==null,"unresolved external objection stops merge");
        Check((await Run([..preflight,put,get],ready,1)).MergeSha==null,"PUT success alone cannot finish a task");
        Check((await Run(preflight,ready,0,false)).MergeSha==null,"lost reservation prevents write");
        foreach(var state in new[]{"submitted","observe"})
        {
            var old=ready with {Merge=new(state,null,null,"")};
            Check((await Run([get],old)).MergeSha==null && (await Run([merged],old)).MergeSha==sha,"readback only "+state);
        }
        foreach(var bad in new[]{closed.Replace(head,new string('7',40)),closed.Replace("main","other"),closed.Replace(Repo,"foreign/repo"),
            closed.Replace("\"merged\":true","\"merged\":false"),closed.Replace("\"merged_at\"","\"unknown\""),
            open.Replace("\"draft\":false","\"draft\":true"),open.Replace(task.BaseCommit!,new string('2',40))})
            Check((await Run([StepFor("GET",Pull,bad)],ready)).MergeSha==null,"reject foreign or unconfirmed PR");
        foreach(var bad in new[]{check.Response.Output.Replace("success","failure"),check.Response.Output.Replace(head,sha),
            check.Response.Output.Replace("github-actions","other"),check.Response.Output.Replace("office-verify","ignored"),
            check.Response.Output.Replace("\"total_count\":1","\"total_count\":2")})
            Check((await Run([get,check with {Response=new(0,bad,false)}],ready)).Reason==WaitingForChecks,"CI blocks before PUT");
        Check((await Run([get,check,status,rules with {Response=new(0,"{}",false)}],ready)).Reason==WaitingForProtection,"no bypass");
        Check((await Run([],ready with { ChangedHead=sha })).MergeSha==null &&
            (await Run([],ready with { Acceptance=[] })).MergeSha==null,"no merge for stale or incomplete team evidence");
        Console.WriteLine("PASS protected main, exact head and CI, one reserved merge, existing merge reconciliation and rejection cases");
    }

    private static async Task RunRoundsAsync(EngineeringProject project, EngineeringTaskView task, EngineeringCodeView code,
        Step[] first, Step list, Step post, Step verify)
    {
        var head = code.Publication!.CommitSha!;
        var progress = task with { TaskStatus = "in_progress" };
        var history = Enumerable.Range(0, 3).Select(i =>
        {
            var run = new string((char)('5' + i), 32);
            return new EngineeringPriorReviewEvidence(500 + i, new string((char)('d' + i), 40), run,
                $"Review {i}\n<!-- virtual-office-review:{run} -->");
        }).ToArray();
        static Step Replace(Step step, string output) => step with { Response = new(0, output, false) };
        static string Review(EngineeringPriorReviewEvidence prior) => JsonSerializer.Serialize(new
        {
            id = prior.ReviewId, state = "COMMENTED", html_url = Url + "#pullrequestreview-" + prior.ReviewId,
            commit_id = prior.CommitSha, body = prior.Body, user = new { id = 37 }
        });
        string Commits(string[] chain) => JsonSerializer.Serialize(chain.Select((sha, i) =>
            new { sha, parents = new[] { new { sha = i == 0 ? task.BaseCommit : chain[i - 1] } } }));
        foreach (var invalid in new EngineeringPriorReviewEvidence[][]
        {
            [], [.. history, history[0] with { CommitSha = head }], [history[0], history[0]],
            [history[0] with { RunId = new string('3', 32) }], [history[0] with { CommitSha = task.BaseCommit! }],
            [history[0] with { CommitSha = head }, history[1]], [history[0] with { Body = "unmarked" }],
            [history[0], history[1] with { CommitSha = history[0].CommitSha }],
            [history[0], history[1] with { ReviewId = history[0].ReviewId }], [null!]
        })
        {
            var denied = Fixture([]);
            Check(!(await denied.Gateway.ReadCodeRoundAsync(project, task, code, invalid, default)).Success &&
                !(await denied.Gateway.PostCodeRoundAsync(project, task, code, invalid, Body, default)).Success,
                "invalid immutable round history refused before CLI");
        }
        Check(!(await Fixture([]).Gateway.PostCodeRoundAsync(project, task, code, history, history[0].Body, default)).Success,
            "cannot reuse a previous marker on a new head");

        foreach (var count in new[] { 1, 2, 3 })
        foreach (var reviewed in new[] { true, false })
        {
            var prior = history[..count];
            if (reviewed) prior[^1] = prior[^1] with { CommitSha = head };
            var chain = prior.Select(r => r.CommitSha).ToList();
            if (!reviewed) chain.Add(head);
            var metadata = Replace(first[1], first[1].Response.Output.Replace("\"commits\":1", "\"commits\":" + chain.Count));
            var ancestry = StepFor("GET", Pull + "/commits", Commits(chain.ToArray()), "per_page=5");
            Step[] files = [first[0], metadata, ancestry, .. first[2..^1]];
            var responses = prior.Select(Review).ToArray();
            var historyList = Replace(list, "[" + string.Join(',', responses) + "]");
            var comments = prior.Select((p, i) => StepFor("GET", Reviews + "/" + p.ReviewId, responses[i])).ToArray();
            Step[] read = [.. files, historyList, .. comments, metadata];
            if (count==1 && reviewed)
            {
                await MergeContract(project,task,code,prior,read,metadata);
            }
            var input = reviewed ? progress : task;
            var good = Fixture(read);
            var snapshot = await good.Gateway.ReadCodeRoundAsync(project, input, code, prior, default);
            Check(snapshot.Success && snapshot.Content == CodeReviewDiff(code.Baselines, code.Changes!) &&
                good.Calls.Count == read.Length && good.Calls.All(c => c[4] == "GET"), "read verified ancestry and prior comments");
            if (reviewed)
            {
                Check(!(await Fixture([]).Gateway.PostCodeRoundAsync(project, input, code, prior, Body, default)).Success,
                    "reviewed head cannot receive a second review");
                continue;
            }
            Step[] write = [.. files, metadata, historyList, .. comments, metadata, post, verify, metadata];
            var sent = Fixture(write);
            var confirmed = await sent.Gateway.PostCodeRoundAsync(project, progress, code, prior, Body, default);
            Check(confirmed.Success && confirmed.ReviewUrl == CommentUrl && sent.Calls.Count == write.Length &&
                sent.Calls.Count(c => c[4] == "POST") == 1, "one new COMMENT after pinned ordered history");
            var existing = Replace(list, "[" + string.Join(',', responses) + "," + post.Response.Output + "]");
            var replay = Fixture([.. files, metadata, existing, .. comments, metadata, verify, metadata]);
            Check(await replay.Gateway.PostCodeRoundAsync(project, task, code, prior, Body, default) == confirmed &&
                replay.Calls.All(c => c[4] == "GET"), "current marker reconciled alongside prior comments");
            if (count != 3) continue;
            var wrongParent = ancestry.Response.Output.Replace(task.BaseCommit!, head);
            var merge = ancestry.Response.Output.Replace("\"parents\":[", "\"parents\":[{\"sha\":\"" + head + "\"},");
            foreach (var (readIndex, writeIndex, payload) in new (int, int, string)[]
            {
                (1, 1, first[1].Response.Output), (2, 2, wrongParent), (2, 2, merge),
                (2, 2, Commits([.. chain.AsEnumerable().Reverse()])), (2, 2, Commits(chain.Skip(1).ToArray())),
                (2, 2, Commits([.. chain, new string('8',40)])),
                (files.Length, files.Length + 1, "[]"), (files.Length, files.Length + 1, "[" + string.Join(',', responses) + "," + responses[0] + "]"),
                (files.Length, files.Length + 1, historyList.Response.Output.Replace("Review 1", "tampered")),
                (files.Length, files.Length + 1, historyList.Response.Output.Replace("\"id\":37", "\"id\":38")),
                (files.Length + 1, files.Length + 2, responses[0].Replace("Review 0", "edited")),
                (files.Length + 2, files.Length + 3, responses[1].Replace(prior[1].CommitSha, head)),
                (files.Length + 3, files.Length + 4, responses[2].Replace("COMMENTED", "APPROVED")),
                (read.Length - 1, write.Length - 4, metadata.Response.Output.Replace(head, task.BaseCommit!))
            })
            {
                var invalidRead = read.ToArray();
                invalidRead[readIndex] = Replace(invalidRead[readIndex], payload);
                var blocked = Fixture(invalidRead);
                Check(!(await blocked.Gateway.ReadCodeRoundAsync(project, progress, code, prior, default)).Success &&
                    blocked.Calls.Count == readIndex + 1, "round evidence rejected at " + readIndex);
                var invalidWrite = write.ToArray();
                invalidWrite[writeIndex] = Replace(invalidWrite[writeIndex], payload);
                var refused = Fixture(invalidWrite);
                Check(!(await refused.Gateway.PostCodeRoundAsync(project, task, code, prior, Body, default)).Success &&
                    refused.Calls.Count == writeIndex + 1 && refused.Calls.All(c => c[4] != "POST"),
                    "round blocked before comment at " + writeIndex);
            }
        }
        Console.WriteLine("PASS one to three code correction rounds, exact commit ancestry, verified review history, COMMENT-only idempotent posting");
    }
}
