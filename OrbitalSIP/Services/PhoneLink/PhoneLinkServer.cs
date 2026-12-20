using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;

namespace OrbitalSIP.Services.PhoneLink;

public enum VerifyOutcome { Ok, OtherUser, Expired, Invalid, LinkMismatch }

/// <summary>`Confirm` есть только при `Ok`: CRM отдаёт его после успешной проверки, приложение кладёт его в `auth_ok` (протокол П.4).</summary>
public sealed record VerifyResult(VerifyOutcome Outcome, string? Confirm = null);

/// <summary>Реализует PhoneLinkRegistrar (POST /api/phone-link/verify). Сетевой сбой → Invalid, а не исключение.</summary>
public interface IPhoneLinkTokenVerifier
{
    Task<VerifyResult> VerifyAsync(string token, string linkId, CancellationToken ct);
}

/// <summary>Реализует PhoneLinkCommandExecutor. null — выполнено, иначе код для ack.</summary>
public interface IPhoneLinkCommandSink
{
    Task<AckCode?> ExecuteAsync(CommandFrame command, CancellationToken ct);
}

public sealed record PhoneLinkServerOptions(
    string LinkId,
    string AppVersion,
    Func<IReadOnlyCollection<string>> AllowedOrigins,
    Func<StateFrame> Peek,              // ЧИСТЫЙ снимок для новой вкладки; seq проставляет сервер под своим замком
    TimeSpan AuthTimeout,               // 5 с
    TimeSpan HeadTimeout,               // 5 с
    TimeSpan IdleTimeout,               // 45 с без кадров от авторизованной вкладки → закрытие 1000
    TimeSpan SendTimeout,               // 2 с на отправку одного кадра, иначе Abort
    int VerifyPerMinute,                // 10: общий предел запросов verify на приложение
    PortRange Ports);

public readonly record struct PortRange(int Min, int Max)
{
    public static readonly PortRange Default = new(PhoneLinkConstants.PortMin, PhoneLinkConstants.PortMax);
}

public sealed class PhoneLinkServer : IAsyncDisposable
{
    private readonly PhoneLinkServerOptions _o;
    private readonly IPhoneLinkTokenVerifier _verifier;
    private readonly IPhoneLinkCommandSink _sink;
    private readonly Action<string> _log;                       // только порт/тип/код; секреты и Origin не передаются
    private readonly CancellationTokenSource _cts = new();
    private readonly List<PhoneLinkSession> _sessions = new();  // авторизованные
    private readonly LinkedList<TcpClient> _pending = new();    // ещё без auth_ok; при переполнении вытесняется самый старый
    private Queue<long> _verifyStamps = new();
    private readonly object _gate = new();
    private TcpListener? _listener;
    private int _seq;
    private volatile bool _stopping;
    private Task? _acceptLoop;

    public int? Port { get; private set; }
    public int TabCount { get { lock (_gate) return _sessions.Count; } }   // «О программе» (задача 11)

    public PhoneLinkServer(PhoneLinkServerOptions options, IPhoneLinkTokenVerifier verifier, IPhoneLinkCommandSink sink, Action<string>? log = null)
    { _o = options; _verifier = verifier; _sink = sink; _log = log ?? (_ => { }); }

    /// <summary>Первый свободный порт диапазона или null. Только 127.0.0.1, порт эксклюзивный.</summary>
    public int? Start()
    {
        for (var port = _o.Ports.Min; port <= _o.Ports.Max; port++)
        {
            var l = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
            try { l.Start(8); }
            catch (SocketException) { l.Stop(); continue; }
            _listener = l; Port = port;
            _acceptLoop = Task.Run(() => AcceptLoopAsync(l, port));
            _log($"listening on 127.0.0.1:{port}");
            return port;
        }
        _log("no free port in the range");
        return null;
    }

    private async Task AcceptLoopAsync(TcpListener listener, int port)
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { await Task.Delay(100, CancellationToken.None).ConfigureAwait(false); continue; } // постоянная ошибка не крутит процессор
            // The slot is reserved HERE, before any work is queued: the cap bounds the sockets that are accepted, not just
            // the ones that got as far as being listed. A connection over the cap is answered 503 and closed; it never
            // evicts one that is still authenticating (a local process could otherwise starve the real tab by reconnecting).
            var node = TryReserveSlot(client);
            if (node is null) { RefuseBusy(client); continue; }
            _ = Task.Run(() => HandleAsync(client, port, node));
        }
    }

    private LinkedListNode<TcpClient>? TryReserveSlot(TcpClient client)
    {
        lock (_gate)
        {
            if (_stopping || _pending.Count >= PhoneLinkConstants.MaxUnauthenticated) return null;
            return _pending.AddLast(client);
        }
    }

    private int _refusals;

    private void RefuseBusy(TcpClient client)
    {
        // A flood of refusals is bounded too: past a few in flight the socket is just dropped.
        if (Interlocked.Increment(ref _refusals) > 8) { Interlocked.Decrement(ref _refusals); try { client.Dispose(); } catch (Exception) { } return; }
        _ = Task.Run(async () =>
        {
            try
            {
                using var t = new CancellationTokenSource(1000);
                await PhoneLinkHandshake.WriteStatusAsync(client.GetStream(), 503, t.Token).ConfigureAwait(false);
                _log("handshake refused: 503");
                await LingerAsync(client).ConfigureAwait(false);
            }
            catch (Exception) { }
            finally { try { client.Dispose(); } catch (Exception) { } Interlocked.Decrement(ref _refusals); }
        });
    }

    private async Task HandleAsync(TcpClient client, int port, LinkedListNode<TcpClient> node)
    {
        try
        {
            client.NoDelay = true;
            var stream = client.GetStream();

            var (failure, head, leftover) = await PhoneLinkHandshake.ReadHeadAsync(stream, _o.HeadTimeout, _cts.Token).ConfigureAwait(false);
            if (failure is { } f)
            { await PhoneLinkHandshake.WriteStatusAsync(stream, f == HandshakeVerdict.Timeout ? 408 : 400, _cts.Token).ConfigureAwait(false); return; }
            if (leftover > 0)
            { await PhoneLinkHandshake.WriteStatusAsync(stream, 400, _cts.Token).ConfigureAwait(false); return; }

            var verdict = PhoneLinkHandshake.Evaluate(head!, port, _o.AllowedOrigins());
            if (verdict.Verdict != HandshakeVerdict.Upgrade)
            {
                var status = verdict.Verdict switch { HandshakeVerdict.Forbidden => 403, HandshakeVerdict.NotFound => 404, _ => 400 };
                _log($"handshake refused: {status}");                           // без значения Origin/Host
                await PhoneLinkHandshake.WriteStatusAsync(stream, status, _cts.Token).ConfigureAwait(false);
                return;
            }
            await PhoneLinkHandshake.WriteUpgradeAsync(stream, verdict.AcceptKey!, _cts.Token).ConfigureAwait(false);

            var ws = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
            { IsServer = true, SubProtocol = PhoneLinkConstants.Subprotocol, KeepAliveInterval = TimeSpan.Zero });
            var session = new PhoneLinkSession(ws, this, _o, _verifier, _sink, _log, verdict.Origin);
            await session.RunAsync(() => { lock (_gate) { if (node.List is not null) _pending.Remove(node); } }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Любое исключение вкладки — штатно или нет — не должно уйти в UnobservedTaskException → CrashLog → Sentry.
            // В журнал — только тип: в тексте могут оказаться чужие данные.
            if (ex is not (IOException or SocketException or OperationCanceledException or WebSocketException or ObjectDisposedException))
                _log($"connection error {ex.GetType().Name}");
        }
        finally
        {
            lock (_gate) { if (node.List is not null) _pending.Remove(node); }
            await LingerAsync(client).ConfigureAwait(false);
            try { client.Dispose(); } catch (Exception) { }
        }
    }

    /// <summary>Half-closes and drains for a moment before disposing: closing a socket with unread input resets it, and the tab would lose the close frame we just sent.</summary>
    private static async Task LingerAsync(TcpClient client)
    {
        try
        {
            client.Client.Shutdown(SocketShutdown.Send);
            using var t = new CancellationTokenSource(250);
            var buf = new byte[1024];
            var s = client.GetStream();
            while (await s.ReadAsync(buf, t.Token).ConfigureAwait(false) > 0) { }
        }
        catch (Exception) { }
    }

    // ── вызывается сессией ──────────────────────────────────────────────────
    /// <summary>Принимает авторизованную вкладку и **в том же замке** берёт её начальный чистый снимок (Peek) с очередным seq.</summary>
    internal bool TryAdmit(PhoneLinkSession s, string confirm)
    {
        lock (_gate)
        {
            if (_stopping || _sessions.Count >= PhoneLinkConstants.MaxTabs) return false;
            _sessions.Add(s);
            // `auth_ok` и начальный снимок встают в очередь вкладки ДО любой рассылки: Publish берёт тот же замок
            s.Enqueue(new AuthOkFrame(PhoneLinkConstants.Capabilities, confirm));
            s.Enqueue(_o.Peek() with { Seq = ++_seq });
            return true;
        }
    }
    internal void Remove(PhoneLinkSession s) { lock (_gate) _sessions.Remove(s); }

    /// <summary>Closes the tabs whose Origin is no longer on the list (the CRM changed it); the others stay.</summary>
    public async Task CloseSessionsNotIn(IReadOnlyCollection<string> allowedOrigins, int closeCode)
    {
        PhoneLinkSession[] targets;
        lock (_gate) targets = _sessions.Where(s => s.Origin is null || !allowedOrigins.Contains(s.Origin, StringComparer.Ordinal)).ToArray();
        await Task.WhenAll(targets.Select(t => t.CloseAsync(closeCode))).ConfigureAwait(false);
    }

    /// <summary>The hard stop: nothing is waited for. Used when the time budget of an exit is spent.</summary>
    public void Abort()
    {
        _stopping = true;
        PhoneLinkSession[] targets; TcpClient[] pending;
        lock (_gate) { targets = _sessions.ToArray(); pending = _pending.ToArray(); }
        try { _listener?.Stop(); } catch (Exception) { }
        foreach (var t in targets) t.AbortNow();
        foreach (var p in pending) { try { p.Close(); } catch (Exception) { } }
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        Port = null;
    }

    /// <summary>Предел запросов verify на приложение: скользящая минута.</summary>
    internal bool TryTakeVerifyBudget()
    {
        lock (_gate)
        {
            var now = Environment.TickCount64;
            while (_verifyStamps.Count > 0 && now - _verifyStamps.Peek() > 60_000) _verifyStamps.Dequeue();
            if (_verifyStamps.Count >= _o.VerifyPerMinute) return false;
            _verifyStamps.Enqueue(now); return true;
        }
    }

    /// <summary>
    /// A verify the CRM accepted gives its slot back: the budget is spent only by refusals, so a real tab that
    /// authenticates is never the one that runs the minute out. (A local process that forges the Origin can still spend
    /// the refusals; the tab then gets `invalid` and retries on its own back-off.)
    /// </summary>
    internal void RefundVerifyBudget()
    {
        lock (_gate) { if (_verifyStamps.Count > 0) _verifyStamps = new Queue<long>(_verifyStamps.Skip(1)); }
    }

    /// <summary>
    /// Рассылка. <paramref name="compute"/> вызывается ПОД замком, seq берётся там же: вкладка не увидит
    /// более старое состояние с бо́льшим seq. Ничего не ждёт: кадр уходит в очередь каждой вкладки.
    /// Ничего не отдаёт новой вкладке, пока она не принята (TryAdmit) — начальный снимок у неё свой.
    /// </summary>
    public void Publish(Func<StateFrame> compute)
    {
        lock (_gate)
        {
            if (_sessions.Count == 0) { compute(); _seq++; return; }   // compute обязан отработать (он продвигает «ended»), seq не теряем
            var frame = compute() with { Seq = ++_seq };
            foreach (var s in _sessions) s.Enqueue(frame);
        }
    }

    /// <summary>Шаг ① остановки приложения: закрыть вкладки кодом (≤ 1 с на каждую), новых не принимать. Слушатель ещё жив — порядок остановки задаёт PhoneLinkService (задача 8).</summary>
    public async Task CloseSessionsAsync(int closeCode)
    {
        _stopping = true;
        PhoneLinkSession[] targets;
        TcpClient[] pending;
        lock (_gate) { targets = _sessions.ToArray(); pending = _pending.ToArray(); }
        foreach (var p in pending) { try { p.Close(); } catch (Exception) { } }
        await Task.WhenAll(targets.Select(t => t.CloseAsync(closeCode))).ConfigureAwait(false);
    }

    /// <summary>Порядок: закрытие вкладок кодом → слушатель → только потом отмена токенов (отмена раньше обрывала кадр Close: вкладка видела 1006 вместо кода).</summary>
    public async Task StopAsync(int closeCode)
    {
        await CloseSessionsAsync(closeCode).ConfigureAwait(false);
        try { _listener?.Stop(); } catch (SocketException) { }
        _cts.Cancel();
        if (_acceptLoop is not null) await Task.WhenAny(_acceptLoop, Task.Delay(1000)).ConfigureAwait(false);
        Port = null;
    }

    public async ValueTask DisposeAsync() { await StopAsync(PhoneLinkConstants.CloseNormal).ConfigureAwait(false); _cts.Dispose(); }
}
