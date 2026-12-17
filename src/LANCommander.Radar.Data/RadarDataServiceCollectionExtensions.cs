using LANCommander.Radar.Core;
using LANCommander.Radar.Discord;
using LANCommander.Radar.Federation;
using LANCommander.Radar.Protocols.GameSpy.Arcade;
using LANCommander.Radar.Protocols.GameSpy.Presence;
using LANCommander.Radar.Protocols.GameSpy.Stats;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LANCommander.Radar.Data;

/// <summary>Creates contexts from fixed options: how the standalone app hands out its own database.</summary>
public sealed class RadarDbContextFactory(DbContextOptions options) : IDbContextFactory<RadarDbContext>
{
    public RadarDbContext CreateDbContext() => new(options);
}

public static class RadarDataServiceCollectionExtensions
{
    /// <summary>
    /// Keeps everything a node stores in its database. The host registers
    /// <c>IDbContextFactory&lt;RadarDbContext&gt;</c>: LANCommander does for the plugin, and the
    /// standalone app registers a <see cref="RadarDbContextFactory"/> over its SQLite file.
    /// </summary>
    public static IServiceCollection AddRadarData(this IServiceCollection services)
    {
        services.AddSingleton<IUpstreamCache, DbUpstreamCache>();
        services.AddSingleton<IGameListStore, DbGameListStore>();
        services.AddSingleton<INodeKeyStore, DbNodeKeyStore>();
        services.AddSingleton<IGpAccountStorage, DbGpAccountStorage>();
        services.AddSingleton<IStatsStorage, DbStatsStorage>();
        services.AddSingleton<IArcadeStorage, DbArcadeStorage>();
        services.AddSingleton<IDiscordStatusStore, DbDiscordStatusStore>();

        return services;
    }
}
