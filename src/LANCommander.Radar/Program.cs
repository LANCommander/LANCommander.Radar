using LANCommander.Radar;
using LANCommander.Radar.Core;
using LANCommander.Radar.Core.Settings;
using LANCommander.Radar.Accounts;
using LANCommander.Radar.Data;
using LANCommander.Radar.Data.Migrations.Sqlite;
using LANCommander.Radar.Hosting;
using LANCommander.Radar.Protocols.Tribes;
using LANCommander.Radar.Components;
using LANCommander.Radar.UI;
using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// Radar keeps its settings and data in a SQLite file (data/radar.db unless ConnectionStrings:Radar
// says otherwise), with the same tables LANCommander keeps for the plugin. It's migrated here,
// before anything reads it.
var connectionString = builder.Configuration.GetConnectionString("Radar") ?? "Data Source=data/radar.db";
var database = await RadarSqlite.OpenAsync(connectionString);
var users = await UsersDbContext.OpenAsync(connectionString);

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
builder.Services.AddSingleton(users);
builder.Services.AddRadar(radar);

// Public reads (/api/v1, /federation/v1) are cached for a short while, so many browsers or peers
// asking at once cost one registry walk. Signed-in admins bypass it (the default policy skips
// authenticated requests). Cache-Control lets a reverse proxy or CDN in front cache them too.
var httpCacheSeconds = radar.Get<RadarOptions>(RadarOptions.SectionName).HttpCacheSeconds;
const string PublicCache = "public";

// The public site (landing page, server browser, patcher, guides): its pages are cached for
// Radar:Site:CacheSeconds, and the browser reads a snapshot rebuilt at most that often.
var site = builder.Configuration.GetSection(SiteOptions.SectionName).Get<SiteOptions>() ?? new SiteOptions();
builder.Services.Configure<SiteOptions>(builder.Configuration.GetSection(SiteOptions.SectionName));
builder.Services.AddSingleton<PublicDirectory>();

// Text and formats in the browser's language, where Radar has a translation (see SiteLocalization).
builder.Services.AddSiteLocalization();

builder.Services.AddOutputCache(o =>
{
    if (httpCacheSeconds > 0)
        o.AddPolicy(PublicCache, b => b.Expire(TimeSpan.FromSeconds(httpCacheSeconds)).SetVaryByQuery("*"));
    else
        o.AddPolicy(PublicCache, b => b.NoCache());

    if (site.CacheSeconds > 0)
        o.AddPolicy(SitePolicies.Cache, b => b.Expire(TimeSpan.FromSeconds(site.CacheSeconds)).SetVaryByQuery("*")
            // One copy per language the pages were rendered in.
            .VaryByValue(_ => new("culture", System.Globalization.CultureInfo.CurrentUICulture.Name)));
    else
        o.AddPolicy(SitePolicies.Cache, b => b.NoCache());
});

// Public pages and /api/v1 are limited per client address (fixed one-minute windows). Loopback
// isn't limited, so a reverse proxy without TrustForwardedHeaders doesn't get everyone blocked
// as one address; behind one, turn TrustForwardedHeaders on.
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.OnRejected = (context, _) =>
    {
        context.HttpContext.Response.Headers.RetryAfter = "60";
        return ValueTask.CompletedTask;
    };
    o.AddPolicy(SitePolicies.RateLimit, context =>
    {
        var address = context.Connection.RemoteIpAddress;

        if (site.RequestsPerMinute <= 0 || address is null || IPAddress.IsLoopback(address))
            return RateLimitPartition.GetNoLimiter("unlimited");

        return RateLimitPartition.GetFixedWindowLimiter(
            address.IsIPv4MappedToIPv6 ? address.MapToIPv4().ToString() : address.ToString(),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = site.RequestsPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
    });
});

// Admin interface. It needs an admin (see UserStore): the first is created on first start, with a
// generated password in data/admin-password.txt if none is configured. /api/v1, /federation/v1,
// /health and the game endpoints stay public.
builder.Services.AddAdminAuth(builder.Configuration);
// An OpenAPI document of the public HTTP API (/openapi/v1.json), and Scalar's reference page for
// it (/api/docs). Both public, like the endpoints they describe.
builder.Services.AddRadarOpenApi();
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
// The admin views live under /admin, leaving the root to the public site.
builder.Services.AddRadarUI(o => o.BasePath = "/admin");

var app = builder.Build();

if (site.TrustForwardedHeaders)
{
    var forwarded = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto };
    forwarded.KnownIPNetworks.Clear();
    forwarded.KnownProxies.Clear();
    app.UseForwardedHeaders(forwarded);
}

// Before anything renders text, and before the output cache, whose keys include the language.
app.UseRequestLocalization();

// Create the first user at startup, so where its password is gets logged right away.
app.Services.GetRequiredService<UserStore>().EnsureUser();

await app.Services.InitializeRadarAsync(app.Lifetime.ApplicationStopping);

var publicEndpoints = app.MapRadarPublicEndpoints();

publicEndpoints.RequireRateLimiting(SitePolicies.RateLimit);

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
app.MapRadarOpenApi();

app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.UseOutputCache();
app.UseMiddleware<PublicPageCaching>();
app.UseAntiforgery();
app.MapStaticAssets();
app.MapAdminLogin();

// The admin pages were at the root before the public site.
foreach (var path in new[] { RadarLinks.GamesPath, RadarLinks.UpstreamsPath, RadarLinks.FederationPath, RadarLinks.SettingsPath })
    app.MapGet("/" + path, () => Results.Redirect("/admin/" + path, permanent: false));
app.MapRazorComponents<App>().AddInteractiveServerRenderMode().RequireAuthorization(AdminAuthExtensions.AdminRole);

app.Run();

public partial class Program;
