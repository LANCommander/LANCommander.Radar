using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.OpenRCT2;
using LANCommander.Radar.Protocols.Tes3mp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LANCommander.Radar.Tests;

public class Tes3mpWireTests
{
    [Fact]
    public void Rebuilding_a_captured_list_gives_the_same_bytes()
    {
        var captured = Convert.FromBase64String(Tes3mpPackets.OneServerBase64);
        var servers = Tes3mpProtocol.ParseList(captured);

        var rebuilt = Tes3mpProtocol.BuildList(servers.Select(s => (s.EndPoint, (IReadOnlyDictionary<string, string>)s.Properties)).ToList());

        Assert.Equal(Convert.ToHexString(captured), Convert.ToHexString(rebuilt));
    }

    [Fact]
    public void Compressed_strings_are_padded_to_a_byte_like_RakNet()
    {
        // master.tes3mp.com sends this commit hash as 120 bits: 118 of code and 2 of padding.
        var w = new RakNetBitWriter();
        w.WriteCompressedString("68954091c5");

        var r = new RakNetBitReader(w.ToArray());
        Assert.Equal(120u, r.ReadCompressedUInt32());
        Assert.Equal("68954091c5", new RakNetBitReader(w.ToArray()).ReadCompressedString());
    }

    [Fact]
    public void Plugin_names_with_commas_survive()
    {
        var properties = new Dictionary<string, string>
        {
            ["hostname"] = "Vvardenfell",
            ["plugins"] = "Morrowind.esm | A good place to stay, Ver 1,8.esp",
            ["pluginhashes"] = "7B6AF5B9 | 00000001",
        };

        var message = Tes3mpProtocol.BuildList([(new IPEndPoint(IPAddress.Parse("198.51.100.1"), 25565), properties)]);
        var parsed = Assert.Single(Tes3mpProtocol.ParseList(message)).Properties;

        Assert.Equal(properties["plugins"], parsed["plugins"]);
        Assert.Equal(properties["pluginhashes"], parsed["pluginhashes"]);
    }

    [Fact]
    public void Rules_keep_their_types()
    {
        var properties = new Dictionary<string, string>
        {
            ["hostname"] = "42",          // a name that looks like a number is still a string
            ["numplayers"] = "3",
            ["deathPenaltyJailDays"] = "5",
            ["CommitHash"] = "68954091c5",
            ["player_0"] = "Nerevar",
        };

        var message = Tes3mpProtocol.BuildUpdate(new IPEndPoint(IPAddress.Parse("198.51.100.1"), 25565), properties);
        var reader = new RakNetBitReader(message);
        Assert.Equal(Tes3mpProtocol.MasterUpdate, reader.ReadByte());
        Assert.Equal("198.51.100.1", reader.ReadString());
        Assert.Equal(25565, reader.ReadUInt16());
        var parsed = Tes3mpProtocol.ReadServer(reader);

        Assert.Equal("42", parsed["hostname"]);
        Assert.Equal("3", parsed["numplayers"]);
        Assert.Equal("5", parsed["deathPenaltyJailDays"]);
        Assert.Equal("68954091c5", parsed["CommitHash"]);
        Assert.Equal("Nerevar", parsed["player_0"]);
        Assert.Equal("0", parsed["password"]); // the fixed rules are always sent
    }
}

/// <summary>The TES3MP master, spoken to by <see cref="RakNetClient"/> (checked against master.tes3mp.com) as a server and as a browser.</summary>
public class Tes3mpMasterTests : IAsyncLifetime
{
    private readonly InMemoryServerRegistry _registry = new(TimeProvider.System);
    private Tes3mpMasterServer _master = null!;
    private IPEndPoint _endPoint = null!;

    private static readonly Dictionary<string, string> Server = new()
    {
        ["hostname"] = "Balmora Nights",
        ["version"] = "0.8.1",
        ["gamemode"] = "Default",
        ["numplayers"] = "1",
        ["maxplayers"] = "16",
        ["password"] = "0",
        ["player_0"] = "Nerevar",
        ["plugins"] = "Morrowind.esm",
        ["pluginhashes"] = "7B6AF5B9",
    };

    public async Task InitializeAsync()
    {
        _master = new Tes3mpMasterServer(_registry, Opts.Catalog(),
            Microsoft.Extensions.Options.Options.Create(new Tes3mpOptions { Port = 0 }), TimeProvider.System, NullLogger<Tes3mpMasterServer>.Instance);
        await _master.StartAsync(CancellationToken.None);
        _endPoint = new IPEndPoint(IPAddress.Loopback, _master.LocalEndPoint!.Port);
    }

    public async Task DisposeAsync() => await _master.StopAsync(CancellationToken.None);

    private static CancellationToken Timeout => new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token;

    private Task<byte[]> RequestAsync(byte[] message, byte reply, bool disconnect = true) =>
        new RakNetClient().RequestAsync(_endPoint, Tes3mpProtocol.MasterPassword, message, reply, Timeout, disconnect);

    private GameServerRecord[] Listed() => _registry.Query(Tes3mpProtocol.Protocol, Tes3mpProtocol.Game).ToArray();

    [Fact]
    public async Task An_announcing_server_is_listed_and_handed_to_browsers()
    {
        var reply = await RequestAsync(Tes3mpProtocol.BuildAnnounce(Tes3mpProtocol.FunctionAnnounce, Server), Tes3mpProtocol.MasterAnnounce, disconnect: false);

        Assert.Equal(Tes3mpProtocol.FunctionKeep, Tes3mpProtocol.ParseAnnounce(reply).Function);

        var record = Assert.Single(Listed());
        Assert.Equal(ServerSource.Local, record.Source);
        Assert.Equal("Balmora Nights", record.Properties["hostname"]);

        var list = Tes3mpProtocol.ParseList(await RequestAsync([Tes3mpProtocol.MasterQuery], Tes3mpProtocol.MasterQuery));
        var listed = Assert.Single(list);
        Assert.Equal(record.EndPoint, listed.EndPoint);
        Assert.Equal("Nerevar", listed.Properties["player_0"]);
        Assert.Equal("Morrowind.esm", listed.Properties["plugins"]);

        var update = await RequestAsync([Tes3mpProtocol.MasterUpdate, .. RakNetClient.Address(record.EndPoint)], Tes3mpProtocol.MasterUpdate);
        var reader = new RakNetBitReader(update);
        reader.ReadByte();
        Assert.Equal(record.EndPoint.Address.ToString(), reader.ReadString());
        Assert.Equal(record.EndPoint.Port, reader.ReadUInt16());
        Assert.Equal("16", Tes3mpProtocol.ReadServer(reader)["maxplayers"]);
    }

    [Fact]
    public async Task Upstream_listings_are_handed_out_too()
    {
        var upstream = new IPEndPoint(IPAddress.Parse("198.51.100.7"), 25565);
        _registry.Upsert(GameServerRecord.Create(Tes3mpProtocol.Protocol, Tes3mpProtocol.Game, upstream, ServerSource.Upstream, "tes3mp",
            DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), Server));

        var list = Tes3mpProtocol.ParseList(await RequestAsync([Tes3mpProtocol.MasterQuery], Tes3mpProtocol.MasterQuery));

        Assert.Equal(upstream, Assert.Single(list).EndPoint);
    }

    [Fact]
    public async Task A_big_list_arrives_whole()
    {
        // ~200 KB: well past one datagram and the send window.
        for (var i = 0; i < 250; i++)
        {
            var properties = new Dictionary<string, string>(Server) { ["hostname"] = $"Server {i}", ["plugins"] = string.Join(" | ", Enumerable.Range(0, 60).Select(n => $"Plugin number {n}.esp")) };
            _registry.Upsert(GameServerRecord.Create(Tes3mpProtocol.Protocol, Tes3mpProtocol.Game, new IPEndPoint(IPAddress.Parse("198.51.100.1"), 20000 + i),
                ServerSource.Upstream, "tes3mp", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), properties));
        }

        var list = Tes3mpProtocol.ParseList(await RequestAsync([Tes3mpProtocol.MasterQuery], Tes3mpProtocol.MasterQuery));

        Assert.Equal(250, list.Count);
        Assert.Equal(60, list[0].Properties["plugins"].Split(" | ").Length);
    }

    [Fact]
    public async Task A_keep_alive_from_an_unknown_server_is_answered_delete()
    {
        var reply = await RequestAsync(Tes3mpProtocol.BuildAnnounce(Tes3mpProtocol.FunctionKeep), Tes3mpProtocol.MasterAnnounce);

        Assert.Equal(Tes3mpProtocol.FunctionDelete, Tes3mpProtocol.ParseAnnounce(reply).Function);
        Assert.Empty(Listed());
    }

    [Fact]
    public async Task A_server_that_disconnects_is_removed()
    {
        await RequestAsync(Tes3mpProtocol.BuildAnnounce(Tes3mpProtocol.FunctionAnnounce, Server), Tes3mpProtocol.MasterAnnounce);

        for (var i = 0; i < 50 && Listed().Length > 0; i++)
            await Task.Delay(50);

        Assert.Empty(Listed());
    }

    [Fact]
    public async Task A_wrong_password_is_refused()
    {
        var error = await Assert.ThrowsAsync<IOException>(() =>
            new RakNetClient().RequestAsync(_endPoint, "wrong"u8.ToArray(), new byte[] { Tes3mpProtocol.MasterQuery }, Tes3mpProtocol.MasterQuery, Timeout));

        Assert.Contains("password", error.Message);
    }

    [Fact]
    public async Task An_announce_without_the_echo_from_the_handshake_is_ignored()
    {
        // What a forged source address can do: the whole connection sent blind, without ever
        // seeing the master's replies, so without ID_NEW_INCOMING_CONNECTION's echo.
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));

        byte[] request2 = [RakNetClient.OpenConnectionRequest2, .. RakNetClient.OfflineMagic, .. RakNetClient.Address(_endPoint), 0x05, 0x78, .. new byte[8]];
        await udp.SendAsync(request2, _endPoint);
        await Task.Delay(100);

        byte[] connect = [RakNetClient.ConnectionRequest, .. new byte[17], .. Tes3mpProtocol.MasterPassword.ToArray()];
        var announce = Tes3mpProtocol.BuildAnnounce(Tes3mpProtocol.FunctionAnnounce, Server);
        byte[] datagram = [0x84, 0, 0, 0, .. FakeRakNetMaster.Frame(connect, 0), .. FakeRakNetMaster.Frame(announce, 1)];
        await udp.SendAsync(datagram, _endPoint);
        await Task.Delay(300);

        Assert.Empty(Listed());
    }
}

/// <summary>The OpenRCT2 master, as the game's advertiser and server list call it.</summary>
public class OpenRCT2MasterTests
{
    private readonly InMemoryServerRegistry _registry = new(TimeProvider.System);

    private static readonly Dictionary<string, string> GameInfo = new()
    {
        ["hostname"] = "Coaster Club",
        ["version"] = "0.5.8-0",
        ["numplayers"] = "0",
        ["maxplayers"] = "16",
        ["password"] = "0",
    };

    private OpenRCT2Master Master(StatusProbe probe) =>
        new(_registry,
            new HeartbeatVerifier(_registry, Opts.Catalog(), Opts.Monitor(new RadarOptions()), TimeProvider.System, NullLogger<HeartbeatVerifier>.Instance),
            Opts.Monitor(new OpenRCT2Options()), Opts.Monitor(new RadarOptions()), TimeProvider.System, NullLogger<OpenRCT2Master>.Instance)
        {
            Probe = probe,
        };

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public async Task Registers_a_reachable_server_then_takes_heartbeats()
    {
        IPEndPoint? probed = null;
        var master = Master((server, _) =>
        {
            probed = server;
            return Task.FromResult<Dictionary<string, string>?>(new(GameInfo));
        });

        var registered = Json(await master.RegisterAsync(IPAddress.Parse("198.51.100.2"), """{"key":"0123456789abcdef","port":11753}""", default));

        Assert.Equal(200, registered.GetProperty("status").GetInt32());
        var token = registered.GetProperty("token").GetString()!;
        Assert.Equal(new IPEndPoint(IPAddress.Parse("198.51.100.2"), 11753), probed);

        var beat = Json(master.Heartbeat($$$"""{"token":"{{{token}}}","players":3,"gameInfo":{"mapSize":{"x":254,"y":254},"day":12,"month":40,"guests":900,"parkValue":150000}}"""));
        Assert.Equal(200, beat.GetProperty("status").GetInt32());

        var list = Json(master.List());
        Assert.Equal(200, list.GetProperty("status").GetInt32());
        var entry = Assert.Single(list.GetProperty("servers").EnumerateArray().ToList());
        Assert.Equal("198.51.100.2", entry.GetProperty("ip").GetProperty("v4")[0].GetString());
        Assert.Equal(11753, entry.GetProperty("port").GetInt32());
        Assert.Equal("Coaster Club", entry.GetProperty("name").GetString());
        Assert.Equal("0.5.8-0", entry.GetProperty("version").GetString());
        Assert.Equal(3, entry.GetProperty("players").GetInt32());
        Assert.Equal(16, entry.GetProperty("maxPlayers").GetInt32());
        Assert.False(entry.GetProperty("requiresPassword").GetBoolean());
        Assert.Equal(254, entry.GetProperty("gameInfo").GetProperty("mapSize").GetProperty("x").GetInt32());
        Assert.Equal(900, entry.GetProperty("gameInfo").GetProperty("guests").GetInt32());

        // What OpenRCT2's own browser makes of it.
        var parsed = Assert.Single(OpenRCT2UpstreamClient.Parse(list.GetRawText(), "openrct2"));
        Assert.Equal("Coaster Club", parsed.Properties!["hostname"]);
    }

    [Fact]
    public async Task Uses_the_advertised_address()
    {
        IPEndPoint? probed = null;
        var master = Master((server, _) =>
        {
            probed = server;
            return Task.FromResult<Dictionary<string, string>?>(new(GameInfo));
        });

        await master.RegisterAsync(IPAddress.Parse("198.51.100.2"), """{"key":"k","port":11753,"address":"203.0.113.9"}""", default);

        Assert.Equal(new IPEndPoint(IPAddress.Parse("203.0.113.9"), 11753), probed);
    }

    [Fact]
    public async Task Refuses_an_unreachable_server()
    {
        var master = Master((_, _) => Task.FromResult<Dictionary<string, string>?>(null));

        var answer = Json(await master.RegisterAsync(IPAddress.Parse("198.51.100.3"), """{"key":"k","port":11753}""", default));

        Assert.Equal(500, answer.GetProperty("status").GetInt32());
        Assert.Contains("198.51.100.3:11753", answer.GetProperty("message").GetString());
        Assert.Empty(_registry.Query(OpenRCT2Protocol.Protocol, OpenRCT2Protocol.Game));
    }

    [Fact]
    public async Task Asks_IPv6_servers_to_register_over_IPv4()
    {
        var master = Master((_, _) => throw new InvalidOperationException("not probed"));

        var answer = Json(await master.RegisterAsync(IPAddress.Parse("2001:db8::5"), """{"key":"k","port":11753}""", default));

        // Status 500 is what makes OpenRCT2 retry with forceIPv4.
        Assert.Equal(500, answer.GetProperty("status").GetInt32());
    }

    [Fact]
    public void An_unknown_token_is_401()
    {
        var master = Master((_, _) => Task.FromResult<Dictionary<string, string>?>(null));

        Assert.Equal(401, Json(master.Heartbeat("""{"token":"nope","players":1}""")).GetProperty("status").GetInt32());
        Assert.Equal(400, Json(master.Heartbeat("not json")).GetProperty("status").GetInt32());
    }

    [Fact]
    public async Task Queries_a_game_port_for_its_game_info()
    {
        using var server = new FakeOpenRCT2Server();

        var info = await OpenRCT2Protocol.QueryAsync(server.EndPoint, TimeSpan.FromSeconds(5), default);

        Assert.NotNull(info);
        Assert.Equal("Coaster Club", info["hostname"]);
        Assert.Equal("Welcome!", info["greeting"]);
        Assert.Equal("1", info["password"]);
        Assert.Equal("Ada", info["provider"]);
        Assert.Equal(Convert.ToHexString(OpenRCT2Protocol.GameInfoRequest), Convert.ToHexString(server.Received));
    }

    [Fact]
    public void Reads_both_packet_headers()
    {
        byte[] body = [.. "{\"name\":\"x\"}\0"u8, 0, 0];
        var legacy = new List<byte> { 0, (byte)(body.Length + 4), 0, 0, 0, 9 };
        legacy.AddRange(body);
        var modern = new List<byte> { 0x32, 0x54, 0x52, 0x4F, 0, 2, 0, 0, 0, (byte)body.Length, 0, 0, 0, 9 };
        modern.AddRange(body);

        foreach (var packet in new[] { legacy, modern })
        {
            Assert.True(OpenRCT2Protocol.TryReadPacket(packet, out var command, out var read));
            Assert.Equal(9u, command);
            Assert.Equal(body, read);
            Assert.Empty(packet);
        }
    }
}

/// <summary>The HTTP endpoints, called the way OpenRCT2's HTTP client does.</summary>
public class OpenRCT2EndpointTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private HttpClient _http = null!;
    private FakeOpenRCT2Server _server = null!;

    public async Task InitializeAsync()
    {
        _server = new FakeOpenRCT2Server();

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IServerRegistry>(new InMemoryServerRegistry(TimeProvider.System));
        builder.Services.AddSingleton(Opts.Catalog());
        builder.Services.AddSingleton(Opts.Monitor(new RadarOptions()));
        builder.Services.AddSingleton(Opts.Monitor(new OpenRCT2Options()));
        builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new OpenRCT2Options()));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<HeartbeatVerifier>();
        builder.Services.AddSingleton<OpenRCT2Master>();

        _app = builder.Build();
        _app.MapOpenRCT2Endpoints();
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

    private async Task<JsonElement> SendAsync(HttpMethod method, string? body)
    {
        using var request = new HttpRequestMessage(method, "/openrct2");

        if (body is not null)
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");

        request.Headers.Accept.ParseAdd("application/json");
        using var response = await _http.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    [Fact]
    public async Task A_server_registers_heartbeats_and_shows_in_the_list()
    {
        var registered = await SendAsync(HttpMethod.Post, $$"""{"key":"0123456789abcdef","port":{{_server.EndPoint.Port}}}""");
        Assert.Equal(200, registered.GetProperty("status").GetInt32());

        var beat = await SendAsync(HttpMethod.Put, $$$"""{"token":"{{{registered.GetProperty("token").GetString()}}}","players":2,"gameInfo":{"guests":5}}""");
        Assert.Equal(200, beat.GetProperty("status").GetInt32());

        var list = await SendAsync(HttpMethod.Get, null);
        var entry = Assert.Single(list.GetProperty("servers").EnumerateArray().ToList());
        Assert.Equal("Coaster Club", entry.GetProperty("name").GetString());
        Assert.Equal(2, entry.GetProperty("players").GetInt32());
        Assert.True(entry.GetProperty("requiresPassword").GetBoolean());
    }
}

/// <summary>An OpenRCT2 game port that answers the game info request as a 0.5.x server does (legacy framing).</summary>
internal sealed class FakeOpenRCT2Server : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();

    public FakeOpenRCT2Server()
    {
        _listener.Start();
        _ = AcceptAsync();
    }

    public IPEndPoint EndPoint => (IPEndPoint)_listener.LocalEndpoint;

    public byte[] Received { get; private set; } = [];

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;

            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception)
            {
                return;
            }

            using (client)
            {
                var stream = client.GetStream();
                var request = new byte[6];
                await stream.ReadExactlyAsync(request);
                Received = request;

                var json = """{"name":"{YELLOW}Coaster Club","requiresPassword":true,"version":"0.5.8-0","players":0,"maxPlayers":16,"description":"","greeting":"Welcome!","dedicated":true,"provider":{"name":"Ada","email":"","website":""}}""";
                byte[] body = [.. Encoding.UTF8.GetBytes(json), 0, 0, 0];
                var header = new byte[6];
                BinaryPrimitives.WriteUInt16BigEndian(header, (ushort)(body.Length + 4));
                BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(2), OpenRCT2Protocol.GameInfoCommand);

                // Something else first, as a server may send: the client has to skip it.
                await stream.WriteAsync(new byte[] { 0, 5, 0, 0, 0, 6, 0x2A });
                await stream.WriteAsync(header);
                await stream.WriteAsync(body);
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }
}
