using System.Text.RegularExpressions;

namespace LANCommander.Radar;

/// <summary>
/// The public, signed-out part of the standalone app: the landing page, the server browser, the
/// executable patcher and the guides. Read from <c>appsettings.json</c> or <c>Radar__Site__*</c>
/// environment variables on every start, like <see cref="AdminOptions"/>, not from the database:
/// they describe this deployment rather than the node.
/// </summary>
public sealed partial class SiteOptions
{
    public const string SectionName = "Radar:Site";

    /// <summary>
    /// The landing page at <c>/</c>, explaining the project. Off by default, for the project's
    /// production node only; when off, <c>/</c> goes to the admin interface.
    /// </summary>
    public bool Home { get; set; }

    /// <summary>The public server browser at <c>/Servers</c>. Its data is public through <c>/Api/V1</c> anyway.</summary>
    public bool Browser { get; set; } = true;

    /// <summary>The executable patcher (<c>/Patcher</c>) and the guides (<c>/Guides</c>).</summary>
    public bool Tools { get; set; } = true;

    /// <summary>
    /// The domain players' games are pointed at, e.g. <c>lancmdr.app</c>. The patcher puts it in
    /// place of <c>gamespy.com</c> and the like, and the guides use <c>master.&lt;domain&gt;</c>.
    /// It needs a wildcard DNS record (<c>*.&lt;domain&gt;</c>) pointing at this node. Empty: the
    /// guides use the address the page was opened with, and the patcher asks for a domain.
    /// </summary>
    public string? Domain { get; set; }

    /// <summary>Public page and <c>/Api/V1</c> requests one address may make per minute. 0 turns the limit off.</summary>
    public int RequestsPerMinute { get; set; } = 120;

    /// <summary>How long public pages are cached, in seconds. 0 turns caching off.</summary>
    public int CacheSeconds { get; set; } = 15;

    /// <summary>
    /// Take the client's address from <c>X-Forwarded-For</c> (and the scheme from
    /// <c>X-Forwarded-Proto</c>). Turn on only behind a reverse proxy, with the app's port reachable
    /// from nowhere else: anyone who can reach it directly could pick their own address, and get
    /// around the rate limits and the sign-in lockout.
    /// </summary>
    public bool TrustForwardedHeaders { get; set; }

    /// <summary>The configured domain, if it's a usable hostname.</summary>
    public string? PatchDomain =>
        Domain?.Trim().TrimEnd('.').ToLowerInvariant() is { Length: > 0 } domain && HostnamePattern().IsMatch(domain) ? domain : null;

    [GeneratedRegex(@"^(?=.{1,253}$)([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z][a-z0-9-]{0,61}[a-z0-9]$")]
    private static partial Regex HostnamePattern();
}

/// <summary>Names of the output cache and rate limit policies the public site uses.</summary>
public static class SitePolicies
{
    /// <summary>Output cache for public pages, <see cref="SiteOptions.CacheSeconds"/>.</summary>
    public const string Cache = "site";

    /// <summary>Per-address limit on public pages and the HTTP API, <see cref="SiteOptions.RequestsPerMinute"/>.</summary>
    public const string RateLimit = "site";
}

/// <summary>Hostnames the public pages tell players to use.</summary>
public static class SiteHosts
{
    /// <summary>
    /// The hostname for game settings that name a master directly: <c>master.&lt;domain&gt;</c>, or
    /// without a domain, the host the page was opened with.
    /// </summary>
    public static string Master(SiteOptions site, Microsoft.AspNetCore.Components.NavigationManager navigation) =>
        site.PatchDomain is { } domain ? $"master.{domain}" : new Uri(navigation.BaseUri).Host;

    /// <summary>The domain for hostnames built from a game's own (<c>&lt;game&gt;.master.&lt;domain&gt;</c>), or a placeholder.</summary>
    public static string Domain(SiteOptions site) => site.PatchDomain ?? "your-domain.example";
}
