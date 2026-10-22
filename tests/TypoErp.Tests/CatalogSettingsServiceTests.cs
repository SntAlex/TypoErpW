using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;
using TypoErp.Domain.Catalog.Products;
using TypoErp.Infrastructure.Access;
using TypoErp.Infrastructure.Catalog;
using TypoErp.Infrastructure.Storage;

namespace TypoErp.Tests;

public sealed partial class CatalogLeaseReservationTests
{
    private static CatalogSynchronizationSettings ChangedSettings(bool normalize = false) =>
        new(
            new ProductValidationOptions
            {
                NameLimits = new()
                {
                    MaxComponentCharacters = 100,
                    MaxComponentUtf8Bytes = 200,
                    MaxPathCharacters = 500,
                    MaxPathUtf8Bytes = 1000,
                },
                ImageExtensions = ["custom"],
                VideoExtensions = [],
                IgnoredFileNames = ["card_1.pdf"],
                IgnoreAppleDouble = false,
            },
            normalize
        );

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SettingsSaveCommitsAndRevalidatesWithEditWithoutSynchronize(bool normalize)
    {
        var admin = await SeedAsync();
        var storage = new FakeStorage();
        await AddSynchronizationProduct(storage);
        await using var services = await SynchronizationServices(storage);
        var owner = await EmployeeAsync(
            services,
            admin,
            EmployeePermission.Edit,
            EmployeePermission.View
        );
        var token = (
            await services.GetRequiredService<ICatalogSynchronization>().AcquireAsync(owner)
        )
            .Reservation
            .Token!;
        var settings = services.GetRequiredService<ICatalogSynchronizationSettings>();
        await using var db = services
            .GetRequiredService<IDbContextFactory<CatalogDbContext>>()
            .CreateDbContext();
        var product = await db.Products.AsNoTracking().SingleAsync();
        Assert.True(product.IsValid);
        if (normalize)
            await storage.RenameAsync(new(StorageArea.Catalog, "тег"), "ТЕГ");
        var replacement = ChangedSettings(normalize);
        Assert.Equal(
            CatalogOperationResult.Completed,
            await settings.SaveAsync(owner, token, replacement)
        );
        Assert.Equal(
            "тег",
            Assert.Single((await new CatalogScanner(storage).ScanAsync()).Products).PrimaryTag
        );
        var actual = (await settings.ReadAsync(owner))!;
        Assert.Equal(replacement.Validation.NameLimits, actual.Validation.NameLimits);
        Assert.Equal(replacement.Validation.ImageExtensions, actual.Validation.ImageExtensions);
        Assert.Empty(actual.Validation.VideoExtensions);
        Assert.Equal(replacement.Validation.IgnoredFileNames, actual.Validation.IgnoredFileNames);
        Assert.False(actual.Validation.IgnoreAppleDouble);
        Assert.Equal(normalize, actual.AutoNormalizeNames);
        var updated = await db.Products.AsNoTracking().SingleAsync();
        Assert.Equal(product.Id, updated.Id);
        Assert.False(updated.IsValid); // Ignoring the only assembly file changes validity.
        Assert.Equal(CatalogOperationResult.Completed, await ProbeWrite(services, owner, token));
        Assert.Equal(
            CatalogSynchronizationPhase.Completed,
            (
                await services
                    .GetRequiredService<ICatalogSynchronizationState>()
                    .GetStateAsync(owner)
            )!.Phase
        );
    }

    [Theory]
    [InlineData("anonymous")]
    [InlineData("expired")]
    [InlineData("permission")]
    [InlineData("generation")]
    [InlineData("owner")]
    [InlineData("unsynchronized")]
    public async Task SettingsSaveRejectsBeforeStorageAndDatabaseMutation(string scenario)
    {
        var admin = await SeedAsync();
        var reads = 0;
        var storage = new FakeStorage(fault: (_, _) => reads++);
        await using var services = await SynchronizationServices(storage);
        var employee = await EmployeeAsync(services, admin, EmployeePermission.Synchronize);
        var owner = scenario == "permission" ? employee : admin;
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var token = (await leases.ReserveAsync(owner)).Token!;
        if (scenario != "unsynchronized")
            await services
                .GetRequiredService<ICatalogSynchronization>()
                .SynchronizeAsync(owner, token);
        AccessSession? actor = scenario switch
        {
            "anonymous" => null,
            "expired" => admin with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) },
            "owner" => await EmployeeAsync(services, admin, EmployeePermission.Edit),
            _ => owner,
        };
        if (scenario == "generation")
            token = token with { Generation = token.Generation + 1 };
        reads = 0;
        var expected = scenario switch
        {
            "owner" or "generation" => CatalogOperationResult.LeaseLost,
            "unsynchronized" => CatalogOperationResult.SynchronizationRequired,
            _ => CatalogOperationResult.Denied,
        };
        Assert.Equal(
            expected,
            await services
                .GetRequiredService<ICatalogSynchronizationSettings>()
                .SaveAsync(actor, token, ChangedSettings())
        );
        Assert.Equal(0, reads);
        await using var db = services
            .GetRequiredService<IDbContextFactory<CatalogDbContext>>()
            .CreateDbContext();
        Assert.Empty(await db.ValidationSettings.ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SettingsAndProjectionRollbackTogetherAndManualRetryUsesPreviousSettings(
        bool cancel
    )
    {
        var admin = await SeedAsync();
        var storage = new FakeStorage();
        await AddSynchronizationProduct(storage);
        using var stop = new CancellationTokenSource();
        var failure = new SynchronizationProjectionFailure(cancel, stop) { Armed = false };
        await using var services = await SynchronizationServices(storage, failure);
        var token = (
            await services.GetRequiredService<ICatalogSynchronization>().AcquireAsync(admin)
        )
            .Reservation
            .Token!;
        var settings = services.GetRequiredService<ICatalogSynchronizationSettings>();
        await settings.SaveAsync(admin, token, new(new(), false));
        var before = (await settings.ReadAsync(admin))!;
        failure.Armed = true;
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                settings.SaveAsync(admin, token, ChangedSettings(), stop.Token)
            );
        else
            await Assert.ThrowsAsync<IOException>(() =>
                settings.SaveAsync(admin, token, ChangedSettings())
            );
        var after = (await settings.ReadAsync(admin))!;
        Assert.Equal(before.Validation.ImageExtensions, after.Validation.ImageExtensions);
        Assert.Equal(before.Validation.IgnoredFileNames, after.Validation.IgnoredFileNames);
        await using var db = services
            .GetRequiredService<IDbContextFactory<CatalogDbContext>>()
            .CreateDbContext();
        Assert.True((await db.Products.AsNoTracking().SingleAsync()).IsValid);
        Assert.Equal(
            CatalogOperationResult.SynchronizationRequired,
            await ProbeWrite(services, admin, token)
        );
        failure.Armed = false;
        Assert.Equal(
            CatalogOperationResult.Completed,
            await services
                .GetRequiredService<ICatalogSynchronization>()
                .SynchronizeAsync(admin, token)
        );
        Assert.Equal(
            CatalogOperationResult.Completed,
            await settings.SaveAsync(admin, token, ChangedSettings())
        );
        Assert.False((await db.Products.AsNoTracking().SingleAsync()).IsValid);
    }

    [Theory]
    [InlineData("anonymous")]
    [InlineData("expired")]
    [InlineData("no-view")]
    [InlineData("view")]
    public async Task SettingsReadRequiresCurrentViewAndDoesNotAcquireLease(string scenario)
    {
        var admin = await SeedAsync();
        await using var services = await SynchronizationServices(new FakeStorage());
        AccessSession? reader = scenario switch
        {
            "anonymous" => null,
            "expired" => admin with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) },
            _ => await EmployeeAsync(
                services,
                admin,
                scenario == "view" ? EmployeePermission.View : EmployeePermission.Edit
            ),
        };
        var result = await services
            .GetRequiredService<ICatalogSynchronizationSettings>()
            .ReadAsync(reader);
        Assert.Equal(scenario == "view", result is not null);
        Assert.Null((await ReadAsync()).ReservationId);
    }

    [Fact]
    public async Task InvalidSettingsCannotModifyStorageOrClearPreviousReadiness()
    {
        var admin = await SeedAsync();
        var reads = 0;
        var storage = new FakeStorage(fault: (_, _) => reads++);
        await using var services = await SynchronizationServices(storage);
        var token = (
            await services.GetRequiredService<ICatalogSynchronization>().AcquireAsync(admin)
        )
            .Reservation
            .Token!;
        reads = 0;
        var invalid = new CatalogSynchronizationSettings(
            new() { NameLimits = new() { MaxPathCharacters = 0 } },
            true
        );
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            services
                .GetRequiredService<ICatalogSynchronizationSettings>()
                .SaveAsync(admin, token, invalid)
        );
        Assert.Equal(0, reads);
        Assert.Equal(CatalogOperationResult.Completed, await ProbeWrite(services, admin, token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SettingsSaveHoldsGateAndForceOrRevocationCancelsBeforeCommit(bool force)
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
                if (!finish.Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException();
            }
        );
        await AddSynchronizationProduct(storage);
        await using var services = await SynchronizationServices(storage);
        var owner = await EmployeeAsync(
            services,
            admin,
            EmployeePermission.Edit,
            EmployeePermission.Synchronize
        );
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var token = (
            await services.GetRequiredService<ICatalogSynchronization>().AcquireAsync(owner)
        )
            .Reservation
            .Token!;
        armed = true;
        var saving = Task.Run(() =>
            services
                .GetRequiredService<ICatalogSynchronizationSettings>()
                .SaveAsync(owner, token, ChangedSettings())
        );
        Task? pending = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            pending = force
                ? leases.ForceReleaseAsync(admin, token.Generation)
                : ProbeWrite(services, owner, token);
            Assert.False(pending.IsCompleted);
            Assert.Equal(CatalogLeaseResultCode.Busy, (await leases.ReserveAsync(admin)).Code);
            if (!force)
            {
                await using var scope = services.CreateAsyncScope();
                var access = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
                await access
                    .UserClaims.Where(x => x.UserId == owner.EmployeeId && x.ClaimValue == "Edit")
                    .ExecuteDeleteAsync();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (
                    !await access.Audit.AnyAsync(
                        x =>
                            x.EmployeeId == owner.EmployeeId
                            && x.Action == "Access.Edit"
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
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => saving);
        await pending!;
        await using var db = services
            .GetRequiredService<IDbContextFactory<CatalogDbContext>>()
            .CreateDbContext();
        Assert.Empty(await db.ValidationSettings.ToListAsync());
        Assert.True((await db.Products.AsNoTracking().SingleAsync()).IsValid);
    }
}
