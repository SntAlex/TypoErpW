using Microsoft.EntityFrameworkCore;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;
using TypoErp.Domain.Catalog.Names;

namespace TypoErp.Infrastructure.Catalog;

public sealed record CatalogProductFileSource(
    CatalogProduct Product,
    ValidatedCatalogProduct Snapshot
);

// Internal transaction step. Inputs must come from a completed scan under the coordinator.
// The caller owns SaveChanges/Commit and must discard the context after failure/rollback.
public static class CatalogFilePreparer
{
    public static async Task PrepareAsync(
        CatalogDbContext db,
        IReadOnlyList<CatalogProductFileSource> sources,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(sources);
        cancellationToken.ThrowIfCancellationRequested();
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Подготовка файлов требует транзакции каталога.");

        var ids = new HashSet<Guid>();
        foreach (var source in sources)
        {
            var product = source.Product;
            var observation = source.Snapshot.Source;
            if (
                !ids.Add(product.Id)
                || product.Id == Guid.Empty
                || observation.IdentityState != ProductIdentityState.Valid
                || observation.ClaimedProductId != product.Id
                || product.StorageArea != "Catalog"
                || product.TrashedAt is not null
                || product.RelativePath != observation.Directory.Key.Path
                || db.Entry(product).State is EntityState.Detached or EntityState.Deleted
            )
                throw new InvalidOperationException(
                    "Неоднозначная привязка файлов к товару каталога."
                );
        }

        var existing = await db
            .ProductFiles.AsTracking()
            .Where(file => ids.Contains(file.ProductId))
            .ToListAsync(cancellationToken);
        if (
            existing.Any(file => db.Entry(file).State != EntityState.Unchanged)
            || db.ChangeTracker.Entries<ProductFileRecord>()
                .Any(entry =>
                    ids.Contains(entry.Entity.ProductId) && entry.State != EntityState.Unchanged
                )
        )
            throw new InvalidOperationException(
                "Файлы выбранных товаров уже имеют несохранённые изменения."
            );

        // Exact original names are deliberate: normalized aliases are distinct observations.
        var byProduct = existing.ToLookup(file => file.ProductId);
        if (
            byProduct.Any(group =>
                group.Select(file => file.Name).Distinct(StringComparer.Ordinal).Count()
                != group.Count()
            )
        )
            throw new InvalidOperationException(
                "В проекции несколько файлов с одинаковым исходным именем."
            );

        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var files = byProduct[source.Product.Id]
                .ToDictionary(file => file.Name, StringComparer.Ordinal);
            var kinds = source.Snapshot.Validation.Files.ToDictionary(
                file => file.Name,
                file => file.Kind,
                StringComparer.Ordinal
            );
            foreach (
                var entry in source.Snapshot.Source.Entries.Where(entry =>
                    entry.Kind == StorageEntryKind.File
                )
            )
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = entry.Key.Path[(entry.Key.Path.LastIndexOf('/') + 1)..];
                if (!files.Remove(name, out var file))
                {
                    file = new() { ProductId = source.Product.Id, Name = name };
                    db.ProductFiles.Add(file);
                }
                if (
                    file.Size != entry.Length
                    || !CatalogFileMetadata.SameModifiedAt(file.ModifiedAt, entry.LastModifiedUtc)
                    || file.Version is not null
                )
                    file.HashTrust = file.Sha256 is null
                        ? HashTrustState.Unknown
                        : HashTrustState.Unconfirmed;
                file.NameKey = PortableNameRules
                    .ValidateComponent(name, new())
                    .Any(issue => issue.Code == "InvalidUnicode")
                    ? null
                    : NameNormalizer.Normalize(name);
                file.Kind = kinds[name];
                file.Size = entry.Length;
                file.ModifiedAt = entry.LastModifiedUtc;
                // The current IStorage contract has no version token.
                file.Version = null;
            }
            db.ProductFiles.RemoveRange(files.Values);
        }
        cancellationToken.ThrowIfCancellationRequested();
    }
}
