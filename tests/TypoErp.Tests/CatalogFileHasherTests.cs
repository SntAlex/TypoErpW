using System.Security.Cryptography;
using System.Text;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Application.Storage;
using TypoErp.Infrastructure.Storage;

namespace TypoErp.Tests;

public sealed class CatalogFileHasherTests
{
    private static readonly StorageEntry Observation = new(
        new(StorageArea.Catalog, "Тег/45к Товар/card_1.pdf"),
        3,
        DateTimeOffset.UnixEpoch
    );

    [Theory]
    [InlineData("", "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")]
    [InlineData("abc", "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")]
    public async Task ReadsFakeStorageAndReturnsKnownSha256(string content, string expected)
    {
        var storage = new FakeStorage();
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(content));
        await storage.CreateAsync(Observation.Key, input, input.Length);
        var observed = (await storage.GetMetadataAsync(Observation.Key))!;
        var started = DateTimeOffset.UtcNow;
        var result = await new CatalogFileHasher(storage, TimeProvider.System).HashAsync(observed);
        Assert.Equal(expected, result.Sha256);
        Assert.Equal(observed, result.Observation);
        Assert.InRange(result.CheckedAt, started, DateTimeOffset.UtcNow);
        Assert.Equal(observed, await storage.GetMetadataAsync(Observation.Key));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(65535)]
    [InlineData(65536)]
    [InlineData(65537)]
    [InlineData(8 * 1024 * 1024)]
    public async Task ShortNonSeekReadsUseBoundedBufferAndDisposeStream(int size)
    {
        var observed = Observation with { Length = size };
        var stream = new GeneratedStream(size);
        var storage = new ReadStorage(observed, stream);
        var result = await new CatalogFileHasher(storage, TimeProvider.System).HashAsync(observed);
        // Reference digest of the same data; production stream never allocates the entire file.
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(new byte[size])), result.Sha256);
        Assert.Equal(size, stream.BytesRead);
        Assert.InRange(stream.LargestRequest, 1, 65536);
        Assert.True(stream.Disposed);
        Assert.Equal(2, storage.MetadataCalls);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("size")]
    [InlineData("time")]
    [InlineData("directory")]
    [InlineData("path")]
    [InlineData("area")]
    public async Task RejectsChangedObservationBeforeOpeningStream(string change)
    {
        var storage = new ReadStorage(Observation, new GeneratedStream(3))
        {
            Metadata = _ => Changed(change),
        };
        await Assert.ThrowsAsync<IOException>(() => Hasher(storage).HashAsync(Observation));
        Assert.Equal(0, storage.Opens);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("size")]
    [InlineData("time")]
    [InlineData("directory")]
    [InlineData("path")]
    public async Task RejectsChangedObservationAfterReadingAndDisposesStream(string change)
    {
        var stream = new GeneratedStream(3);
        var storage = new ReadStorage(Observation, stream)
        {
            Metadata = call => call == 1 ? Observation : Changed(change),
        };
        await Assert.ThrowsAsync<IOException>(() => Hasher(storage).HashAsync(Observation));
        Assert.Equal(3, stream.BytesRead);
        Assert.True(stream.Disposed);
    }

    private static StorageEntry? Changed(string change) =>
        change switch
        {
            "missing" => null,
            "size" => Observation with { Length = 4 },
            "time" => Observation with
            {
                LastModifiedUtc = Observation.LastModifiedUtc.AddSeconds(1),
            },
            "directory" => Observation with { Kind = StorageEntryKind.Directory },
            "area" => Observation with { Key = new(StorageArea.Trash, Observation.Key.Path) },
            _ => Observation with { Key = new(StorageArea.Catalog, "Другой.pdf") },
        };

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(1000000)]
    public async Task RejectsLengthMismatchEvenWhenMetadataMatches(long actualLength)
    {
        var stream = new GeneratedStream(actualLength);
        var storage = new ReadStorage(Observation, stream);
        await Assert.ThrowsAsync<IOException>(() => Hasher(storage).HashAsync(Observation));
        Assert.InRange(stream.BytesRead, 2, 4);
        Assert.True(stream.Disposed);
    }

    [Theory]
    [InlineData("before")]
    [InlineData("open")]
    [InlineData("read")]
    [InlineData("after")]
    [InlineData("dispose")]
    public async Task PropagatesIoFailureWithoutReturningHash(string point)
    {
        var error = new IOException("Тестовый сбой.");
        var stream = new GeneratedStream(3)
        {
            OnRead = point == "read" ? () => throw error : null,
            DisposeError = point == "dispose" ? error : null,
        };
        var storage = new ReadStorage(Observation, stream)
        {
            OpenError = point == "open" ? error : null,
            Metadata = call =>
                (point == "before" && call == 1) || (point == "after" && call == 2)
                    ? throw error
                    : Observation,
        };
        Assert.Same(
            error,
            await Assert.ThrowsAsync<IOException>(() => Hasher(storage).HashAsync(Observation))
        );
        Assert.Equal(point is "read" or "after" or "dispose", stream.Disposed);
    }

    [Theory]
    [InlineData("before")]
    [InlineData("open")]
    [InlineData("read")]
    [InlineData("after")]
    public async Task CancellationNeverReturnsSuccessEvenIfAdapterIgnoresToken(string point)
    {
        using var cts = new CancellationTokenSource();
        var stream = new GeneratedStream(3) { OnRead = point == "read" ? cts.Cancel : null };
        var storage = new ReadStorage(Observation, stream)
        {
            OnOpen = point == "open" ? cts.Cancel : null,
            Metadata = call =>
            {
                if (point == "after" && call == 2)
                    cts.Cancel();
                return Observation;
            },
        };
        if (point == "before")
            cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Hasher(storage).HashAsync(Observation, cts.Token)
        );
        Assert.Equal(point != "before", stream.Disposed);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("negative")]
    [InlineData("root")]
    public async Task RejectsInvalidInputWithoutIo(string input)
    {
        var storage = new ReadStorage(Observation, new GeneratedStream(3));
        var observed = input switch
        {
            "directory" => Observation with { Kind = StorageEntryKind.Directory },
            "negative" => Observation with { Length = -1 },
            _ => Observation with { Key = new(StorageArea.Catalog, "") },
        };
        await Assert.ThrowsAnyAsync<ArgumentException>(() => Hasher(storage).HashAsync(observed));
        Assert.Equal(0, storage.MetadataCalls);
        Assert.Equal(0, storage.Opens);
    }

    [Fact]
    public async Task FullRereadDetectsDifferentBytesWithIdenticalMetadata()
    {
        var first = await Hasher(new ReadStorage(Observation, new GeneratedStream(3)))
            .HashAsync(Observation);
        var second = await Hasher(new ReadStorage(Observation, new GeneratedStream(3, 1)))
            .HashAsync(Observation);
        Assert.Equal(first.Observation, second.Observation);
        Assert.NotEqual(first.Sha256, second.Sha256);
    }

    private static CatalogFileHasher Hasher(IStorage storage) => new(storage, TimeProvider.System);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailureAfterPartialReadDisposesWithoutReturningPartialDigest(bool cancel)
    {
        using var cts = new CancellationTokenSource();
        var reads = 0;
        var stream = new GeneratedStream(10000)
        {
            OnRead = () =>
            {
                if (++reads != 2)
                    return;
                if (cancel)
                    cts.Cancel();
                else
                    throw new IOException("Сбой после первой порции.");
            },
        };
        var observed = Observation with { Length = 10000 };
        var storage = new ReadStorage(observed, stream);
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                Hasher(storage).HashAsync(observed, cts.Token)
            );
        else
            await Assert.ThrowsAsync<IOException>(() => Hasher(storage).HashAsync(observed));
        Assert.InRange(stream.BytesRead, 997, 1994);
        Assert.True(stream.Disposed);
        Assert.Equal(1, storage.MetadataCalls);
    }

    [Fact]
    public async Task MaximumObservedLengthDoesNotOverflowReadLimit()
    {
        var observed = Observation with { Length = long.MaxValue };
        var stream = new GeneratedStream(0);
        await Assert.ThrowsAsync<IOException>(() =>
            Hasher(new ReadStorage(observed, stream)).HashAsync(observed)
        );
        Assert.Equal(65536, stream.LargestRequest);
        Assert.True(stream.Disposed);
    }

    private sealed class GeneratedStream(long length, byte value = 0) : Stream
    {
        public long BytesRead { get; private set; }
        public int LargestRequest { get; private set; }
        public bool Disposed { get; private set; }
        public Action? OnRead { get; init; }
        public IOException? DisposeError { get; init; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            LargestRequest = Math.Max(LargestRequest, buffer.Length);
            OnRead?.Invoke();
            var count = (int)Math.Min(Math.Min(997, buffer.Length), length - BytesRead);
            buffer.Span[..count].Fill(value);
            BytesRead += count;
            return ValueTask.FromResult(count);
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
            if (DisposeError is not null)
                throw DisposeError;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    private sealed class ReadStorage(StorageEntry observation, Stream stream) : IStorage
    {
        public Func<int, StorageEntry?> Metadata { get; init; } = _ => observation;
        public int MetadataCalls { get; private set; }
        public int Opens { get; private set; }
        public IOException? OpenError { get; init; }
        public Action? OnOpen { get; init; }

        public ValueTask<StorageEntry?> GetMetadataAsync(
            StorageKey key,
            CancellationToken cancellationToken = default
        ) => ValueTask.FromResult(Metadata(++MetadataCalls));

        public ValueTask<Stream> OpenReadAsync(
            StorageKey key,
            CancellationToken cancellationToken = default
        )
        {
            Opens++;
            OnOpen?.Invoke();
            if (OpenError is not null)
                throw OpenError;
            return ValueTask.FromResult(stream);
        }

        public IAsyncEnumerable<StorageEntry> EnumerateAsync(
            StorageKey prefix,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public ValueTask CreateAsync(
            StorageKey key,
            Stream source,
            long maxBytes,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public ValueTask CreateDirectoryAsync(
            StorageKey key,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public ValueTask RenameAsync(
            StorageKey source,
            string newName,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public ValueTask<bool> DeleteDirectoryIfEmptyAsync(
            StorageKey key,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public ValueTask DeleteAsync(
            StorageKey key,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();
    }
}
