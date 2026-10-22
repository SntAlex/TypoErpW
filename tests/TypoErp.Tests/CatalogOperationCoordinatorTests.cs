using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Infrastructure.Access;
using TypoErp.Web.Catalog;

namespace TypoErp.Tests;

public sealed partial class CatalogLeaseReservationTests
{
    private static TaskCompletionSource Signal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewAdministratorClientCanForceDuringActiveOperationAfterReserveAttempt(
        bool reserveFirst
    )
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var employee = await EmployeeAsync(services, admin, EmployeePermission.Edit);
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var operations = services.GetRequiredService<ICatalogOperations>();
        var token = (await leases.ReserveAsync(employee)).Token!;
        var entered = Signal();
        var cancelled = Signal();
        var finish = Signal();
        var running = operations.SynchronizeAsync(
            employee,
            token,
            async ct =>
            {
                using var registration = ct.Register(() => cancelled.TrySetResult());
                entered.SetResult();
                await finish.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        );
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await using var client = new CatalogLeaseClient(
            leases,
            () => Task.FromResult<AccessSession?>(admin),
            TimeSpan.FromHours(1),
            NullLogger<CatalogLeaseClient>.Instance,
            () => Task.CompletedTask,
            new ReservationOnlySynchronization(leases)
        );
        Task? force = null;
        try
        {
            if (reserveFirst)
                await client.ReserveAsync().WaitAsync(TimeSpan.FromSeconds(2));
            else
                await client.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Null(client.Token);
            Assert.Equal(employee.EmployeeId, client.State?.EmployeeId);
            Assert.False(running.IsCompleted);
            force = client.ForceReleaseAsync(client.State!.Generation);
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(force.IsCompleted);
            Assert.Equal(token.ReservationId, (await ReadAsync()).ReservationId);
            var another = await leases.ReserveAsync(admin).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(CatalogLeaseResultCode.Busy, another.Code);
            Assert.Null(another.Token);
        }
        finally
        {
            finish.TrySetResult();
            try
            {
                await running;
            }
            catch (OperationCanceledException) { }
            if (force is not null)
                await force;
        }
        Assert.Null(client.State?.EmployeeId);
        Assert.Equal(
            new CatalogLeaseResult(CatalogLeaseResultCode.Released).Message,
            client.Message
        );
        Assert.True((await leases.ReserveAsync(admin)).Token!.Generation > token.Generation);
    }

    [Theory]
    [InlineData("anonymous")]
    [InlineData("expired")]
    [InlineData("stamp")]
    [InlineData("disabled")]
    [InlineData("view")]
    public async Task StateReadRejectsInvalidAccessWithoutExposingLease(string scenario)
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var token = (await leases.ReserveAsync(admin)).Token!;
        AccessSession? reader = scenario switch
        {
            "anonymous" => null,
            "expired" => admin with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) },
            "stamp" => admin with { SecurityStamp = "stale" },
            "view" => await EmployeeAsync(services, admin, EmployeePermission.View),
            _ => admin,
        };
        if (scenario == "disabled")
        {
            await using var scope = services.CreateAsyncScope();
            await scope
                .ServiceProvider.GetRequiredService<AccessDbContext>()
                .Users.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsEnabled, false));
        }
        await using var client = new CatalogLeaseClient(
            leases,
            () => Task.FromResult(reader),
            TimeSpan.FromHours(1),
            NullLogger<CatalogLeaseClient>.Instance,
            () => Task.CompletedTask,
            new ReservationOnlySynchronization(leases)
        );
        await client.RefreshAsync();
        Assert.Null(client.State);
        Assert.Null(client.Token);
        Assert.Equal(new CatalogLeaseResult(CatalogLeaseResultCode.Denied).Message, client.Message);
        Assert.Equal(token.ReservationId, (await ReadAsync()).ReservationId);
        await using var auditScope = services.CreateAsyncScope();
        Assert.Equal(
            "Denied",
            await auditScope
                .ServiceProvider.GetRequiredService<AccessDbContext>()
                .Audit.Where(x => x.Action == "CatalogLease.Read")
                .Select(x => x.Result)
                .SingleAsync()
        );
    }

    [Fact]
    public async Task StateReadDoesNotReserveRenewOrInvalidateSynchronization()
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var operations = services.GetRequiredService<ICatalogOperations>();
        var empty = await leases.GetStateAsync(admin);
        Assert.Equal(CatalogLeaseResultCode.StateRead, empty.Code);
        Assert.Null(empty.Token);
        Assert.Null(empty.State!.EmployeeId);
        var employee = await EmployeeAsync(services, admin, EmployeePermission.Edit);
        var token = (await leases.ReserveAsync(employee)).Token!;
        await operations.SynchronizeAsync(employee, token, _ => Task.CompletedTask);
        var before = await ReadAsync();
        var read = await leases.GetStateAsync(employee);
        Assert.Equal(CatalogLeaseResultCode.StateRead, read.Code);
        Assert.Null(read.Token);
        Assert.Equal(token.Generation, read.State!.Generation);
        var after = await ReadAsync();
        Assert.Equal(before.ReservationId, after.ReservationId);
        Assert.Equal(before.ExpiresAt, after.ExpiresAt);
        Assert.Equal(before.HeartbeatAt, after.HeartbeatAt);
        Assert.Equal(
            CatalogOperationResult.Completed,
            await operations.ExecuteAsync(
                employee,
                token,
                EmployeePermission.Edit,
                _ => Task.CompletedTask
            )
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClientForceRechecksDisplayedStateAndAdministrator(bool revokeAdministrator)
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var first = (await leases.ReserveAsync(admin)).Token!;
        await using var client = new CatalogLeaseClient(
            leases,
            () => Task.FromResult<AccessSession?>(admin),
            TimeSpan.FromHours(1),
            NullLogger<CatalogLeaseClient>.Instance,
            () => Task.CompletedTask,
            new ReservationOnlySynchronization(leases)
        );
        await client.RefreshAsync();
        var displayed = client.State!.Generation;
        Assert.Equal(first.Generation, displayed);
        await leases.ReleaseAsync(admin, first);
        var current = (await leases.ReserveAsync(admin)).Token!;
        if (revokeAdministrator)
        {
            await using var scope = services.CreateAsyncScope();
            await scope
                .ServiceProvider.GetRequiredService<AccessDbContext>()
                .Users.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsAdministrator, false));
        }
        await client.ForceReleaseAsync(displayed);
        Assert.Equal(
            new CatalogLeaseResult(
                revokeAdministrator
                    ? CatalogLeaseResultCode.Denied
                    : CatalogLeaseResultCode.LeaseLost
            ).Message,
            client.Message
        );
        Assert.Null(client.Token);
        Assert.Equal(current.ReservationId, (await ReadAsync()).ReservationId);
        if (!revokeAdministrator)
            Assert.Equal(current.Generation, client.State!.Generation);
        else
        {
            await client.RefreshAsync();
            Assert.Null(client.State);
        }
    }

    [Fact]
    public async Task WritesRequireSuccessfulSynchronizationAndSpecificPermission()
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var session = await EmployeeAsync(services, admin, EmployeePermission.Create);
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var operations = services.GetRequiredService<ICatalogOperations>();
        var token = (await leases.ReserveAsync(session)).Token!;
        var calls = 0;
        Task Write(CancellationToken _)
        {
            calls++;
            return Task.CompletedTask;
        }
        Assert.Equal(
            CatalogOperationResult.SynchronizationRequired,
            await operations.ExecuteAsync(session, token, EmployeePermission.Create, Write)
        );
        Assert.Equal(
            CatalogOperationResult.Denied,
            await operations.ExecuteAsync(session, token, EmployeePermission.Edit, Write)
        );
        Assert.Equal(0, calls);
        Assert.Equal(
            CatalogOperationResult.Completed,
            await operations.SynchronizeAsync(session, token, _ => Task.CompletedTask)
        );
        Assert.Equal(
            CatalogOperationResult.Completed,
            await operations.ExecuteAsync(session, token, EmployeePermission.Create, Write)
        );
        Assert.Equal(1, calls);
        await leases.ReleaseAsync(session, token);
        var next = (await leases.ReserveAsync(session)).Token!;
        Assert.Equal(
            CatalogOperationResult.SynchronizationRequired,
            await operations.ExecuteAsync(session, next, EmployeePermission.Create, Write)
        );
        Assert.Equal(
            CatalogOperationResult.LeaseLost,
            await operations.SynchronizeAsync(session, token, Write)
        );
        Assert.Equal(
            CatalogOperationResult.LeaseLost,
            await operations.SynchronizeAsync(admin, next, Write)
        );
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedOrCancelledSynchronizationCannotActivateWrites(bool cancel)
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var operations = services.GetRequiredService<ICatalogOperations>();
        var token = (await leases.ReserveAsync(admin)).Token!;
        await operations.SynchronizeAsync(admin, token, _ => Task.CompletedTask);
        using var stop = new CancellationTokenSource();
        Task<CatalogOperationResult> Synchronize() =>
            operations.SynchronizeAsync(
                admin,
                token,
                _ =>
                {
                    if (!cancel)
                        throw new IOException("Тестовый сбой сверки");
                    stop.Cancel();
                    return Task.CompletedTask;
                },
                stop.Token
            );
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(Synchronize);
        else
            await Assert.ThrowsAsync<IOException>(Synchronize);
        Assert.Equal(
            CatalogOperationResult.SynchronizationRequired,
            await operations.ExecuteAsync(
                admin,
                token,
                EmployeePermission.Edit,
                _ => throw new InvalidOperationException("Запись не должна запускаться")
            )
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReserveRejectsAndReleaseWaitsForPhysicalOperationEvenAfterExpiry(bool release)
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var operations = services.GetRequiredService<ICatalogOperations>();
        var token = (await leases.ReserveAsync(admin)).Token!;
        var entered = Signal();
        var finish = Signal();
        var running = operations.SynchronizeAsync(
            admin,
            token,
            async _ =>
            {
                entered.SetResult();
                await finish.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        );
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await using var scope = services.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<AccessDbContext>()
            .Database.ExecuteSqlRawAsync(
                "UPDATE access.\"CatalogLeaseReservations\" SET \"AcquiredAt\" = clock_timestamp() - interval '3 minutes', \"HeartbeatAt\" = clock_timestamp() - interval '2 minutes', \"ExpiresAt\" = clock_timestamp() - interval '1 minute'"
            );
        var pending = release ? leases.ReleaseAsync(admin, token) : leases.ReserveAsync(admin);
        try
        {
            if (release)
            {
                await Task.Delay(100);
                Assert.False(pending.IsCompleted);
            }
            else
            {
                var busy = await pending.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.Equal(CatalogLeaseResultCode.Busy, busy.Code);
                Assert.Null(busy.Token);
                Assert.Equal(token.Generation, busy.State!.Generation);
                Assert.Equal(token.ReservationId, (await ReadAsync()).ReservationId);
            }
        }
        finally
        {
            finish.TrySetResult();
        }
        Assert.Equal(CatalogOperationResult.LeaseLost, await running);
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(
            release ? CatalogLeaseResultCode.LeaseLost : CatalogLeaseResultCode.Busy,
            result.Code
        );
    }

    [Fact]
    public async Task ForceCancelsButWaitsForCleanupBeforeTransfer()
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var operations = services.GetRequiredService<ICatalogOperations>();
        var token = (await leases.ReserveAsync(admin)).Token!;
        var entered = Signal();
        var cancelled = Signal();
        var finish = Signal();
        var running = operations.SynchronizeAsync(
            admin,
            token,
            async ct =>
            {
                using var registration = ct.Register(() => cancelled.TrySetResult());
                entered.SetResult();
                // Model an I/O operation which can only stop at its next safe boundary.
                await finish.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        );
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var force = leases.ForceReleaseAsync(admin, token.Generation);
        try
        {
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(force.IsCompleted);
            var before = await ReadAsync();
            Assert.Equal(token.ReservationId, before.ReservationId);
        }
        finally
        {
            finish.TrySetResult();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Equal(
            CatalogLeaseResultCode.Released,
            (await force.WaitAsync(TimeSpan.FromSeconds(10))).Code
        );
        var next = (await leases.ReserveAsync(admin)).Token!;
        Assert.True(next.Generation > token.Generation);
        Assert.Equal(
            CatalogOperationResult.SynchronizationRequired,
            await operations.ExecuteAsync(
                admin,
                next,
                EmployeePermission.Edit,
                _ => Task.CompletedTask
            )
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnauthorizedOrStaleForceCannotCancelOperation(bool stale)
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var employee = await EmployeeAsync(services, admin, EmployeePermission.Edit);
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var operations = services.GetRequiredService<ICatalogOperations>();
        var token = (await leases.ReserveAsync(employee)).Token!;
        var entered = Signal();
        var finish = Signal();
        var cancelled = false;
        var running = operations.SynchronizeAsync(
            employee,
            token,
            async ct =>
            {
                using var registration = ct.Register(() => cancelled = true);
                entered.SetResult();
                await finish.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        );
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var force = leases.ForceReleaseAsync(
            stale ? admin : employee,
            stale ? token.Generation - 1 : token.Generation
        );
        try
        {
            await Task.Delay(150);
            Assert.False(force.IsCompleted);
            Assert.False(cancelled);
        }
        finally
        {
            finish.TrySetResult();
        }
        Assert.Equal(CatalogOperationResult.Completed, await running);
        Assert.Equal(
            stale ? CatalogLeaseResultCode.LeaseLost : CatalogLeaseResultCode.Denied,
            (await force.WaitAsync(TimeSpan.FromSeconds(10))).Code
        );
    }

    [Fact]
    public async Task OperationRenewsWithoutBrowserAndOrdinaryReleaseWaits()
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices(configureLease: options =>
        {
            options.HeartbeatIntervalSeconds = 1;
            options.LeaseTimeoutSeconds = 3;
        });
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var operations = services.GetRequiredService<ICatalogOperations>();
        var token = (await leases.ReserveAsync(admin)).Token!;
        var initial = (await ReadAsync()).ExpiresAt;
        var entered = Signal();
        var finish = Signal();
        var running = operations.SynchronizeAsync(
            admin,
            token,
            async _ =>
            {
                entered.SetResult();
                await finish.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        );
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var release = leases.ReleaseAsync(admin, token);
        try
        {
            await Task.Delay(3500);
            var held = await ReadAsync();
            Assert.True(held.ExpiresAt > initial);
            Assert.True(held.ExpiresAt > DateTimeOffset.UtcNow);
            Assert.False(release.IsCompleted);
        }
        finally
        {
            finish.TrySetResult();
        }
        Assert.Equal(CatalogOperationResult.Completed, await running);
        Assert.Equal(
            CatalogLeaseResultCode.Released,
            (await release.WaitAsync(TimeSpan.FromSeconds(10))).Code
        );
    }

    [Fact]
    public async Task RevokedPermissionStopsOperationAndWaitsForCleanup()
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices(configureLease: options =>
            options.HeartbeatIntervalSeconds = 1
        );
        var employee = await EmployeeAsync(
            services,
            admin,
            EmployeePermission.Create,
            EmployeePermission.Edit
        );
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var operations = services.GetRequiredService<ICatalogOperations>();
        var token = (await leases.ReserveAsync(employee)).Token!;
        await operations.SynchronizeAsync(employee, token, _ => Task.CompletedTask);
        var entered = Signal();
        var cancelled = Signal();
        var finish = Signal();
        var running = operations.ExecuteAsync(
            employee,
            token,
            EmployeePermission.Edit,
            async ct =>
            {
                using var registration = ct.Register(() => cancelled.TrySetResult());
                entered.SetResult();
                await finish.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        );
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await using var scope = services.CreateAsyncScope();
            await scope
                .ServiceProvider.GetRequiredService<AccessDbContext>()
                .UserClaims.Where(x =>
                    x.UserId == employee.EmployeeId
                    && x.ClaimValue == nameof(EmployeePermission.Edit)
                )
                .ExecuteDeleteAsync();
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(running.IsCompleted);
        }
        finally
        {
            finish.TrySetResult();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Fact]
    public async Task QueuedOperationCancellationDoesNotReleaseRunningOperationGate()
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var operations = services.GetRequiredService<ICatalogOperations>();
        var token = (await leases.ReserveAsync(admin)).Token!;
        var entered = Signal();
        var finish = Signal();
        var running = operations.SynchronizeAsync(
            admin,
            token,
            async _ =>
            {
                entered.SetResult();
                await finish.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        );
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            using var stop = new CancellationTokenSource();
            var queued = operations.SynchronizeAsync(
                admin,
                token,
                _ => throw new InvalidOperationException("Не должно запускаться"),
                stop.Token
            );
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
            Assert.False(running.IsCompleted);
        }
        finally
        {
            finish.TrySetResult();
        }
        Assert.Equal(CatalogOperationResult.Completed, await running);
    }

    [Fact]
    public async Task ConcurrentWritesAreSerializedAndFailureRequiresResynchronization()
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var operations = services.GetRequiredService<ICatalogOperations>();
        var token = (await leases.ReserveAsync(admin)).Token!;
        await operations.SynchronizeAsync(admin, token, _ => Task.CompletedTask);
        var entered = Signal();
        var finish = Signal();
        var secondEntered = false;
        var first = operations.ExecuteAsync(
            admin,
            token,
            EmployeePermission.Edit,
            async _ =>
            {
                entered.SetResult();
                await finish.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        );
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = operations.ExecuteAsync(
            admin,
            token,
            EmployeePermission.Delete,
            _ =>
            {
                secondEntered = true;
                throw new IOException("Тестовый сбой записи");
            }
        );
        try
        {
            await Task.Delay(100);
            Assert.False(secondEntered);
        }
        finally
        {
            finish.TrySetResult();
        }
        Assert.Equal(CatalogOperationResult.Completed, await first);
        await Assert.ThrowsAsync<IOException>(() => second);
        Assert.True(secondEntered);
        Assert.Equal(
            CatalogOperationResult.SynchronizationRequired,
            await operations.ExecuteAsync(
                admin,
                token,
                EmployeePermission.Edit,
                _ => Task.CompletedTask
            )
        );
        Assert.Equal(
            CatalogOperationResult.Completed,
            await operations.SynchronizeAsync(admin, token, _ => Task.CompletedTask)
        );
    }

    [Fact]
    public async Task HeartbeatAuditFailureCancelsOperationButRetainsGateUntilCleanup()
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices(
            new RejectRenewAudit(),
            options => options.HeartbeatIntervalSeconds = 1
        );
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var operations = services.GetRequiredService<ICatalogOperations>();
        var token = (await leases.ReserveAsync(admin)).Token!;
        var entered = Signal();
        var cancelled = Signal();
        var finish = Signal();
        var running = operations.SynchronizeAsync(
            admin,
            token,
            async ct =>
            {
                using var registration = ct.Register(() => cancelled.TrySetResult());
                entered.SetResult();
                await finish.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        );
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var release = leases.ReleaseAsync(admin, token);
        try
        {
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(running.IsCompleted);
            Assert.False(release.IsCompleted);
        }
        finally
        {
            finish.TrySetResult();
        }
        await Assert.ThrowsAsync<IOException>(() => running);
        Assert.Equal(
            CatalogLeaseResultCode.Released,
            (await release.WaitAsync(TimeSpan.FromSeconds(10))).Code
        );
    }

    [Fact]
    public async Task NewCoordinatorRequiresSynchronizationEvenForPersistedToken()
    {
        var admin = await SeedAsync();
        await using var first = fixture.CreateServices();
        var token = (
            await first.GetRequiredService<ICatalogLeaseReservations>().ReserveAsync(admin)
        ).Token!;
        await first
            .GetRequiredService<ICatalogOperations>()
            .SynchronizeAsync(admin, token, _ => Task.CompletedTask);
        // No concurrent work: model losing only in-memory state at application restart.
        await using var restarted = fixture.CreateServices();
        Assert.Equal(
            CatalogOperationResult.SynchronizationRequired,
            await restarted
                .GetRequiredService<ICatalogOperations>()
                .ExecuteAsync(
                    admin,
                    token,
                    EmployeePermission.Edit,
                    _ => throw new InvalidOperationException("Запись до сверки")
                )
        );
    }

    [Fact]
    public async Task ForceDuringInitialValidationPreventsOperationCallback()
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var operations = services.GetRequiredService<ICatalogOperations>();
        var token = (await leases.ReserveAsync(admin)).Token!;
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db
            .CatalogLeaseReservations.FromSqlRaw(
                "SELECT * FROM access.\"CatalogLeaseReservations\" WHERE \"Id\" = 1 FOR UPDATE"
            )
            .SingleAsync();
        var called = false;
        var running = operations.SynchronizeAsync(
            admin,
            token,
            _ =>
            {
                called = true;
                return Task.CompletedTask;
            }
        );
        var force = leases.ForceReleaseAsync(admin, token.Generation);
        await Task.Delay(150);
        await transaction.CommitAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.False(called);
        Assert.Equal(
            CatalogLeaseResultCode.Released,
            (await force.WaitAsync(TimeSpan.FromSeconds(10))).Code
        );
    }

    [Fact]
    public async Task CancelledForceWaitDoesNotTransferLeaseWhileOperationCleansUp()
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var operations = services.GetRequiredService<ICatalogOperations>();
        var token = (await leases.ReserveAsync(admin)).Token!;
        var entered = Signal();
        var cancelled = Signal();
        var finish = Signal();
        var running = operations.SynchronizeAsync(
            admin,
            token,
            async ct =>
            {
                using var registration = ct.Register(() => cancelled.TrySetResult());
                entered.SetResult();
                await finish.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        );
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var forceStop = new CancellationTokenSource();
        var force = leases.ForceReleaseAsync(admin, token.Generation, forceStop.Token);
        Task<CatalogLeaseResult>? reserve = null;
        try
        {
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await forceStop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => force);
            reserve = leases.ReserveAsync(admin);
            Assert.Equal(
                CatalogLeaseResultCode.Busy,
                (await reserve.WaitAsync(TimeSpan.FromSeconds(2))).Code
            );
            Assert.Equal(token.ReservationId, (await ReadAsync()).ReservationId);
        }
        finally
        {
            finish.TrySetResult();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Equal(
            CatalogLeaseResultCode.Busy,
            (await reserve!.WaitAsync(TimeSpan.FromSeconds(10))).Code
        );
        Assert.Equal(
            CatalogLeaseResultCode.Released,
            (await leases.ForceReleaseAsync(admin, token.Generation)).Code
        );
    }

    private sealed class RejectRenewAudit
        : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        private int _renewals;

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                eventData
                    .Context!.ChangeTracker.Entries<AccessAuditRecord>()
                    .Any(x => x.Entity.Action == "CatalogLease.Renew")
                && Interlocked.Increment(ref _renewals) > 1
            )
                throw new IOException("Тестовый отказ аудита heartbeat");
            return ValueTask.FromResult(result);
        }
    }
}
