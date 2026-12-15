using System.Text;
using LANCommander.Radar.Core;

namespace LANCommander.Radar.Tests;

public class GameListTests
{
    private static string Row(string name, string gamename, string key = "") =>
        name.PadRight(54) + gamename.PadRight(19) + key;

    [Fact]
    public void ParsesFixedWidthRows_IncludingNamesWithDoubleSpaces()
    {
        var file = string.Join("\n",
            Row("12Iron  Automatch (DS)", "12irondsam", "RxXhtd"),
            Row("1701 A.D.", "1701AD"),
            "GSLISTVER: 0.8.11a");

        var games = GameListLoader.ParseGslist(Encoding.UTF8.GetBytes(file));

        Assert.Equal(2, games.Count);
        Assert.Equal("12Iron  Automatch (DS)", games[0].DisplayName);
        Assert.Equal("12irondsam", games[0].Name);
        Assert.Equal("RxXhtd", games[0].SecretKey);
        Assert.Equal("gamespy", games[0].Protocol);
        Assert.Null(games[1].SecretKey);
    }

    [Fact]
    public void DuplicateGamenames_MergeKeys_FirstIsPrimary()
    {
        var file = string.Join("\r\n",
            Row("Tactical Ops: Assault on Terror", "ut", "uMctFb"),
            Row("Unreal Tournament", "ut", "Z5Nfb0"),
            Row("Unreal Tournament (again)", "UT", "Z5Nfb0"));

        var game = Assert.Single(GameListLoader.ParseGslist(Encoding.UTF8.GetBytes(file)));

        Assert.Equal("uMctFb", game.SecretKey);
        Assert.Equal(["Z5Nfb0"], game.AlternateSecretKeys);
        Assert.Equal(["uMctFb", "Z5Nfb0"], game.AllSecretKeys);
    }

    [Fact]
    public void ToleratesOffColumnRows_Latin1Lines_AndJunkGamenames()
    {
        var offColumn = "Survivor Ultimate".PadRight(54) + "survivor        H2du2    ";
        var latin1 = Encoding.Latin1.GetBytes(Row("Explomän", "exploeman", "8dvXYZ") + "\n");
        var junk = Encoding.UTF8.GetBytes(Row("bädmasterid", "bädmasteri", "d") + "\n");

        byte[] content = [.. Encoding.UTF8.GetBytes(offColumn + "\n"), .. latin1, .. junk];
        var games = GameListLoader.ParseGslist(content);

        Assert.Equal(2, games.Count);
        Assert.Equal("H2du2", games[0].SecretKey);
        Assert.Equal("Explomän", games[1].DisplayName);
    }

    [Fact]
    public void ConfiguredGamesOverrideListEntries()
    {
        var lists = new InMemoryGameListStore();
        lists.Save(List("gslist.cfg", Row("Unreal Tournament", "ut", "uMctFb") + "\n" + Row("Battlefield 1942", "bfield1942", "HpWx9z")));

        var catalog = new GameCatalog(Opts.Monitor(new RadarOptions
        {
            GameLists = [new() { Name = "gslist.cfg" }],
            Games = [new GameDefinition { Protocol = "gamespy", Name = "ut", SecretKey = "Z5Nfb0" }],
        }), lists);

        Assert.Equal("Z5Nfb0", catalog.Find("gamespy", "UT")!.SecretKey);
        Assert.Equal("HpWx9z", catalog.Find("GameSpy", "bfield1942")!.SecretKey);
        Assert.Null(catalog.Find("quake3", "bfield1942"));
    }

    [Fact]
    public void ListName_DefaultsToUrlFileName()
    {
        Assert.Equal("gslist.cfg", new GameListSource { Url = "https://example.test/papers/gslist.cfg?x=1" }.ResolveName());
        Assert.Equal("mine.json", new GameListSource { Url = "https://example.test/papers/gslist.cfg", Name = " mine.json " }.ResolveName());
        Assert.Null(new GameListSource().ResolveName());
        Assert.Null(new GameListSource { Url = "https://example.test/" }.ResolveName());
    }

    [Fact]
    public async Task Downloader_FetchesMissingLists_AndCombinesThemInOrder()
    {
        var lists = new InMemoryGameListStore();
        lists.Save(List("existing.cfg", Row("Kept", "kept", "Keep01")));

        var responses = new Dictionary<string, string>
        {
            ["http://lists.test/gslist.cfg"] = Row("Unreal Tournament", "ut", "uMctFb") + "\n" + Row("Battlefield 1942", "bfield1942", "HpWx9z"),
            ["http://lists.test/extra.json"] = """[{ "Protocol": "gamespy", "Name": "ut", "SecretKey": "Z5Nfb0" }]""",
            ["http://lists.test/existing.cfg"] = "should not be fetched",
        };
        var handler = new StubHandler(responses);

        var options = new RadarOptions
        {
            GameLists =
            [
                new() { Url = "http://lists.test/extra.json" },
                new() { Url = "http://lists.test/gslist.cfg" },
                new() { Url = "http://lists.test/existing.cfg" },
            ],
        };

        await new GameListDownloader(Microsoft.Extensions.Options.Options.Create(options), lists, new HttpClient(handler)).EnsureAsync();

        Assert.DoesNotContain("http://lists.test/existing.cfg", handler.Requested);
        Assert.Equal("http://lists.test/gslist.cfg", lists.Load("gslist.cfg")!.Url);
        Assert.NotNull(lists.Load("extra.json"));

        var catalog = new GameCatalog(Opts.Monitor(options), lists);
        Assert.Equal("Z5Nfb0", catalog.Find("gamespy", "ut")!.SecretKey); // earlier list wins
        Assert.Equal("HpWx9z", catalog.Find("gamespy", "bfield1942")!.SecretKey);
        Assert.Equal("Keep01", catalog.Find("gamespy", "kept")!.SecretKey);
    }

    [Fact]
    public async Task Downloader_DoesNotSaveFailedOrEmptyDownloads()
    {
        var lists = new InMemoryGameListStore();
        var handler = new StubHandler(new() { ["http://lists.test/empty.cfg"] = "<html>Not here</html>" });

        var options = new RadarOptions
        {
            GameLists =
            [
                new() { Url = "http://lists.test/empty.cfg" },
                new() { Url = "http://lists.test/missing.cfg" },
            ],
        };

        await new GameListDownloader(Microsoft.Extensions.Options.Options.Create(options), lists, new HttpClient(handler)).EnsureAsync();

        Assert.Equal(2, handler.Requested.Count);
        Assert.Null(lists.Load("empty.cfg"));
        Assert.Null(lists.Load("missing.cfg"));
    }

    private static StoredGameList List(string name, string content) =>
        new(name, System.Text.Encoding.Latin1.GetBytes(content), null, DateTimeOffset.UtcNow);

    private sealed class StubHandler(Dictionary<string, string> responses) : HttpMessageHandler
    {
        public List<string> Requested { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            Requested.Add(url);

            return Task.FromResult(responses.TryGetValue(url, out var body)
                ? new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) }
                : new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }
}
