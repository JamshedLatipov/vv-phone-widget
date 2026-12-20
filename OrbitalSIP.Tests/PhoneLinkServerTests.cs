using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using OrbitalSIP.Services.PhoneLink;
using Xunit;

namespace OrbitalSIP.Tests;

public sealed class FakeVerifier : IPhoneLinkTokenVerifier
{
    public VerifyResult Result = new(VerifyOutcome.Ok, Harness.Confirm);
    public int Calls;
    public string? LastToken, LastLinkId;
    public Task<VerifyResult> VerifyAsync(string token, string linkId, CancellationToken ct)
    {
        Interlocked.Increment(ref Calls); LastToken = token; LastLinkId = linkId;
        return Task.FromResult(Result);
    }
}

public sealed class FakeSink : IPhoneLinkCommandSink
{
    public readonly List<CommandFrame> Commands = new();
    public AckCode? Result;
    public Func<CommandFrame, CancellationToken, Task<AckCode?>>? Custom;
    public async Task<AckCode?> ExecuteAsync(CommandFrame command, CancellationToken ct)
    {
        lock (Commands) Commands.Add(command);
        if (Custom is not null) return await Custom(command, ct);
        return Result;
    }
    public int Count { get { lock (Commands) return Commands.Count; } }
}

/// <summary>A real PhoneLinkServer on loopback, on its own narrow port range (never the 47810-47829 a live PROFFI - Phone may hold).</summary>
public sealed class Harness : IAsyncDisposable
{
    public const string LinkId = "Qm9v1k2L3m4N5o6P7q8R9s";
    public const string Token = "aaaa.bbbb.cccc";
    public const string Confirm = "Zk3pQ7wX9mB2nV5cL8dH1a";
    public const string Origin = "https://crm.test";

    public readonly FakeVerifier Verifier = new();
    public readonly FakeSink Sink = new();
    public readonly List<string> LogLines = new();
    public PhoneLinkServer Server = null!;
    public int Port;
    public Func<StateFrame> Peek = () => new StateFrame(0, LinkRegistration.Registered, null);

    public static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    public static PhoneLinkServerOptions Defaults(PortRange ports, Func<StateFrame> peek) => new(
        Harness.LinkId, "1.0.39", () => new[] { Origin }, peek,
        AuthTimeout: TimeSpan.FromSeconds(5), HeadTimeout: TimeSpan.FromSeconds(5),
        IdleTimeout: TimeSpan.FromSeconds(45), SendTimeout: TimeSpan.FromSeconds(2),
        VerifyPerMinute: 1000, Ports: ports);

    public static Harness Start(Func<PhoneLinkServerOptions, PhoneLinkServerOptions>? tweak = null, PortRange? ports = null)
    {
        var h = new Harness();
        var p = FreePort();
        var o = Defaults(ports ?? new PortRange(p, p + 9), () => h.Peek());
        if (tweak is not null) o = tweak(o);
        h.Server = new PhoneLinkServer(o, h.Verifier, h.Sink, line => { lock (h.LogLines) h.LogLines.Add(line); });
        var port = h.Server.Start();
        Assert.NotNull(port);
        h.Port = port!.Value;
        return h;
    }

    public async ValueTask DisposeAsync() { await Server.DisposeAsync(); }

    // ── клиентская сторона ────────────────────────────────────────────────
    public Task<ClientWebSocket> ConnectAsync(string origin = Origin) => ConnectToAsync(Port, origin);

    public static async Task<ClientWebSocket> ConnectToAsync(int port, string origin = Origin)
    {
        var ws = new ClientWebSocket();
        ws.Options.AddSubProtocol(PhoneLinkConstants.Subprotocol);
        ws.Options.SetRequestHeader("Origin", origin);
        using var cts = new CancellationTokenSource(5000);
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/phone-link"), cts.Token);
        return ws;
    }

    /// <summary>(text, null) for a text message, (null, code) for a close (-1: dropped without a close frame), (null, null) on timeout.</summary>
    public static async Task<(string? Text, int? Close)> RecvAsync(ClientWebSocket ws, int timeoutMs = 4000)
    {
        var buf = new byte[64 * 1024];
        var ms = new MemoryStream();
        var task = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var r = await ws.ReceiveAsync(buf, CancellationToken.None);
                    if (r.MessageType == WebSocketMessageType.Close) return ((string?)null, (int?)(int)(r.CloseStatus ?? (WebSocketCloseStatus)1005));
                    ms.Write(buf, 0, r.Count);
                    if (r.EndOfMessage) return (Encoding.UTF8.GetString(ms.ToArray()), (int?)null);
                }
            }
            catch (WebSocketException) { return ((string?)null, (int?)-1); }
            catch (ObjectDisposedException) { return ((string?)null, (int?)-1); }
        });
        if (await Task.WhenAny(task, Task.Delay(timeoutMs)) != task) return (null, null);
        return await task;
    }

    public static async Task<T> RecvFrameAsync<T>(ClientWebSocket ws, int timeoutMs = 4000) where T : ServerFrame
    {
        var (text, close) = await RecvAsync(ws, timeoutMs);
        Assert.True(text is not null, $"expected a {typeof(T).Name}, got close={close?.ToString() ?? "timeout"}");
        Assert.True(PhoneLinkProtocol.TryParseServerFrame(text!, out var f), text);
        return Assert.IsType<T>(f);
    }

    public static Task SendAsync(ClientWebSocket ws, string json) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);

    public static string AuthJson(string token = Token) => $$"""{"v":1,"type":"auth","token":"{{token}}"}""";

    /// <summary>Connects, reads hello, authenticates, reads auth_ok and the first state.</summary>
    public async Task<ClientWebSocket> AuthenticatedAsync()
    {
        var ws = await ConnectAsync();
        await RecvFrameAsync<HelloFrame>(ws);
        await SendAsync(ws, AuthJson());
        await RecvFrameAsync<AuthOkFrame>(ws);
        await RecvFrameAsync<StateFrame>(ws);
        return ws;
    }

    public static async Task<int?> WaitCloseAsync(ClientWebSocket ws, int timeoutMs = 4000)
    {
        while (true)
        {
            var (text, close) = await RecvAsync(ws, timeoutMs);
            if (text is null) return close;
        }
    }

    public string[] Log() { lock (LogLines) return LogLines.ToArray(); }
}

public class PhoneLinkServerTests
{
    private static StateFrame CallState(string number, LinkCallStatus status = LinkCallStatus.Active) =>
        new(0, LinkRegistration.Registered, new LinkCall("3f2c9d1e-7a4b-4c55-9b0e-1d2f3a4b5c6d", null, LinkCallDirection.In, number, status, false, DateTimeOffset.UtcNow, null));

    // 1
    [Fact]
    public async Task Hello_comes_first_and_says_nothing_about_the_user()
    {
        await using var h = Harness.Start();
        using var ws = await h.ConnectAsync();
        var (text, _) = await Harness.RecvAsync(ws);
        Assert.True(PhoneLinkProtocol.TryParseServerFrame(text!, out var f));
        var hello = Assert.IsType<HelloFrame>(f);
        Assert.Equal(1, hello.Protocol);
        Assert.Equal("1.0.39", hello.AppVersion);
        Assert.Equal(Harness.LinkId, hello.LinkId);
        foreach (var key in new[] { "\"user\"", "\"name\"", "\"login\"" }) Assert.DoesNotContain(key, text);
    }

    // 2
    [Fact]
    public async Task Auth_goes_to_the_verifier_with_token_and_linkId_and_confirm_is_passed_on()
    {
        await using var h = Harness.Start();
        using var ws = await h.ConnectAsync();
        await Harness.RecvFrameAsync<HelloFrame>(ws);
        await Harness.SendAsync(ws, Harness.AuthJson());
        var ok = await Harness.RecvFrameAsync<AuthOkFrame>(ws);
        Assert.Equal(PhoneLinkConstants.Capabilities, ok.Capabilities);
        Assert.Equal(Harness.Confirm, ok.Confirm);
        var state = await Harness.RecvFrameAsync<StateFrame>(ws);
        Assert.Equal(1, state.Seq);
        Assert.Equal(Harness.Token, h.Verifier.LastToken);
        Assert.Equal(Harness.LinkId, h.Verifier.LastLinkId);
    }

    // 3
    [Theory]
    [InlineData(VerifyOutcome.OtherUser, AuthFailedReason.OtherUser)]
    [InlineData(VerifyOutcome.Expired, AuthFailedReason.Expired)]
    [InlineData(VerifyOutcome.Invalid, AuthFailedReason.Invalid)]
    [InlineData(VerifyOutcome.LinkMismatch, AuthFailedReason.LinkMismatch)]
    public async Task Refused_token_gets_auth_failed_and_4002_and_no_auth_ok(VerifyOutcome outcome, AuthFailedReason reason)
    {
        await using var h = Harness.Start();
        h.Verifier.Result = new VerifyResult(outcome);
        using var ws = await h.ConnectAsync();
        await Harness.RecvFrameAsync<HelloFrame>(ws);
        await Harness.SendAsync(ws, Harness.AuthJson());
        var failed = await Harness.RecvFrameAsync<AuthFailedFrame>(ws);
        Assert.Equal(reason, failed.Reason);
        Assert.Equal(4002, await Harness.WaitCloseAsync(ws));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("short")]
    [InlineData("has spaces in it 22chars")]
    public async Task An_Ok_verdict_without_a_proper_confirm_is_not_admitted(string? confirm)
    {
        await using var h = Harness.Start();
        h.Verifier.Result = new VerifyResult(VerifyOutcome.Ok, confirm);
        using var ws = await h.ConnectAsync();
        await Harness.RecvFrameAsync<HelloFrame>(ws);
        await Harness.SendAsync(ws, Harness.AuthJson());
        var (text, close) = await Harness.RecvAsync(ws);
        if (text is not null)
        {
            Assert.True(PhoneLinkProtocol.TryParseServerFrame(text, out var f));
            Assert.IsType<AuthFailedFrame>(f);                                   // never auth_ok
            close = await Harness.WaitCloseAsync(ws);
        }
        Assert.Equal(4002, close);
        Assert.Equal(0, h.Server.TabCount);
    }

    // 4
    [Fact]
    public async Task No_auth_in_time_closes_4003()
    {
        await using var h = Harness.Start(o => o with { AuthTimeout = TimeSpan.FromMilliseconds(300) });
        using var ws = await h.ConnectAsync();
        await Harness.RecvFrameAsync<HelloFrame>(ws);
        Assert.Equal(4003, await Harness.WaitCloseAsync(ws));
    }

    // 5
    [Theory]
    [InlineData("""{"v":1,"type":"cmd.hangup","id":"c-1","callId":"call-1"}""")]
    [InlineData("""{"v":1,"type":"ping","t":1}""")]
    public async Task Command_or_ping_before_auth_ok_closes_4005(string frame)
    {
        await using var h = Harness.Start();
        using var ws = await h.ConnectAsync();
        await Harness.RecvFrameAsync<HelloFrame>(ws);
        await Harness.SendAsync(ws, frame);
        Assert.Equal(4005, await Harness.WaitCloseAsync(ws));
        Assert.Equal(0, h.Sink.Count);
    }

    // 6
    [Theory]
    [InlineData("not json")]
    [InlineData("""{"v":2,"type":"ping","t":1}""")]
    public async Task Garbage_text_closes_4005(string frame)
    {
        await using var h = Harness.Start();
        using var ws = await h.ConnectAsync();
        await Harness.RecvFrameAsync<HelloFrame>(ws);
        await Harness.SendAsync(ws, frame);
        Assert.Equal(4005, await Harness.WaitCloseAsync(ws));
    }

    [Fact]
    public async Task Binary_frame_closes_4005()
    {
        await using var h = Harness.Start();
        using var ws = await h.ConnectAsync();
        await Harness.RecvFrameAsync<HelloFrame>(ws);
        await ws.SendAsync(new byte[] { 1, 2, 3 }, WebSocketMessageType.Binary, true, CancellationToken.None);
        Assert.Equal(4005, await Harness.WaitCloseAsync(ws));
    }

    [Fact]
    public async Task Invalid_utf8_closes_4005()
    {
        await using var h = Harness.Start();
        using var ws = await h.ConnectAsync();
        await Harness.RecvFrameAsync<HelloFrame>(ws);
        await ws.SendAsync(new byte[] { 0xC3, 0x28 }, WebSocketMessageType.Text, true, CancellationToken.None);
        // The framework's own receive validates UTF-8 and closes with 1007 before our strict decoder (4005) is reached; either way the tab is cut off.
        Assert.Contains(await Harness.WaitCloseAsync(ws), new int?[] { 1007, 4005 });
    }

    private static string PingOfSize(int bytes)
    {
        const string head = "{\"v\":1,\"type\":\"ping\",\"t\":1,\"pad\":\"";
        const string tail = "\"}";
        return head + new string('a', bytes - head.Length - tail.Length) + tail;
    }

    [Fact]
    public async Task Frame_of_exactly_8192_bytes_is_accepted_and_8193_closes_1009()
    {
        await using var h = Harness.Start();
        using var ws = await h.AuthenticatedAsync();
        var ok = PingOfSize(8192);
        Assert.Equal(8192, Encoding.UTF8.GetByteCount(ok));
        await Harness.SendAsync(ws, ok);
        await Harness.RecvFrameAsync<PongFrame>(ws);

        await Harness.SendAsync(ws, PingOfSize(8193));
        Assert.Equal(1009, await Harness.WaitCloseAsync(ws));
    }

    // 7
    [Fact]
    public async Task Fourth_tab_gets_4004_and_no_auth_ok()
    {
        await using var h = Harness.Start();
        var tabs = new List<ClientWebSocket>();
        for (var i = 0; i < 3; i++) tabs.Add(await h.AuthenticatedAsync());
        using var fourth = await h.ConnectAsync();
        await Harness.RecvFrameAsync<HelloFrame>(fourth);
        await Harness.SendAsync(fourth, Harness.AuthJson());
        var (text, close) = await Harness.RecvAsync(fourth);
        Assert.Null(text);
        Assert.Equal(4004, close);
        Assert.Equal(3, h.Server.TabCount);
        foreach (var t in tabs) t.Dispose();
    }

    // 8
    [Fact]
    public async Task Fourth_unauthenticated_connection_is_refused_503_and_never_evicts_one_that_is_authenticating()
    {
        await using var h = Harness.Start();
        var held = new List<ClientWebSocket>();
        for (var i = 0; i < 3; i++) { var w = await h.ConnectAsync(); await Harness.RecvFrameAsync<HelloFrame>(w); held.Add(w); }

        // the fourth is turned away at once with 503 (the cap is enforced where the connection is accepted)
        var ex = await Assert.ThrowsAsync<WebSocketException>(() => h.ConnectAsync());
        Assert.Contains("503", ex.Message);

        // nobody was evicted: the three that were still authenticating are alive and can still authenticate
        foreach (var w in held) Assert.Equal(WebSocketState.Open, w.State);
        await Harness.SendAsync(held[0], Harness.AuthJson());
        await Harness.RecvFrameAsync<AuthOkFrame>(held[0]);

        // the slot freed by the first one lets the next in
        using var next = await h.ConnectAsync();
        await Harness.RecvFrameAsync<HelloFrame>(next);
        foreach (var w in held) w.Dispose();
    }

    [Fact]
    public async Task A_burst_of_connections_is_capped_where_it_is_accepted()
    {
        await using var h = Harness.Start();
        var raw = new List<TcpClient>();
        try
        {
            for (var i = 0; i < 30; i++)
            {
                var c = new TcpClient(); await c.ConnectAsync("127.0.0.1", h.Port); raw.Add(c);    // sockets that say nothing
            }
            // exactly the cap holds a slot; every other socket is answered 503 and closed
            var refused = 0;
            foreach (var c in raw)
            {
                var s = c.GetStream(); var buf = new byte[64];
                using var t = new CancellationTokenSource(600);
                try { var n = await s.ReadAsync(buf, t.Token); if (n > 0 && Encoding.ASCII.GetString(buf, 0, n).StartsWith("HTTP/1.1 503")) refused++; }
                catch (OperationCanceledException) { }
            }
            Assert.InRange(refused, 30 - 3 - 8, 30 - 3);       // 3 slots; the refusal path itself is bounded, so a few sockets are dropped silently
        }
        finally { foreach (var c in raw) c.Dispose(); }
    }

    // 9
    [Fact]
    public async Task Publish_reaches_authenticated_tabs_only_with_growing_seq()
    {
        await using var h = Harness.Start();
        using var a = await h.AuthenticatedAsync();
        using var lurker = await h.ConnectAsync();
        await Harness.RecvFrameAsync<HelloFrame>(lurker);

        h.Server.Publish(() => CallState("100"));
        h.Server.Publish(() => CallState("101"));
        var s1 = await Harness.RecvFrameAsync<StateFrame>(a);
        var s2 = await Harness.RecvFrameAsync<StateFrame>(a);
        Assert.Equal(s1.Seq + 1, s2.Seq);
        Assert.Equal("100", s1.Call!.Number);

        var pending = Task.Run(() => Harness.RecvAsync(lurker, 400));
        Assert.Null((await pending).Text);                   // nothing for the unauthenticated connection
    }

    [Fact]
    public async Task Parallel_publishers_never_show_an_older_state_with_a_newer_seq()
    {
        await using var h = Harness.Start();
        using var a = await h.AuthenticatedAsync();
        using var b = await h.AuthenticatedAsync();
        var n = 0;
        var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 25; i++) h.Server.Publish(() => CallState((++n).ToString()));   // compute runs under the server lock
        })).ToArray();
        await Task.WhenAll(tasks);

        foreach (var ws in new[] { a, b })
        {
            var prevSeq = -1; var prevN = 0;      // seq is global: a tab that joined earlier sees a gap where another tab's snapshot took a number
            for (var i = 0; i < 200; i++)
            {
                var f = await Harness.RecvFrameAsync<StateFrame>(ws);
                if (prevSeq >= 0) Assert.Equal(prevSeq + 1, f.Seq);
                var num = int.Parse(f.Call!.Number);
                Assert.Equal(prevN + 1, num);
                prevSeq = f.Seq; prevN = num;
            }
            Assert.Equal(200, prevN);
        }
    }

    // 10
    [Fact]
    public async Task Command_without_id_closes_4005_missing_field_is_bad_args_unknown_command_is_unsupported()
    {
        await using var h = Harness.Start();
        using var ws = await h.AuthenticatedAsync();
        await Harness.SendAsync(ws, """{"v":1,"type":"cmd.hold","id":"c-2","callId":"call-1"}""");
        var bad = await Harness.RecvFrameAsync<AckFrame>(ws);
        Assert.Equal(("c-2", AckCode.BadArgs), (bad.Id, bad.Code));
        await Harness.SendAsync(ws, """{"v":1,"type":"cmd.reboot","id":"c-9"}""");
        var unsupported = await Harness.RecvFrameAsync<AckFrame>(ws);
        Assert.Equal(("c-9", AckCode.Unsupported), (unsupported.Id, unsupported.Code));
        Assert.Equal(0, h.Sink.Count);

        await Harness.SendAsync(ws, """{"v":1,"type":"cmd.hold"}""");
        Assert.Equal(4005, await Harness.WaitCloseAsync(ws));
    }

    // 11
    [Fact]
    public async Task Thirty_commands_a_second_work_the_thirty_first_closes_4005()
    {
        await using var h = Harness.Start();
        using var ws = await h.AuthenticatedAsync();
        for (var i = 0; i < 30; i++) await Harness.SendAsync(ws, $$"""{"v":1,"type":"cmd.hangup","id":"c-{{i}}","callId":"call-1"}""");
        for (var i = 0; i < 30; i++) Assert.Null((await Harness.RecvFrameAsync<AckFrame>(ws)).Code);
        await Harness.SendAsync(ws, """{"v":1,"type":"cmd.hangup","id":"c-30","callId":"call-1"}""");
        Assert.Equal(4005, await Harness.WaitCloseAsync(ws));
    }

    // 12
    [Fact]
    public async Task Ping_is_answered_with_the_same_t()
    {
        await using var h = Harness.Start();
        using var ws = await h.AuthenticatedAsync();
        await Harness.SendAsync(ws, """{"v":1,"type":"ping","t":1765880000000}""");
        Assert.Equal(1765880000000, (await Harness.RecvFrameAsync<PongFrame>(ws)).T);
    }

    // 13
    [Fact]
    public async Task Stop_closes_every_tab_with_the_given_code_and_frees_the_port()
    {
        await using var h = Harness.Start();
        using var a = await h.AuthenticatedAsync();
        using var b = await h.AuthenticatedAsync();
        var range = new PortRange(h.Port, h.Port + 9);
        await h.Server.StopAsync(PhoneLinkConstants.CloseLoggedOut);
        Assert.Equal(4001, await Harness.WaitCloseAsync(a));
        Assert.Equal(4001, await Harness.WaitCloseAsync(b));

        // The same port is not required (TIME_WAIT under an exclusive bind may hold it): a new server finds one in the range.
        var again = new PhoneLinkServer(Harness.Defaults(range, () => new StateFrame(0, LinkRegistration.Registered, null)), h.Verifier, h.Sink);
        Assert.NotNull(again.Start());
        await again.DisposeAsync();
    }

    // 14
    [Fact]
    public async Task Busy_port_is_skipped_and_no_free_port_gives_null()
    {
        var p = Harness.FreePort();
        var blocker = new TcpListener(IPAddress.Loopback, p);
        blocker.Start();
        try
        {
            var s = new PhoneLinkServer(Harness.Defaults(new PortRange(p, p + 2), () => new StateFrame(0, LinkRegistration.Registered, null)), new FakeVerifier(), new FakeSink());
            Assert.NotEqual(p, s.Start());
            await s.DisposeAsync();

            var all = new List<TcpListener> { blocker };
            for (var i = 1; i <= 2; i++) { var l = new TcpListener(IPAddress.Loopback, p + i); try { l.Start(); all.Add(l); } catch (SocketException) { all.Add(null!); } }
            if (all.All(x => x is not null))
            {
                var none = new PhoneLinkServer(Harness.Defaults(new PortRange(p, p + 2), () => new StateFrame(0, LinkRegistration.Registered, null)), new FakeVerifier(), new FakeSink());
                Assert.Null(none.Start());
                await none.DisposeAsync();
            }
            foreach (var l in all.Skip(1)) l?.Stop();
        }
        finally { blocker.Stop(); }
    }

    // 15
    /// <summary>
    /// The plan expected a second socket with SO_REUSEADDR to bind the port the moment ExclusiveAddressUse is removed. On this
    /// Windows (checked on 11) it does not: .NET's listener on the exact 127.0.0.1:port is refused with AccessDenied either way,
    /// so that probe alone cannot catch the mutation. The flag itself is therefore asserted as well (read off the listener).
    /// </summary>
    [Fact]
    public async Task ExclusiveAddressUse_is_set_and_a_ReuseAddress_socket_stays_out__windows_only()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var h = Harness.Start();
        var listener = (TcpListener)typeof(PhoneLinkServer).GetField("_listener", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(h.Server)!;
        Assert.True(listener.ExclusiveAddressUse, "the listener must hold its port exclusively");

        using var thief = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        thief.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        Assert.Throws<SocketException>(() => thief.Bind(new IPEndPoint(IPAddress.Loopback, h.Port)));
    }

    // 16
    [Fact]
    public async Task Sink_failure_and_hang_become_ack_failed_and_the_server_lives()
    {
        await using var h = Harness.Start();
        using var ws = await h.AuthenticatedAsync();
        h.Sink.Custom = (_, _) => throw new InvalidOperationException("boom");
        await Harness.SendAsync(ws, """{"v":1,"type":"cmd.hangup","id":"c-1","callId":"call-1"}""");
        Assert.Equal(AckCode.Failed, (await Harness.RecvFrameAsync<AckFrame>(ws)).Code);

        h.Sink.Custom = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return null; };
        await Harness.SendAsync(ws, """{"v":1,"type":"cmd.hangup","id":"c-2","callId":"call-1"}""");
        Assert.Equal(AckCode.Failed, (await Harness.RecvFrameAsync<AckFrame>(ws, 6000)).Code);

        h.Sink.Custom = null;
        await Harness.SendAsync(ws, """{"v":1,"type":"cmd.hangup","id":"c-3","callId":"call-1"}""");
        Assert.Null((await Harness.RecvFrameAsync<AckFrame>(ws)).Code);
    }

    // 17
    [Fact]
    public async Task A_tab_that_does_not_read_is_cut_off_and_does_not_hold_the_others_up()
    {
        await using var h = Harness.Start(o => o with { SendTimeout = TimeSpan.FromMilliseconds(500) });
        using var slow = await RawClient.AuthenticatedAsync(h.Port, receiveBuffer: 1024);       // authorised, then never reads
        using var fast = await h.AuthenticatedAsync();
        Assert.Equal(2, h.Server.TabCount);

        var receiver = Task.Run(async () =>
        {
            var got = 0;
            while (got < 530) { await Harness.RecvFrameAsync<StateFrame>(fast, 10_000); got++; }
            return got;
        });

        // Phase 1: 30 frames of 1 MB fill the dead tab's TCP buffers but not its 256-frame queue, so only the send timeout can cut it off.
        var big = new string('9', 1_000_000);
        for (var i = 0; i < 30; i++) { h.Server.Publish(() => CallState(big)); await Task.Delay(5); }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (h.Server.TabCount > 1 && sw.ElapsedMilliseconds < 3000) await Task.Delay(50);
        Assert.Equal(1, h.Server.TabCount);                                   // the slow one was aborted by the send timeout

        // Phase 2: 500 small publishes are all delivered to the healthy tab.
        for (var i = 0; i < 500; i++)
        {
            h.Server.Publish(() => CallState("100"));
            if (i % 4 == 3) await Task.Delay(1);
        }
        Assert.Equal(530, await receiver);

        var stop = System.Diagnostics.Stopwatch.StartNew();
        await h.Server.StopAsync(PhoneLinkConstants.CloseLoggedOut);
        Assert.True(stop.ElapsedMilliseconds <= 3000, $"stop took {stop.ElapsedMilliseconds} ms");
    }

    // 18
    [Fact]
    public async Task Idle_authenticated_tab_is_closed_1000_a_pinging_one_lives()
    {
        await using var h = Harness.Start(o => o with { IdleTimeout = TimeSpan.FromMilliseconds(400) });
        using var idle = await h.AuthenticatedAsync();
        using var busy = await h.AuthenticatedAsync();
        var pinger = Task.Run(async () =>
        {
            for (var i = 0; i < 15; i++) { await Harness.SendAsync(busy, """{"v":1,"type":"ping","t":1}"""); await Task.Delay(100); }
        });
        Assert.Equal(1000, await Harness.WaitCloseAsync(idle));
        await pinger;
        await Harness.RecvFrameAsync<PongFrame>(busy);
        Assert.Equal(1, h.Server.TabCount);
    }

    // 19
    [Fact]
    public async Task Verify_budget_and_token_shape_are_checked_before_the_CRM_is_asked()
    {
        await using var h = Harness.Start(o => o with { VerifyPerMinute = 3 });
        h.Verifier.Result = new VerifyResult(VerifyOutcome.Invalid);
        for (var i = 0; i < 5; i++)
        {
            using var ws = await h.ConnectAsync();
            await Harness.RecvFrameAsync<HelloFrame>(ws);
            await Harness.SendAsync(ws, Harness.AuthJson());
            var failed = await Harness.RecvFrameAsync<AuthFailedFrame>(ws);
            Assert.Equal(AuthFailedReason.Invalid, failed.Reason);
            Assert.Equal(4002, await Harness.WaitCloseAsync(ws));
        }
        Assert.Equal(3, h.Verifier.Calls);

        await using var h2 = Harness.Start();
        foreach (var token in new[] { "notatoken", "a.b.c", "aaaa.bbbb.cccc.dddd", "aaaa bbbb.cccc.dddd" })
        {
            using var ws = await h2.ConnectAsync();
            await Harness.RecvFrameAsync<HelloFrame>(ws);
            await Harness.SendAsync(ws, Harness.AuthJson(token));
            Assert.Equal(AuthFailedReason.Invalid, (await Harness.RecvFrameAsync<AuthFailedFrame>(ws)).Reason);
        }
        using (var ws = await h2.ConnectAsync())
        {
            await Harness.RecvFrameAsync<HelloFrame>(ws);
            await Harness.SendAsync(ws, Harness.AuthJson(new string('a', 4097)));
            Assert.NotNull(await Harness.WaitCloseAsync(ws));               // over the 4096 limit: refused at parse
        }
        Assert.Equal(0, h2.Verifier.Calls);
    }

    // 20
    [Fact]
    public async Task Repeated_command_id_is_not_executed_again_and_the_65th_id_evicts_the_oldest()
    {
        await using var h = Harness.Start();
        using var ws = await h.AuthenticatedAsync();
        await Harness.SendAsync(ws, """{"v":1,"type":"cmd.hold","id":"c-1","callId":"call-1","on":true}""");
        await Harness.SendAsync(ws, """{"v":1,"type":"cmd.hold","id":"c-1","callId":"call-1","on":true}""");
        var a1 = await Harness.RecvFrameAsync<AckFrame>(ws);
        var a2 = await Harness.RecvFrameAsync<AckFrame>(ws);
        Assert.Equal(a1, a2);
        Assert.Equal(1, h.Sink.Count);

        for (var i = 2; i <= 64; i++)                                       // 64 distinct ids in all, paced under the 30/s limit
        {
            await Harness.SendAsync(ws, $$"""{"v":1,"type":"cmd.hangup","id":"d-{{i}}","callId":"call-1"}""");
            await Harness.RecvFrameAsync<AckFrame>(ws);
            if (i % 20 == 0) await Task.Delay(1100);
        }
        Assert.Equal(64, h.Sink.Count);
        await Task.Delay(1100);
        await Harness.SendAsync(ws, """{"v":1,"type":"cmd.hangup","id":"d-65","callId":"call-1"}""");   // pushes c-1 out of the memory
        await Harness.RecvFrameAsync<AckFrame>(ws);
        await Harness.SendAsync(ws, """{"v":1,"type":"cmd.hold","id":"c-1","callId":"call-1","on":true}""");
        await Harness.RecvFrameAsync<AckFrame>(ws);
        Assert.Equal(66, h.Sink.Count);                                      // executed again
    }

    // 21
    [Fact]
    public async Task A_tab_joining_during_ended_sees_a_clean_snapshot_and_does_not_eat_it_for_the_others()
    {
        await using var h = Harness.Start();
        using var a = await h.AuthenticatedAsync();
        h.Server.Publish(() => CallState("100", LinkCallStatus.Ended));
        using var b = await h.AuthenticatedAsync();                         // Peek: call = null
        h.Server.Publish(() => new StateFrame(0, LinkRegistration.Registered, null));

        var aEnded = await Harness.RecvFrameAsync<StateFrame>(a);
        var aNull = await Harness.RecvFrameAsync<StateFrame>(a);
        Assert.Equal(LinkCallStatus.Ended, aEnded.Call!.Status);
        Assert.Null(aNull.Call);
        Assert.True(aNull.Seq > aEnded.Seq);
        // b's AuthenticatedAsync already consumed its initial state (call: null); the next one is the publisher's null
        var bNext = await Harness.RecvFrameAsync<StateFrame>(b);
        Assert.Null(bNext.Call);
        Assert.Equal(aNull.Seq, bNext.Seq);
    }

    // 22
    [Fact]
    public async Task Log_has_port_and_codes_but_never_token_confirm_or_origin()
    {
        await using var h = Harness.Start();
        using (var evil = new ClientWebSocket())
        {
            evil.Options.AddSubProtocol(PhoneLinkConstants.Subprotocol);
            evil.Options.SetRequestHeader("Origin", "https://evil.example");
            await Assert.ThrowsAnyAsync<Exception>(() => evil.ConnectAsync(new Uri($"ws://127.0.0.1:{h.Port}/phone-link"), CancellationToken.None));
        }
        using var ws = await h.AuthenticatedAsync();
        await Harness.SendAsync(ws, """{"v":1,"type":"ping","t":1}""");
        await Harness.RecvFrameAsync<PongFrame>(ws);

        var log = string.Join("\n", h.Log());
        Assert.Contains(h.Port.ToString(), log);
        Assert.Contains("403", log);
        foreach (var secret in new[] { "evil.example", Harness.Token, Harness.Confirm, Harness.Origin })
            Assert.DoesNotContain(secret, log);
    }
}

public class PhoneLinkServerReviewTests
{
    [Fact]
    public async Task A_command_sent_back_to_back_with_auth_is_answered_after_auth_ok()
    {
        await using var h = Harness.Start();
        h.Sink.Result = null;
        using var c = await RawClient.ConnectAsync(h.Port);
        await c.ReadTextAsync();                                                       // hello
        await c.SendFrameAsync(0x1, true, true, Encoding.UTF8.GetBytes(Harness.AuthJson()));
        await c.SendFrameAsync(0x1, true, true, Encoding.UTF8.GetBytes("{\"v\":1,\"type\":\"cmd.hangup\",\"id\":\"c-1\",\"callId\":\"call-1\"}"));
        var first = await c.ReadTextAsync();
        Assert.Contains("auth_ok", first);                                              // never an ack before the confirmation
        var seen = new List<string> { first };
        for (var i = 0; i < 2; i++) seen.Add(await c.ReadTextAsync());
        Assert.Contains(seen, t => t.Contains("\"ack\""));
        Assert.Equal(1, h.Sink.Count);
    }

    [Fact]
    public async Task A_refused_id_stays_refused_and_cannot_be_reused_for_a_good_command()
    {
        await using var h = Harness.Start();
        using var ws = await h.AuthenticatedAsync();
        await Harness.SendAsync(ws, "{\"v\":1,\"type\":\"cmd.hold\",\"id\":\"same\"}");                      // bad_args: no `on`, no callId
        var first = await Harness.RecvFrameAsync<AckFrame>(ws);
        Assert.Equal(AckCode.BadArgs, first.Code);
        await Harness.SendAsync(ws, "{\"v\":1,\"type\":\"cmd.hangup\",\"id\":\"same\",\"callId\":\"call-1\"}");    // same id, now valid
        var second = await Harness.RecvFrameAsync<AckFrame>(ws);
        Assert.Equal(AckCode.BadArgs, second.Code);                                       // the first answer repeats
        Assert.Equal(0, h.Sink.Count);                                                    // and nothing was executed
    }

    [Fact]
    public async Task An_accepted_token_does_not_spend_the_verify_budget_a_refused_one_does()
    {
        await using var h = Harness.Start(o => o with { VerifyPerMinute = 2 });
        for (var i = 0; i < 5; i++)
        {
            using var ws = await h.AuthenticatedAsync();                                  // five good tabs in a row with a budget of two
        }
        Assert.Equal(5, h.Verifier.Calls);
    }

    [Fact]
    public async Task Sessions_that_end_by_a_network_drop_leave_no_writer_behind()
    {
        await using var h = Harness.Start();
        for (var i = 0; i < 20; i++)
        {
            var c = await RawClient.AuthenticatedAsync(h.Port);
            c.Tcp.Client.LingerState = new System.Net.Sockets.LingerOption(true, 0);       // RST, not a close handshake
            c.Dispose();
        }
        for (var i = 0; i < 100 && h.Server.TabCount > 0; i++) await Task.Delay(30);
        Assert.Equal(0, h.Server.TabCount);
    }
}
