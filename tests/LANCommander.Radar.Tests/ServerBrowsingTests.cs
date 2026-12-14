using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.GameSpy;
using LANCommander.Radar.Protocols.GameSpy.ServerBrowsing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Tests;

public class GoaCipherTests
{
    private static readonly byte[] Key = [1, 2, 3, 4, 5, 6, 7, 8];

    [Fact]
    public void EncryptThenDecrypt_RoundTrips_AcrossSplitWrites()
    {
        var plain = Enumerable.Range(0, 300).Select(i => (byte)i).ToArray();
        var data = plain.ToArray();

        // The cipher is a stream: two Encrypt calls must equal one long one.
        var encryptor = new GoaCipher(Key);
        encryptor.Encrypt(data.AsSpan(0, 100));
        encryptor.Encrypt(data.AsSpan(100));

        var oneShot = plain.ToArray();
        new GoaCipher(Key).Encrypt(oneShot);
        Assert.Equal(oneShot, data);
        Assert.NotEqual(plain, data);

        new GoaCipher(Key).Decrypt(data);
        Assert.Equal(plain, data);
    }

    [Fact]
    public void DifferentKeys_ProduceDifferentCiphertext()
    {
        var a = new byte[32];
        var b = new byte[32];
        new GoaCipher(Key).Encrypt(a);
        new GoaCipher([1, 2, 3, 4, 5, 6, 7, 9]).Encrypt(b);

        Assert.NotEqual(a, b);
    }

    [Fact]
    public void DeriveKey_DependsOnAllInputs()
    {
        var server = Enumerable.Range(0, 25).Select(i => (byte)(i * 7 + 3)).ToArray();
        var key = SbCrypto.DeriveKey(Key, server, "Z5Nfb0"u8);

        Assert.Equal(8, key.Length);
        Assert.NotEqual(key, SbCrypto.DeriveKey(Key, server, "Z5Nfb1"u8));
        Assert.NotEqual(key, SbCrypto.DeriveKey([1, 2, 3, 4, 5, 6, 7, 9], server, "Z5Nfb0"u8));
        Assert.NotEqual(key, SbCrypto.DeriveKey(Key, server.Reverse().ToArray(), "Z5Nfb0"u8));
    }

    [Fact]
    public void ServerHeader_HasLengthMarkers_AndClearsQueryChallengeFlag()
    {
        for (var i = 0; i < 20; i++)
        {
            var (header, _) = SbCrypto.CreateServerSide(Key, "Z5Nfb0");

            Assert.Equal(SbCrypto.HeaderLength, header.Length);
            Assert.Equal(10, header[0] ^ 0xEC);
            Assert.Equal(25, header[11] ^ 0xEA);
            Assert.Equal(0, header[2] & 0x80);
        }
    }
}

public class SbProtocolTests
{
    private static GameServerRecord Server(string endPoint, Dictionary<string, string>? props = null) =>
        GameServerRecord.Create("gamespy", "bfield1942", IPEndPoint.Parse(endPoint), ServerSource.Local, null, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), props);

    [Fact]
    public void ListRequest_RoundTrips_IncludingOptionalTrailers()
    {
        var request = new SbProtocol.ListRequest
        {
            ProtocolVersion = 1,
            EncodingVersion = 3,
            GameVersion = 0,
            ForGame = "bfield1942",
            FromGame = "bfield1942",
            Challenge = [9, 8, 7, 6, 5, 4, 3, 2],
            Filter = "numplayers>0",
            Fields = ["hostname", "numplayers"],
            Options = SbProtocol.AlternateSourceIp | SbProtocol.LimitResultCount,
            SourceIp = [10, 1, 2, 3],
            MaxResults = 50,
        };

        var framed = SbProtocol.BuildListRequest(request);
        Assert.Equal(framed.Length, BinaryPrimitives.ReadUInt16BigEndian(framed));
        Assert.Equal(SbProtocol.ServerListRequest, framed[2]);

        var parsed = SbProtocol.ParseListRequest(framed.AsSpan(3));
        Assert.Equal(request.ForGame, parsed.ForGame);
        Assert.Equal(request.Challenge, parsed.Challenge);
        Assert.Equal(request.Filter, parsed.Filter);
        Assert.Equal(request.Fields, parsed.Fields);
        Assert.Equal(request.SourceIp, parsed.SourceIp);
        Assert.Equal(50, parsed.MaxResults);
    }

    [Fact]
    public void ListResponse_RoundTrips_WithFieldsPortsAndPrivateAddresses()
    {
        var request = new SbProtocol.ListRequest
        {
            ForGame = "bfield1942", FromGame = "bfield1942", Challenge = new byte[8], Fields = ["hostname", "numplayers"],
        };

        GameServerRecord[] servers =
        [
            Server("203.0.113.1:23000", new() { ["hostname"] = "Default Port", ["numplayers"] = "12" }),
            Server("203.0.113.2:23001", new() { ["hostname"] = "Odd Port", ["localip0"] = "192.168.0.5", ["localport"] = "23005" }),
        ];

        var bytes = SbProtocol.BuildListResponse([198, 51, 100, 7], 23000, request, servers);
        var parsed = SbProtocol.ParseListResponse(bytes);

        Assert.Equal(IPAddress.Parse("198.51.100.7"), parsed.RequesterIp);
        Assert.Equal(23000, parsed.DefaultPort);
        Assert.Equal(2, parsed.Servers.Count);

        Assert.Equal(servers[0].EndPoint, parsed.Servers[0].EndPoint);
        Assert.Equal(0, parsed.Servers[0].Flags & SbProtocol.NonstandardPortFlag);
        Assert.Equal("Default Port", parsed.Servers[0].Fields["hostname"]);
        Assert.Equal("12", parsed.Servers[0].Fields["numplayers"]);

        Assert.Equal(servers[1].EndPoint, parsed.Servers[1].EndPoint);
        Assert.NotEqual(0, parsed.Servers[1].Flags & SbProtocol.PrivateIpFlag);
        Assert.NotEqual(0, parsed.Servers[1].Flags & SbProtocol.NonstandardPrivatePortFlag);
        Assert.Equal("", parsed.Servers[1].Fields["numplayers"]);
    }

    [Fact]
    public void ListResponse_IsIncompleteUntilTerminator()
    {
        var request = new SbProtocol.ListRequest { ForGame = "g", FromGame = "g", Challenge = new byte[8], Fields = ["hostname"] };
        var bytes = SbProtocol.BuildListResponse([1, 2, 3, 4], 6500, request, [Server("203.0.113.1:6500", new() { ["hostname"] = "x" })]);

        Assert.Throws<SbIncompleteException>(() => SbProtocol.ParseListResponse(bytes.AsSpan(0, bytes.Length - 1)));
    }

    [Fact]
    public void NoServerListOption_SendsOnlyHeader()
    {
        var request = new SbProtocol.ListRequest { ForGame = "g", FromGame = "g", Challenge = new byte[8], Options = SbProtocol.NoServerList };
        Assert.Equal(6, SbProtocol.BuildListResponse([1, 2, 3, 4], 6500, request, [Server("203.0.113.1:6500")]).Length);
    }
}

public class SbFilterTests
{
    private static readonly Dictionary<string, string> Props = new(StringComparer.OrdinalIgnoreCase)
    {
        ["hostname"] = "The Clan Server",
        ["numplayers"] = "12",
        ["maxplayers"] = "32",
        ["gamever"] = "v1.61",
        ["password"] = "0",
    };

    [Theory]
    [InlineData("", true)]
    [InlineData("numplayers>0", true)]
    [InlineData("numplayers > 20", false)]
    [InlineData("numplayers>=12 and numplayers<=12", true)]
    [InlineData("numplayers<maxplayers", true)]
    [InlineData("maxplayers - numplayers > 10", true)]
    [InlineData("gamever='v1.61'", true)]
    [InlineData("gamever = 'V1.61'", true)]
    [InlineData("gamever != 'v1.61'", false)]
    [InlineData("gamever <> 'v1.61'", false)]
    [InlineData("hostname like '%clan%'", true)]
    [InlineData("hostname LIKE 'The_Clan%'", true)]
    [InlineData("hostname not like '%clan%'", false)]
    [InlineData("password = 0 && numplayers > 0", true)]
    [InlineData("password = 1 || numplayers = 12", true)]
    [InlineData("not (password = 0)", false)]
    [InlineData("(numplayers > 0) and (gamever = 'v1.61' or gamever = 'v1.6')", true)]
    [InlineData("missingkey > 0", false)]
    [InlineData("numplayers", true)]
    [InlineData("groupid is null", true)]
    [InlineData("groupid IS NOT NULL", false)]
    [InlineData("hostname is not null and groupid is null", true)]
    [InlineData("numplayers is null", false)]
    public void Evaluates(string filter, bool expected)
    {
        Assert.True(SbFilter.TryParse(filter, out var parsed));
        Assert.Equal(expected, parsed.Matches(Props));
    }

    [Theory]
    [InlineData("numplayers >")]
    [InlineData("(numplayers > 0")]
    [InlineData("hostname = 'unterminated")]
    [InlineData("numplayers ~ 3")]
    [InlineData("groupid is 3")]
    public void RejectsMalformed(string filter) => Assert.False(SbFilter.TryParse(filter, out _));
}

/// <summary>End-to-end over loopback with the real TCP server and the SB upstream client.</summary>
public class ServerBrowserIntegrationTests : IAsyncLifetime
{
    private const string SecretKey = "TestKy";

    private readonly InMemoryServerRegistry _registry = new(TimeProvider.System);
    private readonly IGameCatalog _catalog = Opts.Catalog(
        new GameDefinition { Protocol = "gamespy", Name = "bfield1942", SecretKey = SecretKey, QueryPort = 23000 },
        new GameDefinition { Protocol = "gamespy", Name = "browser", SecretKey = "Other1" });

    private ServerBrowserServer _server = null!;

    public async Task InitializeAsync()
    {
        _server = new ServerBrowserServer(_registry, _catalog, Options.Create(new GameSpyOptions { ServerBrowserPort = 0 }), NullLogger<ServerBrowserServer>.Instance);
        await _server.StartAsync(CancellationToken.None);

        foreach (var (endPoint, name, players) in new[] { ("203.0.113.1:23000", "Busy", "20"), ("203.0.113.2:23001", "Empty", "0") })
        {
            _registry.Upsert(GameServerRecord.Create("gamespy", "bfield1942", IPEndPoint.Parse(endPoint), ServerSource.Local, null, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5),
                new Dictionary<string, string> { ["hostname"] = name, ["numplayers"] = players, ["mapname"] = "Wake" }));
        }
    }

    public Task DisposeAsync() => _server.StopAsync(CancellationToken.None);

    private UpstreamDefinition Upstream(string? loginGame = null) =>
        new() { Name = "self", Protocol = "gamespy-sb", Host = "127.0.0.1", Port = _server.LocalEndPoint!.Port, LoginGame = loginGame };

    [Fact]
    public async Task UpstreamClient_DecryptsFullList()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var servers = await new ServerBrowserUpstreamClient(_catalog).FetchAsync(Upstream(), "bfield1942", cts.Token);

        Assert.Equal(2, servers.Count);
        Assert.Contains(servers, s => s.EndPoint.Equals(IPEndPoint.Parse("203.0.113.2:23001")) && s.Properties!["hostname"] == "Empty");
        Assert.All(servers, s => Assert.Equal("Wake", s.Properties!["mapname"]));
    }

    [Fact]
    public async Task ReplyIsEncryptedWithTheRequestingGamesKey()
    {
        // Asking "as" a different game must still work, with that game's key.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var servers = await new ServerBrowserUpstreamClient(_catalog).FetchAsync(Upstream(loginGame: "browser"), "bfield1942", cts.Token);

        Assert.Equal(2, servers.Count);
    }

    [Fact]
    public async Task RawClient_FilterAndInfoRequest()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, _server.LocalEndPoint!.Port, cts.Token);
        var stream = tcp.GetStream();

        var challenge = new byte[] { 11, 22, 33, 44, 55, 66, 77, 88 };
        await stream.WriteAsync(SbProtocol.BuildListRequest(new SbProtocol.ListRequest
        {
            ProtocolVersion = 1, EncodingVersion = 3,
            ForGame = "bfield1942", FromGame = "bfield1942", Challenge = challenge,
            Filter = "numplayers > 0", Fields = ["hostname"],
        }), cts.Token);

        // Read the plain header, then decrypt the list with a cipher we keep for the rest of the stream.
        var header = new byte[SbCrypto.HeaderLength];
        await stream.ReadExactlyAsync(header, cts.Token);
        var cipher = new GoaCipher(SbCrypto.DeriveKey(challenge, header.AsSpan(12, 25), Encoding.Latin1.GetBytes(SecretKey)));

        var list = await ReadDecryptedAsync(stream, cipher, data => SbProtocol.ParseListResponse(data), cts.Token);
        var only = Assert.Single(list.Servers);
        Assert.Equal("Busy", only.Fields["hostname"]);
        Assert.Equal(IPAddress.Loopback, list.RequesterIp);

        // Info request: [len][1][ip][port] → framed PUSH_SERVER_MESSAGE with every key.
        var info = new byte[9];
        BinaryPrimitives.WriteUInt16BigEndian(info, 9);
        info[2] = SbProtocol.ServerInfoRequest;
        IPAddress.Parse("203.0.113.1").GetAddressBytes().CopyTo(info, 3);
        BinaryPrimitives.WriteUInt16BigEndian(info.AsSpan(7), 23000);
        await stream.WriteAsync(info, cts.Token);

        var frameHeader = new byte[3];
        await stream.ReadExactlyAsync(frameHeader, cts.Token);
        cipher.Decrypt(frameHeader);
        Assert.Equal(SbProtocol.PushServerMessage, frameHeader[2]);

        var rest = new byte[BinaryPrimitives.ReadUInt16BigEndian(frameHeader) - 3];
        await stream.ReadExactlyAsync(rest, cts.Token);
        cipher.Decrypt(rest);

        Assert.NotEqual(0, rest[0] & SbProtocol.HasFullRulesFlag);
        var rules = Encoding.Latin1.GetString(rest, 5, rest.Length - 5).Split('\0');
        Assert.Contains("mapname", rules);
        Assert.Contains("Wake", rules);
    }

    [Fact]
    public async Task UnknownRequestingGame_GetsPlainTextError()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, _server.LocalEndPoint!.Port, cts.Token);
        var stream = tcp.GetStream();

        await stream.WriteAsync(SbProtocol.BuildListRequest(new SbProtocol.ListRequest
        {
            ForGame = "bfield1942", FromGame = "nosuchgame", Challenge = new byte[8],
        }), cts.Token);

        var buffer = new byte[256];
        var count = await stream.ReadAsync(buffer, cts.Token);
        Assert.Equal("Invalid source gamename", Encoding.Latin1.GetString(buffer, 0, count));
    }

    private static async Task<T> ReadDecryptedAsync<T>(NetworkStream stream, GoaCipher cipher, Func<byte[], T> parse, CancellationToken cancellationToken)
    {
        var data = new List<byte>();
        var buffer = new byte[1];

        // One byte at a time, so nothing past the list gets decrypted early. The cipher has to stay in step.
        while (true)
        {
            await stream.ReadExactlyAsync(buffer, cancellationToken);
            cipher.Decrypt(buffer);
            data.Add(buffer[0]);

            try
            {
                return parse(data.ToArray());
            }
            catch (SbIncompleteException)
            {
            }
        }
    }
}
