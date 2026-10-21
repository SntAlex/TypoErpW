namespace TypoErp.Infrastructure.Access;

public sealed class CatalogLeaseOptions
{
    public int LeaseTimeoutSeconds { get; set; } = 300;
    public int HeartbeatIntervalSeconds { get; set; } = 30;

    public bool IsValid() =>
        HeartbeatIntervalSeconds > 0 && LeaseTimeoutSeconds > HeartbeatIntervalSeconds;
}
