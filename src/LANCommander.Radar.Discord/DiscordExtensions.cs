using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LANCommander.Radar.Discord;

public static class DiscordExtensions
{
    /// <summary>
    /// Registers the Discord bot. It always runs, idle until it's enabled and given a token in
    /// <c>Radar:Discord</c>, so it can be switched on from the settings page without a restart.
    /// </summary>
    public static IServiceCollection AddDiscordBot(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<DiscordOptions>(configuration.GetSection(DiscordOptions.SectionName));

        services.TryAddSingleton<IDiscordStatusStore, InMemoryDiscordStatusStore>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<DiscordBotState>();
        services.AddSingleton<ServerLookup>();

        services.AddHttpClient(DiscordBot.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            // The form Discord asks bots to identify themselves with.
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
                $"DiscordBot (https://github.com/LANCommander/LANCommander.Radar, {typeof(DiscordExtensions).Assembly.GetName().Version})");
        });

        services.AddHostedService<DiscordBot>();

        return services;
    }
}
