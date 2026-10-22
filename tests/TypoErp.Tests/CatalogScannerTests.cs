using System.Text;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;
using TypoErp.Infrastructure.Storage;

namespace TypoErp.Tests;

public sealed class CatalogScannerTests
{
    private const string ProductPath = "Тег/45к Товар";

    private static StorageKey Key(string path) => new(StorageArea.Catalog, path);

    private static async Task Write(IStorage storage, string path, string text)
    {
        using var source = new MemoryStream(Encoding.UTF8.GetBytes(text));
        await storage.CreateAsync(Key(path), source, source.Length);
    }

    private static string Identity(Guid id) => $$"""{"schemaVersion":1,"productId":"{{id}}"}""";

    [Fact]
    public async Task PreservesStructureMetadataAndUnknownFilesWithoutReadingProductContent()
    {
        var reads = new List<string>();
        var storage = new FakeStorage(
            fault: (point, key) =>
            {
                if (point == StorageFaultPoint.OpenRead)
                    reads.Add(key.Path);
            }
        );
        await storage.CreateDirectoryAsync(Key("Пустой"));
        await Write(storage, "неизвестный.txt", "не удалять");
        await Write(storage, "Тег/неизвестный.txt", "не удалять");
        await Write(storage, ProductPath + "/card_1.pdf", "content");
        await Write(storage, ProductPath + "/nested/deep.txt", "nested");
        var id = Guid.NewGuid();
        await Write(storage, ProductPath + "/.typoerp.json", Identity(id));
        var snapshot = await new CatalogScanner(storage).ScanAsync();
        var product = Assert.Single(snapshot.Products);
        Assert.Equal("Тег", product.PrimaryTag);
        Assert.Equal("45к Товар", product.Sku);
        Assert.Equal(id, product.ClaimedProductId);
        Assert.Equal(ProductIdentityState.Valid, product.IdentityState);
        Assert.Equal(3, product.Entries.Count);
        Assert.Contains(
            snapshot.Entries,
            entry => entry.Key.Path == "Пустой" && entry.Kind == StorageEntryKind.Directory
        );
        Assert.Contains(
            snapshot.Entries,
            entry => entry.Key.Path.EndsWith("nested/deep.txt", StringComparison.Ordinal)
        );
        var file = Assert.Single(
            product.Entries,
            entry => entry.Key.Path.EndsWith("card_1.pdf", StringComparison.Ordinal)
        );
        Assert.Equal(await storage.GetMetadataAsync(file.Key), file);
        Assert.Equal(2, snapshot.Issues.Count(issue => issue.Code == "UnexpectedFile"));
        Assert.Single(snapshot.Issues, issue => issue.Code == "NestedDirectory");
        Assert.Equal([ProductPath + "/.typoerp.json"], reads);
        Assert.NotNull(await storage.GetMetadataAsync(Key("неизвестный.txt")));
    }

    [Fact]
    public async Task MissingIdentityDoesNotGenerateOrWriteId()
    {
        var storage = new FakeStorage();
        await storage.CreateDirectoryAsync(Key(ProductPath));
        var snapshot = await new CatalogScanner(storage).ScanAsync();
        var product = Assert.Single(snapshot.Products);
        Assert.Equal(ProductIdentityState.Missing, product.IdentityState);
        Assert.Null(product.ClaimedProductId);
        Assert.Null(await storage.GetMetadataAsync(Key(ProductPath + "/.typoerp.json")));
        Assert.Empty(snapshot.Issues);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"schemaVersion\":1,\"productId\":true}")]
    [InlineData("{\"schemaVersion\":2,\"productId\":\"105a3177-08cd-481b-bf01-7d2a5d07fb04\"}")]
    [InlineData("{\"schemaVersion\":\"1\",\"productId\":\"105a3177-08cd-481b-bf01-7d2a5d07fb04\"}")]
    [InlineData("{\"schemaVersion\":1,\"productId\":\"00000000-0000-0000-0000-000000000000\"}")]
    [InlineData("{\"schemaVersion\":1,\"productId\":\"broken\"}")]
    [InlineData(
        "{\"schemaVersion\":1,\"schemaVersion\":1,\"productId\":\"105a3177-08cd-481b-bf01-7d2a5d07fb04\"}"
    )]
    [InlineData(
        "{\"schemaVersion\":1,\"productId\":\"105a3177-08cd-481b-bf01-7d2a5d07fb04\",\"productId\":\"105a3177-08cd-481b-bf01-7d2a5d07fb04\"}"
    )]
    public async Task MalformedIdentityHasExplicitDiagnostic(string json)
    {
        var storage = new FakeStorage();
        await Write(storage, ProductPath + "/.typoerp.json", json);
        var snapshot = await new CatalogScanner(storage).ScanAsync();
        var product = Assert.Single(snapshot.Products);
        Assert.Equal(ProductIdentityState.Invalid, product.IdentityState);
        Assert.Null(product.ClaimedProductId);
        Assert.Equal("InvalidIdentity", Assert.Single(snapshot.Issues).Code);
    }

    [Fact]
    public async Task DuplicateIdentitiesKeepBothPhysicalProductsAndClaimedId()
    {
        var storage = new FakeStorage();
        var id = Guid.NewGuid();
        await Write(storage, ProductPath + "/.typoerp.json", Identity(id));
        await Write(storage, "Другой/45к Другой/.typoerp.json", Identity(id));
        var snapshot = await new CatalogScanner(storage).ScanAsync();
        Assert.Equal(2, snapshot.Products.Count);
        Assert.All(
            snapshot.Products,
            product =>
            {
                Assert.Equal(id, product.ClaimedProductId);
                Assert.Equal(ProductIdentityState.Duplicate, product.IdentityState);
            }
        );
        Assert.Equal(2, snapshot.Issues.Count(issue => issue.Code == "DuplicateIdentity"));
    }

    [Fact]
    public async Task IdentityDirectoryIsInvalidAndNeverOpened()
    {
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (point == StorageFaultPoint.OpenRead)
                    throw new InvalidOperationException("Каталог нельзя читать как файл.");
            }
        );
        await storage.CreateDirectoryAsync(Key(ProductPath + "/.typoerp.json"));
        var snapshot = await new CatalogScanner(storage).ScanAsync();
        Assert.Equal(ProductIdentityState.Invalid, Assert.Single(snapshot.Products).IdentityState);
        Assert.Contains(snapshot.Issues, issue => issue.Code == "InvalidIdentity");
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task IdentityByteLimitIsInclusive(int extraBytes, bool valid)
    {
        var storage = new FakeStorage();
        var json = Identity(Guid.NewGuid());
        await Write(storage, ProductPath + "/.typoerp.json", json + new string(' ', extraBytes));
        var snapshot = await new CatalogScanner(
            storage,
            maxIdentityBytes: Encoding.UTF8.GetByteCount(json)
        ).ScanAsync();
        Assert.Equal(
            valid ? ProductIdentityState.Valid : ProductIdentityState.Invalid,
            Assert.Single(snapshot.Products).IdentityState
        );
    }

    [Fact]
    public async Task EntryLimitFailsInsteadOfReturningPartialSnapshot()
    {
        var storage = new FakeStorage();
        await storage.CreateDirectoryAsync(Key(ProductPath));
        await Assert.ThrowsAsync<IOException>(() =>
            new CatalogScanner(storage, maxEntries: 1).ScanAsync()
        );
        Assert.Single((await new CatalogScanner(storage, maxEntries: 2).ScanAsync()).Products);
    }

    [Theory]
    [InlineData(StorageFaultPoint.Enumerate)]
    [InlineData(StorageFaultPoint.EnumerateEntry)]
    [InlineData(StorageFaultPoint.OpenRead)]
    [InlineData(StorageFaultPoint.ReadChunk)]
    public async Task IoFailureNeverReturnsSuccessfulSnapshot(StorageFaultPoint faultPoint)
    {
        var armed = false;
        var seen = 0;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (
                    armed
                    && point == faultPoint
                    && (point != StorageFaultPoint.EnumerateEntry || ++seen == 2)
                )
                    throw new IOException("Сбой снимка.");
            }
        );
        await Write(storage, ProductPath + "/.typoerp.json", Identity(Guid.NewGuid()));
        armed = true;
        await Assert.ThrowsAsync<IOException>(() => new CatalogScanner(storage).ScanAsync());
        armed = false;
        Assert.Single((await new CatalogScanner(storage).ScanAsync()).Products);
    }

    [Fact]
    public async Task CancellationDuringEnumerationDoesNotReturnPartialSnapshot()
    {
        using var cts = new CancellationTokenSource();
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (point == StorageFaultPoint.EnumerateEntry)
                    cts.Cancel();
            }
        );
        await storage.CreateDirectoryAsync(Key(ProductPath));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new CatalogScanner(storage).ScanAsync(cts.Token)
        );
    }

    [Fact]
    public async Task CancellationDuringIdentityReadPropagates()
    {
        using var cts = new CancellationTokenSource();
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (point == StorageFaultPoint.ReadChunk)
                    cts.Cancel();
            }
        );
        await Write(storage, ProductPath + "/.typoerp.json", Identity(Guid.NewGuid()));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new CatalogScanner(storage).ScanAsync(cts.Token)
        );
    }

    [Fact]
    public async Task NormalizedIdentityNameIsRecognizedWithoutRenaming()
    {
        var storage = new FakeStorage();
        var id = Guid.NewGuid();
        await Write(storage, ProductPath + "/.TYPOERP.JSON", Identity(id));
        var snapshot = await new CatalogScanner(storage).ScanAsync();
        Assert.Equal(id, Assert.Single(snapshot.Products).ClaimedProductId);
        Assert.Contains(
            snapshot.Entries,
            entry => entry.Key.Path.EndsWith(".TYPOERP.JSON", StringComparison.Ordinal)
        );
    }

    [Fact]
    public async Task OversizedIdentityStopsReadingBeforeSecondChunk()
    {
        var reads = 0;
        var storage = new FakeStorage(
            fault: (point, _) =>
            {
                if (point == StorageFaultPoint.ReadChunk && ++reads > 1)
                    throw new InvalidOperationException("Превышен бюджет чтения.");
            }
        );
        await Write(storage, ProductPath + "/.typoerp.json", new string(' ', 200_000));
        var snapshot = await new CatalogScanner(storage, maxIdentityBytes: 128).ScanAsync();
        Assert.Equal(ProductIdentityState.Invalid, Assert.Single(snapshot.Products).IdentityState);
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task ExcessiveJsonNestingProducesDiagnostic()
    {
        var storage = new FakeStorage();
        await Write(
            storage,
            ProductPath + "/.typoerp.json",
            "{\"extra\":" + new string('[', 20) + "0" + new string(']', 20) + "}"
        );
        var snapshot = await new CatalogScanner(storage).ScanAsync();
        Assert.Equal(ProductIdentityState.Invalid, Assert.Single(snapshot.Products).IdentityState);
        Assert.Equal("InvalidIdentity", Assert.Single(snapshot.Issues).Code);
    }

    [Fact]
    public async Task EmptyCatalogHasCompletedEmptySnapshot()
    {
        var snapshot = await new CatalogScanner(new FakeStorage()).ScanAsync();
        Assert.Empty(snapshot.Entries);
        Assert.Empty(snapshot.Products);
        Assert.Empty(snapshot.Issues);
    }
}
