using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;

namespace TypoErp.Infrastructure.Catalog;

// One process; caller holds the operation gate or is behind the startup barrier.
public sealed class CatalogIdentityJournal(
    IStorage storage,
    IDbContextFactory<CatalogDbContext> contexts,
    string catalogRoot
) : ICatalogIdentityCreation, ICatalogIdentityRecovery
{
    public async Task CreateAsync(StorageKey key, CancellationToken cancellationToken = default)
    {
        if (
            key.Area != StorageArea.Catalog
            || !key.Path.EndsWith("/.typoerp.json", StringComparison.Ordinal)
        )
            throw new ArgumentException("Ожидался путь файла идентичности каталога.", nameof(key));
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var plan = new CatalogIdentityCreationRecord
        {
            CatalogRoot = catalogRoot,
            RelativePath = key.Path,
        };
        db.IdentityCreations.Add(plan);
        // Independent commit BEFORE storage mutation; projection rollback cannot erase intent.
        await db.SaveChangesAsync(cancellationToken);
        await ApplyAsync(db, plan, cancellationToken);
    }

    public async Task<int> RecoverAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var count = 0;
        // Bound memory, with a checkpoint per file. Applied entries are history, not replayed.
        while (true)
        {
            var plans = await db
                .IdentityCreations.Where(p => p.AppliedAt == null)
                .OrderBy(p => p.Id)
                .Take(128)
                .ToArrayAsync(cancellationToken);
            if (plans.Length == 0)
                return count;
            foreach (var plan in plans)
            {
                if (!string.Equals(plan.CatalogRoot, catalogRoot, StringComparison.Ordinal))
                    throw new IOException(
                        "Нельзя восстановить файл идентичности: изменён корень каталога."
                    );
                await ApplyAsync(db, plan, cancellationToken);
                count++;
            }
            db.ChangeTracker.Clear();
        }
    }

    private async Task ApplyAsync(
        CatalogDbContext db,
        CatalogIdentityCreationRecord plan,
        CancellationToken ct
    )
    {
        var key = new StorageKey(StorageArea.Catalog, plan.RelativePath);
        var parent = new StorageKey(StorageArea.Catalog, key.Path[..key.Path.LastIndexOf('/')]);
        if (await storage.GetMetadataAsync(parent, ct) is not { Kind: StorageEntryKind.Directory })
            throw new IOException(
                "Нельзя восстановить файл идентичности: каталог товара отсутствует."
            );
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            new { schemaVersion = 1, productId = plan.ProductId }
        );
        var metadata = await storage.GetMetadataAsync(key, ct);
        if (metadata is null)
        {
            using var source = new MemoryStream(bytes, writable: false);
            // Create-only. Exceptions may mean the change was applied; leave the plan pending.
            await storage.CreateAsync(key, source, bytes.Length, ct);
        }
        // A matching ID alone is insufficient: verify all bytes, with bounded reading.
        if (await storage.GetMetadataAsync(key, ct) is not { Kind: StorageEntryKind.File })
            throw new IOException("Конфликт при восстановлении файла идентичности.");
        await using (var input = await storage.OpenReadAsync(key, ct))
        {
            var actual = new byte[bytes.Length + 1];
            var read = await input.ReadAtLeastAsync(
                actual,
                actual.Length,
                throwOnEndOfStream: false,
                cancellationToken: ct
            );
            if (read != bytes.Length || !actual.AsSpan(0, read).SequenceEqual(bytes))
                throw new IOException(
                    "Содержимое файла идентичности отличается от сохранённого плана. Перезапись запрещена."
                );
        }
        ct.ThrowIfCancellationRequested();
        plan.AppliedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
    }
}
