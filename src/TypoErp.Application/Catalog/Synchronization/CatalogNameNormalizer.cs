using System.Text;
using TypoErp.Application.Storage;
using TypoErp.Domain.Catalog.Names;

namespace TypoErp.Application.Catalog.Synchronization;

// Internal stage: caller holds the catalog operation gate. No write readiness is published.
public sealed class CatalogNameNormalizer(IStorage storage, ICatalogNameRecovery? journal = null)
{
    public async Task<CatalogSnapshot> NormalizeAsync(
        string catalogRoot,
        bool enabled,
        NameLimits? limits = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogRoot);
        limits ??= new();
        limits.Validate();
        var scanner = new CatalogScanner(storage);
        var snapshot = await scanner.ScanAsync(cancellationToken);
        if (!enabled)
            return snapshot;

        // Plan from the complete enumeration before the first mutation. Descendants
        // go first, so every source still has its observed parent path when used.
        var (plan, issues) = Plan(snapshot, catalogRoot, limits, cancellationToken);
        foreach (var entry in plan.OrderByDescending(entry => entry.Key.Path.Count(c => c == '/')))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (journal is not null)
                await journal.RenameAsync(entry, cancellationToken);
            else
                await storage.RenameAsync(
                    entry.Key,
                    NameNormalizer.Normalize(Name(entry.Key.Path)),
                    cancellationToken
                );
        }
        if (plan.Count > 0)
        {
            // A failure never returns a partial snapshot. Retry always scans again.
            snapshot = await scanner.ScanAsync(cancellationToken);
            (_, issues) = Plan(snapshot, catalogRoot, limits, cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return snapshot with { Issues = snapshot.Issues.Concat(issues).ToArray() };
    }

    private static (List<StorageEntry> Plan, List<CatalogScanIssue> Issues) Plan(
        CatalogSnapshot snapshot,
        string root,
        NameLimits limits,
        CancellationToken cancellationToken
    )
    {
        var collisions = snapshot
            .Entries.GroupBy(entry => entry.Key.NormalizedPath, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);
        var plan = new List<StorageEntry>();
        var issues = new List<CatalogScanIssue>();
        var blockedPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in snapshot.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parts = entry.Key.Path.Split('/');
            var targets = parts.Select(NameNormalizer.Normalize).ToArray();
            // Lowercase can grow in UTF-8. Check even unchanged descendants and
            // bound every intermediate combination, including skipped renames.
            var longestCharacters = string.Join(
                '/',
                parts.Select(
                    (part, index) => part.Length >= targets[index].Length ? part : targets[index]
                )
            );
            var longestBytes = string.Join(
                '/',
                parts.Select(
                    (part, index) =>
                        Encoding.UTF8.GetByteCount(part)
                        >= Encoding.UTF8.GetByteCount(targets[index])
                            ? part
                            : targets[index]
                )
            );
            var pathIssues = PortableNameRules
                .ValidateFullPathLength(FullPath(root, longestCharacters), limits)
                .Concat(
                    PortableNameRules.ValidateFullPathLength(FullPath(root, longestBytes), limits)
                )
                .Distinct()
                .ToArray();
            if (pathIssues.Length == 0)
                continue;
            issues.AddRange(
                pathIssues.Select(issue => new CatalogScanIssue(
                    "Normalization" + issue.Code,
                    entry.Key.Path,
                    issue.Message
                ))
            );
            var prefix = entry.Key.Path;
            while (prefix.Length > 0)
            {
                blockedPaths.Add(prefix);
                prefix = Parent(prefix);
            }
        }
        foreach (var entry in snapshot.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = entry.Key.Path;
            var prefix = entry.Key.NormalizedPath;
            var ambiguous = false;
            while (prefix.Length > 0)
            {
                if (collisions.Contains(prefix))
                {
                    ambiguous = true;
                    break;
                }
                prefix = Parent(prefix);
            }
            if (ambiguous)
            {
                issues.Add(
                    new(
                        "NormalizationCollision",
                        path,
                        "Нормализация пропущена: путь или его родитель неоднозначен."
                    )
                );
                continue;
            }
            var target = NameNormalizer.Normalize(Name(path));
            if (target == Name(path))
                continue;
            if (blockedPaths.Contains(path))
                continue;
            var nameIssues = PortableNameRules.ValidateComponent(target, limits);
            if (nameIssues.Count > 0)
            {
                issues.AddRange(
                    nameIssues.Select(issue => new CatalogScanIssue(
                        "Normalization" + issue.Code,
                        path,
                        issue.Message
                    ))
                );
                continue;
            }
            plan.Add(entry);
        }
        return (plan, issues);
    }

    private static string FullPath(string root, string path) =>
        root.TrimEnd('/', '\\') + "/" + path;

    private static string Parent(string path) =>
        path.Contains('/') ? path[..path.LastIndexOf('/')] : "";

    private static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];
}
