using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TypoErp.Application.Access;

namespace TypoErp.Infrastructure.Access;

// Each call owns its context; the service can safely live in a Blazor circuit.
internal sealed class EmployeeManagement(IServiceScopeFactory scopeFactory, IEmployeeAccess access)
    : IEmployeeManagement
{
    private const int PageSize = 50;

    public async Task<EmployeePage> ListAsync(
        AccessSession? session,
        int page = 0,
        CancellationToken cancellationToken = default
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await LockAsync(db, cancellationToken);
        var allowed = await access.CheckAsync(
            session,
            EmployeePermission.ManageEmployees,
            cancellationToken: cancellationToken
        );
        if (!allowed || page < 0 || page > int.MaxValue / PageSize)
        {
            AddAudit(db, session, "List", null, allowed ? "InvalidInput" : "Denied");
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new(
                false,
                [],
                false,
                [allowed ? "Некорректный номер страницы." : "Нет права управления сотрудниками."]
            );
        }
        var employees = await db
            .Users.AsNoTracking()
            .OrderBy(x => x.NormalizedUserName)
            .ThenBy(x => x.Id)
            .Skip(page * PageSize)
            .Take(PageSize + 1)
            .ToListAsync(cancellationToken);
        var ids = employees.Take(PageSize).Select(x => x.Id).ToArray();
        var claims = await db
            .UserClaims.AsNoTracking()
            .Where(x => ids.Contains(x.UserId) && x.ClaimType == EmployeeAccess.PermissionClaimType)
            .ToListAsync(cancellationToken);
        var items = employees
            .Take(PageSize)
            .Select(x => new EmployeeDetails(
                x.Id,
                x.UserName!,
                x.IsEnabled,
                x.IsAdministrator,
                x.ConcurrencyStamp!,
                Enum.GetValues<EmployeePermission>()
                    .Where(p => claims.Any(c => c.UserId == x.Id && c.ClaimValue == p.ToString()))
                    .ToArray()
            ))
            .ToArray();
        AddAudit(db, session, "List", null, "Succeeded");
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(true, items, employees.Count > PageSize, []);
    }

    public Task<EmployeeManagementResult> CreateAsync(
        AccessSession? session,
        EmployeeInput input,
        CancellationToken cancellationToken = default
    ) => MutateAsync(session, "Create", Guid.NewGuid(), null, input, cancellationToken);

    public Task<EmployeeManagementResult> UpdateAsync(
        AccessSession? session,
        Guid employeeId,
        string version,
        EmployeeInput input,
        CancellationToken cancellationToken = default
    ) => MutateAsync(session, "Update", employeeId, version, input, cancellationToken);

    public Task<EmployeeManagementResult> DeleteAsync(
        AccessSession? session,
        Guid employeeId,
        string version,
        CancellationToken cancellationToken = default
    ) => MutateAsync(session, "Delete", employeeId, version, null, cancellationToken);

    private async Task<EmployeeManagementResult> MutateAsync(
        AccessSession? session,
        string action,
        Guid employeeId,
        string? version,
        EmployeeInput? input,
        CancellationToken cancellationToken
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<Employee>>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Same lock as bootstrap: authorization and all management writes are serialized across processes.
        await LockAsync(db, cancellationToken);
        if (
            !await access.CheckAsync(
                session,
                EmployeePermission.ManageEmployees,
                employeeId,
                cancellationToken
            )
        )
            return await FinishAsync(false, "Denied", ["Нет права управления сотрудниками."]);

        Employee? employee = null;
        if (action != "Create")
        {
            employee = await db.Users.SingleOrDefaultAsync(
                x => x.Id == employeeId,
                cancellationToken
            );
            if (employee is null)
                return await FinishAsync(false, "NotFound", ["Сотрудник не найден."]);
            if (string.IsNullOrEmpty(version) || employee.ConcurrencyStamp != version)
                return await FinishAsync(
                    false,
                    "Conflict",
                    ["Данные сотрудника изменились. Обновите список и повторите операцию."]
                );
        }

        IdentityResult result;
        if (action == "Delete")
            result = await users.DeleteAsync(employee!);
        else
        {
            var error = ValidateInput(users, input!, action == "Create");
            if (error is not null)
                return await FinishAsync(false, "InvalidInput", [error]);
            if (action == "Create")
            {
                employee = new Employee
                {
                    Id = employeeId,
                    UserName = input!.Login,
                    IsEnabled = input.IsEnabled,
                };
                result = await users.CreateAsync(employee, input.Password!);
            }
            else
            {
                var invalidateSession =
                    employee!.UserName != input!.Login || employee.IsEnabled != input.IsEnabled;
                employee.UserName = input.Login;
                employee.IsEnabled = input.IsEnabled;
                result = await users.UpdateAsync(employee);
                if (result.Succeeded && !string.IsNullOrEmpty(input.Password))
                {
                    result = await users.RemovePasswordAsync(employee);
                    if (result.Succeeded)
                        result = await users.AddPasswordAsync(employee, input.Password);
                }
                if (result.Succeeded && invalidateSession)
                    result = await users.UpdateSecurityStampAsync(employee);
            }
            if (result.Succeeded)
            {
                await db
                    .UserClaims.Where(x =>
                        x.UserId == employeeId && x.ClaimType == EmployeeAccess.PermissionClaimType
                    )
                    .ExecuteDeleteAsync(cancellationToken);
                db.UserClaims.AddRange(
                    input!
                        .Permissions.Distinct()
                        .Select(permission => new IdentityUserClaim<Guid>
                        {
                            UserId = employeeId,
                            ClaimType = EmployeeAccess.PermissionClaimType,
                            ClaimValue = permission.ToString(),
                        })
                );
            }
        }
        return result.Succeeded
            ? await FinishAsync(true, "Succeeded", [])
            : await FinishAsync(
                false,
                "InvalidInput",
                result.Errors.Select(x => x.Description).ToArray()
            );

        async Task<EmployeeManagementResult> FinishAsync(
            bool succeeded,
            string outcome,
            IReadOnlyList<string> errors
        )
        {
            if (!succeeded)
            {
                // UserManager may have saved intermediate changes (e.g. removed a password).
                // Roll all of them back before independently persisting the rejected operation.
                await transaction.RollbackAsync(cancellationToken);
                db.ChangeTracker.Clear();
            }
            AddAudit(db, session, action, employeeId, outcome);
            await db.SaveChangesAsync(cancellationToken);
            if (succeeded)
                await transaction.CommitAsync(cancellationToken);
            return new(succeeded, errors, succeeded ? employeeId : null);
        }
    }

    private static string? ValidateInput(
        UserManager<Employee> users,
        EmployeeInput input,
        bool creating
    )
    {
        if (
            string.IsNullOrWhiteSpace(input.Login)
            || input.Login.Length > 256
            || input.Login != input.Login.Trim()
            || input.Login.Any(char.IsControl)
        )
            return "Задайте логин до 256 символов без управляющих символов и пробелов по краям.";
        try
        {
            if (users.NormalizeName(input.Login)?.Length > 256)
                return "Логин после нормализации Identity должен содержать не более 256 символов.";
        }
        catch (ArgumentException)
        {
            return "Логин содержит символы, которые не поддерживаются нормализацией Identity.";
        }
        if (input.Permissions is null || input.Permissions.Any(x => !Enum.IsDefined(x)))
            return "Выбрано неизвестное право.";
        if (creating && string.IsNullOrEmpty(input.Password))
            return "Задайте пароль.";
        return null;
    }

    private static Task<int> LockAsync(AccessDbContext db, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlRawAsync(
            "SELECT pg_advisory_xact_lock(741098203165)",
            cancellationToken
        );

    private static void AddAudit(
        AccessDbContext db,
        AccessSession? session,
        string action,
        Guid? objectId,
        string result
    ) =>
        db.Audit.Add(
            new()
            {
                EmployeeId = session?.EmployeeId,
                Action = $"Employees.{action}",
                ObjectId = objectId,
                Result = result,
            }
        );
}
