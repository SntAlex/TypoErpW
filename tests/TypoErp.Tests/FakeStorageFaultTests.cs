using TypoErp.Application.Storage;
using TypoErp.Infrastructure.Storage;

namespace TypoErp.Tests;

public sealed class FakeStorageFaultTests
{
    private static StorageKey Key(string path = "file") => new(StorageArea.Catalog, path);

    private static async Task Write(IStorage storage, string path = "file", int size = 4)
    {
        using var source = new MemoryStream(new byte[size]);
        await storage.CreateAsync(Key(path), source, size);
    }

    [Theory]
    [InlineData(StorageFaultPoint.BeforeRename, false)]
    [InlineData(StorageFaultPoint.AfterRename, true)]
    public async Task RenameFailureRequiresInspectingActualTree(
        StorageFaultPoint point,
        bool applied
    )
    {
        var storage = new FakeStorage(
            fault: (current, _) =>
            {
                if (current == point)
                    throw new IOException("Сбой переименования.");
            }
        );
        await Write(storage, "Тег/Товар/.typoerp.json");
        await storage.CreateDirectoryAsync(Key("Тег/Товар/Пустой"));
        await Assert.ThrowsAsync<IOException>(async () =>
            await storage.RenameAsync(Key("тег/товар"), "новый")
        );
        var actual = applied ? "Тег/новый" : "Тег/Товар";
        Assert.NotNull(await storage.GetMetadataAsync(Key(actual + "/.typoerp.json")));
        Assert.NotNull(await storage.GetMetadataAsync(Key(actual + "/Пустой")));
        Assert.Null(await storage.GetMetadataAsync(Key(applied ? "Тег/Товар" : "Тег/новый")));
    }

    [Fact]
    public async Task CancellationAtRenameBoundaryDoesNotPublishChange()
    {
        using var cts = new CancellationTokenSource();
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (point == StorageFaultPoint.BeforeRename)
                    cts.Cancel();
            }
        );
        await Write(storage, "тег/товар/файл");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await storage.RenameAsync(Key("тег/товар"), "новый", cts.Token)
        );
        Assert.NotNull(await storage.GetMetadataAsync(Key("тег/товар/файл")));
        Assert.Null(await storage.GetMetadataAsync(Key("тег/новый")));
    }

    [Fact]
    public async Task ConcurrentRenamesCannotOverwriteWinner()
    {
        var storage = new FakeStorage();
        for (var index = 0; index < 10; index++)
            await Write(storage, "source" + index);
        var outcomes = await Task.WhenAll(
            Enumerable
                .Range(0, 10)
                .Select(index =>
                    Task.Run(async () =>
                    {
                        try
                        {
                            await storage.RenameAsync(Key("source" + index), "TARGET");
                            return true;
                        }
                        catch (IOException)
                        {
                            return false;
                        }
                    })
                )
        );
        Assert.Single(outcomes, success => success);
        var entries = new List<StorageEntry>();
        await foreach (var entry in storage.EnumerateAsync(Key("")))
            entries.Add(entry);
        Assert.Equal(10, entries.Count);
        Assert.Single(entries, entry => entry.Key.Path == "TARGET");
    }

    [Fact]
    public async Task RenameDoesNotCopyContentOrConsumeAdditionalCapacity()
    {
        var storage = new FakeStorage(maxFileBytes: 4, maxTotalBytes: 4);
        await Write(storage);
        await using var openedBeforeRename = await storage.OpenReadAsync(Key());
        await storage.RenameAsync(Key(), "новый");
        Assert.Equal(4, openedBeforeRename.Length);
        Assert.Equal(0, openedBeforeRename.ReadByte());
        await Assert.ThrowsAsync<IOException>(() => Write(storage, "other"));
        await storage.DeleteAsync(Key("новый"));
        await Write(storage, "other");
    }

    [Theory]
    [InlineData(StorageFaultPoint.BeforeCreate, false)]
    [InlineData(StorageFaultPoint.WriteChunk, false)]
    [InlineData(StorageFaultPoint.AfterCreate, true)]
    public async Task FailedCreateReportsErrorAndExposesActualState(
        StorageFaultPoint point,
        bool committed
    )
    {
        var storage = new FakeStorage(
            fault: (current, _) =>
            {
                if (current == point)
                    throw new IOException("Сбой записи.");
            }
        );
        await Assert.ThrowsAsync<IOException>(() => Write(storage));
        Assert.Equal(committed, await storage.GetMetadataAsync(Key()) is not null);
    }

    [Theory]
    [InlineData(StorageFaultPoint.BeforeDelete, true)]
    [InlineData(StorageFaultPoint.AfterDelete, false)]
    public async Task FailedDeleteReportsWhetherChangeHappened(
        StorageFaultPoint point,
        bool remains
    )
    {
        var storage = new FakeStorage(
            fault: (current, _) =>
            {
                if (current == point)
                    throw new IOException("Сбой удаления.");
            }
        );
        await Write(storage);
        await Assert.ThrowsAsync<IOException>(async () => await storage.DeleteAsync(Key()));
        Assert.Equal(remains, await storage.GetMetadataAsync(Key()) is not null);
        if (!remains)
            await Write(storage); // Повторное создание после сверки состояния.
    }

    [Theory]
    [InlineData(StorageFaultPoint.BeforeCreateDirectory, false)]
    [InlineData(StorageFaultPoint.AfterCreateDirectory, true)]
    [InlineData(StorageFaultPoint.BeforeDeleteDirectory, true)]
    [InlineData(StorageFaultPoint.AfterDeleteDirectory, false)]
    public async Task DirectoryFaultsReportErrorsAcrossMutationBoundary(
        StorageFaultPoint point,
        bool remains
    )
    {
        var armed = false;
        var storage = new FakeStorage(
            fault: (current, _) =>
            {
                if (armed && current == point)
                    throw new IOException("Ошибка каталога.");
            }
        );
        var deleting =
            point
            is StorageFaultPoint.BeforeDeleteDirectory
                or StorageFaultPoint.AfterDeleteDirectory;
        if (deleting)
            await storage.CreateDirectoryAsync(Key("empty"));
        armed = true;
        await Assert.ThrowsAsync<IOException>(async () =>
        {
            if (deleting)
                await storage.DeleteDirectoryIfEmptyAsync(Key("empty"));
            else
                await storage.CreateDirectoryAsync(Key("empty"));
        });
        Assert.Equal(remains, await storage.GetMetadataAsync(Key("empty")) is not null);
    }

    [Theory]
    [InlineData(StorageFaultPoint.Enumerate)]
    [InlineData(StorageFaultPoint.Metadata)]
    [InlineData(StorageFaultPoint.OpenRead)]
    public async Task UnavailableStorageNeverLooksEmptyOrMissing(StorageFaultPoint point)
    {
        var storage = new FakeStorage(
            fault: (current, _) =>
            {
                if (current == point)
                    throw new IOException("Хранилище недоступно.");
            }
        );
        await Write(storage);
        await Assert.ThrowsAsync<IOException>(async () =>
        {
            if (point == StorageFaultPoint.Metadata)
                await storage.GetMetadataAsync(Key());
            else if (point == StorageFaultPoint.OpenRead)
                await storage.OpenReadAsync(Key());
            else
                await foreach (var entry in storage.EnumerateAsync(Key(""))) { }
        });
    }

    [Fact]
    public async Task PartialEnumerationFailsAfterPreviouslyReturnedEntry()
    {
        var count = 0;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (point == StorageFaultPoint.EnumerateEntry && ++count == 2)
                    throw new IOException("Неполный обход.");
            }
        );
        await Write(storage, "a");
        await Write(storage, "b");
        var seen = 0;
        await Assert.ThrowsAsync<IOException>(async () =>
        {
            await foreach (var entry in storage.EnumerateAsync(Key("")))
                seen++;
        });
        Assert.Equal(1, seen);
        Assert.NotNull(await storage.GetMetadataAsync(Key("b")));
    }

    [Fact]
    public async Task ReadAndWriteCanFailAfterFirstChunk()
    {
        var reads = 0;
        var writes = 0;
        var failWrite = false;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (point == StorageFaultPoint.ReadChunk && ++reads == 2)
                    throw new IOException("Ошибка чтения.");
                if (failWrite && point == StorageFaultPoint.WriteChunk && ++writes == 2)
                    throw new IOException("Ошибка записи.");
            }
        );
        await Write(storage, size: 200000);
        await using var input = await storage.OpenReadAsync(Key());
        var buffer = new byte[100];
        Assert.Equal(100, await input.ReadAsync(buffer));
        await Assert.ThrowsAsync<IOException>(async () =>
        {
            _ = await input.ReadAsync(buffer);
        });
        failWrite = true;
        await Assert.ThrowsAsync<IOException>(() => Write(storage, "other", 200000));
        Assert.Null(await storage.GetMetadataAsync(Key("other")));
        Assert.Equal(200000, (await storage.GetMetadataAsync(Key()))!.Length);
        failWrite = false;
        await Write(storage, "other");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyReadPropagatesFailureAfterPartialOutput(bool asynchronous)
    {
        var reads = 0;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (point == StorageFaultPoint.ReadChunk && ++reads == 2)
                    throw new IOException("Ошибка чтения.");
            }
        );
        await Write(storage, size: 200000);
        await using var source = await storage.OpenReadAsync(Key());
        using var destination = new MemoryStream();
        if (asynchronous)
            await Assert.ThrowsAsync<IOException>(() => source.CopyToAsync(destination, 100));
        else
            Assert.Throws<IOException>(() => source.CopyTo(destination, 100));
        Assert.Equal(100, destination.Length);
    }

    [Fact]
    public async Task CancellationDuringWriteDoesNotPublishFileAndAllowsRetry()
    {
        using var cts = new CancellationTokenSource();
        var chunks = 0;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (point == StorageFaultPoint.WriteChunk && ++chunks == 2)
                    cts.Cancel();
            }
        );
        using var source = new MemoryStream(new byte[200000]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await storage.CreateAsync(Key(), source, 200000, cts.Token)
        );
        Assert.Null(await storage.GetMetadataAsync(Key()));
        await Write(storage);
    }

    [Fact]
    public async Task RootCannotBeReadWrittenOrDeletedAsFile()
    {
        var storage = new FakeStorage();
        using var source = new MemoryStream();
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await storage.CreateAsync(Key(""), source, 0)
        );
        await Assert.ThrowsAsync<ArgumentException>(async () => await storage.DeleteAsync(Key("")));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await storage.OpenReadAsync(Key(""))
        );
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await storage.GetMetadataAsync(Key(""))
        );
    }

    [Fact]
    public async Task MemoryLimitsAreEnforcedAndDeleteReleasesCapacity()
    {
        var storage = new FakeStorage(maxFileBytes: 4, maxTotalBytes: 6);
        await Write(storage);
        await Assert.ThrowsAsync<IOException>(() => Write(storage, "oversized", 5));
        await Assert.ThrowsAsync<IOException>(() => Write(storage, "other"));
        Assert.Null(await storage.GetMetadataAsync(Key("other")));
        await storage.DeleteAsync(Key());
        await Write(storage, "other");
    }

    [Fact]
    public async Task ConcurrentCreatesHaveExactlyOneWinner()
    {
        var storage = new FakeStorage();
        var outcomes = await Task.WhenAll(
            Enumerable
                .Range(0, 10)
                .Select(_ =>
                    Task.Run(async () =>
                    {
                        try
                        {
                            await Write(storage);
                            return true;
                        }
                        catch (IOException)
                        {
                            return false;
                        }
                    })
                )
        );
        Assert.Single(outcomes, success => success);
        Assert.Equal(4, (await storage.GetMetadataAsync(Key()))!.Length);
    }
}
