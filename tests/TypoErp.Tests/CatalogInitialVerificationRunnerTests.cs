using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TypoErp.Application.Storage;
using TypoErp.Infrastructure.Catalog;
using TypoErp.Infrastructure.Storage;

namespace TypoErp.Tests;

[Trait("Category", "Integration")]
[Collection("CatalogDatabase")]
public sealed partial class CatalogInitialVerificationRunnerTests(CatalogDatabaseFixture fixture)
    : IClassFixture<CatalogDatabaseFixture>,
        IAsyncLifetime
{
    private const string ProductPath = "Тег/45к Товар";
    private const string Digest =
        "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";

    private static StorageKey Key(int index) =>
        new(StorageArea.Catalog, $"{ProductPath}/card_{index}.pdf");

    private static Guid Id(int index) =>
        Guid.Parse($"00000000-0000-0000-0000-{index:000000000000}");

    private sealed class Contexts(
        CatalogDatabaseFixture fixture,
        SaveChangesInterceptor? interceptor = null
    ) : IDbContextFactory<CatalogDbContext>
    {
        public CatalogDbContext CreateDbContext()
        {
            var db = fixture.CreateContext();
            if (interceptor is null)
                return db;
            var options = new DbContextOptionsBuilder<CatalogDbContext>()
                .UseNpgsql(db.Database.GetConnectionString())
                .AddInterceptors(interceptor)
                .Options;
            db.Dispose();
            return new(options);
        }
    }

    private sealed class SaveFailure(bool cancel, CancellationTokenSource cancellation)
        : SaveChangesInterceptor
    {
        private int saves;

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData,
            int result,
            CancellationToken cancellationToken = default
        )
        {
            if (++saves == 2)
            {
                if (cancel)
                {
                    cancellation.Cancel();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                throw new IOException("Сбой после SaveChanges, до Commit.");
            }
            return ValueTask.FromResult(result);
        }
    }

    private CatalogInitialVerificationRunner Runner(
        IStorage storage,
        SaveChangesInterceptor? interceptor = null
    ) => new(storage, new Contexts(fixture, interceptor), TimeProvider.System);

    public Task InitializeAsync() => Clear();

    public Task DisposeAsync() => Clear();

    private async Task Clear()
    {
        await using var db = fixture.CreateContext();
        await db.Database.ExecuteSqlRawAsync(
            "TRUNCATE catalog.\"SynchronizationRuns\", catalog.\"NameChanges\", catalog.\"EmptyTagDeletions\", catalog.\"IdentityCreations\", catalog.\"ValidationSettings\", catalog.\"Products\", catalog.\"Candidates\", catalog.\"PrimaryTags\", catalog.\"Categories\", catalog.\"Formats\" CASCADE"
        );
    }

    private async Task Seed(FakeStorage storage, int count)
    {
        await using var db = fixture.CreateContext();
        var tag = new PrimaryTagRecord { Name = "Тег" };
        var product = new CatalogProduct
        {
            Id = Id(9999),
            PrimaryTagId = tag.Id,
            RelativePath = ProductPath,
        };
        db.AddRange(tag, product);
        for (var i = 1; i <= count; i++)
        {
            using var input = new MemoryStream("abc"u8.ToArray());
            await storage.CreateAsync(Key(i), input, 3);
            var metadata = (await storage.GetMetadataAsync(Key(i)))!;
            db.Add(
                new ProductFileRecord
                {
                    Id = Id(i),
                    ProductId = product.Id,
                    Name = $"card_{i}.pdf",
                    Size = 3,
                    ModifiedAt = metadata.LastModifiedUtc,
                }
            );
        }
        await db.SaveChangesAsync();
    }

    private static async Task Run(
        CatalogInitialVerificationRunner runner,
        bool full,
        CancellationToken cancellationToken = default
    )
    {
        if (full)
            await runner.RunFullAsync(cancellationToken);
        else
            await runner.RunAsync(cancellationToken);
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddDays(10);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(130)]
    public async Task FullReadReplacesOldTrustedHashesAndReadsEveryPageAgain(int count)
    {
        var opened = new List<string>();
        var storage = new FakeStorage(
            fault: (point, key) =>
            {
                if (point == StorageFaultPoint.OpenRead)
                    opened.Add(key.Path);
            }
        );
        await Seed(storage, count);
        await using (var db = fixture.CreateContext())
        {
            foreach (var file in await db.ProductFiles.ToArrayAsync())
            {
                file.HashTrust = HashTrustState.Verified;
                file.Sha256 = new string('0', 64);
                file.ContentCheckedAt = DateTimeOffset.UnixEpoch;
            }
            await db.SaveChangesAsync();
        }
        // Same live metadata: an initial resume cannot discover the stale digest.
        Assert.Equal(new(count, count), await Runner(storage).RunAsync());
        Assert.Empty(opened);
        var runner = new CatalogInitialVerificationRunner(
            storage,
            new Contexts(fixture),
            new Clock()
        );
        Assert.Equal(new(count), await runner.RunFullAsync());
        Assert.Equal(Enumerable.Range(1, count).Select(i => Key(i).Path), opened);
        await using (var db = fixture.CreateContext())
        {
            Assert.All(
                await db.ProductFiles.ToArrayAsync(),
                file =>
                {
                    Assert.Equal(Digest, file.Sha256);
                    Assert.Equal(new Clock().GetUtcNow(), file.ContentCheckedAt);
                    Assert.Equal(HashTrustState.Verified, file.HashTrust);
                }
            );
        }
        opened.Clear();
        Assert.Equal(new(count), await Runner(storage).RunFullAsync());
        Assert.Equal(Enumerable.Range(1, count).Select(i => Key(i).Path), opened);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(130)]
    public async Task CommitsAllPagesAndNewRunnerSkipsVerifiedContent(int count)
    {
        var opens = 0;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (point == StorageFaultPoint.OpenRead)
                    opens++;
            }
        );
        await Seed(storage, count);
        Assert.Equal(new(count, 0), await Runner(storage).GetProgressAsync());
        Assert.Equal(new(count, count), await Runner(storage).RunAsync());
        Assert.Equal(count, opens);
        await using (var db = fixture.CreateContext())
        {
            var files = await db.ProductFiles.ToArrayAsync();
            Assert.All(
                files,
                file =>
                {
                    Assert.Equal(Digest, file.Sha256);
                    Assert.NotNull(file.ContentCheckedAt);
                    Assert.Equal(HashTrustState.Verified, file.HashTrust);
                }
            );
        }
        Assert.Equal(new(count, count), await Runner(storage).RunAsync());
        Assert.Equal(count, opens);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task FailedFullReadPreservesOldCheckpointWithoutReportingSuccess(
        bool cancel,
        bool afterSave
    )
    {
        using var cancellation = new CancellationTokenSource();
        var storage = new FakeStorage(
            fault: (point, key) =>
            {
                if (!afterSave && point == StorageFaultPoint.ReadChunk && key == Key(2))
                {
                    if (cancel)
                        cancellation.Cancel();
                    else
                        throw new IOException("Ошибка полного чтения.");
                }
            }
        );
        await Seed(storage, 3);
        var oldHash = new string('0', 64);
        await using (var db = fixture.CreateContext())
        {
            foreach (var file in await db.ProductFiles.ToArrayAsync())
            {
                file.HashTrust = HashTrustState.Verified;
                file.Sha256 = oldHash;
                file.ContentCheckedAt = DateTimeOffset.UnixEpoch;
            }
            await db.SaveChangesAsync();
        }
        var runner = new CatalogInitialVerificationRunner(
            storage,
            new Contexts(fixture, afterSave ? new SaveFailure(cancel, cancellation) : null),
            new Clock()
        );
        var error = await Record.ExceptionAsync(() => runner.RunFullAsync(cancellation.Token));
        if (cancel)
            Assert.IsAssignableFrom<OperationCanceledException>(error);
        else
            Assert.IsType<IOException>(error);
        // Aggregate index trust remains 3/3 even though the new full pass failed.
        Assert.Equal(new(3, 3), await Runner(storage).GetProgressAsync());
        await using var reader = fixture.CreateContext();
        var files = await reader.ProductFiles.OrderBy(file => file.Id).ToArrayAsync();
        Assert.Equal(Digest, files[0].Sha256);
        Assert.Equal(new Clock().GetUtcNow(), files[0].ContentCheckedAt);
        Assert.All(
            files.Skip(1),
            file =>
            {
                Assert.Equal(oldHash, file.Sha256);
                Assert.Equal(DateTimeOffset.UnixEpoch, file.ContentCheckedAt);
            }
        );
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task StorageFailureOrCancellationKeepsPreviousCheckpointAndResumes(
        bool cancel,
        bool full
    )
    {
        using var cancellation = new CancellationTokenSource();
        var armed = true;
        var opened = new List<string>();
        var storage = new FakeStorage(
            fault: (point, key) =>
            {
                if (point == StorageFaultPoint.OpenRead)
                    opened.Add(key.Path);
                if (armed && point == StorageFaultPoint.ReadChunk && key == Key(2))
                {
                    if (cancel)
                        cancellation.Cancel();
                    else
                        throw new IOException("Ошибка чтения второго файла.");
                }
            }
        );
        await Seed(storage, 3);
        var error = await Record.ExceptionAsync(() =>
            Run(Runner(storage), full, cancellation.Token)
        );
        if (cancel)
            Assert.IsAssignableFrom<OperationCanceledException>(error);
        else
            Assert.IsType<IOException>(error);
        Assert.Equal(new(3, 1), await Runner(storage).GetProgressAsync());
        await using (var db = fixture.CreateContext())
        {
            Assert.Null((await db.ProductFiles.SingleAsync(f => f.Id == Id(2))).Sha256);
            Assert.Null((await db.ProductFiles.SingleAsync(f => f.Id == Id(3))).Sha256);
        }
        armed = false;
        opened.Clear();
        await Run(Runner(storage), full);
        Assert.Equal(new(3, 3), await Runner(storage).GetProgressAsync());
        Assert.Equal(
            full
                ? new[] { Key(1).Path, Key(2).Path, Key(3).Path }
                : new[] { Key(2).Path, Key(3).Path },
            opened
        );
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task FailureAfterSaveRollsBackCurrentFileOnly(bool cancel, bool full)
    {
        using var cancellation = new CancellationTokenSource();
        var storage = new FakeStorage();
        await Seed(storage, 3);
        var error = await Record.ExceptionAsync(() =>
            Run(Runner(storage, new SaveFailure(cancel, cancellation)), full, cancellation.Token)
        );
        if (cancel)
            Assert.IsAssignableFrom<OperationCanceledException>(error);
        else
            Assert.IsType<IOException>(error);
        Assert.Equal(new(3, 1), await Runner(storage).GetProgressAsync());
        Assert.Equal(new(3, 3), await Runner(storage).RunAsync());
    }

    [Theory]
    [InlineData("size", false)]
    [InlineData("size", true)]
    [InlineData("time", false)]
    [InlineData("time", true)]
    [InlineData("missing", false)]
    [InlineData("missing", true)]
    [InlineData("unavailable", false)]
    [InlineData("unavailable", true)]
    [InlineData("candidate", false)]
    [InlineData("candidate", true)]
    public async Task VerifiedCheckpointDoesNotBypassLiveMetadataOrBinding(string reason, bool full)
    {
        var armed = false;
        var opens = 0;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (point == StorageFaultPoint.OpenRead)
                    opens++;
                if (armed && reason == "unavailable" && point == StorageFaultPoint.Metadata)
                    throw new IOException("Хранилище недоступно.");
            }
        );
        await Seed(storage, 1);
        await Runner(storage).RunAsync();
        await using (var db = fixture.CreateContext())
        {
            var file = await db.ProductFiles.SingleAsync();
            if (reason == "size")
                file.Size++;
            if (reason == "time")
                file.ModifiedAt = file.ModifiedAt!.Value.AddSeconds(1);
            if (reason == "candidate")
                db.Add(new ProductCandidate { ClaimedProductId = file.ProductId });
            await db.SaveChangesAsync();
        }
        if (reason == "missing")
            await storage.DeleteAsync(Key(1));
        armed = true;
        var error = await Record.ExceptionAsync(() => Run(Runner(storage), full));
        if (reason == "candidate")
        {
            Assert.Null(error);
            var result = await Runner(storage).RunFullAsync();
            Assert.True(result.HasIdentityConflicts);
            Assert.Equal(0, result.CheckedFiles);
        }
        else
            Assert.IsAssignableFrom<IOException>(error);
        Assert.Equal(1, opens);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("path")]
    [InlineData("candidateOnly")]
    public async Task KnownCandidatesRemainUnverifiedAndPreventFullSuccess(string binding)
    {
        var opens = 0;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (point == StorageFaultPoint.OpenRead)
                    opens++;
            }
        );
        if (binding != "candidateOnly")
            await Seed(storage, 1);
        await using (var db = fixture.CreateContext())
        {
            db.Add(
                new ProductCandidate
                {
                    ClaimedProductId = binding == "id" ? Id(9999) : null,
                    RelativePath = binding == "path" ? ProductPath : "Тег/47к Копия",
                }
            );
            await db.SaveChangesAsync();
        }
        var result = await Runner(storage).RunFullAsync();
        Assert.True(result.HasIdentityConflicts);
        Assert.Equal(0, result.CheckedFiles);
        Assert.Equal(0, opens);
        await using var check = fixture.CreateContext();
        Assert.All(
            await check.ProductFiles.ToListAsync(),
            file =>
            {
                Assert.Null(file.Sha256);
                Assert.Null(file.ContentCheckedAt);
                Assert.NotEqual(HashTrustState.Verified, file.HashTrust);
            }
        );
        Assert.Single(await check.Candidates.ToListAsync());
    }

    [Theory]
    [InlineData("Unknown")]
    [InlineData("Unconfirmed")]
    public async Task ReadsUnconfirmedAndUnknownAgain(string trust)
    {
        var opens = 0;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (point == StorageFaultPoint.OpenRead)
                    opens++;
            }
        );
        await Seed(storage, 1);
        await Runner(storage).RunAsync();
        await using (var db = fixture.CreateContext())
        {
            var file = await db.ProductFiles.SingleAsync();
            file.HashTrust = Enum.Parse<HashTrustState>(trust);
            await db.SaveChangesAsync();
        }
        Assert.Equal(new(1, 0), await Runner(storage).GetProgressAsync());
        Assert.Equal(new(1, 1), await Runner(storage).RunAsync());
        Assert.Equal(2, opens);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ExcludesTrashAndDoesNotRequireValidBusinessFields(bool trashedAt, bool full)
    {
        var storage = new FakeStorage();
        await Seed(storage, 2);
        await using (var db = fixture.CreateContext())
        {
            var product = await db.Products.SingleAsync();
            var trash = new CatalogProduct
            {
                PrimaryTagId = product.PrimaryTagId,
                RelativePath = "Корзина/Товар",
                StorageArea = trashedAt ? "Catalog" : "Trash",
                TrashedAt = trashedAt ? DateTimeOffset.UtcNow : null,
            };
            db.Add(trash);
            (await db.ProductFiles.SingleAsync(f => f.Id == Id(2))).ProductId = trash.Id;
            await db.SaveChangesAsync();
        }
        await Run(Runner(storage), full);
        Assert.Equal(new(1, 1), await Runner(storage).GetProgressAsync());
        await using var reader = fixture.CreateContext();
        Assert.False((await reader.Products.SingleAsync(p => p.Id == Id(9999))).IsValid);
        Assert.Null((await reader.ProductFiles.SingleAsync(f => f.Id == Id(2))).Sha256);
    }

    [Fact]
    public async Task StructuralRescanInvalidatesOnlyChangedCheckpointBeforeResume()
    {
        var opened = new List<string>();
        var storage = new FakeStorage(
            fault: (point, key) =>
            {
                if (point == StorageFaultPoint.OpenRead)
                    opened.Add(key.Path);
            }
        );
        for (var i = 1; i <= 2; i++)
        {
            using var input = new MemoryStream("abc"u8.ToArray());
            await storage.CreateAsync(Key(i), input, 3);
        }
        var synchronization = new CatalogSynchronizationRunner(storage, new Contexts(fixture));
        await synchronization.RunAsync("/storage/catalog");
        Assert.Equal(new(3, 3), await Runner(storage).RunAsync());
        Guid changedId;
        await using (var db = fixture.CreateContext())
            changedId = (await db.ProductFiles.SingleAsync(f => f.Name == "card_2.pdf")).Id;
        await storage.DeleteAsync(Key(2));
        using (var input = new MemoryStream("new data"u8.ToArray()))
            await storage.CreateAsync(Key(2), input, 8);
        await synchronization.RunAsync("/storage/catalog");
        Assert.Equal(new(3, 2), await Runner(storage).GetProgressAsync());
        opened.Clear();
        Assert.Equal(new(3, 3), await Runner(storage).RunAsync());
        Assert.Equal(new[] { Key(2).Path }, opened);
        await using var reader = fixture.CreateContext();
        var changed = await reader.ProductFiles.SingleAsync(f => f.Id == changedId);
        Assert.Equal(8, changed.Size);
        Assert.NotEqual(Digest, changed.Sha256);
        Assert.Equal(HashTrustState.Verified, changed.HashTrust);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledBeforeStartDoesNotTouchStorageOrAdvanceProgress(bool full)
    {
        var armed = false;
        var storage = new FakeStorage(fault: (_, _) => Assert.False(armed));
        await Seed(storage, 1);
        armed = true;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Run(Runner(storage), full, cancellation.Token)
        );
        Assert.Equal(new(1, 0), await Runner(storage).GetProgressAsync());
    }
}
