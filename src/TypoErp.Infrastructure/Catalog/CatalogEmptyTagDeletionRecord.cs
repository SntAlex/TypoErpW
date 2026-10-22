namespace TypoErp.Infrastructure.Catalog;

// Completion concerns the conditional storage operation, never the projection.
public sealed class CatalogEmptyTagDeletionRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string CatalogRoot { get; set; } = "";
    public string RelativePath { get; set; } = "";
    public DateTimeOffset? CompletedAt { get; set; }
    public bool? Deleted { get; set; }
}
