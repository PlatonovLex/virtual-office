using System.Globalization;
using System.Text.Json;

namespace VirtualOffice.Api;

public sealed partial class GitHubPullRequestGateway
{
    // Keep all untrusted runner output out of prompts and storage. Only fixed markers
    // from the build step may cross this boundary, never arbitrary log excerpts.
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

    internal async Task<string?> ReadBuildEvidenceAsync(CodeQaView qa, CancellationToken ct, string signal=AllowlistSignal)
    {
        if (!_codeEnabled || !Available || !LowerHex(qa.CommitSha,40) || qa.PrNumber<1 || !LowerHex(qa.TaskId,32)) return null;
        static long Id(JsonElement data,string name) =>
            TryProperty(data,name,out var v) && v.ValueKind==JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
        bool Passed(JsonElement data) => StringEquals(data,"head_sha",qa.CommitSha) &&
            StringEquals(data,"status","completed") && StringEquals(data,"conclusion","success");
        var checks=await ReadMergeDataAsync(RepoEndpoint+"/commits/"+qa.CommitSha+"/check-runs",ct,"per_page=100");
        if (!TryProperty(checks,"check_runs",out var runs) || runs.ValueKind!=JsonValueKind.Array ||
            !IntEquals(checks,"total_count",runs.GetArrayLength())) return null;
        var matches=runs.EnumerateArray().Where(r=>StringEquals(r,"name",RequiredCheck)).ToArray();
        if (matches.Length!=1 || !Passed(matches[0]) || !TryProperty(matches[0],"app",out var app) ||
            Id(app,"id")!=15368 || !StringEquals(app,"slug","github-actions")) return null;
        var jobId=Id(matches[0],"id");
        if (jobId<=0) return null;
        var jobPath=RepoEndpoint+"/actions/jobs/"+jobId.ToString(CultureInfo.InvariantCulture);
        var job=await ReadMergeDataAsync(jobPath,ct);
        var runId=Id(job,"run_id");
        if (runId<=0 || Id(job,"id")!=jobId || !Passed(job) || !StringEquals(job,"name",RequiredCheck) ||
            !TryProperty(job,"steps",out var steps) || steps.ValueKind!=JsonValueKind.Array) return null;
        var build=steps.EnumerateArray().Where(s=>StringEquals(s,"name","Build API and run offline contracts")).ToArray();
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
        return $"PASS GitHub Actions · office-verify · {qa.CommitSha} · job {jobId} · PR #{qa.PrNumber}. " +
            $"Build API and run offline contracts · success. Строка stdout из лога GitHub за время этого шага: {signal}\n"+
            $"https://github.com/{Repository}/actions/runs/{runId}/job/{jobId}";
    }
}
