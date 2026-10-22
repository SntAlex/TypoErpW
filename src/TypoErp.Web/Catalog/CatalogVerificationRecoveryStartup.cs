using TypoErp.Application.Catalog.Synchronization;

namespace TypoErp.Web.Catalog;

// All StartingAsync callbacks finish before any hosted service's StartAsync,
// including the HTTP server and verification worker, even with concurrent startup.
public sealed class CatalogVerificationRecoveryStartup(
    ICatalogVerificationRecovery recovery,
    ILogger<CatalogVerificationRecoveryStartup> logger
) : IHostedLifecycleService
{
    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        var count = await recovery.RecoverAsync(cancellationToken);
        logger.LogInformation("Восстановлено прерванных проходов SHA-256: {Count}", count);
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
