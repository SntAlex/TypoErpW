namespace TypoErp.Web.Configuration;

public sealed class StorageOptions
{
    public string Provider { get; set; } = "";
    public string Root { get; set; } = "";
    public string CatalogDirectory { get; set; } = "";
    public string ControlDirectory { get; set; } = "";

    public bool IsValid() =>
        Provider == "Fake"
        && Path.IsPathFullyQualified(Root)
        && IsDirectoryName(CatalogDirectory)
        && IsDirectoryName(ControlDirectory)
        && !string.Equals(CatalogDirectory, ControlDirectory, StringComparison.OrdinalIgnoreCase);

    private static bool IsDirectoryName(string value) =>
        !string.IsNullOrWhiteSpace(value)
        && value is not "." and not ".."
        && value.IndexOfAny(['/', '\\', ':']) < 0;
}
