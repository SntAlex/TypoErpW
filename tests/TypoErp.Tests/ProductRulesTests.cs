using TypoErp.Domain.Catalog.Names;
using TypoErp.Domain.Catalog.Products;

namespace TypoErp.Tests;

public sealed class ProductRulesTests
{
    private static ProductValidationInput Product(params string[] files) =>
        new("45к товар", "основной", 1, files.Select(name => new ProductEntry(name)).ToArray());

    [Fact]
    public void ProductWithoutOptionalMediaIsValidAndKeysAreNormalized()
    {
        var result = ProductRules.Validate(
            Product("CARЕ_01.pdf", "carе (2).tif") with
            {
                Sku = " 45К   ТОВАР",
                PrimaryTag = " МОЙ   ТЕГ",
            }
        );
        Assert.True(result.IsValid);
        Assert.Equal("45к товар", result.SkuKey);
        Assert.Equal("45к", result.FormatKey);
        Assert.Equal("мой тег", result.PrimaryTagKey);
        Assert.Equal("carе", result.CategoryKey);
        Assert.False(result.HasCover);
        Assert.False(result.HasVideoCover);
    }

    [Theory]
    [InlineData("card_01.pdf", "card")]
    [InlineData("card (2).tif", "card")]
    [InlineData("card.pdf", "card")]
    [InlineData("card", "card")]
    [InlineData("card front_01.pdf", "card")]
    [InlineData("card_front 01.pdf", "card")]
    [InlineData("card.part_01.tar.gz", "card.part")]
    [InlineData("cover.jpg.exe", "cover.jpg")]
    [InlineData("Е\u0308Ж_01.PDF", "ёж")]
    [InlineData("card\u00a001.pdf", "card")]
    [InlineData(".hidden.pdf", ".hidden")]
    [InlineData("card\u200301.pdf", "card")]
    [InlineData("Е\u0308Ж\u00a001.PDF", "ёж")]
    public void CategoryUsesFirstDelimiterAndLastExtension(string file, string category)
    {
        var result = ProductRules.Validate(Product(file));
        Assert.True(result.IsValid);
        Assert.Equal(category, result.CategoryKey);
        Assert.Equal(ProductFileKind.Assembly, Assert.Single(result.Files).Kind);
    }

    [Theory]
    [InlineData("cover_1.jpg", ProductFileKind.Cover)]
    [InlineData("COVER (2).TIF", ProductFileKind.Cover)]
    [InlineData("cover.png", ProductFileKind.Cover)]
    [InlineData("video_1.mp4", ProductFileKind.VideoCover)]
    [InlineData("VIDEO.webm", ProductFileKind.VideoCover)]
    [InlineData("COVER\u00a001.JPG", ProductFileKind.Cover)]
    [InlineData("VIDEO\u200301.MP4", ProductFileKind.VideoCover)]
    public void RecognizedMediaAreExcludedFromCategory(string name, ProductFileKind kind)
    {
        var result = ProductRules.Validate(Product("card.pdf", name));
        Assert.True(result.IsValid);
        Assert.Equal("card", result.CategoryKey);
        Assert.Equal(kind, result.Files[1].Kind);
        Assert.Equal(kind == ProductFileKind.Cover, result.HasCover);
        Assert.Equal(kind == ProductFileKind.VideoCover, result.HasVideoCover);
    }

    [Theory]
    [InlineData("cover.pdf", "CoverExtension")]
    [InlineData("cover", "CoverExtension")]
    [InlineData("cover_1.jpg.exe", "CoverExtension")]
    [InlineData("video.jpg", "VideoExtension")]
    [InlineData("video", "VideoExtension")]
    public void BadMediaAreInvalidAndNeverBecomeAssembly(string file, string code)
    {
        var result = ProductRules.Validate(Product(file));
        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, issue => issue.Code == code && issue.EntryName == file);
        Assert.Contains(result.Issues, issue => issue.Code == "AssemblyMissing");
        Assert.Equal(ProductFileKind.Invalid, Assert.Single(result.Files).Kind);
        Assert.False(result.HasCover);
        Assert.False(result.HasVideoCover);
        Assert.Null(result.CategoryKey);
    }

    [Fact]
    public void AllDefaultMediaExtensionsAreRecognized()
    {
        var options = new ProductValidationOptions();
        foreach (var extension in options.ImageExtensions)
            Assert.True(ProductRules.Validate(Product("card.pdf", "cover." + extension)).HasCover);
        foreach (var extension in options.VideoExtensions)
            Assert.True(
                ProductRules.Validate(Product("card.pdf", "video." + extension)).HasVideoCover
            );
    }

    [Fact]
    public void ExplicitOptionsReplaceDefaultsAndIdentityCannotBeIgnored()
    {
        var options = new ProductValidationOptions
        {
            ImageExtensions = [" AVIF "],
            VideoExtensions = [" MPG "],
            IgnoredFileNames = ["custom.tmp", ".typoerp.json"],
            IgnoreAppleDouble = false,
        };
        var result = ProductRules.Validate(
            Product("card.pdf", "cover.avif", "video.MPG", "custom.tmp", ".typoerp.json"),
            options
        );
        Assert.True(result.IsValid);
        Assert.True(result.HasCover);
        Assert.True(result.HasVideoCover);
        Assert.Equal(ProductFileKind.Ignored, result.Files[3].Kind);
        Assert.Equal(ProductFileKind.Identity, result.Files[4].Kind);
        Assert.False(ProductRules.Validate(Product("card.pdf", "cover.jpg"), options).IsValid);
        Assert.False(ProductRules.Validate(Product("card.pdf", "Thumbs.db"), options).IsValid);
        Assert.False(ProductRules.Validate(Product("card.pdf", "._card.pdf"), options).IsValid);
    }

    [Theory]
    [InlineData("Thumbs.db")]
    [InlineData("DESKTOP.INI")]
    [InlineData(".DS_Store")]
    [InlineData("._card.pdf")]
    public void OnlyKnownOsFilesAreIgnored(string file)
    {
        var result = ProductRules.Validate(Product("card.pdf", file));
        Assert.True(result.IsValid);
        Assert.Equal(ProductFileKind.Ignored, result.Files[1].Kind);
    }

    [Theory]
    [InlineData(".hidden.pdf")]
    [InlineData("other.tmp")]
    [InlineData("covering.jpg")]
    public void OtherFilesAreAssemblyAndCanCauseCategoryConflict(string file)
    {
        var result = ProductRules.Validate(Product("card.pdf", file));
        Assert.False(result.IsValid);
        Assert.Equal(ProductFileKind.Assembly, result.Files[1].Kind);
        Assert.Contains(result.Issues, issue => issue.Code == "CategoryAmbiguous");
        Assert.Null(result.CategoryKey);
    }

    [Fact]
    public void ServiceAndMediaFilesDoNotSatisfyAssemblyRequirement()
    {
        var result = ProductRules.Validate(
            Product(".typoerp.json", "Thumbs.db", "cover.jpg", "video.mp4")
        );
        Assert.False(result.IsValid);
        Assert.Equal(ProductFileKind.Identity, result.Files[0].Kind);
        Assert.Contains(result.Issues, issue => issue.Code == "AssemblyMissing");
        Assert.Contains(
            ProductRules.Validate(Product()).Issues,
            issue => issue.Code == "AssemblyMissing"
        );
    }

    [Theory]
    [InlineData("_01.pdf")]
    [InlineData(".pdf")]
    public void EmptyAssemblyPrefixIsInvalid(string file)
    {
        var result = ProductRules.Validate(Product(file));
        Assert.False(result.IsValid);
        Assert.Null(result.CategoryKey);
        Assert.Contains(result.Issues, issue => issue.Code == "CategoryAmbiguous");
    }

    [Theory]
    [InlineData(" card.pdf")]
    [InlineData("  card_01.pdf")]
    [InlineData("\u00a0card.pdf")]
    [InlineData("\u2003card_01.pdf")]
    [InlineData(" card.part_01.tar.gz")]
    public void LeadingWhitespacePreservesEmptyAssemblyPrefix(string file)
    {
        var result = ProductRules.Validate(Product(file));
        Assert.False(result.IsValid);
        Assert.Null(result.CategoryKey);
        var classified = Assert.Single(result.Files);
        Assert.Equal(file, classified.Name);
        Assert.Equal("", classified.Prefix);
        Assert.Equal(ProductFileKind.Assembly, classified.Kind);
        Assert.Contains(result.Issues, issue => issue.Code == "CategoryAmbiguous");
    }

    [Theory]
    [InlineData(" cover.jpg")]
    [InlineData(" video.mp4")]
    [InlineData("\u00a0cover.jpg")]
    [InlineData("\u00a0video.mp4")]
    public void LeadingWhitespaceDoesNotCreateMediaPrefix(string file)
    {
        var result = ProductRules.Validate(Product("card.pdf", file));
        Assert.False(result.IsValid);
        Assert.Null(result.CategoryKey);
        Assert.False(result.HasCover);
        Assert.False(result.HasVideoCover);
        Assert.Equal("", result.Files[1].Prefix);
        Assert.Equal(ProductFileKind.Assembly, result.Files[1].Kind);
        Assert.Contains(result.Issues, issue => issue.Code == "CategoryAmbiguous");
    }

    [Fact]
    public void PrefixExtractionDoesNotChangeNormalizedFileIdentity()
    {
        var result = ProductRules.Validate(Product(" card.pdf", "CARD.PDF"));
        Assert.False(result.IsValid);
        Assert.Equal(2, result.Files.Count);
        Assert.Equal("", result.Files[0].Prefix);
        Assert.Equal("card", result.Files[1].Prefix);
        Assert.Contains(result.Issues, issue => issue.Code == "FileNameConflict");
        Assert.Contains(result.Issues, issue => issue.Code == "CategoryAmbiguous");
    }

    [Theory]
    [InlineData("артикул", "FormatMissing")]
    [InlineData("45к ", "FormatMissing")]
    [InlineData("", "SkuEmptyOrDot")]
    [InlineData("a/b товар", "SkuForbiddenCharacter")]
    public void InvalidSkuIsReportedWithoutDiscardingProduct(string sku, string code)
    {
        var result = ProductRules.Validate(Product("card.pdf") with { Sku = sku });
        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, issue => issue.Code == code);
        Assert.Equal("card", result.CategoryKey);
        Assert.Single(result.Files);
    }

    [Fact]
    public void FormatIsDerivedWithinCategoryAndIsNotASeparatePathComponent()
    {
        var first = ProductRules.Validate(Product("card.pdf") with { Sku = "CON товар" });
        var second = ProductRules.Validate(Product("poster.pdf") with { Sku = "con другой" });
        Assert.True(first.IsValid);
        Assert.True(second.IsValid);
        Assert.Equal("con", first.FormatKey);
        Assert.Equal(first.FormatKey, second.FormatKey);
        Assert.NotEqual(first.CategoryKey, second.CategoryKey);
    }

    [Fact]
    public void SkuAndPrimaryTagLimitsAreInclusiveAndUseNormalization()
    {
        var product = Product("card.pdf") with
        {
            Sku = "f " + new string('a', 58),
            PrimaryTag = new string('a', 200),
        };
        Assert.True(ProductRules.Validate(product).IsValid);
        Assert.Contains(
            ProductRules.Validate(product with { Sku = product.Sku + "a" }).Issues,
            issue => issue.Code == "SkuBusinessCharacters"
        );
        Assert.Contains(
            ProductRules.Validate(product with { PrimaryTag = product.PrimaryTag + "a" }).Issues,
            issue => issue.Code == "PrimaryTagBusinessCharacters"
        );
        Assert.Contains(
            ProductRules.Validate(product with { PrimaryTag = new string('я', 128) }).Issues,
            issue => issue.Code == "PrimaryTagComponentBytes"
        );
    }

    [Theory]
    [InlineData(null, "PrimaryTagMissing")]
    [InlineData(" ", "PrimaryTagEmptyOrDot")]
    [InlineData("con", "PrimaryTagReservedName")]
    public void PrimaryTagIsRequiredAndMustBePortable(string? tag, string code)
    {
        var result = ProductRules.Validate(Product("card.pdf") with { PrimaryTag = tag });
        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, issue => issue.Code == code);
    }

    [Fact]
    public void CapacityIncludesInvalidActiveProductsAndIsConfigurable()
    {
        var product = Product("card.pdf") with { ActiveProductCount = 30 };
        Assert.True(ProductRules.Validate(product).IsValid);
        Assert.Contains(
            ProductRules.Validate(product with { ActiveProductCount = 31 }).Issues,
            issue => issue.Code == "PrimaryTagCapacity"
        );
        Assert.True(
            ProductRules
                .Validate(product with { ActiveProductCount = 31, PrimaryTagCapacity = 31 })
                .IsValid
        );
    }

    [Fact]
    public void AllContextConflictsArePreservedAlongsideFileErrors()
    {
        var result = ProductRules.Validate(
            Product("cover.pdf") with
            {
                HasSkuConflict = true,
                HasIdentityConflict = true,
                HasStructuralConflict = true,
                ActiveProductCount = 31,
            }
        );
        Assert.False(result.IsValid);
        foreach (
            var code in new[]
            {
                "SkuConflict",
                "IdentityConflict",
                "StructuralConflict",
                "PrimaryTagCapacity",
                "CoverExtension",
                "AssemblyMissing",
            }
        )
            Assert.Contains(
                result.Issues,
                issue => issue.Code == code && !string.IsNullOrWhiteSpace(issue.Message)
            );
    }

    [Fact]
    public void EvenServiceNamedDirectoriesAreForbidden()
    {
        var product = Product("card.pdf") with
        {
            Entries = [new("card.pdf"), new("Thumbs.db", true), new(".typoerp.json", true)],
        };
        var result = ProductRules.Validate(product);
        Assert.False(result.IsValid);
        Assert.Equal(2, result.Issues.Count(issue => issue.Code == "NestedDirectory"));
        Assert.Single(result.Files);
    }

    [Theory]
    [InlineData("../card.pdf", "FileForbiddenCharacter")]
    [InlineData("NUL.pdf", "FileReservedName")]
    [InlineData("card.pdf.", "FileTrailingDotOrSpace")]
    public void UnsafeFileNamesAreDiagnosed(string file, string code)
    {
        var result = ProductRules.Validate(Product(file));
        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, issue => issue.Code == code && issue.EntryName == file);
    }

    [Fact]
    public void InvalidUnicodeIsDiagnosedInEveryUserName()
    {
        var result = ProductRules.Validate(
            Product("\ud800.pdf") with
            {
                Sku = "f \ud800",
                PrimaryTag = "\ud800",
            }
        );
        Assert.False(result.IsValid);
        Assert.Null(result.SkuKey);
        Assert.Null(result.PrimaryTagKey);
        Assert.Null(result.FormatKey);
        Assert.Equal(ProductFileKind.Invalid, Assert.Single(result.Files).Kind);
        foreach (var scope in new[] { "Sku", "PrimaryTag", "File" })
            Assert.Contains(result.Issues, issue => issue.Code == scope + "InvalidUnicode");
    }

    [Fact]
    public void FileCollisionUsesNormalizedOrdinalKeysWithoutConflatingLetters()
    {
        var result = ProductRules.Validate(Product("ЁЖ_01.pdf", "е\u0308ж_01.PDF"));
        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, issue => issue.Code == "FileNameConflict");
        Assert.True(
            ProductRules
                .Validate(Product("card_е.pdf", "card_ё.pdf", "card_a.pdf", "card_а.pdf"))
                .IsValid
        );
    }

    [Fact]
    public void ConfiguredNameLimitsAreAppliedToFiles()
    {
        var result = ProductRules.Validate(
            Product("card_01.pdf"),
            new() { NameLimits = new NameLimits { MaxComponentUtf8Bytes = 10 } }
        );
        Assert.Contains(result.Issues, issue => issue.Code == "FileComponentBytes");
    }
}
