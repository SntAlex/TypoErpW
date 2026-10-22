using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;
using TypoErp.Domain.Catalog.Products;
using TypoErp.Infrastructure.Catalog;
using TypoErp.Infrastructure.Storage;

namespace TypoErp.Tests;

[Trait("Category", "Integration")]
[Collection("CatalogDatabase")]
public sealed class CatalogSynchronizationRunnerTests(CatalogDatabaseFixture fixture)
    : IClassFixture<CatalogDatabaseFixture>,
        IAsyncLifetime
{
    private const string Root = "/storage/catalog";
    private const string Product = "Тег/45к Товар";

    private static StorageKey Key(string path) => new(StorageArea.Catalog, path);

    private static async Task Write(IStorage storage, string path, string text)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        await storage.CreateAsync(Key(path), stream, stream.Length);
    }

    private static async Task<FakeStorage> Storage()
    {
        var storage = new FakeStorage();
        await Write(storage, Product + "/card_1.pdf", "данные");
        await Write(storage, Product + "/cover.jpg", "обложка");
        return storage;
    }

    private sealed class Contexts(
        CatalogDatabaseFixture fixture,
        SaveChangesInterceptor? interceptor = null
    ) : IDbContextFactory<CatalogDbContext>
    {
        public List<CatalogDbContext> Created { get; } = [];

        public CatalogDbContext CreateDbContext()
        {
            var db = fixture.CreateContext();
            if (interceptor is not null)
            {
                var options = new DbContextOptionsBuilder<CatalogDbContext>()
                    .UseNpgsql(db.Database.GetConnectionString())
                    .AddInterceptors(interceptor)
                    .Options;
                db.Dispose();
                db = new(options);
            }
            Created.Add(db);
            return db;
        }
    }

    private sealed class Failure(bool cancel, CancellationTokenSource cancellation, int failOnSave)
        : SaveChangesInterceptor
    {
        public bool Armed { get; set; } = true;
        private int saves;

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData,
            int result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                Armed
                && eventData.Context!.Database.CurrentTransaction is not null
                && ++saves == failOnSave
            )
            {
                if (cancel)
                {
                    cancellation.Cancel();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                throw new IOException("Сбой после записи проекции.");
            }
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

    [Fact]
    public async Task CommitsCompleteProjectionAndRepeatsWithFreshDisposedContexts()
    {
        var storage = await Storage();
        var contexts = new Contexts(fixture);
        var runner = new CatalogSynchronizationRunner(storage, contexts);
        var first = await runner.RunAsync(Root);
        var id = Assert.Single(first.Products).Source.ClaimedProductId;
        Assert.NotNull(id);
        await using var read = fixture.CreateContext();
        Assert.Equal(id, (await read.Products.SingleAsync()).Id);
        Assert.Equal(3, await read.ProductFiles.CountAsync());
        var fileIds = await read
            .ProductFiles.Select(file => file.Id)
            .OrderBy(id => id)
            .ToArrayAsync();
        var second = await runner.RunAsync(Root);
        Assert.Equal(id, Assert.Single(second.Products).Source.ClaimedProductId);
        Assert.Equal(
            fileIds,
            await read.ProductFiles.Select(file => file.Id).OrderBy(id => id).ToArrayAsync()
        );
        Assert.Equal(contexts.Created.Count, contexts.Created.Distinct().Count());
        Assert.NotSame(contexts.Created[0], contexts.Created[1]);
        foreach (var context in contexts.Created)
            await Assert.ThrowsAsync<ObjectDisposedException>(() => context.Products.ToListAsync());
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 4)]
    [InlineData(true, 4)]
    public async Task FailureAfterDatabaseWriteRollsBackAndRetryKeepsIdentity(
        bool cancel,
        int failOnSave
    )
    {
        var storage = await Storage();
        await storage.CreateDirectoryAsync(Key("Пустой"));
        using var cancellation = new CancellationTokenSource();
        var failure = new Failure(cancel, cancellation, failOnSave);
        var contexts = new Contexts(fixture, failure);
        var runner = new CatalogSynchronizationRunner(storage, contexts);
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                runner.RunAsync(Root, cancellationToken: cancellation.Token)
            );
        else
            await Assert.ThrowsAsync<IOException>(() => runner.RunAsync(Root));
        var id = Assert
            .Single((await new CatalogScanner(storage).ScanAsync()).Products)
            .ClaimedProductId;
        Assert.NotNull(id);
        await using var read = fixture.CreateContext();
        Assert.Empty(await read.Products.ToListAsync());
        Assert.Empty(await read.ProductFiles.ToListAsync());
        Assert.Empty(await read.PrimaryTags.ToListAsync());
        Assert.Empty(await read.Categories.ToListAsync());
        Assert.Empty(await read.SkuReservations.ToListAsync());
        Assert.NotNull((await read.IdentityCreations.SingleAsync()).AppliedAt);
        Assert.NotNull((await read.EmptyTagDeletions.SingleAsync()).CompletedAt);
        Assert.True((await read.EmptyTagDeletions.SingleAsync()).Deleted);
        Assert.Null(await storage.GetMetadataAsync(Key("Пустой")));
        failure.Armed = false;
        await runner.RunAsync(Root);
        Assert.Equal(id, (await read.Products.SingleAsync()).Id);
        Assert.Equal(contexts.Created.Count, contexts.Created.Distinct().Count());
        foreach (var context in contexts.Created)
            await Assert.ThrowsAsync<ObjectDisposedException>(() => context.Products.ToListAsync());
    }

    [Theory]
    [InlineData(StorageFaultPoint.EnumerateEntry)]
    [InlineData(StorageFaultPoint.AfterCreate)]
    public async Task StorageFailurePreservesCommittedProjectionAndRetryRereadsStorage(
        StorageFaultPoint point
    )
    {
        var armed = false;
        var storage = new FakeStorage(
            fault: (actual, _) =>
            {
                if (armed && actual == point)
                    throw new IOException("Сбой хранилища.");
            }
        );
        await Write(storage, Product + "/card.pdf", "данные");
        var contexts = new Contexts(fixture);
        var runner = new CatalogSynchronizationRunner(storage, contexts);
        await runner.RunAsync(Root);
        await Write(storage, "Другой/45к Новый/card.pdf", "новый");
        armed = true;
        await Assert.ThrowsAsync<IOException>(() => runner.RunAsync(Root));
        Assert.Equal(contexts.Created.Count, contexts.Created.Distinct().Count());
        await using var read = fixture.CreateContext();
        Assert.Single(await read.Products.ToListAsync());
        armed = false;
        var actual = await new CatalogScanner(storage).ScanAsync();
        var oldId = actual.Products.Single(p => p.Directory.Key.Path == Product).ClaimedProductId;
        var newId = actual.Products.Single(p => p.Directory.Key.Path != Product).ClaimedProductId;
        await runner.RunAsync(Root);
        var products = await read.Products.AsNoTracking().ToListAsync();
        Assert.Equal(2, products.Count);
        Assert.Contains(products, p => p.Id == oldId);
        if (newId is not null)
            Assert.Contains(products, p => p.Id == newId);
    }

    [Fact]
    public async Task InvalidIdentityRemainsCandidateAndOptionsAffectClassification()
    {
        var storage = await Storage();
        await Write(storage, "Другой/45к Ошибка/.typoerp.json", "повреждён");
        var runner = new CatalogSynchronizationRunner(storage, new Contexts(fixture));
        await runner.RunAsync(Root, new ProductValidationOptions { ImageExtensions = ["png"] });
        await using var read = fixture.CreateContext();
        var product = await read.Products.SingleAsync();
        Assert.False(product.IsValid);
        Assert.False(product.HasCover);
        Assert.Contains("CoverExtension", product.DiagnosticsJson);
        Assert.Single(await read.Candidates.ToListAsync());
        await runner.RunAsync(Root);
        read.ChangeTracker.Clear();
        Assert.True((await read.Products.SingleAsync()).IsValid);
        Assert.Single(await read.Candidates.ToListAsync());
    }

    [Fact]
    public async Task SuccessfulEmptyScanRemovesAbsentProjection()
    {
        var storage = await Storage();
        await new CatalogSynchronizationRunner(storage, new Contexts(fixture)).RunAsync(Root);
        await new CatalogSynchronizationRunner(new FakeStorage(), new Contexts(fixture)).RunAsync(
            Root
        );
        await using var read = fixture.CreateContext();
        Assert.Empty(await read.Products.ToListAsync());
        Assert.Empty(await read.SkuReservations.ToListAsync());
    }

    private async Task Settings(bool enabled, ProductValidationOptions? options = null)
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await CatalogValidationSettings.SaveAsync(
            db,
            options ?? new(),
            autoNormalizeNames: enabled
        );
        await transaction.CommitAsync();
    }

    [Fact]
    public async Task NormalizationRereadsFlagAndPreservesIdentityFilesAndContent()
    {
        var storage = await Storage();
        var runner = new CatalogSynchronizationRunner(storage, new Contexts(fixture));
        var first = await runner.RunAsync(Root);
        var id = Assert.Single(first.Products).Source.ClaimedProductId;
        Assert.Equal(Product, Assert.Single(first.Products).Source.Directory.Key.Path);
        await using var db = fixture.CreateContext();
        var fileIds = await db.ProductFiles.OrderBy(f => f.Id).Select(f => f.Id).ToArrayAsync();
        await Settings(true);
        var normalized = await runner.RunAsync(Root);
        var product = Assert.Single(normalized.Products).Source;
        Assert.Equal("тег/45к товар", product.Directory.Key.Path);
        Assert.Equal(id, product.ClaimedProductId);
        Assert.Equal(
            fileIds,
            await db.ProductFiles.OrderBy(f => f.Id).Select(f => f.Id).ToArrayAsync()
        );
        await using var content = await storage.OpenReadAsync(Key("тег/45к товар/card_1.pdf"));
        using var reader = new StreamReader(content);
        Assert.Equal("данные", await reader.ReadToEndAsync());
        Assert.Equal(
            "тег/45к товар",
            (await db.Products.AsNoTracking().SingleAsync()).RelativePath
        );
        await Settings(false);
        await Write(storage, "Другой/45к Новый/card.pdf", "новый");
        var disabled = await runner.RunAsync(Root);
        Assert.Contains(disabled.Products, p => p.Source.Directory.Key.Path == "Другой/45к Новый");
    }

    [Fact]
    public async Task NormalizationUsesStoredLimitsAndRetainsIssuesAfterIdentityScan()
    {
        var storage = await Storage();
        await Settings(true, new() { NameLimits = new() { MaxPathCharacters = 10 } });
        var result = await new CatalogSynchronizationRunner(
            storage,
            new Contexts(fixture)
        ).RunAsync(Root);
        Assert.Equal(Product, Assert.Single(result.Products).Source.Directory.Key.Path);
        Assert.NotNull(Assert.Single(result.Products).Source.ClaimedProductId);
        Assert.Contains(result.Source.Issues, issue => issue.Code.StartsWith("Normalization"));
        await using var db = fixture.CreateContext();
        Assert.False((await db.Products.SingleAsync()).IsValid);
        // An explicit internal override applies to both normalizer and validator.
        result = await new CatalogSynchronizationRunner(storage, new Contexts(fixture)).RunAsync(
            Root,
            new()
        );
        Assert.Equal("тег/45к товар", Assert.Single(result.Products).Source.Directory.Key.Path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PartialNormalizationFailureOrCancellationPreservesProjectionAndRetryIdentity(
        bool cancel
    )
    {
        var armed = false;
        using var cancellation = new CancellationTokenSource();
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (armed && point == StorageFaultPoint.AfterRename)
                {
                    if (cancel)
                    {
                        cancellation.Cancel();
                        cancellation.Token.ThrowIfCancellationRequested();
                    }
                    throw new IOException("Сбой после переименования.");
                }
            }
        );
        await Write(storage, Product + "/CARD.PDF", "данные");
        var runner = new CatalogSynchronizationRunner(storage, new Contexts(fixture));
        var id = Assert.Single((await runner.RunAsync(Root)).Products).Source.ClaimedProductId;
        await Settings(true);
        armed = true;
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                runner.RunAsync(Root, cancellationToken: cancellation.Token)
            );
        else
            await Assert.ThrowsAsync<IOException>(() => runner.RunAsync(Root));
        await using var db = fixture.CreateContext();
        Assert.Equal(Product, (await db.Products.AsNoTracking().SingleAsync()).RelativePath);
        armed = false;
        var result = await runner.RunAsync(Root);
        Assert.Equal(id, Assert.Single(result.Products).Source.ClaimedProductId);
        Assert.Equal(
            "тег/45к товар",
            (await db.Products.AsNoTracking().SingleAsync()).RelativePath
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProjectionFailureAfterNormalizationRollsBackAndRetryKeepsCreatedIdentity(
        bool cancel
    )
    {
        var storage = await Storage();
        await Settings(true);
        using var cancellation = new CancellationTokenSource();
        var failure = new Failure(cancel, cancellation, 4);
        var runner = new CatalogSynchronizationRunner(storage, new Contexts(fixture, failure));
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                runner.RunAsync(Root, cancellationToken: cancellation.Token)
            );
        else
            await Assert.ThrowsAsync<IOException>(() => runner.RunAsync(Root));
        var product = Assert.Single((await new CatalogScanner(storage).ScanAsync()).Products);
        Assert.Equal("тег/45к товар", product.Directory.Key.Path);
        Assert.NotNull(product.ClaimedProductId);
        await using var db = fixture.CreateContext();
        Assert.Empty(await db.Products.ToListAsync());
        Assert.Empty(await db.ProductFiles.ToListAsync());
        failure.Armed = false;
        var retried = Assert.Single((await runner.RunAsync(Root)).Products).Source;
        Assert.Equal(product.ClaimedProductId, retried.ClaimedProductId);
        Assert.Equal(product.ClaimedProductId, (await db.Products.SingleAsync()).Id);
    }

    private async Task<Guid> SeedCapacity(FakeStorage storage, string tagName)
    {
        await Write(storage, tagName + "/45к Один/card.pdf", "один");
        await Write(storage, tagName + "/45к Два/card.pdf", "два");
        await new CatalogSynchronizationRunner(storage, new Contexts(fixture)).RunAsync(Root);
        await using var db = fixture.CreateContext();
        var tag = await db.PrimaryTags.SingleAsync();
        tag.Capacity = 1;
        await db.SaveChangesAsync();
        return tag.Id;
    }

    private async Task AssertCapacity(FakeStorage storage, Guid id, string name)
    {
        var result = await new CatalogSynchronizationRunner(
            storage,
            new Contexts(fixture)
        ).RunAsync(Root);
        Assert.Equal(2, result.Products.Count);
        await using var db = fixture.CreateContext();
        var tag = await db.PrimaryTags.SingleAsync();
        Assert.Equal(id, tag.Id);
        Assert.Equal(name, tag.Name);
        Assert.Equal(1, tag.Capacity);
        var products = await db.Products.ToListAsync();
        Assert.Equal(2, products.Count);
        Assert.All(
            products,
            product =>
            {
                Assert.Equal(id, product.PrimaryTagId);
                Assert.False(product.IsValid);
                Assert.Contains("PrimaryTagCapacity", product.DiagnosticsJson);
            }
        );
    }

    [Theory]
    [InlineData("ТЕГ", "тег")]
    [InlineData("ТеГ   Один", "тег один")]
    [InlineData("ТЕ\u0308Г", "тёг")]
    public async Task NormalizationPreservesTagIdCapacityAndOverflowOnRepeat(
        string original,
        string canonical
    )
    {
        var storage = new FakeStorage();
        var id = await SeedCapacity(storage, original);
        await Settings(true);
        await AssertCapacity(storage, id, canonical);
        await AssertCapacity(storage, id, canonical);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 4)]
    [InlineData(true, 4)]
    public async Task RenameSurvivesFailureButCapacityIsRecoveredOnRetry(
        bool cancel,
        int failOnSave
    )
    {
        var armed = false;
        using var cancellation = new CancellationTokenSource();
        var storage = new FakeStorage(
            fault: (point, key) =>
            {
                if (
                    armed
                    && failOnSave == 0
                    && point == StorageFaultPoint.AfterRename
                    && !key.Path.Contains('/')
                )
                {
                    if (cancel)
                    {
                        cancellation.Cancel();
                        cancellation.Token.ThrowIfCancellationRequested();
                    }
                    throw new IOException("Сбой после переименования тега.");
                }
            }
        );
        var id = await SeedCapacity(storage, "ТЕГ");
        await Settings(true);
        var failure = new Failure(cancel, cancellation, failOnSave) { Armed = failOnSave > 0 };
        var runner = new CatalogSynchronizationRunner(storage, new Contexts(fixture, failure));
        armed = true;
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                runner.RunAsync(Root, cancellationToken: cancellation.Token)
            );
        else
            await Assert.ThrowsAsync<IOException>(() => runner.RunAsync(Root));
        armed = false;
        await using var db = fixture.CreateContext();
        var unchanged = await db.PrimaryTags.SingleAsync();
        Assert.Equal(id, unchanged.Id);
        Assert.Equal("ТЕГ", unchanged.Name);
        Assert.Equal(1, unchanged.Capacity);
        Assert.All(
            (await new CatalogScanner(storage).ScanAsync()).Products,
            product => Assert.Equal("тег", product.PrimaryTag)
        );
        // Recovery must use the actual scan even when the next caller disables renames.
        await Settings(false);
        await AssertCapacity(storage, id, "тег");
        await AssertCapacity(storage, id, "тег");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AmbiguousDatabaseAliasesNeverDonateCapacity(bool canonicalExists)
    {
        var storage = new FakeStorage();
        var id = await SeedCapacity(storage, "ТЕГ");
        await using var db = fixture.CreateContext();
        var other = new PrimaryTagRecord
        {
            Name = canonicalExists ? "тег" : " Тег ",
            NameKey = "тег",
            Capacity = 7,
        };
        db.PrimaryTags.Add(other);
        await db.SaveChangesAsync();
        await Settings(true);
        await new CatalogSynchronizationRunner(storage, new Contexts(fixture)).RunAsync(Root);
        var tags = await db.PrimaryTags.AsNoTracking().ToListAsync();
        Assert.Equal(canonicalExists ? 2 : 3, tags.Count);
        Assert.Contains(tags, tag => tag.Id == id && tag.Name == "ТЕГ" && tag.Capacity == 1);
        Assert.Contains(tags, tag => tag.Id == other.Id && tag.Capacity == 7);
        var canonical = tags.Single(tag => tag.Name == "тег");
        Assert.Equal(canonicalExists ? 7 : 30, canonical.Capacity);
        Assert.All(
            await db.Products.AsNoTracking().ToListAsync(),
            product => Assert.Equal(canonical.Id, product.PrimaryTagId)
        );
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RemovesEmptyPrimaryTagInitiallyAndAfterLastProduct(
        bool normalize,
        bool hadProduct
    )
    {
        await Settings(normalize);
        var storage = new FakeStorage();
        var runner = new CatalogSynchronizationRunner(storage, new Contexts(fixture));
        if (hadProduct)
        {
            await Write(storage, Product + "/card.pdf", "данные");
            var first = await runner.RunAsync(Root);
            var path = Assert.Single(first.Products).Source.Directory.Key.Path;
            await storage.DeleteAsync(Key(path + "/card.pdf"));
            await storage.DeleteAsync(Key(path + "/.typoerp.json"));
            Assert.True(await storage.DeleteDirectoryIfEmptyAsync(Key(path)));
        }
        else
            await storage.CreateDirectoryAsync(Key("Тег"));
        var result = await runner.RunAsync(Root);
        Assert.Null(await storage.GetMetadataAsync(Key("Тег")));
        Assert.Empty(result.Source.Entries);
        await using var db = fixture.CreateContext();
        Assert.Empty(await db.Products.ToListAsync());
        Assert.Empty(await db.SkuReservations.ToListAsync());
        await runner.RunAsync(Root);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanupPreservesUnknownFilesProductsDirectoriesAndServiceAreas(bool normalize)
    {
        await Settings(normalize);
        var attempted = new List<StorageKey>();
        var storage = new FakeStorage(
            fault: (point, key) =>
            {
                if (point == StorageFaultPoint.BeforeDeleteDirectory)
                    attempted.Add(key);
            }
        );
        await Write(storage, "Файлы/unknown.bin", "неизвестное содержимое");
        await Write(storage, Product + "/card.pdf", "товар");
        await storage.CreateDirectoryAsync(Key("Каталог/Вложенный"));
        await storage.CreateDirectoryAsync(Key("Пустой"));
        foreach (
            var area in Enum.GetValues<StorageArea>().Where(area => area != StorageArea.Catalog)
        )
            await storage.CreateDirectoryAsync(new(area, "Пустой"));
        await new CatalogSynchronizationRunner(storage, new Contexts(fixture)).RunAsync(Root);
        Assert.Equal(Key(normalize ? "пустой" : "Пустой"), Assert.Single(attempted));
        Assert.NotNull(await storage.GetMetadataAsync(Key("Каталог/Вложенный")));
        Assert.NotNull(await storage.GetMetadataAsync(Key(Product)));
        await using var file = await storage.OpenReadAsync(Key("Файлы/unknown.bin"));
        using var reader = new StreamReader(file);
        Assert.Equal("неизвестное содержимое", await reader.ReadToEndAsync());
        foreach (
            var area in Enum.GetValues<StorageArea>().Where(area => area != StorageArea.Catalog)
        )
            Assert.NotNull(await storage.GetMetadataAsync(new(area, "Пустой")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IncompleteScanDoesNotAttemptCleanup(bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var deletes = 0;
        var storage = new FakeStorage(
            fault: (point, key) =>
            {
                if (point == StorageFaultPoint.BeforeDeleteDirectory)
                    deletes++;
                if (point == StorageFaultPoint.EnumerateEntry && key.Path == "Я")
                {
                    if (cancel)
                    {
                        cancellation.Cancel();
                        cancellation.Token.ThrowIfCancellationRequested();
                    }
                    throw new IOException("Неполный обход.");
                }
            }
        );
        await storage.CreateDirectoryAsync(Key("А"));
        await storage.CreateDirectoryAsync(Key("Я"));
        var runner = new CatalogSynchronizationRunner(storage, new Contexts(fixture));
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                runner.RunAsync(Root, cancellationToken: cancellation.Token)
            );
        else
            await Assert.ThrowsAsync<IOException>(() => runner.RunAsync(Root));
        Assert.Equal(0, deletes);
        Assert.NotNull(await storage.GetMetadataAsync(Key("А")));
    }

    [Theory]
    [InlineData(StorageFaultPoint.BeforeDeleteDirectory, false)]
    [InlineData(StorageFaultPoint.AfterDeleteDirectory, false)]
    [InlineData(StorageFaultPoint.BeforeDeleteDirectory, true)]
    [InlineData(StorageFaultPoint.AfterDeleteDirectory, true)]
    public async Task CleanupFailurePropagatesAndRetryReadsActualStorage(
        StorageFaultPoint failure,
        bool cancel
    )
    {
        using var cancellation = new CancellationTokenSource();
        var armed = false;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (armed && point == failure)
                {
                    if (cancel)
                    {
                        cancellation.Cancel();
                        cancellation.Token.ThrowIfCancellationRequested();
                    }
                    throw new IOException("Сбой удаления.");
                }
            }
        );
        await Write(storage, Product + "/card.pdf", "товар");
        var runner = new CatalogSynchronizationRunner(storage, new Contexts(fixture));
        var first = await runner.RunAsync(Root);
        var id = Assert.Single(first.Products).Source.ClaimedProductId;
        await storage.CreateDirectoryAsync(Key("Пустой"));
        await Write(storage, "Другой/46к Новый/card.pdf", "новый товар");
        armed = true;
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                runner.RunAsync(Root, cancellationToken: cancellation.Token)
            );
        else
            await Assert.ThrowsAsync<IOException>(() => runner.RunAsync(Root));
        Assert.Equal(
            failure == StorageFaultPoint.AfterDeleteDirectory,
            await storage.GetMetadataAsync(Key("Пустой")) is null
        );
        await using var db = fixture.CreateContext();
        Assert.Equal(id, (await db.Products.AsNoTracking().SingleAsync()).Id);
        armed = false;
        var result = await runner.RunAsync(Root);
        Assert.Equal(2, result.Products.Count);
        Assert.Null(await storage.GetMetadataAsync(Key("Пустой")));
        Assert.Equal(2, await db.Products.CountAsync());
    }

    [Fact]
    public async Task EntryAppearingBeforeDeleteIsPreservedAndRescanned()
    {
        FakeStorage storage = null!;
        storage = new FakeStorage(
            fault: (point, key) =>
            {
                if (point == StorageFaultPoint.BeforeDeleteDirectory && key.Path == "Тег")
                    Write(storage, "Тег/unknown.bin", "новые данные").GetAwaiter().GetResult();
            }
        );
        await storage.CreateDirectoryAsync(Key("Тег"));
        var result = await new CatalogSynchronizationRunner(
            storage,
            new Contexts(fixture)
        ).RunAsync(Root);
        Assert.NotNull(await storage.GetMetadataAsync(Key("Тег/unknown.bin")));
        Assert.Contains(
            result.Source.Issues,
            issue => issue.Code == "UnexpectedFile" && issue.Path == "Тег/unknown.bin"
        );
        Assert.Contains(result.Source.Entries, entry => entry.Key.Path == "Тег");
    }

    [Fact]
    public async Task DamagedSettingsFailBeforeAnyStorageMutation()
    {
        var storage = await Storage();
        await using var db = fixture.CreateContext();
        db.ValidationSettings.Add(new() { ValidationJson = "{\"AutoNormalizeNames\":null}" });
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new CatalogSynchronizationRunner(storage, new Contexts(fixture)).RunAsync(Root)
        );
        var snapshot = await new CatalogScanner(storage).ScanAsync();
        Assert.Equal(Product, Assert.Single(snapshot.Products).Directory.Key.Path);
        Assert.Null(Assert.Single(snapshot.Products).ClaimedProductId);
        Assert.Empty(await db.Products.ToListAsync());
    }

    [Fact]
    public async Task AlreadyCancelledDoesNotCreateIdentityOrContext()
    {
        var storage = await Storage();
        var contexts = new Contexts(fixture);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new CatalogSynchronizationRunner(storage, contexts).RunAsync(
                Root,
                cancellationToken: cancellation.Token
            )
        );
        Assert.Empty(contexts.Created);
        Assert.Null(await storage.GetMetadataAsync(Key(Product + "/.typoerp.json")));
    }
}
