namespace VirtualOffice.Api;

public sealed partial class RuntimeOrchestrator
{
    internal async Task DispatchMergeAsync(IServiceProvider services, CodeQaView q, CancellationToken stop)
    {
        if (!await _dispatch.WaitAsync(0,stop)) return;
        try
        {
            lock (_control) if (_draining || stop.IsCancellationRequested) return;
            var task = _store.GetEngineeringTask(q.TaskId);
            var code = _store.GetEngineeringCode(q.TaskId)!;
            var project = services.GetRequiredService<EngineeringProjectRegistry>().Get(task.ProjectId);
            var github = services.GetRequiredService<GitHubPullRequestGateway>();
            bool Reserve()
            {
                lock (_control) return !_draining && !stop.IsCancellationRequested && _store.ReserveMerge(project,q);
            }
            var result = await github.ReconcileMergeAsync(project,task,code,q,ApprovedHistory(code,q),Reserve,stop);
            var changed = result switch
            {
                { MergeSha: string sha } => _store.ConfirmMerge(project,q,sha),
                { ChangedHead: string head } => _store.ObserveQaHead(q,head),
                { Reason: string reason } => _store.WaitMerge(q,reason),
                _ => false
            };
            if (changed) await NotifyAsync();
        }
        finally { _dispatch.Release(); }
    }

    private static EngineeringPriorReviewEvidence[] ApprovedHistory(EngineeringCodeView code, CodeQaView qa)
    {
        if (code.Review is not { Status:"commented", Decision:"approve", ReviewId:>0, RunId:not null } pr ||
            qa.CommitSha!=pr.CommitSha || qa.PrNumber!=pr.PrNumber ||
            EngineeringPrReviewComment.Build(pr with { Status="verdict_ready" }) is not string body)
            throw new OfficeApiException(409,"Нет актуального одобренного ревью.");
        return [..PriorCodeComments(code),new(pr.ReviewId.Value,pr.CommitSha,pr.RunId,body)];
    }
}
