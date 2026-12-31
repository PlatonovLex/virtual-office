namespace VirtualOffice.Api;

internal sealed class EngineeringPrReviewWorker(IServiceProvider services, RuntimeOrchestrator runtime,
    OfficeStore store, ILogger<EngineeringPrReviewWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        var errorReported = false;
        var nextQaCheck = DateTimeOffset.MinValue;
        var nextMergeCheck = DateTimeOffset.MinValue;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                if (store.PendingCodeCorrection() is not null)
                    await runtime.DispatchCodeCorrectionAsync(services.GetRequiredService<EngineeringProjectRegistry>(),
                        services.GetRequiredService<EngineeringCodeGateway>(), services.GetRequiredService<GitHubPullRequestGateway>(), stoppingToken);
                if (store.PendingCodeReview() is not null)
                    await runtime.DispatchCodeReviewAsync(services.GetRequiredService<EngineeringProjectRegistry>(),
                        services.GetRequiredService<EngineeringCodeGateway>(), services.GetRequiredService<GitHubPullRequestGateway>(), stoppingToken);
                if (store.PendingCodeQa() is { } qa)
                    await runtime.DispatchCodeQaAsync(services, qa, stoppingToken);
                if (store.PendingAcceptance() is { } acceptance)
                    await runtime.DispatchCodeQaAsync(services, acceptance, stoppingToken, acceptance:true);
                if (DateTimeOffset.UtcNow >= nextMergeCheck)
                {
                    var merges = store.PendingMerges();
                    nextMergeCheck = DateTimeOffset.UtcNow.AddSeconds(merges.Length==0 ? 5 : 60);
                    foreach (var item in merges)
                        await runtime.DispatchMergeAsync(services,item,stoppingToken);
                }
                if (DateTimeOffset.UtcNow >= nextQaCheck)
                {
                    nextQaCheck = DateTimeOffset.UtcNow.AddMinutes(5);
                    foreach (var item in store.QaHeadsToCheck())
                    {
                        var remote = services.GetRequiredService<GitHubPullRequestGateway>();
                        if (await remote.ReadQaHeadAsync(item, stoppingToken) is string head && head != item.CommitSha)
                            await runtime.ObserveQaHeadAsync(item, head);
                    }
                }
                if (!store.EngineeringPrReviewAutomationEnabled()) continue;
                var documents = services.GetRequiredService<EngineeringDocumentGateway>();
                var github = services.GetRequiredService<GitHubPullRequestGateway>();
                if (!documents.PublicationEnabled || !github.Available) continue;
                await runtime.DispatchEngineeringPrReviewAsync(services.GetRequiredService<EngineeringProjectRegistry>(),
                    documents, github, stoppingToken);
                errorReported = false;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (OfficeApiException) { /* Unreserved work may be stale or temporarily busy. */ }
            catch (Exception)
            {
                if (!errorReported) logger.LogWarning("PR review discovery unavailable; no unverified submission authorized.");
                errorReported = true;
            }
        }
    }
}
