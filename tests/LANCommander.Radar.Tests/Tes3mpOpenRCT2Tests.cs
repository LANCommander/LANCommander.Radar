using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.OpenRCT2;
using LANCommander.Radar.Protocols.Tes3mp;

namespace LANCommander.Radar.Tests;

/// <summary>Captured from master.tes3mp.com on 2026-12-15.</summary>
internal static class Tes3mpPackets
{
    /// <summary>
    /// An <c>ID_MASTER_QUERY</c> answer cut down to one server (the count patched to 1, the address
    /// replaced by 203.0.113.7). Its rules hold compressed strings and doubles at odd bit offsets.
    /// </summary>
    public const string OneServerBase64 =
        "hgAAAAEACzIwMy4wLjExMy437xMAAAAbAApDb21taXRIYXNocwAAADwq/O75fqulR1E+X860KuiABQBiZWRSZXN0aW5ncwAAABA0pRSHAAOAY29uc29sZXMAAAAYFF9pSikOAAoAZGVhdGhQZW5hbHR5SmFpbERheXN2QBQAAAAAAAAACmRpZmZpY3VsdHl2AAAAAAAAAAAAG2VuYWJsZVBsYWNlZE9iamVjdENvbGxpc2lvbnMAAAAMHNLYAAgAZW5mb3JjZURhdGFGaWxlc3MAAAAMXlYVgAgAZW5mb3JjZWRMb2dMZXZlbHa/8AAAAAAAAAAIZ2FtZW1vZGVzAAAAFBnBzLlagAkAaWdub3JlU2NyaXB0RXJyb3JzcwAAAAwc0tgABQBtYXhQbGF5ZXJzdkBQAAAAAAAAAARuYW1lcwAAACQ+IXsd8MW8NSqAAoBwYXNzd3YAAAAAAAAAAAAQcGh5c2ljc0ZyYW1lcmF0ZXZATgAAAAAAAAAHcGxheWVyc3YAAAAAAAAAAAALcmVzcGF3bkNlbGxzAAAAYBBsjd/VooMo0vvGUIeM+pZQ9ZNL2NFJBQAFgHNoYXJlQm91bnR5cwAAAAwc0tgACoBzaGFyZUZhY3Rpb25FeHB1bHNpb25zAAAADBzS2AAIgHNoYXJlRmFjdGlvblJhbmtzcwAAAAxeVhWACwBzaGFyZUZhY3Rpb25SZXB1dGF0aW9ucwAAAAxeVhWABgBzaGFyZUpvdXJuYWxzAAAADF5WFYAJgHNoYXJlTWFwRXhwbG9yYXRpb25zAAAADBzS2AAHgHNoYXJlUmVwdXRhdGlvbnMAAAAMXlYVgAWAc2hhcmVUb3BpY3NzAAAADF5WFYADgHZlcnNpb25zAAAAGFRPTu9OqoADgHdhaXRpbmdzAAAAEDSlFIcACIB3aWxkZXJuZXNzUmVzdGluZ3MAAAAQNKUUhwAAAAAAAAABgAaATW9ycm93aW5kLmVzbXtq9bkADFRyaWJ1bmFsLmVzbfSB8zQADUJsb29kbW9vbi5lc21D3SEy";

    /// <summary>A list built with the writer: one server with players and a server-defined rule, one without an address family we keep.</summary>
    public static byte[] Built()
    {
        var w = new RakNetBitWriter();
        w.WriteByte(Tes3mpUpstreamClient.MasterQuery);
        w.WriteInt32(2);

        w.WriteString("198.51.100.4");
        w.WriteUInt16(25565);
        w.WriteInt32(4);
        w.WriteString("name");
        w.WriteByte((byte)'s');
        w.WriteCompressedString("Balmora Nights {x}");
        w.WriteString("players");
        w.WriteByte((byte)'v');
        w.WriteDouble(2);
        w.WriteString("passw");
        w.WriteByte((byte)'v');
        w.WriteDouble(1);
        w.WriteString("motd");
        w.WriteByte((byte)'s');
        w.WriteCompressedString("");
        w.WriteInt32(2);
        w.WriteString("Nerevar");
        w.WriteString("Fargoth");
        w.WriteInt32(1);
        w.WriteString("Morrowind.esm");
        w.WriteUInt32(0x7B6AF5B9);

        w.WriteString("not an address");
        w.WriteUInt16(25565);
        w.WriteInt32(0);
        w.WriteInt32(0);
        w.WriteInt32(0);

        return w.ToArray();
    }
}

public class Tes3mpTests
{
    [Fact]
    public void Parses_a_captured_master_answer()
    {
        var servers = Tes3mpUpstreamClient.Parse(Convert.FromBase64String(Tes3mpPackets.OneServerBase64), "tes3mp");

        var server = Assert.Single(servers);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("203.0.113.7"), 61203), server.EndPoint);
        Assert.Equal("tes3mp", server.Game);

        var p = server.Properties!;
        Assert.Equal("House Hanshaw", p["hostname"]);
        Assert.Equal("0.8.1", p["version"]);
        Assert.Equal("Default", p["gamemode"]);
        Assert.Equal("0", p["numplayers"]);
        Assert.Equal("64", p["maxplayers"]);
        Assert.Equal("0", p["password"]);
        Assert.Equal("nearest Imperial shrine or Tribunal temple", p["respawnCell"]);
        Assert.Equal("-1", p["enforcedLogLevel"]);
        Assert.Equal("68954091c5", p["CommitHash"]);
        Assert.Equal("Morrowind.esm | Tribunal.esm | Bloodmoon.esm", p["plugins"]);
        Assert.Equal("7B6AF5B9 | F481F334 | 43DD2132", p["pluginhashes"]);
    }

    [Fact]
    public void Parses_players_and_skips_entries_without_an_IPv4_address()
    {
        var servers = Tes3mpUpstreamClient.Parse(Tes3mpPackets.Built(), "tes3mp");

        var server = Assert.Single(servers);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("198.51.100.4"), 25565), server.EndPoint);
        Assert.Equal("Balmora Nights {x}", server.Properties!["hostname"]);
        Assert.Equal("2", server.Properties["numplayers"]);
        Assert.Equal("1", server.Properties["password"]);
        Assert.Equal("", server.Properties["motd"]);
        Assert.Equal("Nerevar", server.Properties["player_0"]);
        Assert.Equal("Fargoth", server.Properties["player_1"]);
        Assert.Equal("Morrowind.esm", server.Properties["plugins"]);
    }

    [Fact]
    public void Rejects_other_messages()
    {
        Assert.Throws<InvalidDataException>(() => Tes3mpUpstreamClient.Parse([0x87, 0, 0, 0, 0], "tes3mp"));
    }

    [Theory]
    [InlineData(0u, "F0")]               // three zero low bytes, then a 4-bit high nibble
    [InlineData(85u, "0000002A80")]       // low byte not zero: a 0 bit and all four bytes
    [InlineData(0x1200u, "80000480")]     // one zero low byte, then the other three
    public void Compressed_numbers_match_RakNet(uint value, string hex)
    {
        var w = new RakNetBitWriter();
        w.WriteCompressedUInt32(value);
        Assert.Equal(hex, Convert.ToHexString(w.ToArray()));
        Assert.Equal(value, new RakNetBitReader(w.ToArray()).ReadCompressedUInt32());
    }

    [Fact]
    public void Huffman_round_trips_every_byte()
    {
        var text = new string(Enumerable.Range(1, 255).Select(i => (char)i).ToArray());
        var w = new RakNetBitWriter();
        w.WriteBit(true); // start mid-byte
        w.WriteCompressedString(text);

        var r = new RakNetBitReader(w.ToArray());
        Assert.True(r.ReadBit());
        Assert.Equal(text, r.ReadCompressedString());
    }

    [Fact]
    public void Frames_join_split_messages_and_drop_resent_parts()
    {
        var splits = new Dictionary<ushort, byte[]?[]>();
        var seen = new HashSet<uint>();

        Assert.Empty(RakNetClient.Frames(FakeRakNetMaster.SplitFrame([1, 2], 7, 0, 2, 0), splits, seen));
        Assert.Empty(RakNetClient.Frames(FakeRakNetMaster.SplitFrame([1, 2], 7, 0, 2, 0), splits, seen));

        var messages = RakNetClient.Frames([.. FakeRakNetMaster.SplitFrame([3], 8, 1, 2, 0), .. FakeRakNetMaster.Frame([9], 9)], splits, seen);

        Assert.Equal(2, messages.Count);
        Assert.Equal(new byte[] { 1, 2, 3 }, messages[0]);
        Assert.Equal(new byte[] { 9 }, messages[1]);
        Assert.Empty(splits);
    }

    [Fact]
    public async Task Fetches_from_a_RakNet_master()
    {
        await using var master = new FakeRakNetMaster(Tes3mpPackets.Built());
        var client = new Tes3mpUpstreamClient();

        var servers = await client.FetchAsync(
            new UpstreamDefinition { Host = "127.0.0.1", Port = master.Port, Games = ["tes3mp"] }, "tes3mp",
            new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);

        Assert.Equal("Balmora Nights {x}", Assert.Single(servers).Properties!["hostname"]);
        Assert.Equal("12345", master.Password);
        Assert.True(master.Acked > 0);
    }
}

/// <summary>
/// A RakNet peer that does the master's half of a TES3MP list request: the offline handshake,
/// accepting the connection (checking nothing but the message IDs) and answering
/// <c>ID_MASTER_QUERY</c> in three split parts, the first sent twice.
/// </summary>
internal sealed class FakeRakNetMaster : IAsyncDisposable
{
    private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly byte[] _answer;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private uint _datagram;
    private uint _reliable;

    public FakeRakNetMaster(byte[] answer)
    {
        _answer = answer;
        _loop = RunAsync();
    }

    public int Port => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;

    public string? Password { get; private set; }

    public int Acked { get; private set; }

    private async Task RunAsync()
    {
        var splits = new Dictionary<ushort, byte[]?[]>();
        var seen = new HashSet<uint>();

        while (!_stop.IsCancellationRequested)
        {
            UdpReceiveResult received;

            try
            {
                received = await _udp.ReceiveAsync(_stop.Token);
            }
            catch (Exception)
            {
                return;
            }

            var packet = received.Buffer;
            var from = received.RemoteEndPoint;

            switch (packet[0])
            {
                case RakNetClient.OpenConnectionRequest1:
                    await Send(from, [RakNetClient.OpenConnectionReply1, .. RakNetClient.OfflineMagic, .. new byte[8], 0, 0x05, 0x78]);
                    continue;
                case RakNetClient.OpenConnectionRequest2:
                    await Send(from, [RakNetClient.OpenConnectionReply2, .. RakNetClient.OfflineMagic, .. new byte[8], .. RakNetClient.Address(from), 0x05, 0x78, 0]);
                    continue;
                case 0xC0:
                    Acked++;
                    continue;
            }

            if ((packet[0] & 0xC0) != 0x80)
                continue;

            foreach (var message in RakNetClient.Frames(packet[4..], splits, seen))
            {
                if (message[0] == RakNetClient.ConnectionRequest)
                {
                    // id, GUID, time, security byte, then the password
                    Password = System.Text.Encoding.ASCII.GetString(message, 18, message.Length - 18);
                    await Send(from, Datagram(Frame([RakNetClient.ConnectionRequestAccepted, .. new byte[20]], _reliable++)));
                }
                else if (message[0] == Tes3mpUpstreamClient.MasterQuery)
                {
                    var third = _answer.Length / 3;
                    byte[][] parts = [_answer[..third], _answer[third..(2 * third)], _answer[(2 * third)..]];
                    var first = _reliable;
                    _reliable += 3;

                    await Send(from, Datagram(SplitFrame(parts[0], first, 0, 3, 5)));
                    await Send(from, Datagram(SplitFrame(parts[0], first, 0, 3, 5)));
                    await Send(from, Datagram(SplitFrame(parts[2], first + 2, 2, 3, 5)));
                    await Send(from, Datagram(SplitFrame(parts[1], first + 1, 1, 3, 5)));
                }
            }
        }
    }

    private Task Send(IPEndPoint to, byte[] packet) => _udp.SendAsync(packet, to, _stop.Token).AsTask();

    private byte[] Datagram(byte[] frames) => [0x84, .. RakNetClient.UInt24(_datagram++), .. frames];

    /// <summary>A reliable frame.</summary>
    public static byte[] Frame(byte[] data, uint reliableIndex)
    {
        var length = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)(data.Length * 8));
        return [2 << 5, .. length, .. RakNetClient.UInt24(reliableIndex), .. data];
    }

    /// <summary>A reliable ordered (channel 0) part of a split message, as the master sends its list.</summary>
    public static byte[] SplitFrame(byte[] data, uint reliableIndex, uint index, uint count, ushort id)
    {
        var header = new byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(header, (ushort)(data.Length * 8));
        var split = new byte[10];
        BinaryPrimitives.WriteUInt32BigEndian(split, count);
        BinaryPrimitives.WriteUInt16BigEndian(split.AsSpan(4), id);
        BinaryPrimitives.WriteUInt32BigEndian(split.AsSpan(6), index);
        return [(3 << 5) | 0x10, header[0], header[1], .. RakNetClient.UInt24(reliableIndex), .. RakNetClient.UInt24(0), 0, .. split, .. data];
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _udp.Dispose();

        try
        {
            await _loop;
        }
        catch (OperationCanceledException)
        {
        }
    }
}

public class OpenRCT2Tests
{
    private const string List = """
        {"servers":[
          {"ip":{"v4":["198.51.100.9"],"v6":[]},"port":11753,"version":"0.5.8-0","requiresPassword":true,"players":3,"maxPlayers":16,
           "name":"{YELLOW}Coaster {TOPAZ}Club","description":"Rides {NEWLINE}all day","provider":{"name":"Ada","email":"","website":"example.org"},
           "gameInfo":{"mapSize":{"x":256,"y":200},"day":10584,"month":121,"guests":2457,"parkValue":2331370,"cash":0}},
          {"ip":{"v4":[],"v6":["2001:db8::1"]},"port":11753,"name":"IPv6 only"},
          {"ip":{"v4":["198.51.100.10"]},"name":"No port"},
          {"ip":{"v4":["198.51.100.9"],"v6":[]},"port":11753,"name":"Duplicate"}
        ]}
        """;

    [Fact]
    public void Parses_the_master_list()
    {
        var server = Assert.Single(OpenRCT2UpstreamClient.Parse(List, "openrct2"));

        Assert.Equal(new IPEndPoint(IPAddress.Parse("198.51.100.9"), 11753), server.EndPoint);
        var p = server.Properties!;
        Assert.Equal("Coaster Club", p["hostname"]);
        Assert.Equal("Rides all day", p["description"]);
        Assert.Equal("3", p["numplayers"]);
        Assert.Equal("16", p["maxplayers"]);
        Assert.Equal("1", p["password"]);
        Assert.Equal("0.5.8-0", p["version"]);
        Assert.Equal("Ada", p["provider"]);
        Assert.Equal("example.org", p["website"]);
        Assert.Equal("256x200", p["mapsize"]);
        Assert.Equal("2457", p["guests"]);
        Assert.False(p.ContainsKey("email"));
    }

    [Fact]
    public void Rejects_an_answer_without_a_list()
    {
        Assert.Throws<InvalidDataException>(() => OpenRCT2UpstreamClient.Parse("""{"status":500}""", "openrct2"));
    }

    [Fact]
    public async Task Asks_for_JSON()
    {
        var handler = new RecordingHandler(List);
        var client = new OpenRCT2UpstreamClient(new HttpClient(handler));

        var servers = await client.FetchAsync(new UpstreamDefinition { Host = "servers.openrct2.io", Port = 443 }, "openrct2", CancellationToken.None);

        Assert.Single(servers);
        Assert.Equal("https://servers.openrct2.io/", handler.Request!.RequestUri!.ToString());
        Assert.Contains(handler.Request.Headers.Accept, a => a.MediaType == "application/json");
    }

    private sealed class RecordingHandler(string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
