using System.Text.Json;
using TypoErp.Application.Storage;

namespace TypoErp.Application.Catalog.Synchronization;

// Internal synchronization step. The caller must hold the catalog operation gate.
// This snapshot alone does not establish a synchronized database or write readiness.
public sealed class CatalogIdentityInitializer(
    IStorage storage,
    ICatalogIdentityCreation? creation = null
)
{
    public async Task<CatalogSnapshot> InitializeAsync(
        CancellationToken cancellationToken = default
    )
    {
        var scanner = new CatalogScanner(storage);
        var snapshot = await scanner.ScanAsync(cancellationToken);
        var changed = false;
        foreach (var product in snapshot.Products)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (product.IdentityState != ProductIdentityState.Missing)
                continue;

            var key = new StorageKey(
                StorageArea.Catalog,
                product.Directory.Key.Path + "/.typoerp.json"
            );
            if (creation is not null)
            {
                await creation.CreateAsync(key, cancellationToken);
                changed = true;
                continue;
            }

            var bytes = JsonSerializer.SerializeToUtf8Bytes(
                new { schemaVersion = 1, productId = Guid.NewGuid() }
            );
            using var source = new MemoryStream(bytes, writable: false);
            // Create-only also guards a normalized-name collision after the scan.
            // Any failure propagates: the write may have happened; retry starts with a scan.
            await storage.CreateAsync(key, source, bytes.Length, cancellationToken);
            changed = true;
        }

        return changed ? await scanner.ScanAsync(cancellationToken) : snapshot;
    }
}
