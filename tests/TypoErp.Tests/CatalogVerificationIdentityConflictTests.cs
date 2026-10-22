using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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
    [InlineData(false)]
    [InlineData(true)]
    public async Task KnownIdentityConflictPreservesReadyLeaseWithoutVerifyingAmbiguousFiles(
        bool previouslyVerified
    )
    {
        var admin = await SeedAsync();
        var reads = new List<string>();
        var storage = new FakeStorage(
            fault: (point, key) =>
            {
                if (point == StorageFaultPoint.OpenRead)
                    reads.Add(key.Path);
            }
        );
        await AddSynchronizationProduct(storage);
        await using var services = await SynchronizationServices(
            storage,
            backgroundVerification: true
        );
        var sync = services.GetRequiredService<ICatalogSynchronization>();
        var acquired = await sync.AcquireAsync(admin);
        Assert.True(acquired.IsSynchronized);
        var token = acquired.Reservation.Token!;
        if (previouslyVerified)
            Assert.Equal(
                CatalogOperationResult.Completed,
                await services
                    .GetRequiredService<ICatalogContentVerification>()
                    .RunInitialAsync(admin, token)
            );
        await using var db = services
            .GetRequiredService<IDbContextFactory<CatalogDbContext>>()
            .CreateDbContext();
        var original = await db.Products.AsNoTracking().SingleAsync();
        var oldFiles = await db.ProductFiles.AsNoTracking().OrderBy(x => x.Id).ToArrayAsync();
        await using (
            var identity = await storage.OpenReadAsync(
                new(StorageArea.Catalog, "тег/45к товар/.typoerp.json")
            )
        )
            await storage.CreateAsync(
                new(StorageArea.Catalog, "тег/47к копия/.typoerp.json"),
                identity,
                identity.Length
            );
        using (var input = new MemoryStream("abc"u8.ToArray()))
            await storage.CreateAsync(
                new(StorageArea.Catalog, "тег/46к здоровый/card_1.pdf"),
                input,
                3
            );
        var worker = services.GetRequiredService<CatalogVerificationWorker>();
        var stateReader = services.GetRequiredService<ICatalogVerificationState>();
        var previousId = (await stateReader.GetLatestAsync(admin))?.Id;
        reads.Clear();
        await worker.StartAsync(default);
        try
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                Assert.Equal(
                    CatalogOperationResult.Completed,
                    await sync.SynchronizeAsync(admin, token)
                );
                var state = await WaitForConflictRun(stateReader, admin, previousId);
                previousId = state.Id;
                Assert.False(state.IsFull);
                Assert.Equal(CatalogOperationResult.IdentityConflict, state.Result);
                Assert.Equal(new(4, 2, attempt == 0 ? 2 : 0), state.Progress);
                Assert.Equal(
                    CatalogOperationResult.Completed,
                    await ProbeWrite(services, admin, token)
                );
                var candidates = await db
                    .Candidates.AsNoTracking()
                    .OrderBy(x => x.RelativePath)
                    .ToArrayAsync();
                Assert.Equal(2, candidates.Length);
                Assert.All(
                    candidates,
                    candidate => Assert.Equal(original.Id, candidate.ClaimedProductId)
                );
                Assert.All(
                    candidates,
                    candidate => Assert.Contains("IdentityConflict", candidate.DiagnosticsJson)
                );
                var product = await db
                    .Products.AsNoTracking()
                    .SingleAsync(x => x.Id == original.Id);
                Assert.False(product.IsValid);
                Assert.Equal(original.RelativePath, product.RelativePath);
                var files = await db
                    .ProductFiles.AsNoTracking()
                    .Where(x => x.ProductId == original.Id)
                    .OrderBy(x => x.Id)
                    .ToArrayAsync();
                Assert.Equal(
                    oldFiles.Select(x => (x.Id, x.Sha256, x.ContentCheckedAt, x.HashTrust)),
                    files.Select(x => (x.Id, x.Sha256, x.ContentCheckedAt, x.HashTrust))
                );
            }
            // Structural scans must read identity JSON; ambiguous content is never hashed.
            Assert.DoesNotContain(reads, path => path == "тег/45к товар/card_1.pdf");
            var settings = services.GetRequiredService<ICatalogSynchronizationSettings>();
            Assert.Equal(
                CatalogOperationResult.Completed,
                await settings.SaveAsync(admin, token, (await settings.ReadAsync(admin))!)
            );
            await WaitForConflictRun(stateReader, admin, previousId);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            reads.Clear();
            Task<CatalogVerificationCommandResult>? full;
            do
            {
                await Task.Delay(10, timeout.Token);
                full = worker.TryStartFull(admin, token);
            } while (full is null);
            var outcome = await full.WaitAsync(timeout.Token);
            Assert.Equal(CatalogVerificationPhase.Rejected, outcome.Phase);
            Assert.Equal(CatalogOperationResult.IdentityConflict, outcome.Result!.Code);
            Assert.Null(outcome.Result.CheckedFiles);
            var fullState = await stateReader.GetLatestAsync(admin);
            Assert.True(fullState!.IsFull);
            Assert.Equal(CatalogVerificationPhase.Rejected, fullState.Phase);
            Assert.Equal(new(4, 2, 2), fullState.Progress);
            Assert.DoesNotContain(reads, path => path.StartsWith("тег/45к товар/"));
            Assert.DoesNotContain(reads, path => path.StartsWith("тег/47к копия/"));
            Assert.Equal(
                CatalogOperationResult.Completed,
                await ProbeWrite(services, admin, token)
            );
            await storage.DeleteAsync(new(StorageArea.Catalog, "тег/47к копия/.typoerp.json"));
            Assert.Equal(
                CatalogOperationResult.Completed,
                await sync.SynchronizeAsync(admin, token)
            );
            CatalogVerificationState? recovered;
            do
            {
                await Task.Delay(20, timeout.Token);
                recovered = await stateReader.GetLatestAsync(admin, timeout.Token);
            } while (
                recovered is null
                || recovered.Id == fullState.Id
                || recovered.Phase == CatalogVerificationPhase.Running
            );
            Assert.Equal(CatalogVerificationPhase.Completed, recovered.Phase);
            Assert.Equal(
                CatalogOperationResult.Completed,
                await ProbeWrite(services, admin, token)
            );
            Assert.Empty(await db.Candidates.AsNoTracking().ToArrayAsync());
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    [Theory]
    [InlineData("io", false)]
    [InlineData("io", true)]
    [InlineData("changed", false)]
    [InlineData("changed", true)]
    [InlineData("cancel", false)]
    [InlineData("cancel", true)]
    public async Task KnownConflictDoesNotHideRealFailureOnIndependentFile(
        string failure,
        bool full
    )
    {
        var admin = await SeedAsync();
        using var stop = new CancellationTokenSource();
        var armed = false;
        var storage = new FakeStorage(
            fault: (point, key) =>
            {
                if (
                    !armed
                    || point != StorageFaultPoint.OpenRead
                    || !key.Path.StartsWith("тег/46к здоровый/")
                )
                    return;
                if (failure == "io")
                    throw new IOException("Ошибка чтения независимого файла.");
                if (failure == "cancel")
                    stop.Cancel();
            }
        );
        await AddSynchronizationProduct(storage);
        await using var services = await SynchronizationServices(storage);
        var sync = services.GetRequiredService<ICatalogSynchronization>();
        var token = (await sync.AcquireAsync(admin)).Reservation.Token!;
        await using (
            var identity = await storage.OpenReadAsync(
                new(StorageArea.Catalog, "тег/45к товар/.typoerp.json")
            )
        )
            await storage.CreateAsync(
                new(StorageArea.Catalog, "тег/47к копия/.typoerp.json"),
                identity,
                identity.Length
            );
        using (var input = new MemoryStream("abc"u8.ToArray()))
            await storage.CreateAsync(
                new(StorageArea.Catalog, "тег/46к здоровый/card_1.pdf"),
                input,
                3
            );
        Assert.Equal(CatalogOperationResult.Completed, await sync.SynchronizeAsync(admin, token));
        if (failure == "changed")
            await storage.DeleteAsync(new(StorageArea.Catalog, "тег/46к здоровый/card_1.pdf"));
        armed = true;
        var verification = services.GetRequiredService<ICatalogContentVerification>();
        var error = await Record.ExceptionAsync(async () =>
        {
            if (full)
                await verification.RunFullAsync(admin, token, stop.Token);
            else
                await verification.RunInitialAsync(admin, token, stop.Token, isAutomatic: true);
        });
        if (failure == "cancel")
            Assert.IsAssignableFrom<OperationCanceledException>(error);
        else
            Assert.IsAssignableFrom<IOException>(error);
        Assert.Equal(
            CatalogOperationResult.SynchronizationRequired,
            await ProbeWrite(services, admin, token)
        );
        var state = await services
            .GetRequiredService<ICatalogVerificationState>()
            .GetLatestAsync(admin);
        Assert.Equal(
            failure == "cancel"
                ? CatalogVerificationPhase.Cancelled
                : CatalogVerificationPhase.Failed,
            state!.Phase
        );
        Assert.Null(state.Result);
    }

    private static async Task<CatalogVerificationState> WaitForConflictRun(
        ICatalogVerificationState reader,
        TypoErp.Application.Access.AccessSession admin,
        Guid? previousId
    )
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        CatalogVerificationState? state;
        do
        {
            await Task.Delay(20, timeout.Token);
            state = await reader.GetLatestAsync(admin, timeout.Token);
        } while (
            state is null
            || state.Id == previousId
            || state.Phase == CatalogVerificationPhase.Running
        );
        Assert.Equal(CatalogVerificationPhase.Rejected, state.Phase);
        return state;
    }
}
