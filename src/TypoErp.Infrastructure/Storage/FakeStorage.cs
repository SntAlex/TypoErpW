using System.Runtime.CompilerServices;
using TypoErp.Application.Storage;

namespace TypoErp.Infrastructure.Storage;

public enum StorageFaultPoint
{
    Enumerate,
    EnumerateEntry,
    Metadata,
    OpenRead,
    ReadChunk,
    BeforeCreate,
    WriteChunk,
    AfterCreate,
    BeforeDelete,
    AfterDelete,
    BeforeCreateDirectory,
    AfterCreateDirectory,
    BeforeDeleteDirectory,
    AfterDeleteDirectory,
    BeforeRename,
    AfterRename,
}

/// <summary>
/// Ограниченный памятью тестовый адаптер. Данные живут только в экземпляре.
/// Hook позволяет выбросить исключение в заданной точке; при ReadChunk/WriteChunk
/// предшествующие порции уже могли быть прочитаны. После Create/Delete состояние изменено.
/// </summary>
public sealed class FakeStorage : IStorage
{
    private sealed record StoredFile(StorageEntry Entry, byte[] Content);

    private readonly object gate = new();
    private readonly Dictionary<(StorageArea, string), StoredFile> files = new();
    private readonly Dictionary<(StorageArea, string), StorageEntry> directories = new();
    private readonly long maxFileBytes;
    private readonly long maxTotalBytes;
    private readonly Action<StorageFaultPoint, StorageKey>? fault;
    private long totalBytes;

    public FakeStorage(
        long maxFileBytes = 16 * 1024 * 1024,
        long maxTotalBytes = 64 * 1024 * 1024,
        Action<StorageFaultPoint, StorageKey>? fault = null
    )
    {
        if (maxFileBytes <= 0 || maxFileBytes > int.MaxValue || maxTotalBytes <= 0)
            throw new ArgumentOutOfRangeException(
                nameof(maxFileBytes),
                "Лимиты памяти должны быть положительными; файл — не более Int32.MaxValue байтов."
            );
        this.maxFileBytes = maxFileBytes;
        this.maxTotalBytes = maxTotalBytes;
        this.fault = fault;
    }

    public async IAsyncEnumerable<StorageEntry> EnumerateAsync(
        StorageKey prefix,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        fault?.Invoke(StorageFaultPoint.Enumerate, prefix);
        StorageEntry[] snapshot;
        lock (gate)
            snapshot = files
                .Values.Select(file => file.Entry)
                .Concat(directories.Values)
                .Where(entry =>
                    entry.Key.Area == prefix.Area
                    && (
                        prefix.Path.Length == 0
                        || entry.Key.NormalizedPath.StartsWith(
                            prefix.NormalizedPath + "/",
                            StringComparison.Ordinal
                        )
                    )
                )
                .OrderBy(entry => entry.Key.NormalizedPath, StringComparer.Ordinal)
                .ToArray();
        foreach (var entry in snapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            fault?.Invoke(StorageFaultPoint.EnumerateEntry, entry.Key);
            yield return entry;
        }
        await Task.CompletedTask;
    }

    public ValueTask<StorageEntry?> GetMetadataAsync(
        StorageKey key,
        CancellationToken cancellationToken = default
    )
    {
        key.RequireEntry();
        cancellationToken.ThrowIfCancellationRequested();
        fault?.Invoke(StorageFaultPoint.Metadata, key);
        lock (gate)
            return ValueTask.FromResult(
                files.GetValueOrDefault(Id(key))?.Entry ?? directories.GetValueOrDefault(Id(key))
            );
    }

    public ValueTask<Stream> OpenReadAsync(
        StorageKey key,
        CancellationToken cancellationToken = default
    )
    {
        key.RequireEntry();
        cancellationToken.ThrowIfCancellationRequested();
        fault?.Invoke(StorageFaultPoint.OpenRead, key);
        lock (gate)
        {
            if (directories.ContainsKey(Id(key)))
                throw new IOException("Ключ обозначает каталог, а не файл.");
            if (!files.TryGetValue(Id(key), out var file))
                throw new FileNotFoundException("Файл хранилища не найден.");
            return ValueTask.FromResult<Stream>(
                new ReadStream(file.Content, () => fault?.Invoke(StorageFaultPoint.ReadChunk, key))
            );
        }
    }

    public async ValueTask CreateAsync(
        StorageKey key,
        Stream source,
        long maxBytes,
        CancellationToken cancellationToken = default
    )
    {
        key.RequireEntry();
        ArgumentNullException.ThrowIfNull(source);
        if (maxBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        cancellationToken.ThrowIfCancellationRequested();
        fault?.Invoke(StorageFaultPoint.BeforeCreate, key);
        lock (gate)
            CheckCollision(key);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        var limit = Math.Min(maxBytes, Math.Min(maxFileBytes, maxTotalBytes));
        while (true)
        {
            var count = await source.ReadAsync(
                chunk.AsMemory(0, (int)Math.Min(chunk.Length, limit - buffer.Length + 1)),
                cancellationToken
            );
            cancellationToken.ThrowIfCancellationRequested();
            if (count == 0)
                break;
            if (buffer.Length + count > limit)
                throw new IOException("Превышен лимит размера файла FakeStorage.");
            fault?.Invoke(StorageFaultPoint.WriteChunk, key);
            await buffer.WriteAsync(chunk.AsMemory(0, count), cancellationToken);
        }
        var content = buffer.ToArray();
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckCollision(key);
            if (totalBytes + content.Length > maxTotalBytes)
                throw new IOException("Превышен общий лимит памяти FakeStorage.");
            var storedKey = CreateParents(key);
            files.Add(
                Id(storedKey),
                new(new(storedKey, content.LongLength, DateTimeOffset.UtcNow), content)
            );
            totalBytes += content.LongLength;
        }
        fault?.Invoke(StorageFaultPoint.AfterCreate, key);
    }

    public ValueTask DeleteAsync(StorageKey key, CancellationToken cancellationToken = default)
    {
        key.RequireEntry();
        cancellationToken.ThrowIfCancellationRequested();
        fault?.Invoke(StorageFaultPoint.BeforeDelete, key);
        lock (gate)
        {
            if (directories.ContainsKey(Id(key)))
                throw new IOException("Для каталога требуется удаление пустого каталога.");
            if (files.Remove(Id(key), out var file))
                totalBytes -= file.Content.LongLength;
        }
        fault?.Invoke(StorageFaultPoint.AfterDelete, key);
        return ValueTask.CompletedTask;
    }

    public ValueTask CreateDirectoryAsync(
        StorageKey key,
        CancellationToken cancellationToken = default
    )
    {
        key.RequireEntry();
        cancellationToken.ThrowIfCancellationRequested();
        fault?.Invoke(StorageFaultPoint.BeforeCreateDirectory, key);
        lock (gate)
        {
            if (
                files.Keys.Any(existing =>
                    existing.Item1 == key.Area
                    && (
                        existing.Item2 == key.NormalizedPath
                        || key.NormalizedPath.StartsWith(
                            existing.Item2 + "/",
                            StringComparison.Ordinal
                        )
                    )
                )
            )
                throw new IOException("Ключ каталога занят файлом.");
            var storedKey = CreateParents(key);
            directories.TryAdd(
                Id(storedKey),
                new(storedKey, 0, DateTimeOffset.UtcNow, StorageEntryKind.Directory)
            );
        }
        fault?.Invoke(StorageFaultPoint.AfterCreateDirectory, key);
        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> DeleteDirectoryIfEmptyAsync(
        StorageKey key,
        CancellationToken cancellationToken = default
    )
    {
        key.RequireEntry();
        cancellationToken.ThrowIfCancellationRequested();
        fault?.Invoke(StorageFaultPoint.BeforeDeleteDirectory, key);
        lock (gate)
        {
            if (files.ContainsKey(Id(key)))
                throw new IOException("Ключ обозначает файл, а не каталог.");
            if (
                files
                    .Keys.Concat(directories.Keys)
                    .Any(existing =>
                        existing.Item1 == key.Area
                        && existing.Item2.StartsWith(
                            key.NormalizedPath + "/",
                            StringComparison.Ordinal
                        )
                    )
            )
                return ValueTask.FromResult(false);
            directories.Remove(Id(key));
        }
        fault?.Invoke(StorageFaultPoint.AfterDeleteDirectory, key);
        return ValueTask.FromResult(true);
    }

    public ValueTask RenameAsync(
        StorageKey source,
        string newName,
        CancellationToken cancellationToken = default
    )
    {
        source.RequireEntry();
        var component = new StorageKey(source.Area, newName);
        component.RequireEntry();
        if (newName.Contains('/'))
            throw new ArgumentException(
                "Новое имя должно быть одним компонентом.",
                nameof(newName)
            );
        cancellationToken.ThrowIfCancellationRequested();
        fault?.Invoke(StorageFaultPoint.BeforeRename, source);
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var original =
                files.GetValueOrDefault(Id(source))?.Entry
                ?? directories.GetValueOrDefault(Id(source))
                ?? throw new FileNotFoundException("Объект хранилища не найден.");
            var path = original.Key.Path;
            var target = new StorageKey(source.Area, path[..(path.LastIndexOf('/') + 1)] + newName);
            if (Id(source) != Id(target))
                CheckCollision(target);

            bool IsSource(StorageKey key) =>
                key.Area == source.Area
                && (
                    key.NormalizedPath == source.NormalizedPath
                    || key.NormalizedPath.StartsWith(
                        source.NormalizedPath + "/",
                        StringComparison.Ordinal
                    )
                );
            StorageEntry Rename(StorageEntry entry) =>
                entry with
                {
                    Key = new StorageKey(source.Area, target.Path + entry.Key.Path[path.Length..]),
                };

            // Prepare every descendant key before mutating; content arrays are retained.
            var movedFiles = files
                .Values.Where(file => IsSource(file.Entry.Key))
                .Select(file => (Original: file, Target: file with { Entry = Rename(file.Entry) }))
                .ToArray();
            var movedDirectories = directories
                .Values.Where(entry => IsSource(entry.Key))
                .Select(entry => (Original: entry, Target: Rename(entry)))
                .ToArray();
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var item in movedFiles)
                files.Remove(Id(item.Original.Entry.Key));
            foreach (var item in movedDirectories)
                directories.Remove(Id(item.Original.Key));
            foreach (var item in movedFiles)
                files.Add(Id(item.Target.Entry.Key), item.Target);
            foreach (var item in movedDirectories)
                directories.Add(Id(item.Target.Key), item.Target);
        }
        fault?.Invoke(StorageFaultPoint.AfterRename, source);
        return ValueTask.CompletedTask;
    }

    // Вызывается под gate: исходные имена родителей разрешаются при публикации записи.
    private StorageKey CreateParents(StorageKey key)
    {
        var components = key.Path.Split('/');
        var parentPath = "";
        for (var index = 0; index < components.Length - 1; index++)
        {
            var parent = new StorageKey(key.Area, parentPath + components[index]);
            if (!directories.TryGetValue(Id(parent), out var entry))
            {
                entry = new(parent, 0, DateTimeOffset.UtcNow, StorageEntryKind.Directory);
                directories.Add(Id(parent), entry);
            }
            parentPath = entry.Key.Path + "/";
        }
        return new StorageKey(key.Area, parentPath + components[^1]);
    }

    private static (StorageArea, string) Id(StorageKey key) => (key.Area, key.NormalizedPath);

    private void CheckCollision(StorageKey key)
    {
        if (
            directories.ContainsKey(Id(key))
            || files.Keys.Any(existing =>
                existing.Item1 == key.Area
                && (
                    existing.Item2 == key.NormalizedPath
                    || existing.Item2.StartsWith(key.NormalizedPath + "/", StringComparison.Ordinal)
                    || key.NormalizedPath.StartsWith(existing.Item2 + "/", StringComparison.Ordinal)
                )
            )
        )
            throw new IOException("Ключ занят файлом или каталогом; перезапись запрещена.");
    }

    private sealed class ReadStream(byte[] content, Action beforeRead) : Stream
    {
        private readonly MemoryStream inner = new(content, writable: false);
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) =>
            throw new NotSupportedException("Поток доступен только для чтения.");

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException("Поток доступен только для чтения.");

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            beforeRead();
            return inner.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            beforeRead();
            return inner.Read(buffer);
        }

        public override int ReadByte()
        {
            beforeRead();
            return inner.ReadByte();
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken
        ) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void CopyTo(Stream destination, int bufferSize)
        {
            ArgumentNullException.ThrowIfNull(destination);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bufferSize);
            var buffer = new byte[bufferSize];
            int count;
            while ((count = Read(buffer)) > 0)
                destination.Write(buffer, 0, count);
        }

        public override async Task CopyToAsync(
            Stream destination,
            int bufferSize,
            CancellationToken cancellationToken
        )
        {
            ArgumentNullException.ThrowIfNull(destination);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bufferSize);
            var buffer = new byte[bufferSize];
            int count;
            while ((count = await ReadAsync(buffer, cancellationToken)) > 0)
                await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
        }
    }
}
