using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Application.Catalog.Synchronization;

namespace TypoErp.Infrastructure.Catalog;

internal sealed class CatalogContentVerification(
    ICatalogOperations operations,
    CatalogInitialVerificationRunner runner,
    IDbContextFactory<CatalogDbContext> contexts,
    TimeProvider timeProvider,
    ILogger<CatalogContentVerification> logger
) : ICatalogContentVerification
{
    public async Task<CatalogOperationResult> RunInitialAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        CancellationToken cancellationToken = default,
        Action<CatalogVerificationRunProgress>? progress = null,
        bool isAutomatic = false
    ) => (await RunAsync(session, token, false, cancellationToken, progress, isAutomatic)).Code;

    public Task<CatalogContentVerificationResult> RunFullAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        CancellationToken cancellationToken = default,
        Action<CatalogVerificationRunProgress>? progress = null
    ) => RunAsync(session, token, true, cancellationToken, progress);

    private async Task<CatalogContentVerificationResult> RunAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        bool full,
        CancellationToken cancellationToken,
        Action<CatalogVerificationRunProgress>? progress,
        bool isAutomatic = false
    )
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        CatalogVerificationRecord? record = null;
        CatalogFullVerificationResult? outcome = null;
        try
        {
            var code = await operations.VerifyAsync(
                session,
                token,
                async ct =>
                {
                    var started = new CatalogVerificationRecord
                    {
                        Id = Guid.NewGuid(),
                        IsFull = full,
                        Phase = CatalogVerificationPhase.Running,
                        StartedAt = timeProvider.GetUtcNow(),
                    };
                    db.VerificationRuns.Add(started);
                    await db.SaveChangesAsync(ct);
                    // A failed INSERT must not be retried by terminal-state cleanup.
                    record = started;
                    outcome = await runner.RunTrackedAsync(
                        full,
                        ct,
                        async value =>
                        {
                            started.TotalFiles = value.TotalFiles;
                            started.ProcessedFiles = value.ProcessedFiles;
                            started.CheckedFiles = value.CheckedFiles;
                            await db.SaveChangesAsync(ct);
                            progress?.Invoke(value);
                        }
                    );
                },
                cancellationToken,
                isAutomatic: isAutomatic
            );
            // Only classify known conflicts after the coordinator's final access/lease checks.
            if (code == CatalogOperationResult.Completed && outcome?.HasIdentityConflicts == true)
                code = CatalogOperationResult.IdentityConflict;
            if (record is not null)
            {
                record.Result = code;
                await FinishAsync(
                    code == CatalogOperationResult.Completed
                        ? CatalogVerificationPhase.Completed
                        : CatalogVerificationPhase.Rejected,
                    code == CatalogOperationResult.Completed ? null
                        : code == CatalogOperationResult.IdentityConflict
                            ? "Проверка неполная: в каталоге есть неоднозначная идентичность товаров."
                        : "Проверка не подтверждена: право доступа или аренда утрачены."
                );
            }
            return new(
                code,
                full && code == CatalogOperationResult.Completed ? outcome!.CheckedFiles : null
            );
        }
        catch (Exception exception)
        {
            if (record is not null)
            {
                record.Result = null;
                try
                {
                    await FinishAsync(
                        exception is OperationCanceledException
                            ? CatalogVerificationPhase.Cancelled
                            : CatalogVerificationPhase.Failed,
                        exception is OperationCanceledException
                            ? "Проверка отменена."
                            : "Проверка не завершена из-за ошибки."
                    );
                }
                catch (Exception saveException)
                {
                    logger.LogError(
                        saveException,
                        "Не удалось сохранить итог проверки SHA-256 {OperationId}",
                        record.Id
                    );
                }
            }
            throw;
        }

        async Task FinishAsync(CatalogVerificationPhase phase, string? error)
        {
            record!.Phase = phase;
            record.FinishedAt = timeProvider.GetUtcNow();
            record.Error = error;
            // Cancellation must not prevent recording the cancelled outcome.
            await db.SaveChangesAsync(CancellationToken.None);
        }
    }
}
