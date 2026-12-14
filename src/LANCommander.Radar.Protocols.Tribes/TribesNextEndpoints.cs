using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LANCommander.Radar.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.Tribes;

/// <summary>
/// The HTTP master that TribesNext-patched Tribes 2 installs talk to instead of the UDP one
/// (master.tribesnext.com and www.tribesnext.com, port 80). The game's scripts send a raw
/// <c>GET</c>, skip the headers and read the body line by line, so every reply is plain text with
/// <c>\n</c> line endings:
/// <list type="bullet">
/// <item><c>/add/&lt;port&gt;[/&lt;address&gt;]</c>: a server's heartbeat, every 3 minutes. The node
/// queries the server and answers <c>0</c> (added), <c>1</c> (couldn't be contacted) or
/// <c>2</c> (heartbeat confirmed).</item>
/// <item><c>/list[/mod/missiontype/min/max/maxbots/flags]</c>: one <c>ip:port</c> per line.</item>
/// <item><c>/listtypes</c>: <c>0 &lt;mod&gt;</c> and <c>1 &lt;mission type&gt;</c> lines for the filter dialog.</item>
/// <item><c>/news</c> and <c>/whatismyip.php</c>: the launcher's news, and the player's own address,
/// which the game insists on knowing before it joins a server.</item>
/// </list>
/// </summary>
public static class TribesNextEndpoints
{
    private const string PlainText = "text/plain; charset=utf-8";

    public static IEndpointRouteBuilder MapTribesNextEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var options = endpoints.ServiceProvider.GetRequiredService<IOptions<TribesOptions>>().Value;

        if (!options.TribesNext.Enabled)
            return endpoints;

        endpoints.MapGet("/add/{port:int}", (int port, HttpContext context, HeartbeatVerifier verifier, CancellationToken ct) =>
            AddAsync(port, null, context, verifier, options, ct));
        endpoints.MapGet("/add/{port:int}/{address}", (int port, string address, HttpContext context, HeartbeatVerifier verifier, CancellationToken ct) =>
            AddAsync(port, address, context, verifier, options, ct));

        endpoints.MapGet("/list", (IServerRegistry registry) => List(registry, options, null));
        endpoints.MapGet("/list/{**filter}", (string? filter, IServerRegistry registry) => List(registry, options, filter));

        endpoints.MapGet("/listtypes", (IServerRegistry registry) =>
        {
            var (mods, missionTypes) = TorqueListing.Types(registry.Query(TorqueProtocol.Protocol, options.TribesNext.Game));
            return Lines(mods.Select(m => $"0 {m}").Concat(missionTypes.Select(t => $"1 {t}")));
        });

        endpoints.MapGet("/news", () =>
            Lines(options.TribesNext.News.Split('\n').Select(l => l.TrimEnd('\r')).Append("#EOF")));

        endpoints.MapGet("/whatismyip.php", (HttpContext context) =>
            Lines([ClientAddress(context)?.ToString() ?? ""]));

        return endpoints;
    }

    private static async Task<IResult> AddAsync(int port, string? address, HttpContext context, HeartbeatVerifier verifier, TribesOptions options, CancellationToken ct)
    {
        if (port is <= 0 or > 65535)
            return Lines(["1"]);

        // A server bound to a specific address tells us. Otherwise we use the address the request came from.
        var ip = address is not null && IPAddress.TryParse(address, out var bound) && bound.AddressFamily == AddressFamily.InterNetwork
            ? bound
            : ClientAddress(context);

        if (ip is null)
            return Lines(["1"]);

        // TribesNext gave servers 1.5 seconds to answer. We use the configured query timeout instead.
        var outcome = await verifier.HeartbeatAsync(TorqueProtocol.Protocol, options.TribesNext.Game, new IPEndPoint(ip, port),
            (server, token) => TribesQuery.TorqueStatusAsync(server, options.QueryTimeout, token), ct);

        return Lines([outcome switch
        {
            HeartbeatOutcome.Listed => "0",
            HeartbeatOutcome.Refreshed => "2",
            _ => "1",
        }]);
    }

    /// <summary>The game's filter: <c>mod/missiontype/minplayers/maxplayers/maxbots/flags buddies</c>.</summary>
    private static IResult List(IServerRegistry registry, TribesOptions options, string? filter)
    {
        var parts = (filter ?? "").Split('/');
        string? Part(int i) => i < parts.Length ? Uri.UnescapeDataString(parts[i]) : null;
        int Number(int i, int fallback) => int.TryParse(Part(i)?.Split(' ')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : fallback;

        var filters = (TorqueProtocol.FilterFlags)Number(5, 0);

        var servers = registry.Query(TorqueProtocol.Protocol, options.TribesNext.Game)
            .Where(r => r.EndPoint.AddressFamily == AddressFamily.InterNetwork &&
                        TorqueListing.Matches(r, Part(0), Part(1), Number(2, 0), Number(3, 255), Number(4, 255), filters, 0))
            .Select(r => r.EndPoint.ToString());

        return Lines(servers);
    }

    private static IPAddress? ClientAddress(HttpContext context) =>
        context.Connection.RemoteIpAddress is { } remote && remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : context.Connection.RemoteIpAddress;

    /// <summary>A plain body with a Content-Length, never chunked. The game's HTTP reader is really just a line splitter.</summary>
    private static IResult Lines(IEnumerable<string> lines)
    {
        var builder = new StringBuilder();

        foreach (var line in lines)
            builder.Append(line).Append('\n');

        return Results.Text(builder.ToString(), PlainText);
    }
}

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddTribesProtocols(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(TribesOptions.SectionName);
        var options = section.Get<TribesOptions>() ?? new TribesOptions();

        services.Configure<TribesOptions>(section);
        services.TryAddSingleton<HeartbeatVerifier>();
        services.AddSingleton<IUpstreamClient, DarkstarUpstreamClient>();
        services.AddSingleton<IUpstreamClient, TorqueUpstreamClient>();
        services.AddSingleton<IUpstreamClient>(_ => new TribesNextUpstreamClient(new HttpClient { Timeout = TimeSpan.FromSeconds(30) }));
        services.AddSingleton<IServerQueryClient, DarkstarQueryClient>();
        services.AddSingleton<IServerQueryClient, TorqueQueryClient>();

        if (options.Tribes1.Enabled || options.Starsiege.Enabled)
        {
            services.AddSingleton<DarkstarMasterServer>();
            services.AddHostedService(sp => sp.GetRequiredService<DarkstarMasterServer>());
        }

        if (options.Torque.Enabled)
        {
            services.AddSingleton<TorqueMasterServer>();
            services.AddHostedService(sp => sp.GetRequiredService<TorqueMasterServer>());
        }

        return services;
    }
}
