using TypoErp.Domain.Catalog.Names;

namespace TypoErp.Application.Storage;

public enum StorageArea
{
    Catalog,
    Staging,
    Trash,
    Quarantine,
    Exports,
}

/// <summary>Переносимый относительный ключ. Пустой путь обозначает корень области.</summary>
public sealed record StorageKey
{
    public StorageArea Area { get; }
    public string Path { get; }
    public string NormalizedPath { get; }

    public StorageKey(StorageArea area, string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!Enum.IsDefined(area))
            throw new ArgumentOutOfRangeException(nameof(area));
        if (
            path.Length > 0
            && path.Split('/')
                .Any(component =>
                    PortableNameRules.ValidateComponent(component, new NameLimits()).Count > 0
                )
        )
            throw new ArgumentException(
                "Ключ содержит непереносимый или опасный компонент пути.",
                nameof(path)
            );
        Area = area;
        Path = path;
        NormalizedPath = string.Join('/', path.Split('/').Select(NameNormalizer.Normalize));
    }

    public void RequireEntry()
    {
        if (Path.Length == 0)
            throw new ArgumentException("Для операции требуется непустой ключ записи.");
    }
}
