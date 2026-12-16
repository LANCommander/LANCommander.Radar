using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.Mta;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LANCommander.Radar.Tests;

/// <summary>
/// Replies in the layouts live MTA:SA 1.6 and 1.7 servers sent on 2026-12-16 (names made up), and
/// mtasa.com/api/'s JSON.
/// </summary>
internal static class MtaPackets
{
    /// <summary>An ASE string: a length byte counting itself, then UTF-8.</summary>
    private static byte[] S(string text) => [(byte)(Encoding.UTF8.GetByteCount(text) + 1), .. Encoding.UTF8.GetBytes(text)];

    /// <summary>A full reply as a default 1.7 server sends it: no rules, two players with every field flagged and only nick and ping set.</summary>
    public static byte[] DefaultServer() =>
    [
        .. "EYE1"u8, .. S("mta"), .. S("22003"), .. S("Default MTA Server"), .. S("MTA:SA"), .. S("None"), .. S("1.7"), .. S("1"), .. S("2"), .. S("20"),
        0x01,
        0x3F, .. S("Carl"), 0x01, 0x01, 0x01, .. S("19"), 0x01,
        0x3F, .. S("Sweet"), 0x01, 0x01, 0x01, .. S("12"), 0x01,
    ];

    /// <summary>A roleplay server's reply: rules from its resources (one named "version"), a player limit over 255, a name in UTF-8.</summary>
    public static byte[] RoleplayServer() =>
    [
        .. "EYE1"u8, .. S("mta"), .. S("22004"), .. S("【PT】 Cidade Real | RP"), .. S("RP v3.6"), .. S("RP:MAP"), .. S("1.7n"), .. S("0"), .. S("1"), .. S("2026"),
        .. S("version"), .. S("RP v3.6"), .. S("languages"), .. S("pt"), .. S("player_0"), .. S("impostor"),
        0x01,
        0x3F, .. S("Zé_Silva"), 0x01, 0x01, .. S("5"), .. S("46"), 0x01,
    ];

    public const string ApiJson = """
        [{"ip":"198.51.100.7","port":22003,"players":0,"maxplayers":100,"name":"Free Valley | Gang War","version":"1.7","password":1,"keep":1},
         {"ip":"198.51.100.8","port":22004,"players":72,"maxplayers":512,"name":"\tCidade Real","version":"1.6n","password":0,"keep":0},
         {"ip":"not an address","port":22003,"players":0,"maxplayers":1,"name":"x","version":"1.6","password":0,"keep":0},
         {"ip":"198.51.100.9","port":0,"players":0,"maxplayers":1,"name":"x","version":"1.6","password":0,"keep":0}]
        """;
}

public class MtaWireTests
{
    [Fact]
    public void Parses_a_full_reply()
    {
        var info = MtaProtocol.ParseFullReply(MtaPackets.DefaultServer());

        Assert.Equal("mta", info.GameName);
        Assert.Equal("22003", info.Port);
        Assert.Equal("Default MTA Server", info.Name);
        Assert.Equal("MTA:SA", info.GameType);
        Assert.Equal("None", info.Map);
        Assert.Equal("1.7", info.Version);
        Assert.True(info.Passworded);
        Assert.Equal(2, info.NumPlayers);
        Assert.Equal(20, info.MaxPlayers);
        Assert.Empty(info.Rules);
        Assert.Equal(["Carl", "Sweet"], info.Players.Select(p => p.Name));
        Assert.Equal("12", info.Players[1].Ping);
    }

    [Fact]
    public void Rules_join_the_properties_without_overriding_the_server_fields()
    {
        var properties = MtaProtocol.ToProperties(MtaProtocol.ParseFullReply(MtaPackets.RoleplayServer()));

        Assert.Equal("【PT】 Cidade Real | RP", properties["hostname"]);
        Assert.Equal("1.7n", properties["version"]);         // the server's, not the "version" rule
        Assert.Equal("2026", properties["maxplayers"]);
        Assert.Equal("pt", properties["languages"]);
        Assert.Equal("Zé_Silva", properties["player_0"]);   // not the "player_0" rule
        Assert.Equal("46", properties["ping_0"]);
        Assert.Equal("5", properties["score_0"]);
        Assert.Equal("0", properties["password"]);
        Assert.False(properties.ContainsKey("player_1"));
    }

    [Fact]
    public void Building_a_reply_gives_the_servers_layout()
    {
        var info = MtaProtocol.ParseFullReply(MtaPackets.DefaultServer());
        Assert.Equal(Convert.ToHexString(MtaPackets.DefaultServer()), Convert.ToHexString(MtaProtocol.BuildFullReply(info)));
    }

    [Fact]
    public void A_truncated_reply_keeps_what_came()
    {
        var full = MtaPackets.DefaultServer();
        var info = MtaProtocol.ParseFullReply(full.AsSpan(0, full.Length - 6));

        Assert.Equal("Default MTA Server", info.Name);
        Assert.Equal("Carl", Assert.Single(info.Players).Name);

        Assert.Throws<FormatException>(() => MtaProtocol.ParseFullReply("EYE3\x04mta"u8));
    }

    [Fact]
    public void Reads_the_game_port_from_a_pushed_light_reply()
    {
        byte[] light = [.. "EYE2"u8, 4, .. "mta"u8, 6, .. "22010"u8, 5, .. "Name"u8];

        Assert.Equal(22010, MtaProtocol.ParseLightReplyPort(light));
        Assert.Null(MtaProtocol.ParseLightReplyPort("EYE1"u8));
        Assert.Null(MtaProtocol.ParseLightReplyPort([.. "EYE2"u8, 4, .. "mta"u8, 2, (byte)'x']));
    }

    [Fact]
    public void The_list_has_the_layout_the_browser_reads()
    {
        var properties = new Dictionary<string, string>
        {
            ["hostname"] = "Grove",
            ["gametype"] = "DM",
            ["mapname"] = "LS",
            ["version"] = "1.6",
            ["numplayers"] = "1",
            ["maxplayers"] = "300",
            ["password"] = "1",
            ["player_0"] = "CJ",
            ["httpport"] = "22005",
        };

        var list = MtaProtocol.BuildList([(new IPEndPoint(IPAddress.Parse("198.51.100.7"), 22003), properties)], sequence: 9);

        // CRemoteMasterServer::ParseList: u16 count 0, then u16 version 2.
        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(list));
        Assert.Equal(2, BinaryPrimitives.ReadUInt16LittleEndian(list.AsSpan(2)));
        Assert.Equal(MtaProtocol.NodeListFlags, BinaryPrimitives.ReadUInt32LittleEndian(list.AsSpan(4)));
        Assert.Equal(9u, BinaryPrimitives.ReadUInt32LittleEndian(list.AsSpan(8)));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(list.AsSpan(12)));
        Assert.Equal(MtaProtocol.ListEndMarker, BinaryPrimitives.ReadUInt32LittleEndian(list.AsSpan(list.Length - 4)));

        // The entry: its length counts the length itself, the address is in network order and the port little-endian.
        var entry = list.AsSpan(16, list.Length - 20);
        Assert.Equal(entry.Length, BinaryPrimitives.ReadUInt16LittleEndian(entry));
        Assert.Equal("C6336407", Convert.ToHexString(entry.Slice(2, 4)));
        Assert.Equal(22003, BinaryPrimitives.ReadUInt16LittleEndian(entry[6..]));
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(entry[8..]));
        Assert.Equal(300, BinaryPrimitives.ReadUInt16LittleEndian(entry[10..]));
        Assert.Equal("036D7461", Convert.ToHexString(entry.Slice(12, 4))); // u8 length, "mta"

        // Last: the HTTP port and special flags (valid; a known HTTP port, so TCP sends are allowed).
        Assert.Equal(22005, BinaryPrimitives.ReadUInt16LittleEndian(entry[^3..]));
        Assert.Equal(MtaProtocol.SpecialFlagValid, entry[^1]);

        var parsed = Assert.Single(MtaProtocol.ParseList(list));
        Assert.Equal(new IPEndPoint(IPAddress.Parse("198.51.100.7"), 22003), parsed.EndPoint);

        foreach (var (key, value) in properties)
            Assert.Equal(value, parsed.Properties[key]);
    }

    [Fact]
    public void A_server_without_an_http_port_asks_the_browser_not_to_try_tcp()
    {
        var list = MtaProtocol.BuildList([(new IPEndPoint(IPAddress.Parse("198.51.100.7"), 22003), new Dictionary<string, string>())]);
        Assert.Equal(MtaProtocol.SpecialFlagValid | MtaProtocol.SpecialFlagDenyTcpSend, list[^5]);
    }

    [Fact]
    public void Long_names_are_cut_at_a_character()
    {
        var name = new string('é', 200); // 400 bytes of UTF-8
        var list = MtaProtocol.BuildList([(new IPEndPoint(IPAddress.Parse("198.51.100.7"), 22003), new Dictionary<string, string> { ["hostname"] = name })]);

        var parsed = Assert.Single(MtaProtocol.ParseList(list)).Properties["hostname"];
        Assert.Equal(new string('é', 127), parsed);
    }

    [Fact]
    public void Parses_the_plain_list_with_query_ports()
    {
        // u16 count, then IPv4 and the query port (game port + 123), as the browser's ParseListVer0 reads it.
        byte[] list = [2, 0, 198, 51, 100, 7, 0x6E, 0x56, 198, 51, 100, 8, 0x6F, 0x56];

        var servers = MtaProtocol.ParseList(list);

        Assert.Equal([new IPEndPoint(IPAddress.Parse("198.51.100.7"), 22003), new IPEndPoint(IPAddress.Parse("198.51.100.8"), 22004)], servers.Select(s => s.EndPoint));
        Assert.Throws<FormatException>(() => MtaProtocol.ParseList([0, 0, 3, 0]));
    }

    [Fact]
    public void Parses_the_json_list()
    {
        var servers = MtaUpstreamClient.Parse(Encoding.UTF8.GetBytes(MtaPackets.ApiJson), "mta");

        Assert.Equal(2, servers.Count);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("198.51.100.7"), 22003), servers[0].EndPoint);
        Assert.Equal("Free Valley | Gang War", servers[0].Properties!["hostname"]);
        Assert.Equal("1", servers[0].Properties!["password"]);
        Assert.Equal("512", servers[1].Properties!["maxplayers"]);
        Assert.Equal("1.6n", servers[1].Properties!["version"]);
        Assert.All(servers, s => Assert.Equal("mta", s.Game));
    }

    [Fact]
    public void The_upstream_client_reads_a_nodes_binary_list_too()
    {
        var list = MtaProtocol.BuildList([(new IPEndPoint(IPAddress.Parse("198.51.100.7"), 22003), new Dictionary<string, string> { ["hostname"] = "Grove" })]);

        var server = Assert.Single(MtaUpstreamClient.Parse(list, "mta"));
        Assert.Equal("Grove", server.Properties!["hostname"]);
    }
}

public class MtaMasterTests
{
    private readonly ManualTimeProvider _time = new();
    private readonly InMemoryServerRegistry _registry;
    private readonly RadarOptions _radar = new();

    public MtaMasterTests() => _registry = new InMemoryServerRegistry(_time);

    private static readonly Dictionary<string, string> Details = new()
    {
        ["hostname"] = "Grove Street",
        ["version"] = "1.6",
        ["numplayers"] = "0",
        ["maxplayers"] = "32",
    };

    private MtaMaster Master(StatusProbe probe) =>
        new(_registry,
            new HeartbeatVerifier(_registry, Opts.Catalog(), Opts.Monitor(_radar), _time, NullLogger<HeartbeatVerifier>.Instance),
            Opts.Monitor(new MtaOptions()), Opts.Monitor(_radar), _time, NullLogger<MtaMaster>.Instance)
        {
            Probe = probe,
        };

    private static Dictionary<string, string?> Query(params (string Key, string Value)[] pairs) =>
        pairs.ToDictionary(p => p.Key, p => (string?)p.Value);

    private static readonly IPAddress Public = IPAddress.Parse("203.0.113.5");

    [Fact]
    public async Task An_announcing_server_is_checked_listed_and_told_its_address()
    {
        IPEndPoint? probed = null;
        var master = Master((server, _) =>
        {
            probed = server;
            return Task.FromResult<Dictionary<string, string>?>(new(Details));
        });

        var reply = await master.AnnounceAsync(Public, Query(("g", "22003"), ("a", "22126"), ("h", "22005"), ("v", "1.6.0-9.22953.0"), ("x", "0_32_0_1_1"), ("ip", "")), null, CancellationToken.None);

        Assert.Equal(200, reply.Status);
        Assert.Equal("ok_message=Listed&remote_addr=203.0.113.5", reply.Body);
        Assert.Equal(new IPEndPoint(Public, 22003), probed);

        var record = Assert.Single(_registry.Query(MtaProtocol.Protocol, MtaProtocol.Game));
        Assert.Equal(ServerSource.Local, record.Source);
        Assert.Equal("22005", record.Properties["httpport"]);

        var listed = Assert.Single(MtaProtocol.ParseList(master.List()));
        Assert.Equal("Grove Street", listed.Properties["hostname"]);
        Assert.Equal("22005", listed.Properties["httpport"]);
    }

    [Fact]
    public async Task A_server_naming_a_private_address_is_listed_where_it_announced_from()
    {
        var probed = new List<IPEndPoint>();
        var master = Master((server, _) =>
        {
            probed.Add(server);
            return Task.FromResult<Dictionary<string, string>?>(new(Details));
        });

        await master.AnnounceAsync(Public, Query(("g", "22003"), ("ip", "192.168.1.20")), null, CancellationToken.None);
        await master.AnnounceAsync(Public, Query(("g", "22004"), ("ip", "198.51.100.9")), null, CancellationToken.None);
        await master.AnnounceAsync(IPAddress.Parse("10.0.0.2"), Query(("g", "22005"), ("ip", "10.0.0.3")), null, CancellationToken.None);

        Assert.Equal(
            [new IPEndPoint(Public, 22003), new IPEndPoint(IPAddress.Parse("198.51.100.9"), 22004), new IPEndPoint(IPAddress.Parse("10.0.0.3"), 22005)],
            probed);
    }

    [Fact]
    public async Task A_pushed_light_reply_counts_as_an_announce()
    {
        var master = Master((_, _) => Task.FromResult<Dictionary<string, string>?>(new(Details)));
        byte[] light = [.. "EYE2"u8, 4, .. "mta"u8, 6, .. "22010"u8];

        var reply = await master.AnnounceAsync(Public, Query(), light, CancellationToken.None);

        Assert.Equal(200, reply.Status);
        Assert.Equal(new IPEndPoint(Public, 22010), Assert.Single(_registry.Query(MtaProtocol.Protocol)).EndPoint);
    }

    [Fact]
    public async Task Bad_announces_are_refused()
    {
        var master = Master((_, _) => Task.FromResult<Dictionary<string, string>?>(new(Details)));

        Assert.Equal(400, (await master.AnnounceAsync(Public, Query(), null, CancellationToken.None)).Status);
        Assert.Equal(400, (await master.AnnounceAsync(Public, Query(("g", "65500")), null, CancellationToken.None)).Status);
        Assert.Equal(400, (await master.AnnounceAsync(IPAddress.IPv6Loopback, Query(("g", "22003")), null, CancellationToken.None)).Status);
        Assert.Empty(master.AnnouncedServers);
    }

    [Fact]
    public async Task A_server_that_answers_later_is_listed_by_the_poll()
    {
        var answers = false;
        var master = Master((_, _) => Task.FromResult(answers ? new Dictionary<string, string>(Details) : null));

        var reply = await master.AnnounceAsync(Public, Query(("g", "22003")), null, CancellationToken.None);

        Assert.Equal(503, reply.Status);
        Assert.StartsWith("ok_message=No answer on udp/22126", reply.Body);
        Assert.Empty(_registry.Query(MtaProtocol.Protocol));

        answers = true;
        _time.Advance(TimeSpan.FromMinutes(5));
        await master.PollDueAsync(CancellationToken.None);

        Assert.Single(_registry.Query(MtaProtocol.Protocol));
    }

    [Fact]
    public async Task A_server_that_never_answers_is_forgotten()
    {
        var master = Master((_, _) => Task.FromResult<Dictionary<string, string>?>(null));
        await master.AnnounceAsync(Public, Query(("g", "22003")), null, CancellationToken.None);

        for (var i = 0; i < 3; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(5));
            await master.PollDueAsync(CancellationToken.None);
        }

        Assert.Empty(master.AnnouncedServers);
    }

    [Fact]
    public async Task Polling_keeps_a_server_listed_past_its_ttl_until_it_stops_answering()
    {
        var answers = true;
        var master = Master((_, _) => Task.FromResult(answers ? new Dictionary<string, string>(Details) : null));
        await master.AnnounceAsync(Public, Query(("g", "22003")), null, CancellationToken.None);

        // Three TTLs (10 minutes each), polled every 5 minutes as the service does.
        for (var i = 0; i < 6; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(5));
            await master.PollDueAsync(CancellationToken.None);
        }

        Assert.Single(_registry.Query(MtaProtocol.Protocol));

        answers = false;

        for (var i = 0; i < 13; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(5));
            await master.PollDueAsync(CancellationToken.None);
        }

        Assert.Empty(master.AnnouncedServers);
        Assert.Empty(_registry.Query(MtaProtocol.Protocol));
    }
}

/// <summary>The master over HTTP, with a server answering ASE queries on loopback.</summary>
public class MtaEndpointTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private HttpClient _http = null!;
    private FakeMtaServer _server = null!;

    public async Task InitializeAsync()
    {
        _server = new FakeMtaServer(MtaPackets.DefaultServer());

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IServerRegistry>(new InMemoryServerRegistry(TimeProvider.System));
        builder.Services.AddSingleton(Opts.Catalog());
        builder.Services.AddSingleton(Opts.Monitor(new RadarOptions()));
        builder.Services.AddSingleton(Opts.Monitor(new MtaOptions()));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<HeartbeatVerifier>();
        builder.Services.AddSingleton<MtaMaster>();

        _app = builder.Build();
        _app.MapMtaEndpoints();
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
    public async Task A_server_announces_and_shows_in_the_browsers_list()
    {
        var gamePort = _server.QueryPort - MtaProtocol.QueryPortOffset;

        using var announce = await _http.GetAsync($"/ase/add.php?g={gamePort}&a={_server.QueryPort}&h=22005&v=1.7.0-9.00000.0&x=0_20_1_1_1&ip=");
        Assert.Equal(HttpStatusCode.OK, announce.StatusCode);
        Assert.Equal("ok_message=Listed&remote_addr=127.0.0.1", await announce.Content.ReadAsStringAsync());
        Assert.Equal((byte)'s', _server.Received);
        Assert.True(announce.Headers.CacheControl?.NoStore);

        // The path the browser has built in, with its trailing slash.
        var list = await _http.GetByteArrayAsync("/ase/mta/");
        var server = Assert.Single(MtaProtocol.ParseList(list));

        Assert.Equal(new IPEndPoint(IPAddress.Loopback, gamePort), server.EndPoint);
        Assert.Equal("Default MTA Server", server.Properties["hostname"]);
        Assert.Equal("1.7", server.Properties["version"]);
        Assert.Equal("Sweet", server.Properties["player_1"]);
        Assert.Equal("22005", server.Properties["httpport"]);
    }

    [Fact]
    public async Task An_unreachable_server_gets_an_error_status()
    {
        using var announce = await _http.GetAsync("/ase/add.php?g=1&h=0");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, announce.StatusCode);
        Assert.Empty(MtaProtocol.ParseList(await _http.GetByteArrayAsync("/ase/mta")));
    }
}

/// <summary>An MTA server's ASE port: answers <c>s</c> with a canned full reply.</summary>
internal sealed class FakeMtaServer : IDisposable
{
    private readonly UdpClient _socket = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly CancellationTokenSource _stop = new();
    private readonly byte[] _reply;

    public FakeMtaServer(byte[] reply)
    {
        _reply = reply;
        _ = ServeAsync();
    }

    public int QueryPort => ((IPEndPoint)_socket.Client.LocalEndPoint!).Port;

    public byte? Received { get; private set; }

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            UdpReceiveResult request;

            try
            {
                request = await _socket.ReceiveAsync(_stop.Token);
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
                return;
            }
            catch (SocketException)
            {
                continue;
            }

            Received = request.Buffer.FirstOrDefault();

            if (Received == MtaProtocol.FullQuery)
                await _socket.SendAsync(_reply, request.RemoteEndPoint);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _socket.Dispose();
    }
}
