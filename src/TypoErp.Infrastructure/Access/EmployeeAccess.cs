using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TypoErp.Application.Access;

namespace TypoErp.Infrastructure.Access;

// Safe to retain in a circuit: each check owns a new context and releases it.
internal sealed class EmployeeAccess(IServiceScopeFactory scopeFactory) : IEmployeeAccess
{
    public const string PermissionClaimType = "typoerp:permission";

    public async Task<bool> CheckAsync(
        AccessSession? session,
        EmployeePermission permission,
        Guid? objectId = null,
        CancellationToken cancellationToken = default
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        var knownPermission = Enum.IsDefined(permission);
        var allowed = false;
        if (
            knownPermission
            && session is not null
            && session.ExpiresAt > DateTimeOffset.UtcNow
            && !string.IsNullOrEmpty(session.SecurityStamp)
        )
        {
            allowed = await db
                .Users.AsNoTracking()
                .AnyAsync(
                    employee =>
                        employee.Id == session.EmployeeId
                        && employee.IsEnabled
                        && employee.SecurityStamp == session.SecurityStamp
                        && (
                            employee.IsAdministrator
                            || db.UserClaims.Any(claim =>
                                claim.UserId == employee.Id
                                && claim.ClaimType == PermissionClaimType
                                && claim.ClaimValue == permission.ToString()
                            )
                        ),
                    cancellationToken
                );
        }
        db.Audit.Add(
            new()
            {
                EmployeeId = session?.EmployeeId,
                Action = knownPermission ? $"Access.{permission}" : "Access.Unknown",
                ObjectId = objectId,
                Result = allowed ? "Allowed" : "Denied",
            }
        );
        await db.SaveChangesAsync(cancellationToken);
        return allowed;
    }
}
