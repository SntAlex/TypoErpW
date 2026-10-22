using Microsoft.EntityFrameworkCore;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;
using TypoErp.Domain.Catalog.Names;

namespace TypoErp.Infrastructure.Catalog;

// Caller holds the operation gate, or runs behind the startup barrier (one process).
public sealed class CatalogNameJournal(
    IStorage storage,
    IDbContextFactory<CatalogDbContext> contexts,
    string catalogRoot
) : ICatalogNameRecovery
{
    public async Task RenameAsync(
        StorageEntry source,
        CancellationToken cancellationToken = default
    )
    {
        Validate(source.Key);
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var plan = new CatalogNameChangeRecord
        {
            CatalogRoot = catalogRoot,
            RelativePath = source.Key.Path,
            IsDirectory = source.Kind == StorageEntryKind.Directory,
        };
        db.NameChanges.Add(plan);
        // Separate Commit: projection rollback must not erase intent.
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
                .NameChanges.Where(p => p.CompletedAt == null)
                .OrderBy(p => p.Id)
                .Take(128)
                .ToArrayAsync(cancellationToken);
            if (plans.Length == 0)
                return count;
            foreach (var plan in plans)
            {
                await ApplyAsync(db, plan, cancellationToken);
                count++;
            }
            db.ChangeTracker.Clear();
        }
    }

    private static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static void Validate(StorageKey key)
    {
        key.RequireEntry();
        if (
            key.Area != StorageArea.Catalog
            || Name(key.Path) == NameNormalizer.Normalize(Name(key.Path))
        )
            throw new ArgumentException(
                "Ожидался путь каталога с ненормализованным именем.",
                nameof(key)
            );
    }

    private async Task ApplyAsync(
        CatalogDbContext db,
        CatalogNameChangeRecord plan,
        CancellationToken ct
    )
    {
        ct.ThrowIfCancellationRequested();
        if (!string.Equals(plan.CatalogRoot, catalogRoot, StringComparison.Ordinal))
            throw new IOException("Нельзя восстановить переименование: изменён корень каталога.");
        var key = new StorageKey(StorageArea.Catalog, plan.RelativePath);
        Validate(key);
        var targetName = NameNormalizer.Normalize(Name(key.Path));
        var targetPath = key.Path[..(key.Path.LastIndexOf('/') + 1)] + targetName;
        var actual =
            await storage.GetMetadataAsync(key, ct)
            ?? throw new IOException("Нельзя восстановить переименование: объект отсутствует.");
        if (
            actual.Key.Area != StorageArea.Catalog
            || (actual.Kind == StorageEntryKind.Directory) != plan.IsDirectory
            || (actual.Key.Path != key.Path && actual.Key.Path != targetPath)
        )
            throw new IOException(
                "Нельзя восстановить переименование: фактический путь или тип изменён."
            );
        if (actual.Key.Path == key.Path)
            await storage.RenameAsync(key, targetName, ct);
        var result = await storage.GetMetadataAsync(key, ct);
        if (result is null || result.Key.Path != targetPath || result.Kind != actual.Kind)
            throw new IOException("Переименование не подтверждено хранилищем.");
        ct.ThrowIfCancellationRequested();
        plan.CompletedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
    }
}
