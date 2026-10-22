namespace TypoErp.Infrastructure.Catalog;

// CompletedAt confirms this attempt; ReconciledAt only confirms a later full projection.
public sealed class CatalogSynchronizationRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string CatalogRoot { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public string ValidationJson { get; set; } = "{}";
    public bool AutoNormalizeNames { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? ReconciledAt { get; set; }
}
