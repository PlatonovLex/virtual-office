using System.Globalization;
using System.Text.Json;

namespace VirtualOffice.Api;

public sealed record DeliveryProof(string Facts,int? Approvals=null,bool? DismissStale=null);

public sealed partial class GitHubPullRequestGateway
{
    internal const string NativeSignal="PASS native workspace: independent clones, recovery and scoped cleanup";

    internal async Task<DeliveryProof?> PolicyProofAsync(string task,ParentDelivery previous,CancellationToken ct)
    {
        if(!_codeEnabled || !Available || previous is not {Kind:"policy",PriorPr:int number,PriorSha:string sha,ReviewId:long review} ||
            !LowerHex(task,32) || !LowerHex(sha,40) || number<=0 || review<=0) return null;
        var path=PullsEndpoint+"/"+number.ToString(CultureInfo.InvariantCulture);
        var pull=await ReadMergeDataAsync(path,ct);
        if(Validate(pull,"vo/task-"+task,sha)?.Number!=number || !Flag(pull,"merged",false) ||
           !IntEquals(pull,"changed_files",1)) return null;
        var verdict=await ReadMergeDataAsync(path+"/reviews/"+review.ToString(CultureInfo.InvariantCulture),ct);
        if(Id(verdict,"id")!=review || !StringEquals(verdict,"state","COMMENTED") ||
            !StringEquals(verdict,"commit_id",sha)) return null;
        var files=await ReadMergeDataAsync(path+"/files",ct);
        if(files.ValueKind!=JsonValueKind.Array || files.GetArrayLength()!=1 ||
           !StringEquals(files[0],"filename",EngineeringDocumentGateway.DocumentPath)) return null;
        var sets=await ReadMergeDataAsync(RepoEndpoint+"/rulesets",ct,"includes_parents=true","per_page=100");
        var rules=await ReadMergeDataAsync(RepoEndpoint+"/branches/main/protection",ct);
        if(sets.ValueKind!=JsonValueKind.Array || sets.GetArrayLength()!=0 ||
           !TryProperty(rules,"enforce_admins",out var admins) || !Flag(admins,"enabled") ||
           !TryProperty(rules,"allow_force_pushes",out var force) || !Flag(force,"enabled",false) ||
           !TryProperty(rules,"allow_deletions",out var del) || !Flag(del,"enabled",false) ||
           !TryProperty(rules,"required_pull_request_reviews",out var pr) ||
           !TryProperty(pr,"required_approving_review_count",out var count) || count.ValueKind!=JsonValueKind.Number ||
           !count.TryGetInt32(out var approvals) || approvals is <0 or >6 ||
           !TryProperty(pr,"dismiss_stale_reviews",out var stale) || stale.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
           !Flag(pr,"require_last_push_approval",false) || !Flag(pr,"require_code_owner_reviews",false) ||
           TryProperty(pr,"bypass_pull_request_allowances",out var bypass) &&
           (bypass.ValueKind!=JsonValueKind.Object || bypass.EnumerateObject().Any(x=>x.Value.ValueKind!=JsonValueKind.Array ||
               x.Value.GetArrayLength()!=0))) return null;
        // The caller also verifies strict office-verify and the remote main SHA.
        return new($"GitHub.com · {Repository} · main. Branch protection распространяется на администраторов. "+
            "Обязательны PR и актуальный office-verify. Прямой и принудительный push в main и удаление main запрещены. "+
            $"Rulesets по API, включая унаследованные: 0. required_approving_review_count={approvals}, "+
            $"dismiss_stale_reviews={stale.GetRawText()}, require_code_owner_reviews=false, require_last_push_approval=false. "+
            $"Ранее PR #{number} получил COMMENT на {sha}, это не APPROVED. Правила и права не менялись.",
            approvals,stale.GetBoolean());
    }

    // Same Actions run and head as the isolated .NET contracts, separate Windows job.
    private async Task<bool> NativeProbeAsync(JsonElement checks,long runId,string sha,CancellationToken ct)
    {
        if(checks.EnumerateArray().Where(x=>StringEquals(x,"name",RequiredCheck)).ToArray() is not [var check] ||
           !StringEquals(check,"head_sha",sha) || !StringEquals(check,"conclusion","success") ||
           !TryProperty(check,"app",out var app) || Id(app,"id")!=15368 || Id(check,"id")<=0) return false;
        var path=RepoEndpoint+"/actions/jobs/"+Id(check,"id").ToString(CultureInfo.InvariantCulture);
        var job=await ReadMergeDataAsync(path,ct);
        if(Id(job,"run_id")!=runId || Id(job,"id")!=Id(check,"id") || !StringEquals(job,"head_sha",sha) ||
           !StringEquals(job,"name",RequiredCheck) || !StringEquals(job,"conclusion","success") ||
           !TryProperty(job,"steps",out var steps) || steps.ValueKind!=JsonValueKind.Array ||
           steps.EnumerateArray().Where(s=>StringEquals(s,"name","Verify native workspace")).ToArray() is not [var test] ||
           !StringEquals(test,"conclusion","success") ||
           !TryProperty(test,"started_at",out var from) || !from.TryGetDateTimeOffset(out var start) ||
           !TryProperty(test,"completed_at",out var to) || !to.TryGetDateTimeOffset(out var end)) return false;
        var logs=await InvokeAsync(["api","--hostname","github.com","--method","GET",path+"/logs","--allow-escape-sequences"],ct);
        return logs.ExitCode==0 && !logs.Truncated && HasBuildSignal(logs.Output,start,end,NativeSignal);
    }
}
