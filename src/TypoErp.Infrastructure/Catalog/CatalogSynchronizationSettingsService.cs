using Microsoft.EntityFrameworkCore;
using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Application.Catalog.Synchronization;

namespace TypoErp.Infrastructure.Catalog;

internal sealed class CatalogSynchronizationSettingsService(
    IEmployeeAccess access,
    ICatalogOperations operations,
    IDbContextFactory<CatalogDbContext> contexts,
    CatalogSynchronizationRunner runner,
    string catalogRoot,
    ICatalogInitialVerificationScheduler? verificationScheduler
) : ICatalogSynchronizationSettings
{
    public async Task<CatalogSynchronizationSettings?> ReadAsync(
        AccessSession? session,
        CancellationToken cancellationToken = default
    )
    {
        if (
            !await access.CheckAsync(
                session,
                EmployeePermission.View,
                cancellationToken: cancellationToken
            )
        )
            return null;
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        return await CatalogValidationSettings.ReadSynchronizationAsync(db, cancellationToken);
    }

    public async Task<CatalogOperationResult> SaveAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        CatalogSynchronizationSettings settings,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(settings);
        CatalogValidationSettings.Validate(settings.Validation);
        // The caller may own mutable lists; retain a private snapshot before any await.
        settings = settings with
        {
            Validation = settings.Validation with
            {
                ImageExtensions = settings.Validation.ImageExtensions.ToArray(),
                VideoExtensions = settings.Validation.VideoExtensions.ToArray(),
                IgnoredFileNames = settings.Validation.IgnoredFileNames.ToArray(),
            },
        };
        var result = await operations.UpdateSettingsAsync(
            session,
            token,
            async ct =>
            {
                await runner.RunWithSettingsAsync(catalogRoot, settings, ct);
            },
            cancellationToken
        );
        if (result == CatalogOperationResult.Completed)
            verificationScheduler?.TryStartInitial(session, token);
        return result;
    }
}
