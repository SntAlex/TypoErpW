using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using TypoErp.Application.Access;
using TypoErp.Infrastructure.Access;

namespace TypoErp.Tests;

[Trait("Category", "Integration")]
[Collection("AccessDatabase")]
public sealed class EmployeeManagementTests(AccessDatabaseFixture fixture)
    : IClassFixture<AccessDatabaseFixture>
{
    private const string Password = "Test-only!Employee42";

    private static EmployeeInput Input(
        string login = "Сотрудник",
        params EmployeePermission[] permissions
    ) => new(login, true, permissions, Password);

    private async Task<AccessSession> SeedAsync()
    {
        await using var services = fixture.CreateServices();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        await db.Audit.ExecuteDeleteAsync();
        await db.Users.ExecuteDeleteAsync();
        Assert.True(
            (
                await scope
                    .ServiceProvider.GetRequiredService<IFirstAdministratorSetup>()
                    .CreateAsync("Администратор", Password)
            ).Succeeded
        );
        var admin = await db.Users.SingleAsync();
        return new(admin.Id, admin.SecurityStamp!, DateTimeOffset.UtcNow.AddHours(1));
    }

    private async Task<EmployeeSession?> AuthenticateAsync(string login, string password)
    {
        await using var services = fixture.CreateServices();
        await using var scope = services.CreateAsyncScope();
        return await scope
            .ServiceProvider.GetRequiredService<IEmployeeAuthentication>()
            .AuthenticateAsync(login, password);
    }

    private static async Task<EmployeeDetails> DetailsAsync(
        IEmployeeManagement management,
        AccessSession session,
        Guid id
    ) => (await management.ListAsync(session)).Items.Single(x => x.Id == id);

    [Fact]
    public async Task LifecyclePersistsRightsPasswordRevocationAndAudit()
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var management = services.GetRequiredService<IEmployeeManagement>();
        var created = await management.CreateAsync(
            admin,
            Input("Оператор", EmployeePermission.View, EmployeePermission.Edit)
        );
        Assert.True(created.Succeeded);
        var login = await AuthenticateAsync("Оператор", Password);
        Assert.NotNull(login);
        var session = new AccessSession(login.EmployeeId, login.SecurityStamp, admin.ExpiresAt);
        var access = services.GetRequiredService<IEmployeeAccess>();
        Assert.True(await access.CheckAsync(session, EmployeePermission.Edit));
        var employee = await DetailsAsync(management, admin, created.EmployeeId!.Value);
        Assert.False(employee.IsAdministrator);
        Assert.Equal(
            new[] { EmployeePermission.View, EmployeePermission.Edit },
            employee.Permissions
        );
        Assert.True(
            (
                await management.UpdateAsync(
                    admin,
                    employee.Id,
                    employee.Version,
                    new("Оператор", true, [EmployeePermission.Create])
                )
            ).Succeeded
        );
        Assert.False(await access.CheckAsync(session, EmployeePermission.Edit));
        Assert.True(await access.CheckAsync(session, EmployeePermission.Create));
        employee = await DetailsAsync(management, admin, employee.Id);
        Assert.True(
            (
                await management.UpdateAsync(
                    admin,
                    employee.Id,
                    employee.Version,
                    new("Оператор", false, [EmployeePermission.Create])
                )
            ).Succeeded
        );
        Assert.False(await access.CheckAsync(session, EmployeePermission.Create));
        Assert.Null(await AuthenticateAsync("Оператор", Password));
        employee = await DetailsAsync(management, admin, employee.Id);
        Assert.True(
            (
                await management.UpdateAsync(
                    admin,
                    employee.Id,
                    employee.Version,
                    new("Новый логин", true, [EmployeePermission.View], "New-test!Password42")
                )
            ).Succeeded
        );
        await using (var authenticationScope = services.CreateAsyncScope())
            Assert.False(
                await authenticationScope
                    .ServiceProvider.GetRequiredService<IEmployeeAuthentication>()
                    .IsSessionValidAsync(session.EmployeeId, session.SecurityStamp)
            );
        Assert.Null(await AuthenticateAsync("Новый логин", Password));
        Assert.NotNull(await AuthenticateAsync("Новый логин", "New-test!Password42"));
        employee = await DetailsAsync(management, admin, employee.Id);
        Assert.True((await management.DeleteAsync(admin, employee.Id, employee.Version)).Succeeded);
        Assert.Null(await AuthenticateAsync("Новый логин", "New-test!Password42"));
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        Assert.Empty(await db.UserClaims.Where(x => x.UserId == employee.Id).ToListAsync());
        var audit = await db
            .Audit.Where(x => x.ObjectId == employee.Id && x.Action.StartsWith("Employees."))
            .ToListAsync();
        Assert.Equal(5, audit.Count);
        Assert.All(
            audit,
            entry =>
            {
                Assert.Equal(admin.EmployeeId, entry.EmployeeId);
                Assert.Equal("Succeeded", entry.Result);
                Assert.InRange(
                    entry.OccurredAt,
                    DateTimeOffset.UtcNow.AddMinutes(-2),
                    DateTimeOffset.UtcNow
                );
            }
        );
        Assert.DoesNotContain(audit, entry => entry.Result.Contains(Password));
    }

    [Theory]
    [InlineData("anonymous")]
    [InlineData("expired")]
    [InlineData("stamp")]
    [InlineData("disabled")]
    [InlineData("no-right")]
    public async Task EveryOperationRejectsInvalidOrRevokedAccess(string kind)
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var management = services.GetRequiredService<IEmployeeManagement>();
        var target = (await management.ListAsync(admin)).Items.Single();
        AccessSession? session = kind switch
        {
            "anonymous" => null,
            "expired" => admin with { ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1) },
            "stamp" => admin with { SecurityStamp = "old" },
            _ => admin,
        };
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
            if (kind == "disabled")
                await db.Users.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsEnabled, false));
            if (kind == "no-right")
                await db.Users.ExecuteUpdateAsync(s =>
                    s.SetProperty(x => x.IsAdministrator, false)
                );
        }
        Assert.False((await management.ListAsync(session)).Succeeded);
        Assert.False((await management.CreateAsync(session, Input())).Succeeded);
        Assert.False(
            (await management.UpdateAsync(session, target.Id, target.Version, Input())).Succeeded
        );
        Assert.False((await management.DeleteAsync(session, target.Id, target.Version)).Succeeded);
        await using var verify = services.CreateAsyncScope();
        var context = verify.ServiceProvider.GetRequiredService<AccessDbContext>();
        Assert.Equal("Администратор", (await context.Users.SingleAsync()).UserName);
        Assert.Equal(
            4,
            await context.Audit.CountAsync(x =>
                x.Action.StartsWith("Employees.") && x.Result == "Denied"
            )
        );
    }

    [Theory]
    [InlineData("length")]
    [InlineData("normalization")]
    [InlineData("unicode")]
    [InlineData("surrogate")]
    [InlineData("duplicate")]
    [InlineData("password")]
    [InlineData("permission")]
    public async Task InvalidCreateAndUpdateAreAuditedWithoutPartialChanges(string kind)
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var management = services.GetRequiredService<IEmployeeManagement>();
        var id = (await management.CreateAsync(admin, Input())).EmployeeId!.Value;
        var details = await DetailsAsync(management, admin, id);
        var invalid = kind switch
        {
            "length" => Input(new string('a', 257)),
            "normalization" => Input(new string('\u0958', 129)),
            "unicode" => Input("\uFFFE"),
            "surrogate" => Input("\uD800"),
            "duplicate" => Input("администратор"),
            "password" => Input("Другой") with { Password = "weak" },
            _ => Input("Другой", (EmployeePermission)999),
        };
        Assert.False((await management.CreateAsync(admin, invalid)).Succeeded);
        Assert.False((await management.UpdateAsync(admin, id, details.Version, invalid)).Succeeded);
        var after = await DetailsAsync(management, admin, id);
        Assert.Equal(details.Login, after.Login);
        Assert.Equal(details.Version, after.Version);
        await using var scope = services.CreateAsyncScope();
        var authentication = scope.ServiceProvider.GetRequiredService<IEmployeeAuthentication>();
        Assert.NotNull(await authentication.AuthenticateAsync("Сотрудник", Password));
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        Assert.Equal(2, await db.Users.CountAsync());
        Assert.Equal(
            2,
            await db.Audit.CountAsync(x =>
                x.Action.StartsWith("Employees.") && x.Result == "InvalidInput"
            )
        );
        Assert.True((await management.CreateAsync(admin, Input("Корректный"))).Succeeded);
    }

    [Fact]
    public async Task StaleAndConcurrentFormsCannotOverwriteOrDeleteNewerChanges()
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var management = services.GetRequiredService<IEmployeeManagement>();
        var id = (await management.CreateAsync(admin, Input())).EmployeeId!.Value;
        var details = await DetailsAsync(management, admin, id);
        var results = await Task.WhenAll(
            management.UpdateAsync(admin, id, details.Version, Input("Первый")),
            management.UpdateAsync(admin, id, details.Version, Input("Второй"))
        );
        Assert.Single(results, x => x.Succeeded);
        Assert.False((await management.DeleteAsync(admin, id, details.Version)).Succeeded);
        Assert.False(
            (
                await management.UpdateAsync(admin, Guid.NewGuid(), details.Version, Input())
            ).Succeeded
        );
        Assert.False(
            (await management.DeleteAsync(admin, Guid.NewGuid(), details.Version)).Succeeded
        );
    }

    public static IEnumerable<object[]> Permissions =>
        Enum.GetValues<EmployeePermission>().Select(x => new object[] { x });

    [Theory]
    [MemberData(nameof(Permissions))]
    public async Task ManagementAssignsAndRevokesEachPermissionInTheSameSession(
        EmployeePermission permission
    )
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var management = services.GetRequiredService<IEmployeeManagement>();
        var id = (await management.CreateAsync(admin, Input("Работник", permission, permission)))
            .EmployeeId!
            .Value;
        var login = await AuthenticateAsync("Работник", Password);
        var session = new AccessSession(id, login!.SecurityStamp, admin.ExpiresAt);
        var access = services.GetRequiredService<IEmployeeAccess>();
        foreach (var action in Enum.GetValues<EmployeePermission>())
            Assert.Equal(action == permission, await access.CheckAsync(session, action));
        var details = await DetailsAsync(management, admin, id);
        Assert.Single(details.Permissions);
        Assert.True(
            (
                await management.UpdateAsync(admin, id, details.Version, new("Работник", true, []))
            ).Succeeded
        );
        Assert.False(await access.CheckAsync(session, permission));
    }

    [Fact]
    public async Task ReenableDoesNotRestoreSessionAndEditingAdministratorPreservesItsRole()
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var management = services.GetRequiredService<IEmployeeManagement>();
        var id = (await management.CreateAsync(admin, Input())).EmployeeId!.Value;
        var login = await AuthenticateAsync("Сотрудник", Password);
        var details = await DetailsAsync(management, admin, id);
        Assert.True(
            (
                await management.UpdateAsync(
                    admin,
                    id,
                    details.Version,
                    new("Сотрудник", false, [])
                )
            ).Succeeded
        );
        details = await DetailsAsync(management, admin, id);
        Assert.True(
            (
                await management.UpdateAsync(admin, id, details.Version, new("Сотрудник", true, []))
            ).Succeeded
        );
        await using var scope = services.CreateAsyncScope();
        Assert.False(
            await scope
                .ServiceProvider.GetRequiredService<IEmployeeAuthentication>()
                .IsSessionValidAsync(id, login!.SecurityStamp)
        );
        Assert.NotNull(await AuthenticateAsync("Сотрудник", Password));
        var administrator = await DetailsAsync(management, admin, admin.EmployeeId);
        Assert.True(
            (
                await management.UpdateAsync(
                    admin,
                    administrator.Id,
                    administrator.Version,
                    new(administrator.Login, true, [])
                )
            ).Succeeded
        );
        Assert.True((await DetailsAsync(management, admin, admin.EmployeeId)).IsAdministrator);
        Assert.True(
            await services
                .GetRequiredService<IEmployeeAccess>()
                .CheckAsync(admin, EmployeePermission.Delete)
        );
    }

    [Theory]
    [InlineData("Create")]
    [InlineData("Update")]
    [InlineData("Delete")]
    public async Task AuditFailureRollsBackMutation(string action)
    {
        var admin = await SeedAsync();
        await using var healthy = fixture.CreateServices();
        var management = healthy.GetRequiredService<IEmployeeManagement>();
        var id = (await management.CreateAsync(admin, Input("Исходный", EmployeePermission.View)))
            .EmployeeId!
            .Value;
        var before = await DetailsAsync(management, admin, id);
        await using var failing = fixture.CreateServices(new RejectManagementAuditInterceptor());
        var broken = failing.GetRequiredService<IEmployeeManagement>();
        await Assert.ThrowsAsync<IOException>(() =>
            action switch
            {
                "Create" => broken.CreateAsync(admin, Input("Новый")),
                "Update" => broken.UpdateAsync(
                    admin,
                    id,
                    before.Version,
                    Input("Новый", EmployeePermission.Delete)
                ),
                _ => broken.DeleteAsync(admin, id, before.Version),
            }
        );
        var after = await DetailsAsync(management, admin, id);
        Assert.Equal(before.Login, after.Login);
        Assert.Equal(before.Version, after.Version);
        Assert.Equal(before.Permissions, after.Permissions);
        Assert.Equal(2, (await management.ListAsync(admin)).Items.Count);
    }

    [Fact]
    public async Task DelegatedManagementUsesCurrentRightsAndCanRevokeItself()
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var management = services.GetRequiredService<IEmployeeManagement>();
        var id = (
            await management.CreateAsync(admin, Input("Кадры", EmployeePermission.ManageEmployees))
        )
            .EmployeeId!
            .Value;
        await using var scope = services.CreateAsyncScope();
        var login = await scope
            .ServiceProvider.GetRequiredService<IEmployeeAuthentication>()
            .AuthenticateAsync("Кадры", Password);
        var session = new AccessSession(id, login!.SecurityStamp, admin.ExpiresAt);
        Assert.True((await management.ListAsync(session)).Succeeded);
        var details = await DetailsAsync(management, session, id);
        Assert.True(
            (
                await management.UpdateAsync(session, id, details.Version, new("Кадры", true, []))
            ).Succeeded
        );
        Assert.False((await management.CreateAsync(session, Input("Запрещённый"))).Succeeded);
        Assert.False((await management.ListAsync(session)).Succeeded);
    }

    [Fact]
    public async Task PaginationIsBoundedStableAndDoesNotReturnPasswordMaterial()
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
            db.Users.AddRange(
                Enumerable
                    .Range(0, 52)
                    .Select(i => new Employee
                    {
                        UserName = $"Работник{i:000}",
                        NormalizedUserName = $"РАБОТНИК{i:000}",
                        ConcurrencyStamp = Guid.NewGuid().ToString(),
                    })
            );
            await db.SaveChangesAsync();
        }
        var management = services.GetRequiredService<IEmployeeManagement>();
        var first = await management.ListAsync(admin);
        var second = await management.ListAsync(admin, 1);
        Assert.Equal(50, first.Items.Count);
        Assert.True(first.HasMore);
        Assert.Equal(3, second.Items.Count);
        Assert.False(second.HasMore);
        Assert.Empty(first.Items.Select(x => x.Id).Intersect(second.Items.Select(x => x.Id)));
        Assert.False((await management.ListAsync(admin, -1)).Succeeded);
        Assert.False((await management.ListAsync(admin, int.MaxValue)).Succeeded);
        Assert.DoesNotContain("Password", System.Text.Json.JsonSerializer.Serialize(first));
    }

    private sealed class RejectManagementAuditInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                eventData
                    .Context!.ChangeTracker.Entries<AccessAuditRecord>()
                    .Any(x => x.Entity.Action.StartsWith("Employees."))
            )
                throw new IOException("Внедрённый сбой аудита сотрудников.");
            return ValueTask.FromResult(result);
        }
    }
}
