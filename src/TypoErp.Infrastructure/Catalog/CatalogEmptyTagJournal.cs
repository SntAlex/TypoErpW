using Microsoft.EntityFrameworkCore;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;

namespace TypoErp.Infrastructure.Catalog;

// Caller holds the operation gate, or runs behind the startup barrier (one process).
public sealed class CatalogEmptyTagJournal(
    IStorage storage,
    IDbContextFactory<CatalogDbContext> contexts,
    string catalogRoot
) : ICatalogEmptyTagRecovery
{
    public async Task DeleteAsync(StorageKey key, CancellationToken cancellationToken = default)
    {
        Validate(key);
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var plan = new CatalogEmptyTagDeletionRecord
        {
            CatalogRoot = catalogRoot,
            RelativePath = key.Path,
        };
        db.EmptyTagDeletions.Add(plan);
        // Projection rollback must not erase intent.
        await db.SaveChangesAsync(cancellationToken);
        await ApplyAsync(db, plan, cancellationToken);
    }

    public async Task<int> RecoverAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var count = 0;
        while (true)
        {
            var plans = await db
                .EmptyTagDeletions.Where(p => p.CompletedAt == null)
                .OrderBy(p => p.Id)
                .Take(128)
                .ToArrayAsync(cancellationToken);
            if (plans.Length == 0)
                return count;
            foreach (var plan in plans)
            {
                if (!string.Equals(plan.CatalogRoot, catalogRoot, StringComparison.Ordinal))
                    throw new IOException(
                        "Нельзя восстановить удаление пустого тега: изменён корень каталога."
                    );
                await ApplyAsync(db, plan, cancellationToken);
                count++;
            }
            db.ChangeTracker.Clear();
        }
    }

    private static void Validate(StorageKey key)
    {
        if (key.Area != StorageArea.Catalog || key.Path.Length == 0 || key.Path.Contains('/'))
            throw new ArgumentException("Ожидался путь первичного тега каталога.", nameof(key));
    }

    private async Task ApplyAsync(
        CatalogDbContext db,
        CatalogEmptyTagDeletionRecord plan,
        CancellationToken ct
    )
    {
        var key = new StorageKey(StorageArea.Catalog, plan.RelativePath);
        Validate(key);
        // The adapter checks actual emptiness atomically with deletion. A false result
        // is terminal: preserve the populated directory, do not schedule future deletion.
        var deleted = await storage.DeleteDirectoryIfEmptyAsync(key, ct);
        ct.ThrowIfCancellationRequested();
        plan.Deleted = deleted;
        plan.CompletedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
    }
}
