using Microsoft.EntityFrameworkCore;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;
using TypoErp.Infrastructure.Catalog;
using TypoErp.Infrastructure.Storage;

namespace TypoErp.Tests;

[Trait("Category", "Integration")]
[Collection("CatalogDatabase")]
public sealed class CatalogFileVerificationTests(CatalogDatabaseFixture fixture)
    : IClassFixture<CatalogDatabaseFixture>
{
    private const string Digest =
        "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
    private static readonly StorageKey Key = new(StorageArea.Catalog, "Тег/45к Товар/card_1.pdf");
    private static readonly DateTimeOffset CheckedAt = DateTimeOffset.UnixEpoch.AddDays(10);

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => CheckedAt;
    }

    private static async Task<(CatalogProduct Product, ProductFileRecord File)> Seed(
        CatalogDbContext db,
        FakeStorage storage,
        HashTrustState trust = HashTrustState.Unknown
    )
    {
        using var input = new MemoryStream("abc"u8.ToArray());
        await storage.CreateAsync(Key, input, 3);
        var metadata = (await storage.GetMetadataAsync(Key))!;
        var tag = new PrimaryTagRecord { Name = "Тег" };
        var product = new CatalogProduct { PrimaryTagId = tag.Id, RelativePath = "Тег/45к Товар" };
        var file = new ProductFileRecord
        {
            ProductId = product.Id,
            Name = "card_1.pdf",
            Size = 3,
            ModifiedAt = metadata.LastModifiedUtc,
            HashTrust = trust,
            Sha256 = trust == HashTrustState.Unknown ? null : new string('a', 64),
            ContentCheckedAt = trust == HashTrustState.Unknown ? null : DateTimeOffset.UnixEpoch,
        };
        db.AddRange(tag, product, file);
        await db.SaveChangesAsync();
        return (product, file);
    }

    [Theory]
    [InlineData(HashTrustState.Unknown)]
    [InlineData(HashTrustState.Unconfirmed)]
    [InlineData(HashTrustState.Verified)]
    public async Task ReadsAndPreparesHashWithoutSavingOtherFiles(HashTrustState trust)
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var storage = new FakeStorage();
        var (product, file) = await Seed(db, storage, trust);
        var other = new ProductFileRecord
        {
            ProductId = product.Id,
            Name = "cover.jpg",
            Size = 12,
        };
        db.Add(other);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        await CatalogFileVerification.VerifyAsync(db, storage, new Clock(), file.Id);
        var beforeSave = await db.ProductFiles.AsNoTracking().SingleAsync(f => f.Id == file.Id);
        Assert.Equal(file.Sha256, beforeSave.Sha256);
        Assert.Equal(trust, beforeSave.HashTrust);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var saved = await db.ProductFiles.SingleAsync(f => f.Id == file.Id);
        Assert.Equal(Digest, saved.Sha256);
        Assert.Equal(CheckedAt, saved.ContentCheckedAt);
        Assert.Equal(HashTrustState.Verified, saved.HashTrust);
        Assert.Equal(file.Size, saved.Size);
        Assert.Equal(file.ModifiedAt!.Value.UtcTicks / 10, saved.ModifiedAt!.Value.UtcTicks / 10);
        Assert.Null((await db.ProductFiles.SingleAsync(f => f.Id == other.Id)).Sha256);
    }

    [Fact]
    public async Task RepeatedVerificationReadsAgainAndCommitIsVisibleInNewContext()
    {
        var opens = 0;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (point == StorageFaultPoint.OpenRead)
                    opens++;
            }
        );
        await using var db = fixture.CreateContext();
        var tagId = Guid.Empty;
        try
        {
            await using (var tx = await db.Database.BeginTransactionAsync())
            {
                var (product, file) = await Seed(db, storage);
                tagId = product.PrimaryTagId;
                for (var i = 0; i < 2; i++)
                {
                    db.ChangeTracker.Clear();
                    await CatalogFileVerification.VerifyAsync(db, storage, new Clock(), file.Id);
                    await db.SaveChangesAsync();
                }
                Assert.Equal(2, opens);
                await tx.CommitAsync();
                await using var reader = fixture.CreateContext();
                var saved = await reader.ProductFiles.SingleAsync(f => f.Id == file.Id);
                Assert.Equal(Digest, saved.Sha256);
                Assert.Equal(CheckedAt, saved.ContentCheckedAt);
                Assert.Equal(HashTrustState.Verified, saved.HashTrust);
            }
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.Products.Where(p => p.PrimaryTagId == tagId).ExecuteDeleteAsync();
            await cleanup.PrimaryTags.Where(t => t.Id == tagId).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task SavedHashRollsBackWithTransaction()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var storage = new FakeStorage();
        var (_, file) = await Seed(db, storage);
        await tx.CreateSavepointAsync("before_hash");
        await CatalogFileVerification.VerifyAsync(db, storage, new Clock(), file.Id);
        await db.SaveChangesAsync();
        await tx.RollbackToSavepointAsync("before_hash");
        db.ChangeTracker.Clear();
        var saved = await db.ProductFiles.SingleAsync(f => f.Id == file.Id);
        Assert.Null(saved.Sha256);
        Assert.Null(saved.ContentCheckedAt);
        Assert.Equal(HashTrustState.Unknown, saved.HashTrust);
    }

    [Theory]
    [InlineData("size")]
    [InlineData("time")]
    [InlineData("missing")]
    [InlineData("metadata")]
    [InlineData("open")]
    [InlineData("read")]
    [InlineData("cancelRead")]
    public async Task FailureDoesNotChangeHistoricalHash(string reason)
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        using var cancellation = new CancellationTokenSource();
        var armed = false;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (!armed)
                    return;
                if (
                    (reason == "metadata" && point == StorageFaultPoint.Metadata)
                    || (reason == "open" && point == StorageFaultPoint.OpenRead)
                    || (reason == "read" && point == StorageFaultPoint.ReadChunk)
                )
                    throw new IOException("Тестовый сбой.");
                if (reason == "cancelRead" && point == StorageFaultPoint.ReadChunk)
                    cancellation.Cancel();
            }
        );
        var (_, file) = await Seed(db, storage, HashTrustState.Unconfirmed);
        if (reason == "size")
            file.Size++;
        if (reason == "time")
            file.ModifiedAt = file.ModifiedAt!.Value.AddSeconds(1);
        if (reason == "missing")
            await storage.DeleteAsync(Key);
        await db.SaveChangesAsync();
        armed = true;
        var error = await Record.ExceptionAsync(() =>
            CatalogFileVerification.VerifyAsync(
                db,
                storage,
                new Clock(),
                file.Id,
                cancellation.Token
            )
        );
        if (reason == "cancelRead")
            Assert.IsAssignableFrom<OperationCanceledException>(error);
        else
            Assert.IsAssignableFrom<IOException>(error);
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Equal(new string('a', 64), file.Sha256);
        Assert.Equal(DateTimeOffset.UnixEpoch, file.ContentCheckedAt);
        Assert.Equal(HashTrustState.Unconfirmed, file.HashTrust);
    }

    [Theory]
    [InlineData("trash")]
    [InlineData("trashed")]
    [InlineData("version")]
    [InlineData("noTime")]
    [InlineData("namePath")]
    [InlineData("emptyName")]
    [InlineData("duplicateFile")]
    [InlineData("duplicateProduct")]
    [InlineData("candidateId")]
    [InlineData("candidatePath")]
    [InlineData("missingFile")]
    public async Task RejectsInvalidBindingBeforeStorageIO(string reason)
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var armed = false;
        var storage = new FakeStorage(
            fault: (_, _) =>
            {
                Assert.False(armed, "Неверная привязка не должна обращаться к IStorage.");
            }
        );
        var (product, file) = await Seed(db, storage);
        switch (reason)
        {
            case "trash":
                product.StorageArea = "Trash";
                break;
            case "trashed":
                product.TrashedAt = CheckedAt;
                break;
            case "version":
                file.Version = "unsupported";
                break;
            case "noTime":
                file.ModifiedAt = null;
                break;
            case "namePath":
                file.Name = "nested/card_1.pdf";
                break;
            case "emptyName":
                file.Name = "";
                break;
            case "duplicateFile":
                db.Add(new ProductFileRecord { ProductId = product.Id, Name = file.Name });
                break;
            case "duplicateProduct":
                db.Add(
                    new CatalogProduct
                    {
                        PrimaryTagId = product.PrimaryTagId,
                        RelativePath = product.RelativePath,
                    }
                );
                break;
            case "candidateId":
                db.Add(new ProductCandidate { ClaimedProductId = product.Id });
                break;
            case "candidatePath":
                db.Add(new ProductCandidate { RelativePath = product.RelativePath });
                break;
        }
        await db.SaveChangesAsync();
        armed = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CatalogFileVerification.VerifyAsync(
                db,
                storage,
                new Clock(),
                reason == "missingFile" ? Guid.NewGuid() : file.Id
            )
        );
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Null(file.Sha256);
    }

    [Theory]
    [InlineData("noTransaction")]
    [InlineData("unsaved")]
    [InlineData("cancelled")]
    public async Task RequiresCleanTransactionAndHonorsCancellation(string reason)
    {
        await using var db = fixture.CreateContext();
        await using var tx =
            reason == "noTransaction" ? null : await db.Database.BeginTransactionAsync();
        if (reason == "unsaved")
            db.Add(new PrimaryTagRecord { Name = "Новый" });
        using var cancellation = new CancellationTokenSource();
        if (reason == "cancelled")
            cancellation.Cancel();
        var error = await Record.ExceptionAsync(() =>
            CatalogFileVerification.VerifyAsync(
                db,
                new FakeStorage(),
                new Clock(),
                Guid.NewGuid(),
                cancellation.Token
            )
        );
        if (reason == "cancelled")
            Assert.IsAssignableFrom<OperationCanceledException>(error);
        else
            Assert.IsType<InvalidOperationException>(error);
    }
}
