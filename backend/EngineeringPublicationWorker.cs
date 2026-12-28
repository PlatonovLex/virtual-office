namespace VirtualOffice.Api;

/// <summary>Only owner-authorized, applied document work is eligible. Durable reservation precedes each mutation.
/// No automatic retries of remote writes; the provider cannot issue publication commands.</summary>
internal sealed class EngineeringPublicationWorker(IServiceProvider services, RuntimeOrchestrator runtime,
    OfficeStore store, ILogger<EngineeringPublicationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        var errorReported = false;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                if (!store.EngineeringPublicationAutomationEnabled()) continue;
                var documents = services.GetRequiredService<EngineeringDocumentGateway>();
                if (!documents.PublicationEnabled) continue;
                var github = services.GetRequiredService<GitHubPullRequestGateway>();
                if (!github.Available) continue;
                await runtime.DispatchEngineeringPublicationAsync(services.GetRequiredService<EngineeringProjectRegistry>(),
                    documents, github, stoppingToken);
                errorReported = false;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (OfficeApiException) { /* Eligibility changed before reservation; no mutation or automatic retry of a claimed row. */ }
            catch (Exception)
            {
                if (!errorReported) logger.LogWarning("Engineering publication discovery unavailable; no unverified mutation authorized.");
                errorReported = true;
            }
        }
    }
}
