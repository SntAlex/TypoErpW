using TypoErp.Application.Access;

namespace TypoErp.Application.Catalog.Editing;

public enum CatalogOperationResult
{
    Completed,
    Denied,
    LeaseLost,
    SynchronizationRequired,
}

// Server-owned callbacks must await all I/O, including cleanup, before returning.
// Synchronization is supplied by T008; no successful placeholder is registered.
public interface ICatalogOperations
{
    Task<CatalogOperationResult> SynchronizeAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        Func<CancellationToken, Task> synchronize,
        CancellationToken cancellationToken = default
    );

    Task<CatalogOperationResult> ExecuteAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        EmployeePermission permission,
        Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken = default
    );
}
