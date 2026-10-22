using TypoErp.Application.Storage;

namespace TypoErp.Application.Catalog.Synchronization;

public interface ICatalogNameRecovery
{
    Task<int> RecoverAsync(CancellationToken cancellationToken = default);
    Task RenameAsync(StorageEntry source, CancellationToken cancellationToken = default);
}
