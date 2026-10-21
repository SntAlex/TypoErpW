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
}

public sealed record CatalogLeaseResult(
    CatalogLeaseResultCode Code,
    CatalogLeaseToken? Token = null,
    CatalogLeaseState? State = null
)
{
    public bool Succeeded =>
        Code
            is CatalogLeaseResultCode.Reserved
                or CatalogLeaseResultCode.Renewed
                or CatalogLeaseResultCode.Released;

    public string Message =>
        Code switch
        {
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
// Activation after synchronization and safe coordination of writers belong to T007/T008.
public interface ICatalogLeaseReservations
{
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
}
