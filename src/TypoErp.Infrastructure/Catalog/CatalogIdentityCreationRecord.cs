namespace TypoErp.Infrastructure.Catalog;

// AppliedAt confirms only the identity file, never the projection transaction.
public sealed class CatalogIdentityCreationRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string CatalogRoot { get; set; } = "";
    public string RelativePath { get; set; } = "";
    public Guid ProductId { get; set; } = Guid.NewGuid();
    public DateTimeOffset? AppliedAt { get; set; }
}
