using System.Net;
using LANCommander.Radar.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.Mta;

/// <summary>Maps <see cref="MtaMaster"/> at the paths master.multitheftauto.com uses.</summary>
/// <remarks>
/// The routes are always mapped and answer 404 while the master is off, so turning it on or off
/// needs no restart. MTA builds the URLs into its binaries, so only the host can be changed: the
/// paths have to be at the root of the node's web address.
/// </remarks>
public static class MtaEndpoints
{
    /// <summary>Where servers announce.</summary>
    public const string AnnounceRoute = "/ase/add.php";

    /// <summary>Where the browser reads the list (with a trailing slash, which routing ignores).</summary>
    public const string ListRoute = "/ase/mta/";

    /// <summary>The largest light query reply a server POSTs (it keeps it under 1350 bytes).</summary>
    private const int MaxBody = 4096;

    public static IEndpointRouteBuilder MapMtaEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // Never from a cache: servers on the default port send the same URL, and each has to be checked.
        endpoints.MapGet(AnnounceRoute, (HttpContext context, [FromServices] IOptionsMonitor<MtaOptions> options, [FromServices] MtaMaster master, CancellationToken ct) =>
                AnnounceAsync(context, options, master, null, ct))
            .CacheOutput(p => p.NoCache());

        endpoints.MapPost(AnnounceRoute, async (HttpContext context, [FromServices] IOptionsMonitor<MtaOptions> options, [FromServices] MtaMaster master, CancellationToken ct) =>
                await AnnounceAsync(context, options, master, await ReadBodyAsync(context, ct), ct))
            .CacheOutput(p => p.NoCache());

        endpoints.MapGet(ListRoute.TrimEnd('/'), ([FromServices] IOptionsMonitor<MtaOptions> options, [FromServices] MtaMaster master) =>
            options.CurrentValue.Enabled ? Results.Bytes(master.List(), "application/octet-stream") : Results.NotFound());

        return endpoints;
    }

    private static async Task<IResult> AnnounceAsync(HttpContext context, IOptionsMonitor<MtaOptions> options, MtaMaster master, byte[]? body, CancellationToken ct)
    {
        if (!options.CurrentValue.Enabled)
            return Results.NotFound();

        var query = context.Request.Query.ToDictionary(q => q.Key, q => (string?)q.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        var reply = await master.AnnounceAsync(ClientAddress(context), query, body, ct);
        return new NoStore(Results.Text(reply.Body, "text/plain; charset=utf-8", statusCode: reply.Status));
    }

    /// <summary>
    /// Marks a reply as not cacheable when it's written, after any endpoint filter (a host's group
    /// may add a public Cache-Control to everything it maps).
    /// </summary>
    private sealed class NoStore(IResult inner) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            return inner.ExecuteAsync(httpContext);
        }
    }

    private static IPAddress? ClientAddress(HttpContext context) =>
        context.Connection.RemoteIpAddress is { IsIPv4MappedToIPv6: true } remote ? remote.MapToIPv4() : context.Connection.RemoteIpAddress;

    /// <summary>The request body, or null if it's larger than any light query reply.</summary>
    private static async Task<byte[]?> ReadBodyAsync(HttpContext context, CancellationToken cancellationToken)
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

        return total > MaxBody ? null : buffer[..total];
    }
}

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddMtaProtocol(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MtaOptions>(configuration.GetSection(MtaOptions.SectionName));
        services.TryAddSingleton<HeartbeatVerifier>();
        services.AddSingleton<MtaMaster>();
        services.AddHostedService(sp => sp.GetRequiredService<MtaMaster>());
        services.AddSingleton<IUpstreamClient>(_ => new MtaUpstreamClient(new HttpClient { Timeout = TimeSpan.FromSeconds(60) }));
        services.AddSingleton<IServerQueryClient, MtaQueryClient>();
        return services;
    }
}
