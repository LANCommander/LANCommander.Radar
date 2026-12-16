using System.Net;
using System.Text;
using LANCommander.Radar.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.OpenRCT2;

/// <summary>Maps <see cref="OpenRCT2Master"/> at <see cref="Route"/>.</summary>
/// <remarks>
/// The routes are always mapped and answer 404 while the master is off, so turning it on or off
/// needs no restart. The handlers resolve the master per request: in LANCommander the node's
/// services come from a container built after the endpoints are mapped.
/// </remarks>
public static class OpenRCT2Endpoints
{
    /// <summary>Where the master answers. Servers and players set <c>master_server_url</c> to the node's URL plus this.</summary>
    public const string Route = "/openrct2";

    private const string Json = "application/json";
    private const int MaxBody = 16 * 1024;

    public static IEndpointRouteBuilder MapOpenRCT2Endpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(Route, ([FromServices] IOptionsMonitor<OpenRCT2Options> options, [FromServices] OpenRCT2Master master) =>
            options.CurrentValue.Enabled ? Results.Text(master.List(), Json) : Results.NotFound());

        endpoints.MapPost(Route, async (HttpContext context, [FromServices] IOptionsMonitor<OpenRCT2Options> options,
            [FromServices] OpenRCT2Master master, CancellationToken ct) =>
            options.CurrentValue.Enabled
                ? Results.Text(await master.RegisterAsync(ClientAddress(context), await ReadBodyAsync(context, ct), ct), Json)
                : Results.NotFound());

        endpoints.MapPut(Route, async (HttpContext context, [FromServices] IOptionsMonitor<OpenRCT2Options> options,
            [FromServices] OpenRCT2Master master, CancellationToken ct) =>
            options.CurrentValue.Enabled
                ? Results.Text(master.Heartbeat(await ReadBodyAsync(context, ct)), Json)
                : Results.NotFound());

        return endpoints;
    }

    private static IPAddress? ClientAddress(HttpContext context) =>
        context.Connection.RemoteIpAddress is { IsIPv4MappedToIPv6: true } remote ? remote.MapToIPv4() : context.Connection.RemoteIpAddress;

    /// <summary>The request body, or empty if it's larger than any registration or heartbeat.</summary>
    private static async Task<string> ReadBodyAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxBody + 1];
        var total = 0;

        while (total < buffer.Length)
        {
            var read = await context.Request.Body.ReadAsync(buffer.AsMemory(total), cancellationToken);

            if (read == 0)
                break;

            total += read;
        }

        return total > MaxBody ? "" : Encoding.UTF8.GetString(buffer, 0, total);
    }
}

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddOpenRCT2Protocol(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<OpenRCT2Options>(configuration.GetSection(OpenRCT2Options.SectionName));
        services.TryAddSingleton<HeartbeatVerifier>();
        services.AddSingleton<OpenRCT2Master>();
        services.AddSingleton<IUpstreamClient>(_ => new OpenRCT2UpstreamClient(new HttpClient { Timeout = TimeSpan.FromSeconds(30) }));
        services.AddSingleton<IServerQueryClient, OpenRCT2QueryClient>();
        return services;
    }
}
