using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Application.Catalog.Synchronization;

namespace TypoErp.Tests;

// Reservation protocol tests deliberately do not exercise storage or grant readiness.
internal sealed class ReservationOnlySynchronization(ICatalogLeaseReservations reservations)
    : ICatalogSynchronization
{
    public async Task<CatalogLeaseAcquisition> AcquireAsync(
        AccessSession? session,
        CancellationToken cancellationToken = default
    ) => new(await reservations.ReserveAsync(session, cancellationToken));

    public Task<CatalogOperationResult> SynchronizeAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        CancellationToken cancellationToken = default
    ) => throw new NotSupportedException();
}
