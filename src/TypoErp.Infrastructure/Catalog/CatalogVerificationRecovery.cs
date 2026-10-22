using Microsoft.EntityFrameworkCore;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Application.Catalog.Synchronization;

namespace TypoErp.Infrastructure.Catalog;

internal sealed class CatalogVerificationRecovery(
    IDbContextFactory<CatalogDbContext> contexts,
    TimeProvider timeProvider
) : ICatalogVerificationRecovery
{
    public async Task<int> RecoverAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var finishedAt = timeProvider.GetUtcNow();
        // One statement: a failed/interrupted recovery can safely be retried on next startup.
        return await db
            .VerificationRuns.Where(x => x.Phase == CatalogVerificationPhase.Running)
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(x => x.Phase, CatalogVerificationPhase.Failed)
                        .SetProperty(x => x.FinishedAt, finishedAt)
                        .SetProperty(x => x.Result, (CatalogOperationResult?)null)
                        .SetProperty(
                            x => x.Error,
                            "Проверка прервана перезапуском приложения. Получите аренду и выполните сверку для продолжения первичной проверки; полную проверку запустите заново."
                        ),
                cancellationToken
            );
    }
}
