using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;

namespace TypoErp.Application.Catalog.Synchronization;

// Nonblocking handoff after successful structural synchronization and gate release.
// Acceptance is not authorization or completion; the host repeats server checks.
public interface ICatalogInitialVerificationScheduler
{
    bool TryStartInitial(AccessSession? session, CatalogLeaseToken token);
}
