using System.Net;
using LANCommander.Radar.Accounts;
using LANCommander.Radar.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Tests;

public class UserStoreTests : IDisposable
{
    private static readonly IPAddress Guesser = IPAddress.Parse("203.0.113.5");
    private static readonly IPAddress Other = IPAddress.Parse("203.0.113.6");

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mp-users-" + Guid.NewGuid().ToString("N"));
    private readonly IDbContextFactory<UsersDbContext> _contexts;
    private readonly ManualTimeProvider _time = new();

    public UserStoreTests()
    {
        Directory.CreateDirectory(_dir);
        _contexts = UsersDbContext.OpenAsync($"Data Source={Path.Combine(_dir, "radar.db")};Pooling=False").GetAwaiter().GetResult();
    }

    private string PasswordFile => Path.Combine(_dir, "nested", "admin-password.txt");

    private UserStore Create(string password = "") =>
        new(_contexts, Options.Create(new AdminOptions { Password = password, PasswordFile = PasswordFile }),
            _time, NullLogger<UserStore>.Instance);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Only a temp folder.
        }
    }

    private static UserStore.Result SignIn(UserStore users, IPAddress address, string? userName, string? password) =>
        users.SignIn(address, userName, password, out _, out _);

    [Fact]
    public void Model_MatchesItsMigrations()
    {
        using var db = _contexts.CreateDbContext();

        Assert.False(db.Database.HasPendingModelChanges());
        Assert.Equal("Users", db.Model.FindEntityType(typeof(User))!.GetTableName());
    }

    [Fact]
    public void PluginModel_HasNoUsersTable()
    {
        using var db = new RadarDbContext(LANCommander.Radar.Data.Migrations.Sqlite.RadarSqlite.Options("Data Source=:memory:"));

        // Users live in UsersDbContext only, so LANCommander's database never gets the table.
        Assert.DoesNotContain(db.Model.GetEntityTypes(), e => e.ClrType == typeof(User) || e.GetTableName() is "Users" or "Plugin_Radar_Users");
    }

    [Fact]
    public void ConfiguredPassword_CreatesTheFirstAdmin_AndNoFileIsWritten()
    {
        var users = Create("correct horse");
        users.EnsureUser();

        var admin = Assert.Single(users.List());
        Assert.Equal("admin", admin.UserName);
        Assert.True(admin.IsAdmin);
        Assert.Null(admin.LastSignIn);

        // User names ignore case and surrounding spaces; passwords don't.
        Assert.Equal(UserStore.Result.Ok, users.SignIn(Guesser, " Admin ", "correct horse", out var user, out var stamp));
        Assert.Equal(admin.Id, user!.Id);
        Assert.True(users.IsCurrent(admin.Id, stamp));
        Assert.Equal(_time.GetUtcNow(), Assert.Single(users.List()).LastSignIn);

        Assert.Equal(UserStore.Result.Wrong, SignIn(users, Guesser, "admin", "Correct horse"));
        Assert.Equal(UserStore.Result.Wrong, SignIn(users, Guesser, "admin", null));
        Assert.Equal(UserStore.Result.Wrong, SignIn(users, Guesser, "nobody", "correct horse"));
        Assert.Equal(UserStore.Result.Wrong, SignIn(users, Guesser, null, "correct horse"));
        Assert.False(Directory.Exists(Path.GetDirectoryName(PasswordFile)));
    }

    [Fact]
    public void ConfiguredPassword_IsIgnored_OnceAUserExists()
    {
        Create("first password").EnsureUser();

        var restarted = Create("changed in config");
        restarted.EnsureUser();

        Assert.Single(restarted.List());
        Assert.Equal(UserStore.Result.Ok, SignIn(restarted, Guesser, "admin", "first password"));
        Assert.Equal(UserStore.Result.Wrong, SignIn(restarted, Guesser, "admin", "changed in config"));
    }

    [Fact]
    public void OldPasswordFile_BecomesTheFirstAdminsPassword()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PasswordFile)!);
        File.WriteAllText(PasswordFile, "from an older node\n");

        var users = Create();
        users.EnsureUser();

        Assert.Equal(UserStore.Result.Ok, SignIn(users, Guesser, "admin", "from an older node"));
        // Left in place for the operator to delete.
        Assert.True(File.Exists(PasswordFile));
    }

    [Fact]
    public void MissingPassword_IsGenerated_Once()
    {
        Create().EnsureUser();

        var saved = File.ReadAllText(PasswordFile).Trim();
        Assert.Equal(24, saved.Length);

        // A restart finds the user rather than generating a new password.
        var restarted = Create();
        restarted.EnsureUser();
        Assert.Single(restarted.List());
        Assert.Equal(saved, File.ReadAllText(PasswordFile).Trim());
        Assert.Equal(UserStore.Result.Ok, SignIn(restarted, Guesser, "admin", saved));
    }

    [Fact]
    public void RepeatedWrongGuesses_LockOutThatAddressForAMinute()
    {
        var users = Create("secret password");
        users.EnsureUser();

        for (var i = 0; i < 5; i++)
            Assert.Equal(UserStore.Result.Wrong, SignIn(users, Guesser, i % 2 == 0 ? "admin" : "nobody", "guess" + i));

        // Locked out even with the right password, but only that address.
        Assert.Equal(UserStore.Result.LockedOut, SignIn(users, Guesser, "admin", "secret password"));
        Assert.Equal(UserStore.Result.Ok, SignIn(users, Other, "admin", "secret password"));

        _time.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        Assert.Equal(UserStore.Result.Ok, SignIn(users, Guesser, "admin", "secret password"));
    }

    [Fact]
    public void Users_CanBeAdded_RepasswordedAndDeleted()
    {
        var users = Create("first password");
        users.EnsureUser();
        var admin = Assert.Single(users.List());

        var alice = users.Create("Alice", "alice's password", isAdmin: true);
        Assert.Equal(["admin", "Alice"], users.List().Select(u => u.UserName));

        // Names are unique ignoring case; passwords have a minimum length; names can't be blank.
        Assert.Throws<InvalidOperationException>(() => users.Create("ALICE", "another password", isAdmin: false));
        Assert.Throws<InvalidOperationException>(() => users.Create("bob", "short", isAdmin: false));
        Assert.Throws<InvalidOperationException>(() => users.Create("  ", "long enough password", isAdmin: false));

        Assert.Equal(UserStore.Result.Ok, users.SignIn(Guesser, "alice", "alice's password", out _, out var stamp));

        // A new password ends sign-ins made with the old one.
        users.SetPassword(alice.Id, "alice's new password");
        Assert.False(users.IsCurrent(alice.Id, stamp));
        Assert.Equal(UserStore.Result.Wrong, SignIn(users, Other, "alice", "alice's password"));
        Assert.Equal(UserStore.Result.Ok, users.SignIn(Other, "alice", "alice's new password", out _, out stamp));
        Assert.True(users.IsCurrent(alice.Id, stamp));

        // Nobody deletes themselves; deleting someone else ends their sign-ins.
        Assert.Throws<InvalidOperationException>(() => users.Delete(alice.Id, alice.Id));
        users.Delete(alice.Id, admin.Id);
        Assert.False(users.IsCurrent(alice.Id, stamp));
        Assert.Equal(UserStore.Result.Wrong, SignIn(users, Other, "alice", "alice's new password"));

        // The last admin stays.
        Assert.Throws<InvalidOperationException>(() => users.Delete(admin.Id, -1));
        Assert.Single(users.List());
    }

    [Fact]
    public void OnlyAdmins_SignIn_AndChangingThatEndsTheirSessions()
    {
        var users = Create("first password");
        users.EnsureUser();
        var admin = Assert.Single(users.List());

        var bob = users.Create("bob", "bob's password", isAdmin: false);
        Assert.False(bob.IsAdmin);

        // The right password for a user who isn't an admin: no cookie, and no strike against the address.
        Assert.Equal(UserStore.Result.NotAdmin, users.SignIn(Guesser, "bob", "bob's password", out var user, out var stamp));
        Assert.Null(user);
        Assert.Null(stamp);
        Assert.Equal(UserStore.Result.Wrong, SignIn(users, Guesser, "bob", "wrong password"));

        users.SetAdmin(bob.Id, true, admin.Id);
        Assert.Equal(UserStore.Result.Ok, users.SignIn(Guesser, "bob", "bob's password", out _, out stamp));

        // Losing admin ends their sessions.
        users.SetAdmin(bob.Id, false, admin.Id);
        Assert.False(users.IsCurrent(bob.Id, stamp));
        Assert.False(users.List().Single(u => u.Id == bob.Id).IsAdmin);

        // Nobody changes their own; the last admin stays one; non-admins can be deleted whatever the count.
        Assert.Throws<InvalidOperationException>(() => users.SetAdmin(admin.Id, false, admin.Id));
        Assert.Throws<InvalidOperationException>(() => users.SetAdmin(admin.Id, false, bob.Id));
        Assert.True(users.List().Single(u => u.Id == admin.Id).IsAdmin);
        users.Delete(bob.Id, admin.Id);
        Assert.Single(users.List());
    }

    [Fact]
    public void IsCurrent_ReadsStampsSavedByAnEarlierStart()
    {
        var users = Create("first password");
        users.EnsureUser();
        users.SignIn(Guesser, "admin", "first password", out var admin, out var stamp);

        var restarted = Create();
        Assert.True(restarted.IsCurrent(admin!.Id, stamp));
        Assert.False(restarted.IsCurrent(admin.Id, "not the stamp"));
        Assert.False(restarted.IsCurrent(admin.Id, null));
        Assert.False(restarted.IsCurrent(admin.Id + 1, stamp));
    }

    [Fact]
    public void PasswordHashes_AreSalted_AndCheckTheirParameters()
    {
        var first = PasswordHash.Create("hunter22");
        var second = PasswordHash.Create("hunter22");

        Assert.StartsWith("pbkdf2-sha256$600000$", first);
        Assert.NotEqual(first, second);
        Assert.True(PasswordHash.Verify(first, "hunter22"));
        Assert.False(PasswordHash.Verify(first, "hunter23"));
        Assert.False(PasswordHash.Verify(null, "hunter22"));
        Assert.False(PasswordHash.Verify("plain text", "plain text"));
        Assert.False(PasswordHash.Verify("pbkdf2-sha256$1$!!$!!", "hunter22"));
    }
}
