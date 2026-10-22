using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Web.Catalog;

namespace TypoErp.Tests;

public sealed class CatalogVerificationRecoveryStartupTests
{
    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(false, true, 0)]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 0)]
    [InlineData(false, false, 1)]
    [InlineData(false, true, 1)]
    [InlineData(true, false, 1)]
    [InlineData(true, true, 1)]
    [InlineData(false, false, 3)]
    [InlineData(false, true, 3)]
    [InlineData(true, false, 3)]
    [InlineData(true, true, 3)]
    [InlineData(false, false, 2)]
    [InlineData(false, true, 2)]
    [InlineData(true, false, 2)]
    [InlineData(true, true, 2)]
    public async Task RecoveryIsBarrierBeforeHostedServices(bool concurrent, bool fail, int kind)
    {
        var recovery = new Recovery();
        var probe = new Probe();
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddLogging();
        builder.Services.Configure<HostOptions>(options =>
            options.ServicesStartConcurrently = concurrent
        );
        builder.Services.AddSingleton<ICatalogVerificationRecovery>(recovery);
        // Deliberately register the probe before lifecycle recovery.
        builder.Services.AddSingleton<IHostedService>(probe);
        if (kind == 1)
        {
            builder.Services.AddSingleton<ICatalogIdentityRecovery>(recovery);
            builder.Services.AddHostedService<CatalogIdentityRecoveryStartup>();
        }
        else if (kind == 2)
        {
            builder.Services.AddSingleton<ICatalogEmptyTagRecovery>(recovery);
            builder.Services.AddHostedService<CatalogEmptyTagRecoveryStartup>();
        }
        else if (kind == 3)
        {
            builder.Services.AddSingleton<ICatalogNameRecovery>(recovery);
            builder.Services.AddHostedService<CatalogNameRecoveryStartup>();
        }
        else
            builder.Services.AddHostedService<CatalogVerificationRecoveryStartup>();
        using var host = builder.Build();
        var starting = host.StartAsync();
        await recovery.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            Assert.False(probe.Started);
            Assert.False(starting.IsCompleted);
        }
        finally
        {
            if (fail)
                recovery.Finish.TrySetException(new IOException("Ошибка восстановления."));
            else
                recovery.Finish.TrySetResult(0);
        }
        if (fail)
        {
            await Assert.ThrowsAsync<IOException>(() => starting);
            Assert.False(probe.Started);
        }
        else
        {
            await starting.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(probe.Started);
            await host.StopAsync();
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task CancellationOfRecoveryStopsHostStartup(int kind)
    {
        var recovery = new Recovery();
        var probe = new Probe();
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<ICatalogVerificationRecovery>(recovery);
        builder.Services.AddSingleton<IHostedService>(probe);
        if (kind == 1)
        {
            builder.Services.AddSingleton<ICatalogIdentityRecovery>(recovery);
            builder.Services.AddHostedService<CatalogIdentityRecoveryStartup>();
        }
        else if (kind == 2)
        {
            builder.Services.AddSingleton<ICatalogEmptyTagRecovery>(recovery);
            builder.Services.AddHostedService<CatalogEmptyTagRecoveryStartup>();
        }
        else if (kind == 3)
        {
            builder.Services.AddSingleton<ICatalogNameRecovery>(recovery);
            builder.Services.AddHostedService<CatalogNameRecoveryStartup>();
        }
        else
            builder.Services.AddHostedService<CatalogVerificationRecoveryStartup>();
        using var host = builder.Build();
        using var stop = new CancellationTokenSource();
        var starting = host.StartAsync(stop.Token);
        await recovery.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => starting);
        Assert.False(probe.Started);
    }

    private sealed class Recovery
        : ICatalogVerificationRecovery,
            ICatalogIdentityRecovery,
            ICatalogEmptyTagRecovery,
            ICatalogNameRecovery
    {
        public TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<int> Finish { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task RenameAsync(
            TypoErp.Application.Storage.StorageEntry source,
            CancellationToken cancellationToken = default
        ) => Task.CompletedTask;

        public Task<int> RecoverAsync(CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            return Finish.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class Probe : IHostedService
    {
        public bool Started { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Started = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
