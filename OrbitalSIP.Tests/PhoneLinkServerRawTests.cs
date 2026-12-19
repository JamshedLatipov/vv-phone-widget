using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using OrbitalSIP.Services.PhoneLink;
using Xunit;

namespace OrbitalSIP.Tests;

/// <summary>
/// A raw TCP client with hand-built WebSocket frames: ClientWebSocket always masks, never fragments
/// and never tears a frame in two, so none of the cases below can be produced through it.
/// </summary>
public sealed class RawClient : IDisposable
{
    public readonly TcpClient Tcp = new();
    private NetworkStream _s = null!;

    public static async Task<RawClient> ConnectAsync(int port, string origin = Harness.Origin, int? receiveBuffer = null)
    {
        var c = new RawClient();
        if (receiveBuffer is { } rb) c.Tcp.ReceiveBufferSize = rb;   // before connect: a tiny window makes a non-reading client block the sender at once
        await c.Tcp.ConnectAsync("127.0.0.1", port);
        c._s = c.Tcp.GetStream();
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        var req = $"GET /phone-link HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nOrigin: {origin}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                  $"Sec-WebSocket-Version: 13\r\nSec-WebSocket-Key: {key}\r\nSec-WebSocket-Protocol: {PhoneLinkConstants.Subprotocol}\r\n\r\n";
        await c._s.WriteAsync(Encoding.ASCII.GetBytes(req));
        var head = await c.ReadHeadAsync();
        Assert.StartsWith("HTTP/1.1 101", head);
        return c;
    }

    public static async Task<RawClient> AuthenticatedAsync(int port, string token = Harness.Token, int? receiveBuffer = null)
    {
        var c = await ConnectAsync(port, receiveBuffer: receiveBuffer);
        await c.ReadTextAsync();                                  // hello
        await c.SendFrameAsync(0x1, true, true, Encoding.UTF8.GetBytes(Harness.AuthJson(token)));
        Assert.Contains("auth_ok", await c.ReadTextAsync());
        Assert.Contains("\"state\"", await c.ReadTextAsync());
        return c;
    }

    public async Task<string> ReadHeadAsync()
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        using var cts = new CancellationTokenSource(4000);
        while (!sb.ToString().EndsWith("\r\n\r\n"))
        {
            var n = await _s.ReadAsync(one, cts.Token);
            if (n == 0) break;
            sb.Append((char)one[0]);
        }
        return sb.ToString();
    }

    /// <summary>Builds one frame; masked clients XOR the payload with a random key. <paramref name="splitAt"/> writes the frame in two TCP writes with a pause.</summary>
    public async Task SendFrameAsync(int opcode, bool fin, bool masked, byte[] payload, int? splitAt = null, long? declaredLength = null)
    {
        var ms = new MemoryStream();
        ms.WriteByte((byte)((fin ? 0x80 : 0) | opcode));
        var len = declaredLength ?? payload.Length;
        var maskBit = masked ? 0x80L : 0L;
        if (len < 126) ms.WriteByte((byte)(maskBit | len));
        else if (len <= ushort.MaxValue) { ms.WriteByte((byte)(maskBit | 126)); ms.WriteByte((byte)(len >> 8)); ms.WriteByte((byte)len); }
        else { ms.WriteByte((byte)(maskBit | 127)); for (var i = 7; i >= 0; i--) ms.WriteByte((byte)(len >> (8 * i))); }
        var body = payload;
        if (masked)
        {
            var key = RandomNumberGenerator.GetBytes(4);
            ms.Write(key);
            body = payload.Select((b, i) => (byte)(b ^ key[i % 4])).ToArray();
        }
        ms.Write(body);
        var bytes = ms.ToArray();
        if (splitAt is { } at)
        {
            await _s.WriteAsync(bytes.AsMemory(0, at)); await _s.FlushAsync();
            await Task.Delay(50);
            await _s.WriteAsync(bytes.AsMemory(at)); await _s.FlushAsync();
        }
        else { await _s.WriteAsync(bytes); await _s.FlushAsync(); }
    }

    /// <summary>Reads one server frame: (opcode, payload); null on EOF/reset.</summary>
    public async Task<(int Opcode, byte[] Payload)?> ReadFrameAsync(int timeoutMs = 4000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            var h = new byte[2];
            if (!await FillAsync(h, cts.Token)) return null;
            var opcode = h[0] & 0x0F;
            long len = h[1] & 0x7F;
            if (len == 126) { var e = new byte[2]; if (!await FillAsync(e, cts.Token)) return null; len = (e[0] << 8) | e[1]; }
            else if (len == 127) { var e = new byte[8]; if (!await FillAsync(e, cts.Token)) return null; len = 0; foreach (var b in e) len = (len << 8) | b; }
            var payload = new byte[len];
            if (!await FillAsync(payload, cts.Token)) return null;
            return (opcode, payload);
        }
        catch (IOException) { return null; }
        catch (SocketException) { return null; }
        catch (ObjectDisposedException) { return null; }
    }

    private async Task<bool> FillAsync(byte[] buf, CancellationToken ct)
    {
        var got = 0;
        while (got < buf.Length)
        {
            var n = await _s.ReadAsync(buf.AsMemory(got), ct);
            if (n == 0) return false;
            got += n;
        }
        return true;
    }

    public async Task<string> ReadTextAsync()
    {
        var f = await ReadFrameAsync();
        Assert.True(f is { Opcode: 1 }, f is null ? "connection closed" : $"opcode {f.Value.Opcode}");
        return Encoding.UTF8.GetString(f!.Value.Payload);
    }

    /// <summary>Reads until a close frame or EOF; returns the close code, or null for EOF without one.</summary>
    public async Task<int?> ReadUntilCloseAsync(int timeoutMs = 4000)
    {
        var end = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < end)
        {
            var f = await ReadFrameAsync(Math.Max(100, (int)(end - Environment.TickCount64)));
            if (f is null) return null;
            if (f.Value.Opcode == 8) return f.Value.Payload.Length >= 2 ? (f.Value.Payload[0] << 8) | f.Value.Payload[1] : 1005;
        }
        throw new TimeoutException("no close within the time limit");
    }

    public void Dispose() => Tcp.Dispose();
}

public class PhoneLinkServerRawTests
{
    private static string AuthJson(int tokenChars)
    {
        var seg = new string('a', tokenChars / 3);
        return Harness.AuthJson($"{seg}.{seg}.{seg}");
    }

    // 23
    [Theory]
    [InlineData(3)]       // inside the frame header
    [InlineData(10)]      // right after the header
    [InlineData(1500)]    // in the payload
    public async Task Auth_frame_torn_into_two_tcp_packets_is_accepted_not_1009(int splitAt)
    {
        await using var h = Harness.Start();
        using var c = await RawClient.ConnectAsync(h.Port);
        await c.ReadTextAsync();
        var json = Encoding.UTF8.GetBytes(AuthJson(3900));
        Assert.InRange(json.Length, 3900, 4100);
        await c.SendFrameAsync(0x1, true, true, json, splitAt: splitAt);
        Assert.Contains("auth_ok", await c.ReadTextAsync());
        Assert.Equal(1, h.Verifier.Calls);
    }

    // 24
    [Fact]
    public async Task Auth_frame_in_three_fragments_is_accepted()
    {
        await using var h = Harness.Start();
        using var c = await RawClient.ConnectAsync(h.Port);
        await c.ReadTextAsync();
        var json = Encoding.UTF8.GetBytes(AuthJson(3900));
        var third = json.Length / 3;
        await c.SendFrameAsync(0x1, false, true, json[..third]);
        await c.SendFrameAsync(0x0, false, true, json[third..(2 * third)]);
        await c.SendFrameAsync(0x0, true, true, json[(2 * third)..]);
        Assert.Contains("auth_ok", await c.ReadTextAsync());
    }

    // 25
    [Fact]
    public async Task Exactly_8192_bytes_in_one_frame_is_accepted_and_8193_closes_1009()
    {
        await using var h = Harness.Start();
        using var c = await RawClient.AuthenticatedAsync(h.Port);
        static byte[] Ping(int size)
        {
            const string head = "{\"v\":1,\"type\":\"ping\",\"t\":1,\"pad\":\"";
            return Encoding.ASCII.GetBytes(head + new string('a', size - head.Length - 2) + "\"}");
        }
        await c.SendFrameAsync(0x1, true, true, Ping(8192));
        Assert.Contains("pong", await c.ReadTextAsync());
        await c.SendFrameAsync(0x1, true, true, Ping(8193));
        Assert.Equal(1009, await c.ReadUntilCloseAsync());
    }

    // 26
    /// <summary>
    /// The plan expected the built-in ManagedWebSocket to refuse a client frame without a mask (RFC 6455 5.1). It does not:
    /// .NET 8 accepts it. Browsers always mask, a non-browser client gains nothing from skipping it (Host, Origin and the
    /// CRM token are checked regardless), so the server does not parse frames itself to enforce it. This test pins the
    /// framework behaviour so a change in it is noticed; it is not a promise of the protocol.
    /// </summary>
    [Fact]
    public async Task Unmasked_client_frame__framework_accepts_it_and_every_other_check_still_applies()
    {
        await using var h = Harness.Start();
        using var c = await RawClient.ConnectAsync(h.Port);
        await c.ReadTextAsync();
        await c.SendFrameAsync(0x1, true, false, Encoding.UTF8.GetBytes(Harness.AuthJson("not-a-token")));
        Assert.Contains("auth_failed", await c.ReadTextAsync());     // the token-shape check still refused it
        Assert.Equal(0, h.Verifier.Calls);
        Assert.Equal(0, h.Sink.Count);
    }

    // 27
    [Fact]
    public async Task Declared_gigabyte_frame_is_cut_off_without_allocating_it()
    {
        await using var h = Harness.Start(o => o with { AuthTimeout = TimeSpan.FromMilliseconds(500) });
        var before = GC.GetTotalMemory(true);

        using (var empty = await RawClient.ConnectAsync(h.Port))               // header only: the auth timeout ends it
        {
            await empty.ReadTextAsync();
            await empty.SendFrameAsync(0x1, true, true, Array.Empty<byte>(), declaredLength: 1L << 30);
            var code = await empty.ReadUntilCloseAsync(3000);
            Assert.True(code is null or 4003 or 1009, $"close={code}");
        }
        using (var some = await RawClient.ConnectAsync(h.Port))                // header + 9000 bytes: over the frame limit
        {
            await some.ReadTextAsync();
            await some.SendFrameAsync(0x1, true, true, new byte[9000], declaredLength: 1L << 30);
            var code = await some.ReadUntilCloseAsync(3000);
            Assert.True(code is null or 1009, $"close={code}");
        }
        Assert.True(GC.GetTotalMemory(true) - before < 50L * 1024 * 1024, "memory grew by more than 50 MB");
    }

    // 28
    [Fact]
    public async Task Flood_of_ws_pings_does_not_hurt_the_server_or_other_tabs()
    {
        await using var h = Harness.Start(o => o with { IdleTimeout = TimeSpan.FromSeconds(1), AuthTimeout = TimeSpan.FromSeconds(1) });
        using var flooder = await RawClient.AuthenticatedAsync(h.Port);
        for (var i = 0; i < 1000; i++) await flooder.SendFrameAsync(0x9, true, true, Array.Empty<byte>());

        using var other = await h.AuthenticatedAsync();
        await Harness.SendAsync(other, """{"v":1,"type":"ping","t":7}""");
        Assert.Equal(7, (await Harness.RecvFrameAsync<PongFrame>(other)).T);
        // the flooder sent no data message, so the idle limit ends it
        var closed = await Task.WhenAny(Task.Run(() => flooder.ReadUntilCloseAsync(6000)), Task.Delay(6000));
        Assert.True(closed is Task<int?>, "the flooding connection was never closed");
    }

    // 29
    [Fact]
    public async Task Garbage_instead_of_a_handshake_gets_400_and_a_head_with_a_tail_gets_400()
    {
        await using var h = Harness.Start();
        using (var c = new TcpClient())
        {
            await c.ConnectAsync("127.0.0.1", h.Port);
            var junk = RandomNumberGenerator.GetBytes(2048);
            for (var i = 0; i < junk.Length; i++) junk[i] |= 0x80;           // non-ASCII all through
            var s = c.GetStream();
            await s.WriteAsync(junk.Concat(Encoding.ASCII.GetBytes("\r\n\r\n")).ToArray());
            Assert.StartsWith("HTTP/1.1 400", await ReadAllAsync(s));
        }
        using (var c = new TcpClient())
        {
            await c.ConnectAsync("127.0.0.1", h.Port);
            var req = $"GET /phone-link HTTP/1.1\r\nHost: 127.0.0.1:{h.Port}\r\nOrigin: {Harness.Origin}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                      $"Sec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Protocol: {PhoneLinkConstants.Subprotocol}\r\n\r\nx";
            var s = c.GetStream();
            await s.WriteAsync(Encoding.ASCII.GetBytes(req));
            Assert.StartsWith("HTTP/1.1 400", await ReadAllAsync(s));
        }
        await using var slow = Harness.Start(o => o with { HeadTimeout = TimeSpan.FromMilliseconds(300) });
        using (var c = new TcpClient())
        {
            await c.ConnectAsync("127.0.0.1", slow.Port);
            await c.GetStream().WriteAsync(Encoding.ASCII.GetBytes("GET /phone-link HTT"));      // never finishes
            Assert.StartsWith("HTTP/1.1 408", await ReadAllAsync(c.GetStream()));
        }
    }

    private static async Task<string> ReadAllAsync(NetworkStream s)
    {
        var sb = new StringBuilder();
        var buf = new byte[512];
        using var cts = new CancellationTokenSource(4000);
        try { int n; while ((n = await s.ReadAsync(buf, cts.Token)) > 0) sb.Append(Encoding.ASCII.GetString(buf, 0, n)); }
        catch (IOException) { }
        return sb.ToString();
    }
}
