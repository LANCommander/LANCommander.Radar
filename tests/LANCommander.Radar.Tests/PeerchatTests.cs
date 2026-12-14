using System.Net;
using System.Net.Sockets;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.GameSpy;
using LANCommander.Radar.Protocols.GameSpy.Peerchat;
using LANCommander.Radar.Protocols.GameSpy.Presence;
using LANCommander.Radar.Protocols.GameSpy.ServerBrowsing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Tests;

public class PeerchatCipherTests
{
    [Fact]
    public void MatchesReferenceVectors()
    {
        var zeros = new PeerchatCipher("0000000000000000", "HA6zkS");
        Assert.Equal("ea366bffb2c34f", Encrypt(zeros, "USRIP\r\n"));

        // The stream carries on across lines.
        var cipher = new PeerchatCipher("ABCDEFGHIJKLMNOP", "HA6zkS");
        Assert.Equal("d6586ebc024e72", Encrypt(cipher, "USRIP\r\n"));
        Assert.Equal("03e461c047b68294d1d8da", Encrypt(cipher, "NICK test\r\n"));
    }

    [Fact]
    public void DecryptsWhatItEncrypts()
    {
        var data = GameSpyText.Encoding.GetBytes("JOIN #GSP!nwn\r\n");
        new PeerchatCipher("abcdefghijklmnop", "Adv39k").Apply(data);
        new PeerchatCipher("abcdefghijklmnop", "Adv39k").Apply(data);
        Assert.Equal("JOIN #GSP!nwn\r\n", GameSpyText.Encoding.GetString(data));
    }

    private static string Encrypt(PeerchatCipher cipher, string text)
    {
        var data = GameSpyText.Encoding.GetBytes(text);
        cipher.Apply(data);
        return Convert.ToHexStringLower(data);
    }
}

public class IrcLineTests
{
    [Fact]
    public void ParsesPrefixParametersAndTrailing()
    {
        var line = IrcLine.Parse(":nick!user@host PRIVMSG #GSP!nwn :hello there\r\n");
        Assert.Equal("nick!user@host", line.Prefix);
        Assert.Equal("PRIVMSG", line.Command);
        Assert.Equal(["#GSP!nwn", "hello there"], line.Parameters);

        var join = IrcLine.Parse("JOIN #GSP!nwn ");
        Assert.Equal(["#GSP!nwn"], join.Parameters);

        Assert.Equal(["#c", "*", "001", "0", @"\username\b_flags"], IrcLine.Parse(@"getckey #c * 001 0 :\username\b_flags").Parameters);
    }

    [Fact]
    public void FormatsTrailingOnlyWhereNeeded()
    {
        Assert.Equal(":s 705 * abc def\r\n", IrcLine.Format("s", "705", ["*", "abc", "def"], trailing: false));
        Assert.Equal(":s 302  :=+@1.2.3.4\r\n", IrcLine.Format("s", "302", ["", "=+@1.2.3.4"], trailing: true));
        Assert.Equal("PRIVMSG #a :x\r\n", IrcLine.Format(null, "PRIVMSG", ["#a", "x\r\nQUIT"], trailing: true).Replace("QUIT", ""));
    }
}

public class PeerchatServerTests : IAsyncLifetime
{
    private const string Game = "nwn";
    private const string SecretKey = "Adv39k";

    private readonly GpAccountStore _accounts = new((string?)null);
    private PeerchatServer _server = null!;

    public async Task InitializeAsync()
    {
        var catalog = Opts.Catalog(new GameDefinition { Protocol = "gamespy", Name = Game, SecretKey = SecretKey });
        _server = new PeerchatServer(catalog, Options.Create(new GameSpyOptions { PeerchatPort = 0 }), NullLogger<PeerchatServer>.Instance, _accounts);
        await _server.StartAsync(CancellationToken.None);
    }

    public Task DisposeAsync() => _server.StopAsync(CancellationToken.None);

    [Fact]
    public async Task Handshake_UsripAndRegistration_AreEncrypted()
    {
        await using var client = await PeerchatClient.ConnectAsync(_server, Game, SecretKey);

        await client.SendAsync("USRIP");
        var usrip = await client.ExpectAsync("302");
        Assert.EndsWith("@127.0.0.1", usrip[^1]);

        await client.RegisterAsync("Alpha", 127, 0, 0, 1);
        Assert.Equal(1, _server.UserCount);
    }

    [Fact]
    public async Task UnknownGame_IsRefused()
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, _server.LocalEndPoint!.Port);
        await tcp.GetStream().WriteAsync(GameSpyText.Encoding.GetBytes("CRYPT des 1 nosuchgame\r\n"));

        var reader = new StreamReader(tcp.GetStream(), GameSpyText.Encoding);
        Assert.StartsWith("ERROR", await reader.ReadLineAsync());
    }

    [Fact]
    public async Task StagingRoom_CreatorIsOp_KeysBroadcast_AndLaunchIsRelayed()
    {
        await using var host = await PeerchatClient.ConnectAsync(_server, Game, SecretKey);
        await using var joiner = await PeerchatClient.ConnectAsync(_server, Game, SecretKey);
        await host.RegisterAsync("Host", 10, 0, 0, 5);
        await joiner.RegisterAsync("Joiner", 10, 0, 0, 6);

        const string room = "#GSP!nwn!M03K9la9cM";
        await host.SendAsync($"JOIN {room} ");
        Assert.Equal("@Host", (await host.ExpectAsync("353"))[^1]);
        await host.ExpectAsync("366");

        // The host sets the room up as the Peer SDK does.
        await host.SendAsync($"MODE {room} -i-p-s+m+n+t+l+e 4");
        Assert.Equal(["#GSP!nwn!M03K9la9cM", "-ips+mntle", "4"], (await host.ExpectAsync("MODE")).Parameters);
        await host.SendAsync($"TOPIC {room} :Alpha's game");

        await joiner.SendAsync($"JOIN {room} ");
        Assert.Equal("Alpha's game", (await joiner.ExpectAsync("332"))[^1]);
        Assert.Equal("@Host Joiner", (await joiner.ExpectAsync("353"))[^1]);
        Assert.Equal(room, (await host.ExpectAsync("JOIN"))[0]);

        // Ready flag: b_ keys are broadcast to everyone in the room, the setter included.
        await joiner.SendAsync($@"SETCKEY {room} Joiner :\b_flags\sr");
        var broadcast = await host.ExpectAsync("702");
        Assert.Equal(["Host", room, "Joiner", "BCAST", @"\b_flags\sr"], broadcast.Parameters);
        await joiner.ExpectAsync("702");

        // username is what the SDK decodes each player's address and profile from.
        await host.SendAsync($@"GETCKEY {room} * 042 0 :\username\b_flags");
        var first = await host.ExpectAsync("702");
        var second = await host.ExpectAsync("702");
        Assert.Contains(new[] { first, second }, l => l[2] == "Joiner" && l[3] == "042" && l[4] == $@"\{PeerchatClient.UserFor(10, 0, 0, 6)}\sr");
        Assert.Equal(["Host", room, "042", "End of GETCKEY"], (await host.ExpectAsync("703")).Parameters);

        // Only ops may change the topic of a +t room. The launch (GML) goes to everyone else.
        await joiner.SendAsync($"TOPIC {room} :mine now");
        await joiner.ExpectAsync("482");

        await host.SendAsync($"UTM {room} :GML ");
        var launch = await joiner.ExpectAsync("UTM");
        Assert.StartsWith("Host!", launch.Prefix);
        Assert.Equal([room, "GML "], launch.Parameters);

        // The limit is enforced.
        await host.SendAsync($"MODE {room} +l 2");
        await joiner.ExpectAsync("MODE");
        await using var third = await PeerchatClient.ConnectAsync(_server, Game, SecretKey);
        await third.RegisterAsync("Third", 10, 0, 0, 7);
        await third.SendAsync($"JOIN {room} ");
        await third.ExpectAsync("471");
    }

    [Fact]
    public async Task ChannelKeys_AndQuit_ReachMembers()
    {
        await using var a = await PeerchatClient.ConnectAsync(_server, Game, SecretKey);
        await using var b = await PeerchatClient.ConnectAsync(_server, Game, SecretKey);
        await a.RegisterAsync("A", 1, 1, 1, 1);
        await b.RegisterAsync("B", 2, 2, 2, 2);

        await a.SendAsync("JOIN #GSP!nwn");
        await a.ExpectAsync("366");
        await b.SendAsync("JOIN #GSP!nwn");
        await b.ExpectAsync("366");

        await a.SendAsync(@"SETCHANKEY #GSP!nwn :\b_motd\hi\note\x");
        Assert.Equal(["B", "#GSP!nwn", "BCAST", @"\b_motd\hi"], (await b.ExpectAsync("704")).Parameters);

        await b.SendAsync(@"GETCHANKEY #GSP!nwn 007 0 :\note\b_motd");
        Assert.Equal(["B", "#GSP!nwn", "007", @"\x\hi"], (await b.ExpectAsync("704")).Parameters);

        await b.SendAsync("PRIVMSG #GSP!nwn :hello");
        Assert.Equal(["#GSP!nwn", "hello"], (await a.ExpectAsync("PRIVMSG")).Parameters);

        await b.SendAsync("QUIT :bye");
        var quit = await a.ExpectAsync("QUIT");
        Assert.StartsWith("B!", quit.Prefix);
        await WaitForAsync(() => _server.MemberCount("#GSP!nwn") == 1);
    }

    [Fact]
    public async Task Login_ChecksGameSpyAccounts()
    {
        _accounts.Create("a@example.com", "Alpha", "alpha", GpCrypto.Md5Hex("pw"), 0, out var profile);

        await using var good = await PeerchatClient.ConnectAsync(_server, Game, SecretKey);
        await good.SendAsync($"LOGIN 0 alpha {GpCrypto.Md5Hex("pw")}");
        Assert.Equal(["*", profile!.UserId.ToString(), profile.Id.ToString()], (await good.ExpectAsync("707")).Parameters);

        await good.SendAsync("USRIP");
        await good.ExpectAsync("302");
        await good.SendAsync($"USER {PeerchatClient.UserFor(1, 2, 3, 4)} 127.0.0.1 peerchat.gamespy.com :x");
        await good.SendAsync("NICK *");
        Assert.Equal("alpha", (await good.ExpectAsync("001"))[0]);

        await using var bad = await PeerchatClient.ConnectAsync(_server, Game, SecretKey);
        await bad.SendAsync($"LOGIN 0 * {GpCrypto.Md5Hex("wrong")} :Alpha@a@example.com");
        await bad.ExpectAsync("708");
    }

    [Fact]
    public async Task NickRules_AreEnforced()
    {
        await using var a = await PeerchatClient.ConnectAsync(_server, Game, SecretKey);
        await using var b = await PeerchatClient.ConnectAsync(_server, Game, SecretKey);
        await a.RegisterAsync("Taken", 1, 1, 1, 1);

        await b.SendAsync("NICK Taken");
        Assert.Equal(["*", "Taken", "Nickname is already in use"], (await b.ExpectAsync("433")).Parameters);

        await b.SendAsync("NICK #bad");
        await b.ExpectAsync("432");
        Assert.False(PeerchatServer.ValidNick(new string('a', 21)));
    }

    [Fact]
    public async Task GroupRooms_AreListedWithWaitingAndHostCounts()
    {
        await using var a = await PeerchatClient.ConnectAsync(_server, Game, SecretKey);
        await a.RegisterAsync("A", 1, 1, 1, 1);
        await a.SendAsync("JOIN #GPG!42");
        await a.ExpectAsync("366");

        var registry = new InMemoryServerRegistry(TimeProvider.System);
        registry.Upsert(GameServerRecord.Create("gamespy", Game, IPEndPoint.Parse("198.51.100.1:5121"), ServerSource.Local, null, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5),
            new Dictionary<string, string> { ["groupid"] = "42", ["numplayers"] = "3", ["gamemode"] = "openstaging" }));

        var options = new GameSpyOptions { GroupRooms = [new GroupRoom { Game = "NWN", Id = 42, Name = "Main", MaxWaiting = 50 }] };
        var group = GroupRooms.ToRecord(Assert.Single(GroupRooms.For(options, Game)), Game, 5121, registry, _server);

        Assert.Equal(IPAddress.Parse("0.0.0.42"), group.EndPoint.Address);
        Assert.Equal("Main", group.Properties["hostname"]);
        Assert.Equal("1", group.Properties["numwaiting"]);
        Assert.Equal("50", group.Properties["maxwaiting"]);
        Assert.Equal("1", group.Properties["numservers"]);
        Assert.Equal("3", group.Properties["numplayers"]);

        // Through the wire format, as the Peer SDK reads it.
        var request = new SbProtocol.ListRequest
        {
            ForGame = Game, FromGame = Game, Challenge = new byte[8], Options = SbProtocol.SendGroups,
            Fields = ["hostname", "numwaiting", "maxwaiting", "numservers", "numplayers"],
        };
        var listed = Assert.Single(SbProtocol.ParseListResponse(SbProtocol.BuildListResponse([127, 0, 0, 1], 5121, request, [group])).Servers);
        Assert.Equal(IPAddress.Parse("0.0.0.42"), listed.EndPoint.Address);
        Assert.Equal("Main", listed.Fields["hostname"]);
        Assert.Equal("1", listed.Fields["numwaiting"]);

        // Without configuration each game gets one lobby of its own.
        var fallback = Assert.Single(GroupRooms.For(new GameSpyOptions(), "othergame"));
        Assert.Equal(GroupRooms.DefaultId("othergame"), fallback.Id);
        Assert.NotEqual(GroupRooms.DefaultId("nwn"), fallback.Id);
        Assert.Empty(GroupRooms.For(new GameSpyOptions { DefaultGroupRoom = false }, "othergame"));
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(20);

        Assert.True(condition());
    }

    /// <summary>The client side of Peerchat as the Chat SDK speaks it, encryption included.</summary>
    internal sealed class PeerchatClient : IAsyncDisposable
    {
        private readonly TcpClient _tcp;
        private readonly PeerchatCipher _out;
        private readonly PeerchatCipher _in;
        private readonly byte[] _buffer = new byte[4096];
        private readonly List<byte> _line = [];
        private readonly Queue<IrcLine> _pending = new();

        private PeerchatClient(TcpClient tcp, PeerchatCipher send, PeerchatCipher receive)
        {
            _tcp = tcp;
            _out = send;
            _in = receive;
        }

        /// <summary><c>X&lt;encoded ip&gt;X|profileid</c>, the Peer SDK's USER name.</summary>
        public static string UserFor(byte a, byte b, byte c, byte d, int profileId = 0)
        {
            const string alphabet = "aFl4uOD9sfWq1vGp";
            var value = (uint)(a | b << 8 | c << 16 | d << 24) ^ 0xC3801DC7;
            return "X" + string.Concat(value.ToString("x8").Select(h => alphabet[Convert.ToInt32(h.ToString(), 16)])) + $"X|{profileId}";
        }

        public static async Task<PeerchatClient> ConnectAsync(PeerchatServer server, string game, string secretKey)
        {
            var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, server.LocalEndPoint!.Port);
            var stream = tcp.GetStream();
            await stream.WriteAsync(GameSpyText.Encoding.GetBytes($"CRYPT des 1 {game}\r\n"));

            // The 705 comes in the clear, so read it a byte at a time and don't eat anything after it.
            var plain = new List<byte>();
            var one = new byte[1];

            while (plain.Count == 0 || plain[^1] != '\n')
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                Assert.Equal(1, await stream.ReadAsync(one, timeout.Token));
                plain.Add(one[0]);
            }

            var reply = IrcLine.Parse(GameSpyText.Encoding.GetString([.. plain]));
            Assert.Equal("705", reply.Command);
            Assert.Equal(3, reply.Count);

            return new PeerchatClient(tcp, new PeerchatCipher(reply[1], secretKey), new PeerchatCipher(reply[2], secretKey));
        }

        public async Task SendAsync(string line)
        {
            var data = GameSpyText.Encoding.GetBytes(line + "\r\n");
            _out.Apply(data);
            await _tcp.GetStream().WriteAsync(data);
        }

        public async Task RegisterAsync(string nick, byte a, byte b, byte c, byte d, int profileId = 0)
        {
            await SendAsync($"USER {UserFor(a, b, c, d, profileId)} 127.0.0.1 peerchat.gamespy.com :0123456789abcdef");
            await SendAsync($"NICK {nick}");
            Assert.Equal(nick, (await ExpectAsync("001"))[0]);
            await ExpectAsync("376");
        }

        /// <summary>Reads lines until one with <paramref name="command"/>, skipping others.</summary>
        public async Task<IrcLine> ExpectAsync(string command)
        {
            while (true)
            {
                var line = await ReadAsync();

                if (line.Command == command)
                    return line;
            }
        }

        private async Task<IrcLine> ReadAsync()
        {
            while (_pending.Count == 0)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var read = await _tcp.GetStream().ReadAsync(_buffer, timeout.Token);
                Assert.NotEqual(0, read);

                for (var i = 0; i < read; i++)
                {
                    var b = _in.Apply(_buffer[i]);

                    if (b == '\n')
                    {
                        _pending.Enqueue(IrcLine.Parse(GameSpyText.Encoding.GetString([.. _line])));
                        _line.Clear();
                    }
                    else
                    {
                        _line.Add(b);
                    }
                }
            }

            return _pending.Dequeue();
        }

        public ValueTask DisposeAsync()
        {
            _tcp.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
