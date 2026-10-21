using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using TypoErp.Application.Access;
using TypoErp.Infrastructure.Access;
using TypoErp.Web.Access;

namespace TypoErp.Tests;

[Trait("Category", "Integration")]
[Collection("AccessDatabase")]
public sealed class EmployeeAccessTests(AccessDatabaseFixture fixture)
    : IClassFixture<AccessDatabaseFixture>
{
    private async Task<AccessSession> SeedAsync(bool administrator = false)
    {
        await using var services = fixture.CreateServices();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        await db.Audit.ExecuteDeleteAsync();
        await db.Users.ExecuteDeleteAsync();
        var employee = new Employee { UserName = "Сотрудник", IsAdministrator = administrator };
        Assert.True(
            (
                await scope
                    .ServiceProvider.GetRequiredService<UserManager<Employee>>()
                    .CreateAsync(employee, "Test-only!Access42")
            ).Succeeded
        );
        return new(employee.Id, employee.SecurityStamp!, DateTimeOffset.UtcNow.AddHours(1));
    }

    public static IEnumerable<object[]> Permissions =>
        Enum.GetValues<EmployeePermission>().Select(x => new object[] { x });

    [Theory]
    [MemberData(nameof(Permissions))]
    public async Task PermissionGrantsOnlyItsActionAndRevocationIsImmediate(
        EmployeePermission permission
    )
    {
        var session = await SeedAsync();
        await using var services = fixture.CreateServices();
        // Retain both this service and an unrelated tracked context to expose stale caching.
        var access = services.GetRequiredService<IEmployeeAccess>();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        await db.Users.SingleAsync();
        var objectId = Guid.NewGuid();
        Assert.False(await access.CheckAsync(session, permission, objectId));
        var manager = scope.ServiceProvider.GetRequiredService<UserManager<Employee>>();
        var employee = await db.Users.SingleAsync();
        Assert.True(
            (
                await manager.AddClaimAsync(
                    employee,
                    new("typoerp:permission", permission.ToString())
                )
            ).Succeeded
        );
        foreach (var action in Enum.GetValues<EmployeePermission>())
            Assert.Equal(action == permission, await access.CheckAsync(session, action, objectId));
        Assert.True(
            (
                await manager.RemoveClaimAsync(
                    employee,
                    new("typoerp:permission", permission.ToString())
                )
            ).Succeeded
        );
        Assert.False(await access.CheckAsync(session, permission, objectId));
        var audit = await db.Audit.OrderBy(x => x.OccurredAt).ToListAsync();
        Assert.Equal(8, audit.Count);
        Assert.All(
            audit,
            entry =>
            {
                Assert.Equal(session.EmployeeId, entry.EmployeeId);
                Assert.Equal(objectId, entry.ObjectId);
                Assert.StartsWith("Access.", entry.Action);
                Assert.InRange(
                    entry.OccurredAt,
                    DateTimeOffset.UtcNow.AddMinutes(-1),
                    DateTimeOffset.UtcNow
                );
            }
        );
        Assert.Equal("Denied", audit[0].Result);
        Assert.Equal("Denied", audit[^1].Result);
        Assert.Single(audit, x => x.Result == "Allowed");
    }

    [Fact]
    public async Task AdministratorHasAllActionsButUnknownPermissionIsDenied()
    {
        var session = await SeedAsync(true);
        await using var services = fixture.CreateServices();
        var access = services.GetRequiredService<IEmployeeAccess>();
        foreach (var permission in Enum.GetValues<EmployeePermission>())
            Assert.True(await access.CheckAsync(session, permission));
        Assert.False(await access.CheckAsync(session, (EmployeePermission)999));
        await using var scope = services.CreateAsyncScope();
        var audit = await scope
            .ServiceProvider.GetRequiredService<AccessDbContext>()
            .Audit.SingleAsync(x => x.Action == "Access.Unknown");
        Assert.Equal("Denied", audit.Result);
    }

    [Theory]
    [InlineData("disable")]
    [InlineData("delete")]
    [InlineData("stamp")]
    [InlineData("demote")]
    public async Task CurrentEmployeeStateRevokesAdministratorAccess(string change)
    {
        var session = await SeedAsync(true);
        await using var services = fixture.CreateServices();
        var access = services.GetRequiredService<IEmployeeAccess>();
        Assert.True(await access.CheckAsync(session, EmployeePermission.ManageEmployees));
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
            if (change == "delete")
                await db.Users.ExecuteDeleteAsync();
            else if (change == "disable")
                await db.Users.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsEnabled, false));
            else if (change == "demote")
                await db.Users.ExecuteUpdateAsync(s =>
                    s.SetProperty(x => x.IsAdministrator, false)
                );
            else
                await db.Users.ExecuteUpdateAsync(s =>
                    s.SetProperty(x => x.SecurityStamp, "changed")
                );
        }
        Assert.False(await access.CheckAsync(session, EmployeePermission.ManageEmployees));
        await using var auditScope = services.CreateAsyncScope();
        Assert.Equal(
            2,
            await auditScope
                .ServiceProvider.GetRequiredService<AccessDbContext>()
                .Audit.CountAsync()
        );
    }

    [Theory]
    [InlineData("anonymous")]
    [InlineData("expired")]
    [InlineData("wrong-stamp")]
    [InlineData("empty-stamp")]
    public async Task InvalidSessionCannotUseAdministratorRights(string change)
    {
        AccessSession? session = await SeedAsync(true);
        session = change switch
        {
            "anonymous" => null,
            "expired" => session with { ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1) },
            "wrong-stamp" => session with { SecurityStamp = "forged" },
            _ => session with { SecurityStamp = "" },
        };
        await using var services = fixture.CreateServices();
        Assert.False(
            await services
                .GetRequiredService<IEmployeeAccess>()
                .CheckAsync(session, EmployeePermission.View)
        );
        await using var scope = services.CreateAsyncScope();
        Assert.Equal(
            "Denied",
            (
                await scope
                    .ServiceProvider.GetRequiredService<AccessDbContext>()
                    .Audit.SingleAsync()
            ).Result
        );
    }

    [Fact]
    public async Task AuditFailureCannotReturnPermission()
    {
        var session = await SeedAsync(true);
        await using var services = fixture.CreateServices(new RejectAccessAuditInterceptor());
        await Assert.ThrowsAsync<IOException>(() =>
            services
                .GetRequiredService<IEmployeeAccess>()
                .CheckAsync(session, EmployeePermission.View)
        );
        await using var healthy = fixture.CreateServices();
        await using var scope = healthy.CreateAsyncScope();
        Assert.Empty(
            await scope.ServiceProvider.GetRequiredService<AccessDbContext>().Audit.ToListAsync()
        );
    }

    [Theory]
    [InlineData("9223372036854775807")]
    [InlineData("-9223372036854775808")]
    [InlineData("invalid")]
    public void MalformedExpiryCannotCreateAccessSession(string expiry)
    {
        var principal = new ClaimsPrincipal(
            new ClaimsIdentity(
                [
                    new(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
                    new("typoerp:security-stamp", "stamp"),
                    new("typoerp:expires", expiry),
                ],
                "Cookies"
            )
        );
        Assert.Null(SessionPrincipal.GetAccessSession(principal));
    }

    private sealed class RejectAccessAuditInterceptor : SaveChangesInterceptor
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
                    .Any(x => x.Entity.Action.StartsWith("Access."))
            )
                throw new IOException("Внедрённый сбой аудита доступа.");
            return ValueTask.FromResult(result);
        }
    }
}
