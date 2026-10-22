using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TypoErp.Application.Storage;
using TypoErp.Infrastructure.Catalog;
using TypoErp.Infrastructure.Storage;

namespace TypoErp.Tests;

[Trait("Category", "Integration")]
[Collection("CatalogDatabase")]
public sealed class CatalogNameJournalTests(CatalogDatabaseFixture fixture)
    : IClassFixture<CatalogDatabaseFixture>,
        IAsyncLifetime
{
    private const string Root = "/storage/catalog";
    private const string Tag = "Пустой тег";

    private static StorageKey Key(string path = Tag) => new(StorageArea.Catalog, path);

    private sealed class Contexts(
        CatalogDatabaseFixture fixture,
        SaveChangesInterceptor? failure = null
    ) : IDbContextFactory<CatalogDbContext>
    {
        public CatalogDbContext CreateDbContext()
        {
            var db = fixture.CreateContext();
            if (failure is null)
                return db;
            var options = new DbContextOptionsBuilder<CatalogDbContext>()
                .UseNpgsql(db.Database.GetConnectionString())
                .AddInterceptors(failure)
                .Options;
            db.Dispose();
            return new(options);
        }
    }

    private sealed class Failure(bool afterSave, bool applied) : SaveChangesInterceptor
    {
        private bool Matches(DbContextEventData data) =>
            data.Context!.ChangeTracker.Entries<CatalogNameChangeRecord>()
                .Any(p => (p.Entity.CompletedAt is not null) == applied);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData data,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (!afterSave && Matches(data))
                throw new IOException("Сбой сохранения плана.");
            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData data,
            int result,
            CancellationToken cancellationToken = default
        )
        {
            if (afterSave && Matches(data))
                throw new IOException("Авария после Commit.");
            return ValueTask.FromResult(result);
        }
    }

    public Task InitializeAsync() => Clear();

    public Task DisposeAsync() => Clear();

    private async Task Clear()
    {
        await using var db = fixture.CreateContext();
        await db.Database.ExecuteSqlRawAsync(
            "TRUNCATE catalog.\"SynchronizationRuns\", catalog.\"NameChanges\", catalog.\"EmptyTagDeletions\", catalog.\"IdentityCreations\", catalog.\"ValidationSettings\", catalog.\"Products\", catalog.\"Candidates\", catalog.\"PrimaryTags\", catalog.\"Categories\", catalog.\"Formats\" CASCADE"
        );
    }

    private async Task<CatalogNameChangeRecord> Seed(string path = Tag)
    {
        await using var db = fixture.CreateContext();
        var plan = new CatalogNameChangeRecord
        {
            CatalogRoot = Root,
            RelativePath = path,
            IsDirectory = true,
        };
        db.Add(plan);
        await db.SaveChangesAsync();
        return plan;
    }

    private async Task<CatalogNameChangeRecord> Plan()
    {
        await using var db = fixture.CreateContext();
        return await db.NameChanges.AsNoTracking().SingleAsync();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CommitBoundariesPreserveIntentAndAllowFreshRecovery(
        bool afterSave,
        bool applied
    )
    {
        var storage = new FakeStorage();
        await storage.CreateDirectoryAsync(Key());
        var journal = new CatalogNameJournal(
            storage,
            new Contexts(fixture, new Failure(afterSave, applied)),
            Root
        );
        await Assert.ThrowsAsync<IOException>(async () =>
            await journal.RenameAsync((await storage.GetMetadataAsync(Key()))!)
        );
        await using var db = fixture.CreateContext();
        var plan = await db.NameChanges.AsNoTracking().SingleOrDefaultAsync();
        if (!afterSave && !applied)
        {
            Assert.Null(plan);
            Assert.NotNull(await storage.GetMetadataAsync(Key()));
            return;
        }
        Assert.NotNull(plan);
        Assert.Equal(
            applied ? "пустой тег" : Tag,
            (await storage.GetMetadataAsync(Key()))!.Key.Path
        );
        journal = new(storage, new Contexts(fixture), Root);
        Assert.Equal(applied && afterSave ? 0 : 1, await journal.RecoverAsync());
        Assert.Equal(0, await journal.RecoverAsync());
        Assert.Equal("пустой тег", (await storage.GetMetadataAsync(Key()))!.Key.Path);
        Assert.NotNull((await Plan()).CompletedAt);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task IoFailureOrCancellationBeforeAndAfterRenameIsRecoverable(
        bool afterRename,
        bool cancel
    )
    {
        using var stop = new CancellationTokenSource();
        var armed = true;
        var observed = false;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (!armed)
                    return;
                if (point == StorageFaultPoint.BeforeRename)
                {
                    using var db = fixture.CreateContext();
                    Assert.Null(db.NameChanges.Single().CompletedAt);
                    observed = true;
                }
                if (
                    point
                    == (
                        afterRename ? StorageFaultPoint.AfterRename : StorageFaultPoint.BeforeRename
                    )
                )
                {
                    if (cancel)
                    {
                        stop.Cancel();
                        stop.Token.ThrowIfCancellationRequested();
                    }
                    throw new IOException("Сбой удаления.");
                }
            }
        );
        await storage.CreateDirectoryAsync(Key());
        var journal = new CatalogNameJournal(storage, new Contexts(fixture), Root);
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await journal.RenameAsync((await storage.GetMetadataAsync(Key()))!, stop.Token)
            );
        else
            await Assert.ThrowsAsync<IOException>(async () =>
                await journal.RenameAsync((await storage.GetMetadataAsync(Key()))!)
            );
        Assert.True(observed);
        Assert.Null((await Plan()).CompletedAt);
        armed = false;
        Assert.Equal(
            1,
            await new CatalogNameJournal(storage, new Contexts(fixture), Root).RecoverAsync()
        );
        Assert.Equal("пустой тег", (await storage.GetMetadataAsync(Key()))!.Key.Path);
    }

    [Theory]
    [InlineData("root")]
    [InlineData("missing")]
    [InlineData("type")]
    [InlineData("name")]
    public async Task ChangedStateBlocksRecoveryWithoutCompletingPlan(string change)
    {
        await Seed();
        var storage = new FakeStorage();
        if (change == "type")
        {
            using var input = new MemoryStream(new byte[] { 42 });
            await storage.CreateAsync(Key(), input, 1);
        }
        else if (change != "missing")
        {
            await storage.CreateDirectoryAsync(Key());
            if (change == "name")
                await storage.RenameAsync(Key(), "ПУСТОЙ ТЕГ");
        }
        await Assert.ThrowsAsync<IOException>(() =>
            new CatalogNameJournal(
                storage,
                new Contexts(fixture),
                change == "root" ? "/other" : Root
            ).RecoverAsync()
        );
        Assert.Null((await Plan()).CompletedAt);
    }

    [Fact]
    public async Task NestedNamesPreserveBytesAndHistoryIsNotReplayed()
    {
        var storage = new FakeStorage();
        var key = Key("Тег/Товар/ФАЙЛ.bin");
        using var input = new MemoryStream(new byte[] { 3, 7, 42 });
        await storage.CreateAsync(key, input, 3);
        var journal = new CatalogNameJournal(storage, new Contexts(fixture), Root);
        await new TypoErp.Application.Catalog.Synchronization.CatalogNameNormalizer(
            storage,
            journal
        ).NormalizeAsync(Root, true);
        Assert.Equal("тег/товар/файл.bin", (await storage.GetMetadataAsync(key))!.Key.Path);
        using var result = await storage.OpenReadAsync(key);
        using var bytes = new MemoryStream();
        await result.CopyToAsync(bytes);
        Assert.Equal(new byte[] { 3, 7, 42 }, bytes.ToArray());
        await using var db = fixture.CreateContext();
        Assert.Equal(3, await db.NameChanges.CountAsync());
        Assert.All(await db.NameChanges.ToArrayAsync(), p => Assert.NotNull(p.CompletedAt));
        await storage.RenameAsync(Key("тег"), "ТЕГ");
        Assert.Equal(0, await journal.RecoverAsync());
        Assert.Equal("ТЕГ/товар/файл.bin", (await storage.GetMetadataAsync(key))!.Key.Path);
    }

    [Fact]
    public async Task PendingRecoveredEvenWhenAutoNormalizationDisabled()
    {
        await Seed();
        var storage = new FakeStorage();
        await storage.CreateDirectoryAsync(Key());
        await new CatalogSynchronizationRunner(storage, new Contexts(fixture)).RunAsync(Root);
        Assert.NotNull((await Plan()).CompletedAt);
        // Empty tag removal runs after recovery, using its new physical name.
        await using var db = fixture.CreateContext();
        Assert.Equal("пустой тег", (await db.EmptyTagDeletions.SingleAsync()).RelativePath);
    }

    [Fact]
    public async Task PendingConflictBlocksRunnerBeforeAnyOtherMutation()
    {
        await Seed();
        var mutations = 0;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (
                    point
                    is StorageFaultPoint.BeforeRename
                        or StorageFaultPoint.BeforeCreate
                        or StorageFaultPoint.BeforeDeleteDirectory
                )
                    mutations++;
            }
        );
        await Assert.ThrowsAsync<IOException>(() =>
            new CatalogSynchronizationRunner(storage, new Contexts(fixture)).RunAsync(Root)
        );
        Assert.Equal(0, mutations);
        Assert.Null((await Plan()).CompletedAt);
    }

    private sealed class ProjectionFailure : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData data,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (data.Context!.Database.CurrentTransaction is not null)
                throw new IOException("Сбой проекции.");
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task ProjectionFailureKeepsCompletedRenamesAndProductIdentityForRetry()
    {
        var storage = new FakeStorage();
        var key = Key("Тег/45к Товар/CARD.pdf");
        using var input = new MemoryStream(new byte[] { 7, 42 });
        await storage.CreateAsync(key, input, 2);
        await using var db = fixture.CreateContext();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await CatalogValidationSettings.SaveAsync(db, new(), autoNormalizeNames: true);
            await tx.CommitAsync();
        }
        await Assert.ThrowsAsync<IOException>(() =>
            new CatalogSynchronizationRunner(
                storage,
                new Contexts(fixture, new ProjectionFailure())
            ).RunAsync(Root)
        );
        Assert.Empty(await db.Products.ToArrayAsync());
        Assert.Equal(3, await db.NameChanges.CountAsync(p => p.CompletedAt != null));
        var productId = (await db.IdentityCreations.SingleAsync()).ProductId;
        Assert.Equal("тег/45к товар/card.pdf", (await storage.GetMetadataAsync(key))!.Key.Path);
        var result = await new CatalogSynchronizationRunner(
            storage,
            new Contexts(fixture)
        ).RunAsync(Root);
        Assert.Equal(productId, Assert.Single(result.Products).Source.ClaimedProductId);
        Assert.Equal(productId, (await db.Products.SingleAsync()).Id);
        Assert.Equal(3, await db.NameChanges.CountAsync());
        using var read = await storage.OpenReadAsync(key);
        Assert.Equal(7, read.ReadByte());
        Assert.Equal(42, read.ReadByte());
        Assert.Equal(-1, read.ReadByte());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileRenameFailurePreservesBytesAndRecoversWithoutRewriting(bool afterRename)
    {
        var armed = true;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (
                    armed
                    && point
                        == (
                            afterRename
                                ? StorageFaultPoint.AfterRename
                                : StorageFaultPoint.BeforeRename
                        )
                )
                    throw new IOException("Сбой переименования файла.");
            }
        );
        var key = Key("ФАЙЛ.bin");
        using var input = new MemoryStream(new byte[] { 42 });
        await storage.CreateAsync(key, input, 1);
        var entry = (await storage.GetMetadataAsync(key))!;
        await Assert.ThrowsAsync<IOException>(() =>
            new CatalogNameJournal(storage, new Contexts(fixture), Root).RenameAsync(entry)
        );
        armed = false;
        Assert.Equal(
            1,
            await new CatalogNameJournal(storage, new Contexts(fixture), Root).RecoverAsync()
        );
        Assert.Equal("файл.bin", (await storage.GetMetadataAsync(key))!.Key.Path);
        using var read = await storage.OpenReadAsync(key);
        Assert.Equal(42, read.ReadByte());
        Assert.Equal(-1, read.ReadByte());
    }

    [Fact]
    public async Task RecoveryUsesBoundedBatchesAndDoesNotReplayCompletedRows()
    {
        var storage = new FakeStorage();
        await using var db = fixture.CreateContext();
        for (var i = 0; i < 130; i++)
        {
            var path = "Тег" + i;
            await storage.CreateDirectoryAsync(Key(path));
            db.NameChanges.Add(
                new()
                {
                    CatalogRoot = Root,
                    RelativePath = path,
                    IsDirectory = true,
                }
            );
        }
        await db.SaveChangesAsync();
        var journal = new CatalogNameJournal(storage, new Contexts(fixture), Root);
        Assert.Equal(130, await journal.RecoverAsync());
        Assert.Equal(0, await journal.RecoverAsync());
        Assert.Equal(130, await db.NameChanges.CountAsync(p => p.CompletedAt != null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HttpWaitsForRecoveryAndFailsForChangedRoot(bool conflict)
    {
        await Seed();
        var storage = new FakeStorage();
        await storage.CreateDirectoryAsync(Key());
        await using var db = fixture.CreateContext();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration(
                (_, config) =>
                    config.AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            ["ConnectionStrings:App"] = db.Database.GetConnectionString(),
                            ["Storage:Provider"] = "Fake",
                            ["Storage:Root"] = conflict ? "/other" : "/storage",
                            ["Storage:CatalogDirectory"] = "catalog",
                            ["Storage:ControlDirectory"] = ".typoerp",
                        }
                    )
            );
            builder.ConfigureServices(services => services.AddSingleton<IStorage>(storage));
        });
        if (conflict)
        {
            Assert.Throws<IOException>(() => factory.CreateClient());
            Assert.Null((await Plan()).CompletedAt);
            Assert.NotNull(await storage.GetMetadataAsync(Key()));
        }
        else
        {
            using var client = factory.CreateClient();
            Assert.Equal("Healthy", await client.GetStringAsync("/health"));
            Assert.NotNull((await Plan()).CompletedAt);
            Assert.Equal("пустой тег", (await storage.GetMetadataAsync(Key()))!.Key.Path);
        }
    }
}
