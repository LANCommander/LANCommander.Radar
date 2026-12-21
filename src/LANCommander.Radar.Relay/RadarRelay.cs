using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using LANCommander.Interposer.Relay;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Relay;

public enum RelayState
{
    /// <summary>Turned off in the settings.</summary>
    Stopped,

    /// <summary>Listening for games.</summary>
    Running,

    /// <summary>Turned on, but couldn't start; <see cref="RadarRelay.Error"/> says why.</summary>
    Faulted,
}

/// <summary>One line of the relay's recent activity, for the admin view.</summary>
public sealed record RelayActivity(DateTimeOffset At, LogLevel Level, string Message);

/// <summary>
/// The node's Interposer relay: games running under the LANCommander Interposer connect to it and
/// join a virtual LAN with the other players in their network, without a VPN. It starts with the
/// saved settings and applies changes as they're saved: limits, access and direct paths at once, with
/// nobody disconnected; the port and UDP by restarting, after which games reconnect and ask for
/// their old addresses back.
/// </summary>
public sealed class RadarRelay : BackgroundService
{
    private const int ActivityKept = 200;

    /// <summary>Sent to a kicked game, which logs it and doesn't reconnect.</summary>
    public const string KickMessage = "removed from the relay by the node's administrator";

    private readonly IOptionsMonitor<RelayOptions> _options;
    private readonly ILogger<RadarRelay> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly LinkedList<RelayActivity> _activity = new();
    private readonly SemaphoreSlim _settingsChanged = new(0, 1);

    // One server for the node's life, so its totals span restarts. A running server reads its
    // limits from this object each time it applies them; the ports are read when it starts.
    private readonly RelayServerOptions _serverOptions = new();
    private readonly RelayServer _server;

    private string? _runningWith;

    public RadarRelay(IOptionsMonitor<RelayOptions> options, TimeProvider time, ILogger<RadarRelay> logger, ILogger<RelayServer> serverLogger)
    {
        _options = options;
        _time = time;
        _logger = logger;
        _server = new RelayServer(_serverOptions, new LoggingAuthenticator(new RadarRelayAuthenticator(() => _options.CurrentValue, time), this), serverLogger);
        _server.ClientJoined += OnJoined;
        _server.ClientLeft += OnLeft;
    }

    /// <summary>Raised when the relay starts or stops, or a game joins or leaves.</summary>
    public event Action? Changed;

    public RelayState State { get; private set; } = RelayState.Stopped;

    public string? Error { get; private set; }

    public DateTimeOffset? StartedOn { get; private set; }

    private bool Running => State == RelayState.Running;

    public IPEndPoint? TcpEndPoint => Running ? _server.TcpEndPoint : null;

    /// <summary>Null while stopped, or with UDP turned off.</summary>
    public IPEndPoint? UdpEndPoint => Running ? _server.UdpEndPoint : null;

    public IReadOnlyList<RelayClientInfo> GetClients() => Running ? _server.GetClients() : [];

    public IReadOnlyList<RelayNetworkInfo> GetNetworks() => Running ? _server.GetNetworks() : [];

    /// <summary>
    /// Removes a game: it's told why, and doesn't reconnect until the player restarts it. Whether
    /// it gets back in then is up to the access settings.
    /// </summary>
    public bool Kick(uint clientId) => Running && _server.Kick(clientId, KickMessage);

    /// <summary>Totals since the node started, across restarts of the relay, and what's connected now.</summary>
    public RelayServerStatistics GetStatistics() => _server.GetStatistics();

    /// <summary>Recent starts, joins, departures, refusals and errors, newest first.</summary>
    public IReadOnlyList<RelayActivity> GetActivity()
    {
        lock (_activity)
            return [.. _activity];
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var subscription = _options.OnChange((_, _) =>
        {
            if (_settingsChanged.CurrentCount == 0)
                try { _settingsChanged.Release(); } catch (SemaphoreFullException) { }
        });

        while (!stoppingToken.IsCancellationRequested)
        {
            await ApplyAsync(stoppingToken);

            try
            {
                await _settingsChanged.WaitAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);

        await _gate.WaitAsync(cancellationToken);

        try
        {
            await StopServerAsync();
            SetState(RelayState.Stopped, null);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Brings the relay in line with the settings: limits change in place, and the server restarts
    /// only when it's turned on or off or its port or UDP change.
    /// </summary>
    internal async Task ApplyAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);

        try
        {
            var settings = _options.CurrentValue;
            ApplyLimits(settings);

            // Only what the server reads when it starts.
            var shape = JsonSerializer.Serialize(new { settings.Enabled, settings.Port, settings.Udp });

            if (shape == _runningWith && (State != RelayState.Faulted || !settings.Enabled))
                return;

            await StopServerAsync();
            _runningWith = shape;

            if (!settings.Enabled)
            {
                SetState(RelayState.Stopped, null);
                return;
            }

            _serverOptions.Port = settings.Port;
            _serverOptions.DisableUdp = !settings.Udp;

            try
            {
                await _server.StartAsync(cancellationToken);
            }
            catch (SocketException ex)
            {
                await _server.StopAsync(CancellationToken.None);

                var error = ex.SocketErrorCode == SocketError.AddressAlreadyInUse
                    ? string.Format(RelayStrings.Error_PortInUse, settings.Port)
                    : string.Format(RelayStrings.Error_CouldNotListen, settings.Port, ex.Message);

                _logger.LogError(ex, "The relay couldn't start on port {Port}", settings.Port);
                Add(LogLevel.Error, error);
                SetState(RelayState.Faulted, error);
                return;
            }

            StartedOn = _time.GetUtcNow();
            _logger.LogInformation("Interposer relay on tcp+udp/{Port} ({Access})", _server.TcpEndPoint?.Port, settings.Access);
            Add(LogLevel.Information, string.Format(RelayStrings.Activity_Started, _server.TcpEndPoint?.Port));
            SetState(RelayState.Running, null);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Copies the limits into the server's options, which it reads as it applies them.</summary>
    private void ApplyLimits(RelayOptions settings)
    {
        _serverOptions.AllowDirect = settings.Direct;
        _serverOptions.MaxClientsPerNetwork = Math.Max(2, settings.MaxClientsPerNetwork);
        _serverOptions.MaxClientsPerAddress = Math.Max(0, settings.MaxClientsPerAddress);
        _serverOptions.MaxNetworks = Math.Max(0, settings.MaxNetworks);
        _serverOptions.MaxBytesPerSecondPerClient = Math.Max(0, settings.MaxKilobytesPerSecondPerClient) * 1024L;
        _serverOptions.MaxBytesPerSecondPerNetwork = Math.Max(0, settings.MaxKilobytesPerSecondPerNetwork) * 1024L;
        _serverOptions.MaxBytesPerSecond = Math.Max(0, settings.MaxKilobytesPerSecond) * 1024L;
        _serverOptions.MaxHelloAttemptsPerAddress = Math.Max(0, settings.MaxConnectionsPerMinutePerAddress);
        _serverOptions.HelloAttemptWindow = TimeSpan.FromMinutes(1);
    }

    private async Task StopServerAsync()
    {
        _runningWith = null;

        if (State != RelayState.Running)
            return;

        StartedOn = null;
        await _server.StopAsync(CancellationToken.None);
        Add(LogLevel.Information, RelayStrings.Activity_Stopped);
    }

    private void SetState(RelayState state, string? error)
    {
        State = state;
        Error = error;
        Changed?.Invoke();
    }

    private void OnJoined(object? sender, RelayClientEventArgs e)
    {
        Add(LogLevel.Information, string.Format(RelayStrings.Activity_Joined, Who(e.Client), e.Client.Network, e.Client.VirtualAddress));
        Changed?.Invoke();
    }

    private void OnLeft(object? sender, RelayClientEventArgs e)
    {
        Add(LogLevel.Information, e.Reason is { Length: > 0 } reason
            ? string.Format(RelayStrings.Activity_LeftWithReason, Who(e.Client), e.Client.Network, reason)
            : string.Format(RelayStrings.Activity_Left, Who(e.Client), e.Client.Network));
        Changed?.Invoke();
    }

    private static string Who(RelayClientInfo client) =>
        client.State is RelayMember { UserName: { } user, Issuer: { } issuer } ? string.Format(RelayStrings.Activity_Member, client.PlayerName, user, issuer) : client.PlayerName;

    private void Add(LogLevel level, string message)
    {
        lock (_activity)
        {
            _activity.AddFirst(new RelayActivity(_time.GetUtcNow(), level, message));

            while (_activity.Count > ActivityKept)
                _activity.RemoveLast();
        }
    }

    /// <summary>
    /// Puts the authenticator's refusals in the activity list; the server counts them, but only
    /// writes them to its log. Its own refusals (limits, a full network) are only counted.
    /// </summary>
    private sealed class LoggingAuthenticator(IRelayAuthenticator inner, RadarRelay relay) : IRelayAuthenticator
    {
        public async ValueTask<RelayAuthenticationResult> AuthenticateAsync(RelayAuthenticationRequest request, CancellationToken cancellationToken)
        {
            var result = await inner.AuthenticateAsync(request, cancellationToken);

            if (!result.Allowed)
            {
                relay.Add(LogLevel.Warning, string.Format(RelayStrings.Activity_Refused, request.PlayerName, request.RemoteEndPoint.Address, result.Message));
                relay.Changed?.Invoke();
            }

            return result;
        }
    }
}

public static class RelayServiceCollectionExtensions
{
    /// <summary>The relay is always registered, so its page can say it's off; it listens only when <see cref="RelayOptions.Enabled"/>.</summary>
    public static IServiceCollection AddRadarRelay(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<RelayOptions>(configuration.GetSection(RelayOptions.SectionName));
        services.AddSingleton<RadarRelay>();
        services.AddHostedService(sp => sp.GetRequiredService<RadarRelay>());
        return services;
    }
}
