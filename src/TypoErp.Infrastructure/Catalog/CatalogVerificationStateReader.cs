using Microsoft.EntityFrameworkCore;
using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Synchronization;

namespace TypoErp.Infrastructure.Catalog;

internal sealed class CatalogVerificationStateReader(
    IEmployeeAccess access,
    IDbContextFactory<CatalogDbContext> contexts
) : ICatalogVerificationState
{
    public async Task<CatalogVerificationState?> GetLatestAsync(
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
        var record = await db
            .VerificationRuns.AsNoTracking()
            .OrderByDescending(x => x.StartedAt)
            .ThenByDescending(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken);
        return record is null
            ? null
            : new(
                record.Id,
                record.IsFull,
                record.Phase,
                record.StartedAt,
                record.FinishedAt,
                record.TotalFiles is { } total
                    ? new(total, record.ProcessedFiles, record.CheckedFiles)
                    : null,
                record.Result,
                record.Error
            );
    }
}
