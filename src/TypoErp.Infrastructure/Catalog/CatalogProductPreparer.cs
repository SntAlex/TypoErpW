using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Domain.Catalog.Products;

namespace TypoErp.Infrastructure.Catalog;

// Internal step after reference preparation. The caller saves the complete projection
// in one transaction under the coordinator and discards the context after any failure.
public static class CatalogProductPreparer
{
    public static async Task<IReadOnlyList<CatalogProductFileSource>> PrepareAsync(
        CatalogDbContext db,
        ValidatedCatalogSnapshot snapshot,
        IReadOnlyList<CatalogProductReferences> references,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(references);
        cancellationToken.ThrowIfCancellationRequested();
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Подготовка товаров требует транзакции каталога.");

        var observations = snapshot.Products.ToHashSet();
        var identityCounts = snapshot.Products.ToLookup(item => item.Source.ClaimedProductId);
        var scanIssues = snapshot.Source.Issues.ToLookup(
            issue => string.Join('/', issue.Path.Split('/').Take(2)),
            StringComparer.Ordinal
        );
        // Reject ambiguous input before touching records; never select a physical winner.
        if (
            references.Count != snapshot.Products.Count
            || references.Select(item => item.Product).Distinct().Count() != references.Count
            || references.Any(item => !observations.Contains(item.Product))
            || snapshot
                .Products.Select(item => item.Source.Directory.Key.Path)
                .Distinct(StringComparer.Ordinal)
                .Count() != snapshot.Products.Count
            || snapshot.Products.Any(item =>
                item.Source.IdentityState == ProductIdentityState.Valid
                && (
                    item.Source.ClaimedProductId is null
                    || item.Source.ClaimedProductId == Guid.Empty
                    || identityCounts[item.Source.ClaimedProductId].Count() != 1
                )
            )
        )
            throw new InvalidOperationException("Неоднозначные наблюдения или привязки товаров.");

        if (
            db.ChangeTracker.Entries<CatalogProduct>()
                .Any(entry => entry.State != EntityState.Unchanged)
            || db.ChangeTracker.Entries<ProductCandidate>()
                .Any(entry => entry.State != EntityState.Unchanged)
        )
            throw new InvalidOperationException(
                "Товары или кандидаты уже имеют несохранённые изменения."
            );

        var ids = snapshot
            .Products.Where(item => item.Source.ClaimedProductId != null)
            .Select(item => item.Source.ClaimedProductId!.Value)
            .Distinct()
            .ToArray();
        var products = await db
            .Products.AsTracking()
            .Where(product => ids.Contains(product.Id))
            .ToDictionaryAsync(product => product.Id, cancellationToken);
        var paths = snapshot.Products.Select(item => item.Source.Directory.Key.Path).ToArray();
        var candidates = await db
            .Candidates.AsTracking()
            .Where(item => item.StorageArea == "Catalog" && paths.Contains(item.RelativePath))
            .ToListAsync(cancellationToken);
        if (
            candidates
                .GroupBy(item => item.RelativePath, StringComparer.Ordinal)
                .Any(group => group.Count() > 1)
        )
            throw new InvalidOperationException(
                "В проекции несколько кандидатов с одинаковым исходным путём."
            );
        var byPath = candidates.ToDictionary(item => item.RelativePath, StringComparer.Ordinal);
        var result = new List<CatalogProductFileSource>();
        var invalidated = new HashSet<Guid>();
        foreach (var reference in references)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var observation = reference.Product;
            var source = observation.Source;
            var path = source.Directory.Key.Path;
            var issues = observation.Validation.Issues.ToList();
            issues.AddRange(
                scanIssues[path]
                    .Select(issue => new ProductIssue(issue.Code, issue.Message, issue.Path))
            );
            CatalogProduct? product = null;
            if (source.ClaimedProductId is { } claimed)
                products.TryGetValue(claimed, out product);
            var retained =
                product is not null
                && (product.StorageArea != "Catalog" || product.TrashedAt != null);
            if (retained)
                issues.Add(
                    new(
                        "IdentityOutsideCatalog",
                        "ProductId уже принадлежит товару вне активного каталога.",
                        path
                    )
                );

            if (source.IdentityState != ProductIdentityState.Valid || retained)
            {
                // Keep an existing active record invalid without choosing one of the copies
                // as its new location. Its files/tags/reservation remain untouched.
                if (product is not null && !retained && invalidated.Add(product.Id))
                {
                    product.IsValid = false;
                    product.DiagnosticsJson = JsonSerializer.Serialize(
                        identityCounts[product.Id]
                            .SelectMany(item => item.Validation.Issues)
                            .Append(
                                new ProductIssue(
                                    "IdentityConflict",
                                    "Идентичность товара неоднозначна."
                                )
                            )
                    );
                }
                if (!byPath.TryGetValue(path, out var candidate))
                {
                    candidate = new() { RelativePath = path };
                    byPath.Add(path, candidate);
                    db.Candidates.Add(candidate);
                }
                candidate.ClaimedProductId = source.ClaimedProductId;
                candidate.PrimaryTag = source.PrimaryTag;
                candidate.Sku = source.Sku;
                candidate.SkuKey = observation.Validation.SkuKey;
                candidate.DiagnosticsJson = JsonSerializer.Serialize(issues);
                continue;
            }

            if (product is null)
            {
                product = new() { Id = source.ClaimedProductId!.Value };
                products.Add(product.Id, product);
                db.Products.Add(product);
            }
            product.PrimaryTagId = reference.PrimaryTagId;
            product.CategoryId = reference.CategoryId;
            product.FormatId = reference.FormatId;
            product.Sku = source.Sku;
            product.SkuKey = observation.Validation.SkuKey;
            product.RelativePath = path;
            product.IsValid = issues.Count == 0;
            product.HasCover = observation.Validation.HasCover;
            product.HasVideoCover = observation.Validation.HasVideoCover;
            product.DiagnosticsJson = JsonSerializer.Serialize(issues);
            if (byPath.Remove(path, out var resolved))
                db.Candidates.Remove(resolved);
            result.Add(new(product, observation));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return result.AsReadOnly();
    }
}
