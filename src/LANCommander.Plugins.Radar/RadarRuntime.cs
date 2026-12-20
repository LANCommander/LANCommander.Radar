using LANCommander.Radar.Core;
using LANCommander.Radar.Core.Settings;
using LANCommander.Radar.Data;
using LANCommander.Radar.Federation;
using LANCommander.Radar.Hosting;
using LANCommander.Radar.Protocols.Mta;
using LANCommander.Radar.Protocols.OpenRCT2;
using LANCommander.Radar.Protocols.Warband;
using LANCommander.Radar.Protocols.HydroThunder;
using LANCommander.Radar.Relay;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Plugins.Radar;

/// <summary>
/// The Radar node inside LANCommander: Radar's services in a container of their own, built when the
/// plugin initializes.
/// </summary>
/// <remarks>
/// <para>
/// Radar decides which masters to run, and on which ports, from its settings, which live in its
/// database. LANCommander only hands the plugin its database once it has migrated it, after every
/// plugin has registered its services, so Radar can't register its services with LANCommander's.
/// It builds them here instead, once the database is ready, the same way the standalone app does.
/// </para>
/// <para>
/// The pages and endpoints reach in through forwarders registered with LANCommander (see
/// <see cref="RadarPlugin"/>). Until the node runs (a server still on first-time setup, or plugin
/// data that failed to migrate) they get a <see cref="RadarUnavailableException"/>.
/// </para>
/// </remarks>
public sealed class RadarRuntime(IServiceProvider host) : IHostedService, IAsyncDisposable, IDisposable
{
    /// <summary>How the plugin's settings storage describes where it keeps them.</summary>
    public const string SettingsLocation = "LANCommander's database";

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly List<IHostedService> _started = [];
    private ServiceProvider? _services;

    // LANCommander scopes a plugin's IDbContextFactory; the node holds one scope while it runs.
    private AsyncServiceScope? _scope;

    public bool IsRunning => _services is not null;

    /// <summary>The node's services.</summary>
    /// <exception cref="RadarUnavailableException">The node isn't running.</exception>
    public IServiceProvider Services => _services ?? throw new RadarUnavailableException();

    /// <summary>Builds and starts the node. Does nothing if it's running.</summary>
    public async Task StartNodeAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);

        try
        {
            if (_services is not null)
                return;

            var scope = host.CreateAsyncScope();
            ServiceProvider? services = null;

            try
            {
                services = Build(scope.ServiceProvider);

                await services.InitializeRadarAsync(cancellationToken);

                foreach (var hosted in services.GetServices<IHostedService>())
                {
                    await hosted.StartAsync(cancellationToken);
                    _started.Add(hosted);
                }
            }
            catch
            {
                await StopServicesAsync(CancellationToken.None);

                if (services is not null)
                    await services.DisposeAsync();

                await scope.DisposeAsync();
                throw;
            }

            _services = services;
            _scope = scope;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Radar's container: the host's logging and the plugin's database, then everything
    /// <see cref="RadarHosting.AddRadar"/> registers, bound from the settings in the database.
    /// <paramref name="host"/> is a scope of LANCommander's container that outlives the node.
    /// </summary>
    internal static ServiceProvider Build(IServiceProvider host)
    {
        var contexts = host.GetRequiredService<IDbContextFactory<RadarDbContext>>();
        var radar = RadarConfiguration.Create(RadarDefaults.Load(), new DbSettingsStorage(contexts, SettingsLocation));

        var services = new ServiceCollection();
        services.AddSingleton(host.GetRequiredService<ILoggerFactory>());
        services.AddLogging();
        services.AddSingleton(contexts);
        services.AddSingleton(host.GetService<TimeProvider>() ?? TimeProvider.System);
        services.AddRadar(radar);

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
    }

    /// <summary>Nothing to start with LANCommander: the node starts when the plugin initializes.</summary>
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Stops the node with LANCommander.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);

        try
        {
            await StopServicesAsync(cancellationToken);

            if (_services is not null)
                await _services.DisposeAsync();

            _services = null;

            if (_scope is { } scope)
                await scope.DisposeAsync();

            _scope = null;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None);

    /// <summary>For a container disposed synchronously; prefer <see cref="DisposeAsync"/>.</summary>
    public void Dispose() => StopAsync(CancellationToken.None).GetAwaiter().GetResult();

    private async Task StopServicesAsync(CancellationToken cancellationToken)
    {
        for (var i = _started.Count - 1; i >= 0; i--)
            await _started[i].StopAsync(cancellationToken);

        _started.Clear();
    }

    /// <summary>
    /// The services LANCommander's pages and endpoints resolve from the node. Registered with
    /// LANCommander as forwarders, since the node builds its own container.
    /// </summary>
    internal static readonly Type[] Forwarded =
    [
        typeof(RadarConfiguration),
        typeof(IServerRegistry),
        typeof(IGameCatalog),
        typeof(IOptionsMonitor<RadarOptions>),
        typeof(IOptionsMonitor<FederationOptions>),
        typeof(IEnumerable<IUpstreamClient>),
        typeof(UpstreamStatusTracker),
        typeof(ServerQueryTracker),
        typeof(ClientActivity),
        typeof(NodeIdentity),
        typeof(PeerDirectory),
        typeof(AnnouncementStore),
        typeof(GameKeyStore),
        typeof(OpenRCT2Master),
        typeof(IOptionsMonitor<OpenRCT2Options>),
        typeof(MtaMaster),
        typeof(IOptionsMonitor<MtaOptions>),
        typeof(WarbandMaster),
        typeof(IOptionsMonitor<WarbandOptions>),
        typeof(RadarRelay),
        typeof(IOptionsMonitor<RelayOptions>),
        typeof(IEnumerable<HydroThunderMaster>),
    ];
}

/// <summary>Something asked for Radar's services while the node isn't running.</summary>
public sealed class RadarUnavailableException()
    : InvalidOperationException("Radar isn't running: its data isn't ready yet. Check the plugin's status on LANCommander's Plugins page.");
