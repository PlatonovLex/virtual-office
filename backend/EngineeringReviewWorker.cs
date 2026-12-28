namespace VirtualOffice.Api;

/// <summary>Automatic hand-off is disabled by default and requires a persisted owner opt-in.
/// Read-only discovery never consumes quota. The store reserves a single fenced attempt before a provider call.</summary>
internal sealed class EngineeringReviewWorker(IServiceProvider services, RuntimeOrchestrator runtime,
    OfficeStore store, ILogger<EngineeringReviewWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        var errorReported = false;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                // Do not resolve the optional engineering registry when automatic review is disabled.
                if (!store.EngineeringReviewAutomationEnabled()) continue;
                var gateway = services.GetRequiredService<EngineeringDocumentGateway>();
                if (!gateway.ReviewEnabled) continue;
                await runtime.DispatchEngineeringReviewAsync(services.GetRequiredService<EngineeringProjectRegistry>(), gateway, stoppingToken);
                errorReported = false;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (OfficeApiException) { /* Unclaimed task/employee is busy or stale; never repeat a reserved model run. */ }
            catch (Exception)
            {
                if (!errorReported) logger.LogWarning("Engineering review discovery unavailable; no provider retry or fallback is authorized.");
                errorReported = true;
            }
        }
    }
}
