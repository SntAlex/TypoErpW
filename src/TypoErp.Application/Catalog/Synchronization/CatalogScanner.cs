using System.Text.Json;
using TypoErp.Application.Storage;
using TypoErp.Domain.Catalog.Names;

namespace TypoErp.Application.Catalog.Synchronization;

public enum ProductIdentityState
{
    Missing,
    Valid,
    Invalid,
    Duplicate,
}

public sealed record CatalogScanIssue(string Code, string Path, string Message);

public sealed record ScannedProduct(
    StorageEntry Directory,
    string PrimaryTag,
    string Sku,
    IReadOnlyList<StorageEntry> Entries,
    ProductIdentityState IdentityState,
    Guid? ClaimedProductId
);

// Only a completed scan is returned. It is not a synchronized database projection.
public sealed record CatalogSnapshot(
    IReadOnlyList<StorageEntry> Entries,
    IReadOnlyList<ScannedProduct> Products,
    IReadOnlyList<CatalogScanIssue> Issues
);

public sealed class CatalogScanner(
    IStorage storage,
    int maxEntries = 1_000_000,
    int maxIdentityBytes = 16_384
)
{
    public async Task<CatalogSnapshot> ScanAsync(CancellationToken cancellationToken = default)
    {
        if (maxEntries <= 0 || maxIdentityBytes <= 0 || maxIdentityBytes == int.MaxValue)
            throw new ArgumentOutOfRangeException(
                nameof(maxEntries),
                "Некорректные лимиты обхода."
            );

        var entries = new List<StorageEntry>();
        await foreach (
            var entry in storage.EnumerateAsync(new(StorageArea.Catalog, ""), cancellationToken)
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entries.Count == maxEntries)
                throw new IOException("Превышен лимит записей при обходе каталога.");
            entries.Add(entry);
        }
        // Group by original paths: observations must never be merged through normalization.
        var children = entries.ToLookup(entry => Parent(entry.Key.Path), StringComparer.Ordinal);
        var issues = new List<CatalogScanIssue>();
        var products = new List<ScannedProduct>();
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parts = entry.Key.Path.Split('/');
            if (entry.Kind == StorageEntryKind.File && parts.Length < 3)
                issues.Add(
                    new("UnexpectedFile", entry.Key.Path, "Файл находится вне каталога товара.")
                );
            if (entry.Kind == StorageEntryKind.Directory && parts.Length > 2)
                issues.Add(
                    new("NestedDirectory", entry.Key.Path, "Вложенные каталоги товара недопустимы.")
                );
            if (entry.Kind != StorageEntryKind.Directory || parts.Length != 2)
                continue;

            var productEntries = children[entry.Key.Path].ToArray();
            var identities = productEntries
                .Where(child => NameNormalizer.Normalize(Name(child.Key.Path)) == ".typoerp.json")
                .ToArray();
            var state = ProductIdentityState.Missing;
            Guid? productId = null;
            if (identities.Length > 0)
            {
                state = ProductIdentityState.Invalid;
                if (identities.Length == 1 && identities[0].Kind == StorageEntryKind.File)
                {
                    productId = await ReadIdentityAsync(identities[0], cancellationToken);
                    if (productId is not null)
                        state = ProductIdentityState.Valid;
                }
                if (state == ProductIdentityState.Invalid)
                    issues.Add(
                        new(
                            "InvalidIdentity",
                            entry.Key.Path,
                            "Некорректный служебный файл идентичности товара."
                        )
                    );
            }
            products.Add(
                new(entry, parts[0], parts[1], Array.AsReadOnly(productEntries), state, productId)
            );
        }

        var duplicates = products
            .Where(product => product.ClaimedProductId is not null)
            .GroupBy(product => product.ClaimedProductId!.Value)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet();
        for (var index = 0; index < products.Count; index++)
        {
            var product = products[index];
            if (product.ClaimedProductId is { } id && duplicates.Contains(id))
            {
                products[index] = product with { IdentityState = ProductIdentityState.Duplicate };
                issues.Add(
                    new(
                        "DuplicateIdentity",
                        product.Directory.Key.Path,
                        "Один ProductId указан в нескольких каталогах товара."
                    )
                );
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(entries.AsReadOnly(), products.AsReadOnly(), issues.AsReadOnly());
    }

    private async Task<Guid?> ReadIdentityAsync(
        StorageEntry entry,
        CancellationToken cancellationToken
    )
    {
        // Read at most limit + 1 even if metadata is stale or the stream has no Length.
        await using var stream = await storage.OpenReadAsync(entry.Key, cancellationToken);
        var bytes = new byte[maxIdentityBytes + 1];
        var count = 0;
        while (count < bytes.Length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(count), cancellationToken);
            if (read == 0)
                break;
            count += read;
        }
        if (count > maxIdentityBytes)
            return null;
        try
        {
            using var json = JsonDocument.Parse(bytes.AsMemory(0, count), new() { MaxDepth = 8 });
            if (json.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            var versionCount = 0;
            var idCount = 0;
            Guid? id = null;
            foreach (var property in json.RootElement.EnumerateObject())
            {
                if (property.Name == "schemaVersion")
                {
                    versionCount++;
                    if (
                        property.Value.ValueKind != JsonValueKind.Number
                        || !property.Value.TryGetInt32(out var version)
                        || version != 1
                    )
                        return null;
                }
                if (property.Name == "productId")
                {
                    idCount++;
                    if (
                        property.Value.ValueKind != JsonValueKind.String
                        || !property.Value.TryGetGuid(out var parsed)
                        || parsed == Guid.Empty
                    )
                        return null;
                    id = parsed;
                }
            }
            return versionCount == 1 && idCount == 1 ? id : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Parent(string path) =>
        path.Contains('/') ? path[..path.LastIndexOf('/')] : "";

    private static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];
}
