using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.GameSpy.Presence;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.GameSpy.Peerchat;

/// <summary>Room occupancy, for the SB v2 group list.</summary>
public interface IPeerchatRooms
{
    int MemberCount(string channel);
}

/// <summary>
/// tcp/6667, peerchat.gamespy.com: GameSpy's IRC server, which the Peer SDK uses for game lobbies
/// (<c>#GSP!game</c>), group rooms (<c>#GPG!id</c>) and staging rooms (<c>#GSP!game!M...M</c>)
/// where players gather before the host launches. After a plaintext <c>CRYPT</c> handshake both
/// directions are encrypted with <see cref="PeerchatCipher"/>, keyed with the game's secret key.
///
/// On top of IRC it keeps key/value pairs per user, per user in a channel, and per channel.
/// Setting a <c>b_</c> key broadcasts it to the room. The SDK checks reply parameter counts
/// exactly, so every numeric here has to match what its handlers expect.
/// </summary>
public sealed class PeerchatServer(
    IGameCatalog catalog,
    IOptions<GameSpyOptions> options,
    ILogger<PeerchatServer> logger,
    GpAccountStore? accounts = null,
    IPeerchatChannelPolicy? channelPolicy = null,
    IGpSessions? sessions = null) : BackgroundService, IPeerchatRooms
{
    private const string ServerName = "s";
    private const int MaxLineLength = 4096;
    private const int MaxKeys = 64;
    private const int MaxValueLength = 1024;
    private const int OutboxCapacity = 4096;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(6);
    private static readonly TimeSpan RegistrationTimeout = TimeSpan.FromSeconds(60);

    private readonly GameSpyOptions _options = options.Value;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Client> _nicks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Room> _rooms = new(StringComparer.OrdinalIgnoreCase);
    private TcpListener? _listener;

    public IPEndPoint? LocalEndPoint => _listener?.LocalEndpoint as IPEndPoint;

    public int UserCount
    {
        get { lock (_lock) return _nicks.Count; }
    }

    public int MemberCount(string channel)
    {
        lock (_lock)
            return _rooms.TryGetValue(channel, out var room) ? room.Members.Count : 0;
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _listener = new TcpListener(IPAddress.Any, _options.PeerchatPort);
        _listener.Start();
        logger.LogInformation("GameSpy Peerchat on tcp/{Port}", LocalEndPoint!.Port);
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
            TcpClient tcp;

            try
            {
                tcp = await _listener!.AcceptTcpClientAsync(stoppingToken);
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

            _ = RunClientAsync(tcp, stoppingToken);
        }
    }

    #region Connection

    private async Task RunClientAsync(TcpClient tcp, CancellationToken stoppingToken)
    {
        using var _ = tcp;
        using var session = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var client = new Client(tcp, session);

        if (logger.IsEnabled(LogLevel.Trace))
            client.Trace = text => logger.LogTrace("Peerchat {Remote} -> {Line}", client.Remote, text.TrimEnd());
        var writer = client.WriteLoopAsync(session.Token);
        string reason = "Connection closed";

        try
        {
            var stream = tcp.GetStream();
            var buffer = new byte[4096];
            var line = new List<byte>(256);

            while (!session.IsCancellationRequested)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
                idle.CancelAfter(client.Registered ? IdleTimeout : RegistrationTimeout);

                var read = await stream.ReadAsync(buffer, idle.Token);

                if (read == 0)
                    break;

                // Byte by byte: a CRYPT line switches decryption on for the bytes right after it.
                for (var i = 0; i < read && !session.IsCancellationRequested; i++)
                {
                    var b = client.In is { } cipher ? cipher.Apply(buffer[i]) : buffer[i];

                    if (b != '\n')
                    {
                        if (line.Count >= MaxLineLength)
                            throw new InvalidDataException("Line too long");

                        line.Add(b);
                        continue;
                    }

                    var text = GameSpyText.Encoding.GetString(line.ToArray()).TrimEnd('\r');
                    line.Clear();

                    if (text.Length > 0)
                        HandleLine(client, IrcLine.Parse(text));
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or InvalidDataException or ObjectDisposedException)
        {
            reason = ex is OperationCanceledException && !stoppingToken.IsCancellationRequested ? "Ping timeout" : reason;
            logger.LogDebug("Peerchat connection from {Remote} ended: {Reason}", client.Remote, ex.GetType().Name);
        }
        finally
        {
            Disconnect(client, client.QuitReason ?? reason);
            client.Outbox.Writer.TryComplete();
            await writer.ContinueWith(_ => { }, TaskScheduler.Default);
        }
    }

    private void Disconnect(Client client, string reason)
    {
        lock (_lock)
        {
            if (client.Registered)
            {
                var quit = Line(client.Prefix, "QUIT", [reason], trailing: true);

                foreach (var peer in Peers(client))
                    peer.Send(quit);
            }

            foreach (var room in client.Rooms.ToList())
                Leave(client, room);

            if (_nicks.TryGetValue(client.Nick, out var owner) && owner == client)
                _nicks.Remove(client.Nick);
        }
    }

    #endregion

    #region Dispatch

    private void HandleLine(Client client, IrcLine line)
    {
        if (logger.IsEnabled(LogLevel.Trace))
            logger.LogTrace("Peerchat {Remote} <- {Command} {Parameters}", client.Remote, line.Command,
                line.Command is "LOGIN" or "REGISTERNICK" ? "***" : string.Join(" | ", line.Parameters));

        lock (_lock)
        {
            switch (line.Command)
            {
                case "CRYPT": Crypt(client, line); return;
                case "USRIP": client.Send(Line(ServerName, "302", ["", $"=+@{client.Address}"], trailing: true)); return;
                case "LOGIN": Login(client, line); return;
                case "LOGINPREAUTH": client.Send(Numeric(client, "708", "Pre-authenticated logins are not supported")); return;
                case "USER": User(client, line); return;
                case "NICK": Nick(client, line); return;
                case "PING": client.Send(Line(ServerName, "PONG", [ServerName, line[0]], trailing: true)); return;
                case "PONG": return;
                case "QUIT":
                    client.QuitReason = line.Count > 0 ? $"Quit: {line[0]}" : "Quit";
                    client.Close();
                    return;
                case "CDKEY": client.Send(Numeric(client, "706", "1", "Authenticated")); return;
                case "REGISTERNICK": RegisterNick(client, line); return;
            }

            if (!client.Registered)
            {
                client.Send(Numeric(client, "451", "You have not registered"));
                return;
            }

            switch (line.Command)
            {
                case "JOIN": Join(client, line); break;
                case "PART": Part(client, line); break;
                case "KICK": Kick(client, line); break;
                case "PRIVMSG" or "NOTICE" or "UTM" or "ATM": Relay(client, line); break;
                case "MODE": Mode(client, line); break;
                case "TOPIC": Topic(client, line); break;
                case "NAMES": Names(client, line[0]); break;
                case "WHO": Who(client, line[0]); break;
                case "WHOIS": Whois(client, line[0]); break;
                case "LIST": List(client, line.Count > 0 ? line[0] : "*", int.MaxValue); break;
                case "LISTLIMIT": List(client, line.Count > 1 ? line[1] : "*", int.TryParse(line[0], out var max) ? max : int.MaxValue); break;
                case "AWAY":
                    client.Away = line.Count > 0 && line[0].Length > 0;
                    client.Send(client.Away ? Numeric(client, "306", "You have been marked as being away") : Numeric(client, "305", "You are no longer marked as being away"));
                    break;
                case "SETKEY": SetKeys(client.Keys, line[^1]); break;
                case "GETKEY": GetKey(client, line); break;
                case "SETCKEY": SetChannelUserKey(client, line); break;
                case "GETCKEY": GetChannelUserKey(client, line); break;
                case "SETCHANKEY": SetChannelKey(client, line); break;
                case "GETCHANKEY": GetChannelKey(client, line); break;
                case "SETGROUP" when FindRoom(client, line[0]) is { } room && IsOp(client, room):
                    room.Keys["groupname"] = line[1];
                    break;
                case "SETGROUP" or "GETUDPRELAY" or "USERHOST" or "ISON":
                    break;
                default:
                    client.Send(Numeric(client, "421", line.Command, "Unknown command"));
                    break;
            }
        }
    }

    #endregion

    #region Registration

    /// <summary>
    /// <c>CRYPT des 1 &lt;gamename&gt;</c>: answer in plaintext with the two challenges, then
    /// encrypt everything after it. The first key encrypts what the client sends.
    /// </summary>
    private void Crypt(Client client, IrcLine line)
    {
        if (client.In is not null || line.Count < 3)
            return;

        var game = line[2];
        var secretKey = catalog.Find(GameSpyOptions.Protocol, game)?.SecretKey;

        if (string.IsNullOrEmpty(secretKey))
        {
            logger.LogInformation("Peerchat client {Remote} asked for unknown game {Game}; add its secret key to the catalog", client.Remote, game);
            client.Send(Line(null, "ERROR", [$"Unknown game {game}"], trailing: true));
            client.Close();
            return;
        }

        var clientKey = GameSpyText.RandomChallenge(16);
        var serverKey = GameSpyText.RandomChallenge(16);

        client.Send(Line(ServerName, "705", ["*", clientKey, serverKey], trailing: false));
        client.Out = new PeerchatCipher(serverKey, secretKey);
        client.In = new PeerchatCipher(clientKey, secretKey);
        client.Game = game;
    }

    /// <summary>
    /// <c>LOGIN &lt;namespace&gt; &lt;uniquenick&gt; &lt;md5(password)&gt;</c>, or with <c>*</c> and
    /// a trailing <c>nick@email</c>: checked against the GameSpy Presence accounts.
    /// </summary>
    private void Login(Client client, IrcLine line)
    {
        GpProfile? profile = null;
        GpUser? user = null;

        if (accounts is not null && line.Count >= 3)
        {
            if (line[1] != "*")
            {
                profile = accounts.FindByUniqueNick(line[1], int.TryParse(line[0], out var ns) ? ns : 0);
            }
            else if (line.Count >= 4 && line[3].IndexOf('@') is > 0 and var at)
            {
                user = accounts.FindUser(line[3][(at + 1)..]);
                profile = user is null ? null : accounts.FindProfile(user, line[3][..at]);
            }

            user ??= profile is null ? null : accounts.FindUser(profile.UserId);
        }

        if (profile is null || user is null ||
            !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(user.PasswordMd5), Encoding.ASCII.GetBytes(line[2].ToLowerInvariant())))
        {
            client.Send(Numeric(client, "708", "Invalid login information"));
            return;
        }

        client.Profile = profile;
        client.UserId = user.Id;
        client.Send(Line(ServerName, "707", [client.Nick, user.Id.ToString(), profile.Id.ToString()], trailing: false));
    }

    private void RegisterNick(Client client, IrcLine line)
    {
        var wanted = line[1];

        if (accounts is not null && client.Profile is { } profile && wanted.Length > 0 && accounts.SetUniqueNick(profile, wanted))
            return;

        var suggestions = Enumerable.Range(1, 100).Select(i => $"{wanted}{i}")
            .Where(n => accounts?.FindByUniqueNick(n) is null).Take(3).ToList();

        client.Send(Line(ServerName, "711", [client.Nick, suggestions.Count.ToString(), string.Join('\\', suggestions), "Unique nick is not available"], trailing: true));
    }

    /// <summary><c>USER &lt;X..X|profileid&gt; &lt;host&gt; &lt;server&gt; :&lt;realname&gt;</c>, kept verbatim.</summary>
    private void User(Client client, IrcLine line)
    {
        if (client.Registered || line.Count < 1)
            return;

        client.User = Sanitize(line[0], 128);
        client.RealName = line.Count >= 4 ? Sanitize(line[3], 128) : "";
        CompleteRegistration(client);
    }

    private void Nick(Client client, IrcLine line)
    {
        var wanted = line[0];

        // "NICK *": use the uniquenick of the profile logged in with LOGIN.
        if (wanted == "*")
        {
            if (client.Profile is not { UniqueNick.Length: > 0 } profile)
            {
                client.Send(Numeric(client, "709", "No unique nick"));
                return;
            }

            wanted = profile.UniqueNick;
        }

        if (!ValidNick(wanted))
        {
            client.Send(Line(ServerName, "432", [client.Nick, wanted, "Erroneous nickname"], trailing: true));
            return;
        }

        if (_nicks.TryGetValue(wanted, out var holder) && holder != client)
        {
            client.Send(Line(ServerName, "433", [client.Nick, wanted, "Nickname is already in use"], trailing: true));
            return;
        }

        if (client.Registered)
        {
            var change = Line(client.Prefix, "NICK", [wanted], trailing: false);
            client.Send(change);

            foreach (var peer in Peers(client))
                peer.Send(change);
        }

        if (_nicks.TryGetValue(client.Nick, out var old) && old == client)
            _nicks.Remove(client.Nick);

        client.Nick = wanted;
        _nicks[wanted] = client;
        CompleteRegistration(client);
    }

    private void CompleteRegistration(Client client)
    {
        if (client.Registered || client.Nick == "*" || client.User.Length == 0)
            return;

        client.Registered = true;
        client.Send(Numeric(client, "001", $"Welcome to the Matrix {client.Nick}"));
        client.Send(Numeric(client, "002", $"Your host is {ServerName}, running LANCommander Radar"));
        client.Send(Numeric(client, "003", "This server was created for LAN parties"));
        client.Send(Line(ServerName, "004", [client.Nick, ServerName, "1.0", "iq", "biklmnopqstvhe"], trailing: false));
        client.Send(Numeric(client, "375", "- Message of the day -"));
        client.Send(Numeric(client, "372", "- Welcome to the GameSpy lobby"));
        client.Send(Numeric(client, "376", "End of MOTD command"));
        logger.LogDebug("Peerchat: {Nick} connected from {Remote} ({Game})", client.Nick, client.Remote, client.Game ?? "plain");
    }

    /// <summary>The Chat SDK's own nick rules: under 21 characters, IRC-safe, no channel or prefix sigils first.</summary>
    internal static bool ValidNick(string nick)
    {
        if (nick.Length is 0 or > 20 || "@#+:".Contains(nick[0]))
            return false;

        foreach (var c in nick)
            if (!(char.IsAsciiLetterOrDigit(c) || "\"#$%&'()*+,-./:;<=>?@[]^_`{|}~\\".Contains(c)))
                return false;

        return true;
    }

    #endregion

    #region Rooms

    private void Join(Client client, IrcLine line)
    {
        var names = line[0].Split(',', StringSplitOptions.RemoveEmptyEntries);
        var keys = line.Count > 1 ? line[1].Split(',') : [];

        for (var i = 0; i < names.Length; i++)
        {
            var name = names[i];
            var key = i < keys.Length ? keys[i] : "";

            if (!name.StartsWith('#') || name.Length > 200 || name.IndexOfAny([' ', ',', '\a']) >= 0)
            {
                client.Send(Line(ServerName, "403", [client.Nick, name, "No such channel"], trailing: true));
                continue;
            }

            // An owned room (an Arcade user room) starts with its saved settings no matter who
            // shows up first, and the owner gets in past the key and limit.
            var rule = channelPolicy?.Find(name);
            var owner = rule is not null && ProfileId(client) == rule.OwnerProfileId;
            var exists = _rooms.TryGetValue(name, out var room);
            room ??= NewRoom(name, rule);

            if (exists && room.Members.ContainsKey(client))
                continue;

            if (!owner)
            {
                if (room.Key is { } required && required != key)
                {
                    client.Send(Line(ServerName, "475", [client.Nick, room.Name, "Cannot join channel (+k)"], trailing: true));
                    continue;
                }

                if (room.Limit is { } limit && room.Members.Count >= limit)
                {
                    client.Send(Line(ServerName, "471", [client.Nick, room.Name, "Cannot join channel (+l)"], trailing: true));
                    continue;
                }

                if (room.Modes.Contains('i'))
                {
                    client.Send(Line(ServerName, "473", [client.Nick, room.Name, "Cannot join channel (+i)"], trailing: true));
                    continue;
                }
            }

            if (!exists)
                _rooms[name] = room;

            // Whoever creates a room runs it. Staging-room hosts set its topic, limit and key, and
            // clients only accept a game launch from an op. Owned rooms are run by their owner.
            var member = new Member { Op = rule is null ? room.Members.Count == 0 : owner };
            room.Members[client] = member;
            client.Rooms.Add(room);

            var join = Line(client.Prefix, "JOIN", [room.Name], trailing: false);

            foreach (var other in room.Members.Keys)
                if (other == client || !other.Quiet)
                    other.Send(join);

            if (room.Topic.Length > 0)
                client.Send(Line(ServerName, "332", [client.Nick, room.Name, room.Topic], trailing: true));

            Names(client, room.Name);
        }
    }

    private static Room NewRoom(string name, PeerchatChannelRule? rule)
    {
        var room = new Room(name);

        if (rule is null)
            return room;

        room.Topic = rule.Topic;
        room.Key = rule.Key;

        foreach (var mode in rule.Modes)
            room.Modes.Add(mode);

        return room;
    }

    /// <summary>
    /// The client's GP profile, from <c>LOGIN</c> or from the <c>|profileid</c> the Peer SDK puts
    /// in its USER name. We only trust the USER one while that profile is logged in to GP from
    /// the same address.
    /// </summary>
    private int? ProfileId(Client client)
    {
        if (client.Profile is { } profile)
            return profile.Id;

        var bar = client.User.LastIndexOf('|');

        if (bar >= 0 && int.TryParse(client.User.AsSpan(bar + 1), out var id) && id > 0 && sessions?.IsOnline(id, client.Address) == true)
            return id;

        return null;
    }

    private void Part(Client client, IrcLine line)
    {
        foreach (var name in line[0].Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (FindRoom(client, name) is not { } room)
            {
                client.Send(Line(ServerName, "442", [client.Nick, name, "You're not on that channel"], trailing: true));
                continue;
            }

            var part = Line(client.Prefix, "PART", [room.Name, line.Count > 1 ? line[1] : ""], trailing: true);

            foreach (var other in room.Members.Keys)
                if (other == client || !other.Quiet)
                    other.Send(part);

            Leave(client, room);
        }
    }

    private void Kick(Client client, IrcLine line)
    {
        if (FindRoom(client, line[0]) is not { } room)
            return;

        if (!IsOp(client, room))
        {
            client.Send(Line(ServerName, "482", [client.Nick, room.Name, "You're not channel operator"], trailing: true));
            return;
        }

        if (!_nicks.TryGetValue(line[1], out var target) || !room.Members.ContainsKey(target))
        {
            client.Send(Line(ServerName, "441", [client.Nick, line[1], room.Name, "They aren't on that channel"], trailing: true));
            return;
        }

        var kick = Line(client.Prefix, "KICK", [room.Name, target.Nick, line.Count > 2 ? line[2] : client.Nick], trailing: true);

        foreach (var other in room.Members.Keys)
            other.Send(kick);

        Leave(target, room);
    }

    /// <summary>Removes a member. Its per-room keys go with it, and the room goes away once it's empty.</summary>
    private void Leave(Client client, Room room)
    {
        room.Members.Remove(client);
        client.Rooms.Remove(room);

        if (room.Members.Count == 0)
            _rooms.Remove(room.Name);
    }

    /// <summary>PRIVMSG, NOTICE, and the GameSpy UTM/ATM game messages (e.g. GML, the game launch).</summary>
    private void Relay(Client client, IrcLine line)
    {
        if (line.Count < 2)
        {
            client.Send(Numeric(client, "412", "No text to send"));
            return;
        }

        var target = line[0];
        var message = Line(client.Prefix, line.Command, [target, line[1]], trailing: true);

        if (target.StartsWith('#'))
        {
            if (FindRoom(client, target) is not { } room)
            {
                client.Send(Line(ServerName, "404", [client.Nick, target, "Cannot send to channel"], trailing: true));
                return;
            }

            if (room.Modes.Contains('m') && room.Members[client] is { Op: false, Voice: false })
                return;

            foreach (var other in room.Members.Keys)
                if (other != client && !other.Quiet)
                    other.Send(message);
        }
        else if (_nicks.TryGetValue(target, out var recipient))
        {
            recipient.Send(message);
        }
        else
        {
            client.Send(Line(ServerName, "401", [client.Nick, target, "No such nick/channel"], trailing: true));
        }
    }

    private void Mode(Client client, IrcLine line)
    {
        var target = line[0];

        if (!target.StartsWith('#'))
        {
            // User modes: only +q/-q (quiet: no channel traffic) on yourself.
            if (!string.Equals(target, client.Nick, StringComparison.OrdinalIgnoreCase))
            {
                client.Send(Numeric(client, "502", "Cannot change mode for other users"));
                return;
            }

            if (line.Count > 1 && line[1].Contains('q'))
            {
                client.Quiet = line[1].StartsWith('+');
                client.Send(Line(client.Nick, "MODE", [client.Nick, client.Quiet ? "+q" : "-q"], trailing: false));
            }

            return;
        }

        if (!_rooms.TryGetValue(target, out var room))
        {
            client.Send(Line(ServerName, "403", [client.Nick, target, "No such channel"], trailing: true));
            return;
        }

        if (line.Count == 1)
        {
            client.Send(Line(ServerName, "324", [client.Nick, room.Name, .. room.ModeParameters()], trailing: false));
            return;
        }

        if (line[1] is "b" or "+b" && line.Count == 2)
        {
            client.Send(Line(ServerName, "368", [client.Nick, room.Name, "End of channel ban list"], trailing: true));
            return;
        }

        if (!IsOp(client, room))
        {
            client.Send(Line(ServerName, "482", [client.Nick, room.Name, "You're not channel operator"], trailing: true));
            return;
        }

        var applied = new StringBuilder();
        var arguments = new List<string>();
        var nextArgument = 2;
        var adding = true;
        char? lastSign = null;

        foreach (var c in line[1])
        {
            if (c is '+' or '-')
            {
                adding = c == '+';
                continue;
            }

            string? argument = null;

            // l takes an argument only when set; k, o, v and b always do.
            if ((c == 'l' && adding) || c is 'k' or 'o' or 'v' or 'b')
            {
                if (nextArgument >= line.Count)
                    continue;

                argument = line[nextArgument++];
            }

            if (!ApplyMode(room, c, adding, argument))
                continue;

            var sign = adding ? '+' : '-';

            if (lastSign != sign)
                applied.Append(sign);

            lastSign = sign;
            applied.Append(c);

            if (argument is not null)
                arguments.Add(argument);
        }

        if (applied.Length == 0)
            return;

        var mode = Line(client.Prefix, "MODE", [room.Name, applied.ToString(), .. arguments], trailing: false);

        foreach (var other in room.Members.Keys)
            other.Send(mode);
    }

    private bool ApplyMode(Room room, char mode, bool adding, string? argument)
    {
        switch (mode)
        {
            case 'l':
                if (adding && (!int.TryParse(argument, out var limit) || limit <= 0))
                    return false;

                room.Limit = adding ? int.Parse(argument!) : null;
                return true;

            case 'k':
                room.Key = adding ? argument : null;
                return true;

            case 'o' or 'v':
                if (argument is null || !_nicks.TryGetValue(argument, out var target) || !room.Members.TryGetValue(target, out var member))
                    return false;

                if (mode == 'o')
                    member.Op = adding;
                else
                    member.Voice = adding;

                return true;

            case 'b':
                return false; // no bans: a lobby has nobody to administer it

            case 'i' or 'm' or 'n' or 'p' or 's' or 't' or 'e' or 'u' or 'w':
                if (adding)
                    room.Modes.Add(mode);
                else
                    room.Modes.Remove(mode);

                return true;

            default:
                return false;
        }
    }

    private void Topic(Client client, IrcLine line)
    {
        if (!_rooms.TryGetValue(line[0], out var room))
        {
            client.Send(Line(ServerName, "403", [client.Nick, line[0], "No such channel"], trailing: true));
            return;
        }

        if (line.Count == 1)
        {
            client.Send(room.Topic.Length > 0
                ? Line(ServerName, "332", [client.Nick, room.Name, room.Topic], trailing: true)
                : Line(ServerName, "331", [client.Nick, room.Name, "No topic is set"], trailing: true));
            return;
        }

        if (!room.Members.ContainsKey(client) || (room.Modes.Contains('t') && !IsOp(client, room)))
        {
            client.Send(Line(ServerName, "482", [client.Nick, room.Name, "You're not channel operator"], trailing: true));
            return;
        }

        room.Topic = Sanitize(line[1], 512);
        var topic = Line(client.Prefix, "TOPIC", [room.Name, room.Topic], trailing: true);

        foreach (var other in room.Members.Keys)
            other.Send(topic);
    }

    private void Names(Client client, string name)
    {
        if (_rooms.TryGetValue(name, out var room) && (room.Members.ContainsKey(client) || !room.Secret))
        {
            // Long rooms are split so no line grows past what IRC clients accept.
            foreach (var chunk in room.Members.Select(m => (m.Value.Op ? "@" : m.Value.Voice ? "+" : "") + m.Key.Nick).Chunk(40))
                client.Send(Line(ServerName, "353", [client.Nick, "=", room.Name, string.Join(' ', chunk)], trailing: true));
        }

        client.Send(Line(ServerName, "366", [client.Nick, name, "End of /NAMES list."], trailing: true));
    }

    private void Who(Client client, string target)
    {
        if (_rooms.TryGetValue(target, out var room))
        {
            if (room.Members.ContainsKey(client) || !room.Secret)
                foreach (var (member, info) in room.Members)
                    client.Send(WhoLine(client, room.Name, member, info));
        }
        else if (_nicks.TryGetValue(target, out var user))
        {
            client.Send(WhoLine(client, "*", user, null));
        }

        client.Send(Line(ServerName, "315", [client.Nick, target, "End of /WHO list."], trailing: true));
    }

    /// <summary>352: the user field is the Peer SDK's <c>X&lt;ip&gt;X|profileid</c>, which it decodes.</summary>
    private static string WhoLine(Client to, string channel, Client user, Member? member) =>
        Line(ServerName, "352", [to.Nick, channel, user.User, "*", ServerName, user.Nick,
            (user.Away ? "G" : "H") + (member is { Op: true } ? "@" : member is { Voice: true } ? "+" : ""), $"0 {user.RealName}"], trailing: true);

    private void Whois(Client client, string nick)
    {
        if (!_nicks.TryGetValue(nick, out var user))
        {
            client.Send(Line(ServerName, "401", [client.Nick, nick, "No such nick/channel"], trailing: true));
            return;
        }

        client.Send(Line(ServerName, "311", [client.Nick, user.Nick, user.User, "*", "*", user.RealName], trailing: true));

        var rooms = user.Rooms.Where(r => !r.Secret || r.Members.ContainsKey(client))
            .Select(r => (r.Members[user].Op ? "@" : "") + r.Name).ToList();

        if (rooms.Count > 0)
            client.Send(Line(ServerName, "319", [client.Nick, user.Nick, string.Join(' ', rooms)], trailing: true));

        client.Send(Line(ServerName, "318", [client.Nick, user.Nick, "End of /WHOIS list."], trailing: true));
    }

    private void List(Client client, string filter, int max)
    {
        client.Send(Line(ServerName, "321", [client.Nick, "Channel", "Users  Name"], trailing: true));

        if (filter.Equals("chatclub", StringComparison.OrdinalIgnoreCase))
            ListChatClubs(client, max);
        else
            foreach (var room in _rooms.Values.Where(r => (!r.Secret || r.Members.ContainsKey(client)) && Wildcard(r.Name, filter)).Take(Math.Max(0, max)))
                client.Send(Line(ServerName, "322", [client.Nick, room.Name, room.Members.Count.ToString(), room.Topic], trailing: true));

        client.Send(Line(ServerName, "323", [client.Nick, "End of /LIST"], trailing: true));
    }

    /// <summary>
    /// Answers Arcade's <c>LIST chatclub k</c> with every user room, even empty ones. Arcade parses
    /// the 322 text as <c>\mc\&lt;members&gt;[\key\…]\topic\&lt;name&gt;|&lt;url&gt;|&lt;?&gt;|&lt;hex flags&gt;</c>.
    /// If there's a <c>\key\</c> at all, it treats the room as private. It gets the owner from the
    /// channel name (<c>#GSP!cc_&lt;pid&gt;_&lt;id&gt;</c>), so we don't send one.
    /// </summary>
    private void ListChatClubs(Client client, int max)
    {
        foreach (var (channel, rule) in (channelPolicy?.All() ?? []).Take(Math.Max(0, max)))
        {
            var members = _rooms.TryGetValue(channel, out var room) ? room.Members.Count : 0;
            var name = rule.Topic.Replace('|', '/').Replace('\\', '/');
            var text = $@"\mc\{members}{(rule.Key is null ? "" : @"\key\1")}\topic\{name}|||0";
            client.Send(Line(ServerName, "322", [client.Nick, channel, members.ToString(), text], trailing: true));
        }
    }

    #endregion

    #region Keys

    /// <summary><c>GETKEY &lt;nick|#chan&gt; &lt;cookie&gt; 0 :\k1\k2</c>: a user's global keys.</summary>
    private void GetKey(Client client, IrcLine line)
    {
        var target = line[0];
        var cookie = line[1];
        var keys = KeyList(line[^1]);

        IEnumerable<Client> users = target.StartsWith('#')
            ? _rooms.TryGetValue(target, out var room) ? room.Members.Keys : []
            : _nicks.TryGetValue(target, out var user) ? [user] : [];

        foreach (var user2 in users)
            client.Send(Line(ServerName, "700", [client.Nick, user2.Nick, cookie, Values(keys, k => UserValue(user2, user2.Keys, k))], trailing: true));

        if (target.StartsWith('#'))
            client.Send(Line(ServerName, "701", [client.Nick, target, cookie, "End of GETKEY"], trailing: true));
    }

    /// <summary><c>SETCKEY #chan &lt;nick&gt; :\k\v</c>: keys for a user in a room; <c>b_</c> keys are broadcast.</summary>
    private void SetChannelUserKey(Client client, IrcLine line)
    {
        if (FindRoom(client, line[0]) is not { } room || !_nicks.TryGetValue(line[1], out var target) || !room.Members.TryGetValue(target, out var member))
            return;

        if (target != client && !IsOp(client, room))
            return;

        var changed = SetKeys(member.Keys, line[^1]);
        var broadcast = Pairs(changed.Where(kv => kv.Key.StartsWith("b_", StringComparison.Ordinal)));

        if (broadcast.Length == 0)
            return;

        foreach (var other in room.Members.Keys)
            other.Send(Line(ServerName, "702", [other.Nick, room.Name, target.Nick, "BCAST", broadcast], trailing: true));
    }

    /// <summary>
    /// <c>GETCKEY #chan &lt;nick|*&gt; &lt;cookie&gt; 0 :\k1\k2[\b_*]</c>: values in the order asked,
    /// then (for <c>b_*</c>) every broadcast key as pairs. <c>username</c> is the USER string the
    /// Peer SDK reads each player's address and profile from.
    /// </summary>
    private void GetChannelUserKey(Client client, IrcLine line)
    {
        if (!_rooms.TryGetValue(line[0], out var room))
            return;

        var cookie = line[2];
        var keys = KeyList(line[^1]);
        var allBroadcast = keys.Remove("b_*");

        IEnumerable<KeyValuePair<Client, Member>> members = line[1] == "*"
            ? room.Members
            : _nicks.TryGetValue(line[1], out var one) && room.Members.TryGetValue(one, out var info) ? [new(one, info)] : [];

        foreach (var (member, data) in members)
        {
            var value = Values(keys, k => UserValue(member, data.Keys, k));

            if (allBroadcast)
                value += Pairs(data.Keys.Where(kv => kv.Key.StartsWith("b_", StringComparison.Ordinal)));

            client.Send(Line(ServerName, "702", [client.Nick, room.Name, member.Nick, cookie, value], trailing: true));
        }

        client.Send(Line(ServerName, "703", [client.Nick, room.Name, cookie, "End of GETCKEY"], trailing: true));
    }

    private void SetChannelKey(Client client, IrcLine line)
    {
        if (FindRoom(client, line[0]) is not { } room || !IsOp(client, room))
            return;

        var changed = SetKeys(room.Keys, line[^1]);
        var broadcast = Pairs(changed.Where(kv => kv.Key.StartsWith("b_", StringComparison.Ordinal)));

        if (broadcast.Length == 0)
            return;

        foreach (var other in room.Members.Keys)
            other.Send(Line(ServerName, "704", [other.Nick, room.Name, "BCAST", broadcast], trailing: true));
    }

    /// <summary><c>GETCHANKEY #chan &lt;cookie&gt; 0 :\k1\k2</c> (values) or <c>:*</c> (every pair).</summary>
    private void GetChannelKey(Client client, IrcLine line)
    {
        if (!_rooms.TryGetValue(line[0], out var room))
            return;

        var request = line[^1];
        string value;

        if (request is "*" or "")
        {
            value = Pairs(room.Keys);
        }
        else
        {
            var keys = KeyList(request);
            var allBroadcast = keys.Remove("b_*");
            value = Values(keys, k => room.Keys.GetValueOrDefault(k) ?? (k == "topic" ? room.Topic : ""));

            if (allBroadcast)
                value += Pairs(room.Keys.Where(kv => kv.Key.StartsWith("b_", StringComparison.Ordinal)));
        }

        client.Send(Line(ServerName, "704", [client.Nick, room.Name, line[1], value], trailing: true));
    }

    /// <summary>A user's key. If they haven't set it, fall back to what the server knows.</summary>
    private static string UserValue(Client user, Dictionary<string, string> keys, string key) =>
        keys.TryGetValue(key, out var value) ? value : key switch
        {
            "username" => user.User,
            "nick" => user.Nick,
            "realname" => user.RealName,
            "profileid" => user.Profile?.Id.ToString() ?? "",
            "userid" => user.UserId?.ToString() ?? "",
            _ => user.Keys.GetValueOrDefault(key) ?? "",
        };

    /// <summary>Applies <c>\k\v\k\v</c> and returns what was set. An empty value removes the key.</summary>
    private static List<KeyValuePair<string, string>> SetKeys(Dictionary<string, string> keys, string pairs)
    {
        var set = new List<KeyValuePair<string, string>>();

        foreach (var (key, value) in GameSpyText.Parse(pairs))
        {
            if (key.Length == 0 || key.Length > 64)
                continue;

            var clean = Sanitize(value, MaxValueLength);

            if (clean.Length == 0)
                keys.Remove(key);
            else if (keys.ContainsKey(key) || keys.Count < MaxKeys)
                keys[key] = clean;
            else
                continue;

            set.Add(new(key, clean));
        }

        return set;
    }

    private static List<string> KeyList(string text) =>
        [.. text.Split('\\', StringSplitOptions.RemoveEmptyEntries)];

    private static string Values(IEnumerable<string> keys, Func<string, string> value) =>
        string.Concat(keys.Select(k => "\\" + value(k).Replace('\\', '/')));

    private static string Pairs(IEnumerable<KeyValuePair<string, string>> pairs) =>
        string.Concat(pairs.Select(kv => $"\\{kv.Key}\\{kv.Value.Replace('\\', '/')}"));

    #endregion

    #region Helpers

    private Room? FindRoom(Client client, string name) =>
        _rooms.TryGetValue(name, out var room) && room.Members.ContainsKey(client) ? room : null;

    private static bool IsOp(Client client, Room room) => room.Members.TryGetValue(client, out var m) && m.Op;

    /// <summary>Everyone who shares a room with <paramref name="client"/>, once each.</summary>
    private static IEnumerable<Client> Peers(Client client) =>
        client.Rooms.SelectMany(r => r.Members.Keys).Where(c => c != client && !c.Quiet).Distinct();

    private static string Line(string? prefix, string command, IReadOnlyList<string> parameters, bool trailing) =>
        IrcLine.Format(prefix, command, parameters, trailing);

    /// <summary>A numeric of the common <c>&lt;me&gt; [params] :text</c> shape.</summary>
    private static string Numeric(Client client, string code, params string[] parameters) =>
        Line(ServerName, code, [client.Nick, .. parameters], trailing: true);

    private static string Sanitize(string text, int max)
    {
        var clean = text.Replace("\r", "").Replace("\n", "").Replace("\0", "");
        return clean.Length > max ? clean[..max] : clean;
    }

    private static bool Wildcard(string text, string pattern)
    {
        if (pattern is "*" or "")
            return true;

        var regex = "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
        return System.Text.RegularExpressions.Regex.IsMatch(text, regex, System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50));
    }

    #endregion

    #region State

    private sealed class Room(string name)
    {
        public string Name { get; } = name;
        public string Topic { get; set; } = "";
        public HashSet<char> Modes { get; } = [];
        public int? Limit { get; set; }
        public string? Key { get; set; }
        public Dictionary<Client, Member> Members { get; } = [];
        public Dictionary<string, string> Keys { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool Secret => Modes.Contains('s') || Modes.Contains('p');

        /// <summary>324's mode string and its arguments, e.g. <c>+ntl 8</c>.</summary>
        public IEnumerable<string> ModeParameters()
        {
            var modes = "+" + string.Concat(Modes.Order()) + (Limit is null ? "" : "l") + (Key is null ? "" : "k");
            yield return modes;

            if (Limit is { } limit)
                yield return limit.ToString();

            if (Key is { } key)
                yield return key;
        }
    }

    private sealed class Member
    {
        public bool Op { get; set; }
        public bool Voice { get; set; }
        public Dictionary<string, string> Keys { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class Client(TcpClient tcp, CancellationTokenSource session)
    {
        public IPEndPoint Remote { get; } = (IPEndPoint)tcp.Client.RemoteEndPoint!;
        public IPAddress Address => Remote.Address.MapToIPv4();

        public PeerchatCipher? In { get; set; }

        /// <summary>Set once the 705 is queued. Lines queued after it get encrypted.</summary>
        public PeerchatCipher? Out { get; set; }

        public string? Game { get; set; }
        public string Nick { get; set; } = "*";
        public string User { get; set; } = "";
        public string RealName { get; set; } = "";
        public bool Registered { get; set; }
        public bool Quiet { get; set; }
        public bool Away { get; set; }
        public string? QuitReason { get; set; }
        public GpProfile? Profile { get; set; }
        public int? UserId { get; set; }
        public HashSet<Room> Rooms { get; } = [];
        public Dictionary<string, string> Keys { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string Prefix => $"{Nick}!{(User.Length > 0 ? User : "*")}@*";

        public Channel<(byte[] Data, PeerchatCipher? Cipher)> Outbox { get; } =
            Channel.CreateBounded<(byte[], PeerchatCipher?)>(new BoundedChannelOptions(OutboxCapacity) { SingleReader = true });

        /// <summary>Queues a line. A client that stops reading is dropped rather than buffered forever.</summary>
        public void Send(string line)
        {
            Trace?.Invoke(line);

            if (!Outbox.Writer.TryWrite((GameSpyText.Encoding.GetBytes(line), Out)))
                session.Cancel();
        }

        /// <summary>Closes once everything queued so far has been sent.</summary>
        public void Close() => Outbox.Writer.TryComplete();

        /// <summary>Logs each line sent, when trace logging is on.</summary>
        public Action<string>? Trace { get; set; }

        public async Task WriteLoopAsync(CancellationToken cancellationToken)
        {
            var stream = tcp.GetStream();

            try
            {
                await foreach (var (data, cipher) in Outbox.Reader.ReadAllAsync(cancellationToken))
                {
                    // Encrypted here, in queue order, so the stream cipher stays in step with the client.
                    cipher?.Apply(data);
                    await stream.WriteAsync(data, cancellationToken);
                }

                // The queue was completed by Close(): everything is sent, so end the connection.
                session.Cancel();
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
                session.Cancel();
            }
        }
    }

    #endregion
}
