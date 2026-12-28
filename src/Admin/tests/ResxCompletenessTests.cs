using ThreeCommerce.PortalTests;

namespace ThreeCommerce.Admin.Tests;

/// <summary>
/// Every admin string is translated in every locale (audit E13, closed by E19): no key falls back to English, none is
/// blank, no locale keeps a dead key, and the placeholders match the English text. There is no allowlist — the E13
/// ratchet (<c>ResxKnownUntranslated.txt</c>) reached zero and was removed, so a new key ships in all six files or the
/// build fails. Rules in <see cref="ResxLocaleChecks"/>, shared with the Supplier Portal.
/// </summary>
public class ResxCompletenessTests
{
    private const string App = "Admin";

    public static TheoryData<string> Locales() => [.. ResxLocaleChecks.Locales];

    [Fact]
    public void The_checked_locales_are_exactly_the_shipped_resx_files() =>
        Assert.Equal(ResxLocaleChecks.Locales.Order(StringComparer.Ordinal), ResxLocaleChecks.LocaleFiles(App));

    [Theory]
    [MemberData(nameof(Locales))]
    public void Every_key_is_translated(string locale)
    {
        var missing = ResxLocaleChecks.MissingOrEmpty(App, locale);
        Assert.True(missing.Count == 0, $"SharedResource.{locale}.resx is missing or blank: {string.Join(", ", missing)}");
    }

    [Theory]
    [MemberData(nameof(Locales))]
    public void No_locale_keeps_a_key_the_english_file_dropped(string locale)
    {
        var orphans = ResxLocaleChecks.Orphans(App, locale);
        Assert.True(orphans.Count == 0, $"SharedResource.{locale}.resx has dead keys: {string.Join(", ", orphans)}");
    }

    [Theory]
    [MemberData(nameof(Locales))]
    public void Placeholders_match_the_english_text(string locale)
    {
        var bad = ResxLocaleChecks.PlaceholderMismatches(App, locale);
        Assert.True(bad.Count == 0, $"SharedResource.{locale}.resx placeholders differ: {string.Join("; ", bad)}");
    }
}
