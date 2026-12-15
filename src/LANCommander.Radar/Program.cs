using LANCommander.Radar;
using LANCommander.Radar.Core;
using LANCommander.Radar.Core.Settings;
using LANCommander.Radar.Data;
using LANCommander.Radar.Data.Migrations.Sqlite;
using LANCommander.Radar.Hosting;
using LANCommander.Radar.Protocols.Tribes;
using LANCommander.Radar.Components;
using LANCommander.Radar.UI;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// Radar keeps its settings and data in a SQLite file (data/radar.db unless ConnectionStrings:Radar
// says otherwise), with the same tables LANCommander keeps for the plugin. It's migrated here,
// before anything reads it.
var connectionString = builder.Configuration.GetConnectionString("Radar") ?? "Data Source=data/radar.db";
var database = await RadarSqlite.OpenAsync(connectionString);

using (var startupLogs = LoggerFactory.Create(logging => logging.AddConfiguration(builder.Configuration.GetSection("Logging")).AddConsole()))
{
    // A node from before the database kept its data in files in data/; they move in once.
    LegacyDataImport.Run(database, "data", startupLogs.CreateLogger("LANCommander.Radar.Data"));
}

// The database is the source of truth for every Radar setting. An empty one is filled from the
// built-in defaults, with any Radar settings this host still has (an old appsettings.json,
// Radar__* environment variables, an old data/settings.json) laid over them; after that those
// are no longer read.
var defaults = RadarDefaults.Load();
var radar = RadarConfiguration.Create(
    defaults,
    new DbSettingsStorage(database, Path.GetFullPath(new SqliteConnectionStringBuilder(connectionString).DataSource)),
    RadarDefaults.Seed(defaults, builder.Configuration, "data/settings.json"));

builder.Services.AddSingleton<IDbContextFactory<RadarDbContext>>(database);
builder.Services.AddRadar(radar);

// Public reads (/api/v1, /federation/v1) are cached for a short while, so many browsers or peers
// asking at once cost one registry walk. Signed-in admins bypass it (the default policy skips
// authenticated requests). Cache-Control lets a reverse proxy or CDN in front cache them too.
var httpCacheSeconds = radar.Get<RadarOptions>(RadarOptions.SectionName).HttpCacheSeconds;
const string PublicCache = "public";

builder.Services.AddOutputCache(o =>
{
    if (httpCacheSeconds > 0)
        o.AddPolicy(PublicCache, b => b.Expire(TimeSpan.FromSeconds(httpCacheSeconds)).SetVaryByQuery("*"));
    else
        o.AddPolicy(PublicCache, b => b.NoCache());
});

// Admin interface. It needs the admin password, which gets generated into data/admin-password.txt
// if none is configured. /api/v1, /federation/v1, /health and the game endpoints stay public.
builder.Services.AddAdminAuth(builder.Configuration);
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddRadarUI();

var app = builder.Build();

// Create (or load) the admin password at startup so its location is logged right away.
_ = app.Services.GetRequiredService<AdminPassword>();

await app.Services.InitializeRadarAsync(app.Lifetime.ApplicationStopping);

var publicEndpoints = app.MapRadarPublicEndpoints();

if (httpCacheSeconds > 0)
{
    publicEndpoints.CacheOutput(PublicCache);
    publicEndpoints.AddEndpointFilter(async (context, next) =>
    {
        context.HttpContext.Response.Headers.CacheControl = $"public, max-age={httpCacheSeconds}";
        return await next(context);
    });
}

// TribesNext clients call fixed paths at the root of the master's host, so only the standalone app
// can serve them.
app.MapTribesNextEndpoints();
app.MapRadarHealth();

app.UseAuthentication();
app.UseAuthorization();
app.UseOutputCache();
app.UseAntiforgery();
app.MapStaticAssets();
app.MapAdminLogin();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode().RequireAuthorization();

app.Run();

public partial class Program;
