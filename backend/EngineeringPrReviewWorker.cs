namespace VirtualOffice.Api;

internal sealed class EngineeringPrReviewWorker(IServiceProvider services, RuntimeOrchestrator runtime,
    OfficeStore store, ILogger<EngineeringPrReviewWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        var errorReported = false;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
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
