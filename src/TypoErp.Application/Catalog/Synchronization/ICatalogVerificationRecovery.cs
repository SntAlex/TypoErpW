namespace TypoErp.Application.Catalog.Synchronization;

public interface ICatalogVerificationRecovery
{
    // Startup only, before any catalog writer starts. Does not resume a user's command.
    Task<int> RecoverAsync(CancellationToken cancellationToken = default);
}
