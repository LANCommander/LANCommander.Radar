using System.Diagnostics;
using System.Net;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.Doom;
using LANCommander.Radar.Protocols.Quake3;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

/// <summary>
/// The node under test, in a process of its own so the load generator doesn't share its CPU
/// accounting or garbage collector. It prints its ports, then answers <c>stats</c> on stdin with
/// its CPU time, allocations, collections and memory, until stdin closes.
/// </summary>
internal static class NodeHost
{
    public const string ReadyPrefix = "READY";
    public const string StatsPrefix = "STATS";

    public static async Task RunAsync(int servers, int perGame, ListRateLimitOptions? limit)
    {
        var registry = new InMemoryServerRegistry(TimeProvider.System);
        Seed(registry, servers, perGame);

        var masterOptions = new StaticMonitor<RadarOptions>(new RadarOptions());
        var catalog = new GameCatalog(masterOptions, new InMemoryGameListStore());
        var limiter = limit is null ? null : new ListRequestLimiter(limit);

        var quake3 = new Quake3MasterServer(registry, catalog, Options.Create(new Quake3Options { Port = 0, AuthorizePorts = [] }), masterOptions,
            TimeProvider.System, NullLogger<Quake3MasterServer>.Instance, limiter);
        var zandronum = new ZandronumMasterServer(registry, catalog,
            Options.Create(new DoomOptions { Zandronum = new() { Port = 0 }, Odamex = new() { Enabled = false } }),
            masterOptions, TimeProvider.System, NullLogger<ZandronumMasterServer>.Instance, limiter);

        await quake3.StartAsync(CancellationToken.None);
        await zandronum.StartAsync(CancellationToken.None);

        Console.WriteLine($"{ReadyPrefix} {quake3.LocalEndPoint!.Port} {zandronum.LocalEndPoint!.Port}");

        string? line;

        while ((line = await Console.In.ReadLineAsync()) is not null)
        {
            if (line != "stats")
                continue;

            var process = Process.GetCurrentProcess();
            Console.WriteLine($"{StatsPrefix} {process.TotalProcessorTime.TotalMilliseconds:F0} {GC.GetTotalAllocatedBytes(precise: true)} " +
                $"{GC.CollectionCount(0)} {GC.CollectionCount(1)} {GC.CollectionCount(2)} {process.WorkingSet64} {registry.Count}");
        }

        await quake3.StopAsync(CancellationToken.None);
        await zandronum.StopAsync(CancellationToken.None);
    }

    /// <summary>
    /// <paramref name="count"/> servers: <paramref name="perGame"/> each in quake3/openarena and
    /// zandronum (what the list requests ask for), the rest spread over other protocols and games.
    /// </summary>
    private static void Seed(InMemoryServerRegistry registry, int count, int perGame)
    {
        string[] protocols = ["gamespy", "halflife", "unreal2", "odamex", "cube", "idtech4", "darkstar", "torque"];
        var now = DateTimeOffset.UtcNow;

        for (var i = 0; i < count; i++)
        {
            var endPoint = new IPEndPoint(new IPAddress([10, (byte)(i >> 16), (byte)(i >> 8), (byte)i]), 27960 + i % 7);
            var (protocol, game) =
                i < perGame ? ("quake3", "openarena") :
                i < 2 * perGame ? ("zandronum", "zandronum") :
                (protocols[i % protocols.Length], $"game{i % 37}");

            registry.Upsert(GameServerRecord.Create(protocol, game, endPoint, (ServerSource)(i % 3), "origin", now, TimeSpan.FromHours(4),
                new Dictionary<string, string> { ["hostname"] = $"Server {i}", ["clients"] = (i % 9).ToString(), ["sv_maxclients"] = "8", ["protocol"] = "71" }));
        }
    }
}

/// <summary>The node's counters at one moment, as reported over stdin/stdout.</summary>
internal readonly record struct NodeStats(double CpuMs, long Allocated, int Gen0, int Gen1, int Gen2, long WorkingSet, int Records)
{
    public static NodeStats Parse(string line)
    {
        var p = line.Split(' ');
        return new(double.Parse(p[1]), long.Parse(p[2]), int.Parse(p[3]), int.Parse(p[4]), int.Parse(p[5]), long.Parse(p[6]), int.Parse(p[7]));
    }
}

/// <summary>Starts <see cref="NodeHost"/> as a child process and talks to it.</summary>
internal sealed class NodeProcess : IAsyncDisposable
{
    private readonly Process _process;

    public IPEndPoint Quake3 { get; }
    public IPEndPoint Zandronum { get; }

    private NodeProcess(Process process, int quake3, int zandronum)
    {
        _process = process;
        Quake3 = new IPEndPoint(IPAddress.Loopback, quake3);
        Zandronum = new IPEndPoint(IPAddress.Loopback, zandronum);
    }

    public static async Task<NodeProcess> StartAsync(int servers, int perGame, IEnumerable<string> extraArgs)
    {
        // Under "dotnet LoadTest.dll" the process is dotnet itself and needs the dll. The apphost doesn't.
        var self = Environment.ProcessPath!;
        var dll = typeof(NodeHost).Assembly.Location;
        var isDotnet = Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase);

        var info = new ProcessStartInfo(self)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };

        if (isDotnet)
            info.ArgumentList.Add(dll);

        foreach (var arg in new[] { "serve", "--servers", servers.ToString(), "--per-game", perGame.ToString() }.Concat(extraArgs))
            info.ArgumentList.Add(arg);

        var process = Process.Start(info)!;

        while (await process.StandardOutput.ReadLineAsync() is { } line)
        {
            if (!line.StartsWith(NodeHost.ReadyPrefix, StringComparison.Ordinal))
                continue;

            var ports = line.Split(' ');
            return new NodeProcess(process, int.Parse(ports[1]), int.Parse(ports[2]));
        }

        throw new InvalidOperationException("The node process exited before it was ready");
    }

    public async Task<NodeStats> StatsAsync()
    {
        await _process.StandardInput.WriteLineAsync("stats");
        await _process.StandardInput.FlushAsync();

        while (await _process.StandardOutput.ReadLineAsync() is { } line)
            if (line.StartsWith(NodeHost.StatsPrefix, StringComparison.Ordinal))
                return NodeStats.Parse(line);

        throw new InvalidOperationException("The node process exited");
    }

    public async ValueTask DisposeAsync()
    {
        _process.StandardInput.Close();

        if (!_process.WaitForExit(5000))
            _process.Kill();

        await Task.CompletedTask;
        _process.Dispose();
    }
}
