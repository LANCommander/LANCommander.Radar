using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.GameSpy.Presence;

/// <summary>
/// tcp/29901, gpsp.gamespy.com: the GameSpy Presence search manager. Each request arrives on a
/// connection of its own and gets one reply. No login needed. Emails only go back to someone
/// who already knows them (they searched by email), so nobody can use this to harvest
/// addresses.
/// </summary>
public sealed class GpSearchManager(
    GpAccountStore accounts,
    IOptions<PresenceOptions> options,
    ILogger<GpSearchManager> logger) : BackgroundService
{
    private const int MaxResults = 50;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);

    private readonly PresenceOptions _options = options.Value;
    private TcpListener? _listener;

    public IPEndPoint? LocalEndPoint => _listener?.LocalEndpoint as IPEndPoint;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _listener = new TcpListener(IPAddress.Any, _options.SearchManagerPort);
        _listener.Start();
        logger.LogInformation("GameSpy Presence search manager on tcp/{Port}", LocalEndPoint!.Port);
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

            _ = ServeAsync(client, stoppingToken);
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken stoppingToken)
    {
        using var _ = client;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(RequestTimeout);

        try
        {
            var stream = client.GetStream();
            var reader = new GpMessageReader(stream);

            // One request per connection is the norm; serve more if a client pipelines them.
            while (await reader.ReadAsync(timeout.Token) is { } text)
            {
                var reply = Handle(GpMessage.Parse(text));

                if (reply is null)
                    break;

                await stream.WriteAsync(GameSpyText.Encoding.GetBytes(reply), timeout.Token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or InvalidDataException)
        {
            logger.LogDebug("GP search session ended: {Reason}", ex.GetType().Name);
        }
    }

    /// <summary>The reply to one search-manager request, or null for an unknown command.</summary>
    internal string? Handle(GpMessage message) => message.Command switch
    {
        "valid" => GpMessage.Build(("vr", accounts.FindUser(message["email"] ?? "") is null ? 0 : 1)),
        "nicks" => Nicks(message),
        "check" => Check(message),
        "search" => Search(message),
        "searchunique" => SearchUnique(message),
        "others" => Others(message),
        "otherslist" => OthersList(message),
        "uniquesearch" => UniqueSuggestions(message),
        "pmatch" => GpMessage.Build(("psrdone", "")),
        "newuser" => NewUser(message),
        _ => null,
    };

    /// <summary>The account's profiles, given its email and password.</summary>
    private string Nicks(GpMessage message)
    {
        if (Authenticate(message, out var user) is { } error)
            return GpMessage.Build(("nr", error), ("ndone", ""));

        var profiles = accounts.Read(() => user!.Profiles.Select(p => (p.Nick, p.UniqueNick)).ToList());
        var sb = new StringBuilder(GpMessage.Build(("nr", profiles.Count)).Replace(GpMessage.Terminator, ""));

        foreach (var (nick, uniqueNick) in profiles)
            sb.Append($@"\nick\{GpMessage.Clean(nick)}\uniquenick\{GpMessage.Clean(uniqueNick)}");

        return sb.Append(@"\ndone\").Append(GpMessage.Terminator).ToString();
    }

    /// <summary>A profile's id, given its nick, email and password.</summary>
    private string Check(GpMessage message)
    {
        if (Authenticate(message, out var user) is { } error)
            return GpMessage.Build(("cur", error));

        return accounts.FindProfile(user!, message["nick"] ?? "") is { } profile
            ? GpMessage.Build(("cur", 0), ("pid", profile.Id))
            : GpMessage.Build(("cur", 3586));
    }

    /// <summary>Error code (bad email 3585, bad password 3587), or null with the account.</summary>
    private int? Authenticate(GpMessage message, out GpUser? user)
    {
        user = accounts.FindUser(message["email"] ?? "");

        if (user is null)
            return 3585;

        var encoded = message["passenc"] ?? message["passwordenc"];
        var password = encoded is null ? message["pass"] ?? message["password"] : GpCrypto.DecodePassword(encoded);
        var hash = user.PasswordMd5;

        return password is not null && GpCrypto.Md5Hex(password) == hash ? null : 3587;
    }

    private string Search(GpMessage message)
    {
        var nick = message["nick"];
        var uniqueNick = message["uniquenick"];
        var email = message["email"];
        var firstName = message["firstname"];
        var lastName = message["lastname"];
        var namespaceId = message.Int("namespaceid") ?? 0;
        var skip = Math.Max(0, message.Int("skip") ?? 0);

        // An empty search would list everyone.
        if (new[] { nick, uniqueNick, email, firstName, lastName }.All(string.IsNullOrEmpty))
            return GpMessage.Build(("bsrdone", ""), ("more", 0));

        var matches = accounts.Search((p, u) =>
            (namespaceId == 0 || p.NamespaceId == namespaceId || p.NamespaceId == 0) &&
            Matches(p.Nick, nick) && Matches(p.UniqueNick, uniqueNick) && Matches(u.Email, email) &&
            Matches(p.Info.GetValueOrDefault("firstname"), firstName) && Matches(p.Info.GetValueOrDefault("lastname"), lastName));

        var page = matches.Skip(skip).Take(MaxResults).ToList();
        var sb = new StringBuilder();

        foreach (var (profile, user) in page)
            sb.Append(SearchResult(profile, user, showEmail: !string.IsNullOrEmpty(email)));

        sb.Append(@"\bsrdone\");
        sb.Append($@"\more\{(matches.Count > skip + page.Count ? 1 : 0)}");
        return sb.Append(GpMessage.Terminator).ToString();
    }

    private string SearchUnique(GpMessage message)
    {
        var uniqueNick = message["uniquenick"] ?? "";
        var namespaces = (message["namespaces"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(n => int.TryParse(n, out var id) ? id : -1).ToHashSet();

        var matches = uniqueNick.Length == 0 ? [] : accounts.Search((p, _) =>
            string.Equals(p.UniqueNick, uniqueNick, StringComparison.OrdinalIgnoreCase) &&
            (namespaces.Count == 0 || namespaces.Contains(p.NamespaceId)));

        var sb = new StringBuilder();

        foreach (var (profile, user) in matches.Take(MaxResults))
            sb.Append(SearchResult(profile, user, showEmail: false));

        return sb.Append(@"\bsrdone\").Append(GpMessage.Terminator).ToString();
    }

    private string SearchResult(GpProfile profile, GpUser user, bool showEmail) =>
        accounts.Read(() =>
            $@"\bsr\{profile.Id}\nick\{GpMessage.Clean(profile.Nick)}\uniquenick\{GpMessage.Clean(profile.UniqueNick)}" +
            $@"\namespaceid\{profile.NamespaceId}\firstname\{GpMessage.Clean(profile.Info.GetValueOrDefault("firstname"))}" +
            $@"\lastname\{GpMessage.Clean(profile.Info.GetValueOrDefault("lastname"))}\email\{(showEmail ? GpMessage.Clean(user.Email) : "")}");

    /// <summary>Profiles that have the given profile on their buddy list.</summary>
    private string Others(GpMessage message)
    {
        var profileId = message.Int("profileid") ?? 0;
        var sb = new StringBuilder(@"\others\");

        foreach (var (profile, _) in accounts.Search((p, _) => p.Buddies.Contains(profileId)).Take(MaxResults))
        {
            sb.Append($@"\o\{profile.Id}\nick\{GpMessage.Clean(profile.Nick)}\uniquenick\{GpMessage.Clean(profile.UniqueNick)}");
            sb.Append($@"\first\{GpMessage.Clean(profile.Info.GetValueOrDefault("firstname"))}\last\{GpMessage.Clean(profile.Info.GetValueOrDefault("lastname"))}\email\");
        }

        return sb.Append(@"\odone\").Append(GpMessage.Terminator).ToString();
    }

    /// <summary>Uniquenicks for a list of profile ids.</summary>
    private string OthersList(GpMessage message)
    {
        var sb = new StringBuilder(@"\otherslist\");

        foreach (var part in (message["opids"] ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries).Take(MaxResults))
        {
            if (int.TryParse(part, out var id) && accounts.FindProfile(id) is { } profile)
                sb.Append($@"\o\{profile.Id}\uniquenick\{GpMessage.Clean(profile.UniqueNick)}");
        }

        return sb.Append(@"\oldone\").Append(GpMessage.Terminator).ToString();
    }

    /// <summary>Free variations on a wanted uniquenick.</summary>
    private string UniqueSuggestions(GpMessage message)
    {
        var wanted = message["preferrednick"] ?? "";
        var namespaceId = message.Int("namespaceid") ?? 0;
        var suggestions = new List<string>();

        for (var i = 1; wanted.Length > 0 && suggestions.Count < 5 && i < 1000; i++)
        {
            var candidate = $"{wanted}{i}";

            if (accounts.FindByUniqueNick(candidate, namespaceId) is null)
                suggestions.Add(candidate);
        }

        var sb = new StringBuilder($@"\us\{suggestions.Count}");

        foreach (var suggestion in suggestions)
            sb.Append($@"\nick\{GpMessage.Clean(suggestion)}");

        return sb.Append(@"\usdone\").Append(GpMessage.Terminator).ToString();
    }

    /// <summary>The search manager's account creation: <c>\nur\&lt;error&gt;\pid\&lt;profile&gt;</c>.</summary>
    private string NewUser(GpMessage message)
    {
        if (!_options.AllowAccountCreation)
            return GpMessage.Build(("nur", GpConnectionManager.ErrorNewUser));

        var encoded = message["passenc"] ?? message["passwordenc"];
        var password = encoded is null ? message["password"] : GpCrypto.DecodePassword(encoded);

        if (password is null)
            return GpMessage.Build(("nur", GpConnectionManager.ErrorNewUser));

        var result = accounts.Create(message["email"] ?? "", message["nick"] ?? "", message["uniquenick"] ?? "",
            GpCrypto.Md5Hex(password), message.Int("namespaceid") ?? 0, out var profile);

        return result switch
        {
            GpCreateResult.Created => GpMessage.Build(("nur", 0), ("pid", profile!.Id)),
            GpCreateResult.NickExists => GpMessage.Build(("nur", GpConnectionManager.ErrorNewUserNickExists), ("pid", profile!.Id)),
            GpCreateResult.WrongPassword => GpMessage.Build(("nur", GpConnectionManager.ErrorNewUserBadPassword)),
            GpCreateResult.UniqueNickInUse => GpMessage.Build(("nur", GpConnectionManager.ErrorNewUserUniqueNickInUse)),
            _ => GpMessage.Build(("nur", GpConnectionManager.ErrorNewUser)),
        };
    }

    private static bool Matches(string? value, string? wanted) =>
        string.IsNullOrEmpty(wanted) || string.Equals(value, wanted, StringComparison.OrdinalIgnoreCase);
}
