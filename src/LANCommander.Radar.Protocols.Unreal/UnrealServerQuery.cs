using System.Globalization;
using System.Net;
using System.Net.Sockets;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Options;
using static LANCommander.Radar.Protocols.Unreal.UnrealMasterProtocol;

namespace LANCommander.Radar.Protocols.Unreal;

/// <summary>
/// The Unreal Engine 2 server query, on the query port (game port + 1), which the in-game browser
/// uses for details. Request: <c>&lt;header&gt; 00 00 00 &lt;type&gt;</c>; every reply starts with the
/// server's own header (UT2004 answers <c>0x80</c> whatever was sent) and the type it answers.
/// Checked against a UT2004 3369 dedicated server.
/// </summary>
public static class UnrealServerQuery
{
    /// <summary>UT2004's header; reply headers from this one on carry flags and bot level in the info reply.</summary>
    public const byte Ut2004Header = 0x80;

    public static class RequestType
    {
        public const byte Info = 0;
        public const byte Rules = 1;
        public const byte Players = 2;
        public const byte RulesAndPlayers = 3;
    }

    public static byte[] Request(byte type) => [Ut2004Header, 0, 0, 0, type];

    /// <summary>The info reply (type 0). Its query port and flags are 0 on real servers.</summary>
    public sealed record Info(int GamePort, string HostName, string Map, string GameType, int Players, int MaxPlayers, string BotLevel);

    /// <summary>Everything one query collected. Rules and players may arrive in several packets.</summary>
    public sealed class Reply
    {
        public byte Header { get; private set; }
        public Info? Info { get; private set; }
        public List<KeyValuePair<string, string>> Rules { get; } = [];
        public List<ServerPlayer> Players { get; } = [];

        /// <summary>Team score lines (see <see cref="IsTeamLine"/>).</summary>
        public List<(string Name, int Score)> Teams { get; } = [];
        public bool HasRules { get; private set; }
        public bool HasPlayers { get; private set; }

        /// <summary>Empty servers don't answer the players request, so we only wait for it when someone's playing.</summary>
        public bool IsComplete => Info is not null && HasRules && (HasPlayers || Info.Players == 0);

        /// <summary>Adds one reply packet; false if it isn't one.</summary>
        public bool Add(ReadOnlyMemory<byte> packet)
        {
            var span = packet.Span;

            if (packet.Length < 5 || span[1] != 0 || span[2] != 0 || span[3] != 0)
                return false;

            var reader = new UnrealReader(packet[5..]);

            try
            {
                switch (span[4])
                {
                    case RequestType.Info:
                        Header = span[0];
                        Info = ReadInfo(reader, span[0] >= Ut2004Header);
                        return true;

                    case RequestType.Rules:
                        HasRules = true;

                        while (!reader.AtEnd && Rules.Count < 256)
                            Rules.Add(new(reader.ReadString(), reader.ReadString()));

                        return true;

                    case RequestType.Players:
                        HasPlayers = true;

                        while (!reader.AtEnd && Players.Count + Teams.Count < 256)
                        {
                            var (id, name, ping, score, word) = (reader.ReadInt32(), reader.ReadString(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadUInt32());

                            if (IsTeamLine(id, ping, word))
                                Teams.Add((name, score));
                            else
                                Players.Add(DecodePlayer(id, name, ping, score, word));
                        }

                        return true;

                    default:
                        return false;
                }
            }
            catch (FormatException)
            {
                // A truncated packet: keep what was read.
                return true;
            }
        }

        /// <summary>The same properties a heartbeat gives, so every listing looks alike.</summary>
        public Dictionary<string, string>? ToProperties(int queryPort)
        {
            if (Info is not { } info)
                return null;

            // Only UT2004 reports the build in its rules. Older headers mean UT2003-era clients.
            var version = int.TryParse(Rules.FirstOrDefault(r => r.Key == "ServerVersion").Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
                ? v
                : Header >= Ut2004Header ? Ut2004Version : Ut2004Version - 1;

            var serverInfo = new ServerInfo(info.GamePort, info.HostName, info.Map, info.GameType, info.Players, info.MaxPlayers, info.BotLevel, Rules, Players);
            var properties = UnrealListing.ToProperties(serverInfo, queryPort, 0, version);

            for (var i = 0; i < Teams.Count; i++)
            {
                properties[$"teamname_{i}"] = UnrealListing.StripColors(Teams[i].Name);
                properties[$"teamscore_{i}"] = Teams[i].Score.ToString(CultureInfo.InvariantCulture);
            }

            return properties;
        }
    }

    private static Info ReadInfo(UnrealReader reader, bool ut2004)
    {
        reader.ReadUInt32(); // server id
        reader.ReadString(); // address, empty
        var port = reader.ReadInt32();
        reader.ReadUInt32(); // query port, 0
        var hostName = reader.ReadString();
        var map = reader.ReadString();
        var gameType = reader.ReadString();
        var players = reader.ReadInt32();
        var maxPlayers = reader.ReadInt32();
        reader.ReadUInt32(); // ping

        var botLevel = "";

        if (ut2004)
        {
            reader.ReadUInt32(); // flags, 0: the master works them out
            botLevel = reader.ReadString();
        }

        return new Info(port, hostName, map, gameType, players, maxPlayers, botLevel);
    }

    /// <summary>Asks for info, rules and players at once and collects replies until complete or <paramref name="timeout"/>.</summary>
    public static async Task<Reply?> QueryAsync(IPEndPoint queryEndPoint, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var socket = UdpSockets.Bind(UdpSockets.AnyEndPoint(queryEndPoint.AddressFamily));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        var reply = new Reply();
        var buffer = new byte[8192];

        try
        {
            await socket.SendToAsync(Request(RequestType.Info), SocketFlags.None, queryEndPoint, cts.Token);
            await socket.SendToAsync(Request(RequestType.RulesAndPlayers), SocketFlags.None, queryEndPoint, cts.Token);

            while (!reply.IsComplete)
            {
                var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, queryEndPoint, cts.Token);

                if (((IPEndPoint)result.RemoteEndPoint).Address.Equals(queryEndPoint.Address))
                    reply.Add(buffer.AsMemory(0, result.ReceivedBytes).ToArray());
            }

            // Long rule or player lists come in several packets: take whatever follows closely.
            using var settle = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            settle.CancelAfter(TimeSpan.FromMilliseconds(100));

            while (true)
            {
                var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, queryEndPoint, settle.Token);

                if (((IPEndPoint)result.RemoteEndPoint).Address.Equals(queryEndPoint.Address))
                    reply.Add(buffer.AsMemory(0, result.ReceivedBytes).ToArray());
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return reply.Info is null ? null : reply;
        }
    }

    /// <summary>The query port a listing advertises, or the engine's default of game port + 1.</summary>
    public static IPEndPoint QueryEndPoint(GameServerRecord record) =>
        new(record.EndPoint.Address,
            int.TryParse(record.Properties.GetValueOrDefault("queryport"), out var port) && port is > 0 and <= 65535
                ? port
                : record.EndPoint.Port + 1);
}

/// <summary>Fills in listings from other masters with what the server itself reports, players included.</summary>
public sealed class UnrealQueryClient(IOptions<UnrealOptions> options) : IServerQueryClient
{
    public string Protocol => UnrealMasterProtocol.Protocol;

    public async Task<IReadOnlyDictionary<string, string>?> QueryAsync(GameServerRecord server, CancellationToken cancellationToken)
    {
        var endPoint = UnrealServerQuery.QueryEndPoint(server);
        var reply = await UnrealServerQuery.QueryAsync(endPoint, TimeSpan.FromMilliseconds(options.Value.QueryTimeoutMilliseconds), cancellationToken);
        return reply?.ToProperties(endPoint.Port);
    }
}
