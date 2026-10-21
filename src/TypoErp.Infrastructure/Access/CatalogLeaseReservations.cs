using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;

namespace TypoErp.Infrastructure.Access;

internal sealed class CatalogLeaseReservations(
    IServiceScopeFactory scopeFactory,
    IEmployeeAccess access,
    IOptions<CatalogLeaseOptions> options
) : ICatalogLeaseReservations
{
    public Task<CatalogLeaseResult> GetStateAsync(
        AccessSession? session,
        CancellationToken cancellationToken = default
    ) => ExecuteAsync(session, "Read", null, cancellationToken);

    // A busy coordinator must not enqueue a reservation behind physical I/O.
    internal Task<CatalogLeaseResult> BusyAsync(
        AccessSession? session,
        CancellationToken cancellationToken
    ) => ExecuteAsync(session, "Busy", null, cancellationToken);

    public Task<CatalogLeaseResult> ReserveAsync(
        AccessSession? session,
        CancellationToken cancellationToken = default
    ) => ExecuteAsync(session, "Reserve", null, cancellationToken);

    public Task<CatalogLeaseResult> RenewAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        CancellationToken cancellationToken = default
    ) => ExecuteAsync(session, "Renew", token, cancellationToken);

    public Task<CatalogLeaseResult> ReleaseAsync(
        AccessSession? session,
        CatalogLeaseToken token,
        CancellationToken cancellationToken = default
    ) => ExecuteAsync(session, "Release", token, cancellationToken);

    public Task<CatalogLeaseResult> ForceReleaseAsync(
        AccessSession? session,
        long expectedGeneration,
        CancellationToken cancellationToken = default
    ) => ExecuteAsync(session, "ForceRelease", null, cancellationToken, expectedGeneration);

    private async Task<CatalogLeaseResult> ExecuteAsync(
        AccessSession? session,
        string action,
        CatalogLeaseToken? token,
        CancellationToken cancellationToken,
        long? expectedGeneration = null
    )
    {
        var timeout = options.Value.LeaseTimeoutSeconds;
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var lease = await db
            .CatalogLeaseReservations.FromSqlRaw(
                "SELECT * FROM access.\"CatalogLeaseReservations\" WHERE \"Id\" = 1 FOR UPDATE"
            )
            .SingleAsync(cancellationToken);
        var allowed = false;
        if (session is not null)
        {
            if (action is "ForceRelease" or "Read")
                allowed = await db
                    .Users.AsNoTracking()
                    .AnyAsync(
                        x =>
                            x.Id == session.EmployeeId
                            && x.IsEnabled
                            && x.SecurityStamp == session.SecurityStamp
                            && x.IsAdministrator,
                        cancellationToken
                    );
            else if (action == "Release")
                allowed = await scope
                    .ServiceProvider.GetRequiredService<IEmployeeAuthentication>()
                    .IsSessionValidAsync(
                        session.EmployeeId,
                        session.SecurityStamp,
                        cancellationToken
                    );
            if (!allowed && action is not ("ForceRelease" or "Release"))
                foreach (
                    var permission in new[]
                    {
                        EmployeePermission.Create,
                        EmployeePermission.Edit,
                        EmployeePermission.Delete,
                        EmployeePermission.Synchronize,
                    }
                )
                    if (
                        await access.CheckAsync(
                            session,
                            permission,
                            token?.ReservationId,
                            cancellationToken
                        )
                    )
                    {
                        allowed = true;
                        break;
                    }
        }

        // Read after the row lock AND access checks, rather than at transaction start.
        var now = await db
            .Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"")
            .SingleAsync(cancellationToken);
        allowed = allowed && session!.ExpiresAt > now;

        var affectedReservationId = lease.ReservationId;
        CatalogLeaseResult result;
        if (!allowed)
            result = new(CatalogLeaseResultCode.Denied);
        else if (action is "Read" or "Busy")
            result = new(
                action == "Read" ? CatalogLeaseResultCode.StateRead : CatalogLeaseResultCode.Busy,
                State: State(lease)
            );
        else if (action == "Reserve")
        {
            if (lease.EmployeeId is not null && lease.ExpiresAt > now)
                result = new(CatalogLeaseResultCode.Busy, State: State(lease));
            else
            {
                lease.Generation = checked(lease.Generation + 1);
                lease.EmployeeId = session!.EmployeeId;
                lease.ReservationId = Guid.NewGuid();
                lease.AcquiredAt = lease.HeartbeatAt = now;
                lease.ExpiresAt = now.AddSeconds(timeout);
                result = new(
                    CatalogLeaseResultCode.Reserved,
                    new(session.EmployeeId, lease.ReservationId.Value, lease.Generation),
                    State(lease)
                );
            }
        }
        else if (action == "ForceRelease")
        {
            if (lease.EmployeeId is null || lease.Generation != expectedGeneration)
                result = new(CatalogLeaseResultCode.LeaseLost, State: State(lease));
            else
            {
                lease.EmployeeId = lease.ReservationId = null;
                lease.AcquiredAt = lease.HeartbeatAt = lease.ExpiresAt = null;
                result = new(CatalogLeaseResultCode.Released, State: State(lease));
            }
        }
        else if (
            token is null
            || token.EmployeeId != session!.EmployeeId
            || lease.EmployeeId != token.EmployeeId
            || lease.ReservationId != token.ReservationId
            || lease.Generation != token.Generation
            || lease.ExpiresAt <= now
        )
            result = new(CatalogLeaseResultCode.LeaseLost, State: State(lease));
        else if (action == "Renew")
        {
            lease.HeartbeatAt = now;
            lease.ExpiresAt = now.AddSeconds(timeout);
            result = new(CatalogLeaseResultCode.Renewed, token, State(lease));
        }
        else
        {
            lease.EmployeeId = lease.ReservationId = null;
            lease.AcquiredAt = lease.HeartbeatAt = lease.ExpiresAt = null;
            result = new(CatalogLeaseResultCode.Released, State: State(lease));
        }

        db.Audit.Add(
            new()
            {
                EmployeeId = session?.EmployeeId,
                ObjectId =
                    result.Token?.ReservationId
                    ?? token?.ReservationId
                    ?? (
                        action == "ForceRelease"
                        && allowed
                        && lease.Generation == expectedGeneration
                            ? affectedReservationId
                            : null
                    ),
                Action = $"CatalogLease.{action}",
                Result = result.Code.ToString(),
                OccurredAt = now,
            }
        );
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private static CatalogLeaseState State(CatalogLeaseReservationRecord lease) =>
        new(
            lease.EmployeeId,
            lease.Generation,
            lease.AcquiredAt,
            lease.HeartbeatAt,
            lease.ExpiresAt
        );
}
