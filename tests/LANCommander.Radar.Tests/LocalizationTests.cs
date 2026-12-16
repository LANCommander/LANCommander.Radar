using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using LANCommander.Radar.UI;

namespace LANCommander.Radar.Tests;

/// <summary>
/// The UI text in Resources/*.resx: the English files are well formed, and translations
/// (<c>*.&lt;culture&gt;.resx</c>) match them, so a translation can't break a format string.
/// </summary>
public partial class LocalizationTests
{
    public static TheoryData<string> NeutralFiles()
    {
        var data = new TheoryData<string>();

        foreach (var file in ResourceFiles().Where(f => CultureOf(f) is null))
            data.Add(Path.GetRelativePath(RepoRoot(), file));

        return data;
    }

    [Fact]
    public void Every_project_has_its_strings_file()
    {
        var files = ResourceFiles().Where(f => CultureOf(f) is null).Select(Path.GetFileName).ToList();

        Assert.Contains("UIStrings.resx", files);
        Assert.Contains("SiteStrings.resx", files);
        Assert.Contains("PluginStrings.resx", files);
    }

    [Theory]
    [MemberData(nameof(NeutralFiles))]
    public void English_text_is_complete(string file)
    {
        var entries = Entries(Path.Combine(RepoRoot(), file));

        foreach (var (name, value) in entries)
        {
            Assert.False(string.IsNullOrWhiteSpace(value), $"{file}: {name} is empty");
            // Each value is used as a format string or as plain text; either way its braces must parse.
            Assert.True(FormatIsValid(value), $"{file}: {name} has unbalanced braces: {value}");
        }
    }

    [Fact]
    public void Translations_match_the_english_text()
    {
        foreach (var translation in ResourceFiles().Where(f => CultureOf(f) is not null))
        {
            var culture = CultureOf(translation)!;
            var neutral = translation.Replace($".{culture}.resx", ".resx", StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(neutral), $"{translation} has no English file beside it");

            var english = Entries(neutral);

            foreach (var (name, value) in Entries(translation))
            {
                Assert.True(english.TryGetValue(name, out var original), $"{translation}: {name} isn't in {Path.GetFileName(neutral)}");
                Assert.True(
                    Placeholders(value).SetEquals(Placeholders(original!)),
                    $"{translation}: {name} has placeholders {{{string.Join(",", Placeholders(value))}}}, the English has {{{string.Join(",", Placeholders(original!))}}}");
            }
        }
    }

    [Fact]
    public void Generated_classes_read_the_embedded_text()
    {
        // Resource names are wired by hand in Directory.Build.targets; a mismatch throws here.
        Assert.NotNull(UIStrings.ResourceManager.GetResourceSet(CultureInfo.InvariantCulture, true, false));
        Assert.NotNull(SiteStrings.ResourceManager.GetResourceSet(CultureInfo.InvariantCulture, true, false));
        Assert.NotNull(LANCommander.Plugins.Radar.PluginStrings.ResourceManager.GetResourceSet(CultureInfo.InvariantCulture, true, false));
    }

    private static IEnumerable<string> ResourceFiles() =>
        Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src"), "*.resx", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));

    /// <summary>The culture of <c>UIStrings.de.resx</c>, or null for <c>UIStrings.resx</c>.</summary>
    private static string? CultureOf(string file)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        var dot = name.LastIndexOf('.');

        if (dot < 0)
            return null;

        try
        {
            return CultureInfo.GetCultureInfo(name[(dot + 1)..]).Name;
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
    }

    private static Dictionary<string, string> Entries(string file) =>
        XDocument.Load(file).Root!.Elements("data")
            .ToDictionary(d => (string)d.Attribute("name")!, d => (string?)d.Element("value") ?? "", StringComparer.Ordinal);

    private static HashSet<int> Placeholders(string value) =>
        PlaceholderPattern().Matches(value.Replace("{{", "").Replace("}}", "")).Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToHashSet();

    private static bool FormatIsValid(string value)
    {
        try
        {
            _ = string.Format(CultureInfo.InvariantCulture, value, Enumerable.Repeat<object?>("x", 10).ToArray());
            return true;
        }
        catch (FormatException)
        {
            // Plain text with a lone brace (CSS, JSON samples) is fine as long as it's never formatted.
            return !value.Contains("{0") && !PlaceholderPattern().IsMatch(value);
        }
    }

    [GeneratedRegex(@"\{(\d+)(?:[,:][^}]*)?\}")]
    private static partial Regex PlaceholderPattern();

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LANCommander.Radar.slnx")))
            directory = directory.Parent;

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found");
    }
}
