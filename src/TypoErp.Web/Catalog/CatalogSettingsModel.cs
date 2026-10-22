using System.ComponentModel.DataAnnotations;
using TypoErp.Application.Catalog.Synchronization;

namespace TypoErp.Web.Catalog;

public sealed class CatalogSettingsModel
{
    [Range(1, int.MaxValue, ErrorMessage = "Лимит символов компонента должен быть положительным.")]
    public int MaxComponentCharacters { get; set; }

    [Range(1, int.MaxValue, ErrorMessage = "Лимит байтов компонента должен быть положительным.")]
    public int MaxComponentUtf8Bytes { get; set; }

    [Range(1, int.MaxValue, ErrorMessage = "Лимит символов пути должен быть положительным.")]
    public int MaxPathCharacters { get; set; }

    [Range(1, int.MaxValue, ErrorMessage = "Лимит байтов пути должен быть положительным.")]
    public int MaxPathUtf8Bytes { get; set; }
    public string ImageExtensions { get; set; } = "";
    public string VideoExtensions { get; set; } = "";
    public string IgnoredFileNames { get; set; } = "";
    public bool IgnoreAppleDouble { get; set; }
    public bool AutoNormalizeNames { get; set; }

    public static CatalogSettingsModel FromSettings(CatalogSynchronizationSettings settings) =>
        new()
        {
            MaxComponentCharacters = settings.Validation.NameLimits.MaxComponentCharacters,
            MaxComponentUtf8Bytes = settings.Validation.NameLimits.MaxComponentUtf8Bytes,
            MaxPathCharacters = settings.Validation.NameLimits.MaxPathCharacters,
            MaxPathUtf8Bytes = settings.Validation.NameLimits.MaxPathUtf8Bytes,
            ImageExtensions = string.Join("\n", settings.Validation.ImageExtensions),
            VideoExtensions = string.Join("\n", settings.Validation.VideoExtensions),
            IgnoredFileNames = string.Join("\n", settings.Validation.IgnoredFileNames),
            IgnoreAppleDouble = settings.Validation.IgnoreAppleDouble,
            AutoNormalizeNames = settings.AutoNormalizeNames,
        };

    public CatalogSynchronizationSettings ToSettings() =>
        new(
            new()
            {
                NameLimits = new()
                {
                    MaxComponentCharacters = MaxComponentCharacters,
                    MaxComponentUtf8Bytes = MaxComponentUtf8Bytes,
                    MaxPathCharacters = MaxPathCharacters,
                    MaxPathUtf8Bytes = MaxPathUtf8Bytes,
                },
                ImageExtensions = Lines(ImageExtensions),
                VideoExtensions = Lines(VideoExtensions),
                IgnoredFileNames = Lines(IgnoredFileNames),
                IgnoreAppleDouble = IgnoreAppleDouble,
            },
            AutoNormalizeNames
        );

    private static string[] Lines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
