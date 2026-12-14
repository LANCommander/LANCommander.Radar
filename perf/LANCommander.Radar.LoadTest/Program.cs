using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.Doom;
using LANCommander.Radar.Protocols.Quake3;
using Microsoft.Extensions.Options;

// Load tests a node (Quake 3 and Zandronum masters over a seeded registry) running in a child
// process, over loopback. Three tests:
//
//   clients  Closed loop: N clients each send a request, wait for the whole answer, repeat.
//            Shows where throughput stops growing as clients are added.
//   rate     Open loop: requests go out on a fixed schedule whether or not earlier ones were
//            answered, and latency is counted from when each should have been sent, so
//            queueing and lost packets past saturation show up instead of being hidden.
//   mixed    A fixed population of game servers heartbeats on schedule while the number of
//            browsers asking for lists grows. Shows whether lists delay heartbeats.
//
// Options: --test clients|rate|mixed  --scenario q3-list|zandronum-list|q3-heartbeat (or a comma list)
//          --servers N (registry size)  --per-game N (servers per list)  --seconds N (per step)
//          --clients 1,4,16,...  --rates 1000,2000,...  --heartbeaters N  --interval seconds
//          --limit (list rate limiting on, as a node configured with the defaults below, but
//          with loopback not exempt)  --limit-per-address N/s  --limit-burst N  --limit-total N/s
//          --browser-addresses N (spread list clients over 127.0.0.2..N+1, so they look like N hosts)
if (args.Length > 0 && args[0] == "serve")
{
    var limit = args.Contains("--limit") ? LimitOptions() : null;
    await NodeHost.RunAsync(Arg("--servers", 10_000), Arg("--per-game", 500), limit);
    return;
}

var test = ArgString("--test", "clients");
var servers = Arg("--servers", 10_000);
var perGame = Arg("--per-game", 500);
var seconds = Arg("--seconds", 5);

Console.WriteLine($"Node: {servers:N0} servers in the registry, {perGame:N0} per list; {Environment.ProcessorCount} logical CPUs shared by node and load generator");
Console.WriteLine($"Each step runs {seconds}s after a 1s warm-up. Latency is the time to the whole answer; a request unanswered after 1s counts as lost.");

// The node gets the limit flags as given; it builds the same options from them.
var limitArgs = new List<string>();

if (args.Contains("--limit"))
{
    limitArgs.Add("--limit");

    foreach (var name in new[] { "--limit-per-address", "--limit-burst", "--limit-total" })
        if (ArgString(name, "") is { Length: > 0 } value)
            limitArgs.AddRange([name, value]);

    var l = LimitOptions();
    Console.WriteLine($"List rate limit: {l.PerAddressPerSecond}/s per address after a burst of {l.PerAddressBurst}, " +
        $"{l.TotalPerSecond}/s in total (burst {l.TotalBurst}); loopback not exempt");
}

var browserAddresses = Arg("--browser-addresses", 0);

if (browserAddresses > 0)
    Console.WriteLine($"List clients spread over {browserAddresses} loopback addresses (127.0.0.2 and up)");

Console.WriteLine();

await using var node = await NodeProcess.StartAsync(servers, perGame, limitArgs);

var scenarios = new Dictionary<string, Func<Socket, CancellationToken, Task<bool>>>
{
    ["q3-list"] = (s, ct) => Scenarios.Quake3ListAsync(s, node.Quake3, ct),
    ["zandronum-list"] = (s, ct) => Scenarios.ZandronumListAsync(s, node.Zandronum, ct),
    ["q3-heartbeat"] = (s, ct) => Scenarios.Quake3HeartbeatAsync(s, node.Quake3, ct),
};

var selected = ArgString("--scenario", test == "mixed" ? "q3-list" : "q3-list,zandronum-list,q3-heartbeat").Split(',');

switch (test)
{
    case "clients":
        foreach (var name in selected)
            await ClientSweepAsync(name, scenarios[name], Ints("--clients", [1, 4, 16, 64, 256, 1024]));
        break;

    case "rate":
        foreach (var name in selected)
            await RateSweepAsync(name, scenarios[name], Ints("--rates", [1000, 2000, 4000, 8000, 16000, 32000]));
        break;

    case "mixed":
        await MixedAsync(scenarios[selected[0]], selected[0], Arg("--heartbeaters", 2000), double.Parse(ArgString("--interval", "1")),
            Ints("--clients", [0, 1, 4, 16, 64, 256]));
        break;

    default:
        Console.WriteLine($"Unknown test {test}");
        break;
}

// ----- Tests -----

async Task ClientSweepAsync(string name, Func<Socket, CancellationToken, Task<bool>> op, int[] counts)
{
    Console.WriteLine($"{name}: closed loop");
    Console.WriteLine(Recorder.Header("clients"));

    foreach (var clients in counts)
    {
        var sockets = Sockets.Create(clients, browserAddresses);

        try
        {
            await ClosedLoopAsync(sockets, op, TimeSpan.FromSeconds(1), null);

            var recorder = new Recorder();
            var before = await node.StatsAsync();
            var watch = Stopwatch.StartNew();
            await ClosedLoopAsync(sockets, op, TimeSpan.FromSeconds(seconds), recorder);
            var after = await node.StatsAsync();

            Console.WriteLine(recorder.Row(clients.ToString("N0"), watch.Elapsed, before, after));
        }
        finally
        {
            Sockets.Dispose(sockets);
        }
    }

    Console.WriteLine();
}

async Task RateSweepAsync(string name, Func<Socket, CancellationToken, Task<bool>> op, int[] rates)
{
    Console.WriteLine($"{name}: open loop at a fixed rate (latency from the scheduled send time)");
    Console.WriteLine(Recorder.Header("offered/s"));

    foreach (var rate in rates)
    {
        await OpenLoopAsync(op, rate, TimeSpan.FromSeconds(1), null);

        var recorder = new Recorder();
        var before = await node.StatsAsync();
        var watch = Stopwatch.StartNew();
        await OpenLoopAsync(op, rate, TimeSpan.FromSeconds(seconds), recorder);
        var after = await node.StatsAsync();

        Console.WriteLine(recorder.Row(rate.ToString("N0"), watch.Elapsed, before, after));
    }

    Console.WriteLine();
}

async Task MixedAsync(Func<Socket, CancellationToken, Task<bool>> op, string name, int heartbeaters, double interval, int[] browserCounts)
{
    Console.WriteLine($"{name} browsers (closed loop) on the same socket as {heartbeaters:N0} servers heartbeating every {interval}s " +
        $"({heartbeaters / interval:N0}/s); heartbeat latency is heartbeat sent to challenge received");
    Console.WriteLine($"{"browsers",9} {"lists/s",9} {"list p50",9} {"list p99",9} {"list lost",9} | {"hb/s",7} {"hb p50",8} {"hb p99",8} {"hb max",8} {"hb lost",8} | {"node CPU",8}");

    var servers = Sockets.Create(heartbeaters);

    try
    {
        foreach (var browsers in browserCounts)
        {
            var sockets = Sockets.Create(browsers, browserAddresses);

            try
            {
                var lists = new Recorder();
                var heartbeats = new Recorder();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1 + seconds));
                var measureFrom = Stopwatch.GetTimestamp() + Stopwatch.Frequency;

                var before = default(NodeStats);
                var beforeTask = Task.Delay(1000).ContinueWith(async _ => before = await node.StatsAsync()).Unwrap();

                var heartbeating = HeartbeatScheduleAsync(servers, node.Quake3, interval, heartbeats, measureFrom, cts.Token);
                var browsing = browsers == 0 ? Task.CompletedTask : ClosedLoopUntilAsync(sockets, op, lists, measureFrom, cts.Token);

                await Task.WhenAll(heartbeating, browsing, beforeTask);
                var after = await node.StatsAsync();

                var cpu = (after.CpuMs - before.CpuMs) / 1000 / seconds;
                Console.WriteLine($"{browsers,9:N0} {lists.Count / (double)seconds,9:N0} {lists.P(0.5),9:N2} {lists.P(0.99),9:N2} {lists.LostPercent,8:N1}% | " +
                    $"{heartbeats.Count / (double)seconds,7:N0} {heartbeats.P(0.5),8:N2} {heartbeats.P(0.99),8:N2} {heartbeats.Max,8:N1} {heartbeats.LostPercent,7:N1}% | {cpu,7:N2}c");
            }
            finally
            {
                Sockets.Dispose(sockets);
            }
        }
    }
    finally
    {
        Sockets.Dispose(servers);
    }

    Console.WriteLine();
}

// ----- Load shapes -----

static async Task ClosedLoopAsync(Socket[] sockets, Func<Socket, CancellationToken, Task<bool>> op, TimeSpan duration, Recorder? recorder)
{
    using var cts = new CancellationTokenSource(duration);
    await ClosedLoopUntilAsync(sockets, op, recorder, 0, cts.Token);
}

static Task ClosedLoopUntilAsync(Socket[] sockets, Func<Socket, CancellationToken, Task<bool>> op, Recorder? recorder, long measureFrom, CancellationToken token) =>
    Task.WhenAll(sockets.Select(socket => Task.Run(async () =>
    {
        while (!token.IsCancellationRequested)
        {
            var start = Stopwatch.GetTimestamp();
            bool ok;

            try
            {
                ok = await op(socket, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }

            if (start >= measureFrom)
                recorder?.Add(start, ok);
        }
    })));

/// <summary>
/// Sends <paramref name="rate"/> requests a second on schedule, each on a free socket. A spinning
/// dispatcher keeps the schedule finer than the OS timer allows. Every request's latency counts
/// from its scheduled time, so a dispatcher or socket shortfall shows up as latency, not as a
/// quietly lower rate.
/// </summary>
static async Task OpenLoopAsync(Func<Socket, CancellationToken, Task<bool>> op, int rate, TimeSpan duration, Recorder? recorder)
{
    const int MaxSockets = 2048;
    var free = new ConcurrentBag<Socket>();
    var all = new ConcurrentBag<Socket>();
    using var slots = new SemaphoreSlim(MaxSockets);
    var pending = new ConcurrentDictionary<Task, byte>();
    using var cts = new CancellationTokenSource(duration + TimeSpan.FromSeconds(2));
    var start = Stopwatch.GetTimestamp();
    var total = (long)(rate * duration.TotalSeconds);

    await Task.Factory.StartNew(() =>
    {
        for (long sent = 0; sent < total;)
        {
            var due = Math.Min(total, (long)(Stopwatch.GetElapsedTime(start).TotalSeconds * rate));

            if (sent >= due)
            {
                Thread.Yield();
                continue;
            }

            for (; sent < due; sent++)
            {
                var scheduled = start + (long)(sent * (double)Stopwatch.Frequency / rate);

                var task = Task.Run(async () =>
                {
                    var ok = false;

                    try
                    {
                        // At most MaxSockets requests in flight. The rest wait, and that wait counts as latency.
                        await slots.WaitAsync(cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        recorder?.Add(scheduled, false);
                        return;
                    }

                    if (!free.TryTake(out var socket))
                    {
                        socket = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                        socket.ReceiveBufferSize = 1 << 20;
                        all.Add(socket);
                    }

                    try
                    {
                        ok = await op(socket, cts.Token);
                    }
                    catch (Exception ex) when (ex is OperationCanceledException or SocketException)
                    {
                    }
                    finally
                    {
                        recorder?.Add(scheduled, ok);
                        Sockets.Drain(socket);
                        free.Add(socket);
                        slots.Release();
                    }
                });

                pending[task] = 0;
                _ = task.ContinueWith(t => pending.TryRemove(t, out _));
            }
        }
    }, TaskCreationOptions.LongRunning);

    while (!pending.IsEmpty)
        await Task.WhenAll(pending.Keys);

    foreach (var socket in all)
        socket.Dispose();
}

/// <summary>Each server heartbeats every <paramref name="interval"/> seconds, staggered. Latency is timed from the send.</summary>
static Task HeartbeatScheduleAsync(Socket[] servers, IPEndPoint master, double interval, Recorder recorder, long measureFrom, CancellationToken token)
{
    var start = Stopwatch.GetTimestamp();
    var period = (long)(interval * Stopwatch.Frequency);

    return Task.WhenAll(servers.Select((socket, i) => Task.Run(async () =>
    {
        var next = start + period * i / servers.Length;

        while (!token.IsCancellationRequested)
        {
            var wait = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), next);

            if (wait > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(wait, token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            // Timed from the actual send: the OS timer wakes Task.Delay up to ~15 ms late on Windows.
            var sentAt = Stopwatch.GetTimestamp();
            bool ok;

            try
            {
                ok = await Scenarios.Quake3HeartbeatAsync(socket, master, token);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (next >= measureFrom)
                recorder.Add(sentAt, ok);

            next += period;
        }
    })));
}

int Arg(string name, int fallback) => int.TryParse(ArgString(name, ""), out var value) ? value : fallback;

ListRateLimitOptions LimitOptions()
{
    var defaults = new ListRateLimitOptions();

    return new ListRateLimitOptions
    {
        ExemptPrivateAddresses = false,
        PerAddressPerSecond = Arg("--limit-per-address", (int)defaults.PerAddressPerSecond),
        PerAddressBurst = Arg("--limit-burst", (int)defaults.PerAddressBurst),
        TotalPerSecond = Arg("--limit-total", (int)defaults.TotalPerSecond),
        TotalBurst = 2 * Arg("--limit-total", (int)defaults.TotalPerSecond),
    };
}

int[] Ints(string name, int[] fallback) => ArgString(name, "") is { Length: > 0 } list ? list.Split(',').Select(int.Parse).ToArray() : fallback;

string ArgString(string name, string fallback)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
}

/// <summary>Latencies (from a start timestamp to now) and losses, safe to add to from many threads.</summary>
internal sealed class Recorder
{
    private readonly List<double> _latencies = [];
    private double[]? _sorted;
    private int _lost;

    public int Count => _latencies.Count;

    public double LostPercent => _latencies.Count + _lost == 0 ? 0 : 100.0 * _lost / (_latencies.Count + _lost);

    public double Max => Sorted.Length == 0 ? 0 : Sorted[^1];

    private double[] Sorted => _sorted ??= [.. _latencies.Order()];

    public void Add(long start, bool ok)
    {
        var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;

        lock (_latencies)
        {
            if (ok)
                _latencies.Add(ms);
            else
                _lost++;
        }
    }

    public double P(double q) => Sorted.Length == 0 ? 0 : Sorted[Math.Min(Sorted.Length - 1, (int)(q * Sorted.Length))];

    public static string Header(string first) =>
        $"{first,10} {"done/s",9} {"p50 ms",8} {"p90 ms",8} {"p99 ms",8} {"p99.9",8} {"max ms",8} {"lost",7} | {"node CPU",8} {"alloc/req",10} {"GCs 0/1/2",10} {"MB",5}";

    public string Row(string first, TimeSpan elapsed, NodeStats before, NodeStats after)
    {
        var done = Count;
        var cpu = (after.CpuMs - before.CpuMs) / 1000 / elapsed.TotalSeconds;
        var alloc = done == 0 ? 0 : (after.Allocated - before.Allocated) / done;
        var gcs = $"{after.Gen0 - before.Gen0}/{after.Gen1 - before.Gen1}/{after.Gen2 - before.Gen2}";

        return $"{first,10} {done / elapsed.TotalSeconds,9:N0} {P(0.5),8:N2} {P(0.9),8:N2} {P(0.99),8:N2} {P(0.999),8:N2} {Max,8:N1} {LostPercent,6:N1}% | " +
            $"{cpu,7:N2}c {alloc,10:N0} {gcs,10} {after.WorkingSet / 1048576,5:N0}";
    }
}

internal static class Scenarios
{
    public static async Task<bool> Quake3ListAsync(Socket socket, IPEndPoint master, CancellationToken token)
    {
        await socket.SendToAsync(Quake3Protocol.Oob("getservers openarena 71 empty full"), SocketFlags.None, master, token);

        var buffer = new byte[2048];

        while (true)
        {
            if (await ReceiveAsync(socket, buffer, token) is not { } length)
                return false;

            if (!Quake3Protocol.TryReadOob(buffer.AsSpan(0, length), out var text) || !text.StartsWith("getserversResponse", StringComparison.Ordinal))
                continue;

            Quake3Protocol.ParseGetServersResponse(buffer.AsSpan(0, length), out var end);

            if (end)
                return true;
        }
    }

    public static async Task<bool> ZandronumListAsync(Socket socket, IPEndPoint master, CancellationToken token)
    {
        await socket.SendToAsync(ZandronumProtocol.BuildListRequest(), SocketFlags.None, master, token);

        var buffer = new byte[4096];
        var seen = new HashSet<int>();
        int? last = null;

        while (last is null || seen.Count <= last)
        {
            if (await ReceiveAsync(socket, buffer, token) is not { } length)
                return false;

            // A late packet from a request that timed out.
            if (ZandronumProtocol.ParseListPart(buffer.AsSpan(0, length), out _) is not { } part)
                continue;

            seen.Add(part.Number);

            if (part.IsLast)
                last = part.Number;
        }

        return true;
    }

    /// <summary>A game server's heartbeat: send it, get the challenge, answer it.</summary>
    public static async Task<bool> Quake3HeartbeatAsync(Socket socket, IPEndPoint master, CancellationToken token)
    {
        await socket.SendToAsync(Quake3Protocol.Oob("heartbeat DarkPlaces\n"), SocketFlags.None, master, token);

        var buffer = new byte[2048];
        string? text = null;

        while (text is null)
        {
            if (await ReceiveAsync(socket, buffer, token) is not { } length)
                return false;

            if (Quake3Protocol.TryReadOob(buffer.AsSpan(0, length), out var reply) && reply.StartsWith("getinfo ", StringComparison.Ordinal))
                text = reply;
        }

        var challenge = text["getinfo ".Length..].Trim();
        await socket.SendToAsync(Quake3Protocol.Oob(
            $"infoResponse\n\\gamename\\loadtest\\protocol\\71\\clients\\3\\sv_maxclients\\16\\hostname\\load test\\mapname\\oa_dm1\\challenge\\{challenge}"),
            SocketFlags.None, master, token);

        return true;
    }

    private static async Task<int?> ReceiveAsync(Socket socket, byte[] buffer, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(1));

        try
        {
            var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), timeout.Token);
            return result.ReceivedBytes;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return null;
        }
    }
}

internal static class Sockets
{
    /// <summary>
    /// <paramref name="count"/> sockets on 127.0.0.1, or spread over 127.0.0.2 and up when
    /// <paramref name="addresses"/> is set, so a limiter sees that many hosts.
    /// </summary>
    public static Socket[] Create(int count, int addresses = 0) =>
        Enumerable.Range(0, count).Select(i =>
        {
            var host = addresses <= 0 ? IPAddress.Loopback : new IPAddress([127, 0, (byte)((i % addresses + 2) >> 8), (byte)(i % addresses + 2)]);
            var socket = UdpSockets.Bind(new IPEndPoint(host, 0));
            // Room for a whole answer even when the client is slow to read it.
            socket.ReceiveBufferSize = 1 << 20;
            return socket;
        }).ToArray();

    /// <summary>Drops anything left over from a request that timed out.</summary>
    public static void Drain(Socket socket)
    {
        var scratch = new byte[65536];

        while (socket.Available > 0)
            socket.Receive(scratch);
    }

    public static void Dispose(IEnumerable<Socket> sockets)
    {
        foreach (var socket in sockets)
            socket.Dispose();
    }
}

internal sealed class StaticMonitor<T>(T value) : IOptionsMonitor<T>
{
    public T CurrentValue { get; } = value;
    public T Get(string? name) => CurrentValue;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
}
