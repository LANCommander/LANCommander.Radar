using System.Net;
using System.Net.Sockets;
using System.Text;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.Warband;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LANCommander.Radar.Tests;

/// <summary>Replies in the layouts live Warband 1.174 servers and warbandmain.taleworlds.com sent on 2026-12-16 (names made up).</summary>
internal static class WarbandPackets
{
    /// <summary>A Napoleonic Wars server with WSE, as it answers <c>GET /</c> (body only).</summary>
    public const string NapoleonicStats = """
        <ServerStats>
            <Name>Example_Line_Battle</Name>
            <ModuleName>Napoleonic Wars</ModuleName>
            <MultiplayerVersionNo>1157</MultiplayerVersionNo>
            <ModuleVersionNo>1210</ModuleVersionNo>
            <MapID>244</MapID>
            <MapName>test map 167 WMS batch4</MapName>
            <MapTypeID>10</MapTypeID>
            <MapTypeName>Commander Battle</MapTypeName>
            <NumberOfActivePlayers>12</NumberOfActivePlayers>
            <MaxNumberOfPlayers>30</MaxNumberOfPlayers>
            <HasPassword>No</HasPassword>
            <IsDedicated>Yes</IsDedicated>
            <HasSteamAntiCheat>No</HasSteamAntiCheat>
            <WSE>5.1153.0</WSE>
            <ModuleSetting0>11</ModuleSetting0>
            <ModuleSetting1>10</ModuleSetting1>
        </ServerStats>

        """;

    /// <summary>A Native server without WSE, with a password and a name the server didn't escape.</summary>
    public const string NativeStats = """
        <ServerStats>
            <Name>Knights_&_<Squires></Name>
            <ModuleName>Native</ModuleName>
            <MultiplayerVersionNo>1153</MultiplayerVersionNo>
            <ModuleVersionNo>1173</ModuleVersionNo>
            <MapID>1</MapID>
            <MapName>Ruins</MapName>
            <MapTypeID>3</MapTypeID>
            <MapTypeName>Deathmatch</MapTypeName>
            <NumberOfActivePlayers>0</NumberOfActivePlayers>
            <MaxNumberOfPlayers>32</MaxNumberOfPlayers>
            <HasPassword>Yes</HasPassword>
            <IsDedicated>Yes</IsDedicated>
            <HasSteamAntiCheat>No</HasSteamAntiCheat>
        </ServerStats>
        """;

    /// <summary>The official list: default-port servers have no port, and the master lists some junk.</summary>
    public const string OfficialList = "198.51.100.7:7241|198.51.100.8|203.0.113.9:23892|198.51.100.8|203.0.113.10:0|not.an.address|10|240.182.7.1";
}

public class WarbandWireTests
{
    [Fact]
    public void Parses_server_stats()
    {
        var stats = WarbandProtocol.ParseServerStats(WarbandPackets.NapoleonicStats);

        Assert.Equal("Example_Line_Battle", stats.Name);
        Assert.Equal("Napoleonic Wars", stats.Module);
        Assert.Equal("1157", stats.MultiplayerVersion);
        Assert.Equal("1210", stats.ModuleVersion);
        Assert.Equal("test map 167 WMS batch4", stats.Map);
        Assert.Equal("Commander Battle", stats.MapType);
        Assert.Equal(12, stats.NumPlayers);
        Assert.Equal(30, stats.MaxPlayers);
        Assert.False(stats.Passworded);
        Assert.True(stats.Dedicated);
        Assert.Equal("5.1153.0", stats.Wse);
    }

    [Fact]
    public void Reads_names_the_server_left_unescaped()
    {
        var properties = WarbandProtocol.ToProperties(WarbandProtocol.ParseServerStats(WarbandPackets.NativeStats));

        Assert.Equal("Knights_&_<Squires>", properties["hostname"]);
        Assert.Equal("Native", properties["module"]);
        Assert.Equal("Deathmatch", properties["gametype"]);
        Assert.Equal("Ruins", properties["mapname"]);
        Assert.Equal("1", properties["password"]);
        Assert.Equal("32", properties["maxplayers"]);
        Assert.False(properties.ContainsKey("wse"));
    }

    [Fact]
    public void Rejects_what_isnt_server_stats() =>
        Assert.Throws<FormatException>(() => WarbandProtocol.ParseServerStats("<html>Not found</html>"));

    [Fact]
    public void Lists_leave_out_the_default_port()
    {
        var list = WarbandProtocol.BuildList([new IPEndPoint(IPAddress.Parse("198.51.100.7"), 7241), new IPEndPoint(IPAddress.Parse("198.51.100.8"), 7240)]);

        Assert.Equal("198.51.100.7:7241|198.51.100.8", list);
    }

    [Fact]
    public void Parses_the_official_list_and_skips_junk()
    {
        var servers = WarbandUpstreamClient.Parse(WarbandPackets.OfficialList, "warband");

        Assert.Equal(
            ["198.51.100.7:7241", "198.51.100.8:7240", "203.0.113.9:23892", "240.182.7.1:7240"],
            servers.Select(s => s.EndPoint.ToString()));
        Assert.All(servers, s => Assert.Equal("warband", s.Game));
    }

    [Fact]
    public void An_error_from_the_master_is_a_failed_poll() =>
        Assert.Throws<InvalidOperationException>(() => WarbandUpstreamClient.Parse("ERROR", "warband"));

    [Theory]
    [InlineData(null, 7240)]
    [InlineData("", 7240)]
    [InlineData("7250", 7250)]
    [InlineData("0", null)]
    [InlineData("70000", null)]
    [InlineData("-1", null)]
    public void A_missing_port_is_7240(string? value, int? port) => Assert.Equal(port, WarbandProtocol.Port(value));

    [Fact]
    public void Keys_are_split_on_bars() => Assert.Equal(["123", "456"], WarbandProtocol.Keys("123|456|"));
}

public class WarbandMasterTests
{
    private readonly ManualTimeProvider _time = new();
    private readonly InMemoryServerRegistry _registry;
    private readonly RadarOptions _radar = new();

    public WarbandMasterTests() => _registry = new InMemoryServerRegistry(_time);

    private WarbandMaster Master(StatusProbe probe) =>
        new(_registry,
            new HeartbeatVerifier(_registry, Opts.Catalog(), Opts.Monitor(_radar), _time, NullLogger<HeartbeatVerifier>.Instance),
            Opts.Monitor(new WarbandOptions()), _time, NullLogger<WarbandMaster>.Instance)
        {
            Probe = probe,
        };

    private static StatusProbe Answers(Action<IPEndPoint>? probed = null) => (server, _) =>
    {
        probed?.Invoke(server);
        return Task.FromResult<Dictionary<string, string>?>(WarbandProtocol.ToProperties(WarbandProtocol.ParseServerStats(WarbandPackets.NapoleonicStats)));
    };

    private static readonly StatusProbe Silent = (_, _) => Task.FromResult<Dictionary<string, string>?>(null);

    private static Dictionary<string, string?> Query(params (string Key, string Value)[] pairs) =>
        pairs.ToDictionary(p => p.Key, p => (string?)p.Value, StringComparer.OrdinalIgnoreCase);

    private static readonly IPAddress Public = IPAddress.Parse("203.0.113.5");

    /// <summary>A ping and its confirm, as the server sends them.</summary>
    private static async Task<string> PingAndConfirmAsync(WarbandMaster master, IPAddress from, string? port = null, string hidden = "false", string? gameType = null)
    {
        var ping = new List<(string, string)> { ("type", "ping"), ("keys", "") };
        var confirm = new List<(string, string)> { ("type", "confirmping") };

        if (gameType is not null)
        {
            ping.Add(("gametype", gameType));
            confirm.Add(("gametype", gameType));
        }

        if (port is not null)
        {
            ping.Add(("port", port));
            confirm.Add(("port", port));
        }

        ping.Add(("hidden", hidden));

        var rand = await master.HandleAsync(from, Query([.. ping]), CancellationToken.None);
        Assert.True(int.TryParse(rand, out var number) && number > 0, $"Ping reply '{rand}' isn't a positive number");

        confirm.Add(("rand", rand));
        confirm.Add(("hidden", hidden));
        return await master.HandleAsync(from, Query([.. confirm]), CancellationToken.None);
    }

    [Fact]
    public async Task A_confirmed_ping_is_checked_and_listed()
    {
        IPEndPoint? probed = null;
        var master = Master(Answers(s => probed = s));

        Assert.Equal("1", await PingAndConfirmAsync(master, Public, port: "7250", gameType: "nw"));

        Assert.Equal(new IPEndPoint(Public, 7250), probed);
        var record = Assert.Single(_registry.Query(WarbandProtocol.Protocol, WarbandProtocol.Game));
        Assert.Equal("Example_Line_Battle", record.Properties["hostname"]);
        Assert.Equal("nw", record.Properties["mastergametype"]);
        Assert.Equal("203.0.113.5:7250", master.List());
    }

    [Fact]
    public async Task A_ping_without_a_port_is_for_7240()
    {
        IPEndPoint? probed = null;
        var master = Master(Answers(s => probed = s));

        await PingAndConfirmAsync(master, Public);

        Assert.Equal(new IPEndPoint(Public, 7240), probed);
        Assert.Equal("203.0.113.5", master.List());
    }

    [Fact]
    public async Task A_ping_never_names_players_to_kick()
    {
        var master = Master(Answers());

        var reply = await master.HandleAsync(Public, Query(("type", "ping"), ("keys", "1234567|7654321|"), ("hidden", "false")), CancellationToken.None);

        Assert.DoesNotContain('|', reply);
    }

    [Fact]
    public async Task A_confirm_needs_the_number_from_its_own_ping()
    {
        var master = Master(Answers());
        var rand = await master.HandleAsync(Public, Query(("type", "ping"), ("keys", "")), CancellationToken.None);

        // Wrong number, or the right number from another address or port.
        Assert.Equal("ERROR", await master.HandleAsync(Public, Query(("type", "confirmping"), ("rand", rand + "1")), CancellationToken.None));
        Assert.Equal("ERROR", await master.HandleAsync(IPAddress.Parse("203.0.113.6"), Query(("type", "confirmping"), ("rand", rand)), CancellationToken.None));
        Assert.Equal("ERROR", await master.HandleAsync(Public, Query(("type", "confirmping"), ("port", "7250"), ("rand", rand)), CancellationToken.None));
        Assert.Empty(_registry.Query(WarbandProtocol.Protocol, WarbandProtocol.Game));

        // A number is used once, and not after it's expired.
        Assert.Equal("1", await master.HandleAsync(Public, Query(("type", "confirmping"), ("rand", rand)), CancellationToken.None));
        Assert.Equal("ERROR", await master.HandleAsync(Public, Query(("type", "confirmping"), ("rand", rand)), CancellationToken.None));

        rand = await master.HandleAsync(Public, Query(("type", "ping"), ("keys", "")), CancellationToken.None);
        _time.Advance(WarbandMaster.PendingLifetime + TimeSpan.FromSeconds(1));
        Assert.Equal("ERROR", await master.HandleAsync(Public, Query(("type", "confirmping"), ("rand", rand)), CancellationToken.None));
    }

    [Fact]
    public async Task A_server_that_doesnt_answer_still_gets_a_successful_confirm()
    {
        // An ERROR would have it ping again on every tick of its master thread.
        var master = Master(Silent);

        Assert.Equal("1", await PingAndConfirmAsync(master, Public));
        Assert.Empty(_registry.Query(WarbandProtocol.Protocol, WarbandProtocol.Game));
        Assert.Equal("", master.List());
    }

    [Fact]
    public async Task Hidden_servers_and_removed_servers_arent_listed()
    {
        var master = Master(Answers());

        await PingAndConfirmAsync(master, Public);
        Assert.Single(_registry.Query(WarbandProtocol.Protocol, WarbandProtocol.Game));

        // set_hidden 1: it keeps pinging, but leaves the list.
        _time.Advance(TimeSpan.FromMinutes(5));
        await PingAndConfirmAsync(master, Public, hidden: "true");
        Assert.Empty(_registry.Query(WarbandProtocol.Protocol, WarbandProtocol.Game));

        _time.Advance(TimeSpan.FromMinutes(5));
        await PingAndConfirmAsync(master, Public, port: "7250");
        Assert.Single(_registry.Query(WarbandProtocol.Protocol, WarbandProtocol.Game));

        // Another server on the same address removing itself doesn't touch this one.
        Assert.Equal("1", await master.HandleAsync(Public, Query(("type", "remove")), CancellationToken.None));
        Assert.Single(_registry.Query(WarbandProtocol.Protocol, WarbandProtocol.Game));

        Assert.Equal("1", await master.HandleAsync(Public, Query(("type", "remove"), ("port", "7250")), CancellationToken.None));
        Assert.Empty(_registry.Query(WarbandProtocol.Protocol, WarbandProtocol.Game));
    }

    [Fact]
    public async Task Bans_are_acknowledged()
    {
        // An ERROR would have the server retry the ban.
        var master = Master(Answers());

        Assert.Equal("1", await master.HandleAsync(Public, Query(("type", "addban"), ("key", "1234567"), ("temp", "0")), CancellationToken.None));
    }

    [Fact]
    public async Task Bad_requests_get_an_error()
    {
        var master = Master(Answers());

        Assert.Equal("ERROR", await master.HandleAsync(Public, Query(("type", "chkserial")), CancellationToken.None));
        Assert.Equal("ERROR", await master.HandleAsync(Public, Query(), CancellationToken.None));
        Assert.Equal("ERROR", await master.HandleAsync(Public, Query(("type", "ping"), ("port", "0")), CancellationToken.None));
        Assert.Equal("ERROR", await master.HandleAsync(IPAddress.IPv6Loopback, Query(("type", "ping")), CancellationToken.None));
        Assert.Equal("ERROR", await master.HandleAsync(null, Query(("type", "ping")), CancellationToken.None));
    }

    [Fact]
    public async Task The_list_has_upstream_servers_too_and_ignores_the_game_type()
    {
        var master = Master(Answers());
        var upstream = new IPEndPoint(IPAddress.Parse("198.51.100.7"), 7241);
        _registry.Upsert(GameServerRecord.Create(WarbandProtocol.Protocol, WarbandProtocol.Game, upstream, ServerSource.Upstream, "taleworlds", _time.GetUtcNow(), _radar.ServerTtl, null));

        await PingAndConfirmAsync(master, Public);

        // Local servers first.
        Assert.Equal("203.0.113.5|198.51.100.7:7241", await master.HandleAsync(null, Query(("type", "list"), ("gametype", "nw")), CancellationToken.None));
    }
}

public class WarbandEndpointTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private HttpClient _http = null!;
    private FakeWarbandServer _server = null!;
    private readonly WarbandOptions _options = new();

    public async Task InitializeAsync()
    {
        _server = new FakeWarbandServer(WarbandPackets.NapoleonicStats);

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IServerRegistry>(new InMemoryServerRegistry(TimeProvider.System));
        builder.Services.AddSingleton(Opts.Catalog());
        builder.Services.AddSingleton(Opts.Monitor(new RadarOptions()));
        builder.Services.AddSingleton(Opts.Monitor(_options));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<HeartbeatVerifier>();
        builder.Services.AddSingleton<WarbandMaster>();

        _app = builder.Build();
        _app.MapWarbandEndpoints();
        await _app.StartAsync();

        var address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        _http = new HttpClient { BaseAddress = new Uri(address) };
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _app.DisposeAsync();
        _server.Dispose();
    }

    [Fact]
    public async Task A_server_pings_confirms_and_shows_in_the_browsers_list()
    {
        var port = _server.Port;

        // The URLs the 1.174 dedicated server builds, for a Napoleonic Wars server off the default port.
        using var ping = await _http.GetAsync($"/handlerservers.ashx?type=ping&gametype=nw&keys=&port={port}&hidden=false");
        Assert.Equal(HttpStatusCode.OK, ping.StatusCode);
        Assert.True(ping.Headers.CacheControl?.NoStore);
        var rand = await ping.Content.ReadAsStringAsync();

        var confirm = await _http.GetStringAsync($"/handlerservers.ashx?type=confirmping&port={port}&gametype=nw&rand={rand}&hidden=false");
        Assert.Equal("1", confirm);
        Assert.Equal(1, _server.Requests);

        Assert.Equal($"127.0.0.1:{port}", await _http.GetStringAsync("/handlerservers.ashx?type=list&gametype=wb"));

        var record = Assert.Single(_app.Services.GetRequiredService<IServerRegistry>().Query(WarbandProtocol.Protocol, WarbandProtocol.Game));
        Assert.Equal("Example_Line_Battle", record.Properties["hostname"]);
        Assert.Equal("Napoleonic Wars", record.Properties["module"]);
        Assert.Equal("5.1153.0", record.Properties["wse"]);
    }

    [Fact]
    public async Task The_query_reads_a_live_servers_reply()
    {
        var stats = await WarbandQuery.GetStatsAsync(new IPEndPoint(IPAddress.Loopback, _server.Port), TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.NotNull(stats);
        Assert.Equal("Commander Battle", stats.MapType);
    }

    [Fact]
    public async Task A_turned_off_master_is_not_found()
    {
        _options.Enabled = false;

        using var reply = await _http.GetAsync("/handlerservers.ashx?type=list&gametype=wb");

        Assert.Equal(HttpStatusCode.NotFound, reply.StatusCode);
    }
}

/// <summary>A Warband server's HTTP side: answers any request with a canned ServerStats, with the headers a live 1.174 server sends.</summary>
internal sealed class FakeWarbandServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly byte[] _reply;
    private int _requests;

    public FakeWarbandServer(string stats)
    {
        var body = Encoding.UTF8.GetBytes(stats);
        _reply = [.. Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nVersion: HTTP/1.1\r\nContent-Type: text/xml; charset=utf-8\r\nContent-Length: {body.Length}\r\n\r\n"), .. body];
        _listener.Start();
        _ = ServeAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public int Requests => _requests;

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                // Keeps the connection open after replying, as the reply's Content-Length allows.
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                var buffer = new byte[4096];
                var read = await client.GetStream().ReadAsync(buffer, _stop.Token);

                if (read > 0 && Encoding.ASCII.GetString(buffer, 0, read).StartsWith("GET / ", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref _requests);
                    await client.GetStream().WriteAsync(_reply, _stop.Token);
                }
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
                return;
            }
            catch (SocketException)
            {
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }
}
