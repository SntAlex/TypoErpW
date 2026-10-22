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
public sealed class CatalogEmptyTagJournalTests(CatalogDatabaseFixture fixture)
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
            data.Context!.ChangeTracker.Entries<CatalogEmptyTagDeletionRecord>()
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

    private async Task<CatalogEmptyTagDeletionRecord> Seed(string path = Tag)
    {
        await using var db = fixture.CreateContext();
        var plan = new CatalogEmptyTagDeletionRecord { CatalogRoot = Root, RelativePath = path };
        db.Add(plan);
        await db.SaveChangesAsync();
        return plan;
    }

    private async Task<CatalogEmptyTagDeletionRecord> Plan()
    {
        await using var db = fixture.CreateContext();
        return await db.EmptyTagDeletions.AsNoTracking().SingleAsync();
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
        var journal = new CatalogEmptyTagJournal(
            storage,
            new Contexts(fixture, new Failure(afterSave, applied)),
            Root
        );
        await Assert.ThrowsAsync<IOException>(() => journal.DeleteAsync(Key()));
        await using var db = fixture.CreateContext();
        var plan = await db.EmptyTagDeletions.AsNoTracking().SingleOrDefaultAsync();
        if (!afterSave && !applied)
        {
            Assert.Null(plan);
            Assert.NotNull(await storage.GetMetadataAsync(Key()));
            return;
        }
        Assert.NotNull(plan);
        Assert.Equal(applied, await storage.GetMetadataAsync(Key()) is null);
        journal = new(storage, new Contexts(fixture), Root);
        Assert.Equal(applied && afterSave ? 0 : 1, await journal.RecoverAsync());
        Assert.Equal(0, await journal.RecoverAsync());
        Assert.Null(await storage.GetMetadataAsync(Key()));
        Assert.True((await Plan()).Deleted);
        Assert.NotNull((await Plan()).CompletedAt);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task IoFailureOrCancellationBeforeAndAfterDeletionIsRecoverable(
        bool afterDelete,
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
                if (point == StorageFaultPoint.BeforeDeleteDirectory)
                {
                    using var db = fixture.CreateContext();
                    Assert.Null(db.EmptyTagDeletions.Single().CompletedAt);
                    observed = true;
                }
                if (
                    point
                    == (
                        afterDelete
                            ? StorageFaultPoint.AfterDeleteDirectory
                            : StorageFaultPoint.BeforeDeleteDirectory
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
        var journal = new CatalogEmptyTagJournal(storage, new Contexts(fixture), Root);
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                journal.DeleteAsync(Key(), stop.Token)
            );
        else
            await Assert.ThrowsAsync<IOException>(() => journal.DeleteAsync(Key()));
        Assert.True(observed);
        Assert.Null((await Plan()).CompletedAt);
        armed = false;
        Assert.Equal(
            1,
            await new CatalogEmptyTagJournal(storage, new Contexts(fixture), Root).RecoverAsync()
        );
        Assert.Null(await storage.GetMetadataAsync(Key()));
        Assert.True((await Plan()).Deleted);
    }

    [Theory]
    [InlineData("file")]
    [InlineData("directory")]
    [InlineData("service")]
    public async Task NewlyPopulatedTagIsPreservedAndCompletionIsNotReplayed(string kind)
    {
        await Seed();
        var storage = new FakeStorage();
        await storage.CreateDirectoryAsync(Key());
        var child = Key(Tag + (kind == "service" ? "/.typoerp.json" : "/Неизвестное"));
        if (kind == "directory")
            await storage.CreateDirectoryAsync(child);
        else
        {
            using var input = new MemoryStream(new byte[] { 42 });
            await storage.CreateAsync(child, input, 1);
        }
        var journal = new CatalogEmptyTagJournal(storage, new Contexts(fixture), Root);
        Assert.Equal(1, await journal.RecoverAsync());
        Assert.False((await Plan()).Deleted);
        Assert.NotNull(await storage.GetMetadataAsync(child));
        if (kind == "directory")
            await storage.DeleteDirectoryIfEmptyAsync(child);
        else
            await storage.DeleteAsync(child);
        Assert.Equal(0, await journal.RecoverAsync());
        Assert.NotNull(await storage.GetMetadataAsync(Key()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedRootOrFileInPlaceOfTagBlocksRecovery(bool changedRoot)
    {
        await Seed();
        var storage = new FakeStorage();
        if (changedRoot)
            await storage.CreateDirectoryAsync(Key());
        else
        {
            using var input = new MemoryStream(new byte[] { 42 });
            await storage.CreateAsync(Key(), input, 1);
        }
        var journal = new CatalogEmptyTagJournal(
            storage,
            new Contexts(fixture),
            changedRoot ? "/other" : Root
        );
        await Assert.ThrowsAsync<IOException>(() => journal.RecoverAsync());
        Assert.Null((await Plan()).CompletedAt);
        Assert.NotNull(await storage.GetMetadataAsync(Key()));
    }

    [Fact]
    public async Task RecoveryPagesAndPreservesRecreatedAppliedDirectory()
    {
        var storage = new FakeStorage();
        await using var db = fixture.CreateContext();
        for (var i = 0; i < 129; i++)
            db.Add(
                new CatalogEmptyTagDeletionRecord { CatalogRoot = Root, RelativePath = $"Тег{i}" }
            );
        db.Add(
            new CatalogEmptyTagDeletionRecord
            {
                CatalogRoot = Root,
                RelativePath = Tag,
                CompletedAt = DateTimeOffset.UtcNow,
                Deleted = true,
            }
        );
        await db.SaveChangesAsync();
        await storage.CreateDirectoryAsync(Key());
        var journal = new CatalogEmptyTagJournal(storage, new Contexts(fixture), Root);
        Assert.Equal(129, await journal.RecoverAsync());
        Assert.Equal(0, await journal.RecoverAsync());
        Assert.NotNull(await storage.GetMetadataAsync(Key()));
        Assert.Equal(130, await db.EmptyTagDeletions.CountAsync(p => p.CompletedAt != null));
    }

    [Theory]
    [InlineData(StorageArea.Catalog, "")]
    [InlineData(StorageArea.Catalog, "Тег/Товар")]
    [InlineData(StorageArea.Staging, "Тег")]
    public async Task InvalidDeletionTargetsCannotCreatePlans(StorageArea area, string path)
    {
        var journal = new CatalogEmptyTagJournal(new FakeStorage(), new Contexts(fixture), Root);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            journal.DeleteAsync(new StorageKey(area, path))
        );
        await using var db = fixture.CreateContext();
        Assert.Empty(await db.EmptyTagDeletions.ToListAsync());
    }

    [Fact]
    public async Task RunnerRecoversBeforeNormalizationAndRebuildsProjection()
    {
        await Seed();
        var observed = false;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (point == StorageFaultPoint.BeforeRename)
                {
                    using var db = fixture.CreateContext();
                    Assert.NotNull(db.EmptyTagDeletions.Single().CompletedAt);
                    observed = true;
                }
            }
        );
        await storage.CreateDirectoryAsync(Key());
        await storage.CreateDirectoryAsync(Key("Другой/45к Товар"));
        await using (var db = fixture.CreateContext())
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await CatalogValidationSettings.SaveAsync(db, new(), autoNormalizeNames: true);
            await transaction.CommitAsync();
        }
        await new CatalogSynchronizationRunner(storage, new Contexts(fixture)).RunAsync(Root);
        Assert.True(observed);
        Assert.True((await Plan()).Deleted);
        await using var check = fixture.CreateContext();
        Assert.Single(await check.Products.ToListAsync());
        Assert.DoesNotContain(await check.PrimaryTags.ToListAsync(), tag => tag.Name == Tag);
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
            Assert.True((await Plan()).Deleted);
            Assert.Null(await storage.GetMetadataAsync(Key()));
        }
    }
}
