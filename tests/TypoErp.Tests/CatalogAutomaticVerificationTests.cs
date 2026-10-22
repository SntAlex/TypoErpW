using Microsoft.Extensions.DependencyInjection;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Infrastructure.Storage;
using TypoErp.Web.Catalog;

namespace TypoErp.Tests;

public sealed partial class CatalogLeaseReservationTests
{
    [Theory]
    [InlineData("acquire")]
    [InlineData("manual")]
    [InlineData("settings")]
    public async Task SuccessfulSynchronizationAutomaticallyStartsInitialVerification(
        string trigger
    )
    {
        var admin = await SeedAsync();
        var storage = new FakeStorage();
        await AddSynchronizationProduct(storage);
        await using var services = await SynchronizationServices(
            storage,
            backgroundVerification: true
        );
        var worker = services.GetRequiredService<CatalogVerificationWorker>();
        var sync = services.GetRequiredService<ICatalogSynchronization>();
        var prepared = trigger == "settings" ? await sync.AcquireAsync(admin) : null;
        await worker.StartAsync(default);
        try
        {
            if (trigger == "acquire")
                Assert.True((await sync.AcquireAsync(admin)).IsSynchronized);
            else
            {
                var token =
                    prepared?.Reservation.Token
                    ?? (
                        await services
                            .GetRequiredService<ICatalogLeaseReservations>()
                            .ReserveAsync(admin)
                    ).Token!;
                if (trigger == "manual")
                    Assert.Equal(
                        CatalogOperationResult.Completed,
                        await sync.SynchronizeAsync(admin, token)
                    );
                else
                {
                    var settings = services.GetRequiredService<ICatalogSynchronizationSettings>();
                    Assert.Equal(
                        CatalogOperationResult.Completed,
                        await settings.SaveAsync(admin, token, (await settings.ReadAsync(admin))!)
                    );
                }
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            CatalogVerificationState? state;
            do
            {
                await Task.Delay(20, timeout.Token);
                state = await services
                    .GetRequiredService<ICatalogVerificationState>()
                    .GetLatestAsync(admin, timeout.Token);
            } while (state is null || state.Phase == CatalogVerificationPhase.Running);
            Assert.False(state.IsFull);
            Assert.Equal(CatalogVerificationPhase.Completed, state.Phase);
            Assert.Equal(new(2, 2, 2), state.Progress);
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    [Fact]
    public async Task AutomaticRetrySkipsVerifiedFilesWhileManualFullStillReadsThem()
    {
        var admin = await SeedAsync();
        var storage = new FakeStorage();
        await AddSynchronizationProduct(storage);
        await using var services = await SynchronizationServices(
            storage,
            backgroundVerification: true
        );
        var worker = services.GetRequiredService<CatalogVerificationWorker>();
        // Prepare persisted checkpoints before starting the host, as after a previous run.
        var sync = services.GetRequiredService<ICatalogSynchronization>();
        var acquisition = await sync.AcquireAsync(admin);
        var token = acquisition.Reservation.Token!;
        Assert.True(acquisition.IsSynchronized);
        Assert.Equal(
            CatalogOperationResult.Completed,
            await services
                .GetRequiredService<ICatalogContentVerification>()
                .RunInitialAsync(admin, token)
        );
        var old = (
            await services.GetRequiredService<ICatalogVerificationState>().GetLatestAsync(admin)
        )!;
        await worker.StartAsync(default);
        try
        {
            Assert.Equal(
                CatalogOperationResult.Completed,
                await sync.SynchronizeAsync(admin, token)
            );
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            CatalogVerificationState? state;
            do
            {
                await Task.Delay(20, timeout.Token);
                state = await services
                    .GetRequiredService<ICatalogVerificationState>()
                    .GetLatestAsync(admin, timeout.Token);
            } while (
                state is null
                || state.Id == old.Id
                || state.Phase == CatalogVerificationPhase.Running
            );
            Assert.Equal(CatalogVerificationPhase.Completed, state.Phase);
            Assert.False(state.IsFull);
            Assert.Equal(new(2, 2, 0), state.Progress);
            // Await worker availability after the persisted terminal update.
            Task<CatalogVerificationCommandResult>? full;
            do
            {
                await Task.Delay(10, timeout.Token);
                full = worker.TryStartFull(admin, token);
            } while (full is null);
            Assert.Equal(2, (await full.WaitAsync(timeout.Token)).Result!.CheckedFiles);
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    [Fact]
    public async Task FailedStructuralSynchronizationDoesNotScheduleHashing()
    {
        var admin = await SeedAsync();
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (point == StorageFaultPoint.Enumerate)
                    throw new IOException("Ошибка перечисления");
            }
        );
        await using var services = await SynchronizationServices(
            storage,
            backgroundVerification: true
        );
        var worker = services.GetRequiredService<CatalogVerificationWorker>();
        await worker.StartAsync(default);
        try
        {
            Assert.False(
                (
                    await services.GetRequiredService<ICatalogSynchronization>().AcquireAsync(admin)
                ).IsSynchronized
            );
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
