using TypoErp.Application.Storage;
using TypoErp.Domain.Catalog.Names;
using TypoErp.Domain.Catalog.Products;

namespace TypoErp.Application.Catalog.Synchronization;

public sealed record CatalogSkuReservation(string Sku, Guid ProductId);

public sealed record ValidatedCatalogProduct(
    ScannedProduct Source,
    ProductValidationResult Validation
);

public sealed record ValidatedCatalogSnapshot(
    CatalogSnapshot Source,
    IReadOnlyList<ValidatedCatalogProduct> Products
);

// Internal preparation only: no reservation is granted and no projection is published.
public static class CatalogSnapshotValidator
{
    public static ValidatedCatalogSnapshot Validate(
        CatalogSnapshot snapshot,
        string catalogRoot,
        IReadOnlyList<CatalogSkuReservation> reservations,
        IReadOnlyDictionary<string, int>? capacities = null,
        ProductValidationOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogRoot);
        ArgumentNullException.ThrowIfNull(reservations);
        options ??= new();
        options.NameLimits.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        var counts = snapshot.Products.ToLookup(
            product => product.PrimaryTag,
            StringComparer.Ordinal
        );
        var skuCounts = snapshot.Products.ToLookup(
            product => NameNormalizer.Normalize(product.Sku),
            StringComparer.Ordinal
        );
        var reserved = reservations.ToLookup(
            item => NameNormalizer.Normalize(item.Sku),
            StringComparer.Ordinal
        );
        var conflictingTags = new HashSet<string>(StringComparer.Ordinal);
        var conflictingProducts = new HashSet<string>(StringComparer.Ordinal);
        foreach (
            var group in snapshot.Entries.GroupBy(
                entry => entry.Key.NormalizedPath,
                StringComparer.Ordinal
            )
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (group.Count() < 2)
                continue;
            foreach (var entry in group)
            {
                var parts = entry.Key.Path.Split('/');
                if (parts.Length == 1)
                    conflictingTags.Add(parts[0]);
                else
                    conflictingProducts.Add(string.Join('/', parts.Take(2)));
            }
        }

        var products = new List<ValidatedCatalogProduct>();
        foreach (var product in snapshot.Products)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var skuKey = NameNormalizer.Normalize(product.Sku);
            var capacity =
                capacities is not null && capacities.TryGetValue(product.PrimaryTag, out var value)
                    ? value
                    : 30;
            var input = new ProductValidationInput(
                product.Sku,
                product.PrimaryTag,
                counts[product.PrimaryTag].Count(),
                product
                    .Entries.Select(entry => new ProductEntry(
                        Name(entry.Key.Path),
                        entry.Kind == StorageEntryKind.Directory
                    ))
                    .ToArray()
            )
            {
                PrimaryTagCapacity = capacity,
                HasSkuConflict =
                    skuCounts[skuKey].Count() > 1
                    || reserved[skuKey].Any(item => item.ProductId != product.ClaimedProductId),
                HasIdentityConflict = product.IdentityState != ProductIdentityState.Valid,
                HasStructuralConflict =
                    conflictingTags.Contains(product.PrimaryTag)
                    || conflictingProducts.Contains(product.Directory.Key.Path),
            };
            var validation = ProductRules.Validate(input, options);
            var issues = validation.Issues.ToList();
            foreach (var entry in product.Entries.Prepend(product.Directory))
            {
                var path = catalogRoot.TrimEnd('/', '\\') + "/" + entry.Key.Path;
                foreach (
                    var issue in PortableNameRules.ValidateFullPathLength(path, options.NameLimits)
                )
                    issues.Add(new(issue.Code, issue.Message, entry.Key.Path));
            }
            products.Add(new(product, validation with { Issues = issues.AsReadOnly() }));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(snapshot, products.AsReadOnly());
    }

    private static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];
}
