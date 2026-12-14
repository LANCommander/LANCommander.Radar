using System.Net;
using System.Net.Sockets;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.Quake3;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Tests;

public class Quake3ProtocolTests
{
    [Theory]
    [InlineData("getservers 68", "Quake3Arena", 68, false, false)]
    [InlineData("getservers 68 empty full", "Quake3Arena", 68, true, true)]
    [InlineData("getservers Xonotic 3 empty", "Xonotic", 3, true, false)]
    public void ParseGetServers(string command, string game, int protocol, bool empty, bool full) =>
        Assert.Equal(new Quake3Protocol.GetServersRequest(game, protocol, empty, full), Quake3Protocol.ParseGetServers(command));

    [Theory]
    [InlineData("getservers")]
    [InlineData("getservers Xonotic")]
    [InlineData("getserversExt Xonotic 3")]
    public void ParseGetServers_RejectsMalformed(string command) =>
        Assert.Null(Quake3Protocol.ParseGetServers(command));

    [Fact]
    public void GetServersResponse_SplitsAcrossPackets_AndRoundTrips()
    {
        var servers = Enumerable.Range(1, 500).Select(i => new IPEndPoint(new IPAddress([10, 0, (byte)(i / 256), (byte)(i % 256)]), 27960)).ToList();

        var packets = Quake3Protocol.BuildGetServersResponse(servers);

        Assert.True(packets.Count > 1);
        Assert.All(packets, p => Assert.True(p.Length <= Quake3Protocol.MaxPacketSize));

        var parsed = new List<IPEndPoint>();
        var eotCount = 0;

        foreach (var packet in packets)
        {
            parsed.AddRange(Quake3Protocol.ParseGetServersResponse(packet, out var eot));
            eotCount += eot ? 1 : 0;
        }

        Assert.Equal(servers, parsed);
        Assert.Equal(1, eotCount);
    }

    [Fact]
    public void Matches_AppliesEmptyAndFullFilters()
    {
        GameServerRecord Record(int clients, int max) => GameServerRecord.Create("quake3", "quake3arena", IPEndPoint.Parse("1.2.3.4:27960"), ServerSource.Local, null, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1),
            new Dictionary<string, string> { ["protocol"] = "68", ["clients"] = clients.ToString(), ["sv_maxclients"] = max.ToString() });

        var defaults = new Quake3Protocol.GetServersRequest("Quake3Arena", 68, false, false);

        Assert.False(Quake3MasterServer.Matches(Record(0, 8), defaults));
        Assert.False(Quake3MasterServer.Matches(Record(8, 8), defaults));
        Assert.True(Quake3MasterServer.Matches(Record(3, 8), defaults));
        Assert.True(Quake3MasterServer.Matches(Record(0, 8), defaults with { IncludeEmpty = true }));
        Assert.False(Quake3MasterServer.Matches(Record(3, 8), defaults with { ProtocolVersion = 71 }));
    }

    [Fact]
    public void ParseGetServers_UsesListenerDefaultGame() =>
        Assert.Equal(new Quake3Protocol.GetServersRequest("JediOutcast", 16, true, false), Quake3Protocol.ParseGetServers("getservers 16 empty", "JediOutcast"));

    [Theory]
    [InlineData(true, null, "Quake3Arena")]
    [InlineData(true, "Xonotic", "Xonotic")]
    [InlineData(false, null, "Quake3Arena")]
    [InlineData(false, "Xonotic", "Quake3Arena")]
    public void ResolveGame_HonoursAcceptGameNames(bool accept, string? sent, string expected) =>
        Assert.Equal(expected, Quake3MasterServer.ResolveGame(new Quake3Listener { Game = "Quake3Arena", AcceptGameNames = accept }, sent));

    [Fact]
    public void AllListeners_PutsMainFirst_AndDropsTakenPorts()
    {
        var options = new Quake3Options
        {
            Port = 27950,
            Listeners =
            [
                new() { Port = 28060, Game = "JediOutcast" },
                new() { Port = 27950, Game = "Clash" },
                new() { Port = 28060, Game = "Clash" },
                new() { Port = 29060, Game = "JediAcademy" },
            ],
        };

        var listeners = options.AllListeners();

        Assert.Equal([27950, 28060, 29060], listeners.Select(l => l.Port));
        Assert.Equal(["Quake3Arena", "JediOutcast", "JediAcademy"], listeners.Select(l => l.Game));
        Assert.True(listeners[0].AcceptGameNames);
        Assert.False(listeners[1].AcceptGameNames);
    }
}

public class Quake3IntegrationTests : IAsyncLifetime
{
    private readonly InMemoryServerRegistry _registry = new(TimeProvider.System);
    private Quake3MasterServer _master = null!;

    public Task InitializeAsync()
    {
        _master = new Quake3MasterServer(_registry, Opts.Catalog(), Options.Create(new Quake3Options { Port = 0 }),
            Opts.Monitor(new RadarOptions()), TimeProvider.System, NullLogger<Quake3MasterServer>.Instance);
        return _master.StartAsync(CancellationToken.None);
    }

    public Task DisposeAsync() => _master.StopAsync(CancellationToken.None);

    [Fact]
    public async Task Heartbeat_Challenge_ThenClientGetsServer()
    {
        var masterEndPoint = new IPEndPoint(IPAddress.Loopback, _master.LocalEndPoint!.Port);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var server = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var buffer = new byte[2048];

        await server.SendToAsync(Quake3Protocol.Oob("heartbeat QuakeArena-1\n"), SocketFlags.None, masterEndPoint, cts.Token);

        var received = await server.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);
        Assert.True(Quake3Protocol.TryReadOob(buffer.AsSpan(0, received.ReceivedBytes), out var getinfo));
        Assert.StartsWith("getinfo ", getinfo);
        var challenge = getinfo["getinfo ".Length..];

        await server.SendToAsync(
            Quake3Protocol.Oob($"infoResponse\n\\challenge\\{challenge}\\protocol\\68\\clients\\2\\sv_maxclients\\16\\hostname\\Arena"),
            SocketFlags.None, masterEndPoint, cts.Token);

        using var client = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        for (var attempt = 0; attempt < 50 && _registry.Count == 0; attempt++)
            await Task.Delay(20, cts.Token);

        await client.SendToAsync(Quake3Protocol.Oob("getservers 68"), SocketFlags.None, masterEndPoint, cts.Token);
        received = await client.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);

        var servers = Quake3Protocol.ParseGetServersResponse(buffer.AsSpan(0, received.ReceivedBytes), out var eot);
        Assert.True(eot);
        Assert.Equal(((IPEndPoint)server.LocalEndPoint!).Port, Assert.Single(servers).Port);
    }

    [Fact]
    public async Task InfoResponse_WithWrongChallenge_IsIgnored()
    {
        var masterEndPoint = new IPEndPoint(IPAddress.Loopback, _master.LocalEndPoint!.Port);
        using var server = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var buffer = new byte[512];

        await server.SendToAsync(Quake3Protocol.Oob("heartbeat QuakeArena-1\n"), SocketFlags.None, masterEndPoint);
        await server.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0));
        await server.SendToAsync(Quake3Protocol.Oob("infoResponse\n\\challenge\\forged\\protocol\\68\\clients\\2"), SocketFlags.None, masterEndPoint);

        await Task.Delay(200);
        Assert.Equal(0, _registry.Count);
    }
}

public class Quake3MultiPortIntegrationTests : IAsyncLifetime
{
    private readonly InMemoryServerRegistry _registry = new(TimeProvider.System);
    private Quake3MasterServer _master = null!;

    public Task InitializeAsync()
    {
        _master = new Quake3MasterServer(_registry, Opts.Catalog(),
            Options.Create(new Quake3Options { Port = 0, Listeners = [new() { Port = 0, Game = "JediOutcast" }] }),
            Opts.Monitor(new RadarOptions()), TimeProvider.System, NullLogger<Quake3MasterServer>.Instance);
        return _master.StartAsync(CancellationToken.None);
    }

    public Task DisposeAsync() => _master.StopAsync(CancellationToken.None);

    [Fact]
    public async Task GameOnlyPort_ListsServersUnderItsGame_AndKeepsThemOffTheMainPort()
    {
        Assert.Equal(2, _master.LocalEndPoints.Count);
        var mainEndPoint = new IPEndPoint(IPAddress.Loopback, _master.LocalEndPoints[0].Port);
        var jk2EndPoint = new IPEndPoint(IPAddress.Loopback, _master.LocalEndPoints[1].Port);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var server = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var buffer = new byte[2048];

        await server.SendToAsync(Quake3Protocol.Oob("heartbeat QuakeArena-1\n"), SocketFlags.None, jk2EndPoint, cts.Token);

        var received = await server.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);
        Assert.True(Quake3Protocol.TryReadOob(buffer.AsSpan(0, received.ReceivedBytes), out var getinfo));
        var challenge = getinfo["getinfo ".Length..];

        // A stray gamename shouldn't move the server out of the port's game.
        await server.SendToAsync(
            Quake3Protocol.Oob($"infoResponse\n\\challenge\\{challenge}\\gamename\\base\\protocol\\16\\clients\\2\\sv_maxclients\\16"),
            SocketFlags.None, jk2EndPoint, cts.Token);

        for (var attempt = 0; attempt < 50 && _registry.Count == 0; attempt++)
            await Task.Delay(20, cts.Token);

        var record = Assert.Single(_registry.Query(Quake3Protocol.Protocol, "JediOutcast"));
        Assert.Equal(((IPEndPoint)server.LocalEndPoint!).Port, record.EndPoint.Port);

        using var client = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        await client.SendToAsync(Quake3Protocol.Oob("getservers 16"), SocketFlags.None, jk2EndPoint, cts.Token);
        received = await client.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);
        Assert.Single(Quake3Protocol.ParseGetServersResponse(buffer.AsSpan(0, received.ReceivedBytes), out _));

        await client.SendToAsync(Quake3Protocol.Oob("getservers 16"), SocketFlags.None, mainEndPoint, cts.Token);
        received = await client.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);
        Assert.Empty(Quake3Protocol.ParseGetServersResponse(buffer.AsSpan(0, received.ReceivedBytes), out _));
    }
}

public class CallOfDutyTests : IAsyncLifetime
{
    private readonly InMemoryServerRegistry _registry = new(TimeProvider.System);
    private Quake3MasterServer _master = null!;
    private Quake3AuthorizeServer _authorize = null!;

    public async Task InitializeAsync()
    {
        var options = Options.Create(new Quake3Options
        {
            Port = 0,
            Listeners = [new() { Port = 0, Game = "CallOfDuty" }],
            AuthorizePorts = [0],
        });

        _master = new Quake3MasterServer(_registry, Opts.Catalog(), options,
            Opts.Monitor(new RadarOptions()), TimeProvider.System, NullLogger<Quake3MasterServer>.Instance);
        _authorize = new Quake3AuthorizeServer(options, NullLogger<Quake3AuthorizeServer>.Instance);

        await _master.StartAsync(CancellationToken.None);
        await _authorize.StartAsync(CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await _authorize.StopAsync(CancellationToken.None);
        await _master.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData("getIpAuthorize 123456 203.0.113.9  0", "ipAuthorize 123456 accept KEY_IS_GOOD")]
    [InlineData("getIpAuthorize -42 203.0.113.9 uo 1", "ipAuthorize -42 accept KEY_IS_GOOD")]
    [InlineData("getKeyAuthorize 0 abcdef0123456789", null)]
    [InlineData("getIpAuthorize notanumber 203.0.113.9", null)]
    [InlineData("getIpAuthorize", null)]
    public void Authorize_AcceptsServers_IgnoresClientKeys(string request, string? expected) =>
        Assert.Equal(expected, Quake3AuthorizeServer.BuildReply(request));

    [Fact]
    public void Upstream_OmitGameName_SendsBareProtocol()
    {
        Assert.Equal("getservers 6 empty full",
            Quake3UpstreamClient.BuildQuery(new UpstreamDefinition { OmitGameName = true }, "CallOfDuty", 6));
        Assert.Equal("getservers Xonotic 3 empty full",
            Quake3UpstreamClient.BuildQuery(new UpstreamDefinition(), "Xonotic", 3));
        Assert.Equal("getservers 68 empty full",
            Quake3UpstreamClient.BuildQuery(new UpstreamDefinition(), "Quake3Arena", 68));
    }

    [Fact]
    public async Task AuthorizeServer_AnswersGetIpAuthorize()
    {
        var endPoint = new IPEndPoint(IPAddress.Loopback, Assert.Single(_authorize.LocalEndPoints).Port);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var server = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var buffer = new byte[512];

        await server.SendToAsync(Quake3Protocol.Oob("getIpAuthorize 98765 203.0.113.9  0"), SocketFlags.None, endPoint, cts.Token);

        var received = await server.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);
        Assert.True(Quake3Protocol.TryReadOob(buffer.AsSpan(0, received.ReceivedBytes), out var reply));
        Assert.Equal("ipAuthorize 98765 accept KEY_IS_GOOD", reply);
    }

    /// <summary>The exchange a Call of Duty 1.5 dedicated server was seen to make (its infoResponse has no gamename or player count).</summary>
    [Fact]
    public async Task CodHeartbeat_IsListedUnderThePortsGame_AndFlatlineIsIgnored()
    {
        var masterEndPoint = new IPEndPoint(IPAddress.Loopback, _master.LocalEndPoints[1].Port);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var server = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var buffer = new byte[2048];

        await server.SendToAsync(Quake3Protocol.Oob("heartbeat COD-1\n"), SocketFlags.None, masterEndPoint, cts.Token);

        var received = await server.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);
        Assert.True(Quake3Protocol.TryReadOob(buffer.AsSpan(0, received.ReceivedBytes), out var getinfo));
        var challenge = getinfo["getinfo ".Length..];

        await server.SendToAsync(
            Quake3Protocol.Oob($"infoResponse\n\\challenge\\{challenge}\\protocol\\6\\hostname\\MPTest\\mapname\\mp_harbor\\sv_maxclients\\8\\gametype\\dm\\pure\\1\\kc\\1\\hw\\2\\pb\\0\\mod\\0"),
            SocketFlags.None, masterEndPoint, cts.Token);

        for (var attempt = 0; attempt < 50 && _registry.Count == 0; attempt++)
            await Task.Delay(20, cts.Token);

        var record = Assert.Single(_registry.Query(Quake3Protocol.Protocol, "CallOfDuty"));
        Assert.Equal("MPTest", record.Properties["hostname"]);

        // A browser asking without "empty" still gets it: there's no player count to filter on.
        using var client = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        await client.SendToAsync(Quake3Protocol.Oob("getservers 6 full"), SocketFlags.None, masterEndPoint, cts.Token);
        received = await client.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);
        Assert.Single(Quake3Protocol.ParseGetServersResponse(buffer.AsSpan(0, received.ReceivedBytes), out _));

        // Shutdown notice: no challenge is sent and the listing stays until it expires.
        await server.SendToAsync(Quake3Protocol.Oob("heartbeat flatline\n"), SocketFlags.None, masterEndPoint, cts.Token);
        using var quiet = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await server.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), quiet.Token));
        Assert.Single(_registry.Query(Quake3Protocol.Protocol, "CallOfDuty"));
    }
}
