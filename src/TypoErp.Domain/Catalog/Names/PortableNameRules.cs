using System.Text;

namespace TypoErp.Domain.Catalog.Names;

public static class PortableNameRules
{
    public const int PrimaryTagMaxCharacters = 200;
    public const int SkuMaxCharacters = 60;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static bool IsForbidden(char value) =>
        char.IsControl(value) || "<>:\"/\\|?*".Contains(value);

    public static string RemoveForbiddenCharacters(string value) =>
        new(value.Where(character => !IsForbidden(character)).ToArray());

    public static IReadOnlyList<NameIssue> ValidateComponent(
        string value,
        NameLimits limits,
        int? businessMaxCharacters = null
    )
    {
        ArgumentNullException.ThrowIfNull(value);
        limits.Validate();
        if (businessMaxCharacters is <= 0)
            throw new ArgumentOutOfRangeException(nameof(businessMaxCharacters));
        var issues = new List<NameIssue>();
        if (string.IsNullOrWhiteSpace(value) || value is "." or "..")
            issues.Add(new("EmptyOrDot", "Имя пустое либо равно точке или двум точкам."));
        if (value.Any(IsForbidden))
            issues.Add(
                new("ForbiddenCharacter", "Имя содержит запрещённый или управляющий символ.")
            );
        if (value.EndsWith('.') || value.EndsWith(' '))
            issues.Add(new("TrailingDotOrSpace", "Имя заканчивается точкой или пробелом."));
        // Windows reserves the device stem even when an extension follows it.
        var stem = value.Split('.')[0].TrimEnd(' ');
        if (IsReserved(stem))
            issues.Add(new("ReservedName", "Имя зарезервировано в Windows."));
        if (value.Length > limits.MaxComponentCharacters)
            issues.Add(new("ComponentCharacters", "Превышен лимит длины компонента пути."));
        try
        {
            if (StrictUtf8.GetByteCount(value) > limits.MaxComponentUtf8Bytes)
                issues.Add(new("ComponentBytes", "Превышен лимит UTF-8 байтов компонента пути."));
            if (
                businessMaxCharacters is int maximum
                && NameNormalizer.Normalize(value).Length > maximum
            )
                issues.Add(
                    new("BusinessCharacters", $"Нормализованное имя длиннее {maximum} символов.")
                );
        }
        catch (ArgumentException)
        {
            issues.Add(
                new("InvalidUnicode", "Имя содержит некорректную последовательность Unicode.")
            );
        }
        return issues;
    }

    // Includes the configured root, separators and the entire relative placement.
    // The caller constructs this string for the target adapter, without filesystem I/O here.
    public static IReadOnlyList<NameIssue> ValidateFullPathLength(
        string fullPath,
        NameLimits limits
    )
    {
        ArgumentNullException.ThrowIfNull(fullPath);
        limits.Validate();
        var issues = new List<NameIssue>();
        if (fullPath.Length > limits.MaxPathCharacters)
            issues.Add(new("PathCharacters", "Превышен лимит длины полного пути."));
        try
        {
            if (StrictUtf8.GetByteCount(fullPath) > limits.MaxPathUtf8Bytes)
                issues.Add(new("PathBytes", "Превышен лимит UTF-8 байтов полного пути."));
        }
        catch (ArgumentException)
        {
            issues.Add(
                new("InvalidUnicode", "Путь содержит некорректную последовательность Unicode.")
            );
        }
        return issues;
    }

    private static bool IsReserved(string stem) =>
        stem.Equals("CON", StringComparison.OrdinalIgnoreCase)
        || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase)
        || stem.Equals("AUX", StringComparison.OrdinalIgnoreCase)
        || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase)
        || (
            (
                stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)
            )
            && stem.Length == 4
            && "123456789¹²³".Contains(stem[3])
        );
}
