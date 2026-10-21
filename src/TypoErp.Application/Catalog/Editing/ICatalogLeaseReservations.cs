using TypoErp.Application.Access;

namespace TypoErp.Application.Catalog.Editing;

public sealed record CatalogLeaseToken(Guid EmployeeId, Guid ReservationId, long Generation);

public sealed record CatalogLeaseState(
    Guid? EmployeeId,
    long Generation,
    DateTimeOffset? AcquiredAt,
    DateTimeOffset? HeartbeatAt,
    DateTimeOffset? ExpiresAt
);

public enum CatalogLeaseResultCode
{
    Reserved,
    Renewed,
    Released,
    Denied,
    Busy,
    LeaseLost,
    StateRead,
}

public sealed record CatalogLeaseResult(
    CatalogLeaseResultCode Code,
    CatalogLeaseToken? Token = null,
    CatalogLeaseState? State = null
)
{
    public bool Succeeded =>
        Code
            is CatalogLeaseResultCode.StateRead
                or CatalogLeaseResultCode.Reserved
                or CatalogLeaseResultCode.Renewed
                or CatalogLeaseResultCode.Released;

    public string Message =>
        Code switch
        {
            CatalogLeaseResultCode.StateRead => "Состояние аренды обновлено.",
            CatalogLeaseResultCode.Reserved =>
                "Аренда зарезервирована. Редактирование требует успешной синхронизации.",
            CatalogLeaseResultCode.Renewed => "Резервирование аренды продлено.",
            CatalogLeaseResultCode.Released => "Резервирование аренды освобождено.",
            CatalogLeaseResultCode.Denied => "Нет доступа к этой операции с арендой каталога.",
            CatalogLeaseResultCode.Busy => "Аренда каталога уже занята.",
            _ => "Резервирование аренды утрачено. Получите его заново.",
        };
}

// Server-side reservation only. A token is not permission to write files or catalog metadata.
// All operations share the server coordinator. Synchronization is supplied by T008.
public interface ICatalogLeaseReservations
{
    // Snapshot only: never grants ownership or readiness to write.
    Task<CatalogLeaseResult> GetStateAsync(
        AccessSession? session,
        CancellationToken cancellationToken = default
    );

    Task<CatalogLeaseResult> ReserveAsync(
        AccessSession? session,
        CancellationToken cancellationToken = default
    );

    Task<CatalogLeaseResult> RenewAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        CancellationToken cancellationToken = default
    );

    Task<CatalogLeaseResult> ReleaseAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        CancellationToken cancellationToken = default
    );

    // Cancels the matching server operation and waits for completion before releasing.
    Task<CatalogLeaseResult> ForceReleaseAsync(
        AccessSession? session,
        long expectedGeneration,
        CancellationToken cancellationToken = default
    );
}
