using System.Text;
using TypoErp.Application.Storage;
using TypoErp.Infrastructure.Storage;

namespace TypoErp.Tests;

// T018 добавит наследника с LocalStorage и изолированным временным корнем.
public abstract class StorageContractTests
{
    protected abstract IStorage CreateStorage();

    protected static StorageKey Key(string path, StorageArea area = StorageArea.Catalog) =>
        new(area, path);

    protected static async Task Put(IStorage storage, StorageKey key, string value = "данные")
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(value));
        await storage.CreateAsync(key, input, 1024);
        Assert.True(input.CanRead);
    }

    protected static async Task<string> Read(IStorage storage, StorageKey key)
    {
        await using var stream = await storage.OpenReadAsync(key);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    protected static async Task<List<StorageEntry>> List(IStorage storage, StorageKey prefix)
    {
        var entries = new List<StorageEntry>();
        await foreach (var entry in storage.EnumerateAsync(prefix))
            entries.Add(entry);
        return entries;
    }

    [Theory]
    [InlineData("товар")]
    [InlineData("АРТИКУЛ")]
    [InlineData("Артику  л")]
    [InlineData("é")]
    public async Task RenameDirectoryPreservesTreeContentAndMetadata(string targetName)
    {
        var storage = CreateStorage();
        await Put(storage, Key("Тег/Артикул/.typoerp.json"), "identity");
        await Put(storage, Key("Тег/Артикул/Вложенный/Файл  e\u0301.bin"));
        await storage.CreateDirectoryAsync(Key("Тег/Артикул/Пустой"));
        var before = (await List(storage, Key("Тег"))).ToArray();
        await storage.RenameAsync(Key("ТЕГ/АРТИКУЛ"), targetName);
        var after = await List(storage, Key("тег"));
        Assert.Equal(before.Length, after.Count);
        foreach (var entry in before)
        {
            var expected = entry with
            {
                Key = Key("Тег/" + targetName + entry.Key.Path["Тег/Артикул".Length..]),
            };
            Assert.Contains(expected, after);
            Assert.Equal(expected, await storage.GetMetadataAsync(expected.Key));
        }
        Assert.Equal("identity", await Read(storage, Key("Тег/" + targetName + "/.typoerp.json")));
        Assert.Equal(
            "данные",
            await Read(storage, Key("Тег/" + targetName + "/Вложенный/Файл é.bin"))
        );
        Assert.Equal("Тег", (await storage.GetMetadataAsync(Key("тег")))!.Key.Path);
    }

    [Theory]
    [InlineData("Файл  e\u0301.txt", "файл é.txt")]
    [InlineData("старый.bin", "новый.bin")]
    [InlineData("старый.bin", "старый.bin")]
    public async Task RenameFilePreservesContentAndMetadata(string original, string target)
    {
        var storage = CreateStorage();
        await Put(storage, Key("Тег/" + original));
        var before = (await storage.GetMetadataAsync(Key("Тег/" + original)))!;
        await storage.RenameAsync(Key("ТЕГ/" + original), target);
        Assert.Equal(
            before with
            {
                Key = Key("Тег/" + target),
            },
            await storage.GetMetadataAsync(Key("тег/" + target))
        );
        Assert.Equal("данные", await Read(storage, Key("тег/" + target)));
        Assert.Single(await List(storage, Key("Тег")));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RenameNeverReplacesSibling(bool sourceDirectory, bool targetDirectory)
    {
        var storage = CreateStorage();
        if (sourceDirectory)
            await Put(storage, Key("тег/исходный/файл"), "источник");
        else
            await Put(storage, Key("тег/исходный"), "источник");
        if (targetDirectory)
            await storage.CreateDirectoryAsync(Key("тег/Занятый  e\u0301"));
        else
            await Put(storage, Key("тег/Занятый  e\u0301"), "сосед");
        var before = await List(storage, Key(""));
        await Assert.ThrowsAsync<IOException>(async () =>
            await storage.RenameAsync(Key("тег/исходный"), "ЗАНЯТЫЙ é")
        );
        Assert.Equal(before, await List(storage, Key("")));
        Assert.Equal(
            "источник",
            await Read(storage, Key(sourceDirectory ? "тег/исходный/файл" : "тег/исходный"))
        );
        if (!targetDirectory)
            Assert.Equal("сосед", await Read(storage, Key("тег/занятый é")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("../новое")]
    [InlineData("другой/новое")]
    [InlineData("CON")]
    [InlineData("новое.")]
    [InlineData("/новое")]
    public async Task RenameRejectsInvalidNameWithoutMutation(string name)
    {
        var storage = CreateStorage();
        await Put(storage, Key("исходный"));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await storage.RenameAsync(Key("исходный"), name)
        );
        Assert.Equal("данные", await Read(storage, Key("исходный")));
        Assert.Single(await List(storage, Key("")));
    }

    [Fact]
    public async Task RenameRequiresExistingNonRootSourceAndHonorsCancellation()
    {
        var storage = CreateStorage();
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await storage.RenameAsync(Key(""), "новое")
        );
        await Assert.ThrowsAsync<FileNotFoundException>(async () =>
            await storage.RenameAsync(Key("нет"), "новое")
        );
        Assert.Empty(await List(storage, Key("")));
        await Put(storage, Key("исходный"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await storage.RenameAsync(Key("исходный"), "новое", cts.Token)
        );
        Assert.Equal("данные", await Read(storage, Key("исходный")));
    }

    [Fact]
    public async Task RenameTagUpdatesAllDescendantsAndLeavesOtherAreasUntouched()
    {
        var storage = CreateStorage();
        foreach (var area in Enum.GetValues<StorageArea>())
            await Put(storage, Key("Тег  e\u0301/Артикул/Файл", area));
        await Put(storage, Key("Тег другой/Файл"));
        await storage.RenameAsync(Key("ТЕГ É"), "тег é");
        foreach (var area in Enum.GetValues<StorageArea>())
        {
            var path = area == StorageArea.Catalog ? "тег é" : "Тег  e\u0301";
            var entries = await List(storage, Key("", area));
            Assert.Contains(entries, entry => entry.Key.Path == path + "/Артикул/Файл");
            Assert.Equal("данные", await Read(storage, Key(path + "/Артикул/Файл", area)));
        }
        Assert.Equal("данные", await Read(storage, Key("Тег другой/Файл")));
    }

    [Fact]
    public async Task RoundTripMetadataMissingAndReadOnlyStream()
    {
        var storage = CreateStorage();
        var key = Key("Тег/45к артикул/.typoerp.json");
        Assert.Null(await storage.GetMetadataAsync(key));
        await Assert.ThrowsAsync<FileNotFoundException>(async () =>
            await storage.OpenReadAsync(key)
        );
        var before = DateTimeOffset.UtcNow;
        await Put(storage, key);
        var metadata = Assert.IsType<StorageEntry>(await storage.GetMetadataAsync(key));
        Assert.Equal(Encoding.UTF8.GetByteCount("данные"), metadata.Length);
        Assert.InRange(metadata.LastModifiedUtc, before, DateTimeOffset.UtcNow);
        Assert.Equal("данные", await Read(storage, Key("тег/45к АРТИКУЛ/.TYPOERP.JSON")));
        await using var stream = await storage.OpenReadAsync(key);
        Assert.False(stream.CanWrite);
        Assert.Throws<NotSupportedException>(() => stream.WriteByte(1));
    }

    [Theory]
    [InlineData("ТЕГ/45к артикул/ФАЙЛ.txt")]
    [InlineData("Тег/45к  артикул/файл.txt")]
    [InlineData("тег/45к артикул/файл.txt/child")]
    [InlineData("тег/45к артикул")]
    public async Task CollisionNeverOverwritesExistingFile(string conflicting)
    {
        var storage = CreateStorage();
        var key = Key("тег/45к артикул/файл.txt");
        await Put(storage, key, "исходное");
        await Assert.ThrowsAsync<IOException>(() => Put(storage, Key(conflicting), "новое"));
        Assert.Equal("исходное", await Read(storage, key));
    }

    [Fact]
    public async Task UnicodeCanonicalCollisionIsRejected()
    {
        var storage = CreateStorage();
        await Put(storage, Key("тег/é.txt"));
        await Assert.ThrowsAsync<IOException>(() => Put(storage, Key("ТЕГ/e\u0301.txt")));
    }

    [Fact]
    public async Task ListingRespectsComponentPrefixAndAreaAndPreservesUnknownFiles()
    {
        var storage = CreateStorage();
        foreach (var area in Enum.GetValues<StorageArea>())
            await Put(storage, Key("тег/товар/unknown.bin", area));
        await Put(storage, Key("тег-другой/file"));
        var entries = await List(storage, Key("ТЕГ"));
        Assert.Equal(
            "тег/товар/unknown.bin",
            Assert.Single(entries, entry => entry.Kind == StorageEntryKind.File).Key.Path
        );
        Assert.Equal(
            2,
            (await List(storage, Key(""))).Count(entry => entry.Kind == StorageEntryKind.File)
        );
        foreach (
            var area in Enum.GetValues<StorageArea>().Where(area => area != StorageArea.Catalog)
        )
            Assert.Single(
                await List(storage, Key("", area)),
                entry => entry.Kind == StorageEntryKind.File
            );
    }

    [Fact]
    public async Task EmptyDirectoriesAreVisibleAndUnknownFilesPreventRemoval()
    {
        var storage = CreateStorage();
        await storage.CreateDirectoryAsync(Key("тег/пустой товар"));
        await storage.CreateDirectoryAsync(Key("ТЕГ/пустой товар"));
        Assert.Equal(
            StorageEntryKind.Directory,
            (await storage.GetMetadataAsync(Key("тег/пустой товар")))!.Kind
        );
        Assert.Equal(2, (await List(storage, Key(""))).Count);
        Assert.False(await storage.DeleteDirectoryIfEmptyAsync(Key("тег")));
        await Put(storage, Key("тег/пустой товар/unknown.bin"));
        Assert.False(await storage.DeleteDirectoryIfEmptyAsync(Key("тег/пустой товар")));
        await Assert.ThrowsAsync<IOException>(() => Put(storage, Key("тег/пустой товар")));
        await Assert.ThrowsAsync<IOException>(async () =>
            await storage.DeleteAsync(Key("тег/пустой товар"))
        );
        await storage.DeleteAsync(Key("тег/пустой товар/unknown.bin"));
        Assert.True(await storage.DeleteDirectoryIfEmptyAsync(Key("тег/пустой товар")));
        Assert.True(await storage.DeleteDirectoryIfEmptyAsync(Key("тег/пустой товар")));
        Assert.True(await storage.DeleteDirectoryIfEmptyAsync(Key("тег")));
        Assert.Empty(await List(storage, Key("")));
    }

    [Theory]
    [InlineData("Тег/Артикул", "ТЕГ/АРТИКУЛ", false)]
    [InlineData("Тег/Артикул", "ТЕГ/АРТИКУЛ", true)]
    [InlineData("Тег  один/Артикул  два", "Тег один/Артикул два", false)]
    [InlineData("Тег  один/Артикул  два", "Тег один/Артикул два", true)]
    [InlineData("Te\u0301g/Артику\u0306л", "Tég/Артикўл", false)]
    [InlineData("Te\u0301g/Артику\u0306л", "Tég/Артикўл", true)]
    public async Task DescendantsPreserveOriginalParentPaths(
        string original,
        string alias,
        bool automaticParents
    )
    {
        var storage = CreateStorage();
        if (automaticParents)
            await Put(storage, Key(original + "/исходный.txt"));
        else
            await storage.CreateDirectoryAsync(Key(original));
        var parentBefore = await storage.GetMetadataAsync(Key(original));
        await storage.CreateDirectoryAsync(Key(alias));
        Assert.Equal(parentBefore, await storage.GetMetadataAsync(Key(alias)));

        await Put(storage, Key(alias + "/Файл  e\u0301.txt"));
        await Put(storage, Key(alias + "/Новый  каталог/Вложенный/Файл.txt"));
        await storage.CreateDirectoryAsync(Key(alias + "/Пустой  каталог/Дочерний"));
        await storage.CreateDirectoryAsync(Key(alias + "/НОВЫЙ КАТАЛОГ/Другой"));
        await Put(storage, Key(alias + "/ПУСТОЙ КАТАЛОГ/файл.txt"));

        var expectedPaths = new[]
        {
            original + "/Файл  e\u0301.txt",
            original + "/Новый  каталог",
            original + "/Новый  каталог/Вложенный",
            original + "/Новый  каталог/Вложенный/Файл.txt",
            original + "/Новый  каталог/Другой",
            original + "/Пустой  каталог",
            original + "/Пустой  каталог/Дочерний",
            original + "/Пустой  каталог/файл.txt",
        };
        var descendants = await List(storage, Key(alias));
        Assert.Equal(expectedPaths.Length + (automaticParents ? 1 : 0), descendants.Count);
        foreach (var path in expectedPaths)
        {
            var entry = Assert.Single(descendants, entry => entry.Key.Path == path);
            Assert.Equal(entry, await storage.GetMetadataAsync(Key(path)));
        }
        Assert.Equal("данные", await Read(storage, Key(alias + "/ФАЙЛ É.TXT")));
        Assert.Equal(parentBefore, await storage.GetMetadataAsync(Key(original)));

        var tree = await List(storage, Key(""));
        foreach (var entry in tree)
        {
            var separator = entry.Key.Path.LastIndexOf('/');
            if (separator < 0)
                continue;
            var parent = Assert.Single(tree, item => item.Key.Path == entry.Key.Path[..separator]);
            Assert.Equal(StorageEntryKind.Directory, parent.Kind);
        }
    }

    [Fact]
    public async Task DirectoryCreationCannotReplaceFileOrUseFileAsParent()
    {
        var storage = CreateStorage();
        await Put(storage, Key("file"));
        await Assert.ThrowsAsync<IOException>(async () =>
            await storage.CreateDirectoryAsync(Key("FILE"))
        );
        await Assert.ThrowsAsync<IOException>(async () =>
            await storage.CreateDirectoryAsync(Key("file/child"))
        );
        await Assert.ThrowsAsync<IOException>(async () =>
            await storage.DeleteDirectoryIfEmptyAsync(Key("file"))
        );
        Assert.Equal("данные", await Read(storage, Key("file")));
    }

    [Fact]
    public async Task DeleteIsIdempotentAndDoesNotDeleteOtherFiles()
    {
        var storage = CreateStorage();
        await Put(storage, Key("a/file"));
        await Put(storage, Key("a/unknown"));
        await storage.DeleteAsync(Key("A/FILE"));
        await storage.DeleteAsync(Key("a/file"));
        Assert.Null(await storage.GetMetadataAsync(Key("a/file")));
        Assert.Single(await List(storage, Key("a")));
    }

    [Fact]
    public async Task StreamLimitUsesActualBytesAndAcceptsExactLimit()
    {
        var storage = CreateStorage();
        using var source = new NonSeekableStream(new byte[4]);
        await Assert.ThrowsAsync<IOException>(async () =>
            await storage.CreateAsync(Key("large"), source, 3)
        );
        using var exact = new NonSeekableStream(new byte[3]);
        await storage.CreateAsync(Key("exact"), exact, 3);
        Assert.Equal(3, (await storage.GetMetadataAsync(Key("exact")))!.Length);
        using var empty = new MemoryStream();
        await storage.CreateAsync(Key("empty"), empty, 0);
    }

    [Fact]
    public async Task CancelledOperationsReportCancellation()
    {
        var storage = CreateStorage();
        await Put(storage, Key("file"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using var source = new MemoryStream([1]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await storage.CreateDirectoryAsync(Key("empty"), cts.Token)
        );
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await storage.DeleteDirectoryIfEmptyAsync(Key("empty"), cts.Token)
        );
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await storage.CreateAsync(Key("new"), source, 1, cts.Token)
        );
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await storage.DeleteAsync(Key("file"), cts.Token)
        );
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await storage.GetMetadataAsync(Key("file"), cts.Token)
        );
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await storage.OpenReadAsync(Key("file"), cts.Token)
        );
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var entry in storage.EnumerateAsync(Key(""), cts.Token)) { }
        });
        Assert.Equal("данные", await Read(storage, Key("file")));
    }

    private sealed class NonSeekableStream(byte[] content) : MemoryStream(content)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
    }
}

public sealed class FakeStorageContractTests : StorageContractTests
{
    protected override IStorage CreateStorage() => new FakeStorage();
}

public sealed class StorageKeyTests
{
    [Theory]
    [InlineData("/root")]
    [InlineData("../file")]
    [InlineData("a/../file")]
    [InlineData("a/./file")]
    [InlineData("a//file")]
    [InlineData("a/")]
    [InlineData("C:/file")]
    [InlineData("a\\file")]
    [InlineData("a/CON.txt")]
    [InlineData("a/file.")]
    [InlineData("a/file ")]
    [InlineData("a/\nfile")]
    public void DangerousOrNonPortableKeysAreRejected(string path) =>
        Assert.Throws<ArgumentException>(() => new StorageKey(StorageArea.Catalog, path));

    [Fact]
    public void InvalidUnicodeAndExcessiveComponentAreRejected()
    {
        Assert.Throws<ArgumentException>(() => new StorageKey(StorageArea.Catalog, "\ud800"));
        Assert.Throws<ArgumentException>(() =>
            new StorageKey(StorageArea.Catalog, new string('a', 256))
        );
    }
}
