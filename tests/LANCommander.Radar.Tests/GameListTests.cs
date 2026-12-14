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
        var path = Path.Combine(Path.GetTempPath(), $"gslist-{Guid.NewGuid():N}.cfg");
        File.WriteAllText(path, Row("Unreal Tournament", "ut", "uMctFb") + "\n" + Row("Battlefield 1942", "bfield1942", "HpWx9z"));

        try
        {
            var catalog = new GameCatalog(Opts.Monitor(new RadarOptions
            {
                GameLists = [new() { Path = path }],
                Games = [new GameDefinition { Protocol = "gamespy", Name = "ut", SecretKey = "Z5Nfb0" }],
            }));

            Assert.Equal("Z5Nfb0", catalog.Find("gamespy", "UT")!.SecretKey);
            Assert.Equal("HpWx9z", catalog.Find("GameSpy", "bfield1942")!.SecretKey);
            Assert.Null(catalog.Find("quake3", "bfield1942"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ListPath_DefaultsToUrlFileNameInDataFolder()
    {
        var path = new GameListSource { Url = "https://example.test/papers/gslist.cfg?x=1" }.ResolvePath();

        Assert.Equal(Path.Combine(AppContext.BaseDirectory, GameListSource.DefaultDirectory, "gslist.cfg"), path);
        Assert.Null(new GameListSource().ResolvePath());
        Assert.Null(new GameListSource { Url = "https://example.test/" }.ResolvePath());
    }

    [Fact]
    public async Task Downloader_FetchesMissingLists_AndCombinesThemInOrder()
    {
        var directory = Directory.CreateTempSubdirectory();

        try
        {
            var cfg = Path.Combine(directory.FullName, "lists", "gslist.cfg");
            var json = Path.Combine(directory.FullName, "lists", "extra.json");
            var existing = Path.Combine(directory.FullName, "existing.cfg");
            File.WriteAllText(existing, Row("Kept", "kept", "Keep01"));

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
                    new() { Url = "http://lists.test/extra.json", Path = json },
                    new() { Url = "http://lists.test/gslist.cfg", Path = cfg },
                    new() { Url = "http://lists.test/existing.cfg", Path = existing },
                ],
            };

            await new GameListDownloader(Microsoft.Extensions.Options.Options.Create(options), new HttpClient(handler)).EnsureAsync();

            Assert.DoesNotContain("http://lists.test/existing.cfg", handler.Requested);
            Assert.True(File.Exists(cfg) && File.Exists(json));

            var catalog = new GameCatalog(Opts.Monitor(options));
            Assert.Equal("Z5Nfb0", catalog.Find("gamespy", "ut")!.SecretKey); // earlier list wins
            Assert.Equal("HpWx9z", catalog.Find("gamespy", "bfield1942")!.SecretKey);
            Assert.Equal("Keep01", catalog.Find("gamespy", "kept")!.SecretKey);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task Downloader_DoesNotSaveFailedOrEmptyDownloads()
    {
        var directory = Directory.CreateTempSubdirectory();

        try
        {
            var empty = Path.Combine(directory.FullName, "empty.cfg");
            var missing = Path.Combine(directory.FullName, "missing.cfg");
            var handler = new StubHandler(new() { ["http://lists.test/empty.cfg"] = "<html>Not here</html>" });

            var options = new RadarOptions
            {
                GameLists =
                [
                    new() { Url = "http://lists.test/empty.cfg", Path = empty },
                    new() { Url = "http://lists.test/missing.cfg", Path = missing },
                ],
            };

            await new GameListDownloader(Microsoft.Extensions.Options.Options.Create(options), new HttpClient(handler)).EnsureAsync();

            Assert.Equal(2, handler.Requested.Count);
            Assert.False(File.Exists(empty));
            Assert.False(File.Exists(missing));
        }
        finally
        {
            directory.Delete(true);
        }
    }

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
