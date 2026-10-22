using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Domain.Catalog.Products;

namespace TypoErp.Application.Catalog.Synchronization;

public sealed record CatalogSynchronizationSettings(
    ProductValidationOptions Validation,
    bool AutoNormalizeNames
);

public interface ICatalogSynchronizationSettings
{
    Task<CatalogSynchronizationSettings?> ReadAsync(
        AccessSession? session,
        CancellationToken cancellationToken = default
    );

    // Edit + current synchronized lease. Settings and projection commit together.
    Task<CatalogOperationResult> SaveAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        CatalogSynchronizationSettings settings,
        CancellationToken cancellationToken = default
    );
}
