using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TypoErp.Application.Access;

namespace TypoErp.Infrastructure.Access;

internal sealed class EmployeeAuthentication(AccessDbContext db, UserManager<Employee> users)
    : IEmployeeAuthentication
{
    public async Task<EmployeeSession?> AuthenticateAsync(
        string login,
        string password,
        CancellationToken cancellationToken = default
    )
    {
        string? normalizedLogin = null;
        if (
            !string.IsNullOrWhiteSpace(login)
            && login.Length <= 256
            && login == login.Trim()
            && !login.Any(char.IsControl)
        )
        {
            try
            {
                normalizedLogin = users.NormalizeName(login);
            }
            catch (ArgumentException)
            {
                // Invalid Unicode is an ordinary authentication refusal.
            }
        }

        Employee? employee = null;
        if (normalizedLogin is { Length: <= 256 })
            employee = await db.Users.SingleOrDefaultAsync(
                x => x.NormalizedUserName == normalizedLogin,
                cancellationToken
            );

        var accepted =
            employee is { IsEnabled: true }
            && !string.IsNullOrEmpty(password)
            && await users.CheckPasswordAsync(employee, password);
        db.Audit.Add(
            new()
            {
                EmployeeId = employee?.Id,
                ObjectId = employee?.Id,
                Action = "SignIn",
                Result = accepted ? "Succeeded" : "Rejected",
            }
        );
        await db.SaveChangesAsync(cancellationToken);
        return accepted ? new(employee!.Id, employee.UserName!, employee.SecurityStamp!) : null;
    }

    public Task<bool> IsSessionValidAsync(
        Guid employeeId,
        string securityStamp,
        CancellationToken cancellationToken = default
    ) =>
        db
            .Users.AsNoTracking()
            .AnyAsync(
                x => x.Id == employeeId && x.IsEnabled && x.SecurityStamp == securityStamp,
                cancellationToken
            );

    public async Task RecordSignOutAsync(
        Guid employeeId,
        CancellationToken cancellationToken = default
    )
    {
        db.Audit.Add(
            new()
            {
                EmployeeId = employeeId,
                ObjectId = employeeId,
                Action = "SignOut",
                Result = "Succeeded",
            }
        );
        await db.SaveChangesAsync(cancellationToken);
    }
}
