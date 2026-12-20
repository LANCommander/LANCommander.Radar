using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace LANCommander.Radar.Accounts;

/// <summary>
/// The standalone app's users. They live in the same SQLite file as the <c>Plugin_Radar_*</c>
/// tables, but in a context and migrations of their own (history in <c>__EFMigrationsHistory</c>),
/// so the plugin's model, and LANCommander's database, never get a users table.
/// </summary>
public sealed class UsersDbContext(DbContextOptions<UsersDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<User>(e =>
        {
            e.ToTable("Users");
            e.Property(u => u.UserName).HasMaxLength(100);
            e.Property(u => u.UserNameKey).HasMaxLength(100);
            e.Property(u => u.PasswordHash).HasMaxLength(255);
            e.Property(u => u.SecurityStamp).HasMaxLength(100);
            e.HasIndex(u => u.UserNameKey).IsUnique();
        });
    }

    public static DbContextOptions<UsersDbContext> Options(string connectionString) =>
        new DbContextOptionsBuilder<UsersDbContext>().UseSqlite(connectionString).Options;

    /// <summary>Applies any pending migrations to the database at <paramref name="connectionString"/>.</summary>
    public static async Task<IDbContextFactory<UsersDbContext>> OpenAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        var factory = new UsersDbContextFactory(Options(connectionString));

        await using var db = factory.CreateDbContext();
        await db.Database.MigrateAsync(cancellationToken);

        return factory;
    }
}

public sealed class UsersDbContextFactory(DbContextOptions<UsersDbContext> options) : IDbContextFactory<UsersDbContext>
{
    public UsersDbContext CreateDbContext() => new(options);
}

/// <summary>Builds the context for <c>dotnet ef</c>.</summary>
public sealed class UsersDesignTimeFactory : IDesignTimeDbContextFactory<UsersDbContext>
{
    public UsersDbContext CreateDbContext(string[] args) => new(UsersDbContext.Options("Data Source=:memory:"));
}
