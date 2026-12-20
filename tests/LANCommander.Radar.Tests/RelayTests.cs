using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using LANCommander.Interposer.Relay;
using LANCommander.Interposer.Relay.Protocol;
using LANCommander.Radar.Relay;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Tests;

public class RelayTicketTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void IssuedTicket_Validates_UnderTheIssuersPublicKey()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var id = Guid.NewGuid();
        var ticket = RelayTickets.Issue(new RelayTicket(id, "pat", "game-1", Now.AddHours(1)), key);

        Assert.StartsWith("v2.", ticket);

        using var publicKey = RelayTickets.ImportPublicKey(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()))!;
        var valid = RelayTickets.Validate(ticket, publicKey, Now);

        Assert.Equal(new RelayTicket(id, "pat", "game-1", Now.AddHours(1)), valid);
    }

    [Fact]
    public void Ticket_IsRefused_WhenExpired_Altered_OrSignedByAnotherKey()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var ticket = RelayTickets.Issue(new RelayTicket(null, "pat", "game-1", Now.AddHours(1)), key);

        Assert.Null(RelayTickets.Validate(ticket, key, Now.AddHours(2)));
        Assert.Null(RelayTickets.Validate(ticket, other, Now));

        var parts = ticket.Split('.');
        var forged = RelayTickets.Issue(new RelayTicket(null, "pat", "game-2", Now.AddHours(1)), other).Split('.')[1];
        Assert.Null(RelayTickets.Validate($"v2.{forged}.{parts[2]}", key, Now));

        // The Relay plugin's own HMAC tickets aren't for third parties.
        Assert.Null(RelayTickets.Validate($"v1.{parts[1]}.{parts[2]}", key, Now));
    }

    [Fact]
    public void ImportPublicKey_RefusesWhatIsntAP256Key()
    {
        Assert.Null(RelayTickets.ImportPublicKey("not base64"));
        Assert.Null(RelayTickets.ImportPublicKey(""));

        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        Assert.Null(RelayTickets.ImportPublicKey(Convert.ToBase64String(p384.ExportSubjectPublicKeyInfo())));
    }
}

public class RelayAuthenticatorTests
{
    private static readonly IPEndPoint Player = new(IPAddress.Parse("198.51.100.7"), 50000);

    private readonly ManualTimeProvider _time = new();
    private RelayOptions _options = new();

    private RadarRelayAuthenticator Authenticator() => new(() => _options, _time);

    private static RelayAuthenticationRequest Hello(string network = "friday", string ticket = "", IPEndPoint? from = null) =>
        new(network, ticket, "PAT", from ?? Player);

    [Fact]
    public void Open_AdmitsAnyNamedNetwork()
    {
        var result = Authenticator().Authenticate(Hello());

        Assert.True(result.Allowed);
        Assert.Equal("friday", result.Network);
        Assert.Equal(new RelayMember(null, null), result.State);

        Assert.False(Authenticator().Authenticate(Hello(network: " ")).Allowed);
        Assert.False(Authenticator().Authenticate(Hello(network: new string('x', 65))).Allowed);
        Assert.False(Authenticator().Authenticate(Hello(network: "a\u0001b")).Allowed);
    }

    [Fact]
    public void Password_NeedsTheTicketToMatch()
    {
        _options = new RelayOptions { Access = RelayAccess.Password, Password = "letmein" };

        Assert.False(Authenticator().Authenticate(Hello()).Allowed);
        Assert.False(Authenticator().Authenticate(Hello(ticket: "letmeout")).Allowed);
        Assert.True(Authenticator().Authenticate(Hello(ticket: "letmein")).Allowed);
    }

    [Fact]
    public void TrustedIssuersTicket_PlacesTheGame_InItsPrefixedNetwork()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        _options = new RelayOptions
        {
            Access = RelayAccess.TrustedIssuers,
            TrustedIssuers = [new RelayIssuer { Name = "LAN party", PublicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()), NetworkPrefix = "party:" }],
        };

        var ticket = RelayTickets.Issue(new RelayTicket(null, "pat", "0123abcd", _time.GetUtcNow().AddHours(24)), key);
        var result = Authenticator().Authenticate(Hello(network: "anything", ticket: ticket));

        Assert.True(result.Allowed);
        Assert.Equal("party:0123abcd", result.Network);
        Assert.Equal(new RelayMember("LAN party", "pat"), result.State);

        Assert.False(Authenticator().Authenticate(Hello()).Allowed);

        // A trusted ticket also gets in under the other access settings.
        _options.Access = RelayAccess.Password;
        _options.Password = "letmein";
        Assert.True(Authenticator().Authenticate(Hello(ticket: ticket)).Allowed);

        _time.Advance(TimeSpan.FromHours(25));
        Assert.False(Authenticator().Authenticate(Hello(ticket: ticket)).Allowed);
    }

    [Fact]
    public void TrustedIssuer_CanRaiseItsPlayersBandwidth()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var issuer = new RelayIssuer { Name = "LAN party", PublicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()) };
        _options = new RelayOptions { TrustedIssuers = [issuer] };
        var ticket = RelayTickets.Issue(new RelayTicket(null, "pat", "0123abcd", _time.GetUtcNow().AddHours(1)), key);

        // 0 leaves the node's per-game limit in place; anonymous players always get it.
        Assert.Null(Authenticator().Authenticate(Hello(ticket: ticket)).MaxBytesPerSecond);
        Assert.Null(Authenticator().Authenticate(Hello()).MaxBytesPerSecond);

        issuer.MaxKilobytesPerSecond = 4096;
        Assert.Equal(4096 * 1024L, Authenticator().Authenticate(Hello(ticket: ticket)).MaxBytesPerSecond);
    }
}

/// <summary>The relay hosted on a real port, spoken to with the Interposer's wire protocol.</summary>
public class RadarRelayTests
{
    private sealed class Monitor(RelayOptions value) : IOptionsMonitor<RelayOptions>
    {
        private Action<RelayOptions, string?>? _listener;

        public RelayOptions CurrentValue { get; private set; } = value;

        public RelayOptions Get(string? name) => CurrentValue;

        public IDisposable OnChange(Action<RelayOptions, string?> listener)
        {
            _listener = listener;
            return new Unsubscribe();
        }

        public void Set(RelayOptions value)
        {
            CurrentValue = value;
            _listener?.Invoke(value, null);
        }

        private sealed class Unsubscribe : IDisposable
        {
            public void Dispose() { }
        }
    }

    private static RadarRelay Create(Monitor options) =>
        new(options, TimeProvider.System, NullLogger<RadarRelay>.Instance, NullLogger<RelayServer>.Instance);

    [Fact]
    public async Task StaysOff_UntilTurnedOn()
    {
        var options = new Monitor(new RelayOptions { Port = 0 });
        var relay = Create(options);
        await relay.StartAsync(CancellationToken.None);

        try
        {
            await relay.ApplyAsync(CancellationToken.None);
            Assert.Equal(RelayState.Stopped, relay.State);
            Assert.Null(relay.TcpEndPoint);

            options.Set(new RelayOptions { Enabled = true, Port = 0 });
            await WaitForAsync(() => relay.State == RelayState.Running);
            Assert.NotNull(relay.TcpEndPoint);
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task GamesInOneNetwork_SeeEachOther_AndAWrongPasswordIsRefused()
    {
        var options = new Monitor(new RelayOptions { Enabled = true, Port = 0, Udp = false, Access = RelayAccess.Password, Password = "letmein" });
        var relay = Create(options);
        await relay.StartAsync(CancellationToken.None);

        try
        {
            await WaitForAsync(() => relay.State == RelayState.Running);
            var port = relay.TcpEndPoint!.Port;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            using var refused = await ConnectAsync(port, "friday", "wrong", "MALLORY", cts.Token);
            var reject = await ReadFrameAsync(refused, cts.Token);
            Assert.Equal((byte)FrameType.Reject, reject.Type);
            Assert.Equal((byte)RejectCode.Unauthorized, reject.Body[0]);

            using var alice = await ConnectAsync(port, "friday", "letmein", "ALICE", cts.Token);
            Assert.Equal((byte)FrameType.Welcome, (await ReadFrameAsync(alice, cts.Token)).Type);

            using var bob = await ConnectAsync(port, "friday", "letmein", "BOB", cts.Token);
            Assert.Equal((byte)FrameType.Welcome, (await ReadFrameAsync(bob, cts.Token)).Type);

            // Alice hears that Bob joined, under his name.
            while (true)
            {
                var frame = await ReadFrameAsync(alice, cts.Token);

                if (frame.Type != (byte)FrameType.PeerJoined)
                    continue;

                var nameLength = BinaryPrimitives.ReadUInt16BigEndian(frame.Body.AsSpan(8));
                Assert.Equal("BOB", Encoding.UTF8.GetString(frame.Body, 10, nameLength));
                break;
            }

            await WaitForAsync(() => relay.GetClients().Count == 2);
            Assert.Single(relay.GetNetworks());
            Assert.Equal(1, relay.GetStatistics().Refusals[RejectCode.Unauthorized]);
            Assert.Contains(relay.GetActivity(), a => a.Message.Contains("Refused MALLORY"));
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AKickedGame_IsToldWhy()
    {
        var options = new Monitor(new RelayOptions { Enabled = true, Port = 0, Udp = false });
        var relay = Create(options);
        await relay.StartAsync(CancellationToken.None);

        try
        {
            await WaitForAsync(() => relay.State == RelayState.Running);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            using var alice = await ConnectAsync(relay.TcpEndPoint!.Port, "friday", "", "ALICE", cts.Token);
            Assert.Equal((byte)FrameType.Welcome, (await ReadFrameAsync(alice, cts.Token)).Type);
            await WaitForAsync(() => relay.GetClients().Count == 1);

            Assert.True(relay.Kick(relay.GetClients()[0].ClientId));

            // A Reject, which the game takes as final, rather than a dropped connection it would retry.
            var reject = await ReadUntilAsync(alice, FrameType.Reject, cts.Token);
            Assert.Equal((byte)RejectCode.Kicked, reject[0]);
            Assert.Contains(RadarRelay.KickMessage, Encoding.UTF8.GetString(reject, 3, reject.Length - 3));

            await WaitForAsync(() => relay.GetClients().Count == 0);
            Assert.Equal(1, relay.GetStatistics().Kicks);
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Limits_ChangeWithoutRestarting()
    {
        var options = new Monitor(new RelayOptions { Enabled = true, Port = 0, Udp = false, MaxClientsPerAddress = 1 });
        var relay = Create(options);
        await relay.StartAsync(CancellationToken.None);

        try
        {
            await WaitForAsync(() => relay.State == RelayState.Running);
            var port = relay.TcpEndPoint!.Port;
            var started = relay.StartedOn;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            using var alice = await ConnectAsync(port, "friday", "", "ALICE", cts.Token);
            Assert.Equal((byte)FrameType.Welcome, (await ReadFrameAsync(alice, cts.Token)).Type);

            // Everyone here comes from loopback, so the second game is one too many.
            using var bob = await ConnectAsync(port, "friday", "", "BOB", cts.Token);
            var reject = await ReadFrameAsync(bob, cts.Token);
            Assert.Equal((byte)FrameType.Reject, reject.Type);
            Assert.Equal((byte)RejectCode.AddressLimit, reject.Body[0]);

            options.Set(new RelayOptions { Enabled = true, Port = 0, Udp = false, MaxClientsPerAddress = 2 });
            await relay.ApplyAsync(CancellationToken.None);

            using var carol = await ConnectAsync(port, "friday", "", "CAROL", cts.Token);
            Assert.Equal((byte)FrameType.Welcome, (await ReadFrameAsync(carol, cts.Token)).Type);

            // Same server, same port, and Alice still connected.
            Assert.Equal(started, relay.StartedOn);
            await WaitForAsync(() => relay.GetClients().Count == 2);
            Assert.Equal(1, relay.GetStatistics().Refusals[RejectCode.AddressLimit]);
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>Reads frames until one of <paramref name="type"/>, and returns its body.</summary>
    private static async Task<byte[]> ReadUntilAsync(Socket socket, FrameType type, CancellationToken cancellationToken)
    {
        while (true)
        {
            var frame = await ReadFrameAsync(socket, cancellationToken);

            if (frame.Type == (byte)type)
                return frame.Body;
        }
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        while (!condition())
            await Task.Delay(25, cts.Token);
    }

    /// <summary>Connects and sends a Hello: u8 version, str network, str ticket, str player, u32 requested address.</summary>
    private static async Task<Socket> ConnectAsync(int port, string network, string ticket, string player, CancellationToken cancellationToken)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), cancellationToken);

        var body = new List<byte> { RelayProtocol.Version };
        Str(body, network);
        Str(body, ticket);
        Str(body, player);
        body.AddRange(new byte[4]);

        var frame = new byte[3 + body.Count];
        BinaryPrimitives.WriteUInt16BigEndian(frame, (ushort)(body.Count + 1));
        frame[2] = (byte)FrameType.Hello;
        body.CopyTo(frame, 3);
        await socket.SendAsync(frame, SocketFlags.None, cancellationToken);
        return socket;

        static void Str(List<byte> to, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            to.Add((byte)(bytes.Length >> 8));
            to.Add((byte)bytes.Length);
            to.AddRange(bytes);
        }
    }

    private static async Task<(byte Type, byte[] Body)> ReadFrameAsync(Socket socket, CancellationToken cancellationToken)
    {
        var header = await ReadExactlyAsync(socket, 2, cancellationToken);
        var rest = await ReadExactlyAsync(socket, BinaryPrimitives.ReadUInt16BigEndian(header), cancellationToken);
        return (rest[0], rest[1..]);
    }

    private static async Task<byte[]> ReadExactlyAsync(Socket socket, int count, CancellationToken cancellationToken)
    {
        var buffer = new byte[count];
        var read = 0;

        while (read < count)
        {
            var n = await socket.ReceiveAsync(buffer.AsMemory(read), SocketFlags.None, cancellationToken);

            if (n == 0)
                throw new EndOfStreamException();

            read += n;
        }

        return buffer;
    }
}
