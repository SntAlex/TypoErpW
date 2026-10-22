using Microsoft.EntityFrameworkCore;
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
    [InlineData("anonymous")]
    [InlineData("expired")]
    [InlineData("stamp")]
    [InlineData("disabled")]
    [InlineData("no-view")]
    public async Task VerificationProgressChecksCurrentView(string scenario)
    {
        var admin = await SeedAsync();
        await using var services = await SynchronizationServices(new FakeStorage());
        var reader = await EmployeeAsync(services, admin, EmployeePermission.View);
        var progress = services.GetRequiredService<ICatalogVerificationProgress>();
        Assert.Equal(new(0, 0), await progress.GetProgressAsync(reader));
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
        Assert.Null(await progress.GetProgressAsync(requester));
    }

    [Fact]
    public async Task VerificationProgressReadsCheckpointsWithoutStorageOrLeaseRenewal()
    {
        var admin = await SeedAsync();
        var accesses = 0;
        var storage = new FakeStorage(fault: (_, _) => accesses++);
        await AddSynchronizationProduct(storage);
        await using var services = await SynchronizationServices(storage);
        var reader = await EmployeeAsync(services, admin, EmployeePermission.View);
        var progress = services.GetRequiredService<ICatalogVerificationProgress>();
        Assert.Equal(new(0, 0), await progress.GetProgressAsync(reader));
        var acquisition = await services
            .GetRequiredService<ICatalogSynchronization>()
            .AcquireAsync(admin);
        Assert.True(acquisition.IsSynchronized);
        Assert.Equal(new(2, 0), await progress.GetProgressAsync(reader));
        Assert.Equal(
            CatalogOperationResult.Completed,
            await services
                .GetRequiredService<ICatalogContentVerification>()
                .RunInitialAsync(admin, acquisition.Reservation.Token!)
        );
        accesses = 0;
        var before = await ReadAsync();
        Assert.Equal(new(2, 2), await progress.GetProgressAsync(reader));
        Assert.Equal(0, accesses);
        var after = await ReadAsync();
        Assert.Equal(before.HeartbeatAt, after.HeartbeatAt);
        Assert.Equal(before.ExpiresAt, after.ExpiresAt);
        // Reading a fresh context observes a committed invalidation, not a cached count.
        await using (
            var db = services
                .GetRequiredService<IDbContextFactory<CatalogDbContext>>()
                .CreateDbContext()
        )
            await db
                .ProductFiles.Where(f => f.Name == "card_1.pdf")
                .ExecuteUpdateAsync(s =>
                    s.SetProperty(f => f.HashTrust, HashTrustState.Unconfirmed)
                );
        Assert.Equal(new(2, 1), await progress.GetProgressAsync(reader));
        await services
            .GetRequiredService<ICatalogLeaseReservations>()
            .ReleaseAsync(admin, acquisition.Reservation.Token!);
        Assert.Equal(new(2, 1), await progress.GetProgressAsync(reader));
        Assert.Equal(0, accesses);
    }

    [Fact]
    public async Task VerificationProgressDoesNotWaitForCatalogGate()
    {
        var admin = await SeedAsync();
        await using var services = await SynchronizationServices(new FakeStorage());
        var token = (
            await services.GetRequiredService<ICatalogLeaseReservations>().ReserveAsync(admin)
        ).Token!;
        var entered = Signal();
        var finish = Signal();
        var operation = services
            .GetRequiredService<ICatalogOperations>()
            .SynchronizeAsync(
                admin,
                token,
                async _ =>
                {
                    entered.TrySetResult();
                    await finish.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
            );
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(
                new(0, 0),
                await services
                    .GetRequiredService<ICatalogVerificationProgress>()
                    .GetProgressAsync(admin)
                    .WaitAsync(TimeSpan.FromSeconds(2))
            );
        }
        finally
        {
            finish.TrySetResult();
            await operation;
        }
    }

    [Fact]
    public async Task VerificationProgressPropagatesCancellation()
    {
        var admin = await SeedAsync();
        await using var services = await SynchronizationServices(new FakeStorage());
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            services
                .GetRequiredService<ICatalogVerificationProgress>()
                .GetProgressAsync(admin, stop.Token)
        );
    }
}
