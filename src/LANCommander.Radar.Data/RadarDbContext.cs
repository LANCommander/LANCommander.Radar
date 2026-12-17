using System.Text.Json;
using LANCommander.Radar.Data.Entities;
using LANCommander.Server.Plugins.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace LANCommander.Radar.Data;

/// <summary>
/// Radar's database: settings and the lists edited in the interface (upstreams, games, game lists,
/// peers), and everything a node keeps (its key, upstream snapshots, downloaded game lists,
/// GameSpy accounts and stats, Arcade data).
/// </summary>
/// <remarks>
/// <para>
/// It is a LANCommander <see cref="PluginDbContext"/> in both hosts, so every table is named
/// <c>Plugin_Radar_*</c> and its migrations history is <c>__EFMigrationsHistory_Plugin_Radar</c>,
/// whether it lives in LANCommander's database or in the standalone app's SQLite file. Its
/// migrations, one assembly per engine, are in the <c>LANCommander.Radar.Data.Migrations.*</c>
/// projects.
/// </para>
/// <para>
/// The model keeps to <see cref="PortabilityRules"/>: no engine-specific column types, keys and
/// indexed strings of at most 191 characters, and a lowercase copy of anything looked up by name,
/// since MySQL compares strings ignoring case and the others don't.
/// </para>
/// </remarks>
public sealed class RadarDbContext(DbContextOptions options) : PluginDbContext(options)
{
    /// <summary>The plugin's <c>DataId</c>: the <c>Radar</c> in <c>Plugin_Radar_*</c>. Never changes.</summary>
    public const string RadarDataId = "Radar";

    private const int NameLength = 100;
    private const int KeyLength = PortabilityRules.MaxIndexedStringLength;
    private const int UrlLength = 2000;

    public DbSet<Setting> Settings => Set<Setting>();
    public DbSet<StateEntry> State => Set<StateEntry>();
    public DbSet<Upstream> Upstreams => Set<Upstream>();
    public DbSet<Game> Games => Set<Game>();
    public DbSet<GameList> GameLists => Set<GameList>();
    public DbSet<GameListContent> GameListContents => Set<GameListContent>();
    public DbSet<FederationPeer> FederationPeers => Set<FederationPeer>();
    public DbSet<UpstreamSnapshot> UpstreamSnapshots => Set<UpstreamSnapshot>();
    public DbSet<GpUser> GpUsers => Set<GpUser>();
    public DbSet<GpProfile> GpProfiles => Set<GpProfile>();
    public DbSet<GpBuddy> GpBuddies => Set<GpBuddy>();
    public DbSet<GpBlock> GpBlocks => Set<GpBlock>();
    public DbSet<GpBuddyRequest> GpBuddyRequests => Set<GpBuddyRequest>();
    public DbSet<GameStat> GameStats => Set<GameStat>();
    public DbSet<ArcadeServiceState> ArcadeServiceStates => Set<ArcadeServiceState>();
    public DbSet<ArcadeServiceFile> ArcadeServiceFiles => Set<ArcadeServiceFile>();
    public DbSet<ArcadeImage> ArcadeImages => Set<ArcadeImage>();
    public DbSet<ArcadeUserRoom> ArcadeUserRooms => Set<ArcadeUserRoom>();
    public DbSet<DiscordStatusMessage> DiscordStatusMessages => Set<DiscordStatusMessage>();

    protected override void ConfigureModel(ModelBuilder model)
    {
        model.Entity<Setting>(e =>
        {
            e.ToTable("Settings");
            e.HasKey(s => s.Key);
            e.Property(s => s.Key).HasMaxLength(KeyLength);
        });

        model.Entity<StateEntry>(e =>
        {
            e.ToTable("State");
            e.HasKey(s => s.Key);
            e.Property(s => s.Key).HasMaxLength(KeyLength);
        });

        model.Entity<Upstream>(e =>
        {
            e.ToTable("Upstreams");
            e.Property(u => u.Name).HasMaxLength(NameLength);
            e.Property(u => u.Protocol).HasMaxLength(NameLength);
            e.Property(u => u.Host).HasMaxLength(255);
            e.Property(u => u.Attribution).HasMaxLength(500);
            e.Property(u => u.LoginGame).HasMaxLength(NameLength);
            JsonList(e.Property(u => u.Games));
        });

        model.Entity<Game>(e =>
        {
            e.ToTable("Games");
            e.Property(g => g.Protocol).HasMaxLength(NameLength);
            e.Property(g => g.Name).HasMaxLength(NameLength);
            e.Property(g => g.DisplayName).HasMaxLength(255);
            e.Property(g => g.SecretKey).HasMaxLength(NameLength);
            JsonList(e.Property(g => g.AlternateSecretKeys));
        });

        model.Entity<GameList>(e =>
        {
            e.ToTable("GameLists");
            e.Property(g => g.Url).HasMaxLength(UrlLength);
            e.Property(g => g.Name).HasMaxLength(KeyLength);
        });

        model.Entity<GameListContent>(e =>
        {
            e.ToTable("GameListContents");
            e.HasKey(g => g.Key);
            e.Property(g => g.Key).HasMaxLength(KeyLength);
            e.Property(g => g.Name).HasMaxLength(KeyLength);
            e.Property(g => g.Url).HasMaxLength(UrlLength);
        });

        model.Entity<FederationPeer>(e =>
        {
            e.ToTable("FederationPeers");
            e.Property(p => p.Url).HasMaxLength(UrlLength);
            e.Property(p => p.NodeId).HasMaxLength(NameLength);
        });

        model.Entity<UpstreamSnapshot>(e =>
        {
            e.ToTable("UpstreamSnapshots");
            e.HasKey(s => s.Key);
            e.Property(s => s.Key).HasMaxLength(KeyLength);
        });

        model.Entity<GpUser>(e =>
        {
            e.ToTable("GpUsers");
            e.Property(u => u.Id).ValueGeneratedNever();
            e.Property(u => u.Email).HasMaxLength(KeyLength);
            e.Property(u => u.EmailKey).HasMaxLength(KeyLength);
            e.Property(u => u.PasswordMd5).HasMaxLength(32);
            e.HasIndex(u => u.EmailKey).IsUnique();
            e.HasMany(u => u.Profiles).WithOne(p => p.User).HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<GpProfile>(e =>
        {
            e.ToTable("GpProfiles");
            e.Property(p => p.Id).ValueGeneratedNever();
            e.Property(p => p.Nick).HasMaxLength(NameLength);
            e.Property(p => p.UniqueNick).HasMaxLength(NameLength);
            e.Property(p => p.UniqueNickKey).HasMaxLength(NameLength);
            e.HasIndex(p => p.UniqueNickKey);
            JsonDictionary(e.Property(p => p.Info));
            e.HasMany(p => p.Buddies).WithOne().HasForeignKey(b => b.ProfileId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(p => p.Blocked).WithOne().HasForeignKey(b => b.ProfileId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(p => p.Requests).WithOne().HasForeignKey(r => r.ProfileId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<GpBuddy>(e =>
        {
            e.ToTable("GpBuddies");
            e.HasKey(b => new { b.ProfileId, b.BuddyId });
        });

        model.Entity<GpBlock>(e =>
        {
            e.ToTable("GpBlocks");
            e.HasKey(b => new { b.ProfileId, b.BlockedId });
        });

        model.Entity<GpBuddyRequest>(e =>
        {
            e.ToTable("GpBuddyRequests");
            e.HasKey(r => new { r.ProfileId, r.FromProfileId });
            e.Property(r => r.Reason).HasMaxLength(500);
        });

        model.Entity<GameStat>(e =>
        {
            e.ToTable("GameStats");
            e.HasKey(s => new { s.Game, s.ProfileId, s.Type, s.Index });
            e.Property(s => s.Game).HasMaxLength(NameLength);
        });

        model.Entity<ArcadeServiceState>(e =>
        {
            e.ToTable("ArcadeServiceStates");
            e.HasKey(s => s.Service);
            e.Property(s => s.Service).HasMaxLength(NameLength);
            e.Property(s => s.Hash).HasMaxLength(NameLength);
        });

        model.Entity<ArcadeServiceFile>(e =>
        {
            e.ToTable("ArcadeServiceFiles");
            e.HasKey(f => new { f.ServiceKey, f.NameKey });
            e.Property(f => f.ServiceKey).HasMaxLength(NameLength);
            e.Property(f => f.NameKey).HasMaxLength(NameLength);
            e.Property(f => f.Service).HasMaxLength(NameLength);
            e.Property(f => f.Name).HasMaxLength(NameLength);
            e.Property(f => f.Md5).HasMaxLength(32);
        });

        model.Entity<ArcadeImage>(e =>
        {
            e.ToTable("ArcadeImages");
            e.HasKey(i => new { i.Kind, i.ProfileId });
        });

        model.Entity<ArcadeUserRoom>(e =>
        {
            e.ToTable("ArcadeUserRooms");
            e.HasKey(r => r.ChannelKey);
            e.Property(r => r.ChannelKey).HasMaxLength(NameLength);
            e.Property(r => r.Channel).HasMaxLength(NameLength);
            e.Property(r => r.Title).HasMaxLength(NameLength);
            e.Property(r => r.Password).HasMaxLength(NameLength);
        });

        model.Entity<DiscordStatusMessage>(e =>
        {
            e.ToTable("DiscordStatusMessages");
            e.Property(m => m.Protocol).HasMaxLength(NameLength);
            e.Property(m => m.Game).HasMaxLength(NameLength);
            // An IPv6 address with brackets and a port is at most 47 characters.
            e.Property(m => m.EndPoint).HasMaxLength(64);
            e.HasIndex(m => m.MessageId).IsUnique();
        });
    }

    /// <summary>A list kept as a JSON array in one column; it's only ever read whole.</summary>
    private static void JsonList(PropertyBuilder<List<string>> property) =>
        property
            .HasConversion(
                new ValueConverter<List<string>, string>(
                    list => JsonSerializer.Serialize(list, (JsonSerializerOptions?)null),
                    json => JsonSerializer.Deserialize<List<string>>(json, (JsonSerializerOptions?)null) ?? new List<string>()),
                new ValueComparer<List<string>>(
                    (a, b) => a!.SequenceEqual(b!),
                    list => list.Aggregate(0, (hash, item) => HashCode.Combine(hash, item.GetHashCode())),
                    list => list.ToList()));

    private static void JsonDictionary(PropertyBuilder<Dictionary<string, string>> property) =>
        property
            .HasConversion(
                new ValueConverter<Dictionary<string, string>, string>(
                    map => JsonSerializer.Serialize(map, (JsonSerializerOptions?)null),
                    json => JsonSerializer.Deserialize<Dictionary<string, string>>(json, (JsonSerializerOptions?)null) ?? new Dictionary<string, string>()),
                new ValueComparer<Dictionary<string, string>>(
                    (a, b) => a!.Count == b!.Count && !a.Except(b).Any(),
                    map => map.Aggregate(0, (hash, pair) => HashCode.Combine(hash, pair.Key.GetHashCode(), pair.Value.GetHashCode())),
                    map => new Dictionary<string, string>(map)));
}
