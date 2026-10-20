using TypoErp.Domain.Catalog.Names;

namespace TypoErp.Application.Catalog.Names;

public sealed record NameChangeOptions
{
    public bool NormalizePhysicalNames { get; init; }
    public bool RemoveForbiddenCharacters { get; init; }
    public NameLimits Limits { get; init; } = new();
    public int? BusinessMaxCharacters { get; init; }
}

public sealed record NameChange(
    string OriginalName,
    string TargetName,
    string? NormalizedKey,
    IReadOnlyList<NameIssue> Issues
)
{
    public bool CanApply => Issues.Count == 0;
}

public static class NameChangePlanner
{
    // One uniqueness scope per call (siblings or the global SKU namespace).
    // occupiedNames contains only objects outside the proposed batch.
    public static IReadOnlyList<NameChange> Plan(
        IEnumerable<string> names,
        IEnumerable<string> occupiedNames,
        NameChangeOptions options
    )
    {
        options.Limits.Validate();
        var occupiedKeys = occupiedNames
            .Select(NameNormalizer.Normalize)
            .ToHashSet(StringComparer.Ordinal);
        var changes = names.Select(name => Prepare(name, options)).ToArray();
        var collisions = changes
            .Where(change => change.NormalizedKey is not null)
            .GroupBy(change => change.NormalizedKey!, StringComparer.Ordinal)
            .Where(group => group.Count() > 1 || occupiedKeys.Contains(group.Key))
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);
        return changes
            .Select(change =>
                change.NormalizedKey is not null && collisions.Contains(change.NormalizedKey)
                    ? change with
                    {
                        Issues =
                        [
                            .. change.Issues,
                            new(
                                "Collision",
                                $"Нормализованное имя «{change.NormalizedKey}» совпадает с другим объектом в этой области."
                            ),
                        ],
                    }
                    : change
            )
            .ToArray();
    }

    private static NameChange Prepare(string name, NameChangeOptions options)
    {
        var target = options.RemoveForbiddenCharacters
            ? PortableNameRules.RemoveForbiddenCharacters(name)
            : name;
        var key = TryNormalize(target);
        if (options.NormalizePhysicalNames && key is not null)
            target = key;
        return new(
            name,
            target,
            key,
            PortableNameRules.ValidateComponent(
                target,
                options.Limits,
                options.BusinessMaxCharacters
            )
        );
    }

    private static string? TryNormalize(string name)
    {
        try
        {
            return NameNormalizer.Normalize(name);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
