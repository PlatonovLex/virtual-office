namespace VirtualOffice.Api;

internal sealed class ManagedHostShutdown(string requestFile, RuntimeOrchestrator runtime,
    IHostApplicationLifetime lifetime, ILogger<ManagedHostShutdown> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (!File.Exists(requestFile) || !runtime.TryBeginManagedShutdown()) continue;
            logger.LogInformation("Managed restart requested; idle dispatcher drained.");
            lifetime.StopApplication();
            return;
        }
    }
}
