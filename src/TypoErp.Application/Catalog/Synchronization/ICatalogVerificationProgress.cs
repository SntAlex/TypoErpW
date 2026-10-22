using TypoErp.Application.Access;

namespace TypoErp.Application.Catalog.Synchronization;

// Current indexed trust, not progress or success of a new full content read.
public sealed record CatalogVerificationProgress(int TotalFiles, int VerifiedFiles);

public interface ICatalogVerificationProgress
{
    // Null means access denied. Does not read storage or require/renew a lease.
    Task<CatalogVerificationProgress?> GetProgressAsync(
        AccessSession? session,
        CancellationToken cancellationToken = default
    );
}
