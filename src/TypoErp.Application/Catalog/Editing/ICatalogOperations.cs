using TypoErp.Application.Access;

namespace TypoErp.Application.Catalog.Editing;

public enum CatalogOperationResult
{
    Completed,
    Denied,
    LeaseLost,
    SynchronizationRequired,
    IdentityConflict,
}

// Server-owned callbacks must await all I/O, including cleanup, before returning.
// Automatic synchronization uses lease rights; a manual run also requires Synchronize.
public interface ICatalogOperations
{
    // Automatic continuation uses lease rights; explicit verification requires Synchronize.
    // Both require an already synchronized lease.
    Task<CatalogOperationResult> VerifyAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        Func<CancellationToken, Task> verify,
        CancellationToken cancellationToken = default,
        bool isAutomatic = false
    );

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
