namespace LANCommander.Radar.Accounts;

/// <summary>
/// Someone who can sign in to the standalone app. Only the standalone app has users: inside
/// LANCommander the plugin uses LANCommander's own.
/// </summary>
public sealed class User
{
    public int Id { get; set; }

    public string UserName { get; set; } = "";

    /// <summary>The user name, lowercase, for lookups.</summary>
    public string UserNameKey { get; set; } = "";

    /// <summary>A salted PBKDF2 hash of the password, with its parameters. A secret.</summary>
    public string PasswordHash { get; set; } = "";

    /// <summary>Changes with the password or <see cref="IsAdmin"/>, so cookies issued before stop working.</summary>
    public string SecurityStamp { get; set; } = "";

    /// <summary>Whether the user may use the admin interface (and so manage users).</summary>
    public bool IsAdmin { get; set; }

    public DateTimeOffset Created { get; set; }

    public DateTimeOffset? LastSignIn { get; set; }
}
