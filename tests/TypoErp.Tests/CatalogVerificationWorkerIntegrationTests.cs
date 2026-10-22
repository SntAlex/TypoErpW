using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Infrastructure.Storage;
using TypoErp.Web.Catalog;

namespace TypoErp.Tests;

public sealed partial class CatalogLeaseReservationTests
{
    [Theory]
    [InlineData("success")]
    [InlineData("anonymous")]
    [InlineData("permission")]
    [InlineData("generation")]
    [InlineData("unready")]
    public async Task BackgroundFullVerificationUsesActualServerGuardsAndPersistence(
        string scenario
    )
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
        await using var services = await SynchronizationServices(storage);
        var actor =
            scenario == "permission"
                ? await EmployeeAsync(services, admin, EmployeePermission.Edit)
                : admin;
        var token = (
            await services.GetRequiredService<ICatalogLeaseReservations>().ReserveAsync(actor)
        ).Token!;
        if (scenario != "unready")
            Assert.Equal(
                CatalogOperationResult.Completed,
                scenario == "permission"
                    ? await services
                        .GetRequiredService<ICatalogOperations>()
                        .SynchronizeAsync(actor, token, _ => Task.CompletedTask)
                    : await services
                        .GetRequiredService<ICatalogSynchronization>()
                        .SynchronizeAsync(actor, token)
            );
        if (scenario == "generation")
            token = token with { Generation = token.Generation + 1 };
        reads = 0;
        using var worker = new CatalogVerificationWorker(
            services.GetRequiredService<ICatalogContentVerification>(),
            NullLogger<CatalogVerificationWorker>.Instance
        );
        await worker.StartAsync(default);
        try
        {
            var completion = worker.TryStartFull(scenario == "anonymous" ? null : actor, token);
            Assert.NotNull(completion);
            var outcome = await completion.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(
                scenario == "success"
                    ? CatalogVerificationPhase.Completed
                    : CatalogVerificationPhase.Rejected,
                outcome.Phase
            );
            Assert.Equal(
                scenario switch
                {
                    "success" => CatalogOperationResult.Completed,
                    "generation" => CatalogOperationResult.LeaseLost,
                    "unready" => CatalogOperationResult.SynchronizationRequired,
                    _ => CatalogOperationResult.Denied,
                },
                outcome.Result!.Code
            );
            var persisted = await services
                .GetRequiredService<ICatalogVerificationState>()
                .GetLatestAsync(admin);
            if (scenario == "success")
            {
                Assert.True(reads >= 2);
                Assert.Equal(2, outcome.Result.CheckedFiles);
                Assert.NotNull(persisted);
                Assert.True(persisted.IsFull);
                Assert.Equal(CatalogVerificationPhase.Completed, persisted.Phase);
                Assert.Equal(new(2, 2, 2), persisted.Progress);
            }
            else
            {
                Assert.Equal(0, reads);
                Assert.Null(outcome.Result.CheckedFiles);
                Assert.Null(persisted);
            }
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }
}
