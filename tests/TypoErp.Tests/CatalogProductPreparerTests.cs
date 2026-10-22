using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;
using TypoErp.Domain.Catalog.Products;
using TypoErp.Infrastructure.Catalog;

namespace TypoErp.Tests;

[Trait("Category", "Integration")]
[Collection("CatalogDatabase")]
public sealed class CatalogProductPreparerTests(CatalogDatabaseFixture fixture)
    : IClassFixture<CatalogDatabaseFixture>
{
    private static ScannedProduct Observation(
        Guid? id,
        string path = "Тег/45к Товар",
        ProductIdentityState state = ProductIdentityState.Valid,
        params string[] files
    )
    {
        StorageEntry Entry(string name, bool directory = false) =>
            new(
                new(StorageArea.Catalog, name),
                directory ? 0 : 3,
                DateTimeOffset.UnixEpoch,
                directory ? StorageEntryKind.Directory : StorageEntryKind.File
            );
        return new(
            Entry(path, true),
            path.Split('/')[0],
            path.Split('/')[1],
            (files.Length == 0 ? new[] { "card_1.pdf", "cover.jpg", "video.mp4" } : files)
                .Select(file => Entry(path + "/" + file))
                .ToArray(),
            state,
            id
        );
    }

    private static ValidatedCatalogSnapshot Snapshot(params ScannedProduct[] products) =>
        CatalogSnapshotValidator.Validate(
            new(
                products
                    .SelectMany(product => product.Entries.Prepend(product.Directory))
                    .ToArray(),
                products,
                []
            ),
            "/storage/catalog",
            []
        );

    private static async Task<IReadOnlyList<CatalogProductFileSource>> Prepare(
        CatalogDbContext db,
        ValidatedCatalogSnapshot snapshot
    )
    {
        var references = await CatalogReferencePreparer.PrepareAsync(db, snapshot);
        return await CatalogProductPreparer.PrepareAsync(db, snapshot, references);
    }

    private static ProductIssue[] Issues(string json) =>
        JsonSerializer.Deserialize<ProductIssue[]>(json)!;

    [Fact]
    public async Task CreatesProductsAndFilesTogetherWithoutSavingIntermediateProjection()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var id = Guid.NewGuid();
        var sources = await Prepare(db, Snapshot(Observation(id)));
        var source = Assert.Single(sources);
        Assert.Equal(id, source.Product.Id);
        Assert.True(source.Product.IsValid);
        Assert.True(source.Product.HasCover);
        Assert.True(source.Product.HasVideoCover);
        Assert.Empty(await db.Products.AsNoTracking().ToListAsync());
        await CatalogFilePreparer.PrepareAsync(db, sources);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var product = await db.Products.SingleAsync();
        Assert.Equal("Тег/45к Товар", product.RelativePath);
        Assert.Equal("45к товар", product.SkuKey);
        Assert.Equal("45к Товар", product.Sku);
        Assert.Empty(Issues(product.DiagnosticsJson));
        Assert.Equal("card", (await db.Categories.SingleAsync()).Key);
        Assert.Equal("45к", (await db.Formats.SingleAsync()).Key);
        Assert.Equal(3, await db.ProductFiles.CountAsync());
        Assert.Empty(await db.SkuReservations.ToListAsync());
    }

    [Fact]
    public async Task RepeatRenameAndMovePreserveProductFilesTagsAndReservation()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var id = Guid.NewGuid();
        var sources = await Prepare(db, Snapshot(Observation(id)));
        await CatalogFilePreparer.PrepareAsync(db, sources);
        await db.SaveChangesAsync();
        var fileIds = await db
            .ProductFiles.OrderBy(file => file.Name)
            .Select(file => file.Id)
            .ToArrayAsync();
        var tag = new AdditionalTagRecord { Name = "Важный" };
        db.AddRange(
            tag,
            new ProductTagRecord { ProductId = id, TagId = tag.Id },
            new SkuReservation { ProductId = id, SkuKey = "45к товар" }
        );
        await db.SaveChangesAsync();
        for (var i = 0; i < 2; i++)
        {
            db.ChangeTracker.Clear();
            db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
            sources = await Prepare(db, Snapshot(Observation(id, "Другой/50к Переименован")));
            await CatalogFilePreparer.PrepareAsync(db, sources);
            await db.SaveChangesAsync();
        }
        db.ChangeTracker.Clear();
        var product = await db.Products.SingleAsync();
        Assert.Equal(id, product.Id);
        Assert.Equal("Другой/50к Переименован", product.RelativePath);
        Assert.Equal("50к переименован", product.SkuKey);
        Assert.Equal(
            fileIds,
            await db.ProductFiles.OrderBy(file => file.Name).Select(file => file.Id).ToArrayAsync()
        );
        Assert.Equal(tag.Id, (await db.ProductTags.SingleAsync()).TagId);
        Assert.Equal("45к товар", (await db.SkuReservations.SingleAsync()).SkuKey);
    }

    [Fact]
    public async Task InvalidProductWithUniqueIdentityRemainsProductWithClassificationAndDiagnostics()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var id = Guid.NewGuid();
        var source = Assert.Single(
            await Prepare(db, Snapshot(Observation(id, "Тег/БезФормата", files: ["card_1.pdf"])))
        );
        await db.SaveChangesAsync();
        Assert.Equal(id, source.Product.Id);
        Assert.False(source.Product.IsValid);
        Assert.NotEmpty(Issues(source.Product.DiagnosticsJson));
        Assert.NotNull(source.Product.CategoryId);
        Assert.Null(source.Product.FormatId);
        Assert.False(source.Product.HasCover);
        Assert.False(source.Product.HasVideoCover);
        Assert.Empty(await db.Candidates.ToListAsync());
    }

    [Theory]
    [InlineData(ProductIdentityState.Missing)]
    [InlineData(ProductIdentityState.Invalid)]
    [InlineData(ProductIdentityState.Duplicate)]
    public async Task UnclearIdentityRemainsCandidateAndRepeatPreservesCandidateId(
        ProductIdentityState state
    )
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        Guid? id = state == ProductIdentityState.Duplicate ? Guid.NewGuid() : null;
        var snapshot = Snapshot(Observation(id, state: state));
        Guid candidateId = default;
        for (var i = 0; i < 2; i++)
        {
            Assert.Empty(await Prepare(db, snapshot));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var candidate = await db.Candidates.SingleAsync();
            if (i == 0)
                candidateId = candidate.Id;
            Assert.Equal(candidateId, candidate.Id);
            Assert.Equal(id, candidate.ClaimedProductId);
            Assert.Equal("Тег", candidate.PrimaryTag);
            Assert.Equal("45к Товар", candidate.Sku);
            Assert.NotEmpty(Issues(candidate.DiagnosticsJson));
            db.ChangeTracker.Clear();
        }
        Assert.Empty(await db.Products.ToListAsync());
    }

    [Fact]
    public async Task DuplicateKnownIdHasTwoCandidatesWithoutMovingOrMergingExistingProduct()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var id = Guid.NewGuid();
        var initial = await Prepare(db, Snapshot(Observation(id)));
        await CatalogFilePreparer.PrepareAsync(db, initial);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Empty(
            await Prepare(
                db,
                Snapshot(
                    Observation(id, "А/45к Копия", ProductIdentityState.Duplicate),
                    Observation(id, "Б/50к Копия", ProductIdentityState.Duplicate)
                )
            )
        );
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var product = await db.Products.SingleAsync();
        Assert.Equal("Тег/45к Товар", product.RelativePath);
        Assert.False(product.IsValid);
        Assert.Contains(Issues(product.DiagnosticsJson), issue => issue.Code == "IdentityConflict");
        Assert.Equal(2, await db.Candidates.CountAsync());
        Assert.All(
            await db.Candidates.ToListAsync(),
            candidate => Assert.Equal(id, candidate.ClaimedProductId)
        );
        Assert.Equal(3, await db.ProductFiles.CountAsync());
    }

    [Theory]
    [InlineData("Trash", true)]
    [InlineData("Catalog", true)]
    [InlineData("Quarantine", false)]
    public async Task IdentityOutsideActiveCatalogBecomesCandidateWithoutTouchingOwner(
        string area,
        bool trashed
    )
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var id = Guid.NewGuid();
        await Prepare(db, Snapshot(Observation(id)));
        await db.SaveChangesAsync();
        var product = await db.Products.SingleAsync();
        product.StorageArea = area;
        product.TrashedAt = trashed ? DateTimeOffset.UnixEpoch : null;
        await db.SaveChangesAsync();
        var before = JsonSerializer.Serialize(product);
        db.ChangeTracker.Clear();
        Assert.Empty(await Prepare(db, Snapshot(Observation(id, "Новый/50к Копия"))));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(before, JsonSerializer.Serialize(await db.Products.SingleAsync()));
        var candidate = await db.Candidates.SingleAsync();
        Assert.Contains(
            Issues(candidate.DiagnosticsJson),
            issue => issue.Code == "IdentityOutsideCatalog"
        );
    }

    [Fact]
    public async Task CorrectedIdentityReplacesCandidateAtExactPathWithoutReusingItsId()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        await Prepare(db, Snapshot(Observation(null, state: ProductIdentityState.Invalid)));
        await db.SaveChangesAsync();
        var candidateId = (await db.Candidates.SingleAsync()).Id;
        db.ChangeTracker.Clear();
        var id = Guid.NewGuid();
        Assert.Equal(id, Assert.Single(await Prepare(db, Snapshot(Observation(id)))).Product.Id);
        await db.SaveChangesAsync();
        Assert.Empty(await db.Candidates.ToListAsync());
        Assert.NotEqual(candidateId, (await db.Products.SingleAsync()).Id);
    }

    [Fact]
    public async Task NormalizedSkuAliasesKeepSeparateProductsAndExactPaths()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var sources = await Prepare(
            db,
            Snapshot(Observation(Guid.NewGuid()), Observation(Guid.NewGuid(), "ТЕГ/45К ТОВАР"))
        );
        await db.SaveChangesAsync();
        Assert.Equal(2, sources.Count);
        Assert.All(sources, item => Assert.False(item.Product.IsValid));
        Assert.Equal(2, sources.Select(item => item.Product.RelativePath).Distinct().Count());
        Assert.Single(sources.Select(item => item.Product.SkuKey).Distinct());
        Assert.Empty(await db.SkuReservations.ToListAsync());
    }

    [Fact]
    public async Task ScannerDiagnosticsAreKeptForOnlyTheirProduct()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var snapshot = Snapshot(
            Observation(Guid.NewGuid()),
            Observation(null, "Тег/45к Товар2", ProductIdentityState.Invalid)
        );
        snapshot = snapshot with
        {
            Source = snapshot.Source with
            {
                Issues =
                [
                    new("ReadDiagnostic", "Тег/45к Товар/файл", "Диагностика файла."),
                    new("InvalidIdentity", "Тег/45к Товар2", "Повреждена идентичность."),
                ],
            },
        };
        var source = Assert.Single(await Prepare(db, snapshot));
        await db.SaveChangesAsync();
        Assert.False(source.Product.IsValid);
        var issue = Assert.Single(Issues(source.Product.DiagnosticsJson));
        Assert.Equal("ReadDiagnostic", issue.Code);
        Assert.Contains(
            Issues((await db.Candidates.SingleAsync()).DiagnosticsJson),
            item => item.Code == "InvalidIdentity"
        );
    }

    [Fact]
    public async Task RollbackRestoresProductsCandidatesAndReferences()
    {
        await using var db = fixture.CreateContext();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await Prepare(
                db,
                Snapshot(
                    Observation(Guid.NewGuid()),
                    Observation(null, "Б/50к Невалидный", ProductIdentityState.Invalid)
                )
            );
            Assert.Empty(await db.Products.AsNoTracking().ToListAsync());
            Assert.Empty(await db.Candidates.AsNoTracking().ToListAsync());
            await db.SaveChangesAsync();
            Assert.Single(await db.Products.AsNoTracking().ToListAsync());
            Assert.Single(await db.Candidates.AsNoTracking().ToListAsync());
            await tx.RollbackAsync();
        }
        db.ChangeTracker.Clear();
        Assert.Empty(await db.Products.ToListAsync());
        Assert.Empty(await db.Candidates.ToListAsync());
        Assert.Empty(await db.PrimaryTags.ToListAsync());
    }

    [Fact]
    public async Task EmptySnapshotDoesNotDeleteUnobservedRecords()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        await Prepare(
            db,
            Snapshot(
                Observation(Guid.NewGuid()),
                Observation(null, "А/45к Невалидный", ProductIdentityState.Invalid)
            )
        );
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Empty(await Prepare(db, Snapshot()));
        await db.SaveChangesAsync();
        Assert.Single(await db.Products.ToListAsync());
        Assert.Single(await db.Candidates.ToListAsync());
    }

    [Fact]
    public async Task UnknownDuplicateUuidAndMalformedAliasesStaySeparateCandidates()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var id = Guid.NewGuid();
        Assert.Empty(
            await Prepare(
                db,
                Snapshot(
                    Observation(id, "А/45к Один", ProductIdentityState.Duplicate),
                    Observation(id, "Б/50к Два", ProductIdentityState.Duplicate),
                    Observation(null, "Тег/60к Три", ProductIdentityState.Invalid),
                    Observation(null, "ТЕГ/60К ТРИ", ProductIdentityState.Invalid)
                )
            )
        );
        await db.SaveChangesAsync();
        Assert.Equal(4, await db.Candidates.CountAsync());
        Assert.Equal(2, await db.Candidates.CountAsync(item => item.ClaimedProductId == id));
        Assert.Empty(await db.Products.ToListAsync());
        Assert.Empty(await db.ProductFiles.ToListAsync());
    }

    [Fact]
    public async Task RevalidationClearsOldClassificationCoverFlagsAndDiagnostics()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var id = Guid.NewGuid();
        await Prepare(db, Snapshot(Observation(id, files: ["cover.jpg", "video.mp4"])));
        await db.SaveChangesAsync();
        Assert.False((await db.Products.SingleAsync()).IsValid);
        db.ChangeTracker.Clear();
        var source = Assert.Single(
            await Prepare(db, Snapshot(Observation(id, files: ["box_1.pdf"])))
        );
        await db.SaveChangesAsync();
        Assert.True(source.Product.IsValid);
        Assert.False(source.Product.HasCover);
        Assert.False(source.Product.HasVideoCover);
        Assert.Empty(Issues(source.Product.DiagnosticsJson));
        Assert.Equal(
            "box",
            (await db.Categories.SingleAsync(item => item.Id == source.Product.CategoryId)).Key
        );
    }

    [Fact]
    public async Task AmbiguousExistingCandidatesFailWithoutChoosingOne()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        db.Candidates.AddRange(
            new ProductCandidate { RelativePath = "Тег/45к Товар" },
            new ProductCandidate { RelativePath = "Тег/45к Товар" }
        );
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Prepare(db, Snapshot(Observation(Guid.NewGuid())))
        );
        Assert.Empty(db.ChangeTracker.Entries<CatalogProduct>());
        Assert.All(
            db.ChangeTracker.Entries<ProductCandidate>(),
            entry => Assert.Equal(EntityState.Unchanged, entry.State)
        );
    }

    [Fact]
    public async Task RequiresTransactionAndHonorsCancellation()
    {
        await using var db = fixture.CreateContext();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CatalogProductPreparer.PrepareAsync(db, Snapshot(), [])
        );
        await using var tx = await db.Database.BeginTransactionAsync();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CatalogProductPreparer.PrepareAsync(db, Snapshot(), [], cancellation.Token)
        );
        Assert.False(db.ChangeTracker.HasChanges());
    }

    [Fact]
    public async Task AmbiguousValidUuidInputIsRejectedWithoutSelectingWinner()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var id = Guid.NewGuid();
        var snapshot = Snapshot(Observation(id), Observation(id, "Б/50к Другой"));
        var references = await CatalogReferencePreparer.PrepareAsync(db, snapshot);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CatalogProductPreparer.PrepareAsync(db, snapshot, references)
        );
        Assert.Empty(db.ChangeTracker.Entries<CatalogProduct>());
        Assert.Empty(db.ChangeTracker.Entries<ProductCandidate>());
    }

    [Fact]
    public async Task IncompleteReferencesAndUnsavedProductChangesAreRejected()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var snapshot = Snapshot(Observation(Guid.NewGuid()));
        var references = await CatalogReferencePreparer.PrepareAsync(db, snapshot);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CatalogProductPreparer.PrepareAsync(db, snapshot, [])
        );
        await CatalogProductPreparer.PrepareAsync(db, snapshot, references);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CatalogProductPreparer.PrepareAsync(db, snapshot, references)
        );
    }
}
