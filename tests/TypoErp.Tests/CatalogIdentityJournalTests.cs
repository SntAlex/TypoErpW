using System.Text;
using System.Text.Json;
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
public sealed class CatalogIdentityJournalTests(CatalogDatabaseFixture fixture)
    : IClassFixture<CatalogDatabaseFixture>,
        IAsyncLifetime
{
    private const string Root = "/storage/catalog";
    private const string Parent = "Тег/45к Товар";
    private const string Identity = Parent + "/.typoerp.json";

    private static StorageKey Key(string path) => new(StorageArea.Catalog, path);

    private static byte[] Bytes(Guid id) =>
        JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, productId = id });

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
            data.Context!.ChangeTracker.Entries<CatalogIdentityCreationRecord>()
                .Any(p => (p.Entity.AppliedAt is not null) == applied);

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

    private async Task<CatalogIdentityCreationRecord> Plan()
    {
        await using var db = fixture.CreateContext();
        return await db.IdentityCreations.AsNoTracking().SingleAsync();
    }

    private async Task<CatalogIdentityCreationRecord> Seed(string path = Identity)
    {
        await using var db = fixture.CreateContext();
        var plan = new CatalogIdentityCreationRecord { CatalogRoot = Root, RelativePath = path };
        db.Add(plan);
        await db.SaveChangesAsync();
        return plan;
    }

    private static async Task Write(IStorage storage, string path, byte[] bytes)
    {
        using var source = new MemoryStream(bytes);
        await storage.CreateAsync(Key(path), source, bytes.Length);
    }

    private static async Task<byte[]> Read(IStorage storage, string path = Identity)
    {
        await using var input = await storage.OpenReadAsync(Key(path));
        using var buffer = new MemoryStream();
        await input.CopyToAsync(buffer);
        return buffer.ToArray();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task DatabaseFailureAtEachCommitBoundaryCanBeRecovered(
        bool afterSave,
        bool applied
    )
    {
        var storage = new FakeStorage();
        await storage.CreateDirectoryAsync(Key(Parent));
        var journal = new CatalogIdentityJournal(
            storage,
            new Contexts(fixture, new Failure(afterSave, applied)),
            Root
        );
        await Assert.ThrowsAsync<IOException>(() => journal.CreateAsync(Key(Identity)));
        await using var db = fixture.CreateContext();
        var plan = await db.IdentityCreations.AsNoTracking().SingleOrDefaultAsync();
        if (!afterSave && !applied)
        {
            Assert.Null(plan);
            Assert.Null(await storage.GetMetadataAsync(Key(Identity)));
            return;
        }
        Assert.NotNull(plan);
        Assert.Equal(applied, await storage.GetMetadataAsync(Key(Identity)) is not null);
        // Fresh instance: recovery must use PostgreSQL, not an in-memory generated ID.
        journal = new(storage, new Contexts(fixture), Root);
        Assert.Equal(applied && afterSave ? 0 : 1, await journal.RecoverAsync());
        Assert.Equal(0, await journal.RecoverAsync());
        Assert.Equal(Bytes(plan.ProductId), await Read(storage));
        Assert.NotNull((await Plan()).AppliedAt);
        Assert.Empty(await db.Products.ToListAsync()); // No claim of projection success.
    }

    [Theory]
    [InlineData(StorageFaultPoint.BeforeCreate)]
    [InlineData(StorageFaultPoint.WriteChunk)]
    [InlineData(StorageFaultPoint.AfterCreate)]
    [InlineData(StorageFaultPoint.OpenRead)]
    [InlineData(StorageFaultPoint.ReadChunk)]
    public async Task StorageFailureKeepsDurableIdAndActualBytesOnRetry(StorageFaultPoint failure)
    {
        var armed = true;
        var observedPlan = false;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (!armed)
                    return;
                if (point == StorageFaultPoint.BeforeCreate)
                {
                    using var db = fixture.CreateContext();
                    var plan = db.IdentityCreations.Single();
                    Assert.Null(plan.AppliedAt);
                    Assert.NotEqual(Guid.Empty, plan.ProductId);
                    observedPlan = true;
                }
                if (point == failure)
                    throw new IOException("Сбой файловой операции.");
            }
        );
        await storage.CreateDirectoryAsync(Key(Parent));
        var journal = new CatalogIdentityJournal(storage, new Contexts(fixture), Root);
        await Assert.ThrowsAsync<IOException>(() => journal.CreateAsync(Key(Identity)));
        Assert.True(observedPlan);
        var pending = await Plan();
        Assert.Null(pending.AppliedAt);
        armed = false;
        Assert.Equal(
            1,
            await new CatalogIdentityJournal(storage, new Contexts(fixture), Root).RecoverAsync()
        );
        Assert.Equal(Bytes(pending.ProductId), await Read(storage));
        Assert.NotNull((await Plan()).AppliedAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationAfterPlanOrFilePreservesRecoverableIntent(bool afterFile)
    {
        using var stop = new CancellationTokenSource();
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (
                    point
                    == (afterFile ? StorageFaultPoint.AfterCreate : StorageFaultPoint.BeforeCreate)
                )
                    stop.Cancel();
            }
        );
        await storage.CreateDirectoryAsync(Key(Parent));
        var journal = new CatalogIdentityJournal(storage, new Contexts(fixture), Root);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            journal.CreateAsync(Key(Identity), stop.Token)
        );
        var pending = await Plan();
        Assert.Null(pending.AppliedAt);
        Assert.Equal(1, await journal.RecoverAsync());
        Assert.Equal(Bytes(pending.ProductId), await Read(storage));
    }

    [Theory]
    [InlineData("different")]
    [InlineData("truncated")]
    [InlineData("extra")]
    [InlineData("directory")]
    public async Task ConflictingDestinationIsPreservedAndRemainsPending(string kind)
    {
        var plan = await Seed();
        var storage = new FakeStorage();
        var bytes = kind switch
        {
            "different" => Bytes(Guid.NewGuid()),
            "truncated" => Bytes(plan.ProductId)[..10],
            _ => Bytes(plan.ProductId).Concat(Encoding.UTF8.GetBytes(" EXTRA")).ToArray(),
        };
        // Normalized aliases must also be protected.
        var alias = Parent + "/.TYPOERP.JSON";
        if (kind == "directory")
            await storage.CreateDirectoryAsync(Key(alias));
        else
            await Write(storage, alias, bytes);
        var journal = new CatalogIdentityJournal(storage, new Contexts(fixture), Root);
        await Assert.ThrowsAsync<IOException>(() => journal.RecoverAsync());
        Assert.Null((await Plan()).AppliedAt);
        if (kind != "directory")
            Assert.Equal(bytes, await Read(storage, alias));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingParentOrChangedRootCannotCreateData(bool changedRoot)
    {
        var plan = await Seed();
        var storage = new FakeStorage();
        if (changedRoot)
            await storage.CreateDirectoryAsync(Key(Parent));
        var journal = new CatalogIdentityJournal(
            storage,
            new Contexts(fixture),
            changedRoot ? "/other" : Root
        );
        await Assert.ThrowsAsync<IOException>(() => journal.RecoverAsync());
        Assert.Null(await storage.GetMetadataAsync(Key(Identity)));
        Assert.Null((await Plan()).AppliedAt);
        Assert.Equal(plan.ProductId, (await Plan()).ProductId);
    }

    [Fact]
    public async Task RecoveryPagesPlansAndDoesNotReplayAppliedHistory()
    {
        var storage = new FakeStorage();
        await using var db = fixture.CreateContext();
        for (var index = 0; index < 129; index++)
        {
            var parent = $"Тег/45к Товар{index}";
            await storage.CreateDirectoryAsync(Key(parent));
            db.Add(
                new CatalogIdentityCreationRecord
                {
                    CatalogRoot = Root,
                    RelativePath = parent + "/.typoerp.json",
                }
            );
        }
        // History points at a removed location: it must never be recreated.
        db.Add(
            new CatalogIdentityCreationRecord
            {
                CatalogRoot = Root,
                RelativePath = Identity,
                AppliedAt = DateTimeOffset.UtcNow,
            }
        );
        await db.SaveChangesAsync();
        var journal = new CatalogIdentityJournal(storage, new Contexts(fixture), Root);
        Assert.Equal(129, await journal.RecoverAsync());
        Assert.Equal(0, await journal.RecoverAsync());
        Assert.Null(await storage.GetMetadataAsync(Key(Identity)));
        Assert.Equal(130, await db.IdentityCreations.CountAsync(p => p.AppliedAt != null));
    }

    [Fact]
    public async Task CollisionAppearingDuringCreateIsNotOverwritten()
    {
        var other = Bytes(Guid.NewGuid());
        var armed = true;
        FakeStorage storage = null!;
        storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (armed && point == StorageFaultPoint.BeforeCreate)
                {
                    armed = false;
                    Write(storage, Parent + "/.TYPOERP.JSON", other).GetAwaiter().GetResult();
                }
            }
        );
        await storage.CreateDirectoryAsync(Key(Parent));
        var journal = new CatalogIdentityJournal(storage, new Contexts(fixture), Root);
        await Assert.ThrowsAsync<IOException>(() => journal.CreateAsync(Key(Identity)));
        await Assert.ThrowsAsync<IOException>(() => journal.RecoverAsync());
        Assert.Equal(other, await Read(storage));
        Assert.Null((await Plan()).AppliedAt);
    }

    [Fact]
    public async Task RunnerRecoversBeforeNormalizationAndCommitsOriginalId()
    {
        var plan = await Seed();
        var observedRename = false;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (point == StorageFaultPoint.BeforeRename)
                {
                    using var db = fixture.CreateContext();
                    Assert.NotNull(db.IdentityCreations.Single().AppliedAt);
                    observedRename = true;
                }
            }
        );
        await storage.CreateDirectoryAsync(Key(Parent));
        // Enable normalization explicitly. A pending path must be recovered first.
        await using (var settings = fixture.CreateContext())
        {
            await using var transaction = await settings.Database.BeginTransactionAsync();
            await CatalogValidationSettings.SaveAsync(settings, new(), autoNormalizeNames: true);
            await transaction.CommitAsync();
        }
        await new CatalogSynchronizationRunner(storage, new Contexts(fixture)).RunAsync(Root);
        Assert.True(observedRename);
        Assert.Equal(Bytes(plan.ProductId), await Read(storage));
        await using var db = fixture.CreateContext();
        Assert.Equal(plan.ProductId, (await db.Products.SingleAsync()).Id);
        Assert.NotNull((await Plan()).AppliedAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HttpStartsOnlyAfterIdentityRecovery(bool conflict)
    {
        var plan = await Seed();
        var storage = new FakeStorage();
        await storage.CreateDirectoryAsync(Key(Parent));
        var other = Bytes(Guid.NewGuid());
        if (conflict)
            await Write(storage, Identity, other);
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
                            ["Storage:Root"] = "/storage",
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
            Assert.Equal(other, await Read(storage));
            Assert.Null((await Plan()).AppliedAt);
        }
        else
        {
            using var client = factory.CreateClient();
            Assert.Equal("Healthy", await client.GetStringAsync("/health"));
            Assert.Equal(Bytes(plan.ProductId), await Read(storage));
            Assert.NotNull((await Plan()).AppliedAt);
        }
    }
}
