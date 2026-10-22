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
    private static async Task<CatalogContentVerificationResult> VerifyContent(
        ServiceProvider services,
        AccessSession? session,
        CatalogLeaseToken token,
        bool full,
        CancellationToken cancellationToken = default,
        Action<CatalogVerificationRunProgress>? progress = null,
        bool isAutomatic = false
    )
    {
        var verification = services.GetRequiredService<ICatalogContentVerification>();
        return full
            ? await verification.RunFullAsync(session, token, cancellationToken, progress)
            : new(
                await verification.RunInitialAsync(
                    session,
                    token,
                    cancellationToken,
                    progress,
                    isAutomatic
                )
            );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContentVerificationCommitsResumesAndForcesNewReads(bool employee)
    {
        var admin = await SeedAsync();
        var reads = 0;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (point == StorageFaultPoint.OpenRead)
                    reads++;
            }
        );
        await AddSynchronizationProduct(storage);
        await using var services = await SynchronizationServices(storage);
        var actor = employee
            ? await EmployeeAsync(
                services,
                admin,
                EmployeePermission.Edit,
                EmployeePermission.Synchronize
            )
            : admin;
        var acquisition = await services
            .GetRequiredService<ICatalogSynchronization>()
            .AcquireAsync(actor);
        Assert.True(acquisition.IsSynchronized);
        var token = acquisition.Reservation.Token!;
        var state = services.GetRequiredService<ICatalogSynchronizationState>();
        var before = await state.GetStateAsync(admin);
        reads = 0;
        Assert.Equal(
            CatalogOperationResult.Completed,
            (await VerifyContent(services, actor, token, false)).Code
        );
        Assert.Equal(2, reads);
        await using var db = services
            .GetRequiredService<IDbContextFactory<CatalogDbContext>>()
            .CreateDbContext();
        var files = await db.ProductFiles.AsNoTracking().ToArrayAsync();
        Assert.Equal(2, files.Length);
        Assert.All(
            files,
            file =>
            {
                Assert.Equal(HashTrustState.Verified, file.HashTrust);
                Assert.Matches("^[0-9a-f]{64}$", file.Sha256!);
                Assert.NotNull(file.ContentCheckedAt);
            }
        );
        Assert.Equal(
            CatalogOperationResult.Completed,
            (await VerifyContent(services, actor, token, false)).Code
        );
        Assert.Equal(2, reads);
        for (var i = 0; i < 2; i++)
        {
            var result = await VerifyContent(services, actor, token, true);
            Assert.Equal(CatalogOperationResult.Completed, result.Code);
            Assert.Equal(2, result.CheckedFiles);
        }
        Assert.Equal(6, reads);
        Assert.Equal(before, await state.GetStateAsync(admin));
        Assert.Equal(CatalogOperationResult.Completed, await ProbeWrite(services, actor, token));
    }

    [Theory]
    [InlineData(false, "anonymous")]
    [InlineData(true, "anonymous")]
    [InlineData(false, "expired")]
    [InlineData(true, "expired")]
    [InlineData(false, "permission")]
    [InlineData(true, "permission")]
    [InlineData(false, "owner")]
    [InlineData(true, "owner")]
    [InlineData(false, "generation")]
    [InlineData(true, "generation")]
    [InlineData(false, "unready")]
    [InlineData(true, "unready")]
    [InlineData(false, "released")]
    [InlineData(true, "released")]
    public async Task ContentVerificationRejectsBeforeStorage(bool full, string scenario)
    {
        var admin = await SeedAsync();
        var accesses = 0;
        var storage = new FakeStorage(fault: (_, _) => accesses++);
        await AddSynchronizationProduct(storage);
        await using var services = await SynchronizationServices(storage);
        var actor =
            scenario == "permission"
                ? await EmployeeAsync(services, admin, EmployeePermission.Edit)
                : admin;
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var token = (await leases.ReserveAsync(actor)).Token!;
        if (scenario != "unready")
            Assert.Equal(
                CatalogOperationResult.Completed,
                await services
                    .GetRequiredService<ICatalogOperations>()
                    .SynchronizeAsync(actor, token, _ => Task.CompletedTask)
            );
        AccessSession? requester = scenario switch
        {
            "anonymous" => null,
            "expired" => actor with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) },
            "owner" => await EmployeeAsync(
                services,
                admin,
                EmployeePermission.Edit,
                EmployeePermission.Synchronize
            ),
            _ => actor,
        };
        if (scenario == "generation")
            token = token with { Generation = token.Generation + 1 };
        if (scenario == "released")
            await leases.ReleaseAsync(actor, token);
        accesses = 0;
        var result = await VerifyContent(
            services,
            requester,
            token,
            full,
            progress: _ => Assert.Fail("Отказанный вызов не должен публиковать прогресс.")
        );
        Assert.Equal(
            scenario switch
            {
                "owner" or "generation" or "released" => CatalogOperationResult.LeaseLost,
                "unready" => CatalogOperationResult.SynchronizationRequired,
                _ => CatalogOperationResult.Denied,
            },
            result.Code
        );
        Assert.Null(result.CheckedFiles);
        Assert.Equal(0, accesses);
        Assert.Null(
            await services.GetRequiredService<ICatalogVerificationState>().GetLatestAsync(admin)
        );
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ContentVerificationFailureRequiresSynchronizationBeforeRetry(
        bool full,
        bool cancel
    )
    {
        var admin = await SeedAsync();
        using var stop = new CancellationTokenSource();
        var armed = false;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (!armed || point != StorageFaultPoint.OpenRead)
                    return;
                if (cancel)
                    stop.Cancel();
                else
                    throw new IOException("Сбой чтения.");
            }
        );
        await AddSynchronizationProduct(storage);
        await using var services = await SynchronizationServices(storage);
        var synchronization = services.GetRequiredService<ICatalogSynchronization>();
        var acquired = await synchronization.AcquireAsync(admin);
        Assert.True(acquired.IsSynchronized);
        var token = acquired.Reservation.Token!;
        armed = true;
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                VerifyContent(services, admin, token, full, stop.Token)
            );
        else
            await Assert.ThrowsAsync<IOException>(() =>
                VerifyContent(services, admin, token, full)
            );
        armed = false;
        var failedState = await services
            .GetRequiredService<ICatalogVerificationState>()
            .GetLatestAsync(admin);
        Assert.NotNull(failedState);
        Assert.Equal(
            cancel ? CatalogVerificationPhase.Cancelled : CatalogVerificationPhase.Failed,
            failedState.Phase
        );
        Assert.Equal(new(2, 0, 0), failedState.Progress);
        Assert.Null(failedState.Result);
        Assert.NotNull(failedState.FinishedAt);
        Assert.Equal(
            CatalogOperationResult.SynchronizationRequired,
            (await VerifyContent(services, admin, token, full)).Code
        );
        Assert.Equal(
            CatalogOperationResult.SynchronizationRequired,
            await ProbeWrite(services, admin, token)
        );
        await using var db = services
            .GetRequiredService<IDbContextFactory<CatalogDbContext>>()
            .CreateDbContext();
        Assert.All(
            await db.ProductFiles.ToArrayAsync(),
            file => Assert.Equal(HashTrustState.Unknown, file.HashTrust)
        );
        Assert.Equal(
            CatalogOperationResult.Completed,
            await synchronization.SynchronizeAsync(admin, token)
        );
        Assert.Equal(
            CatalogOperationResult.Completed,
            (await VerifyContent(services, admin, token, full)).Code
        );
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public async Task ContentVerificationSerializesWritesAndForceWaitsForIO(
        bool full,
        bool force,
        bool isAutomatic = false
    )
    {
        var admin = await SeedAsync();
        var entered = Signal();
        using var finish = new ManualResetEventSlim();
        var armed = false;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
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
        Assert.True(acquired.IsSynchronized);
        var token = acquired.Reservation.Token!;
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        armed = true;
        var running = Task.Run(() =>
            VerifyContent(services, admin, token, full, isAutomatic: isAutomatic)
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
            Assert.Equal(
                CatalogLeaseResultCode.Released,
                (await (Task<CatalogLeaseResult>)pending!).Code
            );
            Assert.Equal(
                CatalogOperationResult.LeaseLost,
                (await VerifyContent(services, admin, token, full, isAutomatic: isAutomatic)).Code
            );
        }
        else
        {
            Assert.Equal(CatalogOperationResult.Completed, (await running).Code);
            Assert.Equal(
                CatalogOperationResult.Completed,
                await (Task<CatalogOperationResult>)pending!
            );
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public async Task ContentVerificationRechecksRevokedPermission(
        bool full,
        bool waitForHeartbeat,
        bool isAutomatic = false
    )
    {
        var admin = await SeedAsync();
        var entered = Signal();
        using var finish = new ManualResetEventSlim();
        var armed = false;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (!armed || point != StorageFaultPoint.OpenRead)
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
            isAutomatic ? EmployeePermission.View : EmployeePermission.Synchronize
        );
        var acquired = await services
            .GetRequiredService<ICatalogSynchronization>()
            .AcquireAsync(actor);
        Assert.True(acquired.IsSynchronized);
        var token = acquired.Reservation.Token!;
        armed = true;
        var running = Task.Run(() =>
            VerifyContent(services, actor, token, full, isAutomatic: isAutomatic)
        );
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await using var scope = services.CreateAsyncScope();
            var access = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
            await access
                .UserClaims.Where(x =>
                    x.UserId == actor.EmployeeId
                    && x.ClaimValue == (isAutomatic ? "Edit" : "Synchronize")
                )
                .ExecuteDeleteAsync();
            if (waitForHeartbeat)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (
                    !await access.Audit.AnyAsync(
                        x =>
                            x.EmployeeId == actor.EmployeeId
                            && x.Action
                                == (isAutomatic ? "CatalogLease.Renew" : "Access.Synchronize")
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
                var result = await running;
                Assert.Equal(CatalogOperationResult.Denied, result.Code);
                Assert.Null(result.CheckedFiles);
            }
            catch (OperationCanceledException) { } // Heartbeat can detect revocation first.
        }
        if (isAutomatic)
        {
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
            db.UserClaims.Add(
                new()
                {
                    UserId = actor.EmployeeId,
                    ClaimType = "typoerp:permission",
                    ClaimValue = "Edit",
                }
            );
            await db.SaveChangesAsync();
        }
        Assert.Equal(
            CatalogOperationResult.SynchronizationRequired,
            await ProbeWrite(services, actor, token)
        );
    }

    private sealed class VerificationCompletionHook : SaveChangesInterceptor
    {
        public Func<Task>? AfterLastSave { get; set; }
        private int saves;

        public override async ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData,
            int result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                AfterLastSave is not null
                && eventData.Context!.ChangeTracker.Entries<ProductFileRecord>().Any()
                && ++saves == 2
            )
                await AfterLastSave();
            return result;
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task ContentVerificationLateRefusalDoesNotReturnSuccessAfterCommits(
        bool full,
        bool loseLease,
        bool knownConflict = false
    )
    {
        var admin = await SeedAsync();
        var storage = new FakeStorage();
        await AddSynchronizationProduct(storage);
        var hook = new VerificationCompletionHook();
        await using var services = await SynchronizationServices(storage, hook);
        // Exclude heartbeat races to exercise the final checks deterministically.
        services
            .GetRequiredService<Microsoft.Extensions.Options.IOptions<CatalogLeaseOptions>>()
            .Value.HeartbeatIntervalSeconds = 120;
        var actor = await EmployeeAsync(
            services,
            admin,
            EmployeePermission.Edit,
            EmployeePermission.Synchronize
        );
        var acquired = await services
            .GetRequiredService<ICatalogSynchronization>()
            .AcquireAsync(actor);
        Assert.True(acquired.IsSynchronized);
        var token = acquired.Reservation.Token!;
        if (knownConflict)
        {
            await using var catalog = services
                .GetRequiredService<IDbContextFactory<CatalogDbContext>>()
                .CreateDbContext();
            catalog.Candidates.Add(new ProductCandidate { RelativePath = "тег/47к конфликт" });
            await catalog.SaveChangesAsync();
        }
        hook.AfterLastSave = async () =>
        {
            await using var scope = services.CreateAsyncScope();
            var access = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
            if (loseLease)
                await access.CatalogLeaseReservations.ExecuteUpdateAsync(setters =>
                    setters
                        .SetProperty(row => row.AcquiredAt, DateTimeOffset.UtcNow.AddMinutes(-3))
                        .SetProperty(row => row.HeartbeatAt, DateTimeOffset.UtcNow.AddMinutes(-2))
                        .SetProperty(row => row.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1))
                );
            else
                await access
                    .UserClaims.Where(x =>
                        x.UserId == actor.EmployeeId && x.ClaimValue == "Synchronize"
                    )
                    .ExecuteDeleteAsync();
        };
        var checkpoints = new List<CatalogVerificationRunProgress>();
        var result = await VerifyContent(services, actor, token, full, progress: checkpoints.Add);
        Assert.Equal(new(2, 0, 0), checkpoints[0]);
        Assert.Equal(new(2, 2, 2), checkpoints[^1]);
        Assert.Equal(
            loseLease ? CatalogOperationResult.LeaseLost : CatalogOperationResult.Denied,
            result.Code
        );
        Assert.Null(result.CheckedFiles);
        var persisted = await services
            .GetRequiredService<ICatalogVerificationState>()
            .GetLatestAsync(admin);
        Assert.NotNull(persisted);
        Assert.Equal(CatalogVerificationPhase.Rejected, persisted.Phase);
        Assert.Equal(result.Code, persisted.Result);
        Assert.Equal(new(2, 2, 2), persisted.Progress);
        Assert.NotNull(persisted.FinishedAt);
        await using var db = services
            .GetRequiredService<IDbContextFactory<CatalogDbContext>>()
            .CreateDbContext();
        var files = await db.ProductFiles.AsNoTracking().ToArrayAsync();
        Assert.Equal(2, files.Length);
        Assert.All(files, file => Assert.Equal(HashTrustState.Verified, file.HashTrust));
        if (!loseLease)
            Assert.Equal(
                CatalogOperationResult.SynchronizationRequired,
                await ProbeWrite(services, actor, token)
            );
    }
}
