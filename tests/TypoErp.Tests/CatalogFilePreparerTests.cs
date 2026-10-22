using Microsoft.EntityFrameworkCore;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;
using TypoErp.Domain.Catalog.Products;
using TypoErp.Infrastructure.Catalog;

namespace TypoErp.Tests;

[Trait("Category", "Integration")]
[Collection("CatalogDatabase")]
public sealed class CatalogFilePreparerTests(CatalogDatabaseFixture fixture)
    : IClassFixture<CatalogDatabaseFixture>
{
    private static readonly DateTimeOffset Time = DateTimeOffset.UnixEpoch;

    private static CatalogProductFileSource Source(CatalogProduct product, params string[] names)
    {
        var directory = new StorageEntry(
            new(StorageArea.Catalog, product.RelativePath),
            0,
            Time,
            StorageEntryKind.Directory
        );
        var scanned = new ScannedProduct(
            directory,
            "Тег",
            "45к Товар",
            names
                .Select(name => new StorageEntry(
                    new(StorageArea.Catalog, product.RelativePath + "/" + name),
                    3,
                    Time
                ))
                .ToArray(),
            ProductIdentityState.Valid,
            product.Id
        );
        return new(
            product,
            CatalogSnapshotValidator
                .Validate(new([], [scanned], []), "/storage/catalog", [])
                .Products[0]
        );
    }

    private static async Task<CatalogProduct> AddProduct(CatalogDbContext db)
    {
        var tag = new PrimaryTagRecord { Name = "Тег" };
        var product = new CatalogProduct { PrimaryTagId = tag.Id, RelativePath = "Тег/45к Товар" };
        db.AddRange(tag, product);
        await db.SaveChangesAsync();
        return product;
    }

    private static ProductFileRecord Verified(CatalogProduct product, string name = "card_1.pdf") =>
        new()
        {
            ProductId = product.Id,
            Name = name,
            Size = 3,
            ModifiedAt = Time,
            Sha256 = new string('a', 64),
            ContentCheckedAt = Time,
            HashTrust = HashTrustState.Verified,
        };

    [Fact]
    public async Task ProjectsAllPhysicalFilesWithClassificationAndExactAliases()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var product = await AddProduct(db);
        var source = Source(
            product,
            "card_1.pdf",
            "CARD_1.PDF",
            "cover.jpg",
            "video.mp4",
            ".typoerp.json",
            "desktop.ini",
            "cover.exe"
        );
        var nested = new StorageEntry(
            new(StorageArea.Catalog, product.RelativePath + "/Вложенный"),
            0,
            Time,
            StorageEntryKind.Directory
        );
        source = source with
        {
            Snapshot = source.Snapshot with
            {
                Source = source.Snapshot.Source with
                {
                    Entries = source.Snapshot.Source.Entries.Append(nested).ToArray(),
                },
            },
        };
        await CatalogFilePreparer.PrepareAsync(db, [source]);
        Assert.Empty(await db.ProductFiles.AsNoTracking().ToListAsync());
        await db.SaveChangesAsync();
        var files = await db.ProductFiles.AsNoTracking().ToListAsync();
        Assert.Equal(7, files.Count);
        Assert.Equal(2, files.Count(file => file.NameKey == "card_1.pdf"));
        Assert.Equal(
            ProductFileKind.Identity,
            files.Single(file => file.Name == ".typoerp.json").Kind
        );
        Assert.Equal(
            ProductFileKind.Ignored,
            files.Single(file => file.Name == "desktop.ini").Kind
        );
        Assert.Equal(ProductFileKind.Invalid, files.Single(file => file.Name == "cover.exe").Kind);
        Assert.Equal(ProductFileKind.Cover, files.Single(file => file.Name == "cover.jpg").Kind);
        Assert.Equal(
            ProductFileKind.VideoCover,
            files.Single(file => file.Name == "video.mp4").Kind
        );
        Assert.All(
            files,
            file =>
            {
                Assert.Null(file.Sha256);
                Assert.Null(file.ContentCheckedAt);
                Assert.Equal(HashTrustState.Unknown, file.HashTrust);
                Assert.Equal(Time, file.ModifiedAt);
                Assert.Equal(3, file.Size);
            }
        );
    }

    [Theory]
    [InlineData("size")]
    [InlineData("time")]
    [InlineData("version")]
    [InlineData("unchanged")]
    public async Task MetadataChangesInvalidateTrustAndKeepHistoricalHash(string change)
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var product = await AddProduct(db);
        var file = Verified(product);
        if (change == "size")
            file.Size++;
        if (change == "time")
            file.ModifiedAt = Time.AddSeconds(1);
        if (change == "version")
            file.Version = "old-version";
        db.Add(file);
        await db.SaveChangesAsync();
        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        await CatalogFilePreparer.PrepareAsync(db, [Source(product, file.Name)]);
        await db.SaveChangesAsync();
        var result = await db.ProductFiles.AsNoTracking().SingleAsync();
        Assert.Equal(file.Id, result.Id);
        Assert.Equal(new string('a', 64), result.Sha256);
        Assert.Equal(Time, result.ContentCheckedAt);
        Assert.Equal(
            change == "unchanged" ? HashTrustState.Verified : HashTrustState.Unconfirmed,
            result.HashTrust
        );
        Assert.Null(result.Version);
    }

    [Fact]
    public async Task RepeatMoveAndClassificationChangePreserveFileIdAndHash()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var product = await AddProduct(db);
        var file = Verified(product);
        db.Add(file);
        await db.SaveChangesAsync();
        product.RelativePath = "Другой/50к Переименованный";
        for (var i = 0; i < 2; i++)
        {
            await CatalogFilePreparer.PrepareAsync(db, [Source(product, file.Name)]);
            await db.SaveChangesAsync();
        }
        var result = await db.ProductFiles.AsNoTracking().SingleAsync();
        Assert.Equal(file.Id, result.Id);
        Assert.Equal(ProductFileKind.Assembly, result.Kind);
        Assert.Equal(HashTrustState.Verified, result.HashTrust);
    }

    [Fact]
    public async Task EmptyProductRemovesOnlyItsFilesAndRollbackRestoresThem()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var product = await AddProduct(db);
        var other = await AddProduct(db);
        other.StorageArea = "Trash";
        var removed = Verified(product);
        var retained = Verified(other);
        db.AddRange(removed, retained);
        await db.SaveChangesAsync();
        await tx.CreateSavepointAsync("before_files");
        await CatalogFilePreparer.PrepareAsync(db, [Source(product)]);
        await db.SaveChangesAsync();
        Assert.Equal(retained.Id, (await db.ProductFiles.AsNoTracking().SingleAsync()).Id);
        await tx.RollbackToSavepointAsync("before_files");
        db.ChangeTracker.Clear();
        Assert.Equal(2, await db.ProductFiles.CountAsync());
    }

    [Fact]
    public async Task RenamedFileDoesNotInheritHashThroughNormalizedAlias()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var product = await AddProduct(db);
        var old = Verified(product);
        db.Add(old);
        await db.SaveChangesAsync();
        await CatalogFilePreparer.PrepareAsync(db, [Source(product, "CARD_1.PDF")]);
        await db.SaveChangesAsync();
        var result = await db.ProductFiles.AsNoTracking().SingleAsync();
        Assert.NotEqual(old.Id, result.Id);
        Assert.Null(result.Sha256);
        Assert.Equal(HashTrustState.Unknown, result.HashTrust);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("invalid")]
    [InlineData("missing")]
    [InlineData("wrongId")]
    [InlineData("trash")]
    [InlineData("trashed")]
    [InlineData("wrongPath")]
    [InlineData("repeat")]
    [InlineData("detached")]
    public async Task RejectsAmbiguousBindingsBeforeChangingFiles(string reason)
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var product = await AddProduct(db);
        var file = Verified(product);
        db.Add(file);
        await db.SaveChangesAsync();
        var source = Source(product, file.Name);
        var scanned = source.Snapshot.Source;
        scanned = reason switch
        {
            "duplicate" => scanned with { IdentityState = ProductIdentityState.Duplicate },
            "invalid" => scanned with { IdentityState = ProductIdentityState.Invalid },
            "missing" => scanned with { IdentityState = ProductIdentityState.Missing },
            "wrongId" => scanned with { ClaimedProductId = Guid.NewGuid() },
            _ => scanned,
        };
        source = source with { Snapshot = source.Snapshot with { Source = scanned } };
        if (reason == "trash")
            product.StorageArea = "Trash";
        if (reason == "trashed")
            product.TrashedAt = Time;
        if (reason == "wrongPath")
            product.RelativePath = "Другой/45к Товар";
        if (reason == "detached")
            db.Entry(product).State = EntityState.Detached;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CatalogFilePreparer.PrepareAsync(db, reason == "repeat" ? [source, source] : [source])
        );
        Assert.Equal(
            reason == "detached" ? EntityState.Detached : EntityState.Unchanged,
            db.Entry(file).State
        );
        Assert.Equal(HashTrustState.Verified, file.HashTrust);
    }

    [Fact]
    public async Task RequiresTransactionAndHonorsCancellation()
    {
        await using var db = fixture.CreateContext();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CatalogFilePreparer.PrepareAsync(db, [])
        );
        await using var tx = await db.Database.BeginTransactionAsync();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CatalogFilePreparer.PrepareAsync(db, [], cancellation.Token)
        );
        Assert.False(db.ChangeTracker.HasChanges());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectsDuplicateStoredNamesAndUnsavedFiles(bool unsaved)
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var product = await AddProduct(db);
        db.AddRange(Verified(product), Verified(product));
        if (!unsaved)
            await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CatalogFilePreparer.PrepareAsync(db, [Source(product, "card_1.pdf")])
        );
    }

    [Fact]
    public async Task SupportsNewTrackedProductsAndBatchWithPartialFileDisappearance()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var old = await AddProduct(db);
        var kept = Verified(old);
        db.AddRange(kept, Verified(old, "card_removed.pdf"));
        await db.SaveChangesAsync();
        var added = new CatalogProduct
        {
            PrimaryTagId = old.PrimaryTagId,
            RelativePath = "Тег/50к Новый",
        };
        db.Products.Add(added);
        await CatalogFilePreparer.PrepareAsync(
            db,
            [Source(old, kept.Name, "cover.jpg"), Source(added, "box.pdf")]
        );
        await db.SaveChangesAsync();
        var files = await db.ProductFiles.AsNoTracking().ToListAsync();
        Assert.Equal(3, files.Count);
        Assert.Equal(
            kept.Id,
            files.Single(file => file.ProductId == old.Id && file.Name == kept.Name).Id
        );
        Assert.Equal("box.pdf", files.Single(file => file.ProductId == added.Id).Name);
        Assert.DoesNotContain(files, file => file.Name == "card_removed.pdf");
    }

    [Theory]
    [InlineData(HashTrustState.Unknown)]
    [InlineData(HashTrustState.Unconfirmed)]
    public async Task UnchangedMetadataDoesNotPromoteTrust(HashTrustState trust)
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var product = await AddProduct(db);
        var file = Verified(product);
        file.HashTrust = trust;
        if (trust == HashTrustState.Unknown)
        {
            file.Sha256 = null;
            file.ContentCheckedAt = null;
        }
        db.Add(file);
        await db.SaveChangesAsync();
        await CatalogFilePreparer.PrepareAsync(db, [Source(product, file.Name)]);
        await db.SaveChangesAsync();
        Assert.Equal(trust, (await db.ProductFiles.AsNoTracking().SingleAsync()).HashTrust);
    }
}
