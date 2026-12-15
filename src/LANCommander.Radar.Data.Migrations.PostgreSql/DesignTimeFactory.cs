using LANCommander.Server.Plugins.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

[assembly: PluginMigrations(typeof(LANCommander.Radar.Data.RadarDbContext), DatabaseEngine.PostgreSql)]

namespace LANCommander.Radar.Data.Migrations.PostgreSql;

/// <summary>Builds the context for <c>dotnet ef</c>, named and with the history table LANCommander uses.</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<RadarDbContext>
{
    public RadarDbContext CreateDbContext(string[] args)
    {
        var builder = new DbContextOptionsBuilder();

        builder.UseNpgsql("Host=design-time", options => options
            .MigrationsAssembly(typeof(DesignTimeFactory).Assembly.GetName().Name)
            .MigrationsHistoryTable(PluginDataIds.HistoryTable(RadarDbContext.RadarDataId)));

        return new RadarDbContext(builder.UsePluginIdentity(RadarDbContext.RadarDataId).Options);
    }
}
