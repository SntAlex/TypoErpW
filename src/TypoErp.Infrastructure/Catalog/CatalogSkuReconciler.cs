using Microsoft.EntityFrameworkCore;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;

namespace TypoErp.Infrastructure.Catalog;

// Run after saving the prepared projection/absence cleanup, inside the same transaction.
// Saves reservation changes in two phases, but never commits the caller's transaction.
public static class CatalogSkuReconciler
{
    public static async Task ReconcileAsync(
        CatalogDbContext db,
        ValidatedCatalogSnapshot snapshot,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        if (db.Database.CurrentTransaction is null || db.ChangeTracker.HasChanges())
            throw new InvalidOperationException(
                "Согласование артикулов требует транзакции и сохранённой проекции."
            );
        if (
            snapshot.Source.Entries.Any(entry => entry.Key.Area != StorageArea.Catalog)
            || snapshot.Products.Any(item =>
                item.Source.Directory.Key.Area != StorageArea.Catalog
                || item.Source.Entries.Any(entry => entry.Key.Area != StorageArea.Catalog)
            )
        )
            throw new InvalidOperationException("Снимок содержит записи вне области каталога.");

        if (
            !snapshot.Source.Products.SequenceEqual(snapshot.Products.Select(item => item.Source))
            || snapshot
                .Products.Select(item => item.Source.Directory.Key.Path)
                .Distinct(StringComparer.Ordinal)
                .Count() != snapshot.Products.Count
        )
            throw new InvalidOperationException("Валидация не соответствует полному снимку.");

        var ids = snapshot.Products.ToLookup(item => item.Source.ClaimedProductId);
        var confirmed = snapshot
            .Products.Where(item => item.Source.IdentityState == ProductIdentityState.Valid)
            .ToArray();
        if (
            confirmed.Any(item =>
                item.Source.ClaimedProductId is null
                || item.Source.ClaimedProductId == Guid.Empty
                || ids[item.Source.ClaimedProductId].Count() != 1
            )
        )
            throw new InvalidOperationException("Неоднозначная идентичность товара.");
        var confirmedIds = confirmed.Select(item => item.Source.ClaimedProductId!.Value).ToArray();
        var products = await db
            .Products.AsTracking()
            .Where(product => confirmedIds.Contains(product.Id))
            .ToDictionaryAsync(product => product.Id, cancellationToken);
        var active = new List<ValidatedCatalogProduct>();
        foreach (var item in confirmed)
        {
            if (!products.TryGetValue(item.Source.ClaimedProductId!.Value, out var product))
                throw new InvalidOperationException("Товар снимка отсутствует в проекции.");
            if (product.StorageArea != "Catalog" || product.TrashedAt != null)
                continue;
            if (
                product.RelativePath != item.Source.Directory.Key.Path
                || product.Sku != item.Source.Sku
                || product.SkuKey != item.Validation.SkuKey
            )
                throw new InvalidOperationException("Проекция не соответствует снимку товара.");
            active.Add(item);
        }
        var desired = active.ToDictionary(item => item.Source.ClaimedProductId!.Value);
        var reservations = await db.SkuReservations.AsTracking().ToListAsync(cancellationToken);
        var obsolete = reservations
            .Where(reservation =>
                desired.TryGetValue(reservation.ProductId, out var item)
                && reservation.SkuKey != item.Validation.SkuKey
            )
            .ToArray();
        db.SkuReservations.RemoveRange(obsolete);
        // Delete before insert: both SkuKey and ProductId have unique constraints.
        await db.SaveChangesAsync(cancellationToken);
        var owners = reservations
            .Except(obsolete)
            .ToDictionary(item => item.SkuKey, StringComparer.Ordinal);
        var skuCounts = snapshot.Products.ToLookup(
            item => item.Validation.SkuKey,
            StringComparer.Ordinal
        );
        foreach (var item in active)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = item.Validation.SkuKey;
            if (
                key is null
                || skuCounts[key].Count() != 1
                || owners.ContainsKey(key)
                || item.Validation.Issues.Any(issue =>
                    issue.Code == "FormatMissing"
                    || (
                        issue.Code.StartsWith("Sku", StringComparison.Ordinal)
                        && issue.Code != "SkuConflict"
                    )
                )
            )
                continue;
            var reservation = new SkuReservation
            {
                SkuKey = key,
                ProductId = item.Source.ClaimedProductId!.Value,
            };
            db.SkuReservations.Add(reservation);
            owners.Add(key, reservation);
        }
        await db.SaveChangesAsync(cancellationToken);
    }
}
