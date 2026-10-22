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
// Automatic synchronization uses lease rights; a manual run also requires Synchronize.
public interface ICatalogOperations
{
    Task<CatalogOperationResult> SynchronizeAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        Func<CancellationToken, Task> synchronize,
        CancellationToken cancellationToken = default,
        bool isManual = false
    );

    // Server-owned settings callback includes full synchronization under the same gate.
    Task<CatalogOperationResult> UpdateSettingsAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        Func<CancellationToken, Task> saveAndSynchronize,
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
