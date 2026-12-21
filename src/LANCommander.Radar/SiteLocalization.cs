using System.Globalization;
using LANCommander.Radar.UI;
using Microsoft.AspNetCore.Localization;

namespace LANCommander.Radar;

/// <summary>
/// Picks each request's language (UI text and number/date formats) from the browser's
/// Accept-Language, among the languages Radar has text for: English, which is built in
/// (Resources/*.resx), and each culture with a translation beside it (Resources/*.de.resx builds
/// into de/*.resources.dll). The admin views keep the language of the request that opened them.
/// </summary>
public static class SiteLocalization
{
    /// <summary>The language of the built-in text.</summary>
    public const string NeutralCulture = "en";

    /// <summary>The cultures with a translation of the site's or the admin views' text, English first.</summary>
    public static IReadOnlyList<CultureInfo> Cultures { get; } = FindCultures();

    public static IServiceCollection AddSiteLocalization(this IServiceCollection services) =>
        services.Configure<RequestLocalizationOptions>(o =>
        {
            o.DefaultRequestCulture = new RequestCulture(NeutralCulture);
            o.SupportedCultures = [.. Cultures];
            o.SupportedUICultures = [.. Cultures];
            // Only the browser chooses; no query string or cookie that would split the page cache further.
            o.RequestCultureProviders = [new AcceptLanguageHeaderRequestCultureProvider()];
            o.ApplyCurrentCultureToResponseHeaders = Cultures.Count > 1;
        });

    private static List<CultureInfo> FindCultures()
    {
        var cultures = new List<CultureInfo> { CultureInfo.GetCultureInfo(NeutralCulture) };
        var satellites = new[] { typeof(SiteStrings).Assembly, typeof(UIStrings).Assembly, typeof(Relay.RelayStrings).Assembly, typeof(Federation.FederationStrings).Assembly }
            .Select(a => a.GetName().Name + ".resources.dll")
            .ToList();
        var root = AppContext.BaseDirectory;

        foreach (var directory in Directory.EnumerateDirectories(root).Select(Path.GetFileName).Order(StringComparer.Ordinal))
        {
            if (string.IsNullOrEmpty(directory) || !satellites.Any(s => File.Exists(Path.Combine(root, directory, s))))
                continue;

            try
            {
                var culture = CultureInfo.GetCultureInfo(directory);

                if (!cultures.Contains(culture))
                    cultures.Add(culture);
            }
            catch (CultureNotFoundException)
            {
            }
        }

        return cultures;
    }
}
