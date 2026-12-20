using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.HydroThunder;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static LANCommander.Radar.Protocols.HydroThunder.HydroThunderProtocol;

namespace LANCommander.Radar.Tests;

/// <summary>
/// Plays one lobby session against the real <c>htmaster</c> and against the node, and checks that
/// every client receives the same packets from both, once the random parts (lobby ids, tokens,
/// salts) are replaced by placeholders. Runs only when <c>HTMASTER</c> names an htmaster
/// executable, built from LANCommander/HydroThunderOnline (<c>port/server</c>).
/// </summary>
public class HydroThunderConformanceTests
{
    private static readonly string? HtMaster = Environment.GetEnvironmentVariable("HTMASTER");

    [Fact]
    public async Task NodeAnswers_ExactlyAsHtmasterDoes()
    {
        if (string.IsNullOrEmpty(HtMaster) || !File.Exists(HtMaster))
            return; // nothing to compare against

        var port = FreeUdpPort();
        using var process = Process.Start(new ProcessStartInfo(HtMaster, $"--port {port}") { RedirectStandardOutput = true, UseShellExecute = false })!;

        try
        {
            await Task.Delay(500);
            var reference = await PlayAsync(new IPEndPoint(IPAddress.Loopback, port));

            var node = new HydroThunderMaster(Options.Create(new HydroThunderOptions { Port = 0 }), [],
                TimeProvider.System, NullLogger<HydroThunderMaster>.Instance);
            await node.StartAsync(CancellationToken.None);

            try
            {
                var ours = await PlayAsync(new IPEndPoint(IPAddress.Loopback, node.LocalEndPoint!.Port));

                // Every step answered by someone: a silent master would compare equal to nothing.
                Assert.True(reference.Count >= 30, $"htmaster sent only {reference.Count} packets");
                Assert.Equal(reference.Count, ours.Count);

                for (var i = 0; i < reference.Count; i++)
                    Assert.Equal(reference[i], ours[i]);
            }
            finally
            {
                await node.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            process.Kill();
        }
    }

    private static int FreeUdpPort()
    {
        using var socket = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    /// <summary>The session, step by step: what each client received after each step, normalized.</summary>
    private static async Task<List<string>> PlayAsync(IPEndPoint master)
    {
        using var a = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var b = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var c = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var clients = new[] { ("A", a), ("B", b), ("C", c) };
        var placeholders = new Dictionary<string, string>();
        var transcript = new List<string>();
        var verifier = Verifier("hunter2");
        string lobby = "", tokenA = "", tokenB = "", salt = "";

        async Task<List<string>> StepAsync(string name, Socket from, byte[] packet)
        {
            await from.SendToAsync(packet, SocketFlags.None, master);
            await Task.Delay(150);

            var received = new List<string>();

            foreach (var (who, socket) in clients)
            {
                while (socket.Available > 0)
                {
                    var buffer = new byte[4096];
                    var n = socket.ReceiveFrom(buffer, ref Unsafe.Any);
                    var text = Describe(buffer.AsSpan(0, n));
                    received.Add($"{who} <- {text}");
                }
            }

            foreach (var line in received)
                transcript.Add($"[{name}] {line}");

            return received;
        }

        string Normalize(string text)
        {
            foreach (var (value, placeholder) in placeholders.OrderByDescending(p => p.Key.Length))
                text = text.Replace(value, placeholder);

            return text;
        }

        string Info(List<string> received, string who, string command, string key)
        {
            var line = received.First(r => r.StartsWith($"{who} <- {command}"));
            return InfoGet(line[(line.IndexOf('\n') + 1)..], key)!;
        }

        var created = await StepAsync("create", a, Oob($"createLobby 0000beef\n\\hostname\\CONFORM\\sv_maxclients\\3\\delay\\2\\auto\\1\\verifier\\{verifier}\\protocol\\1\\name\\ALICE\\gopts\\1,1,0,0"));
        lobby = Info(created, "A", "createResponse", "lobby");
        tokenA = Info(created, "A", "createResponse", "token");
        placeholders[lobby] = "<LOBBY>";
        placeholders[tokenA] = "<TOKEN-A>";
        placeholders[Hex(uint.Parse(lobby))] = "<LOBBY-BYTES>";

        await StepAsync("create again", a, Oob("createLobby 0000beef\n\\protocol\\1"));
        await StepAsync("info list", b, Oob("getserversInfo 1 c0ffee00\n\\host\\example"));
        await StepAsync("id list", b, Oob("getservers HydroThunder 1 full empty"));
        await StepAsync("id list, not empty, not full", b, Oob("getservers HydroThunder 1"));
        await StepAsync("getinfo", b, Oob($"getinfo chal {lobby}"));
        await StepAsync("getinfo lan", b, Oob("getinfo chal"));

        var challenge = await StepAsync("join", b, Oob($"join {lobby} 0000cafe"));
        salt = challenge.Single().Split(' ')[^1];
        placeholders[salt] = "<SALT>";

        await StepAsync("join wrong", b, Oob($"join {lobby} 0000cafe {Proof(salt, Verifier("nope"))}\n\\name\\BOB\\protocol\\1"));
        var joined = await StepAsync("join right", b, Oob($"join {lobby} 0000cafe {Proof(salt, verifier)}\n\\name\\BOB\\protocol\\1"));
        tokenB = Info(joined, "B", "joinResponse", "token");
        placeholders[tokenB] = "<TOKEN-B>";

        await StepAsync("join repeat", b, Oob($"join {lobby} 0000cafe {Proof(salt, verifier)}\n\\name\\BOB\\protocol\\1"));
        await StepAsync("join closed", c, Oob("join 1 00000001"));
        await StepAsync("keepalive", a, Oob($"keepalive {tokenA} 1"));
        await StepAsync("rename", a, Oob($"keepalive {tokenA} 2\n\\name\\ALI"));
        await StepAsync("say", a, Oob($"say {tokenA} 1\n\\text\\hi \"there\";"));
        await StepAsync("say resend", a, Oob($"say {tokenA} 1\n\\text\\hi"));
        await StepAsync("getchat", b, Oob($"getchat {tokenB} 0"));
        await StepAsync("start, not owner", b, Oob($"startGame {tokenB} 1"));
        await StepAsync("start", a, Oob($"startGame {tokenA} 1"));
        await StepAsync("start repeat", a, Oob($"startGame {tokenA} 1"));
        await StepAsync("relay all", a, Envelope(Convert.ToUInt32(tokenA, 16), DestinationAll, "LINK"u8, unit: 5));
        await StepAsync("relay one", b, Envelope(Convert.ToUInt32(tokenB, 16), 0, "BACK"u8));
        await StepAsync("relay stranger", c, Envelope(Convert.ToUInt32(tokenB, 16), 0, "EVIL"u8));
        await StepAsync("getmembers", b, Oob($"getmembers {tokenB}"));
        await StepAsync("bad token", c, Oob("keepalive 0000f00d 1"));
        await StepAsync("wrong protocol", c, Oob("createLobby 00000002\n\\protocol\\2"));
        await StepAsync("leave", a, Oob($"leave {tokenA}"));
        await StepAsync("members after", b, Oob($"getmembers {tokenB}"));
        await StepAsync("last leaves", b, Oob($"leave {tokenB}"));
        await StepAsync("empty list", c, Oob("getserversInfo 1 c0ffee01"));

        return transcript.Select(Normalize).ToList();
    }

    private static string Hex(uint value) => $"{value >> 24:x2}{(value >> 16) & 0xff:x2}{(value >> 8) & 0xff:x2}{value & 0xff:x2}";

    /// <summary>Text for out-of-band packets, with any binary as hex; envelopes as their fields.</summary>
    private static string Describe(ReadOnlySpan<byte> packet)
    {
        if (IsEnvelope(packet))
            return $"envelope unit={packet[5]} token={BitConverter.ToUInt32(packet[12..])} dest={packet[16]} payload={System.Text.Encoding.Latin1.GetString(packet[EnvelopeSize..])}";

        // Lobby ids inside getserversResponse are binary: show its records as hex, so they can be replaced.
        const string list = "getserversResponse";

        if (packet[4..].StartsWith(System.Text.Encoding.Latin1.GetBytes(list)))
            return $"{list} {Convert.ToHexStringLower(packet[(4 + list.Length)..])}";

        var text = new StringBuilder();

        foreach (var b in packet[4..])
            text.Append(b is >= 0x20 and < 0x7f or (byte)'\n' ? ((char)b).ToString() : $"<{b:x2}>");

        return text.ToString();
    }

    private static class Unsafe
    {
        public static EndPoint Any = new IPEndPoint(IPAddress.Any, 0);
    }
}
