using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;
using TypoErp.Infrastructure.Catalog;
using TypoErp.Infrastructure.Storage;
using TypoErp.Web.Catalog;

namespace TypoErp.Tests;

public sealed partial class CatalogLeaseReservationTests
{
    [Theory]
    [InlineData(EmployeePermission.Create)]
    [InlineData(EmployeePermission.Edit)]
    [InlineData(EmployeePermission.Delete)]
    [InlineData(EmployeePermission.Synchronize)]
    public async Task AcquisitionRunsRealSynchronizationWithLeaseRights(
        EmployeePermission permission
    )
    {
        var admin = await SeedAsync();
        var storage = new FakeStorage();
        await AddSynchronizationProduct(storage);
        await using var services = await SynchronizationServices(storage);
        var actor = await EmployeeAsync(services, admin, permission);
        var synchronization = services.GetRequiredService<ICatalogSynchronization>();
        var acquired = await synchronization.AcquireAsync(actor);
        Assert.Equal(CatalogLeaseResultCode.Reserved, acquired.Reservation.Code);
        Assert.True(acquired.IsSynchronized);
        Assert.Null(acquired.Error);
        var token = acquired.Reservation.Token!;
        await using var db = services
            .GetRequiredService<IDbContextFactory<CatalogDbContext>>()
            .CreateDbContext();
        Assert.Single(await db.Products.ToListAsync());
        Assert.Equal(2, await db.ProductFiles.CountAsync());
        if (permission != EmployeePermission.Synchronize)
        {
            Assert.Equal(
                CatalogOperationResult.Completed,
                await services
                    .GetRequiredService<ICatalogOperations>()
                    .ExecuteAsync(actor, token, permission, _ => Task.CompletedTask)
            );
            Assert.Equal(
                CatalogOperationResult.Denied,
                await synchronization.SynchronizeAsync(actor, token)
            );
        }
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        await leases.ReleaseAsync(actor, token);
        var next = await synchronization.AcquireAsync(actor);
        Assert.True(next.IsSynchronized);
        Assert.NotEqual(token, next.Reservation.Token);
        Assert.Equal(CatalogOperationResult.LeaseLost, await ProbeWrite(services, admin, token));
    }

    [Theory]
    [InlineData("anonymous")]
    [InlineData("expired")]
    [InlineData("view")]
    [InlineData("busy")]
    public async Task AcquisitionRejectedBeforeStorage(string scenario)
    {
        var admin = await SeedAsync();
        var reads = 0;
        var storage = new FakeStorage(fault: (_, _) => reads++);
        await using var services = await SynchronizationServices(storage);
        AccessSession? actor = scenario switch
        {
            "anonymous" => null,
            "expired" => admin with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) },
            "view" => await EmployeeAsync(services, admin, EmployeePermission.View),
            _ => admin,
        };
        if (scenario == "busy")
            await services.GetRequiredService<ICatalogLeaseReservations>().ReserveAsync(admin);
        var acquired = await services
            .GetRequiredService<ICatalogSynchronization>()
            .AcquireAsync(actor);
        Assert.Equal(
            scenario == "busy" ? CatalogLeaseResultCode.Busy : CatalogLeaseResultCode.Denied,
            acquired.Reservation.Code
        );
        Assert.Null(acquired.Reservation.Token);
        Assert.False(acquired.IsSynchronized);
        Assert.Equal(0, reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcquisitionFailureReturnsCleanupTokenAndRetryPreservesIdentity(bool cancel)
    {
        var admin = await SeedAsync();
        var storage = new FakeStorage();
        await AddSynchronizationProduct(storage);
        using var stop = new CancellationTokenSource();
        var failure = new SynchronizationProjectionFailure(cancel, stop);
        await using var services = await SynchronizationServices(storage, failure);
        var synchronization = services.GetRequiredService<ICatalogSynchronization>();
        var acquired = await synchronization.AcquireAsync(admin, stop.Token);
        Assert.Equal(CatalogLeaseResultCode.Reserved, acquired.Reservation.Code);
        Assert.False(acquired.IsSynchronized);
        Assert.Contains(cancel ? "отменена" : "не завершена", acquired.Error);
        var token = acquired.Reservation.Token!;
        Assert.Equal(
            CatalogOperationResult.SynchronizationRequired,
            await ProbeWrite(services, admin, token)
        );
        await using var db = services
            .GetRequiredService<IDbContextFactory<CatalogDbContext>>()
            .CreateDbContext();
        Assert.Empty(await db.Products.ToListAsync());
        var identity = Assert
            .Single((await new CatalogScanner(storage).ScanAsync()).Products)
            .ClaimedProductId;
        Assert.NotNull(identity);
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        Assert.Equal(
            CatalogLeaseResultCode.Released,
            (await leases.ReleaseAsync(admin, token)).Code
        );
        failure.Armed = false;
        var retry = await synchronization.AcquireAsync(admin);
        Assert.True(retry.IsSynchronized);
        Assert.Equal(identity, (await db.Products.AsNoTracking().SingleAsync()).Id);
        Assert.Equal(
            CatalogOperationResult.Completed,
            await ProbeWrite(services, admin, retry.Reservation.Token!)
        );
    }

    [Fact]
    public async Task CancelledAcquisitionBeforeReservationDoesNotTouchStorageOrAcquireLease()
    {
        var admin = await SeedAsync();
        var reads = 0;
        var storage = new FakeStorage(fault: (_, _) => reads++);
        await using var services = await SynchronizationServices(storage);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            services.GetRequiredService<ICatalogSynchronization>().AcquireAsync(admin, stop.Token)
        );
        Assert.Equal(0, reads);
        Assert.Null(
            (await services.GetRequiredService<ICatalogLeaseReservations>().GetStateAsync(admin))
                .State!
                .EmployeeId
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutomaticAcquisitionRechecksLeaseRightsDuringSynchronization(
        bool waitForHeartbeat
    )
    {
        var admin = await SeedAsync();
        var entered = Signal();
        using var finish = new ManualResetEventSlim();
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (point != StorageFaultPoint.Enumerate)
                    return;
                entered.TrySetResult();
                if (!finish.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException();
            }
        );
        await using var services = await SynchronizationServices(storage);
        var actor = await EmployeeAsync(services, admin, EmployeePermission.Edit);
        var running = Task.Run(() =>
            services.GetRequiredService<ICatalogSynchronization>().AcquireAsync(actor)
        );
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await using var scope = services.CreateAsyncScope();
            var access =
                scope.ServiceProvider.GetRequiredService<TypoErp.Infrastructure.Access.AccessDbContext>();
            await access
                .UserClaims.Where(x => x.UserId == actor.EmployeeId && x.ClaimValue == "Edit")
                .ExecuteDeleteAsync();
            if (waitForHeartbeat)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                // Renew checks all lease permissions and records the final denial.
                while (
                    !await access.Audit.AnyAsync(
                        x =>
                            x.EmployeeId == actor.EmployeeId
                            && x.Action == "CatalogLease.Renew"
                            && x.Result == "Denied",
                        timeout.Token
                    )
                )
                    await Task.Delay(10, timeout.Token);
            }
        }
        finally
        {
            finish.Set();
        }
        var acquired = await running;
        Assert.False(acquired.IsSynchronized);
        Assert.NotNull(acquired.Error);
        Assert.NotNull(acquired.Reservation.Token);
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        Assert.Equal(
            CatalogLeaseResultCode.Released,
            (await leases.ReleaseAsync(actor, acquired.Reservation.Token!)).Code
        );
    }

    [Fact]
    public async Task AcquisitionForceWaitsForStorageAndDoesNotPublishReadiness()
    {
        var admin = await SeedAsync();
        var entered = Signal();
        using var finish = new ManualResetEventSlim();
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (point != StorageFaultPoint.Enumerate)
                    return;
                entered.TrySetResult();
                if (!finish.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException();
            }
        );
        await using var services = await SynchronizationServices(storage);
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var running = Task.Run(() =>
            services.GetRequiredService<ICatalogSynchronization>().AcquireAsync(admin)
        );
        Task<CatalogLeaseResult>? forced = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var state = (await leases.GetStateAsync(admin)).State!;
            forced = leases.ForceReleaseAsync(admin, state.Generation);
            await Task.Delay(100);
            Assert.False(forced.IsCompleted);
            Assert.Equal(CatalogLeaseResultCode.Busy, (await leases.ReserveAsync(admin)).Code);
        }
        finally
        {
            finish.Set();
        }
        var acquired = await running;
        Assert.False(acquired.IsSynchronized);
        Assert.Contains("отменена", acquired.Error);
        Assert.Equal(CatalogLeaseResultCode.Released, (await forced!).Code);
        Assert.Equal(
            CatalogOperationResult.LeaseLost,
            await ProbeWrite(services, admin, acquired.Reservation.Token!)
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PageAcquiresThroughRealSynchronizationAndReleasesAfterFailure(bool fail)
    {
        var admin = await SeedAsync();
        var storage = new FakeStorage();
        await AddSynchronizationProduct(storage);
        using var stop = new CancellationTokenSource();
        var failure = new SynchronizationProjectionFailure(false, stop) { Armed = fail };
        await using var services = await SynchronizationServices(storage, failure);
        var actor = await EmployeeAsync(services, admin, EmployeePermission.Edit);
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var client = new CatalogLeaseClient(
            leases,
            () => Task.FromResult<AccessSession?>(actor),
            TimeSpan.FromHours(1),
            NullLogger<CatalogLeaseClient>.Instance,
            () => Task.CompletedTask,
            services.GetRequiredService<ICatalogSynchronization>()
        );
        await client.ReserveAsync();
        Assert.NotNull(client.Token);
        Assert.Contains(fail ? "не завершена" : "завершена", client.SynchronizationMessage);
        Assert.Equal(
            fail
                ? CatalogOperationResult.SynchronizationRequired
                : CatalogOperationResult.Completed,
            await ProbeWrite(services, actor, client.Token)
        );
        await client.DisposeAsync();
        Assert.Null((await leases.GetStateAsync(admin)).State!.EmployeeId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PageManualSynchronizationRetriesRealProjectionAndChecksPermission(
        bool allowed
    )
    {
        var admin = await SeedAsync();
        var storage = new FakeStorage();
        await AddSynchronizationProduct(storage);
        using var stop = new CancellationTokenSource();
        var failure = new SynchronizationProjectionFailure(false, stop) { Armed = true };
        await using var services = await SynchronizationServices(storage, failure);
        var actor = allowed ? admin : await EmployeeAsync(services, admin, EmployeePermission.Edit);
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        await using var client = new CatalogLeaseClient(
            leases,
            () => Task.FromResult<AccessSession?>(actor),
            TimeSpan.FromHours(1),
            NullLogger<CatalogLeaseClient>.Instance,
            () => Task.CompletedTask,
            services.GetRequiredService<ICatalogSynchronization>()
        );
        await client.ReserveAsync();
        var token = client.Token!;
        Assert.Contains("не завершена", client.SynchronizationMessage);
        failure.Armed = false;
        await client.SynchronizeAsync();
        Assert.Equal(token, client.Token);
        Assert.Contains(
            allowed ? "Ручная сверка завершена" : "Нет доступа",
            client.SynchronizationMessage
        );
        Assert.Equal(
            allowed
                ? CatalogOperationResult.Completed
                : CatalogOperationResult.SynchronizationRequired,
            await ProbeWrite(services, actor, token)
        );
        await using var db = services
            .GetRequiredService<IDbContextFactory<CatalogDbContext>>()
            .CreateDbContext();
        Assert.Equal(allowed ? 1 : 0, await db.Products.CountAsync());
        await client.ReleaseAsync();
        Assert.Null((await leases.GetStateAsync(admin)).State!.EmployeeId);
    }

    [Fact]
    public async Task PageDisposeCancelsAcquisitionAndWaitsForStorageBeforeRelease()
    {
        var admin = await SeedAsync();
        var entered = Signal();
        using var finish = new ManualResetEventSlim();
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (point != StorageFaultPoint.Enumerate)
                    return;
                entered.TrySetResult();
                if (!finish.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException();
            }
        );
        await using var services = await SynchronizationServices(storage);
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var client = new CatalogLeaseClient(
            leases,
            () => Task.FromResult<AccessSession?>(admin),
            TimeSpan.FromHours(1),
            NullLogger<CatalogLeaseClient>.Instance,
            () => Task.CompletedTask,
            services.GetRequiredService<ICatalogSynchronization>()
        );
        var running = Task.Run(client.ReserveAsync);
        Task? disposal = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("автоматическая сверка", client.SynchronizationMessage);
            disposal = client.DisposeAsync().AsTask();
            await Task.Delay(100);
            Assert.False(disposal.IsCompleted);
            Assert.Equal(admin.EmployeeId, (await leases.GetStateAsync(admin)).State!.EmployeeId);
        }
        finally
        {
            finish.Set();
        }
        await running;
        await disposal!;
        Assert.Null(client.Token);
        Assert.Null((await leases.GetStateAsync(admin)).State!.EmployeeId);
        await using var db = services
            .GetRequiredService<IDbContextFactory<CatalogDbContext>>()
            .CreateDbContext();
        Assert.Empty(await db.Products.ToListAsync());
    }
}
