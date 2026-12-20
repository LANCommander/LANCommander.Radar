using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using LANCommander.Plugins.Radar;
using LANCommander.Radar.Core;
using LANCommander.Radar.Core.Settings;
using LANCommander.Radar.Data;
using LANCommander.Radar.Federation;
using LANCommander.Radar.Hosting;
using LANCommander.Radar.UI;
using LANCommander.SDK.Plugins;
using LANCommander.Server.Plugins;
using LANCommander.Server.Plugins.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Tests;

/// <summary>
/// The plugin as LANCommander server sees it: its data and migrations, what it registers, its pages
/// and its endpoints behind the host's authorization. The tests stand in for the host, which
/// migrates the plugin's tables and then registers <c>IDbContextFactory&lt;RadarDbContext&gt;</c>.
/// </summary>
public sealed class PluginTests
{
    private static readonly (DatabaseEngine Engine, Func<RadarDbContext> Create)[] Engines =
    [
        (DatabaseEngine.Sqlite, () => new LANCommander.Radar.Data.Migrations.Sqlite.DesignTimeFactory().CreateDbContext([])),
        (DatabaseEngine.MySql, () => new LANCommander.Radar.Data.Migrations.MySql.DesignTimeFactory().CreateDbContext([])),
        (DatabaseEngine.PostgreSql, () => new LANCommander.Radar.Data.Migrations.PostgreSql.DesignTimeFactory().CreateDbContext([])),
    ];

    /// <summary>
    /// A node with nothing that reaches out: no masters (so no game ports), no upstreams and no game
    /// lists to download. Settings the database starts with, as an operator might have saved them.
    /// </summary>
    private static readonly JsonObject Quiet = JsonNode.Parse("""
        {
          "Upstreams": [], "GameLists": [],
          "GameSpy": { "Enabled": false }, "Quake3": { "Enabled": false },
          "Quake": { "QuakeWorld": { "Enabled": false }, "Quake2": { "Enabled": false } },
          "Unreal": { "Enabled": false }, "HalfLife": { "Enabled": false }, "IdTech4": { "Enabled": false }, "Cube": { "Enabled": false },
          "Tribes": { "Tribes1": { "Enabled": false }, "Starsiege": { "Enabled": false }, "Torque": { "Enabled": false }, "TribesNext": { "Enabled": false } },
          "Doom": { "Zandronum": { "Enabled": false }, "Odamex": { "Enabled": false } },
          "Federation": { "Enabled": false }
        }
        """)!.AsObject();

    /// <summary>As LANCommander checks its container in development.</summary>
    private static readonly ServiceProviderOptions Validated = new() { ValidateScopes = true, ValidateOnBuild = true };

    private static void SeedQuietly(TestDatabase database)
    {
        var defaults = RadarDefaults.Load();
        var seed = RadarConfiguration.Merge(RadarDefaults.Seed(defaults), Quiet)!.AsObject();

        using var radar = RadarConfiguration.Create(defaults, new DbSettingsStorage(database.Contexts, "test"), seed);
    }

    /// <summary>
    /// LANCommander's container for the plugin, after it has migrated the plugin's data. Like the
    /// host, it scopes the context factory.
    /// </summary>
    private static void AddPlugin(IServiceCollection services, TestDatabase database)
    {
        services.AddLogging();
        services.AddScoped<IDbContextFactory<RadarDbContext>>(_ => database.Contexts);
        RadarPlugin.AddRadarPlugin(services);
    }

    [Fact]
    public void Declares_itself_as_a_server_plugin_with_data_on_every_engine()
    {
        var attribute = typeof(RadarPlugin).Assembly.GetCustomAttribute<LANCommanderPluginAttribute>();

        Assert.NotNull(attribute);
        Assert.Equal(RadarPlugin.PluginId, attribute.Id);
        Assert.Equal(typeof(RadarPlugin), attribute.EntryPoint);
        Assert.Equal(PluginHost.Server, attribute.Hosts);
        Assert.Equal("Radar", attribute.DataId);

        var engines = attribute.MigrationAssemblies!
            .Select(name => Assembly.Load(name).GetCustomAttribute<PluginMigrationsAttribute>()!)
            .ToList();

        Assert.All(engines, m => Assert.Equal(typeof(RadarDbContext), m.ContextType));
        Assert.Equal([DatabaseEngine.Sqlite, DatabaseEngine.MySql, DatabaseEngine.PostgreSql], engines.Select(m => m.Engine).Order());
    }

    /// <summary>LANCommander's checks before it migrates a plugin, offline, for each engine.</summary>
    [Fact]
    public void Migrations_are_complete_alike_and_portable_on_every_engine()
    {
        var names = new List<string[]>();

        foreach (var (engine, create) in Engines)
        {
            using var context = create();

            Assert.NotNull(context.GetService<IMigrationsAssembly>().ModelSnapshot);
            Assert.False(context.Database.HasPendingModelChanges(), $"{engine}: the model has changes with no migration");
            Assert.Empty(PortabilityRules.Check(context.Model, engine, RadarDbContext.RadarDataId));

            names.Add(context.Database.GetMigrations().Select(id => id[(id.IndexOf('_') + 1)..]).ToArray());
        }

        Assert.All(names, n => Assert.Equal(names[0], n));
        Assert.All(Engines, e => Assert.All(e.Create().Model.GetEntityTypes(), t => Assert.StartsWith("Plugin_Radar_", t.GetTableName())));
    }

    [Fact]
    public void Asks_LANCommander_for_its_database_and_waits_for_it()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        RadarPlugin.AddRadarPlugin(services);
        using var provider = services.BuildServiceProvider(Validated);

        Assert.Contains(services, d => d.ImplementationInstance is PluginDbContextRegistration { ContextType: var type } && type == typeof(RadarDbContext));

        // Until the node runs, what pages and endpoints ask for says why it isn't there.
        Assert.False(provider.GetRequiredService<RadarRuntime>().IsRunning);
        Assert.Throws<RadarUnavailableException>(() => provider.GetRequiredService<IServerRegistry>());
        Assert.Throws<RadarUnavailableException>(() => provider.GetRequiredService<RadarConfiguration>());
    }

    [Fact]
    public void Registers_its_place_in_LANCommander()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        RadarPlugin.AddRadarPlugin(services);
        using var provider = services.BuildServiceProvider(Validated);

        Assert.Equal(RadarRoutes.Base, provider.GetRequiredService<IOptions<RadarUIOptions>>().Value.BasePath);
        Assert.Equal(typeof(RadarPlugin).Assembly, Assert.Single(provider.GetServices<IServerRouteAssemblyExtension>()).Assembly);
        Assert.Equal(RadarRoutes.Settings, Assert.Single(provider.GetServices<IPluginSettingsExtension>()).Href);
        Assert.Equal(RadarRoutes.EndpointPrefix, Assert.Single(provider.GetServices<IServerEndpointExtension>()).RoutePrefix);

        var group = Assert.Single(provider.GetServices<IServerNavigationGroupExtension>());
        var links = provider.GetServices<IServerNavigationExtension>().ToList();

        Assert.Equal(7, links.Count);
        Assert.All(links, l => Assert.Equal(group.Id, l.Section));
        Assert.All(links, l => Assert.StartsWith("/Plugins/", l.Href));
        Assert.Equal(links.Count, links.Select(l => l.Id).Distinct().Count());
    }

    [Fact]
    public async Task Runs_the_node_from_its_database()
    {
        using var database = await TestDatabase.CreateAsync();
        SeedQuietly(database);

        var services = new ServiceCollection();
        AddPlugin(services, database);
        await using var provider = services.BuildServiceProvider(Validated);
        var runtime = provider.GetRequiredService<RadarRuntime>();

        await runtime.StartNodeAsync(CancellationToken.None);

        Assert.True(runtime.IsRunning);
        Assert.NotNull(provider.GetRequiredService<IServerRegistry>());
        Assert.NotEmpty(provider.GetRequiredService<IEnumerable<IUpstreamClient>>());
        Assert.Contains(runtime.Services.GetServices<IHostedService>(), s => s is UpstreamPollingService);

        var radar = provider.GetRequiredService<RadarConfiguration>();
        Assert.Equal(RadarRuntime.SettingsLocation, radar.Store.Location);
        Assert.Empty(radar.Get<RadarOptions>(RadarOptions.SectionName).Upstreams);
        Assert.NotEmpty(radar.Get<RadarOptions>(RadarOptions.SectionName).Games);

        // The node's key is kept in the database, so its id outlives a restart.
        var nodeId = provider.GetRequiredService<NodeIdentity>().NodeId;
        Assert.NotNull(new DbNodeKeyStore(database.Contexts).Load());

        await runtime.StopAsync(CancellationToken.None);
        Assert.False(runtime.IsRunning);

        await runtime.StartNodeAsync(CancellationToken.None);
        Assert.Equal(nodeId, provider.GetRequiredService<NodeIdentity>().NodeId);
        await runtime.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_new_database_is_filled_from_the_built_in_defaults()
    {
        using var database = await TestDatabase.CreateAsync();

        using var radar = RadarConfiguration.Create(RadarDefaults.Load(), new DbSettingsStorage(database.Contexts, "test"));

        await using var db = database.Contexts.CreateDbContext();
        Assert.Equal(radar.Get<RadarOptions>(RadarOptions.SectionName).Upstreams.Select(u => u.Name), await db.Upstreams.OrderBy(u => u.Position).Select(u => u.Name).ToListAsync());
        Assert.Equal("gslist.cfg", (await db.GameLists.SingleAsync()).Name);
        Assert.NotEmpty(await db.Games.ToListAsync());
        Assert.Contains(await db.Settings.ToListAsync(), s => s.Key == "GameSpy:HeartbeatPort" && s.Value == "\"27900\"");
    }

    [Fact]
    public void Every_link_has_a_page_and_every_page_is_under_the_plugin()
    {
        var routes = typeof(RadarPlugin).Assembly.GetTypes()
            .SelectMany(t => t.GetCustomAttributes<RouteAttribute>())
            .Select(r => r.Template)
            .ToList();

        Assert.All(routes, r => Assert.StartsWith(RadarRoutes.Base, r, StringComparison.Ordinal));

        string[] expected = [RadarRoutes.Overview, RadarRoutes.Servers, RadarRoutes.Games, RadarRoutes.Upstreams, RadarRoutes.Federation, RadarRoutes.Relay, RadarRoutes.Settings];
        Assert.Equal(expected.Order(), routes.Order());

        // The views link to each other through RadarLinks; those links must land on these pages.
        var links = new RadarLinks(Options.Create(new RadarUIOptions { BasePath = RadarRoutes.Base }));
        Assert.Equal<string>(expected, [links.Overview, links.Servers, links.Games, links.Upstreams, links.Federation, links.Relay, links.Settings]);
    }

    /// <summary>
    /// Maps the endpoint extension the way LANCommander's PluginEndpoints does: under
    /// <c>/api/Plugins/{prefix}</c>, behind a policy no anonymous caller passes.
    /// </summary>
    [Fact]
    public async Task Public_endpoints_answer_anonymous_callers_behind_the_host_policy()
    {
        using var database = await TestDatabase.CreateAsync();
        SeedQuietly(database);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Host.UseDefaultServiceProvider(o => { o.ValidateScopes = true; o.ValidateOnBuild = true; });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddAuthentication(NobodyHandler.SchemeName).AddScheme<AuthenticationSchemeOptions, NobodyHandler>(NobodyHandler.SchemeName, null);
        builder.Services.AddAuthorization();
        AddPlugin(builder.Services, database);

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();

        foreach (var extension in app.Services.GetServices<IServerEndpointExtension>())
        {
            var group = app.MapGroup($"/api/Plugins/{extension.RoutePrefix}")
                .RequireAuthorization(policy => policy.RequireAuthenticatedUser().RequireAssertion(_ => false));

            extension.MapEndpoints(group);

            // A control: something on the same group that isn't opened stays shut.
            group.MapGet("/admin-only", () => "secret");
        }

        await app.StartAsync();

        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            using var http = new HttpClient { BaseAddress = new Uri(address) };
            var root = RadarRoutes.PublicEndpoints;

            Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync($"{root}/admin-only")).StatusCode);

            // Before the plugin initializes, the node isn't there to answer.
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await http.GetAsync($"{root}/health")).StatusCode);

            await app.Services.GetRequiredService<RadarRuntime>().StartNodeAsync(CancellationToken.None);

            var node = await http.GetFromJsonAsync<JsonObject>($"{root}/federation/v1/node");
            Assert.Equal(app.Services.GetRequiredService<NodeIdentity>().NodeId, node!["nodeId"]!.GetValue<string>());

            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"{root}/federation/v1/announcements")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"{root}/federation/v1/peers")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"{root}{RadarRoutes.ApiPath}/servers")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"{root}{RadarRoutes.ApiPath}/games")).StatusCode);

            var health = await http.GetFromJsonAsync<JsonObject>($"{root}/health");
            Assert.Equal("ok", health!["status"]!.GetValue<string>());
        }
        finally
        {
            await app.StopAsync();
        }
    }

    /// <summary>Authenticates nobody, so every caller is anonymous.</summary>
    private sealed class NobodyHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "Nobody";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.NoResult());
    }
}
