using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Infrastructure.Access;
using TypoErp.Infrastructure.Catalog;
using TypoErp.Infrastructure.Storage;
using TypoErp.Web.Catalog;

namespace TypoErp.Tests;

public sealed partial class CatalogLeaseReservationTests
{
    [Theory]
    [InlineData(EmployeePermission.Create, false)]
    [InlineData(EmployeePermission.Edit, false)]
    [InlineData(EmployeePermission.Delete, false)]
    [InlineData(EmployeePermission.Edit, true)]
    public async Task AutomaticHashingUsesLeaseRightsWithoutManualSynchronization(
        EmployeePermission permission,
        bool settingsTrigger
    )
    {
        var admin = await SeedAsync();
        var storage = new FakeStorage();
        await AddSynchronizationProduct(storage);
        await using var services = await SynchronizationServices(
            storage,
            backgroundVerification: true
        );
        var actor = await EmployeeAsync(services, admin, EmployeePermission.View, permission);
        var sync = services.GetRequiredService<ICatalogSynchronization>();
        var worker = services.GetRequiredService<CatalogVerificationWorker>();
        var prepared = settingsTrigger ? await sync.AcquireAsync(actor) : null;
        await worker.StartAsync(default);
        try
        {
            var acquisition = prepared ?? await sync.AcquireAsync(actor);
            Assert.True(acquisition.IsSynchronized);
            var token = acquisition.Reservation.Token!;
            if (settingsTrigger)
            {
                var settings = services.GetRequiredService<ICatalogSynchronizationSettings>();
                Assert.Equal(
                    CatalogOperationResult.Completed,
                    await settings.SaveAsync(actor, token, (await settings.ReadAsync(actor))!)
                );
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            CatalogVerificationState? state;
            do
            {
                await Task.Delay(20, timeout.Token);
                state = await services
                    .GetRequiredService<ICatalogVerificationState>()
                    .GetLatestAsync(actor, timeout.Token);
            } while (state is null || state.Phase == CatalogVerificationPhase.Running);
            Assert.False(state.IsFull);
            Assert.Equal(CatalogVerificationPhase.Completed, state.Phase);
            Assert.Equal(CatalogOperationResult.Completed, state.Result);
            Assert.Equal(new(2, 2, 2), state.Progress);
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
                    Assert.Equal(TimeSpan.Zero, file.ContentCheckedAt!.Value.Offset);
                }
            );
            Assert.Equal(CatalogOperationResult.Denied, await sync.SynchronizeAsync(actor, token));
            Assert.Equal(
                CatalogOperationResult.Denied,
                await services
                    .GetRequiredService<ICatalogContentVerification>()
                    .RunInitialAsync(actor, token)
            );
            Task<CatalogVerificationCommandResult>? full;
            do
            {
                await Task.Delay(10, timeout.Token);
                full = worker.TryStartFull(actor, token);
            } while (full is null);
            Assert.Equal(
                CatalogOperationResult.Denied,
                (await full.WaitAsync(timeout.Token)).Result!.Code
            );
            Assert.Equal(
                CatalogOperationResult.Completed,
                await services
                    .GetRequiredService<ICatalogOperations>()
                    .ExecuteAsync(actor, token, permission, _ => Task.CompletedTask)
            );
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    [Theory]
    [InlineData("revoked")]
    [InlineData("expired")]
    [InlineData("stamp")]
    [InlineData("generation")]
    [InlineData("unready")]
    public async Task AutomaticHostRechecksAccessAndLeaseBeforeReading(string scenario)
    {
        var admin = await SeedAsync();
        var reads = 0;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (point == StorageFaultPoint.OpenRead)
                    Interlocked.Increment(ref reads);
            }
        );
        await AddSynchronizationProduct(storage);
        await using var services = await SynchronizationServices(
            storage,
            backgroundVerification: true
        );
        var actor = await EmployeeAsync(
            services,
            admin,
            EmployeePermission.View,
            EmployeePermission.Edit
        );
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var token =
            scenario == "unready"
                ? (await leases.ReserveAsync(actor)).Token!
                : (await services.GetRequiredService<ICatalogSynchronization>().AcquireAsync(actor))
                    .Reservation
                    .Token!;
        if (scenario == "generation")
            token = token with { Generation = token.Generation + 1 };
        if (scenario == "expired")
            actor = actor with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) };
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
            if (scenario == "revoked")
                await db
                    .UserClaims.Where(x => x.UserId == actor.EmployeeId && x.ClaimValue == "Edit")
                    .ExecuteDeleteAsync();
            if (scenario == "stamp")
                await db
                    .Users.Where(x => x.Id == actor.EmployeeId)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.SecurityStamp, "changed"));
        }
        reads = 0;
        var worker = services.GetRequiredService<CatalogVerificationWorker>();
        await worker.StartAsync(default);
        try
        {
            Assert.True(worker.TryStartInitial(actor, token));
            // Wait for capacity to return; the following denied full command is a completion barrier.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            Task<CatalogVerificationCommandResult>? barrier;
            do
            {
                await Task.Delay(10, timeout.Token);
                barrier = worker.TryStartFull(actor, token);
            } while (barrier is null);
            Assert.Equal(
                CatalogOperationResult.Denied,
                (await barrier.WaitAsync(timeout.Token)).Result!.Code
            );
            Assert.Equal(0, reads);
            Assert.Null(
                await services.GetRequiredService<ICatalogVerificationState>().GetLatestAsync(admin)
            );
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }
}
