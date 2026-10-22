using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;
using TypoErp.Domain.Catalog.Names;
using TypoErp.Domain.Catalog.Products;

namespace TypoErp.Infrastructure.Catalog;

// Internal step after product/file preparation, using a completed scan under the coordinator.
// The caller owns SaveChanges/Commit and discards the context after any failure.
public static class CatalogAbsencePreparer
{
    public static async Task PrepareAsync(
        CatalogDbContext db,
        CatalogSnapshot snapshot,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Очистка проекции требует транзакции каталога.");
        if (
            snapshot.Entries.Any(entry => entry.Key.Area != StorageArea.Catalog)
            || snapshot.Products.Any(product =>
                product.Directory.Key.Area != StorageArea.Catalog
                || product.Entries.Any(entry => entry.Key.Area != StorageArea.Catalog)
            )
        )
            throw new InvalidOperationException("Снимок содержит записи вне области каталога.");

        var observedIds = snapshot
            .Products.Where(product => product.ClaimedProductId is not null)
            .Select(product => product.ClaimedProductId!.Value)
            .ToHashSet();
        // Any physical evidence protects the old owner, including malformed identities,
        // aliases, unexpected files and orphan descendants. It does not confirm validity.
        var paths = snapshot
            .Entries.Select(entry => entry.Key.Path)
            .Concat(snapshot.Products.Select(product => product.Directory.Key.Path))
            .Where(path => path.Split('/').Length >= 2)
            .Select(path => string.Join('/', path.Split('/').Take(2)))
            .ToHashSet(StringComparer.Ordinal);
        var normalizedPaths = paths.Select(NormalizePath).ToHashSet(StringComparer.Ordinal);
        var products = await db
            .Products.AsTracking()
            .Where(product => product.StorageArea == "Catalog" && product.TrashedAt == null)
            .ToListAsync(cancellationToken);
        var absent = new List<CatalogProduct>();
        foreach (var product in products)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (
                db.Entry(product).State == EntityState.Deleted
                || product.StorageArea != "Catalog"
                || product.TrashedAt != null
                || observedIds.Contains(product.Id)
            )
                continue;
            if (!normalizedPaths.Contains(NormalizePath(product.RelativePath)))
            {
                absent.Add(product);
                continue;
            }
            product.IsValid = false;
            var diagnostics =
                JsonNode.Parse(product.DiagnosticsJson) as JsonArray
                ?? throw new InvalidOperationException("Некорректная диагностика товара.");
            if (
                !diagnostics
                    .OfType<JsonObject>()
                    .Any(issue => issue["Code"]?.GetValue<string>() == "IdentityUnconfirmed")
            )
                diagnostics.Add(
                    JsonSerializer.SerializeToNode(
                        new ProductIssue(
                            "IdentityUnconfirmed",
                            "На наблюдаемом пути не подтверждён прежний ProductId.",
                            product.RelativePath
                        )
                    )
                );
            product.DiagnosticsJson = diagnostics.ToJsonString();
        }
        var absentIds = absent.Select(product => product.Id).ToHashSet();
        var reservations = await db
            .SkuReservations.AsTracking()
            .Where(item => absentIds.Contains(item.ProductId))
            .ToListAsync(cancellationToken);
        // Include tracked additions too; FK Restrict must not leave orphan reservations.
        var trackedReservations = db
            .ChangeTracker.Entries<SkuReservation>()
            .Where(entry => absentIds.Contains(entry.Entity.ProductId))
            .Select(entry => entry.Entity)
            .ToArray();
        db.SkuReservations.RemoveRange(reservations.Concat(trackedReservations).Distinct());
        db.Products.RemoveRange(absent); // Files and product/tag links cascade; tag definitions remain.

        var candidates = await db
            .Candidates.AsTracking()
            .Where(candidate => candidate.StorageArea == "Catalog")
            .ToListAsync(cancellationToken);
        db.Candidates.RemoveRange(
            candidates.Where(candidate =>
                candidate.StorageArea == "Catalog" && !paths.Contains(candidate.RelativePath)
            )
        );
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static string NormalizePath(string path) =>
        string.Join('/', path.Split('/').Select(NameNormalizer.Normalize));
}
