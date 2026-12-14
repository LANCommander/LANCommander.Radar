using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.GameSpy.Presence;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.GameSpy.Stats;

/// <summary>
/// tcp/29920, <c>&lt;game&gt;.gamestats.gamespy.com</c>: the stats SDK's server, used for persistent
/// player data (GameSpy Arcade keeps its chat icon and user room list there, and its parlor
/// games keep their records there too) and game result snapshots. Every message is <c>\key\value</c> text XORed with
/// <c>GameSpy3D</c>, followed by a plain <c>\final\</c>.
/// <code>
/// server: \lc\1\challenge\XXXXXXXXXX\id\1
/// client: \auth\\gamename\gslive\response\...\port\0\id\1
/// server: \lc\2\sesskey\N\proof\0\id\1
/// client: \authp\\pid\P\resp\...\lid\L          server: \pauthr\P\lid\L
/// client: \getpd\\pid\P\ptype\T\dindex\I\keys\k1\x01k2\lid\L
/// server: \getpdr\1\lid\L\pid\P\mod\TIME\length\N\data\...
/// client: \setpd\\pid\P\ptype\T\dindex\I\kv\1\lid\L\length\N\data\...
/// server: \setpdr\1\lid\L\pid\P\mod\TIME
/// </code>
/// </summary>
public sealed class GameStatsServer(
    PersistentStore store,
    IGameCatalog catalog,
    IOptions<GameSpyOptions> options,
    TimeProvider timeProvider,
    ILogger<GameStatsServer> logger,
    IGpSessions? sessions = null,
    GpAccountStore? accounts = null) : BackgroundService
{
    private const int MaxConnections = 1024;
    private const int MaxMessageLength = PersistentStore.MaxDataLength + 4096;
    private static readonly byte[] XorKey = "GameSpy3D"u8.ToArray();
    private static readonly byte[] Final = "\\final\\"u8.ToArray();
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(10);

    private readonly SemaphoreSlim _slots = new(MaxConnections, MaxConnections);
    private TcpListener? _listener;
    private int _nextSessionKey = Random.Shared.Next(1, 1_000_000);

    public IPEndPoint? LocalEndPoint => _listener?.LocalEndpoint as IPEndPoint;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _listener = new TcpListener(IPAddress.Any, options.Value.GameStatsPort);
        _listener.Start();
        logger.LogInformation("GameSpy stats server on tcp/{Port}", LocalEndPoint!.Port);
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _listener?.Stop();
        await base.StopAsync(cancellationToken);
        store.Save();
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
                logger.LogDebug(ex, "Accept failed");
                continue;
            }

            if (!_slots.Wait(0))
            {
                client.Dispose();
                continue;
            }

            _ = ServeAsync(client, stoppingToken);
        }
    }

    /// <summary>XORs with <c>GameSpy3D</c>. The same call encodes and decodes.</summary>
    internal static void Xor(Span<byte> data)
    {
        for (var i = 0; i < data.Length; i++)
            data[i] ^= XorKey[i % XorKey.Length];
    }

    internal static byte[] Encode(string message)
    {
        var body = Encoding.Latin1.GetBytes(message);
        Xor(body);
        return [.. body, .. Final];
    }

    private async Task ServeAsync(TcpClient tcp, CancellationToken stoppingToken)
    {
        using var _ = tcp;
        var remote = (IPEndPoint)tcp.Client.RemoteEndPoint!;
        var session = new Session(remote.Address.IsIPv4MappedToIPv6 ? remote.Address.MapToIPv4() : remote.Address);

        try
        {
            var stream = tcp.GetStream();
            await stream.WriteAsync(Encode($"\\lc\\1\\challenge\\{session.Challenge}\\id\\1"), stoppingToken);

            var buffer = new List<byte>();
            var chunk = new byte[4096];

            while (!stoppingToken.IsCancellationRequested)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                idle.CancelAfter(IdleTimeout);
                var count = await stream.ReadAsync(chunk, idle.Token);

                if (count == 0)
                    break;

                buffer.AddRange(chunk.AsSpan(0, count));

                int end;

                while ((end = IndexOf(buffer, Final)) >= 0)
                {
                    var message = buffer.GetRange(0, end).ToArray();
                    buffer.RemoveRange(0, end + Final.Length);
                    Xor(message);
                    var text = Encoding.Latin1.GetString(message);

                    // Arcade logs in to stats and GP side by side, so a profile login can
                    // arrive before the GP login that vouches for it.
                    if (text.StartsWith("\\authp\\", StringComparison.Ordinal))
                        await WaitForGpLoginAsync(text, session.Address, stoppingToken);

                    if (Handle(session, text) is { } reply)
                        await stream.WriteAsync(Encode(reply), stoppingToken);

                    if (session.Closed)
                        return;
                }

                if (buffer.Count > MaxMessageLength)
                {
                    logger.LogInformation("Stats client {Remote} sent an oversized message; closing", remote);
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException)
        {
            logger.LogDebug("Stats session with {Remote} ended: {Reason}", remote, ex.GetType().Name);
        }
        finally
        {
            _slots.Release();
        }
    }

    private static readonly TimeSpan GpLoginWait = TimeSpan.FromSeconds(15);

    private async Task WaitForGpLoginAsync(string message, IPAddress address, CancellationToken cancellationToken)
    {
        if (sessions is null || !int.TryParse(Split(message).Pairs.Get("pid"), out var pid) || accounts?.FindProfile(pid) is null)
            return;

        var started = timeProvider.GetTimestamp();

        while (!sessions.IsOnline(pid, address) && timeProvider.GetElapsedTime(started) < GpLoginWait)
            await Task.Delay(TimeSpan.FromMilliseconds(250), timeProvider, cancellationToken);
    }

    internal sealed class Session(IPAddress address)
    {
        public IPAddress Address { get; } = address;
        public string Challenge { get; } = GameSpyText.RandomChallenge(10);
        public string? Game { get; set; }
        public HashSet<int> Profiles { get; } = [];
        public bool Closed { get; set; }
    }

    internal Session NewSession(IPAddress address) => new(address);

    /// <summary>Answers one decoded message; null when there's nothing to send back.</summary>
    internal string? Handle(Session session, string message)
    {
        var (pairs, data) = Split(message);

        if (pairs.Count == 0)
            return null;

        var command = pairs[0].Key;

        if (session.Game is null && command != "auth")
        {
            if (command != "ka")
                logger.LogInformation("Stats client {Address} sent {Command} before logging in", session.Address, command);

            return null;
        }

        switch (command)
        {
            case "auth":
                return Login(session, pairs);

            case "authp":
                return AuthenticateProfile(session, pairs);

            case "getpid":
                // CD key lookups: no CD keys here.
                return $"\\getpidr\\-1\\lid\\{pairs.Get("lid") ?? "0"}";

            case "getpd":
                return GetData(session, pairs);

            case "setpd":
                return SetData(session, pairs, data);

            case "newgame":
            case "updgame":
                logger.LogDebug("Stats snapshot ({Command}) for {Game} from {Address}: {Message}", command, session.Game, session.Address, message.Length > 500 ? message[..500] : message);
                return null;

            case "ka":
                return null;

            default:
                logger.LogInformation("Stats client {Address} ({Game}) sent unknown {Command}", session.Address, session.Game, command);
                return null;
        }
    }

    private string? Login(Session session, List<KeyValuePair<string, string>> pairs)
    {
        var game = pairs.Get("gamename") ?? "";

        if (game.Length == 0 || !catalog.IsAccepted(GameSpyOptions.Protocol, game))
        {
            logger.LogInformation("Stats login from {Address} for unknown game {Game}", session.Address, game);
            session.Closed = true;
            return $"\\error\\\\err\\0\\fatal\\\\errmsg\\Unknown game\\id\\{pairs.Get("id") ?? "1"}";
        }

        session.Game = game;
        var key = Interlocked.Increment(ref _nextSessionKey);
        logger.LogInformation("Stats login from {Address} as {Game}", session.Address, game);
        return $"\\lc\\2\\sesskey\\{key}\\proof\\0\\id\\{pairs.Get("id") ?? "1"}";
    }

    /// <summary>
    /// <c>resp</c> is MD5(password + challenge) using the plain password, and we don't store
    /// that. So instead we trust a profile while it's logged in to GP from the same address.
    /// </summary>
    private string AuthenticateProfile(Session session, List<KeyValuePair<string, string>> pairs)
    {
        var lid = pairs.Get("lid") ?? "0";

        if (!int.TryParse(pairs.Get("pid"), out var pid) || pid <= 0)
            return $"\\pauthr\\-1\\lid\\{lid}\\errmsg\\Profile login is not supported";

        var known = accounts?.FindProfile(pid) is not null;
        var online = sessions?.IsOnline(pid, session.Address) == true;

        if (!known || !online)
        {
            logger.LogInformation("Stats profile login for {Profile} from {Address} refused ({Reason})",
                pid, session.Address, known ? "not logged in to GP from that address" : "no such profile");
            return $"\\pauthr\\-1\\lid\\{lid}\\errmsg\\Invalid profile";
        }

        session.Profiles.Add(pid);
        return $"\\pauthr\\{pid}\\lid\\{lid}";
    }

    private string GetData(Session session, List<KeyValuePair<string, string>> pairs)
    {
        var lid = pairs.Get("lid") ?? "0";
        int.TryParse(pairs.Get("pid"), out var pid);
        int.TryParse(pairs.Get("ptype"), out var type);
        int.TryParse(pairs.Get("dindex"), out var index);

        string Failure() => $"\\getpdr\\0\\lid\\{lid}\\pid\\{pid}\\mod\\0\\length\\0\\data\\";

        if (!PersistentStore.IsPublic(type) && !session.Profiles.Contains(pid))
            return Failure();

        var entry = store.Get(session.Game!, pid, type, index);

        if (entry is null)
            return $"\\getpdr\\1\\lid\\{lid}\\pid\\{pid}\\mod\\0\\length\\0\\data\\";

        var keys = pairs.Get("keys");
        var data = string.IsNullOrEmpty(keys)
            ? entry.Data
            : PersistentStore.Select(entry.Data, keys.Split('\x01', StringSplitOptions.RemoveEmptyEntries));

        return $"\\getpdr\\1\\lid\\{lid}\\pid\\{pid}\\mod\\{entry.Modified}\\length\\{Encoding.Latin1.GetByteCount(data)}\\data\\{data}";
    }

    private string SetData(Session session, List<KeyValuePair<string, string>> pairs, string data)
    {
        var lid = pairs.Get("lid") ?? "0";
        int.TryParse(pairs.Get("pid"), out var pid);
        int.TryParse(pairs.Get("ptype"), out var type);
        int.TryParse(pairs.Get("dindex"), out var index);
        var now = timeProvider.GetUtcNow().ToUnixTimeSeconds();

        if (!session.Profiles.Contains(pid) || !PersistentStore.ClientWritable(type))
        {
            logger.LogInformation("Stats write by {Address} to profile {Profile} type {Type} refused", session.Address, pid, type);
            return $"\\setpdr\\0\\lid\\{lid}\\pid\\{pid}\\mod\\0";
        }

        var ok = store.Set(session.Game!, pid, type, index, data, pairs.Get("kv") == "1", now);
        return $"\\setpdr\\{(ok ? 1 : 0)}\\lid\\{lid}\\pid\\{pid}\\mod\\{(ok ? now : 0)}";
    }

    /// <summary>
    /// The pairs before <c>\data\</c>, and the data itself: it's <c>\length\</c> bytes of raw
    /// text that may hold backslashes of its own.
    /// </summary>
    internal static (List<KeyValuePair<string, string>> Pairs, string Data) Split(string message)
    {
        var at = message.IndexOf("\\data\\", StringComparison.Ordinal);

        if (at < 0)
            return (GameSpyText.Parse(message), "");

        var pairs = GameSpyText.Parse(message[..at]);
        var data = message[(at + "\\data\\".Length)..];

        if (int.TryParse(pairs.Get("length"), NumberStyles.None, CultureInfo.InvariantCulture, out var length) && length < data.Length)
            data = data[..length];

        return (pairs, data);
    }

    private static int IndexOf(List<byte> buffer, byte[] pattern)
    {
        for (var i = 0; i + pattern.Length <= buffer.Count; i++)
        {
            var match = true;

            for (var j = 0; j < pattern.Length && match; j++)
                match = buffer[i + j] == pattern[j];

            if (match)
                return i;
        }

        return -1;
    }
}
