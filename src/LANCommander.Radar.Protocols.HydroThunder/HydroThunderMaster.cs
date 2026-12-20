using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.HydroThunder;

public sealed class HydroThunderOptions
{
    public const string SectionName = "Radar:HydroThunder";

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// The game's master port. When the Quake 3 master listens on the same port (27950, the default
    /// for both), the two share its socket; otherwise this master binds the port itself.
    /// </summary>
    public int Port { get; set; } = HydroThunderProtocol.DefaultPort;

    /// <summary>Lobbies held at once, up to 4096.</summary>
    public int MaxLobbies { get; set; } = 256;

    /// <summary>Open lobbies one IP address may have created.</summary>
    public int LobbiesPerAddress { get; set; } = 4;

    /// <summary>List open lobbies on the node's pages, API and Discord bot. Members' addresses are never shown.</summary>
    public bool ListLobbies { get; set; } = true;

    /// <summary>Testing only: hold every relayed game packet this long, as an internet link would.</summary>
    public int SimulatedDelayMilliseconds { get; set; }

    /// <summary>Testing only: up to this much more delay per packet. Packets are never reordered.</summary>
    public int SimulatedJitterMilliseconds { get; set; }

    /// <summary>Testing only: drop this share of relayed game packets.</summary>
    public int SimulatedLossPercent { get; set; }

    internal bool SimulatesLag => SimulatedDelayMilliseconds > 0 || SimulatedJitterMilliseconds > 0 || SimulatedLossPercent > 0;
}

/// <summary>
/// Hydro Thunder Online's lobby master and relay, in place of <c>htmaster</c>. Players list, create
/// and join lobbies here, and every lobby's game traffic is relayed through this one UDP port.
/// <para>
/// The game's master port is dpmaster's, so by default the Quake 3 master owns the socket and hands
/// over the packets <see cref="Accepts"/> claims: relay envelopes, the lobby commands and
/// <c>getservers HydroThunder</c>. A port no other listener claims is bound here.
/// </para>
/// <para>
/// Open lobbies are listed under <see cref="HydroThunderProtocol.Protocol"/>. A lobby has no address
/// of its own (players reach it through this node), so its listing's address is a placeholder made
/// from its id, in 0.0.0.0/8. That keeps it out of federation, which only shares public addresses:
/// lobbies can only be joined on the node that holds them.
/// </para>
/// </summary>
public sealed class HydroThunderMaster : BackgroundService, ISharedUdpHandler
{
    private static readonly TimeSpan ListingLifetime = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ListingRefresh = TimeSpan.FromSeconds(20);

    private readonly HydroThunderOptions _options;
    private readonly HashSet<int> _claimed;
    private readonly IServerRegistry? _registry;
    private readonly TimeProvider _time;
    private readonly ILogger<HydroThunderMaster> _logger;
    private readonly Channel<(LobbyDatagram Datagram, UdpSend Send, long Due)>? _lagged;
    private readonly HashSet<ServerKey> _listed = [];
    private readonly SemaphoreSlim _changed = new(0, 1);

    private Socket? _socket;
    private UdpSend? _lastSend;
    private long _lastDue;
    private long _dropped;

    public HydroThunderMaster(
        IOptions<HydroThunderOptions> options,
        IEnumerable<SharedUdpPortClaim> claims,
        TimeProvider time,
        ILogger<HydroThunderMaster> logger,
        IServerRegistry? registry = null)
    {
        _options = options.Value;
        _claimed = claims.Select(c => c.Port).ToHashSet();
        _registry = registry;
        _time = time;
        _logger = logger;
        Server = new HydroThunderLobbyServer(_options.MaxLobbies, _options.LobbiesPerAddress, time, logger);
        Server.Changed += OnChanged;

        if (_options.SimulatesLag)
            _lagged = Channel.CreateBounded<(LobbyDatagram, UdpSend, long)>(new BoundedChannelOptions(8192) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    }

    /// <summary>The lobbies and their members.</summary>
    public HydroThunderLobbyServer Server { get; }

    /// <summary>The port bound here, or null when another listener's socket is shared.</summary>
    public IPEndPoint? LocalEndPoint => _socket?.LocalEndPoint as IPEndPoint;

    /// <summary>Relayed packets the simulated loss dropped.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    public int Port => _options.Port;

    public bool Accepts(ReadOnlySpan<byte> packet) => HydroThunderProtocol.IsHydroThunderPacket(packet);

    /// <summary>Closes a lobby for an administrator, telling its members they were kicked.</summary>
    public async Task CloseLobbyAsync(uint id, CancellationToken cancellationToken = default)
    {
        var output = Server.CloseLobby(id);

        if ((_socket is not null ? SendOwn : _lastSend) is { } send)
            await SendAllAsync(output, send, cancellationToken, lag: false);
    }

    public async Task HandleAsync(byte[] packet, IPEndPoint remote, UdpSend send, CancellationToken cancellationToken)
    {
        _lastSend = send;
        await SendAllAsync(Server.Handle(packet, remote), send, cancellationToken);
    }

    /// <summary>The placeholder address a lobby is listed under: its id in 0.0.0.0/8, on the master's port.</summary>
    public static IPEndPoint ListingEndPoint(uint lobbyId, int port) =>
        new(new IPAddress([0, (byte)(lobbyId >> 16), (byte)(lobbyId >> 8), (byte)lobbyId]), port);

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (_claimed.Contains(_options.Port))
        {
            _logger.LogInformation("Hydro Thunder lobby master on udp/{Port}, sharing another listener's socket", _options.Port);
        }
        else
        {
            _socket = UdpSockets.BindListener(new IPEndPoint(IPAddress.Any, _options.Port));
            _logger.LogInformation("Hydro Thunder lobby master on udp/{Port}", ((IPEndPoint)_socket.LocalEndPoint!).Port);
        }

        if (_options.SimulatesLag)
            _logger.LogWarning("Hydro Thunder relay is simulating lag: {Delay} ms + 0-{Jitter} ms jitter, {Loss}% loss",
                _options.SimulatedDelayMilliseconds, _options.SimulatedJitterMilliseconds, _options.SimulatedLossPercent);

        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // Tell the members, as htmaster does when it exits, while a socket is still open.
        if ((_socket is not null ? SendOwn : _lastSend) is { } send)
        {
            try
            {
                await SendAllAsync(Server.Close(), send, cancellationToken, lag: false);
            }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException or OperationCanceledException)
            {
                // The shared socket may already be closed.
            }
        }

        await base.StopAsync(cancellationToken);
        _socket?.Dispose();
        PublishListings();
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var loops = new List<Task> { MaintainAsync(stoppingToken) };

        if (_socket is not null)
            loops.Add(ReceiveLoopAsync(_socket, stoppingToken));

        if (_lagged is not null)
            loops.Add(DeliverLaggedAsync(stoppingToken));

        return Task.WhenAll(loops);
    }

    private async Task ReceiveLoopAsync(Socket socket, CancellationToken stoppingToken)
    {
        var buffer = new byte[2048];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);

        while (!stoppingToken.IsCancellationRequested)
        {
            SocketReceiveFromResult result;

            try
            {
                result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException ex)
            {
                _logger.LogDebug(ex, "Receive failed");
                continue;
            }

            var packet = buffer.AsSpan(0, result.ReceivedBytes);

            if (!Accepts(packet))
                continue;

            try
            {
                await SendAllAsync(Server.Handle(packet, (IPEndPoint)result.RemoteEndPoint), SendOwn, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Bad packet from {Remote}", result.RemoteEndPoint);
            }
        }
    }

    private async ValueTask SendOwn(ReadOnlyMemory<byte> data, IPEndPoint to, CancellationToken cancellationToken)
    {
        try
        {
            await _socket!.SendToAsync(data, SocketFlags.None, to, cancellationToken);
        }
        catch (SocketException ex)
        {
            _logger.LogDebug(ex, "Send to {Remote} failed", to);
        }
    }

    /// <summary>Drops quiet members once a second, as htmaster does, and keeps the listings current.</summary>
    private async Task MaintainAsync(CancellationToken stoppingToken)
    {
        var lastPublished = DateTimeOffset.MinValue;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Woken early by a change, so a new lobby shows without waiting for the next refresh.
                await _changed.WaitAsync(TimeSpan.FromSeconds(1), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                if ((_socket is not null ? SendOwn : _lastSend) is { } send)
                    await SendAllAsync(Server.Sweep(), send, stoppingToken);

                if (_dirty || _time.GetUtcNow() - lastPublished >= ListingRefresh)
                {
                    _dirty = false;
                    lastPublished = _time.GetUtcNow();
                    PublishListings();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Hydro Thunder lobby upkeep failed");
            }
        }
    }

    private volatile bool _dirty = true;

    private void OnChanged()
    {
        _dirty = true;

        if (_changed.CurrentCount == 0)
        {
            try
            {
                _changed.Release();
            }
            catch (SemaphoreFullException)
            {
                // Already signalled.
            }
        }
    }

    /// <summary>Lists every open lobby, and removes the listings of those that closed.</summary>
    private void PublishListings()
    {
        if (_registry is null)
            return;

        var now = _time.GetUtcNow();
        var current = new HashSet<ServerKey>();

        if (_options.ListLobbies && ExecuteTask is { IsCompleted: false })
        {
            foreach (var lobby in Server.GetLobbies())
            {
                var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["hostname"] = lobby.Name,
                    ["clients"] = lobby.Members.Count.ToString(CultureInfo.InvariantCulture),
                    ["sv_maxclients"] = lobby.MaxPlayers.ToString(CultureInfo.InvariantCulture),
                    ["g_needpass"] = lobby.Password ? "1" : "0",
                    ["password"] = lobby.Password ? "Yes" : "No",
                    ["delay"] = lobby.AutoDelay ? $"auto ({lobby.Delay})" : lobby.Delay.ToString(CultureInfo.InvariantCulture),
                    ["lobby"] = lobby.Id.ToString(CultureInfo.InvariantCulture),
                    ["protocol"] = HydroThunderProtocol.LobbyProtocol.ToString(CultureInfo.InvariantCulture),
                    ["races"] = lobby.Starts.ToString(CultureInfo.InvariantCulture),
                };

                var index = 0;

                foreach (var member in lobby.Members)
                    properties[$"player_{index++}"] = member.Name.Length > 0 ? member.Name : $"unit:{member.Unit + 1}";

                var record = GameServerRecord.Create(
                    HydroThunderProtocol.Protocol, HydroThunderProtocol.Game, ListingEndPoint(lobby.Id, _options.Port),
                    ServerSource.Local, null, now, ListingLifetime, properties);

                _registry.Upsert(record);
                current.Add(record.Key);
            }
        }

        lock (_listed)
        {
            foreach (var key in _listed.Except(current))
                _registry.Remove(key);

            _listed.Clear();
            _listed.UnionWith(current);
        }
    }

    private async Task SendAllAsync(IReadOnlyList<LobbyDatagram> datagrams, UdpSend send, CancellationToken cancellationToken, bool lag = true)
    {
        foreach (var datagram in datagrams)
        {
            if (lag && datagram.Lagged && _lagged is not null)
                Enqueue(datagram, send);
            else
                await send(datagram.Data, datagram.To, cancellationToken);
        }
    }

    /// <summary>htmaster's <c>relay_send</c> under simulated lag: drop some, delay the rest, never reorder.</summary>
    private void Enqueue(LobbyDatagram datagram, UdpSend send)
    {
        if (_options.SimulatedLossPercent > 0 && Random.Shared.Next(1000) < _options.SimulatedLossPercent * 10)
        {
            Interlocked.Increment(ref _dropped);
            return;
        }

        lock (_lagged!)
        {
            var due = _time.GetTimestamp() + (long)(_options.SimulatedDelayMilliseconds * _time.TimestampFrequency / 1000.0);

            if (_options.SimulatedJitterMilliseconds > 0)
                due += (long)(Random.Shared.Next(_options.SimulatedJitterMilliseconds + 1) * _time.TimestampFrequency / 1000.0);

            // A link delays, it doesn't reorder.
            due = Math.Max(due, _lastDue);
            _lastDue = due;

            _lagged.Writer.TryWrite((datagram, send, due));
        }
    }

    private async Task DeliverLaggedAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var (datagram, send, due) in _lagged!.Reader.ReadAllAsync(stoppingToken))
            {
                var wait = _time.GetElapsedTime(_time.GetTimestamp(), due);

                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait, _time, stoppingToken);

                await send(datagram.Data, datagram.To, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}

public static class HydroThunderServiceCollectionExtensions
{
    public static IServiceCollection AddHydroThunderProtocol(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(HydroThunderOptions.SectionName);
        services.Configure<HydroThunderOptions>(section);

        if (section.GetValue(nameof(HydroThunderOptions.Enabled), true))
        {
            services.AddSingleton<HydroThunderMaster>();
            services.AddSingleton<ISharedUdpHandler>(sp => sp.GetRequiredService<HydroThunderMaster>());
            services.AddHostedService(sp => sp.GetRequiredService<HydroThunderMaster>());
        }

        return services;
    }
}
