using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TypoErp.Application.Storage;
using TypoErp.Infrastructure.Catalog;
using TypoErp.Infrastructure.Storage;

namespace TypoErp.Tests;

[Trait("Category", "Integration")]
[Collection("CatalogDatabase")]
public sealed class CatalogSynchronizationJournalTests(CatalogDatabaseFixture fixture)
    : IClassFixture<CatalogDatabaseFixture>,
        IAsyncLifetime
{
    private const string Root = "/storage/catalog";

    private static StorageKey Key(string path) => new(StorageArea.Catalog, path);

    private sealed class Contexts(
        CatalogDatabaseFixture fixture,
        params IInterceptor[] interceptors
    ) : IDbContextFactory<CatalogDbContext>
    {
        public CatalogDbContext CreateDbContext()
        {
            using var db = fixture.CreateContext();
            return new(
                new DbContextOptionsBuilder<CatalogDbContext>()
                    .UseNpgsql(db.Database.GetConnectionString())
                    .AddInterceptors(interceptors)
                    .Options
            );
        }
    }

    private sealed class IntentFailure(bool afterSave) : SaveChangesInterceptor
    {
        private static bool IsIntent(DbContextEventData data) =>
            data.Context!.ChangeTracker.Entries<CatalogSynchronizationRecord>().Any();

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData data,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (!afterSave && IsIntent(data))
                throw new IOException("Сбой до сохранения намерения.");
            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData data,
            int result,
            CancellationToken cancellationToken = default
        )
        {
            if (afterSave && IsIntent(data))
                throw new IOException("Сбой после сохранения намерения.");
            return ValueTask.FromResult(result);
        }
    }

    private sealed class CommitFailure(bool afterCommit, bool cancel, CancellationTokenSource stop)
        : DbTransactionInterceptor
    {
        private void Fail()
        {
            if (cancel)
            {
                stop.Cancel();
                stop.Token.ThrowIfCancellationRequested();
            }
            throw new IOException("Сбой на границе Commit проекции.");
        }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData data,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            if (!afterCommit)
                Fail();
            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData data,
            CancellationToken cancellationToken = default
        )
        {
            if (afterCommit)
                Fail();
            return Task.CompletedTask;
        }
    }

    public Task InitializeAsync() => Clear();

    public Task DisposeAsync() => Clear();

    private async Task Clear()
    {
        await using var db = fixture.CreateContext();
        await db.Database.ExecuteSqlRawAsync(
            "TRUNCATE catalog.\"SynchronizationRuns\", catalog.\"NameChanges\", catalog.\"EmptyTagDeletions\", catalog.\"IdentityCreations\", catalog.\"ValidationSettings\", catalog.\"Products\", catalog.\"Candidates\", catalog.\"PrimaryTags\", catalog.\"Categories\", catalog.\"Formats\" CASCADE"
        );
    }

    private static async Task Populate(FakeStorage storage)
    {
        using var content = new MemoryStream(new byte[] { 3, 7, 42 });
        await storage.CreateAsync(Key("Тег/45к Товар/card.pdf"), content, 3);
    }

    private async Task<CatalogSynchronizationRecord[]> Runs()
    {
        await using var db = fixture.CreateContext();
        return await db.SynchronizationRuns.AsNoTracking().OrderBy(r => r.StartedAt).ToArrayAsync();
    }

    private async Task RetryAndAssert(FakeStorage storage, Guid? previousId = null)
    {
        var result = await new CatalogSynchronizationRunner(
            storage,
            new Contexts(fixture)
        ).RunAsync(Root);
        var product = Assert.Single(result.Products).Source;
        if (previousId is not null)
            Assert.Equal(previousId, product.ClaimedProductId);
        await using var bytes = await storage.OpenReadAsync(Key("Тег/45к Товар/card.pdf"));
        using var copy = new MemoryStream();
        await bytes.CopyToAsync(copy);
        Assert.Equal(new byte[] { 3, 7, 42 }, copy.ToArray());
        var runs = await Runs();
        Assert.All(runs, r => Assert.NotNull(r.ReconciledAt));
        Assert.NotNull(runs[^1].CompletedAt);
        Assert.Equal(runs[^1].CompletedAt, runs[^1].ReconciledAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConsecutiveFailuresAcrossAllFileStepsAndProjectionPreserveOneIdentity(
        bool cancel
    )
    {
        await using var db = fixture.CreateContext();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await CatalogValidationSettings.SaveAsync(db, new(), autoNormalizeNames: true);
            await tx.CommitAsync();
        }
        StorageFaultPoint? failure = null;
        var mutations = 0;
        CancellationTokenSource? stop = null;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (
                    point
                    is StorageFaultPoint.BeforeRename
                        or StorageFaultPoint.BeforeCreate
                        or StorageFaultPoint.BeforeDeleteDirectory
                )
                    mutations++;
                if (point != failure)
                    return;
                if (cancel)
                {
                    stop!.Cancel();
                    stop.Token.ThrowIfCancellationRequested();
                }
                throw new IOException("Последовательный сбой составной сверки.");
            }
        );
        await Populate(storage);
        await storage.CreateDirectoryAsync(Key("Пустой"));
        foreach (
            var point in new[]
            {
                StorageFaultPoint.AfterRename,
                StorageFaultPoint.AfterCreate,
                StorageFaultPoint.AfterDeleteDirectory,
            }
        )
        {
            failure = point;
            using var attemptStop = new CancellationTokenSource();
            stop = attemptStop;
            var runner = new CatalogSynchronizationRunner(storage, new Contexts(fixture));
            if (cancel)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    runner.RunAsync(Root, cancellationToken: attemptStop.Token)
                );
            else
                await Assert.ThrowsAsync<IOException>(() => runner.RunAsync(Root));
            Assert.Empty(await db.Products.AsNoTracking().ToArrayAsync());
            Assert.All(
                await Runs(),
                run =>
                {
                    Assert.Null(run.CompletedAt);
                    Assert.Null(run.ReconciledAt);
                }
            );
        }
        var identity = await db.IdentityCreations.AsNoTracking().SingleAsync();
        Assert.NotNull(identity.AppliedAt);
        Assert.Null((await db.EmptyTagDeletions.AsNoTracking().SingleAsync()).CompletedAt);
        Assert.Null(await storage.GetMetadataAsync(Key("пустой")));
        failure = null;
        var mutationsBeforeRetry = mutations;
        using var commitStop = new CancellationTokenSource();
        var failedProjection = new CatalogSynchronizationRunner(
            storage,
            new Contexts(fixture, new CommitFailure(false, cancel, commitStop))
        );
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                failedProjection.RunAsync(Root, cancellationToken: commitStop.Token)
            );
        else
            await Assert.ThrowsAsync<IOException>(() => failedProjection.RunAsync(Root));
        Assert.Empty(await db.Products.AsNoTracking().ToArrayAsync());
        // The unacknowledged deletion is retried once against the already absent tag.
        Assert.Equal(mutationsBeforeRetry + 1, mutations);
        var mutationsAfterRecovery = mutations;
        var pending = await Runs();
        Assert.Equal(4, pending.Length);
        Assert.All(pending, run => Assert.Null(run.ReconciledAt));

        await RetryAndAssert(storage, identity.ProductId);
        Assert.Equal(identity.ProductId, (await db.Products.AsNoTracking().SingleAsync()).Id);
        Assert.Equal(
            "тег/45к товар/card.pdf",
            (await storage.GetMetadataAsync(Key("Тег/45к Товар/card.pdf")))!.Key.Path
        );
        Assert.Single(await db.IdentityCreations.AsNoTracking().ToArrayAsync());
        Assert.NotNull((await db.EmptyTagDeletions.AsNoTracking().SingleAsync()).CompletedAt);
        Assert.All(
            await db.NameChanges.AsNoTracking().ToArrayAsync(),
            p => Assert.NotNull(p.CompletedAt)
        );
        Assert.All(
            (await Runs()).Where(run => pending.Any(p => p.Id == run.Id)),
            run => Assert.Null(run.CompletedAt)
        );
        // A second complete scan must not replay any completed file step.
        await RetryAndAssert(storage, identity.ProductId);
        Assert.Equal(mutationsAfterRecovery, mutations);
        Assert.Equal(6, (await Runs()).Length);
        Assert.Equal(2, (await Runs()).Count(run => run.CompletedAt is not null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IntentCommitFailurePreventsFileMutationsAndFreshRetryWorks(bool afterSave)
    {
        var mutations = 0;
        var armed = false;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (
                    armed
                    && point
                        is StorageFaultPoint.BeforeCreate
                            or StorageFaultPoint.BeforeRename
                            or StorageFaultPoint.BeforeDeleteDirectory
                )
                    mutations++;
            }
        );
        await Populate(storage);
        armed = true;
        await Assert.ThrowsAsync<IOException>(() =>
            new CatalogSynchronizationRunner(
                storage,
                new Contexts(fixture, new IntentFailure(afterSave))
            ).RunAsync(Root)
        );
        Assert.Equal(0, mutations);
        Assert.Equal(afterSave ? 1 : 0, (await Runs()).Length);
        await RetryAndAssert(storage);
        if (afterSave)
            Assert.Null((await Runs())[0].CompletedAt);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task FileFailurePreservesIntentAndRetryReconcilesWithoutFalseSuccess(
        bool afterWrite,
        bool cancel
    )
    {
        using var stop = new CancellationTokenSource();
        var armed = false;
        var observed = false;
        var storage = new FakeStorage(
            fault: (point, key) =>
            {
                if (!armed || !key.Path.EndsWith(".typoerp.json"))
                    return;
                if (point == StorageFaultPoint.BeforeCreate)
                {
                    using var db = fixture.CreateContext();
                    var run = db.SynchronizationRuns.Single();
                    Assert.Null(run.CompletedAt);
                    Assert.Null(run.ReconciledAt);
                    Assert.Equal(Root, run.CatalogRoot);
                    Assert.Contains("NameLimits", run.ValidationJson);
                    observed = true;
                }
                if (
                    point
                    != (afterWrite ? StorageFaultPoint.AfterCreate : StorageFaultPoint.BeforeCreate)
                )
                    return;
                if (cancel)
                {
                    stop.Cancel();
                    stop.Token.ThrowIfCancellationRequested();
                }
                throw new IOException("Сбой создания идентичности.");
            }
        );
        await Populate(storage);
        armed = true;
        var runner = new CatalogSynchronizationRunner(storage, new Contexts(fixture));
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                runner.RunAsync(Root, cancellationToken: stop.Token)
            );
        else
            await Assert.ThrowsAsync<IOException>(() => runner.RunAsync(Root));
        Assert.True(observed);
        Assert.Null(Assert.Single(await Runs()).ReconciledAt);
        await using var db = fixture.CreateContext();
        var id = (await db.IdentityCreations.SingleAsync()).ProductId;
        armed = false;
        await RetryAndAssert(storage, id);
        Assert.Null((await Runs())[0].CompletedAt);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ProjectionAndCompletionCommitTogetherEvenWhenAcknowledgementFails(
        bool afterCommit,
        bool cancel
    )
    {
        await using var seed = fixture.CreateContext();
        var pending = new CatalogSynchronizationRecord { CatalogRoot = Root };
        seed.Add(pending);
        await seed.SaveChangesAsync();
        var storage = new FakeStorage();
        await Populate(storage);
        using var stop = new CancellationTokenSource();
        var runner = new CatalogSynchronizationRunner(
            storage,
            new Contexts(fixture, new CommitFailure(afterCommit, cancel, stop))
        );
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                runner.RunAsync(Root, cancellationToken: stop.Token)
            );
        else
            await Assert.ThrowsAsync<IOException>(() => runner.RunAsync(Root));
        var attempts = await Runs();
        var old = attempts.Single(r => r.Id == pending.Id);
        Assert.Null(old.CompletedAt);
        Assert.Equal(afterCommit, old.ReconciledAt is not null);
        var run = attempts.Single(r => r.Id != pending.Id);
        Assert.Equal(afterCommit, run.CompletedAt is not null);
        Assert.Equal(afterCommit, run.ReconciledAt is not null);
        await using var db = fixture.CreateContext();
        Assert.Equal(afterCommit ? 1 : 0, await db.Products.CountAsync());
        var id = (await db.IdentityCreations.SingleAsync()).ProductId;
        await RetryAndAssert(storage, id);
        Assert.Equal(
            afterCommit,
            (await Runs()).Single(r => r.Id == run.Id).CompletedAt is not null
        );
        Assert.Null((await Runs()).Single(r => r.Id == pending.Id).CompletedAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedRootBlocksPendingBeforeStorageButDoesNotReplayHistory(bool reconciled)
    {
        await using var db = fixture.CreateContext();
        var old = new CatalogSynchronizationRecord
        {
            CatalogRoot = "/old",
            ReconciledAt = reconciled ? DateTimeOffset.UtcNow : null,
        };
        db.Add(old);
        await db.SaveChangesAsync();
        var reads = 0;
        var storage = new FakeStorage(fault: (_, _) => reads++);
        var runner = new CatalogSynchronizationRunner(storage, new Contexts(fixture));
        if (reconciled)
            await runner.RunAsync(Root);
        else
        {
            await Assert.ThrowsAsync<IOException>(() => runner.RunAsync(Root));
            Assert.Equal(0, reads);
            Assert.Single(await Runs());
        }
        Assert.Null((await Runs())[0].CompletedAt);
    }

    [Fact]
    public async Task IntentStoresEffectiveOptionsWhileRetryUsesCurrentSettings()
    {
        await using var db = fixture.CreateContext();
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await CatalogValidationSettings.SaveAsync(
                db,
                new() { ImageExtensions = ["png"] },
                autoNormalizeNames: true
            );
            await transaction.CommitAsync();
        }
        var storage = new FakeStorage();
        await Populate(storage);
        await new CatalogSynchronizationRunner(storage, new Contexts(fixture)).RunAsync(
            Root,
            new() { ImageExtensions = ["jpeg"] }
        );
        var first = Assert.Single(await Runs());
        Assert.True(first.AutoNormalizeNames);
        using var json = System.Text.Json.JsonDocument.Parse(first.ValidationJson);
        Assert.Equal("jpeg", json.RootElement.GetProperty("ImageExtensions")[0].GetString());
        await new CatalogSynchronizationRunner(storage, new Contexts(fixture)).RunAsync(Root);
        using var next = System.Text.Json.JsonDocument.Parse((await Runs())[^1].ValidationJson);
        Assert.Equal("png", next.RootElement.GetProperty("ImageExtensions")[0].GetString());
        Assert.NotNull((await Runs())[0].CompletedAt);
    }

    [Fact]
    public async Task FullEmptyScanReconcilesAllPendingAndCompletedHistoryRemainsUnchanged()
    {
        await using var db = fixture.CreateContext();
        var completedAt = DateTimeOffset.UtcNow.AddDays(-1);
        var history = new CatalogSynchronizationRecord
        {
            CatalogRoot = Root,
            CompletedAt = completedAt,
            ReconciledAt = completedAt,
        };
        db.Add(history);
        for (var i = 0; i < 140; i++)
            db.Add(new CatalogSynchronizationRecord { CatalogRoot = Root });
        await db.SaveChangesAsync();
        await new CatalogSynchronizationRunner(new FakeStorage(), new Contexts(fixture)).RunAsync(
            Root
        );
        var runs = await Runs();
        Assert.Equal(142, runs.Length);
        Assert.All(runs, r => Assert.NotNull(r.ReconciledAt));
        Assert.Equal(2, runs.Count(r => r.CompletedAt is not null));
        Assert.Equal(
            completedAt.ToUnixTimeMilliseconds(),
            runs.Single(r => r.Id == history.Id).CompletedAt!.Value.ToUnixTimeMilliseconds()
        );
    }
}
