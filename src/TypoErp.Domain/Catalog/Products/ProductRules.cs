using TypoErp.Domain.Catalog.Names;

namespace TypoErp.Domain.Catalog.Products;

public static class ProductRules
{
    public static ProductValidationResult Validate(
        ProductValidationInput input,
        ProductValidationOptions? options = null
    )
    {
        ArgumentNullException.ThrowIfNull(input);
        options ??= new();
        options.NameLimits.Validate();
        if (input.ActiveProductCount < 0 || input.PrimaryTagCapacity <= 0)
            throw new ArgumentOutOfRangeException(
                nameof(input),
                "Некорректная вместимость контейнера."
            );
        var images = NormalizeSet(options.ImageExtensions);
        var videos = NormalizeSet(options.VideoExtensions);
        var ignored = NormalizeSet(options.IgnoredFileNames);
        var issues = new List<ProductIssue>();
        var files = new List<ClassifiedProductFile>();
        var sku = ValidateName(input.Sku, PortableNameRules.SkuMaxCharacters, "Sku");
        var tag = input.PrimaryTag is null
            ? null
            : ValidateName(
                input.PrimaryTag,
                PortableNameRules.PrimaryTagMaxCharacters,
                "PrimaryTag"
            );
        if (input.PrimaryTag is null)
            issues.Add(new("PrimaryTagMissing", "Не указан первичный тег."));
        var separator = sku?.IndexOf(' ') ?? -1;
        var format = separator > 0 ? sku![..separator] : null;
        if (format is null)
            issues.Add(new("FormatMissing", "Артикул должен содержать формат и пробел."));
        if (input.ActiveProductCount > input.PrimaryTagCapacity)
            issues.Add(new("PrimaryTagCapacity", "Превышена вместимость первичного тега."));
        if (input.HasSkuConflict)
            issues.Add(new("SkuConflict", "Артикул уже занят в каталоге или корзине."));
        if (input.HasIdentityConflict)
            issues.Add(new("IdentityConflict", "Обнаружен конфликт идентичности товара."));
        if (input.HasStructuralConflict)
            issues.Add(
                new("StructuralConflict", "Обнаружен блокирующий конфликт структуры товара.")
            );

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in input.Entries)
        {
            if (entry.IsDirectory)
            {
                issues.Add(
                    new("NestedDirectory", "Вложенные каталоги товара недопустимы.", entry.Name)
                );
                continue;
            }
            var nameIssues = PortableNameRules.ValidateComponent(entry.Name, options.NameLimits);
            foreach (var issue in nameIssues)
                issues.Add(new("File" + issue.Code, issue.Message, entry.Name));
            if (nameIssues.Any(issue => issue.Code == "InvalidUnicode"))
            {
                files.Add(new(entry.Name, null, ProductFileKind.Invalid));
                continue;
            }
            var key = NameNormalizer.Normalize(entry.Name);
            if (!names.Add(key))
                issues.Add(
                    new(
                        "FileNameConflict",
                        "Имена файлов совпадают после нормализации.",
                        entry.Name
                    )
                );
            if (key == ".typoerp.json")
            {
                files.Add(new(entry.Name, null, ProductFileKind.Identity));
                continue;
            }
            if (
                ignored.Contains(key)
                || (options.IgnoreAppleDouble && key.StartsWith("._", StringComparison.Ordinal))
            )
            {
                files.Add(new(entry.Name, null, ProductFileKind.Ignored));
                continue;
            }
            var dot = key.LastIndexOf('.');
            var extension = dot >= 0 ? key[(dot + 1)..] : "";
            // Extract before normalization so a leading delimiter keeps the prefix empty.
            var originalDot = entry.Name.LastIndexOf('.');
            var stem = originalDot >= 0 ? entry.Name[..originalDot] : entry.Name;
            var boundary = 0;
            while (
                boundary < stem.Length
                && stem[boundary] != '_'
                && !char.IsWhiteSpace(stem[boundary])
            )
                boundary++;
            var prefix = NameNormalizer.Normalize(stem[..boundary]);
            var kind = ProductFileKind.Assembly;
            if (prefix is "cover" or "video")
            {
                var allowed = prefix == "cover" ? images : videos;
                kind = prefix == "cover" ? ProductFileKind.Cover : ProductFileKind.VideoCover;
                if (!allowed.Contains(extension))
                {
                    kind = ProductFileKind.Invalid;
                    issues.Add(
                        new(
                            prefix == "cover" ? "CoverExtension" : "VideoExtension",
                            prefix == "cover"
                                ? "Недопустимое расширение обложки."
                                : "Недопустимое расширение видеобложки.",
                            entry.Name
                        )
                    );
                }
            }
            files.Add(new(entry.Name, prefix, kind));
        }
        var assembly = files.Where(file => file.Kind == ProductFileKind.Assembly).ToArray();
        var categories = assembly
            .Select(file => file.Prefix!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        string? category = null;
        if (assembly.Length == 0)
            issues.Add(new("AssemblyMissing", "У товара отсутствуют файлы сборки."));
        else if (categories.Length != 1 || categories[0].Length == 0)
            issues.Add(
                new(
                    "CategoryAmbiguous",
                    "Файлы сборки должны иметь один общий непустой префикс категории."
                )
            );
        else
            category = categories[0];
        return new(sku, tag, format, category, files.AsReadOnly(), issues.AsReadOnly());

        string? ValidateName(string name, int maximum, string scope)
        {
            var nameIssues = PortableNameRules.ValidateComponent(name, options.NameLimits, maximum);
            foreach (var issue in nameIssues)
                issues.Add(
                    new(
                        scope + issue.Code,
                        $"{(scope == "Sku" ? "Артикул" : "Первичный тег")}: {issue.Message}"
                    )
                );
            return nameIssues.Any(issue => issue.Code == "InvalidUnicode")
                ? null
                : NameNormalizer.Normalize(name);
        }
    }

    private static HashSet<string> NormalizeSet(IEnumerable<string> values) =>
        values.Select(NameNormalizer.Normalize).ToHashSet(StringComparer.Ordinal);
}
