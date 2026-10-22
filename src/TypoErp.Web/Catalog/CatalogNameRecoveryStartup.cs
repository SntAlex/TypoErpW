using TypoErp.Application.Catalog.Synchronization;

namespace TypoErp.Web.Catalog;

public sealed class CatalogNameRecoveryStartup(
    ICatalogNameRecovery recovery,
    ILogger<CatalogNameRecoveryStartup> logger
) : IHostedLifecycleService
{
    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        var count = await recovery.RecoverAsync(cancellationToken);
        logger.LogInformation("Восстановлено переименований: {Count}", count);
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
