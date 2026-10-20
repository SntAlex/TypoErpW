using System.Globalization;
using TypoErp.Application.Catalog.Names;
using TypoErp.Domain.Catalog.Names;

namespace TypoErp.Tests;

public sealed class NameRulesTests
{
    [Theory]
    [InlineData(" МоЙ   ТЕг ", "мой тег")]
    [InlineData("\t МОЙ\r\nТЕГ\u00a0", "мой тег")]
    [InlineData("\u2003е\u0308\u2002 ТЕГ", "ё тег")]
    [InlineData("  ", "")]
    [InlineData("I İ Ё Е A А", "i İ ё е a а")]
    public void NormalizationIsInvariantAndIdempotent(string input, string expected)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            foreach (var culture in new[] { "ru-RU", "tr-TR", "en-US" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                var key = NameNormalizer.Normalize(input);
                Assert.Equal(expected, key);
                Assert.Equal(key, NameNormalizer.Normalize(key));
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("", "EmptyOrDot")]
    [InlineData(" ", "EmptyOrDot")]
    [InlineData(".", "EmptyOrDot")]
    [InlineData("..", "EmptyOrDot")]
    [InlineData("a/b", "ForbiddenCharacter")]
    [InlineData("a\\b", "ForbiddenCharacter")]
    [InlineData("C:foo", "ForbiddenCharacter")]
    [InlineData("a\0b", "ForbiddenCharacter")]
    [InlineData("a\u007fb", "ForbiddenCharacter")]
    [InlineData("a\u0085b", "ForbiddenCharacter")]
    [InlineData("a.", "TrailingDotOrSpace")]
    [InlineData("a ", "TrailingDotOrSpace")]
    [InlineData("CON", "ReservedName")]
    [InlineData("con.txt", "ReservedName")]
    [InlineData("AUX .pdf", "ReservedName")]
    [InlineData("nul.tar.gz", "ReservedName")]
    [InlineData("PrN", "ReservedName")]
    [InlineData("com1.png", "ReservedName")]
    [InlineData("LPT9", "ReservedName")]
    [InlineData("COM¹.txt", "ReservedName")]
    [InlineData("LPT³", "ReservedName")]
    public void UnsafeComponentsAreDiagnosedOnEveryOs(string value, string code)
    {
        Assert.Contains(
            PortableNameRules.ValidateComponent(value, new()),
            issue => issue.Code == code
        );
    }

    [Fact]
    public void EveryForbiddenWindowsCharacterIsRejected()
    {
        foreach (var character in "<>:\"/\\|?*")
            Assert.Contains(
                PortableNameRules.ValidateComponent($"a{character}b", new()),
                issue => issue.Code == "ForbiddenCharacter"
            );
    }

    [Theory]
    [InlineData(".typoerp.json")]
    [InlineData("товар 1")]
    [InlineData("COM0")]
    [InlineData("COM10.txt")]
    [InlineData("LPT0")]
    [InlineData("console.pdf")]
    [InlineData("ё😀.pdf")]
    public void PortableComponentsAreAccepted(string value)
    {
        Assert.Empty(PortableNameRules.ValidateComponent(value, new()));
    }

    [Theory]
    [InlineData(200)]
    [InlineData(60)]
    public void BusinessLimitsApplyToNormalizedName(int maximum)
    {
        var limits = new NameLimits { MaxComponentUtf8Bytes = 1000 };
        Assert.Empty(
            PortableNameRules.ValidateComponent(new string('я', maximum), limits, maximum)
        );
        Assert.Contains(
            PortableNameRules.ValidateComponent(new string('я', maximum + 1), limits, maximum),
            issue => issue.Code == "BusinessCharacters"
        );
        Assert.DoesNotContain(
            PortableNameRules.ValidateComponent(
                " " + new string('a', maximum) + " ",
                limits,
                maximum
            ),
            issue => issue.Code == "BusinessCharacters"
        );
        Assert.Equal(200, PortableNameRules.PrimaryTagMaxCharacters);
        Assert.Equal(60, PortableNameRules.SkuMaxCharacters);
    }

    [Fact]
    public void Utf8AndCharacterLimitsAreIndependentAndInclusive()
    {
        var limits = new NameLimits { MaxComponentCharacters = 3, MaxComponentUtf8Bytes = 6 };
        Assert.Empty(PortableNameRules.ValidateComponent("яяя", limits));
        Assert.Contains(
            PortableNameRules.ValidateComponent("яя😀", limits),
            issue => issue.Code == "ComponentBytes"
        );
        Assert.Contains(
            PortableNameRules.ValidateComponent("abcd", limits),
            issue => issue.Code == "ComponentCharacters"
        );
        Assert.Contains(
            PortableNameRules.ValidateComponent(new string('я', 128), new()),
            issue => issue.Code == "ComponentBytes"
        );
    }

    [Fact]
    public void FullPathLimitsIncludeParentsAndSeparators()
    {
        var limits = new NameLimits { MaxPathCharacters = 5, MaxPathUtf8Bytes = 7 };
        Assert.Empty(PortableNameRules.ValidateFullPathLength("/я/яa", limits));
        Assert.Contains(
            PortableNameRules.ValidateFullPathLength("/я/яя", limits),
            issue => issue.Code == "PathBytes"
        );
        Assert.Contains(
            PortableNameRules.ValidateFullPathLength("/a/abc", limits),
            issue => issue.Code == "PathCharacters"
        );
    }

    [Fact]
    public void MalformedUnicodeProducesDiagnostics()
    {
        var malformed = new string((char)0xd800, 1);
        Assert.Contains(
            PortableNameRules.ValidateComponent(malformed, new()),
            issue => issue.Code == "InvalidUnicode"
        );
        Assert.Contains(
            PortableNameRules.ValidateFullPathLength(malformed, new()),
            issue => issue.Code == "InvalidUnicode"
        );
        var change = Assert.Single(
            NameChangePlanner.Plan([malformed], [], new() { NormalizePhysicalNames = true })
        );
        Assert.False(change.CanApply);
        Assert.Null(change.NormalizedKey);
        Assert.Throws<ArgumentException>(() => NameChangePlanner.Plan(["a"], [malformed], new()));
    }

    [Theory]
    [InlineData(false, false, null)]
    [InlineData(false, true, null)]
    [InlineData(true, false, null)]
    [InlineData(true, true, null)]
    [InlineData(false, false, 200)]
    [InlineData(false, true, 200)]
    [InlineData(true, false, 200)]
    [InlineData(true, true, 200)]
    public void NormalizationFailuresBlockEveryInputWithoutLosingOtherChanges(
        bool normalize,
        bool sanitize,
        int? businessMaximum
    )
    {
        var options = new NameChangeOptions
        {
            NormalizePhysicalNames = normalize,
            RemoveForbiddenCharacters = sanitize,
            BusinessMaxCharacters = businessMaximum,
        };
        foreach (var invalid in new[] { "\uFFFE", new string((char)0xd800, 1) })
        {
            Assert.Throws<ArgumentException>(() => NameNormalizer.Normalize(invalid));
            var issue = Assert.Single(
                PortableNameRules.ValidateComponent(invalid, new(), businessMaximum)
            );
            Assert.Equal("InvalidUnicode", issue.Code);
            Assert.Equal("Имя содержит некорректную последовательность Unicode.", issue.Message);
            foreach (
                var inputs in new[]
                {
                    new[] { invalid },
                    new[] { invalid, invalid },
                    new[] { invalid, "Е\u0308", invalid, "OK😀" },
                }
            )
            {
                var plan = NameChangePlanner.Plan(inputs, [], options);
                Assert.Equal(inputs.Length, plan.Count);
                for (var index = 0; index < inputs.Length; index++)
                {
                    var change = plan[index];
                    Assert.Equal(inputs[index], change.OriginalName);
                    if (inputs[index] == invalid)
                    {
                        Assert.Equal(invalid, change.TargetName);
                        Assert.Null(change.NormalizedKey);
                        Assert.False(change.CanApply);
                        Assert.Equal(issue, Assert.Single(change.Issues));
                    }
                    else
                    {
                        Assert.True(change.CanApply);
                        Assert.Empty(change.Issues);
                        Assert.Equal(NameNormalizer.Normalize(inputs[index]), change.NormalizedKey);
                        Assert.Equal(
                            normalize ? change.NormalizedKey : inputs[index],
                            change.TargetName
                        );
                    }
                }
            }
            Assert.Throws<ArgumentException>(() =>
                NameChangePlanner.Plan(["ok"], [invalid], options)
            );
        }
    }

    [Fact]
    public void InvalidLimitsCannotDisableValidation()
    {
        foreach (
            var limits in new[]
            {
                new NameLimits { MaxComponentCharacters = 0 },
                new NameLimits { MaxComponentUtf8Bytes = -1 },
                new NameLimits { MaxPathCharacters = 0 },
                new NameLimits { MaxPathUtf8Bytes = -1 },
            }
        )
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                PortableNameRules.ValidateComponent("a", limits)
            );
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PortableNameRules.ValidateComponent("a", new(), 0)
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CollisionsMarkEveryParticipantEvenWithoutPhysicalNormalization(bool normalize)
    {
        var plan = NameChangePlanner.Plan(
            [" ТЕГ", "тег", "е\u0308", "Ё"],
            [],
            new() { NormalizePhysicalNames = normalize }
        );
        Assert.All(
            plan,
            change => Assert.Contains(change.Issues, issue => issue.Code == "Collision")
        );
        Assert.All(plan, change => Assert.False(change.CanApply));
        Assert.Equal(normalize ? "тег" : " ТЕГ", plan[0].TargetName);
    }

    [Fact]
    public void SanitizingChecksTargetsAgainstBatchAndOccupiedNames()
    {
        var plan = NameChangePlanner.Plan(
            ["a?", "a*", " B ", "ok"],
            ["b"],
            new() { NormalizePhysicalNames = true, RemoveForbiddenCharacters = true }
        );
        Assert.All(plan.Take(3), change => Assert.False(change.CanApply));
        Assert.All(
            plan.Take(3),
            change => Assert.Contains(change.Issues, issue => issue.Code == "Collision")
        );
        Assert.True(plan[3].CanApply);
        Assert.Equal("a?", plan[0].OriginalName);
        Assert.Equal("a", plan[0].TargetName);
    }

    [Fact]
    public void SanitizingDoesNotRepairReservedNamesOrTruncateOrInventSuffixes()
    {
        var plan = NameChangePlanner.Plan(
            ["???", "C?ON", "abcd", "a."],
            [],
            new() { RemoveForbiddenCharacters = true, BusinessMaxCharacters = 3 }
        );
        Assert.All(plan, change => Assert.False(change.CanApply));
        Assert.Equal("", plan[0].TargetName);
        Assert.Equal("CON", plan[1].TargetName);
        Assert.Equal("abcd", plan[2].TargetName);
        Assert.Equal("a.", plan[3].TargetName);
    }

    [Fact]
    public void DistinctAlphabetsAndYoRemainDistinctAndUnchangedByDefault()
    {
        var plan = NameChangePlanner.Plan(["е", "ё", "a", "а", "Mixed Case"], [], new());
        Assert.All(plan, change => Assert.True(change.CanApply));
        Assert.Equal("Mixed Case", plan[4].TargetName);
        Assert.Equal("mixed case", plan[4].NormalizedKey);
        Assert.Single(NameChangePlanner.Plan(["a"], [], new()));
    }

    [Fact]
    public void NormalizationAndSanitizingAreIndependentOptions()
    {
        var original = " МОЙ  ТЕГ? ";
        var untouched = Assert.Single(NameChangePlanner.Plan([original], [], new()));
        Assert.Equal(original, untouched.TargetName);
        Assert.False(untouched.CanApply);
        var normalized = Assert.Single(
            NameChangePlanner.Plan([original], [], new() { NormalizePhysicalNames = true })
        );
        Assert.Equal("мой тег?", normalized.TargetName);
        Assert.False(normalized.CanApply);
        var sanitized = Assert.Single(
            NameChangePlanner.Plan([original], [], new() { RemoveForbiddenCharacters = true })
        );
        Assert.Equal(" МОЙ  ТЕГ ", sanitized.TargetName);
        Assert.False(sanitized.CanApply);
        var safe = Assert.Single(
            NameChangePlanner.Plan(
                [original],
                [],
                new() { NormalizePhysicalNames = true, RemoveForbiddenCharacters = true }
            )
        );
        Assert.Equal("мой тег", safe.TargetName);
        Assert.True(safe.CanApply);
    }

    [Fact]
    public void ExistingNamesUseTheSameIdentityAndDuplicateInputsAreNotDeduplicated()
    {
        var changes = NameChangePlanner.Plan(["ё", "same", "same"], [" Е\u0308 "], new());
        Assert.Equal(3, changes.Count);
        Assert.All(
            changes,
            change => Assert.Contains(change.Issues, issue => issue.Code == "Collision")
        );
        Assert.All(changes, change => Assert.False(change.CanApply));
    }
}
