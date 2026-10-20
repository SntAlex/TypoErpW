using TypoErp.Domain.Catalog.Products;

namespace TypoErp.Infrastructure.Catalog;

// Persistence records, not business commands. Application scenarios validate changes.
public sealed class CatalogProduct
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid PrimaryTagId { get; set; }
    public string Sku { get; set; } = "";
    public string? SkuKey { get; set; }
    public Guid? CategoryId { get; set; }
    public Guid? FormatId { get; set; }
    public string StorageArea { get; set; } = "Catalog";
    public string RelativePath { get; set; } = "";
    public DateTimeOffset? TrashedAt { get; set; }
    public bool IsValid { get; set; }
    public bool HasCover { get; set; }
    public bool HasVideoCover { get; set; }
    public string DiagnosticsJson { get; set; } = "[]";
}

// A conflicting/malformed identity is an observation, never a replacement ProductId.
public sealed class ProductCandidate
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? ClaimedProductId { get; set; }
    public string PrimaryTag { get; set; } = "";
    public string Sku { get; set; } = "";
    public string? SkuKey { get; set; }
    public string StorageArea { get; set; } = "Catalog";
    public string RelativePath { get; set; } = "";
    public string DiagnosticsJson { get; set; } = "[]";
}

public sealed class SkuReservation
{
    public string SkuKey { get; set; } = "";
    public Guid ProductId { get; set; }
}

public sealed class PrimaryTagRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string? NameKey { get; set; }
    public int Capacity { get; set; } = 30;
}

public sealed class CategoryRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Key { get; set; } = "";
    public string? DisplayName { get; set; }
    public bool IsActive { get; set; } = true;
}

public sealed class FormatRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CategoryId { get; set; }
    public string Key { get; set; } = "";
    public bool IsActive { get; set; } = true;
}

public sealed class AdditionalTagRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
}

public sealed class ProductTagRecord
{
    public Guid ProductId { get; set; }
    public Guid TagId { get; set; }
}

public enum HashTrustState
{
    Unknown,
    Unconfirmed,
    Verified,
}

public sealed class ProductFileRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProductId { get; set; }
    public string Name { get; set; } = "";
    public string? NameKey { get; set; }
    public ProductFileKind Kind { get; set; }
    public long Size { get; set; }
    public DateTimeOffset? ModifiedAt { get; set; }
    public string? Version { get; set; }
    public string? Sha256 { get; set; }
    public DateTimeOffset? ContentCheckedAt { get; set; }
    public HashTrustState HashTrust { get; set; }
}
