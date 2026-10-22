namespace TypoErp.Infrastructure.Catalog;

// Completion confirms the storage step, never the projection.
public sealed class CatalogNameChangeRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string CatalogRoot { get; set; } = "";
    public string RelativePath { get; set; } = "";
    public bool IsDirectory { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}
