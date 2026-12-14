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
        new GameCatalog(Monitor(new RadarOptions { Games = [.. games] }));
}
