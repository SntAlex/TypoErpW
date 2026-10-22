using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;
using TypoErp.Domain.Catalog.Names;
using TypoErp.Domain.Catalog.Products;

namespace TypoErp.Tests;

public sealed class CatalogSnapshotValidatorTests
{
    private static StorageEntry Entry(string path, bool directory = false) =>
        new(
            new(StorageArea.Catalog, path),
            directory ? 0 : 123,
            DateTimeOffset.UnixEpoch,
            directory ? StorageEntryKind.Directory : StorageEntryKind.File
        );

    private static ScannedProduct Product(string path = "Тег/45к Товар", params string[] files) =>
        new(
            Entry(path, true),
            path.Split('/')[0],
            path.Split('/')[1],
            (files.Length == 0 ? ["card_1.pdf", ".typoerp.json"] : files)
                .Select(name => Entry(path + "/" + name))
                .ToArray(),
            ProductIdentityState.Valid,
            Guid.NewGuid()
        );

    private static CatalogSnapshot Snapshot(params ScannedProduct[] products) =>
        new(
            products
                .Select(product => product.PrimaryTag)
                .Distinct(StringComparer.Ordinal)
                .Select(tag => Entry(tag, true))
                .Concat(products.SelectMany(product => product.Entries.Prepend(product.Directory)))
                .ToArray(),
            products,
            []
        );

    private static ValidatedCatalogSnapshot Validate(
        CatalogSnapshot snapshot,
        IReadOnlyList<CatalogSkuReservation>? reservations = null,
        IReadOnlyDictionary<string, int>? capacities = null,
        ProductValidationOptions? options = null
    ) =>
        CatalogSnapshotValidator.Validate(
            snapshot,
            "/storage/catalog",
            reservations ?? [],
            capacities,
            options
        );

    [Fact]
    public void PreservesSourceObservationsAndClassifiesFiles()
    {
        var product = Product(
            "Тег/45к Товар",
            "card_1.pdf",
            "cover.jpg",
            "video.mp4",
            ".typoerp.json",
            "desktop.ini"
        );
        var snapshot = Snapshot(product);
        var result = Validate(snapshot);
        Assert.Same(snapshot, result.Source);
        var actual = Assert.Single(result.Products);
        Assert.Same(product, actual.Source);
        Assert.True(actual.Validation.IsValid);
        Assert.Equal("card", actual.Validation.CategoryKey);
        Assert.Equal("45к", actual.Validation.FormatKey);
        Assert.True(actual.Validation.HasCover);
        Assert.True(actual.Validation.HasVideoCover);
        Assert.Equal(5, actual.Validation.Files.Count);
        Assert.Contains(actual.Validation.Files, file => file.Kind == ProductFileKind.Ignored);
        Assert.Equal(123, actual.Source.Entries[0].Length);
    }

    [Fact]
    public void DuplicateSkusAcrossTagsInvalidateEveryObservationWithoutChoosingOwner()
    {
        var products = new[] { Product("А/45к Товар"), Product("Б/45К ТОВАР") };
        var result = Validate(
            Snapshot(products),
            [new("45к товар", products[0].ClaimedProductId!.Value)]
        );
        Assert.Equal(2, result.Products.Count);
        Assert.All(
            result.Products,
            item => Assert.Contains(item.Validation.Issues, issue => issue.Code == "SkuConflict")
        );
        Assert.Equal(
            products.Select(item => item.ClaimedProductId),
            result.Products.Select(item => item.Source.ClaimedProductId)
        );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReservationUsesNormalizedSkuAndOnlyItsOwnerCanReuseIt(bool own)
    {
        var product = Product();
        var result = Assert.Single(
            Validate(
                Snapshot(product),
                [new("  45К ТОВАР", own ? product.ClaimedProductId!.Value : Guid.NewGuid())]
            ).Products
        );
        Assert.Equal(!own, result.Validation.Issues.Any(issue => issue.Code == "SkuConflict"));
    }

    [Theory]
    [InlineData(ProductIdentityState.Missing)]
    [InlineData(ProductIdentityState.Invalid)]
    [InlineData(ProductIdentityState.Duplicate)]
    public void UnresolvedIdentityBlocksValidityWithoutReplacement(ProductIdentityState state)
    {
        var product = Product() with
        {
            IdentityState = state,
            ClaimedProductId = state == ProductIdentityState.Duplicate ? Guid.NewGuid() : null,
        };
        var result = Assert.Single(Validate(Snapshot(product)).Products);
        Assert.Same(product, result.Source);
        Assert.Contains(result.Validation.Issues, issue => issue.Code == "IdentityConflict");
    }

    [Fact]
    public void DefaultCapacityCountsInvalidAndConflictingPhysicalProducts()
    {
        var products = Enumerable
            .Range(0, 31)
            .Select(i =>
                Product($"Тег/45к Товар{i}", ".typoerp.json") with
                {
                    IdentityState = ProductIdentityState.Invalid,
                }
            )
            .ToArray();
        var result = Validate(Snapshot(products));
        Assert.Equal(31, result.Products.Count);
        Assert.All(
            result.Products,
            item =>
                Assert.Contains(item.Validation.Issues, issue => issue.Code == "PrimaryTagCapacity")
        );
        var corrected = Validate(
            Snapshot(products),
            capacities: new Dictionary<string, int> { ["Тег"] = 31 }
        );
        Assert.All(
            corrected.Products,
            item =>
                Assert.DoesNotContain(
                    item.Validation.Issues,
                    issue => issue.Code == "PrimaryTagCapacity"
                )
        );
    }

    [Fact]
    public void CapacityBelongsToOriginalTagAndReservationsDoNotConsumeCapacity()
    {
        var snapshot = Snapshot(Product("А/45к Один"), Product("А/45к Два"), Product("Б/45к Три"));
        var result = Validate(
            snapshot,
            [new("45к Корзина", Guid.NewGuid())],
            new Dictionary<string, int> { ["А"] = 1, ["Б"] = 1 }
        );
        Assert.All(
            result.Products.Take(2),
            item =>
                Assert.Contains(item.Validation.Issues, issue => issue.Code == "PrimaryTagCapacity")
        );
        Assert.True(result.Products[2].Validation.IsValid);
    }

    [Theory]
    [InlineData("Тег/45к Товар", "ТЕГ/50к Другой")]
    [InlineData("Тег/45к Товар", "Тег/45К ТОВАР")]
    public void NormalizedDirectoryCollisionsBlockBothPhysicalLocations(string first, string second)
    {
        var result = Validate(Snapshot(Product(first), Product(second)));
        Assert.All(
            result.Products,
            item =>
                Assert.Contains(item.Validation.Issues, issue => issue.Code == "StructuralConflict")
        );
    }

    [Fact]
    public void FileDirectoryCollisionIsStructuralAndDoesNotAffectUnrelatedProduct()
    {
        var snapshot = Snapshot(Product("А/45к Товар"), Product("Б/45к Другой"));
        snapshot = snapshot with
        {
            Entries = snapshot.Entries.Append(Entry("А/45К ТОВАР")).ToArray(),
        };
        var result = Validate(snapshot);
        Assert.Contains(
            result.Products[0].Validation.Issues,
            issue => issue.Code == "StructuralConflict"
        );
        Assert.True(result.Products[1].Validation.IsValid);
    }

    [Fact]
    public void FileCollisionAndNestedDirectoriesRemainVisible()
    {
        var product = Product("Тег/45к Товар", "card_1.pdf", "CARD_1.PDF");
        product = product with
        {
            Entries = product
                .Entries.Append(Entry(product.Directory.Key.Path + "/nested", true))
                .ToArray(),
        };
        var result = Assert.Single(Validate(Snapshot(product)).Products);
        Assert.Contains(result.Validation.Issues, issue => issue.Code == "FileNameConflict");
        Assert.Contains(result.Validation.Issues, issue => issue.Code == "StructuralConflict");
        Assert.Contains(result.Validation.Issues, issue => issue.Code == "NestedDirectory");
        Assert.Equal(3, result.Source.Entries.Count);
    }

    [Fact]
    public void FullPathIncludesConfiguredRootAndReportsFilePaths()
    {
        var snapshot = Snapshot(Product());
        var options = new ProductValidationOptions
        {
            NameLimits = new() { MaxPathCharacters = 50 },
        };
        Assert.True(
            Assert.Single(Validate(snapshot, options: options).Products).Validation.IsValid
        );
        var result = CatalogSnapshotValidator.Validate(
            snapshot,
            "/" + new string('я', 50),
            [],
            options: options
        );
        Assert.Contains(
            Assert.Single(result.Products).Validation.Issues,
            issue =>
                issue.Code == "PathCharacters"
                && issue.EntryName!.EndsWith("card_1.pdf", StringComparison.Ordinal)
        );
        Assert.Contains(
            Assert.Single(result.Products).Validation.Issues,
            issue =>
                issue.Code == "PathCharacters"
                && issue.EntryName == snapshot.Products[0].Directory.Key.Path
        );
    }

    [Fact]
    public void ClassificationOptionsAreAppliedAndScanIssuesRemainAvailable()
    {
        var snapshot = Snapshot(Product("Тег/45к Товар", "card_1.pdf", "cover.custom", "skip.bin"));
        snapshot = snapshot with
        {
            Issues = [new("UnexpectedFile", "unknown.txt", "Файл вне товара.")],
            Entries = snapshot.Entries.Append(Entry("unknown.txt")).ToArray(),
        };
        var result = Validate(
            snapshot,
            options: new() { ImageExtensions = ["custom"], IgnoredFileNames = ["skip.bin"] }
        );
        Assert.True(Assert.Single(result.Products).Validation.IsValid);
        Assert.Single(result.Source.Issues);
        Assert.Contains(result.Source.Entries, entry => entry.Key.Path == "unknown.txt");
    }

    [Fact]
    public void EmptySnapshotPreservesUnknownEntriesAndDoesNotInventProducts()
    {
        var snapshot = new CatalogSnapshot([Entry("Пустой", true), Entry("unknown.txt")], [], []);
        var result = Validate(snapshot);
        Assert.Same(snapshot, result.Source);
        Assert.Empty(result.Products);
    }

    [Fact]
    public void CancellationDoesNotReturnSuccessfulResult()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            CatalogSnapshotValidator.Validate(
                Snapshot(Product()),
                "/storage/catalog",
                [],
                cancellationToken: cancellation.Token
            )
        );
    }

    [Fact]
    public async Task InitializedScannerSnapshotCanBeValidatedWithoutFurtherStorageAccess()
    {
        var denyAccess = false;
        var storage = new TypoErp.Infrastructure.Storage.FakeStorage(
            fault: (_, _) =>
            {
                if (denyAccess)
                    throw new IOException("Не должно быть I/O при валидации.");
            }
        );
        using var content = new MemoryStream([1, 2, 3]);
        await storage.CreateAsync(new(StorageArea.Catalog, "Тег/45к Товар/card_1.pdf"), content, 3);
        var snapshot = await new CatalogIdentityInitializer(storage).InitializeAsync();
        denyAccess = true;
        var result = Assert.Single(Validate(snapshot).Products);
        Assert.True(result.Validation.IsValid);
        Assert.NotNull(result.Source.ClaimedProductId);
        Assert.Contains(result.Validation.Files, file => file.Kind == ProductFileKind.Identity);
    }

    [Fact]
    public void FullPathUtf8BytesAreCheckedIndependentlyOfCharacterCount()
    {
        var options = new ProductValidationOptions
        {
            NameLimits = new NameLimits { MaxPathCharacters = 1000, MaxPathUtf8Bytes = 60 },
        };
        var result = CatalogSnapshotValidator.Validate(
            Snapshot(Product()),
            "/" + new string('я', 25),
            [],
            options: options
        );
        var issues = Assert.Single(result.Products).Validation.Issues;
        Assert.Contains(issues, issue => issue.Code == "PathBytes");
        Assert.DoesNotContain(issues, issue => issue.Code == "PathCharacters");
    }

    [Fact]
    public void UnicodeNormalizationAndRepeatedSpacesAlsoProduceSkuConflict()
    {
        var result = Validate(Snapshot(Product("А/45к Е\u0308лка"), Product("Б/45к  ЁЛКА")));
        Assert.All(
            result.Products,
            item => Assert.Contains(item.Validation.Issues, issue => issue.Code == "SkuConflict")
        );
    }

    [Fact]
    public void InvalidBusinessNameRemainsVisibleWithDomainDiagnostic()
    {
        var result = Assert.Single(Validate(Snapshot(Product("Тег/БезФормата"))).Products);
        Assert.Contains(result.Validation.Issues, issue => issue.Code == "FormatMissing");
        Assert.Equal("Тег/БезФормата", result.Source.Directory.Key.Path);
    }

    [Fact]
    public void InvalidCapacityIsConfigurationError()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Validate(Snapshot(Product()), capacities: new Dictionary<string, int> { ["Тег"] = 0 })
        );
    }
}
