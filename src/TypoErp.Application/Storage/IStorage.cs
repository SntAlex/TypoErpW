namespace TypoErp.Application.Storage;

public enum StorageEntryKind
{
    File,
    Directory,
}

public sealed record StorageEntry(
    StorageKey Key,
    long Length,
    DateTimeOffset LastModifiedUtc,
    StorageEntryKind Kind = StorageEntryKind.File
);

/// <summary>
/// Все ошибки I/O и отмена передаются вызывающему коду. Неполный обход не является
/// снимком отсутствующих файлов. Обход включает каталоги (в том числе пустые) и неизвестные файлы.
/// Физические корни разрешает и проверяет адаптер. Отсутствующий источник — ошибка.
/// </summary>
public interface IStorage
{
    /// <summary>Рекурсивный обход потомков префикса компонентов (без самого префикса).
    /// Полнота подтверждается только завершением; согласованный снимок при конкурентной записи не обещается.</summary>
    IAsyncEnumerable<StorageEntry> EnumerateAsync(
        StorageKey prefix,
        CancellationToken cancellationToken = default
    );

    /// <summary>null только при отсутствии записи; недоступность источника — исключение.</summary>
    ValueTask<StorageEntry?> GetMetadataAsync(
        StorageKey key,
        CancellationToken cancellationToken = default
    );

    /// <summary>Поток принадлежит вызывающему коду; отсутствие файла — FileNotFoundException.</summary>
    ValueTask<Stream> OpenReadAsync(StorageKey key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Создать файл без перезаписи нормализованного ключа. Входной поток остаётся открытым.
    /// maxBytes ограничивает фактически прочитанный объём, включая потоки без Length.
    /// Ошибка может означать применённое изменение: перед повтором нужна сверка состояния.
    /// Адаптер может иметь меньший технический лимит. Атомарность не предполагается.
    /// </summary>
    ValueTask CreateAsync(
        StorageKey key,
        Stream source,
        long maxBytes,
        CancellationToken cancellationToken = default
    );

    /// <summary>Идемпотентно создать каталог и его родителей без замены файла.</summary>
    ValueTask CreateDirectoryAsync(StorageKey key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Переименовать файл или каталог в том же родителе. newName — один переносимый
    /// компонент. Источник разрешается по нормализованному ключу; исходные имена
    /// родителей и суффиксы потомков сохраняются. Смена регистра/NFC/пробелов
    /// собственного имени разрешена, замена другого объекта запрещена.
    /// Отсутствующий источник — FileNotFoundException. Атомарность группы файлов
    /// не обещается; ошибка/отмена требуют сверки перед повтором.
    /// </summary>
    ValueTask RenameAsync(
        StorageKey source,
        string newName,
        CancellationToken cancellationToken = default
    );

    /// <summary>Удалить только пустой каталог; false при наличии любых записей, отсутствие — true.</summary>
    ValueTask<bool> DeleteDirectoryIfEmptyAsync(
        StorageKey key,
        CancellationToken cancellationToken = default
    );

    /// <summary>Удаление одного файла; отсутствие — успех. Ошибка требует сверки перед повтором.</summary>
    ValueTask DeleteAsync(StorageKey key, CancellationToken cancellationToken = default);
}
