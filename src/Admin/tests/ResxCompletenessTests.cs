using System.Xml.Linq;

namespace ThreeCommerce.Admin.Tests;

/// <summary>
/// Every admin string key is translated in every locale (audit E13). Keys that predate the check and still fall back to
/// English are pinned in <c>ResxKnownUntranslated.txt</c>: that list may only shrink, so a NEW key missing from any of
/// de/es/fr/yue/zh fails the build.
/// </summary>
public class ResxCompletenessTests
{
    private static readonly string[] Locales = ["de", "es", "fr", "yue", "zh"];

    [Fact]
    public void New_keys_exist_in_every_locale()
    {
        var neutral = Keys(null);
        var known = KnownUntranslated();
        foreach (var locale in Locales)
        {
            var missing = neutral.Except(Keys(locale)).Except(known).OrderBy(k => k).ToList();
            Assert.True(missing.Count == 0, $"SharedResource.{locale}.resx is missing: {string.Join(", ", missing)}");
        }
    }

    [Fact]
    public void The_known_gap_list_only_names_keys_that_are_still_missing_somewhere()
    {
        var neutral = Keys(null);
        var stillMissing = Locales.SelectMany(l => neutral.Except(Keys(l))).ToHashSet();
        var stale = KnownUntranslated().Where(k => !stillMissing.Contains(k)).OrderBy(k => k).ToList();
        Assert.True(stale.Count == 0, $"Translated now — delete from ResxKnownUntranslated.txt: {string.Join(", ", stale)}");
    }

    private static string AdminDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "Admin", "Resources", "SharedResource.resx")))
        {
            dir = dir.Parent;
        }

        return dir is null ? throw new InvalidOperationException("repo root not found") : Path.Combine(dir.FullName, "src", "Admin");
    }

    private static HashSet<string> Keys(string? locale)
    {
        var file = Path.Combine(AdminDir(), "Resources", locale is null ? "SharedResource.resx" : $"SharedResource.{locale}.resx");
        return XDocument.Load(file).Root!.Elements("data").Select(e => (string)e.Attribute("name")!).ToHashSet();
    }

    private static HashSet<string> KnownUntranslated() =>
        File.ReadAllLines(Path.Combine(AdminDir(), "tests", "ResxKnownUntranslated.txt"))
            .Where(l => l.Length > 0 && !l.StartsWith('#')).ToHashSet();
}
