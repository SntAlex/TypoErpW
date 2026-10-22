using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;
using TypoErp.Domain.Catalog.Products;
using TypoErp.Infrastructure.Catalog;

namespace TypoErp.Tests;

[Trait("Category", "Integration")]
[Collection("CatalogDatabase")]
public sealed class CatalogAbsencePreparerTests(CatalogDatabaseFixture fixture)
    : IClassFixture<CatalogDatabaseFixture>
{
    private static StorageEntry Entry(
        string path,
        StorageEntryKind kind = StorageEntryKind.Directory
    ) => new(new(StorageArea.Catalog, path), 0, DateTimeOffset.UnixEpoch, kind);

    private static ScannedProduct Observation(
        Guid? id,
        string path,
        ProductIdentityState state = ProductIdentityState.Valid
    ) =>
        new(
            Entry(path),
            path.Split('/')[0],
            path.Split('/')[1],
            [Entry(path + "/card_1.pdf", StorageEntryKind.File)],
            state,
            id
        );

    private static CatalogSnapshot Snapshot(params ScannedProduct[] products) =>
        new(
            products.SelectMany(product => product.Entries.Prepend(product.Directory)).ToArray(),
            products,
            []
        );

    private static async Task<CatalogProduct> Seed(
        CatalogDbContext db,
        string area = "Catalog",
        bool trashed = false
    )
    {
        var tag = new PrimaryTagRecord { Name = "Тег", NameKey = "тег" };
        var extra = new AdditionalTagRecord { Name = "Важный" };
        var category = new CategoryRecord { Key = "card" };
        var product = new CatalogProduct
        {
            PrimaryTagId = tag.Id,
            CategoryId = category.Id,
            Sku = "45к Товар",
            SkuKey = "45к товар",
            RelativePath = "Тег/45к Товар",
            IsValid = true,
            StorageArea = area,
            TrashedAt = trashed ? DateTimeOffset.UnixEpoch : null,
        };
        db.AddRange(
            tag,
            extra,
            category,
            product,
            new ProductFileRecord
            {
                ProductId = product.Id,
                Name = "card_1.pdf",
                Size = 10,
            },
            new ProductTagRecord { ProductId = product.Id, TagId = extra.Id },
            new SkuReservation { ProductId = product.Id, SkuKey = product.SkuKey }
        );
        await db.SaveChangesAsync();
        return product;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullEmptySnapshotDeletesOnlyProjectionAndOwnedRecords(bool noTracking)
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var product = await Seed(db);
        db.Candidates.Add(new() { RelativePath = "Тег/Кандидат" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        if (noTracking)
            db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        await CatalogAbsencePreparer.PrepareAsync(db, Snapshot());
        Assert.Equal(1, await db.Products.AsNoTracking().CountAsync()); // No implicit SaveChanges.
        await db.SaveChangesAsync();
        Assert.Empty(await db.Products.ToListAsync());
        Assert.Empty(await db.Candidates.ToListAsync());
        Assert.Empty(await db.ProductFiles.ToListAsync());
        Assert.Empty(await db.ProductTags.ToListAsync());
        Assert.Empty(await db.SkuReservations.ToListAsync());
        Assert.Single(await db.PrimaryTags.ToListAsync());
        Assert.Single(await db.AdditionalTags.ToListAsync());
        Assert.Single(await db.Categories.ToListAsync());
        await CatalogAbsencePreparer.PrepareAsync(db, Snapshot());
        await db.SaveChangesAsync();
        Assert.False(db.ChangeTracker.HasChanges());
    }

    [Theory]
    [InlineData("Trash", true)]
    [InlineData("Catalog", true)]
    [InlineData("Quarantine", false)]
    [InlineData("Staging", false)]
    public async Task UnscannedAreasAndTrashKeepAllMetadata(string area, bool trashed)
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var product = await Seed(db, area, trashed);
        db.Candidates.Add(new() { StorageArea = "Quarantine", RelativePath = "Нет/Пути" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await CatalogAbsencePreparer.PrepareAsync(db, Snapshot());
        await db.SaveChangesAsync();
        Assert.Equal(product.Id, (await db.Products.SingleAsync()).Id);
        Assert.True((await db.Products.SingleAsync()).IsValid);
        Assert.Single(await db.SkuReservations.ToListAsync());
        Assert.Single(await db.ProductFiles.ToListAsync());
        Assert.Single(await db.ProductTags.ToListAsync());
        Assert.Single(await db.Candidates.ToListAsync());
    }

    [Theory]
    [InlineData(ProductIdentityState.Valid)]
    [InlineData(ProductIdentityState.Duplicate)]
    [InlineData(ProductIdentityState.Invalid)]
    public async Task ObservedIdProtectsOwnerRegardlessOfItsOldPath(ProductIdentityState state)
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var product = await Seed(db);
        db.ChangeTracker.Clear();
        var snapshot = Snapshot(Observation(product.Id, "Другой/Новый", state));
        await CatalogAbsencePreparer.PrepareAsync(db, snapshot);
        await db.SaveChangesAsync();
        Assert.Equal(product.Id, (await db.Products.SingleAsync()).Id);
        Assert.Single(await db.SkuReservations.ToListAsync());
        Assert.Single(await db.ProductFiles.ToListAsync());
    }

    [Theory]
    [InlineData("Тег/45к Товар", false)]
    [InlineData("ТЕГ/45К ТОВАР", false)]
    [InlineData("Тег/45к Товар/Неизвестный/файл", true)]
    public async Task PhysicalEvidenceProtectsMetadataButInvalidatesUnconfirmedOwner(
        string path,
        bool unexpected
    )
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var product = await Seed(db);
        product.DiagnosticsJson = JsonSerializer.Serialize(
            new[] { new ProductIssue("OldIssue", "Старая диагностика") }
        );
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var snapshot = unexpected
            ? new CatalogSnapshot([Entry(path, StorageEntryKind.File)], [], [])
            : Snapshot(Observation(null, path, ProductIdentityState.Invalid));
        for (var i = 0; i < 2; i++)
        {
            await CatalogAbsencePreparer.PrepareAsync(db, snapshot);
            await db.SaveChangesAsync();
        }
        var owner = await db.Products.SingleAsync();
        Assert.False(owner.IsValid);
        var issues = JsonSerializer.Deserialize<ProductIssue[]>(owner.DiagnosticsJson)!;
        Assert.Single(issues, issue => issue.Code == "IdentityUnconfirmed");
        Assert.Contains(issues, issue => issue.Code == "OldIssue");
        Assert.Single(await db.SkuReservations.ToListAsync());
        Assert.Single(await db.ProductFiles.ToListAsync());
        Assert.Single(await db.ProductTags.ToListAsync());
    }

    [Fact]
    public async Task CandidatesUseExactObservedPathsAndKeepIds()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var present = new ProductCandidate { RelativePath = "Тег/Кандидат" };
        db.Candidates.AddRange(
            present,
            new ProductCandidate { RelativePath = "ТЕГ/КАНДИДАТ" },
            new ProductCandidate { RelativePath = "Другой/Отсутствует" }
        );
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await CatalogAbsencePreparer.PrepareAsync(
            db,
            Snapshot(Observation(null, present.RelativePath, ProductIdentityState.Invalid))
        );
        await db.SaveChangesAsync();
        Assert.Equal(present.Id, (await db.Candidates.SingleAsync()).Id);
    }

    [Fact]
    public async Task PreparationTogetherKeepsMovedProductAndNewCandidatesWhileRemovingAbsent()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var moved = await Seed(db);
        var absent = new CatalogProduct
        {
            PrimaryTagId = moved.PrimaryTagId,
            RelativePath = "Тег/Отсутствует",
        };
        db.Products.Add(absent);
        db.Candidates.Add(new() { RelativePath = "Тег/СтарыйКандидат" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var newId = Guid.NewGuid();
        var snapshot = Snapshot(
            Observation(moved.Id, "Новый/50к Переименован"),
            Observation(newId, "Новый/60к Новый"),
            Observation(null, "Новый/БезIdentity", ProductIdentityState.Invalid)
        );
        var validated = CatalogSnapshotValidator.Validate(snapshot, "/storage/catalog", []);
        var references = await CatalogReferencePreparer.PrepareAsync(db, validated);
        var sources = await CatalogProductPreparer.PrepareAsync(db, validated, references);
        await CatalogFilePreparer.PrepareAsync(db, sources);
        await CatalogAbsencePreparer.PrepareAsync(db, snapshot);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(2, await db.Products.CountAsync());
        Assert.Equal(
            "Новый/50к Переименован",
            (await db.Products.SingleAsync(product => product.Id == moved.Id)).RelativePath
        );
        Assert.True(await db.Products.AnyAsync(product => product.Id == newId));
        Assert.Equal("Новый/БезIdentity", (await db.Candidates.SingleAsync()).RelativePath);
        Assert.Equal(moved.Id, (await db.SkuReservations.SingleAsync()).ProductId);
        Assert.Single(await db.ProductTags.ToListAsync());
    }

    [Fact]
    public async Task RollbackRestoresOwnerFilesTagsAndReservation()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var product = await Seed(db);
        await tx.CreateSavepointAsync("before_cleanup");
        await CatalogAbsencePreparer.PrepareAsync(db, Snapshot());
        await db.SaveChangesAsync();
        Assert.Empty(await db.Products.ToListAsync());
        await tx.RollbackToSavepointAsync("before_cleanup");
        db.ChangeTracker.Clear();
        Assert.Equal(product.Id, (await db.Products.SingleAsync()).Id);
        Assert.Single(await db.ProductFiles.ToListAsync());
        Assert.Single(await db.ProductTags.ToListAsync());
        Assert.Single(await db.SkuReservations.ToListAsync());
    }

    [Fact]
    public async Task RequiresTransactionAndRejectsCancellationBeforeMutation()
    {
        await using var db = fixture.CreateContext();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CatalogAbsencePreparer.PrepareAsync(db, Snapshot())
        );
        await using var tx = await db.Database.BeginTransactionAsync();
        var product = await Seed(db);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CatalogAbsencePreparer.PrepareAsync(db, Snapshot(), cts.Token)
        );
        Assert.Equal(EntityState.Unchanged, db.Entry(product).State);
        Assert.Single(await db.Products.ToListAsync());
    }

    [Fact]
    public async Task ForeignAreaSnapshotCannotTriggerDeletion()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var product = await Seed(db);
        var snapshot = new CatalogSnapshot(
            [
                new(
                    new(StorageArea.Trash, "Тег/Товар"),
                    0,
                    DateTimeOffset.UnixEpoch,
                    StorageEntryKind.Directory
                ),
            ],
            [],
            []
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CatalogAbsencePreparer.PrepareAsync(db, snapshot)
        );
        Assert.Equal(EntityState.Unchanged, db.Entry(product).State);
    }

    [Fact]
    public async Task ReplacementIdentityAtSamePathPreservesAndInvalidatesOldOwner()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var old = await Seed(db);
        db.ChangeTracker.Clear();
        var snapshot = Snapshot(Observation(Guid.NewGuid(), old.RelativePath));
        var validated = CatalogSnapshotValidator.Validate(snapshot, "/storage/catalog", []);
        var references = await CatalogReferencePreparer.PrepareAsync(db, validated);
        await CatalogProductPreparer.PrepareAsync(db, validated, references);
        await CatalogAbsencePreparer.PrepareAsync(db, snapshot);
        await db.SaveChangesAsync();
        Assert.Equal(2, await db.Products.CountAsync());
        Assert.False((await db.Products.SingleAsync(product => product.Id == old.Id)).IsValid);
        Assert.Equal(old.Id, (await db.SkuReservations.SingleAsync()).ProductId);
        Assert.Equal(old.Id, (await db.ProductTags.SingleAsync()).ProductId);
    }

    [Fact]
    public async Task PendingTrashMoveIsPreservedAndPendingReservationIsDeletedWithAbsentOwner()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var retained = await Seed(db);
        var candidate = new ProductCandidate { RelativePath = "Тег/Кандидат" };
        var absent = new CatalogProduct
        {
            PrimaryTagId = retained.PrimaryTagId,
            RelativePath = "Тег/Нет",
        };
        db.AddRange(candidate, absent);
        await db.SaveChangesAsync();
        retained.StorageArea = "Trash";
        retained.TrashedAt = DateTimeOffset.UnixEpoch;
        candidate.StorageArea = "Quarantine";
        db.SkuReservations.Add(new() { ProductId = absent.Id, SkuKey = "новый резерв" });
        await CatalogAbsencePreparer.PrepareAsync(db, Snapshot());
        await CatalogAbsencePreparer.PrepareAsync(db, Snapshot());
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(retained.Id, (await db.Products.SingleAsync()).Id);
        Assert.Equal("Trash", (await db.Products.SingleAsync()).StorageArea);
        Assert.Equal("Quarantine", (await db.Candidates.SingleAsync()).StorageArea);
        Assert.Equal(retained.Id, (await db.SkuReservations.SingleAsync()).ProductId);
    }
}
