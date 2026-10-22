using TypoErp.Application.Storage;

namespace TypoErp.Application.Catalog.Synchronization;

// Internal synchronization step, under the catalog operation gate.
public interface ICatalogIdentityCreation
{
    Task CreateAsync(StorageKey key, CancellationToken cancellationToken = default);
}

// Startup only, before any writers. Errors must prevent host startup.
public interface ICatalogIdentityRecovery
{
    Task<int> RecoverAsync(CancellationToken cancellationToken = default);
}
