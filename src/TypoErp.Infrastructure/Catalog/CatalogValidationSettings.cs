using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TypoErp.Application.Catalog.Synchronization;
using TypoErp.Domain.Catalog.Names;
using TypoErp.Domain.Catalog.Products;

namespace TypoErp.Infrastructure.Catalog;

public sealed class CatalogValidationSettingsRecord
{
    public int Id { get; set; } = 1;
    public string ValidationJson { get; set; } = "{}";
}

// Internal stage. Saving requires the caller's authorization, coordinator and transaction.
public static class CatalogValidationSettings
{
    public static async Task<ProductValidationOptions> ReadAsync(
        CatalogDbContext db,
        CancellationToken cancellationToken = default
    )
    {
        return (await ReadSynchronizationAsync(db, cancellationToken)).Validation;
    }

    public static async Task<CatalogSynchronizationSettings> ReadSynchronizationAsync(
        CatalogDbContext db,
        CancellationToken cancellationToken = default
    )
    {
        var json = await db
            .ValidationSettings.AsNoTracking()
            .Select(record => record.ValidationJson)
            .SingleOrDefaultAsync(cancellationToken);
        var options = json is null
            ? new ProductValidationOptions()
            : JsonSerializer.Deserialize<ProductValidationOptions>(json)
                ?? throw new InvalidOperationException("Повреждены настройки валидации каталога.");
        Validate(options);
        var enabled = false;
        if (json is not null)
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.TryGetProperty("AutoNormalizeNames", out var value))
            {
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidOperationException(
                        "Повреждена настройка автонормализации каталога."
                    );
                enabled = value.GetBoolean();
            }
        }
        return new(options, enabled);
    }

    public static async Task SaveAsync(
        CatalogDbContext db,
        ProductValidationOptions options,
        CancellationToken cancellationToken = default,
        bool? autoNormalizeNames = null
    )
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Изменение настроек требует транзакции.");
        Validate(options);
        var document = JsonSerializer.SerializeToNode(options)!;
        if (autoNormalizeNames is not null)
            document["AutoNormalizeNames"] = autoNormalizeNames.Value;
        var json = document.ToJsonString();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO catalog."ValidationSettings" ("Id", "ValidationJson")
            VALUES (1, CAST({json} AS jsonb))
            ON CONFLICT ("Id") DO UPDATE SET "ValidationJson" = catalog."ValidationSettings"."ValidationJson" || EXCLUDED."ValidationJson"
            """,
            cancellationToken
        );
    }

    internal static void Validate(ProductValidationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (
            options.NameLimits is null
            || options.ImageExtensions is null
            || options.VideoExtensions is null
            || options.IgnoredFileNames is null
        )
            throw new ArgumentException("Не заполнены настройки валидации каталога.");
        options.NameLimits.Validate();
        foreach (
            var value in options
                .ImageExtensions.Concat(options.VideoExtensions)
                .Concat(options.IgnoredFileNames)
        )
        {
            if (value is null)
                throw new ArgumentException("Список настроек содержит пустое значение.");
            _ = NameNormalizer.Normalize(value);
        }
    }
}
