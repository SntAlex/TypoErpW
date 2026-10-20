namespace TypoErp.Domain.Catalog.Names;

public sealed record NameLimits
{
    public int MaxComponentCharacters { get; init; } = 255;
    public int MaxComponentUtf8Bytes { get; init; } = 255;
    public int MaxPathCharacters { get; init; } = 259;
    public int MaxPathUtf8Bytes { get; init; } = 1023;

    public void Validate()
    {
        if (
            MaxComponentCharacters <= 0
            || MaxComponentUtf8Bytes <= 0
            || MaxPathCharacters <= 0
            || MaxPathUtf8Bytes <= 0
        )
            throw new ArgumentOutOfRangeException(
                nameof(NameLimits),
                "Лимиты имён должны быть положительными."
            );
    }
}
