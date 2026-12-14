using LANCommander.Radar.Core;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.GameSpy;

/// <summary>
/// Queries GameSpy v1 (<c>\status\</c>) servers. Listings hold the query port, which is what
/// legacy masters hand out. QR2-only servers (SB v2 era) don't speak this, so they just won't answer.
/// </summary>
public sealed class GameSpyQueryClient(IOptionsMonitor<GameSpyOptions> options) : IServerQueryClient
{
    public string Protocol => GameSpyOptions.Protocol;

    public Task<IReadOnlyDictionary<string, string>?> QueryAsync(GameServerRecord server, CancellationToken cancellationToken) =>
        GameSpyQuery.QueryStatusAsync(
            server.EndPoint,
            TimeSpan.FromMilliseconds(options.CurrentValue.QueryTimeoutMilliseconds),
            cancellationToken,
            keepAll: true);
}
