using Microsoft.EntityFrameworkCore;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Domain.Catalog.Names;

namespace TypoErp.Infrastructure.Catalog;

public sealed record CatalogProductReferences(
    ValidatedCatalogProduct Product,
    Guid PrimaryTagId,
    Guid? CategoryId,
    Guid? FormatId
);

// A transaction step, not a user operation. The caller applies products and saves/commits
// the complete projection in the same context, under the catalog operation coordinator.
public static class CatalogReferencePreparer
{
    public static async Task<IReadOnlyList<CatalogProductReferences>> PrepareAsync(
        CatalogDbContext db,
        ValidatedCatalogSnapshot snapshot,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException(
                "Подготовка справочников требует транзакции каталога."
            );

        if (db.ChangeTracker.HasChanges())
            throw new InvalidOperationException(
                "Подготовка справочников должна предшествовать изменениям проекции."
            );

        var primaryTags = await db.PrimaryTags.AsTracking().ToListAsync(cancellationToken);
        var categories = await db.Categories.AsTracking().ToListAsync(cancellationToken);
        var formats = await db.Formats.AsTracking().ToListAsync(cancellationToken);
        // This snapshot only replaces active Catalog. Trash and other areas are not scanned.
        var retained = await db
            .Products.Where(product =>
                product.StorageArea != "Catalog" || product.TrashedAt != null
            )
            .Select(product => new { product.CategoryId, product.FormatId })
            .ToListAsync(cancellationToken);

        // Duplicate exact names cannot be safely resolved by selecting the first ID.
        var tagsByName = primaryTags.ToLookup(tag => tag.Name, StringComparer.Ordinal);
        foreach (
            var name in snapshot
                .Products.Select(product => product.Source.PrimaryTag)
                .Distinct(StringComparer.Ordinal)
        )
            if (tagsByName[name].Count() > 1)
                throw new InvalidOperationException(
                    "В проекции несколько первичных тегов с одинаковым исходным именем."
                );

        var tagMap = primaryTags
            .GroupBy(tag => tag.Name, StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
        var categoryMap = categories.ToDictionary(category => category.Key, StringComparer.Ordinal);
        var formatMap = formats.ToDictionary(format => (format.CategoryId, format.Key));
        var activeCategories = retained
            .Where(product => product.CategoryId != null)
            .Select(product => product.CategoryId!.Value)
            .ToHashSet();
        var activeFormats = retained
            .Where(product => product.FormatId != null)
            .Select(product => product.FormatId!.Value)
            .ToHashSet();
        // Keep a format's category active even for pre-existing inconsistent product links.
        activeCategories.UnionWith(
            formats
                .Where(format => activeFormats.Contains(format.Id))
                .Select(format => format.CategoryId)
        );
        var result = new List<CatalogProductReferences>();
        foreach (var product in snapshot.Products)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tagName = product.Source.PrimaryTag;
            if (!tagMap.TryGetValue(tagName, out var primaryTag))
            {
                primaryTag = new() { Name = tagName, NameKey = NameNormalizer.Normalize(tagName) };
                tagMap.Add(tagName, primaryTag);
                db.PrimaryTags.Add(primaryTag);
            }

            CategoryRecord? category = null;
            FormatRecord? format = null;
            if (product.Validation.CategoryKey is { } categoryKey)
            {
                if (!categoryMap.TryGetValue(categoryKey, out category))
                {
                    category = new() { Key = categoryKey };
                    categoryMap.Add(categoryKey, category);
                    db.Categories.Add(category);
                }
                activeCategories.Add(category.Id);
                if (product.Validation.FormatKey is { } formatKey)
                {
                    var key = (category.Id, formatKey);
                    if (!formatMap.TryGetValue(key, out format))
                    {
                        format = new() { CategoryId = category.Id, Key = formatKey };
                        formatMap.Add(key, format);
                        db.Formats.Add(format);
                    }
                    activeFormats.Add(format.Id);
                }
            }
            result.Add(new(product, primaryTag.Id, category?.Id, format?.Id));
        }
        foreach (var category in categoryMap.Values)
            category.IsActive = activeCategories.Contains(category.Id);
        foreach (var format in formatMap.Values)
            format.IsActive = activeFormats.Contains(format.Id);
        cancellationToken.ThrowIfCancellationRequested();
        return result.AsReadOnly();
    }
}
