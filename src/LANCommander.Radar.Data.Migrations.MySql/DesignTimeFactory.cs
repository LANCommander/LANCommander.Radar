using LANCommander.Server.Plugins.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

[assembly: PluginMigrations(typeof(LANCommander.Radar.Data.RadarDbContext), DatabaseEngine.MySql)]

namespace LANCommander.Radar.Data.Migrations.MySql;

/// <summary>Builds the context for <c>dotnet ef</c>, named and with the history table LANCommander uses.</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<RadarDbContext>
{
    public RadarDbContext CreateDbContext(string[] args)
    {
        var builder = new DbContextOptionsBuilder();

        // A fixed server version, as LANCommander's offline checks use, so nothing connects
        builder.UseMySql("Server=design-time", new MySqlServerVersion(new Version(8, 0, 36)), options => options
            .MigrationsAssembly(typeof(DesignTimeFactory).Assembly.GetName().Name)
            .MigrationsHistoryTable(PluginDataIds.HistoryTable(RadarDbContext.RadarDataId)));

        return new RadarDbContext(builder.UsePluginIdentity(RadarDbContext.RadarDataId).Options);
    }
}
