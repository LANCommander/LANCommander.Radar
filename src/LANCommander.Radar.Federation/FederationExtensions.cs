using System.Text.Json;
using LANCommander.Radar.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Federation;

public static class FederationExtensions
{
    public static IServiceCollection AddFederation(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(FederationOptions.SectionName);
        services.Configure<FederationOptions>(section);

        services.TryAddSingleton<INodeKeyStore, InMemoryNodeKeyStore>();
        services.AddSingleton(sp => NodeIdentity.LoadOrCreate(sp.GetRequiredService<INodeKeyStore>()));
        services.AddSingleton<PeerDirectory>();
        services.AddSingleton<AnnouncementStore>();
        services.TryAddSingleton<LearnedGameKeys>();
        services.AddSingleton<GameKeyStore>();

        services.AddHttpClient(FederationSyncService.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"LANCommander.Radar/{typeof(FederationExtensions).Assembly.GetName().Version}");
        });

        if (section.GetValue(nameof(FederationOptions.Enabled), true))
            services.AddHostedService<FederationSyncService>();

        return services;
    }

    /// <summary>
    /// Public, unauthenticated, read-only. Everything served here is either signed by its origin
    /// or is this node's own public metadata.
    /// </summary>
    /// <param name="json">
    /// How to write the responses. Given explicitly rather than taken from the host's JSON options,
    /// so peers get the same shape whichever app hosts the node. Defaults to the web defaults.
    /// </param>
    public static IEndpointRouteBuilder MapFederationEndpoints(this IEndpointRouteBuilder endpoints, IReadOnlyList<string> protocols, JsonSerializerOptions? json = null)
    {
        json ??= new JsonSerializerOptions(JsonSerializerDefaults.Web);

        var group = endpoints.MapGroup("/federation/v1");

        group.MapGet("/node", (NodeIdentity identity, IOptionsMonitor<FederationOptions> options) =>
            Results.Json(new NodeInfo(
                identity.NodeId,
                identity.PublicKey,
                options.CurrentValue.PublicUrl,
                typeof(FederationExtensions).Assembly.GetName().Version?.ToString() ?? "0.0.0",
                protocols), json));

        group.MapGet("/announcements", (AnnouncementStore store) => Results.Json(store.BuildBundle(), json));

        group.MapGet("/game-keys", (GameKeyStore store) => Results.Json(store.BuildBundle(), json));

        group.MapGet("/peers", (PeerDirectory peers, IOptionsMonitor<FederationOptions> options) =>
        {
            var list = peers.Healthy().ToList();

            if (!string.IsNullOrWhiteSpace(options.CurrentValue.PublicUrl))
                list.Add(PeerDirectory.Normalize(options.CurrentValue.PublicUrl));

            return Results.Json(new PeerList(list), json);
        });

        return endpoints;
    }
}
