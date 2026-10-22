namespace TypoErp.Application.Catalog.Synchronization;

public interface ICatalogEmptyTagRecovery
{
    Task<int> RecoverAsync(CancellationToken cancellationToken = default);
}
