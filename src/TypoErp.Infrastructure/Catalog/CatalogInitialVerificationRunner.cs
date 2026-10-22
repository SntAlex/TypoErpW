using Microsoft.EntityFrameworkCore;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;

namespace TypoErp.Infrastructure.Catalog;

// Counts committed reads; known identity candidates keep the pass incomplete.
public sealed record CatalogFullVerificationResult(
    int CheckedFiles,
    bool HasIdentityConflicts = false
);

// Internal stage after structural synchronization. The caller must hold the catalog
// gate, validate access/lease and await all I/O before releasing ownership.
public sealed class CatalogInitialVerificationRunner(
    IStorage storage,
    IDbContextFactory<CatalogDbContext> contexts,
    TimeProvider timeProvider
)
{
    private const int PageSize = 128;

    private static IQueryable<ProductFileRecord> ActiveFiles(CatalogDbContext db) =>
        from file in db.ProductFiles.AsNoTracking()
        join product in db.Products on file.ProductId equals product.Id
        where product.StorageArea == "Catalog" && product.TrashedAt == null
        select file;

    // Known diagnostic candidates must never select a physical copy for hashing.
    // Other binding errors still fail in CatalogFileVerification.
    private static IQueryable<ProductFileRecord> UnambiguousFiles(CatalogDbContext db) =>
        from file in ActiveFiles(db)
        join product in db.Products on file.ProductId equals product.Id
        where
            !db.Candidates.Any(candidate =>
                candidate.StorageArea == "Catalog"
                && (
                    candidate.ClaimedProductId == product.Id
                    || candidate.RelativePath == product.RelativePath
                )
            )
        select file;

    public async Task<CatalogVerificationProgress> GetProgressAsync(
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        // One SQL statement: totals and checkpoints use the same database snapshot.
        return await ActiveFiles(db)
                .GroupBy(file => 1)
                .Select(group => new CatalogVerificationProgress(
                    group.Count(),
                    group.Count(file =>
                        file.HashTrust == HashTrustState.Verified
                        && file.Sha256 != null
                        && file.ContentCheckedAt != null
                    )
                ))
                .SingleOrDefaultAsync(cancellationToken)
            ?? new CatalogVerificationProgress(0, 0);
    }

    public async Task<CatalogVerificationProgress> RunAsync(
        CancellationToken cancellationToken = default,
        Action<CatalogVerificationRunProgress>? progress = null
    )
    {
        await RunCoreAsync(false, cancellationToken, Observe(progress));
        return await GetProgressAsync(cancellationToken);
    }

    public Task<CatalogFullVerificationResult> RunFullAsync(
        CancellationToken cancellationToken = default,
        Action<CatalogVerificationRunProgress>? progress = null
    ) => RunCoreAsync(true, cancellationToken, Observe(progress));

    private static Func<CatalogVerificationRunProgress, Task>? Observe(
        Action<CatalogVerificationRunProgress>? observer
    ) =>
        observer is null
            ? null
            : value =>
            {
                observer(value);
                return Task.CompletedTask;
            };

    internal Task<CatalogFullVerificationResult> RunTrackedAsync(
        bool full,
        CancellationToken cancellationToken,
        Func<CatalogVerificationRunProgress, Task> progress
    ) => RunCoreAsync(full, cancellationToken, progress);

    private async Task<CatalogFullVerificationResult> RunCoreAsync(
        bool forceRead,
        CancellationToken cancellationToken,
        Func<CatalogVerificationRunProgress, Task>? progress
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var totalFiles = progress is null
            ? 0
            : (await GetProgressAsync(cancellationToken)).TotalFiles;
        bool hasIdentityConflicts;
        await using (var snapshot = await contexts.CreateDbContextAsync(cancellationToken))
            hasIdentityConflicts = await snapshot.Candidates.AnyAsync(
                candidate => candidate.StorageArea == "Catalog",
                cancellationToken
            );
        var processedFiles = 0;
        if (progress is not null)
            await progress(new(totalFiles, 0, 0));
        Guid? lastId = null;
        var checkedFiles = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Guid[] page;
            await using (var db = await contexts.CreateDbContextAsync(cancellationToken))
            {
                var files = UnambiguousFiles(db);
                if (lastId is { } cursor)
                    files = files.Where(file => file.Id.CompareTo(cursor) > 0);
                page = await files
                    .OrderBy(file => file.Id)
                    .Select(file => file.Id)
                    .Take(PageSize)
                    .ToArrayAsync(cancellationToken);
            }
            if (page.Length == 0)
                return new(checkedFiles, hasIdentityConflicts);
            foreach (var fileId in page)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using var db = await contexts.CreateDbContextAsync(cancellationToken);
                await using var transaction = await db.Database.BeginTransactionAsync(
                    cancellationToken
                );
                var changed = true;
                if (forceRead)
                    await CatalogFileVerification.VerifyAsync(
                        db,
                        storage,
                        timeProvider,
                        fileId,
                        cancellationToken
                    );
                else
                    changed = await CatalogFileVerification.VerifyIfNeededAsync(
                        db,
                        storage,
                        timeProvider,
                        fileId,
                        cancellationToken
                    );
                if (changed)
                    await db.SaveChangesAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                await transaction.CommitAsync(cancellationToken);
                if (changed)
                    checkedFiles++;
                lastId = fileId;
                processedFiles++;
                if (progress is not null)
                    await progress(new(totalFiles, processedFiles, checkedFiles));
            }
        }
    }
}
