using System.Globalization;
using System.Text.Json;

namespace VirtualOffice.Api;

internal sealed record MergeObservation(string? MergeSha = null, string? Reason = null, string? ChangedHead = null);

public sealed partial class GitHubPullRequestGateway
{
    private const string RequiredCheck = "office-verify";
    internal const string UnconfirmedMerge = "Запрос слияния зарезервирован. Ожидается подтверждение GitHub. Повторная отправка отключена.";
    internal const string WaitingForChecks = "Стив проверяет CI. Нужен успешный office-verify на текущей ревизии.";
    internal const string WaitingForProtection = "Для слияния нужны защита main и обязательный office-verify на актуальной базе.";

    private async Task<JsonElement> ReadMergeDataAsync(string endpoint, CancellationToken ct, params string[] fields)
    {
        var result = await InvokeAsync(["api","--hostname","github.com","--method","GET",endpoint,
            ..fields.SelectMany(field=>new[]{"--raw-field",field})],ct);
        if (result.ExitCode!=0 || result.Truncated) return default;
        using var json = Parse(result.Output);
        return json.RootElement.Clone();
    }

    private static bool Flag(JsonElement obj, string name, bool expected=true) =>
        TryProperty(obj,name,out var value) && value.ValueKind==(expected ? JsonValueKind.True : JsonValueKind.False);

    // Require evidence on the exact reviewed revision. Missing, truncated and partial pages fail closed.
    internal async Task<bool> PassedOfficeChecksAsync(string sha, CancellationToken ct)
    {
        if (!_codeEnabled || !Available || !LowerHex(sha,40)) return false;
        var endpoint = RepoEndpoint + "/commits/" + sha;
        var checks = await ReadMergeDataAsync(endpoint+"/check-runs",ct,"per_page=100");
        if (!TryProperty(checks,"check_runs",out var runs) || runs.ValueKind!=JsonValueKind.Array ||
            !IntEquals(checks,"total_count",runs.GetArrayLength()) || runs.GetArrayLength()==0) return false;
        var found = 0;
        foreach (var run in runs.EnumerateArray())
        {
            if (!StringEquals(run,"head_sha",sha) || !StringEquals(run,"status","completed") ||
                !StringEquals(run,"conclusion","success")) return false;
            if (!StringEquals(run,"name",RequiredCheck)) continue;
            if (!TryProperty(run,"app",out var app) || !StringEquals(app,"slug","github-actions")) return false;
            found++;
        }
        if (found!=1) return false;
        var statuses = await ReadMergeDataAsync(endpoint+"/status",ct);
        return StringEquals(statuses,"sha",sha) && (IntEquals(statuses,"total_count",0) || StringEquals(statuses,"state","success"));
    }

    internal async Task<bool> MainReadyAsync(string? head,CancellationToken ct)
    {
        if(!Available || head is null || !LowerHex(head,40)) return false;
        try
        {
            var remote=await ReadMergeDataAsync(RepoEndpoint+"/git/ref/heads/main",ct);
            return StringEquals(remote,"ref","refs/heads/main") && TryProperty(remote,"object",out var obj) &&
                StringEquals(obj,"type","commit") && StringEquals(obj,"sha",head) && await StrictMainAsync(ct);
        }
        catch(Exception) when(!ct.IsCancellationRequested) { return false; }
    }

    private async Task<bool> StrictMainAsync(CancellationToken ct)
    {
        var rules = await ReadMergeDataAsync(RepoEndpoint+"/branches/main/protection",ct);
        return TryProperty(rules,"enforce_admins",out var admins) && Flag(admins,"enabled") &&
            TryProperty(rules,"required_status_checks",out var checks) && Flag(checks,"strict") &&
            TryProperty(checks,"contexts",out var names) && names.ValueKind==JsonValueKind.Array &&
            names.EnumerateArray().Any(x=>x.ValueKind==JsonValueKind.String && x.GetString()==RequiredCheck);
    }

    private static bool ExpectedPull(JsonElement pull, EngineeringTaskView task, CodeQaView q, bool merged) =>
        Validate(pull,task.Branch!,q.CommitSha,merged)?.Number==q.PrNumber && Flag(pull,"draft",false) &&
        Flag(pull,"merged",merged) && TryProperty(pull,"base",out var target) && StringEquals(target,"sha",task.BaseCommit!);

    // The merge_commit_sha field alone may be a synthetic test commit of an open PR.
    private static string? ConfirmedMerge(JsonElement pull, EngineeringTaskView task, CodeQaView q) =>
        ExpectedPull(pull,task,q,true) && TryProperty(pull,"merged_at",out var time) && time.ValueKind==JsonValueKind.String &&
        time.TryGetDateTimeOffset(out _) && TryProperty(pull,"merge_commit_sha",out var commit) &&
        commit.ValueKind==JsonValueKind.String && commit.GetString() is string sha && LowerHex(sha,40) &&
        sha!=task.BaseCommit ? sha : null;

    internal async Task<MergeObservation> ReconcileMergeAsync(EngineeringProject project, EngineeringTaskView task,
        EngineeringCodeView code, CodeQaView q, EngineeringPriorReviewEvidence[] history, Func<bool> reserve, CancellationToken stop)
    {
        if (!_codeEnabled || !Available || !CodeReviewIdentity(project,task,code,true) ||
            q is not { Status:"passed", ChangedHead:null, Merge: not null, Acceptance:
                [{Stage:1,Employee:"steve",Status:"approve"},{Stage:2,Employee:"kitty",Status:"approve"},{Stage:3,Employee:"sam",Status:"ready"}] } ||
            q.TaskId!=task.TaskId || q.PrNumber!=code.Publication!.PullRequestNumber || q.CommitSha!=code.Publication.CommitSha ||
            code.Review is not { Status:"commented",Decision:"approve" } review || review.CommitSha!=q.CommitSha ||
            review.PrNumber!=q.PrNumber || review.TaskId!=q.TaskId)
            return new(Reason:"Нет подтверждённой цепочки приёмки этой ревизии.");
        var path = PullsEndpoint+"/"+q.PrNumber.ToString(CultureInfo.InvariantCulture);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(100));
        var ct = timeout.Token;
        var submitted = q.Merge.Status=="submitted";
        try
        {
            var pull = await ReadMergeDataAsync(path,ct);
            if (ConfirmedMerge(pull,task,q) is string merged) return new(MergeSha:merged);
            if (TryProperty(pull,"head",out var head) && TryProperty(head,"sha",out var revision) &&
                revision.ValueKind==JsonValueKind.String && revision.GetString() is string actual &&
                LowerHex(actual,40) && actual!=q.CommitSha && Validate(pull,task.Branch!,actual)?.Number==q.PrNumber)
                return new(ChangedHead:actual);
            if (submitted) return new(Reason:UnconfirmedMerge);
            if (q.Merge.Status!="pending") return new(Reason:"Офис сверяет ранее принятую ревизию с GitHub без отправки запроса.");
            if (!ExpectedPull(pull,task,q,false)) return new(Reason:"Стиву нужно проверить состояние PR, ветку и базовый коммит.");
            if (!await PassedOfficeChecksAsync(q.CommitSha,ct)) return new(Reason:WaitingForChecks);
            if (!await StrictMainAsync(ct)) return new(Reason:WaitingForProtection);
            var snapshot = await ReadQaSnapshotAsync(project,task,code,history,ct);
            if (!snapshot.Success || snapshot.Content is null)
                return new(Reason:"GitHub не подтвердил файлы, историю коммитов или ревью.");
            pull = await ReadMergeDataAsync(path,ct);
            if (!ExpectedPull(pull,task,q,false) || !Flag(pull,"mergeable") || !StringEquals(pull,"mergeable_state","clean"))
                return new(Reason:"GitHub пока не подтвердил возможность слияния. Стив проверит ограничения.");
            ct.ThrowIfCancellationRequested();
            if (!reserve()) return new(Reason:"Состояние приёмки изменилось.");
            submitted = true;
            // No admin bypass, branch deletion, arbitrary method, message or model-supplied arguments.
            _ = await InvokeAsync(["api","--hostname","github.com","--method","PUT",path+"/merge",
                "--raw-field","sha="+q.CommitSha,"--raw-field","merge_method=merge"],ct);
            var after = await ReadMergeDataAsync(path,ct);
            return ConfirmedMerge(after,task,q) is string sha ? new(MergeSha:sha) : new(Reason:UnconfirmedMerge);
        }
        catch (Exception e) when (SafeFailure(e) || e is OperationCanceledException)
        {
            return new(Reason:submitted ? UnconfirmedMerge : "GitHub не подтвердил состояние PR. Сверка продолжится позже.");
        }
    }
}
