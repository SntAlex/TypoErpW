using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;
using TypoErp.Domain.Catalog.Products;
using TypoErp.Infrastructure.Catalog;

namespace TypoErp.Tests;

[Trait("Category", "Integration")]
[Collection("CatalogDatabase")]
public sealed class CatalogProjectionApplierTests(CatalogDatabaseFixture fixture)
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
            (files.Length == 0 ? new[] { "card_1.pdf", "cover.jpg" } : files)
                .Select(file => Entry(path + "/" + file))
                .ToArray(),
            state,
            id
        );
    }

    private static CatalogSnapshot Snapshot(params ScannedProduct[] products) =>
        new(
            products.SelectMany(product => product.Entries.Prepend(product.Directory)).ToArray(),
            products,
            []
        );

    private static ProductIssue[] Issues(string json) =>
        JsonSerializer.Deserialize<ProductIssue[]>(json)!;

    private static Task<ValidatedCatalogSnapshot> Apply(
        CatalogDbContext db,
        params ScannedProduct[] products
    ) => CatalogProjectionApplier.ApplyAsync(db, Snapshot(products), "/storage/catalog");

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task PhysicalAliasesNeverMergeEvenWhenOneHasNoProducts(
        bool hasProduct,
        bool fileAlias
    )
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var old = new PrimaryTagRecord
        {
            Name = "ТЕГ",
            NameKey = "тег",
            Capacity = 1,
        };
        db.PrimaryTags.Add(old);
        await db.SaveChangesAsync();
        var canonical = Observation(Guid.NewGuid(), "тег/45к Новый");
        var products =
            hasProduct && !fileAlias
                ? new[] { canonical, Observation(Guid.NewGuid(), "ТЕГ/50к Старый") }
                : new[] { canonical };
        StorageEntry Tag(string name, StorageEntryKind kind) =>
            new(new(StorageArea.Catalog, name), 0, DateTimeOffset.UnixEpoch, kind);
        var snapshot = Snapshot(products);
        snapshot = snapshot with
        {
            Entries = snapshot
                .Entries.Concat(
                    new[]
                    {
                        Tag("тег", StorageEntryKind.Directory),
                        Tag("ТЕГ", fileAlias ? StorageEntryKind.File : StorageEntryKind.Directory),
                    }
                )
                .ToArray(),
        };
        await CatalogProjectionApplier.ApplyAsync(db, snapshot, "/storage/catalog");
        db.ChangeTracker.Clear();
        var tags = await db.PrimaryTags.ToListAsync();
        Assert.Equal(2, tags.Count);
        Assert.Contains(tags, tag => tag.Id == old.Id && tag.Name == "ТЕГ" && tag.Capacity == 1);
        var created = tags.Single(tag => tag.Name == "тег");
        Assert.NotEqual(old.Id, created.Id);
        Assert.Equal(30, created.Capacity);
        Assert.Equal(
            created.Id,
            (
                await db.Products.SingleAsync(product => product.Id == canonical.ClaimedProductId)
            ).PrimaryTagId
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompleteProjectionIsRepeatableAndLeavesCommitToCaller(bool noTracking)
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        if (noTracking)
            db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        var id = Guid.NewGuid();
        var source = Observation(id);
        var result = await Apply(db, source);
        Assert.True(Assert.Single(result.Products).Validation.IsValid);
        var fileIds = await db
            .ProductFiles.Select(file => file.Id)
            .OrderBy(id => id)
            .ToArrayAsync();
        var category = await db.Categories.SingleAsync();
        var tag = await db.PrimaryTags.SingleAsync();
        await Apply(db, source);
        db.ChangeTracker.Clear();
        var product = await db.Products.SingleAsync();
        Assert.True(product.IsValid);
        Assert.True(product.HasCover);
        Assert.Empty(Issues(product.DiagnosticsJson));
        Assert.Equal(id, product.Id);
        Assert.Equal(category.Id, product.CategoryId);
        Assert.Equal(tag.Id, product.PrimaryTagId);
        Assert.Equal(
            fileIds,
            await db.ProductFiles.Select(file => file.Id).OrderBy(id => id).ToArrayAsync()
        );
        Assert.Equal(id, (await db.SkuReservations.SingleAsync()).ProductId);
        Assert.Same(tx, db.Database.CurrentTransaction);
        Assert.False(db.ChangeTracker.HasChanges());
        await tx.RollbackAsync();
        await using var fresh = fixture.CreateContext();
        Assert.Empty(await fresh.Products.ToListAsync());
        Assert.Empty(await fresh.SkuReservations.ToListAsync());
        Assert.Empty(await fresh.Categories.ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacedOrRenamedOwnerDoesNotLeaveStaleSkuConflict(bool rename)
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var owner = Guid.NewGuid();
        var newcomer = Guid.NewGuid();
        await Apply(db, Observation(owner));
        var observations = new List<ScannedProduct> { Observation(newcomer, "Другой/45к Товар") };
        if (rename)
            observations.Add(Observation(owner, "Тег/45к Новый"));
        var result = await Apply(db, observations.ToArray());
        Assert.All(result.Products, item => Assert.True(item.Validation.IsValid));
        db.ChangeTracker.Clear();
        var products = await db.Products.ToListAsync();
        Assert.Equal(rename ? 2 : 1, products.Count);
        Assert.All(
            products,
            product =>
            {
                Assert.True(product.IsValid);
                Assert.Empty(Issues(product.DiagnosticsJson));
            }
        );
        Assert.Equal(
            newcomer,
            (await db.SkuReservations.SingleAsync(r => r.SkuKey == "45к товар")).ProductId
        );
    }

    [Fact]
    public async Task SwapKeepsMetadataAndCorrectsBothDiagnostics()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await Apply(
            db,
            Observation(first, "Тег/45к Первый"),
            Observation(second, "Тег/45к Второй")
        );
        var category = await db.Categories.SingleAsync();
        category.DisplayName = "Название владельца";
        var tag = new AdditionalTagRecord { Name = "Мой тег" };
        db.AddRange(tag, new ProductTagRecord { ProductId = first, TagId = tag.Id });
        var file = await db.ProductFiles.FirstAsync(f => f.ProductId == first);
        file.HashTrust = HashTrustState.Verified;
        file.Sha256 = new string('a', 64);
        file.ContentCheckedAt = DateTimeOffset.UnixEpoch;
        var fileId = file.Id;
        await db.SaveChangesAsync();
        await Apply(
            db,
            Observation(first, "Тег/45к Второй"),
            Observation(second, "Тег/45к Первый")
        );
        db.ChangeTracker.Clear();
        Assert.All(await db.Products.ToListAsync(), product => Assert.True(product.IsValid));
        Assert.Equal(
            first,
            (await db.SkuReservations.SingleAsync(r => r.SkuKey == "45к второй")).ProductId
        );
        Assert.Equal(
            second,
            (await db.SkuReservations.SingleAsync(r => r.SkuKey == "45к первый")).ProductId
        );
        Assert.Equal("Название владельца", (await db.Categories.SingleAsync()).DisplayName);
        Assert.Equal(first, (await db.ProductTags.SingleAsync()).ProductId);
        Assert.Equal(
            HashTrustState.Verified,
            (await db.ProductFiles.SingleAsync(f => f.Id == fileId)).HashTrust
        );
    }

    [Fact]
    public async Task StoredCapacityAndPassedValidationOptionsApplyToFinalDiagnosticsAndFiles()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        db.PrimaryTags.Add(
            new()
            {
                Name = "Тег",
                NameKey = "тег",
                Capacity = 1,
            }
        );
        await db.SaveChangesAsync();
        var result = await CatalogProjectionApplier.ApplyAsync(
            db,
            Snapshot(
                Observation(Guid.NewGuid(), files: ["card_1.pdf", "cover.foo"]),
                Observation(Guid.NewGuid(), "Тег/45к Другой", files: ["card_1.pdf", "cover.foo"])
            ),
            "/storage/catalog",
            new ProductValidationOptions { ImageExtensions = ["foo"] }
        );
        Assert.All(
            result.Products,
            item => Assert.Equal("PrimaryTagCapacity", Assert.Single(item.Validation.Issues).Code)
        );
        db.ChangeTracker.Clear();
        Assert.Equal(1, (await db.PrimaryTags.SingleAsync()).Capacity);
        Assert.All(
            await db.Products.ToListAsync(),
            product =>
            {
                Assert.False(product.IsValid);
                Assert.True(product.HasCover);
                Assert.Equal(
                    "PrimaryTagCapacity",
                    Assert.Single(Issues(product.DiagnosticsJson)).Code
                );
            }
        );
        Assert.Equal(2, await db.ProductFiles.CountAsync(f => f.Kind == ProductFileKind.Cover));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DuplicateSkuStaysInvalidWithoutSelectingNewWinner(bool existingOwner)
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var first = Guid.NewGuid();
        if (existingOwner)
            await Apply(db, Observation(first));
        var result = await Apply(
            db,
            Observation(first),
            Observation(Guid.NewGuid(), "Другой/45к Товар")
        );
        Assert.All(
            result.Products,
            item => Assert.Contains(item.Validation.Issues, i => i.Code == "SkuConflict")
        );
        Assert.All(
            await db.Products.ToListAsync(),
            product =>
            {
                Assert.False(product.IsValid);
                Assert.Contains(Issues(product.DiagnosticsJson), i => i.Code == "SkuConflict");
            }
        );
        var reservations = await db.SkuReservations.ToListAsync();
        if (existingOwner)
            Assert.Equal(first, Assert.Single(reservations).ProductId);
        else
            Assert.Empty(reservations);
    }

    [Fact]
    public async Task TrashOwnerAndConflictingIdentityRemainProtected()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var owner = Guid.NewGuid();
        await Apply(db, Observation(owner));
        var product = await db.Products.SingleAsync();
        product.StorageArea = "Trash";
        product.TrashedAt = DateTimeOffset.UnixEpoch;
        await db.SaveChangesAsync();
        await Apply(db, Observation(owner, "Другой/45к Товар"));
        db.ChangeTracker.Clear();
        Assert.Equal("Trash", (await db.Products.SingleAsync()).StorageArea);
        Assert.Equal(owner, (await db.SkuReservations.SingleAsync()).ProductId);
        Assert.Contains(
            Issues((await db.Candidates.SingleAsync()).DiagnosticsJson),
            i => i.Code == "IdentityOutsideCatalog"
        );
        await Apply(db); // Full empty catalog cannot remove trash, but removes absent candidate.
        Assert.Empty(await db.Candidates.ToListAsync());
        Assert.Single(await db.Products.ToListAsync());
    }

    [Fact]
    public async Task DuplicateIdentityPreservesOldFilesReservationAndCandidates()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var owner = Guid.NewGuid();
        await Apply(db, Observation(owner));
        var fileIds = await db.ProductFiles.Select(f => f.Id).OrderBy(id => id).ToArrayAsync();
        await Apply(
            db,
            Observation(owner, state: ProductIdentityState.Duplicate),
            Observation(owner, "Другой/45к Новый", ProductIdentityState.Duplicate)
        );
        db.ChangeTracker.Clear();
        Assert.False((await db.Products.SingleAsync()).IsValid);
        Assert.Equal(2, await db.Candidates.CountAsync());
        Assert.Equal(owner, (await db.SkuReservations.SingleAsync()).ProductId);
        Assert.Equal(
            fileIds,
            await db.ProductFiles.Select(f => f.Id).OrderBy(id => id).ToArrayAsync()
        );
    }

    [Fact]
    public async Task ScanDiagnosticsAndUnconfirmedOldOwnerSurviveFinalPass()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var owner = Guid.NewGuid();
        await Apply(db, Observation(owner));
        var snapshot = Snapshot(Observation(null, state: ProductIdentityState.Invalid)) with
        {
            Issues =
            [
                new("InvalidIdentity", "Тег/45к Товар/.typoerp.json", "Некорректная идентичность."),
            ],
        };
        await CatalogProjectionApplier.ApplyAsync(db, snapshot, "/storage/catalog");
        db.ChangeTracker.Clear();
        Assert.Contains(
            Issues((await db.Products.SingleAsync()).DiagnosticsJson),
            i => i.Code == "IdentityUnconfirmed"
        );
        Assert.Contains(
            Issues((await db.Candidates.SingleAsync()).DiagnosticsJson),
            i => i.Code == "InvalidIdentity"
        );
        Assert.Equal(owner, (await db.SkuReservations.SingleAsync()).ProductId);
    }

    [Fact]
    public async Task CandidateLosesOnlyStaleSkuConflictAfterAbsentOwnerIsRemoved()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        await Apply(db, Observation(Guid.NewGuid()));
        await Apply(db, Observation(null, "Другой/45к Товар", ProductIdentityState.Invalid));
        db.ChangeTracker.Clear();
        Assert.Empty(await db.Products.ToListAsync());
        Assert.Empty(await db.SkuReservations.ToListAsync());
        var issues = Issues((await db.Candidates.SingleAsync()).DiagnosticsJson);
        Assert.Contains(issues, issue => issue.Code == "IdentityConflict");
        Assert.DoesNotContain(issues, issue => issue.Code == "SkuConflict");
    }

    [Fact]
    public async Task NewIdentityAtOldPathDoesNotStealProtectedReservation()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var owner = Guid.NewGuid();
        var newcomer = Guid.NewGuid();
        await Apply(db, Observation(owner));
        await Apply(db, Observation(newcomer));
        db.ChangeTracker.Clear();
        var products = await db.Products.ToDictionaryAsync(product => product.Id);
        Assert.Equal(2, products.Count);
        Assert.Contains(
            Issues(products[owner].DiagnosticsJson),
            issue => issue.Code == "IdentityUnconfirmed"
        );
        Assert.Contains(
            Issues(products[newcomer].DiagnosticsJson),
            issue => issue.Code == "SkuConflict"
        );
        Assert.All(products.Values, product => Assert.False(product.IsValid));
        Assert.Equal(owner, (await db.SkuReservations.SingleAsync()).ProductId);
    }

    [Fact]
    public async Task RejectsMissingTransactionDirtyContextAndCancelledRequest()
    {
        await using var db = fixture.CreateContext();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(db));
        await using var tx = await db.Database.BeginTransactionAsync();
        db.PrimaryTags.Add(new() { Name = "Чужое изменение" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(db));
        Assert.Equal(EntityState.Added, Assert.Single(db.ChangeTracker.Entries()).State);
        db.ChangeTracker.Clear();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CatalogProjectionApplier.ApplyAsync(
                db,
                Snapshot(),
                "/storage/catalog",
                cancellationToken: new(true)
            )
        );
        Assert.Empty(await db.Products.ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailureAtFinalSaveRollsBackProjectionAndReservationChanges(bool cancel)
    {
        await using var probe = fixture.CreateContext();
        var failure = new RejectFinalSave(cancel);
        await using var db = new CatalogDbContext(
            new DbContextOptionsBuilder<CatalogDbContext>()
                .UseNpgsql(probe.Database.GetConnectionString())
                .AddInterceptors(failure)
                .Options
        );
        await using var tx = await db.Database.BeginTransactionAsync();
        var owner = Guid.NewGuid();
        await Apply(db, Observation(owner));
        await tx.CreateSavepointAsync("before_failure");
        failure.Enabled = true;
        var newcomer = Guid.NewGuid();
        var error = await Record.ExceptionAsync(() =>
            Apply(db, Observation(newcomer, "Другой/45к Товар"))
        );
        if (cancel)
            Assert.IsType<OperationCanceledException>(error);
        else
            Assert.IsType<InvalidOperationException>(error);
        Assert.Equal(newcomer, (await db.SkuReservations.AsNoTracking().SingleAsync()).ProductId);
        Assert.False((await db.Products.AsNoTracking().SingleAsync()).IsValid); // Preliminary stale conflict really saved.
        await tx.RollbackToSavepointAsync("before_failure");
        db.ChangeTracker.Clear();
        Assert.Equal(owner, (await db.Products.SingleAsync()).Id);
        Assert.True((await db.Products.SingleAsync()).IsValid);
        Assert.Equal(owner, (await db.SkuReservations.SingleAsync()).ProductId);
        failure.Enabled = false;
        await Apply(db, Observation(newcomer, "Другой/45к Товар"));
        Assert.True((await db.Products.SingleAsync()).IsValid);
    }

    private sealed class RejectFinalSave(bool cancel) : SaveChangesInterceptor
    {
        public bool Enabled { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                Enabled
                && eventData
                    .Context!.ChangeTracker.Entries<CatalogProduct>()
                    .Any(e => e.State == EntityState.Modified && e.Entity.IsValid)
            )
            {
                if (cancel)
                    throw new OperationCanceledException("Тестовая отмена итогового сохранения.");
                throw new InvalidOperationException("Тестовый отказ итогового сохранения.");
            }
            return ValueTask.FromResult(result);
        }
    }
}
