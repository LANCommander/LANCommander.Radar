using System.Net;
using System.Net.Sockets;
using LANCommander.Radar.Protocols.GameSpy;
using LANCommander.Radar.Protocols.GameSpy.Presence;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Tests;

public class GameSpyPresenceTests
{
    // ----- Crypto: vectors from real client packets -----

    [Theory]
    [InlineData("2323", "JMHGwQ__")] // Civilization IV's newuser packet
    [InlineData("password", "ZpOHgVy0nsg_")]
    [InlineData("test", "YpeHhg__")]
    [InlineData("123456", "J8DHxh7t")]
    [InlineData("a", "dw__")]
    public void PasswordEncoding_MatchesClients(string password, string encoded)
    {
        Assert.Equal(encoded, GpCrypto.EncodePassword(password));
        Assert.Equal(password, GpCrypto.DecodePassword(encoded));
    }

    [Fact]
    public void LoginResponse_MatchesCapturedCivilization4Login()
    {
        var passwordMd5 = GpCrypto.Md5Hex("2323");
        const string client = "xMsHUXuWNXL3KMwmhoQZJrP0RVsArCYT";
        const string server = "0000000000";

        Assert.Equal("7f2c9c6685570ea18b7207d2cbd72452", GpCrypto.ClientResponse(passwordMd5, "civ4-tk", client, server));
        Assert.Equal("220d44740e8fce98efa78297dd0f0b6f", GpCrypto.ServerProof(passwordMd5, "civ4-tk", client, server));
    }

    [Fact]
    public void LoginUser_PrefixesPartnerId()
    {
        var passwordMd5 = GpCrypto.Md5Hex("password");
        const string client = "KMylyQbZfqzKn9otxx32q4076sOUnKif";
        const string server = "NRNUJLZMLX";

        Assert.Equal("f2c507f6599a640e137c1c6eabbcc8bc", GpCrypto.ClientResponse(passwordMd5, GpCrypto.LoginUser("spyguy", 0, false), client, server));
        Assert.Equal("42689c71dc082c77212b1207bdcd4ae3", GpCrypto.ServerProof(passwordMd5, GpCrypto.LoginUser("spyguy", 0, false), client, server));
        Assert.Equal("58cf5aa7cae9cd12c04bf4f4f7e90330", GpCrypto.ClientResponse(passwordMd5, GpCrypto.LoginUser("spyguy", 10, false), client, server));
    }

    [Fact]
    public void Message_ParsesCommandAndKeys()
    {
        var message = GpMessage.Parse(@"\login\\challenge\abc\uniquenick\Bob\port\-15737\id\1");

        Assert.Equal("login", message.Command);
        Assert.Equal("abc", message["challenge"]);
        Assert.Equal("Bob", message["uniquenick"]);
        Assert.Equal(-15737, message.Int("port"));
        Assert.Equal(@"\a\x/y\final\", GpMessage.Build(("a", @"x\y")));
    }

    // ----- Account store -----

    [Fact]
    public void AccountStore_CreatesAccountsAndProfiles()
    {
        var store = new GpAccountStore((string?)null);
        var hash = GpCrypto.Md5Hex("pw");

        Assert.Equal(GpCreateResult.Created, store.Create("a@example.com", "Alpha", "alpha", hash, 1, out var first));
        Assert.Equal(GpCreateResult.Created, store.Create("A@Example.com", "Second", "", hash, 1, out var second));
        Assert.Equal(first!.UserId, second!.UserId);

        Assert.Equal(GpCreateResult.NickExists, store.Create("a@example.com", "Alpha", "", hash, 1, out var existing));
        Assert.Equal(first.Id, existing!.Id);
        Assert.Equal(GpCreateResult.WrongPassword, store.Create("a@example.com", "Third", "", GpCrypto.Md5Hex("other"), 1, out _));
        Assert.Equal(GpCreateResult.UniqueNickInUse, store.Create("b@example.com", "Beta", "ALPHA", hash, 1, out _));
        Assert.Equal(GpCreateResult.Invalid, store.Create("no-at-sign", "Beta", "", hash, 1, out _));

        Assert.Same(first, store.FindByUniqueNick("Alpha", 1));
        Assert.Same(second, store.FindProfile(store.FindUser("a@example.com")!, "Second"));
    }

    [Fact]
    public void AccountStore_PersistsAcrossRestarts()
    {
        var path = Path.Combine(Path.GetTempPath(), $"gp-{Guid.NewGuid():N}.json");

        try
        {
            var store = new GpAccountStore(path);
            store.Create("a@example.com", "Alpha", "alpha", GpCrypto.Md5Hex("pw"), 0, out var profile);
            store.Update(() => profile!.Buddies.Add(12345));

            var reloaded = new GpAccountStore(path);
            var loaded = reloaded.FindByUniqueNick("alpha")!;

            Assert.Equal(profile!.Id, loaded.Id);
            Assert.Contains(12345, loaded.Buddies);
            Assert.Equal(GpCreateResult.Created, reloaded.Create("b@example.com", "Beta", "", GpCrypto.Md5Hex("pw"), 0, out var next));
            Assert.True(next!.Id > loaded.Id);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ----- Connection manager, end to end -----

    [Fact]
    public async Task ConnectionManager_NewUserLoginAndProof()
    {
        await using var node = await PresenceNode.StartAsync();
        await using var client = await GpClient.ConnectAsync(node.Gpcm);

        var reply = await client.NewUserAsync("a@example.com", "Alpha", "alpha", "secret");
        Assert.Equal("nur", reply.Command);
        Assert.NotNull(reply.Int("profileid"));

        // Same connection: the SDK logs in right after creating the account.
        var login = await client.LoginUniqueAsync("alpha", "secret");
        Assert.Equal("lc", login.Command);
        Assert.Equal("2", login.CommandValue);
        Assert.Equal(client.ExpectedProof, login["proof"]);
        Assert.Equal(reply["profileid"], login["profileid"]);
    }

    [Fact]
    public async Task ConnectionManager_RejectsWrongPasswordAndUnknownUser()
    {
        await using var node = await PresenceNode.StartAsync();
        node.Accounts.Create("a@example.com", "Alpha", "alpha", GpCrypto.Md5Hex("secret"), 0, out _);

        await using (var client = await GpClient.ConnectAsync(node.Gpcm))
        {
            var reply = await client.LoginUniqueAsync("alpha", "wrong");
            Assert.Equal("error", reply.Command);
            Assert.Equal(GpConnectionManager.ErrorBadPassword, reply.Int("err"));
            Assert.NotNull(reply["fatal"]);
        }

        await using (var client = await GpClient.ConnectAsync(node.Gpcm))
        {
            var reply = await client.LoginUserAsync("Alpha", "nobody@example.com", "secret");
            Assert.Equal(GpConnectionManager.ErrorBadEmail, reply.Int("err"));
        }

        await using (var client = await GpClient.ConnectAsync(node.Gpcm))
        {
            var reply = await client.LoginUserAsync("Alpha", "a@example.com", "secret");
            Assert.Equal("lc", reply.Command);
            Assert.Equal(client.ExpectedProof, reply["proof"]);
        }
    }

    [Fact]
    public async Task ConnectionManager_BuddyRequestAuthorizationAndStatus()
    {
        await using var node = await PresenceNode.StartAsync();
        node.Accounts.Create("a@example.com", "Alpha", "alpha", GpCrypto.Md5Hex("pw"), 0, out var alpha);
        node.Accounts.Create("b@example.com", "Beta", "beta", GpCrypto.Md5Hex("pw"), 0, out var beta);

        await using var a = await GpClient.ConnectAsync(node.Gpcm);
        await using var b = await GpClient.ConnectAsync(node.Gpcm);
        await a.LoginUniqueAsync("alpha", "pw");
        await b.LoginUniqueAsync("beta", "pw");

        await a.SendAsync(GpMessage.Build(("addbuddy", ""), ("sesskey", 1), ("newprofileid", beta!.Id), ("reason", "hi")));
        var request = await b.ReadUntilAsync("bm");
        Assert.Equal("2", request.CommandValue);
        Assert.Equal(alpha!.Id, request.Int("f"));
        Assert.Matches(@"^hi\|signed\|[0-9a-f]{32}$", request["msg"]);

        await b.SendAsync(GpMessage.Build(("status", 1), ("sesskey", 1), ("statstring", "Online"), ("locstring", "lobby")));
        await b.SendAsync(GpMessage.Build(("authadd", ""), ("sesskey", 1), ("fromprofileid", alpha.Id), ("sig", new string('0', 32))));

        var auth = await a.ReadUntilAsync("bm");
        Assert.Equal("4", auth.CommandValue);
        var status = await a.ReadUntilAsync("bm");
        Assert.Equal("100", status.CommandValue);
        Assert.Equal(beta.Id, status.Int("f"));
        Assert.StartsWith("|s|1|ss|Online|ls|lobby|ip|2130706433|", status["msg"]);

        // Later changes reach the buddy without asking.
        await b.SendAsync(GpMessage.Build(("status", 2), ("sesskey", 1), ("statstring", "Playing"), ("locstring", "")));
        var playing = await a.ReadUntilAsync("bm");
        Assert.StartsWith("|s|2|ss|Playing|", playing["msg"]);

        // Messages are relayed with the sender filled in.
        await a.SendAsync(GpMessage.Build(("bm", 1), ("sesskey", 1), ("t", beta.Id), ("msg", "gg")));
        var chat = await b.ReadUntilAsync("bm");
        Assert.Equal(alpha.Id, chat.Int("f"));
        Assert.Equal("gg", chat["msg"]);

        // Logging out tells the buddy.
        await b.SendAsync(GpMessage.Build(("logout", ""), ("sesskey", 1)));
        var offline = await a.ReadUntilAsync("bm");
        Assert.StartsWith("|s|0|", offline["msg"]);
    }

    [Fact]
    public async Task ConnectionManager_DeliversRequestsMadeWhileOffline()
    {
        await using var node = await PresenceNode.StartAsync();
        node.Accounts.Create("a@example.com", "Alpha", "alpha", GpCrypto.Md5Hex("pw"), 0, out var alpha);
        node.Accounts.Create("b@example.com", "Beta", "beta", GpCrypto.Md5Hex("pw"), 0, out var beta);

        await using (var a = await GpClient.ConnectAsync(node.Gpcm))
        {
            await a.LoginUniqueAsync("alpha", "pw");
            await a.SendAsync(GpMessage.Build(("addbuddy", ""), ("sesskey", 1), ("newprofileid", beta!.Id), ("reason", "")));
            await WaitForAsync(() => node.Accounts.Read(() => beta.PendingRequests.ContainsKey(alpha!.Id)));
        }

        await using var b = await GpClient.ConnectAsync(node.Gpcm);
        await b.LoginUniqueAsync("beta", "pw");
        var request = await b.ReadUntilAsync("bm");
        Assert.Equal("2", request.CommandValue);
        Assert.Equal(alpha!.Id, request.Int("f"));
    }

    [Fact]
    public async Task ConnectionManager_SecondLoginKicksTheFirst()
    {
        await using var node = await PresenceNode.StartAsync();
        node.Accounts.Create("a@example.com", "Alpha", "alpha", GpCrypto.Md5Hex("pw"), 0, out _);

        await using var first = await GpClient.ConnectAsync(node.Gpcm);
        await first.LoginUniqueAsync("alpha", "pw");
        await using var second = await GpClient.ConnectAsync(node.Gpcm);
        await second.LoginUniqueAsync("alpha", "pw");

        var kicked = await first.ReadUntilAsync("error");
        Assert.Equal(GpConnectionManager.ErrorForcedDisconnect, kicked.Int("err"));
        Assert.Equal(1, node.Gpcm.OnlineCount);
    }

    [Fact]
    public async Task ConnectionManager_GetProfileHidesOtherPeoplesEmail()
    {
        await using var node = await PresenceNode.StartAsync();
        node.Accounts.Create("a@example.com", "Alpha", "alpha", GpCrypto.Md5Hex("pw"), 0, out var alpha);
        node.Accounts.Create("b@example.com", "Beta", "beta", GpCrypto.Md5Hex("pw"), 0, out var beta);

        await using var a = await GpClient.ConnectAsync(node.Gpcm);
        await a.LoginUniqueAsync("alpha", "pw");

        await a.SendAsync(GpMessage.Build(("getprofile", ""), ("sesskey", 1), ("profileid", beta!.Id), ("id", 2)));
        var other = await a.ReadUntilAsync("pi");
        Assert.Equal("Beta", other["nick"]);
        Assert.Null(other["email"]);
        Assert.Equal(32, other["sig"]!.Length);
        Assert.Equal("2", other["id"]);

        await a.SendAsync(GpMessage.Build(("getprofile", ""), ("sesskey", 1), ("profileid", alpha!.Id), ("id", 3)));
        Assert.Equal("a@example.com", (await a.ReadUntilAsync("pi"))["email"]);
    }

    // ----- Search manager -----

    [Fact]
    public void SearchManager_ChecksAccountsAndSearches()
    {
        var store = new GpAccountStore((string?)null);
        store.Create("a@example.com", "Alpha", "alpha", GpCrypto.Md5Hex("pw"), 1, out var alpha);
        store.Create("a@example.com", "Alt", "", GpCrypto.Md5Hex("pw"), 1, out _);
        var search = new GpSearchManager(store, Options.Create(new PresenceOptions()), NullLogger<GpSearchManager>.Instance);

        Assert.Equal(@"\vr\1\final\", search.Handle(GpMessage.Parse(@"\valid\\email\A@example.com\gamename\gmtest")));
        Assert.Equal(@"\vr\0\final\", search.Handle(GpMessage.Parse(@"\valid\\email\x@example.com")));

        var pw = GpCrypto.EncodePassword("pw");
        Assert.Equal(@"\nr\2\nick\Alpha\uniquenick\alpha\nick\Alt\uniquenick\\ndone\\final\", search.Handle(GpMessage.Parse($@"\nicks\\email\a@example.com\passenc\{pw}")));
        Assert.Equal(@"\nr\3587\ndone\\final\", search.Handle(GpMessage.Parse($@"\nicks\\email\a@example.com\passenc\{GpCrypto.EncodePassword("no")}")));
        Assert.Equal($@"\cur\0\pid\{alpha!.Id}\final\", search.Handle(GpMessage.Parse($@"\check\\nick\Alpha\email\a@example.com\passenc\{pw}")));
        Assert.Equal(@"\cur\3586\final\", search.Handle(GpMessage.Parse($@"\check\\nick\Nope\email\a@example.com\passenc\{pw}")));

        // Searching by nick doesn't reveal the email. Searching by email echoes it.
        var byNick = search.Handle(GpMessage.Parse(@"\search\\sesskey\1\profileid\1\namespaceid\1\nick\alpha"))!;
        Assert.Contains($@"\bsr\{alpha.Id}\nick\Alpha", byNick);
        Assert.Contains(@"\email\\bsrdone\\more\0", byNick);
        Assert.Contains(@"\email\a@example.com", search.Handle(GpMessage.Parse(@"\search\\sesskey\1\email\a@example.com"))!);
        Assert.Equal(@"\bsrdone\\more\0\final\", search.Handle(GpMessage.Parse(@"\search\\sesskey\1")));

        Assert.Equal(@"\us\5\nick\alpha1\nick\alpha2\nick\alpha3\nick\alpha4\nick\alpha5\usdone\\final\", search.Handle(GpMessage.Parse(@"\uniquesearch\\preferrednick\alpha\namespaceid\1")));
    }

    [Fact]
    public void SearchManager_NewUserReportsErrorsInline()
    {
        var store = new GpAccountStore((string?)null);
        var search = new GpSearchManager(store, Options.Create(new PresenceOptions()), NullLogger<GpSearchManager>.Instance);
        var pw = GpCrypto.EncodePassword("pw");

        var created = search.Handle(GpMessage.Parse($@"\newuser\\nick\Alpha\email\a@example.com\passenc\{pw}\productID\1\namespaceid\0\uniquenick\\partnerid\0\gamename\gmtest"))!;
        Assert.StartsWith(@"\nur\0\pid\", created);
        Assert.StartsWith(@"\nur\513\pid\", search.Handle(GpMessage.Parse($@"\newuser\\nick\Alpha\email\a@example.com\passenc\{pw}")));
        Assert.Equal(@"\nur\514\final\", search.Handle(GpMessage.Parse($@"\newuser\\nick\Beta\email\a@example.com\passenc\{GpCrypto.EncodePassword("x")}")));
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(20);

        Assert.True(condition());
    }

    private sealed class PresenceNode : IAsyncDisposable
    {
        public required GpAccountStore Accounts { get; init; }
        public required GpConnectionManager Gpcm { get; init; }

        public static async Task<PresenceNode> StartAsync()
        {
            var accounts = new GpAccountStore((string?)null);
            var options = Options.Create(new PresenceOptions { ConnectionManagerPort = 0, SearchManagerPort = 0 });
            var gpcm = new GpConnectionManager(accounts, options, TimeProvider.System, NullLogger<GpConnectionManager>.Instance);
            await gpcm.StartAsync(CancellationToken.None);
            return new PresenceNode { Accounts = accounts, Gpcm = gpcm };
        }

        public async ValueTask DisposeAsync() => await Gpcm.StopAsync(CancellationToken.None);
    }

    /// <summary>Speaks the client side of gpcm, as the GP SDK does.</summary>
    private sealed class GpClient : IAsyncDisposable
    {
        private readonly TcpClient _tcp;
        private readonly GpMessageReader _reader;
        private string _serverChallenge = "";

        public string ExpectedProof { get; private set; } = "";

        private GpClient(TcpClient tcp)
        {
            _tcp = tcp;
            _reader = new GpMessageReader(tcp.GetStream());
        }

        public static async Task<GpClient> ConnectAsync(GpConnectionManager server)
        {
            var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, server.LocalEndPoint!.Port);
            var client = new GpClient(tcp);

            var greeting = await client.ReadAsync();
            Assert.Equal("lc", greeting.Command);
            Assert.Equal("1", greeting.CommandValue);
            Assert.Equal("1", greeting["id"]);
            client._serverChallenge = greeting["challenge"]!;
            Assert.Equal(10, client._serverChallenge.Length);
            return client;
        }

        public Task SendAsync(string message) => _tcp.GetStream().WriteAsync(GameSpyText.Encoding.GetBytes(message)).AsTask();

        public async Task<GpMessage> ReadAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var text = await _reader.ReadAsync(timeout.Token);
            Assert.NotNull(text);
            return GpMessage.Parse(text);
        }

        /// <summary>Skips unrelated pushes (buddy lists, keepalives) until a <paramref name="command"/> arrives.</summary>
        public async Task<GpMessage> ReadUntilAsync(string command)
        {
            while (true)
            {
                var message = await ReadAsync();

                if (message.Command == command)
                    return message;
            }
        }

        public async Task<GpMessage> NewUserAsync(string email, string nick, string uniqueNick, string password)
        {
            await SendAsync(GpMessage.Build(("newuser", ""), ("email", email), ("nick", nick), ("passwordenc", GpCrypto.EncodePassword(password)),
                ("productid", 0), ("gamename", "gmtest"), ("namespaceid", 0), ("uniquenick", uniqueNick), ("partnerid", 0), ("id", 1)));
            return await ReadAsync();
        }

        public Task<GpMessage> LoginUniqueAsync(string uniqueNick, string password) => LoginAsync("uniquenick", uniqueNick, password);

        public Task<GpMessage> LoginUserAsync(string nick, string email, string password) => LoginAsync("user", $"{nick}@{email}", password);

        private async Task<GpMessage> LoginAsync(string key, string identity, string password)
        {
            var challenge = GameSpyText.RandomChallenge(32);
            var hash = GpCrypto.Md5Hex(password);
            ExpectedProof = GpCrypto.ServerProof(hash, identity, challenge, _serverChallenge);

            await SendAsync(GpMessage.Build(("login", ""), ("challenge", challenge), (key, identity), ("partnerid", 0),
                ("response", GpCrypto.ClientResponse(hash, identity, challenge, _serverChallenge)), ("port", 6500),
                ("productid", 0), ("gamename", "gmtest"), ("namespaceid", 0), ("sdkrevision", 11), ("quiet", 0), ("id", 1)));

            return await ReadAsync();
        }

        public ValueTask DisposeAsync()
        {
            _tcp.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
