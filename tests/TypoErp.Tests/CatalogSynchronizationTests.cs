using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;
using TypoErp.Infrastructure.Access;
using TypoErp.Infrastructure.Catalog;
using TypoErp.Infrastructure.Storage;

namespace TypoErp.Tests;

public sealed partial class CatalogLeaseReservationTests
{
    private async Task<ServiceProvider> SynchronizationServices(
        FakeStorage storage,
        SaveChangesInterceptor? failure = null,
        bool backgroundVerification = false
    )
    {
        // AccessDatabase disables collection parallelism: both schemas are isolated here.
        var catalog = new CatalogDatabaseFixture();
        await catalog.InitializeAsync();
        var settings = TestDatabase.Validate(
            Environment.GetEnvironmentVariable("ConnectionStrings__TestDatabase")
        );
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAccess(settings.ConnectionString);
        services.Configure<CatalogLeaseOptions>(options => options.HeartbeatIntervalSeconds = 1);
        services.AddDbContextFactory<CatalogDbContext>(options =>
        {
            options.UseNpgsql(settings.ConnectionString);
            if (failure is not null)
                options.AddInterceptors(failure);
        });
        services.AddSingleton<IStorage>(storage);
        services.AddCatalogSynchronization(_ => "/storage/catalog");
        if (backgroundVerification)
        {
            services.AddSingleton<TypoErp.Web.Catalog.CatalogVerificationWorker>();
            services.AddSingleton<ICatalogInitialVerificationScheduler>(provider =>
                provider.GetRequiredService<TypoErp.Web.Catalog.CatalogVerificationWorker>()
            );
        }
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static async Task AddSynchronizationProduct(FakeStorage storage)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("файл"));
        await storage.CreateAsync(
            new(StorageArea.Catalog, "тег/45к товар/card_1.pdf"),
            stream,
            stream.Length
        );
    }

    private static Task<CatalogOperationResult> ProbeWrite(
        ServiceProvider services,
        AccessSession session,
        CatalogLeaseToken token
    ) =>
        services
            .GetRequiredService<ICatalogOperations>()
            .ExecuteAsync(session, token, EmployeePermission.Edit, _ => Task.CompletedTask);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualSynchronizationCommitsProjectionAndEnablesOnlyCurrentToken(
        bool employee
    )
    {
        var admin = await SeedAsync();
        var storage = new FakeStorage();
        await AddSynchronizationProduct(storage);
        await using var services = await SynchronizationServices(storage);
        if (employee)
            admin = await EmployeeAsync(
                services,
                admin,
                EmployeePermission.Edit,
                EmployeePermission.Synchronize
            );
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var token = (await leases.ReserveAsync(admin)).Token!;
        var synchronization = services.GetRequiredService<ICatalogSynchronization>();
        Assert.Equal(
            CatalogOperationResult.SynchronizationRequired,
            await ProbeWrite(services, admin, token)
        );
        Assert.Equal(
            CatalogOperationResult.Completed,
            await synchronization.SynchronizeAsync(admin, token)
        );
        await using var db = services
            .GetRequiredService<IDbContextFactory<CatalogDbContext>>()
            .CreateDbContext();
        var id = (await db.Products.AsNoTracking().SingleAsync()).Id;
        Assert.Equal(2, await db.ProductFiles.CountAsync());
        Assert.Equal(CatalogOperationResult.Completed, await ProbeWrite(services, admin, token));
        Assert.Equal(
            CatalogOperationResult.Completed,
            await synchronization.SynchronizeAsync(admin, token)
        );
        Assert.Equal(id, (await db.Products.AsNoTracking().SingleAsync()).Id);
        await leases.ReleaseAsync(admin, token);
        var next = (await leases.ReserveAsync(admin)).Token!;
        Assert.Equal(
            CatalogOperationResult.SynchronizationRequired,
            await ProbeWrite(services, admin, next)
        );
        Assert.Equal(
            CatalogOperationResult.LeaseLost,
            await synchronization.SynchronizeAsync(admin, token)
        );
    }

    [Theory]
    [InlineData("anonymous")]
    [InlineData("expired")]
    [InlineData("permission")]
    [InlineData("owner")]
    [InlineData("generation")]
    public async Task ManualSynchronizationRejectsAccessBeforeStorage(string scenario)
    {
        var admin = await SeedAsync();
        var reads = 0;
        var storage = new FakeStorage(fault: (_, _) => reads++);
        await using var services = await SynchronizationServices(storage);
        var employee = await EmployeeAsync(services, admin, EmployeePermission.Edit);
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var token = (await leases.ReserveAsync(scenario == "permission" ? employee : admin)).Token!;
        AccessSession? actor = scenario switch
        {
            "anonymous" => null,
            "expired" => admin with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) },
            "permission" => employee,
            "owner" => await EmployeeAsync(services, admin, EmployeePermission.Synchronize),
            _ => admin,
        };
        if (scenario == "generation")
            token = token with { Generation = token.Generation + 1 };
        Assert.Equal(
            scenario is "owner" or "generation"
                ? CatalogOperationResult.LeaseLost
                : CatalogOperationResult.Denied,
            await services
                .GetRequiredService<ICatalogSynchronization>()
                .SynchronizeAsync(actor, token)
        );
        Assert.Equal(0, reads);
        await using var db = services
            .GetRequiredService<IDbContextFactory<CatalogDbContext>>()
            .CreateDbContext();
        Assert.Empty(await db.Products.ToListAsync());
    }

    [Theory]
    [InlineData(false, StorageFaultPoint.AfterCreate)]
    [InlineData(true, StorageFaultPoint.AfterCreate)]
    [InlineData(false, StorageFaultPoint.BeforeDeleteDirectory)]
    [InlineData(true, StorageFaultPoint.BeforeDeleteDirectory)]
    [InlineData(false, StorageFaultPoint.AfterDeleteDirectory)]
    [InlineData(true, StorageFaultPoint.AfterDeleteDirectory)]
    public async Task ManualSynchronizationFailureClearsReadinessAndRetryKeepsIdentity(
        bool cancel,
        StorageFaultPoint failure
    )
    {
        var admin = await SeedAsync();
        using var stop = new CancellationTokenSource();
        var armed = false;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (!armed || point != failure)
                    return;
                if (cancel)
                    stop.Cancel();
                else
                    throw new IOException("Сбой записи хранилища.");
            }
        );
        await AddSynchronizationProduct(storage);
        await using var services = await SynchronizationServices(storage);
        var token = (
            await services.GetRequiredService<ICatalogLeaseReservations>().ReserveAsync(admin)
        ).Token!;
        var synchronization = services.GetRequiredService<ICatalogSynchronization>();
        Assert.Equal(
            CatalogOperationResult.Completed,
            await synchronization.SynchronizeAsync(admin, token)
        );
        await storage.CreateDirectoryAsync(new(StorageArea.Catalog, "тег/46к новый"));
        await storage.CreateDirectoryAsync(new(StorageArea.Catalog, "пустой"));
        armed = true;
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                synchronization.SynchronizeAsync(admin, token, stop.Token)
            );
        else
            await Assert.ThrowsAsync<IOException>(() =>
                synchronization.SynchronizeAsync(admin, token)
            );
        Assert.Equal(
            CatalogOperationResult.SynchronizationRequired,
            await ProbeWrite(services, admin, token)
        );
        var snapshot = await new CatalogScanner(storage).ScanAsync();
        var id = snapshot
            .Products.Single(x => x.Directory.Key.Path == "тег/46к новый")
            .ClaimedProductId;
        Assert.NotNull(id);
        await using var db = services
            .GetRequiredService<IDbContextFactory<CatalogDbContext>>()
            .CreateDbContext();
        Assert.Single(await db.Products.ToListAsync());
        armed = false;
        Assert.Equal(
            CatalogOperationResult.Completed,
            await synchronization.SynchronizeAsync(admin, token)
        );
        Assert.True(await db.Products.AnyAsync(x => x.Id == id));
        Assert.Null(await storage.GetMetadataAsync(new(StorageArea.Catalog, "пустой")));
        Assert.Equal(CatalogOperationResult.Completed, await ProbeWrite(services, admin, token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualSynchronizationRechecksRevokedPermission(bool waitForHeartbeat)
    {
        var admin = await SeedAsync();
        var entered = Signal();
        using var finish = new ManualResetEventSlim();
        var armed = false;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (!armed || point != StorageFaultPoint.Enumerate)
                    return;
                entered.TrySetResult();
                if (!finish.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException();
            }
        );
        await AddSynchronizationProduct(storage);
        await using var services = await SynchronizationServices(storage);
        var actor = await EmployeeAsync(
            services,
            admin,
            EmployeePermission.Edit,
            EmployeePermission.Synchronize
        );
        var token = (
            await services.GetRequiredService<ICatalogLeaseReservations>().ReserveAsync(actor)
        ).Token!;
        var synchronization = services.GetRequiredService<ICatalogSynchronization>();
        Assert.Equal(
            CatalogOperationResult.Completed,
            await synchronization.SynchronizeAsync(actor, token)
        );
        armed = true;
        var running = Task.Run(() => synchronization.SynchronizeAsync(actor, token));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await using var scope = services.CreateAsyncScope();
            var access = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
            await access
                .UserClaims.Where(x =>
                    x.UserId == actor.EmployeeId && x.ClaimValue == "Synchronize"
                )
                .ExecuteDeleteAsync();
            if (waitForHeartbeat)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (
                    !await access.Audit.AnyAsync(
                        x =>
                            x.EmployeeId == actor.EmployeeId
                            && x.Action == "Access.Synchronize"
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
        if (waitForHeartbeat)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        else
        {
            try
            {
                Assert.Equal(CatalogOperationResult.Denied, await running);
            }
            catch (OperationCanceledException) { } // Heartbeat may observe revocation first.
        }
        Assert.Equal(
            CatalogOperationResult.SynchronizationRequired,
            await ProbeWrite(services, actor, token)
        );
    }

    private sealed class SynchronizationProjectionFailure(bool cancel, CancellationTokenSource stop)
        : SaveChangesInterceptor
    {
        public bool Armed { get; set; } = true;

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData,
            int result,
            CancellationToken cancellationToken = default
        )
        {
            if (Armed && eventData.Context!.Database.CurrentTransaction is not null)
            {
                if (cancel)
                {
                    stop.Cancel();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                throw new IOException("Сбой после сохранения в транзакции.");
            }
            return ValueTask.FromResult(result);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualSynchronizationRollsBackProjectionBeforeRetry(bool cancel)
    {
        var admin = await SeedAsync();
        var storage = new FakeStorage();
        await AddSynchronizationProduct(storage);
        using var stop = new CancellationTokenSource();
        var failure = new SynchronizationProjectionFailure(cancel, stop);
        await using var services = await SynchronizationServices(storage, failure);
        var token = (
            await services.GetRequiredService<ICatalogLeaseReservations>().ReserveAsync(admin)
        ).Token!;
        var synchronization = services.GetRequiredService<ICatalogSynchronization>();
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                synchronization.SynchronizeAsync(admin, token, stop.Token)
            );
        else
            await Assert.ThrowsAsync<IOException>(() =>
                synchronization.SynchronizeAsync(admin, token)
            );
        Assert.Equal(
            CatalogOperationResult.SynchronizationRequired,
            await ProbeWrite(services, admin, token)
        );
        await using var db = services
            .GetRequiredService<IDbContextFactory<CatalogDbContext>>()
            .CreateDbContext();
        Assert.Empty(await db.PrimaryTags.ToListAsync());
        Assert.Empty(await db.Products.ToListAsync());
        Assert.Empty(await db.ProductFiles.ToListAsync());
        var identity = Assert
            .Single((await new CatalogScanner(storage).ScanAsync()).Products)
            .ClaimedProductId;
        Assert.NotNull(identity);
        failure.Armed = false;
        Assert.Equal(
            CatalogOperationResult.Completed,
            await synchronization.SynchronizeAsync(admin, token)
        );
        Assert.Equal(identity, (await db.Products.AsNoTracking().SingleAsync()).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealSynchronizationSerializesWritesAndForceWaitsForStorage(bool force)
    {
        var admin = await SeedAsync();
        var entered = Signal();
        using var finish = new ManualResetEventSlim();
        var armed = false;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (!armed || point != StorageFaultPoint.Enumerate)
                    return;
                entered.TrySetResult();
                if (!finish.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException();
            }
        );
        await AddSynchronizationProduct(storage);
        await using var services = await SynchronizationServices(storage);
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var token = (await leases.ReserveAsync(admin)).Token!;
        armed = true;
        var running = Task.Run(() =>
            services.GetRequiredService<ICatalogSynchronization>().SynchronizeAsync(admin, token)
        );
        Task? pending = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            pending = force
                ? leases.ForceReleaseAsync(admin, token.Generation)
                : ProbeWrite(services, admin, token);
            await Task.Delay(100);
            Assert.False(pending.IsCompleted);
            Assert.Equal(CatalogLeaseResultCode.Busy, (await leases.ReserveAsync(admin)).Code);
        }
        finally
        {
            finish.Set();
        }
        if (force)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
            await pending!;
            var next = (await leases.ReserveAsync(admin)).Token!;
            Assert.Equal(
                CatalogOperationResult.SynchronizationRequired,
                await ProbeWrite(services, admin, next)
            );
            await using var db = services
                .GetRequiredService<IDbContextFactory<CatalogDbContext>>()
                .CreateDbContext();
            Assert.Empty(await db.Products.ToListAsync());
        }
        else
        {
            Assert.Equal(CatalogOperationResult.Completed, await running);
            Assert.Equal(
                CatalogOperationResult.Completed,
                await (Task<CatalogOperationResult>)pending!
            );
        }
    }
}
