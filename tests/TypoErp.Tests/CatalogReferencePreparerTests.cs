using Microsoft.EntityFrameworkCore;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;
using TypoErp.Infrastructure.Catalog;

namespace TypoErp.Tests;

[Trait("Category", "Integration")]
[Collection("CatalogDatabase")]
public sealed class CatalogReferencePreparerTests(CatalogDatabaseFixture fixture)
    : IClassFixture<CatalogDatabaseFixture>
{
    private static StorageEntry Entry(string path, bool directory = false) =>
        new(
            new(StorageArea.Catalog, path),
            directory ? 0 : 3,
            DateTimeOffset.UnixEpoch,
            directory ? StorageEntryKind.Directory : StorageEntryKind.File
        );

    private static ValidatedCatalogSnapshot Snapshot(params (string Path, string File)[] items)
    {
        var products = items
            .Select(item => new ScannedProduct(
                Entry(item.Path, true),
                item.Path.Split('/')[0],
                item.Path.Split('/')[1],
                [Entry(item.Path + "/" + item.File)],
                ProductIdentityState.Valid,
                Guid.NewGuid()
            ))
            .ToArray();
        var entries = products
            .SelectMany(product => product.Entries.Prepend(product.Directory))
            .ToArray();
        return CatalogSnapshotValidator.Validate(
            new(entries, products, []),
            "/storage/catalog",
            []
        );
    }

    [Fact]
    public async Task CreatesSharedCategoriesAndSeparateFormatsWithinCategories()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var snapshot = Snapshot(
            ("Тег/45к Один", "card_1.pdf"),
            ("Тег/50к Два", "card_2.pdf"),
            ("Другой/45к Три", "box_1.pdf")
        );
        var result = await CatalogReferencePreparer.PrepareAsync(db, snapshot);
        Assert.Equal(3, result.Count);
        Assert.Same(snapshot.Products[0], result[0].Product);
        Assert.Equal(result[0].PrimaryTagId, result[1].PrimaryTagId);
        Assert.NotEqual(result[0].PrimaryTagId, result[2].PrimaryTagId);
        Assert.Equal(result[0].CategoryId, result[1].CategoryId);
        Assert.NotEqual(result[0].CategoryId, result[2].CategoryId);
        Assert.Equal(3, result.Select(item => item.FormatId).Distinct().Count());
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(2, await db.PrimaryTags.CountAsync());
        Assert.All(await db.PrimaryTags.ToListAsync(), tag => Assert.Equal(30, tag.Capacity));
        Assert.Equal(2, await db.Categories.CountAsync(category => category.IsActive));
        Assert.Equal(3, await db.Formats.CountAsync(format => format.IsActive));
        Assert.Empty(await db.Products.ToListAsync());
        Assert.Empty(await db.SkuReservations.ToListAsync());
    }

    [Fact]
    public async Task RepeatAndReappearancePreserveIdsNamesAndCapacity()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var tag = new PrimaryTagRecord
        {
            Name = "Тег",
            NameKey = "тег",
            Capacity = 55,
        };
        var category = new CategoryRecord
        {
            Key = "card",
            DisplayName = "Наклейки",
            IsActive = false,
        };
        var format = new FormatRecord
        {
            CategoryId = category.Id,
            Key = "45к",
            IsActive = false,
        };
        db.AddRange(tag, category, format);
        await db.SaveChangesAsync();
        var snapshot = Snapshot(("Тег/45к Товар", "card_1.pdf"));
        for (var i = 0; i < 2; i++)
        {
            db.ChangeTracker.Clear();
            var result = Assert.Single(await CatalogReferencePreparer.PrepareAsync(db, snapshot));
            Assert.Equal(tag.Id, result.PrimaryTagId);
            Assert.Equal(category.Id, result.CategoryId);
            Assert.Equal(format.Id, result.FormatId);
            await db.SaveChangesAsync();
        }
        db.ChangeTracker.Clear();
        Assert.Equal(55, (await db.PrimaryTags.SingleAsync()).Capacity);
        Assert.Equal("Наклейки", (await db.Categories.SingleAsync()).DisplayName);
        Assert.True((await db.Categories.SingleAsync()).IsActive);
        Assert.True((await db.Formats.SingleAsync()).IsActive);
        await CatalogReferencePreparer.PrepareAsync(db, Snapshot());
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.False((await db.Categories.SingleAsync()).IsActive);
        Assert.False((await db.Formats.SingleAsync()).IsActive);
        Assert.Single(await db.PrimaryTags.ToListAsync());
        var restored = Assert.Single(await CatalogReferencePreparer.PrepareAsync(db, snapshot));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(category.Id, restored.CategoryId);
        Assert.Equal(format.Id, restored.FormatId);
        Assert.Equal("Наклейки", (await db.Categories.SingleAsync()).DisplayName);
        Assert.True((await db.Formats.SingleAsync()).IsActive);
    }

    [Theory]
    [InlineData("Catalog", false, false)]
    [InlineData("Catalog", true, true)]
    [InlineData("Trash", true, true)]
    [InlineData("Quarantine", false, true)]
    public async Task DeactivationRetainsReferencesOutsideActiveCatalog(
        string area,
        bool trashed,
        bool active
    )
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var tag = new PrimaryTagRecord { Name = "Тег" };
        var category = new CategoryRecord { Key = "card", DisplayName = "Настройка" };
        var format = new FormatRecord { CategoryId = category.Id, Key = "45к" };
        var product = new CatalogProduct
        {
            PrimaryTagId = tag.Id,
            CategoryId = category.Id,
            FormatId = format.Id,
            StorageArea = area,
            TrashedAt = trashed ? DateTimeOffset.UtcNow : null,
        };
        db.AddRange(tag, category, format, product);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await CatalogReferencePreparer.PrepareAsync(db, Snapshot());
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(active, (await db.Categories.SingleAsync()).IsActive);
        Assert.Equal(active, (await db.Formats.SingleAsync()).IsActive);
        Assert.Equal("Настройка", (await db.Categories.SingleAsync()).DisplayName);
        Assert.Equal(product.Id, (await db.Products.SingleAsync()).Id);
    }

    [Fact]
    public async Task PhysicalAliasesStaySeparateAndUnusedTagsAreNotInvented()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var tag = new PrimaryTagRecord
        {
            Name = "Тег",
            NameKey = "тег",
            Capacity = 1,
        };
        db.Add(tag);
        await db.SaveChangesAsync();
        var snapshot = Snapshot(("Тег/45к Один", "card_1.pdf"), ("ТЕГ/45к Два", "card_2.pdf"));
        snapshot = snapshot with
        {
            Source = snapshot.Source with
            {
                Entries = snapshot.Source.Entries.Append(Entry("Пустой", true)).ToArray(),
            },
        };
        var result = await CatalogReferencePreparer.PrepareAsync(db, snapshot);
        Assert.NotEqual(result[0].PrimaryTagId, result[1].PrimaryTagId);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(2, await db.PrimaryTags.CountAsync());
        Assert.Equal(1, (await db.PrimaryTags.SingleAsync(item => item.Name == "Тег")).Capacity);
        Assert.Equal(30, (await db.PrimaryTags.SingleAsync(item => item.Name == "ТЕГ")).Capacity);
    }

    [Theory]
    [InlineData(ProductIdentityState.Invalid)]
    [InlineData(ProductIdentityState.Duplicate)]
    public async Task InvalidAndConflictingProductsStillContributeReferenceData(
        ProductIdentityState state
    )
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var original = Snapshot(("Тег/45к Товар", "card_1.pdf")).Source;
        original = original with
        {
            Products = [original.Products[0] with { IdentityState = state }],
        };
        var snapshot = CatalogSnapshotValidator.Validate(original, "/storage/catalog", []);
        Assert.False(snapshot.Products[0].Validation.IsValid);
        var result = Assert.Single(await CatalogReferencePreparer.PrepareAsync(db, snapshot));
        Assert.NotNull(result.CategoryId);
        Assert.NotNull(result.FormatId);
        Assert.Same(snapshot.Products[0], result.Product);
        await db.SaveChangesAsync();
        Assert.True((await db.Categories.SingleAsync()).IsActive);
    }

    [Theory]
    [InlineData("БезФормата", "card_1.pdf", true, false)]
    [InlineData("45к Товар", "cover.jpg", false, false)]
    [InlineData("45к Товар", "desktop.ini", false, false)]
    [InlineData("45к Товар", "unknown.bin", true, true)]
    public async Task MissingClassificationDoesNotInventCategoryOrFormat(
        string sku,
        string file,
        bool hasCategory,
        bool hasFormat
    )
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var result = Assert.Single(
            await CatalogReferencePreparer.PrepareAsync(db, Snapshot(("Тег/" + sku, file)))
        );
        Assert.Equal(hasCategory, result.CategoryId != null);
        Assert.Equal(hasFormat, result.FormatId != null);
        await db.SaveChangesAsync();
        Assert.Equal(hasCategory ? 1 : 0, await db.Categories.CountAsync());
        Assert.Equal(hasFormat ? 1 : 0, await db.Formats.CountAsync());
    }

    [Fact]
    public async Task PreparationDoesNotSaveAndCallerCanRollBackSavedChanges()
    {
        await using var db = fixture.CreateContext();
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await CatalogReferencePreparer.PrepareAsync(
                db,
                Snapshot(("Тег/45к Товар", "card_1.pdf"))
            );
            Assert.True(db.ChangeTracker.HasChanges());
            Assert.Empty(await db.PrimaryTags.AsNoTracking().ToListAsync());
            Assert.Empty(await db.Categories.AsNoTracking().ToListAsync());
            Assert.Empty(await db.Formats.AsNoTracking().ToListAsync());
            await db.SaveChangesAsync();
            Assert.Single(await db.Categories.AsNoTracking().ToListAsync());
            await transaction.RollbackAsync();
        }
        db.ChangeTracker.Clear();
        Assert.Empty(await db.PrimaryTags.ToListAsync());
        Assert.Empty(await db.Categories.ToListAsync());
        Assert.Empty(await db.Formats.ToListAsync());
    }

    [Fact]
    public async Task RequiresExplicitTransaction()
    {
        await using var db = fixture.CreateContext();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CatalogReferencePreparer.PrepareAsync(db, Snapshot())
        );
        Assert.False(db.ChangeTracker.HasChanges());
    }

    [Fact]
    public async Task CancellationDoesNotReturnReferencesOrSaveAnything()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CatalogReferencePreparer.PrepareAsync(db, Snapshot(), cancellation.Token)
        );
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Empty(await db.Categories.ToListAsync());
    }

    [Fact]
    public async Task AmbiguousExistingPhysicalTagFailsWithoutChoosingAnId()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.PrimaryTags.AddRange(
            new PrimaryTagRecord { Name = "Тег", Capacity = 10 },
            new PrimaryTagRecord { Name = "Тег", Capacity = 20 }
        );
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CatalogReferencePreparer.PrepareAsync(db, Snapshot(("Тег/45к Товар", "card_1.pdf")))
        );
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Empty(await db.Categories.ToListAsync());
    }

    [Fact]
    public async Task UnsavedChangesAreRejectedBeforePreparingAnotherSnapshot()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var snapshot = Snapshot(("Тег/45к Товар", "card_1.pdf"));
        await CatalogReferencePreparer.PrepareAsync(db, snapshot);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CatalogReferencePreparer.PrepareAsync(db, snapshot)
        );
        Assert.Single(db.ChangeTracker.Entries<CategoryRecord>());
        Assert.Single(db.ChangeTracker.Entries<PrimaryTagRecord>());
        Assert.Single(db.ChangeTracker.Entries<FormatRecord>());
        Assert.Empty(await db.Categories.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task RetainedFormatKeepsItsOwnCategoryActiveDespiteInconsistentProductLink()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var tag = new PrimaryTagRecord { Name = "Тег" };
        var category = new CategoryRecord { Key = "card", IsActive = false };
        var format = new FormatRecord
        {
            CategoryId = category.Id,
            Key = "45к",
            IsActive = false,
        };
        db.AddRange(
            tag,
            category,
            format,
            new CatalogProduct
            {
                PrimaryTagId = tag.Id,
                FormatId = format.Id,
                StorageArea = "Trash",
            }
        );
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await CatalogReferencePreparer.PrepareAsync(db, Snapshot());
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.True((await db.Categories.SingleAsync()).IsActive);
        Assert.True((await db.Formats.SingleAsync()).IsActive);
    }

    [Fact]
    public async Task PartialDisappearanceDeactivatesOnlyUnusedFormatAndKeepsCategorySettings()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var initial = await CatalogReferencePreparer.PrepareAsync(
            db,
            Snapshot(("Тег/45к Один", "card_1.pdf"), ("Тег/50к Два", "card_2.pdf"))
        );
        await db.SaveChangesAsync();
        var category = await db.Categories.SingleAsync();
        category.DisplayName = "Название владельца";
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        // Preparation also works if read-only queries are the context default.
        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        var remaining = Assert.Single(
            await CatalogReferencePreparer.PrepareAsync(
                db,
                Snapshot(("Тег/45к Один", "card_1.pdf"))
            )
        );
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(initial[0].CategoryId, remaining.CategoryId);
        Assert.Equal(initial[0].FormatId, remaining.FormatId);
        Assert.True((await db.Categories.SingleAsync()).IsActive);
        Assert.Equal("Название владельца", (await db.Categories.SingleAsync()).DisplayName);
        Assert.True((await db.Formats.SingleAsync(format => format.Key == "45к")).IsActive);
        Assert.False((await db.Formats.SingleAsync(format => format.Key == "50к")).IsActive);
    }
}
