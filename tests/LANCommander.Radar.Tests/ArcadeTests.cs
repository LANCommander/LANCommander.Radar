using System.Net;
using System.Net.Sockets;
using System.Text;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.GameSpy;
using LANCommander.Radar.Protocols.GameSpy.Arcade;
using LANCommander.Radar.Protocols.GameSpy.Peerchat;
using LANCommander.Radar.Protocols.GameSpy.Presence;
using LANCommander.Radar.Protocols.GameSpy.Stats;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Tests;

internal sealed class FakeGpSessions(params int[] online) : IGpSessions
{
    public bool IsOnline(int profileId, IPAddress address) => online.Contains(profileId);
}

internal sealed class TempDirectory : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mp-test-" + Guid.NewGuid().ToString("N"));

    public TempDirectory() => Directory.CreateDirectory(Path);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

public class ArcadeCatalogTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static readonly GameDefinition[] Games =
    [
        new() { Protocol = "gamespy", Name = "nwn", DisplayName = "Neverwinter Nights", SecretKey = "Adv39k" },
        new() { Protocol = "gamespy", Name = "gslive", SecretKey = "Xn221z" },
        new() { Protocol = "gamespy", Name = "nokey" },
        new() { Protocol = "quake3", Name = "Quake3Arena", SecretKey = "unused" },
    ];

    private ArcadeCatalog Catalog(params ArcadeService[] services) =>
        new(Opts.Catalog(Games), Options.Create(new ArcadeOptions { DataPath = _temp.Path, Services = [.. services] }), TimeProvider.System);

    /// <summary>What Arcade does with <c>handoff</c>: CString::Delete(0, 2), then delete every second character from the end.</summary>
    private static string DecodeLikeArcade(string handoff)
    {
        var text = new StringBuilder(handoff).Remove(0, 2);

        for (var i = text.Length - 1; i >= 0; i -= 2)
            text.Remove(i, 1);

        return text.ToString();
    }

    [Fact]
    public void Handoff_CarriesTheSecretKey_TheWayArcadeDecodesIt()
    {
        var handoff = ArcadeCatalog.EncodeHandoff("Adv39k");

        Assert.Equal(14, handoff.Length);
        Assert.Equal("Adv39k", DecodeLikeArcade(handoff));
        Assert.Equal("Adv39k", ArcadeCatalog.DecodeHandoff(handoff));
        Assert.Equal(handoff, ArcadeCatalog.EncodeHandoff("Adv39k"));

        // The chat service shipped with Arcade 2.0.5 decodes the same way.
        Assert.Equal(DecodeLikeArcade("YlDcaugkN6zUkn"), ArcadeCatalog.DecodeHandoff("YlDcaugkN6zUkn"));
    }

    [Fact]
    public void GeneratedServices_AreKeyedGameSpyGames_WithLobbyAndKey()
    {
        var catalog = Catalog();
        var modified = catalog.Modified(0).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

        var line = Assert.Single(modified);
        var parts = line.Split(' ');
        Assert.Equal("nwn", parts[0]);
        Assert.Equal("-", parts[1]);
        Assert.Equal(5, parts.Length);

        var full = catalog.Full(["nwn", "missing"]);
        Assert.StartsWith("[nwn]\r\nfpmt=" + parts[2] + "\r\n", full);
        Assert.Contains("fullname=Neverwinter Nights\r\n", full);
        Assert.Contains("chatchannel=#GSP!nwn\r\n", full);
        Assert.Contains("querygame=nwn\r\n", full);
        Assert.Contains($"handoff={ArcadeCatalog.EncodeHandoff("Adv39k")}\r\n", full);
        Assert.DoesNotContain("[missing]", full);

        Assert.Equal("", catalog.Modified(long.Parse(parts[2])));
    }

    [Fact]
    public void Overrides_ReplaceKeys_AddDetection_AndHide()
    {
        var catalog = Catalog(
            new ArcadeService
            {
                Game = "nwn",
                Full = { ["jointemplate"] = "#EXEPATH# +connect #SERVERIP#:#SERVERPORT#", ["group"] = "RPG" },
                Detect = { ["findexename"] = "nwmain.exe" },
            },
            new ArcadeService { Game = "nokey", Full = { ["fullname"] = "No Key" } });

        var full = catalog.Full(["nwn", "nokey"]);
        Assert.Contains("jointemplate=#EXEPATH# +connect #SERVERIP#:#SERVERPORT#\r\n", full);
        Assert.Contains("group=RPG\r\n", full);
        Assert.DoesNotContain("group=Games", full.Split("[nokey]")[0]);
        Assert.Contains("[nokey]", full);
        Assert.Contains("fullname=No Key\r\n", full);
        Assert.Contains("findexename=nwmain.exe\r\n", catalog.Detect(["nwn"]));

        var hidden = Catalog(new ArcadeService { Game = "nwn", Hidden = true });
        Assert.Equal("", hidden.Modified(0));
    }

    [Fact]
    public void ModificationTimes_SurviveRestarts_AndMoveOnlyWhenAServiceChanges()
    {
        var first = Catalog().Find("nwn")!.Modified;
        Assert.Equal(first, Catalog().Find("nwn")!.Modified);

        var changed = Catalog(new ArcadeService { Game = "nwn", Full = { ["maxplayers"] = "64" } }).Find("nwn")!.Modified;
        Assert.True(changed > first);
    }

    [Fact]
    public void ServiceFiles_AreListedWithMd5_AndServed()
    {
        var directory = Path.Combine(_temp.Path, "services", "nwn");
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, "service_tab.png"), [1, 2, 3]);

        var catalog = Catalog();
        var files = catalog.Files(["nwn"]);
        var fsvid = files.Split("\r\n").Single(l => l.StartsWith("fsvid=", StringComparison.Ordinal))["fsvid=".Length..];
        Assert.Contains($"service_tab.png=1\\", files);
        Assert.Contains("\\5289df737df57326fcdd22597afb1fac\r\n", files);

        var web = ArcadeWebTests.Web(_temp.Path, new GpAccountStore((string?)null), catalog);
        var response = web.Handle(ArcadeWebTests.Get($"/software/services/nwn/{fsvid}/service_tab.png"));
        Assert.Equal(200, response.Status);
        Assert.Equal([1, 2, 3], response.Body);
        Assert.Equal(404, web.Handle(ArcadeWebTests.Get("/software/services/nwn/1/../catalog-state.json")).Status);
    }
}

public class ArcadeWebTests : IDisposable
{
    private const string Password = "hunter2";

    private readonly TempDirectory _temp = new();
    private readonly GpAccountStore _accounts = new((string?)null);
    private readonly GpProfile _profile;
    private readonly ArcadeWebService _web;

    public ArcadeWebTests()
    {
        _accounts.Create("player@example.com", "Player", "Player", GpCrypto.Md5Hex(Password), 1, out var profile);
        _profile = profile!;
        _web = Web(_temp.Path, _accounts);
    }

    public void Dispose() => _temp.Dispose();

    internal static ArcadeWebService Web(string dataPath, GpAccountStore accounts, ArcadeCatalog? catalog = null)
    {
        var options = Options.Create(new ArcadeOptions { DataPath = dataPath, MaxUserRoomsPerProfile = 2 });
        return new ArcadeWebService(
            catalog ?? new ArcadeCatalog(Opts.Catalog(), options, TimeProvider.System),
            new ArcadeImages(options),
            new ArcadeUserRooms(options, TimeProvider.System),
            accounts,
            options,
            NullLogger<ArcadeWebService>.Instance);
    }

    internal static ArcadeHttpRequest Get(string target, string method = "GET", byte[]? body = null, Dictionary<string, string>? headers = null)
    {
        var question = target.IndexOf('?');
        return new ArcadeHttpRequest(method, question < 0 ? target : target[..question],
            ArcadeHttp.ParseQuery(question < 0 ? "" : target[(question + 1)..]), headers ?? [], body ?? []);
    }

    private static string Text(ArcadeHttpResponse response) => Encoding.Latin1.GetString(response.Body);

    [Fact]
    public void Features_MarkTheUserASubscriber_InTheShapeArcadeParses()
    {
        var xml = Text(_web.Handle(Get("/users/features.asmx/GetFeatures?userid=10000000&gameservers=1")));

        // Arcade: drop everything before the first feature, strip the tags, split on '\'.
        var start = xml.IndexOf("<UserSubscriptionFeature>", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var ids = xml[start..]
            .Replace("</ArrayOfUserSubscriptionFeature>", "")
            .Replace("<UserSubscriptionFeature>", "")
            .Replace("</UserSubscriptionFeature>", "")
            .Replace("<FeatureID>", "")
            .Replace("</FeatureID>", "\\")
            .Split('\\', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(["10013"], ids);
    }

    [Fact]
    public void MotdAndVersionCheck()
    {
        Assert.Equal("\\newver\\0\\", Text(_web.Handle(Get("/motd/vercheck.asp?productid=60&versionuniqueid=5228&distid=0&userid=1&uniqueid=x"))));
        Assert.Equal(200, _web.Handle(Get("/motd/motd.asp?productid=60")).Status);
        Assert.Equal(404, _web.Handle(Get("/no/such/thing")).Status);
    }

    [Fact]
    public void PortraitUpload_NeedsThePassword_AndIsServedWhereArcadeLooks()
    {
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4];
        var pid = _profile.Id;

        Assert.StartsWith("GSIERR", Text(_web.Handle(Get($"/software/imglib/ppost.asp?pid={pid}&uid={_profile.UserId}&ppass=wrong&picnum=00001", "POST", jpeg))));
        Assert.StartsWith("GSIERR", Text(_web.Handle(Get($"/software/imglib/ppost.asp?pid={pid}&uid={_profile.UserId}&ppass={Password}&picnum=00001", "POST", "not an image"u8.ToArray()))));
        Assert.Equal("GSIOK", Text(_web.Handle(Get($"/software/imglib/ppost.asp?pid={pid}&uid={_profile.UserId}&ppass={Password}&picnum=00001", "POST", jpeg))));

        var path = $"/software/imglib/portraits/user/{pid / 1_000_000}/{pid / 1000 % 1000}/{pid % 1000}/01001.jpg";
        var image = _web.Handle(Get(path));
        Assert.Equal(200, image.Status);
        Assert.Equal("image/jpeg", image.ContentType);
        Assert.Equal(jpeg, image.Body);

        // Icons are separate, and a multipart upload works too.
        Assert.Equal(404, _web.Handle(Get(path.Replace("portraits", "icons"))).Status);
        var multipart = Encoding.Latin1.GetBytes("--XyZ\r\nContent-Disposition: form-data; name=\"file\"; filename=\"i.jpg\"\r\nContent-Type: image/jpeg\r\n\r\n")
            .Concat(jpeg).Concat(Encoding.Latin1.GetBytes("\r\n--XyZ--\r\n")).ToArray();
        Assert.Equal("GSIOK", Text(_web.Handle(Get($"/software/imglib/ippost.asp?pid={pid}&uid=1&ppass={GpCrypto.Md5Hex(Password)}&picnum=1", "POST", multipart,
            new() { ["Content-Type"] = "multipart/form-data; boundary=XyZ" }))));
        Assert.Equal(jpeg, _web.Handle(Get(path.Replace("portraits", "icons"))).Body);
    }

    [Fact]
    public void UserRooms_CreateReadAndRemove_AreTheOwnersAlone()
    {
        var pass = GpCrypto.Md5Hex(Password);
        var pid = _profile.Id;

        Assert.StartsWith("ERR_FAILURE", Text(_web.Handle(Get($"/software/chatclubs/club.aspx?pid={pid}&passmd5=bad&cmd=create&title=Mine"))));

        var created = Text(_web.Handle(Get($"/software/chatclubs/club.aspx?pid={pid}&passmd5={pass}&cmd=create&title=My+Room&privpw=secret"))).Split('\\');
        Assert.Equal("OK_CREATE", created[0]);
        Assert.StartsWith($"#GSP!cc_{pid}_", created[1]);
        Assert.Equal("My Room", created[2]);
        var channel = Uri.EscapeDataString(created[1]);

        Assert.Equal("OK_GETPW\\secret", Text(_web.Handle(Get($"/software/chatclubs/club.aspx?pid={pid}&passmd5={pass}&cmd=getpw&chan={channel}"))));
        Assert.Equal("My Room", Text(_web.Handle(Get($"/software/chatclubs/club.aspx?cmd=getdesc&chan={channel}"))));
        Assert.Equal("OK_MODIFY", Text(_web.Handle(Get($"/software/chatclubs/club.aspx?pid={pid}&passmd5={pass}&cmd=modify&chan={channel}&privpw="))));
        Assert.Equal("OK_GETPW\\", Text(_web.Handle(Get($"/software/chatclubs/club.aspx?pid={pid}&passmd5={pass}&cmd=getpw&chan={channel}"))));

        Assert.StartsWith("OK_CREATE", Text(_web.Handle(Get($"/software/chatclubs/club.aspx?pid={pid}&passmd5={pass}&cmd=create&title=Two"))));
        Assert.StartsWith("ERR_CLUBLIMIT", Text(_web.Handle(Get($"/software/chatclubs/club.aspx?pid={pid}&passmd5={pass}&cmd=create&title=Three"))));

        Assert.Equal("OK_DESTROY", Text(_web.Handle(Get($"/software/chatclubs/club.aspx?pid={pid}&passmd5={pass}&cmd=destroy&chan={channel}"))));
        Assert.StartsWith("ERR_FAILURE", Text(_web.Handle(Get($"/software/chatclubs/club.aspx?pid={pid}&passmd5={pass}&cmd=getpw&chan={channel}"))));
    }

    [Fact]
    public async Task HttpReader_ParsesRequestLineQueryAndBody()
    {
        var raw = "POST http://www.gamespyarcade.com:28900/software/imglib/ppost.asp?pid=5&ppass=a%20b HTTP/1.0\r\nContent-Length: 4\r\nUser-Agent: Gamespy_Arcade\r\n\r\nDATA"u8.ToArray();
        using var stream = new MemoryStream(raw[10..]);

        var request = await ArcadeHttp.ReadAsync(stream, raw[..10], 1024, CancellationToken.None);

        Assert.NotNull(request);
        Assert.Equal("POST", request.Method);
        Assert.Equal("/software/imglib/ppost.asp", request.Path);
        Assert.Equal("a b", request.Get("ppass"));
        Assert.Equal(5, request.GetInt("pid"));
        Assert.Equal("DATA"u8.ToArray(), request.Body);

        Assert.True(ArcadeHttp.LooksLikeHttp("GET /"u8));
        Assert.True(ArcadeHttp.LooksLikeHttp("PO"u8));
        Assert.False(ArcadeHttp.LooksLikeHttp("\\gamename\\"u8));
    }
}

public class LegacyListModesTests : IAsyncLifetime, IDisposable
{
    private readonly InMemoryServerRegistry _registry = new(TimeProvider.System);
    private readonly TempDirectory _temp = new();
    private GameSpyListServer _list = null!;

    public async Task InitializeAsync()
    {
        var catalog = Opts.Catalog(new GameDefinition { Protocol = "gamespy", Name = "gslive", SecretKey = "Xn221z" },
            new GameDefinition { Protocol = "gamespy", Name = "ut", SecretKey = "Z5Nfb0" });
        var options = Options.Create(new GameSpyOptions { ListPort = 0 });
        var arcadeOptions = Options.Create(new ArcadeOptions { DataPath = _temp.Path, HttpSniffMilliseconds = 300 });
        var web = ArcadeWebTests.Web(_temp.Path, new GpAccountStore((string?)null));

        _list = new GameSpyListServer(_registry, catalog, options, NullLogger<GameSpyListServer>.Instance, null, web, arcadeOptions);
        await _list.StartAsync(CancellationToken.None);

        var now = DateTimeOffset.UtcNow;
        _registry.Upsert(GameServerRecord.Create("gamespy", "ut", new IPEndPoint(IPAddress.Parse("198.51.100.1"), 7778), ServerSource.Local, null, now, TimeSpan.FromMinutes(5),
            new Dictionary<string, string> { ["hostname"] = "Busy \\ Server", ["numplayers"] = "4", ["maxplayers"] = "16", ["mapname"] = "DM-Deck16" }));
        _registry.Upsert(GameServerRecord.Create("gamespy", "ut", new IPEndPoint(IPAddress.Parse("198.51.100.2"), 7778), ServerSource.Local, null, now, TimeSpan.FromMinutes(5),
            new Dictionary<string, string> { ["hostname"] = "Empty", ["numplayers"] = "0", ["maxplayers"] = "16" }));
    }

    public Task DisposeAsync() => _list.StopAsync(CancellationToken.None);

    public void Dispose() => _temp.Dispose();

    private async Task<string> ListAsync(string request)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, _list.LocalEndPoint!.Port);
        var stream = tcp.GetStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var buffer = new byte[8192];

        var greeting = Encoding.Latin1.GetString(buffer, 0, await stream.ReadAsync(buffer, timeout.Token));
        Assert.StartsWith("\\basic\\\\secure\\", greeting);

        await stream.WriteAsync(Encoding.Latin1.GetBytes(request), timeout.Token);
        var reply = new StringBuilder();

        while (!reply.ToString().EndsWith("\\final\\", StringComparison.Ordinal))
        {
            var count = await stream.ReadAsync(buffer, timeout.Token);
            Assert.NotEqual(0, count);
            reply.Append(Encoding.Latin1.GetString(buffer, 0, count));
        }

        return reply.ToString();
    }

    [Fact]
    public async Task Info2_SendsFieldNamesThenRows_AndHonoursWhere()
    {
        var reply = await ListAsync("\\gamename\\gslive\\gamever\\139\\location\\0\\validate\\xxxxxxxx\\enctype\\0\\final\\\\queryid\\1.1\\" +
                                    "\\list\\info2\\gamename\\ut\\where\\numplayers > 0\\final\\");
        var tokens = reply.Split('\\')[1..^2];

        Assert.Equal("fieldcount", tokens[0]);
        var count = int.Parse(tokens[1]);
        var fields = tokens[2..(2 + count)];
        var row = tokens[(2 + count)..];

        Assert.Equal(GameSpyListServer.Info2Fields, fields);
        Assert.Equal(count, row.Length);
        Assert.Equal("198.51.100.1:7778", row[0]);
        Assert.Equal("Busy / Server", row[Array.IndexOf(fields, "hostname")]);
        Assert.Equal("4", row[Array.IndexOf(fields, "numplayers")]);
    }

    [Fact]
    public async Task Groups_ListGroupRooms_WithOtherLast()
    {
        var reply = await ListAsync("\\gamename\\gslive\\gamever\\139\\location\\0\\validate\\xxxxxxxx\\enctype\\0\\final\\\\list\\groups\\gamename\\ut\\final\\");
        var tokens = reply.Split('\\')[1..^2];
        var count = int.Parse(tokens[1]);

        Assert.Equal(GameSpyListServer.GroupFields, tokens[2..(2 + count)]);
        Assert.Equal("other", tokens[1 + count]);
        var row = tokens[(2 + count)..];
        Assert.Equal(count, row.Length);
        Assert.Equal("Lobby", row[1]);
    }

    [Fact]
    public async Task ArcadeHttp_IsServedOnTheListPort()
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, _list.LocalEndPoint!.Port);
        var stream = tcp.GetStream();
        await stream.WriteAsync("GET /motd/vercheck.asp?productid=60 HTTP/1.1\r\nHost: motd.gamespy.com:28900\r\n\r\n"u8.ToArray());

        using var reader = new StreamReader(stream, Encoding.Latin1);
        var response = await reader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.StartsWith("HTTP/1.1 200 OK\r\n", response);
        Assert.EndsWith("\r\n\r\n\\newver\\0\\", response);
    }
}

public class GameStatsTests : IAsyncLifetime
{
    private const int Pid = 20000000;
    private const int Other = 20000001;

    private readonly GpAccountStore _accounts = new((string?)null);
    private GameStatsServer _server = null!;

    public async Task InitializeAsync()
    {
        _accounts.Create("a@example.com", "A", "A", GpCrypto.Md5Hex("x"), 1, out _);
        _accounts.Create("b@example.com", "B", "B", GpCrypto.Md5Hex("x"), 1, out _);

        _server = new GameStatsServer(new PersistentStore(null), Opts.Catalog(new GameDefinition { Protocol = "gamespy", Name = "gslive", SecretKey = "Xn221z" }),
            Options.Create(new GameSpyOptions { GameStatsPort = 0 }), TimeProvider.System, NullLogger<GameStatsServer>.Instance, new FakeGpSessions(Pid), _accounts);
        await _server.StartAsync(CancellationToken.None);
    }

    public Task DisposeAsync() => _server.StopAsync(CancellationToken.None);

    [Fact]
    public async Task Handshake_IsXoredWithGameSpy3D_AndEndsInPlainFinal()
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, _server.LocalEndPoint!.Port);
        var stream = tcp.GetStream();

        var challenge = await ReadMessageAsync(stream);
        Assert.Matches(@"^\\lc\\1\\challenge\\[^\\]{10}\\id\\1$", challenge);

        await stream.WriteAsync(GameStatsServer.Encode("\\auth\\\\gamename\\gslive\\response\\0123456789abcdef0123456789abcdef\\port\\0\\id\\1"));
        Assert.Matches(@"^\\lc\\2\\sesskey\\\d+\\proof\\0\\id\\1$", await ReadMessageAsync(stream));
    }

    private static async Task<string> ReadMessageAsync(NetworkStream stream)
    {
        var data = new List<byte>();
        var buffer = new byte[1024];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        while (!Encoding.Latin1.GetString([.. data]).EndsWith("\\final\\", StringComparison.Ordinal))
        {
            var count = await stream.ReadAsync(buffer, timeout.Token);
            Assert.NotEqual(0, count);
            data.AddRange(buffer.AsSpan(0, count));
        }

        var body = data.Take(data.Count - 7).ToArray();
        GameStatsServer.Xor(body);
        return Encoding.Latin1.GetString(body);
    }

    [Fact]
    public void PersistentData_IsWrittenByItsOwner_AndMergedByKey()
    {
        var session = _server.NewSession(IPAddress.Loopback);
        Assert.Null(_server.Handle(session, "\\getpd\\\\pid\\1\\ptype\\3\\dindex\\0\\keys\\\\lid\\1"));
        Assert.StartsWith("\\lc\\2", _server.Handle(session, "\\auth\\\\gamename\\gslive\\response\\x\\port\\0\\id\\1"));

        Assert.Equal($"\\pauthr\\-1\\lid\\1\\errmsg\\Invalid profile", _server.Handle(session, $"\\authp\\\\pid\\{Other}\\resp\\x\\lid\\1"));
        Assert.Equal($"\\pauthr\\{Pid}\\lid\\2", _server.Handle(session, $"\\authp\\\\pid\\{Pid}\\resp\\x\\lid\\2"));

        Assert.StartsWith("\\setpdr\\1\\lid\\3", _server.Handle(session, $"\\setpd\\\\pid\\{Pid}\\ptype\\3\\dindex\\0\\kv\\1\\lid\\3\\length\\24\\data\\\\chaticon\\7\\chatclubs\\#a"));
        Assert.StartsWith("\\setpdr\\1", _server.Handle(session, $"\\setpd\\\\pid\\{Pid}\\ptype\\3\\dindex\\0\\kv\\1\\lid\\4\\length\\11\\data\\\\chaticon\\9"));

        var all = _server.Handle(session, $"\\getpd\\\\pid\\{Pid}\\ptype\\3\\dindex\\0\\keys\\\\lid\\5")!;
        Assert.EndsWith("\\length\\24\\data\\\\chaticon\\9\\chatclubs\\#a", all);

        var some = _server.Handle(session, $"\\getpd\\\\pid\\{Pid}\\ptype\\3\\dindex\\0\\keys\\chatclubs\x01missing\\lid\\6")!;
        Assert.EndsWith("\\data\\\\chatclubs\\#a\\missing\\", some);

        // Read-only types, other profiles' data and their private data are off limits.
        Assert.StartsWith("\\setpdr\\0", _server.Handle(session, $"\\setpd\\\\pid\\{Pid}\\ptype\\2\\dindex\\0\\kv\\0\\lid\\7\\length\\1\\data\\x"));
        Assert.StartsWith("\\setpdr\\0", _server.Handle(session, $"\\setpd\\\\pid\\{Other}\\ptype\\3\\dindex\\0\\kv\\0\\lid\\8\\length\\1\\data\\x"));
        Assert.StartsWith("\\getpdr\\0", _server.Handle(session, $"\\getpd\\\\pid\\{Other}\\ptype\\1\\dindex\\0\\keys\\\\lid\\9"));

        // Public data is readable by anyone logged in to the game.
        var stranger = _server.NewSession(IPAddress.Loopback);
        _server.Handle(stranger, "\\auth\\\\gamename\\gslive\\response\\x\\port\\0\\id\\1");
        Assert.EndsWith("\\data\\\\chaticon\\9", _server.Handle(stranger, $"\\getpd\\\\pid\\{Pid}\\ptype\\3\\dindex\\0\\keys\\chaticon\\lid\\1"));
    }
}

public class PeerchatOwnedRoomTests : IAsyncLifetime, IDisposable
{
    private const string Game = "gslive";
    private const string SecretKey = "Xn221z";
    private const int OwnerId = 20000000;

    private readonly TempDirectory _temp = new();
    private ArcadeUserRooms _rooms = null!;
    private PeerchatServer _server = null!;

    public async Task InitializeAsync()
    {
        _rooms = new ArcadeUserRooms(Options.Create(new ArcadeOptions { DataPath = _temp.Path }), TimeProvider.System);
        _server = new PeerchatServer(Opts.Catalog(new GameDefinition { Protocol = "gamespy", Name = Game, SecretKey = SecretKey }),
            Options.Create(new GameSpyOptions { PeerchatPort = 0 }), NullLogger<PeerchatServer>.Instance, null, _rooms, new FakeGpSessions(OwnerId));
        await _server.StartAsync(CancellationToken.None);
    }

    public Task DisposeAsync() => _server.StopAsync(CancellationToken.None);

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task UserRoom_KeepsItsKey_AndOnlyItsOwnerIsOp()
    {
        Assert.Equal(ArcadeUserRooms.Result.Ok, _rooms.Create(OwnerId, "Owner's Room", "pw", out var room));

        await using var guest = await PeerchatServerTests.PeerchatClient.ConnectAsync(_server, Game, SecretKey);
        await using var owner = await PeerchatServerTests.PeerchatClient.ConnectAsync(_server, Game, SecretKey);
        await guest.RegisterAsync("Guest", 10, 0, 0, 7, profileId: 20000005);
        await owner.RegisterAsync("Owner", 10, 0, 0, 8, profileId: OwnerId);

        await guest.SendAsync($"JOIN {room!.Channel}");
        await guest.ExpectAsync("475");

        // First in, but not op. The topic comes from the room.
        await guest.SendAsync($"JOIN {room.Channel} pw");
        Assert.Equal("Owner's Room", (await guest.ExpectAsync("332"))[^1]);
        Assert.Equal("Guest", (await guest.ExpectAsync("353"))[^1]);

        // The owner needs no key and runs the room.
        await owner.SendAsync($"JOIN {room.Channel}");
        Assert.Contains("@Owner", (await owner.ExpectAsync("353"))[^1].Split(' '));
    }

    [Fact]
    public async Task ListChatClub_ShowsEveryUserRoom_InArcadeFormat()
    {
        Assert.Equal(ArcadeUserRooms.Result.Ok, _rooms.Create(OwnerId, "Open|Room", "", out var open));
        Assert.Equal(ArcadeUserRooms.Result.Ok, _rooms.Create(OwnerId, "Locked", "pw", out var locked));

        await using var client = await PeerchatServerTests.PeerchatClient.ConnectAsync(_server, Game, SecretKey);
        await client.RegisterAsync("Lister", 10, 0, 0, 7, profileId: OwnerId);
        await client.SendAsync($"JOIN {open!.Channel}");
        await client.ExpectAsync("366");

        await client.SendAsync("LIST chatclub k");
        await client.ExpectAsync("321");
        var rows = new Dictionary<string, IrcLine>();
        for (var i = 0; i < 2; i++)
        {
            var row = await client.ExpectAsync("322");
            rows[row[1]] = row;
        }
        await client.ExpectAsync("323");

        Assert.Equal("1", rows[open.Channel][2]);
        Assert.Equal(@"\mc\1\topic\Open/Room|||0", rows[open.Channel][^1]);
        Assert.Equal("0", rows[locked!.Channel][2]);
        Assert.Equal(@"\mc\0\key\1\topic\Locked|||0", rows[locked.Channel][^1]);
    }
}
