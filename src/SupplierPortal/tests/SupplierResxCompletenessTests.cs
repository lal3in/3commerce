using Microsoft.Extensions.Configuration;
using ThreeCommerce.PortalTests;
using ThreeCommerce.SupplierPortal.Services;

namespace ThreeCommerce.SupplierPortal.Tests;

/// <summary>
/// Every supplier-portal string is translated in every locale (audit E19, the Admin rule of ADR-0104): no key falls back
/// to English, none is blank, no locale keeps a dead key, the placeholders match the English text — and every shipped
/// locale is offered in the language switcher (<c>Localization:SupportedCultures</c>; it listed only en + fr until E19,
/// so the de/es/yue/zh files were unreachable). Rules in <see cref="ResxLocaleChecks"/>, shared with the Admin.
/// </summary>
public class SupplierResxCompletenessTests
{
    private const string App = "SupplierPortal";

    public static TheoryData<string> Locales() => [.. ResxLocaleChecks.Locales];

    [Fact]
    public void The_checked_locales_are_exactly_the_shipped_resx_files() =>
        Assert.Equal(ResxLocaleChecks.Locales.Order(StringComparer.Ordinal), ResxLocaleChecks.LocaleFiles(App));

    [Fact]
    public void The_language_switcher_offers_english_and_every_shipped_locale()
    {
        var config = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(ResxLocaleChecks.AppDir(App), "appsettings.json"), optional: false)
            .Build();
        var (defaultCulture, supported) = CultureEndpoints.ReadLocalizationConfig(config);

        Assert.Equal("en", defaultCulture);
        Assert.Equal(new[] { "en" }.Concat(ResxLocaleChecks.LocaleFiles(App)).Order(StringComparer.Ordinal), supported.Order(StringComparer.Ordinal));
    }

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
