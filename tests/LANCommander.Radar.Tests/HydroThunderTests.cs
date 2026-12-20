using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.HydroThunder;
using LANCommander.Radar.Protocols.Quake3;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static LANCommander.Radar.Protocols.HydroThunder.HydroThunderProtocol;

namespace LANCommander.Radar.Tests;

/// <summary>
/// Hydro Thunder Online's lobby master, checked against what <c>lobby.c</c> (htmaster) and
/// <c>lobby_client.c</c> (the game) send and expect.
/// </summary>
public class HydroThunderProtocolTests
{
    [Theory]
    [InlineData("createLobby 1a2b3c4d\n\\hostname\\X\\protocol\\1")]
    [InlineData("join 123456 1a2b3c4d")]
    [InlineData("keepalive 0001f000 3\n\\name\\PAT")]
    [InlineData("getserversInfo 1 abcd1234\n\\host\\hydrothunder.racing")]
    [InlineData("getservers HydroThunder 1 full empty")]
    [InlineData("getinfo abcd 123456")]
    [InlineData("leave 0001f000")]
    public void Claims_TheGamesCommands(string command) =>
        Assert.True(IsHydroThunderPacket(Oob(command)));

    [Theory]
    [InlineData("getservers Quake3Arena 68 empty full")]
    [InlineData("getservers 68")]
    [InlineData("getservers HydroThunderX 1")]
    [InlineData("heartbeat DarkPlaces\n")]
    [InlineData("infoResponse\n\\challenge\\x")]
    [InlineData("getserversResponse\\")]
    public void LeavesQuake3PacketsAlone(string command) =>
        Assert.False(IsHydroThunderPacket(Quake3Protocol.Oob(command)));

    [Fact]
    public void Claims_RelayEnvelopes_OfTheRightVersionAndSize()
    {
        Assert.True(IsHydroThunderPacket(Envelope(0x1234f000, DestinationAll, new byte[MaxPayload])));
        Assert.False(IsHydroThunderPacket(Envelope(0x1234f000, DestinationAll, new byte[MaxPayload + 1])));

        var wrongVersion = Envelope(1, 0, [1, 2, 3]);
        wrongVersion[4] = 1;
        Assert.False(IsHydroThunderPacket(wrongVersion));

        // The magic is "HTNT" as the game's x86 writes 0x544e5448.
        Assert.Equal("HTNT"u8.ToArray(), Envelope(1, 0, []).AsSpan(0, 4).ToArray());
    }

    [Fact]
    public void InfoGet_ReadsLikeTheGame()
    {
        Assert.Equal("PAT", InfoGet("\\name\\PAT\\protocol\\1", "name"));
        Assert.Equal("1", InfoGet("\\name\\PAT\\protocol\\1", "protocol"));
        Assert.Null(InfoGet("\\name\\PAT", "missing"));
        Assert.Equal("ABC", InfoGet("\\name\\ABCDEFG", "name", 3));
        Assert.Equal(7, InfoGetInt("\\delay\\7x", "delay", 1));
        Assert.Equal(1, InfoGetInt("\\delay\\", "delay", 1));
        Assert.Equal("a_b_c_d", Sanitize("a\\b\"c;d"));
    }

    [Fact]
    public void Numbers_ParseLikeStrtoul()
    {
        Assert.Equal(0x1a2b3c4du, StrToUInt("1a2b3c4d", 16));
        Assert.Equal(0x1au, StrToUInt("1azz", 16));
        Assert.Equal(123456u, StrToUInt("123456", 10));
        Assert.Equal(0u, StrToUInt("x", 10));
        Assert.Equal(uint.MaxValue, StrToUInt("ffffffffff", 16));
        Assert.Equal(-3, Atoi("-3abc"));
    }

    [Fact]
    public void Verifier_AndProof_MatchTheGamesHashes()
    {
        // sha256("HydroThunder:" + "pw"), and sha256(salt + verifier), lower-case hex like sha256_hex2.
        var verifier = Verifier("pw");
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("HydroThunder:pw"u8)), verifier);
        Assert.Equal(64, Proof("0123456789abcdef", verifier).Length);
    }
}

public class HydroThunderLobbyServerTests
{
    private readonly ManualTimeProvider _time = new();
    private readonly HydroThunderLobbyServer _server;

    private static readonly IPEndPoint Alice = new(IPAddress.Parse("203.0.113.1"), 50001);
    private static readonly IPEndPoint Bob = new(IPAddress.Parse("203.0.113.2"), 50002);
    private static readonly IPEndPoint Carol = new(IPAddress.Parse("203.0.113.3"), 50003);

    public HydroThunderLobbyServerTests() =>
        _server = new HydroThunderLobbyServer(16, 4, _time, NullLogger.Instance);

    private IReadOnlyList<LobbyDatagram> Send(IPEndPoint from, string text) => _server.Handle(Oob(text), from);

    private static (string Line, string Info) Read(LobbyDatagram datagram)
    {
        Assert.True(TryParseOob(datagram.Data, out var line, out var info));
        return (line, info);
    }

    private static string Reply(IReadOnlyList<LobbyDatagram> output, IPEndPoint to, string command) =>
        output.Where(d => d.To.Equals(to)).Select(Read).Where(r => r.Line.Split(' ')[0] == command)
            .Select(r => r.Info.Length > 0 ? $"{r.Line}\n{r.Info}" : r.Line).Single();

    private (uint Lobby, uint Token) Create(IPEndPoint who, string name = "ALICE", string extra = "")
    {
        var output = Send(who, $"createLobby 0000beef\n\\hostname\\RACE\\sv_maxclients\\4\\delay\\2\\verifier\\{extra}\\protocol\\1\\name\\{name}\\gopts\\1,1,0");
        var reply = Reply(output, who, "createResponse");
        var info = reply[(reply.IndexOf('\n') + 1)..];
        return (uint.Parse(InfoGet(info, "lobby")!), Convert.ToUInt32(InfoGet(info, "token"), 16));
    }

    private uint Join(IPEndPoint who, uint lobby, string name, string verifier = "")
    {
        var challenge = Reply(Send(who, $"join {lobby} 0000cafe"), who, "challengeResponse").Split(' ');
        Assert.Equal("0000cafe", challenge[1]);

        var proof = Proof(challenge[2], verifier);
        var reply = Reply(Send(who, $"join {lobby} 0000cafe {proof}\n\\name\\{name}\\protocol\\1"), who, "joinResponse");
        return Convert.ToUInt32(InfoGet(reply[(reply.IndexOf('\n') + 1)..], "token"), 16);
    }

    [Fact]
    public void Create_AnswersWithTheLobby_AndPushesMembers()
    {
        var output = Send(Alice, "createLobby 0000beef\n\\hostname\\RACE\\sv_maxclients\\40\\delay\\9\\auto\\1\\verifier\\\\protocol\\1\\name\\ALICE\\gopts\\1,1,0");

        var created = Reply(output, Alice, "createResponse");
        Assert.StartsWith("createResponse 0000beef\n\\lobby\\", created);
        var info = created[(created.IndexOf('\n') + 1)..];
        Assert.Equal("0", InfoGet(info, "unit"));
        Assert.Equal(8, InfoGet(info, "token")!.Length);
        Assert.Equal("RACE", InfoGet(info, "hostname"));
        Assert.Equal("16", InfoGet(info, "sv_maxclients")); // clamped to 2-16
        Assert.Equal("6", InfoGet(info, "delay"));          // clamped to 1-6
        Assert.Equal("1", InfoGet(info, "auto"));
        Assert.Equal("1,1,0", InfoGet(info, "gopts"));

        var members = Reply(output, Alice, "members");
        Assert.Equal("ALICE", InfoGet(members[8..], "n0"));
        Assert.Equal("0", InfoGet(members[8..], "owner"));

        // The same create again (a retransmit) gets the same lobby rather than a second one.
        var again = Reply(Send(Alice, "createLobby 0000beef\n\\protocol\\1"), Alice, "createResponse");
        Assert.Equal(created, again);
        Assert.Single(_server.GetLobbies());
    }

    [Fact]
    public void Create_RefusesOtherProtocols_AndTooManyLobbiesFromOneAddress()
    {
        Assert.Equal("joinRejected 00000001 protocol", Reply(Send(Alice, "createLobby 00000001\n\\protocol\\2"), Alice, "joinRejected"));

        for (var i = 0; i < 4; i++)
            Create(new IPEndPoint(Alice.Address, 60000 + i));

        Assert.Equal("joinRejected 00000009 limit",
            Reply(Send(new IPEndPoint(Alice.Address, 61000), "createLobby 00000009\n\\protocol\\1"), new IPEndPoint(Alice.Address, 61000), "joinRejected"));
    }

    [Fact]
    public void Join_WithPassword_ChecksTheProof()
    {
        var verifier = Verifier("secret");
        var (lobby, _) = Create(Alice, extra: verifier);

        var challenge = Reply(Send(Bob, $"join {lobby} 0000cafe"), Bob, "challengeResponse").Split(' ');
        var wrong = Proof(challenge[2], Verifier("guess"));
        Assert.Equal("joinRejected 0000cafe password", Reply(Send(Bob, $"join {lobby} 0000cafe {wrong}\n\\name\\BOB\\protocol\\1"), Bob, "joinRejected"));

        Join(Bob, lobby, "BOB", verifier);
        var lobbies = _server.GetLobbies();
        Assert.Equal(["ALICE", "BOB"], lobbies.Single().Members.Select(m => m.Name));
        Assert.True(lobbies.Single().Password);
    }

    [Fact]
    public void Join_UnknownLobby_IsClosed_AndAFullOneIsFull()
    {
        Assert.Equal("joinRejected 00000001 closed", Reply(Send(Bob, "join 42 00000001"), Bob, "joinRejected"));

        var output = Send(Alice, "createLobby 0000beef\n\\sv_maxclients\\2\\protocol\\1\\name\\ALICE");
        var info = Read(output.First(d => Read(d).Line.StartsWith("createResponse"))).Info;
        var lobby = uint.Parse(InfoGet(info, "lobby")!);

        Join(Bob, lobby, "BOB");

        var challenge = Reply(Send(Carol, $"join {lobby} 00000003"), Carol, "challengeResponse").Split(' ');
        Assert.Equal("joinRejected 00000003 full",
            Reply(Send(Carol, $"join {lobby} 00000003 {Proof(challenge[2], "")}\n\\name\\CAROL\\protocol\\1"), Carol, "joinRejected"));
    }

    [Fact]
    public void Lists_ByIdAndByInfo()
    {
        var (lobby, _) = Create(Alice);

        var list = Send(Bob, "getservers HydroThunder 1 full empty").Single();
        Assert.Equal([.. Oob("getserversResponse"), (byte)'\\', .. BigEndian(lobby), 0, 0, .. "\\EOT\0\0\0"u8.ToArray()], list.Data);

        // Not listed without "empty"? It has a member, so it is; a wrong protocol gets nothing.
        Assert.Empty(Send(Bob, "getservers HydroThunder 2"));

        var page = Read(Send(Bob, "getserversInfo 1 c0ffee00\n\\host\\hydrothunder.racing").Single());
        Assert.Equal("getserversInfoResponse c0ffee00 0 1", page.Line);
        Assert.Equal("RACE", InfoGet(page.Info, "hostname"));
        Assert.Equal("HydroThunder", InfoGet(page.Info, "gamename"));
        Assert.Equal("1", InfoGet(page.Info, "clients"));
        Assert.Equal(lobby.ToString(), InfoGet(page.Info, "lobby"));

        var info = Read(Send(Bob, $"getinfo abc {lobby}").Single());
        Assert.Equal("infoResponse", info.Line);
        Assert.StartsWith("\\challenge\\abc\\hostname\\RACE", info.Info);

        // The master has no lobby 0, so a LAN-style probe is ignored.
        Assert.Empty(Send(Bob, "getinfo abc"));

        static byte[] BigEndian(uint value)
        {
            var bytes = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
            return bytes;
        }
    }

    [Fact]
    public void Relay_RewritesTheSender_AndOnlyTrustsTheMembersAddress()
    {
        var (lobby, aliceToken) = Create(Alice);
        var bobToken = Join(Bob, lobby, "BOB");
        Join(Carol, lobby, "CAROL");

        var toAll = _server.Handle(Envelope(aliceToken, DestinationAll, [1, 2, 3], unit: 9), Alice);
        Assert.Equal([Bob, Carol], toAll.Select(d => d.To));
        Assert.All(toAll, d =>
        {
            Assert.True(d.Lagged);
            Assert.Equal(0, d.Data[5]);                                                // the sender's lobby unit
            Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(d.Data.AsSpan(12))); // no token passed on
            Assert.Equal([1, 2, 3], d.Data.AsSpan(EnvelopeSize).ToArray());
        });

        var toOne = _server.Handle(Envelope(bobToken, 2, [4]), Bob).Single();
        Assert.Equal(Carol, toOne.To);
        Assert.Equal(1, toOne.Data[5]);

        // A token from someone else's address relays nothing, and neither does sending to yourself.
        Assert.Empty(_server.Handle(Envelope(bobToken, DestinationAll, [5]), Carol));
        Assert.Empty(_server.Handle(Envelope(bobToken, 1, [5]), Bob));
        Assert.Empty(_server.Handle(Envelope(0x12345000, DestinationAll, [5]), Bob));
    }

    [Fact]
    public void Keepalive_Acks_AndRenames()
    {
        var (lobby, token) = Create(Alice);

        var ack = Reply(Send(Alice, $"keepalive {token:x8} 7"), Alice, "keepaliveAck");
        Assert.Equal("keepaliveAck 7 0 0", ack);

        var output = Send(Alice, $"keepalive {token:x8} 8\n\\name\\ALI");
        Assert.Equal("keepaliveAck 8 0 0", Reply(output, Alice, "keepaliveAck"));
        Assert.Equal("ALI", InfoGet(Reply(output, Alice, "members")[8..], "n0"));
        Assert.Equal("keepaliveAck 9 1 0", Reply(Send(Alice, $"keepalive {token:x8} 9\n\\name\\ALI"), Alice, "keepaliveAck"));

        Assert.Equal("kicked 00000123", Reply(Send(Alice, "keepalive 00000123 1"), Alice, "kicked"));
        Assert.Equal(lobby, _server.GetLobbies().Single().Id);
    }

    [Fact]
    public void Chat_IsPushed_RateLimited_AndReplayed()
    {
        var (lobby, aliceToken) = Create(Alice);
        Join(Bob, lobby, "BOB");

        var said = Send(Alice, $"say {aliceToken:x8} 1\n\\text\\hello;there");
        Assert.Equal("sayAck 1", Reply(said, Alice, "sayAck"));
        var push = Reply(said, Bob, "chat");
        Assert.Equal("chat push\n\\id\\1\\unit\\0\\name\\ALICE\\text\\hello_there", push);

        // Too soon after the last line: not acked, so the game resends it.
        Assert.Empty(Send(Alice, $"say {aliceToken:x8} 2\n\\text\\again"));
        // A resend of a line already taken is acked without being added twice.
        Assert.Equal("sayAck 1", Reply(Send(Alice, $"say {aliceToken:x8} 1\n\\text\\hello"), Alice, "sayAck"));

        _time.Advance(TimeSpan.FromMilliseconds(300));
        Assert.Equal("sayAck 2", Reply(Send(Alice, $"say {aliceToken:x8} 2\n\\text\\again"), Alice, "sayAck"));

        var log = Reply(Send(Alice, $"getchat {aliceToken:x8} 1"), Alice, "chat");
        Assert.Equal("chat log\n\\id\\2\\unit\\0\\name\\ALICE\\text\\again", log);
    }

    [Fact]
    public void StartGame_OnlyFromTheOwner_AndOncePerNumber()
    {
        var (lobby, aliceToken) = Create(Alice);
        var bobToken = Join(Bob, lobby, "BOB");

        // Not the owner: just the members, unchanged.
        Assert.Equal("0", InfoGet(Reply(Send(Bob, $"startGame {bobToken:x8} 1"), Bob, "members")[8..], "start"));

        var started = Send(Alice, $"startGame {aliceToken:x8} 1");
        Assert.Equal("1", InfoGet(Reply(started, Bob, "members")[8..], "start"));

        // A retransmit of the same start doesn't start a second race.
        Assert.Equal("1", InfoGet(Reply(Send(Alice, $"startGame {aliceToken:x8} 1"), Alice, "members")[8..], "start"));
        Assert.Equal(1, _server.GetLobbies().Single().Starts);
    }

    [Fact]
    public void Leave_HandsOwnership_AndTheLastOneOutClosesTheLobby()
    {
        var (lobby, aliceToken) = Create(Alice);
        var bobToken = Join(Bob, lobby, "BOB");

        var left = Send(Alice, $"leave {aliceToken:x8}");
        Assert.Equal("leaveAck", Reply(left, Alice, "leaveAck"));
        Assert.Equal("1", InfoGet(Reply(left, Bob, "members")[8..], "owner"));

        Send(Bob, $"leave {bobToken:x8}");
        Assert.Empty(_server.GetLobbies());
    }

    [Fact]
    public void Sweep_DropsQuietMembers()
    {
        var (lobby, _) = Create(Alice);
        var bobToken = Join(Bob, lobby, "BOB");

        _time.Advance(TimeSpan.FromSeconds(10));
        Send(Bob, $"keepalive {bobToken:x8} 1");
        _time.Advance(TimeSpan.FromSeconds(6));

        var swept = _server.Sweep();
        Assert.Equal(["BOB"], _server.GetLobbies().Single().Members.Select(m => m.Name));
        // Bob keeps unit 1, and owns the lobby now.
        Assert.Equal("1", InfoGet(Reply(swept, Bob, "members")[8..], "owner"));
        Assert.True(_server.GetLobbies().Single().Members.Single() is { Unit: 1, Owner: true });

        _time.Advance(TimeSpan.FromSeconds(16));
        _server.Sweep();
        Assert.Empty(_server.GetLobbies());
    }
}

/// <summary>The lobby master on a real socket, sharing the Quake 3 master's port as it does on a node.</summary>
public class HydroThunderMasterTests : IAsyncLifetime
{
    private readonly InMemoryServerRegistry _registry = new(TimeProvider.System);
    private Quake3MasterServer _quake3 = null!;
    private HydroThunderMaster _hydro = null!;

    public async Task InitializeAsync()
    {
        _hydro = new HydroThunderMaster(Options.Create(new HydroThunderOptions { Port = 0 }), [new SharedUdpPortClaim(0)],
            TimeProvider.System, NullLogger<HydroThunderMaster>.Instance, _registry);

        _quake3 = new Quake3MasterServer(_registry, Opts.Catalog(), Options.Create(new Quake3Options { Port = 0 }),
            Opts.Monitor(new RadarOptions()), TimeProvider.System, NullLogger<Quake3MasterServer>.Instance, sharedHandlers: [_hydro]);

        await _hydro.StartAsync(CancellationToken.None);
        await _quake3.StartAsync(CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await _hydro.StopAsync(CancellationToken.None);
        await _quake3.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task SharesTheQuake3Socket_ForLobbiesAndRelay()
    {
        Assert.Null(_hydro.LocalEndPoint); // no socket of its own
        var master = new IPEndPoint(IPAddress.Loopback, _quake3.LocalEndPoint!.Port);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var alice = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var bob = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var buffer = new byte[2048];

        async Task<(string Line, string Info)> ReceiveAsync(Socket socket, string command)
        {
            while (true)
            {
                var received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);

                if (TryParseOob(buffer.AsSpan(0, received.ReceivedBytes), out var line, out var info) && line.Split(' ')[0] == command)
                    return (line, info);
            }
        }

        await alice.SendToAsync(Oob("createLobby 00000001\n\\hostname\\NODE RACE\\protocol\\1\\name\\ALICE"), SocketFlags.None, master, cts.Token);
        var created = await ReceiveAsync(alice, "createResponse");
        var lobby = uint.Parse(InfoGet(created.Info, "lobby")!);
        var aliceToken = Convert.ToUInt32(InfoGet(created.Info, "token"), 16);

        await bob.SendToAsync(Oob($"join {lobby} 00000002"), SocketFlags.None, master, cts.Token);
        var salt = (await ReceiveAsync(bob, "challengeResponse")).Line.Split(' ')[2];
        await bob.SendToAsync(Oob($"join {lobby} 00000002 {Proof(salt, "")}\n\\name\\BOB\\protocol\\1"), SocketFlags.None, master, cts.Token);
        await ReceiveAsync(bob, "joinResponse");

        await alice.SendToAsync(Envelope(aliceToken, DestinationAll, "RACE DATA"u8), SocketFlags.None, master, cts.Token);

        while (true)
        {
            var received = await bob.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);

            if (IsEnvelope(buffer.AsSpan(0, received.ReceivedBytes)))
            {
                Assert.Equal("RACE DATA"u8.ToArray(), buffer.AsSpan(EnvelopeSize, received.ReceivedBytes - EnvelopeSize).ToArray());
                break;
            }
        }

        // The lobby is listed under a placeholder address that federation never shares, with its players.
        var key = ServerKey.Create(Protocol, Game, HydroThunderMaster.ListingEndPoint(lobby, 0));

        while (!_registry.TryGet(key, out var record) || record.Properties.GetValueOrDefault("clients") != "2")
            await Task.Delay(50, cts.Token);

        _registry.TryGet(key, out var listed);
        Assert.Equal("NODE RACE", listed.Properties["hostname"]);
        Assert.Equal(["ALICE", "BOB"], new[] { listed.Properties["player_0"], listed.Properties["player_1"] });
        Assert.False(AddressPolicy.IsPubliclyRoutable(listed.EndPoint.Address));
        Assert.DoesNotContain(listed.Properties.Values, v => v.Contains("127.0.0.1"));
    }

    [Fact]
    public async Task Quake3_StillServesItsOwnList()
    {
        var master = new IPEndPoint(IPAddress.Loopback, _quake3.LocalEndPoint!.Port);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var buffer = new byte[2048];

        await client.SendToAsync(Quake3Protocol.Oob("getservers Quake3Arena 68 empty full"), SocketFlags.None, master, cts.Token);
        var received = await client.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);

        Assert.Empty(Quake3Protocol.ParseGetServersResponse(buffer.AsSpan(0, received.ReceivedBytes), out var eot));
        Assert.True(eot);
    }
}

public class HydroThunderStandaloneTests
{
    [Fact]
    public async Task BindsItsOwnPort_WhenNoListenerClaimsIt()
    {
        var hydro = new HydroThunderMaster(Options.Create(new HydroThunderOptions { Port = 0 }), [],
            TimeProvider.System, NullLogger<HydroThunderMaster>.Instance);

        await hydro.StartAsync(CancellationToken.None);

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var client = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var master = new IPEndPoint(IPAddress.Loopback, hydro.LocalEndPoint!.Port);
            var buffer = new byte[2048];

            await client.SendToAsync(Oob("createLobby 00000001\n\\protocol\\1\\name\\SOLO"), SocketFlags.None, master, cts.Token);
            var received = await client.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);

            Assert.True(TryParseOob(buffer.AsSpan(0, received.ReceivedBytes), out var line, out _));
            Assert.StartsWith("createResponse 00000001", line);
        }
        finally
        {
            await hydro.StopAsync(CancellationToken.None);
        }
    }
}
