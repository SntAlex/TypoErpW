using Microsoft.EntityFrameworkCore;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;
using TypoErp.Domain.Catalog.Names;
using TypoErp.Domain.Catalog.Products;

namespace TypoErp.Infrastructure.Catalog;

// Internal database stage for a completed scan under the operation coordinator.
// The caller owns Commit and must roll back/discard the context after any failure.
public static class CatalogProjectionApplier
{
    public static async Task<ValidatedCatalogSnapshot> ApplyAsync(
        CatalogDbContext db,
        CatalogSnapshot snapshot,
        string catalogRoot,
        ProductValidationOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        if (db.Database.CurrentTransaction is null || db.ChangeTracker.HasChanges())
            throw new InvalidOperationException(
                "Применение снимка требует транзакции и контекста без несохранённых изменений."
            );

        var tags = await db.PrimaryTags.AsTracking().ToListAsync(cancellationToken);
        // Storage renames survive rollback. Reconcile from the actual complete scan,
        // including retries with normalization disabled. Never select among aliases
        // in either storage or PostgreSQL, even when an alias currently has no products.
        var physicalTags = snapshot
            .Entries.Where(entry => !entry.Key.Path.Contains('/'))
            .ToLookup(entry => entry.Key.NormalizedPath, StringComparer.Ordinal);
        foreach (
            var group in tags.GroupBy(
                tag => NameNormalizer.Normalize(tag.Name),
                StringComparer.Ordinal
            )
        )
        {
            var observed = physicalTags[group.Key].ToArray();
            if (group.Count() != 1 || observed.Length != 1)
                continue;
            var entry = observed[0];
            var tag = group.Single();
            if (
                entry.Kind != StorageEntryKind.Directory
                || entry.Key.Path != group.Key
                || tag.Name == entry.Key.Path
            )
                continue;
            tag.Name = entry.Key.Path;
            tag.NameKey = group.Key;
        }
        if (db.ChangeTracker.HasChanges())
            await db.SaveChangesAsync(cancellationToken);
        var observedTags = snapshot
            .Products.Select(product => product.PrimaryTag)
            .ToHashSet(StringComparer.Ordinal);
        if (
            tags.Where(tag => observedTags.Contains(tag.Name))
                .GroupBy(tag => tag.Name, StringComparer.Ordinal)
                .Any(group => group.Count() > 1)
        )
            throw new InvalidOperationException(
                "В проекции несколько первичных тегов с одинаковым исходным именем."
            );
        var capacities = tags.GroupBy(tag => tag.Name, StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .ToDictionary(
                group => group.Key,
                group => group.Single().Capacity,
                StringComparer.Ordinal
            );

        async Task<ValidatedCatalogSnapshot> ValidateAsync()
        {
            var reservations = await db
                .SkuReservations.AsNoTracking()
                .Select(item => new CatalogSkuReservation(item.SkuKey, item.ProductId))
                .ToArrayAsync(cancellationToken);
            return CatalogSnapshotValidator.Validate(
                snapshot,
                catalogRoot,
                reservations,
                capacities,
                options,
                cancellationToken
            );
        }

        var initial = await ValidateAsync();
        var references = await CatalogReferencePreparer.PrepareAsync(
            db,
            initial,
            cancellationToken
        );
        var files = await CatalogProductPreparer.PrepareAsync(
            db,
            initial,
            references,
            cancellationToken
        );
        await CatalogFilePreparer.PrepareAsync(db, files, cancellationToken);
        await CatalogAbsencePreparer.PrepareAsync(db, snapshot, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await CatalogSkuReconciler.ReconcileAsync(db, initial, cancellationToken);

        // Old reservations may have disappeared or changed owners. Persist diagnostics
        // only after validating against the reservations produced by this application.
        var final = await ValidateAsync();
        var finalReferences = references
            .Select((reference, index) => reference with { Product = final.Products[index] })
            .ToArray();
        await CatalogProductPreparer.PrepareAsync(db, final, finalReferences, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return final;
    }
}
