using Microsoft.EntityFrameworkCore;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;
using TypoErp.Infrastructure.Catalog;

namespace TypoErp.Tests;

[Trait("Category", "Integration")]
[Collection("CatalogDatabase")]
public sealed class CatalogSkuReconcilerTests(CatalogDatabaseFixture fixture)
    : IClassFixture<CatalogDatabaseFixture>
{
    private static ScannedProduct Observation(
        CatalogProduct product,
        ProductIdentityState state = ProductIdentityState.Valid,
        string? path = null
    ) =>
        new(
            new(
                new(StorageArea.Catalog, path ?? product.RelativePath),
                0,
                DateTimeOffset.UnixEpoch,
                StorageEntryKind.Directory
            ),
            "Тег",
            product.Sku,
            [],
            state,
            product.Id
        );

    private static ValidatedCatalogSnapshot Snapshot(params ScannedProduct[] products) =>
        CatalogSnapshotValidator.Validate(
            new(products.Select(p => p.Directory).ToArray(), products, []),
            "/catalog",
            []
        );

    private static async Task<CatalogProduct> Seed(
        CatalogDbContext db,
        string sku = "45к Товар",
        bool reserved = false
    )
    {
        var tag = new PrimaryTagRecord { Name = "Тег", NameKey = "тег" };
        var product = new CatalogProduct
        {
            PrimaryTagId = tag.Id,
            Sku = sku,
            SkuKey = TypoErp.Domain.Catalog.Names.NameNormalizer.Normalize(sku),
            RelativePath = "Тег/" + sku,
        };
        db.AddRange(tag, product);
        if (reserved)
            db.SkuReservations.Add(new() { ProductId = product.Id, SkuKey = product.SkuKey });
        await db.SaveChangesAsync();
        return product;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReservesSkuDespiteMissingAssemblyAndIsIdempotent(bool noTracking)
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var product = await Seed(db);
        db.ChangeTracker.Clear();
        if (noTracking)
            db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        var snapshot = Snapshot(Observation(product));
        Assert.False(snapshot.Products[0].Validation.IsValid);
        await CatalogSkuReconciler.ReconcileAsync(db, snapshot);
        await CatalogSkuReconciler.ReconcileAsync(db, snapshot);
        var reservation = await db.SkuReservations.SingleAsync();
        Assert.Equal(product.Id, reservation.ProductId);
        Assert.Equal("45к товар", reservation.SkuKey);
        Assert.Same(tx, db.Database.CurrentTransaction);
    }

    [Theory]
    [InlineData("БезПробела")]
    [InlineData("45к ОченьДлинныйАртикулОченьДлинныйАртикулОченьДлинныйАртикулОченьДлинныйАртикул")]
    public async Task InvalidSkuIsNotReserved(string sku)
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var product = await Seed(db, sku);
        await CatalogSkuReconciler.ReconcileAsync(db, Snapshot(Observation(product)));
        Assert.Empty(await db.SkuReservations.ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DuplicateSkuNeverSelectsNewWinnerAndKeepsExistingOwner(bool existingOwner)
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var first = await Seed(db, reserved: existingOwner);
        var second = await Seed(db, "45К ТОВАР");
        await CatalogSkuReconciler.ReconcileAsync(
            db,
            Snapshot(Observation(first), Observation(second))
        );
        var reservations = await db.SkuReservations.ToListAsync();
        if (existingOwner)
            Assert.Equal(first.Id, Assert.Single(reservations).ProductId);
        else
            Assert.Empty(reservations);
    }

    [Fact]
    public async Task MalformedIdentityCandidatePreventsNewSkuReservation()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var product = await Seed(db);
        var candidate = Observation(product, ProductIdentityState.Invalid, "Другой/45к Товар") with
        {
            ClaimedProductId = null,
        };
        await CatalogSkuReconciler.ReconcileAsync(db, Snapshot(Observation(product), candidate));
        Assert.Empty(await db.SkuReservations.ToListAsync());
    }

    [Theory]
    [InlineData("Trash", true)]
    [InlineData("Catalog", true)]
    [InlineData("Quarantine", false)]
    public async Task RetainedOwnersBlockNewProduct(string area, bool trashed)
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var owner = await Seed(db, reserved: true);
        owner.StorageArea = area;
        owner.TrashedAt = trashed ? DateTimeOffset.UnixEpoch : null;
        await db.SaveChangesAsync();
        var other = await Seed(db);
        await CatalogSkuReconciler.ReconcileAsync(db, Snapshot(Observation(other)));
        Assert.Equal(owner.Id, (await db.SkuReservations.SingleAsync()).ProductId);
    }

    [Fact]
    public async Task DuplicateIdentityPreservesOldReservationWithoutGrantingNewOne()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var owner = await Seed(db, reserved: true);
        owner.Sku = "45к Новый";
        owner.SkuKey = "45к новый";
        await db.SaveChangesAsync();
        var first = Observation(owner, ProductIdentityState.Duplicate);
        var second = first with
        {
            Directory = new(
                new(StorageArea.Catalog, "Другой/45к Новый"),
                0,
                DateTimeOffset.UnixEpoch,
                StorageEntryKind.Directory
            ),
        };
        await CatalogSkuReconciler.ReconcileAsync(db, Snapshot(first, second));
        Assert.Equal("45к товар", (await db.SkuReservations.SingleAsync()).SkuKey);
    }

    [Fact]
    public async Task SwapReleasesBeforeGrantAndRollbackRestoresOriginalOwners()
    {
        await using var db = fixture.CreateContext();
        await using var outer = await db.Database.BeginTransactionAsync();
        var first = await Seed(db, "45к Первый", true);
        var second = await Seed(db, "45к Второй", true);
        await outer.CreateSavepointAsync("before_swap");
        (first.Sku, second.Sku) = (second.Sku, first.Sku);
        (first.SkuKey, second.SkuKey) = (second.SkuKey, first.SkuKey);
        first.RelativePath = "Тег/" + first.Sku;
        second.RelativePath = "Тег/" + second.Sku;
        await db.SaveChangesAsync();
        await CatalogSkuReconciler.ReconcileAsync(
            db,
            Snapshot(Observation(first), Observation(second))
        );
        Assert.Equal(
            first.Id,
            (await db.SkuReservations.SingleAsync(r => r.SkuKey == "45к второй")).ProductId
        );
        Assert.Equal(
            second.Id,
            (await db.SkuReservations.SingleAsync(r => r.SkuKey == "45к первый")).ProductId
        );
        await outer.RollbackToSavepointAsync("before_swap");
        db.ChangeTracker.Clear();
        Assert.Equal(
            first.Id,
            (await db.SkuReservations.SingleAsync(r => r.SkuKey == "45к первый")).ProductId
        );
        Assert.Equal(
            second.Id,
            (await db.SkuReservations.SingleAsync(r => r.SkuKey == "45к второй")).ProductId
        );
    }

    [Fact]
    public async Task ConfirmedRenameFreesOldSkuForAnotherProduct()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var owner = await Seed(db, reserved: true);
        owner.Sku = "45к Новый";
        owner.SkuKey = "45к новый";
        owner.RelativePath = "Тег/45к Новый";
        await db.SaveChangesAsync();
        var newcomer = await Seed(db);
        await CatalogSkuReconciler.ReconcileAsync(
            db,
            Snapshot(Observation(owner), Observation(newcomer))
        );
        Assert.Equal(
            owner.Id,
            (await db.SkuReservations.SingleAsync(r => r.SkuKey == "45к новый")).ProductId
        );
        Assert.Equal(
            newcomer.Id,
            (await db.SkuReservations.SingleAsync(r => r.SkuKey == "45к товар")).ProductId
        );
    }

    [Fact]
    public async Task RejectsMissingTransactionDirtyProjectionMismatchAndCancellation()
    {
        await using var db = fixture.CreateContext();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CatalogSkuReconciler.ReconcileAsync(db, Snapshot())
        );
        await using var tx = await db.Database.BeginTransactionAsync();
        var product = await Seed(db, reserved: true);
        var snapshot = Snapshot(Observation(product));
        product.Sku = "45к Изменён";
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CatalogSkuReconciler.ReconcileAsync(db, snapshot)
        );
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CatalogSkuReconciler.ReconcileAsync(db, snapshot)
        );
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CatalogSkuReconciler.ReconcileAsync(db, snapshot, new(true))
        );
        Assert.Equal("45к товар", (await db.SkuReservations.SingleAsync()).SkuKey);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailureAfterReleaseCanBeRolledBackWithoutLosingReservation(bool cancel)
    {
        await using var probe = fixture.CreateContext();
        var failure = new RejectGrant(cancel);
        await using var db = new CatalogDbContext(
            new DbContextOptionsBuilder<CatalogDbContext>()
                .UseNpgsql(probe.Database.GetConnectionString())
                .AddInterceptors(failure)
                .Options
        );
        await using var tx = await db.Database.BeginTransactionAsync();
        var product = await Seed(db, reserved: true);
        await tx.CreateSavepointAsync("before_rename");
        product.Sku = "45к Новый";
        product.SkuKey = "45к новый";
        product.RelativePath = "Тег/45к Новый";
        await db.SaveChangesAsync();
        failure.Enabled = true;
        var error = await Record.ExceptionAsync(() =>
            CatalogSkuReconciler.ReconcileAsync(db, Snapshot(Observation(product)))
        );
        if (cancel)
            Assert.IsType<OperationCanceledException>(error);
        else
            Assert.IsType<InvalidOperationException>(error);
        Assert.Empty(await db.SkuReservations.AsNoTracking().ToListAsync()); // Release really happened.
        await tx.RollbackToSavepointAsync("before_rename");
        db.ChangeTracker.Clear();
        Assert.Equal("45к товар", (await db.SkuReservations.SingleAsync()).SkuKey);
    }

    [Fact]
    public async Task PipelineFreesAbsentOwnerAndRevalidatesStaleConflict()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var absent = await Seed(db, reserved: true);
        var newcomer = new CatalogProduct
        {
            Sku = absent.Sku,
            RelativePath = "Другой/" + absent.Sku,
        };
        var observation = Observation(newcomer) with { PrimaryTag = "Другой" };
        var source = new CatalogSnapshot([observation.Directory], [observation], []);
        var initial = CatalogSnapshotValidator.Validate(
            source,
            "/catalog",
            [new(absent.SkuKey!, absent.Id)]
        );
        Assert.Contains(initial.Products[0].Validation.Issues, i => i.Code == "SkuConflict");
        var references = await CatalogReferencePreparer.PrepareAsync(db, initial);
        var files = await CatalogProductPreparer.PrepareAsync(db, initial, references);
        await CatalogFilePreparer.PrepareAsync(db, files);
        await CatalogAbsencePreparer.PrepareAsync(db, source);
        await db.SaveChangesAsync();
        await CatalogSkuReconciler.ReconcileAsync(db, initial);
        Assert.Equal(newcomer.Id, (await db.SkuReservations.SingleAsync()).ProductId);
        Assert.Equal(newcomer.Id, (await db.Products.SingleAsync()).Id);
        var reserved = await db
            .SkuReservations.Select(r => new CatalogSkuReservation(r.SkuKey, r.ProductId))
            .ToArrayAsync();
        var final = CatalogSnapshotValidator.Validate(source, "/catalog", reserved);
        Assert.DoesNotContain(final.Products[0].Validation.Issues, i => i.Code == "SkuConflict");
        // T008 must publish final diagnostics; this isolated step does not do that.
    }

    [Fact]
    public async Task EmptySnapshotCannotReleaseUnobservedOwner()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var owner = await Seed(db, reserved: true);
        await CatalogSkuReconciler.ReconcileAsync(db, Snapshot());
        Assert.Equal(owner.Id, (await db.SkuReservations.SingleAsync()).ProductId);
    }

    [Fact]
    public async Task RejectsMissingOwnerAmbiguousIdentityAndPartialValidation()
    {
        await using var db = fixture.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var owner = new CatalogProduct { Sku = "45к Товар", RelativePath = "Тег/45к Товар" };
        var observation = Observation(owner);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CatalogSkuReconciler.ReconcileAsync(db, Snapshot(observation))
        );
        var second = observation with
        {
            Directory = new(
                new(StorageArea.Catalog, "Другой/45к Товар"),
                0,
                DateTimeOffset.UnixEpoch,
                StorageEntryKind.Directory
            ),
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CatalogSkuReconciler.ReconcileAsync(db, Snapshot(observation, second))
        );
        var full = Snapshot(observation);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CatalogSkuReconciler.ReconcileAsync(db, full with { Products = [] })
        );
        Assert.Empty(await db.SkuReservations.ToListAsync());
    }

    private sealed class RejectGrant(bool cancel)
        : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public bool Enabled { get; set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                Enabled
                && eventData
                    .Context!.ChangeTracker.Entries<SkuReservation>()
                    .Any(e => e.State == EntityState.Added)
            )
            {
                if (cancel)
                    throw new OperationCanceledException("Тестовая отмена выдачи.");
                throw new InvalidOperationException("Тестовый отказ выдачи.");
            }
            return ValueTask.FromResult(result);
        }
    }
}
