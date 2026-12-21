using System.Reflection;
using LANCommander.Radar.Data;
using LANCommander.Radar.Hosting;
using LANCommander.Radar.UI;
using LANCommander.SDK.Plugins;
using LANCommander.Server.Plugins;
using LANCommander.Server.Plugins.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

[assembly: LANCommanderPlugin(
    typeof(LANCommander.Plugins.Radar.RadarPlugin),
    Id = LANCommander.Plugins.Radar.RadarPlugin.PluginId,
    // Built against 2.2.1 (the LANCommander.Server.UI the views use); its API is what binds at runtime
    MinHostVersion = "2.2.1",
    Hosts = PluginHost.Server,
    // Names its tables Plugin_Radar_*. Never changes, or the plugin loses its data
    DataId = LANCommander.Radar.Data.RadarDbContext.RadarDataId,
    MigrationAssemblies =
    [
        "LANCommander.Radar.Data.Migrations.Sqlite",
        "LANCommander.Radar.Data.Migrations.MySql",
        "LANCommander.Radar.Data.Migrations.PostgreSql",
    ])]

namespace LANCommander.Plugins.Radar;

/// <summary>
/// Runs a Radar node inside LANCommander server: the game masters and their ports, upstream polling,
/// federation, and the admin pages under <see cref="RadarRoutes.Base"/>.
/// </summary>
/// <remarks>
/// Wired through the same <see cref="RadarHosting"/> contract as the standalone app. What the
/// plugin does differently:
/// <list type="bullet">
/// <item>Radar's tables (<see cref="RadarDbContext"/>) live in LANCommander's database, on whichever
/// engine it runs, migrated by LANCommander. The first start fills them from the built-in defaults.</item>
/// <item>The node runs in a container of its own (<see cref="RadarRuntime"/>), started when the
/// plugin initializes, since its settings are in the database.</item>
/// <item>The public endpoints sit under <see cref="RadarRoutes.PublicEndpoints"/>; that address is
/// the node's federation URL. The output cache and the TribesNext HTTP master (whose clients call
/// fixed paths at the root of a host) are standalone only.</item>
/// <item>Sign-in is LANCommander's: the pages are for administrators.</item>
/// </list>
/// </remarks>
public sealed class RadarPlugin : IPlugin
{
    public const string PluginId = "lancommander.radar";

    public string Id => PluginId;
    public string Name => "Radar";
    public string Version => typeof(RadarPlugin).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    public string Author => "LANCommander";

    public void ConfigureServices(IServiceCollection services) => AddRadarPlugin(services);

    public async Task InitializeAsync(PluginContext context, CancellationToken cancellationToken)
    {
        await context.Services.GetRequiredService<RadarRuntime>().StartNodeAsync(cancellationToken);

        context.Logger.LogInformation("Radar is running; its settings and data are in {Location}", RadarRuntime.SettingsLocation);
    }

    /// <summary>Everything the plugin registers with LANCommander, so tests can build the same container.</summary>
    internal static void AddRadarPlugin(IServiceCollection services)
    {
        services.AddPluginDbContext<RadarDbContext>();

        services.AddSingleton<RadarRuntime>();
        services.AddHostedService(sp => sp.GetRequiredService<RadarRuntime>());

        foreach (var type in RadarRuntime.Forwarded)
            services.AddSingleton(type, sp => sp.GetRequiredService<RadarRuntime>().Services.GetRequiredService(type));

        // The views show times; the node uses the same clock.
        services.TryAddSingleton(TimeProvider.System);

        // LANCommander registers the UI controls itself.
        services.AddRadarUI(o =>
        {
            o.BasePath = RadarRoutes.Base;
            o.PublicEndpointsPath = RadarRoutes.PublicEndpoints;
        }, registerControls: false);

        services.AddSingleton<IServerRouteAssemblyExtension>(new RouteAssembly());
        services.AddSingleton<IServerEndpointExtension, RadarEndpoints>();
        services.AddSingleton<IPluginSettingsExtension, SettingsLink>();

        services.AddSingleton<IServerNavigationGroupExtension>(new ServerNavigationGroup
        {
            Id = NavigationGroupId,
            Label = "Radar",
            Icon = "Broadcast",
        });

        AddLink(services, "overview", "Overview", RadarRoutes.Overview, "SquaresFour", 0);
        AddLink(services, "servers", "Servers", RadarRoutes.Servers, "HardDrives", 1);
        AddLink(services, "games", "Games", RadarRoutes.Games, "GameController", 2);
        AddLink(services, "upstreams", "Upstreams", RadarRoutes.Upstreams, "CloudArrowDown", 3);
        AddLink(services, "federation", "Federation", RadarRoutes.Federation, "ShareNetwork", 4);
        AddLink(services, "relay", "Relay", RadarRoutes.Relay, "PlugsConnected", 5);
        AddLink(services, "settings", "Settings", RadarRoutes.Settings, "GearSix", 6);
    }

    internal const string NavigationGroupId = $"{PluginId}.menu";

    private static void AddLink(IServiceCollection services, string id, string label, string href, string icon, int order) =>
        services.AddSingleton<IServerNavigationExtension>(new ServerNavigationLink
        {
            Id = $"{PluginId}.{id}",
            Label = label,
            Href = href,
            Icon = icon,
            Section = NavigationGroupId,
            Order = order,
        });

    private sealed class RouteAssembly : IServerRouteAssemblyExtension
    {
        public Assembly Assembly => typeof(RadarPlugin).Assembly;
    }

    private sealed class SettingsLink : IPluginSettingsExtension
    {
        public string Href => RadarRoutes.Settings;
    }
}

/// <summary>
/// The public endpoints, under <c>/api/Plugins/Radar</c>: federation (<c>Federation/V1</c>), the
/// listing API (<c>v1</c>) and <c>health</c>. Peers and browsers call them without signing in to
/// LANCommander, so each is opened to anonymous callers; anything added here later stays
/// administrators-only unless it is opened the same way.
/// </summary>
internal sealed class RadarEndpoints : IServerEndpointExtension
{
    public string RoutePrefix => RadarRoutes.EndpointPrefix;

    public void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        IEndpointConventionBuilder[] opened =
        [
            endpoints.MapRadarPublicEndpoints(RadarRoutes.ApiPath).AllowAnonymous(),
            endpoints.MapRadarHealth().AllowAnonymous(),
        ];

        foreach (var builder in opened)
            builder.Finally(WhileRunning);
    }

    /// <summary>
    /// 503 until the node runs, rather than an error from a missing service. It wraps the whole
    /// request delegate, since a handler's service parameters are bound before any endpoint filter.
    /// </summary>
    private static void WhileRunning(EndpointBuilder endpoint)
    {
        var inner = endpoint.RequestDelegate;

        if (inner is null)
            return;

        endpoint.RequestDelegate = context =>
            context.RequestServices.GetRequiredService<RadarRuntime>().IsRunning
                ? inner(context)
                : Results.Problem("Radar isn't running yet.", statusCode: StatusCodes.Status503ServiceUnavailable).ExecuteAsync(context);
    }
}

/// <summary>The plugin's pages and endpoints.</summary>
public static class RadarRoutes
{
    public const string Base = "/Plugins/Radar";
    public const string Overview = Base;
    public const string Servers = $"{Base}/{RadarLinks.ServersPath}";
    public const string Games = $"{Base}/{RadarLinks.GamesPath}";
    public const string Upstreams = $"{Base}/{RadarLinks.UpstreamsPath}";
    public const string Federation = $"{Base}/{RadarLinks.FederationPath}";
    public const string Relay = $"{Base}/{RadarLinks.RelayPath}";
    public const string Settings = $"{Base}/{RadarLinks.SettingsPath}";

    /// <summary>The endpoint extension's route prefix, under LANCommander's <c>/api/Plugins</c>.</summary>
    public const string EndpointPrefix = "Radar";

    /// <summary>Where the public endpoints are; LANCommander's address plus this is the node's federation URL.</summary>
    public const string PublicEndpoints = $"/api/Plugins/{EndpointPrefix}";

    /// <summary>The listing API, relative to <see cref="PublicEndpoints"/>.</summary>
    public const string ApiPath = "/V1";
}
