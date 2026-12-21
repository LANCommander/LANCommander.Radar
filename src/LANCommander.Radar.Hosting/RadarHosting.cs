using System.Text.Json;
using System.Text.Json.Serialization;
using LANCommander.Radar.Core;
using LANCommander.Radar.Core.Settings;
using LANCommander.Radar.Data;
using LANCommander.Radar.Discord;
using LANCommander.Radar.Federation;
using LANCommander.Radar.Protocols.Cube;
using LANCommander.Radar.Protocols.Doom;
using LANCommander.Radar.Protocols.GameSpy;
using LANCommander.Radar.Protocols.HalfLife;
using LANCommander.Radar.Protocols.HydroThunder;
using LANCommander.Radar.Protocols.IdTech4;
using LANCommander.Radar.Protocols.Mta;
using LANCommander.Radar.Protocols.OpenRCT2;
using LANCommander.Radar.Protocols.Quake;
using LANCommander.Radar.Protocols.Quake3;
using LANCommander.Radar.Protocols.RedFaction;
using LANCommander.Radar.Protocols.Tes3mp;
using LANCommander.Radar.Protocols.Tribes;
using LANCommander.Radar.Protocols.Unreal;
using LANCommander.Radar.Protocols.Warband;
using LANCommander.Radar.Relay;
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
        OpenRCT2Protocol.Protocol, Tes3mpProtocol.Protocol, RedFactionProtocol.Protocol, MtaProtocol.Protocol,
        WarbandProtocol.Protocol, HydroThunderProtocol.Protocol,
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
        services.AddRedFactionProtocol(config);
        services.AddMtaProtocol(config);
        services.AddWarbandProtocol(config);
        services.AddHydroThunderProtocol(config);
        services.AddRadarRelay(config);
        services.AddFederation(config);
        services.AddDiscordBot(config);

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
    /// The endpoints anyone may call: federation (<c>Federation/V1</c>, which peers pull) and the
    /// read-only listing API (<paramref name="apiPath"/>). Both relative to <paramref name="endpoints"/>,
    /// so a host can mount them under a prefix. Peers then use that prefix as this node's URL.
    /// </summary>
    /// <returns>The group holding them, for the host to add caching or anonymous access to.</returns>
    public static RouteGroupBuilder MapRadarPublicEndpoints(this IEndpointRouteBuilder endpoints, string apiPath = "/Api/V1")
    {
        var group = endpoints.MapGroup("");

        group.MapFederationEndpoints(Protocols, Json);

        // OpenRCT2 servers and browsers use the node itself as their master_server_url.
        group.MapOpenRCT2Endpoints();

        // MTA servers and browsers have master.multitheftauto.com built in: only its host can be pointed at a node.
        group.MapMtaEndpoints();

        // Warband servers and browsers have warbandmain.taleworlds.com built in, on port 80: only its host can be pointed at a node.
        group.MapWarbandEndpoints();

        var api = group.MapGroup(apiPath).WithTags("Listings");

        api.MapGet("/Servers", (IServerRegistry registry, string? protocol, string? game, ServerSource? source) =>
            Results.Json(
                registry.Query(protocol, game, source)
                    .OrderBy(r => r.Protocol).ThenBy(r => r.Game).ThenBy(r => r.EndPoint.ToString())
                    .Select(r => new ServerListing(
                        r.Protocol,
                        r.Game,
                        r.EndPoint.Address.ToString(),
                        r.EndPoint.Port,
                        r.Source,
                        r.Origin,
                        r.LastSeen,
                        r.ExpiresAt,
                        r.Properties)),
                Json))
            .WithName("GetServers")
            .WithSummary("Every listing this node knows, with where it came from")
            .WithDescription("All filters are optional: `protocol` is the protocol family (e.g. `gamespy`, `quake3`), " +
                "`game` the game id within it, `source` one of `Local`, `Peer` or `Upstream`.")
            .Produces<IEnumerable<ServerListing>>();

        api.MapGet("/Games", (IServerRegistry registry, IGameCatalog catalog) =>
            Results.Json(
                registry.Query()
                    .GroupBy(r => (r.Protocol, r.Game))
                    .Select(g => new GameSummary(
                        g.Key.Protocol,
                        g.Key.Game,
                        catalog.Find(g.Key.Protocol, g.Key.Game)?.DisplayName,
                        g.Count()))
                    .OrderBy(g => g.Protocol).ThenBy(g => g.Game),
                Json))
            .WithName("GetGames")
            .WithSummary("Server counts per game")
            .Produces<IEnumerable<GameSummary>>();

        return group;
    }

    /// <summary>A liveness check: <c>{ "status": "ok", "servers": n }</c>.</summary>
    public static RouteHandlerBuilder MapRadarHealth(this IEndpointRouteBuilder endpoints, string path = "/Health") =>
        endpoints.MapGet(path, (IServerRegistry registry) => Results.Json(new HealthStatus("ok", registry.Count), Json))
            .WithTags("Health")
            .WithName("GetHealth")
            .WithSummary("Liveness check, with the number of listings held")
            .Produces<HealthStatus>();
}

/// <summary>One listing in <c>GET /Api/V1/Servers</c>.</summary>
/// <param name="Protocol">Protocol family, e.g. <c>gamespy</c> or <c>quake3</c>. Always lower case.</param>
/// <param name="Game">Game id within the protocol. Always lower case.</param>
/// <param name="Address">The address clients query and connect to.</param>
/// <param name="Port">The port clients query (the query port for GameSpy).</param>
/// <param name="Source">Where the listing came from.</param>
/// <param name="Origin">Node id for local and peer listings, the upstream's name for upstream ones.</param>
/// <param name="LastSeen">When the server last heartbeated or was last seen in a list.</param>
/// <param name="ExpiresAt">When the listing drops unless refreshed.</param>
/// <param name="Properties">Protocol-specific details (hostname, map, player counts, version...).</param>
public sealed record ServerListing(
    string Protocol,
    string Game,
    string Address,
    int Port,
    ServerSource Source,
    string? Origin,
    DateTimeOffset LastSeen,
    DateTimeOffset ExpiresAt,
    IReadOnlyDictionary<string, string> Properties);

/// <summary>One game in <c>GET /Api/V1/Games</c>.</summary>
/// <param name="Protocol">Protocol family. Always lower case.</param>
/// <param name="Game">Game id within the protocol. Always lower case.</param>
/// <param name="DisplayName">The game's name, if the catalog knows it.</param>
/// <param name="Servers">Listings held for it.</param>
public sealed record GameSummary(string Protocol, string Game, string? DisplayName, int Servers);

/// <summary>Body of <c>GET /Health</c>.</summary>
public sealed record HealthStatus(string Status, int Servers);
