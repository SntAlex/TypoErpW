using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Application.Catalog.Synchronization;

namespace TypoErp.Tests;

public sealed partial class CatalogLeaseClientTests
{
    private sealed class SettingsStub : ICatalogSynchronizationSettings
    {
        public Func<
            AccessSession?,
            CatalogLeaseToken,
            CancellationToken,
            Task<CatalogOperationResult>
        > Save { get; set; } = (_, _, _) => Task.FromResult(CatalogOperationResult.Completed);

        public Task<CatalogSynchronizationSettings?> ReadAsync(
            AccessSession? session,
            CancellationToken cancellationToken = default
        ) => Task.FromResult<CatalogSynchronizationSettings?>(new(new(), false));

        public Task<CatalogOperationResult> SaveAsync(
            AccessSession? session,
            CatalogLeaseToken token,
            CatalogSynchronizationSettings settings,
            CancellationToken cancellationToken = default
        ) => Save(session, token, cancellationToken);
    }

    [Theory]
    [InlineData(CatalogOperationResult.Completed, "Настройки сохранены")]
    [InlineData(CatalogOperationResult.Denied, "Нет доступа")]
    [InlineData(CatalogOperationResult.LeaseLost, "Аренда утрачена")]
    [InlineData(CatalogOperationResult.SynchronizationRequired, "выполните успешную сверку")]
    public async Task SettingsSaveUsesFreshSessionAndTokenAndReportsResult(
        CatalogOperationResult result,
        string message
    )
    {
        var current = Session;
        await using var client = Create(
            new Reservations(),
            session: () => Task.FromResult<AccessSession?>(current),
            interval: TimeSpan.FromHours(1)
        );
        await client.ReserveAsync();
        current = current with { SecurityStamp = "new" };
        var settings = new SettingsStub
        {
            Save = (session, token, _) =>
            {
                Assert.Equal(current, session);
                Assert.Equal(Token, token);
                return Task.FromResult(result);
            },
        };
        await client.UpdateSettingsAsync(settings, new(new(), false));
        Assert.Contains(message, client.SynchronizationMessage);
        Assert.Equal(result == CatalogOperationResult.LeaseLost ? null : Token, client.Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SettingsFailureReplacesSuccessAndKeepsCleanupToken(bool invalid)
    {
        var settings = new SettingsStub();
        await using var client = Create(new Reservations(), interval: TimeSpan.FromHours(1));
        await client.ReserveAsync();
        await client.UpdateSettingsAsync(settings, new(new(), false));
        Assert.Contains("Настройки сохранены", client.SynchronizationMessage);
        settings.Save = (_, _, _) =>
            invalid
                ? throw new ArgumentException("Test invalid")
                : throw new IOException("Test failure");
        await client.UpdateSettingsAsync(settings, new(new(), true));
        Assert.Contains(
            invalid ? "Некорректные настройки" : "не завершены",
            client.SynchronizationMessage
        );
        Assert.Equal(Token, client.Token);
    }

    [Fact]
    public async Task SettingsDisposeCancelsAndWaitsForSaveBeforeRelease()
    {
        var entered = Signal();
        var cancelled = Signal();
        var finish = Signal();
        var reservations = new Reservations();
        var client = Create(reservations, interval: TimeSpan.FromHours(1));
        await client.ReserveAsync();
        var settings = new SettingsStub
        {
            Save = async (_, _, ct) =>
            {
                using var registration = ct.Register(() => cancelled.TrySetResult());
                entered.TrySetResult();
                await finish.Task.WaitAsync(Deadline);
                ct.ThrowIfCancellationRequested();
                return CatalogOperationResult.Completed;
            },
        };
        var saving = client.UpdateSettingsAsync(settings, new(new(), true));
        await entered.Task.WaitAsync(Deadline);
        var dispose = client.DisposeAsync().AsTask();
        try
        {
            await cancelled.Task.WaitAsync(Deadline);
            Assert.Empty(reservations.Released);
            Assert.False(dispose.IsCompleted);
        }
        finally
        {
            finish.TrySetResult();
        }
        await Task.WhenAll(saving, dispose).WaitAsync(Deadline);
        Assert.Equal(Token, Assert.Single(reservations.Released));
        Assert.Contains("отменены", client.SynchronizationMessage);
    }
}
