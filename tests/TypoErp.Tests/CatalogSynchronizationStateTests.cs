using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Infrastructure.Access;

namespace TypoErp.Tests;

public sealed partial class CatalogLeaseReservationTests
{
    [Theory]
    [InlineData("success")]
    [InlineData("failure")]
    [InlineData("cancel")]
    [InlineData("revoked")]
    public async Task SynchronizationStateTracksRunningAndFinalOutcome(string outcome)
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var owner = await EmployeeAsync(
            services,
            admin,
            EmployeePermission.Edit,
            EmployeePermission.Synchronize
        );
        var reader = await EmployeeAsync(services, admin, EmployeePermission.View);
        var states = services.GetRequiredService<ICatalogSynchronizationState>();
        var leases = services.GetRequiredService<ICatalogLeaseReservations>();
        var operations = services.GetRequiredService<ICatalogOperations>();
        Assert.Equal(new(CatalogSynchronizationPhase.Unknown), await states.GetStateAsync(reader));
        var token = (await leases.ReserveAsync(owner)).Token!;
        Assert.Equal(
            CatalogOperationResult.Completed,
            await operations.SynchronizeAsync(owner, token, _ => Task.CompletedTask)
        );
        var previous = (await states.GetStateAsync(reader))!;
        Assert.Equal(CatalogSynchronizationPhase.Completed, previous.Phase);
        Assert.NotNull(previous.LastSucceededAt);
        var entered = Signal();
        var finish = Signal();
        using var stop = new CancellationTokenSource();
        var running = operations.SynchronizeAsync(
            owner,
            token,
            async ct =>
            {
                entered.TrySetResult();
                await finish.Task.WaitAsync(TimeSpan.FromSeconds(10));
                ct.ThrowIfCancellationRequested();
                if (outcome == "failure")
                    throw new IOException("Test failure");
            },
            stop.Token,
            isManual: true
        );
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            var before = await ReadAsync();
            var state = await states.GetStateAsync(reader).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(new(CatalogSynchronizationPhase.Running, previous.LastSucceededAt), state);
            var after = await ReadAsync();
            Assert.Equal(before.HeartbeatAt, after.HeartbeatAt);
            Assert.Equal(before.ExpiresAt, after.ExpiresAt);
            if (outcome == "cancel")
                await stop.CancelAsync();
            if (outcome == "revoked")
            {
                await using var scope = services.CreateAsyncScope();
                await scope
                    .ServiceProvider.GetRequiredService<AccessDbContext>()
                    .Users.Where(x => x.Id == owner.EmployeeId)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsEnabled, false));
            }
        }
        finally
        {
            finish.TrySetResult();
        }
        if (outcome == "failure")
            await Assert.ThrowsAsync<IOException>(() => running);
        else if (outcome == "cancel")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        else
            Assert.Equal(
                outcome == "success"
                    ? CatalogOperationResult.Completed
                    : CatalogOperationResult.Denied,
                await running
            );
        var final = (await states.GetStateAsync(reader))!;
        Assert.Equal(
            outcome == "success"
                ? CatalogSynchronizationPhase.Completed
                : CatalogSynchronizationPhase.Failed,
            final.Phase
        );
        if (outcome == "success")
            Assert.True(final.LastSucceededAt >= previous.LastSucceededAt);
        else
            Assert.Equal(previous.LastSucceededAt, final.LastSucceededAt);
        // Releasing a lease does not erase historical success or imply current write readiness.
        await leases.ReleaseAsync(owner, token);
        Assert.Equal(final, await states.GetStateAsync(reader));
    }

    [Theory]
    [InlineData("anonymous")]
    [InlineData("expired")]
    [InlineData("stamp")]
    [InlineData("disabled")]
    [InlineData("no-view")]
    public async Task SynchronizationStateChecksCurrentViewAccess(string scenario)
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        AccessSession? reader = scenario switch
        {
            "anonymous" => null,
            "expired" => admin with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) },
            "stamp" => admin with { SecurityStamp = "stale" },
            "no-view" => await EmployeeAsync(services, admin, EmployeePermission.Edit),
            _ => admin,
        };
        if (scenario == "disabled")
        {
            await using var scope = services.CreateAsyncScope();
            await scope
                .ServiceProvider.GetRequiredService<AccessDbContext>()
                .Users.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsEnabled, false));
        }
        Assert.Null(
            await services.GetRequiredService<ICatalogSynchronizationState>().GetStateAsync(reader)
        );
    }

    [Fact]
    public async Task DeniedSynchronizationDoesNotReplacePreviousObservation()
    {
        var admin = await SeedAsync();
        await using var services = fixture.CreateServices();
        var owner = await EmployeeAsync(services, admin, EmployeePermission.Edit);
        var token = (
            await services.GetRequiredService<ICatalogLeaseReservations>().ReserveAsync(owner)
        ).Token!;
        var operations = services.GetRequiredService<ICatalogOperations>();
        await operations.SynchronizeAsync(owner, token, _ => Task.CompletedTask);
        var states = services.GetRequiredService<ICatalogSynchronizationState>();
        var before = await states.GetStateAsync(admin);
        Assert.Equal(
            CatalogOperationResult.Denied,
            await operations.SynchronizeAsync(
                owner,
                token,
                _ => throw new InvalidOperationException("Must not run"),
                isManual: true
            )
        );
        Assert.Equal(before, await states.GetStateAsync(admin));
        await using var restarted = fixture.CreateServices();
        Assert.Equal(
            new(CatalogSynchronizationPhase.Unknown),
            await restarted.GetRequiredService<ICatalogSynchronizationState>().GetStateAsync(admin)
        );
    }
}
