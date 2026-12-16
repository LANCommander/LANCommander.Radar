using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar;

public sealed class AdminOptions
{
    public const string SectionName = "Radar:Admin";

    /// <summary>
    /// Password for the web interface. Leave it empty and the node generates one and keeps it in
    /// <see cref="PasswordFile"/>.
    /// </summary>
    public string Password { get; set; } = "";

    public string PasswordFile { get; set; } = "data/admin-password.txt";
}

/// <summary>
/// Holds the web interface password. Checks are constant-time, and an address that keeps
/// guessing wrong gets locked out for a minute.
/// </summary>
public sealed class AdminPassword
{
    private const int MaxFailures = 5;
    private const int MaxTrackedAddresses = 10_000;
    private static readonly TimeSpan Lockout = TimeSpan.FromMinutes(1);
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";

    private readonly byte[] _hash;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<IPAddress, (int Failures, DateTimeOffset Until)> _failures = new();

    public enum Result { Ok, Wrong, LockedOut }

    public AdminPassword(IOptions<AdminOptions> options, TimeProvider time, ILogger<AdminPassword> logger)
    {
        _time = time;
        var password = options.Value.Password;
        if (string.IsNullOrEmpty(password))
            password = LoadOrCreate(options.Value.PasswordFile, logger);
        _hash = Hash(password);
    }

    public Result Check(IPAddress? address, string? password)
    {
        address ??= IPAddress.None;
        var now = _time.GetUtcNow();

        if (_failures.TryGetValue(address, out var record) && record.Failures >= MaxFailures && record.Until > now)
            return Result.LockedOut;

        if (CryptographicOperations.FixedTimeEquals(_hash, Hash(password ?? "")))
        {
            _failures.TryRemove(address, out _);
            return Result.Ok;
        }

        if (_failures.Count >= MaxTrackedAddresses)
            foreach (var (key, value) in _failures)
                if (value.Until <= now)
                    _failures.TryRemove(key, out _);

        _failures.AddOrUpdate(address, _ => (1, now + Lockout), (_, old) => (old.Until > now ? old.Failures + 1 : 1, now + Lockout));
        return Result.Wrong;
    }

    private static byte[] Hash(string password) => SHA256.HashData(Encoding.UTF8.GetBytes(password));

    private static string LoadOrCreate(string path, ILogger logger)
    {
        var full = Path.GetFullPath(path);

        if (File.Exists(full) && File.ReadAllText(full).Trim() is { Length: > 0 } saved)
        {
            logger.LogInformation("Web interface password is in {Path}", full);
            return saved;
        }

        var generated = RandomNumberGenerator.GetString(Alphabet, 24);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);

        var file = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            file.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        using (var writer = new StreamWriter(full, new UTF8Encoding(false), file))
            writer.WriteLine(generated);

        logger.LogWarning("No web interface password is set (Radar:Admin:Password); generated one and saved it to {Path}", full);
        return generated;
    }
}

/// <summary>
/// Cookie sign-in for the web interface. The JSON API, federation and game endpoints stay public.
/// Only the Razor pages (and their live connection) need the password.
/// </summary>
public static class AdminAuthExtensions
{
    public static IServiceCollection AddAdminAuth(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<AdminOptions>(configuration.GetSection(AdminOptions.SectionName));
        services.AddSingleton<AdminPassword>();
        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(o =>
            {
                o.LoginPath = "/login";
                o.Cookie.Name = "RadarAdmin";
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Lax;
                o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                o.ExpireTimeSpan = TimeSpan.FromDays(7);
                o.SlidingExpiration = true;
            });
        services.AddAuthorization();
        return services;
    }

    public static void MapAdminLogin(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/login", (HttpContext context, IAntiforgery antiforgery, string? returnUrl) =>
            LoginPage(context, antiforgery, returnUrl, null, StatusCodes.Status200OK));

        endpoints.MapPost("/login", async Task<IResult> (HttpContext context, IAntiforgery antiforgery, AdminPassword admin,
            [FromForm] string? password, [FromForm] string? returnUrl) =>
        {
            switch (admin.Check(context.Connection.RemoteIpAddress, password))
            {
                case AdminPassword.Result.LockedOut:
                    return LoginPage(context, antiforgery, returnUrl, SiteStrings.Login_TooManyAttempts, StatusCodes.Status429TooManyRequests);
                case AdminPassword.Result.Wrong:
                    return LoginPage(context, antiforgery, returnUrl, SiteStrings.Login_WrongPassword, StatusCodes.Status401Unauthorized);
            }

            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "admin")], CookieAuthenticationDefaults.AuthenticationScheme);
            await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
            return Results.LocalRedirect(IsLocal(returnUrl) ? returnUrl! : "/admin");
        });

        endpoints.MapGet("/logout", async (HttpContext context) =>
        {
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.LocalRedirect("/login");
        });
    }

    private static bool IsLocal(string? url) =>
        !string.IsNullOrEmpty(url) && url[0] == '/' && (url.Length == 1 || (url[1] != '/' && url[1] != '\\'));

    private static IResult LoginPage(HttpContext context, IAntiforgery antiforgery, string? returnUrl, string? error, int status)
    {
        var tokens = antiforgery.GetAndStoreTokens(context);
        static string encode(string? text) => WebUtility.HtmlEncode(text) ?? "";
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
              input[type=password] { box-sizing: border-box; width: 100%; padding: 8px 10px; margin: 6px 0 14px; background: #141414; color: inherit; border: 1px solid #424242; border-radius: 6px; }
              button { width: 100%; padding: 8px; background: #1668dc; color: #fff; border: 0; border-radius: 6px; cursor: pointer; }
              .error { color: #ff7875; margin: 0 0 12px; }
            </style>
            </head>
            <body>
            <form method="post" action="/login">
              <h1>LANCommander Radar</h1>
              {{(error is null ? "" : $"<p class=\"error\">{encode(error)}</p>")}}
              <label for="password">{{encode(SiteStrings.Login_Password)}}</label>
              <input id="password" name="password" type="password" autocomplete="current-password" autofocus required />
              <input type="hidden" name="returnUrl" value="{{encode(returnUrl ?? "/admin")}}" />
              <input type="hidden" name="{{encode(tokens.FormFieldName)}}" value="{{encode(tokens.RequestToken ?? "")}}" />
              <button type="submit">{{encode(SiteStrings.Login_SignIn)}}</button>
            </form>
            </body>
            </html>
            """;
        return Results.Content(html, "text/html; charset=utf-8", Encoding.UTF8, status);
    }
}
