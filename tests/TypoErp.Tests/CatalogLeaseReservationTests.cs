using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Infrastructure.Access;

namespace TypoErp.Tests;

[Trait("Category", "Integration")]
[Collection("AccessDatabase")]
public sealed partial class CatalogLeaseReservationTests(AccessDatabaseFixture fixture)
    : IClassFixture<AccessDatabaseFixture>
{
    private const string Password = "Test-only!Lease42";

    private async Task<AccessSession> SeedAsync()
    {
        await using var services = fixture.CreateServices();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        await db.CatalogLeaseReservations.ExecuteUpdateAsync(s =>
            s.SetProperty(x => x.EmployeeId, (Guid?)null)
                .SetProperty(x => x.ReservationId, (Guid?)null)
                .SetProperty(x => x.AcquiredAt, (DateTimeOffset?)null)
                .SetProperty(x => x.HeartbeatAt, (DateTimeOffset?)null)
                .SetProperty(x => x.ExpiresAt, (DateTimeOffset?)null)
                .SetProperty(x => x.Generation, 0)
        );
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

    private static async Task<AccessSession> EmployeeAsync(
        ServiceProvider services,
        AccessSession admin,
        params EmployeePermission[] permissions
    )
    {
        var login = "Работник" + Guid.NewGuid().ToString("N");
        Assert.True(
            (
                await services
                    .GetRequiredService<IEmployeeManagement>()
                    .CreateAsync(admin, new(login, true, permissions, Password))
            ).Succeeded
        );
        await using var scope = services.CreateAsyncScope();
        var session = await scope
            .ServiceProvider.GetRequiredService<IEmployeeAuthentication>()
            .AuthenticateAsync(login, Password);
        Assert.NotNull(session);
        return new(session.EmployeeId, session.SecurityStamp, admin.ExpiresAt);
    }

    private async Task<CatalogLeaseReservationRecord> ReadAsync()
    {
        await using var services = fixture.CreateServices();
        await using var scope = services.CreateAsyncScope();
        return await scope
            .ServiceProvider.GetRequiredService<AccessDbContext>()
            .CatalogLeaseReservations.AsNoTracking()
            .SingleAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForceRechecksAdministratorAfterRowWaitAndSupportsCancellation(bool cancel)
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var reserved = await leases.ReserveAsync(admin);
        var before = await ReadAsync();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db
            .CatalogLeaseReservations.FromSqlRaw(
                "SELECT * FROM access.\"CatalogLeaseReservations\" WHERE \"Id\" = 1 FOR UPDATE"
            )
            .SingleAsync();
        using var stop = new CancellationTokenSource();
        var pending = leases.ForceReleaseAsync(admin, reserved.State!.Generation, stop.Token);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (
            await db
                .Database.SqlQuery<int>(
                    $"SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE '%CatalogLeaseReservations%'"
                )
                .SingleAsync(deadline.Token) == 0
        )
        {
            await Task.Delay(10, deadline.Token);
            // The coordinator performs an administrator precheck before reaching the row lock.
            // Refresh PostgreSQL's transaction-local statistics snapshot while observing it.
            await db.Database.ExecuteSqlRawAsync("SELECT pg_stat_clear_snapshot()", deadline.Token);
        }
        if (cancel)
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        else
            await db.Users.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsAdministrator, false));
        await transaction.CommitAsync();
        if (!cancel)
            Assert.Equal(
                CatalogLeaseResultCode.Denied,
                (await pending.WaitAsync(TimeSpan.FromSeconds(10))).Code
            );
        EqualState(before, await ReadAsync());
        Assert.Equal(
            cancel ? 0 : 1,
            await db.Audit.CountAsync(x => x.Action == "CatalogLease.ForceRelease")
        );
    }

    [Theory]
    [InlineData("anonymous")]
    [InlineData("expired")]
    [InlineData("stamp")]
    [InlineData("disabled")]
    [InlineData("deleted")]
    [InlineData("demoted")]
    [InlineData("manager")]
    public async Task ForceReleaseChecksCurrentAdministratorAndSession(string refusal)
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var reserved = await leases.ReserveAsync(admin);
        AccessSession? actor = admin;
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        switch (refusal)
        {
            case "anonymous":
                actor = null;
                break;
            case "expired":
                actor = admin with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) };
                break;
            case "stamp":
                actor = admin with { SecurityStamp = "old" };
                break;
            case "disabled":
                await db.Users.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsEnabled, false));
                break;
            case "deleted":
                await db.Users.ExecuteDeleteAsync();
                break;
            case "demoted":
                await db.Users.ExecuteUpdateAsync(s =>
                    s.SetProperty(x => x.IsAdministrator, false)
                );
                break;
            case "manager":
                actor = await EmployeeAsync(services, admin, Enum.GetValues<EmployeePermission>());
                break;
        }
        var before = await ReadAsync();
        Assert.Equal(
            CatalogLeaseResultCode.Denied,
            (await leases.ForceReleaseAsync(actor, reserved.State!.Generation)).Code
        );
        EqualState(before, await ReadAsync());
        var audit = await db.Audit.SingleAsync(x => x.Action == "CatalogLease.ForceRelease");
        Assert.Equal("Denied", audit.Result);
        Assert.Equal(actor?.EmployeeId, audit.EmployeeId);
    }

    [Fact]
    public async Task ForceReleaseInvalidatesOldTokenAndStaleCommandCannotReleaseNewGeneration()
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var employee = await EmployeeAsync(services, admin, EmployeePermission.Edit);
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var old = await leases.ReserveAsync(employee);
        var released = await leases.ForceReleaseAsync(admin, old.State!.Generation);
        Assert.Equal(CatalogLeaseResultCode.Released, released.Code);
        Assert.Null(released.State!.EmployeeId);
        Assert.Equal(old.State.Generation, released.State.Generation);
        var next = await leases.ReserveAsync(admin);
        Assert.True(next.Succeeded);
        Assert.True(next.Token!.Generation > old.Token!.Generation);
        Assert.Equal(
            CatalogLeaseResultCode.LeaseLost,
            (await leases.RenewAsync(employee, old.Token)).Code
        );
        Assert.Equal(
            CatalogLeaseResultCode.LeaseLost,
            (await leases.ReleaseAsync(employee, old.Token)).Code
        );
        var before = await ReadAsync();
        Assert.Equal(
            CatalogLeaseResultCode.LeaseLost,
            (await leases.ForceReleaseAsync(admin, old.State.Generation)).Code
        );
        EqualState(before, await ReadAsync());
        await using var scope = services.CreateAsyncScope();
        var audit = await scope
            .ServiceProvider.GetRequiredService<AccessDbContext>()
            .Audit.SingleAsync(x =>
                x.Action == "CatalogLease.ForceRelease" && x.Result == "Released"
            );
        Assert.Equal(admin.EmployeeId, audit.EmployeeId);
        Assert.Equal(old.Token.ReservationId, audit.ObjectId);
    }

    [Fact]
    public async Task ConcurrentForceCommandsReleaseOnlyOnceAndDoNotRegressGeneration()
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var old = await leases.ReserveAsync(admin);
        var results = await Task.WhenAll(
            Enumerable
                .Range(0, 8)
                .Select(_ => leases.ForceReleaseAsync(admin, old.State!.Generation))
        );
        Assert.Single(results, x => x.Code == CatalogLeaseResultCode.Released);
        Assert.Equal(7, results.Count(x => x.Code == CatalogLeaseResultCode.LeaseLost));
        Assert.Equal(old.State!.Generation, (await ReadAsync()).Generation);
    }

    [Fact]
    public async Task PageClientRenewsInPostgreSqlThenStopsAfterCurrentPermissionIsRevoked()
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var employee = await EmployeeAsync(services, admin, EmployeePermission.Edit);
        using var updates = new SemaphoreSlim(0);
        await using var client = new TypoErp.Web.Catalog.CatalogLeaseClient(
            services.GetRequiredService<ICatalogLeaseReservations>(),
            () => Task.FromResult<AccessSession?>(employee),
            TimeSpan.FromMilliseconds(50),
            Microsoft
                .Extensions
                .Logging
                .Abstractions
                .NullLogger<TypoErp.Web.Catalog.CatalogLeaseClient>
                .Instance,
            () =>
            {
                updates.Release();
                return Task.CompletedTask;
            },
            new ReservationOnlySynchronization(
                services.GetRequiredService<ICatalogLeaseReservations>()
            )
        );
        await client.ReserveAsync();
        Assert.NotNull(client.Token);
        var reservation = client.Token;
        Assert.True(await updates.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(reservation, client.Token);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        Assert.True(
            await db.Audit.AnyAsync(x => x.Action == "CatalogLease.Renew" && x.Result == "Renewed")
        );
        await db.UserClaims.Where(x => x.UserId == employee.EmployeeId).ExecuteDeleteAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (client.Message != new CatalogLeaseResult(CatalogLeaseResultCode.Denied).Message)
            await updates.WaitAsync(deadline.Token);
        Assert.Contains("Нет доступа", client.Message);
        var denied = await db.Audit.CountAsync(x =>
            x.Action == "CatalogLease.Renew" && x.Result == "Denied"
        );
        Assert.Equal(1, denied);
        await Task.Delay(150);
        Assert.Equal(
            denied,
            await db.Audit.CountAsync(x => x.Action == "CatalogLease.Renew" && x.Result == "Denied")
        );
        // Losing a modifying permission does not permit takeover before the persisted TTL.
        Assert.Equal(
            CatalogLeaseResultCode.Busy,
            (
                await services.GetRequiredService<ICatalogLeaseReservations>().ReserveAsync(admin)
            ).Code
        );
        Assert.Equal(reservation, client.Token);
        await client.ReleaseAsync();
        Assert.Null(client.Token);
        Assert.True(
            await db.Audit.AnyAsync(x =>
                x.Action == "CatalogLease.Release" && x.Result == "Released"
            )
        );
    }

    private static void EqualState(
        CatalogLeaseReservationRecord expected,
        CatalogLeaseReservationRecord actual
    ) => Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(actual));

    [Fact]
    public async Task LifecyclePersistsAcrossProvidersAndUsesConfiguredTimeoutAndAtomicAudit()
    {
        var admin = await SeedAsync();
        CatalogLeaseResult reserved;
        await using (
            var first = fixture.CreateServices(configureLease: o =>
            {
                o.LeaseTimeoutSeconds = 90;
                o.HeartbeatIntervalSeconds = 10;
            })
        )
        {
            reserved = await first
                .GetRequiredService<ICatalogLeaseReservations>()
                .ReserveAsync(admin);
            Assert.True(reserved.Succeeded);
            Assert.Equal(CatalogLeaseResultCode.Reserved, reserved.Code);
            Assert.Equal(
                TimeSpan.FromSeconds(90),
                reserved.State!.ExpiresAt - reserved.State.HeartbeatAt
            );
            Assert.Equal(reserved.State.AcquiredAt, reserved.State.HeartbeatAt);
            Assert.Equal(1, reserved.Token!.Generation);
            Assert.Contains("синхронизации", reserved.Message);
        }
        await using var second = fixture.CreateServices();
        var leases = second.GetRequiredService<ICatalogLeaseReservations>();
        var renewed = await leases.RenewAsync(admin, reserved.Token!);
        Assert.Equal(CatalogLeaseResultCode.Renewed, renewed.Code);
        Assert.Equal(reserved.Token, renewed.Token);
        Assert.Equal(reserved.State!.AcquiredAt, renewed.State!.AcquiredAt);
        Assert.Equal(
            TimeSpan.FromSeconds(300),
            renewed.State.ExpiresAt - renewed.State.HeartbeatAt
        );
        Assert.True(renewed.State.HeartbeatAt >= reserved.State.HeartbeatAt);
        Assert.True(renewed.State.ExpiresAt > reserved.State.ExpiresAt);
        var busy = await leases.ReserveAsync(admin);
        Assert.Equal(CatalogLeaseResultCode.Busy, busy.Code);
        Assert.Null(busy.Token);
        var released = await leases.ReleaseAsync(admin, reserved.Token!);
        Assert.Equal(CatalogLeaseResultCode.Released, released.Code);
        var state = await ReadAsync();
        Assert.Null(state.EmployeeId);
        Assert.Null(state.ReservationId);
        Assert.Null(state.AcquiredAt);
        Assert.Null(state.HeartbeatAt);
        Assert.Null(state.ExpiresAt);
        Assert.Equal(reserved.Token!.Generation, state.Generation);
        await using var scope = second.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        var audit = await db.Audit.Where(x => x.Action.StartsWith("CatalogLease.")).ToListAsync();
        Assert.Equal(4, audit.Count);
        Assert.All(audit, a => Assert.Equal(admin.EmployeeId, a.EmployeeId));
        Assert.Equal(
            reserved.State.AcquiredAt,
            audit.Single(x => x.Result == "Reserved").OccurredAt
        );
        Assert.All(
            audit.Where(a => a.Result != "Busy"),
            a => Assert.Equal(reserved.Token.ReservationId, a.ObjectId)
        );
        var serialized = JsonSerializer.Serialize(audit);
        Assert.DoesNotContain(Password, serialized);
        Assert.DoesNotContain(admin.SecurityStamp, serialized);
    }

    [Fact]
    public async Task ConcurrentReservationsHaveExactlyOneWinnerAndNeverReissueItsToken()
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var employee = await EmployeeAsync(services, admin, EmployeePermission.Edit);
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var results = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(i => leases.ReserveAsync(i % 2 == 0 ? admin : employee))
        );
        var winner = Assert.Single(results, r => r.Succeeded);
        Assert.Equal(7, results.Count(r => r.Code == CatalogLeaseResultCode.Busy));
        Assert.All(results.Where(r => !r.Succeeded), r => Assert.Null(r.Token));
        var state = await ReadAsync();
        Assert.Equal(1, state.Generation);
        Assert.Equal(winner.Token!.EmployeeId, state.EmployeeId);
        Assert.Equal(winner.Token.ReservationId, state.ReservationId);
    }

    [Theory]
    [InlineData(EmployeePermission.Create)]
    [InlineData(EmployeePermission.Edit)]
    [InlineData(EmployeePermission.Delete)]
    [InlineData(EmployeePermission.Synchronize)]
    public async Task EachCatalogWritePermissionCanReserveWithoutView(EmployeePermission permission)
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var employee = await EmployeeAsync(services, admin, permission);
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var reserved = await leases.ReserveAsync(employee);
        Assert.True(reserved.Succeeded);
        Assert.True((await leases.RenewAsync(employee, reserved.Token!)).Succeeded);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(EmployeePermission.View)]
    [InlineData(EmployeePermission.ManageEmployees)]
    public async Task NonCatalogRightsCannotReserve(EmployeePermission? permission)
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var employee = await EmployeeAsync(
            services,
            admin,
            permission.HasValue ? [permission.Value] : []
        );
        var result = await services
            .GetRequiredService<ICatalogLeaseReservations>()
            .ReserveAsync(employee);
        Assert.Equal(CatalogLeaseResultCode.Denied, result.Code);
        Assert.Null(result.Token);
        Assert.Null(result.State);
        Assert.Null((await ReadAsync()).EmployeeId);
    }

    [Theory]
    [InlineData("anonymous")]
    [InlineData("expired")]
    [InlineData("stamp")]
    [InlineData("disabled")]
    [InlineData("deleted")]
    public async Task InvalidSessionCannotReserveRenewOrRelease(string change)
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var reserved = await leases.ReserveAsync(admin);
        var before = await ReadAsync();
        AccessSession? session = change switch
        {
            "anonymous" => null,
            "expired" => admin with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) },
            "stamp" => admin with { SecurityStamp = "old" },
            _ => admin,
        };
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
            if (change == "disabled")
                await db.Users.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsEnabled, false));
            if (change == "deleted")
                await db.Users.ExecuteDeleteAsync();
        }
        Assert.Equal(CatalogLeaseResultCode.Denied, (await leases.ReserveAsync(session)).Code);
        Assert.Equal(
            CatalogLeaseResultCode.Denied,
            (await leases.RenewAsync(session, reserved.Token!)).Code
        );
        Assert.Equal(
            CatalogLeaseResultCode.Denied,
            (await leases.ReleaseAsync(session, reserved.Token!)).Code
        );
        EqualState(before, await ReadAsync());
        await using var verify = services.CreateAsyncScope();
        Assert.Equal(
            3,
            await verify
                .ServiceProvider.GetRequiredService<AccessDbContext>()
                .Audit.CountAsync(x => x.Action.StartsWith("CatalogLease.") && x.Result == "Denied")
        );
    }

    [Theory]
    [InlineData("generation")]
    [InlineData("id")]
    [InlineData("employee")]
    [InlineData("other-session")]
    public async Task WrongTokenCannotRenewOrReleaseEvenForAdministrator(string change)
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var employee = await EmployeeAsync(services, admin, EmployeePermission.Create);
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var reserved = await leases.ReserveAsync(employee);
        var before = await ReadAsync();
        var token = change switch
        {
            "generation" => reserved.Token! with { Generation = reserved.Token.Generation + 1 },
            "id" => reserved.Token! with { ReservationId = Guid.NewGuid() },
            "employee" => reserved.Token! with { EmployeeId = admin.EmployeeId },
            _ => reserved.Token!,
        };
        var caller = change == "other-session" ? admin : employee;
        Assert.Equal(
            CatalogLeaseResultCode.LeaseLost,
            (await leases.RenewAsync(caller, token)).Code
        );
        Assert.Equal(
            CatalogLeaseResultCode.LeaseLost,
            (await leases.ReleaseAsync(caller, token)).Code
        );
        EqualState(before, await ReadAsync());
    }

    [Fact]
    public async Task ReleasedAndExpiredTokensCannotReviveOrReleaseANewerGeneration()
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var first = await leases.ReserveAsync(admin);
        Assert.True((await leases.ReleaseAsync(admin, first.Token!)).Succeeded);
        var second = await leases.ReserveAsync(admin);
        Assert.True(second.Succeeded);
        Assert.Equal(first.Token!.Generation + 1, second.Token!.Generation);
        Assert.NotEqual(first.Token.ReservationId, second.Token.ReservationId);
        Assert.Equal(
            CatalogLeaseResultCode.LeaseLost,
            (await leases.RenewAsync(admin, first.Token)).Code
        );
        Assert.Equal(
            CatalogLeaseResultCode.LeaseLost,
            (await leases.ReleaseAsync(admin, first.Token)).Code
        );
        await using (var scope = services.CreateAsyncScope())
            await scope
                .ServiceProvider.GetRequiredService<AccessDbContext>()
                .Database.ExecuteSqlRawAsync(
                    "UPDATE access.\"CatalogLeaseReservations\" SET \"AcquiredAt\" = clock_timestamp() - interval '3 minutes', \"HeartbeatAt\" = clock_timestamp() - interval '2 minutes', \"ExpiresAt\" = clock_timestamp() - interval '1 minute'"
                );
        Assert.Equal(
            CatalogLeaseResultCode.LeaseLost,
            (await leases.RenewAsync(admin, second.Token)).Code
        );
        Assert.Equal(
            CatalogLeaseResultCode.LeaseLost,
            (await leases.ReleaseAsync(admin, second.Token)).Code
        );
        var third = await leases.ReserveAsync(admin);
        Assert.True(third.Succeeded);
        Assert.Equal(second.Token.Generation + 1, third.Token!.Generation);
        Assert.NotEqual(second.Token.ReservationId, third.Token.ReservationId);
        var before = await ReadAsync();
        Assert.Equal(
            CatalogLeaseResultCode.LeaseLost,
            (await leases.RenewAsync(admin, second.Token)).Code
        );
        Assert.Equal(
            CatalogLeaseResultCode.LeaseLost,
            (await leases.ReleaseAsync(admin, second.Token)).Code
        );
        EqualState(before, await ReadAsync());
    }

    [Fact]
    public async Task RevokedCatalogRightsPreventHeartbeatButOwnerCanReturnReservation()
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var employee = await EmployeeAsync(services, admin, EmployeePermission.Edit);
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var reserved = await leases.ReserveAsync(employee);
        await using (var scope = services.CreateAsyncScope())
            await scope
                .ServiceProvider.GetRequiredService<AccessDbContext>()
                .UserClaims.Where(x => x.UserId == employee.EmployeeId)
                .ExecuteDeleteAsync();
        Assert.Equal(
            CatalogLeaseResultCode.Denied,
            (await leases.RenewAsync(employee, reserved.Token!)).Code
        );
        Assert.Equal(
            CatalogLeaseResultCode.Released,
            (await leases.ReleaseAsync(employee, reserved.Token!)).Code
        );
        Assert.True((await leases.ReserveAsync(admin)).Succeeded);
    }

    [Theory]
    [InlineData("Reserve")]
    [InlineData("Renew")]
    [InlineData("Release")]
    [InlineData("ForceRelease")]
    public async Task AuditFailureRollsBackReservationMutation(string action)
    {
        var admin = await SeedAsync();
        await using var healthy = fixture.CreateServices();
        CatalogLeaseToken? token = null;
        if (action != "Reserve")
            token = (
                await healthy.GetRequiredService<ICatalogLeaseReservations>().ReserveAsync(admin)
            ).Token;
        var before = await ReadAsync();
        await using var failing = fixture.CreateServices(new RejectLeaseAudit());
        var leases = failing.GetRequiredService<ICatalogLeaseReservations>();
        await Assert.ThrowsAsync<IOException>(() =>
            action switch
            {
                "Reserve" => leases.ReserveAsync(admin),
                "Renew" => leases.RenewAsync(admin, token!),
                "ForceRelease" => leases.ForceReleaseAsync(admin, token!.Generation),
                _ => leases.ReleaseAsync(admin, token!),
            }
        );
        EqualState(before, await ReadAsync());
        await using var scope = healthy.CreateAsyncScope();
        Assert.False(
            await scope
                .ServiceProvider.GetRequiredService<AccessDbContext>()
                .Audit.AnyAsync(x => x.Action == "CatalogLease." + action)
        );
    }

    [Fact]
    public async Task AcquisitionUsesDatabaseTimeAfterWaitingForTheRow()
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var employee = await EmployeeAsync(services, admin, EmployeePermission.Synchronize);
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var previous = await leases.ReserveAsync(admin);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db
            .CatalogLeaseReservations.FromSqlRaw(
                "SELECT * FROM access.\"CatalogLeaseReservations\" WHERE \"Id\" = 1 FOR UPDATE"
            )
            .SingleAsync();
        var pending = leases.ReserveAsync(employee);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        var waiting = false;
        while (DateTimeOffset.UtcNow < deadline)
        {
            waiting =
                await db
                    .Database.SqlQuery<int>(
                        $"SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE '%CatalogLeaseReservations%'"
                    )
                    .SingleAsync() > 0;
            if (waiting)
                break;
            await Task.Delay(10);
        }
        Assert.True(waiting, "Конкурирующий запрос должен ждать строку аренды.");
        await db.Database.ExecuteSqlRawAsync(
            "UPDATE access.\"CatalogLeaseReservations\" SET \"AcquiredAt\" = clock_timestamp() - interval '2 minutes', \"HeartbeatAt\" = clock_timestamp() - interval '1 minute', \"ExpiresAt\" = clock_timestamp()"
        );
        await transaction.CommitAsync();
        var acquired = await pending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(CatalogLeaseResultCode.Reserved, acquired.Code);
        Assert.Equal(previous.Token!.Generation + 1, acquired.Token!.Generation);
        Assert.Equal(employee.EmployeeId, acquired.Token.EmployeeId);
        Assert.Equal(
            CatalogLeaseResultCode.LeaseLost,
            (await leases.RenewAsync(admin, previous.Token)).Code
        );
    }

    [Theory]
    [InlineData("singleton")]
    [InlineData("generation")]
    [InlineData("partial")]
    [InlineData("time")]
    public async Task DatabaseRejectsInvalidReservationState(string kind)
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        Assert.True(
            (
                await services.GetRequiredService<ICatalogLeaseReservations>().ReserveAsync(admin)
            ).Succeeded
        );
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var row = await db.CatalogLeaseReservations.SingleAsync();
        switch (kind)
        {
            case "singleton":
                db.Add(new CatalogLeaseReservationRecord { Id = 2 });
                break;
            case "generation":
                row.Generation = -1;
                break;
            case "partial":
                row.EmployeeId = null;
                break;
            case "time":
                row.ExpiresAt = row.HeartbeatAt;
                break;
        }
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(
            PostgresErrorCodes.CheckViolation,
            Assert.IsType<PostgresException>(error.InnerException).SqlState
        );
    }

    [Fact]
    public async Task UpgradePreservesExistingEmployeesAndSeedsExactlyOneFreeReservation()
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        var initial = (await db.Database.GetAppliedMigrationsAsync()).First();
        await db.GetService<IMigrator>().MigrateAsync(initial);
        Assert.Equal(1, await db.Users.CountAsync());
        var auditCount = await db.Audit.CountAsync();
        await db.Database.MigrateAsync();
        Assert.Equal(admin.EmployeeId, (await db.Users.SingleAsync()).Id);
        Assert.Equal(auditCount, await db.Audit.CountAsync());
        var row = await db.CatalogLeaseReservations.SingleAsync();
        Assert.Equal(0, row.Generation);
        Assert.Null(row.EmployeeId);
        Assert.Null(row.ReservationId);
        Assert.False(db.Database.HasPendingModelChanges());
    }

    private sealed class RejectLeaseAudit : SaveChangesInterceptor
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
                    .Any(x => x.Entity.Action.StartsWith("CatalogLease."))
            )
                throw new IOException("Внедрённый сбой аудита аренды.");
            return ValueTask.FromResult(result);
        }
    }
}
