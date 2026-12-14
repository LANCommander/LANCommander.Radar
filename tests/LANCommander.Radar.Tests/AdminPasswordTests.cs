using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Tests;

public class AdminPasswordTests : IDisposable
{
    private static readonly IPAddress Guesser = IPAddress.Parse("203.0.113.5");
    private static readonly IPAddress Other = IPAddress.Parse("203.0.113.6");

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mp-admin-" + Guid.NewGuid().ToString("N"));
    private readonly ManualTimeProvider _time = new();

    private AdminPassword Create(string password = "", string? file = null) =>
        new(Options.Create(new AdminOptions { Password = password, PasswordFile = file ?? Path.Combine(_dir, "admin-password.txt") }),
            _time, NullLogger<AdminPassword>.Instance);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void ConfiguredPassword_IsChecked_AndNoFileIsWritten()
    {
        var admin = Create("correct horse");

        Assert.Equal(AdminPassword.Result.Ok, admin.Check(Guesser, "correct horse"));
        Assert.Equal(AdminPassword.Result.Wrong, admin.Check(Guesser, "Correct horse"));
        Assert.Equal(AdminPassword.Result.Wrong, admin.Check(Guesser, null));
        Assert.False(Directory.Exists(_dir));
    }

    [Fact]
    public void MissingPassword_IsGenerated_AndKeptAcrossRestarts()
    {
        var file = Path.Combine(_dir, "nested", "admin-password.txt");
        var first = Create(file: file);

        var saved = File.ReadAllText(file).Trim();
        Assert.Equal(24, saved.Length);
        Assert.Equal(AdminPassword.Result.Ok, first.Check(Guesser, saved));

        // A restart reads the same file rather than generating a new password.
        Assert.Equal(AdminPassword.Result.Ok, Create(file: file).Check(Guesser, saved));
        Assert.Equal(saved, File.ReadAllText(file).Trim());
    }

    [Fact]
    public void RepeatedWrongGuesses_LockOutThatAddressForAMinute()
    {
        var admin = Create("secret");

        for (var i = 0; i < 5; i++)
            Assert.Equal(AdminPassword.Result.Wrong, admin.Check(Guesser, "guess" + i));

        // Locked out even with the right password, but only that address.
        Assert.Equal(AdminPassword.Result.LockedOut, admin.Check(Guesser, "secret"));
        Assert.Equal(AdminPassword.Result.Ok, admin.Check(Other, "secret"));

        _time.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        Assert.Equal(AdminPassword.Result.Ok, admin.Check(Guesser, "secret"));

        // Success clears the count.
        for (var i = 0; i < 4; i++)
            admin.Check(Guesser, "guess" + i);
        Assert.Equal(AdminPassword.Result.Ok, admin.Check(Guesser, "secret"));
        Assert.Equal(AdminPassword.Result.Wrong, admin.Check(Guesser, "guess"));
        Assert.Equal(AdminPassword.Result.Ok, admin.Check(Guesser, "secret"));
    }
}
