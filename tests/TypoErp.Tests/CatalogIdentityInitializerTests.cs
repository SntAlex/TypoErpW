using System.Text;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;
using TypoErp.Infrastructure.Storage;

namespace TypoErp.Tests;

public sealed class CatalogIdentityInitializerTests
{
    private const string ProductPath = "Тег/45к Товар";
    private const string IdentityPath = ProductPath + "/.typoerp.json";

    private static StorageKey Key(string path) => new(StorageArea.Catalog, path);

    private static async Task Write(IStorage storage, string path, string text)
    {
        using var source = new MemoryStream(Encoding.UTF8.GetBytes(text));
        await storage.CreateAsync(Key(path), source, source.Length);
    }

    private static async Task<string> Read(IStorage storage, string path)
    {
        await using var stream = await storage.OpenReadAsync(Key(path));
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    [Fact]
    public async Task CreatesDistinctPersistentIdsAndReturnsActualFileMetadata()
    {
        var storage = new FakeStorage();
        await storage.CreateDirectoryAsync(Key(ProductPath));
        await Write(storage, "Другой/45к Второй/card_1.pdf", "содержимое");
        var initializer = new CatalogIdentityInitializer(storage);
        var snapshot = await initializer.InitializeAsync();
        Assert.Equal(2, snapshot.Products.Count);
        Assert.Equal(2, snapshot.Products.Select(p => p.ClaimedProductId).Distinct().Count());
        var contents = new Dictionary<string, string>();
        foreach (var product in snapshot.Products)
        {
            Assert.Equal(ProductIdentityState.Valid, product.IdentityState);
            Assert.NotNull(product.ClaimedProductId);
            Assert.NotEqual(Guid.Empty, product.ClaimedProductId);
            var path = product.Directory.Key.Path + "/.typoerp.json";
            var metadata = await storage.GetMetadataAsync(Key(path));
            Assert.Contains(metadata!, snapshot.Entries);
            Assert.Contains(metadata!, product.Entries);
            contents[path] = await Read(storage, path);
        }
        var repeated = await initializer.InitializeAsync();
        Assert.Equal(snapshot.Entries, repeated.Entries);
        Assert.Equal(
            snapshot.Products.Select(p => (p.Directory.Key, p.ClaimedProductId, p.IdentityState)),
            repeated.Products.Select(p => (p.Directory.Key, p.ClaimedProductId, p.IdentityState))
        );
        foreach (var (path, content) in contents)
            Assert.Equal(content, await Read(storage, path));
        Assert.Equal("содержимое", await Read(storage, "Другой/45к Второй/card_1.pdf"));
        Assert.Empty(snapshot.Issues);
    }

    [Fact]
    public async Task EmptyTagsAndUnknownFilesArePreservedWithoutCreatingProducts()
    {
        var armed = false;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (armed && point is StorageFaultPoint.BeforeCreate or StorageFaultPoint.OpenRead)
                    throw new InvalidOperationException("Неожиданное чтение или запись.");
            }
        );
        await storage.CreateDirectoryAsync(Key("Пустой"));
        await Write(storage, "Тег/неизвестный.txt", "не удалять");
        armed = true;
        var result = await new CatalogIdentityInitializer(storage).InitializeAsync();
        Assert.Empty(result.Products);
        Assert.Equal(3, result.Entries.Count);
        Assert.Equal("UnexpectedFile", Assert.Single(result.Issues).Code);
        armed = false;
        Assert.Equal("не удалять", await Read(storage, "Тег/неизвестный.txt"));
    }

    [Fact]
    public async Task LeavesValidInvalidDuplicateAndIdentityDirectoryUntouched()
    {
        var storage = new FakeStorage();
        var id = Guid.NewGuid();
        var duplicate = $$"""{"schemaVersion":1,"productId":"{{id}}","custom":true}""";
        await Write(storage, IdentityPath, duplicate);
        await Write(storage, "Тег/45к Дубль/.typoerp.json", duplicate);
        await Write(storage, "Тег/45к Ошибка/.TYPOERP.JSON", "broken");
        await storage.CreateDirectoryAsync(Key("Тег/45к Каталог/.typoerp.json"));
        await Write(
            storage,
            "Тег/45к Валидный/.typoerp.json",
            $$"""{"schemaVersion":1,"productId":"{{Guid.NewGuid()}}"}"""
        );
        var before = await new CatalogScanner(storage).ScanAsync();
        var after = await new CatalogIdentityInitializer(storage).InitializeAsync();
        Assert.Equal(before.Entries, after.Entries);
        Assert.Equal(before.Issues, after.Issues);
        Assert.Equal(
            before.Products.Select(p => (p.IdentityState, p.ClaimedProductId)),
            after.Products.Select(p => (p.IdentityState, p.ClaimedProductId))
        );
        Assert.Equal(duplicate, await Read(storage, IdentityPath));
        Assert.Equal("broken", await Read(storage, "Тег/45к Ошибка/.TYPOERP.JSON"));
    }

    [Theory]
    [InlineData(StorageFaultPoint.Enumerate)]
    [InlineData(StorageFaultPoint.EnumerateEntry)]
    [InlineData(StorageFaultPoint.OpenRead)]
    [InlineData(StorageFaultPoint.ReadChunk)]
    public async Task FailedInitialScanNeverStartsWriting(StorageFaultPoint failure)
    {
        var armed = false;
        var writes = 0;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (!armed)
                    return;
                if (point == StorageFaultPoint.BeforeCreate)
                    writes++;
                if (point == failure)
                    throw new IOException("Сбой чтения.");
            }
        );
        await storage.CreateDirectoryAsync(Key(ProductPath));
        await Write(
            storage,
            "Тег/45к Уже есть/.typoerp.json",
            $$"""{"schemaVersion":1,"productId":"{{Guid.NewGuid()}}"}"""
        );
        armed = true;
        await Assert.ThrowsAsync<IOException>(() =>
            new CatalogIdentityInitializer(storage).InitializeAsync()
        );
        Assert.Equal(0, writes);
        armed = false;
        Assert.Null(await storage.GetMetadataAsync(Key(IdentityPath)));
    }

    [Theory]
    [InlineData(StorageFaultPoint.BeforeCreate, false)]
    [InlineData(StorageFaultPoint.WriteChunk, false)]
    [InlineData(StorageFaultPoint.AfterCreate, true)]
    public async Task WriteFailurePropagatesAndRetryPreservesAppliedIdentity(
        StorageFaultPoint failure,
        bool applied
    )
    {
        var armed = true;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (armed && point == failure)
                    throw new IOException("Сбой записи.");
            }
        );
        await storage.CreateDirectoryAsync(Key(ProductPath));
        var initializer = new CatalogIdentityInitializer(storage);
        await Assert.ThrowsAsync<IOException>(() => initializer.InitializeAsync());
        armed = false;
        var metadata = await storage.GetMetadataAsync(Key(IdentityPath));
        Assert.Equal(applied, metadata is not null);
        var content = applied ? await Read(storage, IdentityPath) : null;
        var snapshot = await initializer.InitializeAsync();
        Assert.Equal(ProductIdentityState.Valid, Assert.Single(snapshot.Products).IdentityState);
        if (applied)
            Assert.Equal(content, await Read(storage, IdentityPath));
    }

    [Fact]
    public async Task RetryAfterPartialBatchKeepsCompletedProducts()
    {
        var writes = 0;
        var armed = true;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (armed && point == StorageFaultPoint.BeforeCreate && ++writes == 2)
                    throw new IOException("Сбой второго товара.");
            }
        );
        await storage.CreateDirectoryAsync(Key(ProductPath));
        await storage.CreateDirectoryAsync(Key("Тег/45к Второй"));
        var initializer = new CatalogIdentityInitializer(storage);
        await Assert.ThrowsAsync<IOException>(() => initializer.InitializeAsync());
        armed = false;
        var partial = await new CatalogScanner(storage).ScanAsync();
        var completed = Assert.Single(
            partial.Products,
            p => p.IdentityState == ProductIdentityState.Valid
        );
        Assert.Single(partial.Products, p => p.IdentityState == ProductIdentityState.Missing);
        var result = await initializer.InitializeAsync();
        Assert.All(result.Products, p => Assert.Equal(ProductIdentityState.Valid, p.IdentityState));
        Assert.Equal(
            completed.ClaimedProductId,
            result.Products.Single(p => p.Directory.Key == completed.Directory.Key).ClaimedProductId
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NormalizedCollisionAfterScanNeverOverwrites(bool directory)
    {
        var armed = true;
        FakeStorage storage = null!;
        storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (!armed || point != StorageFaultPoint.BeforeCreate)
                    return;
                armed = false;
                var path = ProductPath + "/.TYPOERP.JSON";
                if (directory)
                    storage.CreateDirectoryAsync(Key(path)).GetAwaiter().GetResult();
                else
                    Write(storage, path, "чужие данные").GetAwaiter().GetResult();
            }
        );
        await storage.CreateDirectoryAsync(Key(ProductPath));
        await Assert.ThrowsAsync<IOException>(() =>
            new CatalogIdentityInitializer(storage).InitializeAsync()
        );
        var metadata = await storage.GetMetadataAsync(Key(IdentityPath));
        Assert.NotNull(metadata);
        Assert.Equal(directory ? StorageEntryKind.Directory : StorageEntryKind.File, metadata.Kind);
        if (!directory)
            Assert.Equal("чужие данные", await Read(storage, IdentityPath));
        var retry = await new CatalogIdentityInitializer(storage).InitializeAsync();
        Assert.Equal(ProductIdentityState.Invalid, Assert.Single(retry.Products).IdentityState);
    }

    [Fact]
    public async Task FailedFinalScanPropagatesAndRetryReadsPersistedId()
    {
        var enumerations = 0;
        var armed = true;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (armed && point == StorageFaultPoint.Enumerate && ++enumerations == 2)
                    throw new IOException("Сбой контрольного обхода.");
            }
        );
        await storage.CreateDirectoryAsync(Key(ProductPath));
        var initializer = new CatalogIdentityInitializer(storage);
        await Assert.ThrowsAsync<IOException>(() => initializer.InitializeAsync());
        armed = false;
        var content = await Read(storage, IdentityPath);
        var result = await initializer.InitializeAsync();
        Assert.Equal(ProductIdentityState.Valid, Assert.Single(result.Products).IdentityState);
        Assert.Equal(content, await Read(storage, IdentityPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationPropagatesAndRetryReconcilesAppliedWrites(bool afterWrite)
    {
        using var cancellation = new CancellationTokenSource();
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (afterWrite && point == StorageFaultPoint.AfterCreate)
                    cancellation.Cancel();
            }
        );
        await storage.CreateDirectoryAsync(Key(ProductPath));
        if (!afterWrite)
            cancellation.Cancel();
        var initializer = new CatalogIdentityInitializer(storage);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            initializer.InitializeAsync(cancellation.Token)
        );
        Assert.Equal(afterWrite, await storage.GetMetadataAsync(Key(IdentityPath)) is not null);
        var content = afterWrite ? await Read(storage, IdentityPath) : null;
        var result = await initializer.InitializeAsync();
        Assert.Equal(ProductIdentityState.Valid, Assert.Single(result.Products).IdentityState);
        if (afterWrite)
            Assert.Equal(content, await Read(storage, IdentityPath));
    }
}
