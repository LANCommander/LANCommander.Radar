using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using static LANCommander.Radar.Protocols.HydroThunder.HydroThunderProtocol;

namespace LANCommander.Radar.Protocols.HydroThunder;

/// <summary>A datagram the lobby server wants sent.</summary>
/// <param name="Data">The packet.</param>
/// <param name="To">Where to.</param>
/// <param name="Lagged">True for traffic the simulated lag applies to: relayed game packets and keepalive acks.</param>
public readonly record struct LobbyDatagram(byte[] Data, IPEndPoint To, bool Lagged = false);

/// <summary>A snapshot of one lobby, for listings and the admin views.</summary>
public sealed record LobbySnapshot(
    uint Id,
    string Name,
    int MaxPlayers,
    int Delay,
    bool AutoDelay,
    bool Password,
    int Starts,
    DateTimeOffset CreatedAt,
    IReadOnlyList<LobbyMemberSnapshot> Members);

/// <summary>One member of a lobby. The address is for the admin view only; it is never listed publicly.</summary>
public sealed record LobbyMemberSnapshot(int Unit, string Name, IPEndPoint EndPoint, bool Owner);

/// <summary>
/// The lobby master and relay of <c>htmaster</c> (<c>port/server/lobby.c</c>, master mode), ported
/// command for command so the game can't tell the two apart. It owns no socket: a listener feeds it
/// packets with <see cref="Handle"/> and sends what it returns. Thread-safe.
/// </summary>
/// <remarks>
/// Lobbies sit in a fixed table, because a member's token carries its lobby's slot in its low 12
/// bits, as <c>htmaster</c>'s does. Only a member's own address may relay with its token; any other
/// address gets nothing, so a token seen on the wire can't be used to inject traffic from elsewhere.
/// </remarks>
public sealed class HydroThunderLobbyServer
{
    /// <summary><c>MAX_LOBBIES_LIMIT</c>: a token's low 12 bits index the lobby table.</summary>
    public const int MaxLobbiesLimit = 4096;

    /// <summary><c>SAY_MIN_MS</c>: a member's chat lines are taken at most this often; the rest are resent.</summary>
    private static readonly TimeSpan SayInterval = TimeSpan.FromMilliseconds(250);

    private readonly Lock _lock = new();
    private readonly Lobby?[] _lobbies;
    private readonly int _lobbiesPerAddress;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly string _secret;
    private uint _nextId;

    /// <param name="maxLobbies">Lobbies held at once, 1 to <see cref="MaxLobbiesLimit"/>.</param>
    /// <param name="lobbiesPerAddress">Lobbies one IP address may have created and still open (<c>LOBBIES_PER_IP</c>).</param>
    public HydroThunderLobbyServer(int maxLobbies, int lobbiesPerAddress, TimeProvider time, ILogger logger)
    {
        _lobbies = new Lobby?[Math.Clamp(maxLobbies, 1, MaxLobbiesLimit)];
        _lobbiesPerAddress = Math.Max(1, lobbiesPerAddress);
        _time = time;
        _logger = logger;
        _nextId = (uint)RandomNumberGenerator.GetInt32(900000) + 100000u;
        _secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
    }

    /// <summary>Raised, outside the server's lock, when a lobby opens, closes or changes.</summary>
    public event Action? Changed;

    /// <summary>Relayed game packets received from members.</summary>
    public long PacketsRelayed => Interlocked.Read(ref _packetsRelayed);

    /// <summary>Bytes of relayed game packets received from members.</summary>
    public long BytesRelayed => Interlocked.Read(ref _bytesRelayed);

    private long _packetsRelayed;
    private long _bytesRelayed;

    private sealed class Member
    {
        public uint Token;
        public uint Nonce;
        public required IPEndPoint EndPoint;
        public DateTimeOffset Last;
        public string Name = "";
        public uint SaySequence;
        public DateTimeOffset SayLast = DateTimeOffset.MinValue;
    }

    private sealed class ChatLine
    {
        public uint Id;
        public int Unit;
        public string Name = "";
        public string Text = "";
    }

    private sealed class Lobby
    {
        public uint Id;
        public string Name = "";
        public int Max;
        public int Delay;
        public bool AutoDelay;
        public string Verifier = "";
        public string GameOptions = "";
        public uint Version;
        public int Owner;
        public int Start;
        public required IPEndPoint Creator;
        public uint CreateNonce;
        public DateTimeOffset CreatedAt;
        public readonly Member?[] Members = new Member?[MaxUnits];
        public uint ChatId;
        public readonly ChatLine?[] Chat = new ChatLine?[ChatKeep];

        public int Count => Members.Count(m => m is not null);
    }

    /// <summary>Handles one packet from <paramref name="from"/>, and returns what to send.</summary>
    public IReadOnlyList<LobbyDatagram> Handle(ReadOnlySpan<byte> packet, IPEndPoint from)
    {
        var output = new List<LobbyDatagram>();
        var changed = false;

        lock (_lock)
        {
            if (TryParseOob(packet, out var line, out var info))
                changed = HandleOob(from, line, info, output);
            else if (IsEnvelope(packet))
                HandleData(from, packet, output);
        }

        if (changed)
            Changed?.Invoke();

        return output;
    }

    /// <summary>Drops members that have gone quiet (htmaster does this once a second), and returns what to send.</summary>
    public IReadOnlyList<LobbyDatagram> Sweep()
    {
        var output = new List<LobbyDatagram>();
        var changed = false;

        lock (_lock)
        {
            var now = _time.GetUtcNow();

            for (var i = 0; i < _lobbies.Length; i++)
                for (var u = 0; u < MaxUnits && _lobbies[i] is { } lobby; u++)
                    if (lobby.Members[u] is { } m && now - m.Last > MemberTimeout)
                    {
                        RemoveMember(i, u, "timed out", output);
                        changed = true;
                    }
        }

        if (changed)
            Changed?.Invoke();

        return output;
    }

    /// <summary>Tells every member it has been kicked and closes every lobby, as htmaster does when it exits.</summary>
    public IReadOnlyList<LobbyDatagram> Close()
    {
        var output = new List<LobbyDatagram>();

        lock (_lock)
        {
            for (var i = 0; i < _lobbies.Length; i++)
            {
                if (_lobbies[i] is not { } lobby)
                    continue;

                foreach (var m in lobby.Members)
                    if (m is not null)
                        output.Add(Text(m.EndPoint, $"kicked {m.Token:x8}"));

                _lobbies[i] = null;
            }
        }

        Changed?.Invoke();
        return output;
    }

    /// <summary>Removes a lobby, telling its members they were kicked. For the admin view.</summary>
    public IReadOnlyList<LobbyDatagram> CloseLobby(uint id)
    {
        var output = new List<LobbyDatagram>();

        lock (_lock)
        {
            var index = Array.FindIndex(_lobbies, l => l?.Id == id);

            if (index < 0)
                return output;

            foreach (var m in _lobbies[index]!.Members)
                if (m is not null)
                    output.Add(Text(m.EndPoint, $"kicked {m.Token:x8}"));

            _logger.LogInformation("Lobby {Id} '{Name}' closed by an administrator", id, _lobbies[index]!.Name);
            _lobbies[index] = null;
        }

        Changed?.Invoke();
        return output;
    }

    public IReadOnlyList<LobbySnapshot> GetLobbies()
    {
        lock (_lock)
        {
            return _lobbies.OfType<Lobby>()
                .Select(l => new LobbySnapshot(
                    l.Id, l.Name, l.Max, l.Delay, l.AutoDelay, l.Verifier.Length > 0, l.Start, l.CreatedAt,
                    l.Members.Select((m, u) => (m, u)).Where(x => x.m is not null)
                        .Select(x => new LobbyMemberSnapshot(x.u, x.m!.Name, x.m.EndPoint, x.u == l.Owner)).ToList()))
                .ToList();
        }
    }

    #region Commands

    /// <returns>True when a lobby opened, closed or changed.</returns>
    private bool HandleOob(IPEndPoint from, string line, string info, List<LobbyDatagram> output)
    {
        // strtok on spaces, at most 8 words
        var argv = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(8).ToArray();

        if (argv.Length == 0)
            return false;

        var command = argv[0];

        switch (command)
        {
            case "getinfo" when argv.Length >= 2:
            {
                // The master has no lobby 0, so a getinfo without one (a LAN probe) goes unanswered, as it does from htmaster.
                if (LobbyById(argv.Length >= 3 ? StrToUInt(argv[2], 10) : 0) is not { } lobby)
                    return false;

                var challenge = Sanitize(argv[1]);
                output.Add(Text(from, $"infoResponse\n\\challenge\\{(challenge.Length > 32 ? challenge[..32] : challenge)}{LobbyInfo(lobby)}"));
                return false;
            }

            case "getservers":
                GetServers(from, argv, output);
                return false;

            case "getserversInfo":
                GetServersInfo(from, argv, output);
                return false;

            case "createLobby" when argv.Length >= 2:
                return Create(from, argv[1], info, output);

            case "join" when argv.Length >= 3:
                return Join(from, argv[1], argv[2], argv.Length >= 4 ? argv[3] : null, info, output);

            case "keepalive" or "getmembers" or "leave" or "startGame" or "say" or "getchat" when argv.Length >= 2:
                return MemberCommand(from, argv, info, output);

            default:
                return false;
        }
    }

    private bool MemberCommand(IPEndPoint from, string[] argv, string info, List<LobbyDatagram> output)
    {
        var command = argv[0];

        if (MemberByToken(StrToUInt(argv[1], 16), out var index) is not { } found)
        {
            output.Add(Text(from, $"kicked {argv[1]}"));
            return false;
        }

        var (lobby, unit) = found;
        var m = lobby.Members[unit]!;

        if (command == "leave")
        {
            output.Add(Text(from, "leaveAck"));
            RemoveMember(index, unit, "left", output);
            return true;
        }

        if (!m.EndPoint.Equals(from))
        {
            _logger.LogInformation("Lobby {Id} '{Name}': unit {Unit} moved {Old} -> {New}", lobby.Id, lobby.Name, unit + 1, m.EndPoint, from);
            m.EndPoint = from;
        }

        m.Last = _time.GetUtcNow();

        switch (command)
        {
            case "keepalive":
            {
                output.Add(Text(from, $"keepaliveAck {(argv.Length >= 3 ? argv[2] : "0")} {lobby.Version} {lobby.ChatId}") with { Lagged = true });

                // A member renamed itself. The name rides on every keepalive, so a lost one heals.
                if (InfoGet(info, "name", MaxNameLength) is { Length: > 0 } name && name != m.Name)
                {
                    _logger.LogInformation("Lobby {Id} '{Name}': unit {Unit} renamed {Old} -> {New}", lobby.Id, lobby.Name, unit + 1, m.Name, name);
                    m.Name = name;
                    lobby.Version++;
                    PushMembers(lobby, output);
                    return true;
                }

                return false;
            }

            case "say":
                if (argv.Length >= 3 && Say(lobby, unit, StrToUInt(argv[2], 10), info, output))
                    output.Add(Text(from, $"sayAck {argv[2]}"));

                return false;

            case "getchat":
                SendChatLog(from, lobby, argv.Length >= 3 ? StrToUInt(argv[2], 10) : 0, output);
                return false;

            case "startGame":
                // argv[2] is the start number wanted (the last seen + 1), so a retransmit doesn't start twice.
                if (unit != lobby.Owner || argv.Length < 3)
                {
                    _logger.LogDebug("Lobby {Id} '{Name}': unit {Unit} isn't the owner, can't start", lobby.Id, lobby.Name, unit + 1);
                }
                else if (Atoi(argv[2]) == lobby.Start + 1)
                {
                    lobby.Start++;
                    lobby.Version++;
                    _logger.LogInformation("Lobby {Id} '{Name}': unit {Unit} starts the game ({Start})", lobby.Id, lobby.Name, unit + 1, lobby.Start);
                    PushMembers(lobby, output);
                    return true;
                }

                break;
        }

        // getmembers, and a startGame that started nothing
        output.Add(Text(from, MembersText(lobby)));
        return false;
    }

    private bool Create(IPEndPoint from, string nonceText, string info, List<LobbyDatagram> output)
    {
        var nonce = StrToUInt(nonceText, 16);

        // A repeat of a create we already answered gets the same answer.
        foreach (var existing in _lobbies)
            if (existing is { Members: [{ } first, ..] } && existing.CreateNonce == nonce && existing.Creator.Equals(from) && first.Nonce == nonce)
            {
                output.Add(Joined(from, "createResponse", nonceText, existing, 0));
                return false;
            }

        if (InfoGetInt(info, "protocol", 0) != LobbyProtocol)
        {
            output.Add(Reject(from, nonceText, "protocol"));
            return false;
        }

        if (_lobbies.Count(l => l is not null && l.Creator.Address.Equals(from.Address)) >= _lobbiesPerAddress)
        {
            output.Add(Reject(from, nonceText, "limit"));
            return false;
        }

        var index = Array.IndexOf(_lobbies, null);

        if (index < 0)
        {
            output.Add(Reject(from, nonceText, "busy"));
            return false;
        }

        var id = _nextId++;

        if (id == 0)
            id = _nextId++;

        var now = _time.GetUtcNow();
        var lobby = new Lobby
        {
            Id = id,
            Name = InfoGet(info, "hostname", MaxLobbyNameLength) ?? "",
            Max = Math.Clamp(InfoGetInt(info, "sv_maxclients", MaxUnits), 2, MaxUnits),
            Delay = Math.Clamp(InfoGetInt(info, "delay", 1), 1, 6),
            AutoDelay = InfoGetInt(info, "auto", 0) != 0,
            Verifier = InfoGet(info, "verifier", MaxVerifierLength) ?? "",
            GameOptions = Sanitize(InfoGet(info, "gopts", MaxGameOptionsLength) ?? ""),
            Creator = from,
            CreateNonce = nonce,
            CreatedAt = now,
        };

        if (lobby.Name.Length == 0)
            lobby.Name = $"LOBBY {id % 1000}";

        lobby.Members[0] = new Member
        {
            Token = NewToken(index),
            Nonce = nonce,
            EndPoint = from,
            Last = now,
            Name = InfoGet(info, "name", MaxNameLength) ?? "",
        };

        _lobbies[index] = lobby;

        _logger.LogInformation("Lobby {Id} '{Name}' created by {Player} ({EndPoint}), max {Max}{Password}",
            lobby.Id, lobby.Name, lobby.Members[0]!.Name, from, lobby.Max, lobby.Verifier.Length > 0 ? ", password" : "");

        output.Add(Joined(from, "createResponse", nonceText, lobby, 0));
        PushMembers(lobby, output);
        return true;
    }

    private bool Join(IPEndPoint from, string lobbyText, string nonceText, string? proof, string info, List<LobbyDatagram> output)
    {
        var nonce = StrToUInt(nonceText, 16);
        var index = IndexById(StrToUInt(lobbyText, 10));

        if (index < 0)
        {
            output.Add(Reject(from, nonceText, "closed"));
            return false;
        }

        var lobby = _lobbies[index]!;

        // A repeat of a join we already answered gets the same answer.
        for (var u = 0; u < MaxUnits; u++)
            if (lobby.Members[u] is { } existing && existing.Nonce == nonce && existing.EndPoint.Equals(from))
            {
                output.Add(Joined(from, "joinResponse", nonceText, lobby, u));
                return false;
            }

        var salt = Salt(from, nonceText, lobby.Id);

        if (proof is null)
        {
            output.Add(Text(from, $"challengeResponse {nonceText} {salt}"));
            return false;
        }

        if (InfoGetInt(info, "protocol", 0) != LobbyProtocol)
        {
            output.Add(Reject(from, nonceText, "protocol"));
            return false;
        }

        if (lobby.Verifier.Length > 0 && Proof(salt, lobby.Verifier) != proof)
        {
            _logger.LogInformation("Lobby {Id} '{Name}': wrong password from {EndPoint}", lobby.Id, lobby.Name, from);
            output.Add(Reject(from, nonceText, "password"));
            return false;
        }

        var unit = lobby.Count < lobby.Max ? Array.IndexOf(lobby.Members, null) : -1;

        if (unit < 0)
        {
            output.Add(Reject(from, nonceText, "full"));
            return false;
        }

        lobby.Members[unit] = new Member
        {
            Token = NewToken(index),
            Nonce = nonce,
            EndPoint = from,
            Last = _time.GetUtcNow(),
            Name = InfoGet(info, "name", MaxNameLength) ?? "",
        };

        lobby.Version++;

        _logger.LogInformation("Lobby {Id} '{Name}': unit {Unit} is {Player} ({EndPoint}), {Count}/{Max}",
            lobby.Id, lobby.Name, unit + 1, lobby.Members[unit]!.Name, from, lobby.Count, lobby.Max);

        output.Add(Joined(from, "joinResponse", nonceText, lobby, unit));
        PushMembers(lobby, output);
        return true;
    }

    /// <summary><c>getservers HydroThunder 1 [full] [empty]</c>: a Quake 3-style list whose records are lobby ids, not addresses.</summary>
    private void GetServers(IPEndPoint from, string[] argv, List<LobbyDatagram> output)
    {
        if (argv.Length < 3 || argv[1] != GameName || Atoi(argv[2]) != LobbyProtocol)
            return;

        var full = argv.Skip(3).Contains("full");
        var empty = argv.Skip(3).Contains("empty");
        var header = Oob("getserversResponse");
        var packet = new List<byte>(MaxDatagram);
        packet.AddRange(header);

        foreach (var lobby in _lobbies)
        {
            var count = lobby?.Count ?? 0;

            if (lobby is null || (!full && count >= lobby.Max) || (!empty && count == 0))
                continue;

            if (packet.Count + 7 + 7 > MaxDatagram)
            {
                output.Add(new LobbyDatagram([.. packet], from));
                packet.Clear();
                packet.AddRange(header);
            }

            var entry = new byte[7];
            entry[0] = (byte)'\\';
            BinaryPrimitives.WriteUInt32BigEndian(entry.AsSpan(1), lobby.Id);
            packet.AddRange(entry);
        }

        packet.AddRange("\\EOT\0\0\0"u8.ToArray());
        output.Add(new LobbyDatagram([.. packet], from));
    }

    /// <summary><c>getserversInfo 1 &lt;challenge&gt;</c>: every lobby's info, one per line, in pages of a datagram each.</summary>
    private void GetServersInfo(IPEndPoint from, string[] argv, List<LobbyDatagram> output)
    {
        if (argv.Length < 3 || Atoi(argv[1]) != LobbyProtocol)
            return;

        var challenge = argv[2];
        var lines = new StringBuilder();
        var page = 0;

        // As htmaster: the info buffer is a datagram, with 80 bytes kept back for the header.
        for (var i = 0; i <= _lobbies.Length; i++)
        {
            var last = i == _lobbies.Length;
            var info = "";

            if (!last)
            {
                if (_lobbies[i] is not { } lobby)
                    continue;

                info = LobbyInfo(lobby);
            }

            if (last || lines.Length + info.Length + 1 + 80 > MaxDatagram)
            {
                output.Add(Text(from, $"getserversInfoResponse {challenge} {page++} {(last ? 1 : 0)}\n{lines}"));
                lines.Clear();
            }

            if (!last)
                lines.Append(info).Append('\n');
        }
    }

    /// <returns>True when the member's line was taken (or already had been), so it can be acked.</returns>
    private bool Say(Lobby lobby, int unit, uint sequence, string info, List<LobbyDatagram> output)
    {
        var m = lobby.Members[unit]!;

        if (sequence <= m.SaySequence)
            return true; // a resend of a line we have

        var now = _time.GetUtcNow();

        if (now - m.SayLast < SayInterval)
            return false; // too fast: not acked, so the client resends it

        var text = Sanitize(InfoGet(info, "text", MaxChatLength) ?? "");
        m.SaySequence = sequence;
        m.SayLast = now;

        if (text.Length == 0)
            return true;

        var line = new ChatLine { Id = ++lobby.ChatId, Unit = unit, Name = m.Name, Text = text };
        lobby.Chat[line.Id % ChatKeep] = line;

        _logger.LogInformation("Lobby {Id} '{Name}': <{Player}> {Text}", lobby.Id, lobby.Name, line.Name, line.Text);

        var push = $"chat push\n{ChatLineInfo(line)}";

        foreach (var member in lobby.Members)
            if (member is not null)
                output.Add(Text(member.EndPoint, push));

        return true;
    }

    /// <summary><c>getchat</c>: the lines after <paramref name="since"/>, oldest first, as many as fit one datagram (the client asks again while it's behind).</summary>
    private static void SendChatLog(IPEndPoint to, Lobby lobby, uint since, List<LobbyDatagram> output)
    {
        const int capacity = MaxDatagram - 8;
        var message = new StringBuilder("chat log");
        var first = lobby.ChatId > ChatKeep ? lobby.ChatId - ChatKeep + 1 : 1;

        if (since + 1 > first)
            first = since + 1;

        for (var id = first; id <= lobby.ChatId && id != 0; id++)
        {
            var line = lobby.Chat[id % ChatKeep] is { } c ? ChatLineInfo(c) : "";

            if (message.Length + 1 + line.Length >= capacity)
                break;

            message.Append('\n').Append(line);
        }

        output.Add(Text(to, message.ToString()));
    }

    #endregion

    #region Relay

    private void HandleData(IPEndPoint from, ReadOnlySpan<byte> packet, List<LobbyDatagram> output)
    {
        var token = BinaryPrimitives.ReadUInt32LittleEndian(packet[TokenOffset..]);

        if (MemberByToken(token, out _) is not { } found)
        {
            _logger.LogTrace("Data with unknown token {Token:x8} from {EndPoint}", token, from);
            return;
        }

        var (lobby, unit) = found;
        var m = lobby.Members[unit]!;

        if (!m.EndPoint.Equals(from))
        {
            _logger.LogTrace("Data for unit {Unit} from {EndPoint}, expected {Expected}", unit + 1, from, m.EndPoint);
            return;
        }

        m.Last = _time.GetUtcNow();
        Interlocked.Increment(ref _packetsRelayed);
        Interlocked.Add(ref _bytesRelayed, packet.Length);

        // The relay names the sender by its lobby unit and never passes a token on.
        var relayed = packet.ToArray();
        relayed[UnitOffset] = (byte)unit;
        BinaryPrimitives.WriteUInt32LittleEndian(relayed.AsSpan(TokenOffset), 0);

        var destination = relayed[DestinationOffset];

        if (destination == DestinationAll)
        {
            for (var k = 0; k < MaxUnits; k++)
                if (k != unit && lobby.Members[k] is { } other)
                    output.Add(new LobbyDatagram(relayed, other.EndPoint, true));
        }
        else if (destination < MaxUnits && destination != unit && lobby.Members[destination] is { } target)
        {
            output.Add(new LobbyDatagram(relayed, target.EndPoint, true));
        }
    }

    #endregion

    #region Helpers

    private Lobby? LobbyById(uint id) => IndexById(id) is >= 0 and var i ? _lobbies[i] : null;

    private int IndexById(uint id) => Array.FindIndex(_lobbies, l => l is not null && l.Id == id);

    private (Lobby Lobby, int Unit)? MemberByToken(uint token, out int index)
    {
        index = (int)(token & 0xfffu);

        if (token == 0 || index >= _lobbies.Length || _lobbies[index] is not { } lobby)
            return null;

        for (var u = 0; u < MaxUnits; u++)
            if (lobby.Members[u]?.Token == token)
                return (lobby, u);

        return null;
    }

    private void RemoveMember(int index, int unit, string why, List<LobbyDatagram> output)
    {
        var lobby = _lobbies[index]!;
        var m = lobby.Members[unit]!;

        _logger.LogInformation("Lobby {Id} '{Name}': unit {Unit} ({Player}, {EndPoint}) {Why}", lobby.Id, lobby.Name, unit + 1, m.Name, m.EndPoint, why);

        lobby.Members[unit] = null;
        lobby.Version++;

        if (lobby.Count == 0)
        {
            _logger.LogInformation("Lobby {Id} '{Name}' closed", lobby.Id, lobby.Name);
            _lobbies[index] = null;
            return;
        }

        if (unit == lobby.Owner)
            lobby.Owner = Array.FindIndex(lobby.Members, x => x is not null);

        PushMembers(lobby, output);
    }

    private static uint NewToken(int index)
    {
        uint random;

        do
            random = BinaryPrimitives.ReadUInt32LittleEndian(RandomNumberGenerator.GetBytes(4)) & 0xfffff000u;
        while (random == 0);

        return random | (uint)index;
    }

    /// <summary>The salt a joining player hashes the lobby's verifier with: tied to its address, its nonce and the lobby.</summary>
    private string Salt(IPEndPoint from, string nonce, uint lobby) =>
        Sha256Hex(_secret, $"{from}:{nonce}:{lobby}")[..16];

    private static string LobbyInfo(Lobby lobby)
    {
        var info = new StringBuilder();
        InfoSet(info, "hostname", lobby.Name);
        InfoSet(info, "gamename", GameName);
        InfoSet(info, "protocol", LobbyProtocol);
        InfoSet(info, "clients", lobby.Count);
        InfoSet(info, "sv_maxclients", lobby.Max);
        InfoSet(info, "g_needpass", lobby.Verifier.Length > 0 ? 1 : 0);
        InfoSet(info, "delay", lobby.Delay);

        if (lobby.AutoDelay)
            InfoSet(info, "auto", 1);

        InfoSet(info, "lobby", lobby.Id.ToString(CultureInfo.InvariantCulture));
        return info.ToString();
    }

    private static string MembersText(Lobby lobby)
    {
        var info = new StringBuilder();
        InfoSet(info, "lobby", lobby.Id.ToString(CultureInfo.InvariantCulture));
        InfoSet(info, "hostname", lobby.Name);
        InfoSet(info, "clients", lobby.Count);
        InfoSet(info, "sv_maxclients", lobby.Max);
        InfoSet(info, "ver", (int)lobby.Version);
        InfoSet(info, "owner", lobby.Owner);
        InfoSet(info, "start", lobby.Start);
        InfoSet(info, "chat", (int)lobby.ChatId);

        for (var u = 0; u < MaxUnits; u++)
            if (lobby.Members[u] is { } m)
                InfoSet(info, $"n{u}", m.Name);

        return $"members\n{info}";
    }

    private static void PushMembers(Lobby lobby, List<LobbyDatagram> output)
    {
        var text = MembersText(lobby);

        foreach (var m in lobby.Members)
            if (m is not null)
                output.Add(Text(m.EndPoint, text));
    }

    private static string ChatLineInfo(ChatLine line)
    {
        var info = new StringBuilder();
        InfoSet(info, "id", (int)line.Id);
        InfoSet(info, "unit", line.Unit);
        InfoSet(info, "name", line.Name);
        InfoSet(info, "text", line.Text);
        return info.ToString();
    }

    private static LobbyDatagram Joined(IPEndPoint to, string command, string nonce, Lobby lobby, int unit)
    {
        var info = new StringBuilder();
        InfoSet(info, "lobby", lobby.Id.ToString(CultureInfo.InvariantCulture));
        InfoSet(info, "unit", unit);
        InfoSet(info, "token", lobby.Members[unit]!.Token.ToString("x8", CultureInfo.InvariantCulture));
        InfoSet(info, "hostname", lobby.Name);
        InfoSet(info, "sv_maxclients", lobby.Max);
        InfoSet(info, "delay", lobby.Delay);

        if (lobby.AutoDelay)
            InfoSet(info, "auto", 1);

        if (lobby.GameOptions.Length > 0)
            InfoSet(info, "gopts", lobby.GameOptions);

        return Text(to, $"{command} {nonce}\n{info}");
    }

    private static LobbyDatagram Reject(IPEndPoint to, string nonce, string why)
    {
        var text = $"joinRejected {nonce} {why}";
        return Text(to, text.Length > 95 ? text[..95] : text);
    }

    private static LobbyDatagram Text(IPEndPoint to, string text) => new(Oob(text), to);

    #endregion
}
