using System.Text.Json;
using System.Text.Json.Serialization;
using LANCommander.Radar.Core;
using LANCommander.Radar.Core.Settings;
using LANCommander.Radar.Data;
using LANCommander.Radar.Federation;
using LANCommander.Radar.Protocols.Cube;
using LANCommander.Radar.Protocols.Doom;
using LANCommander.Radar.Protocols.GameSpy;
using LANCommander.Radar.Protocols.HalfLife;
using LANCommander.Radar.Protocols.IdTech4;
using LANCommander.Radar.Protocols.OpenRCT2;
using LANCommander.Radar.Protocols.Quake;
using LANCommander.Radar.Protocols.Quake3;
using LANCommander.Radar.Protocols.Tes3mp;
using LANCommander.Radar.Protocols.Tribes;
using LANCommander.Radar.Protocols.Unreal;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Hosting;

/// <summary>
/// The contract between Radar and whatever hosts it. A host:
/// <list type="number">
/// <item>registers <c>IDbContextFactory&lt;RadarDbContext&gt;</c> for Radar's database, whose tables are
/// the same in every host,</item>
/// <item>builds a <see cref="RadarConfiguration"/> from <see cref="RadarDefaults"/> and a
/// <see cref="DbSettingsStorage"/>,</item>
/// <item>calls <see cref="AddRadar"/> while registering services,</item>
/// <item>calls <see cref="InitializeRadarAsync"/> once the service provider is built, before the node serves anything,</item>
/// <item>maps <see cref="MapRadarPublicEndpoints"/> somewhere anonymous callers can reach,</item>
/// <item>and adds the views from LANCommander.Radar.UI behind its own sign-in.</item>
/// </list>
/// Hosts differ only in those choices: the standalone app keeps its database in a SQLite file, maps
/// the endpoints at the root, behind an output cache, and has its own password; the LANCommander
/// plugin keeps its tables in LANCommander's database, maps the endpoints under
/// <c>/api/Plugins/Radar</c> and leaves sign-in to LANCommander.
/// </summary>
public static class RadarHosting
{
    /// <summary>The protocols this build speaks, as advertised to federation peers.</summary>
    public static IReadOnlyList<string> Protocols { get; } =
    [
        GameSpyOptions.Protocol, Quake3Protocol.Protocol, QuakeWorldProtocol.Protocol, Quake2Protocol.Protocol,
        UnrealMasterProtocol.Protocol, DarkstarProtocol.Protocol, TorqueProtocol.Protocol, HalfLifeProtocol.Protocol,
        IdTech4Protocol.Protocol, CubeProtocol.Protocol, ZandronumProtocol.Protocol, OdamexProtocol.Protocol,
        OpenRCT2Protocol.Protocol, Tes3mpProtocol.Protocol,
    ];

    /// <summary>
    /// How Radar's HTTP endpoints write JSON: web defaults, enums as names. Applied per endpoint
    /// rather than through the host's JSON options, so a host (LANCommander) keeps its own settings.
    /// </summary>
    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>
    /// Registers the registry, catalog, upstream polling, server queries, every protocol's listeners
    /// and federation, all bound from <paramref name="radar"/>, with everything they keep stored in
    /// Radar's database.
    /// </summary>
    public static IServiceCollection AddRadar(this IServiceCollection services, RadarConfiguration radar)
    {
        var config = radar.Configuration;

        services.AddRadarData();
        services.AddSingleton(radar);
        services.Configure<RadarOptions>(config.GetSection(RadarOptions.SectionName));
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IServerRegistry, InMemoryServerRegistry>();
        services.AddSingleton(sp => new ListRequestLimiter(sp.GetRequiredService<IOptions<RadarOptions>>()));
        services.AddSingleton<ClientActivity>();
        services.TryAddSingleton<LearnedGameKeys>();
        services.AddSingleton<IGameCatalog, GameCatalog>();
        services.AddSingleton(sp => new GameListDownloader(
            sp.GetRequiredService<IOptions<RadarOptions>>(),
            sp.GetRequiredService<IGameListStore>(),
            new HttpClient { Timeout = TimeSpan.FromSeconds(60) },
            sp.GetRequiredService<ILogger<GameListDownloader>>()));
        services.AddSingleton<UpstreamStatusTracker>();
        services.AddHostedService<RegistrySweepService>();
        services.AddHostedService<UpstreamPollingService>();
        services.AddSingleton<ServerQueryTracker>();
        services.AddHostedService<ServerQueryService>();

        services.AddGameSpyProtocol(config);
        services.AddQuake3Protocol(config);
        services.AddQuakeProtocols(config);
        services.AddUnrealProtocol(config);
        services.AddTribesProtocols(config);
        services.AddHalfLifeProtocol(config);
        services.AddIdTech4Protocol(config);
        services.AddCubeProtocol(config);
        services.AddDoomProtocols(config);
        services.AddOpenRCT2Protocol(config);
        services.AddTes3mpProtocol(config);
        services.AddFederation(config);

        return services;
    }

    /// <summary>
    /// Downloads configured game lists that haven't been yet, then loads the catalog, so a missing or
    /// broken list shows in the startup log rather than on the first heartbeat.
    /// </summary>
    public static async Task InitializeRadarAsync(this IServiceProvider services, CancellationToken cancellationToken)
    {
        await services.GetRequiredService<GameListDownloader>().EnsureAsync(cancellationToken);
        _ = services.GetRequiredService<IGameCatalog>().All;
    }

    /// <summary>
    /// The endpoints anyone may call: federation (<c>federation/v1</c>, which peers pull) and the
    /// read-only listing API (<paramref name="apiPath"/>). Both relative to <paramref name="endpoints"/>,
    /// so a host can mount them under a prefix. Peers then use that prefix as this node's URL.
    /// </summary>
    /// <returns>The group holding them, for the host to add caching or anonymous access to.</returns>
    public static RouteGroupBuilder MapRadarPublicEndpoints(this IEndpointRouteBuilder endpoints, string apiPath = "/api/v1")
    {
        var group = endpoints.MapGroup("");

        group.MapFederationEndpoints(Protocols, Json);

        // OpenRCT2 servers and browsers use the node itself as their master_server_url.
        group.MapOpenRCT2Endpoints();

        var api = group.MapGroup(apiPath);

        api.MapGet("/servers", (IServerRegistry registry, string? protocol, string? game, ServerSource? source) =>
            Results.Json(
                registry.Query(protocol, game, source)
                    .OrderBy(r => r.Protocol).ThenBy(r => r.Game).ThenBy(r => r.EndPoint.ToString())
                    .Select(r => new
                    {
                        r.Protocol,
                        r.Game,
                        Address = r.EndPoint.Address.ToString(),
                        r.EndPoint.Port,
                        r.Source,
                        r.Origin,
                        r.LastSeen,
                        r.ExpiresAt,
                        r.Properties,
                    }),
                Json));

        api.MapGet("/games", (IServerRegistry registry, IGameCatalog catalog) =>
            Results.Json(
                registry.Query()
                    .GroupBy(r => (r.Protocol, r.Game))
                    .Select(g => new
                    {
                        g.Key.Protocol,
                        g.Key.Game,
                        DisplayName = catalog.Find(g.Key.Protocol, g.Key.Game)?.DisplayName,
                        Servers = g.Count(),
                    })
                    .OrderBy(g => g.Protocol).ThenBy(g => g.Game),
                Json));

        return group;
    }

    /// <summary>A liveness check: <c>{ "status": "ok", "servers": n }</c>.</summary>
    public static RouteHandlerBuilder MapRadarHealth(this IEndpointRouteBuilder endpoints, string path = "/health") =>
        endpoints.MapGet(path, (IServerRegistry registry) => Results.Json(new { status = "ok", servers = registry.Count }, Json));
}
