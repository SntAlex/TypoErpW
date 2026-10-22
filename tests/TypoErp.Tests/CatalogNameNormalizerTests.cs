using System.Runtime.CompilerServices;
using System.Text;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;
using TypoErp.Domain.Catalog.Names;
using TypoErp.Infrastructure.Storage;

namespace TypoErp.Tests;

public sealed class CatalogNameNormalizerTests
{
    private static StorageKey Key(string path, StorageArea area = StorageArea.Catalog) =>
        new(area, path);

    private static async Task Write(
        IStorage storage,
        string path,
        string text = "данные",
        StorageArea area = StorageArea.Catalog
    )
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        await storage.CreateAsync(Key(path, area), stream, stream.Length);
    }

    private static async Task<string> Read(
        IStorage storage,
        string path,
        StorageArea area = StorageArea.Catalog
    )
    {
        await using var stream = await storage.OpenReadAsync(Key(path, area));
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    [Fact]
    public async Task NormalizesWholeTreeAndPreservesIdentityContentsAndMetadata()
    {
        var writes = 0;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (point == StorageFaultPoint.BeforeRename)
                    writes++;
            }
        );
        var id = Guid.NewGuid();
        var identity = $$"""{"schemaVersion":1,"productId":"{{id}}"}""";
        await Write(storage, "МоЙ   Тег/45К  ТОВАР/.TYPOERP.JSON", identity);
        await Write(storage, "МоЙ   Тег/45К  ТОВАР/CARD_e\u0301.PDF");
        await Write(storage, "МоЙ   Тег/45К  ТОВАР/ВЛОЖЕННЫЙ/ФАЙЛ.bin");
        await storage.CreateDirectoryAsync(Key("МоЙ   Тег/45К  ТОВАР/ПУСТОЙ"));
        await Write(storage, "Не  Менять/ФАЙЛ.txt", "корзина", StorageArea.Trash);
        var before = await new CatalogScanner(storage).ScanAsync();
        var normalizer = new CatalogNameNormalizer(storage);
        var after = await normalizer.NormalizeAsync("/storage/catalog", true);
        Assert.Equal(before.Entries.Count, after.Entries.Count);
        foreach (var entry in before.Entries)
        {
            var expected = entry with { Key = Key(entry.Key.NormalizedPath) };
            Assert.Contains(expected, after.Entries);
        }
        Assert.Equal(id, Assert.Single(after.Products).ClaimedProductId);
        Assert.Equal(identity, await Read(storage, "мой тег/45к товар/.typoerp.json"));
        Assert.Equal("данные", await Read(storage, "мой тег/45к товар/card_é.pdf"));
        Assert.Equal("данные", await Read(storage, "мой тег/45к товар/вложенный/файл.bin"));
        Assert.Equal("корзина", await Read(storage, "Не  Менять/ФАЙЛ.txt", StorageArea.Trash));
        Assert.DoesNotContain(
            after.Issues,
            issue => issue.Code.StartsWith("Normalization", StringComparison.Ordinal)
        );
        var firstWrites = writes;
        Assert.True(firstWrites > 0);
        var repeat = await normalizer.NormalizeAsync("/storage/catalog", true);
        Assert.Equal(after.Entries, repeat.Entries);
        Assert.Equal(firstWrites, writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisabledOrAlreadyNormalizedDoesNotWrite(bool enabled)
    {
        var armed = false;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (armed && point == StorageFaultPoint.BeforeRename)
                    throw new InvalidOperationException();
            }
        );
        await Write(storage, enabled ? "тег/товар/card.pdf" : "ТЕГ/ТОВАР/CARD.PDF");
        var before = await new CatalogScanner(storage).ScanAsync();
        armed = true;
        var after = await new CatalogNameNormalizer(storage).NormalizeAsync("/catalog", enabled);
        Assert.Equal(before.Entries, after.Entries);
    }

    [Theory]
    [InlineData(StorageFaultPoint.Enumerate)]
    [InlineData(StorageFaultPoint.EnumerateEntry)]
    [InlineData(StorageFaultPoint.OpenRead)]
    [InlineData(StorageFaultPoint.ReadChunk)]
    public async Task FailedInitialScanNeverWrites(StorageFaultPoint failure)
    {
        var armed = false;
        var writes = 0;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (!armed)
                    return;
                if (point == StorageFaultPoint.BeforeRename)
                    writes++;
                if (point == failure)
                    throw new IOException("Сбой чтения.");
            }
        );
        await Write(storage, "ТЕГ/ТОВАР/.TYPOERP.JSON", "broken");
        armed = true;
        await Assert.ThrowsAsync<IOException>(() =>
            new CatalogNameNormalizer(storage).NormalizeAsync("/catalog", true)
        );
        Assert.Equal(0, writes);
    }

    [Theory]
    [InlineData(StorageFaultPoint.BeforeRename)]
    [InlineData(StorageFaultPoint.AfterRename)]
    public async Task RetryAfterPartialFailureReadsActualTree(StorageFaultPoint failure)
    {
        var armed = false;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (armed && point == failure)
                    throw new IOException("Сбой переименования.");
            }
        );
        await Write(storage, "ТЕГ/ТОВАР/CARD.PDF");
        armed = true;
        var normalizer = new CatalogNameNormalizer(storage);
        await Assert.ThrowsAsync<IOException>(() => normalizer.NormalizeAsync("/catalog", true));
        armed = false;
        var after = await normalizer.NormalizeAsync("/catalog", true);
        Assert.All(after.Entries, entry => Assert.Equal(entry.Key.NormalizedPath, entry.Key.Path));
        Assert.Equal("данные", await Read(storage, "тег/товар/card.pdf"));
    }

    [Fact]
    public async Task FailedFinalScanDoesNotReturnSuccessAndRetrySucceeds()
    {
        var renamed = false;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (point == StorageFaultPoint.AfterRename)
                    renamed = true;
                if (renamed && point == StorageFaultPoint.Enumerate)
                    throw new IOException("Сбой повторного обхода.");
            }
        );
        await Write(storage, "ТЕГ/ТОВАР/CARD.PDF");
        var normalizer = new CatalogNameNormalizer(storage);
        await Assert.ThrowsAsync<IOException>(() => normalizer.NormalizeAsync("/catalog", true));
        renamed = false;
        var after = await normalizer.NormalizeAsync("/catalog", true);
        Assert.Equal(3, after.Entries.Count);
        Assert.Equal("данные", await Read(storage, "тег/товар/card.pdf"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationPropagatesAndRetryIsSafe(bool duringRename)
    {
        using var cancellation = new CancellationTokenSource();
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (duringRename && point == StorageFaultPoint.AfterRename)
                    cancellation.Cancel();
            }
        );
        await Write(storage, "ТЕГ/ТОВАР/CARD.PDF");
        if (!duringRename)
            cancellation.Cancel();
        var normalizer = new CatalogNameNormalizer(storage);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            normalizer.NormalizeAsync("/catalog", true, cancellationToken: cancellation.Token)
        );
        var after = await normalizer.NormalizeAsync("/catalog", true);
        Assert.All(after.Entries, entry => Assert.Equal(entry.Key.NormalizedPath, entry.Key.Path));
    }

    [Theory]
    [InlineData("characters")]
    [InlineData("bytes")]
    [InlineData("path")]
    [InlineData("pathBytes")]
    public async Task UnsafeTargetsStayAvailableWithDiagnostic(string limit)
    {
        var storage = new FakeStorage();
        await Write(storage, "ТЕГ/ТОВАР/ДЛИННЫЙ.PDF");
        var limits = limit switch
        {
            "characters" => new NameLimits { MaxComponentCharacters = 5 },
            "bytes" => new NameLimits { MaxComponentUtf8Bytes = 10 },
            "path" => new NameLimits { MaxPathCharacters = 25 },
            _ => new NameLimits { MaxPathUtf8Bytes = 35 },
        };
        var after = await new CatalogNameNormalizer(storage).NormalizeAsync(
            "/storage/catalog",
            true,
            limits
        );
        Assert.Contains(
            after.Issues,
            issue => issue.Code.StartsWith("Normalization", StringComparison.Ordinal)
        );
        Assert.Contains(
            after.Entries,
            entry => entry.Key.Path.EndsWith("ДЛИННЫЙ.PDF", StringComparison.Ordinal)
        );
        Assert.Equal("данные", await Read(storage, "ТЕГ/ТОВАР/ДЛИННЫЙ.PDF"));
    }

    [Theory]
    [InlineData("ТЕГ", "тег")]
    [InlineData("ТЕГ/ТОВАР", "ТЕГ/товар")]
    [InlineData("ТЕГ/ТОВАР/CARD.PDF", "ТЕГ/ТОВАР/card.pdf")]
    public async Task AmbiguousPathsAndDescendantsAreNotRenamed(string original, string duplicate)
    {
        var storage = new FakeStorage();
        await Write(storage, "ТЕГ/ТОВАР/CARD.PDF");
        await Write(storage, "ДРУГОЙ/ТОВАР/FILE.PDF");
        var metadata = (await storage.GetMetadataAsync(Key(original)))!;
        var source = new DuplicateObservationStorage(
            storage,
            metadata with
            {
                Key = Key(duplicate),
            },
            Key(original).NormalizedPath
        );
        var after = await new CatalogNameNormalizer(source).NormalizeAsync("/catalog", true);
        Assert.Contains(after.Issues, issue => issue.Code == "NormalizationCollision");
        Assert.Contains(after.Entries, entry => entry.Key.Path == "другой/товар/file.pdf");
        Assert.Equal("данные", await Read(storage, "ТЕГ/ТОВАР/CARD.PDF"));
    }

    [Fact]
    public async Task ParentRenameCannotGrowUnchangedDescendantBeyondPathByteLimit()
    {
        var storage = new FakeStorage();
        await Write(storage, "Ⱥ/a.bin");
        var before = await new CatalogScanner(storage).ScanAsync();
        var maximum = Encoding.UTF8.GetByteCount("/catalog/Ⱥ/a.bin");
        var after = await new CatalogNameNormalizer(storage).NormalizeAsync(
            "/catalog",
            true,
            new NameLimits { MaxPathUtf8Bytes = maximum }
        );
        Assert.Equal(before.Entries, after.Entries);
        Assert.Contains(after.Issues, issue => issue.Code == "NormalizationPathBytes");
        Assert.Equal("данные", await Read(storage, "Ⱥ/a.bin"));
    }

    // Simulates an adapter capable of observing two physical names with the same key.
    private sealed class DuplicateObservationStorage(
        IStorage inner,
        StorageEntry duplicate,
        string ambiguousPath
    ) : IStorage
    {
        public async IAsyncEnumerable<StorageEntry> EnumerateAsync(
            StorageKey prefix,
            [EnumeratorCancellation] CancellationToken cancellationToken = default
        )
        {
            await foreach (var entry in inner.EnumerateAsync(prefix, cancellationToken))
                yield return entry;
            yield return duplicate;
        }

        public ValueTask RenameAsync(
            StorageKey source,
            string newName,
            CancellationToken cancellationToken = default
        )
        {
            Assert.False(
                source.NormalizedPath == ambiguousPath
                    || source.NormalizedPath.StartsWith(
                        ambiguousPath + "/",
                        StringComparison.Ordinal
                    )
            );
            return inner.RenameAsync(source, newName, cancellationToken);
        }

        public ValueTask<StorageEntry?> GetMetadataAsync(
            StorageKey key,
            CancellationToken cancellationToken = default
        ) => inner.GetMetadataAsync(key, cancellationToken);

        public ValueTask<Stream> OpenReadAsync(
            StorageKey key,
            CancellationToken cancellationToken = default
        ) => inner.OpenReadAsync(key, cancellationToken);

        public ValueTask CreateAsync(
            StorageKey key,
            Stream source,
            long maxBytes,
            CancellationToken cancellationToken = default
        ) => inner.CreateAsync(key, source, maxBytes, cancellationToken);

        public ValueTask CreateDirectoryAsync(
            StorageKey key,
            CancellationToken cancellationToken = default
        ) => inner.CreateDirectoryAsync(key, cancellationToken);

        public ValueTask<bool> DeleteDirectoryIfEmptyAsync(
            StorageKey key,
            CancellationToken cancellationToken = default
        ) => inner.DeleteDirectoryIfEmptyAsync(key, cancellationToken);

        public ValueTask DeleteAsync(
            StorageKey key,
            CancellationToken cancellationToken = default
        ) => inner.DeleteAsync(key, cancellationToken);
    }
}
