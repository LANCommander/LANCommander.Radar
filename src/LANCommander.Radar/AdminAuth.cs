using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using LANCommander.Radar.Accounts;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar;

public sealed class AdminOptions
{
    public const string SectionName = "Radar:Admin";

    /// <summary>
    /// Name of the admin created on first start, when the database has no users yet.
    /// </summary>
    public string UserName { get; set; } = "admin";

    /// <summary>
    /// Password for the admin created on first start. Leave it empty and the node uses the password
    /// in <see cref="PasswordFile"/>, or generates one there. Once a user exists, neither is read.
    /// </summary>
    public string Password { get; set; } = "";

    public string PasswordFile { get; set; } = "data/admin-password.txt";
}

/// <summary>A user, without the secrets.</summary>
public sealed record UserInfo(int Id, string UserName, bool IsAdmin, DateTimeOffset Created, DateTimeOffset? LastSignIn);

/// <summary>
/// The standalone app's users, kept in the <c>Users</c> table (<see cref="UsersDbContext"/>). Only
/// admins can sign in to the web interface. Passwords are stored as salted PBKDF2 hashes. Sign-ins
/// take the same time whether or not the user exists, and an address that keeps guessing wrong
/// gets locked out for a minute.
/// </summary>
public sealed class UserStore
{
    public const int MinPasswordLength = 8;
    public const int MaxUserNameLength = 100;

    private const int MaxFailures = 5;
    private const int MaxTrackedAddresses = 10_000;
    private static readonly TimeSpan Lockout = TimeSpan.FromMinutes(1);
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";

    private readonly IDbContextFactory<UsersDbContext> _contexts;
    private readonly AdminOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<UserStore> _logger;
    private readonly Lock _lock = new();
    private readonly ConcurrentDictionary<IPAddress, (int Failures, DateTimeOffset Until)> _failures = new();

    // Each user's security stamp, so checking a cookie doesn't read the database. This process is
    // the only one changing users, and every change goes through here.
    private ConcurrentDictionary<int, string>? _stamps;

    public enum Result { Ok, Wrong, LockedOut, NotAdmin }

    public UserStore(IDbContextFactory<UsersDbContext> contexts, IOptions<AdminOptions> options, TimeProvider time, ILogger<UserStore> logger)
    {
        _contexts = contexts;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    public IReadOnlyList<UserInfo> List()
    {
        using var db = _contexts.CreateDbContext();

        return db.Users.AsNoTracking().AsEnumerable()
            .OrderBy(u => u.UserName, StringComparer.OrdinalIgnoreCase)
            .Select(ToInfo)
            .ToList();
    }

    /// <summary>
    /// Creates the first admin when there are no users: with <see cref="AdminOptions.Password"/>,
    /// else the password in <see cref="AdminOptions.PasswordFile"/> (where an older node kept its
    /// only password), else a generated one saved to that file.
    /// </summary>
    public void EnsureUser()
    {
        lock (_lock)
        {
            using (var db = _contexts.CreateDbContext())
                if (db.Users.Any())
                    return;

            var userName = string.IsNullOrWhiteSpace(_options.UserName) ? "admin" : _options.UserName.Trim();
            var file = Path.GetFullPath(_options.PasswordFile);

            if (!string.IsNullOrEmpty(_options.Password))
            {
                Add(userName, _options.Password, isAdmin: true);
                _logger.LogInformation("Created admin {User} with the password from Radar:Admin:Password", userName);
            }
            else if (File.Exists(file) && File.ReadAllText(file).Trim() is { Length: > 0 } saved)
            {
                Add(userName, saved, isAdmin: true);
                _logger.LogWarning("Created admin {User} with the password in {Path}. The file is no longer read; change the password under Users, then delete it", userName, file);
            }
            else
            {
                var generated = RandomNumberGenerator.GetString(Alphabet, 24);
                Write(file, generated);
                Add(userName, generated, isAdmin: true);
                _logger.LogWarning("Created admin {User} with a generated password, saved to {Path}. Change the password under Users, then delete the file", userName, file);
            }
        }
    }

    public UserInfo Create(string userName, string password, bool isAdmin)
    {
        userName = CheckUserName(userName);
        CheckPassword(password);

        lock (_lock)
            return Add(userName, password, isAdmin);
    }

    /// <summary>Sets a user's password. Their other sign-ins end.</summary>
    public void SetPassword(int id, string password)
    {
        CheckPassword(password);
        Change(id, user => user.PasswordHash = PasswordHash.Create(password));
    }

    /// <summary>
    /// Makes a user an admin or not. Their sign-ins end, so the change applies at once. Nobody
    /// changes their own, and the last admin stays one.
    /// </summary>
    public void SetAdmin(int id, bool isAdmin, int byUserId)
    {
        if (id == byUserId)
            throw new InvalidOperationException(SiteStrings.Users_Error_ChangeOwnAdmin);

        Change(id, user =>
        {
            if (user.IsAdmin && !isAdmin && IsLastAdmin(user))
                throw new InvalidOperationException(SiteStrings.Users_Error_LastAdmin);

            user.IsAdmin = isAdmin;
        });
    }

    /// <summary>Deletes a user, ending their sign-ins. Nobody deletes themselves, or the last admin.</summary>
    public void Delete(int id, int byUserId)
    {
        if (id == byUserId)
            throw new InvalidOperationException(SiteStrings.Users_Error_DeleteSelf);

        lock (_lock)
        {
            using var db = _contexts.CreateDbContext();

            if (db.Users.Find(id) is not { } user)
                return;

            if (user.IsAdmin && IsLastAdmin(user))
                throw new InvalidOperationException(SiteStrings.Users_Error_LastAdmin);

            db.Users.Remove(user);
            db.SaveChanges();
            Stamps().TryRemove(id, out _);
        }
    }

    /// <summary>
    /// Checks a sign-in to the admin interface. On success, <paramref name="user"/> is who signed in
    /// and <paramref name="stamp"/> goes in their cookie. A right password for a user who isn't an
    /// admin gives <see cref="Result.NotAdmin"/>.
    /// </summary>
    public Result SignIn(IPAddress? address, string? userName, string? password, out UserInfo? user, out string? stamp)
    {
        user = null;
        stamp = null;
        address ??= IPAddress.None;
        var now = _time.GetUtcNow();

        if (_failures.TryGetValue(address, out var record) && record.Failures >= MaxFailures && record.Until > now)
            return Result.LockedOut;

        var key = (userName ?? "").Trim().ToLowerInvariant();

        using (var db = _contexts.CreateDbContext())
        {
            var row = key.Length == 0 ? null : db.Users.FirstOrDefault(u => u.UserNameKey == key);

            // An unknown user still costs a hash, so timing doesn't tell which names exist.
            if (PasswordHash.Verify(row?.PasswordHash, password ?? "") && row is not null)
            {
                _failures.TryRemove(address, out _);

                if (!row.IsAdmin)
                    return Result.NotAdmin;

                row.LastSignIn = now;
                db.SaveChanges();

                user = ToInfo(row);
                stamp = row.SecurityStamp;
                return Result.Ok;
            }
        }

        if (_failures.Count >= MaxTrackedAddresses)
            foreach (var (k, value) in _failures)
                if (value.Until <= now)
                    _failures.TryRemove(k, out _);

        _failures.AddOrUpdate(address, _ => (1, now + Lockout), (_, old) => (old.Until > now ? old.Failures + 1 : 1, now + Lockout));
        return Result.Wrong;
    }

    /// <summary>
    /// Whether a cookie for this user and stamp is still good: the user exists, and neither their
    /// password nor whether they're an admin has changed since.
    /// </summary>
    public bool IsCurrent(int id, string? stamp) =>
        stamp is not null && Stamps().TryGetValue(id, out var current) && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(current), Encoding.UTF8.GetBytes(stamp));

    private bool IsLastAdmin(User user)
    {
        using var db = _contexts.CreateDbContext();
        return !db.Users.Any(u => u.IsAdmin && u.Id != user.Id);
    }

    /// <summary>Changes a user and gives them a new security stamp, ending their sign-ins.</summary>
    private void Change(int id, Action<User> change)
    {
        lock (_lock)
        {
            using var db = _contexts.CreateDbContext();

            var user = db.Users.Find(id) ?? throw new InvalidOperationException(SiteStrings.Users_Error_NotFound);
            change(user);
            user.SecurityStamp = NewStamp();
            db.SaveChanges();

            Stamps()[id] = user.SecurityStamp;
        }
    }

    private UserInfo Add(string userName, string password, bool isAdmin)
    {
        using var db = _contexts.CreateDbContext();

        var key = userName.ToLowerInvariant();

        if (db.Users.Any(u => u.UserNameKey == key))
            throw new InvalidOperationException(string.Format(SiteStrings.Users_Error_Exists, userName));

        var row = new User
        {
            UserName = userName,
            UserNameKey = key,
            PasswordHash = PasswordHash.Create(password),
            SecurityStamp = NewStamp(),
            IsAdmin = isAdmin,
            Created = _time.GetUtcNow(),
        };

        db.Users.Add(row);
        db.SaveChanges();

        Stamps()[row.Id] = row.SecurityStamp;
        return ToInfo(row);
    }

    private ConcurrentDictionary<int, string> Stamps()
    {
        if (_stamps is { } stamps)
            return stamps;

        using var db = _contexts.CreateDbContext();

        var loaded = new ConcurrentDictionary<int, string>(db.Users.AsNoTracking().Select(u => new KeyValuePair<int, string>(u.Id, u.SecurityStamp)));
        return Interlocked.CompareExchange(ref _stamps, loaded, null) ?? loaded;
    }

    private static string CheckUserName(string? userName)
    {
        userName = (userName ?? "").Trim();

        if (userName.Length == 0)
            throw new InvalidOperationException(SiteStrings.Users_Error_NoName);

        if (userName.Length > MaxUserNameLength || userName.Any(char.IsControl))
            throw new InvalidOperationException(string.Format(SiteStrings.Users_Error_BadName, MaxUserNameLength));

        return userName;
    }

    private static void CheckPassword(string? password)
    {
        if ((password ?? "").Length < MinPasswordLength)
            throw new InvalidOperationException(string.Format(SiteStrings.Users_Error_ShortPassword, MinPasswordLength));
    }

    private static string NewStamp() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    private static UserInfo ToInfo(User row) => new(row.Id, row.UserName, row.IsAdmin, row.Created, row.LastSignIn);

    private static void Write(string path, string password)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var file = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            file.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        using var writer = new StreamWriter(path, new UTF8Encoding(false), file);
        writer.WriteLine(password);
    }
}

/// <summary>
/// Password hashes: PBKDF2 with SHA-256 and a random salt, written as
/// <c>pbkdf2-sha256$iterations$salt$hash</c> (Base64), so the cost can rise without breaking
/// stored hashes.
/// </summary>
internal static class PasswordHash
{
    private const string Scheme = "pbkdf2-sha256";
    private const int Iterations = 600_000;
    private const int SaltSize = 16;
    private const int HashSize = 32;

    // Checked against when the user doesn't exist, so that takes as long as a wrong password.
    private static readonly Lazy<string> Dummy = new(() => Create(RandomNumberGenerator.GetHexString(16)));

    public static string Create(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, HashSize);
        return $"{Scheme}${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    /// <summary>Whether <paramref name="password"/> matches <paramref name="stored"/>. A null hash never matches, but costs the same.</summary>
    public static bool Verify(string? stored, string password)
    {
        var known = stored is not null;
        var parts = (stored ?? Dummy.Value).Split('$');

        if (parts is not [Scheme, var iterationText, var saltText, var hashText] || !int.TryParse(iterationText, out var iterations) || iterations < 1)
            return false;

        try
        {
            var salt = Convert.FromBase64String(saltText);
            var expected = Convert.FromBase64String(hashText);
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected) && known;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

/// <summary>
/// Cookie sign-in for the web interface. The JSON API, federation and game endpoints stay public.
/// Only the Razor pages (and their live connection) need a user.
/// </summary>
public static class AdminAuthExtensions
{
    /// <summary>The cookie claim holding the user's security stamp when they signed in.</summary>
    public const string StampClaim = "radar:stamp";

    /// <summary>The role admins have, and the policy the admin pages require.</summary>
    public const string AdminRole = "Admin";

    public static IServiceCollection AddAdminAuth(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<AdminOptions>(configuration.GetSection(AdminOptions.SectionName));
        services.AddSingleton<UserStore>();
        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(o =>
            {
                o.LoginPath = "/Login";
                o.AccessDeniedPath = "/Login";
                o.Cookie.Name = "RadarAdmin";
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Lax;
                o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                o.ExpireTimeSpan = TimeSpan.FromDays(7);
                o.SlidingExpiration = true;
                // A cookie stops working once its user is deleted, or their password or admin flag
                // changes. Cookies from before users existed carry no user id, so they need a new
                // sign-in too.
                o.Events.OnValidatePrincipal = async context =>
                {
                    var users = context.HttpContext.RequestServices.GetRequiredService<UserStore>();

                    if (context.Principal is { } principal && UserId(principal) is { } id && users.IsCurrent(id, principal.FindFirstValue(StampClaim)))
                        return;

                    context.RejectPrincipal();
                    await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                };
            });
        services.AddAuthorization(o => o.AddPolicy(AdminRole, p => p.RequireRole(AdminRole)));
        services.AddCascadingAuthenticationState();
        return services;
    }

    /// <summary>The signed-in user's id, if any.</summary>
    public static int? UserId(ClaimsPrincipal principal) =>
        int.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    public static void MapAdminLogin(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/Login", (HttpContext context, IAntiforgery antiforgery, string? returnUrl) =>
            LoginPage(context, antiforgery, returnUrl, null, null, StatusCodes.Status200OK));

        endpoints.MapPost("/Login", async Task<IResult> (HttpContext context, IAntiforgery antiforgery, UserStore users,
            [FromForm] string? userName, [FromForm] string? password, [FromForm] string? returnUrl) =>
        {
            switch (users.SignIn(context.Connection.RemoteIpAddress, userName, password, out var user, out var stamp))
            {
                case UserStore.Result.LockedOut:
                    return LoginPage(context, antiforgery, returnUrl, userName, SiteStrings.Login_TooManyAttempts, StatusCodes.Status429TooManyRequests);
                case UserStore.Result.Wrong:
                    return LoginPage(context, antiforgery, returnUrl, userName, SiteStrings.Login_WrongPassword, StatusCodes.Status401Unauthorized);
                case UserStore.Result.NotAdmin:
                    return LoginPage(context, antiforgery, returnUrl, userName, SiteStrings.Login_NotAdmin, StatusCodes.Status403Forbidden);
            }

            // Only admins get this far (SignIn), so every cookie has the role. Changing that
            // changes the user's stamp, so a cookie can't outlive the role it carries.
            var identity = new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.NameIdentifier, user!.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    new Claim(ClaimTypes.Name, user.UserName),
                    new Claim(ClaimTypes.Role, AdminRole),
                    new Claim(StampClaim, stamp!),
                ],
                CookieAuthenticationDefaults.AuthenticationScheme);
            await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
            return Results.LocalRedirect(IsLocal(returnUrl) ? returnUrl! : "/Admin");
        });

        endpoints.MapGet("/Logout", async (HttpContext context) =>
        {
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.LocalRedirect("/Login");
        });
    }

    private static bool IsLocal(string? url) =>
        !string.IsNullOrEmpty(url) && url[0] == '/' && (url.Length == 1 || (url[1] != '/' && url[1] != '\\'));

    private static IResult LoginPage(HttpContext context, IAntiforgery antiforgery, string? returnUrl, string? userName, string? error, int status)
    {
        var tokens = antiforgery.GetAndStoreTokens(context);
        static string encode(string? text) => WebUtility.HtmlEncode(text) ?? "";
        var focusPassword = !string.IsNullOrEmpty(userName);
        var html = $$"""
            <!DOCTYPE html>
            <html lang="{{encode(System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName)}}">
            <head>
            <meta charset="utf-8" />
            <meta name="viewport" content="width=device-width, initial-scale=1.0" />
            <title>{{encode(SiteStrings.Login_PageTitle)}}</title>
            <style>
              body { margin: 0; min-height: 100vh; display: grid; place-items: center; background: #141414; color: #e6e6e6; font: 15px system-ui, sans-serif; }
              form { width: 300px; padding: 28px; background: #1f1f1f; border: 1px solid #303030; border-radius: 8px; }
              h1 { margin: 0 0 18px; font-size: 18px; font-weight: 600; }
              input[type=text], input[type=password] { box-sizing: border-box; width: 100%; padding: 8px 10px; margin: 6px 0 14px; background: #141414; color: inherit; border: 1px solid #424242; border-radius: 6px; }
              button { width: 100%; padding: 8px; background: #1668dc; color: #fff; border: 0; border-radius: 6px; cursor: pointer; }
              .error { color: #ff7875; margin: 0 0 12px; }
            </style>
            </head>
            <body>
            <form method="post" action="/Login">
              <h1>LANCommander Radar</h1>
              {{(error is null ? "" : $"<p class=\"error\">{encode(error)}</p>")}}
              <label for="userName">{{encode(SiteStrings.Login_UserName)}}</label>
              <input id="userName" name="userName" type="text" value="{{encode(userName)}}" autocomplete="username" autocapitalize="none" spellcheck="false" required{{(focusPassword ? "" : " autofocus")}} />
              <label for="password">{{encode(SiteStrings.Login_Password)}}</label>
              <input id="password" name="password" type="password" autocomplete="current-password" required{{(focusPassword ? " autofocus" : "")}} />
              <input type="hidden" name="returnUrl" value="{{encode(returnUrl ?? "/Admin")}}" />
              <input type="hidden" name="{{encode(tokens.FormFieldName)}}" value="{{encode(tokens.RequestToken ?? "")}}" />
              <button type="submit">{{encode(SiteStrings.Login_SignIn)}}</button>
            </form>
            {{ResxLiveSupport.OverlayScriptTag}}
            </body>
            </html>
            """;
        return Results.Content(html, "text/html; charset=utf-8", Encoding.UTF8, status);
    }
}
