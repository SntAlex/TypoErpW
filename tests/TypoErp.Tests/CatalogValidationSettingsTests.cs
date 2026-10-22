using System.Text;
using Microsoft.EntityFrameworkCore;
using TypoErp.Application.Storage;
using TypoErp.Domain.Catalog.Names;
using TypoErp.Domain.Catalog.Products;
using TypoErp.Infrastructure.Catalog;
using TypoErp.Infrastructure.Storage;

namespace TypoErp.Tests;

[Trait("Category", "Integration")]
[Collection("CatalogDatabase")]
public sealed class CatalogValidationSettingsTests(CatalogDatabaseFixture fixture)
    : IClassFixture<CatalogDatabaseFixture>,
        IAsyncLifetime
{
    public Task InitializeAsync() => Clear();

    public Task DisposeAsync() => Clear();

    private async Task Clear()
    {
        await using var db = fixture.CreateContext();
        await db.Database.ExecuteSqlRawAsync(
            "TRUNCATE catalog.\"SynchronizationRuns\", catalog.\"NameChanges\", catalog.\"EmptyTagDeletions\", catalog.\"IdentityCreations\", catalog.\"ValidationSettings\", catalog.\"Products\", catalog.\"Candidates\", catalog.\"PrimaryTags\", catalog.\"Categories\", catalog.\"Formats\" CASCADE"
        );
    }

    private async Task Save(
        ProductValidationOptions options,
        bool commit = true,
        bool? normalize = null
    )
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await CatalogValidationSettings.SaveAsync(db, options, autoNormalizeNames: normalize);
        if (commit)
            await transaction.CommitAsync();
    }

    [Fact]
    public async Task MissingSettingsUseIndependentDefaultsWithoutCreatingRow()
    {
        await using var db = fixture.CreateContext();
        var first = await CatalogValidationSettings.ReadAsync(db);
        Assert.Equal(new NameLimits(), first.NameLimits);
        Assert.Contains("jpg", first.ImageExtensions);
        Assert.Contains("mp4", first.VideoExtensions);
        Assert.Contains("Thumbs.db", first.IgnoredFileNames);
        Assert.True(first.IgnoreAppleDouble);
        Assert.Empty(await db.ValidationSettings.ToListAsync());
        var second = await CatalogValidationSettings.ReadAsync(db);
        Assert.NotSame(first, second);
        Assert.NotSame(first.ImageExtensions, second.ImageExtensions);
    }

    [Fact]
    public async Task CommitPersistsAllValuesAcrossContextsAndRollbackPreservesThem()
    {
        var options = new ProductValidationOptions
        {
            NameLimits = new()
            {
                MaxComponentCharacters = 99,
                MaxComponentUtf8Bytes = 120,
                MaxPathCharacters = 400,
                MaxPathUtf8Bytes = 800,
            },
            ImageExtensions = ["PNG", "webp"],
            VideoExtensions = [],
            IgnoredFileNames = ["Временный файл.tmp"],
            IgnoreAppleDouble = false,
        };
        await Save(options);
        await Save(new(), commit: false);
        await using var db = fixture.CreateContext();
        var actual = await CatalogValidationSettings.ReadAsync(db);
        Assert.Equal(options.NameLimits, actual.NameLimits);
        Assert.Equal(options.ImageExtensions, actual.ImageExtensions);
        Assert.Equal(options.VideoExtensions, actual.VideoExtensions);
        Assert.Equal(options.IgnoredFileNames, actual.IgnoredFileNames);
        Assert.False(actual.IgnoreAppleDouble);
        await Save(new());
        Assert.True((await CatalogValidationSettings.ReadAsync(db)).IgnoreAppleDouble);
        Assert.Single(await db.ValidationSettings.ToListAsync());
    }

    [Fact]
    public async Task SaveRequiresTransaction()
    {
        await using var db = fixture.CreateContext();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CatalogValidationSettings.SaveAsync(db, new())
        );
        Assert.Empty(await db.ValidationSettings.ToListAsync());
    }

    [Fact]
    public async Task InitialSaveRollbackLeavesDefaults()
    {
        await Save(new() { ImageExtensions = [] }, commit: false);
        await using var db = fixture.CreateContext();
        Assert.Contains("jpg", (await CatalogValidationSettings.ReadAsync(db)).ImageExtensions);
        Assert.Empty(await db.ValidationSettings.ToListAsync());
    }

    [Theory]
    [InlineData("null", typeof(InvalidOperationException))]
    [InlineData("{\"NameLimits\":null}", typeof(ArgumentException))]
    [InlineData("{\"NameLimits\":{\"MaxPathCharacters\":0}}", typeof(ArgumentOutOfRangeException))]
    [InlineData("{\"ImageExtensions\":null}", typeof(ArgumentException))]
    [InlineData("{\"IgnoredFileNames\":[null]}", typeof(ArgumentException))]
    public async Task DamagedSettingsFailInsteadOfReturningDefaults(
        string json,
        Type expectedException
    )
    {
        await using var db = fixture.CreateContext();
        db.ValidationSettings.Add(new() { ValidationJson = json });
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync(expectedException, () => CatalogValidationSettings.ReadAsync(db));
    }

    [Fact]
    public async Task InvalidSavePreservesCommittedSettings()
    {
        await Save(new() { IgnoreAppleDouble = false });
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            CatalogValidationSettings.SaveAsync(
                db,
                new() { NameLimits = new() { MaxComponentUtf8Bytes = 0 } }
            )
        );
        Assert.False((await CatalogValidationSettings.ReadAsync(db)).IgnoreAppleDouble);
    }

    [Fact]
    public async Task DatabaseRejectsSecondSettingsIdentity()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.ValidationSettings.Add(new() { Id = 2 });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task NormalizationFlagDefaultsAndLegacyJsonRemainDisabled()
    {
        await using var db = fixture.CreateContext();
        Assert.False(
            (await CatalogValidationSettings.ReadSynchronizationAsync(db)).AutoNormalizeNames
        );
        db.ValidationSettings.Add(new() { ValidationJson = "{\"IgnoreAppleDouble\":false}" });
        await db.SaveChangesAsync();
        var settings = await CatalogValidationSettings.ReadSynchronizationAsync(db);
        Assert.False(settings.AutoNormalizeNames);
        Assert.False(settings.Validation.IgnoreAppleDouble);
    }

    [Fact]
    public async Task NormalizationFlagPersistsRollsBackAndSurvivesValidationOnlySave()
    {
        await Save(new(), normalize: true);
        await Save(new() { IgnoreAppleDouble = false });
        await Save(new(), commit: false, normalize: false);
        await using var db = fixture.CreateContext();
        var settings = await CatalogValidationSettings.ReadSynchronizationAsync(db);
        Assert.True(settings.AutoNormalizeNames);
        Assert.False(settings.Validation.IgnoreAppleDouble);
        await Save(new(), normalize: false);
        Assert.False(
            (await CatalogValidationSettings.ReadSynchronizationAsync(db)).AutoNormalizeNames
        );
        Assert.Single(await db.ValidationSettings.ToListAsync());
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"true\"")]
    [InlineData("1")]
    public async Task DamagedNormalizationFlagFailsInsteadOfDisablingIt(string value)
    {
        await using var db = fixture.CreateContext();
        db.ValidationSettings.Add(
            new() { ValidationJson = "{\"AutoNormalizeNames\":" + value + "}" }
        );
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CatalogValidationSettings.ReadSynchronizationAsync(db)
        );
    }

    private sealed class Contexts(CatalogDatabaseFixture fixture)
        : IDbContextFactory<CatalogDbContext>
    {
        public CatalogDbContext CreateDbContext() => fixture.CreateContext();
    }

    [Fact]
    public async Task RunnerRereadsSettingsAndExplicitOptionsOverrideThem()
    {
        var storage = new FakeStorage();
        foreach (var name in new[] { "card.pdf", "cover.jpg" })
        {
            using var content = new MemoryStream(Encoding.UTF8.GetBytes("данные"));
            await storage.CreateAsync(
                new(StorageArea.Catalog, "тег/45к товар/" + name),
                content,
                content.Length
            );
        }
        var runner = new CatalogSynchronizationRunner(storage, new Contexts(fixture));
        await Save(new() { ImageExtensions = ["png"] });
        Assert.False(
            Assert.Single((await runner.RunAsync("/storage/catalog")).Products).Validation.IsValid
        );
        await runner.RunAsync("/storage/catalog", new());
        await using var db = fixture.CreateContext();
        Assert.True((await db.Products.AsNoTracking().SingleAsync()).IsValid);
        await runner.RunAsync("/storage/catalog");
        Assert.False((await db.Products.AsNoTracking().SingleAsync()).IsValid);
        await Save(new());
        await runner.RunAsync("/storage/catalog");
        Assert.True((await db.Products.AsNoTracking().SingleAsync()).IsValid);
    }
}
