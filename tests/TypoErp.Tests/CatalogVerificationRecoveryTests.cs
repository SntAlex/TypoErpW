using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Infrastructure.Access;
using TypoErp.Infrastructure.Catalog;
using TypoErp.Infrastructure.Storage;

namespace TypoErp.Tests;

public sealed partial class CatalogLeaseReservationTests
{
    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public async Task RecoveryPreservesCheckpointsAndResumesWithNewLease(bool full, int committed)
    {
        var admin = await SeedAsync();
        var storage = new FakeStorage();
        await AddSynchronizationProduct(storage);
        await using var services = await SynchronizationServices(storage);
        var sync = services.GetRequiredService<ICatalogSynchronization>();
        var token = (await sync.AcquireAsync(admin)).Reservation.Token!;
        // Commit real file checkpoints; represent a process that could not save its terminal state.
        await Assert.ThrowsAsync<IOException>(() =>
            VerifyContent(
                services,
                admin,
                token,
                full,
                progress: value =>
                {
                    if (value.ProcessedFiles == committed)
                        throw new IOException("Авария процесса.");
                }
            )
        );
        var contexts = services.GetRequiredService<IDbContextFactory<CatalogDbContext>>();
        await using var db = await contexts.CreateDbContextAsync();
        var interrupted = await db.VerificationRuns.SingleAsync();
        interrupted.Phase = CatalogVerificationPhase.Running;
        interrupted.FinishedAt = null;
        interrupted.Error = null;
        await db.SaveChangesAsync();
        var before = await db.ProductFiles.AsNoTracking().OrderBy(f => f.Id).ToArrayAsync();
        var startedAt = interrupted.StartedAt;
        var id = interrupted.Id;
        // A new provider reads durable state without a recovery cache.
        var registrations = new ServiceCollection();
        registrations.AddLogging();
        registrations.AddSingleton(contexts);
        var settings = TestDatabase.Validate(
            Environment.GetEnvironmentVariable("ConnectionStrings__TestDatabase")
        );
        registrations.AddAccess(settings.ConnectionString);
        registrations.AddSingleton<TypoErp.Application.Storage.IStorage>(storage);
        registrations.AddCatalogSynchronization(_ => "/storage/catalog");
        await using var restarted = registrations.BuildServiceProvider();
        var recovery = restarted.GetRequiredService<ICatalogVerificationRecovery>();
        Assert.Equal(1, await recovery.RecoverAsync());
        Assert.Equal(0, await recovery.RecoverAsync());
        await db.Entry(interrupted).ReloadAsync();
        Assert.Equal(id, interrupted.Id);
        Assert.Equal(startedAt, interrupted.StartedAt);
        Assert.Equal(full, interrupted.IsFull);
        Assert.Equal(CatalogVerificationPhase.Failed, interrupted.Phase);
        Assert.Null(interrupted.Result);
        Assert.NotNull(interrupted.FinishedAt);
        Assert.Contains("перезапуском", interrupted.Error);
        Assert.Equal(committed, interrupted.ProcessedFiles);
        var after = await db.ProductFiles.AsNoTracking().OrderBy(f => f.Id).ToArrayAsync();
        Assert.Equal(
            before.Select(f => (f.Id, f.Sha256, f.HashTrust, f.ContentCheckedAt)),
            after.Select(f => (f.Id, f.Sha256, f.HashTrust, f.ContentCheckedAt))
        );
        Assert.Equal(committed, after.Count(f => f.HashTrust == HashTrustState.Verified));
        Assert.Equal(
            CatalogOperationResult.SynchronizationRequired,
            (await VerifyContent(restarted, admin, token, false)).Code
        );
        Assert.Equal(
            CatalogLeaseResultCode.Released,
            (
                await services
                    .GetRequiredService<ICatalogLeaseReservations>()
                    .ReleaseAsync(admin, token)
            ).Code
        );
        sync = restarted.GetRequiredService<ICatalogSynchronization>();
        var acquired = await sync.AcquireAsync(admin);
        Assert.True(acquired.IsSynchronized);
        Assert.Equal(
            CatalogOperationResult.Completed,
            (await VerifyContent(restarted, admin, acquired.Reservation.Token!, false)).Code
        );
        var latest = await restarted
            .GetRequiredService<ICatalogVerificationState>()
            .GetLatestAsync(admin);
        Assert.Equal(new(2, 2, 2 - committed), latest!.Progress);
        Assert.Equal(
            CatalogOperationResult.Completed,
            (await VerifyContent(restarted, admin, acquired.Reservation.Token!, true)).Code
        );
        latest = await restarted
            .GetRequiredService<ICatalogVerificationState>()
            .GetLatestAsync(admin);
        Assert.Equal(new(2, 2, 2), latest!.Progress);
    }

    [Fact]
    public async Task CancelledRecoveryLeavesAllRunningForRetry()
    {
        await SeedAsync();
        await using var services = await SynchronizationServices(new FakeStorage());
        await using var db = await services
            .GetRequiredService<IDbContextFactory<CatalogDbContext>>()
            .CreateDbContextAsync();
        db.VerificationRuns.AddRange(
            new CatalogVerificationRecord
            {
                Id = Guid.NewGuid(),
                StartedAt = DateTimeOffset.UtcNow,
            },
            new CatalogVerificationRecord
            {
                Id = Guid.NewGuid(),
                StartedAt = DateTimeOffset.UtcNow,
                IsFull = true,
            }
        );
        await db.SaveChangesAsync();
        var recovery = services.GetRequiredService<ICatalogVerificationRecovery>();
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlRawAsync(
                "LOCK TABLE catalog.\"VerificationRuns\" IN ACCESS EXCLUSIVE MODE"
            );
            using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                recovery.RecoverAsync(stop.Token)
            );
            Assert.Equal(
                2,
                await db.VerificationRuns.CountAsync(r =>
                    r.Phase == CatalogVerificationPhase.Running && r.FinishedAt == null
                )
            );
            await transaction.RollbackAsync();
        }
        Assert.Equal(2, await recovery.RecoverAsync());
        Assert.Equal(0, await recovery.RecoverAsync());
    }

    [Fact]
    public async Task StartupRecoversAllRunningAndPreservesTerminalHistory()
    {
        await SeedAsync();
        await using var services = await SynchronizationServices(new FakeStorage());
        var contexts = services.GetRequiredService<IDbContextFactory<CatalogDbContext>>();
        await using var db = await contexts.CreateDbContextAsync();
        var records = Enum.GetValues<CatalogVerificationPhase>()
            .Select(phase => new CatalogVerificationRecord
            {
                Id = Guid.NewGuid(),
                Phase = phase,
                StartedAt = DateTimeOffset.UtcNow.AddHours(-1),
                FinishedAt =
                    phase == CatalogVerificationPhase.Running ? null : DateTimeOffset.UnixEpoch,
                Result =
                    phase == CatalogVerificationPhase.Completed
                        ? CatalogOperationResult.Completed
                        : null,
                Error = "Прежнее сообщение.",
                TotalFiles = 2,
                ProcessedFiles = 1,
                CheckedFiles = 1,
            })
            .ToArray();
        db.VerificationRuns.AddRange(records);
        var second = new CatalogVerificationRecord
        {
            Id = Guid.NewGuid(),
            IsFull = true,
            StartedAt = DateTimeOffset.UtcNow,
        };
        db.Add(second);
        await db.SaveChangesAsync();
        var expected = records
            .Where(r => r.Phase != CatalogVerificationPhase.Running)
            .Select(r => (r.Id, r.Phase, r.FinishedAt, r.Result, r.Error))
            .ToArray();
        var settings = TestDatabase.Validate(
            Environment.GetEnvironmentVariable("ConnectionStrings__TestDatabase")
        );
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration(
                (_, configuration) =>
                    configuration.AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            ["ConnectionStrings:App"] = settings.ConnectionString,
                            ["Storage:Provider"] = "Fake",
                            ["Storage:Root"] = "/storage",
                            ["Storage:CatalogDirectory"] = "catalog",
                            ["Storage:ControlDirectory"] = ".typoerp",
                        }
                    )
            );
        });
        using var client = factory.CreateClient();
        Assert.Equal("Healthy", await client.GetStringAsync("/health"));
        var actual = await db.VerificationRuns.AsNoTracking().ToArrayAsync();
        Assert.DoesNotContain(actual, r => r.Phase == CatalogVerificationPhase.Running);
        Assert.Equal(2, actual.Count(r => r.Error!.Contains("перезапуском")));
        foreach (var row in expected)
        {
            var saved = actual.Single(r => r.Id == row.Id);
            Assert.Equal(row, (saved.Id, saved.Phase, saved.FinishedAt, saved.Result, saved.Error));
        }
        Assert.Equal(
            0,
            await services.GetRequiredService<ICatalogVerificationRecovery>().RecoverAsync()
        );
    }
}
