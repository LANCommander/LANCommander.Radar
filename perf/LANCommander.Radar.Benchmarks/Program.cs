using System.Net;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.Doom;
using LANCommander.Radar.Protocols.Quake3;

BenchmarkSwitcher.FromAssembly(typeof(RegistryBenchmarks).Assembly).Run(args);

/// <summary>Builds registries shaped like a busy node: many protocols and games, one of them large.</summary>
public static class Seed
{
    public static readonly string[] Protocols = ["gamespy", "quake3", "halflife", "unreal2", "zandronum", "odamex", "cube", "idtech4", "darkstar", "torque"];

    public static IPEndPoint EndPoint(int i) => new(new IPAddress([10, (byte)(i >> 16), (byte)(i >> 8), (byte)i]), 27960 + i % 7);

    /// <summary>
    /// <paramref name="count"/> servers: a tenth are quake3/openarena (the game a list request asks
    /// for), the rest spread over other protocols and games.
    /// </summary>
    public static InMemoryServerRegistry Registry(int count)
    {
        var registry = new InMemoryServerRegistry(TimeProvider.System);
        var now = DateTimeOffset.UtcNow;

        for (var i = 0; i < count; i++)
        {
            var (protocol, game) = i % 10 == 0
                ? ("quake3", "openarena")
                : (Protocols[i % Protocols.Length], $"game{i % 37}");

            registry.Upsert(GameServerRecord.Create(protocol, game, EndPoint(i), (ServerSource)(i % 3), "origin", now, TimeSpan.FromHours(1),
                new Dictionary<string, string> { ["hostname"] = $"Server {i}", ["clients"] = (i % 9).ToString(), ["sv_maxclients"] = "8", ["protocol"] = "71" }));
        }

        return registry;
    }
}

[MemoryDiagnoser]
public class RegistryBenchmarks
{
    private InMemoryServerRegistry _registry = null!;
    private GameServerRecord _refresh = null!;
    private ServerKey _key;

    [Params(1_000, 10_000, 100_000)]
    public int Servers;

    [GlobalSetup]
    public void Setup()
    {
        _registry = Seed.Registry(Servers);
        _refresh = GameServerRecord.Create("quake3", "openarena", Seed.EndPoint(0), ServerSource.Local, null, DateTimeOffset.UtcNow, TimeSpan.FromHours(1),
            new Dictionary<string, string> { ["hostname"] = "refreshed" });
        _key = _refresh.Key;
    }

    /// <summary>What every list request does: the live servers of one game.</summary>
    [Benchmark]
    public int QueryOneGame() => _registry.Query("quake3", "openarena").Count;

    /// <summary>What the UI, federation and query service do.</summary>
    [Benchmark]
    public int QueryAll() => _registry.Query().Count;

    [Benchmark]
    public int QueryBySource() => _registry.Query(source: ServerSource.Upstream).Count;

    /// <summary>What every heartbeat does.</summary>
    [Benchmark]
    public bool TryGet() => _registry.TryGet(_key, out _);

    [Benchmark]
    public bool UpsertRefresh() => _registry.Upsert(_refresh);
}

[MemoryDiagnoser]
public class ListBenchmarks
{
    private List<IPEndPoint> _servers = null!;

    [Params(100, 1_000, 5_000)]
    public int Servers;

    [GlobalSetup]
    public void Setup() => _servers = Enumerable.Range(0, Servers).Select(Seed.EndPoint).ToList();

    [Benchmark]
    public int Quake3GetServersResponse() => Quake3Protocol.BuildGetServersResponse(_servers).Count;

    [Benchmark]
    public int ZandronumList() => ZandronumProtocol.BuildList(_servers).Count;

    [Benchmark]
    public int OdamexList() => OdamexProtocol.BuildList(_servers).Length;
}

[MemoryDiagnoser]
public class CodecBenchmarks
{
    // A live Zandronum server's reply (see DoomTests).
    private static readonly byte[] Packet = Convert.FromHexString(
        "065313F1126EDD0285596D996CE96A6E9CFCE961DDF3D73CD9F5D7E3A390F2955FA4C61CF1B896AEC996AEC9AEE5C6488BBB569B9B6ED818" +
        "F7A7D699F25037CE9744FE8B14AE481B46356E8E6A1BDF38F5172947E3F81A2345E286CBD178D4A8B563858B13C9E49F3A761491B8050F8E" +
        "CB8F8FD5B63152A48D1B5AA636DD28A953A764EAA0309224292BE7888D9116376D6C8A94F84BD29E2678E3EF28A4144192F63489F36CAE35" +
        "1B496924694F9338B1A7379DF62BFE92B4A7C1D514A94819D44792F63489C7B48AD4E889CD8E5A6B6E0C5248456A140F49DAD300");

    private byte[] _plain = null!;
    private int _time;

    [GlobalSetup]
    public void Setup()
    {
        _plain = ZandronumHuffman.Decode(Packet);
        _time = BitConverter.ToInt32(_plain, 4);
    }

    [Benchmark]
    public int HuffmanDecode() => ZandronumHuffman.Decode(Packet).Length;

    [Benchmark]
    public int HuffmanEncode() => ZandronumHuffman.Encode(_plain).Length;

    [Benchmark]
    public int ZandronumParseInfo() => ZandronumProtocol.ParseInfo(Packet, _time)!.Players.Count;
}
