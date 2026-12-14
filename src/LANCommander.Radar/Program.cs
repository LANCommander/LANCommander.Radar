using LANCommander.Radar;
using LANCommander.Radar.Core;
using LANCommander.Radar.Federation;
using LANCommander.Radar.Protocols.GameSpy;
using LANCommander.Radar.Protocols.HalfLife;
using LANCommander.Radar.Protocols.IdTech4;
using LANCommander.Radar.Protocols.Cube;
using LANCommander.Radar.Protocols.Doom;
using LANCommander.Radar.Protocols.Quake;
using LANCommander.Radar.Protocols.Quake3;
using LANCommander.Radar.Protocols.Tribes;
using LANCommander.Radar.Protocols.Unreal;
using LANCommander.Radar.Components;
using LANCommander.Radar.UI;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<RadarOptions>(builder.Configuration.GetSection(RadarOptions.SectionName));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IServerRegistry, InMemoryServerRegistry>();
builder.Services.AddSingleton(sp => new ListRequestLimiter(sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<RadarOptions>>()));
builder.Services.AddSingleton<LearnedGameKeys>();
builder.Services.AddSingleton<IGameCatalog, GameCatalog>();
builder.Services.AddSingleton(sp => new GameListDownloader(
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<RadarOptions>>(),
    new HttpClient { Timeout = TimeSpan.FromSeconds(60) },
    sp.GetRequiredService<ILogger<GameListDownloader>>()));
builder.Services.AddSingleton<UpstreamStatusTracker>();
builder.Services.AddHostedService<RegistrySweepService>();
builder.Services.AddHostedService<UpstreamPollingService>();
builder.Services.AddSingleton<ServerQueryTracker>();
builder.Services.AddHostedService<ServerQueryService>();

builder.Services.AddGameSpyProtocol(builder.Configuration);
builder.Services.AddQuake3Protocol(builder.Configuration);
builder.Services.AddQuakeProtocols(builder.Configuration);
builder.Services.AddUnrealProtocol(builder.Configuration);
builder.Services.AddTribesProtocols(builder.Configuration);
builder.Services.AddHalfLifeProtocol(builder.Configuration);
builder.Services.AddIdTech4Protocol(builder.Configuration);
builder.Services.AddCubeProtocol(builder.Configuration);
builder.Services.AddDoomProtocols(builder.Configuration);
builder.Services.AddFederation(builder.Configuration);

builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));

// Admin interface. It needs the admin password, which gets generated into data/admin-password.txt
// if none is configured. /api/v1, /federation/v1, /health and the game endpoints stay public.
builder.Services.AddAdminAuth(builder.Configuration);
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddRadarUI();

var app = builder.Build();

// Create (or load) the admin password at startup so its location is logged right away.
_ = app.Services.GetRequiredService<AdminPassword>();

// Fetch configured game lists that haven't been downloaded yet, then load them up front so a
// missing or broken list shows up in the startup log, not on the first heartbeat.
await app.Services.GetRequiredService<GameListDownloader>().EnsureAsync(app.Lifetime.ApplicationStopping);
_ = app.Services.GetRequiredService<IGameCatalog>().All;

string[] protocols = [GameSpyOptions.Protocol, Quake3Protocol.Protocol, QuakeWorldProtocol.Protocol, Quake2Protocol.Protocol, UnrealMasterProtocol.Protocol, DarkstarProtocol.Protocol, TorqueProtocol.Protocol, HalfLifeProtocol.Protocol, IdTech4Protocol.Protocol, CubeProtocol.Protocol, ZandronumProtocol.Protocol, OdamexProtocol.Protocol];

app.MapFederationEndpoints(protocols);
app.MapTribesNextEndpoints();

var api = app.MapGroup("/api/v1");

api.MapGet("/servers", (IServerRegistry registry, string? protocol, string? game, ServerSource? source) =>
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
        }));

api.MapGet("/games", (IServerRegistry registry, IGameCatalog catalog) =>
    registry.Query()
        .GroupBy(r => (r.Protocol, r.Game))
        .Select(g => new
        {
            g.Key.Protocol,
            g.Key.Game,
            DisplayName = catalog.Find(g.Key.Protocol, g.Key.Game)?.DisplayName,
            Servers = g.Count(),
        })
        .OrderBy(g => g.Protocol).ThenBy(g => g.Game));

app.MapGet("/health", (IServerRegistry registry) => Results.Ok(new { status = "ok", servers = registry.Count }));

app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();
app.MapStaticAssets();
app.MapAdminLogin();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode().RequireAuthorization();

app.Run();

public partial class Program;
