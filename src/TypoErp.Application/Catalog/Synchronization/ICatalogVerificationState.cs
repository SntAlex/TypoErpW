using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;

namespace TypoErp.Application.Catalog.Synchronization;

public enum CatalogVerificationPhase
{
    Running,
    Completed,
    Failed,
    Cancelled,
    Rejected,
}

// A persisted observation, never permission to write or proof of current index trust.
public sealed record CatalogVerificationState(
    Guid Id,
    bool IsFull,
    CatalogVerificationPhase Phase,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    CatalogVerificationRunProgress? Progress,
    CatalogOperationResult? Result,
    string? Error
);

public interface ICatalogVerificationState
{
    // Null means access denied or no started operation. Does not acquire the gate.
    Task<CatalogVerificationState?> GetLatestAsync(
        AccessSession? session,
        CancellationToken cancellationToken = default
    );
}
