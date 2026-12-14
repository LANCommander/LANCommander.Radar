using System.Net.Sockets;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using static LANCommander.Radar.Protocols.Unreal.UnrealMasterProtocol;

namespace LANCommander.Radar.Protocols.Unreal;

/// <summary>
/// Pulls a list from another Unreal Engine 2 master (333networks, errorist.eu, ...) by logging in
/// as a game client. Their entries carry name, map and players, so nothing needs querying.
/// </summary>
/// <remarks>Upstream games are the login names without their suffix: <c>UT2K4</c>.</remarks>
public sealed class UnrealUpstreamClient : IUpstreamClient
{
    /// <summary>Logged in as the last UT2004 patch, so entries come with flags and bot level.</summary>
    internal const int ClientVersion = 3369;

    private const int MaxServers = 20_000;
    public string Protocol => UnrealMasterProtocol.Protocol;

    public async Task<IReadOnlyList<UpstreamServer>> FetchAsync(UpstreamDefinition upstream, string game, CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(upstream.Host, upstream.Port, cancellationToken);
        var stream = client.GetStream();

        await UnrealFrames.ReadAsync(stream, cancellationToken); // challenge (masters without Epic's key database don't check the answer)

        var noKey = new string('0', 32);
        await stream.WriteAsync(BuildClientLogin(game, noKey), cancellationToken);

        var approval = new UnrealReader(await UnrealFrames.ReadAsync(stream, cancellationToken)).ReadString();

        if (approval != Approved)
            throw new InvalidOperationException($"Master refused the login: {approval}");

        await stream.WriteAsync(new UnrealWriter().WriteString(noKey).ToFrame(), cancellationToken);

        var verification = new UnrealReader(await UnrealFrames.ReadAsync(stream, cancellationToken)).ReadString();

        if (verification != Verified)
            throw new InvalidOperationException($"Master refused the verification: {verification}");

        // A list request without filters.
        await stream.WriteAsync(new UnrealWriter().WriteByte(ClientRequest.ServerList).WriteByte(0).ToFrame(), cancellationToken);

        var count = new UnrealReader(await UnrealFrames.ReadAsync(stream, cancellationToken)).ReadInt32();

        if (count is < 0 or > MaxServers)
            throw new FormatException($"Implausible server count {count}");

        var servers = new List<UpstreamServer>(count);

        for (var i = 0; i < count; i++)
        {
            var entry = ReadListEntry(new UnrealReader(await UnrealFrames.ReadAsync(stream, cancellationToken)), ClientVersion);

            if (entry.EndPoint.Port != 0)
                servers.Add(new UpstreamServer(game, entry.EndPoint, UnrealListing.ToProperties(entry)));
        }

        return servers;
    }

    /// <summary>The login the game sends: key hash, challenge response, client name, version, platform, language, then hardware fields.</summary>
    internal static byte[] BuildClientLogin(string game, string keyHash) =>
        new UnrealWriter()
            .WriteString(keyHash)
            .WriteString(keyHash)
            .WriteString(game.ToUpperInvariant() + "CLIENT")
            .WriteUInt32(ClientVersion)
            .WriteByte(5)
            .WriteString("int")
            .WriteUInt32(0)
            .WriteUInt32(0)
            .WriteUInt32(2000)
            .WriteByte(0)
            .ToFrame();
}

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddUnrealProtocol(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(UnrealOptions.SectionName);
        var options = section.Get<UnrealOptions>() ?? new UnrealOptions();

        services.Configure<UnrealOptions>(section);
        services.AddSingleton<IUpstreamClient, UnrealUpstreamClient>();
        services.AddSingleton<IServerQueryClient, UnrealQueryClient>();

        if (options.Enabled)
        {
            services.AddSingleton<UnrealMasterServer>();
            services.AddHostedService(sp => sp.GetRequiredService<UnrealMasterServer>());
        }

        return services;
    }
}
