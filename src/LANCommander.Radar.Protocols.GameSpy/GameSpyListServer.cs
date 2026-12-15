using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Globalization;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.GameSpy.Arcade;
using LANCommander.Radar.Protocols.GameSpy.Peerchat;
using LANCommander.Radar.Protocols.GameSpy.ServerBrowsing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.GameSpy;

/// <summary>
/// TCP 28900: the legacy GameSpy list protocol used by UT99-era games and 333networks.
/// <code>
/// master: \basic\\secure\ABCDEF
/// client: \gamename\ut\location\0\validate\XXXXXXXX\final\\list\cmp\gamename\ut\final\
/// master: [6-byte ip:port entries]\final\        (cmp)
///         \ip\1.2.3.4:7778\ip\...\final\         (plain)
/// </code>
/// </summary>
public sealed class GameSpyListServer(
    IServerRegistry registry,
    IGameCatalog catalog,
    IOptions<GameSpyOptions> gameSpyOptions,
    ILogger<GameSpyListServer> logger,
    IPeerchatRooms? peerchat = null,
    ArcadeWebService? arcade = null,
    IOptions<ArcadeOptions>? arcadeOptions = null,
    ClientActivity? activity = null) : BackgroundService
{
    private readonly GameSpyOptions _options = gameSpyOptions.Value;
    private TcpListener? _listener;

    public IPEndPoint? LocalEndPoint => _listener?.LocalEndpoint as IPEndPoint;

    private static readonly TimeSpan SessionTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan TrailingDataGrace = TimeSpan.FromSeconds(1);

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _listener = new TcpListener(IPAddress.Any, _options.ListPort);
        _listener.Start();
        logger.LogInformation("GameSpy list server on tcp/{Port}", LocalEndPoint!.Port);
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
                logger.LogDebug(ex, "Accept failed");
                continue;
            }

            _ = HandleClientAsync(client, stoppingToken);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken stoppingToken)
    {
        using var _ = client;
        var remote = client.Client.RemoteEndPoint;
        var received = new StringBuilder();

        try
        {
            using var session = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            session.CancelAfter(SessionTimeout);

            var stream = client.GetStream();

            // GameSpy Arcade sends its web requests to this port too. HTTP clients talk first and list
            // clients wait for the challenge, so a short wait tells them apart.
            if (arcade is not null && await SniffAsync(stream, session.Token) is { Length: > 0 } first)
            {
                if (ArcadeHttp.LooksLikeHttp(first))
                {
                    await arcade.HandleAsync(stream, first, remote, stoppingToken);
                    return;
                }

                received.Append(GameSpyText.Encoding.GetString(first));
            }

            var secure = GameSpyText.RandomChallenge(6);
            await stream.WriteAsync(GameSpyText.Encoding.GetBytes($"\\basic\\\\secure\\{secure}"), session.Token);

            var request = await ReadRequestAsync(stream, received, session.Token);

            if (request is null)
                return;

            var listIndex = request.FindIndex(p => p.Key.Equals("list", StringComparison.OrdinalIgnoreCase));
            var listGame = request.Skip(listIndex).FirstOrDefault(p => p.Key.Equals("gamename", StringComparison.OrdinalIgnoreCase)).Value
                           ?? request.Get("gamename");
            var loginGame = request.Take(listIndex).FirstOrDefault(p => p.Key.Equals("gamename", StringComparison.OrdinalIgnoreCase)).Value
                            ?? listGame;

            if (string.IsNullOrEmpty(listGame))
                return;

            var encType = int.TryParse(request.Get("enctype"), out var e) ? e : 0;
            var validation = CheckValidation(request, secure, loginGame!, encType);

            logger.LogInformation(
                "List request from {Remote}: game {Game} (as {LoginGame}), enctype {EncType}, validate {Validation}; raw {Request}",
                remote, listGame, loginGame, encType,
                validation switch { true => "matches", false => "does NOT match", null => "unchecked (no key or unsupported enctype)" },
                GameSpyText.Format(request.Select(p => (p.Key, p.Value)).ToArray()));

            var rejected = validation == false && _options.RequireClientValidation;
            if (remote is IPEndPoint from)
                activity?.RecordList(GameSpyOptions.Protocol, from.Address, served: !rejected);

            if (rejected)
            {
                await stream.WriteAsync(GameSpyText.Encoding.GetBytes("\\error\\Validation failed\\final\\"), session.Token);
                return;
            }

            var mode = request[listIndex].Value.ToLowerInvariant();
            var compressed = mode == "cmp";
            var where = request.Skip(listIndex).FirstOrDefault(p => p.Key.Equals("where", StringComparison.OrdinalIgnoreCase)).Value;

            if (!SbFilter.TryParse(where, out var filter))
            {
                logger.LogInformation("List client {Remote} sent a filter that couldn't be parsed ({Where}); listing everything", remote, where);
                filter = SbFilter.All;
            }

            List<GameServerRecord> records = mode == "groups"
                ? GroupRooms.For(_options, listGame).Select(room => GroupRooms.ToRecord(room, listGame, 0, registry, peerchat)).ToList()
                : registry.Query(GameSpyOptions.Protocol, listGame).ToList();
            records = records.Where(r => filter.Matches(r.Properties)).ToList();
            var servers = records.Select(r => r.EndPoint).ToList();

            var response = mode switch
            {
                "info2" => BuildInfoResponse(Info2Fields, records.Select(Info2Row)),
                "groups" => BuildInfoResponse(GroupFields, records.Select(GroupRow)),
                _ => BuildListResponse(servers, compressed),
            };

            // enctype 2 is keyed by the game that logged in (the \validate\ game), as on the original master.
            var secretKey = catalog.Find(GameSpyOptions.Protocol, loginGame!)?.SecretKey;
            var encrypted = encType == 2 && secretKey is not null;

            if (encrypted)
            {
                response = EncryptEnctype2(response, secretKey!);
            }
            else if (encType != 0)
            {
                logger.LogWarning("List client {Remote} asked for enctype {EncType}, which can't be served (unsupported, or no key for {Game}); sending a plain list it probably can't read",
                    remote, encType, loginGame);
            }

            await stream.WriteAsync(response, session.Token);
            logger.LogInformation("Sent {Count} {Game} {What} to {Remote} ({Format}{Encryption})",
                servers.Count, listGame, mode == "groups" ? "groups" : "servers", remote, mode.Length > 0 ? mode : "plain", encrypted ? ", enctype 2" : "");
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException)
        {
            // Whatever arrived (if anything) is the best clue when a client speaks a dialect we don't parse.
            logger.LogInformation("List session with {Remote} ended without a complete request ({Reason}); received {Length} bytes: {Received}",
                remote, ex.GetType().Name, received.Length, Printable(received.ToString()));
        }
    }

    /// <summary>Whatever the client sends within the sniff window; empty if it waits for us.</summary>
    /// <remarks>
    /// Polls instead of cancelling a read, so no half-cancelled receive can swallow bytes of a
    /// list client that happens to speak first.
    /// </remarks>
    private async Task<byte[]> SniffAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var wait = TimeSpan.FromMilliseconds(arcadeOptions?.Value.HttpSniffMilliseconds ?? 500);
        var started = TimeProvider.System.GetTimestamp();

        while (stream.Socket.Available == 0)
        {
            if (TimeProvider.System.GetElapsedTime(started) >= wait)
                return [];

            await Task.Delay(20, cancellationToken);
        }

        var buffer = new byte[Math.Min(stream.Socket.Available, 4096)];
        var count = await stream.ReadAsync(buffer, cancellationToken);
        return buffer[..count];
    }

    /// <summary>
    /// Reads until a <c>\list\</c> request is complete. Clients differ in whether the validation
    /// and list requests arrive in one or two writes and whether the list ends with <c>\final\</c>.
    /// </summary>
    private static async Task<List<KeyValuePair<string, string>>?> ReadRequestAsync(NetworkStream stream, StringBuilder text, CancellationToken cancellationToken)
    {
        var buffer = new byte[2048];

        while (text.Length < 16 * 1024)
        {
            var pairs = GameSpyText.Parse(text.ToString());
            var listIndex = pairs.FindIndex(p => p.Key.Equals("list", StringComparison.OrdinalIgnoreCase));
            var listSeen = listIndex >= 0;

            if (listSeen && pairs.Skip(listIndex).Any(p => p.Key.Equals("final", StringComparison.OrdinalIgnoreCase)))
                return pairs;

            using var read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            if (listSeen)
                read.CancelAfter(TrailingDataGrace);

            int count;

            try
            {
                count = await stream.ReadAsync(buffer, read.Token);
            }
            catch (OperationCanceledException) when (listSeen && !cancellationToken.IsCancellationRequested)
            {
                return pairs;
            }

            if (count == 0)
                return listSeen ? pairs : null;

            text.Append(GameSpyText.Encoding.GetString(buffer, 0, count));
        }

        return null;
    }

    /// <summary>
    /// Whether the client's <c>\validate\</c> matches one of the game's keys. We always work it out,
    /// even when it isn't enforced, so the logs show whether our keys and algorithm agree with real
    /// clients. <c>null</c> when we can't check (no known key, or an enctype we don't have the algorithm for).
    /// </summary>
    private bool? CheckValidation(List<KeyValuePair<string, string>> request, string secure, string loginGame, int encType)
    {
        var keys = catalog.Find(GameSpyOptions.Protocol, loginGame)?.AllSecretKeys.ToList() ?? [];

        if (keys.Count == 0)
            return null;

        var validate = request.Get("validate");

        try
        {
            return keys.Any(key => string.Equals(GsSecKey.Compute(secure, key, encType), validate, StringComparison.Ordinal));
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// <c>\enctype\2</c> reply: a plain header carrying the cipher key masked with the secret key,
    /// then the whole list (including <c>\final\</c>) encrypted.
    /// </summary>
    internal static byte[] EncryptEnctype2(byte[] plainResponse, string secretKey)
    {
        var (header, cipher) = CEngineCipher.CreateServerSide(secretKey);
        var body = plainResponse.ToArray();
        cipher.Apply(body);
        return [.. header, .. body];
    }

    /// <summary>Escapes non-printable bytes as <c>\xNN</c> so binary data is readable in logs.</summary>
    private static string Printable(string text)
    {
        var sb = new StringBuilder(text.Length);

        foreach (var c in text)
            sb.Append(c is >= ' ' and <= '~' ? c.ToString() : $"\\x{(int)c:X2}");

        return sb.ToString();
    }

    /// <summary>
    /// <c>\list\info2</c>: servers with their details, so the browser can show them without
    /// querying each. Clients take the address from the <c>ip</c> field (<c>a.b.c.d:port</c>).
    /// </summary>
    internal static readonly string[] Info2Fields =
        ["ip", "hostname", "gamever", "hostport", "mapname", "gametype", "gamemode", "numplayers", "maxplayers", "password"];

    /// <summary>
    /// <c>\list\groups</c>: group rooms. <c>other</c> carries any further keys as
    /// <c>\x01key\x01value</c>. Clients parse it with the same tokenizer as the rest of the row, so
    /// it has to be the last field.
    /// </summary>
    internal static readonly string[] GroupFields =
        ["groupid", "hostname", "numplayers", "maxwaiting", "numwaiting", "numservers", "password", "other"];

    private static IEnumerable<string> Info2Row(GameServerRecord record) =>
        Info2Fields.Select(field => field == "ip"
            ? $"{record.EndPoint.Address}:{record.EndPoint.Port}"
            : record.Properties.GetValueOrDefault(field) ?? (field == "hostport" ? record.EndPoint.Port.ToString(CultureInfo.InvariantCulture) : ""));

    private static IEnumerable<string> GroupRow(GameServerRecord record)
    {
        var known = GroupFields.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var other = string.Concat(record.Properties
            .Where(p => !known.Contains(p.Key))
            .Select(p => $"\x01{Clean(p.Key)}\x01{Clean(p.Value)}"));

        return GroupFields.Select(field => field == "other" ? other : record.Properties.GetValueOrDefault(field) ?? "");
    }

    /// <summary>
    /// The info list layout: <c>\fieldcount\N</c>, the N field names, then N values per row and
    /// <c>\final\</c>. Clients read at most 20 fields. Empty values are fine.
    /// </summary>
    internal static byte[] BuildInfoResponse(IReadOnlyList<string> fields, IEnumerable<IEnumerable<string>> rows)
    {
        var text = new StringBuilder();
        text.Append("\\fieldcount\\").Append(fields.Count);

        foreach (var field in fields)
            text.Append('\\').Append(field);

        foreach (var row in rows)
            foreach (var value in row)
                text.Append('\\').Append(value.Replace('\\', '/'));

        text.Append("\\final\\");
        return GameSpyText.Encoding.GetBytes(text.ToString());
    }

    private static string Clean(string value) => value.Replace('\\', '/').Replace('\x01', ' ');

    internal static byte[] BuildListResponse(IEnumerable<IPEndPoint> servers, bool compressed)
    {
        var ipv4 = servers.Where(s => s.AddressFamily == AddressFamily.InterNetwork).ToList();
        var final = GameSpyText.Encoding.GetBytes("\\final\\");

        if (compressed)
        {
            var result = new byte[ipv4.Count * 6 + final.Length];

            for (var i = 0; i < ipv4.Count; i++)
            {
                ipv4[i].Address.TryWriteBytes(result.AsSpan(i * 6, 4), out _);
                BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(i * 6 + 4, 2), (ushort)ipv4[i].Port);
            }

            final.CopyTo(result, ipv4.Count * 6);
            return result;
        }

        var text = new StringBuilder();

        foreach (var server in ipv4)
            text.Append("\\ip\\").Append(server.Address).Append(':').Append(server.Port);

        text.Append("\\final\\");
        return GameSpyText.Encoding.GetBytes(text.ToString());
    }
}
