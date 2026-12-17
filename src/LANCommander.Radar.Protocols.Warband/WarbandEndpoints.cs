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

namespace LANCommander.Radar.Protocols.Warband;

/// <summary>Maps <see cref="WarbandMaster"/> at the path warbandmain.taleworlds.com uses.</summary>
/// <remarks>
/// The route is always mapped and answers 404 while the master is off, so turning it on or off
/// needs no restart. Warband builds the URL into its binaries and always connects on port 80, so the
/// path has to be at the root of the node's web address, served over plain HTTP on port 80.
/// </remarks>
public static class WarbandEndpoints
{
    public const string Route = "/handlerservers.ashx";

    public static IEndpointRouteBuilder MapWarbandEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // Never from a cache: every server pings the same URL, and each needs its own number.
        endpoints.MapGet(Route, async (HttpContext context, [FromServices] IOptionsMonitor<WarbandOptions> options, [FromServices] WarbandMaster master, CancellationToken ct) =>
            {
                if (!options.CurrentValue.Enabled)
                    return Results.NotFound();

                var query = context.Request.Query.ToDictionary(q => q.Key, q => (string?)q.Value.ToString(), StringComparer.OrdinalIgnoreCase);
                var reply = await master.HandleAsync(ClientAddress(context), query, ct);
                return new NoStore(Results.Text(reply, "text/plain; charset=utf-8"));
            })
            .CacheOutput(p => p.NoCache());

        return endpoints;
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
}

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddWarbandProtocol(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<WarbandOptions>(configuration.GetSection(WarbandOptions.SectionName));
        services.TryAddSingleton<HeartbeatVerifier>();
        services.AddSingleton<WarbandMaster>();
        services.AddSingleton<IUpstreamClient>(_ => new WarbandUpstreamClient(new HttpClient { Timeout = TimeSpan.FromSeconds(60) }));
        services.AddSingleton<IServerQueryClient, WarbandQueryClient>();
        return services;
    }
}
