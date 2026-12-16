using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.OpenRCT2;

/// <summary>
/// The OpenRCT2 master, as the game's <c>NetworkServerAdvertiser</c> and <c>ServerList</c> use
/// <c>master_server_url</c>. Every answer is HTTP 200 with a JSON <c>status</c>:
/// <list type="bullet">
/// <item><c>GET</c>: <c>{"status":200,"servers":[...]}</c>, the list the game's server browser reads.</item>
/// <item><c>POST {"key","port"[,"address"]}</c>: a server registering, every 30 seconds until it
/// gets a token. The node asks the server's game port for its game info, at the sender's address
/// unless the server names one (<c>advertise_address</c>). Reachable: <c>{"status":200,"token":...}</c>.
/// Not: status 500 and a message, which the game prints. Status 500 also makes a server that
/// registered over IPv6 try again over IPv4, which is what the node asks for, since OpenRCT2's
/// browser only joins IPv4 addresses.</item>
/// <item><c>PUT {"token","players","gameInfo"}</c>: a heartbeat, every minute, with the player count
/// and a park summary. An unknown token gets status 401, and the server registers again.</item>
/// </list>
/// </summary>
public sealed class OpenRCT2Master(
    IServerRegistry registry,
    HeartbeatVerifier verifier,
    IOptionsMonitor<OpenRCT2Options> options,
    IOptionsMonitor<RadarOptions> radarOptions,
    TimeProvider time,
    ILogger<OpenRCT2Master> logger)
{
    private const int MaxTokens = 16384;

    private readonly ConcurrentDictionary<string, IPEndPoint> _tokens = new(StringComparer.Ordinal);

    /// <summary>For tests: how a registration's game info is fetched.</summary>
    internal StatusProbe? Probe { get; init; }

    public string List()
    {
        var servers = new JsonArray();

        foreach (var record in registry.Query(OpenRCT2Protocol.Protocol, OpenRCT2Protocol.Game)
                     .Where(r => r.EndPoint.AddressFamily == AddressFamily.InterNetwork)
                     .DistinctBy(r => r.EndPoint)
                     .OrderBy(r => r.EndPoint.ToString(), StringComparer.Ordinal))
            servers.Add(OpenRCT2Protocol.ToListEntry(record));

        return new JsonObject { ["status"] = 200, ["servers"] = servers }.ToJsonString();
    }

    public async Task<string> RegisterAsync(IPAddress? remote, string body, CancellationToken cancellationToken)
    {
        JsonElement root;

        try
        {
            using var document = JsonDocument.Parse(body);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return Error(400, "Invalid JSON");
        }

        if (root.ValueKind != JsonValueKind.Object || OpenRCT2Protocol.Long(root, "port") is not { } port || port is <= 0 or > 65535)
            return Error(400, "Missing port");

        var address = await AddressAsync(remote, OpenRCT2Protocol.Text(root, "address"), cancellationToken);

        if (address is null)
            return Error(500, "This master lists IPv4 servers only: register over IPv4, or set advertise_address to an IPv4 address");

        var server = new IPEndPoint(address, (int)port);
        var probe = Probe ?? ((endPoint, ct) => OpenRCT2Protocol.QueryAsync(endPoint, options.CurrentValue.QueryTimeout, ct));
        var outcome = await verifier.HeartbeatAsync(OpenRCT2Protocol.Protocol, OpenRCT2Protocol.Game, server, probe, cancellationToken);

        switch (outcome)
        {
            case HeartbeatOutcome.Listed or HeartbeatOutcome.Refreshed:
                if (_tokens.Count >= MaxTokens)
                    Prune();

                // One token per server: a server registering again replaces its old one.
                foreach (var (old, endPoint) in _tokens)
                    if (endPoint.Equals(server))
                        _tokens.TryRemove(old, out _);

                var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
                _tokens[token] = server;
                return new JsonObject { ["status"] = 200, ["token"] = token }.ToJsonString();

            case HeartbeatOutcome.NotAccepted:
                return Error(500, "This master doesn't list OpenRCT2 servers");

            default:
                logger.LogInformation("OpenRCT2 server {Server} didn't answer a game info request, not listing", server);
                return Error(500, $"Could not reach the server at {server}");
        }
    }

    public string Heartbeat(string body)
    {
        JsonElement root;

        try
        {
            using var document = JsonDocument.Parse(body);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return Error(400, "Invalid JSON");
        }

        if (root.ValueKind != JsonValueKind.Object ||
            OpenRCT2Protocol.Text(root, "token") is not { } token ||
            !_tokens.TryGetValue(token, out var server))
            return Error(401, "Invalid token");

        var key = ServerKey.Create(OpenRCT2Protocol.Protocol, OpenRCT2Protocol.Game, server);

        // Expired, or replaced by another source: the server has to register (and be checked) again.
        if (!registry.TryGet(key, out var existing) || existing.Source != ServerSource.Local)
        {
            _tokens.TryRemove(token, out _);
            return Error(401, "Invalid token");
        }

        var update = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (OpenRCT2Protocol.Long(root, "players") is { } players)
            update["numplayers"] = players.ToString(System.Globalization.CultureInfo.InvariantCulture);

        if (root.TryGetProperty("gameInfo", out var info) && info.ValueKind == JsonValueKind.Object)
            foreach (var (name, value) in OpenRCT2Protocol.GameInfo(info))
                update[name] = value;

        registry.Upsert(GameServerRecord.Create(OpenRCT2Protocol.Protocol, OpenRCT2Protocol.Game, server, ServerSource.Local, null,
            time.GetUtcNow(), radarOptions.CurrentValue.ServerTtl, ServerProperties.Merge(existing.Properties, update)));

        return new JsonObject { ["status"] = 200 }.ToJsonString();
    }

    /// <summary>The address to list: the one the server names (IPv4, or a name with an IPv4 address), else the sender's if it's IPv4.</summary>
    private static async Task<IPAddress?> AddressAsync(IPAddress? remote, string? advertised, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(advertised))
        {
            if (IPAddress.TryParse(advertised, out var parsed))
                return parsed.AddressFamily == AddressFamily.InterNetwork ? parsed : null;

            try
            {
                var addresses = await Dns.GetHostAddressesAsync(advertised.Trim(), AddressFamily.InterNetwork, cancellationToken);
                return addresses.FirstOrDefault();
            }
            catch (SocketException)
            {
                return null;
            }
        }

        if (remote is { IsIPv4MappedToIPv6: true })
            remote = remote.MapToIPv4();

        return remote?.AddressFamily == AddressFamily.InterNetwork ? remote : null;
    }

    /// <summary>Drops tokens of servers no longer listed.</summary>
    private void Prune()
    {
        foreach (var (token, server) in _tokens)
            if (!registry.TryGet(ServerKey.Create(OpenRCT2Protocol.Protocol, OpenRCT2Protocol.Game, server), out var record) ||
                record.Source != ServerSource.Local)
                _tokens.TryRemove(token, out _);
    }

    private static string Error(int status, string message) =>
        new JsonObject { ["status"] = status, ["message"] = message }.ToJsonString();
}
