using LANCommander.Radar.Core;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Tests;

internal sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public ManualTimeProvider() : this(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)) { }

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

internal sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
{
    public T CurrentValue { get; } = value;
    public T Get(string? name) => CurrentValue;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
}

internal static class Opts
{
    public static IOptionsMonitor<T> Monitor<T>(T value) => new StaticOptionsMonitor<T>(value);

    public static IGameCatalog Catalog(params GameDefinition[] games) =>
        new GameCatalog(Monitor(new RadarOptions { Games = [.. games] }), new InMemoryGameListStore());
}

/// <summary>
/// A migrated Radar database in a SQLite file of its own, as the standalone app opens it. Unpooled,
/// so the file can be deleted afterwards.
/// </summary>
internal sealed class TestDatabase : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "radar-db-tests-" + Guid.NewGuid().ToString("N"));

    private TestDatabase()
    {
        Directory.CreateDirectory(_directory);
        ConnectionString = $"Data Source={Path.Combine(_directory, "radar.db")};Pooling=False";
    }

    public string ConnectionString { get; }

    public LANCommander.Radar.Data.RadarDbContextFactory Contexts { get; private set; } = null!;

    public static async Task<TestDatabase> CreateAsync()
    {
        var database = new TestDatabase();
        database.Contexts = await LANCommander.Radar.Data.Migrations.Sqlite.RadarSqlite.OpenAsync(database.ConnectionString);
        return database;
    }

    public static TestDatabase Create() => CreateAsync().GetAwaiter().GetResult();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // A context still open somewhere; it's only a temp folder.
        }
    }
}
