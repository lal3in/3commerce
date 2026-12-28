using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ThreeCommerce.PortalTests;

/// <summary>
/// The resx completeness rules shared by the Admin and Supplier Portal tests (ADR-0104, audit E13/E19): every key of the
/// neutral (English) <c>SharedResource.resx</c> exists with a non-empty value in every locale file, no locale keeps a key
/// the neutral file dropped, and each translation carries exactly the neutral text's composite-format placeholders
/// (<c>{0}</c>, <c>{1:N0}</c>, …) — a lost or extra placeholder throws a <see cref="FormatException"/> at render time.
/// </summary>
public static partial class ResxLocaleChecks
{
    /// <summary>The shipped UI languages besides the English base.</summary>
    public static readonly string[] Locales = ["de", "es", "fr", "yue", "zh"];

    /// <summary>The app folder (<c>src/Admin</c>, <c>src/SupplierPortal</c>) found by walking up from the test binaries.</summary>
    public static string AppDir(string app)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", app, "Resources", "SharedResource.resx")))
        {
            dir = dir.Parent;
        }

        return dir is null ? throw new InvalidOperationException("repo root not found") : Path.Combine(dir.FullName, "src", app);
    }

    /// <summary>The culture codes that have a <c>SharedResource.&lt;culture&gt;.resx</c> on disk.</summary>
    public static string[] LocaleFiles(string app) =>
        [.. Directory.GetFiles(Path.Combine(AppDir(app), "Resources"), "SharedResource.*.resx")
            .Select(f => Path.GetFileNameWithoutExtension(f)["SharedResource.".Length..])
            .Order(StringComparer.Ordinal)];

    public static Dictionary<string, string> Load(string app, string? locale)
    {
        var file = Path.Combine(AppDir(app), "Resources", locale is null ? "SharedResource.resx" : $"SharedResource.{locale}.resx");
        return XDocument.Load(file).Root!.Elements("data")
            .ToDictionary(e => (string)e.Attribute("name")!, e => (string?)e.Element("value") ?? "");
    }

    /// <summary>Neutral keys the locale lacks or leaves blank.</summary>
    public static List<string> MissingOrEmpty(string app, string locale)
    {
        var translated = Load(app, locale);
        return [.. Load(app, null).Keys
            .Where(k => !translated.TryGetValue(k, out var v) || string.IsNullOrWhiteSpace(v))
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>Locale keys the neutral file no longer has (dead translations).</summary>
    public static List<string> Orphans(string app, string locale) =>
        [.. Load(app, locale).Keys.Except(Load(app, null).Keys).Order(StringComparer.Ordinal)];

    /// <summary>Keys whose translation does not carry the neutral text's placeholder multiset.</summary>
    public static List<string> PlaceholderMismatches(string app, string locale)
    {
        var translated = Load(app, locale);
        return [.. Load(app, null)
            .Where(kv => translated.TryGetValue(kv.Key, out var v) && Placeholders(kv.Value) != Placeholders(v))
            .Select(kv => $"{kv.Key} (en '{Placeholders(kv.Value)}' vs {locale} '{Placeholders(translated[kv.Key])}')")
            .Order(StringComparer.Ordinal)];
    }

    private static string Placeholders(string text) =>
        string.Join(" ", PlaceholderPattern().Matches(text).Select(m => m.Value).Order(StringComparer.Ordinal));

    [GeneratedRegex(@"\{\d+(?:[,:][^}]*)?\}")]
    private static partial Regex PlaceholderPattern();
}
