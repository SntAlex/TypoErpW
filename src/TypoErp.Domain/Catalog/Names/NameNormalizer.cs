using System.Text;

namespace TypoErp.Domain.Catalog.Names;

public static class NameNormalizer
{
    public static string Normalize(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var result = new StringBuilder();
        var pendingSpace = false;
        foreach (var character in value.Normalize(NormalizationForm.FormC))
        {
            if (char.IsWhiteSpace(character))
            {
                pendingSpace = result.Length > 0;
                continue;
            }
            if (pendingSpace)
                result.Append(' ');
            result.Append(character);
            pendingSpace = false;
        }
        return result.ToString().ToLowerInvariant().Normalize(NormalizationForm.FormC);
    }
}
