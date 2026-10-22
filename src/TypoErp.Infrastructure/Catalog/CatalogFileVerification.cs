using Microsoft.EntityFrameworkCore;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;

namespace TypoErp.Infrastructure.Catalog;

// Internal transaction step after a successful structural scan under the catalog gate.
// The caller owns authorization, SaveChanges/Commit and must discard the context on failure.
public static class CatalogFileVerification
{
    public static async Task VerifyAsync(
        CatalogDbContext db,
        IStorage storage,
        TimeProvider timeProvider,
        Guid fileId,
        CancellationToken cancellationToken = default
    )
    {
        await VerifyCoreAsync(db, storage, timeProvider, fileId, false, cancellationToken);
    }

    // Returns false only for an already verified file with matching live metadata.
    public static Task<bool> VerifyIfNeededAsync(
        CatalogDbContext db,
        IStorage storage,
        TimeProvider timeProvider,
        Guid fileId,
        CancellationToken cancellationToken = default
    ) => VerifyCoreAsync(db, storage, timeProvider, fileId, true, cancellationToken);

    private static async Task<bool> VerifyCoreAsync(
        CatalogDbContext db,
        IStorage storage,
        TimeProvider timeProvider,
        Guid fileId,
        bool skipVerified,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(timeProvider);
        cancellationToken.ThrowIfCancellationRequested();
        if (db.Database.CurrentTransaction is null || db.ChangeTracker.HasChanges())
            throw new InvalidOperationException(
                "Проверка файла требует транзакции и контекста без несохранённых изменений."
            );

        var file = await db
            .ProductFiles.AsTracking()
            .SingleOrDefaultAsync(file => file.Id == fileId, cancellationToken);
        if (file is null)
            throw new InvalidOperationException("Файл отсутствует в проекции каталога.");
        var product = await db
            .Products.AsTracking()
            .SingleAsync(product => product.Id == file.ProductId, cancellationToken);
        if (
            product.StorageArea != "Catalog"
            || product.TrashedAt is not null
            || file.ModifiedAt is null
            || file.Version is not null
            || file.Name.Length == 0
            || file.Name.Contains('/')
            || await db.ProductFiles.AnyAsync(
                other =>
                    other.ProductId == product.Id && other.Name == file.Name && other.Id != file.Id,
                cancellationToken
            )
            || await db.Products.AnyAsync(
                other =>
                    other.RelativePath == product.RelativePath
                    && other.StorageArea == "Catalog"
                    && other.Id != product.Id,
                cancellationToken
            )
            || await db.Candidates.AnyAsync(
                candidate =>
                    candidate.StorageArea == "Catalog"
                    && (
                        candidate.ClaimedProductId == product.Id
                        || candidate.RelativePath == product.RelativePath
                    ),
                cancellationToken
            )
        )
            throw new InvalidOperationException(
                "Файл нельзя однозначно связать с текущей проекцией. Повторите сверку."
            );

        var key = new StorageKey(StorageArea.Catalog, product.RelativePath + "/" + file.Name);
        var observation = await storage.GetMetadataAsync(key, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (
            observation is null
            || observation.Key != key
            || observation.Kind != StorageEntryKind.File
            || observation.Length != file.Size
            || !CatalogFileMetadata.SameModifiedAt(file.ModifiedAt, observation.LastModifiedUtc)
        )
            throw new IOException("Метаданные файла изменились. Повторите сверку.");
        if (
            skipVerified
            && file.HashTrust == HashTrustState.Verified
            && file.Sha256 is not null
            && file.ContentCheckedAt is not null
        )
            return false;
        var result = await new CatalogFileHasher(storage, timeProvider).HashAsync(
            observation,
            cancellationToken
        );
        cancellationToken.ThrowIfCancellationRequested();
        file.Sha256 = result.Sha256;
        file.ContentCheckedAt = result.CheckedAt;
        file.HashTrust = HashTrustState.Verified;
        return true;
    }
}
