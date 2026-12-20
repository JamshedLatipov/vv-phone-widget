using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using OrbitalSIP.Services;
using OrbitalSIP.Services.PhoneLink;
using Xunit;

namespace OrbitalSIP.Tests;

public class PhoneLinkServiceTests
{
    private const string Bearer = "bearer-fixture-value";

    private static readonly PhoneLinkTimings Fast = new(
        RegisterEvery: TimeSpan.FromMilliseconds(150), ConfigEvery: TimeSpan.FromMilliseconds(400),
        NotSupportedBackoff: TimeSpan.FromMilliseconds(600), NoTokenRetry: TimeSpan.FromMilliseconds(100),
        NoPortRetry: TimeSpan.FromMilliseconds(150), Coalesce: TimeSpan.FromMilliseconds(50), StopBudget: TimeSpan.FromSeconds(3),
        UniqueIdDelays: new[] { TimeSpan.Zero, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(300) });

    /// <summary>Fake CRM at the HTTP layer; the call journal keeps the order of everything the service does.</summary>
    private sealed class Crm : HttpMessageHandler
    {
        public readonly List<string> Journal = new();
        public readonly List<(string Method, string Path, string? Body)> Requests = new();
        public Func<HttpRequestMessage, Task<HttpResponseMessage>>? Config, Register, Delete;
        public string[] Origins = { "https://crm.test" };
        public int Configs, Registers, Deletes;
        public Func<int>? TabCountProbe;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            lock (Requests) Requests.Add((request.Method.Method, path, body));
            if (path == "/api/phone-link/config")
            {
                Interlocked.Increment(ref Configs);
                if (Config is not null) return await Config(request);
                return Json(HttpStatusCode.OK, "{\"webOrigins\":[" + string.Join(",", Origins.Select(o => $"\"{o}\"")) + "]}");
            }
            if (path == "/api/phone-link/register" && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref Registers);
                lock (Journal) Journal.Add("register");
                return Register is not null ? await Register(request) : new HttpResponseMessage(HttpStatusCode.OK);
            }
            if (path.StartsWith("/api/phone-link/register/") && request.Method == HttpMethod.Delete)
            {
                Interlocked.Increment(ref Deletes);
                lock (Journal) Journal.Add("delete:tabs=" + (TabCountProbe?.Invoke() ?? -1));
                if (Delete is not null) return await Delete(request);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (path == "/api/phone-link/verify")
                return Json(HttpStatusCode.OK, $"{{\"ok\":true,\"confirm\":\"{Harness.Confirm}\"}}");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        public int RegisterBodies(Func<string, bool> pred) { lock (Requests) return Requests.Count(r => r.Path == "/api/phone-link/register" && r.Method == "POST" && pred(r.Body ?? "")); }
        public string LastRegisterBody() { lock (Requests) return Requests.Last(r => r.Path == "/api/phone-link/register" && r.Method == "POST").Body!; }
        public List<string> Snapshot() { lock (Journal) return Journal.ToList(); }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) => new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class Rig : IAsyncDisposable
    {
        public readonly Crm Crm = new();
        public readonly FakePhoneLinkHost Host = new();
        public readonly List<string> Log = new();
        public readonly List<string> SipJournal = new();
        public string? Token = Bearer;
        public bool Enabled = true;
        public Func<string, Task<string?>> Lookup = _ => Task.FromResult<string?>(null);
        public PortRange Ports;
        public int? KnownPort;
        public PhoneLinkService Service = null!;

        public static Rig Make(PhoneLinkTimings? timings = null, PortRange? ports = null, bool start = true)
        {
            var r = new Rig();
            var p = Harness.FreePort();
            r.Ports = ports ?? new PortRange(p, p + 9);
            var registrar = new PhoneLinkRegistrar(new HttpClient(r.Crm), () => r.Token, () => "https://crm.test", s => { lock (r.Log) r.Log.Add(s); });
            r.Service = new PhoneLinkService(registrar, r.Host, "1.0.39", n => r.Lookup(n),
                async b =>
                {
                    lock (r.SipJournal) r.SipJournal.Add("sip:port-open=" + PortOpen(r.KnownPort));
                    await Task.CompletedTask;
                },
                () => r.Enabled, () => r.Ports, timings ?? Fast, s => { lock (r.Log) r.Log.Add("svc:" + s); });
            r.Crm.TabCountProbe = () => r.Service.TabCount;
            if (start) r.Service.Start();
            return r;
        }

        public static bool PortOpen(int? port)
        {
            if (port is null) return false;
            try { using var c = new TcpClient(); c.Connect(IPAddress.Loopback, port.Value); return true; } catch { return false; }
        }

        public async Task<ClientWebSocket> TabAsync()
        {
            await Until(() => Service.Port is not null);
            var ws = await Harness.ConnectToAsync(Service.Port!.Value);
            await Harness.RecvFrameAsync<HelloFrame>(ws);
            await Harness.SendAsync(ws, Harness.AuthJson());
            await Harness.RecvFrameAsync<AuthOkFrame>(ws);
            await Harness.RecvFrameAsync<StateFrame>(ws);
            return ws;
        }

        public async Task RunningAsync() { await Until(() => Service.Status == PhoneLinkStatus.Running && Service.Port is not null); KnownPort = Service.Port; }

        public string[] LogLines() { lock (Log) return Log.ToArray(); }
        public async ValueTask DisposeAsync() { await Service.StopAsync(1000); }
    }

    private static async Task Until(Func<bool> cond, int ms = 5000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (!cond()) { if (DateTime.UtcNow > end) throw new TimeoutException("condition not met"); await Task.Delay(10); }
    }

    // 1
    [Fact]
    public async Task Start_asks_config_listens_registers_and_a_restart_gets_a_new_link_id()
    {
        await using var r = Rig.Make();
        await Until(() => r.Crm.Registers >= 1);
        Assert.Equal(PhoneLinkStatus.Running, r.Service.Status);
        Assert.True(Rig.PortOpen(r.Service.Port));
        var body1 = r.Crm.LastRegisterBody();
        var id1 = Regex.Match(body1, "\"linkId\":\"([^\"]+)\"").Groups[1].Value;
        Assert.Matches("^[A-Za-z0-9_-]{22}$", id1);
        Assert.Contains("\"appVersion\":\"1.0.39\"", body1);
        Assert.Contains($"\"port\":{r.Service.Port}", body1);

        await r.Service.StopAsync(4001);
        var before = r.Crm.Registers;
        r.Service.Start();
        await Until(() => r.Crm.Registers > before);
        var id2 = Regex.Match(r.Crm.LastRegisterBody(), "\"linkId\":\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEqual(id1, id2);
    }

    // 2
    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task Config_not_supported_or_transient_keeps_the_port_closed_and_logs_once(HttpStatusCode code)
    {
        await using var r = Rig.Make(start: false);
        r.Crm.Config = _ => Task.FromResult(new HttpResponseMessage(code));
        r.Service.Start();
        await Task.Delay(1000);
        Assert.Null(r.Service.Port);
        Assert.Equal(0, r.Crm.Registers);
        Assert.Equal(PhoneLinkStatus.WaitingForCrm, r.Service.Status);
        Assert.Equal(1, r.LogLines().Count(l => l == "svc:status: WaitingForCrm"));
        // not faster than the schedule: NotSupported backs off for 600 ms, Transient waits RegisterEvery (150 ms)
        Assert.InRange(r.Crm.Configs, 1, code == HttpStatusCode.NotFound ? 3 : 9);
    }

    // 3
    [Fact]
    public async Task No_origin_keeps_the_port_closed_until_the_crm_gives_one()
    {
        await using var r = Rig.Make(start: false);
        r.Crm.Config = _ => Task.FromResult(Json(HttpStatusCode.ServiceUnavailable, "{\"code\":\"PHONE_LINK_ORIGIN_UNSET\"}"));
        r.Service.Start();
        await Until(() => r.Service.Status == PhoneLinkStatus.NoOrigin);
        await Task.Delay(300);
        Assert.Null(r.Service.Port);
        Assert.Equal(0, r.Crm.Registers);
        r.Crm.Config = null;                              // the CRM now returns an origin
        await Until(() => r.Service.Port is not null && r.Crm.Registers >= 1);
        Assert.Equal(PhoneLinkStatus.Running, r.Service.Status);
    }

    // 3a, 3b
    [Fact]
    public async Task No_token_retries_soon_and_each_attempt_reads_the_current_token()
    {
        await using var r = Rig.Make(start: false);
        r.Token = null;
        r.Service.Start();
        await Task.Delay(350);
        Assert.Equal(0, r.Crm.Registers);
        Assert.Null(r.Service.Port);
        r.Token = "second-bearer-value";
        await Until(() => r.Crm.Registers >= 1);
        lock (r.Crm.Requests) Assert.Equal(0, r.Crm.Requests.Count(x => x.Body?.Contains(Bearer) == true));
        Assert.Equal(PhoneLinkStatus.Running, r.Service.Status);
    }

    // 3c
    [Fact]
    public async Task Link_disabled_does_nothing()
    {
        var r = Rig.Make(start: false);
        r.Enabled = false;
        r.Service.Start();
        await Task.Delay(500);
        Assert.Equal(0, r.Crm.Configs);
        Assert.Null(r.Service.Port);
        Assert.Equal(PhoneLinkStatus.Disabled, r.Service.Status);
        await r.DisposeAsync();
    }

    // 3d
    [Fact]
    public async Task No_free_port_never_registers_and_logs_once()
    {
        // Two neighbouring ports that really opened: Windows may reserve p+1 (an excluded range), so a pair is searched for.
        var blockers = new List<TcpListener>();
        var p = 0;
        for (var attempt = 0; attempt < 50 && blockers.Count < 2; attempt++)
        {
            foreach (var old in blockers) old.Stop();
            blockers.Clear();
            p = Harness.FreePort();
            try
            {
                for (var i = p; i <= p + 1; i++) { var l = new TcpListener(IPAddress.Loopback, i); l.Start(); blockers.Add(l); }
            }
            catch (SocketException) { }
        }
        Assert.Equal(2, blockers.Count);
        try
        {
            await using var r = Rig.Make(ports: new PortRange(p, p + 1));
            await Until(() => r.Service.Status == PhoneLinkStatus.NoFreePort);
            await Task.Delay(500);
            Assert.Equal(0, r.Crm.Registers);
            Assert.Equal(1, r.LogLines().Count(l => l == "svc:status: NoFreePort"));
        }
        finally { foreach (var b in blockers) b.Stop(); }
    }

    // 4
    [Fact]
    public async Task Register_outcomes_set_the_next_attempt_by_the_schedule()
    {
        await using var r = Rig.Make();
        r.Crm.Register = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));     // Rejected
        await Task.Delay(700);
        Assert.InRange(r.Crm.Registers, 2, 7);                                                         // by RegisterEvery (150 ms), not instantly
        r.Crm.Register = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));      // NotSupported -> 600 ms
        await Task.Delay(300);                                                                        // one 404 attempt has happened
        var n = r.Crm.Registers;
        await Task.Delay(400);
        Assert.InRange(r.Crm.Registers - n, 0, 1);
    }

    // 5
    [Fact]
    public async Task Origin_list_is_refreshed_without_restarting_the_server()
    {
        await using var r = Rig.Make();
        r.Crm.Origins = new[] { "https://a.tj" };
        await Until(() => r.Service.Port is not null);
        await using (var ok = await ConnectOrNull(r, "https://a.tj")) Assert.NotNull(ok.Ws);
        r.Crm.Origins = new[] { "https://b.tj" };
        var gone = false;
        for (var i = 0; i < 100 && !gone; i++)
        {
            await using var probe = await ConnectOrNull(r, "https://a.tj");
            gone = probe.Ws is null;
            if (!gone) await Task.Delay(40);
        }
        Assert.True(gone, "the old origin is still accepted");
        await using var ok2 = await ConnectOrNull(r, "https://b.tj");
        Assert.NotNull(ok2.Ws);
    }

    private sealed class Maybe : IAsyncDisposable { public ClientWebSocket? Ws; public ValueTask DisposeAsync() { Ws?.Dispose(); return default; } }
    private static async Task<Maybe> ConnectOrNull(Rig r, string origin)
    {
        try { return new Maybe { Ws = await Harness.ConnectToAsync(r.Service.Port!.Value, origin) }; }
        catch (WebSocketException) { return new Maybe(); }
    }

    // 6
    [Fact]
    public async Task Stop_runs_the_steps_in_order_and_is_idempotent()
    {
        var r = Rig.Make();
        var ws = await r.TabAsync();
        r.KnownPort = r.Service.Port;
        var closeTask = Harness.WaitCloseAsync(ws);
        await r.Service.StopAsync(4001);
        Assert.Equal(4001, await closeTask);
        var journal = r.Crm.Snapshot();
        Assert.Contains("delete:tabs=0", journal);                     // tabs were already closed when the DELETE went out
        Assert.Single(r.SipJournal);
        Assert.Equal("sip:port-open=True", r.SipJournal[0]);           // SIP step comes before the listener stops
        Assert.False(Rig.PortOpen(r.KnownPort));
        Assert.Equal(1, r.Crm.Deletes);
        await r.Service.StopAsync(4001);                               // second call: nothing more
        Assert.Equal(1, r.Crm.Deletes);
        Assert.Single(r.SipJournal);
        Assert.Equal(PhoneLinkStatus.NotStarted, r.Service.Status);
    }

    [Fact]
    public async Task A_hanging_delete_does_not_stop_the_next_steps_and_stays_in_budget()
    {
        var r = Rig.Make(Fast with { StopBudget = TimeSpan.FromMilliseconds(600) });
        await r.RunningAsync();
        r.Crm.Delete = async req => { await Task.Delay(10_000); return new HttpResponseMessage(HttpStatusCode.NoContent); };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await r.Service.StopAsync(4001);
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 1500, $"stop took {sw.ElapsedMilliseconds} ms");
        Assert.Single(r.SipJournal);                                   // step 3 ran
        Assert.False(Rig.PortOpen(r.KnownPort));                    // step 4 ran
    }

#pragma warning disable xUnit1031 // blocking on purpose: these tests reproduce a blocked UI thread
    // 6a
    [Fact]
    public async Task Stop_from_a_blocked_single_thread_context_completes_through_Task_Run()
    {
        var r = Rig.Make();
        await r.RunningAsync();
        var ok = RunOnBlockedContext(() => Task.Run(() => r.Service.StopAsync(4001)).Wait(3200));
        Assert.True(ok);
        Assert.Equal(1, r.Crm.Deletes);
        Assert.Single(r.SipJournal);
        Assert.False(Rig.PortOpen(r.KnownPort));
    }

    [Fact]
    public async Task Stop_called_directly_on_a_blocked_context_also_completes_because_nothing_captures_it()
    {
        var r = Rig.Make();
        await Until(() => r.Crm.Registers >= 1);
        var ok = RunOnBlockedContext(() => { r.Service.StopAsync(4001).GetAwaiter().GetResult(); return true; });
        Assert.True(ok);
        Assert.Equal(1, r.Crm.Deletes);
    }

    private sealed class SingleThreadContext : SynchronizationContext
    {
        private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback, object?)> _q = new();
        public override void Post(SendOrPostCallback d, object? state) => _q.Add((d, state));
        public void Pump() { foreach (var (d, s) in _q.GetConsumingEnumerable()) d(s); }
        public void Complete() => _q.CompleteAdding();
    }

    private static bool RunOnBlockedContext(Func<bool> action)
    {
        var ctx = new SingleThreadContext();
        var result = false;
        var t = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(ctx);
            result = action();                                         // blocks this thread: continuations posted to ctx could never run
        });
        t.Start();
        Assert.True(t.Join(8000), "stop deadlocked on the blocked context");
        return result;
    }

#pragma warning restore xUnit1031

    // ── review fixes ──────────────────────────────────────────────────────
    [Fact]
    public async Task Session_end_closes_tabs_and_listener_but_neither_withdraws_SIP_nor_tries_a_DELETE_without_a_Bearer()
    {
        var r = Rig.Make();
        await r.RunningAsync();
        using var tab = await r.TabAsync();

        await r.Service.StopAsync(4001, PhoneLinkStopMode.SessionEnded);

        Assert.Equal(4001, await Harness.WaitCloseAsync(tab));
        Assert.Empty(r.SipJournal);                       // the operator is still registered on the PBX
        Assert.Equal(0, r.Crm.Deletes);                   // the CRM's TTL removes the record
        Assert.False(Rig.PortOpen(r.KnownPort));
    }

    [Fact]
    public async Task With_the_link_off_or_an_old_CRM_a_stop_changes_nothing_about_SIP()
    {
        var off = Rig.Make(start: false);
        off.Enabled = false;
        off.Service.Start();
        await Until(() => off.Service.Status == PhoneLinkStatus.Disabled);
        await off.Service.StopAsync(4001);
        Assert.Empty(off.SipJournal);

        var old = Rig.Make(start: false);
        old.Crm.Config = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        old.Service.Start();
        await Until(() => old.Crm.Configs >= 1);
        await old.Service.StopAsync(4001);
        await old.Service.StopAsync(4001, PhoneLinkStopMode.SessionEnded);
        Assert.Empty(old.SipJournal);
        Assert.Equal(0, old.Crm.Registers);
    }

    [Fact]
    public async Task A_stop_that_lands_between_the_config_and_the_listener_leaves_no_listener_behind()
    {
        var p = Harness.FreePort();
        var r = Rig.Make(ports: new PortRange(p, p), start: false);
        var atPoint = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        r.Service.TestBeforeStartServer = () => { atPoint.Set(); release.Wait(5000); };
        r.Service.Start();
        Assert.True(await Task.Run(() => atPoint.Wait(5000)));      // the loop has its config and is about to listen

        await r.Service.StopAsync(4001, PhoneLinkStopMode.SessionEnded);   // the whole stop happens here
        release.Set();                                                // the old loop now goes on
        await Task.Delay(300);

        Assert.False(Rig.PortOpen(p));
        Assert.Null(r.Service.Port);
        Assert.Equal(0, r.Crm.Registers);
    }

    [Fact]
    public async Task An_origin_that_leaves_the_list_loses_its_tabs()
    {
        var r = Rig.Make();
        await r.RunningAsync();
        using var tab = await r.TabAsync();

        r.Crm.Origins = new[] { "https://other.test" };            // the next config refresh (400 ms in the test timings) sees it

        Assert.NotNull(await Harness.WaitCloseAsync(tab, 5000));
        await r.DisposeAsync();
    }

    [Fact]
    public async Task An_empty_origin_list_closes_the_listener_and_the_tabs()
    {
        var r = Rig.Make();
        await r.RunningAsync();
        using var tab = await r.TabAsync();

        r.Crm.Origins = Array.Empty<string>();

        Assert.NotNull(await Harness.WaitCloseAsync(tab, 5000));
        await Until(() => r.Service.Status == PhoneLinkStatus.NoOrigin);
        await Until(() => !Rig.PortOpen(r.KnownPort));
        await r.DisposeAsync();
    }

    [Fact]
    public async Task Running_is_reported_only_after_the_CRM_accepted_the_registration()
    {
        var r = Rig.Make(start: false);
        r.Crm.Register = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        r.Service.Start();
        await Until(() => r.Crm.Registers >= 1);
        await Task.Delay(100);
        Assert.NotEqual(PhoneLinkStatus.Running, r.Service.Status);

        r.Crm.Register = null;
        await Until(() => r.Service.Status == PhoneLinkStatus.Running);
        await r.DisposeAsync();
    }

    // 6b
    [Fact]
    public async Task Start_during_a_stop_is_not_lost_and_two_starts_make_one_run()
    {
        var r = Rig.Make();
        await Until(() => r.Crm.Registers >= 1);
        var firstId = Regex.Match(r.Crm.LastRegisterBody(), "\"linkId\":\"([^\"]+)\"").Groups[1].Value;
        r.Crm.Delete = async _ => { await Task.Delay(300); return new HttpResponseMessage(HttpStatusCode.NoContent); };
        var stop = r.Service.StopAsync(4001);
        r.Service.Start();
        r.Service.Start();
        await stop;
        var before = r.Crm.Registers;
        await Until(() => r.Service.Status == PhoneLinkStatus.Running && r.Crm.Registers > before);
        var secondId = Regex.Match(r.Crm.LastRegisterBody(), "\"linkId\":\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEqual(firstId, secondId);
        Assert.True(Rig.PortOpen(r.Service.Port));
        await r.DisposeAsync();
    }

    [Fact]
    public async Task Stop_without_start_is_safe()
    {
        var r = Rig.Make(start: false);
        await r.Service.StopAsync(4001);
        Assert.Equal(0, r.Crm.Deletes);
    }

    // 7
    [Fact]
    public async Task A_burst_of_events_is_one_or_two_broadcasts_and_the_last_reflects_the_last_state()
    {
        await using var r = Rig.Make();
        using var ws = await r.TabAsync();
        var frames = new List<StateFrame>();
        for (var i = 0; i < 10; i++)
        {
            r.Host.CurrentCall = FakePhoneLinkHost.Call(CallState.Active, muted: i % 2 == 0, id: "c1");
            r.Service.NotifyChanged();
            await Task.Delay(5);
        }
        r.Host.CurrentCall = FakePhoneLinkHost.Call(CallState.Active, muted: true, id: "c1");
        r.Service.NotifyChanged();
        while (true)
        {
            var (text, _) = await Harness.RecvAsync(ws, 700);
            if (text is null) break;
            Assert.True(PhoneLinkProtocol.TryParseServerFrame(text, out var f));
            if (f is StateFrame s) frames.Add(s);
        }
        Assert.InRange(frames.Count, 1, 3);
        Assert.True(frames.Last().Call!.Muted);
    }

    // 8
    [Fact]
    public async Task A_finished_call_gives_ended_and_then_call_null()
    {
        await using var r = Rig.Make();
        using var ws = await r.TabAsync();
        r.Host.CurrentCall = FakePhoneLinkHost.Call(CallState.Active, id: "c1");
        r.Service.NotifyChanged();
        Assert.Equal(LinkCallStatus.Active, (await Harness.RecvFrameAsync<StateFrame>(ws)).Call!.Status);
        r.Host.CurrentCall = null;
        r.Service.NotifyChanged();
        var ended = await Harness.RecvFrameAsync<StateFrame>(ws);
        Assert.Equal(LinkCallStatus.Ended, ended.Call!.Status);
        var after = await Harness.RecvFrameAsync<StateFrame>(ws);
        Assert.Null(after.Call);
    }

    // 9
    [Fact]
    public async Task Unique_id_lookup_retries_on_schedule_and_fills_the_state()
    {
        await using var r = Rig.Make();
        await r.RunningAsync();
        var calls = 0;
        r.Lookup = n => { var c = Interlocked.Increment(ref calls); return Task.FromResult<string?>(c >= 2 ? "1765880000.123" : null); };
        using var ws = await r.TabAsync();
        r.Host.CurrentCall = FakePhoneLinkHost.Call(CallState.Active, id: "c1");
        r.Service.NotifyChanged();
        string? seen = null;
        var end = DateTime.UtcNow.AddSeconds(4);
        while (seen is null && DateTime.UtcNow < end)
        {
            var (text, _) = await Harness.RecvAsync(ws, 500);
            if (text is not null && PhoneLinkProtocol.TryParseServerFrame(text, out var f) && f is StateFrame s) seen = s.Call?.UniqueId;
        }
        Assert.Equal("1765880000.123", seen);
        Assert.Equal(2, calls);                                        // found on the second try, no more lookups
    }

    [Fact]
    public async Task Unique_id_lookup_gives_up_after_five_tries_and_never_throws()
    {
        await using var r = Rig.Make();
        await r.RunningAsync();
        var calls = 0;
        r.Lookup = _ => { Interlocked.Increment(ref calls); throw new InvalidOperationException("boom"); };
        r.Host.CurrentCall = FakePhoneLinkHost.Call(CallState.Active, id: "c1");
        r.Service.NotifyChanged();
        await Until(() => calls >= 4);
        await Task.Delay(800);
        Assert.InRange(calls, 4, 5);
        Assert.NotEqual(PhoneLinkStatus.NotStarted, r.Service.Status);
    }

    [Fact]
    public async Task Unique_id_lookup_stops_when_the_call_ends()
    {
        await using var r = Rig.Make();
        await r.RunningAsync();
        var calls = 0;
        r.Lookup = _ => { Interlocked.Increment(ref calls); return Task.FromResult<string?>(null); };
        r.Host.CurrentCall = FakePhoneLinkHost.Call(CallState.Ringing, id: "c1");
        r.Service.NotifyChanged();
        await Until(() => calls >= 1);
        r.Host.CurrentCall = null;
        r.Service.NotifyChanged();
        await Task.Delay(300);
        var n = calls;
        await Task.Delay(700);
        Assert.Equal(n, calls);
    }

    // 10
    [Fact]
    public async Task Status_and_tab_count_follow_the_connections()
    {
        var r = Rig.Make(start: false);
        Assert.Equal(PhoneLinkStatus.NotStarted, r.Service.Status);
        r.Service.Start();
        await Until(() => r.Service.Status == PhoneLinkStatus.Running);
        Assert.Equal(0, r.Service.TabCount);
        var ws = await r.TabAsync();
        Assert.Equal(1, r.Service.TabCount);
        ws.Abort(); ws.Dispose();
        await Until(() => r.Service.TabCount == 0);
        await r.DisposeAsync();
    }

    // 11
    [Fact]
    public async Task Losing_the_session_closes_the_tabs_but_does_not_hang_up_the_call()
    {
        var r = Rig.Make();
        var ws = await r.TabAsync();
        r.Host.CurrentCall = FakePhoneLinkHost.Call(CallState.Active, id: "c1");
        var closed = Harness.WaitCloseAsync(ws);
        await r.Service.StopAsync(PhoneLinkConstants.CloseLoggedOut);
        Assert.Equal(4001, await closed);
        Assert.Equal(0, r.Host.Hangups);
    }

    // task 8.1 pieces
    [Theory]
    [InlineData("47810-47829", 47810, 47829)]
    [InlineData("47812-47820", 47812, 47820)]
    [InlineData("50000-50010", 47810, 47829)]      // outside the range the CRM and the tab know: ignored
    [InlineData(" 47812 - 47820 ", 47812, 47820)]
    [InlineData("47800-47820", 47810, 47829)]
    [InlineData("47820-47830", 47810, 47829)]
    [InlineData("abc", 47810, 47829)]
    [InlineData("100-200", 47810, 47829)]
    [InlineData("50010-50000", 47810, 47829)]
    [InlineData("1024-70000", 47810, 47829)]
    [InlineData("-1-5000", 47810, 47829)]
    [InlineData("", 47810, 47829)]
    [InlineData(null, 47810, 47829)]
    public void Port_range_parsing(string? text, int min, int max) => Assert.Equal(new PortRange(min, max), PhoneLinkRules.ParsePortRange(text));

    [Fact]
    public void Session_ready_is_raised_once_per_notify_and_a_throwing_subscriber_does_not_break_the_caller()
    {
        var count = 0;
        void Good() => count++;
        void Bad() => throw new InvalidOperationException();
        BackendAuth.SessionReady += Good;
        BackendAuth.SessionReady += Bad;
        try
        {
            BackendAuth.NotifySessionReady();
            Assert.Equal(1, count);
            BackendAuth.NotifySessionReady();
            Assert.Equal(2, count);
        }
        finally { BackendAuth.SessionReady -= Bad; BackendAuth.SessionReady -= Good; }
    }

    [Fact]
    public void Settings_defaults()
    {
        var s = new SipSettings();
        Assert.True(s.LinkEnabled);
        Assert.Equal("47810-47829", s.LinkPortRange);
    }
}
