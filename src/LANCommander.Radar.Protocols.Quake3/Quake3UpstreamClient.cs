using System.Net;
using System.Net.Sockets;
using LANCommander.Radar.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;

namespace LANCommander.Radar.Protocols.Quake3;

/// <summary>
/// Pulls lists from dpmaster-compatible masters. Upstream game entries are written
/// <c>GameName:protocol</c>, e.g. <c>Quake3Arena:68</c> or <c>Xonotic:3</c>, because the
/// protocol number is part of every query.
/// </summary>
public sealed class Quake3UpstreamClient : IUpstreamClient
{
    public string Protocol => Quake3Protocol.Protocol;

    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(3);

    public async Task<IReadOnlyList<UpstreamServer>> FetchAsync(UpstreamDefinition upstream, string game, CancellationToken cancellationToken)
    {
        var separator = game.LastIndexOf(':');

        if (separator <= 0 || !int.TryParse(game[(separator + 1)..], out var protocolVersion))
            throw new FormatException($"Quake 3 upstream game '{game}' must be written as GameName:protocol.");

        var gameName = game[..separator];
        var addresses = await Dns.GetHostAddressesAsync(upstream.Host, AddressFamily.InterNetwork, cancellationToken);
        var master = new IPEndPoint(addresses.First(), upstream.Port);

        using var socket = UdpSockets.Bind(new IPEndPoint(IPAddress.Any, 0));

        await socket.SendToAsync(Quake3Protocol.Oob(BuildQuery(upstream, gameName, protocolVersion)), SocketFlags.None, master, cancellationToken);

        var properties = new Dictionary<string, string> { ["protocol"] = protocolVersion.ToString() };
        var result = new HashSet<IPEndPoint>();
        var buffer = new byte[2048];

        while (true)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            idle.CancelAfter(IdleTimeout);

            try
            {
                var received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, master, idle.Token);

                if (!((IPEndPoint)received.RemoteEndPoint).Address.Equals(master.Address))
                    continue;

                result.UnionWith(Quake3Protocol.ParseGetServersResponse(buffer.AsSpan(0, received.ReceivedBytes), out var eot));

                if (eot)
                    break;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The EOT packet got lost. Keep what we have.
                break;
            }
        }

        return result.Select(ep => new UpstreamServer(gameName, ep, properties)).ToList();
    }

    /// <summary>
    /// The default game is always requested without a name, since some masters don't recognise it
    /// spelled out. Single-game masters (<see cref="UpstreamDefinition.OmitGameName"/>) never get one.
    /// </summary>
    internal static string BuildQuery(UpstreamDefinition upstream, string gameName, int protocolVersion) =>
        upstream.OmitGameName || string.Equals(gameName, Quake3Protocol.DefaultGame, StringComparison.OrdinalIgnoreCase)
            ? $"getservers {protocolVersion} empty full"
            : $"getservers {gameName} {protocolVersion} empty full";
}

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddQuake3Protocol(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(Quake3Options.SectionName);
        services.Configure<Quake3Options>(section);
        services.AddSingleton<IUpstreamClient, Quake3UpstreamClient>();
        services.AddSingleton<IServerQueryClient, Quake3QueryClient>();

        if (section.GetValue(nameof(Quake3Options.Enabled), true))
        {
            // The main listener hands the packets of other protocols on its port (Hydro Thunder's) to them.
            services.AddSingleton(new SharedUdpPortClaim(section.GetValue(nameof(Quake3Options.Port), new Quake3Options().Port)));
            services.AddHostedService<Quake3MasterServer>();
            services.AddHostedService<Quake3AuthorizeServer>();
        }

        return services;
    }
}
