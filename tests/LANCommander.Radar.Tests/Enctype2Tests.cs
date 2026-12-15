using System.Net;
using System.Text;
using LANCommander.Radar.Protocols.GameSpy;

namespace LANCommander.Radar.Tests;

public class Enctype2Tests
{
    /// <summary>Captured from a real Battlefield 1942 1.61 client.</summary>
    private const string Bf1942Request =
        "\\gamename\\bfield1942\\gamever\\2\\location\\0\\validate\\WYug92wX\\enctype\\2\\final\\\\queryid\\1.1\\\\list\\cmp\\gamename\\bfield1942\\final\\";

    [Fact]
    public void Parse_HandlesBf1942MessageBoundaries()
    {
        var pairs = GameSpyText.Parse(Bf1942Request);

        Assert.Equal("2", pairs.Get("enctype"));
        Assert.Equal("1.1", pairs.Get("queryid"));

        var list = pairs.FindIndex(p => p.Key == "list");
        Assert.True(list > 0);
        Assert.Equal("cmp", pairs[list].Value);
        Assert.Equal(new KeyValuePair<string, string>("gamename", "bfield1942"), pairs[list + 1]);
        Assert.Equal("final", pairs[^1].Key);
    }

    [Fact]
    public void Cipher_IsItsOwnInverse_AndStreamsAcrossCalls()
    {
        var key = Encoding.ASCII.GetBytes("0123456789abc");
        var plain = Enumerable.Range(0, 500).Select(i => (byte)i).ToArray();

        // Split at odd sizes to cross the 63-byte block boundary mid-call.
        var data = plain.ToArray();
        var cipher = new CEngineCipher(key);
        cipher.Apply(data.AsSpan(0, 7));
        cipher.Apply(data.AsSpan(7, 100));
        cipher.Apply(data.AsSpan(107));

        var oneShot = plain.ToArray();
        new CEngineCipher(key).Apply(oneShot);
        Assert.Equal(oneShot, data);
        Assert.NotEqual(plain, data);

        new CEngineCipher(key).Apply(data);
        Assert.Equal(plain, data);
    }

    [Fact]
    public void Cipher_KeystreamDependsOnKey()
    {
        var a = new byte[64];
        var b = new byte[64];
        new CEngineCipher("0123456789abc"u8).Apply(a);
        new CEngineCipher("0123456789abd"u8).Apply(b);

        Assert.NotEqual(a, b);
    }

    [Fact]
    public void Header_MasksKeyWithSecret_AndClientRecoversIt()
    {
        var (header, _) = CEngineCipher.CreateServerSide("HpWx9z");

        Assert.Equal(14, header.Length);
        Assert.Equal(13, header[0] ^ 0xEC);

        // A client with the right key reads the list. One with the wrong key gets garbage.
        IPEndPoint[] servers = [IPEndPoint.Parse("10.0.1.192:23000")];
        var response = GameSpyListServer.EncryptEnctype2(GameSpyListServer.BuildListResponse(servers, compressed: true), "HpWx9z");

        var body = response[14..];
        CEngineCipher.FromHeader(response, "HpWx9z").Apply(body);
        Assert.Equal(servers, GameSpyUpstreamClient.ParseListResponse(body));

        var wrong = response[14..];
        CEngineCipher.FromHeader(response, "XXXXXX").Apply(wrong);
        Assert.False(wrong.AsSpan().EndsWith("\\final\\"u8));
    }
    [Fact]
    public void UpstreamClient_DecryptsUnrequestedEnctype2List_AndPassesPlainListsThrough()
    {
        // master.bf1942.org encrypts its list reply even when the request has no \enctype\2.
        IPEndPoint[] servers = [IPEndPoint.Parse("51.81.48.224:23000"), IPEndPoint.Parse("10.0.1.192:23000")];
        var plain = GameSpyListServer.BuildListResponse(servers, compressed: true);
        var encrypted = GameSpyListServer.EncryptEnctype2(plain, "HpWx9z");

        Assert.Equal(servers, GameSpyUpstreamClient.ParseListResponse(GameSpyUpstreamClient.Decrypt(encrypted, "HpWx9z")));
        Assert.Equal(plain, GameSpyUpstreamClient.Decrypt(plain, "HpWx9z"));

        // The live master also sends 12-byte keys.
        byte[] header = [12 ^ 0xEC, .. "HpWx9z"u8, 1, 2, 3, 4, 5, 6];
        var body = plain.ToArray();
        CEngineCipher.FromHeader(header, "HpWx9z").Apply(body);
        Assert.Equal(servers, GameSpyUpstreamClient.ParseListResponse(GameSpyUpstreamClient.Decrypt([.. header, .. body], "HpWx9z")));

        var text = GameSpyListServer.BuildListResponse(servers, compressed: false);
        Assert.Equal(text, GameSpyUpstreamClient.Decrypt(text, "HpWx9z"));
    }
}
