using System.Text.RegularExpressions;

namespace TypoErp.Tests;

public sealed class DocumentationTests
{
    private static string Root
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (
                directory is not null
                && !File.Exists(Path.Combine(directory.FullName, "TypoErp.slnx"))
            )
                directory = directory.Parent;
            return directory?.FullName
                ?? throw new InvalidOperationException("Корень репозитория не найден.");
        }
    }

    [Fact]
    public void BacklogIdsRequirementsDependenciesAndCardStatusesAreConsistent()
    {
        var docs = Path.Combine(Root, "docs");
        var requirements = Regex
            .Matches(
                File.ReadAllText(Path.Combine(docs, "requirements.md")),
                @"^## (R\d{3})\.",
                RegexOptions.Multiline
            )
            .Select(match => match.Groups[1].Value)
            .ToArray();
        Assert.Equal(requirements.Length, requirements.Distinct().Count());
        var rows = File.ReadLines(Path.Combine(docs, "backlog.md"))
            .Where(line => Regex.IsMatch(line, @"^\| T\d{3} \|"))
            .Select(line => line.Split('|', StringSplitOptions.TrimEntries)[1..^1])
            .ToArray();
        Assert.NotEmpty(rows);
        var ids = rows.Select(row => row[0]).ToHashSet();
        Assert.Equal(rows.Length, ids.Count);
        string[] statuses =
        [
            "Draft",
            "Planned",
            "Ready",
            "InProgress",
            "Blocked",
            "Done",
            "Deferred",
            "Cancelled",
        ];
        foreach (var row in rows)
        {
            Assert.Equal(5, row.Length);
            Assert.Contains(row[4], statuses);
            foreach (Match reference in Regex.Matches(row[2], @"R\d{3}"))
                Assert.Contains(reference.Value, requirements);
            foreach (Match dependency in Regex.Matches(row[3], @"T\d{3}"))
            {
                Assert.Contains(dependency.Value, ids);
                Assert.NotEqual(row[0], dependency.Value);
                if (row[4] is "Ready" or "InProgress" or "Done")
                    Assert.Equal("Done", rows.Single(other => other[0] == dependency.Value)[4]);
            }
            var card = Path.Combine(docs, "tasks", row[0] + ".md");
            if (row[4] is "InProgress" or "Done")
                Assert.True(File.Exists(card), $"Нет карточки {row[0]}.");
            if (File.Exists(card))
            {
                var text = File.ReadAllText(card);
                Assert.StartsWith("# " + row[0] + ".", text);
                Assert.Equal(
                    row[4],
                    Regex.Match(text, @"## Статус\s+([^\r\n]+)").Groups[1].Value.Trim()
                );
            }
        }
    }

    [Fact]
    public void LocalMarkdownLinksPointToExistingFiles()
    {
        var files = Directory
            .GetFiles(Path.Combine(Root, "docs"), "*.md", SearchOption.AllDirectories)
            .Append(Path.Combine(Root, "README.md"))
            .Append(Path.Combine(Root, "AGENTS.md"));
        foreach (var file in files)
        foreach (Match link in Regex.Matches(File.ReadAllText(file), @"\]\(([^)]+)\)"))
        {
            var target = link.Groups[1].Value;
            if (target.Contains("://") || target.StartsWith('#'))
                continue;
            var path = Path.GetFullPath(
                Path.Combine(Path.GetDirectoryName(file)!, target.Split('#')[0])
            );
            Assert.True(
                File.Exists(path) || Directory.Exists(path),
                $"Неверная ссылка: {Path.GetFileName(file)} → {target}"
            );
        }
    }
}
