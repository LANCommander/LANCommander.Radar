using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.GameSpy.Presence;

/// <summary>
/// tcp/29900, gpcm.gamespy.com: the GameSpy Presence connection manager. A client logs in by
/// proving it knows MD5(password) against two challenges, and stays connected to set its status,
/// look up profiles and exchange buddy requests and messages.
/// </summary>
public sealed class GpConnectionManager(
    GpAccountStore accounts,
    IOptions<PresenceOptions> options,
    TimeProvider timeProvider,
    ILogger<GpConnectionManager> logger) : BackgroundService, IGpSessions
{
    // Error codes from the GP SDK (gp.h).
    internal const int ErrorParse = 1;
    internal const int ErrorForcedDisconnect = 6;
    internal const int ErrorLogin = 256;
    internal const int ErrorBadEmail = 259;
    internal const int ErrorBadPassword = 260;
    internal const int ErrorBadProfile = 261;
    internal const int ErrorBadUniqueNick = 265;
    internal const int ErrorBadPreAuth = 266;
    internal const int ErrorNewUser = 512;
    internal const int ErrorNewUserNickExists = 513;
    internal const int ErrorNewUserBadPassword = 514;
    internal const int ErrorNewUserUniqueNickInUse = 516;
    internal const int ErrorNewProfile = 1024;
    internal const int ErrorAddBuddy = 1536;
    internal const int ErrorAddBuddyAlready = 1539;
    internal const int ErrorGetProfileBad = 2561;
    internal const int ErrorRegisterNickTaken = 4097;

    // Buddy message types (gpiBuddy.h).
    internal const int BmMessage = 1;
    internal const int BmRequest = 2;
    internal const int BmAuth = 4;
    internal const int BmRevoke = 6;
    internal const int BmStatus = 100;

    /// <summary>Profile keys a client may set and read back. Anything else is ignored.</summary>
    internal static readonly string[] InfoKeys =
    [
        "firstname", "lastname", "homepage", "icquin", "zipcode", "countrycode", "lon", "lat", "loc",
        "birthday", "sex", "pmask", "publicmask", "aim", "pic", "occ", "ind", "inc", "mar", "chc", "i1", "o1", "conn",
    ];

    /// <summary>The SDK only looks at the signature's length, not its contents. This is the one other GameSpy replacements send.</summary>
    private static readonly string Signature = GpCrypto.Md5Hex("");

    private static readonly TimeSpan LoginTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(60);

    private readonly PresenceOptions _options = options.Value;
    private readonly GpAccountStore _accounts = accounts;
    private readonly ILogger _logger = logger;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ConcurrentDictionary<int, Session> _online = new();
    private TcpListener? _listener;

    public IPEndPoint? LocalEndPoint => _listener?.LocalEndpoint as IPEndPoint;

    public int OnlineCount => _online.Count;

    public bool IsOnline(int profileId, IPAddress address) =>
        _online.TryGetValue(profileId, out var session) && session.Address.Equals(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _listener = new TcpListener(IPAddress.Any, _options.ConnectionManagerPort);
        _listener.Start();
        _logger.LogInformation("GameSpy Presence connection manager on tcp/{Port}", LocalEndPoint!.Port);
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

    /// <summary>
    /// <c>\bm\100</c>: a profile's status as its buddies see it. The address is the one its
    /// connection comes from, as a host-order integer (signed, since MSVC's atoi clamps).
    /// </summary>
    internal static string BuildStatus(int profileId, int status, string statString, string locString, IPAddress? address, int port, int quiet)
    {
        var ip = address is null ? 0 : BinaryPrimitives.ReadInt32BigEndian(address.MapToIPv4().GetAddressBytes());
        var text = $"|s|{status}|ss|{StatusText(statString)}|ls|{StatusText(locString)}|ip|{ip}|p|{port}|qm|{quiet}";

        return GpMessage.Build(("bm", BmStatus), ("f", profileId), ("msg", text));
    }

    private static string StatusText(string text) => text.Replace("|", "");

    internal static string BuildError(int code, string message, bool fatal, string? id, params (string, object?)[] extra)
    {
        var pairs = new List<(string, object?)> { ("error", ""), ("err", code) };

        if (fatal)
            pairs.Add(("fatal", ""));

        pairs.Add(("errmsg", message));
        pairs.AddRange(extra);

        if (id is not null)
            pairs.Add(("id", id));

        return GpMessage.Build([.. pairs]);
    }

    /// <summary>Sends <paramref name="message"/> to a profile if it is logged in.</summary>
    private Task SendToAsync(int profileId, string message, CancellationToken cancellationToken) =>
        _online.TryGetValue(profileId, out var session) ? session.SendAsync(message, cancellationToken) : Task.CompletedTask;

    /// <summary>Tells everyone with <paramref name="profileId"/> on their buddy list about its status.</summary>
    private async Task BroadcastStatusAsync(int profileId, string statusMessage, CancellationToken cancellationToken)
    {
        foreach (var watcher in _online.Values)
        {
            var watches = _accounts.Read(() => watcher.Profile is { } p && p.Buddies.Contains(profileId));

            if (watches)
                await watcher.SendAsync(statusMessage, cancellationToken);
        }
    }

    private sealed class Session(GpConnectionManager owner, TcpClient client)
    {
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private readonly IPEndPoint _remote = (IPEndPoint)client.Client.RemoteEndPoint!;
        private readonly string _serverChallenge = RandomUpper(10);
        private NetworkStream _stream = null!;
        private CancellationTokenSource? _session;
        private int _status;
        private string _statString = "";
        private string _locString = "";
        private int _peerPort;
        private int _quiet;

        public IPAddress Address => _remote.Address.IsIPv4MappedToIPv6 ? _remote.Address.MapToIPv4() : _remote.Address;

        public GpProfile? Profile { get; private set; }
        private GpUser? User { get; set; }

        private GpAccountStore Accounts => owner._accounts;
        private ILogger Logger => owner._logger;

        public async Task RunAsync(CancellationToken stoppingToken)
        {
            using var _ = client;
            using var session = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            _session = session;
            _stream = client.GetStream();
            Task? keepAlive = null;

            try
            {
                await SendAsync(GpMessage.Build(("lc", 1), ("challenge", _serverChallenge), ("id", 1)), session.Token);
                var reader = new GpMessageReader(_stream);

                while (!session.IsCancellationRequested)
                {
                    // Logged-in clients can go quiet for hours (Arcade never answers \ka\), so only the
                    // login gets a deadline. After that, we find out a session is dead when a keep-alive fails to send.
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
                    if (Profile is null)
                        idle.CancelAfter(LoginTimeout);

                    if (await reader.ReadAsync(idle.Token) is not { } text)
                        break;

                    var wasLoggedIn = Profile is not null;

                    if (!await HandleAsync(GpMessage.Parse(text), session.Token))
                        break;

                    if (!wasLoggedIn && Profile is not null)
                        keepAlive = KeepAliveLoopAsync(session.Token);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or InvalidDataException or ObjectDisposedException)
            {
                Logger.LogDebug("GP session with {Remote} ended: {Reason}", _remote, ex.GetType().Name);
            }
            finally
            {
                await session.CancelAsync();

                if (keepAlive is not null)
                    await keepAlive.ContinueWith(_ => { }, TaskScheduler.Default);

                await LogoutAsync();
            }
        }

        public async Task SendAsync(string message, CancellationToken cancellationToken)
        {
            await _sendLock.WaitAsync(cancellationToken);

            try
            {
                await _stream.WriteAsync(GameSpyText.Encoding.GetBytes(message), cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                // The connection's gone, so end the session. The read loop might never notice on its own.
                try { _session?.Cancel(); } catch (ObjectDisposedException) { }
            }
            finally
            {
                _sendLock.Release();
            }
        }

        /// <summary>Ends this session because the profile logged in somewhere else.</summary>
        public async Task KickAsync()
        {
            await SendAsync(BuildError(ErrorForcedDisconnect, "This profile has logged in from another location.", fatal: true, null), CancellationToken.None);
            Profile = null; // so logout doesn't announce "offline" for the new session
            _session?.Cancel();
        }

        private async Task KeepAliveLoopAsync(CancellationToken cancellationToken)
        {
            using var timer = new PeriodicTimer(KeepAliveInterval, owner._timeProvider);

            while (await timer.WaitForNextTickAsync(cancellationToken))
                await SendAsync(GpMessage.Build(("ka", "")), cancellationToken);
        }

        /// <summary>False ends the session.</summary>
        private async Task<bool> HandleAsync(GpMessage message, CancellationToken cancellationToken)
        {
            switch (message.Command)
            {
                case "login" when Profile is null:
                    return await LoginAsync(message, cancellationToken);

                case "newuser" when Profile is null:
                    await NewUserAsync(message, cancellationToken);
                    return true;

                case "ka":
                    return true;

                case "logout":
                    return false;
            }

            // Everything else needs a login; the SDK never sends these before it has one.
            if (Profile is not { } me)
                return true;

            switch (message.Command)
            {
                case "status":
                    _status = int.TryParse(message.CommandValue, out var status) ? status : 0;
                    _statString = message["statstring"] ?? "";
                    _locString = message["locstring"] ?? "";
                    await owner.BroadcastStatusAsync(me.Id, StatusMessage(), cancellationToken);
                    break;

                case "getprofile":
                    await GetProfileAsync(message, cancellationToken);
                    break;

                case "updatepro":
                    UpdateProfile(me, message);
                    break;

                case "updateui":
                    UpdateUserInfo(message);
                    break;

                case "addbuddy":
                    await AddBuddyAsync(me, message, cancellationToken);
                    break;

                case "authadd":
                    await AuthorizeAsync(me, message, cancellationToken);
                    break;

                case "delbuddy" when message.Int("delprofileid") is { } removed:
                    Accounts.Update(() => me.Buddies.Remove(removed));
                    break;

                case "revoke" when message.Int("profileid") is { } revoked:
                    Accounts.Update(() => Accounts.FindProfile(revoked)?.Buddies.Remove(me.Id));
                    await owner.SendToAsync(revoked, GpMessage.Build(("bm", BmRevoke), ("f", me.Id), ("msg", "")), cancellationToken);
                    break;

                case "bm":
                    await RelayMessageAsync(me, message, cancellationToken);
                    break;

                case "addblock" when message.Int("profileid") is { } blocked:
                    Accounts.Update(() => me.Blocked.Add(blocked));
                    break;

                case "removeblock" when message.Int("profileid") is { } unblocked:
                    Accounts.Update(() => me.Blocked.Remove(unblocked));
                    break;

                case "newprofile":
                    await NewProfileAsync(message, cancellationToken);
                    break;

                case "delprofile":
                    Accounts.DeleteProfile(me);
                    await SendAsync(GpMessage.Build(("dpr", 1), ("id", message["id"])), cancellationToken);
                    Profile = null;
                    return false;

                case "registernick":
                    await RegisterNickAsync(me, message, cancellationToken);
                    break;

                case "registercdkey":
                    // We don't track CD keys. Just accept it so games that insist on registering one carry on.
                    await SendAsync(GpMessage.Build(("rc", ""), ("id", message["id"])), cancellationToken);
                    break;
            }

            return true;
        }

        private async Task<bool> LoginAsync(GpMessage message, CancellationToken cancellationToken)
        {
            var id = message["id"] ?? "1";
            var clientChallenge = message["challenge"] ?? "";
            var response = message["response"] ?? "";
            var partnerId = message.Int("partnerid") ?? 0;
            var namespaceId = message.Int("namespaceid") ?? 0;

            // UT3 appends junk after the 32-character response.
            if (response.Length > 32)
                response = response[..32];

            GpProfile? profile;
            GpUser? user;
            string identity;

            if (message["authtoken"] is not null)
            {
                // Tokens came from GameSpy's partner web services, which nothing here issues.
                await SendAsync(BuildError(ErrorBadPreAuth, "Pre-authenticated logins are not supported.", true, id), cancellationToken);
                return false;
            }

            if (message["uniquenick"] is { Length: > 0 } uniqueNick)
            {
                identity = uniqueNick;
                profile = Accounts.FindByUniqueNick(uniqueNick, namespaceId);

                if (profile is null || (user = Accounts.FindUser(profile.UserId)) is null)
                {
                    await SendAsync(BuildError(ErrorBadUniqueNick, "The uniquenick provided is incorrect.", true, id), cancellationToken);
                    return false;
                }
            }
            else if (message["user"] is { } nickAtEmail && nickAtEmail.IndexOf('@') is > 0 and var at)
            {
                identity = nickAtEmail;
                user = Accounts.FindUser(nickAtEmail[(at + 1)..]);

                if (user is null)
                {
                    await SendAsync(BuildError(ErrorBadEmail, "The email provided is incorrect.", true, id), cancellationToken);
                    return false;
                }

                profile = Accounts.FindProfile(user, nickAtEmail[..at]);

                if (profile is null)
                {
                    await SendAsync(BuildError(ErrorBadProfile, "The profile provided is incorrect.", true, id), cancellationToken);
                    return false;
                }
            }
            else
            {
                await SendAsync(BuildError(ErrorParse, "There was an error parsing an incoming request.", true, id), cancellationToken);
                return false;
            }

            var loginUser = GpCrypto.LoginUser(identity, partnerId, isAuthToken: false);
            var expected = GpCrypto.ClientResponse(user.PasswordMd5, loginUser, clientChallenge, _serverChallenge);

            if (!CryptographicOperations.FixedTimeEquals(GameSpyText.Encoding.GetBytes(expected), GameSpyText.Encoding.GetBytes(response.ToLowerInvariant())))
            {
                Logger.LogInformation("GP login for {Identity} from {Remote}: wrong password", identity, _remote);
                await SendAsync(BuildError(ErrorBadPassword, "The password provided is incorrect.", true, id), cancellationToken);
                return false;
            }

            User = user;
            Profile = profile;
            _peerPort = message.Int("port") is { } port ? (ushort)port : 0;
            _quiet = message.Int("quiet") ?? 0;

            if (owner._online.TryGetValue(profile.Id, out var previous) && previous != this)
                await previous.KickAsync();

            owner._online[profile.Id] = this;

            var proof = GpCrypto.ServerProof(user.PasswordMd5, loginUser, clientChallenge, _serverChallenge);
            await SendAsync(GpMessage.Build(
                ("lc", 2), ("sesskey", RandomNumberGenerator.GetInt32(1, int.MaxValue)), ("proof", proof),
                ("userid", user.Id), ("profileid", profile.Id), ("uniquenick", profile.UniqueNick),
                ("lt", GameSpyText.RandomChallenge(22) + "__"), ("id", id)), cancellationToken);

            Logger.LogInformation("GP login: {Nick} ({Profile}) from {Remote}", profile.Nick, profile.Id, _remote);
            await SendLoginStateAsync(profile, cancellationToken);
            return true;
        }

        /// <summary>After login: the buddy and block lists, buddies' statuses and requests that arrived while offline.</summary>
        private async Task SendLoginStateAsync(GpProfile me, CancellationToken cancellationToken)
        {
            var (buddies, blocked, pending) = Accounts.Read(() => (me.Buddies.ToList(), me.Blocked.ToList(), me.PendingRequests.ToList()));

            if (buddies.Count > 0)
                await SendAsync(GpMessage.Build(("bdy", buddies.Count), ("list", string.Join(',', buddies))), cancellationToken);

            if (blocked.Count > 0)
                await SendAsync(GpMessage.Build(("blk", blocked.Count), ("list", string.Join(',', blocked))), cancellationToken);

            foreach (var buddy in buddies)
            {
                var status = owner._online.TryGetValue(buddy, out var session) && session.Profile is not null
                    ? session.StatusMessage()
                    : BuildStatus(buddy, 0, "Offline", "", null, 0, 0);

                await SendAsync(status, cancellationToken);
            }

            foreach (var (from, reason) in pending)
                await SendAsync(BuddyRequest(from, reason), cancellationToken);
        }

        private string StatusMessage() =>
            BuildStatus(Profile!.Id, _status, _statString, _locString, _remote.Address, _peerPort, _quiet);

        private static string BuddyRequest(int from, string reason) =>
            GpMessage.Build(("bm", BmRequest), ("f", from), ("msg", $"{reason.Replace("|", "")}|signed|{Signature}"));

        private async Task LogoutAsync()
        {
            if (Profile is not { } me)
                return;

            Profile = null;

            if (owner._online.TryRemove(new KeyValuePair<int, Session>(me.Id, this)))
            {
                await owner.BroadcastStatusAsync(me.Id, BuildStatus(me.Id, 0, "Offline", "", null, 0, 0), CancellationToken.None);
                Logger.LogInformation("GP logout: {Nick} ({Profile})", me.Nick, me.Id);
            }
        }

        private async Task NewUserAsync(GpMessage message, CancellationToken cancellationToken)
        {
            var id = message["id"] ?? "1";

            if (!owner._options.AllowAccountCreation)
            {
                await SendAsync(BuildError(ErrorNewUser, "Account creation is disabled on this server.", true, id), cancellationToken);
                return;
            }

            var password = PasswordFrom(message);

            if (password is null)
            {
                await SendAsync(BuildError(ErrorNewUser, "There was an error creating the account.", true, id), cancellationToken);
                return;
            }

            var result = Accounts.Create(message["email"] ?? "", message["nick"] ?? "", message["uniquenick"] ?? "",
                GpCrypto.Md5Hex(password), message.Int("namespaceid") ?? 0, out var profile);

            var reply = result switch
            {
                GpCreateResult.Created => GpMessage.Build(("nur", ""), ("userid", profile!.UserId), ("profileid", profile.Id), ("id", id)),
                GpCreateResult.NickExists => BuildError(ErrorNewUserNickExists, "This account already has a profile with that nick.", true, id, ("pid", profile!.Id)),
                GpCreateResult.WrongPassword => BuildError(ErrorNewUserBadPassword, "That email is registered with a different password.", true, id),
                GpCreateResult.UniqueNickInUse => BuildError(ErrorNewUserUniqueNickInUse, "That uniquenick is already in use.", true, id),
                _ => BuildError(ErrorNewUser, "There was an error creating the account.", true, id),
            };

            if (result == GpCreateResult.Created)
                Logger.LogInformation("GP account created: {Nick} ({Profile}) from {Remote}", profile!.Nick, profile.Id, _remote);

            await SendAsync(reply, cancellationToken);
        }

        private async Task GetProfileAsync(GpMessage message, CancellationToken cancellationToken)
        {
            var id = message["id"];

            if (message.Int("profileid") is not { } profileId || Accounts.FindProfile(profileId) is not { } profile)
            {
                await SendAsync(BuildError(ErrorGetProfileBad, "That profile does not exist.", false, id), cancellationToken);
                return;
            }

            var pairs = Accounts.Read(() =>
            {
                var list = new List<(string, object?)> { ("pi", ""), ("profileid", profile.Id), ("nick", profile.Nick), ("uniquenick", profile.UniqueNick) };

                // Emails stay private: only the profile's owner gets theirs back.
                if (profile.UserId == User!.Id)
                    list.Add(("email", User.Email));

                list.AddRange(profile.Info.Where(kv => InfoKeys.Contains(kv.Key)).Select(kv => (kv.Key, (object?)kv.Value)));
                list.Add(("sig", Signature));
                list.Add(("id", id));
                return list;
            });

            await SendAsync(GpMessage.Build([.. pairs]), cancellationToken);
        }

        private void UpdateProfile(GpProfile me, GpMessage message)
        {
            Accounts.Update(() =>
            {
                foreach (var (key, value) in message.Pairs.Skip(1))
                {
                    if (key.Equals("nick", StringComparison.OrdinalIgnoreCase) && value.Length > 0)
                        me.Nick = value;
                    else if (InfoKeys.Contains(key.ToLowerInvariant()))
                        me.Info[key.ToLowerInvariant()] = value;
                }
            });

            if (message["uniquenick"] is { Length: > 0 } uniqueNick)
                Accounts.SetUniqueNick(me, uniqueNick);
        }

        private void UpdateUserInfo(GpMessage message)
        {
            if (User is not { } user)
                return;

            if (message["passwordenc"] is { } encoded && GpCrypto.DecodePassword(encoded) is { Length: > 0 } password)
                Accounts.Update(() => user.PasswordMd5 = GpCrypto.Md5Hex(password));
        }

        private async Task AddBuddyAsync(GpProfile me, GpMessage message, CancellationToken cancellationToken)
        {
            if (message.Int("newprofileid") is not { } targetId || targetId == me.Id || Accounts.FindProfile(targetId) is not { } target)
            {
                await SendAsync(BuildError(ErrorAddBuddy, "That profile does not exist.", false, null), cancellationToken);
                return;
            }

            if (Accounts.Read(() => me.Buddies.Contains(targetId)))
            {
                await SendAsync(BuildError(ErrorAddBuddyAlready, "That profile is already a buddy.", false, null), cancellationToken);
                return;
            }

            // A blocked requester gets no indication, as with GameSpy.
            if (Accounts.Read(() => target.Blocked.Contains(me.Id)))
                return;

            var reason = message["reason"] ?? "";
            Accounts.Update(() => target.PendingRequests[me.Id] = reason);
            await owner.SendToAsync(targetId, BuddyRequest(me.Id, reason), cancellationToken);
        }

        /// <summary><c>\authadd\</c>: this profile accepts a buddy request, so the requester sees its status.</summary>
        private async Task AuthorizeAsync(GpProfile me, GpMessage message, CancellationToken cancellationToken)
        {
            if (message.Int("fromprofileid") is not { } requesterId || Accounts.FindProfile(requesterId) is not { } requester)
                return;

            var wasPending = false;
            Accounts.Update(() =>
            {
                wasPending = me.PendingRequests.Remove(requesterId);

                if (wasPending)
                    requester.Buddies.Add(me.Id);
            });

            if (!wasPending)
                return;

            await owner.SendToAsync(requesterId, GpMessage.Build(("bm", BmAuth), ("f", me.Id), ("msg", "")), cancellationToken);
            await owner.SendToAsync(requesterId, StatusMessage(), cancellationToken);
        }

        private async Task RelayMessageAsync(GpProfile me, GpMessage message, CancellationToken cancellationToken)
        {
            // Requests, authorizations, revokes and statuses come from the server, never from a client.
            if (!int.TryParse(message.CommandValue, out var type) || type is BmRequest or BmAuth or BmRevoke or BmStatus)
                return;

            if (message.Int("t") is not { } to || Accounts.FindProfile(to) is not { } target || Accounts.Read(() => target.Blocked.Contains(me.Id)))
                return;

            await owner.SendToAsync(to, GpMessage.Build(
                ("bm", type), ("f", me.Id), ("date", owner._timeProvider.GetUtcNow().ToUnixTimeSeconds()), ("msg", message["msg"] ?? "")), cancellationToken);
        }

        private async Task NewProfileAsync(GpMessage message, CancellationToken cancellationToken)
        {
            var id = message["id"];
            var nick = message["nick"] ?? "";

            if (User is null || nick.Length == 0)
            {
                await SendAsync(BuildError(ErrorNewProfile, "There was an error creating the profile.", false, id), cancellationToken);
                return;
            }

            GpProfile? profile;

            if (message["replace"] == "1" && message["oldnick"] is { } oldNick && Accounts.FindProfile(User, oldNick) is { } existing)
            {
                Accounts.Update(() => existing.Nick = nick);
                profile = existing;
            }
            else
            {
                profile = Accounts.AddProfile(User, nick, Profile!.NamespaceId);
            }

            await SendAsync(profile is null
                ? BuildError(ErrorNewProfile, "This account already has a profile with that nick.", false, id)
                : GpMessage.Build(("npr", ""), ("profileid", profile.Id), ("id", id)), cancellationToken);
        }

        private async Task RegisterNickAsync(GpProfile me, GpMessage message, CancellationToken cancellationToken)
        {
            var id = message["id"];
            var uniqueNick = message["uniquenick"] ?? "";

            await SendAsync(uniqueNick.Length > 0 && Accounts.SetUniqueNick(me, uniqueNick)
                ? GpMessage.Build(("rn", uniqueNick), ("id", id))
                : BuildError(ErrorRegisterNickTaken, "That uniquenick is already in use.", false, id), cancellationToken);
        }

        private static string? PasswordFrom(GpMessage message) =>
            message["passwordenc"] is { } enc ? GpCrypto.DecodePassword(enc)
            : message["passenc"] is { } enc2 ? GpCrypto.DecodePassword(enc2)
            : message["password"];

        private static string RandomUpper(int length) =>
            string.Create(length, 0, (span, _) =>
            {
                for (var i = 0; i < span.Length; i++)
                    span[i] = (char)('A' + RandomNumberGenerator.GetInt32(26));
            });
    }
}
