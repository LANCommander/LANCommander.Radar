using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.GameSpy.Arcade;
using LANCommander.Radar.Protocols.GameSpy.NatNeg;
using LANCommander.Radar.Protocols.GameSpy.Peerchat;
using LANCommander.Radar.Protocols.GameSpy.Presence;
using LANCommander.Radar.Protocols.GameSpy.ServerBrowsing;
using LANCommander.Radar.Protocols.GameSpy.Stats;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.GameSpy;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddGameSpyProtocol(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(GameSpyOptions.SectionName);
        services.Configure<GameSpyOptions>(section);
        services.AddSingleton<IUpstreamClient, GameSpyUpstreamClient>();
        services.AddSingleton<IUpstreamClient, ServerBrowserUpstreamClient>();
        services.AddSingleton<IUpstreamClient>(_ => new NetworksJsonUpstreamClient(CreateJsonHttpClient()));
        services.AddSingleton<IServerQueryClient, GameSpyQueryClient>();

        var presence = configuration.GetSection(PresenceOptions.SectionName);
        services.Configure<PresenceOptions>(presence);

        var arcade = configuration.GetSection(ArcadeOptions.SectionName);
        services.Configure<ArcadeOptions>(arcade);

        var enabled = section.GetValue(nameof(GameSpyOptions.Enabled), true);

        if (!enabled)
            return services;

        services.AddSingleton<GameSpyHeartbeatListener>();
        services.AddHostedService(sp => sp.GetRequiredService<GameSpyHeartbeatListener>());
        services.AddSingleton<IQr2ClientMessenger>(sp => sp.GetRequiredService<GameSpyHeartbeatListener>());

        // Other protocols sharing the heartbeat port (Quake II) are served from this socket.
        services.AddSingleton(new SharedUdpPortClaim(section.GetValue(nameof(GameSpyOptions.HeartbeatPort), new GameSpyOptions().HeartbeatPort)));
        services.AddHostedService<GameSpyListServer>();
        services.AddHostedService<ServerBrowserServer>();

        if (section.GetValue(nameof(GameSpyOptions.NatNegEnabled), true))
            services.AddHostedService<NatNegServer>();

        // Accounts back GP logins, Peerchat LOGIN and Arcade's web calls.
        services.TryAddSingleton<IGpAccountStorage, InMemoryGpAccountStorage>();
        services.AddSingleton<GpAccountStore>();

        if (presence.GetValue(nameof(PresenceOptions.Enabled), true))
        {
            services.AddSingleton<GpConnectionManager>();
            services.AddHostedService(sp => sp.GetRequiredService<GpConnectionManager>());
            services.AddSingleton<IGpSessions>(sp => sp.GetRequiredService<GpConnectionManager>());
            services.AddHostedService<GpSearchManager>();
        }

        if (arcade.GetValue(nameof(ArcadeOptions.Enabled), false))
        {
            services.TryAddSingleton<IArcadeStorage, InMemoryArcadeStorage>();
            services.AddSingleton<ArcadeCatalog>();
            services.AddSingleton<ArcadeImages>();
            services.AddSingleton<ArcadeUserRooms>();
            services.AddSingleton<IPeerchatChannelPolicy>(sp => sp.GetRequiredService<ArcadeUserRooms>());
            services.AddSingleton<ArcadeWebService>();

            if (arcade.GetValue(nameof(ArcadeOptions.HttpPort), 0) > 0)
                services.AddHostedService<ArcadeHttpServer>();
        }

        if (section.GetValue(nameof(GameSpyOptions.PeerchatEnabled), true))
        {
            services.AddSingleton<PeerchatServer>();
            services.AddHostedService(sp => sp.GetRequiredService<PeerchatServer>());
            services.AddSingleton<IPeerchatRooms>(sp => sp.GetRequiredService<PeerchatServer>());
        }

        if (section.GetValue(nameof(GameSpyOptions.GameStatsEnabled), true))
        {
            services.AddSingleton(sp => new PersistentStore(
                sp.GetService<IStatsStorage>(),
                sp.GetRequiredService<ILoggerFactory>().CreateLogger<PersistentStore>()));
            services.AddHostedService<GameStatsServer>();
        }

        return services;
    }

    private static HttpClient CreateJsonHttpClient()
    {
        var http = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromSeconds(30),
        };

        http.DefaultRequestHeaders.UserAgent.ParseAdd($"LANCommander.Radar/{typeof(ServiceCollectionExtensions).Assembly.GetName().Version}");
        return http;
    }
}
