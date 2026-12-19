using System.Security.Cryptography;

namespace OrbitalSIP.Services.PhoneLink;

public enum PhoneLinkStatus { NotStarted, Disabled, WaitingForCrm, NoOrigin, NoFreePort, Running }

/// <param name="UniqueIdDelays">Waits before each lookup of the call's Asterisk key (0, 2, 5, 10 s): at most five attempts per call, the fifth only on the move to Active.</param>
public sealed record PhoneLinkTimings(
    TimeSpan RegisterEvery, TimeSpan ConfigEvery, TimeSpan NotSupportedBackoff,
    TimeSpan NoTokenRetry, TimeSpan NoPortRetry, TimeSpan Coalesce, TimeSpan StopBudget,
    IReadOnlyList<TimeSpan>? UniqueIdDelays = null)
{
    public static readonly PhoneLinkTimings Default = new(
        TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5),
        TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(3));

    public IReadOnlyList<TimeSpan> UniqueIdSchedule => UniqueIdDelays ??
        new[] { TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10) };
}

/// <summary>
/// Life cycle of the link: sign-in -> config -> listen -> register every 30 s; stop -> close tabs, DELETE the registration,
/// withdraw the SIP registration, close the listener. Start and Stop are serialised. No `async void`; every await of the
/// chain is ConfigureAwait(false) so the stop works when called from a blocked UI context (App.StopPhoneLinkOnExit).
/// </summary>
public sealed class PhoneLinkService : IAsyncDisposable
{
    private const int MaxLookupAttempts = 5;

    private readonly PhoneLinkRegistrar _registrar;
    private readonly IPhoneLinkHost _host;
    private readonly string _appVersion;
    private readonly Func<string, Task<string?>> _lookupUniqueId;
    private readonly Func<TimeSpan, Task> _unregisterSip;
    private readonly Func<bool> _linkEnabled;
    private readonly Func<PortRange> _ports;
    private readonly PhoneLinkTimings _t;
    private readonly Action<string> _log;

    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly PhoneLinkStateMapper _mapper = new();
    private readonly PhoneLinkCommandExecutor _executor;

    private CancellationTokenSource? _runCts;
    private PhoneLinkServer? _server;
    private string? _linkId;
    private bool _stopDone;
    private volatile string[] _origins = Array.Empty<string>();
    private volatile PhoneLinkStatus _status = PhoneLinkStatus.NotStarted;

    private readonly object _pubGate = new();
    private bool _pubRunning, _pubDirty;
    private LookupState? _lookup;

    public PhoneLinkService(
        PhoneLinkRegistrar registrar, IPhoneLinkHost host,
        string appVersion,                              // UpdateService.CurrentVersion.ToString(3): "1.0.39", not "1.0.39.0"
        Func<string, Task<string?>> lookupUniqueId,     // number -> ScriptService.GetChannelUniqueIdAsync(number, notifyErrors: false)
        Func<TimeSpan, Task> unregisterSip,             // SipService.UnregisterAsync
        Func<bool> linkEnabled, Func<PortRange> ports, PhoneLinkTimings timings, Action<string>? log = null)
    {
        _registrar = registrar; _host = host; _appVersion = appVersion; _lookupUniqueId = lookupUniqueId;
        _unregisterSip = unregisterSip; _linkEnabled = linkEnabled; _ports = ports; _t = timings;
        _log = log ?? (line => AppLogger.Log("PhoneLink", line));
        _executor = new PhoneLinkCommandExecutor(host);
    }

    public PhoneLinkStatus Status => _status;
    public int? Port => _server?.Port;
    public int TabCount => _server?.TabCount ?? 0;

    private void SetStatus(PhoneLinkStatus s)
    {
        if (_status == s) return;
        _status = s;
        _log($"status: {s}");                       // one line per change, not per attempt
    }

    // ── Start ──────────────────────────────────────────────────────────────
    /// <summary>Idempotent; waits for an unfinished Stop (the wait is queued synchronously, so Start after Stop stays after it).</summary>
    public void Start()
    {
        var wait = _lifecycle.WaitAsync();
        _ = StartAfterAsync(wait);
    }

    private async Task StartAfterAsync(Task wait)
    {
        try
        {
            await wait.ConfigureAwait(false);
            try
            {
                if (_runCts is not null) return;                       // already running
                _stopDone = false;
                if (!_linkEnabled()) { SetStatus(PhoneLinkStatus.Disabled); return; }
                var linkId = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                var cts = new CancellationTokenSource();
                _runCts = cts; _linkId = linkId;
                SetStatus(PhoneLinkStatus.WaitingForCrm);
                _ = Task.Run(() => RunLoopAsync(linkId, cts.Token));
            }
            finally { _lifecycle.Release(); }
        }
        catch (Exception ex) { _log($"start failed ({ex.GetType().Name})"); }
    }

    // ── The loop ───────────────────────────────────────────────────────────
    private async Task RunLoopAsync(string linkId, CancellationToken ct)
    {
        var nextConfig = DateTime.MinValue;
        var nextRegister = DateTime.MinValue;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_origins.Length == 0 || DateTime.UtcNow >= nextConfig)
                {
                    var cfg = await _registrar.GetConfigAsync(ct).ConfigureAwait(false);
                    switch (cfg.Status)
                    {
                        case ConfigStatus.Ok:
                            _origins = cfg.Origins.ToArray();
                            nextConfig = DateTime.UtcNow + _t.ConfigEvery;
                            break;
                        case ConfigStatus.NoOrigin:
                            _origins = Array.Empty<string>();
                            nextConfig = DateTime.UtcNow + _t.RegisterEvery;
                            SetStatus(PhoneLinkStatus.NoOrigin);
                            await Task.Delay(_t.RegisterEvery, ct).ConfigureAwait(false);
                            continue;
                        default:
                            // an old CRM (404), a network failure or no token yet: keep what we have, ask again later
                            if (_origins.Length == 0)
                            {
                                SetStatus(PhoneLinkStatus.WaitingForCrm);
                                await Task.Delay(cfg.Status == ConfigStatus.NotSupported ? _t.NotSupportedBackoff
                                    : cfg.Status == ConfigStatus.NoToken ? _t.NoTokenRetry : _t.RegisterEvery, ct).ConfigureAwait(false);
                                continue;
                            }
                            nextConfig = DateTime.UtcNow + _t.RegisterEvery;
                            break;
                    }
                }

                if (DateTime.UtcNow >= nextRegister)
                {
                    if (_server is null && !StartServer(linkId))
                    {
                        SetStatus(PhoneLinkStatus.NoFreePort);
                        await Task.Delay(_t.NoPortRetry, ct).ConfigureAwait(false);
                        continue;
                    }
                    SetStatus(PhoneLinkStatus.Running);

                    var outcome = await _registrar.RegisterAsync(_server!.Port!.Value, linkId, _appVersion, ct).ConfigureAwait(false);
                    nextRegister = DateTime.UtcNow + outcome switch
                    {
                        RegisterOutcome.NotSupported => _t.NotSupportedBackoff,
                        RegisterOutcome.NoToken => _t.NoTokenRetry,
                        _ => _t.RegisterEvery,       // Ok / Rejected / Transient: on schedule, never instantly
                    };
                }
                // a config refresh must not cut a register back-off short: two separate clocks
                var wake = nextRegister < nextConfig ? nextRegister : nextConfig;
                var wait = wake - DateTime.UtcNow;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                _log($"loop error {ex.GetType().Name}");
                try { await Task.Delay(_t.NoTokenRetry, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private bool StartServer(string linkId)
    {
        var options = new PhoneLinkServerOptions(
            linkId, _appVersion, () => _origins, () => _mapper.Peek(_host),
            AuthTimeout: TimeSpan.FromSeconds(5), HeadTimeout: TimeSpan.FromSeconds(5),
            IdleTimeout: TimeSpan.FromSeconds(45), SendTimeout: TimeSpan.FromSeconds(2),
            VerifyPerMinute: 10, Ports: _ports());
        var server = new PhoneLinkServer(options, _registrar, new NotifyingSink(_executor, this), _log);
        if (server.Start() is null) return false;
        _server = server;
        return true;
    }

    /// <summary>After a command that was carried out the state is published at once: mute does not always raise a SIP event.</summary>
    private sealed class NotifyingSink : IPhoneLinkCommandSink
    {
        private readonly IPhoneLinkCommandSink _inner; private readonly PhoneLinkService _owner;
        public NotifyingSink(IPhoneLinkCommandSink inner, PhoneLinkService owner) { _inner = inner; _owner = owner; }
        public async Task<AckCode?> ExecuteAsync(CommandFrame command, CancellationToken ct)
        {
            var code = await _inner.ExecuteAsync(command, ct).ConfigureAwait(false);
            if (code is null) _owner.NotifyChanged();
            return code;
        }
    }

    // ── Publishing ─────────────────────────────────────────────────────────
    /// <summary>From SipService events: coalesces a burst into one publish; a finished call needs a second pass (ended, then call:null).</summary>
    public void NotifyChanged()
    {
        if (_server is null) return;
        lock (_pubGate)
        {
            _pubDirty = true;
            if (_pubRunning) return;
            _pubRunning = true;
        }
        _ = Task.Run(PublishLoopAsync);
    }

    private async Task PublishLoopAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(_t.Coalesce).ConfigureAwait(false);
                lock (_pubGate) _pubDirty = false;
                var server = _server;
                if (server is null) { lock (_pubGate) _pubRunning = false; return; }
                StateFrame? published = null;
                server.Publish(() => published = _mapper.Advance(_host));
                TrackCall(published?.Call);
                lock (_pubGate)
                {
                    if (!_pubDirty && published?.Call?.Status != LinkCallStatus.Ended) { _pubRunning = false; return; }
                }
            }
        }
        catch (Exception ex)
        {
            _log($"publish error {ex.GetType().Name}");
            lock (_pubGate) _pubRunning = false;
        }
    }

    // ── uniqueId of the call (GET /api/cdr/channel-uniqueid) ───────────────
    private sealed class LookupState
    {
        public required string CallId { get; init; }
        public required string Number { get; init; }
        public readonly CancellationTokenSource Cts = new();
        public readonly TaskCompletionSource Active = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private void TrackCall(LinkCall? call)
    {
        LookupState? start = null;
        lock (_pubGate)
        {
            if (call is null || call.Status == LinkCallStatus.Ended)
            {
                _lookup?.Cts.Cancel(); _lookup = null; return;
            }
            if (_lookup is { } cur && cur.CallId == call.CallId)
            {
                if (call.Status == LinkCallStatus.Active) cur.Active.TrySetResult();
                return;
            }
            _lookup?.Cts.Cancel();
            if (call.UniqueId is not null) { _lookup = null; return; }
            start = _lookup = new LookupState { CallId = call.CallId, Number = call.Number };
            if (call.Status == LinkCallStatus.Active) start.Active.TrySetResult();
        }
        _ = Task.Run(() => LookupLoopAsync(start));
    }

    private async Task LookupLoopAsync(LookupState s)
    {
        var ct = s.Cts.Token;
        var schedule = _t.UniqueIdSchedule;
        try
        {
            for (var attempt = 0; attempt < MaxLookupAttempts && !ct.IsCancellationRequested; attempt++)
            {
                var delay = attempt < schedule.Count ? schedule[attempt] : Timeout.InfiniteTimeSpan;   // the fifth waits for Active only
                if (delay != TimeSpan.Zero)
                    await Task.WhenAny(Task.Delay(delay, ct), s.Active.Task).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                string? id = null;
                try { id = await _lookupUniqueId(s.Number).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException) { _log($"uniqueId lookup failed ({ex.GetType().Name})"); }
                if (!string.IsNullOrEmpty(id))
                {
                    if (_mapper.SetUniqueId(s.CallId, id)) NotifyChanged();
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _log($"uniqueId loop error {ex.GetType().Name}"); }
    }

    // ── Stop ───────────────────────────────────────────────────────────────
    /// <summary>
    /// ① close the tabs with the code -> ② DELETE the registration -> ③ withdraw the SIP registration -> ④ close the listener.
    /// Each step has its own share of the budget; one failing or hanging does not cancel the others. A call in progress is NOT hung up.
    /// </summary>
    public async Task StopAsync(int closeCode)
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_stopDone) return;
            _stopDone = true;
            var budget = _t.StopBudget;
            TimeSpan Share(double f) => TimeSpan.FromMilliseconds(budget.TotalMilliseconds * f);

            var cts = _runCts; var server = _server; var linkId = _linkId;
            _runCts = null; _linkId = null; _origins = Array.Empty<string>();      // _server stays until the listener is down: Port/TabCount stay readable during the stop
            cts?.Cancel();
            lock (_pubGate) { _lookup?.Cts.Cancel(); _lookup = null; }

            if (server is not null) await StepAsync("close tabs", () => server.CloseSessionsAsync(closeCode), Share(1.0 / 3)).ConfigureAwait(false);
            if (linkId is not null && server is not null) await StepAsync("delete registration", () => _registrar.UnregisterAsync(linkId, Share(0.7 / 3)), Share(0.7 / 3)).ConfigureAwait(false);
            await StepAsync("sip unregister", () => _unregisterSip(Share(1.0 / 3)), Share(1.0 / 3)).ConfigureAwait(false);
            if (server is not null) await StepAsync("stop listener", () => server.StopAsync(closeCode), Share(0.3 / 3)).ConfigureAwait(false);
            _server = null;
            cts?.Dispose();
            SetStatus(PhoneLinkStatus.NotStarted);
        }
        finally { _lifecycle.Release(); }
    }

    private async Task StepAsync(string name, Func<Task> run, TimeSpan limit)
    {
        try
        {
            var step = Task.Run(run);                       // a synchronous throw or a long synchronous prologue cannot hold the other steps
            var winner = await Task.WhenAny(step, Task.Delay(limit)).ConfigureAwait(false);
            if (winner != step) { _log($"stop step '{name}' timed out"); _ = step.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted); return; }
            await step.ConfigureAwait(false);
        }
        catch (Exception ex) { _log($"stop step '{name}' failed ({ex.GetType().Name})"); }
    }

    public async ValueTask DisposeAsync() => await StopAsync(PhoneLinkConstants.CloseNormal).ConfigureAwait(false);
}
