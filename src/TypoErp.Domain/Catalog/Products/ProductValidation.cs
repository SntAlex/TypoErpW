using TypoErp.Domain.Catalog.Names;

namespace TypoErp.Domain.Catalog.Products;

public enum ProductFileKind
{
    Assembly,
    Cover,
    VideoCover,
    Identity,
    Ignored,
    Invalid,
}

public sealed record ProductEntry(string Name, bool IsDirectory = false);

// Counts include invalid active products; products in trash are excluded by the caller.
public sealed record ProductValidationInput(
    string Sku,
    string? PrimaryTag,
    int ActiveProductCount,
    IReadOnlyList<ProductEntry> Entries
)
{
    public int PrimaryTagCapacity { get; init; } = 30;
    public bool HasSkuConflict { get; init; }
    public bool HasIdentityConflict { get; init; }
    public bool HasStructuralConflict { get; init; }
}

public sealed record ProductValidationOptions
{
    public NameLimits NameLimits { get; init; } = new();
    public IReadOnlyList<string> ImageExtensions { get; init; } =
    ["jpg", "jpeg", "png", "tif", "tiff", "webp", "bmp", "gif"];
    public IReadOnlyList<string> VideoExtensions { get; init; } =
    ["mp4", "mov", "mkv", "webm", "avi", "m4v"];
    public IReadOnlyList<string> IgnoredFileNames { get; init; } =
    ["Thumbs.db", "desktop.ini", ".DS_Store"];
    public bool IgnoreAppleDouble { get; init; } = true;
}

public sealed record ProductIssue(string Code, string Message, string? EntryName = null);

public sealed record ClassifiedProductFile(string Name, string? Prefix, ProductFileKind Kind);

public sealed record ProductValidationResult(
    string? SkuKey,
    string? PrimaryTagKey,
    string? FormatKey,
    string? CategoryKey,
    IReadOnlyList<ClassifiedProductFile> Files,
    IReadOnlyList<ProductIssue> Issues
)
{
    public bool IsValid => Issues.Count == 0;
    public bool HasCover => Files.Any(file => file.Kind == ProductFileKind.Cover);
    public bool HasVideoCover => Files.Any(file => file.Kind == ProductFileKind.VideoCover);
}
