using VirtualOffice.Api;

var cases = 0;
var id = new string('a', 32);
var workspace = new string('b', 32);
var run = new string('c', 32);
var digest = new string('d', 64);
var sha = new string('e', 40);
const string url = "https://github.com/PlatonovLex/virtual-office/pull/42";
var reserved = new EngineeringDocumentPublicationView(id, workspace, run, digest, "committing", null, null, null, null, "created", "updated");

async Task Check(string name, string? fail, string expectedStatus, string expectedOperations, string? expectedSha = null, int? expectedNumber = null)
{
    var log = new List<string>();
    var persisted = reserved;
    var operations = new EngineeringPublicationOperations(
        _ => { log.Add("access"); return Task.FromResult(new EngineeringPullRequestResult(fail != "access", null, null, "github_access_failed")); },
        _ => { log.Add("commit"); return Task.FromResult(new EngineeringPublicationGitResult(fail != "commit", fail == "malformed_commit" ? "bad" : sha, "commit_failed")); },
        (sent, _) => { if (sent != sha) throw new InvalidOperationException("wrong commit"); log.Add("push");
            return Task.FromResult(new EngineeringPublicationGitResult(fail != "push", fail == "wrong_push_sha" ? new string('f', 40) : sha, "push_failed")); },
        (sent, _) => { if (sent != sha) throw new InvalidOperationException("wrong PR head"); log.Add("pr");
            if (fail == "pr_exception") throw new IOException("synthetic uncertain remote response");
            return Task.FromResult(new EngineeringPullRequestResult(fail != "pr", 42, fail == "bad_url" ? "https://invalid.example/pull/42" : url, "pr_failed")); });
    EngineeringDocumentPublicationView Persist(EngineeringDocumentPublicationView before, string next, string? commit, int? number, string? prUrl, string? error)
    {
        if (before != persisted) throw new InvalidOperationException("stale stage");
        log.Add("persist:" + next);
        if (fail == "persist_pushed" && next == "pushed") throw new IOException("synthetic persistence failure");
        persisted = persisted with { Status = next, CommitSha = commit ?? persisted.CommitSha, PrNumber = number ?? persisted.PrNumber,
            PrUrl = prUrl ?? persisted.PrUrl, Error = error };
        return persisted;
    }
    var result = await EngineeringPublicationPipeline.RunAsync(reserved, operations, Persist, () => Task.CompletedTask, CancellationToken.None);
    if (result.Status != expectedStatus || result.CommitSha != expectedSha || result.PrNumber != expectedNumber ||
        result.DocumentSha256 != digest || result != persisted || string.Join(',', log) != expectedOperations)
        throw new Exception($"FAIL {name}: {result.Status}; {string.Join(',', log)}");
    if (expectedNumber != null && result.PrUrl != url) throw new Exception("non-canonical PR URL");
    if (expectedStatus == "blocked" && string.IsNullOrWhiteSpace(result.Error)) throw new Exception("blocked without reason");
    cases++; Console.WriteLine("PASS " + name);
}

await Check("exact ordered publication and durable milestones", null, "pr_created", "access,commit,persist:committed,persist:pushing,push,persist:pushed,persist:creating_pr,pr,persist:pr_created", sha, 42);
await Check("auth failure before any mutation", "access", "blocked", "access,persist:blocked");
await Check("failed commit stops push", "commit", "blocked", "access,commit,persist:blocked");
await Check("invalid commit identity stops push", "malformed_commit", "blocked", "access,commit,persist:blocked");
await Check("failed push retains commit and stops PR", "push", "blocked", "access,commit,persist:committed,persist:pushing,push,persist:blocked", sha);
await Check("mismatching remote SHA stops PR", "wrong_push_sha", "blocked", "access,commit,persist:committed,persist:pushing,push,persist:blocked", sha);
await Check("persistence failure before PR has no remote retry", "persist_pushed", "blocked", "access,commit,persist:committed,persist:pushing,push,persist:pushed,persist:blocked", sha);
await Check("failed PR retains commit without replay", "pr", "blocked", "access,commit,persist:committed,persist:pushing,push,persist:pushed,persist:creating_pr,pr,persist:blocked", sha);
await Check("noncanonical PR URL rejected without replay", "bad_url", "blocked", "access,commit,persist:committed,persist:pushing,push,persist:pushed,persist:creating_pr,pr,persist:blocked", sha);
await Check("unknown PR response blocked; no repeated POST", "pr_exception", "blocked", "access,commit,persist:committed,persist:pushing,push,persist:pushed,persist:creating_pr,pr,persist:blocked", sha);
Console.WriteLine($"PASS {cases} publication pipeline groups; offline fake operations only, no remote write.");
