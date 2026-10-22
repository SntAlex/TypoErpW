using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Infrastructure.Access;
using TypoErp.Infrastructure.Catalog;
using TypoErp.Infrastructure.Storage;

namespace TypoErp.Tests;

public sealed partial class CatalogLeaseReservationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerificationStatePersistsEachRunAndDistinguishesSkips(bool full)
    {
        var admin = await SeedAsync();
        var storage = new FakeStorage();
        await AddSynchronizationProduct(storage);
        await using var services = await SynchronizationServices(storage);
        var states = services.GetRequiredService<ICatalogVerificationState>();
        Assert.Null(await states.GetLatestAsync(admin));
        var acquired = await services
            .GetRequiredService<ICatalogSynchronization>()
            .AcquireAsync(admin);
        var token = acquired.Reservation.Token!;
        Assert.Equal(
            CatalogOperationResult.Completed,
            (await VerifyContent(services, admin, token, false)).Code
        );
        var first = await states.GetLatestAsync(admin);
        Assert.NotNull(first);
        Assert.Equal(CatalogVerificationPhase.Completed, first.Phase);
        Assert.Equal(new(2, 2, 2), first.Progress);
        Assert.Equal(
            CatalogOperationResult.Completed,
            (await VerifyContent(services, admin, token, full)).Code
        );
        var second = await states.GetLatestAsync(admin);
        Assert.NotNull(second);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(full, second.IsFull);
        Assert.Equal(CatalogVerificationPhase.Completed, second.Phase);
        Assert.Equal(CatalogOperationResult.Completed, second.Result);
        Assert.Equal(new(2, 2, full ? 2 : 0), second.Progress);
        Assert.Null(second.Error);
        Assert.True(second.FinishedAt >= second.StartedAt);
        // A new service provider/context observes durable state, not a singleton cache.
        var registrations = new ServiceCollection();
        registrations.AddSingleton(services.GetRequiredService<IEmployeeAccess>());
        registrations.AddSingleton(
            services.GetRequiredService<IDbContextFactory<CatalogDbContext>>()
        );
        registrations.AddCatalogSynchronization(_ => "/storage/catalog");
        await using var fresh = registrations.BuildServiceProvider();
        Assert.Equal(
            second,
            await fresh.GetRequiredService<ICatalogVerificationState>().GetLatestAsync(admin)
        );
        await using var db = services
            .GetRequiredService<IDbContextFactory<CatalogDbContext>>()
            .CreateDbContext();
        Assert.Equal(2, await db.VerificationRuns.CountAsync());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task VerificationStateFailureOrCancellationPreservesCheckpoint(
        bool full,
        bool cancel
    )
    {
        var admin = await SeedAsync();
        var storage = new FakeStorage();
        await AddSynchronizationProduct(storage);
        await using var services = await SynchronizationServices(storage);
        var acquired = await services
            .GetRequiredService<ICatalogSynchronization>()
            .AcquireAsync(admin);
        using var stop = new CancellationTokenSource();
        var error = await Record.ExceptionAsync(() =>
            VerifyContent(
                services,
                admin,
                acquired.Reservation.Token!,
                full,
                stop.Token,
                value =>
                {
                    if (value.ProcessedFiles != 1)
                        return;
                    if (cancel)
                        stop.Cancel();
                    else
                        throw new IOException("секрет /storage/secret пароль");
                }
            )
        );
        Assert.NotNull(error);
        if (cancel)
            Assert.IsAssignableFrom<OperationCanceledException>(error);
        else
            Assert.IsType<IOException>(error);
        var state = await services
            .GetRequiredService<ICatalogVerificationState>()
            .GetLatestAsync(admin);
        Assert.NotNull(state);
        Assert.Equal(
            cancel ? CatalogVerificationPhase.Cancelled : CatalogVerificationPhase.Failed,
            state.Phase
        );
        Assert.Equal(new(2, 1, 1), state.Progress);
        Assert.Null(state.Result);
        Assert.NotNull(state.FinishedAt);
        Assert.Equal(
            cancel ? "Проверка отменена." : "Проверка не завершена из-за ошибки.",
            state.Error
        );
        await using var db = services
            .GetRequiredService<IDbContextFactory<CatalogDbContext>>()
            .CreateDbContext();
        Assert.Equal(
            1,
            await db.ProductFiles.CountAsync(f => f.HashTrust == HashTrustState.Verified)
        );
    }

    [Theory]
    [InlineData("anonymous")]
    [InlineData("expired")]
    [InlineData("stamp")]
    [InlineData("disabled")]
    [InlineData("no-view")]
    [InlineData("revoked")]
    public async Task VerificationStateRequiresCurrentView(string scenario)
    {
        var admin = await SeedAsync();
        await using var services = await SynchronizationServices(new FakeStorage());
        var acquired = await services
            .GetRequiredService<ICatalogSynchronization>()
            .AcquireAsync(admin);
        await VerifyContent(services, admin, acquired.Reservation.Token!, true);
        var reader = await EmployeeAsync(services, admin, EmployeePermission.View);
        var states = services.GetRequiredService<ICatalogVerificationState>();
        Assert.NotNull(await states.GetLatestAsync(reader));
        AccessSession? requester = scenario switch
        {
            "anonymous" => null,
            "expired" => reader with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) },
            "stamp" => reader with { SecurityStamp = "stale" },
            "no-view" => await EmployeeAsync(services, admin, EmployeePermission.Synchronize),
            _ => reader,
        };
        if (scenario == "disabled")
        {
            await using var scope = services.CreateAsyncScope();
            await scope
                .ServiceProvider.GetRequiredService<AccessDbContext>()
                .Users.Where(x => x.Id == reader.EmployeeId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsEnabled, false));
        }
        if (scenario == "revoked")
        {
            await using var scope = services.CreateAsyncScope();
            await scope
                .ServiceProvider.GetRequiredService<AccessDbContext>()
                .UserClaims.Where(x => x.UserId == reader.EmployeeId && x.ClaimValue == "View")
                .ExecuteDeleteAsync();
        }
        Assert.Null(await states.GetLatestAsync(requester));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerificationStateRefusalDoesNotReplaceLastRun(bool full)
    {
        var admin = await SeedAsync();
        await using var services = await SynchronizationServices(new FakeStorage());
        var acquired = await services
            .GetRequiredService<ICatalogSynchronization>()
            .AcquireAsync(admin);
        var token = acquired.Reservation.Token!;
        await VerifyContent(services, admin, token, full);
        var states = services.GetRequiredService<ICatalogVerificationState>();
        var before = await states.GetLatestAsync(admin);
        Assert.Equal(
            CatalogOperationResult.Denied,
            (await VerifyContent(services, null, token, full)).Code
        );
        Assert.Equal(
            CatalogOperationResult.LeaseLost,
            (
                await VerifyContent(
                    services,
                    admin,
                    token with
                    {
                        Generation = token.Generation + 1,
                    },
                    full
                )
            ).Code
        );
        Assert.Equal(before, await states.GetLatestAsync(admin));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            states.GetLatestAsync(admin, stop.Token)
        );
    }

    [Fact]
    public async Task VerificationStateReadsRunningProgressWithoutStorageGateOrHeartbeat()
    {
        var admin = await SeedAsync();
        var entered = Signal();
        using var finish = new ManualResetEventSlim();
        var armed = false;
        var accesses = 0;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                accesses++;
                if (!armed || point != StorageFaultPoint.OpenRead)
                    return;
                entered.TrySetResult();
                if (!finish.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException();
            }
        );
        await AddSynchronizationProduct(storage);
        await using var services = await SynchronizationServices(storage);
        var acquired = await services
            .GetRequiredService<ICatalogSynchronization>()
            .AcquireAsync(admin);
        var reader = await EmployeeAsync(services, admin, EmployeePermission.View);
        armed = true;
        var running = Task.Run(() =>
            VerifyContent(services, admin, acquired.Reservation.Token!, true)
        );
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var before = await ReadAsync();
            var accessesBefore = accesses;
            var state = await services
                .GetRequiredService<ICatalogVerificationState>()
                .GetLatestAsync(reader)
                .WaitAsync(TimeSpan.FromSeconds(2));
            Assert.NotNull(state);
            Assert.Equal(CatalogVerificationPhase.Running, state.Phase);
            Assert.Equal(new(2, 0, 0), state.Progress);
            Assert.Null(state.Result);
            Assert.Null(state.FinishedAt);
            Assert.Equal(accessesBefore, accesses);
            var after = await ReadAsync();
            Assert.Equal(before.HeartbeatAt, after.HeartbeatAt);
            Assert.Equal(before.ExpiresAt, after.ExpiresAt);
        }
        finally
        {
            armed = false;
            finish.Set();
            await running;
        }
    }

    private sealed class VerificationStateSaveFailure(string point) : SaveChangesInterceptor
    {
        private bool failed;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            var record = eventData
                .Context!.ChangeTracker.Entries<CatalogVerificationRecord>()
                .Select(entry => entry.Entity)
                .SingleOrDefault();
            if (
                !failed
                && record is not null
                && (
                    point switch
                    {
                        "start" => record.TotalFiles is null,
                        "cleanup" => record.Phase == CatalogVerificationPhase.Failed,
                        "progress" => record.Phase == CatalogVerificationPhase.Running
                            && record.ProcessedFiles == 1,
                        _ => record.Phase == CatalogVerificationPhase.Completed,
                    }
                )
            )
            {
                failed = true;
                throw new IOException("Сбой сохранения состояния.");
            }
            return ValueTask.FromResult(result);
        }
    }

    [Theory]
    [InlineData("start", 0)]
    [InlineData("progress", 1)]
    [InlineData("finish", 2)]
    public async Task VerificationStateSaveFailureCannotConfirmSuccess(string point, int committed)
    {
        var admin = await SeedAsync();
        var storage = new FakeStorage();
        await AddSynchronizationProduct(storage);
        await using var services = await SynchronizationServices(
            storage,
            new VerificationStateSaveFailure(point)
        );
        var acquired = await services
            .GetRequiredService<ICatalogSynchronization>()
            .AcquireAsync(admin);
        await Assert.ThrowsAsync<IOException>(() =>
            VerifyContent(services, admin, acquired.Reservation.Token!, true)
        );
        var state = await services
            .GetRequiredService<ICatalogVerificationState>()
            .GetLatestAsync(admin);
        if (point == "start")
            Assert.Null(state);
        else
        {
            Assert.NotNull(state);
            Assert.Equal(CatalogVerificationPhase.Failed, state.Phase);
            Assert.Null(state.Result);
            Assert.Equal(committed, state.Progress!.CheckedFiles);
        }
        await using var db = services
            .GetRequiredService<IDbContextFactory<CatalogDbContext>>()
            .CreateDbContext();
        Assert.Equal(
            committed,
            await db.ProductFiles.CountAsync(f => f.HashTrust == HashTrustState.Verified)
        );
    }

    [Fact]
    public async Task VerificationStateCleanupFailurePreservesOriginalErrorAndUnfinishedState()
    {
        var admin = await SeedAsync();
        var storage = new FakeStorage();
        await AddSynchronizationProduct(storage);
        await using var services = await SynchronizationServices(
            storage,
            new VerificationStateSaveFailure("cleanup")
        );
        var acquired = await services
            .GetRequiredService<ICatalogSynchronization>()
            .AcquireAsync(admin);
        var original = new IOException("Исходная ошибка observer.");
        var error = await Assert.ThrowsAsync<IOException>(() =>
            VerifyContent(
                services,
                admin,
                acquired.Reservation.Token!,
                true,
                progress: value =>
                {
                    if (value.ProcessedFiles == 1)
                        throw original;
                }
            )
        );
        Assert.Same(original, error);
        var state = await services
            .GetRequiredService<ICatalogVerificationState>()
            .GetLatestAsync(admin);
        Assert.NotNull(state);
        Assert.Equal(CatalogVerificationPhase.Running, state.Phase);
        Assert.Equal(new(2, 1, 1), state.Progress);
        Assert.Null(state.Result);
        Assert.Null(state.FinishedAt);
    }
}
