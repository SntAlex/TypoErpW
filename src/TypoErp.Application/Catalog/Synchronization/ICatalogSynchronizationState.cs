using TypoErp.Application.Access;

namespace TypoErp.Application.Catalog.Synchronization;

public enum CatalogSynchronizationPhase
{
    Unknown,
    Running,
    Completed,
    Failed,
}

// Observation only: neither a lease nor permission to write. Reset on process restart.
public sealed record CatalogSynchronizationState(
    CatalogSynchronizationPhase Phase,
    DateTimeOffset? LastSucceededAt = null
);

public interface ICatalogSynchronizationState
{
    // Null means access denied. Does not wait for catalog I/O or renew the lease.
    Task<CatalogSynchronizationState?> GetStateAsync(
        AccessSession? session,
        CancellationToken cancellationToken = default
    );
}
