using System.Security.Cryptography;
using TypoErp.Application.Storage;

namespace TypoErp.Application.Catalog.Synchronization;

public sealed record CatalogFileHash(
    StorageEntry Observation,
    string Sha256,
    DateTimeOffset CheckedAt
);

// Internal read step. The caller owns authorization, the catalog gate and persistence.
// Metadata checks detect observable changes, but IStorage does not promise a stable
// snapshot against external writes. The result describes the bytes actually read.
public sealed class CatalogFileHasher(IStorage storage, TimeProvider timeProvider)
{
    public async Task<CatalogFileHash> HashAsync(
        StorageEntry observation,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(observation);
        observation.Key.RequireEntry();
        if (observation.Kind != StorageEntryKind.File || observation.Length < 0)
            throw new ArgumentException(
                "Для проверки требуется файл с неотрицательным размером.",
                nameof(observation)
            );
        cancellationToken.ThrowIfCancellationRequested();
        await RequireUnchangedAsync(observation, cancellationToken);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long remaining = observation.Length;
        await using (var stream = await storage.OpenReadAsync(observation.Key, cancellationToken))
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Probe EOF, reading at most one byte beyond the observed size.
                var requested = remaining >= buffer.Length ? buffer.Length : (int)remaining + 1;
                var count = await stream.ReadAsync(
                    buffer.AsMemory(0, requested),
                    cancellationToken
                );
                cancellationToken.ThrowIfCancellationRequested();
                if (count == 0)
                {
                    if (remaining != 0)
                        throw new IOException("Содержимое файла короче наблюдённого размера.");
                    break;
                }
                if (count > remaining)
                    throw new IOException("Содержимое файла превышает наблюдённый размер.");
                hash.AppendData(buffer, 0, count);
                remaining -= count;
            }
        }

        await RequireUnchangedAsync(observation, cancellationToken);
        return new(
            observation,
            Convert.ToHexStringLower(hash.GetHashAndReset()),
            timeProvider.GetUtcNow()
        );
    }

    private async Task RequireUnchangedAsync(
        StorageEntry observation,
        CancellationToken cancellationToken
    )
    {
        var current = await storage.GetMetadataAsync(observation.Key, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (current != observation)
            throw new IOException(
                "Файл отсутствует или его метаданные изменились. Повторите сверку."
            );
    }
}
