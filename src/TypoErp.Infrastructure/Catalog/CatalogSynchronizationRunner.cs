using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;
using TypoErp.Domain.Catalog.Products;

namespace TypoErp.Infrastructure.Catalog;

// Internal stage: the caller must hold the operation coordinator gate and validate
// access/lease. Successful completion does not publish write readiness by itself.
public sealed class CatalogSynchronizationRunner(
    IStorage storage,
    IDbContextFactory<CatalogDbContext> contexts
)
{
    public Task<ValidatedCatalogSnapshot> RunAsync(
        string catalogRoot,
        ProductValidationOptions? options = null,
        CancellationToken cancellationToken = default
    ) => RunCoreAsync(catalogRoot, options, null, cancellationToken);

    internal Task<ValidatedCatalogSnapshot> RunWithSettingsAsync(
        string catalogRoot,
        CatalogSynchronizationSettings settings,
        CancellationToken cancellationToken
    ) => RunCoreAsync(catalogRoot, null, settings, cancellationToken);

    private async Task<ValidatedCatalogSnapshot> RunCoreAsync(
        string catalogRoot,
        ProductValidationOptions? options,
        CatalogSynchronizationSettings? replacement,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var settings =
            replacement
            ?? await CatalogValidationSettings.ReadSynchronizationAsync(db, cancellationToken);
        if (replacement is not null)
            CatalogValidationSettings.Validate(settings.Validation);
        options ??= settings.Validation;
        // Intent survives any subsequent file change or projection rollback.
        if (
            await db.SynchronizationRuns.AnyAsync(
                run => run.ReconciledAt == null && run.CatalogRoot != catalogRoot,
                cancellationToken
            )
        )
            throw new IOException(
                "Нельзя продолжить сверку: изменён корень незавершённой операции."
            );
        var attempt = new CatalogSynchronizationRecord
        {
            CatalogRoot = catalogRoot,
            ValidationJson = JsonSerializer.Serialize(options),
            AutoNormalizeNames = settings.AutoNormalizeNames,
        };
        db.SynchronizationRuns.Add(attempt);
        await db.SaveChangesAsync(cancellationToken);
        // Do not retain the tracked intent across projection SaveChanges calls.
        db.Entry(attempt).State = EntityState.Detached;
        var names = new CatalogNameJournal(storage, contexts, catalogRoot);
        await names.RecoverAsync(cancellationToken);
        var identities = new CatalogIdentityJournal(storage, contexts, catalogRoot);
        await identities.RecoverAsync(cancellationToken);
        var emptyTagsJournal = new CatalogEmptyTagJournal(storage, contexts, catalogRoot);
        await emptyTagsJournal.RecoverAsync(cancellationToken);
        // Read/validate settings before any storage mutation. Storage changes survive
        // a later failure; a retry scans the actual state under the caller's gate.
        CatalogSnapshot? normalized = null;
        if (settings.AutoNormalizeNames)
            normalized = await new CatalogNameNormalizer(storage, names).NormalizeAsync(
                catalogRoot,
                true,
                options.NameLimits,
                cancellationToken
            );
        var snapshot = await new CatalogIdentityInitializer(storage, identities).InitializeAsync(
            cancellationToken
        );
        // Only a completed scan can establish emptiness. Include every kind of
        // descendant, including unknown files, and never touch service areas.
        var occupiedTags = snapshot
            .Entries.Where(entry => entry.Key.NormalizedPath.Contains('/'))
            .Select(entry => entry.Key.NormalizedPath.Split('/')[0])
            .ToHashSet(StringComparer.Ordinal);
        var emptyTags = snapshot
            .Entries.Where(entry =>
                entry.Key.Area == StorageArea.Catalog
                && entry.Kind == StorageEntryKind.Directory
                && entry.Key.Path.Length > 0
                && !entry.Key.Path.Contains('/')
                && !occupiedTags.Contains(entry.Key.NormalizedPath)
            )
            .ToArray();
        foreach (var tag in emptyTags)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The adapter rechecks emptiness; false preserves a concurrently
            // populated directory. Errors/cancellation must fail the whole run.
            await emptyTagsJournal.DeleteAsync(tag.Key, cancellationToken);
        }
        if (emptyTags.Length > 0)
            // Reread even after false: the projection must include new entries.
            snapshot = await new CatalogIdentityInitializer(storage, identities).InitializeAsync(
                cancellationToken
            );
        if (normalized is not null)
            snapshot = snapshot with
            {
                Issues = snapshot
                    .Issues.Concat(
                        normalized.Issues.Where(issue =>
                            issue.Code.StartsWith("Normalization", StringComparison.Ordinal)
                        )
                    )
                    .Distinct()
                    .ToArray(),
            };
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (replacement is not null)
            await CatalogValidationSettings.SaveAsync(
                db,
                settings.Validation,
                cancellationToken,
                autoNormalizeNames: settings.AutoNormalizeNames
            );
        var result = await CatalogProjectionApplier.ApplyAsync(
            db,
            snapshot,
            catalogRoot,
            options,
            cancellationToken
        );
        cancellationToken.ThrowIfCancellationRequested();
        var completedAt = DateTimeOffset.UtcNow;
        await db
            .SynchronizationRuns.Where(run =>
                run.ReconciledAt == null && run.CatalogRoot == catalogRoot
            )
            .ExecuteUpdateAsync(
                update => update.SetProperty(run => run.ReconciledAt, completedAt),
                cancellationToken
            );
        await db
            .SynchronizationRuns.Where(run => run.Id == attempt.Id)
            .ExecuteUpdateAsync(
                update => update.SetProperty(run => run.CompletedAt, completedAt),
                cancellationToken
            );
        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(cancellationToken);
        return result;
    }
}
