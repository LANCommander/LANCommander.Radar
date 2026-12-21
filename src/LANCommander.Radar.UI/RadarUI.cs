using LANCommander.Server.UI.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.UI;

public sealed class RadarUIOptions
{
    /// <summary>
    /// Path the host mounts the views under: empty for the standalone app, or e.g.
    /// <c>/Plugins/Radar</c> inside LANCommander server.
    /// </summary>
    public string BasePath { get; set; } = "";

    /// <summary>
    /// Where the host maps the public endpoints (federation, the listing API): empty for the
    /// standalone app, <c>/api/Plugins/Radar</c> inside LANCommander. The host's address plus this is
    /// the node's federation URL.
    /// </summary>
    public string PublicEndpointsPath { get; set; } = "";
}

/// <summary>
/// Builds links between views. Hosts route the views themselves, so no view hard-codes a path.
/// The relative paths here are the contract a host's <c>@page</c> wrappers must match.
/// </summary>
public sealed class RadarLinks(IOptions<RadarUIOptions> options)
{
    public const string ServersPath = "Servers";
    public const string GamesPath = "Games";
    public const string UpstreamsPath = "Upstreams";
    public const string FederationPath = "Federation";
    public const string RelayPath = "Relay";
    public const string SettingsPath = "Settings";

    private string Base => options.Value.BasePath.TrimEnd('/');

    public string Overview => Base.Length == 0 ? "/" : Base;
    public string Servers => $"{Base}/{ServersPath}";
    public string Games => $"{Base}/{GamesPath}";
    public string Upstreams => $"{Base}/{UpstreamsPath}";
    public string Federation => $"{Base}/{FederationPath}";
    public string Relay => $"{Base}/{RelayPath}";
    public string Settings => $"{Base}/{SettingsPath}";

    public string ServersFor(string? protocol = null, string? game = null, ServerSourceFilter? source = null, string? origin = null)
    {
        var query = new List<string>();

        if (!string.IsNullOrEmpty(protocol))
            query.Add($"protocol={Uri.EscapeDataString(protocol)}");

        if (!string.IsNullOrEmpty(game))
            query.Add($"game={Uri.EscapeDataString(game)}");

        if (source is { } s && s != ServerSourceFilter.All)
            query.Add($"source={s}");

        if (!string.IsNullOrEmpty(origin))
            query.Add($"origin={Uri.EscapeDataString(origin)}");

        return query.Count == 0 ? Servers : $"{Servers}?{string.Join('&', query)}";
    }
}

/// <summary><see cref="Core.ServerSource"/> plus "everything", for filter controls.</summary>
public enum ServerSourceFilter
{
    All,
    Local,
    Peer,
    Upstream,
}

public static class RadarUIServiceCollectionExtensions
{
    /// <summary>
    /// Registers what the views need. Pass <paramref name="registerControls"/> false when the host
    /// (LANCommander server) already registers LANCommander.Server.UI itself.
    /// </summary>
    public static IServiceCollection AddRadarUI(
        this IServiceCollection services,
        Action<RadarUIOptions>? configure = null,
        bool registerControls = true)
    {
        services.AddOptions<RadarUIOptions>();

        if (configure is not null)
            services.Configure(configure);

        services.TryAddSingleton<RadarLinks>();

        if (registerControls)
            services.AddLANCommanderServerUI();

        return services;
    }
}
