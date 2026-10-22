using TypoErp.Application.Catalog.Synchronization;

namespace TypoErp.Web.Catalog;

public sealed class CatalogEmptyTagRecoveryStartup(
    ICatalogEmptyTagRecovery recovery,
    ILogger<CatalogEmptyTagRecoveryStartup> logger
) : IHostedLifecycleService
{
    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        var count = await recovery.RecoverAsync(cancellationToken);
        logger.LogInformation("Восстановлено операций удаления пустых тегов: {Count}", count);
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
