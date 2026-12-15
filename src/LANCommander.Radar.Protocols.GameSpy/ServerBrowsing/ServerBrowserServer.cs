using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.GameSpy.Peerchat;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.GameSpy.ServerBrowsing;

/// <summary>
/// tcp/28910: GameSpy Server Browsing v2, the browser protocol for QR2-era games (Battlefield 1942
/// and later). Serves the same registry the QR1/QR2 listeners, upstreams and federation fill.
/// </summary>
public sealed class ServerBrowserServer(
    IServerRegistry registry,
    IGameCatalog catalog,
    IOptions<GameSpyOptions> gameSpyOptions,
    ILogger<ServerBrowserServer> logger,
    IQr2ClientMessenger? messenger = null,
    IPeerchatRooms? peerchat = null,
    ClientActivity? activity = null) : BackgroundService
{
    private readonly GameSpyOptions _options = gameSpyOptions.Value;
    private readonly IServerRegistry _registry = registry;
    private readonly IGameCatalog _catalog = catalog;
    private readonly ILogger _logger = logger;
    private readonly IQr2ClientMessenger? _messenger = messenger;
    private readonly IPeerchatRooms? _peerchat = peerchat;
    private readonly ClientActivity? _activity = activity;
    private TcpListener? _listener;

    public IPEndPoint? LocalEndPoint => _listener?.LocalEndpoint as IPEndPoint;

    /// <summary>Port assumed for servers when a game doesn't set <see cref="GameDefinition.QueryPort"/>. Same as the GameSpy SDK default.</summary>
    public const ushort FallbackQueryPort = 6500;

    private static readonly TimeSpan KeepaliveInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(90);

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _listener = new TcpListener(IPAddress.Any, _options.ServerBrowserPort);
        _listener.Start();
        _logger.LogInformation("GameSpy server browser (SB v2) on tcp/{Port}", LocalEndPoint!.Port);
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _listener?.Stop();
        await base.StopAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            TcpClient client;

            try
            {
                client = await _listener!.AcceptTcpClientAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException ex)
            {
                _logger.LogDebug(ex, "Accept failed");
                continue;
            }

            _ = new Session(this, client).RunAsync(stoppingToken);
        }
    }

    private ushort DefaultPort(string game) =>
        _catalog.Find(GameSpyOptions.Protocol, game)?.QueryPort is { } port and > 0 and <= ushort.MaxValue ? (ushort)port : FallbackQueryPort;

    private sealed class Session(ServerBrowserServer owner, TcpClient client)
    {
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private readonly IPEndPoint _remote = (IPEndPoint)client.Client.RemoteEndPoint!;
        private NetworkStream _stream = null!;
        private GoaCipher? _cipher;
        private string? _forGame;
        private bool _closing;

        private ILogger Logger => owner._logger;

        public async Task RunAsync(CancellationToken stoppingToken)
        {
            using var _ = client;
            using var session = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            _stream = client.GetStream();

            var keepalive = KeepaliveLoopAsync(session.Token);

            try
            {
                var header = new byte[2];

                while (!_closing)
                {
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
                    idle.CancelAfter(IdleTimeout);

                    await _stream.ReadExactlyAsync(header, idle.Token);
                    var length = BinaryPrimitives.ReadUInt16BigEndian(header);

                    if (length < 3 || length > SbProtocol.MaxRequestLength)
                    {
                        Logger.LogDebug("SB client {Remote} sent bad length {Length}", _remote, length);
                        break;
                    }

                    var body = new byte[length - 2];
                    await _stream.ReadExactlyAsync(body, idle.Token);

                    await HandleAsync(body[0], body.AsMemory(1), session.Token);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or EndOfStreamException or SbIncompleteException)
            {
                Logger.LogDebug("SB session with {Remote} ended: {Reason}", _remote, ex.GetType().Name);
            }
            finally
            {
                await session.CancelAsync();
                await keepalive.ContinueWith(_ => { }, TaskScheduler.Default);
            }
        }

        private async Task HandleAsync(byte type, ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
        {
            switch (type)
            {
                case SbProtocol.ServerListRequest:
                    await HandleListRequestAsync(SbProtocol.ParseListRequest(body.Span), cancellationToken);
                    break;

                case SbProtocol.ServerInfoRequest when body.Length >= 6:
                    await HandleInfoRequestAsync(body, cancellationToken);
                    break;

                case SbProtocol.SendMessageRequest when body.Length >= 6:
                    RelayMessage(body);
                    break;

                case SbProtocol.KeepaliveReply:
                    break;
            }
        }

        /// <summary>
        /// <c>SEND_MESSAGE</c>: <c>[ip 4][port 2][data]</c> for a listed server, usually a NAT
        /// negotiation cookie. It goes out through the QR2 socket the server heartbeats to. Nothing
        /// is sent back to the browser, and the session doesn't wait for the server's ack.
        /// </summary>
        private void RelayMessage(ReadOnlyMemory<byte> body)
        {
            if (owner._messenger is null)
                return;

            var server = new IPEndPoint(new IPAddress(body.Span[..4]), BinaryPrimitives.ReadUInt16BigEndian(body.Span[4..6]));
            var data = body[6..].ToArray();

            _ = Task.Run(async () =>
            {
                var delivered = await owner._messenger.SendClientMessageAsync(server, data, CancellationToken.None);
                Logger.LogDebug("SB client {Remote} message to {Server}: {Result}", _remote, server, delivered ? "delivered" : "not delivered");
            });
        }

        private async Task HandleListRequestAsync(SbProtocol.ListRequest request, CancellationToken cancellationToken)
        {
            var secretKey = owner._catalog.Find(GameSpyOptions.Protocol, request.FromGame)?.SecretKey;

            owner._activity?.RecordList(GameSpyOptions.Protocol, _remote.Address,
                served: !string.IsNullOrEmpty(secretKey) && owner._catalog.IsAccepted(GameSpyOptions.Protocol, request.ForGame));

            // The reply is encrypted with the requesting game's key. Without it, the client can't read anything.
            if (string.IsNullOrEmpty(secretKey))
            {
                Logger.LogInformation("SB client {Remote} asked as unknown game {Game}; add its secret key to the catalog", _remote, request.FromGame);
                await SendErrorAsync($"Invalid source gamename", cancellationToken);
                return;
            }

            if (!owner._catalog.IsAccepted(GameSpyOptions.Protocol, request.ForGame))
            {
                await SendErrorAsync("Invalid target gamename", cancellationToken);
                return;
            }

            _forGame = request.ForGame;

            if (!SbFilter.TryParse(request.Filter, out var filter))
                Logger.LogDebug("SB filter not understood, sending unfiltered list: {Filter}", request.Filter);

            // Peer SDK games ask for their group rooms with the same request and a flag.
            IEnumerable<GameServerRecord> servers = request.Has(SbProtocol.SendGroups)
                ? GroupRooms.For(owner._options, request.ForGame)
                    .Select(room => GroupRooms.ToRecord(room, request.ForGame, owner.DefaultPort(request.ForGame), owner._registry, owner._peerchat))
                : owner._registry.Query(GameSpyOptions.Protocol, request.ForGame);

            servers = servers.Where(r => filter.Matches(r.Properties));

            if (request.MaxResults is > 0 and var max)
                servers = servers.Take(max);

            var requesterIp = request.SourceIp ?? _remote.Address.MapToIPv4().GetAddressBytes();
            var payload = SbProtocol.BuildListResponse(requesterIp, owner.DefaultPort(request.ForGame), request, servers);

            byte[]? header = null;

            // The key exchange happens once per connection, on the first list request.
            if (_cipher is null)
                (header, _cipher) = SbCrypto.CreateServerSide(request.Challenge, secretKey);

            await SendAsync(header, payload, cancellationToken);
            Logger.LogDebug("Sent {Game} SB list to {Remote} ({Bytes} bytes); asked as {From}, options 0x{Options:X}, filter [{Filter}], fields [{Fields}]",
                request.ForGame, _remote, payload.Length, request.FromGame, request.Options, request.Filter, string.Join(",", request.Fields));
        }

        private async Task HandleInfoRequestAsync(ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
        {
            if (_cipher is null || _forGame is null)
                return;

            var endPoint = new IPEndPoint(new IPAddress(body.Span[..4]), BinaryPrimitives.ReadUInt16BigEndian(body.Span[4..6]));

            if (!owner._registry.TryGet(ServerKey.Create(GameSpyOptions.Protocol, _forGame, endPoint), out var record))
                return;

            await SendAsync(null, SbProtocol.BuildServerInfoMessage(record, owner.DefaultPort(_forGame)), cancellationToken);
        }

        private async Task KeepaliveLoopAsync(CancellationToken cancellationToken)
        {
            using var timer = new PeriodicTimer(KeepaliveInterval);

            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                // Clients that asked for push updates keep the connection open. This stops NATs from dropping it.
                if (_cipher is not null)
                    await SendAsync(null, SbProtocol.BuildKeepalive(), cancellationToken);
            }
        }

        private async Task SendAsync(byte[]? plainHeader, byte[] payload, CancellationToken cancellationToken)
        {
            await _sendLock.WaitAsync(cancellationToken);

            try
            {
                // Encrypt under the lock. It's a stream cipher, so it has to see bytes in the order they're sent.
                _cipher!.Encrypt(payload);

                if (plainHeader is not null)
                    await _stream.WriteAsync(plainHeader, cancellationToken);

                await _stream.WriteAsync(payload, cancellationToken);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        private async Task SendErrorAsync(string message, CancellationToken cancellationToken)
        {
            // Errors go out as plain text before any key exchange, then the connection closes, as the original master did.
            _closing = true;
            await _stream.WriteAsync(GameSpyText.Encoding.GetBytes(message), cancellationToken);
        }
    }
}
