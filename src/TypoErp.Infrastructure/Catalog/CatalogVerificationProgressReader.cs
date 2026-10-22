using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Synchronization;

namespace TypoErp.Infrastructure.Catalog;

internal sealed class CatalogVerificationProgressReader(
    IEmployeeAccess access,
    CatalogInitialVerificationRunner runner
) : ICatalogVerificationProgress
{
    public async Task<CatalogVerificationProgress?> GetProgressAsync(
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
        return await runner.GetProgressAsync(cancellationToken);
    }
}
