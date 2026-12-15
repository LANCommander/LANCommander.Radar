using LANCommander.Server.Plugins.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

[assembly: PluginMigrations(typeof(LANCommander.Radar.Data.RadarDbContext), DatabaseEngine.Sqlite)]

namespace LANCommander.Radar.Data.Migrations.Sqlite;

/// <summary>Builds the context for <c>dotnet ef</c>, named and with the history table LANCommander uses.</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<RadarDbContext>
{
    public RadarDbContext CreateDbContext(string[] args)
    {
        var builder = new DbContextOptionsBuilder();

        // The migrations assembly by name: EF's design-time tooling reads the name, not an Assembly
        builder.UseSqlite("Data Source=:memory:", options => options
            .MigrationsAssembly(typeof(DesignTimeFactory).Assembly.GetName().Name)
            .MigrationsHistoryTable(PluginDataIds.HistoryTable(RadarDbContext.RadarDataId)));

        return new RadarDbContext(builder.UsePluginIdentity(RadarDbContext.RadarDataId).Options);
    }
}
