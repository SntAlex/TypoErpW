using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TypoErp.Application.Access;

namespace TypoErp.Infrastructure.Access;

internal sealed class FirstAdministratorSetup(AccessDbContext db, UserManager<Employee> users)
    : IFirstAdministratorSetup
{
    public async Task<AdministratorSetupResult> CreateAsync(
        string login,
        string password,
        CancellationToken cancellationToken = default
    )
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Serialize bootstrap across processes; released automatically on commit/rollback.
        await db.Database.ExecuteSqlRawAsync(
            "SELECT pg_advisory_xact_lock(741098203165)",
            cancellationToken
        );
        if (
            await db.Users.AnyAsync(cancellationToken)
            || await db.Audit.AnyAsync(
                x => x.Action == "FirstAdministratorSetup" && x.Result == "Created",
                cancellationToken
            )
        )
            return await RejectAsync(
                "AlreadyInitialized",
                ["Первоначальная настройка уже выполнена или сотрудники уже существуют."],
                cancellationToken
            );

        if (
            string.IsNullOrWhiteSpace(login)
            || login.Length > 256
            || login != login.Trim()
            || login.Any(char.IsControl)
        )
            return await RejectAsync(
                "InvalidInput",
                ["Задайте логин до 256 символов без управляющих символов и пробелов по краям."],
                cancellationToken
            );
        string? normalizedLogin;
        try
        {
            normalizedLogin = users.NormalizeName(login);
        }
        catch (ArgumentException)
        {
            return await RejectAsync(
                "InvalidInput",
                ["Логин содержит символы, которые не поддерживаются нормализацией Identity."],
                cancellationToken
            );
        }
        if (normalizedLogin?.Length > 256)
            return await RejectAsync(
                "InvalidInput",
                ["Логин после нормализации Identity должен содержать не более 256 символов."],
                cancellationToken
            );
        if (string.IsNullOrEmpty(password))
            return await RejectAsync("InvalidInput", ["Задайте пароль."], cancellationToken);

        var employee = new Employee { UserName = login, IsAdministrator = true };
        var result = await users.CreateAsync(employee, password);
        if (!result.Succeeded)
            return await RejectAsync(
                "InvalidInput",
                result.Errors.Select(x => x.Description).ToArray(),
                cancellationToken
            );

        db.Audit.Add(
            new()
            {
                EmployeeId = employee.Id,
                ObjectId = employee.Id,
                Action = "FirstAdministratorSetup",
                Result = "Created",
            }
        );
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(true, []);
    }

    private async Task<AdministratorSetupResult> RejectAsync(
        string result,
        IReadOnlyList<string> errors,
        CancellationToken cancellationToken
    )
    {
        db.Audit.Add(new() { Action = "FirstAdministratorSetup", Result = result });
        await db.SaveChangesAsync(cancellationToken);
        await db.Database.CurrentTransaction!.CommitAsync(cancellationToken);
        return new(false, errors);
    }
}
