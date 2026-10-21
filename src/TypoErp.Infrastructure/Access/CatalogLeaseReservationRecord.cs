namespace TypoErp.Infrastructure.Access;

// Singleton row: keep the generation even when no reservation is held.
public sealed class CatalogLeaseReservationRecord
{
    public int Id { get; set; } = 1;
    public long Generation { get; set; }
    public Guid? EmployeeId { get; set; }
    public Guid? ReservationId { get; set; }
    public DateTimeOffset? AcquiredAt { get; set; }
    public DateTimeOffset? HeartbeatAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
}
