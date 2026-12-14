using System.Globalization;
using System.Net;
using System.Text;
using LANCommander.Radar.Protocols.GameSpy.Presence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.GameSpy.Arcade;

/// <summary>
/// The HTTP side of GameSpy Arcade, served on the legacy list port (28900) where Arcade sends it:
/// <list type="bullet">
/// <item><c>/software/services/index.aspx</c> and <c>/software/services/&lt;svc&gt;/&lt;n&gt;/&lt;file&gt;</c>: the game catalog (<see cref="ArcadeCatalog"/>)</item>
/// <item><c>/motd/motd.asp</c>, <c>/motd/vercheck.asp</c>, <c>/motd/validate.asp</c>: message of the day, update check, registration check</item>
/// <item><c>/users/features.asmx/GetFeatures</c>: subscription features (10013 = subscriber)</item>
/// <item><c>/software/imglib/...</c>: portrait and icon upload and download (<see cref="ArcadeImages"/>)</item>
/// <item><c>/software/chatclubs/club.aspx</c>: user rooms (<see cref="ArcadeUserRooms"/>)</item>
/// </list>
/// </summary>
public sealed class ArcadeWebService(
    ArcadeCatalog catalog,
    ArcadeImages images,
    ArcadeUserRooms rooms,
    GpAccountStore accounts,
    IOptions<ArcadeOptions> options,
    ILogger<ArcadeWebService> logger)
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly HashSet<string> Secrets = new(StringComparer.OrdinalIgnoreCase) { "ppass", "passmd5", "password", "privpw", "pw" };

    private readonly ArcadeOptions _options = options.Value;

    /// <summary>Serves one request on a connection whose first bytes (<paramref name="initial"/>) were already read.</summary>
    public async Task HandleAsync(Stream stream, byte[] initial, EndPoint? remote, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);

        var request = await ArcadeHttp.ReadAsync(stream, initial, _options.MaxImageBytes * 2 + 16 * 1024, timeout.Token);

        if (request is null)
        {
            await ArcadeHttp.WriteAsync(stream, new ArcadeHttpResponse(400, "text/plain", "Bad request"u8.ToArray()), false, timeout.Token);
            return;
        }

        ArcadeHttpResponse response;

        try
        {
            response = Handle(request);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Arcade request {Path} from {Remote} failed", request.Path, remote);
            response = new ArcadeHttpResponse(500, "text/plain", "Error"u8.ToArray());
        }

        logger.LogInformation("Arcade {Method} {Path}{Query} from {Remote}: {Status}, {Length} bytes",
            request.Method, request.Path, LoggedQuery(request), remote, response.Status, response.Body.Length);

        await ArcadeHttp.WriteAsync(stream, response, request.Method == "HEAD", timeout.Token);
    }

    internal ArcadeHttpResponse Handle(ArcadeHttpRequest request)
    {
        var path = request.Path.Replace('\\', '/');

        if (Is(path, "/software/services/index.aspx"))
            return Services(request);

        if (path.StartsWith("/software/services/", StringComparison.OrdinalIgnoreCase))
            return ServiceFile(path["/software/services/".Length..]);

        if (Is(path, "/motd/motd.asp"))
            return ArcadeHttpResponse.Text(_options.Motd);

        // No newer version: Arcade 2.0.5 was the last.
        if (Is(path, "/motd/vercheck.asp"))
            return ArcadeHttpResponse.Text("\\newver\\0\\");

        if (Is(path, "/motd/validate.asp"))
            return ArcadeHttpResponse.Text($"\\isreg\\1\\cookie\\{request.GetInt("cookie") ?? 0}\\");

        if (Is(path, "/users/features.asmx/GetFeatures"))
            return Features(request);

        if (path.StartsWith("/software/imglib/", StringComparison.OrdinalIgnoreCase))
            return ImageLibrary(request, path["/software/imglib/".Length..]);

        if (Is(path, "/software/chatclubs/club.aspx"))
            return UserRoom(request);

        // Arcade shows these in its embedded browser (news, banners, the login wizard's pages,
        // the EULA at /software/eula/). A plain page looks a lot better there than an error page.
        if (path.EndsWith('/'))
            return ArcadeHttpResponse.Text("<html><body style=\"font-family:Tahoma,sans-serif;font-size:11px\">This GameSpy Arcade service is provided by a LANCommander Radar node.</body></html>", "text/html");

        if (path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".shtml", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".asp", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".aspx", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase))
            return ArcadeHttpResponse.Text("", path.EndsWith("html", StringComparison.OrdinalIgnoreCase) ? "text/html" : "text/plain");

        return ArcadeHttpResponse.NotFound();
    }

    private static bool Is(string path, string expected) => string.Equals(path, expected, StringComparison.OrdinalIgnoreCase);

    private ArcadeHttpResponse Services(ArcadeHttpRequest request)
    {
        var mode = request.Get("mode") ?? "modified";
        var names = (request.Get("services") ?? "").Split(['\\', ','], StringSplitOptions.RemoveEmptyEntries);
        var since = long.TryParse(request.Get("since"), NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? s : 0;

        return mode.ToLowerInvariant() switch
        {
            "modified" => ArcadeHttpResponse.Text(catalog.Modified(since)),
            // A detect request without a service list means everything that changed, same as modified.
            "detect" => ArcadeHttpResponse.Text(catalog.Detect(names.Length > 0 ? names : catalog.Services.Where(x => x.Modified > since).Select(x => x.Name))),
            "full" => ArcadeHttpResponse.Text(catalog.Full(names)),
            "files" => ArcadeHttpResponse.Text(catalog.Files(names)),
            _ => ArcadeHttpResponse.Text(""),
        };
    }

    private ArcadeHttpResponse ServiceFile(string rest)
    {
        // <service>/<fsvid>/<file>
        var parts = rest.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length != 3 || catalog.FilePath(parts[0], parts[2]) is not { } file)
            return ArcadeHttpResponse.NotFound();

        try
        {
            return new ArcadeHttpResponse(200, "application/octet-stream", File.ReadAllBytes(file));
        }
        catch (IOException)
        {
            return ArcadeHttpResponse.NotFound();
        }
    }

    /// <summary>
    /// Arcade drops everything before the first <c>&lt;UserSubscriptionFeature&gt;</c>, strips the
    /// tags and reads the feature ids between them, so nothing else may be inside.
    /// </summary>
    private ArcadeHttpResponse Features(ArcadeHttpRequest request)
    {
        var xml = new StringBuilder();
        xml.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n");
        xml.Append("<ArrayOfUserSubscriptionFeature xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns=\"http://gamespyid.com/\">");

        if (_options.EveryoneSubscribes && request.GetInt("userid") is > 0)
            xml.Append("<UserSubscriptionFeature><FeatureID>").Append(ArcadeOptions.SubscriptionFeature).Append("</FeatureID></UserSubscriptionFeature>");

        xml.Append("</ArrayOfUserSubscriptionFeature>");
        return ArcadeHttpResponse.Text(xml.ToString(), "text/xml; charset=utf-8");
    }

    private ArcadeHttpResponse ImageLibrary(ArcadeHttpRequest request, string rest)
    {
        if (request.Method == "POST")
        {
            var kind = rest.ToLowerInvariant() switch
            {
                "ppost.asp" => ArcadeImageKind.Portrait,
                "ippost.asp" => ArcadeImageKind.Icon,
                _ => (ArcadeImageKind?)null,
            };

            if (kind is null)
                return ArcadeHttpResponse.Text("GSIERR: Not supported");

            if (request.GetInt("pid") is not { } pid || !accounts.CheckPassword(pid, request.Get("ppass")))
                return ArcadeHttpResponse.Text("GSIERR: Invalid login");

            if (!_options.EveryoneSubscribes)
                return ArcadeHttpResponse.Text("GSIERR: Subscribers only");

            var data = ArcadeHttp.FirstFile(request);

            if (data.Length > _options.MaxImageBytes)
                return ArcadeHttpResponse.Text("GSIERR: Image too large");

            return images.Save(kind.Value, pid, data)
                ? ArcadeHttpResponse.Text("GSIOK")
                : ArcadeHttpResponse.Text("GSIERR: Not a valid image");
        }

        if (ArcadeImages.TryParsePath(rest, out var imageKind, out var profileId) && images.Load(imageKind, profileId) is { } image)
            return new ArcadeHttpResponse(200, ArcadeImages.ContentType(image) ?? "application/octet-stream", image);

        return ArcadeHttpResponse.NotFound();
    }

    /// <summary>
    /// <c>club.aspx?pid&amp;passmd5&amp;cmd=create|modify|getpw|getdesc|destroy</c>. Replies are
    /// <c>OK_&lt;CMD&gt;\...</c> or <c>ERR_CLUBLIMIT|ERR_NOTSUB|ERR_FAILURE\message</c>.
    /// </summary>
    private ArcadeHttpResponse UserRoom(ArcadeHttpRequest request)
    {
        var command = (request.Get("cmd") ?? "").ToLowerInvariant();
        var channel = request.Get("chan") ?? request.Get("channel") ?? request.Get("club") ?? "";

        // Reading a room's description needs no login.
        if (command == "getdesc")
            return ArcadeHttpResponse.Text(rooms.Get(channel)?.Title ?? "");

        if (request.GetInt("pid") is not { } pid || !accounts.CheckPassword(pid, request.Get("passmd5") ?? request.Get("pass")))
            return ArcadeHttpResponse.Text("ERR_FAILURE\\Login failed");

        if (!_options.EveryoneSubscribes && command == "create")
            return ArcadeHttpResponse.Text("ERR_NOTSUB\\User rooms are for subscribers");

        string Failure(ArcadeUserRooms.Result result) => result switch
        {
            ArcadeUserRooms.Result.Limit => $"ERR_CLUBLIMIT\\You can own at most {_options.MaxUserRoomsPerProfile} rooms",
            ArcadeUserRooms.Result.NotFound => "ERR_FAILURE\\No such room",
            ArcadeUserRooms.Result.NotOwner => "ERR_FAILURE\\That room isn't yours",
            _ => "ERR_FAILURE\\Invalid room name",
        };

        switch (command)
        {
            case "create":
            {
                var result = rooms.Create(pid, request.Get("title") ?? "", request.Get("privpw") ?? "", out var room);
                return ArcadeHttpResponse.Text(result == ArcadeUserRooms.Result.Ok ? $"OK_CREATE\\{room!.Channel}\\{room.Title}" : Failure(result));
            }

            case "modify":
            {
                var result = rooms.Modify(pid, channel, request.Get("title"), request.Get("privpw"));
                return ArcadeHttpResponse.Text(result == ArcadeUserRooms.Result.Ok ? "OK_MODIFY" : Failure(result));
            }

            case "getpw":
            {
                var room = rooms.Get(channel);
                return ArcadeHttpResponse.Text(room?.Owner == pid ? $"OK_GETPW\\{room.Password}" : Failure(room is null ? ArcadeUserRooms.Result.NotFound : ArcadeUserRooms.Result.NotOwner));
            }

            case "destroy":
            {
                var result = rooms.Destroy(pid, channel);
                return ArcadeHttpResponse.Text(result == ArcadeUserRooms.Result.Ok ? "OK_DESTROY" : Failure(result));
            }

            default:
                return ArcadeHttpResponse.Text("ERR_FAILURE\\Unknown command");
        }
    }

    private static string LoggedQuery(ArcadeHttpRequest request) =>
        request.Query.Count == 0
            ? ""
            : "?" + string.Join('&', request.Query.Select(p => $"{p.Key}={(Secrets.Contains(p.Key) ? "***" : p.Value.Length > 200 ? p.Value[..200] + "..." : p.Value)}"));
}
