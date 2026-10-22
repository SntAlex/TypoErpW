using Microsoft.EntityFrameworkCore;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;
using TypoErp.Infrastructure.Catalog;
using TypoErp.Infrastructure.Storage;

namespace TypoErp.Tests;

public sealed partial class CatalogInitialVerificationRunnerTests
{
    private static async Task RunWithProgress(
        CatalogInitialVerificationRunner runner,
        bool full,
        Action<CatalogVerificationRunProgress> progress,
        CancellationToken cancellationToken = default
    )
    {
        if (full)
            await runner.RunFullAsync(cancellationToken, progress);
        else
            await runner.RunAsync(cancellationToken, progress);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 130)]
    [InlineData(true, 130)]
    public async Task RunProgressCountsCommittedReadsAndVerifiedSkipsAcrossPages(
        bool full,
        int count
    )
    {
        var reads = 0;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (point == StorageFaultPoint.OpenRead)
                    reads++;
            }
        );
        await Seed(storage, count);
        // First pass seeds checkpoints, second distinguishes skips from forced reads.
        await Runner(storage).RunAsync();
        reads = 0;
        var checkpoints = new List<CatalogVerificationRunProgress>();
        await RunWithProgress(
            Runner(storage),
            full,
            checkpoint =>
            {
                checkpoints.Add(checkpoint);
                Assert.Equal(full ? checkpoint.ProcessedFiles : 0, reads);
            }
        );
        Assert.Equal(count + 1, checkpoints.Count);
        for (var i = 0; i <= count; i++)
        {
            Assert.Equal(new(count, i, full ? i : 0), checkpoints[i]);
            Assert.Equal(full ? 0 : i, checkpoints[i].SkippedFiles);
        }
        // A fresh invocation has its own counters even when reusing the runner.
        var next = new List<CatalogVerificationRunProgress>();
        await RunWithProgress(Runner(storage), full, next.Add);
        Assert.Equal(checkpoints, next);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RunProgressNeverReportsRolledBackFile(bool full, bool cancel)
    {
        using var stop = new CancellationTokenSource();
        var storage = new FakeStorage();
        await Seed(storage, 3);
        var checkpoints = new List<CatalogVerificationRunProgress>();
        var error = await Record.ExceptionAsync(() =>
            RunWithProgress(
                Runner(storage, new SaveFailure(cancel, stop)),
                full,
                checkpoint =>
                {
                    checkpoints.Add(checkpoint);
                    // A different context sees only committed results at every callback.
                    using var reader = fixture.CreateContext();
                    Assert.Equal(
                        checkpoint.CheckedFiles,
                        reader.ProductFiles.Count(f => f.HashTrust == HashTrustState.Verified)
                    );
                },
                stop.Token
            )
        );
        if (cancel)
            Assert.IsAssignableFrom<OperationCanceledException>(error);
        else
            Assert.IsType<IOException>(error);
        Assert.Equal(
            new[] { new CatalogVerificationRunProgress(3, 0, 0), new(3, 1, 1) },
            checkpoints
        );
        var resumed = new List<CatalogVerificationRunProgress>();
        await RunWithProgress(Runner(storage), false, resumed.Add);
        Assert.Equal(new(3, 0, 0), resumed[0]);
        Assert.Equal(new(3, 3, 2), resumed[^1]);
        Assert.Equal(1, resumed[^1].SkippedFiles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunProgressObserverFailurePreservesCommitAndStopsFurtherIO(bool full)
    {
        var reads = 0;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (point == StorageFaultPoint.OpenRead)
                    reads++;
            }
        );
        await Seed(storage, 3);
        await Assert.ThrowsAsync<IOException>(() =>
            RunWithProgress(
                Runner(storage),
                full,
                checkpoint =>
                {
                    if (checkpoint.ProcessedFiles == 1)
                        throw new IOException("Ошибка получателя прогресса.");
                }
            )
        );
        Assert.Equal(1, reads);
        Assert.Equal(new(3, 1), await Runner(storage).GetProgressAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunProgressCancellationAtCheckpointDoesNotProcessNextFile(bool full)
    {
        using var stop = new CancellationTokenSource();
        var storage = new FakeStorage();
        await Seed(storage, 3);
        var checkpoints = new List<CatalogVerificationRunProgress>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RunWithProgress(
                Runner(storage),
                full,
                checkpoint =>
                {
                    checkpoints.Add(checkpoint);
                    if (checkpoint.ProcessedFiles == 1)
                        stop.Cancel();
                },
                stop.Token
            )
        );
        Assert.Equal(2, checkpoints.Count);
        Assert.Equal(new(3, 1, 1), checkpoints[^1]);
        Assert.Equal(new(3, 1), await Runner(storage).GetProgressAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunProgressCancelledBeforeStartDoesNotNotify(bool full)
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        var storage = new FakeStorage(
            fault: (_, _) => Assert.Fail("IStorage вызван после отмены.")
        );
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RunWithProgress(
                Runner(storage),
                full,
                _ => Assert.Fail("Прогресс опубликован после отмены."),
                stop.Token
            )
        );
    }
}
