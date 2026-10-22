using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;

namespace TypoErp.Application.Catalog.Synchronization;

public sealed record CatalogLeaseAcquisition(
    CatalogLeaseResult Reservation,
    bool IsSynchronized = false,
    string? Error = null
);

public interface ICatalogSynchronization
{
    // Automatic synchronization runs only after a new reservation succeeds.
    // Once reserved, return the cleanup token even on synchronization failure/cancellation.
    Task<CatalogLeaseAcquisition> AcquireAsync(
        AccessSession? session,
        CancellationToken cancellationToken = default
    );

    // Manual synchronization requires Synchronize and the current lease token.
    // Exceptions/cancellation propagate; Completed is returned only after commit
    // and the coordinator's final authorization/lease check.
    Task<CatalogOperationResult> SynchronizeAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        CancellationToken cancellationToken = default
    );
}
