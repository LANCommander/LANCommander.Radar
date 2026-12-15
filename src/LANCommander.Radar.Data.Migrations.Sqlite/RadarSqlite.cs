using LANCommander.Server.Plugins.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace LANCommander.Radar.Data.Migrations.Sqlite;

/// <summary>
/// The standalone app's database: a SQLite file holding the same <c>Plugin_Radar_*</c> tables, with
/// the same migrations, that LANCommander keeps for the plugin.
/// </summary>
public static class RadarSqlite
{
    /// <summary>Options for <paramref name="connectionString"/>, named and with the history table LANCommander uses.</summary>
    public static DbContextOptions Options(string connectionString)
    {
        var builder = new DbContextOptionsBuilder();

        // The migrations assembly as an Assembly, and last: in EF Core 9 a relational option set
        // after it copies the options without it.
        builder.UseSqlite(connectionString, options => options
            .MigrationsHistoryTable(PluginDataIds.HistoryTable(RadarDbContext.RadarDataId))
            .MigrationsAssembly(typeof(RadarSqlite).Assembly));

        return builder.UsePluginIdentity(RadarDbContext.RadarDataId).Options;
    }

    /// <summary>
    /// Creates the database file's folder, applies any pending migrations and turns on write-ahead
    /// logging, so readers don't wait on the node's writes.
    /// </summary>
    public static async Task<RadarDbContextFactory> OpenAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        var dataSource = new SqliteConnectionStringBuilder(connectionString).DataSource;

        if (!string.IsNullOrEmpty(dataSource) && dataSource != ":memory:" && Path.GetDirectoryName(Path.GetFullPath(dataSource)) is { Length: > 0 } directory)
            Directory.CreateDirectory(directory);

        var factory = new RadarDbContextFactory(Options(connectionString));

        await using var db = factory.CreateDbContext();
        await db.Database.MigrateAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", cancellationToken);

        return factory;
    }
}
