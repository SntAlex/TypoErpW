using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;

namespace TypoErp.Application.Catalog.Synchronization;

public sealed record CatalogContentVerificationResult(
    CatalogOperationResult Code,
    int? CheckedFiles = null
);

// Server entry points to be awaited by the background operation host (T009).
// Started runs persist progress/outcome; observation is exposed via ICatalogVerificationState.
// The optional synchronous observer runs under the gate after each file Commit.
// It must be brief; exceptions propagate, preserving earlier checkpoints.
// Processing every file does not confirm success until the final result returns.
// Explicit calls require Synchronize. Automatic initial continuation uses lease rights.
// All require a current lease ready after structural synchronization.
// Known identity candidates are left untouched; independent files are processed.
// IdentityConflict means the pass is incomplete, without invalidating the ready lease.
public interface ICatalogContentVerification
{
    Task<CatalogOperationResult> RunInitialAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        CancellationToken cancellationToken = default,
        Action<CatalogVerificationRunProgress>? progress = null,
        bool isAutomatic = false
    );

    // CheckedFiles describes new committed reads only when Code is Completed.
    // Exceptions/cancellation propagate; earlier file checkpoints remain committed.
    Task<CatalogContentVerificationResult> RunFullAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        CancellationToken cancellationToken = default,
        Action<CatalogVerificationRunProgress>? progress = null
    );
}
