using System.Globalization;
using System.Text.Json;

namespace VirtualOffice.Api;

public sealed partial class GitHubPullRequestGateway
{
    // Keep all untrusted runner output out of prompts and storage. Only fixed markers
    // from the build step may cross this boundary, never arbitrary log excerpts.
    internal const string WorkspaceSignal = "PASS isolated workspace: network, mounts, environment and SQLite";
    internal const string AllowlistSignal = "PASS engineering publication allowlist contract";
    internal static bool HasBuildSignal(string log, DateTimeOffset start, DateTimeOffset end, string signal=AllowlistSignal)
    {
        if (end < start) return false;
        foreach (var line in log.Split('\n'))
        {
            var space = line.IndexOf(' ');
            if (space < 19 || space > 35 || line[(space+1)..].TrimEnd('\r') != signal) continue;
            if (DateTimeOffset.TryParseExact(line[..space],"yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
                CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,out var time)
                && time >= start && time < end.AddSeconds(1)) return true;
        }
        return false;
    }

    private static long Id(JsonElement data,string name) =>
        TryProperty(data,name,out var v) && v.ValueKind==JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    internal async Task<bool> FailedWorkspaceAsync(string task,int pr,string sha,CancellationToken ct)
    {
        if(!_codeEnabled || !Available || !LowerHex(task,32) || pr<1 || !LowerHex(sha,40)) return false;
        bool Failed(JsonElement data)=>StringEquals(data,"head_sha",sha) && StringEquals(data,"status","completed") &&
            StringEquals(data,"conclusion","failure");
        var checks=await ReadMergeDataAsync(RepoEndpoint+"/commits/"+sha+"/check-runs",ct,"per_page=100");
        if(!TryProperty(checks,"check_runs",out var runs) || runs.ValueKind!=JsonValueKind.Array ||
           !IntEquals(checks,"total_count",runs.GetArrayLength()) ||
           runs.EnumerateArray().Where(r=>StringEquals(r,"name","workspace-verify")).ToArray() is not [var check] ||
           !Failed(check) || !TryProperty(check,"app",out var app) || Id(app,"id")!=15368 ||
           !StringEquals(app,"slug","github-actions") || Id(check,"id")<=0) return false;
        var job=await ReadMergeDataAsync(RepoEndpoint+"/actions/jobs/"+Id(check,"id").ToString(CultureInfo.InvariantCulture),ct);
        if(!Failed(job) || Id(job,"id")!=Id(check,"id") || Id(job,"run_id")<=0 || !StringEquals(job,"name","workspace-verify") ||
           !TryProperty(job,"steps",out var steps) || steps.ValueKind!=JsonValueKind.Array ||
           steps.EnumerateArray().Where(s=>StringEquals(s,"name","Run isolated workspace")).ToArray() is not [var step] ||
           !StringEquals(step,"conclusion","failure")) return false;
        var run=await ReadMergeDataAsync(RepoEndpoint+"/actions/runs/"+Id(job,"run_id").ToString(CultureInfo.InvariantCulture),ct);
        if(!Failed(run) || Id(run,"id")!=Id(job,"run_id") || !StringEquals(run,"event","pull_request") ||
           !StringEquals(run,"path",".github/workflows/office-verify.yml") || !StringEquals(run,"head_branch","vo/task-"+task) ||
           !TryProperty(run,"pull_requests",out var prs) || prs.ValueKind!=JsonValueKind.Array ||
           !prs.EnumerateArray().Any(p=>IntEquals(p,"number",pr))) return false;
        var pull=await ReadMergeDataAsync(PullsEndpoint+"/"+pr.ToString(CultureInfo.InvariantCulture),ct);
        return Validate(pull,"vo/task-"+task,sha)?.Number==pr && Flag(pull,"merged",false) && Flag(pull,"draft",false);
    }

    internal async Task<string?> ReadBuildEvidenceAsync(CodeQaView qa, CancellationToken ct, string signal=AllowlistSignal,
        string? earlier=null,bool native=false)
    {
        if (!_codeEnabled || !Available || !LowerHex(qa.CommitSha,40) || qa.PrNumber<1 || !LowerHex(qa.TaskId,32)) return null;
        bool Passed(JsonElement data) => StringEquals(data,"head_sha",qa.CommitSha) &&
            StringEquals(data,"status","completed") && StringEquals(data,"conclusion","success");
        var checks=await ReadMergeDataAsync(RepoEndpoint+"/commits/"+qa.CommitSha+"/check-runs",ct,"per_page=100");
        if (!TryProperty(checks,"check_runs",out var runs) || runs.ValueKind!=JsonValueKind.Array ||
            !IntEquals(checks,"total_count",runs.GetArrayLength())) return null;
        var workspace=signal.StartsWith("PASS backlog contract ",StringComparison.Ordinal);
        var required=workspace ? "workspace-verify" : RequiredCheck;
        var step=workspace ? "Run isolated workspace" : "Build API and run offline contracts";
        var matches=runs.EnumerateArray().Where(r=>StringEquals(r,"name",required)).ToArray();
        if (matches.Length!=1 || !Passed(matches[0]) || !TryProperty(matches[0],"app",out var app) ||
            Id(app,"id")!=15368 || !StringEquals(app,"slug","github-actions")) return null;
        var jobId=Id(matches[0],"id");
        if (jobId<=0) return null;
        var jobPath=RepoEndpoint+"/actions/jobs/"+jobId.ToString(CultureInfo.InvariantCulture);
        var job=await ReadMergeDataAsync(jobPath,ct);
        var runId=Id(job,"run_id");
        if (runId<=0 || Id(job,"id")!=jobId || !Passed(job) || !StringEquals(job,"name",required) ||
            !TryProperty(job,"steps",out var steps) || steps.ValueKind!=JsonValueKind.Array) return null;
        var build=steps.EnumerateArray().Where(s=>StringEquals(s,"name",step)).ToArray();
        if (build.Length!=1 || !StringEquals(build[0],"conclusion","success") ||
            !TryProperty(build[0],"started_at",out var from) || from.ValueKind!=JsonValueKind.String || !from.TryGetDateTimeOffset(out var start) ||
            !TryProperty(build[0],"completed_at",out var to) || to.ValueKind!=JsonValueKind.String || !to.TryGetDateTimeOffset(out var end)) return null;
        var run=await ReadMergeDataAsync(RepoEndpoint+"/actions/runs/"+runId.ToString(CultureInfo.InvariantCulture),ct);
        if (!Passed(run) || Id(run,"id")!=runId || !StringEquals(run,"event","pull_request") ||
            !StringEquals(run,"path",".github/workflows/office-verify.yml") || !StringEquals(run,"head_branch","vo/task-"+qa.TaskId) ||
            !TryProperty(run,"pull_requests",out var prs) || prs.ValueKind!=JsonValueKind.Array ||
            !prs.EnumerateArray().Any(p=>IntEquals(p,"number",qa.PrNumber))) return null;
        var logs=await InvokeAsync(["api","--hostname","github.com","--method","GET",jobPath+"/logs","--allow-escape-sequences"],ct);
        if (logs.ExitCode!=0 || logs.Truncated || !HasBuildSignal(logs.Output,start,end,signal)) return null;
        if(earlier!=null && (!workspace || earlier==signal || !HasBuildSignal(logs.Output,start,end,earlier))) return null;
        if(workspace && (!HasBuildSignal(logs.Output,start,end,WorkspaceSignal) ||
            !HasBuildSignal(logs.Output,start,end,"PASS verified store integration: rejection, test event and terminal"))) return null;
        if(native && (!workspace || !await NativeProbeAsync(runs,runId,qa.CommitSha,ct))) return null;
        var proof=workspace ? WorkspaceSignal+" · workspace-verify. "+
            "Отдельная сеть и корень, тест не достиг контрольного 127.0.0.1:5187, нет Git-переменных, рабочей БД и домашних каталогов. " +
            "Временная SQLite, DeterministicDemoAdapter. Чтение событий отказа с фиктивным маркером и проверки CI в SQLite, " +
            "сравнение с Rejected и Tested, отсутствие маркера и вывода тестов в этих записях, привязка терминала к SHA. " : "";
        return $"PASS GitHub Actions · office-verify · {qa.CommitSha} · job {jobId} · PR #{qa.PrNumber}. " +
            $"{proof}{step} · success. Строка stdout из лога GitHub за время этого шага: {signal}\n"+
            (earlier is null ? "" : earlier+"\n")+(native ? NativeSignal+"\n" : "")+
            $"https://github.com/{Repository}/actions/runs/{runId}/job/{jobId}";
    }
}
