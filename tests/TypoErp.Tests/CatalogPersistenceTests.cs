using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using TypoErp.Infrastructure.Catalog;

namespace TypoErp.Tests;

[CollectionDefinition("CatalogDatabase")]
public sealed class CatalogDatabaseCollection;

public sealed class CatalogDatabaseFixture : IAsyncLifetime
{
    public CatalogDbContext CreateContext()
    {
        var settings = TestDatabase.Validate(
            Environment.GetEnvironmentVariable("ConnectionStrings__TestDatabase")
        );
        return new(
            new DbContextOptionsBuilder<CatalogDbContext>()
                .UseNpgsql(settings.ConnectionString)
                .Options
        );
    }

    public async Task InitializeAsync()
    {
        await using var db = CreateContext();
        await db.Database.OpenConnectionAsync();
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT current_database() || '/' || current_user";
        Assert.Equal("typoerp_test/typoerp_test", await command.ExecuteScalarAsync());
        await db.Database.MigrateAsync();
        Assert.False(db.Database.HasPendingModelChanges());
        // Only the validated isolated test DB is migrated backwards.
        await db.GetService<IMigrator>().MigrateAsync("0");
        command.CommandText = "SELECT to_regclass('catalog.\"Products\"') IS NULL";
        Assert.Equal(true, await command.ExecuteScalarAsync());
        await db.Database.MigrateAsync();
        Assert.Equal(2, (await db.Database.GetAppliedMigrationsAsync()).Count());
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
    }

    public Task DisposeAsync() => Task.CompletedTask;
}

[Trait("Category", "Integration")]
[Collection("CatalogDatabase")]
public sealed class CatalogPersistenceTests(CatalogDatabaseFixture fixture)
    : IClassFixture<CatalogDatabaseFixture>
{
    private static CatalogProduct Product(Guid primaryTagId, string sku = "45к товар") =>
        new()
        {
            PrimaryTagId = primaryTagId,
            Sku = sku,
            SkuKey = sku,
            RelativePath = "тег/" + sku,
        };

    [Fact]
    public async Task InvalidDuplicatesAndIdentityCandidatesRemainAvailable()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var tag = new PrimaryTagRecord { Name = "Исходное имя", NameKey = "исходное имя" };
        var first = Product(tag.Id);
        var duplicate = Product(tag.Id);
        var malformed = Product(tag.Id, "артикул без нормализованного ключа");
        malformed.SkuKey = null;
        malformed.DiagnosticsJson = "[{\"code\":\"InvalidSku\",\"message\":\"Ошибка артикула\"}]";
        db.AddRange(tag, first, duplicate, malformed);
        db.Candidates.AddRange(
            new ProductCandidate
            {
                ClaimedProductId = first.Id,
                RelativePath = "другой/товар",
                DiagnosticsJson = "[\"Конфликт идентичности\"]",
            },
            new ProductCandidate { ClaimedProductId = first.Id, RelativePath = "третий/товар" }
        );
        db.SkuReservations.Add(new() { SkuKey = first.SkuKey!, ProductId = first.Id });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(
            2,
            await db.Products.CountAsync(x => x.SkuKey == first.SkuKey && x.PrimaryTagId == tag.Id)
        );
        Assert.Equal(2, await db.Candidates.CountAsync(x => x.ClaimedProductId == first.Id));
        Assert.Contains(
            "Ошибка артикула",
            (await db.Products.SingleAsync(x => x.Id == malformed.Id)).DiagnosticsJson
        );
        Assert.Equal(
            first.Id,
            (await db.SkuReservations.SingleAsync(x => x.SkuKey == first.SkuKey)).ProductId
        );
    }

    [Fact]
    public async Task TrashRenameAndReactivationPreserveIdentityAndIndependentMetadata()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var primary = new PrimaryTagRecord { Name = "тег", NameKey = "тег" };
        var category = new CategoryRecord { Key = "card", DisplayName = "наклейки" };
        var format = new FormatRecord { CategoryId = category.Id, Key = "45к" };
        var product = Product(primary.Id);
        product.CategoryId = category.Id;
        product.FormatId = format.Id;
        var tag = new AdditionalTagRecord { Name = "ручной тег" };
        var file = new ProductFileRecord
        {
            ProductId = product.Id,
            Name = "CARD.pdf",
            NameKey = "card.pdf",
            Size = 123,
            Sha256 = new string('a', 64),
            ContentCheckedAt = DateTimeOffset.UtcNow,
            HashTrust = HashTrustState.Verified,
            ModifiedAt = DateTimeOffset.UtcNow,
            Version = "версия",
        };
        db.AddRange(primary, category, format, product, tag, file);
        db.ProductTags.Add(new() { ProductId = product.Id, TagId = tag.Id });
        db.SkuReservations.Add(new() { ProductId = product.Id, SkuKey = product.SkuKey! });
        await db.SaveChangesAsync();
        product.TrashedAt = DateTimeOffset.UtcNow;
        product.StorageArea = "Control";
        product.RelativePath = "trash/" + product.Id;
        category.IsActive = format.IsActive = false;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var restored = await db.Products.SingleAsync(x => x.Id == product.Id);
        Assert.NotNull(restored.TrashedAt);
        Assert.True(
            await db.ProductTags.AnyAsync(x => x.ProductId == product.Id && x.TagId == tag.Id)
        );
        Assert.True(await db.SkuReservations.AnyAsync(x => x.ProductId == product.Id));
        var savedFile = await db.ProductFiles.SingleAsync(x => x.Id == file.Id);
        Assert.Equal(file.Sha256, savedFile.Sha256);
        Assert.Equal(file.Name, savedFile.Name);
        Assert.Equal(file.NameKey, savedFile.NameKey);
        Assert.Equal(file.Size, savedFile.Size);
        Assert.Equal(file.Version, savedFile.Version);
        Assert.Equal(HashTrustState.Verified, savedFile.HashTrust);
        Assert.NotNull(savedFile.ModifiedAt);
        Assert.NotNull(savedFile.ContentCheckedAt);
        var savedCategory = await db.Categories.SingleAsync(x => x.Key == "card");
        var savedFormat = await db.Formats.SingleAsync(x =>
            x.CategoryId == category.Id && x.Key == "45к"
        );
        Assert.False(savedCategory.IsActive);
        Assert.False(savedFormat.IsActive);
        savedCategory.IsActive = savedFormat.IsActive = true;
        restored.TrashedAt = null;
        restored.Sku = "45к новое имя";
        restored.SkuKey = restored.Sku;
        restored.RelativePath = "тег/" + restored.Sku;
        var reservation = await db.SkuReservations.SingleAsync(x => x.ProductId == product.Id);
        db.Remove(reservation);
        await db.SaveChangesAsync();
        db.SkuReservations.Add(new() { ProductId = product.Id, SkuKey = restored.SkuKey });
        await db.SaveChangesAsync();
        Assert.Equal(category.Id, savedCategory.Id);
        Assert.Equal("наклейки", savedCategory.DisplayName);
        Assert.Equal(format.Id, savedFormat.Id);
        Assert.Equal(product.Id, restored.Id);
    }

    [Fact]
    public async Task SameFormatKeyCanExistInDifferentCategories()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var a = new CategoryRecord { Key = "a" };
        var b = new CategoryRecord { Key = "b" };
        db.AddRange(
            a,
            b,
            new FormatRecord { CategoryId = a.Id, Key = "45к" },
            new FormatRecord { CategoryId = b.Id, Key = "45к" }
        );
        await db.SaveChangesAsync();
        Assert.Equal(2, await db.Formats.CountAsync(x => x.Key == "45к"));
    }

    [Fact]
    public async Task InvalidSkuKeepsCategoryWithoutInventingAFormat()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var primary = new PrimaryTagRecord { Name = "тег" };
        var category = new CategoryRecord { Key = "card" };
        var product = Product(primary.Id, "безформата");
        product.CategoryId = category.Id;
        db.AddRange(primary, category, product);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var saved = await db.Products.SingleAsync(x => x.Id == product.Id);
        Assert.Equal(category.Id, saved.CategoryId);
        Assert.Null(saved.FormatId);
        Assert.False(saved.IsValid);
    }

    [Fact]
    public async Task FileCollisionsAreRetainedAndFinalDeletionCascadesOnlyOwnedMetadata()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var primary = new PrimaryTagRecord { Name = "тег" };
        var product = Product(primary.Id);
        var tag = new AdditionalTagRecord { Name = "сохраняемый тег" };
        db.AddRange(primary, product, tag);
        db.ProductFiles.AddRange(
            new ProductFileRecord
            {
                ProductId = product.Id,
                Name = "CARD.pdf",
                NameKey = "card.pdf",
            },
            new ProductFileRecord
            {
                ProductId = product.Id,
                Name = "card.pdf",
                NameKey = "card.pdf",
            }
        );
        db.ProductTags.Add(new() { ProductId = product.Id, TagId = tag.Id });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(2, await db.ProductFiles.CountAsync(x => x.ProductId == product.Id));
        db.Remove(product); // No reservation; this is the final-delete persistence boundary.
        await db.SaveChangesAsync();
        Assert.False(await db.ProductFiles.AnyAsync(x => x.ProductId == product.Id));
        Assert.False(await db.ProductTags.AnyAsync(x => x.ProductId == product.Id));
        Assert.True(await db.AdditionalTags.AnyAsync(x => x.Id == tag.Id));
        Assert.True(await db.PrimaryTags.AnyAsync(x => x.Id == primary.Id));
    }

    [Theory]
    [InlineData("category", PostgresErrorCodes.UniqueViolation)]
    [InlineData("format", PostgresErrorCodes.UniqueViolation)]
    [InlineData("reservation-owner", PostgresErrorCodes.UniqueViolation)]
    [InlineData("reservation-fk", PostgresErrorCodes.ForeignKeyViolation)]
    [InlineData("product-tag", PostgresErrorCodes.UniqueViolation)]
    [InlineData("capacity", PostgresErrorCodes.CheckViolation)]
    [InlineData("size", PostgresErrorCodes.CheckViolation)]
    [InlineData("hash", PostgresErrorCodes.CheckViolation)]
    [InlineData("trust", PostgresErrorCodes.CheckViolation)]
    [InlineData("delete-product", PostgresErrorCodes.RestrictViolation)]
    [InlineData("delete-format", PostgresErrorCodes.RestrictViolation)]
    [InlineData("delete-category", PostgresErrorCodes.RestrictViolation)]
    [InlineData("delete-primary", PostgresErrorCodes.RestrictViolation)]
    public async Task DatabaseRejectsBrokenRelationshipsAndMetadata(
        string scenario,
        string sqlState
    )
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var primary = new PrimaryTagRecord { Name = "тег" };
        var category = new CategoryRecord { Key = "card" };
        var format = new FormatRecord { CategoryId = category.Id, Key = "45к" };
        var product = Product(primary.Id);
        product.CategoryId = category.Id;
        product.FormatId = format.Id;
        var tag = new AdditionalTagRecord { Name = "тег" };
        db.AddRange(primary, category, format, product, tag);
        db.SkuReservations.Add(new() { ProductId = product.Id, SkuKey = product.SkuKey! });
        db.ProductTags.Add(new() { ProductId = product.Id, TagId = tag.Id });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        switch (scenario)
        {
            case "category":
                db.Add(new CategoryRecord { Key = category.Key, IsActive = false });
                break;
            case "format":
                db.Add(
                    new FormatRecord
                    {
                        CategoryId = category.Id,
                        Key = format.Key,
                        IsActive = false,
                    }
                );
                break;
            case "reservation-owner":
                db.Add(new SkuReservation { ProductId = product.Id, SkuKey = "другой артикул" });
                break;
            case "reservation-fk":
                db.Add(
                    new SkuReservation { ProductId = Guid.NewGuid(), SkuKey = "другой артикул" }
                );
                break;
            case "product-tag":
                db.Add(new ProductTagRecord { ProductId = product.Id, TagId = tag.Id });
                break;
            case "capacity":
                primary.Capacity = 0;
                db.Update(primary);
                break;
            case "size":
                db.Add(new ProductFileRecord { ProductId = product.Id, Size = -1 });
                break;
            case "hash":
                db.Add(new ProductFileRecord { ProductId = product.Id, Sha256 = "не хэш" });
                break;
            case "trust":
                db.Add(
                    new ProductFileRecord
                    {
                        ProductId = product.Id,
                        HashTrust = HashTrustState.Verified,
                    }
                );
                break;
            case "delete-product":
                db.Remove(product);
                break;
            case "delete-format":
                db.Remove(format);
                break;
            case "delete-category":
                db.Remove(category);
                break;
            case "delete-primary":
                db.Remove(primary);
                break;
        }
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(sqlState, Assert.IsType<PostgresException>(error.InnerException).SqlState);
    }

    [Fact]
    public async Task ConcurrentReservationHasExactlyOneOwnerIncludingTrash()
    {
        var primary = new PrimaryTagRecord { Name = "гонка" };
        var sku = "45к " + Guid.NewGuid();
        var a = Product(primary.Id, sku);
        var b = Product(primary.Id, sku);
        a.TrashedAt = b.TrashedAt = DateTimeOffset.UtcNow;
        await using var setup = fixture.CreateContext();
        setup.AddRange(primary, a, b);
        await setup.SaveChangesAsync();
        try
        {
            async Task<bool> Reserve(Guid id)
            {
                await using var db = fixture.CreateContext();
                db.SkuReservations.Add(new() { ProductId = id, SkuKey = sku });
                try
                {
                    await db.SaveChangesAsync();
                    return true;
                }
                catch (DbUpdateException e)
                    when (e.InnerException
                            is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }
                    )
                {
                    return false;
                }
            }
            var results = await Task.WhenAll(Reserve(a.Id), Reserve(b.Id));
            Assert.Single(results, x => x);
            Assert.Single(results, x => !x);
            await using var read = fixture.CreateContext();
            var winner = await read.SkuReservations.SingleAsync(x => x.SkuKey == sku);
            Assert.Contains(winner.ProductId, new[] { a.Id, b.Id });
        }
        finally
        {
            await setup.SkuReservations.Where(x => x.SkuKey == sku).ExecuteDeleteAsync();
            await setup.Products.Where(x => x.PrimaryTagId == primary.Id).ExecuteDeleteAsync();
            await setup.PrimaryTags.Where(x => x.Id == primary.Id).ExecuteDeleteAsync();
        }
    }
}
