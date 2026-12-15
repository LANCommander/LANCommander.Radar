using System.Net;
using System.Text.Json.Nodes;
using LANCommander.Radar.Core;
using LANCommander.Radar.Core.Settings;
using LANCommander.Radar.Data;
using LANCommander.Radar.Federation;
using LANCommander.Radar.Hosting;
using LANCommander.Radar.Protocols.Quake3;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Tests;

public sealed class SettingsTests
{
    /// <summary>Built-in defaults: three upstreams and some scalars.</summary>
    private static IConfigurationRoot Defaults(Dictionary<string, string?>? extra = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["Radar:ServerTtlSeconds"] = "600",
            ["Radar:AllowUnknownGames"] = "true",
            ["Radar:ListRateLimit:Enabled"] = "true",
            ["Radar:ListRateLimit:PerAddressBurst"] = "20",
            ["Radar:Federation:Enabled"] = "true",
            ["Radar:Federation:TrustMode"] = "Open",
        };

        for (var i = 0; i < 3; i++)
        {
            values[$"Radar:Upstreams:{i}:Name"] = $"up{i}";
            values[$"Radar:Upstreams:{i}:Protocol"] = "fake";
            values[$"Radar:Upstreams:{i}:Host"] = $"master{i}.example.com";
            values[$"Radar:Upstreams:{i}:Port"] = "27950";
            values[$"Radar:Upstreams:{i}:Games:0"] = "g";
        }

        foreach (var (key, value) in extra ?? [])
            values[key] = value;

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static RadarConfiguration Create(IConfiguration? defaults = null, IRadarSettingsStorage? storage = null) =>
        RadarConfiguration.Create(defaults ?? Defaults(), storage ?? new InMemorySettingsStorage());

    private static JsonNode? Saved(RadarConfiguration radar, params string[] path)
    {
        JsonNode? node = radar.Store.Current;

        foreach (var part in path)
            node = node?[part];

        return node;
    }

    [Fact]
    public void An_empty_storage_is_filled_from_the_defaults()
    {
        var storage = new InMemorySettingsStorage();
        using var radar = Create(storage: storage);

        var options = radar.Get<RadarOptions>(RadarOptions.SectionName);

        Assert.Equal(3, options.Upstreams.Count);
        Assert.Equal(600, options.ServerTtlSeconds);
        Assert.False(radar.IsCustomized<RadarOptions>(RadarOptions.SectionName));
        Assert.Equal("up2", storage.Load()["Radar"]!["Upstreams"]![2]!["Name"]!.GetValue<string>());
        Assert.Equal("600", storage.Load()["Radar"]!["ServerTtlSeconds"]!.GetValue<string>());
    }

    [Fact]
    public void A_seed_fills_an_empty_storage_instead_of_the_defaults()
    {
        var seed = new JsonObject { ["ServerTtlSeconds"] = 90 };
        using var radar = RadarConfiguration.Create(Defaults(), new InMemorySettingsStorage(), seed);

        Assert.Equal(90, radar.Get<RadarOptions>(RadarOptions.SectionName).ServerTtlSeconds);
        Assert.True(radar.IsCustomized<RadarOptions>(RadarOptions.SectionName, nameof(RadarOptions.ServerTtlSeconds)));

        // A setting the seed doesn't have takes its default.
        Assert.Equal(3, radar.Get<RadarOptions>(RadarOptions.SectionName).Upstreams.Count);
    }

    [Fact]
    public void A_saved_list_replaces_the_default_list_rather_than_merging_by_index()
    {
        using var radar = Create();

        var options = radar.Get<RadarOptions>(RadarOptions.SectionName);
        options.Upstreams.RemoveAt(0);
        radar.Save(RadarOptions.SectionName, options);

        var upstreams = radar.Get<RadarOptions>(RadarOptions.SectionName).Upstreams;
        Assert.Equal(["up1", "up2"], upstreams.Select(u => u.Name));

        options.Upstreams.Clear();
        radar.Save(RadarOptions.SectionName, options);

        Assert.Empty(radar.Get<RadarOptions>(RadarOptions.SectionName).Upstreams);
    }

    [Fact]
    public void Customized_means_different_from_the_defaults()
    {
        using var radar = Create();

        var options = radar.Get<RadarOptions>(RadarOptions.SectionName);
        radar.Save(RadarOptions.SectionName, options);
        Assert.False(radar.IsCustomized<RadarOptions>(RadarOptions.SectionName));

        options.ServerTtlSeconds = 120;
        options.ListRateLimit.PerAddressBurst = 50;
        radar.Save(RadarOptions.SectionName, options);

        Assert.True(radar.IsCustomized<RadarOptions>(RadarOptions.SectionName));
        Assert.True(radar.IsCustomized<RadarOptions>(RadarOptions.SectionName, nameof(RadarOptions.ServerTtlSeconds)));
        Assert.False(radar.IsCustomized<RadarOptions>(RadarOptions.SectionName, nameof(RadarOptions.Upstreams)));
        Assert.Equal(120, radar.Get<RadarOptions>(RadarOptions.SectionName).ServerTtlSeconds);

        // Back to the default values: no longer customized, though the values stay saved.
        options.ServerTtlSeconds = 600;
        options.ListRateLimit.PerAddressBurst = 20;
        radar.Save(RadarOptions.SectionName, options);

        Assert.False(radar.IsCustomized<RadarOptions>(RadarOptions.SectionName));
        Assert.Equal("600", Saved(radar, "Radar", "ServerTtlSeconds")!.GetValue<string>());
    }

    [Fact]
    public void Changing_a_default_leaves_saved_settings_alone()
    {
        var defaults = Defaults();
        using var radar = Create(defaults);

        defaults["Radar:AllowUnknownGames"] = "false";
        defaults["Radar:HttpCacheSeconds"] = "7";
        defaults.Reload();

        var current = radar.Get<RadarOptions>(RadarOptions.SectionName);
        Assert.True(current.AllowUnknownGames); // the database has it
        Assert.Equal(7, current.HttpCacheSeconds); // the database doesn't, so the default applies
    }

    [Fact]
    public void Saving_some_properties_leaves_the_others_alone()
    {
        using var radar = Create();

        // Two editors opened at the same time: one changes the upstreams, the other the TTL.
        var upstreamEditor = radar.Get<RadarOptions>(RadarOptions.SectionName);
        var registryEditor = radar.Get<RadarOptions>(RadarOptions.SectionName);

        upstreamEditor.Upstreams.RemoveAt(2);
        radar.Save(RadarOptions.SectionName, upstreamEditor, properties: [nameof(RadarOptions.Upstreams)]);

        registryEditor.ServerTtlSeconds = 90;
        radar.Save(RadarOptions.SectionName, registryEditor, properties: [nameof(RadarOptions.ServerTtlSeconds)]);

        var current = radar.Get<RadarOptions>(RadarOptions.SectionName);
        Assert.Equal(2, current.Upstreams.Count);
        Assert.Equal(90, current.ServerTtlSeconds);
    }

    [Fact]
    public void Saving_a_section_leaves_nested_sections_alone()
    {
        using var radar = Create();

        var federation = radar.Get<FederationOptions>(FederationOptions.SectionName);
        federation.TrustMode = TrustMode.Peers;
        radar.Save(FederationOptions.SectionName, federation);

        var options = radar.Get<RadarOptions>(RadarOptions.SectionName);
        options.ServerTtlSeconds = 60;
        radar.Save(RadarOptions.SectionName, options);

        Assert.Equal(TrustMode.Peers, radar.Get<FederationOptions>(FederationOptions.SectionName).TrustMode);
        Assert.Equal("Peers", Saved(radar, "Radar", "Federation", "TrustMode")!.GetValue<string>());
    }

    [Fact]
    public void Reset_goes_back_to_the_defaults()
    {
        using var radar = Create();

        var options = radar.Get<RadarOptions>(RadarOptions.SectionName);
        options.Upstreams.Clear();
        options.ServerTtlSeconds = 60;
        radar.Save(RadarOptions.SectionName, options);

        radar.Reset<RadarOptions>(RadarOptions.SectionName, [nameof(RadarOptions.Upstreams)]);

        Assert.Equal(3, radar.Get<RadarOptions>(RadarOptions.SectionName).Upstreams.Count);
        Assert.Equal(60, radar.Get<RadarOptions>(RadarOptions.SectionName).ServerTtlSeconds);

        radar.Reset<RadarOptions>(RadarOptions.SectionName);

        Assert.Equal(600, radar.Get<RadarOptions>(RadarOptions.SectionName).ServerTtlSeconds);
        Assert.False(radar.IsCustomized<RadarOptions>(RadarOptions.SectionName));
    }

    [Fact]
    public void Options_monitors_see_saved_changes_at_once()
    {
        using var radar = Create();
        var services = new ServiceCollection();
        services.Configure<RadarOptions>(radar.Configuration.GetSection(RadarOptions.SectionName));
        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<RadarOptions>>();

        Assert.Equal(3, monitor.CurrentValue.Upstreams.Count);

        var options = radar.Get<RadarOptions>(RadarOptions.SectionName);
        options.Upstreams[1].Enabled = false;
        radar.Save(RadarOptions.SectionName, options);

        Assert.False(monitor.CurrentValue.Upstreams[1].Enabled);
        Assert.Equal(3, monitor.CurrentValue.Upstreams.Count);
    }

    [Fact]
    public void Restart_is_flagged_only_for_changes_that_need_one()
    {
        using var radar = Create();

        var options = radar.Get<RadarOptions>(RadarOptions.SectionName);
        Assert.False(radar.Save(RadarOptions.SectionName, options, needsRestart: true));
        Assert.Empty(radar.PendingRestart);

        options.HttpCacheSeconds = 5;
        Assert.True(radar.Save(RadarOptions.SectionName, options, needsRestart: true));
        Assert.Equal([RadarOptions.SectionName], radar.PendingRestart);
    }

    [Fact]
    public async Task Settings_survive_a_restart_in_the_database()
    {
        using var database = await TestDatabase.CreateAsync();

        using (var radar = Create(storage: new DbSettingsStorage(database.Contexts, "test")))
        {
            var options = radar.Get<RadarOptions>(RadarOptions.SectionName);
            options.Upstreams = [new UpstreamDefinition { Name = "only", Protocol = "fake", Host = "h", Port = 1, Games = ["g", "h"], Enabled = false }];
            options.ServerTtlSeconds = 45;
            radar.Save(RadarOptions.SectionName, options);

            var federation = radar.Get<FederationOptions>(FederationOptions.SectionName);
            federation.Peers = [new PeerDefinition { Url = "https://peer.example.com" }];
            federation.PublicUrl = "https://me.example.com";
            radar.Save(FederationOptions.SectionName, federation);
        }

        // The lists are tables of their own; the rest a row per value.
        await using (var db = database.Contexts.CreateDbContext())
        {
            var upstream = Assert.Single(await db.Upstreams.ToListAsync());
            Assert.Equal(["g", "h"], upstream.Games);
            Assert.False(upstream.Enabled);
            Assert.Equal("https://peer.example.com", Assert.Single(await db.FederationPeers.ToListAsync()).Url);
            Assert.Equal("\"45\"", (await db.Settings.SingleAsync(s => s.Key == "ServerTtlSeconds")).Value);
            Assert.DoesNotContain(await db.Settings.ToListAsync(), s => s.Key.StartsWith("Upstreams", StringComparison.Ordinal));
        }

        using var restarted = Create(storage: new DbSettingsStorage(database.Contexts, "test"));
        var reloaded = restarted.Get<RadarOptions>(RadarOptions.SectionName);

        Assert.Equal("only", Assert.Single(reloaded.Upstreams).Name);
        Assert.False(reloaded.Upstreams[0].Enabled);
        Assert.Equal(45, reloaded.ServerTtlSeconds);
        Assert.Equal("https://me.example.com", restarted.Get<FederationOptions>(FederationOptions.SectionName).PublicUrl);

        // What was loaded compares equal to what was saved: saving it again changes nothing.
        Assert.False(restarted.Save(RadarOptions.SectionName, reloaded, needsRestart: true));
        Assert.Empty(restarted.PendingRestart);
    }

    [Fact]
    public async Task An_emptied_list_stays_empty_in_the_database()
    {
        using var database = await TestDatabase.CreateAsync();
        var defaults = Defaults(new() { ["Radar:Quake3:Listeners:0:Port"] = "20510", ["Radar:Quake3:Listeners:0:Game"] = "CallOfDuty" });

        using (var radar = Create(defaults, new DbSettingsStorage(database.Contexts, "test")))
        {
            Assert.Single(radar.Get<Quake3Options>(Quake3Options.SectionName).Listeners);

            var quake3 = radar.Get<Quake3Options>(Quake3Options.SectionName);
            quake3.Listeners.Clear();
            radar.Save(Quake3Options.SectionName, quake3);
        }

        using var restarted = Create(defaults, new DbSettingsStorage(database.Contexts, "test"));
        Assert.Empty(restarted.Get<Quake3Options>(Quake3Options.SectionName).Listeners);
    }

    [Fact]
    public void The_built_in_defaults_bind_and_name_no_files()
    {
        var defaults = RadarDefaults.Load();
        var options = defaults.GetSection(RadarOptions.SectionName).Get<RadarOptions>()!;

        Assert.NotEmpty(options.Upstreams);
        Assert.NotEmpty(options.Games);
        Assert.Equal("gslist.cfg", Assert.Single(options.GameLists).ResolveName());
        Assert.DoesNotContain(defaults.AsEnumerable(), pair => pair.Key.EndsWith("Path", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Settings_from_before_the_database_carry_over_into_the_seed()
    {
        var directory = Directory.CreateTempSubdirectory();

        try
        {
            var legacy = Path.Combine(directory.FullName, "settings.json");
            File.WriteAllText(legacy, """
                { "Radar": { "ServerTtlSeconds": 77, "Upstreams": [ { "Name": "kept", "Protocol": "fake", "Host": "h", "Port": 1 } ],
                             "UpstreamCachePath": "data/upstreams", "Federation": { "KeyPath": "data/node-key.pem" } } }
                """);

            var host = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Radar:Admin:Password"] = "secret",
                ["Radar:HttpCacheSeconds"] = "5",
                ["Radar:GameLists:0:Url"] = "https://example.test/lists/gslist.cfg",
                ["Radar:GameLists:0:Path"] = "data/gamelists/mine.cfg",
            }).Build();

            var seed = RadarDefaults.Seed(Defaults(), host, legacy);
            using var radar = RadarConfiguration.Create(Defaults(), new InMemorySettingsStorage(), seed);
            var options = radar.Get<RadarOptions>(RadarOptions.SectionName);

            Assert.Equal(77, options.ServerTtlSeconds);
            Assert.Equal(5, options.HttpCacheSeconds);
            Assert.Equal("kept", Assert.Single(options.Upstreams).Name);
            Assert.Equal("mine.cfg", Assert.Single(options.GameLists).Name);
            Assert.Null(seed["Admin"]);
            Assert.Null(seed["UpstreamCachePath"]);
            Assert.Null(seed["Federation"]?["KeyPath"]);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task An_edited_upstream_is_polled_again_at_once()
    {
        using var radar = Create(Defaults(new() { ["Radar:Upstreams:0:IntervalSeconds"] = "3600" }));
        var services = new ServiceCollection();
        services.Configure<RadarOptions>(radar.Configuration.GetSection(RadarOptions.SectionName));
        using var provider = services.BuildServiceProvider();

        var hosts = new List<string>();
        var client = new RecordingClient(hosts);
        var time = new ManualTimeProvider();
        var service = new UpstreamPollingService(
            [client], new InMemoryServerRegistry(time), new UpstreamStatusTracker(), TestUpstreams.NoCache(), new ServerQueryTracker(),
            provider.GetRequiredService<IOptionsMonitor<RadarOptions>>(), time, NullLogger<UpstreamPollingService>.Instance);

        await service.PollDueAsync(CancellationToken.None);
        Assert.Contains("master0.example.com", hosts);
        hosts.Clear();

        await service.PollDueAsync(CancellationToken.None);
        Assert.DoesNotContain("master0.example.com", hosts);

        var options = radar.Get<RadarOptions>(RadarOptions.SectionName);
        options.Upstreams[0].Host = "elsewhere.example.com";
        radar.Save(RadarOptions.SectionName, options);

        await service.PollDueAsync(CancellationToken.None);
        Assert.Contains("elsewhere.example.com", hosts);
    }

    private sealed class RecordingClient(List<string> hosts) : IUpstreamClient
    {
        public string Protocol => "fake";

        public Task<IReadOnlyList<UpstreamServer>> FetchAsync(UpstreamDefinition upstream, string game, CancellationToken cancellationToken)
        {
            hosts.Add(upstream.Host);
            return Task.FromResult<IReadOnlyList<UpstreamServer>>([new UpstreamServer(game, new IPEndPoint(IPAddress.Parse("203.0.113.9"), 7777))]);
        }
    }
}
